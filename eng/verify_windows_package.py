#!/usr/bin/env python3
"""Read-only verification comparing Windows MSI File/CAB payloads against a portable directory."""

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
import warnings
from collections.abc import Callable, Sequence
from pathlib import Path
from types import ModuleType
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
RESERVED_NAME_RE = re.compile(r"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", re.IGNORECASE)
UNSAFE_SEGMENT_RE = re.compile(r'[:\x00-\x1f\\/<>"|?*]')
FILE_ID_RE = re.compile(r"^[A-Za-z_][A-Za-z0-9_.]{0,71}$")
EMBEDDED_CAB_RE = re.compile(r"^#([A-Za-z0-9_.-]+\.cab)$")
KV_LINE_RE = re.compile(r"^([^=]+?) = (.*)$")
LINK_MODE_RE = re.compile(r"(^|\s)l[rwxstST-]{9}(\s|$)|(^|\s)L(\s|$)")

MsiReader = Callable[[Path], dict[str, list[dict[str, str]]]]
CommandRunner = Callable[[Sequence[str]], tuple[int, str, str]]
GitRunner = Callable[[Path, Sequence[str]], tuple[int, bytes, bytes]]


class PackageVerificationError(Exception):
    """Raised when Windows package verification fails any safety or payload check."""


def _load_module(name: str, path: Path) -> ModuleType:
    existing = sys.modules.get(name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise PackageVerificationError(f"Could not load module: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


_project_root = _load_module("handy_eng_project_root", REPO_ROOT / "eng" / "project_root.py")


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(65536):
            digest.update(chunk)
    return digest.hexdigest()


def require_full_path(raw: str, name: str) -> Path:
    if not raw or not _project_root.is_fully_qualified_path(raw):
        raise PackageVerificationError(f"{name} must be an absolute path.")
    return Path(os.path.abspath(raw))


def assert_no_links(path: str | Path) -> None:
    cursor = Path(os.path.abspath(str(path)))
    while True:
        try:
            info = cursor.lstat()
        except FileNotFoundError:
            info = None
        except OSError as exc:
            raise PackageVerificationError(f"Cannot inspect package verification path '{cursor}': {exc}") from None
        if info is not None and _project_root.is_reparse_or_link(info):
            raise PackageVerificationError(f"Links and reparse points are not allowed in package verification paths: {cursor}")
        if cursor == cursor.parent:
            break
        cursor = cursor.parent


def assert_safe_segment(segment: str) -> None:
    if (
        not segment
        or not segment.strip()
        or segment in (".", "..")
        or UNSAFE_SEGMENT_RE.search(segment)
        or segment.endswith((".", " "))
        or RESERVED_NAME_RE.match(segment)
    ):
        raise PackageVerificationError(f"Unsafe Windows package path segment: {segment}")


def to_relative_path(path: str) -> str:
    if not path or not path.strip() or path.startswith(("/", "\\")) or ":" in path or any(ord(c) < 0x20 for c in path):
        raise PackageVerificationError(f"Unsafe Windows package relative path: {path}")
    parts = re.split(r"[\\/]", path)
    for part in parts:
        assert_safe_segment(part)
    return "/".join(parts)


def list_tree_files(root: Path) -> list[dict[str, Any]]:
    assert_no_links(root)
    pending: list[Path] = [root]
    files: list[dict[str, Any]] = []
    seen: set[str] = set()
    while pending:
        directory = pending.pop()
        for entry in os.scandir(directory):
            entry_path = Path(entry.path)
            info = entry_path.lstat()
            if _project_root.is_reparse_or_link(info):
                raise PackageVerificationError(f"Links and reparse points are not allowed in package trees: {entry_path}")
            if entry.is_dir(follow_symlinks=False):
                pending.append(entry_path)
                continue
            rel = os.path.relpath(entry_path, root).replace(os.sep, "/")
            rel = to_relative_path(rel)
            if rel.casefold() in seen:
                raise PackageVerificationError(f"Duplicate Windows package path: {rel}")
            seen.add(rel.casefold())
            files.append(
                {
                    "path": rel,
                    "fullPath": str(entry_path),
                    "bytes": int(info.st_size),
                    "sha256": _sha256_file(entry_path),
                }
            )
    return files


def compute_portable_manifest_hash(files: Sequence[dict[str, Any]]) -> str:
    ordered = sorted(files, key=lambda item: item["path"].casefold())
    rows = [f"{item['path']}\t{item['bytes']}\t{item['sha256']}" for item in ordered]
    canonical = ("\n".join(rows) + "\n").encode("utf-8")
    return hashlib.sha256(canonical).hexdigest()


def parse_msi_long_name(value: str, name: str) -> str:
    if not value or not value.strip():
        raise PackageVerificationError(f"MSI {name} is empty.")
    if value.count("|") > 1:
        raise PackageVerificationError(f"MSI {name} has an invalid short|long name.")
    parts = value.split("|")
    long_name = parts[1] if len(parts) == 2 else parts[0]
    assert_safe_segment(long_name)
    return long_name


def parse_msi_directory_name(default_dir: str) -> str:
    if not default_dir or not default_dir.strip():
        raise PackageVerificationError("MSI Directory.DefaultDir is empty.")
    parts = default_dir.split(":")
    if len(parts) > 2:
        raise PackageVerificationError("MSI Directory.DefaultDir has an invalid target:source value.")
    target = parts[0]
    if target == ".":
        return ""
    if not target or not target.strip():
        raise PackageVerificationError("MSI Directory.DefaultDir has an empty target name.")
    if target.count("|") > 1:
        raise PackageVerificationError("MSI Directory.DefaultDir has an invalid short|long name.")
    name_parts = target.split("|")
    name = name_parts[1] if len(name_parts) == 2 else name_parts[0]
    assert_safe_segment(name)
    return name


def parse_nonneg_int(value: str, name: str) -> int:
    if not re.fullmatch(r"\d+", str(value).strip()):
        raise PackageVerificationError(f"MSI {name} is not a non-negative integer.")
    return int(value)


def build_msi_file_map(metadata: dict[str, Sequence[dict[str, str]]]) -> dict[str, Any]:
    dir_rows = list(metadata.get("DirectoryRows") or ())
    comp_rows = list(metadata.get("ComponentRows") or ())
    file_rows = list(metadata.get("FileRows") or ())
    media_rows = list(metadata.get("MediaRows") or ())
    if not dir_rows or not comp_rows or not file_rows or not media_rows:
        raise PackageVerificationError("MSI is missing required Directory, Component, File, or Media rows.")

    directories: dict[str, dict[str, str]] = {}
    for row in dir_rows:
        dir_id = str(row.get("Directory", ""))
        if not dir_id.strip() or dir_id.casefold() in directories:
            raise PackageVerificationError("MSI Directory table contains an empty or duplicate identifier.")
        directories[dir_id.casefold()] = dict(row)
    if "installfolder" not in directories:
        raise PackageVerificationError("MSI has no INSTALLFOLDER directory.")

    comp_dirs: dict[str, str] = {}
    for row in comp_rows:
        comp_id = str(row.get("Component", ""))
        if not comp_id.strip() or comp_id.casefold() in comp_dirs:
            raise PackageVerificationError("MSI Component table contains an empty or duplicate identifier.")
        comp_dirs[comp_id.casefold()] = str(row.get("Directory_", ""))

    rel_dirs: dict[str, str] = {"installfolder": ""}
    remaining = [dict(row) for row in dir_rows if str(row.get("Directory", "")).casefold() != "installfolder"]
    resolved_owners: dict[str, str] = {}
    while remaining:
        progressed = False
        next_remaining: list[dict[str, str]] = []
        for row in remaining:
            parent_id = str(row.get("Directory_Parent", "")).casefold()
            if parent_id not in rel_dirs:
                next_remaining.append(row)
                continue
            parent_path = rel_dirs[parent_id]
            segment = parse_msi_directory_name(str(row.get("DefaultDir", "")))
            relative = parent_path if not segment else (f"{parent_path}/{segment}" if parent_path else segment)
            if relative.casefold() in resolved_owners:
                raise PackageVerificationError(f"MSI Directory rows resolve to a duplicate install path: {relative}")
            dir_id = str(row["Directory"])
            rel_dirs[dir_id.casefold()] = relative
            resolved_owners[relative.casefold()] = dir_id
            progressed = True
        remaining = next_remaining
        if not progressed:
            break

    files_by_id: dict[str, dict[str, Any]] = {}
    sequence_owners: dict[int, str] = {}
    for row in file_rows:
        file_id = str(row.get("File", ""))
        if not FILE_ID_RE.fullmatch(file_id) or file_id.casefold() in files_by_id:
            raise PackageVerificationError("MSI File table contains an invalid or duplicate File identifier.")
        comp_key = str(row.get("Component_", "")).casefold()
        if comp_key not in comp_dirs:
            raise PackageVerificationError(f"MSI File {file_id} references an unknown Component.")
        dir_key = comp_dirs[comp_key].casefold()
        if dir_key not in rel_dirs:
            raise PackageVerificationError(f"MSI File {file_id} is not beneath INSTALLFOLDER.")
        size = parse_nonneg_int(str(row.get("FileSize", "")), f"FileSize for {file_id}")
        sequence = parse_nonneg_int(str(row.get("Sequence", "")), f"Sequence for {file_id}")
        if sequence <= 0 or sequence in sequence_owners:
            raise PackageVerificationError("MSI File sequences must be positive and unique.")
        name = parse_msi_long_name(str(row.get("FileName", "")), f"FileName for {file_id}")
        parent_path = rel_dirs[dir_key]
        rel_path = to_relative_path(f"{parent_path}/{name}" if parent_path else name)
        files_by_id[file_id.casefold()] = {"fileId": file_id, "path": rel_path, "bytes": size, "sequence": sequence}
        sequence_owners[sequence] = file_id

    cabinets: list[dict[str, Any]] = []
    cab_names: set[str] = set()
    last_seq = 0
    for row in sorted(media_rows, key=lambda r: parse_nonneg_int(str(r.get("LastSequence", "")), "Media.LastSequence")):
        boundary = parse_nonneg_int(str(row.get("LastSequence", "")), "Media.LastSequence")
        if boundary <= last_seq:
            raise PackageVerificationError("MSI Media.LastSequence values must be positive and strictly increasing.")
        cabinet = str(row.get("Cabinet", ""))
        match = EMBEDDED_CAB_RE.match(cabinet)
        if not match:
            raise PackageVerificationError("MSI Media rows must name safe embedded CAB streams.")
        cab_name = match.group(1)
        if re.search(r"(^|\.)\.($|\.)", cab_name) or cab_name.casefold() in cab_names:
            raise PackageVerificationError("MSI Media contains an unsafe or duplicate embedded CAB name.")
        cab_names.add(cab_name.casefold())
        cab_files = sorted(
            [item for item in files_by_id.values() if last_seq < item["sequence"] <= boundary],
            key=lambda item: item["sequence"],
        )
        if not cab_files:
            raise PackageVerificationError(f"MSI embedded CAB {cab_name} has no File rows.")
        cabinets.append(
            {
                "name": cab_name,
                "firstSequence": last_seq + 1,
                "lastSequence": boundary,
                "files": cab_files,
            }
        )
        last_seq = boundary

    assigned_ids = {f["fileId"] for cab in cabinets for f in cab["files"]}
    for item in files_by_id.values():
        if item["fileId"] not in assigned_ids:
            raise PackageVerificationError(f"MSI File {item['fileId']} is not assigned to an embedded CAB.")

    files_by_path: dict[str, dict[str, Any]] = {}
    for item in files_by_id.values():
        if item["path"].casefold() in files_by_path:
            raise PackageVerificationError(f"MSI File rows resolve to a duplicate install path: {item['path']}")
        files_by_path[item["path"].casefold()] = item

    return {"FilesById": files_by_id, "FilesByPath": files_by_path, "Cabinets": cabinets}


def find_7zip() -> str:
    found = shutil.which("7z")
    if found:
        return found
    fallback = Path(r"C:\Program Files\7-Zip\7z.exe")
    if fallback.is_file():
        return str(fallback)
    raise PackageVerificationError("7-Zip is required for read-only MSI cabinet payload verification.")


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
        raise PackageVerificationError("7-Zip could not execute during package payload verification.") from None
    return result.returncode, result.stdout, result.stderr


def parse_7zip_members(listing: str) -> list[dict[str, str]]:
    lines = listing.splitlines()
    start = -1
    for idx, line in enumerate(lines):
        if line.strip() == "----------":
            start = idx + 1
            break
    if start < 0:
        raise PackageVerificationError("7-Zip cabinet member listing is missing its member section.")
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
                raise PackageVerificationError("7-Zip cabinet listing has unrecognized member metadata.")
            key = match.group(1).strip()
            if key in record:
                raise PackageVerificationError("7-Zip cabinet listing has duplicate member metadata.")
            record[key] = match.group(2)
    return members


def assert_cabinet_members(members: Sequence[dict[str, str]], expected_files: Sequence[dict[str, Any]]) -> None:
    expected = {item["fileId"].casefold(): item for item in expected_files}
    seen: set[str] = set()
    for member in members:
        if "Path" not in member:
            raise PackageVerificationError("7-Zip CAB member has no path.")
        member_path = str(member["Path"])
        if not FILE_ID_RE.fullmatch(member_path) or member_path in (".", ".."):
            raise PackageVerificationError("Unsafe CAB member path; expected a simple MSI FileId.")
        fold = member_path.casefold()
        if fold in seen:
            raise PackageVerificationError("CAB contains a duplicate MSI FileId.")
        seen.add(fold)
        if fold not in expected:
            raise PackageVerificationError(f"CAB contains an unexpected MSI FileId: {member_path}")
        if member_path != expected[fold]["fileId"]:
            raise PackageVerificationError(f"CAB FileId casing differs from MSI File table: {member_path}")
        for key, value in member.items():
            if re.search(r"link|reparse", key, re.IGNORECASE) and value not in ("", "-"):
                raise PackageVerificationError("CAB links and reparse members are forbidden.")
            if key in ("Mode", "Attributes") and LINK_MODE_RE.search(value):
                raise PackageVerificationError("CAB links and reparse members are forbidden.")
        if member.get("Folder") == "+" or member.get("Attributes", "").startswith("D"):
            raise PackageVerificationError("CAB members must be files, not directories.")
        size = parse_nonneg_int(str(member.get("Size", "")), f"CAB size for {member_path}")
        if size != int(expected[fold]["bytes"]):
            raise PackageVerificationError(f"CAB member size differs from MSI File table: {member_path}")
    if len(seen) != len(expected):
        raise PackageVerificationError("CAB is missing one or more MSI FileIds.")


def _default_msi_reader(msi_path: Path) -> dict[str, list[dict[str, str]]]:
    if os.name != "nt":
        raise PackageVerificationError("Windows package verification requires native Windows.")
    try:
        with warnings.catch_warnings():
            warnings.simplefilter("ignore", DeprecationWarning)
            import msilib  # type: ignore[import-not-found]
    except ImportError:
        return _read_msi_via_com(msi_path)

    queries = {
        "DirectoryRows": ("SELECT `Directory`, Directory_Parent, DefaultDir FROM `Directory`", ("Directory", "Directory_Parent", "DefaultDir")),
        "ComponentRows": ("SELECT Component, Directory_, KeyPath FROM Component", ("Component", "Directory_", "KeyPath")),
        "FileRows": ("SELECT `File`, Component_, FileName, FileSize, Sequence FROM `File`", ("File", "Component_", "FileName", "FileSize", "Sequence")),
        "MediaRows": ("SELECT DiskId, LastSequence, Cabinet FROM Media", ("DiskId", "LastSequence", "Cabinet")),
    }
    try:
        db = msilib.OpenDatabase(str(msi_path), msilib.MSIDBOPEN_READONLY)
        try:
            output: dict[str, list[dict[str, str]]] = {}
            for key, (sql, cols) in queries.items():
                view = db.OpenView(sql)
                view.Execute(None)
                rows: list[dict[str, str]] = []
                try:
                    while (rec := view.Fetch()) is not None:
                        rows.append({col: str(rec.GetString(idx + 1)) for idx, col in enumerate(cols)})
                finally:
                    view.Close()
                output[key] = rows
            return output
        finally:
            db.Close()
    except Exception:
        raise PackageVerificationError("Could not read Windows Installer tables read-only via msilib.") from None


def _read_msi_via_com(msi_path: Path) -> dict[str, list[dict[str, str]]]:
    script = (
        "$ErrorActionPreference='Stop';"
        "$i=New-Object -ComObject WindowsInstaller.Installer;"
        "$d=$i.OpenDatabase($env:HANDY_MSI_PATH,0);"
        "function Q($s,$c){$v=$d.OpenView($s);$null=$v.Execute();$o=@();"
        "while($null -ne ($r=$v.Fetch())){$h=[ordered]@{};"
        "for($k=0;$k -lt $c.Count;$k++){$h[$c[$k]]=[string]$r.StringData($k+1)};$o+=[pscustomobject]$h};$o};"
        "[ordered]@{"
        "DirectoryRows=@(Q 'SELECT `Directory`, Directory_Parent, DefaultDir FROM `Directory`' @('Directory','Directory_Parent','DefaultDir'));"
        "ComponentRows=@(Q 'SELECT Component, Directory_, KeyPath FROM Component' @('Component','Directory_','KeyPath'));"
        "FileRows=@(Q 'SELECT `File`, Component_, FileName, FileSize, Sequence FROM `File`' @('File','Component_','FileName','FileSize','Sequence'));"
        "MediaRows=@(Q 'SELECT DiskId, LastSequence, Cabinet FROM Media' @('DiskId','LastSequence','Cabinet'))"
        "} | ConvertTo-Json -Depth 6 -Compress"
    )
    env = {**os.environ, "HANDY_MSI_PATH": str(msi_path)}
    result = subprocess.run(
        ["powershell.exe", "-NoProfile", "-Command", script],
        env=env,
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=False,
        creationflags=_creation_flags(),
    )
    if result.returncode != 0:
        raise PackageVerificationError(
            "Could not read Windows Installer tables through the read-only WindowsInstaller.Installer COM interface."
        )
    try:
        return json.loads(result.stdout)
    except ValueError:
        raise PackageVerificationError(
            "WindowsInstaller.Installer COM interface returned invalid JSON."
        ) from None


def _path_within(path: Path, root: Path) -> bool:
    root_text = os.path.abspath(str(root)).rstrip("\\/")
    full_text = os.path.abspath(str(path))
    if os.name == "nt":
        return full_text.casefold() == root_text.casefold() or full_text.casefold().startswith(root_text.casefold() + "\\")
    return full_text == root_text or full_text.startswith(root_text + "/")


def assert_ignored_output(project_root: Path, output_dir: Path, git_runner: GitRunner | None = None) -> None:
    harness_root = Path(os.path.abspath(str(project_root / ".harness")))
    prefix = str(harness_root).rstrip("\\/") + os.sep
    out_text = str(output_dir)
    inside = out_text.casefold().startswith(prefix.casefold()) if os.name == "nt" else out_text.startswith(prefix)
    if not inside:
        raise PackageVerificationError("OutputDirectory must be a new child of this checkout .harness directory.")
    rel = os.path.relpath(output_dir, project_root).replace(os.sep, "/")
    runner = _project_root.default_git_runner if git_runner is None else git_runner
    code, _, _ = runner(project_root, ("check-ignore", "--quiet", "--no-index", "--", rel))
    if code != 0:
        raise PackageVerificationError("OutputDirectory is not ignored by this checkout; no verification output was created.")


def plan_package_verification(
    *,
    msi: str,
    portable_directory: str,
    output_directory: str,
    project_root: Path | None = None,
    git_runner: GitRunner | None = None,
) -> dict[str, Any]:
    root = REPO_ROOT if project_root is None else project_root
    msi_path = require_full_path(msi, "Msi")
    portable_path = require_full_path(portable_directory, "PortableDirectory")
    output_path = require_full_path(output_directory, "OutputDirectory")
    assert_no_links(msi_path)
    assert_no_links(portable_path)
    assert_no_links(output_path)
    if not msi_path.is_file():
        raise PackageVerificationError("Msi must name an existing file.")
    if not portable_path.is_dir():
        raise PackageVerificationError("PortableDirectory must name an existing directory.")
    if _path_within(msi_path, portable_path):
        raise PackageVerificationError("The MSI file must not be inside PortableDirectory.")
    if _path_within(output_path, portable_path) or _path_within(portable_path, output_path) or _path_within(output_path, msi_path):
        raise PackageVerificationError("OutputDirectory must not overlap either input path.")
    assert_ignored_output(root, output_path, git_runner=git_runner)
    if output_path.exists():
        raise PackageVerificationError(f"OutputDirectory must be fresh and absent; preserving it: {output_path}")
    return {
        "msi": str(msi_path),
        "portableDirectory": str(portable_path),
        "outputDirectory": str(output_path),
        "projectRoot": str(root),
    }


def verify_windows_package(
    *,
    msi: str,
    portable_directory: str,
    output_directory: str,
    project_root: Path | None = None,
    dry_run: bool = False,
    msi_reader: MsiReader = _default_msi_reader,
    sevenzip_path: str | None = None,
    sevenzip_runner: CommandRunner = default_7zip_runner,
    git_runner: GitRunner | None = None,
) -> dict[str, Any]:
    plan = plan_package_verification(
        msi=msi,
        portable_directory=portable_directory,
        output_directory=output_directory,
        project_root=project_root,
        git_runner=git_runner,
    )
    if dry_run:
        return {"dryRun": True, **plan}

    msi_path = Path(plan["msi"])
    portable_path = Path(plan["portableDirectory"])
    output_path = Path(plan["outputDirectory"])

    portable_files = list_tree_files(portable_path)
    if not portable_files:
        raise PackageVerificationError("PortableDirectory contains no files.")
    portable_by_path = {item["path"].casefold(): item for item in portable_files}
    portable_manifest_hash = compute_portable_manifest_hash(portable_files)
    msi_hash = _sha256_file(msi_path)
    msi_bytes = msi_path.stat().st_size

    metadata = msi_reader(msi_path)
    package = build_msi_file_map(metadata)
    files_by_path = package["FilesByPath"]
    if len(files_by_path) != len(portable_by_path):
        raise PackageVerificationError(
            f"MSI and portable file counts differ (MSI={len(files_by_path)}, portable={len(portable_by_path)})."
        )
    for key, entry in files_by_path.items():
        if key not in portable_by_path:
            raise PackageVerificationError(f"Portable package is missing MSI file: {entry['path']}")
        portable_file = portable_by_path[key]
        if portable_file["path"] != entry["path"]:
            raise PackageVerificationError(f"Portable file path casing differs from MSI: {entry['path']}")
        if portable_file["bytes"] != entry["bytes"]:
            raise PackageVerificationError(f"Portable file size differs from MSI File table: {entry['path']}")
    for key, portable_file in portable_by_path.items():
        if key not in files_by_path:
            raise PackageVerificationError(f"Portable package has an extra file: {portable_file['path']}")

    seven_zip = sevenzip_path if sevenzip_path is not None else find_7zip()
    assert_no_links(seven_zip)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    assert_no_links(output_path.parent)
    output_path.mkdir(exist_ok=False)
    cabinet_root = output_path / "cabinets"
    cabinet_root.mkdir(exist_ok=False)

    verified_files: list[dict[str, Any]] = []
    total_bytes = 0
    for cabinet in package["Cabinets"]:
        safe_cab = to_relative_path(cabinet["name"])
        if "/" in safe_cab:
            raise PackageVerificationError("MSI embedded cabinet names must be single file names.")
        cab_dir = cabinet_root / Path(safe_cab).stem
        stream_dir = cab_dir / "stream"
        payload_dir = cab_dir / "payload"
        stream_dir.mkdir(parents=True, exist_ok=False)
        payload_dir.mkdir(parents=True, exist_ok=False)

        code, _, _ = sevenzip_runner([seven_zip, "x", "-y", "-spd", "-mmt=2", f"-o{stream_dir}", "--", str(msi_path), safe_cab])
        if code != 0:
            raise PackageVerificationError(f"7-Zip failed during package payload verification (exit {code}).")
        cab_path = stream_dir / safe_cab
        assert_no_links(cab_path)
        if not cab_path.is_file():
            raise PackageVerificationError(f"7-Zip did not extract embedded CAB stream: {safe_cab}")
        stream_files = list_tree_files(stream_dir)
        if len(stream_files) != 1 or stream_files[0]["path"] != safe_cab:
            raise PackageVerificationError(f"7-Zip extracted unexpected files from MSI stream {safe_cab}.")

        code, listing, _ = sevenzip_runner([seven_zip, "l", "-slt", "--", str(cab_path)])
        if code != 0:
            raise PackageVerificationError(f"7-Zip failed during package payload verification (exit {code}).")
        members = parse_7zip_members(listing)
        assert_cabinet_members(members, cabinet["files"])
        member_names = [m["Path"] for m in members]
        code, _, _ = sevenzip_runner([seven_zip, "x", "-y", "-spd", "-mmt=2", f"-o{payload_dir}", "--", str(cab_path), *member_names])
        if code != 0:
            raise PackageVerificationError(f"7-Zip failed during package payload verification (exit {code}).")

        extracted_files = list_tree_files(payload_dir)
        if len(extracted_files) != len(cabinet["files"]):
            raise PackageVerificationError(f"7-Zip extracted an unexpected number of files from {safe_cab}.")
        extracted_by_id: dict[str, dict[str, Any]] = {}
        for item in extracted_files:
            if "/" in item["path"]:
                raise PackageVerificationError(f"7-Zip extracted a non-FileId path from {safe_cab}.")
            extracted_by_id[item["path"].casefold()] = item
        for expected in cabinet["files"]:
            ekey = expected["fileId"].casefold()
            if ekey not in extracted_by_id:
                raise PackageVerificationError(f"7-Zip did not extract MSI FileId {expected['fileId']}.")
            extracted = extracted_by_id[ekey]
            if extracted["path"] != expected["fileId"]:
                raise PackageVerificationError(f"Extracted MSI FileId casing differs: {expected['fileId']}")
            if extracted["bytes"] != expected["bytes"]:
                raise PackageVerificationError(f"Extracted MSI payload size differs from File table: {expected['path']}")
            portable_file = portable_by_path[expected["path"].casefold()]
            if extracted["sha256"] != portable_file["sha256"]:
                raise PackageVerificationError(f"MSI payload bytes differ from portable file: {expected['path']}")
            total_bytes += expected["bytes"]
            verified_files.append(
                {
                    "path": expected["path"],
                    "fileId": expected["fileId"],
                    "bytes": expected["bytes"],
                    "portableSha256": portable_file["sha256"],
                    "msiPayloadSha256": extracted["sha256"],
                    "verified": True,
                }
            )

    if len(verified_files) != len(portable_files):
        raise PackageVerificationError("MSI embedded CAB payload did not verify every portable file exactly once.")

    report = {
        "schemaVersion": 1,
        "result": "passed",
        "scope": "Read-only comparison of the MSI File table and embedded CAB payload with the supplied portable directory.",
        "sourceMsi": {"sha256": msi_hash, "bytes": msi_bytes},
        "portableManifest": {
            "sha256": portable_manifest_hash,
            "format": "SHA-256 of UTF-8 path<TAB>bytes<TAB>sha256 rows sorted by path ordinal-ignore-case, LF terminated.",
            "fileCount": len(portable_files),
            "totalBytes": sum(item["bytes"] for item in portable_files),
        },
        "exactFileVerification": {
            "fileSetMatch": True,
            "fileCount": len(verified_files),
            "totalBytes": total_bytes,
            "files": verified_files,
        },
        "installationPerformed": False,
        "applicationLaunched": False,
        "installedAcceptancePerformed": False,
    }
    summary_path = output_path / "verification.json"
    assert_no_links(summary_path)
    with summary_path.open("x", encoding="utf-8", newline="\n") as handle:
        handle.write(json.dumps(report, indent=2, ensure_ascii=False) + "\n")
    return report


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Verify Windows MSI File/CAB payload against portable directory.")
    parser.add_argument("--msi", required=True, help="Absolute path to the MSI file.")
    parser.add_argument("--portable-directory", required=True, help="Absolute path to the portable directory.")
    parser.add_argument("--output-directory", required=True, help="Fresh ignored path under .harness/.")
    parser.add_argument("--dry-run", action="store_true", help="Validate inputs without creating output or running 7z.")
    parser.add_argument("--json", action="store_true", help="Emit JSON report.")
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        report = verify_windows_package(
            msi=args.msi,
            portable_directory=args.portable_directory,
            output_directory=args.output_directory,
            dry_run=args.dry_run,
        )
    except (OSError, ValueError, PackageVerificationError, _project_root.InvalidProjectRoot) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1
    if args.json or args.dry_run:
        print(json.dumps(report, indent=2, ensure_ascii=False))
    else:
        ev = report["exactFileVerification"]
        print(f"Exact MSI payload match: {ev['fileCount']} files, {ev['totalBytes']} bytes.")
        print(f"Summary: {Path(args.output_directory) / 'verification.json'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
