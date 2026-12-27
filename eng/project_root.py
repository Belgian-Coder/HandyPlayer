#!/usr/bin/env python3
"""Select and validate a HandyPlayer package-cache root without changing state."""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import re
import stat
import subprocess
import sys
from collections.abc import Callable, Sequence
from ctypes import wintypes
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

FILE_ATTRIBUTE_REPARSE_POINT = 0x400
MAX_METADATA_BYTES = 1024 * 1024
RESERVED_NAME_RE = re.compile(r"^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)", re.IGNORECASE)
UNSAFE_WORKTREE_RE = re.compile(r'[\\:\x00-\x1f\x7f{}<>"|?*\[\]]')
TARGET_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$")
SSH_ORIGIN_RE = re.compile(r"^git@[^:/@?#\s]+:[^?#\s]+$")

GitRunner = Callable[[Path, Sequence[str]], tuple[int, bytes, bytes]]


class InvalidProjectRoot(Exception):
    """Raised when a cache-root hint or project ownership marker is invalid."""


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def require(condition: bool, message: str) -> None:
    if not condition:
        raise InvalidProjectRoot(message)


def is_reparse_or_link(info: os.stat_result) -> bool:
    reparse_point = bool(getattr(info, "st_file_attributes", 0) & FILE_ATTRIBUTE_REPARSE_POINT)
    return stat.S_ISLNK(info.st_mode) or reparse_point


def _path_equal(left: str | Path, right: str | Path) -> bool:
    left_text = os.path.normpath(str(left))
    right_text = os.path.normpath(str(right))
    if os.name == "nt":
        return left_text.casefold() == right_text.casefold()
    return left_text == right_text


def is_fully_qualified_path(value: str | Path) -> bool:
    text = str(value)
    if not text:
        return False
    if os.name == "nt":
        drive, _ = os.path.splitdrive(text)
        return bool(drive) and os.path.isabs(text)
    return os.path.isabs(text)


def open_exclusive_lock(lock_path: Path) -> Any:
    """Acquire an OS-managed exclusive non-blocking lock without O_EXCL or unlinking."""
    if os.name == "nt":
        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        create_file = kernel32.CreateFileW
        create_file.argtypes = [
            wintypes.LPCWSTR,
            wintypes.DWORD,
            wintypes.DWORD,
            ctypes.c_void_p,
            wintypes.DWORD,
            wintypes.DWORD,
            ctypes.c_void_p,
        ]
        create_file.restype = ctypes.c_void_p
        generic_read = 0x80000000
        generic_write = 0x40000000
        open_always = 4
        file_attribute_normal = 0x80
        invalid_handle = ctypes.c_void_p(-1).value
        handle = create_file(
            str(lock_path),
            generic_read | generic_write,
            0,
            None,
            open_always,
            file_attribute_normal,
            None,
        )
        if handle in (None, 0, invalid_handle):
            err = ctypes.get_last_error()
            if err in (32, 33):
                raise BlockingIOError(err, f"Lock is already held: {lock_path}")
            raise OSError(err, ctypes.FormatError(err), str(lock_path))
        return int(handle)

    import fcntl

    flags = os.O_CREAT | os.O_RDWR | getattr(os, "O_NOFOLLOW", 0)
    fd = os.open(lock_path, flags, 0o600)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        os.close(fd)
        raise
    return fd


def close_exclusive_lock(handle: Any) -> None:
    """Release an OS-managed exclusive lock handle without unlinking the lock file."""
    if handle is None:
        return
    if os.name == "nt":
        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        close_handle = kernel32.CloseHandle
        close_handle.argtypes = [ctypes.c_void_p]
        close_handle.restype = wintypes.BOOL
        close_handle(ctypes.c_void_p(int(handle)))
        return
    os.close(int(handle))


def assert_project_directory(value: str, label: str = "Build project root") -> Path:
    require(
        isinstance(value, str) and bool(value) and is_fully_qualified_path(value),
        f"{label} must be an absolute canonical directory",
    )
    require(
        not any(ord(char) < 0x20 or ord(char) == 0x7F for char in value),
        f"{label} contains a control character",
    )
    segments = [part for part in re.split(r"[\\/]", value) if part]
    require(
        all(part not in (".", "..") for part in segments),
        f"{label} must be an absolute canonical existing directory",
    )
    try:
        path = Path(value)
        resolved = path.resolve(strict=True)
    except (OSError, RuntimeError, ValueError):
        raise InvalidProjectRoot(f"{label} must be an existing canonical directory") from None

    expected_text = value.replace("/", os.sep) if os.name == "nt" else value
    resolved_text = str(resolved)
    require(resolved_text == expected_text and path.is_dir(), f"{label} must be an existing canonical directory")

    cursor = resolved
    while True:
        try:
            info = cursor.lstat()
        except OSError:
            raise InvalidProjectRoot(f"{label} has a missing or inaccessible ancestor") from None
        require(
            stat.S_ISDIR(info.st_mode) and not is_reparse_or_link(info),
            f"{label} must not use links, junctions, or non-directory ancestors",
        )
        if cursor == cursor.parent:
            break
        cursor = cursor.parent
    return resolved


def assert_project_state_directory(value: str | Path) -> None:
    text = str(value)
    require(bool(text) and is_fully_qualified_path(text), "Build state/cache directory must be absolute")
    cursor = Path(os.path.abspath(text))
    while True:
        try:
            info = cursor.lstat()
        except FileNotFoundError:
            info = None
        except OSError:
            raise InvalidProjectRoot(f"Build state/cache directory ancestor cannot be inspected: {cursor}") from None
        if info is not None:
            require(
                stat.S_ISDIR(info.st_mode) and not is_reparse_or_link(info),
                f"Build state/cache directory must not use a link/junction or non-directory ancestor: {cursor}",
            )
        if cursor == cursor.parent:
            break
        cursor = cursor.parent


def _unique_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, val in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key: {key}")
        result[key] = val
    return result


def read_project_json(root: Path, relative: str, label: str, required: bool = True) -> dict[str, Any] | None:
    target = root / relative
    cursor = root
    for part in Path(relative).parts:
        cursor = cursor / part
        try:
            info = cursor.lstat()
        except FileNotFoundError:
            if not required and cursor == target:
                return None
            raise InvalidProjectRoot(f"{label} is missing") from None
        except OSError:
            raise InvalidProjectRoot(f"{label} could not be read") from None
        require(not is_reparse_or_link(info), f"{label} must not use a link or reparse point")
        if cursor == target:
            require(stat.S_ISREG(info.st_mode), f"{label} must be a regular file")
        else:
            require(stat.S_ISDIR(info.st_mode), f"{label} has an invalid parent directory")
    try:
        if target.stat().st_size > MAX_METADATA_BYTES:
            raise InvalidProjectRoot(f"{label} is too large")
        raw = target.read_text(encoding="utf-8")
        parsed = json.loads(raw, object_pairs_hook=_unique_object)
    except InvalidProjectRoot:
        raise
    except (OSError, UnicodeError, ValueError):
        raise InvalidProjectRoot(f"{label} is not valid JSON") from None
    require(isinstance(parsed, dict), f"{label} must be a JSON object")
    return parsed


def assert_owner(marker: dict[str, Any], keys: tuple[str, ...], label: str) -> None:
    require(set(marker) == set(keys), f"{label} has the wrong fields")
    require(
        marker.get("owner") == "request-release"
        and type(marker.get("version")) is int
        and marker["version"] == 1
        and marker.get("project") == "HandyPlayer",
        f"{label} has the wrong project identity",
    )


def safe_worktree_directory(value: Any) -> str:
    require(
        isinstance(value, str) and 0 < len(value) <= 240,
        "Release worktree directory must be a safe relative path",
    )
    require(
        not value.startswith(("/", "\\")) and not UNSAFE_WORKTREE_RE.search(value),
        "Release worktree directory must be a safe relative path",
    )
    parts = value.split("/")
    require(all(part not in ("", ".", "..") for part in parts), "Release worktree directory must be relative")
    for part in parts:
        require(
            part.lower() != ".git" and not part.endswith((".", " ")),
            "Release worktree directory contains a reserved path",
        )
        require(not RESERVED_NAME_RE.match(part), "Release worktree directory contains a reserved path")
    return value


def credential_free_origin(value: str) -> bool:
    if not value or any(char.isspace() or ord(char) < 0x20 or ord(char) == 0x7F for char in value):
        return False
    if value.startswith("https://"):
        if "?" in value or "#" in value:
            return False
        try:
            parsed = urlsplit(value)
            if (
                parsed.scheme != "https"
                or not parsed.hostname
                or len(parsed.path) <= 1
                or parsed.username is not None
                or parsed.password is not None
                or "@" in parsed.netloc
            ):
                return False
            _ = parsed.port
            return True
        except ValueError:
            return False
    return SSH_ORIGIN_RE.fullmatch(value) is not None


def default_git_runner(root: Path, arguments: Sequence[str]) -> tuple[int, bytes, bytes]:
    child_env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
    child_env["GIT_OPTIONAL_LOCKS"] = "0"
    child_env["GIT_TERMINAL_PROMPT"] = "0"
    try:
        result = subprocess.run(
            ["git", "--no-optional-locks", "-C", str(root), *arguments],
            capture_output=True,
            env=child_env,
            check=False,
            creationflags=_creation_flags(),
        )
    except OSError:
        raise InvalidProjectRoot("Git metadata could not be read") from None
    return result.returncode, result.stdout, result.stderr


def git_line(root: Path, arguments: Sequence[str], runner: GitRunner = default_git_runner) -> str:
    code, stdout, _ = runner(root, arguments)
    require(code == 0 and stdout.endswith(b"\n"), "Git metadata could not be read")
    value = stdout[:-1]
    if value.endswith(b"\r"):
        value = value[:-1]
    require(b"\n" not in value, "Git metadata must contain one value")
    try:
        return value.decode("utf-8", "strict")
    except UnicodeError:
        raise InvalidProjectRoot("Git metadata is not valid UTF-8") from None


def assert_git_root(root: Path, label: str, runner: GitRunner = default_git_runner) -> None:
    top = git_line(root, ("rev-parse", "--show-toplevel"), runner=runner)
    try:
        top_path = Path(top).resolve(strict=True)
    except (OSError, RuntimeError, ValueError):
        raise InvalidProjectRoot(f"{label} is not the exact Git root") from None
    require(_path_equal(top_path, root), f"{label} is not the exact Git root")


def assert_independent_git_root(root: Path, runner: GitRunner = default_git_runner) -> None:
    marker = root / ".git"
    try:
        info = marker.lstat()
    except OSError:
        raise InvalidProjectRoot("A different cache root requires an independent release clone") from None
    require(
        stat.S_ISDIR(info.st_mode) and not is_reparse_or_link(info),
        "A different cache root requires an independent release clone",
    )
    assert_git_root(root, "Source checkout", runner=runner)


def get_origin(root: Path, runner: GitRunner = default_git_runner) -> str:
    code, stdout, _ = runner(
        root,
        ("config", "--local", "--no-includes", "--null", "--get-all", "remote.origin.url"),
    )
    require(
        code == 0 and stdout.endswith(b"\0") and stdout.count(b"\0") == 1 and len(stdout) > 1,
        "Exactly one local, non-included NUL-terminated Git origin is required",
    )
    raw = stdout[:-1]
    try:
        decoded = raw.decode("utf-8", "strict")
    except UnicodeError:
        raise InvalidProjectRoot("Credential-free Git origin is required") from None
    require(credential_free_origin(decoded), "Credential-free Git origin is required")
    return decoded


def select_root(
    checkout_value: str,
    default_value: str,
    hint_value: str | None,
    runner: GitRunner = default_git_runner,
) -> str:
    default_root = assert_project_directory(default_value, "Default cache root")
    if not hint_value:
        return str(default_root)

    hint_root = assert_project_directory(hint_value, "Build project root hint")
    assert_git_root(hint_root, "Build project root hint", runner=runner)
    if _path_equal(hint_root, default_root):
        return str(default_root)

    checkout = assert_project_directory(checkout_value, "Source checkout")
    assert_independent_git_root(checkout, runner=runner)

    manifest = read_project_json(checkout, "eng/release-targets.json", "Release target manifest")
    assert manifest is not None
    require(
        type(manifest.get("schemaVersion")) is int
        and manifest["schemaVersion"] == 1
        and manifest.get("project") == "HandyPlayer",
        "Release target manifest identity is invalid",
    )
    worktree_directory = safe_worktree_directory(manifest.get("worktreeDirectory"))
    targets = manifest.get("targets")
    require(isinstance(targets, dict) and bool(targets), "Release target manifest has no targets")

    clone_marker = read_project_json(checkout, ".request-release-owner.json", "Release clone owner marker")
    assert clone_marker is not None
    assert_owner(clone_marker, ("owner", "version", "project", "target", "root"), "Release clone owner marker")
    target = clone_marker.get("target")
    require(
        isinstance(target, str)
        and TARGET_NAME_RE.fullmatch(target) is not None
        and target in targets
        and clone_marker.get("root") == hint_value,
        "Release clone marker target or root differs",
    )

    expected_checkout = hint_root / worktree_directory / f"release-{target}"
    require(
        _path_equal(checkout, expected_checkout),
        "Build project hint must own this checkout at its exact declared release target path",
    )

    outer_marker = read_project_json(
        hint_root,
        ".request-release-owner.json",
        "Outer project owner marker",
        required=False,
    )
    if outer_marker is not None:
        assert_owner(outer_marker, ("owner", "version", "project"), "Outer project owner marker")

    require(
        get_origin(hint_root, runner=runner) == get_origin(checkout, runner=runner),
        "Build project root must have the same credential-free origin as this checkout",
    )
    return str(hint_root)


def get_cache_project_root(
    checkout_root: str | Path,
    hint: str | None = None,
    runner: GitRunner = default_git_runner,
) -> str:
    checkout_path = Path(checkout_root)
    common = git_line(checkout_path, ("rev-parse", "--path-format=absolute", "--git-common-dir"), runner=runner)
    default_root = str(Path(common).parent)
    effective_hint = os.environ.get("BUILD_RELEASE_PROJECT_ROOT") if hint is None else hint
    return select_root(str(checkout_path), default_root, effective_hint, runner=runner)


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Validate and print the HandyPlayer shared package-cache root without modifying state.",
    )
    parser.add_argument("positional", nargs="*", help="Optional positional: CHECKOUT DEFAULT_ROOT HINT")
    parser.add_argument("--checkout", help="Source checkout path.")
    parser.add_argument("--default-root", help="Default primary cache root path.")
    parser.add_argument("--hint", help="Optional BUILD_RELEASE_PROJECT_ROOT hint override.")
    parser.add_argument("--dry-run", action="store_true", help="No-op flag (this helper is always read-only).")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    if args.positional:
        if len(args.positional) != 3 or args.checkout or args.default_root or args.hint is not None:
            print("Usage: project_root.py CHECKOUT DEFAULT_ROOT HINT", file=sys.stderr)
            return 2
        checkout, default_root, hint = args.positional
    elif args.checkout and args.default_root:
        checkout = args.checkout
        default_root = args.default_root
        hint = args.hint if args.hint is not None else os.environ.get("BUILD_RELEASE_PROJECT_ROOT", "")
    elif args.checkout:
        try:
            selected = get_cache_project_root(args.checkout, hint=args.hint)
        except InvalidProjectRoot as error:
            print(f"Build project root validation failed: {error}", file=sys.stderr)
            return 1
        if args.json:
            print(json.dumps({"projectRoot": selected}, ensure_ascii=False))
        else:
            print(selected)
        return 0
    else:
        print("Usage: project_root.py CHECKOUT DEFAULT_ROOT HINT (or --checkout PATH)", file=sys.stderr)
        return 2

    try:
        selected = select_root(checkout, default_root, hint)
    except InvalidProjectRoot as error:
        print(f"Build project root validation failed: {error}", file=sys.stderr)
        return 1
    if args.json:
        print(json.dumps({"projectRoot": selected}, ensure_ascii=False))
    else:
        print(selected)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
