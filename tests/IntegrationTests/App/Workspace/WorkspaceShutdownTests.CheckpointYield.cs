// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions.Storage;
using NotepadsEditorTests;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class WorkspaceShutdownTests
{
    private static async Task VerifyCheckpointYieldBoundariesAsync(StringBuilder log)
    {
        foreach (var outcome in new[] { "canceled", "refused", "throwing" })
        {
            var releases = 0;
            var workspace = await CreateLifetimeWorkspaceAsync(() => ++releases);
            var page = workspace.Page;
            var controller = page.TestController;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var publications = 0;
            controller.BeforeSessionPublication = () => { ++publications; return Task.CompletedTask; };
            controller.TestCheckpointYield = _ =>
            {
                entered.TrySetResult();
                if (outcome == "throwing") throw new IOException("Injected scheduling failure before capture.");
                return outcome == "refused" ? Task.FromResult(false) : held.Task;
            };
            try
            {
                // Start the actual stored checkpoint worker directly; a recovery
                // roster is unnecessary before this pre-capture scheduling phase.
                var work = controller.TestStartCheckpointAsync();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (outcome != "canceled") await work.WaitAsync(TimeSpan.FromSeconds(10));
                else Check(!work.IsCompleted, "The actual checkpoint worker is held at its scheduling yield before disposal.");
                await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await work.WaitAsync(TimeSpan.FromSeconds(5));
                Check(publications == 0 && releases == 1 && workspace.Registry.TestParticipantCount == 0 &&
                    workspace.Core.TestShutdownDisposed && page.TestFailedGraphRetainedCount(controller) == 0 &&
                    !SessionScopeLease.HasWriterLease(workspace.Owner),
                    "A checkpoint that never started capture drains and releases actual ownership after a canceled/refused/faulted empty yield: " + outcome);
            }
            finally
            {
                held.TrySetResult(false);
                controller.BeforeSessionPublication = null;
                controller.TestCheckpointYield = null;
                await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await SessionTestProtocol.CleanupAsync(workspace.Owner);
            }
        }

        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var released = 0;
        var live = await CreateLifetimeWorkspaceAsync(() => ++released);
        var livePage = live.Page;
        var sessions = livePage.TestController;
        var reported = 0;
        void ThrowingPresentation(object sender, EventArgs args) { ++reported; throw new InvalidOperationException("Injected presentation subscriber failure."); }
        try
        {
            await livePage.TestSnapshotSettingAsync(true);
            sessions.StopSessionBackup();
            live.Core.GetSelectedReadyEditor().TypeText("unpersisted native content Ω");
            sessions.TestCheckpointYield = _ => Task.FromResult(true);
            sessions.BeforeSessionPublication = () => throw new IOException("Injected real save publication failure.");
            sessions.RestorationBackupFailed += ThrowingPresentation;
            await sessions.TestStartCheckpointAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(reported == 1 && !await sessions.SaveSessionAsync(),
                "A genuine checkpoint persistence failure remains false and reported even when its presentation subscriber throws.");
            Check(!await livePage.TestCloseWindowAsync().WaitAsync(TimeSpan.FromSeconds(15)) && released == 0 &&
                live.Registry.TestParticipantCount == 1 && livePage.IsEnabled &&
                live.Core.GetSelectedReadyEditor().GetText() == "unpersisted native content Ω",
                "The real save failure still vetoes actual window close and retains editable native content and ownership.");
            sessions.BeforeSessionPublication = null;
            Check(await sessions.SaveSessionAsync(), "The actual persistence path recovers after the injected failure is removed.");
        }
        finally
        {
            sessions.RestorationBackupFailed -= ThrowingPresentation;
            sessions.BeforeSessionPublication = null;
            sessions.TestCheckpointYield = null;
            await livePage.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(15));
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            await SessionTestProtocol.CleanupAsync(live.Owner);
        }
        Check(released == 1 && !SessionScopeLease.HasWriterLease(live.Owner), "Successful final drain releases ownership once.");
        await VerifyCheckpointFailureNoticeAdmissionAsync();
        await VerifyResetDrainsCheckpointAfterWorkerFailureAsync();
        log.AppendLine("PASS: actual stored checkpoint cancellation/refusal/fault before capture drains cleanly; a real publication failure remains false, reported and vetoes window close, independently of a throwing presentation subscriber.");
        log.AppendLine("PASS: snapshot OFF intent/last-close/backing-disabled/retired-sender suppress obsolete recovery callbacks; reset drains an actual held checkpoint before replaying worker or retirement failure and replacing its lifetime.");
    }
}
