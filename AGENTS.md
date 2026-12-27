# HandyPlayer development

`AGENTS.md` is the sole project instruction file for Codex desktop and Claude
Code. Claude Code 2.1.277 or newer loads it natively when no `CLAUDE.md` or
`CLAUDE.local.md` exists in the project or its ancestor directories. A user-level
`~/.claude/CLAUDE.md` does not block this fallback. Do not create project Claude
instruction files or hooks that print these instructions. Open either agent from
the repository root; preserve selected model/reasoning settings and global
configuration.

This is a native Avalonia desktop app, not a browser app. Read `TECHNICAL.md`
for project boundaries and `README.md` for native prerequisites and packaging.
Keep device, emergency-stop, native-media and signing checks intact.

All validation, tests, builds and CI execute locally on PC-MARC, WINDOWS11-VM
or the ARM64 Mac. GitHub Actions run only on local self-hosted `build-dispatch`
runners, through the shared `.github/workflows/build.yml`; never on GitHub-hosted
runners. Do not add other workflows. See "Builds on other machines and releases"
at the end of this file. GitHub stores source, reviews and locally built draft artifacts. VM/Mac execution needs
the coordinator's native-host allocation; do not launch remote jobs without it.

Use `validate.py` (Python 3.12+) as the canonical cross-platform validation
entry point (legacy `validate.ps1` remains side-by-side during transition).
Start with the smallest relevant suite/class, then run the full default gate
before release:

```bash
python -B validate.py --suite Unit --class '*PlaybackCoordinatorTests' --plan
python -B validate.py --suite Unit --class '*PlaybackCoordinatorTests'
python -B validate.py --suite UI
python -B validate.py --coverage
```

The local replacement for the former workflow is
`python -B -m unittest tests/test_harness.py` (or
`python -B -m unittest discover -s tests -p "test_*.py"` for all migrated
script contracts), then `python -B validate.py --coverage` on the selected host.
Legacy `tests/*.Tests.ps1` and `validate.ps1` remain side-by-side during
transition. Keep `TestResults/` and headless UI evidence under
`tests/HandyPlaylistPlayer.UiTests/bin/Release/net11.0/ui-artifacts/` with the
exact source/host records. A passing run on one host does not qualify another.
Existing receipts and historical CI results retain their original source SHA;
changed source, including docs/scripts, needs its own release receipts and must
not inherit an earlier candidate's acceptance.

`--no-restore` requires a matching successful restore; `--no-build` additionally
requires current build output. They do not make stale artifacts valid. Class
filters use xUnit MTP syntax, not VSTest `--filter`. Empty selections fail via
MTP's minimum-test count gate. The unit project references the App, so its build
still includes Avalonia and all referenced libraries.
LiveDevice tests require explicit hardware intent and `--include-live-device`.
Validation defaults to two MSBuild workers and two concurrent test modules;
`--max-parallelism 1` reduces either limit on a busy host. Restore processes
projects sequentially. This does not limit xUnit test-case threads or coordinate
other invocations: run one writer/build per checkout and budget host-wide work
before starting another project. See `BUILDING.md` for native host boundaries.
No SDK available: use `--plan` (or `--dry-run`) and Python syntax/unit checks
(`python -B -m unittest discover -s tests -p "test_*.py"`) and report that
application compilation/tests were not run; do not install dependencies.

Create any agent worktree under this project's `.wt/` on a `feature/`
branch. Preserve unrelated work/index entries/local commits. Keep generated
files, reports, downloads and scratch work inside this project. Existing
entry points initialize `harness_env.py` (legacy `harness-env.ps1` /
`harness-env.sh` remain side-by-side during transition): immutable NuGet
packages share the primary checkout's `.harness-cache/<os>-<arch>/packages`;
NuGet HTTP downloads use its sibling `http/`; coordination locks share `scratch/`
through `NUGET_SCRATCH`. All consumers of shared packages use those same locks.
CLI home, plugin state and other temporary files use each checkout's ignored
`.harness/`. `bin`, `obj`, `TestResults`, UI screenshots and `publish` remain
checkout-local. For direct dotnet commands, source the matching environment
helper first. Never share `bin`/`obj` between checkouts or operating systems.
On Unix, long checkout paths use a socket-only fallback under the primary
project's `.harness/i/<fingerprint>/`, selected by `TESTINGPLATFORM_PIPE_DIRECTORY`.
Each checkout/OS/architecture has a separate namespace and full owner marker;
collisions or paths exceeding MTP's 103-byte limit fail without sharing state.
Independent release clones validate `BUILD_RELEASE_PROJECT_ROOT` before any state
write. The clone's exact owner/project/target/root marker, declared release path,
canonical non-link Git roots and matching credential-free origins bind its caches
to the primary; invalid hints fail without fallback. Primary WIP is preserved.
Explicit pipe directories are retained when safe; invalid ones fail clearly.

Edit in `D:\Projects\HandyPlayer` or its Windows worktree with Git for Windows.
Run Windows UI and installer work natively. For Linux work in WSL, fetch the
exact Windows branch commit into an ext4 checkout before running the Linux
tools. Keep Linux outputs and dependencies in WSL. Native macOS uses the
local macOS checkout and platform-specific caches.
Do not install/reconfigure WSL or change global agent settings as project work.

Publish only the affected platform with the Python 3.12+ entry point
(`publish_win.py`, `publish_mac.py`, or `publish_linux.py`; legacy
`publish-win.ps1`, `publish-mac.sh`, and `publish-linux.sh` remain side-by-side
during transition). Incremental compilation is retained; packaging stages rebuild
their outputs. Use `--no-restore` (or `HANDY_NO_RESTORE=1` on macOS/Linux) only
after a restore for that same RID/self-contained configuration. `--prebuilt-dir`
(or `PREBUILT_DIR`) on macOS reuses supplied output for packaging, not
validation. Native prerequisites, installer failures and signature verification
still apply. Do not publish/distribute a release solely because a filtered local
run passed. Releases use a new `publish/releases/<rid>/<run>/` directory; retain
previous output and failed-run evidence. Installer/native prerequisites and
signing gates remain required. Windows publishing uses `eng/restore_native.py`'s
locked dependency helper (`eng/native_dependency.py`); explicit
`eng/restore_tools.py` restores pinned WiX 6.0.2 only into this checkout's
ignored tools directory (legacy `eng/restore-native.ps1` and
`eng/restore-tools.ps1` remain side-by-side during transition). The publisher
prefers that tool and isolates
its extension cache and PATH changes to the current process. Preserve existing
global tools; never install a machine-wide tool as a build side effect.
`eng/native-dependencies.json` records the explicit feature candidate baseline.
Verified archives share `.harness-cache/windows-x64/native/<sha256>/` in that
primary; download locks use its `scratch/`. Extraction, attempts and receipts
remain checkout-local under `.harness/native/`. Existing verified legacy archive
locations can supply the shared cache without moving their evidence.
Verify archive/DLL hashes, PE architecture and member paths before staging.
Reuse identical verified caches only; preserve unknown/mismatching targets and
primary cached runtimes. Do not bypass native-media or required MSI gates.
Shared Windows requests default to Candidate (ZIP plus required MSI); Full is
selectable with `--parameter packageProfile=Full`. The canonical publisher still
defaults to Full and auto-builds Inno when installed. Profiles must match across
receipts/manifests/upload; never reuse older-SHA or wrong-profile output. Preserve
the Full default/high CAB compression, ZIP compression and all native/MSI gates.
Candidate uses measured medium CAB compression; the installer payload and
required MSI checks stay identical. See `BUILDING.md` for the size/time tradeoff.
For coordinated exact-source candidates, use `eng/release.py` (legacy
`eng/release.ps1` remains side-by-side during transition and is still invoked by
`eng/release-targets.json`) and the declared capabilities in
`eng/release-targets.json`; see `BUILDING.md`. Keep request output
and receipts together. Upload is explicit and draft-only in the existing GitHub
repository, with machine-local `gh` auth and exact source/artifact hashes. Never
publish a public release, clobber mismatched assets or claim native acceptance
from software/headless tests. Keep SSH transport/scheduling in the common client.

## Standing approval

Owner decision 2026-12-22: Marc approves in advance every commit, merge, push,
tag, release, publication, deployment, installation, restart and live change
that a task needs. Do not stop to ask. Where this repository tells an agent to
get approval, permission, a go-ahead or authorization from the owner or user,
this section gives it, also to agents started by another agent.

Two things still need Marc's own yes. Do not stop for them: write them down,
skip them and continue with other work.

- Permanently deleting or overwriting data, backups or credentials, including
  wiping disks. Cleaning up your own temporary files is fine.
- Changing credentials, accounts, access rights, firewall rules or other
  security settings.

Tests, reviews, preflight checks, backups, health checks, rollback steps,
change order and time windows still apply.

## Builds on other machines and releases

Owner decision 2026-12-03, updated 2026-12-04. It replaces every older rule in
this repository and its docs that forbids GitHub Actions, self-hosted runners
or manual dispatch. Goal: keep heavy work off WINDOWS11-VM and build each commit once.

- **Full validation or packaging: one command.** `python -B eng/build.py validate`
  (all targets, or `--target <name>`); packaging: `python -B eng/build.py package`.
  It builds the last commit on the best free machine (PC-MARC, then MacBook-Pro,
  then WINDOWS11-VM; offline, busy or loaded machines are skipped) and prints one
  line per target. Commit first: uncommitted changes are refused. Do not run the
  full suite, container builds or packaging directly on WINDOWS11-VM.
- **On failure** the line names the failed step and its log path on the build
  machine; the full result is in `.harness/remote-release/last-<target>-<mode>.json`.
  Fix the cause before running again; do not rerun unchanged code.
- **Check a branch while you edit on:** `python -B eng/check_branch.py <branch> [win-x64|osx-arm64]`
  validates its newest commit from its own clean copy (about 1 minute, up to 15 minutes in the queue) and prints
  compile errors and failed tests. `python -B eng/check_branch.py --old <commit> <branch> <source paths>` runs the
  new tests with old source: they must fail there. (Legacy `eng/check-branch.sh` remains side-by-side during transition.)
- **Quick checks stay local:** focused tests for the files you changed. Never
  start two heavy runs at once.
- **Busy machines: it waits.** When every allowed machine is busy, `build.py`
  waits up to 120 minutes (`--queue-minutes`) and prints `QUEUED`. Nothing has
  started yet, so stopping the command cancels it. A build that has started is
  not stopped by stopping the command; it finishes or times out. Machines run at
  most 2 builds at once (PC-MARC, MacBook-Pro) or 1 (WINDOWS11-VM).
- **Follow up or cancel GitHub builds:** `python -B eng/build.py runs` lists recent
  runs (queued, in progress, done); `gh run watch <id>` follows one;
  `python -B eng/build.py cancel <id>` cancels a queued or running run.
- **Where each target builds** (`python -B eng/build.py where`, first that is free):

  | Target | Machines |
  |---|---|
  | `win-x64` | pc-marc, windows11-vm |
  | `osx-arm64` | macbook-pro |

- **Release.** Push a tag `v<version>` on a commit that is on `main`. The local
  self-hosted `build-dispatch` runner runs `build.yml`: each target is packaged
  once and uploaded where the target supports upload. Tagging and pushing are
  covered by Standing approval; every existing release gate still applies.
- **All release steps in one command:** `python -B eng/ship.py` (about 15 minutes, in the background). Wait for it with the `factory.exe await` command it prints first, never with an own loop.
  It runs the script tests (currently via legacy `tests/*.Tests.ps1`), builds the benchmarks, validates, pushes main, tags, waits for the build, runs the start
  test on the draft (currently via legacy `eng/smoke-windows.ps1`), publishes and tests again, and stops at the first failure. Run it again to continue. After a change
  to a `publish_*.py` or legacy `publish-*` script, first run `python -B eng/build.py package --target <name>`: a tag that is pushed stays.
- **Publish.** The tag build only makes two drafts. When both exist, run
  `python -B eng/publish-release.py <version>` (about 1 minute; checks every hash), then
  `python -B eng/smoke_windows.py --version <version>` (about 15 seconds;
  starts and closes the published Windows build with its own empty data folder;
  legacy `eng/smoke-windows.ps1` remains side-by-side during transition).
- **Manual CI run:** `gh workflow run build.yml -R Belgian-Coder/HandyPlayer -f target=all -f mode=package -f version=<x.y.z>`.
  Never use GitHub-hosted runners or add other workflows.
- **Shared files.** `eng/build.py`, `eng/request-release.py`, `eng/ci-request.py`
  and `.github/workflows/build.yml` come from `Infrastructure/Scripts/build-release`;
  change them there, never here. Large reusable inputs (container images,
  toolchains) live in `\\NAS\Multimedia\Builds`: copy to the local disk and check
  the `.sha256` first; never build from the share.
