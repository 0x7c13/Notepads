// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Notepads.Presentation.Controls.Dialog;

internal interface IDialogQueueAdapter<TDialog, TResult>
{
    Task<TResult> ShowAsync(TDialog dialog);
    void Hide(TDialog dialog);
    void MarkAborted(TDialog dialog);
    void ActiveChanged(TDialog dialog);
    Task DispatchAsync(TDialog dialog, Action action);
    void ReportFailure(TDialog dialog, Exception error);
}

// All queue state belongs to the presentation thread. Only this pump may call
// ShowAsync, and Hide never advances it until the active ShowAsync has unwound.
internal sealed partial class DialogQueue<TDialog, TResult>(IDialogQueueAdapter<TDialog, TResult> adapter)
    where TDialog : class
{
    private readonly Queue<Request> _normal = new();
    private Request _preempt;
    private Request _active;
    private bool _pumping;

    internal Task<TResult> OpenAsync(TDialog dialog, bool awaitPreviousDialog, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        if (cancellation.IsCancellationRequested)
        {
            adapter.MarkAborted(dialog);
            return Task.FromResult(default(TResult));
        }
        var request = new Request(dialog, cancellation);
        request.Cancellation = cancellation.Register(() => _ = CancelAsync(request));
        CancellationRegistered(dialog);
        if (request.Completed || cancellation.IsCancellationRequested)
        {
            CancelPending(request);
            request.Cancellation.Unregister();
            return request.Completion.Task;
        }
        if (awaitPreviousDialog) _normal.Enqueue(request);
        else
        {
            if (_preempt != null) CancelPending(_preempt);
            _preempt = request;
            if (_active != null) AbortActive(_active);
        }
        if (!_pumping)
        {
            _pumping = true;
            _ = PumpAsync();
        }
        return request.Completion.Task;
    }

    // Erased in production; tests cancel off-thread at the actual admission boundary.
    partial void CancellationRegistered(TDialog dialog);

    private async Task CancelAsync(Request request)
    {
        try { await adapter.DispatchAsync(request.Dialog, () => Cancel(request)); }
        catch (Exception error)
        {
            // A refused/dropped dispatcher cannot mutate presentation state. Fail
            // this promise explicitly instead of escaping CTS.Cancel or reporting
            // a successful abort while the active ShowAsync may still be unwinding.
            request.Completion.TrySetException(error);
        }
    }

    private void Cancel(Request request)
    {
        if (request.Completed) return;
        if (ReferenceEquals(_active, request)) AbortActive(request);
        else CancelPending(request);
    }

    private void CancelPending(Request request)
    {
        if (request.Completed) return;
        MarkAborted(request);
        Complete(request, default);
    }

    private void MarkAborted(Request request)
    {
        if (request.Aborted) return;
        request.Aborted = true;
        adapter.MarkAborted(request.Dialog);
    }

    private void AbortActive(Request request)
    {
        if (request.Aborted) return;
        MarkAborted(request);
        try { adapter.Hide(request.Dialog); }
        catch (Exception error) { adapter.ReportFailure(request.Dialog, error); }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (TakeNext() is { } request)
            {
                if (request.Completed) continue;
                if (request.Token.IsCancellationRequested)
                {
                    CancelPending(request);
                    continue;
                }
                _active = request;
                adapter.ActiveChanged(request.Dialog);
                var result = default(TResult);
                try { result = await adapter.ShowAsync(request.Dialog); }
                catch (Exception error) { adapter.ReportFailure(request.Dialog, error); }
                finally
                {
                    _active = null;
                    adapter.ActiveChanged(null);
                    // The token can be canceled before its posted UI callback
                    // runs. Publish the same aborted state before completing the
                    // promise, without hiding a ShowAsync that has already unwound.
                    if (request.Token.IsCancellationRequested) MarkAborted(request);
                    Complete(request, request.Aborted ? default : result);
                }
            }
        }
        finally { _pumping = false; }
    }

    private Request TakeNext()
    {
        if (_preempt != null)
        {
            var next = _preempt;
            _preempt = null;
            return next;
        }
        return _normal.Count == 0 ? null : _normal.Dequeue();
    }

    private static void Complete(Request request, TResult result)
    {
        request.Completed = true;
        // Only the presentation thread owns the registration struct. Unregister
        // never waits for a background callback's synchronous dispatcher prefix.
        request.Cancellation.Unregister();
        request.Completion.TrySetResult(result);
    }

    private sealed class Request(TDialog dialog, CancellationToken token)
    {
        internal TDialog Dialog { get; } = dialog;
        internal CancellationToken Token { get; } = token;
        internal TaskCompletionSource<TResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenRegistration Cancellation;
        internal bool Aborted;
        internal bool Completed;
    }
}
