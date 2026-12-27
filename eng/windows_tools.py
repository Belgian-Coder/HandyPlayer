#!/usr/bin/env python3
"""Checkout-local Windows packaging tool paths and process environment helpers."""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import subprocess
import sys
from collections.abc import Callable, Mapping, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
PINNED_WIX_VERSION = "6.0.2"
PINNED_WIX_RE = re.compile(r"^6\.0\.2(?:\+[0-9A-Za-z.-]+)?$")
WIX_VERSION_LINE_RE = re.compile(r"^(?:WiX\s+Toolset\s+)?v?(\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?)$")

CommandRunner = Callable[[Sequence[str]], tuple[int, str, str]]


class WindowsToolsError(Exception):
    """Raised when a checkout-local Windows tool check fails."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise WindowsToolsError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_project_root = _load_module("handy_eng_project_root", REPO_ROOT / "eng" / "project_root.py")


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def default_runner(arguments: Sequence[str]) -> tuple[int, str, str]:
    try:
        result = subprocess.run(
            list(arguments),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
            creationflags=_creation_flags(),
        )
    except OSError as exc:
        raise WindowsToolsError(f"Could not execute tool '{arguments[0]}': {exc}") from None
    return result.returncode, result.stdout, result.stderr


def get_wix_tool_directory(project_root: str | Path) -> Path:
    if not str(project_root):
        raise WindowsToolsError("Project root is required.")
    return Path(os.path.abspath(str(Path(project_root) / ".harness" / "tools" / f"wix-{PINNED_WIX_VERSION}")))


def assert_no_reparse_ancestors(path: str | Path) -> None:
    cursor = Path(os.path.abspath(str(path)))
    while True:
        try:
            info = cursor.lstat()
        except FileNotFoundError:
            info = None
        except OSError as exc:
            raise WindowsToolsError(f"Cannot inspect Windows tool path '{cursor}': {exc}") from None
        if info is not None and _project_root.is_reparse_or_link(info):
            raise WindowsToolsError(f"Windows tool path must not use a link or junction: {cursor}")
        if cursor == cursor.parent:
            break
        cursor = cursor.parent


def parse_wix_version_output(lines: Sequence[str]) -> str:
    versions: list[str] = []
    for line in lines:
        match = WIX_VERSION_LINE_RE.match(line.strip())
        if match:
            versions.append(match.group(1))
    if len(versions) != 1:
        raise WindowsToolsError("WiX --version returned an unknown version response.")
    return versions[0]


def get_wix_version(wix_path: str | Path, runner: CommandRunner = default_runner) -> str:
    code, stdout, stderr = runner([str(wix_path), "--version"])
    if code != 0:
        raise WindowsToolsError(f"WiX version check failed with exit code {code}.")
    combined = (stdout + "\n" + stderr).splitlines()
    return parse_wix_version_output(combined)


def get_wix_path(project_root: str | Path, runner: CommandRunner = default_runner) -> Path | None:
    directory = get_wix_tool_directory(project_root)
    assert_no_reparse_ancestors(directory)
    if not directory.exists():
        return None
    if not directory.is_dir():
        raise WindowsToolsError(f"WiX tool target is not a directory; preserving it: {directory}")
    wix_exe = directory / "wix.exe"
    try:
        exe_info = wix_exe.lstat()
    except FileNotFoundError:
        raise WindowsToolsError(f"Existing WiX tool target is unknown; preserving it: {directory}") from None
    if _project_root.is_reparse_or_link(exe_info):
        raise WindowsToolsError(f"Windows tool executable must not be a link or junction: {wix_exe}")
    if not wix_exe.is_file():
        raise WindowsToolsError(f"Existing WiX tool target is unknown; preserving it: {directory}")
    version = get_wix_version(wix_exe, runner=runner)
    if not PINNED_WIX_RE.match(version):
        raise WindowsToolsError(
            f"Existing WiX version '{version}' does not match pinned version {PINNED_WIX_VERSION}; preserving it."
        )
    return wix_exe


def plan_windows_tool_env(
    project_root: str | Path,
    environ: Mapping[str, str] | None = None,
    runner: CommandRunner = default_runner,
) -> dict[str, Any]:
    source_env = os.environ if environ is None else environ
    wix_path = get_wix_path(project_root, runner=runner)
    if wix_path is None:
        raise WindowsToolsError(f"The checkout-local WiX {PINNED_WIX_VERSION} tool is not restored.")
    directory = str(wix_path.parent)
    extension_cache = os.path.abspath(str(Path(project_root) / ".harness" / "wix"))
    assert_no_reparse_ancestors(extension_cache)

    current_path = source_env.get("PATH", "")
    first_entry = current_path.split(os.pathsep, 1)[0] if current_path else ""
    first_is_local = False
    if first_entry and _project_root.is_fully_qualified_path(first_entry):
        first_norm = os.path.abspath(first_entry).rstrip("\\/")
        local_norm = directory.rstrip("\\/")
        first_is_local = (
            first_norm.casefold() == local_norm.casefold() if os.name == "nt" else first_norm == local_norm
        )
    new_path = current_path if first_is_local else (f"{directory}{os.pathsep}{current_path}" if current_path else directory)
    return {
        "wixPath": str(wix_path),
        "wixDirectory": directory,
        "env": {
            "PATH": new_path,
            "WIX_EXTENSIONS": extension_cache,
        },
    }


def initialize_windows_tool_env(
    project_root: str | Path,
    *,
    mutate_environ: bool = True,
    dry_run: bool = False,
    runner: CommandRunner = default_runner,
) -> Path:
    plan = plan_windows_tool_env(project_root, runner=runner)
    if mutate_environ and not dry_run:
        os.environ.update(plan["env"])
    return Path(plan["wixPath"])


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Inspect checkout-local Windows packaging tools.")
    parser.add_argument("--project-root", default=str(REPO_ROOT), help="Project checkout root.")
    parser.add_argument("--check-wix", action="store_true", help="Verify checkout-local WiX 6.0.2 availability.")
    parser.add_argument("--dry-run", action="store_true", help="No-op flag (this helper is read-only).")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        wix_dir = get_wix_tool_directory(args.project_root)
        assert_no_reparse_ancestors(wix_dir)
        wix_path = get_wix_path(args.project_root) if args.check_wix else None
        payload: dict[str, Any] = {
            "pinnedWixVersion": PINNED_WIX_VERSION,
            "wixDirectory": str(wix_dir),
            "wixPath": str(wix_path) if wix_path else None,
        }
        if args.check_wix and wix_path is not None:
            payload["env"] = plan_windows_tool_env(args.project_root)["env"]
    except WindowsToolsError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    if args.json:
        print(json.dumps(payload, indent=2, ensure_ascii=False))
    else:
        print(payload["wixPath"] or payload["wixDirectory"])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
