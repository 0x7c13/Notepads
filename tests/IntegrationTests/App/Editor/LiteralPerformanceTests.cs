// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Linq;
using NotepadsIntegrationTests;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Windows.Storage;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace NotepadsEditorTests;

internal static partial class EditorSuite
{
    // Compare the same workload across builds. Timings are observations,
    // never assertions about a particular machine or dispatcher frequency.
    private static async Task MeasureLiteralPerformanceAsync(TextEditorCore core, StringBuilder log)
    {
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        core.TextWrapping = TextWrapping.NoWrap;
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("literal-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var mib in new[] { 1, 4, 16, 32, 0, 4, 16, 32, 0 })
            {
                var dense = mib == 0;
                var sample = dense ? string.Concat(Enumerable.Repeat("cat x\r", 2000)) :
                    string.Concat(Enumerable.Repeat(new string('a', 127) + "\r", mib * 8192)) + "UNIQUE";
                core.SetText(sample);
                native.SetSel(0, 0);
                core.UpdateLayout();
                await Task.Delay(50);
                if (mib == 4)
                {
                    foreach (var previous in new[] { false, true })
                    {
                        var origin = previous ? native.Length : 0;
                        native.SetSel(origin, origin);
                        var miss = new SearchContext(new string('a', 31) + "b", matchCase: true);
                        var clock = Stopwatch.StartNew();
                        var find = core.FindAsync(miss, previous, true);
                        var syncFind = clock.Elapsed.TotalMilliseconds;
                        var result = await find;
                        log.AppendLine($"Find previous={previous} status={result.Status} sync={syncFind:F2} total={clock.Elapsed.TotalMilliseconds:F2}");
                        Check(result.Status == WinUIEditor.EditorSearchStatus.NotFound, "Expected a miss.");
                    }
                    native.SetSel(0, native.Length);
                    var allocated = GC.GetTotalAllocatedBytes(true);
                    var web = Stopwatch.StartNew();
                    var webQuery = await core.ReadWebSearchTextAsync();
                    Check(webQuery?.Length == 2000, "The bounded web query must contain the complete prefix.");
                    log.AppendLine($"Web ms={web.Elapsed.TotalMilliseconds:F2} allocated={GC.GetTotalAllocatedBytes(true) - allocated}");
                }

                var journal = await folder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".npj");
                native.StartJournal(journal.Path, 0);
                try
                {
                    long startBytes;
                    using (var cp = native.AcquireJournalCheckpoint())
                    {
                        await cp.FlushAsync();
                        startBytes = (long)cp.CommittedByteLength;
                    }
                    var caret = dense ? 0 : 5010 * 128;
                    native.SetSel(caret, caret);
                    native.FirstVisibleLine = dense ? 0 : 5000;
                    await Task.Delay(60);
                    var before = native.FirstVisibleLine;
                    var query = new SearchContext(dense ? "cat" : "UNIQUE", matchCase: true);
                    var memory = MemoryManager.AppMemoryUsage;
                    double max = 0, last = 0;
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5) };
                    var sw = new Stopwatch();
                    void Tick()
                    {
                        var now = sw.Elapsed.TotalMilliseconds;
                        max = Math.Max(max, now - last);
                        last = now;
                    }
                    timer.Tick += (_, _) => Tick();
                    timer.Start();
                    sw.Start();
                    try
                    {
                        var op = core.ReplaceAllAsync(query, dense ? "dog" : "CHANGE");
                        var sync = sw.Elapsed.TotalMilliseconds;
                        var result = await op;
                        Tick();
                        sw.Stop();
                        timer.Stop();
                        var top = native.FirstVisibleLine;
                        var after = MemoryManager.AppMemoryUsage;
                        await Task.Delay(50);
                        using var cp = native.AcquireJournalCheckpoint();
                        await cp.FlushAsync();
                        var bytes = (long)cp.CommittedByteLength - startBytes;
                        log.AppendLine($"Replace mib={mib} hits={result.MatchCount} sync={sync:F2} total={sw.Elapsed.TotalMilliseconds:F2} " +
                            $"gap={max:F2} memMiB={memory / 1048576}->{after / 1048576} top={before}->{top}->{native.FirstVisibleLine} journal={bytes}");
                        Check(result.MatchCount == (dense ? 2000UL : 1UL) && (dense || bytes < 1024) &&
                            before == top && top == native.FirstVisibleLine, "Unexpected hit count, sparse journal or viewport.");
                    }
                    finally { timer.Stop(); }
                    sw.Restart();
                    core.Undo();
                    sw.Stop();
                    log.AppendLine($"Undo mib={mib} ms={sw.Elapsed.TotalMilliseconds:F2} pos={native.CurrentPos}");
                    Equal(sample, core.GetText(), "Undo restores every byte.");
                }
                finally { await native.StopJournalAsync(); }
                await journal.DeleteAsync();
            }
            // Keep document size fixed across the inline and history boundaries.
            foreach (var hits in new[] { 128, 129, 256, 257, 4096, 4097 })
            {
                var rows = 16 * 8192;
                var text = new StringBuilder(string.Concat(Enumerable.Repeat(new string('x', 127) + "\r", rows)));
                for (var i = 0; i < hits; ++i)
                {
                    var pos = (rows - 1) * i / (hits - 1) * 128;
                    text[pos] = 'c';
                    text[pos + 1] = 'a';
                    text[pos + 2] = 't';
                }
                var original = text.ToString();
                core.SetText(original);
                native.SetSel(0, 0);
                await Task.Delay(50);
                var journal = await folder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".npj");
                native.StartJournal(journal.Path, 0);
                try
                {
                    using var before = native.AcquireJournalCheckpoint();
                    await before.FlushAsync();
                    var elapsed = Stopwatch.StartNew();
                    var result = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "dog");
                    var total = elapsed.Elapsed.TotalMilliseconds;
                    using var after = native.AcquireJournalCheckpoint();
                    await after.FlushAsync();
                    var bytes = after.CommittedByteLength - before.CommittedByteLength;
                    Check(result.MatchCount == (ulong)hits && bytes < (ulong)hits * 128 && native.UndoActions == hits * 2,
                        "Sparse edits retain compact history and journal even across the old cutoffs.");
                    elapsed.Restart();
                    core.Undo();
                    var undo = elapsed.Elapsed.TotalMilliseconds;
                    Equal(original, core.GetText(), "Distributed undo restores the original.");
                    elapsed.Restart();
                    core.Redo();
                    var redo = elapsed.Elapsed.TotalMilliseconds;
                    Equal(original.Replace("cat", "dog"), core.GetText(), "Distributed redo reapplies the changes.");
                    log.AppendLine($"Distributed hits={hits} total={total:F2} undo={undo:F2} redo={redo:F2} journal={bytes}");
                }
                finally { await native.StopJournalAsync(); }
                await journal.DeleteAsync();
            }
            void LogLayout(string command, EditorUiTrace.Result trace)
            {
                var words = trace.Words;
                var phases = Enumerable.Range(0, words.Length / EditorUiTrace.RecordWords)
                    .Select(i => i * EditorUiTrace.RecordWords).GroupBy(i => words[i])
                    .Select(group => $"{group.Key}x{group.Count()}={group.Sum(i => (double)(words[i + 5] - words[i + 4])) * 1000 / Stopwatch.Frequency:F2}");
                log.AppendLine($"LongLine {command} timings (phase x count = ms) {string.Join(" ", phases)} dropped={trace.Dropped}");
            }

            var prefix = new string('x', 4 * 1024 * 1024);
            foreach (var hits in new[] { 1, 128 })
            {
                var longLine = prefix + string.Concat(Enumerable.Repeat("cat ", hits));
                core.SetText(longLine);
                native.SetSel(0, 0);
                await Task.Delay(50);
                var elapsed = Stopwatch.StartNew();
                var replaced = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "dog");
                var replaceMs = elapsed.Elapsed.TotalMilliseconds;
                Check(replaced.MatchCount == (ulong)hits, "Long line replacement count.");
                var undoTrace = EditorUiTrace.Start();
                elapsed.Restart();
                core.Undo();
                var undoMs = elapsed.Elapsed.TotalMilliseconds;
                LogLayout("Undo", undoTrace.Stop());
                Equal(longLine, core.GetText(), "Long line undo restores all matches.");
                var redoTrace = EditorUiTrace.Start();
                elapsed.Restart();
                core.Redo();
                var redoMs = elapsed.Elapsed.TotalMilliseconds;
                LogLayout("Redo", redoTrace.Stop());
                Equal(longLine.Replace("cat", "dog"), core.GetText(), "Long line redo reapplies all matches.");
                log.AppendLine($"LongLine mib=4 hits={hits} replace={replaceMs:F2} undo={undoMs:F2} redo={redoMs:F2}");
            }
        }
        finally { await folder.DeleteAsync(); }
    }
}
