// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Controls;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class LongLineScrollPerformanceTests
{
    internal static async Task RunCorrectnessAsync(StringBuilder log)
    {
        CheckPerformanceInputShapes(log);
        var prefix = string.Concat(Enumerable.Repeat("Short row\n", 64));
        var previous = Window.Current.Content;
        Window.Current.Activate();
        ApplicationView.GetForCurrentView().TryResizeView(new Size(1120, 740));
        await SettleAsync();
        try
        {
            log.AppendLine("Long-line correctness uses generated data only; no external input or performance threshold is required.");
            await CheckResizedPreviewAsync(log, prefix, new string('x', 144 * 1024), false, 260, 900);
            // Three combining marks per base letter keep the 768-byte
            // lookahead too narrow for 900 pixels but wide enough for 420.
            var marked = string.Concat(Enumerable.Repeat("x\u0301\u0301\u0301", 2400));
            await CheckResizedPreviewAsync(log, prefix, marked, true, 260, 900, 420);
            await CheckResizedPreviewAsync(log, prefix, marked, true, 900, 420);
            await CheckRestoredPrefixEligibilityAsync(log, prefix);
            await CheckVisibleCaretReflowAsync(log);
            await CheckPreviewCaretReflowAsync(log);
            await CheckReplacementPanAsync(log);
            await CheckLargeAutomationValueAsync(log);
            await CheckLongUtf8HitTestingAsync(log);
            await CheckLongSegmentCollisionsAsync(log);
            await CheckShortRowWidthsAsync(log);
            // Even em sizes are exactly representable at 200% scaling.
            await CheckDistantBoxEditAsync(log, 640, 20, 320, 127, "AAAאAAAא", "AאAAAAAא");
            await CheckDistantBoxEditAsync(log, 11000, 18, 12, 40, "AAאAAא", "AאAAAא");
            await CheckImplicitRestoreRepairsAsync(log, prefix);
            await CheckImplicitCaretZeroRtlRestoreAsync(log, prefix);
            await CheckBackgroundParagraphAsync(log, prefix);
            await CheckTabWhitespaceBackgroundAsync(log);
            await CheckImplicitCaretZeroWithoutPreviewAsync(log, prefix);
            // Reuse the real viewport/cache assertions with two warm steps.
            // Full 24-step sampling and DirectWrite trials remain opt-in.
            await RunFixtureAsync(log, "unique", prefix + MakeDistinctLines(80, 96 * 1024), 64, false, frames: 2);
            await CheckColdSelectedRowsAsync(log, prefix);
            await CheckNonzeroSavedOffsetsAsync(log, prefix);
            await CheckMultipleStreamPreviewsAsync(log, prefix);
            await CheckRestoredPreviewRangeAsync(log, prefix);
            await CheckOffscreenWidthRepairAsync(log, prefix);
            await CheckIndentedPreviewAndVisibilityAsync(log, prefix);
            await CheckShortSegmentPreviewAsync(log, prefix);
            await CheckAllLongCaretAtStartAsync(log);
            await CheckNewRowPreviewPriorityAsync(log, prefix);
            await CheckFullFailureFallbackAsync(log, prefix);
            await CheckExactDeferredRepairAsync(log, prefix);
            await CheckPreparationFailuresAsync(log, prefix);
            await CheckAnnotationOnlyFailureAsync(log, prefix);
            await CheckConcurrentPaintPhasesAsync(log, prefix);
            await CheckTailEligibilityGuardsAsync(log, prefix);
            await CheckLoadedPreviewAsync(log, prefix);
            await CheckPaintPreviewFailureAsync(prefix);
            await CheckParallelPreviewEditAsync(prefix);
            await CheckLoadedTabStopsAsync();
            await CheckInitialIndexedPaintAsync();
            await CheckPreviewSelectionEdgeAsync(log, prefix);
            await CheckTruncatedGraphemeSelectionAsync(log, prefix);
            await CheckSnapshotCopyCancellationAsync(log);
            await CheckCrLfHalfDeletionAsync(log, prefix);
            await CheckBackgroundInvalidationAsync(log, prefix);
        }
        finally
        {
            NativeMethods.PauseWorkers(0);
            Window.Current.Content = previous;
        }
    }

    // Block full-row snapshot copies on this editor only. A slow first
    // paint must not let background validation mask a missing UI preview.
    private const uint FreezeSnapshot = uint.MaxValue;

    private static async Task CheckResizedPreviewAsync(StringBuilder log, string prefix, string row, bool exceedsAt900, params int[] widths)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = widths[0], Height = 240, FontSize = 11, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var rows = prefix.Replace('\n', '\r');
        await core.LoadTextAsync(rows + row + "\r" + rows);
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
            for (var i = 0; i < widths.Length; ++i)
            {
                var width = widths[i];
                var timing = new PaintTiming();
                await AfterPaintAsync(editor, () =>
                {
                    if (i == 0) view.SetVerticalViewport(64, 0);
                    else core.Width = width;
                }, timing: timing, acceptsPaint: () => editor.FirstVisibleLine == 64 && Math.Abs(view.ActualWidth - width) < 40);
                var state = NativeMethods.LeadingPaintState(editor.DirectPointer, 64);
                var painted = NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 64) >= (ulong)timing.BeforeActionQpc;
                log.AppendLine($"Viewport width={width}: state={state}, painted={painted}, top={editor.FirstVisibleLine}.");
                if (width == 900 && exceedsAt900)
                    Check(state == 7 || (i == 0 && state == 5), "The wide viewport must exceed the bounded preview.");
                else
                    Check(editor.XOffset == 0 && state == 3 && painted,
                        "A resized viewport within preview range must show a verified prefix.");
            }
        }
        finally { NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0); Window.Current.Content = null; }
        await WaitForWorkersAsync();
    }

    private static string MakeNumericPreviewRow() =>
        "[" + string.Join(",", Enumerable.Range(12010, 500)
            .Select(i => $"{{\"counter\":{i},\"x\":\"汉abcdefghijklm\"}}")) + "]";

    private static async Task CheckRestoredPrefixEligibilityAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        // The fullwidth comma is outside the loader's plain-text index.
        var row = "工具，😀 " + new string('x', 16 * 1024);
        var rows = prefix.Replace('\n', '\r');
        // Repeated numeric fields produce more than 16 segments in 768 bytes,
        // but the first few segments are enough for this viewport.
        var numeric = MakeNumericPreviewRow();
        var limit = row + new string('x', 128 * 1024 - Encoding.UTF8.GetByteCount(row));
        // Each restore must start with a cold row, including the control
        // with identical visible bytes and a distant RTL tail.
        var cases = new[] { row, numeric, limit, limit + "x", row + "א" };
        var stride = rows.Count(ch => ch == '\r') + 1;
        var indexed = new string('x', 96 * 1024);
        await core.LoadTextAsync(rows + string.Join("\r" + rows, cases) + "\r" + rows + indexed + "\r" + rows);
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
            async Task RestoreAsync(int top, bool expectPreview)
            {
                Check(NativeMethods.LeadingPaintState(editor.DirectPointer, top) == 0 &&
                    NativeMethods.LastCorrectLinePaint(editor.DirectPointer, top) == 0,
                    $"Row {top} must be cold before restore.");
                var timing = new PaintTiming();
                await AfterPaintAsync(editor, () => view.RestoreViewport(0, top, 0, 0, false),
                    timing: timing, acceptsPaint: () => editor.FirstVisibleLine == top);
                var state = NativeMethods.LeadingPaintState(editor.DirectPointer, top);
                var painted = NativeMethods.LastCorrectLinePaint(editor.DirectPointer, top) >= (ulong)timing.BeforeActionQpc;
                log.AppendLine($"Restored row {top}: state={state}, painted={painted}, x={editor.XOffset}.");
                Check(editor.XOffset == 0 && (expectPreview ? state == 3 && painted : state == 5 && !painted),
                    $"Unexpected first paint for restored row {top}, expected preview={expectPreview}.");
            }
            for (var i = 0; i < cases.Length; i++)
            {
                var top = (i + 1) * stride - 1;
                await RestoreAsync(top, i < 3);
                if (cases[i] == limit)
                {
                    await CheckPrefixSelectionAsync(log, editor, top, 4096);
                    await CheckPrefixSelectionAsync(log, editor, top, 64);
                }
            }
            var rtlLine = cases.Length * stride - 1;
            await AfterPaintAsync(editor, () => NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0),
                TimeSpan.FromSeconds(15), acceptsPaint: () =>
                    NativeMethods.LastCorrectLinePaint(editor.DirectPointer, rtlLine) != 0);
            await WaitForLayoutQuiescenceAsync(editor);
            Check(NativeMethods.CompareGeometry(editor.DirectPointer, rtlLine) == 0, "Restored RTL row has incorrect geometry.");
            // A representation disables the loader's proof, even when its
            // key is absent from this row. Cold selected rows must wait.
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
            editor.SetRepresentation("Z", "[letter]");
            editor.SetSelection(0, editor.Length - 1);
            await RestoreAsync(rtlLine + stride, false);
            Check(editor.Anchor == editor.Length - 1, "Restore lost the active selection.");
        }
        finally
        {
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
            Window.Current.Content = null;
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckPreviewSelectionEdgeAsync(StringBuilder log, string prefix)
    {
        using var core = new TextEditorCore
        {
            Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap,
            FontFamily = new Windows.UI.Xaml.Media.FontFamily("Segoe UI"), FontSize = 20
        };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        // The first 100-byte lookahead leaves V for the next paint run.
        // Shaping the selection across that boundary would kern the pair.
        var row = new string('i', 98) + "AV" + new string('x', 16 * 1024);
        await core.LoadTextAsync((prefix + row + "\n" + prefix).Replace('\n', '\r'));
        var end = editor.PositionFromLine(64) + 100;
        editor.SetSelection(0, end);
        view.RestoreViewport(0, 0, 0, 0, false);
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
            await AfterPaintAsync(editor, () => view.SetVerticalViewport(64, 0),
                acceptsPaint: () => editor.FirstVisibleLine == 64);
            var preview = NativeMethods.LastSelectionRight(editor.DirectPointer, 64);
            Check(preview > 0 && NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 3,
                "Expected a selected indexed preview before exact measurement.");
            // Reverse the same selection so the caret forces exact geometry.
            await AfterPaintAsync(editor, () => editor.SetSelection(end, 0),
                acceptsPaint: () => NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 0);
            var exact = NativeMethods.LastSelectionRight(editor.DirectPointer, 64);
            log.AppendLine(FormattableString.Invariant($"Selection right edge at AV boundary: preview={preview:F4}, exact={exact:F4}."));
            Check(exact > 0 && Math.Abs(exact - preview) < 0.01,
                $"Selection changed at a preview run boundary: preview={preview}, exact={exact}.");
        }
        finally
        {
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
            Window.Current.Content = null;
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckTruncatedGraphemeSelectionAsync(StringBuilder log, string prefix)
    {
        using var core = new TextEditorCore
        {
            Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap,
            FontFamily = new Windows.UI.Xaml.Media.FontFamily("Segoe UI"), FontSize = 20
        };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var cluster = string.Concat(Enumerable.Repeat("😀\u200d", 200)) + "😀";
        var row = new string('i', 98) + "AV" + cluster + new string('x', 16 * 1024);
        await core.LoadTextAsync((prefix + row + "\n" + prefix).Replace('\n', '\r'));
        // The anchor is past the 768-byte preview, but inside a grapheme
        // starting at byte 100. Full foreground paint isolates it after AV.
        var anchor = editor.PositionFromLine(64) + 100 + 130 * 7 + 4;
        editor.SetElementColour(Element.SelectionText, unchecked((int)0xffffffff));
        editor.SetElementColour(Element.SelectionInactiveText, unchecked((int)0xffffffff));
        editor.SetSelection(0, anchor);
        view.RestoreViewport(0, 0, 0, 0, false);
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
            await AfterPaintAsync(editor, () => view.SetVerticalViewport(64, 0),
                acceptsPaint: () => editor.FirstVisibleLine == 64);
            var state = NativeMethods.LeadingPaintState(editor.DirectPointer, 64);
            Check((state & 4) != 0 && NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 64) == 0,
                $"A truncated selection grapheme cannot certify foreground segments. State={state}.");
            await AfterPaintAsync(editor, () => NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0),
                acceptsPaint: () => NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 64) != 0);
            Check(editor.Anchor == anchor && editor.CurrentPos == 0,
                "Completing the selected row must preserve both selection endpoints.");
            log.AppendLine("PASS: deferred a truncated selection grapheme until its foreground boundaries were available.");
        }
        finally
        {
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
            Window.Current.Content = null;
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckInitialIndexedPaintAsync()
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var row = "中文 😀 " + new string('x', 144 * 1024);
        await core.LoadTextAsync(string.Join('\r', Enumerable.Repeat(row, 8)));
        // Restoring the detached view measures visible widths before PaintText.
        NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
        try
        {
            var timing = new PaintTiming();
            ulong progress = 0;
            var preview = false;
            await AfterPaintAsync(editor, () => Window.Current.Content = core, timing: timing, acceptsPaint: () =>
            {
                if (timing.PaintedQpc == 0)
                {
                    progress = NativeMethods.SnapshotCopyProgress(editor.DirectPointer, 0);
                    preview = (NativeMethods.LeadingPaintState(editor.DirectPointer, 0) & 2) != 0 &&
                        NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 0) >= (ulong)timing.BeforeActionQpc;
                }
                return true;
            });
            Check(preview && (uint)progress == 0 && (progress >> 32) > 0 && editor.CurrentPos == 0 && editor.XOffset == 0,
                $"Initial width measurement blocked the first indexed preview at caret zero. Copied {(uint)progress}/{progress >> 32} bytes.");
        }
        finally
        {
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
            Window.Current.Content = null;
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckLoadedTabStopsAsync()
    {
        using var core = new TextEditorCore { Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        var row = "0\t" + string.Concat(Enumerable.Repeat("1234567\tmessage\t", 2048)) + "end";
        await core.LoadTextAsync(row);
        editor.CaretPeriod = 0;
        try
        {
            var trace = EditorUiTrace.Start();
            try
            {
                var timing = new PaintTiming();
                await AfterPaintAsync(editor, () => Window.Current.Content = core, timing: timing);
                var result = trace.Drain();
                Check(result.Dropped == 0 && !HasPhase(result, 33) &&
                    NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 0) >= (ulong)timing.BeforeActionQpc,
                    "A medium TSV row must paint text without waiting for a worker to reject its tabs.");
            }
            finally { trace.Stop(); }
            await EnsureWindowVisibleAsync(view);
            await WaitForLayoutQuiescenceAsync(editor);
            foreach (var tab in new[] { 1, 9, row.Length - 4 })
            {
                editor.SetSel(tab, tab + 1);
                editor.ScrollCaret();
                var left = editor.PointXFromPosition(tab);
                var right = editor.PointXFromPosition(tab + 1);
                var y = editor.PointYFromPosition(tab) + editor.TextHeight(0) / 2;
                Check(right > left && core.GetSelectedText() == "\t", $"Tab {tab} has invalid geometry or selection.");
                Check(editor.PositionFromPointClose(left + (right - left) / 4, y) == tab &&
                    editor.PositionFromPointClose(right - (right - left) / 4, y) == tab + 1,
                    $"Hit testing both sides of tab {tab} must match its measured advance.");
            }
            editor.ReplaceSel(" ");
            editor.Undo();
            Check(core.GetText() == row, "Tab replacement undo changed the row.");
        }
        finally { Window.Current.Content = null; }
    }

    private static async Task CheckPrefixSelectionAsync(StringBuilder log, Editor editor, int line, int offset)
    {
        // A selection ending inside or beyond the visible prefix must not
        // blank a previously painted row.
        var anchor = editor.PositionFromLine(line) + offset;
        var timing = new PaintTiming();
        await AfterPaintAsync(editor, () => editor.SetSelection(0, anchor), timing: timing);
        var state = NativeMethods.LeadingPaintState(editor.DirectPointer, line);
        var painted = NativeMethods.LastCorrectLinePaint(editor.DirectPointer, line) >= (ulong)timing.BeforeActionQpc;
        log.AppendLine($"Selection row {line} offset={offset}: state={state}, painted={painted}, anchor={editor.Anchor}, caret={editor.CurrentPos}.");
        Check(editor.CurrentPos == 0 && editor.Anchor == anchor && editor.FirstVisibleLine == line &&
            editor.XOffset == 0 && (state == 3 || state == 0) && painted,
            $"Selection must preserve visible text. State={state}, painted={painted}, x={editor.XOffset}, top={editor.FirstVisibleLine}.");
        editor.SetSelection(0, 0);
    }

    private static async Task CheckLoadedPreviewAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var head = new string('x', 144 * 1024);
        var safe = "中文 😀 " + head + "Z";
        var numeric = MakeNumericPreviewRow() + head + "Z";
        var text = prefix.Replace('\n', '\r') + string.Join('\r', safe, head + "\u202e", head + "א", head + "\t", head + "\u0001", numeric, prefix.Replace('\n', '\r'));
        await core.LoadTextAsync(text);
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
            bool Preview(int line) => (NativeMethods.LeadingPaintState(editor.DirectPointer, line) & 2) != 0;
            var show = new PaintTiming();
            async Task ShowAsync(int top) => await AfterPaintAsync(editor, () => view.SetVerticalViewport(top, 0),
                timing: show, acceptsPaint: () => editor.FirstVisibleLine == top);
            bool PaintedPreview(int line) => NativeMethods.LeadingPaintState(editor.DirectPointer, line) == 3 &&
                NativeMethods.LastCorrectLinePaint(editor.DirectPointer, line) >= (ulong)show.BeforeActionQpc;
            void CheckNoPreview(int line)
            {
                var leading = NativeMethods.LeadingPaintState(editor.DirectPointer, line);
                var painted = NativeMethods.LastCorrectLinePaint(editor.DirectPointer, line) >= (ulong)show.BeforeActionQpc;
                Check((leading == 5 && !painted) || (leading == 0 && painted),
                    $"Row {line} must defer or paint exact text, state={leading}, painted={painted}.");
            }
            // This row has never had a left-edge preview. A paint while
            // panned away must not consume its first measurement attempt.
            await AfterPaintAsync(editor, () =>
            {
                editor.ScrollWidth = 2_000_000;
                editor.XOffset = 200_000;
            });
            await ShowAsync(69);
            Check(editor.XOffset > 0 && NativeMethods.LeadingPaintState(editor.DirectPointer, 69) == 5,
                "The numeric row must first appear at a distant offset without any prefix.");
            await AfterPaintAsync(editor, () => editor.XOffset = 0, timing: show);
            log.AppendLine($"Cold pan return: state={NativeMethods.LeadingPaintState(editor.DirectPointer, 69)}, paintedPreview={PaintedPreview(69)}.");
            Check(editor.FirstVisibleLine == 69 && editor.XOffset == 0 && PaintedPreview(69),
                "Returning to the left of a cold row must paint a verified prefix.");
            await CheckPrefixSelectionAsync(log, editor, 69, 4096);
            Check(Preview(69), "A distant numeric selection must not force full layout.");
            await CheckPrefixSelectionAsync(log, editor, 69, 32);
            Check(Preview(69), "A visible numeric selection must not force full layout.");
            await ShowAsync(0);
            await ShowAsync(64);
            Check(PaintedPreview(64), "An indexed long row should paint immediately.");
            // Repaint the same short prefix with both carets outside the viewport.
            // A pending preview can still exist even when the paint was deferred.
            var repaint = new PaintTiming();
            await AfterPaintAsync(editor, () =>
            {
                editor.AddSelection(1, 1);
                editor.ScrollWidth = 2_000_000;
            }, timing: repaint);
            var state = NativeMethods.LeadingPaintState(editor.DirectPointer, 64);
            Check(editor.Selections == 2 && editor.FirstVisibleLine == 64 && state == 3 &&
                NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 64) >= (ulong)repaint.BeforeActionQpc,
                $"Offscreen carets must preserve the visible prefix. State={state}, selections={editor.Selections}, top={editor.FirstVisibleLine}.");
            // A deep pan temporarily uncovers the prefix. Returning to the
            // left restores it, so the next selection can need a longer tail.
            await AfterPaintAsync(editor, () => editor.XOffset = 200_000);
            Check(editor.XOffset > 0 && NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 7,
                "The frozen snapshot must leave the distant viewport uncovered.");
            await AfterPaintAsync(editor, () => editor.XOffset = 0);
            Check(editor.XOffset == 0 && NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 3,
                "Returning from a pan must repaint the original prefix.");
            await CheckPrefixSelectionAsync(log, editor, 64, 4096);
            Check(Preview(64), "A distant selection on an indexed row must not force full layout.");
            await CheckPrefixSelectionAsync(log, editor, 64, 64);
            Check(Preview(64), "A visible selection after a pan must not force full layout.");
            // Give each unsafe tail the first row's full preview budget.
            for (var line = 65; line <= 68; line++)
            {
                await ShowAsync(0);
                await ShowAsync(line);
                CheckNoPreview(line);
            }
            await ShowAsync(0);
            await ShowAsync(64);
            Check(Preview(64), "Revisiting an indexed row lost its prefix.");
            var pos = editor.PositionFromLine(64) + Encoding.UTF8.GetByteCount("中文 😀 ") + 4;
            var x = editor.PointXFromPosition(pos);
            var y = editor.PointYFromPosition(pos) + editor.TextHeight(64) / 2;
            Check(editor.PositionFromPointClose(x, y) == pos, "Hit testing a pending row lost the UTF-8 offset.");
            // Leave the first 768 bytes contiguous. Otherwise the edit gap alone
            // would suppress a preview even if the eligibility index went stale.
            var tail = editor.PositionFromLine(65) - 4;
            editor.SetSel(tail, tail + 2);
            editor.ReplaceSel("א");
            var changed = text.Replace(safe, safe[..^3] + "אZ");
            Check(core.GetText() == changed, "Selection replacement during scroll lost text.");
            editor.Undo();
            Check(core.GetText() == text, "Undo did not restore the original long rows.");
            editor.Redo();
            Check(core.GetText() == changed, "Redo did not restore the RTL edit.");
            editor.SetSelection(0, 0);
            // Selecting the far end scrolls horizontally. The indexed prefix
            // path being tested is only eligible at the left edge.
            editor.XOffset = 0;
            await ShowAsync(0);
            await ShowAsync(64);
            Check(editor.XOffset == 0 && !Preview(64), $"RTL edit preview={Preview(64)}, x={editor.XOffset}.");
            await ShowAsync(0);
            // Discard any exact layout retained by hit testing or editing.
            // A new layout must independently reject the stale prefix proof.
            editor.LayoutCache = LineCache.None;
            editor.LayoutCache = LineCache.Page;
            await ShowAsync(64);
            Check(editor.XOffset == 0 && NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 5 &&
                NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 64) < (ulong)show.BeforeActionQpc,
                "A cold layout must reject the edited RTL tail while snapshots are frozen.");
            await ShowAsync(0);
            await ShowAsync(69);
            Check(editor.XOffset == 0 && Preview(69),
                $"Unchanged row lost its preview. State={NativeMethods.LeadingPaintState(editor.DirectPointer, 69)}, x={editor.XOffset}.");
            await ShowAsync(0);
            editor.SetRepresentation("Z", "[letter]");
            await ShowAsync(69);
            CheckNoPreview(69);
        }
        finally { NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0); Window.Current.Content = null; }
        await WaitForWorkersAsync();
    }

    private static async Task CheckPaintPreviewFailureAsync(string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var rows = prefix.Replace('\n', '\r');
        await core.LoadTextAsync(rows + new string('x', 144 * 1024) + "\r" + rows);
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
            NativeMethods.FailBackgroundStages(editor.DirectPointer, 8);
            var timing = new PaintTiming();
            await AfterPaintAsync(editor, () => view.SetVerticalViewport(64, 0), timing: timing,
                acceptsPaint: () => editor.FirstVisibleLine == 64);
            Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 5 &&
                NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 65) >= (ulong)timing.BeforeActionQpc,
                "A failed preview must defer only its own row and finish painting the rest of the viewport.");
            // The timer may stop as soon as the repair is scheduled, before
            // the surface delivers its next paint callback.
            await AfterPaintAsync(editor, () => NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0),
                TimeSpan.FromSeconds(15), acceptsPaint: () =>
                    NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 64) >= (ulong)timing.BeforeActionQpc);
            await WaitForLayoutQuiescenceAsync(editor);
            Check(NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0,
                "A failed paint preview must recover without another scroll.");
        }
        finally
        {
            NativeMethods.FailBackgroundStages(editor.DirectPointer, 0);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
            Window.Current.Content = null;
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckShortRowWidthsAsync(StringBuilder log)
    {
        using var core = new TextEditorCore
        {
            Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap,
            FontFamily = new Windows.UI.Xaml.Media.FontFamily("Segoe UI"), FontSize = 16
        };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        // On MSVC these 64-byte replacements collide in the 128-slot cache.
        // Keep both ends and the UTF-8 byte length of each row identical.
        const string prefix = "工具";
        var narrow = prefix + new string('i', 143);
        var wide = prefix + new string('W', 64) + new string('i', 79);
        // Consecutive copies exercise reuse before the other key evicts it.
        var text = string.Join('\r', Enumerable.Range(0, 96).Select(i => i % 4 < 2 ? narrow : wide));
        await core.LoadTextAsync(text);
        long CheckWidth(int line)
        {
            var start = editor.PositionFromLine(line);
            var end = editor.PositionFromLine(line + 1) - 1;
            var width = (long)editor.PointXFromPosition(end) - editor.PointXFromPosition(start);
            Check(NativeMethods.ReferenceLineWidth(editor.DirectPointer, line, out var reference) == 0 &&
                Math.Abs(width - reference) <= 2, $"Cached row {line} disagrees with independent measurement.");
            return width;
        }
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            var before = CheckWidth(0);
            var changed = CheckWidth(2);
            Check(changed > before, "The proportional font must distinguish i and W.");
            foreach (var top in new[] { 64, 0 })
            {
                await AfterPaintAsync(editor, () => view.SetVerticalViewport(top, 0),
                    acceptsPaint: () => editor.FirstVisibleLine == top);
                Check(CheckWidth(top) == before && CheckWidth(top + 1) == before &&
                    CheckWidth(top + 2) == changed && CheckWidth(top + 3) == changed,
                    "Revisiting repeated rows changed their widths.");
            }
            var at = Encoding.UTF8.GetByteCount(prefix);
            editor.SetSel(at, at + 64);
            await AfterPaintAsync(editor, () => editor.ReplaceSel(new string('W', 64)));
            Check(CheckWidth(0) == changed, "Same-length replacement retained stale advances.");
            await AfterPaintAsync(editor, () => editor.Undo());
            Check(CheckWidth(0) == before && core.GetText() == text, "Undo lost the original row or width.");
            await AfterPaintAsync(editor, () => editor.Redo());
            Check(CheckWidth(0) == changed, "Redo did not restore the wide row.");
            await AfterPaintAsync(editor, () => core.FontSize = 22);
            Check(CheckWidth(0) > changed, "Zoom retained the previous font's advances.");
            log.AppendLine("PASS: short UTF-8 row width collisions, revisits, replacement, undo, redo and zoom.");
        }
        finally { Window.Current.Content = null; }
    }

    private static async Task CheckDistantBoxEditAsync(StringBuilder log, int records, int em, int groups, int tail,
        string outerGroup, string middleGroup)
    {
        using var core = new TextEditorCore
        {
            Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap, RightToLeftReadingOrder = false,
            FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas")
        };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var prefix = string.Concat(Enumerable.Range(0, records).Select(i => $"src/file-{i} (foo) العربية שלום "));
        var suffix = "العربية" + new string('A', tail - 3) + "XYZ";
        // Regroup identical glyphs to offset the edges without relying on a
        // specific fallback font, on either side of the 2^18 insertion threshold.
        var outer = prefix + string.Concat(Enumerable.Repeat(outerGroup, groups)) + suffix;
        var middle = prefix + string.Concat(Enumerable.Repeat(middleGroup, groups)) + suffix;
        var text = string.Join('\r', outer, middle, outer);
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            // Match the DirectWrite fixture's em at the current display DPI.
            var dpi = (uint)Windows.Graphics.Display.DisplayInformation.GetForCurrentView().LogicalDpi;
            editor.Zoom = 0;
            editor.StyleSetSizeFractional(0, (int)Math.Round(em * 7200.0 / dpi));
            core.SetText(text);
            editor.EmptyUndoBuffer();
            var first = editor.GetLineEndPosition(0);
            var second = editor.GetLineEndPosition(1);
            var third = editor.GetLineEndPosition(2);
            editor.RectangularSelectionAnchor = first - 2;
            editor.RectangularSelectionCaret = third;
            var ranges = Enumerable.Range(0, checked((int)editor.Selections))
                .Select(i => (Start: editor.GetSelectionNStart(i), End: editor.GetSelectionNEnd(i)))
                .OrderBy(range => range.Start).ToArray();
            Check(ranges.SequenceEqual(new[] { (first - 2, first), (second - 2, second), (third - 2, third) }),
                $"Expected YZ on all three rows at em={em}. Actual UTF-8 ranges {string.Join(", ", ranges)}.");
            core.TypeText("!");
            var expected = text.Replace("XYZ", "X!");
            Check(core.GetText() == expected, "Distant box replacement changed text outside the selected glyphs.");
            core.Undo();
            Check(!core.CanUndo && core.GetText() == text, "One undo must restore all three distant edits.");
            core.Redo();
            Check(core.GetText() == expected, "Redo must replace the same distant characters.");
            log.AppendLine($"PASS: distant mixed-direction box selection, replacement, undo and redo at em={em}.");
        }
        finally { Window.Current.Content = null; }
    }

    private static async Task CheckParallelPreviewEditAsync(string prefix)
    {
        using var core = new TextEditorCore { Width = 900, Height = 480, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var tail = new string('x', 48 * 1024);
        var text = prefix.Replace('\n', '\r') + string.Join('\r', Enumerable.Range(0, 64)
            .Select(i => $"row{i:D2} 中文 😀 {tail}"));
        await core.LoadTextAsync(text);
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, FreezeSnapshot);
            try
            {
                // A tiled repaint can report the new top before it reaches the edited row.
                await AfterPaintAsync(editor, () => view.SetVerticalViewport(64, 0),
                    acceptsPaint: () => editor.FirstVisibleLine == 64 &&
                        (NativeMethods.LeadingPaintState(editor.DirectPointer, 74) & 1) != 0);
                Check((NativeMethods.LeadingPaintState(editor.DirectPointer, 74) & 1) != 0,
                    "The row must still have pending layout work before editing.");
                var start = editor.PositionFromLine(74) + Encoding.UTF8.GetByteCount("row10 中文 ");
                editor.SetSel(start, start + 4);
                Check(core.GetSelectedText() == "😀", "Wrong selection on a newly exposed UTF-8 row.");
                editor.ReplaceSel("שלום");
            }
            finally { NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0); }
            var changed = text.Replace("row10 中文 😀", "row10 中文 שלום");
            Check(core.GetText() == changed, "An edit on the lower part of the viewport changed another row.");
            editor.Undo();
            Check(core.GetText() == text, "Undo lost the original emoji.");
            editor.Redo();
            Check(core.GetText() == changed, "Redo lost the bidirectional replacement.");
            await WaitForLayoutQuiescenceAsync(editor);
            Check(NativeMethods.CompareGeometry(editor.DirectPointer, 74) == 0,
                "The edited row must match a fresh bidirectional layout after redo.");
            Check(NativeMethods.CompareGeometry(editor.DirectPointer, 75) == 0,
                "The adjacent row changed geometry after a preview edit.");
        }
        finally { Window.Current.Content = null; }
        await WaitForWorkersAsync();
    }

    private static async Task CheckPreviewCaretReflowAsync(StringBuilder log)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 14, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        core.SetText(MakeDistinctLines(3, 80 * 1024));
        var start = editor.PositionFromLine(1);
        NativeMethods.PauseWorkers(1);
        try
        {
            using var painted = new CorrectPaintLatch(editor, 0, 3);
            await AfterPaintAsync(editor, () => Window.Current.Content = core, actionBeginning: painted.Begin);
            await EnsureWindowVisibleAsync(view);
            await WaitForCorrectPreviewsAsync(log, "line-start-reflow", editor, 0, painted.RequestQpc, 3, painted);
            // SetEmptySelection before first paint can force exact layout.
            // Move only the selection once the pending previews are visible.
            editor.SetSelection(start, start);
            var state = NativeMethods.LeadingPaintState(editor.DirectPointer, 1);
            Check(state == 3, $"Wrapping must start from a painted second-row preview, state={state}.");
            await AfterPaintAsync(editor, () => core.TextWrapping = TextWrapping.Wrap, TimeSpan.FromSeconds(60));
            await SettleAsync();
            var y = editor.PointYFromPosition(start);
            Check(editor.CurrentPos == start && y >= 0 && y + editor.TextHeight(1) <= view.ActualHeight * view.XamlRoot.RasterizationScale,
                "Wrapping the first row must keep the visible second-row preview caret on screen.");
        }
        finally { NativeMethods.PauseWorkers(0); Window.Current.Content = null; }
        await WaitForWorkersAsync();
    }

    private static async Task CheckVisibleCaretReflowAsync(StringBuilder log)
    {
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 14, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        core.SetText(string.Concat(Enumerable.Repeat("图a🌿 " + new string('b', 80) + " ", 1024)) + "WRAP-END");
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        _ = editor.PointXFromPosition(0);
        var zoomTrace = EditorUiTrace.Start();
        try
        {
            core.FontSize = 15;
            var firstZoom = CountLayouts(zoomTrace.Drain());
            core.FontSize = 14;
            var secondZoom = CountLayouts(zoomTrace.Drain());
            Check(firstZoom.Rebuilds == 0 && secondZoom.Rebuilds == 0,
                $"Consecutive zoom at the origin rebuilt intermediate layouts {firstZoom.Rebuilds},{secondZoom.Rebuilds}");
        }
        finally { zoomTrace.Stop(); }
        var end = editor.Length;
        await AfterPaintAsync(editor, () => editor.GotoPos(end));
        void CheckEnd(string step)
        {
            var x = editor.PointXFromPosition(end);
            var y = editor.PointYFromPosition(end);
            var scale = view.XamlRoot.RasterizationScale;
            log.AppendLine($"Reflow {step} x={x} y={y} pan={editor.XOffset} row={editor.FirstVisibleLine} end={editor.CurrentPos}");
            Check(editor.CurrentPos == end && x > 0 && x < view.ActualWidth * scale &&
                y >= 0 && y + editor.TextHeight(0) <= view.ActualHeight * scale &&
                editor.PositionFromPointClose(x, y + editor.TextHeight(0) / 2) == end,
                $"The original caret must remain visible and hit-testable after {step}.");
        }

        CheckEnd("initial End");
        await AfterPaintAsync(editor, () => core.FontSize = 16);
        CheckEnd("zoom in");
        await AfterPaintAsync(editor, () => core.TextWrapping = TextWrapping.Wrap);
        CheckEnd("wrap on");
        await Task.Delay(100);
        CheckEnd("wrap on after scrollbar layout");
        await AfterPaintAsync(editor, () => core.FontSize = 18);
        CheckEnd("wrapped zoom");
        var wideRows = editor.WrapCount(0);
        await AfterPaintAsync(editor, () => core.Width = 340);
        Check(editor.WrapCount(0) > wideRows + editor.LinesOnScreen,
            "The narrow fixture must move the last row beyond the original viewport.");
        CheckEnd("wrapped resize narrower");
        await AfterPaintAsync(editor, () => core.Width = 900);
        CheckEnd("wrapped resize wider");
        await AfterPaintAsync(editor, () => editor.FirstVisibleLine = 0);
        await AfterPaintAsync(editor, () => core.Width = 340);
        Check(editor.FirstVisibleLine == 0 && editor.CurrentPos == end,
            "Resizing must not pull a reader back to a manually hidden caret.");
        await AfterPaintAsync(editor, () => core.Width = 900);
        await AfterPaintAsync(editor, () => editor.GotoPos(end));
        await AfterPaintAsync(editor, () => core.TextWrapping = TextWrapping.NoWrap);
        CheckEnd("wrap off");
        var firstX = editor.PointXFromPosition(end);
        await Task.Delay(100);
        CheckEnd("wrap off after scrollbar layout");
        Check(Math.Abs(editor.PointXFromPosition(end) - firstX) <= 24 * view.XamlRoot.RasterizationScale,
            "Revealing the end must not pan by more than the scrollbar allowance after the first paint.");
        await AfterPaintAsync(editor, () => core.FontSize = 14);
        CheckEnd("zoom out");
        await AfterPaintAsync(editor, () => editor.XOffset = 0);
        await AfterPaintAsync(editor, () => core.FontSize = 17);
        Check(editor.XOffset == 0 && editor.CurrentPos == end, "Zoom must not jump back to a manually hidden caret.");
        await AfterPaintAsync(editor, () => editor.GotoPos(end));
        await AfterPaintAsync(editor, () => { core.FontSize = 15; editor.XOffset = 0; });
        Check(editor.XOffset == 0 && editor.CurrentPos == end, "Explicit navigation before paint must supersede zoom.");
        // The first line alone exhausts the visible wrapping budget. The
        // last line still has to publish its height before revealing End.
        var wide = new string('a', 2 * 1024 * 1024 + 1);
        // Exercise repeated scrollbar transitions with a short final row.
        foreach (var tail in new[] { 32000, 30, 31, 29 })
        {
            if (core.TextWrapping != TextWrapping.NoWrap)
                await AfterPaintAsync(editor, () => core.TextWrapping = TextWrapping.NoWrap);
            var text = wide + "\r" + wide + "\r" + new string('z', tail);
            await AfterPaintAsync(editor, () => core.SetText(text), TimeSpan.FromSeconds(60));
            end = editor.Length;
            await AfterPaintAsync(editor, () => editor.GotoPos(end));
            CheckEnd($"initial End after two large rows, tail={tail}");
            await AfterPaintAsync(editor, () => core.TextWrapping = TextWrapping.Wrap, TimeSpan.FromSeconds(60));
            CheckEnd($"wrap past the visible budget, tail={tail}");
            // A low priority dispatcher turn may precede the first idle timer.
            var waiting = Stopwatch.StartNew();
            while ((NativeMethods.ActivityState(editor.DirectPointer) & 1024) != 0)
            {
                Check(waiting.Elapsed < TimeSpan.FromSeconds(60), "Timed out waiting for idle wrapping.");
                await Task.Delay(16);
            }
            await SettleAsync();
            CheckEnd($"wrap past the visible budget after layout, tail={tail}");
        }
        Window.Current.Content = null;
        log.AppendLine("PASS: zoom and wrap follow visible carets and respect explicit scrolling.");
    }

    private static async Task CheckReplacementPanAsync(StringBuilder log)
    {
        using var core = new TextEditorCore { Width = 640, Height = 180, FontSize = 14, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var word = new string('A', 256);
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        async Task CheckPanAsync(string step, int expected)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(5) &&
                (view.IsViewportRestorePending || editor.XOffset != expected ||
                (NativeMethods.ActivityState(editor.DirectPointer) & (8 | 16)) != 0))
                await Task.Delay(15);
            Check(!view.IsViewportRestorePending && editor.XOffset == expected,
                $"{step}: expected horizontal offset {expected}, got {editor.XOffset}.");
        }
        // The small literal edit publishes in place. Forty adjacent matches
        // exhaust the inline callback budget and swap the document instead.
        foreach (var (matches, regex) in new[] { (1, false), (40, false), (1, true) })
        {
            var search = new SearchContext(word, matchCase: true, useRegex: regex);
            var row = string.Concat(Enumerable.Repeat(word, matches));
            foreach (var keepWideRow in new[] { false, true })
            {
                // Regex replacement resets the selection and viewport to zero.
                if (regex && keepWideRow) continue;
                var tail = keepWideRow ? new string('W', 600) : "last";
                await AfterPaintAsync(editor, () => core.SetText("first\r" + row + "\r" + tail));
                await AfterPaintAsync(editor, () => editor.GotoPos(6 + word.Length));
                var pan = editor.XOffset;
                Check(pan > 0, "The match must start with a horizontally scrolled view.");
                var result = await core.ReplaceAllAsync(search, "b");
                Check(result.MatchCount == (ulong)matches && core.GetText() == "first\r" + new string('b', matches) + "\r" + tail,
                    "The replacement must shorten precisely the middle row.");
                await CheckPanAsync($"Replace All matches={matches} regex={regex} wide={keepWideRow}", keepWideRow ? pan : 0);
                if (keepWideRow) continue;
                await AfterPaintAsync(editor, () => editor.Undo());
                editor.GotoPos(6 + word.Length);
                Check(editor.XOffset > 0, "Undo must restore a scrollable long line.");
                await AfterPaintAsync(editor, () => editor.Redo());
                await CheckPanAsync($"Redo regex={regex}", 0);
            }
        }
        Window.Current.Content = null;
        log.AppendLine("PASS: literal and regex replacement clamp obsolete pan and preserve a valid one.");
    }

    private static async Task CheckLargeAutomationValueAsync(StringBuilder log)
    {
        using var core = new TextEditorCore { Width = 900, Height = 180, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        core.SetText("tiny");
        await AfterPaintAsync(view.Editor, () => Window.Current.Content = core);
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(view);
        var cached = (IValueProvider)peer.GetPattern(PatternInterface.Value);
        Check(cached.Value == "tiny", "Small document Value is complete.");
        var text = "测" + new string('a', 1024 * 1024 - 3);
        core.SetText(text);
        Check(cached.Value == text, "Value includes all UTF-8 bytes at the exact limit.");
        core.SetText(text + "b");
        Check(peer.GetPattern(PatternInterface.Value) == null, "Large documents expose ranges instead of an unbounded Value.");
        var rejected = false;
        try { _ = cached.Value; }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80040204)) { rejected = true; }
        Check(rejected, "A cached provider must reject an oversize Value after document growth.");
        view.Editor.SetSel(3, 5);
        var revision = view.Editor.DocumentRevision;
        rejected = false;
        try { cached.SetValue("unexpected"); }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80040204)) { rejected = true; }
        Check(rejected && view.Editor.DocumentRevision == revision && view.Editor.Anchor == 3 && view.Editor.CurrentPos == 5,
            "An expired Value provider must not select or replace the large document.");
        var ranges = (ITextProvider)peer.GetPattern(PatternInterface.Text);
        Check(ranges.DocumentRange.GetText(2) == "测a", "Large document range access preserves Unicode.");
        core.SetText("restored");
        Check(((IValueProvider)peer.GetPattern(PatternInterface.Value)).Value == "restored",
            "Value must return when a document shrinks.");
        Window.Current.Content = null;
        log.AppendLine("PASS: large-document UIA Value budget, stale provider and Unicode ranges.");
    }

    private static async Task CheckLongSegmentCollisionsAsync(StringBuilder log)
    {
        // Each subdivision is 99 UTF-8 bytes. The sampled ends and the style
        // match, but the middle has a different glyph count and width.
        var left = new string('a', 36);
        var right = new string('b', 39);
        var first = left + new string('测', 8) + right;
        var second = left + new string('W', 24) + right;
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 14, TextWrapping = TextWrapping.NoWrap };
        var editor = ((EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        editor.CaretPeriod = 0;
        core.SetText("ready");
        await AfterPaintAsync(editor, () => Window.Current.Content = core);

        uint Measure(string pair)
        {
            core.SetText(string.Concat(Enumerable.Repeat(pair, 16)));
            Check(NativeMethods.ReferenceLineWidth(editor.DirectPointer, 0, out var width) == 0,
                "Measure the cache collision fixture.");
            return width;
        }

        var a = Measure(first + first);
        var b = Measure(second + second);
        var mixed = Measure(first + second);
        Check(Math.Abs((long)a - b) > 16 && Math.Abs(2L * mixed - a - b) <= 2,
            "Colliding keys must not reuse widths when the full text differs.");
        log.AppendLine($"PASS: matching segment ends with different interiors preserve advances ({a}, {b}, {mixed}).");
        // A third colliding run forces eviction. Check the actual caret width
        // against an independent measurement after repeatedly changing slots.
        var third = left + string.Concat(Enumerable.Repeat("🌿", 6)) + right;
        var c = Measure(third + third);
        var expected = Measure(first + second + first + third + second + third);
        var actual = (long)editor.PointXFromPosition(editor.Length) - editor.PointXFromPosition(0);
        Check(Math.Abs(actual - expected) <= 2 && Math.Abs(actual - ((long)a + b + c)) <= 4,
            "Colliding UTF-8 runs must agree with independently measured runs after eviction.");
        Window.Current.Content = null;
    }

    private static async Task CheckLongUtf8HitTestingAsync(StringBuilder log)
    {
        foreach (var (token, repeats) in new[] { ("abcdabcd", 131072), ("测a试a", 131072),
            ("a🌿bcd", 131072), ("测a🌿", 131072), ("a🌿bcd", 4096), ("e\u0301a测", 4096),
            ("a👩🏽‍💻", 2048), ("a🇨🇳🇯🇵", 2048),
            ("[42,\"中国\",\"café\",\"👩‍💻\"],", 4096) })
        {
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 14, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            var text = "{\"data\":\"" + string.Concat(Enumerable.Repeat(token, repeats)) + "\",\"last\":\"JSON-END\"}";
            var watch = Stopwatch.StartNew();
            core.SetText(text);
            var setup = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            await AfterPaintAsync(editor, () => Window.Current.Content = core, TimeSpan.FromSeconds(30));
            var first = watch.Elapsed.TotalMilliseconds;
            var end = editor.Length;
            watch.Restart();
            var width = (long)editor.PointXFromPosition(end) - editor.PointXFromPosition(0);
            var query = watch.Elapsed.TotalMilliseconds;
            // Point-to-position round trips alone can agree on a wrong coordinate.
            // Independently measure the same subdivisions that the renderer paints.
            watch.Restart();
            Check(NativeMethods.ReferenceLineWidth(editor.DirectPointer, 0, out var referenceWidth) == 0,
                "The reference line measurement must succeed.");
            var reference = watch.Elapsed.TotalMilliseconds;
            log.AppendLine($"UTF8-END token={token} bytes={end} paintMs={first:F2} queryMs={query:F2} caret={width} referenceWidth={referenceWidth} delta={width - referenceWidth} setupMs={setup:F2} refMs={reference:F2}");
            Check(Math.Abs(width - referenceWidth) <= 2, $"Long UTF-8 caret and independent layout must agree for {token}.");

            await AfterPaintAsync(editor, () => editor.GotoPos(end));
            await AfterPaintAsync(editor, () => editor.SetSelection(end - 1, end));
            var x = (int)editor.PointXFromPosition(end - 1);
            var right = (int)editor.PointXFromPosition(end);
            var y = (int)editor.PointYFromPosition(end) + editor.TextHeight(0) / 2;
            Check(x > 0 && right > x && editor.CharPositionFromPointClose((x + right) / 2, y) == end - 1 &&
                core.GetSelectedText() == "}", $"The final visible glyph must be the selected brace for {token}.");
            // The last full UTF-8 token precedes the 20-byte ASCII suffix.
            var lastToken = end - 20 - Encoding.UTF8.GetByteCount(token);
            var left = (int)editor.PointXFromPosition(lastToken);
            Check(left > 0 && editor.PositionFromPointClose(left, y) == lastToken,
                $"A distant multibyte token must round-trip through hit testing for {token}.");
            Window.Current.Content = null;
        }
    }

    private static async Task CheckShortSegmentPreviewAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 1100, Height = 180, FontSize = 8, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        const string records = "{\"汉\":11111,\"meaning\":22222,\"note\":\"xxxxxx\"}," +
                               "{\"汉\":11113,\"meaning\":22224,\"note\":\"xxxxxx\"},";
        core.SetText(prefix + string.Concat(Enumerable.Repeat(records, 2048)) + "\n" + prefix);
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);
        await AfterPaintAsync(editor, () => core.SetFontZoomFactor(50));
        NativeMethods.PauseWorkers(1);
        try
        {
            using var painted = new CorrectPaintLatch(editor, 64, 1);
            var cold = await MeasureAsync(log, "numeric", "cold-restore", editor, 1, _ =>
                view.RestoreViewport(0, 64, 0, 0, false), correctPaint: painted);
            await WaitForCorrectPreviewsAsync(log, "numeric", editor, 64, cold.RequestQpc, 1, painted);
            Check((NativeMethods.LeadingPaintState(editor.DirectPointer, 64) & 2) != 0,
                "Short numeric runs must paint a verified preview before full measurement.");
        }
        finally
        {
            NativeMethods.PauseWorkers(0);
            Window.Current.Content = null;
        }
        await SettleAsync();
        log.AppendLine("PASS: short numeric segments cover a wide zoomed-out preview.");
    }

    private static async Task CheckColdSelectedRowsAsync(StringBuilder log, string prefix)
    {
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            editor.PhasesDraw = phases;
            editor.BufferedDraw = false;
            core.SetText(prefix + MakeDistinctLines(3, 96 * 1024) + prefix);
            var expected = core.GetText();
            editor.SetSelection(0, editor.Length - 1);
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
            NativeMethods.PauseWorkers(1);
            var trace = EditorUiTrace.Start();
            try
            {
                uint[] firstStates = null;
                void CaptureFirstFrame(Editor sender, PaintedEventArgs args)
                {
                    if (firstStates == null && editor.FirstVisibleLine == 64)
                        firstStates = Enumerable.Range(64, 3).Select(line => NativeMethods.LeadingPaintState(editor.DirectPointer, line)).ToArray();
                }
                using var painted = new CorrectPaintLatch(editor, 64, 3);
                editor.Painted += CaptureFirstFrame;
                try
                {
                    await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false), actionBeginning: painted.Begin);
                }
                finally { editor.Painted -= CaptureFirstFrame; }
                Check(firstStates != null && firstStates.All(state => state == 5),
                    "Cold selected rows must first defer without a preview or synthetic exact geometry.");
                Check(editor.CurrentPos == 0 && editor.Anchor == editor.Length - 1,
                    "A deferred paint must retain the complete logical selection, including its offscreen caret.");
                await WaitForCorrectPreviewsAsync(log, "cold-selection/" + phases, editor, 64, painted.RequestQpc, 3, painted);
                var prefixTrace = trace.Drain();
                Check(prefixTrace.Dropped == 0 && !HasPhase(prefixTrace, 21) && !HasPhase(prefixTrace, 18),
                    "Cold selected rows must obtain verified previews without foreground completion or Full adoption.");

                firstStates = null;
                editor.Painted += CaptureFirstFrame;
                try { await AfterPaintAsync(editor, () => editor.XOffset = 200_000); }
                finally { editor.Painted -= CaptureFirstFrame; }
                Check(firstStates != null && firstStates.All(state => state == 7),
                    "An uncovered deep selected viewport may paint its base background while Full is paused.");
                var deepTrace = trace.Drain();
                Check(deepTrace.Dropped == 0 && !HasPhase(deepTrace, 21) && !HasPhase(deepTrace, 18) &&
                    editor.CurrentPos == 0 && editor.Anchor == editor.Length - 1,
                    "Deep selected rows must retain selection without synchronously completing every long line.");
                using var completePaint = new CorrectPaintLatch(editor, 64, 3);
                completePaint.Begin(Stopwatch.GetTimestamp());
                NativeMethods.PauseWorkers(0);
                await WaitForFullWidthAsync(log, "background/cold-selection-" + phases, editor, trace, expectedAdoptions: 3);
                await WaitForCorrectPreviewsAsync(log, "cold-selection/full-" + phases, editor, 64,
                    completePaint.RequestQpc, 3, completePaint);
                Check(core.GetText() == expected && Enumerable.Range(64, 3).All(line => NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0),
                    "Selected deferred rows must converge to exact text and every-byte coordinates.");
            }
            finally { trace.Stop(); NativeMethods.PauseWorkers(0); Window.Current.Content = null; }
            log.AppendLine($"PASS: cold selected rows preserve logical selection, defer uncovered pixels and converge exactly ({phases}).");
        }
        await WaitForWorkersAsync();
    }

    private static void CheckPerformanceInputShapes(StringBuilder log)
    {
        var generated = LongLineTestFixtures.CreateHtml();
        var rows = generated.Split('\n');
        Check(ValidatePerformanceInput(generated).Length == LongLineTestFixtures.LongLineBytes,
            "The generated HTML must meet the external performance input's row and byte contract.");
        foreach (var count in new[] { 475, 482, MinimumHtmlRows - 1 })
        {
            var rejected = false;
            try { ValidatePerformanceInput(string.Join('\n', rows.Take(count))); }
            catch (InvalidOperationException error) when (error.Message.Contains($"at least {MinimumHtmlRows}", StringComparison.Ordinal))
            { rejected = true; }
            Check(rejected, $"A {count}-line input must reject before constructing or scrolling an editor.");
        }
        Check(ValidatePerformanceInput(string.Join('\n', rows.Take(MinimumHtmlRows))).Length == LongLineTestFixtures.LongLineBytes,
            "The smallest admitted input must retain enough rows for the final viewport and its partial-row margin.");
        log.AppendLine($"PASS: performance input rejects 475/482/{MinimumHtmlRows - 1} rows before layout and accepts {MinimumHtmlRows}+ rows.");
    }
}
