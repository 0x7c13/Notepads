// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Infrastructure.Settings;

namespace Notepads.Features.Preferences;

public static partial class ApplicationPreferences
{
    internal static Action<string, object> TestBeforePreferenceWrite { get; set; }
    // Source-linked tests delegate these reads/writes to their owned application
    // data root; production preference storage is never replaced.
    internal static SessionSnapshotSettingStore TestSnapshotSettingStore
    {
        get => _sessionSnapshotSettings;
        set => _sessionSnapshotSettings = value;
    }

    internal static void TestRestoreSessionSnapshotSetting(SessionSnapshotSetting setting) =>
        ApplySessionSnapshotSetting(setting);

    static partial void BeforePreferenceWrite(string key, object value) => TestBeforePreferenceWrite?.Invoke(key, value);
}
