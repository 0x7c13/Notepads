// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions.Recovery;
using Notepads.Features.Sessions.Storage;
using Notepads.Presentation.Views.MainPage;
using NotepadsWorkspaceTests;

namespace NotepadsIntegrationTests;

internal static class SessionSnapshotSettingLifecycle
{
    private static Task _heldReset;
    private static Guid _exitOwner, _exitPreviousEpoch;
    private static string _exitLegacyFingerprint;
    private static bool _observeOffExit, _oldExitPolicy;

    internal static void ObserveExit()
    {
        if (!_observeOffExit) return;
        _observeOffExit = false;
        var receipt = Path.Combine(ApplicationData.Current.LocalFolder.Path,
            $"snapshot-last-tab-off-exit-{Environment.ProcessId}.txt");
        try
        {
            Task.Run(() => SessionSnapshotSettingTests.RequireResetAsync(_exitOwner, _exitPreviousEpoch, _exitLegacyFingerprint))
                .GetAwaiter().GetResult();
            if (ApplicationPreferences.IsSessionSnapshotEnabled)
                throw new InvalidOperationException("The last-tab exit changed its completed OFF intent.");
            using var process = Process.GetCurrentProcess();
            File.WriteAllText(receipt, "PASS\n" + process.StartTime.ToUniversalTime().Ticks + "\n" +
                _exitPreviousEpoch.ToString("N") + "\n" + _exitLegacyFingerprint);
        }
        catch (Exception error) { File.WriteAllText(receipt, "FAIL\n" + error); }
        finally { ApplicationPreferences.ExitWhenLastTabClosed = _oldExitPolicy; }
    }

    internal static async Task CommandAsync(NotepadsMainPage page, string action)
    {
        if (action == "begin-snapshot-off-failure")
        {
            await page.TestSnapshotSettingAsync(true);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = Path.Combine(ApplicationData.Current.LocalFolder.Path, "snapshot-reset-failure-gate.txt");
            if (!File.Exists(gate)) throw new InvalidOperationException("The runner did not hold the reset gate.");
            page.TestController.BeforeRecoveryReset = async () =>
            {
                page.TestController.BeforeRecoveryReset = null;
                entered.TrySetResult();
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (File.Exists(gate))
                {
                    if (DateTime.UtcNow > deadline) throw new TimeoutException("The runner did not release the reset gate.");
                    await Task.Delay(25);
                }
                throw new IOException("The older process's OFF failed after another process changed ON then OFF.");
            };
            _heldReset = page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        else if (action == "begin-snapshot-off-last-tab-exit")
        {
            if (page.TestCore.GetTabCount() != 1)
                throw new InvalidOperationException("The OFF last-tab fixture requires one secondary tab.");
            await page.TestSnapshotSettingAsync(true);
            _exitOwner = page.TestCore.DocumentOwnerId;
            using (await SessionRecoveryTransaction.EnterAsync())
                _exitPreviousEpoch = (await SessionRecoveryCatalog.ReadScopeAsync(_exitOwner)).Stamp.EpochId;
            _exitLegacyFingerprint = await SessionSnapshotSettingTests.SeedLegacyMarkerAsync(_exitOwner);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = Path.Combine(ApplicationData.Current.LocalFolder.Path, "snapshot-last-tab-exit-gate.txt");
            if (!File.Exists(gate)) throw new InvalidOperationException("The runner did not hold last-tab reset admission.");
            page.TestController.BeforeRecoveryReset = async () =>
            {
                page.TestController.BeforeRecoveryReset = null;
                entered.TrySetResult();
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (File.Exists(gate))
                {
                    if (DateTime.UtcNow > deadline) throw new TimeoutException("The runner did not release last-tab reset admission.");
                    await Task.Delay(25);
                }
            };
            _heldReset = page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            _oldExitPolicy = ApplicationPreferences.ExitWhenLastTabClosed;
            ApplicationPreferences.ExitWhenLastTabClosed = true;
            _observeOffExit = true;
            // This is the production final-deletion event boundary; framework
            // Exit is observed after it has drained the held OFF reset.
            page.TestCore.DeleteTab(page.TestCore.GetSelectedTab());
            if (!page.TestLastTabCloseInProgress || page.TestCore.GetTabCount() != 0)
                throw new InvalidOperationException("Last-tab exit did not wait for the held OFF reset.");
        }
        else if (action == "snapshot-aba")
        {
            await page.TestSnapshotSettingAsync(true);
            await page.TestSnapshotSettingAsync(false);
        }
        else if (action == "finish-snapshot-off-failure")
        {
            if (_heldReset == null) throw new InvalidOperationException("No snapshot reset was held.");
            await _heldReset.WaitAsync(TimeSpan.FromSeconds(30));
            _heldReset = null;
            if (ApplicationPreferences.IsSessionSnapshotEnabled || page.TestController.IsBackupEnabled)
                throw new InvalidOperationException("An old OFF failure replaced the newer process's OFF intent.");
        }
        else if (action == "snapshot-read-latest")
        {
            ApplicationPreferences.RefreshSessionSnapshotSetting();
        }
        else if (action == "snapshot-on")
        {
            await page.TestSnapshotSettingAsync(true);
        }
    }
}
