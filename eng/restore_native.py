#!/usr/bin/env python3
"""Restore the locked Windows libmpv build into this checkout without replacing unknown files."""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import sys
from collections.abc import Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent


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
_native_dep = _load_module("handy_eng_native_dependency", REPO_ROOT / "eng" / "native_dependency.py")


def load_win_x64_spec(project_root: Path) -> dict[str, Any]:
    lock_path = project_root / "eng" / "native-dependencies.json"
    lock = json.loads(lock_path.read_text(encoding="utf-8"))
    if lock.get("schemaVersion") != 1:
        raise _native_dep.NativeDependencyError("Unsupported native dependency lock schema.")
    spec = lock.get("win-x64")
    if not isinstance(spec, dict):
        raise _native_dep.NativeDependencyError("Missing win-x64 native dependency specification.")
    return spec


def plan_restore_native(project_root: Path) -> dict[str, Any]:
    return load_win_x64_spec(project_root)


def run_restore_native(
    project_root: Path,
    *,
    archive_path: str | None = None,
    evidence_path: str | None = None,
    dry_run: bool = False,
    check_windows: bool = True,
    env_initializer: Any = None,
    restorer: Any = None,
) -> dict[str, Any]:
    spec = load_win_x64_spec(project_root)
    if dry_run:
        return spec
    if check_windows and os.name != "nt":
        raise _native_dep.NativeDependencyError("This native dependency restore requires native Windows.")
    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(project_root)
    candidates: list[str] = []
    if archive_path:
        resolved_archive = Path(os.path.abspath(archive_path))
        if not resolved_archive.is_file():
            raise _native_dep.NativeDependencyError(f"Archive path does not exist: {archive_path}")
        candidates.append(str(resolved_archive))
    restore_fn = _native_dep.restore_native_dependency if restorer is None else restorer
    return restore_fn(
        project_root,
        spec,
        archive_candidates=candidates,
        evidence_path=evidence_path,
        check_windows=check_windows,
    )


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Restore locked Windows libmpv native dependency.")
    parser.add_argument("--plan", action="store_true", help="Print the win-x64 lock entry without modifying state.")
    parser.add_argument("--dry-run", action="store_true", help="Alias for --plan; writes nothing.")
    parser.add_argument("--archive-path", help="Optional existing archive matching the locked size and SHA-256.")
    parser.add_argument("--evidence-path", help="Optional receipt output path inside the checkout.")
    parser.add_argument("--project-root", default=str(REPO_ROOT), help="Project root directory.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output (default).")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    project_root = Path(os.path.abspath(args.project_root))
    try:
        if args.plan or args.dry_run:
            result = plan_restore_native(project_root)
        else:
            result = run_restore_native(
                project_root,
                archive_path=args.archive_path,
                evidence_path=args.evidence_path,
            )
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 4 if os.name != "nt" and not (args.plan or args.dry_run) else 1
    print(json.dumps(result, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
