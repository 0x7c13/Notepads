// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Views.Settings;
using Windows.UI.Xaml;
using Windows.ApplicationModel.Resources;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class AccessibilityFeatureTests
{
    private static AutomationPeer Action(Button button, string name)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button);
        Check(peer != null, "A presented action creates its native automation peer: " + button.Name);
        Check(peer.GetAutomationControlType() == AutomationControlType.Button &&
            peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider && peer.GetName() == name &&
            !string.IsNullOrWhiteSpace(name), "Accessible button exposes its localized action: " + button.Name +
            "; actual=" + peer.GetName() + "; expected=" + name);
        return peer;
    }

    internal static async Task CheckPageAsync(FeatureTestHost host, StringBuilder log)
    {
        var page = host.Page;
        var resources = ResourceLoader.GetForCurrentView();
        Action(Named<Button>(page, "MainMenuButton"), resources.GetString("MainMenu_AutomationName"));
        Action(Named<Button>(page, "NewSetButton"), Named<MenuFlyoutItem>(page, "MenuCreateNewButton").Text);

        var originalTab = host.Core.GetSelectedTab();
        await CheckPathContextAsync(host, saved: true);
        var newTab = await NewTabAsync(page, toolbar: true);
        await CheckPathContextAsync(host, saved: false);
        var close = Descendants(page.TestContainer(newTab)).OfType<Button>().Single(button => button.Name == "CloseButton");
        Action(close, resources.GetString("Tab_ContextFlyout_CloseButtonDisplayText"));
        Invoke(close);
        await UntilAsync(() => !host.Core.ContainsTab(newTab) && ReferenceEquals(host.Core.GetSelectedTab(), originalTab),
            "The named tab-close action closes the new clean tab and restores the original document.");
        var sets = Named<Notepads.Controls.SetsView>(page, "Sets");
        foreach (var (id, key) in new[] { ("SetsScrollBackButton", "Tabs_ScrollBack_AutomationName"),
            ("SetsScrollForwardButton", "Tabs_ScrollForward_AutomationName") })
        {
            var button = Descendants(sets).OfType<RepeatButton>().Single(control => control.Name == id);
            // Overflow buttons are collapsed until the strip needs scrolling.
            Check(AutomationProperties.GetName(button) == resources.GetString(key),
                "Tab-strip scroll names are localized even before overflow: " + id);
        }

        // Both the initial x:Load and a later recreation must expose real actions.
        for (var recreation = 0; recreation < 2; recreation++)
        {
            if (recreation != 0)
            {
                page.ShowHideStatusBar(false);
                page.ShowHideStatusBar(true);
            }
            await UntilAsync(() => page.TestFeatureStatusVisible, "Status actions finish loading.");
            foreach (var name in new[] { "PathIndicator", "LineColumnIndicator", "FontZoomIndicator", "LineEndingIndicator", "EncodingIndicator" })
            {
                var text = Named<TextBlock>(page, name);
                var button = Named<Button>(page, name + "Button");
                await UntilAsync(() => button.IsLoaded && button.ActualHeight > 0 && AutomationProperties.GetName(button) == text.Text,
                    "Status action finishes layout and its name follows the current value.");
                var peer = Action(button, text.Text);
                Check(button.IsEnabled && button.IsTabStop && peer.IsKeyboardFocusable() &&
                    AutomationProperties.GetAccessibilityView(text) == AccessibilityView.Raw && button.ActualHeight == 25,
                    "Status action is keyboard accessible, has one semantic owner and retains its height: " + name);
            }
            var language = Named<TextBlock>(page, "LanguageIndicator");
            await UntilAsync(() => AutomationProperties.GetName(Named<Button>(page, "LanguageIndicatorButton")) ==
                AutomationProperties.GetName(language), "Language action retains its detailed localized name.");
            Action(Named<Button>(page, "LanguageIndicatorButton"), AutomationProperties.GetName(language));
        }

        var editor = (TextEditor)host.Core.GetSelectedReadyEditor();
        var originalText = editor.GetText();
        editor.TypeText("temporary edit");
        Check(editor.IsModified, "The reload fixture has a real unsaved change.");
        await editor.ReloadFromEditingFileAsync();
        Check(editor.GetText() == originalText && !editor.IsModified && editor.CanChangeLanguage &&
            Named<Button>(page, "LanguageIndicatorButton").IsEnabled,
            "Modified-file reload restores language action availability after transient editor disablement.");
        Invoke(Named<Button>(page, "LineColumnIndicatorButton"));
        await UntilAsync(() => editor.TestGoToVisible, "UIA invocation of line/column opens the actual Go To control.");
        editor.TestEscape();
        await UntilAsync(() => !editor.TestGoToVisible, "Go To dismisses normally after accessible invocation.");

        foreach (var (buttonName, flyoutName) in new[] { ("FontZoomIndicatorButton", "FontZoomIndicatorFlyout"),
            ("LineEndingIndicatorButton", "LineEndingSelectionFlyout"), ("EncodingIndicatorButton", "EncodingSelectionFlyout"),
            ("LanguageIndicatorButton", "LanguageSelectionFlyout") })
        {
            var flyout = Named<FlyoutBase>(page, flyoutName);
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Opened(object sender, object args) => opened.TrySetResult(true);
            void Closed(object sender, object args) => closed.TrySetResult(true);
            flyout.Opened += Opened;
            flyout.Closed += Closed;
            try
            {
                Invoke(Named<Button>(page, buttonName));
                await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
                flyout.Hide();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await UntilAsync(() => editor.TestNativeCore.TestFeatureNative.Focus,
                    "Closing the status flyout restores editor focus: " + buttonName);
            }
            finally { flyout.Opened -= Opened; flyout.Closed -= Closed; }
        }
        await CheckSettingsNamesAsync(host);
        log.AppendLine("PASS: accessibility/names and real status-button invocation survive recreation; menus and Go To open, close and restore focus.");
    }

    private static async Task CheckPathContextAsync(FeatureTestHost host, bool saved)
    {
        var page = host.Page;
        var button = Named<Button>(page, "PathIndicatorButton");
        await UntilAsync(() => button.IsLoaded && button.ActualHeight > 0, "The path context target is laid out.");
        var flyout = Named<MenuFlyout>(page, "PathIndicatorFlyout");
        var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Opened(object sender, object args) => opened.TrySetResult(true);
        void Closed(object sender, object args) => closed.TrySetResult(true);
        flyout.Opened += Opened;
        flyout.Closed += Closed;
        try
        {
            // Show the context menu directly: a right-click does not run Button.Click.
            flyout.ShowAt(button);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var name in new[] { "CopyFullPath", "OpenContainingFolder", "FileRename" })
                Check(!string.IsNullOrWhiteSpace(Named<MenuFlyoutItem>(page, "PathIndicatorFlyout" + name + "FlyoutItem").Text),
                    "Context-menu actions have localized labels without a preceding left click: " + name);
            Check(Named<MenuFlyoutItem>(page, "PathIndicatorFlyoutReloadFileFromDiskFlyoutItem").IsEnabled == saved &&
                Named<MenuFlyoutItem>(page, "PathIndicatorFlyoutCopyFullPathFlyoutItem").IsEnabled == saved &&
                Named<MenuFlyoutItem>(page, "PathIndicatorFlyoutOpenContainingFolderFlyoutItem").IsEnabled == saved &&
                Named<MenuFlyoutItem>(page, "PathIndicatorFlyoutFileRenameFlyoutItem").IsEnabled,
                "Context-menu availability follows the current saved file or untitled draft.");
            if (!saved)
            {
                var editor = host.Core.GetSelectedReadyEditor();
                const string title = "renamed status draft.txt";
                var renamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Renamed(object sender, EventArgs args) => renamed.TrySetResult();
                editor.FileRenamed += Renamed;
                try
                {
                    Invoke(Named<MenuFlyoutItem>(page, "PathIndicatorFlyoutFileRenameFlyoutItem"));
                    TextBox input = null;
                    await UntilAsync(() =>
                    {
                        if (ActiveVisibleDialog() is not Notepads.Presentation.Controls.Dialog.FileRenameDialog { IsLoaded: true } dialog)
                            return false;
                        var inputs = Descendants(dialog).OfType<TextBox>().ToArray();
                        if (inputs.Length == 0) return false;
                        Check(inputs.Length == 1, "The actual rename dialog has exactly one editable filename field.");
                        input = inputs[0];
                        return input.IsLoaded && input.IsEnabled && input.ActualHeight > 0;
                    }, "Invoking Rename for an untitled draft presents the real rename dialog.");
                    input.Text = title;
                    await ChooseDialogAsync(renamed.Task, "PrimaryButton");
                    Check(editor.EditingFile == null && editor.DisplayTitle == title && !editor.IsModified &&
                        Named<TextBlock>(page, "PathIndicator").Text == title,
                        "Status-bar Rename updates an untitled draft's title without creating a file or changing its text.");
                }
                finally { editor.FileRenamed -= Renamed; }
            }
            flyout.Hide();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { flyout.Hide(); flyout.Opened -= Opened; flyout.Closed -= Closed; }
    }

    internal static async Task CheckFindIconsAsync(Notepads.Presentation.Controls.FindAndReplace.FindAndReplaceControl find)
    {
        foreach (var name in new[] { "ToggleReplaceModeButton", "OptionButton", "SearchBackwardButton", "SearchForwardButton",
            "DismissButton", "ReplaceButton", "ReplaceAllButton" })
        {
            var button = Named<Button>(find, name);
            Action(button, ToolTipService.GetToolTip(button) as string);
            await CheckDecorativeButtonTextAsync(button, "Text");
        }
    }

    internal static void CheckExitOverlay(Button button) =>
        Action(button, ResourceLoader.GetForCurrentView().GetString("App_ExitCompactOverlayMode_Text"));

    internal static async Task CheckGoToIconsAsync(Notepads.Presentation.Controls.GoTo.GoToControl goTo)
    {
        foreach (var name in new[] { "SearchButton", "DismissButton" })
        {
            var button = Named<Button>(goTo, name);
            Action(button, ToolTipService.GetToolTip(button) as string);
            await CheckDecorativeButtonTextAsync(button, "Text");
        }
    }

    private static async Task CheckSettingsNamesAsync(FeatureTestHost host)
    {
        try
        {
            var text = await SettingsAsync<TextAndEditorSettingsPage>(host.Page, "TextAndEditor");
            foreach (var name in new[] { "TextWrappingToggle", "LineHighlighterToggle", "LineNumbersToggle" }) CheckSwitchName(text, name);
            CheckInputLabel(text, "FontFamilyPicker", "FontSettingsLabel");
            CheckInputLabel(text, "FontSizePicker", "FontSettingsLabel");
            CheckInputLabel(text, "FontStylePicker", "FontStyleSettingsLabel");
            CheckInputLabel(text, "FontWeightPicker", "FontWeightSettingsLabel");
            CheckComboBoxItemText(Named<ComboBox>(text, "FontStylePicker"), item => ((FontStyleItem)item).FontStyleLocalizedName);
            CheckComboBoxItemText(Named<ComboBox>(text, "FontWeightPicker"), item => ((FontWeightItem)item).FontWeightLocalizedName);
            Check(new FontStyleItem().ToString() == string.Empty && new FontWeightItem().ToString() == string.Empty,
                "Unconfigured font-choice string representations are empty rather than CLR type names.");
            CheckInputLabel(text, "CustomSearchUrl", "CustomSearchUrlLabel");
            var advanced = await SettingsAsync<AdvancedSettingsPage>(host.Page, "Advanced");
            foreach (var name in new[] { "ShowStatusBarToggleSwitch", "EnableSmartCopyToggleSwitch", "EnableSessionSnapshotToggleSwitch",
                "AlwaysOpenNewWindowToggleSwitch", "ExitWhenLastTabClosedToggleSwitch" }) CheckSwitchName(advanced, name);
            CheckInputLabel(advanced, "LanguagePicker", "LanguagePreferenceSettingsTitle");
            CheckComboBoxItemText(Named<ComboBox>(advanced, "LanguagePicker"), item => ((LanguageItem)item).Name);
            Check(new LanguageItem().ToString() == string.Empty,
                "An unconfigured language-choice string representation is empty rather than a CLR type name.");
            var personalization = await SettingsAsync<PersonalizationSettingsPage>(host.Page, "Personalization");
            CheckSwitchName(personalization, "AccentColorToggle");
            CheckInputLabel(personalization, "BackgroundTintOpacitySlider", "TintOpacitySettingsLabel");
            CheckInputLabel(personalization, "AccentColorPicker", "AccentColorSettingsLabel");
        }
        finally { await CloseSettingsAsync(host.Page); }
    }

    private static void CheckSwitchName(Page page, string name)
    {
        var control = Named<ToggleSwitch>(page, name);
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
        var expected = control.OnContent?.ToString();
        Check(peer != null && !string.IsNullOrWhiteSpace(expected) && peer.GetName() == expected &&
            peer.GetPattern(PatternInterface.Toggle) is IToggleProvider,
            "The actual default switch peer exposes its localized setting name independently of its Raw template text: " + name);
    }

    private static void CheckInputLabel(Page page, string name, string labelName)
    {
        var control = Named<FrameworkElement>(page, name);
        var label = Named<TextBlock>(page, labelName);
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
        Check(peer != null && !string.IsNullOrWhiteSpace(label.Text) && peer.GetName() == label.Text &&
            ReferenceEquals(AutomationProperties.GetLabeledBy(control), label),
            "The actual input automation peer is labeled by its existing localized visible title: " + name);
    }

    private static void CheckComboBoxItemText(ComboBox combo, Func<object, string> localizedCaption)
    {
        Check(combo.ItemTemplate != null && string.IsNullOrEmpty(combo.DisplayMemberPath) && combo.IsTextSearchEnabled && !combo.IsDropDownOpen,
            "The actual Settings choice exercises its existing closed, templated string-fallback path: " + combo.Name);
        foreach (var item in combo.Items)
        {
            var expected = localizedCaption(item);
            Check(!string.IsNullOrWhiteSpace(expected) && item.ToString() == expected,
                "Every actual choice supplies its localized display caption to native string conversion: " + combo.Name);
            // This native item owner has no applied/realized item template. Its
            // default peer must obtain the label from the actual model content.
            var unrealized = new ComboBoxItem { Content = item };
            var itemPeer = new ComboBoxItemAutomationPeer(unrealized);
            Check(!unrealized.IsLoaded && itemPeer.GetName() == expected,
                "The actual unrealized item peer exposes the localized model caption, not its CLR type: " + combo.Name);
        }
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(combo);
        Check(!combo.IsEditable && peer?.GetPattern(PatternInterface.Value) == null,
            "A non-editable Settings choice exposes Selection rather than the editable Value pattern: " + combo.Name);
        var selection = peer?.GetPattern(PatternInterface.Selection) as ISelectionProvider;
        var selected = selection?.GetSelection();
        Check(combo.SelectedItem != null && selected?.Length == 1,
            "The actual closed choice exposes exactly its selected item through Selection: " + combo.Name);
        var selectedPeer = new ProviderPeerAccess(combo).Resolve(selected[0]);
        var selectedItem = selectedPeer?.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider;
        Check(selectedPeer?.GetName() == localizedCaption(combo.SelectedItem) && selectedItem?.IsSelected == true,
            "The actual selected-item peer exposes the localized caption independently of the setting Name: " + combo.Name +
            "; actual=" + selectedPeer?.GetName() + "; expected=" + localizedCaption(combo.SelectedItem));
    }

    private sealed partial class ProviderPeerAccess(FrameworkElement owner) : FrameworkElementAutomationPeer(owner)
    {
        internal AutomationPeer Resolve(IRawElementProviderSimple provider) => PeerFromProvider(provider);
    }

    internal static async Task CheckDecorativeButtonTextAsync(ButtonBase button, params string[] partNames)
    {
        // The replace toggle swaps its string for a FontIcon immediately before
        // this check. Realize that actual content before inspecting its peers.
        button.ApplyTemplate();
        button.UpdateLayout();
        var actionPeer = FrameworkElementAutomationPeer.CreatePeerForElement(button);
        Check(actionPeer != null && actionPeer.IsControlElement() && !string.IsNullOrWhiteSpace(actionPeer.GetName()) &&
            actionPeer.GetPattern(PatternInterface.Invoke) is IInvokeProvider,
            "The composed action retains its named Control-view Invoke peer: " + button.Name);
        var decorativeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var partName in partNames)
        {
            var part = Descendants(button).OfType<FrameworkElement>().Single(element => element.Name == partName);
            var content = part is ContentPresenter presenter ? presenter.Content : part is TextBlock textPart ? textPart.Text : null;
            var context = "button=" + button.Name + "; part=" + partName + "; partType=" + part.GetType().FullName +
                "; contentType=" + (content?.GetType().FullName ?? "<null>");
            Check(AutomationProperties.GetAccessibilityView(part) == AccessibilityView.Raw,
                "Decorative template content opts out of the Control/Content views: " + context);
            TextBlock[] texts;
            if (content is IconElement icon)
            {
                await UntilAsync(() => part is ContentPresenter currentPresenter && ReferenceEquals(currentPresenter.Content, icon) &&
                    Descendants(part).Any(element => ReferenceEquals(element, icon)) && icon.IsLoaded &&
                    icon.ActualWidth > 0 && icon.ActualHeight > 0,
                    "The actual explicit icon content is attached, loaded and laid out before inspecting its peers: " + context);
                texts = Descendants(part).OfType<TextBlock>().ToArray();
                // Built-in icons may have no peer; FontIcon marks its native text
                // child Raw. A Raw presenter does not hide arbitrary UIElements.
                foreach (var element in Descendants(icon).OfType<FrameworkElement>().Where(element => element is not TextBlock))
                {
                    var peer = FrameworkElementAutomationPeer.CreatePeerForElement(element);
                    Check(peer == null || !peer.IsControlElement() && !peer.IsContentElement(),
                        "The actual icon and non-text visuals expose no Control/Content peer: " + context +
                        "; elementType=" + element.GetType().FullName + "; peer=" + (peer?.GetClassName() ?? "<none>"));
                    if (peer != null) decorativeNames.Add(peer.GetName());
                }
            }
            else
            {
                Check(part is TextBlock || content is string,
                    "The decorative part is explicit text or a string-content presenter: " + context);
                texts = part is TextBlock block ? new[] { block } : Descendants(part).OfType<TextBlock>().ToArray();
                Check(texts.Length != 0,
                    "The actual text presenter must realize its implicit glyph text before checking peer membership: " + context);
            }
            foreach (var text in texts)
            {
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(text);
                Check(peer != null && AutomationProperties.GetAccessibilityView(text) == AccessibilityView.Raw &&
                    !peer.IsControlElement() && !peer.IsContentElement(),
                    "The real explicit/implicit text peer is Raw; this is not an assumption that all children inherit their parent's view: " + context);
                decorativeNames.Add(peer.GetName());
            }
        }
        // GetChildren is peer navigation, not a prefiltered Control-view query.
        // Visit raw children too and explicitly test each peer's membership.
        var seen = new HashSet<AutomationPeer>();
        var pending = new Stack<AutomationPeer>(actionPeer.GetChildren() ?? Array.Empty<AutomationPeer>());
        while (pending.Count != 0)
        {
            var child = pending.Pop();
            if (!seen.Add(child)) continue;
            Check(seen.Count <= 128, "A composed action must expose a bounded acyclic peer subtree: " + button.Name);
            var name = child.GetName() ?? string.Empty;
            Check(!child.IsControlElement() || !decorativeNames.Contains(name) && !name.Any(character => character is >= '\uE000' and <= '\uF8FF'),
                "The Control-view subset cannot contain duplicate decorative label/shortcut or private-use glyph peers: " + button.Name +
                "; childName=" + name + "; childPeer=" + child.GetClassName());
            var children = child.GetChildren();
            if (children != null) foreach (var descendant in children) pending.Push(descendant);
        }
    }
}
