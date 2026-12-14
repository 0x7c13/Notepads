// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.FindAndReplace;
using WinUIEditor;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    // Mirrors the native MaximumRegexInput (NativeRegex.h).
    internal const long SearchPatternLimit = 32 * 1024;
    private readonly record struct EmptySearchBoundary(string Pattern, bool MatchCase, long Position,
        ulong Attachment, ulong Revision, ulong SelectionRevision, bool Replaced);
    private EmptySearchBoundary? _emptySearchBoundary;

    private bool IsCurrentEmptyBoundary(SearchContext context, long position) =>
        _emptySearchBoundary is { } boundary && boundary.Pattern == context.SearchText &&
        boundary.MatchCase == context.MatchCase && boundary.Position == position &&
        boundary.Attachment == _view.DocumentAttachmentGeneration &&
        boundary.Revision == Native.DocumentRevision && boundary.SelectionRevision == Native.SelectionRevision;

    private void RememberEmptyBoundary(SearchContext context, long position, ulong attachment, ulong revision, bool replaced = false) =>
        _emptySearchBoundary = new(context.SearchText, context.MatchCase, position,
            attachment, revision, Native.SelectionRevision, replaced);

    public string GetSearchString()
    {
        // Bound native word traversal itself, including long Unicode words.
        // Materializing a selection is safe only after the byte limit check.
        string text;
        if (HasSelection)
        {
            var start = Native.SelectionStart;
            var end = Native.SelectionEnd;
            if (end - start > SearchPatternLimit) return string.Empty;
            text = ReadRange(start, end).Trim();
        }
        else text = Native.GetSearchWord((int)SearchPatternLimit);
        return text.Contains("\r") ? string.Empty : text;
    }

    // Save can arrive while a literal replacement is queued or between search
    // slices. Only relax visibility for that write, never the input fences.
    internal Func<bool> CaptureSearchAdmission(Replacement write = null)
    {
        var owner = CaptureOwnerCommandAdmission?.Invoke();
        var disable = _inputDisableState.Generation;
        var input = _inputDisableGeneration;
        var load = _loadGeneration;
        var loaded = IsLoaded;
        return () => CanSelect && _inputDisableState.Generation == disable && _inputDisableGeneration == input &&
            (write?.CanLeaveView == true ? write.DocumentAdmission?.Invoke() != false :
                _loadGeneration == load && (!loaded || IsLoaded) && owner?.Invoke() != false);
    }

    partial void TraceSearchStage(string stage);

    private async Task<EditorSearchResult> FindLiteralAsync(SearchContext context, long origin, bool previous,
        bool wrap, Replacement write, CancellationToken cancellation)
    {
        var attachment = _view.DocumentAttachmentGeneration;
        var revision = Native.DocumentRevision;
        var selection = Native.SelectionRevision;
        var content = ContentVersion;
        var admitted = CaptureSearchAdmission(write);
        var length = Native.Length;
        var watch = Stopwatch.StartNew();
        cancellation.ThrowIfCancellationRequested();
        TraceSearchStage("prepare");
        using var search = context.SearchText.Length <= SearchPatternLimit
            ? Native.CreateLiteralSearch(context.SearchText, context.MatchCase, context.MatchWholeWord, previous)
            : await Native.CreateLiteralSearchAsync(context.SearchText, context.MatchCase, context.MatchWholeWord, previous).AsTask(cancellation);
        TraceSearchStage("prepared");
        var firstTurn = true;
        var cursor = origin;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!admitted() || (write != null && !CanEdit) || attachment != _view.DocumentAttachmentGeneration ||
                revision != Native.DocumentRevision || selection != Native.SelectionRevision || content != ContentVersion)
                return SearchResult(EditorSearchStatus.Stale);
            var match = search.Next(cursor, false);
            if (match.Status != EditorSearchStatus.NotFound)
            {
                if (match.Status == EditorSearchStatus.Found) match.MatchCount = 1;
                return match;
            }
            cursor = match.Start;
            if (cursor == (previous ? 0 : length))
            {
                // Search the full document on wrap, including matches spanning the initial caret.
                var boundary = previous ? length : 0;
                if (!wrap || origin == boundary) return SearchResult(EditorSearchStatus.NotFound);
                wrap = false;
                cursor = origin = boundary;
            }
            if (firstTurn || watch.ElapsedMilliseconds >= 6)
            {
                var quickTurn = firstTurn && watch.ElapsedMilliseconds < 6 &&
                    SynchronizationContext.Current is Windows.System.DispatcherQueueSynchronizationContext;
                TraceSearchStage(quickTurn ? "yield" : "low");
                if (quickTurn)
                {
                    // Post the continuation itself instead of an empty dispatcher
                    // callback followed by a second post. Keep the time already
                    // spent on this slice in the budget, excluding the wait.
                    watch.Stop();
                    await Task.Yield();
                    watch.Start();
                }
                else
                {
                    await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { }).AsTask(cancellation);
                    watch.Restart();
                }
                firstTurn = false;
                TraceSearchStage("resume");
            }
        }
    }

    private static EditorSearchResult SearchResult(EditorSearchStatus status) => new EditorSearchResult
    {
        Status = status,
        Start = -1,
        End = -1,
        ErrorOffset = -1
    };

    public async Task<EditorSearchResult> FindAsync(SearchContext context, bool previous = false,
        bool stopAtBoundary = false, CancellationToken cancellationToken = default)
    {
        if (!CanSelect) return SearchResult(EditorSearchStatus.Stale);
        if (context == null || string.IsNullOrEmpty(context.SearchText)) return SearchResult(EditorSearchStatus.NotFound);
        cancellationToken.ThrowIfCancellationRequested();
        ClearMarkdownSearchMatch();
        var origin = previous ? Native.SelectionStart : Native.SelectionEnd;
        var selectionRevision = Native.SelectionRevision;
        var attachment = _view.DocumentAttachmentGeneration;
        var revision = Native.DocumentRevision;
        var contentVersion = ContentVersion;
        EditorSearchResult result;
        long excludedEmpty = -1;
        if (context.UseRegex)
        {
            var admitted = CaptureSearchAdmission();
            excludedEmpty = Native.SelectionStart == Native.SelectionEnd && IsCurrentEmptyBoundary(context, origin) ? origin : -1;
            result = await RunNativeRegexAsync(() => Native.FindRegexAsync(context.SearchText, context.MatchCase, origin, previous,
                !stopAtBoundary, excludedEmpty), cancellationToken);
            if (_disposed || cancellationToken.IsCancellationRequested) return SearchResult(EditorSearchStatus.Canceled);
            if (!admitted() || (result.Status == EditorSearchStatus.Found &&
                (result.Revision != Native.DocumentRevision || selectionRevision != Native.SelectionRevision)))
            {
                return SearchResult(EditorSearchStatus.Stale);
            }
        }
        else
        {
            result = await FindLiteralAsync(context, origin, previous, !stopAtBoundary, null, cancellationToken);
        }

        if (result.Status != EditorSearchStatus.Found) return result;
        if (!CanSelect || cancellationToken.IsCancellationRequested ||
            attachment != _view.DocumentAttachmentGeneration || revision != Native.DocumentRevision ||
            contentVersion != ContentVersion || selectionRevision != Native.SelectionRevision)
            return SearchResult(EditorSearchStatus.Stale);
        TraceSearchStage("select");
        Native.SetSel(result.Start, result.End);
        TraceSearchStage("scroll");
        Native.ScrollCaret();
        TraceSearchStage("selected");
        if (context.UseRegex && result.Start == result.End)
            RememberEmptyBoundary(context, result.Start, attachment, revision);
        else if (context.UseRegex && excludedEmpty >= 0 &&
            (result.Start == excludedEmpty || result.End == excludedEmpty))
            // The highlighted consuming match can touch the empty match that
            // Find just skipped. Preserve that exclusion when Replace searches
            // from this selection boundary, so it honors the highlight.
            RememberEmptyBoundary(context, excludedEmpty, attachment, revision);
        else _emptySearchBoundary = null;
        PublishMarkdownSearchMatch(result.Start, result.End, attachment, revision, contentVersion);
        return result;
    }

    // The owner registers the command before it queues behind document I/O.
    // Version changes retire Undo's cancellation right as soon as text is
    // published, even while the follow-up Find is still running.
    internal sealed record Replacement(long Version, ulong Attachment, ulong Selection, bool All, CancellationTokenSource Cancellation)
    {
        internal TaskCompletionSource<bool> Completion { get; set; }
        internal bool WriteStarted { get; set; }
        internal long? PublishedVersion { get; set; }
        internal ulong? SelectionBeforeEdit { get; set; }
        internal ulong SelectionAfterEdit { get; set; }
        internal (ulong Before, ulong After)? EmptyMatchAdvance { get; set; }
        internal bool OwnsSelection { get; set; }
        internal bool LostFocus { get; set; }
        internal bool SkipFollowUp { get; set; }
        internal bool SaveRequested { get; set; }
        internal bool Literal { get; init; }
        internal Func<bool> DocumentAdmission { get; init; }
        internal bool CanLeaveView => All || (Literal && SaveRequested);
    }

    private Replacement _replacement;
    internal bool HasPendingReplacement => _replacement is { Cancellation.IsCancellationRequested: false, PublishedVersion: null } pending &&
        !_disposed && pending.Version == ContentVersion && pending.Attachment == _view.DocumentAttachmentGeneration &&
        // The native regex cannot publish across an external selection change.
        // An empty-match advance may move the caret before the write starts.
        (pending.OwnsSelection && pending.WriteStarted
            ? pending.SelectionBeforeEdit == Native.SelectionRevision
            : pending.All || pending.OwnsSelection || pending.Selection == Native.SelectionRevision);

    internal ulong SearchSelectionRevision => Native.SelectionRevision;
    internal (ulong Attachment, long Version, ulong Selection) SearchOrigin =>
        (_view.DocumentAttachmentGeneration, ContentVersion, Native.SelectionRevision);
    internal bool HasDocumentReplacement => _replacement is { CanLeaveView: true } && HasPendingReplacement;
    internal bool HasReplacementFollowUp => _replacement is { All: false, PublishedVersion: not null };

    internal void SkipReplacementFollowUp()
    {
        if (HasPendingReplacement) _replacement.SkipFollowUp = true;
    }

    internal Func<bool> CaptureNavigationAfterReplacement()
    {
        var command = _replacement;
        var selection = Native.SelectionRevision;
        var admitted = CaptureSearchAdmission();
        command.SkipFollowUp = true;
        return () =>
        {
            if (!admitted() || command.Attachment != _view.DocumentAttachmentGeneration ||
                ContentVersion != (command.PublishedVersion ?? command.Version)) return false;
            // A second zero-width Replace can first select a match in the
            // opposite direction. Only that verified transition is internal.
            var expected = command.EmptyMatchAdvance is { } move && selection == move.Before ? move.After : selection;
            return command.PublishedVersion == null ? expected == Native.SelectionRevision :
                expected == command.SelectionBeforeEdit && command.SelectionAfterEdit == Native.SelectionRevision;
        };
    }

    // A save may arrive either before publication or during the subsequent
    // Find. Only the former may advance from its original version to the edit.
    internal Func<bool> CaptureReplacementSaveBoundary()
    {
        if (_replacement is not { } command) return null;
        var waiting = HasPendingReplacement;
        // A stale queued command or literal scan cannot write anymore. A native
        // write, however, can publish before its managed continuation runs.
        if (!waiting && !command.WriteStarted) return null;
        if (command.Version == ContentVersion && command.PublishedVersion == null &&
            (command.Cancellation.IsCancellationRequested ||
                command.SelectionBeforeEdit is { } before && before != Native.SelectionRevision)) return null;
        // Never start an automatic scan between publication and an overlapping
        // save. Only a newer navigation request may suppress a miss notification.
        command.SaveRequested = true;
        var version = ContentVersion;
        var attachment = _view.DocumentAttachmentGeneration;
        return () => !_disposed && attachment == _view.DocumentAttachmentGeneration &&
            ContentVersion == (waiting ? command.PublishedVersion ?? version : version);
    }

    private void RecordNativePublication(Replacement command, EditorSearchResult result)
    {
        // A keystroke can overtake the managed continuation of a native commit.
        if (result.Status == EditorSearchStatus.Found && !_disposed &&
            command.Attachment == _view.DocumentAttachmentGeneration && result.Revision == Native.DocumentRevision)
        {
            command.PublishedVersion = ContentVersion;
            command.SelectionBeforeEdit = result.SelectionBeforeEdit;
            command.SelectionAfterEdit = result.SelectionRevision;
        }
    }

    internal Replacement BeginReplacement(CancellationTokenSource cancellation, bool all, SearchContext context,
        Func<bool> documentAdmission = null) =>
        _replacement = new(ContentVersion, _view.DocumentAttachmentGeneration, Native.SelectionRevision, all, cancellation)
        {
            Literal = context?.UseRegex == false,
            DocumentAdmission = documentAdmission
        };

    internal Task<bool> PendingReplacement => HasPendingReplacement
        ? (_replacement.Completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task : null;

    internal void EndReplacement(Replacement command, EditorSearchStatus status)
    {
        if (ReferenceEquals(_replacement, command)) _replacement = null;
        command.Completion?.TrySetResult(status == EditorSearchStatus.Found);
    }

    public Task<EditorSearchResult> ReplaceAsync(SearchContext context, string replacement, bool previous = false,
        CancellationToken cancellationToken = default) =>
        ReplaceDirectAsync(context, replacement, previous, false, cancellationToken);

    public Task<EditorSearchResult> ReplaceAllAsync(SearchContext context, string replacement,
        CancellationToken cancellationToken = default) =>
        ReplaceDirectAsync(context, replacement, false, true, cancellationToken);

    private async Task<EditorSearchResult> ReplaceDirectAsync(SearchContext context, string replacement, bool previous,
        bool all, CancellationToken cancellationToken)
    {
        if (!CanEdit) return SearchResult(EditorSearchStatus.ReadOnly);
        if (_replacement != null) return SearchResult(EditorSearchStatus.Stale);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var command = BeginReplacement(cancellation, all, context);
        var result = SearchResult(EditorSearchStatus.Canceled);
        try
        {
            result = await ApplyReplacementAsync(command, context, replacement, previous, cancellation.Token);
            return result;
        }
        finally { EndReplacement(command, result.Status); }
    }

    internal async Task<EditorSearchResult> ApplyReplacementAsync(Replacement command, SearchContext context,
        string replacement, bool previous, CancellationToken cancellationToken)
    {
        if (!CanEdit) return SearchResult(EditorSearchStatus.ReadOnly);
        if (context == null || string.IsNullOrEmpty(context.SearchText)) return SearchResult(EditorSearchStatus.NotFound);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_replacement, command) || !HasPendingReplacement)
            return SearchResult(EditorSearchStatus.Stale);
        // A running regex can own a read lease and advance an empty match.
        // A literal scan still depends on the original selection after every yield.
        command.OwnsSelection = context.UseRegex;
        if (command.All)
        {
            command.WriteStarted = true;
            // Only literal Replace All remaps a late selection. Regex rejects it.
            if (context.UseRegex) command.SelectionBeforeEdit = Native.SelectionRevision;
            TraceSearchStage("native");
            var outcome = await RunNativeRegexAsync(() => context.UseRegex
                ? Native.ReplaceRegexAsync(context.SearchText, context.MatchCase, replacement ?? string.Empty, 0, false, true)
                : Native.ReplaceAllLiteralAsync(context.SearchText, context.MatchCase, context.MatchWholeWord, replacement ?? string.Empty),
                cancellationToken, resumeOnOwner: !context.UseRegex, replacement: command);
            TraceSearchStage("managed");
            // Native rollback restores bytes and save point without publishing
            // inverse edits. Discard any derived state built from a prefix.
            if (!_disposed && command.Version != ContentVersion &&
                outcome.Status is EditorSearchStatus.Failed or EditorSearchStatus.ResourceLimit)
            {
                ContentVersion++;
                LeadingTextVersion++;
                _lastInsertionStart = -1;
                NotifyMarkdownReset();
                UpdateSyntaxStatus();
                QueueIndentationStatus();
                QueueLanguageDetection();
                UpdateLineNumberMargin();
                TextChanged?.Invoke(this, new Windows.UI.Xaml.RoutedEventArgs());
            }
            return outcome;
        }
        var origin = previous ? Native.SelectionEnd : Native.SelectionStart;
        var attachment = _view.DocumentAttachmentGeneration;
        EditorSearchResult result;
        if (context.UseRegex)
        {
            // A previous replacement reached the document boundary without
            // finding another match. Do not replace that empty position again.
            if (_emptySearchBoundary is { Replaced: true } && IsCurrentEmptyBoundary(context, origin))
            {
                var before = Native.SelectionRevision;
                command.SelectionBeforeEdit = before;
                var next = await FindAsync(context, previous, true, cancellationToken);
                if (next.Status != EditorSearchStatus.Found) return next;
                command.EmptyMatchAdvance = (before, Native.SelectionRevision);
                origin = previous ? Native.SelectionEnd : Native.SelectionStart;
            }
            var originalLength = Native.Length;
            var excludedEmpty = Native.SelectionStart < Native.SelectionEnd && IsCurrentEmptyBoundary(context, origin)
                ? origin : -1;
            command.WriteStarted = true;
            command.SelectionBeforeEdit = Native.SelectionRevision;
            result = await RunNativeRegexAsync(() => Native.ReplaceRegexWithEmptyExclusionAsync(context.SearchText, context.MatchCase,
                replacement ?? string.Empty, origin, previous, false, excludedEmpty), cancellationToken, replacement: command);
            if (result.Status != EditorSearchStatus.Found || _disposed || cancellationToken.IsCancellationRequested ||
                !CanEdit || attachment != _view.DocumentAttachmentGeneration || result.Revision != Native.DocumentRevision ||
                result.SelectionRevision != Native.SelectionRevision)
            {
                return result;
            }
            // The native result describes the inserted range. Recover the
            // removed byte length from the same leased document and its
            // validated commit; the native regex caps input at Int32.MaxValue.
            // A consuming match may be followed by a distinct empty match.
            var removedBytes = checked(originalLength - Native.Length + (result.End - result.Start));
            // Continue from the edit, preserving V1's selection of the
            // following/preceding match.
            var caret = previous ? result.Start : result.End;
            try
            {
                Native.SetSel(caret, caret);
                Native.ScrollCaret();
                if (removedBytes == 0)
                    RememberEmptyBoundary(context, caret, attachment, result.Revision, replaced: true);
                else _emptySearchBoundary = null;
            }
            catch (Exception error)
            {
                Infrastructure.Diagnostics.LoggingService.LogError($"[{nameof(TextEditorCore)}] Replacement caret update failed: {error.Message}");
                return result;
            }
        }
        else
        {
            ClearMarkdownSearchMatch();
            result = await FindLiteralAsync(context, origin, previous, false, command, cancellationToken);
            if (result.Status != EditorSearchStatus.Found) return result;
            cancellationToken.ThrowIfCancellationRequested();
            var start = result.Start;
            var end = result.End;
            command.WriteStarted = true;
            command.SelectionBeforeEdit = Native.SelectionRevision;
            Native.SetSel(start, end);
            TypeText(replacement ?? string.Empty);
            command.PublishedVersion = ContentVersion;
            result = SearchResult(EditorSearchStatus.Found);
            result.Start = start;
            result.End = Native.CurrentPos;
            result.MatchCount = 1;
            // A backward search starts before the inserted text, just as the
            // regex path does. Otherwise self-containing replacements repeat.
            if (previous) Native.SetSel(start, start);
            Native.ScrollCaret();
        }

        if (!_disposed) command.SelectionAfterEdit = Native.SelectionRevision;
        if (!command.SkipFollowUp && !command.SaveRequested && !_disposed && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var next = await FindAsync(context, previous, true, cancellationToken);
                command.LostFocus = next.Status is EditorSearchStatus.Stale or EditorSearchStatus.Canceled;
            }
            catch (OperationCanceledException) { /* Replacement already committed. */ }
            catch (Exception error)
            {
                Infrastructure.Diagnostics.LoggingService.LogError($"[{nameof(TextEditorCore)}] Search after replacement failed: {error.Message}");
            }
        }
        return result;
    }
}
