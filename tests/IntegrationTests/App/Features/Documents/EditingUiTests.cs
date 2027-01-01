// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Controls;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Views.Settings;
using Notepads.Presentation.Workspace;
using NotepadsIntegrationTests;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class EditingUiTests
{
    private static async Task MeasureFindFrameAsync(FindAndReplaceTextBox input, string text, StringBuilder log)
    {
        var rendered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        long start = 0, applied = 0, rendering = 0;
        void OnRendering(object sender, object args)
        {
            if (applied != 0 && rendering == 0) rendering = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        void OnRendered(object sender, RenderedEventArgs args)
        {
            if (rendering != 0) rendered.TrySetResult(System.Diagnostics.Stopwatch.GetTimestamp());
        }

        CompositionTarget.Rendering += OnRendering;
        CompositionTarget.Rendered += OnRendered;
        try
        {
            start = System.Diagnostics.Stopwatch.GetTimestamp();
            input.TestBeginPaste()(text);
            applied = System.Diagnostics.Stopwatch.GetTimestamp();
            var frame = await rendered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(input.InputText == text && input.SelectionStart == input.Text.Length &&
                input.SelectionLength == 0 && input.CanUndo && input.ReadyToSubmit() &&
                ReferenceEquals(FocusManager.GetFocusedElement(), input),
                "The first rendered Find frame retains the complete query, focus and caret.");
            log.AppendLine($"PASS: Find frame QPC {start} {applied} {rendering} {frame} {System.Diagnostics.Stopwatch.Frequency}");
        }
        finally
        {
            CompositionTarget.Rendering -= OnRendering;
            CompositionTarget.Rendered -= OnRendered;
        }
    }

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "HandleFindAndReplaceButtonAsync")]
    private static extern Task HandleFindButtonAsync(TextEditor editor, object sender, FindAndReplaceEventArgs request);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "FindAndReplaceControl_OnKeyDown")]
    private static extern void FindPanelKeyDown(TextEditor editor, object sender, KeyRoutedEventArgs args);

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "GoToControl_OnKeyDown")]
    private static extern void GoToPanelKeyDown(TextEditor editor, object sender, KeyRoutedEventArgs args);

    internal static async Task RunAsync(StringBuilder log)
    {
        await ControlsMigrationTests.RunAsync(log);
        await using var host = await FeatureTestHost.CreateAsync();
        const string original = "cat Cat scatter cat\rsecond line\rthird";
        var editor = await OpenAsync(host, "find.txt", Encoding.UTF8.GetBytes(original));
        await AccessibilityFeatureTests.CheckPageAsync(host, log);
        await FeatureUI.SettingsAsync<AdvancedSettingsPage>(host.Page, "Advanced");
        var pane = host.Page.TestFeatureSettingsPane;
        var paneClosed = false;
        void OnPaneClosed(SplitView sender, object args)
        {
            paneClosed = true;
            log.AppendLine($"OBSERVED: PaneClosed focus={FocusManager.GetFocusedElement()?.GetType().Name}.");
        }
        pane.PaneClosed += OnPaneClosed;
        try
        {
            editor.TestNativeCore.SetTextSelectionPosition(0, 3);
            Selection(editor, 0, 3, "The cold Find fixture must begin with the intended native selection");
            Check(editor.TestNativeCore.GetSearchString() == "cat", "The native selection must provide cat before opening Find.");
            Check(pane.IsPaneOpen, "Settings must be open before starting the close and Find in one turn.");
            pane.IsPaneOpen = false;
            editor.ShowFindAndReplaceControl(showReplaceBar: false);
            await UntilAsync(() => paneClosed, "The settings pane must complete its real close event.");
        }
        finally { pane.PaneClosed -= OnPaneClosed; }
        var find = editor.TestFindControl;
        // FocusManager can report the new target before its routed GotFocus
        // handler runs. Wait for its observable selection effect as well.
        await UntilUiAsync(() => editor.TestFindVisible && find.IsLoaded &&
            ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput) &&
            find.TestFindInput.Text == "cat" && find.TestFindInput.SelectionStart == 0 && find.TestFindInput.SelectionLength == 3,
            "Find must prefill, focus and select the editor's selected search text.", () => find.TestInputState);
        host.Page.TestRestoreEditorFocus();
        Check(ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput) &&
            find.TestFindInput.SelectionStart == 0 && find.TestFindInput.SelectionLength == 3,
            "A delayed settings close must preserve Find focus and its selection.");
        Check(!find.TestReplaceVisible && !find.TestReplaceButton.IsEnabled && !find.TestReplaceAllButton.IsEnabled,
            "Find-only mode must disable replacement actions.");
        var input = (FindAndReplaceTextBox)find.TestFindInput;
        // Check viewport restoration separately from the timed operations.
        var viewport = input.TestViewport;
        var originalClip = viewport?.ReadLocalValue(UIElement.ClipProperty);
        var originalView = viewport?.Content as FrameworkElement;
        var originalContent = viewport?.ReadLocalValue(ContentControl.ContentProperty);
        var initialPadding = input.Padding;
        var initialFont = input.FontFamily.Source;
        var initialLocalFont = input.ReadLocalValue(Control.FontFamilyProperty);
        input.TestBeginPaste()(new string('测', 1024 * 1024 - 1) + "🌿");
        Check(input.Text == "cat" && input.SelectionLength == 3, "An oversize paste must not truncate or replace a search.");
        input.TestBeginPaste()("abc\0def");
        Check(input.InputText == "cat" && !input.ReadyToSubmit(), "A NUL-containing paste must not submit a prefix: " + input.InputText);
        input.SetInput("abc\0def");
        Check(!input.HasInput && !input.AcceptsReturn, "A counted NUL selection cannot prefill a truncated query.");
        input.SetInput("cat");
        input.SelectAll();
        var superseded = input.TestBeginPaste();
        input.SetInput("cat");
        Check(!input.PastePending && input.ReadyToSubmit(), "A same-value prefill supersedes clipboard requests.");
        superseded("stale");
        Check(input.Text == "cat", "A stale completion cannot overwrite a same-value prefill.");
        var delayedPaste = input.TestBeginPaste();
        input.Select(1, 1);
        input.TestBeginPaste()("🌿\r\nignored");
        delayedPaste("stale");
        Check(input.Text == "c🌿t" && input.SelectionStart == 3 && input.SelectionLength == 0,
            "Paste respects a partial selection, scalar width, single-line semantics and a newer paste.");
        var mixed = string.Concat(Enumerable.Repeat("测a🌿👩🏽‍💻", 1100)) + "ZZ-end";
        input.SelectAll();
        // Measure the first long paste independently. Keep the query on
        // screen until XAML finishes a frame that began after the edit.
        await MeasureFindFrameAsync(input, mixed, log);
        Check(originalView is { IsLoaded: true } && ReferenceEquals(originalView, input.TestViewport.Content) &&
            ReferenceEquals(viewport, input.TestViewport) && Equals(viewport.ReadLocalValue(ContentControl.ContentProperty), originalContent),
            "The first frame retains the loaded text view, its local content value and its scroll host.");
        input.SelectAll();
        input.TestBeginPaste()("c🌿t");
        input.SelectAll();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        input.TestBeginPaste()(mixed);
        Check(input.InputText == mixed && input.SelectionStart == input.Text.Length,
            "Admitted long mixed input must remain a single complete query.");
        input.SelectAll();
        input.TestBeginPaste()("cat");
        Check(input.InputText == "cat" && input.Text == "cat" && !input.TestProjected && input.Padding.Equals(initialPadding),
            "Replacing a long input must restore normal single-line navigation.");
        log.AppendLine($"PASS: bounded Find paste and stale clipboard completion, mixed input round trip {watch.ElapsedMilliseconds} ms.");
        input.SelectAll();
        // Keep the timed round trip above comparable with older builds.
        // Check committed text, the real selection and focus after the dispatcher
        // delivers any deferred XAML events, including those from undo/redo.
        input.TestBeginPaste()(mixed);
        await Task.Yield();
        Check(ReferenceEquals(FocusManager.GetFocusedElement(), input) &&
            input.SelectionStart == input.Text.Length && input.SelectionLength == 0 &&
            input.InputText == mixed && input.CanUndo && input.ReadyToSubmit() &&
            input.FontFamily.Source == initialFont && Equals(input.ReadLocalValue(Control.FontFamilyProperty), initialLocalFont),
            "A large paste leaves Find focused, editable and ready at the logical end.");
        Check(viewport != null && ReferenceEquals(viewport.Content, originalView) &&
            Equals(viewport.ReadLocalValue(UIElement.ClipProperty), originalClip),
            "A dense paste must restore the template viewport before rendering.");
        input.Undo();
        await UntilUiAsync(() => input.Text == "cat" && !input.TestProjected && input.CanRedo,
            "One undo restores the previous query.", () => find.TestInputState);
        input.Redo();
        await UntilUiAsync(() => input.InputText == mixed && input.TestProjected && input.AcceptsReturn,
            "One redo restores the full mixed query.", () => find.TestInputState);
        input.SelectAll();
        watch.Restart();
        input.TestBeginPaste()(mixed);
        var repeated = watch.ElapsedMilliseconds;
        Check(input.InputText == mixed && input.SelectionStart == input.Text.Length && input.SelectionLength == 0 &&
            input.ReadyToSubmit(), "Repeating a long paste must put the caret at the end.");
        watch.Restart();
        input.TestBeginPaste()("!");
        var append = watch.ElapsedMilliseconds;
        Check(input.InputText == mixed + "!" && input.SelectionStart == input.Text.Length && input.CanUndo,
            "Appending to a projected query must preserve all prior text.");
        input.Undo();
        await UntilUiAsync(() => input.InputText == mixed && input.TestProjected && input.AcceptsReturn,
            "Undo removes just the appended fragment.", () => find.TestInputState);
        log.AppendLine($"PASS: long Find repeated paste {repeated} ms, append {append} ms.");
        input.SelectAll();
        input.TestBeginPaste()("cat");
        input.SelectAll();
        // Replay the range and selection reported by TSF after replacing
        // only the first part of a projected selection. Use a different cut
        // position from the OS trace and a supplementary character as input.
        var sample = string.Concat(Enumerable.Repeat("测a🌿👩🏽‍💻", 130));
        input.SetInput(sample);
        input.Select(0, 1);
        input.TestBeginPaste()("新");
        Check(input.InputText == "新" + sample[1..] && input.SelectionStart == 1 && input.SelectionLength == 0,
            "A same-width edit preserves both the projected suffix and the caret.");
        input.SetInput(sample);
        var projectedSample = input.Text;
        var remainder = projectedSample[(projectedSample.IndexOf('\r') + 1)..];
        input.SelectAll();
        input.TestBeginOverwrite();
        input.TestEndOverwrite(0);
        Check(input.Text == projectedSample, "Cancelling composition must preserve the selected query.");
        input.Select(0, projectedSample.Length - remainder.Length);
        input.TestBeginOverwrite();
        input.SelectedText = "🌿";
        input.SelectAll();
        input.TestEndOverwrite(2);
        Check(input.Text == "🌿" + remainder, "A partial selection keeps its intended suffix.");
        input.SetInput(sample);
        input.SelectAll();
        input.TestBeginOverwrite();
        input.SelectedText = "z" + remainder + "!";
        input.SelectAll();
        input.TestEndOverwrite(1);
        Check(input.Text == "z" + remainder + "!", "Do not trim text that differs from the original suffix.");
        input.SetInput(sample);
        input.SelectAll();
        input.TestBeginOverwrite();
        input.SelectedText = "🌿" + remainder;
        input.SelectAll();
        input.TestEndOverwrite(2, 1);
        Check(input.Text == "🌿" + remainder, "A nonzero composition start is not a full overwrite.");
        foreach (var loseFocus in new[] { false, true })
        {
            input.SetInput(sample);
            input.SelectAll();
            input.TestBeginOverwrite();
            input.SelectedText = "🌿" + remainder;
            input.SelectAll();
            input.TestBeginPaste()("fox");
            if (loseFocus) input.TestInterruptInput();
            input.TestEndOverwrite(2);
            Check(input.Text == "🌿" && !input.ReadyToSubmit(),
                "Synchronous correction cannot validate a rejected clipboard request.");
        }
        input.SetInput(sample);
        input.SelectAll();
        input.TestBeginOverwrite();
        input.SelectedText = "🌿" + remainder;
        input.TestInterruptInput();
        input.TestEndOverwrite(2);
        Check(input.Text == "🌿", "A collapsed native selection on focus loss cannot retain a verified suffix.");
        input.SetInput(sample);
        input.SelectAll();
        input.TestBeginOverwrite();
        input.SelectedText = "🌿" + remainder;
        input.Select(2, 0);
        input.TestEndOverwrite(2);
        Check(input.Text == "🌿", "A caret collapsed before focus loss cannot retain verified projected paragraphs.");
        input.SetInput(sample);
        input.SelectAll();
        input.TestBeginOverwrite();
        input.SelectedText = "🌿" + remainder;
        input.SelectAll();
        input.TestEndOverwrite(2);
        await UntilUiAsync(() => input.Text == "🌿" && input.SelectionStart == 2 && input.SelectionLength == 0 &&
            !input.TestProjected && input.Padding.Equals(initialPadding), "An IME overwrite keeps only the composed text.",
            () => find.TestInputState);
        input.SelectAll();
        input.SetInput(mixed);
        var fullDisplay = input.Text;
        var firstBreak = fullDisplay.IndexOf('\r');
        var anchor = fullDisplay.IndexOf('a', firstBreak);
        input.Select(anchor, 0);
        Check(input.TestMoveToProjectionEdge(VirtualKey.Home) && input.SelectionStart == 0 &&
            input.SelectionLength == 0, "Home moves past projected rows to the start of the query.");
        input.Select(anchor, 0);
        Check(input.TestMoveToProjectionEdge(VirtualKey.End) && input.SelectionStart == fullDisplay.Length &&
            input.SelectionLength == 0, "End moves past projected rows to the end of the query.");
        Check(input.TestMoveToProjectionEdge(VirtualKey.Home, extend: true) && input.SelectionLength == firstBreak,
            "Shift+Home at the end uses the IME-safe logical select-all");
        input.Select(anchor, 0);
        Check(input.SelectionStart == anchor && input.SelectionLength == 0,
            $"Expected a caret at {anchor}, got {input.SelectionStart}+{input.SelectionLength}");
        Check(input.TestMoveToProjectionEdge(VirtualKey.Home, extend: true) && input.SelectionStart == 0 &&
            input.SelectionLength == anchor, "Shift+Home reaches across projected rows");
        input.Select(anchor, 0);
        Check(input.TestMoveToProjectionEdge(VirtualKey.End, extend: true) && input.SelectionStart == anchor &&
            input.SelectionLength == fullDisplay.Length - anchor, "Shift+End reaches the logical end");
        foreach (var forward in new[] { false, true })
        {
            input.Select(anchor, 0);
            await Task.Yield();
            input.Select(forward ? anchor : anchor - 1, 1);
            await Task.Yield();
            Check(input.TestMoveToProjectionEdge(forward ? VirtualKey.End : VirtualKey.Home, extend: true) &&
                input.SelectionStart == (forward ? anchor : 0) &&
                input.SelectionLength == (forward ? fullDisplay.Length - anchor : anchor),
                "Extending an existing selection must cross synthetic paragraph boundaries.");
        }
        input.Select(firstBreak, 0);
        await Task.Yield();
        input.SelectQuery();
        await Task.Yield();
        Check(input.TestMoveToProjectionEdge(VirtualKey.End, extend: true) &&
            input.SelectionStart == 0 && input.SelectionLength == firstBreak,
            "Ctrl+A and Shift+End must not drop the first projected paragraph.");
        Check(input.InputText == mixed && input.SelectionStart == 0 && input.SelectionLength == firstBreak,
            "A long select-all retains the original query and exposes an intact first paragraph to the IME.");
        input.TestBeginOverwrite();
        Check(!input.ReadyToSubmit(), "Candidate text must never reach a search or replacement.");
        Check(!input.TestMoveToProjectionEdge(VirtualKey.End) && input.SelectionLength == firstBreak,
            "The IME retains navigation while a candidate is active.");
        input.SelectedText = "你";
        input.TestEndOverwrite(1);
        await UntilUiAsync(() => input.InputText == "你" && input.Text == "你" && input.SelectionStart == 1 &&
            input.SelectionLength == 0 && input.ReadyToSubmit(), "Committing the candidate replaces the entire query.",
            () => find.TestInputState);
        input.Undo();
        await UntilUiAsync(() => input.Text == fullDisplay && input.CanRedo,
            "One undo restores every projected paragraph after a committed candidate.", () => find.TestInputState);
        string EdgeState() => $"offset={viewport.HorizontalOffset},{viewport.VerticalOffset}/{viewport.ScrollableHeight}, " +
            $"multiline={input.AcceptsReturn}, width={input.ActualWidth}, height={viewport.ExtentHeight}, " +
            $"mode={viewport.VerticalScrollMode}/{viewport.VerticalScrollBarVisibility}, " +
            $"rect={input.GetRectFromCharacterIndex(fullDisplay.Length - 1, true)}";
        await UntilUiAsync(() => input.TestProjected && viewport.ScrollableHeight > 0,
            "Undo must restore the full native scroll extent.", EdgeState);
        input.Select(0, 0);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        input.Select(fullDisplay.Length, 0);
        await UntilUiAsync(() => Math.Abs(viewport.VerticalOffset - viewport.ScrollableHeight) < 1 &&
            input.SelectionStart == fullDisplay.Length && input.SelectionLength == 0 && input.CanRedo,
            "End reveals the last paragraph without invalidating redo.", EdgeState);
        log.AppendLine($"OBS: restored query after navigation {EdgeState()}");
        input.Select(fullDisplay.Length - 1, 0);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(Math.Abs(viewport.VerticalOffset - viewport.ScrollableHeight) < 1 && input.CanRedo,
            "Left following End must still expose the last paragraph. " + EdgeState());
        input.Redo();
        await UntilUiAsync(() => input.Text == "你", "One redo restores only the candidate.", () => find.TestInputState);
        input.SetInput(mixed);
        input.SelectQuery();
        input.TestBeginOverwrite();
        input.SelectedText = string.Empty;
        input.TestEndOverwrite(0);
        await UntilUiAsync(() => input.Text == fullDisplay && input.ReadyToSubmit(),
            "Cancelling a projected overwrite restores the whole original query.", () => find.TestInputState);
        if (input.CanRedo) input.Redo();
        Check(input.Text == fullDisplay, "Redo after cancellation must not expose an incomplete projection.");
        input.SelectQuery();
        input.TestBeginPaste()("cat");
        Check(input.Text == "cat", "Pasting over a logical select-all must replace every paragraph.");
        input.SetInput(mixed);
        input.SelectQuery();
        input.Select(1, 1);
        input.TestBeginOverwrite();
        input.SelectedText = "你";
        input.TestEndOverwrite(1, 1);
        Check(input.InputText == mixed[..1] + "你" + mixed[2..], "A moved selection invalidates full replacement.");

        // Simulate the owner disabling commands while RichEdit closes its undo unit.
        input.SetInput(mixed);
        input.SelectQuery();
        input.TestBeginOverwrite();
        input.SelectedText = "你";
        input.TestEndOverwrite(1);
        input.IsEnabled = false;
        input.IsEnabled = true;
        await Task.Yield();
        await UntilUiAsync(input.ReadyToSubmit, "A completed composition must settle after re-enabling Find.",
            () => find.TestInputState);
        Check(input.InputText == "你", $"Disabling during commit must not submit the old suffix. Length={input.InputText.Length}");
        // Disabling the field moved focus. Focus() changes the target before
        // GotFocus selects the query. Do not race that pending select-all
        // against the next simulated edit or clipboard callback.
        if (!ReferenceEquals(FocusManager.GetFocusedElement(), input))
        {
            var refocused = false;
            void OnRefocused(object sender, RoutedEventArgs args) => refocused = true;
            input.GotFocus += OnRefocused;
            try
            {
                Check(input.Focus(FocusState.Programmatic), "Refocus Find after enabling it");
                await UntilUiAsync(() => refocused && ReferenceEquals(FocusManager.GetFocusedElement(), input) &&
                    input.SelectionStart == 0 && input.SelectionLength == input.Text.Length,
                    "Refocusing Find must finish selecting the committed query.", () => find.TestInputState);
            }
            finally { input.GotFocus -= OnRefocused; }
        }
        input.SetInput(mixed);
        input.SelectQuery();
        Check(input.SelectionLength == firstBreak, "The interrupted composition starts on a single paragraph.");
        input.TestBeginOverwrite();
        input.SelectedText = "候";
        input.TestInterruptInput();
        input.TestEndOverwrite(1);
        await Task.Yield();
        await UntilUiAsync(input.ReadyToSubmit, "A focus change must settle the native edit.", () => find.TestInputState);
        Check(input.InputText == "候", $"Focus loss before composition end must not publish stale text. Length={input.InputText.Length}");

        input.SetInput(mixed);
        input.SelectQuery();
        try
        {
            Check(input.TestCopyProjection() && await TestClipboard.GetContent().GetTextAsync() == mixed &&
                input.SelectionLength == firstBreak, "Copy retains a safe selection for the next composition.");
        }
        finally { TestClipboard.Reset(); }
        input.TestBeginOverwrite();
        input.SelectedText = "n";
        input.TestInterruptInput();
        Check(!input.ReadyToSubmit(), "An interrupted composition cannot be submitted while cancellation is pending.");
        await UntilUiAsync(() => input.InputText == mixed, "A missing end notification restores the original query.",
            () => find.TestInputState);
        input.SelectQuery();
        input.TestBeginOverwrite();
        input.SelectedText = "改";
        input.TestEndOverwrite(1);
        input.SetInput("new");
        await Task.Yield();
        Check(input.InputText == "new" && input.ReadyToSubmit(), "A later prefill wins over an obsolete commit.");
        input.SetInput(mixed);
        input.SelectQuery();
        input.TestBeginOverwrite();
        input.SelectedText = fullDisplay[..firstBreak];
        input.Select(firstBreak, 0);
        input.TestEndOverwrite(firstBreak);
        input.TestBeginOverwrite();
        input.TestEndOverwrite(0);
        await UntilUiAsync(() => input.Text == fullDisplay[..firstBreak] && input.ReadyToSubmit(),
            "Cancelling the next word retains a committed prefix identical to the original first paragraph.",
            () => find.TestInputState);
        input.Undo();
        Check(input.Text == fullDisplay, "Undo of the same-prefix commit restores the complete projection.");
        input.SetInput(mixed);
        input.SelectQuery();
        input.TestBeginOverwrite();
        input.SelectedText = "你";
        input.TestEndOverwrite(1);
        input.Select(1, 0);
        input.TestBeginOverwrite();
        input.SelectedText = "好";
        input.TestEndOverwrite(1, 1);
        await UntilUiAsync(() => input.Text == "你好" && input.ReadyToSubmit(),
            "A second composition before dispatch shares the first overwrite.", () => find.TestInputState);
        input.Undo();
        Check(input.Text == fullDisplay, "Undo after adjacent compositions restores the full query.");
        input.SelectAll();
        var fragment = string.Concat(Enumerable.Repeat("A中אב", 160));
        input.TestBeginPaste()(fragment);
        input.TestBeginPaste()(fragment);
        Check(input.AcceptsReturn && input.Text.Contains('\r') && input.InputText == fragment + fragment,
            "Two small pastes must not bypass mixed paragraph segmentation.");
        input.Select(45, 10);
        var prefix = input.Text[..45].Replace("\r", "");
        var suffix = input.Text[55..].Replace("\r", "");
        input.TestBeginPaste()("🚀中abc");
        Check(input.InputText == prefix + "🚀中abc" + suffix &&
            input.Text[..input.SelectionStart].Replace("\r", "") == prefix + "🚀中abc",
            "Replacing across a synthetic break preserves the logical suffix and caret.");
        input.SelectAll();
        try
        {
            TestClipboard.FlushFailure = new InvalidOperationException("Injected clipboard failure");
            Check(input.TestCutProjection() && input.InputText == prefix + "🚀中abc" + suffix,
                "A clipboard persistence failure must not delete a projected selection.");
            TestClipboard.FlushFailure = null;
            TestClipboard.DuringFlush = () => input.Select(0, 1);
            Check(input.TestCutProjection() && input.InputText == prefix + "🚀中abc" + suffix &&
                input.SelectionLength == 1, "Clipboard reentrancy must not cut a different selection.");
            TestClipboard.DuringFlush = null;
            input.SelectAll();
            Check(input.TestCutProjection() && input.Text.Length == 0 &&
                await TestClipboard.GetContent().GetTextAsync() == prefix + "🚀中abc" + suffix,
                "A projected cut removes only after flush and never copies synthetic breaks.");
        }
        finally { TestClipboard.Reset(); }
        input.SetInput(mixed);
        input.SelectQuery();
        try
        {
            TestClipboard.AcceptWrites = false;
            Check(input.TestCutProjection() && input.Text == fullDisplay && input.SelectionLength == firstBreak,
                "A rejected cut must preserve the IME-safe selection.");
            TestClipboard.AcceptWrites = true;
            TestClipboard.FlushFailure = new InvalidOperationException("Injected persistence failure");
            Check(input.TestCutProjection() && input.Text == fullDisplay && input.SelectionLength == firstBreak,
                "A failed flush must preserve the IME-safe selection.");
            TestClipboard.FlushFailure = null;
            Check(input.TestCopyProjection() && await TestClipboard.GetContent().GetTextAsync() == mixed,
                "After a failed cut the selected prefix must still represent the full query.");
            TestClipboard.DuringFlush = () => input.Select(0, 1);
            Check(input.TestCutProjection() && input.Text == fullDisplay && input.SelectionLength == 1,
                "A reentrant selection change must cancel a logical full cut.");
            foreach (var duringFlush in new[] { false, true })
            {
                input.SetInput(mixed);
                input.SelectQuery();
                var inFlight = duringFlush ? input.TestBeginPaste() : null;
                TestClipboard.DuringFlush = inFlight == null ? null : () => inFlight("stale");
                Check(input.TestCutProjection() && input.Text.Length == 0 && input.ReadyToSubmit() &&
                    await TestClipboard.GetContent().GetTextAsync() == mixed,
                    $"A logical cut removes and copies all paragraphs, pending paste={duringFlush}");
            }
        }
        finally { TestClipboard.Reset(); }
        // SelectQuery can still have a scroll-to-origin request pending.
        // Finish the previous cut and its empty layout before starting
        // an unrelated last-row scroll in the same TextBox.
        await UntilUiAsync(() => !input.TestProjected && viewport.ScrollableHeight == 0,
            "The completed cut returns to an empty single line.", () => find.TestInputState);
        // A short final paragraph can inherit the previous full row's
        // horizontal offset when a small paste crosses a projection break.
        var fullRow = new string('中', 48 * 100 - 6) + "ZZ-end";
        foreach (var tailFragment in new[] { "QQQ", "测测测" })
        {
            input.SetInput(fullRow);
            await UntilUiAsync(() => viewport.ScrollableHeight > 0,
                "The long query has measurable projected rows.", () => find.TestInputState);
            input.Select(input.Text.Length - 1, 0);
            await UntilUiAsync(() => viewport.HorizontalOffset > 0 && viewport.VerticalOffset > 0,
                "The right edge of the last full row must scroll.", () => $"offset={viewport.HorizontalOffset},{viewport.VerticalOffset}");
            input.TestBeginPaste()(tailFragment);
            Check(input.SelectionStart == input.Text.Length - 1 && input.SelectionLength == 0,
                $"The {tailFragment} paste returns with the caret just before the untouched suffix.");
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            await UntilUiAsync(() => viewport.HorizontalOffset == 0 && input.Text.EndsWith("\r" + tailFragment[1..] + "d", StringComparison.Ordinal) &&
                input.SelectionStart == input.Text.Length - 1 && input.InputText == fullRow[..^1] + tailFragment + "d",
                "A short final row reveals the entire pasted fragment that fits.",
                () => $"tail={tailFragment}, offset={viewport.HorizontalOffset}, view={viewport.ViewportWidth}, " +
                    $"selection={input.SelectionStart}+{input.SelectionLength}/{input.Text.Length}, focus={input.FocusState}");
        }
        input.SelectAll();
        var edgeQuery = new string('测', 48 * 22) + "!";
        input.SelectAll();
        input.TestBeginPaste()(edgeQuery);
        await UntilUiAsync(() => input.Text.EndsWith("\r!", StringComparison.Ordinal) && viewport.ScrollableWidth > 0,
            "A one-letter last paragraph follows a wide paragraph.", () => find.TestInputState);
        input.TestSkipProjectionBreak(true);
        input.SelectedText = string.Empty;
        await UntilUiAsync(() => input.InputText == edgeQuery[..^1] && viewport.HorizontalOffset > 0,
            "Backspace brings the previous wide paragraph's end into view.", () => find.TestInputState);
        input.Undo();
        await UntilUiAsync(() => input.InputText == edgeQuery && viewport.HorizontalOffset == 0,
            "Undo shows the last glyph without retaining the previous paragraph's horizontal offset.",
            () => $"{find.TestInputState} scroll={viewport.HorizontalOffset}");
        input.Select(input.Text.Length - 1, 1);
        try
        {
            TestClipboard.FlushFailure = new InvalidOperationException("Injected clipboard failure");
            Check(input.TestCutProjection() && input.InputText == edgeQuery && input.SelectedText == "!",
                "A failed cut of the final paragraph preserves the exact selection.");
            TestClipboard.FlushFailure = null;
            Check(input.TestCutProjection() && input.InputText == edgeQuery[..^1] && !input.Text.EndsWith('\r') &&
                await TestClipboard.GetContent().GetTextAsync() == "!",
                "Cut removes the trailing break but copies only the explicit selection.");
        }
        finally { TestClipboard.Reset(); }
        foreach (var backwards in new[] { false, true })
        {
            var word = new string('é', 1057);
            input.SetInput(word);
            var separatorIndex = input.Text.LastIndexOf('\r');
            var origin = backwards ? separatorIndex + 1 : separatorIndex;
            input.Select(origin, 0);
            Check(input.TestMoveAcrossBreak(backwards, true) && input.SelectedText.Replace("\r", "") == "é",
                "Shift+Arrow across a synthetic separator selects a real letter");
            Check(input.TestMoveAcrossBreak(!backwards, true) && input.SelectionLength == 0 &&
                input.SelectionStart == origin, "Reversing Shift+Arrow leaves no synthetic separator selected");
            Check(input.TestMoveAcrossBreak(backwards, true), "Extend the selection again for replacement");
            input.SelectedText = "X";
            Check(input.InputText == word.Remove(backwards ? 1055 : 1056, 1).Insert(backwards ? 1055 : 1056, "X"),
                "Typing replaces the selected letter instead of a layout-only break");
            input.SetInput(word);
            input.Select(backwards ? input.Text.Length : 0, 0);
            Check(input.TestDeleteProjectedWord(backwards) && input.Text.Length == 0,
                "A word deletion crosses every synthetic paragraph");
            input.Undo();
            Check(input.InputText == word, "Undo restores the complete word");
            var adjacent = backwards ? "prefix " : " suffix";
            var phrase = backwards ? adjacent + word : word + adjacent;
            input.SetInput(phrase);
            input.Select(backwards ? input.Text.Length : 0, 0);
            Check(input.TestDeleteProjectedWord(backwards) && input.InputText == adjacent,
                "Word deletion stops at real whitespace after crossing synthetic breaks");
            input.Undo();
            Check(input.InputText == phrase, "Undo restores the word and its neighbour together");
        }
        input.SetInput(new string('测', 48) + "🌿" + new string('文', 1100));
        Check(input.Text[48] == '\r', "Fixture has a synthetic break before a surrogate pair.");
        input.Select(49, 0);
        input.TestSkipProjectionBreak(true);
        Check(input.SelectionStart == 48, "Backspace must reach the preceding letter across a projected break.");
        input.TestSkipProjectionBreak(false);
        Check(input.SelectionStart == 49, "Delete must reach the next whole scalar across a projected break.");
        input.Select(47, 2);
        input.TestSkipProjectionBreak(false);
        Check(input.SelectionStart == 47 && input.SelectionLength == 2, "Keep an explicit selection across a break.");
        foreach (var backwards in new[] { true, false })
        {
            foreach (var (display, start, length, expected) in new[]
            {
                ("ABC\rXY", 4, 2, "ABC"),
                ("XY\rABC", 0, 2, "ABC"),
                ("ABC\rX\rY\rDEF", 4, 3, "ABC\rDEF")
            })
            {
                input.SetInput(edgeQuery);
                input.Text = display;
                input.Select(start, length);
                input.TestSkipProjectionBreak(backwards);
                input.SelectedText = string.Empty;
                Check(input.Text == expected, "Deleting selected paragraphs keeps neighbouring text visible and separated.");
            }
            var edge = backwards ? "!\rABC" : "ABC\r!";
            foreach (var (display, caret, expected) in new[]
            {
                (edge, backwards ? 1 : 4, "ABC"),
                (edge, backwards ? 2 : 3, "ABC"),
                ("ABC\r!\rDEF", backwards ? 5 : 4, "ABC\rDEF"),
                ("ABC\r!\rDEF", backwards ? 6 : 3, "ABC\rDEF")
            })
            {
                input.SetInput(edgeQuery);
                input.Text = display;
                input.Select(caret, 0);
                input.TestSkipProjectionBreak(backwards);
                Check(input.SelectionLength > 0, "Delete the isolated character together with one separator.");
                input.SelectedText = string.Empty;
                Check(input.Text == expected, "Either deletion direction removes an empty paragraph without joining its neighbours.");
            }
            // Restore projected mode without repeatedly shaping the large mixed query.
            input.SetInput(edgeQuery);
            input.Text = backwards ? "ABC\r👩🏽‍💻" : "👩🏽‍💻\rABC";
            input.Select(backwards ? input.Text.Length : 0, 0);
            input.TestSkipProjectionBreak(backwards);
            input.SelectedText = string.Empty;
            Check(input.Text == "ABC" && input.InputText == "ABC",
                "Deleting the last grapheme of an edge paragraph must not leave a blank viewport.");
            await UntilAsync(() => !input.TestProjected, "No separators remain after edge deletion");
            input.SetInput(edgeQuery);
            input.Text = backwards ? "👩🏽‍💻\r" : "\r👩🏽‍💻";
            input.Select(backwards ? input.Text.Length : 0, 0);
            input.TestSkipProjectionBreak(backwards);
            Check(input.SelectionLength == input.Text.Length, "Include the whole joined emoji and orphan break.");
            input.SelectedText = string.Empty;
            await UntilAsync(() => input.Text.Length == 0 && !input.TestProjected, "Deletion restores single-line mode");
        }
        input.SetInput(mixed);
        Check(input.InputText == mixed, "A prefilled search must retain its full mixed-script text.");
        input.SelectAll();
        input.TestBeginPaste()(new string('a', 32768));
        Check(input.InputText.Length == 32768 && input.Text == input.InputText, "A long ASCII paste stays a single line.");
        input.TestBeginPaste()("z");
        Check(input.InputText == new string('a', 32768) + "z", "A literal paste can cross the synchronous search threshold.");
        find.TestFindInput.Text = string.Empty;
        await UntilUiAsync(() => find.TestFindInput.Text == string.Empty &&
            !find.TestNextButton.IsEnabled && !find.TestPreviousButton.IsEnabled &&
            !find.TestReplaceButton.IsEnabled && !find.TestReplaceAllButton.IsEnabled,
            "An empty query must disable search and replacement actions.", () => find.TestInputState);
        find.TestFindInput.Text = "cat";
        await UntilUiAsync(() => find.TestFindInput.Text == "cat" && find.TestNextButton.IsEnabled && find.TestPreviousButton.IsEnabled,
            "A nonempty query must re-enable both search directions.", () => find.TestInputState);

        find.TestMatchCase.IsChecked = true;
        find.TestWholeWord.IsChecked = true;
        find.TestOptionsChanged();
        Check(!find.TestRegex.IsEnabled && find.TestOptionIndicatorVisible,
            "Whole-word mode must disable regex and display the options indicator.");
        Invoke(find.TestNextButton);
        await UntilAsync(() => Selected(editor, 16, 19), "Case-sensitive whole-word Next must skip Cat and scatter.");
        Invoke(find.TestPreviousButton);
        await UntilAsync(() => Selected(editor, 0, 3), "Previous must navigate back to the first whole-word match.");
        Check(editor.GetText() == original && !editor.IsModified, "Find navigation must preserve document text and save point.");
        find.TestWholeWord.IsChecked = false;
        find.TestRegex.IsChecked = true;
        find.TestOptionsChanged();
        Check(!find.TestWholeWord.IsEnabled && find.TestRegex.IsEnabled,
            "Regex mode must disable whole-word matching while retaining the active option.");
        find.TestFindInput.Text = "c.t";
        Invoke(find.TestNextButton);
        await UntilAsync(() => Selected(editor, 9, 12), "Regex Next must match the embedded cat in scatter.");
        log.AppendLine("PASS: editing/find actual UI prefill, focus, direction, case/word/regex options and selection.");

        find.TestRegex.IsChecked = false;
        find.TestWholeWord.IsChecked = true;
        find.TestOptionsChanged();
        find.TestFindInput.Text = "cat";
        find.TestToggleReplace();
        await UntilUiAsync(() => find.TestFindInput.Text == "cat" && find.TestReplaceVisible &&
            find.TestReplaceButton.IsEnabled && find.TestReplaceAllButton.IsEnabled,
            "The actual replace toggle must show and enable replacement controls for a nonempty query.", () => find.TestInputState);
        await AccessibilityFeatureTests.CheckFindIconsAsync(find);
        find.TestReplaceInput.Text = "dog";
        var routed = 0;
        FindAndReplaceEventArgs lastRequest = null;
        find.OnFindAndReplaceButtonClicked += (_, request) => { routed++; lastRequest = request; };
        var replacement = (FindAndReplaceTextBox)find.TestReplaceInput;
        replacement.Focus(FocusState.Programmatic);
        await UntilAsync(() => replacement.SelectionLength == 3, "Replacement must be selected before paste.");
        replacement.TestBeginOverwrite();
        Invoke(find.TestReplaceAllButton);
        Check(routed == 0 && editor.GetText() == original, "Do not submit an uncommitted IME replacement.");
        replacement.TestEndOverwrite(0);
        Check(replacement.ReadyToSubmit(), "A cancelled composition releases the replacement field.");
        replacement.TestBeginOverwrite();
        replacement.TestBeginPaste()("fox");
        replacement.TestEndOverwrite(0);
        Check(!replacement.ReadyToSubmit() && replacement.Text == "dog",
            "Rejecting a paste during composition must also block a stale replacement.");
        replacement.SelectAll();
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "候";
        replacement.TestInterruptInput();
        var submittedEarly = replacement.ReadyToSubmit();
        replacement.TestEndOverwrite(1);
        Check(replacement.ReadyToSubmit(), "An actual end event releases the short composition.");

        var longValue = new string('中', 5000);
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "候";
        replacement.TestInterruptInput();
        // A new session can race the pending cancellation. Cancelling the
        // second session must not confirm an unfinished first candidate.
        for (var restart = 0; restart < 2; restart++)
        {
            replacement.TestBeginOverwrite();
            replacement.TestEndOverwrite(0);
        }
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        var restartedReady = replacement.ReadyToSubmit();
        Check(replacement.InputText == longValue && !restartedReady,
            $"A cancelled restart cannot publish an interrupted candidate, length={replacement.InputText.Length}, ready={restartedReady}");
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "候";
        replacement.TestInterruptInput();
        replacement.TestBeginOverwrite();
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(!replacement.ReadyToSubmit() && !replacement.ReadyToSubmit(),
            "The first cancellation callback cannot release a new composition");
        replacement.Select(0, 1);
        replacement.SelectedText = "候";
        replacement.TestEndOverwrite(1);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == "候" && replacement.ReadyToSubmit(),
            "An explicit same-value commit belongs to the restarted session");
        foreach (var lastParagraphOnly in new[] { false, true })
        foreach (var updateStart in new[] { -1, 0, 1 })
        {
            replacement.SetInput(new string('中', 2000));
            replacement.SelectQuery();
            var display = replacement.Text;
            var separator = lastParagraphOnly ? display.LastIndexOf('\r') : display.IndexOf('\r');
            var staleTail = display[(separator + 1)..];
            replacement.TestBeginOverwrite();
            replacement.TestUpdateOverwrite(1);
            replacement.SelectedText = "候选" + staleTail;
            replacement.Select(2, 0);
            if (updateStart < 0) replacement.TestEndWithoutUpdate();
            else replacement.TestEndOverwrite(1, updateStart);
            Invoke(find.TestReplaceAllButton);
            Check(routed == 0 && editor.GetText() == original && replacement.Text == "候选" + staleTail,
                $"Unverified IME tail reached Replace All: lastOnly={lastParagraphOnly}, start={updateStart}, routed={routed}.");
        }
        replacement.SetInput(new string('中', 2000));
        replacement.SelectQuery();
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "候选中";
        replacement.Select(3, 0);
        replacement.TestEndOverwrite(3);
        Check(replacement.ReadyToSubmit() && replacement.InputText == "候选中",
            "A complete candidate may end with the same character as the original input.");
        replacement.SetInput(new string('中', 2000));
        replacement.SelectQuery();
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "新";
        replacement.Select(1, 0);
        replacement.TestEndWithoutUpdate();
        Check(replacement.ReadyToSubmit(), "An unrelated new word has no old suffix to confirm.");
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        var firstRowLength = replacement.SelectionLength;
        replacement.TestBeginOverwrite();
        replacement.Select(0, firstRowLength + 1);
        replacement.SelectedText = "新";
        replacement.TestEndOverwrite(1);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(!replacement.ReadyToSubmit() && replacement.InputText == "新" + longValue[firstRowLength..],
            "Confirm rather than truncating an ambiguous overwrite that consumed the first separator.");
        foreach (var size in new[] { 1025, 2000 })
        foreach (var candidateOnly in new[] { false, true })
        foreach (var committed in new[] { 0, 1 })
        {
            replacement.SetInput(new string('中', size));
            replacement.SelectQuery();
            var restartTail = replacement.Text[(replacement.Text.IndexOf('\r') + 1)..];
            replacement.TestBeginOverwrite();
            replacement.SelectedText = "候" + restartTail;
            replacement.TestInterruptInput();
            if (candidateOnly) replacement.Select(0, 1);
            else replacement.SelectAll();
            replacement.TestBeginOverwrite();
            replacement.SelectedText = candidateOnly ? "新" : "新" + restartTail;
            if (candidateOnly) replacement.Select(1, 0);
            else replacement.SelectAll();
            replacement.TestEndOverwrite(committed);
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            if (committed != 0)
                Check(replacement.ReadyToSubmit() && replacement.InputText == "新",
                    $"Restarting at {size} characters must not submit the remaining projected paragraphs");
            else
                Check(!replacement.ReadyToSubmit(),
                    "An interrupted candidate with no confirmed length cannot submit a stale suffix");
        }
        replacement.SetInput(new string('中', 2000));
        replacement.SelectQuery();
        var untouchedTail = replacement.Text[(replacement.Text.IndexOf('\r') + 1)..];
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "候选" + untouchedTail;
        replacement.TestInterruptInput();
        replacement.Select(0, 1);
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "新";
        replacement.Select(1, 0);
        replacement.TestEndOverwrite(1);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.Text == "新选" + untouchedTail && !replacement.ReadyToSubmit(),
            "A partially reconfirmed candidate cannot implicitly submit the previous paragraphs");
        foreach (var restartAgain in new[] { false, true })
        {
            replacement.SetInput(longValue);
            replacement.SelectQuery();
            replacement.TestBeginOverwrite();
            replacement.SelectedText = "候选";
            replacement.TestInterruptInput();
            replacement.TestBeginOverwrite();
            replacement.Select(0, 1);
            replacement.SelectedText = "新";
            replacement.TestEndOverwrite(1);
            if (restartAgain)
            {
                replacement.TestBeginOverwrite();
                replacement.TestEndOverwrite(0);
            }
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Invoke(find.TestReplaceAllButton);
            Check(routed == 0 && editor.GetText() == original,
                "A partial restart of a logical selection must not submit unconfirmed candidate text.");
        }
        foreach (var nativeValue in new[] { "dog", new string('中', 2000) })
        {
            replacement.SetInput(nativeValue);
            replacement.SelectQuery();
            replacement.TestBeginOverwrite();
            replacement.SelectedText = "候";
            replacement.TestInterruptInput();
            replacement.TestBeginOverwrite();
            replacement.TestEndOverwrite(0);
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Invoke(find.TestReplaceAllButton);
            Check(routed == 0 && editor.GetText() == original,
                "A cancelled native restart cannot submit an unfinished replacement.");
        }
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "你";
        replacement.TestEndOverwrite(1);
        replacement.Select(1, 0);
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "好";
        replacement.TestInterruptInput();
        replacement.TestBeginOverwrite();
        replacement.Select(1, 1);
        replacement.SelectedText = "好";
        replacement.TestEndOverwrite(1, 1);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == "你好" && replacement.ReadyToSubmit(),
            "An explicit same-value restart after a committed word retains both words.");
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "你";
        replacement.TestEndOverwrite(1);
        replacement.Select(1, 0);
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "好";
        replacement.TestInterruptInput();
        replacement.TestBeginOverwrite();
        replacement.Select(1, 1);
        replacement.SelectedText = "好吗";
        replacement.TestEndOverwrite(2, 1);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == "你好吗" && replacement.ReadyToSubmit(),
            "A fully confirmed restart may change the length of the second word.");
        foreach (var originalInput in new[] { "dog", longValue })
        {
            replacement.SetInput(originalInput);
            replacement.SelectQuery();
            var supersededPaste = replacement.TestBeginPaste();
            replacement.TestBeginOverwrite();
            supersededPaste("stale");
            replacement.SelectedText = "你";
            replacement.TestEndOverwrite(1);
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(replacement.InputText == "你" && replacement.ReadyToSubmit(),
                "A new committed candidate supersedes the earlier paste on the first submit");

            replacement.SetInput(originalInput);
            replacement.SelectQuery();
            var cancelledPaste = replacement.TestBeginPaste();
            replacement.TestBeginOverwrite();
            cancelledPaste("stale");
            replacement.TestEndOverwrite(0);
            Check(replacement.InputText == originalInput && !replacement.ReadyToSubmit(),
                "A cancelled candidate cannot confirm stale input after an interrupted paste");
        }
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.TestBeginPaste()("invalid\0suffix");
        replacement.SelectedText = "新";
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == "新" && replacement.ReadyToSubmit(),
            "A direct edit after a rejected paste must succeed on the first submit");

        foreach (var late in new[] { false, true })
        {
            replacement.SetInput(longValue);
            replacement.SelectQuery();
            var stalePaste = replacement.TestBeginPaste();
            var direct = new string('新', replacement.SelectionLength);
            replacement.SelectedText = direct;
            Check(!replacement.PastePending, "Same-length native input invalidates an outstanding paste");
            if (!late) stalePaste("stale");
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            if (late) stalePaste("stale");
            Check(replacement.InputText == direct && replacement.ReadyToSubmit(),
                "A delayed paste cannot overwrite a same-length edit or restore the old suffix");
        }
        // Replaying a local deletion and deleting a logical select-all
        // can otherwise produce identical native text and collapsed carets.
        foreach (var replay in new[] { true, false })
        {
            replacement.SetInput(longValue);
            var rowEnd = replacement.Text.IndexOf('\r');
            replacement.Select(0, rowEnd);
            replacement.SelectedText = string.Empty;
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            replacement.Undo();
            Check(replacement.CanRedo && replacement.InputText == longValue, "Undo first-row deletion");
            replacement.SelectQuery();
            if (replay) replacement.Redo();
            else replacement.SelectedText = string.Empty;
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(replacement.InputText == (replay ? longValue[rowEnd..] : string.Empty) && replacement.ReadyToSubmit(),
                $"Distinguish local delete redo from logical delete, replay={replay}, length={replacement.InputText.Length}");
            replacement.Undo();
            Check(replacement.InputText == longValue, "Deletion restores the complete query in one undo");
        }
        foreach (var samePrefix in new[] { false, true })
        {
            replacement.SetInput(longValue);
            var rowEnd = replacement.Text.IndexOf('\r');
            replacement.Select(0, rowEnd);
            replacement.SelectedText = "X";
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            replacement.Undo();
            Check(replacement.CanRedo && replacement.InputText == longValue, "Undo restores the projected input");
            replacement.SelectQuery();
            var inserted = samePrefix ? longValue[..rowEnd] : "X";
            replacement.SelectedText = inserted;
            Check(!replacement.ReadyToSubmit(), "A direct overwrite cannot submit before its suffix is removed");
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(replacement.InputText == inserted && replacement.ReadyToSubmit(),
                "Direct input matching a redo value or the selected prefix replaces the entire logical selection");
            replacement.Undo();
            Check(replacement.InputText == longValue, "Undo restores the full input after a same-value overwrite");
        }
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "你";
        replacement.TestBeginPaste()("fox");
        replacement.TestEndOverwrite(1);
        await UntilAsync(() => replacement.Text == "你", "The projected overwrite must settle.");
        var submittedStale = replacement.ReadyToSubmit();

        replacement.SetInput(longValue);
        replacement.SelectQuery();
        // A native replacement is not required to raise KeyDown or start an IME.
        replacement.SelectedText = "X";
        log.AppendLine($"OBS: native overwrite {replacement.Text.Length}, selection {replacement.SelectionStart}+{replacement.SelectionLength}, redo={replacement.CanRedo}, busy={!replacement.ReadyToSubmit()}.");
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        var directLength = replacement.InputText.Length;
        Check(!submittedEarly && !submittedStale && replacement.InputText == "X",
            $"Unexpected replacement admission: early={submittedEarly}, stale={submittedStale}, direct length={directLength}.");
        replacement.Undo();
        Check(replacement.InputText == longValue, "Undo of a direct edit restores the entire logical selection.");
        replacement.Select(0, 1);
        replacement.SelectedText = "A";
        replacement.SelectQuery();
        replacement.Undo();
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == longValue && replacement.CanRedo,
            "Native undo after logical select-all must leave the rest of the query and redo stack intact.");
        replacement.SetInput(longValue);
        var firstRow = replacement.Text.IndexOf('\r');
        replacement.Select(0, firstRow);
        replacement.SelectedText = "X";
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        replacement.Undo();
        Check(replacement.InputText == longValue && replacement.CanRedo, "Local suffix edit must be undoable.");
        replacement.SelectQuery();
        replacement.Redo();
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == "X" + longValue[firstRow..],
            $"Native redo must preserve later paragraphs after logical select-all, length={replacement.InputText.Length}.");
        replacement.Select(0, 1);
        replacement.SelectedText = "W";
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        replacement.Undo();
        Check(replacement.InputText == "X" + longValue[firstRow..], "The second local edit must be separately undoable.");
        replacement.Undo();
        Check(replacement.InputText == longValue && replacement.CanRedo, "Both local edits must be undone.");
        foreach (var redoPrefix in new[] { "X", "W" })
        {
            replacement.SelectQuery();
            replacement.Redo();
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(replacement.InputText == redoPrefix + longValue[firstRow..],
                $"Repeated select-all and redo must preserve the suffix at {redoPrefix}, length={replacement.InputText.Length}.");
        }
        replacement.Undo();
        replacement.SelectQuery();
        replacement.SelectedText = "Y";
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == "Y", "An actual overwrite after undo must still replace the entire query.");

        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.SelectedText = "X";
        find.TestFindInput.Focus(FocusState.Programmatic);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == "X" && replacement.ReadyToSubmit(),
            "Losing focus cannot strand a direct edit of a logical selection.");
        replacement.Focus(FocusState.Programmatic);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.SelectedText = "Y";
        replacement.Select(replacement.Text.Length, 0);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == "Y", "Moving the caret cannot strand a partially replaced query.");
        replacement.SetInput(longValue);
        replacement.SelectQuery();
        var selectedPrefix = replacement.SelectionLength;
        replacement.TestBeginPaste()("fox\0suffix");
        Check(replacement.SelectionLength == selectedPrefix && selectedPrefix == replacement.Text.IndexOf('\r') &&
            !replacement.ReadyToSubmit(), "Rejected paste must preserve an IME-safe logical selection.");
        replacement.TestBeginOverwrite();
        replacement.TestEndOverwrite(0);
        replacement.TestBeginOverwrite();
        replacement.SelectedText = "候";
        replacement.TestInterruptInput();
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(replacement.InputText == longValue && !replacement.ReadyToSubmit(),
            "A cancelled composition must not supply a phantom commit to an interrupted second session.");

        foreach (var composition in new[] { false, true })
        {
            replacement.SetInput(longValue);
            replacement.SelectQuery();
            replacement.TestBeginOverwrite();
            replacement.TestEndOverwrite(0);
            replacement.Select(1, 1);
            if (composition) replacement.TestBeginOverwrite();
            replacement.SelectedText = "新";
            if (composition) replacement.TestEndOverwrite(1, 1);
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(replacement.InputText == "中新" + longValue[2..] && replacement.ReadyToSubmit(),
                $"A local edit after cancellation must preserve the entire suffix. Composition={composition}");
        }

        replacement.SetInput(longValue);
        replacement.SelectQuery();
        replacement.TestBeginOverwrite();
        replacement.TestEndOverwrite(0);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        replacement.TestBeginPaste()("X");
        Check(replacement.InputText == "X" && replacement.ReadyToSubmit(),
            "After an unchanged cancellation the selected prefix still represents the complete query.");

        replacement.SetInput(longValue);
        replacement.Select(0, replacement.Text.IndexOf('\r'));
        var partialPaste = replacement.TestBeginPaste();
        replacement.SelectQuery();
        partialPaste("X");
        Check(replacement.InputText == longValue && !replacement.ReadyToSubmit(),
            "A pending paste into the first row cannot replace a subsequent logical select-all.");

        replacement.SelectQuery();
        var replaceSelection = replacement.TestBeginPaste();
        Check(!replacement.TestPrepareEnter(), "Enter belongs to the replace command.");
        find.TestSubmitReplaceFromInput();
        replaceSelection("fox");
        Check(routed == 0 && editor.GetText() == original && replacement.InputText == "fox" && replacement.ReadyToSubmit(),
            "Enter while a paste is pending must preserve the logical select-all and accept the clipboard result.");

        replacement.SetInput("dog");
        replacement.SelectAll();
        var earlierPaste = replacement.TestBeginPaste();
        replacement.TestBeginOverwrite();
        earlierPaste("stale");
        Check(replacement.InputText == "dog" && !replacement.PastePending && !replacement.ReadyToSubmit(),
            "An earlier clipboard read must not overwrite a new IME session.");
        replacement.TestEndOverwrite(0);
        replacement.SetInput("dog");
        var replacementFont = replacement.FontFamily.Source;
        var dense = string.Concat(Enumerable.Repeat("A🌿测", 512));
        replacement.Select(1, 1);
        var replaceViewport = replacement.TestViewport;
        var customClip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, 500, 80) };
        replaceViewport.Clip = customClip;
        try
        {
            replacement.TestBeginPaste()(dense);
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(ReferenceEquals(replaceViewport.Clip, customClip), "Pasting respects a custom viewport clip.");
        }
        finally { replaceViewport.ClearValue(UIElement.ClipProperty); }
        await Task.Yield();
        Check(replacement.InputText == "d" + dense + "g" &&
            replacement.Text[..replacement.SelectionStart].Replace("\r", "") == "d" + dense &&
            replacement.SelectionLength == 0 && replacement.FontFamily.Source == replacementFont &&
            ReferenceEquals(FocusManager.GetFocusedElement(), replacement),
            "A dense partial paste preserves the replacement suffix, caret, font and focus.");
        replacement.SelectAll();
        replacement.TestBeginPaste()("dog");
        replacement.SelectAll();
        replacement.TestBeginPaste()("fox\0suffix");
        Invoke(find.TestReplaceAllButton);
        Check(routed == 0 && editor.GetText() == original && replacement.Text == "dog",
            "An embedded NUL must not submit the replacement prefix or the old replacement.");
        replacement.SelectAll();
        replacement.TestBeginPaste()(new string('x', 1024 * 1024 + 1));
        Invoke(find.TestReplaceAllButton);
        Check(routed == 0 && editor.GetText() == original && replacement.Text == "dog",
            "Rejecting an oversized paste must not submit the stale replacement.");
        Check(replacement.ReadyToSubmit(), "The focused field can be confirmed after a rejected command.");
        var interrupted = replacement.TestBeginPaste();
        replacement.IsEnabled = false;
        replacement.IsEnabled = true;
        interrupted("discarded");
        Invoke(find.TestReplaceAllButton);
        await UntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(), replacement),
            "An interrupted replacement must return focus to the re-enabled field.");
        Check(routed == 0 && editor.GetText() == original && replacement.Text == "dog",
            "Re-enabling a replacement field must not silently confirm its old value.");
        replacement.SelectAll();
        var staleSelection = replacement.TestBeginPaste();
        replacement.Select(1, 0);
        Check(replacement.SelectionStart == 1 && replacement.SelectionLength == 0, "Move the paste target in the same UI turn.");
        staleSelection("discarded");
        Invoke(find.TestReplaceAllButton);
        Check(routed == 0 && editor.GetText() == original && replacement.Text == "dog",
            "A clipboard result for a different selection must block stale Replace All.");
        replacement.SelectAll();
        replacement.TestBeginPaste()("dog");
        Check(replacement.ReadyToSubmit(), "A successful same-value paste must not block the next command.");
        replacement.SelectAll();
        var pending = replacement.TestBeginPaste();
        find.TestSubmitReplaceFromInput();
        Check(routed == 0 && editor.GetText() == original, "Pending paste must not replace with a stale value.");
        // ReplaceAllButton is not a tab stop. Move focus to a real field,
        // then race clipboard completion with the actual button command.
        find.TestFindInput.Focus(FocusState.Programmatic);
        await UntilAsync(() => !replacement.PastePending && ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
            "Leaving the replacement field must invalidate delayed paste.");
        pending("stale");
        Invoke(find.TestReplaceAllButton);
        await UntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(), replacement) && replacement.SelectionLength == 3,
            "Replace All must return to the interrupted field before accepting commands.");
        Check(routed == 0 && replacement.Text == "dog" && editor.GetText() == original,
            "Clipboard completion between blur and submit must not commit the old value.");
        Invoke(find.TestReplaceAllButton);
        await UntilAsync(() => editor.GetText() == "dog Cat scatter dog\rsecond line\rthird",
            "Replace All must apply the active case/whole-word options through the production search route.");
        Check(routed == 1 && lastRequest.FindAndReplaceMode == FindAndReplaceMode.ReplaceAll,
            "One Replace All invocation must route exactly one replace-all request.");
        editor.TestNativeCore.Undo();
        Check(editor.GetText() == original && !editor.IsModified, "One undo must restore every Replace All match and the save point.");
        Check(find.TestReplaceAllButton.KeyboardAccelerators.Any(accelerator => accelerator.Key == VirtualKey.Enter &&
            accelerator.Modifiers == (VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu)),
            "Replace All's actual XAML accelerator must remain Ctrl+Alt+Enter.");
        Check(find.TestNextButton.KeyboardAccelerators.Any(accelerator => accelerator.Key == VirtualKey.F3 && accelerator.Modifiers == VirtualKeyModifiers.None) &&
            find.TestPreviousButton.KeyboardAccelerators.Any(accelerator => accelerator.Key == VirtualKey.F3 && accelerator.Modifiers == VirtualKeyModifiers.Shift),
            "The actual search buttons must declare forward/backward F3 accelerators.");

        editor.TestNativeCore.SetTextSelectionPosition(0, 3);
        find.TestSubmitReplaceFromInput();
        await UntilAsync(() => editor.GetText() == "dog Cat scatter cat\rsecond line\rthird" &&
            ReferenceEquals(FocusManager.GetFocusedElement(), find.TestReplaceInput) &&
            find.TestReplaceInput.SelectionStart == 0 && find.TestReplaceInput.SelectionLength == 3,
            "Replacement initiated from the input must replace the current match and restore input focus.");
        Check(routed == 2 && lastRequest.FindAndReplaceMode == FindAndReplaceMode.Replace,
            "Input replacement must route exactly one Replace request.");
        editor.TestNativeCore.Undo();
        Check(editor.GetText() == original && !editor.IsModified, "Single Replace must undo independently.");
        editor.TestNativeCore.SetTextSelectionPosition(0, 3);
        find.TestSubmitFindFromInput();
        await UntilAsync(() => Selected(editor, 16, 19) && ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput) &&
            find.TestFindInput.SelectionStart == 0 && find.TestFindInput.SelectionLength == 3,
            "Search initiated from the input must restore find focus after selecting the next match.");
        editor.TestEscape();
        await UntilAsync(() => !editor.TestFindVisible, "Escape must dismiss the active Find panel.");
        log.AppendLine("PASS: editing/replace routes one action, restores field focus and undoes replace-all in one step; XAML keyboard bindings verified.");

        editor.TestNativeCore.SetTextSelectionPosition(20, 20);
        editor.ShowGoToControl();
        var goTo = editor.TestGoToControl;
        await UntilUiAsync(() => editor.TestGoToVisible && ReferenceEquals(FocusManager.GetFocusedElement(), goTo.TestInput) &&
            goTo.TestInput.Text == "2" && goTo.TestInput.SelectionStart == 0 && goTo.TestInput.SelectionLength == 1,
            "Go To must prefill, focus and select the current one-based line.",
            () => $"text=[{goTo.TestInput.Text}], selection=[{goTo.TestInput.SelectionStart},{goTo.TestInput.SelectionLength}], focus={goTo.TestInput.FocusState}");
        await AccessibilityFeatureTests.CheckGoToIconsAsync(goTo);
        foreach (var rejected in new[] { "0", "4", "-1", "2 0", "no", "2147483648" })
        {
            var validation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void BeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
            {
                if (args.NewText == rejected) validation.TrySetResult(args.Cancel);
            }
            goTo.TestInput.BeforeTextChanging += BeforeTextChanging;
            try
            {
                goTo.TestInput.Text = rejected;
                var canceled = await validation.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(canceled && goTo.TestInput.Text == "2",
                    "Go To must reject invalid/out-of-range input without replacing the current value: " + rejected);
            }
            finally { goTo.TestInput.BeforeTextChanging -= BeforeTextChanging; }
        }
        goTo.TestInput.Text = string.Empty;
        await UntilAsync(() => goTo.TestInput.Text == string.Empty && goTo.TestSearchButton.Visibility == Visibility.Collapsed,
            "Clearing Go To must collapse its bound navigation button.");
        goTo.TestInput.Text = "3";
        await UntilAsync(() => goTo.TestInput.Text == "3" && goTo.TestSearchButton.Visibility == Visibility.Visible,
            "Valid Go To input must reveal its bound navigation button.");
        Invoke(goTo.TestSearchButton);
        await UntilAsync(() => !editor.TestGoToVisible && Selected(editor, 32, 32),
            "Go To's actual button must navigate to line three and dismiss the control.");
        Check(editor.GetText() == original && !editor.IsModified, "Go To validation and navigation must preserve document text.");

        editor.ShowFindAndReplaceControl(showReplaceBar: false);
        await UntilAsync(() => editor.TestFindVisible, "Find must reopen after Go To.");
        editor.ShowGoToControl();
        await UntilAsync(() => editor.TestGoToVisible && !editor.TestFindVisible, "Showing Go To must dismiss Find.");
        editor.TestEscape();
        await UntilAsync(() => !editor.TestGoToVisible, "Escape must dismiss Go To.");
        // Drain callbacks before host disposal; no synthetic physical keyboard or clipboard input.
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        log.AppendLine("PASS: editing/go-to validates actual TextBox input, live button binding, current-line prefill and panel exclusivity.");
        await CheckPanelReopenDuringCloseAsync(host, editor, log);
        await CheckClosingPanelEventsAsync(host, editor, log);
        await CheckPanelCloseAcrossTabsAsync(host, editor, log);
        await CheckCoveredMatchAsync(host, log);
        await CheckLongLiteralPasteAsync(host, log);
    }

    private static async Task CheckLongLiteralPasteAsync(FeatureTestHost host, StringBuilder log)
    {
        var pattern = new string('x', 32769);
        var target = new string('y', 32769);
        var editor = await OpenAsync(host, "long-literal.txt", Encoding.UTF8.GetBytes(pattern + " tail"));
        editor.TestNativeCore.SetTextSelectionPosition(0, 0);
        editor.ShowFindAndReplaceControl(showReplaceBar: true);
        var find = editor.TestFindControl;
        await UntilAsync(() => find.IsLoaded && find.TestReplaceVisible &&
            ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput), "Focus the long literal query.");
        var query = (FindAndReplaceTextBox)find.TestFindInput;
        query.SelectAll();
        query.TestBeginPaste()(pattern);
        Check(query.InputText == pattern, "Keep the complete long literal pattern.");
        await UntilAsync(() => find.TestNextButton.IsEnabled, "Enable long literal search.");
        find.TestSubmitFindFromInput();
        await UntilAsync(() => Selected(editor, 0, pattern.Length), "Find the pasted long literal.");
        var value = (FindAndReplaceTextBox)find.TestReplaceInput;
        value.Focus(FocusState.Programmatic);
        await UntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(), value), "Focus the long replacement.");
        value.SelectAll();
        value.TestBeginPaste()(target);
        Check(value.InputText == target, "Keep the complete long literal replacement.");
        Invoke(find.TestReplaceAllButton);
        await UntilAsync(() => editor.GetText() == target + " tail", "Replace the long literal without truncation.");
        editor.TestNativeCore.Undo();
        Check(editor.GetText() == pattern + " tail" && !editor.IsModified, "Undo restores the original long literal.");
        log.AppendLine("PASS: long literal paste through Find and Replace All, including undo.");
    }

    private static async Task CheckCoveredMatchAsync(FeatureTestHost host, StringBuilder log)
    {
        var source = "header\r中文 left\r" + new string('x', 600) + " needle";
        var editor = await OpenAsync(host, "covered.txt", Encoding.UTF8.GetBytes(source));
        var core = editor.TestNativeCore;
        core.TextWrapping = TextWrapping.NoWrap;
        foreach (var replace in new[] { false, true })
        {
            if (!replace) core.SetTextSelectionPosition(0, 0);
            editor.ShowFindAndReplaceControl(replace);
            var find = editor.TestFindControl;
            await UntilAsync(() => find.IsLoaded && find.ActualHeight > 0 &&
                ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput), "Focus the real search field");
            if (replace)
            {
                await UntilAsync(() => find.TransformToVisual(core).TransformPoint(default).Y >= core.SearchSelectionBounds().Bottom,
                    "Reopening Replace must leave the existing match visible before another search");
            }
            if (!replace)
            {
                core.SetTextSelectionPosition(7, 9);
                var shortHit = core.SearchSelectionBounds();
                Check(shortHit.Width < core.ActualWidth && shortHit.Width > 0,
                    "Short LTR Unicode matches do not occupy the full line");
                core.SetTextSelectionPosition(0, 0);
            }
            // The queued TextChanged must describe the same options as
            // the search request, or it will correctly invalidate Find All.
            find.TestRegex.IsChecked = false;
            find.TestMatchCase.IsChecked = true;
            find.TestWholeWord.IsChecked = true;
            find.TestOptionsChanged();
            find.TestFindInput.Text = "needle";
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            var query = new SearchContext("needle", matchCase: true, matchWholeWord: true);
            foreach (var direction in new[] { SearchDirection.Next, SearchDirection.Previous })
            {
                await HandleFindButtonAsync(editor, find.TestFindInput, new FindAndReplaceEventArgs(
                    query, string.Empty, FindAndReplaceMode.FindOnly, direction));
                var bounds = find.TransformToVisual(core).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, find.ActualWidth, find.ActualHeight));
                var hit = core.SearchSelectionBounds();
                Check(core.GetSelectedText() == "needle" && hit.Left >= 0 && hit.Right <= core.ActualWidth + 1 &&
                    bounds.Left < hit.Right && bounds.Right > hit.Left &&
                    (bounds.Top >= hit.Bottom || bounds.Bottom <= hit.Top) && bounds.Bottom <= core.ActualHeight &&
                    ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
                    $"Find panel covers the match or lost focus ({replace}, {direction}): {bounds}, hit={hit}");
            }
            if (!replace)
            {
                editor.TestFindNotification.RenderTransform = new TranslateTransform();
                editor.ShowFindAndReplaceControl(showReplaceBar: false);
                await UntilAsync(() => find.TransformToVisual(core).TransformPoint(default).Y >= core.SearchSelectionBounds().Bottom,
                    "Reopening an unchanged Find panel must expose the selected match");
                var numbers = core.DisplayLineNumbers;
                core.DisplayLineNumbers = false;
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                editor.TestFindNotification.RenderTransform = new TranslateTransform();
                var left = find.TransformToVisual(core).TransformPoint(default).X;
                var view = core.TestFeatureNative;
                view.XOffset += (int)Math.Round((core.SearchSelectionBounds().Right - left + 4) * core.XamlRoot.RasterizationScale);
                var before = core.SearchSelectionBounds();
                Check(before.Right < left && before.Right > left - 8,
                    $"Before enabling the gutter the match ends just outside Find: {before}, left={left}");
                core.DisplayLineNumbers = true;
                await UntilAsync(() => core.SearchSelectionBounds().Right > left &&
                    find.TransformToVisual(core).TransformPoint(default).Y >= core.SearchSelectionBounds().Bottom,
                    "Showing line numbers must reveal the match moved behind Find");
                core.DisplayLineNumbers = numbers;
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                editor.TestFindNotification.RenderTransform = new TranslateTransform();
                var zoom = core.GetFontZoomFactor();
                core.SetFontZoomFactor(zoom * 1.5);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                await UntilUiAsync(() =>
                {
                    var panel = find.TransformToVisual(core).TransformBounds(new Windows.Foundation.Rect(0, 0, find.ActualWidth, find.ActualHeight));
                    var hit = core.SearchSelectionBounds();
                    return hit.Right > 0 && hit.Left < core.ActualWidth && hit.Top >= 0 && hit.Bottom <= core.ActualHeight &&
                        (panel.Top >= hit.Bottom || panel.Bottom <= hit.Top || panel.Left >= hit.Right || panel.Right <= hit.Left);
                }, "Zooming must leave the match visible on either side of the panel",
                    () => $"panel={find.TransformToVisual(core).TransformPoint(default)}, hit={core.SearchSelectionBounds()}, viewport={core.ActualWidth}x{core.ActualHeight}");
                core.SetFontZoomFactor(zoom);
            }
            await HandleFindButtonAsync(editor, find, new FindAndReplaceEventArgs(query, null, FindAndReplaceMode.FindAll));
            await UntilUiAsync(() => editor.TestFindAllVisible && editor.TestFindAllList.Items.Count == 1,
                "Show the matching row", () => $"visible={editor.TestFindAllVisible}, rows={editor.TestFindAllList?.Items.Count}");
            editor.TestFindAllList.SelectedIndex = 0;
            foreach (var confirm in new[] { false, true })
            {
                core.SetTextSelectionPosition(0, 0);
                editor.TestFindNotification.RenderTransform = new Windows.UI.Xaml.Media.TranslateTransform();
                if (confirm) editor.TestConfirmSourceFindAll();
                else editor.TestClosureFindAllRow(0);
                await UntilAsync(() => core.GetSelectedText() == "needle" &&
                    find.TransformToVisual(core).TransformPoint(default).Y >= core.SearchSelectionBounds().Bottom,
                    "Find All navigation must not hide the selected match behind the panel");
            }
            if (replace)
            {
                find.TestWholeWord.IsChecked = false;
                find.TestRegex.IsChecked = true;
                find.TestOptionsChanged();
                find.TestFindInput.Text = "(?=needle)";
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                core.SetTextSelectionPosition(0, 0);
                var zero = new SearchContext("(?=needle)", matchCase: true, useRegex: true);
                await HandleFindButtonAsync(editor, find.TestFindInput, new FindAndReplaceEventArgs(
                    zero, string.Empty, FindAndReplaceMode.FindOnly, SearchDirection.Next));
                Check(!core.HasSelection && core.TryGetMarkdownSearchMatch(out _), "Lookahead produces a live zero-width match");
                editor.TestFindNotification.RenderTransform = new Windows.UI.Xaml.Media.TranslateTransform();
                var panel = find.TransformToVisual(core).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, find.ActualWidth, find.ActualHeight));
                // SetSel may center the caret. Position the hit under the
                // panel independently of the native horizontal scroll policy.
                var native = core.TestFeatureNative;
                native.XOffset += native.PointXFromPosition(native.CurrentPos) -
                    (int)((panel.Left + panel.Width / 2) * core.XamlRoot.RasterizationScale);
                var caret = core.SearchSelectionBounds();
                Check(panel.Left < caret.Right && panel.Right > caret.Left && panel.Top < caret.Bottom && panel.Bottom > caret.Top,
                    $"The original panel position covers the zero-width match: panel={panel}, hit={caret}");
                editor.TestUpdateFindPanelPlacement();
                await UntilAsync(() => find.TransformToVisual(core).TransformPoint(default).Y >= core.SearchSelectionBounds().Bottom,
                    "Repositioning must keep a zero-width match visible");
                core.ClearMarkdownSearchMatch();
                editor.TestFindNotification.RenderTransform = new Windows.UI.Xaml.Media.TranslateTransform();
                editor.TestUpdateFindPanelPlacement();
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(find.TransformToVisual(core).TransformPoint(default).Y < caret.Bottom, "An ordinary caret does not move the panel");
            }
            editor.HideFindAndReplaceControl();
            await UntilAsync(() => !editor.TestFindVisible, "Dismiss Find after checking match visibility");
        }
        // A direction change realigns a short row without resizing the editor.
        // Use a fresh document so the previous wide row cannot preserve a pan.
        var shortEditor = await OpenAsync(host, "direction.txt", Encoding.UTF8.GetBytes("header\rneedle"));
        var shortCore = shortEditor.TestNativeCore;
        shortCore.SetTextSelectionPosition(7, 13);
        shortEditor.ShowFindAndReplaceControl(false);
        var panelControl = shortEditor.TestFindControl;
        await UntilAsync(() => panelControl.IsLoaded && panelControl.ActualHeight > 0 &&
            ReferenceEquals(FocusManager.GetFocusedElement(), panelControl.TestFindInput), "Open Find on the short row");
        await shortEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(shortCore.SearchSelectionBounds().Right < panelControl.TransformToVisual(shortCore).TransformPoint(default).X &&
            panelControl.TransformToVisual(shortCore).TransformPoint(default).Y < shortCore.SearchSelectionBounds().Bottom,
            "The LTR selection starts beside the panel before the direction change");
        shortCore.RightToLeftReadingOrder = true;
        await UntilAsync(() => panelControl.TransformToVisual(shortCore).TransformPoint(default).Y >=
            shortCore.SearchSelectionBounds().Bottom, "Switching reading order must reveal the realigned selection");
        Check(shortCore.GetSelectedText() == "needle" &&
            ReferenceEquals(FocusManager.GetFocusedElement(), panelControl.TestFindInput),
            "Direction reflow must preserve the selection and Find focus.");
        // Expand the already shifted Find panel without closing it.
        var findHeight = panelControl.ActualHeight;
        panelControl.TestToggleReplace();
        // The queued placement can run before the second row is arranged.
        shortEditor.TestUpdateFindPanelPlacement();
        await UntilAsync(() => panelControl.ActualHeight > findHeight, "Expand the shifted Find panel");
        await shortEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        // The panel stays put while the match is clear of the buttons.
        // Read the host shift, independent of the content's opening animation.
        double PanelShift() => (shortEditor.TestFindNotification.RenderTransform as
            Windows.UI.Xaml.Media.TranslateTransform)?.Y ?? 0;
        var shiftedTop = PanelShift();
        var next = panelControl.TestNextButton;
        var replaceAll = panelControl.TestReplaceAllButton;
        var nextTop = next.TransformToVisual(shortCore).TransformPoint(default).Y;
        var originalReplaceBottom = replaceAll.TransformToVisual(shortCore).TransformPoint(default).Y +
            replaceAll.ActualHeight - shiftedTop;
        Check(shiftedTop >= panelControl.ActualHeight && nextTop >= originalReplaceBottom,
            $"Returning to the top must not place Replace All under a repeated Find Next click. Shift={shiftedTop}, " +
            $"Next={nextTop}, Replace All bottom={originalReplaceBottom}, height={panelControl.ActualHeight}");
        shortCore.RightToLeftReadingOrder = false;
        await shortEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        await UntilAsync(() => shortCore.SearchSelectionBounds().Right <
            panelControl.TransformToVisual(shortCore).TransformPoint(default).X,
            "Returning to LTR realigns the match beside the panel");
        Check(shiftedTop > 0 && PanelShift() == shiftedTop &&
            shortCore.GetSelectedText() == "needle" &&
            ReferenceEquals(FocusManager.GetFocusedElement(), panelControl.TestFindInput),
            "An unobscured LTR match keeps the Find buttons, selection and focus stable.");
        shortEditor.Height = 140;
        shortEditor.TestFindNotification.RenderTransform = new Windows.UI.Xaml.Media.TranslateTransform();
        await UntilAsync(() => shortCore.ActualHeight <= 140 && shortCore.ActualHeight > 0,
            "Shrink the view below two stacked Find panels");
        var originalReplaceLeft = replaceAll.TransformToVisual(shortCore).TransformPoint(default).X;
        shortCore.RightToLeftReadingOrder = true;
        await UntilAsync(() => panelControl.TransformToVisual(shortCore).TransformPoint(default).Y >=
            shortCore.SearchSelectionBounds().Bottom, "A short viewport still reveals the right-aligned hit");
        var moved = panelControl.TransformToVisual(shortCore).TransformPoint(default);
        Check(moved.X >= 0 && moved.Y + panelControl.ActualHeight <= shortCore.ActualHeight + 0.5 &&
            next.TransformToVisual(shortCore).TransformPoint(default).X + next.ActualWidth <= originalReplaceLeft,
            "In a short view Find Next clears the original Replace All button horizontally");
        shortEditor.Height = double.NaN;
        shortCore.RightToLeftReadingOrder = false;
        shortEditor.HideFindAndReplaceControl();
        log.AppendLine("PASS: editing/find and replace panels leave a right-edge search match visible.");
    }

    private static async Task CheckClosingPanelEventsAsync(FeatureTestHost host, TextEditor editor, StringBuilder log)
    {
        var notifications = new System.Collections.Generic.List<string>();
        var recorder = new ClosingPanelNotifications(notifications);
        var oldFindDuration = editor.TestFindNotification.AnimationDuration;
        var oldGoToDuration = editor.TestGoToNotification.AnimationDuration;
        NotificationCenter.Instance.SetNotificationDelegate(recorder);
        try
        {
            editor.ShowGoToControl();
            var goTo = editor.TestGoToControl;
            await UntilAsync(() => goTo.IsLoaded, "Go To is realized for actual closing-panel button events.");
            goTo.TestInput.Text = "3";
            editor.TestGoToNotification.AnimationDuration = TimeSpan.FromMinutes(1);
            editor.ShowFindAndReplaceControl(false);
            var find = editor.TestFindControl;
            await UntilAsync(() => find.IsLoaded && ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
                "Find owns focus while the old Go To bar is visibly closing.");
            Check(!editor.TestGoToNotification.IsOpen && editor.TestGoToVisible,
                "The old Go To buttons remain visually present during their pending close.");
            GoToPanelKeyDown(editor, goTo, null);
            editor.TestNativeCore.SetTextSelectionPosition(0, 0);
            Invoke(goTo.TestSearchButton);
            Invoke(NotepadsIntegrationTests.FeatureUI.Named<Button>(goTo, "DismissButton"));
            Selection(editor, 0, 0, "Closing Go To submit cannot navigate the caret");
            Check(notifications.Count == 0 && editor.TestFindNotification.IsOpen &&
                ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
                "Closing Go To submit/dismiss cannot navigate, notify or steal the new Find input's focus.");
            editor.TestFindNotification.AnimationDuration = TimeSpan.FromMinutes(1);
            editor.ShowGoToControl();
            await UntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(), goTo.TestInput),
                "Go To owns focus while the old Find bar is visibly closing.");
            Check(!editor.TestFindNotification.IsOpen && editor.TestFindVisible,
                "Find's dismiss button remains visible for the closing animation regression.");
            FindPanelKeyDown(editor, find, null);
            Invoke(NotepadsIntegrationTests.FeatureUI.Named<Button>(find, "ToggleReplaceModeButton"));
            Check(!editor.TestFindNotification.IsOpen && !editor.TestSearchPending,
                "The actual closing Find toggle and its key boundary cannot reopen the retired panel or launch search.");
            Invoke(NotepadsIntegrationTests.FeatureUI.Named<Button>(find, "DismissButton"));
            Check(notifications.Count == 0 && editor.TestGoToNotification.IsOpen &&
                ReferenceEquals(FocusManager.GetFocusedElement(), goTo.TestInput),
                "Closing Find dismiss cannot steal focus from the active Go To bar.");
            editor.TestNativeCore.SetTextSelectionPosition(0, 3);
            editor.ShowFindAndReplaceControl(false);
            Check(find.TestFindInput.Text == "cat", "Rejecting a stale closing toggle cannot suppress the next explicit Find prefill.");
        }
        finally
        {
            NotificationCenter.Instance.ClearNotificationDelegate(recorder);
            NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            editor.TestFindNotification.Retire();
            editor.TestGoToNotification.Retire();
            editor.TestFindNotification.AnimationDuration = oldFindDuration;
            editor.TestGoToNotification.AnimationDuration = oldGoToDuration;
        }
        var detached = (TextEditor)await host.Core.CreateNewTextEditorAsync("unloaded panel retirement");
        detached.ShowFindAndReplaceControl(false);
        var detachedFind = detached.TestFindNotification;
        detached.ShowGoToControl();
        var detachedGoTo = detached.TestGoToNotification;
        detached.Dispose();
        await detached.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(15));
        FindPanelKeyDown(detached, null, null);
        GoToPanelKeyDown(detached, null, null);
        Check(!detachedFind.IsOpen && !detachedGoTo.IsOpen && detachedFind.TestTimersStopped && detachedGoTo.TestTimersStopped,
            "Disposing never-loaded Find/Go To placeholders permanently retires their logical state and every timer.");
        log.AppendLine("PASS: actual closing Go To submit/dismiss and Find dismiss buttons preserve selection, notifications and the newly active panel's focus.");
    }

    private sealed class ClosingPanelNotifications(System.Collections.Generic.List<string> notifications) : INotificationDelegate
    {
        public void PostNotification(string notification, int duration) => notifications.Add(notification);
    }

    private static async Task CheckPanelReopenDuringCloseAsync(FeatureTestHost host, TextEditor editor, StringBuilder log)
    {
        foreach (var isFind in new[] { true, false })
        {
            void Open()
            {
                if (isFind) editor.ShowFindAndReplaceControl(showReplaceBar: false);
                else editor.ShowGoToControl();
            }
            Open();
            var panel = isFind ? editor.TestFindNotification : editor.TestGoToNotification;
            var input = isFind ? editor.TestFindControl.TestFindInput : editor.TestGoToControl.TestInput;
            var duration = panel.AnimationDuration;
            var closed = 0;
            void Closed(object sender, InAppNotificationClosedEventArgs args) => closed++;
            panel.Closed += Closed;
            try
            {
                await UntilAsync(() => panel.IsOpen && panel.IsLoaded && ReferenceEquals(FocusManager.GetFocusedElement(), input),
                    "The actual panel input must own focus before dismiss-and-reopen.");
                editor.TestEscape();
                Check(!panel.IsOpen && panel.Visibility == Visibility.Visible,
                    "Escape enters logical Closing while the animation still leaves the panel visible.");
                Open();
                Check(panel.IsOpen && panel.Visibility == Visibility.Visible && closed == 0,
                    "An immediate Find/Go To open command cancels its pending close instead of being discarded by visual visibility.");
                await Task.Delay(duration + TimeSpan.FromMilliseconds(75));
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(panel.IsOpen && panel.Visibility == Visibility.Visible && closed == 0 && ReferenceEquals(FocusManager.GetFocusedElement(), input),
                    "The reopened panel remains logically open and focused after the old animation duration without a stale Closed event.");
                editor.TestEscape();
                await UntilAsync(() => closed == 1 && !panel.IsOpen && panel.Visibility == Visibility.Collapsed,
                    "A later independent close still completes once after rapid reopening.");
            }
            finally
            {
                panel.Closed -= Closed;
                panel.AnimationDuration = duration;
                panel.Retire();
            }
        }

        editor.ShowFindAndReplaceControl(showReplaceBar: false);
        var find = editor.TestFindControl;
        var findPanel = editor.TestFindNotification;
        var findDuration = findPanel.AnimationDuration;
        Task searchWork = null;
        var resumeSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await UntilAsync(() => findPanel.IsOpen && find.IsLoaded && ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
                "The real Find input is ready for the delayed-focus race.");
            findPanel.AnimationDuration = TimeSpan.FromMinutes(1);
            find.TestFindInput.Text = "cat";
            await editor.WaitForDocumentOperationsAsync();
            editor.TestNativeCore.SetTextSelectionPosition(0, 3);
            editor.TestBeforeFindControlContinuation = () => resumeSearch.Task;
            searchWork = HandleFindButtonAsync(editor, find.TestFindInput,
                new FindAndReplaceEventArgs(new SearchContext("cat", matchCase: true, matchWholeWord: true),
                    string.Empty, FindAndReplaceMode.FindOnly));
            Check(Selected(editor, 16, 19) && !searchWork.IsCompleted &&
                ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
                "An in-flight Find submitted from the input must leave the next keystroke in that input.");
            editor.ShowGoToControl();
            var goTo = editor.TestGoToControl;
            host.Page.TestRestoreEditorFocus();
            Check(!findPanel.IsOpen && findPanel.Visibility == Visibility.Visible && editor.TestGoToNotification.IsOpen &&
                ReferenceEquals(FocusManager.GetFocusedElement(), goTo.TestInput),
                "Switching to Go To transfers focus while Find remains visually present only for its closing animation.");
            resumeSearch.TrySetResult();
            await searchWork.WaitAsync(TimeSpan.FromSeconds(15));
            Check(editor.TestGoToNotification.IsOpen && !findPanel.IsOpen && ReferenceEquals(FocusManager.GetFocusedElement(), goTo.TestInput),
                "Completion of the actual delayed Find handler cannot steal focus back into its logically closing bar.");
            editor.TestEscape();
            Check(!editor.TestGoToNotification.IsOpen,
                "Escape targets the logically open Go To panel even while an older Find close remains visually visible.");
        }
        finally
        {
            editor.TestBeforeFindControlContinuation = null;
            resumeSearch.TrySetResult();
            findPanel.Retire();
            editor.TestGoToNotification?.Retire();
            findPanel.AnimationDuration = findDuration;
            if (searchWork != null) await searchWork.WaitAsync(TimeSpan.FromSeconds(15));
        }
        editor.ShowFindAndReplaceControl(showReplaceBar: false);
        var previousTheme = find.RequestedTheme;
        try
        {
            find.RequestedTheme = Application.Current.RequestedTheme == ApplicationTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            await UntilAsync(() => findPanel.IsOpen && find.IsLoaded && ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
                "Find must reopen before the actual Find All transition fixture.");
            find.TestRegex.IsChecked = false;
            find.TestMatchCase.IsChecked = true;
            find.TestWholeWord.IsChecked = true;
            find.TestOptionsChanged();
            find.TestFindInput.Text = "cat";
            // Keep the submitted query consistent with delayed TextChanged notifications.
            var query = new SearchContext("cat", matchCase: true, matchWholeWord: true);
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            foreach (var destination in new[] { "input", "row", "source" })
            {
                // The preceding Find selected the second "cat". Navigating to it
                // must change the source selection to exercise the revision guard.
                if (destination == "source") editor.TestNativeCore.SetTextSelectionPosition(0, 0);
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var resumeFindAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                editor.TestBeforeFindControlContinuation = () => { ready.TrySetResult(); return resumeFindAll.Task; };
                var pending = HandleFindButtonAsync(editor, find,
                    new FindAndReplaceEventArgs(query, null, FindAndReplaceMode.FindAll));
                object target = find.TestFindInput;
                try
                {
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    var list = editor.TestFindAllList;
                    Check(editor.TestFindAllVisible && !pending.IsCompleted && list.Items.Count == 2,
                        $"Find All published both whole-word matches before focus transfer to {destination} (rows={list.Items.Count}).");
                    if (destination != "input")
                    {
                        // The production continuation normally realizes the first
                        // row. It is held here, so realize our chosen row explicitly.
                        list.ScrollIntoView(list.Items[1]);
                        list.UpdateLayout();
                        await UntilUiAsync(() => list.ContainerFromIndex(1) is ListViewItem,
                            "The second result is available for keyboard navigation.",
                            () => $"rows={list.Items.Count}, height={list.ActualHeight}, visible={editor.TestFindAllVisible}");
                        target = list.ContainerFromIndex(1);
                    }
                    Check(((Control)target).Focus(FocusState.Pointer), "Transfer focus before the Find All continuation.");
                    if (destination == "source")
                    {
                        editor.TestFindAllList.SelectedIndex = 1;
                        editor.TestClosureFindAllRow(1);
                        target = FocusManager.GetFocusedElement();
                        // Validate XAML focus directly. The native focus flag may
                        // still be pending while the continuation is held.
                        var owner = target as DependencyObject;
                        while (owner != null && !ReferenceEquals(owner, editor.TestNativeCore))
                            owner = Windows.UI.Xaml.Media.VisualTreeHelper.GetParent(owner);
                        Check(owner != null && Selected(editor, 16, 19),
                            $"Activating the second result selects the second whole word and returns focus to the source. Focus={target?.GetType().Name}");
                    }
                }
                finally
                {
                    resumeFindAll.TrySetResult();
                    editor.TestBeforeFindControlContinuation = null;
                    await pending.WaitAsync(TimeSpan.FromSeconds(15));
                }
                Check(ReferenceEquals(FocusManager.GetFocusedElement(), target) &&
                    (destination != "source" || editor.TestFindAllList.SelectedIndex == 1),
                    "Delayed Find All must preserve the newer focus and navigation to " + destination);
            }
            var options = FeatureUI.Named<Button>(find, "OptionButton");
            var findAll = FeatureUI.Named<MenuFlyoutItem>(find, "FindAllButton");
            options.Flyout.ShowAt(options);
            try
            {
                await UntilAsync(() => findAll.IsLoaded, "The real Find All flyout has opened.");
                Check(findAll.Focus(FocusState.Keyboard), "The options menu must accept keyboard focus.");
                host.Page.TestRestoreEditorFocus();
                Check(options.Flyout.IsOpen && ReferenceEquals(FocusManager.GetFocusedElement(), findAll),
                    "Delayed focus restoration must preserve the open search menu and focused command.");
                FeatureUI.Invoke(findAll);
            }
            finally { options.Flyout.Hide(); }
            await UntilAsync(() => editor.TestFindAllVisible && editor.TestFindAllList.Items.Count == 2 &&
                editor.TestFindAllList.ContainerFromIndex(0) is ListViewItem item && item.FocusState == FocusState.Pointer,
                "The production Find All menu must publish and focus its actual populated results before switching panels.");
            host.Page.TestRestoreEditorFocus();
            Check(ReferenceEquals(FocusManager.GetFocusedElement(), editor.TestFindAllList.ContainerFromIndex(0)) &&
                editor.TestFindAllList.SelectedIndex == 0, "Delayed focus restoration must preserve the active result row.");
            options.Flyout.ShowAt(options);
            try
            {
                await UntilAsync(() => find.TestWholeWord.IsLoaded, "Open search options from the selected result.");
                Check(find.TestWholeWord.Focus(FocusState.Keyboard), "Focus the whole-word toggle.");
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(find.TestWholeWord)
                    ?? new ToggleMenuFlyoutItemAutomationPeer(find.TestWholeWord);
                ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                await UntilAsync(() => !editor.TestFindAllVisible, "Changing whole-word mode clears the previous results.");
            }
            finally { options.Flyout.Hide(); }
            await UntilAsync(() => !find.TestRegex.IsLoaded && ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
                "Removing the focused result via a menu toggle restores the Ctrl+Enter scope.");
            find.TestClosureInvokeFindAllAccelerator();
            await UntilAsync(() => editor.TestFindAllList.Items.Count == 3 &&
                editor.TestFindAllList.ContainerFromIndex(0) is ListViewItem row && row.FocusState == FocusState.Pointer,
                "Repeating Find All includes the embedded cat in scatter.");

            // Alt+W also invokes the toggle while its menu is closed.
            find.TestWholeWord.IsChecked = true;
            find.TestOptionsChanged();
            Check(!editor.TestFindAllVisible && ReferenceEquals(FocusManager.GetFocusedElement(), find.TestFindInput),
                "Toggling whole-word mode without the flyout keeps focus in Find when the results disappear.");
            options.Flyout.ShowAt(options);
            try
            {
                await UntilAsync(() => find.TestRegex.IsLoaded && !find.TestRegex.IsEnabled, "Reopen the disabled regex option.");
                if (!new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
                {
                    var labels = Descendants(find.TestRegex).OfType<TextBlock>()
                        .Where(t => t.Name is "TextBlock" or "KeyboardAcceleratorTextBlock").ToArray();
                    Check(labels.Length == 2 && labels.All(t => t.Foreground is SolidColorBrush brush && brush.Color.A > 0 &&
                        (brush.Color.R < 128) == (options.ActualTheme == ElementTheme.Light)),
                        "Disabled text and shortcut use the flyout theme after changing options.");
                }
            }
            finally { options.Flyout.Hide(); }
            await UntilAsync(() => !findAll.IsLoaded, "Close options before repeating Find All.");
            find.TestClosureInvokeFindAllAccelerator();
            await UntilAsync(() => editor.TestFindAllList.Items.Count == 2 &&
                editor.TestFindAllList.ContainerFromIndex(0) is ListViewItem first && first.FocusState == FocusState.Pointer,
                "Find All still focuses the first result after an option change.");

            findPanel.AnimationDuration = TimeSpan.FromMinutes(1);
            editor.ShowGoToControl();
            Check(!findPanel.IsOpen && findPanel.Visibility == Visibility.Visible && !editor.TestFindAllVisible &&
                editor.TestFindAllList.ItemsSource == null && !editor.TestSearchPending && editor.TestGoToNotification.IsOpen &&
                ReferenceEquals(FocusManager.GetFocusedElement(), editor.TestGoToControl.TestInput),
                "Go To synchronously clears Find All and search state while the Find bar is still visually closing.");
            editor.TestEscape();
            Check(!editor.TestGoToNotification.IsOpen && !editor.TestFindAllVisible,
                "The first Escape closes Go To instead of being intercepted by Find All during the old Find close animation.");
        }
        finally
        {
            find.RequestedTheme = previousTheme;
            editor.HideFindAndReplaceControl();
            findPanel.Retire();
            editor.TestGoToNotification?.Retire();
            findPanel.AnimationDuration = findDuration;
        }
        log.AppendLine("PASS: actual Find/Go To rapid closing-phase reopen survives the old timer; delayed Find focus and Escape respect the logically active panel.");
        log.AppendLine("PASS: delayed focus restoration preserves the search options menu and focused Find All result.");
        log.AppendLine("PASS: actual Find All menu/results to Go To synchronously clears search UI, so one Escape closes Go To during Find's visible close animation.");
    }

    private static async Task CheckPanelCloseAcrossTabsAsync(FeatureTestHost host, TextEditor editor, StringBuilder log)
    {
        var originalTab = host.Core.GetTab(editor);
        var other = await OpenAsync(host, "other-panel-tab.txt", Encoding.UTF8.GetBytes("other tab"));
        var otherTab = host.Core.GetTab(other);
        host.Core.SwitchTo(originalTab);
        await UntilAsync(() => editor.IsLoaded, "The panel fixture must be attached before opening.");

        foreach (var isFind in new[] { true, false })
        {
            void Open()
            {
                if (isFind) editor.ShowFindAndReplaceControl(showReplaceBar: false);
                else editor.ShowGoToControl();
            }
            Open();
            var panel = isFind ? editor.TestFindNotification : editor.TestGoToNotification;
            var input = isFind ? editor.TestFindControl.TestFindInput : editor.TestGoToControl.TestInput;
            var duration = panel.AnimationDuration;
            var closed = 0;
            void Closed(object sender, InAppNotificationClosedEventArgs args)
            {
                Check(args.DismissKind == InAppNotificationDismissKind.Programmatic,
                    "Unloading must preserve the accepted dismissal reason.");
                closed++;
            }
            void CancelClose(object sender, InAppNotificationClosingEventArgs args) => args.Cancel = true;
            async Task SwitchAwayAsync()
            {
                var unloaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Unloaded(object sender, RoutedEventArgs args) => unloaded.TrySetResult(true);
                panel.Unloaded += Unloaded;
                try
                {
                    host.Core.SwitchTo(otherTab);
                    // IsLoaded becomes false before the routed Unloaded handlers run.
                    await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { panel.Unloaded -= Unloaded; }
            }
            panel.Closed += Closed;
            try
            {
                await UntilAsync(() => input.IsLoaded && ReferenceEquals(FocusManager.GetFocusedElement(), input),
                    "The panel must open and focus its actual input.");
                host.Page.TestRestoreEditorFocus();
                Check(ReferenceEquals(FocusManager.GetFocusedElement(), input),
                    "Delayed focus restoration must leave an active panel input alone.");
                // An ordinary tab switch, including a vetoed close, must not invent Closed.
                foreach (var cancelClose in new[] { false, true })
                {
                    if (cancelClose)
                    {
                        panel.Closing += CancelClose;
                        try { editor.TestEscape(); }
                        finally { panel.Closing -= CancelClose; }
                    }
                    var draft = isFind ? "cat draft preserved" : "3";
                    input.Text = draft;
                    editor.TestNativeCore.Focus(FocusState.Programmatic);
                    await SwitchAwayAsync();
                    Check(closed == 0 && panel.Visibility == Visibility.Visible,
                        "Unloading an open panel or a cancelled close must preserve its open state.");
                    var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Loaded(object sender, RoutedEventArgs args) => loaded.TrySetResult(true);
                    panel.Loaded += Loaded;
                    try
                    {
                        host.Core.SwitchTo(originalTab);
                        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    finally { panel.Loaded -= Loaded; }
                    string State() => $"Find={isFind}, cancelled={cancelClose}, draft='{input.Text}', open={panel.IsOpen}, " +
                        $"focus={FocusManager.GetFocusedElement()?.GetType().Name}, native={editor.TestNativeCore.TestFeatureNative.Focus}";
                    await UntilUiAsync(() => editor.IsLoaded && panel.IsLoaded && editor.TestNativeCore.TestFeatureNative.Focus,
                        "Tab return must restore the host editor's focus.", State);
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(input.Text == draft, $"Tab return must preserve the draft. {State()}");
                    Check(panel.IsOpen, $"Tab return must preserve the open panel. {State()}");
                    Check(editor.TestNativeCore.TestFeatureNative.Focus, $"Tab return must retain editor focus. {State()}");
                    Open();
                    await UntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(), input),
                        "A preserved panel must remain focusable after returning.");
                }

                // Hold the close pending without racing the normal 50ms animation.
                // Dismiss and tab selection occur in one dispatcher turn; no timer is invoked by the test.
                panel.AnimationDuration = TimeSpan.FromMinutes(1);
                editor.TestEscape();
                Check(closed == 0 && panel.Visibility == Visibility.Visible, "Closing must initially be pending.");
                await SwitchAwayAsync();
                Check(closed == 1 && panel.Visibility == Visibility.Collapsed,
                    "Unloading must complete the accepted close exactly once, including the owner's visibility change.");

                panel.AnimationDuration = duration;
                host.Core.SwitchTo(originalTab);
                await UntilAsync(() => editor.IsLoaded, "The editor must reattach after closing its panel.");
                Open();
                await UntilAsync(() => panel.Visibility == Visibility.Visible && input.IsLoaded &&
                    ReferenceEquals(FocusManager.GetFocusedElement(), input), "The dismissed panel must reopen and focus normally.");
                Check(closed == 1, "Reopening must not deliver the retired close a second time.");
                editor.TestEscape();
                await UntilAsync(() => panel.Visibility == Visibility.Collapsed && closed == 2,
                    "The reopened panel must still complete an ordinary animated close exactly once.");
            }
            finally
            {
                panel.AnimationDuration = duration;
                panel.Closed -= Closed;
            }
        }

        // Destroy both lazy XAML panels while close completion is still pending.
        // Their fields may be cleared before Unloaded delivers Closed to the owner.
        var findPanel = editor.TestFindNotification;
        var goToPanel = editor.TestGoToNotification;
        var disposedCloses = 0;
        void DisposedClose(object sender, InAppNotificationClosedEventArgs args) => disposedCloses++;
        findPanel.Closed += DisposedClose;
        goToPanel.Closed += DisposedClose;
        try
        {
            findPanel.AnimationDuration = goToPanel.AnimationDuration = TimeSpan.FromMinutes(1);
            editor.ShowFindAndReplaceControl(showReplaceBar: false);
            editor.ShowGoToControl();
            editor.HideGoToControl();
            await host.Page.TestCloseTabAsync(originalTab);
            await UntilAsync(() => disposedCloses == 2, "Closing the tab must complete both pending panel closes safely.");
            Check(!host.Core.ContainsTab(originalTab) && findPanel.Visibility == Visibility.Collapsed &&
                goToPanel.Visibility == Visibility.Collapsed, "Disposed panels must close without relying on cleared XAML fields.");
        }
        finally
        {
            findPanel.Closed -= DisposedClose;
            goToPanel.Closed -= DisposedClose;
        }
        log.AppendLine("PASS: Find/Go To unload preserves open/vetoed panels, completes pending closes once, reopens and disposes safely.");
    }

    private static bool Selected(Notepads.Presentation.Controls.TextEditor.TextEditor editor, int start, int end)
    {
        editor.TestNativeCore.GetTextSelectionPosition(out var actualStart, out var actualEnd);
        return actualStart == start && actualEnd == end;
    }

    private static async Task UntilUiAsync(Func<bool> condition, string message, Func<string> describe)
    {
        try { await UntilAsync(condition, message); }
        catch (TimeoutException error) { throw new TimeoutException(message + " Actual " + describe(), error); }
    }
}
