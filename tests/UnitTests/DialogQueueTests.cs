// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Presentation.Controls.Dialog;

namespace NotepadsUnitTests;

public sealed class DialogQueueTests
{
    [Fact]
    public async Task PreemptionWaitsForActiveUnwindThenKeepsNormalFifo()
    {
        var adapter = new Adapter();
        var queue = new DialogQueue<Dialog, string>(adapter);
        var a = new Dialog("A"); var b = new Dialog("B"); var c = new Dialog("C"); var d = new Dialog("D");
        var ta = queue.OpenAsync(a, true);
        var tb = queue.OpenAsync(b, true);
        var tc = queue.OpenAsync(c, false);
        var td = queue.OpenAsync(d, true);
        Assert.Equal(new[] { "A" }, adapter.Shown);
        Assert.Same(a, adapter.Active);
        Assert.True(a.Aborted && a.Hidden);
        Assert.False(ta.IsCompleted || tb.IsCompleted || tc.IsCompleted);
        a.Result.SetResult("ignored");
        Assert.Null(await ta);
        await c.Opened.Task;
        Assert.Same(c, adapter.Active);
        Assert.Equal(new[] { "A", "C" }, adapter.Shown);
        c.Result.SetResult("C");
        Assert.Equal("C", await tc);
        await b.Opened.Task;
        b.Result.SetResult("B");
        Assert.Equal("B", await tb);
        await d.Opened.Task;
        d.Result.SetResult("D");
        Assert.Equal("D", await td);
        Assert.Null(adapter.Active);
        Assert.Equal(new[] { "A", "C", "B", "D" }, adapter.Shown);
        Assert.Equal(1, adapter.MaxVisible);
    }

    [Fact]
    public async Task LatestPreemptReplacesOnlyOlderPreempt()
    {
        var adapter = new Adapter();
        var queue = new DialogQueue<Dialog, string>(adapter);
        var a = new Dialog("A"); var b = new Dialog("B"); var c1 = new Dialog("C1"); var c2 = new Dialog("C2");
        var ta = queue.OpenAsync(a, true);
        var tb = queue.OpenAsync(b, true);
        var t1 = queue.OpenAsync(c1, false);
        var t2 = queue.OpenAsync(c2, false);
        Assert.Null(await t1);
        Assert.True(c1.Aborted);
        Assert.False(tb.IsCompleted);
        a.Result.SetResult(null);
        await ta;
        await c2.Opened.Task;
        c2.Result.SetResult("C2");
        await t2;
        await b.Opened.Task;
        b.Result.SetResult("B");
        await tb;
        Assert.Equal(new[] { "A", "C2", "B" }, adapter.Shown);
        Assert.Equal(1, adapter.MaxVisible);
    }

    [Fact]
    public async Task CanceledQueuedDialogNeverShowsEvenBeforePostedCancellationRuns()
    {
        var adapter = new Adapter { HoldDispatch = true };
        var queue = new DialogQueue<Dialog, string>(adapter);
        var a = new Dialog("A"); var save = new Dialog("save error"); var b = new Dialog("B");
        using var cancel = new CancellationTokenSource();
        var ta = queue.OpenAsync(a, true);
        var ts = queue.OpenAsync(save, false, cancel.Token);
        var tb = queue.OpenAsync(b, true);
        await Task.Run(cancel.Cancel);
        Assert.False(save.Aborted); // The background callback only posted work.
        a.Result.SetResult(null);
        await ta;
        Assert.Null(await ts);
        await b.Opened.Task;
        Assert.True(save.Aborted);
        Assert.Equal(new[] { "A", "B" }, adapter.Shown);
        adapter.FlushDispatch();
        Assert.Same(b, adapter.Active);
        b.Result.SetResult("B");
        await tb;
    }

    [Fact]
    public async Task ActiveCancellationWaitsForUnwindAndFailureDoesNotStopQueue()
    {
        var adapter = new Adapter();
        var queue = new DialogQueue<Dialog, string>(adapter);
        var a = new Dialog("A"); var broken = new Dialog("broken") { Fail = true }; var b = new Dialog("B");
        using var cancel = new CancellationTokenSource();
        var ta = queue.OpenAsync(a, true, cancel.Token);
        var failed = queue.OpenAsync(broken, true);
        var tb = queue.OpenAsync(b, true);
        cancel.Cancel();
        Assert.True(a.Aborted && a.Hidden);
        Assert.False(ta.IsCompleted);
        Assert.Same(a, adapter.Active);
        a.Result.SetResult("ignored");
        Assert.Null(await ta);
        Assert.Null(await failed);
        await b.Opened.Task;
        Assert.Same(b, adapter.Active);
        b.Result.SetResult("B");
        await tb;
        Assert.Null(adapter.Active);
        Assert.Single(adapter.Failures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringRegistrationDoesNotPreemptAnotherRequest(bool withPreempt)
    {
        var adapter = new Adapter { HoldDispatch = true };
        var queue = new DialogQueue<Dialog, string>(adapter);
        var a = new Dialog("A"); var p = new Dialog("P"); var c = new Dialog("canceled C"); var b = new Dialog("B");
        using var cancel = new CancellationTokenSource();
        var ta = queue.OpenAsync(a, true);
        var tp = withPreempt ? queue.OpenAsync(p, false) : null;
        var tb = queue.OpenAsync(b, true);
        var hidden = adapter.HideCount;
        var aborted = a.Aborted;
        queue.TestCancellationRegistered = dialog =>
        {
            if (ReferenceEquals(dialog, c)) Task.Run(cancel.Cancel).GetAwaiter().GetResult();
        };
        var tc = queue.OpenAsync(c, false, cancel.Token);
        Assert.True(cancel.IsCancellationRequested);
        Assert.Null(await tc.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(c.Aborted);
        Assert.Equal(hidden, adapter.HideCount);
        Assert.Equal(aborted, a.Aborted);
        Assert.False(p.Aborted || tb.IsCompleted);
        Assert.Same(a, adapter.Active);
        adapter.FlushDispatch();
        Assert.Equal(hidden, adapter.HideCount);
        a.Result.SetResult("A");
        await ta;
        if (withPreempt)
        {
            await p.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            p.Result.SetResult("P");
            Assert.Equal("P", await tp);
        }
        await b.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        b.Result.SetResult("B");
        await tb;
        Assert.Equal(withPreempt ? new[] { "A", "P", "B" } : new[] { "A", "B" }, adapter.Shown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDispatchFailureFaultsItsPromiseWithoutAbortingOtherDialogs(bool active)
    {
        var failure = new InvalidOperationException("The UI dispatcher dropped cancellation.");
        var adapter = new Adapter { DispatchFailure = failure };
        var queue = new DialogQueue<Dialog, string>(adapter);
        var a = new Dialog("A"); var c = new Dialog("C"); var b = new Dialog("B");
        using var cancel = new CancellationTokenSource();
        var ta = queue.OpenAsync(a, true, active ? cancel.Token : default);
        var tc = active ? ta : queue.OpenAsync(c, true, cancel.Token);
        var tb = queue.OpenAsync(b, true);
        await Task.Run(cancel.Cancel); // No dispatcher exception escapes cancellation.
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => tc.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(failure, observed);
        Assert.False(a.Aborted || a.Hidden || b.Aborted);
        Assert.Same(a, adapter.Active); // A fault does not claim that ShowAsync unwound.
        a.Result.SetResult("A");
        if (!active) Assert.Equal("A", await ta);
        await b.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        b.Result.SetResult("B");
        await tb;
        Assert.Null(adapter.Active);
        Assert.Equal(new[] { "A", "B" }, adapter.Shown);
    }

    [Fact]
    public async Task ActiveCompletionDoesNotWaitForAnOffThreadCancellationDispatcherPrefix()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new Adapter { HoldDispatch = true, BeforeDispatch = () => { entered.TrySetResult(); release.Wait(); } };
        var queue = new DialogQueue<Dialog, string>(adapter);
        var a = new Dialog("A"); var b = new Dialog("B");
        using var cancel = new CancellationTokenSource();
        var ta = queue.OpenAsync(a, true, cancel.Token);
        var tb = queue.OpenAsync(b, true);
        var canceling = Task.Run(cancel.Cancel);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            a.Result.SetResult("canceled result");
            Assert.Null(await ta.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(a.Aborted);
            Assert.False(a.Hidden); // ShowAsync already unwound before UI cancellation ran.
            await b.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(b, adapter.Active);
            Assert.False(canceling.IsCompleted || b.Aborted);
        }
        finally { release.Set(); await canceling.WaitAsync(TimeSpan.FromSeconds(5)); }
        adapter.FlushDispatch();
        Assert.True(a.Aborted);
        Assert.False(a.Hidden || b.Aborted);
        Assert.Equal(0, adapter.HideCount);
        b.Result.SetResult("B");
        await tb;
    }

    private sealed class Dialog(string name)
    {
        internal string Name { get; } = name;
        internal bool Aborted, Hidden, Fail;
        internal TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Adapter : IDialogQueueAdapter<Dialog, string>
    {
        internal Dialog Active;
        internal List<string> Shown = [];
        internal List<Exception> Failures = [];
        internal bool HoldDispatch;
        internal Exception DispatchFailure;
        internal Action BeforeDispatch;
        internal int HideCount;
        private readonly Queue<(Action Action, TaskCompletionSource Completion)> _dispatch = new();
        private int _visible;
        internal int MaxVisible;
        public async Task<string> ShowAsync(Dialog dialog)
        {
            Shown.Add(dialog.Name);
            ++_visible;
            MaxVisible = Math.Max(MaxVisible, _visible);
            dialog.Opened.TrySetResult();
            try
            {
                if (dialog.Fail) throw new InvalidOperationException("Show failed");
                return await dialog.Result.Task;
            }
            finally { --_visible; }
        }
        public void Hide(Dialog dialog) { ++HideCount; dialog.Hidden = true; }
        public void MarkAborted(Dialog dialog) => dialog.Aborted = true;
        public void ActiveChanged(Dialog dialog) => Active = dialog;
        public void ReportFailure(Dialog dialog, Exception error) => Failures.Add(error);
        public Task DispatchAsync(Dialog dialog, Action action)
        {
            BeforeDispatch?.Invoke();
            if (DispatchFailure != null) return Task.FromException(DispatchFailure);
            if (HoldDispatch)
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _dispatch.Enqueue((action, completion));
                return completion.Task;
            }
            action();
            return Task.CompletedTask;
        }
        internal void FlushDispatch()
        {
            while (_dispatch.TryDequeue(out var work))
            {
                try { work.Action(); work.Completion.TrySetResult(); }
                catch (Exception error) { work.Completion.TrySetException(error); }
            }
        }
    }
}
