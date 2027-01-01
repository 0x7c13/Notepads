// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

// Test-only access to the production command adapters, without synthesizing
// keyboard state or changing the public editor API.
using System.Threading.Tasks;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    internal Task<string> TestWebSelectionRead => _webSearchRead.Read;
    internal System.Action<string> SearchStageObserver { get; set; }
    partial void TraceSearchStage(string stage) => SearchStageObserver?.Invoke(stage);

    internal bool TestHandleCoreCommand(Windows.System.VirtualKey key, Windows.System.VirtualKeyModifiers modifiers) =>
        HandleEditorCommand(key, modifiers);
    internal void TestIndentation(bool remove) => ChangeIndentation(remove);
    internal void TestDeleteBack() => DeleteBackWithUnindent();
    internal void TestJoinLines() => JoinText();
    internal void TestMoveWords(bool right) => MoveWords(right);
    internal bool TestHasAddedLogEntry => _hasAddedLogEntry;
    internal void TestEnter() => EnterWithAutoIndentation();

    internal bool TestFailNextPaste { get; set; }
    internal string TestExpectedPaste { get; set; }
    partial void ValidateClipboardPaste(string text)
    {
        // The OS clipboard can change between the driver's check and GetTextAsync.
        if (TestExpectedPaste == null ? Clipboard.UseSystemClipboard : text != TestExpectedPaste)
            throw new System.InvalidOperationException("The clipboard changed before the test paste.");
        TestExpectedPaste = null;
    }
    partial void BeforePasteText()
    {
        if (!TestFailNextPaste) return;
        TestFailNextPaste = false;
        throw new System.OutOfMemoryException("Injected paste failure.");
    }
    internal void TestCharAdded() => OnNativeCharAdded(Native, null);
    internal void TestFlushTypedIndentation() => FlushTypedIndentation();
    internal bool TestTypedIndentationPending => _typedIndentationQueued;
    internal void TestApplyTypedIndentation(long version, long pos) => ApplyTypedIndentation(version, pos, pos - 1);
    internal long TestIndentationCheckedVersion => _indentationCheckedVersion;
    internal Task TestQueueThemeUpdateAsync() => UpdateThemeAsync();
    internal void TestInvalidateThemePalette() => _palette = null;
    internal void TestForceThemeUpdate() => ApplyTheme(force: true);
    internal static int TestNativeFontSize(double value) => ToNativeFontSize(value);
    internal (long, long) TestRawBracePair() => FindBracePair();
    internal (long, long) TestRawOccurrenceRange() => GetOccurrenceSampleRange();
    internal void TestRawOccurrences(long start, long end)
    {
        Native.IndicatorCurrent = OccurrenceIndicator;
        Native.IndicatorClearRange(0, Native.Length);
        HighlightOccurrences(start, end, (0, Native.Length));
    }
}
