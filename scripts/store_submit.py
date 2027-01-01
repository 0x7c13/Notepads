"""Owner-approved certification of a verified Notepads submission. No upload or publish operation."""
import io
import json
import os
import subprocess
import sys
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request
from zipfile import ZipFile

import store_audit as store
from store_audit import report, require

REPO = "0x7c13/Notepads"
REF = "refs/heads/master"
ENVIRONMENT_ID = 32752748298
CANDIDATE = json.loads((Path(__file__).resolve().parents[1] / ".github/store-candidate.json").read_text("utf-8"))
NUMBER = CANDIDATE["submission"]
VERSION = CANDIDATE["version"]
ZIP_SHA = CANDIDATE["zip_sha256"]
PACKAGE_SHA = CANDIDATE["package_sha256"]
CONFIRM = f"SUBMIT-{NUMBER}-{VERSION}"
ACCEPTED = {"PreProcessing", "Certification", "PendingPublication"}
WAITING = {"CommitStarted", "PendingCommit"}
FAILED = {"None", "Canceled", "CommitFailed", "PreProcessingFailed", "CertificationFailed",
          "ReleaseFailed", "PublishFailed", "Release", "Publishing", "Published"}


def operation():
    mode, confirm = os.environ.get("STORE_MODE"), os.environ.get("STORE_CONFIRM", "")
    require((mode, confirm) in (("status", ""), ("submit", CONFIRM)), "Invalid mode or confirmation.")
    require(store.candidate_name == f"Notepads.App_{VERSION}_x86_x64_arm64_Production.msixupload",
            "Candidate version differs from the Store audit.")
    return mode


def summary():
    if operation() == "status":
        report(f"Read submission {NUMBER} status only. No Store changes.")
        return
    report(f"Approval authorizes one certification request for Notepads {VERSION}, submission {NUMBER}.")
    report(f"[Approved staging run](https://github.com/{REPO}/actions/runs/{CANDIDATE['upload_run']})")
    report(f"Expected .msixupload SHA-256: {PACKAGE_SHA}")
    report(f"Expected staging ZIP SHA-256: {ZIP_SHA}")
    report("Keep 1.5.6.0, 29 listings, four screenshots, Manual publication, no mandatory update or rollout.")
    report("Do not edit Partner Center while this runs. Approval does not authorize publication.")


def github(path):
    return json.loads(subprocess.check_output(["gh", "api", "--method", "GET", f"repos/{REPO}/{path}"],
                                              timeout=30))


def verify_head():
    require(github("branches/master")["commit"]["sha"] == os.environ["GITHUB_SHA"],
            "The master branch moved. Review a fresh dispatch.")


def authorize():
    expected = {"GITHUB_REPOSITORY": REPO, "GITHUB_REF": REF, "GITHUB_ACTOR": "0x7c13",
                "GITHUB_EVENT_NAME": "workflow_dispatch", "GITHUB_RUN_ATTEMPT": "1",
                "GITHUB_WORKFLOW_REF": f"{REPO}/.github/workflows/store-submit.yml@{REF}"}
    require(all(os.environ.get(k) == v for k, v in expected.items()), "Not an owner dispatch from master.")
    mode = operation()
    # Check the review for this run even if the environment rules are removed or bypassed.
    reviews = github(f"actions/runs/{os.environ['GITHUB_RUN_ID']}/approvals")
    require(any(r.get("state") == "approved" and r["user"]["login"] == "0x7c13"
                and any(e.get("id") == ENVIRONMENT_ID and e.get("name") == "store-production"
                        for e in r["environments"]) for r in reviews), "Missing store-production approval.")
    verify_head()
    return mode


def check_candidate(audit):
    draft = audit.draft
    require(draft.get("status") == "PendingCommit" and draft.get("targetPublishMode") == "Manual",
            "Submission must be pending with Manual publication.")
    delivery = draft.get("packageDeliveryOptions") or {}
    require(delivery.get("isMandatoryUpdate") is False and
            (delivery.get("packageRollout") or {}).get("isPackageRollout") is False,
            "Mandatory updates and rollout must be disabled.")
    require(not (draft.get("statusDetails") or {}).get("errors"), "Store reports draft errors.")
    packages = draft.get("applicationPackages") or []
    require(audit.has_v2 and audit.pending_images == 116 and len(packages) == 2 and
            any(p.get("version") == "1.5.6.0" and p.get("fileStatus") == "Uploaded" for p in packages) and
            any(p.get("fileName") == store.candidate_name and p.get("fileStatus") == "PendingUpload"
                for p in packages), "Expected retained V1, one pending V2 package and 116 image references.")
    require(store.digest(audit.archive) == ZIP_SHA, "Staged ZIP differs from the approved replacement.")
    with ZipFile(io.BytesIO(audit.archive)) as archive:
        require(store.digest(archive.read(store.candidate_name)) == PACKAGE_SHA,
                "Staged V2 package differs from the approved replacement.")
    report(f"Verified submission {NUMBER}, Manual hold, delivery flags and both approved SHA-256 digests.")


def status_of(result):
    status = result.get("status")
    require(status in ACCEPTED | WAITING | FAILED, "Unknown Store response. Inspect Partner Center.")
    details = result.get("statusDetails") or {}
    errors, warnings = len(details.get("errors") or []), len(details.get("warnings") or [])
    report(f"Submission {NUMBER} status {status}, errors {errors}, warnings {warnings}.")
    require(not errors and status not in FAILED, "Unexpected Store state. Inspect Partner Center.")
    return status


def commit(url, access):
    # Exactly one bodyless POST. A timeout can mean the request was already accepted.
    req = Request(url + "/commit", method="POST", headers={"Authorization": "Bearer " + access})
    try:
        with store.http.open(req, timeout=60) as response:
            require(200 <= response.status < 300, "Unexpected commit response.")
            result = json.load(response)
    except HTTPError as error:
        raise SystemExit(f"Commit HTTP {error.code}. Check status before any further action.") from None
    except Exception:
        raise SystemExit("Commit outcome unknown. Use status only and inspect Partner Center.") from None
    return status_of(result)


def main():
    mode = authorize()
    access = store.authenticate()
    if mode == "submit":
        audit = store.audit(access)
        check_candidate(audit)

    draft_id = store.check_ids(store.request("Verify submission IDs", store.app_url, bearer=access))
    url = f"{store.app_url}/submissions/{draft_id}"

    def status():
        return status_of(store.request("Read status", url + "/status", bearer=access))

    if mode == "status":
        status()
        return

    verify_head()
    current = store.request("Final draft check", url, bearer=access)
    require(str(current.get("id")) == draft_id and store.metadata(current) == store.metadata(audit.draft),
            "Draft changed after verification.")
    require(store.blob_url(current).split("?")[0] == store.blob_url(audit.draft).split("?")[0],
            "Store staging location changed.")
    # The Store commit API does not accept a blob precondition. Recheck the audited ETag last.
    req = Request(store.blob_url(current), method="HEAD", headers={"x-ms-version": "2021-12-02"})
    try:
        with store.http.open(req, timeout=45) as response:
            require(response.status == 200 and audit.etag and response.headers.get("ETag") == audit.etag,
                    "Staging ZIP changed after verification.")
    except Exception:
        raise SystemExit("Could not recheck staging ZIP. Nothing submitted.") from None

    report("Requesting certification once. For any interruption or error, check status before proceeding.")
    state = commit(url, access)
    for _ in range(12):
        if state in ACCEPTED:
            break
        time.sleep(15)
        state = status()
    require(state in ACCEPTED, "Ingestion not yet confirmed. Use status only. Do not repeat the submission.")
    report("Store accepted the submission. Publication remains a separate manual decision.")


if __name__ == "__main__":
    if sys.argv[1:] == ["--summary"]:
        summary()
    else:
        require(len(sys.argv) == 1, "Unexpected arguments.")
        main()
