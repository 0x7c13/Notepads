# Install or update Notepads

**Stay on the channel you already use.** You can update without uninstalling.
The ZIP installer refuses to replace a Store installation.

| Where you installed Notepads | How to update |
| --- | --- |
| Microsoft Store | Use Store updates. V2 requires Windows 11 build 22000 or later. Windows 10 stays on a compatible V1 release. |
| Offline test ZIP | Run `Start.cmd` from a newer ZIP. Updates are manual. |

## Offline ZIP

1. **Get the ZIP.** Choose `Notepads_<version>_<architecture>_Offline.zip`
   from [GitHub Releases](https://github.com/0x7c13/Notepads/releases).
   For testing a development build, use `notepads-offline-<architecture>`
   from a successful `master` push in the official `0x7c13/Notepads` repository.
   For an upgrade, keep the same architecture and check that
   the four-part version in `README.txt` is higher. A newer run can have the same version.
   Pull requests can produce identical filenames. Never run their installers, even with `-CheckOnly`.
2. **Install or update.** Save important work and close every Notepads window.
   Extract the entire ZIP to a new, short local path outside linked or synced
   folders. Double-click `Start.cmd`. If Developer Mode is off, enabling it
   requires administrator approval. For an older installation that runs from
   its extraction folder, back up drafts before confirming migration.
3. **Verify.** Reopen Notepads and check drafts and settings. Windows now
   runs a copy under `%LOCALAPPDATA%\Programs\Notepads\versions`. You can
   delete the new extraction. Keep the ZIP for retries and optional cleanup.
   CI downloads expire. Release assets remain available independently.

### If an update fails

Keep your files and close Notepads. After an interruption, rerun the same ZIP.
**Do not uninstall or reset Notepads.**

<details>
<summary>Other errors and recovery steps</summary>

| What happened | What to do |
| --- | --- |
| You ran the same ZIP twice | An exact match is safe to rerun. It checks the installed copy without re-registering it. |
| The ZIP was incomplete or damaged | Extract a fresh copy from the trusted ZIP into an empty folder. |
| The same version has different files, or an older version was selected | Get a higher version of the same architecture. |
| Windows reports only `DependencyIssue` | Close the app and rerun the same ZIP to repair missing frameworks. |
| An old extraction is missing `bundle.json` | Restore the original trusted ZIP at its original path without overwriting existing files. |
| A managed receipt is missing or Windows still reports a problem | Keep all copies and investigate the error before retrying. |

</details>

<details>
<summary>Optional checks, disk cleanup and removal</summary>

To verify files and dependencies without installing, run this from the
current trusted ZIP's extracted folder.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -CheckOnly
```

After verifying your drafts, you can remove older managed copies with this command.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -NoLaunch -CleanPrevious
```

Checks and cleanup do not repair dependencies. Cleanup skips unknown folders,
legacy extractions and staging folders. It reports busy or damaged copies and
can still remove other verified copies. If interrupted, rerun cleanup from the
current ZIP even if an old manifest is gone. Avoid changing registration during
cleanup. Leave unrecognized folders and folders without receipts alone.

If you intend to uninstall, back up your work first. Cleanup requires an active
installation. Windows Settings can remove app data but leave loose files behind.
After removal, confirm the app is unregistered and closed before deleting only
the installer-created version folders you recognize.

</details>

<details>
<summary>Maintainers only · planned signed GitHub edition</summary>

The signed edition is a separate package family. It cannot automatically
inherit Store drafts or file permissions. The planned online entry is a
stable `.appinstaller` link. Offline users would run `Install.exe` from
a newer signed ZIP. Neither mechanism is enabled by this rehearsal.

Tab transfers require the same edition and build. For other editions, save
and open the file instead. A failed transfer keeps the source tab open.

## Local rehearsal for the separate GitHub channel

This tooling runs manually on Windows with Python 3.11+, the GitHub CLI, Windows
SDK 10.0.26100.0 and the repository's VS 2026 C++ build tools. It does not alter
the Store submission or deploy to a website.

1. Use the run ID and full commit SHA of a successful first-attempt `master` push
   CI. Choose new output directories. For the native installer build, avoid
   percent escapes such as `%20` anywhere in the output path. The linker can
   decode them again, so the build script rejects these paths before writing.
   Downloaded artifacts are cached by run and verified by digest. The scripts
   never execute scripts from the downloaded ZIPs.

   ```powershell
   python -B scripts/offline_plan.py --run $run --sha $sha --output artifacts/preview
   ./scripts/Build-OfflineInstaller.ps1 -Preview -Payload artifacts/preview -OutputDirectory artifacts/preview-build
   python -B -m unittest discover -s .github/tests -p "test_*.py"
   ```

2. The plan repackages x86, x64 and ARM64 under `Notepads.GitHub`. It reindexes
   the primary PRI, compares the detailed resource maps, retains the Markdown
   asset broker and changes the display name, alias and protocol. It checks the
   dependency graph and the exact MSIX bytes in the bundle. The output includes
   a local unsigned bundle, dependencies, hashes and `Notepads.appinstaller.preview.xml`.
   The preview uses a reserved invalid domain. Preview launchers can only verify
   inputs with `--check`. They cannot install and must reject unsigned payloads.

3. For a future signed release, rerun the plan with `--publisher` set to the exact
   stable ASCII certificate subject of the GitHub channel. Sign and timestamp a copy
   of the bundle externally. Keep the entire original plan directory with the
   signed bundle. A rebuild from the same CI run can produce different MSIX
   bytes and requires a new signature. Do not repack the inner files. The preview
   publisher and the Store publisher are both unsuitable for this step. CI
   binaries produced before GitHub-specific protocol and alias support are
   accepted only for previews. For the first public feed use `--initial`.
   For subsequent versions supply the last published descriptor as below.

   ```powershell
   python -B scripts/offline_feed.py --plan $plan --signed-bundle $signedBundle --origin $httpsBase --output $feed --previous $previousDescriptor
   ./scripts/Build-OfflineInstaller.ps1 -Payload (Join-Path $feed $version) -OutputDirectory $installerBuild
   ```

   Use a stable HTTPS base with a DNS hostname, no explicit port and a trailing
   slash. Path segments may contain ASCII letters, digits, underscores and hyphens. Staging rejects a preview identity,
   untrusted signatures, a missing bundle timestamp, changed inner packages and
   dependency mismatches. It writes a local `Notepads.appinstaller` and a versioned
   payload folder. Keep the private `installer-input.json` receipt beside the
   folder for local builds only. Host only the descriptor and the versioned
   folder. Never sync the entire staging directory. The installer build checks the complete set of
   payload files against it and pins the actual signed file digests.
   Sign and timestamp each native `Install.exe` separately. Verify each signed
   launcher with the SDK's `signtool verify /pa /all /tw Install.exe` and stop
   on any nonzero exit code, including timestamp warnings. For each native
   architecture the intended ZIP contains that launcher, the unchanged signed
   three-architecture bundle and the exact files in the receipt's `dependencies`
   list for that architecture, including its neutral packages. Regenerate older
   plans that lack these lists. Preserve relative paths. Do not include Store upload
   packages, symbols, credentials or licenses issued for an organization.

4. Test the matching signed launcher on real x64 and ARM64 devices. The x86
   package remains in the bundle and is compile-checked. The native launcher
   requires matching host architecture, so do not offer the x86 launcher as
   a Windows 11 fallback. Use a short path on a local drive outside linked or
   cloud-synced folders. Avoid mapped drives and `subst` aliases. Run the silent check from the extracted folder.

   ```powershell
   $check = Start-Process -FilePath .\Install.exe -ArgumentList '--check' -WindowStyle Hidden -PassThru -Wait
   if ($check.ExitCode) { throw ('Offline verification failed (0x{0:X8})' -f $check.ExitCode) }
   ```

   This checks local files and Windows trust without deployment. Install only
   on an authorized test device. Signature validation uses cached trust and
   revocation data even when connected. Missing or stale data can prevent
   installation. Do not disable certificate checks. The installer uses normal
   Windows package deployment with local dependencies and no forced shutdown.

### Before enabling distribution

- Clear redistribution rights for every shipped binary and framework. Verify
  Store Engagement behavior without a Store identity, shell associations, the
  Markdown broker and coexistence with Store and Dev installations.
- Verify disconnected installation, an in-use app, failed updates and draft
  recovery on real Windows 11 devices. Test legacy registration separately.
  Cross-family migration still needs explicit export and import with user
  confirmation and renewed file access grants.
- Rehearse online A → offline B → online C and offline A → online B → automatic C.
  A manual bundle install alone does not establish a subscription. Confirm the
  update source after any manual upgrade. Keep the signed bundle format for every
  update and raise both bundle and payload versions together.
- Verify MIME types, redirects, HEAD/GET lengths, range requests and content
  hashes on the actual host. Expose the stable descriptor only after the
  versioned payload is available. Check the actual Store availability of the
  matching version before any GitHub release. Neither packaging script publishes.

See [MSIX updates](https://learn.microsoft.com/en-us/windows/msix/app-package-updates),
[App Installer settings](https://learn.microsoft.com/en-us/windows/msix/app-installer/update-settings),
[hosting requirements](https://learn.microsoft.com/en-us/windows/msix/app-installer/troubleshoot-appinstaller-issues)
and [PRI indexing](https://learn.microsoft.com/en-us/windows/uwp/app-resources/makepri-exe-format-specific-indexers).

</details>
