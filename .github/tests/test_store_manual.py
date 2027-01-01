"""Draft publication-mode tests without network or credentials."""
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import store_audit as store
import store_manual


class ManualMode(unittest.TestCase):
    def setUp(self):
        self.draft = dict(id="60", status="PendingCommit", targetPublishMode="Immediate",
                          applicationPackages=[{"version": "1.5.6.0"}], listings={"zh-cn": {}})
        self.before = store.Audit(self.draft, b"images", "etag", False, 116)
        self.after = store.Audit(dict(self.draft, targetPublishMode="Manual"), b"images", "etag", False, 116)
        self.enterContext(patch.object(store, "report"))
        self.enterContext(patch.object(store, "check_ids", return_value="60"))
        self.get = self.enterContext(patch.object(store, "request", return_value=self.draft))
        self.audit = self.enterContext(patch.object(store, "audit", side_effect=[self.before, self.after]))
        self.send = self.enterContext(patch.object(store.http, "open"))
        self.send.return_value.__enter__.return_value.status = 200

    def test_only_mode_changes(self):
        store_manual.set_manual("mock")
        self.send.assert_called_once()
        req = self.send.call_args.args[0]
        self.assertEqual(req.method, "PUT")
        self.assertEqual(req.full_url, store.app_url + "/submissions/60")
        self.assertEqual(json.loads(req.data), self.after.draft)
        self.assertEqual(self.audit.call_count, 2)

    def test_manual_is_a_noop(self):
        self.audit.side_effect = [self.after]
        store_manual.set_manual("mock")
        self.send.assert_not_called()

    def test_drift_and_scheduled_publication_stop_before_write(self):
        self.get.return_value = dict(self.draft, listings={})
        with self.assertRaises(SystemExit):
            store_manual.set_manual("mock")
        self.draft["targetPublishMode"] = "SpecificDate"
        self.audit.side_effect = [self.before]
        with self.assertRaises(SystemExit):
            store_manual.set_manual("mock")
        self.send.assert_not_called()

    def test_staging_drift_after_write_is_reported_without_retry(self):
        self.after.archive = b"changed"
        with self.assertRaisesRegex(SystemExit, "readback"):
            store_manual.set_manual("mock")
        self.send.assert_called_once()

    def test_unknown_write_result_is_not_retried(self):
        self.send.side_effect = TimeoutError()
        with self.assertRaisesRegex(SystemExit, "Unconfirmed"):
            store_manual.set_manual("mock")
        self.send.assert_called_once()
