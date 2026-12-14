// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Threading;

namespace Notepads.Presentation.Workspace;

public class NotificationCenter
{
    private INotificationDelegate _notificationDelegate;

    private NotificationCenter()
    {
    }

    public static NotificationCenter Instance { get; } = new();

    public void SetNotificationDelegate(INotificationDelegate notificationDelegate)
    {
        Volatile.Write(ref _notificationDelegate, notificationDelegate);
    }

    public void ClearNotificationDelegate(INotificationDelegate expected) =>
        Interlocked.CompareExchange(ref _notificationDelegate, null, expected);

    public void PostNotification(string notification, int duration)
    {
        Volatile.Read(ref _notificationDelegate)?.PostNotification(notification, duration);
    }

    public void PostSaveWarning(string notification, int duration) =>
        Volatile.Read(ref _notificationDelegate)?.PostSaveWarning(notification, duration);
}

public interface INotificationDelegate
{
    void PostNotification(string notification, int duration);
    void PostSaveWarning(string notification, int duration) => PostNotification(notification, duration);
}
