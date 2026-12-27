#!/usr/bin/env python3
"""Restore and verify locked Windows native dependencies (libmpv) without an SDK."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
RESERVED_NAME_RE = re.compile(r"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", re.IGNORECASE)
UNSAFE_CHAR_RE = re.compile(r'[<>"|?*]')
HEX64_LOWER_RE = re.compile(r"^[a-f0-9]{64}$")
LINK_MODE_RE = re.compile(r"(^|\s)l[rwxstST-]{9}(\s|$)|(^|\s)L(\s|$)")
KV_LINE_RE = re.compile(r"^([^=]+?) = (.*)$")

REQUIRED_SPEC_KEYS = (
    "name",
    "version",
    "sourceUrl",
    "sourcePage",
    "archiveFileName",
    "archiveSha256",
    "archiveBytes",
    "dllFileName",
    "dllSha256",
    "dllBytes",
    "peMachine",
    "destination",
)

CommandRunner = Callable[[Sequence[str]], tuple[int, str, str]]
Downloader = Callable[[str, Path, int], None]


class NativeDependencyError(Exception):
    """Raised when native dependency verification or restore fails."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise NativeDependencyError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_project_root = _load_module("handy_eng_project_root", REPO_ROOT / "eng" / "project_root.py")


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def assert_native_no_link(path: str | Path) -> None:
    cursor = Path(os.path.abspath(str(path)))
    while True:
        try:
            info = cursor.lstat()
        except FileNotFoundError:
            info = None
        except OSError as exc:
            raise NativeDependencyError(f"Cannot inspect native dependency path '{cursor}': {exc}") from None
        if info is not None and _project_root.is_reparse_or_link(info):
            raise NativeDependencyError(f"Links and reparse points are not allowed in native dependency paths: {cursor}")
        if cursor == cursor.parent:
            break
        cursor = cursor.parent


def assert_native_contained_path(root: str | Path, path: str | Path) -> Path:
    raw = str(path)
    if not os.path.isabs(raw):
        raise NativeDependencyError("Native dependency paths must be absolute.")
    full = Path(os.path.abspath(raw))
    prefix = os.path.abspath(str(root)).rstrip("\\/") + os.sep
    full_text = str(full)
    inside = (
        full_text.casefold().startswith(prefix.casefold())
        if os.name == "nt"
        else full_text.startswith(prefix)
    )
    if not inside:
        raise NativeDependencyError("Native dependency writable path must remain inside CheckoutRoot.")
    assert_native_no_link(full)
    return full


def normalize_native_relative_path(path: str) -> str:
    if (
        not path
        or not path.strip()
        or path.startswith(("/", "\\"))
        or ":" in path
        or any(ord(char) < 0x20 for char in path)
    ):
        raise NativeDependencyError("Unsafe native dependency relative path or archive member.")
    parts = re.split(r"[\\/]", path)
    for part in parts:
        if (
            part in ("", ".", "..")
            or part.endswith((".", " "))
            or UNSAFE_CHAR_RE.search(part)
            or RESERVED_NAME_RE.match(part)
        ):
            raise NativeDependencyError("Unsafe native dependency relative path or archive member.")
    return os.sep.join(parts)


def make_native_directory(root: str | Path, path: str | Path) -> Path:
    full = assert_native_contained_path(root, path)
    full.mkdir(parents=True, exist_ok=True)
    assert_native_no_link(full)
    return full


def compute_sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(65536):
            digest.update(chunk)
    return digest.hexdigest()


def verify_pe_x64_dll(path: Path) -> None:
    size = path.stat().st_size
    with path.open("rb") as handle:
        if size < 64:
            raise NativeDependencyError("Native DLL has an invalid DOS header.")
        header = handle.read(64)
        dos_magic = struct.unpack_from("<H", header, 0)[0]
        if dos_magic != 0x5A4D:
            raise NativeDependencyError("Native DLL has an invalid DOS header.")
        pe_offset = struct.unpack_from("<I", header, 0x3C)[0]
        if pe_offset < 64 or pe_offset + 24 > size:
            raise NativeDependencyError("Native DLL has an invalid PE offset.")
        handle.seek(pe_offset)
        pe_header = handle.read(24)
        pe_sig, machine = struct.unpack_from("<IH", pe_header, 0)
        if pe_sig != 0x00004550 or machine != 0x8664:
            raise NativeDependencyError("Native DLL must have a valid x64 PE header (machine 0x8664).")
        characteristics = struct.unpack_from("<H", pe_header, 22)[0]
        if (characteristics & 0x2000) == 0:
            raise NativeDependencyError("Native PE file is not a DLL.")


def assert_native_file(path: str | Path, expected_bytes: int, expected_sha256: str, *, pe_x64: bool = False) -> None:
    target = Path(path)
    assert_native_no_link(target)
    if not target.is_file():
        raise NativeDependencyError(f"Required native dependency file is missing: {target}")
    if target.stat().st_size != expected_bytes or compute_sha256(target).lower() != expected_sha256.lower():
        raise NativeDependencyError(f"Native dependency checksum or size mismatch: {target}")
    if pe_x64:
        verify_pe_x64_dll(target)


def parse_7zip_archive_member(listing: str, dll_file_name: str) -> str:
    lines = listing.splitlines()
    start = -1
    for idx, line in enumerate(lines):
        if line.strip() == "----------":
            start = idx + 1
            break
    if start < 0:
        raise NativeDependencyError("7-Zip archive member section is missing.")

    members: list[dict[str, str]] = []
    record: dict[str, str] = {}
    for idx in range(start, len(lines) + 1):
        line = "" if idx == len(lines) else lines[idx]
        if not line.strip():
            if record:
                members.append(record)
                record = {}
        else:
            match = KV_LINE_RE.match(line)
            if not match:
                raise NativeDependencyError("Unrecognized 7-Zip member metadata.")
            key = match.group(1).strip()
            if key in record:
                raise NativeDependencyError("Duplicate 7-Zip member metadata.")
            record[key] = match.group(2)

    seen: set[str] = set()
    matches_dll = 0
    for member in members:
        if "Path" not in member:
            raise NativeDependencyError("Archive member has no path.")
        member_path = normalize_native_relative_path(member["Path"])
        fold = member_path.casefold()
        if fold in seen:
            raise NativeDependencyError("Duplicate archive member path.")
        seen.add(fold)
        for key, value in member.items():
            if re.search(r"link|reparse", key, re.IGNORECASE) and value not in ("", "-"):
                raise NativeDependencyError("Archive links and reparse members are forbidden.")
            if key in ("Mode", "Attributes") and LINK_MODE_RE.search(value):
                raise NativeDependencyError("Archive links and reparse members are forbidden.")
        if member_path.casefold() == dll_file_name.casefold():
            if member.get("Folder") == "+" or member.get("Attributes", "").startswith("D"):
                raise NativeDependencyError("Root native DLL archive member must be a file.")
            matches_dll += 1

    if matches_dll != 1:
        raise NativeDependencyError("Archive must contain exactly one root native DLL member.")
    return dll_file_name


def find_7zip() -> str:
    found = shutil.which("7z")
    if found:
        return found
    fallback = Path(r"C:\Program Files\7-Zip\7z.exe")
    if fallback.is_file():
        return str(fallback)
    raise NativeDependencyError("7-Zip is required; install it separately before native dependency restore.")


def default_7zip_runner(arguments: Sequence[str]) -> tuple[int, str, str]:
    try:
        result = subprocess.run(
            list(arguments),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
            creationflags=_creation_flags(),
        )
    except OSError:
        raise NativeDependencyError("7-Zip could not execute during native dependency restore.") from None
    return result.returncode, result.stdout, result.stderr


def copy_limited_stream(source: Any, destination: Any, max_bytes: int) -> int:
    total = 0
    while chunk := source.read(65536):
        total += len(chunk)
        if total > max_bytes:
            raise NativeDependencyError("Native archive download exceeded the locked size.")
        destination.write(chunk)
    return total


class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req: Any, fp: Any, code: int, msg: str, headers: Any, newurl: str) -> None:
        return None


def download_https_limited(url: str, dest_path: Path, max_bytes: int, timeout_seconds: int = 600) -> None:
    opener = urllib.request.build_opener(_NoRedirectHandler())
    current_url = url
    try:
        with dest_path.open("xb") as handle:
            for redirect in range(11):
                parsed = urllib.parse.urlsplit(current_url)
                if parsed.scheme != "https" or parsed.username is not None or parsed.password is not None or parsed.fragment:
                    raise NativeDependencyError("Native archive URL must use HTTPS without credentials or fragments.")
                request = urllib.request.Request(
                    current_url,
                    headers={"User-Agent": "HandyPlayer-native-restore/1.0"},
                )
                try:
                    response = opener.open(request, timeout=timeout_seconds)
                except urllib.error.HTTPError as err:
                    if err.code in (301, 302, 303, 307, 308):
                        location = err.headers.get("Location") if err.headers else None
                        err.close()
                        if redirect == 10 or not location:
                            raise NativeDependencyError("Native archive redirect limit or missing location.") from None
                        current_url = urllib.parse.urljoin(current_url, location)
                        continue
                    err.close()
                    raise NativeDependencyError("Native archive HTTPS download failed.") from None
                with response:
                    content_length = response.headers.get("Content-Length")
                    if content_length is not None and content_length.isdigit() and int(content_length) > max_bytes:
                        raise NativeDependencyError("Native archive download exceeded the locked size.")
                    copy_limited_stream(response, handle, max_bytes)
                    return
    except NativeDependencyError:
        raise
    except Exception:
        raise NativeDependencyError("Native archive HTTPS download failed; partial evidence is retained.") from None


def write_native_receipt(root: str | Path, path: str | Path, receipt: dict[str, Any]) -> Path:
    full = assert_native_contained_path(root, path)
    text = json.dumps(receipt, indent=2, ensure_ascii=False) + "\n"
    if full.exists():
        if not full.is_file() or full.read_text(encoding="utf-8") != text:
            raise NativeDependencyError("Existing native dependency receipt differs; refusing to overwrite.")
        return full
    root_norm = os.path.abspath(str(root)).rstrip("\\/")
    parent_norm = os.path.abspath(str(full.parent)).rstrip("\\/")
    parent_is_root = (
        parent_norm.casefold() == root_norm.casefold() if os.name == "nt" else parent_norm == root_norm
    )
    if not parent_is_root:
        make_native_directory(root, full.parent)
    assert_native_no_link(full)
    with full.open("x", encoding="utf-8", newline="\n") as handle:
        handle.write(text)
    return full


def validate_specification(specification: dict[str, Any]) -> dict[str, Any]:
    for key in REQUIRED_SPEC_KEYS:
        val = specification.get(key)
        if val is None or not str(val).strip():
            raise NativeDependencyError(f"Native lock is missing {key}.")
    archive_sha = str(specification["archiveSha256"])
    dll_sha = str(specification["dllSha256"])
    archive_bytes = int(specification["archiveBytes"])
    dll_bytes = int(specification["dllBytes"])
    pe_machine = str(specification["peMachine"])
    if (
        not HEX64_LOWER_RE.fullmatch(archive_sha)
        or not HEX64_LOWER_RE.fullmatch(dll_sha)
        or archive_bytes <= 0
        or dll_bytes <= 0
        or pe_machine != "0x8664"
    ):
        raise NativeDependencyError("Native lock requires SHA-256, positive sizes and PE machine 0x8664.")

    parsed = urllib.parse.urlsplit(str(specification["sourceUrl"]))
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or parsed.username is not None
        or parsed.password is not None
        or parsed.fragment
    ):
        raise NativeDependencyError("Native lock sourceUrl must be HTTPS without credentials or fragments.")

    dll_name = normalize_native_relative_path(str(specification["dllFileName"]))
    archive_name = normalize_native_relative_path(str(specification["archiveFileName"]))
    if dll_name != os.path.basename(dll_name) or archive_name != os.path.basename(archive_name):
        raise NativeDependencyError("Native lock archive and DLL names must be single file names.")
    dest_rel = normalize_native_relative_path(str(specification["destination"]))
    if os.path.basename(dest_rel) != dll_name:
        raise NativeDependencyError("Native destination file name must match the locked DLL.")

    return {
        "name": str(specification["name"]),
        "version": str(specification["version"]),
        "sourceUrl": str(specification["sourceUrl"]),
        "sourcePage": str(specification["sourcePage"]),
        "archiveFileName": archive_name,
        "archiveSha256": archive_sha,
        "archiveBytes": archive_bytes,
        "dllFileName": dll_name,
        "dllSha256": dll_sha,
        "dllBytes": dll_bytes,
        "peMachine": pe_machine,
        "destinationRelative": dest_rel,
    }


def plan_native_restore(
    checkout_root: str | Path,
    specification: dict[str, Any],
    *,
    archive_candidates: Sequence[str] = (),
    evidence_path: str | None = None,
    cache_project_root: str | Path | None = None,
    git_runner: Any = None,
) -> dict[str, Any]:
    raw_root = str(checkout_root)
    if not os.path.isabs(raw_root):
        raise NativeDependencyError("CheckoutRoot must be absolute.")
    root = Path(os.path.abspath(raw_root))
    assert_native_no_link(root)
    if not root.is_dir():
        raise NativeDependencyError("CheckoutRoot must exist.")

    spec = validate_specification(specification)
    destination = assert_native_contained_path(root, root / spec["destinationRelative"])
    evidence = assert_native_contained_path(root, evidence_path) if evidence_path else None
    if cache_project_root is None:
        runner = _project_root.default_git_runner if git_runner is None else git_runner
        try:
            cache_project = Path(_project_root.get_cache_project_root(root, runner=runner))
        except _project_root.InvalidProjectRoot as exc:
            raise NativeDependencyError(str(exc)) from None
    else:
        cache_project = Path(os.path.abspath(str(cache_project_root)))

    cache_root = assert_native_contained_path(
        cache_project,
        cache_project / ".harness-cache" / "windows-x64" / "native" / spec["archiveSha256"],
    )
    scratch_root = assert_native_contained_path(cache_project, cache_project / ".harness-cache" / "windows-x64" / "scratch")
    attempt_root = assert_native_contained_path(root, root / ".harness" / "native" / spec["archiveSha256"])

    return {
        "checkoutRoot": str(root),
        "cacheProject": str(cache_project),
        "cacheRoot": str(cache_root),
        "scratchRoot": str(scratch_root),
        "attemptRoot": str(attempt_root),
        "destination": str(destination),
        "evidencePath": str(evidence) if evidence else None,
        "archiveCandidates": list(archive_candidates),
        "spec": spec,
    }


def _acquire_exclusive_lock(lock_path: Path, timeout_seconds: float = 60.0) -> int:
    assert_native_no_link(lock_path)
    deadline = time.monotonic() + timeout_seconds
    while True:
        try:
            return os.open(lock_path, os.O_CREAT | os.O_EXCL | os.O_RDWR)
        except FileExistsError:
            if time.monotonic() >= deadline:
                raise NativeDependencyError(
                    "Native archive cache is busy; preserve the owning request and retry after it finishes."
                ) from None
            time.sleep(0.05)


def restore_native_dependency(
    checkout_root: str | Path,
    specification: dict[str, Any],
    *,
    archive_candidates: Sequence[str] = (),
    evidence_path: str | None = None,
    cache_project_root: str | Path | None = None,
    dry_run: bool = False,
    check_windows: bool = True,
    sevenzip_path: str | None = None,
    sevenzip_runner: CommandRunner = default_7zip_runner,
    downloader: Downloader = download_https_limited,
    git_runner: Any = None,
) -> dict[str, Any]:
    if check_windows and os.name != "nt":
        raise NativeDependencyError("Native dependency restore requires native Windows.")

    plan = plan_native_restore(
        checkout_root,
        specification,
        archive_candidates=archive_candidates,
        evidence_path=evidence_path,
        cache_project_root=cache_project_root,
        git_runner=git_runner,
    )
    spec = plan["spec"]
    root = Path(plan["checkoutRoot"])
    cache_project = Path(plan["cacheProject"])
    cache_root = Path(plan["cacheRoot"])
    scratch_root = Path(plan["scratchRoot"])
    attempt_root = Path(plan["attemptRoot"])
    destination = Path(plan["destination"])
    evidence = Path(plan["evidencePath"]) if plan["evidencePath"] else None

    receipt: dict[str, Any] = {
        "schemaVersion": 1,
        "name": spec["name"],
        "version": spec["version"],
        "architecture": "win-x64",
        "sourceUrl": spec["sourceUrl"],
        "sourcePage": spec["sourcePage"],
        "archiveSha256": spec["archiveSha256"],
        "archiveBytes": spec["archiveBytes"],
        "dllSha256": spec["dllSha256"],
        "dllBytes": spec["dllBytes"],
        "peMachine": "0x8664",
        "sourceKind": "dry-run" if dry_run else "",
        "destination": spec["destinationRelative"].replace("\\", "/"),
    }

    if dry_run:
        return receipt

    if destination.exists():
        assert_native_file(destination, spec["dllBytes"], spec["dllSha256"], pe_x64=True)
        receipt["sourceKind"] = "existing-destination"
        if evidence:
            write_native_receipt(root, evidence, receipt)
        return receipt

    make_native_directory(root, attempt_root)
    attempt = attempt_root / f"attempt-{uuid.uuid4().hex}"
    make_native_directory(root, attempt)
    stage = "archive-validation"
    lock_fd: int | None = None
    lock_path = scratch_root / f"native-{spec['archiveSha256']}.lock"
    try:
        make_native_directory(cache_project, cache_root)
        make_native_directory(cache_project, scratch_root)
        lock_fd = _acquire_exclusive_lock(lock_path)
        archive = cache_root / spec["archiveFileName"]
        assert_native_no_link(archive)
        if archive.exists():
            assert_native_file(archive, spec["archiveBytes"], spec["archiveSha256"])
            receipt["sourceKind"] = "warm-cache"
        else:
            partial = attempt / f"{spec['archiveFileName']}.partial"
            legacy = [
                str(cache_project / ".harness" / "native" / spec["archiveSha256"] / spec["archiveFileName"]),
                str(root / ".harness" / "native" / spec["archiveSha256"] / spec["archiveFileName"]),
            ]
            candidate: Path | None = None
            for raw_candidate in [*archive_candidates, *legacy]:
                if not os.path.isabs(raw_candidate):
                    raise NativeDependencyError("Native archive candidate paths must be absolute.")
                cand_path = Path(raw_candidate)
                assert_native_no_link(cand_path)
                if not cand_path.exists():
                    continue
                assert_native_file(cand_path, spec["archiveBytes"], spec["archiveSha256"])
                candidate = cand_path
                break
            if candidate is not None:
                stage = "candidate-copy"
                shutil.copyfile(candidate, partial)
                receipt["sourceKind"] = "candidate-archive"
            else:
                stage = "download"
                downloader(spec["sourceUrl"], partial, spec["archiveBytes"])
                receipt["sourceKind"] = "download"
            stage = "archive-validation"
            assert_native_file(partial, spec["archiveBytes"], spec["archiveSha256"])
            assert_native_no_link(archive)
            if archive.exists():
                raise NativeDependencyError(f"Refusing to overwrite existing archive: {archive}")
            partial.rename(archive)

        stage = "archive-listing"
        seven_zip = sevenzip_path if sevenzip_path is not None else find_7zip()
        code, listing, _ = sevenzip_runner([seven_zip, "l", "-slt", "--", str(archive)])
        if code != 0:
            raise NativeDependencyError(f"7-Zip failed during native dependency restore (exit {code}).")
        member = parse_7zip_archive_member(listing, spec["dllFileName"])

        stage = "extraction"
        extract = attempt / "extracted"
        make_native_directory(root, extract)
        code, _, _ = sevenzip_runner([seven_zip, "x", "-y", "-spd", "-mmt=2", f"-o{extract}", "--", str(archive), member])
        if code != 0:
            raise NativeDependencyError(f"7-Zip failed during native dependency restore (exit {code}).")
        dll = extract / spec["dllFileName"]
        assert_native_file(dll, spec["dllBytes"], spec["dllSha256"], pe_x64=True)

        stage = "destination-copy"
        make_native_directory(root, destination.parent)
        staged_dll = attempt / "validated-dll.partial"
        assert_native_no_link(destination)
        shutil.copyfile(dll, staged_dll)
        assert_native_file(staged_dll, spec["dllBytes"], spec["dllSha256"], pe_x64=True)
        assert_native_no_link(destination)
        if destination.exists():
            raise NativeDependencyError(f"Refusing to overwrite existing destination DLL: {destination}")
        staged_dll.rename(destination)
        assert_native_file(destination, spec["dllBytes"], spec["dllSha256"], pe_x64=True)

        stage = "receipt"
        write_native_receipt(root, attempt / "receipt.json", receipt)
        if evidence:
            write_native_receipt(root, evidence, receipt)
        return receipt
    except Exception:
        failure = {
            "status": "failed",
            "stage": stage,
            "version": spec["version"],
            "sourceUrl": spec["sourceUrl"],
            "archiveSha256": spec["archiveSha256"],
            "dllSha256": spec["dllSha256"],
            "destination": str(destination),
        }
        write_native_receipt(root, attempt / "failure.json", failure)
        raise
    finally:
        if lock_fd is not None:
            os.close(lock_fd)
            try:
                lock_path.unlink(missing_ok=True)
            except OSError:
                pass


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Restore and verify locked Windows native dependencies.")
    parser.add_argument("--checkout-root", default=str(REPO_ROOT), help="Checkout root path.")
    parser.add_argument("--lock-file", help="Path to native-dependencies.json lock file.")
    parser.add_argument("--archive", action="append", default=[], help="Optional candidate archive path (repeatable).")
    parser.add_argument("--evidence-path", help="Optional receipt output path inside checkout.")
    parser.add_argument("--dry-run", action="store_true", help="Validate and print plan without creating files.")
    parser.add_argument("--json", action="store_true", help="Emit JSON output.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    checkout = Path(os.path.abspath(args.checkout_root))
    lock_path = Path(args.lock_file) if args.lock_file else checkout / "eng" / "native-dependencies.json"
    try:
        lock = json.loads(lock_path.read_text(encoding="utf-8"))
        if lock.get("schemaVersion") != 1:
            raise NativeDependencyError("Unsupported native dependency lock schema.")
        receipt = restore_native_dependency(
            checkout,
            lock["win-x64"],
            archive_candidates=args.archive,
            evidence_path=args.evidence_path,
            dry_run=args.dry_run,
            check_windows=not args.dry_run,
        )
    except (OSError, ValueError, KeyError, NativeDependencyError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    print(json.dumps(receipt, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
