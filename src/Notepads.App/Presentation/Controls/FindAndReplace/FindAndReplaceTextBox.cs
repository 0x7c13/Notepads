// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Workspace;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.Resources;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Controls.FindAndReplace;

public sealed partial class FindAndReplaceTextBox : TextBox
{
    private const int ProjectionThreshold = 1024;
    // Match NativeRegex.h's MaximumLiteralInput. Regex and Find All enforce
    // their smaller limits at submission, when the command and mode are known.
    private const int MaximumPasteLength = 1024 * 1024;
    private int _projectionAnchor = -1;
    // Only a long, selected input needs a snapshot. Its lifetime includes
    // the dispatcher turn after composition, independent of clipboard reads.
    private sealed class Overwrite(string original, int prefix)
    {
        internal readonly string Original = original;
        internal readonly int Prefix = prefix;
        internal int Length;
        internal bool Queued;
        internal bool Direct;
        internal string RedoText;
        internal bool RangeObserved;

        // A committed first word can exactly match the selected prefix.
        // Cancelling the next word must not resurrect the old paragraphs.
        internal bool HasCommit(string current) =>
            current != Original || Length == Prefix ||
            (PreviousCommit != null && Original.AsSpan(0, Prefix).SequenceEqual(PreviousCommit));
        internal int Sessions = 1;
        internal string PreviousCommit;
        internal string InterruptedText;

        internal bool UnconfirmedRestart(string current) =>
            InterruptedText != null && (Length <= 0 || Length != current.Length - (Original.Length - Prefix) ||
                !current.AsSpan().EndsWith(Original.AsSpan(Prefix)));
    }

    private Overwrite _overwrite;
    private Overwrite _selectedProjection;
    private string _redoTarget;
    private long _pasteGeneration;
    private long _pendingPaste;
    private (int Start, int Length) _pasteSelection;
    private Thickness _singleLinePadding;
    private bool _projected;
    private bool _interruptedPaste;
    private string _inputBeforeComposition;
    private bool _composing;
    private int _compositionVersion;

    internal bool PastePending => _pendingPaste != 0;

    internal bool ReadyToSubmit()
    {
        if (PastePending || _composing || _overwrite != null) return false;
        if (!_interruptedPaste) return true;
        // An aborted asynchronous paste must not commit the previous value.
        // Return to the field so the user can confirm or correct its contents.
        if (FocusState != FocusState.Unfocused || Focus(FocusState.Programmatic))
            _interruptedPaste = false;
        return false;
    }

    private long BeginPaste()
    {
        if (_composing || _overwrite != null)
        {
            // A rejection during this edit still needs confirmation.
            _inputBeforeComposition = null;
            _interruptedPaste = true;
            return 0;
        }
        // Keep the IME-safe selection intact while reading the clipboard.
        // A rejected paste must not turn it into a full RichEdit selection.
        _pasteSelection = (SelectionStart, SelectionLength);
        return _pendingPaste = ++_pasteGeneration;
    }

    private void EndPaste(long generation)
    {
        // Success or an intervening edit already cancelled this request.
        // A rejected, failed or selection-invalidated paste must not allow
        // the next command to replace the document with the old input.
        if (generation == 0 || _pendingPaste != generation) return;
        _pendingPaste = 0;
        _interruptedPaste = true;
    }

    private void InterruptInput()
    {
        _selectedProjection = null;
        // Focus can move on either side of TextCompositionEnded. Allow
        // the native transaction to close, or cancel if no end arrives.
        if (_composing && _overwrite is { } edit)
            QueueOverwrite(edit);
        else if (_composing)
        {
            // Short fields have no overwrite snapshot. They still own an
            // unconfirmed candidate until TextCompositionEnded. If TSF omits
            // the event, require confirmation before accepting the field.
            var version = _compositionVersion;
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.High, () =>
            {
                if (!_composing || _compositionVersion != version) return;
                _composing = false;
                _inputBeforeComposition = null;
                _interruptedPaste = true;
            });
        }
        InterruptPaste();
    }

    private void InterruptPaste()
    {
        // The clipboard callback can race the button's Click in either order.
        _interruptedPaste |= PastePending;
        _pendingPaste = 0;
        _pasteGeneration++;
    }

    private void CancelPaste()
    {
        _pasteGeneration++;
        _pendingPaste = 0;
        _interruptedPaste = false;
        _inputBeforeComposition = null;
    }

    public FindAndReplaceTextBox()
    {
        Paste += OnPaste;
        LostFocus += (_, _) => InterruptInput();
        SelectionChanged += (_, _) =>
        {
            if (SelectionLength == 0) _projectionAnchor = SelectionStart;
            else if (_projectionAnchor != SelectionStart && _projectionAnchor != SelectionStart + SelectionLength &&
                !(_selectedProjection is { } prefix && SelectionStart == 0 && SelectionLength == prefix.Prefix))
                _projectionAnchor = -1;
            if (_selectedProjection is { } armed && (SelectionStart != 0 || SelectionLength != armed.Prefix))
                ObserveNativeEdit(armed);
            if (_overwrite is { Direct: true, RangeObserved: false } edit)
                edit.RangeObserved = SelectionStart + SelectionLength == edit.Length;
            if (PastePending && _pasteSelection != (SelectionStart, SelectionLength)) InterruptPaste();
        };
        // Switching tabs can unload and later reuse this exact field.
        // Its previous value is still stale when the user returns.
        Unloaded += (_, _) => InterruptInput();
        IsEnabledChanged += (_, _) => InterruptInput();
        TextCompositionStarted += (_, _) => BeginOverwrite();
        TextCompositionChanged += (_, args) => UpdateOverwrite(args.StartIndex, args.Length);
        TextCompositionEnded += (_, _) => EndOverwrite();
        // Intermediate Undo and Redo steps leave CanRedo set. Only the last
        // Redo clears it before TextChanging, so keep just the value before
        // the first Undo across the entire traversal, even after SelectQuery.
        BeforeTextChanging += (_, _) =>
        {
            if (_projected && !_composing && _overwrite == null) _redoTarget ??= Text;
        };
        TextChanging += (_, _) =>
        {
            if (_redoTarget != null && !CanRedo) _redoTarget = null;
            if (_selectedProjection is { } armed) ObserveNativeEdit(armed, textChanging: true);
            // Only the last observed composition update can describe this text.
            if (_composing && _overwrite != null) _overwrite.Length = 0;
            // Internal composition updates and undo replay cannot validate
            // an intervening paste that was rejected while input was busy.
            if (!_composing && _overwrite == null) CancelPaste();
        };
        TextChanged += (_, _) =>
        {
            // Undo/redo can also restore a previously projected value.
            var text = Text.AsSpan();
            var lastBreak = text.LastIndexOfAny('\r', '\n');
            SetProjection(lastBreak >= 0);
            if (lastBreak < 0 || _composing) return;

            // RichEdit can retain the previous row's horizontal offset
            // after undo or an insertion that opens a short final row.
            // Keep its native caret and undo selection unchanged.
            var tail = text[(lastBreak + 1)..];
            if (tail.IsEmpty || (SelectionStart <= lastBreak && SelectionStart + SelectionLength != text.Length) ||
                GetTemplateChild("ContentElement") is not ScrollViewer { HorizontalOffset: > 0 } viewport) return;
            if (tail.Length == StringInfo.GetNextTextElementLength(tail) ||
                (tail.Length <= 48 && TextEditorCore.SimpleLeftToRightLine(tail) && FitsViewport(text.Length, viewport)))
                viewport.ChangeView(0, null, null, true);
        };
        CopyingToClipboard += (_, args) => args.Handled = CopyProjection(false);
        CuttingToClipboard += (_, args) => args.Handled = CopyProjection(true);
    }

    private bool FitsViewport(int length, ScrollViewer viewport)
    {
        var edge = GetRectFromCharacterIndex(length - 1, true);
        return edge.Height > 0 && edge.X >= 0 && edge.X < viewport.ViewportWidth;
    }

    // RichEdit can replace SelectedText without a KeyDown or composition.
    // SelectionChanged and TextChanging may arrive in either order.
    private void ObserveNativeEdit(Overwrite armed, bool textChanging = false)
    {
        _selectedProjection = null;
        if (_composing || _overwrite != null) return;
        var updated = Text;
        var suffix = armed.Original.AsSpan(armed.Prefix);
        if (!updated.AsSpan().EndsWith(suffix)) return;
        var inserted = updated.Length - suffix.Length;
        // RichEdit collapses the caret on redo. SelectedText instead leaves
        // the inserted range selected, even if its value matches the redo
        // target or the original prefix. Selection changes alone are not edits.
        if ((updated == armed.Original || updated == armed.RedoText) &&
            ((!textChanging && updated == armed.Original) || inserted == 0 ||
             SelectionStart != 0 || SelectionLength != inserted)) return;
        // A same-length replacement can retain the exact native selection.
        // Invalidate the old clipboard read even without SelectionChanged.
        if (PastePending || _interruptedPaste) CancelPaste();
        armed.Direct = true;
        armed.Length = inserted;
        armed.RangeObserved = SelectionStart + SelectionLength == armed.Length;
        _overwrite = armed;
        QueueOverwrite(armed);
    }

    // The Windows input service breaks very large replacements into
    // bounded text updates. A split in a grapheme can reset composition.
    // Arm only an explicit select-all. Never infer intent from an ordinary
    // selection, even when it covers exactly the first projected line.
    internal void SelectQuery()
    {
        // Ctrl+A starts a new logical selection even when its physical
        // prefix happens to end exactly at the old caret.
        _projectionAnchor = 0;
        // A logical select-all can reuse the same native prefix range.
        if (PastePending) InterruptPaste();
        _selectedProjection = null;
        if (_projected && !_composing && !IsReadOnly && IsEnabled)
        {
            var text = Text;
            var first = text.IndexOf('\r');
            if (text.Length > 4000 && first is > 0 and <= ProjectionThreshold)
            {
                var redo = CanRedo ? _redoTarget : null;
                // Replaying a first-row deletion and directly deleting the
                // logical selection both leave a collapsed caret at zero.
                // Give them different native suffixes without splitting a grapheme.
                if (redo != null && text.AsSpan(first).SequenceEqual(redo))
                {
                    var cluster = StringInfo.GetNextTextElementLength(text.AsSpan());
                    first = cluster < first ? cluster : first + 1;
                }
                Select(0, first);
                _selectedProjection = new Overwrite(text, first) { RedoText = redo };
                if (GetTemplateChild("ContentElement") is ScrollViewer viewport)
                    viewport.ChangeView(0, 0, null, true);
                return;
            }
        }
        SelectAll();
    }

    private void ExpandSelection()
    {
        var length = _selectedProjection?.Prefix ?? 0;
        _selectedProjection = null;
        if (length != 0 && SelectionStart == 0 && SelectionLength == length) SelectAll();
    }

    private void BeginOverwrite()
    {
        // Starting an IME session supersedes a delayed clipboard read
        // even before the first selection or text change is delivered.
        InterruptPaste();
        // A second Start can supersede the pending cancellation callback.
        // Native selections have no logical prefix to roll back. Require
        // confirmation unless the new session commits a changed value.
        var restartedNative = _composing && _overwrite is not { Prefix: > 0 };
        _interruptedPaste |= restartedNative;
        _inputBeforeComposition = restartedNative || (_interruptedPaste && !_composing && _overwrite == null) ? Text : null;
        _compositionVersion++;
        if (_overwrite is { Queued: true, Prefix: > 0 } interrupted &&
            (_composing || interrupted.UnconfirmedRestart(Text)))
        {
            // Focus loss queued a cancellation, but TSF restarted before
            // sending End. The pending candidate is not a previous commit.
            _overwrite = new Overwrite(interrupted.Original, interrupted.Prefix)
            {
                Sessions = interrupted.Sessions + 1,
                PreviousCommit = interrupted.PreviousCommit,
                InterruptedText = interrupted.InterruptedText ?? Text
            };
            _composing = true;
            _selectedProjection = null;
            return;
        }
        _composing = true;
        var armed = _selectedProjection;
        _selectedProjection = null;
        // TSF can start another word before the previous completion runs.
        // Transfer ownership of the same untouched suffix to the new session.
        if (_overwrite is { Queued: true, Prefix: > 0 } prior)
        {
            var current = Text;
            var suffix = prior.Original.AsSpan(prior.Prefix);
            if (prior.HasCommit(current) && current.AsSpan().EndsWith(suffix))
            {
                _overwrite = new Overwrite(prior.Original, prior.Prefix)
                {
                    Sessions = prior.Sessions + 1,
                    PreviousCommit = current[..(current.Length - suffix.Length)]
                };
                return;
            }
        }
        // A restarted native selection can still contain the first candidate
        // followed by untouched paragraphs. Keep the original length and
        // suffix for FinishNativeSelection, even for an equal-size candidate.
        if (restartedNative && _overwrite is { Queued: true, Prefix: 0 } previous &&
            Text.Length > 0 && Text.Length < previous.Original.Length)
        {
            // A partial replacement may already be shorter than the
            // projection threshold. Without an explicit candidate length
            // its remaining suffix still needs confirmation.
            _overwrite = new Overwrite(previous.Original, 0) { InterruptedText = Text };
            return;
        }
        _overwrite = null;
        if (!_projected || SelectionStart != 0) return;
        if (armed != null && SelectionLength == armed.Prefix)
            _overwrite = armed;
        else if (SelectionLength > ProjectionThreshold)
        {
            var text = Text;
            if (SelectionLength == text.Length) _overwrite = new Overwrite(text, 0);
        }
    }

    private void UpdateOverwrite(int start, int length)
    {
        if (_overwrite == null) return;
        if (start == 0) _overwrite.Length = length;
        else if (_overwrite.Prefix == 0)
        {
            // An interrupted full overwrite that resumed away from the
            // start cannot prove the remaining paragraphs were replaced.
            _overwrite.Length = 0;
        }
        else if (_overwrite.InterruptedText != null)
        {
            // The resumed word can change length. Its range must extend
            // a known commit and cover the current candidate at completion.
            _overwrite.Length = start > 0 && length > 0 && start == _overwrite.PreviousCommit?.Length &&
                Text.AsSpan().StartsWith(_overwrite.PreviousCommit) ? start + length : 0;
        }
    }

    private void EndOverwrite()
    {
        _composing = false;
        if (_inputBeforeComposition is { } before)
        {
            _inputBeforeComposition = null;
            var current = Text;
            // Removing just the physical prefix is the intermediate state
            // of a cancelled logical overwrite, not a new committed value.
            if (current != before && current.Length > 0 &&
                _overwrite is not { Prefix: 0, InterruptedText: not null, Length: 0 } &&
                (_overwrite is not { Prefix: > 0 } pending ||
                 (current.Length > pending.Original.Length - pending.Prefix &&
                  current.AsSpan().EndsWith(pending.Original.AsSpan(pending.Prefix)))))
                _interruptedPaste = false;
        }
        if (_overwrite is not { } edit) return;
        if (edit.Prefix > 0)
        {
            // An unchanged cancellation has no native undo unit to close.
            // Drop ownership now, before an ordinary edit in the same turn
            // can be mistaken for a commit by the queued completion.
            if (!edit.HasCommit(Text))
            {
                _overwrite = null;
                if (IsLoaded && IsEnabled && !IsReadOnly && FocusState != FocusState.Unfocused &&
                    SelectionStart == 0 && SelectionLength == edit.Prefix)
                    _selectedProjection = new Overwrite(edit.Original, edit.Prefix) { RedoText = edit.RedoText };
                return;
            }
            QueueOverwrite(edit);
            return;
        }

        // Synchronous correction raises TextChanging too. Keep ownership
        // until it returns so a rejected paste still requires confirmation.
        try
        {
            FinishNativeSelection(edit);
            // A final TextChanging can invalidate the last candidate range
            // without another composition update. Never guess where to trim
            // or silently submit the remaining projected paragraphs.
            var current = Text;
            if (_overwrite == edit && current != edit.Original)
            {
                // The last paragraph has no CR. Without a complete range even
                // one matching final scalar could be old text. Ask once for
                // confirmation, never trim a possibly genuine candidate.
                var last = char.IsSurrogatePair(edit.Original, edit.Original.Length - 2) ? 2 : 1;
                if (current.AsSpan().IndexOfAny('\r', '\n') >= 0 ||
                    (edit.Length != current.Length && (edit.InterruptedText != null ||
                     current.AsSpan().EndsWith(edit.Original.AsSpan(^last)))))
                    _interruptedPaste = true;
            }
        }
        finally
        {
            if (_overwrite == edit) _overwrite = null;
        }
    }

    private void FinishNativeSelection(Overwrite edit)
    {
        // A native full selection can still be replaced in chunks. The
        // final event reports zero length, so verify the last update.
        var original = edit.Original;
        var length = edit.Length;
        var text = Text;
        if (length <= 0 || length >= text.Length || text.Length >= original.Length ||
            !original.AsSpan().EndsWith(text.AsSpan(length)) || char.IsHighSurrogate(text[length - 1])) return;
        if (edit.Queued)
        {
            // LostFocus collapses the native selection before the end event.
            Text = text[..length];
            return;
        }
        if (SelectionStart != 0 || SelectionLength != text.Length)
        {
            // The caret can collapse before LostFocus. Only remove a
            // verified projected tail, including across a TSF restart.
            var tail = text.AsSpan(length);
            if (!tail.Contains('\r') || (edit.InterruptedText is { } previous && !previous.AsSpan().EndsWith(tail)) ||
                IsReadOnly || !IsEnabled ||
                !((SelectionStart == 0 && SelectionLength == length) ||
                  (SelectionStart == length && SelectionLength == 0)))
            {
                _interruptedPaste = true;
                return;
            }
            SelectAll();
            if (_overwrite != edit || Text != text) return;
        }
        if (IsReadOnly || !IsEnabled || SelectionStart != 0 || SelectionLength != text.Length) return;

        // Finish inside the native composition transaction for one undo/redo.
        SelectedText = text[..length];
        if (_overwrite == edit) Select(length, 0);
    }

    // Editing inside TextCompositionEnded can suppress the next composition's
    // notifications. Let RichEdit close its transaction before replacing that
    // single paragraph edit with one native edit of the whole selection.
    private void QueueOverwrite(Overwrite edit)
    {
        if (edit.Queued) return;
        edit.Queued = true;
        _ = Dispatcher.RunAsync(CoreDispatcherPriority.High, () =>
        {
            if (_overwrite != edit) return;
            // An explicit update can commit the very same candidate.
            // Without one, require confirmation before submitting any
            // ambiguous leftover prefix from the interrupted composition.
            var uncertainRestart = edit.UnconfirmedRestart(Text);
            var interrupted = _composing || (uncertainRestart && edit.InterruptedText == Text);
            _interruptedPaste |= uncertainRestart;
            _composing = false;
            _inputBeforeComposition = null;
            try
            {
                var original = edit.Original;
                var expected = Text;
                var suffix = original.AsSpan(edit.Prefix);
                if (edit.Prefix == 0)
                {
                    if (interrupted && expected != original) Text = original;
                    return;
                }
                if (!expected.AsSpan().EndsWith(suffix))
                {
                    // A native edit may consume the first separator too.
                    // The remaining paragraphs are no longer safe to strip.
                    _interruptedPaste |= expected.AsSpan().IndexOfAny('\r', '\n') >= 0;
                    return;
                }
                if (!edit.HasCommit(expected)) return;
                // Only the first paragraph belonged to the IME. Some text
                // services send no final update or commit in several parts.
                var committed = interrupted ? edit.PreviousCommit : expected[..(expected.Length - suffix.Length)];
                var length = committed?.Length ?? 0;
                // Native history navigation can restore a value with the
                // same suffix. Only a replacement of the selected paragraph
                // leaves its inserted range selected or its caret at the end.
                // A later focus or caret move does not undo a witnessed edit.
                if (edit.Direct && (CanRedo || (SelectionStart + SelectionLength != length &&
                    !(edit.RangeObserved && edit.Length == length)))) return;
                var cancelled = length == 0 && !edit.Direct;
                var result = cancelled ? original : committed;
                if (!IsEnabled || !IsLoaded || IsReadOnly)
                {
                    // An inactive control cannot reliably replay native undo.
                    Text = result;
                    return;
                }

                // A burst of consecutive words can have more than one undo
                // unit. Never leave a half-overwritten query in undo history.
                for (var i = 0; i < edit.Sessions && Text != original && CanUndo; ++i)
                {
                    Undo();
                    if (_overwrite != edit) return;
                }
                if (Text != original)
                {
                    Text = result;
                    if (_overwrite == edit) Select(length, 0);
                    return;
                }
                if (cancelled)
                {
                    // Discard the partial deletion from the redo stack.
                    Select(0, edit.Prefix);
                    if (_overwrite != edit) return;
                    SelectedText = original[..edit.Prefix];
                    if (_overwrite == edit) SelectQuery();
                    return;
                }
                SelectAll();
                if (_overwrite != edit) return;
                SelectedText = result;
                if (_overwrite == edit) Select(length, 0);
            }
            finally
            {
                if (_overwrite == edit)
                {
                    _overwrite = null;
                    _interruptedPaste |= interrupted;
                }
            }
        });
    }

    // Soft wrapping still makes RichEdit shape the whole paragraph. Give
    // very long mixed-script values short independent paragraphs instead.
    // Neither command arguments nor clipboard text may contain these breaks.
    private static string LogicalText(string text) => text.Replace("\r", "").Replace("\n", "");
    internal string InputText => LogicalText(Text);
    internal bool HasInput => Text.AsSpan().IndexOfAnyExcept('\r', '\n') >= 0;

    internal void SetInput(string text)
    {
        _composing = false;
        _overwrite = null;
        _selectedProjection = null;
        // Assigning the same value may omit TextChanging.
        CancelPaste();
        // A counted document selection can contain NUL. RichEdit cannot
        // present it faithfully, so never prefill a different query.
        if (text.Contains('\0')) text = string.Empty;
        var display = PrepareInput(text);
        SetProjection(display.Length != text.Length);
        Text = display;
        if (!_projected && !CanUndo && !CanRedo) AcceptsReturn = false;
    }

    private void SetProjection(bool projected)
    {
        if (_projected == projected) return;
        // RichEdit restores undo/redo text before TextChanged. Switching
        // to single-line layout while paragraphs remain in history makes
        // everything beyond the first CR inaccessible to the viewport.
        // Keep native layout capable of replaying those edits until the
        // next history reset. Enter is still handled as a command below.
        if (projected)
        {
            _singleLinePadding = Padding;
            AcceptsReturn = true;
        }
        if (!projected && !CanRedo) _redoTarget = null;
        _projected = projected;
        Padding = projected ? new Thickness(Padding.Left, Padding.Top, Padding.Right, 7) : _singleLinePadding;
    }

    private static string PrepareInput(string text)
    {
        if (text.Length <= ProjectionThreshold || System.Text.Ascii.IsValid(text)) return text;

        const int paragraphSize = 48;
        var result = new System.Text.StringBuilder(text.Length + text.Length / paragraphSize);
        var start = 0;
        for (var offset = 0; offset < text.Length;
             offset += StringInfo.GetNextTextElementLength(text.AsSpan(offset)))
        {
            if (offset - start < paragraphSize) continue;
            result.Append(text, start, offset - start).Append('\r');
            start = offset;
        }
        return result.Append(text, start, text.Length - start).ToString();
    }

    private bool CopyProjection(bool cut)
    {
        // A failed cut must leave the same IME-safe selection as a copy.
        // Expand it only after clipboard persistence succeeds.
        var armed = _selectedProjection;
        var whole = armed != null && SelectionStart == 0 && SelectionLength == armed.Prefix;
        var selected = whole ? Text : SelectedText;
        var value = LogicalText(selected);
        var projectedCut = cut && _projected && !_composing;
        if (!projectedCut && value.Length == selected.Length) return false;
        var selection = (Start: SelectionStart, Length: SelectionLength);
        var deletion = whole ? (Start: 0, Length: selected.Length) :
            projectedCut && selection.Length > 0
                ? ProjectionDeletion(Text, selection.Start, selection.Length, backwards: false)
                : selection;
        if (value.Length == selected.Length && deletion == selection) return false;
        if (value.Length == 0) return true;
        try
        {
            var data = new DataPackage();
            data.SetText(value);
            // A cut supersedes an earlier paste. Its completion can reenter
            // during Flush, before we expand the logical selection.
            if (cut && PastePending) InterruptPaste();
            var generation = _pasteGeneration;
            if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions())) return true;
            Clipboard.Flush();
            // Clipboard persistence can reenter the dispatcher. Never cut a
            // selection which moved while the original text was being copied.
            if (cut && generation == _pasteGeneration && IsEnabled && !IsReadOnly &&
                selection == (SelectionStart, SelectionLength) &&
                (whole ? _selectedProjection == armed && Text == selected : SelectedText == selected))
            {
                if (whole) ExpandSelection();
                else if (deletion != selection) Select(deletion.Start, deletion.Length);
                if (generation == _pasteGeneration && deletion == (SelectionStart, SelectionLength))
                    SelectedText = string.Empty;
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(FindAndReplaceTextBox)}] Copy failed: {ex.Message}");
        }
        return true;
    }

    // Validate and segment before RichEdit sees the unbounded paragraph.
    // MaxLength would silently turn a rejected paste into a different query.
    private async void OnPaste(object sender, TextControlPasteEventArgs args)
    {
        args.Handled = true;
        if (!IsLoaded || !IsEnabled || IsReadOnly) return;
        var generation = BeginPaste();
        if (generation == 0) return;
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) return;
            var text = await data.GetTextAsync();
            ApplyPaste(generation, text);
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(FindAndReplaceTextBox)}] Paste failed: {ex.Message}");
        }
        finally { EndPaste(generation); }
    }

    private void ApplyPaste(long generation, string text)
    {
        if (generation == 0 || generation != _pasteGeneration || !IsLoaded || !IsEnabled || IsReadOnly ||
            FocusState == FocusState.Unfocused || string.IsNullOrEmpty(text)) return;

        // Match the single-line control's first-line paste semantics.
        var end = text.AsSpan().IndexOfAny('\r', '\n', '\0');
        // A counted clipboard string may contain an embedded NUL. Unlike
        // an EOL, it must never turn a replacement into a valid prefix.
        if (end >= 0 && text[end] == '\0')
        {
            NotificationCenter.Instance.PostNotification(ResourceLoader.GetForCurrentView()
                .GetString("FindAndReplace_NotificationMsg_SearchFailed"), 3000);
            return;
        }
        if (end == 0) return;
        if (end < 0) end = text.Length;
        var display = Text;
        var start = SelectionStart;
        // RichEdit can deliver SelectionChanged after the clipboard callback.
        // Verify the actual range before using it, even in the same UI turn.
        var length = SelectionLength;
        if (_pasteSelection != (start, length)) return;
        if (_selectedProjection is { } armed && start == 0 && length == armed.Prefix)
            length = display.Length;
        var suffix = start + length;
        var prefixText = LogicalText(display[..start]);
        var suffixText = LogicalText(display[suffix..]);
        if (prefixText.Length + suffixText.Length + (long)end > MaximumPasteLength)
        {
            NotificationCenter.Instance.PostNotification(ResourceLoader.GetForCurrentView()
                .GetString("FindAndReplace_NotificationMsg_SearchLimit"), 3000);
            return;
        }

        // Many small pastes can also form a long mixed paragraph. Rebuild
        // the projection from the resulting logical query, never the fragment.
        _selectedProjection = null;
        var input = text[..end];
        var logical = string.Concat(prefixText, input, suffixText);
        var projected = PrepareInput(logical);
        var multiline = projected.Length != logical.Length;

        // Keep the native selection if both untouched sides still match
        // the new projection exactly. If a break moved outside the
        // selection, fall back to replacing the full projection below.
        if (multiline && _projected && display.Length > ProjectionThreshold &&
            (length < display.Length || display == projected))
        {
            var stop = projected.Length - (display.Length - suffix);
            if (stop >= start && projected.AsSpan(0, start).SequenceEqual(display.AsSpan(0, start)) &&
                projected.AsSpan(stop).SequenceEqual(display.AsSpan(suffix)))
            {
                _pendingPaste = 0;
                _interruptedPaste = true;
                if (display != projected) SelectedText = projected[start..stop];
                if (_pasteGeneration == generation) CancelPaste();
                Select(stop, 0);
                return;
            }
        }

        var font = multiline && display.Length <= ProjectionThreshold ? InsertionFont(logical) : null;
        if (font == null || ReadLocalValue(FontFamilyProperty) != DependencyProperty.UnsetValue)
        {
            CommitPaste(generation, input, projected, multiline, prefixText.Length);
            return;
        }

        // RichEdit otherwise applies thousands of fallback formats, each
        // synchronously requesting fresh TSF layout bounds. The insertion
        // font only takes effect on measure. Never replace a local binding.
        var temporary = new FontFamily(font);
        try
        {
            FontFamily = temporary;
            UpdateLayout();
            // Layout can reenter the dispatcher before the edit starts.
            if (generation != _pendingPaste || !IsLoaded || !IsEnabled || IsReadOnly ||
                FocusState == FocusState.Unfocused || _pasteSelection != (SelectionStart, SelectionLength)) return;
            CommitPaste(generation, input, projected, multiline, prefixText.Length, clipViewport: true);
        }
        finally
        {
            if (ReferenceEquals(ReadLocalValue(FontFamilyProperty), temporary))
            {
                // Clear the override synchronously. Let XAML measure the
                // restored font with the next frame, coalescing any further
                // edits instead of forcing a second full layout right here.
                ClearValue(FontFamilyProperty);
            }
        }
    }

    private static string InsertionFont(string text)
    {
        // Only pay for a synchronous layout on dense script transitions.
        // Count ASCII followed by common supplementary emoji or Han.
        int emoji = 0, han = 0;
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i - 1] > 0x7f) continue;
            if (text[i] is >= '\uD83C' and <= '\uD83E' && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) emoji++;
            else if (text[i] is >= '\u4E00' and <= '\u9FFF') han++;
        }
        if (emoji * 16 >= text.Length) return "Segoe UI Emoji";
        if (han * 6 >= text.Length && emoji == 0) return "Microsoft YaHei UI";
        return null;
    }

    private void CommitPaste(long generation, string input, string projected, bool multiline, int start,
        bool clipViewport = false)
    {
        var caret = start + input.Length;
        // Our own SelectAll/SelectedText can synchronously change selection.
        // Keep a failed apply blocked until the entire assignment succeeds.
        _pendingPaste = 0;
        _interruptedPaste = true;
        if (!multiline && !_projected)
        {
            SelectedText = input;
        }
        else
        {
            // Replace as one edit, without exposing an unsegmented long
            // paragraph to RichEdit. Account for synthetic CRs before the caret.
            if (multiline) SetProjection(true);
            SelectAll();
            ReplaceProjection(projected, clipViewport);
            if (!multiline) SetProjection(false);
            for (var i = 0; i < caret && i < projected.Length; i++)
                if (projected[i] == '\r') caret++;
        }
        // Replacing a selection with the same value can omit TextChanging.
        if (_pasteGeneration == generation) CancelPaste();
        Select(caret, 0);
    }

    private void ReplaceProjection(string projected, bool clipViewport)
    {
        // After the first focus, RichEdit asks TSF for screen bounds on
        // every fallback format run, before any intermediate text can paint.
        if (!clipViewport || GetTemplateChild("ContentElement") is not ScrollViewer viewport ||
            viewport.Clip != null || viewport.ReadLocalValue(ClipProperty) != DependencyProperty.UnsetValue)
        {
            SelectedText = projected;
            return;
        }

        // Even a clipped viewport walks the full visual tree for each
        // client-to-screen conversion. For a large full replacement, keep
        // the focused TextBox and its undo manager in place and temporarily
        // unhost only its private text view. Restore it before Select.
        if (projected.Length >= 4096 && !_composing && SelectionStart == 0 && SelectionLength == Text.Length &&
            viewport.Content is FrameworkElement { IsLoaded: true } view && view.GetType() == typeof(FrameworkElement) &&
            ReferenceEquals(viewport.ReadLocalValue(ContentControl.ContentProperty), view) &&
            !AutomationPeer.ListenerExists(AutomationEvents.StructureChanged) &&
            !AutomationPeer.ListenerExists(AutomationEvents.TextPatternOnTextChanged))
        {
            try
            {
                viewport.Content = null;
                SelectedText = projected;
            }
            finally
            {
                if (viewport.Content == null) viewport.Content = view;
            }
            return;
        }

        var clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, 0, 0) };
        try
        {
            viewport.Clip = clip;
            SelectedText = projected;
        }
        finally
        {
            if (ReferenceEquals(viewport.ReadLocalValue(ClipProperty), clip))
                viewport.ClearValue(ClipProperty);
        }
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        // The current WinUI TextBox template adds a clear button whenever
        // text is present. It overlaps our search-options button and also
        // consumes its space inside the input. Keep the platform text and
        // focus template, but collapse that one built-in affordance.
        if (GetTemplateChild("DeleteButton") is Button clearButton)
        {
            clearButton.MinWidth = 0;
            clearButton.MaxWidth = 0;
            clearButton.Width = 0;
            clearButton.Padding = new Thickness(0);
            clearButton.Margin = new Thickness(0);
            clearButton.IsHitTestVisible = false;
            clearButton.Visibility = Visibility.Collapsed;
        }
    }

    // A selection covering a paragraph can leave the viewport on a blank
    // line. Remove adjacent synthetic breaks in the same undo unit, keeping
    // a separator between nonempty neighbours. Never extend into real text.
    private static (int Start, int Length) ProjectionDeletion(string text, int start, int length, bool backwards)
    {
        if ((uint)start > (uint)text.Length || (uint)length > (uint)(text.Length - start)) return (start, length);
        var end = start + length;
        if ((start > 0 && text[start - 1] is not ('\r' or '\n')) ||
            (end < text.Length && text[end] is not ('\r' or '\n'))) return (start, length);

        var left = start;
        var right = end;
        while (left > 0 && text[left - 1] is '\r' or '\n') left--;
        while (right < text.Length && text[right] is '\r' or '\n') right++;
        if (left > 0 && right < text.Length)
        {
            if (backwards) right = end;
            else left = start;
        }
        return (left, right - left);
    }

    private void SkipProjectionBreak(bool backwards)
    {
        if (!_projected || _composing || IsReadOnly) return;
        var text = Text;
        var start = SelectionStart;
        var length = SelectionLength;
        if (length != 0)
        {
            var deletion = ProjectionDeletion(text, start, length, backwards);
            if (deletion.Length != length) Select(deletion.Start, deletion.Length);
            return;
        }
        var position = start;
        if (backwards)
        {
            while (position > 0 && text[position - 1] is '\r' or '\n') position--;
        }
        else
        {
            while (position < text.Length && text[position] is '\r' or '\n') position++;
        }

        // Only a deletion at the paragraph boundary can empty that paragraph.
        // Include its separator in the same native edit, regardless of which
        // side the caret approached from. Keep nonempty neighbours separate.
        var boundary = backwards
            ? position > 0 && (position == text.Length || text[position] is '\r' or '\n')
            : position < text.Length && (position == 0 || text[position - 1] is '\r' or '\n');
        if (boundary)
        {
            var first = backwards ? text.AsSpan(0, position).LastIndexOfAny('\r', '\n') + 1 : position;
            var end = first + StringInfo.GetNextTextElementLength(text.AsSpan(first));
            if (end == text.Length || text[end] is '\r' or '\n')
            {
                var deletion = ProjectionDeletion(text, first, end - first, backwards);
                Select(deletion.Start, deletion.Length);
                return;
            }

            // A prior cut can leave empty edge paragraphs. Remove them
            // along with one real grapheme when deleting inwards.
            if (position != start && (backwards ? start == text.Length : start == 0))
            {
                if (backwards)
                {
                    while (end < position)
                    {
                        first = end;
                        end += StringInfo.GetNextTextElementLength(text.AsSpan(first, position - first));
                    }
                    Select(first, start - first);
                }
                else Select(0, end);
                return;
            }
        }
        if (position == start) return;
        if (position == 0 || position == text.Length) Select(Math.Min(position, start), Math.Abs(position - start));
        else Select(position, 0);
    }

    // A synthetic CR must not be the only character selected by Shift+Arrow.
    // Leave visual navigation on mixed-direction lines to RichEdit.
    private bool MoveAcrossProjectionBreak(bool backwards, bool extend)
    {
        if (!_projected || _composing || _selectedProjection != null ||
            FlowDirection != FlowDirection.LeftToRight || (!extend && SelectionLength != 0)) return false;
        var start = SelectionStart;
        var end = start + SelectionLength;
        var anchor = start == end ? start : _projectionAnchor;
        if (anchor != start && anchor != end) return false;
        var caret = anchor == start ? end : start;
        var text = Text;
        // Reversing Shift+Arrow over the last selected grapheme must
        // collapse to the original anchor, including any synthetic CR.
        if (extend && (backwards ? caret > anchor : caret < anchor))
        {
            var selected = text.AsSpan(start, end - start);
            var content = selected.Trim("\r\n");
            if (content.Length != selected.Length && content.Length == StringInfo.GetNextTextElementLength(content) &&
                TextEditorCore.SimpleLeftToRightLine(text))
            {
                Select(anchor, 0);
                return true;
            }
        }
        var next = caret;
        if (backwards)
        {
            while (next > 0 && text[next - 1] is '\r' or '\n') next--;
            if (next == caret || next == 0) return false;
            var row = text.AsSpan(0, next).LastIndexOfAny('\r', '\n') + 1;
            var position = row;
            while (position < next)
            {
                var length = StringInfo.GetNextTextElementLength(text.AsSpan(position, next - position));
                if (position + length == next) break;
                position += length;
            }
            next = position;
        }
        else
        {
            while (next < text.Length && text[next] is '\r' or '\n') next++;
            if (next == caret || next == text.Length) return false;
            next += StringInfo.GetNextTextElementLength(text.AsSpan(next));
        }
        if (!TextEditorCore.SimpleLeftToRightLine(text)) return false;
        if (!extend) anchor = next;
        Select(Math.Min(next, anchor), Math.Abs(next - anchor));
        _projectionAnchor = anchor;
        return true;
    }

    // Ctrl+Backspace/Delete must cross paragraph breaks inside a single
    // Latin word. Preserve the platform tokenizer for other scripts and
    // word boundaries, including combining marks and punctuation.
    private bool DeleteProjectedWord(bool backwards)
    {
        if (!_projected || _composing || IsReadOnly || _selectedProjection != null || SelectionLength != 0) return false;
        var text = Text;
        var caret = SelectionStart;
        var boundary = caret;
        var crosses = false;
        var hasLetterOrDigit = false;
        while (backwards ? boundary > 0 : boundary < text.Length)
        {
            var c = text[backwards ? boundary - 1 : boundary];
            if (c is '\r' or '\n') crosses = true;
            else if (char.IsWhiteSpace(c)) break;
            else if (c > '\u024F' || !char.IsLetterOrDigit(c)) return false;
            else hasLetterOrDigit = true;
            boundary += backwards ? -1 : 1;
        }
        if (!crosses || !hasLetterOrDigit) return false;
        Select(Math.Min(caret, boundary), Math.Abs(boundary - caret));
        SelectedText = string.Empty;
        return true;
    }

    // Projected paragraphs still represent a single logical input line.
    private bool MoveToProjectionEdge(VirtualKey key, bool extend)
    {
        if (!_projected || _composing || key is not (VirtualKey.Home or VirtualKey.End)) return false;
        var edge = key == VirtualKey.Home ? 0 : Text.Length;
        // A shift-selection keeps the previous caret as its anchor. Defer
        // to RichEdit if neither endpoint matches the observed anchor.
        var anchor = !extend ? edge : SelectionLength == 0 ? SelectionStart : _projectionAnchor;
        if (anchor < 0 || anchor > Text.Length ||
            (extend && SelectionLength != 0 && anchor != SelectionStart &&
             anchor != SelectionStart + SelectionLength && _selectedProjection == null)) return false;
        _selectedProjection = null;
        if (extend && Math.Abs(edge - anchor) == Text.Length) SelectQuery();
        else Select(Math.Min(edge, anchor), Math.Abs(edge - anchor));
        _projectionAnchor = anchor;
        return true;
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        CoreVirtualKeyStates ctrl = Window.Current.CoreWindow.GetKeyState(VirtualKey.Control);
        CoreVirtualKeyStates alt = Window.Current.CoreWindow.GetKeyState(VirtualKey.Menu);
        CoreVirtualKeyStates shift = Window.Current.CoreWindow.GetKeyState(VirtualKey.Shift);

        // Do not expand an IME-safe logical selection for a handled key
        // or the TextBox case toggle suppressed by the Find shortcut.
        if (e.Handled || (e.Key == VirtualKey.F3 && shift.HasFlag(CoreVirtualKeyStates.Down) &&
            ((ctrl | alt) & CoreVirtualKeyStates.Down) == 0)) return;

        if (!_composing && e.Key == VirtualKey.A && ctrl.HasFlag(CoreVirtualKeyStates.Down) &&
            ((alt | shift) & CoreVirtualKeyStates.Down) == 0 && _projected)
        {
            SelectQuery();
            e.Handled = true;
            return;
        }
        if (((ctrl | alt) & CoreVirtualKeyStates.Down) == 0 &&
            (MoveToProjectionEdge(e.Key, shift.HasFlag(CoreVirtualKeyStates.Down)) ||
             (e.Key is VirtualKey.Left or VirtualKey.Right &&
              MoveAcrossProjectionBreak(e.Key == VirtualKey.Left, shift.HasFlag(CoreVirtualKeyStates.Down)))))
        {
            e.Handled = true;
            return;
        }
        if (e.Key is VirtualKey.Back or VirtualKey.Delete && ctrl.HasFlag(CoreVirtualKeyStates.Down) &&
            ((alt | shift) & CoreVirtualKeyStates.Down) == 0 && DeleteProjectedWord(e.Key == VirtualKey.Back))
        {
            e.Handled = true;
            return;
        }
        if (PrepareNativeKey(e.Key, ctrl, alt, shift)) base.OnKeyDown(e);
    }

    private bool PrepareNativeKey(VirtualKey key, CoreVirtualKeyStates ctrl, CoreVirtualKeyStates alt, CoreVirtualKeyStates shift)
    {
        // Enter is a command. Expanding the selection would cancel a pending paste.
        if (AcceptsReturn && key == VirtualKey.Enter) return false;

        // VK_PROCESSKEY belongs to the IME, which may start composition
        // after this key event. Preserve the small physical selection.
        if (_selectedProjection != null && key != (VirtualKey)229 &&
            key is not (VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or
                VirtualKey.CapitalLock or VirtualKey.NumberKeyLock or VirtualKey.Scroll))
        {
            var clipboard = (key is VirtualKey.C or VirtualKey.V or VirtualKey.X or VirtualKey.Insert &&
                ctrl.HasFlag(CoreVirtualKeyStates.Down) && ((alt | shift) & CoreVirtualKeyStates.Down) == 0) ||
                (key is VirtualKey.Insert or VirtualKey.Delete && shift.HasFlag(CoreVirtualKeyStates.Down) &&
                 ((alt | ctrl) & CoreVirtualKeyStates.Down) == 0);
            if (!clipboard) ExpandSelection();
        }

        if (key is VirtualKey.Back or VirtualKey.Delete &&
            ((ctrl | alt | shift) & CoreVirtualKeyStates.Down) == 0)
            SkipProjectionBreak(key == VirtualKey.Back);
        return true;
    }
}
