// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Workspace;
using Windows.ApplicationModel.Resources;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Controls.GoTo;

public sealed partial class GoToControl : UserControl
{
    public event EventHandler<RoutedEventArgs> OnDismissKeyDown;
    public event EventHandler<GoToEventArgs> OnGoToButtonClicked;

    public event EventHandler<KeyRoutedEventArgs> OnGoToControlKeyDown;

    private int _currentLine;
    private int _maxLine;
    private volatile bool _disposed;
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForCurrentView();
    internal Func<bool> OwnerCommandAdmission { get; set; }

    private bool CanExecuteUserCommand(Control command) =>
        !_disposed && IsEnabled && (command == null || command.IsEnabled) && OwnerCommandAdmission?.Invoke() != false;

    public void SetLineData(int currentLine, int maxLine)
    {
        _currentLine = currentLine;
        _maxLine = maxLine;
    }

    public GoToControl()
    {
        InitializeComponent();

        SetSelectionHighlightColor(ThemeSettingsService.GetEffectiveAccentColor());
        ThemeSettingsService.OnAccentColorChanged += ThemeSettingsService_OnAccentColorChanged;

        Loaded += GoToControl_Loaded;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= GoToControl_Loaded;
        ThemeSettingsService.OnAccentColorChanged -= ThemeSettingsService_OnAccentColorChanged;
    }

    private void GoToControl_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= GoToControl_Loaded;
        if (!CanExecuteUserCommand(GoToBar)) return;
        Focus();
    }

    private async void ThemeSettingsService_OnAccentColorChanged(object sender, Color color)
    {
        await UpdateAccentAsync();
    }

    private Task UpdateAccentAsync() => this.UpdatePresentationAsync(() => !_disposed,
        () => SetSelectionHighlightColor(ThemeSettingsService.GetEffectiveAccentColor()));

    public double GetHeight()
    {
        return GoToRootGrid.Height;
    }

    private void SetSelectionHighlightColor(Color color)
    {
        GoToBar.SelectionHighlightColor = new SolidColorBrush(color);
        GoToBar.SelectionHighlightColorWhenNotFocused = new SolidColorBrush(color);
    }

    public void Focus()
    {
        if (_disposed) return;
        GoToBar.Text = _currentLine.ToString();
        GoToBar.Focus(FocusState.Programmatic);
    }

    private Visibility GetSearchButtonVisibility(string text)
    {
        return string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SearchButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!CanExecuteUserCommand(SearchButton) || string.IsNullOrEmpty(GoToBar.Text) || sender is MenuFlyout) return;

        OnGoToButtonClicked?.Invoke(sender, new GoToEventArgs(GoToBar.Text));
    }

    private void GoToBar_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_disposed || !IsEnabled) return;
        if (e.Key == VirtualKey.Enter && !string.IsNullOrEmpty(GoToBar.Text))
        {
            SearchButton_OnClick(sender, e);
        }

        if (e.Key == VirtualKey.Tab)
        {
            e.Handled = true;
        }
    }

    private void GoToBar_GotFocus(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        GoToBar.SelectionStart = 0;
        GoToBar.SelectionLength = GoToBar.Text.Length;
    }

    private void GoToBar_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        GoToBar.SelectionStart = GoToBar.Text.Length;
    }

    private void DismissButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!CanExecuteUserCommand(DismissButton)) return;
        OnDismissKeyDown?.Invoke(sender, e);
    }

    private void GoToBar_BeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
    {
        if (_disposed || string.IsNullOrEmpty(args.NewText)) return;

        if (!int.TryParse(args.NewText, out var line) || args.NewText.Contains(" "))
        {
            if (CanExecuteUserCommand(GoToBar)) NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("GoTo_NotificationMsg_InputError_InvalidInput"), 1500);
            args.Cancel = true;
        }
        else if (line > _maxLine || line <= 0)
        {
            if (CanExecuteUserCommand(GoToBar)) NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("GoTo_NotificationMsg_InputError_ExceedInputLimit"), 1500);
            args.Cancel = true;
        }
    }

    private void GoToRootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_disposed && IsEnabled && !e.Handled)
        {
            OnGoToControlKeyDown?.Invoke(sender, e);
        }
    }
}
