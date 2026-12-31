"""Offline tests for Store plan inputs and package contracts."""
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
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
    def test_only_first_successful_v2_push(self):
        repo = {"full_name": plan.REPO}
        run = dict(id=42, run_attempt=1, path=".github/workflows/ci.yml", repository=repo,
                   head_repository=repo, head_sha="a" * 40, head_branch="v2", event="push",
                   status="completed", conclusion="success")
        plan.verify_run(run, "42", "a" * 40)
        for key, value in dict(id=41, run_attempt=2, head_branch="master", event="pull_request",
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
