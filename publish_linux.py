#!/usr/bin/env python3
"""Publish HandyPlayer for Linux x64 (portable tar.gz, .deb package, and optional AppImage)."""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tarfile
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent
APP_NAME = "HandyPlayer"
RID = "linux-x64"
CSPROJ_REL = "src/HandyPlaylistPlayer.App/HandyPlaylistPlayer.App.csproj"
ICON_REL = "images/h2-winegold-2a-balanced-minimal.png"

INSTALL_SCRIPT = """#!/bin/bash
# Optional installer — copies to /opt and creates desktop/launcher entries
# Run without arguments for user install, or with sudo for system-wide install
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_NAME="HandyPlayer"

if [ "$(id -u)" -eq 0 ]; then
    INSTALL_DIR="/opt/$APP_NAME"
    DESKTOP_DIR="/usr/share/applications"
    BIN_LINK="/usr/local/bin/$APP_NAME"
else
    INSTALL_DIR="$HOME/.local/opt/$APP_NAME"
    DESKTOP_DIR="$HOME/.local/share/applications"
    BIN_LINK="$HOME/.local/bin/$APP_NAME"
    mkdir -p "$HOME/.local/opt" "$DESKTOP_DIR" "$HOME/.local/bin"
fi

echo "Installing $APP_NAME to $INSTALL_DIR..."

if [ "$(cd "$SCRIPT_DIR" && pwd -P)" != "$(cd "$INSTALL_DIR" 2>/dev/null && pwd -P)" ]; then
    rm -rf "$INSTALL_DIR.new"
    cp -R "$SCRIPT_DIR" "$INSTALL_DIR.new"
    rm -f "$INSTALL_DIR.new/install.sh"
    rm -rf "$INSTALL_DIR"
    mv "$INSTALL_DIR.new" "$INSTALL_DIR"
fi
chmod +x "$INSTALL_DIR/$APP_NAME"
ln -sf "$INSTALL_DIR/$APP_NAME" "$BIN_LINK"

ESCAPED_DIR=$(printf '%s' "$INSTALL_DIR" | sed 's/[&|\\\\]/\\\\&/g')
sed -i "s|INSTALL_DIR|$ESCAPED_DIR|g" "$INSTALL_DIR/$APP_NAME.desktop"
cp "$INSTALL_DIR/$APP_NAME.desktop" "$DESKTOP_DIR/$APP_NAME.desktop"

echo "Installed $APP_NAME to $INSTALL_DIR"
"""

APPRUN_SCRIPT = """#!/bin/bash
SELF=$(readlink -f "$0")
HERE=${SELF%/*}
exec "$HERE/usr/bin/HandyPlayer" "$@"
"""

CommandRunner = Callable[[Sequence[str], Path, dict[str, str] | None], tuple[int, str, str]]


class PublishLinuxError(Exception):
    """Raised when Linux publishing fails."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise PublishLinuxError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_harness_env = _load_module("handy_harness_env", REPO_ROOT / "harness_env.py")


def default_runner(command: Sequence[str], cwd: Path, env: dict[str, str] | None = None) -> tuple[int, str, str]:
    merged_env = None if env is None else {**os.environ, **env}
    try:
        result = subprocess.run(
            list(command),
            cwd=str(cwd),
            env=merged_env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
    except OSError as exc:
        raise PublishLinuxError(f"Could not execute '{command[0]}': {exc}") from None
    return result.returncode, result.stdout, result.stderr


def render_desktop_entry(exec_line: str, icon_line: str) -> str:
    return (
        "[Desktop Entry]\n"
        "Type=Application\n"
        "Name=Handy Player\n"
        "Comment=Media player with Handy device synchronization\n"
        f"Exec={exec_line}\n"
        f"Icon={icon_line}\n"
        "Terminal=false\n"
        "Categories=AudioVideo;Player;\n"
        f"StartupWMClass={APP_NAME}\n"
    )


def render_deb_control(version: str, installed_size_kb: int) -> str:
    return (
        "Package: handyplayer\n"
        f"Version: {version}\n"
        "Section: video\n"
        "Priority: optional\n"
        "Architecture: amd64\n"
        f"Installed-Size: {installed_size_kb}\n"
        "Depends: libmpv2\n"
        "Maintainer: HandyPlayer\n"
        "Description: Media player with Handy device synchronization\n"
        " Cross-platform media player for controlling The Handy using\n"
        " Funscript playback with an embedded video player, playlists,\n"
        " auto-pairing, and network share support.\n"
    )


def _directory_size_kb(directory: Path) -> int:
    total = sum(p.stat().st_size for p in directory.rglob("*") if p.is_file() and not p.is_symlink())
    return max(1, (total + 1023) // 1024)


def plan_publish_linux(
    *,
    repo_root: Path = REPO_ROOT,
    configuration: str = "Release",
    no_restore: bool = False,
    max_parallelism: int = 2,
) -> dict[str, Any]:
    if not (1 <= max_parallelism <= 64):
        raise PublishLinuxError("max_parallelism must be between 1 and 64.")
    return {
        "repoRoot": str(repo_root),
        "rid": RID,
        "configuration": configuration,
        "noRestore": no_restore,
        "maxParallelism": max_parallelism,
        "csproj": CSPROJ_REL,
    }


def run_publish_linux(
    plan: dict[str, Any],
    *,
    dry_run: bool = False,
    runner: CommandRunner = default_runner,
    env_initializer: Any = None,
    release_root_factory: Any = None,
    appimagetool_path: str | None = None,
    symlink_fn: Callable[[Path, str], None] | None = None,
) -> dict[str, Any]:
    if dry_run:
        return {"dryRun": True, **plan}

    repo_root = Path(plan["repoRoot"])
    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(repo_root)

    code, stdout, _ = runner(["dotnet", "msbuild", CSPROJ_REL, "-getProperty:Version", "-nologo"], repo_root, None)
    version = "".join(stdout.split())
    if code != 0 or not version:
        raise PublishLinuxError(f"Could not read <Version> from {CSPROJ_REL}")

    make_root = _harness_env.create_release_root if release_root_factory is None else release_root_factory
    release_root = Path(make_root(repo_root, RID))
    portable_dir = release_root / f"{APP_NAME}-{version}-linux-x64"
    publish_dir = release_root / f"{RID}-build"

    publish_cmd = [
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
        publish_cmd.append("--no-restore")
    code, _, _ = runner(publish_cmd, repo_root, None)
    if code != 0:
        raise PublishLinuxError(f"dotnet publish failed (exit {code})")

    portable_dir.mkdir(parents=True, exist_ok=True)
    shutil.copytree(publish_dir, portable_dir, dirs_exist_ok=True)
    os.chmod(portable_dir / APP_NAME, 0o755)
    icon_src = repo_root / ICON_REL
    if icon_src.is_file():
        shutil.copyfile(icon_src, portable_dir / "app-icon.png")

    (portable_dir / f"{APP_NAME}.desktop").write_text(
        render_desktop_entry(f'"INSTALL_DIR/{APP_NAME}"', "INSTALL_DIR/app-icon.png"),
        encoding="utf-8",
        newline="\n",
    )
    install_sh = portable_dir / "install.sh"
    install_sh.write_text(INSTALL_SCRIPT, encoding="utf-8", newline="\n")
    os.chmod(install_sh, 0o755)
    shutil.rmtree(publish_dir, ignore_errors=True)

    tar_path = release_root / f"{APP_NAME}-{version}-linux-x64.tar.gz"
    with tarfile.open(tar_path, "w:gz") as archive:
        archive.add(portable_dir, arcname=portable_dir.name)

    deb_name = f"{APP_NAME.lower()}-{version}-linux-x64"
    # Distinct staging dir avoids colliding with portable_dir on case-insensitive filesystems.
    deb_root = release_root / f"{deb_name}-deb-staging"
    deb_path = release_root / f"{deb_name}.deb"
    (deb_root / "DEBIAN").mkdir(parents=True, exist_ok=True)
    (deb_root / "opt" / APP_NAME).mkdir(parents=True, exist_ok=True)
    (deb_root / "usr" / "share" / "applications").mkdir(parents=True, exist_ok=True)
    (deb_root / "usr" / "share" / "icons" / "hicolor" / "256x256" / "apps").mkdir(parents=True, exist_ok=True)
    (deb_root / "usr" / "bin").mkdir(parents=True, exist_ok=True)
    shutil.copytree(portable_dir, deb_root / "opt" / APP_NAME, dirs_exist_ok=True)
    for unwanted in ("install.sh", f"{APP_NAME}.desktop"):
        (deb_root / "opt" / APP_NAME / unwanted).unlink(missing_ok=True)
    os.chmod(deb_root / "opt" / APP_NAME / APP_NAME, 0o755)
    if icon_src.is_file():
        shutil.copyfile(icon_src, deb_root / "usr" / "share" / "icons" / "hicolor" / "256x256" / "apps" / "handyplayer.png")
    make_symlink = (lambda link, target: link.symlink_to(target)) if symlink_fn is None else symlink_fn
    make_symlink(deb_root / "usr" / "bin" / APP_NAME, f"/opt/{APP_NAME}/{APP_NAME}")
    (deb_root / "usr" / "share" / "applications" / f"{APP_NAME}.desktop").write_text(
        render_desktop_entry(f"/opt/{APP_NAME}/{APP_NAME}", "handyplayer"),
        encoding="utf-8",
        newline="\n",
    )
    (deb_root / "DEBIAN" / "control").write_text(
        render_deb_control(version, _directory_size_kb(deb_root)),
        encoding="utf-8",
        newline="\n",
    )
    code, _, _ = runner(["dpkg-deb", "--build", "--root-owner-group", str(deb_root), str(deb_path)], repo_root, None)
    if code != 0:
        code, _, _ = runner(["dpkg-deb", "--build", str(deb_root), str(deb_path)], repo_root, None)
        if code != 0:
            raise PublishLinuxError(f"dpkg-deb failed (exit {code})")
    shutil.rmtree(deb_root, ignore_errors=True)

    appimage_path = release_root / f"{APP_NAME}-{version}-linux-x64.AppImage"
    tool = appimagetool_path if appimagetool_path is not None else shutil.which("appimagetool")
    appimage_built = False
    if tool:
        appdir = release_root / f"{APP_NAME}.AppDir"
        (appdir / "usr" / "bin").mkdir(parents=True, exist_ok=True)
        (appdir / "usr" / "share" / "icons" / "hicolor" / "256x256" / "apps").mkdir(parents=True, exist_ok=True)
        shutil.copytree(portable_dir, appdir / "usr" / "bin", dirs_exist_ok=True)
        for unwanted in ("install.sh", f"{APP_NAME}.desktop"):
            (appdir / "usr" / "bin" / unwanted).unlink(missing_ok=True)
        os.chmod(appdir / "usr" / "bin" / APP_NAME, 0o755)
        if icon_src.is_file():
            shutil.copyfile(icon_src, appdir / "handyplayer.png")
            shutil.copyfile(icon_src, appdir / "usr" / "share" / "icons" / "hicolor" / "256x256" / "apps" / "handyplayer.png")
        (appdir / f"{APP_NAME}.desktop").write_text(
            render_desktop_entry(APP_NAME, "handyplayer"),
            encoding="utf-8",
            newline="\n",
        )
        apprun = appdir / "AppRun"
        apprun.write_text(APPRUN_SCRIPT, encoding="utf-8", newline="\n")
        os.chmod(apprun, 0o755)
        code, _, _ = runner([tool, str(appdir), str(appimage_path)], repo_root, {"ARCH": "x86_64"})
        shutil.rmtree(appdir, ignore_errors=True)
        if code != 0:
            raise PublishLinuxError(f"appimagetool failed (exit {code})")
        appimage_built = appimage_path.is_file()

    return {
        "version": version,
        "releaseRoot": str(release_root),
        "tarPath": str(tar_path),
        "debPath": str(deb_path),
        "appImagePath": str(appimage_path) if appimage_built else None,
    }


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Publish HandyPlayer for Linux x64.")
    parser.add_argument("positional_config", nargs="?", help="Optional positional configuration (matches .sh).")
    parser.add_argument("--configuration", help="Build configuration (default: Release).")
    parser.add_argument("--no-restore", action="store_true", help="Pass --no-restore to dotnet publish.")
    parser.add_argument("--max-parallelism", type=int, default=None, help="MSBuild max CPU count (1..64).")
    parser.add_argument("--dry-run", action="store_true", help="Print plan without building or creating output.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    config = args.configuration or args.positional_config or "Release"
    no_restore = bool(args.no_restore or os.environ.get("HANDY_NO_RESTORE") == "1")
    try:
        max_parallelism = (
            _harness_env.parse_max_parallelism(os.environ.get("HANDY_MAX_PARALLELISM"))
            if args.max_parallelism is None
            else args.max_parallelism
        )
        plan = plan_publish_linux(
            repo_root=REPO_ROOT,
            configuration=config,
            no_restore=no_restore,
            max_parallelism=max_parallelism,
        )
        result = run_publish_linux(plan, dry_run=args.dry_run)
    except (OSError, ValueError, PublishLinuxError, _harness_env.HarnessEnvError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    if args.json or args.dry_run:
        print(json.dumps(result, indent=2, ensure_ascii=False))
    else:
        print(f"Portable:  {result['tarPath']}")
        print(f"Installer: {result['debPath']}")
        if result["appImagePath"]:
            print(f"AppImage:  {result['appImagePath']}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
