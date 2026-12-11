// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Controls.FindAndReplace;

public sealed partial class FindAndReplaceControl : UserControl
{
    public event EventHandler<RoutedEventArgs> OnDismissKeyDown;
    public event EventHandler<SearchContext> SearchQueryChanged;

    private void FindAllButton_Click(object sender, RoutedEventArgs args)
    {
        if (!CanSubmitSearch(FindAllButton)) return;
        OnFindAndReplaceButtonClicked?.Invoke(this, new FindAndReplaceEventArgs(AcceptSearchContext(), null, FindAndReplaceMode.FindAll));
    }

    private void FindAllAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (args != null) args.Handled = true;
        FindAllButton_Click(this, null);
    }
    public event EventHandler<FindAndReplaceEventArgs> OnFindAndReplaceButtonClicked;
    public event EventHandler<bool> OnToggleReplaceModeButtonClicked;
    public event EventHandler<KeyRoutedEventArgs> OnFindReplaceControlKeyDown;

    //When enter key is pressed focus is returned to control
    //This variable is used to remove flicker in text selection
    private bool _enterPressed = false;

    private bool _shouldUpdateSearchString = true;
    private bool _acceptedMatchCase;
    private bool _acceptedMatchWholeWord;
    private bool _acceptedUseRegex;
    private volatile bool _disposed;
    internal Func<bool> OwnerCommandAdmission { get; set; }

    public FindAndReplaceControl()
    {
        InitializeComponent();

        SetSelectionHighlightColor(ThemeSettingsService.GetEffectiveAccentColor());
        ThemeSettingsService.OnAccentColorChanged += ThemeSettingsService_OnAccentColorChanged;
        if (OptionButton.Flyout != null) OptionButton.Flyout.Opening += OptionButtonFlyout_Opening;

        Loaded += FindAndReplaceControl_Loaded;
        IsEnabledChanged += FindAndReplaceControl_IsEnabledChanged;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= FindAndReplaceControl_Loaded;
        IsEnabledChanged -= FindAndReplaceControl_IsEnabledChanged;
        if (OptionButton.Flyout != null) OptionButton.Flyout.Opening -= OptionButtonFlyout_Opening;
        ThemeSettingsService.OnAccentColorChanged -= ThemeSettingsService_OnAccentColorChanged;
    }

    private SearchContext AcceptSearchContext()
    {
        var context = new SearchContext(FindBar.Text, MatchCaseToggle.IsChecked, MatchWholeWordToggle.IsChecked, UseRegexToggle.IsChecked);
        _acceptedMatchCase = context.MatchCase;
        _acceptedMatchWholeWord = context.MatchWholeWord;
        _acceptedUseRegex = context.UseRegex;
        return context;
    }

    private void FindAndReplaceControl_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= FindAndReplaceControl_Loaded;
        if (_disposed) return;
        if (!CanExecuteOwnerCommand())
        {
            ReconcileOptionProjection(restoreChecked: false);
            return;
        }
        if (!FindBar.IsEnabled) return;
        Focus(string.Empty, FindAndReplaceMode.FindOnly);
    }

    private async void ThemeSettingsService_OnAccentColorChanged(object sender, Color color)
    {
        await UpdateAccentAsync();
    }

    private Task UpdateAccentAsync() => this.UpdatePresentationAsync(() => !_disposed,
        () => SetSelectionHighlightColor(ThemeSettingsService.GetEffectiveAccentColor()));

    public double GetHeight(bool showReplaceBar)
    {
        double rowsHeight = FindBarPlaceHolder.Height + (showReplaceBar ? ReplaceBarPlaceHolder.Height : 0);
        return rowsHeight + FindAndReplaceRootGrid.Padding.Top + FindAndReplaceRootGrid.Padding.Bottom;
    }

    private void SetSelectionHighlightColor(Color color)
    {
        FindBar.SelectionHighlightColor = new SolidColorBrush(color);
        FindBar.SelectionHighlightColorWhenNotFocused = new SolidColorBrush(color);
        ReplaceBar.SelectionHighlightColor = new SolidColorBrush(color);
        ReplaceBar.SelectionHighlightColorWhenNotFocused = new SolidColorBrush(color);
    }

    public void Focus(string searchString, FindAndReplaceMode mode)
    {
        if (_disposed) return;
        if (_shouldUpdateSearchString && !string.IsNullOrEmpty(searchString)) FindBar.Text = searchString;

        if (mode is FindAndReplaceMode.FindOnly or FindAndReplaceMode.FindAll)
        {
            FindBar.Focus(FocusState.Programmatic);
        }
        else
        {
            ReplaceBar.Focus(FocusState.Programmatic);
        }

        FindBar_OnTextChanged(null, null);
    }

    public void ShowReplaceBar(bool showReplaceBar)
    {
        if (showReplaceBar)
        {
            ToggleReplaceModeButtonGrid.SetValue(Grid.RowSpanProperty, 2);
            ToggleReplaceModeButton.Content = new FontIcon { Glyph = "\xE011", FontSize = 12 };
            ReplaceBarPlaceHolder.Visibility = Visibility.Visible;
            if (!string.IsNullOrEmpty(FindBar.Text))
            {
                ReplaceButton.IsEnabled = true;
                ReplaceAllButton.IsEnabled = true;
            }
        }
        else
        {
            ToggleReplaceModeButtonGrid.SetValue(Grid.RowSpanProperty, 1);
            ToggleReplaceModeButton.Content = new FontIcon { Glyph = "\xE00F", FontSize = 12 };
            ReplaceBarPlaceHolder.Visibility = Visibility.Collapsed;
            ReplaceButton.IsEnabled = false;
            ReplaceAllButton.IsEnabled = false;
        }
    }

    private void DismissButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!CanExecuteUserCommand(DismissButton)) return;
        OnDismissKeyDown?.Invoke(sender, e);
    }

    private void FindBar_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_disposed) return;
        if (e != null)
        {
            var context = AcceptSearchContext();
            UpdateOptionSelectionIndicator();
            SearchQueryChanged?.Invoke(this, context);
        }
        if (FindAllButton != null) FindAllButton.IsEnabled = CanExecuteOwnerCommand() && !string.IsNullOrEmpty(FindBar.Text);
        if (!string.IsNullOrEmpty(FindBar.Text))
        {
            SearchForwardButton.IsEnabled = true;
            SearchBackwardButton.IsEnabled = true;
            if (ReplaceBarPlaceHolder.Visibility == Visibility.Visible)
            {
                ReplaceButton.IsEnabled = true;
                ReplaceAllButton.IsEnabled = true;
            }
        }
        else
        {
            SearchForwardButton.IsEnabled = false;
            SearchBackwardButton.IsEnabled = false;
            ReplaceButton.IsEnabled = false;
            ReplaceAllButton.IsEnabled = false;
        }
    }

    private bool CanExecuteOwnerCommand() => !_disposed && IsEnabled && OwnerCommandAdmission?.Invoke() != false;

    private bool CanExecuteUserCommand(Control command) => CanExecuteOwnerCommand() && (command == null || command.IsEnabled);

    private bool CanSubmitSearch(Control command) => CanExecuteUserCommand(command) && !string.IsNullOrEmpty(FindBar.Text);

    private void SearchForwardButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyout || !CanSubmitSearch(SearchForwardButton)) return;

        OnFindAndReplaceButtonClicked?.Invoke(sender, new FindAndReplaceEventArgs(AcceptSearchContext(), null, FindAndReplaceMode.FindOnly, SearchDirection.Next));
    }

    private void SearchBackwardButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyout || !CanSubmitSearch(SearchBackwardButton)) return;

        OnFindAndReplaceButtonClicked?.Invoke(sender, new FindAndReplaceEventArgs(AcceptSearchContext(), null, FindAndReplaceMode.FindOnly, SearchDirection.Previous));
    }

    private void FindBar_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_disposed || !IsEnabled) return;
        var shiftDown = Window.Current.CoreWindow.GetKeyState(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        var ctrlDown = Window.Current.CoreWindow.GetKeyState(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var altDown = Window.Current.CoreWindow.GetKeyState(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);


        // Ctrl+Alt+Enter belongs to Replace All's keyboard accelerator.
        // Running the field's Enter command as well would execute two actions.
        if (e.Key == VirtualKey.Enter && !ctrlDown && !altDown && !string.IsNullOrEmpty(FindBar.Text))
        {
            if (!CanSubmitSearch(shiftDown ? SearchBackwardButton : SearchForwardButton)) return;
            _enterPressed = true;
            if (shiftDown)
            {
                SearchBackwardButton_OnClick(sender, e);
            }
            else
            {
                SearchForwardButton_OnClick(sender, e);
            }
        }
        else if (e.Key == VirtualKey.Tab)
        {
            e.Handled = true;
            if (ReplaceBarPlaceHolder.Visibility == Visibility.Visible) ReplaceBar.Focus(FocusState.Programmatic);
        }
    }

    private void FindBar_GotFocus(object sender, RoutedEventArgs e)
    {
        _enterPressed = false;
        _shouldUpdateSearchString = false;
        FindBar.SelectionStart = 0;
        FindBar.SelectionLength = FindBar.Text.Length;
    }

    private void FindBar_LostFocus(object sender, RoutedEventArgs e)
    {
        _shouldUpdateSearchString = true;
        if (_enterPressed) return;
        FindBar.SelectionStart = FindBar.Text.Length;
    }

    private void ReplaceBar_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_disposed || !IsEnabled) return;
        var shiftDown = Window.Current.CoreWindow.GetKeyState(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        var ctrlDown = Window.Current.CoreWindow.GetKeyState(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var altDown = Window.Current.CoreWindow.GetKeyState(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);

        if (e.Key == VirtualKey.Enter && !ctrlDown && !altDown && !string.IsNullOrEmpty(FindBar.Text))
        {
            if (!CanSubmitSearch(ReplaceButton)) return;
            _enterPressed = true;
            if (shiftDown)
            {
                OnFindAndReplaceButtonClicked?.Invoke(sender,
                    new FindAndReplaceEventArgs(AcceptSearchContext(), ReplaceBar.Text, FindAndReplaceMode.Replace, SearchDirection.Previous));
            }
            else
            {
                ReplaceButton_OnClick(sender, e);
            }
        }
        else if (e.Key == VirtualKey.Tab)
        {
            e.Handled = true;
            if (ReplaceBarPlaceHolder.Visibility == Visibility.Visible) FindBar.Focus(FocusState.Programmatic);
        }
    }

    private void ReplaceBar_GotFocus(object sender, RoutedEventArgs e)
    {
        _enterPressed = false;
        _shouldUpdateSearchString = false;
        ReplaceBar.SelectionStart = 0;
        ReplaceBar.SelectionLength = ReplaceBar.Text.Length;
    }

    private void ReplaceBar_LostFocus(object sender, RoutedEventArgs e)
    {
        _shouldUpdateSearchString = true;
        if (_enterPressed) return;
        ReplaceBar.SelectionStart = ReplaceBar.Text.Length;
    }

    private void ReplaceBar_OnTextChanged(object sender, TextChangedEventArgs e)
    {
    }

    private void ReplaceButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!CanSubmitSearch(ReplaceButton)) return;
        OnFindAndReplaceButtonClicked?.Invoke(sender, new FindAndReplaceEventArgs(AcceptSearchContext(), ReplaceBar.Text, FindAndReplaceMode.Replace, SearchDirection.Next));
    }

    private void ReplaceAllButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!CanSubmitSearch(ReplaceAllButton)) return;
        OnFindAndReplaceButtonClicked?.Invoke(sender, new FindAndReplaceEventArgs(AcceptSearchContext(), ReplaceBar.Text, FindAndReplaceMode.ReplaceAll));
    }

    private void OptionButtonFlyout_Opening(object sender, object e) => ReconcileOptionProjection(restoreChecked: false);

    private void FindAndReplaceControl_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (CanExecuteOwnerCommand()) ReconcileOptionProjection(restoreChecked: false);
    }

    private void UpdateOptionSelectionIndicator()
    {
        OptionButtonSelectionIndicator.Visibility =
            (MatchCaseToggle.IsChecked || MatchWholeWordToggle.IsChecked || UseRegexToggle.IsChecked)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RestoreRejectedOption(object sender)
    {
        if (ReferenceEquals(sender, MatchCaseToggle))
        {
            MatchCaseToggle.IsChecked = _acceptedMatchCase;
        }
        else if (ReferenceEquals(sender, MatchWholeWordToggle))
        {
            MatchWholeWordToggle.IsChecked = _acceptedMatchWholeWord;
        }
        else if (ReferenceEquals(sender, UseRegexToggle))
        {
            UseRegexToggle.IsChecked = _acceptedUseRegex;
        }
        else
        {
            MatchCaseToggle.IsChecked = _acceptedMatchCase;
            MatchWholeWordToggle.IsChecked = _acceptedMatchWholeWord;
            UseRegexToggle.IsChecked = _acceptedUseRegex;
        }
    }

    private bool CanExecuteOptionToggle(object sender) =>
        CanExecuteUserCommand(sender as Control) &&
        !(ReferenceEquals(sender, MatchWholeWordToggle) && UseRegexToggle.IsChecked) &&
        !(ReferenceEquals(sender, UseRegexToggle) && MatchWholeWordToggle.IsChecked);

    internal void ReconcileOptionProjection(bool restoreChecked = false, object rejectedSender = null)
    {
        if (_disposed) return;
        var admitted = CanExecuteOwnerCommand();
        if (restoreChecked)
        {
            RestoreRejectedOption(rejectedSender);
        }
        else if (admitted)
        {
            _acceptedMatchCase = MatchCaseToggle.IsChecked;
            _acceptedMatchWholeWord = MatchWholeWordToggle.IsChecked;
            _acceptedUseRegex = UseRegexToggle.IsChecked;
        }
        MatchCaseToggle.IsEnabled = admitted;
        MatchWholeWordToggle.IsEnabled = admitted && !UseRegexToggle.IsChecked;
        UseRegexToggle.IsEnabled = admitted && !MatchWholeWordToggle.IsChecked;
        if (FindAllButton != null) FindAllButton.IsEnabled = admitted && !string.IsNullOrEmpty(FindBar.Text);
        UpdateOptionSelectionIndicator();
    }

    private void OptionButtonFlyoutItem_OnClick(object sender, RoutedEventArgs e)
    {
        if (!CanExecuteOptionToggle(sender))
        {
            ReconcileOptionProjection(restoreChecked: true, rejectedSender: sender);
            return;
        }
        var context = AcceptSearchContext();
        ReconcileOptionProjection(restoreChecked: false);
        SearchQueryChanged?.Invoke(this, context);
    }

    private void FindAndReplaceRootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // The editor's shortcut handler leaves F3 and Shift+F3 to this panel's accelerators.
        if (!e.Handled)
        {
            OnFindReplaceControlKeyDown?.Invoke(sender, e);
        }
    }

    private void ToggleReplaceModeButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || !CanExecuteUserCommand(ToggleReplaceModeButton)) return;
        var shouldUpdateSearchString = _shouldUpdateSearchString;
        _shouldUpdateSearchString = false;
        try { OnToggleReplaceModeButtonClicked?.Invoke(sender, ReplaceBarPlaceHolder.Visibility == Visibility.Collapsed ? true : false); }
        finally
        {
            // An owner can reject a stale closing-panel request without moving
            // focus back here. Do not retain the temporary prefill suppression.
            if (FindBar.FocusState == FocusState.Unfocused && ReplaceBar.FocusState == FocusState.Unfocused)
                _shouldUpdateSearchString = shouldUpdateSearchString;
        }
    }
}
