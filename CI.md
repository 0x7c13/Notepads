# V2 continuous integration

GitHub Actions validates changes and produces unsigned Production Native AOT
packages. Release signing, tagging, publication on GitHub and Microsoft Store
submission happen outside this workflow. Installed-app tests sign a copy with
a temporary certificate on a disposable VM. CI uses no publishing credentials.

## Automatic checks

[ci.yml](.github/workflows/ci.yml) runs on pull request updates, pushes to `master`, merge queues and manual dispatch. Other feature branch pushes are checked through their
PR instead of starting a duplicate run. New runs cancel superseded runs on the same
PR/ref. There are no path filters that could leave a required check pending.

| Job | What must pass |
| --- | --- |
| Managed Tests | actionlint, source/project/package version consistency, release evidence, Python offline package and update feed tests, all pure unit tests, runner/header/localization checks, real-storage recovery tests, isolated metrics-failure processes and architecture guard negative fixtures |
| Native Tests | Release x64 NativeDiff, NativeBidi and RegexText C++ executables, all x64 Markdown Rust layers, x86 Markdown ABI tests and x86/x64/ARM64 Preview installer compilation against inert fixtures |
| Native AOT / x86, x64, ARM64 | Production AOT publish; architecture/package guards; self-contained offline artifact and installer validation; x64 also installs and exercises the Production package |
| E2E Tests | x64 Release AOT App tests, external UI Automation and cross-process drag tests on a hosted interactive desktop |
| Resilience Tests | Dedicated Debug host: optional style/lexer allocation failures, editing/undo recovery and journal integrity |
| CI Gate | Every job above succeeded, including every architecture; failure, cancellation or an unexpected skip fails the gate |

After every required job passes, the gate downloads that run's evidence and
publishes a 90-day `release-evidence` artifact. Its JSON records the workflow
commit SHA, run URL, test job results and evidence artifact names, each
architecture's `.msixupload` SHA-256, and hashes of the included symbol archives
and PDBs. The upload package keeps the matching symbols together with each
architecture's package. Use artifacts from the successful CI run for the
exact commit being released.

Configure **`CI Gate`** as the required branch/ruleset check. Managed Tests and
Native Tests run in parallel first. Only after both succeed do the three Native
AOT architectures, E2E Tests and Resilience Tests start in parallel. A failed prerequisite skips
these heavier jobs and fails the gate. Once started, a job's failure does not
cancel its siblings; the package matrix also continues other architectures when
one fails. Unit fixtures parallelize inside their runner; source and headless
groups share one build.
The desktop job matrix gives E2E and fault injection separate VMs and builds.
E2E runs all default Release App groups from `Test.ps1 -Suite Integration -List`,
plus `UIAutomation`, `DragDrop`, `TabDragging`, `AppLifecycle`, `WindowMoveBroker`,
`MarkdownCoreInterop`, `MarkdownCoreImages`, `Search`, `Diff`, `NativeStorage`
and `SessionResilience`. The lifecycle groups share a separate
Release AOT host with the actual App/bootstrap/router for OS activation tests.
The Debug lane runs only the default fault
group, without repeating ordinary syntax or storage tests; those already run in
the Release `Editor` group. Each desktop runs its groups sequentially. The matrix
does not cancel one lane when the other fails, and CI Gate requires both.
Package jobs do not build the test host again.

The Windows image is `windows-2025-vs2026`, with Visual Studio 2026 18.0+/v145 and
Windows SDK 10.0.26100.0. The shared SDK setup action installs the explicit .NET 10
LTS SDK from `global.json` (10.0.404 baseline), including the net10 runtime required
by Unit and Headless tests. No additional runtime installation is needed. Bootstrap
avoids a remote latest-patch SDK lookup; builds still follow `global.json`'s
roll-forward policy within the 10.0.4xx SDK feature band.
`Initialize-BuildTools.ps1` checks the
actual compiler/UWP library paths and installs missing native components on hosted
runners. NuGet downloads are cached against project/dependency inputs. Build
outputs and test results are never reused across hosted jobs. Dependencies are
centrally versioned, but the repository does not yet lock transitive NuGet
resolution. The runner image itself receives upstream updates.

Jobs that build or test Markdown run `Initialize-RustToolchain.ps1 -InstallMissing`
to provision and verify the exact channel, components and three MSVC targets in
`src/Notepads.Markdown/rust-toolchain.toml`. The dedicated desktop verifies the
same preinstalled policy without installing tools. The Native Tests job also
runs `Test-Rust.ps1 -Layer All` on x64 and `-Layer Interop` on x86. Jobs do
not reuse Cargo build outputs.

`scripts/NativeAot.targets` keeps implicit AOT compiler packs on the selected SDK's
version during restore and rejects stale imported compiler targets before build.
The `Runner` checks reproduce an SDK/old-restore mismatch on all three target
architectures and verify repair through one normal `/restore` invocation.

Workflow permissions are `contents: read`, checkout does not persist credentials,
and external actions are pinned to full commit SHAs. actionlint's downloaded release archive
is SHA-256 verified before execution. The PR workflow does not use
`pull_request_target`, repository secrets or a self-hosted runner.

## Artifacts and package checks

Most artifacts are retained for 14 days, including available diagnostics after failure.
On master pushes the offline ZIPs and release evidence are retained for 90 days.

- `test-results` and `native-test-results`: structured group results, timings,
  test logs and unit TRX results under `artifacts/test-runs`.
- `native-aot-<architecture>`: logs, publish binlog, source fingerprints,
  `results.json`, unsigned bundle/upload package and publishing symbols under
  `artifacts/ci/<architecture>/<run-id>`.
- `notepads-offline-<architecture>` contains the same Production Native AOT build
  and its framework dependencies. Each package job runs `Install.ps1 -CheckOnly`
  without deployment. Failure blocks CI Gate. Only run installers from a
  successful, trusted `master` push in `0x7c13/Notepads`. PR artifacts can have the
  same filenames. See [offline installation and upgrades](docs/offline-updates.md).
- `desktop-<architecture>-<attempt>`: desktop group reports, phase results,
  input-driver evidence, lease/peer protocol diagnostics (including crash reports),
  and package/data preservation reports. Copied application `layout/` directories
  are excluded.
- `ui-test-results`: hosted desktop environment, test/phase results, preservation
  reports and input-driver protocols. Failure diagnostics include an available
  desktop screenshot and recent application/AppModel/deployment event logs.
- `native-fault-results`: the separate Debug host's build log, fault-injection
  results, preservation reports and the same desktop failure diagnostics.

`Build-CI.ps1` creates a unique output directory and requires exactly one fresh
upload package. `Test-AppPackage.ps1` checks the manifest architecture set,
declared executable, WinUI/VCLibs/Store Engagement dependencies/minimum Windows version,
publishing symbol archive, and every packaged EXE/DLL for matching PE architecture
and absence of a CLR header. CoreCLR
and JIT payloads are rejected. The upload package's size and SHA-256 are recorded.
This checks symbol presence, not source indexing or successful crash symbolication.
The managed architecture guard inspects the actual compiled product assembly
before AOT rather than a separate source-only model.

The build targets Windows 11 version 21H2 (build 22000) or later and produces
x86/x64/ARM64 packages. Package assertions enforce this exact desktop minimum,
including rejection of a higher minimum that would exclude Windows 11 21H2.
Generated unsigned packages are validation artifacts. The x64 job
installs a test-signed copy; this does not verify Store certification. Artifacts from a PR remain
untrusted build output and are not automatically promoted to a release.

## Hosted UI and AOT runtime validation

The x64 package job also runs the explicit `PackagedApp` integration group against
the just-built Production upload package. It installs a temporarily signed bundle,
preserving the original identity, manifest and executable. SHA-256 checks verify
that signing changed only signature footprint metadata and that the installed
executable matches the archive. A loose development registration is rejected.

An external driver exercises startup, Unicode editing/saving, cold and warm
Windows file activation, Explorer default-file association, duplicate-file reuse,
new-window preferences before and after restart, normal close/recovery, OS suspend/resume, termination after a
completed suspension, and one-time import of V1 UTF-8/UTF-16 recovery fixtures.
Assertions observe actual editor text through UI Automation, tab membership,
process/window identity, saved file bytes and OS package execution state. Product
test hooks and in-process calls to application activation handlers are not used.

The isolated App tests additionally force startup races found by this work:

- `SessionControllerFileLookupTests` holds a matching imported file while startup
  restores the saved selected tab. File lookup must not replace the saved selection
  or make first-document readiness depend on a different file's I/O.
- `WorkspaceActivationTests` holds recovery and the first activated file, then
  submits another file/command request. Arrival order and final selection must
  survive both barriers. Canceling a close during startup must resume processing;
  actual disposal must settle queued requests even with a file-error dialog open.
- A delayed default blank document must not add a tab or steal selection from a
  file opened while the blank document's journal was being created. The unused
  editor is released; ordinary explicit new-document commands are unaffected.

The page queues only external activation requests. Normal file commands retain
their existing admission/coalescing behavior. Initial navigation enqueues without
waiting, allowing `App` to activate the window; file lookup priority remains
separate from the saved session selection.

`Test-PackagedApp.ps1` refuses non-hosted machines and pre-existing Notepads
registrations, processes or data. Its cleanup removes only its installation and
temporary certificates; cleanup failures fail the test. Evidence under
`artifacts/packaged-app/<run-id>` includes per-case results, driver logs, process
exit codes and failure UIA/screenshot diagnostics, uploaded with `native-aot-x64`.
Normal-close tests reject abnormal process exits even if recovery data is intact.
UWP's close exit code `1` is accepted only for a window the driver requested to
close; that code without a close request, and crash exit codes after one, fail.
Any lingering closed processes are terminated through retained handles with an
explicit exit code; a concurrent crash cannot be accepted as that termination.
The private signing key
is non-exportable and never uploaded. No product installation occurs locally.

Windows `ActivateForFile` tests the OS file activation contract. A separate case
chooses Notepads in Windows default-app settings and verifies the association
before invoking a file's default action in Explorer (the double-click path).
The default-app picker uses keyboard navigation because its immersive window
does not expose UIA descendants on the hosted image. An unexpected initial
handler, picker layout or association readback fails the test.
This does not exercise the Microsoft Store installation/update service.
Migration uses actual V1 data contracts with the installed V2 executable,
not an installed V1 binary upgraded through the Store. These distinctions must
remain visible when reporting a pass.

The automatic **E2E Tests** job uses its own disposable GitHub-hosted Windows VM.
`Initialize-CIDesktop.ps1` verifies an interactive session, enables Developer Mode,
and registers the restored WinUI framework and SDK VC runtime packages. It refuses
to change a local or self-hosted machine. It also removes the foreground-lock delay
on its disposable desktop so the input driver can switch between verified test
windows. An adequate newer framework is retained.
`Test-CIUI.ps1 -Lane E2E` selects all default Release App groups, the external
`UIAutomation`, `DragDrop` and `TabDragging` groups, plus `AppLifecycle`,
`WindowMoveBroker`, `MarkdownCoreInterop`, `MarkdownCoreImages`, `Search`, `Diff`,
`NativeStorage` and `SessionResilience`. `-Lane Faults` selects the default Debug group on a separate
VM. Unsupported configurations or an empty lane fail instead of silently reducing
coverage. The dedicated `--native-faults` phase rejects Release execution because
the native injection hooks are compiled only in Debug.
The hosted driver retains the runner's elevation to arrange the UWP frame. Only
the desktop drag peer uses a SAFER normal-user token with medium integrity; it
records and checks its own privilege state before opening its window. No UAC
split token is required. Retained process handles preserve exact ownership and
exit-code checks, including when observing UWP without administrator rights.
The existing isolated runner then registers and activates only `Notepads.Editor.Tests`.
UI test failures fail `CI Gate`; tests are not silently skipped or retried into
success. Superseded hosted runs may be cancelled because their VM is disposable.

This validates the x64 test host's actual AOT execution and tested UI/input
behavior. It does not certify the packaged Store app or prove ARM64/x86 runtime
behavior. Actual IME behavior, physical high contrast, screen-reader usability,
Store activation and other OS boundaries still need targeted release QA; see the
[coverage boundaries](tests/README.md#isolation-and-the-meaning-of-a-pass).

## Optional self-hosted desktop validation

[desktop.yml](.github/workflows/desktop.yml) additionally provides a **manual**
workflow for a dedicated Windows desktop, including native ARM64 runtime testing.
It is restricted to this repository's
`master` branch and uses the `desktop-tests` environment. It is intentionally
not triggered by pull requests. Only dispatch reviewed commits; do not give this
runner access to personal files, production credentials or other repositories.

Runner setup:

1. Install PowerShell 7.4+, Python 3.11+ on PATH, Git, the .NET 10 LTS SDK from `global.json` (10.0.404 baseline), Visual Studio 2026 18.0+ with
   .NET UWP tools, Windows SDK 10.0.26100.0, and v145 native/UWP tools. Run
   `./scripts/Initialize-BuildTools.ps1` to verify the native toolchain. Install
   rustup, then run `./scripts/Initialize-RustToolchain.ps1 -InstallMissing` to
   provision the checked-in Rust channel, components and three MSVC targets.
   The desktop workflow verifies these preinstalled tools without installing them.
2. Enable Windows Developer Mode and prepare the test package's framework
   dependencies. Use the [test guide](tests/README.md) to validate the isolated App
   tests locally on this runner before enabling workflow dispatch.
3. Register labels `self-hosted`, `Windows`, the actual architecture (`ARM64` or
   `x64`) and `notepads-desktop`. Run the current Actions runner interactively in
   the logged-in user session, not as a Windows service. Keep that desktop
   unlocked and exclusive while tests run.
4. Create the `desktop-tests` environment with allowed branch `master` and
   required reviewer protection. Restrict the runner to trusted workflows where
   runner-group controls are available. Environment rules and branch protections
   are repository settings, not created automatically by this change.
5. Dispatch **Desktop integration**, choosing the runner's native architecture.
   Enable `input-tests` to include external UI Automation and cross-process drag.

The default desktop run executes `Test.ps1 -Suite All`: real Release Native AOT
App tests, headless/native checks, and a separate Debug native-fault lane. The
optional input step runs both external drivers. Desktop runs serialize, and new
dispatches do not cancel running tests midway through preservation cleanup.
An absent/offline matching runner leaves this manual job queued. The automatic
hosted UI job does not require this runner or the `desktop-tests` environment.
Both paths verify preservation of the test package's prior registration and data.

## Reproduce locally

Run from the repository root in PowerShell 7.4+:

```powershell
./scripts/Initialize-RustToolchain.ps1
./scripts/Test-Workflows.ps1
./scripts/Test-AppVersion.ps1
./scripts/Test-CIReleaseEvidence.ps1
python -B -m unittest discover -s .github/tests -p "test_offline_*.py"
python -B .github/tests/compile_offline_installer.py
./scripts/Test.ps1 -Suite All -Configuration Release -Group Runner,Headers,Localization,Storage,MetricsInitialization,MetricsCounter,MetricsDuration,ArchitectureSelfTest
./scripts/Test.ps1 -Suite Integration -Configuration Release -Group NativeDiff,NativeBidi,RegexText -Platform x64
./src/Notepads.Markdown/scripts/Test-Rust.ps1 -Layer All -Target x86_64-pc-windows-msvc
./src/Notepads.Markdown/scripts/Test-Rust.ps1 -Layer Interop -Target i686-pc-windows-msvc

# Production AOT, unsigned upload bundle and symbol/package checks. No deployment.
./scripts/Build-CI.ps1 -Platform ARM64
./scripts/Build-CI.ps1 -Platform x64
./scripts/Build-CI.ps1 -Platform x86

# Dedicated interactive desktop only:
./scripts/Test.ps1 -Suite All -Configuration Release -Platform ARM64
./scripts/Test.ps1 -Suite Integration -Configuration Release -Group UIAutomation,DragDrop -Platform ARM64
```

Run product builds sequentially in one checkout; GitHub matrix jobs use separate
checkouts. Do not substitute an earlier package or `-NoBuild` output for a failed
build. Use the workflow logs and structured reports to distinguish failed checks
from checks that never ran.

## Microsoft Store updates

Use a successful first-attempt push CI on `master`. The package version comes
from the manifest and must match every architecture, use four canonical
components, end in a zero revision and exceed every published package.
No release number, Store submission ID or previous package hash needs editing.

| Manual workflow | Operation | Inputs |
| --- | --- | --- |
| [Store inspection](.github/workflows/store-screenshots.yml) | Read the current Store state | No inputs. Copy the review fingerprint from the successful summary. |
| [Store release](.github/workflows/store-release.yml) | `plan` or `wack` | CI run ID for the current master commit. No Store access. |
| Store release | `create` | Only if no submission is pending. Supply the review fingerprint and `CREATE`. |
| Store release | `manual` | For an Immediate submission, supply its fingerprint and `MANUAL`. |
| Store release | `upload` | Supply the CI run ID, current fingerprint and `UPLOAD-<version>`. |
| Store release | `replace` | Same inputs with `REPLACE-<version>` to replace a pending build at the same version. |
| [Store certification](.github/workflows/store-submit.yml) | `status` | Default. Leave all other inputs empty. Reads the pending submission or last published status. |
| Store certification | `submit` | Only when ready to request certification. Enter the original package CI run ID, verified fingerprint and `SUBMIT-<version>`. |

Replace `<version>` with the full manifest version. Review each operation on
`master` before approving the `store-production` environment. Each write checks
the approval for this run and repeats the Store inspection. The fingerprint
binds the product, published and pending IDs, pending metadata, staging location
and exact ZIP contents. It excludes temporary SAS credentials. Use the new
fingerprint reported after each successful change. If the state changes, inspect
again. Do not edit Partner Center concurrently.

All updates retain the published packages, including older Windows releases.
No staging file is required for an inherited listing. The initial upload uses a
conditional create. Replacements require a matching ETag. Manual publication,
disabled mandatory updates and disabled gradual rollout are required for
package staging and certification. Certification also compares the staged
packages and symbols with the original trusted CI artifacts. Keep these
artifacts available until submission. If they expire, stage a newly verified
build before requesting certification.

For unchanged listings the workflow compares the text and screenshots with
the published record. To authorize changed listings, run
`python -B scripts/store_listings.py <reviewed-export.csv>` locally with the
approved PNG files beside the CSV. Review and commit only the generated
digests in [.github/store-listings.json](.github/store-listings.json).
The package workflow preserves staged screenshots and does not edit text.
Keep the private export and signed URLs out of the repository.

Submission sends one commit request and polls ingestion. If interrupted or
unconfirmed, inspect the status before taking any further action. A successful
request does not mean certification passed. Publishing is a separate manual
decision. No workflow publishes to the Microsoft Store.

## GitHub releases after Store publication

Run [GitHub release](.github/workflows/github-release.yml) on `master` as the
repository owner. For every operation use the **original CI run ID** from the
successful master push that built the Store version. The workflow reads the
version from that commit and requires it to be an ancestor of the checkout.
It does not require Partner Center access. Use a fresh dispatch for each operation.

| Mode | Result |
| --- | --- |
| `plan` | Read-only. Verify the four downloads and preview the generated notes in the summary. For an already released version also check the published tag and asset hashes. |
| `draft` | Create a draft at the CI commit or resume missing uploads to a matching draft. No tag or publication. Review the notes on GitHub and edit as needed, keeping the SHA-256 lines intact. |
| `publish` | Rebuild the verification results and inspect the existing draft. Review the exact notes, commit and four hashes in the summary before approving `store-production`. Only the approved job may publish as Latest. |

The Store catalog and Windows Update retail metadata must agree on a single
public bundle. Distribution can lag in the US market. If the exact version is
unavailable, wait and run a new plan. Microsoft can return HTTP download links.
The workflow checks bytes against both HTTPS digests before opening the file,
verifies the timestamped Store signatures on the bundle and all three MSIX files,
and compares their binaries against the CI ZIPs. It also checks every ZIP receipt
entry and the dependency graph. No installer runs. The catalog and delivery
interfaces can change, so failures stop the release without an unsigned fallback.

For curated highlights, include a Markdown fragment at
`docs/releases/<four-part-version>.md` on master. Otherwise the workflow uses
the **What's new** section of an exact-version `docs/release-<major>.<minor>.md`
guide or up to 20 first-parent product commit titles since the prior stable release.
The [template](.github/release-notes.md) adds system requirements, download and
upgrade instructions, a comparison link and checksums.

Use all three modes before the original CI ZIPs expire. If a draft changes
after review, start a new publish dispatch. An existing tag, an older version,
unexpected assets or mismatched checksums stop writes. If GitHub resets a
draft's tag to `untagged-*`, check its ID and CI commit, restore the intended
tag **on that draft** and save as a draft before retrying. A conflicting title
or target stops creation. Retrying `draft` preserves edited notes and completed
uploads. Only an expected zero-byte `starter` placeholder with no digest can be
removed and retried after the draft is rechecked. Avoid concurrent edits.
The GitHub publication job reuses the existing required reviewer on
`store-production` without requesting an OIDC token or changing the Store.

### Historical CI commits

The [GitHub Releases API](https://docs.github.com/en/rest/releases/releases#create-a-release)
requires workflow write access if the CI commit adds or modifies workflow files
relative to current master. Plan lists the affected files. The original SHA
remains the tag target. Normal releases use only the built-in token.

For that exceptional case, an owner must separately authorize a fine-grained
token limited to this repository with **Contents** and **Workflows** read/write.
Only if needed, configure it as the `RELEASE_WORKFLOW_TOKEN` environment secret
in `store-production`. Do not put it in repository secrets or dispatch inputs.
Creating a new historical draft requires approval of the proposed notes and
hashes, then revalidates them before writing. Publication always requires a
separate dispatch and approval. Only the historical release POST or PATCH uses
the extra credential. Missing authorization stops that operation. Read-only Plan
and resuming missing uploads never require this token.

## Maintenance and rollout

Dependabot proposes weekly GitHub Actions and NuGet updates targeting `master`.
The NuGet scan explicitly includes the root, product solution and standalone
test/tool project directories. The solution includes native `packages.config`,
and project imports include central versions. Action updates are grouped;
NuGet updates remain separate for focused AOT compatibility review. There is
no automatic merge. Update actionlint's version and both checksum constants
together after verifying the upstream release.

Keep the `store-production` environment restricted to `master` with required reviewers.
Store writes must use a new owner dispatch. Never rerun a previous approval.

After changes to runner images or dependencies, verify all three package jobs and
the UI job's actual test reports. Set the required check after it appears.
Provisioning an optional desktop runner, configuring repository protections, signing/versioning policy,
combined release bundles and Store submission remain separate steps. No claim of
cloud execution or runtime coverage should be based solely on local validation.

The old Azure pipeline, tag/release/Store workflow, bulk alert-dismissal workflow,
release templates and screenshot-based setup guide have been removed. Existing
Azure connections, old GitHub secrets and external service settings are not
removed by deleting repository files; maintainers can retire those once no other
project uses them.

References: [Windows runner images](https://github.com/actions/runner-images),
[workflow security](https://docs.github.com/en/actions/reference/security/secure-use),
[manual workflow requirements](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/manually-run-a-workflow),
[Dependabot configuration](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference).
