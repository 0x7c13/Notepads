# Notepads native editor

This directory is maintained as part of Notepads. It is based on
[WinUIEdit](https://github.com/BreeceW/WinUIEdit), imported from commit
`d9f60dbca65c2af54ced590d873d9438de32ce77`. The retained Scintilla sources
have been updated from 5.6.3 to [5.6.7](https://www.scintilla.org/scintilla567.zip),
preserving the Notepads rendering, scrolling and document-state extensions.

The UWP editor, Scintilla backend, selected Lexilla lexers and
[interface generator](Tools/README.md) build from the checked-in sources.
No submodule or patch step is needed.
Handwritten API extensions, streaming, journaling and diff comparison live in
`WinUIEditor/`; sparse display mapping and rendering live in `scintilla/`.
Keep upstream licenses and formatting when maintaining these sources.
Unmodified upstream files keep their original notices. Modified files retain
those notices and add Notepads' 2026 contribution attribution. When WinUIEdit
has no per-file notice, its Breece Walker copyright and license are cited
explicitly. New Notepads source uses its own creation year. The interface
generator emits the same attribution for the generated wrappers.

Upstream licenses are preserved in `LICENSE`, `scintilla/License.txt` and
`lexilla/License.txt`. A pinned Lexilla 5.5.4 subset is statically linked for
syntax highlighting; its interface file also feeds the generator. See the
[retained lexer inventory and local change](lexilla/README.md).

In PowerShell at the repository root, restore editor packages with
`./scripts/Initialize-Editor.ps1`. Before building the full `src/Notepads.sln`
solution, [install the pinned Rust toolchain](../../CONTRIBUTING.md#how-to-build-and-run-notepads-from-source)
for Markdown preview.
To regenerate the WinRT interface, run `./src/Notepads.Editor/Tools/Interface.bat`.
The generator preserves handwritten extension fragments.
