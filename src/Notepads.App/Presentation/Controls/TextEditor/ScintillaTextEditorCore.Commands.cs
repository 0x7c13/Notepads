// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Features.WebSearch;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Input;
using Notepads.Presentation.Workspace;
using Windows.ApplicationModel.Resources;
using Windows.System;
using Windows.UI.Xaml;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    private KeyboardCommandHandler GetKeyboardCommandHandler()
    {
        return new KeyboardCommandHandler(
        [
            new(VirtualKeyModifiers.Control, VirtualKey.Z, () => Undo()),
            new(VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.Z, () => Redo()),
            new(VirtualKeyModifiers.Control, VirtualKey.C, () => { if (CanSelect) CopyTextToWindowsClipboardRequested?.Invoke(this, EventArgs.Empty); }),
            new(VirtualKeyModifiers.Control, VirtualKey.X, () => { if (CanEditFromKeyboard()) CutSelectedTextToWindowsClipboardRequested?.Invoke(this, EventArgs.Empty); }),
            new(VirtualKeyModifiers.Control, VirtualKey.V, () => PasteFromKeyboardCommand()),
            new(VirtualKeyModifiers.Shift, VirtualKey.Insert, () => PasteFromKeyboardCommand()),
            new(VirtualKeyModifiers.Control, VirtualKey.Insert, () => { if (CanSelect) CopyTextToWindowsClipboardRequested?.Invoke(this, EventArgs.Empty); }),
            new(VirtualKeyModifiers.Shift, VirtualKey.Delete, () => { if (CanEditFromKeyboard()) CutSelectedTextToWindowsClipboardRequested?.Invoke(this, EventArgs.Empty); }),
            new(VirtualKeyModifiers.Menu, VirtualKey.Z, () => ToggleWordWrapFromCommand()),
            new(VirtualKeyModifiers.Control, VirtualKey.L, () => SetReadingOrderFromCommand(false)),
            new(VirtualKeyModifiers.Control, VirtualKey.R, () => SetReadingOrderFromCommand(true)),
            new(VirtualKeyModifiers.Control, VirtualKey.Add, () => IncreaseFontSize(0.1)),
            new(VirtualKeyModifiers.Control, (VirtualKey)187, () => IncreaseFontSize(0.1)),
            new(VirtualKeyModifiers.Control, VirtualKey.Subtract, () => DecreaseFontSize(0.1)),
            new(VirtualKeyModifiers.Control, (VirtualKey)189, () => DecreaseFontSize(0.1)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number0, () => ResetFontSizeToDefault()),
            new(VirtualKeyModifiers.Control, VirtualKey.NumberPad0, () => ResetFontSizeToDefault()),
            new(VirtualKeyModifiers.None, VirtualKey.F5, InsertDateTime),
            new(VirtualKeyModifiers.Control, VirtualKey.E, async () => await SearchInWebAsync()),
            new(VirtualKeyModifiers.Control, VirtualKey.D, () => { if (CanEditFromKeyboard()) Native.SelectionDuplicate(); }),
            new(VirtualKeyModifiers.Control, VirtualKey.J, () => JoinText()),
            new(VirtualKeyModifiers.None, VirtualKey.Tab, () => ChangeIndentation(false)),
            new(VirtualKeyModifiers.Shift, VirtualKey.Tab, () => ChangeIndentation(true)),
            new(VirtualKeyModifiers.None, VirtualKey.Back, () => DeleteBackWithUnindent()),
            new(VirtualKeyModifiers.Menu, VirtualKey.Up, () => { if (CanEditFromKeyboard()) Native.MoveSelectedLinesUp(); }),
            new(VirtualKeyModifiers.Menu, VirtualKey.Down, () => { if (CanEditFromKeyboard()) Native.MoveSelectedLinesDown(); }),
            new(VirtualKeyModifiers.Menu, VirtualKey.Left, () => MoveWords(false)),
            new(VirtualKeyModifiers.Menu, VirtualKey.Right, () => MoveWords(true)),
            new(VirtualKeyModifiers.None, VirtualKey.Enter, () => EnterWithAutoIndentation()),
            new(VirtualKeyModifiers.Shift, VirtualKey.Enter, () => EnterWithAutoIndentation()),
        ]);
    }

    private bool HandleEditorCommand(VirtualKey key, VirtualKeyModifiers modifiers)
    {
        if (_keyboardCommandHandler.Handle(key, modifiers)) return true;
        // Ordinary typing and Delete belong to the native editor. Explain
        // a blocked edit without handling the key or replaying it later.
        if (_replacement != null && (modifiers is VirtualKeyModifiers.None or VirtualKeyModifiers.Shift) &&
            (key is VirtualKey.Delete or VirtualKey.Space ||
             (int)key >= (int)VirtualKey.A && (int)key <= (int)VirtualKey.Z ||
             (int)key >= (int)VirtualKey.Number0 && (int)key <= (int)VirtualKey.Number9) &&
            !_view.IsComposing && !_view.HasTextStoreLock)
            CanEditFromKeyboard();
        return false;
    }

    private bool CanEditFromKeyboard()
    {
        if (CanEdit) return true;
        if (CanSelect && (HasPendingReplacement || _replacement is { RegexActive: true }) && Native.ReadOnly)
            NotificationCenter.Instance.PostNotification(ResourceLoader.GetForCurrentView().GetString("EditorTools_ReplacementBusy"), 2000);
        return false;
    }

    private void InsertDateTime()
    {
        if (CanEditFromKeyboard()) TypeText(DateTime.Now.ToString(CultureInfo.CurrentCulture));
    }

    private void PasteFromKeyboardCommand()
    {
        if (!CanEditFromKeyboard()) return;
        var work = PastePlainTextFromWindowsClipboardForCommandAsync(CaptureOwnerCommandAdmission?.Invoke());
        ObservePasteCommandTask(work);
    }

    partial void ObservePasteCommandTask(Task work);

    private void SetReadingOrderFromCommand(bool rightToLeft)
    {
        // Diff snapshots inherit one reading order when prepared. Switching
        // only the focused pane would make the comparison inconsistent.
        if (!_disposed && IsInputEnabled && !_diffPreview) RightToLeftReadingOrder = rightToLeft;
    }

    private void JoinText()
    {
        if (!CanEditFromKeyboard()) return;
        var first = Native.LineFromPosition(Native.SelectionStart);
        var last = Native.LineFromPosition(Native.SelectionEnd);
        if (last > first && Native.SelectionEnd == Native.PositionFromLine(last)) last--;
        if (first == last) return;
        var start = Native.PositionFromLine(first);
        var end = Native.GetLineEndPosition(last);
        Native.SetTargetRange(start, end);
        Native.LinesJoin();
        Native.SetSel(start, Native.TargetEnd);
        Native.ScrollCaret();
    }

    private void MoveWords(bool right)
    {
        // A rectangle can span disjoint runs even on one bidi line. Its
        // bounding range includes text the user did not select.
        if (!CanEditFromKeyboard() || Native.Selections != 1) return;
        var start = Native.SelectionStart;
        var end = Native.SelectionEnd;
        if (start == end)
        {
            start = Native.WordStartPosition(start, true);
            end = Native.WordEndPosition(end, true);
        }
        if (start == end) return;
        long otherStart, otherEnd;
        if (right)
        {
            otherStart = end;
            while (otherStart < Native.Length && Native.WordEndPosition(otherStart, true) == otherStart)
                otherStart = Native.PositionAfter(otherStart);
            otherEnd = Native.WordEndPosition(otherStart, true);
        }
        else
        {
            otherEnd = start;
            while (otherEnd > 0 && Native.WordStartPosition(otherEnd, true) == otherEnd)
                otherEnd = Native.PositionBefore(otherEnd);
            otherStart = Native.WordStartPosition(otherEnd, true);
        }
        if (otherStart == otherEnd) return;
        var word = ReadRange(start, end);
        var other = ReadRange(otherStart, otherEnd);
        var separator = right ? ReadRange(end, otherStart) : ReadRange(otherEnd, start);
        var rangeStart = right ? start : otherStart;
        var rangeEnd = right ? otherEnd : end;
        ReplaceRange(rangeStart, rangeEnd, right ? other + separator + word : word + separator + other);
        var selectionStart = right ? rangeStart + Encoding.UTF8.GetByteCount(other) + Encoding.UTF8.GetByteCount(separator) : rangeStart;
        Native.SetSel(selectionStart, selectionStart + Encoding.UTF8.GetByteCount(word));
    }

    private bool _hasAddedLogEntry;
    public void TryInsertNewLogEntry()
    {
        if (!CanEdit) return;
        // Only a standalone first line opts into automatic edits.
        // Configuration keys such as .LOGICAL_SETTINGS are ordinary text.
        if (_hasAddedLogEntry || Native.GetLineEndPosition(0) != 4 || Native.GetCharAt(0) != '.'
            || Native.GetCharAt(1) != 'L' || Native.GetCharAt(2) != 'O' || Native.GetCharAt(3) != 'G')
        {
            return;
        }

        _hasAddedLogEntry = true;
        var previousLength = Native.Length;
        Native.SetSel(previousLength, previousLength);
        TypeText("\r" + DateTime.Now.ToString("h:mm tt M/dd/yyyy") + "\r");
        // Follow the new entry after layout and wrapping are ready, even if the
        // old viewport was already painted. PasteText only scrolls immediately.
        if (Native.Length > previousLength)
            SetScrollViewerInitPosition(0, 0);
    }

    internal void ToggleWordWrapFromCommand()
    {
        if (CanSelect) TextWrapping = TextWrapping == TextWrapping.NoWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }

    private long _webSearchRequest;
    private (Func<bool> Current, Task<string> Read) _webSearchRead;

    internal async Task<string> ReadWebSearchTextAsync()
    {
        var request = ++_webSearchRequest;
        if (!CanSelect) return null;
        // Share the text, never the mutable native page cursor. An unordered
        // rectangle may already be copying or sorting thousands of ranges.
        var pending = _webSearchRead;
        if (pending.Read is not { IsCompleted: false } || !pending.Current())
        {
            if (!HasSelection) return null;
            pending = StartWebSearchRead();
            if (pending.Read.IsCompleted) return await pending.Read;
            _webSearchRead = pending;
        }
        try
        {
            var text = await pending.Read;
            return request == _webSearchRequest && pending.Current() ? text : null;
        }
        finally
        {
            if (_webSearchRead.Read == pending.Read) _webSearchRead = default;
        }
    }

    private (Func<bool> Current, Task<string> Read) StartWebSearchRead()
    {
        // Direct core calls can target an existing, inactive editor. Keep their
        // synchronous admission, but never resume a deferred command on a stale surface.
        var admitted = CaptureSearchAdmission();
        var attachment = _view.DocumentAttachmentGeneration;
        var revision = Native.DocumentRevision;
        var selection = Native.SelectionRevision;
        var count = Native.Selections;
        var mode = Native.SelectionMode;
        var rectangle = mode == WinUIEditor.SelectionMode.Rectangle;
        var wrap = Native.WrapMode;
        var width = _view.ActualWidth;
        var font = FontSize;
        var family = rectangle ? FontFamily?.Source : null;
        var dpi = _dpiScale;
        var margin = rectangle ? Native.GetMarginWidthN(0) : 0;
        var tabWidth = rectangle ? Native.TabWidth : 0;
        bool Current() => admitted() && count == Native.Selections && attachment == _view.DocumentAttachmentGeneration &&
            revision == Native.DocumentRevision && selection == Native.SelectionRevision && mode == Native.SelectionMode &&
            (!rectangle || (wrap == Native.WrapMode && width == _view.ActualWidth && font == FontSize &&
                family == FontFamily?.Source && dpi == _dpiScale && margin == Native.GetMarginWidthN(0) && tabWidth == Native.TabWidth));
        return (Current, ReadSelectionPrefixAsync(Current, count, rectangle));
    }

    private async Task<string> ReadSelectionPrefixAsync(Func<bool> Current, int count, bool rectangle)
    {
        var watch = Stopwatch.StartNew();
        var preparation = Native.CreateSelectionCopyAsync().AsTask();
        var yielded = !preparation.IsCompleted;
        using var ranges = await preparation;
        if (ranges == null || (yielded && !Current())) return null;
        var separator = rectangle ? "\r" : Native.GetCopySeparator();
        const int limit = 2000;
        var prefix = new StringBuilder(limit);
        var retained = 0;

        // Trim before truncation. Once the buffer is full, a later non-space
        // decides whether the buffered spaces are internal or trailing.
        bool Append(string chunk)
        {
            foreach (var value in chunk)
            {
                var ch = value == '\0' ? ' ' : value;
                var space = char.IsWhiteSpace(ch);
                if (prefix.Length == 0 && space) continue;
                if (prefix.Length < limit) prefix.Append(ch);
                if (!space)
                {
                    retained = prefix.Length;
                    if (retained == limit) return true;
                }
            }
            return false;
        }

        WinUIEditor.EditorCopyRange[] page = null;
        var index = 0;
        for (var i = 0; i < count; i++)
        {
            if (page == null || index == page.Length)
            {
                if (i != 0 && (!yielded || watch.ElapsedMilliseconds >= 8))
                {
                    await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
                    if (!Current()) return null;
                    yielded = true;
                    watch.Restart();
                }
                page = ranges.Next();
                if (page.Length == 0) return null;
                index = 0;
            }
            var range = page[index++];
            var start = range.Start;
            do
            {
                if (watch.ElapsedMilliseconds >= 8 || (!yielded && start != range.Start))
                {
                    await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
                    if (!Current()) return null;
                    yielded = true;
                    watch.Restart();
                }
                if (start == range.End) break;
                var end = start + Math.Min(16 * 1024, range.End - start);
                if (end < range.End) end = Native.PositionAfter(Native.PositionBefore(end));
                if (Append(ReadRange(start, end))) break;
                start = end;
            } while (start < range.End);
            if (retained == limit || (range.AppendSeparator && Append(separator))) break;
        }
        if (retained == limit && char.IsHighSurrogate(prefix[limit - 1])) retained--;
        return prefix.ToString(0, retained);
    }

    public async Task SearchInWebAsync()
    {
        try
        {
            var text = await ReadWebSearchTextAsync();
            if (text == null) return;

            if (Uri.TryCreate(text, UriKind.Absolute, out var url) &&
                (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps))
            {
                await Launcher.LaunchUriAsync(url);
            }
            else
            {
                var searchUrl = SearchUrls.GetSearchUrlBySearchEngine(ApplicationPreferences.EditorDefaultSearchEngine, ApplicationPreferences.EditorCustomMadeSearchUrl);
                if (SearchTemplateValidator.TryCreateSearchUri(searchUrl, Uri.EscapeDataString(text), out var searchUri))
                    await Launcher.LaunchUriAsync(searchUri);
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(TextEditorCore)}] Failed to open search link: {ex.Message}");
        }
    }
}
