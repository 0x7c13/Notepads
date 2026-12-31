# V1 to V2 data compatibility

Released V1 user data is a compatibility contract. A failed V2 import must leave
the V1 index, backup bytes and file grants available for retry. A V1 row is consumed
only after an independently durable V2 adoption. Successful imports must not
resurrect consumed tabs or implicitly overwrite an external file.

## Cross-version binary test

`scripts/Test-V1Upgrade.ps1` consumes an unchanged checkout of tag `v1.5.6.0`,
commit `39a2159ca24d2c04889b651c41889c72a7a9db43`. In an interactive Windows
session, use PowerShell 7.4 or later to create a separate checkout and run the test.

```powershell
git fetch origin tag v1.5.6.0
$v1Checkout = Join-Path (Split-Path $PWD.Path -Parent) 'Notepads-v1-upgrade'
git worktree add --detach $v1Checkout v1.5.6.0
./scripts/Test-V1Upgrade.ps1 -V1SourceRoot $v1Checkout -Platform ARM64
```

After the test finishes, remove the temporary checkout with
`git worktree remove $v1Checkout` if you no longer need it. Removing the
checkout leaves the run evidence in `artifacts/v1-upgrade/`. The `V2BuildRoot`
field in `run.json` identifies the separate V2 build directory under
`%USERPROFILE%\.notepads-build\upgrade`.

The driver exports that commit into a fresh evidence directory, then adds a
test-only V1 entry point. Real V1 RichEdit controls, `SessionManager`, session
models, encoding/EOL utilities, serializer and file writer generate the fixture.
Hashes bind the unchanged compatibility sources to the fetched commit. Storage
and settings are directed into one explicit test-run directory/container; V1
telemetry is disabled. No user document or existing app registration is used.

The V1 x64 .NET Native binary is registered under a unique test package identity.
After it exits, the V2 Release AOT test host updates that same package family
without uninstalling V1. `-Platform` selects V2 x64 or ARM64; ARM64 therefore also
checks preservation across an x64-to-ARM64 registration update. Resources are built
for the private identity. V2 upgrade outputs are isolated from ordinary test hosts.

The V2 host uses the real production importer, native editor, journal, adoption,
checkpoint and file-save implementation. Its 12-document roster covers UTF-8 with
and without BOM, UTF-16 LE/BE, UTF-16 without BOM, UTF-32, Windows-1251, GBK and
Shift-JIS; CR/LF/CRLF, combining text and supplementary Unicode; an unsaved draft,
empty pending text, metadata-only encoding/EOL changes and an unmodified file.

Checks include:

- Exact live text, saved baseline, encoding/EOL, selection, wrap, zoom, tab order,
  selected identity, persisted settings and V1 FutureAccessList grants.
- A file renamed after the V1 checkpoint, and an external file changed after V1
  exits. V2 must preserve external bytes and require confirmation before an
  unverified in-place save; explicit Save As verifies output bytes/BOM/EOL.
- Cancelled preparation, an unavailable backup and adoption-write failure;
  rejected imports remain discoverable and succeed after the fault is removed.
- One durable adoption per row, a complete checkpoint, and two fresh-process
  restarts without duplicate imports, including ordinary maintenance/collection.
- SHA-256 equality of every original V1 index, backup and external file after
  each V2 phase, with preserved evidence before removal of the unique test package.

Each run writes source hashes, build logs, V1-generated expectations, original
data hashes, phase results and post-run data to `artifacts/v1-upgrade/<run>/`.
`run.json` records the source commits, architectures, mode and outcome. A failed
run remains failed; `-ResumeRoot` reuses its build directory for a new attempt.
Prior attempt receipts and data snapshots are retained in `attempt-history`.
The V1 UWP producer uses a completed-data marker and natural process exit (normal
observed status 0/1); crash codes or a failure receipt fail the run. Every V2 phase
must exit with status 0 after its assertions.

## Qualification boundaries

This test updates a development registration. It does not certify a signed
MSIX update, Microsoft Store deployment/signing, a production package identity,
all earlier V1 releases, cloud-provider grants, or power-loss behavior. Those
require separate release QA. It also cannot reconstruct text already lost by
V1's own legacy-encoding fallback or detect every pre-existing corrupt backup:
released V1 backups do not carry V2's content hashes.

## First-release data contract

Once 2.0.0 is released, its persisted recovery envelope, session descriptors,
native baseline/journal framing, setting keys and grant identities become
released-data contracts. Later format changes need versioned readers/migration,
failure preservation and a retained 2.0.0 fixture; the previous allowance to
discard intermediate development formats does not apply to released data.

Keep the first release's generated V2 recovery data and hashes together with its
exact source, native binaries and package identity. Use only evidence bound to
the actual release build for the 2.0.0 golden fixture. Preserve historical
fixtures without regenerating them with a newer writer.
