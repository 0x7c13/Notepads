// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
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
