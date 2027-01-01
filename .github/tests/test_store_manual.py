"""Setup contracts. Neither setup mode may send a commit request."""
import io
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import store_audit as store
import store_manual as setup


class Configure(unittest.TestCase):
    def setUp(self):
        self.draft = dict(id="849", status="PendingCommit", targetPublishMode="Immediate", listings={"fr-fr": {}})
        self.live = {"id": "812"}
        self.before = store.Audit(self.live, self.draft)
        self.after = store.Audit(self.live, dict(self.draft, targetPublishMode="Manual"))
        self.enterContext(patch.object(setup.guard, "verify_head"))
        self.enterContext(patch.object(store, "report"))
        self.enterContext(patch.object(store, "recheck", return_value=self.draft))
        self.audit = self.enterContext(patch.object(store, "audit", side_effect=[self.before, self.after]))
        self.send = self.enterContext(patch.object(store.http, "open"))
        response = io.BytesIO(b'{"id":"849"}')
        response.status = 200
        self.send.return_value = response

    def test_only_mode_changes(self):
        setup.configure("mock", "manual", self.before.key)
        self.send.assert_called_once()
        req = self.send.call_args.args[0]
        self.assertEqual((req.method, req.full_url), ("PUT", store.app_url + "/submissions/849"))
        self.assertEqual(json.loads(req.data), self.after.draft)

    def test_create_without_body_only_when_nothing_pending(self):
        self.before.draft = None
        setup.configure("mock", "create", self.before.key)
        self.send.assert_called_once()
        req = self.send.call_args.args[0]
        self.assertEqual((req.method, req.full_url, req.data), ("POST", store.app_url + "/submissions", None))

    def test_no_second_submission(self):
        with self.assertRaises(SystemExit):
            setup.configure("mock", "create", self.before.key)
        self.send.assert_not_called()

    def test_manual_is_a_noop(self):
        self.draft["targetPublishMode"] = "Manual"
        setup.configure("mock", "manual", self.before.key)
        self.send.assert_not_called()

    def test_drift_stops_before_write(self):
        key = self.before.key
        self.draft["listings"] = {}
        with self.assertRaises(SystemExit):
            setup.configure("mock", "manual", key)
        self.send.assert_not_called()

    def test_staging_drift_after_write_is_reported_without_retry(self):
        self.after.archive = b"changed"
        with self.assertRaisesRegex(SystemExit, "readback"):
            setup.configure("mock", "manual", self.before.key)
        self.send.assert_called_once()

    def test_unknown_write_result_is_not_retried(self):
        self.send.side_effect = TimeoutError()
        with self.assertRaisesRegex(SystemExit, "Unconfirmed"):
            setup.configure("mock", "manual", self.before.key)
        self.send.assert_called_once()
