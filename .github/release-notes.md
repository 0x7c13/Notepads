**[Get Notepads from the Microsoft Store](https://apps.microsoft.com/detail/{product})** · [Screenshots](https://github.com/{repo}#notepads-20-screenshots)

Requires **{windows}** (build {build} or later). On older systems, keep your last compatible release.

## What's new

{highlights}

## Updating Notepads

**Stay on your current installation channel.** Save important drafts to files, back them up and close Notepads before updating. Update in place without uninstalling or resetting the app. Check your tabs and settings after the update.

| Installation | What to do |
| --- | --- |
| Microsoft Store (recommended) | Install or update through the [Store](https://apps.microsoft.com/detail/{product}). It handles dependencies and updates. |
| Microsoft Store-signed package | Open `{bundle}` with App Installer. One download covers x86, x64 and ARM64. Windows may need to download missing frameworks. |
| Offline testing | Choose one `_Offline.zip` for your architecture. Use x64 for most Intel or AMD PCs, arm64 for Windows on Arm, or x86 for the 32-bit build. Each ZIP includes the required frameworks. |

## Installing or updating from an offline ZIP

**Offline updates are manual.** Use a higher four-part version of the same architecture. The installer cannot replace a Store installation.

1. Save your work and close every Notepads window.
2. Extract the entire ZIP into a **new, empty local folder** with a short path. Avoid linked or cloud-synced folders. Never overwrite an earlier extraction.
3. Double-click `Start.cmd`. If Developer Mode is off, Windows will ask for administrator approval to enable it.

Keep the ZIP so you can retry with the same files if installation is interrupted.

[Offline update recovery](https://github.com/{repo}/blob/master/docs/offline-updates.md#if-an-update-fails) · [Full changelog](https://github.com/{repo}/compare/{previous}...v{version})

<details>
<summary>Verify downloads with SHA-256</summary>

```text
{checksums}
```

</details>
