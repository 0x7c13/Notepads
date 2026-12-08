// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Controls;
using Windows.ApplicationModel.Resources.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class AppearanceFeatureTests
{
    private static async Task CheckNotificationTemplatesAsync(FeatureTestHost host, StringBuilder log)
    {
        var root = host.Page.Content as Panel ?? throw new InvalidOperationException("The test page must expose its root panel.");
        var resources = ResourceManager.Current.MainResourceMap.GetSubtree("Resources");
        var context = ResourceContext.GetForCurrentView();
        // The using-qualified attached-property key is normalized by MakePri.
        // Identify its unique UID resource without guessing that normalization.
        var dismissResource = resources.Single(resource => resource.Key.StartsWith("InAppNotification_DismissButton", StringComparison.Ordinal)).Value;
        var label = dismissResource.Resolve(context).ValueAsString;
        foreach (var explicitStyle in new[] { false, true })
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            var notification = new InAppNotification
            {
                RequestedTheme = theme, Content = "Notification template regression", Width = 420,
                Visibility = Visibility.Visible, IsHitTestVisible = false
            };
            if (explicitStyle)
            {
                var styles = new ResourceDictionary
                {
                    Source = new Uri("ms-appx:///Controls/InAppNotification/Styles/MSEdgeNotificationStyle.xaml")
                };
                notification.Style = (Style)styles["MSEdgeNotificationStyle"];
            }
            root.Children.Add(notification);
            try
            {
                await UntilAsync(() => notification.IsLoaded, "The default/MSEdge notification is loaded in the isolated real host.");
                notification.ApplyTemplate();
                notification.UpdateLayout();
                var dismiss = Descendants(notification).OfType<Button>().Single(button => button.Name == "PART_DismissButton");
                dismiss.ApplyTemplate();
                dismiss.UpdateLayout();
                await AccessibilityFeatureTests.CheckDecorativeButtonTextAsync(dismiss, "Text");
                Check(!string.IsNullOrWhiteSpace(label) && AutomationProperties.GetName(dismiss) == label,
                    "The actual template's dismiss button resolves its packaged localized UIA label.");
                var text = Descendants(dismiss).OfType<ContentPresenter>().Single(element => element.Name == "Text");
                Check(VisualStateManager.GoToState(dismiss, "PointerOver", false), "The notification dismiss button accepts its hover state.");
                if (!new AccessibilitySettings().HighContrast)
                    await UntilAsync(() => text.Foreground is SolidColorBrush foreground &&
                        (foreground.Color.R + foreground.Color.G + foreground.Color.B > 384) == (theme == ElementTheme.Dark),
                        "The actual hover foreground stays readable for the requested Light/Dark theme.");
                dismiss.IsEnabled = false;
                Check(VisualStateManager.GoToState(dismiss, "Disabled", false), "The notification dismiss button enters Disabled without invalid storyboard targets.");
                var buttonRoot = Descendants(dismiss).OfType<Grid>().Single(element => element.Name == "RootGrid");
                var border = Descendants(dismiss).OfType<Border>().Single(element => element.Name == "TextBorder");
                Check(buttonRoot.Background != null && border.BorderBrush != null &&
                    VisualStateManager.GetVisualStateGroups(buttonRoot).Single(group => group.Name == "CommonStates").CurrentState?.Name == "Disabled",
                    "Disabled targets the actual button grid background and border brush.");
            }
            finally { root.Children.Remove(notification); }
        }
        var translated = ResourceContext.GetForViewIndependentUse();
        foreach (var language in new[] { "en-US", "zh-CN", "fr-FR", "pt-BR", "de-DE", "ja-JP", "ar-YE" })
        {
            translated.Languages = new[] { language };
            Check(dismissResource.Resolve(translated).ValueAsString ==
                resources.GetValue("FindAndReplace_DismissButton/ToolTipService/ToolTip", translated).ValueAsString,
                "The packaged notification close label preserves the established translation: " + language);
        }
        log.AppendLine("PASS: Appearance.NotificationTemplate — actual default/MSEdge Light/Dark hover and Disabled states, current localized UIA label and seven packaged close translations; OS contrast switching remains external.");
    }
}
