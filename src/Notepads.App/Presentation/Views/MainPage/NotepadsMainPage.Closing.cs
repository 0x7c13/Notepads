// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Workspace;
using Windows.UI.Xaml;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage
{
    private bool _lastTabMovedToAnotherInstance = false;
    private bool _isLastTabCloseInProgress;
    private int _closeDecisionCount;
    private int _restorationPauseCount;
    private bool _enabledBeforeCloseDecisions;
    private readonly HashSet<Guid> _closingTextEditors = new();
    private Task _tabCloseTail = Task.CompletedTask;

    private async void MainPage_CloseRequested(object sender, Windows.UI.Core.Preview.SystemNavigationCloseRequestedPreviewEventArgs e)
    {
        var deferral = e.GetDeferral();
        try { e.Handled = !await RequestWindowCloseAsync(); }
        finally { deferral.Complete(); }
    }

    // Closing disables every editor. Drain admitted writes while they can
    // still finish, including Ctrl+S waiting for a previously clean document.
    // Recheck on the UI thread after each await before taking the modal gate.
    private Task _pendingCloseWrite;

    private Task PendingWriteBeforeClose()
    {
        if (_closeDecisionCount != 0) return null;
        // A bulk close submits one request per tab. Share both the scan and
        // the cancellation registration until the blocking write completes.
        if (_pendingCloseWrite is { IsCompleted: false }) return _pendingCloseWrite;
        _pendingCloseWrite = null;
        Task pending = _replacementSaveAdmissions?.Task;
        if (pending == null)
        {
            foreach (var tab in NotepadsCore.GetTabs())
            {
                if (tab.ReadyEditor is not TextEditor editor) continue;
                pending = editor.PendingEditBeforeClose;
                if (pending != null) break;
            }
        }
        return _pendingCloseWrite = pending?.WaitAsync(_activationLifetime.Token);
    }

    private async Task<bool> RequestWindowCloseAsync()
    {
        if (_viewClosed || _isAppClosing || _windowCloseDecision is { Task.IsCompleted: false }) return false;
        // Reserve the activation decision before yielding. Input stays enabled
        // until admitted edits and saves no longer need the live editor.
        var closeDecision = _windowCloseDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            while (true)
            {
                if (_viewClosed || _isAppClosing || _isLastTabCloseInProgress || _closingTextEditors.Count > 0) return false;
                if (PendingWriteBeforeClose() is not { } pending) break;
                try { await pending; }
                catch (OperationCanceledException) when (_viewClosed) { return false; }
            }
            return await FinishWindowCloseAsync(closeDecision);
        }
        finally { closeDecision.TrySetResult(!_viewClosed && !_isAppClosing); }
    }

    private async Task<bool> FinishWindowCloseAsync(TaskCompletionSource<bool> closeDecision)
    {
        var closeApproved = false;
        var retainSessionOnClose = false;
        var pausedRestoration = false;
        var snapshotEnabledOnClose = ApplicationPreferences.IsSessionSnapshotEnabled;
        var wasEnabled = IsEnabled;
        try
        {
            await EvaluateCloseAsync();
        }
        catch (Exception ex)
        {
            closeApproved = false;
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to finish closing the window: {ex.Message}");
            if (!_viewClosed && snapshotEnabledOnClose) ShowSessionBackupFailureNotification(offerRecoveryFolder: true);
        }
        try
        {
            if (!_viewClosed && closeApproved && !retainSessionOnClose)
            {
                var closed = new HashSet<Guid>();
                try
                {
                    closeApproved = await SessionController.PrepareExplicitCloseAsync(
                        NotepadsCore.GetTabs().Select(tab => tab.Id).ToArray(), closed);
                }
                finally
                {
                    // A committed Closed row must leave membership even if a later decision fails.
                    foreach (var tab in NotepadsCore.GetTabs().Where(tab => closed.Contains(tab.Id)))
                        NotepadsCore.DeleteTab(tab);
                }
                if (!closeApproved)
                {
                    closeApproved = NotepadsCore.GetTabCount() == 0;
                    if (!closeApproved) ShowSessionBackupFailureNotification(offerRecoveryFolder: true);
                }
            }
            if (!_viewClosed && closeApproved && _sessionManager != null)
            {
                // Confirmed explicit closes must also stop suspension captures during shutdown.
                // A veto or failed drain restores backup in the common cancellation path below.
                SessionController.IsBackupEnabled = false;
                await _sessionManager.DrainAsync();
            }
        }
        catch (Exception ex)
        {
            closeApproved = false;
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to commit window closure: {ex}");
            if (!_viewClosed) ShowSessionBackupFailureNotification(offerRecoveryFolder: true);
        }
        finally
        {
            try
            {
                if (!_viewClosed)
                {
                    if (closeApproved)
                    {
                        IsEnabled = false;
                    }
                    else
                    {
                        // Loaded can append .LOG text: restore input before promoting parked editors.
                        foreach (var tab in NotepadsCore.GetTabs()) tab.ResumeSaves();
                        IsEnabled = wasEnabled;
                        NotepadsCore.IsClosePresentationPaused = false;
                        _isAppClosing = false;
                        _lastTabMovedToAnotherInstance = false;
                        NotepadsCore.IsClosing = false;
                        if (pausedRestoration) SessionController.ResumeRestoration();
                        else NotepadsCore.ResumeEditorPresentation();
                        FlushDeferredSaveFailures();
                        if (NotepadsCore.GetTabCount() == 0)
                        {
                            // Input has resumed. A new close or activation must be able to
                            // supersede the fallback while its blank editor is preparing.
                            closeDecision.TrySetResult(!_viewClosed);
                            await CreateNewTextEditorAsync(onlyIfEmpty: true);
                        }
                        if (!_viewClosed && !_isAppClosing && !_isLastTabCloseInProgress &&
                            ReferenceEquals(_windowCloseDecision, closeDecision))
                        {
                            ResumeSessionBackupAfterClose(snapshotEnabledOnClose);
                            NotepadsCore.FocusOnSelectedTextEditor();
                        }
                    }
                }
            }
            finally { closeDecision.TrySetResult(!closeApproved && !_viewClosed); }
        }
        return closeApproved;

        async Task EvaluateCloseAsync()
        {
            _isAppClosing = true;
            HideAllOpenFlyouts();
            NotepadsCore.IsClosePresentationPaused = true;
            IsEnabled = false;
            SessionController.StopSessionBackup();

            var settledSetting = await SettleSnapshotSettingForCloseAsync();
            if (_viewClosed || !settledSetting.HasValue) return;
            snapshotEnabledOnClose = settledSetting.Value;
            // OFF must finish its reset, or durably roll back to ON, before close
            // decides whether this workspace is retained. Keep demand loading open
            // through that preparation, then fence the native roster for capture.
            retainSessionOnClose = _context.IsPrimaryInstance && snapshotEnabledOnClose;
            SessionController.IsBackupEnabled = snapshotEnabledOnClose;
            NotepadsCore.IsClosing = true;
            pausedRestoration = true;
            SessionController.PauseRestoration();

            // A receipt/adoption already publishing must install its document before
            // the close decision examines the roster. Keep demand loading available for Save All.
            await SessionController.WaitForSessionOperationsAsync();
            if (_viewClosed) return;

            await Task.WhenAll(NotepadsCore.GetTabs().Where(tab => tab.ReadyEditor != null)
                .Select(tab => tab.ReadyEditor.WaitForDocumentOperationsAsync()));
            if (_viewClosed) return;
            if (retainSessionOnClose)
            {
                closeApproved = await SessionController.SaveSessionAsync(() => { SessionController.IsBackupEnabled = false; });
                if (!_viewClosed && !closeApproved) ShowSessionBackupFailureNotification(offerRecoveryFolder: true);
                return;
            }
            if (!NotepadsCore.HasTabsRequiringSave())
            {
                closeApproved = true;
                return;
            }

            var saveAndExit = false;
            var discardAndExit = false;
            var dialog = new AppCloseSaveReminderDialog(
                saveAndExitAction: () => { saveAndExit = true; },
                discardAndExitAction: () =>
                {
                    discardAndExit = true;
                    foreach (var tab in NotepadsCore.GetTabs()) tab.SuspendSaves();
                },
                cancelAction: () => { });
            if (NotepadsCore.GetTabs().Any(tab => tab.ReadyEditor == null))
            {
                dialog.Title = _resourceLoader.GetString("WorkspaceTab_CloseUnloadedTitle");
                dialog.Content = _resourceLoader.GetString("WorkspaceTab_WindowCloseUnloaded");
            }
            var result = await DialogManager.OpenDialogAsync(dialog, awaitPreviousDialog: false);
            if (_viewClosed || result == null || dialog.IsAborted) return;
            if (discardAndExit) { closeApproved = true; return; }
            if (!saveAndExit) return;

            var savedAll = true;
            foreach (var tab in NotepadsCore.GetTabs())
            {
                if (!NotepadsCore.ContainsTab(tab)) continue;
                var editor = await SessionController.EnsureLoadedAsync(tab, allowWhileClosing: true);
                if (editor == null && NotepadsCore.ContainsTab(tab))
                    NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("WorkspaceTab_LoadFailed"), 3500);
                if (editor == null || !await SaveAsync(editor, saveAs: false, ignoreUnmodifiedDocument: true,
                    allowWhileClosing: true))
                {
                    savedAll = false;
                    break;
                }
            }
            if (_viewClosed) return;
            closeApproved = savedAll && !NotepadsCore.HasTabsRequiringSave();
        }
    }

    private async void OnTabClosed(object sender, WorkspaceTab tab)
    {
        if (_viewClosed || _isAppClosing || _isLastTabCloseInProgress || NotepadsCore.GetTabCount() != 0) return;

        _isLastTabCloseInProgress = true;
        SessionController.StopSessionBackup();
        TabCloseOperation closeOperation = null;
        var isExiting = false;
        var snapshotEnabledOnClose = ApplicationPreferences.IsSessionSnapshotEnabled;
        try
        {
            closeOperation = BeginTabCloseOperation();
            var settledSetting = await SettleSnapshotSettingForCloseAsync(
                SnapshotSettingOwnsBackup ? _tabCloseTail : null);
            if (!settledSetting.HasValue)
            {
                if (!_viewClosed && !_isAppClosing && NotepadsCore.GetTabCount() == 0)
                    await CreateNewTextEditorAsync(onlyIfEmpty: true);
                return;
            }
            snapshotEnabledOnClose = settledSetting.Value;
            // Settings settling may have admitted a new activation. It must not
            // inherit this empty roster's terminal close or file-operation cancellation.
            if (_viewClosed || _isAppClosing || NotepadsCore.GetTabCount() != 0) return;
            closeOperation.PauseRestoration();
            var exitWhenClosed = _lastTabMovedToAnotherInstance || ApplicationPreferences.ExitWhenLastTabClosed;
            if (exitWhenClosed)
            {
                NotepadsCore.IsClosing = true;
            }
            SessionController.StopSessionBackup();
            SessionController.IsBackupEnabled = snapshotEnabledOnClose;

            if (snapshotEnabledOnClose)
            {
                // The replacement untitled tab still needs periodic backups
                // when the user keeps the window open after the last tab closes.
                var saved = await SessionController.SaveSessionAsync(exitWhenClosed
                    ? () => { SessionController.IsBackupEnabled = false; } : null);
                if (_viewClosed || NotepadsCore.GetTabCount() != 0) return;
                if (!saved)
                {
                    ShowSessionBackupFailureNotification(offerRecoveryFolder: true);
                    exitWhenClosed = false;
                }
            }

            // Another activation may have opened a document while I/O yielded.
            if (NotepadsCore.GetTabCount() != 0) return;

            if (exitWhenClosed)
            {
                if (_sessionManager != null) await _sessionManager.DrainAsync();
                if (_viewClosed || NotepadsCore.GetTabCount() != 0) return;
                isExiting = true;
                // DeleteTab publishes this event before registering the removed
                // editor's disposal. Let its publisher finish before draining all
                // tracked native work, including the move that removed this tab.
                await Task.Yield();
                await DisposeWindowAsync();
                try
                {
                    if (!await ConsolidateWindowAsync()) AnalyticsService.TrackEvent("FailedToConsolidateOnExit");
                }
                catch (Exception error)
                {
                    LoggingService.LogException(error);
                    AnalyticsService.TrackEvent("FailedToConsolidateOnExit");
                }
                finally { ExitApplication(); }
            }
            else
            {
                NotepadsCore.IsClosing = false;
                await CreateNewTextEditorAsync(onlyIfEmpty: true);
            }
        }
        catch (Exception ex)
        {
            if (_viewClosed) return;
            NotepadsCore.IsClosing = false;
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to finish closing the last tab: {ex.Message}");
            if (snapshotEnabledOnClose) ShowSessionBackupFailureNotification(offerRecoveryFolder: true);
            if (NotepadsCore.GetTabCount() == 0)
                await CreateNewTextEditorAsync(onlyIfEmpty: true);
        }
        finally
        {
            _isLastTabCloseInProgress = false;
            if (!isExiting && !_viewClosed)
            {
                _lastTabMovedToAnotherInstance = false;
                NotepadsCore.IsClosing = false;
            }
            if (isExiting) closeOperation?.SuppressResume();
            closeOperation?.Dispose();
            if (!isExiting && !_viewClosed)
            {
                ResumeSessionBackupAfterClose(snapshotEnabledOnClose);
                if (_closeDecisionCount == 0 && !_isAppClosing) NotepadsCore.FocusOnSelectedTextEditor();
            }
        }
    }

    private void OnTextEditorMovedToAnotherAppInstance(object sender, ITextEditor textEditor)
    {
        if (!_isAppClosing && NotepadsCore.GetTabCount() == 1)
        {
            _lastTabMovedToAnotherInstance = true;
        }
        NotepadsCore.DeleteTab(NotepadsCore.GetTab(textEditor));
    }

    private async void OnTabClosing(object sender, WorkspaceTab tab) => await RequestTabCloseAsync(tab);

    private Task RequestTabCloseAsync(WorkspaceTab tab) => RequestTabsCloseAsync([tab]);

    private async Task RequestTabsCloseAsync(WorkspaceTab[] requested)
    {
        // A window close already owns the decision while waiting for writes.
        // A later tab close must not race it for the first continuation.
        if (_viewClosed || _isAppClosing || requested.Length == 0 || _windowCloseDecision is { Task.IsCompleted: false }) return;
        // Register ownership only once earlier saves can enter the document
        // queue. CanSaveEditor rejects even an admitted save of a closing tab.
        while (PendingWriteBeforeClose() is { } pending)
        {
            try { await pending; }
            catch (OperationCanceledException) when (_viewClosed) { return; }
            // A window close can reserve the decision while these tab requests
            // are awaiting the same write. Give it priority in either resume order.
            if (_viewClosed || _isAppClosing || _windowCloseDecision is { Task.IsCompleted: false }) return;
        }
        var tabs = requested.Where(tab => tab != null && tab.State != WorkspaceTabState.Closed &&
            _closingTextEditors.Add(tab.Id)).ToArray();
        if (tabs.Length == 0) return;
        // Bulk close requests share one dialog owner through saving and errors,
        // rather than only serializing the initial reminder dialogs.
        var previous = _tabCloseTail;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tabCloseTail = completion.Task;
        TabCloseOperation closeOperation = null;
        bool? snapshotEnabledOnClose = null;
        try
        {
            closeOperation = BeginTabCloseOperation();
            foreach (var tab in tabs)
                if (tab.ReadyEditor is TextEditor movingEditor) movingEditor.CancelWindowMove();
            await previous.WaitAsync(_activationLifetime.Token);
            if (_viewClosed || _isAppClosing || !tabs.Any(NotepadsCore.ContainsTab)) return;
            snapshotEnabledOnClose = await SettleSnapshotSettingForCloseAsync();
            if (!snapshotEnabledOnClose.HasValue || _viewClosed || _isAppClosing || !tabs.Any(NotepadsCore.ContainsTab)) return;
            closeOperation.PauseRestoration();
            var clean = new List<WorkspaceTab>();
            foreach (var tab in tabs)
            {
                if (_viewClosed || _isAppClosing) return;
                if (!NotepadsCore.ContainsTab(tab)) continue;
                var editor = tab.ReadyEditor;
                if (editor != null) await editor.WaitForDocumentOperationsAsync();
                if (_viewClosed || _isAppClosing) return;
                if (!NotepadsCore.ContainsTab(tab)) continue;
                if (editor != null && !editor.IsModified)
                {
                    // Closing the last untitled blank normally leaves it open.
                    if (ApplicationPreferences.ExitWhenLastTabClosed || editor.EditingFile != null ||
                        NotepadsCore.GetTabCount() > clean.Count + 1)
                        clean.Add(tab);
                    continue;
                }

                // Preserve the order of save prompts and only combine clean runs.
                if (clean.Count > 0)
                {
                    await CloseTabsWithRecoveryDecisionAsync(clean);
                    clean.Clear();
                }
                if (!_viewClosed && !_isAppClosing && NotepadsCore.ContainsTab(tab))
                    await PromptForTabCloseAsync(tab);
            }
            if (clean.Count > 0) await CloseTabsWithRecoveryDecisionAsync(clean);
        }
        catch (OperationCanceledException) when (_viewClosed) { }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(NotepadsMainPage)}] Failed to close a tab: {ex.Message}");
        }
        finally
        {
            try
            {
                foreach (var tab in tabs)
                {
                    tab.ResumeSaves();
                    _closingTextEditors.Remove(tab.Id);
                }
                closeOperation?.Dispose();
                if (snapshotEnabledOnClose.HasValue && !_viewClosed && !_isAppClosing && !_isLastTabCloseInProgress)
                    ResumeSessionBackupAfterClose(snapshotEnabledOnClose.Value);
                if (_closeDecisionCount == 0 && !_viewClosed && !_isAppClosing && !_isLastTabCloseInProgress)
                    NotepadsCore.FocusOnSelectedTextEditor();
            }
            finally { completion.TrySetResult(); }
        }
    }

    private async Task PromptForTabCloseAsync(WorkspaceTab tab)
    {
        var editor = tab.ReadyEditor;
        var saveBeforeClosing = false;
        var discardChanges = false;
        var dialog = new SetCloseSaveReminderDialog(tab.EditingFilePath ?? tab.Title,
            saveAction: () => { saveBeforeClosing = true; },
            skipSavingAction: () => { discardChanges = true; tab.SuspendSaves(); });
        if (editor == null)
        {
            dialog.Title = _resourceLoader.GetString("WorkspaceTab_CloseUnloadedTitle");
            dialog.Content = string.Format(_resourceLoader.GetString("WorkspaceTab_CloseUnloaded"), tab.EditingFilePath ?? tab.Title);
        }
        dialog.Opened += (s, a) =>
        {
            if (NotepadsCore.ContainsTab(tab)) NotepadsCore.SwitchTo(tab);
        };

        var result = await DialogManager.OpenDialogAsync(dialog, awaitPreviousDialog: true);
        if (result == null || dialog.IsAborted || _isAppClosing || !NotepadsCore.ContainsTab(tab)) return;
        if (discardChanges)
        {
            await CloseTabsWithRecoveryDecisionAsync([tab], discardChanges: true);
        }
        else if (saveBeforeClosing)
        {
            editor = await SessionController.EnsureLoadedAsync(tab, allowWhileClosing: true);
            if (editor == null && NotepadsCore.ContainsTab(tab))
                NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("WorkspaceTab_LoadFailed"), 3500);
            if (editor != null && await SaveAsync(editor, saveAs: false, ignoreUnmodifiedDocument: true, allowWhileTabClosing: true) &&
                !_isAppClosing && NotepadsCore.ContainsTab(tab) && !editor.IsModified)
                await CloseTabsWithRecoveryDecisionAsync([tab]);
        }
    }

    private async Task CloseTabsWithRecoveryDecisionAsync(List<WorkspaceTab> tabs, bool discardChanges = false)
    {
        foreach (var tab in tabs) tab.SuspendSaves();
        foreach (var tab in tabs)
            if (tab.ReadyEditor is ITextEditor editor) await editor.WaitForDocumentOperationsAsync();
        if (_viewClosed || _isAppClosing) return;
        tabs.RemoveAll(tab => !NotepadsCore.ContainsTab(tab));
        if (!discardChanges && tabs.RemoveAll(tab => tab.ReadyEditor == null || tab.IsModified) > 0)
            NotificationCenter.Instance.PostNotification(
                _resourceLoader.GetString("SessionBackup_NotificationMsg_DocumentChangedDuringClose"), 3500);
        if (tabs.Count == 0) return;

        var confirmed = new HashSet<Guid>();
        var succeeded = await SessionController.PrepareExplicitCloseAsync(tabs.Select(tab => tab.Id).ToArray(), confirmed);
        if (_viewClosed || _isAppClosing) return;
        // A later failure cannot undo a durable Closed decision for an earlier tab.
        foreach (var tab in tabs)
            if ((succeeded || confirmed.Contains(tab.Id)) && NotepadsCore.ContainsTab(tab)) NotepadsCore.DeleteTab(tab);
        if (!succeeded) ShowSessionBackupFailureNotification(offerRecoveryFolder: true);
    }

    private TabCloseOperation BeginTabCloseOperation()
    {
        var operation = new TabCloseOperation(this);
        try
        {
            if (_closeDecisionCount++ == 0)
            {
                _enabledBeforeCloseDecisions = IsEnabled;
                NotepadsCore.IsClosePresentationPaused = true;
                IsEnabled = false;
            }
            return operation;
        }
        catch { operation.Dispose(); throw; }
    }

    private void PauseTabCloseRestoration()
    {
        if (_restorationPauseCount++ == 0) SessionController.PauseRestoration();
    }

    private void EndTabCloseOperation(TabCloseOperation operation)
    {
        try
        {
            if (--_closeDecisionCount == 0 && operation.ResumeOnDispose && !_viewClosed && !_isAppClosing)
            {
                IsEnabled = _enabledBeforeCloseDecisions;
                NotepadsCore.IsClosePresentationPaused = false;
                NotepadsCore.ResumeEditorPresentation();
                FlushDeferredSaveFailures();
            }
        }
        finally
        {
            if (operation.OwnsRestorationPause && --_restorationPauseCount == 0 && operation.ResumeOnDispose &&
                !_viewClosed && !_isAppClosing)
            {
                SessionController.ResumeRestoration();
                ResumeDeferredSnapshotSetting();
                TabCloseRestorationResumed();
            }
        }
    }

    partial void TabCloseRestorationResumed();

    // One operation owns its input fence and acquires restoration only after
    // settings settle. Idempotent disposal makes early returns share one release.
    private sealed partial class TabCloseOperation(NotepadsMainPage owner) : IDisposable
    {
        private NotepadsMainPage _owner = owner;
        internal bool OwnsRestorationPause { get; private set; }
        internal bool ResumeOnDispose { get; private set; } = true;

        internal void PauseRestoration()
        {
            if (_owner == null) throw new ObjectDisposedException(nameof(TabCloseOperation));
            if (OwnsRestorationPause) return;
            OwnsRestorationPause = true;
            _owner.PauseTabCloseRestoration();
        }

        internal void SuppressResume() => ResumeOnDispose = false;

        public void Dispose()
        {
            var page = _owner;
            _owner = null;
            page?.EndTabCloseOperation(this);
        }
    }

}
