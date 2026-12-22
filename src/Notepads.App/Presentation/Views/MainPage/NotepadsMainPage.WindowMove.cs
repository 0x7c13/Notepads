// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Transfer;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Workspace;
using WorkspaceCore = Notepads.Presentation.Workspace.NotepadsCore;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage
{
    private Task _windowMoveTask;
    private bool _windowMoveReceiverRetired;
    internal static Func<Task> BeforeWindowMoveImport { get; set; }

    private static async Task CleanupInactiveWindowMovesAsync()
    {
        try { await WindowMoveStore.CleanupInactiveAsync(); }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    private static async Task RetireWindowMoveRequestAsync(TransferToken token)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await WindowMoveStore.FenceAsync(token, cleanup.Token); }
        catch (Exception error) { LoggingService.LogException(error); }
        try { await WindowMoveStore.TryCleanupAsync(token, cleanup.Token); }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    internal Task ActivateWindowMoveAsync(TransferToken token)
    {
        if (_context.WindowMove == null || !_context.WindowMove.Matches(token))
            throw new InvalidOperationException("The incoming tab belongs to another receiving window.");
        if (_windowMoveTask != null) return _windowMoveTask;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _windowMoveTask = completion.Task;
        _ = CompleteWindowMoveAsync(token.Clone(), completion);
        return _windowMoveTask;
    }

    private async Task CompleteWindowMoveAsync(TransferToken token, TaskCompletionSource completion)
    {
        try
        {
            await QueueActivationAsync(async () =>
            {
                try
                {
                    if (BeforeWindowMoveImport != null) await BeforeWindowMoveImport();
                    await ((WorkspaceCore)NotepadsCore).ReceiveWindowMoveAsync(token, _activationLifetime.Token);
                    CompleteWindowMoveRouting();
                }
                catch (Exception error)
                {
                    LoggingService.LogException(error);
                    var retire = !_viewClosed && !_isAppClosing && NotepadsCore.GetTabCount() == 0;
                    if (retire)
                    {
                        // Fence queued file/command activations before the first
                        // await. A retiring receiver cannot acquire new documents.
                        _isAppClosing = true;
                        NotepadsCore.IsClosing = true;
                        _windowMoveReceiverRetired = true;
                    }
                    // Wake the source promptly. Receipt publication and retirement
                    // share admission, so a receipt that already won remains valid.
                    await RetireWindowMoveRequestAsync(token);
                    if (_viewClosed) return;
                    // Only a dedicated, still-empty receiver may retire itself.
                    // Startup drains and exits after this queued activation settles.
                    if (retire && await ConsolidateWindowAsync())
                    {
                        return;
                    }
                    if (retire && !_viewClosed)
                    {
                        _windowMoveReceiverRetired = false;
                        _isAppClosing = false;
                        NotepadsCore.IsClosing = false;
                        // Startup must first create an editable fallback tab.
                        // Until then this failed receiver remains unavailable.
                    }
                    NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("Tab_NotificationMsg_MoveToNewWindowFailed"), 7000);
                }
            });
        }
        finally { completion.TrySetResult(); }
    }

    private void CompleteWindowMoveRouting()
    {
        // A committed receipt may finish installing after close has fenced the
        // receiver. Cancelled close lets startup retry once its editor is usable.
        if (_viewClosed || _isAppClosing) return;
        _context.CompleteWindowMove();
        // Import can finish after the user has switched to another window.
        if (_window.CoreWindow.ActivationMode == Windows.UI.Core.CoreWindowActivationMode.ActivatedInForeground)
            ApplicationSettingsStore.Write(SettingsKey.ActiveInstanceIdStr, _context.InstanceId.ToString());
    }
}
