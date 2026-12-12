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

    // Ctrl+S normally skips a clean document before it even enters the queue.
    // Let an earlier write settle first, without canceling picker observations.
    internal Task WaitForPendingReplacementAsync(CancellationToken cancellation) =>
        TextEditorCore.HasPendingReplacement ? _documentOperations.RunAsync(_ => Task.CompletedTask, cancellation) :
            Task.CompletedTask;

    private async Task<bool> InitiateFindAndReplaceAsync(FindAndReplaceEventArgs request)
    {
        if (!CanExecuteSourceCommand || request?.SearchContext == null || string.IsNullOrEmpty(request.SearchContext.SearchText))
            return false;
        ClearMarkdownSearch();
        CancelSearch();

        _markdownSearchContext = request.SearchContext;
        if (request.FindAndReplaceMode != FindAndReplaceMode.FindAll) ClearFindAllResults();
        var version = _searchRequestVersion;
        var admitted = TextEditorCore.CaptureSearchAdmission();
        using var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        if (FindAndReplacePlaceholder?.IsOpen == true)
            _lastSearchContext = request.SearchContext;

        var result = new EditorSearchResult { Status = EditorSearchStatus.Canceled };
        DocumentSearchResults allResults = null;
        var replacement = request.FindAndReplaceMode is FindAndReplaceMode.Replace or FindAndReplaceMode.ReplaceAll
            ? TextEditorCore.BeginReplacement(cancellation) : null;
        try
        {
            if (request.FindAndReplaceMode == FindAndReplaceMode.FindAll) BeginFindAll(request.SearchContext);
            await _documentOperations.RunAsync(async token =>
            {
                if (!admitted() || version != _searchRequestVersion) return;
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
                            previous, request.FindAndReplaceMode == FindAndReplaceMode.ReplaceAll, token);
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
                TextEditorCore.EndReplacement(replacement);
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
            return false;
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
                _searchRequestVersion++;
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
