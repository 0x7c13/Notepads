// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Text;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    private sealed record LineTransformation(ulong DocumentRevision, ulong SelectionRevision, CancellationTokenSource Cancellation)
    {
        internal bool Running { get; set; }
    }
    private LineTransformation _lineTransformation;
    internal bool HasCurrentLineTransformation => _lineTransformation is { Cancellation.IsCancellationRequested: false } request &&
        request.DocumentRevision == Native.DocumentRevision && request.SelectionRevision == Native.SelectionRevision;
    internal bool IsTransformingLines => _lineTransformation is { Running: true } && HasCurrentLineTransformation;

    private bool CanPublishLineTransformation => CanEdit && !HasPendingReplacement && !_movingToWindow && !_diffPreview &&
        !_view.IsComposing && !_view.HasTextStoreLock;

    internal bool CanTransformSelectedLines => _lineTransformation == null && CanPublishLineTransformation &&
        Native.Selections == 1 && !Native.SelectionIsRectangle && HasSelection && SelectedLineRange().Last > SelectedLineRange().First;

    internal bool TryBeginLineTransformation(CancellationTokenSource cancellation)
    {
        if (!CanTransformSelectedLines) return false;
        // The command can wait behind document I/O. Bind it to the selection
        // it was invoked for before waiting for the operation gate.
        _lineTransformation = new(Native.DocumentRevision, Native.SelectionRevision, cancellation);
        return true;
    }

    internal void EndLineTransformation() => _lineTransformation = null;

    private bool CanApplyLineTransformation => CanPublishLineTransformation && HasCurrentLineTransformation;

    private bool TryCancelLineTransformation()
    {
        if (!HasCurrentLineTransformation) return false;
        _lineTransformation.Cancellation.Cancel();
        return true;
    }

    private (long First, long Last) SelectedLineRange()
    {
        var first = Native.LineFromPosition(Native.SelectionStart);
        var last = Native.LineFromPosition(Native.SelectionEnd);
        if (last > first && Native.SelectionEnd == Native.PositionFromLine(last)) last--;
        return (first, last);
    }

    // False denotes the explicit memory/line budget, not a partial transformation.
    internal async Task<bool> TransformSelectedLinesAsync(SelectedLineOperation operation, CancellationToken cancellation)
    {
        if (!CanApplyLineTransformation) return true;
        // A queued tool can still yield to a replacement and explain why. Once
        // it owns the document queue, protect its result until publication.
        _lineTransformation.Running = true;
        var (first, last) = SelectedLineRange();
        var start = Native.PositionFromLine(first);
        var end = Native.GetLineEndPosition(last);
        if (end - start > SelectedLineOperations.MaximumBytes || last - first + 1 > SelectedLineOperations.MaximumLines) return false;
        var original = ReadRange(start, end);
        // Keep the editor focusable so the context menu can return focus when it
        // closes. If the user edits or changes the selection, discard stale work.
        var result = await Task.Run(() => SelectedLineOperations.Transform(original, operation, cancellation), cancellation);
        Task wait = null;
        BeforeLineTransformationCommit(ref wait);
        if (wait != null) await wait;
        cancellation.ThrowIfCancellationRequested();
        if (!CanApplyLineTransformation || result == original) return true;
        Native.BeginUndoAction();
        try
        {
            var length = ReplaceRange(start, end, result);
            Native.SetSel(start, start + length);
        }
        finally { Native.EndUndoAction(); }
        return true;
    }

    partial void BeforeLineTransformationCommit(ref Task wait);
}
