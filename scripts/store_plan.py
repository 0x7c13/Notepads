"""Read-only Store plan. Optional WACK installs a test copy only on a disposable runner."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import platform
import re
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile, ZipInfo

ROOT = Path(__file__).resolve().parents[1]
REPO = "0x7c13/Notepads"
ARCHES = ("x86", "x64", "ARM64")
PDBS = {"Notepads.pdb", "WinUIEditor.pdb", "Notepads.Markdown.pdb"}
IDENTITY = {"Name": "19282JackieLiu.Notepads-Beta", "Publisher": "CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804"}
# Only plan plumbing can differ from the successful CI source for this rehearsal.
PLAN_FILES = {
    "scripts/Test-StoreWack.ps1", "scripts/store_audit.py", "scripts/store_upload.py",
    ".github/tests/test_store_upload.py", "scripts/store_manual.py", ".github/tests/test_store_manual.py",
    ".github/store-plan.json", ".github/workflows/store-release.yml", "scripts/store_plan.py",
    ".github/tests/test_store_plan.py", ".github/tests/test_store_packages.py",
    ".github/workflows/store-screenshots.yml",
    ".github/workflows/store-verify.yml", "scripts/store_packages.py",
}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def file_hash(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def request():
    if os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch":
        run, commit = os.environ.get("PLAN_RUN"), os.environ.get("PLAN_SHA")
    else:
        spec = json.loads((ROOT / ".github/store-plan.json").read_text(encoding="utf-8"))
        require(isinstance(spec, dict), "Expected a Store plan request object")
        run, commit = spec.get("ci_run_id"), spec.get("ci_sha")
    require(isinstance(run, str) and re.fullmatch(r"[1-9][0-9]{0,18}", run)
            and isinstance(commit, str) and re.fullmatch("[a-f0-9]{40}", commit),
            "Expected numeric CI run ID and full lowercase source SHA")
    return run, commit


def api(path, output=None):
    cmd = ["gh", "api", "--method", "GET", f"repos/{REPO}/actions/{path}"]
    if output is None:
        return json.loads(subprocess.check_output(cmd))
    subprocess.run(cmd, check=True, stdout=output)


def verify_run(info, run, commit):
    require(str(info["id"]) == run and info["run_attempt"] == 1 and info["path"] == ".github/workflows/ci.yml"
            and info["repository"]["full_name"] == info["head_repository"]["full_name"] == REPO
            and info["event"] == "push" and info["head_branch"] == "master" and info["head_sha"] == commit
            and info["status"] == "completed" and info["conclusion"] == "success",
            "Expected a successful, first-attempt master push CI on the specified source")


def verify_source(commit):
    git = ["git", "-C", str(ROOT)]
    subprocess.run(git + ["merge-base", "--is-ancestor", commit, "HEAD"], check=True)
    diff = subprocess.check_output(git + ["diff", "--no-renames", "--name-only", "-z", commit, "HEAD"])
    changed = set(diff.decode().split("\0")) - {""}
    # Check both the index and the working tree, including new source files.
    local = set()
    for command in (["diff", "--no-renames", "--name-only", "-z", "HEAD"],
                    ["ls-files", "--others", "--exclude-standard", "-z"]):
        dirty = subprocess.check_output(git + command)
        local.update(filter(None, dirty.decode().split("\0")))
    require((changed | local) <= PLAN_FILES, "CI source differs outside the plan and Store checks")
    head = subprocess.check_output(git + ["rev-parse", "HEAD"], text=True).strip()
    return head, bool(local)


def cached_zip(cache, run, name, item):
    def valid(path):
        return (path.is_file() and path.stat().st_size == item["size_in_bytes"]
                and "sha256:" + file_hash(path) == item["digest"])

    artifact_id = item["id"]
    require(type(artifact_id) is int and artifact_id > 0, "Invalid artifact ID")
    digest = item.get("digest")
    require(isinstance(digest, str) and re.fullmatch("sha256:[0-9a-f]{64}", digest),
            f"Missing or invalid artifact SHA-256: {name}")
    path = cache / run / f"{name}-{artifact_id}.zip"
    if valid(path):
        return path
    # Older caches stored unqualified names. Only reuse an exact digest match.
    legacy = cache / (name + ".zip")
    if valid(legacy):
        return legacy
    path.parent.mkdir(parents=True, exist_ok=True)
    # Download beside the destination. A failed GET never leaves a partial cache hit.
    with tempfile.TemporaryDirectory(dir=path.parent) as temp:
        pending = Path(temp) / "download.zip"
        with pending.open("xb") as output:
            api(f"artifacts/{artifact_id}/zip", output)
        require(valid(pending), f"Artifact digest mismatch: {name}")
        pending.replace(path)
    return path


def artifacts(run, commit, cache):
    verify_run(api(f"runs/{run}"), run, commit)
    items = api(f"runs/{run}/artifacts?per_page=100")
    require(items["total_count"] == len(items["artifacts"]), "Artifact catalog incomplete")
    result = {}
    for name in ["release-evidence"] + [f"native-aot-{a}" for a in ARCHES]:
        matches = [it for it in items["artifacts"] if it["name"] == name]
        require(len(matches) == 1, f"Expected exactly one artifact: {name}")
        item = matches[0]
        require(not item["expired"] and item["workflow_run"]["head_sha"] == commit
                and str(item["workflow_run"]["id"]) == run, f"Expired or unbound artifact: {name}")
        result[name] = cached_zip(cache, run, name, item)
        print(f"Verified {name} artifact {item['id']}", flush=True)
    return result


def evidence(path, run, commit):
    with ZipFile(path) as z:
        require(z.namelist() == ["release-evidence.json"], "Unexpected evidence archive")
        doc = json.loads(z.read("release-evidence.json"))
    require(doc["FormatVersion"] == 1 and doc["Workflow"] == "CI" and doc["Commit"] == commit
            and doc["RunId"] == run and doc["RunAttempt"] == "1"
            and doc["RunUrl"] == f"https://github.com/{REPO}/actions/runs/{run}"
            and doc["Checks"] == dict.fromkeys(("Managed", "Native", "Packages", "UI"), "success"),
            "CI evidence mismatch")
    packages = doc["Packages"]
    require(len(packages) == 3 and {p["Platform"] for p in packages} == set(ARCHES), "Invalid CI matrix")
    return {p["Platform"]: p for p in packages}


def exact(z, names):
    require(sorted(z.namelist()) == sorted(names), "Unexpected, missing or duplicated ZIP member")


def verify_symbols(data, record):
    require(sha(data) == record["Sha256"].lower(), "Symbol archive digest mismatch")
    pdbs = record["Pdbs"]
    require(len(pdbs) == 3 and {p["Name"] for p in pdbs} == PDBS, "Missing or duplicate PDB evidence")
    with ZipFile(io.BytesIO(data)) as z:
        exact(z, PDBS)
        for p in pdbs:
            name = p["Name"]
            require(p["FileName"] == name and z.getinfo(name).file_size == p["Length"] > 0,
                    "Unexpected PDB name or size")
            with z.open(name) as stream:
                require(hashlib.file_digest(stream, "sha256").hexdigest() == p["Sha256"].lower(),
                        "PDB digest mismatch")


def identity(root, version, arch=None):
    node = root.find("{*}Identity")
    attrs = {**IDENTITY, "Version": version}
    if arch:
        attrs["ProcessorArchitecture"] = arch.lower()
    require(node is not None and all(node.get(k) == v for k, v in attrs.items()), "Wrong package identity")


def package_identity(root, version, arch=None):
    identity(root, version, arch)
    # Partner Center Product identity is independent of localized author credits.
    require(root.findtext("{*}Properties/{*}PublisherDisplayName") == "Jackie Liu",
            "PublisherDisplayName must match the Store product identity")


def inspect_bundle(z, version, names):
    exact(z, [*names, "AppxMetadata/AppxBundleManifest.xml", "AppxBlockMap.xml", "[Content_Types].xml"])
    manifest = ET.fromstring(z.read("AppxMetadata/AppxBundleManifest.xml"))
    identity(manifest, version)
    entries = manifest.findall("{*}Packages/{*}Package")
    require(len(entries) == len(names) and {e.get("FileName") for e in entries} == set(names),
            "Wrong bundle manifest members")
    for entry in entries:
        require(entry.get("Type") == "application" and entry.get("Version") == version
                and entry.get("Architecture") == names[entry.get("FileName")].lower(), "Bundle architecture mismatch")


def unpack(artifact, record, arch, version, folder):
    # Construct every destination locally. Never expand arbitrary CI paths.
    prefix = f"Notepads.App_{version}_"
    upload = f"{prefix}{arch}_bundle_Production.msixupload"
    bundle = f"{prefix}{arch}_Production.msixbundle"
    app = f"{prefix}{arch.lower()}_Production.msix"
    symbols = f"{prefix}{arch.lower()}_Production.appxsym"
    require(record["Name"] == upload and record["Artifact"] == "native-aot-" + arch, "Wrong CI package")
    with ZipFile(artifact) as z:
        uploads = [n for n in z.namelist() if n.lower().endswith((".msixupload", ".appxupload"))]
        require(len(uploads) == 1, f"Expected exactly one {arch} upload package")
        path = uploads[0]
        require(re.fullmatch(fr"ci/{arch}/[a-f0-9]{{32}}/packages/{re.escape(upload)}", path), "Wrong upload path")
        data = z.read(path)
    require(sha(data) == record["Sha256"].lower(), "Upload digest mismatch")
    with ZipFile(io.BytesIO(data)) as z:
        exact(z, [bundle, symbols])
        symbol_record, = record["Symbols"]
        require(symbol_record["Name"] == symbols, "Symbol name mismatch")
        symbol_bytes = z.read(symbols)
        verify_symbols(symbol_bytes, symbol_record)
        with ZipFile(io.BytesIO(z.read(bundle))) as b:
            inspect_bundle(b, version, {app: arch})
            payload = b.read(app)
    with ZipFile(io.BytesIO(payload)) as z:
        members = [n.casefold() for n in z.namelist()]
        require("AppxManifest.xml" in z.namelist() and members.count("appxmanifest.xml") == 1
                and "appxsignature.p7x" not in members,
                "Invalid inner MSIX")
        root = ET.fromstring(z.read("AppxManifest.xml"))
        package_identity(root, version, arch)
        application, = root.findall("{*}Applications/{*}Application")
        require(application.get("Executable") == "Notepads.exe", "Unexpected app")
        family, = root.findall("{*}Dependencies/{*}TargetDeviceFamily")
        require(family.get("Name") == "Windows.Desktop" and family.get("MinVersion") == "10.0.22000.0",
                "Unexpected target device family or OS floor")
    (folder / app).write_bytes(payload)
    return app, sha(payload), symbols, symbol_bytes


def build(paths, records, work, version):
    inner = work / "inner"
    inner.mkdir()
    names, hashes, symbols = {}, {}, {}
    for arch in ARCHES:
        app, digest, name, data = unpack(paths["native-aot-" + arch], records[arch], arch, version, inner)
        names[app], hashes[app], symbols[name] = arch, digest, data
        print(f"PASS {arch} MSIX {digest} and three PDBs", flush=True)

    sdk = Path(os.environ["ProgramFiles(x86)"]) / "Windows Kits/10/bin/10.0.26100.0"
    machine = "arm64" if platform.machine().lower() == "arm64" else "x64"
    makeappx = sdk / machine / "makeappx.exe"
    require(makeappx.is_file(), f"Install Windows SDK 10.0.26100.0. Missing {makeappx}")
    bundle = work / f"Notepads.App_{version}_x86_x64_arm64_Production.msixbundle"
    subprocess.run([makeappx, "bundle", "/d", inner, "/p", bundle, "/bv", version], check=True)
    candidate = bundle.with_suffix(".msixupload")
    with ZipFile(candidate, "x") as result:
        for name, data in [(bundle.name, bundle.read_bytes()), *symbols.items()]:
            result.writestr(ZipInfo(name), data)

    with ZipFile(candidate) as result:
        exact(result, [bundle.name, *symbols])
        for name, data in symbols.items():
            require(result.read(name) == data, "Symbol archive changed")
        with ZipFile(io.BytesIO(result.read(bundle.name))) as merged:
            inspect_bundle(merged, version, names)
            for name, expected in hashes.items():
                require(sha(merged.read(name)) == expected, "Repacked MSIX changed")
    # Reuse the same Native AOT and dependency checks as the production matrix.
    subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command",
                    "& ./scripts/Test-AppPackage.ps1 -Path $env:PLAN_PACKAGE "
                    "-ExpectedArchitectures @('x86','x64','ARM64') -ExpectedVersion $env:PLAN_VERSION"],
                   cwd=ROOT, env={**os.environ, "PLAN_PACKAGE": str(candidate), "PLAN_VERSION": version},
                   check=True)
    # MakeAppx can vary the outer archive between runs. Also report the
    # unchanged payload digests so plans can be compared without retaining a package.
    return candidate, {arch: hashes[name] for name, arch in names.items()}


def source_version(source):
    node = source.find("{*}Identity")
    version = node.get("Version", "") if node is not None else ""
    require(re.fullmatch(r"2\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.0", version)
            and max(map(int, version.split("."))) <= 65535,
            "Expected a four-part Store V2 version ending in .0")
    package_identity(source, version)
    return version


def wack(candidate, artifact):
    require(os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted" and
            os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch", "WACK needs a disposable runner")
    frameworks = candidate.parent / "frameworks"
    frameworks.mkdir()
    with ZipFile(artifact) as z:
        for name in ("Microsoft.Services.Store.Engagement.x64.10.0.appx", "Microsoft.UI.Xaml.2.8.appx",
                     "Microsoft.VCLibs.x64.14.00.appx"):
            entry, = [n for n in z.namelist() if n.endswith("/packages/Dependencies/x64/" + name)]
            (frameworks / name).write_bytes(z.read(entry))
    subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-File", "scripts/Test-StoreWack.ps1",
                    "-Bundle", candidate.with_suffix(".msixbundle"), "-Frameworks", frameworks],
                   cwd=ROOT, check=True, env={k: v for k, v in os.environ.items() if k != "GH_TOKEN"})


def input_digest(records):
    # Bind the approved plan to all three uploads (including their symbol archives).
    return sha("".join(records[a]["Sha256"].lower() for a in ARCHES).encode())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, help="CI ZIP cache outside the source tree. Digests are always verified.")
    parser.add_argument("--wack", action="store_true", help="Test a signed copy on a hosted Windows runner")
    args = parser.parse_args()
    run, commit = request()
    head, dirty = verify_source(commit)
    source = ET.parse(ROOT / "src/Notepads.App/Package.appxmanifest").getroot()
    version = source_version(source)
    with tempfile.TemporaryDirectory(prefix="notepads-plan-") as temp:
        work = Path(temp)
        paths = artifacts(run, commit, args.cache or work)
        records = evidence(paths["release-evidence"], run, commit)
        candidate, msix_hashes = build(paths, records, work, version)
        verify_run(api(f"runs/{run}"), run, commit)
        summary = [
            f"## Notepads {version} | Store plan only",
            f"- [CI run {run}](https://github.com/{REPO}/actions/runs/{run}), attempt 1, source {commit}",
            f"- Plan commit {head}" + (" with local Store plan changes" if dirty else ""),
            "- Three unchanged MSIX packages, three symbol archives and nine verified PDBs.",
            "- Windows.Desktop minimum 10.0.22000.0. No Store connection or publication.",
            f"- Temporary .msixupload ({candidate.stat().st_size} bytes), this run only. SHA-256 {file_hash(candidate)}",
            "", "| Architecture | Source .msixupload SHA-256 | Preserved MSIX SHA-256 |", "| --- | --- | --- |",
            *[f"| {a} | {records[a]['Sha256']} | {msix_hashes[a]} |" for a in ARCHES],
        ]
        if os.environ.get("PLAN_MODE") in ("upload-draft-60", "replace-draft-60"):
            require(candidate.name == "Notepads.App_2.0.0.0_x86_x64_arm64_Production.msixupload",
                    "Draft 60 only accepts 2.0.0.0")
            action = "Replace pending" if os.environ["PLAN_MODE"] == "replace-draft-60" else "Add"
            summary += ["", f"**Approval requested for draft 60 only.** {action} V2, keep 1.5.6.0 and four screenshots.",
                        "The upload job verifies these inputs again. No submission or publication."]
        if os.environ.get("PLAN_MODE") == "manual-draft-60":
            summary += ["", "**Approval requested for draft 60 publication mode only.** Immediate to Manual.",
                        "No package upload, certification request or publication."]
        if args.wack:
            wack(candidate, paths["native-aot-x64"])
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            print("inputs_sha256=" + input_digest(records), file=output)
    report = "\n".join(summary) + "\n"
    print(report)
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as out:
            out.write(report)


if __name__ == "__main__":
    main()
