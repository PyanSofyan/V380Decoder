import json
import os
import pathlib
import sys
import tarfile
import tempfile
import unittest
import zipfile
from unittest.mock import Mock, patch

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "scripts"))
import release_guard as guard
import release_manifest as manifest

SHA = "a" * 40
OLD = "b" * 40
TAG = "v1.1.0"


class FakeApi:
    def __init__(self, actual=None, existing=False):
        self.actual = actual
        self.existing = existing
        self.creates = []

    def reject_existing_release(self, tag):
        if self.existing:
            raise guard.ReleaseError("existing release")

    def tag_commit(self, tag):
        return self.actual

    def create_tag(self, tag, sha):
        self.creates.append((tag, sha))
        self.actual = sha


class GuardTests(unittest.TestCase):
    def test_pull_request_has_no_version(self):
        self.assertEqual("", guard.release_tag("pull_request", "refs/pull/42/merge", "v1.0.4"))

    def test_manual_new_version_from_main(self):
        self.assertEqual(TAG, guard.release_tag("workflow_dispatch", "refs/heads/main", TAG))

    def test_manual_on_matching_tag(self):
        self.assertEqual(TAG, guard.release_tag("workflow_dispatch", "refs/tags/" + TAG, TAG))

    def test_wrong_ref_and_version_fail(self):
        for event, ref, version in (
            ("workflow_dispatch", "refs/heads/feature", TAG),
            ("workflow_dispatch", "refs/tags/v1.0.4", TAG),
            ("workflow_dispatch", "refs/heads/main", "v1.1.0\nother=bad"),
            ("push", "refs/heads/main", TAG),
            ("push", "refs/tags/bad", ""),
        ):
            with self.subTest(event=event, ref=ref), self.assertRaises(guard.ReleaseError):
                guard.release_tag(event, ref, version)

    def test_tag_push(self):
        self.assertEqual(TAG, guard.release_tag("push", "refs/tags/" + TAG, ""))

    def test_missing_manual_tag_is_not_created_during_preflight(self):
        api = FakeApi()
        guard.check_release(api, TAG, SHA, may_create=True)
        self.assertEqual([], api.creates)

    def test_reserve_new_manual_tag_at_exact_sha(self):
        api = FakeApi()
        guard.check_release(api, TAG, SHA, may_create=True, reserve=True)
        self.assertEqual([(TAG, SHA)], api.creates)
        guard.check_release(api, TAG, SHA)

    def test_missing_push_tag_rejected(self):
        api = FakeApi()
        with self.assertRaises(guard.ReleaseError):
            guard.check_release(api, TAG, SHA)
        self.assertEqual([], api.creates)

    def test_mismatch_and_existing_release_rejected(self):
        for api in (FakeApi(OLD), FakeApi(SHA, True), FakeApi(None, True)):
            with self.subTest(api=api), self.assertRaises(guard.ReleaseError):
                guard.check_release(api, TAG, SHA, may_create=True, reserve=True)
            self.assertEqual([], api.creates)

    def test_matching_unpublished_tag_not_recreated(self):
        api = FakeApi(SHA)
        guard.check_release(api, TAG, SHA, reserve=True)
        self.assertEqual([], api.creates)

    def test_competing_tag_change_rejected(self):
        api = FakeApi()
        api.create_tag = Mock(side_effect=lambda *_: setattr(api, "actual", OLD))
        with self.assertRaises(guard.ReleaseError):
            guard.check_release(api, TAG, SHA, may_create=True, reserve=True)

    def test_annotated_tag_peeled(self):
        api = guard.GitHub("https://api.github.com", "owner/repo", "fake-token")
        tag_ref = {"ref": "refs/tags/" + TAG, "object": {"type": "tag", "sha": OLD}}
        api.request = Mock(side_effect=[tag_ref, {"object": {"type": "commit", "sha": SHA}}])
        self.assertEqual(SHA, api.tag_commit(TAG))

    def test_non_commit_tag_rejected(self):
        api = guard.GitHub("https://api.github.com", "owner/repo", "fake-token")
        api.request = Mock(return_value={"ref": "refs/tags/" + TAG, "object": {"type": "blob", "sha": OLD}})
        with self.assertRaises(guard.ReleaseError):
            api.tag_commit(TAG)

    def test_draft_on_second_page_rejected(self):
        api = guard.GitHub("https://api.github.com", "owner/repo", "fake-token")
        api.request = Mock(side_effect=[[{"tag_name": "other"}] * 100, [{"tag_name": TAG, "draft": True}]])
        with self.assertRaises(guard.ReleaseError):
            api.reject_existing_release(TAG)
        self.assertEqual(2, api.request.call_count)

    def test_api_denial_is_not_absence(self):
        api = guard.GitHub("https://api.github.com", "owner/repo", "fake-token")
        with patch("urllib.request.urlopen", side_effect=guard.urllib.error.HTTPError(
                "https://api.github.com", 403, "denied", None, None)):
            with self.assertRaises(guard.ReleaseError):
                api.tag_commit(TAG)

    def test_tag_not_found_read_is_absence(self):
        api = guard.GitHub("https://api.github.com", "owner/repo", "fake-token")
        with patch("urllib.request.urlopen", side_effect=guard.urllib.error.HTTPError(
                "https://api.github.com", 404, "not found", None, None)):
            self.assertIsNone(api.tag_commit(TAG))
            with self.assertRaises(guard.ReleaseError):
                api.create_tag(TAG, SHA)


class ManifestTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = pathlib.Path(self.temp.name)
        env = patch.dict(os.environ, {"SOURCE_COMMIT": SHA, "RELEASE_TAG": TAG,
                                     "GITHUB_REPOSITORY": "owner/repo", "GITHUB_RUN_ID": "123"})
        env.start()
        self.addCleanup(env.stop)

    def create_archive(self, rid, *, wrong_sha=False):
        directory = self.root / rid
        directory.mkdir()
        staging = self.root / (rid + "-staging")
        staging.mkdir()
        pins = manifest.pins()
        native = staging / "FFmpeg-build-info.txt"
        native.write_text(f"Target: {rid}\nFFmpeg commit: {pins['ffmpeg_commit']}\nx264 commit: {pins['x264_commit']}\n")
        manifest.write_info(rid, staging)
        info = staging / manifest.INFO_NAME
        if wrong_sha:
            value = json.loads(info.read_text())
            value["source_commit"] = OLD
            info.write_text(json.dumps(value))
        path = manifest.platform_archive(rid, directory)
        if rid.startswith("win-"):
            with zipfile.ZipFile(path, "w") as archive:
                for file in (info, native):
                    archive.write(file, file.name)
        else:
            with tarfile.open(path, "w:gz") as archive:
                for file in (info, native):
                    archive.add(file, arcname=file.name)
        pathlib.Path(str(path) + ".sha256").write_text(f"{manifest.digest(path)}  {path.name}\n")
        return path

    def test_zip_and_tar_verify(self):
        for rid in ("linux-x64", "win-x64"):
            path = self.create_archive(rid)
            self.assertEqual(SHA, manifest.verify_archive(rid, path)["source_commit"])

    def test_wrong_sha_rejected_even_with_valid_checksum(self):
        path = self.create_archive("linux-arm", wrong_sha=True)
        with self.assertRaises(ValueError):
            manifest.verify_archive("linux-arm", path)

    def test_wrong_ffmpeg_pin_rejected(self):
        expected = manifest.metadata("linux-x64")
        with self.assertRaises(ValueError):
            manifest.check_native_info("Target: linux-x64\nFFmpeg commit: " + OLD, expected)

    def test_digest_mismatch_and_wrong_name_rejected(self):
        path = self.create_archive("linux-arm64")
        checksum = pathlib.Path(str(path) + ".sha256")
        checksum.write_text(f"{manifest.digest(path)}  other.tar.gz")
        with self.assertRaises(ValueError):
            manifest.checked_asset(path)
        checksum.write_text(f"{'0'*64}  {path.name}")
        with self.assertRaises(ValueError):
            manifest.checked_asset(path)

    def test_manifest_all_archives_and_corresponding_source(self):
        for rid in manifest.RIDS:
            self.create_archive(rid)
        source = self.root / "ffmpeg-sources" / "ffmpeg-sources.tar.gz"
        source.parent.mkdir()
        source.write_bytes(b"synthetic source archive")
        pathlib.Path(str(source) + ".sha256").write_text(f"{manifest.digest(source)}  {source.name}\n")
        result = self.root / "manifest.json"
        manifest.assemble(self.root, result)
        value = json.loads(result.read_text())
        self.assertEqual(SHA, value["source_commit"])
        self.assertEqual(TAG, value["release_tag"])
        self.assertEqual(6, len(value["assets"]))

    def test_missing_platform_archive_fails(self):
        with self.assertRaises(OSError):
            manifest.assemble(self.root, self.root / "manifest.json")


if __name__ == "__main__":
    unittest.main()

