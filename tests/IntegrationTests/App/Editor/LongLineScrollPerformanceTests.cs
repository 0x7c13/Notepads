// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.Foundation;
using Windows.Graphics.Display;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class LongLineScrollPerformanceTests
{
    private const int VisibleRows = 48;
    private const int Frames = 24;
    private const int AtlasTop = 422;
    private const int NewRowSteps = 12;
    private const int ShownAdvance = NewRowSteps + 1;
    // LinesOnScreen floors the height; allow one trailing partial physical row.
    private const int MinimumHtmlRows = AtlasTop + ShownAdvance + VisibleRows + 1;

    internal static async Task RunAsync(StringBuilder log, bool externalInput = false)
    {
        // Ambient package files never select an input. Only the explicit external
        // phase reads the runner's per-run copy of the original reproduction.
        var bytes = externalInput ?
            File.ReadAllBytes(Path.Combine(ApplicationData.Current.LocalFolder.Path, "long-line-input.html")) :
            Encoding.UTF8.GetBytes(LongLineTestFixtures.CreateHtml());
        var original = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        log.AppendLine($"LONG-LINE input={(externalInput ? "external" : "generated-v1")} sha256={Convert.ToHexString(SHA256.HashData(bytes))} bytes={bytes.Length}");
        var longLine = ValidatePerformanceInput(original);
        var prefix = string.Concat(Enumerable.Repeat("Short row\n", 64));
        var previous = Window.Current.Content;
        Window.Current.Activate();
        ApplicationView.GetForCurrentView().TryResizeView(new Size(1120, 740));
        await SettleAsync();
        try
        {
            log.AppendLine("Long line measurements use request-to-first-native-paint wall time; these are not compositor presents.");
            log.AppendLine("CPU uses GetThreadTimes 100ns units with OS sampling granularity. Thread cycles are zero when unavailable on this API partition.");
            log.AppendLine("Worker intervals are recorded on completion; unfinished worker intervals at Stop are omitted and are not counted as dropped scopes.");
            log.AppendLine("WorkerSubmit records admitted submission attempts, including failures; busy permit probes are omitted.");
            await RunFixtureAsync(log, "atlas", original, AtlasTop, true);
            // Leave enough identical long rows below the first 48-row viewport
            // to scroll forward through new rows without exposing short rows.
            await RunFixtureAsync(log, "dense", prefix + string.Join('\n', Enumerable.Repeat(longLine, 80)) + "\n", 64, true);
            await RunFixtureAsync(log, "unique", prefix + MakeDistinctLines(80, 324379), 64, false);
            await RunFixtureAsync(log, "short", string.Concat(Enumerable.Repeat(new string('x', 300) + "\n", 160)), 64, false);
            await RunFollowupBenchmarksAsync(log, original, longLine, prefix);
        }
        finally
        {
            NativeMethods.PauseWorkers(0);
            Window.Current.Content = previous;
        }
    }

    private static string ValidatePerformanceInput(string text)
    {
        var rows = text.Split('\n');
        Check(rows.Length >= MinimumHtmlRows,
            $"The HTML fixture requires at least {MinimumHtmlRows} LF-separated lines for scrolling, shown-again and a trailing partial row.");
        var longLine = rows[LongLineTestFixtures.LongLineIndex].TrimEnd('\r');
        Check(Encoding.UTF8.GetByteCount(longLine) == LongLineTestFixtures.LongLineBytes,
            "The HTML fixture must have a 324379-byte UTF-8 line at zero-based row 446.");
        return longLine;
    }

    private static async Task RunFixtureAsync(StringBuilder log, string name, string text, long top, bool html, int frames = Frames)
    {
        using var process = Process.GetCurrentProcess();
        using var core = new TextEditorCore
        {
            Width = Math.Min(1000, Window.Current.Bounds.Width),
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.NoWrap
        };
        var panel = new Grid();
        panel.Children.Add(core);
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        core.SetText(text);
        core.SetSyntaxLanguage(html ? DocumentLanguages.Find("html") : DocumentLanguages.PlainText, html ? "fixture.html" : "fixture.txt");
        var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
        var lineHeight = editor.TextHeight(0) / scale;
        core.Height = Math.Min(Window.Current.Bounds.Height, VisibleRows * lineHeight);
        await AfterPaintAsync(editor, () => Window.Current.Content = panel, TimeSpan.FromSeconds(30));
        await EnsureWindowVisibleAsync(view);
        // The initial short rows can hide the horizontal scrollbar. Let it
        // take its XAML row before calibrating LinesOnScreen, otherwise a
        // cold restore can lose a row between the paint and its continuation.
        // Do not visit the target or publish its measured width here.
        var viewportWidth = (int)Math.Ceiling(core.ActualWidth * scale);
        if (name != "short" && editor.ScrollWidth <= viewportWidth)
        {
            editor.ScrollWidth = viewportWidth + 1;
            core.UpdateLayout();
        }
        await SettleAsync();
        // Attaching the view can change the font metrics at the window's DPI.
        lineHeight = editor.TextHeight(0) / scale;
        if (editor.LinesOnScreen != VisibleRows && core.Height != VisibleRows * lineHeight)
            await AfterPaintAsync(editor, () => core.Height = VisibleRows * lineHeight);
        for (var pass = 0; pass < 4 && editor.LinesOnScreen != VisibleRows; pass++)
        {
            var delta = VisibleRows - editor.LinesOnScreen;
            await AfterPaintAsync(editor, () =>
            {
                core.Height += delta * (editor.TextHeight(0) / scale);
                core.UpdateLayout();
            });
            await SettleAsync();
        }
        var visibleRows = checked((int)editor.LinesOnScreen);
        var correctnessRun = frames == 2;
        // Correctness still covers every visible row on a smaller desktop.
        // Keep the 48-row contract for comparable performance runs.
        Check(visibleRows == VisibleRows || (correctnessRun && visibleRows >= 24 && visibleRows < VisibleRows),
            $"Fixture {name} arranged {visibleRows} rows.");
        log.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"LONG-LINE {name} rows={visibleRows} bytes={editor.Length} zoom={editor.Zoom} scale={scale} size={core.ActualWidth}x{core.ActualHeight} mode={(correctnessRun ? "correctness" : "performance")}"));
        RecordMemory(log, process, name, "loaded-before-target");

        var coldTrace = EditorUiTrace.Start();
        using var coldPaint = new CorrectPaintLatch(editor, top, visibleRows);
        try
        {
            var cold = await MeasureAsync(log, name, "cold-restore", editor, 1, _ =>
                view.RestoreViewport(0, top, 0, 0, false), coldTrace,
                _ => editor.FirstVisibleLine == top && editor.XOffset == 0, correctPaint: coldPaint);
            Check(editor.FirstVisibleLine == top && editor.LinesOnScreen == visibleRows,
                $"Fixture {name} expected top={top}, rows={visibleRows}; got top={editor.FirstVisibleLine}, rows={editor.LinesOnScreen}.");
            Check(cold.Rebuilds + cold.Previews <= visibleRows + 1,
                $"Fixture {name}: viewport-width preflight and paint repeated work.");
            Check(name == "short" || cold.Previews > 0 || cold.Adoptions > 0 ||
                (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0,
                $"Fixture {name}: the long text must enter the verified preview/background path.");
            await WaitForCorrectPreviewsAsync(log, name, editor, top, cold.RequestQpc, visibleRows, coldPaint);
            RecordMemory(log, process, name, "cold-visible");
            if (name != "short")
                await WaitForFullWidthAsync(log, name, editor, coldTrace, cold.Adoptions, name == "atlas" ? 1 : visibleRows);
        }
        finally { coldTrace.Stop(); }
        RecordMemory(log, process, name, "width-ready");

        // The full measured width admits positions near both ends and in the
        // middle. Exercise the same native horizontal repaint entry point.
        var max = Math.Max(2, editor.ScrollWidth - (int)Math.Ceiling(core.ActualWidth * scale));
        var warmHorizontal = await MeasureAsync(log, name, "hot-horizontal", editor, frames, i =>
            editor.XOffset = (i % 3) switch { 0 => max / 2, 1 => max, _ => 0 },
            acceptsPaint: i => editor.XOffset == ((i % 3) switch { 0 => max / 2, 1 => max, _ => 0 }));
        Check(warmHorizontal.Rebuilds == 0 && warmHorizontal.Previews == 0,
            $"Fixture {name}: warm horizontal scrolling repeated line-layout work.");

        // Later cold/show checks require the leading edge independently of the
        // number of horizontal samples (two in correctness, 24 in benchmarks).
        if (editor.XOffset != 0)
            await AfterPaintAsync(editor, () => editor.XOffset = 0);

        // Fractional motion leaves the physical rows unchanged after initial
        // exposure of the last partial row. Forward motion admits one new row.
        await AfterPaintAsync(editor, () => view.SetVerticalViewport(top, lineHeight * 0.25));
        await SettleAsync();
        var warmVertical = await MeasureAsync(log, name, "hot-vertical-pixels", editor, frames, i =>
            view.SetVerticalViewport(top, lineHeight * (i % 2 == 0 ? 0.5 : 0.25)));
        Check(warmVertical.Rebuilds == 0 && warmVertical.Previews == 0,
            $"Fixture {name}: fractional vertical scrolling repeated line-layout work.");
        var newRows = await MeasureAsync(log, name, "vertical-new-rows", editor, NewRowSteps, i => view.SetVerticalViewport(top + i + 1, 0));
        Check(newRows.Rebuilds + newRows.Previews <= NewRowSteps,
            $"Fixture {name}: vertical scroll repeated line-layout work for 12 forward steps.");
        RecordMemory(log, process, name, "after-scroll");
        if (name == "atlas") RunMeasurementBenchmark(log, editor);

        core.Visibility = Visibility.Collapsed;
        await SettleAsync();
        RecordMemory(log, process, name, "hidden");
        // Showing a retained virtual surface can reuse its old pixels. Move
        // vertically to request a fresh leading-edge paint.
        var pauseShownWorkers = name is "atlas" or "dense" or "unique";
        if (pauseShownWorkers)
        {
            await WaitForWorkersAsync();
            NativeMethods.PauseWorkers(1);
        }
        try
        {
            using var shownPaint = new CorrectPaintLatch(editor, top + ShownAdvance, visibleRows);
            var shown = await MeasureAsync(log, name, "shown-again", editor, 1, _ =>
            {
                core.Visibility = Visibility.Visible;
                view.SetVerticalViewport(top + ShownAdvance, 0);
            }, correctPaint: shownPaint);
            Check(shown.Rebuilds + shown.Previews > 0 ||
                (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0,
                $"Fixture {name}: hidden viewport did not release its layouts.");
            if (name == "atlas")
            {
                await WaitForCorrectPreviewsAsync(log, name + "/shown", editor, top + ShownAdvance, shown.RequestQpc, latch: shownPaint);
                CheckExactGeometryAfterPreview(log, editor);
            }
            else if (name is "dense" or "unique")
                await CheckBusyWorkerTraceAsync(log, name, editor, top + ShownAdvance, shown.RequestQpc, shownPaint);
        }
        finally { if (pauseShownWorkers) NativeMethods.PauseWorkers(0); }
        if (name is "dense" or "unique")
        {
            var pendingNearPan = await MeasureAsync(log, name, "pending-near-horizontal", editor, 6, i =>
                editor.XOffset = i % 2 == 0 ? 200 : 0, correctTop: _ => top + ShownAdvance);
            Check(pendingNearPan.Rebuilds == 0,
                $"Fixture {name}: nearby pending scrolling promoted full physical lines.");
            var pendingPan = await MeasureAsync(log, name, "pending-horizontal", editor, 6, i =>
                editor.XOffset = i % 2 == 0 ? max / 2 : 0);
            Check(pendingPan.Rebuilds == 0, $"Fixture {name}: early horizontal painting promoted whole lines.");
            await AfterPaintAsync(editor, () => editor.XOffset = max / 2);
            var pendingVertical = await MeasureAsync(log, name, "pending-deep-vertical", editor, 6, i =>
                view.SetVerticalViewport(top + ShownAdvance + 1 + i, 0));
            Check(pendingVertical.Rebuilds == 0, $"Fixture {name}: new rows at deep X promoted whole lines.");
        }
        Window.Current.Content = null;
        await SettleAsync();
        RecordMemory(log, process, name, "detached");
    }

    private readonly record struct LayoutCounts(int Rebuilds, int Previews, int Adoptions, long RequestQpc = 0);

    internal sealed partial class CorrectPaintLatch : IDisposable
    {
        private readonly Editor _editor;
        private readonly ulong _pointer;
        private readonly long _top;
        private readonly long _viewportTop;
        private readonly ulong[] _first;
        private readonly ulong[] _latest;
        private TimeSpan _pauseAtRequest;
        internal long RequestQpc { get; private set; }
        internal ulong FirstTextQpc { get; private set; }
        internal ulong AllReadyQpc { get; private set; }
        internal double GcPauseMs { get; private set; }
        private bool _disposed;
        internal int Rows => _first.Length;
        internal long ViewportTop => _viewportTop;
        internal int PaintedRows => _first.Count(stamp => stamp != 0);
        internal ulong LatestTextQpc => _latest.Max();

        internal CorrectPaintLatch(Editor editor, long top, int rows, long? viewportTop = null)
        {
            _editor = editor;
            _pointer = editor.DirectPointer;
            _top = top;
            _viewportTop = viewportTop ?? top;
            _first = new ulong[rows];
            _latest = new ulong[rows];
            // Subscribe before the operation, including synchronous Painted.
            _editor.Painted += OnPainted;
        }

        internal void Begin(long requestQpc)
        {
            RequestQpc = requestQpc;
            _pauseAtRequest = GC.GetTotalPauseDuration();
        }

        private void OnPainted(Editor sender, PaintedEventArgs args)
        {
            if (RequestQpc == 0 || _editor.FirstVisibleLine != _viewportTop) return;
            for (var row = 0; row < _first.Length; row++)
            {
                var stamp = NativeMethods.LastCorrectLinePaint(_pointer, _top + row);
                if (stamp < (ulong)RequestQpc) continue;
                _latest[row] = stamp;
                if (_first[row] == 0) _first[row] = stamp;
            }
            var count = 0;
            var first = ulong.MaxValue;
            ulong all = 0;
            foreach (var stamp in _first)
                if (stamp != 0) { count++; first = Math.Min(first, stamp); all = Math.Max(all, stamp); }
            if (FirstTextQpc == 0 && count != 0) FirstTextQpc = first;
            if (AllReadyQpc == 0 && count == _first.Length)
            {
                AllReadyQpc = all;
                GcPauseMs = (GC.GetTotalPauseDuration() - _pauseAtRequest).TotalMilliseconds;
            }
        }

        internal bool AllVisibleRowsHavePainted()
        {
            var rows = Math.Min(_editor.LinesOnScreen, _editor.LineCount - _viewportTop);
            if (RequestQpc == 0 || rows <= 0 || _editor.FirstVisibleLine != _viewportTop) return false;
            for (var row = 0L; row < rows; row++)
            {
                if (NativeMethods.LastCorrectLinePaint(_pointer, _viewportTop + row) < (ulong)RequestQpc)
                    return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _editor.Painted -= OnPainted;
        }
    }

    private static async Task WaitForCorrectPreviewsAsync(StringBuilder log, string name, Editor editor, long top,
        long requestQpc, int rows = VisibleRows, CorrectPaintLatch latch = null)
    {
        Check(latch != null && latch.RequestQpc == requestQpc && latch.Rows == rows,
            "Correct preview timing requires a latch subscribed before the measured request.");
        // A missing retained layout and a deferred background-only paint both
        // return zero. Pending count alone cannot prove that text was drawn.
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (latch.AllReadyQpc != 0)
            {
                log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"LONG-LINE {name}/all-correct-previews-ready rows={rows} requestQpc={requestQpc} firstTextPaintQpc={latch.FirstTextQpc} allFirstTextPaintQpc={latch.AllReadyQpc} latestTextPaintQpc={latch.LatestTextQpc} firstTextAfterRequestMs={(latch.FirstTextQpc - (ulong)requestQpc) * 1000.0 / Stopwatch.Frequency:F3} afterRequestMs={(latch.AllReadyQpc - (ulong)requestQpc) * 1000.0 / Stopwatch.Frequency:F3} latestAfterRequestMs={(latch.LatestTextQpc - (ulong)requestQpc) * 1000.0 / Stopwatch.Frequency:F3} gcPauseToCorrectMs={latch.GcPauseMs:F3}"));
                latch.Dispose();
                return;
            }
            await Task.Delay(10);
        }
        throw new TimeoutException($"Fixture {name}: {latch.PaintedRows}/{rows} rows received a correct text paint; viewport top={editor.FirstVisibleLine}, expected={latch.ViewportTop}, physical first row={top}.");
    }

    private static LayoutCounts CountLayouts(EditorUiTrace.Result result)
    {
        var rebuilds = 0;
        var previews = 0;
        var adoptions = 0;
        for (var i = 0; i < result.Words.Length; i += EditorUiTrace.RecordWords)
        {
            rebuilds += result.Words[i] == 3 ? 1 : 0;
            previews += result.Words[i] == 4 ? 1 : 0;
            adoptions += result.Words[i] == 18 ? 1 : 0;
        }
        return new LayoutCounts(rebuilds, previews, adoptions);
    }

    private static async Task WaitForFullWidthAsync(StringBuilder log, string name, Editor editor, EditorUiTrace trace,
        int adoptions = 0, int expectedAdoptions = 0)
    {
        const int fullWidthThreshold = 100_000;
        var regression = name.StartsWith("background/", StringComparison.Ordinal);
        if (regression)
            File.WriteAllText(Path.Combine(ApplicationData.Current.LocalFolder.Path, "long-line-background-progress.txt"), name);
        var watch = Stopwatch.StartNew();
        double? firstPublishedMs = null;
        var idleTimes = new List<double>();
        var attribution = new TraceAttribution(log, name + "/cold-layout");
        using var process = Process.GetCurrentProcess();
        long peakPrivate = 0;
        var foregroundCompletions = 0;
        var readyPasses = 0;
        var timeout = regression ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(6);
        while (watch.Elapsed < timeout)
        {
            var result = trace.Drain();
            process.Refresh();
            peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
            attribution.Add(result);
            Check(result.Dropped == 0, $"Fixture {name}: dropped idle-layout diagnostics.");
            if (editor.ScrollWidth > fullWidthThreshold && firstPublishedMs == null)
                firstPublishedMs = watch.Elapsed.TotalMilliseconds;
            for (var i = 0; i < result.Words.Length; i += EditorUiTrace.RecordWords)
                if (result.Words[i] == 1)
                    idleTimes.Add((result.Words[i + 5] - result.Words[i + 4]) * 1000.0 / Stopwatch.Frequency);
            adoptions += CountLayouts(result).Adoptions;
            for (var i = 0; i < result.Words.Length; i += EditorUiTrace.RecordWords)
                if (result.Words[i] == 21) foregroundCompletions++;
            if ((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 && firstPublishedMs.HasValue)
                readyPasses++;
            else readyPasses = 0;
            // Cancellation can briefly have no jobs before the queued repair
            // paint creates their replacements. Require a second completed pass.
            if (readyPasses >= 2 && adoptions >= expectedAdoptions)
            {
                Check(expectedAdoptions == 0 || foregroundCompletions == 0,
                    $"Fixture {name}: an unqueried pending row escaped into synchronous full layout.");
                idleTimes.Sort();
                var idleP95 = idleTimes.Count == 0 ? 0 : idleTimes[(int)Math.Ceiling(idleTimes.Count * 0.95) - 1];
                var idleMax = idleTimes.Count == 0 ? 0 : idleTimes[^1];
                log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"LONG-LINE {name}/all-layouts-ready afterFirstPaintMs={watch.Elapsed.TotalMilliseconds:F3} firstWidthMs={firstPublishedMs:F3} width={editor.ScrollWidth} idleP95Ms={idleP95:F3} idleMaxMs={idleMax:F3} adoptions={adoptions} sampledPeakPrivateBytes={peakPrivate}"));
                attribution.Write();
                return;
            }
            await Task.Delay(20);
        }
        attribution.Write();
        log.AppendLine($"LAYOUT-TIMEOUT {name} pending={NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue} adoptions={adoptions} foregroundCompletions={foregroundCompletions} caret={editor.CurrentPos} top={editor.FirstVisibleLine} x={editor.XOffset}");
        throw new TimeoutException($"Fixture {name}: visible layouts did not finish at idle.");
    }

    private static async Task CheckIndentedPreviewAndVisibilityAsync(StringBuilder log, string prefix)
    {
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        var spaces = new string(' ', 70 * 1024);
        // Keep the requested first long row reachable as the viewport top;
        // otherwise EOF clamps this 12-row viewport back into the prefix.
        core.SetText(prefix + spaces + "text\n" + spaces + "\n" + prefix);
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);
        editor.IndentationGuides = IndentView.LookBoth;
        NativeMethods.PauseWorkers(1);
        try
        {
            using var painted = new CorrectPaintLatch(editor, 64, 2);
            var cold = await MeasureAsync(log, "indented", "cold-restore", editor, 1, _ =>
                view.RestoreViewport(0, 64, 0, 0, false), correctPaint: painted);
            Check(editor.FirstVisibleLine == 64, "The indented fixture must reach its requested first physical long row.");
            await WaitForCorrectPreviewsAsync(log, "indented", editor, 64, cold.RequestQpc, 2, painted);
            Check((NativeMethods.LeadingPaintState(editor.DirectPointer, 64) & 2) != 0 &&
                (NativeMethods.LeadingPaintState(editor.DirectPointer, 65) & 2) != 0,
                "Long leading indentation and whitespace must paint verified partial layouts while full work is paused.");
            Check(editor.ScrollWidth < 10_000,
                $"The indented fixture synchronously published full width {editor.ScrollWidth}.");
            Check(editor.IndentationGuides == IndentView.LookBoth,
                "Indent guides must remain enabled while painting the partial layouts.");
        }
        finally { NativeMethods.PauseWorkers(0); }
        await AfterPaintAsync(editor, () =>
        {
            core.Visibility = Visibility.Collapsed;
            core.Visibility = Visibility.Visible;
        });
        var watch = Stopwatch.StartNew();
        while (editor.ScrollWidth < 100_000 && watch.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(50);
        Check(editor.ScrollWidth > 100_000,
            "Rapid visibility changes must restart width measurement without another scroll.");
        Window.Current.Content = null;
        await SettleAsync();
        log.AppendLine("PASS: leading-space and whitespace-only previews paint with indent guides and publish full width after rapid hide/show.");
    }

    private static async Task CheckRestoredPreviewRangeAsync(StringBuilder log, string prefix)
    {
        foreach (var scenario in new[] { "restore-leading", "display-leading", "display-shallow", "display-shallow-layout", "display-clamped" })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            var source = prefix + MakeDistinctLines(3, 96 * 1024) + prefix;
            core.SetText(source);
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            var shallow = scenario.StartsWith("display-shallow", StringComparison.Ordinal);
            var clamped = scenario == "display-clamped";
            var initialX = shallow || clamped ? 0 : 200_000;
            var targetX = shallow ? 2_000 : 0;
            var requestedX = clamped ? 200_000 : targetX;
            await AfterPaintAsync(editor, () =>
            {
                editor.ScrollWidth = scenario == "display-shallow-layout" || clamped ? 1 : 250_000;
                editor.XOffset = initialX;
            });
            Check(editor.FirstVisibleLine < 64 && editor.XOffset == initialX,
                "The preview-range regression must start on short rows at its old horizontal offset.");
            var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
            NativeMethods.PauseWorkers(1);
            var trace = EditorUiTrace.Start();
            try
            {
                using var painted = new CorrectPaintLatch(editor, 64, 3);
                await AfterPaintAsync(editor, () =>
                {
                    if (scenario == "display-shallow-layout") editor.Zoom++;
                    if (scenario == "restore-leading") view.RestoreViewport(0, 64, 0, 0, false);
                    else view.SetDisplayViewport(64, requestedX / scale, 0);
                }, actionBeginning: painted.Begin);
                Check(editor.FirstVisibleLine == 64 && (clamped ? editor.XOffset < requestedX : editor.XOffset == targetX),
                    "The requested viewport must be projected without pre-clearing its old X offset.");
                if (clamped)
                {
                    // Width measurement precedes PaintText in a diff pane. Its
                    // retained deep intent may project to the prefix's far edge,
                    // outside the safe preview, until Full establishes the extent.
                    var watch = Stopwatch.StartNew();
                    while (Enumerable.Range(64, 3).Any(line =>
                        (NativeMethods.LeadingPaintState(editor.DirectPointer, line) & 3) != 3) &&
                        watch.Elapsed < TimeSpan.FromSeconds(5))
                        await Task.Delay(10);
                }
                else
                    await WaitForCorrectPreviewsAsync(log, scenario, editor, 64, painted.RequestQpc, 3, painted);
                var previewTrace = trace.Drain();
                Check(previewTrace.Dropped == 0 && !HasPhase(previewTrace, 21) && !HasPhase(previewTrace, 18),
                    "Restored prefixes must paint while Full is paused, without foreground completion or full adoption.");
                for (var line = 64; line < 67; line++)
                {
                    var state = NativeMethods.LeadingPaintState(editor.DirectPointer, line);
                    // A deep logical diff viewport may render only background
                    // while verified prefixes remain outside its projected pixels.
                    Check(clamped ? (state & 3) == 3 : state == 3,
                        "Every restored long row must retain a verified preview pending Full.");
                }
                if (clamped)
                    Check(Math.Abs(view.DisplayHorizontalOffset - requestedX / scale) <= 1 / scale,
                        "A clamped diff pane must retain its peer's logical viewport intent while painting its actual pixels.");
                NativeMethods.PauseWorkers(0);
                await WaitForFullWidthAsync(log, "background/" + scenario, editor, trace, expectedAdoptions: 3);
                Check(core.GetText() == source.Replace('\n', '\r'), "Restoring a preview viewport must preserve all normalized document bytes.");
                for (var line = 64; line < 67; line++)
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Restored preview rows must converge to exact geometry at every byte.");
            }
            finally { trace.Stop(); NativeMethods.PauseWorkers(0); Window.Current.Content = null; }
            log.AppendLine(clamped ?
                "PASS: display-clamped retains deep logical intent without foreground layout and converges to exact geometry." :
                $"PASS: {scenario} uses the projected preview range and converges to exact geometry.");
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckOffscreenWidthRepairAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var source = prefix + new string('w', 96 * 1024) + "\n" + prefix;
        core.SetText(source);
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);
        NativeMethods.PauseWorkers(1);
        try
        {
            await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false));
            using var painted = new CorrectPaintLatch(editor, 64, 1);
            await AfterPaintAsync(editor, () =>
            {
                editor.ScrollWidth = 250_000;
                editor.Zoom++;
            }, actionBeginning: painted.Begin);
            await WaitForCorrectPreviewsAsync(log, "offscreen-width", editor, 64, painted.RequestQpc, 1, painted);
            // Let the ordinary width timer defer to the still-pending Full job.
            await Task.Delay(200);
            Check((NativeMethods.ActivityState(editor.DirectPointer) & 8) != 0 &&
                NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 3 && editor.ScrollWidth >= 250_000,
                "The width-repair regression must retain a metrics request and provisional extent behind a pending long row.");
            await AfterPaintAsync(editor, () =>
            {
                view.SetVerticalViewport(0, 0);
                // Force the legal timer-before-compositor ordering in the same UI turn.
                Check(NativeMethods.RunLayoutTick(editor.DirectPointer) == 0,
                    "The diagnostic layout tick must run successfully.");
            });
            Check(editor.FirstVisibleLine == 0 && editor.ScrollWidth < 250_000 &&
                (NativeMethods.ActivityState(editor.DirectPointer) & (8 | 16 | 512)) == 0 &&
                (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0,
                "Dropping the final pending row must reconcile width and stop the timer without orphaning the metrics request.");
            Check(core.GetText() == source.Replace('\n', '\r'), "Offscreen width repair must preserve all normalized document bytes.");
        }
        finally { NativeMethods.PauseWorkers(0); Window.Current.Content = null; }
        await WaitForWorkersAsync();
        log.AppendLine("PASS: dropping the final pending row before paint reconciles metrics width and stops layout work.");
    }

    internal static async Task WaitForWorkersAsync()
    {
        var watch = Stopwatch.StartNew();
        while ((NativeMethods.LayoutStatus(0) >> 32) != 0 && watch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10);
        Check((NativeMethods.LayoutStatus(0) >> 32) == 0, "Cancelled background layout workers did not retire.");
    }

    private static async Task CheckAllLongCaretAtStartAsync(StringBuilder log)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        core.SetText(MakeDistinctLines(3, 80 * 1024));
        Check(editor.CurrentPos == 0, "The first-long-row regression requires its caret at byte zero.");
        NativeMethods.PauseWorkers(1);
        using var painted = new CorrectPaintLatch(editor, 0, 3);
        var prefixTrace = EditorUiTrace.Start();
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core, actionBeginning: painted.Begin);
            await EnsureWindowVisibleAsync(view);
            await WaitForCorrectPreviewsAsync(log, "all-long-caret-zero", editor, 0, painted.RequestQpc, 3, painted);
            var result = prefixTrace.Drain();
            Check(result.Dropped == 0 && !HasPhase(result, 21),
                "A first physical long row with caret zero must validate and preview without foreground completion.");
            for (var line = 0; line < 3; line++)
                Check(NativeMethods.LeadingPaintState(editor.DirectPointer, line) == 3,
                    "Every physical row, including the caret-zero row, must retain a verified pending prefix.");
        }
        catch
        {
            NativeMethods.PauseWorkers(0);
            Window.Current.Content = null;
            throw;
        }
        finally { prefixTrace.Stop(); }
        try
        {
            var exactTrace = EditorUiTrace.Start();
            EditorUiTrace.Result exact;
            try { _ = editor.PointXFromPosition(editor.GetLineEndPosition(0)); }
            finally { exact = exactTrace.Stop(); }
            Check(exact.Dropped == 0 && CountPhase(exact, 21) == 1 &&
                NativeMethods.LeadingPaintState(editor.DirectPointer, 0) == 0 &&
                (NativeMethods.LeadingPaintState(editor.DirectPointer, 1) & 1) != 0 &&
                (NativeMethods.LeadingPaintState(editor.DirectPointer, 2) & 1) != 0,
                "An exact coordinate request must materialize only its own long row.");
            var fullTrace = EditorUiTrace.Start();
            try
            {
                NativeMethods.PauseWorkers(0);
                await WaitForFullWidthAsync(log, "background/all-long-caret-zero", editor, fullTrace, expectedAdoptions: 2);
            }
            finally { fullTrace.Stop(); }
            for (var line = 0; line < 3; line++)
                Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                    "All-long document geometry must match the exact legacy layout at every byte.");
        }
        finally { NativeMethods.PauseWorkers(0); Window.Current.Content = null; }
        await WaitForWorkersAsync();
        log.AppendLine("PASS: a document beginning with long rows previews caret zero safely; exact queries materialize only their own row.");
    }

    private static bool HasPhase(EditorUiTrace.Result result, ulong phase) => CountPhase(result, phase) != 0;

    private static async Task CheckNewRowPreviewPriorityAsync(StringBuilder log, string prefix)
    {
        foreach (var pauseForProof in new[] { true, false })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            core.SetText(prefix + MakeDistinctLines(2, 1024 * 1024) + new string('z', 96 * 1024) + "\n");
            var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
            var lineHeight = editor.TextHeight(0) / scale;
            core.Height = 2 * lineHeight;
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            // Keep the horizontal scrollbar present before measuring the two-row
            // clip. Its first appearance must not remove the partial third row
            // after the first old full layout publishes a real width.
            await AfterPaintAsync(editor, () => editor.ScrollWidth = 20_000_000);
            lineHeight = editor.TextHeight(0) / scale;
            // LinesOnScreen floors the text height and can still admit a
            // third partial row. Find its real paint boundary in short rows,
            // then retain a two-physical-pixel margin below that boundary.
            var calibrationSteps = 0;
            var calibrationLimit = 2 * editor.TextHeight(0) + 4;
            async Task<PaintTiming> PaintClipAsync(int physicalPixels)
            {
                Check(++calibrationSteps <= calibrationLimit,
                    "The priority fixture did not find its third-row paint boundary within two line heights.");
                var timing = new PaintTiming();
                await AfterPaintAsync(editor, () =>
                {
                    core.Height += physicalPixels / scale;
                    core.UpdateLayout();
                    editor.XOffset = editor.XOffset == 0 ? 1 : 0;
                }, timing: timing, acceptsPaint: () => editor.FirstVisibleLine == 0);
                return timing;
            }
            await PaintClipAsync(0);
            while (NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 2) != 0)
                await PaintClipAsync(-1);
            do { await PaintClipAsync(1); }
            while (NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 2) == 0);
            var calibrated = await PaintClipAsync(-2);
            var secondStamp = NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 1);
            var thirdStamp = NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 2);
            Check(secondStamp >= (ulong)calibrated.BeforeActionQpc && thirdStamp == 0,
                "The priority fixture must paint its second short row after calibration while excluding the third row.");
            log.AppendLine($"PRIORITY-CLIP pausedProof={pauseForProof} height={core.ActualHeight:F3} lineHeight={lineHeight:F3} rows={editor.LinesOnScreen} steps={calibrationSteps} row1Stamp={secondStamp} row2Stamp={thirdStamp}");
            NativeMethods.PauseWorkers(1);
            try
            {
                using var oldPaint = new CorrectPaintLatch(editor, 64, 2);
                await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false), actionBeginning: oldPaint.Begin);
                await WaitForCorrectPreviewsAsync(log, "priority/old-rows", editor, 64, oldPaint.RequestQpc, 2, oldPaint);
                Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 66) == 0 &&
                    NativeMethods.SnapshotCopyProgress(editor.DirectPointer, 66) == 0,
                    "The priority fixture must keep the third physical row outside the initial viewport.");
                await WaitForWorkersAsync();
                var proofTrace = EditorUiTrace.Start();
                try
                {
                    NativeMethods.PauseWorkers(0);
                    var watch = Stopwatch.StartNew();
                    ulong firstStarted, secondStarted;
                    do
                    {
                        firstStarted = NativeMethods.FullLayoutStarted(editor.DirectPointer, 64);
                        secondStarted = NativeMethods.FullLayoutStarted(editor.DirectPointer, 65);
                        if (firstStarted != 0 && secondStarted != 0) break;
                        await Task.Delay(1);
                    } while (watch.Elapsed < TimeSpan.FromSeconds(5));
                    Check(firstStarted != 0 && secondStarted != 0,
                        "Both old rows must actually enter unfinished full computation before the new row is revealed.");
                    if (pauseForProof) NativeMethods.PauseWorkers(1);
                    using var newPaint = new CorrectPaintLatch(editor, 66, 1, viewportTop: 64);
                    var generation = NativeMethods.ActivityState(editor.DirectPointer) >> 32;
                    await AfterPaintAsync(editor, () => view.SetVerticalViewport(64, lineHeight * 0.5), actionBeginning: newPaint.Begin);
                    await WaitForCorrectPreviewsAsync(log, pauseForProof ? "priority/new-row" : "priority/unpaused-new-row",
                        editor, 66, newPaint.RequestQpc, 1, newPaint);
                    var oldFullStillUnfinished = NativeMethods.FullLayoutStarted(editor.DirectPointer, 64) != 0 &&
                        NativeMethods.FullLayoutStarted(editor.DirectPointer, 65) != 0;
                    Check((NativeMethods.ActivityState(editor.DirectPointer) >> 32) == generation &&
                        (!pauseForProof || (oldFullStillUnfinished &&
                            NativeMethods.LeadingPaintState(editor.DirectPointer, 66) == 3)),
                        "A new row's verified preview must finish while both retained old full jobs remain unfinished.");
                    log.AppendLine($"FULL-YIELD pausedProof={pauseForProof} oldStartedQpc={firstStarted}/{secondStarted} newRequestQpc={newPaint.RequestQpc} newCorrectPaintQpc={newPaint.AllReadyQpc} oldFullStillUnfinished={oldFullStillUnfinished} top={editor.FirstVisibleLine} fraction={view.DisplayVerticalOffset:F3} rows={editor.LinesOnScreen} thirdState={NativeMethods.LeadingPaintState(editor.DirectPointer, 66)}");
                    NativeMethods.PauseWorkers(0);
                    await WaitForFullWidthAsync(log, "background/new-row-priority-" + pauseForProof, editor, proofTrace, expectedAdoptions: 3);
                    log.AppendLine($"FULL-YIELD-READY top={editor.FirstVisibleLine} fraction={view.DisplayVerticalOffset:F3} rows={editor.LinesOnScreen} states={NativeMethods.LeadingPaintState(editor.DirectPointer, 64)}/{NativeMethods.LeadingPaintState(editor.DirectPointer, 65)}/{NativeMethods.LeadingPaintState(editor.DirectPointer, 66)}");
                }
                finally { proofTrace.Stop(); }
                for (var row = 64; row < 67; row++)
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, row) == 0,
                        "Yielding and resuming a full job must preserve every byte coordinate.");
            }
            finally { NativeMethods.PauseWorkers(0); Window.Current.Content = null; }
            await WaitForWorkersAsync();
            log.AppendLine($"PASS: a newly exposed row previews with two running full jobs; pausedProof={pauseForProof}, retained geometry remains exact.");
        }
    }

    private static async Task CheckFullFailureFallbackAsync(StringBuilder log, string prefix)
    {
        foreach (var adoptionFailure in new[] { false, true })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 120, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            // Tail rows prevent EOF from clamping top64 above the target row.
            core.SetText(prefix + MakeDistinctLines(1, 96 * 1024) + prefix);
            var expected = core.GetText();
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.PauseWorkers(1);
            try
            {
                using var painted = new CorrectPaintLatch(editor, 64, 1);
                await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false), actionBeginning: painted.Begin);
                Check(editor.FirstVisibleLine == 64, "The failure fixture must reach its requested physical long row.");
                var label = adoptionFailure ? "adoption-failure" : "full-failure";
                await WaitForCorrectPreviewsAsync(log, label + "/prefix", editor, 64, painted.RequestQpc, 1, painted);
                Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 3,
                    "Failure injection must begin after a verified prefix has actually painted.");
                var trace = EditorUiTrace.Start();
                try
                {
                    if (adoptionFailure) NativeMethods.FailLayoutAdoptions(editor.DirectPointer, 1);
                    else NativeMethods.FailFullLayouts(1);
                    NativeMethods.PauseWorkers(0);
                    var watch = Stopwatch.StartNew();
                    while ((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0 &&
                        watch.Elapsed < TimeSpan.FromSeconds(15))
                        await Task.Delay(10);
                    var result = trace.Drain();
                    Check(result.Dropped == 0 && HasPhase(result, 21) && CountLayouts(result).Rebuilds > 0 &&
                        CountLayouts(result).Adoptions == (adoptionFailure ? 1 : 0),
                        "The injected job must take the foreground repair path, rather than silently completing in the background.");
                    Check((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 &&
                        NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 0 &&
                        NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0 && core.GetText() == expected,
                        "A full-stage failure after preview must repair to exact geometry and leave no pending or altered text.");
                }
                finally { trace.Stop(); }
            }
            finally
            {
                NativeMethods.FailFullLayouts(0);
                NativeMethods.FailLayoutAdoptions(editor.DirectPointer, 0);
                NativeMethods.PauseWorkers(0);
                Window.Current.Content = null;
            }
            await WaitForWorkersAsync();
            log.AppendLine($"PASS: {(adoptionFailure ? "partial-swap adoption" : "full computation")} failure after a verified preview falls back to exact layout without stale pixels or altered bytes.");
        }
    }

    private static async Task WaitForLayoutQuiescenceAsync(Editor editor)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            if ((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 &&
                (NativeMethods.ActivityState(editor.DirectPointer) & 512) == 0) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("The repaired line and its layout timer did not become idle.");
    }

    private static async Task CheckExactDeferredRepairAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        core.SetText(prefix + new string('W', 96 * 1024) + "\n" + prefix);
        var expected = core.GetText();
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);
        await AfterPaintAsync(editor, () => editor.ScrollWidth = 250_000);
        NativeMethods.PauseWorkers(1);
        try
        {
            using var prefixPaint = new CorrectPaintLatch(editor, 64, 1);
            await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false), actionBeginning: prefixPaint.Begin);
            await WaitForCorrectPreviewsAsync(log, "exact-repair/prefix", editor, 64, prefixPaint.RequestQpc, 1, prefixPaint);
            await AfterPaintAsync(editor, () => editor.XOffset = 200_000);
            Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 7,
                "The read-only query must begin with genuinely deferred deep-scroll pixels.");
            Check(NativeMethods.ReferenceLineWidth(editor.DirectPointer, 64, out var fullWidth) == 0 &&
                fullWidth > editor.ScrollWidth, "The queried line must extend beyond the currently published width.");
            using var repaired = new CorrectPaintLatch(editor, 64, 1);
            // No scroll/edit/Redraw accompanies this query. The promotion must
            // publish its own width and repair the existing blank pixels.
            await AfterPaintAsync(editor, () => _ = editor.PointXFromPosition(editor.GetLineEndPosition(64)),
                actionBeginning: repaired.Begin);
            await WaitForCorrectPreviewsAsync(log, "exact-repair/result", editor, 64, repaired.RequestQpc, 1, repaired);
            await WaitForLayoutQuiescenceAsync(editor);
            Check(editor.ScrollWidth >= fullWidth && NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 0 &&
                NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0 && core.GetText() == expected,
                "A read-only synchronous promotion must repair pixels, publish the width and retain exact bytes/geometry.");
        }
        finally { NativeMethods.PauseWorkers(0); Window.Current.Content = null; }
        await WaitForWorkersAsync();
        log.AppendLine("PASS: a read-only exact query repairs deferred pixels and publishes full width without another user action.");
    }

    private static async Task CheckPreparationFailuresAsync(StringBuilder log, string prefix)
    {
        foreach (var stage in new uint[] { 4, 1, 2 })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            core.SetText(prefix + new string('x', 96 * 1024) + "\n" + prefix);
            var expected = core.GetText();
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.PauseWorkers(1);
            NativeMethods.FailBackgroundStages(editor.DirectPointer, stage);
            var trace = EditorUiTrace.Start();
            try
            {
                using var painted = new CorrectPaintLatch(editor, 64, 1);
                await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false), actionBeginning: painted.Begin);
                await WaitForCorrectPreviewsAsync(log, "prepare-failure/" + stage, editor, 64, painted.RequestQpc, 1, painted);
                await WaitForLayoutQuiescenceAsync(editor);
                var result = trace.Drain();
                Check(result.Dropped == 0 && HasPhase(result, 21) && CountLayouts(result).Rebuilds > 0 &&
                    CountLayouts(result).Adoptions == 0 && core.GetText() == expected &&
                    NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0,
                    "A one-shot preparation failure must choose exact fallback, rather than retry to a paused full job.");
            }
            finally
            {
                trace.Stop();
                NativeMethods.FailBackgroundStages(editor.DirectPointer, 0);
                NativeMethods.PauseWorkers(0);
                Window.Current.Content = null;
            }
            await WaitForWorkersAsync();
            log.AppendLine($"PASS: background preparation failure stage={stage} repairs exactly and stops its timer.");
        }
    }

    private static async Task CheckAnnotationOnlyFailureAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        core.SetText(prefix + new string('x', 96 * 1024) + "\tend\n" + prefix);
        var expected = core.GetText();
        editor.AnnotationSetText(64, "first annotation\nsecond annotation\nthird annotation");
        editor.AnnotationVisible = AnnotationVisible.Standard;
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);
        NativeMethods.PauseWorkers(1);
        var trace = EditorUiTrace.Start();
        try
        {
            await AfterPaintAsync(editor, () => view.SetVerticalViewport(65, 0));
            Check(editor.FirstVisibleLine == 65 && editor.DocLineFromVisible(65) == 64,
                "Only the annotation subrows of the long physical line must be visible.");
            await WaitForLayoutQuiescenceAsync(editor);
            var result = trace.Drain();
            Check(result.Dropped == 0 && HasPhase(result, 16) && HasPhase(result, 21) &&
                NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 0 &&
                NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0 && core.GetText() == expected,
                "An ineligible annotation-only row must repaint its visible subrows and clear failed/pending state.");
        }
        finally { trace.Stop(); NativeMethods.PauseWorkers(0); Window.Current.Content = null; }
        await WaitForWorkersAsync();
        log.AppendLine("PASS: annotation-only visibility repairs an ineligible long row and stops background layout work.");
    }

    private static async Task CheckConcurrentPaintPhasesAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        core.SetText(prefix + MakeDistinctLines(3, 96 * 1024) + prefix);
        var expected = core.GetText();
        editor.PhasesDraw = PhasesDraw.Multiple;
        editor.BufferedDraw = false;
        editor.SetSelection(0, editor.Length - 1);
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);
        await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
        NativeMethods.PauseWorkers(1);
        try
        {
            using var painted = new CorrectPaintLatch(editor, 64, 3);
            await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false), actionBeginning: painted.Begin);
            await WaitForCorrectPreviewsAsync(log, "phase-race/prefix", editor, 64, painted.RequestQpc, 3, painted);
            Check(editor.LinesOnScreen > 1 && NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 3,
                "The concurrent phase regression needs multiple physical rows with paused pending prefixes.");
            var trace = EditorUiTrace.Start();
            try
            {
                NativeMethods.CompleteBetweenPaintPhases(editor.DirectPointer, 64);
                using var correct = new CorrectPaintLatch(editor, 64, 3);
                await AfterPaintAsync(editor, () => editor.XOffset = 200_000, actionBeginning: correct.Begin);
                var state = NativeMethods.CompleteBetweenPaintPhases(editor.DirectPointer, -1);
                Check(state == 7,
                    $"A job must become Ready between back/text without changing the deferred row decision inside that frame: {state}.");
                await WaitForCorrectPreviewsAsync(log, "phase-race/result", editor, 64, correct.RequestQpc, 3, correct);
                await WaitForFullWidthAsync(log, "background/phase-race", editor, trace, expectedAdoptions: 3);
                Check(core.GetText() == expected && Enumerable.Range(64, 3).All(line =>
                    NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0),
                    "The subsequent complete phase repaint must retain exact text and geometry.");
            }
            finally { trace.Stop(); }
        }
        finally
        {
            NativeMethods.CompleteBetweenPaintPhases(editor.DirectPointer, -2);
            NativeMethods.PauseWorkers(0);
            Window.Current.Content = null;
        }
        await WaitForWorkersAsync();
        log.AppendLine("PASS: concurrent completion between multiple paint phases preserves one row decision until the next repaint.");
    }

    private static int CountPhase(EditorUiTrace.Result result, ulong phase)
    {
        var count = 0;
        for (var offset = 0; offset < result.Words.Length; offset += EditorUiTrace.RecordWords)
            if (result.Words[offset] == phase) count++;
        return count;
    }

    private static async Task CheckTailEligibilityGuardsAsync(StringBuilder log, string prefix)
    {
        var head = new string('x', 96 * 1024);
        foreach (var kind in new[] { "rtl", "neutral-rtl", "rlo", "representation", "representation-emoji", "style", "control", "invalid-utf8" })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 120, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            var row = kind switch
            {
                "rtl" => head + "אב",
                "neutral-rtl" => new string(' ', 96 * 1024) + "123 אב",
                "rlo" => head + "\u202eabc\u202c",
                "representation" => head + "é",
                "representation-emoji" => head + "😀",
                "control" => head + "\tZ",
                _ => head + "Z"
            };
            core.SetText(prefix + row + "\n");
            var rowStart = editor.PositionFromLine(64);
            if (kind == "representation") editor.SetRepresentation("é", "[accent]");
            if (kind == "representation-emoji") editor.SetRepresentation("😀", "[emoji]");
            if (kind == "style")
            {
                editor.StartStyling(rowStart + head.Length, 0);
                editor.SetStyling(1, 1);
                Check(editor.GetStyleAt(rowStart + head.Length) == 1, "The tail-style fixture must contain a nonuniform style.");
            }
            if (kind == "invalid-utf8")
            {
                byte[] invalid = [.. Encoding.UTF8.GetBytes(prefix + head), 0xf0, 0x9f, (byte)'Z', (byte)'\n'];
                core.SetText(string.Empty);
                editor.AddTextFromBuffer(invalid.Length, invalid.AsBuffer());
                editor.SetSelection(0, 0);
                Check(unchecked((byte)editor.GetCharAt(rowStart + head.Length)) == 0xf0, "The fixture must preserve its invalid UTF-8 byte.");
            }
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            NativeMethods.PauseWorkers(1);
            var incorrectPreview = false;
            void Observe(WinUIEditor.Editor sender, PaintedEventArgs args) =>
                incorrectPreview |= (NativeMethods.LeadingPaintState(editor.DirectPointer, 64) & 2) != 0;
            editor.Painted += Observe;
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false));
                var watch = Stopwatch.StartNew();
                while ((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0 &&
                    watch.Elapsed < TimeSpan.FromSeconds(15))
                    await Task.Delay(10);
                Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 0 &&
                    NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0,
                    $"Ineligible tail {kind} must finish on the exact path while full asynchronous geometry is paused.");
                var result = trace.Drain();
                Check(result.Dropped == 0 && !incorrectPreview && CountLayouts(result).Previews == 0,
                    $"An unsafe {kind} suffix must never publish or draw a provisional prefix.");
            }
            finally
            {
                trace.Stop();
                editor.Painted -= Observe;
                NativeMethods.PauseWorkers(0);
                Window.Current.Content = null;
            }
            log.AppendLine($"PASS: whole-row eligibility rejects {kind} beyond the visible prefix before publishing any preview.");
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckSnapshotCopyCancellationAsync(StringBuilder log)
    {
        var body = new string('x', 1024 * 1024);
        foreach (var kind in new[] { "edit", "hide", "replace" })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 120, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            core.SetText(body + "\n");
            // TextEditorCore normalizes loaded text to its internal CR form.
            // Assert that contract before any asynchronous copying or mutation.
            var normalizedExpected = body + "\r";
            Check(core.GetText() == normalizedExpected,
                "The snapshot fixture must begin with the complete CR-normalized source.");
            // Observe copying independently of implicit caret following, which
            // must now await whole-row eligibility before completing restore.
            view.RestoreViewport(0, 0, 0, 0, false);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 1);
            NativeMethods.PauseWorkers(1);
            try
            {
                await AfterPaintAsync(editor, () => Window.Current.Content = core);
                await EnsureWindowVisibleAsync(view);
                var watch = Stopwatch.StartNew();
                ulong progress;
                do
                {
                    progress = NativeMethods.SnapshotCopyProgress(editor.DirectPointer, 0);
                    if ((uint)progress > 0 && (uint)progress < (progress >> 32)) break;
                    await Task.Delay(2);
                } while (watch.Elapsed < TimeSpan.FromSeconds(5));
                var copied = (uint)progress;
                var length = progress >> 32;
                Check(length >= (ulong)body.Length && copied > 0 && copied < length,
                    $"Snapshot cancellation {kind} must observe a strictly partial copy, copied={copied}/{length}.");
                Check((NativeMethods.LeadingPaintState(editor.DirectPointer, 0) & 2) == 0,
                    "An incomplete source snapshot must not publish a prefix.");
                var expected = normalizedExpected;
                using var mutationPaint = new CorrectPaintLatch(editor, 0, 1);
                mutationPaint.Begin(Stopwatch.GetTimestamp());
                if (kind == "hide")
                {
                    core.Visibility = Visibility.Collapsed;
                    await SettleAsync();
                    Check(NativeMethods.SnapshotCopyProgress(editor.DirectPointer, 0) == 0,
                        "Hiding during a partial snapshot must release that line's copy state.");
                    editor.InsertText(700_000, "hidden-change");
                    expected = expected.Insert(700_000, "hidden-change");
                    NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
                    await AfterPaintAsync(editor, () => core.Visibility = Visibility.Visible);
                }
                else
                {
                    await AfterPaintAsync(editor, () =>
                    {
                        if (kind == "replace") core.SetText("replacement Ω");
                        else
                        {
                            editor.SetTargetRange(700_000, 700_007);
                            editor.ReplaceTarget(7, "changed");
                        }
                    });
                    expected = kind == "replace" ? "replacement Ω" : expected.Remove(700_000, 7).Insert(700_000, "changed");
                    NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
                }
                Check(core.GetText() == expected, $"Snapshot cancellation {kind} must preserve the current document bytes.");
                if (kind != "replace")
                {
                    await WaitForCorrectPreviewsAsync(log, "copy-cancel/" + kind, editor, 0, mutationPaint.RequestQpc, 1, mutationPaint);
                    var trace = EditorUiTrace.Start();
                    try
                    {
                        NativeMethods.PauseWorkers(0);
                        await WaitForFullWidthAsync(log, "background/copy-cancel-" + kind, editor, trace, expectedAdoptions: 1);
                    }
                    finally { trace.Stop(); }
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, 0) == 0,
                        "A cancelled partial snapshot must never adopt mixed old/new byte geometry.");
                }
                else
                {
                    NativeMethods.PauseWorkers(0);
                    await WaitForWorkersAsync();
                    Check(NativeMethods.SnapshotCopyProgress(editor.DirectPointer, 0) == 0 &&
                        (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0,
                        "Replacing the document during copying must leave no old line pending.");
                }
                Check(core.GetText() == expected, "A stale completion must not alter the replacement document.");
                log.AppendLine($"PASS: partial source snapshot {kind} cancels safely at copied={copied}/{length} and publishes only current bytes.");
            }
            finally
            {
                NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
                NativeMethods.PauseWorkers(0);
                Window.Current.Content = null;
            }
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckBusyWorkerTraceAsync(StringBuilder log, string name, Editor editor, long top, long requestQpc,
        CorrectPaintLatch painted)
    {
        var visibleRows = painted.Rows;
        await WaitForCorrectPreviewsAsync(log, name + "/paused-full", editor, top, requestQpc, visibleRows, painted);
        for (var row = 0; row < visibleRows; row++)
            Check(NativeMethods.LeadingPaintState(editor.DirectPointer, top + row) == 3,
                "Pausing full geometry must still let every visible row validate and paint a correct prefix.");
        var watch = Stopwatch.StartNew();
        Check((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) >= (ulong)visibleRows,
            "The priority regression requires all verified prefixes to remain pending full geometry.");
        var trace = EditorUiTrace.Start();
        var ticks = 0;
        var submissions = 0;
        var adoptions = 0;
        watch.Restart();
        try
        {
            while (ticks < 3 && watch.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(20);
                var result = trace.Drain();
                Check(result.Dropped == 0, "Busy worker polling must not overflow the trace.");
                for (var i = 0; i < result.Words.Length; i += EditorUiTrace.RecordWords)
                {
                    if (result.Words[i] == 15) ticks++;
                    if (result.Words[i] == 16) submissions++;
                    if (result.Words[i] == 18) adoptions++;
                }
            }
            Check(ticks >= 3 && submissions == 0 && adoptions == 0 &&
                (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) >= (ulong)visibleRows,
                $"Paused full work must not be repeatedly submitted or adopted: ticks={ticks}, admitted={submissions}, adopted={adoptions}, activity={NativeMethods.ActivityState(editor.DirectPointer)}.");
            log.AppendLine($"PREVIEW-PRIORITY {name} rows={visibleRows} ticks={ticks} admittedSubmissions={submissions} fullAdoptions={adoptions} active={NativeMethods.LayoutStatus(0) >> 32}");
        }
        finally { trace.Stop(); }
    }

    private static async Task CheckCrLfHalfDeletionAsync(StringBuilder log, string prefix)
    {
        foreach (var keepCr in new[] { true, false })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            // Bypass TextEditorCore.SetText's CR normalization: the cache must
            // initially contain both physical bytes of every CRLF pair.
            var source = prefix + new string('w', 70 * 1024) + "\r\n" +
                new string('y', 70 * 1024) + "\r\n" + new string('z', 70 * 1024) + "\r\n";
            core.SetText(string.Empty);
            var bytes = Encoding.UTF8.GetBytes(source);
            editor.AddTextFromBuffer(bytes.Length, bytes.AsBuffer());
            editor.SetSelection(0, 0);
            editor.ViewEOL = true;
            Check(core.GetText() == source, "The CRLF range-invalidation fixture must retain both source bytes.");
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false));
            for (var row = 64; row < 67; row++)
                Check(NativeMethods.CompareGeometry(editor.DirectPointer, row) == 0,
                    "The CRLF regression must start with complete exact cached long rows.");
            var end = editor.GetLineEndPosition(64);
            Check(editor.GetCharAt(end) == '\r' && editor.GetCharAt(end + 1) == '\n',
                "The cached first long row must have a genuine CRLF ending.");
            var removeAt = end + (keepCr ? 1 : 0);
            var expected = source.Remove(checked((int)removeAt), 1);
            await AfterPaintAsync(editor, () => editor.DeleteRange(removeAt, 1));
            Check(core.GetText() == expected && editor.GetCharAt(end) == (keepCr ? '\r' : '\n'),
                "Deleting half a CRLF must preserve the other ending byte and every surrounding character.");
            // A paint notification can precede the exact layout for a different
            // row. Wait only for unfinished caches. Never retry a mismatch.
            const uint errorIoPending = 997;
            var refresh = System.Diagnostics.Stopwatch.StartNew();
            for (var row = 64; row < 67; row++)
            {
                uint status;
                while ((status = NativeMethods.CompareGeometry(editor.DirectPointer, row)) == errorIoPending &&
                    refresh.Elapsed < TimeSpan.FromSeconds(3))
                    await Task.Delay(5);
                Check(status == 0, $"CRLF half deletion (keepCr={keepCr}) failed ViewEOL geometry at row {row}, " +
                    $"status={status}, leading={NativeMethods.LeadingPaintState(editor.DirectPointer, row)}, " +
                    $"paint={NativeMethods.LastCorrectLinePaint(editor.DirectPointer, row)}.");
            }
            Window.Current.Content = null;
            log.AppendLine($"PASS: CRLF -> {(keepCr ? "CR" : "LF")} refreshes the previous physical row and keeps exact visible-EOL geometry.");
        }
        await WaitForWorkersAsync();
    }

    private static async Task CheckBackgroundInvalidationAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        var geometryText = prefix + MakeDistinctLines(3, 80 * 1024).Replace("é", "é😀e\u0301ffi", StringComparison.Ordinal) + prefix;
        core.SetText(geometryText);
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);

        async Task ColdAsync(long top = 64)
        {
            await WaitForWorkersAsync();
            NativeMethods.PauseWorkers(1);
            try
            {
                using var painted = new CorrectPaintLatch(editor, top, (int)Math.Min(3, 67 - top));
                await AfterPaintAsync(editor, () =>
                {
                    editor.Zoom = editor.Zoom == 0 ? 1 : 0;
                    editor.XOffset = 0;
                    view.RestoreViewport(0, top, 0, 0, false);
                }, actionBeginning: painted.Begin);
                await EnsureWindowVisibleAsync(view);
                Check(editor.FirstVisibleLine == top, "The invalidation fixture must reach the requested viewport before observing correct text.");
                await WaitForCorrectPreviewsAsync(log, "background/cold", editor, top, painted.RequestQpc,
                    (int)Math.Min(3, 67 - top), painted);
                Check((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) > 0,
                    "The invalidation regression must begin with verified prefixes pending full geometry.");
            }
            catch
            {
                NativeMethods.PauseWorkers(0);
                throw;
            }
        }
        async Task VerifyAsync(string change, Action mutation)
        {
            await ColdAsync();
            var trace = EditorUiTrace.Start();
            try
            {
                try { await AfterPaintAsync(editor, mutation); }
                finally { NativeMethods.PauseWorkers(0); }
                var expected = core.GetText();
                await WaitForFullWidthAsync(log, "background/" + change, editor, trace);
                Check(core.GetText() == expected, $"Background completion changed text after {change}.");
                for (var line = 64; line < 67; line++)
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        $"Every byte coordinate must match full layout after {change} on line {line}.");
            }
            finally { trace.Stop(); }
            log.AppendLine($"PASS: background {change} preserves every byte coordinate and document text.");
        }

        // Reading aids own indicators 8 and 9. Their timer can run between
        // this fixture's mutation and the next paint.
        const int testIndicator = 12;
        foreach (var decoration in new[] { "indicator", "brace", "change-history" })
        {
            foreach (var multipleCarets in new[] { false, true })
            {
                // Style configuration invalidates retained layouts. Finish it
                // before ColdAsync creates the prefixes under test.
                if (decoration == "indicator") editor.IndicSetStyle(testIndicator, IndicatorStyle.Box);
                if (decoration == "brace")
                {
                    editor.IndicSetStyle(9, IndicatorStyle.Box);
                    editor.BraceHighlightIndicator(true, 9);
                }
                if (decoration == "change-history")
                {
                    editor.EmptyUndoBuffer();
                    editor.SetSavePoint();
                }
                await ColdAsync();
                var expected = core.GetText();
                var observedTop = multipleCarets && decoration != "change-history" ? 65 : 64;
                var observedRows = observedTop == 65 ? 1 : 3;
                using var decoratedPaint = new CorrectPaintLatch(editor, observedTop, observedRows, viewportTop: 64);
                var trace = EditorUiTrace.Start();
                try
                {
                    await AfterPaintAsync(editor, () =>
                    {
                        if (decoration == "indicator")
                        {
                            // Make the refresh below observe a changed caret.
                            editor.SetSelection(1, 1);
                            core.RefreshReadingAids();
                        }
                        editor.SetSelection(0, 0);
                        if (multipleCarets)
                        {
                            var otherCaret = editor.PositionFromLine(1);
                            editor.AddSelection(otherCaret, otherCaret);
                        }
                        Check(editor.Selections == (multipleCarets ? 2 : 1) && Enumerable.Range(64, 3).All(line =>
                            NativeMethods.LeadingPaintState(editor.DirectPointer, line) == 3),
                            "Decorations must be applied to already-painted pending prefixes with the intended carets already present.");
                        var generation = NativeMethods.ActivityState(editor.DirectPointer) >> 32;
                        var start = editor.PositionFromLine(65);
                        if (decoration == "indicator")
                        {
                            editor.IndicatorCurrent = testIndicator;
                            editor.IndicatorValue = 1;
                            editor.IndicatorFillRange(start + 32, 3);
                            core.RefreshReadingAids();
                        }
                        else if (decoration == "brace")
                        {
                            // Apply any pending automatic brace update first.
                            core.RefreshReadingAids();
                            editor.BraceHighlight(start + 32, start + 34);
                        }
                        else
                        {
                            editor.ChangeHistory = ChangeHistoryOption.Enabled | ChangeHistoryOption.Indicators;
                        }
                        Check((NativeMethods.ActivityState(editor.DirectPointer) >> 32) == generation &&
                            Enumerable.Range(64, 3).All(line =>
                                (NativeMethods.LeadingPaintState(editor.DirectPointer, line) & 1) != 0),
                            "The decoration-only mutation must preserve the same pending snapshots until paint runs its exact-layout guard.");
                        editor.XOffset = 1;
                    }, actionBeginning: decoratedPaint.Begin);
                    await WaitForCorrectPreviewsAsync(log, "decoration/" + decoration + "-multi-" + multipleCarets,
                        editor, observedTop, decoratedPaint.RequestQpc, observedRows, decoratedPaint);
                    var result = trace.Drain();
                    var exactRows = decoration == "change-history" ? 3 : 1;
                    if (decoration == "indicator")
                        Check(editor.IndicatorValueAt(testIndicator, editor.PositionFromLine(65) + 32) == 1,
                            "The test indicator must survive the automatic reading-aid refresh through paint.");
                    var layouts = CountLayouts(result);
                    var leading = NativeMethods.LeadingPaintState(editor.DirectPointer, 65);
                    Check(result.Dropped == 0 && layouts.Rebuilds >= exactRows && layouts.Adoptions == 0 && leading == 0,
                        $"Expected exact paint with workers paused for {decoration}, multipleCarets={multipleCarets}, " +
                        $"dropped={result.Dropped}, rebuilds={layouts.Rebuilds}/{exactRows}, adoptions={layouts.Adoptions}, leading={leading}.");
                    Check(core.GetText() == expected, $"Applying {decoration} changed the document.");
                    foreach (var line in new[] { 64, 66 })
                    {
                        var state = NativeMethods.LeadingPaintState(editor.DirectPointer, line);
                        Check(decoration == "change-history" ? state == 0 : state == 3,
                            "Only the decorated physical row should lose its preview; global change-history indicators keep the existing all-exact fallback.");
                    }
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, 65) == 0,
                        "Decorated-row geometry must match the full legacy layout at every byte.");
                    editor.SetSelection(0, 0);
                    NativeMethods.PauseWorkers(0);
                    await WaitForFullWidthAsync(log, "background/decoration-" + decoration, editor, trace,
                        expectedAdoptions: 3 - exactRows);
                    for (var line = 64; line < 67; line++)
                        Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                            "Decoration fallback and resumed neighboring geometry must remain byte-exact.");
                    Check(core.GetText() == expected, "Decoration fallback must preserve the explicit expected document text.");
                }
                finally
                {
                    trace.Stop();
                    NativeMethods.PauseWorkers(0);
                    editor.SetSelection(0, 0);
                    editor.IndicatorCurrent = testIndicator;
                    editor.IndicatorClearRange(0, editor.Length);
                    editor.BraceHighlight(-1, -1);
                    editor.ChangeHistory = ChangeHistoryOption.Disabled;
                }
                log.AppendLine($"PASS: already-painted prefixes become exact for {decoration}, multipleCarets={multipleCarets}; unrelated rows retain asynchronous geometry where supported.");
            }
        }

        await VerifyAsync("edit", () => editor.InsertText(editor.PositionFromLine(65) + 37, "Ω"));
        await VerifyAsync("zoom", () => editor.Zoom++);
        await VerifyAsync("monospace", () =>
        {
            editor.StyleSetFont(0, "Consolas");
            editor.StyleSetCheckMonospaced(0, true);
        });

        // Completed rows must survive ordinary byte/style revalidation. A
        // pending-only cancellation must not put the entire page back through
        // prefix construction when only an unrelated offscreen row changes.
        foreach (var styleChange in new[] { false, true })
        {
            await WaitForWorkersAsync();
            for (var line = 64; line < 67; line++)
                Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                    "The cache-retention regression requires complete exact rows.");
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () =>
                {
                    var offscreen = editor.PositionFromLine(100);
                    if (styleChange)
                    {
                        editor.StartStyling(offscreen, 0);
                        editor.SetStyling(3, editor.GetStyleAt(offscreen) == 1 ? 2 : 1);
                    }
                    else editor.InsertText(offscreen, "retained");
                    editor.XOffset = editor.XOffset == 0 ? 1 : 0;
                });
                await SettleAsync();
                var result = trace.Drain();
                var counts = CountLayouts(result);
                Check(result.Dropped == 0 && counts.Rebuilds == 0 && counts.Previews == 0 && counts.Adoptions == 0 &&
                    (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0,
                    "An offscreen edit/restyle must reuse all completed visible geometry without scheduling new layouts.");
                for (var line = 64; line < 67; line++)
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Retained completed rows must remain byte-exact after an offscreen edit/restyle.");
            }
            finally { trace.Stop(); }
        }
        foreach (var shrinking in new[] { false, true })
        {
            var singleEditTrace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () =>
                {
                    var position = editor.PositionFromLine(65) + 37;
                    if (shrinking) editor.DeleteRange(position, 1);
                    else editor.InsertText(position, "visible");
                });
                var firstResult = singleEditTrace.Drain();
                var first = CountLayouts(firstResult);
                Check(firstResult.Dropped == 0 && first.Rebuilds == 0 && first.Previews <= 1 &&
                    ((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 1 || first.Previews == 1 || first.Adoptions == 1),
                    "Growing or shrinking one completed long row must rebuild only that row's prefix.");
                await WaitForFullWidthAsync(log, "background/retained-" + (shrinking ? "delete" : "insert"),
                    editor, singleEditTrace, first.Adoptions, 1);
                for (var line = 64; line < 67; line++)
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "A single-row edit must preserve exact geometry on edited and unchanged rows.");
            }
            finally { singleEditTrace.Stop(); }
        }
        log.AppendLine("PASS: offscreen edits/restyles reuse completed layouts; growing and shrinking a visible row replace only its own layout.");

        foreach (var style in new[] { 1, 0 })
        {
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () =>
                {
                    var start = editor.PositionFromLine(65);
                    editor.StartStyling(start, 0);
                    editor.SetStyling(editor.GetLineEndPosition(65) - start, style);
                });
                var firstResult = trace.Drain();
                var first = CountLayouts(firstResult);
                Check(firstResult.Dropped == 0 && first.Rebuilds == 0 && first.Previews <= 1 &&
                    ((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 1 || first.Previews == 1 || first.Adoptions == 1),
                    "Restyling a completed uniform long row must re-enter background layout without rebuilding other rows.");
                await WaitForFullWidthAsync(log, "background/retained-style-" + style, editor, trace, first.Adoptions, 1);
                for (var line = 64; line < 67; line++)
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Restyled completed rows must remain byte-exact.");
            }
            finally { trace.Stop(); }
        }
        foreach (var insert in new[] { true, false })
        {
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () =>
                {
                    if (insert) editor.InsertText(0, "\n");
                    else editor.DeleteRange(0, 1);
                });
                var top = insert ? 65 : 64;
                var firstResult = trace.Drain();
                var first = CountLayouts(firstResult);
                Check(editor.FirstVisibleLine == top && firstResult.Dropped == 0 &&
                    first.Rebuilds <= 1 && first.Previews <= 3 &&
                    ((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) >= 3 || first.Previews == 3 || first.Adoptions == 3),
                    "An above-viewport line shift must background-layout the three changed long rows, with at most one newly exposed short-row rebuild.");
                await WaitForFullWidthAsync(log, "background/shift-" + (insert ? "insert" : "delete"),
                    editor, trace, first.Adoptions, 3);
                for (var line = top; line < top + 3; line++)
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Shifted visible long rows must match exact geometry.");
            }
            finally { trace.Stop(); }
        }
        log.AppendLine("PASS: completed-row restyles and above-viewport line shifts re-enter background layout without synchronous long-row rebuilds.");

        var artificialWidth = checked((int)Math.Ceiling(1_000_000 *
            DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel));
        await ColdAsync();
        var contentWidthTrace = EditorUiTrace.Start();
        try
        {
            await AfterPaintAsync(editor, () =>
            {
                editor.ScrollWidth = artificialWidth;
                editor.DeleteRange(editor.PositionFromLine(65) + 37, 3);
            });
            await Task.Delay(120); // Exercise the 50ms content-widen timer with workers paused.
            Check(editor.ScrollWidth >= artificialWidth &&
                (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) > 0 &&
                NativeMethods.LeadingPaintState(editor.DirectPointer, 65) != 0,
                "Pending content layouts must preserve the published horizontal extent instead of shrinking to a prefix.");
            NativeMethods.PauseWorkers(0);
            await WaitForFullWidthAsync(log, "background/content-width", editor, contentWidthTrace, expectedAdoptions: 3);
            Check(editor.ScrollWidth < artificialWidth,
                "The content-widen timer must publish the exact narrower extent after background completion.");
            var publishedWidth = editor.ScrollWidth;
            uint exactWidth = 0;
            for (var line = 64; line < 67; line++)
            {
                Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                    "The post-delete background coordinates must match the complete layout.");
                Check(NativeMethods.ReferenceLineWidth(editor.DirectPointer, line, out var referenceWidth) == 0,
                    "The independent synchronous width reference must complete successfully.");
                exactWidth = Math.Max(exactWidth, referenceWidth);
            }
            log.AppendLine($"CONTENT-WIDTH published={publishedWidth} reference={exactWidth} artificial={artificialWidth}");
            Check(publishedWidth == exactWidth,
                $"The published content extent must match the longest exact visible row: published={publishedWidth}, reference={exactWidth}.");
        }
        finally { NativeMethods.PauseWorkers(0); contentWidthTrace.Stop(); }
        log.AppendLine("PASS: content width retains its established extent while pending and shrinks only after complete geometry arrives.");

        await ColdAsync();
        var deepZoomTrace = EditorUiTrace.Start();
        try
        {
            await AfterPaintAsync(editor, () =>
            {
                editor.XOffset = 100_000;
                editor.Zoom++;
            });
            await Task.Delay(100); // Include the deferred metrics-widen tick.
            Check(editor.XOffset == 100_000,
                "A metrics refresh must preserve a deep horizontal viewport while complete widths are pending.");
            var zoomResult = deepZoomTrace.Drain();
            Check(!Enumerable.Range(0, zoomResult.Words.Length / EditorUiTrace.RecordWords)
                    .Any(i => zoomResult.Words[i * EditorUiTrace.RecordWords] == 21),
                "Keeping the metrics viewport must not synchronously promote all long rows.");
            NativeMethods.PauseWorkers(0);
            await WaitForFullWidthAsync(log, "background/deep-zoom", editor, deepZoomTrace, expectedAdoptions: 3);
            Check(editor.XOffset == 100_000, "A zoom-in must retain the deep viewport after exact widths arrive.");
        }
        finally { NativeMethods.PauseWorkers(0); deepZoomTrace.Stop(); }

        await ColdAsync();
        var displayTrace = EditorUiTrace.Start();
        var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
        var desiredLeadingOffset = 300_000 / scale;
        try
        {
            await AfterPaintAsync(editor, () =>
            {
                view.SetDisplayViewport(64, desiredLeadingOffset, 0);
                editor.Zoom = -5;
            });
            Check(Math.Abs(view.DisplayHorizontalOffset - desiredLeadingOffset) <= 1 / scale,
                "A pending diff-style viewport must retain its logical leading offset through a metrics change.");
            NativeMethods.PauseWorkers(0);
            await WaitForFullWidthAsync(log, "background/display-metrics", editor, displayTrace, expectedAdoptions: 3);
            var clampWatch = Stopwatch.StartNew();
            while (editor.XOffset >= 300_000 && clampWatch.Elapsed < TimeSpan.FromSeconds(2))
                await Task.Delay(20);
            Check(editor.XOffset < 300_000 && Math.Abs(view.DisplayHorizontalOffset - desiredLeadingOffset) <= 1 / scale,
                "Exact narrower widths may clamp physical pixels without replacing the retained diff viewport intent.");
        }
        finally { NativeMethods.PauseWorkers(0); displayTrace.Stop(); }

        await ColdAsync();
        var hiddenTrace = EditorUiTrace.Start();
        try
        {
            editor.Zoom++;
            core.Visibility = Visibility.Collapsed;
            _ = hiddenTrace.Drain();
            await Task.Delay(150);
            Check(CountLayouts(hiddenTrace.Drain()).Rebuilds == 0,
                "A hidden control must not synchronously measure discarded long layouts from width/layout timer ticks.");
            await WaitForWorkersAsync();
        }
        finally { NativeMethods.PauseWorkers(0); hiddenTrace.Stop(); }
        await AfterPaintAsync(editor, () => core.Visibility = Visibility.Visible);
        await EnsureWindowVisibleAsync(view);
        var shownTrace = EditorUiTrace.Start();
        try { await WaitForFullWidthAsync(log, "background/shown-metrics", editor, shownTrace); }
        finally { shownTrace.Stop(); }
        log.AppendLine("PASS: diff viewport metrics retain logical horizontal intent and hidden timers defer complete layout until shown.");

        await ColdAsync();
        try
        {
            await AfterPaintAsync(editor, () => editor.SetSelection(2, editor.Length - 2));
            for (var line = 64; line < 67; line++)
                Check(NativeMethods.LeadingPaintState(editor.DirectPointer, line) == 3,
                    "Covered prefixes must remain drawable under a stream selection instead of becoming blank or synchronous full layouts.");
            await AfterPaintAsync(editor, () =>
            {
                editor.SetSelection(0, 0);
                editor.XOffset = 0;
                editor.IndicatorCurrent = testIndicator;
                editor.IndicatorValue = 1;
                editor.IndicatorFillRange(2, 3);
                view.SetVerticalViewport(64, 1);
            });
            Check(editor.IndicatorValueAt(testIndicator, 2) == 1,
                "The unrelated row must still carry its indicator after paint.");
            for (var line = 64; line < 67; line++)
                Check(NativeMethods.LeadingPaintState(editor.DirectPointer, line) == 3,
                    "An indicator on an unrelated physical line must not blank covered prefixes.");
            editor.IndicatorCurrent = testIndicator;
            editor.IndicatorClearRange(0, editor.Length);
            await AfterPaintAsync(editor, () =>
            {
                editor.SetSelection(2, editor.Length - 2);
            });
            await SettleAsync();
            var stablePanChecked = false;
            for (var attempt = 0; attempt < 3 && !stablePanChecked; attempt++)
            {
                // Start this specific pan from fresh paused prefixes, so an
                // earlier synchronous promotion cannot satisfy its preflight.
                NativeMethods.PauseWorkers(0);
                await WaitForWorkersAsync();
                await ColdAsync();
                await EnsureWindowVisibleAsync(view);
                if (editor.XOffset != 0)
                    await AfterPaintAsync(editor, () => editor.XOffset = 0);
                await SettleAsync();
                for (var line = 64; line < 67; line++)
                {
                    var state = NativeMethods.LeadingPaintState(editor.DirectPointer, line);
                    Check(state == 3, "The shallow-pan regression must begin with covered pending prefixes.");
                }
                var beforePanGeneration = NativeMethods.ActivityState(editor.DirectPointer) >> 32;
                var panTrace = EditorUiTrace.Start();
                EditorUiTrace.Result panResult;
                try { await AfterPaintAsync(editor, () => editor.XOffset = 200); }
                finally { panResult = panTrace.Stop(); }
                Check(editor.XOffset == 200, "The shallow-pan regression must reach its requested offset.");
                var afterPanGeneration = NativeMethods.ActivityState(editor.DirectPointer) >> 32;
                log.AppendLine($"SHALLOW attempt={attempt} generation={beforePanGeneration}/{afterPanGeneration} x={editor.XOffset} host={view.XamlRoot?.IsHostVisible}");
                if (beforePanGeneration != afterPanGeneration) continue;
                Check(panResult.Dropped == 0 && CountLayouts(panResult).Rebuilds == 0 &&
                    !Enumerable.Range(0, panResult.Words.Length / EditorUiTrace.RecordWords)
                        .Any(i => panResult.Words[i * EditorUiTrace.RecordWords] == 21),
                    "A same-generation shallow pan must not synchronously complete a long row.");
                for (var line = 64; line < 67; line++)
                {
                    var state = NativeMethods.LeadingPaintState(editor.DirectPointer, line);
                    Check(state == 3,
                        $"A same-generation covered stream-selection prefix must remain drawable and pending: line={line}, state={state}.");
                }
                stablePanChecked = true;
            }
            Check(stablePanChecked, "A stable same-generation shallow pan was not verified in three attempts.");
            editor.SetSelection(0, 0);
        }
        finally { NativeMethods.PauseWorkers(0); }
        await WaitForWorkersAsync();
        log.AppendLine("PASS: covered long-line prefixes stay drawable with stream selection and unrelated indicators.");

        var previousCaretStyle = editor.CaretStyle;
        try
        {
            foreach (var blockAtLineBoundary in new[] { false, true })
            {
                editor.CaretStyle = blockAtLineBoundary ? CaretStyle.Block : CaretStyle.Line;
                await ColdAsync();
                var trace = EditorUiTrace.Start();
                try
                {
                    var caretScale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
                    // These rows use checked-monospace Consolas. A short font
                    // measurement positions byte 4096 near the viewport centre
                    // without querying/promoting a pending document layout.
                    var pan = Math.Max(2000, editor.TextWidth(0, new string('x', 64)) * 64 -
                        (int)Math.Ceiling(core.ActualWidth * caretScale / 2));
                    await AfterPaintAsync(editor, () =>
                    {
                        if (blockAtLineBoundary)
                        {
                            var boundary = editor.PositionFromLine(65);
                            editor.SetSelection(boundary, boundary - 1);
                            editor.AddSelection(0, 0);
                        }
                        else
                        {
                            var first = editor.PositionFromLine(64) + 4096;
                            var second = editor.PositionFromLine(65) + 4096;
                            editor.SetSelection(first, first);
                            editor.AddSelection(second, second);
                        }
                        Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 3 &&
                            NativeMethods.LeadingPaintState(editor.DirectPointer, 65) == 3,
                            "Adding selections must leave both snapshots pending before the regression pan.");
                        editor.XOffset = pan;
                    });
                    var firstResult = trace.Drain();
                    var foregroundCompletions = Enumerable.Range(0, firstResult.Words.Length / EditorUiTrace.RecordWords)
                        .Count(i => firstResult.Words[i * EditorUiTrace.RecordWords] == 21);
                    var firstState = NativeMethods.LeadingPaintState(editor.DirectPointer, 64);
                    var secondState = NativeMethods.LeadingPaintState(editor.DirectPointer, 65);
                    var deferredState = NativeMethods.LeadingPaintState(editor.DirectPointer, 66);
                    log.AppendLine($"MULTI-CARET boundaryBlock={blockAtLineBoundary} foreground={foregroundCompletions} rebuilds={CountLayouts(firstResult).Rebuilds} states={firstState}/{secondState}/{deferredState}");
                    Check(firstResult.Dropped == 0 && foregroundCompletions == 2 && CountLayouts(firstResult).Rebuilds == 2 &&
                        firstState == 0 && secondState == 0 && deferredState == 7,
                        "Every primary/additional/shifted caret row must be exact while the non-caret row remains deferred.");
                    if (!blockAtLineBoundary)
                    {
                        for (var line = 64; line < 66; line++)
                        {
                            var x = editor.PointXFromPosition(editor.PositionFromLine(line) + 4096);
                            Check(x >= 0 && x < core.ActualWidth * caretScale,
                                "The multiple-caret regression must place both carets inside the horizontal viewport.");
                        }
                    }
                    log.AppendLine($"MULTI-CARET boundaryBlock={blockAtLineBoundary} foreground={foregroundCompletions} exactRows=2 deferredRows=1");
                    editor.SetSelection(0, 0);
                    NativeMethods.PauseWorkers(0);
                    await WaitForFullWidthAsync(log, "background/multiple-carets-" + blockAtLineBoundary,
                        editor, trace, CountLayouts(firstResult).Adoptions, 1);
                    for (var line = 64; line < 67; line++)
                        Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                            "Caret and non-caret rows must retain exact byte coordinates after completion.");
                }
                finally { NativeMethods.PauseWorkers(0); trace.Stop(); editor.SetSelection(0, 0); }
                await WaitForWorkersAsync();
            }
        }
        finally { NativeMethods.PauseWorkers(0); editor.CaretStyle = previousCaretStyle; }
        log.AppendLine("PASS: primary, additional and line-boundary block caret rows finish exact geometry while non-caret rows stay asynchronous.");

        foreach (var styleChange in new[] { false, true })
        {
            await ColdAsync();
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () =>
                {
                    editor.ScrollWidth = 1_000_000;
                    editor.XOffset = 200_000;
                });
                Check((NativeMethods.LeadingPaintState(editor.DirectPointer, 65) & 4) != 0,
                    "The offscreen cancellation regression must start with a deferred visible row.");
                await AfterPaintAsync(editor, () =>
                {
                    var offscreen = editor.PositionFromLine(100);
                    if (styleChange)
                    {
                        editor.StartStyling(offscreen, 0);
                        editor.SetStyling(3, editor.GetStyleAt(offscreen) == 1 ? 2 : 1);
                    }
                    else editor.InsertText(offscreen, "offscreen");
                });
                Check((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) >= 3,
                    "Offscreen changes must repaint and restart visible layouts without another scroll.");
                NativeMethods.PauseWorkers(0);
                await WaitForFullWidthAsync(log, "background/offscreen-" + (styleChange ? "style" : "edit"), editor, trace,
                    expectedAdoptions: 3);
                for (var line = 64; line < 67; line++)
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Restarted deferred rows must match exact geometry after an offscreen change.");
            }
            finally { NativeMethods.PauseWorkers(0); trace.Stop(); }
        }
        log.AppendLine("PASS: offscreen text/style changes repair deferred visible rows without a user scroll.");

        await ColdAsync();
        try
        {
            await AfterPaintAsync(editor, () => editor.XOffset = 200_000);
            Check((NativeMethods.LeadingPaintState(editor.DirectPointer, 65) & 4) != 0,
                "The cache-level regression must start with deferred pixels.");
            await AfterPaintAsync(editor, () => editor.LayoutCache = LineCache.None);
            Check((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 &&
                NativeMethods.LeadingPaintState(editor.DirectPointer, 65) == 0,
                "Changing cache policy must repaint rows whose pending geometry was discarded.");
        }
        finally { NativeMethods.PauseWorkers(0); editor.LayoutCache = LineCache.Page; }
        await WaitForWorkersAsync();
        log.AppendLine("PASS: cache-level changes repair deferred pixels and release background workers.");

        foreach (var eol in new[] { EndOfLine.Lf, EndOfLine.CrLf })
        {
            await VerifyAsync("eol-" + eol, () => editor.ConvertEOLs(eol));
            await AfterPaintAsync(editor, () => editor.ViewEOL = true);
            for (var line = 64; line < 67; line++)
                Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                    "Invalidating an adopted LF/CRLF layout must retain sufficient numeric capacity for its line ending.");
            await AfterPaintAsync(editor, () => editor.ViewEOL = false);
        }
        log.AppendLine("PASS: adopted LF/CRLF layouts survive line-ending display and repeated hard invalidation.");

        var previousHeight = core.Height;
        var previousPhases = editor.PhasesDraw;
        var previousBuffered = editor.BufferedDraw;
        await AfterPaintAsync(editor, () =>
        {
            editor.PhasesDraw = PhasesDraw.Multiple;
            editor.BufferedDraw = false;
        });
        await ColdAsync(65);
        await AfterPaintAsync(editor, () =>
        {
            // ColdAsync changes zoom. Size the clip from the resulting metrics,
            // then force a paint even if rounded line height stayed unchanged.
            core.Height = editor.TextHeight(0) / DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
            core.UpdateLayout();
            editor.XOffset = 1;
            editor.XOffset = 0;
        });
        Check((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 1 &&
            NativeMethods.LeadingPaintState(editor.DirectPointer, 65) == 3,
            "The multiple-phase regression requires exactly one covered pending physical row.");
        var phasesTrace = EditorUiTrace.Start();
        try
        {
            await AfterPaintAsync(editor, () =>
            {
                editor.XOffset = 200_000;
            });
            var phases = phasesTrace.Drain();
            var deferredState = NativeMethods.LeadingPaintState(editor.DirectPointer, 65);
            var indexBuilds = Enumerable.Range(0, phases.Words.Length / EditorUiTrace.RecordWords)
                .Count(i => phases.Words[i * EditorUiTrace.RecordWords] == 12);
            log.AppendLine($"MULTIPHASE state={deferredState} paintIndexes={indexBuilds} rows={editor.LinesOnScreen}");
            Check(deferredState == 7 && indexBuilds == 0,
                "Every phase of a deferred single-row repaint must avoid constructing a paint index from raw positions.");
            NativeMethods.PauseWorkers(0);
            await WaitForFullWidthAsync(log, "background/multiple-phases", editor, phasesTrace, expectedAdoptions: 1);
            Check(NativeMethods.CompareGeometry(editor.DirectPointer, 65) == 0,
                "Multiple-phase completion must retain exact coordinates.");
        }
        finally
        {
            NativeMethods.PauseWorkers(0);
            phasesTrace.Stop();
            editor.PhasesDraw = previousPhases;
            editor.BufferedDraw = previousBuffered;
        }
        await AfterPaintAsync(editor, () =>
        {
            core.Height = previousHeight;
            editor.AnnotationSetText(65, "first annotation\nsecond annotation");
            editor.AnnotationVisible = AnnotationVisible.Standard;
        });
        await ColdAsync();
        try
        {
            await AfterPaintAsync(editor, () => editor.XOffset = 200_000);
            Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 65) == 7,
                "Annotation sublines must preserve their document row's deferred geometry state.");
        }
        finally { NativeMethods.PauseWorkers(0); }
        await WaitForWorkersAsync();
        editor.AnnotationClearAll();
        log.AppendLine("PASS: deferred single-row multiple-phase paints and annotation sublines avoid uncomputed geometry.");

        foreach (var foldCaption in new[] { false, true })
        {
            await ColdAsync();
            try
            {
                await AfterPaintAsync(editor, () =>
                {
                    editor.ScrollWidth = 1;
                    var suffix = new string('W', 4096);
                    if (foldCaption)
                    {
                        editor.SetFoldLevel(65, FoldLevel.Base | FoldLevel.HeaderFlag);
                        editor.SetFoldLevel(66, (FoldLevel)((int)FoldLevel.Base + 1));
                        editor.FoldDisplayTextStyle = FoldDisplayTextStyle.Standard;
                        editor.ToggleFoldShowText(65, suffix);
                    }
                    else
                    {
                        editor.EOLAnnotationSetText(65, suffix);
                        editor.EOLAnnotationVisible = EOLAnnotationVisible.Standard;
                    }
                    view.SetVerticalViewport(64, 1);
                });
                Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 65) == 0 &&
                    NativeMethods.CompareGeometry(editor.DirectPointer, 65) == 0,
                    "A trailing caption added to a pending long row must use the exact line end.");
                var endX = editor.PointXFromPosition(editor.GetLineEndPosition(65));
                Check(editor.ScrollWidth > endX + 100,
                    "The horizontal extent must include trailing EOL annotation/fold caption text at the real line end.");
            }
            finally
            {
                NativeMethods.PauseWorkers(0);
                if (foldCaption)
                {
                    editor.FoldLine(65, FoldAction.Expand);
                    editor.FoldDisplayTextStyle = FoldDisplayTextStyle.Hidden;
                    editor.SetFoldLevel(65, FoldLevel.Base);
                    editor.SetFoldLevel(66, FoldLevel.Base);
                }
                else
                {
                    editor.EOLAnnotationClearAll();
                    editor.EOLAnnotationVisible = EOLAnnotationVisible.Hidden;
                }
            }
            await WaitForWorkersAsync();
        }
        log.AppendLine("PASS: EOL annotations and fold captions added to pending long rows retain the real trailing extent.");

        await VerifyAsync("representation", () => editor.SetRepresentation("é", "[accent]"));
        editor.ClearRepresentation("é");
        await ColdAsync();
        var wrapTrace = EditorUiTrace.Start();
        try
        {
            void CheckNoUnwrappedJobs()
            {
                Check(editor.WrapMode == Wrap.Word && Enumerable.Range(64, 3)
                    .All(line => NativeMethods.LeadingPaintState(editor.DirectPointer, line) == 0),
                    "Enabling wrap must cancel unwrapped jobs immediately and keep them cancelled while repairs run.");
            }
            await AfterPaintAsync(editor, () =>
            {
                core.TextWrapping = TextWrapping.Wrap;
                CheckNoUnwrappedJobs();
            });
            NativeMethods.PauseWorkers(0);
            await WaitForWorkersAsync();
            var repairWatch = Stopwatch.StartNew();
            const ulong repairFlags = 32 | 256;
            while (((NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0 ||
                (NativeMethods.ActivityState(editor.DirectPointer) & repairFlags) != 0) &&
                repairWatch.Elapsed < TimeSpan.FromSeconds(2))
            {
                CheckNoUnwrappedJobs();
                await Task.Delay(20);
            }
            CheckNoUnwrappedJobs();
            var result = wrapTrace.Drain();
            Check(result.Dropped == 0 && (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 &&
                (NativeMethods.ActivityState(editor.DirectPointer) & repairFlags) == 0 &&
                !Enumerable.Range(0, result.Words.Length / EditorUiTrace.RecordWords)
                    .Any(i => result.Words[i * EditorUiTrace.RecordWords] is 4 or 16),
                $"Wrap transition must finish queued repairs without restarting leading previews/jobs: activity={NativeMethods.ActivityState(editor.DirectPointer)}.");
        }
        finally { NativeMethods.PauseWorkers(0); wrapTrace.Stop(); }
        await AfterPaintAsync(editor, () => core.TextWrapping = TextWrapping.NoWrap);
        await ColdAsync();
        core.Visibility = Visibility.Collapsed;
        NativeMethods.PauseWorkers(0);
        await SettleAsync();
        await WaitForWorkersAsync();
        await AfterPaintAsync(editor, () => core.Visibility = Visibility.Visible);
        await ColdAsync();
        Window.Current.Content = null;
        NativeMethods.PauseWorkers(0);
        await SettleAsync();
        await WaitForWorkersAsync();
        var unloadedTrace = EditorUiTrace.Start();
        try
        {
            editor.ViewEOL = true;
            editor.Zoom++;
            _ = unloadedTrace.Drain();
            await Task.Delay(150);
            Check(CountLayouts(unloadedTrace.Drain()).Rebuilds == 0 &&
                (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0,
                "Font changes on an unloaded control must neither measure nor repopulate its released layouts.");
        }
        finally { editor.ViewEOL = false; unloadedTrace.Stop(); }
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await ColdAsync();
        const string replacement = "replacement é Ω";
        await AfterPaintAsync(editor, () => core.SetText(replacement));
        NativeMethods.PauseWorkers(0);
        await WaitForWorkersAsync();
        Check(core.GetText() == replacement && (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0,
            "Document replacement should cancel old line jobs.");

        core.SetText(geometryText);
        await ColdAsync();
        Window.Current.Content = null;
        core.Dispose();
        NativeMethods.PauseWorkers(0);
        await SettleAsync();
        await WaitForWorkersAsync();
        log.AppendLine("PASS: wrap, hide/show, detach/reattach, document replacement and disposal cancel pending layouts without waiting on the UI.");
    }

    private static void CheckExactGeometryAfterPreview(StringBuilder log, Editor editor)
    {
        Check(NativeMethods.LeadingPaintState(editor.DirectPointer, 446) == 3,
            "The exact-query regression requires a covered pending preview with workers paused.");
        var end = editor.GetLineEndPosition(446);
        var trace = EditorUiTrace.Start();
        EditorUiTrace.Result result;
        int promotedX;
        try { promotedX = editor.PointXFromPosition(end); }
        finally { result = trace.Stop(); }
        var promotion = CountLayouts(result);
        var foregroundCompletions = Enumerable.Range(0, result.Words.Length / EditorUiTrace.RecordWords)
            .Count(i => result.Words[i * EditorUiTrace.RecordWords] == 21);
        Check(result.Dropped == 0 && promotion.Rebuilds == 1 && foregroundCompletions == 1 &&
            NativeMethods.LeadingPaintState(editor.DirectPointer, 446) == 0 && promotedX > 100_000,
            "A line-end query should finish the pending long line instead of reading synthetic preview geometry.");
        var previousCache = editor.LayoutCache;
        try
        {
            editor.LayoutCache = LineCache.None;
            Check(editor.PointXFromPosition(end) == promotedX,
                "Promoted geometry should match the original exact layout path.");
        }
        finally { editor.LayoutCache = previousCache; }
        log.AppendLine("PASS: exact line-end geometry promotes a pending leading layout and matches the full-layout path.");
    }

    private static async Task<LayoutCounts> MeasureAsync(StringBuilder log, string name, string phase, Editor editor,
        int count, Action<int> step, EditorUiTrace activeTrace = null, Func<int, bool> acceptsPaint = null,
        CorrectPaintLatch correctPaint = null, Func<int, long> correctTop = null)
    {
        var times = new double[count];
        var samples = new SampleTiming[count];
        var trace = activeTrace ?? EditorUiTrace.Start();
        EditorUiTrace.Result result;
        try
        {
            for (var i = 0; i < times.Length; i++)
            {
                var index = i;
                using var samplePaint = correctTop == null ? null : new CorrectPaintLatch(editor, correctTop(index), checked((int)editor.LinesOnScreen));
                var paintLatch = correctPaint ?? samplePaint;
                Action<long> actionBeginning = paintLatch == null ? null : paintLatch.Begin;
                var timing = new PaintTiming();
                var gc0 = GC.CollectionCount(0);
                var gc1 = GC.CollectionCount(1);
                var gc2 = GC.CollectionCount(2);
                var pause = GC.GetTotalPauseDuration();
                var start = Stopwatch.GetTimestamp();
                await AfterPaintAsync(editor, () => step(index), TimeSpan.FromSeconds(30), timing,
                    acceptsPaint == null ? null : () => acceptsPaint(index), actionBeginning);
                var resumed = Stopwatch.GetTimestamp();
                times[i] = (resumed - start) * 1000.0 / Stopwatch.Frequency;
                samples[i] = new SampleTiming(i, timing, resumed,
                    GC.CollectionCount(0) - gc0, GC.CollectionCount(1) - gc1, GC.CollectionCount(2) - gc2,
                    (GC.GetTotalPauseDuration() - pause).TotalMilliseconds, editor.XOffset, editor.FirstVisibleLine);
                await SettleAsync();
                if (samplePaint != null)
                    log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"CORRECT-SAMPLE {name}/{phase} i={i} rows={samplePaint.PaintedRows}/{samplePaint.Rows} requestQpc={samplePaint.RequestQpc} firstTextQpc={samplePaint.FirstTextQpc} allFirstTextQpc={samplePaint.AllReadyQpc} latestTextQpc={samplePaint.LatestTextQpc} allAfterRequestMs={(samplePaint.AllReadyQpc == 0 ? double.NaN : (samplePaint.AllReadyQpc - (ulong)samplePaint.RequestQpc) * 1000.0 / Stopwatch.Frequency):F3}"));
            }
        }
        finally { result = activeTrace == null ? trace.Stop() : trace.Drain(); }
        Check(result.Dropped == 0, $"Fixture {name}/{phase} lost trace scopes.");
        var attribution = new TraceAttribution(log, name + "/" + phase);
        attribution.Add(result);
        attribution.Write();
        foreach (var sample in samples) WriteSampleTiming(log, name + "/" + phase, sample, result);
        var layouts = CountLayouts(result);
        Array.Sort(times);
        var p95 = times[(int)Math.Ceiling(count * 0.95) - 1];
        var p99 = times[(int)Math.Ceiling(count * 0.99) - 1];
        log.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"LONG-LINE {name}/{phase} samples={count} p95Ms={p95:F3} p99Ms={p99:F3} rebuilds={layouts.Rebuilds} previews={layouts.Previews} adoptions={layouts.Adoptions}"));
        return layouts with { RequestQpc = samples[0].Paint.BeforeActionQpc };
    }

    private sealed record SampleTiming(int Index, PaintTiming Paint, long ResumedQpc,
        int Gen0, int Gen1, int Gen2, double GcPauseMs, int X, long Top);

    private static void WriteSampleTiming(StringBuilder log, string name, SampleTiming sample, EditorUiTrace.Result result)
    {
        ulong updateStart = 0, updateEnd = 0;
        var matches = 0;
        var windowUpdates = new List<(long Begin, long End)>();
        for (var offset = 0; offset < result.Words.Length; offset += EditorUiTrace.RecordWords)
        {
            var words = result.Words;
            if (words[offset] == 2 && words[offset + 5] >= (ulong)sample.Paint.BeforeActionQpc &&
                words[offset + 4] <= (ulong)sample.ResumedQpc)
                windowUpdates.Add((Math.Max((long)words[offset + 4], sample.Paint.BeforeActionQpc),
                    Math.Min((long)words[offset + 5], sample.ResumedQpc)));
            if (words[offset] == 2 && words[offset + 4] <= (ulong)sample.Paint.PaintedQpc &&
                words[offset + 5] >= (ulong)sample.Paint.PaintedQpc)
            {
                updateStart = words[offset + 4];
                updateEnd = words[offset + 5];
                matches++;
            }
        }
        var timing = sample.Paint;
        long updateWindowTicks = 0, lastEnd = long.MinValue;
        foreach (var update in windowUpdates.OrderBy(item => item.Begin))
        {
            // A preflight update can return before emitting Painted. Count all
            // updates in the request window, merging any nested intervals.
            if (update.End > lastEnd)
                updateWindowTicks += update.End - Math.Max(update.Begin, lastEnd);
            lastEnd = Math.Max(lastEnd, update.End);
        }
        var updatesWindowMs = updateWindowTicks * 1000.0 / Stopwatch.Frequency;
        var outsideUpdatesMs = (sample.ResumedQpc - timing.BeforeActionQpc) * 1000.0 / Stopwatch.Frequency - updatesWindowMs;
        // Painted is inside UpdatesNeeded. These overlapping absolute stamps
        // are retained so consumers never add its nested time a second time.
        var stepMs = (timing.AfterActionQpc - timing.BeforeActionQpc) * 1000.0 / Stopwatch.Frequency;
        var preUpdateMs = matches == 1 ? ((long)updateStart - timing.AfterActionQpc) * 1000.0 / Stopwatch.Frequency : double.NaN;
        var nativeMs = matches == 1 ? (updateEnd - updateStart) * 1000.0 / Stopwatch.Frequency : double.NaN;
        var postUpdateMs = matches == 1 ? (sample.ResumedQpc - (long)updateEnd) * 1000.0 / Stopwatch.Frequency : double.NaN;
        log.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"SAMPLE {name} i={sample.Index} actionBeginQpc={timing.BeforeActionQpc} actionEndQpc={timing.AfterActionQpc} paintedQpc={timing.PaintedQpc} waitResumedQpc={timing.WaitResumedQpc} resumedQpc={sample.ResumedQpc} updateBeginQpc={updateStart} updateEndQpc={updateEnd} matchedUpdates={matches} updatesInWindow={windowUpdates.Count} updatesWindowMs={updatesWindowMs:F3} outsideUpdatesMs={outsideUpdatesMs:F3} rejectedPaints={timing.RejectedPaints} stepMs={stepMs:F3} prePaintUpdateMs={preUpdateMs:F3} paintedUpdateMs={nativeMs:F3} postPaintUpdateMs={postUpdateMs:F3} gc={sample.Gen0}/{sample.Gen1}/{sample.Gen2} gcPauseMs={sample.GcPauseMs:F3} x={sample.X} top={sample.Top}"));
    }

    private static void RecordMemory(StringBuilder log, Process process, string name, string phase)
    {
        process.Refresh();
        log.AppendLine($"LONG-LINE {name}/{phase} privateBytes={process.PrivateMemorySize64} workingSet={process.WorkingSet64} peakWorkingSet={process.PeakWorkingSet64}");
    }

    private static string MakeDistinctLines(int count, int byteLength)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 ;,./<>[]{}()+=_-";
        var text = new StringBuilder(count * (byteLength + 1));
        for (var line = 0; line < count; line++)
        {
            var bytes = new byte[byteLength];
            var state = unchecked((uint)(line + 1) * 2654435761U);
            for (var offset = 0; offset < bytes.Length; offset++)
            {
                if (offset % 4096 == 0 && offset + 1 < bytes.Length)
                {
                    bytes[offset++] = 0xc3;
                    bytes[offset] = 0xa9;
                    continue;
                }
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                bytes[offset] = (byte)alphabet[(int)(state % (uint)alphabet.Length)];
            }
            text.Append(Encoding.UTF8.GetString(bytes)).Append('\n');
        }
        return text.ToString();
    }

    private static unsafe void RunMeasurementBenchmark(StringBuilder log, Editor editor)
    {
        ulong? expectedChecksum = null;
        var cases = new (uint Workers, uint Reuse)[] { (1, 0), (2, 0), (4, 0), (1, 1), (2, 1), (4, 1) };
        for (var trial = 0; trial < 3; trial++)
        for (var index = 0; index < cases.Length; index++)
        {
            var (workers, reuse) = cases[(index + trial * 2) % cases.Length];
            var result = new ulong[4];
            fixed (ulong* words = result)
                Check(NativeMethods.MeasureBenchmark(editor.DirectPointer, 446, workers, reuse, words) == 0, "Measurement benchmark failed.");
            expectedChecksum ??= result[3];
            Check(result[3] == expectedChecksum, "Parallel or reused typography changed measurement geometry.");
            log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"DWRITE-BENCH trial={trial} workers={workers} reuseTypography={reuse} repeats=3 wallMs={result[0] * 1000.0 / Stopwatch.Frequency:F3} cpuMs={result[1] / 10000.0:F3} cycles={result[2]} checksum={result[3]}"));
        }
    }


    private sealed class TraceAttribution(StringBuilder log, string name)
    {
        private readonly Dictionary<ulong, List<double>> _times = new();
        private readonly Dictionary<ulong, double> _cpu = new();

        internal void Add(EditorUiTrace.Result result)
        {
            WriteRawTrace(name, result);
            for (var i = 0; i < result.Words.Length; i += EditorUiTrace.RecordWords)
            {
                var words = result.Words;
                var phase = words[i];
                var wall = (words[i + 5] - words[i + 4]) * 1000.0 / Stopwatch.Frequency;
                var cpu = (words[i + 7] - words[i + 6]) / 10000.0;
                if (!_times.TryGetValue(phase, out var times)) _times.Add(phase, times = new());
                times.Add(wall);
                _cpu[phase] = _cpu.GetValueOrDefault(phase) + cpu;
                if (wall > 16)
                {
                    var directChildMs = 0.0;
                    log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"SLOW {name} phase={phase} id={words[i + 1]} parent={words[i + 2]} wallMs={wall:F3} cpuMs={cpu:F3} cycles={words[i + 9] - words[i + 8]}"));
                    for (var child = 0; child < words.Length; child += EditorUiTrace.RecordWords)
                    {
                        if (words[child + 2] != words[i + 1]) continue;
                        var childWall = (words[child + 5] - words[child + 4]) * 1000.0 / Stopwatch.Frequency;
                        directChildMs += childWall;
                        var childCpu = (words[child + 7] - words[child + 6]) / 10000.0;
                        log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                            $"CHILD {name} parent={words[i + 1]} phase={words[child]} wallMs={childWall:F3} cpuMs={childCpu:F3}"));
                    }
                    log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"EXCLUSIVE {name} phase={phase} id={words[i + 1]} directChildMs={directChildMs:F3} exclusiveMs={Math.Max(0, wall - directChildMs):F3}"));
                }
            }
        }

        internal void Write()
        {
            foreach (var entry in _times.OrderBy(pair => pair.Key))
            {
                var times = entry.Value;
                times.Sort();
                var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
                var p99 = times[(int)Math.Ceiling(times.Count * 0.99) - 1];
                log.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"ATTR {name} phase={entry.Key} n={times.Count} p95Ms={p95:F3} p99Ms={p99:F3} maxMs={times[^1]:F3} totalCpuMs={_cpu[entry.Key]:F3}"));
            }
        }
    }

    private static void WriteRawTrace(string name, EditorUiTrace.Result result)
    {
        // Numeric records contain no source text. Binary chunks preserve every
        // absolute timestamp without growing the in-memory benchmark report.
        var root = Path.Combine(ApplicationData.Current.LocalFolder.Path, "long-line-trace");
        Directory.CreateDirectory(root);
        using var stream = new FileStream(Path.Combine(root, name.Replace('/', '_') + ".bin"), FileMode.Append, FileAccess.Write);
        Span<ulong> header = stackalloc ulong[] { 0x4C4C545241434532UL, (ulong)Stopwatch.Frequency,
            result.Generation, result.Dropped, (ulong)result.Words.Length };
        stream.Write(MemoryMarshal.AsBytes(header));
        stream.Write(MemoryMarshal.AsBytes(result.Words.AsSpan()));
    }

    private static async Task SettleAsync() =>
        await Window.Current.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
    internal static partial class NativeMethods
    {
        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorLayoutActivityState")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial ulong ActivityState(ulong editor);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorLeadingPaintState")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial uint LeadingPaintState(ulong editor, long line);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorLastCorrectLinePaint")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial ulong LastCorrectLinePaint(ulong editor, long line);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorLastSelectionRight")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial double LastSelectionRight(ulong editor, long line);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorSnapshotCopyProgress")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial ulong SnapshotCopyProgress(ulong editor, long line);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorSnapshotCopyChunkLimit")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial void SnapshotCopyChunkLimit(ulong editor, uint limit);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorFullLayoutStarted")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial ulong FullLayoutStarted(ulong editor, long line);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorFailFullLayouts")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial void FailFullLayouts(uint count);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorFailLayoutAdoptions")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial void FailLayoutAdoptions(ulong editor, uint count);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorFailBackgroundStages")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial void FailBackgroundStages(ulong editor, uint stages);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorCompleteBetweenPaintPhases")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial uint CompleteBetweenPaintPhases(ulong editor, long line);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorRunLayoutTick")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial uint RunLayoutTick(ulong editor);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorMeasureBenchmark")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static unsafe partial uint MeasureBenchmark(ulong editor, long line, uint workers, uint reuseTypography, ulong* results);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorLayoutStatus")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial ulong LayoutStatus(ulong editor);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorCompareBackgroundGeometry")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial uint CompareGeometry(ulong editor, long line);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorReferenceLineWidth")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial uint ReferenceLineWidth(ulong editor, long line, out uint width);

        [LibraryImport("WinUIEditor.dll", EntryPoint = "NotepadsEditorPauseLayoutWorkers")]
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static partial void PauseWorkers(uint pause);
    }
}
