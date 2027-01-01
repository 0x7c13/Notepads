// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Helpers;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Views.Settings;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests
{
    internal static partial class AppearanceFeatureTests
    {
        internal static IDisposable PreserveAppearance() => new AppearanceScope();

        private sealed partial class AppearanceScope : IDisposable
        {
            private readonly StoredAppearance _storage = new();
            private readonly bool? _highContrast = ThemeSettingsService.TestHighContrast;
            private readonly (ElementTheme Theme, bool WindowsTheme, Color Accent, Color Custom, Color Manual, bool WindowsAccent, double Tint) _state =
                ThemeSettingsService.TestChoiceState;
            private bool _disposed;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _storage.Dispose();
                ThemeSettingsService.TestHighContrast = _highContrast;
                ThemeSettingsService.TestRestoreChoiceState(_state);
            }
        }

        private sealed partial class StoredAppearance : IDisposable
        {
            private readonly (string Key, object Value)[] _values = new[]
            {
                AppearancePreferences.ThemeSelectionKey, AppearancePreferences.AccentSelectionKey,
                SettingsKey.UseWindowsThemeBool, SettingsKey.RequestedThemeStr,
                SettingsKey.UseWindowsAccentColorBool, SettingsKey.AppAccentColorHexStr,
                SettingsKey.CustomAccentColorHexStr, SettingsKey.AppBackgroundTintOpacityDouble
            }.Select(key => (key, ApplicationSettingsStore.Read(key))).ToArray();

            public void Dispose()
            {
                foreach (var (key, value) in _values)
                    if (value == null) ApplicationSettingsStore.Remove(key);
                    else ApplicationSettingsStore.Write(key, value);
            }
        }

        private static async Task CheckAppearancePublicationAsync(FeatureTestHost host, StringBuilder log)
        {
            await CheckOrdinaryAppearancePublicationAsync(host, log);
            await CheckAppearancePublicationIncomingHighContrastControlAsync(host, log);
        }

        private static async Task CheckOrdinaryAppearancePublicationAsync(FeatureTestHost host, StringBuilder log)
        {
            using var persisted = new StoredAppearance();
            var original = ThemeSettingsService.TestChoiceState;
            var originalHighContrast = ThemeSettingsService.TestHighContrast;
            var writes = new List<string>();
            var events = (Theme: 0, Accent: 0, Background: 0);
            Action assertPublished = null;
            EventHandler<ElementTheme> theme = (_, _) => { ++events.Theme; assertPublished?.Invoke(); };
            EventHandler<Color> accent = (_, _) => { ++events.Accent; assertPublished?.Invoke(); };
            EventHandler<Brush> background = (_, _) => { ++events.Background; assertPublished?.Invoke(); };
            ThemeSettingsService.OnThemeChanged += theme;
            ThemeSettingsService.OnAccentColorChanged += accent;
            ThemeSettingsService.OnBackgroundChanged += background;
            try
            {
                // Ordinary publication contracts explicitly own non-contrast mode;
                // contrast refreshes are verified by the dedicated HC fixtures.
                ThemeSettingsService.TestHighContrast = false;
                ThemeSettingsService.TestWindowsTheme = ElementTheme.Light;
                ThemeSettingsService.TestWindowsAccent = Colors.Blue;
                ThemeSettingsService.TestLoadAppearanceChoices();

                void Verify(string name, string key, Action change, Func<object> readStored, object expected,
                    (int Theme, int Accent, int Background) expectedEvents)
                {
                    var cached = ThemeSettingsService.TestChoiceState;
                    var stored = readStored();
                    var before = events;
                    var failure = new InvalidOperationException("Injected appearance persistence failure.");
                    AppearancePreferences.TestBeforePersist = (_, _) => throw failure;
                    try
                    {
                        change();
                        throw new InvalidOperationException("The appearance setter did not reach persistence: " + name);
                    }
                    catch (InvalidOperationException error) when (ReferenceEquals(error, failure)) { }
                    finally { AppearancePreferences.TestBeforePersist = null; }
                    Check(ThemeSettingsService.TestChoiceState.Equals(cached) && Equals(readStored(), stored) && events == before,
                        name + " preserves every cached/effective field, storage and event count when its sole write fails.");
                    writes.Clear();
                    AppearancePreferences.TestBeforePersist = (writtenKey, _) => writes.Add(writtenKey);
                    assertPublished = () => Check(writes.SequenceEqual(new[] { key }) && Equals(readStored(), expected),
                        name + " completes its single logical write before a synchronous subscriber runs.");
                    try { change(); }
                    finally { assertPublished = null; AppearancePreferences.TestBeforePersist = null; }
                    Check(writes.SequenceEqual(new[] { key }) && Equals(readStored(), expected) &&
                        (events.Theme - before.Theme, events.Accent - before.Accent, events.Background - before.Background) == expectedEvents,
                        name + " writes exactly its one logical record and publishes exactly the expected events.");
                    var accepted = ThemeSettingsService.TestChoiceState;
                    var beforeLoad = events;
                    AppearancePreferences.TestBeforePersist = (writtenKey, _) => writes.Add(writtenKey);
                    try { ThemeSettingsService.TestLoadAppearanceChoices(); }
                    finally { AppearancePreferences.TestBeforePersist = null; }
                    Check(ThemeSettingsService.TestChoiceState.Equals(accepted) && events == beforeLoad && writes.SequenceEqual(new[] { key }),
                        name + " restores the same selected/effective state from storage without another write.");
                }

                // Force an effective transition even on a Dark Windows host.
                // The system palette is injected; no OS setting is changed.
                ThemeSettingsService.SetTheme(ElementTheme.Dark);
                Verify("UseWindowsTheme=true", AppearancePreferences.ThemeSelectionKey,
                    () => ThemeSettingsService.UseWindowsTheme = true, () => AppearancePreferences.ThemeSelection,
                    ThemeChoice.Default, (1, 0, 0));
                Verify("SetTheme=same effective Light", AppearancePreferences.ThemeSelectionKey,
                    () => ThemeSettingsService.SetTheme(ElementTheme.Light), () => AppearancePreferences.ThemeSelection,
                    ThemeChoice.Light, (0, 0, 0));
                ThemeSettingsService.UseWindowsTheme = true;
                Verify("UseWindowsTheme=false", AppearancePreferences.ThemeSelectionKey,
                    () => ThemeSettingsService.UseWindowsTheme = false, () => AppearancePreferences.ThemeSelection,
                    ThemeChoice.Light, (0, 0, 0));
                Verify("SetTheme=Dark", AppearancePreferences.ThemeSelectionKey,
                    () => ThemeSettingsService.SetTheme(ElementTheme.Dark), () => AppearancePreferences.ThemeSelection,
                    ThemeChoice.Dark, (1, 0, 0));

                ThemeSettingsService.SetCustomAccentColor(Colors.Red);
                Verify("UseWindowsAccentColor=true", AppearancePreferences.AccentSelectionKey,
                    () => ThemeSettingsService.UseWindowsAccentColor = true, () => AppearancePreferences.AccentSelection,
                    new AccentChoice(true, Colors.Red.ToHex(), Colors.Red.ToHex()), (0, 1, 0));
                ThemeSettingsService.CustomAccentColor = Colors.Blue;
                Verify("UseWindowsAccentColor=false with equal effective/custom color", AppearancePreferences.AccentSelectionKey,
                    () => ThemeSettingsService.UseWindowsAccentColor = false, () => AppearancePreferences.AccentSelection,
                    new AccentChoice(false, Colors.Blue.ToHex(), Colors.Blue.ToHex()), (0, 1, 0));
                Verify("AppAccentColor", AppearancePreferences.AccentSelectionKey,
                    () => ThemeSettingsService.AppAccentColor = Colors.Orange, () => AppearancePreferences.AccentSelection,
                    new AccentChoice(false, Colors.Orange.ToHex(), Colors.Blue.ToHex()), (0, 1, 0));
                ThemeSettingsService.UseWindowsAccentColor = true;
                Verify("AppAccentColor selects a durable manual color from Windows mode", AppearancePreferences.AccentSelectionKey,
                    () => ThemeSettingsService.AppAccentColor = Colors.Orange, () => AppearancePreferences.AccentSelection,
                    new AccentChoice(false, Colors.Orange.ToHex(), Colors.Blue.ToHex()), (0, 1, 0));
                Verify("CustomAccentColor", AppearancePreferences.AccentSelectionKey,
                    () => ThemeSettingsService.CustomAccentColor = Colors.Purple, () => AppearancePreferences.AccentSelection,
                    new AccentChoice(false, Colors.Orange.ToHex(), Colors.Purple.ToHex()), (0, 0, 0));
                Verify("SetCustomAccentColor", AppearancePreferences.AccentSelectionKey,
                    () => ThemeSettingsService.SetCustomAccentColor(Colors.Green), () => AppearancePreferences.AccentSelection,
                    new AccentChoice(false, Colors.Green.ToHex(), Colors.Green.ToHex()), (0, 1, 0));
                Verify("BackgroundTintOpacity", SettingsKey.AppBackgroundTintOpacityDouble,
                    () => ThemeSettingsService.AppBackgroundPanelTintOpacity = .43, () => AppearancePreferences.BackgroundTintOpacity,
                    .43, (0, 0, 1));

                var page = await SettingsAsync<PersonalizationSettingsPage>(host.Page, "Personalization");
                var opacity = Named<Slider>(page, "BackgroundTintOpacitySlider");
                await UntilAsync(() => opacity.IsLoaded, "The real opacity slider is loaded before injecting its preference failure.");
                var beforeOpacityFailure = ThemeSettingsService.TestChoiceState;
                var storedOpacity = AppearancePreferences.BackgroundTintOpacity;
                var beforeOpacityEvents = events;
                var opacityEnabled = opacity.IsEnabled;
                writes.Clear();
                AppearancePreferences.TestBeforePersist = (key, _) =>
                {
                    writes.Add(key);
                    throw new InvalidOperationException("Injected loaded opacity slider write failure.");
                };
                try { opacity.Value = 57; }
                finally { AppearancePreferences.TestBeforePersist = null; }
                Check(writes.SequenceEqual(new[] { SettingsKey.AppBackgroundTintOpacityDouble }) &&
                    ThemeSettingsService.TestChoiceState.Equals(beforeOpacityFailure) &&
                    AppearancePreferences.BackgroundTintOpacity == storedOpacity && events == beforeOpacityEvents &&
                    Math.Abs(opacity.Value - beforeOpacityFailure.Tint * 100) < .001 && opacity.IsEnabled == opacityEnabled,
                    "A failed loaded slider event preserves storage/cache/events, restores the accepted value and attempts no recursive write.");
                writes.Clear();
                AppearancePreferences.TestBeforePersist = (key, _) => writes.Add(key);
                try { opacity.Value = 57; }
                finally { AppearancePreferences.TestBeforePersist = null; }
                Check(writes.SequenceEqual(new[] { SettingsKey.AppBackgroundTintOpacityDouble }) &&
                    ThemeSettingsService.AppBackgroundPanelTintOpacity == .57 && AppearancePreferences.BackgroundTintOpacity == .57 &&
                    opacity.Value == 57 && opacity.IsEnabled == opacityEnabled &&
                    events == (beforeOpacityEvents.Theme, beforeOpacityEvents.Accent, beforeOpacityEvents.Background + 1),
                    "After rollback the same loaded slider remains subscribed and accepts one successful write/publication on its next change.");
                var percentRow = (StackPanel)opacity.Parent;
                await UntilAsync(() => percentRow.Children.OfType<TextBlock>().First().Text == "57",
                    "The real adjacent bound opacity label shows the integer stop rather than floating-point roundtrip digits.");
                log.AppendLine("PASS: Appearance.OpacitySliderFailure — actual loaded ValueChanged failure is fenced, restores the accepted value without another write, and the next change persists/publishes once.");
                Named<RadioButton>(page, "ThemeModeDarkButton").IsChecked = true;
                Named<RadioButton>(page, "ThemeModeDefaultButton").IsChecked = true;
                Named<RadioButton>(page, "ThemeModeLightButton").IsChecked = true;
                Check(AppearancePreferences.ThemeSelection == ThemeChoice.Light && !ThemeSettingsService.UseWindowsTheme,
                    "Actual Dark -> Default (system Light) -> Light controls persist the manual choice despite equal effective themes.");
                var toggle = Named<ToggleSwitch>(page, "AccentColorToggle");
                toggle.IsOn = true;
                ThemeSettingsService.CustomAccentColor = Colors.Blue;
                await page.TestRefreshAccentAsync();
                writes.Clear();
                AppearancePreferences.TestBeforePersist = (key, _) => writes.Add(key);
                toggle.IsOn = false;
                AppearancePreferences.TestBeforePersist = null;
                Check(writes.SequenceEqual(new[] { AppearancePreferences.AccentSelectionKey }) &&
                    AppearancePreferences.AccentSelection == new AccentChoice(false, Colors.Blue.ToHex(), Colors.Blue.ToHex()),
                    "Disabling the real Windows-accent toggle persists its equal custom color once without requiring ColorChanged.");
                toggle.IsOn = true;
                var failedChoice = ThemeSettingsService.TestChoiceState;
                AppearancePreferences.TestBeforePersist = (_, _) => throw new InvalidOperationException("Injected toggle write failure.");
                toggle.IsOn = false;
                AppearancePreferences.TestBeforePersist = null;
                Check(toggle.IsOn && ThemeSettingsService.TestChoiceState.Equals(failedChoice),
                    "A failed toggle write restores the visible toggle to its unchanged accepted choice.");

                await CheckOrdinaryWindowsCallbacksAsync(host);

                ApplicationSettingsStore.Remove(AppearancePreferences.ThemeSelectionKey);
                ApplicationSettingsStore.Remove(AppearancePreferences.AccentSelectionKey);
                ApplicationSettingsStore.Write(SettingsKey.UseWindowsThemeBool, false);
                ApplicationSettingsStore.Write(SettingsKey.RequestedThemeStr, "Light");
                ApplicationSettingsStore.Write(SettingsKey.UseWindowsAccentColorBool, false);
                ApplicationSettingsStore.Write(SettingsKey.AppAccentColorHexStr, Colors.Green.ToHex());
                ApplicationSettingsStore.Write(SettingsKey.CustomAccentColorHexStr, Colors.Purple.ToHex());
                writes.Clear();
                AppearancePreferences.TestBeforePersist = (key, _) => writes.Add(key);
                ThemeSettingsService.TestLoadAppearanceChoices();
                Check(!ThemeSettingsService.UseWindowsTheme && ThemeSettingsService.ThemeMode == ElementTheme.Light &&
                    !ThemeSettingsService.UseWindowsAccentColor && ThemeSettingsService.AppAccentColor == Colors.Green &&
                    ThemeSettingsService.CustomAccentColor == Colors.Purple && writes.Count == 0 &&
                    ApplicationSettingsStore.Read(AppearancePreferences.ThemeSelectionKey) == null &&
                    ApplicationSettingsStore.Read(AppearancePreferences.AccentSelectionKey) == null,
                    "Legacy selections load compatibly without a migration write or new canonical record.");
                ApplicationSettingsStore.Write(AppearancePreferences.ThemeSelectionKey, "999");
                ApplicationSettingsStore.Write(AppearancePreferences.AccentSelectionKey, new ApplicationDataCompositeValue { ["Version"] = 2 });
                ThemeSettingsService.TestWindowsTheme = ElementTheme.Dark;
                ThemeSettingsService.TestWindowsAccent = Colors.Orange;
                ThemeSettingsService.TestLoadAppearanceChoices();
                Check(ThemeSettingsService.UseWindowsTheme && ThemeSettingsService.UseWindowsAccentColor &&
                    ThemeSettingsService.ThemeMode == ElementTheme.Dark && ThemeSettingsService.AppAccentColor == Colors.Orange && writes.Count == 0,
                    "Present invalid/newer canonical choices fall back to system values without reviving legacy scalar choices.");
                log.AppendLine("PASS: Appearance.PersistencePublication — exact single-key writes/event deltas; failure atomicity; same-effective UI choices; read-only restart/legacy/corrupt loads; OS callbacks apply effective state on UI without manual writes.");
            }
            finally
            {
                assertPublished = null;
                AppearancePreferences.TestBeforePersist = null;
                ThemeSettingsService.TestBeforeWindowsAppearanceRead = null;
                ThemeSettingsService.TestWindowsTheme = null;
                ThemeSettingsService.TestWindowsAccent = null;
                ThemeSettingsService.OnThemeChanged -= theme;
                ThemeSettingsService.OnAccentColorChanged -= accent;
                ThemeSettingsService.OnBackgroundChanged -= background;
                ThemeSettingsService.TestHighContrast = originalHighContrast;
                ThemeSettingsService.TestRestoreChoiceState(original);
                await host.Page.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            }
        }

        private static async Task CheckOrdinaryWindowsCallbacksAsync(FeatureTestHost host, Action afterSystemCallbacks = null)
        {
            var incomingHighContrast = ThemeSettingsService.TestHighContrast;
            var incomingWindowsTheme = ThemeSettingsService.TestWindowsTheme;
            var incomingWindowsAccent = ThemeSettingsService.TestWindowsAccent;
            var writes = new List<string>();
            var events = (Theme: 0, Accent: 0);
            var systemEventsOnUi = true;
            EventHandler<ElementTheme> checkTheme = (_, _) => { ++events.Theme; systemEventsOnUi &= host.Page.Dispatcher.HasThreadAccess; };
            EventHandler<Color> checkAccent = (_, _) => { ++events.Accent; systemEventsOnUi &= host.Page.Dispatcher.HasThreadAccess; };
            try
            {
                // Explicitly own non-contrast mode for the ordinary Windows callback
                // contract; restore the incoming contrast override even on failure.
                ThemeSettingsService.TestHighContrast = false;
                ThemeSettingsService.TestWindowsTheme = ElementTheme.Light;
                ThemeSettingsService.TestWindowsAccent = Colors.Blue;
                ThemeSettingsService.SetTheme(ElementTheme.Default);
                ThemeSettingsService.CustomAccentColor = Colors.Blue;
                ThemeSettingsService.UseWindowsAccentColor = true;
                ThemeSettingsService.TestWindowsTheme = ElementTheme.Dark;
                ThemeSettingsService.TestWindowsAccent = Colors.Orange;
                var storedTheme = AppearancePreferences.ThemeSelection;
                var storedAccent = AppearancePreferences.AccentSelection;
                ThemeSettingsService.OnThemeChanged += checkTheme;
                ThemeSettingsService.OnAccentColorChanged += checkAccent;
                var beforeSystem = events;
                writes.Clear();
                AppearancePreferences.TestBeforePersist = (key, _) => writes.Add(key);

                await Task.Run(() => Task.WhenAll(ThemeSettingsService.TestWindowsThemeChangedAsync(),
                    ThemeSettingsService.TestWindowsAccentChangedAsync()));
                Check(writes.Count == 0 && systemEventsOnUi && events.Theme == beforeSystem.Theme + 1 &&
                    events.Accent == beforeSystem.Accent + 1 && ThemeSettingsService.ThemeMode == ElementTheme.Dark &&
                    ThemeSettingsService.AppAccentColor == Colors.Orange && AppearancePreferences.ThemeSelection == storedTheme &&
                    AppearancePreferences.AccentSelection == storedAccent,
                    "Real background-to-UI system callbacks apply effective values once without writing either manual choice.");
                afterSystemCallbacks?.Invoke();

                var beforeFailure = ThemeSettingsService.TestChoiceState;
                var beforeFailureEvents = events;
                ThemeSettingsService.TestBeforeWindowsAppearanceRead = () => throw new InvalidOperationException("Injected OS read failure.");
                await Task.Run(() => Task.WhenAll(ThemeSettingsService.TestWindowsThemeChangedAsync(),
                    ThemeSettingsService.TestWindowsAccentChangedAsync()));
                Check(ThemeSettingsService.TestChoiceState.Equals(beforeFailure) && events == beforeFailureEvents && writes.Count == 0,
                    "System read failures are fenced across dispatch and cannot mutate effective state or persistence.");
                ThemeSettingsService.TestBeforeWindowsAppearanceRead = null;
                var throwingSubscriberCalls = 0;
                EventHandler<Color> throwingSubscriber = (_, _) =>
                {
                    ++throwingSubscriberCalls;
                    throw new InvalidOperationException("Injected system-color subscriber failure.");
                };
                ThemeSettingsService.OnAccentColorChanged += throwingSubscriber;
                try { await Task.Run(ThemeSettingsService.TestWindowsAccentChangedAsync); }
                finally { ThemeSettingsService.OnAccentColorChanged -= throwingSubscriber; }
                Check(throwingSubscriberCalls == 1 && writes.Count == 0,
                    "A throwing system-color subscriber is fenced inside the UI callback without a persistence write.");

                ThemeSettingsService.TestWindowsTheme = ElementTheme.Light;
                ThemeSettingsService.TestWindowsAccent = Colors.Purple;
                var queuedTheme = ThemeSettingsService.TestWindowsThemeChangedAsync();
                var queuedAccent = ThemeSettingsService.TestWindowsAccentChangedAsync();
                ThemeSettingsService.SetTheme(ElementTheme.Dark);
                ThemeSettingsService.UseWindowsAccentColor = false;
                await Task.WhenAll(queuedTheme, queuedAccent);
                Check(!ThemeSettingsService.UseWindowsTheme && !ThemeSettingsService.UseWindowsAccentColor &&
                    ThemeSettingsService.ThemeMode == ElementTheme.Dark && ThemeSettingsService.AppAccentColor == Colors.Blue &&
                    writes.SequenceEqual(new[] { AppearancePreferences.ThemeSelectionKey, AppearancePreferences.AccentSelectionKey }),
                    "Queued system callbacks recheck the current choice and cannot replace a later accepted manual selection.");
            }
            finally
            {
                ThemeSettingsService.TestBeforeWindowsAppearanceRead = null;
                AppearancePreferences.TestBeforePersist = null;
                ThemeSettingsService.OnThemeChanged -= checkTheme;
                ThemeSettingsService.OnAccentColorChanged -= checkAccent;
                ThemeSettingsService.TestWindowsTheme = incomingWindowsTheme;
                ThemeSettingsService.TestWindowsAccent = incomingWindowsAccent;
                ThemeSettingsService.TestHighContrast = incomingHighContrast;
            }
        }

        private static async Task CheckAppearancePublicationIncomingHighContrastControlAsync(FeatureTestHost host, StringBuilder log)
        {
            using var appearance = PreserveAppearance();
            var originalHighContrast = ThemeSettingsService.TestHighContrast;
            var originalWindowsTheme = ThemeSettingsService.TestWindowsTheme;
            var originalWindowsAccent = ThemeSettingsService.TestWindowsAccent;
            var hcEvents = (Theme: 0, Accent: 0);
            var hcEventsOnUi = true;
            var writes = new List<string>();
            EventHandler<ElementTheme> hcTheme = (_, _) => { ++hcEvents.Theme; hcEventsOnUi &= host.Page.Dispatcher.HasThreadAccess; };
            EventHandler<Color> hcAccent = (_, _) => { ++hcEvents.Accent; hcEventsOnUi &= host.Page.Dispatcher.HasThreadAccess; };
            try
            {
                ThemeSettingsService.TestHighContrast = true;
                Check(ThemeSettingsService.TestIsHighContrast,
                    "The discriminating publication control starts under an active High Contrast override.");

                await CheckOrdinaryWindowsCallbacksAsync(host);
                Check(ThemeSettingsService.TestHighContrast == true && ThemeSettingsService.TestIsHighContrast,
                    "The ordinary publication callback contract passes under incoming High Contrast and restores the incoming true override.");

                var injectedFailure = new InvalidOperationException("Injected ordinary publication failure under incoming High Contrast.");
                var failed = false;
                try
                {
                    await CheckOrdinaryWindowsCallbacksAsync(host, afterSystemCallbacks: () => throw injectedFailure);
                }
                catch (InvalidOperationException error) when (ReferenceEquals(error, injectedFailure))
                {
                    failed = true;
                }
                Check(failed && ThemeSettingsService.TestHighContrast == true && ThemeSettingsService.TestIsHighContrast,
                    "A failing ordinary publication callback check still restores the incoming High Contrast override without swallowing the failure.");

                // Verify the production HC callback path remains intact under the restored HC override:
                // theme change publishes OnThemeChanged once, and ColorValuesChanged runs
                // RefreshContrastPresentation which publishes both OnThemeChanged and OnAccentColorChanged.
                ThemeSettingsService.TestWindowsTheme = ElementTheme.Light;
                ThemeSettingsService.TestWindowsAccent = Colors.Blue;
                ThemeSettingsService.SetTheme(ElementTheme.Default);
                ThemeSettingsService.UseWindowsAccentColor = true;
                ThemeSettingsService.TestWindowsTheme = ElementTheme.Dark;
                ThemeSettingsService.TestWindowsAccent = Colors.Orange;
                var storedTheme = AppearancePreferences.ThemeSelection;
                var storedAccent = AppearancePreferences.AccentSelection;
                ThemeSettingsService.OnThemeChanged += hcTheme;
                ThemeSettingsService.OnAccentColorChanged += hcAccent;
                AppearancePreferences.TestBeforePersist = (key, _) => writes.Add(key);
                await Task.Run(() => Task.WhenAll(ThemeSettingsService.TestWindowsThemeChangedAsync(),
                    ThemeSettingsService.TestWindowsAccentChangedAsync()));
                Check(writes.Count == 0 && hcEventsOnUi && hcEvents.Theme == 2 && hcEvents.Accent == 1 &&
                    ThemeSettingsService.ThemeMode == ElementTheme.Dark && ThemeSettingsService.AppAccentColor == Colors.Orange &&
                    AppearancePreferences.ThemeSelection == storedTheme && AppearancePreferences.AccentSelection == storedAccent,
                    "Under restored High Contrast, theme plus accent system callbacks still emit both the theme transition and full contrast refresh without preference writes.");
                log.AppendLine("PASS: Appearance.PublicationContrastOwnership — ordinary system-callback contract owns TestHighContrast=false, restores incoming High Contrast on success and failure, and preserves the separate HC theme+accent refresh contract without preference writes.");
            }
            finally
            {
                AppearancePreferences.TestBeforePersist = null;
                ThemeSettingsService.TestBeforeWindowsAppearanceRead = null;
                ThemeSettingsService.OnThemeChanged -= hcTheme;
                ThemeSettingsService.OnAccentColorChanged -= hcAccent;
                ThemeSettingsService.TestWindowsTheme = originalWindowsTheme;
                ThemeSettingsService.TestWindowsAccent = originalWindowsAccent;
                ThemeSettingsService.TestHighContrast = originalHighContrast;
                appearance.Dispose();
                await host.Page.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            }
        }
    }
}

namespace Notepads.Features.Preferences
{
    internal static partial class AppearancePreferences
    {
        internal static Action<string, object> TestBeforePersist;
        static partial void BeforePersist(string key, object value) => TestBeforePersist?.Invoke(key, value);
    }
}
