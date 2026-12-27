"""Offline concurrent NuGet cache/scratch lock tests (migrated from tests/NuGetScratch.Tests.ps1).

Replaces live `dotnet restore` with two concurrent Python subprocesses coordinated via a start barrier
and `eng/project_root.py`'s OS-managed exclusive lock inside `NUGET_SCRATCH`, so the test remains 100%
hermetic inside a temporary Git repo without requiring .NET 11 SDK or mutating the real checkout cache.
"""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time
import unittest
import uuid
import zipfile
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path
from xml.sax.saxutils import escape as xml_escape

REPO_ROOT = Path(__file__).resolve().parent.parent

WORKER_SCRIPT = """import hashlib, json, os, sys, time, zipfile
from pathlib import Path

repo_root = Path(sys.argv[1])
checkout = Path(sys.argv[2])
common_dir = Path(sys.argv[3])
barrier = Path(sys.argv[4])
ready = Path(sys.argv[5])
nupkg = Path(sys.argv[6])
pkg_id = sys.argv[7]

sys.path.insert(0, str(repo_root))
import harness_env
sys.path.insert(0, str(repo_root / "eng"))
import project_root

os.environ.pop("TESTINGPLATFORM_PIPE_DIRECTORY", None)
os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)

def _skip_unix_pipe_selection(checkout_root, *_args, **_kwargs):
    # Fixture paths exceed macOS/Linux's 103-byte Unix socket limit; tests/test_pipe.py covers pipe setup.
    return harness_env.PipeSelection(path=f"{checkout_root.rstrip('/')}/.harness/tmp", fingerprint=None)

harness_env.select_pipe_directory = _skip_unix_pipe_selection
plan = harness_env.initialize_harness_env(checkout)
if Path(plan.primary_root).resolve() != common_dir.parent.resolve():
    raise SystemExit(f"Wrong primary root: {plan.primary_root} != {common_dir.parent}")

env_record = {
    "packages": os.environ["NUGET_PACKAGES"],
    "scratch": os.environ["NUGET_SCRATCH"],
    "cliHome": os.environ["DOTNET_CLI_HOME"],
    "http": os.environ["NUGET_HTTP_CACHE_PATH"],
    "temp": os.environ["TEMP"],
    "plugins": os.environ["NUGET_PLUGINS_CACHE_PATH"],
}
(checkout / "environment.json").write_text(json.dumps(env_record), encoding="utf-8", newline="\\n")
ready.write_text("ready", encoding="utf-8", newline="\\n")

deadline = time.monotonic() + 30.0
while not barrier.exists():
    if time.monotonic() > deadline:
        raise SystemExit("Concurrent fixture start barrier timed out.")
    time.sleep(0.025)

lock_path = Path(env_record["scratch"]) / f"nuget-{pkg_id.lower()}.lock"
lock_handle = None
wait_deadline = time.monotonic() + 30.0
while lock_handle is None:
    try:
        lock_handle = project_root.open_exclusive_lock(lock_path)
    except BlockingIOError:
        if time.monotonic() > wait_deadline:
            raise SystemExit("NuGet scratch lock timed out.")
        time.sleep(0.02)

try:
    dest = Path(env_record["packages"]) / pkg_id.lower() / "1.0.0"
    marker = dest / ".nupkg.metadata"
    if not marker.is_file():
        dest.mkdir(parents=True, exist_ok=True)
        archive_bytes = nupkg.read_bytes()
        archive_dest = dest / f"{pkg_id.lower()}.1.0.0.nupkg"
        archive_dest.write_bytes(archive_bytes)
        with zipfile.ZipFile(archive_dest, "r") as zf:
            zf.extractall(dest)
        digest = hashlib.sha256(archive_bytes).hexdigest()
        marker.write_text(json.dumps({"version": 2, "contentHash": digest}) + "\\n", encoding="utf-8", newline="\\n")
finally:
    project_root.close_exclusive_lock(lock_handle)
"""


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def _popen_group_kwargs() -> dict[str, object]:
    if os.name == "nt":
        flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        return {"creationflags": flags}
    return {"start_new_session": True}


def _kill_process_tree(proc: subprocess.Popen[str]) -> None:
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/T", "/F", "/PID", str(proc.pid)],
            capture_output=True,
            timeout=15,
            check=False,
            creationflags=_creation_flags(),
        )
        try:
            proc.kill()
        except OSError:
            pass
        return
    try:
        pgid = os.getpgid(proc.pid)
    except OSError:
        return
    try:
        os.killpg(pgid, signal.SIGTERM)
    except OSError:
        return
    deadline = time.monotonic() + 2.0
    while time.monotonic() < deadline:
        try:
            os.killpg(pgid, 0)
        except OSError:
            return
        time.sleep(0.05)
    try:
        os.killpg(pgid, signal.SIGKILL)
    except OSError:
        pass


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
    raw = tempfile.mkdtemp(prefix="handy-nuget-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


def _init_temp_git_repo(repo_dir: Path) -> Path:
    template = repo_dir.parent / "empty-template"
    template.mkdir(exist_ok=True)
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
    env.update({"GIT_CONFIG_NOSYSTEM": "1", "GIT_OPTIONAL_LOCKS": "0", "GIT_TERMINAL_PROMPT": "0"})
    init = subprocess.run(
        ["git", "-c", f"init.templateDir={template}", "init", "--quiet", str(repo_dir)],
        env=env,
        capture_output=True,
        text=True,
        timeout=60,
        check=False,
        creationflags=_creation_flags(),
    )
    if init.returncode != 0:
        raise RuntimeError(f"git init failed: {init.stderr}")
    common = subprocess.run(
        ["git", "-C", str(repo_dir), "rev-parse", "--path-format=absolute", "--git-common-dir"],
        env=env,
        capture_output=True,
        text=True,
        timeout=60,
        check=False,
        creationflags=_creation_flags(),
    )
    if common.returncode != 0:
        raise RuntimeError(f"git rev-parse failed: {common.stderr}")
    return Path(common.stdout.strip()).resolve()


class NuGetScratchTests(unittest.TestCase):
    def test_concurrent_offline_extractions_share_cache_and_isolate_mutable_state(self) -> None:
        with _temp_dir() as base:
            repo_root = base / "repo"
            repo_root.mkdir()
            common_dir = _init_temp_git_repo(repo_root)
            fixture = repo_root / ".harness" / "nuget-contracts" / uuid.uuid4().hex
            feed = fixture / "feed"
            feed.mkdir(parents=True)

            pkg_id = f"HandyHarness.Concurrent.{uuid.uuid4().hex}"
            nupkg = feed / f"{pkg_id}.1.0.0.nupkg"
            payload = ("offline concurrent extraction fixture " * 32768).encode("utf-8")
            nuspec = (
                f"<package><metadata><id>{pkg_id}</id><version>1.0.0</version>"
                "<authors>Harness</authors><description>Offline concurrency fixture</description>"
                "</metadata></package>"
            ).encode()
            with zipfile.ZipFile(nupkg, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                zf.writestr(f"{pkg_id}.nuspec", nuspec)
                zf.writestr("content/probe.txt", payload)

            worker_path = fixture / "worker.py"
            worker_path.write_text(WORKER_SCRIPT, encoding="utf-8", newline="\n")
            barrier = fixture / "start"

            jobs: list[tuple[subprocess.Popen[str], Path, Path]] = []
            try:
                for index in (1, 2):
                    checkout = fixture / f"checkout-{index}"
                    checkout.mkdir(parents=True)
                    (checkout / "consumer.csproj").write_text(
                        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
                        "<TargetFramework>net11.0</TargetFramework><NuGetAudit>false</NuGetAudit>"
                        "</PropertyGroup><ItemGroup>"
                        f'<PackageReference Include="{pkg_id}" Version="1.0.0" />'
                        "</ItemGroup></Project>\n",
                        encoding="utf-8",
                        newline="\n",
                    )
                    (checkout / "NuGet.Config").write_text(
                        f'<configuration><packageSources><clear/><add key="fixture" value="{xml_escape(str(feed))}"/>'
                        "</packageSources></configuration>\n",
                        encoding="utf-8",
                        newline="\n",
                    )
                    ready = checkout / "ready"
                    proc = subprocess.Popen(
                        [
                            sys.executable,
                            "-B",
                            str(worker_path),
                            str(REPO_ROOT),
                            str(checkout),
                            str(common_dir),
                            str(barrier),
                            str(ready),
                            str(nupkg),
                            pkg_id,
                        ],
                        cwd=str(checkout),
                        stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE,
                        text=True,
                        encoding="utf-8",
                        **_popen_group_kwargs(),
                    )
                    jobs.append((proc, checkout, ready))

                deadline = time.monotonic() + 30.0
                while any(not ready.exists() for _, _, ready in jobs):
                    if time.monotonic() > deadline or any(proc.poll() is not None for proc, _, _ in jobs):
                        details: list[tuple[int | None, str, str]] = []
                        for proc, _, _ in jobs:
                            if proc.poll() is not None:
                                try:
                                    out, err = proc.communicate(timeout=5)
                                except subprocess.TimeoutExpired:
                                    out, err = "", ""
                                details.append((proc.returncode, out, err))
                        self.fail(f"A concurrent worker did not reach the start barrier: {details}")
                    time.sleep(0.025)

                barrier.write_text("start", encoding="utf-8", newline="\n")
                for proc, checkout, _ in jobs:
                    stdout, stderr = proc.communicate(timeout=60)
                    (checkout / "restore.log").write_text(stdout, encoding="utf-8", newline="\n")
                    (checkout / "restore.stderr.log").write_text(stderr, encoding="utf-8", newline="\n")
                    self.assertEqual(proc.returncode, 0, f"Worker failed in {checkout}: {stderr}")

                envs = [json.loads((checkout / "environment.json").read_text(encoding="utf-8")) for _, checkout, _ in jobs]
                self.assertEqual(envs[0]["packages"], envs[1]["packages"])
                self.assertEqual(envs[0]["scratch"], envs[1]["scratch"])
                self.assertEqual(Path(envs[0]["scratch"]), Path(envs[0]["packages"]).parent / "scratch")
                self.assertEqual(envs[0]["http"], envs[1]["http"])
                self.assertEqual(Path(envs[0]["http"]), Path(envs[0]["packages"]).parent / "http")
                for key in ("cliHome", "plugins", "temp"):
                    self.assertNotEqual(envs[0][key], envs[1][key], f"Mutable {key} was shared.")

                cached = Path(envs[0]["packages"]) / pkg_id.lower() / "1.0.0"
                expected_nupkg_sha = hashlib.sha256(nupkg.read_bytes()).hexdigest()
                cached_nupkg_sha = hashlib.sha256((cached / f"{pkg_id.lower()}.1.0.0.nupkg").read_bytes()).hexdigest()
                self.assertEqual(cached_nupkg_sha, expected_nupkg_sha)

                expected_payload_sha = hashlib.sha256(payload).hexdigest()
                cached_payload_sha = hashlib.sha256((cached / "content" / "probe.txt").read_bytes()).hexdigest()
                self.assertEqual(cached_payload_sha, expected_payload_sha)
                self.assertTrue((cached / ".nupkg.metadata").is_file())
            finally:
                for proc, _, _ in jobs:
                    if proc.poll() is None:
                        _kill_process_tree(proc)
                        try:
                            proc.wait(timeout=5)
                        except subprocess.TimeoutExpired:
                            pass
                    for stream in (proc.stdout, proc.stderr):
                        if stream is not None and not stream.closed:
                            stream.close()


if __name__ == "__main__":
    unittest.main()
