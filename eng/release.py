#!/usr/bin/env python3
"""Canonical validation/packaging/draft-upload release adapter for an exact committed checkout."""

from __future__ import annotations

import argparse
import ctypes
import fnmatch
import hashlib
import importlib.util
import json
import math
import os
import platform
import re
import shutil
import socket
import stat
import struct
import subprocess
import sys
import sysconfig
from collections.abc import Callable, Mapping, Sequence
from ctypes import wintypes
from datetime import UTC, datetime
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
ALLOWED_TARGETS = ("win-x64", "osx-arm64", "linux-x64")
ALLOWED_MODES = ("plan", "validate", "package", "upload")
ALLOWED_REPOSITORY = "Belgian-Coder/HandyPlayer"
SHA40_RE = re.compile(r"^[0-9a-fA-F]{40}$")
SHA64_RE = re.compile(r"^[0-9a-fA-F]{64}$")
SHA64_LOWER_RE = re.compile(r"^[0-9a-f]{64}$")
SAFE_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*$")
COPIED_RUN_PATH_RE = re.compile(r"^\.harness/remote-release/run-[0-9a-f]{32}/output/artifacts/[^/\\]+$")
LDCONFIG_LIBMPV_RE = re.compile(r"^\s*libmpv\.so\.2\s+\([^)]*\)\s+=>\s+(.+?)\s*$")
STAGE_KEYS = ("nativeRestore", "publish", "portable", "zip", "msi", "inno", "checksums")

MAC_LOADER_VARS = (
    "DYLD_LIBRARY_PATH",
    "DYLD_FALLBACK_LIBRARY_PATH",
    "DYLD_INSERT_LIBRARIES",
    "DYLD_FRAMEWORK_PATH",
    "DYLD_FALLBACK_FRAMEWORK_PATH",
    "DYLD_ROOT_PATH",
    "DYLD_VERSIONED_LIBRARY_PATH",
    "DYLD_VERSIONED_FRAMEWORK_PATH",
    "DYLD_IMAGE_SUFFIX",
)
LINUX_LOADER_VARS = ("LD_LIBRARY_PATH", "LD_PRELOAD")

CommandRunner = Callable[[Sequence[str], Path], tuple[int, str, str]]


class ReleaseError(Exception):
    """Raised when release adapter validation, packaging, or upload fails."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise ReleaseError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_project_root = _load_module("handy_eng_project_root", REPO_ROOT / "eng" / "project_root.py")
_harness_env = _load_module("handy_harness_env", REPO_ROOT / "harness_env.py")
_publish_draft = _load_module("handy_eng_publish_draft", REPO_ROOT / "eng" / "publish_draft.py")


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
        raise ReleaseError(f"Could not execute '{command[0]}': {exc}") from None
    return result.returncode, result.stdout, result.stderr


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(65536):
            digest.update(chunk)
    return digest.hexdigest()


def _detect_native_platform() -> str:
    if sys.platform.startswith("win"):
        return "win"
    if sys.platform == "darwin":
        return "osx"
    return "linux"


_IMAGE_FILE_MACHINE_MAP = {
    0x8664: "x64",
    0xAA64: "arm64",
    0x014C: "x86",
    0x01C4: "arm",
}


def _normalize_arch(raw: str) -> str:
    machine = raw.lower()
    if machine in ("x86_64", "amd64", "x64"):
        return "x64"
    if machine in ("arm64", "aarch64"):
        return "arm64"
    if machine in ("x86", "i386", "i686"):
        return "x86"
    return machine


def _windows_platform_arch(fallback: str) -> str:
    plat_tag = sysconfig.get_platform().lower()
    if plat_tag == "win-amd64":
        return "x64"
    if plat_tag == "win-arm64":
        return "arm64"
    if plat_tag == "win32":
        return "x86"
    return "x86" if struct.calcsize("P") == 4 else fallback


def _detect_host_and_process_arch() -> tuple[str, str]:
    if sys.platform.startswith("win"):
        try:
            kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
            get_current_process = kernel32.GetCurrentProcess
            get_current_process.argtypes = []
            get_current_process.restype = ctypes.c_void_p
            is_wow64_process2 = kernel32.IsWow64Process2
            is_wow64_process2.argtypes = [
                ctypes.c_void_p,
                ctypes.POINTER(wintypes.USHORT),
                ctypes.POINTER(wintypes.USHORT),
            ]
            is_wow64_process2.restype = wintypes.BOOL
            process_machine = wintypes.USHORT(0)
            native_machine = wintypes.USHORT(0)
            if is_wow64_process2(get_current_process(), ctypes.byref(process_machine), ctypes.byref(native_machine)):
                os_arch = _IMAGE_FILE_MACHINE_MAP.get(native_machine.value, _normalize_arch(platform.machine()))
                if process_machine.value != 0:
                    proc_arch = _IMAGE_FILE_MACHINE_MAP.get(process_machine.value, os_arch)
                else:
                    proc_arch = _windows_platform_arch(os_arch)
                return os_arch, proc_arch
        except (AttributeError, OSError):
            pass
        os_raw = os.environ.get("PROCESSOR_ARCHITEW6432") or os.environ.get("PROCESSOR_ARCHITECTURE") or platform.machine()
        os_arch = _normalize_arch(os_raw)
        return os_arch, _windows_platform_arch(os_arch)

    if sys.platform == "darwin":
        proc_arch = _normalize_arch(platform.machine())
        try:
            translated = subprocess.run(
                ["sysctl", "-n", "sysctl.proc_translated"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                check=False,
            )
            if translated.returncode == 0 and translated.stdout.strip() == "1":
                return "arm64", proc_arch
        except OSError:
            pass
        return proc_arch, proc_arch

    os_arch = _normalize_arch(platform.machine())
    proc_arch = "x86" if (os_arch == "x64" and struct.calcsize("P") == 4) else os_arch
    return os_arch, proc_arch


def _detect_arch() -> str:
    return _detect_host_and_process_arch()[0]


def _detect_process_arch() -> str:
    return _detect_host_and_process_arch()[1]


def build_release_plan(
    *,
    repo_root: Path = REPO_ROOT,
    target: str,
    mode: str,
    expected_sha: str,
    output_directory: str,
    package_profile: str = "Full",
    max_parallelism: int = 2,
) -> dict[str, Any]:
    if target not in ALLOWED_TARGETS:
        raise ReleaseError(f"Unsupported target: {target}")
    if mode not in ALLOWED_MODES:
        raise ReleaseError(f"Unsupported mode: {mode}")
    if not SHA40_RE.fullmatch(expected_sha):
        raise ReleaseError("expected_sha must be a 40-character hex commit SHA.")
    if not (1 <= max_parallelism <= 64):
        raise ReleaseError("max_parallelism must be between 1 and 64.")
    profile = "Candidate" if package_profile.lower() == "candidate" else "Full" if package_profile.lower() == "full" else ""
    if not profile:
        raise ReleaseError(f"Unsupported package profile: {package_profile}")
    if target != "win-x64" and profile != "Full":
        raise ReleaseError("Candidate packaging profile applies only to Windows.")

    root = Path(repo_root)
    validation = {
        "executable": sys.executable,
        "arguments": ["-B", str(root / "validate.py"), "--coverage", "--max-parallelism", str(max_parallelism)],
    }
    if target == "win-x64":
        packaging = {
            "executable": sys.executable,
            "arguments": [
                "-B",
                str(root / "publish_win.py"),
                "--require-msi",
                "--package-profile",
                profile,
                "--max-parallelism",
                str(max_parallelism),
            ],
        }
    elif target == "osx-arm64":
        packaging = {
            "executable": sys.executable,
            "arguments": ["-B", str(root / "publish_mac.py"), "--configuration", "Release", "--max-parallelism", str(max_parallelism)],
        }
    else:
        packaging = {
            "executable": sys.executable,
            "arguments": ["-B", str(root / "publish_linux.py"), "--configuration", "Release", "--max-parallelism", str(max_parallelism)],
        }

    return {
        "schemaVersion": 1,
        "project": "HandyPlayer",
        "target": target,
        "sourceSha": expected_sha.lower(),
        "outputDirectory": output_directory,
        "validation": validation,
        "packaging": packaging,
        "packageProfile": profile,
        "uploadPolicy": "draft-only",
        "repository": ALLOWED_REPOSITORY,
        "nativeAcceptance": "required separately; not performed by this adapter",
    }


def assert_release_native_loader_overrides(release_target: str, environ: Mapping[str, str] | None = None) -> None:
    env = os.environ if environ is None else environ
    names = MAC_LOADER_VARS if release_target.startswith("osx-") else LINUX_LOADER_VARS if release_target.startswith("linux-") else ()
    for name in names:
        val = env.get(name)
        if val:
            raise ReleaseError(
                f"Release adapter rejects nonempty {name} because it can override native-library resolution; "
                "unset it in the invoking process or rerun in an isolated child process with it unset."
            )


def get_canonical_native_file(path: Path) -> Path:
    try:
        current = path.parent.resolve(strict=True) / path.name
    except (OSError, RuntimeError, ValueError):
        raise ReleaseError(f"Could not resolve native dependency path: {path}") from None
    for _ in range(32):
        info = current.lstat()
        if current.is_dir():
            raise ReleaseError(f"Native dependency path is not a file: {path}")
        if not _project_root.is_reparse_or_link(info):
            return current
        target = os.readlink(current)
        next_path = Path(target) if _project_root.is_fully_qualified_path(target) else current.parent / target
        try:
            current = next_path.parent.resolve(strict=True) / next_path.name
        except (OSError, RuntimeError, ValueError):
            raise ReleaseError(f"Could not resolve native dependency link: {path}") from None
    raise ReleaseError(f"Native dependency link chain is too deep: {path}")


def get_release_environment_identity(
    repo_root: Path,
    release_target: str,
    *,
    environ: Mapping[str, str] | None = None,
    runner: CommandRunner = default_runner,
    native_platform: str | None = None,
    native_arch: str | None = None,
    process_arch: str | None = None,
) -> dict[str, Any]:
    assert_release_native_loader_overrides(release_target, environ=environ)
    dotnet = shutil.which("dotnet") or "dotnet"
    code, stdout, stderr = runner([dotnet, "--version"], repo_root)
    lines = [line.strip() for line in (stdout + "\n" + stderr).splitlines() if line.strip()]
    if code != 0 or len(lines) != 1:
        raise ReleaseError(f"Could not resolve one .NET SDK version using '{dotnet} --version'.")

    packaging_native_input: dict[str, Any]
    if release_target == "win-x64":
        lock_path = repo_root / "eng" / "native-dependencies.json"
        if _project_root.is_reparse_or_link(lock_path.lstat()):
            raise ReleaseError("Native dependency lockfile must not be a link.")
        lock_sha = _sha256_file(lock_path)
        lock = json.loads(lock_path.read_text(encoding="utf-8"))
        if lock.get("schemaVersion") != 1:
            raise ReleaseError("Windows native dependency lockfile schema is unsupported.")
        spec = lock.get("win-x64")
        if (
            not isinstance(spec, dict)
            or spec.get("name") != "libmpv"
            or spec.get("dllFileName") != "libmpv-2.dll"
            or not SHA64_RE.fullmatch(str(spec.get("dllSha256", "")))
            or spec.get("destination") != "src/HandyPlaylistPlayer.Media.Mpv/runtimes/win-x64/native/libmpv-2.dll"
        ):
            raise ReleaseError("Windows native dependency lockfile does not contain the reviewed libmpv pin.")
        native_path = Path(os.path.abspath(str(repo_root / spec["destination"])))
        prefix = os.path.abspath(str(repo_root)).rstrip("\\/") + os.sep
        if not str(native_path).casefold().startswith(prefix.casefold()):
            raise ReleaseError("Windows native dependency path escaped the checkout.")
        info = native_path.lstat()
        if native_path.is_dir() or _project_root.is_reparse_or_link(info):
            raise ReleaseError("Windows native dependency must be a regular file.")
        native_sha = _sha256_file(native_path)
        if native_sha != str(spec["dllSha256"]).lower() or info.st_size != int(spec["dllBytes"]):
            raise ReleaseError("Windows native libmpv file does not match the reviewed eng/native-dependencies.json pin.")
        packaging_native_input = {
            "kind": "reviewed-repository-pin",
            "name": str(spec["name"]),
            "version": str(spec["version"]),
            "source": "eng/native-dependencies.json",
            "path": spec["destination"],
            "bytes": int(info.st_size),
            "sha256": native_sha,
            "lockFileSha256": lock_sha,
        }
    elif release_target == "osx-arm64":
        runtime_path = repo_root / "src/HandyPlaylistPlayer.Media.Mpv/runtimes/osx-arm64/native/libmpv.2.dylib"
        brew_lib: Path | None = None
        brew = shutil.which("brew")
        if brew:
            bcode, bout, _ = runner([brew, "--prefix"], repo_root)
            blines = [line.strip() for line in bout.splitlines() if line.strip()]
            if bcode == 0 and len(blines) == 1:
                candidate = Path(blines[0]) / "lib" / "libmpv.2.dylib"
                if candidate.is_file():
                    brew_lib = candidate
        if brew_lib is not None:
            native_path, native_source = brew_lib, "homebrew-mpv"
        elif runtime_path.is_file():
            native_path, native_source = runtime_path, "repository-runtime"
        else:
            found: Path | None = None
            for directory in ("/opt/homebrew/lib", "/usr/local/lib"):
                for name in ("libmpv.2.dylib", "libmpv.dylib"):
                    cand = Path(directory) / name
                    if cand.is_file():
                        found = cand
                        break
                if found is not None:
                    break
            if found is None:
                raise ReleaseError(
                    "Could not identify libmpv for macOS: no Homebrew library, repository runtime copy, "
                    "or MpvInterop resolver path was found."
                )
            native_path, native_source = found, "system-resolver-path"
        canonical = get_canonical_native_file(native_path)
        packaging_native_input = {
            "kind": native_source,
            "name": "libmpv",
            "version": None,
            "source": native_source,
            "path": str(canonical),
            "bytes": int(canonical.stat().st_size),
            "sha256": _sha256_file(canonical),
            "lockFileSha256": None,
        }
    else:
        runtime_path = repo_root / "src/HandyPlaylistPlayer.Media.Mpv/runtimes/linux-x64/native/libmpv.so.2"
        found = runtime_path if runtime_path.is_file() else None
        native_source = "repository-runtime"
        if found is None:
            ldconfig = shutil.which("ldconfig")
            if ldconfig:
                lcode, lout, _ = runner([ldconfig, "-p"], repo_root)
                if lcode == 0:
                    for line in lout.splitlines():
                        match = LDCONFIG_LIBMPV_RE.match(line)
                        if match and Path(match.group(1)).is_file():
                            found = Path(match.group(1))
                            break
            if found is None:
                for directory in ("/lib/x86_64-linux-gnu", "/usr/lib/x86_64-linux-gnu", "/usr/local/lib", "/lib", "/usr/lib"):
                    cand = Path(directory) / "libmpv.so.2"
                    if cand.is_file():
                        found = cand
                        break
            if found is None:
                raise ReleaseError("Could not identify libmpv for Linux.")
            native_source = "system-resolver-path"
        canonical = get_canonical_native_file(found)
        packaging_native_input = {
            "kind": native_source,
            "name": "libmpv",
            "version": None,
            "source": native_source,
            "path": str(canonical),
            "bytes": int(canonical.stat().st_size),
            "sha256": _sha256_file(canonical),
            "lockFileSha256": None,
        }

    plat = _detect_native_platform() if native_platform is None else native_platform
    detected_os_arch, detected_proc_arch = _detect_host_and_process_arch()
    arch = detected_os_arch if native_arch is None else native_arch
    proc_arch = detected_proc_arch if process_arch is None else process_arch
    return {
        "schemaVersion": 2,
        "hostName": socket.gethostname(),
        "nativeOS": plat,
        "nativeArchitecture": arch,
        "processArchitecture": proc_arch,
        "dotnetSdkVersion": lines[0],
        "validationRuntime": "offline-unit-headless-ui",
        "nativeMedia": "not-exercised",
        "packagingNativeInput": packaging_native_input,
    }


def get_release_environment_fingerprint(identity: Mapping[str, Any] | None) -> str | None:
    if not isinstance(identity, Mapping):
        return None
    if (
        identity.get("schemaVersion") != 2
        or identity.get("validationRuntime") != "offline-unit-headless-ui"
        or identity.get("nativeMedia") != "not-exercised"
    ):
        return None
    native_input = identity.get("packagingNativeInput")
    if not isinstance(native_input, Mapping):
        return None
    for field in ("hostName", "nativeOS", "nativeArchitecture", "processArchitecture", "dotnetSdkVersion"):
        if not identity.get(field) or not str(identity.get(field)).strip():
            return None
    for field in ("kind", "name", "source", "path", "sha256"):
        if not native_input.get(field) or not str(native_input.get(field)).strip():
            return None
    for field in ("kind", "name", "version", "source", "path", "bytes", "sha256", "lockFileSha256"):
        if field not in native_input:
            return None
    if int(native_input["bytes"]) <= 0:
        return None
    if not SHA64_RE.fullmatch(str(native_input["sha256"])):
        return None
    lock_sha = native_input["lockFileSha256"]
    if lock_sha is not None and not SHA64_RE.fullmatch(str(lock_sha)):
        return None

    normalized = {
        "schemaVersion": int(identity["schemaVersion"]),
        "hostName": str(identity["hostName"]),
        "nativeOS": str(identity["nativeOS"]),
        "nativeArchitecture": str(identity["nativeArchitecture"]),
        "processArchitecture": str(identity["processArchitecture"]),
        "dotnetSdkVersion": str(identity["dotnetSdkVersion"]),
        "validationRuntime": str(identity["validationRuntime"]),
        "nativeMedia": str(identity["nativeMedia"]),
        "packagingNativeInput": {
            "kind": str(native_input["kind"]),
            "name": str(native_input["name"]),
            "version": None if native_input["version"] is None else str(native_input["version"]),
            "source": str(native_input["source"]),
            "path": str(native_input["path"]),
            "bytes": int(native_input["bytes"]),
            "sha256": str(native_input["sha256"]).lower(),
            "lockFileSha256": None if lock_sha is None else str(lock_sha).lower(),
        },
    }
    return json.dumps(normalized, separators=(",", ":"))


def assert_release_environment_matches(expected: Mapping[str, Any] | None, actual: Mapping[str, Any] | None, context: str) -> None:
    exp_fp = get_release_environment_fingerprint(expected)
    act_fp = get_release_environment_fingerprint(actual)
    if not exp_fp:
        raise ReleaseError("Validation receipt has no bound native environment identity; validate a fresh request output.")
    if not act_fp or exp_fp != act_fp:
        raise ReleaseError(f"Native environment identity changed or does not match the validation receipt {context}.")


def validate_package_metadata(metadata: Mapping[str, Any], package_profile: str) -> None:
    if (
        metadata.get("schemaVersion") != 1
        or metadata.get("packageProfile") != package_profile
        or metadata.get("requiredMsi") is not True
    ):
        raise ReleaseError("Publisher result does not match the requested profile and required MSI gate.")
    expected_compression = "medium" if package_profile == "Candidate" else "high"
    if metadata.get("msiCompression") != expected_compression:
        raise ReleaseError("Publisher MSI compression does not match the requested profile.")
    stage_seconds = metadata.get("stageSeconds")
    if not isinstance(stage_seconds, Mapping) or set(stage_seconds.keys()) != set(STAGE_KEYS):
        raise ReleaseError("Publisher stage timings are incomplete.")
    for key in STAGE_KEYS:
        val = stage_seconds[key]
        if isinstance(val, bool) or not isinstance(val, (int, float)) or not math.isfinite(float(val)) or float(val) < 0:
            raise ReleaseError("Publisher stage timings must be finite nonnegative numbers.")
    inno_status = metadata.get("innoStatus")
    if package_profile == "Candidate" and (inno_status != "skipped-profile" or stage_seconds["inno"] != 0):
        raise ReleaseError("Publisher Inno result does not match the selected packaging profile.")
    if package_profile == "Full" and inno_status not in ("built", "unavailable"):
        raise ReleaseError("Publisher Inno result does not match the selected packaging profile.")


def assert_source_matches(root: Path, expected_sha: str, git_runner: Any) -> None:
    actual = _project_root.git_line(root, ("rev-parse", "HEAD"), runner=git_runner)
    if actual.lower() != expected_sha.lower():
        raise ReleaseError("Checkout HEAD does not match the requested commit.")
    code, stdout, _ = git_runner(root, ("status", "--porcelain=v1", "--untracked-files=all"))
    if code != 0 or stdout:
        raise ReleaseError(
            "Release adapter requires a clean committed checkout; preserve WIP in its original worktree."
        )


def _required_patterns(target: str) -> tuple[str, ...]:
    if target == "win-x64":
        return ("HandyPlayer-*-win-x64.zip", "HandyPlayer-*-win-x64.msi", "SHA256SUMS-win-x64.txt", "native-dependency.json")
    if target == "osx-arm64":
        return ("HandyPlayer-*-mac-arm64.zip", "HandyPlayer-*-mac-arm64.dmg")
    return ("HandyPlayer-*-linux-x64.tar.gz", "handyplayer-*-linux-x64.deb")


def run_release(
    *,
    repo_root: Path = REPO_ROOT,
    target: str,
    mode: str,
    expected_sha: str,
    output_directory: str,
    package_profile: str = "Full",
    max_parallelism: int = 2,
    dry_run: bool = False,
    runner: CommandRunner = default_runner,
    git_runner: Any = None,
    env_initializer: Any = None,
    env_identity_fn: Any = None,
    draft_uploader: Any = None,
    native_platform: str | None = None,
    native_arch: str | None = None,
    process_arch: str | None = None,
) -> dict[str, Any]:
    plan = build_release_plan(
        repo_root=repo_root,
        target=target,
        mode=mode,
        expected_sha=expected_sha,
        output_directory=output_directory,
        package_profile=package_profile,
        max_parallelism=max_parallelism,
    )
    if mode == "plan" or dry_run:
        return plan

    g_runner = _project_root.default_git_runner if git_runner is None else git_runner
    _project_root.get_cache_project_root(repo_root, runner=g_runner)
    assert_source_matches(repo_root, expected_sha, g_runner)

    plat = _detect_native_platform() if native_platform is None else native_platform
    detected_os_arch, detected_proc_arch = _detect_host_and_process_arch()
    arch = detected_os_arch if native_arch is None else native_arch
    proc_arch = detected_proc_arch if process_arch is None else process_arch
    if target != f"{plat}-{arch}" or proc_arch != arch:
        raise ReleaseError(
            f"Target {target} requires a matching native host and process; current host is {plat}-{arch} ({proc_arch} process)."
        )

    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(repo_root)
    id_fn = get_release_environment_identity if env_identity_fn is None else env_identity_fn
    env_identity = id_fn(repo_root, target)
    if not get_release_environment_fingerprint(env_identity):
        raise ReleaseError("Native environment identity is incomplete.")

    lock_path = repo_root / ".harness" / "release.lock"
    _project_root.assert_project_state_directory(lock_path.parent)
    lock_path.parent.mkdir(parents=True, exist_ok=True)
    try:
        lock_info = lock_path.lstat()
    except FileNotFoundError:
        lock_info = None
    if lock_info is not None and (stat.S_ISDIR(lock_info.st_mode) or _project_root.is_reparse_or_link(lock_info)):
        raise ReleaseError(f"Release lock must be a regular non-link file: {lock_path}")
    try:
        lock_handle = _project_root.open_exclusive_lock(lock_path)
    except BlockingIOError:
        raise ReleaseError(f"Release lock already held: {lock_path}") from None

    saved_env_keys = ("PREBUILT_DIR", "HANDY_NO_RESTORE", "HANDY_MAX_PARALLELISM", "HANDY_RELEASE_OUTPUT")
    saved_env = {key: os.environ.get(key) for key in saved_env_keys}
    try:
        assert_source_matches(repo_root, expected_sha, g_runner)
        output = _harness_env.assert_and_prepare_output_root(
            repo_root,
            output_directory,
            allow_existing=True,
            git_runner=g_runner,
        )
        receipt_path = output / "validation.json"
        manifest_path = output / "artifact-manifest.json"
        if manifest_path.exists() and _project_root.is_reparse_or_link(manifest_path.lstat()):
            raise ReleaseError("Package manifest must not be a link.")
        if manifest_path.exists() and mode != "upload":
            raise ReleaseError("This output already has a package manifest; choose a fresh request output.")
        if receipt_path.exists() and _project_root.is_reparse_or_link(receipt_path.lstat()):
            raise ReleaseError("Validation receipt must not be a link.")
        if mode == "upload" and (not manifest_path.exists() or not receipt_path.exists()):
            raise ReleaseError("Draft upload requires the same request validation receipt and candidate artifact manifest.")

        def invoke_gate(cmd_spec: dict[str, Any], log_name: str) -> str:
            log_path = output / log_name
            if log_path.exists():
                raise ReleaseError(f"Retain the existing {log_name} and choose a fresh request output.")
            cmd = [cmd_spec["executable"], *cmd_spec["arguments"]]
            code, stdout, stderr = runner(cmd, repo_root)
            combined = stdout + stderr
            log_path.write_text(json.dumps(cmd_spec) + "\n" + combined, encoding="utf-8", newline="\n")
            if code != 0:
                raise ReleaseError(f"{cmd_spec['executable']} failed with exit code {code}; see {log_name} in {output}.")
            assert_source_matches(repo_root, expected_sha, g_runner)
            return combined

        profile = plan["packageProfile"]
        sha_lower = expected_sha.lower()
        if mode == "validate" or not receipt_path.exists():
            if receipt_path.exists():
                raise ReleaseError("Validation evidence already exists; choose a fresh request output.")
            invoke_gate(plan["validation"], "validation.log")
            post_env = id_fn(repo_root, target)
            assert_release_environment_matches(env_identity, post_env, "after validation")
            env_identity = post_env
            receipt = {
                "schemaVersion": 1,
                "project": "HandyPlayer",
                "sourceSha": sha_lower,
                "target": target,
                "configuration": "Release",
                "checkout": str(repo_root),
                "status": "passed",
                "packageProfile": profile,
                "environment": env_identity,
                "command": plan["validation"],
                "completedUtc": datetime.now(UTC).isoformat(),
                "nativeAcceptance": "not performed",
            }
            receipt_path.write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8", newline="\n")
        if mode == "validate":
            return {"status": "passed", "mode": "validate", "validationReceipt": str(receipt_path)}

        receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
        if (
            receipt.get("schemaVersion") != 1
            or receipt.get("project") != "HandyPlayer"
            or str(receipt.get("sourceSha", "")).lower() != sha_lower
            or receipt.get("target") != target
            or receipt.get("configuration") != "Release"
            or receipt.get("checkout") != str(repo_root)
            or receipt.get("status") != "passed"
        ):
            raise ReleaseError("Validation receipt does not match this exact checkout, commit, target and configuration.")
        if receipt.get("packageProfile") != profile:
            raise ReleaseError("Validation receipt packaging profile does not match this request.")
        current_env = id_fn(repo_root, target)
        assert_release_environment_matches(receipt.get("environment"), current_env, "for package/upload reuse")

        required = _required_patterns(target)
        if mode == "upload":
            candidate = json.loads(manifest_path.read_text(encoding="utf-8"))
            if (
                candidate.get("schemaVersion") != 1
                or candidate.get("project") != "HandyPlayer"
                or str(candidate.get("sourceSha", "")).lower() != sha_lower
                or candidate.get("target") != target
                or candidate.get("configuration") != "Release"
                or candidate.get("status") != "candidate"
            ):
                raise ReleaseError("Candidate manifest does not match the validated source, target and configuration.")
            if candidate.get("packageProfile") != profile:
                raise ReleaseError("Candidate manifest packaging profile does not match this request.")
            upload_files: list[dict[str, Any]] = []
            artifacts_dir = output / "artifacts"
            if artifacts_dir.exists() and _project_root.is_reparse_or_link(artifacts_dir.lstat()):
                raise ReleaseError("Candidate artifacts directory must not be a link.")
            for item in candidate.get("artifacts", []):
                recorded = str(item.get("path", ""))
                file_name = recorded.split("/")[-1]
                file_path = artifacts_dir / file_name
                rel_expected = os.path.relpath(file_path, repo_root).replace(os.sep, "/")
                if not SAFE_NAME_RE.fullmatch(file_name) or (
                    recorded != rel_expected and not COPIED_RUN_PATH_RE.fullmatch(recorded)
                ):
                    raise ReleaseError("Candidate artifact must be a direct file in this request artifacts directory.")
                info = file_path.lstat()
                if (
                    file_path.is_dir()
                    or _project_root.is_reparse_or_link(info)
                    or info.st_size == 0
                    or info.st_size != int(item.get("size", -1))
                    or not SHA64_LOWER_RE.fullmatch(str(item.get("sha256", "")))
                    or _sha256_file(file_path) != item["sha256"]
                ):
                    raise ReleaseError(f"Candidate artifact changed or is unsafe: {file_name}")
                upload_files.append({"path": str(file_path), "size": info.st_size, "sha256": item["sha256"]})
            for pattern in required:
                if sum(1 for entry in upload_files if fnmatch.fnmatch(Path(entry["path"]).name, pattern)) != 1:
                    raise ReleaseError(f"Candidate manifest must contain exactly one required artifact: {pattern}")
            if target == "win-x64" and profile == "Candidate":
                if any(Path(entry["path"]).name.casefold().endswith("-win-x64-setup.exe") for entry in upload_files):
                    raise ReleaseError("Candidate packaging profile must not contain an Inno EXE.")
            assert_release_environment_matches(receipt.get("environment"), id_fn(repo_root, target), "before draft upload")
            upload_fn = _publish_draft.invoke_draft_upload if draft_uploader is None else draft_uploader
            draft = upload_fn(
                repository=ALLOWED_REPOSITORY,
                source_sha=expected_sha,
                target=target,
                artifacts=upload_files,
                output_directory=str(output),
                native_acceptance=candidate["nativeAcceptance"],
                package_profile=profile,
            )
            return {"status": "uploaded", "mode": "upload", "draftUrl": draft["url"], "tag": draft["tag"]}

        os.environ.pop("PREBUILT_DIR", None)
        os.environ["HANDY_NO_RESTORE"] = "0"
        os.environ["HANDY_MAX_PARALLELISM"] = str(max_parallelism)
        artifacts_dir = output / "artifacts"
        os.environ["HANDY_RELEASE_OUTPUT"] = str(artifacts_dir)
        assert_release_environment_matches(receipt.get("environment"), id_fn(repo_root, target), "before packaging")
        package_log = invoke_gate(plan["packaging"], "package.log")
        assert_release_environment_matches(receipt.get("environment"), id_fn(repo_root, target), "after packaging")

        package_metadata: dict[str, Any] | None = None
        if target == "win-x64":
            marker = "HANDY_PACKAGE_RESULT "
            matches = [line[len(marker) :] for line in package_log.splitlines() if line.startswith(marker)]
            if len(matches) != 1:
                raise ReleaseError("Publisher must emit exactly one successful packaging result.")
            package_metadata = json.loads(matches[0])
            validate_package_metadata(package_metadata, profile)

        allowed = list(required)
        if target == "win-x64" and profile == "Full":
            allowed.append("HandyPlayer-*-win-x64-setup.exe")
        elif target == "linux-x64":
            allowed.append("HandyPlayer-*-linux-x64.AppImage")

        if target == "win-x64" and profile == "Candidate":
            if any(p.is_file() and p.name.casefold().endswith("-win-x64-setup.exe") for p in artifacts_dir.iterdir()):
                raise ReleaseError("Candidate packaging profile must not produce an Inno EXE.")

        files = [
            p for p in sorted(artifacts_dir.iterdir())
            if p.is_file() and any(fnmatch.fnmatch(p.name, pat) for pat in allowed)
        ]
        for pattern in required:
            hits = [p for p in files if fnmatch.fnmatch(p.name, pattern)]
            if len(hits) != 1 or hits[0].stat().st_size == 0:
                raise ReleaseError(f"Required package artifact missing, empty or ambiguous: {pattern}")

        artifacts = []
        for file_path in files:
            info = file_path.lstat()
            if _project_root.is_reparse_or_link(info):
                raise ReleaseError("Artifact must not be a link.")
            artifacts.append(
                {
                    "path": os.path.relpath(file_path, repo_root).replace(os.sep, "/"),
                    "size": int(info.st_size),
                    "sha256": _sha256_file(file_path),
                }
            )

        manifest = {
            "schemaVersion": 1,
            "project": "HandyPlayer",
            "sourceSha": sha_lower,
            "target": target,
            "configuration": "Release",
            "status": "candidate",
            "uploadPolicy": "draft-only",
            "packageProfile": profile,
            "packaging": package_metadata,
            "signing": (
                "ad-hoc verification by publish_mac.py; Developer ID/notarization not performed"
                if target == "osx-arm64"
                else "no code-signing claim"
            ),
            "validationReceipt": os.path.relpath(receipt_path, repo_root).replace(os.sep, "/"),
            "nativeAcceptance": "not performed",
            "artifacts": artifacts,
        }
        manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8", newline="\n")
        return {"status": "packaged", "mode": "package", "artifactManifest": str(manifest_path)}
    finally:
        for key, value in saved_env.items():
            if value is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = value
        _project_root.close_exclusive_lock(lock_handle)


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run HandyPlayer release validation/packaging/draft upload.")
    parser.add_argument("--target", required=True, choices=ALLOWED_TARGETS)
    parser.add_argument("--mode", choices=ALLOWED_MODES, default="plan")
    parser.add_argument("--expected-sha", required=True, help="Exact 40-char commit SHA.")
    parser.add_argument("--output-directory", required=True, help="Fresh or existing request output directory.")
    parser.add_argument("--package-profile", choices=("Candidate", "Full"), default="Full")
    parser.add_argument("--max-parallelism", type=int, default=2)
    parser.add_argument("--dry-run", action="store_true", help="Alias for --mode plan; writes nothing.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output (default).")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        result = run_release(
            repo_root=REPO_ROOT,
            target=args.target,
            mode="plan" if args.dry_run else args.mode,
            expected_sha=args.expected_sha,
            output_directory=args.output_directory,
            package_profile=args.package_profile,
            max_parallelism=args.max_parallelism,
            dry_run=args.dry_run,
        )
    except (
        OSError,
        ValueError,
        ReleaseError,
        _project_root.InvalidProjectRoot,
        _harness_env.HarnessEnvError,
        _publish_draft.PublishDraftError,
    ) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    print(json.dumps(result, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
