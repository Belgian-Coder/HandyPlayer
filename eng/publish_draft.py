#!/usr/bin/env python3
"""Draft-only GitHub release asset uploader with exact SHA-256 and identity checks."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import time
import uuid
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
ALLOWED_REPOSITORY = "Belgian-Coder/HandyPlayer"
ALLOWED_TARGETS = ("win-x64", "osx-arm64", "linux-x64")
SHA40_RE = re.compile(r"^[0-9a-fA-F]{40}$")
SHA64_RE = re.compile(r"^[0-9a-fA-F]{64}$")
SAFE_ASSET_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*$")
DIGEST_RE = re.compile(r"^sha256:([0-9a-fA-F]{64})$")

GhRunner = Callable[[Sequence[str]], tuple[int, str, str]]


class PublishDraftError(Exception):
    """Raised when draft-only upload validation or GitHub checks fail."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise PublishDraftError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_project_root = _load_module("handy_eng_project_root", REPO_ROOT / "eng" / "project_root.py")


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def assert_draft_no_link(path: str | Path) -> None:
    cursor = Path(os.path.abspath(str(path)))
    while True:
        try:
            info = cursor.lstat()
        except FileNotFoundError:
            info = None
        except OSError as exc:
            raise PublishDraftError(f"Cannot inspect draft path '{cursor}': {exc}") from None
        if info is not None and _project_root.is_reparse_or_link(info):
            raise PublishDraftError(f"Symbolic links and reparse points are not allowed in draft paths: {cursor}")
        if cursor == cursor.parent:
            break
        cursor = cursor.parent


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(65536):
            digest.update(chunk)
    return digest.hexdigest()


def write_draft_text(path: Path, text: str) -> None:
    assert_draft_no_link(path)
    data = text.encode("utf-8")
    expected_hash = _sha256_bytes(data)
    if path.exists():
        if not path.is_file() or _sha256_file(path) != expected_hash:
            raise PublishDraftError(f"Existing request file '{path.name}' differs; refusing to overwrite.")
        return
    with path.open("xb") as handle:
        handle.write(data)


def default_gh_runner(arguments: Sequence[str]) -> tuple[int, str, str]:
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
    except OSError:
        raise PublishDraftError("GitHub CLI could not execute.") from None
    return result.returncode, result.stdout, result.stderr


def _invoke_gh(arguments: Sequence[str], runner: GhRunner) -> str:
    code, stdout, _ = runner(arguments)
    if code != 0:
        first = arguments[0] if len(arguments) > 0 else ""
        second = arguments[1] if len(arguments) > 1 else ""
        raise PublishDraftError(f"GitHub CLI failed (exit {code}) during {first} {second}.")
    return stdout


def _get_gh_json(endpoint: str, *, paginate: bool = False, runner: GhRunner = default_gh_runner) -> Any:
    args = ["api", "--hostname", "github.com", "--method", "GET", endpoint]
    if paginate:
        args.extend(["--paginate", "--slurp"])
    raw = _invoke_gh(args, runner)
    try:
        return json.loads(raw)
    except ValueError:
        raise PublishDraftError(f"GitHub API returned invalid JSON for {endpoint}.") from None


def get_draft_release(repository: str, tag: str, runner: GhRunner = default_gh_runner) -> dict[str, Any] | None:
    pages = _get_gh_json(f"repos/{repository}/releases?per_page=100", paginate=True, runner=runner)
    found: list[dict[str, Any]] = []
    for page in pages:
        for release in page:
            if release.get("tag_name") == tag:
                found.append(release)
    if len(found) > 1:
        raise PublishDraftError(f"Multiple releases use {tag}; refusing ambiguity.")
    return found[0] if found else None


def assert_draft_tag(repository: str, tag: str, source_sha: str, runner: GhRunner = default_gh_runner) -> None:
    refs = _get_gh_json(f"repos/{repository}/git/matching-refs/tags/{tag}", runner=runner)
    for ref in refs:
        if ref.get("ref") == f"refs/tags/{tag}":
            obj = ref.get("object") or {}
            if obj.get("type") != "commit" or obj.get("sha") != source_sha:
                raise PublishDraftError(f"Existing tag {tag} does not point directly to source commit {source_sha}.")


def assert_draft_release(
    release: dict[str, Any] | None,
    repository: str,
    tag: str,
    source_sha: str,
    runner: GhRunner = default_gh_runner,
) -> None:
    if release is None:
        raise PublishDraftError(f"Draft release {tag} was not found.")
    if release.get("draft") is not True:
        raise PublishDraftError(f"Release {tag} is not a draft; refusing to change it.")
    if release.get("tag_name") != tag or release.get("target_commitish") != source_sha:
        raise PublishDraftError(f"Release {tag} does not target the exact source commit {source_sha}.")
    html_url = str(release.get("html_url", ""))
    if not html_url.startswith(f"https://github.com/{repository}/releases/"):
        raise PublishDraftError("GitHub returned an unexpected release URL.")
    assert_draft_tag(repository, tag, source_sha, runner=runner)


def assert_draft_assets(
    release: dict[str, Any],
    expected: Sequence[dict[str, Any]],
    repository: str,
    tag: str,
    output_dir: Path,
    *,
    require_all: bool = False,
    runner: GhRunner = default_gh_runner,
) -> None:
    seen: set[str] = set()
    by_name = {item["name"]: item for item in expected}
    for asset in release.get("assets", []):
        name = str(asset.get("name", ""))
        if name not in by_name or name.casefold() in seen:
            raise PublishDraftError(f"Unexpected or duplicate release asset '{name}'; refusing changes.")
        seen.add(name.casefold())
        expected_asset = by_name[name]
        if asset.get("state") != "uploaded" or int(asset.get("size", -1)) != expected_asset["size"]:
            raise PublishDraftError(f"Release asset '{name}' is incomplete or has a different size.")
        digest = str(asset.get("digest") or "")
        match = DIGEST_RE.match(digest)
        if match:
            remote_hash = match.group(1).lower()
        else:
            verify_dir = output_dir / f"verify-{uuid.uuid4().hex}"
            verify_dir.mkdir(exist_ok=False)
            _invoke_gh(
                ["release", "download", tag, "--repo", f"github.com/{repository}", "--pattern", name, "--dir", str(verify_dir)],
                runner,
            )
            downloaded = verify_dir / name
            assert_draft_no_link(downloaded)
            if not downloaded.is_file() or downloaded.stat().st_size != expected_asset["size"]:
                raise PublishDraftError(f"Downloaded asset '{name}' has a different size or is missing.")
            remote_hash = _sha256_file(downloaded)
        if remote_hash != expected_asset["sha256"]:
            raise PublishDraftError(f"Release asset '{name}' has a different SHA-256; assets are never overwritten.")
    if require_all and len(seen) != len(expected):
        raise PublishDraftError("Draft release is missing expected assets after upload.")


def plan_draft_upload(
    *,
    repository: str,
    source_sha: str,
    target: str,
    artifacts: Sequence[dict[str, Any]],
    output_directory: str | Path,
    native_acceptance: str,
    package_profile: str = "Full",
) -> dict[str, Any]:
    if repository != ALLOWED_REPOSITORY:
        raise PublishDraftError(f"Repository must be {ALLOWED_REPOSITORY}.")
    if not SHA40_RE.fullmatch(source_sha):
        raise PublishDraftError("source_sha must be a 40-character hex commit SHA.")
    if target not in ALLOWED_TARGETS:
        raise PublishDraftError(f"Unsupported target: {target}")
    if not artifacts:
        raise PublishDraftError("At least one artifact is required.")
    if not native_acceptance.strip():
        raise PublishDraftError("native_acceptance must be non-empty.")

    profile = "Candidate" if package_profile.lower() == "candidate" else "Full" if package_profile.lower() == "full" else ""
    if not profile:
        raise PublishDraftError(f"Unsupported package profile: {package_profile}")
    if target != "win-x64" and profile != "Full":
        raise PublishDraftError("Candidate packaging profile applies only to Windows.")

    sha_lower = source_sha.lower()
    tag = f"ci-test-{target}-{profile.lower()}-{sha_lower}" if target == "win-x64" else f"ci-test-{target}-{sha_lower}"

    raw_out = str(output_directory)
    if not _project_root.is_fully_qualified_path(raw_out):
        raise PublishDraftError("OutputDirectory must be an existing absolute request directory.")
    output_root = Path(os.path.abspath(raw_out))
    assert_draft_no_link(output_root)
    if not output_root.is_dir():
        raise PublishDraftError("OutputDirectory must be an existing absolute request directory.")

    stage = output_root / "draft-assets"
    manifest_path = output_root / "draft-manifest.json"
    notes_path = output_root / "draft-notes.md"
    receipt_path = output_root / "draft-upload.json"
    for reserved in (stage, manifest_path, notes_path, receipt_path):
        assert_draft_no_link(reserved)

    seen_names: set[str] = set()
    packages: list[dict[str, Any]] = []
    for artifact in artifacts:
        raw_path = str(artifact.get("path", ""))
        if not _project_root.is_fully_qualified_path(raw_path):
            raise PublishDraftError("Every artifact must be an existing absolute file path.")
        file_path = Path(os.path.abspath(raw_path))
        assert_draft_no_link(file_path)
        if not file_path.is_file():
            raise PublishDraftError("Every artifact must be an existing absolute file path.")
        name = file_path.name
        if (
            not SAFE_ASSET_NAME_RE.fullmatch(name)
            or name.casefold() == "draft-manifest.json"
            or name.casefold() in seen_names
        ):
            raise PublishDraftError(f"Artifact name '{name}' is unsafe, reserved or duplicated.")
        seen_names.add(name.casefold())
        expected_hash = str(artifact.get("sha256", ""))
        expected_size_raw = artifact.get("size")
        if (
            not SHA64_RE.fullmatch(expected_hash)
            or not re.fullmatch(r"\d+", str(expected_size_raw))
            or file_path.stat().st_size != int(expected_size_raw)
            or _sha256_file(file_path).lower() != expected_hash.lower()
        ):
            raise PublishDraftError(f"Local artifact '{name}' does not match its validated size/SHA-256.")
        packages.append(
            {
                "name": name,
                "size": file_path.stat().st_size,
                "sha256": expected_hash.lower(),
                "path": str(file_path),
            }
        )

    if target == "win-x64" and profile == "Candidate" and any(p["name"].casefold().endswith("-win-x64-setup.exe") for p in packages):
        raise PublishDraftError("Candidate packaging profile must not upload an Inno EXE.")

    packages.sort(key=lambda item: item["name"])
    return {
        "repository": repository,
        "sourceSha": sha_lower,
        "target": target,
        "packageProfile": profile,
        "tag": tag,
        "nativeAcceptance": native_acceptance,
        "outputRoot": str(output_root),
        "stage": str(stage),
        "manifestPath": str(manifest_path),
        "notesPath": str(notes_path),
        "receiptPath": str(receipt_path),
        "packages": packages,
    }


def invoke_draft_upload(
    *,
    repository: str,
    source_sha: str,
    target: str,
    artifacts: Sequence[dict[str, Any]],
    output_directory: str | Path,
    native_acceptance: str,
    package_profile: str = "Full",
    dry_run: bool = False,
    runner: GhRunner = default_gh_runner,
    sleep_fn: Callable[[float], None] = time.sleep,
) -> dict[str, Any]:
    plan = plan_draft_upload(
        repository=repository,
        source_sha=source_sha,
        target=target,
        artifacts=artifacts,
        output_directory=output_directory,
        native_acceptance=native_acceptance,
        package_profile=package_profile,
    )
    if dry_run:
        return {
            "dryRun": True,
            "tag": plan["tag"],
            "repository": plan["repository"],
            "sourceSha": plan["sourceSha"],
            "target": plan["target"],
            "packageProfile": plan["packageProfile"],
            "artifacts": [{"name": p["name"], "size": p["size"], "sha256": p["sha256"]} for p in plan["packages"]],
        }

    output_root = Path(plan["outputRoot"])
    stage = Path(plan["stage"])
    manifest_path = Path(plan["manifestPath"])
    notes_path = Path(plan["notesPath"])
    receipt_path = Path(plan["receiptPath"])
    tag = plan["tag"]
    sha_lower = plan["sourceSha"]
    profile = plan["packageProfile"]
    packages: list[dict[str, Any]] = []

    for pkg in plan["packages"]:
        assert_draft_no_link(stage / pkg["name"])
    if not stage.exists():
        stage.mkdir(exist_ok=False)
    if not stage.is_dir() or _project_root.is_reparse_or_link(stage.lstat()):
        raise PublishDraftError("Request staging path must be a regular directory.")

    for pkg in plan["packages"]:
        src = Path(pkg["path"])
        dest = stage / pkg["name"]
        assert_draft_no_link(src)
        assert_draft_no_link(dest)
        if not dest.exists():
            shutil.copyfile(src, dest)
        if dest.stat().st_size != pkg["size"] or _sha256_file(dest) != pkg["sha256"]:
            raise PublishDraftError(f"Artifact '{pkg['name']}' changed while staging.")
        packages.append({"name": pkg["name"], "size": pkg["size"], "sha256": pkg["sha256"], "path": str(dest)})

    portable = [{"name": p["name"], "size": p["size"], "sha256": p["sha256"]} for p in packages]
    manifest = {
        "schemaVersion": 1,
        "sourceSha": sha_lower,
        "target": target,
        "packageProfile": profile,
        "nativeAcceptance": native_acceptance,
        "artifacts": portable,
    }
    write_draft_text(manifest_path, json.dumps(manifest, indent=2, ensure_ascii=False) + "\n")
    notes = (
        f"ci-test {target} {sha_lower[:12]}\n\n"
        f"Source commit: {sha_lower}\n"
        f"Target: {target}\n"
        f"Packaging profile: {profile}\n"
        f"Native acceptance: {native_acceptance}\n\n"
        "Draft testing candidate. Asset hashes and source identity are in draft-manifest.json.\n"
    )
    write_draft_text(notes_path, notes)

    expected = [
        *packages,
        {
            "name": "draft-manifest.json",
            "size": manifest_path.stat().st_size,
            "sha256": _sha256_file(manifest_path),
            "path": str(manifest_path),
        },
    ]
    expected_portable = [{"name": p["name"], "size": p["size"], "sha256": p["sha256"]} for p in expected]

    if receipt_path.exists():
        prior = json.loads(receipt_path.read_text(encoding="utf-8"))
        prior_url = str(prior.get("url", ""))
        if not prior_url.startswith(f"https://github.com/{repository}/releases/"):
            raise PublishDraftError("Existing upload receipt has an unexpected release URL.")
        prior_expected = {
            "url": prior_url,
            "tag": tag,
            "sourceSha": sha_lower,
            "target": target,
            "packageProfile": profile,
            "artifacts": expected_portable,
        }
        write_draft_text(receipt_path, json.dumps(prior_expected, indent=2, ensure_ascii=False) + "\n")

    commit = _get_gh_json(f"repos/{repository}/git/commits/{sha_lower}", runner=runner)
    if commit.get("sha") != sha_lower:
        raise PublishDraftError("Source commit was not found exactly in the destination repository.")
    assert_draft_tag(repository, tag, sha_lower, runner=runner)
    release = get_draft_release(repository, tag, runner=runner)
    if release is None:
        _invoke_gh(
            [
                "release",
                "create",
                tag,
                "--repo",
                f"github.com/{repository}",
                "--draft",
                "--target",
                sha_lower,
                "--title",
                f"ci-test {target} {profile} {sha_lower[:12]}",
                "--notes-file",
                str(notes_path),
            ],
            runner,
        )
        for delay in (0.0, 0.5, 1.0, 2.0):
            if delay > 0:
                sleep_fn(delay)
            release = get_draft_release(repository, tag, runner=runner)
            if release is not None:
                break

    assert_draft_release(release, repository, tag, sha_lower, runner=runner)
    assert release is not None
    assert_draft_assets(release, expected, repository, tag, output_root, runner=runner)
    remote_names = {str(item.get("name", "")) for item in release.get("assets", [])}
    for asset in [item for item in expected if item["name"] not in remote_names]:
        release = get_draft_release(repository, tag, runner=runner)
        assert_draft_release(release, repository, tag, sha_lower, runner=runner)
        assert release is not None
        assert_draft_assets(release, expected, repository, tag, output_root, runner=runner)
        if asset["name"] in {str(item.get("name", "")) for item in release.get("assets", [])}:
            continue
        asset_path = Path(asset["path"])
        assert_draft_no_link(asset_path)
        if asset_path.stat().st_size != asset["size"] or _sha256_file(asset_path) != asset["sha256"]:
            raise PublishDraftError(f"Staged artifact '{asset['name']}' changed before upload.")
        _invoke_gh(["release", "upload", tag, "--repo", f"github.com/{repository}", str(asset_path)], runner)

    release = get_draft_release(repository, tag, runner=runner)
    assert_draft_release(release, repository, tag, sha_lower, runner=runner)
    assert release is not None
    assert_draft_assets(release, expected, repository, tag, output_root, require_all=True, runner=runner)
    result = {
        "url": str(release["html_url"]),
        "tag": tag,
        "sourceSha": sha_lower,
        "target": target,
        "packageProfile": profile,
        "artifacts": expected_portable,
    }
    write_draft_text(receipt_path, json.dumps(result, indent=2, ensure_ascii=False) + "\n")
    return result


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Upload verified candidate artifacts to a draft GitHub release.")
    parser.add_argument("--repository", default=ALLOWED_REPOSITORY, choices=(ALLOWED_REPOSITORY,))
    parser.add_argument("--source-sha", required=True, help="Exact 40-char Git commit SHA.")
    parser.add_argument("--target", required=True, choices=ALLOWED_TARGETS)
    parser.add_argument("--artifacts-json", required=True, help="Path to JSON list of {path, size, sha256} objects.")
    parser.add_argument("--output-directory", required=True, help="Existing absolute request directory.")
    parser.add_argument("--native-acceptance", required=True, help="Native acceptance note.")
    parser.add_argument("--package-profile", default="Full", choices=("Candidate", "Full"))
    parser.add_argument("--dry-run", action="store_true", help="Validate without staging or calling gh.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output (default).")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        artifacts = json.loads(Path(args.artifacts_json).read_text(encoding="utf-8"))
        if not isinstance(artifacts, list):
            raise PublishDraftError("--artifacts-json must contain a JSON array.")
        result = invoke_draft_upload(
            repository=args.repository,
            source_sha=args.source_sha,
            target=args.target,
            artifacts=artifacts,
            output_directory=args.output_directory,
            native_acceptance=args.native_acceptance,
            package_profile=args.package_profile,
            dry_run=args.dry_run,
        )
    except (OSError, ValueError, PublishDraftError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    print(json.dumps(result, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
