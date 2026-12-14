// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.IO;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Shell;
using Notepads.Infrastructure.Storage;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.FilePicker;
using Notepads.Presentation.Controls.Print;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Workspace;
using Windows.Graphics.Printing;
using Windows.Storage;
using Windows.UI.Xaml.Controls;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage
{
    private ulong _markdownLinkRequest;

    private async Task CreateNewTextEditorAsync(bool onlyIfEmpty = false)
    {
        if (_viewClosed || _isAppClosing || NotepadsCore.IsClosing) return;
        ITextEditor editor = null;
        try
        {
            editor = await NotepadsCore.CreateNewTextEditorAsync(_defaultNewFileName);
            if (_viewClosed || _isAppClosing || NotepadsCore.IsClosing) { await NotepadsCore.DiscardUnattachedEditorAsync(editor); return; }
            // Creating the journal yields. An external activation or a user
            // command may have already supplied the startup document meanwhile.
            if (onlyIfEmpty && NotepadsCore.GetTabCount() != 0) { await NotepadsCore.DiscardUnattachedEditorAsync(editor); return; }
            NotepadsCore.OpenTextEditor(editor);
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to create a document: {ex}");
            if (editor != null && NotepadsCore.GetTab(editor) == null) await NotepadsCore.DiscardUnattachedEditorAsync(editor);
            if (_viewClosed || _isAppClosing || NotepadsCore.IsClosing) return;
            var errorDialog = new FileOpenErrorDialog(filePath: null, ex.Message);
            await OpenFileErrorDialogAsync(errorDialog);
        }
    }

    private async Task OpenNewFilesAsync()
    {
        if (_viewClosed || _isAppClosing || NotepadsCore.IsClosing) return;
        IReadOnlyList<StorageFile> files;

        try
        {
            files = await FilePickerFactory.GetFileOpenPicker().PickMultipleFilesAsync();
        }
        catch (Exception ex)
        {
            if (_viewClosed || _isAppClosing || NotepadsCore.IsClosing) return;
            var fileOpenErrorDialog = new FileOpenErrorDialog(filePath: null, ex.Message);
            await OpenFileErrorDialogAsync(fileOpenErrorDialog);
            if (!fileOpenErrorDialog.IsAborted)
            {
                NotepadsCore.FocusOnSelectedTextEditor();
            }
            return;
        }

        if (_viewClosed || _isAppClosing || NotepadsCore.IsClosing) return;
        if (files == null || files.Count == 0)
        {
            NotepadsCore.FocusOnSelectedTextEditor();
            return;
        }

        foreach (var file in files)
        {
            await OpenFileAsync(file);
        }
    }

    public Task<bool> OpenFileAsync(StorageFile file, bool rebuildOpenRecentItems = true) =>
        OpenFileAsync(file, rebuildOpenRecentItems, mayPublish: null);

    private Task<bool> OpenFileAsync(StorageFile file, bool rebuildOpenRecentItems, Func<bool> mayPublish, Action<WorkspaceTab> opened = null)
    {
        if (_viewClosed || _isAppClosing || file == null || NotepadsCore.IsClosing) return Task.FromResult(false);
        return NotepadsCore.OpenFileAsync(file, async result =>
        {
            if (_viewClosed || _isAppClosing || NotepadsCore.IsClosing) return;
            if (result.Tab != null) opened?.Invoke(result.Tab);
            switch (result.Kind)
            {
                case WorkspaceFileOpenKind.Existing when mayPublish == null:
                    NotificationCenter.Instance.PostNotification(
                        _resourceLoader.GetString("TextEditor_NotificationMsg_FileAlreadyOpened"), 2500);
                    break;
                case WorkspaceFileOpenKind.Created:
                    if (MRUService.TryAdd(file) && rebuildOpenRecentItems)
                        await BuildOpenRecentButtonSubItemsAsync();
                    TrackFileExtensionIfNotSupported(file);
                    break;
                case WorkspaceFileOpenKind.Failed:
                    var displayPath = string.IsNullOrWhiteSpace(file.Path) ? file.Name : file.Path;
                    LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to open [{displayPath}]: {result.Error}");
                    var message = result.Error is SessionFileRecoveryException ?
                        _resourceLoader.GetString("SessionBackup_NotificationMsg_RecoveryIncomplete") : result.Error.Message;
                    var dialog = new FileOpenErrorDialog(displayPath, message);
                    await OpenFileErrorDialogAsync(dialog);
                    if (!dialog.IsAborted) NotepadsCore.FocusOnSelectedTextEditor();
                    break;
            }
        }, mayPublish);
    }

    // File failures report the outcome of a nonterminal operation. They wait for
    // user decisions already on screen and retire with their owning window.
    private Task<ContentDialogResult?> OpenFileErrorDialogAsync(FileOpenErrorDialog dialog)
    {
        FileErrorDialogRequested();
        return DialogManager.OpenDialogAsync(dialog, awaitPreviousDialog: true, _activationLifetime.Token);
    }

    partial void FileErrorDialogRequested();

    internal async Task<bool> OpenMarkdownLinkAsync(StorageFile file, string fragment, bool wikiHeading, Func<bool> isCurrent = null)
    {
        if (isCurrent?.Invoke() == false) return false;
        var request = ++_markdownLinkRequest;
        bool MayPublish() => request == _markdownLinkRequest && isCurrent?.Invoke() != false;
        WorkspaceTab opened = null;
        await OpenFileAsync(file, rebuildOpenRecentItems: true, MayPublish, tab => opened = tab);
        if (_viewClosed || _isAppClosing || NotepadsCore.IsClosing || request != _markdownLinkRequest) return true;

        // Opening the target can hide the originating preview. After publication
        // only the page request and selected destination govern the fragment.
        var selected = NotepadsCore.GetSelectedReadyEditor();
        if (selected == null || !ReferenceEquals(selected, opened?.ReadyEditor)) return false;
        return fragment == null || (selected is TextEditor editor && editor.QueueMarkdownFragment(fragment, wikiHeading));
    }

    // Record only that an unsupported extension was opened; no filename or extension is sent.
    private void TrackFileExtensionIfNotSupported(StorageFile file)
    {
        try
        {
            var extension = FileTypeUtility.GetFileExtension(file.Name);
            if (!FileExtensionProvider.AllSupportedFileExtensions.Contains(extension))
            {
                AnalyticsService.TrackEvent("UnsupportedFileExtension");
            }
        }
        catch (Exception)
        {
            // ignore
        }
    }

    public async Task<int> OpenFilesAsync(IReadOnlyList<IStorageItem> storageItems)
    {
        if (storageItems == null || storageItems.Count == 0) return 0;
        int successCount = 0;
        foreach (var storageItem in storageItems)
        {
            if (storageItem is StorageFile file)
            {
                if (await OpenFileAsync(file, rebuildOpenRecentItems: false))
                {
                    successCount++;
                }
            }
        }
        if (successCount > 0)
        {
            await BuildOpenRecentButtonSubItemsAsync();
        }
        return successCount;
    }

    private async Task<StorageFile> OpenFileUsingFileSavePickerAsync(ITextEditor textEditor)
    {
        if (textEditor == null || NotepadsCore.GetTab(textEditor) == null) return null;
        if (!_isAppClosing) NotepadsCore.SwitchTo(textEditor);
        StorageFile file = await FilePickerFactory.GetFileSavePicker(textEditor).PickSaveFileAsync();
        if (!_viewClosed && !_isAppClosing && NotepadsCore.GetTab(textEditor) != null)
            NotepadsCore.FocusOnTextEditor(textEditor);
        return file;
    }

    private async Task SaveInternalAsync(ITextEditor textEditor, StorageFile file, bool rebuildOpenRecentItems,
        DocumentFileVersion? pickedFileVersion, CancellationToken cancellation, Guid? verificationId, Func<bool> replacementCurrent)
    {
        var committedFile = await NotepadsCore.SaveContentToFileAndUpdateEditorStateAsync(textEditor, file, pickedFileVersion,
            cancellation, verificationId, replacementCurrent);
        var success = MRUService.TryAdd(committedFile);
        if (success && rebuildOpenRecentItems)
        {
            await BuildOpenRecentButtonSubItemsAsync();
        }
    }

    partial void OnPickedVersionCaptured(StorageFile file);

    private TaskCompletionSource _replacementSaveAdmissions;
    private int _waitingReplacementSaves;

    private sealed record BatchReplacement(TextEditor Editor, StorageFile Binding, bool WaitForEdit,
        Task<bool> Edit, Func<bool> IsCurrent, TextEditor.ReplacementReport Report);

    private async Task<bool> SaveAsync(ITextEditor textEditor, bool saveAs, bool ignoreUnmodifiedDocument = false,
        bool rebuildOpenRecentItems = true, bool allowWhileClosing = false, bool allowWhileTabClosing = false,
        BatchReplacement batch = null)
    {
        if (!CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing) ||
            (batch != null && !ReferenceEquals(batch.Editor, textEditor))) return false;

        StorageFile file = null;
        var cancellation = NotepadsCore.GetTab(textEditor).SaveToken;
        var waitingForAdmission = false;
        void ReleaseAdmission()
        {
            if (!waitingForAdmission) return;
            waitingForAdmission = false;
            if (--_waitingReplacementSaves == 0)
            {
                _replacementSaveAdmissions.SetResult();
                _replacementSaveAdmissions = null;
            }
        }

        try
        {
            var binding = batch != null ? batch.Binding : textEditor.EditingFile;
            var replacementCurrent = batch?.IsCurrent ?? (textEditor as TextEditor)?.CaptureReplacementSaveBoundary();
            // A clean tab depends on the original edit succeeding. A prior save
            // can also mark a dirty tab clean while that edit is still queued.
            // Undo can arrive after Save All captured a published replacement
            // with no pending edit. Wait for it without changing the batch's
            // version boundary or adopting a newer replacement.
            var pendingUndo = textEditor is TextEditor { HasPendingReplacementUndo: true } editor
                ? editor.PendingReplacement : null;
            if (ignoreUnmodifiedDocument && (batch?.WaitForEdit == true || !textEditor.IsModified || pendingUndo != null))
            {
                var edit = batch != null ? batch.Edit ?? pendingUndo : (textEditor as TextEditor)?.PendingReplacement;
                if (edit != null)
                {
                    // A tab close can be awaiting the very same edit. Keep the
                    // modal gate open until this continuation can admit Save.
                    _replacementSaveAdmissions ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waitingReplacementSaves++;
                    waitingForAdmission = true;
                    // A failed replacement cannot turn this clean Ctrl+S into
                    // permission to save an unrelated, later keystroke.
                    if (!await edit.WaitAsync(cancellation)) return false;
                }
                if (cancellation.IsCancellationRequested || !CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing)) return false;
                if (!textEditor.IsModified)
                {
                    if (textEditor is not TextEditor { HasPendingLineTransformation: true }) return true;
                    PostSaveFailure(_resourceLoader.GetString("EditorTools_LineOperationBusy"));
                    return false;
                }
            }
            file = binding;
            var pickTarget = saveAs || file == null;
            DocumentFileVersion? pickedFileVersion = null;
            bool readPickedVersion = false;
            Guid? verificationId = null;
            async Task<bool> CanContinueAsync()
            {
                while (!cancellation.IsCancellationRequested && CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing))
                {
                    var current = textEditor.EditingFile;
                    var same = await DocumentSaveTarget.IsSameFileAsync(binding, current, cancellation);
                    if (!ReferenceEquals(current, textEditor.EditingFile)) continue;
                    if (cancellation.IsCancellationRequested || !CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing)) return false;
                    if (same) return true;
                    break;
                }
                if (cancellation.IsCancellationRequested || !CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing)) return false;
                PostSaveFailure(_resourceLoader.GetString("FileSaveErrorDialog_VersionConflict"));
                return false;
            }

            while (await CanContinueAsync())
            {
                if (pickTarget)
                {
                    // A completed replacement may have been superseded during an
                    // earlier save. Avoid asking for a destination we cannot use.
                    if (batch != null && batch.Edit?.IsCompleted != false && !batch.IsCurrent())
                    {
                        PostSaveFailure(_resourceLoader.GetString("FileSaveErrorDialog_SnapshotFailed"));
                        return false;
                    }
                    // Switching to the picker owner would cancel a single regex
                    // edit in the selected tab. Wait outside both document queues
                    // and recheck the binding and selection before switching.
                    ReleaseAdmission();
                    if (!_isAppClosing && NotepadsCore.GetSelectedReadyEditor() is TextEditor selected &&
                        !ReferenceEquals(selected, textEditor) && selected.PendingViewReplacement is { } pending)
                    {
                        await pending.WaitAsync(cancellation);
                        continue;
                    }
                    file = await OpenFileUsingFileSavePickerAsync(textEditor);
                    if (file == null || !await CanContinueAsync()) return false;
                    // The picker authorizes this destination, including an explicit replace.
                    // Keep that version through queuing and retries.
                    verificationId = null;
                    readPickedVersion = true;
                    pickTarget = false;
                }
                try
                {
                    if (readPickedVersion)
                    {
                        try { pickedFileVersion = await textEditor.ReadPickedFileVersionAsync(file, cancellation); }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested ||
                            !CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing)) { return false; }
                        OnPickedVersionCaptured(file);
                        readPickedVersion = false;
                        if (!await CanContinueAsync()) return false;
                    }
                    var saving = SaveInternalAsync(textEditor, file, rebuildOpenRecentItems, pickedFileVersion, cancellation,
                        verificationId, replacementCurrent);
                    ReleaseAdmission();
                    await saving;
                    return true;
                }
                catch (DocumentSaveException failure) when (failure.Stage == DocumentSaveStage.ReplacementChanged)
                {
                    if (!cancellation.IsCancellationRequested && CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing))
                        PostSaveFailure(_resourceLoader.GetString("FileSaveErrorDialog_SnapshotFailed"));
                    return false;
                }
                catch (DocumentSaveException failure)
                {
                    LoggingService.LogError($"[Save] {failure.Stage} (0x{failure.HResult:X8}): {failure}");
                    if (failure.RenamedBinding is { } renamed && ReferenceEquals(renamed, textEditor.EditingFile))
                    {
                        // A provider may rename the picker grant while the original alias still names a different entry.
                        binding = renamed;
                        file = renamed;
                    }
                    if (!await CanContinueAsync()) return false;
                    var committed = failure.Stage == DocumentSaveStage.ConfirmCommit ||
                        verificationId.HasValue && failure.Stage is DocumentSaveStage.Coordinate or DocumentSaveStage.VerifyVersion;
                    if (committed && failure.CommittedWrite != null) file = failure.CommittedWrite.File;
                    var message = committed ? _resourceLoader.GetString("FileSaveErrorDialog_CommittedUnverified") : failure.Stage switch
                    {
                        DocumentSaveStage.Unverified => _resourceLoader.GetString("FileSaveErrorDialog_Unverified"),
                        DocumentSaveStage.VerifyVersion when failure.InnerException == null => _resourceLoader.GetString("FileSaveErrorDialog_Unverified"),
                        DocumentSaveStage.Coordinate when failure.InnerException is TimeoutException =>
                            _resourceLoader.GetString("FileSaveErrorDialog_SaveBusy"),
                        DocumentSaveStage.Conflict or DocumentSaveStage.Superseded => _resourceLoader.GetString("FileSaveErrorDialog_VersionConflict"),
                        DocumentSaveStage.PrepareSnapshot => _resourceLoader.GetString("FileSaveErrorDialog_SnapshotFailed"),
                        _ => failure.Message
                    };
                    var dialog = new FileSaveErrorDialog(file, message, offerActions: true,
                        allowRetry: failure.Stage == DocumentSaveStage.ConfirmCommit ? failure.VerificationId.HasValue :
                            !readPickedVersion && failure.Stage is not (DocumentSaveStage.Conflict or DocumentSaveStage.Superseded or DocumentSaveStage.Unverified),
                        committed: committed);
                    var action = await OpenSaveErrorDialogAsync(dialog, cancellation);
                    if (dialog.IsAborted || action == null || action == ContentDialogResult.None) return false;
                    pickTarget = action == ContentDialogResult.Secondary;
                    if (failure.Stage == DocumentSaveStage.ConfirmCommit) verificationId = failure.VerificationId;
                }
            }
            return false;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || NotepadsCore.GetTab(textEditor) == null)
        {
            return false;
        }
        catch (ObjectDisposedException) when (NotepadsCore.GetTab(textEditor) == null)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested || !CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing)) return false;
            var message = ex is EncoderFallbackException
                ? _resourceLoader.GetString("FileSaveErrorDialog_UnrepresentableEncoding")
                : ex.Message;
            var fileSaveErrorDialog = new FileSaveErrorDialog(file, message);
            var action = await OpenSaveErrorDialogAsync(fileSaveErrorDialog, cancellation);
            if (action != null && !fileSaveErrorDialog.IsAborted && CanSaveEditor(textEditor, allowWhileClosing, allowWhileTabClosing))
            {
                NotepadsCore.FocusOnSelectedTextEditor();
            }
            return false;
        }
        finally { ReleaseAdmission(); }
    }

    private static Task<ContentDialogResult?> OpenSaveErrorDialogAsync(FileSaveErrorDialog dialog, CancellationToken cancellation) =>
        DialogManager.OpenDialogAsync(dialog, awaitPreviousDialog: false, cancellation);

    private bool CanSaveEditor(ITextEditor textEditor, bool allowWhileClosing, bool allowWhileTabClosing) =>
        !_viewClosed && textEditor != null && (!_isAppClosing || allowWhileClosing) &&
        (_closeDecisionCount == 0 || allowWhileClosing || allowWhileTabClosing) &&
        (allowWhileTabClosing || !_closingTextEditors.Contains(textEditor.Id)) && NotepadsCore.GetTab(textEditor) != null;

    private List<string> _deferredReplacementFailures;
    // Overlapping batches share the same status control and edit reports.
    // A cancelled picker can finish the batch before its edit reports failure.
    private sealed class SaveFailureGroup
    {
        internal int Active;
        internal string Message;
    }
    private SaveFailureGroup _saveFailures;

    void INotificationDelegate.PostSaveWarning(string message, int duration) => PostSaveFailure(message, duration);

    private void PostSaveFailure(string message, int duration = 3500, bool preserveCloseError = false, SaveFailureGroup group = null)
    {
        group ??= _saveFailures;
        // The status control replaces its content synchronously. Combine active
        // failures in either order without carrying text into a later batch.
        if (StatusNotification is { IsOpen: true, Content: string current } && current.Length != 0 &&
            (preserveCloseError || current == group?.Message))
        {
            message = string.Join(Environment.NewLine,
                current.Split(Environment.NewLine).Concat(message.Split(Environment.NewLine)).Distinct());
            duration = Math.Max(duration, 5000);
        }
        if (group != null) group.Message = message;
        NotificationCenter.Instance.PostNotification(message, duration);
    }

    private void ReportReplacementFailure(string message, SaveFailureGroup group)
    {
        if (_viewClosed) return;
        if (_isAppClosing || _closeDecisionCount != 0)
        {
            (_deferredReplacementFailures ??= []).Add(message);
            return;
        }
        PostSaveFailure(message, 5000, group: group);
    }

    private void FlushReplacementFailures()
    {
        if (_viewClosed || _isAppClosing || _closeDecisionCount != 0 || _deferredReplacementFailures is not { } failures) return;
        _deferredReplacementFailures = null;
        PostSaveFailure(string.Join(Environment.NewLine, failures), 5000, preserveCloseError: true);
    }

    partial void OnSaveBatchCaptured();

    private async Task<bool> SaveAllAsync(WorkspaceTab[] tabs)
    {
        var success = false;
        var complete = true;
        bool CanContinueBatch() => !_viewClosed && !_isAppClosing && _closeDecisionCount == 0;

        // An earlier tab's picker can hide the current editor before its turn.
        // Register existing edits now, without admitting file writes out of order.
        if (!CanContinueBatch()) return false;
        var group = _saveFailures ?? new SaveFailureGroup();
        void Report(string message) => ReportReplacementFailure(message, group);
        var replacements = new Dictionary<WorkspaceTab, BatchReplacement>();
        foreach (var tab in tabs)
        {
            // The caller just captured this roster. No await precedes this
            // pass, so only check the per-tab close gate here. SaveAsync
            // revalidates live membership when the tab's turn arrives.
            if (tab.ReadyEditor is TextEditor editor && !_closingTextEditors.Contains(editor.Id) &&
                editor.CaptureReplacementSaveBoundary() is { } current)
            {
                // A published edit may still own a follow-up Find. Its version
                // matters even though there is no longer a write to wait for.
                replacements.Add(tab, new(editor, editor.EditingFile, !editor.IsModified || editor.HasPendingReplacementUndo,
                    editor.PendingReplacement, current, editor.ObserveBatchReplacement(Report)));
            }
        }

        _saveFailures = group;
        group.Active++;
        try
        {
            OnSaveBatchCaptured();
            foreach (var tab in tabs)
            {
                if (!CanContinueBatch()) { complete = false; break; }
                var textEditor = await SessionController.EnsureLoadedAsync(tab);
                if (!CanContinueBatch()) { complete = false; break; }
                if (!NotepadsCore.ContainsTab(tab)) continue;
                if (textEditor == null)
                {
                    complete = false;
                    PostSaveFailure(_resourceLoader.GetString("WorkspaceTab_LoadFailed"));
                    continue;
                }
                replacements.TryGetValue(tab, out var batch);
                if (await SaveAsync(textEditor, saveAs: false, ignoreUnmodifiedDocument: true,
                    rebuildOpenRecentItems: false, batch: batch)) success = true;
                else complete = false;
            }

            if (success && !_viewClosed && !_isAppClosing)
                await BuildOpenRecentButtonSubItemsAsync();
        }
        finally
        {
            // A failed replacement does not invalidate existing dirty edits.
            // Save those edits, but don't present the combined operation as successful.
            List<string> failures = null;
            foreach (var batch in replacements.Values)
            {
                if (batch.Report is not { } report) continue;
                report.Batches--;
                if (report.FailureMessage is not { } message) continue;
                complete = false;
                if (report.Batches == 0 && !report.Reported && !_viewClosed)
                    (failures ??= []).Add(message);
            }
            try
            {
                if (failures != null) Report(string.Join(Environment.NewLine, failures));
            }
            finally
            {
                if (--group.Active == 0) _saveFailures = null;
            }
        }

        return complete;
    }

    private async Task RenameFileAsync(ITextEditor textEditor)
    {
        if (_viewClosed || _isAppClosing || textEditor == null) return;

        if (textEditor.FileModificationState == FileModificationState.RenamedMovedOrDeleted) return;

        if (textEditor.EditingFile != null && FileStorage.IsFileReadOnly(textEditor.EditingFile)) return;

        var expectedFile = textEditor.EditingFile;
        string newFileName = null;
        var fileRenameDialog = new FileRenameDialog(textEditor.DisplayTitle,
            fileExists: textEditor.EditingFile != null,
            confirmedAction: filename => { newFileName = filename; },
            allowUnchangedName: textEditor.UsesContentBasedTitle);

        var result = await DialogManager.OpenDialogAsync(fileRenameDialog, awaitPreviousDialog: false);
        if (result == null || fileRenameDialog.IsAborted || newFileName == null || _isAppClosing ||
            NotepadsCore.GetTab(textEditor) == null)
        {
            return;
        }

        try
        {
            await textEditor.RenameAsync(newFileName, expectedFile);
            if (NotepadsCore.GetTab(textEditor) == null) return;
            NotepadsCore.FocusOnSelectedTextEditor();
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("TextEditor_NotificationMsg_FileRenamed"), 1500);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (NotepadsCore.GetTab(textEditor) == null) { }
        catch (Exception ex)
        {
            if (NotepadsCore.GetTab(textEditor) == null) return;
            var errorMessage = ex.Message?.TrimEnd('\r', '\n');
            NotificationCenter.Instance.PostNotification(errorMessage, 3500);
        }
    }

    // Print layout copies and flows the whole text on the UI thread. V1's 1 MB
    // open limit used to cap it; 1 MiB is known to print acceptably.
    private const long PrintDocumentLengthLimit = 1024 * 1024;

    public async Task PrintAsync(ITextEditor textEditor)
    {
        if (_viewClosed || _isAppClosing || textEditor == null || NotepadsCore.GetTab(textEditor) == null) return;
        await PrintEditorsAsync([textEditor]);
    }

    public async Task PrintAllAsync(WorkspaceTab[] tabs)
    {
        if (tabs == null || tabs.Length == 0 || _viewClosed || _isAppClosing) return;
        var editors = new List<ITextEditor>();
        foreach (var tab in tabs)
        {
            var editor = await SessionController.EnsureLoadedAsync(tab);
            if (_viewClosed || _isAppClosing) return;
            if (!NotepadsCore.ContainsTab(tab)) continue;
            if (editor == null)
            {
                NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("WorkspaceTab_LoadFailed"), 3500);
                return;
            }
            editors.Add(editor);
        }
        await PrintEditorsAsync(editors.ToArray());
    }

    private async Task PrintEditorsAsync(ITextEditor[] textEditors)
    {
        if (textEditors == null || textEditors.Length == 0) return;

        try
        {
            var printable = Array.FindAll(textEditors, editor => editor.DocumentLength <= PrintDocumentLengthLimit);
            if (printable.Length != textEditors.Length)
            {
                NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("Print_NotificationMsg_DocumentTooLarge"), 2500);
                if (printable.Length == 0) return;
            }

            if (!PrintManager.IsSupported())
            {
                NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("Print_NotificationMsg_PrintNotSupported"), 1500);
                return;
            }
            if (PrintArgs.PreparePrintContent(printable))
                await PrintArgs.ShowPrintUIAsync();
        }
        catch (Exception error) { PrintArgs.ReportFailure(error); }
    }
}
