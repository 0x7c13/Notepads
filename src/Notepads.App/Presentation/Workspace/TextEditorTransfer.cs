// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents;
using Notepads.Features.Documents.Text;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Storage;
using Notepads.Features.Sessions.Transfer;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Threading;
using Notepads.Presentation.Controls.TextEditor;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Notepads.Presentation.Workspace;

internal enum WorkspaceDropKind { Ignore, StorageItems, Tab, Reject }

internal enum TextEditorTransferResult
{
    Cancelled,
    UnverifiedMove,
    Received,
}

/// <summary>Owns a captured recovery prefix until its receiving window acknowledges the move.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "CompleteAsync retires captured assets. Gate/CTS use no wait handles or timers and remain valid for late OS data-provider callbacks to observe completion.")]
internal sealed class TextEditorTransfer
{
    public const string DataFormat = "Notepads.DocumentTransfer.v6";
    private const string LegacyDataFormat = "Notepads.DocumentTransfer.v5";

    public const string PackageFamilyProperty = "NotepadsPackageFamily";
    public const string InstanceProperty = "NotepadsInstanceId";
    public const string TransferProperty = "NotepadsTransferId";

    private readonly WindowContext _context;
    private readonly RecoveryStamp _expectedStamp;
    private readonly DocumentRecoveryState _recovery;
    private readonly StorageFile _editingFile;
    private readonly string _fileName;
    private readonly string _filePath;
    private readonly Guid _nonce = Guid.NewGuid();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _cancellation = new();
    private string _serializedData;
    private TransferToken _token;
    private long _sourceRemovalRevision;
    private bool _completed;

    public TextEditorTransfer(ITextEditor editor, WindowContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Editor = editor ?? throw new ArgumentNullException(nameof(editor));
        if (editor is TextEditor { IsFileSaveActive: true })
            throw new InvalidOperationException("A document cannot be transferred while saving a file.");
        Id = Guid.NewGuid();
        _expectedStamp = context.Sessions.CurrentStamp;
        _recovery = editor.CaptureRecoveryState();
        _editingFile = editor.EditingFile;
        _fileName = _editingFile?.Name;
        _filePath = _editingFile?.Path;
    }

    public Guid Id { get; }

    public ITextEditor Editor { get; }

    public bool HasPublishedData => _serializedData != null;

    internal async Task<TransferToken> PrepareAsync(CancellationToken cancellation = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _cancellation.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            if (_completed) throw new InvalidOperationException("The transfer is already complete.");
            if (_serializedData == null)
            {
                await _recovery.Checkpoint.FlushAsync().AsCompletionTask(linked.Token);
                var descriptor = SessionDocumentStore.CaptureEditor(Editor.Id, _recovery, _fileName, _filePath);
                _recovery.PreserveForRecovery();
                _token = await TransferRecoveryStore.CreateSourceTransferAsync(Id, _context.InstanceId,
                    _nonce, descriptor, _editingFile, _expectedStamp, linked.Token, _context.Sessions.GetTransferFileGrant);
                _serializedData = JsonSerializer.Serialize(_token, SessionJsonContext.Default.TransferToken);
            }
            return _token.Clone();
        }
        finally { _gate.Release(); }
    }

    // A tab can also advertise a saved file. Never substitute that file
    // for a draft whose recovery data belongs to another version or channel.
    internal static WorkspaceDropKind ClassifyDrop(DataPackageView data)
    {
        if (data.Contains(DataFormat))
        {
            return data.Properties.TryGetValue(PackageFamilyProperty, out var family) &&
                string.Equals(family as string, Package.Current.Id.FamilyName, StringComparison.OrdinalIgnoreCase)
                ? WorkspaceDropKind.Tab : WorkspaceDropKind.Reject;
        }
        // Store V1 used custom properties alongside the saved file, without a transfer format.
        if (data.Contains(LegacyDataFormat) || data.Properties.ContainsKey("NotepadsTextEditorMetaData") ||
            data.Properties.ContainsKey(InstanceProperty) || data.Properties.ContainsKey(TransferProperty))
            return WorkspaceDropKind.Reject;
        return data.Contains(StandardDataFormats.StorageItems) ? WorkspaceDropKind.StorageItems : WorkspaceDropKind.Ignore;
    }

    public void Populate(DataPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        package.RequestedOperation = DataPackageOperation.Move;
        package.Properties.ApplicationName = _context.ApplicationName;
        package.Properties.Add(PackageFamilyProperty, Package.Current.Id.FamilyName);
        package.Properties.Add(InstanceProperty, _context.InstanceId.ToString());
        package.Properties.Add(TransferProperty, Id.ToString());
        // A v5 receiver would open a StorageItems fallback as a regular file,
        // losing sight of unsaved edits. The offer already carries a package-local grant.
        package.SetDataProvider(DataFormat, ProvideData);
    }

    private async void ProvideData(DataProviderRequest request)
    {
        var deferral = request.GetDeferral();
        try
        {
            await PrepareAsync();
            request.SetData(_serializedData);
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(TextEditorTransfer)}] Failed to prepare transfer [{Id}]: {ex}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>Do not discard edits or save-setting changes made after the captured revision.</summary>
    public bool IsSourceUnchanged(bool includeView = false)
    {
        using var current = Editor.CaptureRecoveryState();
        var metadata = current.MetaData;
        var captured = _recovery.MetaData;
        var unchanged = current.Checkpoint.CommittedSequence == _recovery.Checkpoint.CommittedSequence &&
            current.SavedSnapshot.Baseline.OwnerId == _recovery.SavedSnapshot.Baseline.OwnerId &&
            current.SavedSnapshot.Baseline.GenerationId == _recovery.SavedSnapshot.Baseline.GenerationId &&
            metadata.RequestedEncoding == captured.RequestedEncoding &&
            metadata.RequestedLineEnding == captured.RequestedLineEnding &&
            metadata.LanguageOverride == captured.LanguageOverride &&
            metadata.IndentationOverride == captured.IndentationOverride &&
            metadata.FileNamePlaceholder == captured.FileNamePlaceholder &&
            metadata.UseContentBasedTitle == captured.UseContentBasedTitle &&
            metadata.RequiresSaveAs == captured.RequiresSaveAs &&
            metadata.HasUnconfirmedFileSave == captured.HasUnconfirmedFileSave &&
            current.SavedSnapshot.FileVersion == _recovery.SavedSnapshot.FileVersion &&
            current.SavedSnapshot.LineEnding == _recovery.SavedSnapshot.LineEnding &&
            EncodingCatalog.Equals(current.SavedSnapshot.Encoding, _recovery.SavedSnapshot.Encoding) &&
            metadata.HasEditingFile == captured.HasEditingFile &&
            (Editor.EditingFile == null ? _editingFile == null :
                _editingFile != null && Editor.EditingFile.IsEqual(_editingFile)) &&
            Editor.EditingFile?.Name == _fileName && Editor.EditingFile?.Path == _filePath;
        if (includeView) unchanged &= metadata.WrapWord == captured.WrapWord &&
            metadata.RightToLeftReadingOrder == captured.RightToLeftReadingOrder && metadata.FontZoomFactor == captured.FontZoomFactor &&
            metadata.IsContentPreviewPanelOpened == captured.IsContentPreviewPanelOpened && metadata.IsInDiffPreviewMode == captured.IsInDiffPreviewMode &&
            metadata.FirstVisibleDocumentLine == captured.FirstVisibleDocumentLine && metadata.FirstVisibleSubLine == captured.FirstVisibleSubLine &&
            metadata.FirstVisibleRowOffset == captured.FirstVisibleRowOffset && metadata.ScrollViewerHorizontalOffset == captured.ScrollViewerHorizontalOffset;
        _sourceRemovalRevision = unchanged ? current.CaptureRevision : 0;
        return unchanged;
    }

    public Task<bool> HasReceiptAsync(CancellationToken cancellation = default) => _token == null ? Task.FromResult(false) :
        TransferRecoveryStore.HasReceiptAsync(_token, cancellation);

    public Task MarkSourceAcknowledgedAsync() => MarkSourceAcknowledgedAsync(CancellationToken.None);

    internal Task MarkSourceAcknowledgedAsync(CancellationToken cancellation) => _token == null ?
        Task.FromException(new InvalidOperationException("The source transfer has not been published.")) :
        TransferRecoveryStore.MarkSourceAcknowledgedAsync(_token, _sourceRemovalRevision, cancellation);

    public Task<bool> TryCommitSourceMoveAsync(Func<bool> canRemove, Action removeLogicalSource) =>
        Editor.TryCommitTransferAsync(() => canRemove() && IsSourceUnchanged(),
            MarkSourceAcknowledgedAsync, removeLogicalSource);

    public async Task CompleteAsync(TextEditorTransferResult result, Func<bool> sourceIsAlive,
        CancellationToken cancellation = default)
    {
        if (result != TextEditorTransferResult.Received) _cancellation.Cancel();
        await _gate.WaitAsync(cancellation);
        try
        {
            if (_completed) return;
            _completed = true;
            // A failed move from an already closed source leaves a recovery
            // root available instead of destroying the only remaining copy.
            if (_token != null && (result == TextEditorTransferResult.Received ||
                result == TextEditorTransferResult.Cancelled && sourceIsAlive()))
            {
                await TransferRecoveryStore.DeleteSourceTransferAsync(_token, cancellation);
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(TextEditorTransfer)}] Failed to retire transfer [{Id}]: {ex}");
        }
        finally
        {
            try { if (_completed) await _recovery.DisposeAsync(); }
            catch (Exception ex) { LoggingService.LogException(ex); }
            finally { _gate.Release(); }
        }
    }
}
