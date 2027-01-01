"""No network, credentials, installation or release needed."""
import base64
import copy
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from xml.etree import ElementTree as ET
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import github_release as release
import release_packages as packages
import store_download as store
from store_plan import sha


class Retail(unittest.TestCase):
    def setUp(self):
        self.digest = base64.b64encode(bytes(32)).decode()
        self.full = store.IDENTITY["Name"] + "_3.2.1.0_neutral_~_echhpq9pdbte8"
        self.item = dict(PackageFullName=self.full, PackageFormat="MsixBundle", HashAlgorithm="SHA256",
                         Hash=self.digest, MaxDownloadSizeInBytes=128,
                         FulfillmentData=dict(ProductId=store.product, WuCategoryId="cat"))

    def test_retail_sku_dedup_and_exact_version(self):
        items = [self.item, dict(self.item), dict(self.item, PackageFullName="older")]
        doc = {"Product": {"DisplaySkuAvailabilities": [{"Sku": {"Properties": {"Packages": items}}}]}}
        self.assertEqual(store.catalog_item(doc, "3.2.1.0"), (self.full, "cat", self.digest, 128))
        with self.assertRaises(ValueError):
            store.catalog_item(doc, "3.3.0.0")
        items[1]["MaxDownloadSizeInBytes"] += 1
        with self.assertRaises(ValueError):
            store.catalog_item(doc, "3.2.1.0")

    def test_only_matching_update_on_microsoft_cdn(self):
        updates = ET.Element("Updates")
        for xml in ('<UpdateIdentity UpdateID="abc" RevisionNumber="1"/>',
                    f'<File InstallerSpecificIdentifier="{self.full}" FileName="x.msixbundle" '
                    f'Size="128" Digest="key"><AdditionalDigest>{self.digest}</AdditionalDigest></File>'):
            section = ET.SubElement(updates, "Section")
            ET.SubElement(section, "ID").text = "123"
            ET.SubElement(section, "Xml").text = xml
        location = ET.fromstring("<Root><FileLocation><FileDigest>key</FileDigest>"
                                 "<Url>http://tlu.dl.delivery.mp.microsoft.com/data</Url></FileLocation></Root>")
        with patch.object(store, "query", return_value=location):
            self.assertTrue(store.resolve(updates, self.full, self.digest, 128).endswith("/data"))
            with self.assertRaises(ValueError):
                store.resolve(updates, self.full, "wrong", 128)
            location.find(".//Url").text = "https://delivery.mp.microsoft.com.example.org/file"
            with self.assertRaises(ValueError):
                store.resolve(updates, self.full, self.digest, 128)

    def test_offline_receipt_and_every_file(self):
        entries = {name: name.encode() for name in ("Start.cmd", "Install.ps1", "README.txt", "DevBuildTools.ps1",
                                                    "OfflineDeployment.ps1", "App/x86/Notepads.exe")}
        receipt = dict(Format=1, Commit="abcdef0", Version="3.2.1.0", Platforms=["x86"],
                       Files=[dict(Path=k, Sha256=sha(v)) for k, v in entries.items()])

        def check():
            with ZipFile(io.BytesIO(), "w") as archive:
                archive.writestr("bundle.json", json.dumps(receipt))
                for key, value in entries.items():
                    archive.writestr(key, value)
                return packages.offline_files(archive, "abcdef0" + "1" * 33, "3.2.1.0", "x86")

        self.assertEqual(check(), [])
        for key, value in (("Platforms", ["x64"]), ("Commit", "1234567"), ("Version", "3.0.0.0")):
            with patch.dict(receipt, {key: value}), self.assertRaises(ValueError):
                check()
        entries["Start.cmd"] = b"corrupted"
        with self.assertRaises(ValueError):
            check()


class History(unittest.TestCase):
    def test_compare_default_branch_to_original_commit(self):
        with patch.object(release.subprocess, "check_output", return_value=".github/workflows/ci.yml\n") as git:
            self.assertEqual(release.workflow_changes("a" * 40), [".github/workflows/ci.yml"])
            args = git.call_args.args[0]
            self.assertEqual(args[-4:], ["HEAD", "a" * 40, "--", ".github/workflows/"])
            self.assertIn("--no-renames", args)
            self.assertIn("--diff-filter=AMT", args)


class Release(unittest.TestCase):
    def setUp(self):
        self.version = "3.2.1.0"
        self.commit = "a" * 40
        self.hashes = {name: sha(name.encode()) for name in ("app.msixbundle", "x64.zip", "arm64.zip", "x86.zip")}
        self.body = "\n".join(f"{v}  {k}" for k, v in self.hashes.items())
        assets = [dict(name=k, id=i, state="uploaded", size=1, label=None, digest="sha256:" + v)
                  for i, (k, v) in enumerate(self.hashes.items())]
        self.record = dict(tag_name="v" + self.version, name="Notepads v" + self.version, id=42, draft=True,
                           target_commitish=self.commit, body=self.body, assets=assets, prerelease=False,
                           published_at=None, html_url="https://example.org")
        self.env = {"REVIEW_ID": "42", "REVIEW_HASH": release.fingerprint(self.record)}
        self.enterContext(patch.dict(os.environ, self.env))
        self.write = self.enterContext(patch.object(release, "mutate"))
        self.upload = self.enterContext(patch.object(release.subprocess, "run"))
        self.get = self.enterContext(patch.object(release.guard, "github", return_value=self.record))
        self.changes = self.enterContext(patch.object(release, "workflow_changes", return_value=[]))
        self.enterContext(patch.object(release, "summary"))

    def stage(self, record):
        return release.stage(record, self.version, self.commit, self.body, dict.fromkeys(self.hashes, Path("file")),
                             self.hashes)

    def test_create_only_as_draft_and_resume_without_editing(self):
        self.write.return_value = dict(self.record, assets=[])
        self.stage(None)
        self.assertTrue(self.write.call_args.kwargs["draft"])
        self.assertEqual(self.write.call_args.kwargs["target_commitish"], self.commit)
        self.assertEqual(self.upload.call_count, 4)
        self.write.reset_mock()
        self.upload.reset_mock()
        self.stage(dict(self.record, assets=self.record["assets"][:-1]))
        self.assertEqual(self.upload.call_count, 1)
        self.stage(self.record)
        self.assertEqual(self.upload.call_count, 1)
        self.write.assert_not_called()

    def test_recover_only_empty_starter_after_rechecking_draft(self):
        missing = dict(self.record, assets=self.record["assets"][1:])
        starter = dict(self.record["assets"][0], id=55, state="starter", size=0, digest=None)
        partial = dict(self.record, assets=[starter, *missing["assets"]])
        self.get.side_effect = [partial, missing, self.record]
        self.stage(partial)
        delete, upload = self.upload.call_args_list
        self.assertEqual(delete.args[0], ["gh", "api", "--method", "DELETE",
                                         f"repos/{release.REPO}/releases/assets/55"])
        self.assertIn("POST", upload.args[0])
        self.assertIn("assets?name=app.msixbundle", upload.args[0][2])
        self.write.assert_not_called()

    def test_recovery_never_removes_changed_or_unverified_files(self):
        starter = dict(self.record["assets"][0], id=55, state="starter", size=0, digest=None)
        for change in ({"size": 1}, {"digest": "sha256:abc"}, {"state": "uploaded"},
                       {"name": "other.zip"}, {"id": -1}):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.stage(dict(self.record, assets=[dict(starter, **change)]))
        partial = dict(self.record, assets=[starter, *self.record["assets"][1:]])
        with self.assertRaisesRegex(ValueError, "changed before"):
            self.stage(partial)  # GET now shows a completed upload
        with self.assertRaisesRegex(ValueError, "Asset mismatch"):
            release.check_release(partial, self.version, self.commit, self.hashes, draft=True)
        self.upload.assert_not_called()
        self.write.assert_not_called()

    def test_placeholder_cleanup_requires_successful_readback(self):
        partial = dict(self.record, assets=[dict(self.record["assets"][0], id=55, state="starter",
                                                size=0, digest=None)])
        self.get.return_value = partial
        with self.assertRaisesRegex(ValueError, "changed during"):
            self.stage(partial)
        self.assertEqual(self.upload.call_count, 1)
        self.assertIn("DELETE", self.upload.call_args.args[0])

    def test_tag_reset_cannot_create_a_second_draft(self):
        stale = dict(self.record, tag_name="untagged-a123")
        for record in (stale, dict(stale, target_commitish="master"), dict(stale, name="Edited title")):
            for records in ([record], [record, self.record]):
                with self.assertRaisesRegex(ValueError, "restore tag v3.2.1.0"):
                    release.select_release(records, self.version, self.commit)
        unrelated = dict(stale, name="Unrelated", target_commitish="b" * 40)
        self.assertIsNone(release.select_release([unrelated], self.version, self.commit))
        self.write.assert_not_called()

    def test_historical_draft_is_bound_to_approval_and_reverified_inputs(self):
        self.changes.return_value = [".github/workflows/ci.yml"]
        prior = dict(self.record, tag_name="v3.1.0.0", draft=False, published_at="today")
        self.enterContext(patch.object(release, "source", return_value=(self.commit, self.version)))
        self.enterContext(patch.object(release, "prepare", return_value=({}, self.hashes, "10.0.22000.0")))
        self.enterContext(patch.object(release, "releases", return_value=[prior]))
        self.enterContext(patch.object(release, "writable"))
        body = self.enterContext(patch.object(release, "notes", return_value=self.body))
        output = Path(self.enterContext(tempfile.TemporaryDirectory())) / "output"
        self.enterContext(patch.dict(os.environ, GITHUB_OUTPUT=str(output)))
        release.review("draft", "123", None)
        digest = output.read_text().strip().removeprefix("draft_hash=")
        self.assertRegex(digest, "^[a-f0-9]{64}$")
        self.enterContext(patch.dict(os.environ, DRAFT_HASH=digest))
        with self.assertRaises(ValueError):
            release.review("draft", "123", None, approved_draft=True)
        body.return_value = self.body + "edited"
        with self.assertRaises(ValueError):
            release.review("draft", "123", None, approved_draft=True, workflow_token="test")
        self.write.assert_not_called()
        body.return_value = self.body
        self.write.return_value = self.record
        release.review("draft", "123", None, approved_draft=True, workflow_token="test")
        self.assertEqual(self.write.call_args.kwargs["workflow_token"], "test")
        self.assertTrue(self.write.call_args.kwargs["draft"])

    def test_historical_draft_job_requires_approval_before_processing(self):
        with patch.object(sys, "argv", ["script", "historical-draft"]), \
             patch.dict(os.environ, RELEASE_MODE="draft", GITHUB_SHA=self.commit, RELEASE_WORKFLOW_TOKEN="test"), \
             patch.object(release.guard, "owner_dispatch"), patch.object(release, "verify_source"), \
             patch.object(release.guard, "require_approval", side_effect=SystemExit), \
             patch.object(release, "review") as review, self.assertRaises(SystemExit):
            release.main()
        review.assert_not_called()

    def test_historical_publication_stops_without_authorized_token(self):
        self.changes.return_value = [".github/workflows/ci.yml"]
        with patch.object(release.guard, "require_approval"), patch.object(release, "writable"), \
             self.assertRaisesRegex(ValueError, "RELEASE_WORKFLOW_TOKEN"):
            release.publish()
        self.write.assert_not_called()

    def test_historical_publication_preserves_target_after_approval(self):
        self.changes.return_value = [".github/workflows/ci.yml"]
        public = dict(self.record, draft=False, published_at="today")
        self.write.return_value = public
        self.get.side_effect = [self.record, self.record, public, {"sha": self.commit}, public]
        with patch.object(release.guard, "require_approval") as approval, patch.object(release, "writable"):
            release.publish("test")
        approval.assert_called_once()
        self.write.assert_called_once_with("PATCH", "/42", tag_name="v3.2.1.0", target_commitish=self.commit,
                                           draft=False, prerelease=False, make_latest="true", workflow_token="test")

    def test_conflicting_draft_never_overwritten(self):
        for modified in (dict(draft=False), dict(target_commitish="b" * 40), dict(body="no checksums"),
                         dict(assets=[dict(self.record["assets"][0], digest="wrong")]),
                         dict(assets=self.record["assets"] * 2)):
            with self.assertRaises(ValueError):
                self.stage(dict(self.record, **modified))
        self.write.assert_not_called()
        self.upload.assert_not_called()

    def test_publish_requires_approval_and_exact_snapshot(self):
        with patch.object(release.guard, "require_approval", side_effect=SystemExit), self.assertRaises(SystemExit):
            release.publish()
        with patch.object(release.guard, "require_approval"), patch.object(release, "writable"):
            for key in ("body", "target_commitish", "name", "assets"):
                changed = copy.deepcopy(self.record)
                if key == "assets":
                    changed[key][0]["id"] += 123
                else:
                    changed[key] += "x"
                self.get.return_value = changed
                with self.assertRaises(ValueError):
                    release.publish()
        self.write.assert_not_called()

    def test_publish_only_reviewed_id_and_read_back(self):
        public = dict(self.record, draft=False, published_at="today")
        self.write.return_value = public
        self.get.side_effect = [self.record, self.record, public, {"sha": self.commit}, public]
        with patch.object(release.guard, "require_approval") as approval, patch.object(release, "writable"):
            release.publish()
        approval.assert_called_once()
        self.write.assert_called_once_with("PATCH", "/42", tag_name="v3.2.1.0", target_commitish=self.commit,
                                           draft=False, prerelease=False, make_latest="true", workflow_token=None)

    def test_collision_and_older_version_stop(self):
        with patch.object(release.guard, "verify_head"):
            self.get.side_effect = [{"tag_name": "v3.2.1.0"}, {"tag_name": "v3.1.0.0"},
                                    [{"ref": "refs/tags/v3.2.1.0"}]]
            for _ in range(2):
                with self.assertRaises(ValueError):
                    release.writable(self.version)

    def test_read_only_plan_for_already_published_version(self):
        public = dict(self.record, draft=False, published_at="today")
        prior = dict(public, tag_name="v3.1.0.0")
        self.get.return_value = {"sha": self.commit}
        with patch.object(release, "source", return_value=(self.commit, self.version)), \
             patch.object(release, "prepare", return_value=({}, self.hashes, "10.0.22000.0")), \
             patch.object(release, "releases", return_value=[public, prior]), \
             patch.object(release.subprocess, "check_output", return_value="abcdef0 A product change"):
            release.review("plan", "123", None)
            preview = release.summary.call_args.args[0]
            for expected in ("v3.1.0.0...v3.2.1.0", "A product change", "Offline updates are manual", self.body):
                self.assertIn(expected, preview)
        self.write.assert_not_called()
        self.upload.assert_not_called()
