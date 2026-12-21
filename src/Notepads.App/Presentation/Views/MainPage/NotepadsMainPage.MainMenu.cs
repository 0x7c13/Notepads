// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notepads.Infrastructure.Shell;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Workspace;
using Windows.Graphics.Printing;
using Windows.Storage;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage
{
    private void InitializeMainMenu()
    {
        MainMenuButton.Click += (sender, args) => FlyoutBase.ShowAttachedFlyout((FrameworkElement)sender);

        MenuCreateNewButton.Click += async (sender, args) => await CreateNewTextEditorAsync();
        MenuCreateNewWindowButton.Click += async (sender, args) => await OpenNewAppInstanceAsync();
        MenuOpenFileButton.Click += async (sender, args) => await OpenNewFilesAsync();
        MenuSaveButton.Click += async (sender, args) => await SaveAsync(NotepadsCore.GetSelectedReadyEditor(),
            saveAs: false, ignoreUnmodifiedDocument: true);
        MenuSaveAsButton.Click += async (sender, args) => await SaveAsync(NotepadsCore.GetSelectedReadyEditor(), saveAs: true);
        MenuSaveAllButton.Click += async (sender, args) => await SaveAllAsync(NotepadsCore.GetTabs());
        MenuFindButton.Click += (sender, args) => NotepadsCore.GetSelectedReadyEditor()?.ShowFindAndReplaceControl(showReplaceBar: false);
        MenuReplaceButton.Click += (sender, args) => NotepadsCore.GetSelectedReadyEditor()?.ShowFindAndReplaceControl(showReplaceBar: true);
        MenuFullScreenButton.Click += (sender, args) => EnterExitFullScreenMode();
        MenuCompactOverlayButton.Click += (sender, args) => EnterExitCompactOverlayMode();
        MenuPrintButton.Click += async (sender, args) => await PrintAsync(NotepadsCore.GetSelectedReadyEditor());
        MenuPrintAllButton.Click += async (sender, args) => await PrintAllAsync(NotepadsCore.GetTabs());
        MenuSettingsButton.Click += (sender, args) => RootSplitView.IsPaneOpen = true;

        if (!_context.IsPrimaryInstance)
        {
            MainMenuButton.Foreground = new SolidColorBrush(ThemeSettingsService.GetEffectiveAccentColor());
            MenuSettingsButton.IsEnabled = false;
        }

        if (!PrintManager.IsSupported())
        {
            MenuPrintButton.Visibility = Visibility.Collapsed;
            MenuPrintAllButton.Visibility = Visibility.Collapsed;
            MenuPrintSeparator.Visibility = Visibility.Collapsed;
        }

        MainMenuButtonFlyout.Opening += MainMenuButtonFlyout_Opening;
    }

    private void MainMenuButtonFlyout_Opening(object sender, object e)
    {
        var selectedTextEditor = NotepadsCore.GetSelectedReadyEditor();
        // Match Ctrl+S while a clean editor has an admitted, unpublished edit.
        // Menu projection must not allocate a waiter or mark the tab dirty.
        static bool OffersSave(ITextEditor editor) => editor.IsModified || editor is TextEditor { HasPendingReplacement: true };
        MenuSaveButton.IsEnabled = selectedTextEditor != null && OffersSave(selectedTextEditor);
        MenuSaveAsButton.IsEnabled = selectedTextEditor != null;
        MenuFindButton.IsEnabled = MenuReplaceButton.IsEnabled = selectedTextEditor?.IsEditorEnabled() == true;

        MenuFullScreenButton.Text = _resourceLoader.GetString(
            ApplicationView.GetForCurrentView().IsFullScreenMode
                ? "App_ExitFullScreenMode_Text"
                : "App_EnterFullScreenMode_Text");
        MenuCompactOverlayButton.Text = _resourceLoader.GetString(
            ApplicationView.GetForCurrentView().ViewMode == ApplicationViewMode.CompactOverlay
                ? "App_ExitCompactOverlayMode_Text"
                : "App_EnterCompactOverlayMode_Text");
        MenuSaveAllButton.IsEnabled = NotepadsCore.GetTabs().Any(tab => tab.ReadyEditor is not { } ready || OffersSave(ready));
        MenuPrintButton.IsEnabled = PrintManager.IsSupported() && selectedTextEditor != null && !selectedTextEditor.IsDocumentEmpty;
        MenuPrintAllButton.IsEnabled = PrintManager.IsSupported() && NotepadsCore.HasPrintableTabs();
    }

    private long _openRecentRequest;

    internal static string GetRecentFileLabel(HashSet<string> paths, string path, string name)
    {
        // Provider-backed files can share a name without exposing a filesystem path.
        if (string.IsNullOrWhiteSpace(path)) return string.IsNullOrWhiteSpace(name) ? null : name;
        return paths.Add(path) ? path : null;
    }

    private async Task BuildOpenRecentButtonSubItemsAsync()
    {
        if (_viewClosed) return;
        var request = ++_openRecentRequest;
        var recent = await MRUService.GetMostRecentlyUsedListAsync(top: 10);
        if (_viewClosed || request != _openRecentRequest) return;
        var openRecentSubItem = new MenuFlyoutSubItem
        {
            Text = _resourceLoader.GetString("MainMenu_Button_Open_Recent/Text"),
            Icon = new FontIcon { Glyph = "\xE81C" },
            Name = "MenuOpenRecentlyUsedFileButton",
        };

        var paths = new HashSet<string>();

        foreach (var item in recent)
        {
            if (item is StorageFile file)
            {
                // Both getters may cross the storage broker. Only pathless
                // providers need the fallback name.
                var path = file.Path;
                var label = GetRecentFileLabel(paths, path, string.IsNullOrWhiteSpace(path) ? file.Name : null);
                if (label == null) continue;
                var newItem = new MenuFlyoutItem { Text = label };
                ToolTipService.SetToolTip(newItem, label);
                newItem.Click += async (sender, args) => { await OpenFileAsync(file); };
                openRecentSubItem.Items?.Add(newItem);
            }
        }

        if (_viewClosed || request != _openRecentRequest) return;
        var oldOpenRecentSubItem = MainMenuButtonFlyout.Items?.FirstOrDefault(i => i.Name == openRecentSubItem.Name);
        if (oldOpenRecentSubItem != null)
        {
            MainMenuButtonFlyout.Items.Remove(oldOpenRecentSubItem);
        }

        openRecentSubItem.IsEnabled = false;
        if (openRecentSubItem.Items?.Count > 0)
        {
            openRecentSubItem.Items?.Add(new MenuFlyoutSeparator());

            var clearRecentlyOpenedSubItem = new MenuFlyoutItem()
            {
                Text = _resourceLoader.GetString("MainMenu_Button_Open_Recent_ClearRecentlyOpenedSubItem_Text")
            };

            clearRecentlyOpenedSubItem.Click += async (sender, args) =>
            {
                MRUService.ClearAll();
                await BuildOpenRecentButtonSubItemsAsync();
            };
            openRecentSubItem.Items?.Add(clearRecentlyOpenedSubItem);
            openRecentSubItem.IsEnabled = true;
        }

        if (MainMenuButtonFlyout.Items != null)
        {
            var indexToInsert = MainMenuButtonFlyout.Items.IndexOf(MenuOpenFileButton) + 1;
            MainMenuButtonFlyout.Items.Insert(indexToInsert, openRecentSubItem);
        }
    }
}
