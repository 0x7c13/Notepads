"""Offline tests for Store plan inputs and package contracts."""
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import warnings
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import store_plan as plan


def archive(entries):
    stream = io.BytesIO()
    with ZipFile(stream, "w") as z:
        for name, value in entries.items():
            z.writestr(name, value)
    return stream.getvalue()


class StorePlan(unittest.TestCase):
    def test_source_rejects_changes_beyond_plan_files(self):
        with patch.object(plan.subprocess, "run"), patch.object(plan.subprocess, "check_output") as git:
            for changed in range(3):
                replies = [b""] * 3
                replies[changed] = b"src/Notepads.App/Package.appxmanifest\0"
                git.side_effect = replies
                with self.subTest(changed=changed), self.assertRaisesRegex(ValueError, "CI source differs"):
                    plan.verify_source("a" * 40)
            git.side_effect = [b".github/store-plan.json\0", b"scripts/store_plan.py\0",
                               b"scripts/store_packages.py\0", "b" * 40]
            self.assertEqual(plan.verify_source("a" * 40), ("b" * 40, True))
            git.side_effect = [b".github/store-plan.json\0", b"", b"", "b" * 40]
            self.assertEqual(plan.verify_source("a" * 40), ("b" * 40, False))

    def test_push_and_manual_inputs_do_not_mix(self):
        source = "a" * 40
        with tempfile.TemporaryDirectory() as root, patch.object(plan, "ROOT", Path(root)):
            spec = Path(root) / ".github/store-plan.json"
            spec.parent.mkdir()
            spec.write_text(json.dumps(dict(ci_run_id="42", ci_sha=source)), encoding="utf-8")
            with patch.dict(os.environ, GITHUB_EVENT_NAME="push", PLAN_RUN="43", PLAN_SHA="b" * 40):
                self.assertEqual(plan.request(), ("42", source))
            with patch.dict(os.environ, GITHUB_EVENT_NAME="workflow_dispatch", PLAN_RUN="43", PLAN_SHA="b" * 40):
                self.assertEqual(plan.request(), ("43", "b" * 40))
                for key in ("PLAN_RUN", "PLAN_SHA"):
                    with patch.dict(os.environ, {key: ""}), self.assertRaises(ValueError):
                        plan.request()

    def test_production_version(self):
        for value in ("2.0.0.0", "2.65535.20.0", "2.01.0.0", "2.0.65536.0", "2.0.0.1", "1.0.0.0"):
            with self.subTest(value=value):
                root = plan.ET.Element("Package")
                plan.ET.SubElement(root, "Identity", **plan.IDENTITY, Version=value)
                plan.ET.SubElement(plan.ET.SubElement(root, "Properties"), "PublisherDisplayName").text = "Jackie Liu"
                if value in ("2.0.0.0", "2.65535.20.0"):
                    self.assertEqual(plan.source_version(root), value)
                else:
                    with self.assertRaises(ValueError):
                        plan.source_version(root)

    def test_store_publisher_is_not_the_author_credit(self):
        app = plan.ROOT / "src/Notepads.App"
        source = plan.ET.parse(app / "Package.appxmanifest").getroot()
        association = plan.ET.parse(app / "Package.StoreAssociation.xml").getroot()
        self.assertEqual(association.findtext("{*}PublisherDisplayName"), "Jackie Liu")
        plan.source_version(source)
        source.find("{*}Properties/{*}PublisherDisplayName").text = "Jiaqi (0x7c13) Liu"
        with self.assertRaisesRegex(ValueError, "PublisherDisplayName"):
            plan.source_version(source)

    def test_verified_cache_is_atomic_and_per_run(self):
        item = dict(id=12, size_in_bytes=4, digest="sha256:" + plan.sha(b"good"))
        with tempfile.TemporaryDirectory() as root, patch.object(plan, "api") as api:
            cache = Path(root) / "new"

            def fetch(run="42"):
                return plan.cached_zip(cache, run, "release-evidence", item)

            def interrupted(path, output):
                output.write(b"g")
                raise OSError("interrupted")

            for digest in (None, "", "sha256:abc", "sha256:" + "z" * 64):
                with self.subTest(digest=digest), self.assertRaisesRegex(ValueError, "artifact SHA-256"):
                    plan.cached_zip(cache, "42", "release-evidence", dict(item, digest=digest))
            api.assert_not_called()
            api.side_effect = interrupted
            with self.assertRaises(OSError):
                fetch()
            self.assertFalse(list(cache.rglob("*.zip")))
            api.side_effect = lambda path, output: output.write(b"oops")
            with self.assertRaisesRegex(ValueError, "digest mismatch"):
                fetch()
            self.assertFalse(list(cache.rglob("*.zip")))
            api.side_effect = lambda path, output: output.write(b"good")
            first = fetch()
            self.assertEqual(first, fetch())
            self.assertEqual(api.call_count, 3)
            self.assertNotEqual(first, fetch("43"))
            first.write_bytes(b"bad!")
            self.assertEqual(fetch().read_bytes(), b"good")
            self.assertEqual(api.call_count, 5)
            legacy = cache / "release-evidence.zip"
            legacy.write_bytes(b"good")
            self.assertEqual(fetch("44"), legacy)
            legacy.write_bytes(b"bad!")
            self.assertEqual(fetch("45").read_bytes(), b"good")
            self.assertEqual(legacy.read_bytes(), b"bad!")
            self.assertEqual(api.call_count, 6)

    def test_unpack_validates_signed_and_ambiguous_payloads(self):
        version = "2.0.0.0"
        stem = "Notepads.App_2.0.0.0_arm64_Production"
        outer = "Notepads.App_2.0.0.0_ARM64_Production"
        app = stem + ".msix"
        identity = f'Name="{plan.IDENTITY["Name"]}" Publisher="{plan.IDENTITY["Publisher"]}" Version="{version}"'
        manifest = (f'<Package><Identity {identity} ProcessorArchitecture="arm64"/>'
                    '<Properties><PublisherDisplayName>Jackie Liu</PublisherDisplayName></Properties>'
                    '<Applications><Application Executable="Notepads.exe"/></Applications>'
                    '<Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.22000.0"/>'
                    '</Dependencies></Package>')
        bundle = (f'<Bundle><Identity {identity}/><Packages><Package FileName="{app}" Type="application" '
                  f'Architecture="arm64" Version="{version}"/></Packages></Bundle>')
        symbols = archive(dict.fromkeys(plan.PDBS, b"pdb"))
        sym = dict(Name=stem + ".appxsym", Sha256=plan.sha(symbols),
                   Pdbs=[dict(Name=n, FileName=n, Length=3, Sha256=plan.sha(b"pdb")) for n in plan.PDBS])
        name = "Notepads.App_2.0.0.0_ARM64_bundle_Production.msixupload"
        path = "ci/ARM64/" + "a" * 32 + "/packages/" + name
        for extra in ({"appxsignature.P7X": b"signed"}, {"APPXMANIFEST.xml": manifest}, {}):
            with self.subTest(extra=list(extra)), tempfile.TemporaryDirectory() as root:
                payload = archive({"AppxManifest.xml": manifest, **extra})
                packed = archive({"AppxMetadata/AppxBundleManifest.xml": bundle, app: payload,
                                  "AppxBlockMap.xml": b"map", "[Content_Types].xml": b"types"})
                upload = archive({outer + ".msixbundle": packed, sym["Name"]: symbols})
                artifact = Path(root) / "artifact.zip"
                artifact.write_bytes(archive({path: upload}))
                record = dict(Name=name, Artifact="native-aot-ARM64", Symbols=[sym], Sha256=plan.sha(upload))
                args = (artifact, record, "ARM64", version, Path(root))
                if extra:
                    with self.assertRaisesRegex(ValueError, "Invalid inner MSIX"):
                        plan.unpack(*args)
                    self.assertFalse((Path(root) / app).exists())
                else:
                    self.assertEqual(plan.unpack(*args), (app, plan.sha(payload), sym["Name"], symbols))
                    self.assertEqual((Path(root) / app).read_bytes(), payload)

    def test_only_first_successful_master_push(self):
        repo = {"full_name": plan.REPO}
        run = dict(id=42, run_attempt=1, path=".github/workflows/ci.yml", repository=repo,
                   head_repository=repo, head_sha="a" * 40, head_branch="master", event="push",
                   status="completed", conclusion="success")
        plan.verify_run(run, "42", "a" * 40)
        for key, value in dict(id=41, run_attempt=2, head_branch="feature", event="pull_request",
                               path="another.yml", head_sha="b" * 40, conclusion="failure",
                               head_repository={"full_name": "fork/Notepads"}).items():
            with self.subTest(key=key), self.assertRaises(ValueError):
                plan.verify_run({**run, key: value}, "42", "a" * 40)

    def test_evidence_must_cover_all_architectures(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "evidence.zip"
            for platforms in (plan.ARCHES, ("x86", "x64", "x64"), ("ARM64", "x86")):
                doc = dict(FormatVersion=1, Workflow="CI", Commit="abc", RunId="42", RunAttempt="1",
                           RunUrl=f"https://github.com/{plan.REPO}/actions/runs/42",
                           Checks=dict.fromkeys(("Managed", "Native", "Packages", "UI"), "success"),
                           Packages=[dict(Platform=p) for p in platforms])
                path.write_bytes(archive({"release-evidence.json": json.dumps(doc)}))
                if platforms == plan.ARCHES:
                    self.assertEqual(set(plan.evidence(path, "42", "abc")), set(platforms))
                    with self.assertRaises(ValueError):
                        plan.evidence(path, "42", "different")
                else:
                    with self.assertRaises(ValueError):
                        plan.evidence(path, "42", "abc")

    def test_symbol_archive_and_individual_hashes(self):
        data = archive(dict.fromkeys(plan.PDBS, b"pdb"))
        records = [dict(Name=n, FileName=n, Length=3, Sha256=plan.sha(b"pdb")) for n in plan.PDBS]
        symbols = dict(Sha256=plan.sha(data), Pdbs=records)
        plan.verify_symbols(data, symbols)
        with self.assertRaises(ValueError):
            plan.verify_symbols(data + b"extra", symbols)
        records[0]["Sha256"] = "0" * 64
        with self.assertRaises(ValueError):
            plan.verify_symbols(data, symbols)

    def test_architecture_publisher_and_extra_member(self):
        version = "2.0.0.0"
        xml = (f'<Bundle><Identity Name="{plan.IDENTITY["Name"]}" Publisher="{plan.IDENTITY["Publisher"]}" '
               f'Version="{version}"/><Packages><Package FileName="app.msix" Type="application" '
               f'Architecture="x64" Version="{version}"/></Packages></Bundle>')
        members = {"AppxMetadata/AppxBundleManifest.xml": xml, "app.msix": b"test",
                   "AppxBlockMap.xml": b"map", "[Content_Types].xml": b"types"}

        def inspect(files, arch="x64"):
            with ZipFile(io.BytesIO(archive(files))) as z:
                plan.inspect_bundle(z, version, {"app.msix": arch})
        inspect(members)
        with self.assertRaises(ValueError):
            inspect(members, "arm64")
        with self.assertRaises(ValueError):
            inspect({**members, "extra.msix": b"extra"})
        with self.assertRaises(ValueError):
            inspect({**members, "extra.txt": b"extra"})
        duplicate = io.BytesIO(archive(members))
        with warnings.catch_warnings(), ZipFile(duplicate, "a") as z:
            warnings.simplefilter("ignore", UserWarning)
            z.writestr("AppxMetadata/AppxBundleManifest.xml", xml)
        with ZipFile(duplicate) as z, self.assertRaises(ValueError):
            plan.inspect_bundle(z, version, {"app.msix": "x64"})
        with self.assertRaises(ValueError):
            inspect({**members, "AppxMetadata/AppxBundleManifest.xml": xml.replace("CN=", "OTHER=")})


if __name__ == "__main__":
    unittest.main()
