# V2 dependencies and platform scope

The version tables reflect the repository pins. Check [managed packages](Directory.Packages.props),
the native [editor](src/Notepads.Editor/WinUIEditor/packages.config) and
[Markdown](src/Notepads.Markdown/windows/Notepads.Markdown/packages.config) packages,
[.NET SDK](global.json), [Rust toolchain](src/Notepads.Markdown/rust-toolchain.toml)
and [Cargo lockfile](src/Notepads.Markdown/Cargo.lock) when updating them.

The original audit began at `c93d3268` on 2026-10-28. Dated results describe
the builds tested at the time. See [CI](CI.md) and the [test guide](tests/README.md)
for current validation commands.

## Runtime dependencies

| Dependency | Retained version | Actual use / decision |
| --- | --- | --- |
| Microsoft.UI.Xaml | 2.8.7 | WinUI 2 controls, styles and resources. Keep the UWP product on WinUI 2. |
| Microsoft.Web.WebView2 | 1.0.4314.35 | WinUI dependency. Explicitly pinned by Notepads.App to fix ARM64 cross-compilation; see below. The editor does not instantiate WebView2. |
| Win2D.uwp | 1.28.3 | HostBackdropAcrylicBrush composition effects and localized system-font enumeration. It is not an unused Markdown dependency. |
| CommunityToolkit.Uwp.Extensions | 8.2.251219 | Visual-tree lookup, tab ancestor bindings, cursor attached properties and color conversion. |
| CommunityToolkit.Uwp.Converters | 8.2.251219 | SetsView visibility and size bindings. |
| CommunityToolkit.Uwp.Helpers | 8.2.251219 | Theme color serialization. |
| CommunityToolkit.Common | 8.4.2 | Shared Toolkit code, explicitly pinned by Notepads.App. |
| UTF.Unknown | 2.8.0 | Stream-based encoding detection in DocumentEncodingPolicy; upgraded from 2.7.0 with matched stream-detector samples and production decoding regression coverage. |
| Microsoft.Services.Store.Engagement | 10.2307.3001 | Best-effort custom diagnostic events in AnalyticsService. Retained as a package framework; this is not the Microsoft Store client application. |
| Microsoft.Windows.CsWinRT | 2.3.1 | Native editor/Engagement projections, WinRT interop and AOT code generation. |
| Notepads.Markdown | same-checkout source module | Native Markdown preview, syntax highlighting, images, math and selected Mermaid diagrams. ProjectReference to its CsWinRT projection; no local NuGet feed. |

The first-party project references are Notepads.Editor.Projection and
Notepads.Markdown.Projection. App controls are compiled by Notepads.App. Multiple
references to the same NuGet package across these projects resolve to one version.
The app builds [Notepads.Markdown](src/Notepads.Markdown/README.md) from this
checkout. Rust handles parsing, semantics and layout policy behind a private ABI.
The C++ UWP layer renders the preview, and the projection exposes its WinRT types.
The preview runs without a browser. Validate the source-built component's UI,
accessibility and device performance separately. Results from earlier binary
packages apply only to those builds.

### ARM64 packaging repair

WinUI 2.8.7 resolves WebView2 1.0.2849.39 without an explicit override. That SDK's
`build/Common.targets` overwrites `EffectivePlatform` with the build host's
`NETCoreSdkRuntimeIdentifier` and only restores x86/x64 from `PlatformTarget`.
An x64 host targeting ARM64 therefore copies the x64
`Microsoft.Web.WebView2.Core.dll` into the ARM64 package.

The actual ARM64 offline artifact from
[CI run 40603847042](https://github.com/0x7c13/Notepads/actions/runs/40603847042)
contains that mismatch; its app, editor, Win2D and loader are ARM64. That run built
the pull request merge (`732a055`) containing the audited branch head. Current
editing does not use WebView2, explaining why the application tests passed.

The explicitly pinned SDK includes the upstream `PlatformTarget == arm64` fix.
This changes the SDK/projection/native wrapper, not the installed Edge browser
runtime. No browser runtime download or new Markdown renderer was added.
`Test-AppPackage.ps1` now checks every packaged EXE/DLL's PE machine and optional
header against the package architecture, as well as all three required framework
dependencies. A matching manifest alone is insufficient. The check deliberately
targets the current pure x86/x64/ARM64 payloads; introducing hybrid images or
out-of-process helper binaries of another architecture requires an explicit
packaging design and corresponding validation.

## Native and build dependencies

| Dependency | Retained version | Decision |
| --- | --- | --- |
| WinUIEdit | imported commit `d9f60dbca65c2af54ced590d873d9438de32ce77` | Maintained source fork; preserve local scrolling, input, rendering and document-state extensions. |
| Scintilla | 5.6.7 | The [native editor](src/Notepads.Editor/README.md) includes local rendering, scrolling and document-state extensions. |
| Lexilla | 5.5.4 | Only 13 lexer source files / 14 modules and shared lexlib are compiled, with the documented CR-newline fix. |
| Windows ICU | OS component | Regex uses `icuuc.dll` and `icuin.dll`, not the newer combined `icu.dll`; servicing follows Windows. |
| DirectWrite / Direct2D / D3D11 | OS components | Text layout, painting and compositing. No separately bundled rendering engine. |
| Microsoft.Windows.CppWinRT | 3.0.260818.1 | Upgraded with cancellation/lifetime AOT regression coverage. Retain the existing C++20 projection headers/PCH; modules remain disabled. |
| Microsoft.Windows.SDK.BuildTools | 10.0.28000.2957 | Native packages.config, imports and missing-package guards use this version. Directory.Packages.props selects the same version for managed UWP builds. Compilation targets SDK 26100 and the runtime minimum is build 22000. |
| Microsoft.Windows.SDK.BuildTools.MSIX | 1.7.261102100 | Overrides the UWP SDK's implicit packaging tools through Directory.Packages.props for product and test hosts. |
| .NET SDK | global.json: 10.0.404, latestPatch | .NET 10 LTS, supported through 2028-11-14. Local installed patches can roll forward within the 10.0.4xx feature band; CI bootstraps the explicit version. Requires MSBuild 18.0+. Runtime/ILCompiler versions follow the target-specific SDK table through NativeAot.targets. |
| Windows SDK headers / managed target | 10.0.26100.0 | Compilation target, not the minimum runtime OS. |
| Microsoft.Windows.SDK.NET.Ref | 10.0.26100.87 | Product and packaged App host explicitly select this compatible metadata revision for the Markdown projection; build-tool versions remain independent. |
| MSVC / UWP libraries | VS or Build Tools 2026 18.0+, v145 | Required to build; not an end-user installation requirement. |
| Rust | 1.99.1, stable MSVC targets | Module rust-toolchain.toml; x86/i686, x64/x86_64 and ARM64/aarch64. Cargo locks and vendored patches remain under Notepads.Markdown. |
| Comrak and Markdown vendors | module Cargo.lock and path dependencies | Comrak 0.56.0 plus the bounded math, Mermaid and SVG implementations. Their source licenses and notices remain in the module. |

The managed SDK also injects its own Windows SDK BuildTools/MSIX tasks and
ILLink/ILCompiler packs. These are build inputs, not a second runtime UI stack.
Keep their provenance separate from the native project's packages.config pins.
Do not manually pin runtime packs away from the selected .NET SDK.

Test-only direct packages are xunit.v3 4.0.2, xunit.runner.visualstudio 4.0.1 and
Microsoft.NET.Test.Sdk 18.11.0. The Test SDK update includes a TRX non-BMP
character fix; the existing VSTest/xUnit adapter configuration is retained.
These packages do not ship in Notepads.

The unit test host also pins its transitive dependencies to the stable releases
checked on 2026-11-04. These include Microsoft.Testing.Platform and extensions
2.5.2, ApplicationInsights 3.2.0, OpenTelemetry 1.20.1, Azure.Core 1.64.0,
Microsoft.Identity.Client 4.92.0, and the .NET support packages at 10.0.14.
Central transitive pinning applies only to `UnitTests`. The UWP product and
packaged integration hosts retain their independent runtime dependency graph.
The 2026-11-04 validation exercised MTP's telemetry client with
ApplicationInsights 3.2.0 and passed the unit suite available at that time.

### MSIX BuildTools validation (2026-10-31)

The MSIX-only upgrade from 1.7.20250806.1 to 1.7.260930100 passed Production
Native AOT packaging for ARM64, x64 and x86. The side-edge shadow fix was then
included in a second complete packaging matrix. Package checks covered native
payload architectures, framework dependencies, resources/symbols and the absence
of managed assemblies/CoreCLR; regenerated offline distributions passed integrity
and dependency checks. No other dependency or minimum OS version changed.

On the ARM64 Windows 11 host, each architecture's unchanged Production binaries
also passed isolated loose registration, Unicode input, normal close/cold restart
and a version update preserving an unsaved draft. x64/x86 used Windows emulation;
the private package identities avoided replacing installed user applications.
This does not establish signed-bundle installation under the original identity,
physical x64/x86 execution or execution on the minimum supported Windows build.

Installation testing also exposed an existing offline installer defect: supplying
unrelated framework packages through `DependencyPath` causes AppX deployment to
fail when multiple frameworks are missing. `Register-DevLayout` now supplies only
declared framework dependencies. Regression fixtures cover both independent and
dependent frameworks and pass in PowerShell 5.1 and 7.

## Platform decision

The 2026-11-04 product decision sets **Windows 11 version 21H2, build 22000**
as the minimum, with **x86, x64 and ARM64** packages. The product, control library
and packaged test hosts declare this baseline. The reusable native Markdown
component and projection retain their lower build 17763 declarations; the App
package enforces build 22000. The source and generated manifests target the
Windows Desktop device family.

The 2026-11-04 audit compared 68 resolved NuGet packages against stable releases.
It used runtime and ILCompiler packs 10.0.14 and preceded the move to the
source-built Markdown module. SDK 10.0.404 resolves the net10 runtime and
ILCompiler packs at 10.0.15. A later SDK patch can change that resolution.

That audit covered Production Native AOT and offline package checks for all
three architectures. The bundled WinUI, VCLibs and Engagement manifests
accepted build 22000. Isolated installs ran on Windows 11 build 26300 on ARM64
with x64/x86 emulation. The results cover rendering, close and cold restart.
Testing a signed bundle under the original identity and running on build 22000
are separate checks.

| Boundary | Current evidence / requirement |
| --- | --- |
| Build and package | CI publishes Production Native AOT for all three architectures. Package checks require desktop build 22000 exactly and reject both older and newer declared minimums. Framework packages must also support that floor. |
| Runtime execution | Hosted E2E and installed-Production checks run x64. Local AOT tests run ARM64; isolated Production installation smoke also covers x64/x86 emulation on ARM64. This does not replace physical-machine or memory-heavy x86 validation. |
| Oldest OS | Windows 11 21H2 build 22000 execution remains a separate runtime validation requirement. |
| OS servicing | Microsoft .NET support follows the supported Windows edition/lifecycle. A package's minimum build is not a promise of Microsoft support for every old Windows installation. |
| Installation | Offline artifacts include the required WinUI, VCLibs and Engagement framework packages. The Store client and a separate .NET runtime are not installation prerequisites. AppX deployment/UWP platform components, permitted sideloading and Developer Mode for loose registration remain prerequisites. |
| Windows Server / stripped images | No support claim from the .NET compatibility table alone; the required UWP/AppX desktop components and actual installation must be validated. |
| x86 limits | Preserve x86, but include memory-heavy open/save/undo/recovery scenarios in its runtime validation; a successful linker does not establish headroom. |

## Follow-up decisions

1. Evaluate **C++/WinRT C++20 modules** only as a separate build-time experiment.
   The 3.0 package upgrade below retains projection headers/PCH. Modules require
   changes to PCH/import ordering and generated-XAML integration; benefits from
   sharing modules across native projects depend on how those projects build. Measure before adopting them.
2. **UTF.Unknown 2.8.0** changes byte/span detection batching to match stream
   detection. The maintenance upgrade is now applied. Notepads still calls
   DetectFromStream; no file-opening speed or detection-accuracy gain is claimed.
3. Collect Windows 11 21H2 and physical x86/x64 runtime evidence. Future platform
   decisions require coordinated project, manifest, installer and CI changes.
4. NuGet transitive resolution is not locked. Keep this limitation explicit;
   adding lock files must account for all target RIDs and the existing SDK patch
   roll-forward policy instead of freezing mismatched AOT/runtime packs.

## Validation of the packaging repair

Local validation on 2026-10-28 passed:

- Production Native AOT publish, compiled architecture checks, package checks
  and offline `-CheckOnly` for x86, x64 and ARM64. All 15 main EXE/DLL images have
  the declared architecture; framework dependencies and the OS floor are unchanged.
- The old SDK's real targets reproduce x64 selection for an ARM64 target on an
  x64 host. The pinned targets select correctly for all six x64/ARM64 host and
  x86/x64/ARM64 target combinations.
- Runner and Headers, including 21 package cases. The old validator accepts the
  archived bad ARM64 payload and the wrong-machine/header/missing-WinUI fixtures;
  the new validator rejects them. Windows PowerShell 5.1 also validates the fixed
  ARM64 upload package.
- Release ARM64 AOT Editor, Appearance, Preferences and ViewModes, with successful
  isolated-package/data preservation. These cover existing UI behavior, not an
  embedded browser feature.

Untouched native files still emit unused-parameter and numeric-conversion
warnings during full rebuilds; the new App host build had no warnings. This
change is not a performance experiment or proof of oldest-OS/x86 runtime support.

### Encoding detection

The UTF.Unknown 2.7.0 to 2.8.0 comparison produced identical stream results
for 91 samples, including truncated input, malformed UTF-8, random bytes and
chunk boundaries. The comparison covered ordered candidate encodings,
confidence, BOM status and consumed length. All ten complete multilingual
samples decoded exactly. The corpus cannot establish accuracy for arbitrary
files.

The `Persistence` tests exercise the AOT file-loading pipeline with ASCII/UTF-8,
GBK, GB18030 with supplementary characters, Big5, Shift-JIS, EUC-JP, Korean,
Windows-1251 and Windows-1252. They check canonical content, retained encoding
and line endings, and unchanged source bytes.

### C++/WinRT 3.0 upgrade

Microsoft.Windows.CppWinRT 2.0.250303.1 -> 3.0.260818.1 changes only the native
package pin and its matching props/targets imports and missing-package guards.
Notepads already uses standard C++20 coroutines, so removal of pre-standard
`/await` support needs no product adaptation. CsWinRT, UWP/WinUI 2, SDK headers,
the OS minimum and supported architectures remain unchanged.

C++/WinRT 3.0 fixes races in cancellation registration, revocation and
overlapping `Cancel` calls. Cancellation policy depends on the operation.
The editor's journal and state operations explicitly disable propagation.
Markdown [image decoding](src/Notepads.Markdown/windows/Notepads.Markdown/Resources/Images/NativeImageResources.cpp)
enables it. [MarkdownView](src/Notepads.Markdown/windows/Notepads.Markdown/Control/MarkdownView.cpp)
uses `resume_on_signal` to await completion. The editor also uses that
awaiter for diagnostic waits.

Keep cancellation flags, owner-apartment cleanup and read-lease draining.
A canceled load, restore, journal or Diff/regex job must stop using its
resources before completion permits reuse or disposal.

Validation on 2026-10-28, using the isolated upgrade candidate:

- Production Native AOT publish, architecture/PE/framework checks and offline
  `-CheckOnly` pass for ARM64, x64 and x86.
- Release ARM64 AOT Editor, NativeStorage, Persistence, WindowMove and Search
  pass, including isolated-data preservation. Coverage includes finalization,
  cancellation/restart, blocked reads retaining leases until completion, journal
  and recovery publication, undo/selection transfer and search admission.
  WindowMove uses a test launcher; this is not a new Windows-broker input test.
- ARM64 WinRT metadata is byte-identical after excluding the build MVID. The
  native DLL adds no static system API import. The full native build retains
  exactly the same 192 warning instances as the 2.0 baseline.
- A standalone probe against each SDK's actual generated headers uses semaphore
  barriers for two cancellation interleavings. Each scenario fails all 1,000
  repetitions with 2.0 and passes all 1,000 with 3.0. This confirms the SDK fix;
  it is not an application reproduction or exhaustive race coverage.

The 2026-10-28 SDK review found that `Cancel()` and the canceled
`await_transform()` path called the `originate_on_cancel()` setter as a
getter. This could reset the optional false policy and introduce concurrent
flag writes if the two paths overlapped. The review found no such overlap
in the editor operations examined then. That review did not cover the current
Markdown image decoder or preview waits. Check for overlap when reviewing
those paths or changing cancellation and awaits in public operations.
Disabling propagation alone does not address this flag access.

After adoption, the main worktree passed ARM64 Production AOT and offline
checks, Release AOT Editor and NativeStorage, and Headers. The upgrade tests
did not exercise the product on physical x86 or x64 machines.

## WinUIEdit adapter maintenance audit

The 2026-10-29 audit covers the retained `WinUIEditor` control, Scintilla's
`winui` backend and the local CallTip drawing override. A TODO is not itself
evidence of a reachable Notepads defect. The following distinctions matter:

| Area | Notepads V2 impact and disposition |
| --- | --- |
| UIA `TextRangeProvider::FindText` | Was advertised through Text ranges but threw `E_NOTIMPL`. Implemented counted, bounded native search, including Unicode, case folding, reverse search and embedded NUL. It leaves selection, target/search settings, viewport and edit state unchanged. |
| UIA query encoding | A counted encode/decode round trip rejects lossy substitutions, best-fit mappings and malformed UTF-16 before searching. This prevents legacy-codepage queries such as `漢` or fullwidth `Ａ` from matching unrelated `?` or `A` bytes. Validation copies only the query; Notepads continues to use UTF-8 internally. |
| Native literal-search bounds | Review found that the forward, case-sensitive fast path could scan candidate starts too close to the range end, then match outside it or treat EOF as a real NUL. Restrict candidate scanning to positions that fit the entire query. Native tests compare every subrange and buffer-gap position of an ASCII/NUL fixture with standard-library search; UIA tests also cover CJK, exact-end matches and real versus artificial NUL. |
| UIA `CompareEndpoints` | A 64-bit byte difference was narrowed to 32 bits and could reverse ordering. Return only the sign, as the UIA contract permits. This is preventive library hardening, not a reproduced failure within Notepads' current Int32 document admission. |
| UIA localized control type | The English-only `code editor` override prevented platform localization. Use XAML's localized standard Edit type. Multiple-selection range text is also exercised directly; the old unspecific crash comment is removed. |
| CallTip drawing | The WinUI chevron implementation returned before the retained Win32 triangle drawing. Remove the unreachable code and its unused argument; keep the existing chevron output. Notepads does not currently invoke `CallTipShow`. |
| Autocomplete/CallTip TODOs | Font selection, images, list matching, popup placement, live theme changes and CallTip automation remain incomplete generic-control features. Notepads does not invoke `AutoCShow` or `CallTipShow`; syntax highlighting uses the independent Lexilla path. These need feature-specific work before exposing completion/help popups. |
| Win32 menu/monitor and desktop TSF stubs | These are not equivalent to missing Notepads menus or all IME input being unimplemented. The app supplies a XAML context menu and UWP uses CoreText. Remove the commented, non-compiling Win32 body of `GetACPFromPoint`; keep its explicit unsupported result. Rich embedded objects are outside the plain-text editor contract. |
| IME/focus/device-loss comments | Some describe older implementations; the current CoreText composition transaction, finalization and selection notifications have dedicated tests. Do not infer that every keyboard/IME/device scenario is solved, or remove lifecycle work merely because an old TODO looks stale. |
| Capability-query caching / WinUI 3 notes | Per-instance `ApiInformation` caching is a possible small startup cleanup, not an established performance bottleneck. WinUI 3 shutdown notes do not describe the retained UWP product. |
| Scintilla core notes | `SafeSegment` still has an upstream grapheme-boundary limitation when splitting long shaping segments; this is not an unimplemented UTF-8 decoder. `BraceMatch` does not extend pending styling itself. `UndoHistory::Text` assumes enumeration restarts at action zero; the retained state readers follow that contract. These need targeted reproductions before changing core layout, syntax or undo semantics. |

Remaining reachable accessibility work includes `FindAttribute`, honoring
`ScrollIntoView(alignToTop)`, the composition/conversion methods of the currently
advertised TextEdit pattern, and a consistent memory policy for full-document
Value/Text reads. Annotation and embedded-child behavior need explicit unsupported
contracts if those features are ever introduced. No arbitrary truncation or stale
viewport cache has been added to hide these gaps.

The clean ARM64 Release baseline emitted 192 native compiler warning instances;
the final rebuild emits 23. Clean x64 Release, Win32 Release and ARM64 Debug
builds also pass, with 23, 22 and 23 warning instances respectively. Counts
exclude repeated compiler diagnostic continuation lines.
Cleanup keeps `/W4`: unused callback/stub parameters are unnamed, shadowing locals
are renamed, WinRT array indexes use their 32-bit size type, bounded notification
lengths are narrowed in the generator, and XAML/Direct2D geometry conversions are
explicit. The generator remains the source for generated wrapper changes.
Remaining TSF position/rectangle narrowing needs a separate overflow policy;
casting away those warnings would not establish correctness. No blanket warning
suppression, API/ABI change or scrolling-performance improvement is claimed.
Win32 also retains pre-existing 64-bit WinRT-to-native-position conversion
warnings in range reads and regex/editor adapters; the architecture build is
not a claim that every narrowing site has been eliminated.

UIA search is synchronous. Candidate and suffix comparisons can take O(n * m)
time in the worst case, where n is the range length and m is the encoded query
length. Temporary search storage scales with the query, not the entire document;
this is not an asynchronous or time-bounded large-document search service.

The 2026-10-29 audit exercised ARM64 Release AOT AutomationNavigation, Editor,
Bidi and ScrollRestoration, plus Headers. The UIA cases covered bounded and
reverse search, Unicode case folding, CJK/emoji, embedded NUL, stale ranges,
multiple selections and preservation of editor state. Two generator runs left
all three checked-in generated files unchanged. Physical IME and Narrator
testing require separate runs.

The literal-search follow-up reproduced an out-of-range match at position 1
for a forward case-sensitive search in `range=0:2`. The corrected native code
passed all 48,420 new checks and the full x64 NativeBidi suite. ARM64 Release
AOT AutomationNavigation, Search and Headers passed as well.

The query-encoding tests use raw CP1252 bytes to check rejected substitutions
and best-fit queries, valid accented letters, case modes, reverse search and
embedded NULs. UTF-8 coverage distinguishes malformed UTF-16 queries from an
actual replacement character.

Contract references: [UIA text range requirements](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-implementingtextandtextrange),
[standard control-type localization](https://learn.microsoft.com/en-us/uwp/api/windows.ui.xaml.automation.peers.automationpeer.getlocalizedcontroltypecore).

## Rechecking the inventory

Restore using the repository build scripts, then inspect the resolved graph,
not only direct PackageReference entries:

```powershell
dotnet list src/Notepads.App/Notepads.App.csproj package --include-transitive --no-restore
dotnet list src/Notepads.App/Notepads.App.csproj package --vulnerable --include-transitive --no-restore
dotnet list src/Notepads.App/Notepads.App.csproj package --deprecated --include-transitive --no-restore
dotnet list tests/Tests.slnx package --vulnerable --include-transitive --no-restore
```

The baseline queries on 2026-10-28 reported no known vulnerable packages in the
resolved product/test graphs and no deprecated packages in the product graph.
This is a NuGet advisory result, not a scan of vendored native source, Windows
components, unused package versions or all possible vulnerabilities. Repeat the
queries before each release. For vendored code, see the [editor licenses](src/Notepads.Editor/README.md)
and [Markdown third-party notices](src/Notepads.Markdown/third-party-notices/README.md).
For NuGet packages, check the resolved package metadata for licenses and provenance.

Primary references: [WinUI](https://www.nuget.org/packages/Microsoft.UI.Xaml),
[Win2D](https://www.nuget.org/packages/Win2D.uwp),
[Toolkit](https://www.nuget.org/packages/CommunityToolkit.Uwp.Helpers),
[UTF.Unknown release](https://github.com/CharsetDetector/UTF-unknown/releases/tag/v2.8),
[C++/WinRT 3.0](https://github.com/microsoft/cppwinrt/releases/tag/3.0.260520.1),
[C++/WinRT pinned release](https://github.com/microsoft/cppwinrt/releases/tag/3.0.260818.1),
[cancellation fix](https://github.com/microsoft/cppwinrt/pull/1609),
[WebView2 SDK](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4314.35),
[Windows SDK BuildTools](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools/10.0.28000.2957),
[MSIX BuildTools](https://www.nuget.org/packages/Microsoft.Windows.SDK.BuildTools.MSIX/1.7.261102100),
[Toolkit Common](https://www.nuget.org/packages/CommunityToolkit.Common/8.4.2),
[.NET 10 release metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json),
[Test SDK 18.11 release](https://github.com/microsoft/vstest/releases/tag/v18.11.0),
[.NET Windows support](https://learn.microsoft.com/en-us/dotnet/core/install/windows),
[Windows ICU](https://learn.microsoft.com/en-us/windows/win32/intl/international-components-for-unicode--icu-).
