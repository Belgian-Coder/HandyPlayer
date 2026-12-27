"""Offline unit tests for eng/ship.py release orchestration (migrated from tests/Ship.Tests.ps1)."""

from __future__ import annotations

import fnmatch
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent

DRIVER_SCRIPT = """import subprocess, sys, types
sys.path.insert(0, sys.argv[1] + "/eng")
import ship

def fake(argv, **_):
    words = [str(a) for a in argv]
    out = ""
    if words[:2] == ["git", "rev-parse"]:
        out = "" if "--verify" in words else "a" * 40
    if words[:3] == ["gh", "run", "list"]:
        out = '[{"databaseId": 1, "headSha": "%s", "status": "completed", "conclusion": "success"}]' % ("a" * 40)
    code = 1 if sys.argv[2] == "fail" and any("validate" == w for w in words) else 0
    if words[:2] == ["git", "merge-base"]:
        code = 0 if words[-2] != "origin/main" else 1
    return types.SimpleNamespace(returncode=code, stdout=out, stderr="")

ship.subprocess.run = fake
if sys.argv[2] == "overlap":
    ship.LOG.parent.mkdir(exist_ok=True)
    ship.LOG.write_text("active run\\n", encoding="utf-8")
    with ship.release_lock():
        try:
            ship.main()
        except SystemExit as error:
            assert "release lock" in str(error)
        else:
            raise AssertionError("second release was admitted")
        assert ship.LOG.read_text(encoding="utf-8") == "active run\\n"
    sys.exit(0)

ship.main()
"""


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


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
    raw = tempfile.mkdtemp(prefix="handy-ship-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


class ShipTests(unittest.TestCase):
    def _prepare_fixture(self, work: Path) -> Path:
        (work / "eng").mkdir(parents=True)
        (work / "src" / "HandyPlaylistPlayer.App").mkdir(parents=True)
        shutil.copy2(REPO_ROOT / "eng" / "ship.py", work / "eng" / "ship.py")
        (work / "src" / "HandyPlaylistPlayer.App" / "HandyPlaylistPlayer.App.csproj").write_text(
            "<Project><Version>9.9.9</Version></Project>\n",
            encoding="utf-8",
            newline="\n",
        )
        driver = work / "driver.py"
        driver.write_text(DRIVER_SCRIPT, encoding="utf-8", newline="\n")
        return driver

    def _run_driver(self, driver: Path, work: Path, case_name: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, "-B", str(driver), work.as_posix(), case_name],
            cwd=str(work),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=60,
            check=False,
            creationflags=_creation_flags(),
        )

    def test_pass_fail_and_early_exit_log_contract(self) -> None:
        cases = (
            ("pass", "9.9.9", 0, "SHIP ENDED: released 9.9.9 *"),
            ("fail", "9.9.9", 1, "SHIP ENDED: FAILED (exit 1)*validate*"),
            ("early", "1.0.0", 1, "SHIP ENDED: FAILED: the project is version 9.9.9*"),
        )
        with _temp_dir() as work:
            driver = self._prepare_fixture(work)
            log_path = work / ".harness" / "ship.log"
            expected_wait = (
                f'D:/Projects/factory/factory.exe await "HandyPlayer" '
                f'--file "{log_path.as_posix()}" --line "SHIP ENDED"'
            )
            for name, notes_version, expected_code, end_pattern in cases:
                with self.subTest(case=name):
                    (work / "RELEASE-NOTES.md").write_text(
                        f"# HandyPlayer {notes_version}\n",
                        encoding="utf-8",
                        newline="\n",
                    )
                    proc = self._run_driver(driver, work, name)
                    self.assertEqual(
                        proc.returncode,
                        expected_code,
                        f"{name}: stdout={proc.stdout!r} stderr={proc.stderr!r}",
                    )
                    first_line = proc.stdout.splitlines()[0]
                    self.assertIn(expected_wait, first_line)
                    lines = log_path.read_text(encoding="utf-8").splitlines()
                    self.assertTrue(
                        fnmatch.fnmatchcase(lines[-1], end_pattern),
                        f"{name}: log ended with {lines[-1]!r}, expected pattern {end_pattern!r}",
                    )
                    end_lines = [line for line in lines if "SHIP ENDED" in line]
                    self.assertEqual(len(end_lines), 1)
                    if name != "early":
                        self.assertTrue(any("eng/build.py validate" in line for line in lines))

    def test_overlapping_release_refused_without_damaging_active_log(self) -> None:
        with _temp_dir() as work:
            driver = self._prepare_fixture(work)
            (work / "RELEASE-NOTES.md").write_text("# HandyPlayer 9.9.9\n", encoding="utf-8", newline="\n")
            proc = self._run_driver(driver, work, "overlap")
            self.assertEqual(proc.returncode, 0, f"overlap failed: stdout={proc.stdout!r} stderr={proc.stderr!r}")
            self.assertEqual((work / ".harness" / "ship.log").read_text(encoding="utf-8"), "active run\n")


if __name__ == "__main__":
    unittest.main()
