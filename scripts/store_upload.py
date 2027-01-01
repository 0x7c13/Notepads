"""Stage or replace a reviewed package. No certification or publication endpoint."""
import base64
import hashlib
import io
import json
import os
from pathlib import Path
import tempfile
from urllib.error import HTTPError
from urllib.parse import urlsplit
from urllib.request import Request
from zipfile import ZipFile

import store_audit as store
from store_audit import require, report
import store_plan as plan
import store_guard as guard
from store_packages import filename


def put(req, label, status):
    # Never print a SAS, request body, bearer or raw service error. Never retry a write.
    try:
        with store.http.open(req, timeout=300) as response:
            require(response.status == status, f"{label} unconfirmed. Inspect the submission.")
            report(f"{label} HTTP {status}")
            return json.load(response) if status == 200 else None
    except HTTPError as error:
        raise SystemExit(f"{label} HTTP {error.code}. Inspect the submission before any further write.") from None
    except Exception as error:
        raise SystemExit(f"{label} unconfirmed ({type(error).__name__}). Inspect the submission.") from None


def prepare(before, candidate, version, replace):
    draft = before.draft
    require(draft and draft.get("status") == "PendingCommit" and draft.get("targetPublishMode") == "Manual",
            "A reviewed submission with Manual publication is required.")
    require((before.version == version if replace else before.version is None),
            "Only replace an existing pending package at the same version.")
    before.newer(version)
    require(candidate.name == filename(version) and 0 < candidate.stat().st_size <= 300 * 1024 * 1024,
            "Unexpected candidate name or size.")
    require(bool(before.archive) == bool(before.etag), "Missing staging precondition.")
    updated = dict(draft)
    if not replace:
        addition = {"fileName": candidate.name, "fileStatus": "PendingUpload",
                    "minimumDirectXVersion": "None", "minimumSystemRam": "None"}
        updated["applicationPackages"] = [*draft["applicationPackages"], addition]
    body = io.BytesIO()
    with ZipFile(body, "w") as combined:
        if before.images:
            with ZipFile(io.BytesIO(before.archive)) as original:
                for name in before.images:
                    combined.writestr(name, original.read(name))
        combined.write(candidate, candidate.name)
    data = body.getvalue()
    store.check_archive(data, before.images, version)
    return updated, data


def verify_update(before, result, version, replace):
    draft = before.draft
    if replace:
        require(store.metadata(result) == store.metadata(draft), "Unexpected metadata change on replacement.")
        return
    require(result.get("status") == "PendingCommit" and str(result.get("id")) == before.ids[1],
            "Submission identity or state changed.")
    entries = result["applicationPackages"]
    added = [p for p in entries if p.get("fileName") == filename(version)]
    require(len(added) == 1 and added[0].get("fileStatus") == "PendingUpload" and
            [p for p in entries if p not in added] == draft["applicationPackages"], "Unexpected package change.")
    for key in ("listings", "packageDeliveryOptions", "targetPublishMode", "targetPublishDate", "visibility",
                "pricing", "allowTargetFutureDeviceFamilies", "notesForCertification"):
        require(result.get(key) == draft.get(key), f"Unexpected change to {key}.")


def stage(access, before, candidate, version, review, *, replace=False):
    before.review(review)
    update, data = prepare(before, candidate, version, replace)
    guard.verify_head()
    fresh = store.recheck(access, before)
    if replace:
        result = fresh
    else:
        update["fileUploadUrl"] = fresh["fileUploadUrl"]
        url = f"{store.app_url}/submissions/{before.ids[1]}"
        result = put(Request(url, method="PUT", data=json.dumps(update, allow_nan=False).encode(),
                             headers={"Content-Type": "application/json", "Authorization": "Bearer " + access}),
                     "Submission update", 200)
        verify_update(before, result, version, replace)
    blob = store.blob_url(result)
    if before.archive:
        require(urlsplit(blob)[:3] == urlsplit(store.blob_url(before.draft))[:3], "Staging location changed.")
    headers = {"x-ms-version": "2021-12-02", "x-ms-blob-type": "BlockBlob",
               "Content-Type": "application/zip",
               "Content-MD5": base64.b64encode(hashlib.md5(data, usedforsecurity=False).digest()).decode()}
    if before.etag:
        headers["If-Match"] = before.etag
    else:
        headers["If-None-Match"] = "*"
    put(Request(blob, method="PUT", data=data, headers=headers), "Upload staged ZIP", 201)
    expected = store.digest(data)
    del data
    after = store.audit(access)
    require(after.ids == before.ids and after.version == version and store.digest(after.archive) == expected,
            "Staged ZIP readback differs. Inspect before further changes.")
    verify_update(before, after.draft, version, replace)
    report(f"Verified ZIP SHA-256 {expected}. No certification or publication requested.")
    report(f"Verified submission fingerprint: `{after.key}`")


def main():
    replace = guard.authorize("upload", "replace") == "replace"
    run, commit = plan.request()
    plan.verify_source(commit)
    source = plan.ET.parse(plan.ROOT / "src/Notepads.App/Package.appxmanifest").getroot()
    version = plan.source_version(source)
    require(version == guard.confirmed_version(), "CI version differs from confirmation.")
    with tempfile.TemporaryDirectory(prefix="notepads-stage-") as temp:
        work = Path(temp)
        paths = plan.artifacts(run, commit, work)
        records = plan.evidence(paths["release-evidence"], run, commit)
        require(plan.input_digest(records) == os.environ["APPROVED_INPUTS"], "CI packages differ from the plan.")
        candidate, _ = plan.build(paths, records, work, version)
        plan.verify_run(plan.api(f"runs/{run}"), run, commit)
        report(f"Candidate {version}, CI {run}, source {commit}, SHA-256 {plan.file_hash(candidate)}")
        access = store.authenticate()
        stage(access, store.audit(access), candidate, version, os.environ["STORE_REVIEW"], replace=replace)


if __name__ == "__main__":
    main()
