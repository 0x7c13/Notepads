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
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;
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

    // Saving can outlive the search UI. Share a single result message for
    // this edit, even when Ctrl+S and Save All overlap.
    internal sealed class ReplacementReport
    {
        internal int Batches;
        internal string Message;
        internal bool Failed;
        internal bool Reported;
        internal Action<string> Notify;
    }

    private ReplacementReport _replacementReport;

    internal ReplacementReport ObserveReplacementForSave(Action<string> notify, bool batch)
    {
        if (_replacementReport is not { } report || !HasPendingReplacement) return null;
        report.Notify = notify;
        // Only Save All defers hidden failures until its last batch finishes.
        if (batch) report.Batches++;
        return report;
    }

    private string ReplacementMessage(string key) =>
        $"{EditingFileName ?? FileNamePlaceholder} — {_resourceLoader.GetString(key)}";

    private static string SearchFailureKey(EditorSearchStatus status) => status switch
    {
        EditorSearchStatus.InvalidPattern => "FindAndReplace_NotificationMsg_InvalidRegex",
        EditorSearchStatus.InvalidReplacement => "FindAndReplace_NotificationMsg_InvalidReplacement",
        EditorSearchStatus.TimedOut => "FindAndReplace_NotificationMsg_SearchTimedOut",
        EditorSearchStatus.ResourceLimit => "FindAndReplace_NotificationMsg_SearchLimit",
        EditorSearchStatus.Failed => "FindAndReplace_NotificationMsg_SearchFailed",
        _ => null
    };

    private static bool SameSearchContext(SearchContext left, SearchContext right) => left != null && right != null &&
        left.SearchText == right.SearchText && left.MatchCase == right.MatchCase &&
        left.MatchWholeWord == right.MatchWholeWord && left.UseRegex == right.UseRegex;

    private void ClearMarkdownSearch()
    {
        _markdownSearchContext = null;
        TextEditorCore.ClearMarkdownSearchMatch();
    }

    private void CancelSearch() => CancelSearch(dismissing: false);

    private void CancelSearch(bool dismissing)
    {
        _searchRequestVersion++;
        if (!dismissing || !TextEditorCore.KeepPublishedRegexCaret()) _searchCancellation?.Cancel();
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
    // A picker switch can hide a queued sort. A modal close also disables
    // input, which cancels caret placement even after the regex write commits.
    internal Task PendingEditBeforeSwitch =>
        TextEditorCore.HasDocumentReplacement ? null : PendingReplacement ?? PendingLineTransformation;
    internal Task PendingEditBeforeClose => TextEditorCore.UnsettledReplacement ?? PendingLineTransformation;
    internal bool HasPendingReplacement => TextEditorCore.HasPendingReplacement;
    internal bool HasPendingReplacementUndo => TextEditorCore.HasPendingReplacementUndo;

    private bool ReplacementBusy()
    {
        if (!TextEditorCore.HasUnsettledReplacement) return false;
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
            if (TextEditorCore.IsTransformingLines)
            {
                NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("EditorTools_LineOperationBusy"), 2000);
                return false;
            }
        }
        else if (TextEditorCore.UnsettledReplacement is { } edit)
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
        using var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        if (FindAndReplacePlaceholder?.IsOpen == true)
            _lastSearchContext = request.SearchContext;

        var result = new EditorSearchResult { Status = EditorSearchStatus.Canceled };
        DocumentSearchResults allResults = null;
        Func<bool> CaptureDocumentAdmission()
        {
            var generation = _inputDisableState.Generation;
            return () => IsOuterInputEnabled && _inputDisableState.Generation == generation &&
                !_windowMoveActive && Mode == TextEditorMode.Editing;
        }
        var replacement = all || request.FindAndReplaceMode == FindAndReplaceMode.Replace
            ? TextEditorCore.BeginReplacement(cancellation, all, request.SearchContext, CaptureDocumentAdmission) : null;
        var report = replacement == null ? null : new ReplacementReport();
        if (report != null) _replacementReport = report;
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
                if (ReferenceEquals(report, _replacementReport)) _replacementReport = null;
                if (!_disposed && !cancellation.IsCancellationRequested && version == _searchRequestVersion)
                {
                    // A Save All picker can hide this tab. Keep the miss visible
                    // without treating a successful save of prior edits as failed.
                    if (report.Notify != null && !replacement.SkipFollowUp && result.Status == EditorSearchStatus.NotFound)
                        report.Message = ReplacementMessage("FindAndReplace_NotificationMsg_NotFound");
                    else if (SearchFailureKey(result.Status) is { } key && (report.Notify != null || (all && !admitted())))
                    {
                        report.Message = ReplacementMessage(key);
                        report.Failed = true;
                    }
                }
                TextEditorCore.EndReplacement(replacement, result.Status);
                // An applied Undo canceled this write, not a newer F3 waiting on it.
                if (cancellation.IsCancellationRequested && replacement.Undo?.AppliedVersion == null &&
                    version == _searchRequestVersion) _searchRequestVersion++;
            }
            if (_searchCancellation == cancellation) _searchCancellation = null;
            if (_findAllRunning && version == _searchRequestVersion &&
                (allResults == null || result.Status is not (EditorSearchStatus.Found or EditorSearchStatus.NotFound))) InvalidateFindAll();
        }

        Task completionWait = null;
        BeforeSearchResultPresentation(ref completionWait);
        if (completionWait != null) await completionWait;

        if (report?.Message is { } replacementMessage)
        {
            // A slow write on another tab must not delay feedback on the visible
            // editor. A batch can also finish before the edit if every picker closed.
            if (report.Batches == 0 || admitted())
            {
                report.Reported = true;
                if (report.Notify != null) report.Notify(replacementMessage);
                // Replace All can finish offscreen without a save observer.
                // Protect its warning from a concurrent save on another tab.
                else NotificationCenter.Instance.PostSaveWarning(replacementMessage, 5000);
            }
            return false;
        }
        if (!admitted() || cancellation.IsCancellationRequested || version != _searchRequestVersion)
        {
            // A completed Find All still owns its running marker even when the
            // presentation gate refuses the result. Retire that bookkeeping.
            if (_findAllRunning && version == _searchRequestVersion) InvalidateFindAll();
            // An explicit Undo returns Canceled. Canceling only navigation
            // leaves a published edit intact.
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
                else if (!all && replacement?.SkipFollowUp != true) RevealMatchBehindFindPanel();
                return true;
            case EditorSearchStatus.NotFound when replacement?.SkipFollowUp == true: return false;
            case EditorSearchStatus.NotFound: resourceKey = "FindAndReplace_NotificationMsg_NotFound"; break;
            case EditorSearchStatus.Stale:
            case EditorSearchStatus.Canceled:
                // A newer editor interaction owns focus, even if the flyout
                // itself is still open and this was the last search request.
                // A replacement may have lost its selection before a new
                // navigation was requested. That request owns its own guard.
                if (replacement?.SkipFollowUp != true) _searchRequestVersion++;
                return false;
            default:
                resourceKey = SearchFailureKey(result.Status);
                if (resourceKey == null) return false;
                break;
        }
        var message = _resourceLoader.GetString(resourceKey);
        if (request.FindAndReplaceMode == FindAndReplaceMode.FindAll && FindAllPanel?.Visibility == Visibility.Visible)
            UpdateFindAllHeader(_resourceLoader.GetString("EditorTools_FindAllErrorTitle"), request.SearchContext, message);
        NotificationCenter.Instance.PostNotification(message, 2000);
        return false;
    }

    private void RevealMatchBehindFindPanel()
    {
        var panel = FindAndReplacePlaceholder;
        if (panel?.IsOpen != true || panel.Content is not FindAndReplaceControl { IsLoaded: true } find ||
            find.ActualWidth <= 0 || find.ActualHeight <= 0) return;

        // The template animates the content inside its host. Measure that
        // content, then move only the host, leaving focus and scrolling alone.
        var bounds = find.TransformToVisual(TextEditorCore).TransformBounds(
            new Rect(0, 0, find.ActualWidth, find.ActualHeight));
        // The animation's final offset can differ from VerticalOffset.
        // A resized panel must fit even when it no longer covers the hit.
        var previous = panel.RenderTransform as TranslateTransform;
        if (previous != null && ((previous.Y > 0 && bounds.Bottom > TextEditorCore.ActualHeight) ||
            (previous.X < 0 && bounds.Left < 0)))
        {
            bounds.X -= previous.X;
            bounds.Y -= previous.Y;
            previous.X = previous.Y = 0;
        }
        var match = TextEditorCore.SearchSelectionBounds();
        if (match.Bottom <= bounds.Top || match.Top >= bounds.Bottom ||
            match.Right <= bounds.Left || match.Left >= bounds.Right) return;

        const double gap = 8;
        var top = bounds.Top - (previous?.Y ?? 0);
        var left = bounds.Left - (previous?.X ?? 0);
        // Keep the buttons stationary across successive hits until covered
        // again. Prefer the original location when a lower hit conflicts.
        // Keep the two button areas disjoint. Moving back by just one
        // row would put Replace All under a repeated click on Find Next.
        if (match.Top >= top + bounds.Height || match.Right <= left)
        {
            panel.RenderTransform = new TranslateTransform();
            return;
        }
        var available = TextEditorCore.ActualHeight - top - bounds.Height;
        var minimum = match.Bottom + gap - top;
        var shift = Math.Max(bounds.Height + gap, minimum);
        if (shift <= available)
            panel.RenderTransform = new TranslateTransform { Y = shift };
        else if (minimum <= available)
        {
            // In a short viewport, use the remaining height and separate
            // the button columns horizontally if the rows would overlap.
            var commands = find.ReplacementCommandWidth;
            var inset = available >= bounds.Height || commands == 0 ? 0 : commands + gap;
            // If neither axis fits, keep the controls stationary to avoid
            // putting a destructive action under a repeated click.
            if (inset == 0 || left >= inset + gap)
                panel.RenderTransform = new TranslateTransform { X = -inset, Y = available };
        }
    }

    partial void BeforeSearchResultPresentation(ref Task wait);
}
