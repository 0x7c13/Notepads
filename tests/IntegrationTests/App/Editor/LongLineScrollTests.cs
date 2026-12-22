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
            await CheckVisibleCaretReflowAsync(log);
            await CheckPreviewCaretReflowAsync(log);
            await CheckReplacementPanAsync(log);
            await CheckLargeAutomationValueAsync(log);
            await CheckLongUtf8HitTestingAsync(log);
            await CheckLongSegmentCollisionsAsync(log);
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
