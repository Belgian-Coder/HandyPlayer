#!/usr/bin/env python3
"""Publish HandyPlayer for macOS ARM64 (.app bundle, ad-hoc signed, ZIP, and DMG)."""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from collections import deque
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent
APP_NAME = "HandyPlayer"
RID = "osx-arm64"
CSPROJ_REL = "src/HandyPlaylistPlayer.App/HandyPlaylistPlayer.App.csproj"
ICON_CANDIDATES = (
    "images/h2-winegold-2a-balanced-minimal.png",
    "src/HandyPlaylistPlayer.App/Assets/app-icon.png",
    "Assets/app-icon.png",
)
ICON_SIZES = (
    (16, "icon_16x16.png"),
    (32, "icon_16x16@2x.png"),
    (32, "icon_32x32.png"),
    (64, "icon_32x32@2x.png"),
    (128, "icon_128x128.png"),
    (256, "icon_128x128@2x.png"),
    (256, "icon_256x256.png"),
    (512, "icon_256x256@2x.png"),
    (512, "icon_512x512.png"),
    (1024, "icon_512x512@2x.png"),
)

CommandRunner = Callable[[Sequence[str], Path], tuple[int, str, str]]


class PublishMacError(Exception):
    """Raised when macOS publishing fails."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise PublishMacError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_harness_env = _load_module("handy_harness_env", REPO_ROOT / "harness_env.py")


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
        )
    except OSError as exc:
        raise PublishMacError(f"Could not execute '{command[0]}': {exc}") from None
    return result.returncode, result.stdout, result.stderr


def read_csproj_version(csproj_path: Path) -> str:
    try:
        tree = ET.parse(csproj_path)
        for elem in tree.getroot().iter():
            if elem.tag.split("}", 1)[-1] == "Version" and elem.text and elem.text.strip():
                return elem.text.strip()
    except (OSError, ET.ParseError):
        pass
    match = re.search(r"<Version>([^<]+)</Version>", csproj_path.read_text(encoding="utf-8"))
    if match:
        return match.group(1).strip()
    raise PublishMacError(f"Could not read <Version> from {csproj_path}")


def render_info_plist(version: str) -> str:
    return (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        '<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" '
        '"http://www.apple.com/DTDs/PropertyList-1.0.dtd">\n'
        '<plist version="1.0">\n'
        "<dict>\n"
        "    <key>CFBundleName</key>\n    <string>HandyPlayer</string>\n"
        "    <key>CFBundleDisplayName</key>\n    <string>Handy Player</string>\n"
        "    <key>CFBundleIdentifier</key>\n    <string>com.handyplayer.app</string>\n"
        f"    <key>CFBundleVersion</key>\n    <string>{version}</string>\n"
        f"    <key>CFBundleShortVersionString</key>\n    <string>{version}</string>\n"
        "    <key>CFBundleExecutable</key>\n    <string>HandyPlayer</string>\n"
        "    <key>CFBundlePackageType</key>\n    <string>APPL</string>\n"
        "    <key>CFBundleSignature</key>\n    <string>????</string>\n"
        "    <key>CFBundleIconFile</key>\n    <string>app-icon</string>\n"
        "    <key>LSMinimumSystemVersion</key>\n    <string>12.0</string>\n"
        "    <key>NSHighResolutionCapable</key>\n    <true/>\n"
        "    <key>NSHumanReadableCopyright</key>\n    <string>HandyPlayer</string>\n"
        "</dict>\n"
        "</plist>\n"
    )


def _is_homebrew_dep(dep: str, brew_prefix: str) -> bool:
    prefixes = (
        f"{brew_prefix}/",
        "/opt/homebrew/",
        "/usr/local/Cellar/",
        "/usr/local/opt/",
        "/usr/local/lib/",
    )
    return any(dep.startswith(prefix) for prefix in prefixes)


def _parse_otool_deps(stdout: str, skip_first_line: bool = False) -> list[str]:
    lines = stdout.splitlines()
    if skip_first_line and lines:
        lines = lines[1:]
    deps: list[str] = []
    for line in lines:
        cleaned = line.strip()
        if not cleaned:
            continue
        cleaned = re.sub(r" \(compatibility version.*", "", cleaned)
        deps.append(cleaned)
    return deps


def plan_publish_mac(
    *,
    repo_root: Path = REPO_ROOT,
    configuration: str = "Release",
    prebuilt_dir: str | None = None,
    no_restore: bool = False,
    max_parallelism: int = 2,
) -> dict[str, Any]:
    if not (1 <= max_parallelism <= 64):
        raise PublishMacError("max_parallelism must be between 1 and 64.")
    version = read_csproj_version(repo_root / CSPROJ_REL)
    return {
        "repoRoot": str(repo_root),
        "rid": RID,
        "configuration": configuration,
        "version": version,
        "archiveName": f"{APP_NAME}-{version}-mac-arm64",
        "prebuiltDir": prebuilt_dir,
        "noRestore": no_restore,
        "maxParallelism": max_parallelism,
    }


def _find_brew_prefix(runner: CommandRunner, cwd: Path) -> str:
    for brew in ("brew", "/opt/homebrew/bin/brew"):
        try:
            code, stdout, _ = runner([brew, "--prefix"], cwd)
        except PublishMacError:
            continue
        if code == 0 and stdout.strip():
            return stdout.strip().splitlines()[0]
    return ""


def _bundle_libmpv(macos_dir: Path, brew_prefix: str, runner: CommandRunner, cwd: Path) -> int:
    root_lib = Path(brew_prefix) / "lib" / "libmpv.2.dylib"
    if not brew_prefix or not root_lib.is_file():
        raise PublishMacError("Homebrew libmpv not found. Install it with: brew install mpv")

    queue: deque[Path] = deque([root_lib])
    done: set[str] = set()
    bundled = 0
    while queue:
        src = queue.popleft()
        name = src.name
        if name in done:
            continue
        done.add(name)
        dest = macos_dir / name
        shutil.copyfile(src, dest)
        os.chmod(dest, 0o644)
        bundled += 1

        code, _, _ = runner(["install_name_tool", "-id", f"@executable_path/{name}", str(dest)], cwd)
        if code != 0:
            raise PublishMacError(f"naming {name} failed")
        code, stdout, _ = runner(["otool", "-L", str(dest)], cwd)
        if code != 0:
            raise PublishMacError(f"otool -L failed for {name}")
        for dep in _parse_otool_deps(stdout, skip_first_line=True):
            if _is_homebrew_dep(dep, brew_prefix):
                dep_name = Path(dep).name
                code, _, _ = runner(
                    ["install_name_tool", "-change", dep, f"@executable_path/{dep_name}", str(dest)],
                    cwd,
                )
                if code != 0:
                    raise PublishMacError(f"{name} still needs {dep}")
                dep_path = Path(dep)
                if dep_name not in done and dep_path.is_file():
                    queue.append(dep_path)
    return bundled


def _is_mach_o(path: Path, runner: CommandRunner, cwd: Path) -> bool:
    code, stdout, _ = runner(["file", "-b", str(path)], cwd)
    return code == 0 and stdout.startswith("Mach-O")


def _verify_and_sign_bundle(macos_dir: Path, runner: CommandRunner, cwd: Path) -> None:
    entries = [p for p in macos_dir.iterdir() if p.is_file()]
    for entry in entries:
        if not _is_mach_o(entry, runner, cwd):
            continue
        code, id_out, _ = runner(["otool", "-D", str(entry)], cwd)
        own_ids = {line.strip() for line in id_out.splitlines() if line.strip() and not line.strip().endswith(":")} if code == 0 else set()
        code, deps_out, _ = runner(["otool", "-L", str(entry)], cwd)
        if code != 0:
            raise PublishMacError(f"otool -L failed for {entry.name}")
        for line in deps_out.splitlines():
            if not line[:1].isspace():
                continue
            dep = re.sub(r" \(compatibility version.*", "", line.strip())
            if dep in own_ids or dep.startswith(("/usr/lib/", "/System/")):
                continue
            if dep.startswith("@") and (macos_dir / Path(dep).name).is_file():
                continue
            if Path(dep).name == entry.name:
                continue
            raise PublishMacError(f"{entry.name} needs {dep}, which is not in the app")

    mach_o_others = [p for p in entries if p.name != APP_NAME and _is_mach_o(p, runner, cwd)]
    for entry in mach_o_others:
        code, _, _ = runner(["codesign", "--force", "--sign", "-", str(entry)], cwd)
        if code != 0:
            raise PublishMacError(f"codesign failed for {entry.name}")

    with tempfile.TemporaryDirectory() as tmp:
        staged_apphost = Path(tmp) / APP_NAME
        shutil.copy2(macos_dir / APP_NAME, staged_apphost)
        code, _, _ = runner(
            ["codesign", "--force", "--sign", "-", "--identifier", "com.handyplayer.app", str(staged_apphost)],
            cwd,
        )
        if code != 0:
            raise PublishMacError("apphost codesign failed")
        code, _, _ = runner(["codesign", "--verify", "--strict", str(staged_apphost)], cwd)
        if code != 0:
            raise PublishMacError("apphost signature verification failed")
        shutil.copy2(staged_apphost, macos_dir / APP_NAME)

    for entry in mach_o_others:
        code, _, _ = runner(["codesign", "--verify", "--strict", str(entry)], cwd)
        if code != 0:
            raise PublishMacError(f"invalid signature: {entry.name}")


def run_publish_mac(
    plan: dict[str, Any],
    *,
    dry_run: bool = False,
    runner: CommandRunner = default_runner,
    env_initializer: Any = None,
    release_root_factory: Any = None,
    symlink_fn: Callable[[Path, str], None] | None = None,
) -> dict[str, Any]:
    if dry_run:
        return {"dryRun": True, **plan}

    repo_root = Path(plan["repoRoot"])
    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(repo_root)
    make_root = _harness_env.create_release_root if release_root_factory is None else release_root_factory
    release_root = Path(make_root(repo_root, RID))

    prebuilt = plan["prebuiltDir"]
    publish_dir = Path(prebuilt) if prebuilt else release_root / RID
    keep_publish_dir = bool(prebuilt)
    app_bundle = release_root / f"{APP_NAME}.app"
    macos_dir = app_bundle / "Contents" / "MacOS"
    resources_dir = app_bundle / "Contents" / "Resources"

    if not prebuilt:
        cmd = [
            "dotnet",
            "publish",
            "src/HandyPlaylistPlayer.App",
            "-c",
            plan["configuration"],
            "-r",
            RID,
            "--self-contained",
            f"-maxcpucount:{plan['maxParallelism']}",
            "-p:RestoreDisableParallel=true",
            "-o",
            str(publish_dir),
        ]
        if plan["noRestore"]:
            cmd.append("--no-restore")
        code, _, _ = runner(cmd, repo_root)
        if code != 0:
            raise PublishMacError(f"dotnet publish failed (exit {code})")

    macos_dir.mkdir(parents=True, exist_ok=True)
    resources_dir.mkdir(parents=True, exist_ok=True)
    shutil.copytree(publish_dir, macos_dir, dirs_exist_ok=True)
    apphost = macos_dir / APP_NAME
    if not apphost.is_file():
        raise PublishMacError(f"{APP_NAME} is missing from the publish output")
    os.chmod(apphost, 0o755)
    if not (macos_dir / f"{APP_NAME}.dll").is_file():
        raise PublishMacError(f"{APP_NAME}.dll is missing from the publish output")
    createdump = macos_dir / "createdump"
    if createdump.is_file():
        os.chmod(createdump, 0o755)

    brew_prefix = _find_brew_prefix(runner, repo_root)
    bundled = _bundle_libmpv(macos_dir, brew_prefix, runner, repo_root)
    _verify_and_sign_bundle(macos_dir, runner, repo_root)

    icon_png = next((repo_root / cand for cand in ICON_CANDIDATES if (repo_root / cand).is_file()), None)
    if icon_png is not None:
        with tempfile.TemporaryDirectory() as tmp:
            iconset = Path(tmp) / "app-icon.iconset"
            iconset.mkdir()
            for size, filename in ICON_SIZES:
                runner(["sips", "-z", str(size), str(size), str(icon_png), "--out", str(iconset / filename)], repo_root)
            code, _, _ = runner(
                ["iconutil", "-c", "icns", str(iconset), "-o", str(resources_dir / "app-icon.icns")],
                repo_root,
            )
            if code != 0:
                raise PublishMacError("creating the icon failed")

    (app_bundle / "Contents" / "Info.plist").write_text(render_info_plist(plan["version"]), encoding="utf-8", newline="\n")

    archive_name = plan["archiveName"]
    zip_name = f"{archive_name}.zip"
    zip_path = release_root / zip_name
    code, _, _ = runner(["zip", "-r", "-y", zip_name, f"{APP_NAME}.app"], release_root)
    if code != 0 or not zip_path.is_file():
        raise PublishMacError("ZIP creation failed")

    dmg_path = release_root / f"{archive_name}.dmg"
    dmg_staging = release_root / "dmg-staging"
    dmg_staging.mkdir(exist_ok=True)
    shutil.copytree(app_bundle, dmg_staging / f"{APP_NAME}.app", symlinks=True)
    make_symlink = (lambda link, target: link.symlink_to(target)) if symlink_fn is None else symlink_fn
    make_symlink(dmg_staging / "Applications", "/Applications")
    code, _, _ = runner(
        ["hdiutil", "create", "-volname", APP_NAME, "-srcfolder", str(dmg_staging), "-ov", "-format", "UDZO", str(dmg_path)],
        repo_root,
    )
    shutil.rmtree(dmg_staging, ignore_errors=True)
    if code != 0 or not dmg_path.is_file():
        raise PublishMacError("DMG creation failed")

    if not keep_publish_dir and publish_dir.exists():
        shutil.rmtree(publish_dir, ignore_errors=True)

    return {
        "version": plan["version"],
        "releaseRoot": str(release_root),
        "appBundle": str(app_bundle),
        "zipPath": str(zip_path),
        "dmgPath": str(dmg_path),
        "bundledLibraries": bundled,
    }


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Publish HandyPlayer for macOS ARM64.")
    parser.add_argument("positional_config", nargs="?", help="Optional positional configuration (matches .sh).")
    parser.add_argument("--configuration", help="Build configuration (default: Release).")
    parser.add_argument("--prebuilt-dir", help="Optional prebuilt publish directory.")
    parser.add_argument("--no-restore", action="store_true", help="Pass --no-restore to dotnet publish.")
    parser.add_argument("--max-parallelism", type=int, default=None, help="MSBuild max CPU count (1..64).")
    parser.add_argument("--dry-run", action="store_true", help="Print plan without building or creating output.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    config = args.configuration or args.positional_config or "Release"
    prebuilt = args.prebuilt_dir if args.prebuilt_dir is not None else os.environ.get("PREBUILT_DIR")
    no_restore = bool(args.no_restore or os.environ.get("HANDY_NO_RESTORE") == "1")
    try:
        max_parallelism = (
            _harness_env.parse_max_parallelism(os.environ.get("HANDY_MAX_PARALLELISM"))
            if args.max_parallelism is None
            else args.max_parallelism
        )
        plan = plan_publish_mac(
            repo_root=REPO_ROOT,
            configuration=config,
            prebuilt_dir=prebuilt,
            no_restore=no_restore,
            max_parallelism=max_parallelism,
        )
        result = run_publish_mac(plan, dry_run=args.dry_run)
    except (OSError, ValueError, PublishMacError, _harness_env.HarnessEnvError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    if args.json or args.dry_run:
        print(json.dumps(result, indent=2, ensure_ascii=False))
    else:
        print(f"Portable:  {result['zipPath']}")
        print(f"Installer: {result['dmgPath']}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
