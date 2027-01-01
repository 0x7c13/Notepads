// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Storage;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.DiffViewer;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.Markdown;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Workspace;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using WinUIEditor;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class EditorCommandAdmissionClosureTests
{
    private const string Source = "zulu needle\ralpha needle\rbeta needle";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    internal static async Task RunAsync(FeatureTestHost host, StringBuilder log)
    {
        await CoreFindAdmissionAsync(host);
        await PanelsAndGoToAsync(host);
        await QueuedSearchAsync(host);
        await SearchCompletionAsync(host);
        await RejectedIndentationAsync(host);
        await RetainedFlyoutsAsync(host, log);
        await DeferredPasteAdmissionAsync(host, log);
        await FindAndGoToUserAdaptersAsync(host, log);
        await DiffPaneRetainedMenuAdmissionAsync(host, log);
        await CachedClipboardAndOuterKeyAdmissionAsync(host, log);
        await DiffEscapeOuterAdmissionAsync(host, log);
        await ToggleDiffPreviewAdmissionAsync(host, log);
        await LazyPanelLoadedAdmissionAsync(host, log);
        await PreLoadedDeferredPasteGenerationAsync(host, log);
        await UnloadedAndEvictedTabAdmissionAsync(host, log);
        await OwnedCoreDirectPasteAdmissionAsync(host, log);
        await FindAllButtonProjectionUnderFenceAsync(host, log);
        RetiredConfiguration();
        log.AppendLine("PASS: CommandAdmission.Closure — raw Find rejection, source Escape/GoTo/FindAll, queued searches and stale result notices, rejected indentation, every retained flyout Click/toggle and delayed paste, keyboard/unloaded/attachment deferred paste, Find/GoTo user Dismiss and retained option toggle reconciliation, Diff-pane retained Copy/SelectAll admission, and retired configuration preserve their current owner; internal cleanup, programmatic query invalidation, and read-only queries retain positive controls.");
    }

    private static async Task CoreFindAdmissionAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "closure-find.md", Encoding.UTF8.GetBytes(Source));
        var core = editor.TestNativeCore;
        var query = new SearchContext("needle");
        Check((await core.FindAsync(query)).Status == EditorSearchStatus.Found && core.TryGetMarkdownSearchMatch(out _),
            "The production native Find publishes a positive source/Markdown match.");
        var changes = 0;
        void Changed(object sender, EventArgs args) => ++changes;
        core.MarkdownSearchMatchChanged += Changed;
        try
        {
            await RejectedAsync(() => core.FindAsync(null));
            await RejectedAsync(() => core.FindAsync(new SearchContext(string.Empty)));
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                var match = core.TestClosureRawMatch;
                var serial = core.TestClosureMatchSerial;
                var events = changes;
                try { await core.FindAsync(query, cancellationToken: canceled.Token); throw new InvalidOperationException("Canceled Find unexpectedly completed."); }
                catch (OperationCanceledException) { }
                Check(Equals(match, core.TestClosureRawMatch) && serial == core.TestClosureMatchSerial && changes == events,
                    "A canceled Core.Find rejects before clearing or announcing the accepted match.");
            }
            // Check in the same UI turn before the independent, queued gate
            // reconciliation is entitled to clear a no-longer-readable match.
            using (core.AcquireInputDisable()) await RejectedAsync(() => core.FindAsync(query));
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check((await core.FindAsync(query)).Status == EditorSearchStatus.Found, "Find resumes after the private owner releases.");
            using (var capture = core.BeginWindowMove())
            {
                try { await RejectedAsync(() => core.FindAsync(query)); }
                finally { core.EndWindowMove(); }
            }
            core.TestFeatureNative.ReadOnly = true;
            try { Check((await core.FindAsync(query)).Status == EditorSearchStatus.Found, "Read-only native source still admits Find and selection."); }
            finally { core.TestFeatureNative.ReadOnly = false; }
        }
        finally { core.MarkdownSearchMatchChanged -= Changed; }

        async Task RejectedAsync(Func<Task<EditorSearchResult>> run)
        {
            var match = core.TestClosureRawMatch;
            var serial = core.TestClosureMatchSerial;
            var events = changes;
            var selection = core.TestFeatureNative.SelectionRevision;
            await run();
            Check(Equals(match, core.TestClosureRawMatch) && serial == core.TestClosureMatchSerial && changes == events &&
                selection == core.TestFeatureNative.SelectionRevision,
                "Rejected direct Core.Find preserves the exact accepted match/serial/event/selection state.");
        }
    }

    private static async Task PanelsAndGoToAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "closure-panels.md", Encoding.UTF8.GetBytes(Source));
        var core = editor.TestNativeCore;
        // Diff needs a real change from the saved baseline. Edit before Find All
        // captures its revision so its retained rows are current throughout.
        const string diffEdit = "\rDiff fixture edit";
        core.TestFeatureNative.AppendText(Encoding.UTF8.GetByteCount(diffEdit), diffEdit);
        Check(core.IsDocumentModified && editor.GetText() == Source + diffEdit,
            "The fixture's real native append creates the exact modified source before Find All is built.");
        editor.ShowHideContentPreview();
        await MarkdownFeatureTests.CurrentAsync(editor);
        editor.ShowFindAndReplaceControl(false);
        Check(await editor.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll), "Find All produces real rows.");
        foreach (var hidden in new[] { false, true })
        {
            IDisposable held = null;
            if (hidden) editor.SetCachedPresentationVisible(false); else held = core.AcquireInputDisable();
            try
            {
                var version = editor.TestCommandSearchVersion;
                var rows = editor.TestCommandFindAllResults;
                var revision = core.TestFeatureNative.SelectionRevision;
                var focus = FocusManager.GetFocusedElement();
                Check(!editor.TestClosureEscapeCommand(), "Source Escape is rejected while its current source owner is fenced/hidden.");
                editor.ShowGoToControl();
                editor.TestClosureFindAllRow(1);
                editor.TestFindAllList.SelectedIndex = 1;
                editor.TestConfirmSourceFindAll();
                editor.TestClosureFindAllClose();
                Check(editor.TestCommandSearchVersion == version && ReferenceEquals(rows, editor.TestCommandFindAllResults) &&
                    editor.TestFindAllVisible && editor.TestFindNotification.IsOpen && editor.TestMarkdownPanelOpen &&
                    core.TestFeatureNative.SelectionRevision == revision && ReferenceEquals(focus, FocusManager.GetFocusedElement()) &&
                    editor.TestGoToNotification?.IsOpen != true,
                    "Rejected source Escape/GoTo/result navigation/confirmation/close preserve panels, query ownership, selection and focus.");
            }
            finally { held?.Dispose(); if (hidden) editor.SetCachedPresentationVisible(true); }
        }
        await MarkdownFeatureTests.CurrentAsync(editor);
        Check(editor.LastSavedSnapshot != null && core.IsDocumentModified,
            "Diff admission requires the retained saved baseline and a real modified native document.");
        var diffFindAllResults = editor.TestCommandFindAllResults;
        Check(diffFindAllResults is DocumentSearchResults currentResults &&
            currentResults.Summary.Revision == core.TestFeatureNative.DocumentRevision,
            "Retained Find All rows belong to the modified source revision before Diff admission.");
        await editor.OpenSideBySideDiffViewerAsync();
        try
        {
            Check(editor.Mode == TextEditorMode.DiffPreview,
                "The modified-source fixture actually publishes Diff before testing its Escape command.");
            Check(!core.IsInputEnabled, "Published Diff retains the hidden source's input fence.");
            Check(editor.TestClosureEscapeCommand(), "Diff Escape retains its independent exit/cleanup authority.");
            Check(editor.Mode == TextEditorMode.Editing, "Diff Escape returns the editor to Editing mode.");
            Check(editor.TestFindAllVisible, "Diff Escape preserves the source's visible Find All panel.");
            Check(ReferenceEquals(diffFindAllResults, editor.TestCommandFindAllResults),
                "Diff Escape retains the same current Find All result ownership.");
        }
        finally { editor.CloseSideBySideDiffViewer(); }
        editor.TestClosureFindAllRow(1);
        Check(core.GetSelectedText() == "needle", "The same admitted result-row navigation selects the real native match.");
        editor.ShowGoToControl();
        var go = editor.TestGoToControl;
        var goPanel = editor.TestGoToNotification;
        Check(go != null && goPanel != null && goPanel.IsOpen, "Current source opens the real Go To child.");
        await UntilAsync(() => goPanel.IsLoaded && go.IsLoaded && goPanel.IsOpen &&
            goPanel.Visibility == Visibility.Visible && go.IsEnabled && go.TestInput.IsEnabled &&
            editor.CanExecuteSourceCommand,
            "Real Go To panel loads in an open, enabled, admitted state.", (int)Deadline.TotalMilliseconds);
        go.TestInput.Text = "2";
        var submitted = 0;
        var dismissed = 0;
        var keys = 0;
        go.OnGoToButtonClicked += (_, _) => ++submitted;
        go.OnDismissKeyDown += (_, _) => ++dismissed;
        go.OnGoToControlKeyDown += (_, _) => ++keys;
        var notices = new Notices();
        NotificationCenter.Instance.SetNotificationDelegate(notices);
        try
        {
            editor.SetCachedPresentationVisible(false);
            try
            {
                var selection = core.TestFeatureNative.SelectionRevision;
                editor.TestInvokeGoToCallback("2");
                Check(selection == core.TestFeatureNative.SelectionRevision && notices.Count == 0,
                    "A previously admitted outer Go To callback cannot navigate or toast from a hidden cache owner.");
                Check(!editor.CanExecuteSourceCommand && go.IsEnabled && go.TestInput.IsEnabled,
                    "Cached-hidden owner leaves GoToBar enabled while revoking owner command admission.");
                var hiddenBaseline = go.TestInput.Text;
                foreach (var rejected in new[] { "invalid hidden", "1 2", "0", "9999" })
                {
                    go.TestInput.Text = rejected;
                    Check(go.TestInput.Text == hiddenBaseline && notices.Count == 0,
                        "Cached-hidden GoToBar BeforeTextChanging cancels invalid/out-of-range text without posting a toast: " + rejected);
                }
                go.TestInput.Text = string.Empty;
                Check(go.TestInput.Text == string.Empty && notices.Count == 0,
                    "Cached-hidden GoToBar still allows programmatic empty cleanup without toasting.");
                go.TestInput.Text = hiddenBaseline;
                Check(go.TestInput.Text == hiddenBaseline && notices.Count == 0,
                    "Cached-hidden GoToBar still allows valid numeric restoration without toasting.");
            }
            finally { editor.SetCachedPresentationVisible(true); }

            using (core.AcquireInputDisable())
            {
                Check(!editor.CanExecuteSourceCommand && go.IsEnabled && go.TestInput.IsEnabled,
                    "Core-only input fence leaves GoToBar enabled while revoking owner command admission.");
                var fencedBaseline = go.TestInput.Text;
                foreach (var rejected in new[] { "invalid core", "1 2", "0", "9999" })
                {
                    go.TestInput.Text = rejected;
                    Check(go.TestInput.Text == fencedBaseline && notices.Count == 0,
                        "Core-fenced GoToBar BeforeTextChanging cancels invalid/out-of-range text without posting a toast: " + rejected);
                }
                go.TestInput.Text = string.Empty;
                Check(go.TestInput.Text == string.Empty && notices.Count == 0,
                    "Core-fenced GoToBar still allows programmatic empty cleanup without toasting.");
                go.TestInput.Text = fencedBaseline;
                Check(go.TestInput.Text == fencedBaseline && notices.Count == 0,
                    "Core-fenced GoToBar still allows valid numeric restoration without toasting.");
            }

            {
                var oldGoDuration = goPanel.AnimationDuration;
                var readyForClosing = goPanel.IsLoaded && go.IsLoaded && goPanel.IsOpen &&
                    goPanel.Visibility == Visibility.Visible && go.IsEnabled && go.TestInput.IsEnabled &&
                    editor.CanExecuteSourceCommand;
                Check(readyForClosing,
                    readyForClosing
                        ? "Loaded Go To panel remains open, enabled, and admitted before closing-panel check."
                        : $"Loaded Go To panel remains open, enabled, and admitted before closing-panel check. (panelLoaded={goPanel.IsLoaded}, goLoaded={go.IsLoaded}, isOpen={goPanel.IsOpen}, visibility={goPanel.Visibility}, goEnabled={go.IsEnabled}, inputEnabled={go.TestInput.IsEnabled}, canExecuteSource={editor.CanExecuteSourceCommand})");
                try
                {
                    goPanel.AnimationDuration = TimeSpan.FromMinutes(1);
                    goPanel.Dismiss();
                    var closingVisualState = !goPanel.IsOpen && goPanel.Visibility == Visibility.Visible && go.IsEnabled && go.TestInput.IsEnabled;
                    Check(closingVisualState,
                        closingVisualState
                            ? "Closing Go To panel stays visually open and enabled while revoking logical owner admission."
                            : $"Closing Go To panel stays visually open and enabled while revoking logical owner admission. (panelLoaded={goPanel.IsLoaded}, goLoaded={go.IsLoaded}, isOpen={goPanel.IsOpen}, visibility={goPanel.Visibility}, goEnabled={go.IsEnabled}, inputEnabled={go.TestInput.IsEnabled}, canExecuteSource={editor.CanExecuteSourceCommand})");
                    var closingBaseline = go.TestInput.Text;
                    foreach (var rejected in new[] { "invalid closing", "1 2", "0", "9999" })
                    {
                        go.TestInput.Text = rejected;
                        Check(go.TestInput.Text == closingBaseline && notices.Count == 0,
                            "Closing-panel GoToBar BeforeTextChanging cancels invalid/out-of-range text without posting a toast: " + rejected);
                    }
                    go.TestInput.Text = string.Empty;
                    Check(go.TestInput.Text == string.Empty && notices.Count == 0,
                        "Closing-panel GoToBar still allows programmatic empty cleanup without toasting.");
                    go.TestInput.Text = closingBaseline;
                    Check(go.TestInput.Text == closingBaseline && notices.Count == 0,
                        "Closing-panel GoToBar still allows valid numeric restoration without toasting.");
                }
                finally
                {
                    goPanel.Retire();
                    goPanel.AnimationDuration = oldGoDuration;
                }
                editor.ShowGoToControl();
                Check(ReferenceEquals(go, editor.TestGoToControl) && editor.TestGoToNotification.IsOpen,
                    "Reopening Go To restores live admission on the same control after closing-panel check.");
                go.TestInput.Text = "2";
            }

            go.IsEnabled = false;
            var previous = go.TestInput.Text;
            go.TestClosureSubmit();
            go.TestClosureBlockedKeyEntries();
            go.TestInput.Text = "invalid disabled text";
            Check(submitted == 0 && keys == 0 && notices.Count == 0 && go.TestInput.Text == previous,
                "Disabled child submit/keys are inert; ordinary programmatic validation still rejects invalid text without a user toast.");
            go.IsEnabled = true;

            {
                var liveBaseline = go.TestInput.Text;
                var expectedNotices = 0;
                foreach (var rejected in new[] { "invalid live", "1 2", "0", "9999" })
                {
                    go.TestInput.Text = rejected;
                    ++expectedNotices;
                    Check(go.TestInput.Text == liveBaseline && notices.Count == expectedNotices,
                        "Admitted live GoToBar BeforeTextChanging cancels invalid/out-of-range input and posts its notification: " + rejected);
                }
                go.TestInput.Text = "3";
                Check(go.TestInput.Text == "3" && notices.Count == expectedNotices,
                    "Admitted live GoToBar accepts valid in-range input without posting an error notification.");
                go.TestInput.Text = string.Empty;
                Check(go.TestInput.Text == string.Empty && notices.Count == expectedNotices,
                    "Admitted live GoToBar accepts empty cleanup without posting an error notification.");
                notices.Count = 0;
            }
            go.TestInput.Text = string.Empty;
            go.TestClosureSubmit();
            Check(submitted == 0, "The current empty Go To query is rejected before publishing.");
            go.TestInput.Text = "2";
            go.TestClosureSubmit();
            Check(submitted == 1 && core.TestFeatureNative.LineFromPosition(core.TestFeatureNative.CurrentPos) == 1,
                "The normal child callback still navigates to the requested native line.");
            go.Dispose();
            go.TestClosureSubmit();
            go.TestClosureBlockedKeyEntries();
            go.TestClosureDismiss();
            go.Focus();
            go.TestInput.Text = "invalid retired text";
            Check(submitted == 1 && dismissed == 0 && keys == 0 && notices.Count == 0,
                "Retired child callbacks/focus/validation do not publish old user commands or notices.");
            using (core.AcquireInputDisable())
            {
                editor.HideGoToControl();
                editor.HideFindAndReplaceControl();
            }
            Check(!editor.TestFindNotification.IsOpen && !editor.TestGoToNotification.IsOpen && !editor.TestFindAllVisible,
                "Internal Hide/Cancel cleanup remains available under a source-only fence.");
        }
        finally { go.IsEnabled = true; NotificationCenter.Instance.SetNotificationDelegate(host.Page); }
    }

    private static async Task QueuedSearchAsync(FeatureTestHost host)
    {
        foreach (var mode in new[] { FindAndReplaceMode.FindOnly, FindAndReplaceMode.Replace, FindAndReplaceMode.ReplaceAll, FindAndReplaceMode.FindAll })
        foreach (var hidden in new[] { false, true })
        {
            var editor = await OpenAsync(host, "closure-queue-" + Guid.NewGuid().ToString("N") + ".md", Encoding.UTF8.GetBytes(Source));
            var native = editor.TestNativeCore.TestFeatureNative;
            var entered = NewSignal();
            var release = NewSignal();
            var holder = editor.TestHoldDocumentOperationAsync(async () => { entered.TrySetResult(); await release.Task; });
            await entered.Task.WaitAsync(Deadline);
            var selection = native.SelectionRevision;
            var search = editor.TestSourceFindAsync(new SearchContext("needle"), mode: mode, replacement: "changed");
            Check(!search.IsCompleted, "The real document coordinator holds the admitted search behind prior work.");
            IDisposable held = null;
            if (hidden) editor.SetCachedPresentationVisible(false); else held = editor.TestNativeCore.AcquireInputDisable();
            var notices = new Notices();
            NotificationCenter.Instance.SetNotificationDelegate(notices);
            try
            {
                release.TrySetResult();
                await holder.WaitAsync(Deadline);
                if (hidden && mode == FindAndReplaceMode.ReplaceAll)
                    Check(await search.WaitAsync(Deadline) && editor.GetText() == Source.Replace("needle", "changed") && notices.Count == 0,
                        "An admitted whole-document edit can finish while cached without publishing UI.");
                else
                    Check(!await search.WaitAsync(Deadline) && editor.GetText() == Source && native.SelectionRevision == selection && notices.Count == 0,
                        "View-dependent commands and disabled editors reject queued edits and notices.");
            }
            finally
            {
                release.TrySetResult();
                await holder.WaitAsync(Deadline);
                await search.WaitAsync(Deadline);
                held?.Dispose();
                if (hidden) editor.SetCachedPresentationVisible(true);
                NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            }
        }
    }

    private static async Task SearchCompletionAsync(FeatureTestHost host)
    {
        foreach (var query in new[] { new SearchContext("missing"), new SearchContext("(", useRegex: true), new SearchContext("needle") })
        foreach (var all in new[] { false, true })
        {
            var editor = await OpenAsync(host, "closure-completion-" + Guid.NewGuid().ToString("N") + ".md", Encoding.UTF8.GetBytes(Source));
            var entered = NewSignal();
            var release = NewSignal();
            editor.TestBeforeSearchPresentation = () => { entered.TrySetResult(); return release.Task; };
            var search = editor.TestSourceFindAsync(query, mode: all ? FindAndReplaceMode.FindAll : FindAndReplaceMode.FindOnly);
            IDisposable held = null;
            var notices = new Notices();
            NotificationCenter.Instance.SetNotificationDelegate(notices);
            try
            {
                await entered.Task.WaitAsync(Deadline);
                held = editor.TestNativeCore.AcquireInputDisable();
                release.TrySetResult();
                Check(!await search.WaitAsync(Deadline) && notices.Count == 0 && !editor.TestCommandFindAllRunning,
                    "A completed real native search cannot publish a result/toast after a new source fence; Find All retires its running marker.");
            }
            finally
            {
                release.TrySetResult();
                await search.WaitAsync(Deadline);
                held?.Dispose();
                editor.TestBeforeSearchPresentation = null;
                NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            }
        }
    }

    private static async Task RejectedIndentationAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "closure-indentation.md", Encoding.UTF8.GetBytes(Source));
        var core = editor.TestNativeCore;
        Check(await editor.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll), "Indentation rejection starts with real Find All ownership.");
        foreach (var reason in new[] { "private", "readonly", "hidden", "yaml" })
        {
            IDisposable held = null;
            if (reason == "private") held = core.AcquireInputDisable();
            if (reason == "readonly") core.TestFeatureNative.ReadOnly = true;
            if (reason == "hidden") editor.SetCachedPresentationVisible(false);
            if (reason == "yaml") editor.SetLanguageOverride("yaml");
            try
            {
                var version = editor.TestCommandSearchVersion;
                var rows = editor.TestCommandFindAllResults;
                await editor.ConvertIndentationAsync(useTabs: true);
                Check(editor.TestCommandSearchVersion == version && ReferenceEquals(rows, editor.TestCommandFindAllResults) && editor.GetText() == Source,
                    "Rejected indentation admission preserves active search ownership before coordinator cancellation: " + reason);
            }
            finally
            {
                held?.Dispose();
                if (reason == "readonly") core.TestFeatureNative.ReadOnly = false;
                if (reason == "hidden") editor.SetCachedPresentationVisible(true);
                if (reason == "yaml") editor.SetLanguageOverride(null);
            }
        }
    }

    private static async Task RetainedFlyoutsAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "closure-flyout.md", Encoding.UTF8.GetBytes(Source));
        var core = editor.TestNativeCore;
        editor.ShowHideContentPreview();
        var preview = await MarkdownFeatureTests.CurrentAsync(editor);
        core.SetTextSelectionPosition(0, 4);
        var menu = (TextEditorContextFlyout)editor.GetContextFlyout();
        menu.TestFeatureRefresh();
        ActivateMenuItem(menu.SelectAll, log, "admitted SelectAll");
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(core.GetSelectedText() == Source, "The real retained UIA item reaches its production Select All callback before ownership changes.");
        var originalWrap = core.TextWrapping;
        var originalRtl = core.RightToLeftReadingOrder;
        var originalSync = preview.FollowSource;
        // The click-only configuration items remain ordinary MenuFlyoutItem
        // Invoke actions. The actual scroll-sync Toggle item must prove that
        // its UIA activation reaches the production IsChecked callback too.
        await AdmittedMenuRoundTripAsync(editor, menu, menu.WordWrap, () => core.TextWrapping == originalWrap, log);
        await AdmittedMenuRoundTripAsync(editor, menu, menu.RightToLeftReadingOrder, () => core.RightToLeftReadingOrder == originalRtl, log);
        await AdmittedMenuRoundTripAsync(editor, menu, menu.PreviewScrollSync, () => preview.FollowSource == originalSync, log);
        await MarkdownFeatureTests.CurrentAsync(editor);
        foreach (var retired in new[] { false, true })
        {
            await RejectedMenuActionsAsync(editor, preview, retired, directProperty: false, log);
            await RejectedMenuActionsAsync(editor, preview, retired, directProperty: true, log);
        }
        // An admitted clipboard request must also recheck the owner after the
        // provider finishes. Use a fresh live menu because the old one retired.
        var liveMenu = new TextEditorContextFlyout(editor, core);
        var deferred = CreateDeferredTextPackage("delayed paste");
        TestClipboard.SetContent(deferred.Package);
        var paste = liveMenu.TestClosurePasteAsync();
        var failed = true;
        try
        {
            await AwaitDeferredRequestAsync(deferred, paste, "Retained flyout delayed paste");
            editor.SetCachedPresentationVisible(false);
            deferred.Delivered.TrySetResult();
            await paste.WaitAsync(Deadline);
            await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                "Retained flyout delayed paste provider completed cleanly.");
            Check(editor.GetText() == Source, "A real deferred clipboard provider cannot paste after its flyout source becomes hidden.");
            failed = false;
        }
        finally
        {
            await deferred.CleanupAsync(() => paste, Deadline, suppressErrors: failed);
            editor.SetCachedPresentationVisible(true);
            liveMenu.Dispose();
            TestClipboard.Reset();
        }
    }

    private const string RetainedClipboardSentinel = "owned clipboard sentinel";

    private sealed record RetainedMenuState(string Text, ulong DocumentRevision, ulong SelectionRevision,
        long ContentVersion, long SearchVersion, object SearchContext, object FindAllResults, object FindAllContext,
        bool FindAllRunning, bool Rtl, TextWrapping Wrapping, bool FollowSource, bool PreviewOpen,
        string ClipboardText, int FlushCount, int Launches, int Shares);

    private static async Task RejectedMenuActionsAsync(TextEditor editor, MarkdownExtensionView preview,
        bool retired, bool directProperty, StringBuilder log)
    {
        // Each input kind gets a distinct menu built while its real source is
        // admitted. A previous rejected toggle's check state cannot become the
        // next property's ineffective baseline.
        await MarkdownFeatureTests.CurrentAsync(editor);
        var menu = new TextEditorContextFlyout(editor, editor.TestNativeCore);
        try
        {
            menu.TestFeatureRefresh();
            Check(editor.CanExecuteSourceCommand && menu.PreviewScrollSync.IsEnabled &&
                menu.PreviewScrollSync.IsChecked == preview.FollowSource,
                "The fresh real menu projects an admitted checked/business baseline before ownership changes.");
            var package = new DataPackage();
            package.SetText(RetainedClipboardSentinel);
            TestClipboard.Reset();
            TestClipboard.SetContent(package);
            if (retired) menu.Dispose(); else editor.SetCachedPresentationVisible(false);
            await SettleMenuActionAsync(editor, menu);
            var expected = await CaptureRetainedMenuStateAsync(editor, preview, menu);
            Check(expected.Text == Source && expected.PreviewOpen && expected.ClipboardText == RetainedClipboardSentinel &&
                expected.FlushCount == 0 && menu.PreviewScrollSync.IsChecked == expected.FollowSource,
                "The forbidden input starts from the exact source/clipboard and an aligned checked/business baseline.");
            var context = (retired ? "retired flyout" : "hidden source") + (directProperty ? " direct property" : " UIA");
            if (directProperty)
            {
                menu.TestClosureToggleScrollSync();
                Check(menu.PreviewScrollSync.IsChecked != expected.FollowSource,
                    "The independent direct property input requests the opposite business value: " + context);
                await SettleMenuActionAsync(editor, menu);
                await AssertRetainedMenuStateAsync(editor, preview, menu, expected, context);
                log.AppendLine("OBS: RetainedMenu direct property input independently settled and preserved the complete business state: " + context + ".");
            }
            else
            {
                // Keep every original item. Check its complete effects before
                // another menu action can undo or overwrite an illegal change.
                foreach (var item in menu.TestClosureClickItems)
                {
                    item.IsEnabled = true;
                    var clicks = 0;
                    var checkedBefore = (item as ToggleMenuFlyoutItem)?.IsChecked;
                    if (item is ToggleMenuFlyoutItem)
                        Check(ReferenceEquals(item, menu.PreviewScrollSync) && checkedBefore == expected.FollowSource,
                            "The actual sync Toggle starts aligned with the unchanged business state: " + context);
                    RoutedEventHandler observedClick = (_, _) => ++clicks;
                    item.Click += observedClick;
                    try
                    {
                        var activation = ActivateMenuItem(item, log, context);
                        await SettleMenuActionAsync(editor, menu);
                        if (item is ToggleMenuFlyoutItem toggle)
                            Check(toggle.IsChecked != checkedBefore.GetValueOrDefault(),
                                "The retained Toggle provider really activates its item: " + item.Text);
                        else
                            Check(clicks == 1, "The retained Invoke provider reaches exactly one real Click: " + item.Text);
                        await AssertRetainedMenuStateAsync(editor, preview, menu, expected,
                            context + "; type=" + item.GetType().FullName + "; text=[" + item.Text + "]");
                        log.AppendLine($"OBS: RetainedMenu activation={activation}; type={item.GetType().FullName}; text=[{item.Text}]; Clicks={clicks}; complete business state preserved immediately.");
                    }
                    finally { item.Click -= observedClick; }
                }
            }
        }
        finally
        {
            menu.Dispose();
            if (!retired) editor.SetCachedPresentationVisible(true);
            TestClipboard.Reset();
        }
    }

    private static Task SettleMenuActionAsync(TextEditor editor, TextEditorContextFlyout menu)
    {
        async Task DrainAsync()
        {
            // The first real dispatcher turn delivers async-void Click and
            // registers the original command Task. Join that task and actual
            // document work, including faulted tasks, before the final UI turn.
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            await Task.WhenAll(menu.TestClosureDrainContextCommandsAsync(), editor.WaitForDocumentOperationsAsync());
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        }
        return DrainAsync().WaitAsync(Deadline); // One existing shared 15-second bound for the entire settlement.
    }

    private static async Task<RetainedMenuState> CaptureRetainedMenuStateAsync(TextEditor editor,
        MarkdownExtensionView preview, TextEditorContextFlyout menu)
    {
        var clipboard = await TestClipboard.GetContent().GetTextAsync();
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        return new(editor.GetText(), native.DocumentRevision, native.SelectionRevision, core.ContentVersion,
            editor.TestCommandSearchVersion, editor.TestCommandSearchContext, editor.TestCommandFindAllResults,
            editor.TestCommandFindAllContext, editor.TestCommandFindAllRunning, core.RightToLeftReadingOrder,
            core.TextWrapping, preview.FollowSource, editor.TestMarkdownPanelOpen, clipboard, TestClipboard.FlushCount,
            TestLauncher.Requests.Count, menu.TestCommandShareRequests);
    }

    private static async Task AssertRetainedMenuStateAsync(TextEditor editor, MarkdownExtensionView preview,
        TextEditorContextFlyout menu, RetainedMenuState expected, string context)
    {
        var actual = await CaptureRetainedMenuStateAsync(editor, preview, menu);
        Check(actual.Text == Source && actual.Text == expected.Text && actual.DocumentRevision == expected.DocumentRevision &&
            actual.ContentVersion == expected.ContentVersion, "The rejected action preserves exact document bytes and versions: " + context);
        Check(actual.SelectionRevision == expected.SelectionRevision, "The rejected action preserves exact native selection: " + context);
        Check(actual.SearchVersion == expected.SearchVersion && ReferenceEquals(actual.SearchContext, expected.SearchContext) &&
            ReferenceEquals(actual.FindAllResults, expected.FindAllResults) && ReferenceEquals(actual.FindAllContext, expected.FindAllContext) &&
            actual.FindAllRunning == expected.FindAllRunning, "The rejected action preserves complete query/result ownership: " + context);
        Check(actual.Rtl == expected.Rtl && actual.Wrapping == expected.Wrapping,
            "The rejected action preserves reading order and wrapping: " + context);
        Check(actual.FollowSource == expected.FollowSource && actual.PreviewOpen && actual.PreviewOpen == expected.PreviewOpen,
            "The rejected action preserves scroll-sync business state and the live preview panel: " + context);
        Check(actual.ClipboardText == RetainedClipboardSentinel && actual.ClipboardText == expected.ClipboardText &&
            actual.FlushCount == expected.FlushCount, "The rejected action preserves the exact owned clipboard and persistence count: " + context);
        Check(actual.Launches == expected.Launches && actual.Shares == expected.Shares,
            "The rejected action cannot escape through outbound launch/share UI: " + context);
    }

    private static string ActivateMenuItem(MenuFlyoutItem item, StringBuilder log, string context)
    {
        AutomationPeer peer = FrameworkElementAutomationPeer.CreatePeerForElement(item);
        if (peer == null)
            peer = item is ToggleMenuFlyoutItem toggle
                ? new ToggleMenuFlyoutItemAutomationPeer(toggle) : new MenuFlyoutItemAutomationPeer(item);
        var invoke = peer.GetPattern(PatternInterface.Invoke) as IInvokeProvider;
        var toggleProvider = peer.GetPattern(PatternInterface.Toggle) as IToggleProvider;
        var description = $"context={context}; type={item.GetType().FullName}; text=[{item.Text}]; " +
            $"peer={peer.GetType().FullName}; Invoke={invoke != null}; Toggle={toggleProvider != null}";
        log.AppendLine("OBS: MenuActivation " + description + ".");
        if (item is ToggleMenuFlyoutItem)
        {
            Check(toggleProvider != null, "The actual Toggle item must expose Toggle: " + description);
            toggleProvider.Toggle();
            return "Toggle";
        }
        Check(invoke != null, "The click-only menu item must expose Invoke: " + description);
        invoke.Invoke();
        return "Invoke";
    }

    private static async Task AdmittedMenuRoundTripAsync(TextEditor editor, TextEditorContextFlyout menu, MenuFlyoutItem item,
        Func<bool> isOriginalState, StringBuilder log)
    {
        var clicks = 0;
        RoutedEventHandler observedClick = (_, _) => ++clicks;
        item.Click += observedClick;
        try
        {
            Check(item.IsEnabled && editor.CanExecuteSourceCommand && isOriginalState(),
                "The positive menu activation starts from the current admitted owner: " + item.Text);
            var activation = ActivateMenuItem(item, log, "admitted first activation");
            await SettleMenuActionAsync(editor, menu);
            Check(!isOriginalState(), "The real UIA activation reaches the production business callback: " + item.Text);
            if (item is not ToggleMenuFlyoutItem)
                Check(clicks == 1, "The click-only configuration action receives its actual Click exactly once: " + item.Text);
            ActivateMenuItem(item, log, "admitted restoration activation");
            await SettleMenuActionAsync(editor, menu);
            Check(isOriginalState(), "The second real UIA activation restores the original business state: " + item.Text);
            if (item is not ToggleMenuFlyoutItem)
                Check(clicks == 2, "The click-only restoration receives its second actual Click: " + item.Text);
            log.AppendLine($"OBS: AdmittedMenu activation={activation}; type={item.GetType().FullName}; text=[{item.Text}]; Clicks={clicks}; business round trip proved.");
        }
        finally { item.Click -= observedClick; }
    }

    private static async Task DeferredPasteAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        static DeferredTextPackage CreateDeferredPaste(string text, bool failProvider = false) =>
            CreateDeferredTextPackage(text, failProvider);

        var mdEditor = await OpenAsync(host, "closure-paste-cached.md", Encoding.UTF8.GetBytes(Source));
        mdEditor.ShowHideContentPreview();
        await MarkdownFeatureTests.CurrentAsync(mdEditor);
        var plainEditor = await OpenAsync(host, "closure-paste-plain.txt", Encoding.UTF8.GetBytes(Source));
        var otherEditor = await OpenAsync(host, "closure-paste-other.txt", Encoding.UTF8.GetBytes("other"));
        var mdTab = host.Core.GetTab(mdEditor);
        var plainTab = host.Core.GetTab(plainEditor);
        var otherTab = host.Core.GetTab(otherEditor);
        var mdCore = mdEditor.TestNativeCore;
        var mdNative = mdCore.TestFeatureNative;
        var plainCore = plainEditor.TestNativeCore;
        var plainNative = plainCore.TestFeatureNative;
        var plainMenu = (TextEditorContextFlyout)plainEditor.GetContextFlyout();

        // 1. Cached Markdown tab: Ctrl+V and Shift+Insert with real tab switch away
        //    (and switching back before delivery to prove source presentation epoch).
        foreach (var (key, modifiers, label) in new[]
        {
            (VirtualKey.V, VirtualKeyModifiers.Control, "Ctrl+V"),
            (VirtualKey.Insert, VirtualKeyModifiers.Shift, "Shift+Insert")
        })
        foreach (var reshowBeforeDeliver in new[] { false, true })
        {
            host.Core.SwitchTo(mdTab);
            await UntilAsync(() => mdEditor.IsLoaded && mdCore.IsLoaded && mdEditor.CanExecuteSourceCommand,
                "Cached Markdown tab is loaded and admitted before deferred keyboard paste: " + label);
            mdCore.SetTextSelectionPosition(0, 0);
            var revision = mdNative.DocumentRevision;
            var selection = mdNative.SelectionRevision;
            var contentVersion = mdCore.ContentVersion;
            var pasteCount = mdCore.TestClosurePasteCommandCount;
            var deferred = CreateDeferredPaste("cached-" + label);
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                Check(mdCore.TestHandleCoreCommand(key, modifiers),
                    "Production keyboard command table handles " + label + ".");
                Check(mdCore.TestClosurePasteCommandCount == pasteCount + 1,
                    "Keyboard " + label + " observes its exact original paste Task.");
                await AwaitDeferredRequestAsync(deferred, mdCore.TestClosureDrainPasteCommandsAsync(),
                    $"Cached deferred keyboard {label} (reshow={reshowBeforeDeliver})");
                host.Core.SwitchTo(otherTab);
                await UntilAsync(() => !mdEditor.CanExecuteSourceCommand && mdEditor.IsLoaded && otherEditor.IsLoaded,
                    "Real tab switch hides the cached Markdown tab without unloading it: " + label);
                if (reshowBeforeDeliver)
                {
                    host.Core.SwitchTo(mdTab);
                    await UntilAsync(() => mdEditor.IsLoaded && mdEditor.CanExecuteSourceCommand,
                        "Switching back restores cached Markdown visibility in a new presentation epoch: " + label);
                }
                deferred.Delivered.TrySetResult();
                await mdCore.TestClosureDrainPasteCommandsAsync().WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    $"Deferred keyboard {label} provider completed cleanly (reshow={reshowBeforeDeliver}).");
                Check(mdEditor.GetText() == Source && mdNative.DocumentRevision == revision &&
                    mdNative.SelectionRevision == selection && mdCore.ContentVersion == contentVersion,
                    $"Deferred keyboard {label} rejects commit after real cached hide (reshow={reshowBeforeDeliver}).");
                failed = false;
            }
            finally
            {
                await deferred.CleanupAsync(() => mdCore.TestClosureDrainPasteCommandsAsync(), Deadline, suppressErrors: failed);
                TestClipboard.Reset();
            }
        }

        // 2. Ordinary uncached tab: Ctrl+V, Shift+Insert, and context Paste across real Unloaded
        //    (and reloading before delivery to prove load/presentation epoch rejection).
        foreach (var trigger in new[] { "Ctrl+V", "Shift+Insert", "ContextPaste" })
        foreach (var reloadBeforeDeliver in new[] { false, true })
        {
            host.Core.SwitchTo(plainTab);
            await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded && plainEditor.CanExecuteSourceCommand,
                "Ordinary uncached tab is loaded and admitted before deferred paste: " + trigger);
            plainCore.SetTextSelectionPosition(0, 0);
            plainMenu.TestFeatureRefresh();
            Check(plainMenu.Paste.IsEnabled, "Context Paste is admitted on the live ordinary tab.");
            var revision = plainNative.DocumentRevision;
            var selection = plainNative.SelectionRevision;
            var contentVersion = plainCore.ContentVersion;
            var pasteCount = plainCore.TestClosurePasteCommandCount;
            var deferred = CreateDeferredPaste("unloaded-" + trigger);
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                Task paste = null;
                if (trigger == "Ctrl+V")
                {
                    Check(plainCore.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control), "Ctrl+V enters production adapter.");
                    Check(plainCore.TestClosurePasteCommandCount == pasteCount + 1, "Ctrl+V observes the exact original Task.");
                    paste = plainCore.TestClosureDrainPasteCommandsAsync();
                }
                else if (trigger == "Shift+Insert")
                {
                    Check(plainCore.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Shift), "Shift+Insert enters production adapter.");
                    Check(plainCore.TestClosurePasteCommandCount == pasteCount + 1, "Shift+Insert observes the exact original Task.");
                    paste = plainCore.TestClosureDrainPasteCommandsAsync();
                }
                else
                {
                    ActivateMenuItem(plainMenu.Paste, log, "deferred ordinary-unload context paste");
                }
                await AwaitDeferredRequestAsync(deferred, paste, $"Unloaded deferred {trigger} (reload={reloadBeforeDeliver})");
                host.Core.SwitchTo(otherTab);
                await UntilAsync(() => !plainEditor.IsLoaded && !plainCore.IsLoaded && otherEditor.IsLoaded,
                    "Real tab switch unloads the ordinary uncached tab: " + trigger);
                if (reloadBeforeDeliver)
                {
                    host.Core.SwitchTo(plainTab);
                    await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded && plainEditor.CanExecuteSourceCommand,
                        "Switching back reloads the ordinary tab in a new load epoch: " + trigger);
                }
                deferred.Delivered.TrySetResult();
                await plainEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                await Task.WhenAll(plainCore.TestClosureDrainPasteCommandsAsync(), plainMenu.TestClosureDrainContextCommandsAsync())
                    .WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    $"Deferred {trigger} provider completed cleanly after real ordinary Unloaded (reload={reloadBeforeDeliver}).");
                Check(plainEditor.GetText() == Source && plainNative.DocumentRevision == revision &&
                    plainNative.SelectionRevision == selection && plainCore.ContentVersion == contentVersion,
                    $"Deferred {trigger} rejects commit after real ordinary Unloaded (reload={reloadBeforeDeliver}).");
                failed = false;
            }
            finally
            {
                await deferred.CleanupAsync(async () =>
                {
                    await plainEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    await Task.WhenAll(plainCore.TestClosureDrainPasteCommandsAsync(), plainMenu.TestClosureDrainContextCommandsAsync());
                }, Deadline, suppressErrors: failed);
                TestClipboard.Reset();
            }
        }

        // 3. Read-only rejection during await, clipboard error resilience, and positive loaded pastes.
        host.Core.SwitchTo(plainTab);
        await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded && plainEditor.CanExecuteSourceCommand,
            "Ordinary tab is ready for read-only, error, and positive deferred paste controls.");
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var revision = plainNative.DocumentRevision;
            var deferred = CreateDeferredPaste("readonly-blocked");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                Check(plainCore.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control), "Ctrl+V starts before read-only.");
                await AwaitDeferredRequestAsync(deferred, plainCore.TestClosureDrainPasteCommandsAsync(), "Read-only deferred paste");
                plainNative.ReadOnly = true;
                deferred.Delivered.TrySetResult();
                await plainCore.TestClosureDrainPasteCommandsAsync().WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Read-only deferred paste provider completed cleanly.");
                Check(plainEditor.GetText() == Source && plainNative.DocumentRevision == revision,
                    "Deferred keyboard paste rejects commit when the native document becomes read-only during GetTextAsync.");
                failed = false;
            }
            finally
            {
                plainNative.ReadOnly = false;
                await deferred.CleanupAsync(() => plainCore.TestClosureDrainPasteCommandsAsync(), Deadline, suppressErrors: failed);
                TestClipboard.Reset();
            }
        }
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var revision = plainNative.DocumentRevision;
            var deferred = CreateDeferredPaste(string.Empty, failProvider: true);
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                Check(plainCore.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control), "Ctrl+V starts against failing provider.");
                await AwaitDeferredRequestAsync(deferred, plainCore.TestClosureDrainPasteCommandsAsync(), "Intentional failProvider paste");
                deferred.Delivered.TrySetResult();
                await plainCore.TestClosureDrainPasteCommandsAsync().WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: false, Deadline,
                    "Intentional failProvider completed deferral cleanly without SetData or unexpected provider error.");
                Check(plainEditor.GetText() == Source && plainNative.DocumentRevision == revision,
                    "A failing deferred clipboard provider completes cleanly without faulting or mutating the document.");
                failed = false;
            }
            finally
            {
                await deferred.CleanupAsync(() => plainCore.TestClosureDrainPasteCommandsAsync(), Deadline, suppressErrors: failed);
                TestClipboard.Reset();
            }
        }
        foreach (var trigger in new[] { "Ctrl+V", "Shift+Insert", "ContextPaste" })
        {
            plainCore.SetTextSelectionPosition(0, 0);
            plainMenu.TestFeatureRefresh();
            var deferred = CreateDeferredPaste("LIVE-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            using var probe = new PasteEnablementProbe(plainEditor, plainCore);
            await VerifyPositiveDeferredPasteAsync(
                plainEditor,
                plainCore,
                probe,
                deferred,
                startPaste: () =>
                {
                    if (trigger == "Ctrl+V")
                    {
                        Check(plainCore.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control), "Positive Ctrl+V enters adapter.");
                        return plainCore.TestClosureDrainPasteCommandsAsync();
                    }
                    if (trigger == "Shift+Insert")
                    {
                        Check(plainCore.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Shift), "Positive Shift+Insert enters adapter.");
                        return plainCore.TestClosureDrainPasteCommandsAsync();
                    }
                    ActivateMenuItem(plainMenu.Paste, log, "positive loaded context paste");
                    return null;
                },
                drainPaste: () => Task.WhenAll(plainCore.TestClosureDrainPasteCommandsAsync(), plainMenu.TestClosureDrainContextCommandsAsync()),
                expectedText: "LIVE-" + Source,
                assertionMessage: $"Admitted loaded deferred paste commits text: {trigger}.");
            plainCore.Undo();
            Check(plainEditor.GetText() == Source, "Undo restores exact source after positive deferred paste: " + trigger);
        }

        // 4. Standalone unattached TextEditorCore positive control + document attachment replacement rejection.
        using (var standalone = new TextEditorCore())
        {
            Check(!standalone.IsLoaded, "Standalone TextEditorCore starts intentionally unattached.");
            standalone.SetText("base");
            standalone.SetTextSelectionPosition(0, 0);
            var apiDeferred = CreateDeferredPaste("API-");
            TestClipboard.Reset();
            TestClipboard.SetContent(apiDeferred.Package);
            var apiPaste = standalone.PastePlainTextFromWindowsClipboardAsync(null);
            var apiFailed = true;
            try
            {
                await AwaitDeferredRequestAsync(apiDeferred, apiPaste, "Standalone unattached API deferred paste");
                apiDeferred.Delivered.TrySetResult();
                await apiPaste.WaitAsync(Deadline);
                var actual = standalone.GetText();
                await apiDeferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Standalone unattached API deferred paste provider completed cleanly.");
                Check(actual == "API-base",
                    "Intentionally unattached standalone TextEditorCore retains deferred public PastePlainTextFromWindowsClipboardAsync.");
                apiFailed = false;
            }
            finally
            {
                await apiDeferred.CleanupAsync(() => apiPaste, Deadline, suppressErrors: apiFailed);
                TestClipboard.Reset();
            }

            standalone.SetTextSelectionPosition(0, 0);
            var keyDeferred = CreateDeferredPaste("KEY-");
            TestClipboard.Reset();
            TestClipboard.SetContent(keyDeferred.Package);
            var keyFailed = true;
            try
            {
                Check(standalone.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control),
                    "Standalone unattached Ctrl+V enters production keyboard adapter.");
                var keyPaste = standalone.TestClosureDrainPasteCommandsAsync();
                await AwaitDeferredRequestAsync(keyDeferred, keyPaste, "Standalone unattached keyboard deferred paste");
                keyDeferred.Delivered.TrySetResult();
                await keyPaste.WaitAsync(Deadline);
                var actual = standalone.GetText();
                await keyDeferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Standalone unattached keyboard deferred paste provider completed cleanly.");
                Check(actual == "KEY-API-base",
                    "Intentionally unattached standalone TextEditorCore retains deferred keyboard paste.");
                keyFailed = false;
            }
            finally
            {
                await keyDeferred.CleanupAsync(() => standalone.TestClosureDrainPasteCommandsAsync(), Deadline, suppressErrors: keyFailed);
                TestClipboard.Reset();
            }

            standalone.SetText("old attachment");
            standalone.SetTextSelectionPosition(0, 0);
            var beforeAttachment = standalone.TestClosureDocumentAttachmentGeneration;
            var replaceDeferred = CreateDeferredPaste("STALE-ATTACH-");
            TestClipboard.Reset();
            TestClipboard.SetContent(replaceDeferred.Package);
            var replaceFailed = true;
            try
            {
                Check(standalone.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Shift),
                    "Deferred Shift+Insert starts before attachment replacement.");
                await AwaitDeferredRequestAsync(replaceDeferred, standalone.TestClosureDrainPasteCommandsAsync(),
                    "Standalone attachment-replacement deferred paste");
                using var replacement = await DocumentBaseline.FromTextAsync("replaced attachment", Guid.NewGuid());
                await standalone.LoadBaselineAsync(replacement, preserveUndo: false).WaitAsync(Deadline);
                Check(standalone.TestClosureDocumentAttachmentGeneration != beforeAttachment &&
                    standalone.GetText() == "replaced attachment",
                    "Baseline load genuinely replaces the native document attachment generation.");
                var afterReplaceRevision = standalone.TestFeatureNative.DocumentRevision;
                var afterReplaceSelection = standalone.TestFeatureNative.SelectionRevision;
                replaceDeferred.Delivered.TrySetResult();
                await standalone.TestClosureDrainPasteCommandsAsync().WaitAsync(Deadline);
                await replaceDeferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Standalone attachment-replacement deferred paste provider completed cleanly.");
                Check(standalone.GetText() == "replaced attachment" &&
                    standalone.TestFeatureNative.DocumentRevision == afterReplaceRevision &&
                    standalone.TestFeatureNative.SelectionRevision == afterReplaceSelection,
                    "Deferred paste rejects commit after document attachment replacement.");
                replaceFailed = false;
            }
            finally
            {
                await replaceDeferred.CleanupAsync(() => standalone.TestClosureDrainPasteCommandsAsync(), Deadline, suppressErrors: replaceFailed);
                TestClipboard.Reset();
            }
        }

        async Task StartDeferredPasteAsync(TextEditorCore targetCore, TextEditorContextFlyout targetMenu,
            string trigger, DeferredTextPackage deferred, string label)
        {
            var pasteCount = targetCore.TestClosurePasteCommandCount;
            Task paste = null;
            if (trigger == "Ctrl+V")
            {
                Check(targetCore.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control),
                    $"Ctrl+V enters production keyboard adapter ({label}).");
                Check(targetCore.TestClosurePasteCommandCount == pasteCount + 1,
                    $"Ctrl+V observes its exact original paste Task ({label}).");
                paste = targetCore.TestClosureDrainPasteCommandsAsync();
            }
            else if (trigger == "Shift+Insert")
            {
                Check(targetCore.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Shift),
                    $"Shift+Insert enters production keyboard adapter ({label}).");
                Check(targetCore.TestClosurePasteCommandCount == pasteCount + 1,
                    $"Shift+Insert observes its exact original paste Task ({label}).");
                paste = targetCore.TestClosureDrainPasteCommandsAsync();
            }
            else
            {
                targetMenu.TestFeatureRefresh();
                Check(targetMenu.Paste.IsEnabled, $"Context Paste is admitted before deferred paste ({label}).");
                ActivateMenuItem(targetMenu.Paste, log, label);
            }
            await AwaitDeferredRequestAsync(deferred, paste, label);
        }

        static async Task DrainDeferredPasteAsync(TextEditor targetEditor, TextEditorCore targetCore,
            TextEditorContextFlyout targetMenu, DeferredTextPackage deferred, string context)
        {
            deferred.Delivered.TrySetResult();
            await targetEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            await Task.WhenAll(targetCore.TestClosureDrainPasteCommandsAsync(), targetMenu.TestClosureDrainContextCommandsAsync())
                .WaitAsync(Deadline);
            await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline, context);
        }

        static Task CleanupDeferredPasteAsync(TextEditor targetEditor, TextEditorCore targetCore,
            TextEditorContextFlyout targetMenu, DeferredTextPackage deferred, bool suppressErrors) =>
            deferred.CleanupAsync(async () =>
            {
                await targetEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                await Task.WhenAll(targetCore.TestClosureDrainPasteCommandsAsync(), targetMenu.TestClosureDrainContextCommandsAsync());
            }, Deadline, suppressErrors);

        // 5. Undoable reload and revert with identical DocumentAttachmentGeneration (non-empty and 0-byte empty).
        var reloadEditor = await OpenAsync(host, "closure-paste-reload.txt", Encoding.UTF8.GetBytes("disk-v1\rline2"));
        var reloadCore = reloadEditor.TestNativeCore;
        var reloadNative = reloadCore.TestFeatureNative;
        var reloadMenu = (TextEditorContextFlyout)reloadEditor.GetContextFlyout();
        try
        {
            foreach (var trigger in new[] { "Ctrl+V", "ContextPaste" })
            {
                var diskNext = $"disk-reloaded-{trigger}\rline2";
                await FileIO.WriteBytesAsync(reloadEditor.EditingFile, Encoding.UTF8.GetBytes(diskNext));
                reloadCore.SetTextSelectionPosition(0, 0);
                reloadCore.TypeText("dirty-before-reload-");
                Check(reloadEditor.IsModified && reloadCore.IsDocumentModified,
                    "Reload target is modified before deferred paste: " + trigger);
                var beforeAttachment = reloadCore.TestClosureDocumentAttachmentGeneration;
                var deferred = CreateDeferredPaste("STALE-RELOAD-" + trigger);
                TestClipboard.Reset();
                TestClipboard.SetContent(deferred.Package);
                var failed = true;
                try
                {
                    await StartDeferredPasteAsync(reloadCore, reloadMenu, trigger, deferred,
                        "deferred non-empty reload " + trigger);
                    await reloadEditor.ReloadFromEditingFileAsync().WaitAsync(Deadline);
                    await reloadEditor.TestStopFileChecksAsync();
                    Check(reloadCore.TestClosureDocumentAttachmentGeneration == beforeAttachment &&
                        reloadEditor.GetText() == diskNext &&
                        !reloadEditor.IsModified && !reloadCore.IsDocumentModified &&
                        reloadEditor.CanExecuteSourceCommand,
                        "Non-empty undoable reload preserves attachment generation and resumes clean editing: " + trigger);
                    var afterReloadDocRev = reloadNative.DocumentRevision;
                    var afterReloadSelRev = reloadNative.SelectionRevision;
                    var afterReloadContent = reloadCore.ContentVersion;
                    await DrainDeferredPasteAsync(reloadEditor, reloadCore, reloadMenu, deferred,
                        "Non-empty undoable reload deferred paste provider completed cleanly: " + trigger);
                    Check(reloadEditor.GetText() == diskNext &&
                        !reloadEditor.IsModified && !reloadCore.IsDocumentModified &&
                        reloadNative.DocumentRevision == afterReloadDocRev &&
                        reloadNative.SelectionRevision == afterReloadSelRev &&
                        reloadCore.ContentVersion == afterReloadContent,
                        "Deferred paste rejects commit after non-empty undoable reload on the same attachment: " + trigger);
                    failed = false;
                }
                finally
                {
                    await CleanupDeferredPasteAsync(reloadEditor, reloadCore, reloadMenu, deferred, suppressErrors: failed);
                    TestClipboard.Reset();
                }
            }

            var revertBaseline = reloadEditor.GetText();
            foreach (var trigger in new[] { "Shift+Insert", "ContextPaste" })
            {
                reloadCore.SetTextSelectionPosition(0, 0);
                reloadCore.TypeText("dirty-before-revert-");
                Check(reloadEditor.IsModified && reloadCore.IsDocumentModified,
                    "Revert target is modified before deferred paste: " + trigger);
                var beforeAttachment = reloadCore.TestClosureDocumentAttachmentGeneration;
                var deferred = CreateDeferredPaste("STALE-REVERT-" + trigger);
                TestClipboard.Reset();
                TestClipboard.SetContent(deferred.Package);
                var failed = true;
                try
                {
                    await StartDeferredPasteAsync(reloadCore, reloadMenu, trigger, deferred,
                        "deferred non-empty revert " + trigger);
                    await reloadEditor.RevertAllChangesAsync().WaitAsync(Deadline);
                    Check(reloadCore.TestClosureDocumentAttachmentGeneration == beforeAttachment &&
                        reloadEditor.GetText() == revertBaseline &&
                        !reloadEditor.IsModified && !reloadCore.IsDocumentModified &&
                        reloadEditor.CanExecuteSourceCommand,
                        "Non-empty undoable revert preserves attachment generation and restores clean baseline: " + trigger);
                    var afterRevertDocRev = reloadNative.DocumentRevision;
                    var afterRevertSelRev = reloadNative.SelectionRevision;
                    var afterRevertContent = reloadCore.ContentVersion;
                    await DrainDeferredPasteAsync(reloadEditor, reloadCore, reloadMenu, deferred,
                        "Non-empty undoable revert deferred paste provider completed cleanly: " + trigger);
                    Check(reloadEditor.GetText() == revertBaseline &&
                        !reloadEditor.IsModified && !reloadCore.IsDocumentModified &&
                        reloadNative.DocumentRevision == afterRevertDocRev &&
                        reloadNative.SelectionRevision == afterRevertSelRev &&
                        reloadCore.ContentVersion == afterRevertContent,
                        "Deferred paste rejects commit after non-empty undoable revert on the same attachment: " + trigger);
                    failed = false;
                }
                finally
                {
                    await CleanupDeferredPasteAsync(reloadEditor, reloadCore, reloadMenu, deferred, suppressErrors: failed);
                    TestClipboard.Reset();
                }
            }
        }
        finally { await reloadEditor.TestStopFileChecksAsync(); }

        var emptyEditor = await OpenAsync(host, "closure-paste-empty.txt", Array.Empty<byte>());
        var emptyCore = emptyEditor.TestNativeCore;
        var emptyNative = emptyCore.TestFeatureNative;
        var emptyMenu = (TextEditorContextFlyout)emptyEditor.GetContextFlyout();
        try
        {
            Check(emptyCore.DocumentLength == 0 && emptyEditor.GetText() == string.Empty && !emptyEditor.IsModified,
                "0-byte empty file starts clean at length 0.");
            foreach (var (operation, trigger) in new[] { ("Reload", "Ctrl+V"), ("Revert", "ContextPaste") })
            {
                emptyCore.SetTextSelectionPosition(0, 0);
                var beforeAttachment = emptyCore.TestClosureDocumentAttachmentGeneration;
                var beforeDocRev = emptyNative.DocumentRevision;
                var beforeSelRev = emptyNative.SelectionRevision;
                var beforeContent = emptyCore.ContentVersion;
                var deferred = CreateDeferredPaste("STALE-EMPTY-" + operation);
                TestClipboard.Reset();
                TestClipboard.SetContent(deferred.Package);
                var failed = true;
                try
                {
                    await StartDeferredPasteAsync(emptyCore, emptyMenu, trigger, deferred,
                        $"deferred 0-byte {operation} {trigger}");
                    if (operation == "Reload")
                    {
                        await emptyEditor.ReloadFromEditingFileAsync().WaitAsync(Deadline);
                        await emptyEditor.TestStopFileChecksAsync();
                    }
                    else
                    {
                        await emptyEditor.RevertAllChangesAsync().WaitAsync(Deadline);
                    }
                    // On 0-byte -> 0-byte ReplaceDocumentWithUndo at caret 0, attachment, DocumentRevision,
                    // and SelectionRevision all remain identical, proving ContentVersion / disable generation is required.
                    Check(emptyCore.TestClosureDocumentAttachmentGeneration == beforeAttachment &&
                        emptyNative.DocumentRevision == beforeDocRev &&
                        emptyNative.SelectionRevision == beforeSelRev &&
                        emptyCore.ContentVersion != beforeContent &&
                        emptyEditor.CanExecuteSourceCommand,
                        $"0-byte undoable {operation} keeps attachment/DocRev/SelRev unchanged while advancing ContentVersion.");
                    var afterContent = emptyCore.ContentVersion;
                    await DrainDeferredPasteAsync(emptyEditor, emptyCore, emptyMenu, deferred,
                        $"0-byte undoable {operation} deferred paste provider completed cleanly.");
                    Check(emptyEditor.GetText() == string.Empty &&
                        !emptyEditor.IsModified && !emptyCore.IsDocumentModified &&
                        emptyNative.DocumentRevision == beforeDocRev &&
                        emptyNative.SelectionRevision == beforeSelRev &&
                        emptyCore.ContentVersion == afterContent,
                        $"Deferred paste rejects commit after 0-byte undoable {operation} despite unchanged native revisions.");
                    failed = false;
                }
                finally
                {
                    await CleanupDeferredPasteAsync(emptyEditor, emptyCore, emptyMenu, deferred, suppressErrors: failed);
                    TestClipboard.Reset();
                }
            }
        }
        finally { await emptyEditor.TestStopFileChecksAsync(); }

        // 6. Intervening selection/caret move (range A -> range B) on loaded tab across GetTextAsync.
        host.Core.SwitchTo(plainTab);
        await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded && plainEditor.CanExecuteSourceCommand,
            "Ordinary tab is active for selection, edit/Undo, Diff, fence, modal close, and benign paste checks.");
        foreach (var trigger in new[] { "Ctrl+V", "Shift+Insert", "ContextPaste" })
        {
            plainCore.SetTextSelectionPosition(0, 4);
            Selection(plainEditor, 0, 4, "Initial selection range A is set before deferred paste: " + trigger);
            var beforeDocRev = plainNative.DocumentRevision;
            var beforeSelRev = plainNative.SelectionRevision;
            var beforeContent = plainCore.ContentVersion;
            var deferred = CreateDeferredPaste("STALE-SEL-" + trigger);
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                await StartDeferredPasteAsync(plainCore, plainMenu, trigger, deferred,
                    "deferred selection A->B " + trigger);
                plainCore.SetTextSelectionPosition(5, 11);
                Selection(plainEditor, 5, 11, "Selection moves to range B while GetTextAsync awaits: " + trigger);
                Check(plainNative.DocumentRevision == beforeDocRev && plainNative.SelectionRevision != beforeSelRev,
                    "Moving selection A->B advances native SelectionRevision without mutating DocumentRevision: " + trigger);
                var afterMoveSelRev = plainNative.SelectionRevision;
                await DrainDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred,
                    "Selection A->B deferred paste provider completed cleanly: " + trigger);
                Check(plainEditor.GetText() == Source && !plainEditor.IsModified &&
                    plainNative.DocumentRevision == beforeDocRev &&
                    plainNative.SelectionRevision == afterMoveSelRev &&
                    plainCore.ContentVersion == beforeContent,
                    "Deferred paste rejects commit after selection move A->B: " + trigger);
                Selection(plainEditor, 5, 11, "Rejected paste preserves moved selection range B: " + trigger);
                failed = false;
            }
            finally
            {
                await CleanupDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred, suppressErrors: failed);
                TestClipboard.Reset();
            }
        }

        // 7. Intervening edit (TypeText) and intervening Undo across GetTextAsync.
        foreach (var trigger in new[] { "Ctrl+V", "ContextPaste" })
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var deferred = CreateDeferredPaste("STALE-EDIT-" + trigger);
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                await StartDeferredPasteAsync(plainCore, plainMenu, trigger, deferred,
                    "deferred intervening edit " + trigger);
                plainCore.TypeText("EDITED-");
                var editedText = "EDITED-" + Source;
                Check(plainEditor.GetText() == editedText && plainEditor.IsModified,
                    "Intervening edit commits while GetTextAsync awaits: " + trigger);
                var afterEditDocRev = plainNative.DocumentRevision;
                var afterEditSelRev = plainNative.SelectionRevision;
                var afterEditContent = plainCore.ContentVersion;
                await DrainDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred,
                    "Intervening edit deferred paste provider completed cleanly: " + trigger);
                Check(plainEditor.GetText() == editedText && plainEditor.IsModified &&
                    plainNative.DocumentRevision == afterEditDocRev &&
                    plainNative.SelectionRevision == afterEditSelRev &&
                    plainCore.ContentVersion == afterEditContent,
                    "Deferred paste rejects commit after intervening edit: " + trigger);
                failed = false;
            }
            finally
            {
                await CleanupDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred, suppressErrors: failed);
                TestClipboard.Reset();
                if (plainEditor.GetText() != Source) plainCore.Undo();
            }
            Check(plainEditor.GetText() == Source && !plainEditor.IsModified,
                "Undo restores clean baseline after intervening edit check: " + trigger);
        }

        foreach (var trigger in new[] { "Shift+Insert", "ContextPaste" })
        {
            plainCore.SetTextSelectionPosition(0, 0);
            plainCore.TypeText("PRE-UNDO-");
            Check(plainEditor.GetText() == "PRE-UNDO-" + Source && plainEditor.IsModified,
                "Pre-Undo edit seeds undoable state before deferred paste: " + trigger);
            var deferred = CreateDeferredPaste("STALE-UNDO-" + trigger);
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                await StartDeferredPasteAsync(plainCore, plainMenu, trigger, deferred,
                    "deferred intervening Undo " + trigger);
                plainCore.Undo();
                Check(plainEditor.GetText() == Source && !plainEditor.IsModified,
                    "Intervening Undo restores clean source while GetTextAsync awaits: " + trigger);
                var afterUndoDocRev = plainNative.DocumentRevision;
                var afterUndoSelRev = plainNative.SelectionRevision;
                var afterUndoContent = plainCore.ContentVersion;
                await DrainDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred,
                    "Intervening Undo deferred paste provider completed cleanly: " + trigger);
                Check(plainEditor.GetText() == Source && !plainEditor.IsModified &&
                    plainNative.DocumentRevision == afterUndoDocRev &&
                    plainNative.SelectionRevision == afterUndoSelRev &&
                    plainCore.ContentVersion == afterUndoContent,
                    "Deferred paste rejects commit after intervening Undo: " + trigger);
                failed = false;
            }
            finally
            {
                await CleanupDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred, suppressErrors: failed);
                TestClipboard.Reset();
                if (plainEditor.GetText() != Source) plainCore.Undo();
            }
        }

        // 8. Same-tab Side-by-Side Diff open/close round-trip across GetTextAsync (revisions unchanged).
        plainCore.SetTextSelectionPosition(0, 0);
        plainCore.TypeText("DIFF-BASE-");
        var diffBase = "DIFF-BASE-" + Source;
        Check(plainEditor.GetText() == diffBase && plainEditor.IsModified,
            "Modified source prepares real Side-by-Side Diff round-trip.");
        try
        {
            foreach (var trigger in new[] { "Ctrl+V", "ContextPaste" })
            {
                plainCore.SetTextSelectionPosition(0, 0);
                var beforeAttachment = plainCore.TestClosureDocumentAttachmentGeneration;
                var beforeDocRev = plainNative.DocumentRevision;
                var beforeSelRev = plainNative.SelectionRevision;
                var beforeContent = plainCore.ContentVersion;
                var deferred = CreateDeferredPaste("STALE-DIFF-" + trigger);
                TestClipboard.Reset();
                TestClipboard.SetContent(deferred.Package);
                var failed = true;
                try
                {
                    await StartDeferredPasteAsync(plainCore, plainMenu, trigger, deferred,
                        "deferred Diff round-trip " + trigger);
                    await plainEditor.OpenSideBySideDiffViewerAsync().WaitAsync(Deadline);
                    Check(plainEditor.Mode == TextEditorMode.DiffPreview && !plainEditor.CanExecuteSourceCommand,
                        "Opening Side-by-Side Diff fences source editing during deferred paste: " + trigger);
                    plainEditor.CloseSideBySideDiffViewer();
                    await UntilAsync(() => plainEditor.Mode == TextEditorMode.Editing && plainEditor.CanExecuteSourceCommand,
                        "Closing Side-by-Side Diff restores same-tab source editing: " + trigger);
                    await DrainDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred,
                        "Diff round-trip deferred paste provider completed cleanly: " + trigger);
                    Check(plainEditor.GetText() == diffBase && plainEditor.IsModified &&
                        plainCore.TestClosureDocumentAttachmentGeneration == beforeAttachment &&
                        plainNative.DocumentRevision == beforeDocRev &&
                        plainNative.SelectionRevision == beforeSelRev &&
                        plainCore.ContentVersion == beforeContent,
                        "Deferred paste rejects commit after same-tab Diff open/close round-trip: " + trigger);
                    failed = false;
                }
                finally
                {
                    plainEditor.CloseSideBySideDiffViewer();
                    await CleanupDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred, suppressErrors: failed);
                    TestClipboard.Reset();
                }
            }
        }
        finally
        {
            plainEditor.CloseSideBySideDiffViewer();
            if (plainEditor.GetText() != Source) plainCore.Undo();
        }
        Check(plainEditor.GetText() == Source && !plainEditor.IsModified,
            "Undo restores clean baseline after Diff round-trip paste checks.");

        // 9. Private core fence, private outer fence, public core IsEnabled false-edge, and sustained modal close-window Cancel.
        foreach (var fenceKind in new[] { "CorePrivate", "OuterPrivate" })
        foreach (var trigger in new[] { "Ctrl+V", "ContextPaste" })
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var beforeDocRev = plainNative.DocumentRevision;
            var beforeSelRev = plainNative.SelectionRevision;
            var beforeContent = plainCore.ContentVersion;
            var deferred = CreateDeferredPaste($"STALE-{fenceKind}-{trigger}");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                await StartDeferredPasteAsync(plainCore, plainMenu, trigger, deferred,
                    $"deferred {fenceKind} fence {trigger}");
                using (fenceKind == "CorePrivate" ? plainCore.AcquireInputDisable() : plainEditor.TestAcquireInputDisable())
                {
                    Check(!plainEditor.CanExecuteSourceCommand,
                        $"Temporary {fenceKind} lease fences source command admission: {trigger}");
                }
                Check(plainEditor.CanExecuteSourceCommand,
                    $"Releasing temporary {fenceKind} lease synchronously restores live admission: {trigger}");
                await DrainDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred,
                    $"{fenceKind} fence deferred paste provider completed cleanly: {trigger}");
                Check(plainEditor.GetText() == Source && !plainEditor.IsModified &&
                    plainNative.DocumentRevision == beforeDocRev &&
                    plainNative.SelectionRevision == beforeSelRev &&
                    plainCore.ContentVersion == beforeContent,
                    $"Deferred paste rejects commit after same-turn {fenceKind} fence round-trip: {trigger}");
                failed = false;
            }
            finally
            {
                await CleanupDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred, suppressErrors: failed);
                TestClipboard.Reset();
            }
        }

        // Delivered public core IsEnabled=false -> true edge (independent of outer TextEditor_IsEnabledChanged).
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var beforeDocRev = plainNative.DocumentRevision;
            var beforeSelRev = plainNative.SelectionRevision;
            var beforeContent = plainCore.ContentVersion;
            var coreSawFalseEdge = false;
            DependencyPropertyChangedEventHandler onCoreEnabled = (_, e) => { if (e.NewValue is false) coreSawFalseEdge = true; };
            plainCore.IsEnabledChanged += onCoreEnabled;
            var deferred = CreateDeferredPaste("STALE-CORE-DISABLE-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                await StartDeferredPasteAsync(plainCore, plainMenu, "Ctrl+V", deferred,
                    "deferred core IsEnabled false-edge");
                plainCore.IsEnabled = false;
                await UntilAsync(() => coreSawFalseEdge && !plainCore.IsInputEnabled,
                    "Public core disable delivers IsEnabledChanged(false) while GetTextAsync awaits.");
                plainCore.ClearValue(Control.IsEnabledProperty);
                await UntilAsync(() => plainCore.IsInputEnabled && plainEditor.CanExecuteSourceCommand,
                    "Restoring unset core IsEnabled resumes live admission.");
                await DrainDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred,
                    "Delivered core IsEnabled false-edge deferred paste provider completed cleanly.");
                Check(plainEditor.GetText() == Source && !plainEditor.IsModified &&
                    plainNative.DocumentRevision == beforeDocRev &&
                    plainNative.SelectionRevision == beforeSelRev &&
                    plainCore.ContentVersion == beforeContent,
                    "Deferred paste rejects commit after delivered public core IsEnabledChanged(false) round-trip.");
                failed = false;
            }
            finally
            {
                plainCore.IsEnabledChanged -= onCoreEnabled;
                plainCore.ClearValue(Control.IsEnabledProperty);
                await CleanupDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred, suppressErrors: failed);
                TestClipboard.Reset();
                await plainEditor.TestStopFileChecksAsync();
            }
        }

        // Sustained actual modal close-window reminder Cancel (delivers inherited ancestor IsEnabledChanged(false)).
        {
            var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
            var editorSawFalseEdge = false;
            var coreSawFalseEdge = false;
            DependencyPropertyChangedEventHandler onEditorEnabled = (_, e) => { if (e.NewValue is false) editorSawFalseEdge = true; };
            DependencyPropertyChangedEventHandler onCoreEnabled = (_, e) => { if (e.NewValue is false) coreSawFalseEdge = true; };
            plainEditor.IsEnabledChanged += onEditorEnabled;
            plainCore.IsEnabledChanged += onCoreEnabled;
            var deferred = CreateDeferredPaste("STALE-MODAL-CLOSE-");
            Task<bool> close = null;
            var failed = true;
            try
            {
                await host.Page.TestSnapshotSettingAsync(false);
                plainCore.SetTextSelectionPosition(0, 0);
                plainCore.TypeText("MODAL-CLOSE-");
                var modalBase = "MODAL-CLOSE-" + Source;
                Check(plainEditor.GetText() == modalBase && plainEditor.IsModified,
                    "Modified tab seeds real AppCloseSaveReminderDialog.");
                var beforeDocRev = plainNative.DocumentRevision;
                var beforeSelRev = plainNative.SelectionRevision;
                var beforeContent = plainCore.ContentVersion;
                TestClipboard.Reset();
                TestClipboard.SetContent(deferred.Package);
                await StartDeferredPasteAsync(plainCore, plainMenu, "Ctrl+V", deferred,
                    "deferred sustained modal close-window reminder");
                close = host.Page.TestCloseWindowAsync();
                await ChooseDialogAsync(close, "CloseButton", whileDialogOpen: async () =>
                    await UntilAsync(() => editorSawFalseEdge && coreSawFalseEdge &&
                        !host.Page.IsEnabled && !plainEditor.CanExecuteSourceCommand,
                        "Sustained real close-window reminder delivers inherited IsEnabledChanged(false) while open."));
                Check(!await close && host.Page.IsEnabled && host.Core.ContainsTab(plainTab),
                    "Canceling the real close-window reminder keeps the tab and restores MainPage enablement.");
                await UntilAsync(() => host.Page.IsEnabled && plainEditor.IsEnabled && plainEditor.CanExecuteSourceCommand,
                    "Source editor resumes live admission after canceling the modal close-window reminder.");
                await DrainDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred,
                    "Sustained modal close-window reminder deferred paste provider completed cleanly.");
                Check(plainEditor.GetText() == modalBase && plainEditor.IsModified &&
                    plainNative.DocumentRevision == beforeDocRev &&
                    plainNative.SelectionRevision == beforeSelRev &&
                    plainCore.ContentVersion == beforeContent,
                    "Deferred paste rejects commit after sustained real modal close-window reminder Cancel.");
                failed = false;
            }
            finally
            {
                plainEditor.IsEnabledChanged -= onEditorEnabled;
                plainCore.IsEnabledChanged -= onCoreEnabled;
                if (close != null && !close.IsCompleted)
                {
                    Notepads.Presentation.Controls.Dialog.DialogManager.ActiveDialog?.Hide();
                    if (failed) { try { await close.WaitAsync(Deadline); } catch { } }
                    else await close.WaitAsync(Deadline);
                }
                await CleanupDeferredPasteAsync(plainEditor, plainCore, plainMenu, deferred, suppressErrors: failed);
                TestClipboard.Reset();
                if (plainEditor.GetText() != Source) plainCore.Undo();
                await host.Page.TestSnapshotSettingAsync(snapshots);
                await plainEditor.TestStopFileChecksAsync();
            }
            Check(plainEditor.GetText() == Source && !plainEditor.IsModified,
                "Sustained modal close-window test restores clean source and snapshot preference.");
        }

        // 10. Public standalone unattached TextEditorCore negative controls (selection A->B, intervening edit, private fence).
        using (var standalone = new TextEditorCore())
        {
            var standaloneNative = standalone.TestFeatureNative;
            standalone.SetText("alpha beta gamma");

            // 10a. Public PastePlainTextFromWindowsClipboardAsync across selection A -> B.
            standalone.SetTextSelectionPosition(0, 5);
            var docRev = standaloneNative.DocumentRevision;
            var selDeferred = CreateDeferredPaste("STALE-STANDALONE-SEL-");
            TestClipboard.Reset();
            TestClipboard.SetContent(selDeferred.Package);
            var selPaste = standalone.PastePlainTextFromWindowsClipboardAsync(null);
            var selFailed = true;
            try
            {
                await AwaitDeferredRequestAsync(selDeferred, selPaste, "Standalone selection A->B deferred paste");
                standalone.SetTextSelectionPosition(6, 10);
                var afterSelRev = standaloneNative.SelectionRevision;
                selDeferred.Delivered.TrySetResult();
                await selPaste.WaitAsync(Deadline);
                await selDeferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Standalone selection A->B deferred paste provider completed cleanly.");
                Check(standalone.GetText() == "alpha beta gamma" &&
                    standaloneNative.DocumentRevision == docRev &&
                    standaloneNative.SelectionRevision == afterSelRev,
                    "Public standalone PastePlainTextFromWindowsClipboardAsync rejects commit after selection move A->B.");
                selFailed = false;
            }
            finally
            {
                await selDeferred.CleanupAsync(() => selPaste, Deadline, suppressErrors: selFailed);
                TestClipboard.Reset();
            }

            // 10b. Public PastePlainTextFromWindowsClipboardAsync across intervening edit.
            standalone.SetTextSelectionPosition(0, 0);
            var editDeferred = CreateDeferredPaste("STALE-STANDALONE-EDIT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(editDeferred.Package);
            var editPaste = standalone.PastePlainTextFromWindowsClipboardAsync(null);
            var editFailed = true;
            try
            {
                await AwaitDeferredRequestAsync(editDeferred, editPaste, "Standalone intervening edit deferred paste");
                standalone.TypeText("NEW-");
                var afterEditDocRev = standaloneNative.DocumentRevision;
                var afterEditSelRev = standaloneNative.SelectionRevision;
                editDeferred.Delivered.TrySetResult();
                await editPaste.WaitAsync(Deadline);
                await editDeferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Standalone intervening edit deferred paste provider completed cleanly.");
                Check(standalone.GetText() == "NEW-alpha beta gamma" &&
                    standaloneNative.DocumentRevision == afterEditDocRev &&
                    standaloneNative.SelectionRevision == afterEditSelRev,
                    "Public standalone PastePlainTextFromWindowsClipboardAsync rejects commit after intervening edit.");
                editFailed = false;
            }
            finally
            {
                await editDeferred.CleanupAsync(() => editPaste, Deadline, suppressErrors: editFailed);
                TestClipboard.Reset();
            }

            // 10c. Public PastePlainTextFromWindowsClipboardAsync across private core fence round-trip.
            standalone.SetTextSelectionPosition(0, 0);
            var fenceDocRev = standaloneNative.DocumentRevision;
            var fenceSelRev = standaloneNative.SelectionRevision;
            var fenceContent = standalone.ContentVersion;
            var fenceDeferred = CreateDeferredPaste("STALE-STANDALONE-FENCE-");
            TestClipboard.Reset();
            TestClipboard.SetContent(fenceDeferred.Package);
            var fencePaste = standalone.PastePlainTextFromWindowsClipboardAsync(null);
            var fenceFailed = true;
            try
            {
                await AwaitDeferredRequestAsync(fenceDeferred, fencePaste, "Standalone private fence deferred paste");
                using (standalone.AcquireInputDisable())
                    Check(!standalone.IsInputEnabled, "Standalone AcquireInputDisable fences input synchronously.");
                Check(standalone.IsInputEnabled, "Standalone AcquireInputDisable release resumes input synchronously.");
                fenceDeferred.Delivered.TrySetResult();
                await fencePaste.WaitAsync(Deadline);
                await fenceDeferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Standalone private fence deferred paste provider completed cleanly.");
                Check(standalone.GetText() == "NEW-alpha beta gamma" &&
                    standaloneNative.DocumentRevision == fenceDocRev &&
                    standaloneNative.SelectionRevision == fenceSelRev &&
                    standalone.ContentVersion == fenceContent,
                    "Public standalone PastePlainTextFromWindowsClipboardAsync rejects commit after private fence round-trip.");
                fenceFailed = false;
            }
            finally
            {
                await fenceDeferred.CleanupAsync(() => fencePaste, Deadline, suppressErrors: fenceFailed);
                TestClipboard.Reset();
            }
        }

        // 11. Benign config + focus + scroll + MarkSaved positive control (proving no over-invalidation).
        var scrollSource = string.Join("\r", Enumerable.Range(1, 120).Select(i => $"benign line {i:D3}"));
        var benignEditor = await OpenAsync(host, "closure-paste-benign.txt", Encoding.UTF8.GetBytes(scrollSource));
        var benignCore = benignEditor.TestNativeCore;
        var benignNative = benignCore.TestFeatureNative;
        var benignMenu = (TextEditorContextFlyout)benignEditor.GetContextFlyout();
        var originalWrap = benignCore.TextWrapping;
        var originalLineNumbers = benignCore.DisplayLineNumbers;
        var originalHighlighter = benignCore.DisplayLineHighlighter;
        foreach (var trigger in new[] { "Ctrl+V", "ContextPaste" })
        {
            benignCore.SetTextSelectionPosition(0, 0);
            var deferred = CreateDeferredPaste("BENIGN-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                await StartDeferredPasteAsync(benignCore, benignMenu, trigger, deferred,
                    "benign config+focus+scroll " + trigger);
                benignCore.TextWrapping = originalWrap == TextWrapping.Wrap ? TextWrapping.NoWrap : TextWrapping.Wrap;
                benignCore.DisplayLineNumbers = !originalLineNumbers;
                benignCore.DisplayLineHighlighter = !originalHighlighter;
                benignCore.Focus(FocusState.Programmatic);
                benignNative.LineScroll(0, 10);
                benignCore.MarkSaved();
                log.AppendLine($"OBS: BenignDeferredPaste trigger={trigger}, firstVisibleLine={benignNative.FirstVisibleLine}, wrap={benignCore.TextWrapping}");
                deferred.Delivered.TrySetResult();
                await benignEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                await Task.WhenAll(benignCore.TestClosureDrainPasteCommandsAsync(), benignMenu.TestClosureDrainContextCommandsAsync())
                    .WaitAsync(Deadline);
                var actual = benignEditor.GetText();
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Benign positive deferred paste provider completed cleanly: " + trigger);
                Check(actual == "BENIGN-" + scrollSource,
                    "Benign config, focus, scroll, and MarkSaved do not over-invalidate a valid deferred paste: " + trigger);
                benignCore.Undo();
                Check(benignEditor.GetText() == scrollSource && !benignEditor.IsModified,
                    "Undo restores clean baseline after benign positive deferred paste: " + trigger);
                failed = false;
            }
            finally
            {
                benignCore.TextWrapping = originalWrap;
                benignCore.DisplayLineNumbers = originalLineNumbers;
                benignCore.DisplayLineHighlighter = originalHighlighter;
                await CleanupDeferredPasteAsync(benignEditor, benignCore, benignMenu, deferred, suppressErrors: failed);
                TestClipboard.Reset();
            }
        }

        log.AppendLine("OBS: DeferredPasteAdmission verified cached hide, ordinary unload, epoch re-entry, attachment replacement, non-empty and 0-byte undoable reload/revert, selection A->B, intervening edit/Undo, Diff round-trip, core/outer private fences, delivered core IsEnabled and sustained modal close-window Cancel, standalone public API negatives/positives, read-only/error handling, and benign config/focus/scroll positives.");
    }

    private static async Task FindAndGoToUserAdaptersAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "closure-adapters.md", Encoding.UTF8.GetBytes(Source));
        editor.ShowHideContentPreview();
        await MarkdownFeatureTests.CurrentAsync(editor);
        var other = await OpenAsync(host, "closure-adapters-other.txt", Encoding.UTF8.GetBytes("other"));
        var editorTab = host.Core.GetTab(editor);
        var otherTab = host.Core.GetTab(other);
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;

        host.Core.SwitchTo(editorTab);
        await UntilAsync(() => editor.IsLoaded && core.IsLoaded && editor.CanExecuteSourceCommand,
            "Markdown source tab is active before Find/GoTo user-adapter checks.");
        editor.ShowFindAndReplaceControl(false);
        var find = editor.TestFindControl;
        await UntilAsync(() => find.IsLoaded && editor.TestFindNotification.IsOpen,
            "Find panel is loaded and open.");
        find.TestFindInput.Text = "needle";
        await UntilAsync(() => find.TestFindInput.Text == "needle" && find.TestNextButton.IsEnabled,
            "Find query is populated.");
        Check(await editor.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll) &&
            editor.TestFindAllVisible && editor.TestCommandFindAllResults != null && editor.TestCommandSearchContext != null,
            "Real Find All seeds owned results and search context.");

        // 1. Positive live UIA Toggle on Find MatchCase option updates accepted state and invalidates old results.
        Check(!find.TestMatchCase.IsChecked && find.TestMatchCase.IsEnabled,
            "MatchCase starts unchecked and enabled on the admitted Find panel.");
        ActivateMenuItem(find.TestMatchCase, log, "admitted Find MatchCase toggle");
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(find.TestMatchCase.IsChecked && find.TestOptionIndicatorVisible && !editor.TestFindAllVisible,
            "Admitted live MatchCase UIA toggle updates option state, indicator, and invalidates previous case-insensitive Find All results.");

        Check(await editor.TestSourceFindAsync(new SearchContext("needle", matchCase: true), mode: FindAndReplaceMode.FindAll) &&
            editor.TestFindAllVisible && editor.TestCommandFindAllResults != null && editor.TestCommandSearchContext != null,
            "Find All re-seeds owned results for the accepted MatchCase option.");

        // 2. Core-only input fence: enabled sibling Find DismissButton refuses real UIA click;
        //    option flyout projects disabled items under fence and re-enables afterward.
        using (core.AcquireInputDisable())
        {
            Check(!core.IsInputEnabled && !editor.CanExecuteSourceCommand &&
                find.IsEnabled && find.TestClosureDismissButton.IsEnabled,
                "Core-only input fence leaves sibling Find DismissButton enabled while blocking source commands.");
            var version = editor.TestCommandSearchVersion;
            var rows = editor.TestCommandFindAllResults;
            var ctx = editor.TestCommandSearchContext;
            var clicks = 0;
            RoutedEventHandler observedClick = (_, _) => ++clicks;
            find.TestClosureDismissButton.Click += observedClick;
            try
            {
                FeatureUI.Invoke(find.TestClosureDismissButton);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            }
            finally { find.TestClosureDismissButton.Click -= observedClick; }
            Check(clicks == 1 && editor.TestFindNotification.IsOpen && editor.TestFindAllVisible &&
                editor.TestCommandSearchVersion == version && ReferenceEquals(rows, editor.TestCommandFindAllResults) &&
                ReferenceEquals(ctx, editor.TestCommandSearchContext),
                "Real UIA click on enabled Find DismissButton delivers Click and is rejected under a core-only input fence.");
            find.TestClosureRefreshOptionFlyout();
            Check(!find.TestMatchCase.IsEnabled && !find.TestWholeWord.IsEnabled && !find.TestRegex.IsEnabled &&
                find.TestMatchCase.IsChecked && find.TestOptionIndicatorVisible,
                "Opening Find options under a core fence projects disabled items while preserving accepted checked state.");
        }
        find.TestClosureRefreshOptionFlyout();
        Check(find.TestMatchCase.IsEnabled && find.TestWholeWord.IsEnabled && find.TestRegex.IsEnabled &&
            find.TestMatchCase.IsChecked,
            "Option flyout re-enables items and preserves accepted state after core fence release.");

        // 3. Retained enabled Find option ToggleMenuFlyoutItem under cached-hidden (real tab switch)
        //    and closing panel reconciles IsChecked back to accepted state and preserves source results.
        var retainedMatchCase = find.TestMatchCase;
        Check(retainedMatchCase.IsEnabled && retainedMatchCase.IsChecked,
            "Retained MatchCase item starts enabled and checked before cached hide.");
        {
            var version = editor.TestCommandSearchVersion;
            var rows = editor.TestCommandFindAllResults;
            var ctx = editor.TestCommandSearchContext;
            host.Core.SwitchTo(otherTab);
            await UntilAsync(() => !editor.CanExecuteSourceCommand && editor.IsLoaded && other.IsLoaded,
                "Real tab switch hides cached Markdown owner before retained Find option toggle.");
            var clicks = 0;
            RoutedEventHandler observedClick = (_, _) => ++clicks;
            retainedMatchCase.Click += observedClick;
            try
            {
                ActivateMenuItem(retainedMatchCase, log, "cached-hidden stale Find MatchCase toggle");
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            }
            finally { retainedMatchCase.Click -= observedClick; }
            Check(clicks == 1 && retainedMatchCase.IsChecked && find.TestOptionIndicatorVisible &&
                editor.TestCommandSearchVersion == version && ReferenceEquals(rows, editor.TestCommandFindAllResults) &&
                ReferenceEquals(ctx, editor.TestCommandSearchContext) && editor.TestFindAllVisible,
                "Stale UIA toggle on retained Find option under cached hide delivers Click, reconciles checked state, and preserves Find All results.");
        }
        host.Core.SwitchTo(editorTab);
        await UntilAsync(() => editor.IsLoaded && editor.CanExecuteSourceCommand,
            "Switching back restores Markdown tab visibility.");
        editor.ShowFindAndReplaceControl(false);
        Check(retainedMatchCase.IsEnabled && retainedMatchCase.IsChecked && find.TestOptionIndicatorVisible,
            "Reopening Find reconciles option enablement and retains accepted checked state.");

        {
            var findPanel = editor.TestFindNotification;
            var oldDuration = findPanel.AnimationDuration;
            var queryEvents = 0;
            void OnQuery(object sender, SearchContext context) => ++queryEvents;
            find.SearchQueryChanged += OnQuery;
            var clicks = 0;
            RoutedEventHandler observedClick = (_, _) => ++clicks;
            retainedMatchCase.Click += observedClick;
            try
            {
                findPanel.AnimationDuration = TimeSpan.FromMinutes(1);
                findPanel.Dismiss();
                Check(!findPanel.IsOpen && findPanel.Visibility == Visibility.Visible,
                    "Find panel is logically closing while visually open.");
                ActivateMenuItem(retainedMatchCase, log, "closing-panel stale Find MatchCase toggle");
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(clicks == 1 && queryEvents == 0 && retainedMatchCase.IsChecked && find.TestOptionIndicatorVisible,
                    "Stale UIA toggle on retained Find option while panel is closing delivers Click, publishes zero query changes, and reconciles checked state.");
            }
            finally
            {
                retainedMatchCase.Click -= observedClick;
                find.SearchQueryChanged -= OnQuery;
                findPanel.Retire();
                findPanel.AnimationDuration = oldDuration;
            }
        }

        // 4. Positive counterexample: programmatic query change while fenced MUST invalidate stale Find All rows
        //    (a blanket FindAllQueryChanged guard would fail this check).
        static async Task SetFindTextAsync(FindAndReplaceControl control, string value)
        {
            var changed = NewSignal();
            void OnChanged(object sender, TextChangedEventArgs args)
            {
                if (control.TestFindInput.Text == value) changed.TrySetResult();
            }
            control.TestFindInput.TextChanged += OnChanged;
            try
            {
                control.TestFindInput.Text = value;
                await changed.Task.WaitAsync(Deadline);
            }
            finally { control.TestFindInput.TextChanged -= OnChanged; }
        }

        editor.ShowFindAndReplaceControl(false);
        await UntilAsync(() => editor.TestFindNotification.IsOpen && find.IsLoaded, "Find panel reopens for programmatic invalidation counterexample.");
        if (find.TestFindInput.Text != "needle") await SetFindTextAsync(find, "needle");
        Check(await editor.TestSourceFindAsync(new SearchContext("needle", matchCase: true), mode: FindAndReplaceMode.FindAll) &&
            editor.TestFindAllVisible && editor.TestCommandFindAllResults != null && editor.TestCommandSearchContext != null,
            "Find All seeds results before fenced programmatic query change.");
        using (core.AcquireInputDisable())
        {
            Check(!editor.CanExecuteSourceCommand, "Core fence is active during programmatic query invalidation.");
            await SetFindTextAsync(find, "programmatic-changed");
            Check(!editor.TestFindAllVisible && editor.TestCommandFindAllResults == null && editor.TestCommandSearchContext == null,
                "Programmatic query change under a core fence MUST still invalidate stale Find All rows and search context.");
        }

        // 4b. Programmatic option/configuration updates under a core-only fence MUST update accepted option
        //     snapshots on legitimate TextChanged publication so a subsequent rejected stale UIA Toggle
        //     neither rolls back unrelated/newly accepted configuration nor breaks mutual-exclusion projection.
        async Task ResetAllFindOptionsAsync(string label)
        {
            editor.ShowFindAndReplaceControl(false);
            await UntilAsync(() => editor.TestFindNotification.IsOpen && find.IsLoaded && editor.CanExecuteSourceCommand,
                "Find panel is admitted before resetting options: " + label);
            if (find.TestMatchCase.IsChecked)
            {
                ActivateMenuItem(find.TestMatchCase, log, "reset MatchCase before " + label);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            }
            if (find.TestWholeWord.IsChecked)
            {
                ActivateMenuItem(find.TestWholeWord, log, "reset WholeWord before " + label);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            }
            if (find.TestRegex.IsChecked)
            {
                ActivateMenuItem(find.TestRegex, log, "reset UseRegex before " + label);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            }
            editor.ShowFindAndReplaceControl(false);
            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            if (find.TestFindInput.Text != "needle") await SetFindTextAsync(find, "needle");
            Check(!find.TestMatchCase.IsChecked && !find.TestWholeWord.IsChecked && !find.TestRegex.IsChecked &&
                find.TestMatchCase.IsEnabled && find.TestWholeWord.IsEnabled && find.TestRegex.IsEnabled &&
                !find.TestOptionIndicatorVisible,
                "ShowFindAndReplaceControl captures all-false accepted options with enabled toggles: " + label);
        }

        async Task VerifyFencedProgrammaticOptionVsStaleToggleAsync(
            string label,
            string updatedQuery,
            Action applyProgrammaticOption,
            ToggleMenuFlyoutItem staleToggle,
            bool expectMatchCase,
            bool expectWholeWord,
            bool expectRegex)
        {
            await ResetAllFindOptionsAsync(label);
            Check(await editor.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll) &&
                editor.TestFindAllVisible && editor.TestCommandFindAllResults != null && editor.TestCommandSearchContext != null,
                "Find All seeds owned results before fenced programmatic option update: " + label);
            Check(staleToggle.IsEnabled && !staleToggle.IsChecked,
                "Retained toggle starts enabled and unchecked before core fence: " + label);

            var published = new List<SearchContext>();
            void OnQuery(object sender, SearchContext context) => published.Add(context);
            find.SearchQueryChanged += OnQuery;
            try
            {
                using (core.AcquireInputDisable())
                {
                    Check(!editor.CanExecuteSourceCommand && find.IsEnabled && staleToggle.IsEnabled,
                        "Core-only fence blocks owner commands while leaving sibling Find and retained toggle enabled: " + label);
                    applyProgrammaticOption();
                    await SetFindTextAsync(find, updatedQuery);
                    Check(published.Count == 1 &&
                        published[0].SearchText == updatedQuery &&
                        published[0].MatchCase == expectMatchCase &&
                        published[0].MatchWholeWord == expectWholeWord &&
                        published[0].UseRegex == expectRegex &&
                        !editor.TestFindAllVisible && editor.TestCommandFindAllResults == null && editor.TestCommandSearchContext == null &&
                        find.TestOptionIndicatorVisible && staleToggle.IsEnabled,
                        "Fenced programmatic option+text change unconditionally publishes accepted SearchContext and invalidates Find All: " + label);

                    var clicks = 0;
                    RoutedEventHandler observedClick = (_, _) => ++clicks;
                    staleToggle.Click += observedClick;
                    try
                    {
                        ActivateMenuItem(staleToggle, log, "fenced stale toggle after " + label);
                        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    }
                    finally { staleToggle.Click -= observedClick; }

                    Check(clicks == 1 && published.Count == 1 &&
                        find.TestMatchCase.IsChecked == expectMatchCase &&
                        find.TestWholeWord.IsChecked == expectWholeWord &&
                        find.TestRegex.IsChecked == expectRegex &&
                        find.TestOptionIndicatorVisible &&
                        !find.TestMatchCase.IsEnabled && !find.TestWholeWord.IsEnabled && !find.TestRegex.IsEnabled,
                        "Rejected stale UIA toggle restores only its accepted state, preserves programmatic option config, and publishes zero extra query events: " + label);
                }
            }
            finally { find.SearchQueryChanged -= OnQuery; }

            editor.ShowFindAndReplaceControl(false);
            find.TestClosureRefreshOptionFlyout();
            Check(find.TestMatchCase.IsChecked == expectMatchCase &&
                find.TestWholeWord.IsChecked == expectWholeWord &&
                find.TestRegex.IsChecked == expectRegex &&
                find.TestMatchCase.IsEnabled &&
                find.TestWholeWord.IsEnabled == !expectRegex &&
                find.TestRegex.IsEnabled == !expectWholeWord &&
                find.TestOptionIndicatorVisible,
                "Fence release and actual reopen preserve accepted programmatic option flags, indicator, and mutual-exclusion enablement: " + label);
        }

        await VerifyFencedProgrammaticOptionVsStaleToggleAsync(
            "programmatic-MatchCase-vs-stale-WholeWord",
            "programmatic-match-case",
            () => find.TestMatchCase.IsChecked = true,
            find.TestWholeWord,
            expectMatchCase: true,
            expectWholeWord: false,
            expectRegex: false);

        await VerifyFencedProgrammaticOptionVsStaleToggleAsync(
            "programmatic-UseRegex-vs-stale-WholeWord",
            "programmatic-regex",
            () => find.TestRegex.IsChecked = true,
            find.TestWholeWord,
            expectMatchCase: false,
            expectWholeWord: false,
            expectRegex: true);

        await VerifyFencedProgrammaticOptionVsStaleToggleAsync(
            "programmatic-WholeWord-vs-stale-UseRegex",
            "programmatic-whole-word",
            () => find.TestWholeWord.IsChecked = true,
            find.TestRegex,
            expectMatchCase: false,
            expectWholeWord: true,
            expectRegex: false);

        await VerifyFencedProgrammaticOptionVsStaleToggleAsync(
            "programmatic-MatchCase-vs-stale-MatchCase",
            "programmatic-match-case-self",
            () => find.TestMatchCase.IsChecked = true,
            find.TestMatchCase,
            expectMatchCase: true,
            expectWholeWord: false,
            expectRegex: false);

        await ResetAllFindOptionsAsync("post-programmatic-option-cleanup");

        // 4c. Automatic Find option + Find All projection recovery after fence/hide/Diff/disable release
        //     WITHOUT calling ShowFindAndReplaceControl or TestClosureRefreshOptionFlyout.
        Check(find.TestClosureFindAllAccelerator != null &&
            find.TestMatchCase.KeyboardAccelerators.OfType<KeyboardAccelerator>().Any(a => a.Key == VirtualKey.C && a.Modifiers == VirtualKeyModifiers.Menu) &&
            find.TestWholeWord.KeyboardAccelerators.OfType<KeyboardAccelerator>().Any(a => a.Key == VirtualKey.W && a.Modifiers == VirtualKeyModifiers.Menu) &&
            find.TestRegex.KeyboardAccelerators.OfType<KeyboardAccelerator>().Any(a => a.Key == VirtualKey.E && a.Modifiers == VirtualKeyModifiers.Menu),
            "Find panel exposes real Ctrl+Enter, Alt+C, Alt+W, and Alt+E keyboard accelerators.");

        async Task VerifyAutoFindOptionRecoveryAsync(
            string label,
            Func<Task> runFenceRejectAndReleaseAsync,
            bool expectWholeWordEnabled = true,
            bool expectRegexEnabled = true,
            bool toggleMatchCaseAfter = true)
        {
            Check(editor.TestFindNotification.IsOpen && find.TestFindInput.Text == "needle" &&
                find.TestMatchCase.IsEnabled &&
                find.TestWholeWord.IsEnabled == expectWholeWordEnabled &&
                find.TestRegex.IsEnabled == expectRegexEnabled &&
                find.TestClosureFindAllButton.IsEnabled,
                "Find options and Find All start enabled before " + label);

            await runFenceRejectAndReleaseAsync();

            // Do NOT call ShowFindAndReplaceControl or TestClosureRefreshOptionFlyout here.
            await UntilAsync(() => editor.CanExecuteSourceCommand &&
                find.TestMatchCase.IsEnabled &&
                find.TestWholeWord.IsEnabled == expectWholeWordEnabled &&
                find.TestRegex.IsEnabled == expectRegexEnabled &&
                find.TestClosureFindAllButton.IsEnabled,
                "Find options and Find All recover automatically without reopening Find or flyout: " + label);

            var beforeFindAllVersion = editor.TestCommandSearchVersion;
            find.TestClosureInvokeFindAllAccelerator();
            await UntilAsync(() => editor.TestCommandSearchVersion > beforeFindAllVersion &&
                editor.TestFindAllVisible && !editor.TestCommandFindAllRunning &&
                editor.TestCommandFindAllResults != null,
                "Recovered Ctrl+Enter accelerator executes Find All after " + label);

            if (toggleMatchCaseAfter)
            {
                var wasChecked = find.TestMatchCase.IsChecked;
                ActivateMenuItem(find.TestMatchCase, log, "recovered MatchCase toggle after " + label);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(find.TestMatchCase.IsChecked != wasChecked && !editor.TestFindAllVisible,
                    "Recovered MatchCase option command executes and invalidates prior Find All after " + label);
                ActivateMenuItem(find.TestMatchCase, log, "restore MatchCase toggle after " + label);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(find.TestMatchCase.IsChecked == wasChecked,
                    "Restoring MatchCase returns to baseline after " + label);
            }
        }

        void AssertAllOptionsDisabledAndAcceleratorBlocked(string label)
        {
            Check(!find.TestMatchCase.IsEnabled && !find.TestWholeWord.IsEnabled &&
                !find.TestRegex.IsEnabled && !find.TestClosureFindAllButton.IsEnabled,
                "Option toggles and Find All are projected disabled while unadmitted: " + label);
            var blockedVersion = editor.TestCommandSearchVersion;
            find.TestClosureInvokeFindAllAccelerator();
            Check(editor.TestCommandSearchVersion == blockedVersion,
                "Ctrl+Enter accelerator is rejected while Find All is disabled/unadmitted: " + label);
        }

        // 4c-1: Core-only private input fence with stale UIA toggle rejection, then release without reopen.
        await VerifyAutoFindOptionRecoveryAsync("core-private-fence", async () =>
        {
            using (core.AcquireInputDisable())
            {
                Check(!editor.CanExecuteSourceCommand && find.TestMatchCase.IsEnabled,
                    "Core fence leaves retained MatchCase enabled before stale toggle.");
                ActivateMenuItem(find.TestMatchCase, log, "core-fenced stale toggle for auto-recovery");
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                AssertAllOptionsDisabledAndAcceleratorBlocked("core-private-fence");
            }
        });

        // 4c-2: Outer private input fence (InputGate) with flyout projection under fence, then release without reopen.
        await VerifyAutoFindOptionRecoveryAsync("outer-private-fence", async () =>
        {
            using (editor.TestAcquireInputDisable())
            {
                Check(!editor.CanExecuteSourceCommand, "Outer private fence blocks source admission.");
                find.TestClosureRefreshOptionFlyout();
                AssertAllOptionsDisabledAndAcceleratorBlocked("outer-private-fence");
            }
            await Task.CompletedTask;
        });

        // 4c-3: Public TextEditor.IsEnabled = false -> true with flyout projection while disabled, then re-enable without reopen.
        await VerifyAutoFindOptionRecoveryAsync("public-editor-disable", async () =>
        {
            editor.IsEnabled = false;
            try
            {
                Check(!editor.CanExecuteSourceCommand, "Public editor disable blocks source admission.");
                find.TestClosureRefreshOptionFlyout();
                AssertAllOptionsDisabledAndAcceleratorBlocked("public-editor-disable");
            }
            finally { editor.IsEnabled = true; }
            await Task.CompletedTask;
        });

        // 4c-4: Cached Markdown tab hide & return with stale UIA toggle under hide, then switch back without reopen.
        await VerifyAutoFindOptionRecoveryAsync("cached-markdown-hide", async () =>
        {
            host.Core.SwitchTo(otherTab);
            await UntilAsync(() => !editor.CanExecuteSourceCommand && editor.IsLoaded && other.IsLoaded,
                "Real tab switch hides cached Markdown tab before stale option toggle.");
            try
            {
                ActivateMenuItem(find.TestMatchCase, log, "cached-hidden stale toggle for auto-recovery");
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                AssertAllOptionsDisabledAndAcceleratorBlocked("cached-markdown-hide");
            }
            finally
            {
                host.Core.SwitchTo(editorTab);
                await UntilAsync(() => editor.IsLoaded && editor.CanExecuteSourceCommand,
                    "Switching back restores cached Markdown tab without calling ShowFindAndReplaceControl.");
            }
        });

        // 4c-5: Diff preview open & close round-trip with UseRegex enabled (proving mutual exclusion also recovers without reopen).
        ActivateMenuItem(find.TestRegex, log, "enable UseRegex before Diff round-trip recovery");
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(find.TestRegex.IsChecked && find.TestRegex.IsEnabled && !find.TestWholeWord.IsEnabled,
            "UseRegex starts checked with MatchWholeWord mutually excluded before Diff round-trip.");
        try
        {
            native.SetSel(native.Length, native.Length);
            editor.TypeText("\rDiff option recovery edit");
            Check(core.IsDocumentModified, "Real edit prepares modified source for Diff round-trip.");
            await VerifyAutoFindOptionRecoveryAsync("diff-round-trip", async () =>
            {
                await editor.OpenSideBySideDiffViewerAsync();
                try
                {
                    Check(editor.Mode == TextEditorMode.DiffPreview && !editor.CanExecuteSourceCommand &&
                        editor.TestFindNotification.IsOpen,
                        "Published Diff keeps Find open while revoking source admission.");
                    find.TestClosureRefreshOptionFlyout();
                    AssertAllOptionsDisabledAndAcceleratorBlocked("diff-round-trip");
                }
                finally { editor.CloseSideBySideDiffViewer(); }
            }, expectWholeWordEnabled: false, expectRegexEnabled: true);
        }
        finally
        {
            editor.CloseSideBySideDiffViewer();
            if (core.IsDocumentModified) core.Undo();
            if (find.TestRegex.IsChecked)
            {
                ActivateMenuItem(find.TestRegex, log, "disable UseRegex after Diff round-trip recovery");
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            }
        }
        Check(editor.GetText() == Source && !editor.IsModified && !find.TestRegex.IsChecked &&
            find.TestWholeWord.IsEnabled && find.TestRegex.IsEnabled,
            "Diff round-trip cleanup restores exact unmodified source and unlocked WholeWord/Regex options.");

        // 4c-6: Empty query preserves disabled FindAllButton across automatic fence recovery.
        await SetFindTextAsync(find, string.Empty);
        Check(!find.TestClosureFindAllButton.IsEnabled, "Empty query disables FindAllButton before fence.");
        using (core.AcquireInputDisable())
        {
            find.TestClosureRefreshOptionFlyout();
            AssertAllOptionsDisabledAndAcceleratorBlocked("empty-query-fence");
        }
        await UntilAsync(() => editor.CanExecuteSourceCommand &&
            find.TestMatchCase.IsEnabled && find.TestWholeWord.IsEnabled && find.TestRegex.IsEnabled,
            "Option toggles recover automatically for empty query after fence release.");
        Check(!find.TestClosureFindAllButton.IsEnabled,
            "Empty query keeps FindAllButton disabled after automatic projection recovery.");
        {
            var emptyVersion = editor.TestCommandSearchVersion;
            find.TestClosureInvokeFindAllAccelerator();
            Check(editor.TestCommandSearchVersion == emptyVersion && !editor.TestFindAllVisible,
                "Ctrl+Enter stays disabled for an empty query after automatic projection recovery.");
        }
        await SetFindTextAsync(find, "needle");
        Check(find.TestClosureFindAllButton.IsEnabled, "Non-empty query re-enables FindAllButton.");

        // 4c-7: Read-only source retains automatic option + Find All recovery across fence release.
        native.ReadOnly = true;
        try
        {
            await VerifyAutoFindOptionRecoveryAsync("readonly-core-fence", async () =>
            {
                using (core.AcquireInputDisable())
                {
                    ActivateMenuItem(find.TestMatchCase, log, "readonly core-fenced stale toggle for auto-recovery");
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    AssertAllOptionsDisabledAndAcceleratorBlocked("readonly-core-fence");
                }
            });
        }
        finally { native.ReadOnly = false; }

        // 4c-8: Loaded standalone FindAndReplaceControl IsEnabled = false -> true delivers actual IsEnabledChanged edges
        //       and recovers options and FindAll automatically without reopening the flyout.
        var standaloneRoot = host.Page.Content as Panel;
        Check(standaloneRoot != null,
            "Feature host page exposes a visual Panel root for loaded standalone FindAndReplaceControl checks.");
        var standaloneHost = new StackPanel
        {
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        if (standaloneRoot is Grid standaloneGrid)
        {
            Grid.SetRowSpan(standaloneHost, Math.Max(1, standaloneGrid.RowDefinitions.Count));
        }
        Canvas.SetZIndex(standaloneHost, 1000);
        var standaloneFind = new FindAndReplaceControl();
        var standaloneFalseEdges = 0;
        var standaloneTrueEdges = 0;
        var standaloneOtherEdges = 0;
        var standaloneSubmitted = 0;
        var standaloneQueryChanges = 0;
        void OnStandaloneEnabledChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is false) ++standaloneFalseEdges;
            else if (args.NewValue is true) ++standaloneTrueEdges;
            else ++standaloneOtherEdges;
        }
        void OnStandaloneSubmitted(object sender, FindAndReplaceEventArgs args) => ++standaloneSubmitted;
        void OnStandaloneQueryChanged(object sender, SearchContext context) => ++standaloneQueryChanges;
        string DescribeStandaloneState(string phase) =>
            $"phase={phase}, hostLoaded={standaloneHost.IsLoaded}, loaded={standaloneFind.IsLoaded}, " +
            $"enabled={standaloneFind.IsEnabled}, pageEnabled={host.Page.IsEnabled}, " +
            $"text=[{standaloneFind.TestFindInput.Text}], " +
            $"matchCase={standaloneFind.TestMatchCase.IsEnabled}/{standaloneFind.TestMatchCase.IsChecked}, " +
            $"wholeWord={standaloneFind.TestWholeWord.IsEnabled}/{standaloneFind.TestWholeWord.IsChecked}, " +
            $"regex={standaloneFind.TestRegex.IsEnabled}/{standaloneFind.TestRegex.IsChecked}, " +
            $"findAll={standaloneFind.TestClosureFindAllButton.IsEnabled}, " +
            $"indicator={standaloneFind.TestOptionIndicatorVisible}, " +
            $"edges(F/T/O)={standaloneFalseEdges}/{standaloneTrueEdges}/{standaloneOtherEdges}, " +
            $"submitted={standaloneSubmitted}, queryEvents={standaloneQueryChanges}";
        void CheckStandalone(bool condition, string message, string phase) =>
            Check(condition, condition ? message : $"{message} ({DescribeStandaloneState(phase)})");
        async Task WaitStandaloneAsync(Func<bool> condition, string message, string phase)
        {
            try { await UntilAsync(condition, message, (int)Deadline.TotalMilliseconds); }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"{message} ({DescribeStandaloneState(phase)})", error);
            }
        }
        try
        {
            standaloneFind.IsEnabledChanged += OnStandaloneEnabledChanged;
            standaloneFind.OnFindAndReplaceButtonClicked += OnStandaloneSubmitted;
            standaloneFind.SearchQueryChanged += OnStandaloneQueryChanged;
            standaloneHost.Children.Add(standaloneFind);
            standaloneRoot.Children.Add(standaloneHost);
            host.Page.UpdateLayout();
            await WaitStandaloneAsync(() => standaloneHost.IsLoaded && standaloneFind.IsLoaded && standaloneFind.IsEnabled,
                "Standalone FindAndReplaceControl loads in a live visual host.",
                "load-wait");

            await SetFindTextAsync(standaloneFind, "needle");
            standaloneFind.Focus("needle", FindAndReplaceMode.FindOnly);
            CheckStandalone(standaloneFind.IsLoaded && standaloneFind.IsEnabled &&
                standaloneFind.TestFindInput.Text == "needle" &&
                standaloneFind.TestMatchCase.IsEnabled && standaloneFind.TestWholeWord.IsEnabled &&
                standaloneFind.TestRegex.IsEnabled && standaloneFind.TestClosureFindAllButton.IsEnabled,
                "Standalone FindAndReplaceControl starts with enabled options and FindAllButton.",
                "initial-loaded");

            var falseBefore = standaloneFalseEdges;
            standaloneFind.IsEnabled = false;
            await WaitStandaloneAsync(() => !standaloneFind.IsEnabled && standaloneFalseEdges > falseBefore,
                "Disabling loaded standalone FindAndReplaceControl delivers actual IsEnabledChanged(false).",
                "disable-edge");

            standaloneFind.TestClosureRefreshOptionFlyout();
            CheckStandalone(!standaloneFind.IsEnabled &&
                !standaloneFind.TestMatchCase.IsEnabled && !standaloneFind.TestWholeWord.IsEnabled &&
                !standaloneFind.TestRegex.IsEnabled && !standaloneFind.TestClosureFindAllButton.IsEnabled,
                "Disabled standalone FindAndReplaceControl projects disabled options and FindAllButton.",
                "disabled-projected");
            standaloneFind.TestClosureInvokeFindAllAccelerator();
            CheckStandalone(standaloneSubmitted == 0,
                "Disabled standalone FindAndReplaceControl rejects Ctrl+Enter Find All accelerator.",
                "disabled-accelerator");

            var trueBefore = standaloneTrueEdges;
            standaloneFind.IsEnabled = true;
            await WaitStandaloneAsync(() => standaloneFind.IsEnabled &&
                standaloneTrueEdges > trueBefore &&
                standaloneFind.TestMatchCase.IsEnabled && standaloneFind.TestWholeWord.IsEnabled &&
                standaloneFind.TestRegex.IsEnabled && standaloneFind.TestClosureFindAllButton.IsEnabled,
                "Re-enabling standalone FindAndReplaceControl automatically recovers options and FindAllButton without reopening flyout.",
                "reenable-recovery");

            standaloneFind.TestClosureInvokeFindAllAccelerator();
            CheckStandalone(standaloneSubmitted == 1,
                "Recovered standalone FindAndReplaceControl admits Ctrl+Enter Find All accelerator without reopening flyout.",
                "recovered-accelerator");

            var queryBeforeToggle = standaloneQueryChanges;
            ActivateMenuItem(standaloneFind.TestMatchCase, log, "recovered standalone MatchCase toggle");
            await host.Page.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            CheckStandalone(standaloneFind.TestMatchCase.IsChecked && standaloneFind.TestOptionIndicatorVisible &&
                standaloneQueryChanges == queryBeforeToggle + 1,
                "Recovered standalone FindAndReplaceControl admits MatchCase option toggle without reopening flyout.",
                "recovered-option-toggle");
        }
        finally
        {
            standaloneFind.IsEnabledChanged -= OnStandaloneEnabledChanged;
            standaloneFind.OnFindAndReplaceButtonClicked -= OnStandaloneSubmitted;
            standaloneFind.SearchQueryChanged -= OnStandaloneQueryChanged;
            standaloneRoot.Children.Remove(standaloneHost);
            standaloneFind.Dispose();
            await host.Page.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        }

        // 5. Real UIA click on enabled GoTo DismissButton under core fence + live Dismiss / read-only Find / internal Hide controls.
        editor.ShowGoToControl();
        var go = editor.TestGoToControl;
        await UntilAsync(() => go.IsLoaded && editor.TestGoToNotification.IsOpen, "Go To panel opens for Dismiss adapter check.");
        using (core.AcquireInputDisable())
        {
            Check(!editor.CanExecuteSourceCommand && go.IsEnabled && go.TestClosureDismissButton.IsEnabled,
                "Core-only input fence leaves sibling Go To DismissButton enabled.");
            var clicks = 0;
            RoutedEventHandler observedClick = (_, _) => ++clicks;
            go.TestClosureDismissButton.Click += observedClick;
            try
            {
                FeatureUI.Invoke(go.TestClosureDismissButton);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            }
            finally { go.TestClosureDismissButton.Click -= observedClick; }
            Check(clicks == 1 && editor.TestGoToNotification.IsOpen,
                "Real UIA click on enabled Go To DismissButton delivers Click and is rejected under a core-only input fence.");
        }
        FeatureUI.Invoke(go.TestClosureDismissButton);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(!editor.TestGoToNotification.IsOpen,
            "Admitted live UIA click on Go To DismissButton dismisses the panel after fence release.");

        native.ReadOnly = true;
        try
        {
            editor.ShowFindAndReplaceControl(false);
            Check(editor.TestFindNotification.IsOpen && await editor.TestSourceFindAsync(new SearchContext("needle")),
                "Read-only source retains positive Find admission.");
        }
        finally { native.ReadOnly = false; }
        FeatureUI.Invoke(find.TestClosureDismissButton);
        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        Check(!editor.TestFindNotification.IsOpen,
            "Admitted live UIA click on Find DismissButton dismisses the panel.");

        editor.ShowFindAndReplaceControl(false);
        using (core.AcquireInputDisable()) editor.HideFindAndReplaceControl();
        Check(!editor.TestFindNotification.IsOpen,
            "Explicit internal HideFindAndReplaceControl remains available under a core fence.");
        log.AppendLine("OBS: FindAndGoToUserAdapters verified real UIA Dismiss under core fence, retained option toggle reconciliation under cached-hide/closing, fenced programmatic text and option/config updates vs stale rejected toggles (including Regex/WholeWord mutual exclusion and same-option rejection), and live/read-only/internal controls.");
    }

    private static async Task DiffPaneRetainedMenuAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "closure-diff-menu.txt", Encoding.UTF8.GetBytes(Source));
        var core = editor.TestNativeCore;
        const string diffEdit = "\rDiff menu edit";
        core.TestFeatureNative.AppendText(Encoding.UTF8.GetByteCount(diffEdit), diffEdit);
        Check(core.IsDocumentModified, "Modified source prepares a real Diff with changes.");
        await editor.OpenSideBySideDiffViewerAsync();
        Check(editor.Mode == TextEditorMode.DiffPreview, "Modified source publishes SideBySideDiffViewer.");
        var viewer = FeatureUI.Named<ContentPresenter>(editor, "DiffPresenter").Content as SideBySideDiffViewer;
        Check(viewer != null, "DiffPresenter hosts the live SideBySideDiffViewer.");
        var oldPane = FeatureUI.Named<TextEditorCore>(viewer, "OldEditor");
        var newPane = FeatureUI.Named<TextEditorCore>(viewer, "NewEditor");
        var oldNative = oldPane.TestFeatureNative;
        var newNative = newPane.TestFeatureNative;
        var oldFlyout = (MenuFlyout)oldPane.ContextFlyout;
        var newFlyout = (MenuFlyout)newPane.ContextFlyout;
        var oldCopy = (MenuFlyoutItem)oldFlyout.Items[0];
        var oldSelectAll = (MenuFlyoutItem)oldFlyout.Items[1];
        var newCopy = (MenuFlyoutItem)newFlyout.Items[0];
        var newSelectAll = (MenuFlyoutItem)newFlyout.Items[1];
        Check(oldCopy.IsEnabled && oldSelectAll.IsEnabled && newCopy.IsEnabled && newSelectAll.IsEnabled,
            "Retained Diff pane Copy and Select All flyout items start enabled while Diff is live.");

        // Explicit test-only pre-native observer counts Copy admission without mutating the ordinary Windows clipboard.
        // Adapter admission coverage only, not an OS clipboard test.
        var oldCopyAdmissions = 0;
        var newCopyAdmissions = 0;
        oldPane.TestBeforeCopyDiffSelection = () => { ++oldCopyAdmissions; return true; };
        newPane.TestBeforeCopyDiffSelection = () => { ++newCopyAdmissions; return true; };
        try
        {
            // 1. Positive read-only Diff pane Select All and Copy admission on both panes.
            foreach (var (pane, copyItem, selectAllItem, getAdmissions, label) in new (TextEditorCore, MenuFlyoutItem, MenuFlyoutItem, Func<int>, string)[]
            {
                (oldPane, oldCopy, oldSelectAll, () => oldCopyAdmissions, "OldEditor"),
                (newPane, newCopy, newSelectAll, () => newCopyAdmissions, "NewEditor")
            })
            {
                Check(editor.CanExecuteDiffCommand && !core.IsInputEnabled && pane.TestFeatureNative.ReadOnly && pane.CanSelect,
                    "Live Diff pane is read-only yet admits selection and copy while the hidden source stays fenced: " + label);
                pane.SetTextSelectionPosition(0, 0);
                ActivateMenuItem(selectAllItem, log, "admitted Diff SelectAll " + label);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(pane.HasSelection && pane.GetSelectedText() == pane.GetText(),
                    "Admitted read-only Diff Select All selects the full pane document: " + label);
                var beforeCopy = getAdmissions();
                ActivateMenuItem(copyItem, log, "admitted Diff Copy " + label);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(getAdmissions() == beforeCopy + 1,
                    "Admitted read-only Diff Copy reaches the pre-native Copy boundary exactly once (adapter admission coverage): " + label);
                pane.SetTextSelectionPosition(0, 1);
            }

            async Task InvokeRetainedDiffMenuItemsAsync(string phase)
            {
                var clicks = 0;
                RoutedEventHandler observedClick = (_, _) => ++clicks;
                MenuFlyoutItem[] items = [oldSelectAll, oldCopy, newSelectAll, newCopy];
                foreach (var item in items) item.Click += observedClick;
                try
                {
                    ActivateMenuItem(oldSelectAll, log, phase + " Old SelectAll");
                    ActivateMenuItem(oldCopy, log, phase + " Old Copy");
                    ActivateMenuItem(newSelectAll, log, phase + " New SelectAll");
                    ActivateMenuItem(newCopy, log, phase + " New Copy");
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                }
                finally { foreach (var item in items) item.Click -= observedClick; }
                Check(clicks == 4, "Every retained Diff menu item reaches its real Click handler during " + phase + ".");
            }

            async Task AssertDiffMenuAndPrimitivesRejectedAsync(string phase)
            {
                var oldSelRev = oldNative.SelectionRevision;
                var oldDocRev = oldNative.DocumentRevision;
                var newSelRev = newNative.SelectionRevision;
                var newDocRev = newNative.DocumentRevision;
                var oldCopyBefore = oldCopyAdmissions;
                var newCopyBefore = newCopyAdmissions;
                await InvokeRetainedDiffMenuItemsAsync(phase);
                oldPane.SelectDiffDocument();
                oldPane.CopyDiffSelection();
                newPane.SelectDiffDocument();
                newPane.CopyDiffSelection();
                Check(oldNative.SelectionRevision == oldSelRev && oldNative.DocumentRevision == oldDocRev &&
                    newNative.SelectionRevision == newSelRev && newNative.DocumentRevision == newDocRev &&
                    oldCopyAdmissions == oldCopyBefore && newCopyAdmissions == newCopyBefore,
                    "Retained Diff Copy/Select All and direct Diff primitives are rejected during " + phase + ".");
            }

            string DescribeDiffGates(string phase) =>
                $"phase={phase}, viewerLoaded={viewer.IsLoaded}, paneLoaded={oldPane.IsLoaded}/{newPane.IsLoaded}, " +
                $"inputGate={editor.TestInputGate.IsEnabled}, viewerEnabled={viewer.IsEnabled}, " +
                $"paneEnabled={oldPane.IsEnabled}/{newPane.IsEnabled}, paneGate={oldPane.TestInputGate.IsEnabled}/{newPane.TestInputGate.IsEnabled}, " +
                $"canExecuteDiff={editor.CanExecuteDiffCommand}, canSelect={oldPane.CanSelect}/{newPane.CanSelect}";

            // 2a. Real outer window-move fence immediately after publication (before any layout wait) blocks retained UIA Invoke synchronously.
            await editor.WithWindowMoveAsync(async (_, _) =>
            {
                log.AppendLine("OBS: DiffWindowMove " + DescribeDiffGates("immediate-post-publish"));
                Check(!editor.CanExecuteDiffCommand && !oldPane.CanSelect && !newPane.CanSelect,
                    "Outer WithWindowMoveAsync synchronously fences outer Diff logical admission and both Diff panes: " +
                    DescribeDiffGates("immediate-post-publish"));
                await AssertDiffMenuAndPrimitivesRejectedAsync("move-fenced Diff");
            }, CancellationToken.None);

            Check(editor.CanExecuteDiffCommand && !core.IsInputEnabled && oldPane.CanSelect && newPane.CanSelect,
                "Releasing WithWindowMoveAsync restores live Diff admission while preserving the hidden source fence.");

            // 2b. Repeat real outer window-move fence after DiffPresenter visually loads SideBySideDiffViewer.
            await UntilAsync(() => viewer.IsLoaded && oldPane.IsLoaded && newPane.IsLoaded,
                "Published SideBySideDiffViewer loads into DiffPresenter.");
            await editor.WithWindowMoveAsync(async (_, _) =>
            {
                log.AppendLine("OBS: DiffWindowMove " + DescribeDiffGates("after-visual-load"));
                Check(!editor.CanExecuteDiffCommand && !oldPane.CanSelect && !newPane.CanSelect,
                    "Outer WithWindowMoveAsync fences loaded Diff logical admission and both Diff panes: " +
                    DescribeDiffGates("after-visual-load"));
                await AssertDiffMenuAndPrimitivesRejectedAsync("loaded-move-fenced Diff");
            }, CancellationToken.None);

            // 2c. Cached-hidden Diff tab keeps XAML IsEnabled=true yet synchronously rejects retained menu items and enabled toolbar adapters.
            var closeButton = FeatureUI.Named<Button>(viewer, "CloseButton");
            var whitespaceToggle = FeatureUI.Named<CheckBox>(viewer, "WhitespaceToggle");
            editor.SetCachedPresentationVisible(false);
            try
            {
                Check(!editor.CanExecuteDiffCommand && !oldPane.CanSelect && !newPane.CanSelect &&
                    viewer.IsEnabled && closeButton.IsEnabled && whitespaceToggle.IsEnabled,
                    "Cached-hidden Diff owner fences logical admission even while XAML controls remain enabled: " +
                    DescribeDiffGates("cached-hidden"));
                await AssertDiffMenuAndPrimitivesRejectedAsync("cached-hidden Diff");

                var closeClicks = 0;
                RoutedEventHandler observedClose = (_, _) => ++closeClicks;
                closeButton.Click += observedClose;
                try
                {
                    FeatureUI.Invoke(closeButton);
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                }
                finally { closeButton.Click -= observedClose; }
                Check(closeClicks == 1 && editor.Mode == TextEditorMode.DiffPreview,
                    "Real UIA click on enabled Diff CloseButton is rejected while the Diff tab is cached-hidden.");

                var expectedWhitespaceChecked = whitespaceToggle.IsChecked;
                var expectedOldWs = oldNative.ViewWS;
                var expectedNewWs = newNative.ViewWS;
                var togglePeer = FrameworkElementAutomationPeer.CreatePeerForElement(whitespaceToggle)
                    ?? new CheckBoxAutomationPeer(whitespaceToggle);
                var toggleProvider = togglePeer.GetPattern(PatternInterface.Toggle) as IToggleProvider;
                Check(toggleProvider != null, "Diff WhitespaceToggle exposes UIA Toggle.");
                toggleProvider.Toggle();
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(whitespaceToggle.IsChecked == expectedWhitespaceChecked &&
                    oldNative.ViewWS == expectedOldWs && newNative.ViewWS == expectedNewWs,
                    "Real UIA Toggle on enabled Diff WhitespaceToggle is rejected and reconciled while cached-hidden.");
            }
            finally { editor.SetCachedPresentationVisible(true); }
            Check(editor.CanExecuteDiffCommand && !core.IsInputEnabled && oldPane.CanSelect && newPane.CanSelect,
                "Restoring cached Diff tab visibility re-admits live Diff while keeping the hidden source fenced.");

            // 3. Pane-level private core input fence blocks retained UIA Invoke even while outer viewer stays enabled.
            using (oldPane.AcquireInputDisable())
            using (newPane.AcquireInputDisable())
            {
                Check(editor.CanExecuteDiffCommand && !oldPane.CanSelect && !newPane.CanSelect,
                    "Pane-level private input disable fences Diff CanSelect.");
                await AssertDiffMenuAndPrimitivesRejectedAsync("private-fenced Diff");
            }

            // 4. Managed disposal boundary (CloseSideBySideDiffViewer) blocks retained UIA Invoke without exception.
            editor.CloseSideBySideDiffViewer();
            Check(editor.Mode == TextEditorMode.Editing && !editor.CanExecuteDiffCommand && !oldPane.CanSelect && !newPane.CanSelect,
                "Closing Diff retires both Diff panes.");
            {
                var oldCopyBefore = oldCopyAdmissions;
                var newCopyBefore = newCopyAdmissions;
                await InvokeRetainedDiffMenuItemsAsync("disposed Diff");
                Check(oldCopyAdmissions == oldCopyBefore && newCopyAdmissions == newCopyBefore,
                    "Retained Diff Copy/Select All stop before native access after managed disposal.");
            }

            // 5. Native finalization boundary blocks retained UIA Invoke without RO_E_CLOSED or native access.
            oldNative.PrivateLexerCall(0x4e50000b, 0);
            newNative.PrivateLexerCall(0x4e50000b, 0);
            Check(oldNative.PrivateLexerCall(0x4e50000b, 5) == 1 && newNative.PrivateLexerCall(0x4e50000b, 5) == 1,
                "Both retired Diff native editors reached native finalization.");
            {
                var oldCopyBefore = oldCopyAdmissions;
                var newCopyBefore = newCopyAdmissions;
                await InvokeRetainedDiffMenuItemsAsync("finalized Diff");
                Check(oldCopyAdmissions == oldCopyBefore && newCopyAdmissions == newCopyBefore,
                    "Retained Diff Copy/Select All stop before finalized native access without RO_E_CLOSED.");
            }

            // 6. Standalone SideBySideDiffViewer (no owning TextEditor) retains live read-only Copy/SelectAll and enforces its own IsEnabled fence.
            using (var standaloneBaseline = await DocumentBaseline.FromTextAsync("standalone old\r", Guid.NewGuid()))
            using (var standaloneSource = new TextEditorCore())
            using (var standaloneViewer = new SideBySideDiffViewer())
            {
                standaloneSource.SetText("standalone new\r");
                Check(await standaloneViewer.PrepareAsync(standaloneBaseline, standaloneSource,
                    Notepads.Features.Documents.FileTypes.DocumentLanguages.PlainText, "standalone.txt", CancellationToken.None) &&
                    standaloneViewer.HasChanges,
                    "Standalone SideBySideDiffViewer prepares changes without an owning TextEditor.");
                var standaloneOld = FeatureUI.Named<TextEditorCore>(standaloneViewer, "OldEditor");
                var standaloneNew = FeatureUI.Named<TextEditorCore>(standaloneViewer, "NewEditor");
                var standaloneOldFlyout = (MenuFlyout)standaloneOld.ContextFlyout;
                var standaloneNewFlyout = (MenuFlyout)standaloneNew.ContextFlyout;
                var standaloneOldCopy = (MenuFlyoutItem)standaloneOldFlyout.Items[0];
                var standaloneOldSelectAll = (MenuFlyoutItem)standaloneOldFlyout.Items[1];
                var standaloneNewCopy = (MenuFlyoutItem)standaloneNewFlyout.Items[0];
                var standaloneNewSelectAll = (MenuFlyoutItem)standaloneNewFlyout.Items[1];
                var standaloneOldCopies = 0;
                var standaloneNewCopies = 0;
                standaloneOld.TestBeforeCopyDiffSelection = () => { ++standaloneOldCopies; return true; };
                standaloneNew.TestBeforeCopyDiffSelection = () => { ++standaloneNewCopies; return true; };
                try
                {
                    Check(standaloneOld.CanSelect && standaloneNew.CanSelect,
                        "Standalone SideBySideDiffViewer admits both read-only panes without an outer TextEditor owner.");
                    standaloneOld.SetTextSelectionPosition(0, 0);
                    ActivateMenuItem(standaloneOldSelectAll, log, "standalone Diff SelectAll OldEditor");
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(standaloneOld.HasSelection && standaloneOld.GetSelectedText() == standaloneOld.GetText(),
                        "Standalone Diff viewer admits read-only Select All on OldEditor.");
                    ActivateMenuItem(standaloneOldCopy, log, "standalone Diff Copy OldEditor");
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(standaloneOldCopies == 1,
                        "Standalone Diff viewer admits read-only Copy on OldEditor.");

                    standaloneViewer.IsEnabled = false;
                    Check(!standaloneOld.CanSelect && !standaloneNew.CanSelect,
                        "Disabling standalone SideBySideDiffViewer synchronously fences both panes even while unattached.");
                    var standaloneOldNative = standaloneOld.TestFeatureNative;
                    var standaloneNewNative = standaloneNew.TestFeatureNative;
                    standaloneOld.SetTextSelectionPosition(0, 1);
                    standaloneNew.SetTextSelectionPosition(0, 1);
                    var sOldSelRev = standaloneOldNative.SelectionRevision;
                    var sOldDocRev = standaloneOldNative.DocumentRevision;
                    var sNewSelRev = standaloneNewNative.SelectionRevision;
                    var sNewDocRev = standaloneNewNative.DocumentRevision;
                    var standaloneClicks = 0;
                    RoutedEventHandler observedStandaloneClick = (_, _) => ++standaloneClicks;
                    MenuFlyoutItem[] standaloneItems = [standaloneOldSelectAll, standaloneOldCopy, standaloneNewSelectAll, standaloneNewCopy];
                    foreach (var item in standaloneItems) item.Click += observedStandaloneClick;
                    try
                    {
                        ActivateMenuItem(standaloneOldSelectAll, log, "disabled standalone Old SelectAll");
                        ActivateMenuItem(standaloneOldCopy, log, "disabled standalone Old Copy");
                        ActivateMenuItem(standaloneNewSelectAll, log, "disabled standalone New SelectAll");
                        ActivateMenuItem(standaloneNewCopy, log, "disabled standalone New Copy");
                        await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    }
                    finally { foreach (var item in standaloneItems) item.Click -= observedStandaloneClick; }
                    Check(standaloneClicks == 4 &&
                        standaloneOldNative.SelectionRevision == sOldSelRev && standaloneOldNative.DocumentRevision == sOldDocRev &&
                        standaloneNewNative.SelectionRevision == sNewSelRev && standaloneNewNative.DocumentRevision == sNewDocRev &&
                        standaloneOldCopies == 1 && standaloneNewCopies == 0,
                        "Disabled standalone SideBySideDiffViewer delivers Click and rejects retained Copy/Select All.");
                }
                finally
                {
                    standaloneOld.TestBeforeCopyDiffSelection = null;
                    standaloneNew.TestBeforeCopyDiffSelection = null;
                }
            }
            log.AppendLine("OBS: DiffPaneRetainedMenuAdmission verified read-only positive Copy/SelectAll (Copy via pre-native adapter admission observer, not OS clipboard), synchronous pre-layout and post-load move-fence, cached-hidden menu and toolbar rejection, pane-fence, managed-disposal, native-finalization, and standalone viewer admission.");
        }
        finally
        {
            oldPane.TestBeforeCopyDiffSelection = null;
            newPane.TestBeforeCopyDiffSelection = null;
            editor.CloseSideBySideDiffViewer();
        }
    }

    private static async Task CachedClipboardAndOuterKeyAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        const string mdSource = "zulu needle\r  \u03A9 alpha  \rbeta needle";
        var mdEditor = await OpenAsync(host, "closure-clipboard-cached.md", Encoding.UTF8.GetBytes(mdSource));
        mdEditor.ShowHideContentPreview();
        await MarkdownFeatureTests.CurrentAsync(mdEditor);
        var otherEditor = await OpenAsync(host, "closure-clipboard-other.txt", Encoding.UTF8.GetBytes("other"));
        var mdTab = host.Core.GetTab(mdEditor);
        var otherTab = host.Core.GetTab(otherEditor);
        var mdCore = mdEditor.TestNativeCore;
        var mdNative = mdCore.TestFeatureNative;
        var originalSmartCopy = ApplicationPreferences.IsSmartCopyEnabled;
        try
        {
            host.Core.SwitchTo(mdTab);
            await UntilAsync(() => mdEditor.IsLoaded && mdCore.IsLoaded && mdEditor.CanExecuteSourceCommand,
                "Cached Markdown tab is loaded and admitted before clipboard/outer-key switch.", (int)Deadline.TotalMilliseconds);

            // Switch away via the real tab host: cached Markdown keeps XAML/core enabled while revoking logical source admission.
            host.Core.SwitchTo(otherTab);
            await UntilAsync(() => !mdEditor.CanExecuteSourceCommand && mdEditor.IsLoaded && otherEditor.IsLoaded,
                "Real tab switch hides the cached Markdown tab without unloading it.", (int)Deadline.TotalMilliseconds);
            Check(mdEditor.IsEnabled && mdEditor.TestInputGate.IsEnabled && mdCore.IsInputEnabled &&
                mdCore.CanSelect && mdCore.CanEdit && !mdEditor.CanExecuteOuterCommand && !mdEditor.CanExecuteSourceCommand,
                "Cached-hidden Markdown tab retains enabled XAML/core input while revoking CanExecuteOuterCommand and CanExecuteSourceCommand.");

            var outerKeys = 0;
            KeyEventHandler onOuterKeyDown = (_, _) => ++outerKeys;
            mdEditor.KeyDown += onOuterKeyDown;
            try
            {
                mdEditor.TestClosureForwardOuterKeyDown();
            }
            finally { mdEditor.KeyDown -= onOuterKeyDown; }
            Check(outerKeys == 0, "Cached-hidden outer KeyDown rejects without forwarding to KeyDown subscribers.");

            async Task AssertAllCopyCutRejectedAsync(TextEditor targetEditor, TextEditorCore targetCore, Editor targetNative,
                string phase, int selStart, int selEnd, bool smartCopy)
            {
                ApplicationPreferences.IsSmartCopyEnabled = smartCopy;
                targetCore.SetTextSelectionPosition(selStart, selEnd);
                var expectedText = targetEditor.GetText();
                var expectedModified = targetEditor.IsModified;
                foreach (var (name, invoke) in new (string Name, Action Invoke)[]
                {
                    ("Ctrl+C", () => Check(targetCore.TestHandleCoreCommand(VirtualKey.C, VirtualKeyModifiers.Control), "Ctrl+C reaches production command adapter.")),
                    ("Ctrl+Insert", () => Check(targetCore.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Control), "Ctrl+Insert reaches production command adapter.")),
                    ("Ctrl+X", () => Check(targetCore.TestHandleCoreCommand(VirtualKey.X, VirtualKeyModifiers.Control), "Ctrl+X reaches production command adapter.")),
                    ("Shift+Delete", () => Check(targetCore.TestHandleCoreCommand(VirtualKey.Delete, VirtualKeyModifiers.Shift), "Shift+Delete reaches production command adapter.")),
                    ("ITextEditor.Copy", () => ((ITextEditor)targetEditor).CopyTextToWindowsClipboard(null)),
                    ("TextEditor.Cut", () => targetEditor.CutSelectedTextToWindowsClipboard(null))
                })
                {
                    TestClipboard.Reset();
                    var sentinel = new DataPackage();
                    sentinel.SetText("rejected clipboard sentinel \u03A9");
                    TestClipboard.SetContent(sentinel);
                    var docRev = targetNative.DocumentRevision;
                    var selRev = targetNative.SelectionRevision;
                    invoke();
                    Check(await TestClipboard.GetContent().GetTextAsync() == "rejected clipboard sentinel \u03A9" &&
                        TestClipboard.LastOptions == null && TestClipboard.FlushCount == 0,
                        $"Rejected {name} preserves sentinel clipboard with zero FlushCount during {phase}.");
                    Check(targetEditor.GetText() == expectedText && targetEditor.IsModified == expectedModified &&
                        targetNative.DocumentRevision == docRev && targetNative.SelectionRevision == selRev,
                        $"Rejected {name} preserves text, modified flag, DocumentRevision and SelectionRevision during {phase}.");
                    Selection(targetEditor, selStart, selEnd, $"Rejected {name} preserves selection during {phase}");
                }
            }

            await AssertAllCopyCutRejectedAsync(mdEditor, mdCore, mdNative, "cached-hidden-smart-selection", 11, 23, smartCopy: true);
            await AssertAllCopyCutRejectedAsync(mdEditor, mdCore, mdNative, "cached-hidden-empty-line", 2, 2, smartCopy: false);

            // Switch back to the cached Markdown tab and verify source core-only public disable + positive controls.
            // Admitted outer KeyDown forwarding is verified on the unattached standalone TextEditor below because
            // NotepadsMainPage.OnTextEditorKeyDown dereferences e.Key when a hosted selected editor forwards KeyDown.
            host.Core.SwitchTo(mdTab);
            await UntilAsync(() => mdEditor.IsLoaded && mdCore.IsLoaded && mdEditor.CanExecuteOuterCommand && mdEditor.CanExecuteSourceCommand,
                "Switching back restores cached Markdown tab logical admission.", (int)Deadline.TotalMilliseconds);

            mdCore.IsEnabled = false;
            try
            {
                Check(mdEditor.IsEnabled && !mdCore.IsInputEnabled && !mdEditor.CanExecuteSourceCommand,
                    "Source core-only public disable revokes CanExecuteSourceCommand while outer editor stays enabled.");
                await AssertAllCopyCutRejectedAsync(mdEditor, mdCore, mdNative, "core-only-disabled", 11, 23, smartCopy: true);
            }
            finally { mdCore.IsEnabled = true; }
            Check(mdCore.IsInputEnabled && mdEditor.CanExecuteSourceCommand,
                "Re-enabling source core restores CanExecuteSourceCommand.");

            // Positive admitted Copy/Cut controls on the live tab (Smart Copy, Ctrl+Insert, Ctrl+X, Shift+Delete).
            ApplicationPreferences.IsSmartCopyEnabled = true;
            TestClipboard.Reset();
            mdCore.SetTextSelectionPosition(11, 23);
            Check(mdCore.TestHandleCoreCommand(VirtualKey.C, VirtualKeyModifiers.Control), "Admitted Ctrl+C reaches adapter.");
            Check(await TestClipboard.GetContent().GetTextAsync() == "  \u03A9 alpha" && TestClipboard.FlushCount == 1 &&
                mdEditor.GetText() == mdSource && !mdEditor.IsModified,
                "Admitted Smart Copy publishes trimmed text with FlushCount == 1 without modifying document.");
            Selection(mdEditor, 12, 21, "Admitted Smart Copy commits trimmed selection");

            ApplicationPreferences.IsSmartCopyEnabled = false;
            TestClipboard.Reset();
            mdCore.SetTextSelectionPosition(0, 4);
            Check(mdCore.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Control), "Admitted Ctrl+Insert reaches adapter.");
            Check(await TestClipboard.GetContent().GetTextAsync() == "zulu" && TestClipboard.FlushCount == 1,
                "Admitted Ctrl+Insert publishes selected text with FlushCount == 1.");

            foreach (var (key, modifiers, label) in new[]
            {
                (VirtualKey.X, VirtualKeyModifiers.Control, "Ctrl+X"),
                (VirtualKey.Delete, VirtualKeyModifiers.Shift, "Shift+Delete")
            })
            {
                TestClipboard.Reset();
                mdCore.SetTextSelectionPosition(24, 28);
                Check(mdCore.TestHandleCoreCommand(key, modifiers), "Admitted " + label + " reaches adapter.");
                Check(await TestClipboard.GetContent().GetTextAsync() == "beta" && TestClipboard.FlushCount == 1 &&
                    mdEditor.GetText() == "zulu needle\r  \u03A9 alpha  \r needle",
                    "Admitted " + label + " publishes and deletes selected text.");
                mdCore.Undo();
                Check(mdEditor.GetText() == mdSource && !mdEditor.IsModified,
                    "Undo restores document after admitted " + label + ".");
            }

            // Positive read-only Copy + negative read-only Cut.
            mdNative.ReadOnly = true;
            try
            {
                Check(mdEditor.CanExecuteSourceCommand && mdCore.CanSelect && !mdCore.CanEdit,
                    "Read-only live editor retains Copy admission while blocking Cut.");
                foreach (var (name, invoke) in new (string Name, Action Invoke)[]
                {
                    ("Ctrl+C", () => Check(mdCore.TestHandleCoreCommand(VirtualKey.C, VirtualKeyModifiers.Control), "Read-only Ctrl+C reaches adapter.")),
                    ("Ctrl+Insert", () => Check(mdCore.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Control), "Read-only Ctrl+Insert reaches adapter.")),
                    ("ITextEditor.Copy", () => ((ITextEditor)mdEditor).CopyTextToWindowsClipboard(null))
                })
                {
                    TestClipboard.Reset();
                    mdCore.SetTextSelectionPosition(0, 4);
                    invoke();
                    Check(await TestClipboard.GetContent().GetTextAsync() == "zulu" && TestClipboard.FlushCount == 1 &&
                        mdEditor.GetText() == mdSource,
                        "Read-only " + name + " retains positive Copy behavior.");
                }

                foreach (var (name, invoke) in new (string Name, Action Invoke)[]
                {
                    ("Ctrl+X", () => Check(mdCore.TestHandleCoreCommand(VirtualKey.X, VirtualKeyModifiers.Control), "Read-only Ctrl+X reaches adapter.")),
                    ("Shift+Delete", () => Check(mdCore.TestHandleCoreCommand(VirtualKey.Delete, VirtualKeyModifiers.Shift), "Read-only Shift+Delete reaches adapter.")),
                    ("TextEditor.Cut", () => mdEditor.CutSelectedTextToWindowsClipboard(null))
                })
                {
                    TestClipboard.Reset();
                    var sentinel = new DataPackage();
                    sentinel.SetText("readonly-cut sentinel");
                    TestClipboard.SetContent(sentinel);
                    mdCore.SetTextSelectionPosition(0, 4);
                    var docRev = mdNative.DocumentRevision;
                    var selRev = mdNative.SelectionRevision;
                    invoke();
                    Check(await TestClipboard.GetContent().GetTextAsync() == "readonly-cut sentinel" &&
                        TestClipboard.LastOptions == null && TestClipboard.FlushCount == 0 &&
                        mdNative.DocumentRevision == docRev && mdNative.SelectionRevision == selRev &&
                        mdEditor.GetText() == mdSource,
                        "Read-only " + name + " preserves sentinel clipboard, FlushCount == 0, text and revisions.");
                }
            }
            finally { mdNative.ReadOnly = false; }

            // Positive unattached Editing TextEditor API control (plus core-only disable on unattached instance).
            var standalone = new TextEditor
            {
                Id = Guid.NewGuid(),
                DocumentOwnerId = host.Core.DocumentOwnerId,
                FileNamePlaceholder = "unattached-clipboard.txt"
            };
            standalone.InitEmpty(Encoding.UTF8, Notepads.Features.Documents.Contracts.LineEnding.Lf);
            try
            {
                var standaloneCore = standalone.TestNativeCore;
                var standaloneNative = standaloneCore.TestFeatureNative;
                standaloneCore.SetText("unattached alpha\rbeta");
                Check(!standalone.IsLoaded && standalone.Mode == TextEditorMode.Editing &&
                    standalone.CanExecuteOuterCommand && standalone.CanExecuteSourceCommand,
                    "Unattached Editing TextEditor admits direct clipboard API calls and outer commands.");

                // Counterfactual positive + blocked outer KeyDown forwarding on a never-loaded standalone
                // TextEditor (no Workspace/Page KeyDown subscribers; does not claim routed Page dispatch).
                var standaloneOuterKeys = 0;
                KeyEventHandler onStandaloneOuterKey = (_, _) => ++standaloneOuterKeys;
                standalone.KeyDown += onStandaloneOuterKey;
                try
                {
                    standalone.TestClosureForwardOuterKeyDown();
                    Check(standaloneOuterKeys == 1,
                        "Admitted never-loaded standalone Editing TextEditor forwards outer KeyDown to subscribers.");

                    standalone.SetCachedPresentationVisible(false);
                    try
                    {
                        Check(!standalone.CanExecuteOuterCommand,
                            "Cached-hidden standalone Editing TextEditor revokes outer admission.");
                        standalone.TestClosureForwardOuterKeyDown();
                        Check(standaloneOuterKeys == 1,
                            "Cached-hidden standalone Editing TextEditor blocks outer KeyDown forwarding.");
                    }
                    finally { standalone.SetCachedPresentationVisible(true); }

                    using (standalone.TestAcquireInputDisable())
                    {
                        Check(!standalone.CanExecuteOuterCommand,
                            "Private outer fence on standalone Editing TextEditor revokes outer admission.");
                        standalone.TestClosureForwardOuterKeyDown();
                        Check(standaloneOuterKeys == 1,
                            "Private-fenced standalone Editing TextEditor blocks outer KeyDown forwarding.");
                    }

                    standalone.IsEnabled = false;
                    try
                    {
                        Check(!standalone.CanExecuteOuterCommand,
                            "Public disable on standalone Editing TextEditor revokes outer admission.");
                        standalone.TestClosureForwardOuterKeyDown();
                        Check(standaloneOuterKeys == 1,
                            "Public-disabled standalone Editing TextEditor blocks outer KeyDown forwarding.");
                    }
                    finally { standalone.IsEnabled = true; }

                    standalone.TestClosureForwardOuterKeyDown();
                    Check(standaloneOuterKeys == 2,
                        "Restoring standalone Editing outer admission resumes outer KeyDown forwarding.");
                }
                finally { standalone.KeyDown -= onStandaloneOuterKey; }

                TestClipboard.Reset();
                standaloneCore.SetTextSelectionPosition(0, 10);
                ((ITextEditor)standalone).CopyTextToWindowsClipboard(null);
                Check(await TestClipboard.GetContent().GetTextAsync() == "unattached" && TestClipboard.FlushCount == 1,
                    "Unattached Editing TextEditor Copy publishes selected text.");
                TestClipboard.Reset();
                standalone.CutSelectedTextToWindowsClipboard(null);
                Check(await TestClipboard.GetContent().GetTextAsync() == "unattached" && TestClipboard.FlushCount == 1 &&
                    standalone.GetText() == " alpha\rbeta",
                    "Unattached Editing TextEditor Cut publishes and removes selected text.");
                TestClipboard.Reset();
                standaloneCore.SetTextSelectionPosition(1, 1);
                ((ITextEditor)standalone).CopyTextToWindowsClipboard(null);
                Check(await TestClipboard.GetContent().GetTextAsync() == " alpha\n" && TestClipboard.FlushCount == 1,
                    "Unattached Editing TextEditor empty-selection Copy publishes current line with document EOL.");
                Selection(standalone, 1, 1, "Unattached empty-selection Copy preserves caret");

                standaloneCore.IsEnabled = false;
                try
                {
                    await AssertAllCopyCutRejectedAsync(standalone, standaloneCore, standaloneNative,
                        "unattached-core-disabled", 1, 6, smartCopy: false);

                    var coreDisabledOuterKeys = 0;
                    KeyEventHandler onCoreDisabledOuterKey = (_, _) => ++coreDisabledOuterKeys;
                    standalone.KeyDown += onCoreDisabledOuterKey;
                    try
                    {
                        Check(standalone.CanExecuteOuterCommand && !standalone.CanExecuteSourceCommand,
                            "Source core-only disable keeps standalone outer admission open while revoking source admission.");
                        standalone.TestClosureForwardOuterKeyDown();
                        Check(coreDisabledOuterKeys == 1,
                            "Standalone outer KeyDown forwarding remains admitted when only source core is disabled.");
                    }
                    finally { standalone.KeyDown -= onCoreDisabledOuterKey; }
                }
                finally { standaloneCore.IsEnabled = true; }
                TestClipboard.Reset();
                standaloneCore.SetTextSelectionPosition(1, 6);
                ((ITextEditor)standalone).CopyTextToWindowsClipboard(null);
                Check(await TestClipboard.GetContent().GetTextAsync() == "alpha" && TestClipboard.FlushCount == 1,
                    "Re-enabling unattached TextEditorCore restores direct Copy.");
            }
            finally
            {
                standalone.Dispose();
                await standalone.DisposalCompletion.WaitAsync(Deadline);
            }

            log.AppendLine("OBS: CachedClipboardAndOuterKeyAdmission verified cached-hidden Markdown Copy/Cut (Ctrl+C/Ctrl+Insert/Ctrl+X/Shift+Delete + direct APIs, smart-selection and empty-line), hosted cached-hidden outer KeyDown rejection, never-loaded standalone Editing outer KeyDown admitted/blocked counterfactual forwarding (no Workspace/Page subscribers; real Page keyboard dispatch covered by typed core adapters and EditingUi/Navigation gates), core-only public disable, admitted/read-only positive Copy, and unattached Editing TextEditor APIs.");
        }
        finally
        {
            ApplicationPreferences.IsSmartCopyEnabled = originalSmartCopy;
            TestClipboard.Reset();
        }
    }

    private static async Task DiffEscapeOuterAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "closure-diff-escape.txt", Encoding.UTF8.GetBytes(Source));
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        const string diffEdit = "\rDiff escape edit";
        native.AppendText(Encoding.UTF8.GetByteCount(diffEdit), diffEdit);
        Check(core.IsDocumentModified, "Diff escape fixture starts with a real modified source.");
        editor.ShowFindAndReplaceControl(false);
        Check(await editor.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll),
            "Diff escape fixture builds real retained Find All rows.");
        var retainedFindAll = editor.TestCommandFindAllResults;
        Check(retainedFindAll != null && editor.TestFindAllVisible, "Retained Find All panel is visible before Diff.");

        void AssertDiffEscapeRejected(string phase, TextEditorMode expectedMode, bool expectedPreparing)
        {
            var searchVersion = editor.TestCommandSearchVersion;
            var outerKeys = 0;
            KeyEventHandler onKey = (_, _) => ++outerKeys;
            editor.KeyDown += onKey;
            try
            {
                Check(!editor.CanExecuteOuterCommand, "Outer command admission is revoked during " + phase + ".");
                Check(!editor.TestClosureEscapeCommand(), "Diff Escape is rejected during " + phase + ".");
                editor.TestClosureForwardOuterKeyDown();
            }
            finally { editor.KeyDown -= onKey; }
            Check(outerKeys == 0 && editor.Mode == expectedMode && editor.TestDiffPreparing == expectedPreparing &&
                editor.TestCommandSearchVersion == searchVersion && editor.TestFindAllVisible &&
                ReferenceEquals(retainedFindAll, editor.TestCommandFindAllResults),
                "Rejected Diff Escape and outer KeyDown forwarding preserve Mode, preparing state, search version, and retained Find All during " + phase + ".");
        }

        // 1. Published Diff: reject Escape and outer keys across cached-hidden, private outer, public disabled, and WithWindowMoveAsync.
        await editor.OpenSideBySideDiffViewerAsync().WaitAsync(Deadline);
        try
        {
            Check(editor.Mode == TextEditorMode.DiffPreview && !core.IsInputEnabled && editor.CanExecuteDiffCommand,
                "Published Diff keeps the hidden source fenced while admitting outer Diff commands.");

            // Direct source Copy/Cut are also rejected outside Editing mode.
            try
            {
                foreach (var (name, invoke) in new (string Name, Action Invoke)[]
                {
                    ("ITextEditor.Copy", () => ((ITextEditor)editor).CopyTextToWindowsClipboard(null)),
                    ("TextEditor.Cut", () => editor.CutSelectedTextToWindowsClipboard(null))
                })
                {
                    TestClipboard.Reset();
                    var sentinel = new DataPackage();
                    sentinel.SetText("diff-mode source sentinel");
                    TestClipboard.SetContent(sentinel);
                    var docRev = native.DocumentRevision;
                    var selRev = native.SelectionRevision;
                    invoke();
                    Check(await TestClipboard.GetContent().GetTextAsync() == "diff-mode source sentinel" &&
                        TestClipboard.LastOptions == null && TestClipboard.FlushCount == 0 &&
                        native.DocumentRevision == docRev && native.SelectionRevision == selRev,
                        "Direct source " + name + " is rejected during DiffPreview mode.");
                }
            }
            finally { TestClipboard.Reset(); }

            editor.SetCachedPresentationVisible(false);
            try { AssertDiffEscapeRejected("published-cached-hidden", TextEditorMode.DiffPreview, expectedPreparing: false); }
            finally { editor.SetCachedPresentationVisible(true); }

            using (editor.TestAcquireInputDisable())
            {
                AssertDiffEscapeRejected("published-private-outer", TextEditorMode.DiffPreview, expectedPreparing: false);
            }

            editor.IsEnabled = false;
            try { AssertDiffEscapeRejected("published-public-disabled", TextEditorMode.DiffPreview, expectedPreparing: false); }
            finally { editor.IsEnabled = true; }

            await editor.WithWindowMoveAsync((_, _) =>
            {
                AssertDiffEscapeRejected("published-window-move", TextEditorMode.DiffPreview, expectedPreparing: false);
                return Task.CompletedTask;
            }, CancellationToken.None);

            // Positive live published Diff Escape still exits despite the hidden source's persistent core fence.
            // Admitted published Diff outer KeyDown forwarding is verified on the unattached standalone Diff
            // TextEditor below because NotepadsMainPage.OnTextEditorKeyDown dereferences e.Key on hosted tabs.
            Check(editor.Mode == TextEditorMode.DiffPreview && !core.IsInputEnabled &&
                editor.CanExecuteOuterCommand && editor.CanExecuteDiffCommand,
                "Releasing outer fences restores live published Diff admission while source stays fenced.");
            Check(editor.TestClosureEscapeCommand(), "Live published Diff Escape succeeds despite hidden source core fence.");
            Check(editor.Mode == TextEditorMode.Editing && core.IsInputEnabled && editor.TestFindAllVisible &&
                ReferenceEquals(retainedFindAll, editor.TestCommandFindAllResults),
                "Live published Diff Escape exits to Editing and retains visible Find All results.");
        }
        finally { editor.CloseSideBySideDiffViewer(); }

        // 2. Preparing Diff: reject Escape across synchronous outer fences, then verify live Escape cancels pending prep despite fenced source and !CanExecuteDiffCommand.
        var preparing = editor.OpenSideBySideDiffViewerAsync();
        try
        {
            Check(editor.TestDiffPreparing && editor.Mode == TextEditorMode.Editing && !core.IsInputEnabled && !editor.CanExecuteDiffCommand,
                "Pending Diff enters preparing state synchronously with fenced source and unpublished Diff mode.");

            editor.SetCachedPresentationVisible(false);
            try { AssertDiffEscapeRejected("preparing-cached-hidden", TextEditorMode.Editing, expectedPreparing: true); }
            finally { editor.SetCachedPresentationVisible(true); }

            using (editor.TestAcquireInputDisable())
            {
                AssertDiffEscapeRejected("preparing-private-outer", TextEditorMode.Editing, expectedPreparing: true);
            }

            editor.IsEnabled = false;
            try { AssertDiffEscapeRejected("preparing-public-disabled", TextEditorMode.Editing, expectedPreparing: true); }
            finally { editor.IsEnabled = true; }

            Check(editor.TestDiffPreparing && !core.IsInputEnabled && !editor.CanExecuteDiffCommand,
                "Preparing Diff remains pending and unfenced externally before live Escape cancel.");
            Check(editor.TestClosureEscapeCommand(),
                "Live Escape cancels pending preparing Diff even while source core is fenced and CanExecuteDiffCommand is false.");
            Check(!editor.TestDiffPreparing && editor.TestFindAllVisible &&
                ReferenceEquals(retainedFindAll, editor.TestCommandFindAllResults),
                "Live preparing Diff Escape cancels preparation while retaining Find All results.");
            await preparing.WaitAsync(Deadline);
            Check(editor.Mode == TextEditorMode.Editing && core.IsInputEnabled && editor.CanExecuteSourceCommand &&
                editor.TestFindAllVisible && ReferenceEquals(retainedFindAll, editor.TestCommandFindAllResults),
                "Canceled Diff preparation drains cleanly back to live Editing without publishing Diff or losing Find All.");
        }
        finally
        {
            editor.CloseSideBySideDiffViewer();
            await preparing.WaitAsync(Deadline);
        }

        // 3. Structural cleanup (CloseSideBySideDiffViewer and Dispose) remains unconditional under outer fences.
        await editor.OpenSideBySideDiffViewerAsync().WaitAsync(Deadline);
        editor.SetCachedPresentationVisible(false);
        editor.IsEnabled = false;
        try
        {
            using (editor.TestAcquireInputDisable())
            {
                Check(!editor.TestClosureEscapeCommand() && editor.Mode == TextEditorMode.DiffPreview,
                    "User Escape remains rejected while all outer fences are held.");
                editor.CloseSideBySideDiffViewer();
                Check(editor.Mode == TextEditorMode.Editing && !editor.TestDiffPreparing,
                    "Structural CloseSideBySideDiffViewer remains unconditional under cached-hidden, private-outer, and public-disabled fences.");
            }
        }
        finally
        {
            editor.IsEnabled = true;
            editor.SetCachedPresentationVisible(true);
            editor.CloseSideBySideDiffViewer();
        }

        var disposableEditor = await OpenAsync(host, "closure-diff-dispose.txt", Encoding.UTF8.GetBytes(Source));
        disposableEditor.TestNativeCore.TestFeatureNative.AppendText(Encoding.UTF8.GetByteCount(diffEdit), diffEdit);
        await disposableEditor.OpenSideBySideDiffViewerAsync().WaitAsync(Deadline);
        using (disposableEditor.TestAcquireInputDisable())
        {
            disposableEditor.SetCachedPresentationVisible(false);
            disposableEditor.IsEnabled = false;
            Check(!disposableEditor.TestClosureEscapeCommand() && disposableEditor.Mode == TextEditorMode.DiffPreview,
                "User Escape is blocked before structural tab disposal.");
            host.Core.DeleteTab(host.Core.GetTab(disposableEditor));
            await disposableEditor.DisposalCompletion.WaitAsync(Deadline);
            Check(!disposableEditor.CanExecuteOuterCommand,
                "Disposed Diff tab revokes outer admission before post-disposal outer KeyDown check.");
            var disposedOuterKeys = 0;
            KeyEventHandler onDisposedKey = (_, _) => ++disposedOuterKeys;
            disposableEditor.KeyDown += onDisposedKey;
            try { disposableEditor.TestClosureForwardOuterKeyDown(); }
            finally { disposableEditor.KeyDown -= onDisposedKey; }
            Check(disposedOuterKeys == 0 && disposableEditor.Mode == TextEditorMode.Editing && !disposableEditor.TestDiffPreparing &&
                !disposableEditor.TestClosureEscapeCommand(),
                "Structural tab disposal closes Diff unconditionally and post-disposal Escape/outer KeyDown safely return.");
        }

        // 4. Counterfactual positive + blocked outer KeyDown forwarding in published Diff mode on a never-loaded
        //    standalone TextEditor (no Workspace/Page KeyDown subscribers; does not claim routed Page dispatch).
        var standaloneDiff = new TextEditor
        {
            Id = Guid.NewGuid(),
            DocumentOwnerId = host.Core.DocumentOwnerId,
            FileNamePlaceholder = "unattached-diff-outer-key.txt"
        };
        standaloneDiff.InitEmpty(Encoding.UTF8, Notepads.Features.Documents.Contracts.LineEnding.Lf);
        try
        {
            var standaloneDiffCore = standaloneDiff.TestNativeCore;
            standaloneDiffCore.TestFeatureNative.AppendText(Encoding.UTF8.GetByteCount(diffEdit), diffEdit);
            Check(standaloneDiffCore.IsDocumentModified,
                "Never-loaded standalone Diff fixture starts with a real modified source.");
            await standaloneDiff.OpenSideBySideDiffViewerAsync().WaitAsync(Deadline);
            Check(!standaloneDiff.IsLoaded && standaloneDiff.Mode == TextEditorMode.DiffPreview &&
                !standaloneDiffCore.IsInputEnabled && standaloneDiff.CanExecuteOuterCommand &&
                standaloneDiff.CanExecuteDiffCommand,
                "Never-loaded standalone published Diff fences hidden source while admitting outer Diff commands.");

            var standaloneDiffKeys = 0;
            KeyEventHandler onStandaloneDiffKey = (_, _) => ++standaloneDiffKeys;
            standaloneDiff.KeyDown += onStandaloneDiffKey;
            try
            {
                standaloneDiff.TestClosureForwardOuterKeyDown();
                Check(standaloneDiffKeys == 1,
                    "Admitted never-loaded standalone published Diff forwards outer KeyDown despite hidden source core fence.");

                standaloneDiff.SetCachedPresentationVisible(false);
                try
                {
                    Check(!standaloneDiff.CanExecuteOuterCommand,
                        "Cached-hidden standalone published Diff revokes outer admission.");
                    standaloneDiff.TestClosureForwardOuterKeyDown();
                    Check(standaloneDiffKeys == 1,
                        "Cached-hidden standalone published Diff blocks outer KeyDown forwarding.");
                }
                finally { standaloneDiff.SetCachedPresentationVisible(true); }

                using (standaloneDiff.TestAcquireInputDisable())
                {
                    Check(!standaloneDiff.CanExecuteOuterCommand,
                        "Private outer fence on standalone published Diff revokes outer admission.");
                    standaloneDiff.TestClosureForwardOuterKeyDown();
                    Check(standaloneDiffKeys == 1,
                        "Private-fenced standalone published Diff blocks outer KeyDown forwarding.");
                }

                standaloneDiff.TestClosureForwardOuterKeyDown();
                Check(standaloneDiffKeys == 2,
                    "Restoring standalone published Diff outer admission resumes outer KeyDown forwarding.");
            }
            finally { standaloneDiff.KeyDown -= onStandaloneDiffKey; }
        }
        finally
        {
            standaloneDiff.CloseSideBySideDiffViewer();
            standaloneDiff.Dispose();
            await standaloneDiff.DisposalCompletion.WaitAsync(Deadline);
        }

        log.AppendLine("OBS: DiffEscapeOuterAdmission verified hosted published and preparing Diff Escape + blocked outer KeyDown forwarding rejection across cached-hidden, private-outer, public-disabled, and WithWindowMoveAsync preserving Mode/searchVersion/retainedFindAll, live hosted preparing/published Escape exit despite hidden source fence, counterfactual never-loaded standalone published Diff outer KeyDown admitted/blocked forwarding (no Workspace/Page subscribers; real Page keyboard dispatch covered by typed core adapters and EditingUi/Navigation gates), and unconditional structural Close/Dispose cleanup.");
    }

    private static async Task ToggleDiffPreviewAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        Check(host.Page.KeyboardAccelerators.OfType<KeyboardAccelerator>()
            .Any(a => a.Key == VirtualKey.D && a.Modifiers == VirtualKeyModifiers.Menu),
            "NotepadsMainPage exposes the real Alt+D Diff toggle keyboard accelerator.");

        var editor = await OpenAsync(host, "closure-toggle-diff.md", Encoding.UTF8.GetBytes(Source));
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        var notices = new Notices();
        NotificationCenter.Instance.SetNotificationDelegate(notices);
        try
        {
            Check(await editor.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll) &&
                editor.TestFindAllVisible && editor.TestCommandFindAllResults != null,
                "Find All seeds owned results before Editing ToggleDiffPreviewAsync checks.");

            // 1. Unmodified Editing mode: rejected ToggleDiffPreviewAsync under core fence, outer fence,
            //    public editor disable, cached-hidden, and WithWindowMoveAsync must not cancel Find All
            //    or post DiffViewer_NoChanges.
            async Task AssertEditingToggleRejectedAsync(string reason)
            {
                var version = editor.TestCommandSearchVersion;
                var rows = editor.TestCommandFindAllResults;
                notices.Count = 0;
                await editor.ToggleDiffPreviewAsync().WaitAsync(Deadline);
                Check(editor.Mode == TextEditorMode.Editing && !editor.TestDiffPreparing &&
                    editor.TestCommandSearchVersion == version &&
                    ReferenceEquals(rows, editor.TestCommandFindAllResults) &&
                    editor.TestFindAllVisible && notices.Count == 0,
                    "Rejected Editing ToggleDiffPreviewAsync preserves mode, Find All ownership, and notices: " + reason);
            }

            using (core.AcquireInputDisable()) await AssertEditingToggleRejectedAsync("core-fence");
            using (editor.TestAcquireInputDisable()) await AssertEditingToggleRejectedAsync("outer-fence");
            editor.IsEnabled = false;
            try { await AssertEditingToggleRejectedAsync("public-disable"); }
            finally { editor.IsEnabled = true; }
            editor.SetCachedPresentationVisible(false);
            try { await AssertEditingToggleRejectedAsync("cached-hidden"); }
            finally { editor.SetCachedPresentationVisible(true); }
            await editor.WithWindowMoveAsync(async (_, _) =>
                await AssertEditingToggleRejectedAsync("window-move"), CancellationToken.None);

            // 1b. Queued Editing ToggleDiffPreviewAsync rechecks CanExecuteSourceCommand after prior doc op releases.
            {
                var entered = NewSignal();
                var release = NewSignal();
                var holder = editor.TestHoldDocumentOperationAsync(async () => { entered.TrySetResult(); await release.Task; });
                Task queuedToggle = null;
                IDisposable held = null;
                try
                {
                    await entered.Task.WaitAsync(Deadline);
                    Check(editor.CanExecuteSourceCommand, "Source starts admitted before queued ToggleDiffPreviewAsync.");
                    notices.Count = 0;
                    queuedToggle = editor.ToggleDiffPreviewAsync();
                    Check(!queuedToggle.IsCompleted, "Admitted ToggleDiffPreviewAsync queues behind active document work.");
                    held = core.AcquireInputDisable();
                    release.TrySetResult();
                    await holder.WaitAsync(Deadline);
                    await queuedToggle.WaitAsync(Deadline);
                    Check(editor.Mode == TextEditorMode.Editing && !editor.TestDiffPreparing && notices.Count == 0,
                        "Queued ToggleDiffPreviewAsync rechecks source admission before preparing Diff or posting DiffViewer_NoChanges.");
                }
                finally
                {
                    release.TrySetResult();
                    await holder.WaitAsync(Deadline);
                    if (queuedToggle != null) await queuedToggle.WaitAsync(Deadline);
                    held?.Dispose();
                }
            }

            // 2. Modified source + Find All: preparing Diff and published Diff obey outer logical admission
            //    independently of source core fences.
            const string diffEdit = "\rToggle diff edit";
            native.AppendText(Encoding.UTF8.GetByteCount(diffEdit), diffEdit);
            Check(core.IsDocumentModified && editor.GetText() == Source + diffEdit,
                "Real native edit prepares modified source for ToggleDiffPreviewAsync.");
            Check(await editor.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll) &&
                editor.TestFindAllVisible && editor.TestCommandFindAllResults != null,
                "Find All re-seeds results on the modified revision.");
            var retainedRows = editor.TestCommandFindAllResults;

            using (core.AcquireInputDisable()) await AssertEditingToggleRejectedAsync("modified-core-fence");
            editor.SetCachedPresentationVisible(false);
            try { await AssertEditingToggleRejectedAsync("modified-cached-hidden"); }
            finally { editor.SetCachedPresentationVisible(true); }

            var preparing = editor.ToggleDiffPreviewAsync();
            try
            {
                Check(editor.TestDiffPreparing && !core.IsInputEnabled,
                    "Admitted ToggleDiffPreviewAsync enters real Diff preparation and fences the hidden source.");
                using (editor.TestAcquireInputDisable())
                {
                    var rejected = editor.ToggleDiffPreviewAsync();
                    Check(rejected.IsCompletedSuccessfully && editor.TestDiffPreparing,
                        "Outer private fence rejects ToggleDiffPreviewAsync during Diff preparation.");
                }
                editor.IsEnabled = false;
                try
                {
                    var rejected = editor.ToggleDiffPreviewAsync();
                    Check(rejected.IsCompletedSuccessfully && editor.TestDiffPreparing,
                        "Public editor disable rejects ToggleDiffPreviewAsync during Diff preparation.");
                }
                finally { editor.IsEnabled = true; }
                editor.SetCachedPresentationVisible(false);
                try
                {
                    var rejected = editor.ToggleDiffPreviewAsync();
                    Check(rejected.IsCompletedSuccessfully && editor.TestDiffPreparing,
                        "Cached-hidden owner rejects ToggleDiffPreviewAsync during Diff preparation.");
                }
                finally { editor.SetCachedPresentationVisible(true); }
                using (core.AcquireInputDisable())
                {
                    var cancel = editor.ToggleDiffPreviewAsync();
                    Check(cancel.IsCompletedSuccessfully && !editor.TestDiffPreparing,
                        "Admitted ToggleDiffPreviewAsync cancels preparing Diff independently of source core fences.");
                }
                await preparing.WaitAsync(Deadline);
                Check(editor.Mode == TextEditorMode.Editing && editor.TestFindAllVisible &&
                    ReferenceEquals(retainedRows, editor.TestCommandFindAllResults),
                    "Canceled Diff preparation drains cleanly and preserves retained Find All results.");
            }
            finally
            {
                editor.CloseSideBySideDiffViewer();
                await preparing.WaitAsync(Deadline);
            }

            await editor.ToggleDiffPreviewAsync().WaitAsync(Deadline);
            try
            {
                Check(editor.Mode == TextEditorMode.DiffPreview && editor.CanExecuteDiffCommand && !core.IsInputEnabled,
                    "Admitted ToggleDiffPreviewAsync publishes live Diff while keeping the hidden source fenced.");

                async Task AssertPublishedDiffToggleRejectedAsync(string reason)
                {
                    await editor.ToggleDiffPreviewAsync().WaitAsync(Deadline);
                    Check(editor.Mode == TextEditorMode.DiffPreview,
                        "Rejected Diff ToggleDiffPreviewAsync preserves published Diff mode: " + reason);
                }

                using (editor.TestAcquireInputDisable()) await AssertPublishedDiffToggleRejectedAsync("outer-fence");
                editor.IsEnabled = false;
                try { await AssertPublishedDiffToggleRejectedAsync("public-disable"); }
                finally { editor.IsEnabled = true; }
                editor.SetCachedPresentationVisible(false);
                try { await AssertPublishedDiffToggleRejectedAsync("cached-hidden"); }
                finally { editor.SetCachedPresentationVisible(true); }
                await editor.WithWindowMoveAsync(async (_, _) =>
                    await AssertPublishedDiffToggleRejectedAsync("window-move"), CancellationToken.None);

                using (core.AcquireInputDisable())
                {
                    await editor.ToggleDiffPreviewAsync().WaitAsync(Deadline);
                }
                Check(editor.Mode == TextEditorMode.Editing && editor.TestFindAllVisible &&
                    ReferenceEquals(retainedRows, editor.TestCommandFindAllResults),
                    "Admitted ToggleDiffPreviewAsync closes published Diff independently of source core fences.");
            }
            finally { editor.CloseSideBySideDiffViewer(); }

            // 3. Read-only modified source and internal Open/Close restores remain allowed.
            native.ReadOnly = true;
            try
            {
                await editor.ToggleDiffPreviewAsync().WaitAsync(Deadline);
                Check(editor.Mode == TextEditorMode.DiffPreview, "Read-only modified source still admits ToggleDiffPreviewAsync open.");
                await editor.ToggleDiffPreviewAsync().WaitAsync(Deadline);
                Check(editor.Mode == TextEditorMode.Editing, "Read-only modified source still admits ToggleDiffPreviewAsync close.");
            }
            finally
            {
                editor.CloseSideBySideDiffViewer();
                native.ReadOnly = false;
            }

            editor.SetCachedPresentationVisible(false);
            try
            {
                await editor.OpenSideBySideDiffViewerAsync().WaitAsync(Deadline);
                Check(editor.Mode == TextEditorMode.DiffPreview,
                    "Internal OpenSideBySideDiffViewerAsync (session/window-move restore) remains allowed while cached-hidden.");
                editor.CloseSideBySideDiffViewer();
                Check(editor.Mode == TextEditorMode.Editing,
                    "Internal CloseSideBySideDiffViewer remains allowed while cached-hidden.");
            }
            finally
            {
                editor.CloseSideBySideDiffViewer();
                editor.SetCachedPresentationVisible(true);
            }

            log.AppendLine("OBS: ToggleDiffPreviewAdmission verified Alt+D accelerator registration, Editing source/queued admission, preparing and published Diff outer logical admission independent of source core fences, read-only toggling, and internal Open/Close restore controls.");
        }
        finally
        {
            editor.CloseSideBySideDiffViewer();
            NotificationCenter.Instance.SetNotificationDelegate(host.Page);
        }
    }

    private static async Task LazyPanelLoadedAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        var statusWasVisible = host.Page.TestFeatureStatusVisible;
        host.Page.ShowHideStatusBar(true);
        var sentinel = FeatureUI.Named<Button>(host.Page, "IndentationIndicatorButton");
        await UntilAsync(() => sentinel.IsLoaded && sentinel.IsEnabled,
            "Real status bar sentinel button is loaded and focusable.");
        try
        {
            // 1. Fresh lazy GoToControl: true first Loaded under core-only fence and cached-hidden must not
            //    steal sentinel focus, overwrite GoToBar.Text, or queue a focus steal upon release.
            foreach (var revokeKind in new[] { "core-fence", "cached-hidden" })
            {
                var editor = await OpenAsync(host, $"closure-lazy-goto-{revokeKind}.txt", Encoding.UTF8.GetBytes(Source));
                var core = editor.TestNativeCore;
                Check(editor.TestGoToControl == null && editor.TestGoToNotification == null,
                    "Fresh tab has never realized lazy GoToPlaceholder: " + revokeKind);
                editor.ShowGoToControl();
                var go = editor.TestGoToControl;
                var goPanel = editor.TestGoToNotification;
                Check(go != null && goPanel != null && goPanel.IsOpen && !go.IsLoaded,
                    "Lazy GoToControl starts open and unloaded before first layout: " + revokeKind);
                var loadedEvents = 0;
                RoutedEventHandler onLoaded = (_, _) => ++loadedEvents;
                go.Loaded += onLoaded;
                IDisposable held = null;
                try
                {
                    go.TestInput.Text = "2";
                    if (revokeKind == "core-fence") held = core.AcquireInputDisable();
                    else editor.SetCachedPresentationVisible(false);
                    Check(!editor.CanExecuteSourceCommand && go.IsEnabled && go.TestInput.IsEnabled,
                        "Owner revocation blocks source admission while GoToControl stays enabled: " + revokeKind);
                    Check(sentinel.Focus(FocusState.Programmatic) && ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                        "Sentinel button owns focus before GoToControl first Loaded: " + revokeKind);

                    await UntilAsync(() => go.IsLoaded && loadedEvents == 1,
                        "Lazy GoToControl fires its true first Loaded event while revoked: " + revokeKind);
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(ReferenceEquals(FocusManager.GetFocusedElement(), sentinel) && go.TestInput.Text == "2",
                        "Revoked first GoToControl_Loaded does not steal sentinel focus or clobber GoToBar.Text: " + revokeKind);

                    held?.Dispose();
                    held = null;
                    if (revokeKind == "cached-hidden") editor.SetCachedPresentationVisible(true);
                    await UntilAsync(() => editor.CanExecuteSourceCommand,
                        "Owner admission recovers after " + revokeKind);
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(ReferenceEquals(FocusManager.GetFocusedElement(), sentinel) && go.TestInput.Text == "2",
                        "Recovering owner admission does not queue a late focus steal onto GoToBar: " + revokeKind);
                }
                finally
                {
                    go.Loaded -= onLoaded;
                    held?.Dispose();
                    if (revokeKind == "cached-hidden") editor.SetCachedPresentationVisible(true);
                    editor.HideGoToControl();
                }
            }

            // 2. Fresh lazy FindAndReplaceControl: true first Loaded under core-only fence and cached-hidden
            //    blocks focus steal and projects disabled FindAllButton/options; programmatic query/Focus config
            //    remains available while live and becomes inert after Dispose.
            foreach (var revokeKind in new[] { "core-fence", "cached-hidden" })
            {
                var editor = await OpenAsync(host, $"closure-lazy-find-{revokeKind}.txt", Encoding.UTF8.GetBytes(Source));
                var core = editor.TestNativeCore;
                core.SetTextSelectionPosition(5, 11);
                Check(editor.TestFindControl == null && editor.TestFindNotification == null,
                    "Fresh tab has never realized lazy FindAndReplacePlaceholder: " + revokeKind);
                editor.ShowFindAndReplaceControl(false);
                var find = editor.TestFindControl;
                var findPanel = editor.TestFindNotification;
                Check(find != null && findPanel != null && findPanel.IsOpen && !find.IsLoaded &&
                    find.TestFindInput.Text == "needle" && find.TestClosureFindAllButton.IsEnabled,
                    "Lazy FindAndReplaceControl starts open, prefilled, and unloaded before first layout: " + revokeKind);
                var loadedEvents = 0;
                RoutedEventHandler onLoaded = (_, _) => ++loadedEvents;
                find.Loaded += onLoaded;
                IDisposable held = null;
                try
                {
                    if (revokeKind == "core-fence") held = core.AcquireInputDisable();
                    else editor.SetCachedPresentationVisible(false);
                    Check(!editor.CanExecuteSourceCommand && find.IsEnabled,
                        "Owner revocation blocks source admission while FindAndReplaceControl stays enabled: " + revokeKind);
                    Check(sentinel.Focus(FocusState.Programmatic) && ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                        "Sentinel button owns focus before FindAndReplaceControl first Loaded: " + revokeKind);

                    await UntilAsync(() => find.IsLoaded && loadedEvents == 1,
                        "Lazy FindAndReplaceControl fires its true first Loaded event while revoked: " + revokeKind);
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(ReferenceEquals(FocusManager.GetFocusedElement(), sentinel) &&
                        !find.TestClosureFindAllButton.IsEnabled &&
                        !find.TestMatchCase.IsEnabled && !find.TestWholeWord.IsEnabled && !find.TestRegex.IsEnabled,
                        "Revoked first FindAndReplaceControl_Loaded blocks focus steal and disables FindAllButton/options: " + revokeKind);

                    var published = new List<SearchContext>();
                    void OnQuery(object sender, SearchContext ctx) => published.Add(ctx);
                    find.SearchQueryChanged += OnQuery;
                    try
                    {
                        await SetFindInputTextAsync(find, "alpha");
                        Check(published.Count == 1 && published[0].SearchText == "alpha" &&
                            !find.TestClosureFindAllButton.IsEnabled &&
                            ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                            "Programmatic query update while revoked still publishes SearchQueryChanged without re-enabling FindAllButton or stealing focus: " + revokeKind);
                    }
                    finally { find.SearchQueryChanged -= OnQuery; }

                    held?.Dispose();
                    held = null;
                    if (revokeKind == "cached-hidden") editor.SetCachedPresentationVisible(true);
                    await UntilAsync(() => editor.CanExecuteSourceCommand &&
                        find.TestClosureFindAllButton.IsEnabled && find.TestMatchCase.IsEnabled &&
                        find.TestWholeWord.IsEnabled && find.TestRegex.IsEnabled,
                        "Owner recovery automatically restores FindAllButton and options: " + revokeKind);
                    await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                        "Automatic Find projection recovery does not steal sentinel focus: " + revokeKind);

                    if (revokeKind == "core-fence")
                    {
                        using (core.AcquireInputDisable())
                        {
                            find.Focus("prog-focus", FindAndReplaceMode.FindOnly);
                            Check(find.TestFindInput.Text == "prog-focus" && !find.TestClosureFindAllButton.IsEnabled,
                                "Direct programmatic Find.Focus preserves live query configuration while keeping FindAllButton disabled under fence.");
                            Check(sentinel.Focus(FocusState.Programmatic), "Sentinel reclaims focus before disposed Find.Focus check.");
                            await UntilAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                                "FindBar releases focus before Dispose.");
                            await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                            var disposedQueries = 0;
                            void OnDisposedQuery(object sender, SearchContext ctx) => ++disposedQueries;
                            find.SearchQueryChanged += OnDisposedQuery;
                            try
                            {
                                find.Dispose();
                                find.Focus("after-dispose", FindAndReplaceMode.FindOnly);
                                Check(find.TestFindInput.Text == "prog-focus" &&
                                    ReferenceEquals(FocusManager.GetFocusedElement(), sentinel) &&
                                    !find.TestClosureFindAllButton.IsEnabled,
                                    "Disposed Find.Focus does not overwrite text, steal focus, or re-enable FindAllButton.");
                                find.TestFindInput.Text = "changed-after-dispose";
                                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                                Check(disposedQueries == 0 && !find.TestClosureFindAllButton.IsEnabled,
                                    "Disposed FindBar TextChanged does not publish SearchQueryChanged or re-enable FindAllButton.");
                            }
                            finally { find.SearchQueryChanged -= OnDisposedQuery; }
                        }
                    }
                }
                finally
                {
                    find.Loaded -= onLoaded;
                    held?.Dispose();
                    if (revokeKind == "cached-hidden") editor.SetCachedPresentationVisible(true);
                    editor.HideFindAndReplaceControl();
                }
            }

            // 3. Admitted first lazy Loaded positive controls for both Find and Go To.
            {
                var positive = await OpenAsync(host, "closure-lazy-admitted.txt", Encoding.UTF8.GetBytes(Source));
                positive.TestNativeCore.SetTextSelectionPosition(5, 11);
                Check(sentinel.Focus(FocusState.Programmatic) && ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                    "Sentinel starts focused before admitted lazy Find open.");
                positive.ShowFindAndReplaceControl(false);
                var posFind = positive.TestFindControl;
                Check(posFind != null && !posFind.IsLoaded, "Admitted Find positive starts genuinely unloaded.");
                await UntilAsync(() => posFind.IsLoaded &&
                    ReferenceEquals(FocusManager.GetFocusedElement(), posFind.TestFindInput) &&
                    posFind.TestClosureFindAllButton.IsEnabled,
                    "Admitted first lazy FindAndReplaceControl_Loaded focuses FindBar and enables FindAllButton.");

                Check(sentinel.Focus(FocusState.Programmatic) && ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                    "Sentinel starts focused before admitted lazy Go To open.");
                positive.ShowGoToControl();
                var posGo = positive.TestGoToControl;
                Check(posGo != null && !posGo.IsLoaded, "Admitted Go To positive starts genuinely unloaded.");
                await UntilAsync(() => posGo.IsLoaded &&
                    ReferenceEquals(FocusManager.GetFocusedElement(), posGo.TestInput) &&
                    posGo.TestInput.Text == "1",
                    "Admitted first lazy GoToControl_Loaded focuses GoToBar and populates current line.");
                positive.HideGoToControl();
            }

            // 4. Real visual ancestor host attach/unload on disabled standalone GoToControl and FindAndReplaceControl.
            var parent = host.Page.Content as Panel;
            Check(parent != null, "Production page exposes a visual Panel host for standalone panel lifecycle checks.");
            var probeLayer = new Grid { Width = 320, Height = 160 };
            parent.Children.Add(probeLayer);
            try
            {
                var standaloneGo = new Notepads.Presentation.Controls.GoTo.GoToControl();
                try
                {
                    standaloneGo.SetLineData(1, 5);
                    standaloneGo.TestInput.Text = "3";
                    standaloneGo.IsEnabled = false;
                    Check(sentinel.Focus(FocusState.Programmatic) && ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                        "Sentinel owns focus before disabled standalone GoToControl attach.");
                    probeLayer.Children.Add(standaloneGo);
                    await UntilAsync(() => standaloneGo.IsLoaded, "Disabled standalone GoToControl loads in real ancestor host.");
                    await host.Page.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(ReferenceEquals(FocusManager.GetFocusedElement(), sentinel) && standaloneGo.TestInput.Text == "3",
                        "Disabled standalone GoToControl_Loaded does not steal sentinel focus or overwrite GoToBar.Text.");
                    probeLayer.Children.Remove(standaloneGo);
                    await UntilAsync(() => !standaloneGo.IsLoaded, "Standalone GoToControl unloads cleanly from real ancestor host.");
                }
                finally
                {
                    probeLayer.Children.Remove(standaloneGo);
                    standaloneGo.Dispose();
                }

                var standaloneFind = new FindAndReplaceControl();
                try
                {
                    standaloneFind.TestFindInput.Text = "needle";
                    standaloneFind.IsEnabled = false;
                    Check(sentinel.Focus(FocusState.Programmatic) && ReferenceEquals(FocusManager.GetFocusedElement(), sentinel),
                        "Sentinel owns focus before disabled standalone FindAndReplaceControl attach.");
                    probeLayer.Children.Add(standaloneFind);
                    await UntilAsync(() => standaloneFind.IsLoaded, "Disabled standalone FindAndReplaceControl loads in real ancestor host.");
                    await host.Page.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(ReferenceEquals(FocusManager.GetFocusedElement(), sentinel) && !standaloneFind.TestClosureFindAllButton.IsEnabled,
                        "Disabled standalone FindAndReplaceControl_Loaded does not steal sentinel focus and disables FindAllButton.");
                    probeLayer.Children.Remove(standaloneFind);
                    await UntilAsync(() => !standaloneFind.IsLoaded, "Standalone FindAndReplaceControl unloads cleanly from real ancestor host.");
                }
                finally
                {
                    probeLayer.Children.Remove(standaloneFind);
                    standaloneFind.Dispose();
                }
            }
            finally { parent.Children.Remove(probeLayer); }

            log.AppendLine("OBS: LazyPanelLoadedAdmission verified true first lazy Loaded blocking under core-fence and cached-hidden, sentinel focus preservation, FindAllButton disabling and automatic recovery without late focus steal, programmatic query/Focus vs Dispose, admitted first-load positives, and real ancestor host attach/unload.");
        }
        finally
        {
            if (!statusWasVisible) host.Page.ShowHideStatusBar(false);
        }
    }

    private static async Task PreLoadedDeferredPasteGenerationAsync(FeatureTestHost host, StringBuilder log)
    {
        var parent = host.Page.Content as Panel;
        Check(parent != null, "Production page exposes a visual Panel host for TextEditorCore attach/detach checks.");
        var probeLayer = new Grid { Width = 320, Height = 160, IsHitTestVisible = false };
        parent.Children.Add(probeLayer);
        try
        {
            // 1. Start deferred paste while unattached (!IsLoaded), attach to real ancestor host (Loaded),
            //    detach (Unloaded), and deliver (both remaining unloaded and after re-attaching).
            foreach (var (trigger, reattachBeforeDeliver) in new[]
            {
                ("PublicApi", false),
                ("PublicApi", true),
                ("Ctrl+V", false),
                ("Shift+Insert", true)
            })
            {
                var label = $"{trigger}/reattach={reattachBeforeDeliver}";
                using var standalone = new TextEditorCore();
                var native = standalone.TestFeatureNative;
                Check(!standalone.IsLoaded, "Fresh TextEditorCore starts unattached before pre-firstLoaded paste: " + label);
                standalone.SetText("pre-load base");
                standalone.SetTextSelectionPosition(0, 0);
                var beforeAttachment = standalone.TestClosureDocumentAttachmentGeneration;
                var beforeDocRev = native.DocumentRevision;
                var beforeSelRev = native.SelectionRevision;
                var beforeContent = standalone.ContentVersion;
                var loadedCount = 0;
                var unloadedCount = 0;
                RoutedEventHandler onLoaded = (_, _) => ++loadedCount;
                RoutedEventHandler onUnloaded = (_, _) => ++unloadedCount;
                standalone.Loaded += onLoaded;
                standalone.Unloaded += onUnloaded;
                var deferred = CreateDeferredTextPackage("STALE-PRELOAD-" + label);
                TestClipboard.Reset();
                TestClipboard.SetContent(deferred.Package);
                Task pasteTask = null;
                var failed = true;
                try
                {
                    if (trigger == "PublicApi")
                    {
                        pasteTask = standalone.PastePlainTextFromWindowsClipboardAsync(null);
                    }
                    else if (trigger == "Ctrl+V")
                    {
                        Check(standalone.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control),
                            "Unattached Ctrl+V enters production keyboard adapter: " + label);
                    }
                    else
                    {
                        Check(standalone.TestHandleCoreCommand(VirtualKey.Insert, VirtualKeyModifiers.Shift),
                            "Unattached Shift+Insert enters production keyboard adapter: " + label);
                    }
                    await AwaitDeferredRequestAsync(deferred, pasteTask ?? standalone.TestClosureDrainPasteCommandsAsync(),
                        "Pre-firstLoaded deferred paste " + label);

                    probeLayer.Children.Add(standalone);
                    await UntilAsync(() => standalone.IsLoaded && loadedCount >= 1,
                        "Unattached TextEditorCore reaches real Loaded after ancestor attach: " + label);
                    probeLayer.Children.Remove(standalone);
                    await UntilAsync(() => !standalone.IsLoaded && unloadedCount >= 1,
                        "Attached TextEditorCore fires real Unloaded after ancestor detach: " + label);
                    if (reattachBeforeDeliver)
                    {
                        probeLayer.Children.Add(standalone);
                        await UntilAsync(() => standalone.IsLoaded && loadedCount >= 2,
                            "Detached TextEditorCore re-attaches in a new load generation: " + label);
                    }

                    Check(standalone.TestClosureDocumentAttachmentGeneration == beforeAttachment &&
                        native.DocumentRevision == beforeDocRev &&
                        native.SelectionRevision == beforeSelRev &&
                        standalone.ContentVersion == beforeContent &&
                        standalone.CanEdit,
                        "Attach/detach kept attachment/doc/sel/content/CanEdit unchanged so _loadGeneration alone distinguishes rejection: " + label);

                    deferred.Delivered.TrySetResult();
                    if (pasteTask != null) await pasteTask.WaitAsync(Deadline);
                    await standalone.TestClosureDrainPasteCommandsAsync().WaitAsync(Deadline);
                    await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                        "Pre-firstLoaded deferred paste provider completed cleanly: " + label);
                    Check(standalone.GetText() == "pre-load base" &&
                        native.DocumentRevision == beforeDocRev &&
                        native.SelectionRevision == beforeSelRev &&
                        standalone.ContentVersion == beforeContent,
                        "Pre-firstLoaded deferred paste rejects commit after real Unloaded: " + label);
                    failed = false;
                }
                finally
                {
                    await deferred.CleanupAsync(async () =>
                    {
                        if (pasteTask != null) await pasteTask;
                        await standalone.TestClosureDrainPasteCommandsAsync();
                    }, Deadline, suppressErrors: failed);
                    probeLayer.Children.Remove(standalone);
                    standalone.Loaded -= onLoaded;
                    standalone.Unloaded -= onUnloaded;
                    TestClipboard.Reset();
                }
            }

            // 2. Unattached never-loaded positive controls (public API and keyboard) remain admitted.
            using (var neverLoaded = new TextEditorCore())
            {
                Check(!neverLoaded.IsLoaded, "Never-loaded positive TextEditorCore stays unattached.");
                neverLoaded.SetText("never-loaded");
                neverLoaded.SetTextSelectionPosition(0, 0);
                var apiDeferred = CreateDeferredTextPackage("API-");
                TestClipboard.Reset();
                TestClipboard.SetContent(apiDeferred.Package);
                using (var probe = new PasteEnablementProbe(null, neverLoaded))
                {
                    await VerifyPositiveDeferredPasteAsync(
                        null,
                        neverLoaded,
                        probe,
                        apiDeferred,
                        startPaste: () => neverLoaded.PastePlainTextFromWindowsClipboardAsync(null),
                        drainPaste: null,
                        expectedText: "API-never-loaded",
                        assertionMessage: "Never-loaded unattached TextEditorCore retains deferred public paste.");
                }

                neverLoaded.SetTextSelectionPosition(0, 0);
                var keyDeferred = CreateDeferredTextPackage("KEY-");
                TestClipboard.Reset();
                TestClipboard.SetContent(keyDeferred.Package);
                using (var probe = new PasteEnablementProbe(null, neverLoaded))
                {
                    await VerifyPositiveDeferredPasteAsync(
                        null,
                        neverLoaded,
                        probe,
                        keyDeferred,
                        startPaste: () =>
                        {
                            Check(neverLoaded.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control),
                                "Never-loaded unattached Ctrl+V enters production keyboard adapter.");
                            return neverLoaded.TestClosureDrainPasteCommandsAsync();
                        },
                        drainPaste: () => neverLoaded.TestClosureDrainPasteCommandsAsync(),
                        expectedText: "KEY-API-never-loaded",
                        assertionMessage: "Never-loaded unattached TextEditorCore retains deferred keyboard paste.");
                }
            }

            log.AppendLine("OBS: PreLoadedDeferredPasteGeneration verified real ancestor attach/detach Unloaded rejection (with and without re-attach) across public API and keyboard triggers vs never-loaded unattached positives.");
        }
        finally { parent.Children.Remove(probeLayer); }
    }

    private static async Task UnloadedAndEvictedTabAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        // 1. Never-loaded standalone TextEditor preserves pre-layout admission and core-only IsEditorEnabled().
        var standaloneEditor = new TextEditor();
        try
        {
            Check(!standaloneEditor.IsLoaded && standaloneEditor.CanExecuteOuterCommand &&
                standaloneEditor.CanExecuteSourceCommand && standaloneEditor.IsEditorEnabled(),
                "Never-loaded standalone TextEditor retains outer/source admission and core-only IsEditorEnabled.");
            using (standaloneEditor.TestNativeCore.AcquireInputDisable())
            {
                Check(standaloneEditor.CanExecuteOuterCommand && !standaloneEditor.CanExecuteSourceCommand &&
                    !standaloneEditor.IsEditorEnabled(),
                    "Core-only fence on never-loaded TextEditor gates source admission and IsEditorEnabled while preserving outer admission.");
            }
            Check(standaloneEditor.CanExecuteOuterCommand && standaloneEditor.CanExecuteSourceCommand &&
                standaloneEditor.IsEditorEnabled(),
                "Releasing core-only fence restores never-loaded TextEditor admission.");
            standaloneEditor.SetCachedPresentationVisible(false);
            Check(!standaloneEditor.CanExecuteOuterCommand && !standaloneEditor.CanExecuteSourceCommand &&
                standaloneEditor.IsEditorEnabled(),
                "Cached-hidden logical revoke on never-loaded TextEditor blocks outer/source admission while preserving core-only IsEditorEnabled.");
            standaloneEditor.SetCachedPresentationVisible(true);
            Check(standaloneEditor.CanExecuteOuterCommand && standaloneEditor.CanExecuteSourceCommand,
                "Restoring cached visibility on never-loaded TextEditor restores outer/source admission.");
            standaloneEditor.IsEnabled = false;
            Check(!standaloneEditor.CanExecuteOuterCommand && !standaloneEditor.CanExecuteSourceCommand &&
                standaloneEditor.IsEditorEnabled() == standaloneEditor.TestNativeCore.IsInputEnabled,
                "Public outer disable on never-loaded TextEditor revokes outer/source admission while preserving core-only IsEditorEnabled semantics.");
            standaloneEditor.IsEnabled = true;
            Check(standaloneEditor.CanExecuteOuterCommand && standaloneEditor.CanExecuteSourceCommand &&
                standaloneEditor.IsEditorEnabled(),
                "Re-enabling never-loaded TextEditor restores outer/source admission.");
        }
        finally
        {
            standaloneEditor.Dispose();
            await standaloneEditor.DisposalCompletion.WaitAsync(Deadline);
        }

        // 2. Real uncached switch-away (TextEditor_Unloaded) revokes Find, GoTo, Diff, and context callbacks,
        //    and real reload restores automatic Find projection and live commands.
        var uncached = await OpenAsync(host, "closure-unloaded-source.txt", Encoding.UTF8.GetBytes(Source));
        var other = await OpenAsync(host, "closure-unloaded-other.txt", Encoding.UTF8.GetBytes("other"));
        var uncachedTab = host.Core.GetTab(uncached);
        var otherTab = host.Core.GetTab(other);
        var uncachedCore = uncached.TestNativeCore;
        var uncachedNative = uncachedCore.TestFeatureNative;
        var notices = new Notices();
        var evictedExtraTabs = new List<WorkspaceTab>();

        NotificationCenter.Instance.SetNotificationDelegate(notices);
        try
        {
            host.Core.SwitchTo(uncachedTab);
            await UntilAsync(() => uncached.IsLoaded && uncachedCore.IsLoaded && uncached.CanExecuteOuterCommand &&
                uncached.CanExecuteSourceCommand,
                "Uncached source tab is loaded and admitted before switch-away.");
            uncached.ShowFindAndReplaceControl(false);
            var find = uncached.TestFindControl;
            await UntilAsync(() => find.IsLoaded && uncached.TestFindNotification.IsOpen,
                "Find panel loads on uncached source tab.");
            find.TestFindInput.Text = "needle";
            await UntilAsync(() => find.TestFindInput.Text == "needle" && find.TestClosureFindAllButton.IsEnabled,
                "Find query populates on uncached source tab.");
            Check(await uncached.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll) &&
                uncached.TestFindAllVisible && uncached.TestCommandFindAllResults != null,
                "Find All seeds owned results before uncached switch-away.");
            uncachedCore.SetTextSelectionPosition(0, 4);
            var menu = (TextEditorContextFlyout)uncached.GetContextFlyout();
            menu.TestFeatureRefresh();
            Check(menu.Copy.IsEnabled && menu.Cut.IsEnabled && menu.SelectAll.IsEnabled && menu.WordWrap.IsEnabled,
                "Context flyout items start enabled before uncached switch-away.");

            var sentinelPackage = new DataPackage();
            sentinelPackage.SetText(RetainedClipboardSentinel);
            TestClipboard.Reset();
            TestClipboard.SetContent(sentinelPackage);
            notices.Count = 0;

            host.Core.SwitchTo(otherTab);
            await UntilAsync(() => !uncached.IsLoaded && !uncachedCore.IsLoaded && other.IsLoaded,
                "Switching away unloads the uncached source tab.");
            Check(!uncached.CanExecuteOuterCommand && !uncached.CanExecuteSourceCommand &&
                uncached.IsEditorEnabled() && uncached.TestFindNotification.IsOpen && uncached.TestFindAllVisible,
                "Unloaded uncached tab revokes outer/source admission while preserving open Find state and core-only IsEditorEnabled.");

            var docRev = uncachedNative.DocumentRevision;
            var selRev = uncachedNative.SelectionRevision;
            var searchVersion = uncached.TestCommandSearchVersion;
            var findAllResults = uncached.TestCommandFindAllResults;
            var wrapBefore = uncachedCore.TextWrapping;

            find.TestCommandSubmit(FindAndReplaceMode.FindOnly);
            find.TestCommandSubmit(FindAndReplaceMode.Replace);
            find.TestCommandSubmit(FindAndReplaceMode.FindAll);
            find.TestClosureInvokeFindAllAccelerator();
            ActivateMenuItem(find.TestMatchCase, log, "unloaded stale Find MatchCase toggle");
            uncached.TestClosureFindAllRow(1);
            uncached.TestClosureFindAllClose();
            ActivateMenuItem(menu.SelectAll, log, "unloaded retained context SelectAll");
            ActivateMenuItem(menu.Copy, log, "unloaded retained context Copy");
            ActivateMenuItem(menu.Cut, log, "unloaded retained context Cut");
            ActivateMenuItem(menu.WordWrap, log, "unloaded retained context WordWrap");
            await SettleMenuActionAsync(uncached, menu);

            Check(notices.Count == 0 && uncached.GetText() == Source &&
                uncachedNative.DocumentRevision == docRev && uncachedNative.SelectionRevision == selRev &&
                uncached.TestCommandSearchVersion == searchVersion &&
                ReferenceEquals(findAllResults, uncached.TestCommandFindAllResults) &&
                uncached.TestFindAllVisible && uncachedCore.TextWrapping == wrapBefore &&
                !find.TestMatchCase.IsChecked && !find.TestMatchCase.IsEnabled && !find.TestClosureFindAllButton.IsEnabled &&
                await TestClipboard.GetContent().GetTextAsync() == RetainedClipboardSentinel &&
                TestClipboard.FlushCount == 0,
                "Unloaded uncached tab rejects retained Find/FindAll/context callbacks with zero toasts, mutations, searches, or clipboard writes.");

            // Reload without calling ShowFindAndReplaceControl or TestClosureRefreshOptionFlyout.
            host.Core.SwitchTo(uncachedTab);
            await UntilAsync(() => uncached.IsLoaded && uncachedCore.IsLoaded &&
                uncached.CanExecuteOuterCommand && uncached.CanExecuteSourceCommand &&
                find.TestMatchCase.IsEnabled && find.TestWholeWord.IsEnabled &&
                find.TestRegex.IsEnabled && find.TestClosureFindAllButton.IsEnabled,
                "Reloading the uncached tab restores outer/source admission and automatically recovers Find option and FindAllButton projection.");
            var beforeRecoveredFindAll = uncached.TestCommandSearchVersion;
            find.TestClosureInvokeFindAllAccelerator();
            await UntilAsync(() => uncached.TestCommandSearchVersion > beforeRecoveredFindAll &&
                uncached.TestFindAllVisible && !uncached.TestCommandFindAllRunning &&
                uncached.TestCommandFindAllResults != null,
                "Recovered Ctrl+Enter executes Find All after real reload.");

            // Uncached GoTo switch-away + reload recovery + internal Hide cleanup while unloaded.
            uncached.ShowGoToControl();
            var go = uncached.TestGoToControl;
            var goPanel = uncached.TestGoToNotification;
            await UntilAsync(() => goPanel.IsLoaded && go.IsLoaded && goPanel.IsOpen &&
                goPanel.Visibility == Visibility.Visible && go.IsEnabled && go.TestInput.IsEnabled &&
                uncached.CanExecuteSourceCommand,
                "Go To panel loads on uncached tab before switch-away.", (int)Deadline.TotalMilliseconds);
            go.TestInput.Text = "2";
            notices.Count = 0;

            host.Core.SwitchTo(otherTab);
            await UntilAsync(() => !uncached.IsLoaded && !uncachedCore.IsLoaded && other.IsLoaded,
                "Switching away unloads the uncached Go To tab.");
            Check(!uncached.CanExecuteOuterCommand && !uncached.CanExecuteSourceCommand &&
                goPanel.IsOpen && go.IsEnabled && go.TestInput.IsEnabled,
                "Unloaded Go To tab revokes logical owner admission while GoToBar remains enabled.");
            var goSelRev = uncachedNative.SelectionRevision;
            foreach (var invalid in new[] { "invalid unloaded", "9999" })
            {
                go.TestInput.Text = invalid;
                Check(go.TestInput.Text == "2" && notices.Count == 0,
                    "Unloaded GoToBar cancels invalid input without posting a global toast over the active tab: " + invalid);
            }
            go.TestClosureSubmit();
            uncached.TestInvokeGoToCallback("2");
            Check(notices.Count == 0 && uncachedNative.SelectionRevision == goSelRev && goPanel.IsOpen,
                "Unloaded retained Go To submit and outer callback reject without navigation or toast.");

            host.Core.SwitchTo(uncachedTab);
            await UntilAsync(() => uncached.IsLoaded && uncachedCore.IsLoaded && uncached.CanExecuteSourceCommand,
                "Reloading the uncached Go To tab restores live admission.");
            go.TestInput.Text = "2";
            go.TestClosureSubmit();
            Check(uncachedNative.LineFromPosition(uncachedNative.CurrentPos) == 1 && !goPanel.IsOpen,
                "Reloaded Go To resumes live line navigation.");

            // Uncached Diff switch-away (CanExecuteDiffCommand) + reload recovery + unloaded internal close.
            uncachedCore.SetTextSelectionPosition(0, 0);
            uncachedCore.TypeText("UNLOADED-DIFF-");
            Check(uncachedCore.IsDocumentModified, "Real edit seeds Diff changes for unloaded Diff admission check.");
            await uncached.OpenSideBySideDiffViewerAsync().WaitAsync(Deadline);
            Check(uncached.Mode == TextEditorMode.DiffPreview && uncached.CanExecuteDiffCommand,
                "Uncached tab publishes SideBySideDiffViewer.");
            var viewer = FeatureUI.Named<ContentPresenter>(uncached, "DiffPresenter").Content as SideBySideDiffViewer;
            Check(viewer != null, "DiffPresenter hosts live SideBySideDiffViewer.");
            var oldPane = FeatureUI.Named<TextEditorCore>(viewer, "OldEditor");
            var newPane = FeatureUI.Named<TextEditorCore>(viewer, "NewEditor");
            await UntilAsync(() => viewer.IsLoaded && oldPane.IsLoaded && newPane.IsLoaded,
                "Diff viewer and panes load before switch-away.");
            var oldFlyout = (MenuFlyout)oldPane.ContextFlyout;
            var oldCopy = (MenuFlyoutItem)oldFlyout.Items[0];
            var oldSelectAll = (MenuFlyoutItem)oldFlyout.Items[1];
            var closeButton = FeatureUI.Named<Button>(viewer, "CloseButton");
            var whitespaceToggle = FeatureUI.Named<CheckBox>(viewer, "WhitespaceToggle");
            var oldCopyAdmissions = 0;
            oldPane.TestBeforeCopyDiffSelection = () => { ++oldCopyAdmissions; return true; };
            try
            {
                oldPane.SetTextSelectionPosition(0, 1);
                host.Core.SwitchTo(otherTab);
                await UntilAsync(() => !uncached.IsLoaded && other.IsLoaded,
                    "Switching away unloads the uncached Diff tab.");
                Check(!uncached.CanExecuteOuterCommand && !uncached.CanExecuteDiffCommand &&
                    !oldPane.CanSelect && !newPane.CanSelect && uncached.Mode == TextEditorMode.DiffPreview,
                    "Unloaded Diff tab revokes CanExecuteDiffCommand and both Diff panes.");

                var oldNative = oldPane.TestFeatureNative;
                var oldSelRev = oldNative.SelectionRevision;
                var oldDocRev = oldNative.DocumentRevision;
                var expectedWsChecked = whitespaceToggle.IsChecked;
                var expectedWs = oldNative.ViewWS;
                ActivateMenuItem(oldSelectAll, log, "unloaded retained Diff SelectAll");
                ActivateMenuItem(oldCopy, log, "unloaded retained Diff Copy");
                FeatureUI.Invoke(closeButton);
                var wsPeer = FrameworkElementAutomationPeer.CreatePeerForElement(whitespaceToggle)
                    ?? new CheckBoxAutomationPeer(whitespaceToggle);
                ((IToggleProvider)wsPeer.GetPattern(PatternInterface.Toggle)).Toggle();
                await uncached.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                oldPane.SelectDiffDocument();
                oldPane.CopyDiffSelection();
                var unloadedOuterKeys = 0;
                KeyEventHandler onUnloadedKey = (_, _) => ++unloadedOuterKeys;
                uncached.KeyDown += onUnloadedKey;
                try { uncached.TestClosureForwardOuterKeyDown(); }
                finally { uncached.KeyDown -= onUnloadedKey; }
                Check(!uncached.TestClosureEscapeCommand(),
                    "Unloaded Diff tab rejects Escape through unified CanExecuteOuterCommand.");
                await uncached.ToggleDiffPreviewAsync().WaitAsync(Deadline);
                Check(unloadedOuterKeys == 0 && oldCopyAdmissions == 0 && oldNative.SelectionRevision == oldSelRev &&
                    oldNative.DocumentRevision == oldDocRev && uncached.Mode == TextEditorMode.DiffPreview &&
                    whitespaceToggle.IsChecked == expectedWsChecked && oldNative.ViewWS == expectedWs,
                    "Unloaded Diff tab rejects Escape, ToggleDiffPreviewAsync, outer KeyDown forwarding, retained Copy/SelectAll/Close/Whitespace callbacks, and Diff primitives.");

                host.Core.SwitchTo(uncachedTab);
                await UntilAsync(() => uncached.IsLoaded && uncached.CanExecuteOuterCommand &&
                    uncached.CanExecuteDiffCommand && oldPane.CanSelect && newPane.CanSelect,
                    "Reloading the Diff tab restores live Diff admission.");
                ActivateMenuItem(oldSelectAll, log, "reloaded Diff SelectAll");
                ActivateMenuItem(oldCopy, log, "reloaded Diff Copy");
                await uncached.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(oldPane.HasSelection && oldCopyAdmissions == 1,
                    "Reloaded Diff tab resumes live SelectAll and Copy admission.");

                // Structural CloseSideBySideDiffViewer remains ungated while unloaded.
                host.Core.SwitchTo(otherTab);
                await UntilAsync(() => !uncached.IsLoaded && other.IsLoaded,
                    "Diff tab unloads again before structural close verification.");
                uncached.CloseSideBySideDiffViewer();
                Check(uncached.Mode == TextEditorMode.Editing,
                    "Internal structural CloseSideBySideDiffViewer remains allowed while unloaded.");
            }
            finally
            {
                oldPane.TestBeforeCopyDiffSelection = null;
                uncached.CloseSideBySideDiffViewer();
                if (uncachedCore.IsDocumentModified) uncachedCore.Undo();
            }

            // 3. Real cache eviction resets _cachedPresentationHidden=false on Unloaded yet keeps
            //    CanExecuteOuterCommand / CanExecuteSourceCommand revoked until real reload.
            var evicted = await OpenAsync(host, "closure-evicted-md.md", Encoding.UTF8.GetBytes("# Evicted\r" + Source));
            var evictedTab = host.Core.GetTab(evicted);
            var evictedCore = evicted.TestNativeCore;
            var evictedNative = evictedCore.TestFeatureNative;
            evicted.ShowHideContentPreview();
            await MarkdownFeatureTests.CurrentAsync(evicted);
            evicted.ShowFindAndReplaceControl(false);
            var evictedFind = evicted.TestFindControl;
            await UntilAsync(() => evictedFind.IsLoaded && evicted.TestFindNotification.IsOpen,
                "Find panel loads on cached Markdown tab before eviction.");
            evictedFind.TestFindInput.Text = "needle";
            await UntilAsync(() => evictedFind.TestFindInput.Text == "needle" && evictedFind.TestClosureFindAllButton.IsEnabled,
                "Find query populates on cached Markdown tab before eviction.");
            Check(await evicted.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll) &&
                evicted.TestFindAllVisible && evicted.TestCommandFindAllResults != null,
                "Find All seeds owned results before cache eviction.");
            evictedCore.SetTextSelectionPosition(0, 4);
            var evictedMenu = (TextEditorContextFlyout)evicted.GetContextFlyout();
            evictedMenu.TestFeatureRefresh();

            for (var index = 0; index < 9; index++)
            {
                var extra = await OpenAsync(host, "closure-evict-extra-" + index + ".md",
                    Encoding.UTF8.GetBytes("# Extra " + index));
                evictedExtraTabs.Add(host.Core.GetTab(extra));
                extra.ShowHideContentPreview();
                await MarkdownFeatureTests.CurrentAsync(extra);
            }
            await UntilAsync(() => !evicted.IsLoaded && !evictedCore.IsLoaded && !evicted.TestCachedPresentationHidden,
                "Real cache eviction unloads the cached Markdown tab and clears _cachedPresentationHidden.");
            Check(!evicted.CanExecuteOuterCommand && !evicted.CanExecuteSourceCommand &&
                evicted.TestFindNotification.IsOpen && evicted.TestFindAllVisible,
                "Evicted Markdown tab keeps outer/source admission revoked even after _cachedPresentationHidden resets to false.");

            var evictedSentinel = new DataPackage();
            evictedSentinel.SetText(RetainedClipboardSentinel);
            TestClipboard.Reset();
            TestClipboard.SetContent(evictedSentinel);
            notices.Count = 0;
            var evictedDocRev = evictedNative.DocumentRevision;
            var evictedSelRev = evictedNative.SelectionRevision;
            var evictedSearchVer = evicted.TestCommandSearchVersion;
            var evictedRows = evicted.TestCommandFindAllResults;
            var evictedWrap = evictedCore.TextWrapping;

            evictedFind.TestCommandSubmit(FindAndReplaceMode.FindOnly);
            evictedFind.TestCommandSubmit(FindAndReplaceMode.FindAll);
            evictedFind.TestClosureInvokeFindAllAccelerator();
            ActivateMenuItem(evictedFind.TestMatchCase, log, "evicted stale Find MatchCase toggle");
            evicted.TestClosureFindAllRow(1);
            evicted.TestClosureFindAllClose();
            ActivateMenuItem(evictedMenu.SelectAll, log, "evicted retained context SelectAll");
            ActivateMenuItem(evictedMenu.Copy, log, "evicted retained context Copy");
            ActivateMenuItem(evictedMenu.Cut, log, "evicted retained context Cut");
            ActivateMenuItem(evictedMenu.WordWrap, log, "evicted retained context WordWrap");
            await SettleMenuActionAsync(evicted, evictedMenu);

            Check(notices.Count == 0 && evicted.GetText() == "# Evicted\r" + Source &&
                evictedNative.DocumentRevision == evictedDocRev && evictedNative.SelectionRevision == evictedSelRev &&
                evicted.TestCommandSearchVersion == evictedSearchVer &&
                ReferenceEquals(evictedRows, evicted.TestCommandFindAllResults) &&
                evicted.TestFindAllVisible && evictedCore.TextWrapping == evictedWrap &&
                !evictedFind.TestMatchCase.IsChecked && !evictedFind.TestMatchCase.IsEnabled &&
                !evictedFind.TestClosureFindAllButton.IsEnabled &&
                await TestClipboard.GetContent().GetTextAsync() == RetainedClipboardSentinel &&
                TestClipboard.FlushCount == 0,
                "Evicted cached tab rejects retained Find/FindAll/context callbacks with zero toasts, mutations, searches, or clipboard writes.");

            // Reload evicted tab without calling ShowFindAndReplaceControl or TestClosureRefreshOptionFlyout.
            host.Core.SwitchTo(evictedTab);
            await UntilAsync(() => evicted.IsLoaded && evictedCore.IsLoaded &&
                evicted.CanExecuteOuterCommand && evicted.CanExecuteSourceCommand &&
                evictedFind.TestMatchCase.IsEnabled && evictedFind.TestWholeWord.IsEnabled &&
                evictedFind.TestRegex.IsEnabled && evictedFind.TestClosureFindAllButton.IsEnabled,
                "Reloading the evicted tab restores outer/source admission and automatically recovers Find option and FindAllButton projection.");
            var beforeEvictedRecoveredFindAll = evicted.TestCommandSearchVersion;
            evictedFind.TestClosureInvokeFindAllAccelerator();
            await UntilAsync(() => evicted.TestCommandSearchVersion > beforeEvictedRecoveredFindAll &&
                evicted.TestFindAllVisible && !evicted.TestCommandFindAllRunning &&
                evicted.TestCommandFindAllResults != null,
                "Recovered Ctrl+Enter executes Find All after reload from cache eviction.");

            // Internal Hide cleanup remains allowed while unloaded.
            host.Core.SwitchTo(otherTab);
            await UntilAsync(() => !evicted.IsLoaded || !evicted.CanExecuteSourceCommand,
                "Evicted tab leaves foreground before internal Hide verification.");
            evicted.HideFindAndReplaceControl();
            Check(!evicted.TestFindNotification.IsOpen && !evicted.TestFindAllVisible,
                "Internal HideFindAndReplaceControl remains allowed on an inactive tab.");

            log.AppendLine("OBS: UnloadedAndEvictedTabAdmission verified never-loaded standalone positive, real uncached switch-away Find/GoTo/Diff/context rejection and reload recovery, real 9-tab cache eviction rejection despite cleared _cachedPresentationHidden and reload recovery, and ungated internal cleanup.");
        }
        finally
        {
            NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            TestClipboard.Reset();
            foreach (var extraTab in evictedExtraTabs)
            {
                if (host.Core.ContainsTab(extraTab))
                    await host.Page.TestCloseTabAsync(extraTab).WaitAsync(Deadline);
            }
        }
    }

    private static async Task OwnedCoreDirectPasteAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        var mdEditor = await OpenAsync(host, "closure-owned-paste-md.md", Encoding.UTF8.GetBytes(Source));
        mdEditor.ShowHideContentPreview();
        await MarkdownFeatureTests.CurrentAsync(mdEditor);
        var plainEditor = await OpenAsync(host, "closure-owned-paste-plain.txt", Encoding.UTF8.GetBytes(Source));
        var otherEditor = await OpenAsync(host, "closure-owned-paste-other.txt", Encoding.UTF8.GetBytes("other"));
        var mdTab = host.Core.GetTab(mdEditor);
        var plainTab = host.Core.GetTab(plainEditor);
        var otherTab = host.Core.GetTab(otherEditor);
        var mdCore = mdEditor.TestNativeCore;
        var mdNative = mdCore.TestFeatureNative;
        var plainCore = plainEditor.TestNativeCore;
        var plainNative = plainCore.TestFeatureNative;

        // 1. Immediate owned-core direct PastePlainTextFromWindowsClipboardAsync rejections
        //    under cached-hidden, unloaded, outer private fence, and WithWindowMoveAsync.
        host.Core.SwitchTo(mdTab);
        await UntilAsync(() => mdEditor.IsLoaded && mdCore.IsLoaded && mdEditor.CanExecuteSourceCommand,
            "Markdown tab loads before cached-hidden direct core paste rejection.");
        host.Core.SwitchTo(otherTab);
        await UntilAsync(() => !mdEditor.CanExecuteSourceCommand && mdEditor.IsLoaded && otherEditor.IsLoaded,
            "Cached Markdown tab hides while core remains CanEdit.");
        {
            var docRev = mdNative.DocumentRevision;
            var selRev = mdNative.SelectionRevision;
            var contentVer = mdCore.ContentVersion;
            var deferred = CreateDeferredTextPackage("STALE-CACHED-DIRECT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                Check(mdCore.CanEdit && !mdEditor.CanExecuteSourceCommand,
                    "Cached-hidden owned core stays CanEdit while outer source admission is revoked.");
                await mdCore.PastePlainTextFromWindowsClipboardAsync(null).WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: false, expectDataSet: false, Deadline,
                    "Cached-hidden owned core direct paste must not invoke clipboard provider.");
                Check(mdEditor.GetText() == Source &&
                    mdNative.DocumentRevision == docRev && mdNative.SelectionRevision == selRev &&
                    mdCore.ContentVersion == contentVer,
                    "Owned core direct PastePlainTextFromWindowsClipboardAsync rejects immediately while cached-hidden without reading clipboard.");
                failed = false;
            }
            finally { await deferred.CleanupAsync(null, Deadline, suppressErrors: failed); TestClipboard.Reset(); }
        }

        host.Core.SwitchTo(plainTab);
        await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded && plainEditor.CanExecuteSourceCommand,
            "Plain tab loads before unloaded direct core paste rejection.");
        host.Core.SwitchTo(otherTab);
        await UntilAsync(() => !plainEditor.IsLoaded && !plainCore.IsLoaded && otherEditor.IsLoaded,
            "Plain tab unloads before direct core paste rejection.");
        {
            var docRev = plainNative.DocumentRevision;
            var selRev = plainNative.SelectionRevision;
            var contentVer = plainCore.ContentVersion;
            var deferred = CreateDeferredTextPackage("STALE-UNLOADED-DIRECT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                Check(plainCore.CanEdit && !plainEditor.CanExecuteSourceCommand,
                    "Unloaded owned core stays CanEdit while outer source admission is revoked.");
                await plainCore.PastePlainTextFromWindowsClipboardAsync(null).WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: false, expectDataSet: false, Deadline,
                    "Unloaded owned core direct paste must not invoke clipboard provider.");
                Check(plainEditor.GetText() == Source &&
                    plainNative.DocumentRevision == docRev && plainNative.SelectionRevision == selRev &&
                    plainCore.ContentVersion == contentVer,
                    "Owned core direct PastePlainTextFromWindowsClipboardAsync rejects immediately while unloaded.");
                failed = false;
            }
            finally { await deferred.CleanupAsync(null, Deadline, suppressErrors: failed); TestClipboard.Reset(); }
        }

        host.Core.SwitchTo(plainTab);
        await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded && plainEditor.CanExecuteSourceCommand,
            "Plain tab reloads for outer-fence, move-fence, deferred, and positive direct core paste checks.");
        {
            var docRev = plainNative.DocumentRevision;
            var deferred = CreateDeferredTextPackage("STALE-OUTER-FENCE-DIRECT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                using (plainEditor.TestAcquireInputDisable())
                {
                    await plainCore.PastePlainTextFromWindowsClipboardAsync(null).WaitAsync(Deadline);
                }
                await deferred.VerifyCompletedAsync(expectRequested: false, expectDataSet: false, Deadline,
                    "Outer-fenced owned core direct paste must not invoke clipboard provider.");
                Check(plainEditor.GetText() == Source && plainNative.DocumentRevision == docRev,
                    "Owned core direct PastePlainTextFromWindowsClipboardAsync rejects under outer private fence.");
                failed = false;
            }
            finally { await deferred.CleanupAsync(null, Deadline, suppressErrors: failed); TestClipboard.Reset(); }
        }
        {
            var docRev = plainNative.DocumentRevision;
            var deferred = CreateDeferredTextPackage("STALE-MOVE-DIRECT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var failed = true;
            try
            {
                await plainEditor.WithWindowMoveAsync(async (_, _) =>
                    await plainCore.PastePlainTextFromWindowsClipboardAsync(null).WaitAsync(Deadline),
                    CancellationToken.None);
                await deferred.VerifyCompletedAsync(expectRequested: false, expectDataSet: false, Deadline,
                    "WithWindowMoveAsync owned core direct paste must not invoke clipboard provider.");
                Check(plainEditor.GetText() == Source && plainNative.DocumentRevision == docRev,
                    "Owned core direct PastePlainTextFromWindowsClipboardAsync rejects under WithWindowMoveAsync.");
                failed = false;
            }
            finally { await deferred.CleanupAsync(null, Deadline, suppressErrors: failed); TestClipboard.Reset(); }
        }

        // 2. Deferred owned-core direct paste currentness rejections across GetTextAsync():
        //    cached-hide/reshow, unload/reload, outer private fence round-trip, and public outer IsEnabled round-trip.
        host.Core.SwitchTo(mdTab);
        await UntilAsync(() => mdEditor.IsLoaded && mdCore.IsLoaded && mdEditor.CanExecuteSourceCommand,
            "Markdown tab activates for deferred direct paste cached-hide round-trip.");
        {
            mdCore.SetTextSelectionPosition(0, 0);
            var docRev = mdNative.DocumentRevision;
            var selRev = mdNative.SelectionRevision;
            var contentVer = mdCore.ContentVersion;
            var deferred = CreateDeferredTextPackage("STALE-DEFERRED-CACHED-DIRECT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var paste = mdCore.PastePlainTextFromWindowsClipboardAsync(null);
            var failed = true;
            try
            {
                await AwaitDeferredRequestAsync(deferred, paste, "Deferred owned-core direct paste cached-hide round-trip");
                host.Core.SwitchTo(otherTab);
                await UntilAsync(() => !mdEditor.CanExecuteSourceCommand && mdEditor.IsLoaded && otherEditor.IsLoaded,
                    "Cached hide interrupts deferred direct core paste.");
                host.Core.SwitchTo(mdTab);
                await UntilAsync(() => mdEditor.IsLoaded && mdEditor.CanExecuteSourceCommand,
                    "Cached reshow enters new source presentation epoch before clipboard delivery.");
                deferred.Delivered.TrySetResult();
                await paste.WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Deferred owned-core direct paste cached-hide provider completed cleanly.");
                Check(mdEditor.GetText() == Source && mdNative.DocumentRevision == docRev &&
                    mdNative.SelectionRevision == selRev && mdCore.ContentVersion == contentVer,
                    "Deferred owned-core direct paste rejects commit after cached-hide/reshow epoch change.");
                failed = false;
            }
            finally { await deferred.CleanupAsync(() => paste, Deadline, suppressErrors: failed); TestClipboard.Reset(); }
        }

        host.Core.SwitchTo(plainTab);
        await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded && plainEditor.CanExecuteSourceCommand,
            "Plain tab activates for deferred direct paste unload/outer-fence/public-disable round-trips.");
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var docRev = plainNative.DocumentRevision;
            var selRev = plainNative.SelectionRevision;
            var deferred = CreateDeferredTextPackage("STALE-DEFERRED-UNLOAD-DIRECT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var paste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
            var failed = true;
            try
            {
                await AwaitDeferredRequestAsync(deferred, paste, "Deferred owned-core direct paste unload round-trip");
                host.Core.SwitchTo(otherTab);
                await UntilAsync(() => !plainEditor.IsLoaded && !plainCore.IsLoaded && otherEditor.IsLoaded,
                    "Unload interrupts deferred direct core paste.");
                host.Core.SwitchTo(plainTab);
                await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded && plainEditor.CanExecuteSourceCommand,
                    "Reload enters new presentation/load epoch before delivery.");
                deferred.Delivered.TrySetResult();
                await paste.WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Deferred owned-core direct paste unload provider completed cleanly.");
                Check(plainEditor.GetText() == Source && plainNative.DocumentRevision == docRev &&
                    plainNative.SelectionRevision == selRev,
                    "Deferred owned-core direct paste rejects commit after unload/reload round-trip.");
                failed = false;
            }
            finally { await deferred.CleanupAsync(() => paste, Deadline, suppressErrors: failed); TestClipboard.Reset(); }
        }
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var docRev = plainNative.DocumentRevision;
            var selRev = plainNative.SelectionRevision;
            var deferred = CreateDeferredTextPackage("STALE-DEFERRED-OUTER-FENCE-DIRECT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var paste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
            var failed = true;
            try
            {
                await AwaitDeferredRequestAsync(deferred, paste, "Deferred owned-core direct paste outer-fence round-trip");
                using (plainEditor.TestAcquireInputDisable())
                    Check(!plainEditor.CanExecuteSourceCommand, "Outer private fence interrupts deferred direct core paste.");
                Check(plainEditor.CanExecuteSourceCommand, "Outer private fence release resumes admission before delivery.");
                deferred.Delivered.TrySetResult();
                await paste.WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Deferred owned-core direct paste outer-fence provider completed cleanly.");
                Check(plainEditor.GetText() == Source && plainNative.DocumentRevision == docRev &&
                    plainNative.SelectionRevision == selRev,
                    "Deferred owned-core direct paste rejects commit after outer private fence round-trip.");
                failed = false;
            }
            finally { await deferred.CleanupAsync(() => paste, Deadline, suppressErrors: failed); TestClipboard.Reset(); }
        }
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var docRev = plainNative.DocumentRevision;
            var selRev = plainNative.SelectionRevision;
            var sawFalseEdge = false;
            DependencyPropertyChangedEventHandler onEnabled = (_, e) => { if (e.NewValue is false) sawFalseEdge = true; };
            plainEditor.IsEnabledChanged += onEnabled;
            var deferred = CreateDeferredTextPackage("STALE-DEFERRED-PUBLIC-DISABLE-DIRECT-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            var paste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
            var failed = true;
            try
            {
                await AwaitDeferredRequestAsync(deferred, paste, "Deferred owned-core direct paste public-disable round-trip");
                plainEditor.IsEnabled = false;
                await UntilAsync(() => sawFalseEdge && !plainEditor.CanExecuteSourceCommand,
                    "Public outer disable delivers IsEnabledChanged(false) during deferred direct core paste.");
                plainEditor.IsEnabled = true;
                await UntilAsync(() => plainEditor.CanExecuteSourceCommand,
                    "Public outer re-enable resumes admission before delivery.");
                deferred.Delivered.TrySetResult();
                await paste.WaitAsync(Deadline);
                await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                    "Deferred owned-core direct paste public-disable provider completed cleanly.");
                Check(plainEditor.GetText() == Source && plainNative.DocumentRevision == docRev &&
                    plainNative.SelectionRevision == selRev,
                    "Deferred owned-core direct paste rejects commit after public outer disable round-trip.");
                failed = false;
            }
            finally
            {
                plainEditor.IsEnabledChanged -= onEnabled;
                plainEditor.IsEnabled = true;
                await deferred.CleanupAsync(() => paste, Deadline, suppressErrors: failed);
                TestClipboard.Reset();
            }
        }

        // 3. Admitted owned-core positive, core-only public disable/enable positive, and unowned standalone positive.
        {
            plainCore.SetTextSelectionPosition(0, 0);
            var deferred = CreateDeferredTextPackage("OWNED-LIVE-");
            TestClipboard.Reset();
            TestClipboard.SetContent(deferred.Package);
            using var probe = new PasteEnablementProbe(plainEditor, plainCore);
            await VerifyPositiveDeferredPasteAsync(
                plainEditor,
                plainCore,
                probe,
                deferred,
                startPaste: () => plainCore.PastePlainTextFromWindowsClipboardAsync(null),
                drainPaste: null,
                expectedText: "OWNED-LIVE-" + Source,
                assertionMessage: "Admitted owned-core direct PastePlainTextFromWindowsClipboardAsync commits text.");
            plainCore.Undo();
            Check(plainEditor.GetText() == Source && !plainEditor.IsModified,
                "Undo restores clean baseline after admitted owned-core direct paste.");
        }
        {
            plainCore.SetTextSelectionPosition(0, 0);
            using var probe = new PasteEnablementProbe(plainEditor, plainCore);
            plainCore.IsEnabled = false;
            var blockedDeferred = CreateDeferredTextPackage("CORE-DISABLED-");
            TestClipboard.Reset();
            TestClipboard.SetContent(blockedDeferred.Package);
            var blockedFailed = true;
            try
            {
                await plainCore.PastePlainTextFromWindowsClipboardAsync(null).WaitAsync(Deadline);
                await blockedDeferred.VerifyCompletedAsync(expectRequested: false, expectDataSet: false, Deadline,
                    "Core-only public IsEnabled=false must not invoke clipboard provider.");
                Check(plainEditor.GetText() == Source,
                    "Core-only public IsEnabled=false rejects owned-core direct paste.");
                blockedFailed = false;
            }
            finally
            {
                await blockedDeferred.CleanupAsync(null, Deadline, suppressErrors: blockedFailed);
                plainCore.ClearValue(Control.IsEnabledProperty);
                TestClipboard.Reset();
            }

            await UntilAsync(() => plainCore.IsInputEnabled && plainEditor.CanExecuteSourceCommand,
                "Clearing core-only IsEnabled restores owned-core direct paste admission.");
            var okDeferred = CreateDeferredTextPackage("CORE-REENABLED-");
            TestClipboard.Reset();
            TestClipboard.SetContent(okDeferred.Package);
            await VerifyPositiveDeferredPasteAsync(
                plainEditor,
                plainCore,
                probe,
                okDeferred,
                startPaste: () => plainCore.PastePlainTextFromWindowsClipboardAsync(null),
                drainPaste: null,
                expectedText: "CORE-REENABLED-" + Source,
                assertionMessage: "Re-enabled owned-core direct paste succeeds.",
                obsLog: log,
                obsCase: "CORE-REENABLED");
            plainCore.Undo();
            Check(plainEditor.GetText() == Source && !plainEditor.IsModified,
                "Undo restores clean baseline after re-enabled owned-core direct paste.");
        }
        await SameTurnEnablementPulsePasteStressAsync(plainEditor, plainCore, log);
        await MidFlightAndInheritedEnablementClosureAsync(host, plainEditor, plainCore, log);

        using (var standalone = new TextEditorCore())
        {
            Check(standalone.CaptureOwnerCommandAdmission == null,
                "Unowned standalone TextEditorCore has no owner admission hook.");
            standalone.SetText("solo");
            standalone.SetTextSelectionPosition(0, 0);
            using var probe = new PasteEnablementProbe(null, standalone);
            standalone.IsEnabled = false;
            var disabledDeferred = CreateDeferredTextPackage("SOLO-BLOCKED-");
            TestClipboard.Reset();
            TestClipboard.SetContent(disabledDeferred.Package);
            var disabledFailed = true;
            try
            {
                await standalone.PastePlainTextFromWindowsClipboardAsync(null).WaitAsync(Deadline);
                await disabledDeferred.VerifyCompletedAsync(expectRequested: false, expectDataSet: false, Deadline,
                    "Public core-only disable must not invoke clipboard provider on unowned standalone core.");
                Check(standalone.GetText() == "solo",
                    "Public core-only disable rejects unowned standalone direct paste.");
                disabledFailed = false;
            }
            finally
            {
                await disabledDeferred.CleanupAsync(null, Deadline, suppressErrors: disabledFailed);
                standalone.IsEnabled = true;
                TestClipboard.Reset();
            }

            var okDeferred = CreateDeferredTextPackage("SOLO-OK-");
            TestClipboard.Reset();
            TestClipboard.SetContent(okDeferred.Package);
            await VerifyPositiveDeferredPasteAsync(
                null,
                standalone,
                probe,
                okDeferred,
                startPaste: () => standalone.PastePlainTextFromWindowsClipboardAsync(null),
                drainPaste: null,
                expectedText: "SOLO-OK-solo",
                assertionMessage: "Unowned standalone TextEditorCore retains positive direct paste after public re-enable.");
        }

        // 4. Owned disposal clears CaptureOwnerCommandAdmission without disposed fallback resurrection.
        var disposableEditor = await OpenAsync(host, "closure-owned-paste-dispose.txt", Encoding.UTF8.GetBytes("dispose-target"));
        var disposableTab = host.Core.GetTab(disposableEditor);
        var disposedCore = disposableEditor.TestNativeCore;
        Check(disposedCore.CaptureOwnerCommandAdmission != null,
            "Live TextEditor wires CaptureOwnerCommandAdmission on its owned core.");
        await host.Page.TestCloseTabAsync(disposableTab).WaitAsync(Deadline);
        await disposableEditor.DisposalCompletion.WaitAsync(Deadline);
        Check(disposedCore.CaptureOwnerCommandAdmission == null && !disposedCore.IsInputEnabled && !disposedCore.CanEdit,
            "Disposing TextEditor/core unhooks CaptureOwnerCommandAdmission and keeps core retired.");
        var disposedDeferred = CreateDeferredTextPackage("DISPOSED-RESURRECT-");
        TestClipboard.Reset();
        TestClipboard.SetContent(disposedDeferred.Package);
        var disposedFailed = true;
        try
        {
            await disposedCore.PastePlainTextFromWindowsClipboardAsync(null).WaitAsync(Deadline);
            await disposedDeferred.VerifyCompletedAsync(expectRequested: false, expectDataSet: false, Deadline,
                "Disposed owned core direct paste must not invoke clipboard provider.");
            disposedFailed = false;
        }
        finally { await disposedDeferred.CleanupAsync(null, Deadline, suppressErrors: disposedFailed); TestClipboard.Reset(); }

        log.AppendLine("OBS: OwnedCoreDirectPasteAdmission verified immediate and deferred owned-core direct paste rejections across cached-hidden, unloaded, outer/move fences, public outer disable, positive admitted/core-only/unowned standalone controls, and post-disposal unhook with zero fallback resurrection.");
    }

    private static async Task FindAllButtonProjectionUnderFenceAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "closure-findall-proj.md", Encoding.UTF8.GetBytes(Source));
        editor.ShowHideContentPreview();
        await MarkdownFeatureTests.CurrentAsync(editor);
        var other = await OpenAsync(host, "closure-findall-proj-other.txt", Encoding.UTF8.GetBytes("other"));
        var editorTab = host.Core.GetTab(editor);
        var otherTab = host.Core.GetTab(other);
        var core = editor.TestNativeCore;

        host.Core.SwitchTo(editorTab);
        await UntilAsync(() => editor.IsLoaded && core.IsLoaded && editor.CanExecuteSourceCommand,
            "Markdown source tab activates for FindAllButton projection checks.");
        editor.ShowFindAndReplaceControl(false);
        var find = editor.TestFindControl;
        await UntilAsync(() => find.IsLoaded && editor.TestFindNotification.IsOpen,
            "Find panel loads for FindAllButton projection checks.");
        await SetFindInputTextAsync(find, "needle");
        Check(find.TestClosureFindAllButton.IsEnabled &&
            await editor.TestSourceFindAsync(new SearchContext("needle"), mode: FindAndReplaceMode.FindAll) &&
            editor.TestFindAllVisible && editor.TestCommandFindAllResults != null,
            "FindAllButton starts enabled with seeded Find All results.");

        var published = new List<SearchContext>();
        void OnQuery(object sender, SearchContext context) => published.Add(context);
        find.SearchQueryChanged += OnQuery;
        try
        {
            // 1. Core-only private fence: non-empty programmatic TextChanged publishes authentic query change,
            //    invalidates stale Find All rows, projects FindAllButton disabled, and auto-recovers on release.
            using (core.AcquireInputDisable())
            {
                Check(!editor.CanExecuteSourceCommand && find.IsEnabled,
                    "Core-only fence revokes owner admission while leaving sibling Find enabled.");
                await SetFindInputTextAsync(find, "alpha");
                Check(published.Count == 1 && published[0].SearchText == "alpha" &&
                    !editor.TestFindAllVisible && editor.TestCommandFindAllResults == null &&
                    !find.TestClosureFindAllButton.IsEnabled,
                    "Non-empty programmatic query under core fence publishes query change, invalidates Find All, and projects FindAllButton disabled.");
                var blockedVersion = editor.TestCommandSearchVersion;
                find.TestClosureInvokeFindAllAccelerator();
                Check(editor.TestCommandSearchVersion == blockedVersion,
                    "Ctrl+Enter remains rejected while FindAllButton is projected disabled under core fence.");
            }
            // Do NOT call ShowFindAndReplaceControl or TestClosureRefreshOptionFlyout.
            await UntilAsync(() => editor.CanExecuteSourceCommand && find.TestClosureFindAllButton.IsEnabled,
                "FindAllButton auto-recovers after core fence release without manual Opening or ShowFind.");
            var afterCoreVersion = editor.TestCommandSearchVersion;
            find.TestClosureInvokeFindAllAccelerator();
            await UntilAsync(() => editor.TestCommandSearchVersion > afterCoreVersion &&
                editor.TestFindAllVisible && !editor.TestCommandFindAllRunning &&
                editor.TestCommandFindAllResults != null,
                "Recovered Ctrl+Enter runs Find All for programmatic query 'alpha'.");

            // 2. Cached-hidden tab: programmatic option + non-empty query publishes accepted SearchContext,
            //    invalidates Find All, keeps FindAllButton disabled, and auto-recovers on return.
            host.Core.SwitchTo(otherTab);
            await UntilAsync(() => !editor.CanExecuteSourceCommand && editor.IsLoaded && other.IsLoaded,
                "Cached Markdown tab hides before fenced programmatic query/option update.");
            try
            {
                Check(find.IsEnabled, "Cached-hidden owner leaves sibling Find IsEnabled true.");
                find.TestMatchCase.IsChecked = true;
                await SetFindInputTextAsync(find, "beta");
                Check(published.Count == 2 && published[1].SearchText == "beta" && published[1].MatchCase &&
                    !editor.TestFindAllVisible && editor.TestCommandFindAllResults == null &&
                    find.TestOptionIndicatorVisible && !find.TestClosureFindAllButton.IsEnabled,
                    "Cached-hidden programmatic option+query publishes accepted SearchContext, invalidates Find All, and projects FindAllButton disabled.");
            }
            finally
            {
                host.Core.SwitchTo(editorTab);
                await UntilAsync(() => editor.IsLoaded && editor.CanExecuteSourceCommand,
                    "Returning to cached Markdown tab restores admission without manual reopen.");
            }
            await UntilAsync(() => find.TestClosureFindAllButton.IsEnabled &&
                find.TestMatchCase.IsEnabled && find.TestMatchCase.IsChecked,
                "FindAllButton and accepted MatchCase option auto-recover on cached tab return without manual Opening or ShowFind.");
            var afterCachedVersion = editor.TestCommandSearchVersion;
            find.TestClosureInvokeFindAllAccelerator();
            await UntilAsync(() => editor.TestCommandSearchVersion > afterCachedVersion &&
                editor.TestFindAllVisible && !editor.TestCommandFindAllRunning &&
                editor.TestCommandFindAllResults != null,
                "Recovered Ctrl+Enter runs Find All for programmatic query 'beta'.");

            // 3. Outer private fence: non-empty programmatic query stays disabled and auto-recovers on release.
            using (editor.TestAcquireInputDisable())
            {
                Check(!editor.CanExecuteSourceCommand, "Outer private fence revokes source admission.");
                await SetFindInputTextAsync(find, "zulu");
                Check(published.Count == 3 && published[2].SearchText == "zulu" &&
                    !editor.TestFindAllVisible && editor.TestCommandFindAllResults == null &&
                    !find.TestClosureFindAllButton.IsEnabled,
                    "Non-empty programmatic query under outer private fence publishes query change and keeps FindAllButton disabled.");
            }
            await UntilAsync(() => editor.CanExecuteSourceCommand && find.TestClosureFindAllButton.IsEnabled,
                "FindAllButton auto-recovers after outer private fence release without manual Opening or ShowFind.");

            // 4. Empty programmatic query under fence stays disabled across automatic recovery.
            using (core.AcquireInputDisable())
            {
                await SetFindInputTextAsync(find, string.Empty);
                Check(published.Count == 4 && published[3].SearchText == string.Empty &&
                    !find.TestClosureFindAllButton.IsEnabled,
                    "Empty programmatic query under fence publishes empty query and keeps FindAllButton disabled.");
            }
            await UntilAsync(() => editor.CanExecuteSourceCommand && find.TestMatchCase.IsEnabled,
                "Options recover after empty-query fence release.");
            Check(!find.TestClosureFindAllButton.IsEnabled,
                "Empty query keeps FindAllButton disabled after automatic fence recovery.");

            log.AppendLine("OBS: FindAllButtonProjectionUnderFence verified non-empty programmatic TextChanged under core fence, cached-hidden tab, and outer private fence publishes authentic SearchContext/invalidates Find All while projecting FindAllButton disabled, auto-recovers without manual Opening/ShowFind, and preserves disabled empty query.");
        }
        finally
        {
            find.SearchQueryChanged -= OnQuery;
            if (find.TestMatchCase.IsChecked) find.TestMatchCase.IsChecked = false;
            editor.HideFindAndReplaceControl();
        }
    }

    private static void RetiredConfiguration()
    {
        using var core = new TextEditorCore();
        var native = core.TestFeatureNative;
        using (core.AcquireInputDisable())
        {
            core.RightToLeftReadingOrder = true;
            core.DisplayLineNumbers = true;
            core.DisplayLineHighlighter = true;
            core.TextWrapping = TextWrapping.NoWrap;
            Check(native.Bidirectional == Bidirectional.R2l && core.DisplayLineNumbers && core.DisplayLineHighlighter && native.WrapMode == Wrap.None,
                "Live configuration setters still apply during a private input-disabled operation.");
        }
        core.Dispose();
        native.PrivateLexerCall(0x4e50000b, 0); // The real retained native owner finalizes; no private lifetime flag is assigned.
        core.RightToLeftReadingOrder = false;
        core.DisplayLineNumbers = false;
        core.DisplayLineHighlighter = false;
        core.TextWrapping = TextWrapping.Wrap;
        Check(core.DisplayLineNumbers && core.DisplayLineHighlighter && core.TextWrapping == TextWrapping.NoWrap,
            "Retired configuration setters are safe no-ops before any finalized native getter or layout access.");
    }

    private static async Task SetFindInputTextAsync(FindAndReplaceControl control, string value)
    {
        var changed = NewSignal();
        void OnChanged(object sender, TextChangedEventArgs args)
        {
            if (control.TestFindInput.Text == value) changed.TrySetResult();
        }
        control.TestFindInput.TextChanged += OnChanged;
        try
        {
            control.TestFindInput.Text = value;
            await changed.Task.WaitAsync(Deadline);
        }
        finally { control.TestFindInput.TextChanged -= OnChanged; }
    }

    private enum EnablementPulseMode
    {
        CorePublicFalseClear,
        OuterPublicFalseTrue,
        CorePrivateLease
    }

    private readonly record struct ManagedPasteScalars(
        long SourceEpoch,
        long OuterDisableGen,
        bool PresentationEverLoaded,
        bool CachedPresentationHidden,
        long InputDisableGen,
        long CoreDisableStateGen,
        long LoadGen,
        long ContentVer)
    {
        internal string Describe() =>
            $"owner(epoch={SourceEpoch}, outerDisGen={OuterDisableGen}, everLoaded={PresentationEverLoaded}, cachedHidden={CachedPresentationHidden}), " +
            $"core(inputDisGen={InputDisableGen}, disStateGen={CoreDisableStateGen}, loadGen={LoadGen}, contentVer={ContentVer})";
    }

    private static ManagedPasteScalars CaptureManagedPasteScalars(TextEditor editor, TextEditorCore core) =>
        new(
            editor.TestClosureSourcePresentationEpoch,
            editor.TestClosureOuterDisableStateGeneration,
            editor.TestClosurePresentationEverLoaded,
            editor.TestClosureCachedPresentationHidden,
            core.TestClosureInputDisableGeneration,
            core.TestClosureDisableStateGeneration,
            core.TestClosureLoadGeneration,
            core.ContentVersion);

    private static async Task SameTurnEnablementPulsePasteStressAsync(
        TextEditor plainEditor,
        TextEditorCore plainCore,
        StringBuilder log)
    {
        const int IterationsPerMode = 24;
        var modes = new (EnablementPulseMode Mode, string Label, int Iterations)[]
        {
            (EnablementPulseMode.CorePublicFalseClear, "CorePublicFalseClear", IterationsPerMode),
            (EnablementPulseMode.OuterPublicFalseTrue, "OuterPublicFalseTrue", IterationsPerMode),
            (EnablementPulseMode.CorePrivateLease, "CorePrivateLease", IterationsPerMode),
        };

        var summaries = new List<string>(modes.Length);
        var totalAttempted = 0;
        var totalPassed = 0;
        foreach (var (mode, label, iterations) in modes)
        {
            // Take one Low dispatcher turn before starting each pulse mode (observes currently
            // queued dispatcher work only, not a universal XAML/future-timer/GUI/UIA completion barrier).
            await plainEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            await UntilAsync(() => plainEditor.IsLoaded && plainCore.IsLoaded &&
                plainCore.IsInputEnabled && plainEditor.CanExecuteSourceCommand,
                $"SameTurnEnablementPulseStress[{label}] baseline editor/core must be loaded and admitted.");
            Check(plainEditor.GetText() == Source && !plainEditor.IsModified,
                $"SameTurnEnablementPulseStress[{label}] baseline text must match Source cleanly.");

            var modeStart = CaptureManagedPasteScalars(plainEditor, plainCore);
            var attempted = 0;
            var passed = 0;
            long preInputDisGenDeltaTotal = 0;
            long preSourceEpochDeltaTotal = 0;
            long preCoreDisStateGenDeltaTotal = 0;
            long postInputDisGenDeltaTotal = 0;
            long postSourceEpochDeltaTotal = 0;
            long postCoreDisStateGenDeltaTotal = 0;
            long postOuterDisGenDeltaTotal = 0;
            long postLoadGenDeltaTotal = 0;

            for (var i = 0; i < iterations; i++)
            {
                attempted++;
                var caseId = $"{label}#{i + 1}/{iterations}";
                var prefix = $"PULSE-{label}-{i + 1}-";
                var expectedText = prefix + Source;

                // Pre-pulse setup: verify admitted loaded baseline, reset caret/clipboard,
                // and pre-create BOTH deferred packages BEFORE the false pulse so no WinRT
                // DataPackage/SetDataProvider allocation runs between re-enable and paste entry.
                Check(plainEditor.IsLoaded && plainCore.IsLoaded &&
                    plainCore.IsInputEnabled && plainEditor.CanExecuteSourceCommand &&
                    plainEditor.GetText() == Source && !plainEditor.IsModified,
                    $"SameTurnEnablementPulseStress[{caseId}] editor/core was not loaded, clean, and admitted before false pulse.");
                plainCore.SetTextSelectionPosition(0, 0);
                TestClipboard.Reset();
                var blockedDeferred = CreateDeferredTextPackage($"BLOCKED-{prefix}");
                var liveDeferred = CreateDeferredTextPackage(prefix);
                TestClipboard.SetContent(blockedDeferred.Package);

                Task blockedPaste = null;
                Task livePaste = null;
                var failed = true;
                try
                {
                    var prePulse = CaptureManagedPasteScalars(plainEditor, plainCore);
                    bool blockedSyncCompleted;
                    int blockedReqDuringPulse;

                    // Same-UI-turn disable -> blocked direct paste (no provider read) -> re-enable.
                    // No WinRT event probe, no getter-heavy snapshot, no await/Until yield, and no
                    // new DataPackage/SetDataProvider between pulse and immediate fresh paste entry.
                    if (mode == EnablementPulseMode.CorePublicFalseClear)
                    {
                        plainCore.IsEnabled = false;
                        try
                        {
                            blockedPaste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
                            blockedSyncCompleted = blockedPaste.IsCompletedSuccessfully;
                            blockedReqDuringPulse = blockedDeferred.RequestCount;
                        }
                        finally
                        {
                            plainCore.ClearValue(Control.IsEnabledProperty);
                        }
                    }
                    else if (mode == EnablementPulseMode.OuterPublicFalseTrue)
                    {
                        plainEditor.IsEnabled = false;
                        try
                        {
                            blockedPaste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
                            blockedSyncCompleted = blockedPaste.IsCompletedSuccessfully;
                            blockedReqDuringPulse = blockedDeferred.RequestCount;
                        }
                        finally
                        {
                            plainEditor.IsEnabled = true;
                        }
                    }
                    else
                    {
                        using (plainCore.AcquireInputDisable())
                        {
                            blockedPaste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
                            blockedSyncCompleted = blockedPaste.IsCompletedSuccessfully;
                            blockedReqDuringPulse = blockedDeferred.RequestCount;
                        }
                    }

                    // Pure managed swap to the pre-created live deferred package (no WinRT allocation).
                    TestClipboard.SetContent(liveDeferred.Package);
                    var preEntry = CaptureManagedPasteScalars(plainEditor, plainCore);

                    if (!blockedSyncCompleted || blockedReqDuringPulse != 0)
                    {
                        var blockedAfterFull = CapturePasteGateSnapshot(plainEditor, plainCore);
                        blockedDeferred.Delivered.TrySetResult();
                        if (blockedPaste != null) await blockedPaste.WaitAsync(Deadline);
                        await blockedDeferred.WaitCompletedIfRequestedAsync(Deadline);
                        Check(false,
                            $"SameTurnEnablementPulseStress[{caseId}] classification=blocked-paste-failed-to-reject-synchronously; " +
                            $"blockedSync={blockedSyncCompleted}, blockedReqDuringPulse={blockedReqDuringPulse}, " +
                            $"blocked=[{blockedDeferred.Describe()}], prePulse=[{prePulse.Describe()}], " +
                            $"preEntry=[{preEntry.Describe()}], afterFull=[{blockedAfterFull.Describe()}]");
                    }

                    // Immediate direct paste entry in the same UI turn (keeps real CanEdit & owner checks).
                    livePaste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);

                    var requested = await AwaitDeferredRequestOrEarlyCompletionAsync(liveDeferred, livePaste);
                    if (requested)
                    {
                        liveDeferred.Delivered.TrySetResult();
                        await livePaste.WaitAsync(Deadline);
                    }

                    // Capture earliest pure managed post-paste scalars BEFORE any extra await or WinRT query.
                    var postManaged = CaptureManagedPasteScalars(plainEditor, plainCore);

                    var actual = plainEditor.GetText();
                    PasteGateSnapshot afterFull = null;
                    if (!requested || actual != expectedText || liveDeferred.ProviderError != null ||
                        blockedDeferred.RequestCount != 0 || blockedDeferred.ProviderError != null)
                    {
                        afterFull = CapturePasteGateSnapshot(plainEditor, plainCore);
                    }

                    if (!requested && liveDeferred.RequestCount > 0)
                    {
                        liveDeferred.Delivered.TrySetResult();
                    }
                    await liveDeferred.WaitCompletedIfRequestedAsync(Deadline);
                    await blockedDeferred.WaitCompletedIfRequestedAsync(Deadline);
                    var blockedOk = blockedDeferred.MatchesExpectation(expectRequested: false, expectDataSet: false);
                    var liveProviderOk = liveDeferred.MatchesExpectation(expectRequested: true, expectDataSet: true);
                    var textMatched = actual == expectedText;

                    if (!blockedOk || !requested || !liveProviderOk || !textMatched)
                    {
                        afterFull ??= CapturePasteGateSnapshot(plainEditor, plainCore);
                        var inputDisDelta = postManaged.InputDisableGen - preEntry.InputDisableGen;
                        var sourceEpochDelta = postManaged.SourceEpoch - preEntry.SourceEpoch;
                        var coreDisStateDelta = postManaged.CoreDisableStateGen - preEntry.CoreDisableStateGen;
                        var outerDisDelta = postManaged.OuterDisableGen - preEntry.OuterDisableGen;
                        var loadGenDelta = postManaged.LoadGen - preEntry.LoadGen;
                        var contentVerDelta = postManaged.ContentVer - preEntry.ContentVer;

                        string classification;
                        if (!blockedOk)
                        {
                            classification = "blocked-provider-unexpected-activity-or-error";
                        }
                        else if (liveDeferred.ProviderError != null || (requested && !liveProviderOk) ||
                            (!requested && liveDeferred.RequestCount > 0))
                        {
                            classification = "live-provider-failure";
                        }
                        else if (!requested)
                        {
                            classification = (!afterFull.CoreCanEdit || afterFull.SourceAdmitted != true)
                                ? "pre-entry-still-disabled-or-not-ready"
                                : "pre-entry-unrequested-while-ready";
                        }
                        else if (!afterFull.CoreCanEdit || afterFull.SourceAdmitted != true)
                        {
                            classification = "post-await-still-disabled-or-not-ready";
                        }
                        else if (inputDisDelta > 0 || sourceEpochDelta > 0)
                        {
                            classification = "post-await-stale-async-epoch-increment";
                        }
                        else
                        {
                            classification = "post-await-other-rejection";
                        }

                        var failureDiag =
                            $"SameTurnEnablementPulseStress[{caseId}] classification={classification}; " +
                            $"requested={requested}, liveProviderOk={liveProviderOk}, blockedOk={blockedOk}, textMatched={textMatched}, " +
                            $"actualLen={actual?.Length}, expectedLen={expectedText.Length}; " +
                            $"deltas(preEntry->postManaged: inputDisGen=+{inputDisDelta}, sourceEpoch=+{sourceEpochDelta}, " +
                            $"coreDisStateGen=+{coreDisStateDelta}, outerDisGen=+{outerDisDelta}, loadGen=+{loadGenDelta}, contentVer=+{contentVerDelta}); " +
                            $"live=[{liveDeferred.Describe()}]; blocked=[{blockedDeferred.Describe()}]; " +
                            $"prePulse=[{prePulse.Describe()}]; preEntry=[{preEntry.Describe()}]; " +
                            $"postManaged=[{postManaged.Describe()}]; afterFull=[{afterFull.Describe()}]";
                        log.AppendLine("OBS: " + failureDiag);
                        Check(false, failureDiag);
                    }

                    preInputDisGenDeltaTotal += preEntry.InputDisableGen - prePulse.InputDisableGen;
                    preSourceEpochDeltaTotal += preEntry.SourceEpoch - prePulse.SourceEpoch;
                    preCoreDisStateGenDeltaTotal += preEntry.CoreDisableStateGen - prePulse.CoreDisableStateGen;
                    postInputDisGenDeltaTotal += postManaged.InputDisableGen - preEntry.InputDisableGen;
                    postSourceEpochDeltaTotal += postManaged.SourceEpoch - preEntry.SourceEpoch;
                    postCoreDisStateGenDeltaTotal += postManaged.CoreDisableStateGen - preEntry.CoreDisableStateGen;
                    postOuterDisGenDeltaTotal += postManaged.OuterDisableGen - preEntry.OuterDisableGen;
                    postLoadGenDeltaTotal += postManaged.LoadGen - preEntry.LoadGen;

                    plainCore.Undo();
                    Check(plainEditor.GetText() == Source && !plainEditor.IsModified,
                        $"SameTurnEnablementPulseStress[{caseId}] Undo must restore clean Source baseline.");
                    failed = false;
                }
                finally
                {
                    if (failed)
                    {
                        if (mode == EnablementPulseMode.CorePublicFalseClear)
                        {
                            plainCore.ClearValue(Control.IsEnabledProperty);
                        }
                        else if (mode == EnablementPulseMode.OuterPublicFalseTrue)
                        {
                            plainEditor.IsEnabled = true;
                        }
                    }
                    await liveDeferred.CleanupAsync(livePaste != null ? () => livePaste : null, Deadline, suppressErrors: failed);
                    await blockedDeferred.CleanupAsync(blockedPaste != null ? () => blockedPaste : null, Deadline, suppressErrors: failed);
                    TestClipboard.Reset();
                }

                // Increment passed only after clean Undo oracle and clean finally settlement.
                passed++;
            }

            Check(attempted == iterations && passed == iterations,
                $"SameTurnEnablementPulseStress[{label}] completed count mismatch: attempted={attempted}, passed={passed}, expected={iterations}.");
            totalAttempted += attempted;
            totalPassed += passed;

            // Take one Low dispatcher turn before modeEnd scalar capture/return so each mode
            // symmetrically observes currently queued work from its final iteration (Low observes
            // currently queued dispatcher work only, not a universal XAML/future-timer/GUI/UIA
            // completion barrier). Per-iteration postManaged remains immediate before any extra await.
            await plainEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });

            var modeEnd = CaptureManagedPasteScalars(plainEditor, plainCore);
            summaries.Add(
                $"{label}(iters={attempted}, pass={passed}, " +
                $"preDelta[inDis=+{preInputDisGenDeltaTotal}, epoch=+{preSourceEpochDeltaTotal}, coreState=+{preCoreDisStateGenDeltaTotal}], " +
                $"postDelta[inDis=+{postInputDisGenDeltaTotal}, epoch=+{postSourceEpochDeltaTotal}, coreState=+{postCoreDisStateGenDeltaTotal}, outerState=+{postOuterDisGenDeltaTotal}, load=+{postLoadGenDeltaTotal}], " +
                $"inDis={modeStart.InputDisableGen}->{modeEnd.InputDisableGen}, epoch={modeStart.SourceEpoch}->{modeEnd.SourceEpoch})");
        }

        var expectedTotal = modes.Length * IterationsPerMode;
        Check(totalAttempted == expectedTotal && totalPassed == expectedTotal,
            $"SameTurnEnablementPulseStress total completed count mismatch: attempted={totalAttempted}, passed={totalPassed}, expected={expectedTotal}.");
        log.AppendLine(
            $"OBS: SameTurnEnablementPulsePasteStress passed all bounded iterations (total={totalPassed}/{totalAttempted}; passes do not prove causality or rule out race): " +
            string.Join("; ", summaries));
    }

    private enum HostedMidFlightPulseMode
    {
        HostedDirectCore,
        HostedCorePrivateLease,
        HostedDirectNativeView,
        HostedOuterPrivateLease,
        HostedDirectOuter,
        HostedRealAncestor,
        HostedRealAncestorKeyboard
    }

    private enum StandaloneMidFlightPulseMode
    {
        StandaloneDirectCore,
        StandaloneDirectNativeView,
        StandalonePrivateLease,
        StandaloneRealAncestor
    }

    private static async Task MidFlightAndInheritedEnablementClosureAsync(
        FeatureTestHost host,
        TextEditor plainEditor,
        TextEditorCore plainCore,
        StringBuilder log)
    {
        static bool IsLocalIsEnabledUnset(Control control) =>
            ReferenceEquals(control.ReadLocalValue(Control.IsEnabledProperty), DependencyProperty.UnsetValue);

        var plainNative = plainCore.TestFeatureNative;
        try
        {
            host.Page.IsEnabled = true;
            plainEditor.ClearValue(Control.IsEnabledProperty);
            plainCore.ClearValue(Control.IsEnabledProperty);
            plainCore.TestInputGate.ClearValue(Control.IsEnabledProperty);
            await plainEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            await UntilAsync(() => host.Page.IsEnabled && plainEditor.IsLoaded && plainCore.IsLoaded &&
                plainCore.IsInputEnabled && plainEditor.CanExecuteSourceCommand,
                "MidFlightAndInheritedEnablementClosure hosted baseline must be loaded and admitted.");
            Check(plainEditor.GetText() == Source && !plainEditor.IsModified &&
                IsLocalIsEnabledUnset(plainEditor) && IsLocalIsEnabledUnset(plainCore),
                "MidFlightAndInheritedEnablementClosure hosted baseline must be clean with unset local IsEnabled.");

            // 1. Pre-await synchronous inherited DP transition observation on real loaded MainPage -> TextEditor -> Core -> View tree.
            {
                var editorDpFalse = 0;
                var coreDpFalse = 0;
                var viewDpFalse = 0;
                var editorDpToken = plainEditor.RegisterPropertyChangedCallback(Control.IsEnabledProperty,
                    (sender, _) => { if (sender is Control c && !c.IsEnabled) editorDpFalse++; });
                var coreDpToken = plainCore.RegisterPropertyChangedCallback(Control.IsEnabledProperty,
                    (sender, _) => { if (sender is Control c && !c.IsEnabled) coreDpFalse++; });
                var viewDpToken = plainCore.TestInputGate.RegisterPropertyChangedCallback(Control.IsEnabledProperty,
                    (sender, _) => { if (sender is Control c && !c.IsEnabled) viewDpFalse++; });
                ManagedPasteScalars before;
                ManagedPasteScalars during;
                bool duringPage, duringEditor, duringCore, duringView, duringInput, duringSource;
                int duringEditorDp, duringCoreDp, duringViewDp;
                try
                {
                    before = CaptureManagedPasteScalars(plainEditor, plainCore);
                    host.Page.IsEnabled = false;
                    // Capture pure-managed scalars and callback counts BEFORE any await or re-enable.
                    during = CaptureManagedPasteScalars(plainEditor, plainCore);
                    duringEditorDp = editorDpFalse;
                    duringCoreDp = coreDpFalse;
                    duringViewDp = viewDpFalse;
                    duringPage = host.Page.IsEnabled;
                    duringEditor = plainEditor.IsEnabled;
                    duringCore = plainCore.IsEnabled;
                    duringView = plainCore.TestInputGate.IsEnabled;
                    duringInput = plainCore.IsInputEnabled;
                    duringSource = plainEditor.CanExecuteSourceCommand;
                }
                finally
                {
                    host.Page.IsEnabled = true;
                    plainEditor.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, editorDpToken);
                    plainCore.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, coreDpToken);
                    plainCore.TestInputGate.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, viewDpToken);
                }

                var epochDelta = during.SourceEpoch - before.SourceEpoch;
                var inputDisDelta = during.InputDisableGen - before.InputDisableGen;
                log.AppendLine(
                    $"OBS: InheritedSyncEnablementProbe[HostedPage] " +
                    $"sourceEpoch={before.SourceEpoch}->{during.SourceEpoch} (+{epochDelta}), " +
                    $"inputDisGen={before.InputDisableGen}->{during.InputDisableGen} (+{inputDisDelta}), " +
                    $"outerDisGen={before.OuterDisableGen}->{during.OuterDisableGen}, " +
                    $"coreDisStateGen={before.CoreDisableStateGen}->{during.CoreDisableStateGen}, " +
                    $"dpFalse(editor/core/view)={duringEditorDp}/{duringCoreDp}/{duringViewDp}, " +
                    $"effective(page/editor/core/view/input/source)={duringPage}/{duringEditor}/{duringCore}/{duringView}/{duringInput}/{duringSource}");

                Check(epochDelta > 0 && inputDisDelta > 0 &&
                    duringEditorDp > 0 && duringCoreDp > 0 && duringViewDp > 0 &&
                    !duringPage && !duringEditor && !duringCore && !duringView && !duringInput && !duringSource &&
                    during.OuterDisableGen == before.OuterDisableGen &&
                    during.CoreDisableStateGen == before.CoreDisableStateGen,
                    $"Hosted real ancestor IsEnabled=false must synchronously advance sourceEpoch/inputDisGen and fire descendant DP callbacks BEFORE any await " +
                    $"(epochDelta=+{epochDelta}, inputDisDelta=+{inputDisDelta}, dpFalse={duringEditorDp}/{duringCoreDp}/{duringViewDp}, " +
                    $"effective={duringPage}/{duringEditor}/{duringCore}/{duringView}/{duringInput}/{duringSource}).");
                Check(host.Page.IsEnabled && plainEditor.IsEnabled && plainCore.IsInputEnabled &&
                    plainEditor.CanExecuteSourceCommand && IsLocalIsEnabledUnset(plainEditor) && IsLocalIsEnabledUnset(plainCore),
                    "Restoring hosted real ancestor IsEnabled=true synchronously restores admission without latching local IsEnabled.");
            }

            // 2. Rigorous no-yield mid-flight false -> true pulse negatives on owning hosted path.
            var hostedMidFlightModes = new (HostedMidFlightPulseMode Mode, string Label)[]
            {
                (HostedMidFlightPulseMode.HostedDirectCore, "HostedDirectCore"),
                (HostedMidFlightPulseMode.HostedCorePrivateLease, "HostedCorePrivateLease"),
                (HostedMidFlightPulseMode.HostedDirectNativeView, "HostedDirectNativeView"),
                (HostedMidFlightPulseMode.HostedOuterPrivateLease, "HostedOuterPrivateLease"),
                (HostedMidFlightPulseMode.HostedDirectOuter, "HostedDirectOuter"),
                (HostedMidFlightPulseMode.HostedRealAncestor, "HostedRealAncestor"),
                (HostedMidFlightPulseMode.HostedRealAncestorKeyboard, "HostedRealAncestorKeyboard"),
            };

            foreach (var (mode, label) in hostedMidFlightModes)
            {
                plainCore.SetTextSelectionPosition(0, 0);
                var beforeDocRev = plainNative.DocumentRevision;
                var beforeSelRev = plainNative.SelectionRevision;
                var beforeContent = plainCore.ContentVersion;
                var beforeCanUndo = plainCore.CanUndo;
                var deferred = CreateDeferredTextPackage($"STALE-NOYIELD-{label}-");
                TestClipboard.Reset();
                TestClipboard.SetContent(deferred.Package);
                Task pasteTask = null;
                var failed = true;
                try
                {
                    if (mode == HostedMidFlightPulseMode.HostedRealAncestorKeyboard)
                    {
                        var beforeCmdCount = plainCore.TestClosurePasteCommandCount;
                        Check(plainCore.TestHandleCoreCommand(VirtualKey.V, VirtualKeyModifiers.Control),
                            $"No-yield mid-flight {label} Ctrl+V enters production keyboard adapter.");
                        Check(plainCore.TestClosurePasteCommandCount == beforeCmdCount + 1,
                            $"No-yield mid-flight {label} observes exact original keyboard paste Task.");
                        pasteTask = plainCore.TestClosureDrainPasteCommandsAsync();
                    }
                    else
                    {
                        pasteTask = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
                    }

                    await AwaitDeferredRequestAsync(deferred, pasteTask, $"No-yield mid-flight {label}");
                    var beforePulse = CaptureManagedPasteScalars(plainEditor, plainCore);

                    // Execute false -> true pulse in one UI turn with ZERO await/yield before clipboard delivery.
                    switch (mode)
                    {
                        case HostedMidFlightPulseMode.HostedDirectCore:
                            plainCore.IsEnabled = false;
                            try
                            {
                                Check(!plainCore.CanEdit && !plainEditor.CanExecuteSourceCommand,
                                    $"No-yield mid-flight {label} synchronously revokes core and source admission.");
                            }
                            finally { plainCore.ClearValue(Control.IsEnabledProperty); }
                            break;
                        case HostedMidFlightPulseMode.HostedCorePrivateLease:
                            using (plainCore.AcquireInputDisable())
                            {
                                Check(!plainCore.CanEdit && !plainEditor.CanExecuteSourceCommand,
                                    $"No-yield mid-flight {label} synchronously revokes core and source admission.");
                            }
                            break;
                        case HostedMidFlightPulseMode.HostedDirectNativeView:
                            plainCore.TestInputGate.IsEnabled = false;
                            try
                            {
                                Check(!plainCore.CanEdit && !plainEditor.CanExecuteSourceCommand,
                                    $"No-yield mid-flight {label} synchronously revokes core and source admission.");
                            }
                            finally { plainCore.TestInputGate.ClearValue(Control.IsEnabledProperty); }
                            break;
                        case HostedMidFlightPulseMode.HostedOuterPrivateLease:
                            using (plainEditor.TestAcquireInputDisable())
                            {
                                Check(!plainEditor.CanExecuteSourceCommand,
                                    $"No-yield mid-flight {label} synchronously revokes source admission.");
                            }
                            break;
                        case HostedMidFlightPulseMode.HostedDirectOuter:
                            plainEditor.IsEnabled = false;
                            try
                            {
                                Check(!plainEditor.CanExecuteSourceCommand && !plainCore.CanEdit,
                                    $"No-yield mid-flight {label} synchronously revokes outer and core admission.");
                            }
                            finally { plainEditor.ClearValue(Control.IsEnabledProperty); }
                            break;
                        case HostedMidFlightPulseMode.HostedRealAncestor:
                        case HostedMidFlightPulseMode.HostedRealAncestorKeyboard:
                            host.Page.IsEnabled = false;
                            try
                            {
                                Check(!host.Page.IsEnabled && !plainEditor.CanExecuteSourceCommand && !plainCore.CanEdit,
                                    $"No-yield mid-flight {label} synchronously revokes inherited outer and core admission.");
                            }
                            finally { host.Page.IsEnabled = true; }
                            break;
                    }

                    // Capture pure-managed scalars immediately after pulse BEFORE releasing clipboard delivery.
                    var afterPulse = CaptureManagedPasteScalars(plainEditor, plainCore);
                    Check(plainEditor.CanExecuteSourceCommand && plainCore.CanEdit,
                        $"No-yield mid-flight {label} synchronously restored admission before clipboard delivery.");

                    var epochDelta = afterPulse.SourceEpoch - beforePulse.SourceEpoch;
                    var inputDisDelta = afterPulse.InputDisableGen - beforePulse.InputDisableGen;
                    var coreDisDelta = afterPulse.CoreDisableStateGen - beforePulse.CoreDisableStateGen;
                    var outerDisDelta = afterPulse.OuterDisableGen - beforePulse.OuterDisableGen;
                    switch (mode)
                    {
                        case HostedMidFlightPulseMode.HostedDirectCore:
                        case HostedMidFlightPulseMode.HostedDirectNativeView:
                            Check(inputDisDelta > 0 && coreDisDelta == 0 && outerDisDelta == 0,
                                $"No-yield mid-flight {label} must advance inputDisGen synchronously before delivery (inDis=+{inputDisDelta}, coreState=+{coreDisDelta}, outerState=+{outerDisDelta}).");
                            break;
                        case HostedMidFlightPulseMode.HostedCorePrivateLease:
                            Check(coreDisDelta > 0 && inputDisDelta > 0 && outerDisDelta == 0,
                                $"No-yield mid-flight {label} must advance coreDisStateGen and inputDisGen synchronously before delivery (inDis=+{inputDisDelta}, coreState=+{coreDisDelta}).");
                            break;
                        case HostedMidFlightPulseMode.HostedOuterPrivateLease:
                            Check(outerDisDelta > 0 && epochDelta > 0 && coreDisDelta == 0,
                                $"No-yield mid-flight {label} must advance outerDisGen and sourceEpoch synchronously before delivery (epoch=+{epochDelta}, outerState=+{outerDisDelta}).");
                            break;
                        case HostedMidFlightPulseMode.HostedDirectOuter:
                        case HostedMidFlightPulseMode.HostedRealAncestor:
                        case HostedMidFlightPulseMode.HostedRealAncestorKeyboard:
                            Check(epochDelta > 0 && inputDisDelta > 0 && coreDisDelta == 0 && outerDisDelta == 0,
                                $"No-yield mid-flight {label} must advance sourceEpoch and inputDisGen synchronously before delivery (epoch=+{epochDelta}, inDis=+{inputDisDelta}).");
                            break;
                    }

                    deferred.Delivered.TrySetResult();
                    await pasteTask.WaitAsync(Deadline);
                    await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                        $"No-yield mid-flight {label} clipboard provider completed cleanly.");
                    Check(plainEditor.GetText() == Source && !plainEditor.IsModified &&
                        plainCore.CanUndo == beforeCanUndo &&
                        plainNative.DocumentRevision == beforeDocRev &&
                        plainNative.SelectionRevision == beforeSelRev &&
                        plainCore.ContentVersion == beforeContent,
                        $"No-yield mid-flight {label} must reject paste commit even before async IsEnabledChanged drains.");
                    failed = false;
                }
                finally
                {
                    host.Page.IsEnabled = true;
                    plainEditor.ClearValue(Control.IsEnabledProperty);
                    plainCore.ClearValue(Control.IsEnabledProperty);
                    plainCore.TestInputGate.ClearValue(Control.IsEnabledProperty);
                    await deferred.CleanupAsync(pasteTask != null ? () => pasteTask : null, Deadline, suppressErrors: failed);
                    TestClipboard.Reset();
                    if (failed && plainEditor.GetText() != Source) plainCore.Undo();
                }
            }

            // 3. Same-turn pre-entry real ancestor and outer private lease pulses -> immediate fresh deferred paste positives
            //    (zero WinRT event probes, zero awaits between pulse and fresh paste entry).
            foreach (var (isAncestor, label) in new[] { (true, "HostedPreEntryRealAncestor"), (false, "HostedPreEntryOuterPrivateLease") })
            {
                plainCore.SetTextSelectionPosition(0, 0);
                var beforeCanUndo = plainCore.CanUndo;
                var prefix = $"PREENTRY-{label}-";
                var expectedText = prefix + Source;
                TestClipboard.Reset();
                var blockedDeferred = CreateDeferredTextPackage($"BLOCKED-{prefix}");
                var liveDeferred = CreateDeferredTextPackage(prefix);
                TestClipboard.SetContent(blockedDeferred.Package);
                Task blockedPaste = null;
                Task livePaste = null;
                var failed = true;
                try
                {
                    var prePulse = CaptureManagedPasteScalars(plainEditor, plainCore);
                    bool blockedSyncCompleted;
                    int blockedReqDuringPulse;
                    if (isAncestor)
                    {
                        host.Page.IsEnabled = false;
                        try
                        {
                            blockedPaste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
                            blockedSyncCompleted = blockedPaste.IsCompletedSuccessfully;
                            blockedReqDuringPulse = blockedDeferred.RequestCount;
                        }
                        finally { host.Page.IsEnabled = true; }
                    }
                    else
                    {
                        using (plainEditor.TestAcquireInputDisable())
                        {
                            blockedPaste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
                            blockedSyncCompleted = blockedPaste.IsCompletedSuccessfully;
                            blockedReqDuringPulse = blockedDeferred.RequestCount;
                        }
                    }

                    TestClipboard.SetContent(liveDeferred.Package);
                    var preEntry = CaptureManagedPasteScalars(plainEditor, plainCore);
                    Check(blockedSyncCompleted && blockedReqDuringPulse == 0,
                        $"{label} blocked paste during pulse must reject synchronously without invoking provider.");
                    Check(preEntry.SourceEpoch > prePulse.SourceEpoch && preEntry.InputDisableGen > prePulse.InputDisableGen &&
                        (isAncestor ? preEntry.OuterDisableGen == prePulse.OuterDisableGen : preEntry.OuterDisableGen > prePulse.OuterDisableGen),
                        $"{label} pre-entry pulse must advance sourceEpoch/inputDisGen (and outerDisGen for lease) BEFORE fresh paste captures them.");

                    livePaste = plainCore.PastePlainTextFromWindowsClipboardAsync(null);
                    var requested = await AwaitDeferredRequestOrEarlyCompletionAsync(liveDeferred, livePaste);
                    if (requested)
                    {
                        liveDeferred.Delivered.TrySetResult();
                        await livePaste.WaitAsync(Deadline);
                    }
                    var postManaged = CaptureManagedPasteScalars(plainEditor, plainCore);
                    var actual = plainEditor.GetText();
                    if (!requested && liveDeferred.RequestCount > 0) liveDeferred.Delivered.TrySetResult();
                    await liveDeferred.WaitCompletedIfRequestedAsync(Deadline);
                    await blockedDeferred.WaitCompletedIfRequestedAsync(Deadline);

                    Check(blockedDeferred.MatchesExpectation(expectRequested: false, expectDataSet: false) &&
                        requested && liveDeferred.MatchesExpectation(expectRequested: true, expectDataSet: true) &&
                        actual == expectedText && plainEditor.IsModified && plainCore.CanUndo &&
                        postManaged.SourceEpoch == preEntry.SourceEpoch &&
                        postManaged.InputDisableGen == preEntry.InputDisableGen,
                        $"{label} fresh deferred paste after same-turn pulse must commit without stale-async revocation " +
                        $"(requested={requested}, matched={actual == expectedText}, epochDelta=+{postManaged.SourceEpoch - preEntry.SourceEpoch}, " +
                        $"inDisDelta=+{postManaged.InputDisableGen - preEntry.InputDisableGen}, live=[{liveDeferred.Describe()}]).");

                    plainCore.Undo();
                    Check(plainEditor.GetText() == Source && !plainEditor.IsModified && plainCore.CanUndo == beforeCanUndo,
                        $"{label} Undo must restore exact clean Source baseline and savepoint.");
                    failed = false;
                }
                finally
                {
                    host.Page.IsEnabled = true;
                    await liveDeferred.CleanupAsync(livePaste != null ? () => livePaste : null, Deadline, suppressErrors: failed);
                    await blockedDeferred.CleanupAsync(blockedPaste != null ? () => blockedPaste : null, Deadline, suppressErrors: failed);
                    TestClipboard.Reset();
                    if (failed && plainEditor.GetText() != Source) plainCore.Undo();
                }
            }

            // 4. Unowned standalone TextEditorCore mounted under a real loaded ContentControl ancestor
            //    (CaptureOwnerCommandAdmission == null: relies solely on TextEditorCore enablement tracking).
            var parent = host.Page.Content as Panel;
            Check(parent != null, "Production page exposes a visual Panel host for standalone loaded ancestor paste checks.");
            var probeLayer = new Grid { Width = 320, Height = 160, IsHitTestVisible = false };
            var ancestorHost = new ContentControl
            {
                IsTabStop = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            probeLayer.Children.Add(ancestorHost);
            parent.Children.Add(probeLayer);
            try
            {
                using var standalone = new TextEditorCore();
                var standaloneNative = standalone.TestFeatureNative;
                const string standaloneBase = "standalone-ancestor-base";
                Check(standalone.CaptureOwnerCommandAdmission == null && !standalone.IsLoaded,
                    "Standalone TextEditorCore starts unowned and unattached.");
                standalone.SetText(standaloneBase);
                ancestorHost.Content = standalone;
                try
                {
                    await UntilAsync(() => ancestorHost.IsLoaded && standalone.IsLoaded &&
                        standalone.TestInputGate.IsLoaded && standalone.CanEdit,
                        "Unowned standalone TextEditorCore reaches Loaded inside real ContentControl ancestor.");
                    Check(standalone.GetText() == standaloneBase && !standalone.IsDocumentModified &&
                        !standalone.CanUndo && IsLocalIsEnabledUnset(standalone),
                        "Loaded standalone TextEditorCore starts clean with unset local IsEnabled.");

                    // 4a. Pre-await synchronous inherited DP transition observation on unowned standalone loaded tree.
                    {
                        var coreDpFalse = 0;
                        var viewDpFalse = 0;
                        var coreDpToken = standalone.RegisterPropertyChangedCallback(Control.IsEnabledProperty,
                            (sender, _) => { if (sender is Control c && !c.IsEnabled) coreDpFalse++; });
                        var viewDpToken = standalone.TestInputGate.RegisterPropertyChangedCallback(Control.IsEnabledProperty,
                            (sender, _) => { if (sender is Control c && !c.IsEnabled) viewDpFalse++; });
                        long beforeGen, duringGen, beforeDisState, duringDisState;
                        bool duringAncestor, duringCore, duringView, duringInput, duringCanEdit;
                        int duringCoreDp, duringViewDp;
                        try
                        {
                            beforeGen = standalone.TestClosureInputDisableGeneration;
                            beforeDisState = standalone.TestClosureDisableStateGeneration;
                            ancestorHost.IsEnabled = false;
                            duringGen = standalone.TestClosureInputDisableGeneration;
                            duringDisState = standalone.TestClosureDisableStateGeneration;
                            duringCoreDp = coreDpFalse;
                            duringViewDp = viewDpFalse;
                            duringAncestor = ancestorHost.IsEnabled;
                            duringCore = standalone.IsEnabled;
                            duringView = standalone.TestInputGate.IsEnabled;
                            duringInput = standalone.IsInputEnabled;
                            duringCanEdit = standalone.CanEdit;
                        }
                        finally
                        {
                            ancestorHost.IsEnabled = true;
                            standalone.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, coreDpToken);
                            standalone.TestInputGate.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, viewDpToken);
                        }

                        var genDelta = duringGen - beforeGen;
                        log.AppendLine(
                            $"OBS: InheritedSyncEnablementProbe[StandaloneLoadedAncestor] " +
                            $"inputDisGen={beforeGen}->{duringGen} (+{genDelta}), disStateGen={beforeDisState}->{duringDisState}, " +
                            $"dpFalse(core/view)={duringCoreDp}/{duringViewDp}, " +
                            $"effective(ancestor/core/view/input/canEdit)={duringAncestor}/{duringCore}/{duringView}/{duringInput}/{duringCanEdit}");

                        Check(genDelta > 0 && duringCoreDp > 0 && duringViewDp > 0 &&
                            !duringAncestor && !duringCore && !duringView && !duringInput && !duringCanEdit &&
                            duringDisState == beforeDisState &&
                            ancestorHost.IsEnabled && standalone.IsInputEnabled && standalone.CanEdit &&
                            IsLocalIsEnabledUnset(standalone),
                            $"Unowned standalone loaded ancestor IsEnabled=false must synchronously advance inputDisGen and fire DP callbacks BEFORE any await " +
                            $"(genDelta=+{genDelta}, dpFalse={duringCoreDp}/{duringViewDp}).");
                    }

                    // 4b. No-yield mid-flight false -> true pulse negatives on unowned standalone loaded core.
                    var standaloneMidFlightModes = new (StandaloneMidFlightPulseMode Mode, string Label)[]
                    {
                        (StandaloneMidFlightPulseMode.StandaloneDirectCore, "StandaloneDirectCore"),
                        (StandaloneMidFlightPulseMode.StandaloneDirectNativeView, "StandaloneDirectNativeView"),
                        (StandaloneMidFlightPulseMode.StandalonePrivateLease, "StandalonePrivateLease"),
                        (StandaloneMidFlightPulseMode.StandaloneRealAncestor, "StandaloneRealAncestor"),
                    };

                    foreach (var (mode, label) in standaloneMidFlightModes)
                    {
                        standalone.SetTextSelectionPosition(0, 0);
                        var beforeDocRev = standaloneNative.DocumentRevision;
                        var beforeSelRev = standaloneNative.SelectionRevision;
                        var beforeContent = standalone.ContentVersion;
                        var deferred = CreateDeferredTextPackage($"STALE-NOYIELD-{label}-");
                        TestClipboard.Reset();
                        TestClipboard.SetContent(deferred.Package);
                        var pasteTask = standalone.PastePlainTextFromWindowsClipboardAsync(null);
                        var failed = true;
                        try
                        {
                            await AwaitDeferredRequestAsync(deferred, pasteTask, $"No-yield mid-flight {label}");
                            var beforeGen = standalone.TestClosureInputDisableGeneration;
                            var beforeDisState = standalone.TestClosureDisableStateGeneration;

                            switch (mode)
                            {
                                case StandaloneMidFlightPulseMode.StandaloneDirectCore:
                                    standalone.IsEnabled = false;
                                    try { Check(!standalone.CanEdit, $"No-yield mid-flight {label} synchronously revokes CanEdit."); }
                                    finally { standalone.ClearValue(Control.IsEnabledProperty); }
                                    break;
                                case StandaloneMidFlightPulseMode.StandaloneDirectNativeView:
                                    standalone.TestInputGate.IsEnabled = false;
                                    try { Check(!standalone.CanEdit, $"No-yield mid-flight {label} synchronously revokes CanEdit."); }
                                    finally { standalone.TestInputGate.ClearValue(Control.IsEnabledProperty); }
                                    break;
                                case StandaloneMidFlightPulseMode.StandalonePrivateLease:
                                    using (standalone.AcquireInputDisable())
                                    {
                                        Check(!standalone.CanEdit, $"No-yield mid-flight {label} synchronously revokes CanEdit.");
                                    }
                                    break;
                                case StandaloneMidFlightPulseMode.StandaloneRealAncestor:
                                    ancestorHost.IsEnabled = false;
                                    try { Check(!ancestorHost.IsEnabled && !standalone.CanEdit, $"No-yield mid-flight {label} synchronously revokes inherited CanEdit."); }
                                    finally { ancestorHost.IsEnabled = true; }
                                    break;
                            }

                            var afterGen = standalone.TestClosureInputDisableGeneration;
                            var afterDisState = standalone.TestClosureDisableStateGeneration;
                            Check(standalone.CanEdit && afterGen > beforeGen &&
                                (mode == StandaloneMidFlightPulseMode.StandalonePrivateLease ? afterDisState > beforeDisState : afterDisState == beforeDisState),
                                $"No-yield mid-flight {label} must advance generation synchronously and restore CanEdit before delivery " +
                                $"(gen=+{afterGen - beforeGen}, disState=+{afterDisState - beforeDisState}).");

                            deferred.Delivered.TrySetResult();
                            await pasteTask.WaitAsync(Deadline);
                            await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                                $"No-yield mid-flight {label} provider completed cleanly.");
                            Check(standalone.GetText() == standaloneBase && !standalone.IsDocumentModified &&
                                !standalone.CanUndo &&
                                standaloneNative.DocumentRevision == beforeDocRev &&
                                standaloneNative.SelectionRevision == beforeSelRev &&
                                standalone.ContentVersion == beforeContent,
                                $"No-yield mid-flight {label} must reject paste commit before async IsEnabledChanged drains.");
                            failed = false;
                        }
                        finally
                        {
                            ancestorHost.IsEnabled = true;
                            standalone.ClearValue(Control.IsEnabledProperty);
                            standalone.TestInputGate.ClearValue(Control.IsEnabledProperty);
                            await deferred.CleanupAsync(() => pasteTask, Deadline, suppressErrors: failed);
                            TestClipboard.Reset();
                        }
                    }

                    // 4c. Same-turn pre-entry real ancestor pulse -> immediate fresh deferred paste positive on unowned standalone loaded core.
                    {
                        standalone.SetTextSelectionPosition(0, 0);
                        const string prefix = "STANDALONE-PREENTRY-ANCESTOR-";
                        const string expectedText = prefix + standaloneBase;
                        TestClipboard.Reset();
                        var blockedDeferred = CreateDeferredTextPackage("BLOCKED-" + prefix);
                        var liveDeferred = CreateDeferredTextPackage(prefix);
                        TestClipboard.SetContent(blockedDeferred.Package);
                        Task blockedPaste = null;
                        Task livePaste = null;
                        var failed = true;
                        try
                        {
                            var prePulseGen = standalone.TestClosureInputDisableGeneration;
                            bool blockedSyncCompleted;
                            int blockedReqDuringPulse;
                            ancestorHost.IsEnabled = false;
                            try
                            {
                                blockedPaste = standalone.PastePlainTextFromWindowsClipboardAsync(null);
                                blockedSyncCompleted = blockedPaste.IsCompletedSuccessfully;
                                blockedReqDuringPulse = blockedDeferred.RequestCount;
                            }
                            finally { ancestorHost.IsEnabled = true; }

                            TestClipboard.SetContent(liveDeferred.Package);
                            var preEntryGen = standalone.TestClosureInputDisableGeneration;
                            Check(blockedSyncCompleted && blockedReqDuringPulse == 0 && preEntryGen > prePulseGen,
                                "Standalone pre-entry ancestor pulse must reject blocked paste synchronously and advance inputDisGen before fresh paste entry.");

                            livePaste = standalone.PastePlainTextFromWindowsClipboardAsync(null);
                            var requested = await AwaitDeferredRequestOrEarlyCompletionAsync(liveDeferred, livePaste);
                            if (requested)
                            {
                                liveDeferred.Delivered.TrySetResult();
                                await livePaste.WaitAsync(Deadline);
                            }
                            var postGen = standalone.TestClosureInputDisableGeneration;
                            var actual = standalone.GetText();
                            if (!requested && liveDeferred.RequestCount > 0) liveDeferred.Delivered.TrySetResult();
                            await liveDeferred.WaitCompletedIfRequestedAsync(Deadline);
                            await blockedDeferred.WaitCompletedIfRequestedAsync(Deadline);

                            Check(blockedDeferred.MatchesExpectation(expectRequested: false, expectDataSet: false) &&
                                requested && liveDeferred.MatchesExpectation(expectRequested: true, expectDataSet: true) &&
                                actual == expectedText && standalone.IsDocumentModified && standalone.CanUndo &&
                                postGen == preEntryGen,
                                $"Standalone pre-entry ancestor pulse fresh paste must commit without stale-async revocation (genDelta=+{postGen - preEntryGen}).");
                            standalone.Undo();
                            Check(standalone.GetText() == standaloneBase && !standalone.IsDocumentModified && !standalone.CanUndo,
                                "Standalone Undo must restore exact baseline and clean savepoint.");
                            failed = false;
                        }
                        finally
                        {
                            ancestorHost.IsEnabled = true;
                            await liveDeferred.CleanupAsync(livePaste != null ? () => livePaste : null, Deadline, suppressErrors: failed);
                            await blockedDeferred.CleanupAsync(blockedPaste != null ? () => blockedPaste : null, Deadline, suppressErrors: failed);
                            TestClipboard.Reset();
                        }
                    }
                }
                finally { ancestorHost.Content = null; }
            }
            finally
            {
                ancestorHost.Content = null;
                probeLayer.Children.Clear();
                parent.Children.Remove(probeLayer);
            }

            // 5. Never-loaded unattached standalone TextEditorCore: no-yield mid-flight negative + same-turn pre-entry positive.
            using (var neverLoaded = new TextEditorCore())
            {
                var neverLoadedNative = neverLoaded.TestFeatureNative;
                const string neverLoadedBase = "never-loaded-pulse-base";
                Check(!neverLoaded.IsLoaded && neverLoaded.CaptureOwnerCommandAdmission == null,
                    "Never-loaded standalone TextEditorCore starts unattached and unowned.");
                neverLoaded.SetText(neverLoadedBase);

                // 5a. No-yield mid-flight direct core false -> ClearValue negative.
                {
                    neverLoaded.SetTextSelectionPosition(0, 0);
                    var beforeDocRev = neverLoadedNative.DocumentRevision;
                    var beforeSelRev = neverLoadedNative.SelectionRevision;
                    var beforeContent = neverLoaded.ContentVersion;
                    var deferred = CreateDeferredTextPackage("STALE-NEVERLOADED-MIDFLIGHT-");
                    TestClipboard.Reset();
                    TestClipboard.SetContent(deferred.Package);
                    var pasteTask = neverLoaded.PastePlainTextFromWindowsClipboardAsync(null);
                    var failed = true;
                    try
                    {
                        await AwaitDeferredRequestAsync(deferred, pasteTask, "Never-loaded no-yield mid-flight direct core");
                        var beforeGen = neverLoaded.TestClosureInputDisableGeneration;
                        neverLoaded.IsEnabled = false;
                        try { Check(!neverLoaded.CanEdit, "Never-loaded direct core disable revokes CanEdit synchronously."); }
                        finally { neverLoaded.ClearValue(Control.IsEnabledProperty); }
                        var afterGen = neverLoaded.TestClosureInputDisableGeneration;
                        Check(neverLoaded.CanEdit && afterGen > beforeGen,
                            $"Never-loaded direct core pulse must advance inputDisGen synchronously before delivery (gen=+{afterGen - beforeGen}).");
                        deferred.Delivered.TrySetResult();
                        await pasteTask.WaitAsync(Deadline);
                        await deferred.VerifyCompletedAsync(expectRequested: true, expectDataSet: true, Deadline,
                            "Never-loaded no-yield mid-flight provider completed cleanly.");
                        Check(neverLoaded.GetText() == neverLoadedBase && !neverLoaded.IsDocumentModified &&
                            !neverLoaded.CanUndo &&
                            neverLoadedNative.DocumentRevision == beforeDocRev &&
                            neverLoadedNative.SelectionRevision == beforeSelRev &&
                            neverLoaded.ContentVersion == beforeContent,
                            "Never-loaded no-yield mid-flight direct core pulse must reject paste commit.");
                        failed = false;
                    }
                    finally
                    {
                        neverLoaded.ClearValue(Control.IsEnabledProperty);
                        await deferred.CleanupAsync(() => pasteTask, Deadline, suppressErrors: failed);
                        TestClipboard.Reset();
                    }
                }

                // 5b. Same-turn pre-entry direct core false -> ClearValue -> immediate fresh deferred paste positive.
                {
                    neverLoaded.SetTextSelectionPosition(0, 0);
                    const string prefix = "NEVERLOADED-PREENTRY-";
                    const string expectedText = prefix + neverLoadedBase;
                    TestClipboard.Reset();
                    var blockedDeferred = CreateDeferredTextPackage("BLOCKED-" + prefix);
                    var liveDeferred = CreateDeferredTextPackage(prefix);
                    TestClipboard.SetContent(blockedDeferred.Package);
                    Task blockedPaste = null;
                    Task livePaste = null;
                    var failed = true;
                    try
                    {
                        var prePulseGen = neverLoaded.TestClosureInputDisableGeneration;
                        bool blockedSyncCompleted;
                        int blockedReqDuringPulse;
                        neverLoaded.IsEnabled = false;
                        try
                        {
                            blockedPaste = neverLoaded.PastePlainTextFromWindowsClipboardAsync(null);
                            blockedSyncCompleted = blockedPaste.IsCompletedSuccessfully;
                            blockedReqDuringPulse = blockedDeferred.RequestCount;
                        }
                        finally { neverLoaded.ClearValue(Control.IsEnabledProperty); }

                        TestClipboard.SetContent(liveDeferred.Package);
                        var preEntryGen = neverLoaded.TestClosureInputDisableGeneration;
                        Check(blockedSyncCompleted && blockedReqDuringPulse == 0 && preEntryGen > prePulseGen,
                            "Never-loaded pre-entry pulse must reject blocked paste synchronously and advance inputDisGen before fresh paste entry.");

                        livePaste = neverLoaded.PastePlainTextFromWindowsClipboardAsync(null);
                        var requested = await AwaitDeferredRequestOrEarlyCompletionAsync(liveDeferred, livePaste);
                        if (requested)
                        {
                            liveDeferred.Delivered.TrySetResult();
                            await livePaste.WaitAsync(Deadline);
                        }
                        var postGen = neverLoaded.TestClosureInputDisableGeneration;
                        var actual = neverLoaded.GetText();
                        if (!requested && liveDeferred.RequestCount > 0) liveDeferred.Delivered.TrySetResult();
                        await liveDeferred.WaitCompletedIfRequestedAsync(Deadline);
                        await blockedDeferred.WaitCompletedIfRequestedAsync(Deadline);

                        Check(blockedDeferred.MatchesExpectation(expectRequested: false, expectDataSet: false) &&
                            requested && liveDeferred.MatchesExpectation(expectRequested: true, expectDataSet: true) &&
                            actual == expectedText && neverLoaded.IsDocumentModified && neverLoaded.CanUndo &&
                            postGen == preEntryGen,
                            $"Never-loaded pre-entry pulse fresh paste must commit without stale-async revocation (genDelta=+{postGen - preEntryGen}).");
                        neverLoaded.Undo();
                        Check(neverLoaded.GetText() == neverLoadedBase && !neverLoaded.IsDocumentModified && !neverLoaded.CanUndo,
                            "Never-loaded Undo must restore exact baseline and clean savepoint.");
                        failed = false;
                    }
                    finally
                    {
                        neverLoaded.ClearValue(Control.IsEnabledProperty);
                        await liveDeferred.CleanupAsync(livePaste != null ? () => livePaste : null, Deadline, suppressErrors: failed);
                        await blockedDeferred.CleanupAsync(blockedPaste != null ? () => blockedPaste : null, Deadline, suppressErrors: failed);
                        TestClipboard.Reset();
                    }
                }
            }

            await plainEditor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(host.Page.IsEnabled && plainEditor.IsLoaded && plainCore.IsLoaded &&
                plainEditor.CanExecuteSourceCommand && plainCore.CanEdit &&
                plainEditor.GetText() == Source && !plainEditor.IsModified &&
                IsLocalIsEnabledUnset(plainEditor) && IsLocalIsEnabledUnset(plainCore),
                "MidFlightAndInheritedEnablementClosure restores clean hosted state.");
            log.AppendLine("OBS: MidFlightAndInheritedEnablementClosure verified pre-await synchronous inherited DP transitions on hosted MainPage and unowned standalone loaded ancestor trees, no-yield mid-flight false->true rejections (direct core, core private lease, direct native view, outer private lease, direct outer, hosted/keyboard/standalone real ancestor, never-loaded core), and same-turn pre-entry ancestor/outer-lease/never-loaded deferred paste positives with Undo/savepoint/provider verification.");
        }
        finally
        {
            host.Page.IsEnabled = true;
            plainEditor.ClearValue(Control.IsEnabledProperty);
            plainCore.ClearValue(Control.IsEnabledProperty);
            plainCore.TestInputGate.ClearValue(Control.IsEnabledProperty);
            TestClipboard.Reset();
        }
    }

    private static DeferredTextPackage CreateDeferredTextPackage(string text, bool failProvider = false) =>
        new(text, failProvider);

    private static async Task<bool> AwaitDeferredRequestOrEarlyCompletionAsync(DeferredTextPackage deferred, Task paste)
    {
        if (paste == null)
        {
            await deferred.Requested.Task.WaitAsync(Deadline);
            return true;
        }

        await Task.WhenAny(deferred.Requested.Task, paste).WaitAsync(Deadline);
        if (paste.IsFaulted || paste.IsCanceled)
        {
            await paste;
        }
        return deferred.Requested.Task.IsCompleted;
    }

    private static async Task AwaitDeferredRequestAsync(DeferredTextPackage deferred, Task paste, string context)
    {
        var requested = await AwaitDeferredRequestOrEarlyCompletionAsync(deferred, paste);
        if (!requested)
        {
            if (deferred.RequestCount > 0) deferred.Delivered.TrySetResult();
            await deferred.WaitCompletedIfRequestedAsync(Deadline);
            Check(false, $"{context} finished without requesting clipboard provider [{deferred.Describe()}]");
        }
        if (deferred.ProviderError != null)
        {
            deferred.Delivered.TrySetResult();
            await deferred.WaitCompletedIfRequestedAsync(Deadline);
            Check(false, $"{context} clipboard provider failed before delivery [{deferred.Describe()}]");
        }
    }

    private static async Task VerifyPositiveDeferredPasteAsync(
        TextEditor editor,
        TextEditorCore core,
        PasteEnablementProbe probe,
        DeferredTextPackage deferred,
        Func<Task> startPaste,
        Func<Task> drainPaste,
        string expectedText,
        string assertionMessage,
        StringBuilder obsLog = null,
        string obsCase = null)
    {
        var before = CapturePasteGateSnapshot(editor, core);
        var preEvents = probe.Snapshot();
        Task paste = null;
        var failed = true;
        try
        {
            paste = startPaste();
            var requested = await AwaitDeferredRequestOrEarlyCompletionAsync(deferred, paste);

            if (requested)
            {
                deferred.Delivered.TrySetResult();
                await (paste ?? drainPaste()).WaitAsync(Deadline);
            }

            // Capture the earliest observable post-paste snapshot immediately after paste
            // finishes, before any additional await (such as deferred.Completed) can yield
            // to the UI dispatcher and contaminate the causality tuple.
            var after = CapturePasteGateSnapshot(editor, core);
            var postEvents = probe.Snapshot();
            var actual = editor != null ? editor.GetText() : core.GetText();

            // Verify provider completion separately after the earliest post-paste capture.
            if (!requested && deferred.RequestCount > 0) deferred.Delivered.TrySetResult();
            await deferred.WaitCompletedIfRequestedAsync(Deadline);
            var providerOk = deferred.MatchesExpectation(expectRequested: true, expectDataSet: true);
            var textMatched = actual == expectedText;
            var diag = FormatPasteDiagnostics(deferred, before, after, preEvents, postEvents, actual, expectedText);
            if (obsLog != null && obsCase != null)
            {
                obsLog.AppendLine($"OBS: OwnedCoreDirectPasteDiag case={obsCase} matched={textMatched} providerOk={providerOk} requested={requested}; {diag}");
            }
            Check(deferred.ProviderError == null, $"{assertionMessage} Clipboard provider failed. {diag}");
            Check(requested, $"{assertionMessage} Paste completed without requesting clipboard provider. {diag}");
            Check(providerOk, $"{assertionMessage} Clipboard provider did not complete with expected data. {diag}");
            Check(textMatched, $"{assertionMessage} {diag}");
            failed = false;
        }
        finally
        {
            await deferred.CleanupAsync(paste != null ? () => paste : drainPaste, Deadline, suppressErrors: failed);
            TestClipboard.Reset();
        }
    }

    private sealed class DeferredTextPackage
    {
        private int _requestCount;
        private int _dataSet;
        private Exception _providerError;

        internal DeferredTextPackage(string text, bool failProvider = false)
        {
            Requested = NewSignal();
            Delivered = NewSignal();
            Completed = NewSignal();
            Package = new DataPackage();
            Package.SetDataProvider(StandardDataFormats.Text, async request =>
            {
                Interlocked.Increment(ref _requestCount);
                DataProviderDeferral deferral = null;
                try
                {
                    deferral = request.GetDeferral();
                    Requested.TrySetResult();
                    await Delivered.Task;
                    if (!failProvider)
                    {
                        request.SetData(text);
                        Volatile.Write(ref _dataSet, 1);
                    }
                }
                catch (Exception error)
                {
                    Interlocked.CompareExchange(ref _providerError, error, null);
                }
                finally
                {
                    try { deferral?.Complete(); }
                    catch (Exception error) { Interlocked.CompareExchange(ref _providerError, error, null); }
                    finally
                    {
                        Requested.TrySetResult();
                        Completed.TrySetResult();
                    }
                }
            });
        }

        internal DataPackage Package { get; }
        internal TaskCompletionSource Requested { get; }
        internal TaskCompletionSource Delivered { get; }
        internal TaskCompletionSource Completed { get; }
        internal int RequestCount => Volatile.Read(ref _requestCount);
        internal bool DataSet => Volatile.Read(ref _dataSet) != 0;
        internal Exception ProviderError => Volatile.Read(ref _providerError);

        internal bool MatchesExpectation(bool expectRequested, bool expectDataSet) =>
            ProviderError == null &&
            RequestCount == (expectRequested ? 1 : 0) &&
            Requested.Task.IsCompleted == expectRequested &&
            DataSet == (expectRequested && expectDataSet) &&
            (!expectRequested || Completed.Task.IsCompleted);

        internal async Task WaitCompletedIfRequestedAsync(TimeSpan deadline)
        {
            if (RequestCount > 0) await Completed.Task.WaitAsync(deadline);
        }

        internal async Task VerifyCompletedAsync(bool expectRequested, bool expectDataSet, TimeSpan deadline, string context)
        {
            await WaitCompletedIfRequestedAsync(deadline);
            Check(MatchesExpectation(expectRequested, expectDataSet),
                $"{context} (expected req={(expectRequested ? 1 : 0)}, dataSet={expectRequested && expectDataSet}) [{Describe()}]");
        }

        internal async Task CleanupAsync(Func<Task> drainPaste, TimeSpan deadline, bool suppressErrors)
        {
            Delivered.TrySetResult();
            if (suppressErrors)
            {
                if (drainPaste != null)
                {
                    try { await drainPaste().WaitAsync(deadline); } catch { }
                }
                if (RequestCount > 0)
                {
                    try { await Completed.Task.WaitAsync(deadline); } catch { }
                }
                return;
            }
            if (drainPaste != null) await drainPaste().WaitAsync(deadline);
            if (RequestCount > 0) await Completed.Task.WaitAsync(deadline);
        }

        internal string Describe()
        {
            var error = ProviderError;
            var errorText = error == null ? "none" : $"{error.GetType().Name}(0x{error.HResult:X8}):{error.Message}";
            return $"provider(reqCount={RequestCount}, req={Requested.Task.IsCompleted}, del={Delivered.Task.IsCompleted}, dataSet={DataSet}, done={Completed.Task.IsCompleted}, err={errorText}), " +
                $"clipboard(samePkg={ReferenceEquals(TestClipboard.CurrentPackage, Package)}, useSystem={TestClipboard.UseSystemClipboard})";
        }
    }

    private sealed record PasteGateSnapshot(
        bool? EditorLoaded, bool? EditorEverLoaded, bool? EditorCachedHidden, bool? EditorEnabled,
        bool? OuterAdmitted, bool? SourceAdmitted, long? SourceEpoch, long? OuterDisableGen,
        bool CoreLoaded, bool CoreEnabled, bool CoreInputEnabled, bool CoreCanEdit,
        ulong AttachGen, ulong DocRev, ulong SelRev, long ContentVer,
        long LoadGen, long CoreDisableStateGen, long InputDisableGen)
    {
        internal string Describe() =>
            $"owner(loaded={EditorLoaded}, everLoaded={EditorEverLoaded}, cachedHidden={EditorCachedHidden}, enabled={EditorEnabled}, outer={OuterAdmitted}, source={SourceAdmitted}, epoch={SourceEpoch}, outerDisGen={OuterDisableGen}), " +
            $"core(loaded={CoreLoaded}, enabled={CoreEnabled}, inputEnabled={CoreInputEnabled}, canEdit={CoreCanEdit}, attach={AttachGen}, docRev={DocRev}, selRev={SelRev}, contentVer={ContentVer}, loadGen={LoadGen}, disStateGen={CoreDisableStateGen}, inputDisGen={InputDisableGen})";
    }

    private static PasteGateSnapshot CapturePasteGateSnapshot(TextEditor editor, TextEditorCore core)
    {
        var native = core.TestFeatureNative;
        return new(
            editor?.IsLoaded, editor?.TestClosurePresentationEverLoaded, editor?.TestClosureCachedPresentationHidden, editor?.IsEnabled,
            editor?.CanExecuteOuterCommand, editor?.CanExecuteSourceCommand, editor?.TestClosureSourcePresentationEpoch, editor?.TestClosureOuterDisableStateGeneration,
            core.IsLoaded, core.IsEnabled, core.IsInputEnabled, core.CanEdit,
            core.TestClosureDocumentAttachmentGeneration, native.DocumentRevision, native.SelectionRevision, core.ContentVersion,
            core.TestClosureLoadGeneration, core.TestClosureDisableStateGeneration, core.TestClosureInputDisableGeneration);
    }

    private sealed partial class PasteEnablementProbe : IDisposable
    {
        private readonly TextEditor _editor;
        private readonly TextEditorCore _core;
        private readonly Control _view;
        private int _editorFalse, _editorTrue, _coreFalse, _coreTrue, _viewFalse, _viewTrue;

        internal PasteEnablementProbe(TextEditor editor, TextEditorCore core)
        {
            _editor = editor;
            _core = core;
            _view = core.TestInputGate;
            if (_editor != null) _editor.IsEnabledChanged += OnEditorChanged;
            _core.IsEnabledChanged += OnCoreChanged;
            _view.IsEnabledChanged += OnViewChanged;
        }

        private void OnEditorChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is false) ++_editorFalse; else ++_editorTrue;
        }

        private void OnCoreChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is false) ++_coreFalse; else ++_coreTrue;
        }

        private void OnViewChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is false) ++_viewFalse; else ++_viewTrue;
        }

        internal string Snapshot() =>
            $"editorF/T={_editorFalse}/{_editorTrue}, coreF/T={_coreFalse}/{_coreTrue}, viewF/T={_viewFalse}/{_viewTrue}";

        public void Dispose()
        {
            if (_editor != null) _editor.IsEnabledChanged -= OnEditorChanged;
            _core.IsEnabledChanged -= OnCoreChanged;
            _view.IsEnabledChanged -= OnViewChanged;
        }
    }

    private static string FormatPasteDiagnostics(
        DeferredTextPackage deferred,
        PasteGateSnapshot before,
        PasteGateSnapshot after,
        string preEvents,
        string postEvents,
        string actualText,
        string expectedText) =>
        $"[{deferred.Describe()}; actualLen={actualText?.Length}, expectedLen={expectedText?.Length}; " +
        $"eventsPre({preEvents}) -> eventsPost({postEvents}); " +
        $"before({before.Describe()}); after({after.Describe()})]";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Notices : INotificationDelegate
    {
        internal int Count;
        public void PostNotification(string message, int duration) => ++Count;
    }
}
