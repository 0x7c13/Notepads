// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.Storage;
using Windows.System;
using Windows.UI.Xaml.Controls;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class SaveCloseRaceTests
{
    private static async Task PendingReplacementAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var editor = await OpenAsync(host, "queued-replace.txt", "cat"u8.ToArray());
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        var deadline = TimeSpan.FromSeconds(15);

        foreach (var dirty in new[] { false, true })
        {
            if (dirty)
            {
                native.SetSel(3, 3);
                editor.TypeText("!");
            }
            Check(editor.IsModified == dirty, "Save starts with the expected modification state.");
            var release = Signal();
            var entered = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => { entered.SetResult(); return release.Task; });
            Task<bool> replacing = null;
            Task<bool> saving = null;
            async Task<bool> SaveDirtyAsync() =>
                await editor.SaveContentToFileAndUpdateEditorStateAsync(editor.EditingFile) != null;
            try
            {
                await entered.Task.WaitAsync(deadline);
                replacing = editor.TestSourceFindAsync(new SearchContext(dirty ? "dog" : "cat"),
                    mode: FindAndReplaceMode.ReplaceAll, replacement: dirty ? "fox" : "dog");
                saving = dirty ? SaveDirtyAsync() : host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                Check(!saving.IsCompleted && !replacing.IsCompleted && core.HasPendingReplacement,
                    "A clean Ctrl+S and a dirty save both wait for the queued edit.");
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(new Task[] { held, replacing, saving }.Where(task => task != null)).WaitAsync(deadline);
            }
            Check(await replacing && await saving && !editor.IsModified && !core.HasPendingReplacement,
                "Save commits the replacement and advances the save point.");
            await BytesAsync(editor.EditingFile, dirty ? "fox!"u8.ToArray() : "dog"u8.ToArray(),
                "The physical file contains the queued replacement");
        }

        var middle = string.Concat(Enumerable.Repeat(new string('x', 127) + "\r", 9000));
        core.SelectAll();
        editor.TypeText("!cat" + middle + "tail");
        var history = native.UndoCurrent;
        var unblock = Signal();
        var gate = editor.TestHoldDocumentOperationAsync(() => unblock.Task);
        Task<bool> queued = null;
        try
        {
            queued = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.ReplaceAll, replacement: "fox");
            Check(core.TryHandlePendingHistoryAlias(VirtualKey.Y, VirtualKeyModifiers.Control) && core.HasPendingReplacement &&
                core.TryHandlePendingHistoryAlias(VirtualKey.Back, VirtualKeyModifiers.Menu),
                "Ctrl+Y preserves a queued command and Alt+Backspace cancels it.");
        }
        finally
        {
            unblock.TrySetResult();
            await gate.WaitAsync(deadline);
        }
        Check(!await queued.WaitAsync(deadline) && native.UndoCurrent == history && !core.HasPendingReplacement,
            "Canceling a queued replacement preserves prior history.");
        native.SetSel(0, 0);
        unblock = Signal();
        gate = editor.TestHoldDocumentOperationAsync(() => unblock.Task);
        try
        {
            queued = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.Replace, replacement: "fox");
            native.SetSel(5, 5);
        }
        finally
        {
            unblock.TrySetResult();
            await gate.WaitAsync(deadline);
        }
        Check(!await queued.WaitAsync(deadline) && native.UndoCurrent == history && native.CurrentPos == 5,
            "A queued single replacement cannot retarget a later selection.");
        foreach (var mode in new[] { FindAndReplaceMode.Replace, FindAndReplaceMode.ReplaceAll })
        {
            native.SetSel(0, 0);
            var pending = editor.TestSourceFindAsync(new SearchContext("tail", matchCase: true), mode: mode, replacement: "end");
            Check(!pending.IsCompleted && core.HasPendingReplacement && core.CanUndo &&
                (mode != FindAndReplaceMode.ReplaceAll || native.ReadOnly), "Undo starts during a suspended scan or native read lease.");
            Check(core.TestHandleCoreCommand(VirtualKey.Z, VirtualKeyModifiers.Control), "Ctrl+Z reaches the real Undo command.");
            Check(!await pending.WaitAsync(deadline) && !core.HasPendingReplacement && !native.ReadOnly &&
                native.UndoCurrent == history && editor.GetText() == "!cat" + middle + "tail",
                "Undo cancels an unpublished replacement and preserves the preceding action.");
        }

        var followUp = editor.TestSourceFindAsync(new SearchContext("cat", matchCase: true),
            mode: FindAndReplaceMode.Replace, replacement: "dog");
        var version = editor.TestCommandSearchVersion;
        Check(!followUp.IsCompleted && !core.HasPendingReplacement && native.UndoCurrent > history,
            "A committed edit no longer owns Undo while its next-match search yields.");
        native.SetSel(0, 1);
        Check(await followUp.WaitAsync(deadline) && editor.TestCommandSearchVersion != version && core.GetSelectedText() == "!",
            "A stale follow-up preserves both the committed result and the user's newer selection and revokes refocus.");
        core.Undo();
        Check(editor.GetText() == "!cat" + middle + "tail", "Undo after publication reverses just the replacement.");
        log.AppendLine("PASS: Save waits for queued replacements, Undo cancels before publication, stale continuation cannot refocus.");
    }

    private static async Task ActivePlaceholderSaveAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var original = host.Core.GetTabs().Single();
        var editor = (TextEditor)original.ReadyEditor;
        Check(editor.IsDocumentEmpty && !editor.IsModified && editor.EditingFile == null,
            "The replacement fixture must start with one clean empty untitled tab.");
        var destination = await host.Folder.CreateFileAsync("saving-empty-tab.txt");
        var incoming = await host.Folder.CreateFileAsync("incoming-during-save.txt");
        await FileIO.WriteBytesAsync(incoming, "incoming document"u8.ToArray());
        var entered = Signal();
        var release = Signal();
        editor.TestResolvingSaveTarget = () => { entered.TrySetResult(); return release.Task; };
        Task<bool> saving = null;
        Task<bool> opening = null;
        try
        {
            TestFileSavePicker.Reset();
            TestFileSavePicker.Results.Enqueue(destination);
            saving = host.Page.TestSaveDocumentAsync(editor, saveAs: true);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(editor.IsFileSaveActive && editor.EditingFile == null && !editor.IsModified,
                "The empty untitled tab must be actively saving before its new binding is published.");
            opening = host.Page.OpenFileAsync(incoming);
            Check(await opening.WaitAsync(TimeSpan.FromSeconds(15)),
                "An external file open must finish while the empty tab's Save As remains admitted.");
            Check(!saving.IsCompleted && host.Core.ContainsTab(original) && host.Core.GetTabCount() == 2 && host.Page.IsEnabled,
                "Opening another file must not start an automatic close of the actively saving empty tab.");
            release.TrySetResult();
            Check(await saving.WaitAsync(TimeSpan.FromSeconds(15)), "The admitted empty Save As must finish normally.");
            await editor.WaitForDocumentOperationsAsync();
            Check(host.Core.ContainsTab(original) && host.Core.GetTabCount() == 2 &&
                editor.EditingFile?.IsEqual(destination) == true && !editor.IsModified &&
                host.Core.GetTabs().Any(tab => tab.ReadyEditor?.EditingFile?.IsEqual(incoming) == true),
                "Both the newly saved original tab and incoming file must remain open after Save As settles.");
            await BytesAsync(destination, [], "The original tab saves its empty revision");
            await BytesAsync(incoming, "incoming document"u8.ToArray(), "The incoming file remains unchanged");
        }
        finally
        {
            release.TrySetResult();
            try
            {
                await Task.WhenAll(new[] { saving, opening }.Where(work => work != null))
                    .WaitAsync(TimeSpan.FromSeconds(20));
            }
            finally
            {
                editor.TestResolvingSaveTarget = null;
                TestFileSavePicker.Reset();
            }
        }
        log.AppendLine("PASS: opening another file during an empty tab's active Save As retains both the newly saved original tab and incoming document.");
    }

    private static async Task RevertConfirmationDuringCloseAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        Check(!ApplicationPreferences.IsSessionSnapshotEnabled,
            "The confirmation race requires the actual Save/Discard/Cancel window-close reminder.");
        var editor = await OpenAsync(host, "revert-confirmation-close.txt", "base"u8.ToArray());
        var file = editor.EditingFile;
        var tab = host.Core.GetTab(editor);
        editor.TypeText("draft");
        var draft = editor.GetText();
        var baseline = editor.LastSavedSnapshot.Baseline.File;
        Check(baseline != null, "The nonempty saved revision must have an actual baseline file to block.");
        using var blocker = new FileStream(baseline.Path, FileMode.Open, FileAccess.Read, FileShare.None);
        var clicked = Signal();
        RevertAllChangesConfirmationDialog confirmation = null;
        Task reverting = null;
        Task<bool> closing = null;
        void CloseAfterConfirmation(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        {
            // The constructor registered the confirmed action first. Start the
            // real close before ShowAsync can return and admit the revert body.
            closing = host.Page.TestCloseWindowAsync();
            clicked.TrySetResult();
        }
        try
        {
            reverting = host.Page.TestRevertAllChangesAsync();
            await ChooseDialogAsync(clicked.Task, "PrimaryButton", file.Name, whileDialogOpen: () =>
            {
                confirmation = ActiveVisibleDialog() as RevertAllChangesConfirmationDialog;
                Check(confirmation != null, "The real Revert confirmation must own the primary button.");
                confirmation.PrimaryButtonClick += CloseAfterConfirmation;
                return Task.CompletedTask;
            });
            Check(closing != null, "The confirmed Revert button must have requested actual window close.");
            await UntilAsync(() => closing.IsCompleted ||
                ActiveVisibleDialog() is AppCloseSaveReminderDialog or FileOpenErrorDialog,
                "The close request must reach its real reminder without a late revert error.");
            var reminder = ActiveVisibleDialog() as AppCloseSaveReminderDialog;
            Check(!closing.IsCompleted && reminder != null && !host.Page.IsEnabled,
                "Close must retain its real Save/Discard/Cancel reminder after Revert confirmation.");
            await reverting.WaitAsync(TimeSpan.FromSeconds(10));
            Check(ReferenceEquals(reminder, ActiveVisibleDialog()) && !reminder.IsAborted,
                "The confirmed-but-not-admitted revert must not replace or abort the active close reminder.");
            await ChooseDialogAsync(closing, "CloseButton");
            Check(!await closing && host.Page.IsEnabled && host.Core.ContainsTab(tab) &&
                editor.IsModified && editor.GetText() == draft,
                "Canceling close must preserve the draft when close supersedes a pending Revert confirmation.");
            await BytesAsync(file, "base"u8.ToArray(), "The superseded Revert and canceled close leave the user file intact");
        }
        finally
        {
            if (confirmation != null) confirmation.PrimaryButtonClick -= CloseAfterConfirmation;
            var draining = Task.WhenAll(new[] { reverting, closing }.Where(work => work != null));
            await UntilAsync(() =>
            {
                ActiveVisibleDialog()?.Hide();
                return draining.IsCompleted;
            }, "Confirmation-race cleanup must dismiss owned dialogs and drain both commands.");
            await draining;
        }
        log.AppendLine("PASS: actual Revert primary-button confirmation followed by window close preserves the close reminder and dirty draft without a late file error.");
    }
}
