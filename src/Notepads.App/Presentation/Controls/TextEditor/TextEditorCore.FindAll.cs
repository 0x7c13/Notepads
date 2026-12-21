// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.FindAndReplace;
using WinUIEditor;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed record DocumentSearchRow(long Start, long End, string Label);
internal sealed record DocumentSearchResults(EditorSearchResult Summary, List<DocumentSearchRow> Rows, bool Limited,
    SearchContext Context = null);

public sealed partial class TextEditorCore
{
    internal const int MaximumSearchResults = 2000;

    internal async Task<DocumentSearchResults> FindAllAsync(SearchContext context, CancellationToken cancellation)
    {
        var rows = new List<DocumentSearchRow>();
        var summary = SearchResult(EditorSearchStatus.NotFound);
        if (!CanSelect) return new(summary, rows, false);
        if (string.IsNullOrEmpty(context?.SearchText)) return new(summary, rows, false);
        if (context.SearchText.Length > SearchPatternLimit)
            return new(SearchResult(EditorSearchStatus.ResourceLimit), rows, false);
        var revision = Native.DocumentRevision;
        var attachment = _view.DocumentAttachmentGeneration;
        var admitted = CaptureSearchAdmission();
        bool Current() => admitted() && attachment == _view.DocumentAttachmentGeneration && Native.DocumentRevision == revision;
        var watch = Stopwatch.StartNew();
        cancellation.ThrowIfCancellationRequested();
        using var literal = context.UseRegex ? null :
            Native.CreateLiteralSearch(context.SearchText, context.MatchCase, context.MatchWholeWord, false);
        long lastYield = -8;
        long position = 0;
        long excludedEmpty = -1;
        bool limited = false;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Current())
                return new(SearchResult(EditorSearchStatus.Stale), [], false);
            if (position > Native.Length) break;
            if (watch.Elapsed.TotalSeconds >= 5) { limited = true; break; }
            EditorSearchResult match;
            if (context.UseRegex)
            {
                // Use the same ICU engine, timeout and draining read lease as Find Next.
                match = await RunNativeRegexAsync(() => Native.FindRegexAsync(context.SearchText, context.MatchCase, position, false,
                    false, excludedEmpty), cancellation);
                if (!Current())
                    return new(SearchResult(EditorSearchStatus.Stale), [], false);
            }
            else
            {
                // Keep partial matches across yields, including folds spanning the slice.
                match = literal.Next(position, position == 0);
                if (match.Status == EditorSearchStatus.NotFound && match.Start < Native.Length)
                {
                    position = match.Start;
                    // Yield the first slice promptly, then coalesce cheap slices
                    // into short UI turns rather than delaying once per pattern-sized span.
                    if (watch.ElapsedMilliseconds - lastYield >= 8)
                    {
                        // Let queued input and cancellation run at normal priority
                        // before resuming. A timer can win that race on a busy UI.
                        await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { }).AsTask(cancellation);
                        lastYield = watch.ElapsedMilliseconds;
                    }
                    continue;
                }
            }
            if (match.Status != EditorSearchStatus.Found)
            {
                if (match.Status == EditorSearchStatus.NotFound) break;
                if (match.Status == EditorSearchStatus.TimedOut) { limited = true; break; }
                return new(match, [], false);
            }
            if (rows.Count == MaximumSearchResults) { limited = true; break; }
            var line = Native.LineFromPosition(match.Start);
            var snippetStart = Native.PositionFromLine(line);
            if (match.Start - snippetStart > 160) snippetStart = match.Start;
            var snippetEnd = Math.Min(Native.GetLineEndPosition(line), snippetStart + 256);
            while (snippetEnd > snippetStart && snippetEnd < Native.Length && (Native.GetCharAt(snippetEnd) & 0xc0) == 0x80) snippetEnd--;
            var snippet = ReadRange(snippetStart, snippetEnd).Replace('\0', '\u2400').Replace('\t', ' ');
            if (snippetStart != Native.PositionFromLine(line)) snippet = "…" + snippet;
            if (snippetEnd < Native.GetLineEndPosition(line)) snippet += "…";
            rows.Add(new(match.Start, match.End, $"{line + 1}: {snippet}"));
            position = match.End;
            excludedEmpty = match.Start == match.End ? position : -1;
            // Regex's excluded-empty path advances using ICU's Unicode boundaries.
            if (rows.Count % 32 == 0 || watch.ElapsedMilliseconds - lastYield >= 8)
            {
                await Task.Delay(1, cancellation);
                lastYield = watch.ElapsedMilliseconds;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        if (!Current()) return new(SearchResult(EditorSearchStatus.Stale), [], false);
        summary.Status = rows.Count == 0 ? EditorSearchStatus.NotFound : EditorSearchStatus.Found;
        summary.MatchCount = (ulong)rows.Count;
        summary.Revision = revision;
        return new(summary, rows, limited, context);
    }

    internal bool NavigateSearchResult(DocumentSearchResults results, int index)
    {
        if (!CanSelect || results.Summary.Revision != Native.DocumentRevision ||
            index < 0 || index >= results.Rows.Count) return false;
        var row = results.Rows[index];
        var attachment = _view.DocumentAttachmentGeneration;
        var revision = Native.DocumentRevision;
        var contentVersion = ContentVersion;
        Native.SetSel(row.Start, row.End);
        RevealSearchRange(row.Start, row.End);
        var prior = index == 0 ? null : results.Rows[index - 1];
        RememberSearchMatch(results.Context, row.Start, row.End, attachment, revision,
            new(prior?.End ?? 0, false, prior != null && prior.Start == prior.End ? prior.End : -1));
        PublishMarkdownSearchMatch(row.Start, row.End, attachment, revision, contentVersion);
        return true;
    }
}
