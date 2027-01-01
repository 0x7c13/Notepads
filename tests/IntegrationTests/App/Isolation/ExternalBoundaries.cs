// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace Notepads.Infrastructure.Shell
{
    public static class MRUService
    {
        // The UI writes the list while menu reads run on a worker. Publish immutable snapshots.
        private static volatile IStorageItem[] _items = [];
        internal static Func<CancellationToken, Task<IList<IStorageItem>>> ReadOverride;
        internal static bool FailNextClear;
        internal static IStorageItem MostRecent => _items.FirstOrDefault();

        public static bool TryAdd(IStorageItem item)
        {
            _items = [item, .. _items.Where(entry => !Equals(entry, item))];
            return true;
        }

        public static Task<IList<IStorageItem>> GetMostRecentlyUsedListAsync(int top = 10, CancellationToken cancellation = default) =>
            ReadOverride?.Invoke(cancellation) ?? Task.FromResult<IList<IStorageItem>>(_items.Take(top).ToArray());

        public static bool TryClearAll()
        {
            if (FailNextClear) { FailNextClear = false; return false; }
            _items = [];
            return true;
        }

        internal static void SeedForTest(params IStorageItem[] items) => _items = items;
    }
}

namespace Notepads.Infrastructure.Diagnostics
{
    public static class AnalyticsService
    {
        internal static event Action<string> EventRecorded;
        public static void TrackEvent(string eventName) => EventRecorded?.Invoke(eventName);
        public static void TrackError(Exception exception) { }
    }
}
