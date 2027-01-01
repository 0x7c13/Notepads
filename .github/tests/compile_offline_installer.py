"""Exercise the real native preview build using inert archives. Never run or publish its output."""
import json
from pathlib import Path
import re
import subprocess
import tempfile

from test_offline_plan import archive, edge, framework, plan


def compile_preview(root):
    source = root / "payload"
    source.mkdir()
    version = "2.0.0.0"
    bundle = f"{plan.NAME}_{version}_unsigned.msixbundle"
    receipt = {"version": version, "bundle": bundle, "publisher": plan.PREVIEW, "dependencies": {}, "files": {}}
    entries, packages = {}, []
    shared = "Dependencies/neutral/Shared.appx"
    for arch in plan.ARCHES:
        name = f"{plan.NAME}_{arch}.msix"
        app = (f'<Package><Identity Name="{plan.NAME}" Version="{version}" Publisher="{plan.PREVIEW}" '
               f'ProcessorArchitecture="{arch.lower()}"/><Dependencies>{edge("Framework")}</Dependencies></Package>')
        entries[name] = archive({"AppxManifest.xml": app})
        packages.append(f'<Package Type="application" Architecture="{arch.lower()}" FileName="{name}"/>')
        path = f"Dependencies/{arch.lower()}/Framework.appx"
        (source / path).parent.mkdir(parents=True)
        (source / path).write_bytes(framework("Framework", arch.lower(), edge("Shared")))
        receipt["dependencies"][arch.lower()] = [shared, path]
    (source / shared).parent.mkdir()
    (source / shared).write_bytes(framework("Shared", "neutral"))
    entries["AppxMetadata/AppxBundleManifest.xml"] = (
        f'<Bundle><Identity Name="{plan.NAME}" Version="{version}" Publisher="{plan.PREVIEW}"/>'
        f'<Packages>{"".join(packages)}</Packages></Bundle>')
    (source / bundle).write_bytes(archive(entries))
    receipt["files"] = {p.relative_to(source).as_posix(): plan.file_hash(p) for p in source.rglob("*") if p.is_file()}
    script = Path(__file__).resolve().parents[2] / "scripts/Build-OfflineInstaller.ps1"
    build = root / "build,; preview"
    command = ["pwsh", "-NoProfile", "-NonInteractive", "-File", script, "-Preview", "-Payload", source,
               "-OutputDirectory", build]
    manifest = source / "plan.json"
    receipt["dependencies"]["x64"].remove(shared)
    manifest.write_text(json.dumps(receipt), encoding="utf8")
    bad = subprocess.run(command, capture_output=True)
    if not bad.returncode or b"Missing x64 installer dependency: Shared" not in bad.stdout + bad.stderr:
        raise RuntimeError(f"Missing shared dependency was not diagnosed: {bad.stdout!r} {bad.stderr!r}")
    receipt["dependencies"]["x64"].insert(0, shared)
    manifest.write_text(json.dumps(receipt), encoding="utf8")
    ambiguous = root / "build%20preview"
    sibling = root / "build preview"
    sibling.mkdir()
    bad = subprocess.run([*command[:-1], ambiguous], capture_output=True)
    if (not bad.returncode or b"percent-encoded sequences" not in bad.stdout + bad.stderr
            or ambiguous.exists() or any(sibling.iterdir())):
        raise RuntimeError("Ambiguous MSBuild output path was not rejected before writing")
    subprocess.run(command, check=True)

    def row(path):
        return f'{{ L"{path}", "{receipt["files"][path]}" }}'

    for arch, platform, machine in (("x86", "Win32", "I386"), ("x64", "x64", "AMD64"), ("arm64", "ARM64", "ARM64")):
        output = build / platform
        # The CodeView record has a 16-byte GUID and a four-byte age before
        # the NUL-terminated UTF-8 PDB name. Never embed the checkout path.
        image = (output / "bin/Install.exe").read_bytes()
        if re.findall(rb"RSDS.{20}([^\x00]+)\x00", image, re.DOTALL) != [b"Install.pdb"]:
            raise RuntimeError(f"Unexpected {arch} CodeView path")
        header = (output / "Payload.h").read_text(encoding="ascii")
        if (f"TargetArchitecture = IMAGE_FILE_MACHINE_{machine};" not in header or
                "PreviewBuild = true;" not in header):
            raise RuntimeError(f"Wrong build mode or architecture for {arch}")
        main, separator, dependencies = header.partition("constexpr Payload Dependencies[] = {")
        expected = ", ".join(row(path) for path in receipt["dependencies"][arch])
        if (not separator or f"constexpr Payload MainBundle = {row(bundle)};" not in main or
                dependencies.strip() != expected + "\n};"):
            raise RuntimeError(f"Wrong {arch} bundle or dependency list")


if __name__ == "__main__":
    artifacts = Path(__file__).resolve().parents[2] / "artifacts"
    artifacts.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=artifacts, prefix="installer-contract-") as scratch:
        compile_preview(Path(scratch))
