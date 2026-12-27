#!/usr/bin/env python3
"""Restore the pinned WiX command-line tool into this checkout (never globally)."""

from __future__ import annotations

import argparse
import functools
import importlib.util
import json
import os
import re
import subprocess
import sys
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
PINNED_WIX_VERSION = "6.0.2"
PINNED_WIX_RE = re.compile(r"^6\.0\.2(?:\+[0-9A-Za-z.-]+)?$")
TOOL_LIST_ROW_RE = re.compile(r"^\s*(\S+)\s+(\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?)\s+(\S+)")

CommandRunner = Callable[[Sequence[str]], tuple[int, str, str]]


class RestoreToolsError(Exception):
    """Raised when restoring or inspecting checkout-local WiX fails."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise RestoreToolsError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_harness_env = _load_module("handy_harness_env", REPO_ROOT / "harness_env.py")
_windows_tools = _load_module("handy_eng_windows_tools", REPO_ROOT / "eng" / "windows_tools.py")


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def default_runner(arguments: Sequence[str], cwd: Path | None = None) -> tuple[int, str, str]:
    effective_cwd = REPO_ROOT if cwd is None else cwd
    try:
        result = subprocess.run(
            list(arguments),
            cwd=str(effective_cwd),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
            creationflags=_creation_flags(),
        )
    except OSError as exc:
        raise RestoreToolsError(f"Could not execute '{arguments[0]}': {exc}") from None
    return result.returncode, result.stdout, result.stderr


def plan_restore_tools(project_root: str | Path) -> dict[str, Any]:
    root = Path(os.path.abspath(str(project_root)))
    tool_dir = root / ".harness" / "tools" / f"wix-{PINNED_WIX_VERSION}"
    return {
        "tool": "wix",
        "version": PINNED_WIX_VERSION,
        "toolPath": str(tool_dir),
        "command": f'dotnet tool install wix --version {PINNED_WIX_VERSION} --tool-path "{tool_dir}"',
    }


def parse_installed_wix_version(lines: Sequence[str], directory: Path) -> str:
    entries: list[tuple[str, str]] = []
    for line in lines:
        match = TOOL_LIST_ROW_RE.match(line)
        if match:
            entries.append((match.group(1), match.group(2)))
    if len(entries) != 1 or entries[0][0].lower() != "wix":
        raise RestoreToolsError(f"Existing WiX tool target is unknown; preserving it: {directory}")
    return entries[0][1]


def _get_installed_wix_version(directory: Path, runner: CommandRunner) -> str:
    code, stdout, stderr = runner(["dotnet", "tool", "list", "--tool-path", str(directory)])
    if code != 0:
        raise RestoreToolsError(f"Cannot identify the existing WiX tool target; preserving it: {directory}")
    return parse_installed_wix_version((stdout + "\n" + stderr).splitlines(), directory)


def apply_restore_tools(
    project_root: str | Path,
    *,
    dry_run: bool = False,
    check_windows: bool = True,
    runner: CommandRunner = default_runner,
    env_initializer: Any = None,
) -> dict[str, Any]:
    plan = plan_restore_tools(project_root)
    if dry_run:
        return plan

    if check_windows and os.name != "nt":
        raise RestoreToolsError("The WiX tool restore requires native Windows.")
    root = Path(os.path.abspath(str(project_root)))
    if not root.is_dir():
        raise RestoreToolsError(f"Project root does not exist: {root}")
    tool_dir = Path(plan["toolPath"])
    _windows_tools.assert_no_reparse_ancestors(tool_dir)
    effective_runner: CommandRunner = functools.partial(default_runner, cwd=root) if runner is default_runner else runner
    wix_path = _windows_tools.get_wix_path(root, runner=effective_runner)

    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(root)

    if wix_path is not None:
        installed = _get_installed_wix_version(tool_dir, effective_runner)
        if not PINNED_WIX_RE.match(installed):
            raise RestoreToolsError(
                f"Existing WiX version '{installed}' does not match pinned version {PINNED_WIX_VERSION}; preserving it."
            )
        return {"status": "reused", "tool": "wix", "version": installed, "path": str(wix_path)}

    code, _, _ = effective_runner(
        ["dotnet", "tool", "install", "wix", "--version", PINNED_WIX_VERSION, "--tool-path", str(tool_dir)]
    )
    if code != 0:
        raise RestoreToolsError(
            f"WiX {PINNED_WIX_VERSION} restore failed with exit code {code}; retaining any partial files at {tool_dir}."
        )
    wix_path = _windows_tools.get_wix_path(root, runner=effective_runner)
    if wix_path is None:
        raise RestoreToolsError(
            f"WiX restore returned success without creating wix.exe; retaining restore evidence at {tool_dir}."
        )
    installed = _get_installed_wix_version(tool_dir, effective_runner)
    if not PINNED_WIX_RE.match(installed):
        raise RestoreToolsError(
            f"WiX restore produced version '{installed}' instead of pinned version {PINNED_WIX_VERSION}; "
            f"retaining files at {tool_dir}."
        )
    return {"status": "installed", "tool": "wix", "version": installed, "path": str(wix_path)}


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Restore pinned WiX 6.0.2 locally into .harness/tools.")
    parser.add_argument("--plan", action="store_true", help="Print restore plan without running dotnet or writing.")
    parser.add_argument("--dry-run", action="store_true", help="Alias for --plan; writes nothing.")
    parser.add_argument("--project-root", default=str(REPO_ROOT), help="Project root directory.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output (default).")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        if args.plan or args.dry_run:
            result = plan_restore_tools(args.project_root)
        else:
            result = apply_restore_tools(args.project_root)
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 4 if os.name != "nt" and not (args.plan or args.dry_run) else 1
    print(json.dumps(result, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
