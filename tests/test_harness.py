"""Offline unit tests for validate.py, harness_env.py, and benchmarks/run_benchmarks.py (tests/Harness.Tests.ps1)."""

from __future__ import annotations

import contextlib
import ctypes
import importlib.util
import io
import os
import re
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time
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


harness_env = _load("harness_env.py", "handy_harness_env")
validate = _load("validate.py", "test_validate")
run_bench = _load("benchmarks/run_benchmarks.py", "test_run_benchmarks")


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def _skip_unix_pipe_selection(
    checkout_root: str,
    _primary_root: str,
    _platform_name: str,
    _architecture: str,
    _explicit_pipe_dir: str | None = None,
) -> harness_env.PipeSelection:
    # Fixture paths exceed macOS/Linux's 103-byte Unix socket limit; tests/test_pipe.py covers pipe setup.
    return harness_env.PipeSelection(path=f"{checkout_root.rstrip('/')}/.harness/tmp", fingerprint=None)


def _is_pid_alive(pid: int) -> bool:
    if os.name == "nt":
        from ctypes import wintypes

        process_query_limited_information = 0x1000
        still_active = 259
        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        kernel32.OpenProcess.restype = ctypes.c_void_p
        kernel32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(wintypes.DWORD)]
        kernel32.GetExitCodeProcess.restype = wintypes.BOOL
        kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
        kernel32.CloseHandle.restype = wintypes.BOOL
        handle = kernel32.OpenProcess(process_query_limited_information, False, pid)
        if not handle:
            return False
        try:
            exit_code = wintypes.DWORD()
            if not kernel32.GetExitCodeProcess(handle, ctypes.byref(exit_code)):
                return False
            return exit_code.value == still_active
        finally:
            kernel32.CloseHandle(handle)
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    stat_path = Path(f"/proc/{pid}/stat")
    if stat_path.exists():
        try:
            fields = stat_path.read_text(encoding="utf-8", errors="replace").split(") ", 1)
            if len(fields) == 2 and fields[1].startswith("Z"):
                return False
        except OSError:
            pass
    return True


def _force_kill_pid(pid: int) -> None:
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/T", "/F", "/PID", str(pid)],
            capture_output=True,
            timeout=15,
            check=False,
            creationflags=_creation_flags(),
        )
        return
    try:
        os.kill(pid, signal.SIGKILL)
    except OSError:
        pass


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
    raw = tempfile.mkdtemp(prefix="handy-harness-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


def _init_temp_git_repo(repo_dir: Path) -> None:
    template = repo_dir.parent / "empty-template"
    template.mkdir(exist_ok=True)
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
    env.update({"GIT_CONFIG_NOSYSTEM": "1", "GIT_OPTIONAL_LOCKS": "0", "GIT_TERMINAL_PROMPT": "0"})
    proc = subprocess.run(
        ["git", "-c", f"init.templateDir={template}", "init", "--quiet", str(repo_dir)],
        env=env,
        capture_output=True,
        text=True,
        timeout=60,
        check=False,
        creationflags=_creation_flags(),
    )
    if proc.returncode != 0:
        raise RuntimeError(f"git init failed: {proc.stderr}")


class HarnessTests(unittest.TestCase):
    def setUp(self) -> None:
        env_patcher = mock.patch.dict(os.environ, {}, clear=False)
        env_patcher.start()
        self.addCleanup(env_patcher.stop)
        os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)

    def test_plan_full_unit_ui_and_env_invariants(self) -> None:
        with _temp_dir() as fixture:
            repo = fixture / "repo"
            repo.mkdir()
            _init_temp_git_repo(repo)
            calls: list[list[str]] = []

            def fake_runner(command: Sequence[str], _timeout: float | None) -> tuple[int, str, str]:
                self.assertEqual(
                    os.environ.get("DOTNET_GENERATE_ASPNET_CERTIFICATE"),
                    "false",
                    "Certificate generation must be disabled before the first dotnet call.",
                )
                self.assertEqual(
                    os.environ.get("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"),
                    "false",
                    "Global tool PATH mutation must be disabled before the first dotnet call.",
                )
                calls.append(list(command))
                return 0, "", ""

            # Plan must never invoke dotnet, create .harness, or modify DOTNET_CLI_HOME.
            with (
                mock.patch.dict(os.environ, {}, clear=False),
                mock.patch.object(harness_env, "select_pipe_directory", side_effect=_skip_unix_pipe_selection),
            ):
                os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)
                os.environ.pop("DOTNET_CLI_HOME", None)
                os.environ.pop("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", None)
                os.environ.pop("DOTNET_GENERATE_ASPNET_CERTIFICATE", None)
                ui_plan = validate.plan_validation(repo_root=repo, suite="UI")
                dry = validate.run_validation(ui_plan, dry_run=True, runner=fake_runner, emit_text=False)
                self.assertEqual(dry["status"], "plan")
                self.assertEqual(calls, [])
                self.assertFalse((repo / ".harness").exists())
                self.assertNotIn("DOTNET_CLI_HOME", os.environ)

                # Full validation with coverage retains solution, warnaserror, coverlet, min tests, LiveDevice exclusion,
                # and bounded restore/build/test concurrency.
                full_plan = validate.plan_validation(repo_root=repo, coverage=True)
                full_res = validate.run_validation(full_plan, runner=fake_runner, emit_text=False)
                self.assertEqual(full_res["status"], "passed")
                self.assertEqual(len(calls), 3)
                self.assertEqual(calls[0][2], "HandyPlaylistPlayer.sln")
                self.assertIn("--disable-parallel", calls[0])
                self.assertIn("-maxcpucount:2", calls[0])
                self.assertIn("-warnaserror", calls[1])
                self.assertIn("-maxcpucount:2", calls[1])
                self.assertIn("--coverlet", calls[2])
                self.assertIn("--minimum-expected-tests", calls[2])
                self.assertIn("Category=LiveDevice", calls[2])
                idx = calls[2].index("--max-parallel-test-modules")
                self.assertEqual(calls[2][idx + 1], "2")

                # Unit suite with class filter, --no-restore, and --max-parallelism 1.
                calls.clear()
                unit_plan = validate.plan_validation(
                    repo_root=repo,
                    suite="Unit",
                    class_filter="*PlaybackCoordinatorTests",
                    no_restore=True,
                    max_parallelism=1,
                )
                unit_res = validate.run_validation(unit_plan, runner=fake_runner, emit_text=False)
                self.assertEqual(unit_res["status"], "passed")
                self.assertEqual(len(calls), 2)
                self.assertEqual(calls[0][2], "tests/HandyPlaylistPlayer.Tests/HandyPlaylistPlayer.Tests.csproj")
                self.assertIn("-maxcpucount:1", calls[0])
                self.assertIn("--project", calls[1])
                self.assertIn("--filter-class", calls[1])
                self.assertIn("*PlaybackCoordinatorTests", calls[1])
                idx = calls[1].index("--max-parallel-test-modules")
                self.assertEqual(calls[1][idx + 1], "1")

                # UI suite with --no-build and --include-live-device.
                calls.clear()
                ui_live_plan = validate.plan_validation(
                    repo_root=repo,
                    suite="UI",
                    no_build=True,
                    include_live_device=True,
                )
                ui_res = validate.run_validation(ui_live_plan, runner=fake_runner, emit_text=False)
                self.assertEqual(ui_res["status"], "passed")
                self.assertEqual(len(calls), 1)
                self.assertEqual(calls[0][3], "tests/HandyPlaylistPlayer.UiTests/HandyPlaylistPlayer.UiTests.csproj")
                self.assertNotIn("--filter-not-trait", calls[0])

                # Plan after initialization does not invoke dotnet; verify canonical harness paths.
                calls.clear()
                plan_again = validate.plan_validation(repo_root=repo, suite="UI")
                validate.run_validation(plan_again, dry_run=True, runner=fake_runner, emit_text=False)
                self.assertEqual(calls, [])
                self.assertEqual(Path(os.environ["DOTNET_CLI_HOME"]), repo / ".harness" / "dotnet")
                self.assertEqual(Path(os.environ["TMPDIR"]), repo / ".harness" / "tmp")
                self.assertEqual(os.environ["DOTNET_GENERATE_ASPNET_CERTIFICATE"], "false")
                nuget_packages = Path(os.environ["NUGET_PACKAGES"])
                self.assertTrue(str(nuget_packages).startswith(str(repo)))
                self.assertTrue(nuget_packages.is_dir())
                self.assertEqual(Path(os.environ["NUGET_SCRATCH"]), nuget_packages.parent / "scratch")
                self.assertTrue(Path(os.environ["NUGET_SCRATCH"]).is_dir())
                self.assertNotEqual(Path(os.environ["NUGET_SCRATCH"]), Path(os.environ["TEMP"]))
                self.assertEqual(Path(os.environ["NUGET_HTTP_CACHE_PATH"]), nuget_packages.parent / "http")

            # Check shell harness exports DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false.
            shell_text = (REPO_ROOT / "harness-env.sh").read_text(encoding="utf-8")
            self.assertRegex(shell_text, re.compile(r"^export DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false\r?$", re.MULTILINE))

            # Benchmark runner initializes canonical CLI env and selects checkout root as cwd.
            bench_calls: list[tuple[list[str], Path]] = []
            bench_out = repo / ".harness" / "benchmark-contracts" / "run1"
            with (
                mock.patch.dict(os.environ, {}, clear=False),
                mock.patch.object(harness_env, "select_pipe_directory", side_effect=_skip_unix_pipe_selection),
            ):
                os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)
                os.environ.pop("DOTNET_GENERATE_ASPNET_CERTIFICATE", None)
                os.environ.pop("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", None)
                bplan = run_bench.plan_benchmarks(out_dir=str(bench_out), root=repo)

                def fake_bench_runner(cmd: Sequence[str], cwd: Path) -> int:
                    self.assertEqual(os.environ.get("DOTNET_GENERATE_ASPNET_CERTIFICATE"), "false")
                    self.assertEqual(os.environ.get("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"), "false")
                    bench_calls.append((list(cmd), cwd))
                    return 0

                rc = run_bench.run_benchmarks(bplan, runner=fake_bench_runner)
                self.assertEqual(rc, 0)
                self.assertEqual(len(bench_calls), 1)
                self.assertEqual(bench_calls[0][0][1], "run")
                self.assertEqual(bench_calls[0][1], repo)

    def test_failure_step_preserves_exit_code_and_stops_later_stages(self) -> None:
        with _temp_dir() as repo:
            plan = validate.plan_validation(repo_root=repo)
            for idx, step_name in enumerate(("restore", "build", "test")):
                with self.subTest(step=step_name):
                    calls: list[str] = []

                    def fail_on_step(
                        command: Sequence[str],
                        _timeout: float | None,
                        *,
                        target: str = step_name,
                        recorded: list[str] = calls,
                    ) -> tuple[int, str, str]:
                        recorded.append(command[1])
                        return (19 if command[1] == target else 0), "", ""

                    res = validate.run_validation(
                        plan,
                        runner=fail_on_step,
                        env_initializer=lambda _r: None,
                        emit_text=False,
                    )
                    self.assertEqual(res["status"], "failed")
                    self.assertEqual(res["failedStep"], step_name)
                    self.assertEqual(res["exitCode"], 19)
                    self.assertEqual(len(calls), idx + 1)

    def test_hanging_test_step_times_out_and_stops(self) -> None:
        with _temp_dir() as repo:
            pid_file = repo / "grandchild.pid"
            hang_script = (
                "import os, pathlib, subprocess, sys\n"
                "flags = getattr(subprocess, 'CREATE_NO_WINDOW', 0) if os.name == 'nt' else 0\n"
                "child = subprocess.Popen([sys.executable, '-B', '-c', 'import time; time.sleep(30)'], creationflags=flags)\n"
                "pathlib.Path(sys.argv[1]).write_text(str(child.pid), encoding='utf-8')\n"
                "child.wait()\n"
            )
            plan = validate.plan_validation(repo_root=repo, no_build=True, test_timeout_minutes=0.05)
            plan["steps"][0]["command"] = [sys.executable, "-B", "-c", hang_script, str(pid_file)]
            stdout_buf = io.StringIO()
            grandchild_pid: int | None = None
            try:
                t0 = time.monotonic()
                with contextlib.redirect_stdout(stdout_buf):
                    res = validate.run_validation(plan, env_initializer=lambda _r: None, emit_text=True)
                elapsed = time.monotonic() - t0
                self.assertEqual(res["status"], "failed")
                self.assertEqual(res["exitCode"], 124)
                self.assertIn("did not end within", stdout_buf.getvalue())
                self.assertLess(elapsed, 50.0)
                self.assertTrue(pid_file.is_file(), "Hanging fixture did not record grandchild PID.")
                grandchild_pid = int(pid_file.read_text(encoding="utf-8").strip())
                deadline = time.monotonic() + 5.0
                while time.monotonic() < deadline and _is_pid_alive(grandchild_pid):
                    time.sleep(0.05)
                self.assertFalse(_is_pid_alive(grandchild_pid), f"Grandchild process {grandchild_pid} survived timeout.")
            finally:
                if grandchild_pid is not None and _is_pid_alive(grandchild_pid):
                    _force_kill_pid(grandchild_pid)


if __name__ == "__main__":
    unittest.main()
