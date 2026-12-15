// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Collections.Generic;
using Windows.Globalization;
using Windows.System.UserProfile;

namespace Notepads.Infrastructure.Localization;

internal static class SystemLanguages
{
    public static IReadOnlyList<string> ManifestLanguages => ApplicationLanguages.ManifestLanguages;
    public static IReadOnlyList<string> PreferredLanguages => GlobalizationPreferences.Languages;
    public static string PrimaryLanguageOverride => ApplicationLanguages.PrimaryLanguageOverride;
}
