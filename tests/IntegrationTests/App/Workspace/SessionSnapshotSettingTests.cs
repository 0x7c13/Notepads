// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions.Recovery;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Contracts.Legacy;
using Notepads.Features.Sessions.Storage;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Views.Settings;
using Notepads.Presentation.Workspace;
using NotepadsEditorTests;
using NotepadsIntegrationTests;
using Windows.Storage;
using Windows.UI.Xaml.Controls;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class SessionSnapshotSettingTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        var preference = ApplicationPreferences.IsSessionSnapshotEnabled;
        try
        {
            await VerifyLatestOnAsync(admitted: false);
            await VerifyLatestOnAsync(admitted: true);
            await VerifyLatestOnAsync(admitted: false, closeImmediately: true);
            await VerifyLatestOnAsync(admitted: true, closeImmediately: true);
            await VerifyLastTabCloseAsync(admitted: false);
            await VerifyLastTabCloseAsync(admitted: true);
            await VerifyLastTabCloseAllowsNewActivationsAsync();
            await VerifyOffAcrossQueuedLastTabCloseAsync();
            await VerifyOffDuringWindowCloseAsync(discard: false);
            await VerifyOffDuringWindowCloseAsync(discard: true);
            await VerifyCloseOnlyOffRemainsObservableAsync();
            await VerifyCloseOnlyOffRemainsObservableAsync(deactivateDuringModal: true);
            await VerifyCloseOnlyOnResumesAsync(CloseOnlyOnPath.WindowCancel);
            await VerifyCloseOnlyOnResumesAsync(CloseOnlyOnPath.LastTabDiscard);
            await VerifyCloseOnlyOnResumesAsync(CloseOnlyOnPath.TabCancel);
            await VerifyCloseOnlyOnResumesAsync(CloseOnlyOnPath.EmptyLastTab);
            await VerifyWindowModalIntentAsync(latestEnabled: true);
            await VerifyWindowModalIntentAsync(latestEnabled: false);
            await VerifySnapshotToggleSynchronizationAsync();
            await VerifyFailedOffNotificationAsync(automatic: true);
            await VerifyFailedOffNotificationAsync(automatic: false);
            await VerifyNewExternalOffDoesNotInheritUserNotificationAsync();
            await VerifyFailedOffDuringWindowCloseAsync();
            await VerifyOffDuringNonLastTabCloseAsync();
            await VerifyExternalOffDuringTabReminderAsync(discard: false, lastTab: true);
            await VerifyExternalOffDuringTabReminderAsync(discard: true, lastTab: false);
            await VerifyExternalOffDuringTabReminderAsync(discard: true, lastTab: true);
            await VerifyDeferredUserOffRetainsNotificationAsync(discard: false);
            await VerifyDeferredUserOffRetainsNotificationAsync(discard: true);
            await VerifyLastTabCloseAsync(admitted: false, reenable: false);
            await VerifyActivationDuringCheckpointAsync(reactivate: false);
            await VerifyActivationDuringCheckpointAsync(reactivate: true);
            await VerifyStaleFailureAsync();
            await VerifySnapshotStoreFaultAsync(rollbackWrite: true);
            await VerifySnapshotStoreFaultAsync(rollbackWrite: false);
            foreach (var closePath in new[] { "window", "tab", "last-tab" })
                foreach (var enabled in new[] { false, true })
                    await VerifyCloseSnapshotReadFaultAsync(closePath, enabled);
            await VerifyDeferredResumeReadFaultAsync();
            await VerifyNoticeStartsFreshSnapshotWorkerAsync(enabled: false);
            await VerifyNoticeStartsFreshSnapshotWorkerAsync(enabled: true);
            await VerifyResetPausePreservedOnRejectedWindowCloseAsync();
        }
        finally
        {
            ApplicationPreferences.IsSessionSnapshotEnabled = preference;
        }
        log.AppendLine("PASS: snapshot settings reconcile reset admission, immediate window/last-tab close, checkpoint activation changes and stale failures.");
        log.AppendLine("PASS: modal activation applies the newest snapshot intent, deactivation preserves lazy close, and settings UI synchronizes without publishing another user write.");
        log.AppendLine("PASS: blocked recovery rolls OFF back to ON with one immediate checkpoint and one notice, retaining automatic/nonmodal versus user/modal behavior.");
        log.AppendLine("PASS: a newer external OFF discovered by failed user-OFF CAS stays nonmodal; a later real user OFF still offers recovery.");
        log.AppendLine("PASS: last-tab settling preserves new activations, and tab-close completion retains deferred user-OFF notification ownership.");
        log.AppendLine("PASS: window close rejected before pausing restoration preserves an active recovery reset pause and canceled restoration lifetime until reset finally.");
    }

    private static async Task VerifyLatestOnAsync(bool admitted, bool closeImmediately = false)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var controller = host.Page.TestController;
        var owner = host.Core.DocumentOwnerId;
        var editor = host.Core.GetSelectedReadyEditor();
        const string text = "snapshot settings العربية😀\r日本語 Ω\r";
        editor.TypeText(text);
        await host.Page.TestSnapshotSettingAsync(true);
        host.Page.TestController.StopSessionBackup();
        var original = await ReadEpochAsync(owner);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> pause = async () => { entered.TrySetResult(); await release.Task; };
        if (admitted) controller.RecoveryResetAdmitted = pause;
        else controller.BeforeRecoveryReset = pause;
        Task disabling = null, enabling = null;
        Task<bool> closing = null;
        try
        {
            disabling = host.Page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var generation = host.Page.TestSnapshotSettingGeneration;
            enabling = host.Page.TestSnapshotSettingAsync(true);
            await UntilAsync(() => host.Page.TestSnapshotSettingGeneration > generation,
                "The ON request must reach the settings coordinator before reset resumes.");
            Check(!enabling.IsCompleted, "The latest ON must wait for the preceding reset to settle.");
            if (closeImmediately)
            {
                closing = host.Page.TestCloseWindowAsync();
                Check(!host.Page.IsEnabled && !closing.IsCompleted,
                    "Immediate close must fence input and await the complete reset unwind.");
            }
            release.TrySetResult();
            await Task.WhenAll(disabling, enabling).WaitAsync(TimeSpan.FromSeconds(20));
            if (closing != null)
                Check(await closing.WaitAsync(TimeSpan.FromSeconds(20)),
                    "The primary window must approve immediate close after OFF/ON, without a spurious backup failure.");
            host.Page.TestController.StopSessionBackup();
            Check(ApplicationPreferences.IsSessionSnapshotEnabled && host.Page.TestController.IsBackupEnabled == !closeImmediately,
                "The latest ON must remain enabled until an approved close finishes its terminal checkpoint.");
            var epoch = await ReadEpochAsync(owner);
            Check(admitted ? epoch != original : epoch == original,
                "Only a reset that passed admission may retire the old epoch.");
            await host.Page.TestDisposeWindowAsync();
            await using var restarted = SessionTestProtocol.CreateService(owner);
            using var recovered = await SessionTestProtocol.MaterializeAsync(restarted, new DocumentLoadOptions(), CancellationToken.None);
            Check(recovered.Documents.Count == 1, "ON must complete with a recoverable checkpoint, without waiting for another timer tick.");
            await using var native = await SessionTestDocument.FromPreparedAsync(owner, recovered.Documents.Single());
            Check(native.Editor.GetText(1000) == text, "The converged checkpoint must restore the exact unsaved Unicode draft.");
        }
        finally
        {
            release.TrySetResult();
            if (disabling != null) await disabling;
            if (enabling != null) await enabling;
            if (closing != null) await closing;
            controller.BeforeRecoveryReset = null;
            controller.RecoveryResetAdmitted = null;
        }
    }

    private static async Task VerifyLastTabCloseAsync(bool admitted, bool reenable = true)
    {
        var exitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;
        await using var host = await FeatureTestHost.CreateAsync();
        var controller = host.Page.TestController;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> pause = async () => { entered.TrySetResult(); await release.Task; };
        Task disabling = null, enabling = null;
        try
        {
            ApplicationPreferences.ExitWhenLastTabClosed = false;
            await host.Page.TestSnapshotSettingAsync(true);
            var original = await ReadEpochAsync(host.Core.DocumentOwnerId);
            var legacy = await SeedLegacyMarkerAsync(host.Core.DocumentOwnerId);
            if (admitted) controller.RecoveryResetAdmitted = pause;
            else controller.BeforeRecoveryReset = pause;
            disabling = host.Page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (reenable) enabling = host.Page.TestSnapshotSettingAsync(true);
            // Exercise the final deletion boundary shared by confirmed tab closes
            // and moves; this avoids blocking the reset behind a close decision.
            var closed = host.Core.GetSelectedTab();
            host.Core.DeleteTab(closed);
            Check(host.Page.TestLastTabCloseInProgress && host.Core.GetTabCount() == 0,
                "The final-tab handler must await the held reset before saving or creating a replacement.");
            release.TrySetResult();
            await Task.WhenAll(disabling, enabling ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(20));
            await UntilAsync(() => !host.Page.TestLastTabCloseInProgress && host.Core.GetTabCount() == 1,
                "The final-tab handler must finish and create its editable fallback.");
            Check(controller.IsBackupEnabled == reenable && host.Core.GetSelectedReadyEditor() != null &&
                DialogManager.ActiveDialog == null,
                "The final deletion boundary must preserve the latest snapshot intent without a false recovery-error dialog.");
            if (!reenable)
                await RequireResetAsync(host.Core.DocumentOwnerId, original, legacy);
        }
        finally
        {
            release.TrySetResult();
            if (disabling != null) await disabling;
            if (enabling != null) await enabling;
            controller.BeforeRecoveryReset = null;
            controller.RecoveryResetAdmitted = null;
            ApplicationPreferences.ExitWhenLastTabClosed = exitWhenClosed;
        }
    }

    private static async Task VerifyLastTabCloseAllowsNewActivationsAsync()
    {
        var exitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var core = (NotepadsCore)host.Core;
        await page.TestSnapshotSettingAsync(false);
        var firstFile = await host.Folder.CreateFileAsync("first-after-last-tab-close.txt");
        var secondFile = await host.Folder.CreateFileAsync("second-after-last-tab-close.txt");
        await FileIO.WriteTextAsync(firstFile, "first activation العربية😀");
        await FileIO.WriteTextAsync(secondFile, "second activation 日本語😀");
        var checkpointEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheckpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFileEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondFile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.BeforeSnapshotSettingCheckpoint = async () =>
        {
            page.BeforeSnapshotSettingCheckpoint = null;
            checkpointEntered.TrySetResult();
            await releaseCheckpoint.Task;
        };
        var preparations = 0;
        core.BeforeFilePreparation = async () =>
        {
            if (++preparations != 2) return;
            secondFileEntered.TrySetResult();
            await releaseSecondFile.Task;
        };
        Task enabling = null, activating = null;
        try
        {
            ApplicationPreferences.ExitWhenLastTabClosed = true;
            enabling = page.TestSnapshotSettingAsync(true);
            await checkpointEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            core.DeleteTab(core.GetSelectedTab());
            Check(page.TestLastTabCloseInProgress && core.GetTabCount() == 0,
                "The last-tab handler must await the held ON checkpoint before it can decide to exit.");
            activating = page.ActivateFilesAsync(new IStorageItem[] { firstFile, secondFile });
            await secondFileEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(page.TestLastTabCloseInProgress && core.GetTabCount() == 1 &&
                core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(firstFile) == true && !activating.IsCompleted,
                "A real activation must install its first ready tab and retain the second open while last-tab settling waits.");
            releaseCheckpoint.TrySetResult();
            await enabling.WaitAsync(TimeSpan.FromSeconds(20));
            await UntilAsync(() => !page.TestLastTabCloseInProgress,
                "The last-tab handler must abandon exit after its awaited work observes the new roster.");
            releaseSecondFile.TrySetResult();
            await activating.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!core.IsClosing && page.IsEnabled && core.GetTabCount() == 2 &&
                core.GetTabs()[0].ReadyEditor?.GetText() == "first activation العربية😀" &&
                core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(secondFile) == true &&
                core.GetSelectedReadyEditor().GetText() == "second activation 日本語😀" && DialogManager.ActiveDialog == null,
                "A superseded last-tab exit must preserve both activated files without cancelling the in-flight second open.");
        }
        finally
        {
            releaseCheckpoint.TrySetResult();
            releaseSecondFile.TrySetResult();
            if (enabling != null) await enabling;
            if (activating != null) await activating;
            page.BeforeSnapshotSettingCheckpoint = null;
            core.BeforeFilePreparation = null;
            ApplicationPreferences.ExitWhenLastTabClosed = exitWhenClosed;
        }
    }

    private static async Task VerifyOffDuringWindowCloseAsync(bool discard)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var owner = host.Core.DocumentOwnerId;
        const string text = "close cancellation keeps draft العربية 日本語 😀";
        host.Core.GetSelectedReadyEditor().TypeText(text);
        await page.TestSnapshotSettingAsync(true);
        var original = await ReadEpochAsync(owner);
        var legacy = await SeedLegacyMarkerAsync(owner);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.BeforeRecoveryReset = async () => { entered.TrySetResult(); await release.Task; };
        Task disabling = null;
        Task<bool> closing = null;
        try
        {
            disabling = page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var intent = ApplicationPreferences.CurrentSessionSnapshotSetting;
            closing = page.TestCloseWindowAsync();
            Check(!page.IsEnabled && !host.Core.IsClosing && !closing.IsCompleted,
                "Close must fence input while keeping current OFF reset admission available.");
            release.TrySetResult();
            await disabling.WaitAsync(TimeSpan.FromSeconds(20));
            await ChooseDialogAsync(closing, discard ? "SecondaryButton" : "CloseButton", whileDialogOpen: async () =>
            {
                await RequireResetAsync(owner, original, legacy);
                Check(!ApplicationPreferences.IsSessionSnapshotEnabled && !controller.IsBackupEnabled,
                    "The real save reminder must open only after OFF is durable.");
            });
            Check(await closing == discard && ApplicationPreferences.CurrentSessionSnapshotSetting == intent,
                "Cancel/Discard must preserve the completed OFF intent and return the real close decision.");
            if (!discard)
                Check(page.IsEnabled && !host.Core.IsClosing && host.Core.GetSelectedReadyEditor().GetText() == text,
                    "The real save-reminder Cancel must keep the exact unsaved draft editable.");
            await RequireResetAsync(owner, original, legacy);
        }
        finally
        {
            release.TrySetResult();
            if (disabling != null) await disabling;
            if (closing != null) await closing;
            controller.BeforeRecoveryReset = null;
        }
    }

    private static async Task VerifyOffAcrossQueuedLastTabCloseAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var core = (NotepadsCore)host.Core;
        var first = core.GetSelectedTab();
        first.ReadyEditor.TypeText("first queued close 日本語😀");
        var secondEditor = await core.CreateNewTextEditorAsync("second queued close");
        secondEditor.TypeText("last tab moved while OFF resumes العربية😀");
        core.OpenTextEditor(secondEditor);
        var second = core.GetSelectedTab();
        await page.TestSnapshotSettingAsync(true);
        Check(await page.TestController.SaveSessionAsync(), "The queued-close fixture publishes both dirty tabs before OFF.");
        var epoch = await ReadEpochAsync(core.DocumentOwnerId);
        var legacy = await SeedLegacyMarkerAsync(core.DocumentOwnerId);
        Task firstClose = null, secondClose = null;
        var removedAtResume = false;
        try
        {
            firstClose = page.TestCloseTabAsync(first);
            await UntilAsync(() => DialogManager.ActiveDialog is SetCloseSaveReminderDialog,
                "The first dirty close must own the real reminder before a second close queues.");
            secondClose = page.TestCloseTabAsync(second);
            await page.TestSnapshotSettingAsync(false);
            Check(page.TestSnapshotSettingDeferred && page.TestTabCloseTailPending,
                "OFF remains deferred while the first reminder holds restoration and the second close waits behind it.");
            page.TestAfterTabCloseRestorationResumed = () =>
            {
                page.TestAfterTabCloseRestorationResumed = null;
                Check(page.TestTabCloseTailPending && !page.TestSnapshotSettingTask.IsCompleted,
                    "The last-tab removal races the resumed OFF continuation before the queued close tail completes.");
                removedAtResume = true;
                core.DeleteTab(second);
            };
            await ChooseDialogAsync(firstClose, "SecondaryButton");
            await secondClose.WaitAsync(TimeSpan.FromSeconds(20));
            await UntilAsync(() => !page.TestLastTabCloseInProgress, "Last-tab close must settle the resumed OFF before creating its replacement.");
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(removedAtResume && !ApplicationPreferences.IsSessionSnapshotEnabled && !page.TestController.IsBackupEnabled &&
                core.GetSelectedReadyEditor() != null && page.IsEnabled,
                "The resumed OFF survives last-tab close admission and leaves an editable replacement without restarting backup.");
            await RequireResetAsync(core.DocumentOwnerId, epoch, legacy);
        }
        finally
        {
            page.TestAfterTabCloseRestorationResumed = null;
            DialogManager.ActiveDialog?.Hide();
            if (firstClose != null) await firstClose.WaitAsync(TimeSpan.FromSeconds(20));
            if (secondClose != null) await secondClose.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    internal static async Task<string> SeedLegacyMarkerAsync(Guid owner)
    {
        var fileName = SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json";
        File.WriteAllText(Path.Combine(ApplicationData.Current.LocalFolder.Path, fileName), "{\"Version\":1,\"TextEditors\":[]}");
        var (_, fingerprint, error) = await SessionManifestStore.ReadLegacyAsync(fileName, CancellationToken.None);
        Check(error == null && fingerprint != null, "The OFF close fixture must have a valid immutable legacy source.");
        return fingerprint;
    }

    private static async Task VerifyCloseOnlyOffRemainsObservableAsync(bool deactivateDuringModal = false)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var owner = host.Core.DocumentOwnerId;
        host.Core.GetSelectedReadyEditor().TypeText("close-only policy keeps its delta العربية😀");
        await page.TestSnapshotSettingAsync(true);
        var original = await ReadEpochAsync(owner);
        var legacy = await SeedLegacyMarkerAsync(owner);
        var cached = ApplicationPreferences.CurrentSessionSnapshotSetting;
        var external = new SessionSnapshotSettingStore(ApplicationData.Current.LocalFolder.Path,
            SettingsKey.EditorEnableSessionBackupAndRestoreBool, SettingsKey.EditorSessionSnapshotRevisionStr,
            ApplicationSettingsStore.Read, ApplicationSettingsStore.Write);
        var intent = external.Write(false);
        var closing = page.TestCloseWindowAsync();
        await ChooseDialogAsync(closing, "CloseButton", whileDialogOpen: async () =>
        {
            if (deactivateDuringModal)
            {
                page.TestSessionWindowActivation(active: true);
                page.TestSessionWindowActivation(active: false);
            }
            Check(ApplicationPreferences.CurrentSessionSnapshotSetting == cached &&
                !controller.IsBackupEnabled && !controller.TestHasSessionBackupTimer &&
                await ReadEpochAsync(owner) == original,
                "An idle close must peek OFF and stop backup without consuming its cache delta or resetting before Cancel.");
        });
        Check(!await closing && page.IsEnabled && !controller.IsBackupEnabled &&
            !controller.TestHasSessionBackupTimer && ApplicationPreferences.CurrentSessionSnapshotSetting == cached,
            "Cancel after an OFF peek must keep backup stopped and leave activation's delta intact.");
        page.TestSessionWindowActivation(active: true);
        await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
        Check(ApplicationPreferences.CurrentSessionSnapshotSetting == intent && !controller.IsBackupEnabled,
            "The next real activation path must still observe and apply the external OFF.");
        await RequireResetAsync(owner, original, legacy);
    }

    private enum CloseOnlyOnPath { WindowCancel, LastTabDiscard, TabCancel, EmptyLastTab }

    private static SessionSnapshotSettingStore ExternalSettings() => new(ApplicationData.Current.LocalFolder.Path,
        SettingsKey.EditorEnableSessionBackupAndRestoreBool, SettingsKey.EditorSessionSnapshotRevisionStr,
        ApplicationSettingsStore.Read, ApplicationSettingsStore.Write);

    private static async Task VerifyWindowModalIntentAsync(bool latestEnabled)
    {
        await using var host = await FeatureTestHost.CreateAsync(isPrimaryInstance: false);
        var page = host.Page;
        var controller = page.TestController;
        var owner = host.Core.DocumentOwnerId;
        await page.TestSnapshotSettingAsync(true);
        if (!latestEnabled) await page.TestSnapshotSettingAsync(false);
        page.TestSessionWindowActivation(active: false);
        host.Core.GetSelectedReadyEditor().TypeText("modal newest intent العربية😀");
        var cached = ApplicationPreferences.CurrentSessionSnapshotSetting;
        Guid epoch;
        using (await SessionRecoveryTransaction.EnterAsync())
            epoch = (await SessionRecoveryCatalog.ReadScopeAsync(owner)).Stamp.EpochId;
        var legacy = await SeedLegacyMarkerAsync(owner);
        var external = ExternalSettings();
        external.Write(!latestEnabled);
        var checkpointObserved = false;
        page.BeforeSnapshotSettingCheckpoint = () => { checkpointObserved = true; return Task.CompletedTask; };
        SessionSnapshotSetting latest = default;
        try
        {
            var closing = page.TestCloseWindowAsync();
            await ChooseDialogAsync(closing, "CloseButton", whileDialogOpen: () =>
            {
                latest = external.Write(latestEnabled);
                page.TestSessionWindowActivation(active: true);
                Check(ApplicationPreferences.CurrentSessionSnapshotSetting == cached,
                    "The window-close modal must defer its real activation refresh until the decision ends.");
                return Task.CompletedTask;
            });
            Check(!await closing && page.IsEnabled, "Cancel must restore the secondary window for editing.");
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(ApplicationPreferences.CurrentSessionSnapshotSetting == latest && controller.IsBackupEnabled == latestEnabled &&
                controller.TestHasSessionBackupTimer == latestEnabled && checkpointObserved == latestEnabled,
                "Cancel must consume the suppressed activation and apply the newest ON or OFF through its normal path.");
            if (!latestEnabled) await RequireResetAsync(owner, epoch, legacy);
        }
        finally { page.BeforeSnapshotSettingCheckpoint = null; }
    }

    private static async Task VerifySnapshotToggleSynchronizationAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        await host.Page.TestSnapshotSettingAsync(true);
        var advanced = await SettingsAsync<AdvancedSettingsPage>(host.Page, "Advanced");
        var toggle = Named<ToggleSwitch>(advanced, "EnableSessionSnapshotToggleSwitch");
        var generation = host.Page.TestSnapshotSettingGeneration;
        var userChanges = 0;
        void UserChanged(object sender, bool enabled) => ++userChanges;
        ApplicationPreferences.OnSessionBackupAndRestoreOptionChanged += UserChanged;
        try
        {
            var external = ExternalSettings();
            external.Write(false);
            Check(ApplicationPreferences.RefreshSessionSnapshotSetting(), "The UI fixture must observe a real external OFF revision.");
            await UntilAsync(() => !toggle.IsOn, "A refreshed external OFF must update the visible Advanced toggle.");
            Check(ApplicationPreferences.TryRestoreSessionSnapshotSetting(ApplicationPreferences.CurrentSessionSnapshotSetting),
                "The UI fixture must successfully restore the observed OFF to ON.");
            await UntilAsync(() => toggle.IsOn, "A CAS rollback must update the visible toggle to the actual ON setting.");
            Check(userChanges == 0 && host.Page.TestSnapshotSettingGeneration == generation,
                "Cache/UI synchronization must never publish a user write or independently enqueue session work.");
            toggle.IsOn = false;
            await host.Page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(userChanges == 1 && !ApplicationPreferences.IsSessionSnapshotEnabled && !host.Page.TestController.IsBackupEnabled,
                "The first real click after synchronization must publish and apply exactly one OFF intent.");
        }
        finally
        {
            ApplicationPreferences.OnSessionBackupAndRestoreOptionChanged -= UserChanged;
            await CloseSettingsAsync(host.Page);
        }
    }

    private sealed class NotificationRecorder : INotificationDelegate
    {
        internal int Count;
        internal Action OnNotification;
        public void PostNotification(string notification, int duration) { ++Count; OnNotification?.Invoke(); }
    }

    private static async Task VerifyFailedOffNotificationAsync(bool automatic)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        await page.TestSnapshotSettingAsync(true);
        var stray = Path.Combine(RecoveryRootStore.CreateStore().Paths.ScopePath(host.Core.DocumentOwnerId), "Unrecognized");
        Directory.CreateDirectory(stray);
        var notifications = new NotificationRecorder();
        NotificationCenter.Instance.SetNotificationDelegate(notifications);
        var userChanges = 0;
        var checkpoints = 0;
        void UserChanged(object sender, bool enabled) => ++userChanges;
        ApplicationPreferences.OnSessionBackupAndRestoreOptionChanged += UserChanged;
        page.BeforeSnapshotSettingCheckpoint = () => { ++checkpoints; return Task.CompletedTask; };
        try
        {
            if (automatic)
            {
                page.TestSessionWindowActivation(active: false);
                ExternalSettings().Write(false);
                await page.TestEnteredBackgroundAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
            else _ = page.TestSnapshotSettingAsync(false);
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(ApplicationPreferences.IsSessionSnapshotEnabled && page.TestController.IsBackupEnabled &&
                page.TestController.IsRecoveryBlocked && checkpoints == 1 && userChanges == (automatic ? 0 : 1),
                "A failed OFF must safely roll back, immediately attempt one ON checkpoint and avoid another user-change event.");
            if (automatic)
            {
                Check(DialogManager.ActiveDialog == null && notifications.Count == 1,
                    "One background invocation must issue one nonmodal notice across OFF failure, rollback checkpoint and final save.");
                await page.TestEnteredBackgroundAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Check(DialogManager.ActiveDialog == null && notifications.Count == 2 && checkpoints == 1 && userChanges == 0,
                    "A later independent background failure must notify again without another rollback or user write.");
            }
            else
            {
                await UntilAsync(() => DialogManager.ActiveDialog is SessionCorruptionErrorDialog,
                    "A user-initiated OFF failure may offer the recovery folder.");
                Check(notifications.Count == 0, "The failed rollback checkpoint must not add a second notice behind the recovery dialog.");
            }
        }
        finally
        {
            page.TestController.StopSessionBackup();
            page.BeforeSnapshotSettingCheckpoint = null;
            ApplicationPreferences.OnSessionBackupAndRestoreOptionChanged -= UserChanged;
            DialogManager.ActiveDialog?.Hide();
            await UntilAsync(() => DialogManager.ActiveDialog == null, "The failure dialog must unwind before fixture disposal.");
            NotificationCenter.Instance.SetNotificationDelegate(page);
            Directory.Delete(stray);
        }
    }

    private static async Task VerifyNewExternalOffDoesNotInheritUserNotificationAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        await page.TestSnapshotSettingAsync(true);
        var stray = Path.Combine(RecoveryRootStore.CreateStore().Paths.ScopePath(host.Core.DocumentOwnerId), "Unrecognized");
        Directory.CreateDirectory(stray);
        var notifications = new NotificationRecorder();
        NotificationCenter.Instance.SetNotificationDelegate(notifications);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetAttempts = 0;
        var checkpoints = 0;
        var userChanges = 0;
        void UserChanged(object sender, bool enabled) => ++userChanges;
        ApplicationPreferences.OnSessionBackupAndRestoreOptionChanged += UserChanged;
        controller.BeforeRecoveryReset = async () =>
        {
            if (++resetAttempts != 1) return;
            entered.TrySetResult();
            await release.Task;
            throw new IOException("The older user's OFF failed after another process published a newer OFF.");
        };
        page.BeforeSnapshotSettingCheckpoint = () => { ++checkpoints; return Task.CompletedTask; };
        Task disabling = null, localRetry = null;
        try
        {
            disabling = page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            page.TestSessionWindowActivation(active: false);
            var older = ApplicationPreferences.CurrentSessionSnapshotSetting;
            var generation = page.TestSnapshotSettingGeneration;
            var external = ExternalSettings();
            external.Write(true);
            var latest = external.Write(false);
            Check(older != latest && ApplicationPreferences.CurrentSessionSnapshotSetting == older &&
                page.TestSnapshotSettingGeneration == generation,
                "The newer external OFF must remain unseen until the older failure's CAS observes it.");
            release.TrySetResult();
            await disabling.WaitAsync(TimeSpan.FromSeconds(20));
            Check(resetAttempts == 2 && checkpoints == 1 && userChanges == 1 &&
                ApplicationPreferences.IsSessionSnapshotEnabled && controller.IsBackupEnabled && controller.IsRecoveryBlocked,
                "The stale user failure must adopt the newer OFF, whose independent failure rolls back and checkpoints once.");
            Check(DialogManager.ActiveDialog == null && notifications.Count == 1,
                "A newer external OFF must report one nonmodal failure without inheriting the superseded user's dialog permission.");

            localRetry = page.TestSnapshotSettingAsync(false);
            await localRetry.WaitAsync(TimeSpan.FromSeconds(20));
            await UntilAsync(() => DialogManager.ActiveDialog is SessionCorruptionErrorDialog,
                "A later real user OFF must retain permission to offer the recovery folder.");
            Check(resetAttempts == 3 && checkpoints == 2 && userChanges == 2 && notifications.Count == 1,
                "The later user's rollback must show its recovery dialog without another nonmodal checkpoint-failure notice.");
        }
        finally
        {
            release.TrySetResult();
            if (disabling != null) await disabling;
            if (localRetry != null) await localRetry;
            controller.StopSessionBackup();
            controller.BeforeRecoveryReset = null;
            page.BeforeSnapshotSettingCheckpoint = null;
            ApplicationPreferences.OnSessionBackupAndRestoreOptionChanged -= UserChanged;
            DialogManager.ActiveDialog?.Hide();
            await UntilAsync(() => DialogManager.ActiveDialog == null, "The mixed-source failure dialog must unwind before fixture disposal.");
            NotificationCenter.Instance.SetNotificationDelegate(page);
            Directory.Delete(stray);
        }
    }

    private static async Task VerifyCloseOnlyOnResumesAsync(CloseOnlyOnPath path)
    {
        var exitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;
        await using var host = await FeatureTestHost.CreateAsync(isPrimaryInstance: false);
        var page = host.Page;
        var controller = page.TestController;
        var owner = host.Core.DocumentOwnerId;
        const string text = "cancelled close resumes external ON العربية😀";
        await page.TestSnapshotSettingAsync(false);
        page.TestSessionWindowActivation(active: path != CloseOnlyOnPath.WindowCancel);
        if (path != CloseOnlyOnPath.EmptyLastTab) host.Core.GetSelectedReadyEditor().TypeText(text);
        var originalTab = host.Core.GetSelectedTab();
        var cached = ApplicationPreferences.CurrentSessionSnapshotSetting;
        var external = new SessionSnapshotSettingStore(ApplicationData.Current.LocalFolder.Path,
            SettingsKey.EditorEnableSessionBackupAndRestoreBool, SettingsKey.EditorSessionSnapshotRevisionStr,
            ApplicationSettingsStore.Read, ApplicationSettingsStore.Write);
        var intent = external.Write(true);
        var checkpointObserved = false;
        page.BeforeSnapshotSettingCheckpoint = () =>
        {
            checkpointObserved = true;
            return Task.CompletedTask;
        };
        try
        {
            ApplicationPreferences.ExitWhenLastTabClosed = false;
            if (path == CloseOnlyOnPath.LastTabDiscard)
            {
                var closing = page.TestCloseTabAsync(originalTab);
                await ChooseDialogAsync(closing, "SecondaryButton");
                await UntilAsync(() => !page.TestLastTabCloseInProgress && host.Core.GetTabCount() == 1 &&
                    !host.Core.ContainsTab(originalTab) && host.Core.GetSelectedReadyEditor() != null,
                    "Closing the last tab must return an editable fallback window.");
                Check(host.Core.GetSelectedTab().Id != originalTab.Id,
                    "Last-tab Discard must replace the original tab rather than observing a no-op close.");
            }
            else if (path == CloseOnlyOnPath.WindowCancel)
            {
                var closing = page.TestCloseWindowAsync();
                await ChooseDialogAsync(closing, "CloseButton", whileDialogOpen: () =>
                {
                    Check(ApplicationPreferences.CurrentSessionSnapshotSetting == cached && controller.IsBackupEnabled,
                        "The close-only ON peek must not consume the cached OFF before the modal decision.");
                    // A close from an inactive taskbar thumbnail can activate the
                    // window while its close guard still owns the modal decision.
                    page.TestSessionWindowActivation(active: true);
                    Check(ApplicationPreferences.CurrentSessionSnapshotSetting == cached,
                        "Activation during a window close must retain its close-only cache delta.");
                    return Task.CompletedTask;
                });
                Check(!await closing && page.IsEnabled && host.Core.GetSelectedReadyEditor().GetText() == text,
                    "Cancel must retain the exact secondary-window draft and restore editing.");
            }
            else
            {
                var closing = page.TestCloseTabAsync(originalTab);
                if (path == CloseOnlyOnPath.TabCancel) await ChooseDialogAsync(closing, "CloseButton");
                else await closing;
                Check(host.Core.ContainsTab(originalTab) && host.Core.GetSelectedReadyEditor().GetText() ==
                    (path == CloseOnlyOnPath.EmptyLastTab ? string.Empty : text),
                    "Tab Cancel and an unchanged empty last-tab close must retain the exact original tab.");
            }
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(ApplicationPreferences.CurrentSessionSnapshotSetting == intent && controller.IsBackupEnabled &&
                controller.TestHasSessionBackupTimer && checkpointObserved,
                "Returning from a close-only ON peek must apply the external ON, checkpoint and resume the active timer.");
            await ReadEpochAsync(owner);
            if (path is CloseOnlyOnPath.WindowCancel or CloseOnlyOnPath.TabCancel)
            {
                await page.TestDisposeWindowAsync();
                await using var restarted = SessionTestProtocol.CreateService(owner);
                using var recovered = await SessionTestProtocol.MaterializeAsync(restarted, new DocumentLoadOptions(), CancellationToken.None);
                Check(recovered.Documents.Count == 1, "The resumed ON checkpoint must retain the cancelled-close draft.");
                await using var native = await SessionTestDocument.FromPreparedAsync(owner, recovered.Documents.Single());
                Check(native.Editor.GetText(1000) == text, "The resumed checkpoint must restore the exact draft without another activation.");
            }
        }
        finally
        {
            page.BeforeSnapshotSettingCheckpoint = null;
            ApplicationPreferences.ExitWhenLastTabClosed = exitWhenClosed;
        }
    }

    private static async Task VerifyOffDuringNonLastTabCloseAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var owner = host.Core.DocumentOwnerId;
        var closingTab = host.Core.GetSelectedTab();
        var keptEditor = await host.Core.CreateNewTextEditorAsync("kept tab");
        host.Core.OpenTextEditor(keptEditor);
        await page.TestSnapshotSettingAsync(true);
        var original = await ReadEpochAsync(owner);
        var legacy = await SeedLegacyMarkerAsync(owner);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.BeforeRecoveryReset = async () => { entered.TrySetResult(); await release.Task; };
        Task disabling = null, closing = null;
        try
        {
            disabling = page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            closing = page.TestCloseTabAsync(closingTab);
            Check(!page.IsEnabled && !closing.IsCompleted,
                "A non-last tab close must fence input and drain OFF before pausing restoration.");
            release.TrySetResult();
            await Task.WhenAll(disabling, closing).WaitAsync(TimeSpan.FromSeconds(20));
            Check(!ApplicationPreferences.IsSessionSnapshotEnabled && !controller.IsBackupEnabled &&
                host.Core.GetTabCount() == 1 && ReferenceEquals(host.Core.GetSelectedReadyEditor(), keptEditor),
                "Closing a non-last tab must retain its neighbor and complete OFF without a false rollback.");
            await RequireResetAsync(owner, original, legacy);
        }
        finally
        {
            release.TrySetResult();
            if (disabling != null) await disabling;
            if (closing != null) await closing;
            controller.BeforeRecoveryReset = null;
        }
    }

    private static async Task VerifyExternalOffDuringTabReminderAsync(bool discard, bool lastTab)
    {
        var exitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var owner = host.Core.DocumentOwnerId;
        const string text = "modal external preference العربية😀";
        var closingTab = host.Core.GetSelectedTab();
        closingTab.ReadyEditor.TypeText(text);
        Notepads.Presentation.Controls.TextEditor.ITextEditor keptEditor = null;
        if (!lastTab)
        {
            keptEditor = await host.Core.CreateNewTextEditorAsync("kept modal neighbor");
            host.Core.OpenTextEditor(keptEditor);
        }
        await page.TestSnapshotSettingAsync(true);
        var original = await ReadEpochAsync(owner);
        var legacy = await SeedLegacyMarkerAsync(owner);
        SessionSnapshotSetting externalIntent = default;
        try
        {
            ApplicationPreferences.ExitWhenLastTabClosed = false;
            var closing = page.TestCloseTabAsync(closingTab);
            await ChooseDialogAsync(closing, discard ? "SecondaryButton" : "CloseButton", whileDialogOpen: async () =>
            {
                // Publish as another process, then run the same refresh/defer
                // path used by the real CoreWindow activation handler.
                var external = new SessionSnapshotSettingStore(ApplicationData.Current.LocalFolder.Path,
                    SettingsKey.EditorEnableSessionBackupAndRestoreBool, SettingsKey.EditorSessionSnapshotRevisionStr,
                    ApplicationSettingsStore.Read, ApplicationSettingsStore.Write);
                externalIntent = external.Write(false);
                page.TestSessionWindowActivation(active: true);
                await Task.Yield();
                Check(page.TestSnapshotSettingDeferred && !page.TestController.IsBackupEnabled &&
                    !ApplicationPreferences.IsSessionSnapshotEnabled &&
                    ApplicationPreferences.CurrentSessionSnapshotSetting == externalIntent,
                    "Activation during the modal pause must retain OFF without a reset or a false CAS rollback.");
            });
            await UntilAsync(() => !page.TestLastTabCloseInProgress && !page.TestSnapshotSettingDeferred,
                "After the actual modal choice, the deferred intent must resume after its parents release restoration.");
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!ApplicationPreferences.IsSessionSnapshotEnabled && !page.TestController.IsBackupEnabled &&
                ApplicationPreferences.CurrentSessionSnapshotSetting == externalIntent && DialogManager.ActiveDialog == null,
                "Cancel/non-last Discard/last Discard must finish the same external OFF without a false failure dialog.");
            if (!discard)
                Check(host.Core.ContainsTab(closingTab) && closingTab.ReadyEditor.GetText() == text,
                    "Cancel must retain the exact unsaved tab after deferred OFF completes.");
            else if (!lastTab)
                Check(host.Core.GetTabCount() == 1 && ReferenceEquals(host.Core.GetSelectedReadyEditor(), keptEditor),
                    "Non-last Discard must retain the selected neighboring editor.");
            else
                Check(host.Core.GetTabCount() == 1 && host.Core.GetSelectedReadyEditor() != null,
                    "Last Discard must finish with its editable fallback tab.");
            await RequireResetAsync(owner, original, legacy);
        }
        finally { ApplicationPreferences.ExitWhenLastTabClosed = exitWhenClosed; }
    }

    private static async Task VerifyDeferredUserOffRetainsNotificationAsync(bool discard)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var closingTab = host.Core.GetSelectedTab();
        const string text = "deferred user policy العربية 日本語 😀";
        closingTab.ReadyEditor.TypeText(text);
        var keptEditor = await host.Core.CreateNewTextEditorAsync("kept deferred-policy neighbor");
        host.Core.OpenTextEditor(keptEditor);
        await page.TestSnapshotSettingAsync(true);
        var stray = Path.Combine(RecoveryRootStore.CreateStore().Paths.ScopePath(host.Core.DocumentOwnerId), "Unrecognized");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.BeforeRecoveryReset = async () =>
        {
            controller.BeforeRecoveryReset = null;
            // Discard's explicit close has already committed before its lease
            // releases this deferred OFF. Block only the subsequent reset.
            Directory.CreateDirectory(stray);
            entered.TrySetResult();
            await release.Task;
        };
        var notifications = new NotificationRecorder();
        NotificationCenter.Instance.SetNotificationDelegate(notifications);
        var checkpoints = 0;
        page.BeforeSnapshotSettingCheckpoint = () => { ++checkpoints; return Task.CompletedTask; };
        Task closing = null;
        long deferredGeneration = 0;
        try
        {
            closing = page.TestCloseTabAsync(closingTab);
            await ChooseDialogAsync(closing, discard ? "SecondaryButton" : "CloseButton", whileDialogOpen: () =>
            {
                _ = page.TestSnapshotSettingAsync(false);
                deferredGeneration = page.TestSnapshotSettingGeneration;
                Check(page.TestSnapshotSettingDeferred && !ApplicationPreferences.IsSessionSnapshotEnabled &&
                    !controller.IsBackupEnabled,
                    "A user OFF arriving during the reminder must remain deferred with backup stopped.");
                return Task.CompletedTask;
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(page.TestSnapshotSettingGeneration == deferredGeneration + 1 && page.IsEnabled &&
                host.Core.ContainsTab(closingTab) == !discard && host.Core.GetTab(keptEditor) != null,
                "Ending the tab-close decision must resume its user OFF exactly once without replacing it with an automatic request.");
            release.TrySetResult();
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            await UntilAsync(() => DialogManager.ActiveDialog is SessionCorruptionErrorDialog,
                "The resumed user OFF must retain permission to offer recovery when its reset fails.");
            Check(ApplicationPreferences.IsSessionSnapshotEnabled && controller.IsBackupEnabled &&
                controller.IsRecoveryBlocked && checkpoints == 1 && notifications.Count == 0,
                "The deferred user's failed OFF must roll back with one checkpoint and one recovery dialog, without a duplicate toast.");
            if (!discard) Check(closingTab.ReadyEditor.GetText() == text,
                "Cancel must retain the exact draft while its deferred user OFF rolls back.");
        }
        finally
        {
            release.TrySetResult();
            if (closing != null) await closing;
            await page.TestSnapshotSettingTask;
            controller.StopSessionBackup();
            controller.BeforeRecoveryReset = null;
            page.BeforeSnapshotSettingCheckpoint = null;
            DialogManager.ActiveDialog?.Hide();
            await UntilAsync(() => DialogManager.ActiveDialog == null, "The deferred-user recovery dialog must unwind before fixture disposal.");
            NotificationCenter.Instance.SetNotificationDelegate(page);
            if (Directory.Exists(stray)) Directory.Delete(stray);
        }
    }

    private static async Task VerifyFailedOffDuringWindowCloseAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var owner = host.Core.DocumentOwnerId;
        const string text = "failed OFF close retains exact draft العربية 日本語 😀";
        host.Core.GetSelectedReadyEditor().TypeText(text);
        await page.TestSnapshotSettingAsync(true);
        var original = await ReadEpochAsync(owner);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.BeforeRecoveryReset = async () =>
        {
            controller.BeforeRecoveryReset = null;
            entered.TrySetResult();
            await release.Task;
            throw new IOException("OFF could not retire the old recovery epoch.");
        };
        Task disabling = null;
        Task<bool> closing = null;
        try
        {
            disabling = page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            closing = page.TestCloseWindowAsync();
            release.TrySetResult();
            await disabling.WaitAsync(TimeSpan.FromSeconds(20));
            Check(await closing.WaitAsync(TimeSpan.FromSeconds(20)) && ApplicationPreferences.IsSessionSnapshotEnabled &&
                !controller.IsBackupEnabled && await ReadEpochAsync(owner) == original,
                "A failed OFF must CAS back to ON and close with a terminal checkpoint in the original epoch.");
            DialogManager.ActiveDialog?.Hide();
            await UntilAsync(() => DialogManager.ActiveDialog == null, "The recovery-failure notice must unwind before restart.");
            await page.TestDisposeWindowAsync();
            await using var restarted = SessionTestProtocol.CreateService(owner);
            using var recovered = await SessionTestProtocol.MaterializeAsync(restarted, new DocumentLoadOptions(), CancellationToken.None);
            Check(recovered.Documents.Count == 1, "The safe ON rollback must retain the draft on restart.");
            await using var native = await SessionTestDocument.FromPreparedAsync(owner, recovered.Documents.Single());
            Check(native.Editor.GetText(1000) == text, "The close checkpoint after failed OFF must restore every original character.");
        }
        finally
        {
            release.TrySetResult();
            if (disabling != null) await disabling;
            if (closing != null) await closing;
            controller.BeforeRecoveryReset = null;
            DialogManager.ActiveDialog?.Hide();
        }
    }

    internal static async Task RequireResetAsync(Guid owner, Guid previousEpoch, string legacyFingerprint)
    {
        using (await SessionRecoveryTransaction.EnterAsync())
        {
            var scope = await SessionRecoveryCatalog.ReadScopeAsync(owner);
            Check(scope.Stamp.EpochId != previousEpoch && scope.Decisions.Any(read =>
                read.Record.Kind == RecoveryRecordKind.Reset && read.Record.PreviousEpochId == previousEpoch &&
                read.Record.ResetAcceptedLegacySources.Contains(legacyFingerprint)),
                "OFF must durably retire the old epoch and accept its legacy source before close finishes.");
        }
    }

    private static async Task VerifyActivationDuringCheckpointAsync(bool reactivate)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        await page.TestSnapshotSettingAsync(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.BeforeSnapshotSettingCheckpoint = async () =>
        {
            page.BeforeSnapshotSettingCheckpoint = null;
            entered.TrySetResult();
            await release.Task;
        };
        Task enabling = null;
        try
        {
            page.TestSessionWindowActivation(active: true);
            enabling = page.TestSnapshotSettingAsync(true);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            page.TestSessionWindowActivation(active: false);
            Check(!controller.TestHasSessionBackupTimer, "Deactivation must stop periodic backup while ON is pending.");
            if (reactivate) page.TestSessionWindowActivation(active: true);
            release.TrySetResult();
            await enabling.WaitAsync(TimeSpan.FromSeconds(20));
            Check(controller.IsBackupEnabled && controller.TestHasSessionBackupTimer == reactivate,
                "Completing ON must reconcile the timer with the latest activation state.");
            page.TestSessionWindowActivation(active: true);
            Check(controller.TestHasSessionBackupTimer, "A foreground enabled window must retain periodic backups.");
        }
        finally
        {
            release.TrySetResult();
            if (enabling != null) await enabling;
            page.BeforeSnapshotSettingCheckpoint = null;
        }
    }

    private static async Task VerifyStaleFailureAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var controller = host.Page.TestController;
        await host.Page.TestSnapshotSettingAsync(true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.BeforeRecoveryReset = async () =>
        {
            controller.BeforeRecoveryReset = null;
            entered.TrySetResult();
            await release.Task;
            throw new IOException("An older OFF failed after the preference changed twice.");
        };
        Task first = null, middle = null, last = null;
        try
        {
            first = host.Page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var generation = host.Page.TestSnapshotSettingGeneration;
            middle = host.Page.TestSnapshotSettingAsync(true);
            last = host.Page.TestSnapshotSettingAsync(false);
            await UntilAsync(() => host.Page.TestSnapshotSettingGeneration >= generation + 2,
                "The newer ON/OFF requests must reach the coordinator before the old failure.");
            release.TrySetResult();
            await Task.WhenAll(first, middle, last).WaitAsync(TimeSpan.FromSeconds(20));
            Check(!ApplicationPreferences.IsSessionSnapshotEnabled && !controller.IsBackupEnabled,
                "An obsolete OFF failure must not roll back a newer OFF to ON.");
        }
        finally
        {
            release.TrySetResult();
            if (first != null) await first;
            if (middle != null) await middle;
            if (last != null) await last;
            controller.BeforeRecoveryReset = null;
        }
    }

    private static async Task<Guid> ReadEpochAsync(Guid owner)
    {
        using (await SessionRecoveryTransaction.EnterAsync())
        {
            var scope = await SessionRecoveryCatalog.ReadScopeAsync(owner);
            Check(scope.SelectedCheckpoint != null, "The snapshot setting fixture requires a complete durable checkpoint.");
            return scope.Stamp.EpochId;
        }
    }

    private static async Task VerifyNoticeStartsFreshSnapshotWorkerAsync(bool enabled)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var notices = new NotificationRecorder();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task latest = null;
        await page.TestSnapshotSettingAsync(!enabled);
        controller.StopSessionBackup();
        async Task Hold() { entered.TrySetResult(); await release.Task; }
        if (enabled) page.BeforeSnapshotSettingCheckpoint = Hold;
        else controller.BeforeRecoveryReset = Hold;
        NotificationCenter.Instance.SetNotificationDelegate(notices);
        try
        {
            ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                SettingsKey.EditorSessionSnapshotRevisionStr,
                _ => throw new IOException("Owned idle activation setting failure."), ApplicationSettingsStore.Write);
            notices.OnNotification = () =>
            {
                notices.OnNotification = null;
                ApplicationPreferences.TestSnapshotSettingStore = originalStore;
                latest = page.TestSnapshotSettingAsync(enabled);
            };
            page.TestSessionWindowActivation(active: true);
            Check(latest != null && !latest.IsCompleted && !page.TestSnapshotSettingRetryPending &&
                !controller.TestHasSessionBackupTimer && notices.Count == 1,
                "An idle activation failure's real notification starts a newer worker without inheriting the older retry flag.");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(!controller.TestHasSessionBackupTimer && !page.TestSnapshotSettingRetryPending,
                "A newly notified ON/OFF worker owns convergence while its real checkpoint/reset is held; its timer stays stopped.");
            release.TrySetResult();
            await latest.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!page.TestSnapshotSettingRetryPending && controller.IsBackupEnabled == enabled &&
                controller.TestHasSessionBackupTimer == enabled && ApplicationPreferences.IsSessionSnapshotEnabled == enabled &&
                notices.Count == 1,
                "The fresh notified worker finishes its durable ON/OFF intent with no stale retry fence or duplicate notification.");
        }
        finally
        {
            notices.OnNotification = null;
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            release.TrySetResult();
            if (latest != null) await latest.WaitAsync(TimeSpan.FromSeconds(20));
            page.BeforeSnapshotSettingCheckpoint = null;
            controller.BeforeRecoveryReset = null;
            NotificationCenter.Instance.SetNotificationDelegate(page);
        }
    }

    private static async Task VerifySnapshotStoreFaultAsync(bool rollbackWrite)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var notices = new NotificationRecorder();
        var failRead = false;
        var failWrite = false;
        var reads = 0;
        var writes = 0;
        var resets = 0;
        Task latestRequest = null;
        await page.TestSnapshotSettingAsync(true);
        NotificationCenter.Instance.SetNotificationDelegate(notices);
        try
        {
            ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                SettingsKey.EditorSessionSnapshotRevisionStr,
                key => { if (failRead) { ++reads; throw new IOException("Owned persistent setting-read failure."); } return ApplicationSettingsStore.Read(key); },
                (key, value) => { if (failWrite) { ++writes; throw new IOException("Owned persistent setting-write failure."); } ApplicationSettingsStore.Write(key, value); });
            if (rollbackWrite)
            {
                controller.BeforeRecoveryReset = () =>
                {
                    ++resets;
                    failWrite = true;
                    throw new IOException("Owned reset refusal before rollback-write failure.");
                };
                notices.OnNotification = () =>
                {
                    // The actual notice reenters the real setting event while its
                    // older worker still runs; this newer intent must survive.
                    notices.OnNotification = null;
                    failWrite = false;
                    latestRequest = page.TestSnapshotSettingAsync(true);
                };
            }
            else page.BeforeSnapshotSettingCheckpoint = () => { failRead = true; return Task.CompletedTask; };
            var work = page.TestSnapshotSettingAsync(!rollbackWrite);
            await work.WaitAsync(TimeSpan.FromSeconds(20));
            Check(work.IsCompletedSuccessfully && notices.Count == 1 && !controller.IsBackupEnabled &&
                !controller.TestHasSessionBackupTimer && DialogManager.ActiveDialog == null &&
                (rollbackWrite ? writes == 1 && resets == 1 && latestRequest != null : reads == 1),
                "The actual whole convergence task must contain rollback/read faults, report once nonmodally, stop backup, and avoid persistent retry loops.");
            // A successful refresh with the same cached revision is still the
            // retry trigger for an intent queued reentrantly by the failure notice.
            failRead = false;
            failWrite = false;
            controller.BeforeRecoveryReset = null;
            page.BeforeSnapshotSettingCheckpoint = null;
            page.TestSessionWindowActivation(active: true);
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(page.TestSnapshotSettingTask.IsCompletedSuccessfully && ApplicationPreferences.IsSessionSnapshotEnabled &&
                controller.IsBackupEnabled && controller.TestHasSessionBackupTimer && notices.Count == 1,
                "A later successful activation must apply the retained latest ON even without a changed preference cache, without another notice.");
        }
        finally
        {
            failRead = false;
            failWrite = false;
            notices.OnNotification = null;
            controller.BeforeRecoveryReset = null;
            page.BeforeSnapshotSettingCheckpoint = null;
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            NotificationCenter.Instance.SetNotificationDelegate(page);
            await page.TestSnapshotSettingAsync(true);
        }
    }

    private static async Task VerifyCloseSnapshotReadFaultAsync(string closePath, bool enabled)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var core = host.Core;
        var controller = page.TestController;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var notices = new NotificationRecorder();
        var failures = 0;
        await page.TestSnapshotSettingAsync(enabled);
        if (closePath == "tab") core.OpenTextEditor(await core.CreateNewTextEditorAsync("read-fault neighbor"));
        var target = core.GetSelectedTab();
        NotificationCenter.Instance.SetNotificationDelegate(notices);
        try
        {
            ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                SettingsKey.EditorSessionSnapshotRevisionStr,
                _ => { ++failures; throw new IOException("Owned close-path setting read fault."); }, ApplicationSettingsStore.Write);
            if (closePath == "window")
                Check(!await page.TestCloseWindowAsync().WaitAsync(TimeSpan.FromSeconds(20)), "An unreadable setting vetoes this real window close.");
            else if (closePath == "tab")
                await page.TestCloseTabAsync(target).WaitAsync(TimeSpan.FromSeconds(20));
            else
            {
                core.DeleteTab(target);
                await UntilAsync(() => !page.TestLastTabCloseInProgress && core.GetTabCount() == 1,
                    "A failed last-tab setting read must leave a usable guarded fallback.");
            }
            Check(failures == 1 && notices.Count == 1 && DialogManager.ActiveDialog == null &&
                !controller.IsBackupEnabled && !controller.TestHasSessionBackupTimer && page.TestSnapshotSettingRetryPending &&
                (closePath != "tab" || core.ContainsTab(target)),
                "Each actual close boundary must fail closed and notify once for cached ON/OFF, without a same-cleanup retry or a stale modal policy: " + closePath);
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            // No activation, background event or preference write intervenes:
            // a new independent Close owns exactly one recovery attempt.
            if (closePath == "tab")
            {
                await page.TestCloseTabAsync(target).WaitAsync(TimeSpan.FromSeconds(20));
                Check(!core.ContainsTab(target) && !page.TestSnapshotSettingRetryPending,
                    "A later same-window tab close must retry the unchanged durable setting and close normally.");
            }
            else
                Check(await page.TestCloseWindowAsync().WaitAsync(TimeSpan.FromSeconds(20)) && !page.TestSnapshotSettingRetryPending,
                    "A later independent Close must recover after storage returns without requiring a settings toggle or Alt+Tab.");
            Check(failures == 1 && notices.Count == 1, "Recovery cannot add another fault attempt or notice after the owned fault has ended.");
        }
        finally
        {
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            NotificationCenter.Instance.SetNotificationDelegate(page);
        }
    }

    private static async Task VerifyDeferredResumeReadFaultAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var notices = new NotificationRecorder();
        var failReads = false;
        var failures = 0;
        await page.TestSnapshotSettingAsync(true);
        var tab = host.Core.GetSelectedTab();
        tab.ReadyEditor.TypeText("retain dirty tab through deferred setting fault");
        NotificationCenter.Instance.SetNotificationDelegate(notices);
        try
        {
            ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                SettingsKey.EditorSessionSnapshotRevisionStr,
                key => { if (failReads) { ++failures; throw new IOException("Owned deferred-resume read fault."); } return ApplicationSettingsStore.Read(key); },
                ApplicationSettingsStore.Write);
            var closing = page.TestCloseTabAsync(tab);
            await ChooseDialogAsync(closing, "CloseButton", beforeInvoke: () => failReads = true, whileDialogOpen: async () =>
            {
                await page.TestSnapshotSettingAsync(false);
                Check(page.TestSnapshotSettingDeferred && !controller.IsBackupEnabled,
                    "The actual tab reminder retains a real deferred user OFF before its restoration lease releases.");
            });
            Check(failures == 1 && notices.Count == 1 && page.TestSnapshotSettingRetryPending &&
                !page.TestSnapshotSettingDeferred && !controller.IsBackupEnabled && !controller.TestHasSessionBackupTimer &&
                host.Core.ContainsTab(tab) && page.IsEnabled,
                "Deferred resume and the immediately following close cleanup must share one failed attempt/notice and retain a usable fail-closed window.");
        }
        finally
        {
            failReads = false;
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            NotificationCenter.Instance.SetNotificationDelegate(page);
            await page.TestSnapshotSettingAsync(true);
        }
    }

    private static async Task VerifyResetPausePreservedOnRejectedWindowCloseAsync()
    {
        ApplicationPreferences.IsSessionSnapshotEnabled = false;
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        var owner = host.Core.DocumentOwnerId;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var notices = new NotificationRecorder();
        var prepEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparations = 0;
        var failReads = false;
        var readFailures = 0;
        Task disabling = null;
        var importId = Guid.NewGuid();
        var manifestName = SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json";
        var manifestPath = Path.Combine(ApplicationData.Current.LocalFolder.Path, manifestName);

        controller.BeforeRestorePreparation = async (_, token) =>
        {
            Interlocked.Increment(ref preparations);
            prepEntered.TrySetResult();
            await prepRelease.Task.WaitAsync(token);
        };
        controller.RecoveryResetAdmitted = async () =>
        {
            resetEntered.TrySetResult();
            await resetRelease.Task;
        };
        NotificationCenter.Instance.SetNotificationDelegate(notices);
        try
        {
            var pendingFile = await host.Folder.CreateFileAsync("pending-import.txt", CreationCollisionOption.FailIfExists);
            await FileIO.WriteTextAsync(pendingFile, "pending recovery import العربية 日本語 😀\r");
            var legacy = new NotepadsSessionDataV1 { SelectedTextEditor = importId };
            legacy.TextEditors.Add(new TextEditorSessionDataV1
            {
                Id = importId,
                PendingBackupFilePath = pendingFile.Path,
                StateMetaData = new DocumentMetadata
                {
                    LastSavedEncoding = "UTF-8",
                    LastSavedLineEnding = "CR",
                    FontZoomFactor = 1,
                    HasEditingFile = false,
                    IsModified = true,
                    FileNamePlaceholder = pendingFile.Name
                }
            });
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(legacy, SessionJsonContext.Default.NotepadsSessionDataV1));
            var (_, legacyFingerprint, legacyError) = await SessionManifestStore.ReadLegacyAsync(manifestName, CancellationToken.None);
            Check(legacyError == null && legacyFingerprint != null,
                "The reset-pause regression fixture requires a valid pending legacy import source.");

            host.Core.GetSelectedReadyEditor().TypeText("held reset pause ownership العربية😀");
            await controller.LoadLastSessionAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await prepEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(controller.TestPendingImports.Length == 1 && controller.TestPendingImports[0].Id == importId,
                "Recovery admission must retain the pending import while its preparation is held.");

            await page.TestSnapshotSettingAsync(true).WaitAsync(TimeSpan.FromSeconds(20));
            controller.StopSessionBackup();
            var originalEpoch = await ReadEpochAsync(owner);

            disabling = page.TestSnapshotSettingAsync(false);
            await resetEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var preparationsBeforeClose = Volatile.Read(ref preparations);
            var lifetimeBeforeClose = controller.TestRestorationLifetime;
            Check(!disabling.IsCompleted && controller.TestRestorationPaused && host.Core.IsEditorPresentationPaused &&
                controller.TestPendingImports.Length == 1 && controller.TestPendingImports[0].State == WorkspaceTabState.Pending,
                "Recovery reset must hold the restoration pause with the drained pending import before window close runs.");

            ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                SettingsKey.EditorSessionSnapshotRevisionStr,
                key => { if (failReads) { ++readFailures; throw new IOException("Owned close read fault during active reset."); } return ApplicationSettingsStore.Read(key); },
                ApplicationSettingsStore.Write);

            failReads = true;
            Check(!await page.TestCloseWindowAsync().WaitAsync(TimeSpan.FromSeconds(20)),
                "Window close must fail closed when snapshot settings cannot be read during an active recovery reset.");
            await Task.Yield();
            Check(!disabling.IsCompleted && readFailures == 1 && notices.Count == 1 &&
                DialogManager.ActiveDialog == null && page.TestSnapshotSettingRetryPending &&
                page.IsEnabled && !host.Core.IsClosing &&
                controller.TestRestorationPaused && host.Core.IsEditorPresentationPaused &&
                ReferenceEquals(controller.TestRestorationLifetime, lifetimeBeforeClose) &&
                Volatile.Read(ref preparations) == preparationsBeforeClose &&
                controller.TestPendingImports.Length == 1 && controller.TestPendingImports[0].State == WorkspaceTabState.Pending,
                "Close rejected on snapshot read fault before pausing restoration must preserve the active reset pause, canceled lifetime and pending import.");

            failReads = false;
            Check(!await page.TestCloseWindowAsync().WaitAsync(TimeSpan.FromSeconds(20)),
                "Window close while retry remains pending during an active recovery reset must also fail closed without pausing restoration.");
            await Task.Yield();
            Check(!disabling.IsCompleted && readFailures == 1 && notices.Count == 1 &&
                DialogManager.ActiveDialog == null && page.TestSnapshotSettingRetryPending &&
                page.IsEnabled && !host.Core.IsClosing &&
                controller.TestRestorationPaused && host.Core.IsEditorPresentationPaused &&
                ReferenceEquals(controller.TestRestorationLifetime, lifetimeBeforeClose) &&
                Volatile.Read(ref preparations) == preparationsBeforeClose &&
                controller.TestPendingImports.Length == 1 && controller.TestPendingImports[0].State == WorkspaceTabState.Pending,
                "Close rejected on pending snapshot retry before pausing restoration must preserve the active reset pause, canceled lifetime and pending import.");

            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            resetRelease.TrySetResult();
            await disabling.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!controller.TestRestorationPaused && !host.Core.IsEditorPresentationPaused &&
                !ReferenceEquals(controller.TestRestorationLifetime, lifetimeBeforeClose) &&
                controller.TestPendingImports.Length == 0 &&
                Volatile.Read(ref preparations) == preparationsBeforeClose &&
                !ApplicationPreferences.IsSessionSnapshotEnabled && !controller.IsBackupEnabled &&
                !controller.TestHasSessionBackupTimer && DialogManager.ActiveDialog == null,
                "Restoration pause and canceled lifetime must release only in ClearSessionDataAsync's own finally after retiring the pending import.");
            await RequireResetAsync(owner, originalEpoch, legacyFingerprint);
        }
        finally
        {
            failReads = false;
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            prepRelease.TrySetResult();
            resetRelease.TrySetResult();
            if (disabling != null) await disabling.WaitAsync(TimeSpan.FromSeconds(20));
            controller.BeforeRestorePreparation = null;
            controller.RecoveryResetAdmitted = null;
            NotificationCenter.Instance.SetNotificationDelegate(page);
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }
}
