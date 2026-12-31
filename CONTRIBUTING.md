# How to Contribute

Report bugs and suggest features in [GitHub Issues](https://github.com/0x7c13/Notepads/issues).
Please discuss your change with the maintainer before opening a pull request.

Use [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) for
pull request titles. Use `fix:` for bug fixes, `feat:` for features, `doc:` for
documentation, `lang:` for translations and `ci:` for CI changes. For other
changes, use `other:` or a descriptive prefix such as `refactor:`.

## Localization

1. [Build and run Notepads](#how-to-build-and-run-notepads-from-source) locally.
2. Introduce yourself and your language in the [translation discussion](https://github.com/0x7c13/Notepads/discussions/818).
3. Name the resource folder using the [Windows language code](https://docs.microsoft.com/en-us/windows/uwp/publish/supported-languages).
   Use familiar terms from Windows Notepad, VS Code or Notepad++ where possible.
4. Run `./scripts/Test-Localization.ps1` in PowerShell 7.4 or later and check the layout in the app.
5. Open a pull request with a `lang:` title and notify the maintainer. See [an example translation](https://github.com/0x7c13/Notepads/pull/30).

Follow the discussion or join the [Notepads Discord server](https://discord.gg/VqetCub)
for updates to translatable strings. Let us know if another contributor should
take over your language.

## How to build and run Notepads from source

Preserve compatibility with released V1 data. Once 2.0.0 ships, later versions
must also support its persisted formats and settings. Intermediate V2 builds
do not define the release format. See [upgrade compatibility and fixture retention](docs/v2-upgrade-compatibility.md).

On Windows x64 or ARM64, install Git and rustup. For a fresh checkout, open
Windows PowerShell and clone the `v2` branch to get the build scripts.

```powershell
git clone --branch v2 https://github.com/0x7c13/Notepads.git
Set-Location Notepads
```

From the root of your V2 checkout, install the pinned Rust toolchain before
the first build, then run Notepads.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Initialize-RustToolchain.ps1 -InstallMissing
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Run-Dev.ps1
```

Markdown preview is maintained in this checkout under
`src/Notepads.Markdown`. The host references its C#/WinRT projection project;
that project builds the native UWP component and its independent Rust core.
No private Markdown NuGet feed or neighboring repository is required. Fixed test
inputs and upstream notices are retained inside the module.

The build invokes Cargo for the selected architecture and reuses its dependency
fingerprints. New Markdown build caches default to
`%USERPROFILE%/.notepads-build/Markdown/<module-hash>`; `NotepadsMarkdownBuildRoot` can select
another external build directory. Debug and Production hosts both consume the
Release native Markdown component with its existing dynamic CRT configuration.
The projection and native DLL, WinMD, PRI and templates are built and deployed
from the same source chain. The module retains its own Rust dependency locks,
licenses and third-party notices.

Open a Markdown file or select Markdown as the document language. Toggle the
native preview with **Preview** on the status bar, **Alt+P** or the editor context
menu. Preview accepts up to 4 MiB of normalized UTF-8 source. Source editing
remains available above that limit. The preview follows the editor by
default. Relative images and note embeds resolve from the containing document's
folder. Development packages and offline layouts use Notepads.DocumentAssets
first for assets within the opened document's folder and its subfolders. The broker
rejects relative paths containing symbolic links, junctions or other reparse points. Windows
Storage can also provide files the app already has permission to read. Remote
images load from their document URLs. The encoded limit is 16 MiB per image and
4 MiB per embedded note.

`Run-Dev.ps1` reuses a complete toolchain when available. Otherwise it downloads the
native-host .NET 10 LTS SDK selected by `global.json` (10.0.404 baseline, compatible patches allowed) into `.tools/notepads-dev` and installs
**Build Tools 2026 18.0 or later** with v145 C++/UWP, managed UWP tasks and Windows SDK 10.0.26100.
Building the app requires neither the Visual Studio IDE nor PowerShell 7. Initial setup needs internet,
several GB of free space and administrator approval for Build Tools or Windows
Developer Mode. Microsoft installers come from official HTTPS endpoints; the script
checks their signature and the SDK archive's SHA-512 before using them.

The default is **Release Native AOT**, targeting the host architecture. It restores
dependencies, builds, registers the `Notepads-Dev` layout and launches it. This is a
separate identity from the Store app; rerunning updates the development registration
and retains its data. Close an existing development instance before updating. Logs,
framework packages and the registered layout live in `artifacts/dev/<run-id>`;
**keep that layout while it is registered**. No signing certificate is required for
this local development registration.

```powershell
.\scripts\Run-Dev.ps1 -CheckOnly              # Inspect tools; no downloads/build/deployment
.\scripts\Run-Dev.ps1 -NoInstall              # Build/run using existing tools only
.\scripts\Run-Dev.ps1 -BuildOnly              # Build/extract; no registration or launch
.\scripts\Run-Dev.ps1 -Configuration Debug    # Managed runtime, faster development builds
.\scripts\Run-Dev.ps1 -Platform x64 -BuildOnly # Also supports x86 and ARM64
```

`-CheckOnly` also reports Developer Mode without changing it. `-BuildOnly` skips
Developer Mode and registration; `-NoInstall` skips toolchain installation but
still registers/runs the app and enables Developer Mode if needed.

After upgrading Visual Studio or .NET, restart Visual Studio. NativeAOT compiler
packages follow the selected SDK automatically during restore; old generated
imports cannot pin a previous compiler patch. If a build reports
`NOTEPADSBUILD001` or mismatched `System.Private.CoreLib` versions, run
`.\scripts\Run-Dev.ps1 -Platform x64 -BuildOnly` (choose your target architecture),
then reopen the solution. No global NuGet-cache deletion or runtime version pin is
needed. `_buildUwp` contains native C++ outputs, not the managed NuGet restore graph.

For offline testers, open a CI run's **Artifacts** and download
`notepads-offline-x64`, `notepads-offline-ARM64` or `notepads-offline-x86` for the target
machine. These are regular CI outputs, not a separate manual workflow.
Alternatively, run `.\scripts\New-OfflinePackage.ps1` in Windows PowerShell.
This builds Production Native AOT for x64/ARM64 and writes
a ZIP plus SHA-256 receipt to your desktop. It contains the app, matching framework
packages, a PowerShell 5.1 installer and instructions; testers extract it to a
permanent folder and double-click `Start.cmd`. No toolchain or network download is
needed on the target. `Install.ps1 -CheckOnly` verifies files/dependencies without
changing settings or registration. These builds display **Notepads**, with no Dev
label. They use the Production identity `19282JackieLiu.Notepads-Beta` and can update
an existing package with that identity and reuse its data; other identities remain
separate. Back up your work before installing an offline build. The installer
never uninstalls apps, resets data or force-closes processes. Keep the extracted
folder after installation.

New installations enable session snapshots and use four spaces for Tab by default.
Existing saved preferences and detected file indentation are preserved.

Build Tools has its own [Microsoft license terms](https://visualstudio.microsoft.com/license-terms/vs2026-ga-diagnostic-buildtools/);
omitting the IDE does not remove license requirements. The terms generally require
a qualifying Visual Studio license, with a narrower exception for building third-party
open-source C++ dependencies. Check eligibility for the free Community license or
your organization's license before use.

For IDE debugging, install Visual Studio 2026 with the same components, open
`src/Notepads.sln`, and choose Debug and x86/x64/ARM64. Validate changes to reflection,
serialization, WinRT or XAML bindings in an actual Release Native AOT run as well.
Use Ctrl+F5 to run Release/Production. These AOT packages do not start CoreCLR;
the managed MSIX debugger may wait for it and report a missing CoreCLR event after
the app exits. Use native-only attachment when debugging an AOT process.

Run `./scripts/Test.ps1` in PowerShell 7.4 or later for fast unit tests. List
integration groups with `./scripts/Test.ps1 -Suite Integration -List`. See the
[test guide](tests/README.md) for isolation requirements and coverage boundaries.
Local App and desktop tests use `Notepads.Editor.Tests`. The hosted `PackagedApp`
test installs the Production bundle on a disposable VM. Physical input tests
require an exclusive desktop. Changes to WinRT, XAML, trimming or serialization
also need an actual Release Native AOT application test run.

[CI.md](CI.md) documents the required GitHub checks, local reproduction commands,
unsigned package artifacts, hosted UI tests and optional desktop workflow. CI validates
the Windows 11 version 21H2 (build 22000) minimum and x86/x64/ARM64 package matrix.
Platform changes must update the projects, package checks and CI together.

## Project goals

Notepads is a lightweight text editor for everyday tasks. When proposing a
feature, explain which editing task it helps with and how it fits into the
existing interface.
