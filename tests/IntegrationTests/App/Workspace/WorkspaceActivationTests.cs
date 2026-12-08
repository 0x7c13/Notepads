// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Composition;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Storage;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Views.MainPage;
using Notepads.Presentation.Workspace;
using NotepadsEditorTests;
using NotepadsIntegrationTests;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class WorkspaceActivationTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        await VerifyOrderingAsync(commandFirst: false);
        await VerifyOrderingAsync(commandFirst: true);
        await VerifyOrderingAsync(commandFirst: false, cancelStartupClose: true);
        await VerifyActivationDuringBlankCreationAsync();
        await VerifyActivationDuringLastTabBlankCreationAsync(failureFallback: false);
        await VerifyActivationDuringLastTabBlankCreationAsync(failureFallback: true);
        await VerifyCloseBeforeLoadedAsync();
        await VerifyStartupLifecycleSubscriptionsAsync();
        await VerifyStartupSnapshotPeekFailureAsync();
        await VerifyStartupRetainsSnapshotRetryAuthorityAsync();
        await VerifyPreLoadedSnapshotFaultAuthorityAsync(restoreDuringDiscovery: false);
        await VerifyPreLoadedSnapshotFaultAuthorityAsync(restoreDuringDiscovery: true);
        await VerifyFileFailureQueuesBehindCloseAsync();
        await VerifyLastTabExitDrainsCoreAsync();
        log.AppendLine("PASS: external file and command activations wait for recovery and retain arrival order and final selection.");
        log.AppendLine("PASS: failed activation allows the next file to open; close before Loaded settles queued requests without opening files.");
        log.AppendLine("PASS: canceled startup close resumes activation; actual disposal does not wait for a file-error dialog.");
        log.AppendLine("PASS: a late startup placeholder cannot replace an already opened file or retain an unused editor.");
        log.AppendLine("PASS: startup owns lifecycle subscriptions before awaits; file errors queue behind user decisions; last-tab exit awaits tracked native cleanup.");
    }

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static SessionService CreateService(Guid owner) => new(
        new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary },
        SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });

    private static (Frame Frame, NotepadsMainPage Page) CreatePage(Guid owner, SessionService service)
    {
        var registry = new SessionRegistry();
        var context = new WindowContext("Notepads", owner, false, owner, Window.Current.Dispatcher,
            service, registry.Register, () => { });
        var frame = new Frame();
        Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, null)), "Activation page navigation failed.");
        return (frame, (NotepadsMainPage)frame.Content);
    }

    private static async Task<StorageFile> FileAsync(string name)
    {
        var file = await ApplicationData.Current.LocalFolder.CreateFileAsync("activation-" + Guid.NewGuid().ToString("N") + "-" + name);
        await FileIO.WriteTextAsync(file, name + " Ω😀");
        return file;
    }

    private static async Task VerifyOrderingAsync(bool commandFirst, bool cancelStartupClose = false)
    {
        var owner = Guid.NewGuid();
        var recoveredId = Guid.NewGuid();
        var firstFile = await FileAsync("first.txt");
        var secondFile = await FileAsync("second.txt");
        var failedFile = await FileAsync("failed.txt");
        var recoveryStarted = Signal();
        var releaseRecovery = Signal();
        var firstStarted = Signal();
        var releaseFirst = Signal();
        NotepadsMainPage page = null;
        SessionService service = null;
        try
        {
            await using (var seed = CreateService(owner))
            {
                seed.IsBackupEnabled = true;
                await seed.InitializeAuthorityAsync();
                await using var document = await SessionTestDocument.CreateAsync(owner, "recovered dirty text");
                document.Metadata.FileNamePlaceholder = "recovered.txt";
                using var capture = SessionTestProtocol.CaptureDocuments(new[] { document }, new[] { recoveredId }, seed.CurrentStamp);
                capture.SelectedEditorId = recoveredId;
                Check((await seed.SaveAsync(capture, CancellationToken.None)).Succeeded, "Activation recovery fixture could not be saved.");
            }
            service = CreateService(owner);
            var workspace = CreatePage(owner, service);
            page = workspace.Page;
            var core = (NotepadsCore)page.TestCore;
            Task<bool> closeDuringStartup = null;
            if (cancelStartupClose)
            {
                core.EditorAttached += (_, tab) =>
                {
                    if (tab.Id != recoveredId || closeDuringStartup != null) return;
                    // Emulate another window disabling snapshots without resetting this roster.
                    ApplicationSettingsStore.Write(SettingsKey.EditorEnableSessionBackupAndRestoreBool, false);
                    closeDuringStartup = page.TestCloseWindowAsync();
                };
            }
            var preparationCount = 0;
            page.TestController.BeforeRestorePreparation = async (_, cancellation) =>
            {
                recoveryStarted.TrySetResult(true);
                await releaseRecovery.Task.WaitAsync(cancellation);
            };
            core.BeforeFilePreparation = async () =>
            {
                if (++preparationCount != 1) return;
                firstStarted.TrySetResult(true);
                await releaseFirst.Task;
            };

            // Same page entry points used by cold navigation and subsequent OS activation.
            var first = commandFirst
                ? page.ActivateCommandAsync(ApplicationData.Current.LocalFolder.Path, "notepads.exe \"" + firstFile.Path + "\"")
                : page.ActivateFilesAsync(new IStorageItem[] { firstFile });
            var second = page.ActivateFilesAsync(new IStorageItem[] { secondFile });
            Check(!first.IsCompleted && !second.IsCompleted && core.GetTabCount() == 0,
                "External activation ran before the page was loaded.");
            Window.Current.Content = workspace.Frame;
            Window.Current.Activate();
            await recoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(preparationCount == 0 && !first.IsCompleted && !second.IsCompleted,
                "External activation bypassed startup recovery.");
            releaseRecovery.SetResult(true);
            if (cancelStartupClose)
            {
                await UntilAsync(() => closeDuringStartup != null, "The restored editor did not initiate the close decision.");
                await ChooseDialogAsync(closeDuringStartup, "CloseButton", whileDialogOpen: async () =>
                {
                    await Task.Yield();
                    Check(!page.TestStartupComplete && preparationCount == 0 && !second.IsCompleted,
                        "Startup or activation bypassed the pending close decision.");
                });
                Check(!await closeDuringStartup && page.IsEnabled, "Cancel did not keep the startup window alive.");
            }
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (cancelStartupClose)
            {
                Check(ApplicationPreferences.IsSessionSnapshotEnabled && !page.TestController.IsBackupEnabled &&
                    !page.TestController.TestHasSessionBackupTimer,
                    "Resumed startup must preserve the close-only OFF veto without consuming its cached ON delta.");
                await page.TestSnapshotSettingAsync(true);
            }
            Check(core.GetTabCount() == 1 && core.GetSelectedTab()?.Id == recoveredId &&
                preparationCount == 1 && !second.IsCompleted, "A later activation overtook the blocked first file.");
            releaseFirst.SetResult(true);
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(15));
            await UntilAsync(() => page.TestStartupComplete, "Queued activation startup did not complete.");
            Check(core.GetTabs().Select(tab => tab.ReadyEditor?.EditingFile?.Path ?? "recovery")
                    .SequenceEqual(new[] { "recovery", firstFile.Path, secondFile.Path }) &&
                core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(secondFile) == true &&
                core.GetTabs()[0].ReadyEditor.GetText() == "recovered dirty text" &&
                core.GetTabs()[1].ReadyEditor.GetText() == "first.txt Ω😀" &&
                core.GetTabs()[2].ReadyEditor.GetText() == "second.txt Ω😀",
                "Activation reordered/duplicated documents, lost text, or selected an earlier request.");

            // A real file-open failure displays its dialog; the following request must wait,
            // then succeed after dismissal without a stale queue or duplicated document.
            core.BeforeFilePreparation = () => throw new IOException("Injected external activation failure.");
            var failed = page.ActivateFilesAsync(new IStorageItem[] { failedFile });
            var following = page.ActivateFilesAsync(new IStorageItem[] { firstFile });
            await ChooseDialogAsync(failed, "PrimaryButton", failedFile.Path, beforeInvoke: () =>
            {
                Check(!following.IsCompleted, "A later activation passed the failed request's dialog.");
                core.BeforeFilePreparation = null;
            });
            await following.WaitAsync(TimeSpan.FromSeconds(10));
            Check(core.GetTabCount() == 3 && core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(firstFile) == true,
                "A failed activation poisoned later requests or retained a failed document.");
            if (!commandFirst && !cancelStartupClose)
            {
                core.BeforeFilePreparation = () => throw new IOException("Injected error during window disposal.");
                var dismissedDialog = DialogManager.ActiveDialog;
                var blocked = page.ActivateFilesAsync(new IStorageItem[] { failedFile });
                var queued = page.ActivateFilesAsync(new IStorageItem[] { secondFile });
                await UntilAsync(() => VisualTreeHelper.GetOpenPopups(Window.Current)
                    .SelectMany(popup => Descendants(popup.Child)).OfType<ContentDialog>()
                    .Any(dialog => !ReferenceEquals(dialog, dismissedDialog) &&
                        dialog.Content?.ToString()?.Contains(failedFile.Path, StringComparison.Ordinal) == true),
                    "The disposal fixture did not open its own error dialog.");
                Check(!blocked.IsCompleted && !queued.IsCompleted, "The error-dialog disposal fixture was not blocked.");
                await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(10));
                await Task.WhenAll(blocked, queued).WaitAsync(TimeSpan.FromSeconds(10));
                Check(core.TestOwnedEditorCount == 0, "Dialog-independent disposal retained native editors.");
            }
        }
        finally
        {
            releaseRecovery.TrySetResult(true);
            releaseFirst.TrySetResult(true);
            DialogManager.ActiveDialog?.Hide();
            if (page != null) await page.TestDisposeWindowAsync();
            if (service != null) await service.DisposeAsync();
            ApplicationSettingsStore.Write(SettingsKey.EditorEnableSessionBackupAndRestoreBool, true);
            ApplicationPreferences.RefreshSessionSnapshotSetting();
            await SessionTestProtocol.CleanupAsync(owner);
            await firstFile.DeleteAsync();
            await secondFile.DeleteAsync();
            await failedFile.DeleteAsync();
        }
    }

    private static async Task VerifyActivationDuringBlankCreationAsync()
    {
        var owner = Guid.NewGuid();
        var file = await FileAsync("during-startup.txt");
        var blankStarted = Signal();
        var releaseBlank = Signal();
        try
        {
            await using var service = CreateService(owner);
            var (frame, page) = CreatePage(owner, service);
            var core = (NotepadsCore)page.TestCore;
            core.BeforeNewDocumentPreparation = async () =>
            {
                blankStarted.TrySetResult(true);
                await releaseBlank.Task;
            };
            try
            {
                Window.Current.Content = frame;
                Window.Current.Activate();
                await blankStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await page.ActivateFilesAsync(new IStorageItem[] { file }).WaitAsync(TimeSpan.FromSeconds(10));
                Check(core.GetTabCount() == 1 && core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(file) == true,
                    "The activation did not open while the startup placeholder was being prepared.");
                releaseBlank.SetResult(true);
                await UntilAsync(() => page.TestStartupComplete, "Startup did not finish after its placeholder was released.");
                Check(core.GetTabCount() == 1 && core.TestOwnedEditorCount == 1 &&
                    core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(file) == true &&
                    core.GetSelectedReadyEditor().GetText() == "during-startup.txt Ω😀",
                    "The late startup placeholder stole selection, duplicated a tab or leaked an editor.");
            }
            finally
            {
                releaseBlank.TrySetResult(true);
                await page.TestDisposeWindowAsync();
            }
        }
        finally
        {
            await SessionTestProtocol.CleanupAsync(owner);
            await file.DeleteAsync();
        }
    }

    private static async Task VerifyStartupLifecycleSubscriptionsAsync()
    {
        var owner = Guid.NewGuid();
        var enabled = ApplicationPreferences.IsSessionSnapshotEnabled;
        var entered = Signal();
        var release = Signal();
        NotepadsMainPage page = null;
        try
        {
            ApplicationPreferences.IsSessionSnapshotEnabled = true;
            await using var service = CreateService(owner);
            var workspace = CreatePage(owner, service);
            page = workspace.Page;
            ((NotepadsCore)page.TestCore).BeforeNewDocumentPreparation = async () =>
            {
                entered.TrySetResult(true);
                await release.Task;
            };
            Window.Current.Content = workspace.Frame;
            Window.Current.Activate();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(!page.TestStartupComplete && page.TestLifecycleEventsBound,
                "Activation and background subscriptions must already belong to the window while startup awaits native preparation.");
            page.TestSessionWindowActivation(active: false);
            Check(!page.TestController.TestHasSessionBackupTimer, "Deactivation during startup stops periodic backup.");
            var external = new SessionSnapshotSettingStore(ApplicationData.Current.LocalFolder.Path,
                SettingsKey.EditorEnableSessionBackupAndRestoreBool, SettingsKey.EditorSessionSnapshotRevisionStr,
                ApplicationSettingsStore.Read, ApplicationSettingsStore.Write);
            external.Write(false);
            page.TestSessionWindowActivation(active: true);
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(15));
            Check(!page.TestSessionBackupEnabled && !page.TestController.TestHasSessionBackupTimer,
                "Activation during held startup consumes another window's OFF intent.");
            await page.TestEnteredBackgroundAsync().WaitAsync(TimeSpan.FromSeconds(15));
            external.Write(true);
            page.TestSessionWindowActivation(active: true);
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(15));
            Check(page.TestSessionBackupEnabled && page.TestController.TestHasSessionBackupTimer && !page.TestStartupComplete,
                "A later ON activation checkpoints and restarts backup before the held startup is released.");
            release.TrySetResult(true);
            await UntilAsync(() => page.TestStartupComplete, "Startup did not finish after lifecycle reconciliation.");
        }
        finally
        {
            release.TrySetResult(true);
            if (page != null)
            {
                await page.TestDisposeWindowAsync();
                Check(!page.TestLifecycleEventsBound, "Window disposal releases its early lifecycle subscriptions.");
            }
            ApplicationPreferences.IsSessionSnapshotEnabled = enabled;
            await SessionTestProtocol.CleanupAsync(owner);
        }
    }

    private static async Task VerifyFileFailureQueuesBehindCloseAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var tab = host.Core.GetSelectedTab();
        tab.ReadyEditor.TypeText("keep the close decision العربية😀");
        var other = await host.Core.CreateNewTextEditorAsync("remaining error-queue tab");
        host.Core.OpenTextEditor(other);
        var file = await host.Folder.CreateFileAsync("queued-failure.txt");
        var requests = page.TestFileErrorDialogRequests;
        ((NotepadsCore)host.Core).BeforeFilePreparation = () => throw new IOException("Injected nonterminal file failure.");
        var closing = page.TestCloseTabAsync(tab);
        Task failing = null;
        try
        {
            await UntilAsync(() => ActiveVisibleDialog() is SetCloseSaveReminderDialog,
                "The dirty tab must own its close reminder before an activation fails.");
            var reminder = DialogManager.ActiveDialog;
            failing = page.ActivateFilesAsync(new IStorageItem[] { file });
            await UntilAsync(() => page.TestFileErrorDialogRequests > requests,
                "The failed activation did not reach the shared file-error presentation boundary.");
            Check(ReferenceEquals(DialogManager.ActiveDialog, reminder) && !reminder.IsAborted && !closing.IsCompleted,
                "A nonterminal file failure cannot preempt the user's active close decision.");
            await ChooseDialogAsync(closing, "CloseButton");
            await ChooseDialogAsync(failing, "PrimaryButton", file.Path);
            Check(host.Core.ContainsTab(tab) && tab.ReadyEditor.GetText() == "keep the close decision العربية😀",
                "Canceling the preserved close reminder retains the exact draft before the queued error is dismissed.");
        }
        finally
        {
            DialogManager.ActiveDialog?.Hide();
            await closing.WaitAsync(TimeSpan.FromSeconds(15));
            if (failing != null)
            {
                await page.TestDisposeWindowAsync();
                await failing.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
    }

    private static async Task VerifyLastTabExitDrainsCoreAsync()
    {
        var exitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var previousExit = NotepadsMainPage.TestApplicationExit;
        var release = Signal();
        var exited = Signal();
        await using var host = await FeatureTestHost.CreateAsync();
        var core = (NotepadsCore)host.Core;
        try
        {
            await host.Page.TestSnapshotSettingAsync(false);
            ApplicationPreferences.ExitWhenLastTabClosed = true;
            core.TestTrackShutdownWork(release.Task);
            NotepadsMainPage.TestApplicationExit = () => exited.TrySetResult(
                release.Task.IsCompleted && core.TestOwnedEditorCount == 0);
            core.DeleteTab(core.GetSelectedTab());
            await UntilAsync(() => host.Page.TestViewClosed, "Last-tab exit must begin the complete window disposal.");
            Check(!exited.Task.IsCompleted && !host.Page.TestDisposeWindowAsync().IsCompleted,
                "Process exit waits for tracked native/transfer work after the last tab has been removed.");
            release.TrySetResult(true);
            Check(await exited.Task.WaitAsync(TimeSpan.FromSeconds(15)),
                "Exit is observed only after tracked work and native editor disposal have drained.");
        }
        finally
        {
            release.TrySetResult(true);
            NotepadsMainPage.TestApplicationExit = previousExit;
            ApplicationPreferences.ExitWhenLastTabClosed = exitWhenClosed;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
        }
    }

    private static async Task VerifyCloseBeforeLoadedAsync()
    {
        var owner = Guid.NewGuid();
        var file = await FileAsync("closed.txt");
        try
        {
            await using var service = CreateService(owner);
            var (_, page) = CreatePage(owner, service);
            var core = (NotepadsCore)page.TestCore;
            var first = page.ActivateFilesAsync(new IStorageItem[] { file });
            var second = page.ActivateCommandAsync(ApplicationData.Current.LocalFolder.Path, "notepads.exe \"" + file.Path + "\"");
            try
            {
                await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(10));
                await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
                await page.ActivateFilesAsync(new IStorageItem[] { file });
                Check(core.TestOwnedEditorCount == 0 && !page.TestStartupComplete,
                    "Closing an unloaded page admitted queued documents or started the workspace.");
            }
            finally { await page.TestDisposeWindowAsync(); }
        }
        finally
        {
            await SessionTestProtocol.CleanupAsync(owner);
            await file.DeleteAsync();
        }
    }

    private static async Task VerifyActivationDuringLastTabBlankCreationAsync(bool failureFallback)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var core = (NotepadsCore)host.Core;
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var exitOnLast = ApplicationPreferences.ExitWhenLastTabClosed;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var started = Signal();
        var release = Signal();
        var file = await FileAsync("last-tab-activation.txt");
        var reads = 0;
        try
        {
            await page.TestSnapshotSettingAsync(false);
            ApplicationPreferences.ExitWhenLastTabClosed = false;
            if (failureFallback)
                ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                    ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                    SettingsKey.EditorSessionSnapshotRevisionStr, key =>
                    {
                        if (++reads == 1) throw new IOException("Owned last-tab setting-read failure.");
                        return ApplicationSettingsStore.Read(key);
                    }, ApplicationSettingsStore.Write);
            core.BeforeNewDocumentPreparation = async () => { started.TrySetResult(true); await release.Task; };
            core.DeleteTab(core.GetSelectedTab());
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(page.TestLastTabCloseInProgress && core.GetTabCount() == 0,
                "The actual normal/error last-tab fallback holds its new-document preparation.");
            await page.ActivateFilesAsync(new IStorageItem[] { file }).WaitAsync(TimeSpan.FromSeconds(15));
            release.TrySetResult(true);
            await UntilAsync(() => !page.TestLastTabCloseInProgress && core.TestOwnedEditorCount == 1,
                "Last-tab fallback and its discarded unattached editor must fully drain.");
            Check(core.GetTabCount() == 1 && core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(file) == true &&
                core.GetSelectedReadyEditor().GetText() == "last-tab-activation.txt Ω😀" && (!failureFallback || reads > 0),
                "A late normal/error last-tab placeholder must not steal the activated file, create another tab, or retain an editor.");
        }
        finally
        {
            release.TrySetResult(true);
            core.BeforeNewDocumentPreparation = null;
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            await UntilAsync(() => !page.TestLastTabCloseInProgress, "The last-tab fixture must release its close operation.");
            ApplicationPreferences.ExitWhenLastTabClosed = exitOnLast;
            await page.TestSnapshotSettingAsync(snapshots);
            await file.DeleteAsync();
        }
    }

    private static async Task VerifyStartupSnapshotPeekFailureAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var previous = Window.Current.Content;
        var owner = Guid.NewGuid();
        var file = await FileAsync("startup-peek-fault.txt");
        var reads = 0;
        NotepadsMainPage page = null;
        SessionService service = null;
        try
        {
            ApplicationPreferences.IsSessionSnapshotEnabled = true;
            var cached = ApplicationPreferences.CurrentSessionSnapshotSetting;
            service = CreateService(owner);
            var workspace = CreatePage(owner, service);
            page = workspace.Page;
            var core = (NotepadsCore)page.TestCore;
            ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                SettingsKey.EditorSessionSnapshotRevisionStr,
                _ => { ++reads; throw new IOException("Owned persistent startup snapshot-read failure."); },
                ApplicationSettingsStore.Write);
            var activation = page.ActivateFilesAsync(new IStorageItem[] { file });
            Window.Current.Content = workspace.Frame;
            Window.Current.Activate();
            await activation.WaitAsync(TimeSpan.FromSeconds(20));
            await UntilAsync(() => page.TestStartupComplete,
                "A failed initial snapshot peek must still complete startup and admit the queued file.");
            Check(reads > 0 && page.TestBackupFailureNoticeCount > 0 && core.GetTabCount() == 1 && core.TestOwnedEditorCount == 1 &&
                core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(file) == true &&
                core.GetSelectedReadyEditor().GetText() == "startup-peek-fault.txt Ω😀" &&
                !page.TestController.IsBackupEnabled && !page.TestController.TestHasSessionBackupTimer &&
                ApplicationPreferences.CurrentSessionSnapshotSetting == cached,
                "Startup storage failure must report, remain fail-closed, preserve preference intent, and leave the requested document usable without a stray fallback.");
            var notices = page.TestBackupFailureNoticeCount;
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            Check(originalStore.Read() == cached, "A failed startup peek must not publish or consume an external snapshot revision.");
            page.TestSessionWindowActivation(active: true);
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(page.TestSnapshotSettingTask.IsCompletedSuccessfully && page.TestController.IsBackupEnabled &&
                page.TestController.TestHasSessionBackupTimer && page.TestBackupFailureNoticeCount == notices,
                "A later successful unchanged-cache activation must resume backup without restarting or duplicating the usable workspace.");
        }
        finally
        {
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            if (page != null) await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (service != null) await service.DisposeAsync();
            Window.Current.Content = previous;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            await SessionTestProtocol.CleanupAsync(owner);
            await file.DeleteAsync();
        }
    }

    private static async Task VerifyStartupRetainsSnapshotRetryAuthorityAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var previous = Window.Current.Content;
        var owner = Guid.NewGuid();
        var entered = Signal();
        var release = Signal();
        NotepadsMainPage page = null;
        SessionService service = null;
        try
        {
            ApplicationPreferences.IsSessionSnapshotEnabled = true;
            service = CreateService(owner);
            var workspace = CreatePage(owner, service);
            page = workspace.Page;
            page.TestController.BeforeRecoveryDiscovery = async cancellation =>
            { entered.TrySetResult(true); await release.Task.WaitAsync(cancellation); };
            Window.Current.Content = workspace.Frame;
            Window.Current.Activate();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                SettingsKey.EditorSessionSnapshotRevisionStr,
                _ => throw new IOException("Owned activation setting fault before startup resumes."), ApplicationSettingsStore.Write);
            page.TestSessionWindowActivation(active: true);
            Check(page.TestSnapshotSettingRetryPending && !page.TestController.IsBackupEnabled,
                "The actual activation fault must establish retry ownership while startup is held in discovery.");
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            release.TrySetResult(true);
            await UntilAsync(() => page.TestStartupComplete, "Readable storage must permit startup's editable fallback without clearing retry ownership.");
            Check(page.TestSnapshotSettingRetryPending && !page.TestController.IsBackupEnabled &&
                !page.TestController.TestHasSessionBackupTimer &&
                !await page.TestController.SaveForSuspensionAsync(CancellationToken.None),
                "Startup's now-readable peek cannot overwrite the fault fence or authorize a suspension capture before a genuine retry event.");
            page.TestSessionWindowActivation(active: true);
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!page.TestSnapshotSettingRetryPending && page.TestController.IsBackupEnabled,
                "A later actual activation may consume the unchanged durable intent and restore capture authority once.");
        }
        finally
        {
            release.TrySetResult(true);
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            if (page != null) await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (service != null) await service.DisposeAsync();
            Window.Current.Content = previous;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            await SessionTestProtocol.CleanupAsync(owner);
        }
    }

    private static async Task VerifyPreLoadedSnapshotFaultAuthorityAsync(bool restoreDuringDiscovery)
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var originalStore = ApplicationPreferences.TestSnapshotSettingStore;
        var previous = Window.Current.Content;
        var owner = Guid.NewGuid();
        var entered = Signal();
        var release = Signal();
        var file = await FileAsync("preloaded-authority.txt");
        NotepadsMainPage page = null;
        SessionService service = null;
        Task activation = null;
        bool? authorityAtDiscovery = null, retryAtDiscovery = null;
        try
        {
            ApplicationPreferences.IsSessionSnapshotEnabled = true;
            service = CreateService(owner);
            var workspace = CreatePage(owner, service);
            page = workspace.Page;
            var controller = page.TestController;
            controller.BeforeRecoveryDiscovery = async cancellation =>
            {
                // Capture at the actual entry before another UI callback could
                // obscure an early startup overwrite by failing closed again.
                authorityAtDiscovery = controller.IsBackupEnabled;
                retryAtDiscovery = page.TestSnapshotSettingRetryPending;
                entered.TrySetResult(true);
                await release.Task.WaitAsync(cancellation);
            };
            // The same window is already active before faulting this freshly
            // navigated page. Attaching its frame later needs no new activation
            // that could legitimately consume the retry we are observing.
            Window.Current.Activate();
            ApplicationPreferences.TestSnapshotSettingStore = new SessionSnapshotSettingStore(
                ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                SettingsKey.EditorSessionSnapshotRevisionStr,
                _ => throw new IOException("Owned activation read failure before first Loaded."), ApplicationSettingsStore.Write);
            Check(!page.IsLoaded && !page.TestStartupComplete && !entered.Task.IsCompleted,
                "This real activation fault must precede Loaded and recovery discovery, not merely hold a later startup await.");
            page.TestSessionWindowActivation(active: true);
            Check(page.TestSnapshotSettingRetryPending && !controller.IsBackupEnabled && !controller.TestHasSessionBackupTimer,
                "The actual pre-Loaded activation path must establish fail-closed authority and a retained retry.");
            activation = page.ActivateFilesAsync(new IStorageItem[] { file });
            Window.Current.Content = workspace.Frame;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(authorityAtDiscovery == false && retryAtDiscovery == true,
                "Initial startup discovery must preserve the earlier activation fault rather than enabling capture before its first await.");
            if (restoreDuringDiscovery) ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            release.TrySetResult(true);
            await activation.WaitAsync(TimeSpan.FromSeconds(20));
            await UntilAsync(() => page.TestStartupComplete, "Pre-Loaded fault ownership must still permit actual queued activation and usable startup.");
            Check(page.TestCore.GetTabCount() == 1 && page.TestCore.GetSelectedReadyEditor()?.EditingFile?.IsEqual(file) == true &&
                page.TestCore.GetSelectedReadyEditor().GetText() == "preloaded-authority.txt Ω😀" && page.IsEnabled &&
                page.TestSnapshotSettingRetryPending && !controller.IsBackupEnabled && !controller.TestHasSessionBackupTimer &&
                !await controller.SaveForSuspensionAsync(CancellationToken.None),
                "Persistent or recovered storage cannot clear a pre-Loaded authority fence through startup; the requested document stays usable and suspension capture stays disabled.");
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            page.TestSessionWindowActivation(active: true);
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Check(page.TestSnapshotSettingTask.IsCompletedSuccessfully && !page.TestSnapshotSettingRetryPending &&
                controller.IsBackupEnabled && controller.TestHasSessionBackupTimer && page.TestCore.GetTabCount() == 1 &&
                page.TestCore.GetSelectedReadyEditor()?.EditingFile?.IsEqual(file) == true,
                "A later genuine activation retry must restore backup exactly through normal convergence without restarting or duplicating the workspace.");
        }
        finally
        {
            release.TrySetResult(true);
            ApplicationPreferences.TestSnapshotSettingStore = originalStore;
            if (page != null) await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (activation != null) await activation.WaitAsync(TimeSpan.FromSeconds(20));
            if (service != null) await service.DisposeAsync();
            Window.Current.Content = previous;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            await SessionTestProtocol.CleanupAsync(owner);
            await file.DeleteAsync();
        }
    }
}
