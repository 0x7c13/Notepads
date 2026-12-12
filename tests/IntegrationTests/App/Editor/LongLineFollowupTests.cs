// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.Graphics.Display;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class LongLineScrollPerformanceTests
{
    private static async Task RunFollowupBenchmarksAsync(StringBuilder log, string original, string longLine, string prefix)
    {
        var fixtures = new[]
        {
            (Name: "atlas", Text: original, Top: (long)AtlasTop, Html: true),
            (Name: "dense", Text: prefix + string.Join('\n', Enumerable.Repeat(longLine, 80)) + "\n", Top: 64L, Html: true),
            (Name: "unique", Text: prefix + MakeDistinctLines(80, LongLineTestFixtures.LongLineBytes), Top: 64L, Html: false),
            (Name: "pair-repeat", Text: prefix + string.Join('\n', Enumerable.Repeat(longLine, 2)) + "\n" + prefix, Top: 64L, Html: true),
            (Name: "pair-unique", Text: prefix + MakeDistinctLines(2, LongLineTestFixtures.LongLineBytes) + prefix, Top: 64L, Html: false)
        };
        // Keep the same harness on both sides of an engine experiment. Timing
        // values are observations; correctness below does not require a speedup.
        foreach (var fixture in fixtures)
            foreach (var mode in new[] { "restore-shallow", "restore-deep", "multi-covered", "multi-cold" })
                for (var trial = 0; trial < 3; trial++)
                    await RunFollowupTrialAsync(log, fixture.Name, fixture.Text, fixture.Top, fixture.Html, mode, trial);
    }

    private static async Task RunFollowupTrialAsync(StringBuilder log, string name, string source, long top,
        bool html, string mode, int trial)
    {
        await WaitForWorkersAsync();
        using var process = Process.GetCurrentProcess();
        using var core = new TextEditorCore
        {
            Width = Math.Min(1000, Window.Current.Bounds.Width), FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.NoWrap
        };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        core.SetText(source);
        core.SetSyntaxLanguage(html ? DocumentLanguages.Find("html") : DocumentLanguages.PlainText,
            html ? "fixture.html" : "fixture.txt");
        var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
        var lineHeight = editor.TextHeight(0) / scale;
        core.Height = Math.Min(Window.Current.Bounds.Height, VisibleRows * lineHeight);
        await AfterPaintAsync(editor, () => Window.Current.Content = core, TimeSpan.FromSeconds(30));
        await EnsureWindowVisibleAsync(view);
        await SettleAsync();
        // Hold scrollbar visibility stable in the timed comparison. Calibrating
        // before it appears could clip the final requested row on wider themes.
        await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
        await SettleAsync();
        // Attaching the view can change the font metrics at the window's DPI.
        lineHeight = editor.TextHeight(0) / scale;
        if (editor.LinesOnScreen != VisibleRows && core.Height != VisibleRows * lineHeight)
            await AfterPaintAsync(editor, () => core.Height = VisibleRows * lineHeight);
        for (var step = 0; step < 2 * editor.TextHeight(0) + 8; step++)
        {
            if (editor.LinesOnScreen == VisibleRows && NativeMethods.LastCorrectLinePaint(editor.DirectPointer, VisibleRows) == 0)
                break;
            var direction = editor.LinesOnScreen < VisibleRows ? 1 : -1;
            await AfterPaintAsync(editor, () =>
            {
                core.Height += direction / scale;
                core.UpdateLayout();
                editor.XOffset = editor.XOffset == 0 ? 1 : 0;
            });
        }
        if (editor.XOffset != 0) await AfterPaintAsync(editor, () => editor.XOffset = 0);
        Check(editor.LinesOnScreen == VisibleRows &&
            NativeMethods.LastCorrectLinePaint(editor.DirectPointer, VisibleRows - 1) != 0 &&
            NativeMethods.LastCorrectLinePaint(editor.DirectPointer, VisibleRows) == 0 &&
            FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Visible,
            "The follow-up benchmark requires exactly 48 painted physical rows with a visible scrollbar.");
        var expected = core.GetText();
        var label = $"followup/{name}/{mode}/{trial}";
        var trace = EditorUiTrace.Start();
        var stats = new FollowupTrace(log, label, trace, process);
        try
        {
            if (mode == "multi-covered")
            {
                NativeMethods.PauseWorkers(1);
                using var prefixPaint = new CorrectPaintLatch(editor, top, VisibleRows);
                await AfterPaintAsync(editor, () => view.RestoreViewport(0, top, 0, 0, false),
                    actionBeginning: prefixPaint.Begin);
                await WaitForCorrectPreviewsAsync(log, label + "/setup", editor, top,
                    prefixPaint.RequestQpc, latch: prefixPaint);
                var setup = trace.Drain();
                Check(setup.Dropped == 0, "The follow-up setup lost diagnostic scopes.");
                WriteRawTrace(label + "/setup", setup);
            }
            else if (mode == "multi-cold")
                editor.AddSelection(editor.PositionFromLine(1), editor.PositionFromLine(1));

            stats.Begin();
            using var painted = new CorrectPaintLatch(editor, top, VisibleRows);
            var timing = new PaintTiming();
            var firstPaintRows = -1;
            var pixels = mode == "restore-deep" ? 200_000 : mode == "restore-shallow" ? 2_000 :
                mode == "multi-covered" ? 200 : 0;
            await AfterPaintAsync(editor, () =>
            {
                if (mode == "multi-covered")
                {
                    editor.AddSelection(editor.PositionFromLine(1), editor.PositionFromLine(1));
                    editor.XOffset = pixels;
                }
                else view.RestoreViewport(pixels / scale, top, 0, 0, false);
            }, TimeSpan.FromSeconds(30), timing,
                () =>
                {
                    if (editor.FirstVisibleLine != top || editor.XOffset != pixels || view.IsViewportRestorePending) return false;
                    // The latch subscribed first and has already observed this
                    // event. Freeze here, before another paint or continuation.
                    if (firstPaintRows < 0) firstPaintRows = painted.PaintedRows;
                    return true;
                }, painted.Begin);
            stats.Collect();
            // This exposes the old covered-prefix suppression without waiting
            // an arbitrary timeout: Full was paused through the measured paint.
            if (mode == "multi-covered") NativeMethods.PauseWorkers(0);
            var timeout = Stopwatch.StartNew();
            while (painted.AllReadyQpc == 0 && timeout.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(10);
                stats.Collect();
            }
            Check(painted.AllReadyQpc != 0, $"{label}: not every row received correct text.");
            while (((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0 ||
                (NativeMethods.ActivityState(editor.DirectPointer) & 512) != 0) &&
                timeout.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(10);
                stats.Collect();
            }
            Check((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 &&
                (NativeMethods.ActivityState(editor.DirectPointer) & 512) == 0,
                $"{label}: full layout and its repair timer must settle.");
            var settled = Stopwatch.GetTimestamp();
            while ((NativeMethods.LayoutStatus(0) >> 32) != 0 && timeout.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(10);
                stats.Collect();
            }
            Check((NativeMethods.LayoutStatus(0) >> 32) == 0, $"{label}: worker callbacks did not settle.");
            var workerSettled = Stopwatch.GetTimestamp();
            // Freeze CPU and sampled memory before allocating the text copy or
            // running the synchronous exact-reference geometry checks below.
            stats.Collect();
            Check(editor.FirstVisibleLine == top && editor.XOffset == pixels && !view.IsViewportRestorePending,
                $"{label}: the requested absolute viewport must remain stable after Full.");
            var multiple = mode.StartsWith("multi-", StringComparison.Ordinal);
            Check(editor.Selections == (multiple ? 2 : 1) && editor.GetSelectionNCaret(0) == 0 &&
                editor.GetSelectionNAnchor(0) == 0 && (!multiple ||
                (editor.GetSelectionNCaret(1) == editor.PositionFromLine(1) &&
                editor.GetSelectionNAnchor(1) == editor.PositionFromLine(1))) &&
                core.GetText() == expected, $"{label}: layout must preserve selections and all document bytes.");
            var pointer = editor.DirectPointer;
            foreach (var line in new[] { top, top + 1, top + VisibleRows / 2, top + VisibleRows - 1 })
                Check(NativeMethods.CompareGeometry(pointer, line) == 0, $"{label}: final geometry differs from exact layout.");
            stats.Write(name, mode, trial, timing, painted, firstPaintRows, settled, workerSettled);
            stats.Finish();
        }
        finally
        {
            NativeMethods.PauseWorkers(0);
            try { stats.FinishAfterFailure(); }
            finally { Window.Current.Content = null; }
        }
        await SettleAsync();
    }

    private sealed class FollowupTrace(StringBuilder log, string label, EditorUiTrace trace, Process process)
    {
        private readonly TraceAttribution _attribution = new(log, label);
        private int _rebuilds, _previews, _adoptions, _foreground;
        private long _privateBefore, _peakPrivate;
        private long _processCpuBefore, _processCpuEnd;
        private TimeSpan _pauseBefore, _pauseEnd;
        private double _maximumUpdate, _uiCpu, _workerCpu;
        private bool _finished;

        internal void Begin()
        {
            var setup = trace.Drain();
            Check(setup.Dropped == 0, $"{label}: dropped setup diagnostics.");
            WriteRawTrace(label + "/before", setup);
            process.Refresh();
            _privateBefore = _peakPrivate = process.PrivateMemorySize64;
            _processCpuBefore = _processCpuEnd = process.TotalProcessorTime.Ticks;
            _pauseBefore = _pauseEnd = GC.GetTotalPauseDuration();
        }

        internal void Collect()
        {
            var result = trace.Drain();
            Check(result.Dropped == 0, $"{label}: dropped follow-up diagnostics.");
            _attribution.Add(result);
            var counts = CountLayouts(result);
            _rebuilds += counts.Rebuilds; _previews += counts.Previews; _adoptions += counts.Adoptions;
            for (var index = 0; index < result.Words.Length; index += EditorUiTrace.RecordWords)
            {
                var phase = result.Words[index];
                var cpu = (result.Words[index + 7] - result.Words[index + 6]) / 10000.0;
                if (phase == 21) _foreground++;
                if (phase == 2)
                {
                    _uiCpu += cpu;
                    _maximumUpdate = Math.Max(_maximumUpdate,
                        (result.Words[index + 5] - result.Words[index + 4]) * 1000.0 / Stopwatch.Frequency);
                }
                if ((phase is 19 or 22 or 34) && result.Words[index + 2] == 0) _workerCpu += cpu;
            }
            process.Refresh();
            _peakPrivate = Math.Max(_peakPrivate, process.PrivateMemorySize64);
            _processCpuEnd = process.TotalProcessorTime.Ticks;
            _pauseEnd = GC.GetTotalPauseDuration();
        }

        internal void Write(string name, string mode, int trial, PaintTiming timing, CorrectPaintLatch painted,
            int firstPaintRows, long settled, long workerSettled)
        {
            var factor = 1000.0 / Stopwatch.Frequency;
            log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"FOLLOWUP fixture={name} mode={mode} trial={trial} actionMs={(timing.AfterActionQpc - timing.BeforeActionQpc) * factor:F3} firstPaintMs={(timing.PaintedQpc - timing.BeforeActionQpc) * factor:F3} correctMs={(painted.AllReadyQpc - (ulong)painted.RequestQpc) * factor:F3} fullSettledMs={(settled - painted.RequestQpc) * factor:F3} workerSettledMs={(workerSettled - painted.RequestQpc) * factor:F3} firstPaintRows={firstPaintRows} rows={VisibleRows} rebuilds={_rebuilds} previews={_previews} adoptions={_adoptions} foreground={_foreground} maxUpdateMs={_maximumUpdate:F3} updateCpuMs={_uiCpu:F3} workerStageCpuMs={_workerCpu:F3} processCpuMs={(_processCpuEnd - _processCpuBefore) / 10000.0:F3} gcPauseMs={(_pauseEnd - _pauseBefore).TotalMilliseconds:F3} sampledPeakPrivateBytes={_peakPrivate} privateGrowthBytes={_peakPrivate - _privateBefore}"));
            _attribution.Write();
        }

        internal void Finish()
        {
            if (_finished) return;
            _finished = true;
            var result = trace.Stop();
            Check(result.Dropped == 0, $"{label}: dropped final follow-up diagnostics.");
            WriteRawTrace(label + "/finish", result);
        }

        internal void FinishAfterFailure()
        {
            if (_finished) return;
            try { Finish(); }
            catch (Exception error) { log.AppendLine($"TRACE-CLEANUP {label}: {error}"); }
        }
    }
}
