#!/usr/bin/env bash
# Full validation of the newest commit of a branch, from its own clean copy, so the branch can be edited meanwhile.
#   bash eng/check-branch.sh <branch> [win-x64|osx-arm64]
# Proof that new tests need their fix: the same with the given source paths of an older commit. It must fail, and
# the failed tests that it prints must be the new ones.
#   bash eng/check-branch.sh --old <commit> <branch> <path under src> [more paths]
# About 1 minute on a free PC-MARC; it waits up to 15 minutes for a free machine. Runs on Windows with Git Bash.
set -u
old=
[ "${1:-}" = --old ] && { old=$2; shift 2; }
branch=${1:?usage: check-branch.sh [--old <commit>] <branch> [target | paths]}; shift
cd "$(git rev-parse --path-format=absolute --git-common-dir)/.." || exit 2
sha=$(git rev-parse --short "$branch^{commit}") || exit 2
name=check-$sha${old:+-old}; copy=.wt/$name; log=.wt/$name.log; target=${1:-}
if [ -n "$old" ]; then
  target=${CHECK_TARGET:-win-x64} # osx-arm64 is often free sooner, but only names the failed tests
  [ $# -gt 0 ] || { echo "Name the source paths that must be old"; exit 2; }
fi
[ -e "$copy" ] && { echo "$copy exists: this commit is being checked, or a check was stopped. Remove it with: git worktree remove --force $copy; git branch -D check/$name"; exit 2; }
git worktree add -q -b "check/$name" "$copy" "$sha" || exit 2
if [ -n "$old" ]; then
  git -C "$copy" checkout -q "$old" -- "$@" && git -C "$copy" commit -qm "Temporary: old source to prove new tests" || {
    git worktree remove --force "$copy"; git branch -qD "check/$name"; exit 2; }
fi
( cd "$copy" && python -B eng/build.py validate ${target:+--target "$target"} ) 2>&1 | tee "$log"; code=${PIPESTATUS[0]}
# The log that build.py names is empty on purpose; output/validation.log beside it has the errors and failed tests.
run() { sed -n "s/.*log on $1: \(.*\)\\\\validate-[0-9]*\.log.*/\1/p" "$log" | head -1; }
show() { grep -E "error (CS|AVLN|MSB)|^failed " -A12 | cut -c1-300 | head -90; }
path=$(run PC-MARC)
[ -n "$path" ] && powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$USERPROFILE\\.local\\bin\\Invoke-WithTimeout.ps1" -Seconds 60 \
  -FilePath ssh.exe -Arguments "-F $USERPROFILE\\.ssh\\build-release\\config pc-marc \"powershell -NoProfile -Command Get-Content '$path\\output\\validation.log'\"" 2>&1 | show
path=$(run WINDOWS11-VM)
[ -n "$path" ] && show < "$(cygpath "$path")/output/validation.log"
rm -f "$log"
git worktree remove --force "$copy"; git branch -qD "check/$name"
echo "$branch $sha${old:+ with $* of $old} exit $code"
exit "$code"
