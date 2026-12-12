// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Windows.ApplicationModel.Resources;
using Windows.System;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorContextFlyout : MenuFlyout
{
    private MenuFlyoutItem _cut;
    private MenuFlyoutItem _copy;
    private MenuFlyoutItem _paste;
    private MenuFlyoutItem _undo;
    private MenuFlyoutItem _redo;
    private MenuFlyoutItem _selectAll;
    private MenuFlyoutItem _webSearch;
    private MenuFlyoutItem _wordWrap;
    private MenuFlyoutItem _rightToLeftReadingOrder;
    private ToggleMenuFlyoutItem _previewScrollSync;
    private long _previewScrollSyncCallback;
    private bool _previewScrollSyncRegistered, _updatingPreviewScrollSync;
    private MenuFlyoutItem _share;
    private Control _presenter;
    private bool _disposed;
    private bool CanExecuteCommand => !_disposed && _textEditorCore.IsInputEnabled &&
        (_textEditor is not TextEditor editor || editor.CanExecuteSourceCommand);

    private readonly ITextEditor _textEditor;
    private readonly TextEditorCore _textEditorCore;

    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForCurrentView();

    public TextEditorContextFlyout(ITextEditor editor, TextEditorCore editorCore)
    {
        _textEditor = editor;
        _textEditorCore = editorCore;

        Items.Add(Cut);
        Items.Add(Copy);
        Items.Add(Paste);
        Items.Add(Undo);
        Items.Add(Redo);
        Items.Add(SelectAll);
        Items.Add(new MenuFlyoutSeparator());
        Items.Add(WordWrap);
        Items.Add(RightToLeftReadingOrder);
        AddEditorTools();
        Items.Add(WebSearch);
        Items.Add(PreviewToggle);
        Items.Add(PreviewScrollSync);
        Items.Add(Share);

        Opening += TextEditorContextFlyout_Opening;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Opening -= TextEditorContextFlyout_Opening;
        if (_previewScrollSyncRegistered)
        {
            _previewScrollSync.UnregisterPropertyChangedCallback(ToggleMenuFlyoutItem.IsCheckedProperty, _previewScrollSyncCallback);
            _previewScrollSyncRegistered = false;
        }
        _presenter = null;
    }

    protected override Control CreatePresenter()
    {
        _presenter = base.CreatePresenter();
        return _presenter;
    }

    private void TextEditorContextFlyout_Opening(object sender, object e)
    {
        // XAML copies the LTR native target's direction as a local presenter
        // value before Opening, so a style setter cannot override it. Keep the
        // framework's presenter and apply the owning editor's chrome direction.
        if (_presenter != null && _textEditor is FrameworkElement owner)
        {
            _presenter.FlowDirection = owner.FlowDirection;
        }

        var admitted = CanExecuteCommand;
        if (!admitted || !_textEditorCore.HasSelection)
        {
            PrepareForInsertionMode();
        }
        else
        {
            PrepareForSelectionMode();
        }

        Undo.IsEnabled = admitted && (_textEditorCore.HasPendingReplacement || (_textEditorCore.CanEdit && _textEditorCore.CanUndo));
        Redo.IsEnabled = admitted && _textEditorCore.CanEdit && _textEditorCore.CanRedo;
        Cut.IsEnabled = admitted && _textEditorCore.CanEdit && _textEditorCore.HasSelection;
        Copy.IsEnabled = admitted && _textEditorCore.CanSelect && _textEditorCore.HasSelection;
        SelectAll.IsEnabled = admitted && _textEditorCore.CanSelect;
        Paste.IsEnabled = admitted && _textEditorCore.CanEdit;
        _lineTools.IsEnabled = admitted && _textEditorCore.CanTransformSelectedLines;

        PreviewToggle.IsEnabled = admitted && _textEditor.Mode == TextEditorMode.Editing;
        PreviewToggle.Visibility = FileTypeUtility.IsPreviewSupported(_textEditor.FileType, _textEditor.DocumentLanguage?.Id) ? Visibility.Visible : Visibility.Collapsed;
        bool sync = true;
        bool hasPreview = admitted && _textEditor is TextEditor editor && editor.TryGetMarkdownScrollSync(out sync);
        PreviewScrollSync.Visibility = hasPreview ? Visibility.Visible : Visibility.Collapsed;
        PreviewScrollSync.IsEnabled = hasPreview;
        _updatingPreviewScrollSync = true;
        try { PreviewScrollSync.IsChecked = sync; }
        finally { _updatingPreviewScrollSync = false; }
        WordWrap.IsEnabled = admitted;
        WebSearch.IsEnabled = admitted && _textEditorCore.CanSelect && _textEditorCore.HasSelection;
        Share.IsEnabled = admitted && _textEditorCore.CanSelect;
        WordWrap.Icon.Visibility = (_textEditorCore.TextWrapping == TextWrapping.Wrap) ? Visibility.Visible : Visibility.Collapsed;
        RightToLeftReadingOrder.IsEnabled = admitted;
        RightToLeftReadingOrder.Icon.Visibility = admitted && _textEditorCore.RightToLeftReadingOrder ? Visibility.Visible : Visibility.Collapsed;
    }

    public void PrepareForInsertionMode()
    {
        WebSearch.Visibility = Visibility.Collapsed;
        Share.Text = _resourceLoader.GetString("TextEditor_ContextFlyout_ShareButtonDisplayText");
    }

    public void PrepareForSelectionMode()
    {
        WebSearch.Visibility = Visibility.Visible;
        Share.Text = _resourceLoader.GetString("TextEditor_ContextFlyout_ShareSelectedButtonDisplayText");
    }

    public MenuFlyoutItem Cut
    {
        get
        {
            if (_cut != null) return _cut;

            _cut = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.Cut), Text = _resourceLoader.GetString("TextEditor_ContextFlyout_CutButtonDisplayText") };
            _cut.KeyboardAccelerators.Add(new KeyboardAccelerator()
            {
                Modifiers = VirtualKeyModifiers.Control,
                Key = VirtualKey.X,
                IsEnabled = false,
            });
            _cut.Click += (sender, args) => ExecuteCommand(() => ((TextEditor)_textEditor).CutSelectedTextToWindowsClipboard(null));
            return _cut;
        }
    }

    public MenuFlyoutItem Copy
    {
        get
        {
            if (_copy != null) return _copy;

            _copy = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.Copy), Text = _resourceLoader.GetString("TextEditor_ContextFlyout_CopyButtonDisplayText") };
            _copy.KeyboardAccelerators.Add(new KeyboardAccelerator()
            {
                Modifiers = VirtualKeyModifiers.Control,
                Key = VirtualKey.C,
                IsEnabled = false,
            });
            _copy.Click += (sender, args) => ExecuteCommand(() => _textEditor.CopyTextToWindowsClipboard(null));
            return _copy;
        }
    }

    public MenuFlyoutItem Paste
    {
        get
        {
            if (_paste != null) return _paste;

            _paste = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.Paste), Text = _resourceLoader.GetString("TextEditor_ContextFlyout_PasteButtonDisplayText") };
            _paste.KeyboardAccelerators.Add(new KeyboardAccelerator()
            {
                Modifiers = VirtualKeyModifiers.Control,
                Key = VirtualKey.V,
                IsEnabled = false,
            });
            _paste.Click += async (sender, args) => await PasteFromContextAsync();
            return _paste;
        }
    }

    public MenuFlyoutItem Undo
    {
        get
        {
            if (_undo != null) return _undo;

            _undo = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.Undo), Text = _resourceLoader.GetString("TextEditor_ContextFlyout_UndoButtonDisplayText") };
            _undo.KeyboardAccelerators.Add(new KeyboardAccelerator()
            {
                Modifiers = VirtualKeyModifiers.Control,
                Key = VirtualKey.Z,
                IsEnabled = false,
            });
            _undo.Click += (sender, args) => ExecuteCommand(_textEditorCore.Undo);
            return _undo;
        }
    }

    public MenuFlyoutItem Redo
    {
        get
        {
            if (_redo != null) return _redo;

            _redo = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.Redo), Text = _resourceLoader.GetString("TextEditor_ContextFlyout_RedoButtonDisplayText") };
            _redo.KeyboardAccelerators.Add(new KeyboardAccelerator()
            {
                Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift,
                Key = VirtualKey.Z,
                IsEnabled = false,
            });
            _redo.KeyboardAcceleratorTextOverride = "Ctrl+Shift+Z";
            _redo.Click += (sender, args) => ExecuteCommand(_textEditorCore.Redo);
            return _redo;
        }
    }

    public MenuFlyoutItem SelectAll
    {
        get
        {
            if (_selectAll != null) return _selectAll;

            _selectAll = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.SelectAll), Text = _resourceLoader.GetString("TextEditor_ContextFlyout_SelectAllButtonDisplayText") };
            _selectAll.KeyboardAccelerators.Add(new KeyboardAccelerator()
            {
                Modifiers = VirtualKeyModifiers.Control,
                Key = VirtualKey.A,
                IsEnabled = false,
            });
            _selectAll.Click += (sender, args) => ExecuteCommand(_textEditorCore.SelectAll);
            return _selectAll;
        }
    }

    public MenuFlyoutItem WebSearch
    {
        get
        {
            if (_webSearch != null) return _webSearch;

            _webSearch = new MenuFlyoutItem
            {
                Text = _resourceLoader.GetString("TextEditor_ContextFlyout_WebSearchButtonDisplayText"),
                Icon = new FontIcon()
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    Glyph = "\uE721"
                }
            };
            _webSearch.KeyboardAccelerators.Add(new KeyboardAccelerator()
            {
                Modifiers = VirtualKeyModifiers.Control,
                Key = VirtualKey.E,
                IsEnabled = false,
            });
            _webSearch.Click += async (sender, args) => await SearchWebFromContextAsync();

            return _webSearch;
        }
    }

    public MenuFlyoutItem Share
    {
        get
        {
            if (_share != null) return _share;

            _share = new MenuFlyoutItem { Icon = new SymbolIcon(Symbol.Share), Text = _resourceLoader.GetString("TextEditor_ContextFlyout_ShareButtonDisplayText") };
            _share.Click += (sender, args) => ShareFromContext();
            return _share;
        }
    }

    public MenuFlyoutItem WordWrap
    {
        get
        {
            if (_wordWrap != null) return _wordWrap;

            _wordWrap = new MenuFlyoutItem
            {
                Text = _resourceLoader.GetString("TextEditor_ContextFlyout_WordWrapButtonDisplayText"),
                Icon = new FontIcon()
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    Glyph = "\uE73E"
                }
            };
            _wordWrap.KeyboardAccelerators.Add(new KeyboardAccelerator()
            {
                Modifiers = VirtualKeyModifiers.Menu,
                Key = VirtualKey.Z,
                IsEnabled = false,
            });
            _wordWrap.Icon.Visibility = _textEditorCore.TextWrapping == TextWrapping.Wrap ? Visibility.Visible : Visibility.Collapsed;
            _wordWrap.Click += (sender, args) => ToggleWordWrapFromContext();
            return _wordWrap;
        }
    }

    // A retained flyout item can outlive the Opening projection or its owner.
    // All user callbacks share invocation admission; internal restoration keeps
    // using the core configuration and cleanup methods directly.
    private void ExecuteCommand(Action command)
    {
        if (CanExecuteCommand) command();
    }

    private Task ExecuteCommandAsync(Func<Task> command)
    {
        var work = CanExecuteCommand ? command() : Task.CompletedTask;
        ObserveContextCommandTask(work);
        return work;
    }
    partial void ObserveContextCommandTask(Task work);

    private Func<bool> CaptureCommandAdmission()
    {
        var ownerAdmission = _textEditor is TextEditor editor ? editor.CaptureSourceCommandAdmission() : null;
        return () => !_disposed && _textEditorCore.IsInputEnabled && ownerAdmission?.Invoke() != false;
    }

    private Task SearchWebFromContextAsync() => ExecuteCommandAsync(_textEditorCore.SearchInWebAsync);

    private Task PasteFromContextAsync() => ExecuteCommandAsync(() =>
        _textEditorCore.PastePlainTextFromWindowsClipboardForCommandAsync(CaptureCommandAdmission()));

    private void ShareFromContext()
    {
        if (!CanExecuteCommand || !_textEditorCore.CanSelect) return;
        var handled = false;
        BeforeShowShareUI(ref handled);
        if (!handled) Windows.ApplicationModel.DataTransfer.DataTransferManager.ShowShareUI();
    }
    partial void BeforeShowShareUI(ref bool handled);

    private void ToggleWordWrapFromContext()
    {
        if (!CanExecuteCommand) return;
        _textEditorCore.ToggleWordWrapFromCommand();
        _wordWrap.Icon.Visibility = _textEditorCore.TextWrapping == TextWrapping.Wrap ? Visibility.Visible : Visibility.Collapsed;
    }

    public MenuFlyoutItem RightToLeftReadingOrder
    {
        get
        {
            if (_rightToLeftReadingOrder != null) return _rightToLeftReadingOrder;
            _rightToLeftReadingOrder = new MenuFlyoutItem
            {
                Text = _resourceLoader.GetString("TextEditor_ContextFlyout_RightToLeftReadingOrderButtonDisplayText"),
                Icon = new FontIcon
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    Glyph = "\uE73E",
                    Visibility = _textEditorCore.RightToLeftReadingOrder ? Visibility.Visible : Visibility.Collapsed
                }
            };
            _rightToLeftReadingOrder.Click += (_, _) =>
            {
                if (!CanExecuteCommand) return;
                _textEditorCore.RightToLeftReadingOrder = !_textEditorCore.RightToLeftReadingOrder;
                _rightToLeftReadingOrder.Icon.Visibility = _textEditorCore.RightToLeftReadingOrder ? Visibility.Visible : Visibility.Collapsed;
            };
            return _rightToLeftReadingOrder;
        }
    }

    internal ToggleMenuFlyoutItem PreviewScrollSync
    {
        get
        {
            if (_previewScrollSync != null) return _previewScrollSync;
            _previewScrollSync = new ToggleMenuFlyoutItem
            {
                Text = _resourceLoader.GetString("MarkdownPreview_ScrollSync"),
                Visibility = Visibility.Collapsed,
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(_previewScrollSync, "MarkdownPreviewScrollSync");
            _previewScrollSyncCallback = _previewScrollSync.RegisterPropertyChangedCallback(
                ToggleMenuFlyoutItem.IsCheckedProperty, (_, _) =>
                {
                    if (!_updatingPreviewScrollSync && CanExecuteCommand && _textEditor is TextEditor editor)
                        editor.SetMarkdownScrollSync(_previewScrollSync.IsChecked);
                });
            _previewScrollSyncRegistered = true;
            return _previewScrollSync;
        }
    }

}
