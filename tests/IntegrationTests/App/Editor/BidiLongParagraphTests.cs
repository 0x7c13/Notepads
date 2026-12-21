// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.TextEditor;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Automation.Text;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class BidiTests
{
    private static async Task CheckLongParagraphAsync(TextEditorCore core, Editor native, EditorBaseControl view)
    {
        const string unit = "abc אבג def ";
        var text = string.Concat(Enumerable.Repeat(unit, 2000));
        var character = unit.Length * 1800 + 4;
        var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, character));
        var end = start + Encoding.UTF8.GetByteCount("אבג");
        var provider = (ITextProvider)FrameworkElementAutomationPeer.CreatePeerForElement(view).GetPattern(PatternInterface.Text);
        foreach (var rtl in new[] { false, true })
        {
            await LoadAsync(core, native, text, rtl);
            await AfterPaintAsync(native, () => native.GotoPos(start));
            var originalX = native.PointXFromPosition(start);
            var range = provider.DocumentRange.Clone();
            range.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
            Check(range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, character) == character &&
                range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 3) == 3,
                "Long paragraph UIA fixture reaches its distant Hebrew word");
            Equal("אבג", range.GetText(-1), "Long paragraph UIA range uses exact logical text");
            CheckRectangles(Rectangles(range), false);
            range.Select();
            Check(native.SelectionStart == start && native.SelectionEnd == end,
                "Distant UIA selection preserves exact UTF-8 bounds");
            native.EmptyUndoBuffer();
            await AfterPaintAsync(native, () => core.TypeText("X"));
            Equal(text.Remove(character, 3).Insert(character, "X"), core.GetText(), "Distant replacement changes only the selected word");
            await AfterPaintAsync(native, core.Undo);
            Equal(text, core.GetText(), "One undo restores the complete long paragraph");
            Check(!core.CanUndo, "Long replacement has a single undo boundary");
            await AfterPaintAsync(native, () => native.GotoPos(start));
            Check(Math.Abs(native.PointXFromPosition(start) - originalX) <= 1,
                "Undo restores distant caret geometry on the same canvas");
            native.EmptyUndoBuffer();
            await AfterPaintAsync(native, () => native.GotoPos(native.Length));
            await AfterPaintAsync(native, () => core.TypeText("\u200c"));
            Equal(text + "\u200c", core.GetText(), "Adding a zero-width tail safely switches to native paragraph layout");
            await AfterPaintAsync(native, core.Undo);
            Equal(text, core.GetText(), "Undo safely restores the eligible dense paragraph");
            Check(!core.CanUndo, "Backend transition retains one undo boundary");
            await AfterPaintAsync(native, () => native.GotoPos(start));
            Check(Math.Abs(native.PointXFromPosition(start) - originalX) <= 1,
                "Returning from zero-width native fallback restores distant caret geometry");
            await AfterPaintAsync(native, () => core.TextWrapping = TextWrapping.Wrap);
            Equal(text, core.GetText(), "Native wrapped fallback retains the exact long document");
            // A transient unwrapped RTL canvas can have the same pixel width
            // as the new viewport. Check the published rows before toggling back.
            Check(native.VisibleFromDocLine(native.LineCount) > 1,
                $"Wrapped long paragraph must publish multiple rows (RTL={rtl})");
            await AfterPaintAsync(native, () => core.TextWrapping = TextWrapping.NoWrap);
            // A visible caret follows reflow. GotoPos(start) can now be a no-op
            // with no subsequent paint and would mask a lost viewport.
            Check(native.CurrentPos == start, "Reflow preserves the distant logical caret");
            Check(Math.Abs(native.PointXFromPosition(start) - originalX) <= 1,
                "Returning from wrapped fallback restores distant unwrapped geometry");
        }

        var prefix = string.Concat(Enumerable.Repeat(unit, 1800)) + "MARK";
        await LoadAsync(core, native, prefix + "-1800 אבג " + string.Concat(Enumerable.Repeat(unit, 200)), true);
        var marker = Encoding.UTF8.GetByteCount(prefix);
        await AfterPaintAsync(native, () => native.GotoPos(marker));
        var x = native.PointXFromPosition(marker);
        // Stay inside the text area: an offscreen caret would already
        // trigger the ordinary reveal path and miss this regression.
        var inset = native.TextHeight(0);
        await AfterPaintAsync(native, () => native.XOffset += x - inset);
        Check(Math.Abs(native.PointXFromPosition(marker) - inset) <= 1,
            "The insertion starts inside the left edge of the RTL viewport");
        foreach (var input in new[] { "下", "中", "789" })
        {
            await AfterPaintAsync(native, () => core.TypeText(input));
            var left = native.PointXFromPosition(marker);
            var right = native.PointXFromPosition(native.CurrentPos);
            Check(left >= 0 && right > left && right < view.ActualWidth * view.XamlRoot.RasterizationScale &&
                native.PointXFromPosition(marker - 4) >= 0,
                $"Typed RTL run and MARK should stay on screen: start={left}, end={right}, scroll={native.XOffset}.");
        }
        Check(core.GetText().Contains("MARK下中789-1800", StringComparison.Ordinal), "RTL reveal preserves text order");
    }
}
