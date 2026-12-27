"""Offline unit tests for Windows MSI payload verification (migrated from tests/PackageVerification.Tests.ps1)."""

from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import re
import shutil
import stat
import sys
import tempfile
import unittest
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path
from types import ModuleType, SimpleNamespace
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent


def _load(rel_path: str, module_name: str) -> ModuleType:
    existing = sys.modules.get(module_name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(module_name, REPO_ROOT / rel_path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


verify_pkg = _load("eng/verify_windows_package.py", "handy_eng_verify_windows_package")


def _onexc_remove_readonly(func: object, path: str, exc: BaseException) -> None:
    if isinstance(exc, PermissionError):
        try:
            os.chmod(path, stat.S_IWRITE | stat.S_IREAD)
        except OSError:
            pass
        if callable(func):
            func(path)
            return
    raise exc


@contextmanager
def _temp_dir() -> Iterator[Path]:
    raw = tempfile.mkdtemp(prefix="handy-pkg-verify-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


class _MockRecord:
    def __init__(self, values: list[str]) -> None:
        self._values = values

    def GetString(self, index: int) -> str:
        return self._values[index - 1]


class _MockView:
    def __init__(self, rows: list[_MockRecord]) -> None:
        self._rows = rows
        self._index = 0
        self.closed = False

    def Execute(self, _params: object) -> bool:
        # Mimic COM Execute() returning a truthy non-row value.
        return True

    def Fetch(self) -> _MockRecord | None:
        if self._index >= len(self._rows):
            return None
        row = self._rows[self._index]
        self._index += 1
        return row

    def Close(self) -> None:
        self.closed = True


class _MockDatabase:
    def __init__(self, tables: dict[str, list[_MockRecord]]) -> None:
        self._tables = tables
        self.closed = False

    def OpenView(self, sql: str) -> _MockView:
        if "`Directory`" in sql:
            return _MockView(self._tables["DirectoryRows"])
        if "FROM Component" in sql:
            return _MockView(self._tables["ComponentRows"])
        if "`File`" in sql:
            return _MockView(self._tables["FileRows"])
        return _MockView(self._tables["MediaRows"])

    def Close(self) -> None:
        self.closed = True


class PackageVerificationTests(unittest.TestCase):
    def _build_fixture(self, root: Path) -> tuple[Path, Path, Path, dict[str, bytes], dict[str, list[dict[str, str]]]]:
        portable = root / "portable"
        assets = portable / "Media"
        assets.mkdir(parents=True)
        payloads = {
            "filApp": b"app!",
            "filReadme": b"readme",
        }
        (portable / "HandyPlayer.exe").write_bytes(payloads["filApp"])
        (assets / "README.txt").write_bytes(payloads["filReadme"])
        msi = root / "fixture.msi"
        msi.write_bytes(b"mock msi source")
        output_root = root / ".harness" / "msi-verifier-contract-tests"
        metadata = {
            "DirectoryRows": [
                {"Directory": "INSTALLFOLDER", "Directory_Parent": "ProgramFiles64Folder", "DefaultDir": "HANDY|HandyPlayer"},
                {"Directory": "MEDIA_DIR", "Directory_Parent": "INSTALLFOLDER", "DefaultDir": "MEDIA|Media"},
            ],
            "ComponentRows": [
                {"Component": "AppFiles", "Directory_": "INSTALLFOLDER", "KeyPath": "filApp"},
                {"Component": "AssetFiles", "Directory_": "MEDIA_DIR", "KeyPath": "filReadme"},
            ],
            "FileRows": [
                {"File": "filApp", "Component_": "AppFiles", "FileName": "HandyPlayer.exe", "FileSize": "4", "Sequence": "1"},
                {
                    "File": "filReadme",
                    "Component_": "AssetFiles",
                    "FileName": "README~1.TXT|README.txt",
                    "FileSize": "6",
                    "Sequence": "2",
                },
            ],
            "MediaRows": [{"DiskId": "1", "LastSequence": "2", "Cabinet": "#cab1.cab"}],
        }
        return portable, msi, output_root, payloads, metadata

    def _make_listing(self, first_path: str = "filApp") -> str:
        return (
            "7-Zip fixture\n"
            "Path = cab1.cab\n"
            "Type = Cab\n\n"
            "----------\n"
            f"Path = {first_path}\n"
            "Size = 4\n"
            "Attributes = A\n\n"
            "Path = filReadme\n"
            "Size = 6\n"
            "Attributes = A\n"
        )

    def _make_fake_7z(
        self,
        msi: Path,
        payloads: dict[str, bytes],
        *,
        expected_sevenzip: str,
        listing: str,
        payload_override: bytes | None = None,
        calls: list[list[str]] | None = None,
    ) -> object:
        def fake_7z(argv: list[str]) -> tuple[int, str, str]:
            if calls is not None:
                calls.append(list(argv))
            self.assertEqual(argv[0], expected_sevenzip)
            op = argv[1]
            if op == "l":
                return 0, listing, ""
            self.assertEqual(op, "x")
            out_args = [arg for arg in argv if arg.startswith("-o")]
            self.assertEqual(len(out_args), 1)
            destination = Path(out_args[0][2:])
            destination.mkdir(parents=True, exist_ok=True)
            if str(msi) in argv:
                self.assertIn("cab1.cab", argv)
                (destination / "cab1.cab").write_bytes(b"mock cabinet")
                return 0, "mock stream extracted", ""
            self.assertIn("--", argv)
            separator = argv.index("--")
            members = argv[separator + 2 :]
            for member in members:
                data = payload_override if (payload_override is not None and member == "filApp") else payloads[member]
                (destination / member).write_bytes(data)
            return 0, "mock payload extracted", ""

        return fake_7z

    def test_msi_execute_output_suppressed_from_table_rows(self) -> None:
        tables = {
            "DirectoryRows": [_MockRecord(["INSTALLFOLDER", "ProgramFiles64Folder", "HandyPlayer"])],
            "ComponentRows": [],
            "FileRows": [],
            "MediaRows": [],
        }
        mock_db = _MockDatabase(tables)
        fake_msilib = SimpleNamespace(
            MSIDBOPEN_READONLY=0,
            OpenDatabase=lambda _path, _mode: mock_db,
        )
        msi_path = Path("fixture.msi")
        with (
            mock.patch.object(verify_pkg.os, "name", "nt"),
            mock.patch.dict(sys.modules, {"msilib": fake_msilib}),
        ):
            result = verify_pkg._default_msi_reader(msi_path)
        self.assertEqual(len(result["DirectoryRows"]), 1)
        self.assertEqual(result["DirectoryRows"][0]["Directory"], "INSTALLFOLDER")
        self.assertTrue(mock_db.closed)

        # Also verify the COM fallback explicitly suppresses Execute() output.
        fake_proc = mock.Mock(
            returncode=0,
            stdout='{"DirectoryRows":[],"ComponentRows":[],"FileRows":[],"MediaRows":[]}',
        )
        with mock.patch.object(verify_pkg.subprocess, "run", return_value=fake_proc) as run_mock:
            verify_pkg._read_msi_via_com(Path("fixture.msi"))
        com_script = run_mock.call_args.args[0][3]
        self.assertIn("$null=$v.Execute();", com_script)

    def test_directory_target_precedes_optional_source_name(self) -> None:
        self.assertEqual(
            verify_pkg.parse_msi_directory_name("TARGET~1|Target Folder:SOURCE~1|Source Folder"),
            "Target Folder",
        )

    def test_exact_portable_to_msi_payload_match_and_json_report(self) -> None:
        with _temp_dir() as root:
            portable, msi, output_root, payloads, metadata = self._build_fixture(root)
            destination = output_root / "success"
            ok_git = lambda _r, _a: (0, b"", b"")  # noqa: E731
            calls: list[list[str]] = []

            def msi_reader(path: Path) -> dict[str, list[dict[str, str]]]:
                self.assertEqual(path, msi)
                return metadata

            sevenzip = str(root / "mock-sevenzip.exe")
            report = verify_pkg.verify_windows_package(
                msi=str(msi),
                portable_directory=str(portable),
                output_directory=str(destination),
                project_root=root,
                msi_reader=msi_reader,
                sevenzip_path=sevenzip,
                sevenzip_runner=self._make_fake_7z(
                    msi,
                    payloads,
                    expected_sevenzip=sevenzip,
                    listing=self._make_listing(),
                    calls=calls,
                ),  # type: ignore[arg-type]
                git_runner=ok_git,
            )
            summary = json.loads((destination / "verification.json").read_text(encoding="utf-8"))
            self.assertEqual(summary["result"], "passed")
            expected_msi_sha = hashlib.sha256(msi.read_bytes()).hexdigest()
            self.assertEqual(summary["sourceMsi"]["sha256"], expected_msi_sha)
            self.assertTrue(re.fullmatch(r"[a-f0-9]{64}", summary["portableManifest"]["sha256"]))
            self.assertEqual(summary["exactFileVerification"]["fileCount"], 2)
            self.assertEqual(summary["exactFileVerification"]["totalBytes"], 10)
            self.assertFalse(summary["installationPerformed"])
            self.assertFalse(summary["applicationLaunched"])
            self.assertFalse(summary["installedAcceptancePerformed"])
            self.assertEqual(report["exactFileVerification"]["files"][1]["path"], "Media/README.txt")
            self.assertEqual(len(calls), 3)

    def test_mismatching_extracted_bytes_fail_and_retain_no_success_summary(self) -> None:
        with _temp_dir() as root:
            portable, msi, output_root, payloads, metadata = self._build_fixture(root)
            destination = output_root / "hash-mismatch"
            ok_git = lambda _r, _a: (0, b"", b"")  # noqa: E731
            sevenzip = str(root / "mock-sevenzip.exe")
            with self.assertRaisesRegex(verify_pkg.PackageVerificationError, "MSI payload bytes differ from portable file"):
                verify_pkg.verify_windows_package(
                    msi=str(msi),
                    portable_directory=str(portable),
                    output_directory=str(destination),
                    project_root=root,
                    msi_reader=lambda _p: metadata,
                    sevenzip_path=sevenzip,
                    sevenzip_runner=self._make_fake_7z(  # type: ignore[arg-type]
                        msi,
                        payloads,
                        expected_sevenzip=sevenzip,
                        listing=self._make_listing(),
                        payload_override=b"bad!",
                    ),
                    git_runner=ok_git,
                )
            self.assertFalse((destination / "verification.json").exists())

    def test_unsafe_cabinet_member_rejected_before_payload_extraction(self) -> None:
        with _temp_dir() as root:
            portable, msi, output_root, payloads, metadata = self._build_fixture(root)
            destination = output_root / "unsafe-member"
            ok_git = lambda _r, _a: (0, b"", b"")  # noqa: E731
            calls: list[list[str]] = []
            sevenzip = str(root / "mock-sevenzip.exe")
            with self.assertRaisesRegex(verify_pkg.PackageVerificationError, "Unsafe CAB member path"):
                verify_pkg.verify_windows_package(
                    msi=str(msi),
                    portable_directory=str(portable),
                    output_directory=str(destination),
                    project_root=root,
                    msi_reader=lambda _p: metadata,
                    sevenzip_path=sevenzip,
                    sevenzip_runner=self._make_fake_7z(  # type: ignore[arg-type]
                        msi,
                        payloads,
                        expected_sevenzip=sevenzip,
                        listing=self._make_listing("../filApp"),
                        calls=calls,
                    ),
                    git_runner=ok_git,
                )
            self.assertFalse((destination / "verification.json").exists())
            # Only MSI stream extraction and CAB listing should run; never CAB payload extraction.
            self.assertEqual([c[1] for c in calls], ["x", "l"])

    def test_outside_output_path_rejected(self) -> None:
        with _temp_dir() as root:
            portable, msi, _output_root, payloads, metadata = self._build_fixture(root)
            outside = root / "package-verification-outside"
            sevenzip = str(root / "mock-sevenzip.exe")
            with self.assertRaisesRegex(
                verify_pkg.PackageVerificationError,
                r"OutputDirectory must be a new child of this checkout \.harness directory",
            ):
                verify_pkg.verify_windows_package(
                    msi=str(msi),
                    portable_directory=str(portable),
                    output_directory=str(outside),
                    project_root=root,
                    msi_reader=lambda _p: metadata,
                    sevenzip_path=sevenzip,
                    sevenzip_runner=self._make_fake_7z(
                        msi,
                        payloads,
                        expected_sevenzip=sevenzip,
                        listing=self._make_listing(),
                    ),  # type: ignore[arg-type]
                    git_runner=lambda _r, _a: (0, b"", b""),
                )

    def test_existing_output_is_preserved(self) -> None:
        with _temp_dir() as root:
            portable, msi, output_root, payloads, metadata = self._build_fixture(root)
            existing = output_root / "existing"
            existing.mkdir(parents=True)
            sentinel = existing / "keep.txt"
            sentinel.write_text("preserve", encoding="utf-8")
            sevenzip = str(root / "mock-sevenzip.exe")
            with self.assertRaisesRegex(verify_pkg.PackageVerificationError, "OutputDirectory must be fresh and absent"):
                verify_pkg.verify_windows_package(
                    msi=str(msi),
                    portable_directory=str(portable),
                    output_directory=str(existing),
                    project_root=root,
                    msi_reader=lambda _p: metadata,
                    sevenzip_path=sevenzip,
                    sevenzip_runner=self._make_fake_7z(
                        msi,
                        payloads,
                        expected_sevenzip=sevenzip,
                        listing=self._make_listing(),
                    ),  # type: ignore[arg-type]
                    git_runner=lambda _r, _a: (0, b"", b""),
                )
            self.assertEqual(sentinel.read_text(encoding="utf-8"), "preserve")


if __name__ == "__main__":
    unittest.main()
