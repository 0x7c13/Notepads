"""Stage exactly one reviewed V2 upload on existing draft 60. No submission endpoint."""
import base64
import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
from urllib.error import HTTPError
from urllib.parse import urlsplit
from urllib.request import Request
from zipfile import ZipFile

import store_audit as store
from store_audit import require, report
import store_plan as plan


# Exact staging ZIP verified after the first approved upload on draft 60.
ORIGINAL_ZIP = "7bd788c5016e8bf0f5dad2e286b8a6b3b15932ac7af852b233b6d94727266119"


def authorize():
    replace = os.environ.get("STORE_MODE") == "replace-draft-60"
    expected = {
        "GITHUB_REPOSITORY": plan.REPO,
        "GITHUB_REF": "refs/heads/master",
        "GITHUB_WORKFLOW_REF": f"{plan.REPO}/.github/workflows/store-release.yml@refs/heads/master",
        "GITHUB_EVENT_NAME": "workflow_dispatch",
        "GITHUB_RUN_ATTEMPT": "1",
        "GITHUB_ACTOR": "0x7c13",
        "STORE_MODE": "replace-draft-60" if replace else "upload-draft-60",
        "STORE_CONFIRM": "REPLACE-60-2.0.0.0" if replace else "UPLOAD-60-2.0.0.0",
    }
    require(all(os.environ.get(k) == v for k, v in expected.items()), "Not an approved draft upload invocation.")
    return replace


def verify_head(head):
    tip = subprocess.check_output(["gh", "api", f"repos/{plan.REPO}/branches/master", "--jq", ".commit.sha"],
                                  text=True).strip()
    require(head == tip == os.environ["GITHUB_SHA"], "Workflow revision changed. Start a fresh plan.")


def pending_files(item):
    if isinstance(item, dict):
        if item.get("fileStatus") == "PendingUpload":
            yield item.get("fileName")
        for child in item.values():
            yield from pending_files(child)
    elif isinstance(item, list):
        for child in item:
            yield from pending_files(child)


def prepare(before, candidate, *, replace=False):
    draft = before.draft
    require(before.has_v2 == replace and before.pending_images == 116 and before.etag,
            "Unexpected draft baseline, screenshot count or missing ETag.")
    packages = draft["applicationPackages"]
    v1 = [p for p in packages if p.get("version") == "1.5.6.0" and p.get("fileStatus") == "Uploaded"]
    require(draft.get("status") == "PendingCommit" and draft.get("targetPublishMode") == "Manual"
            and len(v1) == 1 and len(packages) == (2 if replace else 1), "Unexpected draft or package state.")
    expected = set(store.images)
    if replace:
        expected.add(store.candidate_name)
        require(any(p.get("fileName") == store.candidate_name and p.get("fileStatus") == "PendingUpload"
                    for p in packages) and store.digest(before.archive) == ORIGINAL_ZIP,
                "The approved pending V2 package or staging ZIP changed.")
    require(set(pending_files(draft)) == expected, "Unexpected pending files.")
    require(candidate.name == store.candidate_name and 0 < candidate.stat().st_size <= 300 * 1024 * 1024,
            "Only the reviewed 2.0.0.0 Store upload is supported.")
    updated = dict(draft)
    if not replace:
        addition = {"fileName": candidate.name, "fileStatus": "PendingUpload",
                    "minimumDirectXVersion": "None", "minimumSystemRam": "None"}
        updated["applicationPackages"] = [*packages, addition]
    body = io.BytesIO()
    with ZipFile(io.BytesIO(before.archive)) as original, ZipFile(body, "w") as combined:
        for name in store.images:
            combined.writestr(name, original.read(name))
        combined.write(candidate, candidate.name)
    data = body.getvalue()
    store.check_archive(data, True)
    return updated, data


def put(req, label, status):
    # Never print a SAS, request body, bearer or raw service error. Never retry a write.
    try:
        with store.http.open(req, timeout=300) as response:
            require(response.status == status, f"{label} unconfirmed. Inspect draft 60.")
            report(f"{label} HTTP {status}")
            return json.load(response) if status == 200 else None
    except HTTPError as error:
        raise SystemExit(f"{label} HTTP {error.code}. Inspect draft 60 before any further write.") from None
    except Exception as error:
        raise SystemExit(f"{label} unconfirmed ({type(error).__name__}). Inspect draft 60.") from None


def verify_update(before, updated):
    require(updated.get("status") == "PendingCommit" and str(updated.get("id")) == str(before.draft["id"]),
            "Draft identity or status changed.")
    packages = updated.get("applicationPackages") or []
    added = [p for p in packages if p.get("fileName") == store.candidate_name]
    require(len(added) == 1 and added[0].get("fileStatus") == "PendingUpload" and
            [p for p in packages if p not in added] == before.draft["applicationPackages"],
            "Unexpected package change. Inspect draft 60.")
    for key in ("listings", "packageDeliveryOptions", "targetPublishMode", "targetPublishDate", "visibility",
                "pricing", "allowTargetFutureDeviceFamilies", "notesForCertification"):
        require(before.draft.get(key) == updated.get(key), f"Unexpected change to {key}. Inspect draft 60.")


def stage(access, before, candidate, head, *, replace=False):
    update, data = prepare(before, candidate, replace=replace)
    verify_head(head)
    draft_id = store.check_ids(store.request("Recheck submission IDs", store.app_url, bearer=access))
    url = f"{store.app_url}/submissions/{draft_id}"
    fresh = store.request("Recheck draft", url, bearer=access)
    require(store.metadata(fresh) == store.metadata(before.draft), "Draft changed while preparing the upload.")
    original = urlsplit(store.blob_url(before.draft))
    require(urlsplit(store.blob_url(fresh))[:3] == original[:3], "Staging location changed.")
    if replace:
        # Same pending filename, same references. Only the conditional blob write is needed.
        blob = store.blob_url(fresh)
        report("Replacing only the pending V2 package in draft 60. No submission metadata writes.")
    else:
        update["fileUploadUrl"] = fresh["fileUploadUrl"]
        # The API requires updated package references before replacing the existing staging ZIP.
        report("Adding V2 to draft 60. Retaining V1 and four staged screenshots.")
        result = put(Request(url, method="PUT", data=json.dumps(update, allow_nan=False).encode(),
                             headers={"Content-Type": "application/json", "Authorization": "Bearer " + access}),
                     "Draft update", 200)
        verify_update(before, result)
        blob = store.blob_url(result)
        require(urlsplit(blob)[:3] == original[:3], "Staging location changed. Inspect draft 60.")
    headers = {"x-ms-version": "2021-12-02", "x-ms-blob-type": "BlockBlob",
               "Content-Type": "application/zip", "If-Match": before.etag,
               "Content-MD5": base64.b64encode(hashlib.md5(data, usedforsecurity=False).digest()).decode()}
    put(Request(blob, method="PUT", data=data, headers=headers), "Replace staged ZIP", 201)
    expected = store.digest(data)
    del data
    after = store.audit(access)
    if replace:
        require(store.metadata(after.draft) == store.metadata(before.draft),
                "Unexpected metadata change after replacement. Inspect draft 60.")
    else:
        verify_update(before, after.draft)
    require(store.digest(after.archive) == expected, "Staged ZIP readback differs. Inspect draft 60.")
    report(f"Draft 60 verified. ZIP SHA-256 {expected}. No certification or publication requested.")


def main():
    replace = authorize()
    run, commit = plan.request()
    head, dirty = plan.verify_source(commit)
    require(not dirty and head == commit, "Use the exact CI source and a clean checkout.")
    verify_head(head)
    source = plan.ET.parse(plan.ROOT / "src/Notepads.App/Package.appxmanifest").getroot()
    version = plan.source_version(source)
    require(version == "2.0.0.0", "Unsupported draft version.")
    with tempfile.TemporaryDirectory(prefix="notepads-stage-") as temp:
        work = Path(temp)
        paths = plan.artifacts(run, commit, work)
        records = plan.evidence(paths["release-evidence"], run, commit)
        require(plan.input_digest(records) == os.environ["APPROVED_INPUTS"], "CI packages differ from the plan.")
        candidate, _ = plan.build(paths, records, work, version)
        plan.verify_run(plan.api(f"runs/{run}"), run, commit)
        report(f"Candidate {version}, CI {run}, source {commit}, SHA-256 {plan.file_hash(candidate)}")
        access = store.authenticate()
        stage(access, store.audit(access), candidate, head, replace=replace)


if __name__ == "__main__":
    main()
