// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.IO;
using Notepads.Features.Documents.Operations;
using Notepads.Features.Documents.Storage;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Storage;
using Notepads.Infrastructure.Threading;
using Notepads.Presentation.Workspace;
using Windows.Storage;
using Windows.UI.Xaml;
using WinUIEditor;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditor
{
    public DocumentSnapshot LastSavedSnapshot { get; private set; }

    public Guid DocumentOwnerId { get; set; }

    public LineEnding? RequestedLineEnding { get; private set; }

    private Encoding _requestedEncoding;
    private bool _requiresSaveAs;
    private enum BoundFileState { Current, Changed, Unconfirmed, Superseded }
    private BoundFileState _boundFileState;
    private bool HasUnconfirmedFileSave => _boundFileState is BoundFileState.Unconfirmed or BoundFileState.Superseded;
    private bool HasFileConflict => _boundFileState is BoundFileState.Changed or BoundFileState.Superseded;
    private long _publishedContentVersion = -1;

    public Encoding RequestedEncoding => _requestedEncoding == null ? null : (Encoding)_requestedEncoding.Clone();

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "Dispose calls BeginShutdown with the coordinator's Dispose delegate, then DisposalCompletion waits for every operation to unwind.")]
    private readonly DocumentOperationCoordinator _documentOperations = new();

    private DocumentBaseline _recoveryBaseline;
    private DocumentJournal _documentJournal;
    private Task _journalShutdown = Task.CompletedTask;
    private Exception _journalShutdownFailure;
    private readonly TaskCompletionSource<object> _disposalCompletion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _recoveryTransition;
    private bool _transferCommitInProgress;

    public ulong DocumentSequence => TextEditorCore.DocumentSequence;

    public Task DisposalCompletion => _disposalCompletion.Task;

    public async Task WaitForDocumentOperationsAsync()
    {
        await _documentOperations.CancelObservationsAndWaitAsync();
        await _documentOperations.WaitForIdleAsync();
        await RefreshModificationStateAsync();
    }

    public async Task<bool> TryCommitTransferAsync(Func<bool> sourceUnchanged,
        Func<Task> commitRemovalIntent, Action removeLogicalSource)
    {
        ArgumentNullException.ThrowIfNull(sourceUnchanged);
        ArgumentNullException.ThrowIfNull(commitRemovalIntent);
        ArgumentNullException.ThrowIfNull(removeLogicalSource);

        // A replacement may start after drag capture. Keep the source just
        // as for a changed document, before queue entry can cancel the edit.
        if (HasPendingReplacement) return false;
        var committed = false;
        await RunDocumentOperationAsync(async cancellation =>
        {
            if (HasPendingReplacement) return;
            var inputDisable = TextEditorCore.AcquireInputDisable();
            try
            {
                using var reader = TextEditorCore.AcquireDocumentReader();
                cancellation.ThrowIfCancellationRequested();
                if (!sourceUnchanged()) return;
                _transferCommitInProgress = true;
                await commitRemovalIntent();
                // The durable intent and logical removal describe one move.
                // Cancellation after this commit cannot retain the old tab.
                removeLogicalSource();
                committed = true;
            }
            finally
            {
                _transferCommitInProgress = false;
                inputDisable.Dispose();
            }
        });
        return committed;
    }

    partial void OnReadingRenamedLocation();

    public Task RenameAsync(string newFileName, StorageFile expectedFile)
    {
        // Recheck the binding after the dialog. A storage rename must not
        // interrupt an admitted edit or its Save. A draft title is metadata
        // only and may queue behind the edit without canceling its search.
        if ((expectedFile != null || EditingFile != null) && ReplacementBusy())
            return Task.FromCanceled(new CancellationToken(canceled: true));
        if (!TextEditorCore.HasUnsettledReplacement) CancelSearch();
        return _documentOperations.RunAsync(async cancellation =>
        {
            var file = EditingFile;
            if (!await DocumentSaveTarget.IsSameFileAsync(file, expectedFile, cancellation))
                throw new InvalidOperationException("The document's file changed before it could be renamed.");
            cancellation.ThrowIfCancellationRequested();
            if (file == null)
            {
                _fileNamePlaceholder = newFileName;
                _useContentBasedTitle = false;
            }
            else
            {
                var pending = _pendingFileSave;
                bool renamesPending = pending is { WasBound: true } &&
                    await DocumentSaveTarget.IsSameFileAsync(file, pending.Result.File, cancellation);
                var observedPending = renamesPending && await pending.Result.ObserveLocationAsync();
                if (HasUnconfirmedFileSave && !observedPending)
                    throw new InvalidOperationException(_resourceLoader.GetString("FileSaveErrorDialog_Unverified"));
                if (observedPending)
                {
                    // Observing a provider move consumes its receipt's old location.
                    // Publish it even if the user's subsequent rename fails.
                    await RefreshProviderRenameAsync(pending.Result);
                    file = EditingFile;
                }
                var source = await DocumentSaveTarget.ResolveAsync(file, cancellation);
                var expected = renamesPending ? pending.Result.TargetPath : LastSavedSnapshot.FileVersion.TargetPath;
                if (DocumentSaveTarget.RequiresLocationConfirmation(expected, source.FinalPath) &&
                    !(renamesPending && pending.Result.UpdateStatus == Windows.Storage.Provider.FileUpdateStatus.CompleteAndRenamed))
                    throw new InvalidOperationException(_resourceLoader.GetString("FileSaveErrorDialog_Unverified"));
                await DocumentSaveTarget.RequireLocationAsync(expected, source.FinalPath);
                using var route = await Task.Run(() => DocumentSaveTarget.Pin(file, source.FinalPath, renamingEntry: true), cancellation);
                cancellation.ThrowIfCancellationRequested();
                await FileStorage.RenameAsync(file, newFileName, cancellation);
                // The name has already changed. Losing access to its metadata must still publish
                // the new grant and title; an unknown location requires explicit confirmation on the next save.
                string renamedTarget = null;
                try
                {
                    OnReadingRenamedLocation();
                    renamedTarget = (await DocumentSaveTarget.ResolveAsync(file, CancellationToken.None)).FinalPath;
                }
                catch (DocumentSaveException ex) { LoggingService.LogException(ex); }
                if (_disposed) return;
                UpdateSavedTargetPath(renamedTarget);
                if (renamesPending)
                {
                    if (DocumentSaveTarget.RequiresLocationConfirmation(renamedTarget, source.FinalPath))
                        ClearPendingFileSave();
                    else
                    {
                        pending.Result.FollowRename(file, renamedTarget);
                        _pendingFileSave = pending with { Target = null };
                    }
                }
            }
            // Once storage commits, closing cannot undo a successful rename.
            // Publication and its UI events belong only to a live editor.
            if (_disposed) return;
            UpdateDocumentInfo();
            FileRenamed?.Invoke(this, EventArgs.Empty);
        });
    }

    public void InitEmpty(Encoding encoding, LineEnding lineEnding, StorageFile file = null)
    {
        if (!TextEditorCore.IsDocumentEmpty || LastSavedSnapshot != null)
            throw new InvalidOperationException("Only a new editor can be initialized synchronously.");
        using var baseline = DocumentBaseline.CreateEmpty(DocumentOwnerId);
        AdoptSnapshot(new DocumentSnapshot(baseline, encoding, lineEnding), file, isModified: false);
    }

    private void AdoptSnapshot(DocumentSnapshot snapshot, StorageFile file, bool isModified, bool preserveUnconfirmedSave = false)
    {
        var previous = LastSavedSnapshot;
        LastSavedSnapshot = snapshot;
        if (!preserveUnconfirmedSave)
        {
            ClearPendingFileSave();
            _boundFileState = BoundFileState.Current;
        }
        previous?.Dispose();
        EditingFile = file;
        // Reverting changes the buffer while keeping the existing disk observation.
        if (!preserveUnconfirmedSave)
        {
            if (file != null && !snapshot.FileVersion.IsVerified)
                FileModificationState = FileModificationState.Unverified;
            else if (FileModificationState == FileModificationState.Unverified)
                FileModificationState = FileModificationState.Untouched;
        }
        // Reverting saved bytes does not recover access to a missing file.
        _requiresSaveAs = file == null && _requiresSaveAs;
        _requestedEncoding = null;
        RequestedLineEnding = null;
        _publishedContentVersion = -1;
        if (isModified) TextEditorCore.MarkModified();
        else TextEditorCore.MarkSaved();
        _loaded = true;
        RefreshModificationState();
    }

    public Task InitAsync(DocumentSnapshot snapshot, StorageFile file, bool isModified = false)
    {
        if (_documentJournal != null) throw new InvalidOperationException("Use reload to replace an initialized document.");
        return RunDocumentOperationAsync(cancellation =>
            LoadAndInitializeAsync(snapshot, file, isModified, cancellation));
    }

    public Task InitializeNewAsync() => RunDocumentOperationAsync(cancellation =>
        InitializeRecoveryJournalAsync(LastSavedSnapshot.Baseline, cancellation));

    private async Task InitializeRecoveryJournalAsync(DocumentBaseline baseline, CancellationToken cancellationToken)
    {
        if (_documentJournal != null)
            throw new InvalidOperationException("The document recovery journal is already initialized.");
        var retained = baseline.Retain();
        DocumentJournal journal = null;
        var adopted = false;
        try
        {
            journal = await DocumentJournal.CreateAsync(DocumentOwnerId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            TextEditorCore.StartJournal(journal);
            _recoveryBaseline?.Dispose();
            _recoveryBaseline = retained;
            _documentJournal = journal;
            adopted = true;
        }
        finally
        {
            if (!adopted)
            {
                retained.Dispose();
                journal?.Dispose();
            }
        }
    }

    private async Task CompleteDisposalAsync(Exception startupFailure)
    {
        try
        {
            await Task.WhenAll(_documentOperations.Completion, _fileStatusCheckerCompletion, _contentComparisonCompletion, _previewShutdown);
            // An operation may have attached or stopped a candidate while cancellation
            // unwound. Drain every native writer, even when no managed journal is attached.
            _journalShutdown = TextEditorCore.StopJournalAsync();
            await _journalShutdown;
            if (_journalShutdownFailure != null)
                throw new InvalidOperationException("A native recovery journal failed to shut down.", _journalShutdownFailure);
            if (startupFailure != null)
                throw new InvalidOperationException("Editor disposal could not complete.", startupFailure);

            TextEditorCore.Dispose();
            if (_documentJournal != null)
            {
                await _documentJournal.DisposeAsync();
                _documentJournal = null;
            }
            _recoveryBaseline?.Dispose();
            _recoveryBaseline = null;
            ClearPendingFileSave();
            LastSavedSnapshot?.Dispose();
            LastSavedSnapshot = null;
            _fileStatusSemaphoreSlim.Dispose();
            _disposalCompletion.TrySetResult(null);
        }
        catch (Exception failure)
        {
            // Keep the leases and fault the public completion. The workspace writer
            // cannot be released while native shutdown or owned cleanup is uncertain.
            _disposalCompletion.TrySetException(failure);
        }
    }

    private async Task ReleaseJournalAsync(TextEditorCore core, DocumentJournal journal)
    {
        try { await core.StopJournalAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            // A failed shutdown cannot prove that the writer released its
            // file. Keep it for conservative recovery cleanup after restart.
            journal.PreserveForRecovery();
            _journalShutdownFailure ??= ex;
            throw;
        }
        await journal.DisposeAsync().ConfigureAwait(false);
    }

    public DocumentRecoveryState CaptureRecoveryState()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TextEditor));
        if (!_loaded || _recoveryTransition || _transferCommitInProgress || _documentJournal == null)
            throw new InvalidOperationException("The document is still preparing its recovery state.");
        using var checkpoint = TextEditorCore.AcquireJournalCheckpoint();
        return new DocumentRecoveryState(LastSavedSnapshot, _recoveryBaseline, _documentJournal,
            checkpoint, GetTextEditorStateMetaData(), IsTextModified,
            checked((long)checkpoint.CommittedDocumentByteLength));
    }

    private async Task LoadAndInitializeAsync(DocumentSnapshot snapshot, StorageFile file, bool isModified,
        CancellationToken cancellationToken, DocumentMetadata metadata = null,
        DocumentBaseline pendingBaseline = null, bool preserveUndo = false, bool preserveUnconfirmedSave = false)
    {
        var prepared = snapshot.Retain();
        var adopted = false;
        try
        {
            using var content = (pendingBaseline ?? prepared.Baseline).Retain();
            var wasLoaded = _loaded;
            IDisposable inputDisable = null;
            _loaded = false;
            try
            {
                inputDisable = TextEditorCore.AcquireInputDisable();
                var sequence = TextEditorCore.DocumentSequence;
                await TextEditorCore.LoadBaselineAsync(content, preserveUndo, cancellationToken);
                if (_disposed) return;
                var loadedVersion = TextEditorCore.ContentVersion;
                // An undoable load that inserts text commits exactly one journal operation. If no
                // other operation committed meanwhile, the document is this baseline at that sequence.
                var loadedSequence = TextEditorCore.DocumentSequence;
                var rebaseRecovery = preserveUndo && content.ByteLength > 0 && loadedSequence == sequence + 1;
                if (!preserveUndo)
                    await InitializeRecoveryJournalAsync(content, cancellationToken);
                if (_disposed) return;
                var contentModified = metadata == null ? isModified : metadata.IsModified &&
                    (content.ByteLength != prepared.Baseline.ByteLength || content.Sha256 != prepared.Baseline.Sha256);
                adopted = true;
                AdoptSnapshot(prepared, file, contentModified, preserveUnconfirmedSave);
                if (content.ByteLength == prepared.Baseline.ByteLength && content.Sha256 == prepared.Baseline.Sha256)
                    _publishedContentVersion = loadedVersion;
                if (metadata != null) ResetEditorState(metadata);
                // Drop the whole-document replacement from the journal. Files over the
                // compaction budget would otherwise keep it until the next explicit save.
                if (rebaseRecovery) await TryRotateRecoveryJournalAsync(content, loadedSequence);
            }
            catch
            {
                if (!_disposed)
                {
                    _loaded = wasLoaded;
                    // A pending equality check may have retired while loading.
                    // Failure keeps the old document, so resume its dirty check.
                    RefreshModificationState();
                }
                throw;
            }
            finally
            {
                inputDisable?.Dispose();
            }
            if (!_disposed && !cancellationToken.IsCancellationRequested && metadata != null && TextEditorCore.IsInputEnabled)
                SetMarkdownPreviewOpen(metadata.IsContentPreviewPanelOpened, restoreViewport: true);
        }
        finally { if (!adopted) prepared.Dispose(); }
    }

    public Task ReloadFromEditingFileAsync(Encoding encoding = null,
        DocumentDecodingMode decodingMode = DocumentDecodingMode.ConfiguredDefault)
    {
        return RunDocumentOperationAsync(cancellation => ReloadFromEditingFileCoreAsync(encoding, decodingMode, cancellation));
    }

    private async Task ReloadFromEditingFileCoreAsync(Encoding encoding, DocumentDecodingMode decodingMode,
        CancellationToken cancellation)
    {
        var file = EditingFile;
        if (file == null) return;
        var version = TextEditorCore.ContentVersion;
        var inputDisable = TextEditorCore.AcquireInputDisable();
        try
        {
            var options = new DocumentLoadOptions(encoding, ApplicationPreferences.EditorDefaultDecoding, decodingMode);
            using (var snapshot = await DocumentTextPipeline.DecodeFileAsync(file, options,
                DocumentOwnerId, cancellationToken: cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                if (version != TextEditorCore.ContentVersion)
                    throw new InvalidOperationException("The document changed while its file was being reloaded.");
                await LoadAndInitializeAsync(snapshot, file, false, cancellation, preserveUndo: true);
            }
            if (_disposed) return;
            _boundFileState = BoundFileState.Current;
            FileModificationState = LastSavedSnapshot.FileVersion.IsVerified ? FileModificationState.Untouched : FileModificationState.Unverified;
            LineEndingChanged?.Invoke(this, EventArgs.Empty);
            EncodingChanged?.Invoke(this, EventArgs.Empty);
            StartCheckingFileStatusPeriodically();
            CloseSideBySideDiffViewer();
            HideGoToControl();
            FileReloaded?.Invoke(this, EventArgs.Empty);
            AnalyticsService.TrackEvent(encoding == null ? "OnFileReloaded" : "OnFileReopenedWithEncoding");
        }
        finally
        {
            inputDisable.Dispose();
        }
    }

    public void ResetEditorState(DocumentMetadata metadata)
    {
        _useContentBasedTitle = EditingFile == null &&
            (metadata.UseContentBasedTitle ?? (!metadata.HasEditingFile && IsDefaultUntitledName(FileNamePlaceholder)));
        RefreshDisplayTitle();
        RestoreLanguageOverride(metadata.LanguageOverride);
        RestoreIndentationOverride(metadata.IndentationOverride);
        RefreshDocumentLanguage();
        _requiresSaveAs = EditingFile == null && (metadata.RequiresSaveAs || metadata.HasEditingFile);
        _boundFileState = metadata.HasUnconfirmedFileSave ? BoundFileState.Unconfirmed : BoundFileState.Current;
        if (HasUnconfirmedFileSave && EditingFile != null) FileModificationState = FileModificationState.Unverified;
        if (!string.IsNullOrEmpty(metadata.RequestedEncoding))
        {
            TryChangeEncoding(EncodingCatalog.GetEncodingByName(metadata.RequestedEncoding));
        }

        if (!string.IsNullOrEmpty(metadata.RequestedLineEnding))
        {
            TryChangeLineEnding(LineEndingUtility.GetLineEndingByName(metadata.RequestedLineEnding));
        }

        TextEditorCore.RightToLeftReadingOrder = metadata.RightToLeftReadingOrder;
        TextEditorCore.TextWrapping = metadata.WrapWord ? TextWrapping.Wrap : TextWrapping.NoWrap;
        TextEditorCore.FontSize = metadata.FontZoomFactor * ApplicationPreferences.EditorFontSize;
        TextEditorCore.RestoreTextSelectionPosition(metadata.SelectionStartPosition, metadata.SelectionEndPosition);
        TextEditorCore.SetScrollViewerInitPosition(metadata.ScrollViewerHorizontalOffset, metadata.ScrollViewerVerticalOffset,
            metadata.FirstVisibleDocumentLine, metadata.FirstVisibleSubLine, rowOffset: metadata.FirstVisibleRowOffset);
        TextEditorCore.ClearUndoQueue();
        RefreshModificationState();
        if (TextEditorCore.IsInputEnabled) SetMarkdownPreviewOpen(metadata.IsContentPreviewPanelOpened, restoreViewport: true);
    }

    public Task RestoreAsync(DocumentSnapshot snapshot, StorageFile file, DocumentMetadata metadata,
        DocumentBaseline pendingBaseline = null)
    {
        return RunDocumentOperationAsync(cancellation =>
            LoadAndInitializeAsync(snapshot, file, metadata.IsModified, cancellation, metadata, pendingBaseline));
    }

    public Task RestoreV2Async(DocumentSnapshot savedSnapshot, DocumentBaseline recoveryBaseline,
        DocumentJournal journal, EditorJournalCheckpoint checkpoint, StorageFile file,
        DocumentMetadata metadata, bool textDirty)
    {
        return RunDocumentOperationAsync(async cancellation =>
        {
            if (_documentJournal != null)
                throw new InvalidOperationException("Recovery requires a new editor.");
            using var capture = new DocumentRecoveryState(savedSnapshot, recoveryBaseline, journal,
                checkpoint, metadata, textDirty, checked((long)checkpoint.CommittedDocumentByteLength));
            DocumentSnapshot saved = null;
            DocumentBaseline recovery = null;
            DocumentJournal candidateJournal = null;
            IDisposable inputDisable = null;
            var adopted = false;
            var wasLoaded = _loaded;
            try
            {
                saved = capture.SavedSnapshot.Retain();
                recovery = capture.RecoveryBaseline.Retain();
                _loaded = false;
                inputDisable = TextEditorCore.AcquireInputDisable();
                candidateJournal = await DocumentJournal.CreateAsync(DocumentOwnerId, cancellation);
                await TextEditorCore.RestoreBaselineAsync(recovery, capture.Checkpoint, cancellation);
                if (_disposed) return;
                await TextEditorCore.StartJournalFromCheckpointAsync(candidateJournal, capture.Checkpoint, cancellation);
                if (_disposed)
                {
                    await ReleaseJournalAsync(TextEditorCore, candidateJournal);
                    candidateJournal = null;
                    return;
                }
                _recoveryBaseline = recovery;
                _documentJournal = candidateJournal;
                adopted = true;
                AdoptSnapshot(saved, file, textDirty);
                ResetEditorState(capture.MetaData);
            }
            catch
            {
                // Rejected admission never replaced the old document. Later
                // recovery failures retain their existing unready policy.
                if (inputDisable == null && !_disposed) _loaded = wasLoaded;
                throw;
            }
            finally
            {
                try
                {
                    if (!adopted)
                    {
                        try { saved?.Dispose(); }
                        finally
                        {
                            try { recovery?.Dispose(); }
                            finally { candidateJournal?.Dispose(); }
                        }
                    }
                }
                finally { inputDisable?.Dispose(); }
            }
            if (!_disposed && !cancellation.IsCancellationRequested && TextEditorCore.IsInputEnabled)
                SetMarkdownPreviewOpen(capture.MetaData.IsContentPreviewPanelOpened, restoreViewport: true);
        });
    }

    private async Task TryRotateRecoveryJournalAsync(DocumentBaseline savedBaseline, ulong sequence)
    {
        if (_disposed || TextEditorCore.DocumentSequence != sequence) return;
        var version = TextEditorCore.ContentVersion;
        var baseline = savedBaseline.Retain();
        DocumentJournal candidate = null;
        var adopted = false;
        _recoveryTransition = true;
        try
        {
            candidate = await DocumentJournal.CreateAsync(DocumentOwnerId);
            if (_disposed || TextEditorCore.ContentVersion != version) return;
            await TextEditorCore.RotateJournalAsync(candidate, sequence, CancellationToken.None);
            if (_disposed)
            {
                await ReleaseJournalAsync(TextEditorCore, candidate);
                candidate = null;
                return;
            }
            var previousJournal = _documentJournal;
            var previousBaseline = _recoveryBaseline;
            _documentJournal = candidate;
            _recoveryBaseline = baseline;
            adopted = true;
            previousJournal.Dispose();
            previousBaseline.Dispose();
        }
        catch (Exception ex)
        {
            // The existing journal still protects the current text. Checkpoint
            // maintenance cannot turn a committed save or load into failure.
            LoggingService.LogError($"[{nameof(TextEditor)}] Recovery checkpoint rotation deferred: {ex.Message}");
        }
        finally
        {
            _recoveryTransition = false;
            if (!adopted)
            {
                candidate?.Dispose();
                baseline.Dispose();
            }
        }
    }

    /// <summary>
    /// Rebase a journal whose writer failed (for example, the disk filled) on the current text.
    /// If the disk is still full this fails again, and the next session capture reports it.
    /// </summary>
    public Task RepairRecoveryJournalAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !TextEditorCore.IsJournalFaulted) return Task.CompletedTask;
        return _documentOperations.RunAsync(async cancellation =>
        {
            if (_disposed || !_loaded || _documentJournal == null || _recoveryTransition || !TextEditorCore.IsJournalFaulted) return;
            using var revision = await CaptureSaveRevisionAsync(cancellation);
            if (!_disposed && revision.Version == TextEditorCore.ContentVersion)
                await TryRotateRecoveryJournalAsync(revision.Baseline, revision.Sequence);
        }, cancellationToken);
    }

    private const ulong MaximumReplayBytes = 128UL * 1024 * 1024;

    private async Task<DocumentBaseline> CreateCheckpointBaselineAsync(DocumentBaseline baseline,
        EditorJournalCheckpoint checkpoint, CancellationToken cancellation)
    {
        using var input = await baseline.OpenReadStreamAsync(cancellation);
        // WriteBaselineAsync flushes and validates the captured prefix before replay.
        return await DocumentBaseline.CreateAsync(output => checkpoint.WriteBaselineAsync(input.AsInputStream(),
            (ulong)baseline.ByteLength, output.AsOutputStream(), MaximumReplayBytes).AsCompletionTask(cancellation),
            DocumentOwnerId, cancellation);
    }

    public Task MaintainRecoveryAsync(CancellationToken cancellationToken = default)
    {
        return _documentOperations.RunAsync(async cancellation =>
        {
            if (_disposed || !_loaded || _documentJournal == null || _recoveryTransition) return;
            using var recovery = CaptureRecoveryState();
            // Recovery remains valid when the candidate would exceed our
            // native memory budget. Explicit saves rotate every size.
            if (!DocumentJournal.ShouldCompact(recovery.Checkpoint.CommittedByteLength,
                    recovery.Checkpoint.CommittedDocumentByteLength) ||
                recovery.Checkpoint.CommittedDocumentByteLength > MaximumReplayBytes ||
                checked((ulong)recovery.RecoveryBaseline.ByteLength) > MaximumReplayBytes)
            {
                return;
            }

            using var baseline = await CreateCheckpointBaselineAsync(recovery.RecoveryBaseline, recovery.Checkpoint, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (_disposed || TextEditorCore.DocumentSequence != recovery.Checkpoint.CommittedSequence) return;
            // Reconstruction runs off the UI thread while editing
            // continues. Rotation checks this sequence again at its
            // publication boundary and keeps the old journal on a race.
            await TryRotateRecoveryJournalAsync(baseline, recovery.Checkpoint.CommittedSequence);
        }, cancellationToken);
    }

    public Task RevertAllChangesAsync()
    {
        return RunDocumentOperationAsync(async cancellation =>
        {
            CloseSideBySideDiffViewer();
            await LoadAndInitializeAsync(LastSavedSnapshot, EditingFile, false, cancellation, preserveUndo: true, preserveUnconfirmedSave: true);
            if (_disposed) return;
            LineEndingChanged?.Invoke(this, EventArgs.Empty);
            EncodingChanged?.Invoke(this, EventArgs.Empty);
            ChangeReverted?.Invoke(this, EventArgs.Empty);
        });
    }

    public bool TryChangeEncoding(Encoding encoding)
    {
        if (_transferCommitInProgress || _windowMoveActive || encoding == null) return false;

        if (!EncodingCatalog.Equals(LastSavedSnapshot.Encoding, encoding))
        {
            _requestedEncoding = (Encoding)encoding.Clone();
            IsModified = true;
            EncodingChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (_requestedEncoding != null && EncodingCatalog.Equals(LastSavedSnapshot.Encoding, encoding))
        {
            _requestedEncoding = null;
            RefreshModificationState();
            EncodingChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        return false;
    }

    public bool TryChangeLineEnding(LineEnding lineEnding)
    {
        if (_transferCommitInProgress || _windowMoveActive) return false;

        if (LastSavedSnapshot.LineEnding != lineEnding)
        {
            RequestedLineEnding = lineEnding;
            IsModified = true;
            LineEndingChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (RequestedLineEnding != null && LastSavedSnapshot.LineEnding == lineEnding)
        {
            RequestedLineEnding = null;
            RefreshModificationState();
            LineEndingChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        return false;
    }

    public LineEnding GetLineEnding()
    {
        return RequestedLineEnding ?? LastSavedSnapshot.LineEnding;
    }

    public Encoding GetEncoding()
    {
        return _requestedEncoding == null ? LastSavedSnapshot.Encoding : (Encoding)_requestedEncoding.Clone();
    }
}
