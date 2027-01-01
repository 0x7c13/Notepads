"""Prepare a GitHub draft or publish the exact draft reviewed on this dispatch."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

import store_guard as guard
from release_packages import prepare, source
from store_audit import product
from store_packages import version_parts
from store_plan import REPO, ROOT, require, sha, verify_source

WEB = f"https://github.com/{REPO}"


def summary(text):
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf8") as out:
        print(text, file=out)


def mutate(method, endpoint, *, workflow_token=None, **values):
    # Only the approved historical POST/PATCH may use the optional credential.
    env = {**os.environ, "GH_TOKEN": workflow_token} if workflow_token else None
    return json.loads(subprocess.check_output(
        ["gh", "api", f"repos/{REPO}/releases{endpoint}", "--method", method, "--input", "-"],
        input=json.dumps(values).encode(), timeout=60, env=env))


def workflow_changes(commit):
    # Direction matters. GitHub checks additions/modifications in the target
    # relative to the default branch. Count renames as delete + add.
    require(re.fullmatch("[a-f0-9]{40}", commit), "Expected a full CI commit")
    paths = subprocess.check_output(["git", "-C", str(ROOT), "diff", "--no-renames", "--name-only",
                                     "--diff-filter=AMT", "HEAD", commit, "--", ".github/workflows/"],
                                    encoding="utf8")
    return paths.splitlines()


def select_release(items, version, commit):
    tag = "v" + version
    matches = [r for r in items if r["tag_name"] == tag]
    require(len(matches) <= 1, "Ambiguous release")
    for item in items:
        if (item["draft"] and item["tag_name"] != tag
                and (item.get("name") == "Notepads " + tag or item.get("target_commitish") == commit)):
            raise ValueError(f"Conflicting draft #{item['id']}. Check its target and restore tag {tag} "
                             "on the original draft before retrying. No new draft was created.")
    return matches[0] if matches else None


def releases():
    pages = json.loads(subprocess.check_output(
        ["gh", "api", "--paginate", "--slurp", f"repos/{REPO}/releases?per_page=100"], timeout=90))
    return [r for page in pages for r in page]


def previous_tag(items, version):
    limit = version_parts(version)
    older = [r["tag_name"] for r in items if not (r["draft"] or r["prerelease"])
             and re.fullmatch(r"v[1-9]\d*(?:\.(?:0|[1-9]\d*)){3}", r["tag_name"])
             and version_parts(r["tag_name"][1:]) < limit]
    require(older, "No earlier stable release")
    return max(older, key=lambda tag: version_parts(tag[1:]))


def notes(version, previous, commit, floor, hashes):
    curated = ROOT / "docs/releases" / (version + ".md")
    # Also accept the existing long-form release guide when its heading
    # names this exact version. Never reuse a minor release's notes for a patch.
    guide = ROOT / "docs" / ("release-" + ".".join(version.split(".")[:2]) + ".md")
    text = guide.read_text(encoding="utf-8-sig") if guide.is_file() else ""
    section = re.search(r"^## What's new\n(.*?)(?=^## |\Z)", text, re.M | re.S)
    if curated.is_file():
        highlights = curated.read_text(encoding="utf-8-sig").strip()
    elif section and text.splitlines()[0] == "# Notepads " + version.removesuffix(".0"):
        highlights = section[1].strip()
    else:
        log = subprocess.check_output(
            ["git", "-C", str(ROOT), "log", "--first-parent", "--format=%h %s",
             f"refs/tags/{previous}..{commit}", "--", "src"], encoding="utf8")
        lines = []
        for line in log.splitlines():
            short, title = line.split(" ", 1)
            title = re.sub(r"([\\`*_\[\]<>])", r"\\\1", title)
            lines.append(f"- {title} ([`{short}`]({WEB}/commit/{short}))")
        highlights = "\n".join(lines[:20]) or "See the full changelog below for the changes in this release."
    require(highlights, "The release highlights file is empty")
    build = version_parts(floor)[2]
    bundle, = [name for name in hashes if name.endswith(".msixbundle")]
    template = (ROOT / ".github/release-notes.md").read_text(encoding="utf8")
    return template.format(
        version=version, previous=previous, repo=REPO, product=product, bundle=bundle, highlights=highlights,
        windows="Windows 11" if build >= 22000 else "Windows 10", build=build,
        checksums="\n".join(f"{digest}  {name}" for name, digest in hashes.items())).strip()


def empty_starter(asset):
    return (asset["state"] == "starter" and asset["size"] == 0 and asset.get("digest") is None
            and type(asset["id"]) is int and asset["id"] > 0)


def check_release(record, version, commit, hashes, *, draft, partial=False):
    require(record["draft"] is draft and not record["prerelease"] and bool(record["published_at"]) != draft
            and record["tag_name"] == "v" + version and record["target_commitish"] == commit
            and record["name"] == "Notepads v" + version, "Wrong release, tag, target or publication state")
    body = record["body"].replace("\r\n", "\n")
    require(all(f"{value}  {name}" in body.splitlines() for name, value in hashes.items()),
            "Draft notes must retain all verified SHA-256 lines")
    assets = record["assets"]
    names = {a["name"] for a in assets}
    require(len(assets) == len(names) and (names <= hashes.keys() if partial else names == hashes.keys()),
            "Unexpected, duplicate or missing release assets")
    for asset in assets:
        if draft and partial and empty_starter(asset):
            continue
        require(asset["state"] == "uploaded" and asset["size"] > 0
                and asset["digest"] == "sha256:" + hashes[asset["name"]], f"Asset mismatch: {asset['name']}")
    return names


def fingerprint(record):
    # Exclude volatile download counts. Replacing any asset, even with the
    # same bytes, invalidates the approval.
    fields = ("id", "tag_name", "target_commitish", "name", "body", "draft", "prerelease", "published_at")
    snapshot = {key: record[key] for key in fields}
    snapshot["assets"] = sorted((a["id"], a["name"], a["label"], a["state"], a["size"], a.get("digest"))
                                for a in record["assets"])
    return sha(json.dumps(snapshot, sort_keys=True).encode())


def writable(version):
    guard.verify_head()
    latest = guard.github("releases/latest")["tag_name"]
    require(latest.startswith("v") and version_parts(latest[1:]) < version_parts(version),
            "Refusing a duplicate or older release")
    tag = "v" + version
    refs = guard.github("git/matching-refs/tags/" + tag)
    require(all(r["ref"] != "refs/tags/" + tag for r in refs), "Tag already exists")


def stage(record, version, commit, body, files, hashes, *, workflow_token=None):
    if record is None:
        record = mutate("POST", "", tag_name="v" + version, target_commitish=commit,
                        name="Notepads v" + version, draft=True, prerelease=False, body=body,
                        workflow_token=workflow_token)
    have = check_release(record, version, commit, hashes, draft=True, partial=True)
    rid = record["id"]
    # A failed GitHub upload can reserve the filename with an empty starter.
    # Reconfirm the whole draft before removing only that exact placeholder.
    for asset in record["assets"]:
        if not empty_starter(asset):
            continue
        fresh = guard.github(f"releases/{rid}")
        require(fingerprint(fresh) == fingerprint(record), "Draft changed before upload recovery. Retry.")
        subprocess.run(["gh", "api", "--method", "DELETE", f"repos/{REPO}/releases/assets/{asset['id']}"],
                       check=True, timeout=60)
        expected = dict(record, assets=[a for a in record["assets"] if a["id"] != asset["id"]])
        record = guard.github(f"releases/{rid}")
        require(fingerprint(record) == fingerprint(expected), "Draft changed during upload recovery. Retry.")
        have = check_release(record, version, commit, hashes, draft=True, partial=True)
    for name, path in files.items():
        if name not in have:
            url = f"https://uploads.github.com/repos/{REPO}/releases/{rid}/assets?name={name}"
            mime = "application/zip" if name.endswith(".zip") else "application/msixbundle"
            subprocess.run(["gh", "api", url, "--method", "POST", "--input", str(path),
                            "-H", "Content-Type: " + mime, "--silent"], timeout=300, check=True)
    result = guard.github(f"releases/{rid}")
    check_release(result, version, commit, hashes, draft=True)
    require(result["body"] == record["body"], "Draft notes changed during upload")
    return result


def publish(workflow_token=None):
    guard.require_approval()
    rid = os.environ["REVIEW_ID"]
    require(re.fullmatch("[1-9][0-9]*", rid), "Missing reviewed draft ID")
    current = guard.github(f"releases/{rid}")
    version = current["tag_name"].removeprefix("v")
    version_parts(version, candidate=True)
    writable(version)
    record = guard.github(f"releases/{rid}")
    require(record["draft"] and not record["prerelease"] and record["tag_name"] == "v" + version
            and fingerprint(record) == os.environ["REVIEW_HASH"], "Draft changed after review. Dispatch again.")
    # GitHub may substitute an untagged name if tag_name is omitted on PATCH.
    historical = workflow_changes(record["target_commitish"])
    require(not historical or workflow_token, "Historical publication requires the approved RELEASE_WORKFLOW_TOKEN.")
    result = mutate("PATCH", "/" + rid, tag_name=record["tag_name"], target_commitish=record["target_commitish"],
                    draft=False, prerelease=False, make_latest="true",
                    workflow_token=workflow_token if historical else None)
    require(str(result["id"]) == rid, "Unexpected publication result")
    public = guard.github("releases/tags/v" + version)
    hashes = {a["name"]: a["digest"].removeprefix("sha256:") for a in record["assets"]}
    check_release(public, version, record["target_commitish"], hashes, draft=False)
    require(str(public["id"]) == rid and public["body"] == record["body"]
            and guard.github("commits/v" + version)["sha"] == record["target_commitish"]
            and str(guard.github("releases/latest")["id"]) == rid, "Check published release and tag manually")
    summary(f"Published [{record['name']}]({public['html_url']}).")


def review(mode, run, work, *, approved_draft=False, workflow_token=None):
    commit, version = source(run)
    changes = workflow_changes(commit)
    if changes:
        summary("### Historical workflow changes\n\nCreating or publishing this release requires a "
                "separate approval and a repository-scoped token with Contents and Workflows write access. "
                "Plan needs neither.\n\n" + "\n".join(f"- `{path}`" for path in changes))
    files, hashes, floor = prepare(run, commit, version, work)
    items = releases()
    previous = previous_tag(items, version)
    body = notes(version, previous, commit, floor, hashes)
    record = select_release(items, version, commit)
    summary(f"## GitHub {mode} · v{version}\n\n[CI {run}]({WEB}/actions/runs/{run}) · `{commit}` · "
            f"Store signatures and all three offline ZIPs verified.\n")
    if mode == "plan":
        if record and not record["draft"]:
            check_release(record, version, commit, hashes, draft=False)
            require(guard.github("commits/v" + version)["sha"] == commit, "Published tag target mismatch")
            summary("All four hashes and the source match the published release.\n")
        summary("### Generated preview only\n\n" + body)
        return
    writable(version)
    if mode == "draft":
        # Existing drafts only need asset operations with the standard token.
        if changes and record is None:
            digest = sha(json.dumps([version, commit, body, hashes], sort_keys=True).encode())
            if not approved_draft:
                summary("Approval creates a historical draft only. No publication.\n\n" + body)
                with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf8") as out:
                    print(f"draft_hash={digest}", file=out)
                return
            require(workflow_token and digest == os.environ["DRAFT_HASH"],
                    "Historical draft credentials missing or reviewed inputs changed. Dispatch again.")
        else:
            require(not approved_draft, "Draft state changed. Start a new dispatch.")
        record = stage(record, version, commit, body, files, hashes, workflow_token=workflow_token)
        summary(f"[Review the draft]({record['html_url']}). Nothing was published.")
        return
    require(mode == "publish" and record, "Create a draft before requesting publication")
    check_release(record, version, commit, hashes, draft=True)
    digest = fingerprint(record)
    summary(f"Approval publishes [this draft]({record['html_url']}) as Latest. "
            f"Fingerprint `{digest}`\n\n" + record["body"])
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf8") as out:
        print(f"review_id={record['id']}\nreview_hash={digest}\nhistorical={int(bool(changes))}", file=out)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("step", choices=("plan", "review", "historical-draft", "publish"))
    step = parser.parse_args().step
    workflow_token = os.environ.pop("RELEASE_WORKFLOW_TOKEN", None)
    guard.owner_dispatch("github-release")
    verify_source(os.environ["GITHUB_SHA"])
    mode = os.environ["RELEASE_MODE"]
    require((mode, step) in {("plan", "plan"), ("draft", "review"), ("draft", "historical-draft"),
                             ("publish", "review"), ("publish", "publish")},
            "Unexpected operation")
    if step == "publish":
        publish(workflow_token)
    else:
        approved = step == "historical-draft"
        if approved:
            guard.require_approval()
            require(workflow_token, "Historical draft requires RELEASE_WORKFLOW_TOKEN in store-production.")
        with tempfile.TemporaryDirectory(prefix="notepads-release-") as work:
            review(mode, os.environ["PLAN_RUN"], Path(work), approved_draft=approved,
                   workflow_token=workflow_token if approved else None)


if __name__ == "__main__":
    main()
