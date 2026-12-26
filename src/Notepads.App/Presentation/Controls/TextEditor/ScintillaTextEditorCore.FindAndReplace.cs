// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.FindAndReplace;
using Windows.Foundation;
using WinUIEditor;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    // Mirrors the native MaximumRegexInput (NativeRegex.h).
    internal const long SearchPatternLimit = 32 * 1024;
    private readonly record struct RegexSearchPass(long Origin, bool Previous, long ExcludedEmpty);
    private readonly record struct RegexMatchState(string Pattern, bool MatchCase, long Start, long End,
        ulong Attachment, ulong Revision, ulong SelectionRevision, RegexSearchPass Pass, bool Replaced);
    private RegexMatchState? _regexMatch;

    private bool IsCurrentSearchMatch(SearchContext context) =>
        _regexMatch is { } match && match.Pattern == context.SearchText && match.MatchCase == context.MatchCase &&
        match.Attachment == _view.DocumentAttachmentGeneration && match.Revision == Native.DocumentRevision &&
        match.SelectionRevision == Native.SelectionRevision &&
        match.Start == Native.SelectionStart && match.End == Native.SelectionEnd;

    private void RememberSearchMatch(SearchContext context, long start, long end, ulong attachment, ulong revision,
        RegexSearchPass pass = default, bool replaced = false) =>
        _regexMatch = context?.UseRegex == true
            ? new(context.SearchText, context.MatchCase, start, end, attachment, revision, Native.SelectionRevision, pass, replaced)
            : null;

    public string GetSearchString()
    {
        // Bound native word traversal itself, including long Unicode words.
        // Materializing a selection is safe only after the byte limit check.
        string text;
        if (HasSelection)
        {
            // The bounding span of a visual rectangle can contain unselected text.
            if (Native.SelectionIsRectangle && Native.Selections != 1) return string.Empty;
            var start = Native.SelectionStart;
            var end = Native.SelectionEnd;
            if (end - start > SearchPatternLimit) return string.Empty;
            text = ReadRange(start, end).Trim();
        }
        else text = Native.GetSearchWord((int)SearchPatternLimit);
        return text.Contains("\r") ? string.Empty : text;
    }

    // An admitted Undo belongs to the document even when a tab switch hides
    // its view. Keep all input fences; navigation still requires the same view.
    internal Func<bool> CaptureSearchAdmission(Replacement write = null, bool forUndo = false)
    {
        var owner = CaptureOwnerCommandAdmission?.Invoke();
        // Capture the outer input generation for this command. An Undo may
        // arrive after input was disabled and restored during the search.
        var document = write?.CaptureDocumentAdmission?.Invoke();
        var disable = _inputDisableState.Generation;
        var input = _inputDisableGeneration;
        var load = _loadGeneration;
        var loaded = IsLoaded;
        return () => CanSelect && _inputDisableState.Generation == disable && _inputDisableGeneration == input &&
            ((forUndo ? document != null : write?.CanLeaveView == true) ? document?.Invoke() != false :
                _loadGeneration == load && (!loaded || IsLoaded) && owner?.Invoke() != false);
    }

    partial void TraceSearchStage(string stage);

    private Action _afterFindReflow;

    internal void AfterFindReflow(Action callback)
    {
        if (callback == null)
        {
            if (_afterFindReflow != null) Native.Painted -= OnFindReflowPainted;
        }
        else if (_disposed) return;
        else if (_afterFindReflow == null) Native.Painted += OnFindReflowPainted;
        _afterFindReflow = callback;
    }

    private void OnFindReflowPainted(Editor sender, PaintedEventArgs args)
    {
        var callback = _afterFindReflow;
        AfterFindReflow(null);
        callback?.Invoke();
    }

    // Native points include scrolling and the gutter, but are in physical
    // pixels relative to the text view. Compare in the editor's XAML space.
    internal Rect SearchSelectionBounds()
    {
        var start = Native.SelectionStart;
        var end = Native.SelectionEnd;
        var line = Native.LineFromPosition(start);
        var endLine = end == start ? line : Native.LineFromPosition(end);
        var sameLine = endLine == line;
        var height = GetSingleLineHeight() / _dpiScale;
        // PointYFromPosition also shapes the entire line for X. Without
        // wrapping the display row alone determines Y, even for an
        // offscreen endpoint of a selection spanning a very long line.
        double y, endY;
        if (Native.WrapMode == Wrap.None)
        {
            var top = Native.FirstVisibleLine;
            var offset = Math.Round(_view.DisplayVerticalOffset * _dpiScale,
                MidpointRounding.AwayFromZero) / _dpiScale;
            y = (Native.VisibleFromDocLine(line) - top) * height - offset;
            endY = sameLine ? y : (Native.VisibleFromDocLine(endLine) - top) * height - offset;
        }
        else
        {
            y = Native.PointYFromPosition(start) / _dpiScale;
            endY = start == end ? y : Native.PointYFromPosition(end) / _dpiScale;
        }
        if (y != endY)
            return new Rect(0, Padding.Top + Math.Min(y, endY), ActualWidth, Math.Abs(endY - y) + height);

        // A mixed-direction selection can have discontiguous visual runs.
        // For long lines avoid multiple layout requests and a linear scan.
        if (end != start)
        {
            var first = Native.PositionFromLine(line);
            var last = Native.GetLineEndPosition(line);
            if (!sameLine || RightToLeftReadingOrder || last - first >= 64 * 1024 ||
                (Native.CountCharacters(first, last) != last - first &&
                 (last - first > 4096 || !SimpleLeftToRightLine(Native.GetLine(line)))))
                return new Rect(0, Padding.Top + y, ActualWidth, height);
        }
        var x = Native.PointXFromPosition(start) / _dpiScale;
        var endX = end == start ? x : Native.PointXFromPosition(end) / _dpiScale;
        return new Rect(Math.Min(x, endX), Padding.Top + y, Math.Max(1, Math.Abs(endX - x)), height);
    }

    // Common LTR scripts keep the usual endpoint geometry. Leave direction
    // controls, supplementary scripts and other uncertain lines conservative.
    internal static bool SimpleLeftToRightLine(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (c is not (<= '\u058F' or >= '\u0900' and <= '\u1FFF' or
                >= '\u2E80' and <= '\uD7FF' or >= '\uFF01' and <= '\uFFEF')) return false;
        return true;
    }

    private void RevealSearchRange(long start, long end)
    {
        // SetSel already reveals the active end. Keep that end primary for
        // oversized matches, but include the anchor when scrolling back.
        if (start == end) return;
        if (Native.WrapMode == Wrap.None)
        {
            var last = Native.LineFromPosition(end);
            var first = Native.LineFromPosition(start);
            // The start of an oversized multiline match cannot be shown
            // with its end. Its X coordinate can pan a short final line
            // entirely out of view. Reveal the selected final line instead.
            if (first != last && Native.VisibleFromDocLine(last) - Native.VisibleFromDocLine(first) >= Native.LinesOnScreen)
                start = Native.PositionFromLine(last);
        }
        if (start != end) Native.ScrollRange(end, start);
    }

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
            excludedEmpty = Native.SelectionStart == Native.SelectionEnd && IsCurrentSearchMatch(context) ? origin : -1;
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
        RevealSearchRange(result.Start, result.End);
        TraceSearchStage("selected");
        // A wrapped search ran a second pass from the opposite document edge.
        var wrapped = previous ? result.End > origin : result.Start < origin;
        var matchOrigin = wrapped ? (previous ? Native.Length : 0) : origin;
        RememberSearchMatch(context, result.Start, result.End, attachment, revision,
            new(matchOrigin, previous, excludedEmpty));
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
        internal ulong? SelectionAfterPositioning { get; set; }
        internal (ulong Before, ulong After)? EmptyMatchAdvance { get; set; }
        internal bool RegexActive { get; set; }
        internal DeferredUndo Undo { get; set; }
        internal bool LostFocus { get; set; }
        internal bool SkipFollowUp { get; set; }
        internal bool SaveRequested { get; set; }
        internal bool Literal { get; init; }
        internal Func<Func<bool>> CaptureDocumentAdmission { get; init; }
        internal bool CanLeaveView => All || (Literal && SaveRequested);
    }

    internal sealed record DeferredUndo(int Position, long Version, ulong Revision, Func<bool> Admitted)
    {
        internal long? AppliedVersion { get; set; }
        internal ulong SelectionBeforeUndo { get; set; }
        internal ulong SelectionAfterUndo { get; set; }
    }

    private Replacement _replacement;
    internal bool HasPendingReplacementUndo => _replacement?.Undo != null;
    internal bool HasPendingReplacement => HasPendingReplacementUndo ||
        _replacement is { Cancellation.IsCancellationRequested: false, PublishedVersion: null } pending &&
        !_disposed && pending.Version == ContentVersion && pending.Attachment == _view.DocumentAttachmentGeneration &&
        // A regex preflight for an empty match also depends on its starting
        // selection. Only a successful advance can establish a new origin.
        (pending.SelectionBeforeEdit is { } before
            ? before == Native.SelectionRevision
            : pending.All || pending.Selection == Native.SelectionRevision);

    internal ulong SearchSelectionRevision => Native.SelectionRevision;
    internal (ulong Attachment, long Version, ulong Selection) SearchOrigin =>
        (_view.DocumentAttachmentGeneration, ContentVersion, Native.SelectionRevision);
    internal bool HasDocumentReplacement => _replacement is { CanLeaveView: true, Undo: null } && HasPendingReplacement;
    // The native write releases its lease before the managed continuation
    // positions the caret. Undo already owns real history at this point, but
    // a new search must not cancel the move or reuse the pre-edit origin.
    private bool AwaitingRegexCaret => _replacement is
        { All: false, Literal: false, WriteStarted: true, SelectionAfterPositioning: null,
            Cancellation.IsCancellationRequested: false } command &&
        (command.Version != ContentVersion || command.PublishedVersion != null);

    internal bool HasUnsettledReplacement => HasPendingReplacement || AwaitingRegexCaret;
    internal bool HasReplacementFollowUp => _replacement is { All: false, SelectionAfterPositioning: not null };

    internal bool KeepReplacementOnViewExit() => KeepPublishedRegexCaret() || HasDocumentReplacement;

    internal bool KeepPublishedRegexCaret()
    {
        if (!AwaitingRegexCaret) return false;
        // The write already happened. Finish its caret and empty-match
        // bookkeeping without starting a search after dismissal.
        _replacement.SkipFollowUp = true;
        return true;
    }

    internal void SkipReplacementFollowUp()
    {
        if (HasUnsettledReplacement) _replacement.SkipFollowUp = true;
    }

    internal Func<bool> CaptureNavigationAfterReplacement()
    {
        var command = _replacement;
        var undo = command.Undo;
        var waitingForUndo = undo is { AppliedVersion: null };
        var waitingForCaret = AwaitingRegexCaret;
        var version = ContentVersion;
        var selection = Native.SelectionRevision;
        var admitted = CaptureSearchAdmission();
        command.SkipFollowUp = true;
        return () =>
        {
            if (!admitted() || command.Attachment != _view.DocumentAttachmentGeneration) return false;
            // Only the Undo itself may move the caret while navigation waits.
            if (undo != null)
                return undo.AppliedVersion == ContentVersion && (waitingForUndo
                    ? selection == undo.SelectionBeforeUndo && undo.SelectionAfterUndo == Native.SelectionRevision
                    : selection == Native.SelectionRevision);
            // A user move or edit before F3 can invalidate the automatic
            // positioning. In that case only the origin at F3 is authoritative.
            if (waitingForCaret && command.SelectionAfterPositioning == null)
                return version == ContentVersion && selection == Native.SelectionRevision;
            if (ContentVersion != (command.PublishedVersion ?? command.Version)) return false;
            // A second zero-width Replace can first select a match in the
            // opposite direction. Only that verified transition is internal.
            var expected = command.EmptyMatchAdvance is { } move && selection == move.Before ? move.After : selection;
            if (command.PublishedVersion == null) return expected == Native.SelectionRevision;
            // Navigation requested after publication observed the native
            // selection, not the selection from before the edit.
            return expected == (waitingForCaret ? command.SelectionAfterEdit : command.SelectionBeforeEdit) &&
                (command.SelectionAfterPositioning ?? command.SelectionAfterEdit) == Native.SelectionRevision;
        };
    }

    // A save may arrive either before publication or during the subsequent
    // Find. Only the former may advance from its original version to the edit.
    internal Func<bool> CaptureReplacementSaveBoundary()
    {
        if (_replacement is not { } command) return null;
        // Save after Undo owns only the version produced by that Undo.
        // In particular a rejected Undo cannot authorize saving the replacement.
        if (command.Undo is { } undo)
            return () => !_disposed && command.Attachment == _view.DocumentAttachmentGeneration &&
                undo.AppliedVersion == ContentVersion;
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
        Func<Func<bool>> captureDocumentAdmission = null) =>
        _replacement = new(ContentVersion, _view.DocumentAttachmentGeneration, Native.SelectionRevision, all, cancellation)
        {
            Literal = context?.UseRegex == false,
            CaptureDocumentAdmission = captureDocumentAdmission
        };

    private Task<bool> ReplacementCompletion =>
        (_replacement.Completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    internal Task<bool> PendingReplacement => HasPendingReplacement ? ReplacementCompletion : null;
    internal Task<bool> UnsettledReplacement => HasUnsettledReplacement ? ReplacementCompletion : null;

    internal void EndReplacement(Replacement command, EditorSearchStatus status)
    {
        if (ReferenceEquals(_replacement, command)) _replacement = null;
        command.Completion?.TrySetResult(command.Undo is { } undo ? undo.AppliedVersion != null : status == EditorSearchStatus.Found);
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
        if (_replacement != null || IsTransformingLines) return SearchResult(EditorSearchStatus.Stale);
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
        if (command.All)
        {
            command.WriteStarted = true;
            // Only literal Replace All remaps a late selection. Regex rejects it.
            if (context.UseRegex) command.SelectionBeforeEdit = Native.SelectionRevision;
            TraceSearchStage("native");
            var replacing = RunNativeRegexAsync(() => context.UseRegex
                ? Native.ReplaceRegexAsync(context.SearchText, context.MatchCase, replacement ?? string.Empty, 0, false, true)
                : Native.ReplaceAllLiteralAsync(context.SearchText, context.MatchCase, context.MatchWholeWord, replacement ?? string.Empty),
                cancellationToken, resumeOnOwner: !context.UseRegex, replacement: command);
            var outcome = context.UseRegex ? await AwaitReplacementRegexAsync(command, replacing) : await replacing;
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
            if (_regexMatch is { Replaced: true } && IsCurrentSearchMatch(context))
            {
                var before = Native.SelectionRevision;
                command.SelectionBeforeEdit = before;
                var next = await AwaitReplacementRegexAsync(command, FindAsync(context, previous, true, cancellationToken));
                if (next.Status != EditorSearchStatus.Found) return next;
                command.EmptyMatchAdvance = (before, Native.SelectionRevision);
                command.SelectionBeforeEdit = Native.SelectionRevision;
                origin = previous ? Native.SelectionEnd : Native.SelectionStart;
            }
            var originalLength = Native.Length;
            // Reproduce the search that selected this exact range. Reversing a
            // greedy scan can otherwise consume text outside the highlight.
            // The requested direction still governs the follow-up Find.
            var pass = _regexMatch is { Replaced: false } match && IsCurrentSearchMatch(context)
                ? match.Pass : new RegexSearchPass(origin, previous, -1);
            command.WriteStarted = true;
            command.SelectionBeforeEdit = Native.SelectionRevision;
            var replacing = RunNativeRegexAsync(() => Native.ReplaceRegexWithEmptyExclusionAsync(context.SearchText, context.MatchCase,
                replacement ?? string.Empty, pass.Origin, pass.Previous, false, pass.ExcludedEmpty), cancellationToken, replacement: command);
            result = await AwaitReplacementRegexAsync(command, replacing);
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
                    RememberSearchMatch(context, caret, caret, attachment, result.Revision, replaced: true);
                else _regexMatch = null;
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
            if (!CanEdit) return SearchResult(EditorSearchStatus.ReadOnly);
            var start = result.Start;
            var end = result.End;
            command.WriteStarted = true;
            command.SelectionBeforeEdit = Native.SelectionRevision;
            Native.SetSel(start, end);
            if (!TryTypeText(replacement ?? string.Empty, notifyOnFailure: false))
                return SearchResult(EditorSearchStatus.ResourceLimit);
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

        if (!_disposed) command.SelectionAfterPositioning = Native.SelectionRevision;
        if (!command.SkipFollowUp && !command.SaveRequested && !_disposed && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var finding = FindAsync(context, previous, true, cancellationToken);
                var next = context.UseRegex ? await AwaitReplacementRegexAsync(command, finding, followUp: true) : await finding;
                command.LostFocus = next.Status is EditorSearchStatus.Stale or EditorSearchStatus.Canceled;
            }
            catch (OperationCanceledException) { /* Replacement already committed. */ }
            catch (Exception error)
            {
                Infrastructure.Diagnostics.LoggingService.LogError($"[{nameof(TextEditorCore)}] Search after replacement failed: {error.Message}");
            }
            if (command.Undo?.AppliedVersion != null) return SearchResult(EditorSearchStatus.Canceled);
        }
        return result;
    }

    private async Task<EditorSearchResult> AwaitReplacementRegexAsync(Replacement command,
        Task<EditorSearchResult> operation, bool followUp = false)
    {
        command.RegexActive = true;
        try
        {
            if (followUp) TraceSearchStage("regex-follow-up");
            return await operation;
        }
        finally
        {
            // The native operation drains its lease even on cancellation. Complete Undo
            // inside the document operation, ahead of any later queued save.
            command.RegexActive = false;
            if (command.Undo is { } undo && !_disposed && undo.Admitted() && CanEdit &&
                command.Attachment == _view.DocumentAttachmentGeneration && undo.Version == ContentVersion &&
                undo.Revision == Native.DocumentRevision && undo.Position == Native.UndoCurrent && Native.CanUndo())
            {
                undo.SelectionBeforeUndo = Native.SelectionRevision;
                Native.Undo();
                if (Native.UndoCurrent < undo.Position)
                {
                    undo.SelectionAfterUndo = Native.SelectionRevision;
                    undo.AppliedVersion = ContentVersion;
                }
            }
        }
    }
}
