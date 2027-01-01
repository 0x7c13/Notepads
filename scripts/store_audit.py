"""Read-only audit of Notepads published 59, draft 60 and the existing staging blob."""
import base64
import csv
import gzip
import hashlib
import io
import json
import os
import re
import zipfile
from collections import Counter
from dataclasses import dataclass
from functools import cache
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

from store_packages import compare_packages

tenant = "8c18b705-91f8-464a-a688-c923eb6f370f"
client = "29a1aae1-c11c-4cd7-bd4c-32dc44682c09"
product = "9NHL4NSC67WM"
store = "https://manage.devcenter.microsoft.com"
app_url = f"{store}/v1.0/my/applications/{product}"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


http = build_opener(NoRedirect)


def report(message):
    print(message, flush=True)
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
        print("- " + message, file=summary)


def request(stage, url, *, bearer=None, form=None):
    if form is None:
        req = Request(url, headers={"Authorization": "Bearer " + bearer}, method="GET")
    else:
        if url != f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token" or bearer:
            raise SystemExit("Unexpected token endpoint")
        req = Request(url, data=urlencode(form).encode(), method="POST")
    try:
        with http.open(req, timeout=45) as response:
            result = json.load(response)
            report(f"{stage} HTTP {response.status}")
            return result
    except HTTPError as error:
        report(f"{stage} HTTP {error.code}")
        raise SystemExit(1) from None
    except Exception as error:
        raise SystemExit(f"{stage} failed ({type(error).__name__})") from None


def token(payload, key):
    value = payload.get(key)
    if not isinstance(value, str) or not value or "\n" in value or "\r" in value:
        raise SystemExit("Missing or invalid token in response")
    print("::add-mask::" + value, flush=True)
    return value


def authenticate():
    oidc_url = os.environ["ACTIONS_ID_TOKEN_REQUEST_URL"]
    query = urlencode({"audience": "api://AzureADTokenExchange"})
    assertion = token(request("GitHub OIDC", oidc_url + ("&" if "?" in oidc_url else "?") + query,
                              bearer=os.environ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"]), "value")
    return token(request("Entra exchange", f"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token",
                           form={"client_id": client, "scope": store + "/.default",
                                 "grant_type": "client_credentials", "client_assertion": assertion,
                                 "client_assertion_type": "urn:ietf:params:oauth:client-assertion-type:jwt-bearer"}),
                   "access_token")


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def check_ids(item):
    pending = str((item.get("pendingApplicationSubmission") or {}).get("id", ""))
    live = str((item.get("lastPublishedApplicationSubmission") or {}).get("id", ""))
    require(item.get("id") == product and pending.isdecimal() and live.isdecimal()
            and digest(pending.encode()) == "864d460c2fe7c48bc4fb60e2f2fa7502f0b32292102c4bf56b55bff86818a675"
            and digest(live.encode()) == "366d7f0a002a5b4e9756e905ca0a58727d290e21a5e9a7786fd84eb6c772bc90",
            "Unexpected draft or published submission.")
    return pending


candidate_name = "Notepads.App_2.0.0.0_x86_x64_arm64_Production.msixupload"
images = {
    "editor.png": "31c81ea843cd29a61f7a81a6b580c50ebca7ce5d532615011b1cd34e5fa58b73",
    "diff.png": "61ced40441a61686d58f6030d49979ca601e4ac7714df0dedbd3dae85c1f3e71",
    "markdown.png": "16de6978b04eb62954cfd6a3a398b18777331c14f23cd019e432286c10866d1d",
    "personalization.png": "d551a39e828f8226876cdc463ee25eec44383488e741564df50ba9bd2a51eb29",
}
locales = set("en-us es-es fr-fr zh-cn de-ch de-de fi-fi hu-hu ja-jp ru-ru tr-tr it-it uk-ua cs-cz pt-br hi-in ko-kr or-in pl-pl bg-bg ka-ge hr-hr zh-tw ar-ye pt-pt sr-cyrl sr-latn vi-vn nl-nl".split())


@cache
def approved_changes():
    # The private export contains only changed rows from the reviewed CSV.
    # Exclude dashboard IDs, existing assets and all unchanged fields.
    try:
        delta = gzip.decompress(base64.b64decode(os.environ.pop("LISTING_DELTA").strip(), validate=True))
    except Exception:
        raise SystemExit("Cannot decode private listing input.") from None
    require(digest(delta) == "83f940169a07aa36525c5f2496d66c123b1686d37606538eae7a9e369b470adc",
            "Listing input differs from the approved CSV.")
    rows = list(csv.reader(io.StringIO(delta.decode("utf-8"), newline=""), strict=True))
    require(len(rows) == 29 and all(len(r) == 30 and all(r) for r in rows)
            and set(rows[0][1:]) == locales and rows[0][0] == "Field", "Invalid listing table.")
    fields = {"Description": "description", "ShortDescription": "shortDescription",
              "ReleaseNotes": "releaseNotes", "DevStudio": "devStudio",
              "CopyrightTrademarkInformation": "copyrightAndTrademarkInfo",
              "AdditionalLicenseTerms": "licenseTerms"}
    changes = {}
    for col, lang in enumerate(rows[0][1:], 1):
        values = {r[0]: r[col] for r in rows[1:]}
        text = {key: values[field] for field, key in fields.items()}
        text["features"] = [values[f"Feature{i}"] for i in range(1, 8)]
        text["keywords"] = [values[f"SearchTerm{i}"] for i in range(1, 8)]
        shots = []
        for i, name in enumerate(images, 1):
            require(values[f"DesktopScreenshot{i}"] == "Notepads-V2-60/" + name, "Unexpected image path.")
            shots.append((name, values[f"DesktopScreenshotCaption{i}"]))
        changes[lang] = text, shots
    report("Verified the reviewed CSV delta for all 29 languages and 116 captioned references.")
    return fields, changes


def check_records(live, draft):
    issues = []

    def check(ok, label):
        if not ok:
            issues.append(label)
            report("Review: " + label)

    def flags(label, item, expected):
        delivery = item.get("packageDeliveryOptions") or {}
        mandatory = delivery.get("isMandatoryUpdate")
        rollout = (delivery.get("packageRollout") or {}).get("isPackageRollout")
        def state(value):
            return str(value) if type(value) is bool else "unknown"
        report(f"{label}: mandatory={state(mandatory)}, rollout={state(rollout)}.")
        check(mandatory is expected, label + " mandatory setting")
        check(rollout is False, label + " rollout setting")

    flags("Published 59", live, True)
    flags("Draft 60", draft, False)
    mode = draft.get("targetPublishMode")
    report("Publish mode: " + (mode if mode in ("Immediate", "Manual", "SpecificDate") else "unknown"))
    packages = draft.get("applicationPackages") or []
    added = [p for p in packages if p.get("fileName") == candidate_name]
    baseline = [p for p in packages if p not in added]
    compare_packages("Published vs draft", live, {"applicationPackages": baseline},
                     check=check, report=report, published_to_draft=True)
    check(len(added) <= 1 and all(p.get("fileStatus") in ("PendingUpload", "Uploaded") and
                                 p.get("version") in (None, "", "2.0.0.0") for p in added), "V2 package state")
    report(f"Draft V2 package entries: {len(added)}.")
    fields, changes = approved_changes()

    def normal(v):
        return v.replace("\r\n", "\n") if isinstance(v, str) else v

    def listings(record):
        raw = record.get("listings") or {}
        check(len(raw) == len(locales) and {k.lower() for k in raw} == locales, "listing language set")
        return {k.lower(): v.get("baseListing") or {} for k, v in raw.items()}

    actual, published = listings(draft), listings(live)
    totals = Counter()
    statuses = Counter()
    unchanged = Counter()
    for lang, (expected, shots) in changes.items():
        base = actual.get(lang, {})
        previous = published.get(lang, {})
        mismatches = []

        def match(group, field, got, wanted, old):
            if normal(got) == normal(wanted):
                totals[group] += 1
            else:
                mismatches.append(field)
                if got is not None and normal(got) == normal(old):
                    unchanged[group] += 1

        for field, key in fields.items():
            match("text", field, base.get(key), expected[key], previous.get(key))
        for key in ("features", "keywords"):
            arr = base.get(key) or []
            old = previous.get(key) or []
            if len(arr) != 7:
                mismatches.append(key + " count")
            for i, value in enumerate(expected[key]):
                match("text", key + str(i + 1), arr[i] if i < len(arr) else None,
                      value, old[i] if i < len(old) else None)

        def desktop(record):
            return [im for im in record.get("images") or [] if im.get("imageType") == "Screenshot"
                    and im.get("fileStatus") != "PendingDelete"]

        current, prior = desktop(base), desktop(previous)
        if len(current) != 4:
            mismatches.append("active screenshot count")
        for i, (name, caption) in enumerate(shots):
            im = current[i] if i < len(current) else {}
            old = prior[i] if i < len(prior) else {}
            match("images", f"image{i+1}", im.get("fileName"), name, old.get("fileName"))
            match("captions", f"caption{i+1}", im.get("description"), caption, old.get("description"))
            status = im.get("fileStatus")
            if status in ("PendingUpload", "Uploaded"):
                statuses[status] += 1
            else:
                mismatches.append(f"status{i+1}")
        if base.get("title") != previous.get("title"):
            mismatches.append("title")
        if mismatches:
            check(False, lang + " " + ", ".join(mismatches))
        else:
            totals["locales"] += 1

    for key, count in (("locales", 29), ("text", 580), ("images", 116), ("captions", 116)):
        report(f"CSV {key}: {totals[key]}/{count} matched. Mismatches matching live: {unchanged[key]}.")
    report(f"Screenshot references: {statuses['PendingUpload']} PendingUpload, {statuses['Uploaded']} Uploaded.")

    if issues:
        raise SystemExit(f"{len(issues)} checks need review. See the summary.")
    return bool(added), statuses["PendingUpload"]


def blob_url(draft):
    url = draft.get("fileUploadUrl") or ""
    parts = urlsplit(url)
    require(parts.scheme == "https" and re.fullmatch(r"[a-z0-9]+\.blob\.core\.windows\.net", parts.netloc)
            and len(parts.path.strip("/").split("/")) >= 2 and "sig" in parse_qs(parts.query)
            and not parts.fragment, "Invalid Store staging location.")
    return url


def check_archive(data, has_v2):
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        expected = [*images, candidate_name] if has_v2 else list(images)
        require(sorted(z.namelist()) == sorted(expected), "Unexpected staging ZIP entries.")
        require(sum(z.getinfo(name).file_size for name in images) <= 8 * 1024 * 1024, "Oversized screenshots.")
        for name, expected_hash in images.items():
            require(digest(z.read(name)) == expected_hash, f"Staged PNG differs: {name}")
            report(f"Staged PNG SHA-256 matched: {name}.")
        if has_v2:
            require(0 < z.getinfo(candidate_name).file_size <= 300 * 1024 * 1024, "Unexpected V2 file size.")
            with z.open(candidate_name) as stream:
                report("Staged V2 SHA-256: " + hashlib.file_digest(stream, "sha256").hexdigest())


def read_archive(draft, has_v2):
    limit = (320 if has_v2 else 8) * 1024 * 1024
    req = Request(blob_url(draft), method="GET", headers={"x-ms-version": "2021-12-02"})
    try:
        with http.open(req, timeout=240) as response:
            data = response.read(limit + 1)
            require(response.status == 200 and len(data) <= limit, "Unable to read bounded staging ZIP.")
            etag = response.headers.get("ETag")
        check_archive(data, has_v2)
        return data, etag
    except HTTPError as error:
        raise SystemExit(f"Staged ZIP GET HTTP {error.code}") from None
    except Exception as error:
        raise SystemExit(f"Staged ZIP check failed ({type(error).__name__})") from None


def metadata(item):
    # The Store may issue a fresh SAS on consecutive reads.
    return {k: v for k, v in item.items() if k != "fileUploadUrl"}


@dataclass(repr=False)
class Audit:
    draft: dict
    archive: bytes
    etag: str
    has_v2: bool
    pending_images: int


def audit(access):
    app = request("Store app", app_url, bearer=access)
    if (app.get("id") != product or app.get("packageIdentityName") != "19282JackieLiu.Notepads-Beta"
            or app.get("publisherName", "").upper() != "CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804"):
        raise SystemExit("Unexpected Store identity or publisher")
    report("Notepads product, package identity and publisher verified.")

    draft_id = check_ids(app)
    draft_url = f"{app_url}/submissions/{draft_id}"
    live_id = str(app["lastPublishedApplicationSubmission"]["id"])
    live_url = f"{app_url}/submissions/{live_id}"
    live = request("Published baseline", live_url, bearer=access)
    require(str(live.get("id")) == live_id, "Unexpected published record.")

    def read_draft():
        item = request("Read draft", draft_url, bearer=access)
        require(str(item.get("id")) == draft_id and item.get("status") == "PendingCommit",
                "Draft identity or status changed.")
        return item

    draft = read_draft()
    report("Confirmed published 59 and draft 60 (PendingCommit).")

    has_v2, pending = check_records(live, draft)
    data, etag = read_archive(draft, has_v2)
    again = read_draft()
    require(urlsplit(blob_url(draft)).path == urlsplit(blob_url(again)).path and
            urlsplit(blob_url(draft)).netloc == urlsplit(blob_url(again)).netloc, "Staging blob changed.")
    require(metadata(again) == metadata(draft), "Draft changed between reads.")
    check_ids(request("Verify submission identities", app_url, bearer=access))
    report("Read-only verification finished. Published and draft IDs unchanged.")
    return Audit(again, data, etag, has_v2, pending)


if __name__ == "__main__":
    audit(authenticate())
