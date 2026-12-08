// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Threading.Tasks;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage
{
    private void InitializeThemeSettings()
    {
        ThemeSettingsService.SetRequestedTheme(RootGrid, Window.Current.Content, ApplicationView.GetForCurrentView().TitleBar, Resources);
        UpdateSecondaryMenuAccent();
    }

    private void UpdateSecondaryMenuAccent()
    {
        if (_context?.IsPrimaryInstance == false)
            MainMenuButton.Foreground = new SolidColorBrush(ThemeSettingsService.GetEffectiveAccentColor());
    }

    private async void ThemeSettingsService_OnAccentColorChanged(object sender, Color color) => await UpdateAccentPresentationAsync();

    private Task UpdateAccentPresentationAsync() =>
        this.UpdatePresentationAsync(() => _viewEventsBound, () =>
        {
            ThemeSettingsService.SetRequestedAccentColor(Resources);
            UpdateSecondaryMenuAccent();
        });

    private async void ThemeSettingsService_OnThemeChanged(object sender, ElementTheme theme) => await UpdateThemePresentationAsync();

    private async void ThemeSettingsService_OnBackgroundChanged(object sender, Brush backgroundBrush) => await UpdateThemePresentationAsync();

    // Background notifications can wait behind newer theme changes. Resolve the
    // whole current presentation on its UI thread instead of retaining event args.
    private Task UpdateThemePresentationAsync() =>
        this.UpdatePresentationAsync(() => _viewEventsBound, InitializeThemeSettings);
}
