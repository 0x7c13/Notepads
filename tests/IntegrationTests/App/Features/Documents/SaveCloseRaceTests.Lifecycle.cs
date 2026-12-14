// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Workspace;
using NotepadsIntegrationTests;
using Windows.Storage;
using Windows.System;
using Windows.UI.Xaml.Controls;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class SaveCloseRaceTests
{
    private sealed class BusyNotice : INotificationDelegate
    {
        internal string Message;
        internal int BusyCount;
        public void PostNotification(string notification, int duration)
        {
            Message = notification;
            if (notification == Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("EditorTools_ReplacementBusy"))
                BusyCount++;
        }
    }

    private static async Task SaveAllReplacementAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(30);
        foreach (var scenario in new[] { "picker", "regex-picker", "cancel-picker", "slow", "selection", "later-edit", "stale-draft" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var regex = scenario == "regex-picker";
            var pick = regex || scenario is "picker" or "cancel-picker";
            var first = pick ? (TextEditor)host.Core.GetTabs().Single().ReadyEditor :
                await OpenAsync(host, "first.txt", "first"u8.ToArray());
            first.TypeText("draft");
            var destination = first.EditingFile ?? await host.Folder.CreateFileAsync("draft.txt");
            var staleDraft = scenario == "stale-draft";
            var laterEdit = scenario == "later-edit" || staleDraft;
            TextEditor editor;
            if (staleDraft)
            {
                editor = (TextEditor)await host.Core.CreateNewTextEditorAsync("draft");
                host.Core.OpenTextEditor(editor);
                // Standalone commands are allowed before the first Loaded. Wait
                // for presentation so switching away exercises the visibility gate.
                await UntilAsync(() => editor.IsLoaded && editor.TestNativeCore.IsLoaded && editor.CanExecuteSourceCommand &&
                    ReferenceEquals(host.Core.GetSelectedReadyEditor(), editor), "The draft must be loaded and selected.");
                editor.TypeText("cat cat");
            }
            else editor = await OpenAsync(host, "second.txt", "cat cat"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(0, 0);
            var writing = Signal();
            var releaseFirst = Signal();
            var releaseEdit = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => releaseEdit.Task);
            Task<bool> edit = null, save = null;
            try
            {
                TestFileSavePicker.Reset();
                if (pick) TestFileSavePicker.Results.Enqueue(scenario == "cancel-picker" ? null : destination);
                else first.TestResolvingSaveTarget = () => { writing.TrySetResult(); return releaseFirst.Task; };
                edit = editor.TestSourceFindAsync(new SearchContext("cat", matchCase: true, useRegex: regex),
                    mode: FindAndReplaceMode.Replace, replacement: "dog");
                Check(editor.HasPendingReplacement && !edit.IsCompleted, "Save All must overlap a queued edit.");
                save = host.Page.TestSaveAllDocumentsAsync();
                if (regex)
                {
                    await Task.Yield();
                    Check(!save.IsCompleted && editor.HasPendingReplacement && editor.CanExecuteSourceCommand &&
                        ReferenceEquals(host.Core.GetSelectedReadyEditor(), editor) && TestFileSavePicker.LastCreated == null,
                        "Save All must leave the queued regex on screen until it can finish.");
                    releaseEdit.TrySetResult();
                    Check(await edit.WaitAsync(deadline), "The picker must not cancel a single regex replacement.");
                }
                else if (!pick)
                {
                    await writing.Task.WaitAsync(deadline);
                    host.Core.SwitchTo(first);
                }
                await UntilAsync(() => !editor.CanExecuteSourceCommand && ReferenceEquals(host.Core.GetSelectedReadyEditor(), first),
                    "The picker or explicit switch must select the earlier tab.");
                if (!regex)
                    Check(!save.IsCompleted && editor.HasPendingReplacement && (!pick || TestFileSavePicker.Results.Count == 0),
                        "The batch must retain the same pending edit across the switch: " + scenario);
                if (scenario == "selection") native.SetSel(4, 4);
                releaseEdit.TrySetResult();
                Check(await edit.WaitAsync(deadline) == (scenario != "selection"), "Batch edit result: " + scenario);
                if (laterEdit)
                {
                    host.Core.SwitchTo(editor);
                    await UntilAsync(() => editor.CanExecuteSourceCommand, "Return to the edited tab.");
                    editor.TypeText("!");
                }
            }
            finally
            {
                releaseEdit.TrySetResult();
                releaseFirst.TrySetResult();
                try
                {
                    await Task.WhenAll(new Task[] { held, edit, save }.Where(task => task != null)).WaitAsync(deadline);
                    if (staleDraft) Check(TestFileSavePicker.LastCreated == null, "Do not prompt for an obsolete draft revision.");
                }
                finally { first.TestResolvingSaveTarget = null; TestFileSavePicker.Reset(); }
            }
            var written = scenario != "selection" && !laterEdit;
            Check(await save == (scenario is "picker" or "regex-picker" or "slow") && first.IsModified == (scenario == "cancel-picker") &&
                editor.IsModified == laterEdit && !editor.HasPendingReplacement &&
                editor.GetText() == (scenario == "selection" ? "cat cat" : laterEdit ? "dog! cat" : "dog cat"),
                "Save All must preserve cancellation and reject changes after the original edit: " + scenario);
            if (!staleDraft)
                await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(written ? "dog cat" : "cat cat"),
                    "Save All writes only the requested replacement: " + scenario);
        }
        log.AppendLine("PASS: Save All protects pending edits through picker and slow writes without saving later input.");
    }

    private static async Task SaveAllBehindSaveAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var deadline = TimeSpan.FromSeconds(30);
        var first = await OpenAsync(host, "earlier.txt", "first"u8.ToArray());
        first.TypeText("draft");
        var editor = await OpenAsync(host, "later.txt", "cat"u8.ToArray());
        var native = editor.TestNativeCore.TestFeatureNative;
        native.SetSel(3, 3);
        editor.TypeText("?");
        native.SetSel(0, 0);
        var captured = Signal();
        var releaseSave = Signal();
        var releaseFirst = Signal();
        var releaseEdit = Signal();
        var firstHeld = first.TestHoldDocumentOperationAsync(() => releaseFirst.Task);
        editor.TestSaveReaderCaptured = () => { captured.TrySetResult(); return releaseSave.Task; };
        Task held = null;
        Task<bool> earlier = null, edit = null, batch = null;
        try
        {
            earlier = host.Page.TestSaveDocumentAsync(editor);
            await captured.Task.WaitAsync(deadline);
            held = editor.TestHoldDocumentOperationAsync(() => releaseEdit.Task);
            edit = editor.TestSourceFindAsync(new SearchContext("cat", matchCase: true),
                mode: FindAndReplaceMode.Replace, replacement: "dog");
            Check(editor.IsModified && editor.HasPendingReplacement, "The earlier save must precede the pending edit.");
            batch = host.Page.TestSaveAllDocumentsAsync();
            releaseSave.TrySetResult();
            Check(await earlier.WaitAsync(deadline) && !editor.IsModified && editor.HasPendingReplacement,
                "The earlier save marks the tab clean while its edit is still queued.");
            await BytesAsync(editor.EditingFile, "cat?"u8.ToArray(), "Before the queued replacement");
            releaseFirst.TrySetResult();
            await UntilAsync(() => batch.IsCompleted || host.Page.TestWaitingForReplacementSave,
                "The batch must reach the second tab.");
            Check(!batch.IsCompleted, "A prior save cannot satisfy the replacement requested by Save All.");
        }
        finally
        {
            editor.TestSaveReaderCaptured = null;
            releaseSave.TrySetResult();
            releaseFirst.TrySetResult();
            releaseEdit.TrySetResult();
            await Task.WhenAll(new Task[] { firstHeld, held, earlier, edit, batch }.Where(task => task != null)).WaitAsync(deadline);
        }
        Check(await edit && await batch && !editor.IsModified, "Save All must wait for and persist the replacement.");
        await BytesAsync(editor.EditingFile, "dog?"u8.ToArray(), "After the queued replacement");
        log.AppendLine("PASS: an earlier save cannot mark a queued replacement as already saved.");
    }

    private static async Task SaveAllPublishedReplacementAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(30);
        foreach (var scenario in new[] { "save", "save-as", "follow-up" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var first = await OpenAsync(host, "earlier.txt", "first"u8.ToArray());
            first.TypeText("draft");
            var followUp = scenario == "follow-up";
            var original = followUp ? "cat" + new string('x', 1024 * 1024) + "cat" : "cat";
            var editor = await OpenAsync(host, "later.txt", Encoding.UTF8.GetBytes(original));
            var file = editor.EditingFile;
            var native = editor.TestNativeCore.TestFeatureNative;
            var writes = 0;
            editor.FileSaved += (_, _) => writes++;
            if (!followUp)
            {
                native.SetSel(3, 3);
                editor.TypeText("?");
            }
            native.SetSel(0, 0);
            var writing = Signal();
            var releaseFirst = Signal();
            var releaseEdit = Signal();
            first.TestResolvingSaveTarget = () => { writing.TrySetResult(); return releaseFirst.Task; };
            var held = followUp ? Task.CompletedTask : editor.TestHoldDocumentOperationAsync(() => releaseEdit.Task);
            Task<bool> edit = null, batch = null;
            try
            {
                TestFileSavePicker.Reset();
                edit = editor.TestSourceFindAsync(new SearchContext("cat", matchCase: true),
                    mode: FindAndReplaceMode.Replace, replacement: "dog");
                Check(editor.IsModified && !edit.IsCompleted &&
                    (followUp ? editor.TestNativeCore.HasReplacementFollowUp : editor.HasPendingReplacement),
                    "The batch must capture a dirty tab during the intended replacement phase: " + scenario);
                batch = host.Page.TestSaveAllDocumentsAsync();
                await writing.Task.WaitAsync(deadline);
                releaseEdit.TrySetResult();
                Check(await edit.WaitAsync(deadline) && !batch.IsCompleted, "The first write still holds the batch.");
                if (followUp)
                    editor.TypeText("!");
                else
                {
                    if (scenario == "save-as") TestFileSavePicker.Results.Enqueue(await host.Folder.CreateFileAsync("rebound.txt"));
                    Check(await host.Page.TestSaveDocumentAsync(editor, saveAs: scenario == "save-as").WaitAsync(deadline) &&
                        !editor.IsModified && writes == 1, "The independent save must finish before the batch resumes.");
                }
            }
            finally
            {
                releaseEdit.TrySetResult();
                releaseFirst.TrySetResult();
                try { await Task.WhenAll(new Task[] { held, edit, batch }.Where(task => task != null)).WaitAsync(deadline); }
                finally { first.TestResolvingSaveTarget = null; TestFileSavePicker.Reset(); }
            }
            Check(await batch != followUp && writes == (followUp ? 0 : 1) && editor.IsModified == followUp,
                "Save All must skip a separately saved file and exclude input after publication: " + scenario);
            await BytesAsync(file, Encoding.UTF8.GetBytes(scenario == "save" ? "dog?" : original), "Original binding: " + scenario);
            if (scenario == "save-as") await BytesAsync(editor.EditingFile, "dog?"u8.ToArray(), "Rebound file");
        }
        log.AppendLine("PASS: Save All rechecks clean tabs and retains the original boundary through automatic Find.");
    }

    private static async Task SingleReplacementTabTransitionsAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(30);
        foreach (var scenario in new[] { "queued", "scanning", "selection", "scan-selection", "disabled", "undo", "unsaved", "regex" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var other = await OpenAsync(host, "other.txt", "other"u8.ToArray());
            var scanning = scenario is "scanning" or "scan-selection";
            var prefix = scanning ? new string('x', 1024 * 1024) : "";
            var editor = await OpenAsync(host, "single.txt", Encoding.UTF8.GetBytes(prefix + "cat cat"));
            var core = editor.TestNativeCore;
            var native = core.TestFeatureNative;
            native.SetSel(0, 0);
            var release = Signal();
            var held = scanning ? Task.CompletedTask : editor.TestHoldDocumentOperationAsync(() => release.Task);
            Task<bool> edit = null, save = null;
            var resumedHidden = false;
            core.SearchStageObserver = stage =>
            {
                if (stage == "resume" && !editor.CanExecuteSourceCommand) resumedHidden = true;
            };
            try
            {
                edit = editor.TestSourceFindAsync(new SearchContext("cat", matchCase: true, useRegex: scenario == "regex"),
                    mode: FindAndReplaceMode.Replace, replacement: "dog");
                if (scenario != "unsaved") save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                Check(!edit.IsCompleted && core.HasPendingReplacement && save?.IsCompleted != true,
                    "Switch before the single edit writes: " + scenario);
                host.Core.SwitchTo(other);
                await UntilAsync(() => !editor.CanExecuteSourceCommand, "The original editing surface must be hidden.");
                if (scenario is "selection" or "scan-selection") native.SetSel(4, 4);
                if (scenario == "disabled")
                {
                    editor.IsEnabled = false;
                    editor.IsEnabled = true;
                }
                if (scenario == "undo") core.Undo();
            }
            finally
            {
                release.TrySetResult();
                try { await Task.WhenAll(new Task[] { held, edit, save }.Where(task => task != null)).WaitAsync(deadline); }
                finally { core.SearchStageObserver = null; }
            }
            var commit = scenario is "queued" or "scanning";
            var expected = prefix + (commit ? "dog cat" : "cat cat");
            Check(await edit == commit && (save == null || await save == commit) && !editor.IsModified &&
                !core.HasPendingReplacement && editor.GetText() == expected && (!scanning || resumedHidden),
                "Only an unchanged, saved literal replacement can finish offscreen: " + scenario);
            Check(ReferenceEquals(host.Core.GetSelectedReadyEditor(), other) && other.GetText() == "other" &&
                (!commit || (native.CurrentPos == prefix.Length + 3 && native.Anchor == native.CurrentPos)),
                "No follow-up Find or tab activation after the save: " + scenario);
            await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(expected), "Single replacement disk content: " + scenario);
        }
        log.AppendLine("PASS: saved single replacements survive queue and scan tab switches, respecting selection, Undo and view-only commands.");
    }

    private static async Task ReplacementTabTransitionsAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(20);
        foreach (var action in new[] { "switch", "live", "closeOther", "closeFirst", "closeSelf", "cancel" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var other = await OpenAsync(host, "other.txt", "other"u8.ToArray());
            var suffix = action == "live" ? new string('x', 1024 * 1024) : "";
            var editor = await OpenAsync(host, "replace.txt", Encoding.UTF8.GetBytes("cat" + suffix));
            var core = editor.TestNativeCore;
            var file = editor.EditingFile;
            var release = Signal();
            var held = action == "live" ? Task.CompletedTask : editor.TestHoldDocumentOperationAsync(() => release.Task);
            var close = Task.CompletedTask;
            Task<bool> replacing = null, saving = null;
            Task<bool> earlierTransfer = null, laterTransfer = null;
            var move = Task.CompletedTask;
            var moved = false;
            Task<bool> CommitTransferAsync() => editor.TryCommitTransferAsync(() => true, () => Task.CompletedTask, () => moved = true);
            try
            {
                if (action == "switch") earlierTransfer = CommitTransferAsync();
                replacing = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
                if (action == "closeFirst") close = host.Page.TestCloseTabAsync(host.Core.GetTab(other));
                saving = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                Check(!saving.IsCompleted && core.HasPendingReplacement && (action != "live" || core.TestFeatureNative.ReadOnly),
                    "Save overlaps the expected replacement phase: " + action);
                if (action == "switch")
                {
                    var workspace = (NotepadsCore)host.Core;
                    var tab = workspace.GetTab(editor);
                    Check(!workspace.CanMoveTabToNewWindow(tab), "A pending replacement disables Move to new window.");
                    var operation = Guid.NewGuid();
                    var drag = workspace.TestBeginTabTransfer(operation, tab);
                    try
                    {
                        Check(!drag.Cancel && workspace.TestTabTransferOperation(tab) == null,
                            "Pending replacements permit local reorder without offering a stale cross-window transfer.");
                    }
                    finally { workspace.TestEndTabTransfer(operation, tab); }
                    move = editor.WithWindowMoveAsync((_, _) => { moved = true; return Task.CompletedTask; }, default);
                    laterTransfer = CommitTransferAsync();
                    Check(move.IsCompletedSuccessfully && laterTransfer.IsCompletedSuccessfully && !await laterTransfer &&
                        core.HasPendingReplacement, "Neither a move nor a late receiver receipt may cancel a queued edit.");
                }
                if (action == "live")
                {
                    var notice = new BusyNotice();
                    NotificationCenter.Instance.SetNotificationDelegate(notice);
                    try
                    {
                        Check(core.TestHandleCoreCommand(VirtualKey.F5, VirtualKeyModifiers.None) &&
                            notice.Message == Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("EditorTools_ReplacementBusy") &&
                            !string.IsNullOrWhiteSpace(notice.Message), "F5 explains that replacement is in progress.");
                        var busy = notice.Message;
                        notice.Message = null;
                        await editor.ToggleDiffPreviewAsync().WaitAsync(deadline);
                        Check(notice.Message == busy && core.HasPendingReplacement && !saving.IsCompleted,
                            "Alt+D leaves the active replacement and the clean file's Ctrl+S intact.");
                    }
                    finally { NotificationCenter.Instance.SetNotificationDelegate(host.Page); }
                }
                if (action == "closeOther") close = host.Page.TestCloseTabAsync(host.Core.GetTab(other));
                else if (action == "closeSelf") close = host.Page.TestCloseTabAsync(host.Core.GetTab(editor));
                else if (action == "cancel") core.Undo();
                else if (action != "closeFirst") host.Core.SwitchTo(other);
                await Task.Delay(50);
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(new Task[] { held, replacing, saving, close, earlierTransfer, laterTransfer, move }
                    .Where(task => task != null)).WaitAsync(deadline);
            }
            if (action == "switch")
                Check(!await earlierTransfer && !moved && host.Core.CanMoveTabToNewWindow(host.Core.GetTab(editor)),
                    "An earlier receipt rechecks after waiting for I/O and the tab can move again after the edit.");
            if (action == "closeSelf")
            {
                Check(await replacing && await saving && host.Core.GetTab(editor) == null, "An admitted Save precedes closing its own tab.");
                await BytesAsync(file, "dog"u8.ToArray(), "Save and close persist the edit");
                continue;
            }
            var expected = action != "cancel";
            Check(await replacing == expected && await saving == expected && !editor.IsModified &&
                editor.GetText() == (expected ? "dog" : "cat") + suffix, "Replacement and Save agree: " + action);
            await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(editor.GetText()), "Save reflects the admitted edit: " + action);
            if (action is "closeOther" or "closeFirst") Check(host.Core.GetTab(other) == null, "The unrelated close completes.");
            if (action is "switch" or "live") Check(ReferenceEquals(host.Core.GetSelectedReadyEditor(), other), "Save cannot steal tab selection.");
        }
        await using (var host = await FeatureTestHost.CreateAsync())
        {
            var left = await OpenAsync(host, "left.txt", "left"u8.ToArray());
            var right = await OpenAsync(host, "right.txt", "right"u8.ToArray());
            var editor = await OpenAsync(host, "closing.txt", "cat"u8.ToArray());
            var second = await host.Folder.CreateFileAsync("second.txt");
            await host.Page.TestQueueActivationAsync(() => Task.CompletedTask).WaitAsync(deadline);
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            var replacing = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            var closeLeft = host.Page.TestCloseTabAsync(host.Core.GetTab(left));
            var closeRight = host.Page.TestCloseTabAsync(host.Core.GetTab(right));
            var closing = host.Page.TestCloseWindowAsync();
            var entered = false;
            var marker = host.Page.TestQueueActivationAsync(() => { entered = true; return Task.CompletedTask; });
            var activation = host.Page.ActivateFilesAsync(new IStorageItem[] { second });
            try
            {
                Check(!closeLeft.IsCompleted && !closeRight.IsCompleted, "Both tab closes must wait on the pending edit.");
                Check(host.Page.TestCloseTabAsync(host.Core.GetTab(editor)).IsCompletedSuccessfully,
                    "A later tab close cannot take over a window close waiting for the same edit.");
                Check(!await host.Page.TestCloseWindowAsync().WaitAsync(deadline) && !entered && !activation.IsCompleted && !closing.IsCompleted,
                    "External activation waits while a close drains a replacement, and a second close is rejected.");
            }
            finally
            {
                release.TrySetResult();
                await held.WaitAsync(deadline);
                // A failed assertion must not leave the newly dirtied tab's
                // close prompt or queued activation alive for the next host.
                await ChooseDialogAsync(closing, "CloseButton");
                await Task.WhenAll(replacing, closeLeft, closeRight, closing, marker, activation).WaitAsync(deadline);
            }
            Check(host.Core.GetTab(left) != null && host.Core.GetTab(right) != null,
                "A vetoed window close must supersede both earlier tab requests waiting on the same edit.");
            Check(await replacing && !await closing && editor.IsModified && editor.GetText() == "dog",
                "Window close must see the admitted replacement before deciding whether to ask for Save.");
            Check(entered && host.Core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(second) == true,
                "A veto releases the queued activation.");
        }
        log.AppendLine("PASS: Replace All and Save survive tab changes and respect explicit Undo.");
    }

    private static async Task ReplacementSaveBoundaryAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(30);
        var original = "cat" + new string('x', 1024 * 1024) + "tail";
        foreach (var all in new[] { true, false })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "boundary.txt", Encoding.UTF8.GetBytes(original));
            var native = editor.TestNativeCore.TestFeatureNative;
            if (all)
            {
                native.SetSel(3, 3);
                editor.TypeText("!");
            }
            native.SetSel(0, 0);
            var edit = editor.TestSourceFindAsync(new SearchContext(all ? "cat" : "tail", matchCase: true),
                mode: all ? FindAndReplaceMode.ReplaceAll : FindAndReplaceMode.Replace, replacement: "horse");
            var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            Check(!edit.IsCompleted && !save.IsCompleted && native.ReadOnly == all, "Save must overlap the intended search phase.");
            if (all) native.SetSel(6, 5);
            else editor.TypeText("z");
            await Task.WhenAll(edit, save).WaitAsync(deadline);
            Check(await edit == all && await save == all && editor.IsModified != all, "Save and replacement must agree.");
            if (all)
                Check(native.Anchor == 8 && native.CurrentPos == 7, "Replace All projects the latest reversed selection.");
            else
                Check(editor.GetText() == "z" + original, "A later edit must stay unsaved.");
            await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(all ? "horse!" + original.Substring(3) : original),
                "Only the admitted replacement reaches disk.");
        }
        await using (var host = await FeatureTestHost.CreateAsync())
        {
            var editor = await OpenAsync(host, "missing.txt", "cat"u8.ToArray());
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            editor.TestBeforeSearchPresentation = () => { editor.TypeText("z"); return Task.CompletedTask; };
            try
            {
                var edit = editor.TestSourceFindAsync(new SearchContext("missing"), mode: FindAndReplaceMode.Replace, replacement: "dog");
                var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                release.TrySetResult();
                await Task.WhenAll(held, edit, save).WaitAsync(deadline);
                Check(!await edit && !await save && editor.IsModified, "No match must not admit a later edit for Save.");
            }
            finally
            {
                release.TrySetResult();
                editor.TestBeforeSearchPresentation = null;
            }
            await BytesAsync(editor.EditingFile, "cat"u8.ToArray(), "No match preserves the clean file.");
        }
        log.AppendLine("PASS: moving a caret during Replace All and typing during Replace respect the pending Save.");
    }

    private static async Task ReplacementSaveVersionsAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(30);
        const string original = "cat";
        foreach (var scenario in new[] { "single", "all", "regex", "staleDirty" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "version.txt", Encoding.UTF8.GetBytes(original));
            var native = editor.TestNativeCore.TestFeatureNative;
            var dirty = scenario == "staleDirty";
            if (dirty)
            {
                native.SetSel(3, 3);
                editor.TypeText("?");
            }
            native.SetSel(0, 0);
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            void TypeLater()
            {
                native.SetSel(0, 0);
                editor.TypeText("!");
            }
            if (!dirty) editor.TestBeforeSearchPresentation = () => { TypeLater(); return Task.CompletedTask; };
            var edit = editor.TestSourceFindAsync(new SearchContext(original, useRegex: scenario == "regex"),
                mode: scenario == "all" ? FindAndReplaceMode.ReplaceAll : FindAndReplaceMode.Replace, replacement: "dog");
            var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            var notice = new BusyNotice();
            NotificationCenter.Instance.SetNotificationDelegate(notice);
            try
            {
                try
                {
                    Check(!save.IsCompleted && !edit.IsCompleted, "The save overlaps the queued edit.");
                    if (dirty) TypeLater();
                }
                finally
                {
                    release.TrySetResult();
                    await Task.WhenAll(held, edit, save).WaitAsync(deadline);
                }
                Check(await edit != dirty && !await save && editor.IsModified &&
                    editor.GetText() == (dirty ? "!cat?" : "!dog") &&
                    !string.IsNullOrWhiteSpace(notice.Message) &&
                    notice.Message == Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("FileSaveErrorDialog_SnapshotFailed"),
                    "The save rejects a later revision with feedback, preserving the draft: " + scenario);
            }
            finally
            {
                editor.TestBeforeSearchPresentation = null;
                NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            }
            await BytesAsync(editor.EditingFile, "cat"u8.ToArray(), "No independent typing is written on a failed save.");
            Check(await host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true).WaitAsync(deadline) && !editor.IsModified,
                "A new explicit Save admits the current revision.");
            await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(editor.GetText()), "Retry writes the current text.");
        }
        await using (var host = await FeatureTestHost.CreateAsync())
        {
            var editor = await OpenAsync(host, "stale-before-save.txt", "cat"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(3, 3);
            editor.TypeText("?");
            native.SetSel(0, 0);
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            Task<bool> edit = null, save = null;
            try
            {
                edit = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.Replace, replacement: "dog");
                native.SetSel(4, 4);
                Check(!editor.TestNativeCore.HasPendingReplacement && !edit.IsCompleted,
                    "The selection invalidates the queued replacement before Ctrl+S.");
                save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                editor.TypeText("!");
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(new Task[] { held, edit, save }.Where(task => task != null)).WaitAsync(deadline);
            }
            Check(!await edit && await save && !editor.IsModified, "A stale replacement leaves ordinary queued saves unrestricted.");
            await BytesAsync(editor.EditingFile, "cat?!"u8.ToArray(), "The ordinary save captures the latest text at admission.");
        }
        await using (var host = await FeatureTestHost.CreateAsync())
        {
            var tail = new string('x', 1024 * 1024) + "cat";
            var editor = await OpenAsync(host, "follow-up.txt", Encoding.UTF8.GetBytes("cat" + tail));
            var core = editor.TestNativeCore;
            core.TestFeatureNative.SetSel(0, 0);
            var edit = editor.TestSourceFindAsync(new SearchContext("cat", matchCase: true),
                mode: FindAndReplaceMode.Replace, replacement: "dog");
            Check(!edit.IsCompleted && !core.HasPendingReplacement && core.HasReplacementFollowUp,
                "The single edit is published while its automatic Find is scanning.");
            var version = editor.TestCommandSearchVersion;
            var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            Check(editor.TestCommandSearchVersion != version, "Ctrl+S cancels the automatic Find immediately.");
            await Task.WhenAll(edit, save).WaitAsync(deadline);
            Check(await edit && await save && !editor.IsModified && core.TestFeatureNative.CurrentPos == 3,
                "Canceling the follow-up preserves the committed edit and caret.");
            await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes("dog" + tail), "Save preserves the published replacement.");
        }
        await using (var host = await FeatureTestHost.CreateAsync())
        {
            var editor = await OpenAsync(host, "queued-follow-up.txt", "cat cat"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(0, 0);
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            Task<bool> edit = null, save = null;
            try
            {
                edit = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.Replace, replacement: "dog");
                save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(new Task[] { held, edit, save }.Where(task => task != null)).WaitAsync(deadline);
            }
            Check(await edit && await save && !editor.IsModified && native.CurrentPos == 3 && native.Anchor == 3,
                "A save requested before publication skips the automatic search for the second cat.");
            await BytesAsync(editor.EditingFile, "dog cat"u8.ToArray(), "A waiting save writes the single replacement.");
        }
        log.AppendLine("PASS: saves distinguish stale, pending and published replacements and permit an explicit retry.");
    }

    private static async Task ReplacementNavigationAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(30);
        foreach (var findAll in new[] { false, true })
        foreach (var matched in new[] { true, false })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "navigation.txt", matched ? "cat"u8.ToArray() : "dog"u8.ToArray());
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            var replace = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            var duplicate = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            var older = editor.TestSourceFindAsync(new SearchContext("cat"));
            var navigation = editor.TestSourceFindAsync(new SearchContext("dog"),
                mode: findAll ? FindAndReplaceMode.FindAll : FindAndReplaceMode.FindOnly);
            try
            {
                Check(!navigation.IsCompleted && editor.TestNativeCore.HasPendingReplacement,
                    "Navigation waits without canceling the pending replacement.");
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(held, replace, save, duplicate, older, navigation).WaitAsync(deadline);
            }
            Check(await replace == matched && await save == matched && await duplicate == matched && !await older && await navigation &&
                !editor.IsModified && editor.GetText() == "dog" &&
                (findAll ? editor.TestFindAllVisible : editor.TestNativeCore.GetSelectedText() == "dog"),
                "Only the latest navigation runs, including when the previous query had no match.");
            await BytesAsync(editor.EditingFile, "dog"u8.ToArray(), "Navigation preserves the admitted save.");
        }
        foreach (var mode in new[] { FindAndReplaceMode.Replace, FindAndReplaceMode.ReplaceAll })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "stale-regex-save.txt", "cat"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(3, 3);
            editor.TypeText("?");
            native.SetSel(0, 0);
            var replace = editor.TestSourceFindAsync(new SearchContext("cat", useRegex: true), mode: mode, replacement: "dog");
            Check(native.ReadOnly && editor.CaptureReplacementSaveBoundary() != null, "The regex owns the save boundary.");
            native.SetSel(4, 4);
            Check(editor.CaptureReplacementSaveBoundary() == null && !editor.TestNativeCore.HasPendingReplacement,
                "The stale regex releases the ordinary save and stops blocking new commands.");
            var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            await Task.WhenAll(replace, save).WaitAsync(deadline);
            Check(!await replace && await save && !editor.IsModified, "The dirty draft remains saveable.");
            await BytesAsync(editor.EditingFile, "cat?"u8.ToArray(), "A stale regex leaves the original draft intact.");
        }
        foreach (var moveAgain in new[] { false, true })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "stale-navigation.txt", Encoding.UTF8.GetBytes("cat dog" + new string('x', 131072)));
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(0, 0);
            var replace = editor.TestSourceFindAsync(new SearchContext("cat", useRegex: true),
                mode: FindAndReplaceMode.Replace, replacement: "bird");
            Check(native.ReadOnly && !replace.IsCompleted, "The native regex has an active read lease.");
            native.SetSel(3, 3);
            var find = editor.TestSourceFindAsync(new SearchContext("dog"));
            if (moveAgain) native.SetSel(4, 4);
            await Task.WhenAll(replace, find).WaitAsync(deadline);
            Check(!await replace && await find == !moveAgain && !editor.IsModified &&
                (moveAgain ? native.CurrentPos == 4 : editor.TestNativeCore.GetSelectedText() == "dog"),
                "A selection change revokes only the requests that preceded it.");
        }
        foreach (var move in new[] { false, true })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "empty-navigation.txt", "cat\rdog"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(4, 4);
            var pattern = new SearchContext("^", useRegex: true);
            Check(await editor.TestSourceFindAsync(pattern, mode: FindAndReplaceMode.Replace, replacement: "X").WaitAsync(deadline) &&
                native.CurrentPos == 5, "The forward replacement stops at the last line.");
            var reverse = editor.TestSourceFindAsync(pattern, previous: true, mode: FindAndReplaceMode.Replace, replacement: "Y");
            if (move)
            {
                native.SetSel(8, 8);
                var stale = native.ReadOnly && editor.CaptureReplacementSaveBoundary() == null;
                Check(!await reverse.WaitAsync(deadline) && stale,
                    "An invalidated empty-match advance releases the ordinary save.");
                continue;
            }
            var find = editor.TestSourceFindAsync(new SearchContext("dog"));
            await Task.WhenAll(reverse, find).WaitAsync(deadline);
            Check(await reverse && await find && editor.TestNativeCore.GetSelectedText() == "dog",
                "Advancing past an empty match does not revoke the queued navigation.");
        }
        foreach (var before in new[] { true, false })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "move-navigation.txt", "cat dog"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(0, 0);
            if (!before) editor.TestBeforeSearchPresentation = () =>
            {
                native.SetSel(7, 7);
                return Task.CompletedTask;
            };
            try
            {
                var replace = editor.TestSourceFindAsync(new SearchContext("cat"),
                    mode: FindAndReplaceMode.ReplaceAll, replacement: "fox");
                var find = editor.TestSourceFindAsync(new SearchContext("dog"));
                Check(!find.IsCompleted && native.ReadOnly, "Navigation waits on the active literal lease.");
                if (before) native.SetSel(7, 7);
                await Task.WhenAll(replace, find).WaitAsync(deadline);
                Check(await replace && !await find && editor.GetText() == "fox dog" && native.CurrentPos == 7 &&
                    native.Anchor == 7, "A later caret move on either side of publication supersedes navigation only.");
            }
            finally { editor.TestBeforeSearchPresentation = null; }
        }
        foreach (var findAll in new[] { false, true })
        foreach (var move in new[] { false, true })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "navigation-after-save.txt", "cat dog"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(7, 7);
            editor.TypeText("!");
            native.SetSel(0, 0);
            var entered = Signal();
            var release = Signal();
            editor.TestResolvingSaveTarget = () => { entered.TrySetResult(); return release.Task; };
            // A dirty Ctrl+S joins the document queue immediately, ahead of
            // navigation that is still waiting for the replacement to publish.
            var replace = editor.TestSourceFindAsync(new SearchContext("cat"),
                mode: FindAndReplaceMode.ReplaceAll, replacement: "fox");
            var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            var version = editor.TestCommandSearchVersion;
            var find = editor.TestSourceFindAsync(new SearchContext("dog"),
                mode: findAll ? FindAndReplaceMode.FindAll : FindAndReplaceMode.FindOnly);
            try
            {
                Check(editor.TestNativeCore.HasPendingReplacement && editor.TestCommandSearchVersion == version,
                    "Navigation first waits for the pending replacement.");
                await entered.Task.WaitAsync(deadline);
                await UntilAsync(() => editor.TestCommandSearchVersion != version,
                    "Navigation passed its first selection check and is queued behind Save.");
                Check(!find.IsCompleted && !save.IsCompleted && editor.GetText() == "fox dog!",
                    "Save holds the document queue after publication.");
                if (move) native.SetSel(8, 8);
            }
            finally
            {
                release.TrySetResult();
                editor.TestResolvingSaveTarget = null;
                await Task.WhenAll(replace, save, find).WaitAsync(deadline);
            }
            Check(await replace && await save && !editor.IsModified && await find == !move &&
                (move ? native.CurrentPos == 8 && native.Anchor == 8 :
                    findAll ? editor.TestFindAllList.Items.Count == 1 : editor.TestNativeCore.GetSelectedText() == "dog"),
                "A caret move while Save holds the queue revokes only the deferred navigation.");
            await BytesAsync(editor.EditingFile, "fox dog!"u8.ToArray(), "Navigation cannot change the saved replacement.");
        }
        foreach (var move in new[] { false, true })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "find-during-save.txt", "cat dog"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(7, 7);
            editor.TypeText("!");
            native.SetSel(0, 0);
            var entered = Signal();
            var release = Signal();
            editor.TestResolvingSaveTarget = () => { entered.TrySetResult(); return release.Task; };
            var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            Task<bool> older, find;
            try
            {
                await entered.Task.WaitAsync(deadline);
                var query = new SearchContext("dog");
                older = editor.TestSourceFindAsync(query);
                find = editor.TestSourceFindAsync(query);
                Check(!find.IsCompleted && !save.IsCompleted, "Repeated Find waits behind a plain save.");
                if (move) native.SetSel(8, 8);
            }
            finally
            {
                release.TrySetResult();
                editor.TestResolvingSaveTarget = null;
                await save.WaitAsync(deadline);
            }
            await Task.WhenAll(older, find).WaitAsync(deadline);
            Check(await save && !editor.IsModified && !await older && await find == !move &&
                (move ? native.CurrentPos == 8 && native.Anchor == 8 : editor.TestNativeCore.GetSelectedText() == "dog"),
                "Only the latest queued Find can navigate, and a subsequent caret move supersedes it.");
            await BytesAsync(editor.EditingFile, "cat dog!"u8.ToArray(), "Queued Find leaves the saved text intact.");
        }
        log.AppendLine("PASS: navigation waits for Replace All, repeated saves complete, and the newest search owns results.");
    }

    private static async Task CheckQueuedPreviewBeforeReplacementAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var editor = await OpenAsync(host, "queued-diff.txt", "cat"u8.ToArray());
        editor.TestNativeCore.TestFeatureNative.SetSel(3, 3);
        editor.TypeText("!");
        Check(editor.IsModified && editor.GetText() == "cat!", "The preview starts with a dirty draft.");
        var entered = Signal();
        var release = Signal();
        var held = editor.TestHoldDocumentOperationAsync(() => { entered.SetResult(); return release.Task; });
        var deadline = TimeSpan.FromSeconds(30);
        Task preview = null;
        Task<bool> edit = null, save = null;
        try
        {
            await entered.Task.WaitAsync(deadline);
            preview = editor.OpenSideBySideDiffViewerAsync();
            edit = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            Check(!preview.IsCompleted && editor.TestNativeCore.HasPendingReplacement && !save.IsCompleted,
                "Queue a replacement and a dirty save after an earlier preview.");
            var wait = host.Page.TestPendingWriteBeforeClose();
            Check(wait is { IsCompleted: false } &&
                Enumerable.Range(0, 128).All(_ => ReferenceEquals(wait, host.Page.TestPendingWriteBeforeClose())),
                "Bulk close shares one pending write wait across tab requests.");
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(new Task[] { held, preview, edit, save }.Where(task => task != null)).WaitAsync(deadline);
        }
        Check(await edit && await save && !editor.IsModified && editor.GetText() == "dog!" &&
            host.Page.TestPendingWriteBeforeClose() == null, "The pending write drains and the committed text becomes clean.");
        await BytesAsync(editor.EditingFile, "dog!"u8.ToArray(), "An older preview cannot discard the edit before saving");
        log.AppendLine("PASS: queued Diff, Replace All and Save retain the replacement and share the pending close wait.");
    }

    private static async Task CheckReplacementToolsAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(20);
        foreach (var toolsFirst in new[] { false, true })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "tools.txt", "z cat\r\n\tb cat"u8.ToArray());
            var core = editor.TestNativeCore;
            core.SelectAll();
            Check(editor.CanConvertIndentation && core.CanTransformSelectedLines, "Both editing tools start available.");
            var release = Signal();
            var entered = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => { entered.SetResult(); return release.Task; });
            Task<bool> edit = null, save = null;
            Task sort = null, convert = null;
            var notice = new BusyNotice();
            NotificationCenter.Instance.SetNotificationDelegate(notice);
            try
            {
                await entered.Task.WaitAsync(deadline);
                if (toolsFirst)
                {
                    sort = editor.TransformSelectedLinesAsync(SelectedLineOperation.SortAscending);
                    convert = editor.ConvertIndentationAsync(false);
                    Check(!sort.IsCompleted && !convert.IsCompleted, "Both tools are waiting for the document queue.");
                }
                edit = editor.TestSourceFindAsync(new SearchContext("cat"), mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
                save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                Check(!editor.CanConvertIndentation && !core.CanTransformSelectedLines &&
                    core.HasPendingReplacement && !core.TestFeatureNative.ReadOnly && !save.IsCompleted,
                    "A queued replacement fences tools even before its native lease.");
                if (!toolsFirst)
                {
                    var busy = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("EditorTools_ReplacementBusy");
                    sort = editor.TransformSelectedLinesAsync(SelectedLineOperation.SortAscending);
                    Check(sort.IsCompletedSuccessfully && notice.Message == busy, "Sort explains the pending edit.");
                    notice.Message = null;
                    convert = editor.ConvertIndentationAsync(false);
                    Check(convert.IsCompletedSuccessfully && notice.Message == busy && core.HasPendingReplacement &&
                        !save.IsCompleted, "Indentation leaves the queued edit and save intact.");
                }
            }
            finally
            {
                release.TrySetResult();
                try { await Task.WhenAll(new Task[] { held, sort, convert, edit, save }.Where(t => t != null)).WaitAsync(deadline); }
                finally { NotificationCenter.Instance.SetNotificationDelegate(host.Page); }
            }
            // A later save notification may replace the last message.
            Check(notice.BusyCount == 2,
                $"Both tools must report the pending edit (toolsFirst={toolsFirst}, notices={notice.BusyCount}).");
            Check(await edit && await save && !editor.IsModified && !core.HasPendingReplacement,
                "The queued replacement and clean Ctrl+S both complete.");
            await BytesAsync(editor.EditingFile, "z dog\r\n\tb dog"u8.ToArray(), "Only the replacement reaches disk");
            core.SelectAll();
            Check(editor.CanConvertIndentation && core.CanTransformSelectedLines, "Both editing tools are released.");
        }
        log.AppendLine("PASS: indentation and selected-line commands preserve queued replacement and Save in both orders.");
    }

    private static async Task ReplacementPublicationAsync(StringBuilder log)
    {
        foreach (var scenario in new[] { "queued rename", "active rename", "syntax failure" })
        {
            await using var fixture = await FeatureTestHost.CreateAsync();
            var source = await OpenAsync(fixture, "before.txt", Encoding.UTF8.GetBytes("cat" + new string('x', 1024 * 1024)));
            var surface = source.TestNativeCore;
            var original = source.EditingFile;
            var gate = Signal();
            var hold = scenario == "queued rename" ? source.TestHoldDocumentOperationAsync(() => gate.Task) : Task.CompletedTask;
            var attempts = 0;
            try
            {
                var edit = source.TestSourceFindAsync(new SearchContext("cat", matchCase: true),
                    mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
                var save = fixture.Page.TestSaveDocumentAsync(source, ignoreUnmodified: true);
                Check(surface.HasPendingReplacement && !save.IsCompleted &&
                    surface.TestFeatureNative.ReadOnly == (scenario != "queued rename"), "Expected replacement phase for " + scenario);
                if (scenario == "syntax failure")
                {
                    surface.TestBeforeSyntaxInstall = () => { if (++attempts == 1) throw new IOException("Injected syntax failure"); };
                    source.SetLanguageOverride("python");
                }
                else
                {
                    Check(source.RenameAsync("after.txt", original).IsCanceled && surface.HasPendingReplacement,
                        "Rename must reject the request before it can cancel a replacement.");
                }
                gate.TrySetResult();
                await Task.WhenAll(hold, edit, save).WaitAsync(TimeSpan.FromSeconds(30));
                var expected = "dog" + new string('x', 1024 * 1024);
                Check(await edit && await save && !source.IsModified && surface.GetText() == expected &&
                    source.EditingFile.Name == "before.txt" && await FileIO.ReadTextAsync(original) == expected &&
                    (scenario != "syntax failure" || attempts > 0), "Preserve the replacement, binding and clean Save through " + scenario);
            }
            finally
            {
                gate.TrySetResult();
                surface.TestBeforeSyntaxInstall = null;
            }
        }
        log.AppendLine("PASS: queued and active rename attempts and deferred lexer errors preserve Replace All and Save.");
    }

    private static async Task PendingReplacementAsync(StringBuilder log)
    {
        await ReplacementPublicationAsync(log);

        await CheckReplacementToolsAsync(log);
        await CheckQueuedPreviewBeforeReplacementAsync(log);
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
            Task preview = Task.CompletedTask;
            async Task<bool> SaveDirtyAsync() =>
                await editor.SaveContentToFileAndUpdateEditorStateAsync(editor.EditingFile) != null;
            try
            {
                await entered.Task.WaitAsync(deadline);
                replacing = editor.TestSourceFindAsync(new SearchContext(dirty ? "dog" : "cat"),
                    mode: FindAndReplaceMode.ReplaceAll, replacement: dirty ? "fox" : "dog");
                if (!dirty)
                {
                    host.Page.TestRefreshMenu();
                    Check(((MenuFlyoutItem)host.Page.TestFeatureControl("MenuSaveButton")).IsEnabled &&
                        ((MenuFlyoutItem)host.Page.TestFeatureControl("MenuSaveAllButton")).IsEnabled,
                        "Save and Save All accept a pending replacement even before the clean file becomes modified.");
                }
                saving = dirty ? SaveDirtyAsync() : host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                Check(!saving.IsCompleted && !replacing.IsCompleted && core.HasPendingReplacement,
                    "A clean Ctrl+S and a dirty save both wait for the queued edit.");
                if (dirty)
                {
                    preview = editor.OpenSideBySideDiffViewerAsync();
                    Check(preview.IsCompletedSuccessfully && core.HasPendingReplacement,
                        "The status bar preview must decline before canceling the queued replacement.");
                }
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(new Task[] { held, replacing, saving, preview }.Where(task => task != null)).WaitAsync(deadline);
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
            Check(!core.HasPendingReplacement && !core.TryHandlePendingHistoryAlias(VirtualKey.Y, VirtualKeyModifiers.Control) &&
                !core.TryHandlePendingHistoryAlias(VirtualKey.Back, VirtualKeyModifiers.Menu), "Stale edits release history aliases.");
            Check(core.TestHandleCoreCommand(VirtualKey.Z, VirtualKeyModifiers.Control) && native.UndoCurrent < history,
                "Undo acts on the last real edit while the stale command is still queued.");
            core.Redo();
            native.SetSel(5, 5);
        }
        finally
        {
            unblock.TrySetResult();
            await gate.WaitAsync(deadline);
        }
        Check(!await queued.WaitAsync(deadline) && native.UndoCurrent == history && native.CurrentPos == 5,
            "A queued single replacement cannot retarget a later selection.");
        native.SetSel(0, 0);
        var scanning = editor.TestSourceFindAsync(new SearchContext("tail", matchCase: true),
            mode: FindAndReplaceMode.Replace, replacement: "end");
        Check(!scanning.IsCompleted && !native.ReadOnly, "Literal search yields without a native lease.");
        native.SetSel(5, 5);
        Check(!core.HasPendingReplacement && core.TestHandleCoreCommand(VirtualKey.Z, VirtualKeyModifiers.Control) &&
            native.UndoCurrent < history, "An invalidated active literal search also releases Undo.");
        core.Redo();
        Check(!await scanning.WaitAsync(deadline) && native.UndoCurrent == history, "A stale scan cannot write after Undo and Redo.");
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
