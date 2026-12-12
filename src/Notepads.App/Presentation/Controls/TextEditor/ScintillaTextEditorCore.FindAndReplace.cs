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
        var selection = HasSelection;
        var start = selection ? Native.SelectionStart : Native.WordStartPosition(Native.CurrentPos, true);
        var end = selection ? Native.SelectionEnd : Native.WordEndPosition(Native.CurrentPos, true);
        // Check before reading: the native regex rejects longer patterns, and a
        // range's UTF-8 bytes never undercount its UTF-16 units.
        if (end - start > SearchPatternLimit) return string.Empty;
        var text = ReadRange(start, end);
        if (selection) text = text.Trim();
        return text.Contains("\r") ? string.Empty : text;
    }

    // A temporary input fence or unload revokes an outstanding command
    // even if the editor is enabled and attached again before it resumes.
    internal Func<bool> CaptureSearchAdmission()
    {
        var owner = CaptureOwnerCommandAdmission?.Invoke();
        var disable = _inputDisableState.Generation;
        var input = _inputDisableGeneration;
        var load = _loadGeneration;
        var loaded = IsLoaded;
        return () => CanSelect && _inputDisableState.Generation == disable && _inputDisableGeneration == input &&
            _loadGeneration == load && (!loaded || IsLoaded) && owner?.Invoke() != false;
    }

    private async Task<EditorSearchResult> FindLiteralAsync(SearchContext context, long origin, bool previous,
        bool wrap, bool editing, CancellationToken cancellation)
    {
        var attachment = _view.DocumentAttachmentGeneration;
        var revision = Native.DocumentRevision;
        var selection = Native.SelectionRevision;
        var content = ContentVersion;
        var admitted = CaptureSearchAdmission();
        var length = Native.Length;
        var watch = Stopwatch.StartNew();
        cancellation.ThrowIfCancellationRequested();
        using var search = await Native.CreateLiteralSearchAsync(context.SearchText, context.MatchCase, context.MatchWholeWord, previous).AsTask(cancellation);
        var firstTurn = true;
        var cursor = origin;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!admitted() || (editing && !CanEdit) || attachment != _view.DocumentAttachmentGeneration ||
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
                firstTurn = false;
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { }).AsTask(cancellation);
                watch.Restart();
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
            result = await FindLiteralAsync(context, origin, previous, !stopAtBoundary, false, cancellationToken);
        }

        if (result.Status != EditorSearchStatus.Found) return result;
        if (!CanSelect || cancellationToken.IsCancellationRequested ||
            attachment != _view.DocumentAttachmentGeneration || revision != Native.DocumentRevision ||
            contentVersion != ContentVersion || selectionRevision != Native.SelectionRevision)
            return SearchResult(EditorSearchStatus.Stale);
        Native.SetSel(result.Start, result.End);
        Native.ScrollCaret();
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
    internal sealed record Replacement(long Version, ulong Attachment, ulong Selection, CancellationTokenSource Cancellation)
    {
        internal bool LostFocus { get; set; }
    }

    private Replacement _replacement;
    internal bool HasPendingReplacement => _replacement is { Cancellation.IsCancellationRequested: false } pending &&
        pending.Version == ContentVersion;

    internal Replacement BeginReplacement(CancellationTokenSource cancellation) =>
        _replacement = new(ContentVersion, _view.DocumentAttachmentGeneration, Native.SelectionRevision, cancellation);

    internal void EndReplacement(Replacement command)
    {
        if (ReferenceEquals(_replacement, command)) _replacement = null;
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
        var command = BeginReplacement(cancellation);
        try { return await ApplyReplacementAsync(command, context, replacement, previous, all, cancellation.Token); }
        finally { EndReplacement(command); }
    }

    internal async Task<EditorSearchResult> ApplyReplacementAsync(Replacement command, SearchContext context,
        string replacement, bool previous, bool all, CancellationToken cancellationToken)
    {
        if (!CanEdit) return SearchResult(EditorSearchStatus.ReadOnly);
        if (context == null || string.IsNullOrEmpty(context.SearchText)) return SearchResult(EditorSearchStatus.NotFound);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_replacement, command) || !HasPendingReplacement ||
            command.Attachment != _view.DocumentAttachmentGeneration || (!all && command.Selection != Native.SelectionRevision))
            return SearchResult(EditorSearchStatus.Stale);
        if (all)
        {
            var outcome = await RunNativeRegexAsync(() => context.UseRegex
                ? Native.ReplaceRegexAsync(context.SearchText, context.MatchCase, replacement ?? string.Empty, 0, false, true)
                : Native.ReplaceAllLiteralAsync(context.SearchText, context.MatchCase, context.MatchWholeWord, replacement ?? string.Empty),
                cancellationToken);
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
                var next = await FindAsync(context, previous, true, cancellationToken);
                if (next.Status != EditorSearchStatus.Found) return next;
                origin = previous ? Native.SelectionEnd : Native.SelectionStart;
            }
            var originalLength = Native.Length;
            var excludedEmpty = Native.SelectionStart < Native.SelectionEnd && IsCurrentEmptyBoundary(context, origin)
                ? origin : -1;
            result = await RunNativeRegexAsync(() => Native.ReplaceRegexWithEmptyExclusionAsync(context.SearchText, context.MatchCase,
                replacement ?? string.Empty, origin, previous, false, excludedEmpty), cancellationToken);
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
            result = await FindLiteralAsync(context, origin, previous, false, true, cancellationToken);
            if (result.Status != EditorSearchStatus.Found) return result;
            cancellationToken.ThrowIfCancellationRequested();
            var start = result.Start;
            var end = result.End;
            Native.SetSel(start, end);
            TypeText(replacement ?? string.Empty);
            result = SearchResult(EditorSearchStatus.Found);
            result.Start = start;
            result.End = Native.CurrentPos;
            result.MatchCount = 1;
            // A backward search starts before the inserted text, just as the
            // regex path does. Otherwise self-containing replacements repeat.
            if (previous) Native.SetSel(start, start);
            Native.ScrollCaret();
        }

        if (!_disposed && !cancellationToken.IsCancellationRequested)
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
