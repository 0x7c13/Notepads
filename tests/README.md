# Notepads tests

Use `scripts/Test.ps1` from the repository root. [CI.md](../CI.md) owns workflow
configuration, runner setup, Production package checks and hosted reproduction.

| Project / host | Purpose |
| --- | --- |
| `UnitTests` | Pure production logic; no files, native libraries, UI or services; independent xUnit fixtures parallelize. |
| `IntegrationTests` / Headless | Real storage, process-isolated metrics faults and architecture checks. |
| `IntegrationTests` / App | Actual production pages, resources, native editor and workspace workflows in an isolated Windows package. |
| `IntegrationTests` / Lifecycle | Real instance router, App/bootstrap and OS prelaunch/suspend/activation; same isolated package and storage boundary. |
| Integration `Support` and scripts | Native C++ oracles, external keyboard/UIA/drag drivers and the hosted installed-app driver. |

## Run the relevant checks

```powershell
./scripts/Test-CIReleaseEvidence.ps1            # Synthetic package/symbol/run binding; Windows and Linux
./scripts/Test.ps1                              # Fast default: Unit
./scripts/Test.ps1 -Filter 'FullyQualifiedName~DocumentOperation'
./scripts/Test.ps1 -Suite Integration -List |
    Format-Table Group,Profile,Platforms,Default,Configuration,Performance -AutoSize
./scripts/Test.ps1 -Suite Integration -Group Documents,Clipboard -Platform ARM64
./scripts/Test.ps1 -Suite Integration -Group Documents -Platform ARM64 -NoBuild
./scripts/Test.ps1 -Suite All -Platform ARM64    # Default correctness matrix
./scripts/Test.ps1 -Suite Integration -Group NativeFaults -Platform ARM64
./scripts/Test.ps1 -Suite Integration -Group LongLines -Platform ARM64
# Opt-in 48-row performance samples; generated HTML needs no external files:
./scripts/Test.ps1 -Suite Integration -Group LongLinePerformance -Platform ARM64 -TimeoutSeconds 600
# Optional original reproduction (UTF-8, 324379-byte line at zero-based row 446):
./scripts/Test.ps1 -Suite Integration -Group LongLinePerformance -Platform ARM64 -TimeoutSeconds 600 `
    -LongLineInputPath 'C:\path\chrys-feature-atlas.html'
./scripts/Test.ps1 -Suite Integration -Group TabDragging -Platform ARM64
# Explicit idle-desktop check; restores the original Windows display scale:
./scripts/Test-TabDragging.ps1 -Platform ARM64 -ShadowsOnly -ScalePercent 100,125,150
```

Release Native AOT is the normal App/E2E configuration; `NativeFaults` always
uses Debug. App builds need 2026 18.0+ UWP/native build tools and the .NET 10 LTS SDK in
`global.json` (10.0.404 baseline; also supplies the Unit/Headless net10 runtime); [source setup](../CONTRIBUTING.md#how-to-build-and-run-notepads-from-source)
also supports Build Tools without the IDE. `tests/Tests.slnx` contains both projects; Headless and App outputs
are separate. The runner selects matching product assemblies for architecture checks.

Unknown groups and empty Unit filters fail. `-NoBuild` verifies source,
configuration, platform and binary identity rather than accepting stale outputs.
Results/durations live in `artifacts/test-runs`; App phase, exit and preservation
receipts live in `artifacts/isolated-uwp`. Free-form PASS counts are not coverage.
Use `-List` for defaults: desktop, package and performance groups are explicit.
Hosted E2E CI also runs the explicit `MarkdownCoreInterop`, `MarkdownCoreImages`,
`Search`, `Diff`, `NativeStorage` and `SessionResilience` App groups.
The list also shows supported platforms. App/isolated phases support x86, x64
and ARM64. Lifecycle and physical desktop drivers currently support x64/ARM64;
the hosted installed-app driver requires x64. Unsupported group/platform pairs
are rejected before any build, identity check or test starts.
`NativeDiff`, `NativeBidi` and `RegexText` always run x64 executables regardless
of the selected app platform.
App/desktop runs serialize behind a shared mutex; run physical input and A/B
measurements on an idle desktop, with no concurrent builds during A/B.

## Coverage map

| Change area | Primary checks |
| --- | --- |
| Encoding/BOM/EOL, language, indentation policy, filenames and search URLs | Unit; `Editor`, `NativeStorage`; `Persistence` for file decoding, multilingual auto detection and late-error fallback |
| Per-document indentation status/menu, metadata-only overrides, conversion undo, YAML, selection and session/window transfer | `Editor`, `WorkspaceCommands`, `WindowMove`; Unit recovery metadata |
| Reading aids (including occurrence refresh/reuse across width-only reflow), Find All results and selected-line sort/dedup undo/cancellation | `WorkspaceCommands`, `Preferences`; Unit line operations; `UIAutomation` for physical Ctrl+Enter/Escape from result/editor/query focus and Diff over existing results |
| Document admission/cancellation, recovery schema and authority | Unit; Headless `Storage` and metrics-failure groups |
| Open/save/save-as/save-all, reload/revert, manual content reversion/dirty indicators, external file changes, editor insets | `Documents`, `FileOpening` |
| Find/replace, Go To, clipboard, native edit commands | `EditingUI`, `Clipboard`, `ClipboardRejectedCut`, `Editor`, `Search` |
| Syntax, native Diff, ICU regex and failures | `Editor`; focused `Syntax`, `Diff`, `NativeDiff`, `RegexText`, `NativeFaults` |
| Tabs, content-derived titles, selected reorder attachment, transfer admission and pending availability | `WorkspaceCommands`, `Activation`, `Workspace`; Unit title/drag geometry |
| Prelaunch, first-paint restore, new-window protocol, process routing, live window preference, delayed activation/shutdown foreground | `AppLifecycle` (explicit locally; E2E CI) |
| Move tab to new window: live undo/selection, draft/file/Diff state, pending content equality, cancellation; real ValueSet broker, duplicates and replay retirement | `WindowMove` (default); `WindowMoveBroker` (explicit locally; E2E CI) |
| Preferences (defaults, persisted values, Tab), grayscale defaults and internal ClearType, themes/accent, zoom/language, view modes and accessible actions | `Preferences*`, `Appearance`, `ZoomLanguage`, `ViewModes`, `EditingUI` |
| Session restart/import, primary snapshot close, secondary Save/Discard/Cancel with snapshots on/off, transfer, persistence and recovery | `Workspace*`, `FileOpening`, `WindowMove`, `Persistence`, `Leases`, `SessionResilience` |
| First-paint restore, two-axis pixel scrolling/animation, wrap, Diff sync and tab reattachment | `ScrollRestoration` |
| Long physical-line retention, exact geometry, cold selected rows, background completion/failure/cancellation and width repair | `LongLines` (default, generated); `LongLinePerformance` (explicit samples, generated or explicit external input) |
| RTL/LTR shaping, geometry, navigation, selection, undo and direction persistence | `NativeBidi`, `Bidi`, `ReadingOrder`, `AutomationNavigation` |
| Real keys/clicks, TSF typing, UIA ranges, raster and cross-process dragging | `UIAutomation`, `DragDrop`; `TabDragging` for rail, modifier clicks, keyboard focus, release continuity/stacking, drag-back, cancellation, RTL/Equal overflow and actual workspace moves |
| Native Markdown preview, incremental UTF-8 source updates, wrapped viewport mapping, images, math, selected Mermaid diagrams and disposal | `Markdown`, `MarkdownViewportRefresh`, `WorkspaceCommands`, opt-in `MarkdownRendering` for Mermaid, math and YAML, and Unit dirty-span differential tests. Run `scripts/Test-Markdown.ps1 -Platform x64`, `x86` or `ARM64` for real input/clipboard and Light/Dark captures |
| Status bar preview toggle, Diff availability, compact encoding labels and accessible names | `WorkspaceCommands` |
| International keyboard shortcuts (Polish AltGr and left Ctrl+Alt emulation) | Explicit `scripts/Test-InternationalKeyboard.ps1`; requires an idle desktop, isolated Release AOT host and physical input ownership |
| DPI geometry / actual Windows scale transitions | `DpiLayout` / opt-in `DisplayDpi` |
| Installed Production launch, file association, windows, suspension and V1 data import | Hosted-only `PackagedApp` |
| Released V1 writer to V2 native recovery, same-family development-registration update and source preservation | Explicit `scripts/Test-V1Upgrade.ps1`; [scope and reproduction](../docs/v2-upgrade-compatibility.md) |
| Localization, notices, package content and dependency boundaries | `Localization`, `Headers`, `Package`, `Architecture` |
| Runner ownership, toolchain/offline integrity, native package architecture/framework validation, AOT restore after SDK updates, CI export and registration boundaries | `Runner` (inert OS/install fixtures; real SDK restore) |

`*` denotes a family for orientation, not a selectable wildcard; use exact group
names from `-List`. Markdown App and Lifecycle hosts consume the same-checkout
`src/Notepads.Markdown` projection, native UWP component and Rust core described
in CONTRIBUTING.md. Unit and Headless hosts remain independent of that native
build chain. With the pinned Rust toolchain installed, run:

```powershell
./scripts/Test.ps1 -Suite Integration -Group Markdown -Platform x64
```

`-NoBuild` identities include the module's Rust/C++/IDL/XAML/build inputs and the
actual app recipe payload. They reject stale source and changed native assets.
Recipes require exactly one current native DLL, WinMD, PRI and template; the
module asset list also permits the managed projection used by Debug builds.
Unexpected assets in the module deployment namespace and invalid or duplicate
package destinations are rejected; other app dependencies remain permitted.
A private Markdown NuGet feed is not required.
Native image decoding, font observation and the real pre-frame reading/resource
interleaving run through `Test.ps1 -Suite Integration -Group MarkdownCoreImages`.
Rust core, interop, SVG, math and diagram layers can be checked independently
through `src/Notepads.Markdown/scripts/Test-Rust.ps1 -Layer <name>`; see the
module README. App tests explicitly enable the diagnostic native variant.

Long-line functional regressions use generated data and do not read any ambient
`long-line-input.html`. The explicit performance group generates versioned HTML
with a 324,379-byte physical line plus repeated/distinct 48-row fixtures. Only
`-LongLineInputPath` selects an external input; the preserving runner copies it
into its fresh run directory, verifies SHA-256 and records `long-line-input.json`
beside its phase receipts. The source file is never modified or committed.
External files must have at least 484 LF-separated lines and the specified long
line at row 446. Reports identify generated/external input and its SHA-256;
generated samples are not measurements of the private reproduction. See
[the layout contract and coverage limits](../docs/v2-long-line-layout.md).
The performance group also emits three `FOLLOWUP` trials per fixture and mode
(five fixtures, four modes, 60 samples) for saved nonzero-X restoration and
covered/cold multi-stream selections. It records
first correct native paint, layout/pump settlement, rebuild/adoption counts,
process and stage CPU, GC pause and sampled private memory before reference
verification. The default correctness group covers their saved-anchor,
caret/selection, EOF, UTF-8 and multi-phase invariants without timing thresholds.
Markdown UI tests are grouped into `Core`, `Rendering`, `Host`,
`Synchronization`, `Performance` and `Support` directories.

After building the current App host above, run the focused Diff queue/session
restore/code-font regression:

```powershell
./scripts/Test.ps1 -Suite Integration -Group MarkdownHostStateRepair -Platform x64
```

The ordinary `Markdown` group also exercises caret/scroll arbitration: exact
collapsed preview selection and visible marker after source navigation, native
Ctrl+Up/Down commands at interior/edge/no-op positions, and coalesced order.
These native commands do not replace physical wheel/thumb testing. This host
requires matching native DLL, WinMD and projection for the current selection-origin
getters; the same source build supplies the Markdown DLL, WinMD and projection.

The interpolation endpoint fixture waits for an arranged positive scrollable
extent before its single RevealRange requests. Native Ready/Published can precede
XAML extent arrangement; this setup guard does not change the formula, pixel
tolerances, request count, rejected-input checks or selection/focus assertions.

The opt-in groups `MarkdownCoreReading`, `MarkdownSourceViewport`, and
`MarkdownViewportInterpolation` expose the component reading cases,
native display-row/fraction and pending-wrap checks, and actual public viewport
interpolation respectively. Use the same `Test.ps1 -Suite Integration -Group`
entry point and an exact current App build. Interpolation and physical motion
need a visible foreground test window. UIA rectangles check presented geometry;
they do not prove compositor pixels or smooth motion. Keep original failed
runs when correcting a test oracle or retrying a hidden window.

The focused phase uses the same isolated package and data; it requires an available
desktop just like the ordinary Markdown App tests. Build the current Release
App host with the `Markdown` group before using `Test-Markdown.ps1`; the driver verifies
its source/binary identity and refuses stale builds. It preserves supported
clipboard formats, refuses unsupported existing formats before writing, and
requires an idle desktop for physical keys and selection.

Focused host groups include `MarkdownBrokerNotes`, `MarkdownHostIo`,
`MarkdownSourceFind`, `MarkdownScrollSyncMenu` and `MarkdownDisclosures`.
`MarkdownDisclosures` runs the same nested callout/HTML disclosure, UIA reveal
and scroll supersession regression as the default `Markdown` group. Its viewport
assertion waits for the expanded XAML extent and a frame at the actual offset;
it does not wait for the expected scroll position or weaken the final assertion.
Use `MarkdownRendering`
for Mermaid, math and YAML, and `MarkdownHtmlControls` and `MarkdownHtmlTables`
for projected HTML. Other opt-in groups include `MarkdownSelectionStability`,
`MarkdownViewportGeometry`, `MarkdownResourceDeferral`, `MarkdownThemeWidth`,
`MarkdownCoreHighlight` and `MarkdownCoreInterop`. The latter runs the native
controller, preview ticket and managed image provider diagnostics.
`MarkdownViewportGeometry` requires an actual Windows display scale of 100%.
`MarkdownJsonStartup` generates its own input files. The `--markdown-startup-perf`,
`--markdown-lab-edit-replay` and `--markdown-lab-viewport-highlight` phases
require a staged private Lab fixture.
`MarkdownCoreImages` covers SVG worker execution, cancellation before startup,
shutdown and retained owner release and recovery. Standalone SVG font sessions
and permanent isolation faults still require separate validation. See the
[Markdown test guide](../src/Notepads.Markdown/README.md).

`TabDragging` also checks the last tab's viewport-edge shadows during preview,
Escape cancellation and reorder settlement, with and without overflow in both
themes. Pixel samples verify that the vacated slot retains its bottom shadow,
neighbors do not acquire a double shadow, and cancellation restores the selected
edge. The explicit `-ShadowsOnly -ScalePercent` run repeats those cases at actual
Windows display scales; it requires a current Release AOT test build and an idle
desktop. Screenshots and observed visibility/DPI are retained with the drag report.
Choose scales offered by the display; 200% can also be requested when available.

`Test-InternationalKeyboard.ps1` temporarily loads Windows' Polish Programmers
layout in the owned test window, verifies `ł/Ł` through native and UIA text, then
restores the original layout and unloads only the layout it introduced. It does
not edit the user's language list. It also checks Ctrl+A/Backspace/Undo and the
diagnostic log shortcut, Ctrl+Shift+F12. Other international layouts and IMEs
still require their own coverage.

NativeBidi uses production native code with independent whole-paragraph DirectWrite
geometry and WIC pixel references. It covers Unicode byte/UTF-16 boundaries,
shaping/fallback, bounded drawing-layout reuse/eviction, wrapping, visual navigation,
rectangles, immutable foregrounds,
color glyphs, clipping/transforms, DPI, font-quality transitions, gutter geometry,
viewport bounds/animation clocks and undo notifications.
The Scintilla 5.6.7 checks also cover compact position precision on million-byte
lines; `Editor` exercises the new UpdateUI fields, empty rows, control-character
representations and parallel wrapping in the actual UWP component.
The opt-in `SmoothScrollPerformance` group also records three 600-paint batches
for ASCII, short/long CJK and wrapped CJK, including CPU, memory and notification
counts. The fixtures install the application's plain-text language configuration
and require completed styling before measuring steady scrolling. These observations
add about a minute at 120 Hz and are not timing gates.
Regular CI also requires an optimized **262,144 UTF-16-unit** dense LTR paragraph:
bounded beginning/middle/end samples check navigation, selection and panned pixels.
The complete lazy navigation index is built; native fallback remains separately tested.

App tests exercise the real adapter/control, including immediate post-edit queries,
first paint, restore, rectangles, language, accessibility and focus. External tests
add physical input and independent UIA/pixel observations. Font-quality raster
checks cover transparent/opaque Light/Dark, compatible buffers, mode round-trips,
ClearType selection and the editor's native background opacity. Internal mode
switches preserve hidden/Diff state, selection, undo and a legal RTL viewport.
The restart check uses a new process with a legacy ClearType value in storage.
These checks do not
require ClearType to differ on systems configured for grayscale pixel geometry.
These layers complement each other: NativeBidi does not compile `Editor.cxx` or
the TSF bridge; App `TypeText` uses native paste, so neither is proof of TSF keyboard handling.
Physical typing also queues a selection shortcut and character together, checking
exact text, caret and one-step undo without relying on paint/idle to synchronize TSF.
`scripts/Test-ImeComposition.ps1` additionally requires installed Microsoft Pinyin
and English input profiles plus an idle desktop. It drives actual composition,
Space/Enter/Esc/Shift, language switching (including Win+Space), grouped undo/redo,
Unicode selection replacement, focus loss, document replacement and disposal.
Language switching cancels pending input; Shift's English commit is preserved.
It replays durable checkpoints and compares unchanged behavior with RichEdit;
RichEdit's differing language-switch behavior is recorded separately. Its
`-ObserveOnly` mode records behavior without claiming regression verification.
`-Workspace` instead exercises the production MainPage, automatic/fixed draft
titles and enabled session snapshots, with spaced typing and immediate undo.

## Isolation and the meaning of a pass

- Local App/desktop tests register only `Notepads.Editor.Tests`, use private GUID
  data/settings, restore prior registration, verify existing test data/grants and
  validate process identity before cleanup. Ordinary phases, including cleanup,
  wait for the runner's PID/creation-time acknowledgement before executing.
  Lifecycle decline additionally requires
  the framework shutdown event and actual exit matching an independent framework
  control; pending-presentation checks use owned windows and the real App helper.
  Pending broker calls stay session-owned through cleanup. If one never settles,
  its isolated registration stays fenced against replacement by later runs.
  A private test protocol contract permits direct AUMID activation without
  registering the product URI scheme; protocol entry requires an explicit run marker.
  Production/Dev apps and user sessions
  stay outside this boundary. Ordinary hosts must exit cleanly; the drag peer is
  deliberately terminated by cleanup, so its natural exit is not verified.
- Foreground bootstrap acts only on verified owned windows, with guarded caption
  fallback. It never minimizes unrelated apps. Liveness, idle input, foreground,
  child focus and hit targets remain required; interruption stops input rather
  than reacquiring focus mid-gesture. Initial drag mouse-down still lacks the
  actual-cursor recheck used at release; concurrent user input is not supported.
- Hosted-only `PackagedApp` tests the actual temporarily signed Production bundle,
  installed executable and OS entry points. It refuses existing product state
  and removes its package/certificate afterward. Store deployment/update and an
  actual installed V1-binary upgrade are not covered by V1 data fixtures.
- Clipboard/picker/MRU/launcher/printing tests exercise production policy and
  controlled boundaries; they do not certify every OS dialog, permission/provider,
  external application, printer, clipboard history or MRU persistence behavior.
- `native-bidi.json` records optional capabilities as `verified`, `skipped` with
  reason, or `not_run`. A capability skip does not fail CI Gate or imply coverage;
  failed assertions still fail the job. Forced Context4 rendering on a newer OS
  does not establish old-Windows runtime support.
- Native DPI simulation and `DpiLayout` do not change Windows display settings.
  `DisplayDpi` does: it requires one display and standard scaling, rejects custom
  scaling, waits for events/paint and restores in `finally`. Interruption may
  require manual restoration from `display-settings.json`; cleanup failure fails.
  None of these establishes multi-monitor behavior, actual IME or Narrator usability.

```powershell
./scripts/Test.ps1 -Suite Integration -Group UIAutomation,DragDrop -Platform ARM64
./scripts/Test.ps1 -Suite Integration -Group DpiLayout -Platform ARM64
./scripts/Test-EditorDpi.ps1 -PreflightOnly
# Explicitly changes the desktop scale; excluded from defaults and hosted CI.
./scripts/Test.ps1 -Suite Integration -Group DisplayDpi -Platform ARM64
```

## Performance and test design

`BidiPerformance` records load/first-paint, input, navigation, selection, scroll,
wrap/resize and memory through disposal. `SmoothScrollPerformance` measures retained-row
pixel paints, animation CPU and disposal memory. NativeBidi `--performance` adds the broader
256K matrix and scaling observations. Compare matched builds with interleaved A/B
runs. Prepared-document timings exclude activation/disk and are not key-to-photon
latency; sampled memory is not an allocation profile or proof of leak freedom.
External benchmark drivers can request `PerformanceTestWindow`'s isolated readiness
handshake to acquire foreground before timers start; ordinary runs need no handshake.
Private `--scroll-cadence` diagnostics use copied inputs for rendering/paint cadence,
off-thread memory sampling and multi-editor retention. Callbacks are not presented frames;
disposal snapshots must allow XAML/native retirement before drawing reclamation conclusions.
`Test-AppLifecycle.ps1 -PerformanceRounds 4` alternates normal process startup and
forced prelaunch/suspend/reuse on one Release AOT build. Preparation CPU/memory are
reported separately. CPU admission reads processor utility with PDH's language-independent English counter lookup;
provider errors or invalid samples fail explicitly. This measures native paint/next render, not GPU presentation,
true cold disk caches or Windows' automatic prelaunch frequency.
`WindowMovePerformance` measures state-reader acquisition and bounded export for 1 KiB/8 MiB histories,
plus actual broker moves and process memory before/after capture, disposal and collection. Process peaks include fixture setup.
Correctness tests have no machine-dependent performance pass/fail threshold.

Protect observable contracts with independent expectations and a reproducer for
product fixes. Avoid mirrored implementation tests, arbitrary settling sleeps,
weakened guards and coverage-only assertions. Observe first-paint state without
queries that repair it; equal-value setters must not be awaited as new paints.

## Copyright header checks

```powershell
./scripts/Test-Headers.ps1                      # No build or UI
./scripts/Test.ps1 -Suite Integration -Group Headers
```

`Headers` checks tracked and new nonignored C#/C/C++/IDL/inc/PowerShell/Rust sources,
plus registered XML and the Markdown module projects/resources.
The first-party banner has 93 hyphens, no leading indent and two spaces before
the copyright/license text. The application uses LICENSE.txt and one blank line
afterward. The Markdown module keeps its original LICENSE banner and existing
spacing. Preserve existing years; BOM and LF/CRLF are accepted. This checks
headers, not body formatting.

[HeaderPolicy.json](IntegrationTests/Support/HeaderPolicy.json) owns exact upstream
exceptions, protected notice hashes and license hashes. Markdown source roots
use their own license path; declared upstream vendor subtrees retain their
original notice formats and protected source-license files. The complete module
is never excluded. No automatic hash refresh is allowed. Reviewed
renames/upstream upgrades update the policy deliberately. XML/XAML/resources require notices only where registered.
Private Git fixtures verify real enumeration and rejection, including ignored/new
files, damaged notices, stale exceptions and missing licenses, without UI or builds.
