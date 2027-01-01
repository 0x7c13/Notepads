// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.Storage;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class LongLineScrollPerformanceTests
{
    internal static async Task RunShortLineAsync(StringBuilder log, bool traceScroll = false)
    {
        await PerformanceTestWindow.WaitForForegroundAsync(traceScroll ? "--short-line-trace" : "--short-line-performance");
        if (traceScroll) EditorUiTrace.Prepare();
        var previous = Window.Current.Content;
        try
        {
            var host = new Grid();
            Window.Current.Content = host;
            Window.Current.Activate();
            await SettleAsync();
            await EnsureWindowVisibleAsync(host);
            foreach (var (rows, unique) in new[] { (1000, false), (2_000_000, false), (2_000_000, true) })
            {
                var label = unique ? "SHORT-UNIQUE" : "SHORT";
                var block = new byte[150 * 1000];
                for (var i = 0; i < 1000; i++)
                {
                    var offset = i * 150;
                    var size = Encoding.UTF8.GetBytes($"event {i:D4} 工具执行 completed successfully ", block.AsSpan(offset));
                    block.AsSpan(offset + size, 149 - size).Fill((byte)'a');
                    block[offset + 149] = 13;
                }
                using var baseline = await DocumentBaseline.CreateAsync(async stream =>
                {
                    for (var i = 0; i < rows; i += 1000)
                    {
                        // The historical fixture repeats the same 1,000 texts.
                        // Tag each block in the padding for a second traversal
                        // with distinct cache keys and identical row lengths.
                        if (unique)
                        {
                            var tag = Encoding.ASCII.GetBytes(FormattableString.Invariant($"{i / 1000:D4}"));
                            for (var j = 0; j < 1000; j++) tag.CopyTo(block, j * 150 + 145);
                        }
                        await stream.WriteAsync(block).ConfigureAwait(false);
                    }
                }, Guid.NewGuid());
                using var core = new TextEditorCore
                {
                    Width = Math.Min(900, Window.Current.Bounds.Width),
                    Height = Math.Min(540, Window.Current.Bounds.Height),
                    TextWrapping = TextWrapping.NoWrap
                };
                var view = (EditorBaseControl)((Grid)core.Content).Children[0];
                var editor = view.Editor;
                editor.CaretPeriod = 0;
                var watch = Stopwatch.StartNew();
                await core.LoadBaselineAsync(baseline, preserveUndo: false);
                var load = watch.Elapsed.TotalMilliseconds;
                Check(editor.Length == rows * 150 && editor.LineCount == rows + 1, "Short-line load was incomplete.");
                await AfterPaintAsync(editor, () => host.Children.Add(core));
                await EnsureWindowVisibleAsync(view);
                var scroll = new double[32];
                var edit = new double[32];
                var input = new double[32];
                var settled = new double[32];
                var frames = new ShortFrame[96];
                const int batch = 8;
                var traces = new EditorUiTrace.Result[settled.Length / batch];
                var initial = traceScroll ? new EditorUiTrace.Result[scroll.Length / batch] : null;
                async Task ScrollAsync(double[] samples, int offset, EditorUiTrace trace, EditorUiTrace.Result[] batches)
                {
                    for (var i = 0; i < samples.Length; i++)
                    {
                        // Drain between batches, never in a timed request.
                        if (trace != null && i > 0 && i % batch == 0) batches[i / batch - 1] = trace.Drain();
                        var top = (i + 1) * (rows - 100) / samples.Length;
                        var timing = new PaintTiming();
                        var gc = ShortFrame.Begin(timing);
                        await AfterPaintAsync(editor, () => view.SetVerticalViewport(top, 0), timing: timing,
                            acceptsPaint: () => editor.FirstVisibleLine == top);
                        frames[offset + i] = gc.End();
                        samples[i] = Stopwatch.GetElapsedTime(timing.BeforeActionQpc, timing.PaintedQpc).TotalMilliseconds;
                    }
                }
                var firstTrace = traceScroll ? EditorUiTrace.Start() : null;
                try { await ScrollAsync(scroll, 0, firstTrace, initial); }
                finally { if (firstTrace != null) initial[^1] = firstTrace.Stop(); }
                var editedLine = editor.FirstVisibleLine + 1;
                var start = editor.PositionFromLine(editedLine);
                editor.SetSel(start, start);
                for (var i = 0; i < edit.Length; i++)
                {
                    var timing = new PaintTiming();
                    var gc = ShortFrame.Begin(timing);
                    // A different dirty tile can send the first paint notification.
                    await AfterPaintAsync(editor, () => editor.ReplaceSel("Q"), timing: timing,
                        acceptsPaint: () => NativeMethods.LastCorrectLinePaint(editor.DirectPointer, editedLine) >=
                            (ulong)timing.BeforeActionQpc);
                    frames[scroll.Length + i] = gc.End();
                    input[i] = Stopwatch.GetElapsedTime(timing.BeforeActionQpc, timing.AfterActionQpc).TotalMilliseconds;
                    edit[i] = Stopwatch.GetElapsedTime(timing.BeforeActionQpc, timing.PaintedQpc).TotalMilliseconds;
                }
                Check(editor.CurrentPos == start + edit.Length && editor.GetCharAt(start) == 'Q', "Unexpected short-line edit.");
                editor.Undo();
                Check(editor.Length < rows * 150 + edit.Length, "Undo did not remove text.");
                editor.Redo();
                Check(editor.Length == rows * 150 + edit.Length && editor.GetCharAt(start + edit.Length) == 'e', "Redo lost text.");
                // Undo can group consecutive inserts. Restore the input and origin before replaying scroll alone.
                for (var i = 0; i < edit.Length && editor.Length > rows * 150; i++) editor.Undo();
                Check(editor.Length == rows * 150 && editor.GetCharAt(start) == 'e', "Short-line replay input changed.");
                editor.SetSel(0, 0);
                view.SetVerticalViewport(0, 0);
                EditorUiTrace.Prepare();
                await Task.Delay(500);
                Check(editor.FirstVisibleLine == 0, "Short-line replay did not return to the origin.");
                var trace = EditorUiTrace.Start();
                try { await ScrollAsync(settled, scroll.Length + edit.Length, trace, traces); }
                finally { traces[^1] = trace.Stop(); }
                static string Summary(double[] samples)
                {
                    Array.Sort(samples);
                    return FormattableString.Invariant($"{samples[15]:F3}/{samples[30]:F3}/{samples[31]:F3}");
                }
                log.AppendLine(FormattableString.Invariant($"{label} rows={rows} loadMs={load:F1} p50/p95/maxMs scroll={Summary(scroll)} input={Summary(input)} editPaint={Summary(edit)}"));
                log.AppendLine(FormattableString.Invariant($"{label}-REPLAY rows={rows} delayMs=500 batch={batch} qpcHz={Stopwatch.Frequency} p50/p95/maxMs scroll={Summary(settled)}"));
                foreach (var part in traces) Check(part.Dropped == 0, "Short-line replay lost trace records.");
                if (initial != null)
                    foreach (var part in initial) Check(part.Dropped == 0, "Short-line scroll lost trace records.");
                for (var i = 0; i < frames.Length; i++)
                {
                    var index = i % scroll.Length;
                    var phase = i < scroll.Length ? "scroll" : i < scroll.Length + edit.Length ? "edit" : "replay";
                    frames[i].Write(log, label, rows, phase, index, phase == "replay" ? traces[index / batch] :
                        phase == "scroll" ? initial?[index / batch] : null);
                }
                host.Children.Clear();
            }
        }
        finally { Window.Current.Content = previous; }
    }

    private readonly record struct ShortFrame(PaintTiming Timing, int Gen0, int Gen1, int Gen2, TimeSpan Pause)
    {
        public static ShortFrame Begin(PaintTiming timing) =>
            new(timing, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());

        public ShortFrame End() => new(Timing, GC.CollectionCount(0) - Gen0, GC.CollectionCount(1) - Gen1,
            GC.CollectionCount(2) - Gen2, GC.GetTotalPauseDuration() - Pause);

        public void Write(StringBuilder log, string label, int rows, string phase, int index, EditorUiTrace.Result trace)
        {
            var t = Timing;
            // GC covers the entire await. Painted is inside UpdatesNeeded, before the continuation resumes.
            log.Append(FormattableString.Invariant($"{label}-FRAME rows={rows} phase={phase} i={index} qpc={t.BeforeActionQpc}/{t.AfterActionQpc}/{t.PaintedQpc}/{t.WaitResumedQpc} gc={Gen0}/{Gen1}/{Gen2} pauseMs={Pause.TotalMilliseconds:F3} rejected={t.RejectedPaints}"));
            if (trace != null)
            {
                var w = trace.Words;
                long update = 0, end = 0, cpu = 0, paint = 0, begin = 0, finish = 0;
                int updates = 0, rebuilds = 0, reused = 0, previews = 0;
                long layout = 0, text = 0;
                for (var j = 0; j < w.Length; j += EditorUiTrace.RecordWords)
                {
                    var a = (long)w[j + 4];
                    var b = (long)w[j + 5];
                    if (b < t.BeforeActionQpc || a > t.WaitResumedQpc) continue;
                    switch (w[j])
                    {
                        case 2:
                            updates++;
                            if (a <= t.PaintedQpc && b >= t.PaintedQpc)
                            {
                                update = a;
                                end = b;
                                cpu = (long)w[j + 7] - (long)w[j + 6];
                            }
                            break;
                        case 3: rebuilds++; layout += b - a; break;
                        case 14: text += b - a; break;
                        case 62: reused++; break;
                        case 63: previews++; break;
                        case 48: begin += b - a; break;
                        case 49: paint += b - a; break;
                        case 50: finish += b - a; break;
                    }
                }
                // Tile durations overlap update time. CPU sampling has OS-dependent granularity.
                log.Append(FormattableString.Invariant($" updates={updates} paintedUpdateQpc={update}/{end} cpu100ns={cpu} surfaceTicks={begin}/{paint}/{finish} rebuilds={rebuilds}"));
                log.Append(FormattableString.Invariant($" layoutTicks={layout} textTicks={text} reused={reused} previews={previews} qpcHz={Stopwatch.Frequency}"));
            }
            log.AppendLine();
        }
    }
}
