// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Helpers;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;

namespace Notepads.Presentation.Controls.Dialog;

public static class DialogManager
{
    public static NotepadsDialog ActiveDialog;
    private static readonly DialogQueue<NotepadsDialog, ContentDialogResult?> Queue = new(new Adapter());

    public static Task<ContentDialogResult?> OpenDialogAsync(NotepadsDialog dialog, bool awaitPreviousDialog,
        CancellationToken cancellation = default) => Queue.OpenAsync(dialog, awaitPreviousDialog, cancellation);

    internal static Task DispatchCancellationAsync(Func<DispatchedHandler, Task<bool>> dispatch, Action action) =>
        DispatcherExtensions.DispatchAsync(dispatch, () => { action(); return Task.CompletedTask; });

    internal sealed class Adapter : IDialogQueueAdapter<NotepadsDialog, ContentDialogResult?>
    {
        public async Task<ContentDialogResult?> ShowAsync(NotepadsDialog dialog) => await dialog.ShowAsync();
        public void Hide(NotepadsDialog dialog) => dialog.Hide();
        public void MarkAborted(NotepadsDialog dialog) => dialog.IsAborted = true;
        public void ActiveChanged(NotepadsDialog dialog) => ActiveDialog = dialog;
        public Task DispatchAsync(NotepadsDialog dialog, Action action)
        {
            if (dialog.Dispatcher.HasThreadAccess)
            {
                action();
                return Task.CompletedTask;
            }
            return DispatchCancellationAsync(async callback =>
                await dialog.Dispatcher.TryRunAsync(CoreDispatcherPriority.Normal, callback), action);
        }

        public void ReportFailure(NotepadsDialog dialog, Exception error) =>
            AnalyticsService.TrackEvent("FailedToOpenDialog");
    }
}
