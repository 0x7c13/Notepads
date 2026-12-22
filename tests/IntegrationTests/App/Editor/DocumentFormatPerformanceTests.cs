// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.IO;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using NotepadsWorkspaceTests;
using Windows.Storage;

namespace NotepadsEditorTests;

// Opt-in. Time the product's open path, then wait for a painted trailing edit.
// Fixture generation, verification and teardown are outside the measured spans.
internal static class DocumentFormatPerformanceTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        await PerformanceTestWindow.WaitForForegroundAsync("--document-format-performance");
        await using var host = await FeatureTestHost.CreateAsync();
        host.Page.TestController.StopSessionBackup();
        await host.Page.TestController.WaitForRestorationCheckpointAsync();
        host.Page.TestController.IsBackupEnabled = false;
        var utf8 = new UTF8Encoding(false);
        await MeasureAsync(host, log, "notes.txt", utf8, "本地记录 🌿\n", 100);
        await MeasureAsync(host, log, "library.py", utf8, "# 区域\ndef process(rows):\n    return [str(x) for x in rows if x is not None]\n\n", 12000);
        await MeasureAsync(host, log, "prices.csv", new UTF8Encoding(true), "A-01,\"绿茶, 大杯\",杭州,16.80\r\n", 50000);
        await MeasureAsync(host, log, "events.log", utf8, "2026-12-17T02:10:11Z [INFO] state=OK note=处理完成 🌿 path=/api/preview/record/20261217\r\n", 200000);
        await MeasureAsync(host, log, "wide.json", utf8, "[42,\"中国\",\"café\",\"👩‍💻\"],", 45000);
        await MeasureAsync(host, log, "manifest.ini", Encoding.BigEndianUnicode, "[Display]\r\nTitle=本地 🌿\r\n", 15000);
        await MeasureAsync(host, log, "report.md", utf8, "## 旅行计划\n\n- [ ] 東京\n- [x] 上海\n\n", 2000);
        await MeasureAsync(host, log, "cjk.txt", utf8, "中", 350_000, measureDeletion: true);
        // Vary identifiers so long lines exercise the width cache with distinct content.
        await MeasureAsync(host, log, "indexed.json", utf8, "", 24000,
            recordFactory: i => FormattableString.Invariant($"{{\"id\":{i},\"city\":\"上海{i}\",\"v\":\"👩‍💻-café\"}},"));
        await MeasureAsync(host, log, "schema.sql", Encoding.Unicode, "", 12000,
            recordFactory: i => FormattableString.Invariant($"INSERT INTO 月报 VALUES ({i}, '부산', 'München');\r"));
        await MeasureAsync(host, log, "routes.ts", utf8, "", 16000,
            recordFactory: i => FormattableString.Invariant($"export const route{i} = (id: number) => '/item/{i}/' + id;\n"));
        // Same size class, but the numeric prefixes and text vary across
        // records. Do not assume two different fields have equal widths.
        await MeasureAsync(host, log, "shuffled.json", utf8, "", 24000,
            recordFactory: i => FormattableString.Invariant($"{{\"seq\":{(i * 7919) % 99991},\"name\":\"東京{i * 83:X}\",\"v\":\"🍎-Łódź\"}},"));
        MeasureBackspace(log, "ASCII", new string('a', 1_000_000));
        MeasureBackspace(log, "CJK", new string('中', 350_000));
        await MeasureJoinAsync(host, log, 600);
        await MeasureJoinAsync(host, log, 1200);
        await MeasureJoinAsync(host, log, 200, 60 * 1024);
        await MeasureJoinAsync(host, log, 4096, 1024);
        await MeasureJoinAsync(host, log, 12000, 100);
    }

    private static bool Ready(FeatureTestHost host, TextEditor editor) =>
        host.Page.IsEnabled && editor.TestNativeCore.IsLoaded && editor.IsPresentationEnabled && editor.CanExecuteSourceCommand;

    private static async Task MeasureJoinAsync(FeatureTestHost host, StringBuilder log, int rows, int width = 0)
    {
        var segments = new string[rows];
        for (var i = 0; i < rows; i++) segments[i] = ("segment" + i).PadRight(width, (char)('a' + i % 26));
        var file = await host.Folder.CreateFileAsync($"join-{rows}.txt", CreationCollisionOption.FailIfExists);
        var source = string.Join("\n", segments);
        var joined = string.Join(" ", segments);
        await FileIO.WriteBytesAsync(file, Encoding.UTF8.GetBytes(source));
        SessionTestProtocol.Check(await host.Page.OpenFileAsync(file), "Open join fixture");
        var editor = (TextEditor)host.Core.GetSelectedReadyEditor();
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        await WorkspaceTestUI.UntilAsync(() => Ready(host, editor), "Join editor ready");
        await editor.TestStopFileChecksAsync();
        core.Focus(Windows.UI.Xaml.FocusState.Programmatic);
        await WorkspaceTestUI.UntilAsync(() => native.Focus, "Join requires a focused editor for CoreText");
        await EditorTestLayout.AfterPaintAsync(native, core.SelectAll);
        using var process = Process.GetCurrentProcess();
        var initialBytes = process.PrivateMemorySize64;
        var before = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        await EditorTestLayout.AfterPaintAsync(native, core.TestJoinLines, TimeSpan.FromSeconds(60));
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        process.Refresh();
        var cpu = (process.TotalProcessorTime - before).TotalMilliseconds;
        var retained = process.PrivateMemorySize64 - initialBytes;
        var actions = native.UndoActions;
        SessionTestProtocol.Check(core.GetText() == joined && core.GetSelectedText() == joined, "Joined text and selection");
        SessionTestProtocol.Check(await host.Page.TestSaveDocumentAsync(editor), "Save joined lines");
        await using (var disk = await file.OpenStreamForReadAsync())
            SessionTestProtocol.Check(Convert.ToHexString(await SHA256.HashDataAsync(disk)) ==
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined))), "Joined file bytes");
        log.AppendLine(FormattableString.Invariant($"JOIN rows={rows} width={width} paintMs={elapsed:F2} cpuMs={cpu:F2} privateDelta={retained} undoActions={actions}"));
        if (width != 0)
        {
            core.Undo();
            SessionTestProtocol.Check(core.GetText() == source.Replace('\n', '\r'), "Undo the entire join in one step");
            core.Redo();
            SessionTestProtocol.Check(core.GetText() == joined, "Redo the entire join in one step");
        }
        await editor.WaitForDocumentOperationsAsync();
        await host.Page.TestCloseTabAsync(host.Core.GetTab(editor));
        await editor.DisposalCompletion;
    }

    // Synchronous work on an unattached control includes caret layout but
    // excludes file I/O and painting. Compare with the visible cjk.txt run.
    private static void MeasureBackspace(StringBuilder log, string script, string text)
    {
        using var core = new TextEditorCore();
        var native = core.TestFeatureNative;
        native.SetText(text);
        native.SetEmptySelection(native.Length);
        native.DeleteBack();
        var before = native.Length;
        const int count = 12;
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++) native.DeleteBack();
        var finished = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(start, finished).TotalMilliseconds;
        log.AppendLine(FormattableString.Invariant($"BACKSPACE_QPC {script} begin={start} end={finished}"));
        var stride = Encoding.UTF8.GetByteCount(text.AsSpan(0, 1));
        SessionTestProtocol.Check(native.Length == before - count * stride && native.CurrentPos == native.Length,
            "Trailing backspace " + script);
        log.AppendLine(FormattableString.Invariant(
            $"BACKSPACE {script} bytes={before} count={count} totalMs={elapsed:F3}"));
    }

    private static async Task MeasureAsync(FeatureTestHost host, StringBuilder log, string name, Encoding encoding,
        string record, int count, bool measureDeletion = false, Func<int, string> recordFactory = null)
    {
        var file = await host.Folder.CreateFileAsync(name, CreationCollisionOption.FailIfExists);
        var json = name.EndsWith(".json", StringComparison.Ordinal);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var output = await file.OpenStreamForWriteAsync())
        {
            using var writer = new StreamWriter(output, encoding);
            if (json) writer.Write('[');
            for (var i = 0; i < count; i++) writer.Write(recordFactory?.Invoke(i) ?? record);
            // The deletion probe must end in the same character as its body.
            if (!measureDeletion) await writer.WriteAsync(json ? "[]]" : "END");
        }
        long bytes;
        using (var input = await file.OpenStreamForReadAsync())
        {
            bytes = input.Length;
            var buffer = new byte[65536];
            int read;
            while ((read = await input.ReadAsync(buffer)) > 0) digest.AppendData(buffer, 0, read);
        }
        digest.AppendData(encoding.GetBytes(" "));
        using var process = Process.GetCurrentProcess();
        var openCpuStart = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        var openBegin = start;
        SessionTestProtocol.Check(await host.Page.OpenFileAsync(file), "Open " + name);
        var editor = (TextEditor)host.Core.GetSelectedReadyEditor();
        await WorkspaceTestUI.UntilAsync(() => Ready(host, editor), "Interactive " + name);
        var ready = Stopwatch.GetTimestamp();
        process.Refresh();
        var openCpu = (process.TotalProcessorTime - openCpuStart).TotalMilliseconds;
        var open = Stopwatch.GetElapsedTime(openBegin, ready).TotalMilliseconds;
        var native = editor.TestNativeCore.TestFeatureNative;
        await editor.TestStopFileChecksAsync();
        process.Refresh();
        var jumpCpuStart = process.TotalProcessorTime;
        start = Stopwatch.GetTimestamp();
        var jumpBegin = start;
        await EditorTestLayout.AfterPaintAsync(native, () => native.GotoPos(native.Length), TimeSpan.FromSeconds(60));
        var jumpPainted = Stopwatch.GetTimestamp();
        var end = Stopwatch.GetElapsedTime(jumpBegin, jumpPainted).TotalMilliseconds;
        process.Refresh();
        var jumpCpu = (process.TotalProcessorTime - jumpCpuStart).TotalMilliseconds;
        log.AppendLine(FormattableString.Invariant($"OPEN_CPU {name} ms={openCpu:F2}"));
        log.AppendLine(FormattableString.Invariant($"OPEN_QPC {name} begin={openBegin} end={ready} frequency={Stopwatch.Frequency}"));
        log.AppendLine(FormattableString.Invariant($"JUMP_CPU {name} ms={jumpCpu:F2}"));
        log.AppendLine(FormattableString.Invariant($"JUMP_QPC {name} begin={jumpBegin} end={jumpPainted} frequency={Stopwatch.Frequency}"));
        var length = native.Length;
        if (measureDeletion)
        {
            const int repetitions = 6;
            var stride = encoding.GetByteCount(record);
            SessionTestProtocol.Check(length == count * stride && native.CurrentPos == length,
                $"Visible {name} starts at byte {native.CurrentPos} of {length}, expected {count * stride}");
            var duration = 0.0;
            for (var i = 1; i <= repetitions; i++)
            {
                start = Stopwatch.GetTimestamp();
                await EditorTestLayout.AfterPaintAsync(native, native.DeleteBack, TimeSpan.FromSeconds(60));
                duration += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                SessionTestProtocol.Check(native.Length == length - i * stride && native.CurrentPos == native.Length,
                    $"Visible backspace {i} in {name} reached byte {native.CurrentPos} of {native.Length}, expected {length - i * stride}");
            }
            log.AppendLine(FormattableString.Invariant(
                $"VISIBLE_BACKSPACE {name} count={repetitions} totalMs={duration:F3}"));
            // Consecutive deletions can coalesce. Restore the original for the disk check below.
            for (var i = 0; i < repetitions && native.Length < length; i++)
                await EditorTestLayout.AfterPaintAsync(native, native.Undo, TimeSpan.FromSeconds(60));
            SessionTestProtocol.Check(native.Length == length && native.CurrentPos == length, "Restore " + name);
        }
        var timing = new EditorTestLayout.PaintTiming();
        start = Stopwatch.GetTimestamp();
        await EditorTestLayout.AfterPaintAsync(native, () => editor.TypeText(" "), TimeSpan.FromSeconds(60), timing);
        var edit = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        SessionTestProtocol.Check(native.CurrentPos == length + 1, "Trailing edit " + name);
        process.Refresh();
        var memory = process.PrivateMemorySize64;
        if (name is "indexed.json" or "shuffled.json")
        {
            // Appending replaces the LineLayout. Sample successive frames,
            // then remove the probe bytes before hashing the saved document.
            const int countEdits = 8;
            var cpuBefore = process.TotalProcessorTime;
            var paints = new double[countEdits];
            var firstInput = 0L;
            var lastPaint = 0L;
            var actions = 0.0;
            for (var i = 0; i < countEdits; i++)
            {
                var sample = new EditorTestLayout.PaintTiming();
                await EditorTestLayout.AfterPaintAsync(native, () => editor.TypeText("7"), TimeSpan.FromSeconds(60), sample);
                SessionTestProtocol.Check(native.CurrentPos == length + i + 2, "Typing in " + name);
                if (i == 0) firstInput = sample.BeforeActionQpc;
                lastPaint = sample.PaintedQpc;
                actions += Ms(sample.BeforeActionQpc, sample.AfterActionQpc);
                paints[i] = Ms(sample.BeforeActionQpc, sample.PaintedQpc);
            }
            process.Refresh();
            var cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            log.AppendLine(FormattableString.Invariant($"TYPING_QPC {name} begin={firstInput} end={lastPaint} actionsMs={actions:F3}"));
            Array.Sort(paints);
            log.AppendLine(FormattableString.Invariant(
                $"TYPING {name} count={countEdits} medianMs={(paints[3] + paints[4]) / 2:F2} maxMs={paints[^1]:F2} cpuMs={cpuMs:F2}"));
            for (var i = 0; i < countEdits; i++)
                await EditorTestLayout.AfterPaintAsync(native, native.DeleteBack, TimeSpan.FromSeconds(60));
            SessionTestProtocol.Check(native.CurrentPos == length + 1, "Remove typing probe " + name);
        }
        using var observer = new SessionPerformanceTests.PerformanceObserver();
        // Hooks mark the final path check after encoding and the local commit.
        // The duration meter also covers provider completion and publication.
        var previousLocation = DocumentFileWriter.TestTransactionLocation;
        var previousCommit = DocumentFileWriter.TestLocalCommit;
        long candidate = 0, committed = 0;
        DocumentFileWriter.TestTransactionLocation = path => { candidate = Stopwatch.GetTimestamp(); return previousLocation?.Invoke(path) ?? path; };
        DocumentFileWriter.TestLocalCommit = target => { committed = Stopwatch.GetTimestamp(); previousCommit?.Invoke(target); };
        start = Stopwatch.GetTimestamp();
        try
        {
            SessionTestProtocol.Check(await host.Page.TestSaveDocumentAsync(editor), "Save " + name);
        }
        finally
        {
            DocumentFileWriter.TestTransactionLocation = previousLocation;
            DocumentFileWriter.TestLocalCommit = previousCommit;
        }
        var saved = Stopwatch.GetTimestamp();
        var save = Stopwatch.GetElapsedTime(start, saved).TotalMilliseconds;
        log.AppendLine(FormattableString.Invariant($"SAVE_QPC {name} begin={start} end={saved} candidate={candidate} committed={committed}"));
        static double Ms(long from, long to) => from == 0 || to == 0 ? -1 : Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;
        log.AppendLine(FormattableString.Invariant(
            $"STAGES {name} actionMs={Ms(timing.BeforeActionQpc, timing.AfterActionQpc):F3} paintFromStartMs={Ms(timing.BeforeActionQpc, timing.PaintedQpc):F3} resumeMs={Ms(timing.PaintedQpc, timing.WaitResumedQpc):F3} toCandidateMs={Ms(start, candidate):F3} toCommitMs={Ms(candidate, committed):F3} afterCommitMs={Ms(committed, saved):F3}"));
        foreach (var (operation, duration) in observer.CopySavePhases().OrderBy(pair => pair.Key, StringComparer.Ordinal))
            log.AppendLine(FormattableString.Invariant($"SAVE_PHASE {name} {operation} ms={duration:F3}"));
        using (var input = await file.OpenStreamForReadAsync())
            SessionTestProtocol.Check(Convert.ToHexString(await SHA256.HashDataAsync(input)) == Convert.ToHexString(digest.GetHashAndReset()),
                "Only the trailing space changes on disk for " + name);
        log.AppendLine(FormattableString.Invariant(
            $"FORMAT {name} bytes={bytes} openMs={open:F2} endMs={end:F2} editMs={edit:F2} saveMs={save:F2} private={memory}"));
        await editor.WaitForDocumentOperationsAsync();
        await host.Page.TestCloseTabAsync(host.Core.GetTab(editor));
        await editor.DisposalCompletion;
    }
}
