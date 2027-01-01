"""Read and bind a reviewed Store snapshot without exposing Store IDs or signed URLs."""
import hashlib
import io
import json
import os
import re
import zipfile
from dataclasses import dataclass
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

from store_packages import compare_packages, filename, pending_version, version_parts
from store_listings import check_listings, fingerprint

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


def blob_url(draft):
    url = draft.get("fileUploadUrl") or ""
    parts = urlsplit(url)
    require(parts.scheme == "https" and re.fullmatch(r"[a-z0-9]+\.blob\.core\.windows\.net", parts.netloc)
            and len(parts.path.strip("/").split("/")) >= 2 and "sig" in parse_qs(parts.query)
            and not parts.fragment, "Invalid Store staging location.")
    return url


def identities(access):
    app = request("Store app", app_url, bearer=access)
    require(app.get("id") == product and app.get("packageIdentityName") == "19282JackieLiu.Notepads-Beta"
            and app.get("publisherName", "").upper() == "CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804",
            "Unexpected Store identity or publisher.")
    def identifier(key):
        value = str((app.get(key) or {}).get("id", ""))
        require(re.fullmatch(r"[1-9][0-9]{0,23}", value), "Invalid submission identity.")
        return value
    live = identifier("lastPublishedApplicationSubmission")
    pending = None if app.get("pendingApplicationSubmission") is None else identifier("pendingApplicationSubmission")
    require(live != pending, "Ambiguous Store state.")
    return live, pending


def record(access, identifier):
    value = request("Read submission", f"{app_url}/submissions/{identifier}", bearer=access)
    require(str(value.get("id")) == identifier, "Submission identity changed.")
    return value


def metadata(item):
    # The API issues fresh SAS query parameters on repeat GETs.
    return {k: v for k, v in item.items() if k != "fileUploadUrl"}


def pending_files(value):
    if isinstance(value, dict):
        if value.get("fileStatus") == "PendingUpload":
            yield value.get("fileName")
        for child in value.values():
            yield from pending_files(child)
    elif isinstance(value, list):
        for child in value:
            yield from pending_files(child)


def check_archive(data, images, version):
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        expected = list(images) + ([filename(version)] if version else [])
        require(sorted(z.namelist()) == sorted(expected), "Unexpected or duplicate ZIP entries.")
        require(sum(z.getinfo(n).file_size for n in images) <= 8 * 1024 * 1024, "Oversized screenshots.")
        for name, expected_hash in images.items():
            require(digest(z.read(name)) == expected_hash, "Staged screenshot differs.")
        if version:
            require(0 < z.getinfo(filename(version)).file_size <= 300 * 1024 * 1024, "Unexpected package size.")
            with z.open(filename(version)) as stream:
                report("Staged package SHA-256: " + hashlib.file_digest(stream, "sha256").hexdigest())


def read_archive(draft, images, version):
    if not images and not version:
        # A freshly created submission need not have a staging blob yet.
        return b"", None
    limit = (320 if version else 8) * 1024 * 1024
    req = Request(blob_url(draft), method="GET", headers={"x-ms-version": "2021-12-02"})
    try:
        with http.open(req, timeout=240) as response:
            data = response.read(limit + 1)
            etag = response.headers.get("ETag")
            require(response.status == 200 and len(data) <= limit and etag, "Cannot verify staging ZIP.")
    except HTTPError as error:
        raise SystemExit(f"Staged ZIP GET HTTP {error.code}") from None
    except Exception as error:
        raise SystemExit(f"Staged ZIP check failed ({type(error).__name__})") from None
    check_archive(data, images, version)
    return data, etag


@dataclass(repr=False)
class Audit:
    live: dict
    draft: dict | None
    archive: bytes = b""
    etag: str | None = None
    version: str | None = None
    images: dict | None = None

    @property
    def ids(self):
        return str(self.live["id"]), str(self.draft["id"]) if self.draft else None

    @property
    def key(self):
        location = urlsplit(blob_url(self.draft))[:3] if self.archive else None
        return fingerprint([product, self.ids, metadata(self.draft or {}), location, digest(self.archive)])

    def review(self, key):
        require(key == self.key, "Submission or files changed. Inspect again before requesting approval.")

    def newer(self, version):
        require(all(version_parts(version, candidate=True) > version_parts(p["version"])
                    for p in self.live["applicationPackages"]), "Version must exceed every published package.")


def recheck(access, before):
    require(identities(access) == before.ids, "Published or pending submission changed.")
    if before.draft:
        fresh = record(access, before.ids[1])
        require(metadata(fresh) == metadata(before.draft), "Submission changed during validation.")
        if before.archive:
            require(urlsplit(blob_url(fresh))[:3] == urlsplit(blob_url(before.draft))[:3],
                    "Staging location changed.")
        return fresh


def audit(access):
    live_id, pending_id = identities(access)
    live = record(access, live_id)
    packages = live.get("applicationPackages") or []
    require(packages and all(p.get("fileStatus") == "Uploaded" and version_parts(p.get("version"))
                             for p in packages), "Invalid published baseline.")
    report("Published versions: " + ", ".join(p["version"] for p in packages))
    snapshot = Audit(live, None)
    if pending_id:
        draft = record(access, pending_id)
        require(draft.get("status") == "PendingCommit" and not (draft.get("statusDetails") or {}).get("errors"),
                "Expected an editable submission without Store errors.")
        delivery = draft.get("packageDeliveryOptions") or {}
        require(delivery.get("isMandatoryUpdate") is False and
                (delivery.get("packageRollout") or {}).get("isPackageRollout") is False,
                "Mandatory updates and rollout must be disabled.")
        mode = draft.get("targetPublishMode")
        require(mode in ("Immediate", "Manual"), "Unexpected publishing schedule.")
        report(f"Publication mode {mode}. Mandatory updates and rollout disabled.")
        entries = draft["applicationPackages"]
        pending = [p for p in entries if p.get("fileStatus") == "PendingUpload"]
        require(len(pending) <= 1, "Multiple pending packages.")
        version = pending_version(pending[0]) if pending else None
        compare_packages("Published vs pending", live, {"applicationPackages": [p for p in entries if p not in pending]},
                         check=require, report=report, published_to_draft=True)
        images = check_listings(live, draft, report)
        expected = set(images)
        if version:
            snapshot.newer(version)
            expected.add(filename(version))
        require(set(pending_files(draft)) == expected, "Unexpected pending file references.")
        data, etag = read_archive(draft, images, version)
        snapshot = Audit(live, draft, data, etag, version, images)
        report(f"Pending package: {version or 'none'}. Staged images: {len(images)}.")
    else:
        report("No pending submission.")
    recheck(access, snapshot)
    report(f"Review fingerprint: `{snapshot.key}`")
    return snapshot


if __name__ == "__main__":
    audit(authenticate())
