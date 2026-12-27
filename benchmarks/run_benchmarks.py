#!/usr/bin/env python3
"""Run the HandyPlaylistPlayer BenchmarkDotNet suite on one .NET runtime."""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import subprocess
import sys
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
BENCH_PROJECT_REL = Path("benchmarks") / "HandyPlaylistPlayer.Benchmarks" / "HandyPlaylistPlayer.Benchmarks.csproj"

CommandRunner = Callable[[Sequence[str], Path], int]


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_harness_env = _load_module("handy_harness_env", REPO_ROOT / "harness_env.py")


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def default_runner(command: Sequence[str], cwd: Path) -> int:
    result = subprocess.run(
        list(command),
        cwd=str(cwd),
        check=False,
        creationflags=_creation_flags(),
    )
    return result.returncode


def plan_benchmarks(
    *,
    out_dir: str,
    framework: str = "net11.0",
    filter_expr: str = "*",
    runtime_async: str = "on",
    root: str | Path = REPO_ROOT,
) -> dict[str, Any]:
    if framework not in ("net10.0", "net11.0"):
        raise ValueError(f"Unsupported framework: {framework}")
    if runtime_async not in ("on", "off"):
        raise ValueError(f"Unsupported runtime-async value: {runtime_async}")
    resolved_root = Path(os.path.abspath(str(root)))
    project = resolved_root / BENCH_PROJECT_REL
    command = [
        "dotnet",
        "run",
        "-c",
        "Release",
        "-f",
        framework,
        "--project",
        str(project),
        "-p:HandyMultiTarget=true",
        f"-p:HandyRuntimeAsync={runtime_async}",
        "--",
        "--filter",
        filter_expr,
        "--artifacts",
        out_dir,
    ]
    return {
        "root": str(resolved_root),
        "outDir": out_dir,
        "framework": framework,
        "filter": filter_expr,
        "runtimeAsync": runtime_async,
        "command": command,
    }


def run_benchmarks(
    plan: dict[str, Any],
    *,
    dry_run: bool = False,
    runner: CommandRunner = default_runner,
    env_initializer: Any = None,
) -> int:
    if dry_run:
        return 0
    root = Path(plan["root"])
    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(root)
    Path(plan["outDir"]).mkdir(parents=True, exist_ok=True)
    return runner(plan["command"], root)


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run HandyPlaylistPlayer BenchmarkDotNet suite.")
    parser.add_argument("--out-dir", required=True, help="Output directory for BenchmarkDotNet artifacts.")
    parser.add_argument("--framework", choices=("net10.0", "net11.0"), default="net11.0")
    parser.add_argument("--filter", default="*", help="BenchmarkDotNet filter pattern.")
    parser.add_argument("--runtime-async", choices=("on", "off"), default="on")
    parser.add_argument("--root", default=str(REPO_ROOT), help="Repository root directory.")
    parser.add_argument("--dry-run", action="store_true", help="Print command without creating output or running dotnet.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output for plan/status.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        plan = plan_benchmarks(
            out_dir=args.out_dir,
            framework=args.framework,
            filter_expr=args.filter,
            runtime_async=args.runtime_async,
            root=args.root,
        )
        code = run_benchmarks(plan, dry_run=args.dry_run)
    except (OSError, ValueError, _harness_env.HarnessEnvError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2
    if args.json or args.dry_run:
        print(json.dumps({"dryRun": args.dry_run, "exitCode": code, **plan}, indent=2, ensure_ascii=False))
    return code


if __name__ == "__main__":
    raise SystemExit(main())
