// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Notepads.Composition;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Storage;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Views.MainPage;
using Notepads.Presentation.Workspace;
using NotepadsEditorTests;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class WorkspaceShutdownTests
{
    private static async Task VerifyStartupRecoveryDialogAdmissionAsync(StringBuilder log)
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var previous = Window.Current.Content;
        var owner = Guid.NewGuid();
        var registry = new SessionRegistry();
        var scope = new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary };
        var service = new SessionService(scope, SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
        NotepadsMainPage page = null;
        try
        {
            ApplicationPreferences.IsSessionSnapshotEnabled = true;
            // Use the actual recovery catalog's blocked-scope path in the
            // isolated root. No controller outcome or dialog flag is injected.
            Directory.CreateDirectory(Path.Combine(RecoveryRootStore.CreateStore().Paths.ScopePath(owner), "Unrecognized"));
            var context = new WindowContext("Startup corruption admission", owner, true, owner, Window.Current.Dispatcher,
                service, registry.Register, () => { });
            var frame = new Frame();
            Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, null)), "The blocked primary fixture navigates its real startup page.");
            page = (NotepadsMainPage)frame.Content;
            Window.Current.Content = frame;
            Window.Current.Activate();
            await UntilAsync(() => service.IsRecoveryBlocked && ActiveVisibleDialog() is SessionCorruptionErrorDialog,
                "Real startup discovery presents its corruption dialog before startup completes.");
            var startupDialog = DialogManager.ActiveDialog;
            Check(!page.TestStartupComplete, "The corruption dialog is owned by the still-running startup decision.");
            Check(!await page.TestCloseWindowAsync().WaitAsync(TimeSpan.FromSeconds(15)) &&
                ReferenceEquals(startupDialog, DialogManager.ActiveDialog),
                "A real window close against blocked recovery is vetoed while the existing startup dialog remains its sole owner.");
            var startup = UntilAsync(() => page.TestStartupComplete, "Startup finishes after its existing recovery dialog is dismissed.");
            await ChooseDialogAsync(startup, "CloseButton");
            await page.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(DialogManager.ActiveDialog == null && page.IsEnabled && page.TestCore.GetSelectedReadyEditor() != null,
                "Dismissing the startup recovery dialog leaves a usable window without a duplicate queued corruption dialog.");
            log.AppendLine("PASS: actual blocked primary startup plus window-close veto shares one recovery dialog and completes without a duplicate prompt.");
        }
        finally
        {
            if (page != null) await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await service.DisposeAsync();
            Window.Current.Content = previous;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            await SessionTestProtocol.CleanupAsync(owner);
        }
    }

    private static async Task VerifyStartupRecoveryCloseRaceAsync(StringBuilder log, bool discard)
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var previous = Window.Current.Content;
        var owner = Guid.NewGuid();
        var registry = new SessionRegistry();
        var scope = new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary };
        var service = new SessionService(scope, SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = Path.Combine(RecoveryRootStore.CreateStore().Paths.ScopePath(owner), "Unrecognized");
        var requests = 0;
        NotepadsMainPage page = null;
        var previousObserver = DialogQueue<NotepadsDialog, ContentDialogResult?>.TestAnyAdmission;
        try
        {
            ApplicationPreferences.IsSessionSnapshotEnabled = true;
            Directory.CreateDirectory(blocked);
            var context = new WindowContext("Startup close race", owner, true, owner, Window.Current.Dispatcher,
                service, registry.Register, () => { });
            var frame = new Frame();
            Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, null)), "The startup-close fixture navigates its real primary page.");
            page = (NotepadsMainPage)frame.Content;
            page.TestController.BeforeRecoveryDiscovery = async cancellation =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            };
            DialogQueue<NotepadsDialog, ContentDialogResult?>.TestAnyAdmission = dialog =>
            {
                previousObserver?.Invoke(dialog);
                if (dialog is SessionCorruptionErrorDialog) ++requests;
            };
            Window.Current.Content = frame;
            Window.Current.Activate();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var core = (NotepadsCore)page.TestCore;
            var editor = (TextEditor)await core.CreateNewTextEditorAsync("startup-dirty.txt");
            core.OpenTextEditor(editor);
            editor.TypeText("unsaved startup close");
            new SessionSnapshotSettingStore(ApplicationData.Current.LocalFolder.Path,
                SettingsKey.EditorEnableSessionBackupAndRestoreBool, SettingsKey.EditorSessionSnapshotRevisionStr,
                ApplicationSettingsStore.Read, ApplicationSettingsStore.Write).Write(false);
            var closing = page.TestCloseWindowAsync();
            Check(!closing.IsCompleted && !page.IsEnabled, "The real close must wait for admitted discovery while input is fenced.");
            release.TrySetResult();
            await ChooseDialogAsync(closing, discard ? "SecondaryButton" : "CloseButton", whileDialogOpen: () =>
            {
                Check(ActiveVisibleDialog() is AppCloseSaveReminderDialog && requests == 0,
                    "Startup must neither submit nor preempt a recovery dialog while the actual close decision owns presentation.");
                // Discovery has already observed the real blocked scope. Remove
                // only this injected fixture obstruction so a requested discard
                // can subsequently pass the fresh explicit-close authority check.
                if (discard) Directory.Delete(blocked);
                return Task.CompletedTask;
            });
            if (discard)
            {
                Check(await closing, "Discard must finish the actual close after its owned corruption fixture is cleared.");
                await UntilAsync(() => page.TestStartupAdmissionSettled, "Closed startup must release activation admission without presenting recovery UI.");
                Check(requests == 0 && DialogManager.ActiveDialog == null,
                    "A completed close must discard the deferred startup recovery presentation.");
            }
            else
            {
                Check(!await closing && page.IsEnabled, "Cancel must leave the real startup window usable.");
                await UntilAsync(() => ActiveVisibleDialog() is SessionCorruptionErrorDialog && requests == 1,
                    "Canceling close must resume exactly one deferred startup recovery dialog.");
                var startup = UntilAsync(() => page.TestStartupComplete, "Startup must finish when its sole recovery dialog closes.");
                await ChooseDialogAsync(startup, "CloseButton");
                Check(requests == 1 && DialogManager.ActiveDialog == null, "Canceled close must not lose or duplicate the startup recovery decision.");
            }
            log.AppendLine("PASS: held actual startup corruption respects window close " + (discard ? "discard" : "cancel") + " without preemption or duplicate recovery UI.");
        }
        finally
        {
            release.TrySetResult();
            DialogQueue<NotepadsDialog, ContentDialogResult?>.TestAnyAdmission = previousObserver;
            DialogManager.ActiveDialog?.Hide();
            if (page != null) await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await service.DisposeAsync();
            Window.Current.Content = previous;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            await SessionTestProtocol.CleanupAsync(owner);
        }
    }

    private static async Task VerifyStartupRecoveryQueuesBehindTabDecisionAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var previous = Window.Current.Content;
        var owner = Guid.NewGuid();
        var registry = new SessionRegistry();
        var scope = new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary };
        var service = new SessionService(scope, SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        NotepadsMainPage page = null;
        Task tabClose = null;
        var previousObserver = DialogQueue<NotepadsDialog, ContentDialogResult?>.TestAnyAdmission;
        try
        {
            ApplicationPreferences.IsSessionSnapshotEnabled = true;
            Directory.CreateDirectory(Path.Combine(RecoveryRootStore.CreateStore().Paths.ScopePath(owner), "Unrecognized"));
            var context = new WindowContext("Startup user-dialog queue", owner, true, owner, Window.Current.Dispatcher,
                service, registry.Register, () => { });
            var frame = new Frame();
            Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, null)), "The real blocked primary startup page navigates.");
            page = (NotepadsMainPage)frame.Content;
            page.TestController.BeforeRecoveryDiscovery = async cancellation =>
            { entered.TrySetResult(); await release.Task.WaitAsync(cancellation); };
            DialogQueue<NotepadsDialog, ContentDialogResult?>.TestAnyAdmission = dialog =>
            {
                previousObserver?.Invoke(dialog);
                if (dialog is SessionCorruptionErrorDialog) ++requests;
            };
            Window.Current.Content = frame;
            Window.Current.Activate();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var core = (NotepadsCore)page.TestCore;
            var editor = (TextEditor)await core.CreateNewTextEditorAsync("startup tab decision.txt");
            core.OpenTextEditor(editor);
            editor.TypeText("keep the user's in-progress tab choice");
            tabClose = page.TestCloseTabAsync(core.GetTab(editor));
            await UntilAsync(() => ActiveVisibleDialog() is SetCloseSaveReminderDialog,
                "The user opens the actual tab-close reminder while startup discovery is still in flight.");
            var reminder = DialogManager.ActiveDialog;
            release.TrySetResult();
            await UntilAsync(() => requests == 1, "Actual startup corruption must submit exactly one recovery dialog behind the user decision.");
            Check(ReferenceEquals(ActiveVisibleDialog(), reminder) && !reminder.IsAborted && !tabClose.IsCompleted,
                "A startup error must queue without preempting or implicitly canceling an existing non-window-close user dialog.");
            await ChooseDialogAsync(tabClose, "CloseButton");
            await UntilAsync(() => ActiveVisibleDialog() is SessionCorruptionErrorDialog,
                "The startup recovery dialog becomes visible only after the user's tab decision releases its modal owner.");
            var startup = UntilAsync(() => page.TestStartupComplete, "Startup completes after its queued recovery decision is dismissed.");
            await ChooseDialogAsync(startup, "CloseButton");
            Check(requests == 1 && core.GetTab(editor) != null && editor.GetText() == "keep the user's in-progress tab choice",
                "Queued recovery preserves the canceled tab's exact draft and creates no duplicate recovery dialog.");
        }
        finally
        {
            release.TrySetResult();
            DialogQueue<NotepadsDialog, ContentDialogResult?>.TestAnyAdmission = previousObserver;
            DialogManager.ActiveDialog?.Hide();
            if (tabClose != null) await tabClose.WaitAsync(TimeSpan.FromSeconds(20));
            if (page != null) await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await service.DisposeAsync();
            Window.Current.Content = previous;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            await SessionTestProtocol.CleanupAsync(owner);
        }
    }
}
