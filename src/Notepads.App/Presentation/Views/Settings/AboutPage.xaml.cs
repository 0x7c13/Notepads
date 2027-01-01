// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Windows.ApplicationModel;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace Notepads.Presentation.Views.Settings;

public sealed partial class AboutPage : Page
{
    public string AppName => Package.Current.Id.Name == "Notepads.GitHub"
        ? Package.Current.DisplayName
        : _context?.ApplicationName ?? string.Empty;

    public string AppVersion => $"v{GetAppVersion()}";

    private SettingsContext _context;
    private volatile bool _eventsBound;

    public AboutPage()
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

        Bindings.Update();
        SetAppIconBasedOnTheme();

        Loaded += AboutPage_Loaded;
        Unloaded += AboutPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Initialize(e.Parameter as SettingsContext ?? throw new ArgumentException("Settings navigation requires a context."));
    }

    private void AboutPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_eventsBound) return;
        _eventsBound = true;
        SetAppIconBasedOnTheme();
        ThemeSettingsService.OnThemeChanged += ThemeSettingsService_OnThemeChanged;
    }

    private void AboutPage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!_eventsBound) return;
        _eventsBound = false;
        ThemeSettingsService.OnThemeChanged -= ThemeSettingsService_OnThemeChanged;
    }

    private async void ThemeSettingsService_OnThemeChanged(object sender, ElementTheme theme)
    {
        await UpdateThemeAsync();
    }

    private Task UpdateThemeAsync() => this.UpdatePresentationAsync(() => _eventsBound,
        () => SetAppIconBasedOnTheme());

    private void SetAppIconBasedOnTheme()
    {
        var theme = ThemeSettingsService.GetEffectiveAssetTheme();
        if (theme == ElementTheme.Dark || theme == ElementTheme.Default)
        {
            AppIconImage.Source = new BitmapImage(new Uri("ms-appx:///Assets/appicon_w.png"));
        }
        else
        {
            AppIconImage.Source = new BitmapImage(new Uri("ms-appx:///Assets/appicon_b.png"));
        }
    }

    private static string GetAppVersion()
    {
        PackageVersion version = Package.Current.Id.Version;
        return $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
    }
}
