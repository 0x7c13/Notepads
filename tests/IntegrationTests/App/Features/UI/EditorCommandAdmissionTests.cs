// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Input;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static class EditorCommandAdmissionTests
{
    private static readonly FindAndReplaceMode[] SearchModes =
        [FindAndReplaceMode.FindOnly, FindAndReplaceMode.Replace, FindAndReplaceMode.ReplaceAll, FindAndReplaceMode.FindAll];

    internal static async Task RunAsync(FeatureTestHost host, StringBuilder log)
    {
        const string selectedUrl = "https://example.test";
        var text = selectedUrl + "\r# Commands\r\r" + string.Join("\r\r", Enumerable.Range(1, 100).Select(i => "needle paragraph " + i));
        var editor = await OpenAsync(host, "guarded-commands.md", Encoding.UTF8.GetBytes(text));
        var core = editor.TestNativeCore;
        editor.ShowHideContentPreview();
        var preview = await MarkdownFeatureTests.CurrentAsync(editor);
        editor.ShowFindAndReplaceControl(true);
        var find = editor.TestFindControl;
        await UntilAsync(() => find.IsLoaded, "The real Find panel loads before command admission checks.");
        await SetQueryAsync(find, "needle");
        var query = new SearchContext("needle");
        Check(await editor.TestSourceFindAsync(query, mode: FindAndReplaceMode.FindAll) && editor.TestFindAllVisible &&
            editor.TestFindAllList.Items.Count == 100, "Actual native Find All seeds owned result and query state.");
        core.SetTextSelectionPosition(0, selectedUrl.Length);
        var menu = (TextEditorContextFlyout)editor.GetContextFlyout();
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        IDisposable held = null;
        try
        {
            await InputTransitionAsync(editor, () => held = core.AcquireInputDisable(), () => !core.IsInputEnabled,
                "The loaded source receives its real private-gate readiness event before blocked commands are observed.");
            await BlockedAsync("core-only private load owner", coreBlocked: true);
            var wrap = core.TextWrapping;
            var configured = wrap == TextWrapping.Wrap ? TextWrapping.NoWrap : TextWrapping.Wrap;
            core.TextWrapping = configured;
            Check(core.TextWrapping == configured && core.TestFeatureNative.WrapMode ==
                (configured == TextWrapping.NoWrap ? WinUIEditor.Wrap.None : WinUIEditor.Wrap.Word),
                "Configuration accepts the latest wrapping value during input-disabled work.");
            core.TextWrapping = wrap;
            await InputTransitionAsync(editor, () => { held.Dispose(); held = null; }, () => core.IsInputEnabled,
                "The final source owner releases through its actual readiness event.");

            await InputTransitionAsync(editor, () => core.IsEnabled = false, () => !core.IsInputEnabled,
                "Public core disable reaches the actual presentation callback.");
            await BlockedAsync("public core disable", coreBlocked: true);
            await InputTransitionAsync(editor, () => core.IsEnabled = true, () => core.IsInputEnabled,
                "Public core re-enable reaches the actual presentation callback.");
            await InputTransitionAsync(editor, () => host.Page.IsEnabled = false, () => !core.IsInputEnabled,
                "The actual ancestor disable reaches source/outer readiness reconciliation.");
            await BlockedAsync("disabled MainPage ancestor", coreBlocked: true);
            await InputTransitionAsync(editor, () => host.Page.IsEnabled = true, () => core.IsInputEnabled,
                "The actual ancestor re-enable completes before another operation is admitted.");

            await editor.WithWindowMoveAsync(async (_, _) =>
                await BlockedAsync("reserved real window-move capture", coreBlocked: true), CancellationToken.None);
            await InputTransitionAsync(editor, () => held = core.AcquireInputDisable(), () => !core.IsInputEnabled,
                "The next source owner is observed after the reserved move releases.");
            await InputTransitionAsync(editor, () => { held.Dispose(); held = null; }, () => core.IsInputEnabled,
                "The source settles move release before a cached visibility transition.");

            editor.SetCachedPresentationVisible(false);
            try { await BlockedAsync("hidden cached owner", coreBlocked: false); }
            finally { editor.SetCachedPresentationVisible(true); }
            await MarkdownFeatureTests.CurrentAsync(editor);

            await host.Page.TestSnapshotSettingAsync(false);
            core.SetTextSelectionPosition(text.Length, text.Length);
            editor.TypeText(" dirty close source");
            var close = host.Page.TestCloseWindowAsync();
            try
            {
                await ChooseDialogAsync(close, "CloseButton", whileDialogOpen: async () =>
                    await BlockedAsync("actual window-close reminder", coreBlocked: true));
                Check(!await close && host.Page.IsEnabled && host.Core.ContainsTab(host.Core.GetTab(editor)),
                    "Canceling the real close preserves the admitted document and input owner.");
            }
            finally
            {
                if (!close.IsCompleted)
                {
                    Notepads.Presentation.Controls.Dialog.DialogManager.ActiveDialog?.Hide();
                    await close.WaitAsync(TimeSpan.FromSeconds(15));
                }
            }

            await MarkdownFeatureTests.CurrentAsync(editor);
            await PostAwaitFocusAsync(editor, preview, resumeInput: false);
            await PostAwaitFocusAsync(editor, preview, resumeInput: true);
            core.TestFeatureNative.ReadOnly = true;
            try
            {
                var before = editor.GetText();
                var version = editor.TestCommandSearchVersion;
                Check(editor.TestCommandPreviewKey(VirtualKey.F3, VirtualKeyModifiers.None),
                    "Read-only source still admits the real Markdown F3 command.");
                await UntilAsync(() => editor.TestCommandSearchVersion == version + 1 && !editor.TestSearchPending,
                    "The admitted read-only F3 search completes through its actual owner.");
                Check(await editor.TestSourceFindAsync(query) && editor.GetText() == before && core.TestFeatureNative.ReadOnly,
                    "Read-only search and selection remain available without source mutation.");
            }
            finally { core.TestFeatureNative.ReadOnly = false; }

            await VerifyChildAdmissionAsync(find);
            using (core.AcquireInputDisable())
            {
                await editor.RenameAsync("guarded-commands.txt", editor.EditingFile);
                Check(editor.EditingFileName == "guarded-commands.txt" && !editor.TestMarkdownPanelOpen,
                    "Committed unsupported-file metadata closes Markdown structurally even while user input is fenced.");
            }
            core.SetTextSelectionPosition(0, selectedUrl.Length);
            menu.TestFeatureRefresh();
            var launched = TestLauncher.Requests.Count;
            await menu.TestCommandWebClickAsync();
            menu.TestCommandShareClick();
            Check(menu.WordWrap.IsEnabled && menu.WebSearch.IsEnabled && menu.Share.IsEnabled &&
                TestLauncher.Requests.Count == launched + 1 && menu.TestCommandShareRequests == 1,
                "Normal current selection admits Web and reaches exactly one intercepted actual Share UI boundary.");
        }
        finally
        {
            held?.Dispose();
            core.IsEnabled = true;
            host.Page.IsEnabled = true;
            editor.SetCachedPresentationVisible(true);
            editor.TestBeforeFindControlContinuation = null;
            await editor.TestStopFileChecksAsync();
            await host.Page.TestSnapshotSettingAsync(snapshots);
        }

        var oldWrap = core.TextWrapping;
        var wrapNotifications = 0;
        void WrapChanged(object sender, TextWrapping value) => ++wrapNotifications;
        core.TextWrappingChanged += WrapChanged;
        var oldSubmissions = 0;
        void OldSubmit(object sender, FindAndReplaceEventArgs args) => ++oldSubmissions;
        find.OnFindAndReplaceButtonClicked += OldSubmit;
        try
        {
            host.Core.DeleteTab(host.Core.GetTab(editor));
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            var launches = TestLauncher.Requests.Count;
            var shares = menu.TestCommandShareRequests;
            menu.TestFeatureRefresh();
            menu.TestCommandWordWrapClick();
            await menu.TestCommandWebClickAsync();
            menu.TestCommandShareClick();
            await core.SearchInWebAsync();
            core.ToggleWordWrapFromCommand();
            core.TextWrapping = oldWrap == TextWrapping.Wrap ? TextWrapping.NoWrap : TextWrapping.Wrap;
            foreach (var mode in SearchModes) find.TestCommandSubmit(mode);
            Check(!menu.WordWrap.IsEnabled && !menu.WebSearch.IsEnabled && !menu.Share.IsEnabled &&
                TestLauncher.Requests.Count == launches && menu.TestCommandShareRequests == shares &&
                core.TextWrapping == oldWrap && wrapNotifications == 0 && oldSubmissions == 0,
                "Retired cached callbacks avoid native selection/layout, outbound UI, preference mutation and old child command publication.");
        }
        finally { core.TextWrappingChanged -= WrapChanged; find.OnFindAndReplaceButtonClicked -= OldSubmit; }
        log.AppendLine("PASS: CommandAdmission — real private/public/ancestor/move/close/cache fences preserve Find state/focus and Markdown/source viewport; current read-only search/configuration/structural cleanup remain admitted, stale/retired menu actions do not escape their owner.");
        await EditorCommandAdmissionClosureTests.RunAsync(host, log);

        async Task BlockedAsync(string label, bool coreBlocked)
        {
            var version = editor.TestCommandSearchVersion;
            var context = editor.TestCommandSearchContext;
            var results = editor.TestCommandFindAllResults;
            var allContext = editor.TestCommandFindAllContext;
            var running = editor.TestCommandFindAllRunning;
            var original = editor.GetText();
            var selection = core.TestFeatureNative.SelectionRevision;
            var row = core.TestFeatureNative.FirstVisibleLine;
            core.GetScrollViewerPosition(out var horizontal, out var vertical);
            var focus = FocusManager.GetFocusedElement();
            var wrapping = core.TextWrapping;
            var launches = TestLauncher.Requests.Count;
            var shares = menu.TestCommandShareRequests;
            foreach (var mode in SearchModes)
            {
                await editor.TestCommandFindAsync(query, mode);
                find.TestCommandSubmit(mode);
            }
            find.TestCommandSubmit(FindAndReplaceMode.FindOnly, previous: true);
            Check(!await editor.TestSourceFindAsync(query), "A blocked direct search is rejected before mutating existing search ownership: " + label);
            Check(!editor.TestCommandPreviewKey(VirtualKey.F3, VirtualKeyModifiers.None) &&
                !editor.TestCommandPreviewKey(VirtualKey.P, VirtualKeyModifiers.Menu),
                "A previously routed Markdown shortcut is rejected by current source admission: " + label);
            editor.ShowHideContentPreview();
            menu.TestFeatureRefresh();
            Check(!menu.WordWrap.IsEnabled && !menu.WebSearch.IsEnabled && !menu.Share.IsEnabled,
                "Opening a stale source menu projects current command admission: " + label);
            menu.TestCommandWordWrapClick();
            await menu.TestCommandWebClickAsync();
            menu.TestCommandShareClick();
            if (coreBlocked)
            {
                await core.SearchInWebAsync();
                core.ToggleWordWrapFromCommand();
                Check(!core.MarkdownSetViewportBetweenSourcePositions(0, core.TestFeatureNative.Length, 0.75),
                    "Interior reverse Markdown sync refuses a fenced real native source: " + label);
                core.MarkdownRevealByte(core.TestFeatureNative.Length);
                core.MarkdownRevealByte(core.TestFeatureNative.Length, alignToTop: true);
            }
            core.GetScrollViewerPosition(out var afterHorizontal, out var afterVertical);
            Check(editor.TestCommandSearchVersion == version && ReferenceEquals(context, editor.TestCommandSearchContext) &&
                ReferenceEquals(results, editor.TestCommandFindAllResults) && ReferenceEquals(allContext, editor.TestCommandFindAllContext) &&
                editor.TestCommandFindAllRunning == running && editor.GetText() == original &&
                core.TestFeatureNative.SelectionRevision == selection && core.TestFeatureNative.FirstVisibleLine == row &&
                horizontal == afterHorizontal && vertical == afterVertical && ReferenceEquals(focus, FocusManager.GetFocusedElement()) &&
                editor.TestMarkdownPanelOpen && ReferenceEquals(preview, editor.TestMarkdownPreview) && core.TextWrapping == wrapping &&
                TestLauncher.Requests.Count == launches && menu.TestCommandShareRequests == shares,
                $"Rejected commands preserve exact search/result/source/viewport/focus/preview and outbound authority: {label}; " +
                $"search={version}->{editor.TestCommandSearchVersion}, selection={selection}->{core.TestFeatureNative.SelectionRevision}, " +
                $"viewport={row}/{horizontal}/{vertical}->{core.TestFeatureNative.FirstVisibleLine}/{afterHorizontal}/{afterVertical}, " +
                $"ready={core.IsInputEnabled}, sourceCommand={editor.CanExecuteSourceCommand}, panel={editor.TestMarkdownPanelOpen}, " +
                $"launches={launches}->{TestLauncher.Requests.Count}, shares={shares}->{menu.TestCommandShareRequests}");
        }
    }

    private static async Task InputTransitionAsync(TextEditor editor, Action transition, Func<bool> expected, string message)
    {
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object sender, EventArgs args) { if (expected()) receipt.TrySetResult(); }
        editor.InputReadinessChanged += Changed;
        try { transition(); await receipt.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException error) { throw new TimeoutException(message + " " + editor.TestPresentationState, error); }
        finally { editor.InputReadinessChanged -= Changed; }
    }

    private static async Task SetQueryAsync(FindAndReplaceControl find, string value)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object sender, Windows.UI.Xaml.Controls.TextChangedEventArgs args)
        { if (find.TestFindInput.Text == value) changed.TrySetResult(); }
        find.TestFindInput.TextChanged += OnChanged;
        try { find.TestFindInput.Text = value; await changed.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { find.TestFindInput.TextChanged -= OnChanged; }
    }

    private static async Task VerifyChildAdmissionAsync(FindAndReplaceControl find)
    {
        var count = 0;
        void Submitted(object sender, FindAndReplaceEventArgs args) => ++count;
        find.OnFindAndReplaceButtonClicked += Submitted;
        try
        {
            find.IsEnabled = false;
            foreach (var mode in SearchModes) find.TestCommandSubmit(mode);
            Check(count == 0, "Every real Find/Replace/FindAll callback rejects a disabled child before publishing a request.");
            find.IsEnabled = true;
            await SetQueryAsync(find, string.Empty);
            foreach (var mode in SearchModes) find.TestCommandSubmit(mode);
            Check(count == 0, "Every sibling command reads the latest empty query before publishing.");
            await SetQueryAsync(find, "needle");
        }
        finally { find.IsEnabled = true; find.OnFindAndReplaceButtonClicked -= Submitted; }
    }

    private static async Task PostAwaitFocusAsync(TextEditor editor, Notepads.Presentation.Controls.Markdown.MarkdownExtensionView preview, bool resumeInput)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.ShowFindAndReplaceControl(true);
        var control = editor.TestFindControl;
        if (control.TestFindInput.Text != "needle") await SetQueryAsync(control, "needle");
        else await control.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
        editor.TestBeforeFindControlContinuation = () => { entered.TrySetResult(); return release.Task; };
        Task searching = null;
        IDisposable held = null;
        try
        {
            searching = editor.TestCommandFindAsync(new SearchContext("needle"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var version = editor.TestCommandSearchVersion;
            Check(editor.TestNativeCore.GetSelectedText() == "needle", "The held continuation follows a real successful native Find selection.");
            held = editor.TestNativeCore.AcquireInputDisable();
            Check(preview.PreviewView.Focus(FocusState.Programmatic), "The independent live preview accepts focus while the actual Find continuation is held.");
            var focus = FocusManager.GetFocusedElement();
            Check(focus != null && preview.PreviewView.FocusState != FocusState.Unfocused,
                "The actual preview owns positive focus before the stale Find continuation is released.");
            if (resumeInput)
            {
                held.Dispose();
                held = null;
            }
            release.TrySetResult();
            await searching.WaitAsync(TimeSpan.FromSeconds(15));
            Check(ReferenceEquals(focus, FocusManager.GetFocusedElement()) && editor.TestNativeCore.IsInputEnabled == resumeInput &&
                editor.TestCommandSearchVersion == version && ReferenceEquals(control, editor.TestFindControl) &&
                editor.IsLoaded && editor.TestFindNotification.IsOpen,
                "A real completed Find cannot refocus an enabled sibling panel after a later source owner fences its continuation.");
        }
        finally
        {
            release.TrySetResult();
            if (searching != null) await searching.WaitAsync(TimeSpan.FromSeconds(15));
            editor.TestBeforeFindControlContinuation = null;
            held?.Dispose();
        }
    }
}
