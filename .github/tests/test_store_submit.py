"""Exercise Store certification without credentials, GitHub, or network access."""
import copy
import io
import json
import os
from pathlib import Path
import sys
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import store_audit as store
import store_submit as submit
import store_guard as guard


class Certification(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, {
            "GITHUB_REPOSITORY": guard.REPO, "GITHUB_REF": guard.REF,
            "GITHUB_ACTOR": "0x7c13", "GITHUB_EVENT_NAME": "workflow_dispatch",
            "GITHUB_RUN_ATTEMPT": "1", "GITHUB_RUN_ID": "456", "GITHUB_SHA": "abc",
            "GITHUB_WORKFLOW_REF": f"{guard.REPO}/.github/workflows/store-submit.yml@{guard.REF}",
            "STORE_MODE": "submit", "STORE_CONFIRM": "SUBMIT-7.2.3.0", "PLAN_RUN": "789",
        }, clear=True))
        self.enterContext(patch.object(submit, "report"))
        self.enterContext(patch.object(submit.time, "sleep"))
        self.review = {"state": "approved", "user": {"login": "0x7c13"},
                       "environments": [{"name": "store-production", "id": guard.ENVIRONMENT_ID}]}
        self.tip = {"commit": {"sha": "abc"}}
        self.github = self.enterContext(patch.object(guard, "github", side_effect={
            "actions/runs/456/approvals": [self.review], "branches/master": self.tip}.__getitem__))
        self.auth = self.enterContext(patch.object(store, "authenticate", return_value="mock"))
        self.enterContext(patch.object(store, "identities", return_value=("100", "123")))
        self.url = store.app_url + "/submissions/123"
        self.draft = {
            "id": "123", "status": "PendingCommit", "targetPublishMode": "Manual",
            "fileUploadUrl": "https://test.blob.core.windows.net/a/b?sig=test",
            "applicationPackages": [{"version": "1.5.6.0", "fileStatus": "Uploaded"},
                                    {"fileName": store.filename("7.2.3.0"), "fileStatus": "PendingUpload"}],
            "packageDeliveryOptions": {"isMandatoryUpdate": False, "packageRollout": {"isPackageRollout": False}},
        }
        archive = io.BytesIO()
        with ZipFile(archive, "w") as z:
            z.writestr(store.filename("7.2.3.0"), b"candidate")
        self.audit = store.Audit({"id": "100"}, self.draft, archive.getvalue(), '"original"', "7.2.3.0", {})
        os.environ["STORE_REVIEW"] = self.audit.key
        self.compare = self.enterContext(patch.object(submit, "verify_payload"))
        self.audit_call = self.enterContext(patch.object(store, "audit", return_value=self.audit))
        self.fresh = copy.deepcopy(self.draft)
        self.get = self.enterContext(patch.object(store, "request", side_effect=[self.fresh,
            {"status": "CommitStarted"}, {"status": "PreProcessing"}]))
        self.head = self.response(200, {})
        self.head.headers = {"ETag": '"original"'}
        self.post = self.response(202, {"status": "CommitStarted"})
        self.open = self.enterContext(patch.object(store.http, "open", side_effect=[self.head, self.post]))

    @staticmethod
    def response(code, content):
        result = io.BytesIO(json.dumps(content).encode())
        result.status = code
        return result

    def test_intent_requires_matching_confirmation(self):
        guard.intent()
        with patch.dict(os.environ, STORE_CONFIRM="UPLOAD-7.2.3.0"), self.assertRaises(SystemExit):
            guard.intent()
        with patch.dict(os.environ, STORE_MODE="status", STORE_CONFIRM="", STORE_REVIEW="", PLAN_RUN=""):
            guard.intent()
        self.auth.assert_not_called()
        self.open.assert_not_called()

    def test_audit_failure_never_posts(self):
        self.audit_call.side_effect = SystemExit("Listing mismatch")
        with self.assertRaisesRegex(SystemExit, "Listing mismatch"):
            submit.main()
        self.open.assert_not_called()

    def test_one_bodyless_commit_then_read_only(self):
        submit.main()
        head, post = [call.args[0] for call in self.open.call_args_list]
        self.assertEqual((head.method, head.full_url), ("HEAD", self.draft["fileUploadUrl"]))
        self.assertIsNone(head.get_header("Authorization"))
        self.assertEqual((post.method, post.full_url, post.data), ("POST", self.url + "/commit", None))
        self.assertEqual(post.get_header("Authorization"), "Bearer mock")
        self.assertEqual([c.args[1] for c in self.get.call_args_list],
                         [self.url, self.url + "/status", self.url + "/status"])

    def test_status_never_writes(self):
        self.get.side_effect = [{"status": "PendingCommit"}]
        with patch.dict(os.environ, STORE_MODE="status", STORE_CONFIRM="", STORE_REVIEW="", PLAN_RUN=""):
            submit.main()
        self.assertEqual(self.get.call_args.args[1], self.url + "/status")
        self.open.assert_not_called()
        self.audit_call.assert_not_called()

    def test_reject_unapproved_or_stale_dispatch_before_oidc(self):
        for key in ("GITHUB_REPOSITORY", "GITHUB_REF", "GITHUB_WORKFLOW_REF", "GITHUB_ACTOR",
                    "GITHUB_EVENT_NAME", "GITHUB_RUN_ATTEMPT", "STORE_MODE", "STORE_CONFIRM", "GITHUB_SHA"):
            with self.subTest(key=key), patch.dict(os.environ, {key: "other"}), self.assertRaises((SystemExit, ValueError)):
                submit.main()
        for changes in ({"state": "rejected"}, {"user": {"login": "other"}}, {"environments": []}):
            with patch.dict(self.review, changes), self.assertRaises(SystemExit):
                submit.main()
        self.auth.assert_not_called()
        self.open.assert_not_called()

    def test_reject_drift_before_commit(self):
        delivery = self.draft["packageDeliveryOptions"]
        for record, changes in ((self.draft, {"status": "CommitStarted"}),
                                (self.draft, {"targetPublishMode": "Immediate"}),
                                (self.draft, {"statusDetails": {"errors": [{}]}}),
                                (delivery, {"isMandatoryUpdate": True}),
                                (delivery, {"packageRollout": {"isPackageRollout": True}}),
                                (self.draft["applicationPackages"][1], {"fileStatus": "Uploaded"}),
                                (self.draft["applicationPackages"][0], {"version": "1.5.5.0"})):
            with self.subTest(change=changes), patch.dict(record, changes), self.assertRaises(SystemExit):
                submit.main()
        with patch.object(self.audit, "archive", b"changed"), self.assertRaises(SystemExit):
            submit.main()
        self.compare.assert_not_called()
        self.open.assert_not_called()

    def test_failed_ci_comparison_blocks_commit(self):
        self.compare.side_effect = ValueError("MSIX mismatch")
        with self.assertRaisesRegex(ValueError, "MSIX mismatch"):
            submit.main()
        self.compare.assert_called_once_with(self.audit, "789", "7.2.3.0")
        self.open.assert_not_called()

    def test_all_write_modes_require_the_matching_operation_and_workflow(self):
        for mode in ("create", "manual", "upload", "replace"):
            package = mode in ("upload", "replace")
            with patch.dict(os.environ, STORE_MODE=mode, PLAN_RUN="789" if package else "",
                            STORE_CONFIRM=mode.upper() + ("-8.0.1.0" if package else ""),
                            GITHUB_WORKFLOW_REF=f"{guard.REPO}/.github/workflows/store-release.yml@{guard.REF}"):
                self.assertEqual(guard.authorize(mode), mode)
                with self.assertRaises(SystemExit):
                    guard.authorize("submit")
                with patch.dict(os.environ, STORE_REVIEW=""), self.assertRaises(SystemExit):
                    guard.authorize(mode)

    def test_status_falls_back_to_published_without_a_pending_record(self):
        self.get.side_effect = [{"status": "Published"}]
        with patch.dict(os.environ, STORE_MODE="status", STORE_CONFIRM="", STORE_REVIEW="", PLAN_RUN=""), \
                patch.object(store, "identities", return_value=("100", None)):
            submit.main()
        self.assertEqual(self.get.call_args.args[1], store.app_url + "/submissions/100/status")
        self.open.assert_not_called()

    def test_stop_on_last_minute_changes(self):
        self.fresh["targetPublishMode"] = "Immediate"
        with self.assertRaises(SystemExit):
            submit.main()
        self.open.assert_not_called()

    def test_stop_on_changed_blob(self):
        self.head.headers = {"ETag": '"different"'}
        with self.assertRaises(SystemExit):
            submit.main()
        self.open.assert_called_once()
        self.assertEqual(self.open.call_args.args[0].method, "HEAD")

    def test_never_retry_uncertain_or_rejected_commit(self):
        for error in (TimeoutError(), HTTPError(self.url, 409, "Conflict", {}, None)):
            self.open.reset_mock()
            self.open.side_effect = [error]
            with self.assertRaises(SystemExit):
                submit.commit(self.url, "mock")
            self.open.assert_called_once()

    def test_poll_timeout_never_repeats_post(self):
        self.get.side_effect = [self.fresh] + [{"status": "CommitStarted"}] * 12
        with self.assertRaisesRegex(SystemExit, "not yet confirmed"):
            submit.main()
        self.assertEqual(self.open.call_count, 2)

    def test_fail_closed_on_status_or_errors(self):
        for state in ("PreProcessing", "Certification", "PendingPublication"):
            self.assertEqual(submit.status_of({"status": state}), state)
        for state in ("CommitFailed", "CertificationFailed", "Published", "Publishing", "Canceled", "Unknown"):
            with self.assertRaises(SystemExit):
                submit.status_of({"status": state})
        with self.assertRaises(SystemExit):
            submit.status_of({"status": "PreProcessing", "statusDetails": {"errors": [{}]}})
