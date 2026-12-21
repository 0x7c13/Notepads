// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Windows.Storage;
using Windows.Storage.AccessCache;

namespace Notepads.Infrastructure.Shell;

public static class MRUService
{
    public static bool TryAdd(IStorageItem item)
    {
        try
        {
            Windows.Storage.AccessCache.StorageApplicationPermissions.MostRecentlyUsedList
                .Add(item, string.Empty, RecentStorageItemVisibility.AppAndSystem);
            return true;
        }
        catch (Exception)
        {
            AnalyticsService.TrackEvent("MRUService_FailedToAddStorageItemToMRU");
            return false;
        }
    }

    public static async Task<IList<IStorageItem>> GetMostRecentlyUsedListAsync(int top = 10, CancellationToken cancellation = default)
    {
        IList<IStorageItem> items = new List<IStorageItem>();
        if (top <= 0) return items;

        try
        {
            var mru = Windows.Storage.AccessCache.StorageApplicationPermissions.MostRecentlyUsedList;
            // The package-wide list can shift or clear while GetItemAsync yields.
            // Resolve the identities observed at entry, never live indices.
            var tokens = mru.Entries.Select(entry => entry.Token).ToArray();
            foreach (var token in tokens)
            {
                if (items.Count >= top || cancellation.IsCancellationRequested) break;

                try
                {
                    items.Add(await mru.GetItemAsync(token, AccessCacheOptions.SuppressAccessTimeUpdate).AsTask(cancellation));
                }
                catch (Exception)
                {
                    // File might be renamed or deleted
                    // We should continue in case of GetItemAsync() failure
                    continue;
                }
            }
        }
        catch (Exception)
        {
            AnalyticsService.TrackEvent("MRUService_FailedToGetMRU");
        }

        return items;
    }

    public static bool TryClearAll()
    {
        try
        {
            Windows.Storage.AccessCache.StorageApplicationPermissions.MostRecentlyUsedList.Clear();
            return true;
        }
        catch (Exception)
        {
            AnalyticsService.TrackEvent("MRUService_FailedToClearMRU");
            return false;
        }
    }
}
