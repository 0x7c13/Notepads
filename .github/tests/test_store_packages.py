"""Offline contracts for the pinned Store package comparison. No credentials or network."""
import ast
import copy
import json
import re
import textwrap
import unittest
from collections import Counter
from pathlib import Path


def comparator():
    workflow = Path(__file__).resolve().parents[1] / "workflows/store-screenshots.yml"
    script = textwrap.dedent(workflow.read_text(encoding="utf-8").split("        run: |\n", 1)[1])
    tree = ast.parse(script)
    function, = [n for n in tree.body if isinstance(n, ast.FunctionDef) and n.name == "compare_packages"]
    return compile(ast.Module(body=[function], type_ignores=[]), str(workflow), "exec")


COMPARE = comparator()


class StorePackageComparison(unittest.TestCase):
    def setUp(self):
        self.live = {
            "version": "1.5.6.0", "fileStatus": "Uploaded", "id": "sample-id",
            "fileName": "sample.msixupload", "architecture": "Neutral",
            "targetDeviceFamilies": ["Windows.Universal min version 10.0.17763.0"],
            "languages": ["en-us", "zh-cn"], "capabilities": ["internetClient"],
            "minimumSystemRam": "None", "minimumDirectXVersion": "None",
            "targetPlatform": "sample-platform",
        }
        self.draft = copy.deepcopy(self.live)
        del self.draft["targetPlatform"]

    def compare(self, left, right, published=True):
        reports, errors = [], []
        bindings = dict(Counter=Counter, json=json, re=re, report=reports.append,
                        check=lambda ok, key: None if ok else errors.append(key))
        exec(COMPARE, bindings)
        before = copy.deepcopy((left, right))
        bindings["compare_packages"]("test", {"applicationPackages": [left]},
                                     {"applicationPackages": [right]}, published_to_draft=published)
        self.assertEqual(before, (left, right))
        self.assertNotIn("sample-id", str(reports + errors))
        return errors, reports

    def test_published_only_omission(self):
        errors, reports = self.compare(self.live, self.draft)
        self.assertEqual(errors, [])
        self.assertIn("omits targetPlatform", str(reports))
        self.assertEqual(self.compare(self.draft, self.draft, published=False)[0], [])
        self.assertEqual(self.compare(self.live, self.live)[0], [])

    def test_reverse_repeat_and_explicit_values(self):
        self.assertTrue(self.compare(self.draft, self.live)[0])
        self.assertTrue(self.compare(self.live, self.draft, published=False)[0])
        for value in ("different", None, ""):
            with self.subTest(value=value):
                self.assertTrue(self.compare(self.live, dict(self.draft, targetPlatform=value))[0])

    def test_other_drift_cannot_use_exception(self):
        for key in self.draft:
            with self.subTest(key=key):
                self.assertTrue(self.compare(self.live, dict(self.draft, **{key: "different"}))[0])
                self.assertTrue(self.compare(self.live, {k: v for k, v in self.draft.items() if k != key})[0])
        self.assertTrue(self.compare(self.live, dict(self.draft, languages=["zh-cn", "en-us"]))[0])

    def test_wrong_baseline_or_unverified_identity(self):
        for change in ({"version": "2.0.0.0"}, {"fileStatus": "PendingUpload"}, {"id": ""},
                       {"targetDeviceFamilies": []}, {"fileName": ""}, {"architecture": ""}, {"extra": 1}):
            with self.subTest(change=change):
                self.assertTrue(self.compare(dict(self.live, **change), dict(self.draft, **change))[0])

    def test_replaced_field_is_not_the_known_shape(self):
        for package in (self.live, self.draft):
            package["unknown"] = package.pop("languages")
        self.assertTrue(self.compare(self.live, self.draft)[0])


if __name__ == "__main__":
    unittest.main()
