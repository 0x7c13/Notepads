# Editor interface generator

This Windows tool generates `WinUIEditor/EditorWrapper.cpp`, `.h`, and `.idl`
from `WinUIEditor/WinUIEditor.iface`, `scintilla/include/Scintilla.iface`, and
`lexilla/include/LexicalStyles.iface`. The generator reads style enums from
Lexilla. The native editor statically compiles a [subset of Lexilla](../lexilla/README.md)
for syntax highlighting.
The tool targets .NET 10 / C# 14 and generates CRLF source files.

Run this command from the repository root.

```powershell
dotnet run --project src/Notepads.Editor/Tools/Tool/Tool.csproj -c Release -- Interface
```

The executable finds its native source directory by walking upward from its
own location. If the tool runs outside the source tree, pass the native
source directory as the second argument. This example assumes the repository
root is the working directory.

```powershell
dotnet C:\path\to\Tool.dll Interface .\src\Notepads.Editor
```

Hand-written APIs live in `WinUIEditor/EditorExtensions.cpp` and
`EditorJournalExtensions.cpp`. Declarations, state and IDL are included through
`EditorExtensions.h`, `EditorExtensionsState.h` and `EditorExtensions.idl.inc`.
Regeneration preserves these extensions. Change generic string marshaling and
notification code in `Tool/InterfaceGeneratorTool.cs`, then regenerate rather
than editing generated methods.

Text-bearing notification arguments borrow native payloads during synchronous
event dispatch. Request `Text` or `TextAsBuffer` then to create an owned copy.
Materialized copies remain readable after dispatch; a late request for an
unmaterialized payload throws `RO_E_CLOSED`. Metadata remains readable.
Use the owned UTF-8 reader and journal APIs for asynchronous file operations.
