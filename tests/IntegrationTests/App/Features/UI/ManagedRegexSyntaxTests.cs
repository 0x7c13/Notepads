// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Theming;
using WinUIEditor;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class ManagedRegexSyntaxTests
{
    internal static async Task RunAsync(FeatureTestHost host, StringBuilder log)
    {
        var original = host.Core.GetSelectedTab();
        var editor = (TextEditor)await host.Core.CreateNewTextEditorAsync("managed-regex-syntax.txt");
        host.Core.OpenTextEditor(editor);
        var tab = host.Core.GetTab(editor);
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        try
        {
            await UntilAsync(() => editor.IsLoaded && core.IsLoaded, "The managed regex/syntax fixture uses its actual loaded editor.");
            foreach (var kind in new[] { "find", "find-all", "replace", "replace-all", "canceled-find" })
            {
                editor.SetLanguageOverride("plaintext");
                core.SelectAll();
                editor.TypeText("{\"ok\":true} // note\r");
                core.SetTextSelectionPosition(0, 0);
                using var cancellation = new CancellationTokenSource();
                var installed = core.TestInstalledSyntaxProfile;
                var lexer = native.GetLexerLanguage();
                var installs = core.TestSyntaxInstallCount;
                var context = new SearchContext("true", matchCase: true, useRegex: true);
                Task<EditorSearchResult> work = kind switch
                {
                    "find-all" => FindAllSummaryAsync(core, context, cancellation.Token),
                    "replace" => core.ReplaceAsync(context, "false", cancellationToken: cancellation.Token),
                    "replace-all" => core.ReplaceAllAsync(context, "false", cancellation.Token),
                    _ => core.FindAsync(context, cancellationToken: cancellation.Token)
                };
                try
                {
                    // Native unconditionally switches to its worker and returns
                    // through this UI apartment. Do not yield this UI turn until
                    // every concurrent metadata request has been exercised.
                    Check(!work.IsCompleted && native.ReadOnly && core.TestNativeRegexOperations > 0 && editor.CanChangeLanguage,
                        "The actual managed " + kind + " owns its native worker/read lease while language commands remain admissible.");
                    var rejected = false;
                    var direct = SyntaxLanguageProfile.Create("python", null);
                    try { native.SetLexerLanguage(direct.Lexer, direct.Keywords, direct.PropertyNames, direct.PropertyValues); }
                    catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { rejected = true; }
                    Check(rejected, "Direct native lexer mutation remains rejected by the actual active regex job.");
                    if (kind == "canceled-find") cancellation.Cancel();
                    editor.SetLanguageOverride("csharp");
                    editor.SetLanguageOverride("python");
                    editor.SetLanguageOverride(null);
                    var rename = editor.RenameAsync("managed-" + kind + ".jsonc", expectedFile: null);
                    Check(rename.IsCompletedSuccessfully && editor.LanguageOverride == null && editor.DocumentLanguage.Id == "json" &&
                        core.TestDesiredSyntaxProfile == "json:jsonc" && core.TestInstalledSyntaxProfile == installed &&
                        native.GetLexerLanguage() == lexer && core.TestSyntaxInstallPending && core.TestSyntaxInstallCount == installs,
                        "Outer language changes, automatic detection and a synchronous real draft rename accept the latest JSONC request without touching leased style storage.");
                    await rename;
                }
                finally
                {
                    try
                    {
                        var result = await work.WaitAsync(TimeSpan.FromSeconds(15));
                        Check(kind == "canceled-find" ? result.Status == EditorSearchStatus.Canceled : result.Status == EditorSearchStatus.Found,
                            "The actual managed regex operation completes with its expected result: " + kind);
                    }
                    catch (OperationCanceledException) when (kind == "canceled-find") { }
                }
                Check(core.TestNativeRegexOperations == 0 && !native.ReadOnly && !core.TestSyntaxInstallPending &&
                    core.TestInstalledSyntaxProfile == "json:jsonc" && core.TestDesiredSyntaxProfile == "json:jsonc" &&
                    core.TestSyntaxInstallCount == installs + 1 && native.GetLexerLanguage() == "json" &&
                    native.GetProperty("lexer.json.allow.comments") == "1",
                    "Draining the actual job applies exactly one latest profile and its filename-specific property, including cancellation.");
                native.Colourise(0, -1);
                var text = editor.GetText();
                var keyword = text.IndexOf(kind is "replace" or "replace-all" ? "false" : "true", StringComparison.Ordinal);
                var comment = text.IndexOf("//", StringComparison.Ordinal);
                Check(keyword >= 0 && native.GetStyleAt(keyword) == 11 && comment >= 0 &&
                    core.TestAppliedSyntaxRole(native.GetStyleAt(comment)) == SyntaxColorRole.Comment,
                    "The final native lexer produces real JSON keyword/comment style bytes matching the installed managed token map.");
            }

            await CheckIndentationSyntaxDrainAsync(editor, core, native);

            using (native.AcquireUtf8Reader())
            {
                editor.SetLanguageOverride("csharp");
                Check(native.ReadOnly && native.GetLexerLanguage() == "cpp" && core.TestInstalledSyntaxProfile == "csharp:jsonc" && !core.TestSyntaxInstallPending,
                    "An ordinary read-only reader lease still permits style installation; only active managed regex work defers it.");
            }
            native.ReadOnly = true;
            try
            {
                editor.SetLanguageOverride("python");
                Check(native.GetLexerLanguage() == "python" && core.TestInstalledSyntaxProfile == "python:jsonc" && !core.TestSyntaxInstallPending,
                    "A permanently read-only document can still change language without a pending job or retry loop.");
            }
            finally { native.ReadOnly = false; }

            core.SelectAll();
            editor.TypeText("cat");
            var edit = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            var title = editor.RenameAsync("renamed-draft.txt", expectedFile: null);
            await Task.WhenAll(edit, title).WaitAsync(TimeSpan.FromSeconds(15));
            Check(await edit && editor.GetText() == "dog" && editor.EditingFile == null && editor.FileNamePlaceholder == "renamed-draft.txt",
                "A draft rename joins the document queue without canceling the admitted outer replacement.");
            log.AppendLine("PASS: actual managed regex Find/FindAll/Replace/ReplaceAll/cancel defer outer language/automatic/rename requests until native drain, install one latest JSONC lexer with matching token styles, retain the direct native busy guard and permit ordinary read-only styling.");
        }
        finally
        {
            host.Core.SwitchTo(original);
            host.Core.DeleteTab(tab);
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task<EditorSearchResult> FindAllSummaryAsync(TextEditorCore core, SearchContext context, CancellationToken cancellation) =>
        (await core.FindAllAsync(context, cancellation)).Summary;
}
