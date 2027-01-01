"""Owner-approved certification of a verified Notepads submission. No upload or publish operation."""
import io
import json
import os
import tempfile
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request
from zipfile import ZipFile

import store_audit as store
from store_audit import report, require

import store_guard as guard
import store_plan as plan
from store_packages import filename

ACCEPTED = {"PreProcessing", "Certification", "PendingPublication"}
WAITING = {"CommitStarted", "PendingCommit"}
FAILED = {"None", "Canceled", "CommitFailed", "PreProcessingFailed", "CertificationFailed",
          "ReleaseFailed", "PublishFailed", "Release", "Publishing", "Published"}


def verify_payload(snapshot, run, version):
    """Recheck each staged MSIX and symbol archive against the approved CI run."""
    require(snapshot.version == version and snapshot.draft["targetPublishMode"] == "Manual",
            "Expected the confirmed pending version with Manual publication.")
    info = plan.api(f"runs/{run}")
    commit = info["head_sha"]
    plan.verify_run(info, run, commit)
    with tempfile.TemporaryDirectory(prefix="store-ci-") as temp:
        work = Path(temp)
        paths = plan.artifacts(run, commit, work)
        records = plan.evidence(paths["release-evidence"], run, commit)
        payloads, arches, symbols = {}, {}, {}
        for arch in plan.ARCHES:
            name, digest, sym, data = plan.unpack(paths["native-aot-" + arch], records[arch], arch, version, work)
            payloads[name], arches[name], symbols[sym] = digest, arch, plan.sha(data)
    upload = filename(version)
    bundle = Path(upload).with_suffix(".msixbundle").name
    with ZipFile(io.BytesIO(snapshot.archive)) as staging, ZipFile(io.BytesIO(staging.read(upload))) as package:
        plan.exact(package, [bundle, *symbols])
        for name, digest in symbols.items():
            require(plan.sha(package.read(name)) == digest, "Staged symbols differ from CI.")
        with ZipFile(io.BytesIO(package.read(bundle))) as merged:
            plan.inspect_bundle(merged, version, arches)
            for name, digest in payloads.items():
                require(plan.sha(merged.read(name)) == digest, "Staged MSIX differs from CI.")
    plan.verify_run(plan.api(f"runs/{run}"), run, commit)
    report(f"Verified all three staged MSIX packages and symbols against CI {run}, source {commit}.")


def status_of(result):
    status = result.get("status")
    require(status in ACCEPTED | WAITING | FAILED, "Unknown Store response. Inspect Partner Center.")
    details = result.get("statusDetails") or {}
    errors, warnings = len(details.get("errors") or []), len(details.get("warnings") or [])
    report(f"Submission status {status}, errors {errors}, warnings {warnings}.")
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
    mode = guard.authorize("status", "submit")
    access = store.authenticate()
    if mode == "status":
        live, pending = store.identities(access)
        report("Pending submission." if pending else "No pending submission. Last published record follows.")
        result = store.request("Read status", f"{store.app_url}/submissions/{pending or live}/status", bearer=access)
        if not pending and result.get("status") == "Published":
            report("Published.")
        else:
            status_of(result)
        return

    snapshot = store.audit(access)
    snapshot.review(os.environ["STORE_REVIEW"])
    verify_payload(snapshot, os.environ["PLAN_RUN"], guard.confirmed_version())
    guard.verify_head()
    current = store.recheck(access, snapshot)
    # The commit API has no blob precondition. Verify the exact ETag immediately before the single POST.
    req = Request(store.blob_url(current), method="HEAD", headers={"x-ms-version": "2021-12-02"})
    try:
        with store.http.open(req, timeout=45) as response:
            require(response.status == 200 and snapshot.etag and response.headers.get("ETag") == snapshot.etag,
                    "Staging ZIP changed after verification.")
    except Exception:
        raise SystemExit("Could not recheck staging ZIP. Nothing submitted.") from None

    url = f"{store.app_url}/submissions/{snapshot.ids[1]}"
    report("Requesting certification once. For any interruption or error, check status before proceeding.")
    state = commit(url, access)
    for _ in range(12):
        if state in ACCEPTED:
            break
        time.sleep(15)
        state = status_of(store.request("Read status", url + "/status", bearer=access))
    require(state in ACCEPTED, "Ingestion not yet confirmed. Use status only. Do not repeat the submission.")
    report("Store accepted the submission. Publication remains a separate manual decision.")


if __name__ == "__main__":
    main()
