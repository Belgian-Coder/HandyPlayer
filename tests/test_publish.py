"""Offline unit tests for Windows publisher profiles, artifacts, and failure gates (tests/Publish.Tests.ps1)."""

from __future__ import annotations

import contextlib
import hashlib
import importlib.util
import io
import json
import os
import shutil
import stat
import sys
import tempfile
import unittest
import zipfile
from collections.abc import Iterator, Sequence
from contextlib import contextmanager
from pathlib import Path
from types import ModuleType
from typing import Any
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


publish_win = _load("publish_win.py", "test_publish_win")
restore_native = _load("eng/restore_native.py", "test_eng_restore_native")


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
    raw = tempfile.mkdtemp(prefix="handy-publish-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


def _sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


class PublishWinTests(unittest.TestCase):
    def _run_case(
        self,
        fixture: Path,
        name: str,
        *,
        profile: str = "",
        require_msi: bool = False,
        no_restore: bool = False,
        failure: str = "",
        wix: bool = True,
        inno: bool = True,
        schema_version: int = 1,
    ) -> dict[str, Any]:
        directory = fixture / name
        (directory / "eng").mkdir(parents=True)
        (directory / "eng" / "native-dependencies.json").write_text(
            json.dumps({"schemaVersion": schema_version, "win-x64": {"version": "mock"}}),
            encoding="utf-8",
            newline="\n",
        )
        (directory / "installer-win.wxs").write_text("fixture input\n", encoding="utf-8", newline="\n")
        (directory / "installer-win.iss").write_text("fixture input\n", encoding="utf-8", newline="\n")
        release_dir = directory / "release"
        release_dir.mkdir()
        calls: list[str] = []

        def fake_native(
            _checkout_root: Path,
            _spec: dict[str, Any],
            *,
            archive_candidates: list[Any],
            evidence_path: str | None = None,
        ) -> dict[str, Any]:
            calls.append("native-restore")
            if None in archive_candidates:
                raise AssertionError("A null archive candidate reached native restore.")
            if failure == "native":
                raise publish_win._native_dep.NativeDependencyError("Mock native verification failure.")
            if evidence_path:
                Path(evidence_path).write_text(
                    '{"schemaVersion":1,"version":"mock","sourceKind":"fixture"}\n',
                    encoding="utf-8",
                    newline="\n",
                )
            return {"version": "mock", "sourceKind": "fixture"}

        def fake_runner(argv: Sequence[str], _cwd: Path) -> tuple[int, str, str]:
            cmd = list(argv)
            calls.append(" ".join(cmd))
            if cmd[0] == "dotnet" and cmd[1] == "msbuild":
                return 0, "1.2.3\n", ""
            if cmd[0] == "dotnet" and cmd[1] == "publish":
                if failure == "publish":
                    return 17, "", ""
                output = Path(cmd[cmd.index("-o") + 1])
                output.mkdir(parents=True, exist_ok=True)
                (output / "HandyPlayer.exe").write_text("mock executable", encoding="utf-8")
                (output / "libmpv-2.dll").write_text("mock verified native dependency", encoding="utf-8")
                return 0, "", ""
            if cmd[0] == "wix":
                if cmd[1] == "extension":
                    return (18 if failure == "extension" else 0), "", ""
                if cmd[1] == "build":
                    if failure == "msi":
                        return 18, "", ""
                    if failure != "msi-missing-output":
                        Path(cmd[cmd.index("-o") + 1]).write_text("mock MSI", encoding="utf-8")
                    return 0, "", ""
            if cmd[0] == "iscc":
                if failure == "inno":
                    return 19, "", ""
                out_dir = Path(next(arg[2:] for arg in cmd if arg.startswith("/O")))
                if failure != "inno-missing-output":
                    (out_dir / "HandyPlayer-1.2.3-win-x64-setup.exe").write_text(
                        "mock Inno installer",
                        encoding="utf-8",
                    )
                return 0, "", ""
            return 1, "", f"unexpected command: {cmd}"

        def fake_find_inno() -> str | None:
            calls.append("discover iscc")
            if inno:
                return "iscc"
            calls.append(r"inno-probe C:\Program Files (x86)\Inno Setup 6\ISCC.exe")
            return None

        def fake_which(name: str) -> str | None:
            calls.append(f"discover {name}")
            if name == "wix" and wix:
                return "wix"
            return None

        def fake_sha256(path: Path) -> str:
            if failure == "checksums":
                raise publish_win.PublishWinError("Mock checksum failure.")
            return _sha256_file(path)

        stdout_buf = io.StringIO()
        error: Exception | None = None
        result: dict[str, Any] | None = None
        with (
            mock.patch.dict(os.environ, {"HANDY_NATIVE_ARCHIVE": ""}, clear=False),
            mock.patch.object(publish_win, "find_inno_compiler", side_effect=fake_find_inno),
            mock.patch.object(publish_win.shutil, "which", side_effect=fake_which),
            mock.patch.object(publish_win, "_sha256_file", side_effect=fake_sha256),
            mock.patch.object(publish_win._windows_tools, "get_wix_path", return_value=None),
            contextlib.redirect_stdout(stdout_buf),
        ):
            try:
                plan = publish_win.plan_publish_win(
                    repo_root=directory,
                    package_profile=profile or "Full",
                    require_msi=require_msi,
                    no_restore=no_restore,
                )
                result = publish_win.run_publish_win(
                    plan,
                    runner=fake_runner,
                    env_initializer=lambda _r: None,
                    release_root_factory=lambda _r, _rid: release_dir,
                    native_restorer=fake_native,
                    emit_text=True,
                )
            except Exception as exc:
                error = exc

        output_lines = stdout_buf.getvalue().splitlines()
        markers = [line for line in output_lines if line.startswith("HANDY_PACKAGE_RESULT ")]
        metadata = json.loads(markers[0][len("HANDY_PACKAGE_RESULT ") :]) if len(markers) == 1 else None
        return {
            "directory": directory,
            "release": release_dir,
            "calls": calls,
            "output": output_lines,
            "markers": markers,
            "metadata": metadata,
            "result": result,
            "error": error,
        }

    def _assert_metadata(
        self,
        case: dict[str, Any],
        profile: str,
        required_msi: bool,
        inno_status: str,
    ) -> None:
        self.assertIsNone(case["error"], f"unexpected error: {case['error']}")
        self.assertEqual(len(case["markers"]), 1)
        metadata = case["metadata"]
        assert metadata is not None
        self.assertEqual(metadata["schemaVersion"], 1)
        self.assertEqual(metadata["packageProfile"], profile)
        self.assertIs(metadata["requiredMsi"], required_msi)
        self.assertEqual(metadata["innoStatus"], inno_status)
        expected_compression = "medium" if profile == "Candidate" else "high"
        self.assertEqual(metadata["msiCompression"], expected_compression)
        if required_msi:
            matches = [
                c
                for c in case["calls"]
                if c.startswith("wix build ") and f"-d CabCompression={expected_compression} " in c
            ]
            self.assertEqual(len(matches), 1)
        keys = ("nativeRestore", "publish", "portable", "zip", "msi", "inno", "checksums")
        self.assertEqual(sorted(metadata["stageSeconds"].keys()), sorted(keys))
        for key in keys:
            val = metadata["stageSeconds"][key]
            self.assertIsInstance(val, (int, float))
            self.assertNotIsInstance(val, bool)
            self.assertGreaterEqual(val, 0)
        if inno_status != "built":
            self.assertEqual(metadata["stageSeconds"]["inno"], 0)

    def _assert_artifacts(self, case: dict[str, Any], *, msi: bool, inno: bool) -> None:
        release = case["release"]
        zip_path = release / "HandyPlayer-1.2.3-win-x64.zip"
        self.assertTrue(zip_path.is_file())
        self.assertEqual((release / "HandyPlayer-1.2.3-win-x64.msi").is_file(), msi)
        self.assertEqual((release / "HandyPlayer-1.2.3-win-x64-setup.exe").is_file(), inno)
        with zipfile.ZipFile(zip_path, "r") as archive:
            self.assertIn("HandyPlayer-1.2.3-win-x64/HandyPlayer.exe", archive.namelist())
        checksums = (release / "SHA256SUMS-win-x64.txt").read_text(encoding="ascii").splitlines()
        self.assertEqual(len(checksums), 2 + int(msi) + int(inno))
        for entry in checksums:
            expected_hash, name = entry.split("  ", 1)
            self.assertEqual(_sha256_file(release / name), expected_hash)

    def test_find_inno_compiler_env_probe_order(self) -> None:
        with _temp_dir() as fixture:
            pf86 = fixture / "pf86"
            pf = fixture / "pf"
            local = fixture / "local"
            pf86_exe = pf86 / "Inno Setup 6" / "ISCC.exe"
            pf_exe = pf / "Inno Setup 6" / "ISCC.exe"
            local_exe = local / "Programs" / "Inno Setup 6" / "ISCC.exe"
            probe_env = {
                "ProgramFiles(x86)": str(pf86),
                "ProgramFiles": str(pf),
                "LOCALAPPDATA": str(local),
            }
            with (
                mock.patch.object(publish_win.shutil, "which", return_value="C:\\path\\iscc.exe"),
                mock.patch.dict(os.environ, probe_env, clear=False),
            ):
                self.assertEqual(publish_win.find_inno_compiler(), "C:\\path\\iscc.exe")

            with (
                mock.patch.object(publish_win.shutil, "which", return_value=None),
                mock.patch.dict(os.environ, probe_env, clear=False),
            ):
                self.assertIsNone(publish_win.find_inno_compiler())

                local_exe.parent.mkdir(parents=True)
                local_exe.write_text("mock iscc local", encoding="utf-8")
                self.assertEqual(publish_win.find_inno_compiler(), str(local_exe))

                pf_exe.parent.mkdir(parents=True)
                pf_exe.write_text("mock iscc pf", encoding="utf-8")
                self.assertEqual(publish_win.find_inno_compiler(), str(pf_exe))

                pf86_exe.parent.mkdir(parents=True)
                pf86_exe.write_text("mock iscc pf86", encoding="utf-8")
                self.assertEqual(publish_win.find_inno_compiler(), str(pf86_exe))

    def test_restore_native_without_archive_passes_no_null_candidates(self) -> None:
        with _temp_dir() as root:
            (root / "eng").mkdir()
            (root / "eng" / "native-dependencies.json").write_text(
                json.dumps({"schemaVersion": 1, "win-x64": {"version": "mock"}}),
                encoding="utf-8",
            )
            seen_candidates: list[Any] = []

            def fake_restore(
                _root: Path,
                _spec: dict[str, Any],
                *,
                archive_candidates: list[Any],
                evidence_path: str | None = None,
                check_windows: bool = True,
            ) -> dict[str, Any]:
                del evidence_path, check_windows
                seen_candidates.extend(archive_candidates)
                return {"version": "mock", "sourceKind": "download"}

            res = restore_native.run_restore_native(
                root,
                check_windows=False,
                env_initializer=lambda _r: None,
                restorer=fake_restore,
            )
            self.assertEqual(res["sourceKind"], "download")
            self.assertEqual(seen_candidates, [])

    def test_profiles_artifacts_and_tool_discovery(self) -> None:
        with _temp_dir() as fixture:
            full = self._run_case(fixture, "default-full")
            self._assert_metadata(full, "Full", False, "built")
            self._assert_artifacts(full, msi=True, inno=True)
            self.assertEqual(sum(1 for c in full["calls"] if c.startswith("iscc ")), 1)

            candidate = self._run_case(fixture, "candidate-inno-present", profile="candidate")
            self._assert_metadata(candidate, "Candidate", True, "skipped-profile")
            self._assert_artifacts(candidate, msi=True, inno=False)
            self.assertEqual(
                [c for c in candidate["calls"] if c.startswith(("discover iscc", "inno-probe ", "iscc "))],
                [],
            )
            self.assertEqual(sum(1 for c in candidate["calls"] if c.startswith("wix build ")), 1)
            self.assertEqual(
                [c for c in candidate["calls"] if c.startswith("wix extension ")],
                ["wix extension add -g WixToolset.UI.wixext/6.0.2"],
            )
            self.assertEqual(
                sum(
                    1
                    for c in candidate["calls"]
                    if c.startswith("wix build ") and "-ext WixToolset.UI.wixext/6.0.2 -ct 2 " in c
                ),
                1,
            )
            self.assertEqual(sum(1 for c in candidate["calls"] if c == "native-restore"), 1)
            self.assertEqual(
                sum(1 for c in candidate["calls"] if c.startswith("dotnet publish ") and "--self-contained" in c),
                1,
            )
            self.assertEqual(
                sum(1 for line in candidate["output"] if "Skipping setup.exe (Candidate profile" in line),
                1,
            )

            no_restore = self._run_case(fixture, "candidate-no-restore", profile="Candidate", no_restore=True)
            self.assertIsNone(no_restore["error"])
            self.assertEqual(
                sum(
                    1
                    for c in no_restore["calls"]
                    if c.startswith("dotnet publish ") and c.endswith(" --no-restore")
                ),
                1,
            )
            self._assert_artifacts(no_restore, msi=True, inno=False)

            optional = self._run_case(fixture, "default-full-wix-missing", wix=False)
            self._assert_metadata(optional, "Full", False, "built")
            self._assert_artifacts(optional, msi=False, inno=True)
            self.assertEqual(optional["metadata"]["stageSeconds"]["msi"], 0)

            unavailable = self._run_case(fixture, "full-inno-unavailable", profile="fUlL", inno=False)
            self._assert_metadata(unavailable, "Full", False, "unavailable")
            self._assert_artifacts(unavailable, msi=True, inno=False)
            self.assertTrue(any(c.startswith("inno-probe ") for c in unavailable["calls"]))

    def test_failure_gates_and_invalid_native_lock(self) -> None:
        with _temp_dir() as fixture:
            missing_candidate = self._run_case(fixture, "candidate-wix-missing", profile="Candidate", wix=False)
            self.assertIsNotNone(missing_candidate["error"])
            self.assertEqual(missing_candidate["markers"], [])
            self.assertEqual(
                [c for c in missing_candidate["calls"] if c.startswith(("discover iscc", "inno-probe ", "iscc "))],
                [],
            )

            full_req_missing = self._run_case(fixture, "full-required-wix-missing", profile="Full", require_msi=True, wix=False)
            self.assertIsNotNone(full_req_missing["error"])
            self.assertEqual(full_req_missing["markers"], [])

            for failure in ("native", "publish", "extension", "msi", "msi-missing-output", "checksums"):
                with self.subTest(failure=failure):
                    failed = self._run_case(fixture, f"candidate-failure-{failure}", profile="Candidate", failure=failure)
                    self.assertIsNotNone(failed["error"])
                    self.assertEqual(failed["markers"], [])
                    self.assertEqual(
                        [c for c in failed["calls"] if c.startswith(("discover iscc", "inno-probe ", "iscc "))],
                        [],
                    )
                    if failure == "native":
                        self.assertFalse(any(c.startswith("dotnet publish ") for c in failed["calls"]))
                    if failure == "publish":
                        self.assertFalse(any(c.startswith("wix ") for c in failed["calls"]))
                    if failure == "extension":
                        self.assertFalse(any(c.startswith("wix build ") for c in failed["calls"]))

            for failure in ("inno", "inno-missing-output"):
                with self.subTest(failure=failure):
                    failed = self._run_case(fixture, f"full-failure-{failure}", failure=failure)
                    self.assertIsNotNone(failed["error"])
                    self.assertEqual(failed["markers"], [])
                    self.assertFalse((failed["release"] / "SHA256SUMS-win-x64.txt").exists())

            invalid_lock = self._run_case(fixture, "candidate-invalid-native-lock", profile="Candidate", schema_version=2)
            self.assertIsNotNone(invalid_lock["error"])
            self.assertEqual(invalid_lock["markers"], [])
            self.assertFalse(
                any(c == "native-restore" or c.startswith("dotnet publish ") for c in invalid_lock["calls"])
            )


if __name__ == "__main__":
    unittest.main()
