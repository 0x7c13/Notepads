// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Controls;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Views.Settings;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class AppearanceFeatureTests
{
    private static async Task CheckControlStateResourcesAsync(FeatureTestHost host, StringBuilder log)
    {
        var app = Application.Current.Resources;
        var actual = SurfaceTheme(app, "HighContrast");
        foreach (var (key, role) in new[]
        {
            ("NotepadsControlAccentBrush", "SystemColorHighlightColor"),
            ("NotepadsControlAccentDisabledBrush", "SystemColorGrayTextColor"),
            ("NotepadsNavigationSelectionIndicatorBrush", "SystemColorHighlightTextColor"),
            ("NotepadsToggleOnKnobBrush", "SystemColorHighlightTextColor"),
            ("NotepadsAppBarBaseForegroundBrush", "SystemColorWindowTextColor"),
            ("NotepadsAppBarPointerForegroundBrush", "SystemColorHighlightTextColor"),
            ("NotepadsAppBarDisabledForegroundBrush", "SystemColorGrayTextColor"),
            ("NotepadsStatusForegroundBrush", "SystemColorWindowTextColor"),
            ("NotepadsStatusPointerBackgroundBrush", "SystemColorWindowColor"),
            ("NotepadsStatusPointerBorderBrush", "SystemColorHighlightColor")
        }) Check(SurfaceColor(actual[key]) == (Color)app[role], "The compiled HC control role matches the current system role: " + key);
        Check(((Thickness)actual["NotepadsCustomSearchUrlBorderThickness"]).Left == 1 &&
            (double)actual["NotepadsAppBarDisabledOpacity"] == 1 && (double)actual["NotepadsAppBarShortcutOpacity"] == 1,
            "Compiled HC URL boundaries and command text do not disappear through zero borders or normal-mode fading.");
        var root = (Panel)host.Page.Content;
        var status = Named<Grid>(host.Page, "StatusBar");
        foreach (var white in new[] { false, true })
        {
            var window = white ? Colors.White : Colors.Black;
            var windowText = white ? Colors.Black : Colors.White;
            var highlight = white ? Colors.Blue : Colors.Cyan;
            var highlightText = white ? Colors.White : Colors.Black;
            var gray = white ? Colors.Gray : Colors.Silver;
            var fixture = new StackPanel { Width = 600, RequestedTheme = ElementTheme.Light, Background = new SolidColorBrush(window),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
            var values = new Dictionary<string, Color>();
            void Roles(Color color, params string[] keys) { foreach (var key in keys) values[key] = color; }
            Roles(window, "ToggleSwitchKnobFillOnDisabled", "NavigationViewItemBackground", "RadioButtonOuterEllipseFill", "AppBarButtonBackgroundDisabled",
                "SetsViewBackground", "SetsContentHostBackgroundBrush", "SetsViewItemHeaderBackgroundSelected", "NotepadsStatusPointerBackgroundBrush", "SystemControlBackgroundAccentBrush");
            Roles(windowText, "SystemControlForegroundAccentBrush", "NavigationViewItemForeground", "NotepadsAppBarBaseForegroundBrush",
                "NotepadsStatusForegroundBrush", "SetsViewCloseForegroundBrush", "SetsViewItemHeaderForegroundSelected", "SystemControlForegroundTransparentBrush", "SystemControlForegroundBaseHighBrush");
            Roles(highlight, "NotepadsControlAccentBrush", "NotepadsSliderThumbBackgroundPointerOver", "AppBarButtonBackgroundPointerOver",
                "AppBarButtonBackgroundPressed", "SetsViewClosePointerBackgroundBrush", "SetsViewClosePressedBackgroundBrush", "NotepadsStatusPointerBorderBrush", "SystemControlHighlightTransparentBrush", "SystemControlHighlightAccentBrush");
            Roles(highlightText, "NotepadsToggleOnKnobBrush", "NotepadsNavigationSelectionIndicatorBrush", "NotepadsAppBarPointerForegroundBrush",
                "SetsViewClosePointerForegroundBrush");
            Roles(gray, "NotepadsControlAccentDisabledBrush", "ToggleSwitchFillOnDisabled", "ToggleSwitchStrokeOnDisabled",
                "NotepadsAppBarDisabledForegroundBrush", "SystemControlDisabledBaseMediumLowBrush");
            Roles(Colors.Transparent, "SystemControlTransparentBrush");
            foreach (var suffix in new[] { "PointerOver", "Pressed", "Selected", "SelectedPointerOver", "SelectedPressed" })
            {
                Roles(highlight, "NavigationViewItemBackground" + suffix);
                Roles(highlightText, "NavigationViewItemForeground" + suffix);
            }
            foreach (var entry in values) fixture.Resources[entry.Key] = new SolidColorBrush(entry.Value);
            foreach (var key in new[] { "NotepadsAppBarDisabledOpacity", "NotepadsAppBarShortcutOpacity" })
                fixture.Resources[key] = 1d;
            fixture.Resources["NotepadsStatusPointerBorderThickness"] = new Thickness(1);
            var toggleStyles = SurfaceDictionaryWithOverrides("Resource/CustomToggleSwitchStyle.xaml");
            var sliderStyles = SurfaceDictionaryWithOverrides("Resource/CustomSliderStyle.xaml");
            var radioStyles = SurfaceDictionaryWithOverrides("Resource/CustomRadioButtonStyle.xaml");
            var navigationStyles = SurfaceDictionaryWithOverrides("Resource/CustomNavigationViewItemStyle.xaml");
            var commandStyles = SurfaceDictionaryWithOverrides("Resource/CustomAppBarButtonStyle.xaml");
            var setsStyles = SurfaceDictionaryWithOverrides("Controls/SetsView/SetsView.xaml");
            foreach (var styles in new[] { toggleStyles, sliderStyles, radioStyles, navigationStyles, commandStyles, setsStyles })
            {
                foreach (var entry in values) styles[entry.Key] = fixture.Resources[entry.Key];
                fixture.Resources.MergedDictionaries.Add(styles);
            }
            void ApplyPalette(FrameworkElement element)
            {
                foreach (var entry in values) element.Resources[entry.Key] = fixture.Resources[entry.Key];
                element.Resources["NotepadsAppBarDisabledOpacity"] = 1d;
                element.Resources["NotepadsAppBarShortcutOpacity"] = 1d;
                element.Resources["NotepadsStatusPointerBorderThickness"] = new Thickness(1);
            }
            var toggle = new ToggleSwitch { Style = (Style)toggleStyles["CustomToggleSwitchStyle"], IsOn = true };
            var slider = new Slider { Style = (Style)sliderStyles["CustomSliderStyle"], Value = 50, Height = 60 };
            var radio = new RadioButton { Style = (Style)radioStyles["CustomRadioButtonStyle"], IsChecked = true };
            var find = new FindAndReplaceControl { RequestedTheme = ElementTheme.Dark };
            var navigation = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsPaneOpen = true, IsSettingsVisible = false, Height = 110 };
            var item = new NavigationViewItem { Style = (Style)navigationStyles["CustomNavigationViewItemStyle"], Content = "Palette navigation", Icon = new FontIcon { Glyph = "\uE771" } };
            navigation.MenuItems.Add(item);
            navigation.SelectedItem = item;
            var command = new AppBarButton { Style = (Style)commandStyles["CustomAppBarButtonLabelToRightStyle"], Icon = new SymbolIcon(Symbol.Refresh),
                Label = "Reset", KeyboardAcceleratorTextOverride = "Ctrl+0" };
            var statusText = new TextBlock { Text = "Status palette", Style = (Style)status.Resources["StatusBarTextBlockStyle"] };
            var statusButton = new Button { Content = statusText, Style = (Style)status.Resources["StatusBarButtonStyle"] };
            var sets = new SetsView { Style = (Style)setsStyles[typeof(SetsView)], Height = 90 };
            var tab = new SetsViewItem { Style = (Style)setsStyles[typeof(SetsViewItem)], Header = "Closable palette tab", IsClosable = true,
                Content = new TextBlock { Text = "Palette content", Foreground = new SolidColorBrush(windowText) } };
            foreach (var element in new FrameworkElement[] { toggle, slider, radio, find, navigation, item, command, statusButton, sets, tab }) ApplyPalette(element);
            sets.Items.Add(tab);
            sets.SelectedItem = tab;
            foreach (var element in new UIElement[] { toggle, slider, radio, find, navigation, command, statusButton, sets }) fixture.Children.Add(element);
            Grid.SetRowSpan(fixture, root is Grid grid ? Math.Max(1, grid.RowDefinitions.Count) : 1);
            root.Children.Add(fixture);
            try
            {
                host.Page.UpdateLayout();
                await UntilAsync(() => toggle.IsLoaded && slider.IsLoaded && radio.IsLoaded && find.IsLoaded && item.IsLoaded && command.IsLoaded && tab.IsLoaded,
                    "Black/white semantic-role fixtures load the real production control templates.");
                await AccessibilityFeatureTests.CheckDecorativeButtonTextAsync(command, "LabelText", "ShortcutText");
                find.RequestedTheme = ElementTheme.Light;
                var optionIndicator = Named<Border>(find, "OptionButtonSelectionIndicator");
                await UntilAsync(() => find.ActualTheme == ElementTheme.Light && SurfaceColor(optionIndicator.BorderBrush) == highlight,
                    "The real Find option indicator uses Highlight, distinct from the SDK ButtonFace background-accent role.");
                var bounds = Descendants(toggle).OfType<Shape>().Single(shape => shape.Name == "SwitchKnobBounds");
                var knob = Descendants(toggle).OfType<Shape>().Single(shape => shape.Name == "SwitchKnobOn");
                foreach (var state in new[] { "Normal", "PointerOver", "Pressed" })
                {
                    Check(VisualStateManager.GoToState(toggle, state, false), "The toggle provides " + state);
                    await UntilAsync(() => SurfaceColor(bounds.Fill) == highlight && SurfaceColor(knob.Fill) == highlightText,
                        "The On toggle pairs Highlight pill and HighlightText knob in " + state);
                }
                toggle.IsEnabled = false;
                Check(VisualStateManager.GoToState(toggle, "Disabled", false), "The toggle provides Disabled.");
                await UntilAsync(() => SurfaceColor(bounds.Fill) == gray && SurfaceColor(knob.Fill) == window,
                    "The disabled On toggle retains a separate GrayText pill and Window knob.");
                foreach (var orientation in new[] { Orientation.Horizontal, Orientation.Vertical })
                {
                    slider.IsEnabled = true;
                    slider.Orientation = orientation;
                    slider.ApplyTemplate();
                    slider.UpdateLayout();
                    var decrease = Descendants(slider).OfType<Shape>().Single(shape => shape.Name ==
                        (orientation == Orientation.Horizontal ? "HorizontalDecreaseRect" : "VerticalDecreaseRect"));
                    foreach (var state in new[] { "Normal", "PointerOver", "Pressed" })
                    {
                        Check(VisualStateManager.GoToState(slider, state, false), "The slider provides " + state);
                        await UntilAsync(() => SurfaceColor(decrease.Fill) == highlight, "The active slider track uses Highlight in " + orientation + "/" + state);
                    }
                    slider.IsEnabled = false;
                    Check(VisualStateManager.GoToState(slider, "Disabled", false), "The slider provides Disabled.");
                    await UntilAsync(() => SurfaceColor(decrease.Fill) == gray, "The disabled slider track uses GrayText in " + orientation);
                }
                var presenter = Descendants(item).OfType<NavigationViewItemPresenter>().Single();
                var navigationRoot = Descendants(presenter).OfType<Grid>().First(element => element.Name == "LayoutRoot");
                var icon = Descendants(presenter).OfType<ContentPresenter>().Single(element => element.Name == "Icon");
                var label = Descendants(presenter).OfType<ContentPresenter>().Single(element => element.Name == "ContentPresenter");
                var indicator = Descendants(presenter).OfType<Shape>().Single(element => element.Name == "SelectionIndicator");
                foreach (var state in new[] { "PointerOver", "Pressed", "Selected", "PointerOverSelected", "PressedSelected" })
                {
                    Check(VisualStateManager.GoToState(presenter, state, false), "The actual left navigation presenter provides " + state);
                    await UntilAsync(() => SurfaceColor(navigationRoot.Background) == highlight && SurfaceColor(icon.Foreground) == highlightText &&
                        SurfaceColor(label.Foreground) == highlightText && SurfaceColor(indicator.Fill) == highlightText,
                        "Icon, text and selection marker pair HighlightText with Highlight in left navigation " + state);
                }
                var checkOuter = Descendants(radio).OfType<Shape>().Single(shape => shape.Name == "CheckOuterEllipse");
                var checkGlyph = Descendants(radio).OfType<Shape>().Single(shape => shape.Name == "CheckGlyph");
                foreach (var state in new[] { "Normal", "PointerOver", "Pressed" })
                {
                    Check(VisualStateManager.GoToState(radio, state, false), "The checked radio provides " + state);
                    await UntilAsync(() => checkOuter.Opacity > 0 && checkGlyph.Opacity > 0 && SurfaceColor(checkOuter.Fill).A == 0 &&
                        SurfaceColor(checkOuter.Stroke) == windowText && SurfaceColor(checkGlyph.Fill) == windowText,
                        "Checked radio ring and dot stay distinct across a truly transparent center in " + state);
                }
                var close = Descendants(tab).OfType<Button>().Single(button => button.Name == "CloseButton");
                var closeRoot = Descendants(close).OfType<Grid>().Single(element => element.Name == "RootGrid");
                var closeText = Descendants(close).OfType<ContentPresenter>().Single(element => element.Name == "ContentPresenter");
                var closeBorder = Descendants(tab).OfType<Border>().Single(element => element.Name == "CloseButtonBorder");
                foreach (var state in new[] { "Selected", "PointerOver", "PointerOverSelected", "PressedSelected" })
                {
                    Check(VisualStateManager.GoToState(tab, state, false) && VisualStateManager.GoToState(close, "Normal", false),
                        "The actual tab and its normal close button enter " + state);
                    await UntilAsync(() => SurfaceColor(closeBorder.Background).A == 0 && SurfaceColor(closeRoot.Background).A == 0 &&
                        SurfaceColor(closeText.Foreground) == windowText,
                        "A normal close glyph keeps the Window surface through the tab's transparent close host in " + state);
                    close.IsEnabled = false;
                    Check(VisualStateManager.GoToState(close, "Disabled", false), "The tab close button provides Disabled.");
                    await UntilAsync(() => SurfaceColor(closeBorder.Background).A == 0 && SurfaceColor(closeRoot.Background).A == 0 &&
                        SurfaceColor(closeText.Foreground) == gray,
                        "A disabled close glyph also keeps the Window surface in " + state);
                    close.IsEnabled = true;
                }
                var commandRoot = Descendants(command).OfType<Border>().Single(element => element.Name == "Root");
                var commandIcon = Descendants(command).OfType<ContentPresenter>().Single(element => element.Name == "IconPresenter");
                var commandLabel = Descendants(command).OfType<TextBlock>().Single(element => element.Name == "LabelText");
                var commandShortcut = Descendants(command).OfType<TextBlock>().Single(element => element.Name == "ShortcutText");
                var statusPresenter = Descendants(statusButton).OfType<ContentPresenter>().Single(element => element.Name == "Presenter");
                foreach (var state in new[] { "PointerOver", "Pressed" })
                {
                    Check(VisualStateManager.GoToState(close, state, false) && VisualStateManager.GoToState(command, state, false) &&
                        VisualStateManager.GoToState(statusButton, state, false), "Close/command/status templates provide " + state);
                    await UntilAsync(() => SurfaceColor(closeRoot.Background) == highlight && SurfaceColor(closeText.Foreground) == highlightText &&
                        SurfaceColor(commandRoot.Background) == highlight && SurfaceColor(commandIcon.Foreground) == highlightText &&
                        SurfaceColor(commandLabel.Foreground) == highlightText && SurfaceColor(commandShortcut.Foreground) == highlightText,
                        "Close and command icon/label/shortcut pair HighlightText with Highlight in " + state);
                    Check(SurfaceColor(statusPresenter.Background) == window && SurfaceColor(statusText.Foreground) == windowText &&
                        SurfaceColor(statusPresenter.BorderBrush) == highlight && statusPresenter.BorderThickness.Left == 1,
                        "Status text and existing accent icons keep a Window surface with a visible Highlight outline.");
                }
                command.IsEnabled = false;
                Check(VisualStateManager.GoToState(command, "Disabled", false), "Command provides Disabled.");
                Check(commandRoot.Opacity == 1 && commandShortcut.Opacity == 1 && SurfaceColor(commandIcon.Foreground) == gray &&
                    SurfaceColor(commandLabel.Foreground) == gray && SurfaceColor(commandShortcut.Foreground) == gray,
                    "HC command text uses GrayText without multiplying normal-mode opacity fades.");
                var outer = Descendants(radio).OfType<Shape>().Single(shape => shape.Name == "OuterEllipse");
                var replacement = new SolidColorBrush(white ? Colors.Black : Colors.White);
                var radioRoot = Descendants(radio).OfType<Grid>().Single(element => element.Name == "RootGrid");
                var radioGroups = VisualStateManager.GetVisualStateGroups(radioRoot);
                var commonStates = radioGroups.Single(group => group.Name == "CommonStates");
                var checkStates = radioGroups.Single(group => group.Name == "CheckStates");
                var normalCompleted = commonStates.CurrentState?.Name == "Normal";
                var uncheckedCompleted = checkStates.CurrentState?.Name == "Unchecked";
                var fixtureThemeChanges = 0;
                var radioThemeChanges = 0;
                var templateThemeChanges = 0;
                void NormalCompleted(object sender, VisualStateChangedEventArgs args) => normalCompleted = args.NewState?.Name == "Normal";
                void UncheckedCompleted(object sender, VisualStateChangedEventArgs args) => uncheckedCompleted = args.NewState?.Name == "Unchecked";
                void FixtureThemeChanged(FrameworkElement sender, object args) => ++fixtureThemeChanges;
                void RadioThemeChanged(FrameworkElement sender, object args) => ++radioThemeChanges;
                void TemplateThemeChanged(FrameworkElement sender, object args) => ++templateThemeChanges;
                object PressedFill() => commonStates.States.Single(state => state.Name == "Pressed").Storyboard.Children
                    .OfType<Windows.UI.Xaml.Media.Animation.ObjectAnimationUsingKeyFrames>()
                    .Single(animation => Windows.UI.Xaml.Media.Animation.Storyboard.GetTargetName(animation) == "OuterEllipse" &&
                        Windows.UI.Xaml.Media.Animation.Storyboard.GetTargetProperty(animation) == "Fill").KeyFrames.Single().Value;
                void ObserveRadio(string phase)
                {
                    try
                    {
                        LogSurfaceResourceObservation(log,
                            "RadioBaseReplacement/" + (white ? "White" : "Black") + "/" + phase,
                            ("fixtureRequested", () => fixture.RequestedTheme), ("fixtureActual", () => fixture.ActualTheme),
                            ("radioRequested", () => radio.RequestedTheme), ("radioActual", () => radio.ActualTheme),
                            ("templateRequested", () => radioRoot.RequestedTheme), ("templateActual", () => radioRoot.ActualTheme),
                            ("themeChanges", () => fixtureThemeChanges + "/" + radioThemeChanges + "/" + templateThemeChanges),
                            ("commonState", () => commonStates.CurrentState?.Name), ("checkState", () => checkStates.CurrentState?.Name),
                            ("stateCompleted", () => normalCompleted + "/" + uncheckedCompleted),
                            ("isChecked", () => radio.IsChecked), ("isEnabled", () => radio.IsEnabled),
                            ("outer", () => outer), ("currentOuter", () => Descendants(radio).OfType<Shape>().Single(shape => shape.Name == "OuterEllipse")),
                            ("outerOpacity", () => outer.Opacity), ("checkedOpacity", () => checkOuter.Opacity + "/" + checkGlyph.Opacity),
                            ("effectiveFill", () => outer.Fill), ("baseFill", () => outer.GetAnimationBaseValue(Shape.FillProperty)),
                            ("pressedFill", PressedFill), ("replacement", () => replacement),
                            ("effectiveIsReplacement", () => ReferenceEquals(outer.Fill, replacement)),
                            ("baseIsReplacement", () => ReferenceEquals(outer.GetAnimationBaseValue(Shape.FillProperty), replacement)),
                            ("effectiveIsPressed", () => ReferenceEquals(outer.Fill, PressedFill())),
                            ("fixtureKey", () => fixture.Resources["RadioButtonOuterEllipseFill"]),
                            ("controlKey", () => radio.Resources["RadioButtonOuterEllipseFill"]),
                            ("wrapperKey", () => radioStyles["RadioButtonOuterEllipseFill"]));
                    }
                    catch { /* Also contain observation argument/closure allocation failures. */ }
                }
                try
                {
                    commonStates.CurrentStateChanged += NormalCompleted;
                    checkStates.CurrentStateChanged += UncheckedCompleted;
                    fixture.ActualThemeChanged += FixtureThemeChanged;
                    radio.ActualThemeChanged += RadioThemeChanged;
                    radioRoot.ActualThemeChanged += TemplateThemeChanged;
                    ObserveRadio("before-state-reset");
                    // The base Fill probe must leave the preceding Pressed storyboard,
                    // which animates a different resource key on this same ellipse.
                    radio.IsChecked = false;
                    Check(VisualStateManager.GoToState(radio, "Unchecked", false) && VisualStateManager.GoToState(radio, "Normal", false),
                        "The radio base resource probe requests the real Unchecked and Normal states.");
                    await UntilAsync(() => normalCompleted && uncheckedCompleted &&
                        commonStates.CurrentState?.Name == "Normal" && checkStates.CurrentState?.Name == "Unchecked" && radio.IsChecked == false &&
                        outer.Opacity > 0 && checkOuter.Opacity == 0 && checkGlyph.Opacity == 0 &&
                        ReferenceEquals(outer.Fill, outer.GetAnimationBaseValue(Shape.FillProperty)),
                        "The radio Unchecked/Normal transitions complete and release the Pressed Fill animation before replacing its base resource.");
                    ObserveRadio("state-isolated");
                    fixture.Resources["RadioButtonOuterEllipseFill"] = replacement;
                    radio.Resources["RadioButtonOuterEllipseFill"] = replacement;
                    radioStyles["RadioButtonOuterEllipseFill"] = replacement;
                    ObserveRadio("resource-replaced");
                    fixture.RequestedTheme = ElementTheme.Dark;
                    await UntilAsync(() => fixture.ActualTheme == ElementTheme.Dark, "Radio resource replacement processes Dark.");
                    ObserveRadio("after-Dark");
                    fixture.RequestedTheme = ElementTheme.Light;
                    await UntilAsync(() => fixture.ActualTheme == ElementTheme.Light && ReferenceEquals(outer.Fill, replacement),
                        "The actual radio outer fill re-resolves a replacement resource through a Light/Dark cycle instead of retaining StaticResource.");
                    ObserveRadio("after-Light");
                }
                catch
                {
                    ObserveRadio("failure");
                    throw;
                }
                finally
                {
                    commonStates.CurrentStateChanged -= NormalCompleted;
                    checkStates.CurrentStateChanged -= UncheckedCompleted;
                    fixture.ActualThemeChanged -= FixtureThemeChanged;
                    radio.ActualThemeChanged -= RadioThemeChanged;
                    radioRoot.ActualThemeChanged -= TemplateThemeChanged;
                }
            }
            finally { root.Children.Remove(fixture); find.Dispose(); }
        }
        var settings = await SettingsAsync<TextAndEditorSettingsPage>(host.Page, "TextAndEditor");
        var url = Named<TextBox>(settings, "CustomSearchUrl");
        var oldTheme = url.RequestedTheme;
        var hadBorderProbe = url.Resources.Keys.Contains("NotepadsCustomSearchUrlBorderThickness");
        var oldBorderProbe = hadBorderProbe ? url.Resources["NotepadsCustomSearchUrlBorderThickness"] : null;
        try
        {
            url.StartBringIntoView();
            url.Resources["NotepadsCustomSearchUrlBorderThickness"] = actual["NotepadsCustomSearchUrlBorderThickness"];
            url.RequestedTheme = ElementTheme.Dark;
            await UntilAsync(() => url.ActualTheme == ElementTheme.Dark, "The actual URL input processes its private HC thickness resource.");
            url.RequestedTheme = ElementTheme.Light;
            url.ApplyTemplate();
            url.UpdateLayout();
            await UntilAsync(() => url.ActualTheme == ElementTheme.Light && url.BorderThickness.Left == 1,
                "The actual CustomSearchUrl consumes the HC border thickness instead of a local zero.");
            var inputBorder = Descendants(url).OfType<Border>().Single(element => element.Name == "BorderElement");
            Check(inputBorder.BorderThickness.Left == 1, "The production URL template retains a rendered boundary on the Window-colored input.");
        }
        finally
        {
            if (hadBorderProbe) url.Resources["NotepadsCustomSearchUrlBorderThickness"] = oldBorderProbe;
            else url.Resources.Remove("NotepadsCustomSearchUrlBorderThickness");
            url.RequestedTheme = oldTheme;
        }
        log.AppendLine("PASS: Appearance.ControlStateRoles — actual Toggle/Slider/Nav/tab-close/AppBar/status/radio templates receive explicit private Black/White role palettes; active/disabled channels and resource replacement are distinguished. Compiled HC keys are checked separately; this is not a Windows HC switch or pixel test.");
    }
}
