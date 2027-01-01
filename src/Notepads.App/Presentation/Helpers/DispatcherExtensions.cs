// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Windows.UI.Core;
using Windows.UI.Xaml;

namespace Notepads.Presentation.Helpers;

public static class DispatcherExtensions
{
    // System notifications may already be queued when a view is retired. Check
    // its owner again on the UI thread, including before touching its dispatcher.
    internal static Task UpdatePresentationAsync(this DependencyObject target, Func<bool> isCurrent, Action update) =>
        UpdatePresentationAsync(async callback => await target.Dispatcher.TryRunAsync(CoreDispatcherPriority.Normal, callback), isCurrent, update);

    internal static Task UpdatePresentationAsync(this CoreDispatcher dispatcher, Func<bool> isCurrent, Action update) =>
        UpdatePresentationAsync(async callback => await dispatcher.TryRunAsync(CoreDispatcherPriority.Normal, callback), isCurrent, update);

    internal static async Task UpdatePresentationAsync(Func<DispatchedHandler, Task<bool>> dispatch, Func<bool> isCurrent, Action update)
    {
        try
        {
            if (!isCurrent()) return;
            await dispatch(() =>
            {
                // The WinRT delegate is a separate exception boundary from the
                // scheduling operation; neither may escape an async-void event.
                try { if (isCurrent()) update(); }
                catch (Exception error) { LoggingService.LogException(error); }
            });
        }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    public static Task CallOnUIThreadAsync(this CoreDispatcher dispatcher, DispatchedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return dispatcher.CallOnUIThreadAsync(() => { handler(); return Task.CompletedTask; });
    }

    public static Task CallOnUIThreadAsync(this CoreDispatcher dispatcher, Func<Task> handler)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return DispatchAsync(async callback => await dispatcher.TryRunAsync(CoreDispatcherPriority.Normal, callback), handler);
    }

    // Keep callback completion separate from dispatcher admission: an admitted
    // async callback can still be running after TryRunAsync has completed, while
    // a closing dispatcher can complete without ever invoking the callback.
    internal static async Task DispatchAsync(Func<DispatchedHandler, Task<bool>> dispatch, Func<Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoked = 0;
        try
        {
            await dispatch(async () =>
            {
                Interlocked.Exchange(ref invoked, 1);
                // Nothing may escape the WinRT delegate, even before its first await.
                try { await handler(); completion.TrySetResult(null); }
                catch (Exception error) { completion.TrySetException(error); }
            });
            // Entry transfers completion to the async callback, even when
            // dispatcher teardown reports rejection after that entry.
            if (Volatile.Read(ref invoked) == 0)
                completion.TrySetException(new InvalidOperationException("The UI dispatcher did not execute the callback."));
        }
        catch (Exception error)
        {
            if (Volatile.Read(ref invoked) == 0) completion.TrySetException(error);
        }
        await completion.Task;
    }
}
