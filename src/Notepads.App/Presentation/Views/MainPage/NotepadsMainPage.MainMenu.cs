// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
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

        foreach (var item in MainMenuButtonFlyout.Items) item.Loaded += ThemeSettingsService.RefreshDisabledMenuItem;
        MainMenuButtonFlyout.Opening += async (sender, args) => await OnMainMenuOpeningAsync();
        MainMenuButtonFlyout.Closed += (sender, args) => _recentRead?.Cancel();
    }

    private Task OnMainMenuOpeningAsync()
    {
        UpdateMainMenuCommands();
        return RefreshRecentFilesAsync();
    }

    private void UpdateMainMenuCommands()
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

    private CancellationTokenSource _recentRead;

    internal static string GetRecentFileLabel(HashSet<string> paths, string path, string name)
    {
        // Provider-backed files can share a name without exposing a filesystem path.
        if (string.IsNullOrWhiteSpace(path)) return string.IsNullOrWhiteSpace(name) ? null : name;
        return paths.Add(path) ? path : null;
    }

    private static async Task<List<(StorageFile File, string Label)>> ReadRecentFilesAsync(CancellationToken cancellation)
    {
        var recent = await MRUService.GetMostRecentlyUsedListAsync(top: 10, cancellation);
        var files = new List<(StorageFile, string)>();
        var paths = new HashSet<string>();
        foreach (var item in recent)
        {
            cancellation.ThrowIfCancellationRequested();
            if (item is not StorageFile file) continue;
            try
            {
                // Both getters may cross the storage broker. Only pathless providers need the name.
                var path = file.Path;
                var label = GetRecentFileLabel(paths, path, string.IsNullOrWhiteSpace(path) ? file.Name : null);
                if (label != null) files.Add((file, label));
            }
            catch (Exception)
            {
                // A provider may disappear between resolving its token and reading its label.
                AnalyticsService.TrackEvent("MRUService_FailedToReadLabel");
            }
        }
        return files;
    }

    private async Task RefreshRecentFilesAsync()
    {
        if (_viewClosed) return;
        // The OS list is shared by all processes. Only resolve it on a real menu opening,
        // never on a tab switch or in the critical path of a file open/save.
        _recentRead?.Cancel();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_activationLifetime.Token);
        _recentRead = read;
        var menu = MenuOpenRecentlyUsedFileButton;
        try
        {
            menu.IsEnabled = false;
            menu.Items.Clear();
            var token = read.Token;
            var files = await Task.Run(() => ReadRecentFilesAsync(token), token);
            if (token.IsCancellationRequested || _viewClosed || files.Count == 0) return;

            foreach (var (file, label) in files)
            {
                var command = new MenuFlyoutItem { Text = label };
                ToolTipService.SetToolTip(command, label);
                command.Click += async (sender, args) => await OpenFileAsync(file);
                menu.Items.Add(command);
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            var clear = new MenuFlyoutItem
            {
                Text = _resourceLoader.GetString("MainMenu_Button_Open_Recent_ClearRecentlyOpenedSubItem_Text")
            };
            clear.Click += (sender, args) =>
            {
                if (!MRUService.TryClearAll()) return;
                _recentRead?.Cancel();
                menu.IsEnabled = false;
                menu.Items.Clear();
            };
            menu.Items.Add(clear);
            menu.IsEnabled = true;
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AnalyticsService.TrackError(ex);
        }
        finally
        {
            if (_recentRead == read) _recentRead = null;
        }
    }
}
