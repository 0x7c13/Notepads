// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Composition;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Recovery;
using Notepads.Features.Sessions.Storage;
using Notepads.Features.Sessions.Transfer;
using Notepads.Features.Sessions.Validation;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Views.MainPage;
using Notepads.Presentation.Workspace;
using Notepads.Presentation.Workspace.Activation;
using Windows.ApplicationModel;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static class WindowMoveFeatureTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        var phaseBaseline = SnapshotSettingState.Capture();
        Check(phaseBaseline.HasEnabled && phaseBaseline.EnabledValue is false && !phaseBaseline.HasRevision &&
            phaseBaseline.Cached == new SessionSnapshotSetting(false, Guid.Empty),
            "Window-move phase enters with the expected snapshots=false default baseline and absent revision key.");
        await NotepadsWorkspaceTests.ContentModificationTransferTests.RunAsync(log);
        await VerifyFileMoveAsync("SecondaryButton");
        Check(SnapshotSettingState.Capture().Matches(phaseBaseline),
            "Secondary-discard file move restores raw snapshot keys and cached intent.");
        await VerifyFileMoveAsync("PrimaryButton");
        Check(SnapshotSettingState.Capture().Matches(phaseBaseline),
            "Primary-save file move restores raw snapshot keys and cached intent.");
        await VerifyFailureAsync();
        await VerifyCancellationAsync();
        await VerifyMissingDirectoryFenceAsync();
        await VerifyReceiverCloseBeforeReceiptAsync();
        await VerifyPinnedPayloadCleanupAsync();
        await VerifyCloseDuringReceiptPublicationAsync(cancel: true);
        await VerifyCloseDuringReceiptPublicationAsync(cancel: false);
        await VerifyReceiverResetBeforeAcknowledgementAsync();
        await VerifySourceCloseVetoAfterMoveAsync();
        Check(SnapshotSettingState.Capture().Matches(phaseBaseline),
            "Source close-veto move restores raw snapshot keys and cached intent before later move cases.");
        foreach (var rightToLeft in new[] { false, true }) await VerifyMoveAsync(rightToLeft);
        await VerifyMoveAsync(false, diff: true);
        await VerifyFileMoveAsync();
        await VerifyPreferredColumnAsync();
        foreach (var rtl in new[] { false, true }) await VerifyRectangleAsync(rtl);
        await VerifySnapshotSettingOwnershipAsync(phaseBaseline);
        Check(SnapshotSettingState.Capture().Matches(phaseBaseline) &&
            !ApplicationPreferences.IsSessionSnapshotEnabled && !ApplicationPreferences.PeekSessionSnapshotEnabled(),
            "The whole window-move phase preserves its incoming snapshots=false baseline and absent revision key.");
        log.AppendLine("PASS: window move menu admission, refused launch, background draft move, .LOG, undo/redo, selections, RTL and duplicate delivery.");
        log.AppendLine("PASS: first/repeated receiver snapshots and secondary Cancel/Save/Discard preserve content and durably retire closed tabs.");
        log.AppendLine("PASS: receipt completion during close retains pending routing until Cancel resumes startup; approved closure never promotes the receiver.");
        log.AppendLine("PASS: a sole-tab move completing during a failed window close leaves an editable fallback and cannot leak its automatic-exit intent.");
        log.AppendLine("PASS: missing transient directories fence idempotently; pre-receipt receiver close releases source input promptly; the last receipt reader cleans pinned payloads.");
        log.AppendLine("PASS: window-move snapshot ownership restores raw Boolean/revision presence/values and cached intent across false/revision, true, absent-key, and receiver/source disposal-failure baselines.");
    }

    private static async Task VerifyMissingDirectoryFenceAsync()
    {
        var token = new TransferToken
        {
            TransferId = Guid.NewGuid(), SourceInstanceId = Guid.NewGuid(), SourceEditorId = Guid.NewGuid(),
            SourceOwnerId = Guid.NewGuid(), SourceEpochId = Guid.NewGuid(), Nonce = Guid.NewGuid(),
            DescriptorSha256 = new string('a', 64)
        };
        var directory = Path.GetDirectoryName(WindowMoveStore.StatePath(token));
        Check(!Directory.Exists(directory) && await WindowMoveStore.FenceAsync(token, CancellationToken.None) == WindowMoveEvidence.Absent,
            "A capture canceled before directory creation still fences as an absent move.");
        Check(await WindowMoveStore.FenceAsync(token, CancellationToken.None) == WindowMoveEvidence.Absent && !Directory.Exists(directory),
            "Repeated retirement of a cleaned transient directory is idempotent and does not recreate it.");
    }

    private static async Task VerifyReceiverCloseBeforeReceiptAsync()
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var tab = source.Core.GetSelectedTab();
        var editor = (TextEditor)tab.ReadyEditor;
        editor.TypeText("receiver closes before receipt 日本語😀");
        NotepadsMainPage receiver = null;
        TransferToken token = null;
        TestLauncher.DataLaunch = async (_, _, data) =>
        {
            token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            var owner = token.TransferId;
            var registry = new SessionRegistry();
            var scope = new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary };
            var service = new SessionService(scope, SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
            var context = new WindowContext("Pre-receipt close tests", owner, false, owner, Window.Current.Dispatcher,
                service, registry.Register, () => { }, token);
            var frame = new Frame();
            Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, token)), "The dedicated pre-receipt receiver navigates.");
            receiver = (NotepadsMainPage)frame.Content;
            Check(receiver.TestCore.GetTabCount() == 0 && !receiver.TestStartupComplete, "The dedicated receiver closes before Loaded can admit its receipt.");
            await receiver.TestDisposeWindowAsync();
            return true;
        };
        try
        {
            Check(!await source.Core.MoveTabToNewWindowAsync(tab).WaitAsync(TimeSpan.FromSeconds(10)) && source.Core.ContainsTab(tab) &&
                !editor.IsMovingToWindow && editor.IsEnabled && !editor.TestNativeCore.TestFeatureNative.ReadOnly,
                "Closing the receiver before receipt wakes the source promptly and releases both input guards.");
            Check(!await WindowMoveStore.IsPendingAsync(token, CancellationToken.None) && !File.Exists(WindowMoveStore.StatePath(token)),
                "Pre-receipt receiver disposal retires its request and payload without authorizing source removal.");
        }
        finally { if (receiver != null) await receiver.TestDisposeWindowAsync(); }
    }

    private static async Task VerifyPinnedPayloadCleanupAsync()
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var tab = source.Core.GetSelectedTab();
        tab.ReadyEditor.TypeText("pinned transient payload العربية 日本語 😀");
        source.Core.OpenTextEditor(await source.Core.CreateNewTextEditorAsync("keep source window"));
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        NotepadsMainPage receiver = null;
        NotepadsCore receiverCore = null;
        TransferToken token = null;
        Task<bool> moving = null;
        TestLauncher.DataLaunch = async (_, _, data) =>
        {
            token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            var owner = token.TransferId;
            var registry = new SessionRegistry();
            var scope = new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary };
            var service = new SessionService(scope, SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
            var context = new WindowContext("Payload cleanup race tests", owner, false, owner, Window.Current.Dispatcher,
                service, registry.Register, () => { }, token);
            var frame = new Frame();
            Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, token)), "The pinned-payload receiver navigates.");
            receiver = (NotepadsMainPage)frame.Content;
            receiverCore = (NotepadsCore)receiver.TestCore;
            receiverCore.WindowMoveReceiptPublished = async () => { receipt.TrySetResult(); await release.Task; };
            Window.Current.Content = frame;
            Window.Current.Activate();
            await receipt.Task;
            return true;
        };
        try
        {
            moving = source.Core.MoveTabToNewWindowAsync(tab);
            await receipt.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Check(await moving.WaitAsync(TimeSpan.FromSeconds(10)) && !source.Core.ContainsTab(tab) && File.Exists(WindowMoveStore.StatePath(token)),
                "Source acknowledgement finishes while the receiver's publication reader still pins the transient payload.");
            release.TrySetResult();
            await receiver.ActivateWindowMoveAsync(token).WaitAsync(TimeSpan.FromSeconds(20));
            Check(!Directory.Exists(Path.GetDirectoryName(WindowMoveStore.StatePath(token))) && receiverCore.GetTabCount() == 1,
                "The receiver releases its reader and removes the payload that source cleanup could not yet collect.");
        }
        finally
        {
            release.TrySetResult();
            if (moving != null) await moving.WaitAsync(TimeSpan.FromSeconds(20));
            if (receiverCore != null) receiverCore.WindowMoveReceiptPublished = null;
            if (receiver != null) await receiver.TestDisposeWindowAsync();
        }
    }

    private static async Task VerifyFailureAsync()
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var tab = source.Core.GetSelectedTab();
        var editor = (TextEditor)tab.ReadyEditor;
        editor.TypeText("source 中文 remains");
        TransferToken token = null;
        TestLauncher.DataLaunch = (uri, options, data) =>
        {
            token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            Check(options.TargetApplicationPackageFamilyName == Package.Current.Id.FamilyName && uri.AbsolutePath == "/" + token.TransferId.ToString("N"),
                "The menu launches an identity-only request addressed to this package.");
            return Task.FromResult(false);
        };
        Check(!await source.Core.MoveTabToNewWindowAsync(tab), "A refused broker launch does not report a move.");
        Check(source.Core.ContainsTab(tab) && editor.GetText() == "source 中文 remains" && editor.TestNativeCore.IsEnabled &&
            !editor.TestNativeCore.TestFeatureNative.ReadOnly, "Refusal retains the source text and releases both editing guards.");
        using (await SessionRecoveryTransaction.EnterAsync())
        {
            bool refused = false;
            try { await WindowMoveStore.ReadPendingAsync(token, CancellationToken.None); }
            catch (FileNotFoundException) { refused = true; }
            catch (DirectoryNotFoundException) { refused = true; }
            Check(refused, "Failed launch fences late activation before source editing resumes.");
        }
        editor.TestNativeCore.TestFeatureNative.Undo();
        Check(editor.IsDocumentEmpty, "Refusal preserves the original undo history.");
    }

    private static async Task VerifyCancellationAsync()
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var tab = source.Core.GetSelectedTab();
        var editor = (TextEditor)tab.ReadyEditor;
        editor.TypeText("cancelled move retains this text");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TestLauncher.DataLaunch = (_, _, _) => { entered.TrySetResult(); return launch.Task; };
        try
        {
            var moving = source.Core.MoveTabToNewWindowAsync(tab);
            await Task.WhenAny(entered.Task, moving).WaitAsync(TimeSpan.FromSeconds(20));
            Check(entered.Task.IsCompleted, "The cancellation fixture must reach the broker before it can cancel the move.");
            editor.CancelWindowMove();
            Check(!await moving.WaitAsync(TimeSpan.FromSeconds(20)) && source.Core.ContainsTab(tab) &&
                editor.IsEnabled && !editor.TestNativeCore.TestFeatureNative.ReadOnly,
                "Cancellation fences and releases the source without waiting for the broker callback.");
        }
        finally { launch.TrySetResult(true); }
    }

    private static async Task VerifyCloseDuringReceiptPublicationAsync(bool cancel)
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var original = source.Core.GetSelectedTab();
        var editor = (TextEditor)original.ReadyEditor;
        const string text = "receipt-close routing retains draft العربية 日本語 😀";
        editor.TypeText(text);
        var remaining = await source.Core.CreateNewTextEditorAsync("remaining receipt-close source");
        source.Core.OpenTextEditor(remaining);
        var activeBefore = ApplicationSettingsStore.Read(SettingsKey.ActiveInstanceIdStr);
        var family = Package.Current.Id.FamilyName;
        var receiptCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInstallation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BootstrapContext bootstrap = null;
        NotepadsMainPage receiver = null;
        NotepadsCore receiverCore = null;
        TransferToken token = null;
        Task<bool> moving = null, close = null;
        TestLauncher.DataLaunch = async (_, _, data) =>
        {
            token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            bootstrap = new BootstrapContext(windowMove: token);
            bootstrap.MarkWindowMovePending(family);
            var owner = token.TransferId;
            var registry = new SessionRegistry();
            var scope = new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary };
            var sessions = new SessionService(scope, SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
            var context = new WindowContext("Receipt-close routing tests", owner, false, owner, Window.Current.Dispatcher,
                sessions, registry.Register, bootstrap.ReleaseInstanceOwnership, token,
                completeWindowMove: bootstrap.CompleteWindowMove);
            var frame = new Frame();
            Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, token)),
                "The receipt-close receiver must use production move navigation.");
            receiver = (NotepadsMainPage)frame.Content;
            receiverCore = (NotepadsCore)receiver.TestCore;
            receiverCore.WindowMoveReceiptPublished = async () =>
            {
                receiptCommitted.TrySetResult();
                await releaseInstallation.Task;
                if (!cancel) throw new OperationCanceledException("A diagnostic observer cannot revoke the committed receipt.");
            };
            Window.Current.Content = frame;
            Window.Current.Activate();
            // Keep the source from acknowledging or cleaning its move until the
            // receiving close decision has examined the committed target receipt.
            await releaseLaunch.Task;
            return true;
        };
        try
        {
            moving = source.Core.MoveTabToNewWindowAsync(original);
            await receiptCommitted.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Check(await TransferRecoveryStore.HasReceiptAsync(token) && receiverCore.GetTabCount() == 0 &&
                PendingWindowMove.Exists(family, token.TransferId.ToString()),
                "The receiver must hold a real committed receipt before editor installation with its routing marker retained.");
            close = receiver.TestCloseWindowAsync();
            Check(receiverCore.IsClosing && !receiver.IsEnabled && !close.IsCompleted,
                "Close must fence the receiving window while its committed publication owns the session coordinator.");
            ApplicationSettingsStore.Write(SettingsKey.ActiveInstanceIdStr, source.Core.DocumentOwnerId.ToString());
            releaseInstallation.TrySetResult();
            await ChooseDialogAsync(close, cancel ? "CloseButton" : "SecondaryButton", whileDialogOpen: async () =>
            {
                await receiver.ActivateWindowMoveAsync(token).WaitAsync(TimeSpan.FromSeconds(15));
                Check(receiverCore.GetTabCount() == 1 && receiverCore.GetSelectedTab().ReadyEditor.GetText() == text &&
                    !receiver.TestRoutingReady && !bootstrap.IsRoutingReady && PendingWindowMove.Exists(family, token.TransferId.ToString()) &&
                    !string.Equals(ApplicationSettingsStore.Read(SettingsKey.ActiveInstanceIdStr) as string, token.TransferId.ToString(), StringComparison.Ordinal),
                    "Finishing an admitted receipt during close must keep the routing fence and must not publish the closing receiver as last active.");
            });
            Check(await close == !cancel, "The receiving window must retain the user's real Cancel or Discard decision.");
            if (cancel)
            {
                await UntilAsync(() => receiver.TestStartupComplete, "Cancel must let receiving startup finish after publication.");
                Check(receiver.TestRoutingReady && bootstrap.IsRoutingReady && !PendingWindowMove.Exists(family, token.TransferId.ToString()) &&
                    receiver.IsEnabled && !receiverCore.IsClosing && receiverCore.GetSelectedReadyEditor()?.GetText() == text,
                    "Cancel must promote the usable receiver exactly after startup resumes with its imported draft.");
                if (Window.Current.CoreWindow.ActivationMode == Windows.UI.Core.CoreWindowActivationMode.ActivatedInForeground)
                    Check(string.Equals(ApplicationSettingsStore.Read(SettingsKey.ActiveInstanceIdStr) as string, token.TransferId.ToString(), StringComparison.Ordinal),
                        "A foreground receiver may become the active routing hint after Cancel has restored editing.");
            }
            else
            {
                await receiver.TestDisposeWindowAsync();
                Check(!receiver.TestRoutingReady && !bootstrap.IsRoutingReady && PendingWindowMove.Exists(family, token.TransferId.ToString()) &&
                    !string.Equals(ApplicationSettingsStore.Read(SettingsKey.ActiveInstanceIdStr) as string, token.TransferId.ToString(), StringComparison.Ordinal),
                    "Approved close and workspace disposal must retain the pending fence through the receiver's remaining process lifetime.");
            }
            releaseLaunch.TrySetResult();
            Check(await moving.WaitAsync(TimeSpan.FromSeconds(5)) == cancel && source.Core.ContainsTab(original) != cancel,
                "A usable receipt completes its move; a closed receiving document releases the source promptly without manual cancellation or the 90-second timeout.");
            if (!cancel)
                Check(!editor.IsMovingToWindow && editor.IsEnabled && editor.TestNativeCore.IsEnabled &&
                    !editor.TestNativeCore.TestFeatureNative.ReadOnly && editor.GetText() == text,
                    "A retired receiver promptly restores the exact source draft and its input guards.");
        }
        finally
        {
            releaseInstallation.TrySetResult();
            releaseLaunch.TrySetResult();
            if (close is { IsCompleted: false })
            {
                await UntilAsync(() => DialogManager.ActiveDialog != null || close.IsCompleted,
                    "The receipt-close decision must settle before fixture disposal.");
                DialogManager.ActiveDialog?.Hide();
            }
            if (close != null) await close.WaitAsync(TimeSpan.FromSeconds(20));
            editor.CancelWindowMove();
            if (moving != null) await moving.WaitAsync(TimeSpan.FromSeconds(20));
            if (receiverCore != null) receiverCore.WindowMoveReceiptPublished = null;
            if (receiver != null) await receiver.TestDisposeWindowAsync();
            // The isolated fixture now ends its simulated receiver process.
            bootstrap?.CompleteWindowMove();
            if (activeBefore == null) ApplicationSettingsStore.Remove(SettingsKey.ActiveInstanceIdStr);
            else ApplicationSettingsStore.Write(SettingsKey.ActiveInstanceIdStr, activeBefore);
        }
    }

    private static async Task VerifyReceiverResetBeforeAcknowledgementAsync()
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var tab = source.Core.GetSelectedTab();
        var editor = (TextEditor)tab.ReadyEditor;
        editor.TypeText("receipt retired by reset 日本語😀");
        source.Core.OpenTextEditor(await source.Core.CreateNewTextEditorAsync("remaining reset source"));
        FeatureTestHost receiver = null;
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TestLauncher.DataLaunch = async (_, _, data) =>
        {
            var token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            receiver = await FeatureTestHost.CreateAsync(token);
            receiver.Page.TestController.IsBackupEnabled = false;
            // Exercise the target's real epoch reset without broadcasting a
            // preference to the simulated source process in this same harness.
            await receiver.Page.TestController.ClearSessionDataAsync();
            Check(!await TransferRecoveryStore.HasReceiptAsync(token), "Reset retires the receipt's target authority before source acknowledgement.");
            retired.TrySetResult();
            return true;
        };
        try
        {
            var moving = source.Core.MoveTabToNewWindowAsync(tab);
            await retired.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Check(!await moving.WaitAsync(TimeSpan.FromSeconds(5)) &&
                source.Core.ContainsTab(tab) && !editor.IsMovingToWindow && editor.IsEnabled &&
                !editor.TestNativeCore.TestFeatureNative.ReadOnly && editor.GetText() == "receipt retired by reset 日本語😀",
                "A reset target receipt promptly releases the unchanged editable source without polling until the move timeout.");
        }
        finally { if (receiver != null) await receiver.DisposeAsync(); }
    }

    private static async Task VerifySourceCloseVetoAfterMoveAsync(
        Func<FeatureTestHost, ValueTask> disposeReceiver = null,
        Func<NotepadsMainPage, Task> disposeSource = null)
    {
        var snapshotState = SnapshotSettingState.Capture();
        var exitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;
        var previousExit = NotepadsMainPage.TestApplicationExit;
        var owner = Guid.NewGuid();
        var faults = new MoveCloseCheckpointFailure();
        FeatureTestHost receiver = null;
        NotepadsMainPage page = null;
        var releaseLaunch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> moving = null;
        Exception primaryFailure = null;
        Exception cleanupFailure = null;
        async Task RunCleanupAsync(Func<Task> step)
        {
            try { await step(); }
            catch (Exception error) { cleanupFailure = CombineFailure(cleanupFailure, error); }
        }
        try
        {
            try
            {
                var exited = false;
                var registry = new SessionRegistry();
                var sessions = new SessionService(new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary },
                    SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner },
                    new RecoveryRecordStore(RecoveryRootStore.CreateStore().Paths.RootPath, faults));
                var context = new WindowContext("Move-close veto tests", owner, true, owner, Window.Current.Dispatcher,
                    sessions, registry.Register, () => { });
                var frame = new Frame();
                Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, null)), "The source close-veto page navigates.");
                page = (NotepadsMainPage)frame.Content;
                var core = (NotepadsCore)page.TestCore;
                var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ApplicationPreferences.ExitWhenLastTabClosed = false;
                NotepadsMainPage.TestApplicationExit = () => exited = true;
                Window.Current.Content = frame;
                Window.Current.Activate();
                await UntilAsync(() => page.TestStartupComplete, "The source close-veto workspace starts.");
                await page.TestSnapshotSettingAsync(true);
                var original = core.GetSelectedTab();
                original.ReadyEditor.TypeText("sole moved draft العربية😀");
                TestLauncher.DataLaunch = async (_, _, data) =>
                {
                    var token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
                    receiver = await FeatureTestHost.CreateAsync(token);
                    received.TrySetResult();
                    return await releaseLaunch.Task;
                };
                moving = core.MoveTabToNewWindowAsync(original);
                await received.Task.WaitAsync(TimeSpan.FromSeconds(20));
                faults.Enabled = true;
                Check(!await page.TestCloseWindowAsync().WaitAsync(TimeSpan.FromSeconds(15)),
                    "A failed terminal checkpoint vetoes closing after the committed move removes its sole source tab.");
                releaseLaunch.TrySetResult(true);
                Check(await moving.WaitAsync(TimeSpan.FromSeconds(5)) && !core.ContainsTab(original) &&
                    core.GetTabCount() == 1 && core.GetSelectedReadyEditor() != null && page.IsEnabled &&
                    !page.TestLastTabMoved && !exited,
                    "A vetoed source close creates a usable fallback and clears the completed move's last-tab intent.");
                faults.Enabled = false;
                DialogManager.ActiveDialog?.Hide();
                await UntilAsync(() => DialogManager.ActiveDialog == null, "The expected checkpoint-failure notice unwinds.");
                var fallback = core.GetSelectedTab();
                fallback.ReadyEditor.TypeText("later local draft");
                var closeTab = page.TestCloseTabAsync(fallback);
                await ChooseDialogAsync(closeTab, "SecondaryButton");
                await UntilAsync(() => !page.TestLastTabCloseInProgress && core.GetTabCount() == 1,
                    "Closing a later local draft creates its normal replacement.");
                Check(!exited && !page.TestViewClosed && core.GetSelectedReadyEditor() != null,
                    "The earlier sole-tab move cannot make a later local tab close exit against the configured policy.");
            }
            catch (Exception error)
            {
                primaryFailure = error;
                throw;
            }
            finally
            {
                faults.Enabled = false;
                releaseLaunch.TrySetResult(true);
                DialogManager.ActiveDialog?.Hide();
                await RunCleanupAsync(async () => { if (moving != null) await moving.WaitAsync(TimeSpan.FromSeconds(20)); });
                var receiverPage = receiver?.Page;
                await RunCleanupAsync(() => DrainSnapshotWorkerAsync(receiverPage));
                await RunCleanupAsync(() => DrainSnapshotWorkerAsync(page));
                await RunCleanupAsync(async () =>
                {
                    if (receiver != null)
                        await (disposeReceiver != null ? disposeReceiver(receiver) : receiver.DisposeAsync());
                });
                await RunCleanupAsync(async () =>
                {
                    if (page != null)
                        await (disposeSource != null ? disposeSource(page) : page.TestDisposeWindowAsync());
                });
                Window.Current.Content = null;
                await RunCleanupAsync(() => DrainSnapshotWorkerAsync(receiverPage));
                await RunCleanupAsync(() => DrainSnapshotWorkerAsync(page));
                await RunCleanupAsync(DrainUiDispatcherAsync);
                TestLauncher.Reset();
                NotepadsMainPage.TestApplicationExit = previousExit;
                ApplicationPreferences.ExitWhenLastTabClosed = exitWhenClosed;
                await RunCleanupAsync(() => NotepadsEditorTests.SessionTestProtocol.CleanupAsync(owner));
                if (primaryFailure == null && cleanupFailure != null)
                    ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
        finally
        {
            snapshotState.Restore();
        }
    }

    private sealed class MoveCloseCheckpointFailure : IRecoveryStorageFaults
    {
        internal bool Enabled;
        public void OnStep(RecoveryStorageStep step, RecoveryAddress address, string copy)
        {
            if (Enabled && step == RecoveryStorageStep.BeforeRename && address.Area.Kind == RecoveryAreaKind.Checkpoints)
                throw new IOException("Injected terminal checkpoint failure after source move acknowledgement.");
        }
    }

    private static async Task VerifyMoveAsync(bool rtl, bool diff = false)
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var original = source.Core.GetSelectedTab();
        var editor = (TextEditor)original.ReadyEditor;
        await UntilAsync(() => editor.IsLoaded && editor.TestNativeCore.IsLoaded,
            "The draft must finish its initial empty .LOG check before typing a header.");
        editor.TypeText(".LOG\rabc אבג 中文\rtail");
        editor.SetIndentationOverride(8);
        var native = editor.TestNativeCore.TestFeatureNative;
        native.EmptyUndoBuffer();
        native.BeginUndoAction(); native.InsertText(5, "X"); native.EndUndoAction();
        native.BeginUndoAction(); native.InsertText(6, "Y"); native.EndUndoAction();
        native.Undo();
        native.SetSelection(8, 6); native.AddSelection(3, 1); native.MainSelection = 1;
        editor.TestNativeCore.RightToLeftReadingOrder = rtl;
        editor.TestNativeCore.TextWrapping = TextWrapping.NoWrap;
        editor.TestNativeCore.SetFontZoomFactor(150);
        var fontSize = editor.TestNativeCore.FontSize;
        if (diff)
        {
            await editor.OpenSideBySideDiffViewerAsync();
            Check(editor.Mode == TextEditorMode.DiffPreview, "The source diff preview was prepared.");
        }
        var expected = editor.GetText();
        var title = editor.DisplayTitle;
        var other = await source.Core.CreateNewTextEditorAsync("other");
        source.Core.OpenTextEditor(other);
        Check(native.Selections == 2 && native.MainSelection == 1 && native.GetSelectionNCaret(0) == 8 &&
            native.GetSelectionNAnchor(0) == 6 && native.GetSelectionNCaret(1) == 3 && native.GetSelectionNAnchor(1) == 1,
            $"Source selections before moving (diff={diff}, rtl={rtl}): {DescribeSelections(native)}");
        Check(source.Core.GetSelectedReadyEditor() == other, "The move fixture targets a background tab.");
        var menu = (TabContextFlyout)source.Page.TestContainer(original).ContextFlyout;
        menu.TestFeatureRefresh();
        Check(source.Core.CanMoveTabToNewWindow(original) && menu.TestFeatureCommand("MoveToNewWindow").IsEnabled,
            "The context menu admits a ready background tab.");

        FeatureTestHost receiver = null;
        TransferToken token = null;
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TestLauncher.DataLaunch = async (_, _, data) =>
        {
            token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            launched.TrySetResult();
            await release.Task;
            receiver = await FeatureTestHost.CreateAsync(token);
            return true;
        };
        try
        {
            var moving = source.Core.MoveTabToNewWindowAsync(original);
            try
            {
                await launched.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var editorMenu = (TextEditorContextFlyout)editor.GetContextFlyout();
                editorMenu.TestFeatureRefresh();
                Check(!editorMenu.Copy.IsEnabled && !editorMenu.SelectAll.IsEnabled,
                    "A captured window move disables Copy and Select All in the actual editor menu.");
                TestClipboard.Reset();
                var clipboardSentinel = new Windows.ApplicationModel.DataTransfer.DataPackage();
                clipboardSentinel.SetText("window move Copy sentinel");
                TestClipboard.SetContent(clipboardSentinel);
                var moveSelectionRevision = native.SelectionRevision;
                editor.CopyTextToWindowsClipboard(null);
                editor.TestNativeCore.SelectAll();
                Check(native.SelectionRevision == moveSelectionRevision && editor.TestNativeCore.IsWindowMoveStateUnchanged &&
                    await TestClipboard.GetContent().GetTextAsync() == "window move Copy sentinel" &&
                    TestClipboard.LastOptions == null && TestClipboard.FlushCount == 0,
                    "Rejected Copy/Select All preserve the real captured transfer's selection revision and clipboard.");
                TestClipboard.Reset();
                Check(!source.Core.CanMoveTabToNewWindow(original) && !await source.Core.MoveTabToNewWindowAsync(original),
                    "The reserved tab refuses duplicate moves before launch completes.");
                editor.TypeText("must not insert");
                if (diff) { editor.CloseSideBySideDiffViewer(); await editor.ToggleDiffPreviewAsync(); }
                Check(!diff || editor.Mode == TextEditorMode.DiffPreview, "A reserved diff cannot be closed or toggled.");
                Check(editor.GetText() == expected && !editor.TestInputGate.IsEnabled && !editor.IsEditorEnabled() &&
                    !editor.TestNativeCore.TestInputGate.IsEnabled && native.ReadOnly,
                    "The source remains protected while its target is being prepared.");
            }
            finally { release.TrySetResult(); }
            Check(await moving.WaitAsync(TimeSpan.FromSeconds(40)), "A durable receiver receipt commits the source move.");
            Check(!source.Core.ContainsTab(original) && source.Core.GetSelectedReadyEditor() == other && source.Core.GetTabCount() == 1,
                "Moving a background tab preserves the other tab and its selection.");
            Check(receiver.Core.GetTabCount() == 1, "Dedicated startup opens only the moved document.");
            var received = (TextEditor)receiver.Core.GetSelectedReadyEditor();
            Check(received.IndentationOverride == 8 && received.EffectiveIndentation == 8,
                "The document's explicit indentation policy survives the window transfer.");
            Check(received.Mode == (diff ? TextEditorMode.DiffPreview : TextEditorMode.Editing),
                "The requested view mode is restored before the source is removed.");
            Check(received.GetText() == expected && received.DisplayTitle == title && received.IsModified,
                "The receiver retains draft text/title/dirty status without appending another .LOG timestamp.");
            await UntilAsync(() => received.IsLoaded && receiver.Core.GetTab(received).HasBeenPresented,
                "The actual moved target completes visual presentation before its input is cycled.");
            using var enablement = new EditorEnablementEvents(received);
            await enablement.SetOwnerEnabledAsync(receiver.Page, false,
                "The moved target receives actual outer and inherited core disable callbacks.");
            await enablement.SetOwnerEnabledAsync(receiver.Page, true,
                "The moved target receives actual outer and inherited core enable callbacks.");
            enablement.Assert(received.GetText() == expected,
                "Re-enabling the actual moved .LOG target does not consume another attachment skip or append a timestamp.");
            var receivedTab = receiver.Core.GetTab(received);
            var logNeighbor = await receiver.Core.CreateNewTextEditorAsync("moved LOG tab-switch neighbor");
            var unloaded = enablement.AfterUnloaded();
            receiver.Core.OpenTextEditor(logNeighbor);
            await enablement.WaitAsync(unloaded, "The moved target actually unloads on tab switch.");
            var reloaded = enablement.AfterLoaded();
            receiver.Core.SwitchTo(receivedTab);
            await enablement.WaitAsync(() => reloaded() && receivedTab.HasBeenPresented, "The moved target actually reloads on tab return.");
            enablement.Assert(received.GetText() == expected, "A moved ordinary-to-LOG document cannot append a timestamp on later tab Loaded events.");
            receiver.Core.DeleteTab(receiver.Core.GetTab(logNeighbor));
            Check(received.TestNativeCore.RightToLeftReadingOrder == rtl && received.TestNativeCore.TextWrapping == TextWrapping.NoWrap &&
                received.TestNativeCore.GetFontZoomFactor() == 150 && received.TestNativeCore.FontSize == fontSize,
                "Document direction, wrapping and zoom survive the move.");
            var movedNative = received.TestNativeCore.TestFeatureNative;
            Check(movedNative.Selections == 2 && movedNative.MainSelection == 1 && movedNative.GetSelectionNCaret(0) == 8 &&
                movedNative.GetSelectionNAnchor(0) == 6 && movedNative.GetSelectionNCaret(1) == 3 && movedNative.GetSelectionNAnchor(1) == 1,
                $"Both directed selections and the main selection survive target attachment (diff={diff}, rtl={rtl}): {DescribeSelections(movedNative)}");
            await receiver.Page.ActivateWindowMoveAsync(token);
            Check(receiver.Core.GetTabCount() == 1 && received.GetText() == expected, "Duplicate activation observes the original import task.");
            if (diff) received.CloseSideBySideDiffViewer();
            movedNative.Redo(); Check(received.GetText() == ".LOG\rXYabc אבג 中文\rtail", "The moved redo tail remains available.");
            movedNative.Undo(); movedNative.Undo();
            Check(received.GetText() == ".LOG\rabc אבג 中文\rtail", "Both moved undo groups restore their original text.");
        }
        finally { if (receiver != null) await receiver.DisposeAsync(); }
    }

    private static async Task VerifyFileMoveAsync(
        string closeButton = null,
        Func<FeatureTestHost, ValueTask> disposeReceiver = null,
        Func<FeatureTestHost, ValueTask> disposeSource = null)
    {
        var snapshotState = SnapshotSettingState.Capture();
        FeatureTestHost source = null;
        FeatureTestHost receiver = null;
        Exception primaryFailure = null;
        Exception cleanupFailure = null;
        async Task RunCleanupAsync(Func<Task> step)
        {
            try { await step(); }
            catch (Exception error) { cleanupFailure = CombineFailure(cleanupFailure, error); }
        }
        try
        {
            try
            {
                source = await FeatureTestHost.CreateAsync();
                const string saved = "saved 中文\r\nline";
                var encoding = new UTF8Encoding(true);
                var editor = await NotepadsWorkspaceTests.DocumentFeatureAssertions.OpenAsync(source, "move-file.txt",
                    encoding.GetPreamble().Concat(encoding.GetBytes(saved)).ToArray());
                var file = editor.EditingFile;
                editor.TestNativeCore.TestFeatureNative.SetEmptySelection(editor.TestNativeCore.TestFeatureNative.Length);
                editor.TypeText("\r\n    changed");
                var beforeConversion = editor.GetText();
                editor.SetIndentationOverride(4);
                await editor.ConvertIndentationAsync(true);
                var expected = editor.GetText();
                var original = source.Core.GetSelectedTab();
                var remaining = await source.Core.CreateNewTextEditorAsync("remaining source tab");
                remaining.TypeText("Keep the source window alive; last-tab process exit is tested by the broker suite.");
                source.Core.OpenTextEditor(remaining);
                Guid targetOwner = default;
                var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                TestLauncher.DataLaunch = async (_, _, data) =>
                {
                    var token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
                    targetOwner = token.TransferId;
                    if (closeButton != null)
                    {
                        ApplicationSettingsStore.Write(SettingsKey.EditorEnableSessionBackupAndRestoreBool, true);
                        ApplicationPreferences.RefreshSessionSnapshotSetting();
                    }
                    receiver = await FeatureTestHost.CreateAsync(token);
                    launched.TrySetResult();
                    return true;
                };
                var menu = (TabContextFlyout)source.Page.TestContainer(original).ContextFlyout;
                menu.TestFeatureRefresh();
                var item = menu.TestFeatureCommand("MoveToNewWindow");
                var peer = new MenuFlyoutItemAutomationPeer(item);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
                await launched.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await UntilAsync(() => !source.Core.ContainsTab(original), "The actual menu command did not remove the acknowledged source tab.");
                var received = (TextEditor)receiver.Core.GetSelectedReadyEditor();
                Check(received.EditingFile.IsEqual(file) && received.GetText() == expected && received.IsModified,
                    "A dirty saved file retains its exact file association and dirty contents.");
                received.TestNativeCore.TestFeatureNative.Undo();
                Check(received.GetText() == beforeConversion && received.IndentationOverride == 4,
                    "A moved indentation conversion undoes its text and mode together.");
                received.TestNativeCore.TestFeatureNative.Undo();
                Check(received.GetText() == saved.Replace("\r\n", "\r") && !received.IsModified,
                    "Undo reaches the transferred saved baseline/save point.");
                received.TestNativeCore.TestFeatureNative.Redo();
                received.TestNativeCore.TestFeatureNative.Redo();
                Check(received.GetText() == expected && received.IndentationOverride == -1,
                    "A moved indentation conversion redoes its text and mode together.");
                if (closeButton != null)
                {
                    // The receiving process starts with snapshots enabled, but skips session restoration.
                    // Its first discovery must not archive/close the just-received live document.
                    Check(await receiver.Page.TestController.SaveSessionAsync(), "The first snapshot of a moved document succeeds.");
                    Check(await receiver.Page.TestController.SaveSessionAsync(), "Repeated snapshots preserve the moved document's recovery authority.");
                    var cancel = receiver.Page.TestCloseWindowAsync();
                    await ChooseDialogAsync(cancel, "CloseButton");
                    Check(!await cancel && receiver.Page.IsEnabled && !receiver.Core.IsClosing &&
                        receiver.Page.TestController.IsBackupEnabled && received.IsModified && received.GetText() == expected,
                        "Cancel preserves a secondary window, its unsaved document and snapshot protection.");
                    var close = receiver.Page.TestCloseWindowAsync();
                    await ChooseDialogAsync(close, closeButton);
                    Check(await close && !receiver.Page.TestController.IsBackupEnabled,
                        "Save or discard approves secondary window closure and stops further backup while shutdown drains.");
                    using (await SessionRecoveryTransaction.EnterAsync())
                    {
                        var authority = await SessionRecoveryCatalog.ReadScopeAsync(targetOwner);
                        Check(SessionRecoveryAuthority.IsClosed(authority.Stamp, received.Id,
                            authority.Decisions.Select(read => read.Record)), "Explicit secondary closure retires the recovery row so it cannot reappear on restart.");
                    }
                    var written = closeButton == "PrimaryButton" ? expected.Replace("\r", "\r\n") : saved;
                    await NotepadsWorkspaceTests.DocumentFeatureAssertions.BytesAsync(file,
                        encoding.GetPreamble().Concat(encoding.GetBytes(written)).ToArray(), "Secondary Save writes edits; Don't Save leaves the original file unchanged.");
                    return;
                }
                Check(await receiver.Page.TestSaveDocumentAsync(received) && !received.IsModified,
                    "The receiver can save through its transferred file grant.");
                await NotepadsWorkspaceTests.DocumentFeatureAssertions.BytesAsync(file,
                    encoding.GetPreamble().Concat(encoding.GetBytes(expected.Replace("\r", "\r\n"))).ToArray(),
                    "Save retains UTF-8 BOM and CRLF policy on the same file.");
            }
            catch (Exception error)
            {
                primaryFailure = error;
                throw;
            }
            finally
            {
                var receiverPage = receiver?.Page;
                var sourcePage = source?.Page;
                await RunCleanupAsync(() => DrainSnapshotWorkerAsync(receiverPage));
                await RunCleanupAsync(() => DrainSnapshotWorkerAsync(sourcePage));
                await RunCleanupAsync(async () =>
                {
                    if (receiver != null)
                        await (disposeReceiver != null ? disposeReceiver(receiver) : receiver.DisposeAsync());
                });
                await RunCleanupAsync(async () =>
                {
                    if (source != null)
                        await (disposeSource != null ? disposeSource(source) : source.DisposeAsync());
                });
                await RunCleanupAsync(() => DrainSnapshotWorkerAsync(receiverPage));
                await RunCleanupAsync(() => DrainSnapshotWorkerAsync(sourcePage));
                await RunCleanupAsync(DrainUiDispatcherAsync);
                TestLauncher.Reset();
                if (primaryFailure == null && cleanupFailure != null)
                    ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
        finally
        {
            snapshotState.Restore();
        }
    }

    private static string DescribeSelections(WinUIEditor.Editor native) => $"main={native.MainSelection}; " +
        string.Join(", ", Enumerable.Range(0, checked((int)native.Selections))
            .Select(index => $"{native.GetSelectionNCaret(index)}/{native.GetSelectionNAnchor(index)}"));

    private static async Task VerifyPreferredColumnAsync()
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var tab = source.Core.GetSelectedTab();
        var editor = (TextEditor)tab.ReadyEditor;
        await UntilAsync(() => editor.TestNativeCore.IsLoaded, "The source must have its real display scale.");
        editor.TestNativeCore.TextWrapping = TextWrapping.NoWrap;
        editor.TypeText(new string('a', 60) + "\rx\r" + new string('a', 60));
        var native = editor.TestNativeCore.TestFeatureNative;
        native.SetEmptySelection(30);
        native.ChooseCaretX(); native.LineDown();
        Check(native.CurrentPos == 62, "The short line clamps the caret while retaining column 30.");
        var other = await source.Core.CreateNewTextEditorAsync("remaining");
        source.Core.OpenTextEditor(other);
        FeatureTestHost receiver = null;
        TestLauncher.DataLaunch = async (_, _, data) =>
        {
            var token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            receiver = await FeatureTestHost.CreateAsync(token);
            return true;
        };
        try
        {
            Check(await source.Core.MoveTabToNewWindowAsync(tab), "The preferred-column fixture moves successfully.");
            var received = (TextEditor)receiver.Core.GetSelectedReadyEditor();
            await UntilAsync(() => received.TestNativeCore.IsLoaded, "The target must attach at its real display scale.");
            var target = received.TestNativeCore.TestFeatureNative;
            target.LineDown();
            Check(target.CurrentPos == 93, $"First Down after attachment restores column 30, not its 96-DPI projection: {target.CurrentPos}.");
        }
        finally { if (receiver != null) await receiver.DisposeAsync(); }
    }

    private static async Task VerifyRectangleAsync(bool rtl)
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var tab = source.Core.GetSelectedTab();
        var editor = (TextEditor)tab.ReadyEditor;
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        await UntilAsync(() => core.IsLoaded, "The rectangle source is attached.");
        await NotepadsEditorTests.EditorTestLayout.AfterPaintAsync(native, () =>
        {
            core.Width = 220;
            core.TextWrapping = TextWrapping.Wrap;
            core.RightToLeftReadingOrder = rtl;
            editor.TypeText(new string(rtl ? 'א' : 'a', 128));
            core.UpdateLayout();
        });
        var bytesPerCharacter = rtl ? 2 : 1;
        var secondRow = Enumerable.Range(1, 127).Select(i => (long)i * bytesPerCharacter)
            .First(p => native.PointYFromPosition(p) > native.PointYFromPosition(0));
        native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
        native.RectangularSelectionAnchor = bytesPerCharacter;
        native.RectangularSelectionCaret = secondRow + 2 * bytesPerCharacter;
        var expected = SelectionRanges(native);
        var main = native.MainSelection;
        Check(expected.Length == 2 && expected.All(r => r.Caret != r.Anchor), "Two wrapped rows have nonempty rectangular selections.");
        var other = await source.Core.CreateNewTextEditorAsync("remaining");
        source.Core.OpenTextEditor(other);
        FeatureTestHost receiver = null;
        TestLauncher.DataLaunch = async (_, _, data) =>
        {
            var token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            receiver = await FeatureTestHost.CreateAsync(token);
            return true;
        };
        try
        {
            Check(await source.Core.MoveTabToNewWindowAsync(tab), "The wrapped rectangle moves successfully.");
            var received = (TextEditor)receiver.Core.GetSelectedReadyEditor();
            await UntilAsync(() => received.TestNativeCore.IsLoaded && received.TestNativeCore.ActualWidth > 220,
                "The receiving editor is attached in a wider viewport.");
            var target = received.TestNativeCore.TestFeatureNative;
            // Resolve the actual target layout before inspecting selections; checking
            // only the detached import would miss style-refresh reprojection.
            _ = target.PointYFromPosition(target.Length);
            Check(target.SelectionMode == WinUIEditor.SelectionMode.Rectangle && target.MainSelection == main &&
                SelectionRanges(target).SequenceEqual(expected),
                $"First target layout preserves every selected byte and virtual column (rtl={rtl}): {DescribeSelections(target)}.");
            var originalText = received.GetText();
            var deleted = originalText;
            foreach (var range in expected.OrderByDescending(r => Math.Min(r.Caret, r.Anchor)))
                deleted = deleted.Remove(checked((int)Math.Min(range.Caret, range.Anchor) / bytesPerCharacter),
                    checked((int)Math.Abs(range.Caret - range.Anchor) / bytesPerCharacter));
            target.Clear();
            Check(received.GetText() == deleted, "Deleting after reflow removes exactly the originally selected characters.");
            target.Undo();
            Check(received.GetText() == originalText, "One undo restores the moved rectangular deletion.");
            target.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            target.RectangularSelectionAnchor = bytesPerCharacter;
            target.RectangularSelectionCaret = 2 * bytesPerCharacter;
            Check(target.Selections == 1 && target.GetSelectionNStart(0) == bytesPerCharacter &&
                target.GetSelectionNEnd(0) == 2 * bytesPerCharacter,
                "An explicit new rectangle still projects its corners against the current layout.");
        }
        finally { if (receiver != null) await receiver.DisposeAsync(); }
    }

    private static (long Caret, long Anchor, long CaretSpace, long AnchorSpace)[] SelectionRanges(WinUIEditor.Editor native) =>
        Enumerable.Range(0, checked((int)native.Selections)).Select(i => (native.GetSelectionNCaret(i), native.GetSelectionNAnchor(i),
            native.GetSelectionNCaretVirtualSpace(i), native.GetSelectionNAnchorVirtualSpace(i))).ToArray();

    private static async Task VerifySnapshotSettingOwnershipAsync(SnapshotSettingState phaseBaseline)
    {
        try
        {
            // 1. Seeded false + known nonempty revision across source-close-veto followed by a fresh move.
            var falseRevision = Guid.NewGuid();
            var falseSeed = SnapshotSettingState.Seed(false, falseRevision);
            Check(falseSeed.HasEnabled && falseSeed.EnabledValue is false && falseSeed.HasRevision &&
                Equals(falseSeed.RevisionValue, falseRevision.ToString("N")) &&
                falseSeed.Cached == new SessionSnapshotSetting(false, falseRevision),
                "Snapshot ownership control seeds false with a known nonempty revision.");
            await VerifySourceCloseVetoAfterMoveAsync();
            Check(SnapshotSettingState.Capture().Matches(falseSeed) && !ApplicationPreferences.PeekSessionSnapshotEnabled(),
                "Source close-veto restores false, the exact known revision, and cached intent before a fresh move starts.");
            await VerifyMoveAsync(false);
            Check(SnapshotSettingState.Capture().Matches(falseSeed),
                "A fresh move following source close-veto preserves the restored false/revision baseline.");

            // 2. Seeded true + known nonempty revision.
            var trueRevision = Guid.NewGuid();
            var trueSeed = SnapshotSettingState.Seed(true, trueRevision);
            Check(trueSeed.HasEnabled && trueSeed.EnabledValue is true && trueSeed.HasRevision &&
                Equals(trueSeed.RevisionValue, trueRevision.ToString("N")) &&
                trueSeed.Cached == new SessionSnapshotSetting(true, trueRevision),
                "Snapshot ownership control seeds true with a known nonempty revision.");
            await VerifySourceCloseVetoAfterMoveAsync();
            Check(SnapshotSettingState.Capture().Matches(trueSeed),
                "Source close-veto restores true and its exact incoming revision without leaking its newly generated revision.");

            // 3. Absent raw keys (both Boolean and revision absent).
            var absentSeed = SnapshotSettingState.Seed(null, null);
            Check(!absentSeed.HasEnabled && !absentSeed.HasRevision &&
                absentSeed.Cached == new SessionSnapshotSetting(true, Guid.Empty),
                "Snapshot ownership control seeds absent raw Boolean and revision keys.");
            await VerifySourceCloseVetoAfterMoveAsync();
            Check(SnapshotSettingState.Capture().Matches(absentSeed),
                "Source close-veto restores absent raw Boolean and revision keys and the default cached intent.");
            await VerifyFileMoveAsync("SecondaryButton");
            Check(SnapshotSettingState.Capture().Matches(absentSeed),
                "Sibling secondary-close file move restores absent raw Boolean and revision keys instead of writing a present Boolean.");

            // 4. Injected receiver and source disposal failures retain FAIL while outer finally restores snapshot state.
            var faultRevision = Guid.NewGuid();
            var faultSeed = SnapshotSettingState.Seed(false, faultRevision);
            var originalExit = NotepadsMainPage.TestApplicationExit;
            var originalExitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;

            var closeVetoReceiverFailure = new InvalidOperationException("Injected source-close-veto receiver disposal failure.");
            var observedFailure = false;
            try
            {
                await VerifySourceCloseVetoAfterMoveAsync(disposeReceiver: async host =>
                {
                    await host.DisposeAsync();
                    throw closeVetoReceiverFailure;
                });
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, closeVetoReceiverFailure))
            {
                observedFailure = true;
            }
            Check(observedFailure && SnapshotSettingState.Capture().Matches(faultSeed) &&
                NotepadsMainPage.TestApplicationExit == originalExit &&
                ApplicationPreferences.ExitWhenLastTabClosed == originalExitWhenClosed,
                "Receiver disposal failure in source close-veto retains FAIL while outer finally restores snapshot state and exit policy.");

            var closeVetoSourceFailure = new InvalidOperationException("Injected source-close-veto source disposal failure.");
            observedFailure = false;
            try
            {
                await VerifySourceCloseVetoAfterMoveAsync(disposeSource: async page =>
                {
                    await page.TestDisposeWindowAsync();
                    throw closeVetoSourceFailure;
                });
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, closeVetoSourceFailure))
            {
                observedFailure = true;
            }
            Check(observedFailure && SnapshotSettingState.Capture().Matches(faultSeed) &&
                NotepadsMainPage.TestApplicationExit == originalExit &&
                ApplicationPreferences.ExitWhenLastTabClosed == originalExitWhenClosed,
                "Source disposal failure in source close-veto retains FAIL while outer finally restores snapshot state and exit policy.");

            var fileMoveReceiverFailure = new InvalidOperationException("Injected file-move receiver disposal failure.");
            observedFailure = false;
            try
            {
                await VerifyFileMoveAsync("SecondaryButton", disposeReceiver: async host =>
                {
                    await host.DisposeAsync();
                    throw fileMoveReceiverFailure;
                });
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, fileMoveReceiverFailure))
            {
                observedFailure = true;
            }
            Check(observedFailure && SnapshotSettingState.Capture().Matches(faultSeed),
                "Receiver disposal failure in file move retains FAIL while outer finally restores raw keys, revision, and cached intent.");

            var fileMoveSourceFailure = new InvalidOperationException("Injected file-move source disposal failure.");
            observedFailure = false;
            try
            {
                await VerifyFileMoveAsync("SecondaryButton", disposeSource: async host =>
                {
                    await host.DisposeAsync();
                    throw fileMoveSourceFailure;
                });
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, fileMoveSourceFailure))
            {
                observedFailure = true;
            }
            Check(observedFailure && SnapshotSettingState.Capture().Matches(faultSeed),
                "Source disposal failure in file move retains FAIL while outer finally restores raw keys, revision, and cached intent.");
        }
        finally
        {
            phaseBaseline.Restore();
        }
    }

    private static async Task DrainSnapshotWorkerAsync(NotepadsMainPage page)
    {
        if (page != null)
            await page.TestSnapshotSettingTask.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task DrainUiDispatcherAsync()
    {
        var dispatcher = Window.Current?.Dispatcher;
        if (dispatcher != null)
            await dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
    }

    private static Exception CombineFailure(Exception existing, Exception next) => existing == null ? next
        : existing is AggregateException aggregate
            ? new AggregateException(aggregate.InnerExceptions.Append(next))
            : new AggregateException(existing, next);

    private readonly record struct SnapshotSettingState(
        bool HasEnabled, object EnabledValue,
        bool HasRevision, object RevisionValue,
        SessionSnapshotSetting Cached)
    {
        internal static SnapshotSettingState Capture()
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            var hasEnabled = values.TryGetValue(SettingsKey.EditorEnableSessionBackupAndRestoreBool, out var enabled);
            var hasRevision = values.TryGetValue(SettingsKey.EditorSessionSnapshotRevisionStr, out var revision);
            return new(hasEnabled, enabled, hasRevision, revision, ApplicationPreferences.CurrentSessionSnapshotSetting);
        }

        internal static SnapshotSettingState Seed(bool? enabled, Guid? revision)
        {
            if (enabled.HasValue) ApplicationSettingsStore.Write(SettingsKey.EditorEnableSessionBackupAndRestoreBool, enabled.Value);
            else ApplicationSettingsStore.Remove(SettingsKey.EditorEnableSessionBackupAndRestoreBool);
            if (revision.HasValue) ApplicationSettingsStore.Write(SettingsKey.EditorSessionSnapshotRevisionStr, revision.Value.ToString("N"));
            else ApplicationSettingsStore.Remove(SettingsKey.EditorSessionSnapshotRevisionStr);
            ApplicationPreferences.RefreshSessionSnapshotSetting();
            return Capture();
        }

        internal void Restore()
        {
            if (HasEnabled) ApplicationSettingsStore.Write(SettingsKey.EditorEnableSessionBackupAndRestoreBool, EnabledValue);
            else ApplicationSettingsStore.Remove(SettingsKey.EditorEnableSessionBackupAndRestoreBool);
            if (HasRevision) ApplicationSettingsStore.Write(SettingsKey.EditorSessionSnapshotRevisionStr, RevisionValue);
            else ApplicationSettingsStore.Remove(SettingsKey.EditorSessionSnapshotRevisionStr);
            ApplicationPreferences.TestRestoreSessionSnapshotSetting(Cached);
        }

        internal bool Matches(SnapshotSettingState other) =>
            HasEnabled == other.HasEnabled && Equals(EnabledValue, other.EnabledValue) &&
            HasRevision == other.HasRevision && Equals(RevisionValue, other.RevisionValue) &&
            Cached == other.Cached;
    }
}
