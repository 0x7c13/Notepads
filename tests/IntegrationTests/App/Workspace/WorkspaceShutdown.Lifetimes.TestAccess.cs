// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Features.Sessions.Recovery;
using Notepads.Presentation.Workspace;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Notepads.Composition
{
    internal sealed partial class SessionRegistry
    {
        internal int TestParticipantCount => _participants.Count;
    }
}

namespace Notepads.Presentation.Workspace
{
    public sealed partial class NotepadsCore
    {
        internal bool TestShutdownDisposed => _disposed;
    }

    internal sealed partial class SessionController
    {
        internal object TestRestorationLifetime => _restoreLifetime;
        internal bool TestRestorationPaused => _restorationPaused;
        internal Func<CancellationToken, Task<bool>> TestCheckpointYield;
        partial void OverrideRestorationCheckpointYield(ref Func<CancellationToken, Task<bool>> yield)
        {
            if (TestCheckpointYield != null) yield = TestCheckpointYield;
        }
        internal Task TestStartCheckpointAsync()
        {
            if (!_restoreCheckpointWork.IsCompleted) throw new InvalidOperationException("The checkpoint fixture must start with an idle stored task.");
            IsBackupEnabled = true;
            _restoreCheckpointRequested = true;
            return _restoreCheckpointWork = FlushRestorationCheckpointsAsync();
        }
        internal void TestInstallRetainedPlan(SessionRecoveryPlan plan)
        {
            if (_restorePlan != null) throw new System.InvalidOperationException("The fixture must begin after its empty restore plan retires.");
            _restorePlan = plan;
        }
    }
}

namespace Notepads.Presentation.Views.MainPage
{
    public sealed partial class NotepadsMainPage
    {
        internal bool TestStatusNotificationCreated => StatusNotification != null;
        internal Notepads.Controls.InAppNotification TestStatusToast => StatusNotification;
        internal long TestBackupFailureNoticeCount => _sessionBackupFailureNotificationCount;
        internal void TestRestorationFailureEvent(object sender = null, bool lastTabClosing = false)
        {
            var previous = _isLastTabCloseInProgress;
            try
            {
                _isLastTabCloseInProgress = lastTabClosing;
                OnRestorationBackupFailed(sender ?? _sessionManager, EventArgs.Empty);
            }
            finally { _isLastTabCloseInProgress = previous; }
        }
        internal int TestFailedGraphRetainedCount(ISessionController sessions)
        {
            var count = 0;
            foreach (var retired in FailedWorkspaceRetirements)
                if (ReferenceEquals(retired.Sessions, sessions) && ReferenceEquals(retired.Core, _notepadsCore) && ReferenceEquals(retired.Context, _context)) ++count;
            return count;
        }
    }
}

namespace Notepads.Controls
{
    public partial class InAppNotification
    {
        internal string TestLastAnnouncement;
        internal int TestAnnouncementCount;
        partial void NotificationAnnounced(string message) { TestLastAnnouncement = message; ++TestAnnouncementCount; }
        internal void TestOpenTimerTick() => OpenAnimationTimer_Tick(this, null);
        internal void TestCloseTimerTick() => ClosingAnimationTimer_Tick(this, null);
        internal void TestDismissTimerTick() => DismissTimer_Tick(this, null);
        internal bool TestTimersStopped => !_openAnimationTimer.IsEnabled && !_closingAnimationTimer.IsEnabled && !_dismissTimer.IsEnabled && !_queuePumpTimer.IsEnabled;
        internal bool TestQueuePumpScheduled => _queuePumpTimer.IsEnabled;
        internal void TestQueuePumpTimerTick() => QueuePumpTimer_Tick(this, null);
        internal bool TestOpenTimerEnabled => _openAnimationTimer.IsEnabled;
        internal void TestUnloadedCallback() => Notification_Unloaded(this, null);
        internal string TestPresentationState =>
            $"loaded={IsLoaded}, state={_state}, generation={_generation}, duration={_currentDuration}, visibility={Visibility}, " +
            $"content={Content}, displayed={_displayedNotification?.Content}, queueCount={_stackedNotificationOptions.Count}, " +
            $"pendingIndex={PendingNotificationIndex}, pending={HasPendingNotification}, " +
            $"openPending={_openPending}, openedRaised={_openedRaised}, " +
            $"openTimer={_openAnimationTimer.IsEnabled}/{_openAnimationTimer.Interval.TotalMilliseconds}, " +
            $"dismissTimer={_dismissTimer.IsEnabled}/{_dismissTimer.Interval.TotalMilliseconds}, " +
            $"closeTimer={_closingAnimationTimer.IsEnabled}/{_closingAnimationTimer.Interval.TotalMilliseconds}, " +
            $"pumpTimer={_queuePumpTimer.IsEnabled}/{_queuePumpGeneration}, " +
            $"showDepth={_showDepth}, retireDepth={_retireDepth}, advancing={_advancingQueue}, pumping={_pumpingQueue}";
    }
}

namespace Notepads.Presentation.Controls.TextEditor
{
    public sealed partial class TextEditor
    {
        internal bool TestPollingActive => _fileStatusCheckerCancellationTokenSource is { IsCancellationRequested: false };
        internal void TestLoadedCallback() => TextEditor_Loaded(this, null);
        internal string TestPresentationState =>
            $"loaded={IsLoaded}, enabled={IsEnabled}, nativeLoaded={TextEditorCore.IsLoaded}, nativeEnabled={TextEditorCore.IsEnabled}, " +
            $"polling={TestPollingActive}, disposed={_disposed}, cachedHidden={_cachedPresentationHidden}, " +
            $"loadPending={_presentationLoadPending}, activated={_presentationActivated}, " +
            $"logPending={_presentationLogPending}, logHandled={_presentationLogHandled}";
    }
}
