"""Offline unit tests for eng/release.py adapter (migrated from tests/Release.Tests.ps1)."""

from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import shutil
import stat
import sys
import tempfile
import unittest
from collections.abc import Iterator, Sequence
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


harness_env = _load("harness_env.py", "handy_harness_env")
release = _load("eng/release.py", "test_eng_release")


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
    raw = tempfile.mkdtemp(prefix="handy-release-")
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


class _ReleaseFixtureState:
    def __init__(self, root: Path, target: str) -> None:
        self.root = root
        self.target = target
        plat, arch = target.split("-", 1)
        self.native_os = plat
        self.native_arch = arch
        self.sha = "1" * 40
        self.dirty = False
        self.failure = False
        self.publisher_profile: str | None = None
        self.publisher_compression: str | None = None
        self.env_host = "release-fixture-host"
        self.env_sdk = "11.0.100"
        self.env_native_sha = "a" * 64
        self.env_lock_sha = "b" * 64
        self.change_env_during_validation = False
        self.change_env_during_packaging = False
        self.git_calls = 0
        self.calls: list[list[str]] = []
        self.uploaded: list[str] = []

    def git_runner(self, root: Path, args: Sequence[str]) -> tuple[int, bytes, bytes]:
        self.git_calls += 1
        argv = list(args)
        if argv == ["rev-parse", "--path-format=absolute", "--git-common-dir"]:
            return 0, f"{root / '.git'}\n".encode(), b""
        if argv[:2] == ["rev-parse", "HEAD"]:
            return 0, (self.sha + "\n").encode(), b""
        if argv[0] == "status":
            return 0, (b" M preserve-wip.txt\n" if self.dirty else b""), b""
        if argv[0] == "check-ignore":
            if "unignored-release-output" in argv[-1]:
                return 1, b"", b""
            return 0, b"", b""
        return 1, b"", b"unexpected git command"

    def env_identity(self, _root: Path, _target: str) -> dict[str, Any]:
        return {
            "schemaVersion": 2,
            "hostName": self.env_host,
            "nativeOS": self.native_os,
            "nativeArchitecture": self.native_arch,
            "processArchitecture": self.native_arch,
            "dotnetSdkVersion": self.env_sdk,
            "validationRuntime": "offline-unit-headless-ui",
            "nativeMedia": "not-exercised",
            "packagingNativeInput": {
                "kind": "test-native-file",
                "name": "libmpv",
                "version": "fixture",
                "source": "test-fixture",
                "path": "native/libmpv.fixture",
                "bytes": 128,
                "sha256": self.env_native_sha,
                "lockFileSha256": self.env_lock_sha,
            },
        }

    def runner(self, cmd: Sequence[str], _cwd: Path) -> tuple[int, str, str]:
        argv = list(cmd)
        self.calls.append(argv)
        if self.failure:
            return 19, "", "mock failure"
        script = argv[2] if len(argv) > 2 else ""
        if script.endswith("validate.py") and self.change_env_during_validation:
            self.env_sdk = "11.0.101"
        if script.endswith("publish_win.py"):
            destination = harness_env.assert_and_prepare_output_root(
                self.root,
                os.environ["HANDY_RELEASE_OUTPUT"],
                git_runner=self.git_runner,
            )
            for name in (
                "HandyPlayer-test-win-x64.zip",
                "HandyPlayer-test-win-x64.msi",
                "SHA256SUMS-win-x64.txt",
                "native-dependency.json",
            ):
                (destination / name).write_text("mock package; not application output", encoding="utf-8")
            profile = argv[argv.index("--package-profile") + 1]
            result_profile = self.publisher_profile or profile
            compression = self.publisher_compression or ("medium" if result_profile == "Candidate" else "high")
            metadata = {
                "schemaVersion": 1,
                "packageProfile": result_profile,
                "requiredMsi": True,
                "msiCompression": compression,
                "innoStatus": "skipped-profile" if result_profile == "Candidate" else "unavailable",
                "stageSeconds": {k: 0.1 if k != "inno" else 0 for k in release.STAGE_KEYS},
            }
            if self.change_env_during_packaging:
                self.env_sdk = "11.0.101"
            return 0, f"HANDY_PACKAGE_RESULT {json.dumps(metadata)}\n", ""
        if script.endswith(("publish_mac.py", "publish_linux.py")):
            destination = harness_env.assert_and_prepare_output_root(
                self.root,
                os.environ["HANDY_RELEASE_OUTPUT"],
                git_runner=self.git_runner,
            )
            names = (
                ("HandyPlayer-test-mac-arm64.zip", "HandyPlayer-test-mac-arm64.dmg")
                if script.endswith("publish_mac.py")
                else ("HandyPlayer-test-linux-x64.tar.gz", "handyplayer-test-linux-x64.deb")
            )
            for name in names:
                (destination / name).write_text("mock package; not application output", encoding="utf-8")
            if self.change_env_during_packaging:
                self.env_sdk = "11.0.101"
            return 0, "", ""
        return 0, "ok\n", ""

    def draft_uploader(self, **kwargs: Any) -> dict[str, Any]:
        self.uploaded = [item["path"] for item in kwargs["artifacts"]]
        return {"url": "mock-draft", "tag": "mock-tag"}


class ReleaseAdapterContractTests(unittest.TestCase):
    def setUp(self) -> None:
        env_patcher = mock.patch.dict(os.environ, {}, clear=False)
        env_patcher.start()
        self.addCleanup(env_patcher.stop)
        os.environ.pop("BUILD_RELEASE_PROJECT_ROOT", None)

    def test_plan_source_host_reuse_environment_profile_and_output_guards(self) -> None:
        target = "win-x64" if os.name == "nt" else ("osx-arm64" if sys.platform == "darwin" else "linux-x64")
        other_target = "osx-arm64" if os.name == "nt" else "win-x64"

        with _temp_dir() as fixture:
            root = fixture / "repo"
            (root / "eng").mkdir(parents=True)
            (root / ".harness").mkdir()
            state = _ReleaseFixtureState(root, target)

            def invoke(
                mode: str,
                output_dir: Path,
                *,
                expected_sha: str | None = None,
                run_target: str | None = None,
                package_profile: str = "Full",
            ) -> dict[str, Any]:
                return release.run_release(
                    repo_root=root,
                    target=target if run_target is None else run_target,
                    mode=mode,
                    expected_sha=state.sha if expected_sha is None else expected_sha,
                    output_directory=str(output_dir),
                    package_profile=package_profile,
                    runner=state.runner,
                    git_runner=state.git_runner,
                    env_initializer=lambda _r: None,
                    env_identity_fn=state.env_identity,
                    draft_uploader=state.draft_uploader,
                    native_platform=state.native_os,
                    native_arch=state.native_arch,
                    process_arch=state.native_arch,
                )

            # Plan runs no external tool and creates no output.
            plan_out = root / "plan"
            invoke("plan", plan_out)
            self.assertEqual(state.git_calls, 0)
            self.assertEqual(state.calls, [])
            self.assertFalse(plan_out.exists())

            # Source and host refusals create no output.
            wrong_sha_out = root / "wrong-sha"
            with self.assertRaisesRegex(release.ReleaseError, "HEAD"):
                invoke("validate", wrong_sha_out, expected_sha="2" * 40)
            state.dirty = True
            with self.assertRaisesRegex(release.ReleaseError, "clean committed checkout"):
                invoke("package", wrong_sha_out)
            state.dirty = False
            self.assertFalse(wrong_sha_out.exists())

            wrong_host_out = root / "wrong-host"
            with self.assertRaisesRegex(release.ReleaseError, "matching native host"):
                invoke("validate", wrong_host_out, run_target=other_target)
            self.assertFalse(wrong_host_out.exists())

            # Validate then package reuses receipt (2 total calls).
            candidate = root / "candidate"
            invoke("validate", candidate)
            self.assertEqual(len(state.calls), 1)
            invoke("package", candidate)
            self.assertEqual(len(state.calls), 2)
            manifest = json.loads((candidate / "artifact-manifest.json").read_text(encoding="utf-8"))
            self.assertEqual(manifest["status"], "candidate")
            self.assertEqual(manifest["sourceSha"], state.sha)
            for artifact in manifest["artifacts"]:
                self.assertEqual(_sha256_file(root / artifact["path"]), artifact["sha256"])

            # Separate package job with unchanged native environment succeeds (4 total calls).
            invoke("package", root / "unchanged-environment")
            self.assertEqual(len(state.calls), 4)

            # Reusing existing candidate output for package fails.
            with self.assertRaisesRegex(release.ReleaseError, "already has a package manifest"):
                invoke("package", candidate)

            # Reused copied run uploads from its own artifacts directory with no extra gate calls.
            first_run = root / ".harness" / "remote-release" / f"run-{'a' * 32}"
            reused_run = root / ".harness" / "remote-release" / f"run-{'b' * 32}"
            reused = reused_run / "output"
            invoke("package", first_run / "output")
            reused_run.mkdir(parents=True)
            shutil.copytree(first_run / "output", reused)
            reuse_calls = len(state.calls)
            invoke("upload", reused)
            self.assertEqual(len(state.uploaded), len(manifest["artifacts"]))
            for uploaded_path in state.uploaded:
                self.assertEqual(Path(uploaded_path).parent, reused / "artifacts")
            self.assertEqual(len(state.calls), reuse_calls)

            # Invalid artifact paths inside reused manifest rejected.
            reused_manifest_path = reused / "artifact-manifest.json"
            reused_manifest_text = reused_manifest_path.read_text(encoding="utf-8")
            artifact_name = Path(manifest["artifacts"][0]["path"]).name
            for bad_path in (
                f"elsewhere/{artifact_name}",
                f".harness/remote-release/run-{'a' * 32}/output/{artifact_name}",
                f"../{artifact_name}",
            ):
                bad_manifest = json.loads(reused_manifest_text)
                bad_manifest["artifacts"][0]["path"] = bad_path
                reused_manifest_path.write_text(json.dumps(bad_manifest, indent=2) + "\n", encoding="utf-8", newline="\n")
                with self.assertRaisesRegex(release.ReleaseError, "must be a direct file"):
                    invoke("upload", reused)

            reused_manifest_path.write_text(reused_manifest_text, encoding="utf-8", newline="\n")
            with (reused / "artifacts" / artifact_name).open("ab") as handle:
                handle.write(b"tampered")
            with self.assertRaisesRegex(release.ReleaseError, "Candidate artifact changed"):
                invoke("upload", reused)

            del state.calls[4:]
            with (root / manifest["artifacts"][0]["path"]).open("ab") as handle:
                handle.write(b"tampered")
            with self.assertRaisesRegex(release.ReleaseError, "Candidate artifact changed"):
                invoke("upload", candidate)
            self.assertEqual(len(state.calls), 4)

            # Failed validation preserves validation.log, writes no receipt, and refuses overwrite.
            failed = root / "failed"
            state.failure = True
            with self.assertRaisesRegex(release.ReleaseError, "exit code 19"):
                invoke("validate", failed)
            state.failure = False
            self.assertFalse((failed / "validation.json").exists())
            self.assertTrue((failed / "validation.log").is_file())
            with self.assertRaisesRegex(release.ReleaseError, r"Retain the existing validation\.log"):
                invoke("validate", failed)

            # Mismatched validation receipt rejected without running packaging.
            mismatch = root / "receipt-mismatch"
            invoke("validate", mismatch)
            mismatch_path = mismatch / "validation.json"
            mismatch_receipt = json.loads(mismatch_path.read_text(encoding="utf-8"))
            mismatch_receipt["sourceSha"] = "2" * 40
            mismatch_path.write_text(json.dumps(mismatch_receipt, indent=2) + "\n", encoding="utf-8", newline="\n")
            call_count = len(state.calls)
            with self.assertRaisesRegex(release.ReleaseError, "receipt does not match"):
                invoke("package", mismatch)
            self.assertEqual(len(state.calls), call_count)

            # Direct package runs validate once before packaging.
            invoke("package", root / "direct-package")
            self.assertEqual(len(state.calls), call_count + 2)

            # Environment mutations (host, sdk, native-pin) invalidate receipt reuse.
            for mutation in ("host", "sdk", "native-pin"):
                with self.subTest(mutation=mutation):
                    env_out = root / f"environment-{mutation}"
                    invoke("validate", env_out)
                    saved = (state.env_host, state.env_sdk, state.env_native_sha, state.env_lock_sha)
                    if mutation == "host":
                        state.env_host = "different-release-host"
                    elif mutation == "sdk":
                        state.env_sdk = "11.0.101"
                    else:
                        state.env_native_sha = "c" * 64
                        state.env_lock_sha = "d" * 64
                    before_calls = len(state.calls)
                    with self.assertRaisesRegex(release.ReleaseError, "Native environment identity changed"):
                        invoke("package", env_out)
                    self.assertEqual(len(state.calls), before_calls)
                    state.env_host, state.env_sdk, state.env_native_sha, state.env_lock_sha = saved

            # Legacy receipt without environment or with schemaVersion 1 rejected.
            legacy_env = root / "receipt-without-environment"
            invoke("validate", legacy_env)
            legacy_path = legacy_env / "validation.json"
            legacy_data = json.loads(legacy_path.read_text(encoding="utf-8"))
            legacy_data.pop("environment", None)
            legacy_path.write_text(json.dumps(legacy_data, indent=2) + "\n", encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(release.ReleaseError, "no bound native environment identity"):
                invoke("package", legacy_env)

            legacy_schema = root / "receipt-with-legacy-environment-schema"
            invoke("validate", legacy_schema)
            legacy_schema_path = legacy_schema / "validation.json"
            legacy_schema_data = json.loads(legacy_schema_path.read_text(encoding="utf-8"))
            legacy_schema_data["environment"]["schemaVersion"] = 1
            legacy_schema_path.write_text(json.dumps(legacy_schema_data, indent=2) + "\n", encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(release.ReleaseError, "no bound native environment identity"):
                invoke("package", legacy_schema)

            # Mid-validation and mid-packaging environment mutations fail without writing receipts/manifests.
            changed_val = root / "environment-changed-during-validation"
            state.change_env_during_validation = True
            with self.assertRaisesRegex(release.ReleaseError, "Native environment identity changed"):
                invoke("validate", changed_val)
            state.change_env_during_validation = False
            state.env_sdk = "11.0.100"
            self.assertFalse((changed_val / "validation.json").exists())

            changed_pkg = root / "environment-changed-during-packaging"
            invoke("validate", changed_pkg)
            state.change_env_during_packaging = True
            with self.assertRaisesRegex(release.ReleaseError, "Native environment identity changed"):
                invoke("package", changed_pkg)
            state.change_env_during_packaging = False
            state.env_sdk = "11.0.100"
            self.assertFalse((changed_pkg / "artifact-manifest.json").exists())

            # Windows packaging profile enforcement.
            if os.name == "nt":
                profile_mismatch = root / "profile-mismatch"
                invoke("validate", profile_mismatch, package_profile="Full")
                profile_calls = len(state.calls)
                with self.assertRaisesRegex(release.ReleaseError, "Validation receipt packaging profile"):
                    invoke("package", profile_mismatch, package_profile="Candidate")
                self.assertEqual(len(state.calls), profile_calls)

                legacy_receipt_path = profile_mismatch / "validation.json"
                legacy_receipt = json.loads(legacy_receipt_path.read_text(encoding="utf-8"))
                legacy_receipt.pop("packageProfile", None)
                legacy_receipt_path.write_text(json.dumps(legacy_receipt, indent=2) + "\n", encoding="utf-8", newline="\n")
                with self.assertRaisesRegex(release.ReleaseError, "Validation receipt packaging profile"):
                    invoke("package", profile_mismatch, package_profile="Full")

                candidate_profile = root / "candidate-profile"
                invoke("package", candidate_profile, package_profile="Candidate")
                cand_manifest_path = candidate_profile / "artifact-manifest.json"
                cand_manifest = json.loads(cand_manifest_path.read_text(encoding="utf-8"))
                self.assertEqual(cand_manifest["packageProfile"], "Candidate")
                self.assertEqual(cand_manifest["packaging"]["innoStatus"], "skipped-profile")
                self.assertFalse(any(a["path"].endswith("setup.exe") for a in cand_manifest["artifacts"]))

                cand_manifest["packageProfile"] = "Full"
                cand_manifest_path.write_text(json.dumps(cand_manifest, indent=2) + "\n", encoding="utf-8", newline="\n")
                with self.assertRaisesRegex(release.ReleaseError, "Candidate manifest packaging profile"):
                    invoke("upload", candidate_profile, package_profile="Candidate")

                state.publisher_profile = "Full"
                with self.assertRaisesRegex(release.ReleaseError, "Publisher result does not match"):
                    invoke("package", root / "bad-publisher-profile", package_profile="Candidate")
                state.publisher_profile = None

                state.publisher_compression = "high"
                with self.assertRaisesRegex(release.ReleaseError, "Publisher MSI compression"):
                    invoke("package", root / "bad-publisher-compression", package_profile="Candidate")
                state.publisher_compression = None

            # Output root containment, ignore, existing, and junction/symlink ancestor guards.
            with self.assertRaises(harness_env.HarnessEnvError):
                harness_env.assert_and_prepare_output_root(
                    root,
                    fixture / "escaped-release-output",
                    git_runner=state.git_runner,
                )
            with self.assertRaises(harness_env.HarnessEnvError):
                harness_env.assert_and_prepare_output_root(
                    root,
                    root / "unignored-release-output",
                    git_runner=state.git_runner,
                )
            with self.assertRaises(harness_env.HarnessEnvError):
                harness_env.assert_and_prepare_output_root(
                    root,
                    candidate,
                    allow_existing=False,
                    git_runner=state.git_runner,
                )

            link_target = root / "link-target"
            link_target.mkdir()
            link = root / "link"
            _create_dir_link(link, link_target)
            try:
                with self.assertRaises(harness_env.HarnessEnvError):
                    harness_env.assert_and_prepare_output_root(
                        root,
                        link / "unsafe",
                        git_runner=state.git_runner,
                    )
                self.assertFalse((link_target / "unsafe").exists())
            finally:
                _remove_dir_link(link)


if __name__ == "__main__":
    unittest.main()
