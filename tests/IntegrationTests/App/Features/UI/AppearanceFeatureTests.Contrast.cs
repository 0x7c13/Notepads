// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.GoTo;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Views.Settings;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class AppearanceFeatureTests
{
    private static async Task CheckContrastPresentationAsync(FeatureTestHost host, StringBuilder log)
    {
        using var appearance = PreserveAppearance();
        var actualHighContrast = new AccessibilitySettings().HighContrast;
        var background = Named<Grid>(host.Page, "RootGrid");
        var titleBar = ApplicationView.GetForCurrentView().TitleBar;
        var appResources = Application.Current.Resources;
        var tabItem = host.Page.TestContainer(host.Core.GetSelectedTab());
        var contrastResources = (ResourceDictionary)host.Page.Resources.ThemeDictionaries["HighContrast"];
        var contrastKeys = new[] { "ComboBoxItemPillFillBrush", "ListViewItemSelectionIndicatorBrush",
            "ListViewItemSelectionIndicatorPointerOverBrush", "ListViewItemSelectionIndicatorPressedBrush",
            "TextControlSelectionHighlightColor", "TextControlBorderBrushFocused" };
        var contrastColors = contrastKeys.Select(key => ((SolidColorBrush)contrastResources[key]).Color).ToArray();
        var retained = Array.Empty<KeyValuePair<string, Brush>>();
        // Private resource scopes explicitly select HC control roles. A local
        // RequestedTheme cycle re-resolves them; Windows contrast is not changed.
        var fixture = new StackPanel { Width = 300, RequestedTheme = ElementTheme.Light,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var slider = new Slider { Style = (Style)appResources["CustomSliderStyle"], Value = 50 };
        var toggle = new ToggleSwitch { Style = (Style)appResources["CustomToggleSwitchStyle"], IsOn = true };
        var radio = new RadioButton { Style = (Style)appResources["CustomRadioButtonStyle"], IsChecked = true };
        var navigation = new NavigationView { IsPaneOpen = true, PaneDisplayMode = NavigationViewPaneDisplayMode.Left,
            IsSettingsVisible = false, Height = 120 };
        var item = new NavigationViewItem { Style = (Style)appResources["CustomNavigationViewItemStyle"], Content = "Contrast fixture" };
        navigation.MenuItems.Add(item);
        navigation.SelectedItem = item;
        FindAndReplaceControl find = null;
        FindAndReplaceControl contrastFind = null;
        Border contrastOptionIndicator = null;
        SolidColorBrush contrastIndicatorFrameworkBrush = null;
        Color contrastIndicatorFrameworkColor = default;
        GoToControl goTo = null;
        Grid.SetRowSpan(fixture, background.RowDefinitions.Count);
        Canvas.SetZIndex(fixture, 1000);
        Func<Brush>[] displayedBrushes = null;
        var events = 0;
        var eventsOnUi = true;
        EventHandler<ElementTheme> changed = (_, _) =>
        {
            ++events;
            eventsOnUi &= host.Page.Dispatcher.HasThreadAccess;
        };
        void Apply() => ThemeSettingsService.SetRequestedTheme(background, Window.Current.Content, titleBar, host.Page.Resources);
        async Task Drain() => await host.Page.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
        async Task SelectFixtureControlPaletteAsync(bool contrast)
        {
            foreach (var key in new[] { "NotepadsControlAccentBrush", "NotepadsToggleOnKnobBrush", "NotepadsNavigationSelectionIndicatorBrush" })
            {
                if (contrast) fixture.Resources[key] = ((ResourceDictionary)appResources.ThemeDictionaries["HighContrast"])[key];
                else fixture.Resources.Remove(key);
            }
            fixture.RequestedTheme = ElementTheme.Dark;
            await UntilAsync(() => fixture.ActualTheme == ElementTheme.Dark, "The local control-palette scope processes Dark.");
            fixture.RequestedTheme = ElementTheme.Light;
            await UntilAsync(() => fixture.ActualTheme == ElementTheme.Light, "The local control-palette scope returns to Light.");
        }
        try
        {
            await Drain();
            CheckRetainedRevealTypeTransition(Apply, log);
            find = new FindAndReplaceControl();
            goTo = new GoToControl();
            foreach (var control in new UIElement[] { slider, toggle, radio, navigation, find, goTo }) fixture.Children.Add(control);
            var settings = await SettingsAsync<PersonalizationSettingsPage>(host.Page, "Personalization");
            ThemeSettingsService.SetTheme(ElementTheme.Light);
            ThemeSettingsService.SetCustomAccentColor(Color.FromArgb(255, 11, 37, 83));
            await Drain();
            if (!actualHighContrast)
            {
                ThemeSettingsService.TestHighContrast = false;
                Apply();
                retained = ThemeSettingsService.TestOwnedBrushes;
                Check(background.Background != null && ThemeSettingsService.TestHasInstalledContrastOverride &&
                    retained.Any(pair => pair.Key == "SystemControlHighlightAccentBrush") &&
                    retained.Any(pair => pair.Key == "SystemControlPageBackgroundMediumAltMediumBrush"),
                    "The ordinary policy installs owned accent/scrim brushes and a custom page background before contrast entry.");
            }

            background.Children.Add(fixture);
            host.Page.UpdateLayout();
            await UntilAsync(() => slider.IsLoaded && toggle.IsLoaded && radio.IsLoaded && item.IsLoaded && find.IsLoaded && goTo.IsLoaded &&
                Descendants(item).OfType<Shape>().Any(shape => shape.Name == "SelectionIndicator"),
                "The real app slider/toggle/radio/navigation templates and selection controls are loaded.");
            var thumb = Descendants(slider).OfType<Control>().Single(control => control.Name == "HorizontalThumb");
            var knob = Descendants(toggle).OfType<Shape>().Single(shape => shape.Name == "SwitchKnobBounds");
            var outer = Descendants(radio).OfType<Shape>().Single(shape => shape.Name == "CheckOuterEllipse");
            var indicator = Descendants(item).OfType<Shape>().Single(shape => shape.Name == "SelectionIndicator");
            displayedBrushes = new Func<Brush>[] { () => slider.Foreground, () => thumb.Background, () => knob.Fill,
                () => outer.Stroke, () => indicator.Fill };
            if (!actualHighContrast)
                Check(displayedBrushes.All(read => (read() as SolidColorBrush)?.Color == ThemeSettingsService.AppAccentColor),
                    "Loaded slider foreground/thumb, on-toggle, checked radio and selected navigation marker use the custom accent, including the eagerly loaded Style setter.");

            ThemeSettingsService.TestHighContrast = true;
            ThemeSettingsService.OnThemeChanged += changed;
            var choice = ThemeSettingsService.TestChoiceState;
            var writes = 0;
            AppearancePreferences.TestBeforePersist = (_, _) => ++writes;
            await Task.Run(ThemeSettingsService.TestContrastChangedAsync);
            await Drain();
            AppearancePreferences.TestBeforePersist = null;
            Check(events == 1 && eventsOnUi && writes == 0 && ThemeSettingsService.TestChoiceState.Equals(choice) &&
                !ThemeSettingsService.UseWindowsTheme && background.Background == null,
                "A background-thread contrast notification refreshes the real manual-theme root on UI without persisting or changing the accepted choice.");
            var effectiveContrast = new UISettings().UIElementColor(UIElementType.Highlight);
            Check(ThemeSettingsService.GetEffectiveAccentColor() == effectiveContrast &&
                find.TestSelectionColor == effectiveContrast && goTo.TestSelectionColor == effectiveContrast &&
                settings.TestTintColor == effectiveContrast && settings.TestPickerColor == choice.Accent &&
                (tabItem.SelectionIndicatorForeground as SolidColorBrush)?.Color == effectiveContrast &&
                (tabItem.Icon.Foreground as SolidColorBrush)?.Color == effectiveContrast,
                "Loaded Find/GoTo selections, tab marker/icon and personalization tint use the system highlight while the picker retains its accepted user color.");
            GoToControl contrastGoTo = null;
            try
            {
                contrastFind = new FindAndReplaceControl();
                contrastFind.RequestedTheme = ElementTheme.Light;
                contrastGoTo = new GoToControl();
                Check(contrastFind.TestSelectionColor == effectiveContrast && contrastGoTo.TestSelectionColor == effectiveContrast,
                    "Controls constructed while contrast is admitted resolve the same system highlight before their first Loaded callback.");
            }
            finally { contrastGoTo?.Dispose(); }
            fixture.Children.Add(contrastFind);
            host.Page.UpdateLayout();
            await UntilAsync(() => contrastFind.IsLoaded && contrastFind.ActualTheme == ElementTheme.Light,
                "A new actual Find control is realized while contrast policy has removed the global owned accent override.");
            contrastOptionIndicator = Named<Border>(contrastFind, "OptionButtonSelectionIndicator");
            contrastIndicatorFrameworkBrush = contrastOptionIndicator.BorderBrush as SolidColorBrush;
            Check(contrastIndicatorFrameworkBrush != null && !ThemeSettingsService.TestHasInstalledContrastOverride &&
                ThemeSettingsService.TestOwnedBrushes.All(pair => !ReferenceEquals(pair.Value, contrastIndicatorFrameworkBrush)),
                "The late-created Find indicator initially holds an unmodified framework brush while the contrast policy is admitted.");
            contrastIndicatorFrameworkColor = contrastIndicatorFrameworkBrush.Color;
            var optionButton = Named<Button>(contrastFind, "OptionButton");
            var options = optionButton.Flyout;
            var matchCase = Named<ToggleMenuFlyoutItem>(contrastFind, "MatchCaseToggle");
            var optionsClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var optionsShown = false;
            EventHandler<object> optionsClosedHandler = (_, _) => optionsClosed.TrySetResult();
            options.Closed += optionsClosedHandler;
            try
            {
                options.ShowAt(optionButton);
                optionsShown = true;
                await UntilAsync(() => matchCase.IsLoaded, "The real late Find options menu realizes its search-option toggle.");
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(matchCase);
                Check(peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider,
                    "The real Find search option exposes an automation Toggle action.");
                ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                await UntilAsync(() => matchCase.IsChecked && contrastOptionIndicator.Visibility == Visibility.Visible,
                    "The production search-option action makes the late-created indicator visible.");
            }
            finally
            {
                try
                {
                    options.Hide();
                    if (optionsShown) await optionsClosed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { options.Closed -= optionsClosedHandler; }
            }
            await SelectFixtureControlPaletteAsync(true);
            var controlContrast = (ResourceDictionary)appResources.ThemeDictionaries["HighContrast"];
            var restoredForeground = ((SolidColorBrush)appResources["SystemControlForegroundAccentBrush"]).Color;
            var controlHighlight = ((SolidColorBrush)controlContrast["NotepadsControlAccentBrush"]).Color;
            var controlHighlightText = ((SolidColorBrush)controlContrast["NotepadsNavigationSelectionIndicatorBrush"]).Color;
            var expectedControlColors = new[] { controlHighlight, restoredForeground, controlHighlight, restoredForeground, controlHighlightText };
            Check(displayedBrushes.Select(read => ((SolidColorBrush)read()).Color).SequenceEqual(expectedControlColors),
                "Loaded slider/toggle/navigation channels select their HC semantic roles while retained framework channels adopt the restored brush.");
            Check(!ThemeSettingsService.TestHasInstalledContrastOverride,
                "Entering contrast removes all owned global accent/scrim overrides, including those installed before entry.");

            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                ThemeSettingsService.SetTheme(theme);
                ThemeSettingsService.SetCustomAccentColor(Color.FromArgb(255, 17, 61, 109));
                await Drain();
                Apply();
                var systemAccent = (Color)appResources["SystemAccentColor"];
                var systemBrushes = retained.Select(pair => (pair.Key, Brush: (Brush)appResources[pair.Key])).ToArray();
                var systemColors = systemBrushes.Select(pair => ContrastBrushState(pair.Brush)).ToArray();
                ThemeSettingsService.SetCustomAccentColor(Color.FromArgb(255, 191, 47, 71));
                await Drain();
                Apply();
                Check(background.Background == null && !ThemeSettingsService.TestHasInstalledContrastOverride &&
                    (Color)appResources["SystemAccentColor"] == systemAccent,
                    "Contrast " + theme + " preserves the adaptive page background and system accent across custom choices.");
                for (var index = 0; index < systemBrushes.Length; ++index)
                {
                    var (key, system) = systemBrushes[index];
                    Check(ReferenceEquals(appResources[key], system) && ContrastBrushState(system).Equals(systemColors[index]) &&
                        !ReferenceEquals(system, retained[index].Value) &&
                        ContrastBrushMatchesSystem(retained[index].Value, system),
                        "Contrast retains the framework resource and adapts an already-held owned brush: " + key);
                }
                Check(titleBar.ButtonForegroundColor == null && titleBar.ButtonBackgroundColor == null &&
                    titleBar.ButtonHoverForegroundColor == null && titleBar.ButtonHoverBackgroundColor == null &&
                    titleBar.ButtonPressedForegroundColor == null && titleBar.ButtonPressedBackgroundColor == null &&
                    titleBar.ButtonInactiveForegroundColor == null && titleBar.ButtonInactiveBackgroundColor == null &&
                    titleBar.InactiveForegroundColor == null && titleBar.InactiveBackgroundColor == null && titleBar.BackgroundColor == null,
                    "Contrast returns custom titlebar colors to system defaults for either manual theme.");
                Check(contrastKeys.Select(key => ((SolidColorBrush)contrastResources[key]).Color).SequenceEqual(contrastColors),
                    "The real HighContrast dictionary remains unchanged by custom accent choices.");
            }

            if (!actualHighContrast)
            {
                var beforeEvents = events;
                choice = ThemeSettingsService.TestChoiceState;
                writes = 0;
                AppearancePreferences.TestBeforePersist = (_, _) => ++writes;
                ThemeSettingsService.TestHighContrast = false;
                await Task.Run(ThemeSettingsService.TestContrastChangedAsync);
                await Drain();
                AppearancePreferences.TestBeforePersist = null;
                Check(events == beforeEvents + 1 && eventsOnUi && writes == 0 &&
                    ThemeSettingsService.TestChoiceState.Equals(choice) && background.Background != null &&
                    ThemeSettingsService.TestHasInstalledContrastOverride,
                    "Leaving contrast refreshes a still-manual theme and restores its custom presentation without a preference write.");
                await SelectFixtureControlPaletteAsync(false);
                Check(find.TestSelectionColor == ThemeSettingsService.AppAccentColor && goTo.TestSelectionColor == ThemeSettingsService.AppAccentColor &&
                    settings.TestTintColor == ThemeSettingsService.AppAccentColor &&
                    (tabItem.SelectionIndicatorForeground as SolidColorBrush)?.Color == ThemeSettingsService.AppAccentColor &&
                    (tabItem.Icon.Foreground as SolidColorBrush)?.Color == ThemeSettingsService.AppAccentColor &&
                    displayedBrushes.All(read => (read() as SolidColorBrush)?.Color == ThemeSettingsService.AppAccentColor),
                    "Loaded local selection/tint/tab consumers and all four retained app templates resume custom colors on normal return.");
                Check(retained.All(pair => ReferenceEquals(appResources[pair.Key], pair.Value)) &&
                    ((SolidColorBrush)appResources["SystemControlHighlightAccentBrush"]).Color == ThemeSettingsService.AppAccentColor,
                    "Normal return reinstalls the same owned brushes so existing controls resume live custom colors.");
                var distinctAccent = Color.FromArgb(255, (byte)(contrastIndicatorFrameworkColor.R ^ 255),
                    contrastIndicatorFrameworkColor.G, contrastIndicatorFrameworkColor.B);
                ThemeSettingsService.SetCustomAccentColor(distinctAccent);
                await Drain();
                contrastFind.RequestedTheme = ElementTheme.Dark;
                await UntilAsync(() => contrastFind.ActualTheme == ElementTheme.Dark,
                    "The late Find control processes the Dark half of a real XAML RequestedTheme cycle.");
                contrastFind.RequestedTheme = ElementTheme.Light;
                await UntilAsync(() => contrastFind.ActualTheme == ElementTheme.Light &&
                    (contrastOptionIndicator.BorderBrush as SolidColorBrush)?.Color == distinctAccent,
                    "A Find indicator created under contrast policy resolves the current custom accent on the Light return.");
                Check(!ReferenceEquals(contrastOptionIndicator.BorderBrush, contrastIndicatorFrameworkBrush) &&
                    ReferenceEquals(contrastOptionIndicator.BorderBrush, appResources["SystemControlHighlightAccentBrush"]),
                    "The late-created indicator releases its original framework brush and follows the normal owned accent resource.");
                var secondAccent = Color.FromArgb(255, distinctAccent.R, (byte)(distinctAccent.G ^ 255), distinctAccent.B);
                ThemeSettingsService.SetCustomAccentColor(secondAccent);
                await UntilAsync(() => (contrastOptionIndicator.BorderBrush as SolidColorBrush)?.Color == secondAccent,
                    "The same already-visible late Find indicator follows a later custom accent without another theme cycle.");
                log.AppendLine("PASS: Appearance.FindOptionIndicatorReturn — a real Find control is created/loaded after contrast-policy admission, the actual options action shows its indicator, normal custom return plus Light→Dark→Light replaces the captured framework brush with the owned resource, and a second custom color updates live. Contrast policy is injected; Windows contrast switching and pixels are not exercised.");
            }
            log.AppendLine("PASS: Appearance.ContrastPolicy — injected contrast admission/removal on the real root, titlebar defaults, manual-theme background-to-UI callback/no preference writes, untouched framework resources and HighContrast dictionary" +
                (actualHighContrast ? "; ordinary-mode entry/exit excluded while Windows contrast is active." : "; retained brushes resume live custom colors on exit.") +
                " This exercises the policy seam; it does not switch Windows contrast schemes or validate contrast pixels.");
        }
        finally
        {
            AppearancePreferences.TestBeforePersist = null;
            background.Children.Remove(fixture);
            contrastFind?.Dispose();
            goTo?.Dispose();
            find?.Dispose();
            ThemeSettingsService.OnThemeChanged -= changed;
            ThemeSettingsService.TestHighContrast = null;
            appearance.Dispose();
            await Drain();
            Apply();
        }
    }

    private static void CheckRetainedRevealTypeTransition(Action restorePresentation, StringBuilder log)
    {
        var resources = Application.Current.Resources;
        var key = "NotepadsDiagnosticReveal-" + Guid.NewGuid().ToString("N");
        var backing = new ResourceDictionary();
        var normal = new RevealBackgroundBrush
        {
            Color = Color.FromArgb(255, 41, 73, 107), FallbackColor = Color.FromArgb(255, 59, 83, 113),
            Opacity = .7, TargetTheme = ApplicationTheme.Dark, AlwaysUseFallback = false
        };
        var contrast = new SolidColorBrush(Color.FromArgb(255, 131, 173, 211)) { Opacity = .45 };
        var originalSolid = ContrastBrushState(contrast);
        backing[key] = normal;
        try
        {
            resources.MergedDictionaries.Add(backing);
            var held = ThemeSettingsService.TestInstallOwnedRevealBrush(key, Colors.Red);
            Check(!ReferenceEquals(held, normal), "The transition fixture holds an owned reveal instance, separate from its backing resource.");
            backing[key] = contrast;
            ThemeSettingsService.TestRemoveOwnedResourceOverrides();
            Check(ReferenceEquals(resources[key], contrast) && held.Color == contrast.Color &&
                held.FallbackColor == contrast.Color && held.Opacity == contrast.Opacity && held.AlwaysUseFallback,
                "The actual removal helper adapts a held RevealBackgroundBrush to a restored SolidColorBrush, including forced fallback and opacity.");
            var afterSolid = ContrastBrushState(contrast);
            log.AppendLine($"OBS: RevealRestoredSolid identity={ReferenceEquals(resources[key], contrast)} before={originalSolid.Color}/opacity={originalSolid.Opacity:R} after={afterSolid.Color}/opacity={afterSolid.Opacity:R}; requested opacity=.45.");
            Check(ReferenceEquals(resources[key], contrast) && afterSolid.Equals(originalSolid),
                "Adapting the retained reveal leaves the restored solid resource identity and actual projected metadata unchanged.");
            normal.TargetTheme = ApplicationTheme.Light;
            backing[key] = normal;
            var beforeNormal = ContrastBrushState(normal);
            var resumed = ThemeSettingsService.TestInstallOwnedRevealBrush(key, Colors.Green);
            Check(ReferenceEquals(held, resumed) && ReferenceEquals(resources[key], held) && held.Color == Colors.Green &&
                held.FallbackColor == normal.FallbackColor && held.Opacity == normal.Opacity &&
                held.TargetTheme == normal.TargetTheme && held.AlwaysUseFallback == normal.AlwaysUseFallback &&
                ContrastBrushState(normal).Equals(beforeNormal),
                "Normal return reinstalls the same held reveal with the new accent and the original reveal metadata, without changing the backing resource.");
            log.AppendLine("PASS: Appearance.RetainedRevealTypeTransition — an isolated merged resource changes Reveal→Solid→Reveal through actual owning install/removal helpers; held color/fallback/opacity/fallback policy and normal identity/metadata are checked. This is not a natural popup capture or Windows contrast switch.");
        }
        finally
        {
            resources.Remove(key);
            resources.MergedDictionaries.Remove(backing);
            ThemeSettingsService.TestForgetOwnedResourceBrush(key);
            restorePresentation();
        }
    }

    private static bool ContrastBrushMatchesSystem(Brush owned, Brush system) =>
        owned is RevealBackgroundBrush reveal && system is SolidColorBrush solid
            ? reveal.Color == solid.Color && reveal.FallbackColor == solid.Color &&
                reveal.Opacity == solid.Opacity && reveal.AlwaysUseFallback
            : ContrastBrushState(owned).Equals(ContrastBrushState(system));

    private static (Color Color, double Opacity, Color Fallback, ApplicationTheme Target, bool AlwaysFallback) ContrastBrushState(Brush brush) => brush switch
    {
        SolidColorBrush solid => (solid.Color, solid.Opacity, default, default, false),
        RevealBackgroundBrush reveal => (reveal.Color, reveal.Opacity, reveal.FallbackColor, reveal.TargetTheme, reveal.AlwaysUseFallback),
        _ => throw new InvalidOperationException("Unexpected owned contrast brush: " + brush.GetType().Name)
    };
}
