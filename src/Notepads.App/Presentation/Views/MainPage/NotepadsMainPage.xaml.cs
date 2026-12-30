// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Validation;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.Print;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Input;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Views.Settings;
using Notepads.Presentation.Workspace;
using Notepads.Presentation.Workspace.Activation;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.Resources;
using Windows.Graphics.Printing;
using Windows.Storage;
using Windows.System;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Navigation;

namespace Notepads.Presentation.Views.MainPage;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Window.Closed owns asynchronous shutdown: drain sessions, dispose the core, then release writer ownership; synchronous IDisposable cannot express that protocol.")]
public sealed partial class NotepadsMainPage : Page
{
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForCurrentView();

    private bool _loaded = false;
    private bool _startupStarted;
    private bool _isAppClosing;
    private volatile bool _viewClosed;
    private volatile bool _viewEventsBound;
    private bool _lifecycleEventsBound;
    private Guid? _tabFocusId;
    private WindowContext _context;
    private SettingsContext _settingsContext;
    private Window _window;
    private bool _recoveryFolderDialogOpen;
    private SessionRecoveryOutcome? _lastNotifiedRecoveryOutcome;
    private int _lastNotifiedUnrecoveredCount;

    private NotepadsCore _notepadsCore;

    private NotepadsCore NotepadsCore
    {
        get
        {
            if (_notepadsCore != null) return _notepadsCore;

            _notepadsCore = new NotepadsCore(Sets, Dispatcher, _context,
                editor => SaveAsync(editor, saveAs: true), RenameFileAsync, () => SessionController);
            _notepadsCore.StorageItemsDropped += OnStorageItemsDropped;
            _notepadsCore.TextEditorLoaded += OnTextEditorLoaded;
            _notepadsCore.TabClosed += OnTabClosed;
            _notepadsCore.TabSelected += OnSelectedTabChanged;
            _notepadsCore.TabStateChanged += OnSelectedTabChanged;
            _notepadsCore.EditorAttached += OnSelectedTabChanged;
            _notepadsCore.TextEditorKeyDown += OnTextEditorKeyDown;
            _notepadsCore.TabClosing += OnTabClosing;
            _notepadsCore.TabsClosing += async (_, tabs) => await RequestTabsCloseAsync(tabs);
            _notepadsCore.TextEditorSaved += OnTextEditorSaved;
            _notepadsCore.TextEditorMovedToAnotherAppInstance += OnTextEditorMovedToAnotherAppInstance;
            _notepadsCore.TextEditorRenamed += (sender, editor) => { if (NotepadsCore.GetSelectedReadyEditor() == editor) SetupStatusBar(editor); };
            _notepadsCore.TextEditorSelectionChanged += (sender, editor) => { if (NotepadsCore.GetSelectedReadyEditor() == editor) UpdateLineColumnIndicator(editor); };
            _notepadsCore.TextEditorFontZoomFactorChanged += (sender, editor) => { if (NotepadsCore.GetSelectedReadyEditor() == editor) UpdateFontZoomIndicator(editor); };
            _notepadsCore.TextEditorLanguageChanged += (sender, editor) => { if (ReferenceEquals(NotepadsCore.GetSelectedReadyEditor(), editor)) UpdateLanguageIndicator(editor); };
            _notepadsCore.TextEditorIndentationChanged += (sender, editor) => { if (ReferenceEquals(NotepadsCore.GetSelectedReadyEditor(), editor)) UpdateIndentationIndicator(editor); };
            _notepadsCore.TextEditorEncodingChanged += (sender, editor) => { if (NotepadsCore.GetSelectedReadyEditor() == editor) UpdateEncodingIndicator(editor.GetEncoding()); };
            _notepadsCore.TextEditorLineEndingChanged += (sender, editor) => { if (NotepadsCore.GetSelectedReadyEditor() == editor) { UpdateLineEndingIndicator(editor.GetLineEnding()); UpdateLineColumnIndicator(editor); } };
            _notepadsCore.TextEditorEditorModificationStateChanged += (sender, editor) => { if (NotepadsCore.GetSelectedReadyEditor() == editor) SetupStatusBar(editor); };
            _notepadsCore.TextEditorFileModificationStateChanged += (sender, editor) => { if (NotepadsCore.GetSelectedReadyEditor() == editor) OnTextEditorFileModificationStateChanged(editor); };

            return _notepadsCore;
        }
    }

    private KeyboardCommandHandler _keyboardCommandHandler;

    private ISessionController _sessionManager;

    private ISessionController SessionController
    {
        get
        {
            if (_viewClosed) throw new ObjectDisposedException(nameof(NotepadsMainPage));
            if (_sessionManager != null) return _sessionManager;
            _sessionManager = new SessionController(NotepadsCore, _context.Sessions, _context.Dispatcher, _context.RegisterSession);
            _sessionManager.RecoveryStateChanged += OnRecoveryStateChanged;
            _sessionManager.RestorationBackupFailed += OnRestorationBackupFailed;
            return _sessionManager;
        }
    }

    private string _defaultNewFileName;

    public NotepadsMainPage()
    {
        InitializeComponent();
    }

    internal void Initialize(WindowContext context)
    {
        if (_context != null)
        {
            if (!ReferenceEquals(_context, context)) throw new InvalidOperationException("A workspace cannot change its window context.");
            return;
        }
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _settingsContext = new SettingsContext(context);
        _window = Window.Current;
        _window.Closed += OnWindowClosed;

        _defaultNewFileName = _resourceLoader.GetString("TextEditor_DefaultNewFileName");

        // Set custom title bar dragging area
        Window.Current.SetTitleBar(AppTitleBar);

        InitializeNotificationCenter();
        InitializeThemeSettings();
        InitializeStatusBar();
        InitializeControls();
        InitializeMainMenu();
        InitializeKeyboardShortcuts();
        // Activation can open another file before Sets_Loaded begins restoration.
        if (ApplicationPreferences.IsSessionSnapshotEnabled && _context.WindowMove == null) SessionController.RequestRestoration();
        Loaded += MainPage_Loaded;
        Unloaded += MainPage_Unloaded;

        // Session backup and restore toggle
        ApplicationPreferences.OnSessionBackupAndRestoreOptionChanged += OnSessionBackupAndRestoreOptionChanged;

        Windows.UI.Core.Preview.SystemNavigationManagerPreview.GetForCurrentView().CloseRequested += MainPage_CloseRequested;
        // Startup may wait on recovery or external-file dialogs. Window
        // lifecycle changes must already be observed during those awaits.
        BindApplicationLifecycleEvents();
    }

    private void MainPage_Loaded(object sender, RoutedEventArgs e) => BindViewEvents();

    private void MainPage_Unloaded(object sender, RoutedEventArgs e) => UnbindViewEvents();

    private void BindApplicationLifecycleEvents()
    {
        if (_lifecycleEventsBound || _viewClosed) return;
        _lifecycleEventsBound = true;
        Application.Current.EnteredBackground += App_EnteredBackground;
        _window.CoreWindow.Activated += CoreWindow_Activated;
    }

    private void UnbindApplicationLifecycleEvents()
    {
        if (!_lifecycleEventsBound) return;
        _lifecycleEventsBound = false;
        Application.Current.EnteredBackground -= App_EnteredBackground;
        _window.CoreWindow.Activated -= CoreWindow_Activated;
    }

    private void BindViewEvents()
    {
        if (_context == null || _viewClosed || _viewEventsBound) return;
        _viewEventsBound = true;
        InitializeThemeSettings();
        InitializeStatusBar();
        ThemeSettingsService.OnBackgroundChanged += ThemeSettingsService_OnBackgroundChanged;
        ThemeSettingsService.OnThemeChanged += ThemeSettingsService_OnThemeChanged;
        ThemeSettingsService.OnAccentColorChanged += ThemeSettingsService_OnAccentColorChanged;
        ApplicationPreferences.OnStatusBarVisibilityChanged += OnStatusBarVisibilityChanged;
        DataTransferManager.GetForCurrentView().DataRequested += MainPage_DataRequested;
        _window.SizeChanged += WindowSizeChanged;
        _window.VisibilityChanged += WindowVisibilityChangedEventHandler;
        PreviewKeyDown += OnMainPagePreviewKeyDown;
        GettingFocus += OnMainPageGettingFocus;
        if (PrintManager.IsSupported()) PrintArgs.RegisterForPrinting(this);
    }

    private void UnbindViewEvents()
    {
        if (!_viewEventsBound) return;
        _viewEventsBound = false;
        ThemeSettingsService.OnBackgroundChanged -= ThemeSettingsService_OnBackgroundChanged;
        ThemeSettingsService.OnThemeChanged -= ThemeSettingsService_OnThemeChanged;
        ThemeSettingsService.OnAccentColorChanged -= ThemeSettingsService_OnAccentColorChanged;
        ApplicationPreferences.OnStatusBarVisibilityChanged -= OnStatusBarVisibilityChanged;
        DataTransferManager.GetForCurrentView().DataRequested -= MainPage_DataRequested;
        _window.SizeChanged -= WindowSizeChanged;
        _window.VisibilityChanged -= WindowVisibilityChangedEventHandler;
        PreviewKeyDown -= OnMainPagePreviewKeyDown;
        GettingFocus -= OnMainPageGettingFocus;
        PrintArgs.UnregisterForPrinting(this);
    }

    private void InitializeControls()
    {
        AutomationProperties.SetName(MainMenuButton, _resourceLoader.GetString("MainMenu_AutomationName"));
        AutomationProperties.SetName(NewSetButton, MenuCreateNewButton.Text);
        AutomationProperties.SetName(ExitCompactOverlayButton, _resourceLoader.GetString("App_ExitCompactOverlayMode_Text"));
        Sets.ScrollBackButtonAutomationName = _resourceLoader.GetString("Tabs_ScrollBack_AutomationName");
        Sets.ScrollForwardButtonAutomationName = _resourceLoader.GetString("Tabs_ScrollForward_AutomationName");
        ToolTipService.SetToolTip(ExitCompactOverlayButton, _resourceLoader.GetString("App_ExitCompactOverlayMode_Text"));
        RootSplitView.PaneOpening += delegate { SettingsFrame.Navigate(typeof(SettingsPage), _settingsContext, new SuppressNavigationTransitionInfo()); };
        RootSplitView.PaneClosed += delegate { RestoreEditorFocus(); };
        NewSetButton.Click += async (sender, args) => await CreateNewTextEditorAsync();
    }

    private void InitializeKeyboardShortcuts()
    {
        _keyboardCommandHandler = new KeyboardCommandHandler(
        [
            new(VirtualKeyModifiers.Control, VirtualKey.W, () => NotepadsCore.CloseTab(NotepadsCore.GetSelectedTab())),
            new(VirtualKeyModifiers.Control, VirtualKey.Tab, () => NotepadsCore.SwitchTo(true)),
            new(VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.Tab, () => NotepadsCore.SwitchTo(false)),
            new(VirtualKeyModifiers.Control, VirtualKey.N, async () => await CreateNewTextEditorAsync()),
            new(VirtualKeyModifiers.Control, VirtualKey.T, async () => await CreateNewTextEditorAsync()),
            new(VirtualKeyModifiers.Control, VirtualKey.O, async () => await OpenNewFilesAsync()),
            new(VirtualKeyModifiers.Control, VirtualKey.S, async () => await SaveAsync(NotepadsCore.GetSelectedReadyEditor(), saveAs: false, ignoreUnmodifiedDocument: true)),
            new(VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.S, async () => await SaveAsync(NotepadsCore.GetSelectedReadyEditor(), saveAs: true)),
            new(VirtualKeyModifiers.Control, VirtualKey.P, async () => await PrintAsync(NotepadsCore.GetSelectedReadyEditor())),
            new(VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.P, async () => await PrintAllAsync(NotepadsCore.GetTabs())),
            new(VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.R, () => ReloadFileFromDiskAsync(this, new RoutedEventArgs())),
            new(VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.N, async () => await OpenNewAppInstanceAsync()),
            new(VirtualKeyModifiers.Control, VirtualKey.Number1, () => NotepadsCore.SwitchTo(0)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number2, () => NotepadsCore.SwitchTo(1)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number3, () => NotepadsCore.SwitchTo(2)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number4, () => NotepadsCore.SwitchTo(3)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number5, () => NotepadsCore.SwitchTo(4)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number6, () => NotepadsCore.SwitchTo(5)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number7, () => NotepadsCore.SwitchTo(6)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number8, () => NotepadsCore.SwitchTo(7)),
            new(VirtualKeyModifiers.Control, VirtualKey.Number9, () => NotepadsCore.SwitchTo(8)),
            new(VirtualKeyModifiers.None, VirtualKey.F11, () => EnterExitFullScreenMode()),
            new(VirtualKeyModifiers.None, VirtualKey.F12, () => EnterExitCompactOverlayMode()),
            new(VirtualKeyModifiers.None, VirtualKey.Escape, () => { if (RootSplitView.IsPaneOpen) RootSplitView.IsPaneOpen = false; }),
            new(VirtualKeyModifiers.None, VirtualKey.F1, () => { if (_context.IsPrimaryInstance) RootSplitView.IsPaneOpen = !RootSplitView.IsPaneOpen; }),
            new(VirtualKeyModifiers.None, VirtualKey.F2, async () => await RenameFileAsync(NotepadsCore.GetSelectedReadyEditor())),
            // Ctrl+Alt letter chords also generate AltGr text (for example Polish Ł).
            new(VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, VirtualKey.F12, async () => { await OpenFileAsync(LoggingService.GetLogFile()); }),
        ]);
    }

    private static async Task OpenNewAppInstanceAsync()
    {
        if (!await NotepadsProtocolService.LaunchProtocolAsync(NotepadsOperationProtocol.OpenNewInstance))
        {
            AnalyticsService.TrackEvent("FailedToOpenNewAppInstance");
        }
    }

    #region Application Life Cycle & Window management

    private async void OnWindowClosed(object sender, Windows.UI.Core.CoreWindowEventArgs args) => await DisposeWindowAsync();

    private Task _windowDisposal;
    private sealed record FailedWorkspaceRetirement(ISessionController Sessions, INotepadsCore Core, WindowContext Context, Exception Failure);
    // Writers already have process roots in SessionScopeLease.Writers. Keep the
    // remaining reader/native dependency graph rooted after an unproved drain,
    // even though its disposed participant leaves the live suspension registry.
    private static readonly ConcurrentBag<FailedWorkspaceRetirement> FailedWorkspaceRetirements = new();

    private Task DisposeWindowAsync()
    {
        if (_windowDisposal != null) return _windowDisposal;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _windowDisposal = completion.Task; // Publish before shutdown can reenter Window.Closed.
        _ = CompleteWindowDisposalAsync(completion);
        return _windowDisposal;
    }

    private async Task CompleteWindowDisposalAsync(TaskCompletionSource completion)
    {
        try { await DisposeWindowCoreAsync(); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private async Task DisposeWindowCoreAsync()
    {
        _viewClosed = true;
        SetPreviewButtonEditor(null);
        _isAppClosing = true;
        NotificationCenter.Instance.ClearNotificationDelegate(this);
        try { StatusNotification?.Retire(); }
        catch (Exception error) { LoggingService.LogException(error); }
        _activationReady.TrySetResult(false);
        _activationLifetime.Cancel();
        ApplicationPreferences.OnSessionBackupAndRestoreOptionChanged -= OnSessionBackupAndRestoreOptionChanged;
        UnbindViewEvents();
        Loaded -= MainPage_Loaded;
        Unloaded -= MainPage_Unloaded;
        UnbindApplicationLifecycleEvents();
        Windows.UI.Core.Preview.SystemNavigationManagerPreview.GetForCurrentView().CloseRequested -= MainPage_CloseRequested;
        _window.Closed -= OnWindowClosed;
        var sessions = _sessionManager;
        if (sessions != null)
        {
            sessions.RecoveryStateChanged -= OnRecoveryStateChanged;
            sessions.RestorationBackupFailed -= OnRestorationBackupFailed;
            sessions.Dispose();
        }
        try
        {
            if (sessions != null) await sessions.DrainAsync();
            if (_notepadsCore != null) await _notepadsCore.DisposeAsync();
            if (_context.WindowMove != null) await RetireWindowMoveRequestAsync(_context.WindowMove);
            await _activationTail;
            // Keep OS writer ownership until native journals, drops and
            // captured transfers have all completed their shutdown.
            await _context.Sessions.DisposeAsync();
            _context.ReleaseInstanceOwnership();
        }
        catch (Exception ex)
        {
            FailedWorkspaceRetirements.Add(new(sessions, _notepadsCore, _context, ex));
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to drain closed workspace: {ex}");
        }
        finally
        {
            _sessionManager = null;
            _notepadsCore?.Dispose();
            _activationLifetime.Dispose();
        }
    }

    // Handles external links or cmd args activation before Sets loaded
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        var navigation = e.Parameter as WorkspaceNavigation ?? throw new ArgumentException("Workspace navigation requires a window context.");
        Initialize(navigation.Context);
        switch (navigation.Activation)
        {
            case Notepads.Features.Sessions.Contracts.TransferToken move:
                _ = ActivateWindowMoveAsync(move);
                break;
            case null:
                return;
            case FileActivatedEventArgs fileActivatedEventArgs:
                // Do not await: App must activate the window before Sets can load.
                _ = ActivateFilesAsync(fileActivatedEventArgs.Files);
                break;
            case CommandLineActivatedEventArgs commandLineActivatedEventArgs:
                _ = ActivateCommandAsync(commandLineActivatedEventArgs.Operation.CurrentDirectoryPath,
                    commandLineActivatedEventArgs.Operation.Arguments);
                break;
        }
    }

    private async void Sets_Loaded(object sender, RoutedEventArgs e)
    {
        if (_context == null || _viewClosed || _startupStarted) return;
        _startupStarted = true;
        try { await InitializeWorkspaceAsync(); }
        catch (OperationCanceledException) when (_viewClosed) { }
        finally { _activationReady.TrySetResult(false); }
    }

    private async Task InitializeWorkspaceAsync()
    {
        if (!await CanContinueAfterCloseAsync()) return;

        if (!_loaded && ApplicationPreferences.IsSessionSnapshotEnabled && _context.WindowMove == null)
        {
            try
            {
                // Queue discovery before the first yield so a simultaneous close
                // captures the admitted recovery roster. Discovery binds authority.
                // Activation binds before Loaded and can already own a pending
                // setting or fault fence. Discovery must preserve that authority.
                if (!SnapshotSettingOwnsBackup) SessionController.IsBackupEnabled = true;
                await SessionController.LoadLastSessionAsync();
                if (!await CanContinueAfterCloseAsync()) return;
                ShowRecoveryOutcome();
            }
            catch (SessionDataCorruptedException ex)
            {
                if (_viewClosed) return;
                LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to load last session: {ex}");

                AnalyticsService.TrackEvent("SessionManager_FailedToLoadLastSession_SessionDataCorruptedException");
                if (!await CanContinueAfterCloseAsync()) return;
                NotificationCenter.Instance.PostNotification(
                    _resourceLoader.GetString("SessionBackup_NotificationMsg_RecoveryBlocked"), 7000);
                await OfferRecoveryFolderAsync(recoveryBlocked: false);
            }
            catch (Exception ex) // Catch all other exceptions
            {
                if (_viewClosed) return;
                LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to load last session: {ex}");
                AnalyticsService.TrackEvent("SessionManager_FailedToLoadLastSession_UnhandledException");
                if (!await CanContinueAfterCloseAsync()) return;
                NotificationCenter.Instance.PostNotification(
                    _resourceLoader.GetString("SessionBackup_NotificationMsg_RecoveryIncomplete"), 7000);
            }
        }
        else
        {
            try { await SessionController.InitializeAuthorityAsync(); }
            catch (Exception ex)
            {
                if (_viewClosed) return;
                LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Recovery authority is unavailable: {ex}");
                if (!await CanContinueAfterCloseAsync()) return;
                NotificationCenter.Instance.PostNotification(
                    _resourceLoader.GetString("SessionBackup_NotificationMsg_RecoveryBlocked"), 7000);
            }
        }

        if (!await CanContinueAfterCloseAsync()) return;
        // Convergence or a fault retry owns backup authority across startup's
        // awaits. A plain startup peek may initialize only an unowned setting.
        if (!SnapshotSettingOwnsBackup)
        {
            var snapshotEnabled = false;
            if (!ApplicationPreferences.IsSessionSnapshotEnabled || TryPeekSessionSnapshotEnabled(out snapshotEnabled))
                SessionController.IsBackupEnabled = snapshotEnabled;
        }
        ReconcileSessionBackupTimer();

        _activationReady.TrySetResult(true);
        await _activationTail;

        if (_windowMoveReceiverRetired)
        {
            await DisposeWindowAsync();
            ExitApplication();
            return;
        }
        if (!await CanContinueAfterCloseAsync()) return;
        if (!_loaded)
        {
            if (NotepadsCore.GetTabCount() == 0)
            {
                await CreateNewTextEditorAsync(onlyIfEmpty: true);
                if (!await CanContinueAfterCloseAsync()) return;
            }
            _loaded = true;
        }
        // A receiver whose consolidation was refused becomes a normal window
        // only after startup successfully installs its editable fallback tab.
        if (_context.WindowMove != null && !_context.IsRoutingReady && NotepadsCore.GetSelectedReadyEditor() != null)
            CompleteWindowMoveRouting();

        // Not awaited: collects what crashes, terminal saves and snapshot-off sessions left behind.
        _ = SessionController.RunStartupMaintenanceAsync();
        _ = CleanupInactiveWindowMovesAsync();

        ReconcileSessionBackupTimer();
    }

    private static async Task<bool> ConsolidateWindowAsync()
    {
        var handled = false;
        BeforeWindowConsolidation(ref handled);
        return handled || await ApplicationView.GetForCurrentView().TryConsolidateAsync();
    }

    static partial void BeforeWindowConsolidation(ref bool handled);

    private static void ExitApplication()
    {
        var handled = false;
        BeforeApplicationExit(ref handled);
        if (!handled) Application.Current.Exit();
    }

    // The isolated host can observe process exit after the real workspace drain.
    static partial void BeforeApplicationExit(ref bool handled);

    private async void App_EnteredBackground(object sender, Windows.ApplicationModel.EnteredBackgroundEventArgs e)
    {
        var deferral = e.GetDeferral();
        try { await SaveSessionOnEnteredBackgroundAsync(); }
        finally { deferral.Complete(); }
    }

    private async Task SaveSessionOnEnteredBackgroundAsync()
    {
        var failuresAtEntry = _sessionBackupFailureNotificationCount;
        var settingGeneration = _snapshotSettingRequest.Generation;
        try
        {
            if (_viewClosed || _isAppClosing || _isLastTabCloseInProgress) return;
            // A window hidden without being activated still holds the setting it last read.
            if (!TryRefreshSessionSnapshotSetting(out var changed)) return;
            if (changed || _snapshotSettingRetryPending)
            {
                // Turned off elsewhere: clear as activation would, before the app can suspend.
                await ApplySessionSnapshotSettingAsync(SnapshotSettingNotificationPolicy.Automatic);
            }
            // A deferred intent is waiting for the user's modal decision. Do
            // not retain an OS background deferral while waiting for that dialog.
            if (_snapshotSettingDeferred) return;
            if (_snapshotSettingRunning) await _snapshotSettingTask;
            if (_viewClosed || _isAppClosing || _isLastTabCloseInProgress) return;
            settingGeneration = _snapshotSettingRequest.Generation;
            if (ApplicationPreferences.IsSessionSnapshotEnabled && SessionController.IsBackupEnabled &&
                !await SessionController.SaveSessionAsync())
            {
                if (CanReportBackgroundBackupFailure(settingGeneration) &&
                    failuresAtEntry == _sessionBackupFailureNotificationCount) ShowSessionBackupFailureNotification();
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to back up session in the background: {ex.Message}");
            if (CanReportBackgroundBackupFailure(settingGeneration) &&
                failuresAtEntry == _sessionBackupFailureNotificationCount) ShowSessionBackupFailureNotification();
        }
    }

    private bool CanReportBackgroundBackupFailure(long settingGeneration) =>
        !_viewClosed && !_isAppClosing && !_isLastTabCloseInProgress &&
        settingGeneration == _snapshotSettingRequest.Generation &&
        ApplicationPreferences.IsSessionSnapshotEnabled && _sessionManager?.IsBackupEnabled == true;

    private void CoreWindow_Activated(Windows.UI.Core.CoreWindow sender, Windows.UI.Core.WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == Windows.UI.Core.CoreWindowActivationState.Deactivated)
        {
            LoggingService.LogInfo($"[{nameof(NotepadsMainPage)}] CoreWindow Deactivated.", consoleOnly: true);
            NotepadsCore.GetSelectedReadyEditor()?.StopCheckingFileStatus();
            UpdateSessionBackupForActivation(active: false);
        }
        else if (args.WindowActivationState == Windows.UI.Core.CoreWindowActivationState.PointerActivated ||
                 args.WindowActivationState == Windows.UI.Core.CoreWindowActivationState.CodeActivated)
        {
            LoggingService.LogInfo($"[{nameof(NotepadsMainPage)}] CoreWindow Activated.", consoleOnly: true);
            // Publish on the activation thread: queued background writes can
            // finish out of order after the user has already switched windows.
            if (_context.IsRoutingReady)
                ApplicationSettingsStore.Write(SettingsKey.ActiveInstanceIdStr, _context.InstanceId.ToString());
            ApplicationPreferences.RefreshReadingAids();
            ApplicationPreferences.RefreshMarkdownFrontMatterStyle();
            NotepadsCore.GetSelectedReadyEditor()?.StartCheckingFileStatusPeriodically();
            UpdateSessionBackupForActivation(active: true);
        }
    }

    private void WindowVisibilityChangedEventHandler(System.Object sender, Windows.UI.Core.VisibilityChangedEventArgs e)
    {
        LoggingService.LogInfo($"[{nameof(NotepadsMainPage)}] Window Visibility Changed, Visible = {e.Visible}.", consoleOnly: true);
        // Perform operations that should take place when the application becomes visible rather than
        // when it is prelaunched, such as building a what's new feed
    }

    // Content sharing
    private void MainPage_DataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        var textEditor = NotepadsCore.GetSelectedReadyEditor();
        if (textEditor == null) return;

        if (NotepadsCore.TryGetSharingContent(textEditor, out var title, out var content))
        {
            args.Request.Data.Properties.Title = title;
            args.Request.Data.SetText(content);
        }
        else
        {
            args.Request.FailWithDisplayText(_resourceLoader.GetString("ContentSharing_FailureDisplayText"));
        }
    }

    private long _sessionBackupFailureNotificationCount;

    // Only a vetoed user action offers the recovery folder; automatic saves would repeat it on every failure.
    private void ShowSessionBackupFailureNotification(bool offerRecoveryFolder = false)
    {
        ++_sessionBackupFailureNotificationCount;
        if (_sessionManager?.IsRecoveryBlocked != true)
        {
            PostSaveFailure(_resourceLoader.GetString("SessionBackup_NotificationMsg_SaveFailed"));
        }
        else if (!offerRecoveryFolder || _recoveryFolderDialogOpen)
        {
            PostSaveFailure(_resourceLoader.GetString("SessionBackup_NotificationMsg_SaveBlocked"), 7000);
        }
        else
        {
            _ = OfferRecoveryFolderAsync();
        }
    }

    private async Task OfferRecoveryFolderAsync(bool recoveryBlocked = true, bool awaitPreviousDialog = true)
    {
        // Startup and close/reset failures share one modal owner, including
        // while startup is awaiting the user's recovery decision.
        if (_viewClosed || _recoveryFolderDialogOpen) return;
        _recoveryFolderDialogOpen = true;
        try
        {
            await DialogManager.OpenDialogAsync(new SessionCorruptionErrorDialog(
                () => _ = OpenRecoveryFolderAsync(), recoveryBlocked), awaitPreviousDialog, _activationLifetime.Token);
        }
        catch (OperationCanceledException) when (_activationLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to offer the recovery folder: {error.Message}");
        }
        finally { _recoveryFolderDialogOpen = false; }
    }

    private async Task OpenRecoveryFolderAsync()
    {
        if (_viewClosed || _activationLifetime.IsCancellationRequested) return;
        try { await SessionController.OpenSessionBackupFolderAsync(); }
        catch (OperationCanceledException) when (_activationLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to open the recovery folder: {error.Message}");
        }
    }

    private void OnRecoveryStateChanged(object sender, EventArgs e)
    {
        if (!_viewClosed && ReferenceEquals(sender, _sessionManager)) ShowRecoveryOutcome();
    }

    private void OnRestorationBackupFailed(object sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _sessionManager) && CanReportBackgroundBackupFailure(_snapshotSettingRequest.Generation))
            ShowSessionBackupFailureNotification();
    }

    private void ShowRecoveryOutcome()
    {
        var outcome = SessionController.RecoveryOutcome;
        var unrecoveredCount = SessionController.UnrecoveredEditorCount;
        var key = outcome switch
        {
            SessionRecoveryOutcome.MirrorRepaired => "SessionBackup_NotificationMsg_MirrorRepaired",
            SessionRecoveryOutcome.OlderCheckpoint => "SessionBackup_NotificationMsg_OlderCheckpoint",
            SessionRecoveryOutcome.Rescue => "SessionBackup_NotificationMsg_Rescue",
            SessionRecoveryOutcome.Blocked => "SessionBackup_NotificationMsg_RecoveryBlocked",
            SessionRecoveryOutcome.Partial => "SessionBackup_NotificationMsg_RecoveryIncomplete",
            _ => unrecoveredCount > 0 ? "SessionBackup_NotificationMsg_RecoveryIncomplete" : null
        };
        // The selected row may report before startup returns. Show that state
        // once, then notify when background recovery changes the outcome/count.
        if (key == null || (_lastNotifiedRecoveryOutcome == outcome && _lastNotifiedUnrecoveredCount == unrecoveredCount)) return;
        _lastNotifiedRecoveryOutcome = outcome;
        _lastNotifiedUnrecoveredCount = unrecoveredCount;
        PostSaveFailure(_resourceLoader.GetString(key), 7000);
    }

    private void HideAllOpenFlyouts()
    {
        // Hide TextEditor ContextFlyout if it is showing
        // Why we need to do this? Take a look here: https://github.com/microsoft/microsoft-ui-xaml/issues/2461
        var editorFlyout = NotepadsCore.GetSelectedReadyEditor()?.GetContextFlyout();
        if (editorFlyout != null && editorFlyout.IsOpen)
        {
            editorFlyout.Hide();
        }
    }

    private async void OnSessionBackupAndRestoreOptionChanged(object sender, bool _)
    {
        try { await ApplySessionSnapshotSettingAsync(SnapshotSettingNotificationPolicy.UserAction); }
        catch (Exception error)
        {
            // Scheduling can fail independently of the convergence worker when
            // a setting event arrives as its dispatcher retires.
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Could not dispatch session snapshot setting: {error}");
        }
    }

    #endregion

    #region NotepadsCore Events

    private void OnSelectedTabChanged(object sender, WorkspaceTab tab)
    {
        if (tab != NotepadsCore.GetSelectedTab()) return;
        SetupSelectedTabStatus();
        UpdateMainMenuCommands();
    }

    private void OnMainPageGettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        // Only the latest traversal matters. Disabling the source can also move
        // focus, so ignore navigation from a control that is no longer enabled.
        _tabFocusId = args.Direction is FocusNavigationDirection.Next or FocusNavigationDirection.Previous &&
            args.OldFocusedElement is Control { IsEnabled: true } ? args.CorrelationId : null;
    }

    private void RestoreEditorFocus(ITextEditor expectedEditor = null, int? previewVersion = null, Guid? tabFocusId = null)
    {
        if (!IsEnabled || _isAppClosing || _viewClosed || RootSplitView.IsPaneOpen) return;
        var editor = NotepadsCore.GetSelectedReadyEditor();
        if (expectedEditor != null && editor != expectedEditor) return;
        if (expectedEditor != null && _tabFocusId.HasValue && _tabFocusId != tabFocusId &&
            FocusManager.GetFocusedElement(XamlRoot) is Control) return;
        // A late load or pane close must not steal focus from another active editor surface.
        if (editor is TextEditor textEditor &&
            (textEditor.HasFocusedCommandPanel() || textEditor.ShouldKeepPreviewFocus(previewVersion, expectedEditor != null))) return;
        NotepadsCore.FocusOnTextEditor(editor);
    }

    private void OnTextEditorLoaded(object sender, ITextEditor textEditor)
    {
        if (NotepadsCore.GetSelectedReadyEditor() == textEditor)
        {
            SetupStatusBar(textEditor);
            RestoreEditorFocus();
        }
    }

    private void OnTextEditorFileModificationStateChanged(ITextEditor textEditor)
    {
        if (textEditor.FileModificationState == FileModificationState.Modified)
        {
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("TextEditor_FileModifiedOutsideIndicator_ToolTip"), 3500);
        }
        else if (textEditor.FileModificationState == FileModificationState.RenamedMovedOrDeleted)
        {
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("TextEditor_FileRenamedMovedOrDeletedIndicator_ToolTip"), 3500);
        }
        UpdateFileModificationStateIndicator(textEditor);
        UpdatePathIndicator(textEditor);
    }

    private void OnTextEditorSaved(object sender, ITextEditor textEditor)
    {
        if (NotepadsCore.GetSelectedReadyEditor() == textEditor)
        {
            SetupStatusBar(textEditor);
        }
        // A local commit can succeed despite a failed edit or pending cloud sync.
        if (_saveFailures?.Message is { } warning &&
            StatusNotification is { IsOpen: true, Content: string current } && current == warning) return;
        NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("TextEditor_NotificationMsg_FileSaved"), 1500);
    }

    private void OnMainPagePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // The settings pane owns Escape while open, before Scintilla's
        // native Cancel command or a focused settings control consumes it.
        if (!e.Handled && e.Key == VirtualKey.Escape && RootSplitView.IsPaneOpen)
        {
            RootSplitView.IsPaneOpen = false;
            e.Handled = true;
        }
        // Pending content has no editor to forward workspace shortcuts. Keep
        // tab navigation, close and document creation available from its header.
        if (!e.Handled && IsEnabled && !RootSplitView.IsPaneOpen &&
            NotepadsCore.GetSelectedTab() is WorkspaceTab tab && tab.ReadyEditor == null &&
            _keyboardCommandHandler?.Handle(e) == true) e.Handled = true;
    }

    private void OnTextEditorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not ITextEditor textEditor) return;
        // ignoring key events coming from inactive text editors
        if (NotepadsCore.GetSelectedReadyEditor() != textEditor) return;
        if (_keyboardCommandHandler.Handle(e)) e.Handled = true;
    }

    private async void OnStorageItemsDropped(object sender, IReadOnlyList<IStorageItem> storageItems)
    {
        foreach (var storageItem in storageItems)
        {
            if (storageItem is StorageFile file)
            {
                await OpenFileAsync(file);
                AnalyticsService.TrackEvent("OnStorageFileDropped");
            }
        }
    }

    #endregion
}
