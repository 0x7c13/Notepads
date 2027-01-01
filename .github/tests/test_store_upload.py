"""Synthetic multi-release Store coverage. No credentials or live services."""
import copy
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import store_audit as store
import store_upload as upload
import store_listings as listings
from store_packages import filename


def archive(entries):
    body = io.BytesIO()
    with ZipFile(body, "w") as z:
        for name, data in entries.items():
            z.writestr(name, data)
    return body.getvalue()


class StoreStage(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.object(store, "report"))
        self.enterContext(patch.object(upload, "report"))
        self.enterContext(patch.object(store.http, "open", side_effect=AssertionError("No network")))
        self.enterContext(patch.object(upload.guard, "verify_head"))
        self.version = "7.12.13.0"
        self.path = Path(self.enterContext(tempfile.TemporaryDirectory())) / filename(self.version)
        self.path.write_bytes(b"candidate")
        self.live = {
            "id": "9001", "applicationPackages": [
                {"fileName": "old.msixupload", "version": "1.3.4.0", "fileStatus": "Uploaded"},
                {"fileName": "stable.msixupload", "version": "7.9.20.1", "fileStatus": "Uploaded"}],
            "listings": {"en-us": {"baseListing": {"title": "Notepads", "description": "editor", "images": [
                {"fileName": "editor.png", "imageType": "Screenshot", "fileStatus": "Uploaded",
                 "description": "Sample"}]}}},
        }
        self.draft = dict(copy.deepcopy(self.live), id="9203", status="PendingCommit", targetPublishMode="Manual",
                          packageDeliveryOptions={"isMandatoryUpdate": False, "packageRollout": {"isPackageRollout": False}},
                          fileUploadUrl="https://test.blob.core.windows.net/container/key?sig=mock")
        self.identity_impl = store.identities
        self.ids = self.enterContext(patch.object(store, "identities", return_value=("9001", "9203")))
        self.get = self.enterContext(patch.object(store, "record",
            side_effect=lambda access, key: self.live if key == "9001" else self.draft))
        self.put = self.enterContext(patch.object(upload, "put"))
        self.before = store.audit("mock")

    def stage(self, replace=False, review=None):
        upload.stage("mock", self.before, self.path, self.version, review or self.before.key, replace=replace)

    def write(self, req, label, status):
        self.assertEqual(req.method, "PUT")
        if status == 200:
            self.assertEqual(req.full_url, store.app_url + "/submissions/9203")
            self.assertEqual(req.get_header("Authorization"), "Bearer mock")
            self.draft = json.loads(req.data)
            self.assertEqual(self.draft["applicationPackages"][:-1], self.live["applicationPackages"])
            return self.draft
        self.assertEqual(status, 201)
        self.assertEqual(req.full_url, self.draft["fileUploadUrl"])
        self.assertIsNone(req.get_header("Authorization"))
        with ZipFile(io.BytesIO(req.data)) as z:
            self.assertEqual(z.read(self.path.name), self.path.read_bytes())
            for name in self.before.images:
                self.assertEqual(z.read(name), b"picture")
        self.read.return_value = (req.data, '"new"')

    def test_new_release_without_pending_images(self):
        self.put.side_effect = self.write
        with patch.object(store, "read_archive") as self.read:
            self.stage()
        self.assertEqual(self.put.call_count, 2)
        self.assertEqual(self.put.call_args.args[0].get_header("If-none-match"), "*")

    def test_pending_images_and_conditional_replacement(self):
        image = self.draft["listings"]["en-us"]["baseListing"]["images"][0]
        image["fileStatus"] = "PendingUpload"
        raw = archive({"editor.png": b"picture"})
        expected = {"editor.png": store.digest(b"picture")}
        with patch.object(store, "check_listings", return_value=expected), patch.object(store, "read_archive") as self.read:
            self.read.return_value = (raw, '"initial"')
            self.before = store.audit("mock")
            self.put.side_effect = self.write
            self.stage()
            self.assertEqual(self.put.call_args.args[0].get_header("If-match"), '"initial"')
            previous = self.before
            self.before = store.audit("mock")
            self.put.reset_mock()
            self.path.write_bytes(b"rebuilt")
            with self.assertRaises(SystemExit):
                self.stage(True, previous.key)
            self.put.assert_not_called()
            self.stage(True)
            self.put.assert_called_once()
            self.assertEqual(self.put.call_args.args[0].get_header("If-match"), '"new"')

    def test_no_write_on_identity_change_or_unconfirmed_replacement(self):
        with self.assertRaises(SystemExit):
            self.stage(True)
        self.ids.return_value = ("9001", "9204")
        with self.assertRaises(SystemExit):
            self.stage()
        self.put.assert_not_called()

    def test_reject_removed_or_modified_inherited_package(self):
        self.draft["applicationPackages"].reverse()
        store.audit("mock")
        self.draft["applicationPackages"][0]["version"] = "1.4.0.0"
        with self.assertRaises(SystemExit):
            store.audit("mock")
        self.draft["applicationPackages"].pop()
        with self.assertRaises(SystemExit):
            store.audit("mock")

    def test_refuse_unexpected_pending_or_changed_content(self):
        for change in ({"trailers": [{"fileName": "trailer", "fileStatus": "PendingUpload"}]},
                       {"status": "Certification"}, {"statusDetails": {"errors": ["error"]}},
                       {"targetPublishMode": "SpecificDate"}):
            with patch.dict(self.draft, change), self.assertRaises(SystemExit):
                store.audit("mock")
        delivery = self.draft["packageDeliveryOptions"]
        for change in ({"isMandatoryUpdate": True}, {"packageRollout": {"isPackageRollout": True}}):
            with patch.dict(delivery, change), self.assertRaises(SystemExit):
                store.audit("mock")
        self.draft["listings"]["en-us"]["baseListing"]["images"][0]["description"] = "changed"
        with self.assertRaises(SystemExit):
            store.audit("mock")

    def test_never_downgrade_or_reuse_a_published_version(self):
        for v in ("7.9.20.0", "7.9.20.1", "1.3.4.0", "3.4.5.0"):
            with self.assertRaises((SystemExit, ValueError)):
                self.before.newer(v)
        self.before.newer("7.10.0.0")

    def test_unconfirmed_write_or_invalid_readback_stops(self):
        self.put.side_effect = SystemExit("HTTP 412")
        with self.assertRaisesRegex(SystemExit, "412"):
            self.stage()
        self.put.assert_called_once()
        self.put.reset_mock()
        self.put.side_effect = [dict(self.draft, listings={})]
        with self.assertRaises(SystemExit):
            self.stage()
        self.put.assert_called_once()

    def test_reject_modified_images_and_extra_files(self):
        for contents in ({"a.png": b"wrong"}, {"a.png": b"x", "extra": b"other"}):
            with self.assertRaises(SystemExit):
                store.check_archive(archive(contents), {"a.png": store.digest(b"x")}, None)

    def test_snapshot_ignores_rotating_query_only(self):
        key = self.before.key
        self.draft["fileUploadUrl"] += "&changed"
        self.assertEqual(key, self.before.key)
        self.draft["pricing"] = {"changed": True}
        self.assertNotEqual(key, self.before.key)

    def test_new_store_ids_change_the_approval_even_for_identical_content(self):
        key = self.before.key
        with patch.dict(self.live, id="1111"), self.assertRaises(SystemExit):
            self.before.review(key)
        with patch.dict(self.draft, id="1112"), self.assertRaises(SystemExit):
            self.before.review(key)

    def test_submission_identity_validation(self):
        app = dict(id=store.product, packageIdentityName="19282JackieLiu.Notepads-Beta",
                   publisherName="CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804",
                   lastPublishedApplicationSubmission={"id": "7000"}, pendingApplicationSubmission={"id": "7001"})
        with patch.object(store, "request", return_value=app):
            self.assertEqual(self.identity_impl("mock"), ("7000", "7001"))
            with patch.dict(app, pendingApplicationSubmission=None):
                self.assertEqual(self.identity_impl("mock"), ("7000", None))
            for change in ({"pendingApplicationSubmission": {"id": "7000"}},
                           {"pendingApplicationSubmission": {"id": "invalid"}},
                           {"id": "other"}, {"publisherName": "other"}):
                with patch.dict(app, change), self.assertRaises(SystemExit):
                    self.identity_impl("mock")

    def test_reject_inconsistent_package_reference(self):
        for version in ("7.0.0.0", "8.1.4.0"):
            pending = {"fileName": filename("7.0.0.0"), "version": version, "fileStatus": "PendingUpload"}
            with patch.dict(self.draft, applicationPackages=self.draft["applicationPackages"] + [pending]):
                with self.assertRaises((ValueError, SystemExit)):
                    store.audit("mock")

    def test_reject_readback_mismatch(self):
        self.put.side_effect = self.write
        with patch.object(store, "read_archive", side_effect=lambda *a: (b"wrong", '"new"')) as self.read:
            with self.assertRaisesRegex(SystemExit, "readback"):
                self.stage()
        self.assertEqual(self.put.call_count, 2)

    def test_csv_digest_covers_locale_text_and_captions(self):
        base = self.draft["listings"]["en-us"]["baseListing"]
        base["description"] = "updated"
        expected = listings.contents(base, [("editor.png", "Sample")])
        with patch.object(listings, "POLICY") as policy:
            policy.read_text.return_value = json.dumps(
                {"listing_sha256": listings.fingerprint({"en-us": expected}), "images": {}})
            self.assertEqual(listings.check_listings(self.live, self.draft, store.report), {})
            base["images"][0]["description"] = "drift"
            with self.assertRaises(SystemExit):
                listings.check_listings(self.live, self.draft, store.report)
