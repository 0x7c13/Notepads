// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Infrastructure.Settings;
using Windows.Storage;

namespace Notepads.Features.Preferences;

public enum ThemeChoice { Default, Light, Dark }

internal readonly record struct AccentChoice(bool UseWindows, string ManualHex, string CustomHex);

internal static partial class AppearancePreferences
{
    internal const string ThemeSelectionKey = "AppearanceThemeSelection";
    internal const string AccentSelectionKey = "AppearanceAccentSelection";

    public static ThemeChoice ThemeSelection
    {
        get
        {
            var stored = ApplicationSettingsStore.Read(ThemeSelectionKey);
            if (stored == null) return UseWindowsTheme != false ? ThemeChoice.Default : RequestedTheme ?? ThemeChoice.Default;
            return stored is string text && Enum.TryParse(text, out ThemeChoice choice) && Enum.IsDefined(choice)
                ? choice : ThemeChoice.Default;
        }
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            Persist(ThemeSelectionKey, value.ToString());
        }
    }

    public static AccentChoice AccentSelection
    {
        get
        {
            var stored = ApplicationSettingsStore.Read(AccentSelectionKey);
            if (stored == null) return new(UseWindowsAccentColor ?? true, AccentColorHex, CustomAccentColorHex);
            // A present but unknown/corrupt choice must not resurrect stale
            // pre-migration scalar keys retained for compatibility.
            return stored is ApplicationDataCompositeValue value && value.TryGetValue("Version", out var version) &&
                version is int current && current == 1 && value.TryGetValue("UseWindows", out var mode) && mode is bool windows &&
                value.TryGetValue("ManualHex", out var manual) && manual is string manualHex &&
                value.TryGetValue("CustomHex", out var custom) && custom is string customHex
                ? new(windows, manualHex, customHex) : new(true, null, null);
        }
        set => Persist(AccentSelectionKey, new ApplicationDataCompositeValue
        {
            ["Version"] = 1, ["UseWindows"] = value.UseWindows,
            ["ManualHex"] = value.ManualHex, ["CustomHex"] = value.CustomHex
        });
    }

    private static void Persist(string key, object value)
    {
        BeforePersist(key, value);
        ApplicationSettingsStore.Write(key, value);
    }

    static partial void BeforePersist(string key, object value);

    private static bool? UseWindowsTheme => ApplicationSettingsStore.Read(SettingsKey.UseWindowsThemeBool) as bool?;

    private static bool? UseWindowsAccentColor => ApplicationSettingsStore.Read(SettingsKey.UseWindowsAccentColorBool) as bool?;

    public static double? BackgroundTintOpacity
    {
        get => ApplicationSettingsStore.Read(SettingsKey.AppBackgroundTintOpacityDouble) as double?;
        set => Persist(SettingsKey.AppBackgroundTintOpacityDouble, value);
    }

    private static string AccentColorHex => ApplicationSettingsStore.Read(SettingsKey.AppAccentColorHexStr) as string;

    private static string CustomAccentColorHex => ApplicationSettingsStore.Read(SettingsKey.CustomAccentColorHexStr) as string;

    public static ThemeChoice? RequestedTheme
    {
        get => Enum.TryParse(ApplicationSettingsStore.Read(SettingsKey.RequestedThemeStr) as string, out ThemeChoice choice) && Enum.IsDefined(choice)
            ? choice : (ThemeChoice?)null;
    }
}
