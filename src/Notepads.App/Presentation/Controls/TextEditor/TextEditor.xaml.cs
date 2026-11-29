// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Controls;
using Notepads.Features.Documents;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Storage;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.GoTo;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Input;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Workspace;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.Resources;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditor : ITextEditor, IDisposable
{
    public new event RoutedEventHandler Loaded;
    public new event KeyEventHandler KeyDown;
    public event EventHandler ModificationStateChanged;
    public event EventHandler FileModificationStateChanged;
    public event EventHandler LineEndingChanged;
    public event EventHandler EncodingChanged;
    public event EventHandler TextChanging;
    public event EventHandler ChangeReverted;
    public event EventHandler SelectionChanged;
    public event EventHandler FontZoomFactorChanged;
    public event EventHandler FileSaved;
    public event EventHandler FileReloaded;
    public event EventHandler FileRenamed;

    public Guid Id { get; set; }

    private string _fileNamePlaceholder = string.Empty;
    public string FileNamePlaceholder
    {
        get => _fileNamePlaceholder;
        set
        {
            _fileNamePlaceholder = value;
            _useContentBasedTitle = EditingFile == null && IsDefaultUntitledName(value);
            UpdateDocumentInfo();
        }
    }

    public FileType FileType { get; private set; }

    public string EditingFileName { get; private set; }

    public string EditingFilePath { get; private set; }

    private StorageFile _editingFile;

    public StorageFile EditingFile
    {
        get => _editingFile;
        private set
        {
            _editingFile = value;
            if (value != null) _useContentBasedTitle = false;
            UpdateDocumentInfo();
        }
    }

    private void UpdateDocumentInfo()
    {
        if (EditingFile == null)
        {
            EditingFileName = null;
            EditingFilePath = null;
            FileType = FileTypeUtility.GetFileTypeByFileName(FileNamePlaceholder);
        }
        else
        {
            EditingFileName = EditingFile.Name;
            EditingFilePath = EditingFile.Path;
            FileType = FileTypeUtility.GetFileTypeByFileName(EditingFile.Name);
        }

        RefreshDocumentLanguage();
        RefreshDisplayTitle();
        // Hide content preview if current file type is not supported for previewing
        if (!IsMarkdownPreviewSupported)
        {
            if (SplitPanel != null && SplitPanel.Visibility == Visibility.Visible)
            {
                ShowHideContentPreview();
            }
        }
    }

    private bool _isModified;

    public bool IsDocumentEmpty => TextEditorCore.IsDocumentEmpty;

    public long DocumentLength => TextEditorCore.DocumentLength;

    public bool IsModified
    {
        get => _isModified;
        private set
        {
            if (_isModified != value)
            {
                _isModified = value;
                ModificationStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public FileModificationState FileModificationState
    {
        get => _fileModificationState;
        private set
        {
            if (_fileModificationState != value)
            {
                _fileModificationState = value;
                FileModificationStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private bool _loaded;

    private FileModificationState _fileModificationState;

    private bool _isContentPreviewPanelOpened;

    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForCurrentView();

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "The poll task owns and disposes this source in its finally block; Dispose cancels and drains that task first.")]
    private CancellationTokenSource _fileStatusCheckerCancellationTokenSource;
    private Task _fileStatusCheckerCompletion = Task.CompletedTask;

    private readonly int _fileStatusCheckerPollingRateInSec = 6;

    private readonly double _fileStatusCheckerDelayInSec = 0.3;

    private readonly SemaphoreSlim _fileStatusSemaphoreSlim = new(1, 1);
    private bool _disposed;

    private readonly KeyboardCommandHandler _keyboardCommandHandler;

    private SearchContext _lastSearchContext = new(string.Empty);

    public TextEditorMode Mode { get; private set; } = TextEditorMode.Editing;

    public bool DisplayLineNumbers
    {
        get => TextEditorCore.DisplayLineNumbers;
        set => TextEditorCore.DisplayLineNumbers = value;
    }

    public bool DisplayLineHighlighter
    {
        get => TextEditorCore.DisplayLineHighlighter;
        set => TextEditorCore.DisplayLineHighlighter = value;
    }

    public TextEditor()
    {
        InitializeComponent();
        _findAllHeightCallback = FindAllResultsRow.RegisterPropertyChangedCallback(RowDefinition.HeightProperty, FindAllHeightChanged);

        TextEditorCore.TextChanging += TextEditorCore_OnTextChanging;
        TextEditorCore.TextChanged += TextEditorCore_OnTitleTextChanged;
        TextEditorCore.TextChanged += FindAllDocumentChanged;
        TextEditorCore.LanguageDetectionRequested += OnLanguageDetectionRequested;
        TextEditorCore.SyntaxStatusChanged += OnSyntaxStatusChanged;
        TextEditorCore.IndentationChanged += OnIndentationChanged;
        TextEditorCore.IndentationOverrideChanged += OnIndentationOverrideChanged;
        TextEditorCore.ModificationStateChanged += TextEditorCore_OnModificationStateChanged;
        TextEditorCore.SelectionChanged += TextEditorCore_OnSelectionChanged;
        TextEditorCore.SizeChanged += TextEditorCore_OnSizeChanged;
        TextEditorCore.KeyDown += TextEditorCore_OnKeyDown;
        TextEditorCore.CopyTextToWindowsClipboardRequested += TextEditorCore_CopyTextToWindowsClipboardRequested;
        TextEditorCore.CutSelectedTextToWindowsClipboardRequested += TextEditorCore_CutSelectedTextToWindowsClipboardRequested;
        TextEditorCore.ContextFlyout = new TextEditorContextFlyout(this, TextEditorCore);

        // Init shortcuts
        _keyboardCommandHandler = GetKeyboardCommandHandler();

        base.Loaded += TextEditor_Loaded;
        base.Unloaded += TextEditor_Unloaded;
        base.PreviewKeyDown += TextEditor_PreviewKeyDown;
        base.KeyDown += TextEditor_KeyDown;

        LanguageChanged += PreviewLanguageChanged;
        TextEditorCore.FontZoomFactorChanged += TextEditorCore_OnFontZoomFactorChanged;
        RefreshDocumentLanguage();
    }

    private void TextEditor_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        KeyDown?.Invoke(this, e);
    }

    private void TextEditor_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;
        if (_markdownPreview is { } markdown &&
            TryHandleMarkdownPreviewKey(markdown, e)) return;
        if (e.Key == VirtualKey.Escape &&
            (FindAllPanel?.Visibility == Visibility.Visible || FindAndReplacePlaceholder?.Visibility == Visibility.Visible ||
             GoToPlaceholder?.Visibility == Visibility.Visible || _isContentPreviewPanelOpened || _diffGeneration != null))
        {
            OnEscapeKeyDown();
            e.Handled = true;
            return;
        }

        // Scintilla handles Ctrl+T before the normal KeyDown event bubbles to the page.
        // Forward this application shortcut while it can still override the editor binding.
        if (e.Key == VirtualKey.T &&
            Window.Current.CoreWindow.GetKeyState(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down) &&
            !Window.Current.CoreWindow.GetKeyState(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down) &&
            !Window.Current.CoreWindow.GetKeyState(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down))
        {
            KeyDown?.Invoke(this, e);
        }
    }

    // Unhook events and clear state
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var failures = new List<Exception>();
        BeginShutdown(StopContentPreview, failures);
        BeginShutdown(CancelSearch, failures);
        BeginShutdown(CloseSideBySideDiffViewer, failures);
        BeginShutdown(StopCheckingFileStatus, failures);
        BeginShutdown(StopContentComparison, failures);
        BeginShutdown(_documentOperations.Dispose, failures);
        try { DisposeUserInterface(); }
        catch (Exception failure) { failures.Add(failure); }
        finally
        {
            _ = CompleteDisposalAsync(failures.Count == 0 ? null : new AggregateException(failures));
        }
    }

    private void DisposeUserInterface()
    {
        FindAllResultsRow.UnregisterPropertyChangedCallback(RowDefinition.HeightProperty, _findAllHeightCallback);
        base.SizeChanged -= FindAllArea_SizeChanged;
        FindAllHost.SizeChanged -= FindAllArea_SizeChanged;
        TextEditorCore.IsEnabled = false;

        TextEditorCore.TextChanging -= TextEditorCore_OnTextChanging;
        TextEditorCore.TextChanged -= TextEditorCore_OnTitleTextChanged;
        TextEditorCore.TextChanged -= FindAllDocumentChanged;
        TextEditorCore.LanguageDetectionRequested -= OnLanguageDetectionRequested;
        TextEditorCore.SyntaxStatusChanged -= OnSyntaxStatusChanged;
        TextEditorCore.IndentationChanged -= OnIndentationChanged;
        TextEditorCore.IndentationOverrideChanged -= OnIndentationOverrideChanged;
        TextEditorCore.ModificationStateChanged -= TextEditorCore_OnModificationStateChanged;
        TextEditorCore.SelectionChanged -= TextEditorCore_OnSelectionChanged;
        TextEditorCore.SizeChanged -= TextEditorCore_OnSizeChanged;
        TextEditorCore.KeyDown -= TextEditorCore_OnKeyDown;
        TextEditorCore.CopyTextToWindowsClipboardRequested -= TextEditorCore_CopyTextToWindowsClipboardRequested;
        TextEditorCore.CutSelectedTextToWindowsClipboardRequested -= TextEditorCore_CutSelectedTextToWindowsClipboardRequested;

        if (TextEditorCore.ContextFlyout is TextEditorContextFlyout contextFlyout)
        {
            contextFlyout.Dispose();
            TextEditorCore.ContextFlyout = null;
        }

        base.Loaded -= TextEditor_Loaded;
        base.Unloaded -= TextEditor_Unloaded;
        base.PreviewKeyDown -= TextEditor_PreviewKeyDown;
        base.KeyDown -= TextEditor_KeyDown;

        LanguageChanged -= PreviewLanguageChanged;
        TextEditorCore.FontZoomFactorChanged -= TextEditorCore_OnFontZoomFactorChanged;

        if (SplitPanel != null)
        {
            UnloadObject(SplitPanel);
        }

        if (FindAndReplacePlaceholder != null && FindAndReplacePlaceholder.Content is FindAndReplaceControl findAndReplaceControl)
        {
            findAndReplaceControl.Dispose();
            UnloadObject(FindAndReplacePlaceholder);
        }

        if (GoToPlaceholder != null && GoToPlaceholder.Content is GoToControl goToControl)
        {
            goToControl.Dispose();
            UnloadObject(GoToPlaceholder);
        }

        _findAllResults = null;
        _findAllContext = null;
        _findAllRunning = false;
        if (FindAllPanel != null)
        {
            FindAllList.ItemsSource = null;
            UnloadObject(FindAllPanel);
        }

        if (GridSplitter != null)
        {
            UnloadObject(GridSplitter);
        }
    }

    private static void BeginShutdown(Action action, List<Exception> failures)
    {
        try { action(); }
        catch (Exception failure) { failures.Add(failure); }
    }

    public string GetText()
    {
        return TextEditorCore.GetText();
    }

    // Capture on the owning UI thread before asynchronous persistence work.
    public DocumentMetadata GetTextEditorStateMetaData()
    {
        TextEditorCore.GetScrollViewerPosition(out var horizontalOffset, out var verticalOffset);
        TextEditorCore.GetViewportAnchor(out var documentLine, out var subLine);
        TextEditorCore.GetTextSelectionPosition(out var textSelectionStartPosition, out var textSelectionEndPosition);

        var metaData = new DocumentMetadata
        {
            FileNamePlaceholder = FileNamePlaceholder,
            UseContentBasedTitle = _useContentBasedTitle,
            ContentTitle = EditingFile == null && _useContentBasedTitle ? GetContentTitle() : null,
            LanguageOverride = LanguageOverride,
            IndentationOverride = IndentationOverride,
            LastSavedEncoding = EncodingCatalog.GetEncodingName(LastSavedSnapshot.Encoding),
            LastSavedLineEnding = LineEndingUtility.GetLineEndingName(LastSavedSnapshot.LineEnding),
            DateModifiedFileTime = LastSavedSnapshot.DateModifiedFileTime,
            SavedFileSha256 = LastSavedSnapshot.FileVersion.Sha256,
            SavedFileTargetPath = LastSavedSnapshot.FileVersion.TargetPath,
            HasEditingFile = EditingFile != null,
            RequiresSaveAs = _requiresSaveAs,
            HasUnconfirmedFileSave = HasUnconfirmedFileSave || _activeSaveTarget == SaveTargetRelation.Bound,
            IsModified = IsModified || _activeSaveTarget != SaveTargetRelation.Different ||
                _pendingFileSave?.Relation == SaveTargetRelation.Unknown,
            SelectionStartPosition = textSelectionStartPosition,
            SelectionEndPosition = textSelectionEndPosition,
            WrapWord = TextEditorCore.TextWrapping == TextWrapping.Wrap ||
                       TextEditorCore.TextWrapping == TextWrapping.WrapWholeWords,
            RightToLeftReadingOrder = TextEditorCore.RightToLeftReadingOrder,
            ScrollViewerHorizontalOffset = horizontalOffset,
            ScrollViewerVerticalOffset = verticalOffset,
            FirstVisibleDocumentLine = documentLine,
            FirstVisibleSubLine = subLine,
            FirstVisibleRowOffset = TextEditorCore.FirstVisibleRowOffset,
            FontZoomFactor = TextEditorCore.GetFontZoomFactor() / 100,
            IsContentPreviewPanelOpened = _isContentPreviewPanelOpened,
            IsInDiffPreviewMode = (Mode == TextEditorMode.DiffPreview)
        };

        if (_requestedEncoding != null)
        {
            metaData.RequestedEncoding = EncodingCatalog.GetEncodingName(_requestedEncoding);
        }

        if (RequestedLineEnding != null)
        {
            metaData.RequestedLineEnding = LineEndingUtility.GetLineEndingName(RequestedLineEnding.Value);
        }

        return metaData;
    }

    private bool _cachedPresentationHidden;

    private void TextEditor_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded?.Invoke(this, e);
        if (_disposed) return;
        // An evicted cached editor can attach through the normal Loaded path.
        _markdownPreview?.SetCachedPresentationVisible(!_cachedPresentationHidden);
        if (!_disposed && !_cachedPresentationHidden) ActivatePresentation();
    }

    internal bool SetCachedPresentationVisible(bool visible)
    {
        if (_disposed || _cachedPresentationHidden == !visible) return false;
        _cachedPresentationHidden = !visible;
        _markdownPreview?.SetCachedPresentationVisible(visible);
        if (_disposed || _cachedPresentationHidden != !visible) return false;
        if (!visible) StopCheckingFileStatus();
        else if (IsLoaded) ActivatePresentation();
        return true;
    }

    private void ActivatePresentation()
    {
        StartCheckingFileStatusPeriodically();

        // Insert "Legacy Windows Notepad" style date and time if document starts with ".LOG"
        if (_windowMoveActive) _deferredMoveLogEntry = true;
        else if (_skipMovedAttachmentLogEntry) _skipMovedAttachmentLogEntry = false;
        else TextEditorCore.TryInsertNewLogEntry();
    }

    private void TextEditor_Unloaded(object sender, RoutedEventArgs e)
    {
        _cachedPresentationHidden = false;
        StopCheckingFileStatus();
    }

    public void StartCheckingFileStatusPeriodically()
    {
        if (_disposed || _cachedPresentationHidden || EditingFile == null) return;
        StopCheckingFileStatus();
        var cancellationTokenSource = new CancellationTokenSource();
        _fileStatusCheckerCancellationTokenSource = cancellationTokenSource;
        _fileStatusCheckerCompletion = CheckFileStatusPeriodicallyAsync(_fileStatusCheckerCompletion, cancellationTokenSource);
    }

    private async Task CheckFileStatusPeriodicallyAsync(Task previous, CancellationTokenSource cancellationTokenSource)
    {
        var cancellationToken = cancellationTokenSource.Token;
        try
        {
            await previous;
            await Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(_fileStatusCheckerDelayInSec), cancellationToken);
                    LoggingService.LogInfo($"[{nameof(TextEditor)}] Checking file status for \"{EditingFile.Path}\".", consoleOnly: true);
                    await CheckAndUpdateFileStatusAsync(cancellationToken);
                    await Task.Delay(TimeSpan.FromSeconds(_fileStatusCheckerPollingRateInSec), cancellationToken);
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposed)
        {
            // A newer check or editor disposal canceled this check.
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(TextEditor)}] Failed to check status for file [{EditingFile?.Path}]: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_fileStatusCheckerCancellationTokenSource, cancellationTokenSource))
                _fileStatusCheckerCancellationTokenSource = null;
            cancellationTokenSource.Dispose();
        }
    }

    public void StopCheckingFileStatus()
    {
        if (_fileStatusCheckerCancellationTokenSource?.IsCancellationRequested == false)
        {
            _fileStatusCheckerCancellationTokenSource.Cancel();
        }
    }

    private async Task CheckAndUpdateFileStatusAsync(CancellationToken cancellationToken)
    {
        await _fileStatusSemaphoreSlim.WaitAsync(cancellationToken);
        try
        {
            StorageFile file = null;
            DocumentSnapshot savedSnapshot = null;
            await Dispatcher.CallOnUIThreadAsync(async () =>
            {
                if (_disposed || IsFileSaveActive || cancellationToken.IsCancellationRequested) return;
                if (_pendingFileSave is { WasBound: true } pending)
                    await _documentOperations.TryRunAsync(
                        async token => { await RefreshProviderRenameAsync(pending.Result, pending, token); }, cancellationToken);
                if (_disposed || IsFileSaveActive || cancellationToken.IsCancellationRequested) return;
                file = EditingFile;
                savedSnapshot = LastSavedSnapshot;
            });
            if (file == null) return;

            FileModificationState newState;
            if (!await FileStorage.FileExistsAsync(file, cancellationToken))
            {
                newState = FileModificationState.RenamedMovedOrDeleted;
            }
            else if (!savedSnapshot.FileVersion.IsVerified)
            {
                newState = FileModificationState.Unverified;
            }
            else
            {
                long fileModifiedTime = await FileStorage.GetDateModifiedAsync(file, cancellationToken);
                newState = fileModifiedTime != savedSnapshot.DateModifiedFileTime ?
                    FileModificationState.Modified : FileModificationState.Untouched;
            }

            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                // Saving, reloading, or closing can invalidate a check while
                // it waits for the storage provider.
                if (!_disposed && !IsFileSaveActive && !cancellationToken.IsCancellationRequested &&
                    ReferenceEquals(file, EditingFile) && ReferenceEquals(savedSnapshot, LastSavedSnapshot))
                {
                    if (newState != FileModificationState.RenamedMovedOrDeleted && _boundFileState == BoundFileState.Unconfirmed)
                        newState = FileModificationState.Unverified;
                    else if (newState != FileModificationState.RenamedMovedOrDeleted && HasFileConflict)
                        newState = FileModificationState.Modified;
                    FileModificationState = newState;
                }
            });
        }
        finally
        {
            _fileStatusSemaphoreSlim.Release();
        }
    }

    private KeyboardCommandHandler GetKeyboardCommandHandler()
    {
        return new KeyboardCommandHandler(
        [
            new(VirtualKeyModifiers.Menu, VirtualKey.P, () => ShowHideContentPreview()),
            new(VirtualKeyModifiers.Control, VirtualKey.F, () => ShowFindAndReplaceControl(showReplaceBar: false)),
            new(VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.F, () => ShowFindAndReplaceControl(showReplaceBar: true)),
            new(VirtualKeyModifiers.Control, VirtualKey.H, () => ShowFindAndReplaceControl(showReplaceBar: true)),
            new(VirtualKeyModifiers.Control, VirtualKey.G, () => ShowGoToControl()),
            new(VirtualKeyModifiers.None, VirtualKey.F3, async () =>
                await InitiateFindAndReplaceAsync(new FindAndReplaceEventArgs(_lastSearchContext, string.Empty, FindAndReplaceMode.FindOnly, SearchDirection.Next))),
            new(VirtualKeyModifiers.Shift, VirtualKey.F3, async () =>
                await InitiateFindAndReplaceAsync(new FindAndReplaceEventArgs(_lastSearchContext, string.Empty, FindAndReplaceMode.FindOnly, SearchDirection.Previous))),
            // Leave Escape unhandled so it still bubbles to the page's shortcuts.
            new(VirtualKeyModifiers.None, VirtualKey.Escape, () => OnEscapeKeyDown(), Handled: false),
        ]);
    }

    private void CloseSplitView(bool retainMarkdownForReopen = false)
    {
        if (retainMarkdownForReopen) StopContentPreviewForReopen();
        else StopContentPreview();
        SplitPanelColumnDefinition.Width = new GridLength(0);
        EditorColumnDefinition.Width = new GridLength(1, GridUnitType.Star);
        SplitPanelColumnDefinition.MinWidth = 0.0f;
        SplitPanel.Visibility = Visibility.Collapsed;
        GridSplitter.Visibility = Visibility.Collapsed;
        TextEditorCore.ResetFocusAndScrollToPreviousPosition();
        _isContentPreviewPanelOpened = false;
    }

    public void ShowHideContentPreview() => ToggleMarkdownPreview();

    /// <summary>
    /// Returns 1-based indexing values
    /// </summary>
    public void GetLineColumnSelection(
        out int startLine,
        out int endLine,
        out int startColumn,
        out int endColumn,
        out int selected,
        out int lineCount)
    {
        TextEditorCore.GetLineColumnSelection(
            out startLine,
            out endLine,
            out startColumn,
            out endColumn,
            out selected,
            out lineCount,
            GetLineEnding());
    }

    public double GetFontZoomFactor()
    {
        return TextEditorCore.GetFontZoomFactor();
    }

    public void SetFontZoomFactor(double fontZoomFactor)
    {
        TextEditorCore.SetFontZoomFactor(fontZoomFactor);
    }

    public bool IsEditorEnabled()
    {
        return TextEditorCore.IsEnabled;
    }

    public string GetContentForSharing()
    {
        return !TextEditorCore.HasSelection ?
            TextEditorCore.GetText() :
            TextEditorCore.GetSelectedText();
    }

    public void TypeText(string text)
    {
        if (TextEditorCore.IsEnabled)
        {
            TextEditorCore.TypeText(text);
        }
    }

    public void Focus()
    {
        if (Mode == TextEditorMode.Editing)
        {
            TextEditorCore.ResetFocusAndScrollToPreviousPosition();
        }
        else _diffGeneration?.Viewer.FocusEditor();
    }

    public FlyoutBase GetContextFlyout()
    {
        return TextEditorCore.ContextFlyout;
    }

    public void CopyTextToWindowsClipboard(TextControlCopyingToClipboardEventArgs args)
    {
        if (args != null)
        {
            args.Handled = true;
        }

        if (ApplicationPreferences.IsSmartCopyEnabled)
        {
            TextEditorCore.SmartlyTrimTextSelection();
        }

        CopyTextToWindowsClipboardInternal(true);
    }

    public void CutSelectedTextToWindowsClipboard(TextControlCuttingToClipboardEventArgs args)
    {
        if (args != null)
        {
            args.Handled = true;
        }

        if (CopyTextToWindowsClipboardInternal(false))
        {
            TextEditorCore.DeleteSelection();
        }
    }

    private bool CopyTextToWindowsClipboardInternal(bool clearLineSelection)
    {
        var selectedCurrentLine = false;
        var copied = false;
        var cursorPosition = 0;
        try
        {
            DataPackage dataPackage = new DataPackage { RequestedOperation = DataPackageOperation.Copy };

            var isTextSelected = TextEditorCore.HasSelection;
            TextEditorCore.GetTextSelectionPosition(out cursorPosition, out _);

            if (!isTextSelected)
            {
                selectedCurrentLine = true;
                TextEditorCore.SelectCurrentLine();
            }

            var text = LineEndingUtility.ApplyLineEnding(TextEditorCore.GetSelectedText(), GetLineEnding());
            dataPackage.SetText(text);

            if (!Clipboard.SetContentWithOptions(dataPackage, new ClipboardContentOptions() { IsAllowedInHistory = true, IsRoamable = true }))
            {
                return false;
            }
            Clipboard.Flush(); // This method allows the content to remain available after the application shuts down.
            copied = true;
            return true;
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(TextEditor)}] Failed to copy plain text to Windows clipboard: {ex.Message}");
            return false;
        }
        finally
        {
            // Only a successful Cut keeps the temporary line selection for deletion.
            if (selectedCurrentLine && (clearLineSelection || !copied))
                TextEditorCore.SetTextSelectionPosition(cursorPosition, cursorPosition);
        }
    }

    public bool NoChangesSinceLastSaved()
    {
        if (!_loaded) return true;

        if (_requiresSaveAs || HasUnconfirmedFileSave) return false;
        if (RequestedLineEnding != null)
        {
            return false;
        }

        if (_requestedEncoding != null)
        {
            return false;
        }

        return !IsTextModified;
    }

    private void OnEscapeKeyDown()
    {
        // Diff owns Escape while preparing or displayed. The hidden source can
        // still have a logically visible Find All panel to restore on return.
        if (_diffGeneration != null)
        {
            CancelSearch();
            CloseSideBySideDiffViewer();
            return;
        }
        CancelSearch();
        if (FindAllPanel?.Visibility == Visibility.Visible || FindAndReplacePlaceholder?.Visibility == Visibility.Visible)
        {
            HideFindAndReplaceControl();
            TextEditorCore.Focus(FocusState.Programmatic);
        }
        else if (GoToPlaceholder != null && GoToPlaceholder.Visibility == Visibility.Visible)
        {
            HideGoToControl();
            TextEditorCore.Focus(FocusState.Programmatic);
        }
        else if (_isContentPreviewPanelOpened)
        {
            CloseSplitView(retainMarkdownForReopen: true);
        }
    }

    private void TextEditorCore_OnSelectionChanged(object sender, RoutedEventArgs e)
    {
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TextEditorCore_OnFontZoomFactorChanged(object sender, double e)
    {
        FontZoomFactorChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TextEditorCore_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Window.Current.CoreWindow.GetKeyState(VirtualKey.Control);
        var alt = Window.Current.CoreWindow.GetKeyState(VirtualKey.Menu);

        if (FindAndReplacePlaceholder?.Visibility == Visibility.Visible && !ctrl.HasFlag(CoreVirtualKeyStates.Down) && !alt.HasFlag(CoreVirtualKeyStates.Down))
        {
            if (e.Key == VirtualKey.F3)
            {
                return;
            }
        }

        if (_keyboardCommandHandler.Handle(e)) e.Handled = true;
    }

    private void TextEditorCore_OnModificationStateChanged(object sender, EventArgs args)
    {
        RefreshModificationState();
    }

    private void TextEditorCore_OnTextChanging(object textEditor, EventArgs args)
    {
        if (!_loaded) return;
        RefreshModificationState();
        TextChanging?.Invoke(this, EventArgs.Empty);

        GoToPlaceholder?.Dismiss();
    }

    private void TextEditorCore_CopyTextToWindowsClipboardRequested(object sender, EventArgs e)
    {
        CopyTextToWindowsClipboard(null);
    }

    private void TextEditorCore_CutSelectedTextToWindowsClipboardRequested(object sender, EventArgs e)
    {
        CutSelectedTextToWindowsClipboard(null);
    }

    private void FindAndReplaceControl_OnToggleReplaceModeButtonClicked(object sender, bool showReplaceBar)
    {
        ShowFindAndReplaceControl(showReplaceBar);
    }

    private void TextEditorCore_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFindAndReplaceWidth(e.NewSize.Width);
    }

    private void UpdateFindAndReplaceWidth(double editorWidth)
    {
        if (FindAndReplacePlaceholder?.Content is FindAndReplaceControl control)
        {
            // Leave room for the notification's horizontal offset and the editor edge.
            control.Width = Math.Min(390, Math.Max(300, editorWidth - 44));
        }
    }

    public void ShowFindAndReplaceControl(bool showReplaceBar)
    {
        if (!TextEditorCore.IsEnabled || Mode != TextEditorMode.Editing)
        {
            return;
        }

        GoToPlaceholder?.Dismiss();

        if (FindAndReplacePlaceholder == null)
        {
            FindName("FindAndReplacePlaceholder"); // Lazy loading
        }

        var findAndReplace = (FindAndReplaceControl)FindAndReplacePlaceholder.Content;

        if (findAndReplace == null) return;

        UpdateFindAndReplaceWidth(TextEditorCore.ActualWidth);
        FindAndReplacePlaceholder.Height = findAndReplace.GetHeight(showReplaceBar);
        findAndReplace.ShowReplaceBar(showReplaceBar);

        if (FindAndReplacePlaceholder.Visibility == Visibility.Collapsed)
        {
            FindAndReplacePlaceholder.Show();
        }

        findAndReplace.Focus(TextEditorCore.GetSearchString(), FindAndReplaceMode.FindOnly);
    }

    public void HideFindAndReplaceControl()
    {
        ClearMarkdownSearch();
        CancelSearch();
        ClearFindAllResults();
        FindAndReplacePlaceholder?.Dismiss();
    }

    private async void FindAndReplaceControl_OnFindAndReplaceButtonClicked(object sender, FindAndReplaceEventArgs e)
    {
        TextEditorCore.Focus(FocusState.Programmatic);
        var search = InitiateFindAndReplaceAsync(e);
        var version = _searchRequestVersion;
        var found = await search;
        if (_disposed || version != _searchRequestVersion) return;
        if (e.FindAndReplaceMode == FindAndReplaceMode.FindAll)
        {
            // Let the flyout finish its own focus restoration, including when a
            // short literal search completes synchronously inside Click.
            await Task.Delay(10);
            if (!_disposed && version == _searchRequestVersion && IsLoaded)
            {
                if (found && _findAllResults?.Rows.Count > 0)
                {
                    FindAllList.SelectedIndex = 0;
                    FindAllList.ScrollIntoView(FindAllList.SelectedItem);
                    FindAllList.UpdateLayout();
                    // Keep the initial selection subtle. Pointer focus suppresses
                    // the focus rectangle; arrow/Tab navigation restores it.
                    if (FindAllList.ContainerFromIndex(0) is ListViewItem firstResult)
                        firstResult.Focus(FocusState.Pointer);
                }
                else if (FindAndReplacePlaceholder?.Visibility == Visibility.Visible)
                    FindAndReplaceControl.Focus(string.Empty, FindAndReplaceMode.FindOnly);
            }
            return;
        }

        // In case user hit "enter" key in search box instead of clicking on search button or hit F3
        // We should re-focus on FindAndReplaceControl to make the next search "flows"
        if (sender is not Button)
        {
            if (found)
            {
                // Wait for layout to refresh (ScrollViewer scroll to the found text) before focusing
                await Task.Delay(10);
            }
            if (!_disposed && version == _searchRequestVersion && FindAndReplacePlaceholder?.Visibility == Visibility.Visible)
                FindAndReplaceControl.Focus(string.Empty, e.FindAndReplaceMode);
        }
    }

    private void FindAndReplacePlaceholder_Closed(object sender, InAppNotificationClosedEventArgs e)
    {
        ClearMarkdownSearch();
        CancelSearch();
        ClearFindAllResults();
        // UnloadObject may have already cleared the lazy XAML field.
        ((InAppNotification)sender).Visibility = Visibility.Collapsed;
    }

    private void FindAndReplaceControl_OnDismissKeyDown(object sender, RoutedEventArgs e)
    {
        HideFindAndReplaceControl();
        TextEditorCore.Focus(FocusState.Programmatic);
    }

    public void ShowGoToControl()
    {
        if (!TextEditorCore.IsEnabled || Mode != TextEditorMode.Editing) return;

        FindAndReplacePlaceholder?.Dismiss();

        if (GoToPlaceholder == null)
            FindName("GoToPlaceholder"); // Lazy loading

        var goToControl = (GoToControl)GoToPlaceholder.Content;

        if (goToControl == null) return;

        GoToPlaceholder.Height = goToControl.GetHeight();

        if (GoToPlaceholder.Visibility == Visibility.Collapsed)
            GoToPlaceholder.Show();

        GetLineColumnSelection(out var startLine, out _, out _, out _, out _, out var lineCount);
        goToControl.SetLineData(startLine, lineCount);
        goToControl.Focus();
    }

    public void HideGoToControl()
    {
        GoToPlaceholder?.Dismiss();
    }

    private void GoToControl_OnGoToButtonClicked(object sender, GoToEventArgs e)
    {
        var found = false;

        if (int.TryParse(e.SearchLine, out var line))
        {
            found = TextEditorCore.GoTo(line);
        }

        if (!found)
        {
            GoToControl.Focus();
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("FindAndReplace_NotificationMsg_NotFound"), 1500);
        }
        else
        {
            HideGoToControl();
            TextEditorCore.Focus(FocusState.Programmatic);
        }
    }

    private void GoToPlaceholder_Closed(object sender, InAppNotificationClosedEventArgs e)
    {
        ((InAppNotification)sender).Visibility = Visibility.Collapsed;
    }

    private void GoToControl_OnDismissKeyDown(object sender, RoutedEventArgs e)
    {
        GoToPlaceholder.Dismiss();
        TextEditorCore.Focus(FocusState.Programmatic);
    }
}
