// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Notepads.Composition;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Contracts.Legacy;
using Notepads.Features.Sessions.Recovery;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Views.MainPage;
using Notepads.Presentation.Workspace;
using NotepadsIntegrationTests;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class WorkspaceShutdownTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        await VerifyDispatchAsync();
        await VerifyTransientCloseDrainFailureAsync();
        await VerifyFailedUnloadedSaveFeedbackAsync();
        await VerifyPresentationAsync();
        await VerifyEditorPreferencePresentationAsync();
        await VerifyOwnershipReleaseAsync(failShutdown: false);
        await VerifyOwnershipReleaseAsync(failShutdown: true);
        await VerifyDisposalAndNotificationLifetimesAsync(log);
        log.AppendLine("PASS: UI dispatch captures callback faults, settles refused/dropped admission and awaits entered asynchronous callbacks.");
        log.AppendLine("PASS: non-durable close remains usable after a failed drain; queued presentation reads current state and respects retired owners.");
        log.AppendLine("PASS: Save and Exit on an already-failed unloaded tab retains the window and posts the existing localized load-failure notice.");
        log.AppendLine("PASS: window disposal releases instance ownership only after tracked native work and session ownership drain.");
    }

    private static async Task VerifyDispatchAsync()
    {
        var expected = new IOException("Injected UI callback failure.");
        await ExpectAsync(DispatcherExtensions.DispatchAsync(callback => { callback(); return Task.FromResult(true); },
            () => throw expected), expected);
        await ExpectAsync(DispatcherExtensions.DispatchAsync(callback => { callback(); return Task.FromResult(true); },
            async () => { await Task.Yield(); throw expected; }), expected);
        await ExpectAsync(DispatcherExtensions.DispatchAsync(_ => throw expected, () => Task.CompletedTask), expected);
        foreach (var admitted in new[] { false, true })
        {
            var invoked = false;
            var dropped = DispatcherExtensions.DispatchAsync(_ => Task.FromResult(admitted), () =>
            { invoked = true; return Task.CompletedTask; });
            var rejected = false;
            try { await dropped.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && !invoked, "Refused or silently dropped dispatcher callbacks settle without invoking UI work.");
        }
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = DispatcherExtensions.DispatchAsync(callback => { callback(); return Task.FromResult(true); }, () => release.Task);
        Check(!running.IsCompleted, "Dispatcher admission cannot complete an entered asynchronous operation prematurely.");
        release.TrySetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var outcome in new[] { "accepted", "refused", "throw", "fault" })
        foreach (var handlerFails in new[] { false, true })
        {
            var callbackRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var schedulerFailure = new IOException("Injected post-entry dispatcher failure.");
            var callbackFailure = new IOException("Injected entered asynchronous callback failure.");
            var callbackEntries = 0;
            var operation = DispatcherExtensions.DispatchAsync(callback =>
            {
                callback();
                return outcome switch
                {
                    "accepted" => Task.FromResult(true),
                    "refused" => Task.FromResult(false),
                    "throw" => throw schedulerFailure,
                    _ => Task.FromException<bool>(schedulerFailure)
                };
            }, async () =>
            {
                callbackEntries++;
                await callbackRelease.Task;
                if (handlerFails) throw callbackFailure;
            });
            var completedBeforeCallback = operation.IsCompleted;
            callbackRelease.TrySetResult();
            if (handlerFails) await ExpectAsync(operation, callbackFailure);
            else await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!completedBeforeCallback && callbackEntries == 1,
                "An entered callback owns its awaited outcome despite later dispatcher admission failure: " +
                outcome + "; handlerFails=" + handlerFails);
        }
        var presentationExecutions = 0;
        foreach (var admitted in new[] { false, true })
            await DispatcherExtensions.UpdatePresentationAsync(_ => Task.FromResult(admitted), () => true,
                () => presentationExecutions++);
        await DispatcherExtensions.UpdatePresentationAsync(_ => throw expected, () => true, () => presentationExecutions++);
        Check(presentationExecutions == 0, "Presentation rejection, silent drop and scheduling faults cannot invoke UI work.");
        await DispatcherExtensions.UpdatePresentationAsync(callback => { callback(); return Task.FromResult(true); },
            () => true, () => { presentationExecutions++; throw expected; });
        Check(presentationExecutions == 1, "Presentation callback faults stay within the shared event boundary after exactly one invocation.");
        // Exercise both public adapters on the real WinRT dispatcher as well.
        var dispatcher = Window.Current.Dispatcher;
        await ExpectAsync(dispatcher.CallOnUIThreadAsync((DispatchedHandler)(() => throw expected)), expected);
        await ExpectAsync(dispatcher.CallOnUIThreadAsync(async () => { await Task.Yield(); throw expected; }), expected);

        static async Task ExpectAsync(Task operation, Exception expected)
        {
            Exception actual = null;
            try { await operation.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception error) { actual = error; }
            Check(ReferenceEquals(actual, expected), "UI callback and scheduler failures must fault the returned task without crossing WinRT.");
        }
    }

    private static async Task VerifyTransientCloseDrainFailureAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        await using var host = await FeatureTestHost.CreateAsync();
        await host.Page.TestSnapshotSettingAsync(false);
        var tab = host.Core.GetSelectedTab();
        tab.ReadyEditor.TypeText("transient close survives drain failure 日本語😀");
        var editor = tab.ReadyEditor;
        var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Page.TestController.TestHoldRestoreDrain(releaseDrain.Task);
        host.Page.TestController.TestSetRestoreDrainFailure(new IOException("Injected restoration drain failure."));
        Task<bool> close = null;
        Task decision = null;
        try
        {
            close = host.Page.TestCloseWindowAsync();
            decision = ChooseDialogAsync(close, "SecondaryButton");
            await UntilAsync(() => tab.SaveToken.IsCancellationRequested,
                "Actual Discard must suspend the transient tab's saves before shutdown waits for its held drain.");
            Check(!close.IsCompleted && !host.Page.IsEnabled && host.Core.IsClosing && tab.State == WorkspaceTabState.Ready,
                "The real close holds input and save admission without retiring a non-durable tab before drain success.");
            releaseDrain.TrySetResult();
            await decision.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!await close && host.Page.IsEnabled && !host.Core.IsClosing && host.Core.ContainsTab(tab) &&
                tab.State == WorkspaceTabState.Ready && ReferenceEquals(tab.ReadyEditor, editor) && !tab.SaveToken.IsCancellationRequested &&
                !host.Page.TestController.FileOperationToken.IsCancellationRequested,
                "A real window-close drain veto restores input, restoration and the suspended save lifetime on the same transient editor.");
            editor.TypeText(" after canceled shutdown");
            host.Page.TestController.IsBackupEnabled = true;
            Check(await host.Page.TestController.SaveSessionAsync(), "The retained transient tab can still publish a recovery snapshot after the veto.");
        }
        finally
        {
            releaseDrain.TrySetResult();
            if (decision != null) await decision.WaitAsync(TimeSpan.FromSeconds(20));
            if (close != null) await close.WaitAsync(TimeSpan.FromSeconds(20));
            host.Page.TestController.TestSetRestoreDrainFailure(null);
            await host.Page.TestSnapshotSettingAsync(snapshots);
        }
    }

    private static async Task VerifyFailedUnloadedSaveFeedbackAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        await using var host = await FeatureTestHost.CreateAsync(isPrimaryInstance: false);
        await host.Page.TestSnapshotSettingAsync(false);
        var tab = new WorkspaceTab(new RecoveryDocumentSource(null, new TextEditorSessionDataV1
        {
            Id = Guid.NewGuid(), EditingFileName = "unavailable draft",
            StateMetaData = new DocumentMetadata { FileNamePlaceholder = "unavailable draft", IsModified = true }
        }, true, null, null, new RecoverySourceLifetime()));
        tab.FailLoading(new IOException("The fixture's recovery payload is unavailable."));
        host.Core.OpenTab(tab);
        var notifications = new List<string>();
        var recorder = new NotificationRecorder(notifications);
        NotificationCenter.Instance.SetNotificationDelegate(recorder);
        try
        {
            var close = host.Page.TestCloseWindowAsync();
            await ChooseDialogAsync(close, "PrimaryButton");
            var expected = Windows.ApplicationModel.Resources.ResourceLoader.GetForCurrentView().GetString("WorkspaceTab_LoadFailed");
            Check(!await close && host.Core.ContainsTab(tab) && tab.State == WorkspaceTabState.Failed && host.Page.IsEnabled &&
                notifications.Contains(expected), "Save and Exit on an already-failed tab retains the document and explains its load failure.");
        }
        finally
        {
            NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            host.Core.DeleteTab(tab);
            await host.Page.TestSnapshotSettingAsync(snapshots);
        }
    }

    private sealed class NotificationRecorder(List<string> notifications) : INotificationDelegate
    {
        public void PostNotification(string notification, int duration) => notifications.Add(notification);
    }

    private static async Task VerifyPresentationAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync(isPrimaryInstance: false);
        using var appearance = AppearanceFeatureTests.PreserveAppearance();
        var accent = ThemeSettingsService.AppAccentColor;
        var tint = ThemeSettingsService.AppBackgroundPanelTintOpacity;
        var contrast = ThemeSettingsService.TestHighContrast;
        try
        {
            // Keep the retired-callback oracle discriminating on a contrast OS:
            // the separate contrast suite verifies the real effective-color policy.
            ThemeSettingsService.TestHighContrast = false;
            var core = (NotepadsCore)host.Core;
            var tab = core.GetSelectedTab();
            var item = host.Page.TestContainer(tab);
            ThemeSettingsService.AppAccentColor = Colors.Green;
            core.TestAccentEvent(Colors.Red);
            await core.TestRefreshAccentPresentationAsync();
            await host.Page.TestRefreshAccentPresentationAsync();
            var menu = (Control)host.Page.FindName("MainMenuButton");
            var effectiveAccent = ThemeSettingsService.GetEffectiveAccentColor();
            Check(((SolidColorBrush)item.SelectionIndicatorForeground).Color == effectiveAccent &&
                ((SolidColorBrush)item.Icon.Foreground).Color == effectiveAccent &&
                ((SolidColorBrush)menu.Foreground).Color == effectiveAccent,
                "Delayed workspace accent events resolve the latest service state instead of stale event arguments.");

            var pageUpdate = host.Page.TestRefreshThemePresentationAsync();
            var accentUpdate = host.Page.TestRefreshAccentPresentationAsync();
            var background = host.Page.TestBackground;
            var retiredPageAccent = host.Page.TestAccentPresentation;
            var retiredMenuAccent = ((SolidColorBrush)menu.Foreground).Color;
            host.Page.TestUnbindPresentation();
            ThemeSettingsService.AppBackgroundPanelTintOpacity = 1.0;
            ThemeSettingsService.AppAccentColor = Colors.Blue;
            await Task.WhenAll(pageUpdate, accentUpdate);
            Check(ReferenceEquals(background, host.Page.TestBackground) && host.Page.TestAccentPresentation == retiredPageAccent &&
                ((SolidColorBrush)menu.Foreground).Color == retiredMenuAccent,
                "Queued MainPage background/accent callbacks cannot apply distinct newer presentation to an unloaded owner.");
            host.Page.TestBindPresentation();
            Check(((SolidColorBrush)menu.Foreground).Color == ThemeSettingsService.GetEffectiveAccentColor(),
                "Rebinding a secondary page catches up the menu's actual foreground after an unbound accent change.");

            host.Page.TestUnbindPresentation();
            ThemeSettingsService.TestHighContrast = true;
            var contrastAccent = ThemeSettingsService.GetEffectiveAccentColor();
            ThemeSettingsService.TestHighContrast = false;
            var customAccent = contrastAccent == Colors.Orange ? Colors.Purple : Colors.Orange;
            ThemeSettingsService.AppAccentColor = customAccent;
            host.Page.TestBindPresentation();
            Check(((SolidColorBrush)menu.Foreground).Color == customAccent,
                "The secondary menu starts the contrast catch-up check with a distinct custom accent.");
            host.Page.TestUnbindPresentation();
            ThemeSettingsService.TestHighContrast = true;
            host.Page.TestBindPresentation();
            Check(((SolidColorBrush)menu.Foreground).Color == contrastAccent && contrastAccent != customAccent,
                "Rebinding a secondary page catches up a High Contrast change missed while unbound.");
            host.Page.TestUnbindPresentation();
            ThemeSettingsService.TestHighContrast = false;
            host.Page.TestBindPresentation();
            Check(((SolidColorBrush)menu.Foreground).Color == customAccent,
                "Rebinding after leaving High Contrast restores the secondary menu's current custom accent.");
            var retiredColor = ((SolidColorBrush)item.SelectionIndicatorForeground).Color;
            var coreUpdate = core.TestRefreshAccentPresentationAsync();
            core.Dispose();
            ThemeSettingsService.AppAccentColor = retiredColor == Colors.Purple ? Colors.Orange : Colors.Purple;
            Check(ThemeSettingsService.AppAccentColor != retiredColor, "The disposed workspace is challenged with a distinct newer accent.");
            await coreUpdate;
            Check(((SolidColorBrush)item.SelectionIndicatorForeground).Color == retiredColor,
                "Queued workspace accent work cannot touch a disposed tab strip.");
        }
        finally
        {
            ThemeSettingsService.TestHighContrast = contrast;
            ThemeSettingsService.AppAccentColor = accent;
            ThemeSettingsService.AppBackgroundPanelTintOpacity = tint;
        }
    }

    private static async Task VerifyEditorPreferencePresentationAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var core = ((TextEditor)host.Core.GetSelectedReadyEditor()).TestNativeCore;
        var font = ApplicationPreferences.EditorFontFamily;
        var size = ApplicationPreferences.EditorFontSize;
        var style = ApplicationPreferences.EditorFontStyle;
        var weight = ApplicationPreferences.EditorFontWeight;
        var wrap = ApplicationPreferences.EditorDefaultWordWrap;
        var numbers = ApplicationPreferences.EditorDisplayLineNumbers;
        var highlight = ApplicationPreferences.EditorDisplayLineHighlighter;
        var aids = ApplicationPreferences.EditorReadingAids;
        var status = ApplicationPreferences.ShowStatusBar;
        try
        {
            ApplicationPreferences.EditorFontFamily = "Arial";
            ApplicationPreferences.EditorFontSize = 22;
            ApplicationPreferences.EditorFontStyle = FontSlant.Italic;
            ApplicationPreferences.EditorFontWeight = 700;
            ApplicationPreferences.EditorDefaultWordWrap = true;
            ApplicationPreferences.EditorDisplayLineNumbers = false;
            ApplicationPreferences.EditorDisplayLineHighlighter = false;
            ApplicationPreferences.EditorReadingAids = ReadingAids.Whitespace;
            ApplicationPreferences.ShowStatusBar = false;
            await Task.Run(() => { core.TestStalePreferenceEvents(); host.Page.TestStatusVisibilityEvent(true); });
            await core.Dispatcher.CallOnUIThreadAsync(() => { });
            Check(core.FontFamily.Source == "Arial" && core.FontSize == 22 && core.FontStyle == Windows.UI.Text.FontStyle.Italic &&
                core.FontWeight.Weight == 700 && core.TextWrapping != TextWrapping.NoWrap && !core.DisplayLineNumbers &&
                !core.DisplayLineHighlighter && !host.Page.TestStatusBarVisible,
                "Background editor/status notifications apply latest preferences instead of their stale event payloads.");

            var capture = core.BeginWindowMove();
            try
            {
                ApplicationPreferences.EditorFontSize = 31;
                core.TestFontSizePreferenceEvent(9);
                await core.Dispatcher.CallOnUIThreadAsync(() => { });
                ApplicationPreferences.EditorFontSize = 33;
            }
            finally { capture.Dispose(); core.EndWindowMove(); }
            Check(core.FontSize == 33, "A coalesced preference reads the latest value when its move reservation releases.");

            host.Page.TestBindPresentation();
            ApplicationPreferences.ShowStatusBar = true;
            await host.Page.TestRefreshStatusPresentationAsync();
            var queuedStatus = host.Page.TestRefreshStatusPresentationAsync();
            host.Page.TestUnbindPresentation();
            ApplicationPreferences.ShowStatusBar = false;
            await queuedStatus;
            Check(host.Page.TestStatusBarVisible, "A queued status callback cannot remove a retired owner's status bar after a newer preference arrives.");
        }
        finally
        {
            ApplicationPreferences.EditorFontFamily = font;
            ApplicationPreferences.EditorFontSize = size;
            ApplicationPreferences.EditorFontStyle = style;
            ApplicationPreferences.EditorFontWeight = weight;
            ApplicationPreferences.EditorDefaultWordWrap = wrap;
            ApplicationPreferences.EditorDisplayLineNumbers = numbers;
            ApplicationPreferences.EditorDisplayLineHighlighter = highlight;
            ApplicationPreferences.EditorReadingAids = aids;
            ApplicationPreferences.ShowStatusBar = status;
            host.Page.TestBindPresentation();
        }
    }

    private static async Task VerifyOwnershipReleaseAsync(bool failShutdown)
    {
        var owner = Guid.NewGuid();
        var registry = new SessionRegistry();
        var scope = new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary };
        var service = new SessionService(scope, SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
        var releases = 0;
        var context = new WindowContext("Ownership shutdown tests", owner, true, owner, Window.Current.Dispatcher,
            service, registry.Register, () => releases++);
        var frame = new Frame();
        Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, null)), "The shutdown owner page navigates.");
        var page = (NotepadsMainPage)frame.Content;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Window.Current.Content = frame;
            Window.Current.Activate();
            await UntilAsync(() => page.TestStartupComplete, "The ownership fixture starts.");
            ((NotepadsCore)page.TestCore).TestTrackShutdownWork(release.Task);
            Check(await page.TestCloseWindowAsync().WaitAsync(TimeSpan.FromSeconds(15)) && releases == 0,
                "Standard window-close approval must retain routing ownership until native and session disposal completes.");
            var disposal = page.TestDisposeWindowAsync();
            Check(!disposal.IsCompleted && releases == 0, "Instance routing ownership remains held while native shutdown is pending.");
            if (failShutdown) release.TrySetException(new IOException("Injected tracked shutdown failure."));
            else release.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(15));
            await page.TestDisposeWindowAsync();
            Check(releases == (failShutdown ? 0 : 1), "Standard window disposal releases routing ownership once after success and retains it after failed shutdown proof.");
        }
        finally
        {
            release.TrySetResult();
            await page.TestDisposeWindowAsync();
            // The injected task owns no native work. Fixture cleanup may release
            // its private writer after asserting production's fail-closed policy.
            await service.DisposeAsync();
            Window.Current.Content = null;
        }
    }
}
