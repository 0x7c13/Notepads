"""Compare the packages on the pinned Notepads Store draft without changing either record."""
from collections import Counter
import json
import re


def _bag(items):
    return Counter(json.dumps(v, sort_keys=True) for v in items)


def _has_text(value):
    return isinstance(value, str) and bool(value.strip())


def compare_packages(label, a, b, *, check, report, published_to_draft=False):
    left, right = (p.get("applicationPackages") or [] for p in (a, b))
    report(f"{label}: package count {len(left)} vs {len(right)}.")
    if len(left) != 1 or len(right) != 1:
        check(False, label + " package count")
        return
    x, y = left[0], right[0]
    baseline = all(p.get("version") == "1.5.6.0" and p.get("fileStatus") == "Uploaded" for p in (x, y))
    check(baseline, label + " expected 1.5.6.0 Uploaded")
    if baseline:
        report(f"{label}: both 1.5.6.0 Uploaded.")
    # Only the pinned 59 -> 60 inherited package has this observed shape.
    # Never add a platform to the Store record or ignore a changed value.
    inherited_fields = {"id", "fileName", "version", "fileStatus", "architecture", "languages",
                        "capabilities", "minimumDirectXVersion", "minimumSystemRam", "targetDeviceFamilies"}
    families = y.get("targetDeviceFamilies")
    if (published_to_draft and baseline and _has_text(x.get("targetPlatform"))
            and y.keys() == inherited_fields
            and all(_has_text(y[k]) for k in ("id", "fileName", "architecture"))
            and isinstance(families, list) and families and all(map(_has_text, families))
            and {k: v for k, v in x.items() if k != "targetPlatform"} == y):
        report(f"{label}: draft omits targetPlatform. All 10 inherited package fields match exactly.")
        return

    # Compare every returned property, including fields outside the documented subset.
    # Print names and classifications only. IDs and values never go in public logs.
    same = 0
    for key in sorted(x.keys() | y.keys()):
        name = key if re.fullmatch(r"[a-zA-Z][a-zA-Z0-9_]{0,63}", key) else "other"
        if key not in x or key not in y:
            check(False, f"{label} {name} missing on one side")
        elif x[key] == y[key]:
            same += 1
        elif isinstance(x[key], list) and isinstance(y[key], list) and _bag(x[key]) == _bag(y[key]):
            report(f"{label}: {name} differs only in order ({len(x[key])} entries).")
            if key not in ("languages", "capabilities", "targetDeviceFamilies"):
                check(False, f"{label} {name} order")
        else:
            check(False, f"{label} {name} value differs")
    report(f"{label}: {same}/{len(x.keys() | y.keys())} package fields exactly equal.")
