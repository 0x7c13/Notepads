// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Threading;
using Windows.Foundation;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class WinRtCompletionTests
{
    internal static async Task CheckThrowingCancellationAsync(StringBuilder log)
    {
        var previousReporter = WinRtAsyncExtensions.CancellationFailureReporter;
        try
        {
            foreach (var reporting in new[] { "none", "record", "throw" })
            {
                await CheckAsync(cancelBeforeRegistration: true, reporting);
                await CheckAsync(cancelBeforeRegistration: false, reporting);
            }
        }
        finally { WinRtAsyncExtensions.CancellationFailureReporter = previousReporter; }
        log.AppendLine("PASS: native completion remains pending after WinRT cancellation failure, including missing or throwing diagnostics.");
    }

    private static async Task CheckAsync(bool cancelBeforeRegistration, string reporting)
    {
        var operation = new ThrowingCancelAction();
        var reports = 0;
        Exception reported = null;
        WinRtAsyncExtensions.CancellationFailureReporter = reporting == "none" ? null : error =>
        {
            ++reports;
            reported = error;
            if (reporting == "throw") throw new InvalidOperationException("Injected diagnostic failure.");
        };
        using var cancellation = new CancellationTokenSource();
        if (cancelBeforeRegistration)
            cancellation.Cancel();

        var completion = operation.AsCompletionTask(cancellation.Token);
        try
        {
            if (!cancelBeforeRegistration)
                cancellation.Cancel();
            Check(operation.CancelCalls == 1 && !completion.IsCompleted,
                "A failed WinRT Cancel call must leave the wait pending until the operation completes.");
            Check(reporting == "none" ? reports == 0 : reports == 1 && reported?.HResult == unchecked((int)0x80004005),
                "Cancellation diagnostics must receive the original failure once, without ending the native wait.");
        }
        finally
        {
            operation.Complete();
            await completion;
        }
    }

    private sealed partial class ThrowingCancelAction : IAsyncAction
    {
        public AsyncActionCompletedHandler Completed { get; set; }
        public uint Id => 1;
        public AsyncStatus Status { get; private set; } = AsyncStatus.Started;
        public Exception ErrorCode => null;
        public int CancelCalls { get; private set; }

        public void Cancel()
        {
            ++CancelCalls;
            throw new COMException("Injected WinRT Cancel failure.", unchecked((int)0x80004005));
        }

        public void Close() { }

        public void GetResults() { }

        public void Complete()
        {
            Status = AsyncStatus.Completed;
            Completed?.Invoke(this, Status);
        }
    }
}
