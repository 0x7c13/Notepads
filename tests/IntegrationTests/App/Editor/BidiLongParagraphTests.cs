// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.FindAndReplace;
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
    private static async Task CheckDistantSearchAsync(TextEditorCore core, Editor native, EditorBaseControl view)
    {
        await LoadAsync(core, native, "needle\r" + new string('\r', 100), false);
        native.FirstVisibleLine = 1;
        native.SetSel(0, 7);
        native.ScrollRange(7, 0);
        bool RowVisible(long position)
        {
            var top = native.PointYFromPosition(position);
            return top >= 0 && top + native.TextHeight(0) <= view.ActualHeight * view.XamlRoot.RasterizationScale;
        }
        Check(RowVisible(0), "ScrollRange must expose a match ending at the first visible row");
        var distant = native.PositionFromLine(native.LinesOnScreen + 3);
        native.SetSel(0, distant);
        native.ScrollRange(distant, 0);
        Check(RowVisible(distant),
            "An oversized search range keeps its active row fully visible");

        await LoadAsync(core, native, new string('x', 2400) + "START\r" + new string('א', 400), false);
        var acrossRows = "START\r" + new string('א', 8);
        await core.FindAsync(new SearchContext(acrossRows));
        var rtlX = native.PointXFromPosition(native.PositionAfter(native.PositionFromLine(1)));
        Check(core.GetSelectedText() == acrossRows &&
            rtlX >= 0 && rtlX < view.ActualWidth * view.XamlRoot.RasterizationScale,
            $"A distant first row cannot push the selected RTL text past the right edge (x={rtlX})");

        foreach (var leading in new[] { "", "A" })
        {
            await LoadAsync(core, native, leading + new string('א', 2000) + "בZ", false);
            await core.FindAsync(new SearchContext("ב"));
            var selectedX = native.PointXFromPosition(native.SelectionStart);
            Check(core.GetSelectedText() == "ב" && selectedX >= 0 && selectedX < view.ActualWidth * view.XamlRoot.RasterizationScale,
                "A short RTL match remains visible when the following LTR caret is a full run away");
        }

        foreach (var (unit, needle, rtl) in new[]
        {
            ("abcdef ", "NEAR-END", false),
            ("abc אבג 🌿 e\u0301 ", "NEAR-END", false),
            ("abc אבג 🌿 e\u0301 ", "שלום", false),
            ("abc אבג 🌿 e\u0301 ", "NEAR-END", true)
        })
        {
            var prefix = string.Concat(Enumerable.Repeat(unit, 1800)) + "left ";
            var text = prefix + needle + " right " + string.Concat(Enumerable.Repeat(unit, 200));
            var start = Encoding.UTF8.GetByteCount(prefix);
            var end = start + Encoding.UTF8.GetByteCount(needle);
            await LoadAsync(core, native, text, rtl);
            void CheckResult(string route)
            {
                Check(native.SelectionStart == start && native.SelectionEnd == end && native.CurrentPos == end,
                    $"Search keeps the exact UTF-8 range and active end ({route}, {needle}, RTL={rtl})");
                var width = view.ActualWidth * view.XamlRoot.RasterizationScale;
                for (long pos = start; pos <= end; pos = native.PositionAfter(pos))
                {
                    var x = native.PointXFromPosition(pos);
                    Check(x >= 0 && x < width,
                        $"Full search match visible ({route}, {needle}, RTL={rtl}, byte={pos}, x={x}, width={width})");
                }
            }

            var query = new SearchContext(needle);
            native.GotoPos(native.Length);
            await core.FindAsync(query);
            CheckResult("wrap from end");
            native.GotoPos(0);
            await core.FindAsync(query);
            CheckResult("from start");
            native.GotoPos(native.Length);
            await core.FindAsync(new SearchContext(needle, useRegex: true), previous: true);
            CheckResult("previous regex");
            var results = await core.FindAllAsync(query, default);
            native.GotoPos(native.Length);
            Check(core.NavigateSearchResult(results, 0), "Find All result is current");
            CheckResult("Find All");
        }

        // A new RTL run can grow beyond the right edge while its caret stays visible.
        var tail = string.Concat(Enumerable.Repeat("abc אבג 🌿 e\u0301 ", 38000)) + "VISIBLE-END";
        await LoadAsync(core, native, tail + "\"}", false);
        await AfterPaintAsync(native, () => native.GotoPos(native.Length));
        await AfterPaintAsync(native, () => native.GotoPos(native.Length - 2));
        await AfterPaintAsync(native, () => core.TypeText("אב"));
        await AfterPaintAsync(native, () => core.TypeText("测试🌿"));
        var right = view.ActualWidth * view.XamlRoot.RasterizationScale;
        var before = native.PointXFromPosition(native.CurrentPos);
        var edge = (int)right - native.TextHeight(0);
        if (before < edge)
            await AfterPaintAsync(native, () => native.XOffset += before - edge);
        Check(native.PointXFromPosition(native.CurrentPos) >= edge - 1, "Input starts near the right edge");
        var insertAt = native.CurrentPos;
        await AfterPaintAsync(native, () => core.TypeText("مرحبا"));
        Equal(tail + "אב测试🌿مرحبا\"}", core.GetText(), "Mixed typing preserves the JSON suffix");
        for (long pos = native.CurrentPos - Encoding.UTF8.GetByteCount("مرحبا"); pos <= native.CurrentPos;
            pos = native.PositionAfter(pos))
        {
            var x = native.PointXFromPosition(pos);
            Check(x >= 0 && x < right, $"Arabic input visible at right edge (byte={pos}, x={x}, width={right})");
        }

        // A selection replacement can create the same RTL run at the edge.
        await AfterPaintAsync(native, () => native.SetSel(insertAt, native.CurrentPos));
        await AfterPaintAsync(native, () => core.TypeText("X"));
        await AfterPaintAsync(native, () => native.SetSel(insertAt + 1, insertAt));
        var xStart = native.PointXFromPosition(insertAt);
        if (xStart < edge)
            await AfterPaintAsync(native, () => native.XOffset += xStart - edge);
        Check(native.PointXFromPosition(insertAt) >= edge - 1, "Replacement starts near the right edge");
        await AfterPaintAsync(native, () => core.TypeText("مرحبا"));
        Equal(tail + "אב测试🌿مرحبا\"}", core.GetText(), "Only the selected placeholder changes");
        for (var pos = insertAt; pos <= native.CurrentPos; pos = native.PositionAfter(pos))
        {
            var x = native.PointXFromPosition(pos);
            Check(x >= 0 && x < right, $"Arabic replacement visible at right edge (byte={pos}, x={x}, width={right})");
        }
        await AfterPaintAsync(native, core.Undo);
        Equal(tail + "אב测试🌿X\"}", core.GetText(), "Undo returns the selected placeholder");
    }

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
