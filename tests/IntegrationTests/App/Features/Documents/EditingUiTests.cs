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
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class EditingUiTests
{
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
        try
        {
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
