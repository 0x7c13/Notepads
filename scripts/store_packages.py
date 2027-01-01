"""Compare the packages in a Notepads Store update without changing either record."""
from collections import Counter
import json
import re


def _bag(items):
    return Counter(json.dumps(v, sort_keys=True) for v in items)


def _has_text(value):
    return isinstance(value, str) and bool(value.strip())


def version_parts(value, *, candidate=False):
    if not isinstance(value, str) or not re.fullmatch(r"[1-9][0-9]{0,4}(?:\.(?:0|[1-9][0-9]{0,4})){3}", value):
        raise ValueError("Expected a canonical four-part package version")
    parts = tuple(map(int, value.split(".")))
    if max(parts) > 65535 or (candidate and parts[-1]):
        raise ValueError("Store uploads require 16-bit components and revision zero")
    return parts


def filename(version):
    version_parts(version, candidate=True)
    return f"Notepads.App_{version}_x86_x64_arm64_Production.msixupload"


def pending_version(item):
    match = re.fullmatch(r"Notepads\.App_([0-9.]+)_x86_x64_arm64_Production\.msixupload", item.get("fileName", ""))
    if not match or item.get("version") not in (None, "", match[1]):
        raise ValueError("Unexpected pending package or conflicting version")
    version_parts(match[1], candidate=True)
    return match[1]


def compare_packages(label, a, b, *, check, report, published_to_draft=False):
    left, right = (p.get("applicationPackages") or [] for p in (a, b))
    report(f"{label}: package count {len(left)} vs {len(right)}.")
    if not left or len(left) != len(right):
        check(False, label + " package count")
        return
    def index(items):
        return {p.get("fileName"): p for p in items}
    source, inherited = index(left), index(right)
    if len(source) != len(left) or source.keys() != inherited.keys():
        check(False, label + " fileName value differs")
        return
    for name, x in source.items():
        y = inherited[name]
        for package in (x, y):
            try:
                version_parts(package.get("version"))
            except ValueError:
                check(False, label + " version value differs")
                return
        check(x.get("fileStatus") == y.get("fileStatus") == "Uploaded" and _has_text(name),
              label + " expected retained upload")
        compare_fields(label, x, y, check, report, published_to_draft)
        report(f"Retained published version {x['version']}.")


def compare_fields(label, x, y, check, report, published_to_draft):
    # The API can omit targetPlatform only on an otherwise identical inherited record.
    inherited_fields = {"id", "fileName", "version", "fileStatus", "architecture", "languages",
                        "capabilities", "minimumDirectXVersion", "minimumSystemRam", "targetDeviceFamilies"}
    families = y.get("targetDeviceFamilies")
    if (published_to_draft and _has_text(x.get("targetPlatform"))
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
