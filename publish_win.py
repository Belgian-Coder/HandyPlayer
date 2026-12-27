#!/usr/bin/env python3
"""Publish HandyPlayer for Windows x64 (self-contained portable ZIP, optional/required MSI, optional Inno)."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import time
import zipfile
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent
APP_NAME = "HandyPlayer"
CSPROJ_REL = "src/HandyPlaylistPlayer.App/HandyPlaylistPlayer.App.csproj"
WIX_EXT = "WixToolset.UI.wixext/6.0.2"

CommandRunner = Callable[[Sequence[str], Path], tuple[int, str, str]]


class PublishWinError(Exception):
    """Raised when Windows publishing fails."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise PublishWinError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_harness_env = _load_module("handy_harness_env", REPO_ROOT / "harness_env.py")
_windows_tools = _load_module("handy_eng_windows_tools", REPO_ROOT / "eng" / "windows_tools.py")
_native_dep = _load_module("handy_eng_native_dependency", REPO_ROOT / "eng" / "native_dependency.py")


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
        raise PublishWinError(f"Could not execute '{command[0]}': {exc}") from None
    return result.returncode, result.stdout, result.stderr


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(65536):
            digest.update(chunk)
    return digest.hexdigest()


def _format_command_output(stdout: str, stderr: str) -> str:
    combined = "\n".join(part.strip() for part in (stdout, stderr) if part and part.strip())
    return f": {combined}" if combined else ""


def find_inno_compiler() -> str | None:
    found = shutil.which("iscc")
    if found:
        return found
    candidates: list[Path] = []
    for env_key in ("ProgramFiles(x86)", "ProgramFiles"):
        base = os.environ.get(env_key)
        if base:
            candidates.append(Path(base) / "Inno Setup 6" / "ISCC.exe")
    local_app_data = os.environ.get("LOCALAPPDATA")
    if local_app_data:
        candidates.append(Path(local_app_data) / "Programs" / "Inno Setup 6" / "ISCC.exe")
    for candidate in candidates:
        if candidate.is_file():
            return str(candidate)
    return None


def create_portable_zip(portable_dir: Path, zip_path: Path) -> None:
    base_name = portable_dir.name
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        for file_path in sorted(portable_dir.rglob("*")):
            if file_path.is_file():
                arcname = f"{base_name}/{file_path.relative_to(portable_dir).as_posix()}"
                archive.write(file_path, arcname)


def _normalize_package_profile(value: str) -> str:
    lowered = value.lower()
    if lowered == "candidate":
        return "Candidate"
    if lowered == "full":
        return "Full"
    raise PublishWinError(f"Unsupported package profile: {value}")


def plan_publish_win(
    *,
    repo_root: Path = REPO_ROOT,
    configuration: str = "Release",
    package_profile: str = "Full",
    require_msi: bool = False,
    no_restore: bool = False,
    max_parallelism: int = 2,
) -> dict[str, Any]:
    profile = _normalize_package_profile(package_profile)
    if not (1 <= max_parallelism <= 64):
        raise PublishWinError("max_parallelism must be between 1 and 64.")
    required_msi = bool(require_msi or profile == "Candidate")
    msi_compression = "medium" if profile == "Candidate" else "high"
    return {
        "repoRoot": str(repo_root),
        "rid": "win-x64",
        "configuration": configuration,
        "packageProfile": profile,
        "requiredMsi": required_msi,
        "msiCompression": msi_compression,
        "noRestore": no_restore,
        "maxParallelism": max_parallelism,
        "wixExtension": WIX_EXT,
        "innoEnabled": profile == "Full",
    }


def run_publish_win(
    plan: dict[str, Any],
    *,
    dry_run: bool = False,
    runner: CommandRunner = default_runner,
    env_initializer: Any = None,
    release_root_factory: Any = None,
    native_restorer: Any = None,
    wix_path_override: str | None = None,
    inno_path_override: str | None = None,
    emit_text: bool = True,
) -> dict[str, Any]:
    if dry_run:
        return {"dryRun": True, **plan}

    repo_root = Path(plan["repoRoot"])
    profile = plan["packageProfile"]
    required_msi = bool(plan["requiredMsi"])
    msi_compression = plan["msiCompression"]
    max_p = int(plan["maxParallelism"])
    stage_seconds: dict[str, float] = {
        "nativeRestore": 0.0,
        "publish": 0.0,
        "portable": 0.0,
        "zip": 0.0,
        "msi": 0.0,
        "inno": 0.0,
        "checksums": 0.0,
    }

    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(repo_root)

    local_wix = wix_path_override if wix_path_override is not None else None
    if local_wix is None:
        detected = _windows_tools.get_wix_path(repo_root)
        if detected is not None:
            _windows_tools.initialize_windows_tool_env(repo_root)
            local_wix = str(detected)

    code, stdout, stderr = runner(["dotnet", "msbuild", CSPROJ_REL, "-getProperty:Version", "-nologo"], repo_root)
    version = stdout.strip()
    if code != 0 or not version:
        raise PublishWinError(
            f"Could not read <Version> from HandyPlaylistPlayer.App.csproj{_format_command_output(stdout, stderr)}"
        )

    make_root = _harness_env.create_release_root if release_root_factory is None else release_root_factory
    release_root = Path(make_root(repo_root, "win-x64"))
    try:
        portable_dir = release_root / f"{APP_NAME}-{version}-win-x64"
        build_dir = release_root / "win-x64-build"
        zip_path = release_root / f"{APP_NAME}-{version}-win-x64.zip"
        msi_path = release_root / f"{APP_NAME}-{version}-win-x64.msi"
        setup_path = release_root / f"{APP_NAME}-{version}-win-x64-setup.exe"
        native_receipt_path = release_root / "native-dependency.json"

        t0 = time.monotonic()
        lock = json.loads((repo_root / "eng" / "native-dependencies.json").read_text(encoding="utf-8"))
        if lock.get("schemaVersion") != 1:
            raise PublishWinError("Unsupported native dependency lock schema.")
        native_archive = os.environ.get("HANDY_NATIVE_ARCHIVE")
        candidates = [native_archive] if native_archive else []
        restore_fn = _native_dep.restore_native_dependency if native_restorer is None else native_restorer
        restore_fn(
            repo_root,
            lock["win-x64"],
            archive_candidates=candidates,
            evidence_path=str(native_receipt_path),
        )
        stage_seconds["nativeRestore"] = round(time.monotonic() - t0, 3)

        t0 = time.monotonic()
        publish_cmd = [
            "dotnet",
            "publish",
            "src/HandyPlaylistPlayer.App",
            "-c",
            plan["configuration"],
            "-r",
            "win-x64",
            "--self-contained",
            f"-maxcpucount:{max_p}",
            "-p:RestoreDisableParallel=true",
            "-o",
            str(build_dir),
        ]
        if plan["noRestore"]:
            publish_cmd.append("--no-restore")
        code, pub_out, pub_err = runner(publish_cmd, repo_root)
        if code != 0:
            raise PublishWinError(f"Build failed (exit {code}){_format_command_output(pub_out, pub_err)}")
        stage_seconds["publish"] = round(time.monotonic() - t0, 3)

        t0 = time.monotonic()
        shutil.move(str(build_dir), str(portable_dir))
        stage_seconds["portable"] = round(time.monotonic() - t0, 3)

        t0 = time.monotonic()
        create_portable_zip(portable_dir, zip_path)
        stage_seconds["zip"] = round(time.monotonic() - t0, 3)

        wix_cmd = local_wix or shutil.which("wix")
        if wix_cmd:
            t0 = time.monotonic()
            ext_cache = repo_root / ".harness" / "wix"
            _windows_tools.assert_no_reparse_ancestors(ext_cache)
            os.environ["WIX_EXTENSIONS"] = str(ext_cache)
            code, ext_out, ext_err = runner([wix_cmd, "extension", "add", "-g", WIX_EXT], repo_root)
            if code != 0:
                raise PublishWinError(
                    f"WiX UI extension restore failed{_format_command_output(ext_out, ext_err)}"
                )
            code, wix_out, wix_err = runner(
                [
                    wix_cmd,
                    "build",
                    "installer-win.wxs",
                    "-arch",
                    "x64",
                    "-ext",
                    WIX_EXT,
                    "-ct",
                    str(max_p),
                    "-d",
                    f"Version={version}",
                    "-d",
                    f"CabCompression={msi_compression}",
                    "-d",
                    f"SourceDir={portable_dir}",
                    "-o",
                    str(msi_path),
                ],
                repo_root,
            )
            if code != 0 or not msi_path.is_file():
                raise PublishWinError(
                    f"MSI build failed (wix build returned {code}){_format_command_output(wix_out, wix_err)}"
                )
            stage_seconds["msi"] = round(time.monotonic() - t0, 3)
        elif required_msi:
            raise PublishWinError(
                f"WiX not found and MSI is required (PackageProfile={profile}, RequireMsi={required_msi}). "
                "Restore with eng/restore_tools.py."
            )

        inno_status = "skipped-profile"
        if profile == "Candidate":
            if emit_text:
                print("Skipping setup.exe (Candidate profile omits the optional Inno Setup installer).")
        else:
            inno_status = "unavailable"
            iscc = inno_path_override if inno_path_override is not None else find_inno_compiler()
            if iscc:
                t0 = time.monotonic()
                code, iscc_out, iscc_err = runner(
                    [iscc, "/Q", f"/DAppVersion={version}", f"/DSourceDir={portable_dir}", f"/O{release_root}", "installer-win.iss"],
                    repo_root,
                )
                if code != 0 or not setup_path.is_file():
                    raise PublishWinError(
                        f"Inno Setup build failed (iscc returned {code}){_format_command_output(iscc_out, iscc_err)}"
                    )
                inno_status = "built"
                stage_seconds["inno"] = round(time.monotonic() - t0, 3)

        t0 = time.monotonic()
        checksum_lines: list[str] = []
        for required_artifact in (zip_path, native_receipt_path):
            if not required_artifact.is_file():
                raise PublishWinError(f"Required artifact missing for checksum generation: {required_artifact}")
            checksum_lines.append(f"{_sha256_file(required_artifact)}  {required_artifact.name}")
        for optional_artifact in (msi_path, setup_path):
            if optional_artifact.is_file():
                checksum_lines.append(f"{_sha256_file(optional_artifact)}  {optional_artifact.name}")
        checksum_path = release_root / "SHA256SUMS-win-x64.txt"
        checksum_path.write_text("\n".join(checksum_lines) + "\n", encoding="ascii", newline="\n")
        stage_seconds["checksums"] = round(time.monotonic() - t0, 3)

        result = {
            "schemaVersion": 1,
            "packageProfile": profile,
            "requiredMsi": required_msi,
            "innoStatus": inno_status,
            "msiCompression": msi_compression,
            "stageSeconds": stage_seconds,
        }
        if emit_text:
            print(f"HANDY_PACKAGE_RESULT {json.dumps(result, separators=(',', ':'))}")
        return {**result, "version": version, "releaseRoot": str(release_root), "checksumPath": str(checksum_path)}
    finally:
        if emit_text:
            print(
                "Cleanup checkpoint: prior releases/caches retained; "
                f"failed-run evidence retained on errors. Output: {release_root}"
            )


def _parse_profile_arg(value: str) -> str:
    try:
        return _normalize_package_profile(value)
    except PublishWinError as exc:
        raise argparse.ArgumentTypeError(str(exc)) from None


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Publish HandyPlayer for Windows x64.")
    parser.add_argument("--configuration", default="Release", help="Build configuration (default: Release).")
    parser.add_argument("--package-profile", type=_parse_profile_arg, default="Full")
    parser.add_argument("--require-msi", action="store_true", help="Fail if WiX is missing.")
    parser.add_argument("--no-restore", action="store_true", help="Pass --no-restore to dotnet publish.")
    parser.add_argument("--max-parallelism", type=int, default=2, help="Max CPU count / CAB threads (1..64).")
    parser.add_argument("--dry-run", action="store_true", help="Print plan without building or creating output.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        plan = plan_publish_win(
            repo_root=REPO_ROOT,
            configuration=args.configuration,
            package_profile=args.package_profile,
            require_msi=args.require_msi,
            no_restore=args.no_restore,
            max_parallelism=args.max_parallelism,
        )
        result = run_publish_win(plan, dry_run=args.dry_run, emit_text=not args.json)
    except (
        OSError,
        ValueError,
        PublishWinError,
        _harness_env.HarnessEnvError,
        _windows_tools.WindowsToolsError,
        _native_dep.NativeDependencyError,
    ) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    if args.json or args.dry_run:
        print(json.dumps(result, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
