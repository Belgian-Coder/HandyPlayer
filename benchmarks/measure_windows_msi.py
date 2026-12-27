#!/usr/bin/env python3
"""Compare WiX CAB compression levels against the same already-published Windows portable files."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import socket
import subprocess
import sys
import time
import uuid
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
WIX_EXT = "WixToolset.UI.wixext/6.0.2"
VALID_LEVELS = ("high", "medium", "low", "mszip")

CommandRunner = Callable[[Sequence[str], Path], tuple[int, str, str]]


class MsiBenchmarkError(Exception):
    """Raised when MSI compression benchmarking fails validation or execution."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise MsiBenchmarkError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_project_root = _load_module("handy_eng_project_root", REPO_ROOT / "eng" / "project_root.py")
_harness_env = _load_module("handy_harness_env", REPO_ROOT / "harness_env.py")
_native_dep = _load_module("handy_eng_native_dependency", REPO_ROOT / "eng" / "native_dependency.py")
_windows_tools = _load_module("handy_eng_windows_tools", REPO_ROOT / "eng" / "windows_tools.py")
_verifier = _load_module("handy_eng_verify_windows_package", REPO_ROOT / "eng" / "verify_windows_package.py")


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
        raise MsiBenchmarkError(f"Could not execute '{command[0]}': {exc}") from None
    return result.returncode, result.stdout, result.stderr


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(65536):
            digest.update(chunk)
    return digest.hexdigest()


def assert_benchmark_inputs(directory: Path, expected_hash: str, expected_count: int) -> None:
    current = _verifier.list_tree_files(directory)
    if len(current) != expected_count or _verifier.compute_portable_manifest_hash(current) != expected_hash:
        raise MsiBenchmarkError("Portable input file set or bytes changed during measurement.")


def assert_benchmark_verification(verification: dict[str, Any], expected_hash: str, expected_count: int) -> None:
    manifest = verification.get("portableManifest") or {}
    if (
        verification.get("result") != "passed"
        or manifest.get("fileCount") != expected_count
        or manifest.get("sha256") != expected_hash
    ):
        raise MsiBenchmarkError("MSI verification does not match the initial portable input manifest.")


def plan_msi_benchmark(
    *,
    portable_directory: str,
    levels: Sequence[str] = ("high", "medium"),
    max_parallelism: int = 2,
    repo_root: Path = REPO_ROOT,
) -> dict[str, Any]:
    if not (1 <= len(levels) <= 4) or any(level not in VALID_LEVELS for level in levels):
        raise MsiBenchmarkError(f"Levels must be 1..4 values from {VALID_LEVELS}.")
    if not (1 <= max_parallelism <= 64):
        raise MsiBenchmarkError("max_parallelism must be between 1 and 64.")
    if not _project_root.is_fully_qualified_path(portable_directory):
        raise MsiBenchmarkError("PortableDirectory must be an absolute path.")
    portable = Path(os.path.abspath(portable_directory))
    _native_dep.assert_native_no_link(portable)
    if not (portable / "HandyPlayer.exe").is_file():
        raise MsiBenchmarkError("PortableDirectory must contain an already-published HandyPlayer.exe.")
    wxs_path = repo_root / "installer-win.wxs"
    source = wxs_path.read_text(encoding="utf-8")
    if source.count('CompressionLevel="$(var.CabCompression)"') != 1:
        raise MsiBenchmarkError('Expected the canonical CabCompression-controlled MediaTemplate.')
    return {
        "repoRoot": str(repo_root),
        "portableDirectory": str(portable),
        "levels": list(levels),
        "maxParallelism": max_parallelism,
        "wixExtension": WIX_EXT,
        "outputParent": str(repo_root / ".harness" / "msi-profile"),
    }


def run_msi_benchmark(
    plan: dict[str, Any],
    *,
    dry_run: bool = False,
    runner: CommandRunner = default_runner,
    env_initializer: Any = None,
    output_root_factory: Any = None,
    wix_path_override: str | None = None,
    verifier: Any = None,
) -> dict[str, Any]:
    if dry_run:
        return {"dryRun": True, **plan}

    repo_root = Path(plan["repoRoot"])
    portable = Path(plan["portableDirectory"])
    init_env = _harness_env.initialize_harness_env if env_initializer is None else env_initializer
    init_env(repo_root)

    if wix_path_override is not None:
        wix = wix_path_override
    else:
        detected = _windows_tools.initialize_windows_tool_env(repo_root)
        wix = str(detected)

    make_out = (
        (lambda root, path: _harness_env.assert_and_prepare_output_root(root, path))
        if output_root_factory is None
        else output_root_factory
    )
    output = Path(make_out(repo_root, repo_root / ".harness" / "msi-profile" / uuid.uuid4().hex))
    inputs = _verifier.list_tree_files(portable)
    input_manifest_hash = _verifier.compute_portable_manifest_hash(inputs)
    (output / "inputs.json").write_text(
        json.dumps([{"path": f["path"], "bytes": f["bytes"], "sha256": f["sha256"]} for f in inputs], indent=2) + "\n",
        encoding="utf-8",
        newline="\n",
    )

    source = (repo_root / "installer-win.wxs").read_text(encoding="utf-8")
    code, version_out, _ = runner(
        ["dotnet", "msbuild", "src/HandyPlaylistPlayer.App/HandyPlaylistPlayer.App.csproj", "-getProperty:Version", "-nologo"],
        repo_root,
    )
    version = version_out.strip()
    if code != 0 or not version:
        raise MsiBenchmarkError("Could not evaluate application version.")

    code, ext_out, ext_err = runner([wix, "extension", "add", "-g", WIX_EXT], repo_root)
    (output / "extension.log").write_text(ext_out + ext_err, encoding="utf-8", newline="\n")
    if code != 0:
        raise MsiBenchmarkError("Pinned UI extension restore failed; see extension.log.")

    verify_fn = _verifier.verify_windows_package if verifier is None else verifier
    measurements: list[dict[str, Any]] = []
    for level in plan["levels"]:
        assert_benchmark_inputs(portable, input_manifest_hash, len(inputs))
        directory = output / level
        directory.mkdir(exist_ok=False)
        wxs = directory / "installer-win.wxs"
        wxs.write_text(source, encoding="utf-8", newline="\n")
        msi = directory / f"HandyPlayer-{version}-win-x64.msi"

        t0 = time.monotonic()
        code, build_out, build_err = runner(
            [
                wix,
                "build",
                str(wxs),
                "-arch",
                "x64",
                "-ext",
                WIX_EXT,
                "-ct",
                str(plan["maxParallelism"]),
                "-d",
                f"Version={version}",
                "-d",
                f"CabCompression={level}",
                "-d",
                f"SourceDir={portable}",
                "-o",
                str(msi),
            ],
            repo_root,
        )
        build_seconds = time.monotonic() - t0
        (directory / "build.log").write_text(build_out + build_err, encoding="utf-8", newline="\n")
        if code != 0:
            raise MsiBenchmarkError(f"MSI {level} build failed; see {directory / 'build.log'}.")

        code, val_out, val_err = runner([wix, "msi", "validate", str(msi)], repo_root)
        (directory / "validate.log").write_text(val_out + val_err, encoding="utf-8", newline="\n")
        if code != 0:
            raise MsiBenchmarkError(f"MSI {level} ICE validation failed; see {directory / 'validate.log'}.")

        verification = verify_fn(
            msi=str(msi),
            portable_directory=str(portable),
            output_directory=str(directory / "verification"),
            project_root=repo_root,
        )
        assert_benchmark_verification(verification, input_manifest_hash, len(inputs))
        assert_benchmark_inputs(portable, input_manifest_hash, len(inputs))
        measurements.append(
            {
                "compression": level,
                "buildSeconds": round(build_seconds, 3),
                "size": msi.stat().st_size,
                "sha256": _sha256_file(msi),
                "iceValidationPassed": True,
                "payloadVerified": True,
            }
        )

    assert_benchmark_inputs(portable, input_manifest_hash, len(inputs))
    _, sha_out, _ = runner(["git", "rev-parse", "HEAD"], repo_root)
    _, wix_ver_out, _ = runner([wix, "--version"], repo_root)
    summary = {
        "sourceSha": sha_out.strip(),
        "host": socket.gethostname(),
        "wixVersion": wix_ver_out.strip(),
        "jobs": plan["maxParallelism"],
        "portableDirectory": str(portable),
        "inputManifestSha256": input_manifest_hash,
        "inputFileCount": len(inputs),
        "measurements": measurements,
        "outputDirectory": str(output),
    }
    (output / "measurements.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8", newline="\n")
    return summary


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Benchmark WiX CAB compression levels against a portable build.")
    parser.add_argument("--portable-directory", required=True, help="Qualified portable directory containing HandyPlayer.exe.")
    parser.add_argument(
        "--levels",
        nargs="+",
        choices=VALID_LEVELS,
        default=["high", "medium"],
        help="CAB compression levels to measure (1..4).",
    )
    parser.add_argument("--max-parallelism", type=int, default=2, help="CAB compression threads (1..64).")
    parser.add_argument("--dry-run", action="store_true", help="Validate inputs without running WiX or writing.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output (default).")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        plan = plan_msi_benchmark(
            portable_directory=args.portable_directory,
            levels=args.levels,
            max_parallelism=args.max_parallelism,
            repo_root=REPO_ROOT,
        )
        result = run_msi_benchmark(plan, dry_run=args.dry_run)
    except (
        OSError,
        ValueError,
        MsiBenchmarkError,
        _harness_env.HarnessEnvError,
        _windows_tools.WindowsToolsError,
        _native_dep.NativeDependencyError,
        _verifier.PackageVerificationError,
    ) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    print(json.dumps(result, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
