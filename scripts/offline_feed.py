"""Stage local App Installer files from an externally signed offline plan. No publishing."""
import argparse
import io
import json
from pathlib import Path
import re
import shutil
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile

from offline_plan import ARCHES, NAME, NS, PREVIEW, check_publisher, framework_graph, sdk, update_xml, version_quad
from store_plan import file_hash, require, sha


def check_origin(origin):
    match = re.fullmatch(r"https://([a-zA-Z0-9.-]+)(?:/[a-zA-Z0-9_-]+)*/", origin)
    require(match, "Expected a stable HTTPS base URL ending in /")
    host = match[1].lower()
    require("." in host and len(host) <= 253 and not host.endswith((".invalid", ".localhost"))
            and not re.fullmatch(r"[0-9]+|0x[0-9a-f]+", host.rsplit(".", 1)[-1])
            and all(1 <= len(label) <= 63 and not label.startswith("-") and not label.endswith("-")
                    for label in host.split(".")), "Invalid update hostname")


def check_previous(previous, origin, version, publisher):
    root = ET.parse(previous).getroot()
    require(root.tag == f"{{{NS}}}AppInstaller" and root.get("Uri") == origin + "Notepads.appinstaller",
            "The previous stable update URL or schema changed")
    old, = root.findall(f"{{{NS}}}MainBundle")
    require(old.get("Publisher") == publisher and old.get("Name") == NAME,
            "Publisher or package identity changed")
    current = version_quad(version, release=True)
    for item in (old, root):
        require(version_quad(item.get("Version")) < current,
                "The new version must be higher than the previous release")


def verify_signature(path, timestamp=False):
    # SignTool checks the Windows trust chain. A warning (including /tw) is not success.
    sdk("signtool", "verify", "/pa", "/all", *(["/tw"] if timestamp else []), path, cwd=path.parent)


def verify_bundle(path, plan):
    version = plan["version"]
    publisher = plan["publisher"]
    result = {}
    targets = {a.lower(): f"{NAME}_{a}.msix" for a in ARCHES}
    with ZipFile(path) as z:
        require("AppxSignature.p7x" in z.namelist(), "Bundle has no signature")
        root = ET.fromstring(z.read("AppxMetadata/AppxBundleManifest.xml"))
        identity, = root.findall("{*}Identity")
        require(identity.get("Name") == NAME and identity.get("Publisher") == publisher
                and identity.get("Version") == version, "Signed bundle identity differs from the plan")
        for entry in root.findall("{*}Packages/{*}Package"):
            arch = entry.get("Architecture", "").lower()
            name = entry.get("FileName")
            require(arch in targets and arch not in result and entry.get("Type") == "application"
                    and entry.get("Version") == version and name == targets[arch], "Unexpected application package")
            data = z.read(name)
            require(sha(data) == plan["inner"][name], f"Signed payload differs from the plan: {name}")
            with ZipFile(io.BytesIO(data)) as inner:
                result[arch] = ET.fromstring(inner.read("AppxManifest.xml"))
    require(result.keys() == targets.keys(), "Incomplete architecture set")
    return result


def stage(plan_dir, signed, origin, output, *, previous=None, initial=False):
    check_origin(origin)
    plan = json.loads((plan_dir / "plan.json").read_text(encoding="utf8"))
    publisher, version = plan["publisher"], plan["version"]
    check_publisher(publisher)
    require(publisher.casefold() != PREVIEW.casefold(), "A preview cannot become a live update source")
    version_quad(version, release=True)
    require(initial != (previous is not None), "Specify the previous descriptor or explicitly initialize the feed")
    if previous is not None:
        check_previous(previous, origin, version, publisher)
    payload = output / version
    payload.mkdir()
    bundle = payload / f"{NAME}_{version}.msixbundle"
    shutil.copyfile(signed, bundle)
    verify_signature(bundle, timestamp=True)
    apps = verify_bundle(bundle, plan)
    packages = {}
    for path, digest in plan["files"].items():
        if path == plan["bundle"]:
            continue
        require(re.fullmatch(r"Dependencies/(x86|x64|arm64|neutral)/[a-zA-Z0-9.-]+\.appx", path),
                "Unexpected framework path")
        target = payload / path
        target.parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(plan_dir / path, target)
        require(file_hash(target) == digest, f"Framework changed: {path}")
        verify_signature(target)
        packages[path] = target.read_bytes()
    frameworks = {}
    dependencies = plan.get("dependencies")
    require(isinstance(dependencies, dict) and dependencies.keys() == apps.keys(),
            "Missing architecture dependency lists. Regenerate the offline plan")
    for arch, app in apps.items():
        paths = dependencies[arch]
        require(isinstance(paths, list) and all(isinstance(p, str) and p in packages for p in paths),
                f"Invalid dependency list for {arch}")
        relevant = [packages[p] for p in paths]
        for identity, data in framework_graph(app, relevant, arch):
            key = f"Dependencies/{identity['ProcessorArchitecture'].lower()}/{identity['Name']}.appx"
            require(packages.get(key) == data, "Dependency path mismatch")
            frameworks[key] = identity
    require(frameworks.keys() == packages.keys(), "Unexpected framework files")
    (output / "Notepads.appinstaller").write_bytes(update_xml(version, bundle.name, frameworks, publisher, origin))
    digest = file_hash(bundle)
    # Private build evidence outside the directory containing hosted payloads.
    receipt = {"version": version, "publisher": publisher, "name": NAME, "bundle": bundle.name,
               "dependencies": dependencies,
               "files": {bundle.name: digest, **{p: sha(data) for p, data in packages.items()}}}
    (output / "installer-input.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
    return digest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--plan", type=Path, required=True)
    parser.add_argument("--signed-bundle", type=Path, required=True)
    parser.add_argument("--origin", required=True)
    parser.add_argument("--output", type=Path, required=True)
    baseline = parser.add_mutually_exclusive_group(required=True)
    baseline.add_argument("--initial", action="store_true", help="Only for the first public GitHub channel release")
    baseline.add_argument("--previous", type=Path, help="Last published .appinstaller file")
    args = parser.parse_args()
    output = args.output.resolve()
    require(not output.exists(), "Choose a new output directory")
    output.parent.mkdir(exist_ok=True, parents=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as temp:
        folder = Path(temp) / "feed"
        folder.mkdir()
        digest = stage(args.plan.resolve(), args.signed_bundle.resolve(), args.origin, folder,
                       previous=args.previous, initial=args.initial)
        folder.rename(output)
    print(f"Verified signed bundle SHA-256 {digest}. Local files only: {output}")


if __name__ == "__main__":
    main()
