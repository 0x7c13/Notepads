// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace Notepads.Features.Preferences;

internal static class EditorFontLocaleResolver
{
    public static string Resolve(string appLanguage, string regionalFormat, IReadOnlyList<string> preferredLanguages)
    {
        // Preserve explicit localized forms. English and the system default leave
        // the choice of Han glyphs to the user's regional and language preferences.
        var chineseOnly = string.Equals(appLanguage, "zh", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(appLanguage) && !chineseOnly && !IsLanguage(appLanguage, "en"))
            return appLanguage;

        if (HasHanPreference(regionalFormat, chineseOnly)) return regionalFormat;
        foreach (var language in preferredLanguages ?? [])
            if (HasHanPreference(language, chineseOnly)) return language;

        if (!string.IsNullOrEmpty(appLanguage)) return appLanguage;
        return string.IsNullOrEmpty(regionalFormat) ? "en-us" : regionalFormat;
    }

    // Bare "zh" doesn't distinguish simplified and traditional forms in DirectWrite.
    private static bool HasHanPreference(string tag, bool chineseOnly) => !string.IsNullOrEmpty(tag) &&
        (tag.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) ||
         (!chineseOnly && (IsLanguage(tag, "ja") || IsLanguage(tag, "ko"))));

    private static bool IsLanguage(string tag, string language) =>
        tag.StartsWith(language, StringComparison.OrdinalIgnoreCase) &&
        (tag.Length == language.Length || tag[language.Length] == '-');
}
