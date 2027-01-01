// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.Storage;
using Notepads.Presentation.Controls.TextEditor;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class LongLineScrollPerformanceTests
{
    internal static async Task RunRiskAsync(StringBuilder log)
    {
        await PerformanceTestWindow.WaitForForegroundAsync("--long-line-risk-performance");
        var previous = Window.Current.Content;
        var host = new Grid();
        try
        {
            Window.Current.Content = host;
            Window.Current.Activate();
            await SettleAsync();
            await EnsureWindowVisibleAsync(host);
            static string Repeat(string part, int count) => string.Concat(Enumerable.Repeat(part, count));
            const string needle = "middle-marker";
            var half = Repeat("abc0123456789xyz", 32768);
            await SampleAsync("json", "{\"value\":\"" + half + needle + half + "\"}", "json");
            var binary = new byte[1536 * 1024];
            new Random(431).NextBytes(binary);
            await SampleAsync("base64", "data:application/octet-stream;base64," + Convert.ToBase64String(binary));
            // Stay below the 64 KiB lexer limit and verify that coloring ran.
            await SampleAsync("js", Repeat("window.count+=1;", 3072), "javascript");
            await SampleAsync("css", Repeat(".box{color:#234567}", 2560), "css");
            await SampleAsync("html", Repeat("<div class=\"box\">hello</div>", 1792), "html");
            foreach (var delimiter in new[] { ',', '\t' })
            {
                // Equal byte counts, 256 delimiters. The correctness suite also
                // exercises the much denser 4,097-tab case.
                var fields = Repeat($"1234567{delimiter}{new string('m', 247)}{delimiter}", 128);
                await SampleAsync(delimiter == ',' ? "csv" : "tsv",
                    string.Join('\r', Enumerable.Range(0, 48).Select(i => $"{i}{delimiter}{fields}end")));
            }
            await SampleAsync("wrap", Repeat("中文 mixed text and words 😀 ", 1024), wrap: true);
            await RiskDiffAsync(log, host, half[..65536]);

            async Task SampleAsync(string name, string text, string language = null, bool wrap = false)
            {
                using var baseline = await DocumentBaseline.FromTextAsync(text, Guid.NewGuid());
                using var core = new TextEditorCore
                {
                    Width = Math.Min(900, Window.Current.Bounds.Width),
                    Height = Math.Min(540, Window.Current.Bounds.Height),
                    TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap
                };
                var editor = ((EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
                editor.CaretPeriod = 0;
                var timer = Stopwatch.StartNew();
                await core.LoadBaselineAsync(baseline, preserveUndo: false);
                core.SetSyntaxLanguage(language == null ? DocumentLanguages.PlainText : DocumentLanguages.Find(language), "case." + name);
                var loadMs = timer.Elapsed.TotalMilliseconds;
                Check(editor.Length == baseline.ByteLength, $"{name}: truncated input.");
                await PaintAsync("open", () => host.Children.Add(core));
                if (language is "javascript" or "css" or "html")
                    Check(editor.SyntaxHighlightingPauseReason == EditorSyntaxPauseReason.None &&
                        Enumerable.Range(0, 32).Any(i => editor.GetStyleAt(i) != 0), $"{name}: missing lexical styles.");
                if (wrap) Check(editor.WrapCount(0) > editor.LinesOnScreen, "Wrap fixture must span multiple screens.");
                if (name == "json")
                {
                    await PaintAsync("find", () =>
                    {
                        editor.SetTargetRange(0, editor.Length);
                        var match = editor.SearchInTarget(needle.Length, needle);
                        Check(match == text.IndexOf(needle, StringComparison.Ordinal), "Wrong search offset.");
                        editor.SetSel(match, match + needle.Length);
                        editor.ScrollCaret();
                    });
                    Check(core.GetSelectedText() == needle && editor.XOffset > 100_000, "Search did not reveal the middle match.");
                    var target = editor.XOffset / 2;
                    await PaintAsync("horizontal", () => editor.XOffset = target);
                    Check(editor.XOffset == target, "Horizontal scroll did not reach its target.");
                    var original = core.FontSize;
                    await PaintAsync("zoom", () => core.SetFontZoomFactor(125));
                    Check(core.FontSize != original && core.GetSelectedText() == needle, "Zoom or selection changed unexpectedly.");
                }
                await WaitForLayoutQuiescenceAsync(editor);
                host.Children.Remove(core);

                async Task PaintAsync(string action, Action start)
                {
                    // A native paint can be just the background. Record the first
                    // paint separately from the time all rows have text.
                    using var paint = new CorrectPaintLatch(editor, 0, 1);
                    var timing = new PaintTiming();
                    await AfterPaintAsync(editor, start, TimeSpan.FromSeconds(30), timing, actionBeginning: paint.Begin);
                    var first = Stopwatch.GetElapsedTime(paint.RequestQpc, timing.PaintedQpc).TotalMilliseconds;
                    await EnsureWindowVisibleAsync(core);
                    if (wrap)
                    {
                        // The native timestamp is per physical line, not per wrapped row.
                        log.AppendLine(FormattableString.Invariant($"RISK sample={name} action={action} bytes={editor.Length} loadMs={loadMs:F2} firstMs={first:F2} pause={editor.SyntaxHighlightingPauseReason}"));
                        return;
                    }
                    var ms = first;
                    var wait = Stopwatch.StartNew();
                    while (!paint.AllVisibleRowsHavePainted() && wait.Elapsed < TimeSpan.FromSeconds(15))
                        await Task.Delay(5);
                    var lines = Math.Min(editor.LinesOnScreen, editor.LineCount);
                    Check(editor.FirstVisibleLine == 0 && lines > 0,
                        $"{name}/{action}: invalid viewport, top={editor.FirstVisibleLine}, rows={lines}.");
                    for (var i = 0; i < lines; i++)
                    {
                        var stamp = NativeMethods.LastCorrectLinePaint(editor.DirectPointer, i);
                        Check(stamp >= (ulong)paint.RequestQpc,
                            $"{name}/{action}: missing text on {i} of {lines}, top={editor.FirstVisibleLine} pending={NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue} state={NativeMethods.LeadingPaintState(editor.DirectPointer, i)}");
                        ms = Math.Max(ms, Stopwatch.GetElapsedTime(paint.RequestQpc, (long)stamp).TotalMilliseconds);
                    }
                    var load = action == "open" ? FormattableString.Invariant($" loadMs={loadMs:F2}") : "";
                    log.AppendLine(FormattableString.Invariant($"RISK sample={name} action={action} bytes={editor.Length}{load} firstMs={first:F2} textMs={ms:F2} pause={editor.SyntaxHighlightingPauseReason}"));
                }
            }
        }
        finally { Window.Current.Content = previous; }
    }

    private static async Task RiskDiffAsync(StringBuilder log, Grid host, string half)
    {
        using var baseline = await DocumentBaseline.FromTextAsync(half + "A" + half, Guid.NewGuid());
        using var source = new TextEditorCore();
        using var old = new TextEditorCore();
        using var current = new TextEditorCore();
        source.SetText(half + "B" + half);
        old.ConfigureDiffPreview();
        current.ConfigureDiffPreview();
        var timer = Stopwatch.StartNew();
        await source.LoadDiffSnapshotsAsync(baseline, old, current, CancellationToken.None);
        old.MakeDiffReadOnly();
        current.MakeDiffReadOnly();
        var diff = await old.CompareAsync(current, CancellationToken.None);
        Check(diff.IsAvailable && diff.ChangeRows.Length == 1, "Long-line diff missed the changed row.");
        old.ApplyDiffPresentation(diff, true);
        current.ApplyDiffPresentation(diff, false);
        var prepareMs = timer.Elapsed.TotalMilliseconds;
        host.ColumnDefinitions.Add(new ColumnDefinition());
        host.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(current, 1);
        async Task<long> ShowAsync(TextEditorCore pane)
        {
            var editor = ((EditorBaseControl)((Grid)pane.Content).Children[0]).Editor;
            var timing = new PaintTiming();
            await AfterPaintAsync(editor, () => host.Children.Add(pane), TimeSpan.FromSeconds(30), timing,
                acceptsPaint: () => NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 0) >=
                    (ulong)timing.BeforeActionQpc);
            await EnsureWindowVisibleAsync(pane);
            await WaitForLayoutQuiescenceAsync(editor);
            return Stopwatch.GetTimestamp();
        }
        var start = Stopwatch.GetTimestamp();
        var stamps = await Task.WhenAll(ShowAsync(old), ShowAsync(current));
        var ms = Stopwatch.GetElapsedTime(start, stamps.Max()).TotalMilliseconds;
        log.AppendLine(FormattableString.Invariant($"RISK sample=diff action=open bytes={baseline.ByteLength} prepareMs={prepareMs:F2} settledMs={ms:F2} coarse={diff.IsCoarse}"));
        host.Children.Clear();
    }
}
