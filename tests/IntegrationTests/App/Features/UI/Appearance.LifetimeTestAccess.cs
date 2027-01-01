// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Notepads.Controls.Helpers
{
    public sealed partial class ThemeListener
    {
        [ThreadStatic]
        private static (ApplicationTheme Theme, bool HighContrast, string Scheme)? _testConstructingAppearance;
        internal static ThemeListener TestCreateWithAppearance(ApplicationTheme theme, bool highContrast, string scheme)
        {
            _testConstructingAppearance = (theme, highContrast, scheme);
            try { return new ThemeListener { TestSystemAppearance = _testConstructingAppearance }; }
            finally { _testConstructingAppearance = null; }
        }
        internal void TestQueueThemeUpdate() => DispatchUpdate(false);
        internal void TestQueueChangedAppearance() => DispatchUpdate(true);
        internal (ApplicationTheme Theme, bool HighContrast, string Scheme)? TestSystemAppearance;
        partial void ReadSystemAppearance(ref ApplicationTheme theme, ref bool highContrast, ref string scheme)
        {
            if ((TestSystemAppearance ?? _testConstructingAppearance) is not { } value) return;
            theme = value.Theme;
            highContrast = value.HighContrast;
            scheme = value.Scheme;
        }
    }
}

namespace Notepads.Presentation.Controls.FindAndReplace
{
    public sealed partial class FindAndReplaceControl
    {
        internal Task TestRefreshAccentAsync() => UpdateAccentAsync();
        internal Color TestSelectionColor => ((SolidColorBrush)FindBar.SelectionHighlightColor).Color;
    }
}

namespace Notepads.Presentation.Controls.GoTo
{
    public sealed partial class GoToControl
    {
        internal Task TestRefreshAccentAsync() => UpdateAccentAsync();
        internal Color TestSelectionColor => ((SolidColorBrush)GoToBar.SelectionHighlightColor).Color;
    }
}

namespace Notepads.Presentation.Views.Settings
{
    public sealed partial class PersonalizationSettingsPage
    {
        internal Task TestRefreshAccentAsync() => UpdateAccentAsync();
        internal Task TestRefreshAvailabilityAsync() => UpdateAvailabilityAsync();
        internal void TestBindPresentation() => PersonalizationSettings_Loaded(this, null);
        internal void TestUnbindPresentation() => PersonalizationSettings_Unloaded(this, null);
        internal Color TestPickerColor => AccentColorPicker.Color;
        internal Color TestTintColor => ((SolidColorBrush)BackgroundTintOpacitySlider.Foreground).Color;
    }

    public sealed partial class AboutPage
    {
        internal Task TestRefreshThemeAsync() => UpdateThemeAsync();
        internal void TestBindTheme() => AboutPage_Loaded(this, null);
        internal void TestUnbindTheme() => AboutPage_Unloaded(this, null);
        internal Uri TestIcon => ((BitmapImage)AppIconImage.Source).UriSource;
    }
}

namespace Notepads.Presentation.Theming
{
    public static partial class ThemeSettingsService
    {
        internal static bool? TestHighContrast;
        internal static Color? TestPresentationHighlight;
        internal static Color? TestPresentationWindow;
        internal static bool TestIsHighContrast => IsHighContrast();
        static partial void ReadPresentationColor(Windows.UI.ViewManagement.UIElementType role, ref Color color)
        {
            if (role == Windows.UI.ViewManagement.UIElementType.Highlight && TestPresentationHighlight is Color highlight) color = highlight;
            if (role == Windows.UI.ViewManagement.UIElementType.Window && TestPresentationWindow is Color window) color = window;
        }
        static partial void ReadHighContrast(ref bool value)
        {
            if (TestHighContrast is bool highContrast) value = highContrast;
        }
        internal static Task TestContrastChangedAsync() => RefreshContrastPresentationAsync();
        internal static RevealBackgroundBrush TestInstallOwnedRevealBrush(string key, Color color)
        {
            SetOwnedRevealBrush(key, color);
            return (RevealBackgroundBrush)_ownedResourceBrushes[key];
        }
        internal static void TestRemoveOwnedResourceOverrides() => RemoveOwnedResourceOverrides();
        internal static void TestForgetOwnedResourceBrush(string key) => _ownedResourceBrushes.Remove(key);
        internal static bool TestHasInstalledContrastOverride => _systemAccentOverridden ||
            System.Linq.Enumerable.Any(_ownedResourceBrushes, pair =>
                ReferenceEquals(Windows.UI.Xaml.Application.Current.Resources[pair.Key], pair.Value));
        internal static KeyValuePair<string, Brush>[] TestOwnedBrushes => System.Linq.Enumerable.ToArray(_ownedResourceBrushes);
        internal static ElementTheme? TestWindowsTheme;
        internal static Color? TestWindowsAccent;
        internal static Action TestBeforeWindowsAppearanceRead;
        static partial void ReadWindowsTheme(ref ElementTheme theme)
        {
            TestBeforeWindowsAppearanceRead?.Invoke();
            if (TestWindowsTheme is { } current) theme = current;
        }
        static partial void ReadWindowsAccent(ref Color color)
        {
            TestBeforeWindowsAppearanceRead?.Invoke();
            if (TestWindowsAccent is { } current) color = current;
        }
        internal static Task TestWindowsThemeChangedAsync() => RefreshWindowsThemeAsync();
        internal static Task TestWindowsAccentChangedAsync() => RefreshWindowsAccentAsync();
        internal static void TestLoadAppearanceChoices() { LoadThemeChoice(); LoadAccentChoice(); }
        internal static (ElementTheme Theme, bool WindowsTheme, Color Accent, Color Custom, Color Manual, bool WindowsAccent, double Tint) TestChoiceState =>
            (ThemeMode, _useWindowsTheme, _appAccentColor, _customAccentColor, _manualAccentColor, _useWindowsAccentColor, _appBackgroundPanelTintOpacity);
        internal static void TestRestoreChoiceState((ElementTheme Theme, bool WindowsTheme, Color Accent, Color Custom, Color Manual, bool WindowsAccent, double Tint) state)
        {
            ThemeMode = state.Theme;
            _useWindowsTheme = state.WindowsTheme;
            _appAccentColor = state.Accent;
            _customAccentColor = state.Custom;
            _manualAccentColor = state.Manual;
            _useWindowsAccentColor = state.WindowsAccent;
            _appBackgroundPanelTintOpacity = state.Tint;
            OnThemeChanged?.Invoke(null, ThemeMode);
            OnAccentColorChanged?.Invoke(null, _appAccentColor);
            OnBackgroundChanged?.Invoke(null, GetAppBackgroundBrush(ThemeMode));
        }
        internal static Color TestReadPersistedColor(string value, Color fallback) => ReadPersistedColor(value, fallback);
        internal static void TestLoadTintOpacity() => InitializeAppBackgroundPanelTintOpacity();
        internal static Brush TestBackgroundBrush(ElementTheme theme) => GetAppBackgroundBrush(theme);
    }

    public sealed partial class HostBackdropAcrylicBrush
    {
        private Task _testBuildPause;
        private TaskCompletionSource _testBuildEntered;
        private Task _testPropertyPause;
        private TaskCompletionSource _testPropertiesCaptured;
        internal List<int> TestPublishedGenerations { get; } = new();
        internal int TestNoiseFailureStage;
        internal int TestNoiseResourcesCreated;
        internal int TestNoiseResourcesDisposed;

        partial void AfterAcrylicResourcesPublished(int generation) => TestPublishedGenerations.Add(generation);
        partial void AfterNoiseResourceCreated(int stage)
        {
            ++TestNoiseResourcesCreated;
            if (stage == TestNoiseFailureStage) throw new InvalidOperationException("Injected partial noise construction failure.");
        }
        partial void AfterNoiseResourceDisposed() => ++TestNoiseResourcesDisposed;

        partial void BeforeAcrylicResourcesCreated(ref Task pause)
        {
            pause = _testBuildPause;
            _testBuildEntered?.TrySetResult();
        }

        partial void AfterAcrylicPropertiesCaptured(bool effects, ref Task pause)
        {
            pause = _testPropertyPause;
            _testPropertiesCaptured?.TrySetResult();
        }

        internal void TestHoldBuild(TaskCompletionSource entered, Task pause)
        {
            _testBuildEntered = entered;
            _testBuildPause = pause;
        }
        internal void TestConnect() => OnConnected();
        internal void TestHoldPropertyCapture(TaskCompletionSource entered, Task pause)
        {
            _testPropertiesCaptured = entered;
            _testPropertyPause = pause;
        }
        internal (Color Color, float? Source1, float? Source2) TestPublishedProperties
        {
            get
            {
                if (CompositionBrush is CompositionColorBrush color) return (color.Color, null, null);
                if (CompositionBrush is not CompositionEffectBrush effect ||
                    effect.Properties.TryGetColor("LuminosityColor.Color", out var tint) != CompositionGetValueStatus.Succeeded ||
                    effect.Properties.TryGetScalar("LuminosityBlender.Source1Amount", out var source1) != CompositionGetValueStatus.Succeeded ||
                    effect.Properties.TryGetScalar("LuminosityBlender.Source2Amount", out var source2) != CompositionGetValueStatus.Succeeded)
                    throw new InvalidOperationException("The current acrylic graph has no published dynamic properties.");
                return (tint, source1, source2);
            }
        }
        internal void TestDisconnect() => OnDisconnected();
        internal Task TestSystemChangeAsync() => RebuildForSystemChangeAsync();
        internal object TestResources => _resources;
        internal bool TestHasCompositionBrush => CompositionBrush != null;
        internal bool TestEventsBound => _eventsBound;
        internal int TestGeneration => _generation;
        internal int TestOwnedResourceCount => _resources?.TestOwnedCount ?? 0;
        internal bool TestResourcesDisposed(object resources) => ((BrushResources)resources).IsDisposed;
        internal async Task TestDrainAsync()
        {
            await _semaphoreSlim.WaitAsync();
            _semaphoreSlim.Release();
        }

        private sealed partial class BrushResources
        {
            internal int TestOwnedCount => _owned.Count;
        }
    }
}
