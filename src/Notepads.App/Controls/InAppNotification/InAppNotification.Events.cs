// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.
// Source: https://github.com/windows-toolkit/WindowsCommunityToolkit/tree/master/Microsoft.Toolkit.Uwp.UI.Controls/InAppNotification


using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;

namespace Notepads.Controls;

/// <summary>
/// In App Notification defines a control to show local notification in the app.
/// </summary>
public partial class InAppNotification
{
    /// <summary>
    /// Event raised when the notification is opening
    /// </summary>
    public event InAppNotificationOpeningEventHandler Opening;

    /// <summary>
    /// Event raised when the notification is opened
    /// </summary>
    public event EventHandler Opened;

    /// <summary>
    /// Event raised when the notification is closing
    /// </summary>
    public event InAppNotificationClosingEventHandler Closing;

    /// <summary>
    /// Event raised when the notification is closed
    /// </summary>
    public event InAppNotificationClosedEventHandler Closed;

    private AutomationPeer peer;

    private void DismissButton_Click(object sender, RoutedEventArgs e)
    {
        Dismiss(InAppNotificationDismissKind.User);
    }

    private void DismissTimer_Tick(object sender, object e)
    {
        if (!IsLoaded) { _dismissTimer.Stop(); return; }
        Dismiss(InAppNotificationDismissKind.Timeout);
    }

    private void OpenAnimationTimer_Tick(object sender, object e)
    {
        lock (_openAnimationTimer)
        {
            _openAnimationTimer.Stop();
            if (!IsLoaded || _state != NotificationState.Open || !_openPending) return;
            var generation = _generation;
            if (!_openedRaised)
            {
                _openedRaised = true;
                Opened?.Invoke(this, EventArgs.Empty);
            }
            if (!IsLoaded || _state != NotificationState.Open || generation != _generation) return;
            _openPending = false;
            peer = FrameworkElementAutomationPeer.CreatePeerForElement(ContentTemplateRoot ?? this);
            if (Content?.GetType() == typeof(string))
            {
                AutomateTextNotification(Content.ToString());
            }
        }
    }

    private void AutomateTextNotification(string message)
    {
        if (peer != null)
        {
            NotificationAnnounced(message);
            peer.RaiseNotificationEvent(
                AutomationNotificationKind.Other,
                AutomationNotificationProcessing.ImportantMostRecent,
                message,
                Guid.NewGuid().ToString());
        }
    }

    partial void NotificationAnnounced(string message);

    private void ClosingAnimationTimer_Tick(object sender, object e)
    {
        CompleteClose();
    }

    private void CompleteClose()
    {
        lock (_closingAnimationTimer)
        {
            if (_state != NotificationState.Closing) return;
            // Retire first: a Closed subscriber may unload or reopen the control.
            ++_generation;
            _closingAnimationTimer.Stop();
            var dismissKind = _lastDismissKind;
            _state = NotificationState.Closed;
            _currentDuration = 0;
            _openPending = false;
            _openedRaised = false;
            _displayedNotification = null;
            Visibility = Visibility.Collapsed;
            Closed?.Invoke(this, new InAppNotificationClosedEventArgs(dismissKind));
            PumpIdleQueue();
        }
    }
}
