// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.
// Source: https://github.com/windows-toolkit/WindowsCommunityToolkit/tree/master/Microsoft.Toolkit.Uwp.UI.Controls/InAppNotification


using System;
using System.Collections.Generic;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Notepads.Controls;

/// <summary>
/// In App Notification defines a control to show local notification in the app.
/// </summary>
[TemplateVisualState(Name = StateContentVisible, GroupName = GroupContent)]
[TemplateVisualState(Name = StateContentCollapsed, GroupName = GroupContent)]
[TemplatePart(Name = DismissButtonPart, Type = typeof(Button))]
public partial class InAppNotification : ContentControl
{
    private enum NotificationState { Closed, Open, Closing }
    private NotificationState _state;
    internal bool IsOpen => _state == NotificationState.Open;
    private long _generation;
    private bool _advancingQueue;
    private bool _pumpingQueue;
    private int _showDepth;
    private int _retireDepth;
    private long _queuePumpGeneration;
    private bool _closingPending;
    private int _currentDuration;
    private bool _openPending;
    private bool _openedRaised;
    private InAppNotificationDismissKind _lastDismissKind;
    private readonly DispatcherTimer _openAnimationTimer = new();
    private readonly DispatcherTimer _closingAnimationTimer = new();
    private readonly DispatcherTimer _dismissTimer = new();
    private readonly DispatcherTimer _queuePumpTimer = new();
    private Button _dismissButton;
    //private VisualStateGroup _visualStateGroup;
    private readonly List<NotificationOptions> _stackedNotificationOptions = new();
    private NotificationOptions _displayedNotification;
    private int PendingNotificationIndex => _stackedNotificationOptions.Count != 0 &&
        ReferenceEquals(_stackedNotificationOptions[0], _displayedNotification) ? 1 : 0;
    private bool HasPendingNotification => _stackedNotificationOptions.Count > PendingNotificationIndex;

    /// <summary>
    /// Initializes a new instance of the <see cref="InAppNotification"/> class.
    /// </summary>
    public InAppNotification()
    {
        DefaultStyleKey = typeof(InAppNotification);
        DefaultStyleResourceUri = new Uri("ms-appx:///Controls/Themes/Generic.xaml");
        Visibility = Visibility.Collapsed;

        _dismissTimer.Tick += DismissTimer_Tick;
        _openAnimationTimer.Tick += OpenAnimationTimer_Tick;
        _closingAnimationTimer.Tick += ClosingAnimationTimer_Tick;
        _queuePumpTimer.Tick += QueuePumpTimer_Tick;
        Unloaded += Notification_Unloaded;
        Loaded += Notification_Loaded;
    }

    private void Notification_Loaded(object sender, RoutedEventArgs args)
    {
        PumpIdleQueue();
        ArmPresentationTimers();
    }

    private void ArmPresentationTimers()
    {
        if (!IsLoaded || _state != NotificationState.Open) return;
        if (_openPending && !_openAnimationTimer.IsEnabled)
        {
            _openAnimationTimer.Interval = AnimationDuration;
            _openAnimationTimer.Start();
        }
        if (_currentDuration > 0 && !_dismissTimer.IsEnabled)
        {
            _dismissTimer.Interval = TimeSpan.FromMilliseconds(_currentDuration);
            _dismissTimer.Start();
        }
    }

    private void Notification_Unloaded(object sender, RoutedEventArgs args)
    {
        _openAnimationTimer.Stop();
        _dismissTimer.Stop();
        _queuePumpTimer.Stop();
        peer = null;
        // Unloading retires animation, not a close awaiting approval. Owners
        // receive Closed only after their Closing decision has been accepted.
        CompleteClose();
    }

    /// <inheritdoc />
    protected override void OnApplyTemplate()
    {
        if (_dismissButton != null)
        {
            _dismissButton.Click -= DismissButton_Click;
        }

        _dismissButton = (Button)GetTemplateChild(DismissButtonPart);
        //_visualStateGroup = (VisualStateGroup)GetTemplateChild(GroupContent);

        if (_dismissButton != null)
        {
            _dismissButton.Visibility = ShowDismissButton ? Visibility.Visible : Visibility.Collapsed;
            _dismissButton.Click += DismissButton_Click;
        }

        if (_state == NotificationState.Open)
        {
            VisualStateManager.GoToState(this, StateContentVisible, true);
        }
        else
        {
            VisualStateManager.GoToState(this, StateContentCollapsed, true);
        }

        base.OnApplyTemplate();
    }

    /// <summary>
    /// Show notification using the current template
    /// </summary>
    /// <param name="duration">Displayed duration of the notification in ms (less or equal 0 means infinite duration)</param>
    public void Show(int duration = 0)
    {
        var wasOpen = _state == NotificationState.Open;
        if (TryShow(duration) && !wasOpen) _displayedNotification = null;
    }

    private bool TryShow(int duration)
    {
        lock (_openAnimationTimer)
            lock (_closingAnimationTimer)
                lock (_dismissTimer)
                {
                    var generation = _generation;
                    var eventArgs = new InAppNotificationOpeningEventArgs();
                    Opening?.Invoke(this, eventArgs);

                    if (eventArgs.Cancel || generation != _generation)
                    {
                        return false;
                    }

                    generation = ++_generation;
                    _openAnimationTimer.Stop();
                    _closingAnimationTimer.Stop();
                    _dismissTimer.Stop();
                    _queuePumpTimer.Stop();
                    _state = NotificationState.Open;
                    _currentDuration = duration;
                    _openPending = true;
                    _openedRaised = false;
                    Visibility = Visibility.Visible;
                    if (generation != _generation || _state != NotificationState.Open) return false;
                    VisualStateManager.GoToState(this, StateContentVisible, true);
                    if (generation != _generation || _state != NotificationState.Open) return false;

                    ArmPresentationTimers();
                    return true;
                }
    }

    /// <summary>
    /// Show notification using text as the content of the notification
    /// </summary>
    /// <param name="text">Text used as the content of the notification</param>
    /// <param name="duration">Displayed duration of the notification in ms (less or equal 0 means infinite duration)</param>
    public void Show(string text, int duration = 0)
    {
        var notificationOptions = new NotificationOptions
        {
            Duration = duration,
            Content = text
        };
        Show(notificationOptions);
    }

    /// <summary>
    /// Show notification using UIElement as the content of the notification
    /// </summary>
    /// <param name="element">UIElement used as the content of the notification</param>
    /// <param name="duration">Displayed duration of the notification in ms (less or equal 0 means infinite duration)</param>
    public void Show(UIElement element, int duration = 0)
    {
        var notificationOptions = new NotificationOptions
        {
            Duration = duration,
            Content = element
        };
        Show(notificationOptions);
    }

    /// <summary>
    /// Show notification using DataTemplate as the content of the notification
    /// </summary>
    /// <param name="dataTemplate">DataTemplate used as the content of the notification</param>
    /// <param name="duration">Displayed duration of the notification in ms (less or equal 0 means infinite duration)</param>
    public void Show(DataTemplate dataTemplate, int duration = 0)
    {
        var notificationOptions = new NotificationOptions
        {
            Duration = duration,
            Content = dataTemplate
        };
        Show(notificationOptions);
    }

    /// <summary>
    /// Dismiss the notification
    /// </summary>
    public void Dismiss()
    {
        Dismiss(InAppNotificationDismissKind.Programmatic);
    }

    /// <summary>
    /// Dismiss the notification
    /// </summary>
    /// <param name="dismissKind">Kind of action that triggered dismiss event</param>
    private void Dismiss(InAppNotificationDismissKind dismissKind)
    {
        lock (_openAnimationTimer)
            lock (_closingAnimationTimer)
                lock (_dismissTimer)
                {
                    if (_state == NotificationState.Open)
                    {
                        if (_advancingQueue || _closingPending) return;

                        // Continue to display notification if on remaining stacked notification
                        if (HasPendingNotification)
                        {
                            AdvanceQueue();
                            return;
                        }

                        var generation = _generation;
                        var closingEventArgs = new InAppNotificationClosingEventArgs(dismissKind);
                        _closingPending = true;
                        try { Closing?.Invoke(this, closingEventArgs); }
                        finally { _closingPending = false; }

                        // Approval is transactional. Unload can stop timers, and
                        // a reentrant Show/Retire supersedes this request entirely.
                        if (generation != _generation || _state != NotificationState.Open || closingEventArgs.Cancel) return;
                        // QueueBehind Show inside Closing need not change the
                        // generation. It still retains a visible next item.
                        if (HasPendingNotification)
                        {
                            AdvanceQueue();
                            return;
                        }
                        generation = ++_generation;
                        _lastDismissKind = dismissKind;
                        _state = NotificationState.Closing;
                        _currentDuration = 0;
                        _openPending = false;
                        _dismissTimer.Stop();
                        _openAnimationTimer.Stop();
                        _closingAnimationTimer.Stop();

                        _stackedNotificationOptions.Remove(_displayedNotification);
                        _displayedNotification = null;
                        VisualStateManager.GoToState(this, StateContentCollapsed, true);
                        if (generation != _generation || _state != NotificationState.Closing) return;

                        if (!IsLoaded) CompleteClose();
                        else
                        {
                            _closingAnimationTimer.Interval = AnimationDuration;
                            _closingAnimationTimer.Start();
                        }
                    }
                }
    }

    private void AdvanceQueue()
    {
        var current = _displayedNotification;
        var next = _stackedNotificationOptions[PendingNotificationIndex];
        _advancingQueue = true;
        try
        {
            // A veto keeps the current item and its existing timers. A
            // reentrant Show may own a different queue after Opening.
            if (TryShowContent(next) && ReferenceEquals(_displayedNotification, next))
                _stackedNotificationOptions.Remove(current);
        }
        finally
        {
            _advancingQueue = false;
            PumpIdleQueue();
        }
    }

    private void PumpIdleQueue(bool allowUnloaded = false)
    {
        if ((!IsLoaded && !allowUnloaded) || _showDepth != 0 || _retireDepth != 0 || _advancingQueue || _pumpingQueue ||
            _state == NotificationState.Open || _stackedNotificationOptions.Count == 0) return;

        _queuePumpTimer.Stop();
        _pumpingQueue = true;
        var completed = false;
        try
        {
            // Opening may queue another item and veto itself. Bound each turn
            // so that such a subscriber cannot recurse or monopolize the UI.
            for (var remaining = 16; remaining > 0 && _state != NotificationState.Open &&
                _stackedNotificationOptions.Count != 0; --remaining)
            {
                var next = _stackedNotificationOptions[0];
                var generation = _generation;
                if (TryShowContent(next, () => _stackedNotificationOptions.Remove(next)) || generation != _generation) break;
            }
            completed = true;
        }
        finally
        {
            _pumpingQueue = false;
            if (completed && IsLoaded && _retireDepth == 0 && _state != NotificationState.Open && _stackedNotificationOptions.Count != 0)
            {
                _queuePumpGeneration = _generation;
                _queuePumpTimer.Interval = TimeSpan.FromMilliseconds(1);
                _queuePumpTimer.Start();
            }
        }
    }

    private void QueuePumpTimer_Tick(object sender, object args)
    {
        _queuePumpTimer.Stop();
        if (IsLoaded && _queuePumpGeneration == _generation) PumpIdleQueue();
    }

    // Permanent owner retirement differs from transient visual Unloaded: Find
    // and Go To panels deliberately preserve their open state across tab switches.
    internal void Retire()
    {
        ++_retireDepth;
        _openAnimationTimer.Stop();
        _dismissTimer.Stop();
        _queuePumpTimer.Stop();
        try { CompleteClose(); }
        finally
        {
            ++_generation;
            _state = NotificationState.Closed;
            _currentDuration = 0;
            _openPending = false;
            _openedRaised = false;
            _closingAnimationTimer.Stop();
            _openAnimationTimer.Stop();
            _dismissTimer.Stop();
            _queuePumpTimer.Stop();
            _stackedNotificationOptions.Clear();
            _displayedNotification = null;
            peer = null;
            Visibility = Visibility.Collapsed;
            --_retireDepth;
        }
    }

    /// <summary>
    /// Informs if the notification should be displayed immediately (based on the StackMode)
    /// </summary>
    /// <returns>True if notification should be displayed immediately</returns>
    private bool ShouldDisplayImmediately()
    {
        return StackMode != StackMode.QueueBehind ||
            (_state != NotificationState.Open && _stackedNotificationOptions.Count == 0);
    }

    /// <summary>
    /// Update the Content of the notification
    /// </summary>
    /// <param name="notificationOptions">Information about the notification to display</param>
    private void UpdateContent(NotificationOptions notificationOptions)
    {
        switch (notificationOptions.Content)
        {
            case string text:
                ContentTemplate = null;
                Content = text;
                break;
            case UIElement element:
                ContentTemplate = null;
                Content = element;
                break;
            case DataTemplate dataTemplate:
                ContentTemplate = dataTemplate;
                Content = null;
                break;
        }
    }

    private bool TryShowContent(NotificationOptions notificationOptions, Action rollbackAdmission = null)
    {
        var content = Content;
        var template = ContentTemplate;
        var generation = _generation;
        var shown = false;
        try
        {
            UpdateContent(notificationOptions);
            shown = generation == _generation && TryShow(notificationOptions.Duration);
            if (shown) _displayedNotification = notificationOptions;
            return shown;
        }
        finally
        {
            if (!shown)
            {
                // Restore queue admission before content: restoring a UIElement
                // can synchronously run another owner's Loaded/Unloaded callback.
                rollbackAdmission?.Invoke();
                if (_generation == generation)
                {
                    Content = content;
                    if (_generation == generation) ContentTemplate = template;
                }
            }
        }
    }

    /// <summary>
    /// Handle the display of the notification based on the current StackMode
    /// </summary>
    /// <param name="notificationOptions">Information about the notification to display</param>
    private void Show(NotificationOptions notificationOptions)
    {
        ++_showDepth;
        try
        {
            NotificationOptions[] replaced = null;
            bool shouldDisplayImmediately = ShouldDisplayImmediately();

            if (StackMode == StackMode.QueueBehind)
            {
                _stackedNotificationOptions.Add(notificationOptions);
            }

            if (StackMode == StackMode.StackInFront)
            {
                _stackedNotificationOptions.Insert(0, notificationOptions);
            }
            else if (StackMode == StackMode.Replace)
            {
                if (_stackedNotificationOptions.Count != 0) replaced = _stackedNotificationOptions.ToArray();
                _stackedNotificationOptions.Clear();
            }

            if (shouldDisplayImmediately)
            {
                var generation = _generation;
                TryShowContent(notificationOptions, () =>
                {
                    _stackedNotificationOptions.Remove(notificationOptions);
                    if (_generation == generation && replaced != null) _stackedNotificationOptions.InsertRange(0, replaced);
                });
            }
        }
        finally
        {
            --_showDepth;
            // Accepted dismissal already removed its retiring head. Every item
            // still queued while Closed/Closing is pending admission, including
            // items enqueued by a vetoed Opening callback.
            PumpIdleQueue(allowUnloaded: true);
        }
    }
}
