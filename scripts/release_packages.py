"""Bind public Store binaries to the original three offline ZIPs, without installing them."""
import os
import json
import re
import subprocess
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from offline_plan import framework_graph, safe_path, sdk
from store_download import download
from store_plan import (ARCHES, ROOT, api, artifacts, evidence, exact, file_hash, identity,
                        package_identity, require, sha, source_version, verify_run)


def source(run):
    require(re.fullmatch(r"[1-9][0-9]{0,18}", run), "Enter a numeric CI run ID")
    info = api(f"runs/{run}")
    commit = info["head_sha"]
    require(re.fullmatch("[a-f0-9]{40}", commit), "Invalid source SHA")
    verify_run(info, run, commit)
    # Store certification can outlive the CI commit's time at the tip of master.
    # Read its manifest as data. Never execute scripts from the candidate.
    git = ["git", "-C", str(ROOT)]
    subprocess.run(git + ["merge-base", "--is-ancestor", commit, "HEAD"], check=True)
    manifest = subprocess.check_output(git + ["show", f"{commit}:src/Notepads.App/Package.appxmanifest"])
    return commit, source_version(ET.fromstring(manifest))


def manifest(archive, version, arch, *, store):
    app = ET.fromstring(archive.read(("" if store else f"App/{arch}/") + "AppxManifest.xml"))
    (package_identity if store else identity)(app, version, arch)
    target, = app.findall("{*}Dependencies/{*}TargetDeviceFamily")
    application, = app.findall("{*}Applications/{*}Application")
    require(target.get("Name") == "Windows.Desktop" and application.get("Executable") == "Notepads.exe",
            "Wrong device family or application")
    return app, target.attrib["MinVersion"]


def offline_files(archive, commit, version, arch):
    receipt = json.loads(archive.read("bundle.json"))
    require(receipt["Format"] == 1 and receipt["Platforms"] == [arch] and receipt["Version"] == version
            and re.fullmatch("[0-9a-f]{7,40}", receipt["Commit"]) and commit.startswith(receipt["Commit"]),
            f"Offline receipt mismatch for {arch}")
    names = [safe_path(item["Path"]) for item in receipt["Files"]] + ["bundle.json"]
    exact(archive, names)
    require(len(names) == len(set(name.casefold() for name in names)), "Duplicate offline files")
    require({"Start.cmd", "Install.ps1", "README.txt", "DevBuildTools.ps1", "OfflineDeployment.ps1",
             f"App/{arch}/Notepads.exe"}.issubset(names), "Incomplete offline installer")
    dependencies = []
    for item in receipt["Files"]:
        name = item["Path"]
        data = archive.read(name)
        require(sha(data) == item["Sha256"].lower(), f"Corrupted offline file for {arch}")
        if name.startswith("Dependencies/"):
            require(name.startswith(f"Dependencies/{arch}/") and name.endswith(".appx"), "Wrong framework layout")
            dependencies.append(data)
    return dependencies


def verify_pair(signed, offline, commit, version, arch):
    deps = offline_files(offline, commit, version, arch)
    packaged, floor = manifest(signed, version, arch, store=True)
    loose, other = manifest(offline, version, arch, store=False)
    require(floor == other, "Store and offline OS requirements differ")
    framework_graph(packaged, deps, arch)
    framework_graph(loose, deps, arch)
    # Signing and the offline broker change packaging metadata. Compare all
    # shipped Store binaries directly, including the native editor and renderer.
    require("Notepads.exe" in signed.namelist(), "No Store executable")
    for name in signed.namelist():
        if name.lower().endswith((".exe", ".dll", ".winmd", ".pri")):
            require(signed.read(name) == offline.read(f"App/{arch}/{name}"), f"Store/CI mismatch: {arch} {name}")
    return floor


def verify_bundle(path, archives, commit, version):
    def verify(file):
        sdk("signtool", "verify", "/pa", "/v", file, cwd=path.parent)
        # A locally trusted developer certificate is not a Store certificate.
        subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command",
                        "$s = Get-AuthenticodeSignature -LiteralPath $env:CHECK_PACKAGE; "
                        "if ($s.Status -ne 'Valid' -or $s.SignerCertificate.Issuer -notlike "
                        "'CN=Microsoft Marketplace CA *,*' -or !$s.TimeStamperCertificate) "
                        "{ throw 'Expected a timestamped Microsoft Store signature' }"],
                       env={"CHECK_PACKAGE": str(file), **sdk_env}, check=True)

    sdk_env = {k: v for k, v in os.environ.items() if k not in ("GH_TOKEN", "CHECK_PACKAGE")}
    verify(path)
    floors = set()
    with ZipFile(path) as bundle:
        root = ET.fromstring(bundle.read("AppxMetadata/AppxBundleManifest.xml"))
        identity(root, version)
        entries = root.findall("{*}Packages/{*}Package")
        require(len(entries) == len(ARCHES) and len({e.get("FileName") for e in entries}) == len(ARCHES),
                "Expected exactly three distinct Store packages")
        for arch in ARCHES:
            entry, = [e for e in entries if e.get("Architecture") == arch.lower()]
            require(entry.get("Type") == "application" and entry.get("Version") == version, "Wrong Store payload")
            inner = path.parent / (arch + ".msix")
            inner.write_bytes(bundle.read(entry.attrib["FileName"]))
            verify(inner)
            with ZipFile(inner) as signed, ZipFile(archives[arch]) as offline:
                floors.add(verify_pair(signed, offline, commit, version, arch))
    require(len(floors) == 1, "Mixed OS requirements")
    return floors.pop()


def prepare(run, commit, version, work):
    paths = artifacts(run, commit, work, prefix="notepads-offline-")
    records = evidence(paths["release-evidence"], run, commit)
    archives = {}
    for arch in ARCHES:
        require(records[arch]["Name"] == f"Notepads.App_{version}_{arch}_bundle_Production.msixupload"
                and records[arch]["Artifact"] == f"native-aot-{arch}", "Wrong CI evidence version or architecture")
        archives[arch] = paths["notepads-offline-" + arch]
    bundle = work / f"Notepads_{version}_x86_x64_arm64.msixbundle"
    download(version, bundle)
    floor = verify_bundle(bundle, archives, commit, version)
    verify_run(api(f"runs/{run}"), run, commit)
    files = {bundle.name: bundle}
    files.update({f"Notepads_{version}_{a.lower()}_Offline.zip": archives[a] for a in ARCHES})
    return files, {name: file_hash(path) for name, path in files.items()}, floor
