// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Helpers;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage
{
    private enum SnapshotSettingNotificationPolicy { Automatic, UserAction, AlreadyReported }

    private sealed record SnapshotSettingRequest(long Generation, SessionSnapshotSetting Setting,
        SnapshotSettingNotificationPolicy NotificationPolicy);

    private SnapshotSettingRequest _snapshotSettingRequest = new(0, default, SnapshotSettingNotificationPolicy.Automatic);
    private bool _snapshotSettingRunning;
    private Task _snapshotSettingTask = Task.CompletedTask;
    private CancellationTokenSource _snapshotDisableCancellation;
    private int _snapshotClosePreparations;
    private bool _snapshotSettingDeferred;
    private bool _snapshotSettingRetryPending;
    private bool HasPendingSnapshotSetting => _snapshotSettingRunning || _snapshotSettingDeferred;
    private bool SnapshotSettingOwnsBackup => HasPendingSnapshotSetting || _snapshotSettingRetryPending;
    private bool CanApplySnapshotSetting => !_viewClosed &&
        (_snapshotClosePreparations != 0 || (!_isAppClosing && !_isLastTabCloseInProgress));
    private bool? _sessionBackupWindowActive;
    private bool _snapshotActivationRefreshPending;
    internal Func<Task> BeforeSnapshotSettingCheckpoint { get; set; }

    private void UpdateSessionBackupForActivation(bool active)
    {
        _sessionBackupWindowActive = active;
        if (!active) _snapshotActivationRefreshPending = false;
        else if (_isAppClosing || _isLastTabCloseInProgress) _snapshotActivationRefreshPending = true;
        else
        {
            _snapshotActivationRefreshPending = false;
            if (TryRefreshSessionSnapshotSetting(out var changed) && (changed || _snapshotSettingRetryPending))
                _ = ApplySessionSnapshotSettingAsync(SnapshotSettingNotificationPolicy.Automatic);
        }
        ReconcileSessionBackupTimer();
    }

    private void ReconcileSessionBackupTimer()
    {
        try
        {
            if (_viewClosed)
            {
                _sessionManager?.StopSessionBackup();
                return;
            }
            var active = _sessionBackupWindowActive ??
                _window.CoreWindow.ActivationMode == Windows.UI.Core.CoreWindowActivationMode.ActivatedInForeground;
            if (!_isAppClosing && !_isLastTabCloseInProgress && !HasPendingSnapshotSetting && !_snapshotSettingRetryPending && active &&
                ApplicationPreferences.IsSessionSnapshotEnabled && SessionController.IsBackupEnabled)
                SessionController.StartSessionBackup();
            else SessionController.StopSessionBackup();
        }
        catch (Exception error) { FailSnapshotSetting(error, SnapshotSettingNotificationPolicy.Automatic); }
    }

    private bool TryRefreshSessionSnapshotSetting(out bool changed,
        SnapshotSettingNotificationPolicy notificationPolicy = SnapshotSettingNotificationPolicy.Automatic)
    {
        try { changed = ApplicationPreferences.RefreshSessionSnapshotSetting(); return true; }
        catch (Exception error)
        {
            changed = false;
            FailSnapshotSetting(error, notificationPolicy);
            return false;
        }
    }

    private bool TryPeekSessionSnapshotEnabled(out bool enabled)
    {
        try { enabled = ApplicationPreferences.PeekSessionSnapshotEnabled(); return true; }
        catch (Exception error)
        {
            enabled = false;
            FailSnapshotSetting(error, SnapshotSettingNotificationPolicy.Automatic);
            return false;
        }
    }

    private void FailSnapshotSetting(Exception error, SnapshotSettingNotificationPolicy notificationPolicy)
    {
        LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Session snapshot setting could not be reconciled: {error}");
        // Unreadable intent or a failed rollback cannot authorize another capture.
        // Keep the latest cached revision intact and wait for a later request or
        // activation; persistent storage faults must not create a retry loop.
        if (_sessionManager != null)
        {
            _sessionManager.IsBackupEnabled = false;
            _sessionManager.StopSessionBackup();
        }
        var failingWorkerRunning = _snapshotSettingRunning;
        _snapshotSettingRetryPending = true;
        try
        {
            if (!_viewClosed) ReportSnapshotSettingFailure(notificationPolicy);
        }
        catch (Exception notificationError)
        {
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Could not report session snapshot failure: {notificationError}");
        }
        finally
        {
            // An exiting worker cannot consume a choice queued by its notice.
            // If no worker owned the failure, however, that notice can already
            // have started a new worker; do not overwrite its retry ownership.
            if (failingWorkerRunning) _snapshotSettingRetryPending = true;
        }
    }

    private void ResumeSessionBackupAfterClose(bool snapshotEnabledOnClose)
    {
        // The released close lease may already have started the latest request,
        // or hit a storage fault. Neither permits this cleanup to restore stale
        // authority or retry/report the same failure again on this UI turn.
        if (SnapshotSettingOwnsBackup) { ReconcileSessionBackupTimer(); return; }
        SessionController.IsBackupEnabled = snapshotEnabledOnClose && ApplicationPreferences.IsSessionSnapshotEnabled;
        // Releasing the close lease may already have resumed a deferred request.
        // Preserve its policy unless a real refresh observes a newer intent.
        var refresh = _snapshotActivationRefreshPending ||
            !HasPendingSnapshotSetting && snapshotEnabledOnClose && !ApplicationPreferences.IsSessionSnapshotEnabled;
        _snapshotActivationRefreshPending = false;
        if (refresh)
        {
            // A real activation deferred by the modal decision still owns its
            // refresh. A close-only ON also needs its first checkpoint before
            // editing resumes. An unactivated close-only OFF keeps its delta.
            if (!TryRefreshSessionSnapshotSetting(out var changed)) return;
            if (changed || _snapshotSettingRetryPending || !HasPendingSnapshotSetting && snapshotEnabledOnClose != ApplicationPreferences.IsSessionSnapshotEnabled)
                _ = RequestSnapshotSettingAsync(SnapshotSettingNotificationPolicy.Automatic);
        }
        ReconcileSessionBackupTimer();
    }

    private async Task<bool?> SettleSnapshotSettingForCloseAsync(Task waitBeforeSettle = null)
    {
        // A new close is a bounded retry boundary. Cleanup of that same close
        // never retries a fault; a later close may retry even without activation.
        var retryAtEntry = _snapshotSettingRetryPending;
        ++_snapshotClosePreparations;
        try
        {
            if (waitBeforeSettle != null) await waitBeforeSettle;
            if (retryAtEntry && _snapshotSettingRetryPending && !HasPendingSnapshotSetting)
            {
                if (!TryRefreshSessionSnapshotSetting(out _)) return null;
                await RequestSnapshotSettingAsync(SnapshotSettingNotificationPolicy.Automatic);
                if (_snapshotSettingRetryPending) return null;
            }
            while (!_viewClosed && HasPendingSnapshotSetting)
            {
                if (_snapshotSettingDeferred)
                    ResumeDeferredSnapshotSetting();
                else
                {
                    if (!TryRefreshSessionSnapshotSetting(out var changed)) return null;
                    if (changed) _ = RequestSnapshotSettingAsync(SnapshotSettingNotificationPolicy.Automatic);
                }
                if (_snapshotSettingRetryPending) return null;
                if (!_snapshotSettingRunning) break;
                await _snapshotSettingTask;
                if (_snapshotSettingRetryPending) return null;
            }
            if (_viewClosed || _snapshotSettingRetryPending) return null;
            // A close-only peek preserves the delta owned by a later real
            // activation/background refresh and never demand-loads documents.
            if (!TryPeekSessionSnapshotEnabled(out var enabled)) return null;
            SessionController.IsBackupEnabled = enabled;
            if (!enabled) SessionController.StopSessionBackup();
            return enabled;
        }
        finally { --_snapshotClosePreparations; }
    }

    private Task ApplySessionSnapshotSettingAsync(SnapshotSettingNotificationPolicy notificationPolicy) =>
        Dispatcher.HasThreadAccess ? RequestSnapshotSettingAsync(notificationPolicy) :
            Dispatcher.CallOnUIThreadAsync(() => RequestSnapshotSettingAsync(notificationPolicy));

    private Task RequestSnapshotSettingAsync(SnapshotSettingNotificationPolicy notificationPolicy)
    {
        if (_viewClosed || (!CanApplySnapshotSetting && _restorationPauseCount == 0)) return Task.CompletedTask;
        _snapshotSettingRetryPending = false;
        _snapshotSettingRequest = new(_snapshotSettingRequest.Generation + 1,
            ApplicationPreferences.CurrentSessionSnapshotSetting, notificationPolicy);
        _snapshotDisableCancellation?.Cancel();
        if (_restorationPauseCount != 0)
        {
            // A modal tab-close decision owns the pause. Retain the new revision
            // without starting a reset that would be rejected by that pause.
            _snapshotSettingDeferred = true;
            if (!_snapshotSettingRequest.Setting.Enabled)
            {
                SessionController.IsBackupEnabled = false;
                SessionController.StopSessionBackup();
            }
            return Task.CompletedTask;
        }
        _snapshotSettingDeferred = false;
        if (!_snapshotSettingRunning)
        {
            _snapshotSettingRunning = true;
            // The task observed by close/background callers owns the whole
            // worker, including rollback, refresh and terminal timer cleanup.
            _snapshotSettingTask = ConvergeSnapshotSettingAsync();
        }
        return _snapshotSettingTask;
    }

    private void ResumeDeferredSnapshotSetting()
    {
        if (!_snapshotSettingDeferred || _restorationPauseCount != 0 || !CanApplySnapshotSetting) return;
        var deferred = _snapshotSettingRequest;
        if (!TryRefreshSessionSnapshotSetting(out _))
        {
            _snapshotSettingDeferred = false;
            return;
        }
        // The resumed revision owns its notification policy. Another process's
        // newer intent cannot inherit an earlier user's permission to show a dialog.
        _ = RequestSnapshotSettingAsync(ApplicationPreferences.CurrentSessionSnapshotSetting == deferred.Setting
            ? deferred.NotificationPolicy : SnapshotSettingNotificationPolicy.Automatic);
    }

    private async Task ConvergeSnapshotSettingAsync()
    {
        var request = _snapshotSettingRequest;
        var failuresAtEntry = _sessionBackupFailureNotificationCount;
        try
        {
            // Coalesce requests arriving in this presentation turn before I/O.
            await Task.Yield();
            long applied = 0;
            while (CanApplySnapshotSetting && applied != _snapshotSettingRequest.Generation)
            {
                request = _snapshotSettingRequest;
                failuresAtEntry = _sessionBackupFailureNotificationCount;
                var generation = request.Generation;
                var setting = request.Setting;
                var enabled = setting.Enabled;
                CancellationTokenSource disabling = null;
                try
                {
                    SessionController.IsBackupEnabled = enabled;
                    if (enabled)
                    {
                        // An earlier OFF may already have committed a new epoch.
                        // Complete the latest ON with a checkpoint in that epoch.
                        if (BeforeSnapshotSettingCheckpoint != null) await BeforeSnapshotSettingCheckpoint();
                        var saved = await SessionController.SaveSessionAsync();
                        if (!saved && IsCurrentSnapshotRequest(generation))
                            ReportSnapshotSettingFailure(request.NotificationPolicy);
                    }
                    else
                    {
                        SessionController.StopSessionBackup();
                        disabling = CancellationTokenSource.CreateLinkedTokenSource(_activationLifetime.Token);
                        _snapshotDisableCancellation = disabling;
                        await SessionController.ClearSessionDataAsync(disabling.Token);
                    }
                }
                catch (OperationCanceledException) when (disabling?.IsCancellationRequested == true &&
                    !IsCurrentSnapshotRequest(generation)) { }
                catch (Exception error)
                {
                    LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Could not apply session snapshot setting: {error}");
                    if (IsCurrentSnapshotRequest(generation))
                    {
                        // Refuse an unsafe OFF, but never roll back a newer choice.
                        if (enabled)
                        {
                            ReportSnapshotSettingFailure(request.NotificationPolicy);
                        }
                        else
                        {
                            var restored = ApplicationPreferences.TryRestoreSessionSnapshotSetting(setting);
                            if (restored) ReportSnapshotSettingFailure(request.NotificationPolicy);
                            if (ApplicationPreferences.CurrentSessionSnapshotSetting != setting)
                                _ = RequestSnapshotSettingAsync(restored ? SnapshotSettingNotificationPolicy.AlreadyReported :
                                    SnapshotSettingNotificationPolicy.Automatic);
                        }
                    }
                }
                finally
                {
                    if (ReferenceEquals(_snapshotDisableCancellation, disabling)) _snapshotDisableCancellation = null;
                    disabling?.Dispose();
                }
                applied = generation;
                if (CanApplySnapshotSetting)
                {
                    var policy = failuresAtEntry == _sessionBackupFailureNotificationCount
                        ? SnapshotSettingNotificationPolicy.Automatic : SnapshotSettingNotificationPolicy.AlreadyReported;
                    if (!TryRefreshSessionSnapshotSetting(out var changed, policy)) return;
                    if (changed) _ = RequestSnapshotSettingAsync(SnapshotSettingNotificationPolicy.Automatic);
                }
            }
        }
        catch (Exception error)
        {
            // A failed rollback cannot establish that its durable revision is
            // still current, so report it without lending the old user's dialog
            // policy to a possible newer external intent.
            var policy = failuresAtEntry != _sessionBackupFailureNotificationCount
                ? SnapshotSettingNotificationPolicy.AlreadyReported : SnapshotSettingNotificationPolicy.Automatic;
            FailSnapshotSetting(error, policy);
        }
        finally
        {
            _snapshotSettingRunning = false;
            ReconcileSessionBackupTimer();
        }
    }

    private bool IsCurrentSnapshotRequest(long generation) =>
        CanApplySnapshotSetting && generation == _snapshotSettingRequest.Generation;

    private void ReportSnapshotSettingFailure(SnapshotSettingNotificationPolicy notificationPolicy)
    {
        if (notificationPolicy != SnapshotSettingNotificationPolicy.AlreadyReported)
            ShowSessionBackupFailureNotification(notificationPolicy == SnapshotSettingNotificationPolicy.UserAction);
    }
}
