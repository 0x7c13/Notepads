// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.Dialog;
using NotepadsIntegrationTests;
using Windows.UI.Xaml.Controls;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class DialogQueueTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        await VerifyPreemptAsync();
        await VerifyQueuedCancellationAsync();
        await VerifyCancellationAdmissionRaceAsync();
        await VerifyCancellationDispatchAsync();
        log.AppendLine("PASS: real ContentDialog preemption unwinds A before C, retains queued B, and never shows a canceled queued save-error dialog.");
    }

    private static NotepadsDialog Create(string name) => new()
    {
        Title = name, Content = name, PrimaryButtonText = "Continue"
    };

    private static async Task VerifyCancellationAdmissionRaceAsync()
    {
        var queue = new DialogQueue<NotepadsDialog, ContentDialogResult?>(new DialogManager.Adapter());
        using var cleanup = new CancellationTokenSource();
        using var canceled = new CancellationTokenSource();
        var a = Create("admission-A"); var c = Create("admission-canceled-C");
        var shown = false;
        c.Opened += (_, _) => shown = true;
        var ta = queue.OpenAsync(a, true, cleanup.Token);
        try
        {
            await UntilAsync(() => ReferenceEquals(ActiveVisibleDialog(), a), "The actual adapter presents A before the registration race.");
            queue.TestCancellationRegistered = dialog =>
            {
                if (ReferenceEquals(dialog, c)) Task.Run(canceled.Cancel).GetAwaiter().GetResult();
            };
            var tc = queue.OpenAsync(c, false, canceled.Token);
            Check(await tc == null && c.IsAborted && !shown && !a.IsAborted && ReferenceEquals(ActiveVisibleDialog(), a),
                "Background cancellation posted through the real dispatcher before admission cannot hide active A or show canceled C.");
            await a.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            Check(!a.IsAborted && !shown && ReferenceEquals(ActiveVisibleDialog(), a),
                "The late real cancellation callback is harmless after the refused request has settled.");
            await ChooseDialogAsync(ta, "PrimaryButton", "admission-A");
        }
        finally
        {
            cleanup.Cancel();
            await ta.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task VerifyCancellationDispatchAsync()
    {
        foreach (var admitted in new[] { false, true })
        {
            var invoked = false;
            var failed = false;
            try
            {
                await DialogManager.DispatchCancellationAsync(_ => Task.FromResult(admitted), () => invoked = true);
            }
            catch (InvalidOperationException) { failed = true; }
            Check(failed && !invoked, "The actual dialog adapter rejects refused and silently dropped cancellation dispatch.");
        }
        var failure = new InvalidOperationException("Injected dispatcher shutdown.");
        Exception observed = null;
        try { await DialogManager.DispatchCancellationAsync(_ => throw failure, () => { }); }
        catch (Exception error) { observed = error; }
        Check(ReferenceEquals(observed, failure), "The actual adapter retains the scheduling failure for the queue's promise protocol.");
    }

    private static async Task VerifyPreemptAsync()
    {
        using var cleanup = new CancellationTokenSource();
        var a = Create("queue-A"); var b = Create("queue-B"); var c = Create("queue-C");
        Task<ContentDialogResult?> ta = null, tb = null, tc = null;
        try
        {
            ta = DialogManager.OpenDialogAsync(a, true, cleanup.Token);
            await UntilAsync(() => ReferenceEquals(ActiveVisibleDialog(), a), "Dialog A must be visible before preemption.");
            tb = DialogManager.OpenDialogAsync(b, true, cleanup.Token);
            tc = DialogManager.OpenDialogAsync(c, false, cleanup.Token);
            Check(await ta == null && a.IsAborted, "Preempted A must unwind with an aborted result.");
            await UntilAsync(() => ReferenceEquals(ActiveVisibleDialog(), c), "C must be the sole active dialog after A unwinds.");
            Check(!tb.IsCompleted && !b.IsAborted, "Preemption must retain ordinary queued B.");
            await ChooseDialogAsync(tc, "PrimaryButton", "queue-C");
            Check(await tc == ContentDialogResult.Primary, "C must return its real button result.");
            await UntilAsync(() => ReferenceEquals(ActiveVisibleDialog(), b), "B must follow C without a second presentation request.");
            await ChooseDialogAsync(tb, "PrimaryButton", "queue-B");
            Check(await tb == ContentDialogResult.Primary && DialogManager.ActiveDialog == null,
                "The adapter must clear ActiveDialog after B finishes.");
        }
        finally
        {
            cleanup.Cancel();
            if (ta != null) await ta.WaitAsync(TimeSpan.FromSeconds(15));
            if (tb != null) await tb.WaitAsync(TimeSpan.FromSeconds(15));
            if (tc != null) await tc.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task VerifyQueuedCancellationAsync()
    {
        using var cleanup = new CancellationTokenSource();
        using var cancelSave = new CancellationTokenSource();
        var a = Create("cancel-A"); var save = Create("canceled-save-error"); var b = Create("cancel-B");
        var opened = false;
        save.Opened += (_, _) => opened = true;
        Task<ContentDialogResult?> ta = null, ts = null, tb = null;
        try
        {
            ta = DialogManager.OpenDialogAsync(a, true, cleanup.Token);
            await UntilAsync(() => ReferenceEquals(ActiveVisibleDialog(), a), "Dialog A must be visible before save-error cancellation.");
            ts = DialogManager.OpenDialogAsync(save, false, cancelSave.Token);
            // Cancel on the same presentation turn, while A's Hide is unwinding.
            cancelSave.Cancel();
            tb = DialogManager.OpenDialogAsync(b, true, cleanup.Token);
            await ta;
            Check(await ts == null && save.IsAborted, "Canceled queued save-error must settle as aborted.");
            await UntilAsync(() => ReferenceEquals(ActiveVisibleDialog(), b), "Canceling a queued save-error must leave B presentable.");
            Check(!opened, "A canceled queued save-error must never appear later.");
            await ChooseDialogAsync(tb, "PrimaryButton", "cancel-B");
            Check(DialogManager.ActiveDialog == null, "The real adapter must release its active dialog after cancellation.");
        }
        finally
        {
            cancelSave.Cancel();
            cleanup.Cancel();
            if (ta != null) await ta.WaitAsync(TimeSpan.FromSeconds(15));
            if (ts != null) await ts.WaitAsync(TimeSpan.FromSeconds(15));
            if (tb != null) await tb.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }
}
