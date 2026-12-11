<p align="center">
  <img width="128" align="center" src="src/Notepads.App/Assets/appicon_ws.gif">
</p>
<h1 align="center">
  Notepads
</h1>
<p align="center">
  A modern, lightweight text editor with a minimalist design.
</p>
<p align="center">
  <a style="text-decoration:none" href="https://www.microsoft.com/store/apps/9nhl4nsc67wm">
    <img src="https://img.shields.io/badge/Microsoft%20Store-Download-orange.svg?style=flat-square" alt="Store link" />
  </a>
  <a style="text-decoration:none" href="https://github.com/0x7c13/Notepads/releases">
    <img src="https://img.shields.io/github/release/0x7c13/notepads.svg?label=latest%20version&style=flat-square" alt="Releases" />
  </a>
  <a style="text-decoration:none">
    <img src="https://img.shields.io/badge/platform-Windows%20%7C%20UWP-yellow.svg?style=flat-square" alt="Platform" />
  </a>
  <a style="text-decoration:none" href="https://discord.gg/VqetCub">
    <img src="https://img.shields.io/discord/588473626651787274.svg?style=flat-square" alt="Discord" />
  </a>
</p>

## Notepads 2.0

**2.0.0 is in preparation.** See the [2.0 release notes and current status](docs/release-2.0.md),
including [how to upgrade from V1](docs/release-2.0.md#upgrade-from-v1) and
[known limits](docs/release-2.0.md#known-limits).

## Features

* Fluent tabs, multiple windows, and session snapshots.
* Native Scintilla editing with syntax highlighting, automatic indentation,
  Unicode, and bidirectional text support.
* Find All, regular expression search and replace, and side-by-side diff for
  unsaved changes.
* Live Markdown preview with split view and rendered printing.
* Command-line launch with `notepads` or `notepads "path to file"`.

## Notepads 2.0 screenshots

Syntax highlighting and Find All, shown on Notepads' own search template validator.

![Notepads search template validator source with line numbers, syntax highlighting, and Find All results](ScreenShots/v2/editor.png)

Side-by-side review of a real encoding fix.

![EncodingCatalog.cs changes with line and inline diff highlights](ScreenShots/v2/diff.png)

Live Markdown preview, introducing Notepads with code, tables, tasks, and a workflow diagram.

![Inside Notepads Markdown source and live preview with a C# excerpt, table, task list, and diagram](ScreenShots/v2/markdown.png)

Light mode, custom colors, and English, Chinese, and Arabic text.

![Light editor with a multilingual introduction to Notepads next to personalization settings](ScreenShots/v2/personalization.png)

## Shortcuts:

* Ctrl+N/T to create new tab.
* Ctrl+(Shift)+Tab to switch between tabs.
* Ctrl+Num(1-9) to quickly switch to specified tab.
* Ctrl+"+"/"-" for zooming. Ctrl+"0" to reset zooming to default.
* Ctrl+L / Ctrl+R to choose left-to-right / right-to-left reading order for the document.
* Alt+P to toggle preview split view for Markdown file.
* Alt+D to toggle side-by-side diff viewer.

## System requirements for V2

Notepads V2 requires **Windows 11 version 21H2 (build 22000) or later**.
V2 package targets are x86, x64 and ARM64.

## Platform limitations (UWP):

* You won't be able to save files to system folders due to UWP restriction (windows, system32, etc.).
* You cannot associate potentially harmful file types (.cmd, .bat etc.) with Notepads.

## File sizes in V2:

V2 removes the old 1 MB file-opening limit. Its internal UTF-8 text, after line-ending
normalization, is limited to 2,147,483,647 bytes (2 GiB minus one byte); this may differ
from the size of the encoded file on disk. This is a code boundary, not a tested or
recommended maximum file size. The document and undo history remain in memory, so
practical limits depend on available memory, process architecture and document layout.
Syntax highlighting, selected-line operations and printing have separate, lower
limits. The [document size boundary](src/Notepads.App/Features/Documents/Contracts/DocumentLimits.cs)
is defined independently of those features.

## Downloads:

The [Microsoft Store listing](https://www.microsoft.com/store/apps/9nhl4nsc67wm)
and [GitHub Releases](https://github.com/0x7c13/Notepads/releases) offer published
versions. See the [2.0 release status](docs/release-2.0.md#release-status) for
availability of this branch's version.

You can also use the Windows Package Manager to install notepads:
```cmd
winget install "Notepads App"
```

## Changelog:

* [Notepads Releases](https://github.com/0x7c13/Notepads/releases)

## Disclaimer and Privacy statement:

V2 uses the Microsoft Store Services SDK for best-effort diagnostic events.
The app sends fixed usage-event names and error identifiers containing only the
exception type and HRESULT. It does not add exception messages, stack traces,
document contents, filenames or paths to these custom events. The telemetry API
does not accept property dictionaries or additional custom fields. Local diagnostic
logs are separate and can contain detailed exceptions.

Markdown previews and rendered Markdown printing can request remote images from
URLs in a document. The image hosts receive those requests and can see your IP
address. See the [Privacy Policy](PRIVACY.md) for the distinction between these
requests and telemetry.
Earlier versions used App Center; [#334](https://github.com/0x7c13/Notepads/issues/334)
is a historical discussion.

Feel free to review the source code or build your own version of Notepads since it is 100% open sourced.

#### More to read here: [[Privacy Policy](PRIVACY.md)]

TL;DR: You might notice that I work for Microsoft but Notepads is my personal project that I accomplish during free time (to empower every person and every organization on the planet to achieve more😃). I do not work for the Windows team, nor do I work for a Microsoft UX/App team. I am not expert on creating Windows apps either. I learned how to code UWP as soon as I started this project, so don’t put too much hope on me or treat it as a project sponsored by Microsoft.

## Contributing:

* [How to contribute?](CONTRIBUTING.md)
* V2 development: [build and CI](CI.md), [dependencies and platform scope](DEPENDENCIES.md), [tests and coverage boundaries](tests/README.md).
* Notepads is free and open source, if you like my work, please consider:
   * Star this project on GitHub
   * Leave me a review [here](https://www.microsoft.com/store/apps/9nhl4nsc67wm)
   * [![ko-fi](https://www.ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/D1D6Y3C6)

## Dependencies and References:

V2 builds its editor and Markdown components from this checkout. The editor
contains the maintained WinUIEdit, Scintilla and Lexilla sources; the Markdown
module contains its native parser and renderer. Retained managed dependencies
include WinUI 2, Windows Community Toolkit, UTF.Unknown, Win2D, WebView2 and
Microsoft Store Engagement. WebView2 is a WinUI dependency; the native editor
and Markdown preview do not create a browser.

See the [dependency inventory](DEPENDENCIES.md) for package versions, operating-system
components, build tools and retained-source details.

## Special Thanks:

* [Yi Zhou](http://zhouyiwork.com/) - App icon designer, Notepads App Icon (old) is greatly inspired by the new icon for Windows Terminal.
* [Mahmoud Qurashy](https://github.com/mah-qurashy) - App icon and file icon(s) designer, creator of the new Notepads App Icon.

* Alexandru Sterpu - App Tester, who helped me a lot during preview/beta testing.
* Code Contributors: [DanverZ](https://github.com/chenghanzou), [BernhardWebstudio](https://github.com/BernhardWebstudio), [Csányi István](https://github.com/AmionSky), [Pavel Erokhin](https://github.com/MairwunNx), [Sergio Pedri](https://github.com/Sergio0694), [Lucas Pinho B. Santos](https://github.com/pinholucas), [Soumya Ranjan Mahunt](https://github.com/soumyamahunt), [Belleve Invis](https://github.com/be5invis), [Maickonn Richard](https://github.com/Maickonn), [Xam](https://github.com/XamDR)
* Documentation Contributors: [Craig S.](https://github.com/sercraig)
* Localization Contributors:
    * [fr-FR][French (France)]: [François Rousselet](https://github.com/frousselet), [François-Joseph du Fou](https://github.com/FJduFou), [Armand Delessert](https://github.com/ArmandDelessert)
    * [es-ES][Spanish (Spain)]: [Jose Pinilla](https://github.com/joseppinilla)
    * [zh-CN][Chinese (S)]: [lindexi](https://github.com/lindexi), [walterlv](https://github.com/walterlv), [0x7c13](https://github.com/0x7c13)
    * [hu-HU][Hungarian (Hungary)]: [Csányi István](https://github.com/AmionSky), [Kristóf Kékesi](https://github.com/KristofKekesi)
    * [tr-TR][Turkish (Turkey)]: [Mert Can Demir](https://github.com/validatedev), [Emirhakan Tanhan](https://github.com/EmirhakanTanhan)
    * [ja-JP][Japanese (Japan)]: [Mamoru Satoh](https://github.com/pnp0a03)
    * [de-DE][German (Germany)]/[de-CH][German (Switzerland)]: [Walter Wolf](https://github.com/WalterWolf49)
    * [ru-RU][Russian (Russia)]: [Pavel Erokhin](https://github.com/MairwunNx), [krlvm](https://github.com/krlvm)
    * [fi-FI][Finnish (Finland)]: [Esa Elo](https://github.com/sauihdik)
    * [uk-UA][Ukrainian (Ukraine)]: [Taras Fomin aka Tarik02](https://github.com/Tarik02)
    * [it-IT][Italian (Italy)]: [Andrea Guarinoni](https://github.com/guari), [Bunz](https://github.com/66Bunz)
    * [cs-CZ][Czech (Czech Republic)]: [Jan Rajnoha](https://github.com/JanRajnoha)
    * [pt-BR][Portuguese (Brazil)]: [Lucas Pinho B. Santos](https://github.com/pinholucas)
    * [ko-KR][Korean (Korea)]: [Donghyeok Tak](https://github.com/tdh8316)
    * [hi-IN][Hindi (India)]/[or-IN][Odia (India)]: [Soumya Ranjan Mahunt](https://github.com/soumyamahunt)
    * [pl-PL][Polish (Poland)]: [Daxxxis](https://github.com/Daxxxis)
    * [ka-GE][Georgian (Georgia)]: [guram mazanashvili](https://github.com/gmaza)
    * [hr-HR][Croatian (Croatia)]: [milotype](https://github.com/milotype)
    * [zh-TW][Chinese (T)]: [Tony Yao](https://github.com/SeaBao)
    * [pt-PT][Portuguese (Portugal)]: [O.Leitão](https://github.com/oleitao)
    * [sr-Latn][Serbian (Latin)]: [bzzrak](https://github.com/bzzrak)
    * [sr-cyrl][Serbian (Cyrillic)]: [bzzrak](https://github.com/bzzrak)
    * [nl-NL][Dutch (Netherlands)]: [Stephan Paternotte](https://github.com/Stephan-P)

[![](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/images/0)](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/links/0)[![](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/images/1)](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/links/1)[![](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/images/2)](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/links/2)[![](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/images/3)](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/links/3)[![](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/images/4)](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/links/4)[![](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/images/5)](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/links/5)[![](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/images/6)](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/links/6)[![](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/images/7)](https://sourcerer.io/fame/0x7c13/0x7c13/Notepads/links/7)

## Stay tuned 📢:
* [Notepads Discord Server](https://discord.gg/VqetCub)
