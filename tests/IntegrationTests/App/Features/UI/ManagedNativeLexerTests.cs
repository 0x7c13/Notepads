// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Theming;
using Windows.UI.Xaml;
using WinUIEditor;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class ManagedRegexSyntaxTests
{
    private static async Task CheckIndentationSyntaxDrainAsync(TextEditor editor, TextEditorCore core, Editor native)
    {
        foreach (var cancel in new[] { false, true })
        {
            editor.SetLanguageOverride("plaintext");
            core.SetText("\talpha\r\tbeta\r");
            core.SetIndentationOverride(-1);
            native.TabWidth = 4;
            var text = core.GetText();
            var installed = core.TestInstalledSyntaxProfile;
            var installs = core.TestSyntaxInstallCount;
            var observed = 0;
            using var cancellation = new CancellationTokenSource();
            core.TestIndentationReplacementObservationFailure = null;
            core.TestIndentationReplacementStarted = () =>
            {
                ++observed;
                Check(!native.ReadOnly && core.TestNativeLexerOperations == 1 && !core.IsInputEnabled && !core.TestInputGate.IsEnabled && !editor.CanChangeLanguage,
                    "The real undoable replacement owns its native lexer lease while UI language commands remain disabled.");
                var direct = SyntaxLanguageProfile.Create("csharp", null);
                var rejected = false;
                try { native.SetLexerLanguage(direct.Lexer, direct.Keywords, direct.PropertyNames, direct.PropertyValues); }
                catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { rejected = true; }
                Check(rejected, "The actual native stream replacement retains its direct lexer-mutation guard.");
                // Queued automatic detection reaches this same core boundary
                // without requiring a user command on the disabled editor.
                core.SetSyntaxLanguage(DocumentLanguages.Find("csharp"), "pending.cs");
                core.SetSyntaxLanguage(DocumentLanguages.Find("python"), "pending.py");
                Check(core.TestDesiredSyntaxProfile.StartsWith("python", StringComparison.Ordinal) &&
                    core.TestInstalledSyntaxProfile == installed && core.TestSyntaxInstallPending && core.TestSyntaxInstallCount == installs,
                    "Core language requests from automatic detection retain one latest desired profile until actual native completion.");
                if (cancel) cancellation.Cancel();
            };
            var canceled = false;
            try
            {
                try { await core.ConvertIndentationAsync(false, Guid.NewGuid(), cancellation.Token).WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (OperationCanceledException) when (cancel) { canceled = true; }
                Check(core.TestIndentationReplacementObservationFailure == null,
                    "The synchronous actual-native observer found no failed assertion: " + core.TestIndentationReplacementObservationFailure);
                Check(observed == 1 && canceled == cancel && core.TestNativeLexerOperations == 0 && !native.ReadOnly &&
                    !core.TestSyntaxInstallPending && core.TestInstalledSyntaxProfile.StartsWith("python", StringComparison.Ordinal) &&
                    core.TestSyntaxInstallCount == installs + 1 && native.GetLexerLanguage() == "python" && core.IsInputEnabled,
                    "Successful and canceled indentation work drain the real lease and apply exactly one latest profile before returning.");
                Check(core.GetText() == (cancel ? text : "    alpha\r    beta\r"),
                    "Cancellation preserves original text; successful conversion publishes the actual converted indentation.");
            }
            finally { core.TestIndentationReplacementStarted = null; }
        }
    }

#if DEBUG
    internal static async Task CheckPostCommitSyntaxStatusAsync(TextEditorCore core)
    {
        const int failStyleAllocation = 0x4E500001;
        var native = core.TestFeatureNative;
        var visibility = core.Visibility;
        core.SetText("{\"ok\":true}");
        core.SetSyntaxLanguage(DocumentLanguages.Find("json"), "post-commit.json");
        core.RetrySyntaxHighlighting();
        var changes = 0;
        void Changed(object sender, EventArgs args) => ++changes;
        core.SyntaxStatusChanged += Changed;
        try
        {
            // A hidden owner cannot rely on a future paint/UpdateUI to reconcile
            // the memory pause published after the final Modified notification.
            core.Visibility = Visibility.Collapsed;
            native.PrivateLexerCall(failStyleAllocation, 1);
            var result = await core.ReplaceAllAsync(new SearchContext("true", matchCase: true, useRegex: true), "false");
            Check(result.Status == EditorSearchStatus.Found && core.GetText() == "{\"ok\":false}" &&
                native.SyntaxHighlightingPauseReason == EditorSyntaxPauseReason.Memory &&
                core.SyntaxPauseReason == EditorSyntaxPauseReason.Memory && changes == 1 && !core.TestSyntaxInstallPending,
                "Managed regex completion immediately reconciles one post-commit memory-pause event without a pending lexer install or future paint.");
        }
        finally
        {
            native.PrivateLexerCall(failStyleAllocation, 0);
            core.SyntaxStatusChanged -= Changed;
            core.Visibility = visibility;
            core.RetrySyntaxHighlighting();
        }
    }
#endif
}
