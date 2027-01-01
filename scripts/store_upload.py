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


def authorize():
    expected = {
        "GITHUB_REPOSITORY": plan.REPO,
        "GITHUB_REF": "refs/heads/v2",
        "GITHUB_WORKFLOW_REF": f"{plan.REPO}/.github/workflows/store-release.yml@refs/heads/v2",
        "GITHUB_EVENT_NAME": "workflow_dispatch",
        "GITHUB_RUN_ATTEMPT": "1",
        "GITHUB_ACTOR": "0x7c13",
        "STORE_MODE": "upload-draft-60",
        "STORE_CONFIRM": "UPLOAD-60-2.0.0.0",
    }
    require(all(os.environ.get(k) == v for k, v in expected.items()), "Not an approved draft upload invocation.")


def verify_head(head):
    tip = subprocess.check_output(["gh", "api", f"repos/{plan.REPO}/branches/v2", "--jq", ".commit.sha"],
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


def prepare(before, candidate):
    require(not before.has_v2 and before.pending_images == 116 and before.etag,
            "Need the reviewed image-only draft with no V2 entry and a storage ETag.")
    require(before.draft.get("status") == "PendingCommit" and
            len(before.draft["applicationPackages"]) == 1 and
            before.draft["applicationPackages"][0].get("version") == "1.5.6.0" and
            set(pending_files(before.draft)) == set(store.images),
            "Unexpected pending files or package baseline.")
    require(candidate.name == store.candidate_name and 0 < candidate.stat().st_size <= 300 * 1024 * 1024,
            "Only the reviewed 2.0.0.0 Store upload is supported.")
    addition = {"fileName": candidate.name, "fileStatus": "PendingUpload",
                "minimumDirectXVersion": "None", "minimumSystemRam": "None"}
    updated = {**before.draft, "applicationPackages": [*before.draft["applicationPackages"], addition]}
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


def stage(access, before, candidate, head):
    update, data = prepare(before, candidate)
    verify_head(head)
    draft_id = store.check_ids(store.request("Recheck submission IDs", store.app_url, bearer=access))
    url = f"{store.app_url}/submissions/{draft_id}"
    fresh = store.request("Recheck draft", url, bearer=access)
    require(store.metadata(fresh) == store.metadata(before.draft), "Draft changed while preparing the upload.")
    original = urlsplit(store.blob_url(before.draft))
    require(urlsplit(store.blob_url(fresh))[:3] == original[:3], "Staging location changed.")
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
    verify_update(before, after.draft)
    require(store.digest(after.archive) == expected, "Staged ZIP readback differs. Inspect draft 60.")
    report(f"Draft 60 verified. ZIP SHA-256 {expected}. No certification or publication requested.")


def main():
    authorize()
    run, commit = plan.request()
    head, dirty = plan.verify_source(commit)
    require(not dirty, "Expected clean checkout.")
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
        stage(access, store.audit(access), candidate, head)


if __name__ == "__main__":
    main()
