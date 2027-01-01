// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.Storage;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class LongLineScrollPerformanceTests
{
    internal static async Task RunJsonlAsync(StringBuilder log, bool traceScroll = false)
    {
        await PerformanceTestWindow.WaitForForegroundAsync(traceScroll ? "--jsonl-trace" : "--jsonl-performance");
        if (traceScroll) EditorUiTrace.Prepare();
        // Deterministic records with distinct text segments and byte lengths
        // including the canonical CR. Construct the baseline outside timing.
        using var baseline = await DocumentBaseline.CreateAsync(async stream =>
        {
            var random = new Random(123);
            int[] sizes = [32768, 65536, 16384, 32768, 65536, 131072, 32768, 16384, 262144, 1048576];
            var remaining = 300_000_000;
            for (var row = 0; remaining > 0; row++)
            {
                var length = Math.Min(remaining, sizes[row % sizes.Length]);
                var bytes = new byte[length];
                var offset = Encoding.UTF8.GetBytes($"{{\"type\":\"message.part.updated\",\"id\":{row},\"text\":\"", bytes);
                var snippet = row is >= 800 and < 1000 ? "example العربية שלום " :
                    row is >= 1000 and < 1200 ? "example text " : "工具执行结果 中文 😀 ";
                while (offset + 128 < length)
                {
                    offset += Encoding.UTF8.GetBytes(snippet, bytes.AsSpan(offset));
                    offset += Encoding.UTF8.GetBytes($"result {random.Next()} src/editor/file.cs \\n ", bytes.AsSpan(offset));
                }
                bytes.AsSpan(offset, length - 3 - offset).Fill((byte)'x');
                Encoding.UTF8.GetBytes("\"}\r", bytes.AsSpan(length - 3));
                await stream.WriteAsync(bytes).ConfigureAwait(false);
                remaining -= length;
            }
        }, Guid.NewGuid());
        await MeasureJsonlViewAsync(log, baseline, traceScroll);
        await MeasureJsonlLoaderAsync(log, baseline);
    }

    // Observe the loader's final one-byte EOF request after the last insert.
    // Unlike attaching a progress handler after LoadUtf8Async returns, this
    // cannot miss the read if the caller is descheduled. A one-byte data
    // read is overwritten by the subsequent EOF request on a successful load.
    [WinRT.GeneratedWinRTExposedType]
    private sealed partial class LoaderProbeInput(IInputStream input) : IInputStream
    {
        private long _eofRequest;
        internal long EofRequest => Interlocked.Read(ref _eofRequest);

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)
        {
            if (count == 1) Interlocked.Exchange(ref _eofRequest, Stopwatch.GetTimestamp());
            return input.ReadAsync(buffer, count, options);
        }

        public void Dispose() => input.Dispose();
    }

    // Time a second, unmounted control so stream instrumentation cannot
    // affect the end-to-end baseline load or the subsequent paint samples.
    private static async Task MeasureJsonlLoaderAsync(StringBuilder log, DocumentBaseline baseline)
    {
        using var core = new TextEditorCore { TextWrapping = TextWrapping.NoWrap };
        var editor = ((EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        using var stream = await baseline.OpenReadStreamAsync(default);
        using var input = new LoaderProbeInput(stream.AsInputStream());
        var length = checked((ulong)baseline.ByteLength);
        var start = Stopwatch.GetTimestamp();
        var operation = editor.LoadUtf8Async(input, length, false);
        var returned = Stopwatch.GetTimestamp();
        await operation;
        var end = Stopwatch.GetTimestamp();
        var read = input.EofRequest;
        Check(editor.Length == 300_000_000 && read >= start && read <= end,
            "Invalid loader probe or missing EOF request.");
        double Ms(long from, long to) => Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;
        log.AppendLine(FormattableString.Invariant($"LOAD syncMs={Ms(start, returned):F2} throughReadMs={Ms(start, read):F2} tailMs={Ms(read, end):F2} totalMs={Ms(start, end):F2}"));
    }

    private static async Task MeasureJsonlViewAsync(StringBuilder log, DocumentBaseline baseline, bool traceScroll)
    {
        var previous = Window.Current.Content;
        using var core = new TextEditorCore
        {
            Width = Math.Min(900, Window.Current.Bounds.Width),
            Height = Math.Min(540, Window.Current.Bounds.Height),
            TextWrapping = TextWrapping.NoWrap
        };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        EditorUiTrace trace = null;
        try
        {
            var host = new Grid();
            Window.Current.Content = host;
            Window.Current.Activate();
            await SettleAsync();
            await EnsureWindowVisibleAsync(host);
            var timer = Stopwatch.StartNew();
            await core.LoadBaselineAsync(baseline, preserveUndo: false);
            core.SetSyntaxLanguage(DocumentLanguages.Find("json"), "synthetic.jsonl");
            Check(editor.Length == 300_000_000, "Incomplete JSONL input.");
            log.AppendLine($"JSONL loadMs={timer.ElapsedMilliseconds} lines={editor.LineCount} bidi={editor.Bidirectional}");
            var incomplete = 0;
            // Advance by three rows, then jump to disjoint viewports. Finally
            // simulate a fast thumb drag without waiting for each repair.
            int[] targets = [0, 3, 6, 9, 100, 200, 300, 400, 500, 600, 700, 1000, 1100, 800, 900];
            const int dragSteps = 16;
            // After the return, jump to unseen CJK/emoji rows. This isolates
            // steady dragging from the transition out of a dense RTL band.
            int[] plainTargets = [48, 132, 164, 232, 264, 332, 364, 432, 464, 532, 564, 632, 664, 732, 764];
            const int roundTrip = 2 * dragSteps - 1;
            for (var index = 0; index < targets.Length + roundTrip + plainTargets.Length; index++)
            {
                var dragging = index >= targets.Length;
                var step = index - targets.Length;
                var returning = step >= dragSteps;
                var plain = step >= roundTrip;
                var top = plain ? plainTargets[step - roundTrip] : dragging ? 1200 + (returning ? 2 * dragSteps - 2 - step : step) * 32 : targets[index];
                var dense = top is 800 or 900;
                using var paint = new CorrectPaintLatch(editor, top, dense ? checked((int)editor.LinesOnScreen) : 1);
                var timing = new PaintTiming();
                var firstRows = 0;
                var firstViewportRows = 0;
                var frame = default(ShortFrame);
                if (traceScroll)
                {
                    trace = EditorUiTrace.Start();
                    frame = ShortFrame.Begin(timing);
                }
                await AfterPaintAsync(editor, () =>
                {
                    if (top == 0) host.Children.Add(core);
                    else view.SetVerticalViewport(top, 0);
                }, TimeSpan.FromSeconds(60), timing, acceptsPaint: () =>
                {
                    if (editor.FirstVisibleLine != top) return false;
                    var rows = checked((int)editor.LinesOnScreen);
                    if (rows < 1) return false;
                    if (timing.PaintedQpc == 0)
                    {
                        // The scrollbar can resize the viewport before the await resumes.
                        firstViewportRows = rows;
                        for (var line = top; line < top + rows; line++)
                            if (NativeMethods.LastCorrectLinePaint(editor.DirectPointer, line) >= (ulong)paint.RequestQpc)
                                firstRows++;
                    }
                    return true;
                }, actionBeginning: paint.Begin);
                if (trace != null)
                {
                    var complete = frame.End();
                    var result = trace.Stop();
                    trace = null;
                    Check(result.Dropped == 0, "JSONL first paint lost trace records.");
                    complete.Write(log, "JSONL", firstViewportRows, plain ? "plain" :
                        returning ? "return" : dragging ? "drag" : "jump", top, result);
                }
                await EnsureWindowVisibleAsync(view);
                Check(editor.FirstVisibleLine == top && editor.LinesOnScreen > 0,
                    $"Invalid JSONL viewport: expected {top}, got {editor.FirstVisibleLine}, rows={editor.LinesOnScreen}.");
                var firstMs = Stopwatch.GetElapsedTime(paint.RequestQpc, timing.PaintedQpc).TotalMilliseconds;
                if (dragging)
                {
                    log.AppendLine(FormattableString.Invariant($"JSONL {(plain ? "plain" : returning ? "return" : "drag")}={top} firstRows={firstRows}/{firstViewportRows} firstMs={firstMs:F1}"));
                    if (step != dragSteps - 1 && step != roundTrip - 1 && step != roundTrip + plainTargets.Length - 1) continue;
                }
                var wait = Stopwatch.StartNew();
                while (!paint.AllVisibleRowsHavePainted() && wait.Elapsed < TimeSpan.FromSeconds(30))
                    await Task.Delay(5);
                Check(editor.FirstVisibleLine == top && editor.LinesOnScreen > 0,
                    $"JSONL viewport changed during paint: expected {top}, got {editor.FirstVisibleLine}, rows={editor.LinesOnScreen}.");
                var missing = 0;
                ulong last = 0;
                var finalRows = editor.LinesOnScreen;
                for (var line = top; line < top + finalRows; line++)
                {
                    var stamp = NativeMethods.LastCorrectLinePaint(editor.DirectPointer, line);
                    if (stamp < (ulong)paint.RequestQpc) missing++;
                    last = Math.Max(last, stamp);
                }
                var allMs = missing == 0 ? Math.Max(firstMs, Stopwatch.GetElapsedTime(paint.RequestQpc, (long)last).TotalMilliseconds) : double.NaN;
                if (dense)
                {
                    Check(paint.Rows == firstViewportRows && paint.Rows == finalRows && paint.AllReadyQpc != 0,
                        "Incomplete dense JSONL paint sample or viewport resized during measurement.");
                    log.AppendLine(FormattableString.Invariant($"JSONL-DENSE top={top} firstTextMs={Stopwatch.GetElapsedTime(paint.RequestQpc, (long)paint.FirstTextQpc).TotalMilliseconds:F2} allTextMs={Stopwatch.GetElapsedTime(paint.RequestQpc, (long)paint.AllReadyQpc).TotalMilliseconds:F2}"));
                }
                log.AppendLine(FormattableString.Invariant($"JSONL top={top} firstRows={firstRows}/{firstViewportRows} firstMs={firstMs:F1} allMs={allMs:F1} missing={missing} actualTop={editor.FirstVisibleLine} finalRows={finalRows}"));
                incomplete += missing;
                if (dragging)
                {
                    await WaitForLayoutQuiescenceAsync(editor);
                    log.AppendLine($"JSONL settled={top} fullMs={Stopwatch.GetElapsedTime(paint.RequestQpc).TotalMilliseconds:F0}");
                    foreach (var row in new[] { top, top + 1 })
                        Check(NativeMethods.CompareGeometry(editor.DirectPointer, row) == 0,
                            $"JSONL row {row} differs from synchronous layout.");
                }
            }
            Check(incomplete == 0, "Some visible JSONL rows did not receive a text paint.");
            if (traceScroll)
            {
                // Jump between two unseen dense viewports while the first still has work.
                // Only count workers whose measured interval actually straddled the jump.
                trace = EditorUiTrace.Start();
                view.SetVerticalViewport(850, 0);
                await Task.Delay(230);
                using var target = new CorrectPaintLatch(editor, 950, checked((int)editor.LinesOnScreen));
                target.Begin(Stopwatch.GetTimestamp());
                view.SetVerticalViewport(950, 0);
                while (target.AllReadyQpc == 0 && Stopwatch.GetElapsedTime(target.RequestQpc) < TimeSpan.FromSeconds(30))
                    await Task.Delay(5);
                Check(target.AllReadyQpc != 0 && editor.FirstVisibleLine == 950, "Incomplete second dense viewport.");
                await WaitForLayoutQuiescenceAsync(editor);
                // The current viewport may be idle while a cancelled paragraph is
                // still in DirectWrite. Drain at the former cutoff for comparison.
                // Stop omits unfinished worker scopes without counting them as dropped.
                var atIdle = trace.Drain();
                await WaitForWorkersAsync();
                var afterIdle = trace.Stop();
                trace = null;
                Check(atIdle.Dropped == 0 && afterIdle.Dropped == 0, "Lost dense paragraph trace records.");
                var overlapping = 0;
                ulong last = 0;
                void IncludeOverlaps(ulong[] words)
                {
                    for (var i = 0; i < words.Length; i += EditorUiTrace.RecordWords)
                    {
                        if (words[i] != 35 || words[i + 4] >= (ulong)target.RequestQpc ||
                            words[i + 5] <= (ulong)target.RequestQpc) continue;
                        overlapping++;
                        last = Math.Max(last, words[i + 5]);
                    }
                }
                double TailMs() => last == 0 ? double.NaN : Stopwatch.GetElapsedTime(target.RequestQpc, (long)last).TotalMilliseconds;
                IncludeOverlaps(atIdle.Words);
                var overlapAtIdle = overlapping;
                var tailAtIdle = TailMs();
                IncludeOverlaps(afterIdle.Words);
                log.AppendLine(FormattableString.Invariant($"JSONL-SWITCH overlapping={overlapping} oldTailMs={TailMs():F2} firstTextMs={Stopwatch.GetElapsedTime(target.RequestQpc, (long)target.FirstTextQpc).TotalMilliseconds:F2} allTextMs={Stopwatch.GetElapsedTime(target.RequestQpc, (long)target.AllReadyQpc).TotalMilliseconds:F2} overlapAtIdle={overlapAtIdle} tailAtIdleMs={tailAtIdle:F2}"));
                target.Dispose();

                // Exercise restored descriptors when the background and text
                // passes are separate. Scheduling is optional, geometry isn't.
                editor.PhasesDraw = PhasesDraw.Multiple;
                editor.BufferedDraw = false;
                await SettleAsync();
                var previews = 0;
                const int turns = 12;
                for (var step = 0; step <= 2 * turns; ++step)
                {
                    var top = 1200 + Math.Min(step, 2 * turns - step) * 32;
                    if (step > turns) trace = EditorUiTrace.Start();
                    await AfterPaintAsync(editor, () => view.SetVerticalViewport(top, 0),
                        TimeSpan.FromSeconds(30), acceptsPaint: () => editor.FirstVisibleLine == top);
                    if (trace == null) continue;
                    var pass = trace.Stop();
                    trace = null;
                    Check(pass.Dropped == 0, "Lost multiple-phase paint records.");
                    for (var j = 0; j < pass.Words.Length; j += EditorUiTrace.RecordWords)
                        if (pass.Words[j] == 63) previews++;
                }
                await WaitForLayoutQuiescenceAsync(editor);
                Check(editor.FirstVisibleLine == 1200 && NativeMethods.CompareGeometry(editor.DirectPointer, 1200) == 0,
                    "Multiple-phase return differs from synchronous layout.");
                log.AppendLine($"JSONL-MULTIPLE returnFrames={turns} previews={previews}");
            }
        }
        finally
        {
            try { trace?.Stop(); }
            finally { Window.Current.Content = previous; }
        }
    }
}
