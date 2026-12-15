// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Controls;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Views.Settings;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Shapes;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class AppearanceFeatureTests
{
    private static async Task CheckSurfaceResourcesAsync(FeatureTestHost host, StringBuilder log)
    {
        var app = Application.Current.Resources;
        var window = (Color)app["SystemColorWindowColor"];
        var windowText = (Color)app["SystemColorWindowTextColor"];
        var highlight = (Color)app["SystemColorHighlightColor"];
        var highlightText = (Color)app["SystemColorHighlightTextColor"];
        var grayText = (Color)app["SystemColorGrayTextColor"];
        var actualHighContrast = new AccessibilitySettings().HighContrast;
        Check(SurfaceColor(SurfaceTheme(host.Page.Resources, "HighContrast")["ComboBoxItemPillFillBrush"]) == highlightText,
            "The compiled ComboBox selection pill uses HighlightText on its Highlight selected-item surface.");
        await CheckTransparentPageBackgroundsAsync(host, log);
        var setsResources = SurfaceDictionary("Controls/SetsView/SetsView.xaml");
        var textResources = SurfaceDictionary("Resource/TransparentTextBoxStyle.xaml");
        var dismissResources = SurfaceDictionary("Resource/DismissButtonStyle.xaml");
        var panel = new SettingsPanel();
        var editor = (TextEditor)host.Core.GetSelectedReadyEditor();
        var appContrast = SurfaceTheme(app, "HighContrast");
        var setsContrast = SurfaceTheme(setsResources, "HighContrast");
        Check(SurfaceColor(appContrast["NotepadsDescriptionForegroundBrush"]) == windowText,
            "The actual compiled description contrast resource uses system WindowText, independent of the SDK ButtonText aliases.");
        Check(SurfaceColor(SurfaceTheme(panel.Resources, "HighContrast")["SettingsPanelBackgroundBrush"]) == window &&
            SurfaceColor(SurfaceTheme(textResources, "HighContrast")["CustomTextBoxBackground"]) == window &&
            SurfaceColor(SurfaceTheme(editor.Resources, "HighContrast")["SplitViewBackgroundThemeBrush"]) == window,
            "Actual compiled Settings, custom URL and preview/status contrast surfaces use the system Window color.");
        foreach (var key in new[] { "SetsViewBackground", "SetsContentHostBackgroundBrush", "SetsViewItemDragBackground",
            "SetsViewItemHeaderBackgroundSelected", "SetsViewItemHeaderBackgroundPointerOver", "SetsViewItemHeaderBackgroundPressed" })
            Check(SurfaceColor(setsContrast[key]) == window, "The actual contrast tab/content surface uses Window: " + key);
        foreach (var key in new[] { "SetsViewItemHeaderForeground", "SetsViewItemHeaderForegroundPressed",
            "SetsViewItemHeaderForegroundSelected", "SetsViewItemHeaderForegroundPointerOver" })
            Check(SurfaceColor(setsContrast[key]) == windowText, "The actual contrast tab label uses WindowText: " + key);
        Check(SurfaceColor(setsContrast["SetsViewItemHeaderForegroundDisabled"]) == grayText &&
            SurfaceColor(setsContrast["SetsViewSelectionIndicatorForeground"]) == highlight,
            "Contrast tab disabled text and selection markers keep their distinct GrayText and Highlight roles.");
        var dismissContrast = SurfaceTheme(dismissResources, "HighContrast");
        Check(SurfaceColor(dismissContrast["NotepadsDismissPointerForegroundBrush"]) == highlightText &&
            SurfaceColor(dismissContrast["NotepadsDismissPointerBackgroundBrush"]) == highlight &&
            SurfaceColor(dismissContrast["NotepadsDismissBorderBrush"]) == windowText,
            "The compiled dismiss-button contrast resources pair HighlightText/Highlight and outline the normal Window surface.");
        foreach (var theme in new[] { "Light", "Dark" })
        {
            var expected = theme == "Light" ? Color.FromArgb(64, 255, 255, 255) : Color.FromArgb(64, 0, 0, 0);
            Check(SurfaceColor(SurfaceTheme(setsResources, theme)["SetsContentHostBackgroundBrush"]) == expected &&
                SurfaceColor(SurfaceTheme(setsResources, theme)["SetsViewItemHeaderBackgroundPressed"]) == expected,
                "Separating the content-host role preserves its original normal RGBA: " + theme);
            var split = (SolidColorBrush)SurfaceTheme(editor.Resources, theme)["SplitViewBackgroundThemeBrush"];
            var expectedSplit = new SolidColorBrush(theme == "Light" ? Colors.White : Colors.Black) { Opacity = theme == "Light" ? .4 : .25 };
            log.AppendLine($"OBS: SplitViewOpacity/{theme} expectedProjected={expectedSplit.Opacity:R} actual={split.Opacity:R}.");
            Check(split.Color == expectedSplit.Color && split.Opacity == expectedSplit.Opacity,
                "Normal preview/status translucency is preserved: " + theme);
        }

        foreach (var forceContrastResources in new[] { false, true })
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            var setsStyles = SurfaceDictionary("Controls/SetsView/SetsView.xaml");
            var textStyles = SurfaceDictionary("Resource/TransparentTextBoxStyle.xaml");
            var dismissStyles = SurfaceDictionary("Resource/DismissButtonStyle.xaml");
            if (forceContrastResources)
                foreach (var styles in new[] { setsStyles, textStyles, dismissStyles }) SelectContrastSurfaceResources(styles);
            var contrast = forceContrastResources || actualHighContrast;
            var fixture = new StackPanel
            {
                RequestedTheme = theme, Width = 600, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false
            };
            fixture.Resources.MergedDictionaries.Add(setsStyles);
            fixture.Resources.MergedDictionaries.Add(textStyles);
            fixture.Resources.MergedDictionaries.Add(dismissStyles);
            if (forceContrastResources)
                fixture.Resources["NotepadsDescriptionForegroundBrush"] = appContrast["NotepadsDescriptionForegroundBrush"];
            var description = new TextBlock { Text = "Description resource regression", Style = (Style)app["DescriptionTextBlockStyle"] };
            if (forceContrastResources) description.Resources["NotepadsDescriptionForegroundBrush"] = appContrast["NotepadsDescriptionForegroundBrush"];
            var input = new TextBox { Text = "https://example.test/?q={0}", Style = (Style)textStyles["TransparentTextBoxStyle"] };
            var dismiss = new Button { Content = "X", Style = (Style)dismissStyles["DismissButtonStyle"] };
            var sets = new SetsView { Style = (Style)setsStyles[typeof(SetsView)], Height = 180 };
            var markerColor = contrast ? highlight : ThemeSettingsService.AppAccentColor;
            var marker = new FontIcon { Glyph = "\uF127", Foreground = new SolidColorBrush(markerColor) };
            var tab = new SetsViewItem
            {
                Style = (Style)setsStyles[typeof(SetsViewItem)], Header = "Modified tab",
                Icon = marker, SelectionIndicatorForeground = new SolidColorBrush(markerColor),
                Content = new TextBlock { Text = "Pending/failed content surface", Foreground = new SolidColorBrush(contrast ? windowText :
                    theme == ElementTheme.Light ? Colors.Black : Colors.White) }
            };
            sets.Items.Add(tab);
            sets.SelectedItem = tab;
            foreach (var element in new UIElement[] { description, input, dismiss, sets }) fixture.Children.Add(element);
            var root = (Panel)host.Page.Content;
            Grid.SetRowSpan(fixture, root is Grid grid ? Math.Max(1, grid.RowDefinitions.Count) : 1);
            Canvas.SetZIndex(fixture, 1000);
            root.Children.Add(fixture);
            try
            {
                host.Page.UpdateLayout();
                await UntilAsync(() => description.IsLoaded && input.IsLoaded && dismiss.IsLoaded && tab.IsLoaded &&
                    Descendants(sets).OfType<Grid>().Any(element => element.Name == "SetsContentHost"),
                    "Production surface styles and the tab/content template are loaded: " + theme + "/" + forceContrastResources);
                var normalText = theme == ElementTheme.Light ? Color.FromArgb(204, 0, 0, 0) : Color.FromArgb(204, 255, 255, 255);
                Check(SurfaceColor(description.Foreground) == (contrast ? windowText : normalText),
                    "The actual description style preserves normal RGBA and selects the compiled contrast foreground.");
                Check(SurfaceColor(input.Background) == (contrast ? window : theme == ElementTheme.Light
                    ? Color.FromArgb(179, 224, 224, 224) : Color.FromArgb(179, 30, 30, 30)),
                    "The production URL TextBox style preserves normal translucency and selects the compiled Window background.");
                var buttonRoot = Descendants(dismiss).OfType<Grid>().Single(element => element.Name == "RootGrid");
                var text = Descendants(dismiss).OfType<ContentPresenter>().Single(element => element.Name == "Text");
                var border = Descendants(dismiss).OfType<Border>().Single(element => element.Name == "TextBorder");
                foreach (var state in new[] { "PointerOver", "Pressed" })
                {
                    Check(VisualStateManager.GoToState(dismiss, state, false), "Dismiss style provides " + state);
                    var normalPointer = theme == ElementTheme.Light ? Color.FromArgb(51, 0, 0, 0) : Color.FromArgb(51, 255, 255, 255);
                    await UntilAsync(() => SurfaceColor(text.Foreground) == (contrast ? highlightText : normalPointer) &&
                        SurfaceColor(buttonRoot.Background) == (contrast ? highlight : Colors.Transparent),
                        "Actual dismiss " + state + " uses typed foreground/background brushes for " + theme + "/" + forceContrastResources);
                }
                Check(VisualStateManager.GoToState(dismiss, "Normal", false), "Dismiss style leaves the pressed state.");
                var seededBackground = new SolidColorBrush(Colors.Magenta);
                var seededBorder = new SolidColorBrush(Colors.Lime);
                buttonRoot.Background = seededBackground;
                border.BorderBrush = seededBorder;
                dismiss.IsEnabled = false;
                Check(VisualStateManager.GoToState(dismiss, "Disabled", false), "Dismiss style enters Disabled.");
                var disabled = VisualStateManager.GetVisualStateGroups(buttonRoot).Single(group => group.Name == "CommonStates")
                    .States.Single(state => state.Name == "Disabled");
                var backgroundAnimation = disabled.Storyboard.Children.OfType<ObjectAnimationUsingKeyFrames>().Single(animation =>
                    Storyboard.GetTargetName(animation) == "RootGrid" && Storyboard.GetTargetProperty(animation) == "Background");
                var borderAnimation = disabled.Storyboard.Children.OfType<ObjectAnimationUsingKeyFrames>().Single(animation =>
                    Storyboard.GetTargetName(animation) == "TextBorder" && Storyboard.GetTargetProperty(animation) == "BorderBrush");
                Check(!ReferenceEquals(buttonRoot.Background, seededBackground) && !ReferenceEquals(border.BorderBrush, seededBorder) &&
                    SurfaceColor(buttonRoot.Background) == SurfaceColor(backgroundAnimation.KeyFrames[0].Value) &&
                    SurfaceColor(border.BorderBrush) == SurfaceColor(borderAnimation.KeyFrames[0].Value) && text.Foreground is SolidColorBrush,
                    "Disabled overwrites distinct seeded colors on the real RootGrid/TextBorder rather than inert ContentPresenter properties.");

                var contentHost = Descendants(sets).OfType<Grid>().Single(element => element.Name == "SetsContentHost");
                var headerRoot = Descendants(tab).OfType<Grid>().First(element => element.Name == "LayoutRoot");
                var headerText = Descendants(tab).OfType<ContentPresenter>().Single(element =>
                    element.Name == "ContentPresenter" && Equals(element.Content, tab.Header));
                var selection = Descendants(tab).OfType<Rectangle>().Single(element => element.Name == "SelectionIndicator");
                var normalSurface = theme == ElementTheme.Light ? Color.FromArgb(64, 255, 255, 255) : Color.FromArgb(64, 0, 0, 0);
                Check(SurfaceColor(contentHost.Background) == (contrast ? window : normalSurface),
                    "The loaded pending/failed content host uses its own Window surface role while retaining normal RGBA.");
                foreach (var state in new[] { "Selected", "PointerOverSelected", "PressedSelected" })
                {
                    Check(VisualStateManager.GoToState(tab, state, false), "The real tab header provides " + state);
                    var expectedSurface = contrast ? window : state == "PointerOverSelected"
                        ? theme == ElementTheme.Light ? Color.FromArgb(38, 255, 255, 255) : Color.FromArgb(51, 0, 0, 0)
                        : normalSurface;
                    var expectedText = contrast ? windowText : theme == ElementTheme.Light ? Colors.Black : Colors.White;
                    await UntilAsync(() => SurfaceColor(headerRoot.Background) == expectedSurface &&
                        (contrast ? SurfaceColor(headerText.Foreground) == expectedText : true),
                        "Loaded tab states pair Window/WindowText in forced contrast and preserve normal header surfaces: " + state);
                    Check(SurfaceColor(marker.Foreground) == markerColor && SurfaceColor(selection.Fill) == markerColor && selection.Opacity == 1,
                        "Modified icon and selected strip preserve the effective normal/Highlight color on their header surface for " + state);
                }
            }
            finally { root.Children.Remove(fixture); }
        }
        log.AppendLine("PASS: Appearance.SurfaceResources — actual compiled HC role dictionaries and loaded description/URL/dismiss/tab/content templates; normal Light/Dark RGBA and discriminating Disabled targets. HC dictionaries are explicitly selected in local fixtures; this does not switch Windows contrast or validate black/white pixels or OS invalidation ordering.");
    }

    private static async Task CheckTransparentPageBackgroundsAsync(FeatureTestHost host, StringBuilder log)
    {
        async Task CheckBackgroundAsync(Control surface, Color buttonText, string name)
        {
            const string foregroundKey = "SystemControlForegroundTransparentBrush";
            const string transparentKey = "SystemControlTransparentBrush";
            var resources = surface.Resources;
            var hadForeground = resources.Keys.Contains(foregroundKey);
            var hadTransparent = resources.Keys.Contains(transparentKey);
            var oldForeground = hadForeground ? resources[foregroundKey] : null;
            var oldTransparent = hadTransparent ? resources[transparentKey] : null;
            var oldTheme = surface.RequestedTheme;
            try
            {
                // SDK HC ForegroundTransparent is solid ButtonText; only the
                // neutral Transparent role stays transparent in every theme.
                resources[foregroundKey] = new SolidColorBrush(buttonText);
                resources[transparentKey] = new SolidColorBrush(Colors.Transparent);
                surface.RequestedTheme = ElementTheme.Dark;
                await UntilAsync(() => surface.ActualTheme == ElementTheme.Dark, name + " processes its private dark role scope.");
                surface.RequestedTheme = ElementTheme.Light;
                await UntilAsync(() => surface.ActualTheme == ElementTheme.Light && SurfaceColor(surface.Background).A == 0,
                    name + " preserves the parent Window surface instead of painting solid ButtonText over it.");
            }
            finally
            {
                if (hadForeground) resources[foregroundKey] = oldForeground; else resources.Remove(foregroundKey);
                if (hadTransparent) resources[transparentKey] = oldTransparent; else resources.Remove(transparentKey);
                surface.RequestedTheme = oldTheme;
            }
        }
        foreach (var buttonText in new[] { Colors.White, Colors.Black })
        {
            await CheckBackgroundAsync(await SettingsAsync<TextAndEditorSettingsPage>(host.Page, "TextAndEditor"), buttonText, "Text/editor settings");
            await CheckBackgroundAsync(host.Page.TestFeatureSettingsPage, buttonText, "Settings shell");
            await CheckBackgroundAsync(await SettingsAsync<PersonalizationSettingsPage>(host.Page, "Personalization"), buttonText, "Personalization settings");
            await CheckBackgroundAsync(await SettingsAsync<AdvancedSettingsPage>(host.Page, "Advanced"), buttonText, "Advanced settings");
            await CheckBackgroundAsync(await SettingsAsync<AboutPage>(host.Page, "About"), buttonText, "About settings");
            await CheckBackgroundAsync((TextEditor)host.Core.GetSelectedReadyEditor(), buttonText, "Text editor");
        }
        log.AppendLine("PASS: Appearance.TransparentPageBackgrounds — all five loaded settings pages and the actual editor keep transparent backgrounds under private SDK-accurate Black/White ButtonText roles; each local resource/theme is restored. No OS contrast switch is claimed.");
    }

    private static ResourceDictionary SurfaceDictionary(string path) => new() { Source = new Uri("ms-appx:///" + path) };

    private static ResourceDictionary SurfaceDictionaryWithOverrides(string path)
    {
        // A dictionary with Source cannot accept local entries. Keep shipped
        // styles in the imported dictionary and private overrides in this scope.
        var resources = new ResourceDictionary();
        resources.MergedDictionaries.Add(SurfaceDictionary(path));
        return resources;
    }
    private static ResourceDictionary SurfaceTheme(ResourceDictionary resources, string theme) => (ResourceDictionary)resources.ThemeDictionaries[theme];
    private static Color SurfaceColor(object value) => value is SolidColorBrush solid ? solid.Color :
        throw new InvalidOperationException("A surface role must resolve to a SolidColorBrush, not " + (value?.GetType().Name ?? "null"));

    // Observations must never replace the test failure they are intended to explain.
    private static void LogSurfaceResourceObservation(StringBuilder log, string name,
        params (string Name, Func<object> Read)[] values)
    {
        try
        {
            var observation = new StringBuilder("OBS: " + name);
            foreach (var (field, read) in values)
            {
                observation.Append(' ').Append(field).Append('=');
                try { observation.Append(SurfaceObservationValue(read())); }
                catch (Exception error) { observation.Append("unavailable(").Append(error.GetType().Name).Append("/0x").Append(error.HResult.ToString("X8")).Append(')'); }
            }
            log.AppendLine(observation.ToString());
        }
        catch { /* Diagnostics are best effort, including formatting and log allocation. */ }
    }

    private static string SurfaceObservationValue(object value)
    {
        if (value == null) return "null";
        var identity = value.GetType().Name + "@" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value).ToString("X8");
        if (value is SolidColorBrush solid)
            return identity + "/color=" + solid.Color + "/opacity=" + solid.Opacity.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (value is Brush brush)
            return identity + "/opacity=" + brush.Opacity.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        return value is DependencyObject ? identity : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    // Select the shipped HC objects in a private resource scope. Unlike the raw
    // service policy seam, this actually exercises the compiled HC resource branch.
    private static void SelectContrastSurfaceResources(ResourceDictionary resources)
    {
        var contrast = SurfaceTheme(resources, "HighContrast");
        foreach (var theme in new[] { "Default", "Light", "Dark" })
        {
            if (!resources.ThemeDictionaries.TryGetValue(theme, out var value))
                resources.ThemeDictionaries[theme] = value = new ResourceDictionary();
            var target = (ResourceDictionary)value;
            foreach (var entry in contrast) target[entry.Key] = entry.Value;
        }
    }
}
