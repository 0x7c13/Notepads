// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Controls.DiffViewer;
using Notepads.Presentation.Workspace;
using Windows.UI.Xaml;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditor
{
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "The document coordinator owns preparing generations; CloseSideBySideDiffViewer disposes ready generations, including shutdown.")]
    private DiffGeneration _diffGeneration;

    private bool IsDiffPresentationReady => Mode == TextEditorMode.DiffPreview &&
        _diffGeneration is { Preparing: false } generation &&
        ReferenceEquals(DiffPresenter.Content, generation.Viewer);

    private sealed partial class DiffGeneration : IDisposable
    {
        public CancellationTokenSource Cancellation { get; }
        public SideBySideDiffViewer Viewer { get; }
        public bool Preparing { get; set; } = true;
        public IDisposable InputDisable { get; }
        public int? SourceDocumentLine { get; }
        public int SourceSubLine { get; }
        public double SourceHorizontalOffset { get; }
        public double SourceVerticalOffset { get; }
        public double SourceRowOffset { get; }
        public DiffGeneration(TextEditorCore source, CancellationToken lifetime)
        {
            // Diff zoom changes the hidden source's metrics. Retain the same
            // document anchor and leading-edge DIPs used by session restoration,
            // rather than display rows and physical pixels from the old layout.
            source.GetViewportAnchor(out var line, out var subLine);
            source.GetScrollViewerPosition(out var horizontal, out var vertical);
            SourceDocumentLine = line;
            SourceSubLine = subLine;
            SourceHorizontalOffset = horizontal;
            SourceVerticalOffset = vertical;
            SourceRowOffset = source.FirstVisibleRowOffset;
            IDisposable inputDisable = null;
            CancellationTokenSource cancellation = null;
            SideBySideDiffViewer viewer = null;
            try
            {
                // Reject input admission before constructing either globally
                // subscribed diff core. Own every completed construction until
                // the generation can be published by its caller.
                InputDisable = inputDisable = source.AcquireInputDisable();
                Cancellation = cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                Viewer = viewer = new SideBySideDiffViewer();
                AfterViewerCreated(viewer);
            }
            catch
            {
                try { viewer?.Dispose(); }
                finally
                {
                    try { cancellation?.Dispose(); }
                    finally { inputDisable?.Dispose(); }
                }
                throw;
            }
        }
        static partial void AfterViewerCreated(SideBySideDiffViewer viewer);

        public void Dispose()
        {
            try { Viewer.Dispose(); }
            finally
            {
                try { InputDisable.Dispose(); }
                finally { Cancellation.Dispose(); }
            }
        }
    }

    public Task OpenSideBySideDiffViewerAsync() => OpenSideBySideDiffViewerAsync(requireSourceAdmission: false);

    private async Task OpenSideBySideDiffViewerAsync(bool requireSourceAdmission)
    {
        if (_disposed || _windowMoveActive || (requireSourceAdmission && !CanExecuteSourceCommand)) return;
        // Preview uses the document queue, which cancels searches on entry.
        // Leave an admitted replacement and any save waiting for it intact.
        if (ReplacementBusy()) return;
        try { await PrepareDiffPreviewAsync(requireSourceAdmission); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (ObjectDisposedException) when (_disposed) { }
        catch (Exception exception)
        {
            LoggingService.LogException(exception);
            if (!_disposed) NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("DiffViewer_Unavailable"), 5000);
        }
    }

    private Task PrepareDiffPreviewAsync(bool requireSourceAdmission) => RunDocumentOperationAsync(async cancellation =>
    {
        if (_disposed || _windowMoveActive || _diffGeneration != null || LastSavedSnapshot == null ||
            (requireSourceAdmission && !CanExecuteSourceCommand)) return;
        // A replacement can be admitted behind this queued preview. Its input
        // fence would cancel that edit before a waiting save reaches the queue.
        if (TextEditorCore.HasPendingReplacement) return;
        if (!TextEditorCore.IsDocumentModified)
        {
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("DiffViewer_NoChanges"), 2500);
            return;
        }
        var preview = _markdownPreview;
        using var baseline = LastSavedSnapshot.Baseline.Retain();
        var generation = new DiffGeneration(TextEditorCore, cancellation);
        _diffGeneration = generation;
        var published = false;
        try
        {
            if (preview != null) preview.IsExtensionEnabled = false;
            generation.Viewer.OwnerCommandAdmission = () => CanExecuteDiffCommand && ReferenceEquals(_diffGeneration, generation);
            generation.Viewer.CloseRequested += DiffViewer_CloseRequested;
            generation.Viewer.ZoomChanged += DiffViewer_ZoomChanged;
            var prepared = await generation.Viewer.PrepareAsync(baseline, TextEditorCore,
                DocumentLanguage, EditingFileName ?? FileNamePlaceholder, generation.Cancellation.Token);
            if (!prepared)
            {
                if (!_disposed && !generation.Cancellation.IsCancellationRequested)
                    NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("DiffViewer_Unavailable"), 5000);
                return;
            }
            generation.Cancellation.Token.ThrowIfCancellationRequested();
            if (_disposed || !ReferenceEquals(_diffGeneration, generation)) return;
            if (!generation.Viewer.HasChanges)
            {
                NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("DiffViewer_NoChanges"), 2500);
                return;
            }
            if (_isContentPreviewPanelOpened) CloseSplitView();
            else _markdownReopenCache?.Evict(this);
            DiffPresenter.Content = generation.Viewer;
            EditorRowDefinition.Height = new GridLength(0);
            SideBySideDiffViewRowDefinition.Height = new GridLength(1, GridUnitType.Star);
            generation.Preparing = false;
            Mode = TextEditorMode.DiffPreview;
            ApplyFindAllHeight();
            published = true;
            // Publishing retains the source fence, so no release event can
            // replay a Loaded admission or resume current-view polling for us.
            QueueInputPresentation();
            generation.Viewer.FocusEditor();
        }
        catch (OperationCanceledException) when (generation.Cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            LoggingService.LogException(exception);
            if (!_disposed) NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("DiffViewer_Unavailable"), 5000);
        }
        finally
        {
            if (!published)
            {
                if (ReferenceEquals(_diffGeneration, generation)) CloseSideBySideDiffViewer();
                generation.Preparing = false;
                QueueInputPresentation();
                generation.Dispose();
                if (!_disposed)
                {
                    RestoreDiffSourceViewport(generation);
                    if (preview != null && ReferenceEquals(preview, _markdownPreview))
                        preview.IsExtensionEnabled = true;
                }
            }
        }
    });

    public void CloseSideBySideDiffViewer()
    {
        if (_windowMoveActive && !_disposed) return; // Shutdown still owns disposal.
        var generation = _diffGeneration;
        if (generation == null) return;
        _diffGeneration = null;
        generation.Cancellation.Cancel();
        generation.Viewer.CloseRequested -= DiffViewer_CloseRequested;
        generation.Viewer.ZoomChanged -= DiffViewer_ZoomChanged;
        DiffPresenter.Content = null;
        SideBySideDiffViewRowDefinition.Height = new GridLength(0);
        EditorRowDefinition.Height = new GridLength(1, GridUnitType.Star);
        Mode = TextEditorMode.Editing;
        ApplyFindAllHeight();
        // A nested source owner can outlive this generation; reconcile the
        // visible mode even when retiring the diff produces no native DP edge.
        QueueInputPresentation();
        if (generation.Preparing) return; // Its coordinator operation drains and disposes it.
        generation.Dispose();
        if (!_disposed)
        {
            RestoreDiffSourceViewport(generation);
        }
    }

    private void RestoreDiffSourceViewport(DiffGeneration generation)
    {
        TextEditorCore.SetScrollViewerInitPosition(generation.SourceHorizontalOffset,
            generation.SourceVerticalOffset, generation.SourceDocumentLine, generation.SourceSubLine,
            preservePreferredColumn: true, rowOffset: generation.SourceRowOffset);
        TextEditorCore.Focus(FocusState.Programmatic);
    }

    private void DiffViewer_CloseRequested(object sender, EventArgs args)
    {
        if (CanExecuteDiffCommand && ReferenceEquals(_diffGeneration?.Viewer, sender))
            CloseSideBySideDiffViewer();
    }
    private void DiffViewer_ZoomChanged(object sender, double zoom)
    {
        if (!_windowMoveActive) TextEditorCore.SetFontZoomFactor(zoom);
    }
    public async Task ToggleDiffPreviewAsync()
    {
        if (_diffGeneration != null)
        {
            if (!CanExecuteOuterCommand) return;
            CloseSideBySideDiffViewer();
            return;
        }
        if (!CanExecuteSourceCommand) return;
        await OpenSideBySideDiffViewerAsync(requireSourceAdmission: true);
    }
}
