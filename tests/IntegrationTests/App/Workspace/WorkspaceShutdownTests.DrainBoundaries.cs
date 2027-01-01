// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions.Storage;
using NotepadsEditorTests;
using NotepadsIntegrationTests;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class WorkspaceShutdownTests
{
    private static async Task VerifyCheckpointFailureNoticeAdmissionAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        await using var host = await FeatureTestHost.CreateAsync();
        var page = host.Page;
        var controller = page.TestController;
        try
        {
            await page.TestSnapshotSettingAsync(true);
            controller.StopSessionBackup();
            var notices = page.TestBackupFailureNoticeCount;
            page.TestRestorationFailureEvent();
            Check(page.TestBackupFailureNoticeCount == notices + 1,
                "The actual live recovery-failure presentation callback still reports an enabled current session.");
            notices = page.TestBackupFailureNoticeCount;
            page.TestRestorationFailureEvent(new object());
            Check(page.TestBackupFailureNoticeCount == notices, "A retired session sender cannot notify the current page.");

            // The setting converger begins with Task.Yield. Invoke the real
            // subscribed callback on this same UI turn while backing state is ON.
            ApplicationPreferences.IsSessionSnapshotEnabled = false;
            Check(controller.IsBackupEnabled, "OFF intent is visible before asynchronous backing-state convergence.");
            page.TestRestorationFailureEvent();
            Check(page.TestBackupFailureNoticeCount == notices,
                "An already-published OFF intent suppresses failure feedback before its asynchronous controller reset.");
            await page.TestSnapshotSettingAsync(true);
            controller.StopSessionBackup();
            page.TestRestorationFailureEvent(lastTabClosing: true);
            Check(page.TestBackupFailureNoticeCount == notices,
                "A recovery failure callback is silent while the last-tab close owner is active.");
            controller.IsBackupEnabled = false;
            page.TestRestorationFailureEvent();
            Check(page.TestBackupFailureNoticeCount == notices, "A disabled backing session cannot post obsolete checkpoint feedback.");
            controller.IsBackupEnabled = true;
            page.TestRestorationFailureEvent();
            Check(page.TestBackupFailureNoticeCount == notices + 1,
                "The boundary permits the next current live session failure after transient suppression ends.");
        }
        finally { await page.TestSnapshotSettingAsync(snapshots); }
    }

    private static async Task VerifyResetDrainsCheckpointAfterWorkerFailureAsync()
    {
        foreach (var faultedWorker in new[] { false, true })
        {
            var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
            var workspace = await CreateLifetimeWorkspaceAsync(() => { });
            var page = workspace.Page;
            var controller = page.TestController;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failure = new IOException("Injected restoration failure while a real checkpoint owns publication.");
            Task checkpoint = null, clearing = null;
            try
            {
                await page.TestSnapshotSettingAsync(true);
                controller.StopSessionBackup();
                workspace.Core.GetSelectedReadyEditor().TypeText("held checkpoint before failed reset 日本語😀");
                controller.TestCheckpointYield = _ => Task.FromResult(true);
                controller.BeforeSessionPublication = async () => { entered.TrySetResult(); await release.Task; };
                checkpoint = controller.TestStartCheckpointAsync();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                if (faultedWorker) controller.TestHoldRestoreDrain(Task.FromException(failure));
                else controller.TestSetRestoreDrainFailure(failure);
                var lifetime = controller.TestRestorationLifetime;
                clearing = controller.ClearSessionDataAsync();
                Check(!clearing.IsCompleted && !checkpoint.IsCompleted && controller.TestRestorationPaused &&
                    ReferenceEquals(lifetime, controller.TestRestorationLifetime),
                    "A failed worker/retirement cannot resume or dispose the canceled lifetime while an actual checkpoint publication remains held.");
                release.TrySetResult();
                try
                {
                    await clearing.WaitAsync(TimeSpan.FromSeconds(15));
                    throw new InvalidOperationException("The injected restoration failure must remain observable after the complete drain.");
                }
                catch (Exception error) when (ReferenceEquals(error, failure) || ReferenceEquals(error.InnerException, failure)) { }
                await checkpoint.WaitAsync(TimeSpan.FromSeconds(15));
                Check(!controller.TestRestorationPaused && !ReferenceEquals(lifetime, controller.TestRestorationLifetime),
                    "Only complete checkpoint unwind permits restoration to acquire a replacement lifetime after reset failure.");
            }
            finally
            {
                release.TrySetResult();
                if (checkpoint != null) await checkpoint.WaitAsync(TimeSpan.FromSeconds(15));
                if (clearing != null)
                    try { await clearing.WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (Exception error) when (ReferenceEquals(error, failure) || ReferenceEquals(error.InnerException, failure)) { }
                controller.TestSetRestoreDrainFailure(null);
                if (faultedWorker) controller.TestHoldRestoreDrain(Task.CompletedTask);
                controller.TestCheckpointYield = null;
                controller.BeforeSessionPublication = null;
                try { await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                finally
                {
                    ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
                    await SessionTestProtocol.CleanupAsync(workspace.Owner);
                }
            }
        }
    }
}
