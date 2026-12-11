// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Workspace;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage : INotificationDelegate
{
    private void InitializeNotificationCenter()
    {
        NotificationCenter.Instance.SetNotificationDelegate(this);
    }

    public void PostNotification(string message, int duration)
    {
        if (_viewClosed) return;
        try
        {
            if (!Dispatcher.HasThreadAccess)
            {
                _ = this.UpdatePresentationAsync(() => !_viewClosed, () => PostNotification(message, duration));
                return;
            }
            if (StatusNotification == null) FindName("StatusNotification");
            if (_viewClosed) { StatusNotification?.Retire(); return; }

            var textSize = FontMeasurement.GetTextSize(StatusNotification.FontFamily, StatusNotification.FontSize, message);
            StatusNotification.Width = textSize.Width + 100; // actual width + padding
            StatusNotification.Height = textSize.Height + 50; // actual height + padding
            StatusNotification.Show(message, duration);
        }
        catch (Exception error) { LoggingService.LogException(error); }
    }
}
