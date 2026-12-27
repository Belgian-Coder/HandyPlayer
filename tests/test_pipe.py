"""Offline unit tests for Unix IPC pipe-directory budgets and owner guards (migrated from tests/Pipe.Tests.ps1)."""

from __future__ import annotations

import importlib.util
import os
import shutil
import stat
import sys
import tempfile
import unittest
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path
from types import ModuleType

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


harness_env = _load("harness_env.py", "handy_harness_env")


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
    raw = tempfile.mkdtemp(prefix="handy-pipe-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


def _create_dir_link(link_path: Path, target_path: Path) -> None:
    if os.name == "nt":
        import _winapi

        _winapi.CreateJunction(str(target_path), str(link_path))
    else:
        link_path.symlink_to(target_path, target_is_directory=True)


def _remove_dir_link(link_path: Path) -> None:
    if os.name == "nt":
        os.rmdir(link_path)
    else:
        link_path.unlink()


class PipeDirectoryTests(unittest.TestCase):
    def test_long_checkout_selects_stable_isolated_fallback(self) -> None:
        primary = "/Users/tiebird/Projects/HandyPlayer"
        checkout = f"{primary}/.wt/release-osx-arm64"
        selected = harness_env.select_pipe_directory(checkout, primary, "macos", "arm64")

        self.assertIsNotNone(selected.fingerprint)
        assert selected.fingerprint is not None
        self.assertEqual(len(selected.fingerprint), 64)
        self.assertLessEqual(len(selected.path.encode("utf-8")) + 47, 103)
        self.assertEqual(selected.path, harness_env.select_pipe_directory(checkout, primary, "macos", "arm64").path)

        variants = (
            harness_env.select_pipe_directory(f"{primary}/.wt/another-task", primary, "macos", "arm64"),
            harness_env.select_pipe_directory(checkout, primary, "linux", "arm64"),
            harness_env.select_pipe_directory(checkout, primary, "macos", "x64"),
        )
        for variant in variants:
            self.assertNotEqual(variant.path, selected.path)

    def test_exact_byte_boundary_utf8_and_project_root_limit(self) -> None:
        boundary = harness_env.select_pipe_directory("/" + ("a" * 42), "/p", "macos", "arm64")
        self.assertIsNone(boundary.fingerprint)
        self.assertEqual(len(boundary.path.encode("utf-8")) + 47, 103)

        unicode_sel = harness_env.select_pipe_directory("/" + ("é" * 22), "/p", "macos", "arm64")
        self.assertIsNotNone(unicode_sel.fingerprint)
        self.assertLessEqual(len(unicode_sel.path.encode("utf-8")) + 47, 103)

        with self.assertRaisesRegex(harness_env.HarnessEnvError, "shorter native project root"):
            harness_env.select_pipe_directory(
                "/Users/tiebird/Projects/HandyPlayer/.wt/release-osx-arm64",
                "/" + ("b" * 80),
                "macos",
                "arm64",
            )

    def test_initialize_owner_marker_collision_unknown_and_link_guards(self) -> None:
        primary = "/Users/tiebird/Projects/HandyPlayer"
        checkout = f"{primary}/.wt/release-osx-arm64"
        selected = harness_env.select_pipe_directory(checkout, primary, "macos", "arm64")
        assert selected.fingerprint is not None

        with _temp_dir() as fixture:
            owned_dir = fixture / "sockets"
            owned = harness_env.PipeSelection(path=str(owned_dir), fingerprint=selected.fingerprint)

            created = harness_env.initialize_pipe_directory(owned)
            self.assertEqual(created, str(owned_dir))
            marker = owned_dir / ".owner"
            self.assertEqual(marker.read_text(encoding="utf-8"), selected.fingerprint)

            # Re-initializing with the exact same owner is idempotent.
            self.assertEqual(harness_env.initialize_pipe_directory(owned), str(owned_dir))
            self.assertEqual(marker.read_text(encoding="utf-8"), selected.fingerprint)

            # Different owner must fail without overwriting the original marker.
            other_owner = harness_env.PipeSelection(path=str(owned_dir), fingerprint="f" * 64)
            with self.assertRaisesRegex(harness_env.HarnessEnvError, "another checkout/platform/architecture"):
                harness_env.initialize_pipe_directory(other_owner)
            self.assertEqual(marker.read_text(encoding="utf-8"), selected.fingerprint)

            # Unknown existing directory without an owner marker must be preserved.
            unknown_dir = fixture / "unknown"
            unknown_dir.mkdir(parents=True)
            unknown = harness_env.PipeSelection(path=str(unknown_dir), fingerprint=selected.fingerprint)
            with self.assertRaisesRegex(harness_env.HarnessEnvError, "Unknown existing test socket namespace"):
                harness_env.initialize_pipe_directory(unknown)
            self.assertFalse((unknown_dir / ".owner").exists())

            # Link/junction ancestor must be refused without creating child directories in target.
            link = fixture / "linked"
            _create_dir_link(link, owned_dir)
            try:
                unsafe = harness_env.PipeSelection(path=str(link / "unsafe"), fingerprint=selected.fingerprint)
                with self.assertRaisesRegex(harness_env.HarnessEnvError, "link/junction"):
                    harness_env.initialize_pipe_directory(unsafe)
                self.assertFalse((owned_dir / "unsafe").exists())
            finally:
                _remove_dir_link(link)


if __name__ == "__main__":
    unittest.main()
