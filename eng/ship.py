"""Release the commit of this checkout: validate, push main, tag, wait for the build, publish and start it once.

    python -B eng/ship.py            all steps (about 12 minutes on free machines)

The version comes from HandyPlaylistPlayer.App.csproj and must be the title of RELEASE-NOTES.md. It stops at the
first step that fails, before anything is pushed when validation fails. Run it again to continue: a tag that is
already on this commit skips the steps before it. Needs git and an authenticated gh. Run it in the background.
"""
import json, re, subprocess, sys, time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REPO = "Belgian-Coder/HandyPlayer"
START = time.monotonic()


def run(*argv, cwd=ROOT, timeout=7500):
    """Run a step with its output visible; stop when it fails."""
    print(f"[{time.strftime('%H:%M:%S')}] {' '.join(map(str, argv))}", flush=True)
    if code := subprocess.run(argv, cwd=cwd, timeout=timeout).returncode:
        sys.exit(f"FAILED (exit {code}) after {time.monotonic() - START:.0f} s: {' '.join(map(str, argv))}")


def ask(*argv, check=True):
    result = subprocess.run(argv, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", timeout=300)
    if check and result.returncode:
        sys.exit(f"FAILED: {' '.join(argv)}\n{result.stderr.strip()}")
    return result.stdout.strip()


def build_run(tag, commit):
    for _ in range(24):
        runs = json.loads(ask("gh", "run", "list", "-R", REPO, "--branch", tag, "--json", "databaseId,headSha"))
        if found := [r["databaseId"] for r in runs if r["headSha"] == commit]:
            return str(found[0])
        time.sleep(5)
    sys.exit(f"FAILED: GitHub started no build for {tag}")


def main():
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
    if not tagged:
        if subprocess.run(["git", "merge-base", "--is-ancestor", "origin/main", "HEAD"], cwd=ROOT).returncode:
            sys.exit("FAILED: origin/main has commits that are not in this checkout; rebase first")
        run(sys.executable, "-B", "eng/build.py", "validate")
        run("git", "push", "origin", "HEAD:refs/heads/main")
        run("git", "tag", "-a", tag, "-m", f"HandyPlayer {version}")
    run("git", "push", "origin", f"refs/tags/{tag}")

    run("gh", "run", "watch", build_run(tag, commit), "-R", REPO, "--exit-status", "--interval", "30")
    run(sys.executable, "-B", "eng/publish-release.py", version)
    run("pwsh", "-NoProfile", "-File", "eng/smoke-windows.ps1", "-Version", version)
    print(f"Released {version} from {commit[:12]} in {(time.monotonic() - START) / 60:.0f} minutes")


if __name__ == "__main__":
    main()
