"""Offline unit tests for project-local WiX tool restore and env helpers (migrated from tests/Tools.Tests.ps1)."""

from __future__ import annotations

import importlib.util
import os
import shutil
import stat
import sys
import tempfile
import unittest
from collections.abc import Iterator, Sequence
from contextlib import contextmanager
from pathlib import Path
from types import ModuleType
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


windows_tools = _load("eng/windows_tools.py", "handy_eng_windows_tools")
restore_tools = _load("eng/restore_tools.py", "test_eng_restore_tools")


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
    raw = tempfile.mkdtemp(prefix="handy-tools-")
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


class ToolsRestoreTests(unittest.TestCase):
    def test_plan_reports_pinned_version_and_changes_no_state_or_env(self) -> None:
        with _temp_dir() as root:
            cli_home_before = os.environ.get("DOTNET_CLI_HOME")
            path_before = os.environ.get("PATH")
            plan = restore_tools.plan_restore_tools(root)
            self.assertEqual(plan["version"], "6.0.2")
            self.assertRegex(plan["command"], r"dotnet tool install wix .*--version 6\.0\.2 .*--tool-path")
            self.assertFalse((root / ".harness").exists())
            self.assertEqual(os.environ.get("DOTNET_CLI_HOME"), cli_home_before)
            self.assertEqual(os.environ.get("PATH"), path_before)

            dotnet_calls: list[list[str]] = []

            def fail_if_called(argv: Sequence[str]) -> tuple[int, str, str]:
                dotnet_calls.append(list(argv))
                raise AssertionError("dry-run must not invoke dotnet")

            dry = restore_tools.apply_restore_tools(root, dry_run=True, check_windows=False, runner=fail_if_called)
            self.assertEqual(dry, plan)
            self.assertEqual(dotnet_calls, [])
            self.assertFalse((root / ".harness").exists())

    def test_version_parser_and_windows_tool_env_initialization(self) -> None:
        self.assertEqual(windows_tools.parse_wix_version_output(["6.0.2+b3f3403"]), "6.0.2+b3f3403")
        with self.assertRaises(windows_tools.WindowsToolsError):
            windows_tools.parse_wix_version_output(["WiX version unknown"])

        with _temp_dir() as root:
            reuse_target = root / ".harness" / "tools" / "wix-6.0.2"
            reuse_target.mkdir(parents=True)
            wix_exe = reuse_target / "wix.exe"
            wix_exe.write_text("fixture executable", encoding="utf-8")

            def version_runner(argv: Sequence[str]) -> tuple[int, str, str]:
                self.assertEqual(list(argv), [str(wix_exe), "--version"])
                return 0, "6.0.2+b3f3403\n", ""

            resolved = windows_tools.get_wix_path(root, runner=version_runner)
            self.assertEqual(resolved, wix_exe)

            fake_path = os.pathsep.join([r"C:\global\wix", str(reuse_target), r"C:\Windows\System32"])
            with mock.patch.dict(os.environ, {"PATH": fake_path, "WIX_EXTENSIONS": ""}, clear=False):
                initialized = windows_tools.initialize_windows_tool_env(root, runner=version_runner)
                self.assertEqual(initialized, wix_exe)
                self.assertTrue(os.environ["PATH"].lower().startswith((str(reuse_target) + os.pathsep).lower()))
                self.assertEqual(os.environ["WIX_EXTENSIONS"], str(root / ".harness" / "wix"))

    def test_reparse_and_link_guards(self) -> None:
        with _temp_dir() as contract_root:
            # Linked wix.exe executable (skip if host forbids file symlinks).
            exe_link_root = contract_root / "exe-link"
            exe_link_dir = exe_link_root / ".harness" / "tools" / "wix-6.0.2"
            exe_link_dir.mkdir(parents=True)
            exe_target = contract_root / "wix-executable-target"
            exe_target.write_text("fixture target", encoding="utf-8")
            exe_link = exe_link_dir / "wix.exe"
            try:
                exe_link.symlink_to(exe_target)
            except OSError:
                pass
            else:
                with self.assertRaisesRegex(windows_tools.WindowsToolsError, "executable must not be a link"):
                    windows_tools.get_wix_path(exe_link_root)

            # Junction/symlink extension cache must fail before mutating PATH or WIX_EXTENSIONS.
            cache_link_root = contract_root / "extension-link"
            cache_tool_dir = cache_link_root / ".harness" / "tools" / "wix-6.0.2"
            cache_tool_dir.mkdir(parents=True)
            (cache_tool_dir / "wix.exe").write_text("fixture executable", encoding="utf-8")
            cache_link = cache_link_root / ".harness" / "wix"
            _create_dir_link(cache_link, contract_root)
            try:
                with mock.patch.dict(os.environ, {"PATH": r"C:\Windows\System32", "WIX_EXTENSIONS": "orig"}, clear=False):
                    with self.assertRaisesRegex(windows_tools.WindowsToolsError, "must not use a link or junction"):
                        windows_tools.initialize_windows_tool_env(
                            cache_link_root,
                            runner=lambda _argv: (0, "6.0.2\n", ""),
                        )
                    self.assertEqual(os.environ["PATH"], r"C:\Windows\System32")
                    self.assertEqual(os.environ["WIX_EXTENSIONS"], "orig")
            finally:
                _remove_dir_link(cache_link)

            # Junction/symlink project root ancestor must be refused before dotnet runs.
            real_root = contract_root / "real-root"
            real_root.mkdir()
            link_root = contract_root / "linked-root"
            _create_dir_link(link_root, real_root)
            try:
                calls: list[list[str]] = []
                with self.assertRaisesRegex(windows_tools.WindowsToolsError, "must not use a link or junction"):
                    restore_tools.apply_restore_tools(
                        link_root,
                        check_windows=False,
                        runner=lambda argv: calls.append(list(argv)) or (0, "", ""),
                        env_initializer=lambda _r: None,
                    )
                self.assertEqual(calls, [])
            finally:
                _remove_dir_link(link_root)

    def test_reuse_mismatch_unknown_failure_and_install_flows(self) -> None:
        with _temp_dir() as contract_root:
            # Reuse matching pinned version (with build metadata).
            reuse_root = contract_root / "reuse"
            reuse_dir = reuse_root / ".harness" / "tools" / "wix-6.0.2"
            reuse_dir.mkdir(parents=True)
            (reuse_dir / "wix.exe").write_text("fixture executable", encoding="utf-8")
            dotnet_calls: list[list[str]] = []

            def reuse_runner(argv: Sequence[str]) -> tuple[int, str, str]:
                if argv[0] == "dotnet":
                    dotnet_calls.append(list(argv))
                    return 0, "Package Id Version Commands\n---------- ------- --------\nwix 6.0.2+b3f3403 wix\n", ""
                return 0, "6.0.2+b3f3403\n", ""

            reused = restore_tools.apply_restore_tools(
                reuse_root,
                check_windows=False,
                runner=reuse_runner,
                env_initializer=lambda _r: None,
            )
            self.assertEqual(reused["status"], "reused")
            self.assertEqual(reused["version"], "6.0.2+b3f3403")
            self.assertEqual(dotnet_calls, [["dotnet", "tool", "list", "--tool-path", str(reuse_dir)]])

            # Mismatching installed version must fail before dotnet tool list/install and preserve target.
            mismatch_root = contract_root / "mismatch"
            mismatch_dir = mismatch_root / ".harness" / "tools" / "wix-6.0.2"
            mismatch_dir.mkdir(parents=True)
            (mismatch_dir / "wix.exe").write_text("mismatched fixture executable", encoding="utf-8")
            dotnet_calls.clear()

            def mismatch_runner(argv: Sequence[str]) -> tuple[int, str, str]:
                if argv[0] == "dotnet":
                    dotnet_calls.append(list(argv))
                return 0, "6.0.3\n", ""

            with self.assertRaisesRegex(windows_tools.WindowsToolsError, "does not match pinned version"):
                restore_tools.apply_restore_tools(
                    mismatch_root,
                    check_windows=False,
                    runner=mismatch_runner,
                    env_initializer=lambda _r: None,
                )
            self.assertTrue((mismatch_dir / "wix.exe").is_file())
            self.assertEqual(dotnet_calls, [])

            # Unknown existing target must be refused before dotnet and preserved.
            unknown_root = contract_root / "unknown"
            unknown_dir = unknown_root / ".harness" / "tools" / "wix-6.0.2"
            unknown_dir.mkdir(parents=True)
            (unknown_dir / "unknown.bin").write_text("preserve", encoding="utf-8")
            dotnet_calls.clear()
            with self.assertRaisesRegex(windows_tools.WindowsToolsError, r"unknown.*preserving it"):
                restore_tools.apply_restore_tools(
                    unknown_root,
                    check_windows=False,
                    runner=lambda argv: dotnet_calls.append(list(argv)) or (0, "", ""),
                    env_initializer=lambda _r: None,
                )
            self.assertEqual((unknown_dir / "unknown.bin").read_text(encoding="utf-8"), "preserve")
            self.assertEqual(dotnet_calls, [])

            # Install failure retains partial files and never requests global install or cache clear.
            failure_root = contract_root / "failure"
            failure_root.mkdir()
            failure_dir = failure_root / ".harness" / "tools" / "wix-6.0.2"
            dotnet_calls.clear()

            def fail_install_runner(argv: Sequence[str]) -> tuple[int, str, str]:
                if argv[0] == "dotnet":
                    dotnet_calls.append(list(argv))
                    target = Path(argv[argv.index("--tool-path") + 1])
                    target.mkdir(parents=True, exist_ok=True)
                    (target / "partial.restore").write_text("retained failure evidence", encoding="utf-8")
                    return 23, "", "install boom"
                return 1, "", ""

            with self.assertRaisesRegex(restore_tools.RestoreToolsError, "retaining any partial files"):
                restore_tools.apply_restore_tools(
                    failure_root,
                    check_windows=False,
                    runner=fail_install_runner,
                    env_initializer=lambda _r: None,
                )
            self.assertTrue((failure_dir / "partial.restore").is_file())
            self.assertEqual(len(dotnet_calls), 1)
            self.assertEqual(
                dotnet_calls[0],
                ["dotnet", "tool", "install", "wix", "--version", "6.0.2", "--tool-path", str(failure_dir)],
            )
            self.assertNotIn("--global", dotnet_calls[0])
            self.assertNotIn("cache", dotnet_calls[0])

            # Install success installs then verifies local tool store.
            success_root = contract_root / "install"
            success_root.mkdir()
            success_dir = success_root / ".harness" / "tools" / "wix-6.0.2"
            dotnet_calls.clear()

            def ok_install_runner(argv: Sequence[str]) -> tuple[int, str, str]:
                if argv[0] == "dotnet" and argv[1:3] == ["tool", "install"]:
                    dotnet_calls.append(list(argv))
                    target = Path(argv[argv.index("--tool-path") + 1])
                    target.mkdir(parents=True, exist_ok=True)
                    (target / "wix.exe").write_text("offline fixture", encoding="utf-8")
                    return 0, "", ""
                if argv[0] == "dotnet" and argv[1:3] == ["tool", "list"]:
                    dotnet_calls.append(list(argv))
                    return 0, "Package Id Version Commands\n---------- ------- --------\nwix 6.0.2 wix\n", ""
                return 0, "6.0.2\n", ""

            installed = restore_tools.apply_restore_tools(
                success_root,
                check_windows=False,
                runner=ok_install_runner,
                env_initializer=lambda _r: None,
            )
            self.assertEqual(installed["status"], "installed")
            self.assertEqual(installed["version"], "6.0.2")
            self.assertEqual(len(dotnet_calls), 2)
            self.assertEqual(dotnet_calls[0][:3], ["dotnet", "tool", "install"])
            self.assertEqual(dotnet_calls[1][:4], ["dotnet", "tool", "list", "--tool-path"])
            self.assertTrue((success_dir / "wix.exe").is_file())


if __name__ == "__main__":
    unittest.main()
