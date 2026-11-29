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
        await CheckAsync(cancelBeforeRegistration: true);
        await CheckAsync(cancelBeforeRegistration: false);
        log.AppendLine("PASS: native completion remains pending after an unexpected WinRT cancellation failure.");
    }

    private static async Task CheckAsync(bool cancelBeforeRegistration)
    {
        var operation = new ThrowingCancelAction();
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
