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
