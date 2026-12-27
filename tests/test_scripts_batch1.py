"""Offline unit tests for HandyPlayer Batch 1 Python script migrations."""

from __future__ import annotations

import contextlib
import hashlib
import importlib.util
import io
import json
import os
import py_compile
import struct
import subprocess
import sys
import tempfile
import time
import unittest
import zipfile
from pathlib import Path
from types import ModuleType
from typing import Any
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent

ALL_BATCH1_SCRIPTS = (
    "harness_env.py",
    "validate.py",
    "publish_win.py",
    "publish_mac.py",
    "publish_linux.py",
    "benchmarks/measure_windows_msi.py",
    "benchmarks/run_benchmarks.py",
    "eng/native_dependency.py",
    "eng/project_root.py",
    "eng/publish_draft.py",
    "eng/windows_tools.py",
    "eng/check_branch.py",
    "eng/release.py",
    "eng/restore_native.py",
    "eng/restore_tools.py",
    "eng/smoke_windows.py",
    "eng/verify_windows_package.py",
)

ALL_CHECKED_FILES = (*ALL_BATCH1_SCRIPTS, "tests/test_scripts_batch1.py")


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
harness_env = _load("harness_env.py", "handy_harness_env")
windows_tools = _load("eng/windows_tools.py", "handy_eng_windows_tools")
native_dep = _load("eng/native_dependency.py", "handy_eng_native_dependency")
restore_native = _load("eng/restore_native.py", "test_eng_restore_native")
restore_tools = _load("eng/restore_tools.py", "test_eng_restore_tools")
publish_draft = _load("eng/publish_draft.py", "handy_eng_publish_draft")
verify_pkg = _load("eng/verify_windows_package.py", "handy_eng_verify_windows_package")
validate = _load("validate.py", "test_validate")
publish_win = _load("publish_win.py", "test_publish_win")
publish_mac = _load("publish_mac.py", "test_publish_mac")
publish_linux = _load("publish_linux.py", "test_publish_linux")
measure_msi = _load("benchmarks/measure_windows_msi.py", "test_measure_windows_msi")
run_bench = _load("benchmarks/run_benchmarks.py", "test_run_benchmarks")
release = _load("eng/release.py", "test_eng_release")
smoke_win = _load("eng/smoke_windows.py", "test_eng_smoke_windows")
check_branch = _load("eng/check_branch.py", "test_eng_check_branch")


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _make_pe_dll_bytes(*, dos_magic: int = 0x5A4D, machine: int = 0x8664, characteristics: int = 0x2000) -> bytes:
    buf = bytearray(256)
    struct.pack_into("<H", buf, 0, dos_magic)
    struct.pack_into("<I", buf, 0x3C, 0x80)
    struct.pack_into("<IH", buf, 0x80, 0x00004550, machine)
    struct.pack_into("<H", buf, 0x80 + 22, characteristics)
    return bytes(buf)


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


class ScriptHygieneTests(unittest.TestCase):
    def test_utf8_no_bom_lf_and_compile(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            for idx, rel in enumerate(ALL_CHECKED_FILES):
                path = REPO_ROOT / rel
                raw = path.read_bytes()
                self.assertFalse(raw.startswith(b"\xef\xbb\xbf"), f"BOM found in {rel}")
                self.assertNotIn(b"\r", raw, f"CR byte found in {rel}")
                raw.decode("utf-8", "strict")
                cfile = Path(tmp) / f"check_{idx}.pyc"
                py_compile.compile(str(path), cfile=str(cfile), doraise=True)

    def test_cli_help_from_other_cwd(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            for rel in ALL_BATCH1_SCRIPTS:
                script = REPO_ROOT / rel
                proc = subprocess.run(
                    [sys.executable, "-B", str(script), "--help"],
                    cwd=tmp,
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    check=False,
                    creationflags=_creation_flags(),
                )
                self.assertEqual(proc.returncode, 0, f"{rel} --help failed: {proc.stderr}")
                self.assertIn("usage:", proc.stdout.lower(), f"{rel} missing usage output")


class ProjectRootTests(unittest.TestCase):
    def test_credential_free_origin(self) -> None:
        self.assertTrue(project_root.credential_free_origin("https://github.com/Belgian-Coder/HandyPlayer.git"))
        self.assertTrue(project_root.credential_free_origin("git@github.com:Belgian-Coder/HandyPlayer.git"))
        cred = "user" + ":" + "secret"
        self.assertFalse(project_root.credential_free_origin(f"https://{cred}@github.com/org/repo.git"))
        self.assertFalse(project_root.credential_free_origin("https://github.com/org/repo.git?token=abc"))
        self.assertFalse(project_root.credential_free_origin("https://github.com/org/repo.git#frag"))
        self.assertFalse(project_root.credential_free_origin("http://github.com/org/repo.git"))
        self.assertFalse(project_root.credential_free_origin("https://github.com/org/repo.git\n"))

    def test_safe_worktree_directory(self) -> None:
        self.assertEqual(project_root.safe_worktree_directory(".wt"), ".wt")
        self.assertEqual(project_root.safe_worktree_directory("work/trees"), "work/trees")
        for bad in ("", "/abs", "..", "a/../b", ".git", "CON", "NUL.txt", "trail.", "trail ", "a\\b", "a:b"):
            with self.assertRaises(project_root.InvalidProjectRoot, msg=bad):
                project_root.safe_worktree_directory(bad)

    def test_assert_owner_rejects_bool_version(self) -> None:
        project_root.assert_owner(
            {"owner": "request-release", "version": 1, "project": "HandyPlayer"},
            ("owner", "version", "project"),
            "outer",
        )
        with self.assertRaises(project_root.InvalidProjectRoot):
            project_root.assert_owner(
                {"owner": "request-release", "version": True, "project": "HandyPlayer"},
                ("owner", "version", "project"),
                "outer",
            )

    def test_read_project_json_rejects_duplicate_keys(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            (root / "dup.json").write_text('{"a": 1, "a": 2}\n', encoding="utf-8")
            with self.assertRaises(project_root.InvalidProjectRoot):
                project_root.read_project_json(root, "dup.json", "dup")

    def test_select_root_independent_clone(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp).resolve()
            hint = base / "primary"
            default_root = base / "default"
            checkout = hint / ".wt" / "release-win-x64"
            for d in (hint, default_root, checkout / ".git", checkout / "eng"):
                d.mkdir(parents=True)
            manifest = {
                "schemaVersion": 1,
                "project": "HandyPlayer",
                "worktreeDirectory": ".wt",
                "targets": {"win-x64": {}},
            }
            (checkout / "eng" / "release-targets.json").write_text(json.dumps(manifest), encoding="utf-8")
            marker = {
                "owner": "request-release",
                "version": 1,
                "project": "HandyPlayer",
                "target": "win-x64",
                "root": str(hint),
            }
            (checkout / ".request-release-owner.json").write_text(json.dumps(marker), encoding="utf-8")

            def fake_git(root: Path, args: tuple[str, ...]) -> tuple[int, bytes, bytes]:
                if args == ("rev-parse", "--show-toplevel"):
                    return 0, f"{root}\n".encode(), b""
                if "remote.origin.url" in args:
                    return 0, b"https://github.com/Belgian-Coder/HandyPlayer.git\0", b""
                return 1, b"", b"unexpected"

            selected = project_root.select_root(str(checkout), str(default_root), str(hint), runner=fake_git)
            self.assertEqual(selected, str(hint))

            def mismatch_git(root: Path, args: tuple[str, ...]) -> tuple[int, bytes, bytes]:
                if args == ("rev-parse", "--show-toplevel"):
                    return 0, f"{root}\n".encode(), b""
                if "remote.origin.url" in args:
                    url = "a.git" if root == hint else "b.git"
                    return 0, f"https://github.com/Belgian-Coder/{url}\0".encode(), b""
                return 1, b"", b""

            with self.assertRaises(project_root.InvalidProjectRoot):
                project_root.select_root(str(checkout), str(default_root), str(hint), runner=mismatch_git)

    def test_is_fully_qualified_and_trailing_slash_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            self.assertTrue(project_root.is_fully_qualified_path(str(root)))
            self.assertEqual(project_root.assert_project_directory(str(root)), root)
            with self.assertRaises(project_root.InvalidProjectRoot):
                project_root.assert_project_directory(str(root) + os.sep)
        if os.name == "nt":
            self.assertFalse(project_root.is_fully_qualified_path(r"\relative\from\drive"))
            self.assertFalse(project_root.is_fully_qualified_path(r"C:relative\dir"))
            self.assertTrue(project_root.is_fully_qualified_path(r"C:\abs\dir"))
            self.assertTrue(project_root.is_fully_qualified_path(r"\\server\share\dir"))
            with self.assertRaises(project_root.InvalidProjectRoot):
                project_root.assert_project_directory(r"\relative\from\drive")
            with self.assertRaises(project_root.InvalidProjectRoot):
                project_root.assert_project_state_directory(r"\relative\from\drive")

    def test_exclusive_lock_persistence_and_ps1_interop(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            lock_path = Path(tmp).resolve() / "shared.lock"
            handle = project_root.open_exclusive_lock(lock_path)
            try:
                self.assertTrue(lock_path.is_file())
                with self.assertRaises(BlockingIOError):
                    project_root.open_exclusive_lock(lock_path)
            finally:
                project_root.close_exclusive_lock(handle)
            # Lock file stays on disk and can be immediately re-acquired.
            self.assertTrue(lock_path.is_file())
            reacquired = project_root.open_exclusive_lock(lock_path)
            project_root.close_exclusive_lock(reacquired)

            if os.name == "nt":
                env = {**os.environ, "HANDY_TEST_LOCK": str(lock_path)}
                holder = subprocess.Popen(
                    [
                        "powershell.exe",
                        "-NoProfile",
                        "-Command",
                        "$f=[IO.File]::Open($env:HANDY_TEST_LOCK,'OpenOrCreate','ReadWrite','None');"
                        "[Console]::Out.WriteLine('LOCKED');[Console]::Out.Flush();"
                        "$null=[Console]::In.ReadLine();$f.Close()",
                    ],
                    env=env,
                    stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    creationflags=_creation_flags(),
                )
                try:
                    assert holder.stdout is not None
                    self.assertEqual(holder.stdout.readline().strip(), "LOCKED")
                    with self.assertRaises(BlockingIOError):
                        project_root.open_exclusive_lock(lock_path)
                finally:
                    holder.communicate("\n", timeout=10)
                after_ps = project_root.open_exclusive_lock(lock_path)
                project_root.close_exclusive_lock(after_ps)


class HarnessEnvTests(unittest.TestCase):
    def test_plan_harness_env_cross_platform(self) -> None:
        win = harness_env.plan_harness_env(
            r"D:\Projects\HandyPlayer\.wt\feature",
            primary_root=r"D:\Projects\HandyPlayer",
            platform_name="windows",
            architecture="x64",
            environ={},
        )
        self.assertEqual(
            win.env,
            {
                "NUGET_PACKAGES": r"D:\Projects\HandyPlayer\.harness-cache\windows-x64\packages",
                "NUGET_SCRATCH": r"D:\Projects\HandyPlayer\.harness-cache\windows-x64\scratch",
                "NUGET_HTTP_CACHE_PATH": r"D:\Projects\HandyPlayer\.harness-cache\windows-x64\http",
                "DOTNET_CLI_HOME": r"D:\Projects\HandyPlayer\.wt\feature\.harness\dotnet",
                "NUGET_PLUGINS_CACHE_PATH": r"D:\Projects\HandyPlayer\.wt\feature\.harness\nuget-plugins",
                "TEMP": r"D:\Projects\HandyPlayer\.wt\feature\.harness\tmp",
                "TMP": r"D:\Projects\HandyPlayer\.wt\feature\.harness\tmp",
                "TMPDIR": r"D:\Projects\HandyPlayer\.wt\feature\.harness\tmp",
                "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                "DOTNET_NOLOGO": "1",
                "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "false",
                "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
            },
        )

        mac = harness_env.plan_harness_env(
            "/Users/dev/hp/.wt/wt1",
            primary_root="/Users/dev/hp",
            platform_name="macos",
            architecture="arm64",
            environ={},
        )
        self.assertEqual(
            mac.env,
            {
                "NUGET_PACKAGES": "/Users/dev/hp/.harness-cache/macos-arm64/packages",
                "NUGET_SCRATCH": "/Users/dev/hp/.harness-cache/macos-arm64/scratch",
                "NUGET_HTTP_CACHE_PATH": "/Users/dev/hp/.harness-cache/macos-arm64/http",
                "DOTNET_CLI_HOME": "/Users/dev/hp/.wt/wt1/.harness/dotnet",
                "NUGET_PLUGINS_CACHE_PATH": "/Users/dev/hp/.wt/wt1/.harness/nuget-plugins",
                "TEMP": "/Users/dev/hp/.wt/wt1/.harness/tmp",
                "TMP": "/Users/dev/hp/.wt/wt1/.harness/tmp",
                "TMPDIR": "/Users/dev/hp/.wt/wt1/.harness/tmp",
                "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                "DOTNET_NOLOGO": "1",
                "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "false",
                "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
                "TESTINGPLATFORM_PIPE_DIRECTORY": "/Users/dev/hp/.wt/wt1/.harness/tmp",
            },
        )

    def test_pipe_directory_103_byte_fallback_and_owner(self) -> None:
        long_checkout = "/tmp/" + ("a" * 60)
        sel = harness_env.select_pipe_directory(long_checkout, "/tmp/p", "linux", "x64")
        self.assertIsNotNone(sel.fingerprint)
        self.assertLessEqual(len(sel.path.encode("utf-8")) + 47, 103)
        self.assertTrue(sel.path.startswith("/tmp/p/.harness/i/"))

        with self.assertRaises(harness_env.HarnessEnvError):
            harness_env.select_pipe_directory(long_checkout, "/x/" + ("b" * 70), "linux", "x64")
        with self.assertRaises(harness_env.HarnessEnvError):
            harness_env.select_pipe_directory("/tmp/hp", "/tmp/hp", "linux", "x64", explicit_pipe_dir="/other/dir")
        with self.assertRaises(harness_env.HarnessEnvError):
            harness_env.select_pipe_directory(
                "/tmp/hp",
                "/tmp/hp",
                "linux",
                "x64",
                explicit_pipe_dir="/tmp/hp/" + ("x" * 60),
            )
        with self.assertRaises(harness_env.HarnessEnvError):
            harness_env.select_pipe_directory(
                "/tmp/hp",
                "/tmp/hp",
                "linux",
                "x64",
                explicit_pipe_dir="/tmp/hp/a/../b",
            )

        with tempfile.TemporaryDirectory() as tmp:
            pipe_dir = Path(tmp) / "i" / "abcd1234"
            fp = "a" * 64
            selection = harness_env.PipeSelection(path=str(pipe_dir), fingerprint=fp)
            harness_env.initialize_pipe_directory(selection, dry_run=True)
            self.assertFalse(pipe_dir.exists())

            harness_env.initialize_pipe_directory(selection, dry_run=False)
            self.assertEqual((pipe_dir / ".owner").read_text(encoding="utf-8"), fp)

            wrong = harness_env.PipeSelection(path=str(pipe_dir), fingerprint="b" * 64)
            with self.assertRaises(harness_env.HarnessEnvError):
                harness_env.initialize_pipe_directory(wrong, dry_run=False)

            orphan = Path(tmp) / "i" / "orphan01"
            orphan.mkdir(parents=True)
            with self.assertRaises(harness_env.HarnessEnvError):
                harness_env.initialize_pipe_directory(
                    harness_env.PipeSelection(path=str(orphan), fingerprint="c" * 64),
                    dry_run=False,
                )

    def test_max_parallelism_and_output_root_dry_run(self) -> None:
        self.assertEqual(harness_env.parse_max_parallelism(None), 2)
        self.assertEqual(harness_env.parse_max_parallelism("64"), 64)
        for bad in ("0", "65", "-1", "abc"):
            with self.assertRaises(harness_env.HarnessEnvError):
                harness_env.parse_max_parallelism(bad)

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            out = root / ".harness" / "out"
            ok_git = lambda _r, _a: (0, b"", b"")  # noqa: E731
            harness_env.assert_and_prepare_output_root(root, out, dry_run=True, git_runner=ok_git)
            self.assertFalse(out.exists())
            rel_out = harness_env.create_release_root(root, "win-x64", explicit_output="", dry_run=True)
            self.assertFalse(rel_out.exists())
            with self.assertRaises(harness_env.HarnessEnvError):
                harness_env.assert_and_prepare_output_root(root, out, git_runner=lambda _r, _a: (1, b"", b""))
            # Reject raw .. before abspath collapses link/../out.
            dotdot_out = str(root / ".harness" / "link") + os.sep + ".." + os.sep + "out"
            with self.assertRaises(harness_env.HarnessEnvError):
                harness_env.assert_and_prepare_output_root(root, dotdot_out, git_runner=ok_git)
            if os.name == "nt":
                with self.assertRaises(harness_env.HarnessEnvError):
                    harness_env.assert_and_prepare_output_root(root, r"\drive-relative\out", git_runner=ok_git)


class WindowsToolsAndRestoreTests(unittest.TestCase):
    def test_wix_version_and_path_env(self) -> None:
        self.assertEqual(windows_tools.parse_wix_version_output(["WiX Toolset v6.0.2+abc123"]), "6.0.2+abc123")
        with self.assertRaises(windows_tools.WindowsToolsError):
            windows_tools.parse_wix_version_output(["6.0.2", "6.0.3"])

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            self.assertIsNone(windows_tools.get_wix_path(root))
            wix_dir = root / ".harness" / "tools" / "wix-6.0.2"
            wix_dir.mkdir(parents=True)
            (wix_dir / "wix.exe").write_bytes(b"fake")

            with self.assertRaises(windows_tools.WindowsToolsError):
                windows_tools.get_wix_path(root, runner=lambda _c: (0, "6.0.1\n", ""))

            path = windows_tools.get_wix_path(root, runner=lambda _c: (0, "6.0.2+deadbeef\n", ""))
            self.assertEqual(path, wix_dir / "wix.exe")

            env_plan = windows_tools.plan_windows_tool_env(
                root,
                environ={"PATH": r"C:\Windows\System32"},
                runner=lambda _c: (0, "6.0.2\n", ""),
            )
            self.assertTrue(env_plan["env"]["PATH"].startswith(str(wix_dir)))
            self.assertEqual(env_plan["env"]["WIX_EXTENSIONS"], str(root / ".harness" / "wix"))

    def test_restore_tools_plan_and_apply(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            plan = restore_tools.plan_restore_tools(root)
            self.assertEqual(plan["version"], "6.0.2")
            self.assertFalse((root / ".harness").exists())

            calls: list[list[str]] = []

            def fake_install(cmd: list[str]) -> tuple[int, str, str]:
                calls.append(list(cmd))
                if cmd[:3] == ["dotnet", "tool", "install"]:
                    wix_dir = root / ".harness" / "tools" / "wix-6.0.2"
                    wix_dir.mkdir(parents=True, exist_ok=True)
                    (wix_dir / "wix.exe").write_bytes(b"fake")
                    return 0, "", ""
                if cmd[-1] == "--version":
                    return 0, "6.0.2\n", ""
                if cmd[:3] == ["dotnet", "tool", "list"]:
                    return 0, "Package Id   Version   Commands\nwix          6.0.2     wix\n", ""
                return 1, "", "unexpected"

            installed = restore_tools.apply_restore_tools(
                root,
                check_windows=False,
                runner=fake_install,
                env_initializer=lambda _r: None,
            )
            self.assertEqual(installed["status"], "installed")
            reused = restore_tools.apply_restore_tools(
                root,
                check_windows=False,
                runner=fake_install,
                env_initializer=lambda _r: None,
            )
            self.assertEqual(reused["status"], "reused")
            self.assertFalse(any("-g" in c or "--global" in c for c in calls))

    def test_restore_native_plan_dry_run_and_missing_archive(self) -> None:
        plan = restore_native.plan_restore_native(REPO_ROOT)
        self.assertEqual(plan["name"], "libmpv")
        self.assertEqual(plan["peMachine"], "0x8664")
        res = restore_native.run_restore_native(REPO_ROOT, dry_run=True)
        self.assertEqual(res["archiveSha256"], plan["archiveSha256"])

        with tempfile.TemporaryDirectory() as tmp:
            missing = str(Path(tmp).resolve() / "does-not-exist.7z")
            with self.assertRaises(native_dep.NativeDependencyError):
                restore_native.run_restore_native(
                    REPO_ROOT,
                    archive_path=missing,
                    check_windows=False,
                    env_initializer=lambda _r: None,
                    restorer=lambda *_a, **_kw: (_ for _ in ()).throw(AssertionError("restorer must not run")),
                )

    def test_restore_tools_default_runner_uses_cwd(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cwd = Path(tmp).resolve()
            fake_proc = mock.Mock(returncode=0, stdout="ok", stderr="")
            with mock.patch.object(restore_tools.subprocess, "run", return_value=fake_proc) as run_mock:
                code, out, err = restore_tools.default_runner(["dotnet", "--version"], cwd=cwd)
            self.assertEqual((code, out, err), (0, "ok", ""))
            self.assertEqual(run_mock.call_args.kwargs["cwd"], str(cwd))


class NativeDependencyTests(unittest.TestCase):
    def test_pe_x64_dll_validation(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            valid = Path(tmp) / "ok.dll"
            valid.write_bytes(_make_pe_dll_bytes())
            native_dep.verify_pe_x64_dll(valid)

            bad_dos = Path(tmp) / "bad_dos.dll"
            bad_dos.write_bytes(_make_pe_dll_bytes(dos_magic=0x0000))
            with self.assertRaises(native_dep.NativeDependencyError):
                native_dep.verify_pe_x64_dll(bad_dos)

            bad_arch = Path(tmp) / "x86.dll"
            bad_arch.write_bytes(_make_pe_dll_bytes(machine=0x014C))
            with self.assertRaises(native_dep.NativeDependencyError):
                native_dep.verify_pe_x64_dll(bad_arch)

            not_dll = Path(tmp) / "app.exe"
            not_dll.write_bytes(_make_pe_dll_bytes(characteristics=0x0002))
            with self.assertRaises(native_dep.NativeDependencyError):
                native_dep.verify_pe_x64_dll(not_dll)

    def test_parse_7zip_archive_member_rules(self) -> None:
        listing = (
            "Path = test.7z\n"
            "----------\n"
            "Path = libmpv-2.dll\n"
            "Size = 256\n"
            "Attributes = A\n"
        )
        self.assertEqual(native_dep.parse_7zip_archive_member(listing, "libmpv-2.dll"), "libmpv-2.dll")

        bad_link = listing + "Symbolic Link = ../evil\n"
        with self.assertRaises(native_dep.NativeDependencyError):
            native_dep.parse_7zip_archive_member(bad_link, "libmpv-2.dll")

        bad_folder = listing.replace("Attributes = A", "Folder = +")
        with self.assertRaises(native_dep.NativeDependencyError):
            native_dep.parse_7zip_archive_member(bad_folder, "libmpv-2.dll")

        for bad_path in ("../evil.dll", "sub/libmpv-2.dll", "CON", "NUL.txt"):
            bad_listing = (
                "----------\n"
                f"Path = {bad_path}\n"
                "Size = 256\n"
                "Attributes = A\n"
            )
            with self.assertRaises(native_dep.NativeDependencyError, msg=bad_path):
                native_dep.parse_7zip_archive_member(bad_listing, "libmpv-2.dll")

        dup_listing = (
            "----------\n"
            "Path = libmpv-2.dll\n"
            "Size = 256\n"
            "Attributes = A\n\n"
            "Path = LIBMPV-2.DLL\n"
            "Size = 256\n"
            "Attributes = A\n"
        )
        with self.assertRaises(native_dep.NativeDependencyError):
            native_dep.parse_7zip_archive_member(dup_listing, "libmpv-2.dll")

    def test_native_lock_busy_and_persistence(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            lock_path = Path(tmp).resolve() / "native-test.lock"
            held = project_root.open_exclusive_lock(lock_path)
            try:
                with self.assertRaises(native_dep.NativeDependencyError):
                    native_dep._acquire_exclusive_lock(lock_path, timeout_seconds=0.1)
            finally:
                project_root.close_exclusive_lock(held)
            self.assertTrue(lock_path.is_file())
            reacquired = native_dep._acquire_exclusive_lock(lock_path, timeout_seconds=0.5)
            project_root.close_exclusive_lock(reacquired)

    def test_restore_dry_run_and_warm_cache(self) -> None:
        dll_bytes = _make_pe_dll_bytes()
        archive_bytes = b"fake-7z-archive-data"
        spec = {
            "name": "libmpv",
            "version": "1.0.0",
            "sourceUrl": "https://example.com/libmpv.7z",
            "sourcePage": "https://example.com/page",
            "archiveFileName": "libmpv.7z",
            "archiveSha256": _sha256_bytes(archive_bytes),
            "archiveBytes": len(archive_bytes),
            "dllFileName": "libmpv-2.dll",
            "dllSha256": _sha256_bytes(dll_bytes),
            "dllBytes": len(dll_bytes),
            "peMachine": "0x8664",
            "destination": "runtimes/win-x64/native/libmpv-2.dll",
        }

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            dry = native_dep.restore_native_dependency(
                root,
                spec,
                cache_project_root=root,
                dry_run=True,
                check_windows=False,
            )
            self.assertEqual(dry["sourceKind"], "dry-run")
            self.assertFalse((root / ".harness").exists())
            self.assertFalse((root / "runtimes").exists())

            cache_dir = root / ".harness-cache" / "windows-x64" / "native" / spec["archiveSha256"]
            cache_dir.mkdir(parents=True)
            (cache_dir / "libmpv.7z").write_bytes(archive_bytes)

            def fake_7z(cmd: list[str]) -> tuple[int, str, str]:
                if cmd[1] == "l":
                    return 0, "----------\nPath = libmpv-2.dll\nSize = 256\nAttributes = A\n", ""
                if cmd[1] == "x":
                    out_arg = next(a[2:] for a in cmd if a.startswith("-o"))
                    (Path(out_arg) / "libmpv-2.dll").write_bytes(dll_bytes)
                    return 0, "", ""
                return 1, "", ""

            receipt = native_dep.restore_native_dependency(
                root,
                spec,
                cache_project_root=root,
                check_windows=False,
                sevenzip_path="7z",
                sevenzip_runner=fake_7z,
                evidence_path=str(root / "receipt.json"),
            )
            self.assertEqual(receipt["sourceKind"], "warm-cache")
            self.assertTrue((root / spec["destination"]).is_file())
            self.assertTrue((root / "receipt.json").is_file())

            reused = native_dep.restore_native_dependency(
                root,
                spec,
                cache_project_root=root,
                check_windows=False,
            )
            self.assertEqual(reused["sourceKind"], "existing-destination")

            # Tampered existing DLL must fail without replacement.
            (root / spec["destination"]).write_bytes(b"corrupt")
            with self.assertRaises(native_dep.NativeDependencyError):
                native_dep.restore_native_dependency(root, spec, cache_project_root=root, check_windows=False)

    def test_validate_specification_rejects_bad_url(self) -> None:
        cred = "u" + ":" + "p"
        spec = {
            "name": "libmpv",
            "version": "1",
            "sourceUrl": f"https://{cred}@example.com/a.7z",
            "sourcePage": "https://example.com",
            "archiveFileName": "a.7z",
            "archiveSha256": "a" * 64,
            "archiveBytes": 10,
            "dllFileName": "libmpv-2.dll",
            "dllSha256": "b" * 64,
            "dllBytes": 10,
            "peMachine": "0x8664",
            "destination": "dir/libmpv-2.dll",
        }
        with self.assertRaises(native_dep.NativeDependencyError):
            native_dep.validate_specification(spec)


class PublishDraftTests(unittest.TestCase):
    def test_dry_run_and_fake_gh_upload(self) -> None:
        sha = "a" * 40
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp).resolve()
            artifact_bytes = b"zip-content"
            artifact = out / "HandyPlayer-1.0.0-win-x64.zip"
            artifact.write_bytes(artifact_bytes)
            artifacts = [{"path": str(artifact), "size": len(artifact_bytes), "sha256": _sha256_bytes(artifact_bytes)}]

            dry = publish_draft.invoke_draft_upload(
                repository="Belgian-Coder/HandyPlayer",
                source_sha=sha,
                target="win-x64",
                artifacts=artifacts,
                output_directory=out,
                native_acceptance="not performed",
                package_profile="Candidate",
                dry_run=True,
                runner=lambda _a: (_ for _ in ()).throw(AssertionError("gh must not run in dry-run")),
            )
            self.assertTrue(dry["dryRun"])
            self.assertFalse((out / "draft-assets").exists())
            self.assertFalse((out / "draft-manifest.json").exists())

            tag = f"ci-test-win-x64-candidate-{sha}"
            release_state: dict[str, Any] = {"created": False, "assets": []}

            def fake_gh(args: list[str]) -> tuple[int, str, str]:
                if args[:2] == ["api", "--hostname"]:
                    endpoint = args[5]
                    if endpoint.endswith(f"/git/commits/{sha}"):
                        return 0, json.dumps({"sha": sha}), ""
                    if "/matching-refs/tags/" in endpoint:
                        return 0, json.dumps([]), ""
                    if "releases?per_page=100" in endpoint:
                        if not release_state["created"]:
                            return 0, json.dumps([[]]), ""
                        rel = {
                            "draft": True,
                            "tag_name": tag,
                            "target_commitish": sha,
                            "html_url": f"https://github.com/Belgian-Coder/HandyPlayer/releases/tag/{tag}",
                            "assets": list(release_state["assets"]),
                        }
                        return 0, json.dumps([[rel]]), ""
                if args[:2] == ["release", "create"]:
                    self.assertIn("--draft", args)
                    release_state["created"] = True
                    return 0, "", ""
                if args[:2] == ["release", "upload"]:
                    uploaded_path = Path(args[-1])
                    data = uploaded_path.read_bytes()
                    release_state["assets"].append(
                        {
                            "name": uploaded_path.name,
                            "state": "uploaded",
                            "size": len(data),
                            "digest": f"sha256:{_sha256_bytes(data)}",
                        }
                    )
                    return 0, "", ""
                return 1, "", f"unexpected: {args}"

            receipt = publish_draft.invoke_draft_upload(
                repository="Belgian-Coder/HandyPlayer",
                source_sha=sha,
                target="win-x64",
                artifacts=artifacts,
                output_directory=out,
                native_acceptance="not performed",
                package_profile="Candidate",
                runner=fake_gh,
                sleep_fn=lambda _s: None,
            )
            self.assertEqual(receipt["tag"], tag)
            self.assertTrue((out / "draft-upload.json").is_file())
            self.assertEqual(len(receipt["artifacts"]), 2)

    def test_rejects_candidate_inno_and_non_draft(self) -> None:
        sha = "b" * 40
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp).resolve()
            for name in ("HandyPlayer-1.0.0-win-x64-setup.exe", "HandyPlayer-1.0.0-win-x64-setup.EXE"):
                setup = out / name
                setup.write_bytes(b"exe")
                with self.assertRaises(publish_draft.PublishDraftError, msg=name):
                    publish_draft.plan_draft_upload(
                        repository="Belgian-Coder/HandyPlayer",
                        source_sha=sha,
                        target="win-x64",
                        artifacts=[{"path": str(setup), "size": 3, "sha256": _sha256_bytes(b"exe")}],
                        output_directory=out,
                        native_acceptance="none",
                        package_profile="Candidate",
                    )
        with self.assertRaises(publish_draft.PublishDraftError):
            publish_draft.assert_draft_release(
                {
                    "draft": False,
                    "tag_name": "t",
                    "target_commitish": sha,
                    "html_url": "https://github.com/Belgian-Coder/HandyPlayer/releases/tag/t",
                },
                "Belgian-Coder/HandyPlayer",
                "t",
                sha,
            )


class VerifyWindowsPackageTests(unittest.TestCase):
    def test_dry_run_and_full_verification(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            portable = root / "portable"
            portable.mkdir()
            exe_bytes = b"handy-binary"
            (portable / "HandyPlayer.exe").write_bytes(exe_bytes)
            msi = root / "HandyPlayer.msi"
            msi.write_bytes(b"fake-msi")
            out = root / ".harness" / "verify-run"

            ok_git = lambda _r, _a: (0, b"", b"")  # noqa: E731
            dry = verify_pkg.verify_windows_package(
                msi=str(msi),
                portable_directory=str(portable),
                output_directory=str(out),
                project_root=root,
                dry_run=True,
                git_runner=ok_git,
            )
            self.assertTrue(dry["dryRun"])
            self.assertFalse(out.exists())

            metadata = {
                "DirectoryRows": [{"Directory": "INSTALLFOLDER", "Directory_Parent": "TARGETDIR", "DefaultDir": "HandyPlayer"}],
                "ComponentRows": [{"Component": "Cmp1", "Directory_": "INSTALLFOLDER", "KeyPath": "File1"}],
                "FileRows": [
                    {
                        "File": "File1",
                        "Component_": "Cmp1",
                        "FileName": "HANDYP~1.EXE|HandyPlayer.exe",
                        "FileSize": str(len(exe_bytes)),
                        "Sequence": "1",
                    }
                ],
                "MediaRows": [{"DiskId": "1", "LastSequence": "1", "Cabinet": "#cab1.cab"}],
            }

            def fake_7z(args: list[str]) -> tuple[int, str, str]:
                if args[1] == "x" and args[-1] == "cab1.cab":
                    out_dir = Path(next(a[2:] for a in args if a.startswith("-o")))
                    (out_dir / "cab1.cab").write_bytes(b"fake-cab")
                    return 0, "", ""
                if args[1] == "l":
                    return 0, f"----------\nPath = File1\nSize = {len(exe_bytes)}\nAttributes = A\n", ""
                if args[1] == "x" and args[-1] == "File1":
                    out_dir = Path(next(a[2:] for a in args if a.startswith("-o")))
                    (out_dir / "File1").write_bytes(exe_bytes)
                    return 0, "", ""
                return 1, "", f"unexpected: {args}"

            report = verify_pkg.verify_windows_package(
                msi=str(msi),
                portable_directory=str(portable),
                output_directory=str(out),
                project_root=root,
                msi_reader=lambda _p: metadata,
                sevenzip_path="7z",
                sevenzip_runner=fake_7z,
                git_runner=ok_git,
            )
            self.assertEqual(report["result"], "passed")
            self.assertEqual(report["exactFileVerification"]["fileCount"], 1)
            self.assertTrue((out / "verification.json").is_file())

    def test_negative_msi_mismatch_and_traversal_and_com_env(self) -> None:
        with self.assertRaises(verify_pkg.PackageVerificationError):
            verify_pkg.to_relative_path("../escape.dll")
        with self.assertRaises(verify_pkg.PackageVerificationError):
            verify_pkg.to_relative_path("dir/CON")
        with self.assertRaises(verify_pkg.PackageVerificationError):
            verify_pkg.build_msi_file_map(
                {
                    "DirectoryRows": [{"Directory": "INSTALLFOLDER", "Directory_Parent": "TARGETDIR", "DefaultDir": "App"}],
                    "ComponentRows": [{"Component": "C1", "Directory_": "INSTALLFOLDER", "KeyPath": "F1"}],
                    "FileRows": [
                        {"File": "F1", "Component_": "C1", "FileName": "a.dll", "FileSize": "5", "Sequence": "1"},
                        {"File": "F2", "Component_": "C1", "FileName": "A.DLL", "FileSize": "5", "Sequence": "2"},
                    ],
                    "MediaRows": [{"DiskId": "1", "LastSequence": "2", "Cabinet": "#cab1.cab"}],
                }
            )
        with self.assertRaises(verify_pkg.PackageVerificationError):
            verify_pkg.build_msi_file_map(
                {
                    "DirectoryRows": [{"Directory": "INSTALLFOLDER", "Directory_Parent": "TARGETDIR", "DefaultDir": "App"}],
                    "ComponentRows": [{"Component": "C1", "Directory_": "INSTALLFOLDER", "KeyPath": "F1"}],
                    "FileRows": [{"File": "F1", "Component_": "C1", "FileName": "a.dll", "FileSize": "5", "Sequence": "1"}],
                    "MediaRows": [{"DiskId": "1", "LastSequence": "1", "Cabinet": "#../evil.cab"}],
                }
            )

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            portable = root / "portable"
            portable.mkdir()
            (portable / "HandyPlayer.exe").write_bytes(b"good-bytes")
            (portable / "extra.dll").write_bytes(b"extra")
            msi = root / "HandyPlayer.msi"
            msi.write_bytes(b"msi")
            out = root / ".harness" / "v1"
            ok_git = lambda _r, _a: (0, b"", b"")  # noqa: E731
            meta_missing_extra = {
                "DirectoryRows": [{"Directory": "INSTALLFOLDER", "Directory_Parent": "TARGETDIR", "DefaultDir": "App"}],
                "ComponentRows": [{"Component": "Cmp1", "Directory_": "INSTALLFOLDER", "KeyPath": "File1"}],
                "FileRows": [{"File": "File1", "Component_": "Cmp1", "FileName": "HandyPlayer.exe", "FileSize": "10", "Sequence": "1"}],
                "MediaRows": [{"DiskId": "1", "LastSequence": "1", "Cabinet": "#cab1.cab"}],
            }
            with self.assertRaises(verify_pkg.PackageVerificationError):
                verify_pkg.verify_windows_package(
                    msi=str(msi),
                    portable_directory=str(portable),
                    output_directory=str(out),
                    project_root=root,
                    msi_reader=lambda _p: meta_missing_extra,
                    sevenzip_path="7z",
                    git_runner=ok_git,
                )

            (portable / "extra.dll").unlink()
            bad_size_meta = {
                **meta_missing_extra,
                "FileRows": [{"File": "File1", "Component_": "Cmp1", "FileName": "HandyPlayer.exe", "FileSize": "99", "Sequence": "1"}],
            }
            with self.assertRaises(verify_pkg.PackageVerificationError):
                verify_pkg.verify_windows_package(
                    msi=str(msi),
                    portable_directory=str(portable),
                    output_directory=str(root / ".harness" / "v2"),
                    project_root=root,
                    msi_reader=lambda _p: bad_size_meta,
                    sevenzip_path="7z",
                    git_runner=ok_git,
                )

            def fake_7z_bad_hash(args: list[str]) -> tuple[int, str, str]:
                if args[1] == "x" and args[-1] == "cab1.cab":
                    out_dir = Path(next(a[2:] for a in args if a.startswith("-o")))
                    (out_dir / "cab1.cab").write_bytes(b"cab")
                    return 0, "", ""
                if args[1] == "l":
                    return 0, "----------\nPath = File1\nSize = 10\nAttributes = A\n", ""
                if args[1] == "x" and args[-1] == "File1":
                    out_dir = Path(next(a[2:] for a in args if a.startswith("-o")))
                    (out_dir / "File1").write_bytes(b"0123456789")
                    return 0, "", ""
                return 1, "", "unexpected"

            with self.assertRaises(verify_pkg.PackageVerificationError):
                verify_pkg.verify_windows_package(
                    msi=str(msi),
                    portable_directory=str(portable),
                    output_directory=str(root / ".harness" / "v3"),
                    project_root=root,
                    msi_reader=lambda _p: meta_missing_extra,
                    sevenzip_path="7z",
                    sevenzip_runner=fake_7z_bad_hash,
                    git_runner=ok_git,
                )

        tricky_msi = Path(r"C:\tmp\a'; Write-Output pwned; '.msi")
        fake_proc = mock.Mock(returncode=0, stdout='{"DirectoryRows":[],"ComponentRows":[],"FileRows":[],"MediaRows":[]}')
        with mock.patch.object(verify_pkg.subprocess, "run", return_value=fake_proc) as run_mock:
            data = verify_pkg._read_msi_via_com(tricky_msi)
        self.assertEqual(data["DirectoryRows"], [])
        argv = run_mock.call_args.args[0]
        self.assertEqual(len(argv), 4)
        self.assertEqual(argv[:3], ["powershell.exe", "-NoProfile", "-Command"])
        self.assertIn("$env:HANDY_MSI_PATH", argv[3])
        self.assertNotIn("$args[0]", argv[3])
        self.assertNotIn("pwned", argv[3])
        self.assertEqual(run_mock.call_args.kwargs["env"]["HANDY_MSI_PATH"], str(tricky_msi))


class ValidateAndPublishTests(unittest.TestCase):
    def test_validate_plan_and_dry_run(self) -> None:
        plan = validate.plan_validation(
            repo_root=REPO_ROOT,
            suite="Unit",
            coverage=True,
            class_filter="*PlaybackTests",
            max_parallelism=1,
        )
        self.assertEqual(plan["checkoutRoot"], str(REPO_ROOT))
        self.assertEqual([s["name"] for s in plan["steps"]], ["restore", "build", "test"])
        unit_proj = "tests/HandyPlaylistPlayer.Tests/HandyPlaylistPlayer.Tests.csproj"
        self.assertEqual(
            plan["steps"][0]["command"],
            ["dotnet", "restore", unit_proj, "--nologo", "--disable-parallel", "-maxcpucount:1"],
        )
        self.assertEqual(
            plan["steps"][1]["command"],
            ["dotnet", "build", unit_proj, "-c", "Release", "--no-restore", "--nologo", "-warnaserror", "-maxcpucount:1"],
        )
        self.assertEqual(
            plan["steps"][2]["command"],
            [
                "dotnet",
                "test",
                "--project",
                unit_proj,
                "-c",
                "Release",
                "--no-build",
                "--results-directory",
                str(REPO_ROOT / "TestResults"),
                "--max-parallel-test-modules",
                "1",
                "--minimum-expected-tests",
                "1",
                "--report-xunit-trx",
                "--filter-not-trait",
                "Category=LiveDevice",
                "--coverlet",
                "--coverlet-output-format",
                "cobertura",
                "--filter-class",
                "*PlaybackTests",
            ],
        )

        dry = validate.run_validation(
            plan,
            dry_run=True,
            runner=lambda _c, _t: (_ for _ in ()).throw(AssertionError("runner must not execute")),
            emit_text=False,
        )
        self.assertEqual(dry["status"], "plan")

    def test_validate_cwd_and_error_handling(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            code, stdout, _ = validate.default_step_runner(
                [sys.executable, "-B", "-c", "import os; print(os.getcwd())"],
                timeout_seconds=10,
                cwd=root,
            )
            self.assertEqual(code, 0)
            self.assertEqual(Path(stdout.strip()).resolve(), root)

            results_dir = root / "TestResults"
            results_dir.mkdir()
            (results_dir / "out.trx").write_text(
                '<TestRun><Results><UnitTestResult testName="FailOne" outcome="Failed" /></Results></TestRun>',
                encoding="utf-8",
            )
            bad_target = root / "existing_dir"
            bad_target.mkdir()
            stderr_buf = io.StringIO()
            with (
                mock.patch.dict(os.environ, {"BUILD_RELEASE_FAILED_TESTS": str(bad_target)}),
                contextlib.redirect_stderr(stderr_buf),
            ):
                failed = validate.write_failed_tests_if_configured(results_dir, 0.0)
            self.assertEqual(failed, ["FailOne"])
            self.assertIn("WARNING:", stderr_buf.getvalue())

            with (
                mock.patch.object(validate, "run_validation", side_effect=validate._harness_env.HarnessEnvError("bad env")),
                contextlib.redirect_stderr(io.StringIO()),
            ):
                self.assertEqual(validate.main(["--suite", "Unit"]), 1)

    def test_validate_timeout_kills_process(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            pid_file = Path(tmp).resolve() / "grandchild.pid"
            launcher = (
                "import subprocess, sys, time; "
                f"p = subprocess.Popen([sys.executable, '-B', '-c', 'import time; time.sleep(30)']); "
                f"open({str(pid_file)!r}, 'w', encoding='utf-8').write(str(p.pid)); "
                "time.sleep(30)"
            )
            code, _, _ = validate.default_step_runner(
                [sys.executable, "-B", "-c", launcher],
                timeout_seconds=0.8,
            )
            self.assertEqual(code, 124)
            self.assertTrue(pid_file.is_file(), "grandchild did not start before timeout")
            grandchild_pid = int(pid_file.read_text(encoding="utf-8").strip())
            alive = True
            deadline = time.monotonic() + 3.0
            while time.monotonic() < deadline:
                if os.name == "nt":
                    check = subprocess.run(
                        ["tasklist", "/FI", f"PID eq {grandchild_pid}", "/NH"],
                        capture_output=True,
                        text=True,
                        check=False,
                        creationflags=_creation_flags(),
                    )
                    alive = str(grandchild_pid) in check.stdout
                else:
                    try:
                        os.kill(grandchild_pid, 0)
                        alive = True
                    except OSError:
                        alive = False
                if not alive:
                    break
                time.sleep(0.1)
            if alive and os.name == "nt":
                subprocess.run(
                    ["taskkill", "/T", "/F", "/PID", str(grandchild_pid)],
                    capture_output=True,
                    check=False,
                    creationflags=_creation_flags(),
                )
            self.assertFalse(alive, f"grandchild process {grandchild_pid} survived process-tree kill")

    def test_publish_win_candidate_full_and_errors(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            (root / "eng").mkdir()
            (root / "eng" / "native-dependencies.json").write_text(json.dumps({"schemaVersion": 1, "win-x64": {}}), encoding="utf-8")
            rel_root = root / "publish" / "releases" / "win-x64" / "run1"
            rel_root.mkdir(parents=True)

            plan = publish_win.plan_publish_win(repo_root=root, package_profile="Candidate")
            dry = publish_win.run_publish_win(plan, dry_run=True, emit_text=False)
            self.assertTrue(dry["dryRun"])
            self.assertTrue(dry["requiredMsi"])
            self.assertEqual(dry["msiCompression"], "medium")

            def fake_runner(cmd: list[str], _cwd: Path) -> tuple[int, str, str]:
                if cmd[0] == "dotnet" and cmd[1] == "msbuild":
                    return 0, "1.2.3\n", ""
                if cmd[0] == "dotnet" and cmd[1] == "publish":
                    out_dir = Path(cmd[cmd.index("-o") + 1])
                    out_dir.mkdir(parents=True, exist_ok=True)
                    (out_dir / "HandyPlayer.exe").write_bytes(b"exe")
                    return 0, "", ""
                if cmd[0] == "fake-wix" and cmd[1] == "extension":
                    return 0, "", ""
                if cmd[0] == "fake-wix" and cmd[1] == "build":
                    Path(cmd[cmd.index("-o") + 1]).write_bytes(b"msi")
                    return 0, "", ""
                if cmd[0] == "fake-iscc":
                    out_arg = next(a[2:] for a in cmd if a.startswith("/O"))
                    (Path(out_arg) / "HandyPlayer-1.2.3-win-x64-setup.exe").write_bytes(b"setup")
                    return 0, "", ""
                return 1, "", f"unexpected: {cmd}"

            def fake_native(_r: Path, _s: dict[str, Any], *, archive_candidates: list[str], evidence_path: str) -> dict[str, Any]:
                Path(evidence_path).write_text("{}\n", encoding="utf-8")
                return {"version": "1", "sourceKind": "fake"}

            res = publish_win.run_publish_win(
                plan,
                runner=fake_runner,
                env_initializer=lambda _r: None,
                release_root_factory=lambda _r, _rid: rel_root,
                native_restorer=fake_native,
                wix_path_override="fake-wix",
                emit_text=False,
            )
            release.validate_package_metadata(res, "Candidate")
            self.assertEqual(res["innoStatus"], "skipped-profile")
            self.assertTrue((rel_root / "SHA256SUMS-win-x64.txt").is_file())
            with zipfile.ZipFile(rel_root / "HandyPlayer-1.2.3-win-x64.zip", "r") as zf:
                self.assertIn("HandyPlayer-1.2.3-win-x64/HandyPlayer.exe", zf.namelist())

            rel_full = root / "publish" / "releases" / "win-x64" / "run2"
            rel_full.mkdir(parents=True)
            full_plan = publish_win.plan_publish_win(repo_root=root, package_profile="Full", require_msi=True)
            full_res = publish_win.run_publish_win(
                full_plan,
                runner=fake_runner,
                env_initializer=lambda _r: None,
                release_root_factory=lambda _r, _rid: rel_full,
                native_restorer=fake_native,
                wix_path_override="fake-wix",
                inno_path_override="fake-iscc",
                emit_text=False,
            )
            release.validate_package_metadata(full_res, "Full")
            self.assertEqual(full_res["innoStatus"], "built")
            self.assertTrue((rel_full / "HandyPlayer-1.2.3-win-x64-setup.exe").is_file())

            rel_no_inno = root / "publish" / "releases" / "win-x64" / "run3"
            rel_no_inno.mkdir(parents=True)
            no_inno_res = publish_win.run_publish_win(
                full_plan,
                runner=fake_runner,
                env_initializer=lambda _r: None,
                release_root_factory=lambda _r, _rid: rel_no_inno,
                native_restorer=fake_native,
                wix_path_override="fake-wix",
                inno_path_override="",
                emit_text=False,
            )
            release.validate_package_metadata(no_inno_res, "Full")
            self.assertEqual(no_inno_res["innoStatus"], "unavailable")

            # Missing required native receipt fails checksum generation.
            rel_missing = root / "publish" / "releases" / "win-x64" / "run4"
            rel_missing.mkdir(parents=True)
            with self.assertRaises(publish_win.PublishWinError):
                publish_win.run_publish_win(
                    plan,
                    runner=fake_runner,
                    env_initializer=lambda _r: None,
                    release_root_factory=lambda _r, _rid: rel_missing,
                    native_restorer=lambda *_a, **_kw: {"version": "1"},
                    wix_path_override="fake-wix",
                    emit_text=False,
                )

            # Captured stderr surfaces on dotnet publish failure.
            rel_fail = root / "publish" / "releases" / "win-x64" / "run5"
            rel_fail.mkdir(parents=True)

            def failing_publish(cmd: list[str], _cwd: Path) -> tuple[int, str, str]:
                if cmd[1] == "msbuild":
                    return 0, "1.2.3\n", ""
                return 1, "", "CS1002 expected semicolon"

            with self.assertRaises(publish_win.PublishWinError) as err:
                publish_win.run_publish_win(
                    plan,
                    runner=failing_publish,
                    env_initializer=lambda _r: None,
                    release_root_factory=lambda _r, _rid: rel_fail,
                    native_restorer=fake_native,
                    wix_path_override="fake-wix",
                    emit_text=False,
                )
            self.assertIn("CS1002 expected semicolon", str(err.exception))

            # Unset LOCALAPPDATA must not probe a CWD-relative path.
            old_cwd = os.getcwd()
            os.chdir(root)
            try:
                fake_iscc = root / "Programs" / "Inno Setup 6" / "ISCC.exe"
                fake_iscc.parent.mkdir(parents=True)
                fake_iscc.write_bytes(b"iscc")
                with (
                    mock.patch.object(publish_win.shutil, "which", return_value=None),
                    mock.patch.dict(os.environ, {"LOCALAPPDATA": "", "ProgramFiles": "", "ProgramFiles(x86)": ""}, clear=False),
                ):
                    self.assertIsNone(publish_win.find_inno_compiler())
            finally:
                os.chdir(old_cwd)

    def test_publish_mac_and_linux_dry_runs_and_fakes(self) -> None:
        mac_plan = publish_mac.plan_publish_mac(repo_root=REPO_ROOT)
        self.assertIn("mac-arm64", mac_plan["archiveName"])
        self.assertIn(mac_plan["version"], publish_mac.render_info_plist(mac_plan["version"]))
        self.assertTrue(publish_mac.run_publish_mac(mac_plan, dry_run=True)["dryRun"])

        mac_out = io.StringIO()
        with (
            mock.patch.dict(os.environ, {"HANDY_MAX_PARALLELISM": "5"}),
            contextlib.redirect_stdout(mac_out),
        ):
            self.assertEqual(publish_mac.main(["--dry-run"]), 0)
        self.assertEqual(json.loads(mac_out.getvalue())["maxParallelism"], 5)

        linux_out = io.StringIO()
        with (
            mock.patch.dict(os.environ, {"HANDY_MAX_PARALLELISM": "5"}),
            contextlib.redirect_stdout(linux_out),
        ):
            self.assertEqual(publish_linux.main(["--dry-run"]), 0)
        self.assertEqual(json.loads(linux_out.getvalue())["maxParallelism"], 5)

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            brew_dir = root / "brew" / "lib"
            brew_dir.mkdir(parents=True)
            (brew_dir / "libmpv.2.dylib").write_bytes(b"dylib")
            mac_rel = root / "mac-rel"
            mac_rel.mkdir()
            (root / "src" / "HandyPlaylistPlayer.App").mkdir(parents=True)
            (root / "src" / "HandyPlaylistPlayer.App" / "HandyPlaylistPlayer.App.csproj").write_text(
                "<Project><PropertyGroup><Version>1.2.3</Version></PropertyGroup></Project>",
                encoding="utf-8",
            )
            fake_mac_plan = publish_mac.plan_publish_mac(repo_root=root, max_parallelism=3)
            mac_cmds: list[list[str]] = []
            mac_links: list[tuple[str, str]] = []

            def fake_mac_runner(cmd: list[str], _cwd: Path) -> tuple[int, str, str]:
                mac_cmds.append(list(cmd))
                if cmd[:2] == ["dotnet", "publish"]:
                    out_dir = Path(cmd[cmd.index("-o") + 1])
                    out_dir.mkdir(parents=True, exist_ok=True)
                    (out_dir / "HandyPlayer").write_bytes(b"apphost")
                    (out_dir / "HandyPlayer.dll").write_bytes(b"dll")
                    return 0, "", ""
                if cmd[0] in ("brew", "/opt/homebrew/bin/brew"):
                    return 0, f"{root / 'brew'}\n", ""
                if cmd[0] == "install_name_tool":
                    return 0, "", ""
                if cmd[:2] == ["otool", "-L"]:
                    return 0, f"{cmd[2]}:\n\t/usr/lib/libSystem.B.dylib (compatibility version 1.0.0)\n", ""
                if cmd[:2] == ["otool", "-D"]:
                    return 0, f"{cmd[2]}:\n@executable_path/{Path(cmd[2]).name}\n", ""
                if cmd[:2] == ["file", "-b"]:
                    return 0, "Mach-O 64-bit executable arm64\n", ""
                if cmd[0] == "codesign":
                    return 0, "", ""
                if cmd[0] == "zip":
                    (mac_rel / cmd[3]).write_bytes(b"zip")
                    return 0, "", ""
                if cmd[0] == "hdiutil":
                    Path(cmd[-1]).write_bytes(b"dmg")
                    return 0, "", ""
                return 1, "", f"unexpected: {cmd}"

            mac_res = publish_mac.run_publish_mac(
                fake_mac_plan,
                runner=fake_mac_runner,
                env_initializer=lambda _r: None,
                release_root_factory=lambda _r, _rid: mac_rel,
                symlink_fn=lambda link, target: mac_links.append((link.name, target)),
            )
            self.assertEqual(mac_res["bundledLibraries"], 1)
            self.assertEqual(mac_links, [("Applications", "/Applications")])
            self.assertTrue(Path(mac_res["zipPath"]).is_file())
            self.assertTrue(Path(mac_res["dmgPath"]).is_file())
            self.assertTrue(any(c[:2] == ["dotnet", "publish"] and "-maxcpucount:3" in c for c in mac_cmds))
            self.assertIn("1.2.3", (mac_rel / "HandyPlayer.app" / "Contents" / "Info.plist").read_text(encoding="utf-8"))

            rel_root = root / "release"
            rel_root.mkdir()
            linux_plan = publish_linux.plan_publish_linux(repo_root=root)
            self.assertTrue(publish_linux.run_publish_linux(linux_plan, dry_run=True)["dryRun"])

            def fake_runner(cmd: list[str], _cwd: Path, _env: dict[str, str] | None) -> tuple[int, str, str]:
                if cmd[0] == "dotnet" and cmd[1] == "msbuild":
                    return 0, "1.2.3\n", ""
                if cmd[0] == "dotnet" and cmd[1] == "publish":
                    out_dir = Path(cmd[cmd.index("-o") + 1])
                    out_dir.mkdir(parents=True, exist_ok=True)
                    (out_dir / "HandyPlayer").write_bytes(b"bin")
                    return 0, "", ""
                if cmd[0] == "dpkg-deb":
                    Path(cmd[-1]).write_bytes(b"deb")
                    return 0, "", ""
                return 1, "", f"unexpected: {cmd}"

            symlinks: list[tuple[str, str]] = []
            res = publish_linux.run_publish_linux(
                linux_plan,
                runner=fake_runner,
                env_initializer=lambda _r: None,
                release_root_factory=lambda _r, _rid: rel_root,
                appimagetool_path="",
                symlink_fn=lambda link, target: symlinks.append((link.name, target)),
            )
            self.assertEqual(symlinks, [("HandyPlayer", "/opt/HandyPlayer/HandyPlayer")])
            self.assertTrue(Path(res["tarPath"]).is_file())
            self.assertTrue(Path(res["debPath"]).is_file())


class BenchmarkReleaseSmokeBranchTests(unittest.TestCase):
    def test_benchmarks_dry_run_and_fake(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            bench_out = root / "bench-out"
            bplan = run_bench.plan_benchmarks(out_dir=str(bench_out), framework="net10.0", runtime_async="off", root=root)
            self.assertEqual(run_bench.run_benchmarks(bplan, dry_run=True), 0)
            self.assertFalse(bench_out.exists())
            self.assertEqual(
                bplan["command"],
                [
                    "dotnet",
                    "run",
                    "-c",
                    "Release",
                    "-f",
                    "net10.0",
                    "--project",
                    str(root / "benchmarks" / "HandyPlaylistPlayer.Benchmarks" / "HandyPlaylistPlayer.Benchmarks.csproj"),
                    "-p:HandyMultiTarget=true",
                    "-p:HandyRuntimeAsync=off",
                    "--",
                    "--filter",
                    "*",
                    "--artifacts",
                    str(bench_out),
                ],
            )
            bench_calls: list[tuple[list[str], Path]] = []
            rc = run_bench.run_benchmarks(
                bplan,
                runner=lambda cmd, cwd: bench_calls.append((list(cmd), cwd)) or 0,
                env_initializer=lambda _r: None,
            )
            self.assertEqual(rc, 0)
            self.assertTrue(bench_out.is_dir())
            self.assertEqual(bench_calls, [(bplan["command"], root)])

            portable = root / "portable"
            portable.mkdir()
            (portable / "HandyPlayer.exe").write_bytes(b"exe")
            (root / "installer-win.wxs").write_text('<MediaTemplate CompressionLevel="$(var.CabCompression)" />\n', encoding="utf-8")
            mplan = measure_msi.plan_msi_benchmark(portable_directory=str(portable), levels=("high",), repo_root=root)
            self.assertTrue(measure_msi.run_msi_benchmark(mplan, dry_run=True)["dryRun"])
            self.assertFalse((root / ".harness").exists())

            out_dir = root / ".harness" / "msi-profile" / "run1"
            out_dir.mkdir(parents=True)
            msi_cmds: list[list[str]] = []

            def fake_msi_runner(cmd: list[str], _cwd: Path) -> tuple[int, str, str]:
                msi_cmds.append(list(cmd))
                if cmd[:2] == ["dotnet", "msbuild"]:
                    return 0, "1.2.3\n", ""
                if cmd[0] == "fake-wix" and cmd[1] == "extension":
                    return 0, "", ""
                if cmd[0] == "fake-wix" and cmd[1] == "build":
                    Path(cmd[cmd.index("-o") + 1]).write_bytes(b"msi-bytes")
                    return 0, "", ""
                if cmd[0] == "fake-wix" and cmd[:3] == ["fake-wix", "msi", "validate"]:
                    return 0, "", ""
                if cmd[:2] == ["git", "rev-parse"]:
                    return 0, "a" * 40 + "\n", ""
                if cmd == ["fake-wix", "--version"]:
                    return 0, "6.0.2\n", ""
                return 1, "", f"unexpected: {cmd}"

            inputs = verify_pkg.list_tree_files(portable)
            manifest_hash = verify_pkg.compute_portable_manifest_hash(inputs)
            summary = measure_msi.run_msi_benchmark(
                mplan,
                runner=fake_msi_runner,
                env_initializer=lambda _r: None,
                output_root_factory=lambda _r, _p: out_dir,
                wix_path_override="fake-wix",
                verifier=lambda **_kw: {
                    "result": "passed",
                    "portableManifest": {"fileCount": len(inputs), "sha256": manifest_hash},
                },
            )
            self.assertEqual(len(summary["measurements"]), 1)
            self.assertEqual(summary["measurements"][0]["compression"], "high")
            self.assertTrue((out_dir / "inputs.json").is_file())
            self.assertTrue((out_dir / "measurements.json").is_file())
            self.assertTrue(any(c[:2] == ["fake-wix", "build"] for c in msi_cmds))

    def test_release_plan_overrides_lock_and_flows(self) -> None:
        sha = "c" * 40
        plan = release.build_release_plan(
            repo_root=REPO_ROOT,
            target="win-x64",
            mode="plan",
            expected_sha=sha,
            output_directory="out",
            package_profile="Candidate",
        )
        self.assertEqual(plan["uploadPolicy"], "draft-only")
        self.assertEqual(
            plan["validation"],
            {"executable": sys.executable, "arguments": ["-B", str(REPO_ROOT / "validate.py"), "--coverage", "--max-parallelism", "2"]},
        )
        self.assertEqual(
            plan["packaging"],
            {
                "executable": sys.executable,
                "arguments": [
                    "-B",
                    str(REPO_ROOT / "publish_win.py"),
                    "--require-msi",
                    "--package-profile",
                    "Candidate",
                    "--max-parallelism",
                    "2",
                ],
            },
        )
        mac_plan = release.build_release_plan(
            repo_root=REPO_ROOT,
            target="osx-arm64",
            mode="plan",
            expected_sha=sha,
            output_directory="out",
        )
        self.assertEqual(mac_plan["packaging"]["arguments"][:2], ["-B", str(REPO_ROOT / "publish_mac.py")])
        linux_plan = release.build_release_plan(
            repo_root=REPO_ROOT,
            target="linux-x64",
            mode="plan",
            expected_sha=sha,
            output_directory="out",
        )
        self.assertEqual(linux_plan["packaging"]["arguments"][:2], ["-B", str(REPO_ROOT / "publish_linux.py")])
        with self.assertRaises(release.ReleaseError):
            release.build_release_plan(
                target="osx-arm64",
                mode="plan",
                expected_sha=sha,
                output_directory="out",
                package_profile="Candidate",
            )
        with self.assertRaises(release.ReleaseError):
            release.assert_release_native_loader_overrides("osx-arm64", {"DYLD_LIBRARY_PATH": "/tmp"})
        with self.assertRaises(release.ReleaseError):
            release.assert_release_native_loader_overrides("linux-x64", {"LD_PRELOAD": "/tmp/x.so"})

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            out = root / ".harness" / "req1"
            dry = release.run_release(
                repo_root=root,
                target="win-x64",
                mode="plan",
                expected_sha=sha,
                output_directory=str(out),
                dry_run=True,
            )
            self.assertEqual(dry["sourceSha"], sha)
            self.assertFalse((root / ".harness").exists())

            env_id = {
                "schemaVersion": 2,
                "hostName": "host",
                "nativeOS": "win",
                "nativeArchitecture": "x64",
                "processArchitecture": "x64",
                "dotnetSdkVersion": "11.0.100",
                "validationRuntime": "offline-unit-headless-ui",
                "nativeMedia": "not-exercised",
                "packagingNativeInput": {
                    "kind": "reviewed-repository-pin",
                    "name": "libmpv",
                    "version": "1",
                    "source": "eng/native-dependencies.json",
                    "path": "src/libmpv-2.dll",
                    "bytes": 100,
                    "sha256": "d" * 64,
                    "lockFileSha256": "e" * 64,
                },
            }

            def fake_git(r: Path, args: tuple[str, ...]) -> tuple[int, bytes, bytes]:
                if args == ("rev-parse", "--path-format=absolute", "--git-common-dir"):
                    return 0, f"{r / '.git'}\n".encode(), b""
                if args == ("rev-parse", "HEAD"):
                    return 0, f"{sha}\n".encode(), b""
                if args[0] == "status":
                    return 0, b"", b""
                if args[0] == "check-ignore":
                    return 0, b"", b""
                return 1, b"", b""

            # Detect OS vs process arch mismatch without injecting process_arch.
            with mock.patch.object(release, "_detect_host_and_process_arch", return_value=("x64", "x86")):
                with self.assertRaises(release.ReleaseError):
                    release.run_release(
                        repo_root=root,
                        target="win-x64",
                        mode="validate",
                        expected_sha=sha,
                        output_directory=str(out),
                        git_runner=fake_git,
                        env_initializer=lambda _r: None,
                        env_identity_fn=lambda _r, _t: env_id,
                        native_platform="win",
                    )

            val_res = release.run_release(
                repo_root=root,
                target="win-x64",
                mode="validate",
                expected_sha=sha,
                output_directory=str(out),
                package_profile="Candidate",
                runner=lambda _c, _d: (0, "ok\n", ""),
                git_runner=fake_git,
                env_initializer=lambda _r: None,
                env_identity_fn=lambda _r, _t: env_id,
                native_platform="win",
                native_arch="x64",
                process_arch="x64",
            )
            self.assertEqual(val_res["status"], "passed")
            self.assertTrue((out / "validation.json").is_file())
            lock_path = root / ".harness" / "release.lock"
            self.assertTrue(lock_path.is_file())

            # Held lock blocks release run.
            held = project_root.open_exclusive_lock(lock_path)
            try:
                with self.assertRaises(release.ReleaseError):
                    release.run_release(
                        repo_root=root,
                        target="win-x64",
                        mode="validate",
                        expected_sha=sha,
                        output_directory=str(root / ".harness" / "req2"),
                        git_runner=fake_git,
                        env_initializer=lambda _r: None,
                        env_identity_fn=lambda _r, _t: env_id,
                        native_platform="win",
                        native_arch="x64",
                        process_arch="x64",
                    )
            finally:
                project_root.close_exclusive_lock(held)

            # Directory/link at release.lock is rejected before acquiring lock.
            bad_lock_root = root / "bad-lock-repo"
            (bad_lock_root / ".harness" / "release.lock").mkdir(parents=True)
            with self.assertRaises(release.ReleaseError):
                release.run_release(
                    repo_root=bad_lock_root,
                    target="win-x64",
                    mode="validate",
                    expected_sha=sha,
                    output_directory=str(bad_lock_root / ".harness" / "req"),
                    git_runner=fake_git,
                    env_initializer=lambda _r: None,
                    env_identity_fn=lambda _r, _t: env_id,
                    native_platform="win",
                    native_arch="x64",
                    process_arch="x64",
                )

            # Parent-directory symlink resolution in get_canonical_native_file.
            real_dir = root / "cellar" / "mpv" / "1.0" / "lib"
            real_dir.mkdir(parents=True)
            real_lib = real_dir / "libmpv.2.dylib"
            real_lib.write_bytes(b"dylib")
            alias_parent = root / "opt" / "mpv" / "lib"
            with mock.patch.object(Path, "resolve", return_value=real_dir):
                self.assertEqual(release.get_canonical_native_file(alias_parent / "libmpv.2.dylib"), real_lib)

            pkg_meta = {
                "schemaVersion": 1,
                "packageProfile": "Candidate",
                "requiredMsi": True,
                "innoStatus": "skipped-profile",
                "msiCompression": "medium",
                "stageSeconds": {k: 0 for k in release.STAGE_KEYS},
            }

            def fake_pkg_runner(cmd: list[str], _d: Path) -> tuple[int, str, str]:
                artifacts_dir = Path(os.environ["HANDY_RELEASE_OUTPUT"])
                artifacts_dir.mkdir(parents=True, exist_ok=True)
                (artifacts_dir / "HandyPlayer-1.0.0-win-x64.zip").write_bytes(b"zip")
                (artifacts_dir / "HandyPlayer-1.0.0-win-x64.msi").write_bytes(b"msi")
                (artifacts_dir / "SHA256SUMS-win-x64.txt").write_bytes(b"sums")
                (artifacts_dir / "native-dependency.json").write_bytes(b"{}")
                return 0, f"HANDY_PACKAGE_RESULT {json.dumps(pkg_meta)}\n", ""

            with mock.patch.dict(os.environ, {"PREBUILT_DIR": "keep-me", "HANDY_NO_RESTORE": "1"}, clear=False):
                pkg_res = release.run_release(
                    repo_root=root,
                    target="win-x64",
                    mode="package",
                    expected_sha=sha,
                    output_directory=str(out),
                    package_profile="Candidate",
                    runner=fake_pkg_runner,
                    git_runner=fake_git,
                    env_initializer=lambda _r: None,
                    env_identity_fn=lambda _r, _t: env_id,
                    native_platform="win",
                    native_arch="x64",
                    process_arch="x64",
                )
                self.assertEqual(os.environ["PREBUILT_DIR"], "keep-me")
                self.assertEqual(os.environ["HANDY_NO_RESTORE"], "1")
                self.assertNotIn("HANDY_RELEASE_OUTPUT", os.environ)
            self.assertEqual(pkg_res["status"], "packaged")
            self.assertTrue((out / "artifact-manifest.json").is_file())

            upload_calls: list[dict[str, Any]] = []
            up_res = release.run_release(
                repo_root=root,
                target="win-x64",
                mode="upload",
                expected_sha=sha,
                output_directory=str(out),
                package_profile="Candidate",
                git_runner=fake_git,
                env_initializer=lambda _r: None,
                env_identity_fn=lambda _r, _t: env_id,
                draft_uploader=lambda **kw: upload_calls.append(kw) or {"url": "https://github.com/x/y", "tag": "t"},
                native_platform="win",
                native_arch="x64",
                process_arch="x64",
            )
            self.assertEqual(up_res["status"], "uploaded")
            self.assertEqual(len(upload_calls[0]["artifacts"]), 4)

            # Uppercase .EXE rejected in Candidate package mode.
            out_exe = root / ".harness" / "req-exe"
            release.run_release(
                repo_root=root,
                target="win-x64",
                mode="validate",
                expected_sha=sha,
                output_directory=str(out_exe),
                package_profile="Candidate",
                runner=lambda _c, _d: (0, "ok\n", ""),
                git_runner=fake_git,
                env_initializer=lambda _r: None,
                env_identity_fn=lambda _r, _t: env_id,
                native_platform="win",
                native_arch="x64",
                process_arch="x64",
            )

            def fake_pkg_with_upper_exe(_cmd: list[str], _d: Path) -> tuple[int, str, str]:
                artifacts_dir = Path(os.environ["HANDY_RELEASE_OUTPUT"])
                artifacts_dir.mkdir(parents=True, exist_ok=True)
                (artifacts_dir / "HandyPlayer-1.0.0-win-x64.zip").write_bytes(b"zip")
                (artifacts_dir / "HandyPlayer-1.0.0-win-x64.msi").write_bytes(b"msi")
                (artifacts_dir / "SHA256SUMS-win-x64.txt").write_bytes(b"sums")
                (artifacts_dir / "native-dependency.json").write_bytes(b"{}")
                (artifacts_dir / "HandyPlayer-1.0.0-win-x64-setup.EXE").write_bytes(b"exe")
                return 0, f"HANDY_PACKAGE_RESULT {json.dumps(pkg_meta)}\n", ""

            with self.assertRaises(release.ReleaseError):
                release.run_release(
                    repo_root=root,
                    target="win-x64",
                    mode="package",
                    expected_sha=sha,
                    output_directory=str(out_exe),
                    package_profile="Candidate",
                    runner=fake_pkg_with_upper_exe,
                    git_runner=fake_git,
                    env_initializer=lambda _r: None,
                    env_identity_fn=lambda _r, _t: env_id,
                    native_platform="win",
                    native_arch="x64",
                    process_arch="x64",
                )

            # Uppercase .EXE rejected in Candidate upload mode.
            upper_exe_path = out / "artifacts" / "HandyPlayer-1.0.0-win-x64-setup.EXE"
            upper_exe_path.write_bytes(b"exe")
            manifest_data = json.loads((out / "artifact-manifest.json").read_text(encoding="utf-8"))
            manifest_data["artifacts"].append(
                {
                    "path": os.path.relpath(upper_exe_path, root).replace(os.sep, "/"),
                    "size": 3,
                    "sha256": _sha256_bytes(b"exe"),
                }
            )
            (out / "artifact-manifest.json").write_text(json.dumps(manifest_data), encoding="utf-8")
            with self.assertRaises(release.ReleaseError):
                release.run_release(
                    repo_root=root,
                    target="win-x64",
                    mode="upload",
                    expected_sha=sha,
                    output_directory=str(out),
                    package_profile="Candidate",
                    git_runner=fake_git,
                    env_initializer=lambda _r: None,
                    env_identity_fn=lambda _r, _t: env_id,
                    draft_uploader=lambda **_kw: (_ for _ in ()).throw(AssertionError("uploader must not run")),
                    native_platform="win",
                    native_arch="x64",
                    process_arch="x64",
                )

    def test_smoke_windows_and_check_branch(self) -> None:
        splan = smoke_win.plan_smoke(version="1.1.28", commit="f" * 40, repo_root=REPO_ROOT)
        self.assertEqual(splan["releaseTag"], f"ci-test-win-x64-candidate-{'f' * 40}")
        self.assertTrue(smoke_win.run_smoke(splan, dry_run=True)["dryRun"])

        if os.name == "nt":
            user32, _ = smoke_win._load_user32()
            self.assertEqual(len(user32.EnumWindows.argtypes), 2)
            self.assertEqual(len(user32.PostMessageW.argtypes), 4)
            self.assertEqual(user32.GetWindowThreadProcessId.restype, smoke_win.wintypes.DWORD)

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            exe = root / "HandyPlayer.exe"
            exe.write_bytes(b"exe")
            local_plan = smoke_win.plan_smoke(exe=str(exe), repo_root=root)

            def ok_driver(_e: Path, data_dir: Path, _v: str) -> dict[str, Any]:
                log_dir = data_dir / "logs"
                log_dir.mkdir(parents=True)
                (log_dir / "app.log").write_text("[INF] started\n", encoding="utf-8")
                return {"startMs": 100, "closeMs": 50, "exitCode": 0, "secondCopyRefused": True}

            res = smoke_win.run_smoke(
                local_plan,
                version_reader=lambda _p: "1.1.28",
                app_driver=ok_driver,
            )
            self.assertEqual(res["result"], "PASS")
            self.assertFalse(Path(local_plan["workDirectory"]).exists())

            # Missing logs/ directory must fail.
            with self.assertRaises(smoke_win.SmokeError):
                smoke_win.run_smoke(
                    local_plan,
                    version_reader=lambda _p: "1.1.28",
                    app_driver=lambda _e, _d, _v: {"startMs": 100, "closeMs": 50, "exitCode": 0, "secondCopyRefused": True},
                )

            def err_driver(_e: Path, data_dir: Path, _v: str) -> dict[str, Any]:
                log_dir = data_dir / "logs"
                log_dir.mkdir(parents=True)
                (log_dir / "app.log").write_text("[ERR] boom\n", encoding="utf-8")
                return {"startMs": 100, "closeMs": 50, "exitCode": 0, "secondCopyRefused": True}

            with self.assertRaises(smoke_win.SmokeError):
                smoke_win.run_smoke(local_plan, version_reader=lambda _p: "1.1.28", app_driver=err_driver)

            # Check-branch tests stay isolated inside TemporaryDirectory (never touch REPO_ROOT).
            calls: list[tuple[list[str], Path]] = []

            def fake_branch_runner(cmd: list[str], cwd: Path) -> tuple[int, str, str]:
                calls.append((list(cmd), cwd))
                if cmd[:2] == ["git", "rev-parse"] and "--git-common-dir" in cmd:
                    return 0, f"{root / '.git'}\n", ""
                if cmd[:2] == ["git", "rev-parse"] and "--short" in cmd:
                    return 0, "abc1234\n", ""
                if "eng/build.py" in cmd:
                    return 1, "log on WINDOWS11-VM: C:\\fake\\validate-1.log\n", ""
                return 0, "", ""

            cplan = check_branch.plan_check_branch(
                branch="py/batch1",
                old_commit="HEAD~1",
                target_or_paths=["src/Foo.cs"],
                repo_root=root,
                runner=fake_branch_runner,
            )
            self.assertEqual(cplan["buildCommand"], [sys.executable, "-B", "eng/build.py", "validate", "--target", "win-x64"])
            dry = check_branch.run_check_branch(cplan, dry_run=True, runner=fake_branch_runner)
            self.assertTrue(dry["dryRun"])
            calls.clear()
            cres = check_branch.run_check_branch(
                cplan,
                runner=fake_branch_runner,
                log_reader=lambda _h, _p, _r, _c: "ok\nerror CS1002: ; expected\nline2\n",
            )
            self.assertEqual(cres["exitCode"], 1)
            self.assertEqual(cres["summary"], ["error CS1002: ; expected", "line2"])
            wt_path = Path(cplan["worktreePath"])
            self.assertEqual(
                calls,
                [
                    (["git", "worktree", "add", "-q", "-b", "check/check-abc1234-old", str(wt_path), "abc1234"], root),
                    (["git", "-C", str(wt_path), "checkout", "-q", "HEAD~1", "--", "src/Foo.cs"], root),
                    (["git", "-C", str(wt_path), "commit", "-qm", "Temporary: old source to prove new tests"], root),
                    ([sys.executable, "-B", "eng/build.py", "validate", "--target", "win-x64"], wt_path),
                    (["git", "worktree", "remove", "--force", str(wt_path)], root),
                    (["git", "branch", "-qD", "check/check-abc1234-old"], root),
                ],
            )
            self.assertEqual(
                check_branch.parse_validation_log_location("log on PC-MARC: C:\\evil'; Calc.exe\\validate-1.log"),
                (None, None),
            )
            with self.assertRaises(check_branch.CheckBranchError):
                check_branch._read_remote_or_local_log("PC-MARC", "C:\\evil'; Calc", fake_branch_runner, root)


class CliMainExceptionHandlingTests(unittest.TestCase):
    def test_main_catches_helper_exceptions(self) -> None:
        cases = (
            (publish_win, "run_publish_win", publish_win._windows_tools.WindowsToolsError("boom"), ["--dry-run"], 1),
            (publish_win, "run_publish_win", publish_win._native_dep.NativeDependencyError("boom"), ["--dry-run"], 1),
            (publish_mac, "run_publish_mac", publish_mac._harness_env.HarnessEnvError("boom"), ["--dry-run"], 1),
            (publish_linux, "run_publish_linux", publish_linux._harness_env.HarnessEnvError("boom"), ["--dry-run"], 1),
            (
                measure_msi,
                "run_msi_benchmark",
                measure_msi._verifier.PackageVerificationError("boom"),
                ["--portable-directory", str(REPO_ROOT), "--dry-run"],
                1,
            ),
            (
                run_bench,
                "run_benchmarks",
                run_bench._harness_env.HarnessEnvError("boom"),
                ["--out-dir", str(REPO_ROOT), "--dry-run"],
                2,
            ),
            (
                release,
                "run_release",
                release._publish_draft.PublishDraftError("boom"),
                ["--target", "win-x64", "--expected-sha", "a" * 40, "--output-directory", "out", "--dry-run"],
                1,
            ),
            (
                verify_pkg,
                "verify_windows_package",
                verify_pkg._project_root.InvalidProjectRoot("boom"),
                ["--msi", "a", "--portable-directory", "b", "--output-directory", "c", "--dry-run"],
                1,
            ),
        )
        for mod, fn_name, exc, argv, expected_code in cases:
            stderr_buf = io.StringIO()
            with mock.patch.object(mod, fn_name, side_effect=exc), contextlib.redirect_stderr(stderr_buf):
                if mod is measure_msi:
                    with mock.patch.object(mod, "plan_msi_benchmark", return_value={}):
                        code = mod.main(argv)
                else:
                    code = mod.main(argv)
            self.assertEqual(code, expected_code, f"{mod.__name__} returned {code}")
            self.assertIn("ERROR: boom", stderr_buf.getvalue())


if __name__ == "__main__":
    unittest.main()
