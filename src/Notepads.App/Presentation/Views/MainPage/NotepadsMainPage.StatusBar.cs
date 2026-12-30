// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Storage;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Input;
using Notepads.Presentation.Workspace;
using Windows.System;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage
{
    private void SetStatusBarInteractive(bool enabled)
    {
        StatusBar.IsHitTestVisible = enabled;
        FileModificationStateIndicator.IsEnabled = PathIndicatorButton.IsEnabled =
            ModificationIndicatorButton.IsEnabled = LineColumnIndicatorButton.IsEnabled =
            FontZoomIndicatorButton.IsEnabled = LineEndingIndicatorButton.IsEnabled =
            EncodingIndicatorButton.IsEnabled = LanguageIndicatorButton.IsEnabled = IndentationIndicatorButton.IsEnabled =
            ShadowWindowIndicator.IsEnabled = enabled;
    }

    private TextEditor _previewButtonEditor;
    private string _compactEncodingName;
    private double _fullEncodingWidth;

    private void SetPreviewButtonEditor(TextEditor editor)
    {
        if (_viewClosed) editor = null;
        if (_previewButtonEditor != editor)
        {
            if (_previewButtonEditor != null) _previewButtonEditor.InputReadinessChanged -= PreviewInputReadinessChanged;
            _previewButtonEditor = editor;
            if (editor != null) editor.InputReadinessChanged += PreviewInputReadinessChanged;
        }
        if (StatusBar == null) return;
        PreviewIndicatorButton.Visibility = editor != null ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreviewButtonEnabled();
        if (editor != null && ToolTipService.GetToolTip(PreviewIndicatorButton) == null)
            ToolTipService.SetToolTip(PreviewIndicatorButton, PreviewIndicator.Text + " (Alt+P)");
        UpdateStatusBarLayout();
    }

    private void StatusBar_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateStatusBarLayout();

    private void UpdateStatusBarLayout()
    {
        if (StatusBar == null) return;
        if (_previewButtonEditor == null && _compactEncodingName == null)
        {
            LineColumnIndicator.MaxWidth = double.PositiveInfinity;
            return;
        }

        // The Auto columns can make StatusBar wider than its slot. Use the page's width, even while clipped.
        var available = RootGrid.ActualWidth - StatusBar.ColumnDefinitions[0].ActualWidth - StatusBarTrailingWidth.ActualWidth;
        if (ModificationIndicator.Visibility == Visibility.Visible) available -= ModificationIndicatorButton.ActualWidth;
        // Use the full label for both thresholds so widening restores the encoding, then the Preview caption.
        var fullAvailable = available;
        if (_compactEncodingName != null)
        {
            fullAvailable += EncodingIndicatorButton.ActualWidth - _fullEncodingWidth;
            const double minimumPositionWidth = 72;
            var shorten = fullAvailable < minimumPositionWidth + (_previewButtonEditor == null ? 0 : PreviewIndicatorIcon.Width);
            var fullName = AutomationProperties.GetName(EncodingIndicatorButton);
            var label = shorten ? _compactEncodingName : fullName;
            if (EncodingIndicator.Text != label)
            {
                EncodingIndicator.Text = label;
                ToolTipService.SetToolTip(EncodingIndicatorButton, shorten ? fullName : null);
            }
        }

        if (_previewButtonEditor != null)
        {
            // Reserve room for the position and a localized preview caption before switching to the icon.
            var compact = fullAvailable < 200;
            PreviewIndicator.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            PreviewIndicatorIcon.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            available -= compact ? PreviewIndicatorIcon.Width : PreviewIndicatorButton.ActualWidth;
        }
        LineColumnIndicator.MaxWidth = Math.Max(0, Math.Floor(available));
    }

    private void PositionTrimmingChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args)
    {
        ToolTipService.SetToolTip(sender, sender.IsTextTrimmed ? sender.Text : null);
    }

    private void PreviewInputReadinessChanged(object sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _previewButtonEditor) && StatusBar != null)
            UpdatePreviewButtonEnabled();
    }

    private void UpdatePreviewButtonEnabled()
    {
        var enabled = _previewButtonEditor?.CanExecuteSourceCommand == true;
        PreviewIndicatorButton.IsEnabled = enabled;
        PreviewIndicatorButton.Opacity = enabled ? 1 : 0.5;
    }

    private void PreviewIndicator_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.P || KeyboardCommandHandler.GetCurrentModifiers() != VirtualKeyModifiers.Menu) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown) NotepadsCore.GetSelectedReadyEditor()?.ShowHideContentPreview();
    }

    private void InitializeStatusBar()
    {
        ShowHideStatusBar(ApplicationPreferences.ShowStatusBar);
    }

    private void SetupStatusBar(ITextEditor textEditor)
    {
        if (textEditor == null) return;
        if (StatusBar != null)
        {
            SetStatusBarInteractive(true);
            LineColumnIndicator.Visibility = FontZoomIndicator.Visibility = LineEndingIndicator.Visibility =
                EncodingIndicator.Visibility = LanguageIndicator.Visibility = IndentationIndicator.Visibility = Visibility.Visible;
        }
        UpdateFileModificationStateIndicator(textEditor);
        UpdatePathIndicator(textEditor);
        UpdateEditorModificationIndicator(textEditor);
        UpdateLineColumnIndicator(textEditor);
        UpdateFontZoomIndicator(textEditor);
        UpdateLineEndingIndicator(textEditor.GetLineEnding());
        UpdateEncodingIndicator(textEditor.GetEncoding());
        UpdateShadowWindowIndicator();
        UpdateLanguageIndicator(textEditor);
    }

    private void SetupSelectedTabStatus()
    {
        var tab = NotepadsCore.GetSelectedTab();
        if (tab?.ReadyEditor is ITextEditor editor)
        {
            SetupStatusBar(editor);
            return;
        }
        if (StatusBar == null) return;
        SetStatusBarInteractive(false);
        PathIndicator.Text = tab?.EditingFilePath ?? tab?.Title ?? string.Empty;
        ToolTipService.SetToolTip(PathIndicator, PathIndicator.Text);
        _compactEncodingName = null;
        SetPreviewButtonEditor(null);
        FileModificationStateIndicator.Visibility = Visibility.Collapsed;
        ModificationIndicator.Text = tab?.IsModified == true ? _resourceLoader.GetString("TextEditor_ModificationIndicator_Text") : string.Empty;
        ModificationIndicator.Visibility = tab?.IsModified == true ? Visibility.Visible : Visibility.Collapsed;
        LineColumnIndicator.Text = tab?.State == WorkspaceTabState.Failed ?
            _resourceLoader.GetString("WorkspaceTab_LoadFailed") : string.Empty;
        LineColumnIndicator.Visibility = tab?.State == WorkspaceTabState.Failed ? Visibility.Visible : Visibility.Collapsed;
        FontZoomIndicator.Visibility = LineEndingIndicator.Visibility =
            EncodingIndicator.Visibility = LanguageIndicator.Visibility = IndentationIndicator.Visibility = Visibility.Collapsed;
        UpdateShadowWindowIndicator();
    }

    public void ShowHideStatusBar(bool showStatusBar)
    {
        if (showStatusBar)
        {
            if (StatusBar == null)
            {
                FindName("StatusBar");
            } // Lazy loading

            SetupSelectedTabStatus();
        }
        else
        {
            if (StatusBar != null)
            {
                _compactEncodingName = null;
                SetPreviewButtonEditor(null);
                // If VS cannot find UnloadObject, ignore it. Reference: https://github.com/MicrosoftDocs/windows-uwp/issues/734
                UnloadObject(StatusBar);
            }
        }
    }

    private async void OnStatusBarVisibilityChanged(object sender, bool visible) => await UpdateStatusBarPresentationAsync();

    private Task UpdateStatusBarPresentationAsync() =>
        this.UpdatePresentationAsync(() => _viewEventsBound, () =>
        {
            if (ApplicationView.GetForCurrentView().ViewMode != ApplicationViewMode.CompactOverlay)
                ShowHideStatusBar(ApplicationPreferences.ShowStatusBar);
        });

    private static string FileStatusMessageKey(FileModificationState state) => state switch
    {
        FileModificationState.Modified => "TextEditor_FileModifiedOutsideIndicator_ToolTip",
        FileModificationState.RenamedMovedOrDeleted => "TextEditor_FileRenamedMovedOrDeletedIndicator_ToolTip",
        FileModificationState.Unverified => "FileSaveErrorDialog_Unverified",
        _ => null
    };

    private void UpdateFileModificationStateIndicator(ITextEditor textEditor)
    {
        if (StatusBar == null) return;
        var state = textEditor.FileModificationState;
        var key = FileStatusMessageKey(state);
        FileModificationStateIndicator.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
        if (key == null) return;
        FileModificationStateIndicatorIcon.Glyph = state == FileModificationState.Modified ? "\uE7BA" : "\uE9CE";
        var message = _resourceLoader.GetString(key);
        ToolTipService.SetToolTip(FileModificationStateIndicator, message);
        AutomationProperties.SetName(FileModificationStateIndicator, message);
    }

    private void UpdatePathIndicator(ITextEditor textEditor)
    {
        if (StatusBar == null) return;
        PathIndicator.Text = textEditor.EditingFilePath ?? textEditor.FileNamePlaceholder;
        var key = FileStatusMessageKey(textEditor.FileModificationState);
        ToolTipService.SetToolTip(PathIndicator, key == null ? PathIndicator.Text : _resourceLoader.GetString(key));
    }

    private void UpdateEditorModificationIndicator(ITextEditor textEditor)
    {
        if (StatusBar == null) return;
        if (textEditor.IsModified)
        {
            ModificationIndicator.Text = _resourceLoader.GetString("TextEditor_ModificationIndicator_Text");
            ModificationIndicator.Visibility = Visibility.Visible;
        }
        else
        {
            ModificationIndicator.Text = string.Empty;
            ModificationIndicator.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateEncodingIndicator(Encoding encoding)
    {
        if (StatusBar == null) return;
        var name = EncodingCatalog.GetEncodingName(encoding);
        AutomationProperties.SetName(EncodingIndicatorButton, name);
        ToolTipService.SetToolTip(EncodingIndicatorButton, null);
        EncodingIndicator.Text = name;
        // A code page alone cannot distinguish UTF variants with and without a BOM.
        _compactEncodingName = null;
        if (encoding.CodePage > 0 && !name.StartsWith("UTF-", StringComparison.OrdinalIgnoreCase))
        {
            var shortName = "CP" + encoding.CodePage.ToString(CultureInfo.InvariantCulture);
            if (shortName.Length < name.Length)
            {
                EncodingIndicator.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                _fullEncodingWidth = EncodingIndicator.DesiredSize.Width;
                _compactEncodingName = shortName;
            }
        }
        UpdateStatusBarLayout();
    }

    private void UpdateLineEndingIndicator(LineEnding lineEnding)
    {
        if (StatusBar == null) return;
        LineEndingIndicator.Text = LineEndingUtility.GetLineEndingDisplayText(lineEnding);
    }

    private void UpdateLineColumnIndicator(ITextEditor textEditor)
    {
        if (StatusBar == null) return;
        textEditor.GetLineColumnSelection(out var startLineIndex, out _, out var startColumn, out _, out var selectedCount, out _);

        var wordSelected = selectedCount > 1
            ? _resourceLoader.GetString("TextEditor_LineColumnIndicator_FullText_PluralSelectedWord")
            : _resourceLoader.GetString("TextEditor_LineColumnIndicator_FullText_SingularSelectedWord");

        LineColumnIndicator.Text = selectedCount == 0
            ? string.Format(_resourceLoader.GetString("TextEditor_LineColumnIndicator_ShortText"), startLineIndex, startColumn)
            : string.Format(_resourceLoader.GetString("TextEditor_LineColumnIndicator_FullText"), startLineIndex, startColumn,
                selectedCount, wordSelected);
        if (LineColumnIndicator.IsTextTrimmed) ToolTipService.SetToolTip(LineColumnIndicator, LineColumnIndicator.Text);
    }

    private void UpdateFontZoomIndicator(ITextEditor textEditor)
    {
        if (StatusBar == null) return;
        var fontZoomFactor = Math.Round(textEditor.GetFontZoomFactor());
        FontZoomIndicator.Text = fontZoomFactor.ToString(CultureInfo.InvariantCulture) + "%";
        FontZoomSlider.Value = fontZoomFactor;
    }

    private void UpdateShadowWindowIndicator()
    {
        if (StatusBar == null) return;
        ShadowWindowIndicator.Visibility = !_context.IsPrimaryInstance ? Visibility.Visible : Visibility.Collapsed;
        if (ShadowWindowIndicator.Visibility == Visibility.Visible)
        {
            ToolTipService.SetToolTip(ShadowWindowIndicator, _resourceLoader.GetString("App_ShadowWindowIndicator_Description"));
            AutomationProperties.SetName(ShadowWindowIndicator, _resourceLoader.GetString("App_ShadowWindowIndicator_Description"));
        }
    }

    private async void ModificationFlyoutSelection_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item) await ExecuteModificationCommandAsync((string)item.Tag);
    }

    private async Task ExecuteModificationCommandAsync(string command)
    {
        var selectedTextEditor = NotepadsCore.GetSelectedReadyEditor();
        if (selectedTextEditor == null) return;

        switch (command)
        {
            case "PreviewTextChanges":
                // The diff viewer reports its own failures.
                await selectedTextEditor.OpenSideBySideDiffViewerAsync();
                break;
            case "RevertAllChanges":
                var previewVersion = (selectedTextEditor as TextEditor)?.CapturePreviewInputVersion();
                var confirmed = false;
                var revertAllChangesConfirmationDialog = new RevertAllChangesConfirmationDialog(
                    selectedTextEditor.DisplayTitle,
                    confirmedAction: () => confirmed = true);
                await DialogManager.OpenDialogAsync(revertAllChangesConfirmationDialog, awaitPreviousDialog: true);
                if (confirmed && !revertAllChangesConfirmationDialog.IsAborted && CanReloadEditor(selectedTextEditor))
                {
                    var tabFocusId = _tabFocusId;
                    try
                    {
                        await selectedTextEditor.RevertAllChangesAsync();
                        if (CanReloadEditor(selectedTextEditor)) RestoreEditorFocus(selectedTextEditor, previewVersion, tabFocusId);
                    }
                    catch (Exception ex)
                    {
                        if (!CanReloadEditor(selectedTextEditor)) return;
                        var errorDialog = new FileOpenErrorDialog(selectedTextEditor.EditingFilePath, ex.Message);
                        await OpenFileErrorDialogAsync(errorDialog);
                        if (!errorDialog.IsAborted && CanReloadEditor(selectedTextEditor)) RestoreEditorFocus(selectedTextEditor, previewVersion, tabFocusId);
                    }
                }
                break;
        }
    }

    private bool CanReloadEditor(ITextEditor editor) =>
        CanSaveEditor(editor, allowWhileClosing: false, allowWhileTabClosing: false);

    private async void ReloadFileFromDiskAsync(object sender, RoutedEventArgs e) =>
        await ReloadEditorAsync(NotepadsCore.GetSelectedReadyEditor());

    private async Task ReloadEditorAsync(ITextEditor editor, Encoding encoding = null,
        DocumentDecodingMode decodingMode = DocumentDecodingMode.ConfiguredDefault)
    {
        if (!CanReloadEditor(editor) || editor.EditingFile == null ||
            editor.FileModificationState == FileModificationState.RenamedMovedOrDeleted) return;
        var previewVersion = (editor as TextEditor)?.CapturePreviewInputVersion();
        var tabFocusId = _tabFocusId;
        try
        {
            await editor.ReloadFromEditingFileAsync(encoding, decodingMode);
            if (!CanReloadEditor(editor)) return;
            RestoreEditorFocus(editor, previewVersion, tabFocusId);
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("TextEditor_NotificationMsg_FileReloaded"), 1500);
        }
        catch (Exception ex)
        {
            if (!CanReloadEditor(editor)) return;
            var dialog = new FileOpenErrorDialog(editor.EditingFilePath, ex.Message);
            await OpenFileErrorDialogAsync(dialog);
            if (!dialog.IsAborted && CanReloadEditor(editor)) RestoreEditorFocus(editor, previewVersion, tabFocusId);
        }
    }

    private void CopyFullPath(object sender, RoutedEventArgs e)
    {
        var selectedEditor = NotepadsCore.GetSelectedReadyEditor();
        if (selectedEditor?.EditingFile == null) return;

        ClipboardWriter.CopyFullPath(selectedEditor.EditingFile.Path, _resourceLoader);
    }

    private async void OpenContainingFolderAsync(object sender, RoutedEventArgs e)
    {
        if (_viewClosed || _activationLifetime.IsCancellationRequested) return;
        var selectedEditor = NotepadsCore.GetSelectedReadyEditor();
        if (selectedEditor?.EditingFile == null) return;

        try
        {
            await Launcher.LaunchFolderPathAsync(Path.GetDirectoryName(selectedEditor?.EditingFile.Path));
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to open containing folder: {ex.Message}");
        }
    }

    private async void RenameFileAsync(object sender, RoutedEventArgs e)
    {
        var selectedEditor = NotepadsCore.GetSelectedReadyEditor();
        if (!CanReloadEditor(selectedEditor)) return;
        await RenameFileAsync(selectedEditor);
    }

    private void FontZoomIndicatorFlyoutSelection_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not AppBarButton button) return;

        var selectedTextEditor = NotepadsCore.GetSelectedReadyEditor();
        if (selectedTextEditor == null) return;

        switch (button.Name)
        {
            case "ZoomIn":
                selectedTextEditor.SetFontZoomFactor(FontZoomSlider.Value % 10 > 0
                    ? Math.Ceiling(FontZoomSlider.Value / 10) * 10
                    : FontZoomSlider.Value + 10);
                break;
            case "ZoomOut":
                selectedTextEditor.SetFontZoomFactor(FontZoomSlider.Value % 10 > 0
                    ? Math.Floor(FontZoomSlider.Value / 10) * 10
                    : FontZoomSlider.Value - 10);
                break;
            case "RestoreDefaultZoom":
                selectedTextEditor.SetFontZoomFactor(100);
                FontZoomIndicatorFlyout.Hide();
                break;
        }
    }

    private void FontZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (sender is not Slider) return;

        var selectedTextEditor = NotepadsCore.GetSelectedReadyEditor();
        if (selectedTextEditor == null) return;

        if (Math.Abs(e.NewValue - e.OldValue) > 0.1)
        {
            selectedTextEditor.SetFontZoomFactor(e.NewValue);
        }
    }

    private void LineEndingSelection_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item) return;

        var lineEnding = LineEndingUtility.GetLineEndingByName((string)item.Tag);
        var textEditor = NotepadsCore.GetSelectedReadyEditor();
        if (textEditor != null)
        {
            NotepadsCore.ChangeLineEnding(textEditor, lineEnding);
        }
    }

    private void StatusBarComponent_OnClick(object sender, RoutedEventArgs e)
    {
        var selectedEditor = NotepadsCore.GetSelectedReadyEditor();
        if (selectedEditor == null) return;

        if (ReferenceEquals(sender, FileModificationStateIndicator))
        {
            FileModificationStateIndicatorClicked(selectedEditor);
        }
        else if (ReferenceEquals(sender, PathIndicatorButton) && !string.IsNullOrEmpty(PathIndicator.Text))
        {
            PathIndicatorClicked(selectedEditor);
        }
        else if (ReferenceEquals(sender, PreviewIndicatorButton))
        {
            selectedEditor.ShowHideContentPreview();
        }
        else if (ReferenceEquals(sender, ModificationIndicatorButton))
        {
            ModificationIndicatorClicked(selectedEditor);
        }
        else if (ReferenceEquals(sender, LineColumnIndicatorButton))
        {
            LineColumnIndicatorClicked(selectedEditor);
        }
        else if (ReferenceEquals(sender, FontZoomIndicatorButton))
        {
            FontZoomIndicatorClicked(selectedEditor);
        }
        else if (ReferenceEquals(sender, LineEndingIndicatorButton))
        {
            LineEndingIndicatorClicked(selectedEditor);
        }
        else if (ReferenceEquals(sender, EncodingIndicatorButton))
        {
            EncodingIndicatorClicked();
        }
        else if (ReferenceEquals(sender, ShadowWindowIndicator))
        {
            ShadowWindowIndicatorClicked();
        }
        else if (ReferenceEquals(sender, LanguageIndicatorButton) && selectedEditor.CanChangeLanguage)
        {
            LanguageSelectionFlyout.ShowAt(LanguageIndicatorButton);
        }
        else if (ReferenceEquals(sender, IndentationIndicatorButton) && selectedEditor.CanChangeIndentation)
        {
            IndentationSelectionFlyout.ShowAt(IndentationIndicatorButton);
        }
    }

    private void FileModificationStateIndicatorClicked(ITextEditor selectedEditor)
    {
        if (selectedEditor.FileModificationState == FileModificationState.Modified)
        {
            FileModificationStateIndicator.ContextFlyout.ShowAt(FileModificationStateIndicator);
        }
        else if (FileStatusMessageKey(selectedEditor.FileModificationState) is string key)
        {
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString(key), 2500);
        }
    }

    private async void PathIndicatorClicked(ITextEditor selectedEditor)
    {
        NotepadsCore.FocusOnSelectedTextEditor();

        if (selectedEditor.FileModificationState == FileModificationState.Untouched)
        {
            if (selectedEditor.EditingFile != null)
            {
                PathIndicatorButton.ContextFlyout.ShowAt(PathIndicatorButton);
            }
            else
            {
                await RenameFileAsync(selectedEditor);
            }
        }
        else if (selectedEditor.FileModificationState is FileModificationState.Modified or FileModificationState.Unverified)
        {
            PathIndicatorButton.ContextFlyout.ShowAt(PathIndicatorButton);
        }
        else if (selectedEditor.FileModificationState == FileModificationState.RenamedMovedOrDeleted)
        {
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("TextEditor_FileRenamedMovedOrDeletedIndicator_ToolTip"), 2500);
        }
    }

    private void ModificationIndicatorClicked(ITextEditor selectedEditor)
    {
        ModificationIndicatorButton?.ContextFlyout.ShowAt(ModificationIndicatorButton);
    }

    private void StatusContextFlyout_OnOpening(object sender, object args)
    {
        var editor = NotepadsCore.GetSelectedReadyEditor();
        var file = editor?.EditingFile;
        var available = editor != null && CanReloadEditor(editor);
        var present = file != null && editor.FileModificationState != FileModificationState.RenamedMovedOrDeleted;
        if (ReferenceEquals(sender, PathIndicatorFlyout))
        {
            PathIndicatorFlyoutCopyFullPathFlyoutItem.Text = _resourceLoader.GetString("Tab_ContextFlyout_CopyFullPathButtonDisplayText");
            PathIndicatorFlyoutOpenContainingFolderFlyoutItem.Text = _resourceLoader.GetString("Tab_ContextFlyout_OpenContainingFolderButtonDisplayText");
            PathIndicatorFlyoutFileRenameFlyoutItem.Text = _resourceLoader.GetString("Tab_ContextFlyout_RenameButtonDisplayText");
            PathIndicatorFlyoutReloadFileFromDiskFlyoutItem.IsEnabled = available && present;
            PathIndicatorFlyoutCopyFullPathFlyoutItem.IsEnabled = available && !string.IsNullOrEmpty(file?.Path);
            PathIndicatorFlyoutOpenContainingFolderFlyoutItem.IsEnabled = available && present && !string.IsNullOrEmpty(file.Path);
            PathIndicatorFlyoutFileRenameFlyoutItem.IsEnabled = available &&
                editor.FileModificationState != FileModificationState.RenamedMovedOrDeleted &&
                (file == null || !FileStorage.IsFileReadOnly(file));
        }
        else if (ReferenceEquals(sender, FileModifiedOutsideFlyout))
        {
            FileModifiedOutsideFlyoutReloadFileFromDiskFlyoutItem.IsEnabled = available && present;
        }
        else if (ReferenceEquals(sender, ModificationFlyout))
        {
            PreviewTextChangesFlyoutItem.IsEnabled = available && editor.IsModified && editor.Mode != TextEditorMode.DiffPreview;
            foreach (var item in ModificationFlyout.Items.OfType<MenuFlyoutItem>())
                if (item.Tag as string == "RevertAllChanges") item.IsEnabled = available && editor.IsModified;
        }
    }

    private async void DiffPreviewAccelerator_OnInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        var editor = NotepadsCore.GetSelectedReadyEditor();
        if (editor == null) return;
        try { await editor.ToggleDiffPreviewAsync(); }
        catch (Exception exception)
        {
            LoggingService.LogException(exception);
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("DiffViewer_Unavailable"), 5000);
        }
    }

    private static void LineColumnIndicatorClicked(ITextEditor selectedEditor)
    {
        selectedEditor.ShowGoToControl();
    }

    private void FontZoomIndicatorClicked(ITextEditor _)
    {
        FontZoomIndicatorButton?.ContextFlyout.ShowAt(FontZoomIndicatorButton);
    }

    private void FontZoomIndicatorFlyout_OnOpened(object sender, object args) =>
        ToolTipService.SetToolTip(RestoreDefaultZoom, null);

    private void LineEndingIndicatorClicked(ITextEditor _)
    {
        LineEndingIndicatorButton?.ContextFlyout.ShowAt(LineEndingIndicatorButton);
    }

    private void EncodingIndicatorClicked()
    {
        EncodingIndicatorButton?.ContextFlyout.ShowAt(EncodingIndicatorButton);
    }

    private void EncodingSelectionFlyout_OnOpening(object sender, object args)
    {
        BuildEncodingIndicatorFlyout();
        var selectedEditor = NotepadsCore.GetSelectedReadyEditor();
        var reopenWithEncoding = EncodingSelectionFlyout?.Items?.FirstOrDefault(i => i.Name.Equals("ReopenWithEncoding"));
        if (reopenWithEncoding != null)
        {
            reopenWithEncoding.IsEnabled = selectedEditor?.EditingFile != null &&
                                           selectedEditor.FileModificationState !=
                                           FileModificationState.RenamedMovedOrDeleted;
        }
    }

    private void ShadowWindowIndicatorClicked()
    {
        NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("App_ShadowWindowIndicator_Description"), 4000);
    }

    private void StatusBarFlyout_OnClosing(FlyoutBase sender, FlyoutBaseClosingEventArgs args)
    {
        NotepadsCore.FocusOnSelectedTextEditor();
    }

    private void BuildEncodingIndicatorFlyout()
    {
        if (StatusBar == null) return;

        if (EncodingSelectionFlyout.Items?.Count > 0)
        {
            return;
        }

        var reopenWithEncoding = new MenuFlyoutSubItem()
        {
            Text = _resourceLoader.GetString("TextEditor_EncodingIndicator_FlyoutItem_ReopenWithEncoding"),
            FlowDirection = FlowDirection.RightToLeft,
            Name = "ReopenWithEncoding"
        };

        var saveWithEncoding = new MenuFlyoutSubItem()
        {
            Text = _resourceLoader.GetString("TextEditor_EncodingIndicator_FlyoutItem_SaveWithEncoding"),
            FlowDirection = FlowDirection.RightToLeft,
            Name = "SaveWithEncoding"
        };

        // Add auto guess Encoding option in ReopenWithEncoding menu
        reopenWithEncoding.Items?.Add(CreateAutoGuessEncodingItem());
        reopenWithEncoding.Items?.Add(new MenuFlyoutSeparator());

        // Add suggested ANSI encodings
        var appAndSystemANSIEncodings = new HashSet<Encoding>();

        if (EncodingCatalog.TryGetSystemDefaultANSIEncoding(out var systemDefaultANSIEncoding) && systemDefaultANSIEncoding is not UTF8Encoding)
        {
            appAndSystemANSIEncodings.Add(systemDefaultANSIEncoding);
        }
        if (EncodingCatalog.TryGetCurrentCultureANSIEncoding(out var currentCultureANSIEncoding) && currentCultureANSIEncoding is not UTF8Encoding)
        {
            appAndSystemANSIEncodings.Add(currentCultureANSIEncoding);
        }

        if (appAndSystemANSIEncodings.Count > 0)
        {
            foreach (var encoding in appAndSystemANSIEncodings)
            {
                AddEncodingItem(encoding, reopenWithEncoding, saveWithEncoding);
            }
            reopenWithEncoding.Items?.Add(new MenuFlyoutSeparator());
            saveWithEncoding.Items?.Add(new MenuFlyoutSeparator());
        }

        // Add Unicode encodings
        var unicodeEncodings = new List<Encoding>
        {
            new UTF8Encoding(false), // "UTF-8"
            new UTF8Encoding(true), // "UTF-8-BOM"
            new UnicodeEncoding(false, true), // "UTF-16 LE BOM"
            new UnicodeEncoding(true, true), // "UTF-16 BE BOM"
        };

        foreach (var encoding in unicodeEncodings)
        {
            AddEncodingItem(encoding, reopenWithEncoding, saveWithEncoding);
        }

        // Add legacy ANSI encodings
        var ANSIEncodings = EncodingCatalog.GetAllSupportedANSIEncodings();
        if (ANSIEncodings.Length > 0)
        {
            reopenWithEncoding.Items?.Add(new MenuFlyoutSeparator());
            saveWithEncoding.Items?.Add(new MenuFlyoutSeparator());

            var reopenWithEncodingOthers = new MenuFlyoutSubItem()
            {
                Text = _resourceLoader.GetString("TextEditor_EncodingIndicator_FlyoutItem_MoreEncodings"),
                FlowDirection = FlowDirection.RightToLeft,
            };

            var saveWithEncodingOthers = new MenuFlyoutSubItem()
            {
                Text = _resourceLoader.GetString("TextEditor_EncodingIndicator_FlyoutItem_MoreEncodings"),
                FlowDirection = FlowDirection.RightToLeft,
            };

            foreach (var encoding in ANSIEncodings)
            {
                AddEncodingItem(encoding, reopenWithEncodingOthers, saveWithEncodingOthers);
            }

            reopenWithEncoding.Items?.Add(reopenWithEncodingOthers);
            saveWithEncoding.Items?.Add(saveWithEncodingOthers);
        }

        EncodingSelectionFlyout.Items?.Add(reopenWithEncoding);
        EncodingSelectionFlyout.Items?.Add(saveWithEncoding);
    }

    private MenuFlyoutItem CreateAutoGuessEncodingItem()
    {
        var autoGuessEncodingItem = new MenuFlyoutItem()
        {
            Text = _resourceLoader.GetString("TextEditor_EncodingIndicator_FlyoutItem_AutoGuessEncoding"),
            FlowDirection = FlowDirection.LeftToRight,
        };
        autoGuessEncodingItem.Click += async (sender, args) =>
            await ReloadEditorAsync(NotepadsCore.GetSelectedReadyEditor(), decodingMode: DocumentDecodingMode.AutoDetect);
        return autoGuessEncodingItem;
    }

    private void AddEncodingItem(Encoding encoding, MenuFlyoutSubItem reopenWithEncoding, MenuFlyoutSubItem saveWithEncoding)
    {
        const int EncodingMenuFlyoutItemHeight = 30;
        const int EncodingMenuFlyoutItemFontSize = 14;

        var reopenWithEncodingItem = new MenuFlyoutItem()
        {
            Text = EncodingCatalog.GetEncodingName(encoding),
            FlowDirection = FlowDirection.LeftToRight,
            Height = EncodingMenuFlyoutItemHeight,
            FontSize = EncodingMenuFlyoutItemFontSize
        };
        reopenWithEncodingItem.Click += async (sender, args) =>
            await ReloadEditorAsync(NotepadsCore.GetSelectedReadyEditor(), encoding);
        reopenWithEncoding.Items?.Add(reopenWithEncodingItem);

        var saveWithEncodingItem = new MenuFlyoutItem()
        {
            Text = EncodingCatalog.GetEncodingName(encoding),
            FlowDirection = FlowDirection.LeftToRight,
            Height = EncodingMenuFlyoutItemHeight,
            FontSize = EncodingMenuFlyoutItemFontSize
        };
        saveWithEncodingItem.Click += (sender, args) =>
        {
            NotepadsCore.GetSelectedReadyEditor()?.TryChangeEncoding(encoding);
        };
        saveWithEncoding.Items?.Add(saveWithEncodingItem);
    }
}
