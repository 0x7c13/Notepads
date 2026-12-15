// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.Storage;
using Notepads.Infrastructure.Threading;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Theming;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace NotepadsEditorTests;

internal static class SyntaxHighlightingTests
{
    // Owns this test's temporary baselines; each is deleted when its last lease closes.
    private static readonly Guid BaselineOwner = Guid.NewGuid();

    private static readonly (string Id, string Text, string Token, SyntaxColorRole Role)[] Samples =
    [
        ("cpp", "// note\rint count = 42;\rconst char* message = \"hi\";\r", "int", SyntaxColorRole.Keyword),
        ("c", "// note\rint count = 42;\r", "int", SyntaxColorRole.Keyword),
        ("csharp", "// note\rpublic class Example { string name = \"hi\"; }\r", "class", SyntaxColorRole.Keyword),
        ("java", "// note\rpublic class Example { int count = 42; }\r", "class", SyntaxColorRole.Keyword),
        ("javascript", "// note\rconst message = `hi`;\r", "const", SyntaxColorRole.Keyword),
        ("typescript", "// note\rinterface Example { name: string; }\r", "interface", SyntaxColorRole.Keyword),
        ("python", "# note\rdef greet():\r    return \"hi\"\r", "def", SyntaxColorRole.Keyword),
        ("json", "{\r  \"count\": 42,\r  \"ok\": true\r}\r", "count", SyntaxColorRole.Attribute),
        ("html", "<!-- note -->\r<div title=\"hi\">text</div>\r", "div", SyntaxColorRole.Markup),
        ("xml", "<!-- note -->\r<item title=\"hi\">text</item>\r", "item", SyntaxColorRole.Markup),
        ("css", "/* note */\rbody { color: red; content: \"hi\"; }\r", "hi", SyntaxColorRole.String),
        ("powershell", "# note\rfunction Test { Write-Host \"hi\" }\r", "function", SyntaxColorRole.Keyword),
        ("sql", "-- note\rSELECT 'hi' FROM items;\r", "SELECT", SyntaxColorRole.Keyword),
        ("yaml", "# note\rname: \"hi\"\rcount: 42\r", "name", SyntaxColorRole.Attribute),
        ("markdown", "# Title\r\rparagraph\r\r---\r\r`code`\r", "Title", SyntaxColorRole.Markup),
        ("rust", "// note\rfn main() { let n = 42; }\r", "fn", SyntaxColorRole.Keyword),
        ("bash", "# note\rif true; then\r  echo \"hi\"\rfi\r", "if", SyntaxColorRole.Keyword),
        ("lua", "-- note\rfunction greet()\r return \"hi\"\rend\r", "function", SyntaxColorRole.Keyword),
        ("toml", "# note\rname = \"hi\"\rcount = 42\r", "hi", SyntaxColorRole.String)
    ];

    public static async Task RunAsync(StringBuilder log, TextEditorCore core)
    {
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        native.WrapMode = WinUIEditor.Wrap.None;
        foreach (var sample in Samples)
        {
            Checkpoint("Language/newlines: " + sample.Id);
            var profile = SyntaxLanguageProfile.Create(sample.Id, "sample." + sample.Id);
            Configure(native, profile);
            native.SetText(sample.Text);
            native.Colourise(0, -1);
            var token = sample.Text.IndexOf(sample.Token, StringComparison.Ordinal);
            Check(profile.Tokens[native.GetStyleAt(token)] == sample.Role, sample.Id + " representative token role");
            var styles = ReadStyles(native);
            foreach (var ending in new[] { "\n", "\r\n" })
            {
                var variant = sample.Text.Replace("\r", ending, StringComparison.Ordinal);
                native.SetText(variant);
                native.Colourise(0, -1);
                var position = 0;
                for (var original = 0; original < sample.Text.Length; original++)
                {
                    if (sample.Text[original] != '\r')
                        Check(native.GetStyleAt(position) == styles[original], sample.Id + " CR/LF/CRLF token equivalence");
                    position += sample.Text[original] == '\r' ? ending.Length : 1;
                }
            }
        }

        var csharp = SyntaxLanguageProfile.Create("csharp", "sample.cs");
        Configure(native, csharp);
        const string rawString = "class Example { string json = \"\"\"\r{\"ok\":true}\r\"\"\"; }\r";
        native.SetText(rawString);
        native.Colourise(0, -1);
        Check(csharp.Tokens[native.GetStyleAt(rawString.IndexOf("ok", StringComparison.Ordinal))] == SyntaxColorRole.String,
            "C# multiline raw strings retain their string color");
        var html = SyntaxLanguageProfile.Create("html", "sample.html");
        Configure(native, html);
        const string script = "<script>const value = `hi`;</script>\r";
        native.SetText(script);
        native.Colourise(0, -1);
        Check(html.Tokens[native.GetStyleAt(script.IndexOf("const", StringComparison.Ordinal))] == SyntaxColorRole.Keyword &&
            html.Tokens[native.GetStyleAt(script.IndexOf("hi", StringComparison.Ordinal))] == SyntaxColorRole.String,
            "HTML embedded JavaScript keywords and template literals use mapped roles");
        Check(html.Tokens[127] == SyntaxColorRole.Operator, "HTML embedded PHP operators do not inherit string colors");

        // A blank CR line must separate a horizontal rule from its paragraph.
        Configure(native, SyntaxLanguageProfile.Create("markdown", "sample.md"));
        native.SetText("paragraph\r\r---\r");
        native.Colourise(0, -1);
        Check(native.GetStyleAt(11) == 17, "Markdown CR horizontal rule after blank line");

        // Incremental multiline state must converge to a fresh lex of the same text.
        Configure(native, SyntaxLanguageProfile.Create("cpp", "sample.cpp"));
        native.SetText("int before;\r/* open\rcomment\r*/ int after;\r");
        native.Colourise(0, -1);
        native.DeleteRange(28, 2);
        native.Colourise(28, -1);
        var incremental = ReadStyles(native);
        var edited = native.GetText(native.Length + 1);
        native.SetText(edited);
        native.Colourise(0, -1);
        EqualStyles(incremental, ReadStyles(native), "multiline incremental versus fresh coloring");

        core.SetSyntaxLanguage(DocumentLanguages.Find("csharp"), "sample.cs");
        await core.LoadTextAsync("public class Example { string name = \"hi\"; }\r");
        native.Colourise(0, -1);
        Check(native.GetStyleAt(7) == 5, "native document replacement reinstalls the language profile; actual=" + native.GetStyleAt(7));
        native.EmptyUndoBuffer();
        native.SetSavePoint();
        var version = core.ContentVersion;
        var before = core.GetText();
        core.SetSyntaxLanguage(DocumentLanguages.Find("python"), "sample.py");
        native.Colourise(0, -1);
        Check(core.ContentVersion == version && !native.Modify && !native.CanUndo() && core.GetText() == before,
            "language change keeps document bytes, version, dirtiness and undo");
        core.SetSyntaxLanguage(DocumentLanguages.PlainText, "sample.txt");
        native.Colourise(0, -1);
        foreach (var style in ReadStyles(native)) Check(style == 0, "Plain Text clears stale lexical styles");
        Check(native.IdleStyling == WinUIEditor.IdleStyling.None, "Plain Text stops idle styling");

        core.SetSyntaxLanguage(DocumentLanguages.Find("csharp"), "sample.cs");
        native.Colourise(0, -1);
        Check(native.IdleStyling == WinUIEditor.IdleStyling.ToVisible, "an installed lexer resumes idle styling");
        ThemeSettingsService.SetTheme(ElementTheme.Light);
        core.RequestedTheme = ElementTheme.Light;
        await WaitForSyntaxThemeAsync(core, native, ElementTheme.Light);
        var light = native.StyleGetFore(5);
        Check(light == ToNativeColor(SyntaxColorPalette.ForTheme(ElementTheme.Light)[SyntaxColorRole.Keyword]),
            "light syntax color comes from theme resources");
        ThemeSettingsService.SetTheme(ElementTheme.Dark);
        core.RequestedTheme = ElementTheme.Dark;
        await WaitForSyntaxThemeAsync(core, native, ElementTheme.Dark);
        Check(native.StyleGetFore(5) != light, "theme changes reapply syntax colors");
        var dark = native.StyleGetFore(5);
        var otherThreadColor = await Task.Run(() => SyntaxColorPalette.ForTheme(ElementTheme.Light)[SyntaxColorRole.Keyword]);
        Check(ToNativeColor(otherThreadColor) == light, "cached palette contains values usable across window apartments");
        var styledBeforeZoom = native.EndStyled;
        core.SetFontZoomFactor(110);
        core.SetFontZoomFactor(100);
        Check(native.StyleGetFore(5) == dark && native.EndStyled == styledBeforeZoom, "zoom keeps palette and lexer progress");

        CheckAdmission(native);
        await CheckRegexPublicationAsync(native);
        await CheckWrappedLanguageChangeAsync(core, native);
        Checkpoint("Streamed replacement");
        await CheckStreamedReplacementAsync(core, native);
        await MeasureVisibleStylingAsync(log, core, native);
        core.SetSyntaxLanguage(DocumentLanguages.Find("python"), "sample.py");
        native.SetText("def greet():\r    return 'hi'\r");
        native.Colourise(0, 0);
        await Task.Delay(250);
        Check(native.EndStyled > 0 && native.GetStyleAt(0) == 5, "native idle styling makes visible text ready without explicit Colourise");
        log.AppendLine("PASS: native syntax: 19 language profiles; CR/LF/CRLF; incremental/reloaded styling; metadata-only selection; theme resources/zoom; bounded admission, edits and undo/redo; visible idle completion.");
    }

    private static async Task CheckStreamedReplacementAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        core.SetSyntaxLanguage(DocumentLanguages.Find("json"), "sample.json");
        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true}\r");
        using var baseline = await DocumentBaseline.CreateAsync(stream => stream.WriteAsync(bytes).AsTask(), BaselineOwner);
        await core.LoadBaselineAsync(baseline, false);
        native.Colourise(0, -1);
        Check(native.GetStyleAt(6) == 11, "streamed baseline attaches optional style storage");
        native.EmptyUndoBuffer();
        native.SetSel(native.Length, native.Length);
        native.PasteText(" ");
        await core.LoadBaselineAsync(baseline, true);
        native.Colourise(0, -1);
        Check(native.GetStyleAt(6) == 11 && native.CanUndo(), "preserve-undo replacement reinstalls optional style storage");
        native.Undo();
        Check(core.GetText().EndsWith(" ", StringComparison.Ordinal), "styled replacement preserves whole-document undo");
        native.Redo();
        Check(core.GetText() == "{\"ok\":true}\r", "styled replacement preserves whole-document redo");
    }

#if DEBUG
    public static async Task RunFaultsAsync(StringBuilder log, TextEditorCore core)
    {
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        native.WrapMode = WinUIEditor.Wrap.None;
        Checkpoint("Optional style allocation failures");
        await CheckStyleAllocationFailureAsync(core, native);
        await CheckStyleFailureLatchAsync(core, native);
        await CheckRegexStyleFailureAsync(core, native);
        await NotepadsIntegrationTests.ManagedRegexSyntaxTests.CheckPostCommitSyntaxStatusAsync(core);
        log.AppendLine("PASS: optional style allocation failures preserve text, undo/redo and explicit recovery.");
        Checkpoint("Optional lexer allocation failures");
        await CheckLexerAllocationFailureAsync(core, native);
        log.AppendLine("PASS: lexer allocation failures preserve editing, idle styling recovery and wrap geometry.");
        Checkpoint("Journal commits during syntax allocation failures");
        await CheckJournalStyleFailureAsync(core, native);
        log.AppendLine("PASS: syntax allocation failures preserve journal commits and verified checkpoints.");
    }
#else
    public static Task RunFaultsAsync(StringBuilder log, TextEditorCore core) =>
        throw new InvalidOperationException("Native fault injection requires a Debug test host and native library.");
#endif

#if DEBUG
    // Debug-only PrivateLexerCall opcodes handled in ScintillaWin.cxx.
    private const int FailStyleAllocation = 0x4E500001;
    private const int FailSyntaxAllocation = 0x4E500002;

    private static async Task CheckStyleAllocationFailureAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        core.SetSyntaxLanguage(DocumentLanguages.Find("json"), "sample.json");
        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true}\r");
        using var baseline = await DocumentBaseline.CreateAsync(stream => stream.WriteAsync(bytes).AsTask(), BaselineOwner);
        native.PrivateLexerCall(FailStyleAllocation, 1);
        await core.LoadBaselineAsync(baseline, false);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && core.GetText() == "{\"ok\":true}\r",
            "optional allocation failure after streamed publication preserves a successful load");
        native.SetSel(native.Length, native.Length);
        native.PasteText(" ");
        native.Colourise(0, -1);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && native.IdleStyling == WinUIEditor.IdleStyling.None,
            "memory pause is latched through ordinary editing/painting and stops idle styling");
        core.RetrySyntaxHighlighting();
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "explicit language retry resumes after memory pressure");

        native.BeginUndoAction();
        native.PrivateLexerCall(FailStyleAllocation, 2);
        native.PasteText(" ");
        native.EndUndoAction();
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && core.GetText().EndsWith("  ", StringComparison.Ordinal),
            "optional style growth failure does not fail text insertion");
        native.Undo();
        Check(core.GetText().EndsWith(" ", StringComparison.Ordinal) && native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory,
            "memory fallback retains undo and avoids allocation retries");
        native.Redo();
        Check(core.GetText().EndsWith("  ", StringComparison.Ordinal), "memory fallback retains redo");

        var reloadInstallsBefore = core.TestSyntaxInstallCount;
        await core.LoadBaselineAsync(baseline, false);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "complete reload retries optional syntax memory");
        Check(core.TestSyntaxInstallCount == reloadInstallsBefore + 1 && core.SyntaxPauseReason == WinUIEditor.EditorSyntaxPauseReason.None,
            "A complete reload makes one legitimate retry of its preexisting memory pause.");
        var preservedPauseBefore = native.SyntaxHighlightingPauseReason;
        var preservedInstallsBefore = core.TestSyntaxInstallCount;
        native.PrivateLexerCall(FailStyleAllocation, 1);
        await core.LoadBaselineAsync(baseline, true);
        var preservedPause = native.SyntaxHighlightingPauseReason;
        var preservedUndo = native.CanUndo();
        var preservedBytes = native.Length;
        var preservedOptions = native.DocumentOptions;
        var preservedManagedPause = core.SyntaxPauseReason;
        var preservedPending = core.TestSyntaxInstallPending;
        var preservedInstalls = core.TestSyntaxInstallCount;
        var preservedText = core.GetText();
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && native.CanUndo() && core.GetText() == "{\"ok\":true}\r",
            $"post-publication style allocation failure preserves a successful replacement and undo: beforePause={preservedPauseBefore}, nativePause={preservedPause}, canUndo={preservedUndo}, textMatches={preservedText == "{\"ok\":true}\r"}, utf16Length={preservedText.Length}, documentBytes={preservedBytes}, options={preservedOptions}, managedPause={preservedManagedPause}, pending={preservedPending}, installs={preservedInstallsBefore}->{preservedInstalls}");
        Check(preservedManagedPause == WinUIEditor.EditorSyntaxPauseReason.Memory && !preservedPending &&
            preservedInstalls == preservedInstallsBefore,
            "A fresh post-publication memory pause is reported by managed completion without an unrequested second style allocation.");
        core.RetrySyntaxHighlighting();
    }

    private static Task CheckStyleFailureLatchAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        var profile = SyntaxLanguageProfile.Create("json", "sample.json");
        core.SetSyntaxLanguage(DocumentLanguages.Find("json"), "sample.json");
        native.SetText("{\"ok\":true}");
        native.SetLexerLanguage(string.Empty, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        try
        {
            native.PrivateLexerCall(FailStyleAllocation, 1);
            Configure(native, profile);
            Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory &&
                (native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) != 0,
                "The latch fixture first reaches a real optional storage allocation failure");
        }
        finally { native.PrivateLexerCall(FailStyleAllocation, 0); }
        native.SetText(new string('x', 65537));
        Configure(native, profile);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.LongLine &&
            (native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) != 0,
            "A successful threshold pause replaces the old allocation failure instead of falsely latching Memory");
        native.DeleteRange(4, native.Length - 4);
        Check(native.GetText(native.Length) == "xxxx" && native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None &&
            (native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) == 0,
            "The real threshold-paused lexer resumes automatically when the document becomes eligible");
        core.RetrySyntaxHighlighting();
        return Task.CompletedTask;
    }

    private static async Task CheckRegexStyleFailureAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        Configure(native, SyntaxLanguageProfile.Create("json", "sample.json"));
        native.SetText("{\"ok\":true}");
        var result = await native.ReplaceRegexAsync("true", false, "false", 0, false, true).AsCompletionTask(default);
        Check(result.Status == WinUIEditor.EditorSearchStatus.Found && core.GetText() == "{\"ok\":false}",
            "the style-policy fixture commits an actual syntax-enabled regex replacement");
        native.SetSel(native.Length, native.Length);
        try
        {
            native.PrivateLexerCall(FailStyleAllocation, 2);
            native.PasteText(" ");
            Check(core.GetText() == "{\"ok\":false} " && native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory &&
                (native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) != 0,
                "regex replacement preserves optional style OOM fallback for the next real typing edit");
        }
        finally { native.PrivateLexerCall(FailStyleAllocation, 0); }

        core.RetrySyntaxHighlighting();
        native.SetText("{\"ok\":true}");
        var operation = native.ReplaceRegexAsync("true", false, "false", 0, false, true);
        try
        {
            Check(native.ReadOnly, "the in-flight regex owns its real byte/undo read lease before UI styling");
            native.PrivateLexerCall(FailSyntaxAllocation, 6);
            native.Colourise(0, -1);
            Check(native.ReadOnly && native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory &&
                (native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) != 0,
                "an actual lexer OOM drops optional storage while regex publication is still in flight");
        }
        finally
        {
            try { result = await operation.AsCompletionTask(default); }
            finally { native.PrivateLexerCall(FailSyntaxAllocation, 0); }
        }
        Check(result.Status == WinUIEditor.EditorSearchStatus.Found && core.GetText() == "{\"ok\":false}" &&
            native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory &&
            (native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) != 0,
            "candidate publication cannot resurrect styles after an in-flight memory pause");
        core.RetrySyntaxHighlighting();
    }

    private static async Task CheckJournalStyleFailureAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        core.SetSyntaxLanguage(DocumentLanguages.Find("json"), "sample.json");
        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true}\r");
        using var baseline = await DocumentBaseline.CreateAsync(stream => stream.WriteAsync(bytes).AsTask(), BaselineOwner);
        await core.LoadBaselineAsync(baseline, false);
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
            "SyntaxJournal-" + Guid.NewGuid().ToString("N"));
        try
        {
            var file = await folder.CreateFileAsync("active.npj");
            native.StartJournal(file.Path, 0);
            native.PrivateLexerCall(FailStyleAllocation, 2);
            native.SetSel(native.Length, native.Length);
            native.PasteText(" ");
            Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && native.DocumentSequence == 1,
                "optional growth failure does not interrupt journal commit");
            native.Undo();
            Check(native.DocumentSequence == 2 && core.GetText() == "{\"ok\":true}\r",
                "journal undo remains consistent after optional allocation failure");
            var styleRetryInstalls = core.TestSyntaxInstallCount;
            native.PrivateLexerCall(FailStyleAllocation, 1);
            await core.LoadBaselineAsync(baseline, true);
            Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && native.DocumentSequence == 3,
                "optional post-publication failure does not interrupt replacement journal commit");
            Check(core.TestSyntaxInstallCount == styleRetryInstalls + 1,
                "A full load that began memory-paused still attempts its one explicit style retry.");
            // Points 1-5: shared state, factory, lex interface, keywords and properties.
            for (var point = 1; point <= 5; point++)
            {
                var configurationInstalls = core.TestSyntaxInstallCount;
                native.PrivateLexerCall(FailSyntaxAllocation, (ulong)point);
                await core.LoadBaselineAsync(baseline, true);
                Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && native.DocumentSequence == (ulong)(3 + point),
                    "complete optional configuration failure preserves journal commit at point " + point);
                Check(core.TestSyntaxInstallCount == configurationInstalls + 1,
                    "Each existing configuration fault is reached by one real full-load retry, rather than silently skipped: " + point);
            }
            using var checkpoint = native.AcquireJournalCheckpoint();
            await checkpoint.FlushAsync();
            using var verified = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(checkpoint.FilePath,
                checkpoint.BaseSequence, checkpoint.CommittedSequence, checkpoint.CommittedByteLength, checkpoint.PrefixSha256);
            Check(verified.CommittedSequence == 8 && verified.CommittedDocumentByteLength == (ulong)bytes.Length,
                "journal prefix remains valid after optional syntax allocation failures");
        }
        finally
        {
            await native.StopJournalAsync();
            await folder.DeleteAsync(Windows.Storage.StorageDeleteOption.PermanentDelete);
        }
        core.RetrySyntaxHighlighting();
    }

    private static async Task CheckLexerAllocationFailureAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        core.SetSyntaxLanguage(DocumentLanguages.Find("json"), "sample.json");
        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true}\r");
        using var baseline = await DocumentBaseline.CreateAsync(stream => stream.WriteAsync(bytes).AsTask(), BaselineOwner);
        // Points 1-5: shared state, factory, lex interface, keywords and properties are optional.
        for (var point = 1; point <= 5; point++)
        {
            var version = core.ContentVersion;
            var textChanged = 0;
            void OnTextChanged(object sender, RoutedEventArgs args) => textChanged++;
            core.TextChanged += OnTextChanged;
            try
            {
                native.PrivateLexerCall(FailSyntaxAllocation, (ulong)point);
                await core.LoadBaselineAsync(baseline, false);
                Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && core.GetText() == "{\"ok\":true}\r" &&
                    core.ContentVersion > version && textChanged == 1,
                    "post-publication configuration failure preserves successful load and notification at point " + point);
                native.SetSel(native.Length, native.Length);
                native.PasteText(" ");
                Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory, "configuration failure is latched through edits");
                core.RetrySyntaxHighlighting();
                native.Colourise(0, -1);
                Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None && native.GetStyleAt(6) == 11,
                    "explicit retry restores a complete configuration after point " + point);
            }
            finally { core.TextChanged -= OnTextChanged; }
        }

        core.SetSyntaxLanguage(DocumentLanguages.Find("cpp"), "sample.cpp");
        await core.LoadTextAsync("int before;\r/* note */\rint after;\r");
        // Points 6-7: Lex and Fold.
        for (var point = 6; point <= 7; point++)
        {
            native.PrivateLexerCall(FailSyntaxAllocation, (ulong)point);
            native.Colourise(0, -1);
            Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && native.EndStyled == native.Length,
                "Lex/Fold allocation failure pauses with complete plain styling at point " + point);
            foreach (var style in ReadStyles(native)) Check(style == 0, "OOM clears partially colored styles");
            await Task.Delay(50);
            core.RetrySyntaxHighlighting();
            native.Colourise(0, -1);
            Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None && native.GetStyleAt(0) == 5,
                "Lex/Fold failure leaves styling reentrancy state reusable at point " + point);
        }

        native.PrivateLexerCall(FailSyntaxAllocation, 6);
        native.InsertText(native.PositionFromLine(1), " ");
        var timer = Stopwatch.StartNew();
        while (native.SyntaxHighlightingPauseReason != WinUIEditor.EditorSyntaxPauseReason.Memory && timer.ElapsedMilliseconds < 10000) await Task.Delay(16);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && native.EndStyled == native.Length,
            "idle Lex allocation failure is contained before returning through the timer ABI");
        core.RetrySyntaxHighlighting();
        native.Colourise(0, -1);
        Check(native.GetStyleAt(0) == 5, "idle failure can recover through an explicit retry");

        // Previously colored, nonvisible regions must also lose stale styles.
        native.WrapMode = WinUIEditor.Wrap.Word;
        var source = new StringBuilder();
        for (var line = 0; line < 200; line++) source.Append("int value = 42; /* " + new string('x', 1000) + " */\r");
        await core.LoadTextAsync(source.ToString());
        native.Colourise(0, -1);
        await Task.Delay(100);
        var wrappedLines = native.WrapCount(0);
        Check(wrappedLines > 1, "OOM wrap fixture establishes multiline layout");
        Check(native.GetStyleAt(native.PositionFromLine(199)) == 5, "distant fixture starts fully colored");
        // Points 6-7: Lex and Fold.
        for (var point = 6; point <= 7; point++)
        {
            native.PrivateLexerCall(FailSyntaxAllocation, (ulong)point);
            native.InsertText(0, " ");
            var wait = Stopwatch.StartNew();
            while (native.SyntaxHighlightingPauseReason != WinUIEditor.EditorSyntaxPauseReason.Memory && wait.ElapsedMilliseconds < 10000) await Task.Delay(16);
            Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.Memory && native.EndStyled == native.Length && native.Lexer == 0,
                "paint/idle failure retires the failed lexer at point " + point);
            foreach (var style in ReadStyles(native)) Check(style == 0, "idle OOM clears all previous regions");
            Check(native.WrapCount(0) == wrappedLines, "OOM cleanup preserves word-wrap heights and scroll mapping");
            core.RetrySyntaxHighlighting();
            native.Colourise(0, -1);
            Check(native.GetStyleAt(native.PositionFromLine(199)) == 5, "distant styles recover after retry");
        }
        native.WrapMode = WinUIEditor.Wrap.None;
    }
#endif

    private static async Task CheckWrappedLanguageChangeAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        core.SetSyntaxLanguage(DocumentLanguages.Find("cpp"), "sample.cpp");
        native.WrapMode = WinUIEditor.Wrap.Word;
        await core.LoadTextAsync("int value = 42; /* " + new string('x', 2000) + " */\rint tail;\r");
        native.Colourise(0, -1);
        await Task.Delay(100);
        var wrappedLines = native.WrapCount(0);
        Check(wrappedLines > 1, "language change fixture establishes multiline layout");
        Configure(native, SyntaxLanguageProfile.Create("json", "sample.json"));
        Check(native.WrapCount(0) == wrappedLines, "native profile switching preserves existing wrap heights");
        Configure(native, SyntaxLanguageProfile.Create("plaintext", "sample.txt"));
        Check(native.WrapCount(0) == wrappedLines, "Plain Text switching preserves existing wrap heights");
        native.WrapMode = WinUIEditor.Wrap.None;
    }

    private static async Task MeasureVisibleStylingAsync(StringBuilder log, TextEditorCore core, WinUIEditor.Editor native)
    {
        Checkpoint("Visible styling measurement");
        core.SetSyntaxLanguage(DocumentLanguages.Find("cpp"), "sample.cpp");
        var source = new StringBuilder();
        for (var line = 0; line < 25000; line++) source.Append("int value = 42; /* note */\r");
        var bytes = Encoding.UTF8.GetBytes(source.ToString());
        using var baseline = await DocumentBaseline.CreateAsync(stream => stream.WriteAsync(bytes).AsTask(), BaselineOwner);
        var memory = Windows.System.MemoryManager.AppMemoryUsage;
        var timer = Stopwatch.StartNew();
        await core.LoadBaselineAsync(baseline, false);
        while (native.GetStyleAt(0) != 5 && timer.ElapsedMilliseconds < 10000) await Task.Delay(16);
        Check(native.GetStyleAt(0) == 5, "moderate source becomes styled through native idle scheduling");
        var initial = timer.ElapsedMilliseconds;
        var initialStyled = native.EndStyled;
        Check(initialStyled < native.Length, "initial styling does not unconditionally color the complete document");
        timer.Restart();
        var distant = native.PositionFromLine(24900);
        native.GotoPos(distant);
        while (native.GetStyleAt(distant) != 5 && timer.ElapsedMilliseconds < 10000) await Task.Delay(16);
        Check(native.GetStyleAt(distant) == 5, "distant scrolling converges through native idle scheduling");
        var scroll = timer.ElapsedMilliseconds;
        timer.Restart();
        native.SetSel(distant, distant + 3);
        native.PasteText("float");
        while (native.GetStyleAt(distant) != 5 && timer.ElapsedMilliseconds < 10000) await Task.Delay(16);
        Check(native.GetStyleAt(distant) == 5, "visible edit converges to keyword coloring");
        var edit = timer.ElapsedMilliseconds;
        var memoryDelta = (long)Windows.System.MemoryManager.AppMemoryUsage - (long)memory;
        log.AppendLine($"MEASURE: syntax {bytes.Length} bytes / 25,000 lines.");
        log.AppendLine($"  load+visible={initial} ms; initially styled={initialStyled} bytes.");
        log.AppendLine($"  distant scroll={scroll} ms; edit={edit} ms; app-memory delta={memoryDelta} bytes.");
        log.AppendLine("  No frame-rate/size guarantee.");
    }

    private static async Task CheckRegexPublicationAsync(WinUIEditor.Editor native)
    {
        var profile = SyntaxLanguageProfile.Create("json", "sample.json");
        Configure(native, profile);
        native.SetText(new string('x', 65537));
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.LongLine,
            "regex publication starts from a paused document with no optional style storage");
        var operation = native.ReplaceRegexAsync("^x+$", false, "{\"ok\":true}", 0, false, true);
        var rejected = false;
        var rejectedRaw = false;
        var result = default(WinUIEditor.EditorSearchResult);
        // The worker owns a read lease until its public operation completes.
        // Always drain it before asserting admission or touching the document.
        try
        {
            try { Configure(native, profile); }
            catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { rejected = true; }
            try { native.SetILexer(0); }
            catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { rejectedRaw = true; }
        }
        finally { result = await operation.AsCompletionTask(default); }
        Check(rejected, "an active regex read lease rejects changing lexer/style storage");
        Check(rejectedRaw, "the raw lexer setter observes the same actual in-flight regex admission");
        Check(result.Status == WinUIEditor.EditorSearchStatus.Found && native.GetText(native.Length) == "{\"ok\":true}" &&
            native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None,
            "regex Replace All publishes eligible short text from its paused source");
        native.Colourise(0, -1);
        Check(native.GetStyleAt(6) == 11,
            "committed regex replacement restores actual token styles without reinstalling its language");

        // The low-level control can use SCI_SETILEXER/manual styling without
        // the optional SetLexerLanguage controller installed by TextEditorCore.
        var rawView = new WinUIEditor.EditorBaseControl();
        var raw = rawView.Editor;
        raw.CodePage = 65001;
        raw.SetText("abc");
        Check((raw.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) == 0, "a generic native document starts with mandatory style storage");
        var rawResult = await raw.ReplaceRegexAsync("b", false, "B", 0, false, true).AsCompletionTask(default);
        raw.StartStyling(0, 0);
        raw.SetStyling(raw.Length, 7);
        Check(rawResult.Status == WinUIEditor.EditorSearchStatus.Found && raw.GetText(raw.Length) == "aBc" &&
            (raw.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) == 0 && raw.GetStyleAt(1) == 7,
            "regex publication preserves the generic native lexer's required style storage");
        GC.KeepAlive(rawView);
    }

    private static void CheckAdmission(WinUIEditor.Editor native)
    {
        Checkpoint("Admission: long lines/undo");
        Configure(native, SyntaxLanguageProfile.Create("json", "sample.json"));
        var longLine = new string('x', 65537);
        native.SetText("{}\r" + longLine + "\r{}\r" + longLine + "\r{}");
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.LongLine, "multiple long lines pause coloring");
        native.Colourise(0, -1);
        Check(native.GetStyleAt(0) == 0, "paused lexer supplies plain styles");
        native.InsertText(0, "{}\r");
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.LongLine, "insertion before long lines retains pause");
        var first = native.PositionFromLine(2);
        native.DeleteRange(first, 3);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.LongLine, "repairing one of multiple long lines retains pause");
        var second = native.PositionFromLine(4);
        native.DeleteRange(second, 3);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "repairing every long line resumes coloring");
        native.Undo();
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.LongLine, "undo restores admission pause");
        native.Redo();
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "redo resumes coloring");
        native.DeleteRange(0, 3);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "line deletion before repaired offenders shifts admission indices");

        native.SetText(new string('x', 40000) + "\r" + new string('x', 40000));
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "individual eligible lines remain admitted");
        native.DeleteRange(40000, 1);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.LongLine, "line merging pauses before lexing the merged long line");
        native.Undo();
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "undo split restores admission");

        native.UndoCollection = false;
        Checkpoint("Admission: line-count boundary");
        native.SetText(new string('\r', 200000));
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.LineCount, "native line-count budget pauses coloring");
        native.DeleteRange(0, 1);
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "native line-count budget resumes after repair");
        Checkpoint("Admission: byte-count boundary with bounded lines");
        var fixture = new StringBuilder(32 * 1024 * 1024 + 1);
        var line = new string('x', 1023) + "\r";
        for (var index = 0; index < 32768; index++) fixture.Append(line);
        fixture.Append('x');
        native.SetText(fixture.ToString());
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.DocumentSize, "canonical byte budget pauses before line scan");
        native.SetText("{\"ok\":true}");
        Check(native.SyntaxHighlightingPauseReason == WinUIEditor.EditorSyntaxPauseReason.None, "small replacement resumes a paused lexer");
        native.Colourise(0, -1);
        Check(native.GetStyleAt(6) == 11, "resumed lexer retains keyword configuration");
        native.UndoCollection = true;
    }

    private static void Configure(WinUIEditor.Editor native, SyntaxLanguageProfile profile)
    {
        native.SetLexerLanguage(profile.Lexer, profile.Keywords, profile.PropertyNames, profile.PropertyValues);
    }

    private static int[] ReadStyles(WinUIEditor.Editor native)
    {
        var styles = new int[checked((int)native.Length)];
        for (var index = 0; index < styles.Length; index++) styles[index] = native.GetStyleAt(index);
        return styles;
    }

    private static void EqualStyles(int[] expected, int[] actual, string name)
    {
        Check(expected.Length == actual.Length, name + " length");
        for (var index = 0; index < expected.Length; index++) Check(expected[index] == actual[index], name + " at " + index);
    }

    private static async Task WaitForSyntaxThemeAsync(TextEditorCore core, WinUIEditor.Editor native, ElementTheme theme)
    {
        var expected = ToNativeColor(SyntaxColorPalette.ForTheme(theme)[SyntaxColorRole.Keyword]);
        var timer = Stopwatch.StartNew();
        while ((core.ActualTheme != theme || native.StyleGetFore(5) != expected) && timer.ElapsedMilliseconds < 5000)
            await Task.Delay(16);
        Check(core.ActualTheme == theme && native.StyleGetFore(5) == expected,
            $"{theme} syntax palette reached the native editor; actual theme={core.ActualTheme}, " +
            $"expected color={expected:X6}, actual color={native.StyleGetFore(5):X6}");
    }

    private static int ToNativeColor(Windows.UI.Color color) => color.R | color.G << 8 | color.B << 16;
    private static void Checkpoint(string message) => File.WriteAllText(Path.Combine(
        ApplicationData.Current.LocalFolder.Path, "diagnostic.txt"), "Syntax: " + message);
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
    }
}
