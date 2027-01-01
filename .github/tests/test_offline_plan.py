"""No installation or credentials required for GitHub channel contracts."""
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import offline_plan as plan
import offline_feed as feed


def archive(entries):
    stream = io.BytesIO()
    with ZipFile(stream, "w") as z:
        for key, value in entries.items():
            z.writestr(key, value)
    return stream.getvalue()


def framework(name, arch, requires=""):
    return archive({"AppxSignature.p7x": b"fixture", "AppxManifest.xml":
        f'<Package><Identity Name="{name}" Publisher="CN=Test" Version="1.0.0.0" ProcessorArchitecture="{arch}"/>'
        f'<Properties><Framework>true</Framework></Properties><Dependencies>{requires}</Dependencies></Package>'})


def edge(name):
    return f'<PackageDependency Name="{name}" Publisher="CN=Test" MinVersion="1.0.0.0"/>'


def ci_zip(arch, manifest):
    files = dict.fromkeys(("Install.ps1", "OfflineDeployment.ps1", "DevBuildTools.ps1", "Start.cmd",
                           "LICENSE.txt", "README.txt"), b"fixture")
    files[f"Dependencies/{arch}/0-Framework.appx"] = framework("Framework", arch.lower())
    app = {"AppxManifest.xml": manifest, "Notepads.exe": "Notepads.GitHub\0notepads-github".encode("utf-16le"),
           "resources.pri": plan.IDENTITY["Name"].encode(), "Resource/Text Document.txt": b"template"}
    block = ET.Element("BlockMap")
    for name in app:
        ET.SubElement(block, "File", Name=name.replace("/", "\\"))
    app.update({"AppxBlockMap.xml": ET.tostring(block), "[Content_Types].xml": b"<Types/>",
                "Notepads.DocumentAssets.exe": b"bridge"})
    files.update({f"App/{arch}/{name}": data for name, data in app.items()})
    receipt = {"Format": 1, "Version": "2.0.0.0", "Commit": "a"*7, "Platforms": [arch],
               "Files": [{"Path": path, "Sha256": plan.sha(data).upper()} for path, data in files.items()]}
    files["bundle.json"] = json.dumps(receipt)
    return io.BytesIO(archive(files))


class OfflinePlan(unittest.TestCase):
    def test_unsafe_names(self):
        self.assertEqual(plan.safe_path("App/x64/AppxManifest.xml"), "App/x64/AppxManifest.xml")
        for path in ("../x", "a/../b", "/root", "a//b", "AUX.txt", "c:file", "a\\b", "a./b", "a:b"):
            with self.assertRaises(ValueError, msg=path):
                plan.safe_path(path)

    def test_receipt_guard(self):
        for commit, platforms in [("bad", ["x64"]), ("abcdef1", ["ARM64"]), ("", ["x64"])]:
            receipt = {"Format": 1, "Version": "2.0.0.0", "Commit": commit, "Platforms": platforms}
            with self.assertRaisesRegex(ValueError, "Wrong CI receipt"):
                plan.read_layout(io.BytesIO(archive({"bundle.json": json.dumps(receipt)})), "abcdef1" + "1"*33,
                                 "x64", None, plan.PREVIEW)

    def test_rerun_during_packaging_discards_plan(self):
        commit = "a" * 40
        repo = {"full_name": "0x7c13/Notepads"}
        run = {"id": 12, "run_attempt": 1, "path": ".github/workflows/ci.yml",
               "repository": repo, "head_repository": repo, "event": "push",
               "head_branch": "master", "head_sha": commit, "status": "completed", "conclusion": "success"}
        artifacts = [{"name": "notepads-offline-" + arch, "expired": False, "workflow_run": run}
                     for arch in plan.ARCHES]
        with tempfile.TemporaryDirectory() as td:
            output = Path(td) / "preview"
            argv = ["offline_plan.py", "--run", "12", "--sha", commit, "--output", str(output)]
            responses = [run, {"total_count": len(artifacts), "artifacts": artifacts}, {**run, "run_attempt": 2}]
            with (patch.object(sys, "argv", argv), patch.object(plan, "api", side_effect=responses),
                  patch.object(plan, "cached_zip", return_value=Path(td) / "input.zip"),
                  patch.object(plan, "file_hash", return_value="fixture"),
                  patch.object(plan, "build", return_value={"version": "2.0.0.0"}) as build):
                with self.assertRaisesRegex(ValueError, "first-attempt"):
                    plan.main()
                build.assert_called_once()
            self.assertFalse(output.exists())

    def test_channel_manifest(self):
        # Stand in for MakePri only. Each fixture PRI stores its resource map name.
        def makepri(tool, command, *args, cwd):
            self.assertEqual(tool, "makepri")
            output = args[args.index("/of") + 1]
            if command == "new":
                self.assertEqual((cwd / "idx/resources.pri").read_text(), plan.IDENTITY["Name"])
                output.write_text(args[args.index("/in") + 1])
                return
            self.assertEqual(command, "dump")
            name = args[args.index("/if") + 1].read_text()
            output.write_text(f'<Dump><ResourceMap primary="true" name="{name}" uniqueName="ms-appx://{name}/">'
                              f'<VersionInfo checksum="{len(name)}"/><NamedResource uri="ms-resource://{name}/Title">'
                              '<Candidate>Title</Candidate></NamedResource></ResourceMap></Dump>')

        for arch in plan.ARCHES:
            source = rf"""<Package xmlns="urn:app" xmlns:u="urn:visual" xmlns:d="urn:desktop">
              <Identity Name="{plan.IDENTITY['Name']}" Publisher="{plan.IDENTITY['Publisher']}"
                        Version="2.0.0.0" ProcessorArchitecture="{arch}"/>
              <PhoneIdentity/><Properties><DisplayName>Notepads</DisplayName></Properties>
              <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.22000.0"/>
                {edge("Framework")}</Dependencies>
              <Applications><Application><u:VisualElements><u:DefaultTile/></u:VisualElements>
                <Extensions>
                  <d:Extension Category="windows.fullTrustProcess" Executable="Notepads.DocumentAssets.exe"/>
                  <u:Extension><u:ExecutionAlias Alias="Notepads.exe"/></u:Extension>
                  <u:Extension><u:Protocol Name="notepads"/></u:Extension>
                  <u:Extension><u:FileType u:ShellNewFileName="Resource\Text Document.txt"/></u:Extension>
                </Extensions>
              </Application></Applications><Capabilities><d:Capability Name="runFullTrust"/></Capabilities></Package>"""
            with tempfile.TemporaryDirectory() as td, patch.object(plan, "sdk", side_effect=makepri) as sdk:
                work = Path(td)
                layout = work / "layout"
                version, app, deps = plan.read_layout(ci_zip(arch, source.encode()), "a"*40, arch, layout, "CN=Test")
                self.assertEqual(version, "2.0.0.0")
                self.assertEqual([item["Name"] for item, _ in plan.framework_graph(app, deps, arch)], ["Framework"])
                self.assertEqual((layout / "Resource/Text Document.txt").read_bytes(), b"template")
                self.assertEqual((layout / "Notepads.DocumentAssets.exe").read_bytes(), b"bridge")
                plan.reindex(layout, work)
                self.assertEqual([call.args[1] for call in sdk.call_args_list], ["new", "dump", "dump"])
                self.assertEqual((layout / "resources.pri").read_text(), plan.NAME)
            identity = app.find("{*}Identity")
            self.assertEqual(identity.get("Name"), "Notepads.GitHub")
            self.assertEqual(identity.get("Publisher"), "CN=Test")
            self.assertEqual(identity.get("ProcessorArchitecture"), arch)
            self.assertIsNone(app.find("{*}PhoneIdentity"))
            self.assertEqual(app.findtext("{*}Properties/{*}DisplayName"), "Notepads (GitHub)")
            self.assertEqual(app.find(".//{*}VisualElements").get("DisplayName"), "Notepads (GitHub)")
            self.assertEqual(app.find(".//{*}ExecutionAlias").get("Alias"), "Notepads-GitHub.exe")
            self.assertEqual(app.find(".//{*}Protocol").get("Name"), "notepads-github")
            self.assertEqual(app.find(".//{*}Extension").get("Executable"), "Notepads.DocumentAssets.exe")

    def test_store_identity_forbidden(self):
        plan.check_publisher("O=Example, CN=Example")
        with self.assertRaises(ValueError):
            plan.check_publisher("CN=Example ")
        with self.assertRaises(ValueError):
            plan.check_publisher(plan.IDENTITY["Publisher"].lower().replace("cn=", "CN="))

    def test_framework_order(self):
        app = ET.fromstring(f"<Package><Dependencies>{edge('A')}</Dependencies></Package>")
        parent = framework("A", "x64", edge("B"))
        leaf = framework("B", "neutral")
        ordered = plan.framework_graph(app, [parent, leaf], "x64")
        self.assertEqual([i["Name"] for i, _ in ordered], ["B", "A"])
        implicit = archive({"AppxSignature.p7x": b"fixture", "AppxManifest.xml":
            '<Package><Identity Name="B" Publisher="CN=Test" Version="1.0.0.0"/>'
            '<Properties><Framework>true</Framework></Properties></Package>'})
        resolved = list(plan.framework_graph(app, [parent, implicit], "x64"))
        self.assertEqual(resolved[0][0]["ProcessorArchitecture"], "neutral")
        for deps in ([parent], [parent, framework("B", "x86")], [parent, framework("B", "x64", edge("A"))],
                     [parent, leaf, leaf], [parent, leaf, framework("other", "neutral")]):
            with self.assertRaises(ValueError):
                plan.framework_graph(app, deps, "x64")

    def test_update_policy(self):
        doc = ET.fromstring(plan.update_xml("2.0.0.0", "app.msixbundle", {}, plan.PREVIEW))
        self.assertEqual(doc.get("Uri"), "https://updates.invalid/Notepads.appinstaller")
        self.assertEqual(doc.find("{*}MainBundle").get("Name"), plan.NAME)
        self.assertIsNotNone(doc.find(".//{*}AutomaticBackgroundTask"))
        self.assertEqual(doc.find(".//{*}OnLaunch").get("UpdateBlocksActivation"), "false")
        self.assertIsNone(doc.find(".//{*}ForceUpdateFromAnyVersion"))

    def test_descriptor_limits(self):
        with self.assertRaisesRegex(ValueError, "ASCII"):
            plan.check_publisher("CN=J\u00f6rg")
        identity = {"Name": "Example", "Publisher": "CN=Example", "Version": "1.0.0.0",
                    "ProcessorArchitecture": "neutral"}
        path = "Dependencies/neutral/Example.appx"
        args = ("2.0.0.0", "app.msixbundle", {path: identity}, plan.PREVIEW)
        base = "https://example.org/"
        origin = base + "a" * (2084 - len(base + "/2.0.0.0/" + path)) + "/"
        plan.update_xml(*args, origin)
        with self.assertRaisesRegex(ValueError, "URI too long for Package"):
            plan.update_xml(*args, origin + "a/")
        identity["Publisher"] = "CN=J\u00f6rg"
        with self.assertRaisesRegex(ValueError, "ASCII"):
            plan.update_xml(*args)

    def test_origin(self):
        feed.check_origin("https://example.org/notepads/")
        feed.check_origin("https://" + "a" * 63 + ".example.org/")
        for url in (plan.ORIGIN, "http://example.org/", "file:///tmp/", "https://user@example.org/",
                    "https://" + "a" * 64 + ".example.org/", "https://-host.example.org/", "https://a..org/",
                    "https://127.0.0.0x1/", "https://0X7F.0X1/",
                    "https://127.0.0.1/", "https://regional.localhost/", "https://1.2.3.999/",
                    "https://example.org/latest", "https://example.org/../", "https://example.org/?x/"):
            with self.assertRaises(ValueError):
                feed.check_origin(url)

    def test_original_block_map_inventory(self):
        with tempfile.TemporaryDirectory() as td:
            layout = Path(td)
            (layout / "Notepads.DocumentAssets.exe").touch()
            with self.assertRaisesRegex(ValueError, "inventory differs"):
                plan.verify_layout_paths(layout, {"library.dll"})
            (layout / "library.dll").touch()
            plan.verify_layout_paths(layout, {"library.dll"})
            (layout / "unexpected.dll").touch()
            with self.assertRaisesRegex(ValueError, "inventory differs"):
                plan.verify_layout_paths(layout, {"library.dll"})

    def test_windows_parent_spelling(self):
        physical = {"Assets/a", "assets/b c", "assets/literal%20.txt"}
        names = {"Assets/a", "Assets/b%20c", "Assets/literal%20.txt"}
        paths = plan.physical_names(names, physical)
        self.assertEqual(paths["Assets/b%20c"], "Assets/b c")
        self.assertEqual(paths["Assets/literal%20.txt"], "Assets/literal%20.txt")
        with tempfile.TemporaryDirectory() as td:
            layout = Path(td)
            (layout / "Assets").mkdir()
            for name in [*paths.values(), "Notepads.DocumentAssets.exe"]:
                (layout / name).touch()
            plan.verify_layout_paths(layout, physical)
            with self.assertRaisesRegex(ValueError, "inventory differs"):
                plan.verify_layout_paths(layout, physical - {"Assets/a"} | {"Assets/A"})

    def test_physical_names(self):
        expected = {"Resource/Text%20Document.txt": "Resource/Text Document.txt",
                    "licenses/a%2Bb.txt": "licenses/a+b.txt", "literal%20.txt": "literal%20.txt",
                    "a%252520b": "a%2520b", "a%2520b": "a%20b", "a%20b": "a b",
                    "case%20a": "case a", "case%2520A": "case%20A",
                    "dir%2520x": "dir%20x", "dir%20x/child": "dir x/child"}
        physical = set(expected.values())
        self.assertEqual(plan.physical_names(expected, physical), expected)
        self.assertEqual(plan.physical_names(physical, physical), {p: p for p in physical})
        for entries, names in [({"A%20b", "a b"}, {"A b", "a b"}),
                               ({"bad%2Fname"}, {"bad/name"}), ({"a b", "a%20b"}, {"a b"}),
                               ({"%2e%2e/file"}, {"../file"}), ({"A%2Bb", "A%2bb"}, {"A+b"})]:
            with self.assertRaises(ValueError):
                plan.physical_names(entries, names)

    def test_implicit_neutral_leaf(self):
        app = ET.fromstring(f"<Package><Dependencies>{edge('Leaf')}</Dependencies></Package>")
        leaf = archive({"AppxSignature.p7x": b"fixture", "AppxManifest.xml":
                        '<Package><Identity Name="Leaf" Publisher="CN=Test" Version="1.0.0.0"/>'
                        '<Properties><Framework> 1 </Framework></Properties></Package>'})
        (identity, _), = plan.framework_graph(app, [leaf], "x64")
        self.assertEqual(identity["ProcessorArchitecture"], "neutral")

    def test_feed_continuity(self):
        url = "https://example.org/"
        previous = plan.update_xml("2.0.9.0", "app.msixbundle", {}, "CN=Test", url)
        feed.check_previous(io.BytesIO(previous), url, "2.0.10.0", "CN=Test")
        for origin, version, publisher in ((url, "2.0.9.0", "CN=Test"), (url, "2.0.1.0", "CN=Test"),
                                           (url, "2.0.10.0", "CN=Other"), (url + "new/", "2.0.10.0", "CN=Test")):
            with self.assertRaises(ValueError):
                feed.check_previous(io.BytesIO(previous), origin, version, publisher)

    def test_independent_version_bounds(self):
        url = "https://example.org/stable/"
        self.assertEqual(plan.version_quad("2.65535.65535.0", release=True), (2, 65535, 65535, 0))
        for target in ("AppInstaller", "MainBundle"):
            for invalid in ("2.00.1.0", "2.0.65536.0", "2.1.0.0", "2.2.0.0"):
                doc = ET.fromstring(plan.update_xml("2.0.0.0", "app.msixbundle", {}, "CN=Test", url))
                item = doc if target == "AppInstaller" else doc.find("{*}MainBundle")
                item.set("Version", invalid)
                with self.assertRaises(ValueError):
                    feed.check_previous(io.BytesIO(ET.tostring(doc)), url, "2.1.0.0", "CN=Test")
        for invalid in ("2.00.10.0", "2.0.65536.0", "2.0.1.1", "1.0.1.0", "2.0.1"):
            with self.assertRaises(ValueError):
                plan.update_xml(invalid, "app.msixbundle", {}, "CN=Test")

    def test_unsigned_and_preview_rejected(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            for publisher in (plan.PREVIEW, "CN=Test"):
                (root / "plan.json").write_text(json.dumps({"version": "2.0.0.0", "publisher": publisher}))
                unsigned = root / "test.msixbundle"
                unsigned.write_bytes(b"not a signed bundle")
                with patch.object(feed, "verify_signature", side_effect=ValueError("unsigned")) as verify:
                    with self.assertRaisesRegex(ValueError, "preview" if publisher == plan.PREVIEW else "unsigned"):
                        feed.stage(root, unsigned, "https://example.org/", root, initial=True)
                    self.assertEqual(verify.call_count, int(publisher != plan.PREVIEW))
                    self.assertFalse((root / "Notepads.appinstaller").exists())

    def test_bundle_missing_architecture(self):
        doc = {"version": "2.0.0.0", "publisher": "CN=Test"}
        bundle = archive({
            "AppxSignature.p7x": b"fixture",
            "AppxMetadata/AppxBundleManifest.xml": (
                f'<Bundle><Identity Name="{plan.NAME}" Publisher="CN=Test" Version="2.0.0.0"/>'
                '<Packages><Package Type="application"/></Packages></Bundle>'),
        })
        with self.assertRaisesRegex(ValueError, "Unexpected application package"):
            feed.verify_bundle(io.BytesIO(bundle), doc)

    def test_local_staging_and_payload_binding(self):
        version = "2.0.0.0"
        doc = {"version": version, "publisher": "CN=Test", "bundle": "test.msixbundle", "inner": {}, "files": {}}
        entries = {"AppxSignature.p7x": b"fixture"}
        doc["dependencies"] = {}
        packages = []
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            for arch in plan.ARCHES:
                name = f"{plan.NAME}_{arch}.msix"
                neutral = edge("Shared") if arch == "ARM64" else ""
                app = f"<Package><Dependencies>{edge('Framework')}{neutral}</Dependencies></Package>"
                entries[name] = archive({"AppxManifest.xml": app})
                doc["inner"][name] = plan.sha(entries[name])
                packages.append(f'<Package Type="application" Version="{version}" Architecture="{arch}" FileName="{name}"/>')
                path = f"Dependencies/{arch.lower()}/Framework.appx"
                (root / path).parent.mkdir(parents=True)
                (root / path).write_bytes(framework("Framework", arch.lower()))
                doc["files"][path] = plan.file_hash(root / path)
                doc["dependencies"][arch.lower()] = [path]
            neutral_path = "Dependencies/neutral/Shared.appx"
            (root / neutral_path).parent.mkdir()
            (root / neutral_path).write_bytes(framework("Shared", "neutral"))
            doc["files"][neutral_path] = plan.file_hash(root / neutral_path)
            doc["dependencies"]["arm64"].append(neutral_path)
            entries["AppxMetadata/AppxBundleManifest.xml"] = (
                f'<Bundle><Identity Name="{plan.NAME}" Publisher="CN=Test" Version="{version}"/>'
                f'<Packages>{"".join(packages)}</Packages></Bundle>')
            signed = root / "fixture.msixbundle"
            signed.write_bytes(archive(entries))
            (root / "plan.json").write_text(json.dumps(doc))
            origin = "https://example.org/stable/v2/"
            with patch.object(feed, "sdk") as sdk:
                feed.stage(root, signed, origin, root, initial=True)
                self.assertEqual(sdk.call_count, 5)
                bundle = root / version / f"{plan.NAME}_{version}.msixbundle"
                sdk.assert_any_call("signtool", "verify", "/pa", "/all", "/tw", bundle, cwd=bundle.parent)
                for path in doc["files"]:
                    dep = root / version / path
                    sdk.assert_any_call("signtool", "verify", "/pa", "/all", dep, cwd=dep.parent)
            xml = ET.parse(root / "Notepads.appinstaller")
            self.assertEqual(xml.getroot().get("Uri"), origin + "Notepads.appinstaller")
            base = origin + version + "/"
            self.assertEqual(xml.find("{*}MainBundle").get("Uri"), base + bundle.name)
            nodes = xml.findall(".//{*}Package")
            self.assertEqual(len(nodes), 4)
            self.assertEqual({n.get("Uri") for n in nodes}, {base + path for path in doc["files"]})
            for node in nodes:
                key = f"Dependencies/{node.get('ProcessorArchitecture')}/{node.get('Name')}.appx"
                self.assertEqual(node.get("Uri"), base + key)
                self.assertTrue((root / version / key).is_file())
            receipt = json.loads((root / "installer-input.json").read_text())
            self.assertEqual(receipt["files"][receipt["bundle"]], plan.file_hash(signed))
            self.assertEqual(len(receipt["files"]), 5)
            self.assertEqual(receipt["dependencies"], doc["dependencies"])
            doc["dependencies"]["x64"].append(neutral_path)
            (root / "plan.json").write_text(json.dumps(doc))
            (root / "bad").mkdir()
            with patch.object(feed, "verify_signature"), self.assertRaisesRegex(ValueError, "Unexpected dependency set"):
                feed.stage(root, signed, "https://example.org/", root / "bad", initial=True)
            self.assertEqual((root / version / f"{plan.NAME}_{version}.msixbundle").read_bytes(), signed.read_bytes())
            doc["inner"][name] = "0"*64
            with self.assertRaisesRegex(ValueError, "differs"):
                feed.verify_bundle(signed, doc)


if __name__ == "__main__":
    unittest.main()
