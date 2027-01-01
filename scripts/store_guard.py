"""Shared authorization for Store operations. Never select a different submission after review."""
import json
import os
import re
import subprocess

from store_audit import require, report
from store_packages import version_parts

REPO = "0x7c13/Notepads"
REF = "refs/heads/master"
ENVIRONMENT_ID = 32752748298


def github(path):
    return json.loads(subprocess.check_output(["gh", "api", "--method", "GET", f"repos/{REPO}/{path}"],
                                              timeout=30))


def verify_head():
    require(github("branches/master")["commit"]["sha"] == os.environ["GITHUB_SHA"],
            "The master branch moved. Review a fresh dispatch.")


def confirmed_version():
    version = os.environ["STORE_CONFIRM"].partition("-")[2]
    version_parts(version, candidate=True)
    return version


def intent():
    mode = os.environ["STORE_MODE"]
    confirmation = os.environ.get("STORE_CONFIRM", "")
    review = os.environ.get("STORE_REVIEW", "")
    version = ""
    if mode == "status":
        require(not (confirmation or review or os.environ.get("PLAN_RUN")), "Leave write inputs empty for status.")
        return mode
    require(mode in ("create", "manual", "upload", "replace", "submit") and
            re.fullmatch("[0-9a-f]{64}", review), "Enter the fingerprint from a reviewed Store inspection.")
    if mode in ("upload", "replace", "submit"):
        version = confirmed_version()
        require(re.fullmatch("[1-9][0-9]{0,18}", os.environ.get("PLAN_RUN", "")), "Invalid CI run ID.")
    else:
        require(not os.environ.get("PLAN_RUN"), "Leave CI run empty for this operation.")
    require(confirmation == mode.upper() + ("-" + version if version else ""), "Invalid confirmation.")
    return mode


def authorize(*allowed):
    mode = intent()
    require(mode in allowed, "Wrong operation for this job.")
    workflow = "store-submit" if mode in ("submit", "status") else "store-release"
    owner_dispatch(workflow)
    require_approval()
    verify_head()
    return mode


def owner_dispatch(workflow):
    expected = {"GITHUB_REPOSITORY": REPO, "GITHUB_REF": REF, "GITHUB_ACTOR": "0x7c13",
                "GITHUB_EVENT_NAME": "workflow_dispatch", "GITHUB_RUN_ATTEMPT": "1",
                "GITHUB_WORKFLOW_REF": f"{REPO}/.github/workflows/{workflow}.yml@{REF}"}
    require(all(os.environ.get(k) == v for k, v in expected.items()), "Not an owner dispatch from master.")


def require_approval():
    reviews = github(f"actions/runs/{os.environ['GITHUB_RUN_ID']}/approvals")
    require(any(r.get("state") == "approved" and r["user"]["login"] == "0x7c13"
                and any(e.get("id") == ENVIRONMENT_ID and e.get("name") == "store-production"
                        for e in r["environments"]) for r in reviews), "Missing store-production approval.")


if __name__ == "__main__":
    mode = intent()
    report(f"Requested Store operation: **{mode}**. Publication is never requested.")
    if mode != "status":
        report(f"Expected Store fingerprint: `{os.environ['STORE_REVIEW']}`")
        if mode in ("upload", "replace", "submit"):
            report(f"Version {confirmed_version()} from [CI run {os.environ['PLAN_RUN']}]"
                   f"(https://github.com/{REPO}/actions/runs/{os.environ['PLAN_RUN']}).")
    if mode == "submit":
        report("Approval authorizes one certification request. Do not edit Partner Center during this run.")
