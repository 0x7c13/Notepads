// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Workspace;
using Windows.UI.Xaml;
using WinUIEditor;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditor
{
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "This field borrows the active search's using-scoped source; Dispose cancels it and the search disposes it after unwinding.")]
    private CancellationTokenSource _searchCancellation;
    private long _searchRequestVersion;
    private long _deferredNavigation;
    private SearchContext _markdownSearchContext;

    private static bool SameSearchContext(SearchContext left, SearchContext right) => left != null && right != null &&
        left.SearchText == right.SearchText && left.MatchCase == right.MatchCase &&
        left.MatchWholeWord == right.MatchWholeWord && left.UseRegex == right.UseRegex;

    private void ClearMarkdownSearch()
    {
        _markdownSearchContext = null;
        TextEditorCore.ClearMarkdownSearchMatch();
    }

    private void CancelSearch()
    {
        _searchRequestVersion++;
        _searchCancellation?.Cancel();
        if (_findAllRunning) InvalidateFindAll();
    }

    private Task RunDocumentOperationAsync(Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        CancelSearch();
        return _documentOperations.RunAsync(operation, cancellationToken);
    }

    // Save and tab closure need the result of the admitted edit, independent
    // of whether the original search UI still owns the presentation.
    internal Task<bool> PendingReplacement => TextEditorCore.PendingReplacement;
    internal Task<bool> PendingViewReplacement => TextEditorCore.HasDocumentReplacement ? null : PendingReplacement;
    internal bool HasPendingReplacement => TextEditorCore.HasPendingReplacement;

    private bool ReplacementBusy()
    {
        if (!TextEditorCore.HasPendingReplacement) return false;
        NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("EditorTools_ReplacementBusy"), 2000);
        return true;
    }

    private async Task<bool> InitiateFindAndReplaceAsync(FindAndReplaceEventArgs request, Action<long> onAdmitted = null)
    {
        if (!CanExecuteSourceCommand || request?.SearchContext == null || string.IsNullOrEmpty(request.SearchContext.SearchText))
            return false;
        Func<bool> navigationCurrent = null;
        if (request.FindAndReplaceMode is FindAndReplaceMode.Replace or FindAndReplaceMode.ReplaceAll)
        {
            if (ReplacementBusy()) return false;
        }
        else if (PendingReplacement is { } edit)
        {
            // F3 and Find All supersede only navigation, never an admitted
            // write. Wait outside the coordinator so the write can run.
            var owner = _searchRequestVersion;
            var navigation = ++_deferredNavigation;
            navigationCurrent = TextEditorCore.CaptureNavigationAfterReplacement();
            _markdownSearchContext = request.SearchContext;
            // A miss for the previous query says nothing about this one.
            await edit;
            if (navigation != _deferredNavigation || owner != _searchRequestVersion ||
                !navigationCurrent() || !CanExecuteSourceCommand) return false;
        }
        ClearMarkdownSearch();
        CancelSearch();

        _markdownSearchContext = request.SearchContext;
        if (request.FindAndReplaceMode != FindAndReplaceMode.FindAll) ClearFindAllResults();
        var version = _searchRequestVersion;
        onAdmitted?.Invoke(version);
        var all = request.FindAndReplaceMode == FindAndReplaceMode.ReplaceAll;
        // Presentation of the result always belongs to the original visible tab.
        var admitted = TextEditorCore.CaptureSearchAdmission();
        // Find Next/Previous depends on the caret at invocation. A save may
        // hold the queue before FindAsync can capture its own starting state.
        var checkOrigin = navigationCurrent == null && request.FindAndReplaceMode == FindAndReplaceMode.FindOnly;
        var origin = checkOrigin ? TextEditorCore.SearchOrigin : default;
        var outerDisable = _inputDisableState.Generation;
        using var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        if (FindAndReplacePlaceholder?.IsOpen == true)
            _lastSearchContext = request.SearchContext;

        var result = new EditorSearchResult { Status = EditorSearchStatus.Canceled };
        DocumentSearchResults allResults = null;
        bool DocumentAdmitted() => IsOuterInputEnabled && _inputDisableState.Generation == outerDisable &&
            !_windowMoveActive && Mode == TextEditorMode.Editing;
        var replacement = all || request.FindAndReplaceMode == FindAndReplaceMode.Replace
            ? TextEditorCore.BeginReplacement(cancellation, all, request.SearchContext, DocumentAdmitted) : null;
        try
        {
            var canStart = replacement == null ? admitted : TextEditorCore.CaptureSearchAdmission(replacement);
            if (request.FindAndReplaceMode == FindAndReplaceMode.FindAll) BeginFindAll(request.SearchContext);
            await _documentOperations.RunAsync(async token =>
            {
                if (version != _searchRequestVersion || !canStart()) return;
                // A save ahead of the deferred navigation can hold this queue
                // after the replacement has finished. Respect later caret moves.
                if (navigationCurrent?.Invoke() == false || (checkOrigin && origin != TextEditorCore.SearchOrigin)) return;
                var previous = request.SearchDirection == SearchDirection.Previous;
                switch (request.FindAndReplaceMode)
                {
                    case FindAndReplaceMode.FindAll:
                        allResults = await TextEditorCore.FindAllAsync(request.SearchContext, token);
                        result = allResults.Summary;
                        break;
                    case FindAndReplaceMode.FindOnly:
                        result = await TextEditorCore.FindAsync(request.SearchContext, previous, false, token);
                        break;
                    case FindAndReplaceMode.Replace:
                    case FindAndReplaceMode.ReplaceAll:
                        result = await TextEditorCore.ApplyReplacementAsync(replacement, request.SearchContext, request.ReplaceText,
                            previous, token);
                        break;
                }
            }, cancellation.Token);
        }
        catch (OperationCanceledException) { return false; }
        catch (ObjectDisposedException) when (_disposed) { return false; }
        catch (Exception error)
        {
            LoggingService.LogError($"[{nameof(TextEditor)}] Search failed: {error.Message}");
            result.Status = EditorSearchStatus.Failed;
        }
        finally
        {
            if (replacement != null)
            {
                TextEditorCore.EndReplacement(replacement, result.Status);
                if (cancellation.IsCancellationRequested && version == _searchRequestVersion) _searchRequestVersion++;
            }
            if (_searchCancellation == cancellation) _searchCancellation = null;
            if (_findAllRunning && version == _searchRequestVersion &&
                (allResults == null || result.Status is not (EditorSearchStatus.Found or EditorSearchStatus.NotFound))) InvalidateFindAll();
        }

        Task completionWait = null;
        BeforeSearchResultPresentation(ref completionWait);
        if (completionWait != null) await completionWait;
        if (!admitted() || cancellation.IsCancellationRequested || version != _searchRequestVersion)
        {
            // A completed Find All still owns its running marker even when the
            // presentation gate refuses the result. Retire that bookkeeping.
            if (_findAllRunning && version == _searchRequestVersion) InvalidateFindAll();
            // Canceling the follow-up Find cannot undo an already committed edit.
            return replacement != null && result.Status == EditorSearchStatus.Found;
        }
        if (allResults != null && result.Status is EditorSearchStatus.Found or EditorSearchStatus.NotFound)
        {
            ShowFindAllResults(allResults, request.SearchContext);
            return true;
        }
        string resourceKey;
        switch (result.Status)
        {
            case EditorSearchStatus.Found:
                // The edit succeeded, but a newer selection owns the focus.
                if (replacement?.LostFocus == true) _searchRequestVersion++;
                return true;
            case EditorSearchStatus.NotFound when replacement?.SkipFollowUp == true: return false;
            case EditorSearchStatus.NotFound: resourceKey = "FindAndReplace_NotificationMsg_NotFound"; break;
            case EditorSearchStatus.InvalidPattern: resourceKey = "FindAndReplace_NotificationMsg_InvalidRegex"; break;
            case EditorSearchStatus.InvalidReplacement: resourceKey = "FindAndReplace_NotificationMsg_InvalidReplacement"; break;
            case EditorSearchStatus.TimedOut: resourceKey = "FindAndReplace_NotificationMsg_SearchTimedOut"; break;
            case EditorSearchStatus.ResourceLimit: resourceKey = "FindAndReplace_NotificationMsg_SearchLimit"; break;
            case EditorSearchStatus.Failed: resourceKey = "FindAndReplace_NotificationMsg_SearchFailed"; break;
            case EditorSearchStatus.Stale:
            case EditorSearchStatus.Canceled:
                // A newer editor interaction owns focus, even if the flyout
                // itself is still open and this was the last search request.
                // A replacement may have lost its selection before a new
                // navigation was requested. That request owns its own guard.
                if (replacement?.SkipFollowUp != true) _searchRequestVersion++;
                return false;
            default: return false;
        }
        var message = _resourceLoader.GetString(resourceKey);
        if (request.FindAndReplaceMode == FindAndReplaceMode.FindAll && FindAllPanel?.Visibility == Visibility.Visible)
            UpdateFindAllHeader(_resourceLoader.GetString("EditorTools_FindAllErrorTitle"), request.SearchContext, message);
        NotificationCenter.Instance.PostNotification(message, 2000);
        return false;
    }

    partial void BeforeSearchResultPresentation(ref Task wait);
}
