// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using Notepads.Markdown;
using Notepads.Presentation.Controls.Markdown;
using Windows.ApplicationModel.Resources;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Controls;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class MarkdownFeatureTests
{
    private static async Task PreviewDestinationPathsAsync(StringBuilder log)
    {
        const string origin = @"D:\notes\source.md";
        foreach (var destination in new[]
        {
            "/README.md", @"\README.md", "C:note.md", "custom:foo", "file:///README.md",
            @"\\?\C:\notes\target.md", @"\\.\C:\notes\target.md", "//?/C:/notes/target.md",
            "%5C%5C%3F%5CC%3A%5Cnotes%5Ctarget.md", @"\\??\C:\notes\target.md",
            @"\\?\GLOBALROOT\Device\HarddiskVolume1\target.md", "//??/C:/notes/target.md"
        })
            Check(!MarkdownExtensionView.TryResolvePreviewDestination(destination, false, origin, out _, out _, out _),
                $"The preview rejects a destination without an explicit file base: {destination}.");
        Check(!MarkdownExtensionView.TryResolvePreviewDestination("target.md", false, null, out _, out _, out _) &&
            !MarkdownExtensionView.TryResolvePreviewDestination("target.md", false, "source.md", out _, out _, out _) &&
            !MarkdownExtensionView.TryResolvePreviewDestination("C:note", true, origin, out _, out _, out _),
            "Relative and wiki links never acquire a process current directory or drive.");
        Check(MarkdownExtensionView.TryResolvePreviewDestination("target%20%23guide.md?view=local#section", false, origin,
            out var remote, out var fullPath, out var fragment) && remote == null &&
            fullPath == @"D:\notes\target #guide.md" && fragment == "#section",
            "Relative file links decode their filename once and preserve their fragment.");
        Check(MarkdownExtensionView.TryResolvePreviewDestination("target 25%20 会议 1.2#安装 指南", true, origin,
            out remote, out fullPath, out fragment) && remote == null &&
            fullPath == @"D:\notes\target 25%20 会议 1.2" && fragment == "安装 指南",
            "Wiki filenames retain literal percent escapes and Unicode heading titles.");
        foreach (var destination in new[] { @"C:\notes\target.md", "file:///C:/notes/target.md" })
            Check(MarkdownExtensionView.TryResolvePreviewDestination(destination, false, null, out remote, out fullPath,
                out fragment) && remote == null && fullPath == @"C:\notes\target.md" && fragment == null,
                "A fully qualified Windows path or file URI needs no source document base.");
        foreach (var destination in new[] { @"C:\notes\my%20guide.md?v=1#intro", "C:/notes/my%20guide.md?v=1#intro" })
            Check(MarkdownExtensionView.TryResolvePreviewDestination(destination, false, null,
                out remote, out fullPath, out fragment) && remote == null &&
                fullPath == @"C:\notes\my guide.md" && fragment == "#intro",
                "Native Windows drive links decode filenames once and separate query/fragment suffixes.");
        Check(MarkdownExtensionView.TryResolvePreviewDestination("images/icon.png", false,
            @"\\server\share\notes\source.md", out remote, out fullPath, out fragment) && remote == null &&
            fullPath == @"\\server\share\notes\images\icon.png" && fragment == null,
            "A legitimate UNC document remains a base for its relative resources.");
        Check(MarkdownExtensionView.TryResolvePreviewDestination(@"\\server\share\target.md", false, null,
            out remote, out fullPath, out fragment) && remote == null && fullPath == @"\\server\share\target.md" &&
            MarkdownExtensionView.TryResolvePreviewDestination("file:///C:/notes/target%2520.md#section", false, null,
                out remote, out fullPath, out fragment) && remote == null && fullPath == @"C:\notes\target%20.md" && fragment == "#section",
            "UNC links stay fully qualified and file URI paths decode exactly once.");
        foreach (var destination in new[] { "https://example.test/path?view=1#section", "http://example.test/", "mailto:me@example.test" })
            Check(MarkdownExtensionView.TryResolvePreviewDestination(destination, false, null, out remote, out fullPath,
                out fragment) && remote?.AbsoluteUri == new Uri(destination).AbsoluteUri && fullPath == null && fragment == null,
                "Supported external destinations retain their URI and bypass local path resolution.");

        await using var host = await FeatureTestHost.CreateAsync();
        var source = await OpenAsync(host, "invalid-link.md", Encoding.UTF8.GetBytes(
            "[Root relative](/README.md) [Drive relative](C:note.md) [Unknown scheme](custom:foo) [Valid](#target)\n\n# Target\n"));
        source.ShowHideContentPreview();
        var extension = await CurrentAsync(source);
        var preview = extension.PreviewView;
        var peer = FrameworkElementAutomationPeer.FromElement(preview) ?? FrameworkElementAutomationPeer.CreatePeerForElement(preview);
        var status = (TextBlock)extension.FindName("PreviewStatus");
        var tabCount = host.Core.GetTabCount();
        foreach (var (label, destination) in new[]
        {
            ("Root relative", "/README.md"), ("Drive relative", "C:note.md"), ("Unknown scheme", "custom:foo")
        })
        {
            IInvokeProvider action = null;
            await UntilAsync(() =>
            {
                var link = peer.GetChildren()?.SingleOrDefault(child => child.GetName() == label);
                action = link?.GetPattern(PatternInterface.Invoke) as IInvokeProvider;
                return action != null && link.GetHelpText() == destination;
            }, "Accepted Markdown exposes the original destination for " + label + ".");
            status.Visibility = Visibility.Collapsed;
            action.Invoke();
            await UntilAsync(() => status.Visibility == Visibility.Visible && !string.IsNullOrEmpty(status.Text),
                "An invalid clicked destination shows the existing link-failed status.");
            Check(ReferenceEquals(host.Core.GetSelectedReadyEditor(), source) && host.Core.GetTabCount() == tabCount &&
                TestLauncher.Requests.Count == 0, "Invalid destinations leave the workspace and external launcher untouched.");
        }
        var valid = peer.GetChildren().Single(child => child.GetName() == "Valid")
            .GetPattern(PatternInterface.Invoke) as IInvokeProvider;
        Check(valid != null && status.Visibility == Visibility.Visible, "The final failed link leaves a visible status.");
        valid.Invoke();
        await UntilAsync(() => status.Visibility == Visibility.Collapsed && string.IsNullOrEmpty(status.Text),
            "A valid local navigation clears only the previous link failure.");
        await CrossDocumentLinkStatusAsync(host);
        await StaleLinkFailureStatusAsync(host);
        await RetiredCachedLinkFailureStatusAsync(host);
        await StaleNoteLinkFailureStatusAsync(host);
        log.AppendLine("PASS: Markdown.LinkDestinations — invalid destinations fail cleanly; local/cross-document links clear stale errors; older launch failures preserve newer preview status.");
    }

    private static Task InvokeStatusLinkAsync(MarkdownExtensionView extension, string label) =>
        InvokeStatusLinkAsync(extension.PreviewView, label);

    private static async Task InvokeStatusLinkAsync(MarkdownView preview, string label)
    {
        var peer = FrameworkElementAutomationPeer.FromElement(preview) ?? FrameworkElementAutomationPeer.CreatePeerForElement(preview);
        IInvokeProvider action = null;
        await UntilAsync(() =>
        {
            action = peer.GetChildren()?.SingleOrDefault(child => child.GetName() == label)
                ?.GetPattern(PatternInterface.Invoke) as IInvokeProvider;
            return action != null;
        }, "The current preview exposes the status-regression link: " + label);
        action.Invoke();
    }

    private static async Task CrossDocumentLinkStatusAsync(FeatureTestHost host)
    {
        var target = await OpenAsync(host, "link-status-target.md", Encoding.UTF8.GetBytes(
            "[Broken](custom:invalid)\n\n# Section\n\nTarget body\n"));
        target.ShowHideContentPreview();
        var targetPreview = await CurrentAsync(target);
        var targetStatus = (TextBlock)targetPreview.FindName("PreviewStatus");
        await InvokeStatusLinkAsync(targetPreview, "Broken");
        await UntilAsync(() => targetStatus.Visibility == Visibility.Visible,
            "The destination tab retains a real link-failure status before navigation away.");
        var source = await OpenAsync(host, "link-status-source.md", Encoding.UTF8.GetBytes(
            "[Target section](link-status-target.md#section)\n"));
        source.ShowHideContentPreview();
        var sourcePreview = await CurrentAsync(source);
        Check(targetStatus.Visibility == Visibility.Visible,
            "The retained destination preview still has its old link failure while hidden.");
        await InvokeStatusLinkAsync(sourcePreview, "Target section");
        await UntilAsync(() => ReferenceEquals(host.Core.GetSelectedReadyEditor(), target),
            "A cross-document link selects the existing destination tab.");
        await CurrentAsync(target);
        await UntilAsync(() => targetStatus.Visibility == Visibility.Collapsed && string.IsNullOrEmpty(targetStatus.Text),
            "A successful cross-document fragment clears the destination preview's old link failure.");
    }

    private static async Task StaleLinkFailureStatusAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "link-status-stale.md", Encoding.UTF8.GetBytes(
            "[Delayed](https://example.test/delayed)\n"));
        editor.ShowHideContentPreview();
        var extension = await CurrentAsync(editor);
        var status = (TextBlock)extension.FindName("PreviewStatus");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TestLauncher.UriLaunch = (_, _) => { entered.TrySetResult(); return release.Task; };
        try
        {
            await InvokeStatusLinkAsync(extension, "Delayed");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // UIA/programmatic edits do not produce a source PointerPressed or
            // KeyDown that would otherwise retire the older link request.
            editor.TestNativeCore.SetText(new string('x', checked((int)MarkdownSourceSession.MaximumSourceBytes + 1)));
            await UntilAsync(() => extension.SourceSession.Status == MarkdownSessionStatus.TooLarge,
                "A newer source revision reaches the real preview size-limit state.");
            var expected = ResourceLoader.GetForCurrentView().GetString("MarkdownPreview_TooLarge");
            Check(status.Text == expected && status.Visibility == Visibility.Visible,
                "The current preview displays its size-limit explanation.");
            release.TrySetException(new InvalidOperationException("The older launch failed after the source changed."));
            await extension.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            Check(status.Text == expected && status.Visibility == Visibility.Visible,
                "An older asynchronous link failure cannot overwrite the newer preview failure state.");
        }
        finally
        {
            TestLauncher.UriLaunch = null;
            release.TrySetResult(false);
            editor.TestNativeCore.SetText("# Recovered\r\rsmall source");
            await CurrentAsync(editor);
        }
    }

    private static async Task RetiredCachedLinkFailureStatusAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "link-status-reopen.md", Encoding.UTF8.GetBytes(
            "[Delayed cached](https://example.test/cached-delayed)\n"));
        editor.ShowHideContentPreview();
        var extension = await CurrentAsync(editor);
        var status = (TextBlock)extension.FindName("PreviewStatus");
        foreach (var throws in new[] { false, true })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestLauncher.UriLaunch = (_, _) => { entered.TrySetResult(); return release.Task; };
            try
            {
                var revision = extension.SourceSession.AcceptedRevision;
                await InvokeStatusLinkAsync(extension, "Delayed cached");
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                editor.ShowHideContentPreview();
                Check(!editor.TestMarkdownPanelOpen && editor.TestHasMarkdownReopenEntry,
                    "Explicit preview close retains the same cached document while its launch is pending.");
                editor.ShowHideContentPreview();
                Check(ReferenceEquals(await CurrentAsync(editor), extension) &&
                    extension.SourceSession.AcceptedRevision == revision,
                    "Explicit reopen reuses the same extension and accepted source revision.");
                if (throws) release.TrySetException(new InvalidOperationException("The launch belongs to the closed preview."));
                else release.TrySetResult(false);
                await extension.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
                Check(status.Visibility == Visibility.Collapsed && string.IsNullOrEmpty(status.Text),
                    "A failed or faulted launch from before explicit close cannot publish into the reopened preview.");
            }
            finally
            {
                TestLauncher.UriLaunch = null;
                release.TrySetResult(false);
            }
        }
    }

    private static async Task StaleNoteLinkFailureStatusAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "link-status-note.md", Encoding.UTF8.GetBytes(
            "# Start\r\r![[#Excerpt]]\r\r## Excerpt\r\r[Delayed note](https://example.test/note-delayed)\r\r## After\r\rOutside before."));
        editor.ShowHideContentPreview();
        var extension = await CurrentAsync(editor);
        extension.FollowSource = false;
        var status = (TextBlock)extension.FindName("PreviewStatus");
        var overlay = (Canvas)extension.PreviewView.FindDescendant("ViewportOverlay");
        MarkdownView child = null;
        await UntilAsync(() =>
        {
            child = overlay.Children.OfType<MarkdownView>().SingleOrDefault();
            return child != null && extension.TestRootNoteLoadsCompleted &&
                HasReadingIdentity(child, child.DisplayedDocumentId, child.DisplayedRevision);
        }, "The same-document excerpt has a current mounted child before link invocation.");
        var childDocument = child.DisplayedDocumentId;
        var childRevision = child.DisplayedRevision;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TestLauncher.UriLaunch = (_, _) => { entered.TrySetResult(); return release.Task; };
        try
        {
            await InvokeStatusLinkAsync(child, "Delayed note");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(extension.TestHasCurrentNoteLinkRequest(child), "The child owns the in-flight link request.");
            // A target edit does not send a source key, pointer or navigation intent
            // that could independently retire the link and hide a missing frame guard.
            var text = editor.GetText();
            var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.IndexOf("before", StringComparison.Ordinal)));
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetTargetRange(start, start + 6);
            native.ReplaceTarget(6, "after!");
            await CurrentAsync(editor);
            await UntilAsync(() => overlay.Children.Contains(child) && child.DisplayedDocumentId == childDocument &&
                child.DisplayedRevision > childRevision && HasReadingIdentity(child, childDocument, child.DisplayedRevision) &&
                extension.TestHasCurrentNoteLinkRequest(child),
                "The same mounted note and request survive adoption while the child's reading revision advances.");
            release.TrySetException(new InvalidOperationException("The older child revision's launch failed."));
            await extension.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            Check(status.Visibility == Visibility.Collapsed && string.IsNullOrEmpty(status.Text),
                "An exception from an obsolete child frame cannot publish a current link-failure status.");
        }
        finally
        {
            TestLauncher.UriLaunch = null;
            release.TrySetResult(false);
        }
    }
}
