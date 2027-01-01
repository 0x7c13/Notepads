# Notepads 2.0.0

## Release status

Check the [Microsoft Store](https://www.microsoft.com/store/apps/9nhl4nsc67wm)
or [GitHub Releases](https://github.com/0x7c13/Notepads/releases) for published
versions. Development and CI builds are for testing.

## What's new

- A native Scintilla editor with line numbers, syntax highlighting and language
  selection, automatic indentation, Unicode editing, and left-to-right and
  right-to-left reading order.
- Find, Find All, and replace support literal text and regular expressions.
  The side-by-side Diff view compares the saved baseline with your unsaved
  edits, with line and inline highlights.
- A native Markdown preview follows the source as you edit. Select **Preview**
  on the status bar or press **Alt+P** to toggle split view. You can print
  either the source or the rendered document.
- The old 1 MB file opening cap is gone. Streaming file I/O and the recovery
  journal support larger documents and restore tabs and pending changes.
- Move tabs between windows and personalize the editor in light or dark mode.

## System requirements

Windows 11 **21H2 (build 22000) or later**. V2 has x86, x64 and ARM64 package
targets. Windows 10 devices should stay on a compatible V1 release.

## Upgrade from V1

1. In V1, save important drafts to files and keep a separate backup of important
   documents. Close Notepads normally after saving.
2. Install V2 as an update to the existing Notepads installation so Windows can
   retain its app data. Keep V1 installed until you can update it. Builds with
   a different package identity, such as `Notepads-Dev`, have separate data.
   Offline CI test builds use the production identity. Their installer refuses
   to replace a Store installation. Keep using the original update channel.
3. On the first V2 launch, check that your tabs and pending edits appear if you
   used session snapshots. Check the encoding and line endings before saving
   important files. If a previously opened file is unavailable, reconnect its
   drive or provider, reopen it with the file picker, or use **Save As** to keep a
   recovered draft as a separate file.

The migration imports retained V1 session backups and reuses file grants that
Windows can still resolve. Entries that cannot yet be imported are retained for
retry. The V1.5.6.0 to V2 binary check covers a same-family development
registration update with saved and unsaved tabs, different encodings, file
grants, and restarts. The Microsoft Store update path has its own verification
boundary. See [upgrade compatibility and test scope](v2-upgrade-compatibility.md).

## Known limits

| Area | Boundary |
| --- | --- |
| File size | The document buffer can address up to **2,147,483,647 bytes** of UTF-8 after line-ending normalization. The encoded file on disk can have a different size. Available memory, process architecture, line lengths, and undo history determine the practical editing limit. |
| Editing features | Syntax highlighting pauses if the document exceeds 32 MiB or 200,000 lines, or contains a line over 64 KiB. Diff, selected-line operations, and printing have separate limits. A file that opens can still exceed a feature's budget. |
| Markdown | The source limit for live preview is **4 MiB** of normalized UTF-8. Complex documents can reach rendering limits below that size. Preview supports common CommonMark and GFM constructs including tables, task lists and fenced code, plus images, math, static SVG and selected Mermaid diagrams. HTML support is limited. Full HTML/CSS/JavaScript and the full Mermaid language are outside the supported scope. |
| Files and associations | Windows app permissions restrict access to protected locations and registration for certain file types, such as `.bat` and `.cmd`. Remote Markdown images can make network requests as described in the [privacy policy](../PRIVACY.md). |

See the [README screenshots](../README.md#notepads-20-screenshots) for a tour of
the editor, and [CI and package validation](../CI.md) for the release checks.
The [long-line layout design](v2-long-line-layout.md) records the engineering
tradeoffs behind opening and scrolling long lines.
