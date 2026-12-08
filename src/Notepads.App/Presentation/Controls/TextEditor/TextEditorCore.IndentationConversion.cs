// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.IO;
using Notepads.Features.Documents.Storage;
using Notepads.Features.Documents.Text;
using Notepads.Infrastructure.Threading;
using WinUIEditor;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    // Keep both overrides in the container token so live tab transfers can
    // carry the action without a separate managed history.
    private const int IndentationUndoToken = 0x4e504900;
    private const ModificationFlags IndentationUndoNotifications = ModificationFlags.Container | ModificationFlags.LastStepInUndoRedo;
    private int? _pendingIndentationUndoOverride;

    private void ApplyConvertedIndentation(int value)
    {
        if (value != 0 || IndentationOverride == 0) ResetDetectedIndentation();
        if (IndentationOverride != value) SetIndentationOverride(value);
        else IndentationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnIndentationUndoNotification(ModifiedEventArgs args)
    {
        var flags = (ModificationFlags)args.ModificationType;
        if ((flags & ModificationFlags.Container) != 0 && (args.Token & ~0xff) == IndentationUndoToken)
        {
            var before = ((args.Token >> 4) & 0xf) - 1;
            var after = (args.Token & 0xf) - 1;
            if (IsIndentationOverride(before) && IsIndentationOverride(after))
            {
                // A conversion that leaves the mode alone must not overwrite
                // a later manual choice, but still refresh automatic detection.
                _pendingIndentationUndoOverride = before == after ? IndentationOverride :
                    (flags & ModificationFlags.Undo) != 0 ? before : after;
            }
        }
        // Undo can encounter the token before the text steps. Wait for the
        // completed group so automatic indentation sees the restored text.
        if ((flags & ModificationFlags.LastStepInUndoRedo) != 0 && _pendingIndentationUndoOverride is int value)
        {
            _pendingIndentationUndoOverride = null;
            ApplyConvertedIndentation(value);
        }
    }

    partial void NativeIndentationReplacementStarted();

    internal async Task ConvertIndentationAsync(bool useTabs, Guid ownerId, CancellationToken cancellation = default)
    {
        if (!CanConvertIndentation || useTabs && _language.Id == "yaml") return;
        var effective = EffectiveIndentation;
        var spaces = effective > 0 ? effective : 4;
        // Keep automatic detection for units outside the explicit menu presets.
        var targetOverride = useTabs ? -1 : spaces is 2 or 4 or 8 ? spaces : 0;
        var undoToken = IndentationUndoToken | ((IndentationOverride + 1) << 4) | (targetOverride + 1);
        var selectionMode = Native.SelectionMode;
        var rectangle = selectionMode == WinUIEditor.SelectionMode.Rectangle;
        var rectangularBounds = rectangle || selectionMode == WinUIEditor.SelectionMode.Thin;
        var moveExtends = Native.MoveExtendsSelection;
        var main = Native.MainSelection;
        var selections = new ((long Line, long Column, long Virtual) Anchor, (long Line, long Column, long Virtual) Caret)[rectangle ? 0 : Native.Selections];
        (long Line, long Column, long Virtual) Capture(long position, long space) => (Native.LineFromPosition(position), Native.GetColumn(position), space);
        var rectangleAnchor = rectangularBounds ? Capture(Native.RectangularSelectionAnchor, Native.RectangularSelectionAnchorVirtualSpace) : default;
        var rectangleCaret = rectangularBounds ? Capture(Native.RectangularSelectionCaret, Native.RectangularSelectionCaretVirtualSpace) : default;
        for (var i = 0; i < selections.Length; i++)
            selections[i] = (Capture(Native.GetSelectionNAnchor(i), Native.GetSelectionNAnchorVirtualSpace(i)), Capture(Native.GetSelectionNCaret(i), Native.GetSelectionNCaretVirtualSpace(i)));
        GetScrollViewerPosition(out var horizontal, out var vertical);
        GetViewportAnchor(out var documentLine, out var subLine);
        var rowOffset = FirstVisibleRowOffset;
        var inputDisable = AcquireInputDisable();
        DocumentBaseline candidate = null;
        var changed = false;
        try
        {
            // A read lease freezes the source while bounded UTF-8 buffers build
            // a temporary generation. One native publication preserves undo and
            // avoids a UI-thread edit/notification for every document line.
            using (var reader = AcquireDocumentReader())
            using (var input = new EditorDocumentStream(reader, ownsReader: false))
            {
                var tabWidth = Native.TabWidth;
                candidate = await DocumentBaseline.CreateAsync(async output =>
                    changed = await IndentationConverter.CopyAsync(input, output, useTabs, tabWidth, cancellation).ConfigureAwait(false),
                    ownerId, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            if (_disposed) return;
            if (!changed)
            {
                SetIndentationOverride(targetOverride);
                return;
            }
            using var source = await candidate.OpenReadStreamAsync(cancellation);
            using var stream = source.AsInputStream();
            await RunNativeLexerOperationAsync(() =>
            {
                var work = Native.LoadUtf8WithUndoTokenAsync(stream, (ulong)candidate.ByteLength, undoToken).AsCompletionTask(cancellation);
                NativeIndentationReplacementStarted();
                return work;
            });
            if (_disposed) return;
            ApplyConvertedIndentation(targetOverride);
            if (rectangularBounds)
            {
                Native.RectangularSelectionAnchor = Native.FindColumn(rectangleAnchor.Line, rectangleAnchor.Column);
                Native.RectangularSelectionCaret = Native.FindColumn(rectangleCaret.Line, rectangleCaret.Column);
                Native.RectangularSelectionAnchorVirtualSpace = rectangleAnchor.Virtual;
                Native.RectangularSelectionCaretVirtualSpace = rectangleCaret.Virtual;
            }
            // Replacing a prefix can collapse a caret inside it. Restore endpoints
            // by visual column; a stream caret inside a new tab resolves to its edge.
            if (!rectangle)
            {
                // Allocate slots before assigning endpoints. AddSelection trims
                // intersecting ranges, so adding collapsed endpoints directly can
                // remove earlier slots and invalidate the saved main index. The
                // temporary ranges are beyond EOF in virtual space; each new range
                // starts at EOF itself and cannot trim any of the existing slots.
                Native.SetSelection(Native.Length, Native.Length);
                for (var i = 0; i < selections.Length; i++)
                {
                    if (i != 0) Native.AddSelection(Native.Length, Native.Length);
                    Native.SetSelectionNAnchorVirtualSpace(i, 1);
                    Native.SetSelectionNCaretVirtualSpace(i, 1);
                }
                var emptyCarets = selections.Length > 1 ? new Dictionary<(long Position, long Virtual), int>() : null;
                var count = 0;
                var restoredMain = 0;
                for (var i = 0; i < selections.Length; i++)
                {
                    var (anchor, caret) = selections[i];
                    var anchorPos = Native.FindColumn(anchor.Line, anchor.Column);
                    var caretPos = Native.FindColumn(caret.Line, caret.Column);
                    if (emptyCarets != null && anchorPos == caretPos && anchor.Virtual == caret.Virtual)
                    {
                        if (emptyCarets.TryGetValue((caretPos, caret.Virtual), out var index))
                        {
                            if (i == main) restoredMain = index;
                            continue;
                        }
                        emptyCarets.Add((caretPos, caret.Virtual), count);
                    }
                    if (i == main) restoredMain = count;
                    Native.SetSelectionNAnchor(count, anchorPos);
                    Native.SetSelectionNCaret(count, caretPos);
                    Native.SetSelectionNAnchorVirtualSpace(count, anchor.Virtual);
                    Native.SetSelectionNCaretVirtualSpace(count, caret.Virtual);
                    count++;
                }
                // Merge newly coincident carets before the next key: Delete acts
                // once per range and only removes duplicates after deleting.
                for (var i = selections.Length - 1; i >= count; i--) Native.DropSelectionN(i);
                Native.MainSelection = restoredMain;
            }
            // ChangeSelectionMode preserves the extension flag. SelectionMode's
            // setter toggles it, making ordinary arrow keys extend the selection.
            // Thin mode also retains its independent rectangular bounds above.
            if (!rectangle) Native.ChangeSelectionMode(selectionMode);
            Native.MoveExtendsSelection = moveExtends;
            SetScrollViewerInitPosition(horizontal, vertical, documentLine, subLine, preservePreferredColumn: true, rowOffset: rowOffset);
            Native.ChooseCaretX();
        }
        finally
        {
            try { candidate?.Dispose(); }
            finally { inputDisable.Dispose(); }
        }
    }
}
