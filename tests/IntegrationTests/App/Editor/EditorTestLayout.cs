// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Windows.UI.Xaml;

namespace NotepadsEditorTests;

internal static class EditorTestLayout
{
    internal sealed class PaintTiming
    {
        internal long BeforeActionQpc, AfterActionQpc, PaintedQpc, WaitResumedQpc;
        internal int RejectedPaints;
    }

    internal static async Task EnsureWindowVisibleAsync(FrameworkElement element)
    {
        if (element.XamlRoot?.IsHostVisible == true) return;
        Window.Current.Activate();
        var watch = Stopwatch.StartNew();
        while (element.XamlRoot?.IsHostVisible != true && watch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(20);
        if (element.XamlRoot?.IsHostVisible != true)
            throw new InvalidOperationException("The visual regression requires a visible activated test window.");
    }

    internal static async Task AfterPaintAsync(WinUIEditor.Editor native, Action action, TimeSpan? timeout = null,
        PaintTiming timing = null, Func<bool> acceptsPaint = null, Action<long> actionBeginning = null)
    {
        var painted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPainted(WinUIEditor.Editor sender, WinUIEditor.PaintedEventArgs args)
        {
            var observed = Stopwatch.GetTimestamp();
            if (acceptsPaint?.Invoke() == false)
            {
                if (timing != null) timing.RejectedPaints++;
                return;
            }
            if (timing != null && timing.PaintedQpc == 0) timing.PaintedQpc = observed;
            painted.TrySetResult(true);
        }
        native.Painted += OnPainted;
        try
        {
            var beforeAction = Stopwatch.GetTimestamp();
            if (timing != null) timing.BeforeActionQpc = beforeAction;
            actionBeginning?.Invoke(beforeAction);
            action();
            if (timing != null) timing.AfterActionQpc = Stopwatch.GetTimestamp();
            // PointYFromPosition and WrapCount can still reflect the previous
            // rendered width until Scintilla has painted the requested layout.
            try { await painted.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(5)); }
            catch (TimeoutException error)
            {
                throw new InvalidOperationException("Native paint did not complete after the layout change.", error);
            }
            if (timing != null) timing.WaitResumedQpc = Stopwatch.GetTimestamp();
        }
        finally
        {
            native.Painted -= OnPainted;
        }
    }
}
