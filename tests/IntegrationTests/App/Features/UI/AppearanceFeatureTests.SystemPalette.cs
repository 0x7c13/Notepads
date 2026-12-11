// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.GoTo;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Views.Settings;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class AppearanceFeatureTests
{
    private static async Task CheckContrastSystemPaletteAsync(FeatureTestHost host, StringBuilder log)
    {
        using var appearance = PreserveAppearance();
        var probes = (ThemeSettingsService.TestHighContrast, ThemeSettingsService.TestPresentationHighlight,
            ThemeSettingsService.TestPresentationWindow, ThemeSettingsService.TestWindowsAccent);
        var root = (Panel)host.Page.Content;
        var fixture = new StackPanel { Width = 400, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top };
        var resources = Application.Current.Resources;
        var backing = new ResourceDictionary();
        var key = "NotepadsDiagnosticScheme-" + Guid.NewGuid().ToString("N");
        var normal = new RevealBackgroundBrush { Color = Colors.Red, FallbackColor = Colors.Red };
        var restored = new SolidColorBrush(Colors.Cyan);
        FindAndReplaceControl find = null;
        GoToControl goTo = null;
        var events = (Theme: 0, Accent: 0);
        var onUi = true;
        var writes = 0;
        EventHandler<ElementTheme> theme = (_, _) => { ++events.Theme; onUi &= host.Page.Dispatcher.HasThreadAccess; };
        EventHandler<Color> accent = (_, _) => { ++events.Accent; onUi &= host.Page.Dispatcher.HasThreadAccess; };
        async Task Drain() => await host.Page.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        try
        {
            ThemeSettingsService.TestHighContrast = true;
            ThemeSettingsService.TestPresentationHighlight = Colors.Cyan;
            ThemeSettingsService.TestPresentationWindow = Colors.Black;
            ThemeSettingsService.SetTheme(ElementTheme.Dark);
            ThemeSettingsService.SetCustomAccentColor(Colors.Purple);
            var about = await SettingsAsync<AboutPage>(host.Page, "About");
            find = new FindAndReplaceControl();
            goTo = new GoToControl();
            fixture.Children.Add(find);
            fixture.Children.Add(goTo);
            Grid.SetRowSpan(fixture, root is Grid grid ? Math.Max(1, grid.RowDefinitions.Count) : 1);
            root.Children.Add(fixture);
            await UntilAsync(() => find.IsLoaded && goTo.IsLoaded, "Manual-HC palette consumers are actually loaded.");
            await Drain();
            backing[key] = normal;
            resources.MergedDictionaries.Add(backing);
            var held = ThemeSettingsService.TestInstallOwnedRevealBrush(key, Colors.Red);
            backing[key] = restored;
            var choice = ThemeSettingsService.TestChoiceState;
            var storedTheme = AppearancePreferences.ThemeSelection;
            var storedAccent = AppearancePreferences.AccentSelection;
            ThemeSettingsService.OnThemeChanged += theme;
            ThemeSettingsService.OnAccentColorChanged += accent;
            AppearancePreferences.TestBeforePersist = (_, _) => ++writes;
            await Task.Run(ThemeSettingsService.TestWindowsAccentChangedAsync);
            await Drain();
            Check(events == (1, 1) && onUi && writes == 0 && held.Color == Colors.Cyan && held.FallbackColor == Colors.Cyan &&
                held.AlwaysUseFallback && find.TestSelectionColor == Colors.Cyan && goTo.TestSelectionColor == Colors.Cyan &&
                about.TestIcon.AbsolutePath.EndsWith("appicon_w.png", StringComparison.Ordinal),
                "A ColorValues callback refreshes the loaded manual-HC consumers, held brush and dark-window asset on UI.");

            ThemeSettingsService.TestPresentationWindow = Colors.White;
            ThemeSettingsService.TestPresentationHighlight = Colors.Yellow;
            restored.Color = Colors.Yellow;
            await Task.Run(ThemeSettingsService.TestWindowsAccentChangedAsync);
            await Drain();
            Check(events == (2, 2) && onUi && writes == 0 && ThemeSettingsService.TestChoiceState.Equals(choice) &&
                AppearancePreferences.ThemeSelection == storedTheme && AppearancePreferences.AccentSelection == storedAccent &&
                ThemeSettingsService.GetEffectiveAssetTheme() == ElementTheme.Light && find.TestSelectionColor == Colors.Yellow &&
                goTo.TestSelectionColor == Colors.Yellow && held.Color == Colors.Yellow && held.FallbackColor == Colors.Yellow &&
                about.TestIcon.AbsolutePath.EndsWith("appicon_b.png", StringComparison.Ordinal),
                "An HC-to-HC palette change refreshes system highlight and the light-window asset while manual Dark/custom preferences stay unchanged.");

            var queued = ThemeSettingsService.TestWindowsAccentChangedAsync();
            ThemeSettingsService.TestPresentationWindow = Colors.Black;
            ThemeSettingsService.TestPresentationHighlight = Colors.Lime;
            restored.Color = Colors.Lime;
            await queued;
            await Drain();
            Check(events == (3, 3) && find.TestSelectionColor == Colors.Lime && goTo.TestSelectionColor == Colors.Lime &&
                held.FallbackColor == Colors.Lime && about.TestIcon.AbsolutePath.EndsWith("appicon_w.png", StringComparison.Ordinal) && writes == 0,
                "A queued palette callback and its consumers read the latest system colors rather than stale captured event payloads.");

            ThemeSettingsService.TestHighContrast = false;
            var beforeManualNormal = events;
            await Task.Run(ThemeSettingsService.TestWindowsAccentChangedAsync);
            await Drain();
            Check(events == beforeManualNormal && writes == 0 && ThemeSettingsService.TestChoiceState.Equals(choice),
                "The ordinary-mode manual-accent callback retains the exact zero-event/no-write contract.");
            AppearancePreferences.TestBeforePersist = null;
            ThemeSettingsService.TestWindowsAccent = Colors.Orange;
            ThemeSettingsService.UseWindowsAccentColor = true;
            await Drain();
            var beforeAutomaticNormal = events;
            var automaticChoice = AppearancePreferences.AccentSelection;
            ThemeSettingsService.TestWindowsAccent = Colors.Blue;
            AppearancePreferences.TestBeforePersist = (_, _) => ++writes;
            await Task.Run(ThemeSettingsService.TestWindowsAccentChangedAsync);
            await Drain();
            Check(events.Theme == beforeAutomaticNormal.Theme && events.Accent == beforeAutomaticNormal.Accent + 1 &&
                ThemeSettingsService.AppAccentColor == Colors.Blue && AppearancePreferences.AccentSelection == automaticChoice && writes == 0,
                "The ordinary-mode Windows-accent callback still publishes one accent event and no theme event or preference write.");
            log.AppendLine("PASS: Appearance.SystemPaletteCallbacks — injected Black/Cyan→White/Yellow→Black/Lime system roles through the actual ColorValues refresh path; loaded Find/GoTo/About and retained reveal update on UI with raw manual choices intact. Exact ordinary-mode manual/automatic event counts remain. Windows schemes and pixels are not changed or validated.");
        }
        finally
        {
            AppearancePreferences.TestBeforePersist = null;
            ThemeSettingsService.OnThemeChanged -= theme;
            ThemeSettingsService.OnAccentColorChanged -= accent;
            root.Children.Remove(fixture);
            goTo?.Dispose();
            find?.Dispose();
            resources.Remove(key);
            resources.MergedDictionaries.Remove(backing);
            ThemeSettingsService.TestForgetOwnedResourceBrush(key);
            ThemeSettingsService.TestHighContrast = probes.Item1;
            ThemeSettingsService.TestPresentationHighlight = probes.Item2;
            ThemeSettingsService.TestPresentationWindow = probes.Item3;
            ThemeSettingsService.TestWindowsAccent = probes.Item4;
            appearance.Dispose();
            await Drain();
        }
    }
}
