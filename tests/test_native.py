"""Offline unit tests for locked Windows native dependency restore (migrated from tests/Native.Tests.ps1)."""

from __future__ import annotations

import hashlib
import importlib.util
import io
import json
import os
import shutil
import stat
import struct
import sys
import tempfile
import unittest
import uuid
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


project_root = _load("eng/project_root.py", "handy_eng_project_root")
native_dep = _load("eng/native_dependency.py", "handy_eng_native_dependency")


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
    raw = tempfile.mkdtemp(prefix="handy-native-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


def _create_dir_link(link_path: Path, target_path: Path) -> None:
    if os.name == "nt":
        import _winapi

        _winapi.CreateJunction(str(target_path), str(link_path))
    else:
        link_path.symlink_to(target_path, target_is_directory=True)


def _remove_dir_link(link_path: Path) -> None:
    if os.name == "nt":
        os.rmdir(link_path)
    else:
        link_path.unlink()


def _make_listing(members: Sequence[str] = ("libmpv-2.dll",)) -> str:
    records = [f"Path = {member}\nSize = 512\nAttributes = A\n" for member in members]
    return "7-Zip offline fixture\nPath = C:\\ignored\\archive-header.7z\nType = 7z\n\n----------\n" + "\n".join(records)


def _make_pe_bytes(*, machine: int = 0x8664, pe_offset: int = 128, characteristics: int = 0x2000) -> bytes:
    buf = bytearray(512)
    buf[0] = 0x4D
    buf[1] = 0x5A
    struct.pack_into("<I", buf, 0x3C, pe_offset)
    if pe_offset + 24 <= len(buf):
        struct.pack_into("<IH", buf, pe_offset, 0x00004550, machine)
        struct.pack_into("<H", buf, pe_offset + 22, characteristics)
    return bytes(buf)


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


class _NativeMock:
    def __init__(self, archive_bytes: bytes, dll_bytes: bytes, spec: dict[str, Any]) -> None:
        self.archive_bytes = archive_bytes
        self.dll_bytes = dll_bytes
        self.spec = spec
        self.reset()

    def reset(self) -> None:
        self.listing = _make_listing()
        self.extracted_bytes = self.dll_bytes
        self.download_bytes = self.archive_bytes
        self.download_failure = False
        self.extract_failure = False
        self.list_failure = False
        self.downloads = 0
        self.extract_calls = 0

    def sevenzip_runner(self, test: unittest.TestCase, args: Sequence[str]) -> tuple[int, str, str]:
        argv = list(args)
        test.assertIn("--", argv)
        if argv[1] == "l":
            test.assertIn("-slt", argv)
            if self.list_failure:
                return 9, "mock-sensitive-output", "mock-sensitive-output"
            return 0, self.listing, ""
        test.assertEqual(argv[1], "x")
        test.assertEqual(argv[-1], self.spec["dllFileName"])
        test.assertIn("-spd", argv)
        self.extract_calls += 1
        out_dir = Path(next(arg[2:] for arg in argv if arg.startswith("-o")))
        (out_dir / self.spec["dllFileName"]).write_bytes(self.extracted_bytes)
        if self.extract_failure:
            return 2, "mock-sensitive-output", "mock-sensitive-output"
        return 0, "mock-success-output must not escape the receipt", ""

    def downloader(self, test: unittest.TestCase, url: str, path: Path, max_bytes: int) -> None:
        test.assertEqual(url, self.spec["sourceUrl"])
        test.assertEqual(max_bytes, self.spec["archiveBytes"])
        self.downloads += 1
        path.write_bytes(self.download_bytes)
        if self.download_failure:
            raise native_dep.NativeDependencyError("Mock HTTPS download failed; partial evidence retained.")


class NativeDependencyContractTests(unittest.TestCase):
    def setUp(self) -> None:
        env_patcher = mock.patch.dict(os.environ, {}, clear=False)
        env_patcher.start()
        self.addCleanup(env_patcher.stop)
        os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)
        self.archive_bytes = b"offline-reviewed-archive-fixture"
        self.dll_bytes = _make_pe_bytes()
        self.spec: dict[str, Any] = {
            "name": "libmpv",
            "version": "offline-test",
            "sourceUrl": "https://example.invalid/reviewed.7z",
            "sourcePage": "https://example.invalid/reviewed.7z/download",
            "archiveFileName": "reviewed.7z",
            "archiveSha256": _sha256_bytes(self.archive_bytes),
            "archiveBytes": len(self.archive_bytes),
            "dllFileName": "libmpv-2.dll",
            "dllSha256": _sha256_bytes(self.dll_bytes),
            "dllBytes": len(self.dll_bytes),
            "peMachine": "0x8664",
            "destination": "src/media/runtimes/win-x64/native/libmpv-2.dll",
        }
        self.mock = _NativeMock(self.archive_bytes, self.dll_bytes, self.spec)

    def _git(self, empty_git: Path, directory: Path, *args: str) -> None:
        code, _, err = project_root.default_git_runner(
            directory,
            (
                "-c",
                f"init.templateDir={empty_git}",
                "-c",
                f"core.hooksPath={empty_git}",
                "-c",
                "filter.lfs.process=",
                "-c",
                "filter.lfs.smudge=",
                "-c",
                "filter.lfs.required=false",
                "-c",
                "commit.gpgsign=false",
                "-c",
                "tag.gpgsign=false",
                "-c",
                "core.fsmonitor=false",
                *args,
            ),
        )
        if code != 0:
            raise RuntimeError(f"git {args} failed ({code}): {err.decode('utf-8', 'replace')}")

    def _new_checkout(self, fixture: Path, empty_git: Path, name: str) -> Path:
        self.mock.reset()
        directory = fixture / name
        directory.mkdir(parents=True)
        self._git(empty_git, directory, "init", "--quiet")
        return directory

    def _set_warm_archive(self, checkout: Path) -> Path:
        cache = checkout / ".harness-cache" / "windows-x64" / "native" / self.spec["archiveSha256"]
        cache.mkdir(parents=True)
        path = cache / self.spec["archiveFileName"]
        path.write_bytes(self.archive_bytes)
        return path

    def _set_destination(self, checkout: Path, data: bytes) -> Path:
        path = checkout / self.spec["destination"]
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        return path

    def _restore(
        self,
        checkout: Path,
        spec: dict[str, Any] | None = None,
        *,
        archive_candidates: Sequence[str] = (),
        evidence_path: str | None = None,
    ) -> dict[str, Any]:
        return native_dep.restore_native_dependency(
            checkout,
            self.spec if spec is None else spec,
            archive_candidates=archive_candidates,
            evidence_path=evidence_path,
            check_windows=False,
            sevenzip_path="7z",
            sevenzip_runner=lambda args: self.mock.sevenzip_runner(self, args),
            downloader=lambda url, path, max_b: self.mock.downloader(self, url, path, max_b),
        )

    def _assert_failure_evidence(self, checkout: Path, stage: str) -> Path:
        files = list((checkout / ".harness" / "native").rglob("failure.json"))
        self.assertEqual(len(files), 1)
        receipt = json.loads(files[0].read_text(encoding="utf-8"))
        self.assertEqual(receipt["stage"], stage)
        self.assertEqual(receipt["archiveSha256"], self.spec["archiveSha256"])
        return files[0].parent

    def _assert_fails(self, action: Any, pattern: str) -> None:
        with self.assertRaisesRegex(native_dep.NativeDependencyError, pattern) as ctx:
            action()
        self.assertNotIn("mock-sensitive-output", str(ctx.exception))

    def test_reuse_warm_download_candidates_and_legacy_cache(self) -> None:
        with _temp_dir() as fixture:
            empty_git = fixture / "empty-git-template"
            empty_git.mkdir()

            # Identical destination reused without archive/network/extractor.
            checkout = self._new_checkout(fixture, empty_git, "existing")
            self._set_destination(checkout, self.dll_bytes)
            receipt_path = checkout / ".harness" / "request" / "native-dependency.json"
            res = self._restore(checkout, evidence_path=str(receipt_path))
            self.assertEqual(res["sourceKind"], "existing-destination")
            self.assertEqual(res["destination"], self.spec["destination"])
            self._restore(checkout, evidence_path=str(receipt_path))
            self.assertEqual(self.mock.downloads, 0)
            self.assertEqual(self.mock.extract_calls, 0)

            # Changed destination is preserved.
            checkout = self._new_checkout(fixture, empty_git, "existing-mismatch")
            dest = self._set_destination(checkout, bytes([1, 2, 3]))
            self._assert_fails(lambda: self._restore(checkout), "checksum or size mismatch")
            self.assertEqual(len(dest.read_bytes()), 3)
            self.assertEqual(self.mock.downloads, 0)

            # Warm verified archive reused and final DLL verified.
            checkout = self._new_checkout(fixture, empty_git, "warm")
            archive = self._set_warm_archive(checkout)
            res = self._restore(checkout)
            self.assertEqual(res["sourceKind"], "warm-cache")
            self.assertEqual(self.mock.downloads, 0)
            self.assertEqual(self.mock.extract_calls, 1)
            native_dep.assert_native_file(checkout / self.spec["destination"], self.spec["dllBytes"], self.spec["dllSha256"], pe_x64=True)
            native_dep.assert_native_file(archive, self.spec["archiveBytes"], self.spec["archiveSha256"])

            # Legacy verified archive imported without moving old evidence.
            checkout = self._new_checkout(fixture, empty_git, "legacy-cache")
            legacy = checkout / ".harness" / "native" / self.spec["archiveSha256"] / self.spec["archiveFileName"]
            legacy.parent.mkdir(parents=True)
            legacy.write_bytes(self.archive_bytes)
            res = self._restore(checkout)
            self.assertEqual(res["sourceKind"], "candidate-archive")
            self.assertEqual(self.mock.downloads, 0)
            native_dep.assert_native_file(legacy, self.spec["archiveBytes"], self.spec["archiveSha256"])

            # Verified candidate archive copied without mutation.
            checkout = self._new_checkout(fixture, empty_git, "candidate")
            supplier = fixture / "supplier.7z"
            supplier.write_bytes(self.archive_bytes)
            res = self._restore(checkout, archive_candidates=[str(supplier)])
            self.assertEqual(res["sourceKind"], "candidate-archive")
            self.assertEqual(self.mock.downloads, 0)
            native_dep.assert_native_file(supplier, self.spec["archiveBytes"], self.spec["archiveSha256"])

            # Mismatching warm archive fails without overwrite or fallback.
            checkout = self._new_checkout(fixture, empty_git, "bad-warm")
            archive = self._set_warm_archive(checkout)
            archive.write_bytes(bytes([9, 8, 7]))
            self._assert_fails(lambda: self._restore(checkout), "checksum or size mismatch")
            self.assertEqual(len(archive.read_bytes()), 3)
            self.assertEqual(self.mock.downloads, 0)
            self._assert_failure_evidence(checkout, "archive-validation")

            # Downloaded checksum mismatch retains partial evidence.
            checkout = self._new_checkout(fixture, empty_git, "bad-download-hash")
            corrupted = bytearray(self.archive_bytes)
            corrupted[0] = 0xFF
            self.mock.download_bytes = bytes(corrupted)
            self._assert_fails(lambda: self._restore(checkout), "checksum or size mismatch")
            attempt = self._assert_failure_evidence(checkout, "archive-validation")
            self.assertTrue((attempt / "reviewed.7z.partial").is_file())
            self.assertFalse((checkout / self.spec["destination"]).exists())

            # Successful download produces one provenance receipt.
            checkout = self._new_checkout(fixture, empty_git, "download")
            res = self._restore(checkout)
            self.assertEqual(res["sourceKind"], "download")
            self.assertEqual(self.mock.downloads, 1)
            self.assertEqual(res["sourceUrl"], self.spec["sourceUrl"])
            self.assertEqual(res["dllSha256"], self.spec["dllSha256"])

            # Changed receipt preserved without overwrite.
            checkout = self._new_checkout(fixture, empty_git, "receipt-mismatch")
            self._set_destination(checkout, self.dll_bytes)
            receipt_file = checkout / ".harness" / "request" / "receipt.json"
            receipt_file.parent.mkdir(parents=True)
            receipt_file.write_text("unknown receipt", encoding="utf-8")
            self._assert_fails(lambda: self._restore(checkout, evidence_path=str(receipt_file)), "receipt differs")
            self.assertEqual(receipt_file.read_text(encoding="utf-8"), "unknown receipt")

    def test_two_independent_clones_share_primary_archive_and_isolate_extraction(self) -> None:
        with _temp_dir() as fixture:
            empty_git = fixture / "empty-git-template"
            empty_git.mkdir()
            primary = self._new_checkout(fixture, empty_git, "canonical-archive-primary")
            canonical_origin = "https://github.com/Belgian-Coder/HandyPlayer.git"
            self._git(empty_git, primary, "config", "remote.origin.url", canonical_origin)
            (primary / "eng").mkdir()
            (primary / "eng" / "release-targets.json").write_text(
                json.dumps(
                    {
                        "schemaVersion": 1,
                        "project": "HandyPlayer",
                        "worktreeDirectory": ".wt",
                        "targets": {"win-x64": {}, "win-x64-second": {}},
                    }
                ),
                encoding="utf-8",
                newline="\n",
            )
            self._git(empty_git, primary, "add", "eng/release-targets.json")
            self._git(
                empty_git,
                primary,
                "-c",
                "user.name=Cache Fixture",
                "-c",
                "user.email=fixture@example.invalid",
                "commit",
                "--quiet",
                "-m",
                "Native cache fixture",
            )

            with mock.patch.dict(os.environ, {"BUILD_RELEASE_PROJECT_ROOT": str(primary)}, clear=False):
                for target in ("win-x64", "win-x64-second"):
                    checkout = primary / ".wt" / f"release-{target}"
                    self._git(
                        empty_git,
                        primary,
                        "clone",
                        "--quiet",
                        "--no-hardlinks",
                        f"--template={empty_git}",
                        str(primary),
                        str(checkout),
                    )
                    self._git(empty_git, checkout, "config", "remote.origin.url", canonical_origin)
                    (checkout / ".request-release-owner.json").write_text(
                        json.dumps(
                            {
                                "owner": "request-release",
                                "version": 1,
                                "project": "HandyPlayer",
                                "target": target,
                                "root": str(primary),
                            }
                        ),
                        encoding="utf-8",
                        newline="\n",
                    )
                    self.mock.reset()
                    res = self._restore(checkout)
                    if target == "win-x64":
                        self.assertEqual(res["sourceKind"], "download")
                        self.assertEqual(self.mock.downloads, 1)
                    else:
                        self.assertEqual(res["sourceKind"], "warm-cache")
                        self.assertEqual(self.mock.downloads, 0)
                    self.assertEqual(len(list((checkout / ".harness" / "native").rglob("receipt.json"))), 1)
                    self.assertFalse((checkout / ".harness-cache" / "windows-x64" / "native").exists())

            native_dep.assert_native_file(
                primary / ".harness-cache" / "windows-x64" / "native" / self.spec["archiveSha256"] / self.spec["archiveFileName"],
                self.spec["archiveBytes"],
                self.spec["archiveSha256"],
            )
            self.assertFalse((primary / ".harness" / "native").exists())

    def test_stream_archive_member_pe_and_failure_evidence_guards(self) -> None:
        # Bounded stream rejects excess bytes without writing beyond limit.
        src = io.BytesIO(bytes([1, 2, 3, 4]))
        dst = io.BytesIO()
        self._assert_fails(lambda: native_dep.copy_limited_stream(src, dst, 3), "exceeded the locked size")
        self.assertLessEqual(dst.tell(), 3)

        # Archive header Path ignored and safe nested files accepted.
        listing = _make_listing(("include", "include/mpv.h", "libmpv-2.dll")).replace(
            r"C:\ignored\archive-header.7z",
            r"..\not-a-member",
        )
        self.assertEqual(native_dep.parse_7zip_archive_member(listing, "libmpv-2.dll"), "libmpv-2.dll")

        # Duplicate, case-colliding, missing, nested, and missing-section listings rejected.
        self._assert_fails(
            lambda: native_dep.parse_7zip_archive_member(_make_listing(("libmpv-2.dll", "LIBMPV-2.DLL")), "libmpv-2.dll"),
            "Duplicate archive member",
        )
        self._assert_fails(
            lambda: native_dep.parse_7zip_archive_member(_make_listing(("include/mpv.h", "INCLUDE/mpv.h", "libmpv-2.dll")), "libmpv-2.dll"),
            "Duplicate archive member",
        )
        self._assert_fails(
            lambda: native_dep.parse_7zip_archive_member(_make_listing(("include/mpv.h",)), "libmpv-2.dll"),
            "exactly one root",
        )
        self._assert_fails(
            lambda: native_dep.parse_7zip_archive_member(_make_listing(("nested/libmpv-2.dll",)), "libmpv-2.dll"),
            "exactly one root",
        )
        self._assert_fails(
            lambda: native_dep.parse_7zip_archive_member("Path = libmpv-2.dll", "libmpv-2.dll"),
            "member section is missing",
        )
        for metadata in ("Symbolic Link = target", "Hard Link = target", "Attributes = A_ lrwxrwxrwx", "Mode = lrwxrwxrwx"):
            bad_listing = f"Path = ignored.7z\n----------\nPath = libmpv-2.dll\n{metadata}\n"
            self._assert_fails(
                lambda text=bad_listing: native_dep.parse_7zip_archive_member(text, "libmpv-2.dll"),
                "links and reparse members",
            )

        with _temp_dir() as fixture:
            empty_git = fixture / "empty-git-template"
            empty_git.mkdir()

            # Unsafe archive members rejected before extraction.
            for member in (
                "../escape",
                "dir/../escape",
                "/absolute",
                r"\\server\share\x",
                r"C:\escape",
                "file:stream",
                "NUL.txt",
                "dir./file",
            ):
                with self.subTest(member=member):
                    checkout = self._new_checkout(fixture, empty_git, f"unsafe-member-{uuid.uuid4().hex}")
                    self._set_warm_archive(checkout)
                    self.mock.listing = _make_listing((member, "libmpv-2.dll"))
                    self._assert_fails(lambda c=checkout: self._restore(c), "Unsafe")
                    self.assertEqual(self.mock.extract_calls, 0)
                    self._assert_failure_evidence(checkout, "archive-listing")

            # Wrong PE machine rejected even when hash and size match lock.
            checkout = self._new_checkout(fixture, empty_git, "wrong-machine")
            self._set_warm_archive(checkout)
            wrong_dll = _make_pe_bytes(machine=0x014C)
            self.mock.extracted_bytes = wrong_dll
            wrong_spec = {**self.spec, "dllSha256": _sha256_bytes(wrong_dll)}
            self._assert_fails(lambda: self._restore(checkout, wrong_spec), "valid x64 PE header")
            self.assertFalse((checkout / self.spec["destination"]).exists())
            self._assert_failure_evidence(checkout, "extraction")

            # Invalid PE offsets and non-DLL executables rejected.
            checkout = self._new_checkout(fixture, empty_git, "bad-pe")
            for kind, pe_bytes in (
                ("offset", _make_pe_bytes(pe_offset=4294967280)),
                ("not-dll", _make_pe_bytes(characteristics=0)),
            ):
                pe_path = checkout / f"{kind}.dll"
                pe_path.write_bytes(pe_bytes)
                self._assert_fails(
                    lambda p=pe_path, b=pe_bytes: native_dep.assert_native_file(p, len(b), _sha256_bytes(b), pe_x64=True),
                    "Native",
                )

            # Download, extract, and list failures retain evidence and hide raw output.
            checkout = self._new_checkout(fixture, empty_git, "download-failure")
            self.mock.download_failure = True
            self._assert_fails(lambda: self._restore(checkout), "HTTPS download failed")
            attempt = self._assert_failure_evidence(checkout, "download")
            self.assertTrue((attempt / "reviewed.7z.partial").is_file())

            checkout = self._new_checkout(fixture, empty_git, "extract-failure")
            self._set_warm_archive(checkout)
            self.mock.extract_failure = True
            self._assert_fails(lambda: self._restore(checkout), r"7-Zip failed.*exit 2")
            attempt = self._assert_failure_evidence(checkout, "extraction")
            self.assertTrue((attempt / "extracted" / "libmpv-2.dll").is_file())

            checkout = self._new_checkout(fixture, empty_git, "list-failure")
            self._set_warm_archive(checkout)
            self.mock.list_failure = True
            self._assert_fails(lambda: self._restore(checkout), r"7-Zip failed.*exit 9")
            self.assertEqual(self.mock.extract_calls, 0)

    def test_unsafe_destination_receipt_escape_and_junction_refusals(self) -> None:
        with _temp_dir() as fixture:
            empty_git = fixture / "empty-git-template"
            empty_git.mkdir()

            checkout = self._new_checkout(fixture, empty_git, "unsafe-destination")
            for dest in ("../libmpv-2.dll", r"C:\libmpv-2.dll", "/libmpv-2.dll", "src:stream/libmpv-2.dll"):
                bad_spec = {**self.spec, "destination": dest}
                self._assert_fails(lambda s=bad_spec: self._restore(checkout, s), "Unsafe")
            self._assert_fails(
                lambda: self._restore(checkout, evidence_path=str(fixture / "escaped.json")),
                "remain inside CheckoutRoot",
            )
            self.assertFalse((checkout / ".harness").exists())

            target = fixture / "junction-target"
            target.mkdir()
            for kind, rel_name in (
                ("destination", "src"),
                ("cache", ".harness"),
                ("receipt", "request"),
                ("checkout", "redirected"),
            ):
                with self.subTest(kind=kind):
                    j_checkout = self._new_checkout(fixture, empty_git, f"junction-{kind}")
                    link = j_checkout / rel_name
                    _create_dir_link(link, target)
                    try:
                        if kind == "checkout":
                            self._assert_fails(lambda lnk=link: self._restore(lnk), "Links and reparse points")
                        elif kind == "receipt":
                            self._assert_fails(
                                lambda c=j_checkout, lnk=link: self._restore(c, evidence_path=str(lnk / "receipt.json")),
                                "Links and reparse points",
                            )
                        else:
                            self._assert_fails(lambda c=j_checkout: self._restore(c), "Links and reparse points")
                    finally:
                        _remove_dir_link(link)
            self.assertEqual(list(target.iterdir()), [])


if __name__ == "__main__":
    unittest.main()
