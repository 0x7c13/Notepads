// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Notepads.Composition;
using Notepads.Controls;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Recovery;
using Notepads.Features.Sessions.Storage;
using Notepads.Presentation.Views.MainPage;
using Notepads.Presentation.Workspace;
using NotepadsIntegrationTests;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media.Animation;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class WorkspaceShutdownTests
{
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_dismissTimer")]
    private static extern ref DispatcherTimer NotificationDismissTimer(InAppNotification notification);

    private static async Task VerifyDisposalAndNotificationLifetimesAsync(StringBuilder log)
    {
        await VerifyAdmittedSelectionAfterLastTabCloseAsync(log);
        await VerifyAdmittedWorkAfterRestoreFailureAsync();
        await VerifyVetoFallbackLifecycleAsync(dispose: true);
        await VerifyVetoFallbackLifecycleAsync(dispose: false);
        await VerifyConsolidationFailureStillExitsAsync();
        await VerifyConcurrentLastTabSnapshotAsync();
        await VerifyNotificationOwnerAsync();
        await VerifyNotificationStateAsync();
        await VerifyNotificationUnqueuedHeadAsync();
        await VerifyNotificationOpeningQueueAsync();
        await VerifyNotificationClosingApprovalAsync();
        await VerifyNotificationDeferredTimersAsync();
        await VerifyClosePresentationFencesAsync(log);
        await VerifyStartupRecoveryDialogAdmissionAsync(log);
        await VerifyStartupRecoveryCloseRaceAsync(log, discard: false);
        await VerifyStartupRecoveryCloseRaceAsync(log, discard: true);
        await VerifyStartupRecoveryQueuesBehindTabDecisionAsync();
        await VerifyCheckpointYieldBoundariesAsync(log);
        log.AppendLine("PASS: failed native restoration still drains admitted session work and unregisters the controller while retaining recovery pins and ownership.");
        log.AppendLine("PASS: close-veto fallback respects disposal/newer close; last-tab exit survives consolidation failure and concurrent snapshots avoid false failure notices.");
        log.AppendLine("PASS: notification ownership retires conditionally; repeated/reentrant close, unload, template, timers, typed defaults and focus-preserving localized announcements retain their state.");
    }

    private static async Task VerifyNotificationUnqueuedHeadAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var parent = (Panel)host.Page.Content;
        var toast = new InAppNotification { AnimationDuration = TimeSpan.FromMinutes(1) };
        parent.Children.Add(toast);
        var opened = 0;
        var closing = 0;
        var closed = 0;
        var dismissKind = InAppNotificationDismissKind.Programmatic;
        toast.Opened += (_, _) => ++opened;
        toast.Closing += (_, _) => ++closing;
        toast.Closed += (_, args) => { ++closed; dismissKind = args.DismissKind; };
        try
        {
            await UntilAsync(() => toast.IsLoaded, "QueueBehind unqueued-head admission uses an actual loaded notification.");
            foreach (var replaceHead in new[] { false, true })
            {
                toast.Retire();
                var priorOpened = opened;
                var priorClosing = closing;
                var priorClosed = closed;
                var priorAnnouncements = toast.TestAnnouncementCount;
                var opening = new List<string>();
                var vetoB = false;
                void ObserveOpening(object sender, InAppNotificationOpeningEventArgs args)
                {
                    opening.Add(toast.Content as string);
                    if (vetoB && (string)toast.Content == "unqueued head B") args.Cancel = true;
                }
                toast.Opening += ObserveOpening;
                try
                {
                    if (replaceHead)
                    {
                        toast.StackMode = StackMode.Replace;
                        toast.Show("unqueued head A", 45000);
                        toast.StackMode = StackMode.QueueBehind;
                    }
                    else
                    {
                        toast.StackMode = StackMode.QueueBehind;
                        toast.Content = "unqueued head A";
                        toast.Show(45000);
                    }
                    toast.ApplyTemplate();
                    toast.UpdateLayout();
                    toast.TestOpenTimerTick();
                    toast.TestOpenTimerTick();
                    Check(opening.Count == 1 && opening[0] == "unqueued head A" && opened == priorOpened + 1 &&
                        toast.TestAnnouncementCount == priorAnnouncements + 1 && toast.TestLastAnnouncement == "unqueued head A",
                        "A presented through public Show(int) or Replace opens and announces once before QueueBehind admission.");

                    toast.Show("unqueued head B", 90000);
                    toast.Show("unqueued head C", 120000);
                    toast.TestOpenTimerTick();
                    Check(toast.IsOpen && (string)toast.Content == "unqueued head A" && opening.Count == 1 &&
                        NotificationDismissTimer(toast).IsEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(45) &&
                        opened == priorOpened + 1 && toast.TestAnnouncementCount == priorAnnouncements + 1 &&
                        closing == priorClosing && closed == priorClosed && !toast.TestQueuePumpScheduled,
                        "QueueBehind retains the actual unqueued A, its timeout and announcement while B and C remain pending.");

                    vetoB = true;
                    toast.TestDismissTimerTick();
                    Check((string)toast.Content == "unqueued head A" && opening.Count == 2 && opening[1] == "unqueued head B" &&
                        NotificationDismissTimer(toast).IsEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(45) &&
                        opened == priorOpened + 1 && toast.TestAnnouncementCount == priorAnnouncements + 1 &&
                        closing == priorClosing && closed == priorClosed,
                        "Vetoing pending B preserves unqueued A and its existing timer without false open, announcement or close events.");

                    vetoB = false;
                    toast.TestDismissTimerTick();
                    toast.TestCloseTimerTick();
                    toast.UpdateLayout();
                    toast.TestOpenTimerTick();
                    toast.TestOpenTimerTick();
                    Check((string)toast.Content == "unqueued head B" && opening.Count == 3 && opening[2] == "unqueued head B" &&
                        NotificationDismissTimer(toast).IsEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90) &&
                        opened == priorOpened + 2 && toast.TestAnnouncementCount == priorAnnouncements + 2 &&
                        toast.TestLastAnnouncement == "unqueued head B" && closing == priorClosing && closed == priorClosed,
                        "Retry admits B exactly once with its own duration and announcement while preserving queued C.");

                    toast.TestDismissTimerTick();
                    toast.UpdateLayout();
                    toast.TestOpenTimerTick();
                    toast.TestOpenTimerTick();
                    Check((string)toast.Content == "unqueued head C" && opening.Count == 4 && opening[3] == "unqueued head C" &&
                        NotificationDismissTimer(toast).IsEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(120) &&
                        opened == priorOpened + 3 && toast.TestAnnouncementCount == priorAnnouncements + 3 &&
                        toast.TestLastAnnouncement == "unqueued head C" && closing == priorClosing && closed == priorClosed,
                        "C follows B in FIFO order with its own duration, one Opened event and one announcement.");
                    toast.TestDismissTimerTick();
                    toast.TestCloseTimerTick();
                    toast.TestCloseTimerTick();
                    Check(!toast.IsOpen && toast.Visibility == Visibility.Collapsed && toast.TestTimersStopped &&
                        closing == priorClosing + 1 && closed == priorClosed + 1 && dismissKind == InAppNotificationDismissKind.Timeout,
                        "The queue behind an unqueued head closes once, with Timeout, after its actual final item.");
                }
                finally { toast.Opening -= ObserveOpening; }
            }
        }
        finally { toast.Retire(); parent.Children.Remove(toast); }
    }

    private static async Task VerifyNotificationOpeningQueueAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var parent = (Panel)host.Page.Content;
        var toast = new InAppNotification { AnimationDuration = TimeSpan.FromMinutes(1), StackMode = StackMode.QueueBehind };
        parent.Children.Add(toast);
        var opened = 0;
        var closing = 0;
        var closed = 0;
        toast.Opened += (_, _) => ++opened;
        toast.Closing += (_, _) => ++closing;
        toast.Closed += (_, _) => ++closed;
        try
        {
            await UntilAsync(() => toast.IsLoaded, "Opening admission uses an actual loaded notification.");
            toast.ApplyTemplate();
            toast.UpdateLayout();
            foreach (var whileClosing in new[] { false, true })
            {
                toast.Retire();
                if (whileClosing)
                {
                    toast.Show("retiring queue head", 60000);
                    toast.Dismiss();
                    Check(!toast.IsOpen, "The second Opening-admission case begins during an accepted close.");
                }
                var priorOpened = opened;
                var priorClosing = closing;
                var priorClosed = closed;
                var priorAnnouncements = toast.TestAnnouncementCount;
                var aAttempts = 0;
                var bAttempts = 0;
                var cAttempts = 0;
                void QueueInsideVeto(object sender, InAppNotificationOpeningEventArgs args)
                {
                    switch (toast.Content as string)
                    {
                        case "vetoed Opening A":
                            ++aAttempts;
                            toast.Show("Opening queues B", 90000);
                            toast.Show("Opening queues C", 120000);
                            args.Cancel = true;
                            break;
                        case "Opening queues B": ++bAttempts; break;
                        case "Opening queues C": ++cAttempts; break;
                    }
                }
                toast.Opening += QueueInsideVeto;
                try
                {
                    toast.Show("vetoed Opening A", 60000);
                    Check(toast.IsOpen && toast.Visibility == Visibility.Visible && (string)toast.Content == "Opening queues B" &&
                        aAttempts == 1 && bAttempts == 1 && cAttempts == 0 && NotificationDismissTimer(toast).IsEnabled &&
                        NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90),
                        "A vetoed Opening admits its queued B exactly once, in FIFO order, from Closed or Closing with B's actual duration.");
                    toast.ApplyTemplate();
                    toast.UpdateLayout();
                    toast.TestCloseTimerTick();
                    toast.TestOpenTimerTick();
                    toast.TestOpenTimerTick();
                    Check(opened == priorOpened + 1 && closed == priorClosed && closing == priorClosing &&
                        toast.TestAnnouncementCount == priorAnnouncements + 1 && toast.TestLastAnnouncement == "Opening queues B",
                        "The rejected A and retired close cannot duplicate B's Opened/announcement or close its new generation.");
                    toast.Dismiss();
                    Check((string)toast.Content == "Opening queues C" && cAttempts == 1 && closing == priorClosing &&
                        NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(120),
                        "Dismissing admitted B advances to its retained queued C without a terminal close.");
                    toast.UpdateLayout();
                    toast.TestOpenTimerTick();
                    toast.TestOpenTimerTick();
                    Check(opened == priorOpened + 2 && toast.TestAnnouncementCount == priorAnnouncements + 2 &&
                        toast.TestLastAnnouncement == "Opening queues C", "Queued C opens and announces exactly once after B.");
                    toast.Dismiss();
                    toast.TestCloseTimerTick();
                    toast.TestCloseTimerTick();
                    Check(closing == priorClosing + 1 && closed == priorClosed + 1 && !toast.IsOpen && toast.TestTimersStopped,
                        "The queue admitted from a vetoed Opening closes exactly once after its final item.");
                }
                finally { toast.Opening -= QueueInsideVeto; }
            }

            toast.Retire();
            toast.Show("original queue A", 60000);
            toast.Show("original queue B", 90000);
            void VetoNestedReplacement(object sender, InAppNotificationOpeningEventArgs args)
            {
                switch (toast.Content as string)
                {
                    case "rejected replacement C":
                        // This nested replacement intentionally needs immediate
                        // admission; QueueBehind must preserve still-open A.
                        toast.StackMode = StackMode.StackInFront;
                        toast.Show("nested rejected D", 60000);
                        args.Cancel = true;
                        break;
                    case "nested rejected D":
                        toast.StackMode = StackMode.QueueBehind;
                        toast.Show("retained queued E", 120000);
                        args.Cancel = true;
                        break;
                }
            }
            toast.Opening += VetoNestedReplacement;
            toast.StackMode = StackMode.Replace;
            try { toast.Show("rejected replacement C", 60000); }
            finally { toast.Opening -= VetoNestedReplacement; toast.StackMode = StackMode.QueueBehind; }
            Check((string)toast.Content == "original queue A" && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(60),
                "Nested vetoed replacement restores A and its original timeout before retaining newly queued work.");
            toast.Dismiss();
            Check((string)toast.Content == "original queue B" && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90),
                "Rollback preserves original B's FIFO position ahead of an item queued inside the nested veto.");
            toast.Dismiss();
            Check((string)toast.Content == "retained queued E" && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(120),
                "The nested veto's retained E follows the restored original queue with its own duration.");
            toast.Dismiss();
            toast.TestCloseTimerTick();
            Check(!toast.IsOpen && toast.TestTimersStopped, "Nested replacement rollback leaves no phantom head after its final item closes.");

            var attempts = 0;
            var admit = false;
            void QueueAndVeto(object sender, InAppNotificationOpeningEventArgs args)
            {
                if (toast.Content is not string text || !text.StartsWith("veto chain ", StringComparison.Ordinal)) return;
                ++attempts;
                if (admit) return;
                // The finite guard lets an unbounded implementation fail its
                // assertion instead of hanging this integration process forever.
                if (attempts < 128) toast.Show("veto chain " + attempts, 90000);
                args.Cancel = true;
            }
            toast.Opening += QueueAndVeto;
            try
            {
                toast.Show("veto chain 0", 60000);
                Check(attempts > 1 && attempts < 128 && !toast.IsOpen && toast.TestQueuePumpScheduled,
                    "A callback that queues and vetoes repeatedly yields after bounded work instead of blocking the presentation thread.");
                admit = true;
                toast.TestQueuePumpTimerTick();
                Check(toast.IsOpen && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90) && !toast.TestQueuePumpScheduled,
                    "A later dispatcher turn admits the retained pending item with its own duration.");
                toast.Retire();

                attempts = 0;
                admit = false;
                toast.Show("veto chain 0", 60000);
                var priorClosing = closing;
                toast.Content = "direct current content";
                admit = true;
                toast.Show(45000);
                Check(toast.IsOpen && (string)toast.Content == "direct current content" &&
                    NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(45),
                    "Public Show(int) can present its current content while a deferred queued item remains pending.");
                toast.Dismiss();
                Check(toast.IsOpen && ((string)toast.Content).StartsWith("veto chain ", StringComparison.Ordinal) &&
                    closing == priorClosing && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90),
                    "Dismiss after direct Show(int) presents the pending queue head instead of discarding it as already displayed.");
                toast.Retire();

                attempts = 0;
                admit = false;
                toast.Show("veto chain 0", 60000);
                var priorOpened = opened;
                var priorAnnouncements = toast.TestAnnouncementCount;
                toast.Retire();
                admit = true;
                toast.TestQueuePumpTimerTick();
                toast.TestOpenTimerTick();
                Check(!toast.IsOpen && toast.Visibility == Visibility.Collapsed && toast.TestTimersStopped &&
                    opened == priorOpened && toast.TestAnnouncementCount == priorAnnouncements,
                    "Retire clears pending admission and a stale queue tick cannot resurrect or announce the retired generation.");

                attempts = 0;
                admit = false;
                toast.Show("veto chain 0", 60000);
                Check(toast.TestQueuePumpScheduled, "The unload case begins with a deferred admission.");
                var lifecycle = new StringBuilder();
                var loadedCompleted = false;
                var unloadedCompleted = false;
                void Observe(string stage) => lifecycle.AppendLine($"{stage}: attempts={attempts}, admit={admit}, {toast.TestPresentationState}");
                void ObserveLoaded(object sender, RoutedEventArgs args) { loadedCompleted = true; Observe("Loaded subscriber after control handler"); }
                void ObserveUnloaded(object sender, RoutedEventArgs args) { unloadedCompleted = true; Observe("Unloaded subscriber after control handler"); }
                toast.Loaded += ObserveLoaded;
                toast.Unloaded += ObserveUnloaded;
                try
                {
                    Observe("before removal");
                    parent.Children.Remove(toast);
                    Observe("after removal");
                    await UntilAsync(() => unloadedCompleted && !toast.IsLoaded, "The queue fixture actually unloads before a late pump tick.");
                    Observe("after unloaded wait");
                    admit = true;
                    toast.TestQueuePumpTimerTick();
                    Observe("after late unloaded queue tick");
                    Check(!toast.IsOpen && toast.TestTimersStopped, "Unloaded stops pending queue work and ignores a late timer callback. " + lifecycle);
                    parent.Children.Add(toast);
                    Observe("after reattachment");
                    await UntilAsync(() => loadedCompleted && toast.IsLoaded && toast.IsOpen, "Loaded resumes the retained pending admission.");
                    Observe("after loaded admission wait");
                    Check(NotificationDismissTimer(toast).IsEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90),
                        "The resumed queued item starts its requested timeout only on its loaded owner. " + lifecycle);
                }
                finally { toast.Loaded -= ObserveLoaded; toast.Unloaded -= ObserveUnloaded; }
            }
            finally { toast.Opening -= QueueAndVeto; }
        }
        finally { toast.Retire(); parent.Children.Remove(toast); }
    }

    private static async Task VerifyNotificationClosingApprovalAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var parent = (Panel)host.Page.Content;
        var toast = new InAppNotification { AnimationDuration = TimeSpan.FromMinutes(1) };
        parent.Children.Add(toast);
        var closed = 0;
        var kind = InAppNotificationDismissKind.Programmatic;
        toast.Closed += (_, args) => { ++closed; kind = args.DismissKind; };
        try
        {
            toast.Show("timed veto", 60000);
            await UntilAsync(() => toast.IsLoaded, "Closing approval runs on a real loaded notification.");
            toast.TestOpenTimerTick();
            void Veto(object sender, InAppNotificationClosingEventArgs args)
            {
                toast.Dismiss(); // Reentrant dismissal cannot recursively decide Closing.
                args.Cancel = true;
            }
            toast.Closing += Veto;
            toast.TestDismissTimerTick();
            toast.Closing -= Veto;
            Check(toast.IsOpen && toast.Visibility == Visibility.Visible && closed == 0 &&
                NotificationDismissTimer(toast).IsEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(60),
                "A Closing veto preserves the existing timeout instead of stopping or restarting it.");
            toast.TestDismissTimerTick();
            toast.TestCloseTimerTick();
            Check(closed == 1 && kind == InAppNotificationDismissKind.Timeout && !toast.IsOpen && toast.TestTimersStopped,
                "Removing the veto allows the original timed notification to complete one correctly attributed close.");

            foreach (var veto in new[] { false, true })
            {
                toast.Show("unload during approval", 60000);
                var before = closed;
                void Unload(object sender, InAppNotificationClosingEventArgs args)
                {
                    // Invoke the production Unloaded boundary inline: framework
                    // routing may occur inside a Closing subscriber's tree edit.
                    toast.TestUnloadedCallback();
                    Check(closed == before && toast.IsOpen && toast.Visibility == Visibility.Visible,
                        "Unloaded cannot announce Closed while Closing approval is still pending.");
                    args.Cancel = veto;
                }
                toast.Closing += Unload;
                try { toast.TestDismissTimerTick(); }
                finally { toast.Closing -= Unload; }
                toast.TestCloseTimerTick();
                Check(veto
                    ? closed == before && toast.IsOpen && toast.Visibility == Visibility.Visible && toast.TestTimersStopped
                    : closed == before + 1 && kind == InAppNotificationDismissKind.Timeout && !toast.IsOpen && toast.Visibility == Visibility.Collapsed && toast.TestTimersStopped,
                    "Unload during Closing preserves a veto or completes exactly one accepted close with its actual reason.");
                toast.Retire();
            }
            foreach (var veto in new[] { false, true })
            {
                toast.Show("retire during approval", 60000);
                var before = closed;
                void Retire(object sender, InAppNotificationClosingEventArgs args) { toast.Retire(); args.Cancel = veto; }
                toast.Closing += Retire;
                try { toast.TestDismissTimerTick(); }
                finally { toast.Closing -= Retire; }
                toast.TestCloseTimerTick();
                Check(closed == before && !toast.IsOpen && toast.Visibility == Visibility.Collapsed && toast.TestTimersStopped,
                    "Retire supersedes a pending close without an unapproved/stale Closed event or state resurrection.");
            }
            toast.Show("superseded close", 60000);
            var prior = closed;
            void Replace(object sender, InAppNotificationClosingEventArgs args) => toast.Show("new generation", 90000);
            toast.Closing += Replace;
            try { toast.TestDismissTimerTick(); }
            finally { toast.Closing -= Replace; }
            toast.TestCloseTimerTick();
            Check(closed == prior && toast.IsOpen && (string)toast.Content == "new generation" &&
                NotificationDismissTimer(toast).IsEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90),
                "A reentrant Show owns its new generation and timers after the superseded Closing callback returns.");
            toast.Retire();
            toast.StackMode = StackMode.QueueBehind;
            foreach (var vetoNext in new[] { false, true })
            {
                toast.Show("Closing queues A", 60000);
                prior = closed;
                void QueueNext(object sender, InAppNotificationClosingEventArgs args) => toast.Show("Closing queues B", 90000);
                void VetoNext(object sender, InAppNotificationOpeningEventArgs args) => args.Cancel = vetoNext;
                toast.Closing += QueueNext;
                toast.Opening += VetoNext;
                try { toast.TestDismissTimerTick(); }
                finally { toast.Closing -= QueueNext; toast.Opening -= VetoNext; }
                Check(closed == prior && toast.IsOpen && toast.Visibility == Visibility.Visible &&
                    (string)toast.Content == (vetoNext ? "Closing queues A" : "Closing queues B") &&
                    NotificationDismissTimer(toast).IsEnabled &&
                    NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(vetoNext ? 60 : 90),
                    "QueueBehind admission inside Closing keeps a live current item and its correct timer, including a vetoed next Opening.");
                if (vetoNext) toast.TestDismissTimerTick();
                Check((string)toast.Content == "Closing queues B", "Removing the Opening veto still admits the queued reentrant item.");
                toast.TestDismissTimerTick();
                toast.TestCloseTimerTick();
                Check(closed == prior + 1 && !toast.IsOpen && toast.TestTimersStopped,
                    "The reentrant queue closes once and leaves no phantom entry after its final item.");
            }
        }
        finally { toast.Retire(); parent.Children.Remove(toast); }
    }

    private static async Task VerifyNotificationDeferredTimersAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var parent = (Panel)host.Page.Content;
        var toast = new InAppNotification { AnimationDuration = TimeSpan.FromMinutes(1) };
        var opened = 0;
        var closed = 0;
        var lastKind = InAppNotificationDismissKind.Programmatic;
        toast.Opened += (_, _) => ++opened;
        toast.Closed += (_, args) => { ++closed; lastKind = args.DismissKind; };
        async Task UnloadAsync()
        {
            var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Unloaded(object sender, RoutedEventArgs args) => unloaded.TrySetResult();
            toast.Unloaded += Unloaded;
            try { parent.Children.Remove(toast); await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { toast.Unloaded -= Unloaded; }
        }
        async Task LoadAsync()
        {
            var loadedCompleted = false;
            void Loaded(object sender, RoutedEventArgs args) => loadedCompleted = true;
            toast.Loaded += Loaded;
            try
            {
                parent.Children.Add(toast);
                await UntilAsync(() => loadedCompleted && toast.IsLoaded,
                    "The current generation receives its real Loaded callback.");
                Check(NotificationDismissTimer(toast).IsEnabled,
                    "Real Loaded rearms the current generation's timed presentation. " + toast.TestPresentationState);
            }
            finally { toast.Loaded -= Loaded; }
            toast.ApplyTemplate();
            toast.UpdateLayout();
        }
        try
        {
            Check(!host.Page.TestStatusNotificationCreated, "The actual status toast remains lazily unrealized before PostNotification.");
            host.Page.PostNotification("actual lazy status toast", 60000);
            var status = host.Page.TestStatusToast;
            Check(status != null && status.IsOpen, "The production PostNotification realizes and shows its lazy toast immediately.");
            if (!status.IsLoaded) { status.TestOpenTimerTick(); status.TestDismissTimerTick(); }
            await UntilAsync(() => status.IsLoaded && NotificationDismissTimer(status).IsEnabled,
                "The production x:Load=false status toast starts its requested timeout after actual Loaded.");
            status.ApplyTemplate();
            status.UpdateLayout();
            status.TestOpenTimerTick();
            Check(status.TestLastAnnouncement == "actual lazy status toast", "The actual lazy status toast retains its pending announcement.");
            status.TestDismissTimerTick();
            status.TestCloseTimerTick();
            Check(!status.IsOpen && status.TestTimersStopped, "The actual lazy status toast completes Timeout without getting pinned open.");

            toast.Show("shown before Loaded", 60000);
            toast.TestOpenTimerTick();
            toast.TestDismissTimerTick();
            Check(toast.IsOpen && toast.TestTimersStopped && opened == 0 && closed == 0,
                "Pre-Loaded ticks cannot consume the pending Opened/announcement or discard its requested duration.");
            await LoadAsync();
            Check(toast.TestOpenTimerEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(60),
                "First actual Loaded starts both the deferred opening and requested timeout.");
            toast.TestOpenTimerTick();
            Check(opened == 1 && toast.TestLastAnnouncement == "shown before Loaded",
                "Deferred opening raises Opened and its actual UIA announcement once.");
            await UnloadAsync();
            Check(toast.IsOpen && toast.TestTimersStopped, "Transient Unloaded preserves the notification while pausing its timers.");
            await LoadAsync();
            Check(!toast.TestOpenTimerEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(60),
                "Reload resumes the timeout without reopening an already announced generation.");
            toast.TestOpenTimerTick();
            Check(opened == 1, "A reload cannot deliver Opened twice for the same generation.");
            toast.TestDismissTimerTick();
            toast.TestCloseTimerTick();
            Check(closed == 1 && lastKind == InAppNotificationDismissKind.Timeout && toast.TestTimersStopped,
                "The reloaded timed notification still closes exactly once with Timeout.");

            toast.TestLastAnnouncement = null;
            toast.Show("unloaded before Opened", 90000);
            await UnloadAsync();
            toast.TestOpenTimerTick();
            Check(opened == 1 && toast.TestLastAnnouncement == null, "Unloaded opening remains pending without an invisible announcement.");
            await LoadAsync();
            toast.TestOpenTimerTick();
            Check(opened == 2 && toast.TestLastAnnouncement == "unloaded before Opened", "Reload completes the previously pending opening and announcement.");
            toast.Retire();

            toast.StackMode = StackMode.QueueBehind;
            toast.Show("Replace rollback A", 60000);
            toast.Show("Replace rollback B", 90000);
            toast.StackMode = StackMode.Replace;
            void Veto(object sender, InAppNotificationOpeningEventArgs args) => args.Cancel = true;
            toast.Opening += Veto;
            try { toast.Show("rejected replacement C", 0); }
            finally { toast.Opening -= Veto; }
            Check((string)toast.Content == "Replace rollback A" && NotificationDismissTimer(toast).IsEnabled &&
                NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(60),
                "A vetoed replacement restores the current content, queue and unchanged timeout.");
            toast.TestDismissTimerTick();
            Check((string)toast.Content == "Replace rollback B" && toast.IsOpen &&
                NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90),
                "Dismissing after vetoed Replace still advances to the original queued B.");
            toast.TestDismissTimerTick();
            toast.TestCloseTimerTick();
            Check(closed == 2 && toast.TestTimersStopped, "The restored original queue closes after its actual final item.");
        }
        finally { toast.Retire(); parent.Children.Remove(toast); }
    }

    private static async Task<(NotepadsMainPage Page, NotepadsCore Core, SessionService Service, SessionRegistry Registry, Guid Owner)>
        CreateLifetimeWorkspaceAsync(Action releaseOwnership)
    {
        var owner = Guid.NewGuid();
        var registry = new SessionRegistry();
        var service = new SessionService(new SessionScopeData { OwnerId = owner, InstanceId = owner, Kind = SessionScopeData.Secondary },
            SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
        var context = new WindowContext("Lifetime boundary tests", owner, true, owner, Window.Current.Dispatcher,
            service, registry.Register, releaseOwnership);
        var frame = new Frame();
        Check(frame.Navigate(typeof(NotepadsMainPage), new WorkspaceNavigation(context, null)), "The lifetime fixture navigates the production page.");
        var page = (NotepadsMainPage)frame.Content;
        Window.Current.Content = frame;
        Window.Current.Activate();
        await UntilAsync(() => page.TestStartupComplete, "The lifetime workspace completes startup.");
        page.TestController.StopSessionBackup();
        return (page, (NotepadsCore)page.TestCore, service, registry, owner);
    }

    private static async Task VerifyAdmittedWorkAfterRestoreFailureAsync()
    {
        var releases = 0;
        var workspace = await CreateLifetimeWorkspaceAsync(() => releases++);
        var page = workspace.Page;
        var controller = page.TestController;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SessionRecoveryPlan plan = null;
        Task disabling = null, disposal = null;
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        try
        {
            await page.TestSnapshotSettingAsync(true);
            Check(await controller.SaveSessionAsync(), "The admitted-drain fixture owns initialized recovery authority.");
            controller.BeforeRecoveryReset = async () => { entered.TrySetResult(); await release.Task; };
            disabling = page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var lifetime = new RecoverySourceLifetime();
            plan = new SessionRecoveryPlan([], null, 0, workspace.Service.CurrentStamp,
                new List<IDisposable> { SessionScopeLease.AcquireReader(workspace.Owner) }, lifetime);
            controller.TestInstallRetainedPlan(plan);
            controller.TestSetRestoreDrainFailure(new IOException("Injected native recovery-retirement failure."));
            disposal = page.TestDisposeWindowAsync();
            Check(!disposal.IsCompleted && !workspace.Core.TestShutdownDisposed && workspace.Registry.TestParticipantCount == 1,
                "A failed restoration drain cannot dispose its core or unregister while actual admitted reset work still owns the session gate.");
            release.TrySetResult();
            await Task.WhenAll(disabling, disposal).WaitAsync(TimeSpan.FromSeconds(20));
            await page.TestDisposeWindowAsync();
            using var writer = SessionScopeLease.TryAcquireInactiveWriter(workspace.Owner);
            using var readers = SessionScopeLease.TryAcquireExclusiveReaders(workspace.Owner);
            Check(workspace.Registry.TestParticipantCount == 0 && workspace.Core.TestShutdownDisposed &&
                page.TestFailedGraphRetainedCount(controller) == 1 && !lifetime.Disposed && writer == null && readers == null && releases == 0,
                "Failed shutdown finishes admitted work and registry removal while retaining the plan's real reader pin, writer lease and primary ownership.");
        }
        finally
        {
            release.TrySetResult();
            if (disabling != null) await disabling.WaitAsync(TimeSpan.FromSeconds(20));
            if (disposal != null) await disposal.WaitAsync(TimeSpan.FromSeconds(20));
            controller.BeforeRecoveryReset = null;
            plan?.Dispose(); // Only the fixture's injected failure/pin is being retired.
            await page.TestDisposeWindowAsync();
            await workspace.Service.DisposeAsync();
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            Window.Current.Content = null;
        }
    }

    private static async Task VerifyVetoFallbackLifecycleAsync(bool dispose)
    {
        var workspace = await CreateLifetimeWorkspaceAsync(() => { });
        var page = workspace.Page;
        var controller = page.TestController;
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blankEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blankRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> firstClose = null, secondClose = null;
        Task disposal = null;
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        try
        {
            await page.TestSnapshotSettingAsync(true);
            controller.StopSessionBackup();
            workspace.Core.GetSelectedReadyEditor().TypeText("close-veto fallback keeps lifetime 日本語😀");
            controller.BeforeSessionPublication = async () => { publicationEntered.TrySetResult(); await publicationRelease.Task; };
            workspace.Core.BeforeNewDocumentPreparation = async () => { blankEntered.TrySetResult(); await blankRelease.Task; };
            firstClose = page.TestCloseWindowAsync();
            await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            workspace.Core.DeleteTab(workspace.Core.GetSelectedTab());
            controller.BeforeSessionPublication = null;
            publicationRelease.TrySetResult();
            await blankEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(page.IsEnabled && !workspace.Core.IsClosing && !firstClose.IsCompleted,
                "A real roster-changing close veto resumes input while its replacement editor is still preparing.");
            if (dispose) disposal = page.TestDisposeWindowAsync();
            else
            {
                secondClose = page.TestCloseWindowAsync();
                Check(await secondClose.WaitAsync(TimeSpan.FromSeconds(15)), "The newer close independently approves the empty workspace.");
            }
            blankRelease.TrySetResult();
            Check(!await firstClose.WaitAsync(TimeSpan.FromSeconds(20)), "The original close veto settles without accessing a retired/newer close owner.");
            if (dispose) await disposal.WaitAsync(TimeSpan.FromSeconds(20));
            else Check(!controller.IsBackupEnabled && workspace.Core.IsClosing && !page.IsEnabled,
                "An older fallback continuation cannot restart backup or restore input after a newer approved close.");
        }
        finally
        {
            try
            {
                publicationRelease.TrySetResult();
                blankRelease.TrySetResult();
                if (firstClose != null) await firstClose.WaitAsync(TimeSpan.FromSeconds(20));
                if (secondClose != null) await secondClose.WaitAsync(TimeSpan.FromSeconds(20));
                if (disposal != null) await disposal.WaitAsync(TimeSpan.FromSeconds(20));
                controller.BeforeSessionPublication = null;
                workspace.Core.BeforeNewDocumentPreparation = null;
                await page.TestDisposeWindowAsync();
                await workspace.Service.DisposeAsync();
            }
            finally
            {
                ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
                Window.Current.Content = null;
            }
        }
    }

    private static async Task VerifyConsolidationFailureStillExitsAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var exitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var previousExit = NotepadsMainPage.TestApplicationExit;
        var previousConsolidation = NotepadsMainPage.TestWindowConsolidating;
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await host.Page.TestSnapshotSettingAsync(false);
            ApplicationPreferences.ExitWhenLastTabClosed = true;
            NotepadsMainPage.TestApplicationExit = () => exited.TrySetResult();
            NotepadsMainPage.TestWindowConsolidating = () => throw new IOException("Injected OS consolidation failure after complete disposal.");
            host.Core.DeleteTab(host.Core.GetSelectedTab());
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(host.Page.TestViewClosed && ((NotepadsCore)host.Core).TestShutdownDisposed,
                "A throwing consolidation still reaches the exit boundary after the workspace has fully retired.");
        }
        finally
        {
            NotepadsMainPage.TestApplicationExit = previousExit;
            NotepadsMainPage.TestWindowConsolidating = previousConsolidation;
            ApplicationPreferences.ExitWhenLastTabClosed = exitWhenClosed;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
        }
    }

    private static async Task VerifyConcurrentLastTabSnapshotAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var exitWhenClosed = ApplicationPreferences.ExitWhenLastTabClosed;
        var controller = host.Page.TestController;
        var publicationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            ApplicationPreferences.ExitWhenLastTabClosed = false;
            await host.Page.TestSnapshotSettingAsync(true);
            controller.StopSessionBackup();
            var replacement = await host.Core.CreateNewTextEditorAsync("concurrent activation replacement");
            var notices = host.Page.TestBackupFailureNoticeCount;
            controller.BeforeSessionPublication = async () => { publicationEntered.TrySetResult(); await publicationRelease.Task; };
            host.Core.DeleteTab(host.Core.GetSelectedTab());
            await publicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            host.Core.OpenTextEditor(replacement);
            publicationRelease.TrySetResult();
            await UntilAsync(() => !host.Page.TestLastTabCloseInProgress, "The superseded last-tab snapshot finishes.");
            Check(host.Page.TestBackupFailureNoticeCount == notices && host.Core.GetSelectedReadyEditor() == replacement && host.Page.IsEnabled,
                "A successful nonterminal checkpoint with a concurrently supplied tab cannot report a false backup failure.");
        }
        finally
        {
            publicationRelease.TrySetResult();
            controller.BeforeSessionPublication = null;
            ApplicationPreferences.ExitWhenLastTabClosed = exitWhenClosed;
            await host.Page.TestSnapshotSettingAsync(snapshots);
        }
    }

    private static async Task VerifyNotificationOwnerAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var first = new List<string>();
        var second = new List<string>();
        var oldOwner = new NotificationRecorder(first);
        var newOwner = new NotificationRecorder(second);
        try
        {
            NotificationCenter.Instance.SetNotificationDelegate(oldOwner);
            NotificationCenter.Instance.SetNotificationDelegate(newOwner);
            NotificationCenter.Instance.ClearNotificationDelegate(oldOwner);
            NotificationCenter.Instance.PostNotification("newer owner", 0);
            Check(first.Count == 0 && second.Count == 1, "Retiring an older notification owner cannot detach its newer replacement.");
            NotificationCenter.Instance.ClearNotificationDelegate(newOwner);
            NotificationCenter.Instance.PostNotification("retired owner", 0);
            Check(second.Count == 1, "The current notification delegate is released on expected-owner retirement.");
            NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            Check(!host.Page.TestStatusNotificationCreated, "The late-notification fixture begins without realizing its lazy status toast.");
            await host.Page.TestDisposeWindowAsync();
            NotificationCenter.Instance.PostNotification("late static notification", 0);
            host.Page.PostNotification("late direct notification", 0);
            Check(!host.Page.TestStatusNotificationCreated, "Closed pages cannot be retained by the center or realize a new toast on late notification.");
        }
        finally { NotificationCenter.Instance.ClearNotificationDelegate(newOwner); }
    }

    private static async Task VerifyNotificationStateAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var parent = (Panel)host.Page.Content;
        var layer = new Grid();
        var anchor = new TextBox { Text = "keep editor focus" };
        var toast = new InAppNotification { AnimationDuration = TimeSpan.FromMinutes(1) };
        layer.Children.Add(anchor);
        layer.Children.Add(toast);
        parent.Children.Add(layer);
        var closing = 0;
        var closed = 0;
        var lastDismissKind = InAppNotificationDismissKind.Programmatic;
        toast.Closing += (_, _) => closing++;
        toast.Closed += (_, args) => { closed++; lastDismissKind = args.DismissKind; };
        try
        {
            var frame = new LinearDoubleKeyFrame();
            Check(InAppNotification.GetKeyFrameDuration(frame) == TimeSpan.Zero && toast.VerticalOffset == 100.0 && toast.HorizontalOffset == 0.0,
                "Notification attached/default dependency values have their registered runtime types.");
            InAppNotification.SetKeyFrameDuration(frame, TimeSpan.FromSeconds(2));
            Check(frame.KeyTime.TimeSpan == TimeSpan.FromSeconds(2), "The attached duration still updates a real keyframe.");
            AutomationProperties.SetName(toast, "Localized notification name");
            toast.Show("日本語 notification body", 5000);
            await UntilAsync(() => toast.IsLoaded && anchor.IsLoaded, "The notification fixture is loaded.");
            Check(anchor.Focus(FocusState.Programmatic), "The announcement fixture focuses its real text input.");
            var focused = FocusManager.GetFocusedElement();
            Check(ReferenceEquals(focused, anchor), "The actual text input owns keyboard focus before announcement.");
            toast.TestOpenTimerTick();
            Check(ReferenceEquals(focused, FocusManager.GetFocusedElement()) && AutomationProperties.GetName(toast) == "Localized notification name" &&
                toast.TestLastAnnouncement == "日本語 notification body", "A toast announces its localized body without replacing its accessible name or taking focus.");
            toast.Dismiss();
            toast.Dismiss();
            Check(closing == 1 && closed == 0, "Repeated dismissal cannot create another accepted close.");
            toast.TestCloseTimerTick();
            toast.Dismiss();
            toast.TestCloseTimerTick();
            toast.ApplyTemplate();
            Check(closed == 1 && toast.Visibility == Visibility.Collapsed && toast.TestTimersStopped,
                "Closed state is terminal across repeated dismiss/timer callbacks and retemplating.");

            void Reopen(object sender, InAppNotificationClosedEventArgs args) => toast.Show("reopened by Closed", 0);
            toast.Show("close and reopen", 0);
            toast.Closed += Reopen;
            toast.Dismiss();
            toast.TestCloseTimerTick();
            toast.Closed -= Reopen;
            Check(toast.Visibility == Visibility.Visible && (string)toast.Content == "reopened by Closed",
                "A Closed subscriber can reopen without the retired transition collapsing its new notification.");
            toast.Retire();

            void CancelClose(object sender, InAppNotificationClosingEventArgs args) => args.Cancel = true;
            toast.Show("cancel this close", 0);
            var priorClosed = closed;
            toast.Closing += CancelClose;
            toast.Dismiss();
            toast.Closing -= CancelClose;
            toast.TestCloseTimerTick();
            Check(closed == priorClosed && toast.Visibility == Visibility.Visible,
                "Canceling Closing preserves an open notification and cannot produce a later Closed callback.");
            toast.Dismiss();
            toast.TestCloseTimerTick();

            void DismissOpened(object sender, EventArgs args) => toast.Dismiss();
            toast.TestLastAnnouncement = null;
            toast.Opened += DismissOpened;
            toast.Show("retired during Opened", 0);
            toast.TestOpenTimerTick();
            toast.Opened -= DismissOpened;
            Check(toast.TestLastAnnouncement == null, "An Opened subscriber that closes the toast cannot leave a stale accessibility announcement.");
            toast.TestCloseTimerTick();

            toast.StackMode = StackMode.QueueBehind;
            void CancelOpen(object sender, InAppNotificationOpeningEventArgs args) => args.Cancel = true;
            toast.Opening += CancelOpen;
            toast.Show("canceled queue admission", 0);
            toast.Opening -= CancelOpen;
            toast.Show("accepted queue admission", 0);
            Check(toast.Visibility == Visibility.Visible && (string)toast.Content == "accepted queue admission",
                "A canceled queued Opening cannot retain a phantom item that blocks the next notification.");
            toast.Retire();
            toast.Show("first queue item", 0);
            toast.Show("second queue item", 0);
            var priorClosing = closing;
            toast.Dismiss();
            Check((string)toast.Content == "second queue item" && closing == priorClosing,
                "Dismissing a queued item advances content without falsely closing the remaining queue.");
            toast.Dismiss();
            toast.TestCloseTimerTick();
            Check(toast.Visibility == Visibility.Collapsed, "The final queue item completes exactly one terminal close.");
            toast.Show("loaded queue A", 60000);
            Check(toast.IsLoaded, "The queue-advance veto fixture uses a real loaded notification.");
            toast.TestOpenTimerTick();
            toast.Show("loaded queue B", 90000);
            priorClosing = closing;
            priorClosed = closed;
            var currentTimeout = NotificationDismissTimer(toast).Interval;
            toast.Opening += CancelOpen;
            toast.TestDismissTimerTick();
            toast.Opening -= CancelOpen;
            Check((string)toast.Content == "loaded queue A" && toast.Visibility == Visibility.Visible &&
                closing == priorClosing && closed == priorClosed && NotificationDismissTimer(toast).IsEnabled &&
                NotificationDismissTimer(toast).Interval == currentTimeout && currentTimeout == TimeSpan.FromSeconds(60),
                "Vetoing queued B retains visible A, its timeout and both queue entries without emitting close events.");
            toast.TestDismissTimerTick();
            Check((string)toast.Content == "loaded queue B" && closing == priorClosing && closed == priorClosed &&
                NotificationDismissTimer(toast).IsEnabled && NotificationDismissTimer(toast).Interval == TimeSpan.FromSeconds(90),
                "After removing the Opening veto, a later dismissal retries and admits the same queued B.");
            toast.TestDismissTimerTick();
            toast.TestCloseTimerTick();
            Check(closing == priorClosing + 1 && closed == priorClosed + 1 && toast.Visibility == Visibility.Collapsed &&
                lastDismissKind == InAppNotificationDismissKind.Timeout,
                "The retried queue closes exactly once after its final item.");
            toast.Show("queued item vetoes close", 0);
            toast.Closing += CancelClose;
            toast.Dismiss();
            toast.Closing -= CancelClose;
            toast.Show("wait behind vetoed item", 0);
            Check((string)toast.Content == "queued item vetoes close",
                "A canceled final close retains its queue membership so later notifications remain behind it.");
            toast.Dismiss();
            Check((string)toast.Content == "wait behind vetoed item", "The preserved queue still advances after a later dismissal.");
            toast.Retire();

            layer.Children.Remove(toast);
            await UntilAsync(() => !toast.IsLoaded, "The toast unloads before its late timer callback.");
            toast.Show("unloaded timed toast", 5000);
            priorClosing = closing;
            toast.TestDismissTimerTick();
            Check(closing == priorClosing, "A timer callback cannot begin a new close on an unloaded notification.");
            toast.Retire();
            Check(toast.Visibility == Visibility.Collapsed && toast.TestTimersStopped,
                "Permanent owner retirement stops every timer and collapses its toast.");
        }
        finally
        {
            toast.Retire();
            parent.Children.Remove(layer);
        }
    }

    private static async Task VerifyAdmittedSelectionAfterLastTabCloseAsync(StringBuilder log)
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var exitOnLast = ApplicationPreferences.ExitWhenLastTabClosed;
        var workspace = await CreateLifetimeWorkspaceAsync(() => { });
        var page = workspace.Page;
        var core = workspace.Core;
        var controller = page.TestController;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Notepads.Presentation.Controls.TextEditor.ITextEditor candidate = null;
        var previousExit = NotepadsMainPage.TestApplicationExit;
        var unexpectedExits = 0;
        NotepadsMainPage.TestApplicationExit = () => ++unexpectedExits;
        try
        {
            await page.TestSnapshotSettingAsync(true);
            ApplicationPreferences.ExitWhenLastTabClosed = true;
            controller.StopSessionBackup();
            var original = core.GetSelectedTab();
            var sets = (SetsView)page.FindName("Sets");
            await UntilAsync(() => sets != null && sets.IsLoaded && page.TestContainer(original).IsLoaded,
                "The actual strip and its initial item must be loaded before closing the last tab.");
            await page.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            Check(ReferenceEquals(core.GetSelectedTab(), original) && ReferenceEquals(sets.SelectedItem, page.TestContainer(original)),
                "The loaded strip exposes the initial selected tab through its public selection contract.");
            candidate = await core.CreateNewTextEditorAsync("admitted-after-close.txt");
            candidate.TypeText("retained selection after close publication 日本語😀");
            controller.BeforeSessionPublication = async () => { entered.TrySetResult(); await release.Task; };
            core.DeleteTab(original);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(core.IsClosing && page.TestLastTabCloseInProgress && core.GetTabCount() == 0,
                "Actual last-tab close must hold its publication on an already-loaded empty strip.");
            var admitted = new WorkspaceTab(candidate);
            core.OpenTab(admitted, allowWhileClosing: true);
            controller.BeforeSessionPublication = null;
            release.TrySetResult();
            await UntilAsync(() => !page.TestLastTabCloseInProgress && !core.IsClosing && page.IsEnabled,
                "Membership returned during publication, so actual last-tab close must relinquish its close decision.");
            await page.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            await UntilAsync(() => ReferenceEquals(core.GetSelectedReadyEditor(), candidate) && ((FrameworkElement)candidate).IsLoaded,
                "After the close decision settles, the sole admitted document must become usable without an explicit user selection or test SwitchTo.");
            controller.StopSessionBackup();
            Check(await controller.SaveSessionAsync(), "The settled roster must publish an actual checkpoint for its selected document.");
            using var plan = await workspace.Service.DiscoverRecoveryAsync();
            Check(unexpectedExits == 0 && plan.SelectedEditorId == admitted.Id && candidate.GetText() == "retained selection after close publication 日本語😀",
                "The actual saved checkpoint and usable sole document must retain the admitted identity and exact text.");
            log.AppendLine("PASS: a document admitted while last-tab close publication is held becomes selected and usable after close settlement, with exact text and selected identity in the saved checkpoint.");
        }
        finally
        {
            controller.BeforeSessionPublication = null;
            release.TrySetResult();
            await UntilAsync(() => !page.TestLastTabCloseInProgress, "The selection regression must release its actual last-tab close before disposal.");
            if (candidate != null && core.GetTab(candidate) == null) await core.DiscardUnattachedEditorAsync(candidate);
            await page.TestDisposeWindowAsync();
            await workspace.Service.DisposeAsync();
            NotepadsMainPage.TestApplicationExit = previousExit;
            ApplicationPreferences.ExitWhenLastTabClosed = exitOnLast;
            ApplicationPreferences.IsSessionSnapshotEnabled = snapshots;
            Window.Current.Content = null;
            await NotepadsEditorTests.SessionTestProtocol.CleanupAsync(workspace.Owner);
        }
    }
}
