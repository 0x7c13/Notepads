// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;

namespace Notepads.Infrastructure.Threading;

internal static class WinRtAsyncExtensions
{
    private static Action<Exception> _cancellationFailureReporter;

    // Composition supplies diagnostics; the threading primitives stay independent
    // of the application's logging implementation.
    internal static Action<Exception> CancellationFailureReporter
    {
        get => Volatile.Read(ref _cancellationFailureReporter);
        set => Volatile.Write(ref _cancellationFailureReporter, value);
    }

    // AsTask(token) may cancel its task before the WinRT operation completes.
    // Owners of streams, document leases and admission gates must request
    // cancellation but await native completion before releasing those resources.
    internal static async Task AsCompletionTask(this IAsyncAction operation, CancellationToken cancellationToken)
    {
        var completion = operation.AsTask();
        using var registration = RegisterCancellation(operation, completion, cancellationToken);
        await completion.ConfigureAwait(false);
    }

    internal static async Task<T> AsCompletionTask<T>(this IAsyncOperation<T> operation,
        CancellationToken cancellationToken, bool resumeOnOwner = false)
    {
        var completion = operation.AsTask();
        using var registration = RegisterCancellation(operation, completion, cancellationToken);
        // An operation that publishes on its caller's UI thread can complete
        // there without bouncing to a pool thread and queuing back behind paint.
        return await completion.ConfigureAwait(resumeOnOwner);
    }

    internal static async Task AsCompletionTask<TProgress>(this IAsyncActionWithProgress<TProgress> operation,
        CancellationToken cancellationToken)
    {
        var completion = operation.AsTask();
        using var registration = RegisterCancellation(operation, completion, cancellationToken);
        await completion.ConfigureAwait(false);
    }

    internal static async Task<TResult> AsCompletionTask<TResult, TProgress>(
        this IAsyncOperationWithProgress<TResult, TProgress> operation, CancellationToken cancellationToken)
    {
        var completion = operation.AsTask();
        using var registration = RegisterCancellation(operation, completion, cancellationToken);
        return await completion.ConfigureAwait(false);
    }

    private static CancellationTokenRegistration RegisterCancellation(IAsyncInfo operation, Task completion,
        CancellationToken cancellationToken)
    {
        if (completion.IsCompleted || !cancellationToken.CanBeCanceled) return default;
        return cancellationToken.Register(static state =>
        {
            try { ((IAsyncInfo)state).Cancel(); }
            // Match the SDK's cancellation bridge: an unavailable native endpoint
            // cannot accept Cancel, but its completion still owns the resources.
            catch (COMException error) when (error.HResult is unchecked((int)0x80010108) or
                unchecked((int)0x800706BA) or unchecked((int)0x89020001)) { }
            // Already-canceled tokens invoke this inline, and timeouts invoke it
            // on a timer thread. Only native completion may end the wait.
            catch (Exception error)
            {
                try
                {
                    var reporter = CancellationFailureReporter;
                    if (reporter != null) reporter(error);
                    else System.Diagnostics.Debug.WriteLine(error);
                }
                catch (Exception)
                {
                    // Diagnostics must not make the cancellation callback release
                    // owners before the native operation actually completes.
                }
            }
        }, operation);
    }
}
