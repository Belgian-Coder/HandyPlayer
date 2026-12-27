#!/usr/bin/env python3
"""Validate the newest commit of a branch from its own temporary .wt/ copy."""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from collections.abc import Callable, Sequence
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
ERROR_LINE_RE = re.compile(r"error (CS|AVLN|MSB)|^failed ")
WINDOWS_BASE_PATH_RE = re.compile(r"^[A-Za-z]:\\[A-Za-z0-9_.\- ]+(?:\\[A-Za-z0-9_.\- ]+)*$")
LOG_HOST_RE = re.compile(r"log on (PC-MARC|WINDOWS11-VM): ([A-Za-z]:\\[A-Za-z0-9_.\- ]+(?:\\[A-Za-z0-9_.\- ]+)*)\\validate-[0-9]+\.log")

CommandRunner = Callable[[Sequence[str], Path], tuple[int, str, str]]


class CheckBranchError(Exception):
    """Raised when branch checking fails arguments or preconditions."""


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def default_runner(command: Sequence[str], cwd: Path) -> tuple[int, str, str]:
    try:
        result = subprocess.run(
            list(command),
            cwd=str(cwd),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
            creationflags=_creation_flags(),
        )
    except OSError as exc:
        raise CheckBranchError(f"Could not execute '{command[0]}': {exc}") from None
    return result.returncode, result.stdout, result.stderr


def extract_error_summary(text: str, *, context_lines: int = 12, max_chars: int = 300, max_lines: int = 90) -> list[str]:
    lines = text.splitlines()
    selected: list[str] = []
    remaining = 0
    for line in lines:
        if ERROR_LINE_RE.search(line):
            selected.append(line[:max_chars])
            remaining = context_lines
        elif remaining > 0:
            selected.append(line[:max_chars])
            remaining -= 1
        if len(selected) >= max_lines:
            break
    return selected[:max_lines]


def is_safe_windows_base_path(base_path: str) -> bool:
    if not WINDOWS_BASE_PATH_RE.fullmatch(base_path):
        return False
    parts = base_path[3:].split("\\")
    return all(part not in ("", ".", "..") for part in parts)


def parse_validation_log_location(build_output: str) -> tuple[str | None, str | None]:
    for line in build_output.splitlines():
        match = LOG_HOST_RE.search(line)
        if match and is_safe_windows_base_path(match.group(2)):
            return match.group(1), match.group(2)
    return None, None


def _read_remote_or_local_log(host: str, base_path: str, runner: CommandRunner, cwd: Path) -> str:
    if not is_safe_windows_base_path(base_path):
        raise CheckBranchError(f"Unsafe validation log base path rejected: {base_path!r}")
    if host == "WINDOWS11-VM":
        local_log = Path(base_path) / "output" / "validation.log"
        if local_log.is_file():
            return local_log.read_text(encoding="utf-8", errors="replace")
        return ""
    home = Path.home()
    timeout_wrapper = home / ".local" / "bin" / "invoke_with_timeout.py"
    ssh_config = home / ".ssh" / "build-release" / "config"
    if not timeout_wrapper.is_file() or not ssh_config.is_file():
        return ""
    remote_cmd = f"powershell -NoProfile -Command Get-Content -LiteralPath '{base_path}\\output\\validation.log'"
    ssh_args = f'-F "{ssh_config}" pc-marc "{remote_cmd}"'
    _, stdout, _ = runner(
        [sys.executable, "-B", str(timeout_wrapper), "--seconds", "60", "--file-path", "ssh.exe", "--arguments", ssh_args],
        cwd,
    )
    return stdout


def resolve_common_root(repo_root: Path, runner: CommandRunner) -> Path:
    code, stdout, _ = runner(["git", "rev-parse", "--path-format=absolute", "--git-common-dir"], repo_root)
    if code != 0 or not stdout.strip():
        raise CheckBranchError("Could not resolve Git common directory.")
    return Path(stdout.strip()).parent


def plan_check_branch(
    *,
    branch: str,
    old_commit: str | None = None,
    target_or_paths: Sequence[str] = (),
    explicit_target: str | None = None,
    repo_root: Path = REPO_ROOT,
    runner: CommandRunner = default_runner,
) -> dict[str, Any]:
    common_root = resolve_common_root(repo_root, runner)
    code, sha_out, _ = runner(["git", "rev-parse", "--short", f"{branch}^{{commit}}"], common_root)
    if code != 0 or not sha_out.strip():
        raise CheckBranchError(f"Could not resolve commit for branch '{branch}'.")
    sha = sha_out.strip()
    suffix = "-old" if old_commit else ""
    name = f"check-{sha}{suffix}"
    copy_path = common_root / ".wt" / name
    log_path = common_root / ".wt" / f"{name}.log"
    temp_branch = f"check/{name}"

    if old_commit:
        source_paths = list(target_or_paths)
        if not source_paths:
            raise CheckBranchError("Name the source paths that must be old.")
        target = explicit_target or os.environ.get("CHECK_TARGET", "win-x64")
    else:
        source_paths = []
        target = explicit_target or (target_or_paths[0] if target_or_paths else "")

    build_cmd = [sys.executable, "-B", "eng/build.py", "validate"]
    if target:
        build_cmd.extend(["--target", target])

    return {
        "repoRoot": str(common_root),
        "branch": branch,
        "sha": sha,
        "oldCommit": old_commit,
        "sourcePaths": source_paths,
        "target": target or None,
        "worktreeName": name,
        "worktreePath": str(copy_path),
        "logPath": str(log_path),
        "tempBranch": temp_branch,
        "buildCommand": build_cmd,
    }


def run_check_branch(
    plan: dict[str, Any],
    *,
    dry_run: bool = False,
    runner: CommandRunner = default_runner,
    log_reader: Callable[[str, str, CommandRunner, Path], str] = _read_remote_or_local_log,
) -> dict[str, Any]:
    if dry_run:
        return {"dryRun": True, **plan}

    root = Path(plan["repoRoot"])
    copy_path = Path(plan["worktreePath"])
    log_path = Path(plan["logPath"])
    temp_branch = plan["tempBranch"]
    if copy_path.exists():
        raise CheckBranchError(
            f"{copy_path} exists: this commit is being checked, or a check was stopped. "
            f"Remove it with: git worktree remove --force {copy_path}; git branch -D {temp_branch}"
        )

    code, _, _ = runner(["git", "worktree", "add", "-q", "-b", temp_branch, str(copy_path), plan["sha"]], root)
    if code != 0:
        raise CheckBranchError(f"Could not create temporary worktree at {copy_path}.")

    exit_code = 2
    summary_lines: list[str] = []
    build_output = ""
    try:
        if plan["oldCommit"]:
            code, _, _ = runner(["git", "-C", str(copy_path), "checkout", "-q", plan["oldCommit"], "--", *plan["sourcePaths"]], root)
            if code != 0:
                raise CheckBranchError(f"Could not check out old source paths from {plan['oldCommit']}.")
            code, _, _ = runner(
                ["git", "-C", str(copy_path), "commit", "-qm", "Temporary: old source to prove new tests"],
                root,
            )
            if code != 0:
                raise CheckBranchError("Could not commit temporary old source paths.")

        exit_code, stdout, stderr = runner(plan["buildCommand"], copy_path)
        build_output = stdout + stderr
        log_path.parent.mkdir(parents=True, exist_ok=True)
        log_path.write_text(build_output, encoding="utf-8", newline="\n")
        host, base_path = parse_validation_log_location(build_output)
        if host and base_path:
            raw_log = log_reader(host, base_path, runner, root)
            summary_lines = extract_error_summary(raw_log)
    finally:
        log_path.unlink(missing_ok=True)
        runner(["git", "worktree", "remove", "--force", str(copy_path)], root)
        runner(["git", "branch", "-qD", temp_branch], root)

    return {
        "branch": plan["branch"],
        "sha": plan["sha"],
        "oldCommit": plan["oldCommit"],
        "sourcePaths": plan["sourcePaths"],
        "exitCode": exit_code,
        "summary": summary_lines,
        "output": build_output,
    }


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Validate a branch commit in an isolated temporary worktree.")
    parser.add_argument("--old", dest="old_commit", help="Optional older commit for proving new tests fail.")
    parser.add_argument("--target", help="Optional build target override (e.g. win-x64, osx-arm64).")
    parser.add_argument("--dry-run", action="store_true", help="Plan only without creating a worktree or running build.py.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    parser.add_argument("branch", help="Branch or ref to validate.")
    parser.add_argument("rest", nargs="*", help="Target (without --old) or source paths (with --old).")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        plan = plan_check_branch(
            branch=args.branch,
            old_commit=args.old_commit,
            target_or_paths=args.rest,
            explicit_target=args.target,
            repo_root=REPO_ROOT,
        )
        result = run_check_branch(plan, dry_run=args.dry_run)
    except CheckBranchError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2

    if args.json or args.dry_run:
        print(json.dumps(result, indent=2, ensure_ascii=False))
        return 0 if args.dry_run else int(result["exitCode"])

    if result["output"]:
        sys.stdout.write(result["output"])
    if result["summary"]:
        for line in result["summary"]:
            print(line)
    old_note = f" with {' '.join(result['sourcePaths'])} of {result['oldCommit']}" if result["oldCommit"] else ""
    print(f"{result['branch']} {result['sha']}{old_note} exit {result['exitCode']}")
    return int(result["exitCode"])


if __name__ == "__main__":
    raise SystemExit(main())
