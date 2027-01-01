// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using CommunityToolkit.WinUI.Helpers;
using Notepads.Controls.Helpers;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Resources;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Helpers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using ThemeListener = Notepads.Controls.Helpers.ThemeListener;

namespace Notepads.Presentation.Theming;

public static partial class ThemeSettingsService
{
    public static event EventHandler<ElementTheme> OnThemeChanged;
    public static event EventHandler<Brush> OnBackgroundChanged;
    public static event EventHandler<Color> OnAccentColorChanged;

    public static ElementTheme ThemeMode { get; set; }

    private static readonly UISettings UISettings = new();
    private static readonly ThemeListener ThemeListener = new();
    private static Brush _currentAppBackgroundBrush;

    private static CoreDispatcher _dispatcher;
    private static volatile bool _useWindowsTheme;

    public static bool UseWindowsTheme
    {
        get => _useWindowsTheme;
        set => SetTheme(value ? ElementTheme.Default : ThemeMode);
    }

    private static volatile bool _useWindowsAccentColor;

    public static bool UseWindowsAccentColor
    {
        get => _useWindowsAccentColor;
        set
        {
            var accent = value ? GetWindowsAccentColor() : _customAccentColor;
            var manual = value ? _manualAccentColor : _customAccentColor;
            PersistAccentChoice(value, manual, _customAccentColor);
            _useWindowsAccentColor = value;
            _manualAccentColor = manual;
            PublishAccentColor(accent);
        }
    }

    private static double _appBackgroundPanelTintOpacity;
    private const double DefaultBackgroundTintOpacity = 0.75;

    private static double NormalizeTintOpacity(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, 1) : DefaultBackgroundTintOpacity;

    public static double AppBackgroundPanelTintOpacity
    {
        get => _appBackgroundPanelTintOpacity;
        set
        {
            var opacity = NormalizeTintOpacity(value);
            AppearancePreferences.BackgroundTintOpacity = opacity;
            _appBackgroundPanelTintOpacity = opacity;
            OnBackgroundChanged?.Invoke(null, GetAppBackgroundBrush(ThemeMode));
        }
    }

    private static Color _appAccentColor;
    private static Color _manualAccentColor;

    public static Color AppAccentColor
    {
        get => _appAccentColor;
        set
        {
            PersistAccentChoice(false, value, _customAccentColor);
            _useWindowsAccentColor = false;
            _manualAccentColor = value;
            PublishAccentColor(value);
        }
    }

    private static Color _customAccentColor;

    public static Color CustomAccentColor
    {
        get => _customAccentColor;
        set
        {
            PersistAccentChoice(_useWindowsAccentColor, _manualAccentColor, value);
            _customAccentColor = value;
        }
    }

    public static void Initialize()
    {
        _dispatcher = Window.Current.Dispatcher;
        InitializeThemeMode();

        InitializeAppAccentColor();

        InitializeAppBackgroundPanelTintOpacity();
        // Install app-owned brushes before MainPage/templates capture them.
        // Framework/system brush instances remain untouched for contrast mode.
        UpdateSystemAccentColorAndBrushes(AppAccentColor);
        AccessibilitySettings.HighContrastChanged += AccessibilitySettings_HighContrastChanged;
    }

    private static void InitializeAppAccentColor()
    {
        LoadAccentChoice();
        UISettings.ColorValuesChanged += UiSettings_ColorValuesChanged;
    }

    private static void LoadAccentChoice()
    {
        var choice = AppearancePreferences.AccentSelection;
        var windows = GetWindowsAccentColor();
        _useWindowsAccentColor = choice.UseWindows;
        _manualAccentColor = ReadPersistedColor(choice.ManualHex, windows);
        _appAccentColor = choice.UseWindows ? windows : _manualAccentColor;
        _customAccentColor = ReadPersistedColor(choice.CustomHex, _appAccentColor);
    }

    public static void SetCustomAccentColor(Color color)
    {
        PersistAccentChoice(false, color, color);
        _useWindowsAccentColor = false;
        _manualAccentColor = _customAccentColor = color;
        PublishAccentColor(color);
    }

    private static void PersistAccentChoice(bool windows, Color manual, Color custom) =>
        AppearancePreferences.AccentSelection = new(windows, manual.ToHex(), custom.ToHex());

    private static void PublishAccentColor(Color color)
    {
        _appAccentColor = color;
        OnAccentColorChanged?.Invoke(null, color);
    }

    private static Color GetWindowsAccentColor()
    {
        var color = UISettings.GetColorValue(UIColorType.Accent);
        ReadWindowsAccent(ref color);
        return color;
    }

    private static ElementTheme GetWindowsTheme()
    {
        var theme = ThemeListener.CurrentTheme.ToElementTheme();
        ReadWindowsTheme(ref theme);
        return theme;
    }

    static partial void ReadWindowsAccent(ref Color color);
    static partial void ReadWindowsTheme(ref ElementTheme theme);

    private static Color ReadPersistedColor(string value, Color fallback)
    {
        // ToHex writes #AARRGGBB. Also retain the conventional #RRGGBB form,
        // while malformed persisted text must not abort application startup.
        if (value is not { Length: 7 or 9 } || value[0] != '#' ||
            !uint.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var argb))
            return fallback;
        return Color.FromArgb(value.Length == 7 ? (byte)255 : (byte)(argb >> 24),
            (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }

    private static async void UiSettings_ColorValuesChanged(UISettings sender, object args) => await RefreshWindowsAccentAsync();

    private static Task RefreshWindowsAccentAsync() => _dispatcher.UpdatePresentationAsync(
        () => true, () =>
        {
            // ColorValuesChanged can mean a new HC scheme while HC stays on.
            // Resolve it on UI even for a manual accent; never persist that event.
            if (IsHighContrast()) RefreshContrastPresentation();
            else if (_useWindowsAccentColor) PublishAccentColor(GetWindowsAccentColor());
        });

    private static void InitializeAppBackgroundPanelTintOpacity()
    {
        _appBackgroundPanelTintOpacity = NormalizeTintOpacity(
            AppearancePreferences.BackgroundTintOpacity ?? DefaultBackgroundTintOpacity);
    }

    private static void InitializeThemeMode()
    {
        LoadThemeChoice();
        ThemeListener.ThemeChanged += ThemeListener_ThemeChanged;
    }

    private static void LoadThemeChoice()
    {
        var choice = AppearancePreferences.ThemeSelection;
        _useWindowsTheme = choice == ThemeChoice.Default;
        ThemeMode = _useWindowsTheme ? GetWindowsTheme() : (ElementTheme)(int)choice;
    }

    private static async void ThemeListener_ThemeChanged(ThemeListener sender) => await RefreshWindowsThemeAsync();

    private static Task RefreshWindowsThemeAsync() => _dispatcher.UpdatePresentationAsync(
        () => _useWindowsTheme, () => PublishTheme(GetWindowsTheme()));

    public static void SetTheme(ElementTheme theme)
    {
        if (!Enum.IsDefined(theme)) throw new ArgumentOutOfRangeException(nameof(theme));
        var effective = theme == ElementTheme.Default ? GetWindowsTheme() : theme;
        AppearancePreferences.ThemeSelection = (ThemeChoice)(int)theme;
        _useWindowsTheme = theme == ElementTheme.Default;
        PublishTheme(effective);
    }

    private static void PublishTheme(ElementTheme theme)
    {
        if (ThemeMode != theme)
        {
            ThemeMode = theme;
            OnThemeChanged?.Invoke(null, theme);
        }
    }

    // A reused flyout can enter Disabled while detached, resolving its brushes
    // against the system theme. Reapply that state in the popup's visual tree.
    internal static void RefreshDisabledMenuItem(object sender, RoutedEventArgs args)
    {
        if (sender is not Control { IsEnabled: false } item) return;
        VisualStateManager.GoToState(item, "Normal", false);
        VisualStateManager.GoToState(item, "Disabled", false);
    }

    public static void SetRequestedTheme(Panel backgroundPanel, UIElement currentContent, ApplicationViewTitleBar titleBar,
        ResourceDictionary controlResources = null)
    {
        // Set requested theme for app background
        if (backgroundPanel != null)
        {
            backgroundPanel.Background = GetAppBackgroundBrush(ThemeMode);
        }

        if (currentContent is FrameworkElement frameworkElement)
        {
            frameworkElement.RequestedTheme = ThemeMode;
        }

        // Set requested theme for app title bar
        if (titleBar != null)
        {
            ApplyThemeForTitleBarButtons(titleBar, ThemeMode);
        }

        // Set ContentDialog background dimming color
        if (!IsHighContrast())
            SetOwnedSolidBrush("SystemControlPageBackgroundMediumAltMediumBrush",
                ThemeMode == ElementTheme.Dark ? Color.FromArgb(153, 0, 0, 0) : Color.FromArgb(153, 255, 255, 255));

        if (DialogManager.ActiveDialog != null)
        {
            DialogManager.ActiveDialog.RequestedTheme = ThemeMode;
        }

        // Set accent color
        SetRequestedAccentColor(controlResources);
    }

    public static void SetRequestedAccentColor(ResourceDictionary controlResources = null)
    {
        UpdateSystemAccentColorAndBrushes(AppAccentColor);
        if (controlResources == null || IsHighContrast()) return;
        // View-scoped overrides take precedence over WinUI's merged resources.
        // Retain each brush so open popups and focused controls update in place.
        foreach (var theme in new[] { "Default", "Light" })
        {
            var resources = (ResourceDictionary)controlResources.ThemeDictionaries[theme];
            foreach (var key in new[] { "ComboBoxItemPillFillBrush", "ListViewItemSelectionIndicatorBrush",
                "ListViewItemSelectionIndicatorPointerOverBrush", "ListViewItemSelectionIndicatorPressedBrush",
                "TextControlSelectionHighlightColor" })
                ((SolidColorBrush)resources[key]).Color = AppAccentColor;
            ((LinearGradientBrush)resources["TextControlBorderBrushFocused"]).GradientStops[0].Color = AppAccentColor;
        }
    }

    public static ElementTheme ToElementTheme(this ApplicationTheme theme)
    {
        return theme switch
        {
            ApplicationTheme.Light => ElementTheme.Light,
            ApplicationTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    private static Brush GetAppBackgroundBrush(ElementTheme theme)
    {
        // The page already supplies its adaptive ApplicationPageBackgroundThemeBrush.
        // Clearing the custom overlay lets Windows render that contrast background.
        if (IsHighContrast()) return null;
        var darkModeBaseColor = Color.FromArgb(255, 46, 46, 46);
        var lightModeBaseColor = Color.FromArgb(255, 240, 240, 240);

        var baseColor = theme == ElementTheme.Light ? lightModeBaseColor : darkModeBaseColor;

        if (AppBackgroundPanelTintOpacity > 0.99f ||
            !Windows.Foundation.Metadata.ApiInformation.IsTypePresent("Windows.UI.Xaml.Media.AcrylicBrush"))
        {
            return new SolidColorBrush(baseColor);
        }
        else
        {
            if (_currentAppBackgroundBrush is HostBackdropAcrylicBrush hostBackdropAcrylicBrush)
            {
                hostBackdropAcrylicBrush.LuminosityColor = baseColor;
                hostBackdropAcrylicBrush.FallbackColor = baseColor;
                hostBackdropAcrylicBrush.TintOpacity = (float)AppBackgroundPanelTintOpacity;
                return _currentAppBackgroundBrush;
            }
            return _currentAppBackgroundBrush = CreateHostBackdropAcrylicBrush(baseColor, (float)AppBackgroundPanelTintOpacity);
        }
    }

    private static Brush CreateHostBackdropAcrylicBrush(Color color, float tintOpacity)
    {
        try
        {
            return new HostBackdropAcrylicBrush()
            {
                FallbackColor = color,
                LuminosityColor = color,
                TintOpacity = tintOpacity,
                NoiseTextureUri = "/Assets/noise_high.png".ToAppxUri(),
            };
        }
        catch (Exception)
        {
            AnalyticsService.TrackEvent("FailedToCreateAcrylicBrush");
            return new SolidColorBrush(color);
        }
    }

    public static void ApplyThemeForTitleBarButtons(ApplicationViewTitleBar titleBar, ElementTheme theme)
    {
        if (IsHighContrast())
        {
            titleBar.ButtonForegroundColor = titleBar.ButtonBackgroundColor = null;
            titleBar.ButtonHoverForegroundColor = titleBar.ButtonHoverBackgroundColor = null;
            titleBar.ButtonPressedForegroundColor = titleBar.ButtonPressedBackgroundColor = null;
            titleBar.InactiveForegroundColor = titleBar.InactiveBackgroundColor = null;
            titleBar.ButtonInactiveForegroundColor = titleBar.ButtonInactiveBackgroundColor = null;
            titleBar.BackgroundColor = null;
            return;
        }
        if (theme == ElementTheme.Dark)
        {
            // Set active window colors
            titleBar.ButtonForegroundColor = Windows.UI.Colors.White;
            titleBar.ButtonBackgroundColor = Windows.UI.Colors.Transparent;
            titleBar.ButtonHoverForegroundColor = Windows.UI.Colors.White;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(255, 90, 90, 90);
            titleBar.ButtonPressedForegroundColor = Windows.UI.Colors.White;
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(255, 120, 120, 120);

            // Set inactive window colors
            titleBar.InactiveForegroundColor = Windows.UI.Colors.Gray;
            titleBar.InactiveBackgroundColor = Windows.UI.Colors.Transparent;
            titleBar.ButtonInactiveForegroundColor = Windows.UI.Colors.Gray;
            titleBar.ButtonInactiveBackgroundColor = Windows.UI.Colors.Transparent;

            titleBar.BackgroundColor = Color.FromArgb(255, 45, 45, 45);
        }
        else if (theme == ElementTheme.Light)
        {
            // Set active window colors
            titleBar.ButtonForegroundColor = Windows.UI.Colors.Black;
            titleBar.ButtonBackgroundColor = Windows.UI.Colors.Transparent;
            titleBar.ButtonHoverForegroundColor = Windows.UI.Colors.Black;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(255, 180, 180, 180);
            titleBar.ButtonPressedForegroundColor = Windows.UI.Colors.Black;
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(255, 150, 150, 150);

            // Set inactive window colors
            titleBar.InactiveForegroundColor = Windows.UI.Colors.DimGray;
            titleBar.InactiveBackgroundColor = Windows.UI.Colors.Transparent;
            titleBar.ButtonInactiveForegroundColor = Windows.UI.Colors.DimGray;
            titleBar.ButtonInactiveBackgroundColor = Windows.UI.Colors.Transparent;

            titleBar.BackgroundColor = Color.FromArgb(255, 210, 210, 210);
        }
    }

    private static void UpdateSystemAccentColorAndBrushes(Color color)
    {
        if (IsHighContrast())
        {
            RemoveOwnedResourceOverrides();
            return;
        }
        // Lighten the current app accent for hover, including when the system accent is unchanged.
        var hoverColor = Color.FromArgb(color.A,
            (byte)Math.Round(color.R + (255 - color.R) * 0.15),
            (byte)Math.Round(color.G + (255 - color.G) * 0.15),
            (byte)Math.Round(color.B + (255 - color.B) * 0.15));
        foreach (var theme in new[] { "Default", "Light" })
        {
            var resources = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme];
            ((SolidColorBrush)resources["NotepadsSliderThumbBackgroundPointerOver"]).Color = hoverColor;
            foreach (var key in new[] { "NotepadsControlAccentBrush", "NotepadsControlAccentDisabledBrush", "NotepadsNavigationSelectionIndicatorBrush" })
                ((SolidColorBrush)resources[key]).Color = color;
        }

        Application.Current.Resources["SystemAccentColor"] = color;
        _ownedSystemAccent = color;
        _systemAccentOverridden = true;

        // Took from: https://stackoverflow.com/questions/31831917/change-accent-color-in-windows-10-uwp/31844773
        var brushes = new string[]
        {
            "SystemControlBackgroundAccentBrush",
            "SystemControlDisabledAccentBrush",
            "SystemControlForegroundAccentBrush",
            "SystemControlHighlightAccentBrush",
            "SystemControlHighlightAltAccentBrush",
            "SystemControlHighlightAltListAccentHighBrush",
            "SystemControlHighlightAltListAccentLowBrush",
            "SystemControlHighlightAltListAccentMediumBrush",
            "SystemControlHighlightListAccentHighBrush",
            "SystemControlHighlightListAccentLowBrush",
            "SystemControlHighlightListAccentMediumBrush",
            "SystemControlHyperlinkTextBrush",
            "ContentDialogBorderThemeBrush",
            "JumpListDefaultEnabledBackground"
        };

        foreach (var brush in brushes)
        {
            try
            {
                SetOwnedSolidBrush(brush, color);
            }
            catch (Exception ex)
            {
                LoggingService.LogError($"[{nameof(ThemeSettingsService)}] Failed to apply color change for Brush: [{brush}]: {ex.Message}");
            }
        }

        try
        {
            // Overwrite MenuFlyoutSubItemRevealBackgroundSubMenuOpened resource color
            SetOwnedRevealBrush("SystemControlHighlightAccent3RevealBackgroundBrush", color);
        }
        catch (Exception)
        {
            // ignore
        }
    }
}
