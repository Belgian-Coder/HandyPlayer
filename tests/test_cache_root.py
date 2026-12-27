"""Real Git fixture tests for canonical cache-root and release-clone ownership (tests/CacheRoot.Tests.ps1)."""

from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
import uuid
from collections.abc import Iterator, Mapping, Sequence
from contextlib import contextmanager
from pathlib import Path
from types import ModuleType
from typing import Any
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent


def _load(rel_path: str, module_name: str) -> ModuleType:
    existing = sys.modules.get(module_name)
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location(module_name, REPO_ROOT / rel_path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


project_root = _load("eng/project_root.py", "handy_eng_project_root")
harness_env = _load("harness_env.py", "handy_harness_env")
release = _load("eng/release.py", "test_eng_release")

CANONICAL_ORIGIN = "https://github.com/Belgian-Coder/HandyPlayer.git"
MANIFEST_JSON = json.dumps(
    {
        "schemaVersion": 1,
        "project": "HandyPlayer",
        "stateDirectory": ".harness/remote-release",
        "worktreeDirectory": ".wt",
        "targets": {
            "win-x64": {"host": "fixture", "platform": "windows", "architecture": "x64"},
            "osx-arm64": {"host": "fixture", "platform": "macos", "architecture": "arm64"},
        },
    },
    indent=2,
)


def _creation_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0


def _skip_unix_pipe_selection(
    checkout_root: str,
    _primary_root: str,
    _platform_name: str,
    _architecture: str,
    _explicit_pipe_dir: str | None = None,
) -> harness_env.PipeSelection:
    # Fixture paths exceed macOS/Linux's 103-byte Unix socket limit; tests/test_pipe.py covers pipe setup.
    return harness_env.PipeSelection(path=f"{checkout_root.rstrip('/')}/.harness/tmp", fingerprint=None)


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
    raw = tempfile.mkdtemp(prefix="handy-cacheroot-")
    try:
        yield Path(raw).resolve()
    finally:
        shutil.rmtree(raw, onexc=_onexc_remove_readonly)


def _create_dir_link(link_path: Path, target_path: Path) -> None:
    if os.name == "nt":
        import _winapi

        _winapi.CreateJunction(str(target_path), str(link_path))
    else:
        link_path.symlink_to(target_path, target_is_directory=True)


def _remove_dir_link(link_path: Path) -> None:
    if os.name == "nt":
        os.rmdir(link_path)
    else:
        link_path.unlink()


def _sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _clean_git_env(extra: Mapping[str, str] | None = None) -> dict[str, str]:
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
    if extra:
        env.update(extra)
    return env


class CacheRootOwnershipTests(unittest.TestCase):
    def _fixture_git(
        self,
        template: Path,
        hooks: Path,
        directory: Path | None,
        args: Sequence[str],
        *,
        allow_failure: bool = False,
    ) -> subprocess.CompletedProcess[str]:
        env = _clean_git_env(
            {
                "GIT_CONFIG_NOSYSTEM": "1",
                "GIT_TEMPLATE_DIR": str(template),
                "GIT_OPTIONAL_LOCKS": "0",
                "GIT_TERMINAL_PROMPT": "0",
            }
        )
        cmd = [
            "git",
            "-c",
            f"init.templateDir={template}",
            "-c",
            f"core.hooksPath={hooks}",
            "-c",
            "filter.lfs.process=",
            "-c",
            "filter.lfs.smudge=",
            "-c",
            "filter.lfs.required=false",
            "-c",
            "commit.gpgsign=false",
            "-c",
            "tag.gpgsign=false",
            "-c",
            "core.fsmonitor=false",
        ]
        if directory is not None:
            cmd.extend(["-C", str(directory)])
        cmd.extend(args)
        proc = subprocess.run(
            cmd,
            env=env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=60,
            check=False,
            creationflags=_creation_flags(),
        )
        if proc.returncode != 0 and not allow_failure:
            raise RuntimeError(f"git {args} failed ({proc.returncode}): {proc.stderr}")
        return proc

    def _write_owner(
        self,
        path: Path,
        *,
        target: str = "win-x64",
        root: str,
        extra: Mapping[str, Any] | None = None,
    ) -> None:
        payload: dict[str, Any] = {
            "owner": "request-release",
            "version": 1,
            "project": "HandyPlayer",
            "target": target,
            "root": root,
        }
        if extra:
            payload.update(extra)
        path.write_text(json.dumps(payload), encoding="utf-8", newline="\n")

    def _snapshot(self, fixture: Path, primary: Path, clone: Path, linked: Path, checkout: Path) -> str:
        roots = (
            primary / ".harness-cache",
            checkout / ".harness-cache",
            fixture / "poison-repository" / ".harness-cache",
            primary / ".harness",
            clone / ".harness",
            linked / ".harness",
            checkout / ".harness",
        )
        records: list[str] = []
        for root in roots:
            if not root.exists():
                continue
            for dirpath, dirnames, filenames in os.walk(root, followlinks=False):
                current = Path(dirpath)
                for dirname in dirnames:
                    records.append(f"{current / dirname}|dir")
                for filename in filenames:
                    file_path = current / filename
                    records.append(f"{file_path}|{_sha256_file(file_path)}")
        return "\n".join(sorted(records))

    def _invoke_cli_selector(
        self,
        checkout: Path,
        default_root: Path,
        hint: str,
        extra_env: Mapping[str, str] | None = None,
    ) -> subprocess.CompletedProcess[str]:
        env = _clean_git_env(extra_env)
        return subprocess.run(
            [
                sys.executable,
                "-B",
                str(REPO_ROOT / "eng" / "project_root.py"),
                str(checkout),
                str(default_root),
                hint,
            ],
            env=env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=60,
            check=False,
            creationflags=_creation_flags(),
        )

    def _read_harness_env(
        self,
        checkout: Path,
        hint: str = "",
        extra_env: Mapping[str, str] | None = None,
        *,
        poison_env: Mapping[str, str] | None = None,
        git_trace: Path | None = None,
    ) -> dict[str, str]:
        patch_env = dict(_clean_git_env(extra_env))
        patch_env["BUILD_RELEASE_PROJECT_ROOT"] = hint
        with (
            mock.patch.dict(os.environ, patch_env, clear=True),
            mock.patch.object(harness_env, "select_pipe_directory", side_effect=_skip_unix_pipe_selection),
        ):
            plan = harness_env.initialize_harness_env(checkout, mutate_environ=False)
            if poison_env:
                for key, value in poison_env.items():
                    self.assertEqual(os.environ.get(key), value, f"Child lookup modified inherited {key}.")
        if git_trace is not None:
            self.assertFalse(git_trace.exists(), "Git metadata lookup wrote GIT_TRACE despite sanitization.")
        return plan.env

    def test_real_git_cache_root_ownership_and_pre_write_refusals(self) -> None:
        original_git_env = {k: v for k, v in os.environ.items() if k.upper().startswith("GIT_")}
        with _temp_dir() as fixture:
            template = fixture / "empty-template"
            hooks = fixture / "empty-hooks"
            primary = fixture / "primary"
            clone = primary / ".wt" / "release-win-x64"
            linked = primary / ".wt" / "linked-worktree"
            wrong_clone = primary / ".wt" / "wrong"
            git_trace = fixture / "git-trace.log"
            for d in (template, hooks, primary / "eng", primary / ".wt"):
                d.mkdir(parents=True)

            (primary / ".gitignore").write_text(".harness/\n.harness-cache/\n.wt/\n", encoding="ascii", newline="\n")
            (primary / "eng" / "release-targets.json").write_text(MANIFEST_JSON + "\n", encoding="utf-8", newline="\n")
            self._fixture_git(template, hooks, None, ["init", "--quiet", "--template", str(template), str(primary)])
            self._fixture_git(template, hooks, primary, ["config", "user.name", "Cache Root Fixture"])
            self._fixture_git(template, hooks, primary, ["config", "user.email", "cache-root-fixture@example.invalid"])
            self._fixture_git(template, hooks, primary, ["config", "remote.origin.url", CANONICAL_ORIGIN])
            self._fixture_git(template, hooks, primary, ["add", ".gitignore", "eng/release-targets.json"])
            self._fixture_git(template, hooks, primary, ["commit", "--quiet", "-m", "fixture project"])

            poison_repo = fixture / "poison-repository"
            self._fixture_git(template, hooks, None, ["init", "--quiet", "--template", str(template), str(poison_repo)])
            self._fixture_git(template, hooks, poison_repo, ["config", "user.name", "Poison Repository"])
            self._fixture_git(template, hooks, poison_repo, ["config", "user.email", "poison@example.invalid"])
            self._fixture_git(template, hooks, poison_repo, ["config", "remote.origin.url", CANONICAL_ORIGIN])
            poison_env = {
                "GIT_DIR": str(poison_repo / ".git"),
                "GIT_WORK_TREE": str(poison_repo),
                "GIT_CONFIG_COUNT": "1",
                "GIT_CONFIG_KEY_0": "remote.origin.url",
                "GIT_CONFIG_VALUE_0": CANONICAL_ORIGIN,
                "GIT_TRACE": str(git_trace),
            }

            self._fixture_git(template, hooks, primary, ["worktree", "add", "--quiet", str(linked), "HEAD"])
            self._fixture_git(template, hooks, None, ["clone", "--quiet", "--local", "--no-hardlinks", str(primary), str(clone)])
            self._fixture_git(template, hooks, clone, ["config", "remote.origin.url", CANONICAL_ORIGIN])
            for git_root in (primary, clone):
                hook_dir = git_root / ".git" / "hooks"
                self.assertTrue(not hook_dir.exists() or list(hook_dir.iterdir()) == [])

            clone_owner_path = clone / ".request-release-owner.json"
            self._write_owner(clone_owner_path, root=str(primary))

            def assert_refused(
                label: str,
                checkout: Path = clone,
                hint: str = str(primary),
                extra_env: Mapping[str, str] | None = None,
                *,
                expected_pattern: str = "",
            ) -> None:
                before = self._snapshot(fixture, primary, clone, linked, checkout)
                patch_env = dict(_clean_git_env(extra_env))
                patch_env["BUILD_RELEASE_PROJECT_ROOT"] = hint
                with (
                    mock.patch.dict(os.environ, patch_env, clear=True),
                    mock.patch.object(harness_env, "select_pipe_directory", side_effect=_skip_unix_pipe_selection),
                ):
                    with self.assertRaises(harness_env.HarnessEnvError, msg=label) as ctx:
                        harness_env.initialize_harness_env(checkout, mutate_environ=False)
                    if extra_env:
                        for key, value in extra_env.items():
                            self.assertEqual(os.environ.get(key), value, f"{label} changed inherited {key}.")
                if expected_pattern:
                    self.assertRegex(str(ctx.exception), expected_pattern)
                self.assertEqual(
                    self._snapshot(fixture, primary, clone, linked, checkout),
                    before,
                    f"{label} modified harness/cache state before refusing.",
                )
                self.assertFalse(git_trace.exists(), f"{label} wrote GIT_TRACE.")

                common_out = self._fixture_git(
                    template,
                    hooks,
                    checkout,
                    ["rev-parse", "--path-format=absolute", "--git-common-dir"],
                ).stdout.strip()
                default_root = Path(common_out).parent
                py_before = self._snapshot(fixture, primary, clone, linked, checkout)
                py_res = self._invoke_cli_selector(checkout, default_root, hint, extra_env)
                self.assertNotEqual(py_res.returncode, 0, f"CLI selector accepted {label}.")
                if expected_pattern:
                    self.assertRegex(py_res.stderr, expected_pattern)
                self.assertEqual(self._snapshot(fixture, primary, clone, linked, checkout), py_before)
                self.assertFalse(git_trace.exists())

            # Canonical routing via API and CLI.
            with mock.patch.dict(os.environ, _clean_git_env({"BUILD_RELEASE_PROJECT_ROOT": ""}), clear=True):
                self.assertEqual(project_root.get_cache_project_root(primary), str(primary))
                self.assertEqual(project_root.get_cache_project_root(linked), str(primary))
                self.assertEqual(project_root.get_cache_project_root(clone), str(clone))
                self.assertEqual(project_root.get_cache_project_root(primary, str(primary)), str(primary))
                self.assertEqual(project_root.get_cache_project_root(clone, str(primary)), str(primary))
            for checkout, default_root, hint, expected in (
                (primary, primary, "", str(primary)),
                (linked, primary, "", str(primary)),
                (clone, clone, "", str(clone)),
                (clone, clone, str(primary), str(primary)),
            ):
                res = self._invoke_cli_selector(checkout, default_root, hint)
                self.assertEqual(res.returncode, 0, res.stderr)
                self.assertEqual(res.stdout.strip(), expected)

            # Harness cache paths under clean and poisoned GIT_* env.
            primary_env = self._read_harness_env(primary)
            plat = harness_env.detect_platform()
            arch = harness_env.detect_architecture()
            cache_base = primary / ".harness-cache" / f"{plat}-{arch}"
            self.assertEqual(primary_env["NUGET_PACKAGES"], str(cache_base / "packages"))
            self.assertEqual(primary_env["NUGET_SCRATCH"], str(cache_base / "scratch"))
            self.assertEqual(primary_env["NUGET_HTTP_CACHE_PATH"], str(cache_base / "http"))

            primary_poisoned = self._read_harness_env(primary, "", poison_env, poison_env=poison_env, git_trace=git_trace)
            self.assertEqual(primary_poisoned["NUGET_PACKAGES"], primary_env["NUGET_PACKAGES"])
            clone_poisoned = self._read_harness_env(clone, str(primary), poison_env, poison_env=poison_env, git_trace=git_trace)
            for key in ("NUGET_PACKAGES", "NUGET_SCRATCH", "NUGET_HTTP_CACHE_PATH"):
                self.assertEqual(clone_poisoned[key], primary_env[key])
            for checkout, default_root, hint, expected in (
                (primary, primary, "", str(primary)),
                (clone, clone, str(primary), str(primary)),
            ):
                res = self._invoke_cli_selector(checkout, default_root, hint, poison_env)
                self.assertEqual(res.returncode, 0, res.stderr)
                self.assertEqual(res.stdout.strip(), expected)
                self.assertFalse(git_trace.exists())
            self.assertEqual(
                self._fixture_git(template, hooks, primary, ["config", "--local", "--no-includes", "--get-all", "remote.origin.url"]).stdout.strip(),
                CANONICAL_ORIGIN,
            )
            self.assertEqual(
                self._fixture_git(template, hooks, clone, ["config", "--local", "--no-includes", "--get-all", "remote.origin.url"]).stdout.strip(),
                CANONICAL_ORIGIN,
            )

            # Warm proofs survive linked worktree and independent release clone reuse.
            pkg_proof = Path(primary_env["NUGET_PACKAGES"]) / f"cache-root-proof-{uuid.uuid4().hex}"
            http_proof = Path(primary_env["NUGET_HTTP_CACHE_PATH"]) / f"cache-root-proof-{uuid.uuid4().hex}"
            pkg_proof.write_text("warm package proof", encoding="utf-8")
            http_proof.write_text("warm HTTP proof", encoding="utf-8")

            linked_env = self._read_harness_env(linked)
            clone_env = self._read_harness_env(clone, str(primary))
            for key in ("NUGET_PACKAGES", "NUGET_SCRATCH", "NUGET_HTTP_CACHE_PATH"):
                self.assertEqual(linked_env[key], primary_env[key])
                self.assertEqual(clone_env[key], primary_env[key])
            self.assertEqual(pkg_proof.read_text(encoding="utf-8"), "warm package proof")
            self.assertEqual(http_proof.read_text(encoding="utf-8"), "warm HTTP proof")
            for key in ("DOTNET_CLI_HOME", "NUGET_PLUGINS_CACHE_PATH", "TEMP"):
                self.assertNotEqual(clone_env[key], primary_env[key])
                self.assertTrue(clone_env[key].lower().startswith(str(clone / ".harness").lower()))

            # Legacy exact 3-field outer marker accepted.
            outer_owner = primary / ".request-release-owner.json"
            outer_owner.write_text('{"owner":"request-release","version":1,"project":"HandyPlayer"}', encoding="utf-8")
            self._read_harness_env(clone, str(primary))

            # Dirty primary remains readable without changing index or refs.
            dirty_file = primary / "fixture-wip.txt"
            dirty_file.write_text("staged fixture work", encoding="utf-8")
            self._fixture_git(template, hooks, primary, ["add", "fixture-wip.txt"])
            self._fixture_git(template, hooks, primary, ["update-ref", "refs/cache-root-fixture/wip", "HEAD"])
            index_before = _sha256_file(primary / ".git" / "index")
            ref_before = self._fixture_git(template, hooks, primary, ["rev-parse", "refs/cache-root-fixture/wip"]).stdout.strip()
            self.assertEqual(project_root.get_cache_project_root(clone, str(primary)), str(primary))
            self.assertEqual(_sha256_file(primary / ".git" / "index"), index_before)
            self.assertEqual(
                self._fixture_git(template, hooks, primary, ["rev-parse", "refs/cache-root-fixture/wip"]).stdout.strip(),
                ref_before,
            )
            self.assertTrue(dirty_file.is_file())

            # Invalid clone markers rejected without state writes.
            good_owner = clone_owner_path.read_text(encoding="utf-8")
            bad_owners = (
                ("wrong owner", {"owner": "other"}),
                ("array owner", {"owner": ["request-release"]}),
                ("empty-array owner", {"owner": []}),
                ("wrong project", {"project": "Other"}),
                ("array project", {"project": ["HandyPlayer"]}),
                ("empty-array project", {"project": []}),
                ("wrong version", {"version": 2}),
                ("extra clone marker field", {"extra": True}),
                ("undeclared target", {"target": "linux-x64"}),
                ("wrong declared target for clone path", {"target": "osx-arm64"}),
                ("empty-array target", {"target": []}),
                ("wrong marker root", {"root": str(fixture)}),
                ("empty-array root", {"root": []}),
            )
            for label, extra in bad_owners:
                self._write_owner(clone_owner_path, root=str(primary), extra=extra)
                assert_refused(label)
            clone_owner_path.write_text(good_owner, encoding="utf-8")

            # Malformed outer marker rejected.
            outer_owner.write_text(
                '{"owner":"request-release","version":1,"project":"HandyPlayer","target":"win-x64"}',
                encoding="utf-8",
            )
            assert_refused("extra outer marker field")
            outer_owner.write_text('{"owner":"request-release","version":1,"project":"HandyPlayer"}', encoding="utf-8")

            # Invalid manifest project types rejected.
            clone_manifest = clone / "eng" / "release-targets.json"
            good_manifest = clone_manifest.read_text(encoding="utf-8")
            for label, value in (("array", ["HandyPlayer"]), ("empty array", [])):
                bad = json.loads(good_manifest)
                bad["project"] = value
                clone_manifest.write_text(json.dumps(bad, indent=2), encoding="utf-8")
                assert_refused(f"manifest project {label}")
            clone_manifest.write_text(good_manifest, encoding="utf-8")

            # Foreign origin, poisoned env masking foreign origin, credentials, duplicates, trailing controls, include.path.
            foreign = "https://github.com/example/HandyPlayer.git"
            self._fixture_git(template, hooks, clone, ["config", "remote.origin.url", foreign])
            assert_refused("foreign clone origin", expected_pattern="(?i)origin")
            assert_refused("poisoned env cannot mask foreign origin", clone, str(primary), poison_env)
            self.assertEqual(
                self._fixture_git(template, hooks, primary, ["config", "--local", "--no-includes", "--get-all", "remote.origin.url"]).stdout.strip(),
                CANONICAL_ORIGIN,
            )
            self.assertEqual(
                self._fixture_git(template, hooks, clone, ["config", "--local", "--no-includes", "--get-all", "remote.origin.url"]).stdout.strip(),
                foreign,
            )

            cred_user = "fixture" + "-token"
            cred_origin = f"https://{cred_user}@github.com/Belgian-Coder/HandyPlayer.git"
            self._fixture_git(template, hooks, primary, ["config", "remote.origin.url", cred_origin])
            self._fixture_git(template, hooks, clone, ["config", "remote.origin.url", cred_origin])
            assert_refused("credential-bearing matching origins", expected_pattern="(?i)credential")
            self._fixture_git(template, hooks, primary, ["config", "remote.origin.url", CANONICAL_ORIGIN])
            self._fixture_git(template, hooks, clone, ["config", "remote.origin.url", CANONICAL_ORIGIN])

            self._fixture_git(template, hooks, clone, ["config", "--add", "remote.origin.url", CANONICAL_ORIGIN])
            assert_refused("duplicate identical local origins")
            self._fixture_git(template, hooks, clone, ["config", "--unset-all", "remote.origin.url"])

            for suffix in ("\n", "\r", "\t", " "):
                self._fixture_git(
                    template,
                    hooks,
                    clone,
                    ["config", "remote.origin.url", CANONICAL_ORIGIN + suffix],
                )
                assert_refused(f"raw origin trailing {suffix!r}")

            included = fixture / "included-origin.gitconfig"
            included.write_text(f'[remote "origin"]\n\turl = {CANONICAL_ORIGIN}\n', encoding="utf-8", newline="\n")
            self._fixture_git(template, hooks, clone, ["config", "--unset-all", "remote.origin.url"])
            self._fixture_git(template, hooks, clone, ["config", "include.path", str(included)])
            assert_refused("origin inherited only from included config")
            self._fixture_git(template, hooks, clone, ["config", "--unset-all", "include.path"])
            self._fixture_git(template, hooks, clone, ["config", "remote.origin.url", CANONICAL_ORIGIN])

            # Relative and noncanonical hints rejected.
            assert_refused("relative hint", clone, ".wt/release-win-x64")
            assert_refused("noncanonical hint", clone, f"{primary}{os.sep}.")

            # Wrong release-target containment.
            self._fixture_git(template, hooks, None, ["clone", "--quiet", "--local", "--no-hardlinks", str(primary), str(wrong_clone)])
            self._fixture_git(template, hooks, wrong_clone, ["config", "remote.origin.url", CANONICAL_ORIGIN])
            self._write_owner(wrong_clone / ".request-release-owner.json", root=str(primary))
            assert_refused("wrong release-target containment", wrong_clone, str(primary))

            # Missing clone marker.
            saved_owner = clone_owner_path.with_suffix(".json.saved")
            clone_owner_path.rename(saved_owner)
            assert_refused("missing clone marker")
            saved_owner.rename(clone_owner_path)

            # Reparse/link routes rejected before any state change.
            hint_link = fixture / "primary-link"
            _create_dir_link(hint_link, primary)
            try:
                assert_refused("reparse hint root", clone, str(hint_link))
            finally:
                _remove_dir_link(hint_link)

            clone_link = primary / ".wt" / "release-link"
            _create_dir_link(clone_link, clone)
            try:
                assert_refused("reparse clone root", clone_link, str(primary))
            finally:
                _remove_dir_link(clone_link)

            marker_target = fixture / "marker-target"
            marker_target.mkdir()
            (marker_target / "marker.json").write_text(good_owner, encoding="utf-8")
            clone_owner_path.rename(saved_owner)
            _create_dir_link(clone_owner_path, marker_target)
            try:
                assert_refused("reparse clone marker")
            finally:
                _remove_dir_link(clone_owner_path)
                saved_owner.rename(clone_owner_path)

            linked_ancestor = fixture / "linked-ancestor"
            _create_dir_link(linked_ancestor, fixture)
            try:
                assert_refused("reparse ancestor of hint root", clone, str(linked_ancestor / "primary"))
            finally:
                _remove_dir_link(linked_ancestor)

            # Actual release.py adapter refuses noncanonical hint before source/host gates or output/lock writes.
            adapter_output = clone / ".harness" / "fresh-adapter-output"
            adapter_lock = clone / ".harness" / "release.lock"
            head = self._fixture_git(template, hooks, clone, ["rev-parse", "HEAD"]).stdout.strip()
            adapter_before = self._snapshot(fixture, primary, clone, linked, clone)
            patch_env = dict(_clean_git_env(poison_env))
            patch_env["BUILD_RELEASE_PROJECT_ROOT"] = f"{primary}{os.sep}."
            with mock.patch.dict(os.environ, patch_env, clear=True):
                with self.assertRaisesRegex(project_root.InvalidProjectRoot, r"(?i)(hint|project root|canonical)"):
                    release.run_release(
                        repo_root=clone,
                        target="win-x64",
                        mode="validate",
                        expected_sha=head,
                        output_directory=str(adapter_output),
                    )
            self.assertEqual(self._snapshot(fixture, primary, clone, linked, clone), adapter_before)
            self.assertFalse(adapter_output.exists())
            self.assertFalse(adapter_lock.exists())
            self.assertFalse(git_trace.exists())

            # On Unix hosts, source the real Bash harness with an invalid hint to verify early refusal.
            if os.name != "nt":
                bash_exe = shutil.which("bash")
                python3_exe = shutil.which("python3")
                if bash_exe and python3_exe:
                    shutil.copy2(REPO_ROOT / "harness-env.sh", clone / "harness-env.sh")
                    (clone / "eng").mkdir(exist_ok=True)
                    shutil.copy2(REPO_ROOT / "eng" / "project_root.py", clone / "eng" / "project_root.py")
                    bash_before = self._snapshot(fixture, primary, clone, linked, clone)
                    bash_env = _clean_git_env(
                        {
                            **poison_env,
                            "BUILD_RELEASE_PROJECT_ROOT": f"{primary}{os.sep}.",
                            "TESTINGPLATFORM_PIPE_DIRECTORY": "",
                        }
                    )
                    bash_res = subprocess.run(
                        [
                            bash_exe,
                            "-c",
                            'set -e; cd "$1"; . ./harness-env.sh; echo unexpected-success',
                            "_",
                            str(clone),
                        ],
                        env=bash_env,
                        capture_output=True,
                        text=True,
                        encoding="utf-8",
                        errors="replace",
                        timeout=60,
                        check=False,
                        creationflags=_creation_flags(),
                    )
                    self.assertNotEqual(
                        bash_res.returncode,
                        0,
                        "Bash harness accepted a noncanonical BUILD_RELEASE_PROJECT_ROOT hint.",
                    )
                    self.assertRegex(
                        bash_res.stdout + bash_res.stderr,
                        r"(?i)(hint|project root|canonical)",
                        "Bash harness failed without reporting invalid project-root provenance.",
                    )
                    self.assertEqual(self._snapshot(fixture, primary, clone, linked, clone), bash_before)
                    self.assertFalse(git_trace.exists())

        current_git_env = {k: v for k, v in os.environ.items() if k.upper().startswith("GIT_")}
        self.assertEqual(current_git_env, original_git_env)


if __name__ == "__main__":
    unittest.main()
