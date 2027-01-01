"""Synthetic draft 60 tests. All network boundaries are replaced."""
import copy
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from zipfile import BadZipFile, ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import store_audit as store
import store_upload as upload


class DraftUpload(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.object(store, "report"))
        self.enterContext(patch.object(upload, "report"))
        self.enterContext(patch.object(store.http, "open", side_effect=AssertionError("No network")))
        self.enterContext(patch.object(upload, "verify_head"))
        self.enterContext(patch.object(store, "check_ids", return_value="60"))
        self.enterContext(patch.object(store, "images", {n: store.digest(n.encode()) for n in store.images}))
        folder = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.package = folder / store.candidate_name
        self.package.write_bytes(b"candidate")
        self.draft = {
            "status": "PendingCommit", "id": "60", "targetPublishMode": "Manual",
            "listings": {"en-us": {"baseListing": {"title": "Notepads", "images": [
                {"fileName": name, "fileStatus": "PendingUpload"} for name in store.images]}}},
            "fileUploadUrl": "https://test.blob.core.windows.net/example/staging?sig=mock",
            "applicationPackages": [{"fileName": "v1.msixupload", "fileStatus": "Uploaded", "version": "1.5.6.0"}],
            "packageDeliveryOptions": {"isMandatoryUpdate": False, "packageRollout": {"isPackageRollout": False}},
        }
        stream = io.BytesIO()
        with ZipFile(stream, "w") as z:
            for name in store.images:
                z.writestr(name, name)
        self.before = store.Audit(self.draft, stream.getvalue(), '"original"', False, 116)
        self.get = self.enterContext(patch.object(store, "request", return_value=self.draft))
        self.put = self.enterContext(patch.object(upload, "put"))
        self.readback = self.enterContext(patch.object(store, "audit"))

    def run_stage(self):
        upload.stage("test-access", self.before, self.package, "sha")

    def test_manual_gate(self):
        env = dict(GITHUB_REPOSITORY=upload.plan.REPO, GITHUB_REF="refs/heads/master",
                   GITHUB_WORKFLOW_REF=upload.plan.REPO + "/.github/workflows/store-release.yml@refs/heads/master",
                   GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_RUN_ATTEMPT="1", GITHUB_ACTOR="0x7c13",
                   STORE_MODE="upload-draft-60", STORE_CONFIRM="UPLOAD-60-2.0.0.0")
        with patch.dict(os.environ, env):
            upload.authorize()
            for key in env:
                with self.subTest(key=key), patch.dict(os.environ, {key: "other"}), self.assertRaises(SystemExit):
                    upload.authorize()

        with patch.dict(os.environ, env, STORE_MODE="replace-draft-60"):
            with self.assertRaises(SystemExit):
                upload.authorize()
            with patch.dict(os.environ, STORE_CONFIRM="REPLACE-60-2.0.0.0"):
                self.assertTrue(upload.authorize())

    def replacement(self):
        original, archive = upload.prepare(self.before, self.package)
        self.before = store.Audit(original, archive, '"pending"', True, 116)
        self.get.return_value = original
        self.enterContext(patch.object(upload, "ORIGINAL_ZIP", store.digest(archive)))
        self.package.write_bytes(b"master-build")

    def replace(self):
        upload.stage("test-access", self.before, self.package, "sha", replace=True)

    def test_replacement_writes_only_conditional_zip_and_checks_metadata(self):
        self.replacement()
        def replace_blob(req, label, status):
            self.assertEqual((req.method, req.full_url, status), ("PUT", self.draft["fileUploadUrl"], 201))
            self.assertIsNone(req.get_header("Authorization"))
            self.assertEqual(req.get_header("If-match"), '"pending"')
            with ZipFile(io.BytesIO(req.data)) as z:
                self.assertEqual(z.read(store.candidate_name), b"master-build")
                for name in store.images:
                    self.assertEqual(z.read(name), name.encode())
            self.readback.return_value = store.Audit(copy.deepcopy(self.before.draft), req.data, "new", True, 116)
        self.put.side_effect = replace_blob
        self.replace()
        self.put.assert_called_once()
        self.readback.assert_called_once()

    def test_replacement_rejects_drift(self):
        with self.assertRaises(SystemExit):
            self.replace()
        self.replacement()
        for item, key, value in ((self.before.draft, "targetPublishMode", "Immediate"),
                                 (self.before.draft["applicationPackages"][1], "fileStatus", "Uploaded"),
                                 (self.before.draft["applicationPackages"][1], "fileName", "other")):
            with patch.dict(item, {key: value}), self.assertRaises(SystemExit):
                self.replace()
        with patch.object(self.before, "archive", b"unreviewed"), self.assertRaises(SystemExit):
            self.replace()
        self.put.assert_not_called()
        self.readback.return_value = store.Audit(dict(self.before.draft, notesForCertification="drift"),
                                                 b"", "new", True, 116)
        with self.assertRaisesRegex(SystemExit, "metadata change"):
            self.replace()
        self.put.assert_called_once()

    def test_only_pinned_draft_and_conditional_blob_writes(self):
        original = copy.deepcopy(self.draft)

        def put(req, label, status):
            self.assertEqual(req.method, "PUT")
            if status == 200:
                self.assertEqual(req.full_url, store.app_url + "/submissions/60")
                self.assertEqual(req.get_header("Authorization"), "Bearer test-access")
                updated = json.loads(req.data)
                added = updated["applicationPackages"][-1]
                self.assertEqual(added["fileName"], self.package.name)
                self.assertEqual(added["fileStatus"], "PendingUpload")
                self.assertEqual(updated, dict(original, applicationPackages=original["applicationPackages"] + [added]))
                self.readback.return_value = store.Audit(updated, b"", "new", True, 116)
                return updated
            self.assertEqual(status, 201)
            self.assertEqual(req.full_url, original["fileUploadUrl"])
            self.assertIsNone(req.get_header("Authorization"))
            self.assertEqual(req.get_header("If-match"), self.before.etag)
            with ZipFile(io.BytesIO(req.data)) as z:
                self.assertEqual(sorted(z.namelist()), sorted([*store.images, self.package.name]))
                self.assertEqual(z.read(self.package.name), self.package.read_bytes())
                for name in store.images:
                    self.assertEqual(z.read(name), name.encode())
            self.readback.return_value.archive = req.data

        self.put.side_effect = put
        self.run_stage()
        self.assertEqual(self.put.call_count, 2)
        self.readback.assert_called_once()
        self.assertEqual(original, self.draft)

    def test_stop_before_writing_on_drift_or_repeat(self):
        for key, value in (("etag", None), ("pending_images", 115), ("has_v2", True), ("archive", b"bad")):
            with self.subTest(key=key), patch.object(self.before, key, value), self.assertRaises(BadZipFile if key == "archive" else SystemExit):
                self.run_stage()
        self.get.return_value = dict(self.draft, targetPublishMode="Immediate")
        with self.assertRaises(SystemExit):
            self.run_stage()
        self.put.assert_not_called()

    def test_stop_after_unexpected_metadata_or_blob_change(self):
        expected, _ = upload.prepare(self.before, self.package)
        for change in ({"id": "61"}, {"applicationPackages": expected["applicationPackages"][1:]},
                       {"listings": {}}, {"packageDeliveryOptions": {}},
                       {"fileUploadUrl": self.draft["fileUploadUrl"].replace("staging", "other")}):
            self.put.reset_mock()
            self.put.return_value = dict(expected, **change)
            with self.subTest(change=change), self.assertRaises(SystemExit):
                self.run_stage()
            self.put.assert_called_once()

    def test_no_automatic_retry_after_blob_failure(self):
        expected, _ = upload.prepare(self.before, self.package)
        self.put.side_effect = [expected, SystemExit("HTTP 412")]
        with self.assertRaisesRegex(SystemExit, "412"):
            self.run_stage()
        self.assertEqual(self.put.call_count, 2)
        self.readback.assert_not_called()

    def test_reject_readback_mismatch(self):
        expected, _ = upload.prepare(self.before, self.package)
        self.put.side_effect = [expected, None]
        self.readback.return_value = store.Audit(expected, b"changed", "new", True, 116)
        with self.assertRaisesRegex(SystemExit, "readback differs"):
            self.run_stage()

    def test_unrelated_pending_file_blocks_upload(self):
        self.draft["trailers"] = [{"fileName": "trailer.mp4", "fileStatus": "PendingUpload"}]
        with self.assertRaisesRegex(SystemExit, "Unexpected pending"):
            self.run_stage()
        self.put.assert_not_called()

    def test_read_only_audit_checks_every_listing_and_delivery(self):
        fields = {"Description": "description"}
        changes = {}
        for lang in store.locales:
            shots = [(name, "caption") for name in store.images]
            changes[lang] = dict(description="description", features=["f"] * 7, keywords=["k"] * 7), shots
            base = dict(changes[lang][0], title="Notepads", images=[
                dict(fileName=name, description=caption, fileStatus="PendingUpload", imageType="Screenshot")
                for name, caption in shots])
            self.draft["listings"][lang] = {"baseListing": base}
        live = copy.deepcopy(self.draft)
        live["packageDeliveryOptions"]["isMandatoryUpdate"] = True
        with patch.object(store, "approved_changes", return_value=(fields, changes)):
            self.assertEqual(store.check_records(live, self.draft), (False, 116))
            with patch.dict(self.draft["packageDeliveryOptions"], isMandatoryUpdate=True), self.assertRaises(SystemExit):
                store.check_records(live, self.draft)
            self.draft["listings"]["zh-cn"]["baseListing"]["images"][0]["description"] = "changed"
            with self.assertRaises(SystemExit):
                store.check_records(live, self.draft)

    def test_cannot_replace_an_unreviewed_image(self):
        with patch.dict(store.images, {"diff.png": "changed"}), self.assertRaises(SystemExit):
            self.run_stage()
        self.put.assert_not_called()
