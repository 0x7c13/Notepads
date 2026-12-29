// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class ClipboardContractTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var smartCopy = ApplicationPreferences.IsSmartCopyEnabled;
        try
        {
            ApplicationPreferences.IsSmartCopyEnabled = false;
            TestClipboard.Reset();
            var editor = await OpenAsync(host, "clipboard.txt", [0x61, 0x6c, 0x70, 0x68, 0x61, 0x0d, 0x0a, 0x62, 0x65, 0x74, 0x61]);
            var notification = (Notepads.Controls.InAppNotification)host.Page.FindName("StatusNotification");
            var copied = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("Clipboard_NotificationMsg_Copied");
            TestClipboard.AcceptWrites = false;
            host.Page.TestCopyFullPath();
            Check(TestClipboard.LastOptions != null && TestClipboard.FlushCount == 0 && !Equals(notification.Content, copied),
                "Rejected path copies must not flush unrelated content or report success.");
            TestClipboard.Reset();
            host.Page.TestCopyFullPath();
            Check(TestClipboard.FlushCount == 1 && await TestClipboard.GetContent().GetTextAsync() == editor.EditingFile.Path,
                "Copy full path must persist the selected file path.");
            await UntilAsync(() => Equals(notification.Content, copied), "A successful path copy must report success.");
            TestClipboard.Reset();
            editor.TryChangeLineEnding(LineEnding.Crlf);
            editor.TestNativeCore.SetTextSelectionPosition(2, 2);
            editor.CopyTextToWindowsClipboard(null);
            Check(await TestClipboard.GetContent().GetTextAsync() == "alpha\r\n", "Copy with no selection must publish the current line with the document EOL.");
            Selection(editor, 2, 2, "Copy current line must preserve the caret");
            Check(editor.GetText() == "alpha\rbeta" && !editor.IsModified, "Copy must preserve text and the native save point.");
            Check(TestClipboard.FlushCount == 1, "A successful managed copy must request clipboard persistence exactly once at the declared boundary.");
            Check(TestClipboard.GetContent().RequestedOperation == DataPackageOperation.Copy &&
                TestClipboard.LastOptions.IsAllowedInHistory && TestClipboard.LastOptions.IsRoamable,
                "Managed copy must declare its payload operation and persistence options at the isolated clipboard boundary.");
            log.AppendLine("PASS: clipboard/copy-line preserves caret and emits document line endings through DataPackage.");

            editor.TestNativeCore.SetTextSelectionPosition(6, 10);
            editor.CutSelectedTextToWindowsClipboard(null);
            Check(await TestClipboard.GetContent().GetTextAsync() == "beta" && editor.GetText() == "alpha\r", "Cut must publish exactly the selected text and delete that selection.");
            editor.TestNativeCore.Undo();
            Check(editor.GetText() == "alpha\rbeta" && !editor.IsModified, "One undo must restore cut text and the save point.");
            log.AppendLine("PASS: clipboard/cut selected text uses DataPackage and restores in one undo.");

            editor.TestNativeCore.SetTextSelectionPosition(2, 2);
            editor.CutSelectedTextToWindowsClipboard(null);
            Check(await TestClipboard.GetContent().GetTextAsync() == "alpha\r\n" && editor.GetText() == "beta" && editor.IsModified,
                "Successful Cut without a selection must publish and remove the whole current line including its line ending.");
            Selection(editor, 0, 0, "Cutting the current line must collapse the caret at the remaining line start");
            editor.TestNativeCore.Undo();
            Check(editor.GetText() == "alpha\rbeta" && !editor.IsModified,
                "One undo must restore the whole-line cut and its original save point.");
            log.AppendLine("PASS: clipboard/cut-line publishes and removes the current line, with one-step undo.");

            var package = new DataPackage();
            package.SetText("Ω\r\n🙂\nlast");
            TestClipboard.SetContentWithOptions(package, new ClipboardContentOptions());
            editor.TestNativeCore.SetTextSelectionPosition(0, 5);
            editor.TestNativeCore.TestExpectedPaste = "test-owned text";
            await editor.TestNativeCore.PastePlainTextFromWindowsClipboardAsync(null);
            Check(editor.GetText() == "alpha\rbeta" && !editor.IsModified,
                "A clipboard replacement after the physical key check must never enter the test document.");
            Selection(editor, 0, 5, "A rejected test paste preserves selection");
            editor.TestNativeCore.TestExpectedPaste = "Ω\r\n🙂\nlast";
            await editor.TestNativeCore.PastePlainTextFromWindowsClipboardAsync(null);
            Check(editor.TestNativeCore.TestExpectedPaste == null, "A verified paste consumes its expected value.");
            Check(editor.GetText() == "Ω\r🙂\rlast\rbeta", "Managed paste must replace selection and normalize mixed EOL without changing Unicode.");
            editor.TestNativeCore.Undo();
            Check(editor.GetText() == "alpha\rbeta", "Managed paste must be one undo unit.");
            log.AppendLine("PASS: clipboard/managed-paste normalizes mixed EOL and replaces selection atomically.");

            var smart = await OpenAsync(host, "smart-copy.txt", Encoding.UTF8.GetBytes("\r\n  Ω value  \r\n  "));
            ApplicationPreferences.IsSmartCopyEnabled = true;
            smart.TestNativeCore.SetTextSelectionPosition(0, "\r  Ω value  \r  ".Length);
            smart.CopyTextToWindowsClipboard(null);
            Check(await TestClipboard.GetContent().GetTextAsync() == "  Ω value", "Smart copy removes leading blank lines and trailing whitespace but preserves meaningful indentation.");
            Selection(smart, 1, 10, "Smart copy must leave exactly the trimmed document range selected");
            Check(!smart.IsModified, "Smart copy must not modify the document.");
            log.AppendLine("PASS: clipboard/smart-copy trims blank lines and trailing whitespace while retaining indentation.");

            VerifyRejectedCut(editor, log);
            await VerifyWholeLineWithNullAsync(host, log);
            await VerifyCutAdmissionAsync(host, log);
            await VerifyRejectedSmartCopyAsync(host, log);
        }
        finally
        {
            TestClipboard.Reset();
            ApplicationPreferences.IsSmartCopyEnabled = smartCopy;
        }
    }

    internal static async Task RunRejectedCutAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var smartCopy = ApplicationPreferences.IsSmartCopyEnabled;
        try
        {
            var editor = await OpenAsync(host, "rejected-cut.txt", [0x61, 0x6c, 0x70, 0x68, 0x61, 0x0d, 0x0a, 0x62, 0x65, 0x74, 0x61]);
            VerifyRejectedCut(editor, log);
            await VerifyCutAdmissionAsync(host, log);
            await VerifyRejectedSmartCopyAsync(host, log);
        }
        finally
        {
            TestClipboard.Reset();
            ApplicationPreferences.IsSmartCopyEnabled = smartCopy;
        }
    }

    private static async Task VerifyWholeLineWithNullAsync(FeatureTestHost host, StringBuilder log)
    {
        TestClipboard.Reset();
        const string line = "A\0Ω😀\0tail";
        const string expected = "A Ω😀 tail\r\n";
        var editor = await OpenAsync(host, "clipboard-nul.txt", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(line + "\r\nnext")]);
        var core = editor.TestNativeCore;
        core.SetTextSelectionPosition(1, 1);
        editor.CopyTextToWindowsClipboard(null);
        Check(await TestClipboard.GetContent().GetTextAsync() == expected,
            "Whole-line Copy must replace embedded NULs with spaces and retain the Unicode suffix.");
        Selection(editor, 1, 1, "Whole-line Copy must preserve the caret around NULs");
        Check(editor.GetText() == line + "\rnext" && !editor.IsModified, "Copy must preserve the original NULs.");

        TestClipboard.Reset();
        editor.CutSelectedTextToWindowsClipboard(null);
        Check(await TestClipboard.GetContent().GetTextAsync() == expected && editor.GetText() == "next" && editor.IsModified,
            "Whole-line Cut must publish the same complete text as Copy before deleting the line.");
        core.Undo();
        Check(editor.GetText() == line + "\rnext" && !editor.IsModified, "Undo must restore the original NULs and save point.");
        log.AppendLine("PASS: clipboard/whole-line Copy and Cut retain text after embedded NULs, with lossless undo.");
    }

    private static void VerifyRejectedCut(TextEditor editor, StringBuilder log)
    {
        ApplicationPreferences.IsSmartCopyEnabled = false;
        TestClipboard.Reset();
        TestClipboard.AcceptWrites = false;
        editor.TestNativeCore.SetTextSelectionPosition(2, 2);
        editor.CutSelectedTextToWindowsClipboard(null);
        Check(editor.GetText() == "alpha\rbeta" && !editor.IsModified, "Rejected clipboard write must not cut document text.");
        Selection(editor, 2, 2, "Rejected clipboard write must preserve the original caret instead of selecting the current line");
        Check(TestClipboard.FlushCount == 0, "Rejected clipboard content must never be flushed.");
        foreach (var duringFlush in new[] { false, true })
        {
            TestClipboard.Reset();
            if (duringFlush) TestClipboard.FlushFailure = new InvalidOperationException("Unavailable clipboard persistence.");
            else TestClipboard.WriteFailure = new InvalidOperationException("Clipboard is unavailable.");
            editor.CutSelectedTextToWindowsClipboard(null);
            Check(editor.GetText() == "alpha\rbeta" && !editor.IsModified, "A clipboard exception must preserve document text.");
            Selection(editor, 2, 2, "A clipboard exception must restore the temporary line selection");
        }
        TestClipboard.Reset();
        TestClipboard.AcceptWrites = false;
        editor.TestNativeCore.SetTextSelectionPosition(1, 4);
        editor.CutSelectedTextToWindowsClipboard(null);
        Selection(editor, 1, 4, "Rejected Cut must preserve an existing nonempty selection");
        log.AppendLine("PASS: clipboard/rejected-cut preserves text, save point and caret.");
    }

    private static async Task VerifyCutAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "cut-admission.txt", Encoding.UTF8.GetBytes("alpha\r\nbeta"));
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        var menu = (TextEditorContextFlyout)editor.GetContextFlyout();
        ApplicationPreferences.IsSmartCopyEnabled = false;
        native.SetSel(native.Length, native.Length);
        core.TypeText("!");
        core.TypeText("?");
        core.Undo();
        core.SetTextSelectionPosition(1, 4);
        menu.TestFeatureRefresh();
        Check(core.CanUndo && core.CanRedo && menu.Undo.IsEnabled && menu.Redo.IsEnabled &&
            menu.Cut.IsEnabled && menu.Copy.IsEnabled && menu.Paste.IsEnabled,
            "The admission fixture must start with real undo and redo history plus enabled mutation commands.");
        var text = editor.GetText();
        var modified = editor.IsModified;
        var cutRequests = 0;
        void CutRequested(object sender, EventArgs args) => cutRequests++;
        core.CutSelectedTextToWindowsClipboardRequested += CutRequested;
        try
        {
            foreach (var state in new[] { "read lease", "read-only", "disabled" })
            {
                var enabled = core.IsEnabled;
                var readOnly = native.ReadOnly;
                using var reader = state == "read lease" ? native.AcquireUtf8Reader() : null;
                try
                {
                    if (state == "read-only") native.ReadOnly = true;
                    if (state == "disabled") core.IsEnabled = false;
                    Check(!core.CanEdit, "The fixture must reject mutation during " + state + ".");
                    foreach (var hasSelection in new[] { false, true })
                    {
                        var start = hasSelection ? 1 : 2;
                        var end = hasSelection ? 4 : 2;
                        core.SetTextSelectionPosition(start, end);
                        menu.TestFeatureRefresh();
                        Check(!menu.Undo.IsEnabled && !menu.Redo.IsEnabled && !menu.Cut.IsEnabled && !menu.Paste.IsEnabled &&
                            menu.Copy.IsEnabled == (hasSelection && state != "disabled") && menu.SelectAll.IsEnabled == (state != "disabled"),
                            "Context mutation commands share the actual admission gate while Copy retains selection-based availability: " + state);
                        foreach (var command in new (string Name, Action Run)[]
                        {
                            ("outer Cut", () => editor.CutSelectedTextToWindowsClipboard(null)),
                            ("Ctrl+X", () => Check(core.TestHandleCoreCommand(VirtualKey.X, VirtualKeyModifiers.Control), "Ctrl+X must reach its real registered command.")),
                            ("Shift+Delete", () => Check(core.TestHandleCoreCommand(VirtualKey.Delete, VirtualKeyModifiers.Shift), "Shift+Delete must reach its real registered command."))
                        })
                        {
                            TestClipboard.Reset();
                            var sentinel = new DataPackage();
                            sentinel.SetText("untouched clipboard sentinel Ω");
                            TestClipboard.SetContent(sentinel);
                            var revision = native.DocumentRevision;
                            var contentVersion = core.ContentVersion;
                            var undoPosition = native.UndoCurrent;
                            command.Run();
                            Check(await TestClipboard.GetContent().GetTextAsync() == "untouched clipboard sentinel Ω" &&
                                TestClipboard.LastOptions == null && TestClipboard.FlushCount == 0,
                                "Rejected " + command.Name + " must not write or flush the clipboard during " + state + ".");
                            Selection(editor, start, end, "Rejected " + command.Name + " preserves caret/selection during " + state);
                            Check(editor.GetText() == text && editor.IsModified == modified && native.DocumentRevision == revision &&
                                core.ContentVersion == contentVersion && native.UndoCurrent == undoPosition && cutRequests == 0,
                                "Rejected Cut preserves document revision/save point/undo and does not publish a keyboard Cut request: " + state);
                        }
                    }
                    if (state == "disabled")
                    {
                        core.SetTextSelectionPosition(1, 4);
                        TestClipboard.Reset();
                        var sentinel = new DataPackage();
                        sentinel.SetText("disabled Copy sentinel");
                        TestClipboard.SetContent(sentinel);
                        var selectionRevision = native.SelectionRevision;
                        var copyRequests = 0;
                        void CopyRequested(object sender, EventArgs args) => ++copyRequests;
                        core.CopyTextToWindowsClipboardRequested += CopyRequested;
                        try
                        {
                            Check(core.TestHandleCoreCommand(VirtualKey.C, VirtualKeyModifiers.Control) &&
                                core.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Control),
                                "Both Copy keyboard aliases reach their real command adapters while disabled.");
                        }
                        finally { core.CopyTextToWindowsClipboardRequested -= CopyRequested; }
                        editor.CopyTextToWindowsClipboard(null);
                        core.SelectAll();
                        Check(await TestClipboard.GetContent().GetTextAsync() == "disabled Copy sentinel" &&
                            TestClipboard.LastOptions == null && TestClipboard.FlushCount == 0 && native.SelectionRevision == selectionRevision && copyRequests == 0,
                            "Disabled Copy and Select All reject both clipboard and selection effects.");
                        Selection(editor, 1, 4, "Disabled Copy/Select All preserve the original range");
                    }
                    if (state != "disabled")
                    {
                        TestClipboard.Reset();
                        core.SetTextSelectionPosition(1, 4);
                        editor.CopyTextToWindowsClipboard(null);
                        Check(await TestClipboard.GetContent().GetTextAsync() == "lph" && TestClipboard.FlushCount == 1,
                            "Read-only and leased documents must retain legal Copy: " + state);
                        Selection(editor, 1, 4, "Legal read-only Copy preserves its selection");
                        editor.ShowFindAndReplaceControl(showReplaceBar: false);
                        Check(editor.TestFindNotification.IsOpen, "Read-only and leased documents must retain legal Find: " + state);
                        editor.HideFindAndReplaceControl();
                        core.SelectAll();
                        Selection(editor, 0, editor.GetText().Length, "Read-only and leased documents retain legal Select All");
                    }
                }
                finally
                {
                    core.IsEnabled = enabled;
                    if (state == "read-only") native.ReadOnly = readOnly;
                }
            }
            core.SetTextSelectionPosition(1, 4);
            menu.TestFeatureRefresh();
            Check(core.CanEdit && menu.Undo.IsEnabled && menu.Redo.IsEnabled && menu.Cut.IsEnabled && menu.Paste.IsEnabled,
                "Releasing the edit guards must restore mutation-menu admission without discarding undo/redo history.");
        }
        finally
        {
            core.CutSelectedTextToWindowsClipboardRequested -= CutRequested;
            TestClipboard.Reset();
        }
        log.AppendLine("PASS: clipboard/rejected-cut blocks outer Cut, Ctrl+X and Shift+Delete before clipboard/selection effects under leases, read-only and disabled states; mutation menus agree and read-only Copy/Find remain usable.");
    }

    private static async Task VerifyRejectedSmartCopyAsync(FeatureTestHost host, StringBuilder log)
    {
        const string original = "\r  Ω value  \r  ";
        var editor = await OpenAsync(host, "rejected-smart-copy.txt", Encoding.UTF8.GetBytes(original));
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        ApplicationPreferences.IsSmartCopyEnabled = true;
        foreach (var failure in new[] { "rejected", "write", "flush" })
        {
            TestClipboard.Reset();
            var sentinel = new DataPackage();
            sentinel.SetText("failed Smart Copy sentinel");
            TestClipboard.SetContent(sentinel);
            if (failure == "rejected") TestClipboard.AcceptWrites = false;
            else if (failure == "write") TestClipboard.WriteFailure = new InvalidOperationException("Unavailable clipboard.");
            else TestClipboard.FlushFailure = new InvalidOperationException("Unavailable clipboard persistence.");
            native.SetSel(native.Length, 0); // Keep the directed selection, not just its sorted endpoints.
            var anchor = native.Anchor;
            var caret = native.CurrentPos;
            var selectionRevision = native.SelectionRevision;
            var revision = native.DocumentRevision;
            editor.CopyTextToWindowsClipboard(null);
            Check(native.Anchor == anchor && native.CurrentPos == caret && native.SelectionRevision == selectionRevision &&
                native.DocumentRevision == revision && editor.GetText() == original && !editor.IsModified,
                "Failed Smart Copy preserves the exact directed selection and its revision without compensating SetSel: " + failure);
            Check(TestClipboard.FlushCount == (failure == "flush" ? 1 : 0), "Smart Copy flush follows actual write admission.");
            if (failure != "flush")
                Check(await TestClipboard.GetContent().GetTextAsync() == "failed Smart Copy sentinel",
                    "Refused or throwing Smart Copy publication leaves the sentinel clipboard intact.");
        }
        TestClipboard.Reset();
        core.SetTextSelectionPosition(0, original.Length);
        editor.CopyTextToWindowsClipboard(null);
        Check(await TestClipboard.GetContent().GetTextAsync() == "  Ω value" && TestClipboard.FlushCount == 1,
            "Successful Smart Copy still publishes trimmed Unicode text and requests persistence once.");
        Selection(editor, 1, 10, "Only successful Smart Copy commits its trimmed selection");
        Check(!editor.IsModified, "Successful Smart Copy preserves document/save-point state.");
        log.AppendLine("PASS: clipboard/rejected-smart-copy leaves directed selection and SelectionRevision intact for refusal/write/flush failure; success alone commits the trim.");
    }
}
