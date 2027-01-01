// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Notepads.Presentation.Helpers;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Theming;

public static partial class ThemeSettingsService
{
    private static readonly AccessibilitySettings AccessibilitySettings = new();
    private static readonly Dictionary<string, Brush> _ownedResourceBrushes = new();
    private static bool _systemAccentOverridden;
    private static Color _ownedSystemAccent;

    private static bool IsHighContrast()
    {
        var value = AccessibilitySettings.HighContrast;
        ReadHighContrast(ref value);
        return value;
    }

    static partial void ReadHighContrast(ref bool value);

    // UI consumers resolve the current policy when applying a queued update.
    // Keep the accepted user choice intact while contrast uses the system color.
    public static Color GetEffectiveAccentColor() => IsHighContrast()
        ? GetPresentationColor(UIElementType.Highlight) : AppAccentColor;

    internal static Windows.UI.Xaml.ElementTheme GetEffectiveAssetTheme()
    {
        if (!IsHighContrast()) return ThemeMode;
        var window = GetPresentationColor(UIElementType.Window);
        static double Linear(byte channel)
        {
            var value = channel / 255.0;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        // Choose the black/white asset with greater contrast against Window.
        var luminance = .2126 * Linear(window.R) + .7152 * Linear(window.G) + .0722 * Linear(window.B);
        return luminance >= .17912878474 ? Windows.UI.Xaml.ElementTheme.Light : Windows.UI.Xaml.ElementTheme.Dark;
    }

    private static Color GetPresentationColor(UIElementType role)
    {
        var color = UISettings.UIElementColor(role);
        ReadPresentationColor(role, ref color);
        return color;
    }

    static partial void ReadPresentationColor(UIElementType role, ref Color color);

    private static async void AccessibilitySettings_HighContrastChanged(AccessibilitySettings sender, object args) =>
        await RefreshContrastPresentationAsync();

    private static Task RefreshContrastPresentationAsync() => _dispatcher.UpdatePresentationAsync(() => true, RefreshContrastPresentation);

    private static void RefreshContrastPresentation()
    {
        if (_useWindowsAccentColor) _appAccentColor = GetWindowsAccentColor();
        UpdateSystemAccentColorAndBrushes(AppAccentColor);
        // Contrast changes affect presentation even while a manual Light/Dark
        // choice keeps the effective ElementTheme unchanged. Do not persist it.
        OnThemeChanged?.Invoke(null, ThemeMode);
        OnAccentColorChanged?.Invoke(null, AppAccentColor);
    }

    private static void SetOwnedSolidBrush(string key, Color color)
    {
        var resources = Windows.UI.Xaml.Application.Current.Resources;
        if (!_ownedResourceBrushes.TryGetValue(key, out var retained))
        {
            var system = (SolidColorBrush)resources[key];
            retained = new SolidColorBrush { Opacity = system.Opacity };
            _ownedResourceBrushes.Add(key, retained);
        }
        var solid = (SolidColorBrush)retained;
        var current = (SolidColorBrush)resources[key];
        if (!ReferenceEquals(current, retained)) solid.Opacity = current.Opacity;
        solid.Color = color;
        if (!ReferenceEquals(resources[key], retained)) resources[key] = retained;
    }

    private static void SetOwnedRevealBrush(string key, Color color)
    {
        var resources = Windows.UI.Xaml.Application.Current.Resources;
        if (!_ownedResourceBrushes.TryGetValue(key, out var retained))
        {
            var system = (RevealBackgroundBrush)resources[key];
            retained = new RevealBackgroundBrush
            {
                Opacity = system.Opacity, FallbackColor = system.FallbackColor,
                TargetTheme = system.TargetTheme, AlwaysUseFallback = system.AlwaysUseFallback
            };
            _ownedResourceBrushes.Add(key, retained);
        }
        var reveal = (RevealBackgroundBrush)retained;
        var current = (RevealBackgroundBrush)resources[key];
        if (!ReferenceEquals(current, retained))
        {
            reveal.Opacity = current.Opacity;
            reveal.FallbackColor = current.FallbackColor;
            reveal.TargetTheme = current.TargetTheme;
            reveal.AlwaysUseFallback = current.AlwaysUseFallback;
        }
        reveal.Color = color;
        if (!ReferenceEquals(resources[key], retained)) resources[key] = retained;
    }

    private static void RemoveOwnedResourceOverrides()
    {
        var resources = Windows.UI.Xaml.Application.Current.Resources;
        if (_systemAccentOverridden)
        {
            if (resources["SystemAccentColor"] is Color current && current == _ownedSystemAccent)
                resources.Remove("SystemAccentColor");
            _systemAccentOverridden = false;
        }
        foreach (var (key, owned) in _ownedResourceBrushes)
        {
            if (ReferenceEquals(resources[key], owned)) resources.Remove(key);
            // A popup/template can still hold our old brush. Adapt that owned
            // object from the restored framework resource without modifying the
            // framework object or its theme binding, and reuse it on normal return.
            var system = resources[key];
            if (owned is SolidColorBrush solid && system is SolidColorBrush systemSolid)
            {
                solid.Color = systemSolid.Color;
                solid.Opacity = systemSolid.Opacity;
            }
            else if (owned is RevealBackgroundBrush heldReveal && system is SolidColorBrush contrastSolid)
            {
                // Windows replaces this reveal resource with a solid highlight
                // in contrast. A retained popup brush must render that same solid.
                heldReveal.Color = heldReveal.FallbackColor = contrastSolid.Color;
                heldReveal.Opacity = contrastSolid.Opacity;
                heldReveal.AlwaysUseFallback = true;
            }
            else if (owned is RevealBackgroundBrush reveal && system is RevealBackgroundBrush systemReveal)
            {
                reveal.Color = systemReveal.Color;
                reveal.Opacity = systemReveal.Opacity;
                reveal.FallbackColor = systemReveal.FallbackColor;
                reveal.TargetTheme = systemReveal.TargetTheme;
                reveal.AlwaysUseFallback = systemReveal.AlwaysUseFallback;
            }
        }
    }
}
