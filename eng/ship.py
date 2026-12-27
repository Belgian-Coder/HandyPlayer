"""Release the commit of this checkout: validate, push main, tag, wait for the build, publish and start it once.

    python -B eng/ship.py            all steps (about 12 minutes on free machines)

The version comes from HandyPlaylistPlayer.App.csproj and must be the title of RELEASE-NOTES.md. It stops at the
first step that fails, before anything is pushed when validation fails. Run it again to continue: a tag that is
already on this commit skips the steps before it, and a build that failed starts again. The Windows build must start
once before anything is public. Needs git and an authenticated gh.

Run it in the background and wait for it with factory.exe await, never with an own sleep or grep loop: the watch of the
factory sees only await. The first line it prints is the exact command. The steps are in .harness/ship.log, and the last
line there starts with SHIP ENDED, after a failure too. 124: still running, run the command again. 3: it was killed.
"""
import json, os, re, subprocess, sys, time
from contextlib import contextmanager
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REPO = "Belgian-Coder/HandyPlayer"
START = time.monotonic()
SCRIPT_TESTS = ("Harness", "Pipe", "Native", "Publish", "Release", "ReleaseEnvironment", "Draft", "Tools", "PackageVerification",
                "CacheRoot", "NuGetScratch", "MsiBenchmark", "Ship")
LOG = ROOT / ".harness/ship.log"
WAIT = f'D:/Projects/factory/factory.exe await "HandyPlayer" --file "{LOG.as_posix()}" --line "SHIP ENDED"'
log = None  # open for the whole run: await takes a silent file that nobody holds open for a dead run


def run(*argv, cwd=ROOT, timeout=7500):
    """Run a step with its output visible; stop when it fails."""
    step = f"[{time.strftime('%H:%M:%S')}] {' '.join(map(str, argv))}"
    print(step, flush=True)
    print(step, file=log, flush=True)
    if code := subprocess.run(argv, cwd=cwd, timeout=timeout).returncode:
        sys.exit(f"FAILED (exit {code}) after {time.monotonic() - START:.0f} s: {' '.join(map(str, argv))}")


def ask(*argv, check=True):
    result = subprocess.run(argv, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", timeout=300)
    if check and result.returncode:
        sys.exit(f"FAILED: {' '.join(argv)}\n{result.stderr.strip()}")
    return result.stdout.strip()


def build_run(tag, commit):
    for _ in range(24):
        runs = json.loads(ask("gh", "run", "list", "-R", REPO, "--branch", tag, "--json", "databaseId,headSha,status,conclusion"))
        if found := [r for r in runs if r["headSha"] == commit]:
            number = str(found[0]["databaseId"])
            if found[0]["status"] == "completed" and found[0]["conclusion"] != "success":
                run("gh", "run", "rerun", number, "-R", REPO, "--failed")
                time.sleep(10)  # until GitHub shows it as started
            return number
        time.sleep(5)
    sys.exit(f"FAILED: GitHub started no build for {tag}")


def release():
    project = (ROOT / "src/HandyPlaylistPlayer.App/HandyPlaylistPlayer.App.csproj").read_text(encoding="utf-8-sig")
    version = re.search(r"<Version>([^<]+)</Version>", project).group(1)
    title = (ROOT / "RELEASE-NOTES.md").read_text(encoding="utf-8-sig").splitlines()[0]
    if title != f"# HandyPlayer {version}":
        sys.exit(f"FAILED: the project is version {version}, but RELEASE-NOTES.md starts with '{title}'")
    if ask("git", "status", "--porcelain"):
        sys.exit("FAILED: commit your changes first")
    tag, commit = f"v{version}", ask("git", "rev-parse", "HEAD")

    run("git", "fetch", "--tags", "origin")
    tagged = ask("git", "rev-parse", "--verify", "--quiet", f"{tag}^{{commit}}", check=False)
    if tagged and tagged != commit:
        sys.exit(f"FAILED: {tag} is already on commit {tagged[:12]}")
    def is_in(old, new):
        return subprocess.run(["git", "merge-base", "--is-ancestor", old, new], cwd=ROOT).returncode == 0

    if not tagged or not is_in(commit, "origin/main"):
        if not is_in("origin/main", commit) and not is_in(commit, "origin/main"):
            sys.exit("FAILED: origin/main has commits that are not in this checkout; rebase first")
        for name in SCRIPT_TESTS:  # about three minutes; the validation does not run them
            run("pwsh", "-NoProfile", "-File", f"tests/{name}.Tests.ps1")
        # In no solution, so nothing else notices when they no longer compile.
        os.environ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false"  # a first run must not change the user PATH
        run("dotnet", "build", "benchmarks/HandyPlaylistPlayer.Benchmarks", "-c", "Release", "-m:2", "-nodeReuse:false", "-v", "q",
            "-p:HandyMultiTarget=true")
        run(sys.executable, "-B", "eng/build.py", "validate", timeout=4 * 3600)  # it can wait two hours for a machine
        if ask("git", "rev-parse", "HEAD") != commit:
            sys.exit("FAILED: this checkout has another commit now than the one that was validated")
        if not is_in(commit, "origin/main"):
            run("git", "push", "origin", f"{commit}:refs/heads/main")
    if not tagged:
        run("git", "tag", "-a", tag, commit, "-m", f"HandyPlayer {version}")
    run("git", "push", "origin", f"refs/tags/{tag}")

    run("gh", "run", "watch", build_run(tag, commit), "-R", REPO, "--exit-status", "--interval", "30", timeout=4 * 3600)
    run("pwsh", "-NoProfile", "-File", "eng/smoke-windows.ps1", "-Version", version, "-Commit", commit)
    run(sys.executable, "-B", "eng/publish-release.py", version)
    run("pwsh", "-NoProfile", "-File", "eng/smoke-windows.ps1", "-Version", version)
    return f"{version} from {commit[:12]} in {(time.monotonic() - START) / 60:.0f} minutes"


@contextmanager
def release_lock():
    with LOG.with_suffix(".lock").open("a+b") as owner:
        try:
            if os.name == "nt":
                import msvcrt
                owner.seek(0)
                msvcrt.locking(owner.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(owner, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as error:
            sys.exit(f"FAILED: cannot acquire release lock: {error}")
        yield


def main():
    global log
    LOG.parent.mkdir(exist_ok=True)
    with release_lock(), LOG.open("w", encoding="utf-8") as log:
        end = "FAILED: stopped before the end"
        try:
            print(f"Wait for this run with: {WAIT}", flush=True)
            released = release()
            print(f"Released {released}")
            end = f"released {released}"
        except BaseException as stop:
            end = str(stop.code) if isinstance(stop, SystemExit) else f"FAILED: {stop!r}"
            raise
        finally:
            print("SHIP ENDED:", " ".join(end.split()), file=log, flush=True)


if __name__ == "__main__":
    main()
