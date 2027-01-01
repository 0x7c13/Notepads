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
    private static async Task MeasureGrowingEditAndFoldedMissesAsync(TextEditorCore core, StringBuilder log)
    {
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        static string Repeat(string row)
        {
            var bytes = Encoding.UTF8.GetByteCount(row);
            return string.Concat(Enumerable.Repeat(row, (4194304 + bytes - 1) / bytes));
        }

        var english = Repeat("The quick brown fox jumps over the lazy dog. Abc 123! \r");
        var periodic = Repeat(new string('a', 127) + "\r");
        const string row = "这是一个测试文档，中英混合单词和符号，hello 😀ßΣ。\r";
        var mixed = Repeat(row);
        var amount = Encoding.UTF8.GetByteCount(mixed);
        var start = Encoding.UTF8.GetByteCount(row) * (mixed.Length / row.Length / 2);
        for (var trial = 0; trial < 4; trial++)
        {
            foreach (var (text, key, previous) in new[] { (english, "project settings enabled", false),
                (english, "abc abc abc ABC xyz 123", false), (english, "project settings enabled", true), (periodic, "az!", false) })
            {
                core.SetText(text);
                var origin = previous ? native.Length : 0;
                native.SetSel(origin, origin);
                await Task.Delay(24);
                var context = new SearchContext(key);
                var watch = Stopwatch.StartNew();
                var result = await core.FindAsync(context, previous, true);
                watch.Stop();
                Check(result.Status == WinUIEditor.EditorSearchStatus.NotFound, "Expected a folded miss.");
                log.AppendLine(FormattableString.Invariant($"FoldedMiss bytes={key.Length} previous={previous} ms={watch.Elapsed.TotalMilliseconds:F4}"));
            }
            core.SetText(periodic + "cat");
            await Task.Delay(50);
            var query = new SearchContext("cat", matchCase: true);
            var clock = Stopwatch.StartNew();
            var replaced = await core.ReplaceAllAsync(query, "abcdef");
            clock.Stop();
            Check(replaced.MatchCount == 1 && core.GetText() == periodic + "abcdef", "Single growing edit.");
            log.AppendLine(FormattableString.Invariant($"GrowingEdit ms={clock.Elapsed.TotalMilliseconds:F4}"));
            core.Undo();
            Check(core.GetText() == periodic + "cat", "Growing edit undo.");

            core.SetText(mixed + mixed);
            await Task.Delay(50);
            clock.Restart();
            native.DeleteRange(start, amount);
            clock.Stop();
            var delete = clock.Elapsed.TotalMilliseconds;
            Check(core.GetText() == mixed, "Mixed-script deletion.");
            clock.Restart();
            core.Undo();
            clock.Stop();
            var undo = clock.Elapsed.TotalMilliseconds;
            Check(core.GetText() == mixed + mixed, "Mixed-script undo.");
            clock.Restart();
            core.Redo();
            clock.Stop();
            Check(core.GetText() == mixed, "Mixed-script redo.");
            log.AppendLine(FormattableString.Invariant($"MixedDelete ms={delete:F4} undo={undo:F4} redo={clock.Elapsed.TotalMilliseconds:F4}"));
        }
    }

    // Compare the same workload across builds. Timings are observations,
    // never assertions about a particular machine or dispatcher frequency.
    private static async Task MeasureLiteralPerformanceAsync(TextEditorCore core, StringBuilder log)
    {
        await EditorTestLayout.EnsureWindowVisibleAsync(core);
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        core.TextWrapping = TextWrapping.NoWrap;
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("literal-" + Guid.NewGuid().ToString("N"));
        // Stopwatch and the native trace share QPC. Keep raw intervals so
        // paint nested in a dispatcher wait is never added to it twice.
        var stages = new System.Collections.Generic.List<(string Stage, long Tick)>(16);
        EditorUiTrace active = null;
        TimeSpan pause = default;
        long start = 0;
        void BeginTimeline()
        {
            stages.Clear();
            active = EditorUiTrace.Start();
            pause = GC.GetTotalPauseDuration();
            start = Stopwatch.GetTimestamp();
        }
        EditorUiTrace.Result EndTimeline(string name)
        {
            var end = Stopwatch.GetTimestamp();
            var paused = GC.GetTotalPauseDuration() - pause;
            var current = active;
            active = null;
            var trace = current.Stop();
            log.Append($"Timeline {name} hz={Stopwatch.Frequency} total={end - start} gcTicks={paused.Ticks} dropped={trace.Dropped} origin@{start}");
            foreach (var (stage, tick) in stages) log.Append($" {stage}@{tick - start}");
            var words = trace.Words;
            for (var i = 0; i < words.Length; i += EditorUiTrace.RecordWords)
            {
                var phase = words[i];
                if (phase is 2 or 3 or 31 or 32 or >= 39)
                    log.Append($" {phase}@{(long)words[i + 4] - start}:{(long)words[i + 5] - start}:{words[i + 3]}:{words[i + 7] - words[i + 6]}");
            }
            log.AppendLine();
            return trace;
        }

        core.SearchStageObserver = stage => { if (active != null) stages.Add((stage, Stopwatch.GetTimestamp())); };
        try
        {
            await MeasureGrowingEditAndFoldedMissesAsync(core, log);
            foreach (var mib in new[] { 1, 4, 16, 32, 0, 4, 16, 32, 0 })
            {
                var dense = mib == 0;
                var sample = dense ? string.Concat(Enumerable.Repeat("cat x\r", 2000)) :
                    string.Concat(Enumerable.Repeat(new string('a', 127) + "\r", mib * 8192)) + "UNIQUE";
                await EditorTestLayout.AfterPaintAsync(native, () =>
                {
                    core.SetText(sample);
                    native.SetSel(0, 0);
                    core.UpdateLayout();
                }, TimeSpan.FromSeconds(20), acceptsPaint: () => !view.IsViewportRestorePending);
                if (mib == 4)
                {
                    foreach (var previous in new[] { false, true })
                    {
                        var origin = previous ? native.Length : 0;
                        native.SetSel(origin, origin);
                        var miss = new SearchContext(new string('a', 31) + "b", matchCase: true);
                        var label = $"Find{previous}";
                        BeginTimeline();
                        var clock = Stopwatch.StartNew();
                        var find = core.FindAsync(miss, previous, true);
                        var syncFind = clock.Elapsed.TotalMilliseconds;
                        var result = await find;
                        clock.Stop();
                        EndTimeline(label);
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
                    var expected = dense ? 0 : 5000;
                    if (native.FirstVisibleLine != expected || native.CurrentPos != caret)
                        await EditorTestLayout.AfterPaintAsync(native, () =>
                        {
                            native.SetSel(caret, caret);
                            native.FirstVisibleLine = expected;
                        }, acceptsPaint: () => !view.IsViewportRestorePending);
                    var before = native.FirstVisibleLine;
                    Check(before == expected, $"Viewport setup failed for {mib} MiB. Expected {expected}, got {before}, pending={view.IsViewportRestorePending}.");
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
                        if (view.IsViewportRestorePending)
                            await EditorTestLayout.AfterPaintAsync(native, core.UpdateLayout, acceptsPaint: () => !view.IsViewportRestorePending);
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
            async Task MeasureDistributedAsync(int hits)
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
                    var version = core.ContentVersion;
                    elapsed.Restart();
                    core.Undo();
                    var undo = elapsed.Elapsed.TotalMilliseconds;
                    Check(core.ContentVersion - version == hits * 2, "Each distributed undo action reaches the host.");
                    Equal(original, core.GetText(), "Distributed undo restores the original.");
                    elapsed.Restart();
                    core.Redo();
                    var redo = elapsed.Elapsed.TotalMilliseconds;
                    Check(core.ContentVersion - version == hits * 4, "Each distributed redo action reaches the host.");
                    Equal(original.Replace("cat", "dog"), core.GetText(), "Distributed redo reapplies the changes.");
                    log.AppendLine($"Distributed hits={hits} total={total:F2} undo={undo:F2} redo={redo:F2} journal={bytes}");
                }
                finally { await native.StopJournalAsync(); }
                await journal.DeleteAsync();
            }
            foreach (var hits in new[] { 128, 129, 256, 257, 4096, 4097 })
                await MeasureDistributedAsync(hits);

            void LogLayout(string command, EditorUiTrace.Result trace)
            {
                var words = trace.Words;
                var phases = Enumerable.Range(0, words.Length / EditorUiTrace.RecordWords)
                    .Select(i => i * EditorUiTrace.RecordWords).GroupBy(i => words[i])
                    .Select(group => $"{group.Key}x{group.Count()}={group.Sum(i => (double)(words[i + 5] - words[i + 4])) * 1000 / Stopwatch.Frequency:F2}");
                log.AppendLine($"LongLine {command} timings (phase x count = ms) {string.Join(" ", phases)} dropped={trace.Dropped}");
            }

            // An equal-size streamed swap leaves almost no gap for a later growing edit.
            var tight = "abc" + string.Concat(Enumerable.Repeat(new string('x', 125) + "yy\r", 32768));
            core.SetText(tight);
            var seeded = await core.ReplaceAllAsync(new SearchContext("yy", matchCase: true), "zz");
            Check(seeded.MatchCount == 32768, "Seed a packed buffer.");
            var growthClock = Stopwatch.StartNew();
            var growing = await core.ReplaceAllAsync(new SearchContext("abc", matchCase: true), "abcdef");
            growthClock.Stop();
            Check(growing.MatchCount == 1 && native.Length == tight.Length + 3, "A packed buffer can grow at its head.");
            log.AppendLine($"Head growth mib=4 bytes=3 total={growthClock.Elapsed.TotalMilliseconds:F2}");
            core.Undo();
            Equal(tight.Replace("yy", "zz"), core.GetText(), "Undo growing replacement.");
            core.Redo();
            Equal(tight.Replace("yy", "zz").Replace("abc", "abcdef"), core.GetText(), "Redo growing replacement.");
            growthClock.Restart();
            var nextGrowth = await core.ReplaceAllAsync(new SearchContext("abc", matchCase: true), "abcdef");
            growthClock.Stop();
            Check(nextGrowth.MatchCount == 1 && native.Length == tight.Length + 6, "Repeated head growth.");
            log.AppendLine($"Head growth repeat mib=4 bytes=3 total={growthClock.Elapsed.TotalMilliseconds:F2}");

            var prefix = new string('x', 4 * 1024 * 1024);
            foreach (var (hits, setup) in new[] { (1, "settled"), (128, "settled"), (128, "warm"), (128, "immediate") })
            {
                var longLine = prefix + string.Concat(Enumerable.Repeat("cat ", hits));
                core.SetText(longLine);
                native.SetSel(0, 0);
                if (setup == "settled")
                    await Task.Delay(50);
                else if (setup == "warm")
                    Check(native.PointXFromPosition(longLine.Length) > 0, "Warm the entire long line.");
                var label = $"L{hits}-{setup}";
                BeginTimeline();
                var elapsed = Stopwatch.StartNew();
                var replaced = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "dog");
                var replaceMs = elapsed.Elapsed.TotalMilliseconds;
                LogLayout("Replace", EndTimeline(label));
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
                log.AppendLine($"LongLine mib=4 hits={hits} replace={replaceMs:F2} undo={undoMs:F2} redo={redoMs:F2} setup={setup}");
                // Run geometry checks after timing to avoid warming the undo layout.
                native.XOffset = 0;
                foreach (var position in new[] { 98, 99, 100, 1023, 1024, 1025, prefix.Length - 1, prefix.Length, longLine.Length })
                {
                    var x = native.PointXFromPosition(position);
                    var y = native.PointYFromPosition(position);
                    var hit = native.PositionFromPoint(checked((int)x), checked((int)y));
                    Check(hit == position, $"Long-line hit at {position} returned {hit}.");
                }
            }

            // An unused printable representation forces the general segmenter
            // without changing any glyph. Compare proportional text across
            // punctuation, spaces and the last subdivision after a tail edit.
            var font = native.StyleGetFont(0);
            var representation = native.GetRepresentation("~");
            try
            {
                native.ClearRepresentation("~");
                native.StyleSetFont(0, "Segoe UI");
                var sample = new string('x', 65536) + string.Concat(Enumerable.Repeat("Wi.i cat ", 128));
                core.SetText(sample);
                native.SetSel(0, 0);
                native.XOffset = 0;
                var originalEnd = native.PointXFromPosition(sample.Length);
                var changed = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "WWW");
                native.XOffset = 0;
                var positions = new[] { 98, 99, 100, 65535, 65536, 65537, sample.Length - 100, sample.Length - 1, sample.Length };
                var measured = positions.Select(p => native.PointXFromPosition(p)).ToArray();
                Check(changed.MatchCount == 128 && measured.Last() > originalEnd, "Proportional replacement changes the line width.");
                native.SetRepresentation("~", "unused");
                core.SetText(sample.Replace("cat", "WWW"));
                native.SetSel(0, 0);
                native.XOffset = 0;
                Check(positions.Select(p => native.PointXFromPosition(p)).SequenceEqual(measured),
                    "Plain and general layout must agree after proportional replacement.");
            }
            finally
            {
                native.StyleSetFont(0, font);
                if (string.IsNullOrEmpty(representation)) native.ClearRepresentation("~");
                else native.SetRepresentation("~", representation);
            }

            // Keep these after the established timing groups so the additional
            // calls never prime the search or layout caches used above.
            foreach (var previous in new[] { false, true })
            {
                var body = string.Concat(Enumerable.Repeat(new string('x', 127) + "\r", 32768));
                core.SetText(previous ? "CaT\r" + body : body + "CaT");
                var origin = previous ? native.Length : 0;
                native.SetSel(origin, origin);
                var label = $"Folded{previous}";
                BeginTimeline();
                var clock = Stopwatch.StartNew();
                var found = await core.FindAsync(new SearchContext("cat", matchCase: false), previous, false);
                clock.Stop();
                EndTimeline(label);
                Check(found.Status == WinUIEditor.EditorSearchStatus.Found && found.Start == (previous ? 0 : body.Length),
                    "A short folded query must reach the opposite end of the document.");
                log.AppendLine($"Folded mib=4 previous={previous} ms={clock.Elapsed.TotalMilliseconds:F2}");
            }
            foreach (var ch in new[] { 'x', '中' })
            {
                var word = new string(ch, 1024 * 1024);
                core.SetText(word);
                native.SetSel(0, 0);
                var clock = Stopwatch.StartNew();
                var seed = core.GetSearchString();
                clock.Stop();
                Equal(string.Empty, seed, "An oversized word is not a Find seed.");
                log.AppendLine($"Seed chars={word.Length} ascii={ch == 'x'} ms={clock.Elapsed.TotalMilliseconds:F2}");
            }
            // Probe both sides of the extended budget after all common cases.
            await MeasureDistributedAsync(512);
            await MeasureDistributedAsync(513);

            // Crossing 256 edits must not expand compact runs into individual
            // actions when a large, unchanged suffix would allow more inline edits.
            var clustered = string.Concat(Enumerable.Repeat("cat", 257)) + "\r" + prefix + prefix + new string('x', 65536);
            core.SetText(clustered);
            native.SetSel(0, 0);
            var compact = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "dog");
            Check(compact.MatchCount == 257 && native.UndoActions <= 6, "Adjacent hits retain compact history.");
            Equal(clustered.Replace("cat", "dog"), core.GetText(), "All adjacent hits were changed.");
            core.Undo();
            Equal(clustered, core.GetText(), "Compact undo preserves the large suffix.");

            // Time the first Painted notification for committed text as well as the
            // command. Painting a stale frame should not count toward this result.
            var sourceLine = prefix + string.Concat(Enumerable.Repeat("cat ", 128));
            var visibleLine = "cat " + prefix + string.Concat(Enumerable.Repeat("cat ", 127));
            var literal = new SearchContext("cat", matchCase: true);
            var frameIndex = 0;
            foreach (var setup in new[] { "immediate", "warm", "warm", "immediate", "visible", "settled",
                                          "reload", "limited", "limited", "reload" })
            {
                var warm = setup == "warm";
                var line = setup is "visible" or "settled" ? visibleLine : sourceLine;
                var expectedLine = line.Replace("cat", "dog");
                void PrepareLine()
                {
                    core.SetText(line);
                    native.SetSel(0, 0);
                }
                // Time the second and third commands of a reload burst through
                // Painted and EndDraw. Trace the preceding jobs separately
                // since an intervening tile can legitimately reset the limit.
                var preceding = setup == "reload" ? 1 : setup == "limited" ? 2 : 0;
                var consecutive = 0;
                for (var j = 0; j < preceding; j++)
                {
                    PrepareLine();
                    Check(native.PointXFromPosition(line.Length) > 0, "Prime the preceding line.");
                    BeginTimeline();
                    var prior = await core.ReplaceAllAsync(literal, "dog");
                    var priorTrace = EndTimeline($"Prior-{setup}-{frameIndex}-{j}");
                    for (var i = 0; i < priorTrace.Words.Length; i += EditorUiTrace.RecordWords)
                    {
                        var phase = priorTrace.Words[i];
                        if (phase == 50) consecutive = 0;
                        if (phase == 51) consecutive++;
                    }
                    Check(priorTrace.Dropped == 0 && prior.Status == WinUIEditor.EditorSearchStatus.Found &&
                          prior.MatchCount == 128, "Preceding replacement completed.");
                }
                if (setup == "settled")
                    await EditorTestLayout.AfterPaintAsync(native, PrepareLine, TimeSpan.FromSeconds(20));
                else
                    PrepareLine();
                if (warm) Check(native.PointXFromPosition(line.Length) > 0, "Prime long-line geometry before measuring paint.");
                var revision = native.DocumentRevision;
                var timing = new EditorTestLayout.PaintTiming();
                Task<WinUIEditor.EditorSearchResult> pending = null;
                BeginTimeline();
                EditorUiTrace.Result frame;
                try
                {
                    await EditorTestLayout.AfterPaintAsync(native,
                        () => pending = core.ReplaceAllAsync(literal, "dog"),
                        TimeSpan.FromSeconds(20), timing,
                        () => native.DocumentRevision != revision && !native.ReadOnly);
                }
                catch
                {
                    if (pending != null)
                    {
                        try { await pending.WaitAsync(TimeSpan.FromSeconds(2)); }
                        catch { /* Preserve the paint failure. */ }
                    }
                    throw;
                }
                finally { frame = EndTimeline($"Frame-{setup}"); }
                var completed = await pending.WaitAsync(TimeSpan.FromSeconds(20));
                Check(completed.Status == WinUIEditor.EditorSearchStatus.Found && completed.MatchCount == 128,
                    "All replacements completed.");
                Equal(expectedLine, core.GetText(), "The new text is complete after paint.");
                // Painted fires per tile before EndDraw. Also report the end of
                // the enclosing update, which still precedes compositor display.
                var deferred = 0;
                var priorDeferrals = consecutive;
                ulong updateEnd = 0;
                // Native scopes are recorded on exit. Match this tile's Paint
                // and Finish to their shared UpdatesNeeded parent.
                var paintedAt = (ulong)timing.PaintedQpc;
                ulong updateId = 0, finishEnd = 0;
                var words = frame.Words;
                for (var i = 0; i < words.Length; i += EditorUiTrace.RecordWords)
                {
                    if (words[i] == 50) consecutive = 0;
                    if (words[i] == 51)
                    {
                        deferred++;
                        consecutive++;
                        Check(consecutive <= 2, "Reloads cannot defer a third callback without drawing a tile.");
                    }
                    if (words[i] == 49 && words[i + 4] <= paintedAt && paintedAt <= words[i + 5])
                        updateId = words[i + 2];
                    if (words[i] == 50 && updateId != 0 && words[i + 2] == updateId && finishEnd == 0)
                        finishEnd = words[i + 5];
                    if (words[i] == 2 && words[i + 1] == updateId)
                        updateEnd = words[i + 5];
                }
                Check(deferred <= 1 && finishEnd >= paintedAt && updateEnd >= finishEnd && frame.Dropped == 0,
                    "The committed tile must call EndDraw within its update after at most one deferral.");
                var updateMs = ((long)updateEnd - timing.BeforeActionQpc) * 1000.0 / Stopwatch.Frequency;
                var paintMs = (timing.PaintedQpc - timing.BeforeActionQpc) * 1000.0 / Stopwatch.Frequency;
                log.AppendLine($"CommittedPaint warm={warm} ms={paintMs:F3} stale={timing.RejectedPaints} setup={setup} update={updateMs:F3} deferred={deferred} startQpc={timing.BeforeActionQpc} paintedQpc={timing.PaintedQpc} index={frameIndex} priorDeferrals={priorDeferrals}");
                frameIndex++;
            }

            using var cancel = new System.Threading.CancellationTokenSource();
            Task<WinUIEditor.EditorSearchResult> canceled = null;
            core.SetText(visibleLine);
            var beforeCancel = native.DocumentRevision;
            await EditorTestLayout.AfterPaintAsync(native, () =>
            {
                canceled = core.ReplaceAllAsync(literal, "dog", cancel.Token);
                cancel.Cancel();
            }, TimeSpan.FromSeconds(20));
            try { Check((await canceled.WaitAsync(TimeSpan.FromSeconds(20))).Status == WinUIEditor.EditorSearchStatus.Canceled, "Cancellation was honored."); }
            catch (OperationCanceledException) { }
            Check(!native.ReadOnly && native.DocumentRevision == beforeCancel, "Cancellation drains the lease without an edit.");
            Equal(visibleLine, core.GetText(), "Cancellation before UI publication keeps the original text.");
            await EditorTestLayout.AfterPaintAsync(native, () =>
                Check(native.PrivateLexerCall(0x4e50000e, 14) == 1,
                    "A partial tile cannot consume the full redraw owed by a canceled inline operation."),
                TimeSpan.FromSeconds(20));
            Check(!native.ReadOnly && native.DocumentRevision == beforeCancel,
                "The deferred cancellation probe leaves the document unchanged.");

            // Include the short exact path as well as the streaming matcher above.
            // Reverse hits at either end and misses with rare or dense lead bytes.
            var reverseLine = "cat" + prefix;
            core.SetText(reverseLine);
            foreach (var needle in new[] { "cat", "dog", "xyz", "xxx" })
            {
                native.SetSel(reverseLine.Length, reverseLine.Length);
                BeginTimeline();
                var outcome = await core.FindAsync(new SearchContext(needle, matchCase: true), true, true);
                EndTimeline($"Reverse-{needle}");
                var expected = needle == "cat" ? 0 : needle == "xxx" ? reverseLine.Length - 3 : -1;
                Check(outcome.Start == expected && outcome.Status == (expected < 0 ?
                    WinUIEditor.EditorSearchStatus.NotFound : WinUIEditor.EditorSearchStatus.Found),
                    "Reverse exact search must preserve the last eligible match.");
            }

            // The historical L128-settled sample waits 50 ms, which does not
            // guarantee a paint or a measured tail. Keep that series intact
            // and separately time the same input after observing both.
            await EditorTestLayout.AfterPaintAsync(native, () =>
            {
                core.SetText(sourceLine);
                native.SetSel(0, 0);
                Check(native.PointXFromPosition(sourceLine.Length) > 0, "Measure the long line before paint.");
            }, TimeSpan.FromSeconds(20), acceptsPaint: () => !view.IsViewportRestorePending);
            BeginTimeline();
            var afterPaint = await core.ReplaceAllAsync(literal, "dog");
            var committed = EndTimeline("L128-painted");
            LogLayout("PaintedReplace", committed);
            Check(committed.Dropped == 0 && Enumerable.Range(0, committed.Words.Length / EditorUiTrace.RecordWords)
                .Count(i => committed.Words[i * EditorUiTrace.RecordWords] == 58) == 1,
                "Single-line publication must finish exactly one deferred scheduling batch.");
            Check(afterPaint.Status == WinUIEditor.EditorSearchStatus.Found && afterPaint.MatchCount == 128,
                "Replace all 128 matches after measuring and painting the original line.");
            Equal(sourceLine.Replace("cat", "dog"), core.GetText(), "The painted baseline yields the same edited bytes.");
            core.Undo();
            Equal(sourceLine, core.GetText(), "One undo restores the painted line.");

            // No message pump between probes. A reload replaces the entire
            // pending frame, but repeated reloads must not starve the surface.
            await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("first"));
            Check(native.PrivateLexerCall(0x4e50000e, 20) == 1 &&
                  native.PrivateLexerCall(0x4e50000e, 20) == 2,
                "Consecutive edits on the same content may defer only once.");
            native.SetText("undoable");
            Check(native.UndoCollection && native.PrivateLexerCall(0x4e50000e, 20) == 2,
                "An undoable edit is not a reload.");
            core.SetText("second");
            Check(native.PrivateLexerCall(0x4e50000e, 20) == 1,
                "A complete reload may supersede the old pending frame.");
            core.SetText("third");
            Check(native.PrivateLexerCall(0x4e50000e, 20) == 2,
                "Repeated reloads must allow the next draw.");
            await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("fourth"));
            var afterReload = native.DocumentRevision;
            Check(native.PrivateLexerCall(0x4e50000e, 20) == 1 &&
                  !native.ReadOnly && native.DocumentRevision == afterReload,
                "A successful paint restores eligibility without retaining a read lease.");
            native.DocPointer = 0;
            Check(native.PrivateLexerCall(0x4e50000e, 20) == 1 && !native.ReadOnly,
                "Attaching a fresh document supersedes the previous pending frame.");
        }
        finally
        {
            core.SearchStageObserver = null;
            try { active?.Stop(); }
            finally { await folder.DeleteAsync(); }
        }
    }
}
