// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Infrastructure.Diagnostics;
using Windows.Globalization;

namespace Notepads.Infrastructure.Fonts;

internal static class SystemFontCatalog
{
    public static bool TryGetFamilyNames(out string[] fonts)
    {
        try
        {
            fonts = Microsoft.Graphics.Canvas.Text.CanvasTextFormat.GetSystemFontFamilies(ApplicationLanguages.Languages);
            return fonts is { Length: > 0 };
        }
        catch (Exception)
        {
            AnalyticsService.TrackEvent("FailedToGetSystemFontFamilies");
            fonts = null;
            return false;
        }
    }
}
