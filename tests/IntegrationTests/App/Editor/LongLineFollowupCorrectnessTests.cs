// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.Graphics.Display;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class LongLineScrollPerformanceTests
{
    private static async Task CheckNonzeroSavedOffsetsAsync(StringBuilder log, string prefix)
    {
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
        foreach (var scenario in new[] { "shallow", "deep", "old-x", "beyond-end", "eof", "caret",
            "single-shallow", "single-deep", "caret-pair", "annotation" })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            editor.PhasesDraw = phases;
            editor.BufferedDraw = false;
            var single = scenario.StartsWith("single-", StringComparison.Ordinal) || scenario == "annotation";
            var longRows = single ? 1 : scenario == "caret-pair" ? 2 : 3;
            var exactWorkset = single || scenario == "caret-pair";
            core.SetText(prefix + MakeDistinctLines(longRows, 96 * 1024) + (scenario == "eof" ? "" : prefix));
            if (scenario == "annotation")
            {
                editor.AnnotationSetText(64, "one annotation\nsecond annotation");
                editor.AnnotationVisible = AnnotationVisible.Standard;
            }
            var expected = core.GetText();
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
            if (scenario is "shallow" or "eof" or "single-shallow" or "single-deep" or "caret-pair" or "annotation")
            {
                await AfterPaintAsync(editor, () => editor.ScrollWidth = 1);
                await SettleAsync();
                Check(FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Collapsed,
                    "The saved-X fixture must begin without a horizontal scrollbar.");
            }
            if (scenario == "old-x")
                await AfterPaintAsync(editor, () => editor.XOffset = 200_000);
            var requested = scenario is "deep" or "single-deep" or "annotation" ? 200_000 : scenario == "beyond-end" ? 2_000_000 : 2_000;
            var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
            var caret = scenario is "caret" or "caret-pair" ? editor.PositionFromLine(65) + 600 : 0;
            NativeMethods.PauseWorkers(1);
            var trace = EditorUiTrace.Start();
            try
            {
                if (caret != 0) editor.SetSelection(caret, caret);
                var target = scenario == "eof" ? editor.LineCount - 1 : 64;
                await AfterPaintAsync(editor, () => view.RestoreViewport(requested / scale, target, 0, 0, false),
                    acceptsPaint: () => !view.IsViewportRestorePending && editor.FirstVisibleLine > 0 && editor.XOffset == requested);
                var actualTop = editor.FirstVisibleLine;
                Check(scenario == "eof" ? actualTop < 64 : actualTop == 64,
                    "Saved-X restoration must clamp its physical anchor against the arranged viewport.");
                Check(FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Visible,
                    "A saved nonzero X must publish a usable horizontal canvas while geometry is pending.");
                foreach (var line in Enumerable.Range(64, longRows))
                {
                    var state = NativeMethods.LeadingPaintState(editor.DirectPointer, line);
                    Check(exactWorkset || (scenario == "caret" && line == 65) ? state == 0 : (state & 1) != 0,
                        "Only the visible interior-caret row should require exact geometry during saved-X restoration.");
                }
                var first = trace.Drain();
                Check(first.Dropped == 0 && CountLayouts(first).Adoptions == 0 &&
                    (caret != 0 ? CountLayouts(first).Rebuilds >= 1 : !HasPhase(first, 21)),
                    "A saved-X restore must not synchronously finish unqueried pending long rows.");
                // Subscribe before a fresh repaint at the final clamped top.
                // EOF can gain a display row when the scrollbar appears.
                using var painted = new CorrectPaintLatch(editor, 64, longRows, viewportTop: actualTop);
                await AfterPaintAsync(editor, () => editor.XOffset = requested - 1, actionBeginning: painted.Begin);
                var covering = scenario is not ("deep" or "beyond-end");
                if (covering)
                    await WaitForCorrectPreviewsAsync(log, "saved-x/" + scenario + "/" + phases, editor, 64,
                        painted.RequestQpc, longRows, painted);
                else
                    Check(Enumerable.Range(64, longRows).All(line => (NativeMethods.LeadingPaintState(editor.DirectPointer, line) & 4) != 0),
                        "A deep saved offset outside the bounded prefix must defer safely while Full is paused.");
                var pending = trace.Drain();
                Check(pending.Dropped == 0 && !HasPhase(pending, 21) && CountLayouts(pending).Adoptions == 0,
                    "Pending saved-X repaint must not promote unrelated complete physical lines.");
                NativeMethods.PauseWorkers(0);
                await WaitForFullWidthAsync(log, "background/saved-x-" + scenario, editor, trace,
                    expectedAdoptions: exactWorkset ? 0 : scenario == "caret" ? 2 : 3);
                if (!covering)
                    await WaitForCorrectPreviewsAsync(log, "saved-x/full-" + scenario + "/" + phases, editor, 64,
                        painted.RequestQpc, longRows, painted);
                Check(editor.FirstVisibleLine == actualTop && editor.XOffset == requested - 1 &&
                    !view.IsViewportRestorePending && editor.Selections == 1 &&
                    editor.CurrentPos == caret && editor.Anchor == caret && core.GetText() == expected,
                    "Full must preserve the saved absolute LTR offset, anchor and normalized bytes.");
                if (scenario == "eof")
                {
                    var vertical = FindFollowupScrollBar(view, "VerticalScrollBar");
                    Check(vertical != null && Math.Abs(vertical.Value - vertical.Maximum) <= 1,
                        "The EOF anchor must remain at the bottom after scrollbar layout and Full.");
                }
                foreach (var line in Enumerable.Range(64, longRows))
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Saved-X background geometry must match the exact layout at every byte.");
            }
            finally
            {
                NativeMethods.PauseWorkers(0);
                try { trace.Stop(); }
                finally { Window.Current.Content = null; }
            }
            log.AppendLine($"PASS: saved-X {scenario} preserves fallback/preview, caret and EOF behavior ({phases}).");
        }
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
            await CheckSavedOffsetScrollbarRetryAsync(log, prefix, phases);
    }

    private static async Task CheckSavedOffsetScrollbarRetryAsync(StringBuilder log, string prefix, PhasesDraw phases)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        editor.PhasesDraw = phases;
        editor.BufferedDraw = false;
        core.SetText(prefix + MakeDistinctLines(1, 96 * 1024) + "Short\nShort\n" +
            MakeDistinctLines(1, 96 * 1024) + prefix);
        var expected = core.GetText();
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);
        await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
        await AfterPaintAsync(editor, () => editor.ScrollWidth = 1);
        await SettleAsync();
        Check(FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Collapsed,
            "The retry fixture must start without a horizontal scrollbar.");
        var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
        var lineHeight = editor.TextHeight(0) / scale;
        // Keep useful text height even with expanded 16-17 DIP scrollbars.
        // The second long row is separated by two short physical rows.
        core.Height = 4 * lineHeight;
        var steps = 0;
        async Task PaintHeightAsync(int pixels)
        {
            Check(++steps <= 2 * editor.TextHeight(0) + 8, "The retry fixture did not find the second-row boundary.");
            await AfterPaintAsync(editor, () =>
            {
                core.Height += pixels / scale;
                core.UpdateLayout();
                editor.XOffset = editor.XOffset == 0 ? 1 : 0;
            });
        }
        await PaintHeightAsync(0);
        while (NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 3) != 0) await PaintHeightAsync(-1);
        do { await PaintHeightAsync(1); }
        while (NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 3) == 0);
        await PaintHeightAsync(1);
        NativeMethods.PauseWorkers(1);
        var trace = EditorUiTrace.Start();
        try
        {
            await AfterPaintAsync(editor, () => view.RestoreViewport(2_000 / scale, 64, 0, 0, false),
                acceptsPaint: () => !view.IsViewportRestorePending && editor.FirstVisibleLine == 64);
            await WaitForLayoutQuiescenceAsync(editor);
            await WaitForWorkersAsync();
            var observed = trace.Drain();
            Check(observed.Dropped == 0 && HasPhase(observed, 21) && CountLayouts(observed).Adoptions == 0 &&
                CountLayouts(observed).Rebuilds >= 1 && editor.XOffset == 2_000 &&
                FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Visible &&
                NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 0 &&
                NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 67) == 0 &&
                (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 && core.GetText() == expected,
                "Scrollbar layout must re-evaluate two candidates as one and leave an exact row without orphaned jobs.");
            Check(NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0,
                "The single remaining row must retain exact geometry after the restore retry.");
        }
        finally
        {
            NativeMethods.PauseWorkers(0);
            try { trace.Stop(); }
            finally { Window.Current.Content = null; }
        }
        log.AppendLine($"PASS: saved-X scrollbar retry drops the second candidate and settles exact geometry ({phases}).");
    }

    private static async Task CheckMultipleStreamPreviewsAsync(StringBuilder log, string prefix)
    {
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
        foreach (var covered in new[] { false, true })
        foreach (var unicode in new[] { false, true })
        foreach (var visibleCaret in new[] { false, true })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            editor.PhasesDraw = phases;
            editor.BufferedDraw = false;
            var rows = MakeDistinctLines(3, 96 * 1024).Replace("é", "ee", StringComparison.Ordinal).Split('\n');
            if (unicode)
            {
                var head = string.Concat(Enumerable.Repeat("a\u0301\U0001F642 ", 16));
                for (var index = 0; index < 3; index++) rows[index] = head + rows[index][head.Length..];
            }
            core.SetText(prefix + string.Join('\n', rows) + prefix);
            var expected = core.GetText();
            var firstAnchor = editor.PositionFromLine(65) + 180;
            var secondAnchor = editor.PositionFromLine(65) + 280;
            var secondCaret = visibleCaret ? editor.PositionFromLine(65) + 600 : editor.Length - 1;
            // Stream anchors introduce breaks inside/near the clip. An optional
            // second caret on row 65 must keep that row exact, independently.
            editor.SetSelection(0, firstAnchor);
            // Mount among short rows before making the additional caret main.
            // Otherwise the constructor's implicit caret restore prewarms 65/66.
            view.RestoreViewport(0, 0, 0, 0, false);
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
            Check(editor.FirstVisibleLine == 0 && Enumerable.Range(64, 3).All(line =>
                NativeMethods.LastCorrectLinePaint(editor.DirectPointer, line) == 0),
                "Multi-stream setup must leave all target long rows cold before changing the main caret.");
            NativeMethods.PauseWorkers(1);
            var trace = EditorUiTrace.Start();
            try
            {
                if (covered)
                {
                    using var setup = new CorrectPaintLatch(editor, 64, 3);
                    await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false), actionBeginning: setup.Begin);
                    await WaitForCorrectPreviewsAsync(log, "multi-stream/setup", editor, 64, setup.RequestQpc, 3, setup);
                    var setupTrace = trace.Drain();
                    Check(setupTrace.Dropped == 0 && CountLayouts(setupTrace).Adoptions == 0,
                        "Covered multi-stream setup must retain paused pending previews.");
                }
                using var painted = new CorrectPaintLatch(editor, 64, 3);
                await AfterPaintAsync(editor, () =>
                {
                    editor.AddSelection(secondCaret, secondAnchor);
                    if (covered)
                    {
                        editor.XOffset = 200;
                    }
                    else view.RestoreViewport(0, 64, 0, 0, false);
                }, actionBeginning: painted.Begin);
                await WaitForCorrectPreviewsAsync(log, "multi-stream/" + covered + "/" + unicode + "/" + phases,
                    editor, 64, painted.RequestQpc, 3, painted);
                Check(editor.Selections == 2 && editor.GetSelectionNCaret(0) == 0 &&
                    editor.GetSelectionNAnchor(0) == firstAnchor && editor.GetSelectionNCaret(1) == secondCaret &&
                    editor.GetSelectionNAnchor(1) == secondAnchor && Enumerable.Range(64, 3).All(line =>
                        NativeMethods.LeadingPaintState(editor.DirectPointer, line) == (visibleCaret && line == 65 ? 0 : 3)),
                    $"Multiple stream selections must preserve every endpoint and covered text while Full is paused: " +
                    $"covered={covered} unicode={unicode} visibleCaret={visibleCaret} phases={phases} count={editor.Selections} " +
                    $"caret0={editor.GetSelectionNCaret(0)}/0 anchor0={editor.GetSelectionNAnchor(0)}/{firstAnchor} " +
                    $"caret1={editor.GetSelectionNCaret(1)}/{secondCaret} anchor1={editor.GetSelectionNAnchor(1)}/{secondAnchor} " +
                    $"states={string.Join(',', Enumerable.Range(64, 3).Select(line => NativeMethods.LeadingPaintState(editor.DirectPointer, line)))}.");
                var pending = trace.Drain();
                Check(pending.Dropped == 0 && (visibleCaret ? CountLayouts(pending).Rebuilds >= 1 : !HasPhase(pending, 21)) &&
                    CountLayouts(pending).Adoptions == 0,
                    "Multiple stream ranges must not force unrelated visible rows into synchronous full geometry.");
                var main = editor.MainSelection;
                NativeMethods.PauseWorkers(0);
                await WaitForFullWidthAsync(log, "background/multi-stream", editor, trace, expectedAdoptions: visibleCaret ? 2 : 3);
                Check(editor.FirstVisibleLine == 64 && editor.XOffset == (covered ? 200 : 0) &&
                    editor.Selections == 2 && editor.MainSelection == main && editor.GetSelectionNCaret(0) == 0 &&
                    editor.GetSelectionNAnchor(0) == firstAnchor && editor.GetSelectionNCaret(1) == secondCaret &&
                    editor.GetSelectionNAnchor(1) == secondAnchor && core.GetText() == expected,
                    "Full must preserve all stream ranges, their main selection, viewport and normalized bytes.");
                foreach (var line in Enumerable.Range(64, 3))
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Multi-stream ASCII/UTF-8 geometry must match exact layout at every byte.");
            }
            finally
            {
                NativeMethods.PauseWorkers(0);
                try { trace.Stop(); }
                finally { Window.Current.Content = null; }
            }
            log.AppendLine($"PASS: multi-stream covered={covered} unicode={unicode} visibleCaret={visibleCaret} keeps correct previews and exact final geometry ({phases}).");
        }
    }

    private static ScrollBar FindFollowupScrollBar(DependencyObject root, string name)
    {
        if (root is ScrollBar scroll && scroll.Name == name) return scroll;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindFollowupScrollBar(VisualTreeHelper.GetChild(root, index), name) is { } found) return found;
        return null;
    }
}
