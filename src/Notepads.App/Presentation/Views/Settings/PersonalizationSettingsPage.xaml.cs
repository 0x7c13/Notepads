// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Windows.System.Power;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace Notepads.Presentation.Views.Settings;

public sealed partial class PersonalizationSettingsPage : Page
{
    private readonly UISettings UISettings = new();

    private SettingsContext _context;
    private volatile bool _eventsBound;

    public PersonalizationSettingsPage()
    {
        InitializeComponent();
    }

    internal void Initialize(SettingsContext context)
    {
        if (_context != null)
        {
            if (!ReferenceEquals(_context, context)) throw new InvalidOperationException("A settings page cannot change its window context.");
            return;
        }
        _context = context ?? throw new ArgumentNullException(nameof(context));

        UpdateThemeSelection();

        AccentColorToggle.IsOn = ThemeSettingsService.UseWindowsAccentColor;
        AccentColorPicker.IsEnabled = !ThemeSettingsService.UseWindowsAccentColor;
        UpdateBackgroundTintValue();
        AccentColorPicker.Color = ThemeSettingsService.AppAccentColor;

        UpdateBackgroundTintAvailability();

        Loaded += PersonalizationSettings_Loaded;
        Unloaded += PersonalizationSettings_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Initialize(e.Parameter as SettingsContext ?? throw new ArgumentException("Settings navigation requires a context."));
    }

    private async void ThemeSettingsService_OnAccentColorChanged(object sender, Color color) => await UpdateAccentAsync();

    private Task UpdateAccentAsync() => this.UpdatePresentationAsync(() => _eventsBound, UpdateAccentPresentation);

    private void UpdateAccentPresentation()
    {
        var color = ThemeSettingsService.AppAccentColor;
        BackgroundTintOpacitySlider.Foreground = new SolidColorBrush(ThemeSettingsService.GetEffectiveAccentColor());
        AccentColorPicker.ColorChanged -= AccentColorPicker_OnColorChanged;
        AccentColorToggle.Toggled -= WindowsAccentColorToggle_OnToggled;
        try
        {
            AccentColorToggle.IsOn = ThemeSettingsService.UseWindowsAccentColor;
            AccentColorPicker.IsEnabled = !ThemeSettingsService.UseWindowsAccentColor;
            AccentColorPicker.Color = color;
        }
        finally
        {
            if (_eventsBound)
            {
                AccentColorPicker.ColorChanged += AccentColorPicker_OnColorChanged;
                AccentColorToggle.Toggled += WindowsAccentColorToggle_OnToggled;
            }
        }
    }

    private void UpdateThemeSelection()
    {
        ThemeModeDefaultButton.Checked -= ThemeRadioButton_OnChecked;
        ThemeModeLightButton.Checked -= ThemeRadioButton_OnChecked;
        ThemeModeDarkButton.Checked -= ThemeRadioButton_OnChecked;
        try
        {
            ThemeModeDefaultButton.IsChecked = ThemeSettingsService.UseWindowsTheme;
            ThemeModeLightButton.IsChecked = !ThemeSettingsService.UseWindowsTheme && ThemeSettingsService.ThemeMode == ElementTheme.Light;
            ThemeModeDarkButton.IsChecked = !ThemeSettingsService.UseWindowsTheme && ThemeSettingsService.ThemeMode == ElementTheme.Dark;
        }
        finally
        {
            if (_eventsBound)
            {
                ThemeModeDefaultButton.Checked += ThemeRadioButton_OnChecked;
                ThemeModeLightButton.Checked += ThemeRadioButton_OnChecked;
                ThemeModeDarkButton.Checked += ThemeRadioButton_OnChecked;
            }
        }
    }

    private void PersonalizationSettings_Loaded(object sender, RoutedEventArgs e)
    {
        if (_eventsBound) return;
        _eventsBound = true;
        UpdateBackgroundTintAvailability();
        ThemeModeDefaultButton.Checked += ThemeRadioButton_OnChecked;
        ThemeModeLightButton.Checked += ThemeRadioButton_OnChecked;
        ThemeModeDarkButton.Checked += ThemeRadioButton_OnChecked;
        BackgroundTintOpacitySlider.ValueChanged += BackgroundTintOpacitySlider_OnValueChanged;
        AccentColorToggle.Toggled += WindowsAccentColorToggle_OnToggled;
        AccentColorPicker.ColorChanged += AccentColorPicker_OnColorChanged;
        ThemeSettingsService.OnAccentColorChanged += ThemeSettingsService_OnAccentColorChanged;
        UISettings.AdvancedEffectsEnabledChanged += UISettings_AdvancedEffectsEnabledChanged;
        PowerManager.EnergySaverStatusChanged += PowerManager_EnergySaverStatusChanged;
        UpdateThemeSelection();
        UpdateAccentPresentation();
        UpdateBackgroundTintValue();
    }

    private void PersonalizationSettings_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!_eventsBound) return;
        _eventsBound = false;
        ThemeModeDefaultButton.Checked -= ThemeRadioButton_OnChecked;
        ThemeModeLightButton.Checked -= ThemeRadioButton_OnChecked;
        ThemeModeDarkButton.Checked -= ThemeRadioButton_OnChecked;
        BackgroundTintOpacitySlider.ValueChanged -= BackgroundTintOpacitySlider_OnValueChanged;
        AccentColorToggle.Toggled -= WindowsAccentColorToggle_OnToggled;
        AccentColorPicker.ColorChanged -= AccentColorPicker_OnColorChanged;
        ThemeSettingsService.OnAccentColorChanged -= ThemeSettingsService_OnAccentColorChanged;
        UISettings.AdvancedEffectsEnabledChanged -= UISettings_AdvancedEffectsEnabledChanged;
        PowerManager.EnergySaverStatusChanged -= PowerManager_EnergySaverStatusChanged;
    }

    private void UpdateBackgroundTintAvailability()
    {
        BackgroundTintOpacitySlider.IsEnabled = UISettings.AdvancedEffectsEnabled &&
                                                PowerManager.EnergySaverStatus != EnergySaverStatus.On;
    }

    private async void PowerManager_EnergySaverStatusChanged(object sender, object e) => await UpdateAvailabilityAsync();

    private async void UISettings_AdvancedEffectsEnabledChanged(UISettings sender, object args) => await UpdateAvailabilityAsync();

    private Task UpdateAvailabilityAsync() =>
        this.UpdatePresentationAsync(() => _eventsBound, UpdateBackgroundTintAvailability);

    private void ThemeRadioButton_OnChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton radioButton)
        {
            try
            {
                switch (radioButton.Tag)
                {
                    case "Light": ThemeSettingsService.SetTheme(ElementTheme.Light); break;
                    case "Dark": ThemeSettingsService.SetTheme(ElementTheme.Dark); break;
                    case "Default": ThemeSettingsService.UseWindowsTheme = true; break;
                }
            }
            catch (Exception error) { LoggingService.LogException(error); }
            finally { UpdateThemeSelection(); }
        }
    }

    private void AccentColorPicker_OnColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (AccentColorPicker.IsEnabled)
        {
            try { ThemeSettingsService.SetCustomAccentColor(args.NewColor); }
            catch (Exception error) { LoggingService.LogException(error); }
            finally { UpdateAccentPresentation(); }
        }
    }

    private void BackgroundTintOpacitySlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        try { ThemeSettingsService.AppBackgroundPanelTintOpacity = e.NewValue / 100; }
        catch (Exception error) { LoggingService.LogException(error); }
        finally { UpdateBackgroundTintValue(); }
    }

    private void UpdateBackgroundTintValue()
    {
        BackgroundTintOpacitySlider.ValueChanged -= BackgroundTintOpacitySlider_OnValueChanged;
        try { BackgroundTintOpacitySlider.Value = Math.Round(ThemeSettingsService.AppBackgroundPanelTintOpacity * 100); }
        finally
        {
            if (_eventsBound) BackgroundTintOpacitySlider.ValueChanged += BackgroundTintOpacitySlider_OnValueChanged;
        }
    }

    private void WindowsAccentColorToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        try { ThemeSettingsService.UseWindowsAccentColor = AccentColorToggle.IsOn; }
        catch (Exception error) { LoggingService.LogException(error); }
        finally { UpdateAccentPresentation(); }
    }
}
