// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Settings;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class PreferenceFeatureTests
{
    private static void CheckCorruptPreferenceValues(StringBuilder log)
    {
        using var snapshot = new StoredPreferences(new[]
        {
            SettingsKey.EditorDefaultLineEndingStr, SettingsKey.EditorFontStyleStr,
            SettingsKey.RequestedThemeStr, SettingsKey.EditorFontSizeInt, SettingsKey.EditorFontWeightUshort,
            SettingsKey.EditorFontFamilyStr, SettingsKey.EditorDefaultTabIndentsInt
        });
        ApplicationSettingsStore.Write(SettingsKey.EditorDefaultLineEndingStr, "999");
        ApplicationSettingsStore.Write(SettingsKey.EditorFontStyleStr, "999");
        ApplicationSettingsStore.Write(SettingsKey.RequestedThemeStr, "999");
        ApplicationPreferences.Initialize();
        Check(ApplicationPreferences.EditorDefaultLineEnding == LineEnding.Crlf &&
            ApplicationPreferences.EditorFontStyle == FontSlant.Normal && AppearancePreferences.RequestedTheme == null &&
            (string)ApplicationSettingsStore.Read(SettingsKey.EditorDefaultLineEndingStr) == "999" &&
            (string)ApplicationSettingsStore.Read(SettingsKey.EditorFontStyleStr) == "999" &&
            (string)ApplicationSettingsStore.Read(SettingsKey.RequestedThemeStr) == "999",
            "Undefined numeric line-ending, font-style and theme values fall back without rewriting the stored source.");
        foreach (var size in new[] { 0, -1, int.MaxValue, int.MaxValue / 375 + 1, int.MaxValue / 100 })
        {
            ApplicationSettingsStore.Write(SettingsKey.EditorFontSizeInt, size);
            ApplicationPreferences.Initialize();
            Check(ApplicationPreferences.EditorFontSize == 14 &&
                (int)ApplicationSettingsStore.Read(SettingsKey.EditorFontSizeInt) == size,
                "A zero, negative or overflowing fractional font size uses the established default: " + size);
        }
        foreach (var weight in new ushort[] { 0, 1000, ushort.MaxValue })
        {
            ApplicationSettingsStore.Write(SettingsKey.EditorFontWeightUshort, weight);
            ApplicationPreferences.Initialize();
            Check(ApplicationPreferences.EditorFontWeight == 400 &&
                (ushort)ApplicationSettingsStore.Read(SettingsKey.EditorFontWeightUshort) == weight,
                "An out-of-range stored font weight uses the established default: " + weight);
        }
        foreach (var family in new[] { "", " ", "\t\r\n" })
        {
            ApplicationSettingsStore.Write(SettingsKey.EditorFontFamilyStr, family);
            ApplicationPreferences.Initialize();
            Check(ApplicationPreferences.EditorFontFamily == "Consolas",
                "Empty or whitespace-only font families use the established default.");
        }
        foreach (var tabs in new[] { int.MinValue, 0, 1, 3, int.MaxValue })
        {
            ApplicationSettingsStore.Write(SettingsKey.EditorDefaultTabIndentsInt, tabs);
            ApplicationPreferences.Initialize();
            Check(ApplicationPreferences.EditorDefaultTabIndents == 4,
                "Unsupported indentation values cannot allocate arbitrary space strings: " + tabs);
        }
        foreach (var tabs in new[] { -1, 2, 4, 8 })
        {
            ApplicationSettingsStore.Write(SettingsKey.EditorDefaultTabIndentsInt, tabs);
            ApplicationPreferences.Initialize();
            Check(ApplicationPreferences.EditorDefaultTabIndents == tabs,
                "Every supported indentation choice remains accepted: " + tabs);
        }
        ApplicationSettingsStore.Write(SettingsKey.EditorDefaultLineEndingStr, ((int)LineEnding.Lf).ToString(CultureInfo.InvariantCulture));
        ApplicationSettingsStore.Write(SettingsKey.EditorFontStyleStr, ((int)FontSlant.Italic).ToString(CultureInfo.InvariantCulture));
        ApplicationSettingsStore.Write(SettingsKey.RequestedThemeStr, ((int)ThemeChoice.Dark).ToString(CultureInfo.InvariantCulture));
        foreach (var (size, weight) in new[] { (1, (ushort)1), (int.MaxValue / 375, (ushort)999), (20, (ushort)700) })
        {
            ApplicationSettingsStore.Write(SettingsKey.EditorFontSizeInt, size);
            ApplicationSettingsStore.Write(SettingsKey.EditorFontWeightUshort, weight);
            ApplicationPreferences.Initialize();
            Check(ApplicationPreferences.EditorDefaultLineEnding == LineEnding.Lf &&
                ApplicationPreferences.EditorFontStyle == FontSlant.Italic && AppearancePreferences.RequestedTheme == ThemeChoice.Dark &&
                ApplicationPreferences.EditorFontSize == size && ApplicationPreferences.EditorFontWeight == weight,
                "Defined numeric enums and representable font size/weight boundaries remain valid preferences.");
        }
        log.AppendLine("PASS: Preferences.Validation — undefined numeric enums and unsafe font metrics fall back; valid numeric enums and metric boundaries remain accepted.");
    }
}
