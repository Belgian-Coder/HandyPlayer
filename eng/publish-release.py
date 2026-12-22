"""Turn the two CI drafts of a tagged commit into the public release v<version>.

    python -B eng/publish-release.py 1.1.6            publish
    python -B eng/publish-release.py 1.1.6 --check    only check the drafts

Steps: find the drafts of the tagged commit, download them, compare size and SHA-256 with their manifest,
create the release from RELEASE-NOTES.md of that commit, and compare GitHub's own digest of every uploaded
file. An existing release is only checked, never changed. The drafts stay until you delete them.
Needs git and an authenticated gh. Expected time: about 2 minutes.
"""
import argparse, hashlib, json, subprocess, sys, tempfile, time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REPO = "Belgian-Coder/HandyPlayer"
DRAFTS = ("ci-test-win-x64-candidate-{sha}", "ci-test-osx-arm64-{sha}")
PACKAGES = ("win-x64.zip", "win-x64.msi", "mac-arm64.zip", "mac-arm64.dmg")


def run(*argv, timeout=1800):
    result = subprocess.run(argv, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", timeout=timeout)
    if result.returncode:
        sys.exit(f"FAILED: {' '.join(argv[:4])} ...\n{result.stderr.strip()}")
    return result.stdout


def releases():
    pages = json.loads(run("gh", "api", "--paginate", "--slurp", f"repos/{REPO}/releases?per_page=100"))
    return [release for page in pages for release in page]


def check(release, wanted):
    """Compare GitHub's size and digest of each file with what the build produced."""
    actual = {a["name"]: (a["size"], a.get("digest")) for a in release["assets"]}
    if extra := set(actual) - set(wanted):
        sys.exit(f"FAILED: {release['tag_name']} has files that this build did not make: {sorted(extra)}")
    for name, (size, sha) in wanted.items():
        if actual.get(name) != (size, f"sha256:{sha}"):
            sys.exit(f"FAILED: {release['tag_name']} has a different or missing {name}: {actual.get(name)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("version")
    parser.add_argument("--check", action="store_true", help="check the drafts, publish nothing")
    args = parser.parse_args()
    started, tag = time.monotonic(), f"v{args.version}"
    sha = run("git", "rev-parse", f"{tag}^{{commit}}").strip()
    run("git", "merge-base", "--is-ancestor", sha, "origin/main")
    notes = run("git", "show", f"{sha}:RELEASE-NOTES.md").removeprefix("\ufeff")
    if not notes.startswith(f"# HandyPlayer {args.version}\n"):
        sys.exit(f"FAILED: RELEASE-NOTES.md of {tag} is not about {args.version}")

    found = releases()
    known = {r["tag_name"]: r for r in found}
    wanted, files = {}, []
    (ROOT / ".harness").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="release-", dir=ROOT / ".harness") as temp:
        for pattern in DRAFTS:
            drafts = [r for r in found if r["tag_name"] == pattern.format(sha=sha)]
            if len(drafts) != 1:
                sys.exit(f"FAILED: {len(drafts)} drafts {pattern.format(sha=sha)}, expected one")
            draft = drafts[0]
            folder = Path(temp) / draft["tag_name"][:20]
            run("gh", "release", "download", draft["tag_name"], "-R", REPO, "-D", str(folder))
            manifest = json.loads((folder / "draft-manifest.json").read_text(encoding="utf-8"))
            if manifest["sourceSha"] != sha:
                sys.exit(f"FAILED: {draft['tag_name']} was built from {manifest['sourceSha']}")
            for item in manifest["artifacts"]:
                data = (folder / item["name"]).read_bytes()
                if len(data) != item["size"] or hashlib.sha256(data).hexdigest() != item["sha256"]:
                    sys.exit(f"FAILED: {item['name']} does not match its manifest")
                if "HandyPlayer-" in item["name"] and f"-{args.version}-" not in item["name"]:
                    sys.exit(f"FAILED: {item['name']} is not version {args.version}")
                wanted[item["name"]] = (item["size"], item["sha256"])
                files.append(str(folder / item["name"]))
        if missing := [name for name in PACKAGES if f"HandyPlayer-{args.version}-{name}" not in wanted]:
            sys.exit(f"FAILED: the drafts have no {', '.join(missing)}")
        print(f"Drafts match their manifests: {len(wanted)} files from {sha[:12]}")
        if args.check:
            return
        if tag not in known:
            notes_file = Path(temp) / "notes.md"
            notes_file.write_text(notes, encoding="utf-8")
            run("gh", "release", "create", tag, *files, "-R", REPO, "--verify-tag", "--latest",
                "--title", f"HandyPlayer {args.version}", "--notes-file", str(notes_file))
    published = next(r for r in releases() if r["tag_name"] == tag)
    check(published, wanted)
    if published["draft"]:
        sys.exit(f"FAILED: {tag} is still a draft")
    print(f"Published and checked: {published['html_url']} ({time.monotonic() - started:.0f} s)")


if __name__ == "__main__":
    main()
