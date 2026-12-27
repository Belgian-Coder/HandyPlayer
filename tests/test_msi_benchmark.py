"""Offline unit tests for MSI compression benchmark guards (migrated from tests/MsiBenchmark.Tests.ps1)."""

from __future__ import annotations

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
from types import ModuleType
from typing import Any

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


verify_pkg = _load("eng/verify_windows_package.py", "handy_eng_verify_windows_package")
measure_msi = _load("benchmarks/measure_windows_msi.py", "test_measure_windows_msi")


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
    raw = tempfile.mkdtemp(prefix="handy-msi-bench-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


class MsiBenchmarkTests(unittest.TestCase):
    def test_input_guards_reject_add_rename_and_same_size_bytes(self) -> None:
        with _temp_dir() as fixture:
            for change in ("add", "rename", "same-size-bytes"):
                with self.subTest(change=change):
                    directory = fixture / change
                    directory.mkdir()
                    exe_file = directory / "HandyPlayer.exe"
                    exe_file.write_text("original", encoding="utf-8", newline="\n")

                    initial = verify_pkg.list_tree_files(directory)
                    initial_hash = verify_pkg.compute_portable_manifest_hash(initial)
                    measure_msi.assert_benchmark_inputs(directory, initial_hash, len(initial))
                    first = {
                        "result": "passed",
                        "portableManifest": {"sha256": initial_hash, "fileCount": len(initial)},
                    }
                    measure_msi.assert_benchmark_verification(first, initial_hash, len(initial))

                    if change == "add":
                        (directory / "new-file.dat").write_text("added between variants", encoding="utf-8")
                    elif change == "rename":
                        exe_file.rename(directory / "Renamed.exe")
                    else:
                        exe_file.write_text("modified", encoding="utf-8", newline="\n")
                        self.assertEqual(exe_file.stat().st_size, len("original"))

                    with self.assertRaisesRegex(measure_msi.MsiBenchmarkError, "file set or bytes changed"):
                        measure_msi.assert_benchmark_inputs(directory, initial_hash, len(initial))

                    later = verify_pkg.list_tree_files(directory)
                    second = {
                        "result": "passed",
                        "portableManifest": {
                            "sha256": verify_pkg.compute_portable_manifest_hash(later),
                            "fileCount": len(later),
                        },
                    }
                    with self.assertRaisesRegex(measure_msi.MsiBenchmarkError, "initial portable input manifest"):
                        measure_msi.assert_benchmark_verification(second, initial_hash, len(initial))

    def test_entry_point_compares_unchanged_inputs_and_rejects_mid_run_mutation(self) -> None:
        with _temp_dir() as fixture:
            entry_root = fixture / "entry"
            entry_root.mkdir()
            shutil.copy2(REPO_ROOT / "installer-win.wxs", entry_root / "installer-win.wxs")

            for mutate in (False, True):
                with self.subTest(mutate=mutate):
                    portable = fixture / f"entry-portable-{mutate}"
                    portable.mkdir()
                    (portable / "HandyPlayer.exe").write_text("original", encoding="utf-8", newline="\n")

                    last_output = entry_root / ".harness" / "msi-profile" / f"run-{mutate}"
                    last_output.mkdir(parents=True)

                    def fake_runner(
                        cmd: list[str],
                        _cwd: Path,
                        *,
                        do_mutate: bool = mutate,
                    ) -> tuple[int, str, str]:
                        if cmd[:2] == ["dotnet", "msbuild"]:
                            return 0, "1.1.1\n", ""
                        if cmd[0] == "mock-wix" and cmd[1] == "extension":
                            return 0, "", ""
                        if cmd[0] == "mock-wix" and cmd[1] == "build":
                            destination = Path(cmd[cmd.index("-o") + 1])
                            destination.write_text("mock MSI", encoding="utf-8", newline="\n")
                            if do_mutate and "CabCompression=medium" in cmd:
                                source_arg = next(arg for arg in cmd if arg.startswith("SourceDir="))
                                (Path(source_arg[len("SourceDir=") :]) / "added-between-variants.dat").write_text(
                                    "added",
                                    encoding="utf-8",
                                )
                            return 0, "", ""
                        if cmd[0] == "mock-wix" and cmd[:3] == ["mock-wix", "msi", "validate"]:
                            return 0, "", ""
                        if cmd[:2] == ["git", "rev-parse"]:
                            return 0, "a" * 40 + "\n", ""
                        if cmd == ["mock-wix", "--version"]:
                            return 0, "6.0.2\n", ""
                        return 1, "", f"unexpected: {cmd}"

                    def fake_verifier(
                        *,
                        msi: str,
                        portable_directory: str,
                        output_directory: str,
                        project_root: Path,
                    ) -> dict[str, Any]:
                        del msi, project_root
                        files = verify_pkg.list_tree_files(Path(portable_directory))
                        out_dir = Path(output_directory)
                        out_dir.mkdir(parents=True, exist_ok=True)
                        report = {
                            "result": "passed",
                            "portableManifest": {
                                "sha256": verify_pkg.compute_portable_manifest_hash(files),
                                "fileCount": len(files),
                            },
                        }
                        (out_dir / "verification.json").write_text(
                            json.dumps(report, indent=2) + "\n",
                            encoding="utf-8",
                            newline="\n",
                        )
                        return report

                    plan = measure_msi.plan_msi_benchmark(
                        portable_directory=str(portable),
                        levels=("high", "medium"),
                        repo_root=entry_root,
                    )
                    if mutate:
                        with self.assertRaisesRegex(measure_msi.MsiBenchmarkError, "initial portable input manifest"):
                            measure_msi.run_msi_benchmark(
                                plan,
                                runner=fake_runner,
                                env_initializer=lambda _r: None,
                                output_root_factory=lambda _r, _p, out=last_output: out,
                                wix_path_override="mock-wix",
                                verifier=fake_verifier,
                            )
                        self.assertFalse((last_output / "measurements.json").exists())
                    else:
                        measure_msi.run_msi_benchmark(
                            plan,
                            runner=fake_runner,
                            env_initializer=lambda _r: None,
                            output_root_factory=lambda _r, _p, out=last_output: out,
                            wix_path_override="mock-wix",
                            verifier=fake_verifier,
                        )
                        report = json.loads((last_output / "measurements.json").read_text(encoding="utf-8"))
                        self.assertEqual(len(report["measurements"]), 2)
                        self.assertEqual(report["inputFileCount"], 1)


if __name__ == "__main__":
    unittest.main()
