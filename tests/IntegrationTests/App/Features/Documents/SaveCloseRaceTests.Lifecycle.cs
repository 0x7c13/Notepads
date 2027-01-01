// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.IO;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions.Contracts.Legacy;
using Notepads.Features.Sessions.Recovery;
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
        internal int InvalidRegexCount;
        internal int NotFoundCount;
        public void PostNotification(string notification, int duration)
        {
            Message = notification;
            if (notification.Contains(Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView()
                    .GetString("FindAndReplace_NotificationMsg_NotFound"), StringComparison.Ordinal))
                NotFoundCount++;
            if (notification.Contains(Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView()
                    .GetString("FindAndReplace_NotificationMsg_InvalidRegex"), StringComparison.Ordinal))
                InvalidRegexCount++;
            if (notification == Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("EditorTools_ReplacementBusy"))
                BusyCount++;
        }
    }

    private static async Task BackgroundReplacementFailureAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var other = await OpenAsync(host, "other.txt", "other"u8.ToArray());
        var editor = await OpenAsync(host, "background.md", "cat"u8.ToArray());
        if (!editor.TestMarkdownPanelOpen) editor.ShowHideContentPreview();
        await UntilAsync(() => editor.CanCacheMarkdownPresentation && editor.CanExecuteSourceCommand,
            "The source must support a synchronous tab switch.");
        var release = Signal();
        var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
        var deadline = TimeSpan.FromSeconds(30);
        var notice = new BusyNotice();
        NotificationCenter.Instance.SetNotificationDelegate(notice);
        try
        {
            var edit = editor.TestSourceFindAsync(new SearchContext("(", useRegex: true),
                mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            host.Core.SwitchTo(other);
            Check(!edit.IsCompleted && !editor.CanExecuteSourceCommand, "Replace All will finish on the hidden tab.");
            release.TrySetResult();
            Check(!await edit.WaitAsync(deadline) && !editor.IsModified && editor.GetText() == "cat" &&
                ReferenceEquals(host.Core.GetSelectedReadyEditor(), other) && notice.InvalidRegexCount == 1 &&
                notice.Message.Contains("background.md", StringComparison.Ordinal),
                $"Report a hidden failure once without saving or switching tabs, count={notice.InvalidRegexCount}.");
        }
        finally
        {
            release.TrySetResult();
            NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            await held.WaitAsync(deadline);
        }
        log.AppendLine("PASS: failed background Replace All reports its file without a save.");
    }

    private static async Task RetryReplacementSaveAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(30);
        foreach (var batch in new[] { false, true })
        foreach (var action in new[] { "retry", "save-as", "edit-during-picker" })
        {
            var saveAs = action != "retry";
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "original.txt", "cat"u8.ToArray());
            var original = editor.EditingFile;
            var target = saveAs ? await host.Folder.CreateFileAsync("copy.txt") : original;
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            var entered = Signal();
            var fail = Signal();
            var attempts = 0;
            editor.TestResolvingSaveTarget = () =>
            {
                if (++attempts != 1) return Task.CompletedTask;
                entered.TrySetResult();
                return fail.Task;
            };
            TestFileSavePicker.Reset();
            try
            {
                var edit = editor.TestSourceFindAsync(new SearchContext("cat"),
                    mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
                var save = batch ? host.Page.TestSaveAllDocumentsAsync() :
                    host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                release.TrySetResult();
                await entered.Task.WaitAsync(deadline);
                Check(await edit.WaitAsync(deadline), "The original save owns the published replacement.");
                void EditAgain()
                {
                    editor.TestNativeCore.TestFeatureNative.SetSel(3, 3);
                    editor.TypeText("!");
                    Check(editor.GetText() == "dog!", $"A later edit is accepted before retry admission: {action}.");
                }
                if (action == "edit-during-picker") host.Page.TestPickedVersionCaptured = _ => EditAgain();
                else EditAgain();
                if (saveAs) TestFileSavePicker.Results.Enqueue(target);
                fail.TrySetException(new DocumentSaveException(DocumentSaveStage.OpenTarget, new IOException("Target busy")));
                await ChooseDialogAsync(save, saveAs ? "SecondaryButton" : "PrimaryButton");
                Check(await save.WaitAsync(deadline) && attempts == 2 && !editor.IsModified && editor.EditingFile.IsEqual(target),
                    $"A user-initiated retry saves the current revision, batch={batch}, action={action}.");
                await BytesAsync(target, "dog!"u8.ToArray(), "Retry includes the text entered during the failed save.");
                if (saveAs) await BytesAsync(original, "cat"u8.ToArray(), "Save As leaves the original untouched.");
            }
            finally
            {
                release.TrySetResult();
                fail.TrySetCanceled();
                editor.TestResolvingSaveTarget = null;
                host.Page.TestPickedVersionCaptured = null;
                TestFileSavePicker.Reset();
                await held.WaitAsync(deadline);
            }
        }
        log.AppendLine("PASS: explicit Retry and Save As after a failed save include subsequent edits.");
    }

    private static async Task DraftReplacementPickerAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        await OpenAsync(host, "neighbor.txt", "other"u8.ToArray());
        var draft = (TextEditor)await host.Core.CreateNewTextEditorAsync("draft.txt");
        host.Core.OpenTextEditor(draft);
        await UntilAsync(() => draft.IsLoaded && draft.TestNativeCore.IsLoaded && draft.CanExecuteSourceCommand,
            "The clean draft is ready for replacement.");
        var target = await host.Folder.CreateFileAsync("picked-draft.txt");
        var picker = new TaskCompletionSource<StorageFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = TimeSpan.FromSeconds(30);
        var release = Signal();
        var held = draft.TestHoldDocumentOperationAsync(() => release.Task);
        TestFileSavePicker.Reset();
        TestFileSavePicker.PendingResult = picker.Task;
        try
        {
            var edit = draft.TestSourceFindAsync(new SearchContext("^", useRegex: true),
                mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            var save = host.Page.TestSaveDocumentAsync(draft, ignoreUnmodified: true);
            var close = host.Page.TestCloseTabAsync(host.Core.GetTab(draft));
            Check(host.Page.TestWaitingForReplacementSave && !close.IsCompleted, "Save and close both wait for the draft edit.");
            release.TrySetResult();
            Check(await edit.WaitAsync(deadline), "The replacement makes the draft dirty.");
            await UntilAsync(() => TestFileSavePicker.LastCreated != null || save.IsCompleted, "The draft needs a destination.");
            await Task.Yield();
            var waiting = host.Page.TestWaitingForReplacementSave;
            picker.TrySetResult(target);
            var saved = await save.WaitAsync(deadline);
            if (!saved) VisibleDialog()?.Hide();
            Check(saved && waiting, $"The picker remains part of the admitted save, waiting={waiting}, saved={saved}.");
            await close.WaitAsync(deadline);
            Check(host.Core.GetTab(draft) == null, "The draft closes after its save.");
            await BytesAsync(target, "dog"u8.ToArray(), "The chosen file receives the replacement before close.");
        }
        finally
        {
            release.TrySetResult();
            picker.TrySetResult(null);
            TestFileSavePicker.Reset();
            await held.WaitAsync(deadline);
        }
        log.AppendLine("PASS: draft replacement and Ctrl+S complete through the picker before Ctrl+W.");
    }

    private static async Task DraftSaveTransitionAsync(StringBuilder log, string action)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var draft = (TextEditor)host.Core.GetSelectedReadyEditor();
        var tab = host.Core.GetTab(draft);
        Check(draft.IsDocumentEmpty && !draft.IsModified && draft.EditingFile == null, "Start with a clean draft.");
        WorkspaceTab neighbor = null;
        if (action is "close-other" or "read-failed" or "write-failed" or "provider-cancel")
        {
            var second = (TextEditor)await host.Core.CreateNewTextEditorAsync("neighbor.txt");
            host.Core.OpenTextEditor(second);
            await UntilAsync(() => second.CanExecuteSourceCommand && second.TestNativeCore.IsLoaded, "Load the neighboring draft.");
            second.TypeText("unsaved");
            neighbor = host.Core.GetTab(second);
            host.Core.SwitchTo(draft);
            await UntilAsync(() => draft.CanExecuteSourceCommand, "Return to the original draft.");
        }
        var first = await host.Folder.CreateFileAsync("first.txt");
        var other = await host.Folder.CreateFileAsync("other.txt");
        await FileIO.WriteBytesAsync(first, "untouched"u8.ToArray());
        var deadline = TimeSpan.FromSeconds(30);
        var release = Signal();
        var reading = Signal();
        var finishRead = Signal();
        var canceled = Signal();
        var held = draft.TestHoldDocumentOperationAsync(() => release.Task);
        var placeholderClose = false;
        void OnClosing(object sender, WorkspaceTab closing) => placeholderClose |= closing == tab;
        if (action == "open") host.Core.TabClosing += OnClosing;
        TestFileSavePicker.Reset();
        TestFileSavePicker.Results.Enqueue(first);
        DocumentSaveTarget.TestVersionRead = async (file, token) =>
        {
            if (action is "open" or "write-failed" || !file.IsEqual(first)) return;
            using var registration = token.Register(() => canceled.TrySetResult());
            reading.TrySetResult();
            await finishRead.Task;
            token.ThrowIfCancellationRequested();
            if (action == "provider-cancel") throw new OperationCanceledException("Provider canceled the target read.");
            if (action is "retry" or "retry-all" or "read-failed") throw new IOException("Cannot read the first destination.");
        };
        if (action == "write-failed")
        {
            draft.TestResolvingSaveTarget = async () =>
            {
                draft.TestResolvingSaveTarget = null;
                reading.TrySetResult();
                await finishRead.Task;
                throw new DocumentSaveException(DocumentSaveStage.OpenTarget, new IOException("Target busy"));
            };
        }
        try
        {
            var edit = draft.TestSourceFindAsync(new SearchContext("^", useRegex: true),
                mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            var save = action == "retry-all" ? host.Page.TestSaveAllDocumentsAsync() :
                host.Page.TestSaveDocumentAsync(draft, ignoreUnmodified: true);
            Check(host.Page.TestWaitingForReplacementSave && !save.IsCompleted, "The draft save waits for the replacement.");
            var close = action == "close-first" ? host.Page.TestCloseTabAsync(tab) : null;
            if (action == "open")
                Check(await host.Page.OpenFileAsync(other).WaitAsync(deadline), "Open another document while the edit is queued.");
            release.TrySetResult();
            Check(await edit.WaitAsync(deadline), "The replacement produces a dirty draft.");
            if (action == "open")
            {
                Check(await save.WaitAsync(deadline) && !placeholderClose && host.Core.ContainsTab(tab),
                    $"An admitted edit protects the draft from placeholder cleanup, close={placeholderClose}.");
                await BytesAsync(first, "dog"u8.ToArray(), "The new binding contains the draft.");
            }
            else
            {
                await reading.Task.WaitAsync(deadline);
                if (neighbor != null)
                {
                    var deferred = Signal();
                    host.Page.TestSaveDeferredByClose = () => deferred.TrySetResult();
                    close = host.Page.TestCloseTabAsync(neighbor);
                    await UntilAsync(() => ActiveVisibleDialog() is SetCloseSaveReminderDialog, "The other draft asks before closing.");
                    finishRead.TrySetResult();
                    await Task.WhenAny(deferred.Task, save).WaitAsync(deadline);
                    var waiting = deferred.Task.IsCompleted && !save.IsCompleted;
                    await ChooseDialogAsync(close, "CloseButton");
                    await close.WaitAsync(deadline);
                    if (action == "provider-cancel")
                    {
                        await ChooseDialogAsync(save, "PrimaryButton", first.Name);
                        Check(!await save.WaitAsync(deadline) && waiting && draft.IsModified && draft.EditingFile == null,
                            "A provider cancellation is reported and keeps the draft open.");
                    }
                    else
                    {
                        if (action != "close-other")
                        {
                            Check(waiting, $"An unrelated close must not silently drop a save error: {action}.");
                            TestFileSavePicker.Results.Enqueue(other);
                            await ChooseDialogAsync(save, "SecondaryButton", first.Name);
                        }
                        Check(await save.WaitAsync(deadline) && waiting && !draft.IsModified && host.Core.ContainsTab(neighbor),
                            "Dismiss the unrelated close dialog and finish saving the original draft.");
                        await BytesAsync(action == "close-other" ? first : other, "dog"u8.ToArray(),
                            $"An unrelated close preserves the chosen save or explicit retry: {action}.");
                    }
                }
                else if (action is "close" or "close-first")
                {
                    close ??= host.Page.TestCloseTabAsync(tab);
                    await Task.WhenAny(canceled.Task, Task.Delay(TimeSpan.FromSeconds(8)));
                    var interrupted = canceled.Task.IsCompleted && !close.IsCompleted;
                    finishRead.TrySetResult();
                    if (interrupted) await ChooseDialogAsync(close, "SecondaryButton");
                    await close.WaitAsync(deadline);
                    Check(!await save.WaitAsync(deadline) && interrupted && !host.Core.ContainsTab(tab),
                        $"Closing cancels an outstanding draft target read, interrupted={interrupted}.");
                }
                else
                {
                    draft.TestNativeCore.TestFeatureNative.SetSel(3, 3);
                    draft.TypeText("!");
                    Check(draft.GetText() == "dog!", "Continue editing while the first destination is being read.");
                    TestFileSavePicker.Results.Enqueue(other);
                    finishRead.TrySetResult();
                    await ChooseDialogAsync(save, "SecondaryButton");
                    Check(await save.WaitAsync(deadline) && !draft.IsModified && draft.EditingFile.IsEqual(other),
                        "Explicit Save As after a failed picker read uses the new request: " + action);
                    await BytesAsync(other, "dog!"u8.ToArray(), "The new target contains the latest draft.");
                }
                if (action != "close-other")
                    await BytesAsync(first, "untouched"u8.ToArray(), "No write to the first target.");
            }
        }
        finally
        {
            host.Core.TabClosing -= OnClosing;
            draft.TestResolvingSaveTarget = null;
            host.Page.TestSaveDeferredByClose = null;
            DocumentSaveTarget.TestVersionRead = null;
            TestFileSavePicker.Reset();
            release.TrySetResult();
            finishRead.TrySetResult();
            await held.WaitAsync(deadline);
        }
        log.AppendLine("PASS: draft replacement and save transition " + action);
    }

    private static async Task SingleSaveWarningsAsync(StringBuilder log)
    {
        var strings = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView();
        var regex = strings.GetString("FindAndReplace_NotificationMsg_InvalidRegex");
        var cloud = strings.GetString("TextEditor_NotificationMsg_CloudSyncPending");
        var saved = strings.GetString("TextEditor_NotificationMsg_FileSaved");
        var deadline = TimeSpan.FromSeconds(30);
        foreach (var dirty in new[] { false, true })
        foreach (var hidden in new[] { false, true })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var other = await OpenAsync(host, "other.txt", "other"u8.ToArray());
            var editor = await OpenAsync(host, "failed-edit.md", "cat"u8.ToArray());
            if (hidden)
            {
                if (!editor.TestMarkdownPanelOpen) editor.ShowHideContentPreview();
                await UntilAsync(() => editor.CanCacheMarkdownPresentation && editor.CanExecuteSourceCommand,
                    "The tab must support synchronous hiding.");
            }
            if (dirty)
            {
                editor.TestNativeCore.TestFeatureNative.SetSel(3, 3);
                editor.TypeText("!");
            }
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            var provider = new NotepadsEditorTests.DocumentFileWriterTests.TestFileUpdates { FailCompletion = hidden };
            DocumentFileWriter.TestUpdates = provider;
            try
            {
                var edit = editor.TestSourceFindAsync(new SearchContext("(", useRegex: true),
                    mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
                var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                Check(!edit.IsCompleted && !save.IsCompleted, "Ctrl+S overlaps an admitted replacement.");
                if (hidden) host.Core.SwitchTo(other);
                Check(!hidden || !editor.CanExecuteSourceCommand, "The failed edit will finish offscreen.");
                release.TrySetResult();
                Check(!await edit.WaitAsync(deadline) && await save.WaitAsync(deadline) == dirty && !editor.IsModified,
                    $"A failed replacement allows only pre-existing dirty changes to save: dirty={dirty}, hidden={hidden}");
                Check(host.Page.TestStatusToast is { IsOpen: true, Content: string message } &&
                    message.Contains("failed-edit.md", StringComparison.Ordinal) &&
                    message.Contains(regex, StringComparison.Ordinal) &&
                    message.IndexOf(regex, StringComparison.Ordinal) == message.LastIndexOf(regex, StringComparison.Ordinal) &&
                    message.Contains(cloud, StringComparison.Ordinal) == (dirty && hidden) &&
                    provider.Completed == (dirty ? 1 : 0),
                    $"Single save preserves each warning: dirty={dirty}, hidden={hidden}, actual={host.Page.TestStatusToast?.Content}");
                await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(dirty ? "cat!" : "cat"),
                    "A failed replacement never reaches disk.");
                Check(ReferenceEquals(host.Core.GetSelectedReadyEditor(), hidden ? other : editor),
                    "Reporting a hidden failure never activates its tab.");
            }
            finally
            {
                release.TrySetResult();
                DocumentFileWriter.TestUpdates = null;
                await held.WaitAsync(deadline);
            }
        }

        await LateReplacementWarningAsync(regex, deadline);
        await using var fixture = await FeatureTestHost.CreateAsync();
        var source = await OpenAsync(fixture, "sync.txt", "ok"u8.ToArray());
        source.TestNativeCore.TestFeatureNative.SetSel(2, 2);
        source.TypeText("!");
        DocumentFileWriter.TestUpdates = new NotepadsEditorTests.DocumentFileWriterTests.TestFileUpdates
            { CompletionStatus = Windows.Storage.Provider.FileUpdateStatus.Incomplete };
        try
        {
            Check(await fixture.Page.TestSaveDocumentAsync(source, ignoreUnmodified: true) &&
                fixture.Page.TestStatusToast is { IsOpen: true, Content: string warning } && warning == cloud,
                "Provider warning survives the single-file success event.");
            await BytesAsync(source.EditingFile, "ok!"u8.ToArray(), "Pending cloud sync preserves the local commit.");
        }
        finally { DocumentFileWriter.TestUpdates = null; }
        source.TypeText("?");
        Check(await fixture.Page.TestSaveDocumentAsync(source, ignoreUnmodified: true) &&
            fixture.Page.TestStatusToast.Content as string == saved, "A later independent success clears the previous warning.");
        log.AppendLine("PASS: Ctrl+S preserves replacement and provider warnings for visible and hidden documents.");
    }

    private static async Task LateReplacementWarningAsync(string regex, TimeSpan deadline)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var other = await OpenAsync(host, "other.txt", "b"u8.ToArray());
        var draft = (TextEditor)await host.Core.CreateNewTextEditorAsync("draft.txt");
        host.Core.OpenTextEditor(draft);
        await UntilAsync(() => draft.IsLoaded && draft.TestNativeCore.IsLoaded && draft.CanExecuteSourceCommand,
            "The draft must be ready for the overlapping edit.");
        draft.TypeText("cat");
        var release = Signal();
        var writing = Signal();
        var finish = Signal();
        var held = draft.TestHoldDocumentOperationAsync(() => release.Task);
        TestFileSavePicker.Reset();
        try
        {
            var edit = draft.TestSourceFindAsync(new SearchContext("(", useRegex: true),
                mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            TestFileSavePicker.Results.Enqueue(null);
            Check(!await host.Page.TestSaveDocumentAsync(draft, ignoreUnmodified: true).WaitAsync(deadline) &&
                TestFileSavePicker.Results.Count == 0 && !edit.IsCompleted, "The draft picker closes before the failure.");
            host.Core.SwitchTo(other);
            await UntilAsync(() => other.CanExecuteSourceCommand && !draft.CanExecuteSourceCommand,
                "The other document owns the next save.");
            other.TestNativeCore.TestFeatureNative.SetSel(1, 1);
            other.TypeText("!");
            other.TestResolvingSaveTarget = () => { writing.TrySetResult(); return finish.Task; };
            var save = host.Page.TestSaveDocumentAsync(other, ignoreUnmodified: true);
            await writing.Task.WaitAsync(deadline);
            release.TrySetResult();
            Check(!await edit.WaitAsync(deadline) && !save.IsCompleted, "Failure arrives during a different save.");
            finish.TrySetResult();
            Check(await save.WaitAsync(deadline) && draft.IsModified && host.Page.TestStatusToast?.Content is string warning &&
                warning.Contains("draft.txt", StringComparison.Ordinal) && warning.Contains(regex, StringComparison.Ordinal),
                "A late failure survives the other document's success.");
            await BytesAsync(other.EditingFile, "b!"u8.ToArray(), "The other save commits independently.");
        }
        finally
        {
            release.TrySetResult();
            finish.TrySetResult();
            other.TestResolvingSaveTarget = null;
            TestFileSavePicker.Reset();
            await held.WaitAsync(deadline);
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
        foreach (var scenario in new[] { "clean", "dirty", "missing", "missing-single", "veto", "tab-veto", "tab-failure", "visible" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var visible = scenario == "visible";
            var first = visible ? await OpenAsync(host, "first.txt", "first"u8.ToArray()) :
                (TextEditor)host.Core.GetTabs().Single().ReadyEditor;
            first.TypeText("draft");
            var destination = await host.Folder.CreateFileAsync("draft.txt");
            var closingTab = scenario is "tab-veto" or "tab-failure" ? await OpenAsync(host, "third.txt", "other"u8.ToArray()) : null;
            closingTab?.TypeText("!");
            var editor = await OpenAsync(host, "second.txt", "cat"u8.ToArray());
            var dirty = scenario != "clean" && !visible;
            var writing = Signal();
            var finish = Signal();
            if (scenario == "veto" || closingTab != null || visible)
                first.TestResolvingSaveTarget = () => { writing.TrySetResult(); return finish.Task; };
            if (dirty)
            {
                editor.TestNativeCore.TestFeatureNative.SetSel(3, 3);
                editor.TypeText("!");
            }
            var notice = new BusyNotice();
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            TestFileSavePicker.Reset();
            TestFileSavePicker.Results.Enqueue(destination);
            NotificationCenter.Instance.SetNotificationDelegate(notice);
            try
            {
                var single = scenario == "missing-single";
                var missing = scenario is "missing" or "missing-single";
                var edit = editor.TestSourceFindAsync(new SearchContext(missing ? "absent" : "(", useRegex: !single),
                    mode: single ? FindAndReplaceMode.Replace : FindAndReplaceMode.ReplaceAll, replacement: "dog");
                var saving = host.Page.TestSaveAllDocumentsAsync();
                if (visible)
                {
                    await writing.Task.WaitAsync(deadline);
                    release.TrySetResult();
                    Check(!await edit.WaitAsync(deadline) && !saving.IsCompleted && editor.CanExecuteSourceCommand &&
                        notice.InvalidRegexCount == 1, "A visible failure is reported before the first file finishes saving.");
                    finish.TrySetResult();
                    Check(!await saving.WaitAsync(deadline) && notice.InvalidRegexCount == 1 && !first.IsModified,
                        "The batch still fails without repeating the visible failure.");
                    continue;
                }
                await UntilAsync(() => !editor.CanExecuteSourceCommand && ReferenceEquals(host.Core.GetSelectedReadyEditor(), first),
                    "The picker must hide the editor before the replacement finishes.");
                Check(!edit.IsCompleted && !saving.IsCompleted, "Save All must overlap the replacement.");
                release.TrySetResult();
                if (closingTab != null)
                {
                    await Task.WhenAll(writing.Task, edit).WaitAsync(deadline);
                    var close = host.Page.TestCloseTabAsync(host.Core.GetTab(closingTab));
                    var deferred = false;
                    var strings = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView();
                    var backup = strings.GetString("SessionBackup_NotificationMsg_SaveFailed");
                    await ChooseDialogAsync(close, "CloseButton", whileDialogOpen: async () =>
                    {
                        finish.TrySetResult();
                        deferred = !await saving.WaitAsync(deadline) && notice.InvalidRegexCount == 0;
                        if (scenario == "tab-failure")
                        {
                            // Inject the other failure at the notification boundary, before
                            // the real close operation releases its deferred notifications.
                            NotificationCenter.Instance.SetNotificationDelegate(host.Page);
                            host.Page.PostNotification(backup, 3500);
                        }
                    });
                    if (scenario == "tab-failure")
                    {
                        Check(deferred && host.Page.TestStatusToast is { IsOpen: true, Content: string text } &&
                            text.Contains(backup, StringComparison.Ordinal) && text.Contains("second.txt", StringComparison.Ordinal) &&
                            text.Contains(strings.GetString("FindAndReplace_NotificationMsg_InvalidRegex"), StringComparison.Ordinal),
                            "The status control keeps the backup failure alongside the deferred regex failure.");
                        continue;
                    }
                    Check(deferred && notice.InvalidRegexCount == 1 && host.Core.GetTab(closingTab) != null &&
                        editor.IsModified, "A tab close dialog defers the batch failure until the user cancels closing.");
                    continue;
                }
                if (scenario == "veto")
                {
                    await Task.WhenAll(writing.Task, edit).WaitAsync(deadline);
                    var close = host.Page.TestCloseWindowAsync();
                    finish.TrySetResult();
                    await ChooseDialogAsync(close, "CloseButton");
                    Check(!await close.WaitAsync(deadline) && !await saving.WaitAsync(deadline) &&
                        notice.InvalidRegexCount == 1 && editor.IsModified,
                        "Canceling a close restores the failed replacement notice and leaves the interrupted tab dirty.");
                    continue;
                }
                await Task.WhenAll(edit, saving).WaitAsync(deadline);
                Check(!await edit && (await saving) == missing && notice.InvalidRegexCount == (missing ? 0 : 1) &&
                    notice.NotFoundCount == (missing ? 1 : 0) &&
                    notice.Message.Contains("second.txt", StringComparison.Ordinal) &&
                    ReferenceEquals(host.Core.GetSelectedReadyEditor(), first) && !editor.IsModified,
                    "Save All reports the hidden result once and distinguishes errors from zero matches: " + scenario);
                await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(dirty ? "cat!" : "cat"),
                    "A failed replacement must not lose existing edits.");
            }
            finally
            {
                release.TrySetResult();
                finish.TrySetResult();
                first.TestResolvingSaveTarget = null;
                NotificationCenter.Instance.SetNotificationDelegate(host.Page);
                TestFileSavePicker.Reset();
                await held.WaitAsync(deadline);
            }
        }
        foreach (var cancelPickers in new[] { true, false })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = (TextEditor)host.Core.GetTabs().Single().ReadyEditor;
            if (cancelPickers)
            {
                editor.TypeText("first");
                editor = (TextEditor)await host.Core.CreateNewTextEditorAsync("second.txt");
                host.Core.OpenTextEditor(editor);
                await UntilAsync(() => editor.IsLoaded && editor.TestNativeCore.IsLoaded && editor.CanExecuteSourceCommand,
                    "The second draft must be visible.");
                editor.TypeText("cat");
            }
            else editor = await OpenAsync(host, "second.txt", "cat"u8.ToArray());
            var notice = new BusyNotice();
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            TestFileSavePicker.Reset();
            NotificationCenter.Instance.SetNotificationDelegate(notice);
            try
            {
                var edit = editor.TestSourceFindAsync(new SearchContext("(", useRegex: true),
                    mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
                if (cancelPickers)
                {
                    TestFileSavePicker.Results.Enqueue(null);
                    TestFileSavePicker.Results.Enqueue(null);
                    Check(!await host.Page.TestSaveAllDocumentsAsync().WaitAsync(deadline) &&
                        TestFileSavePicker.Results.Count == 0 && !edit.IsCompleted, "Both pickers cancel before the edit ends.");
                    release.TrySetResult();
                }
                else
                {
                    var first = host.Page.TestSaveAllDocumentsAsync();
                    var second = host.Page.TestSaveAllDocumentsAsync();
                    var single = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                    Check(!first.IsCompleted && !second.IsCompleted && !single.IsCompleted, "Both batches and Ctrl+S observe the edit.");
                    release.TrySetResult();
                    await Task.WhenAll(first, second, single).WaitAsync(deadline);
                    Check(!await first && !await second && !await single, "Both batches and Ctrl+S observe the failure.");
                }
                Check(!await edit.WaitAsync(deadline) && notice.InvalidRegexCount == 1 &&
                    notice.Message.Contains("second.txt", StringComparison.Ordinal),
                    "Report exactly once after canceled pickers or overlapping batches.");
            }
            finally
            {
                release.TrySetResult();
                NotificationCenter.Instance.SetNotificationDelegate(host.Page);
                TestFileSavePicker.Reset();
                await held.WaitAsync(deadline);
            }
        }
        await SaveAllBeforeUndoAsync();
        await SaveAllMixedFailuresAsync(cancelPicker: false);
        await SaveAllMixedFailuresAsync(cancelPicker: true);
        log.AppendLine("PASS: Save All protects pending edits and reports hidden regex failures for clean and dirty tabs.");
    }

    private static async Task SaveAllMixedFailuresAsync(bool cancelPicker)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var deadline = TimeSpan.FromSeconds(30);
        var controller = host.Page.TestController;
        if (!cancelPicker)
        {
            await controller.LoadLastSessionAsync().WaitAsync(deadline);
            await controller.WaitForRestorationAsync().WaitAsync(deadline);
        }
        var editor = cancelPicker ? (TextEditor)host.Core.GetSelectedReadyEditor() :
            await OpenAsync(host, "bad-regex.txt", "cat"u8.ToArray());
        if (cancelPicker) editor.TypeText("cat");
        var missing = new WorkspaceTab(new RecoveryDocumentSource(null, new TextEditorSessionDataV1
        {
            Id = Guid.NewGuid(), EditingFileName = "unavailable",
            StateMetaData = new DocumentMetadata { FileNamePlaceholder = "unavailable", IsModified = true }
        }, true, null, null, new RecoverySourceLifetime()));
        if (cancelPicker) missing.FailLoading(new IOException("Missing recovery payload."));
        else controller.BeforeRestorePreparation = (_, _) => Task.FromException(new IOException("Missing recovery payload."));
        host.Core.OpenTab(missing, select: false);
        var release = Signal();
        var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
        TestFileSavePicker.Reset();
        try
        {
            if (cancelPicker) TestFileSavePicker.Results.Enqueue(null);
            var edit = editor.TestSourceFindAsync(new SearchContext("(", useRegex: true),
                mode: FindAndReplaceMode.ReplaceAll, replacement: "dog");
            var saving = host.Page.TestSaveAllDocumentsAsync();
            if (cancelPicker)
                Check(!await saving.WaitAsync(deadline) && !edit.IsCompleted && TestFileSavePicker.Results.Count == 0,
                    "The batch ends before the late edit failure.");
            else
            {
                Check(!edit.IsCompleted && !saving.IsCompleted && host.Page.TestWaitingForReplacementSave,
                    "Save All waits for the visible failure before visiting the unavailable tab.");
                NotificationCenter.Instance.PostSaveWarning("Cloud sync pending", 5000);
            }
            release.TrySetResult();
            var strings = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView();
            var regex = strings.GetString("FindAndReplace_NotificationMsg_InvalidRegex");
            var load = strings.GetString("WorkspaceTab_LoadFailed");
            Check(!await edit.WaitAsync(deadline) && !await saving.WaitAsync(deadline), "Both operations must report failure.");
            if (!cancelPicker) await controller.WaitForRestorationAsync().WaitAsync(deadline);
            Check(host.Page.TestStatusToast is { IsOpen: true, Content: string text } &&
                text.Contains(regex, StringComparison.Ordinal) && text.Contains(load, StringComparison.Ordinal) &&
                (cancelPicker || (text.Contains("Cloud sync pending", StringComparison.Ordinal) &&
                    text.Contains(strings.GetString("SessionBackup_NotificationMsg_RecoveryIncomplete"), StringComparison.Ordinal))) &&
                text.IndexOf(regex, StringComparison.Ordinal) == text.LastIndexOf(regex, StringComparison.Ordinal),
                "The status control preserves each failure in either order. Late edit: " + cancelPicker +
                " Actual: " + host.Page.TestStatusToast?.Content);
            if (!cancelPicker)
            {
                var later = await OpenAsync(host, "saved-after-error.txt", "ok"u8.ToArray());
                later.TestNativeCore.TestFeatureNative.SetSel(2, 2);
                later.TypeText("!");
                Check(!await host.Page.TestSaveAllDocumentsAsync().WaitAsync(deadline) && !later.IsModified &&
                    host.Page.TestStatusToast.Content as string == load,
                    "A new batch drops the old regex error and a later success preserves this batch's load failure.");
                await BytesAsync(later.EditingFile, "ok!"u8.ToArray(), "A later tab still saves after a load failure.");
            }
        }
        finally
        {
            controller.BeforeRestorePreparation = null;
            TestFileSavePicker.Reset();
            release.TrySetResult();
            await held.WaitAsync(deadline);
        }
    }

    private static async Task SaveAllBeforeUndoAsync()
    {
        var deadline = TimeSpan.FromSeconds(30);
        foreach (var scenario in new[] { "bound", "draft", "dirty" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var draft = scenario == "draft";
            var dirty = scenario == "dirty";
            var editor = draft ? (TextEditor)host.Core.GetTabs().Single().ReadyEditor :
                await OpenAsync(host, "before-undo.txt", "cat"u8.ToArray());
            var core = editor.TestNativeCore;
            var native = core.TestFeatureNative;
            if (dirty)
            {
                native.SetSel(3, 3);
                editor.TypeText("!");
            }
            native.SetSel(0, 0);
            var notice = new BusyNotice();
            var observed = false;
            var waiting = false;
            Task<bool> saving = null;
            TestFileSavePicker.Reset();
            TestFileSavePicker.Results.Enqueue(null);
            NotificationCenter.Instance.SetNotificationDelegate(notice);
            // Reproduce the gap between the batch snapshot and this tab's
            // turn without racing a real disk write against the native Find.
            host.Page.TestSaveBatchCaptured = () =>
            {
                observed = native.ReadOnly && !editor.HasPendingReplacement && editor.IsModified &&
                    core.TestHandleCoreCommand(VirtualKey.Z, VirtualKeyModifiers.Control);
            };
            core.SearchStageObserver = stage =>
            {
                if (stage != "regex-follow-up") return;
                saving = host.Page.TestSaveAllDocumentsAsync();
                waiting = host.Page.TestWaitingForReplacementSave;
            };
            try
            {
                var edit = editor.TestSourceFindAsync(new SearchContext(draft ? "^" : "cat", useRegex: true),
                    mode: FindAndReplaceMode.Replace, replacement: "dog");
                Check(!await edit.WaitAsync(deadline) && observed && waiting && saving != null &&
                    await saving.WaitAsync(deadline) == !dirty && editor.IsModified == dirty &&
                    TestFileSavePicker.LastCreated == null && editor.GetText() == (draft ? "" : dirty ? "cat!" : "cat"),
                    "Save All waits for a later Undo and preserves its original version boundary: " + scenario);
                if (!dirty)
                    Check(notice.Message == null, "Returning to the save point does not report a snapshot failure.");
                if (!draft)
                    await BytesAsync(editor.EditingFile, "cat"u8.ToArray(), "Late Undo cannot authorize a different revision.");
            }
            finally
            {
                core.SearchStageObserver = null;
                host.Page.TestSaveBatchCaptured = null;
                if (saving != null) await saving.WaitAsync(deadline);
                NotificationCenter.Instance.SetNotificationDelegate(host.Page);
                TestFileSavePicker.Reset();
            }
        }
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
        await DeferredUndoTabSwitchAsync();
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
            var scanYielded = Signal();
            var resumedHidden = false;
            core.SearchStageObserver = stage =>
            {
                if (stage is "yield" or "low") scanYielded.TrySetResult();
                if (stage != "resume" || resumedHidden || editor.CanExecuteSourceCommand || !core.HasPendingReplacement) return;
                // Move the caret before the resumed scan rechecks its origin.
                // A move while still queued can cancel the edit without ever scanning.
                if (scenario == "scan-selection") native.SetSel(4, 4);
                resumedHidden = true;
            };
            try
            {
                edit = editor.TestSourceFindAsync(new SearchContext("cat", matchCase: true, useRegex: scenario == "regex"),
                    mode: FindAndReplaceMode.Replace, replacement: "dog");
                if (scenario != "unsaved") save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                if (scanning) await scanYielded.Task.WaitAsync(deadline);
                Check(!edit.IsCompleted && core.HasPendingReplacement && save?.IsCompleted != true,
                    "Switch before the single edit writes: " + scenario);
                host.Core.SwitchTo(other);
                await UntilAsync(() => !editor.CanExecuteSourceCommand, "The original editing surface must be hidden.");
                if (scenario == "selection") native.SetSel(4, 4);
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
            if (scanning) Check(resumedHidden, "The pending scan must resume in the hidden tab: " + scenario);
            Check(await edit == commit, "Only an unchanged, saved literal replacement can finish offscreen: " + scenario);
            Check(save == null || await save == commit, "Save must follow the single replacement result: " + scenario);
            Check(!editor.IsModified && !core.HasPendingReplacement && editor.GetText() == expected,
                "The single replacement must leave the expected clean document: " + scenario);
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
                        foreach (var key in new[] { VirtualKey.A, VirtualKey.Number9, VirtualKey.Space, VirtualKey.Delete, VirtualKey.Left })
                        {
                            notice.Message = null;
                            Check(!core.TestHandleCoreCommand(key, VirtualKeyModifiers.None) &&
                                notice.Message == (key == VirtualKey.Left ? null : busy),
                                $"Only native editing keys explain the busy state without consuming the key: {key}.");
                        }
                        foreach (var (key, modifiers) in new[]
                        {
                            (VirtualKey.V, VirtualKeyModifiers.Control), (VirtualKey.Insert, VirtualKeyModifiers.Shift),
                            (VirtualKey.D, VirtualKeyModifiers.Control), (VirtualKey.X, VirtualKeyModifiers.Control),
                            (VirtualKey.J, VirtualKeyModifiers.Control), (VirtualKey.Up, VirtualKeyModifiers.Menu),
                            (VirtualKey.Down, VirtualKeyModifiers.Menu), (VirtualKey.Left, VirtualKeyModifiers.Menu),
                            (VirtualKey.Enter, VirtualKeyModifiers.None), (VirtualKey.Tab, VirtualKeyModifiers.None),
                            (VirtualKey.Back, VirtualKeyModifiers.None)
                        })
                        {
                            notice.Message = null;
                            Check(core.TestHandleCoreCommand(key, modifiers) && notice.Message == busy,
                                $"{modifiers}+{key} reports a busy editor during replacement.");
                        }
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
                Check(!await edit && !await save && editor.IsModified && editor.GetText() == "zcat",
                    "No match must leave the subsequent keystroke in the editor and out of the save.");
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

    private static async Task RegexCaretPublicationAsync(StringBuilder log)
    {
        var deadline = TimeSpan.FromSeconds(30);
        var busy = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("EditorTools_ReplacementBusy");
        foreach (var action in new[] { "retry", "empty", "find", "move", "move-first", "undo", "switch", "rename", "dismiss", "escape", "close-other" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var other = action is "switch" or "close-other" ? await OpenAsync(host, "other.txt", "other"u8.ToArray()) : null;
            var editor = action == "rename" ? (TextEditor)host.Core.GetSelectedReadyEditor() :
                await OpenAsync(host, other == null ? "repeat.txt" : "repeat.md", "a a"u8.ToArray());
            if (action == "rename") editor.TypeText("a a");
            if (action == "switch")
            {
                if (!editor.TestMarkdownPanelOpen) editor.ShowHideContentPreview();
                await UntilAsync(() => editor.CanCacheMarkdownPresentation && editor.CanExecuteSourceCommand,
                    "The source must be ready for switching during positioning.");
            }
            var core = editor.TestNativeCore;
            var native = core.TestFeatureNative;
            if (action is "dismiss" or "escape") editor.ShowFindAndReplaceControl(showReplaceBar: true);
            var empty = action is "empty" or "switch" or "rename" or "escape" or "close-other";
            var pattern = new SearchContext(empty ? "^" : "a", useRegex: true);
            Task<bool> Replace() => editor.TestSourceFindAsync(pattern,
                mode: FindAndReplaceMode.Replace, replacement: empty ? ">" : "aa");
            native.SetSel(0, action == "find" ? 1 : 0);
            var entered = Signal();
            var release = Signal();
            core.TestBeforeRegexCaret = () => { entered.TrySetResult(); return release.Task; };
            var first = Replace();
            Task<bool> navigation = null;
            Task rename = null;
            Task close = null;
            try
            {
                await entered.Task.WaitAsync(deadline);
                Check(!native.ReadOnly && !core.HasPendingReplacement && core.HasUnsettledReplacement &&
                    editor.GetText() == (empty ? ">a a" : "aa a"), "Native write precedes managed positioning: " + action);
                if (action == "close-other")
                {
                    close = host.Page.TestCloseTabAsync(host.Core.GetTab(other));
                    Check(!close.IsCompleted && host.Page.IsEnabled, "A neighbor close waits before disabling caret positioning.");
                }
                else if (action == "switch")
                {
                    host.Core.SwitchTo(other);
                    Check(!editor.CanExecuteSourceCommand, "The original tab is hidden before the caret moves.");
                }
                else if (action == "dismiss") editor.HideFindAndReplaceControl();
                else if (action == "escape") editor.TestEscape();
                else if (action == "rename")
                {
                    rename = editor.RenameAsync("renamed.txt", null);
                    Check(!rename.IsCompleted, "Renaming a draft queues behind caret positioning.");
                }
                else if (action == "undo")
                {
                    core.Undo();
                    Check(editor.GetText() == "a a", "Undo during positioning reaches the committed history item.");
                    navigation = editor.TestSourceFindAsync(new SearchContext("a a"), mode: FindAndReplaceMode.FindAll);
                    Check(!navigation.IsCompleted, "Find All after Undo waits for the old replacement to finish.");
                }
                else if (action is "find" or "move" or "move-first")
                {
                    if (action == "move-first") native.SetSel(1, 1);
                    navigation = editor.TestSourceFindAsync(pattern);
                    Check(!navigation.IsCompleted, "F3 waits for the new origin.");
                    if (action == "move") native.SetSel(1, 1);
                }
                else
                {
                    var repeat = Replace();
                    Check(repeat.IsCompletedSuccessfully && !await repeat && host.Page.TestStatusToast?.Content as string == busy,
                        "Repeating Replace cannot cancel the first caret update: " + action);
                    var all = editor.TestSourceFindAsync(pattern, mode: FindAndReplaceMode.ReplaceAll, replacement: "wrong");
                    Check(all.IsCompletedSuccessfully && !await all, "Replace All respects the same positioning guard.");
                }
            }
            finally
            {
                core.TestBeforeRegexCaret = null;
                release.TrySetResult();
                await first.WaitAsync(deadline);
            }
            Check(!core.HasUnsettledReplacement, "Positioning releases the search commands: " + action);
            if (rename != null)
            {
                await rename.WaitAsync(deadline);
                Check(editor.FileNamePlaceholder == "renamed.txt", "The queued draft title change completes.");
            }
            if (close != null)
            {
                await close.WaitAsync(deadline);
                Check(host.Core.GetTab(other) == null && ReferenceEquals(host.Core.GetSelectedReadyEditor(), editor),
                    "Closing a neighbor keeps the source selected.");
            }
            if (action == "switch")
            {
                Check(ReferenceEquals(host.Core.GetSelectedReadyEditor(), other), "Positioning never activates the hidden tab.");
                host.Core.SwitchTo(editor);
                await UntilAsync(() => editor.CanExecuteSourceCommand, "Return to the original editor.");
            }
            if (action == "undo")
            {
                Check(await navigation.WaitAsync(deadline) && editor.TestFindAllVisible && editor.TestFindAllList.Items.Count == 1,
                    "Find All after Undo uses the restored document.");
                core.Redo();
                Check(editor.GetText() == "aa a", "The original edit remains redoable.");
            }
            else if (navigation != null)
            {
                var expected = action switch { "move" => (1, 1), "move-first" => (1, 2), _ => (3, 4) };
                Check(await navigation.WaitAsync(deadline) == (action != "move") &&
                    (native.SelectionStart, native.SelectionEnd) == expected,
                    "F3 honors caret moves before and after invocation: " + action);
            }
            else
            {
                Check(await Replace().WaitAsync(deadline) == !empty && editor.GetText() == (empty ? ">a a" : "aa aa"),
                    $"Retry skips the replaced match: {action}, actual={editor.GetText()}");
                core.Undo();
                if (!empty) core.Undo();
                Check(editor.GetText() == "a a", "Rejected requests create no history.");
            }
        }
        await using (var host = await FeatureTestHost.CreateAsync())
        {
            var editor = await OpenAsync(host, "dismiss.txt", "a b"u8.ToArray());
            editor.ShowFindAndReplaceControl(showReplaceBar: true);
            await UntilAsync(() => editor.TestFindVisible && editor.TestFindNotification.IsLoaded,
                "The search panel is loaded before Escape.");
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            try
            {
                editor.TestEscape();
                var next = editor.TestSourceFindAsync(new SearchContext("b"));
                await UntilAsync(() => !editor.TestFindVisible, "The outgoing search panel has closed.");
                release.TrySetResult();
                Check(await next.WaitAsync(deadline) && editor.TestNativeCore.GetSelectedText() == "b",
                    "Closing the old panel does not cancel a new search queued during the animation.");
            }
            finally
            {
                release.TrySetResult();
                await held.WaitAsync(deadline);
            }
        }
        log.AppendLine("PASS: single regex replacement positions the caret before repeat commands or F3.");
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
        foreach (var undo in new[] { false, true })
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
            if (undo)
            {
                var menu = (TextEditorContextFlyout)editor.GetContextFlyout();
                menu.TestFeatureRefresh();
                Check(menu.Undo.IsEnabled && !menu.Redo.IsEnabled && editor.TestNativeCore.CanUndo &&
                    editor.TestNativeCore.TestHandleCoreCommand(VirtualKey.Z, VirtualKeyModifiers.Control) &&
                    editor.HasPendingReplacementUndo, "The stale regex admits Undo through the menu and keyboard.");
                menu.TestFeatureRefresh();
                Check(!menu.Undo.IsEnabled && !editor.TestNativeCore.CanUndo, "Only one deferred Undo owns the history target.");
            }
            var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            await Task.WhenAll(replace, save).WaitAsync(deadline);
            Check(!await replace && await save && !editor.IsModified, "The dirty draft remains saveable.");
            var expected = undo ? "cat" : "cat?";
            Check(editor.GetText() == expected && !native.ReadOnly, "An invalidated regex respects an explicit Undo: " + mode);
            await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(expected), "Save respects the last real edit.");
        }
        await using (var host = await FeatureTestHost.CreateAsync())
        {
            var editor = await OpenAsync(host, "empty-no-op.txt", "cat"u8.ToArray());
            var core = editor.TestNativeCore;
            var native = core.TestFeatureNative;
            native.SetSel(3, 3);
            editor.TypeText("!");
            native.SetSel(0, 0);
            var version = core.ContentVersion;
            var admitted = false;
            var menu = (TextEditorContextFlyout)editor.GetContextFlyout();
            core.SearchStageObserver = stage =>
            {
                if (stage != "regex-follow-up") return;
                menu.TestFeatureRefresh();
                admitted = native.ReadOnly && core.ContentVersion == version && menu.Undo.IsEnabled &&
                    core.TryHandlePendingHistoryAlias(VirtualKey.Back, VirtualKeyModifiers.Menu);
            };
            try
            {
                var edit = editor.TestSourceFindAsync(new SearchContext("^", useRegex: true),
                    mode: FindAndReplaceMode.Replace, replacement: "");
                Check(!await edit.WaitAsync(deadline) && admitted && editor.GetText() == "cat" && !editor.IsModified,
                    "An empty regex no-op lets Undo reach the previous real edit.");
            }
            finally { core.SearchStageObserver = null; }
        }
        foreach (var action in new[] { "F3", "Find All", "move" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "undo-navigation.txt", "cat dog cat"u8.ToArray());
            var findAll = action == "Find All";
            var core = editor.TestNativeCore;
            var native = core.TestFeatureNative;
            native.SetSel(0, 0);
            Task<bool> earlier = null, navigation = null;
            core.SearchStageObserver = stage =>
            {
                if (stage != "regex-follow-up") return;
                core.Undo();
                earlier = editor.TestSourceFindAsync(new SearchContext("dog"));
                navigation = editor.TestSourceFindAsync(new SearchContext("cat"),
                    mode: findAll ? FindAndReplaceMode.FindAll : FindAndReplaceMode.FindOnly);
                if (action == "move") native.SetSel(7, 7);
            };
            try
            {
                var edit = editor.TestSourceFindAsync(new SearchContext("cat", useRegex: true),
                    mode: FindAndReplaceMode.Replace, replacement: "bird");
                Check(!await edit.WaitAsync(deadline) && earlier != null && navigation != null &&
                    !await earlier.WaitAsync(deadline) && await navigation.WaitAsync(deadline) == (action != "move") &&
                    editor.GetText() == "cat dog cat" && !editor.IsModified &&
                    (action == "move" || (findAll ? editor.TestFindAllVisible : core.GetSelectedText() == "cat")),
                    "Only the latest navigation with an unchanged origin follows deferred Undo: " + action);
            }
            finally { core.SearchStageObserver = null; }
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
        foreach (var action in new[] { "find", "replace", "undo" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "empty-navigation.txt", "cat\rdog"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(4, 4);
            var pattern = new SearchContext("^", useRegex: true);
            Check(await editor.TestSourceFindAsync(pattern, mode: FindAndReplaceMode.Replace, replacement: "X").WaitAsync(deadline) &&
                native.CurrentPos == 5, "The forward replacement stops at the last line.");
            var reverse = editor.TestSourceFindAsync(pattern, previous: true, mode: FindAndReplaceMode.Replace, replacement: "Y");
            if (action != "find")
            {
                native.SetSel(8, 8);
                var stale = native.ReadOnly && editor.CaptureReplacementSaveBoundary() == null && !editor.HasPendingReplacement;
                if (action == "undo")
                {
                    var menu = (TextEditorContextFlyout)editor.GetContextFlyout();
                    menu.TestFeatureRefresh();
                    Check(stale && menu.Undo.IsEnabled && editor.TestNativeCore.TestHandleCoreCommand(VirtualKey.Z, VirtualKeyModifiers.Control) &&
                        !await reverse.WaitAsync(deadline) && editor.GetText() == "cat\rdog" && !native.ReadOnly,
                        "Undo during an invalidated empty advance undoes the last real edit.");
                    continue;
                }
                var retry = editor.TestSourceFindAsync(new SearchContext("dog"), previous: true,
                    mode: FindAndReplaceMode.Replace, replacement: "fox");
                await Task.WhenAll(reverse, retry).WaitAsync(deadline);
                Check(stale && !await reverse && await retry && editor.GetText() == "cat\rXfox",
                    "An invalidated empty-match advance releases both Save and the next replacement.");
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

    private static async Task DeferredUndoTabSwitchAsync()
    {
        var deadline = TimeSpan.FromSeconds(30);
        foreach (var scenario in new[] { "switch", "return", "disabled", "restored" })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var other = await OpenAsync(host, "other.txt", "other"u8.ToArray());
            var editor = await OpenAsync(host, "undo.md", "cat cat"u8.ToArray());
            // A file extension alone does not enable the cached presenter.
            // Exercise the synchronous hide/restore path, independent of XAML Unloaded timing.
            if (!editor.TestMarkdownPanelOpen) editor.ShowHideContentPreview();
            await UntilAsync(() => editor.CanCacheMarkdownPresentation && editor.CanExecuteSourceCommand,
                "The Markdown source must be cacheable before the tab switch.");
            var core = editor.TestNativeCore;
            var native = core.TestFeatureNative;
            native.SetSel(7, 7);
            editor.TypeText("!");
            native.SetSel(0, 0);
            Task<bool> saving = null, navigation = null;
            bool pending = false, waiting = false, hidden = false;
            core.SearchStageObserver = stage =>
            {
                if (stage != "regex-follow-up") return;
                if (scenario == "restored")
                {
                    editor.IsEnabled = false;
                    editor.IsEnabled = true;
                }
                core.TestHandleCoreCommand(VirtualKey.Z, VirtualKeyModifiers.Control);
                saving = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                navigation = editor.TestSourceFindAsync(new SearchContext("cat"));
                host.Core.SwitchTo(other);
                pending = core.HasPendingReplacementUndo;
                waiting = host.Page.TestWaitingForReplacementSave;
                hidden = !editor.CanExecuteSourceCommand;
                if (scenario == "return") host.Core.SwitchTo(editor);
                if (scenario == "disabled")
                {
                    editor.IsEnabled = false;
                    editor.IsEnabled = true;
                }
            };
            try
            {
                var edit = editor.TestSourceFindAsync(new SearchContext("cat", useRegex: true),
                    mode: FindAndReplaceMode.Replace, replacement: "dog");
                await edit.WaitAsync(deadline);
                var applied = scenario != "disabled";
                Check(saving != null && navigation != null, "The regex follow-up received both commands: " + scenario);
                var navigated = await navigation.WaitAsync(deadline);
                var saved = await saving.WaitAsync(deadline);
                Check(pending && waiting && hidden,
                    $"The cached tab was hidden with admitted Undo and save: {scenario}, pending={pending}, waiting={waiting}, hidden={hidden}");
                Check(!navigated, "Navigation from the old view is fenced: " + scenario);
                Check(saved == applied && editor.IsModified != applied,
                    $"Save follows the admitted Undo: {scenario}, saved={saved}, modified={editor.IsModified}");
                Check(editor.GetText() == (applied ? "cat cat!" : "dog cat!") && other.GetText() == "other",
                    "Only the original document can change: " + scenario);
                Check(ReferenceEquals(host.Core.GetSelectedReadyEditor(), scenario == "return" ? editor : other),
                    "The background command never switches the active tab: " + scenario);
                await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(applied ? "cat cat!" : "cat cat"),
                    "A tab switch saves only the authorized Undo result: " + scenario);
                if (applied)
                {
                    host.Core.SwitchTo(editor);
                    core.Redo();
                    Check(editor.GetText() == "dog cat!", "Redo restores only the replacement on its original tab.");
                }
            }
            finally { core.SearchStageObserver = null; }
        }
    }

    private static async Task CheckRunningLineOperationAsync()
    {
        var deadline = TimeSpan.FromSeconds(30);
        await using (var host = await FeatureTestHost.CreateAsync())
        {
            var first = (TextEditor)host.Core.GetTabs().Single().ReadyEditor;
            first.TypeText("draft");
            var destination = await host.Folder.CreateFileAsync("draft.txt");
            var editor = await OpenAsync(host, "queued-lines.txt", "b\r\na\r\n"u8.ToArray());
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetSel(native.Length, native.Length);
            editor.TypeText("c");
            editor.TestNativeCore.SelectAll();
            var release = Signal();
            var held = editor.TestHoldDocumentOperationAsync(() => release.Task);
            var sort = editor.TransformSelectedLinesAsync(SelectedLineOperation.SortAscending);
            TestFileSavePicker.Reset();
            TestFileSavePicker.Results.Enqueue(destination);
            try
            {
                var save = host.Page.TestSaveAllDocumentsAsync();
                var stayedVisible = !sort.IsCompleted && !save.IsCompleted && TestFileSavePicker.LastCreated == null &&
                    ReferenceEquals(host.Core.GetSelectedReadyEditor(), editor);
                release.TrySetResult();
                Check(await save.WaitAsync(deadline) && TestFileSavePicker.Results.Count == 0, "Save All completes both files.");
                await BytesAsync(editor.EditingFile, "a\r\nb\r\nc"u8.ToArray(), "The picker preserves the sorted bytes.");
                Check(stayedVisible, "An earlier draft picker must not hide a queued sort in the selected tab.");
            }
            finally
            {
                release.TrySetResult();
                await held.WaitAsync(deadline);
                await sort.WaitAsync(deadline);
            }
        }
        foreach (var operation in new[] { SelectedLineOperation.SortAscending, SelectedLineOperation.RemoveDuplicates })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "dirty-lines.txt", "b\r\na\r\n"u8.ToArray());
            var file = editor.EditingFile;
            var tab = host.Core.GetTab(editor);
            var core = editor.TestNativeCore;
            var native = core.TestFeatureNative;
            native.SetSel(native.Length, native.Length);
            editor.TypeText("a");
            core.SelectAll();
            var entered = Signal();
            var release = Signal();
            core.TestBeforeLineCommit = () => { entered.TrySetResult(); return release.Task; };
            var transform = editor.TransformSelectedLinesAsync(operation);
            try
            {
                await entered.Task.WaitAsync(deadline);
                var save = host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
                var close = host.Page.TestCloseTabAsync(tab);
                Check(!save.IsCompleted && !close.IsCompleted, "Save and close wait for the pending line operation.");
                release.TrySetResult();
                Check(await save.WaitAsync(deadline), "Ctrl+S completes before closing the transformed tab.");
                await close.WaitAsync(deadline);
                Check(!host.Core.ContainsTab(tab), "The transformed document closes after saving.");
                await BytesAsync(file, Encoding.UTF8.GetBytes(operation == SelectedLineOperation.SortAscending ?
                    "a\r\na\r\nb" : "b\r\na"), $"The disk contains the completed line operation: {operation}.");
            }
            finally
            {
                release.TrySetResult();
                core.TestBeforeLineCommit = null;
                await transform.WaitAsync(deadline);
            }
        }
        foreach (var mode in new[] { FindAndReplaceMode.Replace, FindAndReplaceMode.ReplaceAll })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            var editor = await OpenAsync(host, "lines.txt", "b\r\na\r\na"u8.ToArray());
            var core = editor.TestNativeCore;
            core.SelectAll();
            var entered = Signal();
            var release = Signal();
            core.TestBeforeLineCommit = () => { entered.TrySetResult(); return release.Task; };
            var sort = mode == FindAndReplaceMode.Replace;
            var transform = editor.TransformSelectedLinesAsync(sort
                ? SelectedLineOperation.SortAscending : SelectedLineOperation.RemoveDuplicates);
            try
            {
                await entered.Task.WaitAsync(deadline);
                Check(!await host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true) &&
                    (await core.ReplaceAllAsync(new SearchContext("b"), "x")).Status == WinUIEditor.EditorSearchStatus.Stale,
                    "A clean running transformation cannot acknowledge an early save or admit a direct replacement.");
                var edit = editor.TestSourceFindAsync(new SearchContext("b", useRegex: sort), mode: mode, replacement: "c");
                var busy = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("EditorTools_LineOperationBusy");
                Check(edit.IsCompletedSuccessfully && !await edit && !editor.HasPendingReplacement &&
                    host.Page.TestStatusToast?.Content as string == busy,
                    "A running line operation refuses the later replacement with feedback: " + mode);
            }
            finally
            {
                release.TrySetResult();
                core.TestBeforeLineCommit = null;
                await transform.WaitAsync(deadline);
            }
            Check(editor.GetText() == (sort ? "a\ra\rb" : "b\ra"), "The admitted line operation publishes: " + mode);
            Check(await editor.TestSourceFindAsync(new SearchContext("b"), mode: FindAndReplaceMode.ReplaceAll, replacement: "c") &&
                await host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true), "A retry saves the transformed document.");
            await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(sort ? "a\r\na\r\nc" : "c\r\na"),
                "The saved retry includes both operations: " + mode);
            core.Undo();
            core.Undo();
            Check(editor.GetText() == "b\ra\ra", "Undo history contains the two successful edits only.");
        }
    }

    private static async Task CheckReplacementToolsAsync(StringBuilder log)
    {
        await CheckRunningLineOperationAsync();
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
                    Check(!await host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true).WaitAsync(deadline),
                        "A queued line operation cannot acknowledge saving a still-clean document.");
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
        foreach (var action in new[] { "save-dirty", "save-all-clean", "save-clean" })
        {
            var altBackspace = action == "save-all-clean";
            var dirty = action == "save-dirty";
            Check(editor.IsModified == dirty, "Undo fixture must start with the expected save point.");
            var resolving = false;
            native.SetSel(0, 0);
            var leased = false;
            var handled = false;
            Task<bool> saving = null;
            var menu = (TextEditorContextFlyout)editor.GetContextFlyout();
            editor.TestResolvingSaveTarget = () => { resolving = true; return Task.CompletedTask; };
            core.SearchStageObserver = stage =>
            {
                if (stage != "regex-follow-up") return;
                menu.TestFeatureRefresh();
                var regexNotice = new BusyNotice();
                NotificationCenter.Instance.SetNotificationDelegate(regexNotice);
                try
                {
                    var regexBusy = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("EditorTools_ReplacementBusy");
                    Check(core.TestHandleCoreCommand(VirtualKey.F5, VirtualKeyModifiers.None) && regexNotice.Message == regexBusy,
                        "The automatic regex search still holds the read lease and explains blocked input.");
                }
                finally { NotificationCenter.Instance.SetNotificationDelegate(host.Page); }
                leased = native.ReadOnly && !core.HasPendingReplacement && native.UndoCurrent > history && core.CanUndo &&
                    menu.Undo.IsEnabled && !menu.Redo.IsEnabled;
                handled = altBackspace
                    ? core.TryHandlePendingHistoryAlias(VirtualKey.Back, VirtualKeyModifiers.Menu)
                    : core.TestHandleCoreCommand(VirtualKey.Z, VirtualKeyModifiers.Control);
                saving = altBackspace ? host.Page.TestSaveAllDocumentsAsync() :
                    host.Page.TestSaveDocumentAsync(editor, ignoreUnmodified: true);
            };
            try
            {
                Check(!await editor.TestSourceFindAsync(new SearchContext("cat", useRegex: true),
                    mode: FindAndReplaceMode.Replace, replacement: "dog").WaitAsync(deadline),
                    "The explicitly undone replacement is no longer a successful edit.");
                Check(saving != null && await saving.WaitAsync(deadline) && !editor.IsModified,
                    "A save requested after Undo uses the revision produced by Undo.");
                Check(resolving == dirty, "Return to the save point without opening the write path: " + action);
            }
            finally
            {
                core.SearchStageObserver = null;
                editor.TestResolvingSaveTarget = null;
            }
            await BytesAsync(editor.EditingFile, Encoding.UTF8.GetBytes(
                LineEndingUtility.ApplyLineEnding("!cat" + middle + "tail", editor.GetLineEnding())),
                "Save after regex Undo preserves the earlier input.");
            Check(leased && handled && !native.ReadOnly && native.UndoCurrent == history &&
                editor.GetText() == "!cat" + middle + "tail",
                "Undo during the automatic regex Find must drain its lease and undo only the published edit.");
            core.Redo();
            Check(editor.GetText() == "!dog" + middle + "tail", "The undone replacement remains redoable.");
            core.Undo();
        }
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

    private static async Task CloseDraftPickerOwnershipAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync(isPrimaryInstance: false);
        var first = host.Core.GetSelectedTab();
        await UntilAsync(() => first.HasBeenPresented, "The initial draft must be visible.");
        first.ReadyEditor.TypeText("ALPHA");
        var second = await FeatureUI.NewTabAsync(host.Page);
        second.ReadyEditor.TypeText("BRAVO");
        var target = await host.Folder.CreateFileAsync("alpha.txt");
        var firstPick = new TaskCompletionSource<StorageFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPick = new TaskCompletionSource<StorageFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        TestFileSavePicker.PendingResult = firstPick.Task;
        try
        {
            var closing = host.Page.TestCloseWindowAsync();
            var saveAll = ChooseDialogAsync(closing, "PrimaryButton");
            await UntilAsync(() => TestFileSavePicker.LastCreated != null || saveAll.IsCompleted,
                "Save All & Exit must ask for the first destination.");
            var picker = TestFileSavePicker.LastCreated;
            var firstSelected = host.Core.GetSelectedTab() == first && !host.Page.IsEnabled;
            TestFileSavePicker.PendingResult = secondPick.Task;
            firstPick.SetResult(target);
            await UntilAsync(() => TestFileSavePicker.LastCreated != picker || saveAll.IsCompleted,
                "Save All & Exit must ask for the second destination.");
            var secondSelected = host.Core.GetSelectedTab() == second && !host.Page.IsEnabled;
            secondPick.SetResult(null);
            await saveAll;

            Check(picker != null && TestFileSavePicker.LastCreated != picker && firstSelected && secondSelected,
                "Each exit picker must show its own draft while input remains disabled.");
            Check(!await closing && host.Page.IsEnabled && host.Core.GetSelectedTab() == second &&
                !first.IsModified && second.IsModified && second.ReadyEditor.GetText() == "BRAVO",
                "Canceling the second picker must keep the unsaved second draft active and editable.");
            await BytesAsync(target, "ALPHA"u8.ToArray(), "The first picker saves only the first draft");
        }
        finally
        {
            firstPick.TrySetResult(null);
            secondPick.TrySetResult(null);
            TestFileSavePicker.Reset();
        }
        log.AppendLine("PASS: Save All & Exit shows each draft at its own picker and preserves the canceled draft.");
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
