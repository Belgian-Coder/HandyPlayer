"""Offline unit tests for draft-only GitHub release uploader (migrated from tests/Draft.Tests.ps1)."""

from __future__ import annotations

import errno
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


publish_draft = _load("eng/publish_draft.py", "handy_eng_publish_draft")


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
    raw = tempfile.mkdtemp(prefix="handy-draft-")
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


class _MockGhState:
    def __init__(self, fixture_root: Path, artifact: dict[str, Any], sha: str) -> None:
        self.fixture_root = fixture_root
        self.artifact = artifact
        self.sha = sha
        self.tag = f"ci-test-win-x64-full-{sha}"
        self.reset()

    def reset(self) -> None:
        self.calls: list[list[str]] = []
        self.payloads: dict[str, bytes] = {}
        self.release: dict[str, Any] | None = None
        self.failure = ""
        self.has_tag = False
        self.tag_type = "commit"
        self.tag_sha = self.sha
        self.publish_after_upload = False
        self.no_digest = False
        self.remote_commit_sha = self.sha
        self.corrupt_download = False
        self.waits: list[float] = []
        self.created = False
        self.visibility_misses = 0
        self.post_create_reads = 0
        self.post_create_failure = ""

    def new_release(self) -> dict[str, Any]:
        return {
            "id": 123,
            "tag_name": self.tag,
            "target_commitish": self.sha,
            "draft": True,
            "html_url": f"https://github.com/Belgian-Coder/HandyPlayer/releases/tag/{self.tag}",
            "assets": [],
        }

    def sleep_fn(self, seconds: float) -> None:
        self.waits.append(seconds)

    def runner(self, test: unittest.TestCase, args: Sequence[str]) -> tuple[int, str, str]:
        argv = list(args)
        self.calls.append(argv)
        operation = "api" if argv[0] == "api" else argv[1]
        if operation == self.failure:
            return 17, "mock-sensitive-output", "mock-sensitive-output"
        if argv[0] == "api":
            test.assertEqual(argv[1:5], ["--hostname", "github.com", "--method", "GET"])
            endpoint = argv[5]
            if endpoint == f"repos/Belgian-Coder/HandyPlayer/git/commits/{self.sha}":
                return 0, json.dumps({"sha": self.remote_commit_sha}), ""
            if endpoint == f"repos/Belgian-Coder/HandyPlayer/git/matching-refs/tags/{self.tag}":
                if self.has_tag:
                    return (
                        0,
                        json.dumps(
                            [
                                {
                                    "ref": f"refs/tags/{self.tag}",
                                    "object": {"type": self.tag_type, "sha": self.tag_sha},
                                }
                            ]
                        ),
                        "",
                    )
                return 0, "[]", ""
            if endpoint == "repos/Belgian-Coder/HandyPlayer/releases?per_page=100":
                test.assertIn("--paginate", argv)
                test.assertIn("--slurp", argv)
                if self.created:
                    self.post_create_reads += 1
                    if self.post_create_failure == "api":
                        return 17, "mock-sensitive-output", "mock-sensitive-output"
                    if self.post_create_reads <= self.visibility_misses:
                        return 0, "[[]]", ""
                pages = [[] if self.release is None else [self.release]]
                return 0, json.dumps(pages), ""
            raise AssertionError(f"Unexpected mock endpoint: {endpoint}")

        test.assertEqual(argv[0], "release")
        test.assertEqual(argv[2], self.tag)
        test.assertIn("--repo", argv)
        test.assertIn("github.com/Belgian-Coder/HandyPlayer", argv)
        test.assertNotIn("--clobber", argv)
        if argv[1] == "create":
            test.assertIsNone(self.release)
            test.assertIn("--draft", argv)
            test.assertEqual(argv[argv.index("--target") + 1], self.sha)
            notes_path = Path(argv[argv.index("--notes-file") + 1])
            test.assertTrue(notes_path.is_file())
            test.assertNotIn("--generate-notes", argv)
            self.release = self.new_release()
            self.created = True
            if self.post_create_failure == "non-draft":
                self.release["draft"] = False
            elif self.post_create_failure == "wrong-source":
                self.release["target_commitish"] = "main"
            elif self.post_create_failure == "wrong-asset":
                self.release["assets"] = [
                    {
                        "name": Path(self.artifact["path"]).name,
                        "size": self.artifact["size"],
                        "state": "uploaded",
                        "digest": "sha256:" + ("f" * 64),
                    }
                ]
            return 0, "https://github.com/premature-url-must-be-captured", ""
        if argv[1] == "upload":
            assert self.release is not None
            path = Path(argv[-1])
            name = path.name
            test.assertNotIn(name, [a["name"] for a in self.release["assets"]])
            data = path.read_bytes()
            self.payloads[name] = data
            digest = hashlib.sha256(data).hexdigest()
            asset: dict[str, Any] = {"name": name, "size": len(data), "state": "uploaded"}
            if not self.no_digest:
                asset["digest"] = f"sha256:{digest}"
            self.release["assets"].append(asset)
            if self.publish_after_upload:
                self.release["draft"] = False
            return 0, "mock-upload-output", ""
        if argv[1] == "download":
            name = argv[argv.index("--pattern") + 1]
            directory = Path(argv[argv.index("--dir") + 1]).resolve()
            test.assertTrue(str(directory).startswith(str(self.fixture_root)))
            test.assertEqual(list(directory.iterdir()), [])
            data = bytearray(self.payloads[name])
            if self.corrupt_download:
                data[0] ^= 1
            (directory / name).write_bytes(bytes(data))
            return 0, "", ""
        raise AssertionError(f"Unexpected mock operation: {argv[1]}")


class DraftUploadTests(unittest.TestCase):
    def _assert_fails(self, action: Any, pattern: str) -> None:
        with self.assertRaisesRegex(publish_draft.PublishDraftError, pattern) as ctx:
            action()
        self.assertNotIn("mock-sensitive-output", str(ctx.exception))

    def test_draft_upload_lifecycle_idempotence_visibility_and_failures(self) -> None:
        sha = "0123456789abcdef0123456789abcdef01234567"
        with _temp_dir() as fixture:
            artifact_path = fixture / "HandyPlayer-ci-test-win-x64.zip"
            artifact_path.write_text("validated package fixture", encoding="utf-8")
            artifact = {
                "path": str(artifact_path),
                "size": artifact_path.stat().st_size,
                "sha256": _sha256_file(artifact_path),
            }
            state = _MockGhState(fixture, artifact, sha)

            def new_req(name: str) -> Path:
                d = fixture / name
                d.mkdir()
                return d

            def upload(directory: Path, *, pkg_profile: str = "Full", artifacts: list[dict[str, Any]] | None = None) -> dict[str, Any]:
                return publish_draft.invoke_draft_upload(
                    repository="Belgian-Coder/HandyPlayer",
                    source_sha=sha,
                    target="win-x64",
                    artifacts=[artifact] if artifacts is None else artifacts,
                    output_directory=directory,
                    native_acceptance="not performed",
                    package_profile=pkg_profile,
                    runner=lambda args: state.runner(self, args),
                    sleep_fn=state.sleep_fn,
                )

            # Create draft once, upload package + portable manifest.
            created_dir = new_req("created")
            result = upload(created_dir)
            self.assertEqual(result["tag"], state.tag)
            self.assertEqual(len(result["artifacts"]), 2)
            self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "create"]), 1)
            self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "upload"]), 2)
            self.assertTrue((created_dir / "draft-upload.json").is_file())
            manifest_text = (created_dir / "draft-manifest.json").read_text(encoding="utf-8")
            self.assertNotIn(str(fixture), manifest_text)
            manifest = json.loads(manifest_text)
            self.assertEqual(manifest["sourceSha"], sha)
            self.assertEqual(manifest["target"], "win-x64")
            self.assertEqual(manifest["nativeAcceptance"], "not performed")
            self.assertEqual(manifest["packageProfile"], "Full")
            self.assertEqual(result["packageProfile"], "Full")
            self.assertEqual(state.waits, [])

            # Idempotent retry on same and fresh request directory.
            state.calls.clear()
            retry = upload(created_dir)
            fresh_dir = new_req("existing")
            existing = upload(fresh_dir)
            self.assertEqual(retry["url"], existing["url"])
            self.assertEqual([c for c in state.calls if c[:2] in (["release", "create"], ["release", "upload"])], [])
            self.assertEqual(state.waits, [])
            self.assertEqual(
                _sha256_file(created_dir / "draft-manifest.json"),
                _sha256_file(fresh_dir / "draft-manifest.json"),
            )

            # Missing digests fall back to downloaded byte hashes.
            state.no_digest = True
            assert state.release is not None
            for asset in state.release["assets"]:
                asset.pop("digest", None)
            state.calls.clear()
            upload(new_req("download-verify"))
            self.assertGreaterEqual(sum(1 for c in state.calls if c[:2] == ["release", "download"]), 2)

            # Corrupt downloaded bytes prevent mutation.
            state.corrupt_download = True
            state.calls.clear()
            self._assert_fails(lambda: upload(new_req("corrupt-download")), "different SHA-256")
            self.assertEqual([c for c in state.calls if c[:2] in (["release", "create"], ["release", "upload"])], [])
            state.corrupt_download = False
            state.failure = "download"
            self._assert_fails(lambda: upload(new_req("failed-download")), r"GitHub CLI failed \(exit 17\)")

            # Delayed visibility uses exactly three bounded waits (0.5, 1.0, 2.0 s).
            state.reset()
            state.visibility_misses = 3
            delayed_dir = new_req("delayed-visibility")
            upload(delayed_dir)
            self.assertEqual(state.waits, [0.5, 1.0, 2.0])
            self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "create"]), 1)
            self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "upload"]), 2)
            self.assertTrue((delayed_dir / "draft-upload.json").is_file())

            # Bounded absence stops after 4 post-create reads.
            state.reset()
            state.visibility_misses = 4
            absent_dir = new_req("bounded-absence")
            self._assert_fails(lambda: upload(absent_dir), r"Draft release.*was not found")
            self.assertEqual(state.post_create_reads, 4)
            self.assertEqual(state.waits, [0.5, 1.0, 2.0])
            self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "create"]), 1)
            self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "upload"]), 0)
            self.assertFalse((absent_dir / "draft-upload.json").exists())

            # Post-create error or invalid visible draft fails immediately.
            for kind, pattern in (
                ("api", r"GitHub CLI failed \(exit 17\)"),
                ("non-draft", "is not a draft"),
                ("wrong-source", "exact source commit"),
                ("wrong-asset", "different SHA-256"),
            ):
                with self.subTest(post_create_failure=kind):
                    state.reset()
                    state.post_create_failure = kind
                    failed_dir = new_req(f"post-create-{kind}")
                    self._assert_fails(lambda d=failed_dir: upload(d), pattern)
                    self.assertEqual(state.post_create_reads, 1)
                    self.assertEqual(state.waits, [])
                    self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "create"]), 1)
                    self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "upload"]), 0)
                    self.assertFalse((failed_dir / "draft-upload.json").exists())

            # Missing remote commit prevents mutation.
            state.reset()
            state.remote_commit_sha = "f" * 40
            self._assert_fails(lambda: upload(new_req("remote-commit")), "Source commit was not found exactly")
            self.assertEqual([c for c in state.calls if c[0] == "release"], [])

            # Tampered local receipt fails before network access.
            state.reset()
            tampered_dir = new_req("tampered-receipt")
            upload(tampered_dir)
            receipt_path = tampered_dir / "draft-upload.json"
            receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
            receipt["target"] = "linux-x64"
            receipt_path.write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8", newline="\n")
            state.calls.clear()
            self._assert_fails(lambda: upload(tampered_dir), "differs; refusing to overwrite")
            self.assertEqual(state.calls, [])

            # Published release and wrong target_commitish refused.
            state.reset()
            state.release = state.new_release()
            state.release["draft"] = False
            self._assert_fails(lambda: upload(new_req("non-draft")), "is not a draft")
            self.assertEqual([c for c in state.calls if c[0] == "release"], [])

            state.reset()
            state.release = state.new_release()
            state.release["target_commitish"] = "main"
            self._assert_fails(lambda: upload(new_req("wrong-target")), "exact source commit")
            self.assertEqual([c for c in state.calls if c[0] == "release"], [])

            # Conflicting tag (wrong-commit or annotated) prevents mutation.
            for kind in ("wrong-commit", "annotated"):
                with self.subTest(tag_conflict=kind):
                    state.reset()
                    state.has_tag = True
                    if kind == "wrong-commit":
                        state.tag_sha = "f" * 40
                    else:
                        state.tag_type = "tag"
                    self._assert_fails(
                        lambda k=kind: upload(new_req(k)),
                        "does not point directly to source commit",
                    )
                    self.assertEqual([c for c in state.calls if c[0] == "release"], [])

            # Wrong remote asset hash and unexpected remote asset.
            state.reset()
            state.release = state.new_release()
            state.release["assets"] = [
                {
                    "name": artifact_path.name,
                    "size": artifact["size"],
                    "state": "uploaded",
                    "digest": "sha256:" + ("f" * 64),
                }
            ]
            self._assert_fails(lambda: upload(new_req("wrong-asset")), "different SHA-256")
            self.assertEqual([c for c in state.calls if c[0] == "release"], [])

            state.reset()
            state.release = state.new_release()
            state.release["assets"] = [{"name": "unexpected.zip", "size": 1, "state": "uploaded", "digest": None}]
            self._assert_fails(lambda: upload(new_req("unexpected-asset")), "Unexpected or duplicate release asset")
            self.assertEqual([c for c in state.calls if c[0] == "release"], [])

            # CLI failures stop later uploads and do not wait or write a receipt.
            for operation in ("api", "create", "upload"):
                with self.subTest(cli_failure=operation):
                    state.reset()
                    state.failure = operation
                    fail_dir = new_req(f"failure-{operation}")
                    self._assert_fails(lambda d=fail_dir: upload(d), r"GitHub CLI failed \(exit 17\)")
                    self.assertFalse((fail_dir / "draft-upload.json").exists())
                    self.assertEqual(state.waits, [])
                    ops = [c[1] for c in state.calls if c[0] == "release"]
                    if operation in ("api", "create"):
                        self.assertNotIn("upload", ops)
                    else:
                        self.assertEqual(ops.count("upload"), 1)

            # Racing publication prevents second upload and receipt.
            state.reset()
            state.publish_after_upload = True
            race_dir = new_req("racing-publication")
            self._assert_fails(lambda: upload(race_dir), "is not a draft")
            self.assertFalse((race_dir / "draft-upload.json").exists())
            self.assertEqual(sum(1 for c in state.calls if c[:2] == ["release", "upload"]), 1)

            # Bad local artifact hash fails before gh.
            state.reset()
            bad_artifact = {**artifact, "sha256": "f" * 64}
            self._assert_fails(lambda: upload(new_req("wrong-local"), artifacts=[bad_artifact]), "validated size/SHA-256")
            self.assertEqual(state.calls, [])

            # File symlink refusal tests (only if host allows creating file symlinks).
            probe_link = fixture / "link-permission-probe"
            can_file_link = True
            try:
                probe_link.symlink_to(artifact_path)
            except OSError as exc:
                if (
                    isinstance(exc, PermissionError)
                    or exc.errno in (errno.EPERM, errno.EACCES)
                    or getattr(exc, "winerror", None) in (5, 1314)
                ):
                    can_file_link = False
                else:
                    raise
            if can_file_link:
                for reserved in ("draft-manifest.json", "draft-notes.md", "draft-upload.json"):
                    state.reset()
                    d = new_req(f"linked-{reserved}")
                    target_path = created_dir / reserved
                    target_hash = _sha256_file(target_path)
                    (d / reserved).symlink_to(target_path)
                    self._assert_fails(lambda dir_=d: upload(dir_), "Symbolic links and reparse points are not allowed")
                    self.assertEqual(state.calls, [])
                    self.assertEqual(len(list(d.iterdir())), 1)
                    self.assertEqual(_sha256_file(target_path), target_hash)

                state.reset()
                d = new_req("linked-staged-file")
                staging = d / "draft-assets"
                staging.mkdir()
                (staging / artifact_path.name).symlink_to(artifact_path)
                self._assert_fails(lambda: upload(d), "Symbolic links and reparse points are not allowed")
                self.assertEqual(state.calls, [])
                self.assertEqual(len(list(d.iterdir())), 1)
                self.assertEqual(_sha256_file(artifact_path), artifact["sha256"])

                state.reset()
                d = new_req("linked-artifact")
                linked_pkg = d / "linked-package.zip"
                linked_pkg.symlink_to(artifact_path)
                linked_artifact = {**artifact, "path": str(linked_pkg)}
                self._assert_fails(
                    lambda: upload(d, artifacts=[linked_artifact]),
                    "Symbolic links and reparse points are not allowed",
                )
                self.assertEqual(state.calls, [])
                self.assertEqual(len(list(d.iterdir())), 1)

            # Linked output directory and linked ancestor refused before gh.
            state.reset()
            target_dir = new_req("linked-output-target")
            linked_dir = fixture / "linked-output"
            _create_dir_link(linked_dir, target_dir)
            try:
                self._assert_fails(lambda: upload(linked_dir), "Symbolic links and reparse points are not allowed")
                self.assertEqual(state.calls, [])
                self.assertEqual(list(target_dir.iterdir()), [])
                child = target_dir / "child"
                child.mkdir()
                self._assert_fails(
                    lambda: upload(linked_dir / "child"),
                    "Symbolic links and reparse points are not allowed",
                )
                self.assertEqual(state.calls, [])
                self.assertEqual(list(child.iterdir()), [])
            finally:
                _remove_dir_link(linked_dir)

            # Profile binding: Candidate refused against Full receipt, succeeds fresh, rejects Inno EXE.
            state.reset()
            profile_dir = new_req("profile-bound")
            upload(profile_dir)
            state.calls.clear()
            self._assert_fails(
                lambda: upload(profile_dir, pkg_profile="Candidate"),
                "differs; refusing to overwrite",
            )
            self.assertEqual(state.calls, [])

            state.reset()
            state.tag = f"ci-test-win-x64-candidate-{sha}"
            candidate_res = upload(new_req("candidate"), pkg_profile="Candidate")
            self.assertEqual(candidate_res["packageProfile"], "Candidate")
            self.assertEqual(candidate_res["tag"], state.tag)

            state.reset()
            exe_path = fixture / "HandyPlayer-test-win-x64-setup.exe"
            exe_path.write_text("mock optional installer", encoding="utf-8")
            exe_artifact = {
                "path": str(exe_path),
                "size": exe_path.stat().st_size,
                "sha256": _sha256_file(exe_path),
            }
            exe_dir = new_req("candidate-exe-refused")
            self._assert_fails(
                lambda: upload(exe_dir, pkg_profile="Candidate", artifacts=[exe_artifact]),
                "must not upload an Inno EXE",
            )
            self.assertEqual(state.calls, [])
            self.assertEqual(list(exe_dir.iterdir()), [])


if __name__ == "__main__":
    unittest.main()
