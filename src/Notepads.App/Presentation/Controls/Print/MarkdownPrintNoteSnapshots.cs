// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Storage;
using NoteOrigin = Notepads.Presentation.Controls.Markdown.MarkdownNoteSource.NoteOrigin;
using static Notepads.Presentation.Controls.Markdown.MarkdownNoteSource;

namespace Notepads.Presentation.Controls.Print;

internal sealed partial class MarkdownPrintNoteSnapshots : IAsyncDisposable
{
    internal sealed record Note(NoteOrigin Origin, DocumentBaseline Baseline);

    private readonly Dictionary<NoteOrigin, (Note Note, bool OwnsBaseline)> _notes = new();
    private readonly Dictionary<string, DocumentBaseline> _paths = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Left, string Right), bool> _caseMatches = new();

    internal async ValueTask<bool> SameFileAsync(NoteOrigin left, NoteOrigin right, CancellationToken cancellation)
    {
        if (!SameNoteFile(left, right))
            return false;

        var leftPath = left.DocumentPath;
        var rightPath = right.DocumentPath;
        if (string.Equals(leftPath, rightPath, StringComparison.Ordinal) ||
            !string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase))
            return true;

        // Keep proven case-only identity across reflow and equivalent origins.
        // Each path still matches ordinally, including on case-sensitive NTFS.
        var qualified = Path.IsPathFullyQualified(leftPath) && Path.IsPathFullyQualified(rightPath);
        if (qualified && (_caseMatches.TryGetValue((leftPath, rightPath), out var same) ||
            _caseMatches.TryGetValue((rightPath, leftPath), out same)))
            return same;

        var verified = await ProveNoteFileIdentityAsync(left, right, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (qualified && verified is { } matches && leftPath == left.DocumentPath && rightPath == right.DocumentPath)
            _caseMatches.Add((leftPath, rightPath), matches);
        return verified ?? true;
    }

    internal Note Find(NoteOrigin requested, out string path)
    {
        path = null;
        // Once seen, an origin keeps its snapshot even if its grant moves.
        if (_notes.TryGetValue(requested, out var entry))
            return entry.Note;

        var documentPath = requested.DocumentPath;
        if (string.IsNullOrEmpty(documentPath) || !Path.IsPathFullyQualified(documentPath))
            return null;
        path = documentPath;
        if (!_paths.TryGetValue(path, out var baseline))
            return null;

        // Print All shares captured text for identical paths, but each root
        // still supplies its own grant for the note's relative resources.
        var note = new Note(requested, baseline);
        _notes.Add(requested, (note, false));
        return note;
    }

    internal async Task<Note> CaptureAsync(NoteOrigin requested, string path, NoteOrigin resolved, DocumentBaseline baseline)
    {
        var note = new Note(resolved, baseline.Retain());
        var indexed = false;
        try
        {
            if (path != null && string.Equals(path, requested.DocumentPath, StringComparison.Ordinal))
                indexed = _paths.TryAdd(path, note.Baseline);
            _notes.Add(requested, (note, true));
        }
        catch
        {
            if (indexed)
                _paths.Remove(path);
            await note.Baseline.DisposeAsync();
            throw;
        }
        return note;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (note, ownsBaseline) in _notes.Values)
        {
            if (!ownsBaseline)
                continue;
            OnReleasingBaseline(note.Baseline.File?.Path);
            await note.Baseline.DisposeAsync();
        }
        _notes.Clear();
        _paths.Clear();
        _caseMatches.Clear();
    }

    static partial void OnReleasingBaseline(string path);
}
