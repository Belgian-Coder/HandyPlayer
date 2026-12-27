#!/usr/bin/env python3
"""Canonical validation entry point: restore, build (warnaserror), and run hermetic tests."""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import signal
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent
SOLUTION = "HandyPlaylistPlayer.sln"
UNIT_PROJECT = "tests/HandyPlaylistPlayer.Tests/HandyPlaylistPlayer.Tests.csproj"
UI_PROJECT = "tests/HandyPlaylistPlayer.UiTests/HandyPlaylistPlayer.UiTests.csproj"

StepRunner = Callable[[Sequence[str], float | None], tuple[int, str, str]]


class ValidationError(Exception):
    """Raised when validation arguments or execution fail."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise ValidationError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_harness_env = _load_module("handy_harness_env", REPO_ROOT / "harness_env.py")


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def kill_process_tree(proc: subprocess.Popen[str]) -> None:
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/T", "/F", "/PID", str(proc.pid)],
            capture_output=True,
            check=False,
            creationflags=_creation_flags(),
        )
        try:
            proc.kill()
        except OSError:
            pass
        return

    try:
        pgid = os.getpgid(proc.pid)
    except OSError:
        return
    try:
        os.killpg(pgid, signal.SIGTERM)
    except OSError:
        return
    deadline = time.monotonic() + 2.0
    while time.monotonic() < deadline:
        try:
            os.killpg(pgid, 0)
        except OSError:
            return
        time.sleep(0.05)
    try:
        os.killpg(pgid, signal.SIGKILL)
    except OSError:
        pass


def default_step_runner(
    command: Sequence[str],
    timeout_seconds: float | None = None,
    *,
    cwd: Path | None = None,
) -> tuple[int, str, str]:
    effective_cwd = REPO_ROOT if cwd is None else cwd
    kwargs: dict[str, Any] = {
        "stdout": subprocess.PIPE,
        "stderr": subprocess.PIPE,
        "text": True,
        "encoding": "utf-8",
        "errors": "replace",
        "cwd": str(effective_cwd),
    }
    if os.name == "nt":
        kwargs["creationflags"] = _creation_flags()
    else:
        kwargs["start_new_session"] = True
    try:
        proc = subprocess.Popen(list(command), **kwargs)
    except OSError as exc:
        raise ValidationError(f"Could not execute '{command[0]}': {exc}") from None
    try:
        stdout, stderr = proc.communicate(timeout=timeout_seconds)
    except subprocess.TimeoutExpired:
        kill_process_tree(proc)
        try:
            stdout, stderr = proc.communicate(timeout=5)
        except subprocess.TimeoutExpired:
            stdout, stderr = "", ""
        return 124, stdout, stderr
    return proc.returncode, stdout, stderr


def extract_failed_tests(results_dir: Path, since_epoch: float) -> list[str]:
    if not results_dir.is_dir():
        return []
    failed: set[str] = set()
    for trx in results_dir.rglob("*.trx"):
        try:
            if trx.stat().st_mtime < since_epoch:
                continue
            tree = ET.parse(trx)
        except (OSError, ET.ParseError):
            continue
        root = tree.getroot()
        for elem in root.iter():
            tag = elem.tag.split("}", 1)[-1]
            if tag == "UnitTestResult" and elem.attrib.get("outcome") == "Failed":
                name = elem.attrib.get("testName")
                if name:
                    failed.add(name)
    return sorted(failed)


def write_failed_tests_if_configured(results_dir: Path, since_epoch: float) -> list[str]:
    failed = extract_failed_tests(results_dir, since_epoch)
    target = os.environ.get("BUILD_RELEASE_FAILED_TESTS")
    if target and failed:
        try:
            Path(target).write_text("\n".join(failed) + "\n", encoding="utf-8", newline="\n")
        except OSError as exc:
            print(f"WARNING: Could not list the failed tests: {exc}", file=sys.stderr)
    return failed


def plan_validation(
    *,
    repo_root: Path = REPO_ROOT,
    configuration: str = "Release",
    coverage: bool = False,
    no_build: bool = False,
    include_live_device: bool = False,
    suite: str = "All",
    class_filter: str | None = None,
    no_restore: bool = False,
    max_parallelism: int = 2,
    test_timeout_minutes: float = 15.0,
) -> dict[str, Any]:
    if suite not in ("All", "Unit", "UI"):
        raise ValidationError(f"Unsupported suite: {suite}")
    if not (1 <= max_parallelism <= 64):
        raise ValidationError("max_parallelism must be between 1 and 64.")
    if not (0.01 <= test_timeout_minutes <= 600):
        raise ValidationError("test_timeout_minutes must be between 0.01 and 600.")

    target = UNIT_PROJECT if suite == "Unit" else UI_PROJECT if suite == "UI" else SOLUTION
    results_dir = str(repo_root / "TestResults")
    steps: list[dict[str, Any]] = []
    if not no_build:
        if not no_restore:
            steps.append(
                {
                    "name": "restore",
                    "command": ["dotnet", "restore", target, "--nologo", "--disable-parallel", f"-maxcpucount:{max_parallelism}"],
                    "timeoutSeconds": None,
                }
            )
        steps.append(
            {
                "name": "build",
                "command": [
                    "dotnet",
                    "build",
                    target,
                    "-c",
                    configuration,
                    "--no-restore",
                    "--nologo",
                    "-warnaserror",
                    f"-maxcpucount:{max_parallelism}",
                ],
                "timeoutSeconds": None,
            }
        )

    test_cmd = [
        "dotnet",
        "test",
        "--solution" if suite == "All" else "--project",
        target,
        "-c",
        configuration,
        "--no-build",
        "--results-directory",
        results_dir,
        "--max-parallel-test-modules",
        str(max_parallelism),
        "--minimum-expected-tests",
        "1",
        "--report-xunit-trx",
    ]
    if not include_live_device:
        test_cmd.extend(["--filter-not-trait", "Category=LiveDevice"])
    if coverage:
        test_cmd.extend(["--coverlet", "--coverlet-output-format", "cobertura"])
    if class_filter:
        test_cmd.extend(["--filter-class", class_filter])
    steps.append({"name": "test", "command": test_cmd, "timeoutSeconds": test_timeout_minutes * 60.0})

    return {
        "checkoutRoot": str(repo_root),
        "suite": suite,
        "configuration": configuration,
        "target": target,
        "resultsDirectory": results_dir,
        "maxParallelism": max_parallelism,
        "testTimeoutMinutes": test_timeout_minutes,
        "steps": steps,
    }


def run_validation(
    plan: dict[str, Any],
    *,
    dry_run: bool = False,
    runner: StepRunner = default_step_runner,
    env_initializer: Any = None,
    emit_text: bool = True,
) -> dict[str, Any]:
    if dry_run:
        return {"status": "plan", "plan": plan, "completedSteps": []}

    checkout_root = Path(plan.get("checkoutRoot") or Path(plan["resultsDirectory"]).parent)
    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(checkout_root)
    results_dir = Path(plan["resultsDirectory"])
    completed: list[dict[str, Any]] = []

    for step in plan["steps"]:
        name = step["name"]
        command = step["command"]
        timeout_seconds = step["timeoutSeconds"]
        if emit_text:
            print(f"==> {name}")
        started_epoch = time.time()
        started_mono = time.monotonic()
        if runner is default_step_runner:
            code, stdout, stderr = default_step_runner(command, timeout_seconds, cwd=checkout_root)
        else:
            code, stdout, stderr = runner(command, timeout_seconds)
        elapsed = time.monotonic() - started_mono
        if emit_text and stdout:
            sys.stdout.write(stdout)
        if emit_text and stderr:
            sys.stderr.write(stderr)
        if code != 0:
            failed_tests: list[str] = []
            if name == "test":
                if code == 124 and emit_text:
                    print(f"The tests did not end within {plan['testTimeoutMinutes']} minutes and were stopped.")
                failed_tests = write_failed_tests_if_configured(results_dir, started_epoch)
            return {
                "status": "failed",
                "failedStep": name,
                "exitCode": code,
                "elapsedSeconds": round(elapsed, 3),
                "failedTests": failed_tests,
                "completedSteps": completed,
                "plan": plan,
            }
        completed.append({"name": name, "exitCode": 0, "elapsedSeconds": round(elapsed, 3)})
        if emit_text:
            print(f"    {name} ok in {elapsed:.1f}s")

    return {
        "status": "passed",
        "exitCode": 0,
        "completedSteps": completed,
        "resultsDirectory": plan["resultsDirectory"],
        "plan": plan,
    }


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Validate HandyPlayer: restore, build, and run tests.")
    parser.add_argument("--configuration", default="Release", help="MSBuild configuration (default: Release).")
    parser.add_argument("--coverage", action="store_true", help="Collect Cobertura coverage via coverlet.MTP.")
    parser.add_argument("--no-build", action="store_true", help="Reuse existing build output.")
    parser.add_argument("--include-live-device", action="store_true", help="Include Category=LiveDevice tests.")
    parser.add_argument("--suite", choices=("All", "Unit", "UI"), default="All", help="Test suite to run.")
    parser.add_argument("--class", dest="class_filter", help="xUnit MTP class filter.")
    parser.add_argument("--no-restore", action="store_true", help="Skip dotnet restore.")
    parser.add_argument("--max-parallelism", type=int, default=2, help="MSBuild workers / test modules (1..64).")
    parser.add_argument(
        "--test-timeout-minutes",
        type=float,
        default=15.0,
        help="Timeout in minutes for the test step (0.01..600).",
    )
    parser.add_argument("--plan", action="store_true", help="Print command plan without running dotnet or writing.")
    parser.add_argument("--dry-run", action="store_true", help="Alias for --plan; writes nothing.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    dry_run = bool(args.plan or args.dry_run)
    try:
        plan = plan_validation(
            repo_root=REPO_ROOT,
            configuration=args.configuration,
            coverage=args.coverage,
            no_build=args.no_build,
            include_live_device=args.include_live_device,
            suite=args.suite,
            class_filter=args.class_filter,
            no_restore=args.no_restore,
            max_parallelism=args.max_parallelism,
            test_timeout_minutes=args.test_timeout_minutes,
        )
        result = run_validation(plan, dry_run=dry_run, emit_text=not args.json)
    except _harness_env.HarnessEnvError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    except ValidationError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2

    if args.json:
        print(json.dumps(result, indent=2, ensure_ascii=False))
        return 0 if dry_run or result["status"] == "passed" else int(result.get("exitCode", 1))

    if dry_run:
        for step in plan["steps"]:
            print(f"==> {step['name']}")
            print(" ".join(f'"{part}"' for part in step["command"]))
        print("Plan only; validation was not run.")
        return 0

    if result["status"] != "passed":
        print(f"FAILED: {result['failedStep']} (exit {result['exitCode']})", file=sys.stderr)
        return int(result["exitCode"])
    print(f"Validation passed ({plan['suite']}). Test results: {plan['resultsDirectory']}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
