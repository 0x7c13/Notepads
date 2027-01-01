"""Compare public listing fields against the published version or a reviewed CSV digest."""
import csv
import hashlib
import json
from pathlib import Path
import re
import sys

POLICY = Path(__file__).resolve().parents[1] / ".github/store-listings.json"
FIELDS = {"Description": "description", "ShortDescription": "shortDescription",
          "ReleaseNotes": "releaseNotes", "DevStudio": "devStudio",
          "CopyrightTrademarkInformation": "copyrightAndTrademarkInfo",
          "AdditionalLicenseTerms": "licenseTerms"}


def fingerprint(value):
    return hashlib.sha256(json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"),
                                     allow_nan=False).encode()).hexdigest()


def normalize(text):
    if not isinstance(text, str):
        raise ValueError("Invalid listing field")
    return text.replace("\r\n", "\n")


def contents(base, shots):
    return {**{k: normalize(base.get(k) or "") for k in FIELDS.values()},
            **{k: [normalize(v) for v in base.get(k) or []] for k in ("features", "keywords")},
            "shots": [[name, normalize(caption or "")] for name, caption in shots]}


def reviewed(csv_path):
    # Run locally on the approved export. Never commit dashboard identifiers or the CSV.
    with csv_path.open(encoding="utf-8-sig", newline="") as stream:
        rows = list(csv.reader(stream, strict=True))
    locales = [s.lower() for s in rows[0][4:]]
    if rows[0][0] != "Field" or not locales or len(locales) != len(set(locales)):
        raise ValueError("Expected a Store listing CSV with unique language columns")
    result, files = {}, {}
    for i, locale in enumerate(locales, 4):
        data = {r[0]: r[i] for r in rows[1:] if r and r[0]}
        base = {key: data[field] for field, key in FIELDS.items()}
        for key, prefix in (("features", "Feature"), ("keywords", "SearchTerm")):
            base[key] = [data[f"{prefix}{n}"] for n in range(1, 101) if data.get(f"{prefix}{n}")]
        shots = []
        for n in range(1, 101):
            path = data.get(f"DesktopScreenshot{n}")
            if not path:
                continue
            name = re.split(r"[/\\]", path)[-1]
            if not re.fullmatch(r"[A-Za-z0-9_-]+\.png", name):
                raise ValueError("Use local PNG filenames for the approved screenshot set")
            files[name] = hashlib.sha256((csv_path.parent / name).read_bytes()).hexdigest()
            shots.append((name, data[f"DesktopScreenshotCaption{n}"]))
        if not shots:
            raise ValueError("Missing screenshot references")
        result[locale] = contents(base, shots)
    return {"listing_sha256": fingerprint(result), "images": files}


def check_listings(live, draft, report):
    policy = json.loads(POLICY.read_text(encoding="utf-8"))

    def extract(item, *, require_shots=True):
        rows, pending = {}, set()
        for locale, entry in item["listings"].items():
            base = entry["baseListing"]
            shots = []
            for image in base.get("images") or []:
                if image.get("imageType") != "Screenshot" or image.get("fileStatus") == "PendingDelete":
                    continue
                name = image["fileName"]
                if image.get("fileStatus") == "PendingUpload":
                    pending.add(name)
                elif image.get("fileStatus") != "Uploaded":
                    raise SystemExit("Unexpected screenshot status.")
                shots.append((name, image.get("description")))
            if locale.lower() in rows or (require_shots and not shots):
                raise SystemExit("Duplicate locale or missing desktop screenshot.")
            rows[locale.lower()] = (base.get("title"), contents(base, shots))
        return rows, pending

    previous, _ = extract(live, require_shots=False)
    current, pending = extract(draft)
    if not current or {k: v[0] for k, v in previous.items()} != {k: v[0] for k, v in current.items()}:
        raise SystemExit("Unexpected listing titles or locale set.")
    if not pending and current == previous:
        report(f"All {len(current)} listings and screenshot references inherited from the published submission.")
        return {}
    if fingerprint({k: v[1] for k, v in current.items()}) != policy["listing_sha256"]:
        raise SystemExit("Listings, screenshots or captions differ from the reviewed CSV.")
    if not pending <= policy["images"].keys():
        raise SystemExit("Unexpected pending screenshots.")
    count = sum(len(v[1]["shots"]) for v in current.values())
    report(f"Reviewed CSV matched for {len(current)} locales and {count} captioned screenshot references.")
    return {name: policy["images"][name] for name in pending}


if __name__ == "__main__":
    print(json.dumps(reviewed(Path(sys.argv[1])), indent=2, sort_keys=True))
