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
using Notepads.Markdown;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.Markdown;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Theming;
using NotepadsWorkspaceTests;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Markup;
using Windows.UI.Xaml.Media;
using Windows.UI.ViewManagement;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class MarkdownFeatureTests
{
    internal static async Task RunCacheLifecycleAsync(StringBuilder log)
    {
        await ExplicitReopenAsync(log);
        await ExplicitReopenThemeAsync(log);
        await LifecycleAsync(log);
        await ClosingActiveCacheEntryAsync(log);
        await CachedStaleUnloadedAsync(log);
        await NoteExtensionPreferencesAsync(log);
        await FailedNoteAdmissionsAsync(log);
        await NativeTerminalNoteAdmissionsAsync(log);
        await SynchronousNoteRefundRefillAsync(log);
    }

    private static async Task ExplicitReopenThemeAsync(StringBuilder log)
    {
        var originalTheme = ThemeSettingsService.ThemeMode;
        var originalWindowsTheme = ThemeSettingsService.UseWindowsTheme;
        await using var host = await FeatureTestHost.CreateAsync();
        const string source = "# Cached theme\r\rThe same preview follows its owning editor's effective theme.";
        try
        {
            var editor = await OpenAsync(host, "reopen-theme.md", Encoding.UTF8.GetBytes(source));
            editor.ShowHideContentPreview();
            var extension = await CurrentAsync(editor);
            var view = extension.PreviewView;
            var submissions = extension.SourceSession.FullSubmissions;
            editor.ShowHideContentPreview();
            await extension.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Check(editor.TestHasMarkdownReopenEntry, "The theme regression actually admits the explicit reopen cache.");
            editor.ShowHideContentPreview();
            Check(ReferenceEquals(await CurrentAsync(editor), extension), "The theme regression reattaches the same cached owner.");

            var target = host.Page.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            var generation = view.ThemeGeneration;
            ThemeSettingsService.SetTheme(target);
            await UntilAsync(() => extension.ActualTheme == target && view.ThemeGeneration > generation &&
                view.IsSurfaceReady && extension.SourceSession.IsCurrent,
                "A theme change after an actual cache hit reaches the same live native preview.");
            await CurrentAsync(editor);

            editor.ShowHideContentPreview();
            await extension.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            generation = view.ThemeGeneration;
            target = target == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            ThemeSettingsService.SetTheme(target);
            await editor.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            Check(view.ThemeGeneration == generation && editor.TestHasMarkdownReopenEntry && !extension.TestIsActive,
                "Changing theme while dormant does not restart or repaint the retained preview.");
            editor.ShowHideContentPreview();
            Check(ReferenceEquals(await CurrentAsync(editor), extension), "Dormant theme changes preserve the same cached owner.");
            await UntilAsync(() => extension.ActualTheme == target && view.ThemeGeneration > generation &&
                view.IsSurfaceReady && extension.SourceSession.IsCurrent,
                "Explicit reopen applies the latest inherited theme after a dormant change.");
            Check(ReferenceEquals(view, extension.PreviewView) && editor.GetText() == source &&
                extension.SourceSession.FullSubmissions == submissions,
                "Theme reconciliation preserves native view identity, exact source and the accepted model without recopying it.");
            log.AppendLine("PASS: Markdown.ExplicitReopenTheme — live and dormant theme changes after real cache hits converge on the same native view; dormant changes do no hidden work or source resubmission.");
        }
        finally { ThemeSettingsService.SetTheme(originalWindowsTheme ? ElementTheme.Default : originalTheme); }
    }

    private static async Task CachedStaleUnloadedAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var first = await OpenAsync(host, "stale-unloaded.md", Encoding.UTF8.GetBytes("# First\r\rOriginal body."));
        var firstTab = host.Core.GetSelectedTab();
        first.ShowHideContentPreview();
        var extension = await CurrentAsync(first);
        var second = await OpenAsync(host, "stale-unloaded-other.md", Encoding.UTF8.GetBytes("# Other"));
        var secondTab = host.Core.GetSelectedTab();
        second.ShowHideContentPreview();
        await CurrentAsync(second);
        host.Core.SwitchTo(firstTab);
        await CurrentAsync(first);
        extension.TestDeliverStaleUnloaded();
        host.Core.SwitchTo(secondTab);
        await extension.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
        Check(extension.IsLoaded && extension.PreviewView.IsLoaded && !extension.TestIsActive &&
            extension.PreviewView.Visibility == Visibility.Collapsed,
            "A stale unload is reconciled while the same cached owner remains loaded and hidden.");
        host.Core.SwitchTo(firstTab);
        Check(ReferenceEquals(await CurrentAsync(first), extension) && extension.TestIsActive,
            "Showing the loaded cache entry revives the source owner without another Loaded event.");
        var revision = extension.SourceSession.AcceptedRevision;
        var native = first.TestNativeCore.TestFeatureNative;
        native.SetSel(native.Length, native.Length);
        first.TypeText(" Updated after cached return.");
        await CurrentAsync(first);
        Check(extension.SourceSession.AcceptedRevision > revision &&
            extension.PreviewView.DisplayedText.Contains("Updated after cached return.", StringComparison.Ordinal),
            "The revived cached source accepts and renders a subsequent real edit.");
        log.AppendLine("PASS: Markdown.CachedStaleUnload — stale unload, cached hide, low-priority reconciliation and show preserve live source updates.");
    }

    private static async Task ExplicitReopenAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var text = "# Reopen\r\r" +
            string.Join("\r\r", Enumerable.Range(1, 180).Select(index => $"reopen paragraph {index}"));
        var editor = await OpenAsync(host, "explicit-reopen.md", Encoding.UTF8.GetBytes(text));
        editor.ShowHideContentPreview();
        var extension = await CurrentAsync(editor);
        var session = extension.SourceSession;
        var counters = (session.AcceptedRevision, session.FullSubmissions, session.DeltaSubmissions, session.CopiedBytes);
        extension.FollowSource = false;
        editor.ShowHideContentPreview();
        await extension.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        Check(editor.TestHasMarkdownReopenEntry && !editor.TestMarkdownPanelOpen &&
            !extension.IsExtensionEnabled && !session.IsCurrent &&
            extension.PreviewView.IsCachedPresentationSuspended && extension.PreviewView.HasCachedDocument,
            "Explicit close retains one suspended model without an enabled source session.");
        await Task.Delay(170);
        Check(counters == (session.AcceptedRevision, session.FullSubmissions, session.DeltaSubmissions, session.CopiedBytes),
            "A dormant preview does not copy or submit source in the background.");
        var native = editor.TestNativeCore.TestFeatureNative;
        native.FirstVisibleLine = 120;
        await UntilAsync(() => native.FirstVisibleLine == 120,
            "The closed preview's source moves to a different viewport.");
        editor.ShowHideContentPreview();
        var reopened = await CurrentAsync(editor);
        await UntilAsync(() => reopened.PreviewView.Opacity == 1 && reopened.PreviewView.IsEnabled &&
            reopened.PreviewView.GetViewportAnchor().PreviewUtf16Offset > 0,
            "Explicit reopen reveals the current source viewport instead of the old reading position.");
        Check(ReferenceEquals(reopened, extension) && !editor.TestHasMarkdownReopenEntry && reopened.FollowSource &&
            counters == (session.AcceptedRevision, session.FullSubmissions, session.DeltaSubmissions, session.CopiedBytes),
            "An unchanged explicit reopen reuses its model with no copy, full submission or delta and resets follow.");

        editor.ShowHideContentPreview();
        await reopened.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        var editAt = text.IndexOf("reopen paragraph 1", StringComparison.Ordinal);
        native.SetSel(editAt, editAt + 1);
        editor.TypeText("R");
        editor.ShowHideContentPreview();
        var edited = await CurrentAsync(editor);
        await reopened.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        Check(!ReferenceEquals(edited, reopened) && edited.SourceSession.FullSubmissions == 1 &&
            !reopened.PreviewView.GetSourceState().HasSource &&
            edited.PreviewView.DisplayedText.Contains("Reopen paragraph 1", StringComparison.Ordinal),
            "A hidden same-length edit rejects and discards the old source before one fresh full submission.");
        await CompareFullSyncAsync(host, editor, "same-length hidden reopen edit", log);

        var originalStyle = ApplicationPreferences.MarkdownFrontMatterView;
        try
        {
            editor.ShowHideContentPreview();
            await edited.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            ApplicationPreferences.MarkdownFrontMatterView = originalStyle == MarkdownFrontMatterStyle.Hide
                ? MarkdownFrontMatterStyle.Table : MarkdownFrontMatterStyle.Hide;
            editor.ShowHideContentPreview();
            var styled = await CurrentAsync(editor);
            await edited.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!ReferenceEquals(styled, edited) && styled.SourceSession.FullSubmissions == 1 &&
                styled.SourceSession.AcceptedExtensions == styled.SourceSession.Extensions,
                "A changed parse setting rejects the dormant model and submits the current extensions once.");
            editor.ShowHideContentPreview();
            await styled.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            var second = await OpenAsync(host, "second-reopen.md", Encoding.UTF8.GetBytes("# Second reopen"));
            second.ShowHideContentPreview();
            var secondPreview = await CurrentAsync(second);
            second.ShowHideContentPreview();
            await secondPreview.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            await styled.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!editor.TestHasMarkdownReopenEntry && second.TestHasMarkdownReopenEntry &&
                !styled.PreviewView.GetSourceState().HasSource,
                "The single dispatcher cache evicts and releases the previous dormant source.");
            second.TestSetMarkdownPreviewOpen(false);
            await secondPreview.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!second.TestHasMarkdownReopenEntry && !secondPreview.PreviewView.GetSourceState().HasSource,
                "A terminal host close discards a dormant model immediately.");
            second.ShowHideContentPreview();
            var closingPreview = await CurrentAsync(second);
            second.ShowHideContentPreview();
            await host.Page.TestCloseTabAsync(host.Core.GetSelectedTab());
            await second.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!second.TestHasMarkdownReopenEntry && closingPreview.SourceSession.Completion.IsCompleted &&
                !closingPreview.PreviewView.GetSourceState().HasSource,
                "Closing the editor evicts its dormant model and awaits source shutdown before native disposal.");
        }
        finally { ApplicationPreferences.MarkdownFrontMatterView = originalStyle; }
        log.AppendLine("PASS: Markdown.ExplicitReopen — bounded dormant owner, unchanged model hit, current source viewport and follow reset, same-length edit/settings misses and terminal release.");
    }

    private static async Task ClosingActiveCacheEntryAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var retained = new List<MarkdownExtensionView>();
        for (int index = 1; index <= 8; index++)
        {
            var editor = await OpenAsync(host, $"retained-{index}.md", Encoding.UTF8.GetBytes($"# Retained {index}"));
            editor.ShowHideContentPreview();
            retained.Add(await CurrentAsync(editor));
        }
        await OpenAsync(host, "uncached-neighbor.txt", Encoding.UTF8.GetBytes("plain text"));
        var neighbor = host.Core.GetSelectedTab();
        var closing = await OpenAsync(host, "closing.md", Encoding.UTF8.GetBytes("# Closing"));
        var closingTab = host.Core.GetSelectedTab();
        closing.ShowHideContentPreview();
        var closingPreview = await CurrentAsync(closing);
        Check(retained.All(preview => preview.IsLoaded), "Eight background Markdown presentations fill the cache.");
        int unloads = 0;
        retained[0].Unloaded += (_, _) => unloads++;
        await host.Page.TestCloseTabAsync(closingTab);
        await closing.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        await UntilAsync(() => !closingPreview.IsLoaded, "The closed Markdown presentation detaches.");
        Check(ReferenceEquals(host.Core.GetSelectedTab(), neighbor) &&
            retained.All(preview => preview.IsLoaded) && unloads == 0,
            "Closing onto an uncached text tab preserves all eight live cached Markdown presentations.");
        log.AppendLine("PASS: Markdown.CloseCache — closing an active preview onto an uncached neighbor never evicts a live cached tab.");
    }

    private static async Task LifecycleAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var first = await OpenAsync(host, "first.md", Encoding.UTF8.GetBytes("# First\r\rfirst body"));
        var firstTab = host.Core.GetSelectedTab();
        first.ShowHideContentPreview();
        var loading = (Border)first.TestMarkdownPreview.FindName("PreviewLoading");
        bool HasSkeleton() => loading.Visibility == Visibility.Visible &&
            loading.Child is Notepads.Presentation.Controls.DocumentLoadingPlaceholder;
        // A short document can publish its first frame between two polling ticks.
        var sawSkeleton = HasSkeleton();
        var token = loading.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => sawSkeleton |= HasSkeleton());
        try
        {
            await UntilAsync(() => sawSkeleton, "An initial Markdown load shows the document skeleton.");
        }
        finally { loading.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token); }
        var oldExtension = await CurrentAsync(first);
        Check(oldExtension.FindName("PreviewLoading") is Border { Visibility: Visibility.Collapsed, Child: null },
            "Publishing the first Markdown frame removes the loading skeleton.");
        var oldSession = oldExtension.SourceSession;
        first.ShowHideContentPreview();
        await oldExtension.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        Check(!first.TestMarkdownPanelOpen && !oldSession.IsCurrent,
            "Hiding the real preview closes its panel and suspends the old source lifetime.");
        var oldFull = oldSession.FullSubmissions;
        var oldDelta = oldSession.DeltaSubmissions;
        first.TestNativeCore.TestFeatureNative.SetSel(0, 0);
        first.TypeText("hidden edit ");
        await Task.Delay(170);
        Check(oldSession.FullSubmissions == oldFull && oldSession.DeltaSubmissions == oldDelta,
            "A hidden, retired preview receives no subsequent native edits.");
        first.ShowHideContentPreview();
        var firstExtension = await CurrentAsync(first);
        await oldExtension.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        Check(!ReferenceEquals(firstExtension, oldExtension), "Reopening creates a fresh preview owner and complete source generation.");
        await CompareFullSyncAsync(host, first, "reopen after hidden edits", log);

        var secondText = "# Second\r\r" + string.Join("\r\r", Enumerable.Range(1, 100).Select(index => $"second body {index}"));
        var second = await OpenAsync(host, "second.md", Encoding.UTF8.GetBytes(secondText));
        var secondTab = host.Core.GetSelectedTab();
        second.ShowHideContentPreview();
        var secondExtension = await CurrentAsync(second);
        var secondSession = secondExtension.SourceSession;
        var secondVersion = (secondSession.AcceptedRevision, secondSession.FullSubmissions,
            secondSession.DeltaSubmissions, secondSession.CopiedBytes);
        bool secondReloaded = false;
        secondSession.Changed += (_, _) => secondReloaded |= secondSession.Status == MarkdownSessionStatus.Updating;
        var secondPreview = secondExtension.PreviewView;
        var secondScroll = Descendants(secondPreview).OfType<ScrollViewer>()
            .Single(element => element.Name == "PreviewScrollViewer");
        secondExtension.FollowSource = false;
        await UntilAsync(() => secondScroll.ScrollableHeight > 0,
            "The native scroll viewer has arranged the long document before requesting its midpoint.");
        var requestedOffset = secondScroll.ScrollableHeight * 0.5;
        log.AppendLine($"OBS: Markdown.Lifecycle midpoint request extent={secondScroll.ScrollableHeight:R}, viewport={secondScroll.ViewportHeight:R}, offset={secondScroll.VerticalOffset:R}.");
        Check(secondPreview.TrySetVerticalScrollProgress(0.5), "The UI cache fixture can scroll the actual preview.");
        try
        {
            await UntilAsync(() => secondScroll.VerticalOffset > 0 &&
                Math.Abs(secondScroll.VerticalOffset - requestedOffset) < 1,
                "The second tab scrolls away from the top before switching.");
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"The requested midpoint was {requestedOffset:R}, actual offset {secondScroll.VerticalOffset:R} of {secondScroll.ScrollableHeight:R}.", error);
        }
        var extent = secondScroll.ScrollableHeight;
        var offset = secondScroll.VerticalOffset;
        var layout = secondPreview.GetViewportAnchor().LayoutGeneration;
        int unloads = 0;
        secondPreview.Unloaded += (_, _) => unloads++;
        for (int pass = 0; pass < 2; pass++)
        {
            host.Core.SwitchTo(firstTab);
            await CurrentAsync(first);
            Check(secondPreview.IsLoaded, "A recently viewed Markdown preview stays attached off screen.");
            host.Core.SwitchTo(secondTab);
            await CurrentAsync(second);
            Check(unloads == 0 && !secondReloaded && secondPreview.IsSurfaceReady &&
                secondPreview.GetViewportAnchor().LayoutGeneration == layout &&
                Math.Abs(secondScroll.ScrollableHeight - extent) < 1 && Math.Abs(secondScroll.VerticalOffset - offset) < 1,
                "Reusing the visual preserves the frame, scrollbar range and scroll position.");
        }

        host.Core.SwitchTo(secondTab);
        await CurrentAsync(second);
        second.TestNativeCore.TestFeatureNative.SetSel(0, 0);
        second.TypeText("pending tab update ");
        Check(!secondSession.IsCurrent, "The tab-switch fixture has a real pending source update.");
        host.Core.SwitchTo(firstTab);
        Check(secondPreview.IsLoaded && unloads == 0,
            "Switching away from a pending preview retains its provider and visual lifetime.");
        host.Core.SwitchTo(secondTab);
        await CurrentAsync(second);
        var originalHeight = secondPreview.Height;
        try
        {
            secondPreview.Height = 0;
            await UntilAsync(() => secondPreview.ActualHeight == 0,
                "A real zero-height preview blocks pending source publication.");
            var blockedVersion = (secondSession.FullSubmissions, secondSession.DeltaSubmissions, secondSession.CopiedBytes);
            secondSession.RequestFullSync();
            await Task.Delay(180);
            Check(blockedVersion == (secondSession.FullSubmissions, secondSession.DeltaSubmissions, secondSession.CopiedBytes),
                "A source request waits without copying or submitting while its preview has no render area.");
            secondPreview.Height = originalHeight;
            await CurrentAsync(second);
            Check(secondSession.FullSubmissions == blockedVersion.FullSubmissions + 1 &&
                secondSession.DeltaSubmissions == blockedVersion.DeltaSubmissions,
                "The actual SizeChanged event wakes one pending full submission without a new editor modification.");
        }
        finally { secondPreview.Height = originalHeight; }
        secondReloaded = false;
        secondVersion = (secondSession.AcceptedRevision, secondSession.FullSubmissions,
            secondSession.DeltaSubmissions, secondSession.CopiedBytes);

        host.Core.SwitchTo(firstTab);
        await CurrentAsync(first);
        Check(secondPreview.Visibility == Visibility.Collapsed, "The cached preview explicitly identifies its hidden state.");
        // Native image tests exercise the real capacity-denial notification.
        // Here invoke that same suspension API to isolate actual host resume/stamp handling.
        secondPreview.SuspendCachedDocument();
        Check(secondPreview.IsCachedPresentationSuspended && secondPreview.HasCachedDocument,
            "A pressure-retired cached preview keeps its explicit source model pin.");
        await Task.Delay(60);
        Check(secondPreview.IsCachedPresentationSuspended,
            "An enabled hidden source session cannot spontaneously reopen the retired presentation.");
        host.Core.SwitchTo(secondTab);
        await CurrentAsync(second);
        Check(!secondPreview.IsCachedPresentationSuspended && secondPreview.IsSurfaceReady && !secondReloaded &&
            secondVersion == (secondSession.AcceptedRevision, secondSession.FullSubmissions,
                secondSession.DeltaSubmissions, secondSession.CopiedBytes),
            "Showing a pressure-retired preview validates and resumes its unchanged source without a full submission.");

        secondExtension.FollowSource = true;
        var sourceViewport = (WinUIEditor.EditorBaseControl)((Grid)second.TestNativeCore.Content).Children[0];
        Check(secondPreview.Focus(FocusState.Programmatic), "The follow-enabled preview receives actual automation focus before reading scroll.");
        var previewPeer = FrameworkElementAutomationPeer.FromElement(secondPreview) ??
            FrameworkElementAutomationPeer.CreatePeerForElement(secondPreview);
        var previewScrollProvider = (IScrollProvider)previewPeer.GetPattern(PatternInterface.Scroll);
        // Root TrySetVerticalScrollProgress can also be a source-follow output,
        // so it deliberately does not claim input. Real automation scroll does.
        previewScrollProvider.SetScrollPercent(-1, 60);
        await UntilAsync(() => Math.Abs(secondPreview.VerticalScrollProgress - .6) < .005 &&
            !secondExtension.TestSourceFindBusy && !sourceViewport.IsViewportRestorePending &&
            !sourceViewport.IsScrollAnimating && sourceViewport.VerticalScrollProgress > .1 &&
            secondPreview.GetViewportAnchor().IsAvailable,
            "The actual preview scroll and both follow panes settle before capturing the cached reading position.");
        var followedAnchor = secondPreview.GetViewportAnchor();
        var liveScroll = Descendants(secondPreview).OfType<ScrollViewer>().Single(element => element.Name == "PreviewScrollViewer");
        var followedOffset = liveScroll.VerticalOffset;
        void TracePressure(string stage)
        {
            var anchor = secondPreview.GetViewportAnchor();
            log.AppendLine($"OBS: Markdown.CachedPressure/{stage}; y={liveScroll.VerticalOffset:R}; expectedY={followedOffset:R}; " +
                $"progress={secondPreview.VerticalScrollProgress:R}; source={sourceViewport.VerticalScrollProgress:R}; " +
                $"sourceRow={second.TestNativeCore.TestFeatureNative.FirstVisibleLine}; " +
                $"pending={sourceViewport.IsViewportRestorePending}/{sourceViewport.IsScrollAnimating}/{secondExtension.TestSourceFindBusy}; " +
                $"preserving={secondExtension.TestPreservingPreviewViewport}; active={secondExtension.TestIsActive}; " +
                $"session={secondSession.Status}/{secondSession.IsCurrent}; suspended={secondPreview.IsCachedPresentationSuspended}; " +
                $"anchor={anchor.IsAvailable}/{anchor.PreviewUtf16Offset}:{anchor.OffsetWithinLine:R}/layout{anchor.LayoutGeneration}; " +
                $"expectedAnchor={followedAnchor.PreviewUtf16Offset}:{followedAnchor.OffsetWithinLine:R}.");
        }
        TracePressure("before-hide");
        host.Core.SwitchTo(firstTab);
        await CurrentAsync(first);
        TracePressure("hidden");
        secondPreview.SuspendCachedDocument();
        // Source and preview retain independent tab positions. Change the
        // hidden source only after native suspension makes pending preview
        // mapping unavailable; cached resume must not replace the reading
        // position with that different source position on the same revision.
        second.TestNativeCore.TestFeatureNative.FirstVisibleLine = 0;
        Check(secondPreview.IsCachedPresentationSuspended && second.TestNativeCore.TestFeatureNative.FirstVisibleLine == 0,
            "A suspended preview keeps its model while the hidden source has an independently restored top viewport.");
        TracePressure("suspended-source-at-top");
        MarkdownViewportAnchor pressureFirstFrame = null;
        void CapturePressureFrame(MarkdownView sender, MarkdownViewportAnchor anchor)
        {
            if (anchor.IsAvailable) pressureFirstFrame ??= anchor;
        }
        secondPreview.ViewportChanged += CapturePressureFrame;
        try
        {
            host.Core.SwitchTo(secondTab);
            await CurrentAsync(second);
            liveScroll = Descendants(secondPreview).OfType<ScrollViewer>().Single(element => element.Name == "PreviewScrollViewer");
            TracePressure("current");
            // CurrentAsync certifies a current frame, rather than completion of
            // every later rendering/follow callback. Check the settled result too.
            await Task.Delay(650);
            await UntilAsync(() => !secondExtension.TestSourceFindBusy && !sourceViewport.IsViewportRestorePending &&
                !sourceViewport.IsScrollAnimating, "Cached pressure return settles its later follow and source restoration callbacks.");
            TracePressure("settled");
            var settled = secondPreview.GetViewportAnchor();
            log.AppendLine($"OBS: Markdown.CachedPressure/first-frame; anchor={pressureFirstFrame?.PreviewUtf16Offset}:" +
                $"{pressureFirstFrame?.OffsetWithinLine:R}; layout={pressureFirstFrame?.LayoutGeneration}.");
            Check(pressureFirstFrame != null && pressureFirstFrame.PreviewUtf16Offset == followedAnchor.PreviewUtf16Offset &&
                Math.Abs(pressureFirstFrame.OffsetWithinLine - followedAnchor.OffsetWithinLine) < 1,
                "The first pressure-restored frame preserves the actual reading anchor with Follow enabled and a different source viewport.");
            Check(secondExtension.FollowSource && settled.IsAvailable &&
                settled.PreviewUtf16Offset == followedAnchor.PreviewUtf16Offset &&
                Math.Abs(settled.OffsetWithinLine - followedAnchor.OffsetWithinLine) < 1 &&
                Math.Abs(liveScroll.VerticalOffset - followedOffset) < 1,
                "The settled pressure-restored preview preserves its reading position after later follow callbacks.");
        }
        finally { secondPreview.ViewportChanged -= CapturePressureFrame; }

        var sourceCore = second.TestNativeCore;
        sourceCore.Focus(FocusState.Programmatic);
        var sourceNative = sourceCore.TestFeatureNative;
        sourceNative.SetEmptySelection(sourceNative.PositionFromLine(sourceNative.FirstVisibleLine));
        secondExtension.TestSourceKeyIntent(Windows.System.VirtualKey.Right);
        sourceNative.CharRight();
        await TabDragTestHost.FrameAsync();
        await secondExtension.TestSourceLinkCompletion;
        Check(secondExtension.TestPreservingPreviewViewport && Math.Abs(liveScroll.VerticalOffset - followedOffset) < 1,
            "Focus and a caret move within the source viewport preserve the independent cached reading position.");
        var beforePage = sourceNative.FirstVisibleLine;
        secondExtension.TestSourceKeyIntent(Windows.System.VirtualKey.PageDown);
        sourceNative.PageDown();
        await UntilAsync(() => sourceNative.FirstVisibleLine > beforePage && !secondExtension.TestPreservingPreviewViewport &&
            secondPreview.GetViewportAnchor().IsAvailable && Math.Abs(liveScroll.VerticalOffset - followedOffset) > 1,
            "Page Down after pressure reattachment resumes preview follow without a scroll-start event.");

        host.Core.SwitchTo(firstTab);
        await CurrentAsync(first);
        secondPreview.SuspendCachedDocument();
        var reenteredHide = false;
        void HideDuringStop(object sender, EventArgs args)
        {
            if (secondSession.Status != MarkdownSessionStatus.Disabled || reenteredHide) return;
            reenteredHide = true;
            secondExtension.SetCachedPresentationVisible(false);
        }
        secondSession.Changed += HideDuringStop;
        try { host.Core.SwitchTo(secondTab); }
        finally { secondSession.Changed -= HideDuringStop; }
        Check(reenteredHide && !secondExtension.TestIsActive && !secondSession.IsCurrent &&
            secondPreview.Visibility == Visibility.Collapsed,
            "A reentrant cached hide during source stop leaves both host and session inactive.");
        secondExtension.SetCachedPresentationVisible(true);
        await CurrentAsync(second);
        Check(secondExtension.TestIsActive && secondSession.IsCurrent,
            "A later visible request revives both sides of the stopped cached lifetime.");

        foreach (var name in new[] { "third.md", "fourth.md" })
        {
            var extra = await OpenAsync(host, name, Encoding.UTF8.GetBytes("# " + name));
            extra.ShowHideContentPreview();
            await CurrentAsync(extra);
        }
        Check(firstExtension.IsLoaded && secondExtension.IsLoaded && secondPreview.IsLoaded && unloads == 0,
            "Four open Markdown previews retain their existing visuals instead of repeatedly unloading images.");
        for (int index = 5; index <= 10; index++)
        {
            var name = $"cached-{index}.md";
            var extra = await OpenAsync(host, name, Encoding.UTF8.GetBytes("# " + name));
            extra.ShowHideContentPreview();
            await CurrentAsync(extra);
        }
        await OpenAsync(host, "plain.txt", Encoding.UTF8.GetBytes("plain text"));
        await UntilAsync(() => !firstExtension.IsLoaded && !secondExtension.IsLoaded && !secondPreview.IsLoaded && unloads > 0,
            "Exceeding eight cached Markdown previews detaches the two least recently used visuals and raises the child Unloaded event.");
        Check(unloads == 1, $"Eviction unloads the second preview once. Observed {unloads} events.");
        first.TestNativeCore.TestFeatureNative.SetSel(first.TestNativeCore.DocumentLength, first.TestNativeCore.DocumentLength);
        first.TypeText(" background Ω");
        host.Core.SwitchTo(firstTab);
        await UntilAsync(() => first.IsLoaded && first.ActualWidth > 0, "The original Markdown tab loads again in the actual workspace.");
        firstExtension = await CurrentAsync(first);
        Check(firstExtension.PreviewView.DisplayedText.Contains("background Ω", StringComparison.Ordinal) &&
            !firstExtension.PreviewView.DisplayedText.Contains("second body", StringComparison.Ordinal),
            "Tab unload/reload publishes only its own latest native source.");
        await CompareFullSyncAsync(host, first, "tab reload after a detached edit", log);
        Check(unloads == 1, $"The second preview remains detached after exactly one Unloaded event. Observed {unloads} events.");
        host.Core.SwitchTo(secondTab);
        await CurrentAsync(second);
        Check(secondExtension.PreviewView.DisplayedText.Contains("second body", StringComparison.Ordinal),
            "The other Markdown tab keeps its independent source identity.");
        Check(secondExtension.PreviewView.HasCachedDocument && !secondReloaded &&
            secondVersion == (secondSession.AcceptedRevision, secondSession.FullSubmissions,
                secondSession.DeltaSubmissions, secondSession.CopiedBytes),
            "Reattaching an unchanged tab reuses the native model without updating status or submitting source bytes.");
        host.Core.SwitchTo(firstTab);
        await CurrentAsync(first);
        host.Core.SwitchTo(secondTab);
        await CurrentAsync(second);
        Check(!secondReloaded && secondSession.FullSubmissions == secondVersion.FullSubmissions,
            "Repeated tab switches reuse the same cached revision.");

        second.TestNativeCore.TestFeatureNative.SetSel(0, 0);
        second.TypeText("edit after cache ");
        await CurrentAsync(second);
        Check(secondSession.FullSubmissions == secondVersion.FullSubmissions + 1 &&
            secondExtension.PreviewView.DisplayedText.Contains("edit after cache", StringComparison.Ordinal),
            "The first real edit after reattachment resynchronizes the native source once.");
        second.TestNativeCore.TestFeatureNative.SetSel(0, 0);
        second.TypeText("pending close ");
        Check(!secondSession.IsCurrent, "The close fixture has an outstanding source update.");
        await ChooseDialogAsync(host.Page.TestCloseTabAsync(secondTab), "SecondaryButton");
        await second.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        await secondExtension.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        Check(!host.Core.ContainsTab(secondTab) && secondSession.Completion.IsCompleted,
            "Confirmed tab close awaits the real source/preview shutdown before native editor disposal.");

        host.Core.SwitchTo(firstTab);
        await CurrentAsync(first);
        first.TestNativeCore.TestFeatureNative.SetSel(0, 0);
        first.TypeText("diff modification ");
        await first.ToggleDiffPreviewAsync();
        Check(first.Mode == TextEditorMode.DiffPreview && !first.TestMarkdownPanelOpen,
            "Entering actual Diff Preview closes the Markdown panel.");
        first.ShowHideContentPreview();
        Check(!first.TestMarkdownPanelOpen && first.Mode == TextEditorMode.DiffPreview,
            "The Markdown command cannot reopen a split while Diff Preview owns the document surface.");
        first.CloseSideBySideDiffViewer();
        Check(first.Mode == TextEditorMode.Editing && first.GetText().Contains("diff modification", StringComparison.Ordinal),
            "Leaving Diff Preview retains the original native edits.");
        log.AppendLine("PASS: Markdown.Lifecycle — four-tab and pending-update visual retention; explicit hidden pressure suspension and stamp-validated resume; eight-background LRU eviction, detached source reuse, pending close disposal and Diff Preview exclusion.");
    }

    private static async Task SourceLimitAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var editor = await OpenAsync(host, "limit.md", Encoding.UTF8.GetBytes("small source"));
        editor.TestNativeCore.SetText(new string('x', checked((int)MarkdownSourceSession.MaximumSourceBytes + 1)));
        editor.ShowHideContentPreview();
        await UntilAsync(() => editor.TestMarkdownPreview?.SourceSession?.Status == MarkdownSessionStatus.TooLarge,
            "An over-limit source receives the explicit preview limit state.");
        var session = editor.TestMarkdownPreview.SourceSession;
        Check(session.CopiedBytes == 0 && session.FullSubmissions == 0 && editor.TestNativeCore.IsEnabled,
            "The host checks its source limit before copying bytes and leaves source editing enabled.");
        editor.TestNativeCore.SetText("# Recovered\r\rsmall source");
        await CurrentAsync(editor);
        Check(editor.TestMarkdownPreview.PreviewView.DisplayedText.Contains("small source", StringComparison.Ordinal),
            "Reducing the actual source below the limit recovers a current preview.");
        log.AppendLine("PASS: Markdown.SourceLimit — 4MiB admission precedes copying; source editing remains enabled and a smaller document recovers.");
    }

}
