// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Globalization;
using Notepads.Infrastructure.Localization;

namespace Notepads.Features.Preferences;

internal static class LanguageOptions
{
    public static string InitialLanguageId { get; } = SystemLanguages.PrimaryLanguageOverride;

    // Like the UI language, keep font fallback stable across tabs until restart.
    public static string EditorFontLocale { get; } = EditorFontLocaleResolver.Resolve(
        InitialLanguageId, CultureInfo.CurrentCulture.Name, SystemLanguages.PreferredLanguages);

    public static IReadOnlyList<string> SupportedLanguageIds => SystemLanguages.ManifestLanguages;
    public static string GetNativeName(string languageId) => new CultureInfo(languageId).NativeName;
}
