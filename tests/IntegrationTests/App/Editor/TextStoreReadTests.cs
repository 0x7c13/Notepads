// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Controls.FindAndReplace;
using Windows.UI.Xaml.Controls;

namespace NotepadsEditorTests;

internal static class TextStoreReadTests
{
    private const int ProbeOpcode = 0x4e500007;
    private const int LockProbeOpcode = 0x4e500008;
    private const int BoundaryProbeOpcode = 0x4e500009;
    private const int DeferredProbeOpcode = 0x4e50000a;
    private const int TextOffset = 48;
    private const int RunsOffset = 2100;
    private const int ProbeBytes = 2380;
    private const int InvalidArgument = unchecked((int)0x80070057);
    private readonly record struct ReadResult(int Status, string Text, int RunCount, int RunUnits, int Next, int Type);

    public static async Task CheckDeferredDispatchAsync(StringBuilder log)
    {
        await CheckPostReviewTextStoreAsync(log);
        await CheckDocumentAttachmentCallbacksAsync(log);
        await CheckStickyStatusLifecycleAsync(log);
        Exception callbackFailure = null;
        try { await CheckAutocompleteCallbackDurationAsync(log); }
        catch (Exception error)
        {
            callbackFailure = error;
            log.AppendLine($"Autocomplete callback failure: HRESULT=0x{error.HResult:X8}, message={error.Message}");
        }
        try { await CheckNativeMemoryReviewAsync(log); }
        catch (Exception memoryFailure) when (callbackFailure != null) { throw new AggregateException(callbackFailure, memoryFailure); }
        if (callbackFailure != null) throw new InvalidOperationException("The secondary autocomplete lifetime fixture failed.", callbackFailure);
        await CheckExpiredOwnerAsync(log);
        await CheckRetiredEntriesAsync(log);
        await CheckRetiredTextServicesAsync(log);
        await CheckTextStoreGeometryOutputsAsync(log);
        await CheckShiftedRectangularInputAsync(log);
        await CheckReadOnlyCommandsAsync(log);
        await CheckNativeAdmissionAndPasteAsync(log);
        using (var malformedCore = new TextEditorCore())
        {
            var raw = new byte[512];
            Array.Fill(raw, (byte)0x80);
            var rawNative = ((WinUIEditor.EditorBaseControl)((Grid)malformedCore.Content).Children[0]).Editor;
            rawNative.AddTextFromBuffer(raw.Length, raw.AsBuffer());
            var results = await malformedCore.FindAllAsync(new SearchContext("\ufffd", useRegex: true), System.Threading.CancellationToken.None);
            Check(results.Summary.Status == WinUIEditor.EditorSearchStatus.Found && results.Rows.Count == raw.Length &&
                results.Rows[0].Start == 0 && results.Rows[^1].End == raw.Length && rawNative.Length == raw.Length,
                "Find All on an isolated continuation run keeps bounded snippets and original byte positions");
        }
        using (var retainedMenuCore = new TextEditorCore())
        {
            var menuView = (WinUIEditor.EditorBaseControl)((Grid)retainedMenuCore.Content).Children[0];
            var menuNative = menuView.Editor;
            retainedMenuCore.SetText("retained menu source");
            menuNative.SetSel(0, 0);
            Check(menuNative.PrivateLexerCall(0x4e50000c, 0) == 1, "The real retained fallback-menu Select All provider is invoked after terminal finalization");
            await retainedMenuCore.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            Check(menuNative.PrivateLexerCall(0x4e50000c, 1) == 1, "A retained fallback-menu callback cannot mutate its retired native selection");
        }
        const int lifecycleProbe = 0x4e50000b;
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "The editor suite provides a real loaded host for deferred TSF lifetime tests");
        var failures = new List<Exception>();
        foreach (var scenario in new[] { "normal", "hidden", "unloaded", "retry-hidden", "reentrant-hidden", "terminal" })
        {
            var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false };
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            var terminal = false;
            Windows.UI.Xaml.RoutedEventHandler unloaded = null;
            try
            {
                log.AppendLine("Deferred TSF scenario: " + scenario);
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => core.IsLoaded && view.IsLoaded && view.ActualHeight > 0,
                    "The deferred TSF fixture is attached and loaded: " + scenario);
                SetRaw(native, "deferred source");
                var initialCaret = native.CurrentPos;
                var initialAnchor = native.Anchor;
                Check(initialCaret == 0 && initialAnchor == 0,
                    "The deferred TSF write starts from an actual collapsed selection at byte zero: " + scenario);
                var revision = native.DocumentRevision;
                var selection = native.SelectionRevision;
                var mode = scenario == "normal" ? 0 : scenario == "retry-hidden" ? 5 : scenario == "reentrant-hidden" ? 7 : 3;
                Check(native.PrivateLexerCall(DeferredProbeOpcode, (ulong)mode) == 1,
                    "The real TSF probe arms its continuation before the lifetime transition: " + scenario);
                if (scenario == "terminal")
                {
                    core.Dispose();
                    Check(native.PrivateLexerCall(lifecycleProbe, 0) == 1,
                        "Permanent owner finalization cancels pending rights and stops/revokes the real queue timer");
                    terminal = true;
                    await core.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
                    Check(native.PrivateLexerCall(lifecycleProbe, 1) == 1,
                        "A queued tick cannot resurrect grants after owner disposal and finalization");
                    continue;
                }
                if (scenario is "hidden" or "retry-hidden")
                {
                    if (scenario == "retry-hidden")
                        await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                            () => native.PrivateLexerCall(DeferredProbeOpcode, 6) == 1,
                            "A real timer tick reaches pre-grant failure and retains its accepted retry.");
                    core.Visibility = Windows.UI.Xaml.Visibility.Collapsed;
                    core.UpdateLayout();
                    Check(native.PrivateLexerCall(lifecycleProbe, 2) == 1,
                        "The real hidden-control lifecycle pauses visual work before the continuation is released");
                    Check(native.PrivateLexerCall(DeferredProbeOpcode, 4) == 1,
                        "A hidden control retains its already armed text-service timer");
                }
                else if (scenario == "unloaded")
                {
                    var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    unloaded = (_, _) => delivered.TrySetResult();
                    view.Unloaded += unloaded;
                    host.Children.Remove(core);
                    core.UpdateLayout();
                    await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    view.Unloaded -= unloaded;
                    unloaded = null;
                    Check(!view.IsLoaded && native.PrivateLexerCall(DeferredProbeOpcode, 4) == 1,
                        "The actual Unloaded handler preserves the accepted continuation while the control remains detached");
                }
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                    () => native.PrivateLexerCall(DeferredProbeOpcode, 1) == 2,
                    "The actual UI timer settles accepted rights and permits a fresh synchronous read: " + scenario);
                var actualRevision = native.DocumentRevision;
                var actualSelection = native.SelectionRevision;
                var actualCaret = native.CurrentPos;
                var actualAnchor = native.Anchor;
                var actualLock = view.HasTextStoreLock;
                var actualText = core.GetText();
                log.AppendLine($"Deferred TSF result: scenario={scenario}, textMatches={actualText == "xdeferred source"}, " +
                    $"expectedUtf16Length={"xdeferred source".Length}, actualUtf16Length={actualText.Length}, documentBytes={native.Length}, " +
                    $"documentRevisionBefore={revision}, documentRevisionAfter={actualRevision}, selectionRevisionBefore={selection}, selectionRevisionAfter={actualSelection}, " +
                    $"initialCaret={initialCaret}, initialAnchor={initialAnchor}, caret={actualCaret}, anchor={actualAnchor}, hasTextStoreLock={actualLock}, codePage={native.CodePage}, readOnly={native.ReadOnly}, " +
                    $"coreLoaded={core.IsLoaded}, viewLoaded={view.IsLoaded}, coreVisible={core.Visibility}, viewVisible={view.Visibility}, enabled={core.IsEnabled}.");
                // Insertion can move the caret directly without invalidating its
                // separate selection stamp. Verify the real resulting endpoints.
                Check(core.GetText() == "xdeferred source" && native.DocumentRevision > revision &&
                    native.CurrentPos == 1 && native.Anchor == 1 && !view.HasTextStoreLock,
                    "A real deferred TSF write edits exactly once, updates source/selection, and releases its lock: " + scenario);
                if (scenario == "reentrant-hidden")
                    Check(view.Visibility == Windows.UI.Xaml.Visibility.Collapsed,
                        "A real drain callback hides its loaded owner before a later tick completes the pre-grant retry");
            }
            catch (Exception error)
            {
                log.AppendLine($"Deferred TSF failure: scenario={scenario}, type={error.GetType().FullName}, HRESULT=0x{error.HResult:X8}, message={error.Message}");
                failures.Add(new InvalidOperationException("Deferred TSF scenario failed: " + scenario, error));
            }
            finally
            {
                if (unloaded != null) view.Unloaded -= unloaded;
                if (!terminal) native.PrivateLexerCall(DeferredProbeOpcode, 2);
                host.Children.Remove(core);
                core.Dispose();
            }
        }
        if (failures.Count != 0) throw new AggregateException("One or more real deferred TSF scenarios failed.", failures);
        log.AppendLine("PASS: actual TSF continuation survives hidden/unloaded/paused and reentrant-hide retries, permits fresh reads, and terminates with its disposed owner.");
    }

    private static async Task CheckTextStoreGeometryOutputsAsync(StringBuilder log)
    {
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "Raw text geometry output checks have the real panel host");
        using var core = new TextEditorCore { Width = 220, Height = 100, IsHitTestVisible = false, TextWrapping = Windows.UI.Xaml.TextWrapping.NoWrap };
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        try
        {
            host.Children.Add(core);
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                "Raw geometry output fixture is actually loaded");
            await EditorTestLayout.AfterPaintAsync(native, () =>
            {
                core.SetText(new StringBuilder().Insert(0, "visible row\r", 100).ToString());
                native.GotoPos(0);
                native.FirstVisibleLine = 0;
            });
            Check(native.PrivateLexerCall(0x4e50000e, 3) == 1 && !view.HasTextStoreLock,
                "Actual visible/clipped/offscreen/empty-viewport/failing raw geometry publishes outputs only on success");
        }
        finally { host.Children.Remove(core); }
        log.AppendLine("PASS: real raw text geometry keeps successful clipping and clears all failure outputs inside its COM exception fence.");
    }

    private static async Task CheckShiftedRectangularInputAsync(StringBuilder log)
    {
        var host = (Panel)Windows.UI.Xaml.Window.Current.Content;
        using var core = new TextEditorCore
        {
            Width = 360, Height = 120, IsHitTestVisible = false, DisplayLineNumbers = false,
            FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas"),
            TextWrapping = Windows.UI.Xaml.TextWrapping.NoWrap, RightToLeftReadingOrder = false
        };
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        try
        {
            host.Children.Add(core);
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                "The rectangle uses measured editor geometry.");
            var oldTabWidth = native.TabWidth;
            try
            {
                native.TabWidth = 4;
                foreach (var scalar in new[] { "中", "é", "😀" })
                foreach (var upward in new[] { false, true })
                {
                    await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("abcdeXfoo\rabcdeXfoo"));
                    native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                    native.RectangularSelectionAnchor = upward ? 16 : 5;
                    native.RectangularSelectionCaret = upward ? 5 : 16;
                    var change = await core.ReplaceAllAsync(new SearchContext("e", matchCase: true), scalar);
                    Check(change.MatchCount == 2 && native.Selections == 2 && !native.SelectionEmpty,
                        "Replace the character before both rectangular spans.");
                    core.TestIndentation(remove: true);
                    var first = native.GetSelectionNCaret(upward ? 1 : 0);
                    var second = native.GetSelectionNCaret(upward ? 0 : 1) - native.PositionFromLine(1);
                    Check(native.SelectionEmpty && first == 4 && second == 4,
                        $"Shift+Tab must stop before {scalar}, upward={upward}, offsets={first}/{second}.");
                    core.TypeText("Q");
                    Check(core.GetText() == $"abcdQ{scalar}Xfoo\rabcdQ{scalar}Xfoo",
                        "Both rectangular insertions preserve complete UTF-8 characters.");
                    core.Undo();
                    Check(core.GetText() == $"abcd{scalar}Xfoo\rabcd{scalar}Xfoo", "Undo both insertions together.");
                    core.Undo();
                    Check(core.GetText() == "abcdeXfoo\rabcdeXfoo", "The replacement still has its own undo step.");
                }
            }
            finally { native.TabWidth = oldTabWidth; }
            foreach (var wrap in new[] { Windows.UI.Xaml.TextWrapping.NoWrap, Windows.UI.Xaml.TextWrapping.Wrap })
            foreach (var mainFirst in new[] { false, true })
            {
                await EditorTestLayout.AfterPaintAsync(native, () =>
                {
                    core.TextWrapping = wrap;
                    core.SetText("catfoo\rdogbar");
                });
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = mainFirst ? 13 : 3;
                native.RectangularSelectionCaret = mainFirst ? 3 : 13;
                var top = mainFirst ? 1 : 0;
                var bottom = 1 - top;
                Check(native.Selections == 2 && native.GetSelectionNStart(top) == 3 && native.GetSelectionNEnd(top) == 6 &&
                    native.GetSelectionNStart(bottom) == 10 && native.GetSelectionNEnd(bottom) == 13,
                    "Both rows initially select columns three through six.");
                var result = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "C");
                Check(result.MatchCount == 1 && core.GetText() == "Cfoo\rdogbar" && native.Selections == 2 &&
                    native.GetSelectionNStart(top) == 1 && native.GetSelectionNEnd(top) == 4 &&
                    native.GetSelectionNStart(bottom) == 8 && native.GetSelectionNEnd(bottom) == 11,
                    "Only the first selected span moves to a new column.");
                core.TypeText("X");
                Check(core.GetText() == "CX\rdogX",
                    $"Each row inserts at its own start. Got '{core.GetText()}' with {wrap}, mainFirst={mainFirst}.");
                // Each row keeps its own mapped column. Navigation and history
                // must use the post-paste corners, including the earlier row's shift.
                Check(native.SelectionMode == WinUIEditor.SelectionMode.Thin && native.Selections == 2 &&
                    native.MainSelection == (mainFirst ? top : bottom) &&
                    native.GetSelectionNCaret(top) == 2 && native.GetSelectionNCaret(bottom) == 7 &&
                    native.RectangularSelectionAnchor == (mainFirst ? 7 : 2) &&
                    native.RectangularSelectionCaret == (mainFirst ? 2 : 7),
                    $"Check independent bounds and row carets. Got {native.RectangularSelectionAnchor}/{native.RectangularSelectionCaret}, main={native.MainSelection}, carets={native.GetSelectionNCaret(0)}/{native.GetSelectionNCaret(1)}, {wrap}, mainFirst={mainFirst}.");
                core.Undo();
                Check(core.GetText() == "Cfoo\rdogbar", "One undo removes the rectangular input alone.");

                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("aaaXend\rbbbXend\rcccXend"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = mainFirst ? 20 : 3;
                native.RectangularSelectionCaret = mainFirst ? 3 : 20;
                Check(native.Selections == 3 && native.GetSelectionNStart(1) == 11 && native.GetSelectionNEnd(1) == 12,
                    "The middle row initially selects X.");
                var collapsed = await core.ReplaceAllAsync(new SearchContext("bbbX", matchCase: true), "q");
                Check(collapsed.MatchCount == 1 && native.Selections == 3 && native.GetSelectionNStart(1) == 8 &&
                    native.GetSelectionNEnd(1) == 8, "The middle span collapses before the replacement.");
                core.TypeText("Z");
                Check(core.GetText() == "aaaZend\rZqend\rcccZend" && native.Selections == 3 &&
                    native.GetSelectionNCaret(native.MainSelection) == (mainFirst ? 4 : 18),
                    $"A collapsed middle caret retains its mapped column with {wrap}, mainFirst={mainFirst}.");
                core.Undo();
                Check(core.GetText() == "aaaXend\rqend\rcccXend", "The three row edits undo together.");

                if (wrap != Windows.UI.Xaml.TextWrapping.Wrap) continue;
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("dogbar\rcatfoo"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = mainFirst ? 13 : 3;
                native.RectangularSelectionCaret = mainFirst ? 3 : 13;
                var prefix = new string('x', 120) + " abcdefghij";
                var revision = native.DocumentRevision;
                Task<WinUIEditor.EditorSearchResult> pending = null;
                await EditorTestLayout.AfterPaintAsync(native,
                    () => pending = core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), prefix),
                    TimeSpan.FromSeconds(20), acceptsPaint: () => native.DocumentRevision != revision && !native.ReadOnly);
                Check((await pending).MatchCount == 1 && native.WrapCount(1) > 1 && native.Selections == 2 &&
                    native.GetSelectionNStart(top) == 3 && native.GetSelectionNEnd(top) == 6 &&
                    native.GetSelectionNStart(bottom) == 7 + prefix.Length && native.GetSelectionNEnd(bottom) == 10 + prefix.Length,
                    "The second selected span must move onto a real soft row.");
                core.TypeText("X");
                Check(core.GetText() == "dogX\r" + prefix + "X", "A wrapped replacement must leave every prefix byte intact.");
                core.Undo();
                Check(core.GetText() == "dogbar\r" + prefix + "foo", "Undo restores the wrapped row spans.");
                core.Redo();
                Check(core.GetText() == "dogX\r" + prefix + "X", "Redo restores both insertions on the intended rows.");
            }

            // Measure the actual soft break so the selected xxx straddles
            // it after the prefix grows, regardless of the monitor DPI.
            await EditorTestLayout.AfterPaintAsync(native, () => core.SetText(new string('x', 160)));
            var columns = 1;
            while (columns < 160 && native.PointYFromPosition(columns) == native.PointYFromPosition(0)) columns++;
            Check(columns > 6 && columns < 160, "Measure a wrapped row in the test viewport.");
            var growing = new string('x', columns - 1);
            foreach (var first in new[] { false, true })
            {
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("dogxxx\rcatxxx"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = first ? 13 : 3;
                native.RectangularSelectionCaret = first ? 3 : 13;
                var result = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), growing);
                Check(result.MatchCount == 1 && native.Selections == 2, "The prefix grows before the second span.");
                // Type without waiting for the first paint of the new document.
                core.TypeText("X");
                Check(core.GetText() == "dogX\r" + growing + "X", "Input replaces the entire span across the soft break.");
                core.Undo();
                Check(core.GetText() == "dogxxx\r" + growing + "xxx" &&
                    native.PointYFromPosition(7 + growing.Length) < native.PointYFromPosition(9 + growing.Length),
                    "Undo restores the three characters on opposite sides of a real soft break.");
            }

            await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("dogxxx\rCat\rpigxxx"));
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 3;
            native.RectangularSelectionCaret = 17;
            Check(native.Selections == 3 && native.GetSelectionNStart(1) == 10 && native.GetSelectionNEnd(1) == 10,
                "The short middle row has only an end-of-line caret.");
            var middle = new string('x', columns);
            var expanded = await core.ReplaceAllAsync(new SearchContext("Ca", matchCase: true), middle);
            Check(expanded.MatchCount == 1, "Grow the middle row across a soft break.");
            core.TypeText("X");
            Check(core.GetText() == "dogX\r" + middle + "tX\rpigX",
                "The middle caret must not be projected onto the following line before paint.");

            core.TextWrapping = Windows.UI.Xaml.TextWrapping.NoWrap;
            foreach (var mainFirst in new[] { false, true })
            foreach (var overtype in new[] { false, true })
            {
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("aaaXend\rbbbXend\rcccXend"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = mainFirst ? 20 : 3;
                native.RectangularSelectionCaret = mainFirst ? 3 : 20;
                var result = await core.ReplaceAllAsync(new SearchContext("bbbX", matchCase: true), "qABCDEא");
                Check(result.MatchCount == 1 && native.Selections == 3 &&
                    native.GetSelectionNStart(1) == 8 && native.GetSelectionNEnd(1) == 8,
                    "The middle range collapses before a mixed-script replacement.");
                native.Overtype = overtype;
                try { Check(native.PrivateLexerCall(0x4e50000e, 23) == 1, "Type at the mapped caret."); }
                finally { native.Overtype = false; }
                var expected = overtype ? "aaaXend\rXABCDEאend\rcccXend" : "aaaXend\rXqABCDEאend\rcccXend";
                Check(core.GetText() == expected,
                    $"Type at the mapped mixed-script caret, mainFirst={mainFirst}, overtype={overtype}: {core.GetText()}");
                core.Undo();
                Check(core.GetText() == "aaaXend\rqABCDEאend\rcccXend", "Undo restores a collapsed mixed-script row.");
            }
            await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("abc אבג def"));
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 8;
            Check(native.Selections == 2, "The mixed row contains two separate selected islands.");
            var merged = await core.ReplaceAllAsync(new SearchContext("abc אבג", matchCase: true), "q");
            Check(merged.MatchCount == 1 && native.SelectionStart == 0 && native.SelectionEnd == 0,
                "Both islands collapse to the same insertion point.");
            Check(native.PrivateLexerCall(0x4e50000e, 23) == 1, "Type after merging selected islands.");
            Check(core.GetText() == "Xq def" && native.Selections == 1 && native.CurrentPos == 1,
                $"Merged islands receive one character and advance one caret: {core.GetText()}");
            core.Undo();
            Check(core.GetText() == "q def", "One undo restores the mixed row before typing.");
            foreach (var command in new[] { "delete", "backspace", "duplicate", "backtab", "line-end" })
            {
                var prefix = command == "backtab" ? "        " : "zz";
                var suffix = command == "line-end" ? " def\rnext" : " def";
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText(prefix + "abc אבג" + suffix));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = prefix.Length + 1;
                native.RectangularSelectionCaret = prefix.Length + 8;
                var hit = await core.ReplaceAllAsync(new SearchContext(command == "line-end" ? "abc אבג def" : "abc אבג", matchCase: true),
                    command == "line-end" ? "" : "q");
                Check(hit.MatchCount == 1 && native.SelectionEmpty && native.Selections == 2 &&
                    native.GetSelectionNCaret(0) == prefix.Length && native.GetSelectionNCaret(1) == prefix.Length,
                    $"Both islands must reach the same physical caret before {command}.");
                var before = core.GetText();
                switch (command)
                {
                    case "backspace": native.DeleteBack(); break;
                    case "duplicate": native.SelectionDuplicate(); break;
                    case "backtab":
                        native.TabIndents = true;
                        native.Indent = 4;
                        native.UseTabs = false;
                        native.BackTab();
                        break;
                    default: native.Clear(); break;
                }
                var expected = command switch
                {
                    "backspace" => "zq def",
                    "duplicate" => "zzq def\rzzq def",
                    "backtab" => "    q def",
                    "line-end" => "zz\rnext",
                    _ => "zz def"
                };
                Check(core.GetText() == expected, $"Apply {command} once per caret: {core.GetText()}");
                if (command != "line-end")
                {
                    core.Undo();
                    Check(core.GetText() == before, $"One undo reverses {command}.");
                }
            }
            foreach (var upward in new[] { false, true })
            {
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("aaaXXX\rcatXXX\rdogXXX"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = upward ? 20 : 3;
                native.RectangularSelectionCaret = upward ? 3 : 20;
                var expandedPrefix = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "CCCCCCCCCC");
                var joined = await core.ReplaceAllAsync(new SearchContext("\rdog", matchCase: true), "Z");
                Check(expandedPrefix.MatchCount == 1 && joined.MatchCount == 1 && native.Selections == 3,
                    "The joined plain row contains two shifted selected spans.");
                Check(native.PrivateLexerCall(0x4e50000e, 23) == 1 && core.GetText() == "aaaX\rCCCCCCCCCCXZ",
                    $"Insert at the leftmost selected edge on a joined row, upward={upward}: {core.GetText()}");
                core.Undo();
                Check(core.GetText() == "aaaXXX\rCCCCCCCCCCXXXZXXX", "Undo restores both joined spans.");

                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("aaaX1Y\rbbbX1Y"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = upward ? 13 : 3;
                native.RectangularSelectionCaret = upward ? 3 : 13;
                var splitRows = await core.ReplaceAllAsync(new SearchContext("1", matchCase: true), "\r");
                Check(splitRows.MatchCount == 2 && native.Selections == 2 && core.GetText() == "aaaX\rY\rbbbX\rY",
                    "Both mapped spans now contain a physical line break.");
                core.TypeText("Z");
                Check(core.GetText() == "aaaZ\rbbbZ", $"Keep unselected prefixes after splitting both spans, upward={upward}: {core.GetText()}");
                core.Undo();
                Check(core.GetText() == "aaaX\rY\rbbbX\rY", "Undo restores both split spans.");
                core.Undo();
                Check(core.GetText() == "aaaX1Y\rbbbX1Y", "Undo the newline replacement separately.");

                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("abc def\rabc אבג def"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = upward ? 16 : 1;
                native.RectangularSelectionCaret = upward ? 1 : 16;
                Check(native.Selections == 3, "A plain row and two bidi islands form three ranges.");
                var crossLine = await core.ReplaceAllAsync(new SearchContext("bc def\rabc ", matchCase: true), "q");
                var island = await core.ReplaceAllAsync(new SearchContext("ג", matchCase: true), "q");
                Check(crossLine.MatchCount == 1 && island.MatchCount == 1 && core.GetText() == "aqאבq def" && native.SelectionEmpty,
                    $"Collapse the plain row and the first island together: {core.GetText()}");
                Check(native.PrivateLexerCall(0x4e50000e, 23) == 1 && core.GetText() == "aXqאבXq def" && native.Selections == 2,
                    $"Type once per distinct caret, upward={upward}: {core.GetText()}");
                core.Undo();
                Check(core.GetText() == "aqאבq def", "Undo both insertions together.");

                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("abc def\rabc אבג def"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = upward ? 16 : 1;
                native.RectangularSelectionCaret = upward ? 1 : 16;
                await core.ReplaceAllAsync(new SearchContext("abc א", matchCase: true), "QABCDE");
                await core.ReplaceAllAsync(new SearchContext("בג", matchCase: true), "Z");
                var mapped = core.GetText();
                Check(mapped == "abc def\rQABCDEZ def" && !native.SelectionEmpty && native.Selections == 3,
                    $"The first row remains selected above two collapsed islands: {mapped}");
                native.Overtype = true;
                try { Check(native.PrivateLexerCall(0x4e50000e, 23) == 1, "Overtype at mapped carets."); }
                finally { native.Overtype = false; }
                Check(core.GetText().EndsWith("\rXABCDEZ def", StringComparison.Ordinal),
                    $"Overtype only at the mapped row edge, upward={upward}: {core.GetText()}");
                core.Undo();
                Check(core.GetText() == mapped, "Undo preserves both rows after overtype.");
            }
            await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("abc אבג def"));
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 8;
            await core.ReplaceAllAsync(new SearchContext("abc א", matchCase: true), "QABCDE");
            await core.ReplaceAllAsync(new SearchContext("בג", matchCase: true), "Z");
            Check(native.Selections == 2 && native.SelectionEmpty && native.GetSelectionNCaret(0) != native.GetSelectionNCaret(1),
                "Two distinct rectangular carets remain on one physical line.");
            native.SelectionDuplicate();
            Check(core.GetText() == "QABCDEZ def\rQABCDEZ def", $"Duplicate each physical line once: {core.GetText()}");
            core.Undo();
            Check(core.GetText() == "QABCDEZ def", "Undo the duplicated line in one step.");

            var savedOptions = native.VirtualSpaceOptions;
            try
            {
                native.VirtualSpaceOptions = WinUIEditor.VirtualSpace.RectangularSelection;
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("aaaXXX\rcatY\rbbbXXX"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = 3;
                native.RectangularSelectionCaret = native.Length;
                Check(native.GetSelectionNCaretVirtualSpace(1) > 0, "The short middle span ends in virtual space.");
                await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "CCCCCCCCCC");
                Check(native.PrivateLexerCall(0x4e50000e, 23) == 1 && core.GetText() == "aaaX\rCCCCCCCCCCX\rbbbX",
                    $"A virtual end does not move the real selected start: {core.GetText()}");
                core.Undo();
                Check(core.GetText() == "aaaXXX\rCCCCCCCCCCY\rbbbXXX", "Undo virtual-ended input in one step.");
            }
            finally { native.VirtualSpaceOptions = savedOptions; }
            await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("abc def\rabc אבג def"));
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 16;
            await core.ReplaceAllAsync(new SearchContext("bc def\rabc ", matchCase: true), "q");
            await core.ReplaceAllAsync(new SearchContext("אבג", matchCase: true), "r");
            Check(core.GetText() == "aqr def" && native.Selections == 3 && native.SelectionEmpty,
                "The two collapsed islands now have a distinct adjacent caret.");
            native.Clear();
            Check(core.GetText() == "a def", "Delete preserves adjacent carets that coincide only after the first deletion.");
            core.Undo();
            Check(core.GetText() == "aqr def", "Undo restores both adjacent deleted characters.");
            await EditorTestLayout.AfterPaintAsync(native, () =>
            {
                core.RightToLeftReadingOrder = true;
                core.SetText("אאאאאא\rבא\rאאאאאא");
            });
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 6;
            native.RectangularSelectionCaret = 30;
            var rtl = await core.ReplaceAllAsync(new SearchContext("ב", matchCase: true), "אאאאאאאא");
            Check(rtl.MatchCount == 1 && native.Selections == 3 &&
                native.GetSelectionNStart(1) == native.GetLineEndPosition(1) && native.GetSelectionNEnd(1) == native.GetLineEndPosition(1),
                "The middle RTL row has a real end-of-line caret.");
            native.Overtype = true;
            try { Check(native.PrivateLexerCall(0x4e50000e, 23) == 1, "Overtype after growing a short RTL row."); }
            finally { native.Overtype = false; }
            Check(core.GetText() == "אאאX\rאאאאאאאאאX\rאאאX", $"Overtype preserves the mapped RTL line end: {core.GetText()}");
            core.RightToLeftReadingOrder = false;

            foreach (var prefix in new[] { "COMPUTER", "COMPUTERא" })
            foreach (var overtype in new[] { true, false })
            foreach (var mainFirst in new[] { false, true })
            {
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("dogxxx\rCat\rpigxxx"));
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = mainFirst ? 17 : 3;
                native.RectangularSelectionCaret = mainFirst ? 3 : 17;
                var result = await core.ReplaceAllAsync(new SearchContext("Ca", matchCase: true), prefix);
                var lineEnd = native.GetLineEndPosition(1);
                Check(result.MatchCount == 1 && native.Selections == 3 &&
                    native.GetSelectionNStart(1) == lineEnd && native.GetSelectionNEnd(1) == lineEnd,
                    "The short row's mapped caret follows the expanded prefix to the line end.");
                if (overtype)
                {
                    native.Overtype = true;
                    try { Check(native.PrivateLexerCall(0x4e50000e, 23) == 1, "Direct rectangular overtype."); }
                    finally { native.Overtype = false; }
                }
                else core.TypeText("X");
                Check(core.GetText() == $"dogX\r{prefix}tX\rpigX",
                    $"Preserve the mapped line end, overtype={overtype}, mainFirst={mainFirst}, actual={core.GetText()}");
                core.Undo();
                Check(core.GetText() == $"dogxxx\r{prefix}t\rpigxxx", "Undo restores only the three row edits.");
                core.Redo();
                Check(core.GetText() == $"dogX\r{prefix}tX\rpigX", "Redo preserves the unselected prefix.");
            }
            foreach (var capture in new ulong[] { 15, 16, 18, 19 })
            foreach (var replacement in new[] { "elephant", "elephant\rnew" })
            {
                // A newline forces whole-document publication. The short,
                // line-preserving case takes the incremental path.
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("cat\rblue\rred"));
                var pending = core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), replacement);
                Check(native.ReadOnly, "The gesture begins under the replacement lease.");
                native.SetSel(4, capture == 15 ? 8 : 9);
                Check(native.PrivateLexerCall(0x4e50000e, capture) == 1, "Start a captured selection or pending drag.");
                Check((await pending).MatchCount == 1 &&
                    native.SelectionStart == replacement.Length + 1 && native.SelectionEnd == replacement.Length + (capture == 15 ? 5 : 6),
                    "Publication maps the live gesture selection.");
                Check(native.PrivateLexerCall(0x4e50000e, 17) == 1, "A late drag move and release preserve the mapped selection.");
            }

            await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("cat\rblue\rred"));
            native.SetSel(4, 8);
            Check(native.PrivateLexerCall(0x4e50000e, 15) == 1, "Start capture before the regex command owns the selection.");
            var regex = await core.ReplaceAllAsync(new SearchContext("cat", useRegex: true), "elephant");
            Check(regex.MatchCount == 1 && native.PrivateLexerCall(0x4e50000e, 17) == 1,
                "A late release also preserves the selection published by regex replacement.");
        }
        finally { host.Children.Remove(core); }
        log.AppendLine("PASS: rectangular input after Replace All honors independently shifted rows in both directions.");
    }

    private static async Task CheckNativeAdmissionAndPasteAsync(StringBuilder log)
    {
        var view = new WinUIEditor.EditorBaseControl();
        var native = view.Editor;
        try
        {
            Check(native.PrivateLexerCall(0x4e50000e, 2) == 1,
                "Actual raw/managed lexer policy and locked completion-payload ownership contracts hold");
            foreach (var mode in new[] { 0, 1, 2, 3, 4, 5, 6, 7 })
            {
                log.AppendLine("Native fake DataPackage paste scenario: " + mode);
                Check(native.PrivateLexerCall(0x4e50000e, (ulong)(100 + mode)) == 1,
                    "The actual native paste coroutine starts with fake clipboard content");
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                    () => native.PrivateLexerCall(0x4e50000e, 200) == 1,
                    "Actual native paste content/admission completes: " + mode);
            }
            var text = native.GetText(native.Length);
            var revision = native.DocumentRevision;
            var caret = native.CurrentPos;
            var anchor = native.Anchor;
            var wrongThread = false;
            await Task.Run(() =>
            {
                try { native.PasteText("wrong thread"); }
                catch (Exception error) when (error.HResult == unchecked((int)0x8001010e)) { wrongThread = true; }
            });
            Check(wrongThread && native.GetText(native.Length) == text && native.DocumentRevision == revision &&
                native.CurrentPos == caret && native.Anchor == anchor,
                "Public PasteText rejects the actual background caller before touching document or selection");
        }
        finally
        {
            try { native.PrivateLexerCall(0x4e50000b, 0); }
            finally { GC.KeepAlive(view); }
        }
        log.AppendLine("PASS: direct/async native paste admission, actual non-text/fake text clipboard payloads, and raw lexer/queued notification contracts.");
    }

    private static async Task CheckRetiredTextServicesAsync(StringBuilder log)
    {
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "Terminal text-service fixtures have a real loaded panel host");
        foreach (var mode in new[] { 0, 1 })
        {
            using var core = new TextEditorCore { Width = 180, Height = 80, IsHitTestVisible = false };
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            try
            {
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                    "Terminal text-service fixture is actually loaded: " + mode);
                await EditorTestLayout.AfterPaintAsync(native, () => core.SetText("geometry fixture"));
                log.AppendLine("Terminal text-service probe: " + (mode == 0 ? "captured CoreText delegates" : "raw reentrant READWRITE grant"));
                Check(native.PrivateLexerCall(0x4e50000e, (ulong)mode) == 1 && !view.HasTextStoreLock && !view.IsComposing &&
                    native.PrivateLexerCall(0x4e50000b, 1) == 1,
                    "Live positive and late rejected text-service operations retain exact document/selection state and finish their real retired session: " + mode);
            }
            finally { host.Children.Remove(core); }
        }
        log.AppendLine("PASS: captured late CoreText delegates and retained raw TSF writes reject terminal retirement; original granted-session cleanup and composition end remain available.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WinUIEditor.Editor CreateRetainedEditor()
    {
        var owner = new WinUIEditor.EditorBaseControl();
        owner.Editor.SetText("expired owner");
        return owner.Editor;
    }

    private static async Task CheckExpiredOwnerAsync(StringBuilder log)
    {
        const int ownerAliveProbe = 0x4e50000d;
        var editor = CreateRetainedEditor();
        for (var attempt = 0; attempt < 8 && editor.PrivateLexerCall(ownerAliveProbe, 0) != 0; ++attempt)
        {
            // Keep the UI apartment free while managed/native finalizers retire
            // the owner. The probe reads the actual native weak reference.
            await Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); });
            await Windows.UI.Xaml.Window.Current.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
        }
        Check(editor.PrivateLexerCall(ownerAliveProbe, 0) == 0,
            "The retained Editor fixture has an expired native owner, rather than a live finalized control");
        foreach (var action in new Action[] {
            () => _ = editor.Length, () => _ = editor.GetText(0), () => _ = editor.GetText(64),
            () => _ = editor.GetCurLine(0), () => _ = editor.GetCurLine(64), () => _ = editor.GetSelText(),
            () => _ = editor.StyleGetFont(0), () => editor.SetText("closed"), () => editor.SetSel(0, 0),
            () => editor.AddText(1, "x"), () => editor.GetTextWriteBuffer(8, new byte[8].AsBuffer()) })
        {
            var closed = false;
            try { action(); }
            catch (Exception error) when (error is ObjectDisposedException || error.HResult == unchecked((int)0x80000013)) { closed = true; }
            Check(closed, "Generated getters, early returns, metadata, byte buffers and mutators reject an expired owner with RO_E_CLOSED");
        }
        log.AppendLine("PASS: retained generated Editor methods reject an actually expired native owner without dereferencing a null weak target.");
    }

    private static void RecordPostReviewProbeProgress(string probe)
    {
        System.IO.File.AppendAllText(System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, "progress.txt"),
            "NATIVE PROBE: " + probe + Environment.NewLine);
    }

    private static async Task CheckPostReviewTextStoreAsync(StringBuilder log)
    {
        using var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false };
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "The post-review TSF fixture has a real panel host");
        try
        {
            host.Children.Add(core);
            core.UpdateLayout();
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => core.IsLoaded && view.IsLoaded && view.ActualHeight > 0,
                "The post-review TSF editor is attached before actual queue-timer work");
            RecordPostReviewProbeProgress("ENTER 0x4e50000f/32");
            Check(native.PrivateLexerCall(0x4e50000f, 32) == 1,
                "Actual surface retirement, popup cleanup before native-only teardown, nullable-root DPI subscriptions, reused autocomplete DPI and off-tree call-tip ownership are safe");
            RecordPostReviewProbeProgress("RETURN 0x4e50000f/32");
            RecordPostReviewProbeProgress("ENTER 0x4e50000e/9");
            Check(native.PrivateLexerCall(0x4e50000e, 9) == 1,
                "Actual OnLockGranted plus post-grant queue Start faults keep failure outputs neutral, retain notifications and never repeat a delivered grant");
            RecordPostReviewProbeProgress("RETURN 0x4e50000e/9");
            RecordPostReviewProbeProgress("ENTER 0x4e50000e/5");
            Check(native.PrivateLexerCall(0x4e50000e, 5) == 1,
                "Raw TSF failures retain HRESULT precedence with neutral outputs, empty-null deletions work, and a selection echo is consumed once");
            RecordPostReviewProbeProgress("RETURN 0x4e50000e/5");
            RecordPostReviewProbeProgress("ENTER 0x4e50000e/10");
            Check(native.PrivateLexerCall(0x4e50000e, 10) == 1,
                "Same-lock returned insertion endpoints do not inherit SetText echo correction, and codepage/attachment changes preserve real ACP indexes");
            RecordPostReviewProbeProgress("RETURN 0x4e50000e/10");
            Check(native.PrivateLexerCall(0x4e50000e, 11) == 1,
                "An actual post-commit scrollbar failure reconciles null/non-null attachments, ACP indexes, syntax, undo and versions");
            Check(native.PrivateLexerCall(0x4e50000e, 12) == 1,
                "Raw text/styled ranges preserve sentinel/padding contracts while malformed requests leave buffers and the document gap intact");
            Check(native.PrivateLexerCall(0x4e50000e, 13) == 1,
                "Actual CoreText focus callbacks cannot admit stale attachment or destructive-history operations after acquiring a read lease or switching documents");
            CheckPostReviewBufferArguments(native);
            CheckAdditionalBufferArguments(native);
            foreach (var text in new[] { "a", "abc\n中😀" })
            {
                core.SetText(text);
                foreach (var count in new[] { -1L, long.MinValue })
                {
                    // Keep the write target inside real storage so either an
                    // underflow or an unexpected copy changes a checked canary.
                    var storage = Enumerable.Repeat((byte)0x5a, 64).ToArray();
                    var buffer = storage.AsBuffer(8, 40);
                    Check(native.GetTextWriteBuffer(count, buffer) == 0 && storage.All(value => value == 0x5a),
                        "The raw text getter rejects a negative count without touching caller storage");
                    Check(native.GetCurLineWriteBuffer(count, buffer) == 0 && storage.All(value => value == 0x5a),
                        "The raw current-line getter rejects a negative count without touching caller storage");
                }
                foreach (var count in new[] { (1L << 32) + 3, long.MaxValue })
                {
                    var storage = Enumerable.Repeat((byte)0x5a, 64).ToArray();
                    var expected = Encoding.UTF8.GetBytes(text.Replace("\n", "\r"));
                    Check(native.GetTextWriteBuffer(count, storage.AsBuffer(8, 40)) == expected.Length &&
                        storage.Skip(8).Take(expected.Length).SequenceEqual(expected) && storage[8 + expected.Length] == 0 &&
                        storage.Take(8).Concat(storage.Skip(9 + expected.Length)).All(value => value == 0x5a),
                        "An oversized public text capacity preserves the full small document across pointer widths");
                    Array.Fill(storage, (byte)0x5a);
                    expected = Encoding.UTF8.GetBytes(native.GetCurLine(native.Length));
                    var caretOffset = native.CurrentPos - native.PositionFromLine(native.LineFromPosition(native.CurrentPos));
                    Check(native.GetCurLineWriteBuffer(count, storage.AsBuffer(8, 40)) == caretOffset &&
                        storage.Skip(8).Take(expected.Length).SequenceEqual(expected) && storage[8 + expected.Length] == 0 &&
                        storage.Take(8).Concat(storage.Skip(9 + expected.Length)).All(value => value == 0x5a),
                        "An oversized public line capacity preserves its bytes, terminator and caret result across pointer widths");
                }
                Check(native.GetTextWriteBuffer(long.MinValue, null) == native.Length &&
                    native.GetCurLineWriteBuffer(long.MinValue, null) == Encoding.UTF8.GetByteCount(native.GetCurLine(native.Length)),
                    "Raw null-buffer queries keep ignoring even a negative public count");
                foreach (var line in new[] { long.MaxValue, (long)int.MaxValue, -1L, long.MinValue, 1L << 32, -(1L << 32) })
                {
                    Check(native.GetLine(line) == string.Empty, "A public string line getter rejects an unrepresentable/out-of-range line before buffer allocation");
                    var buffer = new byte[] { 0x5a, 0x5a, 0x5a, 0x5a }.AsBuffer();
                    Check(native.GetLineWriteBuffer(line, buffer) == 0 && buffer.ToArray().All(value => value == 0x5a),
                        "The raw line getter returns zero and preserves caller bytes for an invalid line");
                }
            }
            try
            {
                Check(native.PrivateLexerCall(0x4e50000e, 6) == 1,
                    "A read-only tentative document accepts a genuinely deferred raw TSF write request");
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => native.PrivateLexerCall(0x4e50000e, 7) == 1,
                    "The actual queue timer grants once, rejects text edits as read-only, and settles without tentative undo or repeated ModifyAttemptRO");
            }
            finally { native.PrivateLexerCall(0x4e50000e, 8); }
        }
        finally { host.Children.Remove(core); }
        log.AppendLine("PASS: actual deferred TSF read-only/tentative lock settlement, raw output defaults, empty-null deletion and one-shot selection echo.");
    }

    private static void CheckPostReviewBufferArguments(WinUIEditor.Editor native)
    {
        native.SetText("abcd");
        native.EmptyUndoBuffer();
        native.SetSel(1, 3);
        native.SetTargetRange(1, 3);
        native.SetRepresentation("~", "tilde");
        var revision = native.DocumentRevision;
        foreach (var action in new Action[] {
            () => native.CopyText(-1, "x"), () => native.CopyTextFromBuffer(1, null),
            () => native.ReplaceRectangular(-1, "x"), () => native.ReplaceRectangularFromBuffer(1, null),
            () => native.AddStyledText(-2, new byte[] { (byte)'x', 3 }),
            () => native.AppendTextFromBuffer(1, null),
            () => _ = native.ReplaceTarget(-2, "x"), () => _ = native.ReplaceTargetRE(-2, "x"),
            () => _ = native.ReplaceTargetMinimal(-2, "x"),
            () => _ = native.ReplaceTargetFromBuffer(1, null), () => _ = native.ReplaceTargetFromBuffer(-1, null),
            () => native.SetRepresentationFromBuffer(null, Encoding.UTF8.GetBytes("bad\0").AsBuffer()),
            () => native.SetRepresentationFromBuffer(Encoding.UTF8.GetBytes("~\0").AsBuffer(), null),
            () => native.ClearRepresentationFromBuffer(null),
            () => native.SetRepresentationAppearanceFromBuffer(null, (WinUIEditor.RepresentationAppearance)0),
            () => native.SetRepresentationColourFromBuffer(null, 123),
            () => native.DeleteRange(1L << 32, 1), () => native.DeleteRange(1, long.MaxValue) })
        {
            action();
            Check(native.GetText(native.Length) == "abcd" && native.DocumentRevision == revision && !native.CanUndo() &&
                native.SelectionStart == 1 && native.SelectionEnd == 3 && native.TargetStart == 1 && native.TargetEnd == 3 &&
                native.GetRepresentation("~") == "tilde",
                "Malformed typed buffer/count calls preserve text, undo, selection, target, metadata and revision");
        }
        var bytes = Enumerable.Repeat((byte)0x5a, 16).ToArray();
        Check(native.GetRepresentationWriteBuffer(null, bytes.AsBuffer()) == 0 && bytes.All(value => value == 0x5a) &&
            native.GetRepresentationColourFromBuffer(null) == 0 && (int)native.GetRepresentationAppearanceFromBuffer(null) == 0,
            "A null representation key yields a neutral result without touching caller bytes");
        Check(native.PositionFromLine(1L << 32) == -1 && native.SearchInTarget(1, "z") == -1,
            "Signed position results retain -1 while wide line arguments do not wrap to line zero");
        native.TargetWholeDocument();
        Check(native.ReplaceTarget(-1, "X") == 1 && native.GetText(native.Length) == "X",
            "Counted replacement preserves its documented -1 NUL-terminated sentinel");
        native.SetTargetRange(0, 1);
        Check(native.ReplaceTargetFromBuffer(0, null) == 0 && native.Length == 0,
            "A zero-length null replacement remains a valid deletion");
        native.Undo();
        Check(native.GetText(native.Length) == "X", "The empty replacement remains independently undoable");
        native.ClearRepresentation("~");
    }


    private static void CheckAdditionalBufferArguments(WinUIEditor.Editor native)
    {
        var previousStatus = native.Status;
        try
        {
        native.SetText("abcd"); native.EmptyUndoBuffer(); native.SetSel(1, 3); native.SetTargetRange(1, 3);
        var revision = native.DocumentRevision;
        foreach (var count in new[] { -1L, long.MinValue })
            Check(native.SearchInTarget(count, "x") == -1 && native.TargetStart == 1 && native.TargetEnd == 3,
                "Search counts have no replacement-style -1 sentinel and never change the target on rejection");
        Check(native.SearchInTargetFromBuffer(1, null) == -1 && native.SearchNextFromBuffer(0, null) == -1 &&
            native.SearchPrevFromBuffer(0, null) == -1 && native.SelectionStart == 1 && native.SelectionEnd == 3 &&
            native.TargetStart == 1 && native.TargetEnd == 3, "Null typed search inputs preserve target and selection");
        Check(native.SearchInTargetFromBuffer(0, null) == 1 && native.TargetStart == 1 && native.TargetEnd == 1,
            "A zero-length null target search remains a valid empty match");
        native.SetCopySeparator("|"); native.SetCopySeparatorFromBuffer(null);
        Check(native.GetCopySeparator() == "|", "A missing separator buffer is a no-op");
        native.SetCopySeparator(""); Check(native.GetCopySeparator() == "", "A present empty separator still clears it");
        Check(native.TextWidthFromBuffer(0, null) == 0 && native.TextWidth(-1, "x") == 0 &&
            native.TextWidth(int.MaxValue, "x") == 0 && native.TextWidth(0, "x") > 0,
            "Width measurement rejects absent text and invalid styles but still measures valid text");
        native.ChangeInsertion(-1, "x"); native.ChangeInsertionFromBuffer(1, null);
        native.ChangeLastUndoActionText(-1, "x"); native.ChangeLastUndoActionTextFromBuffer(1, null);
        native.ChangeLastUndoActionText(1, "x");
        Check(native.UndoActions == 0 && !native.CanUndo() && native.GetText(native.Length) == "abcd" && native.DocumentRevision == revision,
            "Invalid insertion counts and absent/invalid undo action text leave document and empty history intact");
        native.StyleSetInvisibleRepresentation(0, "X"); native.StyleSetInvisibleRepresentationFromBuffer(0, null);
        Check(native.StyleGetInvisibleRepresentation(0) == "X", "A missing style representation buffer preserves its value");
        native.StyleSetInvisibleRepresentation(0, "");
        Check(native.StyleGetInvisibleRepresentation(0) == "", "A present empty style representation clears it");
        native.MarkerDefine(0, WinUIEditor.MarkerSymbol.Circle); native.MarkerDefinePixmapFromBuffer(0, null);
        Check(native.MarkerSymbolDefined(0) == WinUIEditor.MarkerSymbol.Circle, "A null pixmap preserves the defined marker");
        native.MarginSetText(0, "mark"); native.MarginSetStyle(0, 5); native.MarginSetStylesFromBuffer(0, null);
        native.AnnotationSetText(0, "anno"); native.AnnotationSetStyle(0, 9); native.AnnotationSetStylesFromBuffer(0, null);
        Check(native.MarginGetText(0) == "mark" && native.MarginGetStyle(0) == 5 && native.AnnotationGetText(0) == "anno" &&
            native.AnnotationGetStyle(0) == 9, "Null line-style buffers preserve text and uniform styles");
        native.StartStyling(1, 0);
        native.SetStylingExFromBuffer(-1, new byte[] { 3 }.AsBuffer());
        Check(native.Status == previousStatus && native.EndStyled == 1 && native.GetStyleAt(1) == 0,
            "A rejected style-buffer count preserves the prior Status as well as cursor and style bytes");
        native.SetStyling(-1, 3);
        Check(native.Status == WinUIEditor.Status.Failure,
            "The public uniform-style setter retains its existing negative-count Failure result");
        Check(native.EndStyled == 1 && native.GetStyleAt(1) == 0, "Negative styling counts preserve cursor and style bytes");
        native.MarginSetText(0, ""); native.AnnotationSetText(0, "");
        }
        finally { native.Status = previousStatus; }
    }


    private static async Task CheckStickyStatusLifecycleAsync(StringBuilder log)
    {
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "Sticky-status regressions have a real panel host");
        foreach (var expectedStatus in new[] { WinUIEditor.Status.Failure, WinUIEditor.Status.BadAlloc,
            WinUIEditor.Status.OutsideDocument, WinUIEditor.Status.RegEx })
        {
            using var core = new TextEditorCore { Width = 200, Height = 100 };
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            var button = new Button { Content = "Focus target", HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Right,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Bottom };
            var fixture = new Grid { Width = 300, Height = 150, HorizontalAlignment = Windows.UI.Xaml.HorizontalAlignment.Left,
                VerticalAlignment = Windows.UI.Xaml.VerticalAlignment.Top };
            fixture.Children.Add(core); fixture.Children.Add(button);
            var previousStatus = native.Status;
            try
            {
                host.Children.Add(fixture);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualHeight > 0 && button.IsLoaded,
                    "The sticky-status editor and sibling focus target actually load");
                native.SetText("base😀\rrow"); native.EmptyUndoBuffer();
                native.SetSel(native.Length, native.Length); native.AddText(1, "!"); native.SetSel(1, 3);
                (string Text, ulong Revision, int Actions, bool CanUndo, long Caret, long Anchor, ulong Document) Snapshot() =>
                    (native.GetText(native.Length), native.DocumentRevision, native.UndoActions, native.CanUndo(),
                        native.CurrentPos, native.Anchor, native.DocPointer);
                var baseline = Snapshot();
                if (expectedStatus == WinUIEditor.Status.Failure)
                {
                    native.StartStyling(0, 0); native.SetStyling(-1, 3);
                }
                else native.Status = expectedStatus;
                Check(native.Status == expectedStatus, "The regression retains the intended public status before any lifecycle operation");
                void CheckBaseline(string message) => Check(native.Status == expectedStatus && Snapshot() == baseline, message);
                foreach (var activeCompletion in new[] { true, false })
                {
                    if (ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), view))
                    {
                        var initialLost = 0;
                        Windows.UI.Xaml.RoutedEventHandler InitialLost = (_, _) => ++initialLost;
                        view.LostFocus += InitialLost;
                        try
                        {
                            Check(button.Focus(Windows.UI.Xaml.FocusState.Programmatic),
                                "The sibling button clears an already-focused editor before programmatic focus");
                            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                                () => ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), button) && initialLost > 0,
                                "An already-focused sticky-status editor completes LostFocus before the focus-in round");
                        }
                        finally { view.LostFocus -= InitialLost; }
                    }
                    var got = 0;
                    Windows.UI.Xaml.RoutedEventHandler Got = (_, _) => ++got;
                    view.GotFocus += Got;
                    try
                    {
                        Check(view.Focus(Windows.UI.Xaml.FocusState.Programmatic), "The live editor accepts programmatic focus with sticky Status");
                        await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                            () => ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), view) && got > 0,
                            "The sticky-status editor actually owns focus and delivers GotFocus");
                    }
                    finally { view.GotFocus -= Got; }
                    native.AutoCShow(0, "alpha beta");
                    if (!activeCompletion) native.AutoCCancel();
                    Check(native.AutoCActive() == activeCompletion && native.PrivateLexerCall(0x4e50000f, 34) == 0,
                        "Both active and inactive focus rounds start with an actual retained autocomplete popup");
                    var losing = 0; var lost = 0;
                    void Losing(Windows.UI.Xaml.UIElement _, Windows.UI.Xaml.Input.LosingFocusEventArgs __) => ++losing;
                    Windows.UI.Xaml.RoutedEventHandler Lost = (_, _) => ++lost;
                    view.LosingFocus += Losing;
                    try
                    {
                        view.LostFocus += Lost;
                        try
                        {
                            Check(button.Focus(Windows.UI.Xaml.FocusState.Programmatic), "The sibling button accepts the real focus move");
                            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                                () => ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), button) && losing > 0 && lost > 0,
                                "Focus leaves the sticky-status editor through actual LosingFocus and LostFocus");
                            Check(losing > 0 && lost > 0, "Both production focus handlers run with the retained status");
                            Check(!native.AutoCActive() && native.PrivateLexerCall(0x4e50000f, 34) == 1,
                                "Actual focus loss cancels active completion and releases any retained autocomplete popup");
                            CheckBaseline("Focus movement preserves sticky Status, bytes, undo, revision, caret, anchor and attachment");
                        }
                        finally { view.LostFocus -= Lost; }
                    }
                    finally { view.LosingFocus -= Losing; }
                }
                // Each public show operation cancels the other popup mode; test
                // the two supported active states in separate real unloads.
                foreach (var popupKind in new[] { "autocomplete", "calltip" })
                {
                    if (popupKind == "autocomplete") native.AutoCShow(0, "alpha beta");
                    else native.CallTipShow(0, "retained status call tip");
                    Check(popupKind == "autocomplete" ? native.AutoCActive() : native.CallTipActive(),
                        "The intended real popup is active before sticky-status unload");
                    var unloaded = false;
                    Windows.UI.Xaml.RoutedEventHandler Unloaded = (_, _) => unloaded = true;
                    view.Unloaded += Unloaded;
                    try
                    {
                        host.Children.Remove(fixture);
                        await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => unloaded && !view.IsLoaded,
                            "The real sticky-status control delivers Unloaded");
                    }
                    finally { view.Unloaded -= Unloaded; }
                    Check(native.PrivateLexerCall(0x4e50000f, 33) == 1 && !native.AutoCActive() && !native.CallTipActive(),
                        "Unload retires both popup modes, six visual timers, popup ownership and the scroll callback despite sticky Status");
                    CheckBaseline("Unload preserves sticky Status and the complete document/selection/undo snapshot");
                    host.Children.Add(fixture);
                    await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualHeight > 0,
                        "The same sticky-status control reattaches");
                    CheckBaseline("Reattachment preserves sticky Status and document state");
                }
                native.TabWidth = 7; native.Indent = 3; native.UseTabs = false;
                native.TabIndents = false; native.BackSpaceUnIndents = true;
                var loadedBytes = Encoding.UTF8.GetBytes("loaded😀\rnext");
                using (var input = new System.IO.MemoryStream(loadedBytes, writable: false))
                    await native.LoadUtf8Async(input.AsInputStream(), (ulong)loadedBytes.Length, false);
                Check(native.Status == expectedStatus && native.GetText(native.Length) == "loaded😀\rnext" &&
                    native.TabWidth == 7 && native.Indent == 3 && !native.UseTabs && !native.TabIndents && native.BackSpaceUnIndents &&
                    !native.CanUndo() && native.UndoActions == 0 && native.CurrentPos == 0 && native.Anchor == 0,
                    "A real non-preserving stream load retains Status and indentation preferences while publishing its bytes and fresh undo/selection");
                native.SetText("abc abc"); native.EmptyUndoBuffer(); native.SetSel(0, 0);
                var replaced = await native.ReplaceRegexAsync("abc", true, "XY", 0, false, false);
                Check(replaced.Status == WinUIEditor.EditorSearchStatus.Found && replaced.Start == 0 && replaced.End == 2 &&
                    replaced.MatchCount == 1 && native.GetText(native.Length) == "XY abc" && native.CanUndo() && native.Status == expectedStatus,
                    "Single regex replacement executes its actual edit and creates undo while retaining the prior native Status");
                native.Undo();
                Check(native.GetText(native.Length) == "abc abc" && !native.CanUndo() && native.Status == expectedStatus,
                    "The sticky-status single replacement remains independently undoable");
                var beforeLease = Snapshot();
                var rejected = false;
                using (native.AcquireUtf8Reader())
                using (var input = new System.IO.MemoryStream(loadedBytes, writable: false))
                {
                    try { await native.LoadUtf8Async(input.AsInputStream(), (ulong)loadedBytes.Length, false); }
                    catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { rejected = true; }
                }
                Check(rejected && native.Status == expectedStatus && Snapshot() == beforeLease,
                    "A real read lease still rejects load publication with its genuine admission error and preserves all current document state");
                native.Status = WinUIEditor.Status.Ok;
                Check(native.Status == WinUIEditor.Status.Ok, "Only an explicit public reset clears the sticky status");
            }
            finally
            {
                try { native.Status = previousStatus; }
                finally { host.Children.Remove(fixture); }
            }
        }
        log.AppendLine("PASS: real Failure/BadAlloc/OutsideDocument/warning focus, popup unload/reattach, load and single regex retain Status and preserve admission/undo contracts.");
    }

    private static async Task CheckDocumentAttachmentCallbacksAsync(StringBuilder log)
    {
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "Attachment callbacks have a real loaded host");
        foreach (var scenario in new[] { "nested", "same", "uncaught", "release", "lease", "journal", "closed", "default" })
        {
            using var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false };
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            var journal = scenario == "journal" ? await ApplicationData.Current.LocalFolder.CreateFileAsync(
                "attachment-callback-" + Guid.NewGuid().ToString("N") + ".npj") : null;
            ulong incoming = 0, nested = 0;
            WinUIEditor.EditorUtf8Reader lease = null;
            bool callerReleased = false, fired = false, activeDuringEvent = false;
            int nestedFailure = 0, outerFailure = 0;
            var old = native.DocPointer;
            WinUIEditor.AutoCCancelledHandler handler = (_, _) =>
            {
                if (fired) return;
                fired = true;
                activeDuringEvent = native.AutoCActive(); // Preserve the existing notification-before-cancel contract.
                if (scenario is "nested" or "uncaught")
                {
                    if (scenario == "uncaught") { native.DocPointer = nested; return; }
                    try { native.DocPointer = nested; } catch (Exception error) { nestedFailure = error.HResult; }
                }
                if (scenario == "same") native.DocPointer = old;
                if (scenario == "release") { native.ReleaseDocument(incoming); callerReleased = true; }
                if (scenario == "lease") lease = native.AcquireUtf8Reader();
                if (scenario == "journal") { native.StartJournal(journal.Path, 0); native.DocPointer = old; }
                if (scenario == "closed") { native.ReleaseDocument(incoming); callerReleased = true; native.ReleaseDocument(nested); nested = 0; native.PrivateLexerCall(0x4e50000b, 0); }
            };
            try
            {
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualHeight > 0,
                    "The attachment callback fixture loads");
                native.SetText("old"); native.EmptyUndoBuffer();
                using (native.AcquireUtf8Reader())
                {
                    var sameLeased = 0; try { native.DocPointer = old; } catch (Exception error) { sameLeased = error.HResult; }
                    Check(sameLeased == unchecked((int)0x8000000e), "A same-pointer request preserves existing read-lease admission");
                }
                // These handles each have exactly the public creator reference, with no test-side AddRef.
                incoming = native.CreateDocument(0, 0); nested = native.CreateDocument(0, 0);
                native.AutoCCancelled += handler;
                native.AutoCShow(0, "alpha beta");
                Check(native.AutoCActive(), "The attachment fixture starts actual autocomplete");
                var oldRevision = scenario is "lease" or "journal" ? native.DocumentRevision : 0UL;
                try { native.DocPointer = scenario == "default" ? 0 : incoming; }
                catch (Exception error) { outerFailure = error.HResult; }
                native.AutoCCancelled -= handler;
                Check(fired && activeDuringEvent, "The real AutoCCancelled event retains its active-state ordering");
                if (scenario == "closed")
                {
                    Check(outerFailure == unchecked((int)0x80000013), "Finalization in a cancellation callback wins with RO_E_CLOSED");
                    var sameClosed = 0; try { native.DocPointer = old; } catch (Exception error) { sameClosed = error.HResult; }
                    Check(sameClosed == unchecked((int)0x80000013), "A same-pointer request preserves closed-owner precedence");
                    continue;
                }
                if (scenario is "lease" or "journal")
                {
                    Check(outerFailure == unchecked((int)0x8000000e) && native.GetText(native.Length) == "old" && native.DocumentRevision == oldRevision,
                        "A callback-established lease or journal prevents the outer document switch");
                    if (scenario == "lease")
                    {
                        Check(lease != null, "The lease callback retains an active UTF-8 read lease");
                        var leasedGet = 0; try { _ = native.DocPointer; } catch (Exception error) { leasedGet = error.HResult; }
                        Check(leasedGet == unchecked((int)0x8000000e),
                            "A live callback read lease keeps DocPointer reads rejected with E_ILLEGAL_METHOD_CALL");
                    }
                    if (lease != null) { lease.Dispose(); lease = null; }
                    Check(native.DocPointer == old && native.GetText(native.Length) == "old" && native.DocumentRevision == oldRevision,
                        "The fenced original document pointer, bytes and revision remain intact before lifting any journal or retrying the switch");
                    if (journal != null) await native.StopJournalAsync();
                    native.DocPointer = incoming; // The aborted transaction must release its gate.
                }
                else
                {
                    Check(outerFailure == 0 && native.DocPointer != old &&
                        (scenario == "default" ? native.DocPointer != incoming : native.DocPointer == incoming),
                        "An admissible outer switch succeeds after its callback, including a caller-released or default document");
                    if (scenario == "nested") Check(nestedFailure == unchecked((int)0x8000000e), "A nested different-document request is rejected");
                    if (scenario == "uncaught") log.AppendLine("OBSERVED: AutoCCancelled isolated the nested E_ILLEGAL_METHOD_CALL; the outer switch remained admissible.");
                }
                // A dedicated control owns the only UTF-16 request on each of these documents.
                native.ReleaseLineCharacterIndex(WinUIEditor.LineCharacterIndexType.Utf16);
                try { Check((native.LineCharacterIndex & WinUIEditor.LineCharacterIndexType.Utf16) == 0, "A callback switch owns exactly one UTF-16 index reference"); }
                finally { native.AllocateLineCharacterIndex(WinUIEditor.LineCharacterIndexType.Utf16); }
                native.DocPointer = nested;
                native.ReleaseLineCharacterIndex(WinUIEditor.LineCharacterIndexType.Utf16);
                try { Check((native.LineCharacterIndex & WinUIEditor.LineCharacterIndexType.Utf16) == 0, "A rejected nested switch leaves no phantom index request"); }
                finally { native.AllocateLineCharacterIndex(WinUIEditor.LineCharacterIndexType.Utf16); }
                native.DocPointer = 0;
            }
            finally
            {
                native.AutoCCancelled -= handler;
                lease?.Dispose();
                if (journal != null) { try { await native.StopJournalAsync(); } finally { await journal.DeleteAsync(); } }
                if (incoming != 0 && !callerReleased) native.ReleaseDocument(incoming);
                if (nested != 0) native.ReleaseDocument(nested);
                host.Children.Remove(core);
            }
        }
        log.AppendLine("PASS: real AutoCCancelled reentry preserves cancellation visibility, admission, incoming-document lifetime and balanced character indexes.");
    }

    private static string DescribeJournalFrames(Windows.Storage.Streams.IBuffer buffer)
    {
        var bytes = buffer.ToArray();
        if (bytes.Length < 48) return "journalHeader=short";
        var detail = new StringBuilder($"journalHeader={Encoding.ASCII.GetString(bytes, 0, 8)}, " +
            $"version={BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8))}, headerBytes={BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12))}, " +
            $"base={BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(16))}, originalBytes={BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(24))}, frames=");
        var offset = 48;
        for (var index = 0; index < 16 && bytes.Length - offset >= 56; ++index)
        {
            var payload = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 16));
            detail.Append($"[kind={BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4))}, " +
                $"seq={BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + 8))}, payload={payload}, " +
                $"postBytes={BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + 40))}]");
            if (payload > bytes.Length - offset - 56) { detail.Append("partialPayload"); break; }
            offset += 56 + (int)payload;
        }
        return detail.Append($", remainingBytes={bytes.Length - offset}").ToString();
    }

    private static async Task CheckAutocompleteCallbackDurationAsync(StringBuilder log)
    {
        using var primary = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false };
        var view = (WinUIEditor.EditorBaseControl)((Grid)primary.Content).Children[0];
        var native = view.Editor;
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "The callback-duration bridge has its existing panel host");
        try
        {
            host.Children.Add(primary);
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                "The primary diagnostic bridge loads independently of its secondary autocomplete target");
            Check(native.PrivateLexerCall(0x4e50000f, 30) == 1, "The actual secondary public-autocomplete callback fixture starts");
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => native.PrivateLexerCall(0x4e50000f, 31) == 1,
                "The actual secondary owner expires during notification while its native completion remains pinned through return");
        }
        finally { host.Children.Remove(primary); }
        log.AppendLine("PASS: actual secondary AutoCSelection owner release preserves native callback duration, cancels completion without editing, and disables retained child notifications.");
    }

    private static async Task CheckCanceledRegexRetirementAsync(StringBuilder log)
    {
        using var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false };
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "The canceled regex fixture has a real host");
        var file = await ApplicationData.Current.LocalFolder.CreateFileAsync("regex-canceled-retirement-" + Guid.NewGuid().ToString("N") + ".npj");
        try
        {
            host.Children.Add(core);
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                "The cancellation-precedence fixture loads before its real lock wait");
            core.SetText("abc");
            native.StartJournal(file.Path, 0);
            Check(native.PrivateLexerCall(0x4e50000f, 11) == 1, "The real held-lock wait arms explicit operation cancellation before retirement");
            var operation = native.ReplaceRegexAsync("a", true, "x", 0, false, true);
            var canceled = false;
            try { await operation; }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled && operation.Status == Windows.Foundation.AsyncStatus.Canceled && !view.HasTextStoreLock,
                "Explicit IAsyncInfo.Cancel during the pending lock wait takes precedence over live-UI RO_E_CLOSED retirement");
            Check(core.IsLoaded, "The managed editor must still be loaded after native retirement.");
            core.TestStartReadingTimer();
            Check(core.TestReadingTimerEnabled, "Exercise an active timer with a late tick after native retirement.");
            core.TestReadingTick();
            Check(!core.TestReadingTimerEnabled, "A late reading-aids tick must stop without accessing a retired view again.");
            await native.StopJournalAsync();
        }
        finally
        {
            try { await native.StopJournalAsync(); }
            finally { host.Children.Remove(core); await file.DeleteAsync(); }
        }
        log.AppendLine("PASS: explicit regex cancellation survives actual held-lock UI retirement and journal drain.");
    }

    private static async Task CheckNativeMemoryReviewAsync(StringBuilder log)
    {
        await CheckCanceledRegexRetirementAsync(log);
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "The lifecycle regressions have a real loaded host");
        using (var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false })
        {
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            try
            {
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                    "The popup, peer and TSF output fixtures actually load");
                core.SetText("lifecycle source");
                Check(native.PrivateLexerCall(0x4e50000f, 1) == 1,
                    "Popup cleanup detaches ownership before both XAML faults and skips projected calls after apartment closure");
                Check(native.PrivateLexerCall(0x4e50000f, 2) == 1,
                    "The actual UpdateUI delegate snapshot skips a directly constructed peer after an earlier subscriber releases its last reference");
                Check(native.PrivateLexerCall(0x4e50000e, 4) == 1,
                    "Raw TSF query-only and successful-output publication contracts hold under actual document locks");
            }
            finally { host.Children.Remove(core); }
        }
        using (var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false })
        {
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            try
            {
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                    "The actual autocomplete unload fixture loads");
                core.SetText("source");
                native.AutoCShow(0, "alpha beta");
                Check(native.AutoCActive() && native.PrivateLexerCall(0x4e50000f, 5) == 1,
                    "Public AutoCShow retains an actual active list before unloading");
                var unloaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Windows.UI.Xaml.RoutedEventHandler handler = (_, _) => unloaded.TrySetResult(true);
                view.Unloaded += handler;
                try
                {
                    host.Children.Remove(core);
                    await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { view.Unloaded -= handler; }
                Check(!view.IsLoaded && native.PrivateLexerCall(0x4e50000f, 6) == 1 && !native.AutoCActive() && !native.CallTipActive(),
                    "Actual Unloaded retires popup delegates and both native popup modes while the old list wrapper remains safe");
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                    "The actual autocomplete fixture reloads");
                native.UseTabs = true;
                native.TabIndents = false;
                native.SetSel(0, 0);
                native.Tab();
                Check(core.GetText() == "\tsource", "Reloaded Tab is ordinary editing, not a stale autocomplete command");
                core.SetText("source");
                native.SetSel(0, 0);
                native.AutoCShow(0, "gamma delta");
                Check(native.PrivateLexerCall(0x4e50000f, 7) == 1 && core.GetText() == "source",
                    "Reload creates a live replacement list and old popup callbacks cannot edit its document");
                native.AutoCCancel();
                native.CallTipShow(0, "actual call-tip lifecycle");
                Check(native.CallTipActive(), "The sibling call-tip retirement fixture starts through its public API");
                var tipUnloaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Windows.UI.Xaml.RoutedEventHandler tipHandler = (_, _) => tipUnloaded.TrySetResult(true);
                view.Unloaded += tipHandler;
                try
                {
                    host.Children.Remove(core);
                    await tipUnloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { view.Unloaded -= tipHandler; }
                Check(!view.IsLoaded && !native.CallTipActive() && !native.AutoCActive(),
                    "An actual unload cancels the separate native call-tip mode as well as autocomplete");
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                    "The sibling call-tip fixture reloads before ordinary terminal cleanup");
                native.CallTipShow(0, "actual call-tip lifecycle");
                Check(native.CallTipActive(), "A reloaded call-tip can start normally after its old mode was canceled");
                native.PrivateLexerCall(0x4e50000b, 0);
                Check(native.PrivateLexerCall(0x4e50000b, 5) == 1,
                    "Ordinary call-tip finalization detaches its native window before popup child destruction");
            }
            finally { host.Children.Remove(core); }
        }
        using (var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false })
        {
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            try
            {
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                    "The actual call-tip worker-release fixture has a live owning editor");
                core.SetText("source");
                native.CallTipShow(0, "retained projected popup child");
                Check(native.CallTipActive() && native.PrivateLexerCall(0x4e50000f, 8) == 1,
                    "Public CallTipShow starts the retained-child worker LAST-reference regression");
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => native.PrivateLexerCall(0x4e50000f, 9) == 1,
                    "Actual popup child unload, sole outer COM reference, worker release, UI destruction and newer identity all satisfy their contracts");
                Check(core.GetText() == "source" && !view.HasTextStoreLock,
                    "Retiring a projected call-tip child from a worker leaves its live editor document and lock intact");
            }
            finally { host.Children.Remove(core); }
        }
        foreach (var terminalMode in new[] { 3UL, 4UL })
        {
            using var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false };
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            try
            {
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                    "The actual autocomplete lifecycle fixture loads before public AutoCShow");
                core.SetText("source");
                native.AutoCShow(0, "alpha beta");
                Check(native.AutoCActive(), "Public AutoCShow owns an active native list window");
                await core.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
                Check(native.PrivateLexerCall(0x4e50000f, terminalMode) == 1,
                    "Public AutoCShow retires native list handles and delegate before normal/abandoned popup release: " + terminalMode);
                await core.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
                Check(native.PrivateLexerCall(0x4e50000b, 4) == 1,
                    "An actual queued autocomplete Show does not reopen a retired popup: " + terminalMode);
            }
            finally { host.Children.Remove(core); }
        }
        using (var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false })
        {
            var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = view.Editor;
            var file = await ApplicationData.Current.LocalFolder.CreateFileAsync("regex-retired-" + Guid.NewGuid().ToString("N") + ".npj");
            try
            {
                host.Children.Add(core);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                    "The held-lock regex retirement fixture actually loads");
                core.SetText("abc");
                native.StartJournal(file.Path, 0);
                using var checkpoint = native.AcquireJournalCheckpoint();
                Check(native.PrivateLexerCall(0x4e50000f, 0) == 1, "The real lock-wait retirement probe is armed");
                var result = await native.ReplaceRegexAsync("a", true, "x", 0, false, true);
                Check(result.Status == WinUIEditor.EditorSearchStatus.Stale && !view.HasTextStoreLock,
                    "Retirement on a live UI apartment completes the held-lock regex operation as stale and releases its lock");
                await native.StopJournalAsync();
                var bytes = await Windows.Storage.FileIO.ReadBufferAsync(file);
                var physical = await file.GetBasicPropertiesAsync();
                log.AppendLine($"Retired regex journal tuple: status={result.Status}, stopReturned=True, readBufferBytes={bytes.Length}, physicalBytes={physical.Size}, " +
                    $"prefixBytes={checkpoint.CommittedByteLength}, prefixBase={checkpoint.BaseSequence}, prefixSequence={checkpoint.CommittedSequence}, " +
                    $"prefixDocumentBytes={checkpoint.CommittedDocumentByteLength}, baselineBytes={Encoding.UTF8.GetByteCount("abc")}, " +
                    $"samePath={string.Equals(file.Path, checkpoint.FilePath, StringComparison.OrdinalIgnoreCase)}, prefixHashChars={checkpoint.PrefixSha256.Length}; " + DescribeJournalFrames(bytes));
                // Preserve the file captured immediately after Stop, before any checkpoint Flush.
                // Its balanced aborted tail is part of the physical journal, beyond the original prefix.
                var persisted = bytes.ToArray();
                var physicalLength = (ulong)persisted.Length;
                var originalPrefixLength = checkpoint.CommittedByteLength;
                Check(originalPrefixLength > 0 && originalPrefixLength < physicalLength,
                    "The staged replacement and abort are physically drained after the original committed prefix");
                var originalDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    persisted.AsSpan(0, checked((int)originalPrefixLength))));
                await checkpoint.FlushAsync();
                Check(checkpoint.BaseSequence == 0 && checkpoint.CommittedSequence == 0 && checkpoint.CommittedDocumentByteLength == 3 &&
                    string.Equals(originalDigest, checkpoint.PrefixSha256, StringComparison.OrdinalIgnoreCase),
                    "The original pre-replacement checkpoint retains its exact committed prefix and hash after the aborted tail");
                var fullDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(persisted));
                using var full = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(checkpoint.FilePath, checkpoint.BaseSequence,
                    checkpoint.CommittedSequence, physicalLength, fullDigest);
                using var baselineStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await baselineStream.WriteAsync(Encoding.UTF8.GetBytes("abc").AsBuffer());
                using var baselineInput = baselineStream.GetInputStreamAt(0);
                using var outputStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                using (var output = outputStream.GetOutputStreamAt(0))
                {
                    await full.WriteBaselineAsync(baselineInput, 3, output, 3);
                    await output.FlushAsync();
                }
                using var replayedInput = outputStream.GetInputStreamAt(0);
                using var replayedReader = new Windows.Storage.Streams.DataReader(replayedInput);
                await replayedReader.LoadAsync(checked((uint)outputStream.Size));
                var replayed = new byte[replayedReader.UnconsumedBufferLength];
                replayedReader.ReadBytes(replayed);
                var textMatches = Encoding.UTF8.GetString(replayed) == "abc";
                log.AppendLine($"Retired regex full replay tuple: physicalBytes={physicalLength}, originalPrefixBytes={originalPrefixLength}, " +
                    $"textMatches={textMatches}, outputBytes={outputStream.Size}, committedSequence={full.CommittedSequence}, committedDocumentBytes={full.CommittedDocumentByteLength}.");
                Check(textMatches && outputStream.Size == 3 && full.BaseSequence == 0 && full.CommittedSequence == 0 &&
                    full.CommittedDocumentByteLength == 3 && full.CommittedByteLength == physicalLength,
                    "Stop drains a structurally valid complete aborted journal whose public replay preserves the original abc baseline");
            }
            finally
            {
                await native.StopJournalAsync();
                host.Children.Remove(core);
                await file.DeleteAsync();
            }
        }
        log.AppendLine("PASS: UI-thread regex retirement/journal drain, popup fault cleanup, weak peer event snapshots and query-only/raw TSF output metadata. Apartment closure is a diagnostic abandonment seam, not an exercised OS apartment shutdown.");
    }

    private static async Task CheckRetiredEntriesAsync(StringBuilder log)
    {
        using var core = new TextEditorCore { Width = 200, Height = 100, IsHitTestVisible = false };
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        var host = Windows.UI.Xaml.Window.Current.Content as Panel;
        Check(host != null, "The retired-entry fixture has a real panel host");
        var file = await ApplicationData.Current.LocalFolder.CreateFileAsync("retired-journal-" + Guid.NewGuid().ToString("N") + ".npj");
        try
        {
            host.Children.Add(core);
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                "The retired-entry fixture actually loads before terminal retirement");
            const string baseline = "retired entry source";
            const string edited = "x" + baseline;
            core.SetText(baseline);
            log.AppendLine("Retired entries stage: UIA peer/pattern.");
            var peer = Windows.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(view);
            Check(peer != null, "The loaded retired-entry fixture creates its real automation peer");
            var pattern = peer.GetPattern(Windows.UI.Xaml.Automation.Peers.PatternInterface.Text);
            Check(pattern is Windows.UI.Xaml.Automation.Provider.ITextProvider, "The retired-entry peer exposes the Text provider pattern");
            var provider = (Windows.UI.Xaml.Automation.Provider.ITextProvider)pattern;
            log.AppendLine("Retired entries stage: live visible ranges.");
            var liveRanges = provider.GetVisibleRanges();
            Check(liveRanges != null && liveRanges.Length > 0, "The live retired-entry fixture exposes actual visible ranges");
            native.SetSel(0, 0);
            log.AppendLine("Retired entries stage: journal edit/checkpoint.");
            native.StartJournal(file.Path, 0);
            native.AddText(1, "x");
            using var checkpoint = native.AcquireJournalCheckpoint();
            Check(checkpoint.BaseSequence == 0 && checkpoint.CommittedSequence == 1 &&
                checkpoint.CommittedDocumentByteLength == (ulong)Encoding.UTF8.GetByteCount(edited),
                "The unflushed checkpoint captures the actual queued edit and resulting document length");
            log.AppendLine("Retired entries stage: finalization/closed active entries.");
            Check(native.PrivateLexerCall(0x4e50000b, 0) == 1 && view.IsLoaded,
                "The actual native owner is terminally finalized while its visual remains loaded");
            foreach (var action in new Action[] {
                () => native.SetLexerLanguage("cpp", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
                () => _ = native.SyntaxHighlightingPauseReason, () => _ = native.DocumentSequence,
                () => _ = native.DocumentRevision, () => _ = native.SelectionRevision,
                () => _ = native.JournalFaulted, () => _ = native.AcquireJournalCheckpoint(),
                () => view.SetBackgroundColor(Windows.UI.Colors.Red), () => view.RestoreViewport(0, 0, 0, 0, false),
                () => view.SetDisplayViewport(0, 0, 0), () => view.SetVerticalViewport(0, 0), () => view.ScrollBy(0, 1, false),
                () => _ = native.PrivateLexerCall(1, 0) })
            {
                var closed = false;
                try { action(); }
                catch (Exception error) when (error is ObjectDisposedException || error.HResult == unchecked((int)0x80000013)) { closed = true; }
                Check(closed, "Handwritten active syntax and journal entrypoints reject a terminally retired owner with RO_E_CLOSED");
            }
            Check(native.PrivateLexerCall(0x4e50000b, 3) == 1,
                "Real late template/size/DPI and native input callbacks cannot mutate or recreate a retired owner's resources");
            log.AppendLine("Retired entries stage: retired visible ranges.");
            var retiredRanges = provider.GetVisibleRanges();
            // CsWinRT projects a zero-length/null native interface array as
            // null. Both projected forms express the same empty UIA result.
            Check((retiredRanges?.Length ?? 0) == 0,
                "A still-loaded finalized UIA owner returns no visible ranges without entering native layout");
            log.AppendLine("Retired entries stage: StopJournalAsync.");
            await native.StopJournalAsync();
            // Stop is the first drain. Read the stopped file directly, without
            // a checkpoint Flush that could wait for a missing pending write.
            log.AppendLine("Retired entries stage: persisted prefix read.");
            var persisted = (await Windows.Storage.FileIO.ReadBufferAsync(file)).ToArray();
            Check((ulong)persisted.Length == checkpoint.CommittedByteLength,
                "Retirement drains the entire captured edit prefix, not only the journal header");
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(persisted));
            log.AppendLine("Retired entries stage: checkpoint OpenAsync validation.");
            using var reopened = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(checkpoint.FilePath, checkpoint.BaseSequence,
                checkpoint.CommittedSequence, checkpoint.CommittedByteLength, digest);
            using var restoredCore = new TextEditorCore();
            var restoredNative = ((WinUIEditor.EditorBaseControl)((Grid)restoredCore.Content).Children[0]).Editor;
            var baselineBytes = Encoding.UTF8.GetBytes(baseline);
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(baselineBytes.AsBuffer());
            using var input = stream.GetInputStreamAt(0);
            log.AppendLine("Retired entries stage: RestoreUtf8Async replay.");
            await restoredNative.RestoreUtf8Async(input, (ulong)baselineBytes.Length, reopened);
            var restoredText = restoredCore.GetText();
            var textMatches = restoredText == edited;
            log.AppendLine($"Retired replay result: textMatches={textMatches}, expectedUtf16Length={edited.Length}, actualUtf16Length={restoredText.Length}, liveSequence={restoredNative.DocumentSequence}, committedSequence={reopened.CommittedSequence}, committedDocumentBytes={reopened.CommittedDocumentByteLength}.");
            // Restore publishes document content. Importing its checkpoint as
            // the next active journal is a separate StartJournal operation.
            Check(textMatches && reopened.CommittedSequence == 1 &&
                reopened.CommittedDocumentByteLength == (ulong)Encoding.UTF8.GetByteCount(edited),
                "The stopped journal validates and replays the exact queued edit through the public recovery API");
        }
        finally
        {
            log.AppendLine("Retired entries stage: cleanup stop/remove/delete.");
            await native.StopJournalAsync();
            host.Children.Remove(core);
            await file.DeleteAsync();
        }
        log.AppendLine("PASS: retired handwritten syntax/journal/UIA entries stay closed while shutdown can still drain retired journal workers.");
    }

    private static async Task CheckReadOnlyCommandsAsync(StringBuilder log)
    {
        foreach (var mode in new[] { "read-only", "lease", "disabled" })
        {
            using var core = new TextEditorCore();
            core.SetText(".LOG\ralpha beta\rtail");
            var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
            var results = await core.FindAllAsync(new SearchContext("alpha"), System.Threading.CancellationToken.None);
            Check(results.Rows.Count == 1, "Find All creates one stable navigation result before read-only admission");
            using var lease = mode == "lease" ? native.AcquireUtf8Reader() : null;
            if (mode == "read-only") native.ReadOnly = true;
            if (mode == "disabled") core.IsEnabled = false;
            Check(core.NavigateSearchResult(results, 0) == (mode != "disabled"),
                "Find All selection navigation is admitted during a read lease/read-only buffer and rejected while disabled");
            var original = core.GetText();
            void CheckBlocked(Action command)
            {
                native.SetTargetRange(2, 4);
                var anchor = native.Anchor;
                var caret = native.CurrentPos;
                var revision = native.DocumentRevision;
                command();
                Check(core.GetText() == original && native.Anchor == anchor && native.CurrentPos == caret &&
                    native.TargetStart == 2 && native.TargetEnd == 4 && native.DocumentRevision == revision,
                    "A blocked mutation command preserves source, selection, target and revision: " + mode);
            }
            native.SetSel(1, native.Length - 1);
            CheckBlocked(core.TestJoinLines);
            native.SetSel(5, 10);
            CheckBlocked(() => core.TestMoveWords(true));
            CheckBlocked(() => core.TestMoveWords(false));
            CheckBlocked(core.TryInsertNewLogEntry);
            Check(!core.TestHasAddedLogEntry, "A blocked .LOG append does not consume its future admission");
            if (mode == "read-only") native.ReadOnly = false;
            core.IsEnabled = true;
        }
        log.AppendLine("PASS: Find All navigation remains readable while mutation commands preserve state under read-only, read-lease and disabled admission.");
    }

    public static void Run(StringBuilder log)
    {
        var core = new TextEditorCore();
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        try
        {
            CheckLockFaults(native, view);
            native.ClearAll();
            native.AddTextFromBuffer(4, new byte[] { (byte)'(', (byte)'a', 0x80, (byte)')' }.AsBuffer());
            native.SetSel(0, 0);
            Check(core.TestRawBracePair() == (0L, 3L), "Brace scans preserve original byte offsets after malformed UTF-8");
            SetRaw(native, "(a)");
            native.StartStyling(0, 0);
            native.SetStyling(2, 1);
            Check(native.EndStyled == 2, "The brace fixture ends styling exactly at the closing brace");
            native.SetSel(0, 0);
            Check(core.TestRawBracePair() == (0L, 2L), "An unstyled candidate at exclusive EndStyled can match a styled origin");
            native.SetSel(2, 2);
            Check(core.TestRawBracePair() == (2L, 0L), "An unstyled origin does not reject a styled matching brace");
            Check(native.BraceMatch(0, 0) == 2 && native.BraceMatch(2, 0) == 0 &&
                native.BraceMatchNext(0, 1) == 2 && native.BraceMatchNext(2, 1) == 0,
                "Native BraceMatch and BraceMatchNext share the managed exclusive-frontier policy in both directions");
            native.StartStyling(2, 0);
            native.SetStyling(1, 2);
            Check(native.EndStyled == 3 && native.BraceMatch(0, 0) == -1 && native.BraceMatch(2, 0) == -1,
                "Fully styled braces of different styles remain unmatched");
            native.ClearAll();
            var beyondBraceBudget = new byte[65538];
            Array.Fill(beyondBraceBudget, (byte)0x80);
            beyondBraceBudget[0] = (byte)'(';
            beyondBraceBudget[^1] = (byte)')';
            native.AddTextFromBuffer(beyondBraceBudget.Length, beyondBraceBudget.AsBuffer());
            foreach (var caret in new[] { 0L, native.Length - 1 })
            {
                native.SetSel(caret, caret);
                Check(core.TestRawBracePair() == (-1L, -1L),
                    "Neither raw brace scan direction crosses its 64KiB budget to match across a continuation run");
            }
            native.ClearAll();
            native.AddTextFromBuffer(4, new byte[] { (byte)'a', 0x80, (byte)'a', (byte)'a' }.AsBuffer());
            core.TestRawOccurrences(0, 1);
            Check(native.IndicatorValueAt(8, 0) != 0 && native.IndicatorValueAt(8, 1) == 0 &&
                native.IndicatorValueAt(8, 2) != 0 && native.IndicatorValueAt(8, 3) != 0,
                "Occurrence indicators use raw byte positions after malformed UTF-8");
            native.ClearAll();
            var trails = new byte[65540];
            Array.Fill(trails, (byte)0x80);
            native.AddTextFromBuffer(trails.Length, trails.AsBuffer());
            var sample = core.TestRawOccurrenceRange();
            Check(sample.Item1 >= 0 && sample.Item2 >= sample.Item1 && sample.Item2 <= native.Length,
                "A raw continuation run cannot retreat outside its bounded occurrence sample");
            Check(native.PrivateLexerCall(BoundaryProbeOpcode, 0) == 141 && !view.HasTextStoreLock,
                "Actual classic TSF ABI/drain faults, asynchronous upgrade and CoreText update failures release their session state");
            log.AppendLine("PASS: CoreText emoji selection notifications, lock ownership, body/drain failures, exactly-once failed queue items and remaining-queue recovery.");
            foreach (var source in new[] { "", "😀", "A😀B", "😀😀", "中😀\r\n\0z", new string('x', 127) + "😀z",
                "\uFFFFa", "\uFFFF\na", "\uFDD0a", "\U0001FFFFa" })
            {
                SetRaw(native, source);
                var revision = native.DocumentRevision;
                var selection = native.SelectionRevision;
                for (var start = 0; start <= source.Length; start++)
                {
                    if (source.Length > 20 && start is not (0 or 126 or 127 or 128) && start != source.Length) continue;
                    for (var end = start; end <= source.Length; end++)
                    {
                        if (source.Length > 20 && end is not (126 or 127 or 128) && end != source.Length) continue;
                        foreach (var capacity in new[] { 1, 2, 128 })
                        foreach (var shape in new[] { 0, 1, 2 })
                        {
                            var plain = shape != 2;
                            var runs = shape != 1;
                            var read = Read(native, start, end, plain ? capacity : 0, runs ? 33 : 0,
                                (plain ? 0 : 1) | (runs ? 0 : 2));
                            var consumed = Math.Min(end - start, plain ? capacity : 128);
                            Check(read.Status == 0 && read.Next == start + consumed,
                                "ACP slices advance by exactly their requested UTF-16 units");
                            Check(read.Text == (plain ? source.Substring(start, consumed) : string.Empty),
                                "Actual GetText preserves high/low surrogate halves, NUL and raw CR/LF");
                            Check(read.RunCount == (runs && consumed != 0 ? 1 : 0) && read.RunUnits == (runs ? consumed : 0),
                                "Plain-only and run-only return independent counts");
                        }
                        var collected = Read(native, start, end, 128, 33, mode: 1);
                        Check(collected.Status == 0 && collected.Text == source[start..end],
                            "The actual CoreText accumulation helper completes each ACP slice");
                    }
                }
                var empty = Read(native, 0, source.Length, 0, 0, 3);
                Check(empty.Status == 0 && empty.Next == 0 && empty.Text.Length == 0 && empty.RunCount == 0,
                    "No requested buffers consume no text");
                var throughEnd = Read(native, 0, -1, 128, 33);
                Check(throughEnd.Status == 0 && throughEnd.Text == source[..Math.Min(source.Length, 128)],
                    "ACP -1 means the document end");
                foreach (var flags in new[] { 4, 8, 16 })
                    Check(Read(native, 0, source.Length, 0, 0, flags).Status == InvalidArgument,
                        "All three return pointers remain required even when buffers are omitted");
                Check(Read(native, 0, source.Length, 1, 1, 1).Status == InvalidArgument &&
                    Read(native, 0, source.Length, 1, 1, 2).Status == InvalidArgument,
                    "Nonzero capacities require their corresponding buffer");
                Check(Read(native, 0, source.Length, 128, 33, 32).Status < 0, "GetText requires a read lock");
                Check(Read(native, -1, source.Length, 128, 33).Status < 0 &&
                    Read(native, 0, source.Length + 1, 128, 33).Status < 0,
                    "Invalid ACP ranges are rejected");
                for (var capacity = 1; capacity <= Math.Min(source.Length + 2, 132); capacity++)
                {
                    var wanted = Math.Min(capacity - 1, source.Length);
                    if (wanted > 0 && wanted < source.Length && char.IsHighSurrogate(source[wanted - 1]) && char.IsLowSurrogate(source[wanted])) wanted--;
                    var bounded = Read(native, 0, source.Length, capacity, 0, mode: 2);
                    Check(bounded.Status == 0 && bounded.Text == source[..wanted],
                        "Bounded wide GetText never converts a partial UTF-8 prefix or overruns its UTF-16 buffer");
                }
                Check(native.DocumentRevision == revision && native.SelectionRevision == selection && !view.HasTextStoreLock,
                    "Reads preserve document/selection revisions and release the text-store lock");
                Check(core.GetText() == source && Encoding.UTF8.GetBytes(source).AsSpan().SequenceEqual(
                    native.ReadUtf8Range(0, Math.Max(4, Encoding.UTF8.GetByteCount(source))).ToArray()),
                    "Well-formed Unicode noncharacters and ordinary text survive host reads and the actual UTF-8 save reader unchanged");
                for (var offset = 0; offset <= source.Length; ++offset)
                {
                    var expected = offset > 0 && offset < source.Length && char.IsLowSurrogate(source[offset]) &&
                        char.IsHighSurrogate(source[offset - 1]) ? offset + 1 : offset;
                    core.SetTextSelectionPosition(offset, offset);
                    core.GetTextSelectionPosition(out var start, out var end);
                    Check(start == expected && end == expected,
                        "Host selections round-trip every UTF-16 boundary including noncharacters, newline transitions and supplementary scalars");
                }
            }
            SetRaw(native, "abc");
            native.StyleSetChangeable(1, false);
            native.StartStyling(0, 0);
            native.SetStyling(1, 0);
            native.SetStyling(1, 1);
            native.SetStyling(1, 0);
            foreach (var plain in new[] { false, true })
            foreach (var runs in new[] { 1, 2, 3 })
            {
                var read = Read(native, 0, 3, plain ? 128 : 0, runs, plain ? 0 : 1);
                Check(read.Status == 0 && read.Next == runs && read.RunCount == runs && read.RunUnits == runs &&
                    read.Text == (plain ? "abc"[..runs] : string.Empty), "Run capacity stops before an unrepresentable style transition");
            }
            // ACP/ACP2 GetText returns hidden text; TS_RT_OPAQUE is the excluded run type.
            var hidden = Read(native, 1, 2, 128, 1);
            Check(hidden.Status == 0 && hidden.Type == 1 && hidden.Text == "b" && hidden.Next == 2 && hidden.RunUnits == 1,
                "Hidden text remains in the plain buffer and retains its ACP/run length");
            Check(Read(native, 0, 3, 0, 0, mode: 1).Text == "abc",
                "CoreText raw-position reads retain protected text at its original UTF-16 positions");
            native.StyleSetChangeable(1, true);
            native.StyleSetCharacterSet((int)WinUIEditor.StylesCommon.Default, WinUIEditor.CharacterSet.Default);
            foreach (var legacy in new[] { (CodePage: 0, Bytes: new byte[] { 0xe9, 13, 10 }, Text: "é\r\n"),
                (CodePage: 0, Bytes: new byte[] { 0xc3, 0xa9, 10, 0x78 }, Text: "Ã©\nx"),
                (CodePage: 932, Bytes: new byte[] { 0x82, 0xa0, 0x78 }, Text: "あx"),
                (CodePage: 932, Bytes: new byte[] { 0x82, 0xa0, 10, 0x78 }, Text: "あ\nx"),
                (CodePage: 932, Bytes: new byte[] { 0x81, 0x20 }, Text: "・ "),
                (CodePage: 932, Bytes: new byte[] { 0x81, 10, 0x61 }, Text: "・\na") })
            {
                native.ClearAll();
                native.CodePage = legacy.CodePage;
                native.AddTextFromBuffer(legacy.Bytes.Length, legacy.Bytes.AsBuffer());
                var read = Read(native, 0, -1, 128, 33);
                Check(read.Status == 0 && read.Text == legacy.Text && read.Next == legacy.Text.Length,
                    $"Actual ACP reads retain single-byte and DBCS conversion (code page {legacy.CodePage}, status {read.Status:X8}, next {read.Next})");
                var wide = Read(native, 0, legacy.Text.Length, legacy.Text.Length + 1, 0, mode: 2);
                Check(wide.Status == 0 && wide.Text == legacy.Text && core.GetText() == legacy.Text,
                    "DBCS general and bounded wide getters preserve malformed lead bytes and subsequent spaces or line endings");
                for (var start = 0; start <= legacy.Text.Length; start++)
                for (var end = start; end <= legacy.Text.Length; end++)
                {
                    var slice = Read(native, start, end, 128, 33, mode: 1);
                    Check(slice.Status == 0 && slice.Text == legacy.Text[start..end],
                        "Legacy ACP slices use character offsets across physical line boundaries");
                }
            }
            foreach (var (codePage, charset, text) in new[] {
                (0, WinUIEditor.CharacterSet.ShiftJis, "・\uF8F0\n"),
                (932, WinUIEditor.CharacterSet.Ansi, "あ\n") })
            {
                native.ClearAll();
                native.CodePage = codePage;
                native.StyleSetCharacterSet((int)WinUIEditor.StylesCommon.Default, charset);
                byte[] bytes = [0x82, 0xa0, 10];
                native.AddTextFromBuffer(bytes.Length, bytes.AsBuffer());
                var read = Read(native, 0, -1, 128, 33);
                var wide = Read(native, 0, text.Length, text.Length + 1, 0, mode: 2);
                Check(read.Status == 0 && read.Next == text.Length && read.Text == text &&
                    wide.Status == 0 && wide.Text == text && core.GetText() == text,
                    "Document code page controls character geometry while a single-byte document retains its style charset decoder");
            }
            native.StyleSetCharacterSet((int)WinUIEditor.StylesCommon.Default, WinUIEditor.CharacterSet.Default);
            native.CodePage = 65001;
            foreach (var malformed in new[] {
                (Bytes: new byte[] { 0x61, 0x80, 0x62 }, Text: "a\uFFFDb"),
                (Bytes: new byte[] { 0x61, 0xc3, 0x28, 0x62 }, Text: "a\uFFFD(b"),
                (Bytes: new byte[] { 0xe1, 0x80, 0x62 }, Text: "\uFFFD\uFFFDb"),
                (Bytes: new byte[] { 0xc0, 0xaf, 0x62 }, Text: "\uFFFD\uFFFDb"),
                (Bytes: new byte[] { 0xf0, 0x9f, 0x98 }, Text: "\uFFFD\uFFFD\uFFFD") })
            {
                native.ClearAll();
                native.AddTextFromBuffer(malformed.Bytes.Length, malformed.Bytes.AsBuffer());
                var acp = Read(native, 0, -1, 128, 33);
                var wide = Read(native, 0, malformed.Text.Length, malformed.Text.Length + 1, 0, mode: 2);
                Check(acp.Status == 0 && acp.Next == malformed.Text.Length && acp.Text == malformed.Text &&
                    wide.Status == 0 && wide.Text == malformed.Text && core.GetText() == malformed.Text,
                    "ACP, bounded wide and general host text use the document's per-invalid-byte UTF-16 policy");
                for (var offset = 0; offset <= malformed.Bytes.Length; offset++)
                {
                    core.SetTextSelectionPosition(offset, offset);
                    core.GetTextSelectionPosition(out var start, out var end);
                    Check(native.CurrentPos == offset && native.Anchor == offset && start == offset && end == offset,
                        "Host UTF-16 selection round-trips preserve standalone malformed bytes rather than rounding them away");
                }
            }
            foreach (var source in new[] { "😀tail", "A😀B\r中😀" })
            {
                core.SetText(source);
                for (var offset = 0; offset <= source.Length; offset++)
                {
                    var expected = offset > 0 && offset < source.Length && char.IsLowSurrogate(source[offset]) &&
                        char.IsHighSurrogate(source[offset - 1]) ? offset + 1 : offset;
                    core.SetTextSelectionPosition(offset, offset);
                    core.GetTextSelectionPosition(out var start, out var end);
                    Check(start == expected && end == expected, "Host UTF-16 positions ceil to a complete scalar boundary");
                }
            }
            core.SetText("😀tail");
            Check(native.PositionRelativeCodeUnits(0, 1) == 2 && native.PositionRelativeCodeUnits(0, 2) == 4 &&
                native.PositionRelativeCodeUnits(2, 1) == 4 && native.PositionRelativeCodeUnits(2, -1) == 0,
                "Public code-unit movement preserves native midpoint and continuation semantics");
            core.RestoreTextSelectionPosition(1, 1);
            Check(native.CurrentPos == 4 && native.Anchor == 4, "Stale metadata inside a surrogate restores beside it, not at BOF");
            log.AppendLine("PASS: actual native ACP/CoreText/bounded-wide reads, buffer/run canaries, midpoint movement and host scalar rounding.");
        }
        finally { core.Dispose(); }
    }

    private static void CheckLockFaults(WinUIEditor.Editor native, WinUIEditor.EditorBaseControl view)
    {
        const string source = "😀\r\0z";
        SetRaw(native, source);
        var revision = native.DocumentRevision;
        var selection = native.SelectionRevision;
        Check(native.PrivateLexerCall(LockProbeOpcode, 0) == 6,
            "All six fault scenarios execute the actual native CoreText session and queue dispatcher");
        Check(native.DocumentRevision == revision && native.SelectionRevision == selection && !view.HasTextStoreLock,
            "CoreText fault injection preserves text/selection revisions and releases every acquired lock");
        var read = Read(native, 0, source.Length, 128, 33);
        Check(read.Status == 0 && read.Text == source && read.Next == source.Length && !view.HasTextStoreLock,
            "A real text-store read reacquires and releases its lock after every injected failure");
    }

    private static void SetRaw(WinUIEditor.Editor native, string source)
    {
        native.ClearAll();
        native.CodePage = 65001;
        native.AddText(Encoding.UTF8.GetByteCount(source), source);
        native.SetSel(0, 0);
        native.EmptyUndoBuffer();
    }

    private static ReadResult Read(WinUIEditor.Editor native, int start, int end, int plainCapacity, int runCapacity,
        int nullPointers = 0, int mode = 0)
    {
        var bytes = new byte[ProbeBytes];
        Array.Fill(bytes, (byte)0x5a);
        void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), value);
        Put(0, 0x4e505453); Put(4, mode); Put(8, start); Put(12, end);
        Put(16, plainCapacity); Put(20, runCapacity); Put(24, nullPointers);
        Put(28, 0); Put(32, 0); Put(36, 0); Put(40, start);
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            Check(native.PrivateLexerCall(ProbeOpcode, unchecked((ulong)buffer.ToInt64())) == 1, "The actual native read probe is available");
            Marshal.Copy(buffer, bytes, 0, bytes.Length);
        }
        finally { Marshal.FreeHGlobal(buffer); }
        int Get(int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
        var status = Get(28);
        if (status < 0) return new(status, string.Empty, 0, 0, Get(40), 0);
        var length = Get(32);
        var count = Get(36);
        Check(length is >= 0 and <= 1024 && count >= 0 && count <= runCapacity, "Native read counts stay within the probe buffers");
        var chars = new char[length];
        for (var index = 0; index < chars.Length; index++)
            chars[index] = (char)BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(TextOffset + (index + 1) * 2, 2));
        var written = length + (mode == 2 && plainCapacity != 0 ? 1 : 0);
        Check(bytes[TextOffset] == 0x5a && bytes[TextOffset + 1] == 0x5a, "Plain leading canary remains intact");
        for (var index = written + 1; index < 1026; index++)
            Check(bytes[TextOffset + index * 2] == 0x5a && bytes[TextOffset + index * 2 + 1] == 0x5a,
                "Plain trailing canaries remain intact");
        Check(Get(RunsOffset) == 0x5a5a5a5a && Get(RunsOffset + 4) == 0x5a5a5a5a, "Run leading canary remains intact");
        for (var index = count + 1; index < 35; index++)
            Check(Get(RunsOffset + index * 8) == 0x5a5a5a5a && Get(RunsOffset + index * 8 + 4) == 0x5a5a5a5a,
                "Run trailing canaries remain intact");
        var units = 0;
        for (var index = 0; index < count; index++) units += Get(RunsOffset + (index + 1) * 8);
        return new(status, new string(chars), count, units, Get(40), count == 0 ? 0 : Get(RunsOffset + 12));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
