#!/usr/bin/env python3
"""Start a Windows HandyPlayer build with an isolated data folder and verify startup, single-instance, and shutdown."""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import re
import shutil
import subprocess
import sys
import time
import zipfile
from collections.abc import Callable, Sequence
from ctypes import wintypes
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
REPOSITORY = "Belgian-Coder/HandyPlayer"
LOG_LEVEL_RE = re.compile(r"\[(WRN|ERR|FTL)\]")
WM_CLOSE = 0x0010

GhRunner = Callable[[Sequence[str]], tuple[int, str, str]]
VersionReader = Callable[[Path], str]


class SmokeError(Exception):
    """Raised when Windows smoke testing fails."""


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def parse_semver_tuple(raw: str) -> tuple[int, ...]:
    core = raw.split("+", 1)[0].split("-", 1)[0].strip()
    parts = [int(p) for p in core.split(".") if p.isdigit()]
    if not parts:
        raise SmokeError(f"Could not parse version '{raw}'.")
    return tuple(parts)


def plan_smoke(
    *,
    version: str | None = None,
    exe: str | None = None,
    commit: str | None = None,
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    if not version and not exe:
        raise SmokeError("Specify either --version or --exe.")
    release_tag = None
    if version:
        release_tag = f"ci-test-win-x64-candidate-{commit}" if commit else f"v{version}"
    work_dir = repo_root / ".harness" / f"smoke-{os.getpid()}"
    return {
        "repository": REPOSITORY,
        "version": version,
        "commit": commit,
        "releaseTag": release_tag,
        "exe": exe,
        "workDirectory": str(work_dir),
        "dataDirectory": str(work_dir / "data"),
    }


def _default_gh_runner(arguments: Sequence[str]) -> tuple[int, str, str]:
    try:
        result = subprocess.run(
            ["gh", *arguments],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
            creationflags=_creation_flags(),
        )
    except OSError as exc:
        raise SmokeError(f"Could not execute gh: {exc}") from None
    return result.returncode, result.stdout, result.stderr


def _default_version_reader(exe_path: Path) -> str:
    if os.name != "nt":
        raise SmokeError("Reading PE ProductVersion requires Windows.")
    script = f"(Get-Item -LiteralPath '{str(exe_path).replace(chr(39), chr(39) * 2)}').VersionInfo.ProductVersion"
    result = subprocess.run(
        ["powershell.exe", "-NoProfile", "-Command", script],
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=False,
        creationflags=_creation_flags(),
    )
    version = result.stdout.strip()
    if result.returncode != 0 or not version:
        raise SmokeError(f"Could not read ProductVersion from {exe_path}.")
    return version


def _load_user32() -> Any:
    user32 = ctypes.WinDLL("user32", use_last_error=True)  # type: ignore[attr-defined]
    wndenumproc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)  # type: ignore[attr-defined]
    user32.EnumWindows.argtypes = [wndenumproc, wintypes.LPARAM]
    user32.EnumWindows.restype = wintypes.BOOL
    user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
    user32.GetWindowThreadProcessId.restype = wintypes.DWORD
    user32.IsWindowVisible.argtypes = [wintypes.HWND]
    user32.IsWindowVisible.restype = wintypes.BOOL
    user32.GetWindowTextLengthW.argtypes = [wintypes.HWND]
    user32.GetWindowTextLengthW.restype = ctypes.c_int
    user32.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    user32.GetWindowTextW.restype = ctypes.c_int
    user32.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
    user32.PostMessageW.restype = wintypes.BOOL
    return user32, wndenumproc


def _windows_find_hwnds(pid: int) -> list[tuple[int, str]]:
    user32, enum_proc_type = _load_user32()
    found: list[tuple[int, str]] = []

    def callback(hwnd: int | None, _lparam: int) -> bool:
        if not hwnd:
            return True
        proc_id = wintypes.DWORD(0)
        hwnd_val = wintypes.HWND(hwnd)
        user32.GetWindowThreadProcessId(hwnd_val, ctypes.byref(proc_id))
        if proc_id.value == pid and user32.IsWindowVisible(hwnd_val):
            length = user32.GetWindowTextLengthW(hwnd_val)
            if length > 0:
                buf = ctypes.create_unicode_buffer(length + 1)
                user32.GetWindowTextW(hwnd_val, buf, length + 1)
                found.append((int(hwnd), buf.value))
        return True

    user32.EnumWindows(enum_proc_type(callback), 0)
    return found


def _windows_wait_title(proc: subprocess.Popen[bytes], expected_title: str, timeout_seconds: float) -> int:
    deadline = time.monotonic() + timeout_seconds
    last_title = ""
    while time.monotonic() < deadline:
        rc = proc.poll()
        if rc is not None:
            raise SmokeError(f"The app ended by itself with exit code {rc}")
        for hwnd, title in _windows_find_hwnds(proc.pid):
            last_title = title
            if title == expected_title:
                return hwnd
        time.sleep(0.2)
    raise SmokeError(f"No window '{expected_title}' within {timeout_seconds} s (title now: '{last_title}')")


def _windows_close(hwnd: int, proc: subprocess.Popen[bytes], timeout_seconds: float) -> int | None:
    user32, _ = _load_user32()
    user32.PostMessageW(wintypes.HWND(hwnd), WM_CLOSE, 0, 0)
    try:
        return proc.wait(timeout=timeout_seconds)
    except subprocess.TimeoutExpired:
        return None


def _scan_logs(data_dir: Path, built_version: str) -> list[str]:
    log_dir = data_dir / "logs"
    if not log_dir.is_dir():
        raise SmokeError(f"The app log directory does not exist: {log_dir}")
    problems: list[str] = []
    for log_file in sorted(log_dir.glob("*.log")):
        for line in log_file.read_text(encoding="utf-8", errors="replace").splitlines():
            if LOG_LEVEL_RE.search(line):
                problems.append(line)
    if any(tag in line for line in problems for tag in ("[ERR]", "[FTL]")):
        raise SmokeError("The app logged an error")
    if parse_semver_tuple(built_version) > (1, 1, 15) and any("Shutdown:" in line for line in problems):
        raise SmokeError("Closing the app did not end in time")
    return problems


def _default_app_driver(exe_path: Path, data_dir: Path, built_version: str) -> dict[str, Any]:
    if os.name != "nt":
        raise SmokeError("Windows smoke execution requires native Windows.")
    env = {**os.environ, "HANDYPLAYER_DATA_DIR": str(data_dir)}
    processes: list[subprocess.Popen[bytes]] = []
    try:
        t0 = time.monotonic()
        app = subprocess.Popen([str(exe_path)], cwd=str(exe_path.parent), env=env)
        processes.append(app)
        main_hwnd = _windows_wait_title(app, "HandyPlayer", 30)
        start_ms = int((time.monotonic() - t0) * 1000)
        time.sleep(5)
        if not (data_dir / "handy.db").is_file():
            raise SmokeError("The app did not use the temporary data folder")

        second_refused = False
        if parse_semver_tuple(built_version) >= (1, 1, 7):
            second = subprocess.Popen([str(exe_path)], cwd=str(exe_path.parent), env=env)
            processes.append(second)
            second_hwnd = _windows_wait_title(second, "HandyPlayer cannot start", 30)
            if _windows_close(second_hwnd, second, 10) is None:
                raise SmokeError("The message window of the second copy did not close")
            second_refused = True

        t_close = time.monotonic()
        rc = _windows_close(main_hwnd, app, 15)
        close_ms = int((time.monotonic() - t_close) * 1000)
        if rc is None:
            raise SmokeError("The app did not close within 15 s")
        if rc != 0:
            raise SmokeError(f"Wrong exit code: {rc}")
        return {"startMs": start_ms, "closeMs": close_ms, "exitCode": rc, "secondCopyRefused": second_refused}
    finally:
        for proc in processes:
            if proc.poll() is None:
                subprocess.run(
                    ["taskkill", "/T", "/F", "/PID", str(proc.pid)],
                    capture_output=True,
                    check=False,
                    creationflags=_creation_flags(),
                )
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    pass


def run_smoke(
    plan: dict[str, Any],
    *,
    dry_run: bool = False,
    gh_runner: GhRunner = _default_gh_runner,
    version_reader: VersionReader = _default_version_reader,
    app_driver: Callable[[Path, Path, str], dict[str, Any]] = _default_app_driver,
) -> dict[str, Any]:
    if dry_run:
        return {"dryRun": True, **plan}

    work_dir = Path(plan["workDirectory"])
    data_dir = Path(plan["dataDirectory"])
    data_dir.mkdir(parents=True, exist_ok=True)
    try:
        exe_path: Path
        if plan["version"]:
            code, _, _ = gh_runner(
                ["release", "download", plan["releaseTag"], "-R", plan["repository"], "-p", "*win-x64.zip", "-D", str(work_dir)]
            )
            if code != 0:
                raise SmokeError("Download failed")
            zips = list(work_dir.glob("*.zip"))
            if not zips:
                raise SmokeError("No win-x64.zip found after download.")
            app_dir = work_dir / "app"
            with zipfile.ZipFile(zips[0], "r") as archive:
                archive.extractall(app_dir)
            matches = list(app_dir.rglob("HandyPlayer.exe"))
            if not matches:
                raise SmokeError("HandyPlayer.exe not found inside extracted archive.")
            exe_path = matches[0]
        else:
            exe_path = Path(os.path.abspath(str(plan["exe"])))

        built = version_reader(exe_path)
        if plan["version"] and built.split("+", 1)[0] != plan["version"]:
            raise SmokeError(f"The ZIP of {plan['version']} has version {built}")

        metrics = app_driver(exe_path, data_dir, built)
        problems = _scan_logs(data_dir, built)
        return {
            "result": "PASS",
            "version": built,
            "problems": problems[:20],
            **metrics,
        }
    finally:
        shutil.rmtree(work_dir, ignore_errors=True)


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run isolated HandyPlayer Windows smoke test.")
    parser.add_argument("--version", help="Release version to download and test.")
    parser.add_argument("--exe", help="Path to a local HandyPlayer.exe build.")
    parser.add_argument("--commit", help="Full commit SHA when testing a draft candidate release.")
    parser.add_argument("--dry-run", action="store_true", help="Print plan without downloading or launching.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        plan = plan_smoke(version=args.version, exe=args.exe, commit=args.commit, repo_root=REPO_ROOT)
        result = run_smoke(plan, dry_run=args.dry_run)
    except (OSError, ValueError, SmokeError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2 if not args.version and not args.exe else 1
    if args.json or args.dry_run:
        print(json.dumps(result, indent=2, ensure_ascii=False))
    else:
        print(f"Started {result['version']} in {result['startMs']} ms")
        if result.get("secondCopyRefused"):
            print("A second copy is refused with a message")
        print(f"Closed in {result['closeMs']} ms with exit code {result['exitCode']}")
        if result.get("problems"):
            print("Warnings and errors in the log:")
            for line in result["problems"]:
                print(line)
        print("PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
