#!/usr/bin/env python3
"""Unified cross-platform HandyPlayer harness environment, cache, and pipe-directory helper."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import platform
import re
import shlex
import sys
import uuid
from collections.abc import Mapping, Sequence
from dataclasses import asdict, dataclass
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent
UNIX_SOCKET_LIMIT_BYTES = 103
MTP_PIPE_SUFFIX_BYTES = 47  # "/" + "MONITORTOHOST_" + 32 hex chars
MAX_PIPE_DIR_BYTES = UNIX_SOCKET_LIMIT_BYTES - MTP_PIPE_SUFFIX_BYTES  # 56
VALID_RIDS = ("win-x64", "linux-x64", "osx-arm64")


class HarnessEnvError(Exception):
    """Raised when harness environment, pipe directory, or output-root checks fail."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise HarnessEnvError(f"Could not load helper module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_project_root = _load_module("handy_eng_project_root", REPO_ROOT / "eng" / "project_root.py")


@dataclass(frozen=True)
class PipeSelection:
    path: str
    fingerprint: str | None


@dataclass(frozen=True)
class HarnessEnvPlan:
    checkout_root: str
    primary_root: str
    platform: str
    architecture: str
    max_parallelism: int
    env: dict[str, str]
    directories: list[str]
    pipe_selection: PipeSelection | None


def detect_platform(sys_platform: str | None = None) -> str:
    value = (sys_platform or sys.platform).lower()
    if value.startswith("win"):
        return "windows"
    if value == "darwin":
        return "macos"
    if value.startswith("linux"):
        return "linux"
    raise HarnessEnvError(f"Unsupported build host platform: {value}")


def detect_architecture(machine: str | None = None) -> str:
    value = (machine or platform.machine()).lower()
    if value in ("x86_64", "amd64", "x64"):
        return "x64"
    if value in ("arm64", "aarch64"):
        return "arm64"
    raise HarnessEnvError(f"Unsupported build host architecture: {value}")


def parse_max_parallelism(raw: str | int | None) -> int:
    text = "2" if raw is None or str(raw) == "" else str(raw)
    if not text.isdigit():
        raise HarnessEnvError("HANDY_MAX_PARALLELISM must be 1..64.")
    value = int(text)
    if not (1 <= value <= 64):
        raise HarnessEnvError("HANDY_MAX_PARALLELISM must be 1..64.")
    return value


def _join_native(base: str, *parts: str, platform_name: str) -> str:
    sep = "\\" if platform_name == "windows" else "/"
    cleaned = base.rstrip("/\\")
    joined = sep.join([cleaned, *(p.strip("/\\").replace("/" if sep == "\\" else "\\", sep) for p in parts)])
    return joined


def _has_normalized_unix_segments(path_text: str) -> bool:
    if not path_text.startswith("/"):
        return False
    check = path_text if path_text.endswith("/") else f"{path_text}/"
    return "/../" not in check and "/./" not in check and "//" not in check


def select_pipe_directory(
    checkout_root: str,
    primary_root: str,
    platform_name: str,
    architecture: str,
    explicit_pipe_dir: str | None = None,
) -> PipeSelection:
    if platform_name == "windows":
        raise HarnessEnvError("Unix pipe directories apply only to macOS and Linux.")
    checkout_clean = checkout_root.rstrip("/")
    primary_clean = primary_root.rstrip("/")
    local = f"{checkout_clean}/.harness/tmp"
    if len(local.encode("utf-8")) + MTP_PIPE_SUFFIX_BYTES <= UNIX_SOCKET_LIMIT_BYTES:
        selection = PipeSelection(path=local, fingerprint=None)
    else:
        identity = f"{checkout_clean}|{platform_name}|{architecture}".encode()
        fingerprint = hashlib.sha256(identity).hexdigest()
        short = f"{primary_clean}/.harness/i/{fingerprint[:8]}"
        if len(short.encode("utf-8")) + MTP_PIPE_SUFFIX_BYTES > UNIX_SOCKET_LIMIT_BYTES:
            raise HarnessEnvError(
                "Project root is too long for Unix test sockets; use a shorter native project root."
            )
        selection = PipeSelection(path=short, fingerprint=fingerprint)

    if explicit_pipe_dir and explicit_pipe_dir != selection.path:
        if not explicit_pipe_dir.startswith(f"{checkout_clean}/"):
            raise HarnessEnvError("Explicit test pipe directory must be checkout-local or match the owned fallback.")
        if len(explicit_pipe_dir.encode("utf-8")) + MTP_PIPE_SUFFIX_BYTES > UNIX_SOCKET_LIMIT_BYTES:
            raise HarnessEnvError("Explicit test pipe directory exceeds the Unix socket byte limit.")
        if not _has_normalized_unix_segments(explicit_pipe_dir):
            raise HarnessEnvError("Explicit test pipe directory must use a normalized path.")
        selection = PipeSelection(path=explicit_pipe_dir, fingerprint=None)
    return selection


def initialize_pipe_directory(selection: PipeSelection, dry_run: bool = False) -> str:
    try:
        _project_root.assert_project_state_directory(selection.path)
    except _project_root.InvalidProjectRoot as exc:
        raise HarnessEnvError(f"Test sockets must not use a link/junction: {exc}") from None

    pipe_path = Path(selection.path)
    directory_existed = pipe_path.exists()
    if selection.fingerprint:
        marker = pipe_path / ".owner"
        try:
            marker_info = marker.lstat()
        except FileNotFoundError:
            marker_info = None
        except OSError as exc:
            raise HarnessEnvError(f"Could not inspect test socket owner marker: {exc}") from None

        if marker_info is not None:
            if _project_root.is_reparse_or_link(marker_info):
                raise HarnessEnvError(f"Test socket owner marker must not be a link: {marker}")
            existing = marker.read_text(encoding="utf-8")
            if existing != selection.fingerprint:
                raise HarnessEnvError(
                    "Test socket namespace belongs to another checkout/platform/architecture; preserved."
                )
        elif directory_existed:
            raise HarnessEnvError("Unknown existing test socket namespace has no owner marker; preserved.")

        if not dry_run:
            pipe_path.mkdir(parents=True, exist_ok=True)
            if marker_info is None:
                with marker.open("x", encoding="ascii", newline="\n") as handle:
                    handle.write(selection.fingerprint)
    elif not dry_run:
        pipe_path.mkdir(parents=True, exist_ok=True)
    return selection.path


def plan_harness_env(
    checkout_root: str | Path | None = None,
    *,
    primary_root: str | Path | None = None,
    platform_name: str | None = None,
    architecture: str | None = None,
    environ: Mapping[str, str] | None = None,
    git_runner: Any = None,
) -> HarnessEnvPlan:
    source_env = os.environ if environ is None else environ
    plat = detect_platform() if platform_name is None else platform_name
    arch = detect_architecture() if architecture is None else architecture
    checkout_str = str(REPO_ROOT if checkout_root is None else checkout_root)
    max_parallelism = parse_max_parallelism(source_env.get("HANDY_MAX_PARALLELISM"))

    if primary_root is None:
        runner = _project_root.default_git_runner if git_runner is None else git_runner
        try:
            primary_str = _project_root.get_cache_project_root(
                checkout_str,
                hint=source_env.get("BUILD_RELEASE_PROJECT_ROOT", ""),
                runner=runner,
            )
        except _project_root.InvalidProjectRoot as exc:
            raise HarnessEnvError(str(exc)) from None
    else:
        primary_str = str(primary_root)

    scope = f"{plat}-{arch}"
    cache_base = _join_native(primary_str, ".harness-cache", scope, platform_name=plat)
    state_base = _join_native(checkout_str, ".harness", platform_name=plat)
    nuget_packages = _join_native(cache_base, "packages", platform_name=plat)
    nuget_scratch = _join_native(cache_base, "scratch", platform_name=plat)
    nuget_http = _join_native(cache_base, "http", platform_name=plat)
    dotnet_home = _join_native(state_base, "dotnet", platform_name=plat)
    nuget_plugins = _join_native(state_base, "nuget-plugins", platform_name=plat)
    tmp_dir = _join_native(state_base, "tmp", platform_name=plat)

    env_map: dict[str, str] = {
        "NUGET_PACKAGES": nuget_packages,
        "NUGET_SCRATCH": nuget_scratch,
        "NUGET_HTTP_CACHE_PATH": nuget_http,
        "DOTNET_CLI_HOME": dotnet_home,
        "NUGET_PLUGINS_CACHE_PATH": nuget_plugins,
        "TEMP": tmp_dir,
        "TMP": tmp_dir,
        "TMPDIR": tmp_dir,
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_NOLOGO": "1",
        "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "false",
        "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
    }
    directories = [nuget_packages, nuget_scratch, dotnet_home, nuget_http, nuget_plugins, tmp_dir]

    pipe_selection: PipeSelection | None = None
    if plat != "windows":
        pipe_selection = select_pipe_directory(
            checkout_str,
            primary_str,
            plat,
            arch,
            explicit_pipe_dir=source_env.get("TESTINGPLATFORM_PIPE_DIRECTORY"),
        )
        env_map["TESTINGPLATFORM_PIPE_DIRECTORY"] = pipe_selection.path

    return HarnessEnvPlan(
        checkout_root=checkout_str,
        primary_root=primary_str,
        platform=plat,
        architecture=arch,
        max_parallelism=max_parallelism,
        env=env_map,
        directories=directories,
        pipe_selection=pipe_selection,
    )


def apply_harness_env(
    plan: HarnessEnvPlan,
    *,
    dry_run: bool = False,
    mutate_environ: bool = True,
) -> dict[str, str]:
    for directory in plan.directories:
        try:
            _project_root.assert_project_state_directory(directory)
        except _project_root.InvalidProjectRoot as exc:
            raise HarnessEnvError(str(exc)) from None

    if not dry_run:
        for directory in plan.directories:
            Path(directory).mkdir(parents=True, exist_ok=True)
    if plan.pipe_selection is not None:
        initialize_pipe_directory(plan.pipe_selection, dry_run=dry_run)
    if mutate_environ and not dry_run:
        os.environ.update(plan.env)
    return dict(plan.env)


def initialize_harness_env(
    checkout_root: str | Path | None = None,
    *,
    dry_run: bool = False,
    mutate_environ: bool = True,
    environ: Mapping[str, str] | None = None,
    git_runner: Any = None,
) -> HarnessEnvPlan:
    plan = plan_harness_env(checkout_root=checkout_root, environ=environ, git_runner=git_runner)
    apply_harness_env(plan, dry_run=dry_run, mutate_environ=mutate_environ)
    return plan


def assert_and_prepare_output_root(
    checkout_root: str | Path,
    output_directory: str | Path,
    *,
    allow_existing: bool = False,
    dry_run: bool = False,
    git_runner: Any = None,
) -> Path:
    raw = str(output_directory)
    if not _project_root.is_fully_qualified_path(raw):
        raise HarnessEnvError("Output directory must be an absolute path inside this checkout.")
    _, tail = os.path.splitdrive(raw)
    raw_parts = [part for part in re.split(r"[\\/]", tail) if part != ""]
    if any(part in (".", "..") for part in raw_parts):
        raise HarnessEnvError("Output directory must use a normalized path.")
    checkout_full = Path(os.path.abspath(str(checkout_root)))
    output_full = Path(os.path.abspath(raw))
    checkout_prefix = str(checkout_full).rstrip("\\/") + os.sep
    output_text = str(output_full)
    matches = (
        output_text.casefold().startswith(checkout_prefix.casefold())
        if os.name == "nt"
        else output_text.startswith(checkout_prefix)
    )
    if not matches:
        raise HarnessEnvError("Output directory must stay inside this checkout.")

    runner = _project_root.default_git_runner if git_runner is None else git_runner
    code, _, _ = runner(checkout_full, ("check-ignore", "--quiet", "--", str(output_full)))
    if code != 0:
        raise HarnessEnvError("Output directory must be Git-ignored.")

    rel_parts = output_text[len(checkout_prefix) :].split(os.sep)
    parent = checkout_full
    for part in rel_parts:
        if part in ("", ".", ".."):
            raise HarnessEnvError("Output directory must use a normalized path.")
        parent = parent / part
        try:
            info = parent.lstat()
        except FileNotFoundError:
            continue
        if _project_root.is_reparse_or_link(info):
            raise HarnessEnvError(f"Output must not use a link/junction: {parent}")

    if output_full.exists():
        if allow_existing and output_full.is_dir():
            return output_full
        raise HarnessEnvError(f"Output already exists; retain it and select a fresh path: {output_full}")
    if not dry_run:
        output_full.parent.mkdir(parents=True, exist_ok=True)
        output_full.mkdir(exist_ok=False)
    return output_full


def create_release_root(
    checkout_root: str | Path,
    rid: str,
    *,
    explicit_output: str | None = None,
    dry_run: bool = False,
    git_runner: Any = None,
) -> Path:
    if rid not in VALID_RIDS:
        raise HarnessEnvError(f"Unsupported RID: {rid}")
    override = os.environ.get("HANDY_RELEASE_OUTPUT") if explicit_output is None else explicit_output
    if override:
        return assert_and_prepare_output_root(
            checkout_root,
            override,
            allow_existing=False,
            dry_run=dry_run,
            git_runner=git_runner,
        )
    parent = Path(os.path.abspath(str(checkout_root)))
    for part in ("publish", "releases", rid):
        parent = parent / part
        try:
            info = parent.lstat()
        except FileNotFoundError:
            info = None
        if info is not None and _project_root.is_reparse_or_link(info):
            raise HarnessEnvError(f"Release output must not use a link/junction: {parent}")
        if not dry_run:
            parent.mkdir(parents=True, exist_ok=True)
    output = parent / uuid.uuid4().hex
    if not dry_run:
        output.mkdir(exist_ok=False)
    return output


def _format_exports(env_map: Mapping[str, str], fmt: str) -> str:
    if fmt == "sh":
        return "\n".join(f"export {k}={shlex.quote(v)}" for k, v in env_map.items())
    if fmt == "ps1":
        return "\n".join(f"$env:{k} = '{v.replace(chr(39), chr(39) * 2)}'" for k, v in env_map.items())
    return "\n".join(f"{k}={v}" for k, v in env_map.items())


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Initialize or inspect the HandyPlayer cross-platform harness environment.",
    )
    parser.add_argument("--checkout", default=str(REPO_ROOT), help="Checkout root (defaults to repository root).")
    parser.add_argument("--dry-run", action="store_true", help="Plan and validate without creating directories.")
    parser.add_argument("--json", action="store_true", help="Emit machine-readable JSON output.")
    parser.add_argument(
        "--print-format",
        choices=("env", "sh", "ps1", "json"),
        default="env",
        help="Output format for computed environment variables.",
    )
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        plan = plan_harness_env(args.checkout)
        apply_harness_env(plan, dry_run=args.dry_run, mutate_environ=False)
    except HarnessEnvError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    if args.json or args.print_format == "json":
        payload = asdict(plan)
        payload["dryRun"] = args.dry_run
        print(json.dumps(payload, indent=2, ensure_ascii=False))
    else:
        print(_format_exports(plan.env, args.print_format))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
