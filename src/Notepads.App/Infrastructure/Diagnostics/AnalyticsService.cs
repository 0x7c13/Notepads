// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2025-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Microsoft.Services.Store.Engagement;

namespace Notepads.Infrastructure.Diagnostics;

public static class AnalyticsService
{
    private static StoreServicesCustomEventLogger Logger;

    static AnalyticsService()
    {
        try
        {
            Logger = StoreServicesCustomEventLogger.GetDefault();
        }
        catch
        {
            // best effort
        }
    }

    public static void TrackEvent(string eventName)
    {
        try
        {
            // Only the fixed event name is sent; callers cannot supply property payloads.
            Logger?.Log(eventName);
        }
        catch
        {
            // best effort
        }
    }

    public static void TrackError(Exception exception)
    {
        try
        {
            Logger?.Log(ErrorEventName.FromException(exception));
        }
        catch
        {
            // best effort
        }
    }
}
