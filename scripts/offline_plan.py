"""Local GitHub-channel rehearsal. Never sign, install, upload or publish."""
import argparse
import io
import json
import os
from pathlib import Path, PureWindowsPath
import platform
import re
import subprocess
import tempfile
from urllib.parse import unquote
from xml.dom import minidom
import xml.etree.ElementTree as ET
from zipfile import ZipFile

from store_plan import ARCHES, IDENTITY, api, cached_zip, exact, file_hash, require, sha, verify_run

try:
    from ntpath import isreserved
except ImportError:  # Python 3.11 and 3.12
    def isreserved(part):
        return PureWindowsPath(part).is_reserved()

NAME = "Notepads.GitHub"
PREVIEW = "CN=Notepads Offline Preview"
ORIGIN = "https://updates.invalid/"
NS = "http://schemas.microsoft.com/appx/appinstaller/2021"
SDK = Path(os.environ.get("ProgramFiles(x86)", "")) / "Windows Kits/10/bin/10.0.26100.0"
PRI_CONFIG = """<resources targetOsVersion="10.0.0" majorVersion="1">
<index root="idx" startIndexAt="">
  <default><qualifier name="Language" value="en-US"/></default>
  <indexer-config type="folder" foldernameAsQualifier="true" filenameAsQualifier="true" qualifierDelimiter="."/>
  <indexer-config type="PRI"/>
</index></resources>"""


def sdk(tool, *args, cwd):
    machine = "arm64" if platform.machine().lower() == "arm64" else "x64"
    executable = SDK / machine / (tool + ".exe")
    require(executable.is_file(), f"Missing pinned Windows SDK tool: {executable}")
    result = subprocess.run([executable, *args], cwd=cwd, capture_output=True)
    if result.returncode:
        output = result.stdout + result.stderr
        raise ValueError(output.decode("utf-16le" if b"\0" in output else "utf8", errors="replace")[-2000:])


def resource_map(pri, name, work):
    dump = work / (name + ".xml")
    sdk("makepri", "dump", "/if", pri, "/dt", "detailed", "/of", dump, cwd=work)
    primary, = ET.parse(dump).findall(".//ResourceMap")
    require(primary.get("primary") == "true", "Expected a single primary PRI map")
    require(primary.get("name") == name, "Unexpected resource map name")
    # MakePri may renumber internal indices and recalculate its checksum.
    primary.find("VersionInfo").attrib.pop("checksum", None)
    for element in primary.iter():
        element.attrib.pop("index", None)
    require(primary.get("uniqueName") == f"ms-appx://{name}/", "Unexpected PRI origin")
    primary.set("name", "app")
    primary.set("uniqueName", "ms-appx:///")
    for resource in primary.iter("NamedResource"):
        uri = resource.get("uri", "")
        require(uri.startswith(f"ms-resource://{name}/"), "Unexpected resource URI")
        resource.set("uri", uri.removeprefix(f"ms-resource://{name}/"))
    return ET.tostring(primary)


def reindex(layout, work):
    source = work / "idx/resources.pri"
    source.parent.mkdir()
    output = layout / "resources.pri"
    output.rename(source)
    (work / "config.xml").write_text(PRI_CONFIG, encoding="utf8")
    sdk("makepri", "new", "/pr", work, "/cf", "config.xml", "/in", NAME, "/of", output, cwd=work)
    require(resource_map(source, IDENTITY["Name"], work) == resource_map(output, NAME, work),
            "Resource candidates changed during reindexing")


def version_quad(value, *, release=False):
    require(isinstance(value, str) and re.fullmatch(r"[0-9]{1,5}(\.[0-9]{1,5}){3}", value), "Invalid version")
    parts = tuple(map(int, value.split(".")))
    require(max(parts) <= 65535 and value == ".".join(map(str, parts)), "Invalid version")
    if release:
        require(parts[0] == 2 and parts[3] == 0, "Expected a 2.x.y.0 release")
    return parts


def check_publisher(publisher):
    # Allow non-CN leading components in a certificate subject. MakeAppx validates
    # the full distinguished name and Windows validates its signature binding.
    require(isinstance(publisher, str) and publisher == publisher.strip()
            and re.fullmatch(r"[A-Za-z0-9.]+=[ -~]+", publisher)
            and publisher.casefold() != IDENTITY["Publisher"].casefold(),
            "Provide an ASCII GitHub-channel publisher, never the Store identity")


def rewrite_manifest(data, version, arch, publisher):
    check_publisher(publisher)
    doc = minidom.parseString(data)

    def one(tag):
        node, = doc.getElementsByTagNameNS("*", tag)
        return node

    identity = one("Identity")
    require(all(identity.getAttribute(key) == value for key, value in IDENTITY.items())
            and identity.getAttribute("ProcessorArchitecture").lower() == arch.lower()
            and identity.getAttribute("Version") == version, "Unexpected CI identity")
    target = one("TargetDeviceFamily")
    require(target.getAttribute("Name") == "Windows.Desktop" and target.getAttribute("MinVersion") == "10.0.22000.0",
            "Unexpected target platform")
    extensions = doc.getElementsByTagNameNS("*", "Extension")
    bridge, = [e for e in extensions if e.getAttribute("Category") == "windows.fullTrustProcess"]
    require(bridge.getAttribute("Executable") == "Notepads.DocumentAssets.exe" and
            any(c.getAttribute("Name") == "runFullTrust" for c in doc.getElementsByTagNameNS("*", "Capability")),
            "Missing Markdown asset bridge")
    identity.setAttribute("Name", NAME)
    identity.setAttribute("Publisher", publisher)
    # Desktop-only channel. Do not retain the Store product GUID.
    for phone in doc.getElementsByTagNameNS("*", "PhoneIdentity"):
        phone.parentNode.removeChild(phone)
    display = one("Properties").getElementsByTagNameNS("*", "DisplayName")[0]
    display.firstChild.data = "Notepads (GitHub)"
    one("VisualElements").setAttribute("DisplayName", "Notepads (GitHub)")
    one("DefaultTile").setAttribute("ShortName", "Notepads GH")
    one("ExecutionAlias").setAttribute("Alias", "Notepads-GitHub.exe")
    one("Protocol").setAttribute("Name", "notepads-github")
    return doc.toxml(encoding="utf-8")


def safe_path(name):
    path = PureWindowsPath(name)
    require(not path.anchor and "\\" not in name and not re.search(r'[<>:"|?*\x00-\x1f]', name)
            and all(part and not part.endswith((".", " ")) and not isreserved(part)
                    for part in name.split("/")), f"Unsafe artifact entry: {name}")
    return name


def layout_key(name):
    # Windows may merge parent directory spellings while exporting a CI ZIP.
    # Keep leaf names exact, including the case of literal percent escapes.
    parent, _, leaf = name.rpartition("/")
    return parent.casefold(), leaf


def physical_names(entries, block_names):
    # Older CI ZIPs contain escaped MSIX entries. Newer ones already use the
    # block map names. An escaped source may displace a whole chain of literals.
    paths = {name: name for name in entries}
    sources = {layout_key(name): name for name in paths}
    declared = {layout_key(name) for name in block_names}
    require(len(declared) == len(block_names), "Aliased block map entries")
    targets = set()
    for key in sources.keys() - declared:
        name = sources[key]
        if "%" not in name:
            continue
        while name is not None:
            decoded = unquote(name, errors="strict")
            require(decoded != name and decoded.count("/") == name.count("/")
                    and layout_key(decoded) in declared and decoded not in targets, f"Invalid MSIX name: {name}")
            paths[name] = safe_path(decoded)
            targets.add(decoded)
            name = sources.get(layout_key(decoded))
    require(len({name.casefold() for name in paths.values()}) == len(paths), "Conflicting MSIX paths")
    return paths


def verify_layout_paths(layout, physical):
    # The offline exporter adds only the desktop bridge to the Store payload.
    actual = {p.relative_to(layout).as_posix() for p in layout.rglob("*") if p.is_file()}
    expected = physical | {"Notepads.DocumentAssets.exe"}
    require(len(actual) == len(expected) and {layout_key(p) for p in actual} == {layout_key(p) for p in expected},
            f"Original MSIX inventory differs: {actual ^ expected}")


def read_layout(archive, commit, arch, layout, publisher):
    with ZipFile(archive) as z:
        receipt = json.loads(z.read("bundle.json"))
        version = receipt["Version"]
        require(receipt["Format"] == 1 and receipt["Platforms"] == [arch]
                and re.fullmatch("[0-9a-f]{7,40}", receipt["Commit"]) and commit.startswith(receipt["Commit"]), "Wrong CI receipt")
        version_quad(version, release=True)
        names = [safe_path(f["Path"]) for f in receipt["Files"]] + ["bundle.json"]
        require(len(set(n.casefold() for n in names)) == len(names), "Aliased artifact entries")
        exact(z, names)
        block = ET.fromstring(z.read(f"App/{arch}/AppxBlockMap.xml"))
        physical = {n.get("Name").replace("\\", "/") for n in block.findall("{*}File")}
        prefix = f"App/{arch}/"
        paths = physical_names((name[len(prefix):] for name in names if name.startswith(prefix)), physical)
        deps = []
        for entry in receipt["Files"]:
            name = entry["Path"]
            data = z.read(name)
            require(sha(data) == entry["Sha256"].lower(), f"Damaged file: {name}")
            # Each CI ZIP stores its entire graph under the consuming architecture.
            # The plan groups the verified outputs by the actual framework identity.
            if name.startswith(f"Dependencies/{arch}/"):
                require(name.endswith(".appx"), "Unexpected framework type")
                deps.append(data)
            elif name.startswith(prefix):
                rel = name[len(prefix):]
                if rel in ("AppxBlockMap.xml", "[Content_Types].xml"):
                    continue
                require(rel.lower() != "appxsignature.p7x", "Expected unsigned CI layout")
                path = layout / paths[rel]
                require(not path.exists(), f"Conflicting MSIX paths: {rel}")
                path.parent.mkdir(exist_ok=True, parents=True)
                path.write_bytes(data)
            else:
                require(name in {"Install.ps1", "OfflineDeployment.ps1", "DevBuildTools.ps1", "Start.cmd",
                                 "LICENSE.txt", "README.txt"}, f"Unexpected offline ZIP entry: {name}")
    verify_layout_paths(layout, physical)
    for exe in ("Notepads.exe", "Notepads.DocumentAssets.exe"):
        require((layout / exe).is_file(), f"Missing {exe}")
    if publisher != PREVIEW:
        # Pre-channel CI binaries still open Store URIs. Changing only the manifest
        # breaks new windows and tab transfers in these builds.
        binary = (layout / "Notepads.exe").read_bytes()
        for marker in (NAME, "notepads-github"):
            require(marker.encode("utf-16le") in binary, "CI app predates GitHub activation support")
    path = layout / "AppxManifest.xml"
    path.write_bytes(rewrite_manifest(path.read_bytes(), version, arch, publisher))
    app = ET.parse(path).getroot()
    for element in app.iter():
        for key, value in element.attrib.items():
            if key.endswith("}ShellNewFileName"):
                require((layout / safe_path(value.replace("\\", "/"))).is_file(), "Missing ShellNew template")
    return version, app, deps


def framework_graph(app, packages, arch):
    available = {}
    for data in packages:
        with ZipFile(io.BytesIO(data)) as package:
            require("AppxSignature.p7x" in package.namelist() and package.getinfo("AppxSignature.p7x").file_size,
                    "Missing framework signature")
            manifest = ET.fromstring(package.read("AppxManifest.xml"))
        identity = dict(manifest.find("{*}Identity").attrib)
        identity.setdefault("ProcessorArchitecture", "neutral")
        name = identity["Name"]
        require(name not in available and re.fullmatch("[A-Za-z0-9.-]+", name)
                and not identity.get("ResourceId") and identity["ProcessorArchitecture"].lower() in (arch.lower(), "neutral")
                and manifest.findtext("{*}Properties/{*}Framework", "").strip().lower() in ("true", "1"),
                "Unexpected or duplicate framework")
        available[name] = (identity, manifest, data)
    ordered = {}
    pending = set()

    def visit(parent):
        for edge in parent.findall("{*}Dependencies/{*}PackageDependency"):
            name = edge.get("Name")
            require(name in available and name not in pending, f"Missing or cyclic dependency: {name}")
            identity, manifest, data = available[name]
            require(identity["Publisher"] == edge.get("Publisher")
                    and tuple(map(int, identity["Version"].split("."))) >= tuple(map(int, edge.get("MinVersion").split("."))),
                    f"Framework identity mismatch: {name}")
            if name not in ordered:
                pending.add(name)
                visit(manifest)
                pending.remove(name)
                ordered[name] = (identity, data)
    visit(app)
    require(ordered.keys() == available.keys() and ordered, "Unexpected dependency set")
    return ordered.values()


def update_xml(version, bundle, frameworks, publisher, origin=ORIGIN):
    check_publisher(publisher)
    version_quad(version, release=True)
    root = ET.Element("AppInstaller", xmlns=NS, Version=version, Uri=origin + "Notepads.appinstaller")
    base = origin + version + "/"
    ET.SubElement(root, "MainBundle", Name=NAME, Publisher=publisher, Version=version, Uri=base + bundle)
    deps = ET.SubElement(root, "Dependencies")
    for path, identity in frameworks.items():
        ET.SubElement(deps, "Package", **{k: identity[k] for k in ("Name", "Publisher", "Version", "ProcessorArchitecture")},
                      Uri=base + path)
    settings = ET.SubElement(root, "UpdateSettings")
    ET.SubElement(settings, "OnLaunch", HoursBetweenUpdateChecks="24", ShowPrompt="false", UpdateBlocksActivation="false")
    ET.SubElement(settings, "AutomaticBackgroundTask")
    for node in root.iter():
        if "Uri" in node.attrib:
            require(1 <= len(node.attrib["Uri"]) <= 2084, f"App Installer URI too long for {node.tag}")
        require(all(re.fullmatch(r"[ -~]+", value) for value in node.attrib.values()),
                f"App Installer requires printable ASCII in {node.tag}")
    ET.indent(root)
    return ET.tostring(root, encoding="utf-8", xml_declaration=True)


def build(paths, commit, output, work, publisher):
    inner = work / "inner"
    inner.mkdir()
    frameworks = {}
    dependencies = {}
    hashes = {}
    version = None
    for arch in ARCHES:
        folder = work / arch
        layout = folder / "layout"
        current, app, packages = read_layout(paths[arch], commit, arch, layout, publisher)
        require(version in (None, current), "Mixed package versions")
        version = current
        dependencies[arch.lower()] = []
        for identity, data in framework_graph(app, packages, arch):
            path = f"Dependencies/{identity['ProcessorArchitecture'].lower()}/{identity['Name']}.appx"
            dependencies[arch.lower()].append(path)
            if path in frameworks:
                require(file_hash(output / path) == sha(data), "Conflicting framework bytes")
                continue
            frameworks[path] = identity
            (output / path).parent.mkdir(exist_ok=True, parents=True)
            (output / path).write_bytes(data)
        reindex(layout, folder)
        msix = inner / f"{NAME}_{arch}.msix"
        sdk("makeappx", "pack", "/d", layout, "/p", msix, cwd=folder)
        with ZipFile(msix) as packed:
            block = ET.fromstring(packed.read("AppxBlockMap.xml"))
            mapped = {n.get("Name").replace("\\", "/") for n in block.findall("{*}File")}
            expected = {p.relative_to(layout).as_posix() for p in layout.rglob("*") if p.is_file()}
            require(expected == mapped, f"Repackaging changed physical file names: {expected ^ mapped}")
        hashes[msix.name] = file_hash(msix)
        print(f"PASS {arch} resources, identity, framework graph and MSIX", flush=True)
    bundle = output / f"{NAME}_{version}_unsigned.msixbundle"
    sdk("makeappx", "bundle", "/d", inner, "/p", bundle, "/bv", version, cwd=work)
    with ZipFile(bundle) as z:
        root = ET.fromstring(z.read("AppxMetadata/AppxBundleManifest.xml"))
        identity = root.find("{*}Identity")
        require(identity.get("Name") == NAME and identity.get("Version") == version
                and identity.get("Publisher") == publisher, "Unexpected bundle identity")
        entries = root.findall("{*}Packages/{*}Package")
        require(len(entries) == 3 and {n.get("FileName") for n in entries} == set(hashes)
                and {n.get("Architecture").lower() for n in entries} == {a.lower() for a in ARCHES},
                "Invalid bundle architecture set")
        for entry in entries:
            name = entry.get("FileName")
            require(entry.get("Type") == "application" and entry.get("Version") == version
                    and sha(z.read(name)) == hashes[name], f"Bundle changed {name}")
    (output / "Notepads.appinstaller.preview.xml").write_bytes(update_xml(version, bundle.name, frameworks, publisher))
    return {"commit": commit, "version": version, "signed": False, "bundle": bundle.name, "publisher": publisher,
            "inner": hashes, "dependencies": dependencies,
            "files": {k: file_hash(output / k) for k in [bundle.name, *frameworks]}}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run", required=True)
    parser.add_argument("--sha", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--publisher", default=PREVIEW, help="Subject of the dedicated signing certificate")
    args = parser.parse_args()
    check_publisher(args.publisher)
    run, commit = args.run, args.sha
    require(re.fullmatch("[1-9][0-9]{0,18}", run) and re.fullmatch("[a-f0-9]{40}", commit), "Invalid CI inputs")
    output = args.output.resolve()
    require(not output.exists(), "Choose a new output directory")
    verify_run(api(f"runs/{run}"), run, commit)
    catalog = api(f"runs/{run}/artifacts?per_page=100")
    require(catalog["total_count"] == len(catalog["artifacts"]), "Incomplete CI catalog")
    cache = Path(__file__).resolve().parents[1] / "artifacts/offline-input"
    paths = {}
    for arch in ARCHES:
        name = "notepads-offline-" + arch
        item, = [i for i in catalog["artifacts"] if i["name"] == name]
        require(not item["expired"] and item["workflow_run"]["head_sha"] == commit
                and str(item["workflow_run"]["id"]) == run, f"Unbound {name}")
        paths[arch] = cached_zip(cache, run, name, item)
    output.parent.mkdir(exist_ok=True, parents=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as stage, tempfile.TemporaryDirectory() as work:
        payload = Path(stage) / "preview"
        payload.mkdir()
        result = build(paths, commit, payload, Path(work), args.publisher)
        result.update(run=run, inputs={a: file_hash(p) for a, p in paths.items()})
        (payload / "plan.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
        # GitHub reruns retain the run ID and SHA. Check the attempt again
        # after downloading and packing, before exposing a completed plan.
        verify_run(api(f"runs/{run}"), run, commit)
        payload.rename(output)
    print(f"PASS {result['version']} unsigned preview only at {output}")


if __name__ == "__main__":
    main()
