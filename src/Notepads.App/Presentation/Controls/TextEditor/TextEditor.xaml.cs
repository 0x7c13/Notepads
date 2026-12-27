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
using Windows.UI.Xaml.Media;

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
                CloseSplitView();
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
    private readonly ControlDisableState _inputDisableState;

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
        _inputDisableState = new(this, InputGate, () => _disposed);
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
        TextEditorCore.CaptureOwnerCommandAdmission = CaptureSourceCommandAdmission;
        TextEditorCore.ContextFlyout = new TextEditorContextFlyout(this, TextEditorCore);

        // Init shortcuts
        _keyboardCommandHandler = GetKeyboardCommandHandler();

        base.Loaded += TextEditor_Loaded;
        base.Unloaded += TextEditor_Unloaded;
        _isEnabledCallback = RegisterPropertyChangedCallback(Control.IsEnabledProperty, OnIsEnabledPropertyChanged);
        _inputGateIsEnabledCallback = InputGate.RegisterPropertyChangedCallback(Control.IsEnabledProperty, OnIsEnabledPropertyChanged);
        IsEnabledChanged += TextEditor_IsEnabledChanged;
        InputGate.IsEnabledChanged += PrivateInputGateChanged;
        TextEditorCore.InputEnabledChanged += CoreInputEnabledChanged;
        base.PreviewKeyDown += TextEditor_PreviewKeyDown;
        base.KeyDown += TextEditor_KeyDown;

        LanguageChanged += PreviewLanguageChanged;
        TextEditorCore.FontZoomFactorChanged += TextEditorCore_OnFontZoomFactorChanged;
        TextEditorCore.TextWrappingChanged += TextEditorCore_OnWrappingChanged;
        TextEditorCore.TextLayoutChanged += TextEditorCore_OnTextLayoutChanged;
        RefreshDocumentLanguage();
    }

    private void TextEditor_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!CanExecuteOuterCommand) return;
        KeyDown?.Invoke(this, e);
    }

    private void TextEditor_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || !CanExecuteOuterCommand) return;
        if (_markdownPreview is { } markdown &&
            TryHandleMarkdownPreviewKey(markdown, e)) return;
        if (e.Key == VirtualKey.Escape &&
            (FindAllPanel?.Visibility == Visibility.Visible || FindAndReplacePlaceholder?.IsOpen == true ||
             GoToPlaceholder?.IsOpen == true || _isContentPreviewPanelOpened || _diffGeneration != null))
        {
            e.Handled = TryHandleEscapeCommand();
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
        BeginShutdown(_inputDisableState.Retire, failures);
        BeginShutdown(TextEditorCore.RetireInputDisable, failures);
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
        if (_isEnabledCallback is long isEnabledCallback)
        {
            _isEnabledCallback = null;
            UnregisterPropertyChangedCallback(Control.IsEnabledProperty, isEnabledCallback);
        }
        if (_inputGateIsEnabledCallback is long inputGateCallback)
        {
            _inputGateIsEnabledCallback = null;
            InputGate.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, inputGateCallback);
        }
        IsEnabledChanged -= TextEditor_IsEnabledChanged;
        InputGate.IsEnabledChanged -= PrivateInputGateChanged;
        TextEditorCore.InputEnabledChanged -= CoreInputEnabledChanged;
        base.PreviewKeyDown -= TextEditor_PreviewKeyDown;
        base.KeyDown -= TextEditor_KeyDown;

        LanguageChanged -= PreviewLanguageChanged;
        TextEditorCore.FontZoomFactorChanged -= TextEditorCore_OnFontZoomFactorChanged;
        TextEditorCore.TextWrappingChanged -= TextEditorCore_OnWrappingChanged;
        TextEditorCore.TextLayoutChanged -= TextEditorCore_OnTextLayoutChanged;

        if (SplitPanel != null)
        {
            UnloadObject(SplitPanel);
        }

        if (FindAndReplacePlaceholder != null && FindAndReplacePlaceholder.Content is FindAndReplaceControl findAndReplaceControl)
        {
            FindAndReplacePlaceholder.Retire();
            findAndReplaceControl.Dispose();
            UnloadObject(FindAndReplacePlaceholder);
        }

        if (GoToPlaceholder != null && GoToPlaceholder.Content is GoToControl goToControl)
        {
            GoToPlaceholder.Retire();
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
    private long _sourcePresentationEpoch;
    private long? _isEnabledCallback;
    private long? _inputGateIsEnabledCallback;
    private bool _presentationLoadPending;
    private bool _presentationLogPending;
    private bool _presentationLogHandled;
    private bool _presentationActivated;
    private bool _presentationEverLoaded;
    private bool _fileStatusCheckingPaused;
    private bool IsOuterInputEnabled => !_disposed && IsEnabled && !_inputDisableState.IsDisabled && InputGate.IsEnabled;
    private bool IsEffectivelyEnabled => IsOuterInputEnabled && TextEditorCore.IsInputEnabled;
    // Shared logical outer admission (routed keys, Escape, Diff toggle, and
    // source/diff commands): rejects once detached after entering the visual
    // tree while preserving never-loaded standalone/pre-layout APIs.
    internal bool CanExecuteOuterCommand => IsOuterInputEnabled && !_windowMoveActive &&
        !_cachedPresentationHidden && (!_presentationEverLoaded || IsLoaded);
    // User commands require the current editing surface. Internal restoration,
    // configuration and cancellation retain their own ownership contracts.
    internal bool CanExecuteSourceCommand => CanExecuteOuterCommand && TextEditorCore.IsInputEnabled &&
        Mode == TextEditorMode.Editing;
    // Published Diff panes run independently of the hidden source's persistent
    // fence, yet still obey outer logical input, move, cache, and publication.
    internal bool CanExecuteDiffCommand => CanExecuteOuterCommand && IsDiffPresentationReady;
    internal Func<bool> CaptureSourceCommandAdmission()
    {
        var epoch = _sourcePresentationEpoch;
        var outerDisable = _inputDisableState.Generation;
        return () => CanExecuteSourceCommand && _sourcePresentationEpoch == epoch &&
            _inputDisableState.Generation == outerDisable;
    }
    // A published diff presents independent read-only panes while its hidden
    // source remains fenced. Source commands and .LOG still require core input.
    internal bool IsPresentationEnabled => IsOuterInputEnabled && IsLoaded && !_cachedPresentationHidden &&
        (Mode == TextEditorMode.Editing ? TextEditorCore.IsInputEnabled : IsDiffPresentationReady);

    private void TextEditor_Loaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        _presentationEverLoaded = true;
        _presentationLoadPending = true;
        _fileStatusCheckingPaused = false;
        _presentationLogPending = !_presentationLogHandled;
        // An evicted cached editor can attach through the normal Loaded path.
        _markdownPreview?.SetCachedPresentationVisible(!_cachedPresentationHidden);
        if (!_disposed && !_cachedPresentationHidden) ActivatePresentation(e);
        ReconcileFindOptionProjection();
    }

    private void RevokeSourcePresentation(bool leavingView = false)
    {
        _sourcePresentationEpoch++;
        // Only signal here. The search continuation owns Find All cleanup
        // and must not update XAML inside the input gate property callback.
        if (!leavingView || !TextEditorCore.KeepReplacementOnViewExit()) _searchCancellation?.Cancel();
    }

    internal bool SetCachedPresentationVisible(bool visible)
    {
        if (_disposed || _cachedPresentationHidden == !visible) return false;
        _cachedPresentationHidden = !visible;
        if (!visible) RevokeSourcePresentation(leavingView: true);
        _markdownPreview?.SetCachedPresentationVisible(visible);
        if (_disposed || _cachedPresentationHidden != !visible) return false;
        if (!visible) CancelFileStatusCheck();
        else
        {
            if (IsLoaded)
            {
                // A newly selected cached tab starts a new visible admission; a
                // pause from this tab's earlier window activation is no longer current.
                _fileStatusCheckingPaused = false;
                ActivatePresentation();
            }
            ReconcileFindOptionProjection();
        }
        return true;
    }

    internal event EventHandler InputReadinessChanged;
    private bool _inputPresentationQueued;

    private void OnIsEnabledPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_disposed) return;
        // Advance at the effective disable transition before a later re-enable
        // can admit a fresh deferred command; never run presentation work inline.
        if (sender is Control control && !control.IsEnabled) RevokeSourcePresentation();
    }

    private void TextEditor_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (_disposed) return;
        // A stale deferred false notification after re-enable must not revoke a
        // newly admitted command; keep counting only while outer IsEnabled is still false.
        if (args.NewValue is false && !IsEnabled) RevokeSourcePresentation();
        // Only a real public outer/ancestor enable starts a new modal admission.
        // Private operation releases must preserve an explicit polling pause.
        if ((bool)args.NewValue && IsEnabled) _fileStatusCheckingPaused = false;
        QueueInputPresentation();
    }

    private void PrivateInputGateChanged(object sender, DependencyPropertyChangedEventArgs args) => QueueInputPresentation();
    private void CoreInputEnabledChanged(object sender, EventArgs args) => QueueInputPresentation();

    private async void QueueInputPresentation()
    {
        if (_disposed || _inputPresentationQueued) return;
        _inputPresentationQueued = true;
        var invoked = false;
        try
        {
            await Dispatcher.TryRunAsync(CoreDispatcherPriority.Normal, () =>
            {
                invoked = true;
                _inputPresentationQueued = false;
                if (_disposed) return;
                try
                {
                    if (!IsPresentationEnabled) CancelFileStatusCheck();
                    else ActivatePresentation();
                    ReconcileFindOptionProjection();
                    InputReadinessChanged?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception error) { LoggingService.LogException(error); }
            });
            if (!invoked) _inputPresentationQueued = false;
        }
        catch (Exception error)
        {
            if (!invoked) _inputPresentationQueued = false;
            if (!_disposed) LoggingService.LogException(error);
        }
    }

    private void ReconcileFindOptionProjection()
    {
        if (CanExecuteSourceCommand && FindAndReplacePlaceholder?.IsOpen == true &&
            FindAndReplacePlaceholder.Content is FindAndReplaceControl find)
        {
            find.ReconcileOptionProjection();
        }
    }

    private void ActivatePresentation(RoutedEventArgs loadedArgs = null)
    {
        if (!IsPresentationEnabled) return;
        if (!_presentationLoadPending && !_presentationActivated) return;
        if (_presentationLoadPending)
        {
            _presentationLoadPending = false;
            _presentationActivated = true;
            Loaded?.Invoke(this, loadedArgs ?? new RoutedEventArgs());
            if (!IsPresentationEnabled) return;
        }
        ResumeFileStatusChecking();
        // Re-enabling an existing presentation only resumes polling. A .LOG
        // append (or moved-document skip) belongs to its actual Loaded admission.
        if (!_presentationLogPending || !TextEditorCore.IsInputEnabled) return;
        _presentationLogPending = false;

        // Insert "Legacy Windows Notepad" style date and time when the first line is exactly ".LOG"
        if (_windowMoveActive) _deferredMoveLogEntry = true;
        else
        {
            _presentationLogHandled = true;
            if (_skipMovedAttachmentLogEntry) _skipMovedAttachmentLogEntry = false;
            else TextEditorCore.TryInsertNewLogEntry();
        }
    }

    private void TextEditor_Unloaded(object sender, RoutedEventArgs e)
    {
        _presentationEverLoaded = true;
        RevokeSourcePresentation(leavingView: true);
        _presentationLoadPending = false;
        _presentationLogPending = false;
        _cachedPresentationHidden = false;
        CancelFileStatusCheck();
    }

    public void StartCheckingFileStatusPeriodically()
    {
        _fileStatusCheckingPaused = false;
        ResumeFileStatusChecking();
    }

    private void ResumeFileStatusChecking()
    {
        // Current-view readiness admits a visible diff independently of its
        // fenced source; it never overrides a window pause or foreground check.
        if (_fileStatusCheckingPaused || !IsPresentationEnabled || EditingFile == null ||
            Window.Current.CoreWindow.ActivationMode != CoreWindowActivationMode.ActivatedInForeground) return;
        CancelFileStatusCheck();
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
                    try { await CheckAndUpdateFileStatusAsync(cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposed) { throw; }
                    catch (ObjectDisposedException) { throw; }
                    catch (Exception error)
                    {
                        // A provider can fail one metadata observation. Keep
                        // this owner and its normal finite interval for retry.
                        LoggingService.LogError($"[{nameof(TextEditor)}] File status observation failed: {error.Message}");
                    }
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
            LoggingService.LogError($"[{nameof(TextEditor)}] File status polling stopped unexpectedly: {ex.Message}");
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
        _fileStatusCheckingPaused = true;
        CancelFileStatusCheck();
    }

    private void CancelFileStatusCheck()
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
            else if (savedSnapshot.DateModifiedFileTime < 0)
            {
                newState = FileModificationState.Unverified;
            }
            else
            {
                Task metadataObservation = null;
                BeforeFileStatusMetadataRead(file, cancellationToken, ref metadataObservation);
                if (metadataObservation != null) await metadataObservation;
                long fileModifiedTime = await FileStorage.GetDateModifiedAsync(file, cancellationToken);
                // Decoding may have replaced bytes. The timestamp still detects
                // external changes, but cannot authorize an in-place save.
                newState = fileModifiedTime != savedSnapshot.DateModifiedFileTime
                    ? FileModificationState.Modified
                    : savedSnapshot.FileVersion.IsVerified ? FileModificationState.Untouched : FileModificationState.Unverified;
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

    partial void BeforeFileStatusMetadataRead(StorageFile file, CancellationToken cancellation, ref Task observation);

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
        return TextEditorCore.IsInputEnabled;
    }

    public string GetContentForSharing()
    {
        return !TextEditorCore.HasSelection ?
            TextEditorCore.GetText() :
            TextEditorCore.GetSelectedText();
    }

    public void TypeText(string text)
    {
        if (TextEditorCore.IsInputEnabled)
        {
            TextEditorCore.TypeText(text);
        }
    }

    internal bool HasFocusedCommandPanel()
    {
        var findOpen = FindAndReplacePlaceholder?.IsOpen == true;
        var goToOpen = GoToPlaceholder?.IsOpen == true;
        var resultsVisible = FindAllPanel?.Visibility == Visibility.Visible;
        if (!findOpen && !goToOpen && !resultsVisible) return false;

        // The options flyout lives in a separate popup tree.
        if (findOpen && FindAndReplaceControl?.IsOptionsMenuOpen == true) return true;
        for (var element = FocusManager.GetFocusedElement() as DependencyObject; element != null;
            element = VisualTreeHelper.GetParent(element))
        {
            if ((findOpen && ReferenceEquals(element, FindAndReplacePlaceholder)) ||
                (goToOpen && ReferenceEquals(element, GoToPlaceholder)) ||
                (resultsVisible && ReferenceEquals(element, FindAllPanel)))
                return true;
        }
        return false;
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

        if (!CanExecuteSourceCommand || !TextEditorCore.CanSelect) return;

        CopyTextToWindowsClipboardInternal(true);
    }

    public void CutSelectedTextToWindowsClipboard(TextControlCuttingToClipboardEventArgs args)
    {
        if (args != null)
        {
            args.Handled = true;
        }

        if (!CanExecuteSourceCommand || !TextEditorCore.CanEdit) return;

        if (CopyTextToWindowsClipboardInternal(false))
        {
            TextEditorCore.DeleteSelection();
        }
    }

    private bool CopyTextToWindowsClipboardInternal(bool clearLineSelection)
    {
        if (!CanExecuteSourceCommand || !TextEditorCore.CanSelect) return false;
        try
        {
            DataPackage dataPackage = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            var isTextSelected = TextEditorCore.HasSelection;
            var text = TextEditorCore.GetClipboardText(clearLineSelection && ApplicationPreferences.IsSmartCopyEnabled,
                out var start, out var end, out var selectionChanges);
            text = LineEndingUtility.ApplyLineEnding(text, GetLineEnding());
            dataPackage.SetText(text);

            if (!Clipboard.SetContentWithOptions(dataPackage, new ClipboardContentOptions() { IsAllowedInHistory = true, IsRoamable = true }))
            {
                return false;
            }
            Clipboard.Flush(); // This method allows the content to remain available after the application shuts down.
            if (selectionChanges && (!clearLineSelection || isTextSelected))
                TextEditorCore.ApplyClipboardSelection(start, end);
            return true;
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(TextEditor)}] Failed to copy plain text to Windows clipboard: {ex.Message}");
            return false;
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

    private void OnEscapeKeyDown() => TryHandleEscapeCommand();

    private bool TryHandleEscapeCommand()
    {
        if (!CanExecuteOuterCommand) return false;
        // Diff owns Escape while preparing or displayed. The hidden source can
        // still have a logically visible Find All panel to restore on return.
        if (_diffGeneration != null)
        {
            CancelSearch();
            CloseSideBySideDiffViewer();
            return true;
        }
        if (!CanExecuteSourceCommand) return false;
        CancelSearch(dismissing: true);
        if (FindAllPanel?.Visibility == Visibility.Visible || FindAndReplacePlaceholder?.IsOpen == true)
        {
            HideFindAndReplaceControl();
            TextEditorCore.Focus(FocusState.Programmatic);
        }
        else if (GoToPlaceholder?.IsOpen == true)
        {
            HideGoToControl();
            TextEditorCore.Focus(FocusState.Programmatic);
        }
        else if (_isContentPreviewPanelOpened)
        {
            CloseSplitView(retainMarkdownForReopen: true);
        }
        return true;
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
        if (!IsLoaded || !CanExecuteSourceCommand) return;
        var ctrl = Window.Current.CoreWindow.GetKeyState(VirtualKey.Control);
        var alt = Window.Current.CoreWindow.GetKeyState(VirtualKey.Menu);

        if (FindAndReplacePlaceholder?.IsOpen == true && !ctrl.HasFlag(CoreVirtualKeyStates.Down) && !alt.HasFlag(CoreVirtualKeyStates.Down))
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
        if (_disposed || !IsLoaded || FindAndReplacePlaceholder?.IsOpen != true) return;
        ShowFindAndReplaceControl(showReplaceBar);
    }

    private void FindAndReplaceControl_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (FindAndReplacePlaceholder?.IsOpen == true) TextEditorCore_OnKeyDown(sender, e);
    }

    private void GoToControl_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (GoToPlaceholder?.IsOpen == true) TextEditorCore_OnKeyDown(sender, e);
    }

    private void TextEditorCore_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFindAndReplaceWidth(e.NewSize.Width);
        ScheduleFindPanelReflow();
    }

    private void FindAndReplacePlaceholder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // A queued placement can still use the single-row height before layout.
        // Recompute the offset once Replace All has its actual position.
        if (e.NewSize.Height > e.PreviousSize.Height &&
            FindAndReplacePlaceholder?.RenderTransform is TranslateTransform shift)
            shift.X = shift.Y = 0;
        UpdateFindPanelPlacement();
    }

    private void TextEditorCore_OnWrappingChanged(object sender, TextWrapping wrapping) => ScheduleFindPanelReflow();

    private void TextEditorCore_OnTextLayoutChanged(object sender, EventArgs e) => ScheduleFindPanelReflow();

    private void ScheduleFindPanelReflow()
    {
        if (_disposed || FindAndReplacePlaceholder?.IsOpen != true) return;
        // Reflow can move the caret horizontally during native paint,
        // after the dispatcher's low-priority queue has already drained.
        TextEditorCore.AfterFindReflow(QueueFindPanelPlacement);
        QueueFindPanelPlacement();
    }

    private bool _findPlacementQueued;

    // Coalesce rapid reflow requests and read layout outside native callbacks.
    private async void QueueFindPanelPlacement()
    {
        if (_findPlacementQueued || _disposed || FindAndReplacePlaceholder?.IsOpen != true) return;
        _findPlacementQueued = true;
        var started = false;
        try
        {
            await Dispatcher.TryRunAsync(CoreDispatcherPriority.Low, () =>
            {
                // A later zoom or wrap change can queue its own placement
                // before this operation's continuation resumes.
                started = true;
                _findPlacementQueued = false;
                UpdateFindPanelPlacement();
            });
        }
        catch (Exception error)
        {
            if (!_disposed) LoggingService.LogException(error);
        }
        finally { if (!started) _findPlacementQueued = false; }
    }

    private void UpdateFindPanelPlacement()
    {
        if (_disposed || FindAndReplacePlaceholder?.IsOpen != true || !CanExecuteSourceCommand) return;
        // Zero-width regex matches have a caret but no selection. Recheck
        // only a live result, not an ordinary caret after navigation.
        if (TextEditorCore.HasSelection || FindAndReplacePlaceholder.RenderTransform is TranslateTransform { Y: > 0 } ||
            TextEditorCore.TryGetMarkdownSearchMatch(out _))
            RevealMatchBehindFindPanel();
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
        if (!CanExecuteSourceCommand) return;

        GoToPlaceholder?.Dismiss();

        if (FindAndReplacePlaceholder == null)
        {
            FindName("FindAndReplacePlaceholder"); // Lazy loading
        }

        var findAndReplace = (FindAndReplaceControl)FindAndReplacePlaceholder.Content;

        if (findAndReplace == null) return;
        findAndReplace.OwnerCommandAdmission ??= () => CanExecuteSourceCommand && FindAndReplacePlaceholder?.IsOpen == true;

        UpdateFindAndReplaceWidth(TextEditorCore.ActualWidth);
        if (!FindAndReplacePlaceholder.IsOpen && FindAndReplacePlaceholder.RenderTransform is TranslateTransform shift)
            shift.X = shift.Y = 0;
        FindAndReplacePlaceholder.Height = findAndReplace.GetHeight(showReplaceBar);
        findAndReplace.ShowReplaceBar(showReplaceBar);

        if (!FindAndReplacePlaceholder.IsOpen)
        {
            FindAndReplacePlaceholder.Show();
        }
        else
        {
            // Reopening Find on a different selection at the same size
            // raises neither Opened nor SizeChanged.
            QueueFindPanelPlacement();
        }

        if (!FindAndReplacePlaceholder.IsOpen) return;
        findAndReplace.Focus(TextEditorCore.GetSearchString(), FindAndReplaceMode.FindOnly);
        findAndReplace.ReconcileOptionProjection();
    }

    public void HideFindAndReplaceControl()
    {
        TextEditorCore.AfterFindReflow(null);
        ClearMarkdownSearch();
        CancelSearch(dismissing: true);
        ClearFindAllResults();
        FindAndReplacePlaceholder?.Dismiss();
    }

    private async void FindAndReplaceControl_OnFindAndReplaceButtonClicked(object sender, FindAndReplaceEventArgs e) =>
        await HandleFindAndReplaceButtonAsync(sender, e);

    private async Task HandleFindAndReplaceButtonAsync(object sender, FindAndReplaceEventArgs e)
    {
        if (!CanExecuteSourceCommand || FindAndReplacePlaceholder?.IsOpen != true) return;
        var control = FindAndReplacePlaceholder.Content as FindAndReplaceControl;
        if (control == null) return;
        // Enter in either field can start a search that yields many times.
        // Keep subsequent keystrokes in that field and never take focus back
        // from a control the user chose while the search was running.
        if (sender is TextBox input)
        {
            if (input.FocusState == FocusState.Unfocused) input.Focus(FocusState.Programmatic);
            if (input is FindAndReplaceTextBox query) query.SelectQuery();
            else input.SelectAll();
        }
        else TextEditorCore.Focus(FocusState.Programmatic);
        var flyoutReturn = e.FindAndReplaceMode == FindAndReplaceMode.FindAll ? control.FindAllFocusReturnTarget : null;
        var searchFocus = e.FindAndReplaceMode == FindAndReplaceMode.FindAll ? FocusManager.GetFocusedElement() : null;
        var admitted = TextEditorCore.CaptureSearchAdmission();
        // Deferred Find All receives its own version after the replacement settles.
        long? version = null;
        ulong selection = 0;
        var search = InitiateFindAndReplaceAsync(e, current =>
        {
            version = current;
            // Activating a row returns focus to the same source view. A new
            // selection there also supersedes the initial focus transfer.
            if (e.FindAndReplaceMode == FindAndReplaceMode.FindAll) selection = TextEditorCore.SearchSelectionRevision;
        });
        bool StillCurrent() => admitted() && IsLoaded && version == _searchRequestVersion &&
            selection == TextEditorCore.SearchSelectionRevision &&
            FindAndReplacePlaceholder?.IsOpen == true && ReferenceEquals(FindAndReplacePlaceholder.Content, control) &&
            FocusManager.GetFocusedElement() is { } focused && focused is not TextBox &&
            (ReferenceEquals(searchFocus, focused) || ReferenceEquals(flyoutReturn, focused));
        var found = await search;
        Task continuationWait = null;
        BeforeFindControlContinuation(ref continuationWait);
        if (continuationWait != null) await continuationWait;
        if (e.FindAndReplaceMode == FindAndReplaceMode.FindAll && StillCurrent())
        {
            // Let the flyout finish its own focus restoration, including when a
            // short literal search completes synchronously inside Click.
            await Task.Delay(10);
            if (StillCurrent())
            {
                if (found && _findAllResults?.Rows.Count > 0)
                {
                    FindAllList.SelectedIndex = 0;
                    FindAllList.ScrollIntoView(FindAllList.SelectedItem);
                    FindAllList.UpdateLayout();
                    if (!StillCurrent()) return;
                    // Keep the initial selection subtle. Pointer focus suppresses
                    // the focus rectangle; arrow/Tab navigation restores it.
                    if (FindAllList.ContainerFromIndex(0) is ListViewItem firstResult)
                        firstResult.Focus(FocusState.Pointer);
                }
                else if (FindAndReplacePlaceholder?.IsOpen == true)
                    FindAndReplaceControl.Focus(string.Empty, FindAndReplaceMode.FindOnly);
            }
        }
    }

    partial void BeforeFindControlContinuation(ref Task wait);

    private void FindAndReplacePlaceholder_Opened(object sender, EventArgs e)
    {
        // A selection used to prefill Ctrl+F is already a visible result.
        // Wait until the animated content has its actual on-screen bounds.
        UpdateFindPanelPlacement();
    }

    private void FindAndReplacePlaceholder_Closed(object sender, InAppNotificationClosedEventArgs e)
    {
        // HideFindAndReplaceControl already retired the search synchronously.
        // The closing animation can outlive a new F3 or Replace request.
        // UnloadObject may have already cleared the lazy XAML field.
        ((InAppNotification)sender).Visibility = Visibility.Collapsed;
    }

    private void FindAndReplaceControl_OnDismissKeyDown(object sender, RoutedEventArgs e)
    {
        if (!CanExecuteSourceCommand || FindAndReplacePlaceholder?.IsOpen != true) return;
        HideFindAndReplaceControl();
        TextEditorCore.Focus(FocusState.Programmatic);
    }

    public void ShowGoToControl()
    {
        if (!CanExecuteSourceCommand || ReplacementBusy()) return;

        HideFindAndReplaceControl();

        if (GoToPlaceholder == null)
            FindName("GoToPlaceholder"); // Lazy loading

        var goToControl = (GoToControl)GoToPlaceholder.Content;

        if (goToControl == null) return;
        goToControl.OwnerCommandAdmission ??= () => CanExecuteSourceCommand && GoToPlaceholder?.IsOpen == true;

        GoToPlaceholder.Height = goToControl.GetHeight();

        if (!GoToPlaceholder.IsOpen)
            GoToPlaceholder.Show();

        if (!GoToPlaceholder.IsOpen) return;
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
        if (!CanExecuteSourceCommand || !TextEditorCore.CanSelect || GoToPlaceholder?.IsOpen != true) return;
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
        if (!CanExecuteSourceCommand || GoToPlaceholder?.IsOpen != true) return;
        HideGoToControl();
        TextEditorCore.Focus(FocusState.Programmatic);
    }
}
