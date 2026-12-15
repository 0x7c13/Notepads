// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsIntegrationTests;
using Windows.Graphics.Display;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using WinUIEditor;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static partial class LongLineScrollPerformanceTests
{
    private const int WhitespaceBackgroundColour = 0xd23f9a;
    private const uint WhitespaceBackgroundPixel = 0xff9a3fd2;

    private static async Task CheckBackgroundParagraphAsync(StringBuilder log, string prefix)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 240, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        editor.SetWhitespaceBack(true, WhitespaceBackgroundColour);
        // Use the production loader to attach a document with optional style
        // storage. An ordinary SetText editor may carry generic style bytes.
        const string mixedText = "abc 中文 שלום עולם العربية 123 🙂 ";
        var body = string.Concat(Enumerable.Repeat(mixedText, 2000));
        var source = (prefix + body + "\n" + prefix).Replace('\n', '\r');
        var bytes = Encoding.UTF8.GetBytes(source);
        using (var stream = new MemoryStream(bytes, writable: false))
        using (var input = stream.AsInputStream())
            await editor.LoadUtf8Async(input, (ulong)bytes.Length, false);

        var previousContent = Window.Current.Content;
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            using var painted = new CorrectPaintLatch(editor, 64, 1);
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false),
                    actionBeginning: painted.Begin);
                await WaitForCorrectPreviewsAsync(log, "mixed-paragraph", editor, 64, painted.RequestQpc, 1, painted);
                var result = trace.Drain();
                Check(HasPhase(result, 35) && HasPhase(result, 18) && !HasPhase(result, 36),
                    "The mixed paragraph must be built on a worker and adopted without a foreground build.");
                Check(!HasPhase(result, 38), "Hidden whitespace must not paint the configured background.");
                var showTiming = new PaintTiming();
                await AfterPaintAsync(editor, () => editor.ViewWS = WhiteSpace.VisibleAlways, timing: showTiming);
                result = trace.Drain();
                Check(HasPhase(result, 38) && !HasPhase(result, 36),
                    "Showing whitespace must paint visible backgrounds without rebuilding the worker paragraph.");
                await CheckParagraphWhitespacePixelsAsync(log, view, visible: true);
                var deepSample = Encoding.UTF8.GetByteCount(mixedText) * 1000;
                var pan = editor.PointXFromPosition(editor.PositionFromLine(64) + deepSample) - 40;
                Check(pan > 10_000, "The whitespace fixture needs an offscreen sample far into the paragraph.");
                await AfterPaintAsync(editor, () => editor.XOffset = pan);
                Check(editor.XOffset == pan, "The whitespace fixture must reach the deep horizontal viewport.");
                await CheckParagraphWhitespacePixelsAsync(log, view, visible: true, sampleOffset: deepSample);
                await AfterPaintAsync(editor, () => editor.XOffset = 0);
                result = trace.Drain();
                Check(HasPhase(result, 38) && !HasPhase(result, 36),
                    "Horizontal panning must paint the new whitespace backgrounds using the same paragraph.");
                var hideTiming = new PaintTiming();
                await AfterPaintAsync(editor, () => editor.ViewWS = WhiteSpace.Invisible, timing: hideTiming);
                Check(!HasPhase(trace.Drain(), 38), "Hiding whitespace must stop painting the configured background.");
                await CheckParagraphWhitespacePixelsAsync(log, view, visible: false);
                log.AppendLine(FormattableString.Invariant(
                    $"OBS: mixed paragraph bytes={Encoding.UTF8.GetByteCount(body)} toggle-to-paint visible={PaintMilliseconds(showTiming):F2}ms hidden={PaintMilliseconds(hideTiming):F2}ms."));

                Check(NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0 && core.GetText() == source,
                    "Worker paragraphs must match synchronous caret geometry and preserve the document.");
            }
            finally { trace.Stop(); }
        }
        finally { Window.Current.Content = previousContent; }
    }

    private static async Task CheckTabWhitespaceBackgroundAsync(StringBuilder log)
    {
        using var core = new TextEditorCore { Width = 600, Height = 160, TextWrapping = TextWrapping.NoWrap, DisplayLineHighlighter = false };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        editor.Bidirectional = Bidirectional.L2r;
        editor.ViewWS = WhiteSpace.VisibleAlways;
        editor.TabDrawMode = TabDrawMode.LongArrow;
        editor.SetWhitespaceBack(true, WhitespaceBackgroundColour);
        editor.SetRepresentation("\t", "TAB");
        core.SetText("abc\tdef\nabc\tdef שלום");

        var previousContent = Window.Current.Content;
        try
        {
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            var firstTab = editor.PositionFromLine(0) + 3;
            var mixedTab = editor.PositionFromLine(1) + 3;
            var represented = await ReadWhitespaceCellPixelsAsync(view, firstTab, mixedTab);
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () => editor.ClearRepresentation("\t"));
                Check(HasPhase(trace.Drain(), 37), "The mixed row must still paint as a paragraph after clearing the Tab representation.");
            }
            finally { trace.Stop(); }
            var cleared = await ReadWhitespaceCellPixelsAsync(view, firstTab, mixedTab);
            Check(represented.All(pixel => pixel == WhitespaceBackgroundPixel) &&
                cleared.All(pixel => pixel != WhitespaceBackgroundPixel),
                $"Tab background must match across ordinary and paragraph rows: represented={represented[0]:X8}/{represented[1]:X8}, cleared={cleared[0]:X8}/{cleared[1]:X8}.");
            log.AppendLine($"PASS: Tab whitespace background matches in ordinary and paragraph rows (represented={represented[0]:X8}/{represented[1]:X8}, cleared={cleared[0]:X8}/{cleared[1]:X8}).");
        }
        finally { Window.Current.Content = previousContent; }
    }

    private static double PaintMilliseconds(PaintTiming timing) =>
        System.Diagnostics.Stopwatch.GetElapsedTime(timing.BeforeActionQpc, timing.PaintedQpc).TotalMilliseconds;

    private static async Task CheckParagraphWhitespacePixelsAsync(StringBuilder log, EditorBaseControl view, bool visible,
        int sampleOffset = 0)
    {
        var editor = view.Editor;
        var sampleStart = editor.PositionFromLine(64) + sampleOffset;
        var sample = await ReadWhitespaceCellPixelsAsync(view, sampleStart + 3,
            sampleStart + Encoding.UTF8.GetByteCount("abc 中文 שלום"), sampleStart + 2);
        // The Hebrew space lies between words in the same RTL run.
        var evidence = $"visible={visible} xOffset={editor.XOffset} LTR space={sample[0]:X8} RTL space={sample[1]:X8} adjacent letter={sample[2]:X8}";
        Check((sample[0] == WhitespaceBackgroundPixel) == visible && (sample[1] == WhitespaceBackgroundPixel) == visible &&
            sample[2] != WhitespaceBackgroundPixel, $"Paragraph whitespace background sample: {evidence}.");
        log.AppendLine($"PASS: Paragraph whitespace background pixels ({evidence}).");
    }

    private static async Task<uint[]> ReadWhitespaceCellPixelsAsync(EditorBaseControl view, params long[] positions)
    {
        var editor = view.Editor;
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(view);
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
        uint CellPixel(long position)
        {
            // Sample above the whitespace mark and away from the cell edges.
            var line = editor.LineFromPosition(position);
            var rowY = editor.PointYFromPosition(position) + editor.TextHeight(line) / 4.0;
            var y = checked((int)(rowY * bitmap.PixelHeight / (view.ActualHeight * scale)));
            var centre = (editor.PointXFromPosition(position) + editor.PointXFromPosition(position + 1)) / 2.0;
            var x = checked((int)(centre * bitmap.PixelWidth / (view.ActualWidth * scale)));
            Check(x >= 0 && x < bitmap.PixelWidth && y >= 0 && y < bitmap.PixelHeight,
                $"Whitespace sample ({x},{y}) must belong to the rendered editor at byte {position}.");
            return BitConverter.ToUInt32(pixels, checked((y * bitmap.PixelWidth + x) * 4));
        }
        return positions.Select(CellPixel).ToArray();
    }

    private static async Task CheckImplicitRestoreRepairsAsync(StringBuilder log, string prefix)
    {
        var failures = new List<Exception>();
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
        foreach (var scenario in new[] { "failure-4", "failure-1", "failure-2", "edit", "style" })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            editor.PhasesDraw = phases;
            editor.BufferedDraw = false;
            editor.StyleClearAll();
            core.SetText(prefix);
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
            await SettleAsync();
            var mutation = scenario is "edit" or "style";
            var bodyLength = mutation ? 1024 * 1024 : 96 * 1024;
            var source = new string('a', bodyLength) + "\n" + prefix;
            var expected = source.Replace('\n', '\r');
            NativeMethods.PauseWorkers(1);
            NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 1);
            var trace = EditorUiTrace.Start();
            var passed = false;
            try
            {
                if (!mutation)
                    NativeMethods.FailBackgroundStages(editor.DirectPointer, scenario == "failure-4" ? 4U : scenario == "failure-1" ? 1U : 2U);
                var requestQpc = (ulong)System.Diagnostics.Stopwatch.GetTimestamp();
                core.SetText(source);
                // Clear ClearAll's width intent without changing the already
                // visible scrollbar: a widen tick must not rescue lost redraws.
                editor.ScrollWidth = 2_000_000;
                Check((NativeMethods.ActivityState(editor.DirectPointer) & (8 | 16)) == 0,
                    "Implicit repair must start without a pending width measurement.");
                view.RestoreViewport(0, -1, 0, 0, false);
                if (mutation)
                {
                    var copying = System.Diagnostics.Stopwatch.StartNew();
                    ulong progress;
                    do
                    {
                        progress = NativeMethods.SnapshotCopyProgress(editor.DirectPointer, 0);
                        if ((uint)progress > 0 && (uint)progress < (progress >> 32)) break;
                        await Task.Delay(2);
                    } while (copying.Elapsed < TimeSpan.FromSeconds(5));
                    Check(view.IsViewportRestorePending && (progress >> 32) == (ulong)bodyLength &&
                        (uint)progress > 0 && (uint)progress < bodyLength,
                        $"Implicit {scenario} repair requires an unvalidated partial snapshot while restore waits.");
                    if (scenario == "edit")
                    {
                        editor.InsertText(700_000, "changed");
                        expected = expected.Insert(700_000, "changed");
                    }
                    else
                    {
                        editor.StartStyling(700_000, 0);
                        editor.SetStyling(1, 1);
                        Check(editor.GetStyleAt(700_000) == 1,
                            "The style-repair fixture must publish a real style change.");
                    }
                    Check((NativeMethods.ActivityState(editor.DirectPointer) & (8 | 16)) == 0,
                        "The chosen insertion or uniform-metric restyle must not schedule a width repair.");
                    NativeMethods.PauseWorkers(0);
                }
                NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while ((view.IsViewportRestorePending ||
                    (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0 ||
                    (NativeMethods.ActivityState(editor.DirectPointer) & 512) != 0 ||
                    NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 0) < requestQpc) &&
                    watch.Elapsed < TimeSpan.FromSeconds(10))
                    await Task.Delay(5);
                Check(!view.IsViewportRestorePending &&
                    (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 &&
                    (NativeMethods.ActivityState(editor.DirectPointer) & 512) == 0 &&
                    NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 0) >= requestQpc,
                    $"Implicit {scenario} repair must wake restore and stop layout work: pending={view.IsViewportRestorePending}, " +
                    $"state={NativeMethods.LeadingPaintState(editor.DirectPointer, 0)}, activity={NativeMethods.ActivityState(editor.DirectPointer)}, " +
                    $"layouts={NativeMethods.LayoutStatus(editor.DirectPointer)}, copy={NativeMethods.SnapshotCopyProgress(editor.DirectPointer, 0)}, " +
                    $"painted={NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 0) >= requestQpc} ({phases}).");
                var observed = trace.Drain();
                var exercisedWork = observed.Dropped == 0 && HasPhase(observed, 15) && (mutation || HasPhase(observed, 21));
                if (!exercisedWork)
                {
                    log.AppendLine($"Implicit trace diagnostic: scenario={scenario}, phases={phases}, dropped={observed.Dropped}, publish={CountPhase(observed, 15)}, exact={CountPhase(observed, 21)}, rebuild={CountPhase(observed, 3)}, adopt={CountPhase(observed, 18)}, tsf={CountPhase(observed, 31)}, automation={CountPhase(observed, 32)}.");
                    try
                    {
                        using var stream = new System.IO.MemoryStream();
                        using var writer = new System.Text.Json.Utf8JsonWriter(stream);
                        writer.WriteStartObject();
                        observed.Write(writer);
                        writer.WriteEndObject();
                        writer.Flush();
                        log.AppendLine(Encoding.UTF8.GetString(stream.ToArray()));
                    }
                    catch (Exception diagnosticError)
                    {
                        log.AppendLine($"Implicit trace diagnostic serialization failed: {diagnosticError}");
                    }
                }
                Check(exercisedWork,
                    "Implicit repair must actually exercise background work and, on failure, exact fallback.");
                Check(editor.CurrentPos == 0 && editor.Anchor == 0 && editor.XOffset == 0 &&
                    core.GetText() == expected && NativeMethods.CompareGeometry(editor.DirectPointer, 0) == 0,
                    "Implicit repair must preserve logical caret, viewport, bytes and current geometry.");
                passed = true;
            }
            catch (Exception error)
            {
                failures.Add(new InvalidOperationException($"Implicit repair {scenario} ({phases}) failed.", error));
            }
            finally
            {
                NativeMethods.FailBackgroundStages(editor.DirectPointer, 0);
                NativeMethods.SnapshotCopyChunkLimit(editor.DirectPointer, 0);
                NativeMethods.PauseWorkers(0);
                try { trace.Stop(); }
                finally { Window.Current.Content = null; }
            }
            if (passed)
                log.AppendLine($"PASS: implicit caret-zero restore repairs {scenario} without a scrollbar resize ({phases}).");
        }
        if (failures.Count != 0)
            throw new AggregateException($"Implicit restore repairs failed in {failures.Count} scenario(s).", failures);
    }

    private static async Task CheckImplicitCaretZeroRtlRestoreAsync(StringBuilder log, string prefix)
    {
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
        foreach (var workerEligible in new[] { false, true })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            editor.PhasesDraw = phases;
            editor.BufferedDraw = false;
            var text = new string('\u05d0', 40 * 1024) + "\n" + prefix;
            if (workerEligible)
            {
                var bytes = Encoding.UTF8.GetBytes(text.Replace('\n', '\r'));
                using var stream = new MemoryStream(bytes, writable: false);
                using var input = stream.AsInputStream();
                await editor.LoadUtf8Async(input, (ulong)bytes.Length, false);
            }
            else core.SetText(text);
            var expected = core.GetText();
            Check(editor.Bidirectional == Bidirectional.L2r && editor.CurrentPos == 0,
                "The implicit-restore fixture requires default LTR paragraph direction and caret zero.");
            var previousContent = Window.Current.Content;
            view.RestoreViewport(0, -1, 0, 0, false);
            if (!workerEligible) NativeMethods.PauseWorkers(1);
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () => Window.Current.Content = core, TimeSpan.FromSeconds(30));
                await EnsureWindowVisibleAsync(view);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while ((view.IsViewportRestorePending ||
                    (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0 ||
                    (NativeMethods.ActivityState(editor.DirectPointer) & 512) != 0) &&
                    watch.Elapsed < TimeSpan.FromSeconds(10))
                    await Task.Delay(10);
                // Observe settlement before querying coordinates, so the assertion
                // cannot itself promote a deferred row and hide a missing repair.
                Check(!view.IsViewportRestorePending &&
                    (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 &&
                    (NativeMethods.ActivityState(editor.DirectPointer) & 512) == 0 &&
                    NativeMethods.LeadingPaintState(editor.DirectPointer, 0) == 0,
                    "The RTL first row must complete exact layout and its implicit restore.");
                var result = trace.Drain();
                Check(workerEligible ?
                    HasPhase(result, 35) && HasPhase(result, 18) && !HasPhase(result, 36) :
                    HasPhase(result, 36) && !HasPhase(result, 35) && !HasPhase(result, 18),
                    $"The implicit restore must use the expected paragraph build path (worker={workerEligible}).");
                var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
                var right = (view.ActualWidth - (FindFollowupScrollBar(view, "VerticalScrollBar")?.ActualWidth ?? 0)) * scale;
                var caretX = editor.PointXFromPosition(0);
                Check(editor.XOffset > 0 && caretX >= 0 && caretX < right,
                    $"Implicit caret-zero restore must reveal the visual RTL caret: x={caretX}, offset={editor.XOffset}, right={right} ({phases}).");
                Check(editor.CurrentPos == 0 && editor.Anchor == 0 && core.GetText() == expected &&
                    NativeMethods.CompareGeometry(editor.DirectPointer, 0) == 0,
                    "Implicit RTL repair must preserve logical caret, bytes and exact paragraph geometry.");
            }
            finally
            {
                trace.Stop();
                NativeMethods.PauseWorkers(0);
                Window.Current.Content = previousContent;
            }
            log.AppendLine($"PASS: implicit caret-zero restore reveals a long RTL first row ({phases}, worker={workerEligible}).");
        }
    }

    private static async Task CheckImplicitCaretZeroWithoutPreviewAsync(StringBuilder log, string prefix)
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
            // The whole row is eligible but never reaches the preview's target
            // width. Hold the scrollbar extent fixed to avoid an incidental
            // layout repaint rescuing a restore that Full forgot to wake.
            core.SetText(new string('\u200b', 32 * 1024) + "\n" + prefix);
            var expected = core.GetText();
            editor.ScrollWidth = 2_000_000;
            view.RestoreViewport(0, -1, 0, 0, false);
            var trace = EditorUiTrace.Start();
            try
            {
                await AfterPaintAsync(editor, () => Window.Current.Content = core, TimeSpan.FromSeconds(30));
                await EnsureWindowVisibleAsync(view);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while ((view.IsViewportRestorePending ||
                    (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) != 0 ||
                    (NativeMethods.ActivityState(editor.DirectPointer) & 512) != 0) &&
                    watch.Elapsed < TimeSpan.FromSeconds(10))
                    await Task.Delay(10);
                var observed = trace.Drain();
                var counts = CountLayouts(observed);
                Check(observed.Dropped == 0 && counts.Previews == 0 && counts.Adoptions == 1 && !HasPhase(observed, 21),
                    "The no-prefix fixture must finish through background Full adoption without a foreground promotion.");
                Check(!view.IsViewportRestorePending &&
                    (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 &&
                    (NativeMethods.ActivityState(editor.DirectPointer) & 512) == 0 &&
                    NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 0) != 0 && editor.XOffset == 0,
                    "Full adoption without a prefix must retry and paint the pending implicit restore.");
                Check(editor.CurrentPos == 0 && editor.Anchor == 0 && core.GetText() == expected &&
                    NativeMethods.CompareGeometry(editor.DirectPointer, 0) == 0,
                    "No-prefix implicit restoration must preserve caret, bytes and exact final geometry.");
            }
            finally
            {
                try { trace.Stop(); }
                finally { Window.Current.Content = null; }
            }
            log.AppendLine($"PASS: implicit caret-zero restore wakes after Full adoption without a preview ({phases}).");
        }
    }

    private static async Task CheckNonzeroSavedOffsetsAsync(StringBuilder log, string prefix)
    {
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
        foreach (var scenario in new[] { "shallow", "deep", "old-x", "beyond-end", "eof", "caret",
            "single-shallow", "single-deep", "caret-pair", "annotation" })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            editor.PhasesDraw = phases;
            editor.BufferedDraw = false;
            var single = scenario.StartsWith("single-", StringComparison.Ordinal) || scenario == "annotation";
            var longRows = single ? 1 : scenario == "caret-pair" ? 2 : 3;
            var exactWorkset = single || scenario == "caret-pair";
            core.SetText(prefix + MakeDistinctLines(longRows, 96 * 1024) + (scenario == "eof" ? "" : prefix));
            if (scenario == "annotation")
            {
                editor.AnnotationSetText(64, "one annotation\nsecond annotation");
                editor.AnnotationVisible = AnnotationVisible.Standard;
            }
            var expected = core.GetText();
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
            if (scenario is "shallow" or "eof" or "single-shallow" or "single-deep" or "caret-pair" or "annotation")
            {
                await AfterPaintAsync(editor, () => editor.ScrollWidth = 1);
                await SettleAsync();
                Check(FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Collapsed,
                    "The saved-X fixture must begin without a horizontal scrollbar.");
            }
            if (scenario == "old-x")
                await AfterPaintAsync(editor, () => editor.XOffset = 200_000);
            var requested = scenario is "deep" or "single-deep" or "annotation" ? 200_000 : scenario == "beyond-end" ? 2_000_000 : 2_000;
            var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
            var caret = scenario is "caret" or "caret-pair" ? editor.PositionFromLine(65) + 600 : 0;
            NativeMethods.PauseWorkers(1);
            var trace = EditorUiTrace.Start();
            try
            {
                if (caret != 0) editor.SetSelection(caret, caret);
                var target = scenario == "eof" ? editor.LineCount - 1 : 64;
                await AfterPaintAsync(editor, () => view.RestoreViewport(requested / scale, target, 0, 0, false),
                    acceptsPaint: () => !view.IsViewportRestorePending && editor.FirstVisibleLine > 0 && editor.XOffset == requested);
                var actualTop = editor.FirstVisibleLine;
                Check(scenario == "eof" ? actualTop < 64 : actualTop == 64,
                    "Saved-X restoration must clamp its physical anchor against the arranged viewport.");
                Check(FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Visible,
                    "A saved nonzero X must publish a usable horizontal canvas while geometry is pending.");
                foreach (var line in Enumerable.Range(64, longRows))
                {
                    var state = NativeMethods.LeadingPaintState(editor.DirectPointer, line);
                    Check(exactWorkset || (scenario == "caret" && line == 65) ? state == 0 : (state & 1) != 0,
                        "Only the visible interior-caret row should require exact geometry during saved-X restoration.");
                }
                var first = trace.Drain();
                Check(first.Dropped == 0 && CountLayouts(first).Adoptions == 0 &&
                    (caret != 0 ? CountLayouts(first).Rebuilds >= 1 : !HasPhase(first, 21)),
                    "A saved-X restore must not synchronously finish unqueried pending long rows.");
                // Subscribe before a fresh repaint at the final clamped top.
                // EOF can gain a display row when the scrollbar appears.
                using var painted = new CorrectPaintLatch(editor, 64, longRows, viewportTop: actualTop);
                await AfterPaintAsync(editor, () => editor.XOffset = requested - 1, actionBeginning: painted.Begin);
                var covering = scenario is not ("deep" or "beyond-end");
                if (covering)
                    await WaitForCorrectPreviewsAsync(log, "saved-x/" + scenario + "/" + phases, editor, 64,
                        painted.RequestQpc, longRows, painted);
                else
                    Check(Enumerable.Range(64, longRows).All(line => (NativeMethods.LeadingPaintState(editor.DirectPointer, line) & 4) != 0),
                        "A deep saved offset outside the bounded prefix must defer safely while Full is paused.");
                var pending = trace.Drain();
                Check(pending.Dropped == 0 && !HasPhase(pending, 21) && CountLayouts(pending).Adoptions == 0,
                    "Pending saved-X repaint must not promote unrelated complete physical lines.");
                NativeMethods.PauseWorkers(0);
                await WaitForFullWidthAsync(log, "background/saved-x-" + scenario, editor, trace,
                    expectedAdoptions: exactWorkset ? 0 : scenario == "caret" ? 2 : 3);
                if (!covering)
                    await WaitForCorrectPreviewsAsync(log, "saved-x/full-" + scenario + "/" + phases, editor, 64,
                        painted.RequestQpc, longRows, painted);
                Check(editor.FirstVisibleLine == actualTop && editor.XOffset == requested - 1 &&
                    !view.IsViewportRestorePending && editor.Selections == 1 &&
                    editor.CurrentPos == caret && editor.Anchor == caret && core.GetText() == expected,
                    "Full must preserve the saved absolute LTR offset, anchor and normalized bytes.");
                if (scenario == "eof")
                {
                    var vertical = FindFollowupScrollBar(view, "VerticalScrollBar");
                    Check(vertical != null && Math.Abs(vertical.Value - vertical.Maximum) <= 1,
                        "The EOF anchor must remain at the bottom after scrollbar layout and Full.");
                }
                foreach (var line in Enumerable.Range(64, longRows))
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Saved-X background geometry must match the exact layout at every byte.");
            }
            finally
            {
                NativeMethods.PauseWorkers(0);
                try { trace.Stop(); }
                finally { Window.Current.Content = null; }
            }
            log.AppendLine($"PASS: saved-X {scenario} preserves fallback/preview, caret and EOF behavior ({phases}).");
        }
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
            await CheckSavedOffsetScrollbarRetryAsync(log, prefix, phases);
    }

    private static async Task CheckSavedOffsetScrollbarRetryAsync(StringBuilder log, string prefix, PhasesDraw phases)
    {
        await WaitForWorkersAsync();
        using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
        var view = (EditorBaseControl)((Grid)core.Content).Children[0];
        var editor = view.Editor;
        editor.CaretPeriod = 0;
        editor.PhasesDraw = phases;
        editor.BufferedDraw = false;
        core.SetText(prefix + MakeDistinctLines(1, 96 * 1024) + "Short\nShort\n" +
            MakeDistinctLines(1, 96 * 1024) + prefix);
        var expected = core.GetText();
        await AfterPaintAsync(editor, () => Window.Current.Content = core);
        await EnsureWindowVisibleAsync(view);
        await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
        await AfterPaintAsync(editor, () => editor.ScrollWidth = 1);
        await SettleAsync();
        Check(FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Collapsed,
            "The retry fixture must start without a horizontal scrollbar.");
        var scale = DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
        var lineHeight = editor.TextHeight(0) / scale;
        // Keep useful text height even with expanded 16-17 DIP scrollbars.
        // The second long row is separated by two short physical rows.
        core.Height = 4 * lineHeight;
        var steps = 0;
        async Task PaintHeightAsync(int pixels)
        {
            Check(++steps <= 2 * editor.TextHeight(0) + 8, "The retry fixture did not find the second-row boundary.");
            await AfterPaintAsync(editor, () =>
            {
                core.Height += pixels / scale;
                core.UpdateLayout();
                editor.XOffset = editor.XOffset == 0 ? 1 : 0;
            });
        }
        await PaintHeightAsync(0);
        while (NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 3) != 0) await PaintHeightAsync(-1);
        do { await PaintHeightAsync(1); }
        while (NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 3) == 0);
        await PaintHeightAsync(1);
        NativeMethods.PauseWorkers(1);
        var trace = EditorUiTrace.Start();
        try
        {
            await AfterPaintAsync(editor, () => view.RestoreViewport(2_000 / scale, 64, 0, 0, false),
                acceptsPaint: () => !view.IsViewportRestorePending && editor.FirstVisibleLine == 64);
            await WaitForLayoutQuiescenceAsync(editor);
            await WaitForWorkersAsync();
            var observed = trace.Drain();
            Check(observed.Dropped == 0 && HasPhase(observed, 21) && CountLayouts(observed).Adoptions == 0 &&
                CountLayouts(observed).Rebuilds >= 1 && editor.XOffset == 2_000 &&
                FindFollowupScrollBar(view, "HorizontalScrollBar")?.Visibility == Visibility.Visible &&
                NativeMethods.LeadingPaintState(editor.DirectPointer, 64) == 0 &&
                NativeMethods.LastCorrectLinePaint(editor.DirectPointer, 67) == 0 &&
                (NativeMethods.LayoutStatus(editor.DirectPointer) & uint.MaxValue) == 0 && core.GetText() == expected,
                "Scrollbar layout must re-evaluate two candidates as one and leave an exact row without orphaned jobs.");
            Check(NativeMethods.CompareGeometry(editor.DirectPointer, 64) == 0,
                "The single remaining row must retain exact geometry after the restore retry.");
        }
        finally
        {
            NativeMethods.PauseWorkers(0);
            try { trace.Stop(); }
            finally { Window.Current.Content = null; }
        }
        log.AppendLine($"PASS: saved-X scrollbar retry drops the second candidate and settles exact geometry ({phases}).");
    }

    private static async Task CheckMultipleStreamPreviewsAsync(StringBuilder log, string prefix)
    {
        foreach (var phases in new[] { PhasesDraw.One, PhasesDraw.Multiple })
        foreach (var covered in new[] { false, true })
        foreach (var unicode in new[] { false, true })
        foreach (var visibleCaret in new[] { false, true })
        {
            await WaitForWorkersAsync();
            using var core = new TextEditorCore { Width = 900, Height = 180, FontSize = 10, TextWrapping = TextWrapping.NoWrap };
            var view = (EditorBaseControl)((Grid)core.Content).Children[0];
            var editor = view.Editor;
            editor.CaretPeriod = 0;
            editor.PhasesDraw = phases;
            editor.BufferedDraw = false;
            var rows = MakeDistinctLines(3, 96 * 1024).Replace("é", "ee", StringComparison.Ordinal).Split('\n');
            if (unicode)
            {
                var head = string.Concat(Enumerable.Repeat("a\u0301\U0001F642 ", 16));
                for (var index = 0; index < 3; index++) rows[index] = head + rows[index][head.Length..];
            }
            core.SetText(prefix + string.Join('\n', rows) + prefix);
            var expected = core.GetText();
            var firstAnchor = editor.PositionFromLine(65) + 180;
            var secondAnchor = editor.PositionFromLine(65) + 280;
            var secondCaret = visibleCaret ? editor.PositionFromLine(65) + 600 : editor.Length - 1;
            // Stream anchors introduce breaks inside/near the clip. An optional
            // second caret on row 65 must keep that row exact, independently.
            editor.SetSelection(0, firstAnchor);
            // Mount among short rows before making the additional caret main.
            // Otherwise the constructor's implicit caret restore prewarms 65/66.
            view.RestoreViewport(0, 0, 0, 0, false);
            await AfterPaintAsync(editor, () => Window.Current.Content = core);
            await EnsureWindowVisibleAsync(view);
            await AfterPaintAsync(editor, () => editor.ScrollWidth = 2_000_000);
            Check(editor.FirstVisibleLine == 0 && Enumerable.Range(64, 3).All(line =>
                NativeMethods.LastCorrectLinePaint(editor.DirectPointer, line) == 0),
                "Multi-stream setup must leave all target long rows cold before changing the main caret.");
            NativeMethods.PauseWorkers(1);
            var trace = EditorUiTrace.Start();
            try
            {
                if (covered)
                {
                    using var setup = new CorrectPaintLatch(editor, 64, 3);
                    await AfterPaintAsync(editor, () => view.RestoreViewport(0, 64, 0, 0, false), actionBeginning: setup.Begin);
                    await WaitForCorrectPreviewsAsync(log, "multi-stream/setup", editor, 64, setup.RequestQpc, 3, setup);
                    var setupTrace = trace.Drain();
                    Check(setupTrace.Dropped == 0 && CountLayouts(setupTrace).Adoptions == 0,
                        "Covered multi-stream setup must retain paused pending previews.");
                }
                using var painted = new CorrectPaintLatch(editor, 64, 3);
                await AfterPaintAsync(editor, () =>
                {
                    editor.AddSelection(secondCaret, secondAnchor);
                    if (covered)
                    {
                        editor.XOffset = 200;
                    }
                    else view.RestoreViewport(0, 64, 0, 0, false);
                }, actionBeginning: painted.Begin);
                await WaitForCorrectPreviewsAsync(log, "multi-stream/" + covered + "/" + unicode + "/" + phases,
                    editor, 64, painted.RequestQpc, 3, painted);
                Check(editor.Selections == 2 && editor.GetSelectionNCaret(0) == 0 &&
                    editor.GetSelectionNAnchor(0) == firstAnchor && editor.GetSelectionNCaret(1) == secondCaret &&
                    editor.GetSelectionNAnchor(1) == secondAnchor && Enumerable.Range(64, 3).All(line =>
                        NativeMethods.LeadingPaintState(editor.DirectPointer, line) == (visibleCaret && line == 65 ? 0 : 3)),
                    $"Multiple stream selections must preserve every endpoint and covered text while Full is paused: " +
                    $"covered={covered} unicode={unicode} visibleCaret={visibleCaret} phases={phases} count={editor.Selections} " +
                    $"caret0={editor.GetSelectionNCaret(0)}/0 anchor0={editor.GetSelectionNAnchor(0)}/{firstAnchor} " +
                    $"caret1={editor.GetSelectionNCaret(1)}/{secondCaret} anchor1={editor.GetSelectionNAnchor(1)}/{secondAnchor} " +
                    $"states={string.Join(',', Enumerable.Range(64, 3).Select(line => NativeMethods.LeadingPaintState(editor.DirectPointer, line)))}.");
                var pending = trace.Drain();
                Check(pending.Dropped == 0 && (visibleCaret ? CountLayouts(pending).Rebuilds >= 1 : !HasPhase(pending, 21)) &&
                    CountLayouts(pending).Adoptions == 0,
                    "Multiple stream ranges must not force unrelated visible rows into synchronous full geometry.");
                var main = editor.MainSelection;
                NativeMethods.PauseWorkers(0);
                await WaitForFullWidthAsync(log, "background/multi-stream", editor, trace, expectedAdoptions: visibleCaret ? 2 : 3);
                Check(editor.FirstVisibleLine == 64 && editor.XOffset == (covered ? 200 : 0) &&
                    editor.Selections == 2 && editor.MainSelection == main && editor.GetSelectionNCaret(0) == 0 &&
                    editor.GetSelectionNAnchor(0) == firstAnchor && editor.GetSelectionNCaret(1) == secondCaret &&
                    editor.GetSelectionNAnchor(1) == secondAnchor && core.GetText() == expected,
                    "Full must preserve all stream ranges, their main selection, viewport and normalized bytes.");
                foreach (var line in Enumerable.Range(64, 3))
                    Check(NativeMethods.CompareGeometry(editor.DirectPointer, line) == 0,
                        "Multi-stream ASCII/UTF-8 geometry must match exact layout at every byte.");
            }
            finally
            {
                NativeMethods.PauseWorkers(0);
                try { trace.Stop(); }
                finally { Window.Current.Content = null; }
            }
            log.AppendLine($"PASS: multi-stream covered={covered} unicode={unicode} visibleCaret={visibleCaret} keeps correct previews and exact final geometry ({phases}).");
        }
    }

    private static ScrollBar FindFollowupScrollBar(DependencyObject root, string name)
    {
        if (root is ScrollBar scroll && scroll.Name == name) return scroll;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindFollowupScrollBar(VisualTreeHelper.GetChild(root, index), name) is { } found) return found;
        return null;
    }
}
