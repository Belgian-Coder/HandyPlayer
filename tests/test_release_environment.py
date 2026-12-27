"""Offline unit tests for release environment identity and loader overrides (tests/ReleaseEnvironment.Tests.ps1)."""

from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import shutil
import stat
import sys
import tempfile
import unittest
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path
from types import ModuleType, SimpleNamespace
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent


def _load(rel_path: str, module_name: str) -> ModuleType:
    existing = sys.modules.get(module_name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(module_name, REPO_ROOT / rel_path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


release = _load("eng/release.py", "test_eng_release")

LOADER_NAMES = (
    "LD_LIBRARY_PATH",
    "LD_PRELOAD",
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


def _onexc_remove_readonly(func: object, path: str, exc: BaseException) -> None:
    if isinstance(exc, PermissionError):
        try:
            os.chmod(path, stat.S_IWRITE | stat.S_IREAD)
        except OSError:
            pass
        if callable(func):
            func(path)
            return
    raise exc


@contextmanager
def _temp_dir() -> Iterator[Path]:
    raw = tempfile.mkdtemp(prefix="handy-rel-env-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


def _sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _write_fake_app(fake_bin: Path, name: str, output: str) -> Path:
    if os.name == "nt":
        path = fake_bin / f"{name}.cmd"
        flag = "--version" if name == "dotnet" else "--prefix"
        body = f'@echo off\r\nif "%1"=="{flag}" echo {output}\r\nexit /b 0\r\n'
        path.write_bytes(body.encode("ascii"))
        return path
    path = fake_bin / name
    path.write_text(f"#!/bin/sh\necho '{output}'\n", encoding="ascii", newline="\n")
    os.chmod(path, 0o755)
    return path


class ReleaseEnvironmentTests(unittest.TestCase):
    def test_windows_macos_linux_identities_and_loader_overrides(self) -> None:
        with _temp_dir() as fixture:
            fake_bin = fixture / "bin"
            fake_bin.mkdir()
            _write_fake_app(fake_bin, "dotnet", "11.0.100")

            clean_loader_env = dict.fromkeys(LOADER_NAMES, "")
            new_path = f"{fake_bin}{os.pathsep}{os.environ.get('PATH', '')}"
            with mock.patch.dict(os.environ, {**clean_loader_env, "PATH": new_path}, clear=False):
                # Windows records actual DLL hash and reviewed pin/lock metadata.
                win_root = fixture / "windows"
                win_rel = "src/HandyPlaylistPlayer.Media.Mpv/runtimes/win-x64/native/libmpv-2.dll"
                win_native = win_root / win_rel
                win_native.parent.mkdir(parents=True)
                win_native.write_bytes(b"reviewed-fixture-libmpv-dll")
                win_sha = _sha256_file(win_native)
                win_lock = {
                    "schemaVersion": 1,
                    "win-x64": {
                        "name": "libmpv",
                        "version": "fixture-2026.11",
                        "dllFileName": "libmpv-2.dll",
                        "dllSha256": win_sha,
                        "dllBytes": win_native.stat().st_size,
                        "destination": win_rel,
                    },
                }
                win_lock_path = win_root / "eng" / "native-dependencies.json"
                win_lock_path.parent.mkdir(parents=True)
                win_lock_path.write_text(json.dumps(win_lock, indent=2) + "\n", encoding="utf-8", newline="\n")

                win_id = release.get_release_environment_identity(
                    win_root,
                    "win-x64",
                    native_platform="win",
                    native_arch="x64",
                    process_arch="x64",
                )
                self.assertEqual(win_id["schemaVersion"], 2)
                self.assertEqual(win_id["validationRuntime"], "offline-unit-headless-ui")
                self.assertEqual(win_id["nativeMedia"], "not-exercised")
                self.assertEqual(win_id["dotnetSdkVersion"], "11.0.100")
                self.assertEqual(win_id["packagingNativeInput"]["version"], "fixture-2026.11")
                self.assertEqual(win_id["packagingNativeInput"]["sha256"], win_sha)
                self.assertEqual(win_id["packagingNativeInput"]["lockFileSha256"], _sha256_file(win_lock_path))
                self.assertTrue(release.get_release_environment_fingerprint(win_id))

                _write_fake_app(fake_bin, "dotnet", "11.0.101")
                changed_sdk_id = release.get_release_environment_identity(
                    win_root,
                    "win-x64",
                    native_platform="win",
                    native_arch="x64",
                    process_arch="x64",
                )
                with self.assertRaisesRegex(release.ReleaseError, "Native environment identity changed"):
                    release.assert_release_environment_matches(win_id, changed_sdk_id, "after validation")
                _write_fake_app(fake_bin, "dotnet", "11.0.100")

                # macOS prefers Homebrew file over RID copy and resolves symlink to canonical Cellar target.
                mac_root = fixture / "mac-homebrew"
                mac_runtime = mac_root / "src/HandyPlaylistPlayer.Media.Mpv/runtimes/osx-arm64/native/libmpv.2.dylib"
                mac_runtime.parent.mkdir(parents=True)
                mac_runtime.write_bytes(b"repo-rid-libmpv-different-content")
                brew_prefix = mac_root / "homebrew"
                brew_link = brew_prefix / "lib" / "libmpv.2.dylib"
                brew_target = brew_prefix / "Cellar" / "mpv" / "0.42.1" / "lib" / "libmpv.2.dylib"
                brew_link.parent.mkdir(parents=True)
                brew_target.parent.mkdir(parents=True)
                brew_target.write_bytes(b"homebrew-cellar-libmpv-selected")
                _write_fake_app(fake_bin, "brew", str(brew_prefix))

                real_symlink_created = False
                try:
                    brew_link.symlink_to(brew_target)
                    real_symlink_created = True
                except OSError:
                    brew_link.write_bytes(b"symlink-placeholder")

                def _mac_identity() -> dict[str, object]:
                    if real_symlink_created:
                        return release.get_release_environment_identity(
                            mac_root,
                            "osx-arm64",
                            native_platform="osx",
                            native_arch="arm64",
                            process_arch="arm64",
                        )
                    orig_lstat = Path.lstat
                    orig_readlink = os.readlink

                    def fake_lstat(self_path: Path) -> object:
                        if self_path == brew_link:
                            return SimpleNamespace(st_mode=stat.S_IFLNK | 0o777, st_file_attributes=0)
                        return orig_lstat(self_path)

                    def fake_readlink(path: os.PathLike[str] | str) -> str:
                        if Path(path) == brew_link:
                            return str(brew_target)
                        return orig_readlink(path)

                    with (
                        mock.patch.object(Path, "lstat", fake_lstat),
                        mock.patch.object(os, "readlink", fake_readlink),
                    ):
                        return release.get_release_environment_identity(
                            mac_root,
                            "osx-arm64",
                            native_platform="osx",
                            native_arch="arm64",
                            process_arch="arm64",
                        )

                mac_id = _mac_identity()
                brew_sha = _sha256_file(brew_target)
                self.assertEqual(mac_id["packagingNativeInput"]["kind"], "homebrew-mpv")
                self.assertEqual(mac_id["packagingNativeInput"]["path"], str(brew_target.resolve()))
                self.assertEqual(mac_id["packagingNativeInput"]["sha256"], brew_sha)
                self.assertNotEqual(mac_id["packagingNativeInput"]["sha256"], _sha256_file(mac_runtime))

                brew_target.write_bytes(b"mutated-homebrew-libmpv-after-validation")
                changed_mac_id = _mac_identity()
                with self.assertRaisesRegex(release.ReleaseError, "Native environment identity changed"):
                    release.assert_release_environment_matches(mac_id, changed_mac_id, "before packaging")

                brew_target.write_bytes(b"homebrew-cellar-libmpv-selected")
                restored_mac_id = _mac_identity()
                release.assert_release_environment_matches(mac_id, restored_mac_id, "for unchanged reuse")

                # macOS falls back to RID copy when Homebrew prefix lacks libmpv.
                mac_fb_root = fixture / "mac-rid-fallback"
                mac_fb_runtime = mac_fb_root / "src/HandyPlaylistPlayer.Media.Mpv/runtimes/osx-arm64/native/libmpv.2.dylib"
                mac_fb_runtime.parent.mkdir(parents=True)
                mac_fb_runtime.write_bytes(b"repo-fallback-libmpv")
                empty_brew = mac_fb_root / "homebrew-empty"
                empty_brew.mkdir()
                _write_fake_app(fake_bin, "brew", str(empty_brew))
                mac_fb_id = release.get_release_environment_identity(
                    mac_fb_root,
                    "osx-arm64",
                    native_platform="osx",
                    native_arch="arm64",
                    process_arch="arm64",
                )
                self.assertEqual(mac_fb_id["packagingNativeInput"]["kind"], "repository-runtime")
                self.assertEqual(mac_fb_id["packagingNativeInput"]["sha256"], _sha256_file(mac_fb_runtime))

                # Linux binds concrete RID library.
                linux_root = fixture / "linux"
                linux_native = linux_root / "src/HandyPlaylistPlayer.Media.Mpv/runtimes/linux-x64/native/libmpv.so.2"
                linux_native.parent.mkdir(parents=True)
                linux_native.write_bytes(b"linux-rid-libmpv")
                linux_id = release.get_release_environment_identity(
                    linux_root,
                    "linux-x64",
                    native_platform="linux",
                    native_arch="x64",
                    process_arch="x64",
                )
                self.assertEqual(linux_id["packagingNativeInput"]["kind"], "repository-runtime")
                self.assertEqual(linux_id["packagingNativeInput"]["sha256"], _sha256_file(linux_native))

                # Linux and macOS loader overrides must all be rejected.
                for override in ("LD_LIBRARY_PATH", "LD_PRELOAD"):
                    with self.subTest(override=override):
                        with mock.patch.dict(os.environ, {override: "fixture-override"}, clear=False):
                            with self.assertRaisesRegex(release.ReleaseError, f"{override}.*unset"):
                                release.get_release_environment_identity(
                                    linux_root,
                                    "linux-x64",
                                    native_platform="linux",
                                    native_arch="x64",
                                    process_arch="x64",
                                )

                for override in (
                    "DYLD_LIBRARY_PATH",
                    "DYLD_FALLBACK_LIBRARY_PATH",
                    "DYLD_INSERT_LIBRARIES",
                    "DYLD_FRAMEWORK_PATH",
                    "DYLD_FALLBACK_FRAMEWORK_PATH",
                    "DYLD_ROOT_PATH",
                    "DYLD_VERSIONED_LIBRARY_PATH",
                    "DYLD_VERSIONED_FRAMEWORK_PATH",
                    "DYLD_IMAGE_SUFFIX",
                ):
                    with self.subTest(override=override):
                        with mock.patch.dict(os.environ, {override: "fixture-override"}, clear=False):
                            with self.assertRaisesRegex(release.ReleaseError, f"{override}.*unset"):
                                release.get_release_environment_identity(
                                    mac_fb_root,
                                    "osx-arm64",
                                    native_platform="osx",
                                    native_arch="arm64",
                                    process_arch="arm64",
                                )


if __name__ == "__main__":
    unittest.main()
