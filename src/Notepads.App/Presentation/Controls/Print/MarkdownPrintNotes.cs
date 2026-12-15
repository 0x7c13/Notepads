// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Threading;
using Notepads.Markdown;
using Notepads.Presentation.Controls.Markdown;
using Windows.Storage;
using NoteOrigin = Notepads.Presentation.Controls.Markdown.MarkdownNoteSource.NoteOrigin;
using static Notepads.Presentation.Controls.Markdown.MarkdownNoteSource;

namespace Notepads.Presentation.Controls.Print;

internal sealed partial class MarkdownPrintNotes : IAsyncDisposable
{
    private const int MaximumDepth = 3;
    private const int MaximumMounted = 8;
    private const long MaximumSourceBytes = 12 * 1024 * 1024;

    private sealed record Branch(MarkdownView View, NoteOrigin Origin, byte[] Source,
        Branch Parent = null, string Heading = null, MarkdownImageProvider Images = null)
    {
        public Dictionary<uint, Note> Notes { get; } = new();
    }

    private sealed record Note(MarkdownSelection Identity, Branch Child);

    private readonly Branch _root;
    private readonly MarkdownTheme _theme;
    private readonly MarkdownExtensions _extensions;
    private readonly MarkdownPrintNoteSnapshots _snapshots;
    private readonly List<Task> _retiredImages = new();
    private int _mounted;
    private long _sourceBytes;

    internal MarkdownPrintNotes(MarkdownView view, StorageFile file, byte[] source,
        MarkdownTheme theme, MarkdownExtensions extensions, MarkdownPrintNoteSnapshots snapshots)
    {
        _root = new Branch(view, new NoteOrigin(file), source);
        _theme = theme;
        _extensions = extensions;
        _snapshots = snapshots;
    }

    // Preparing another note after a mount must use the latest paper layout.
    internal Task<bool> UpdateVisibleAsync(double top, double height, CancellationToken token) =>
        UpdateVisibleAsync(_root, 0, top, height, token);

    private async Task<bool> UpdateVisibleAsync(Branch branch, int depth, double top, double height,
        CancellationToken token)
    {
        if (depth == MaximumDepth)
            return false;
        token.ThrowIfCancellationRequested();
        var identity = branch.View.GetSelection();
        if (!identity.IsAvailable)
            return true;

        var visible = branch.View.GetPrintNoteEmbeds(top, height, out var bottom);
        if (visible == null)
            return true;
        var changed = false;
        foreach (var id in branch.Notes.Keys.Where(id => !visible.Any(slot => slot.ObjectId == id)).ToArray())
        {
            Retire(branch, id);
            changed = true;
        }
        foreach (var slot in visible)
        {
            token.ThrowIfCancellationRequested();
            if (branch.Notes.TryGetValue(slot.ObjectId, out var note))
            {
                if (note.Child != null)
                {
                    var childTop = Math.Max(0, top - slot.Bounds.Y);
                    var childBottom = Math.Min(slot.Bounds.Height, bottom - slot.Bounds.Y);
                    if (childBottom > childTop &&
                        await UpdateVisibleAsync(note.Child, depth + 1, childTop, childBottom - childTop, token))
                        return true;
                }
                continue;
            }
            if (_mounted == MaximumMounted)
                continue;

            var result = await TryMountAsync(branch, identity, slot, top, height, token);
            if (result != null)
                branch.Notes.Add(slot.ObjectId, result);
            return true;
        }
        return changed;
    }

    private async Task<Note> TryMountAsync(Branch branch, MarkdownSelection identity, MarkdownNoteEmbedSlot slot,
        double top, double height, CancellationToken token)
    {
        var target = slot.Target;
        var hash = target.IndexOf('#');
        var path = (hash < 0 ? target : target[..hash]).Trim();
        var heading = hash < 0 ? null : target[(hash + 1)..].Trim();
        if (heading?.Length == 0)
            heading = null;

        var origin = branch.Origin;
        if (path.Length != 0)
        {
            if (origin.Grant == null || GetRelativeNotePath(origin.RelativePath, path) is not { } relative)
                return new Note(identity, null);
            origin = new NoteOrigin(origin.Grant, relative);
        }
        byte[] source;
        try
        {
            var sameFile = await _snapshots.SameFileAsync(branch.Origin, origin, token);
            if (await IsCycleAsync(branch, origin, heading, token, sameFile))
                return new Note(identity, null);
            if (sameFile)
            {
                source = branch.Source;
            }
            else
            {
                var captured = _snapshots.Find(origin, out var pathKey);
                if (captured == null)
                {
                    // Lookup by the requested origin before resolving it again. The
                    // original may have moved since it first contributed to a page.
                    var (resolved, snapshot) = await DecodeNoteAsync(origin, token, preserveRelativeOrigin: true);
                    if (snapshot == null)
                        return new Note(identity, null);
                    await using var decoded = snapshot;
                    if (decoded.Baseline.ByteLength > MaximumSourceBytes - _sourceBytes ||
                        (resolved != origin && await IsCycleAsync(branch, resolved, heading, token)))
                        return new Note(identity, null);
                    captured = await _snapshots.CaptureAsync(origin, pathKey, resolved, decoded.Baseline);
                }
                else if (captured.Origin != origin && await IsCycleAsync(branch, captured.Origin, heading, token))
                    return new Note(identity, null);

                origin = captured.Origin;
                if (captured.Baseline.ByteLength > MaximumSourceBytes - _sourceBytes)
                    return new Note(identity, null);
                source = new byte[checked((int)captured.Baseline.ByteLength)];
                using var stream = await captured.Baseline.OpenReadStreamAsync(token);
                await stream.ReadExactlyAsync(source, token);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or COMException or
            UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            token.ThrowIfCancellationRequested();
            return new Note(identity, null);
        }

        if (source.LongLength > MaximumSourceBytes - _sourceBytes)
            return new Note(identity, null);
        token.ThrowIfCancellationRequested();
        var current = branch.View.GetPrintNoteEmbeds(top, height, out _);
        if (current == null || !current.Any(candidate => candidate.ObjectId == slot.ObjectId))
            return null;

        var child = new MarkdownView { IsHitTestVisible = false, IsTabStop = false };
        child.ConfigureForPrinting();
        child.SetTheme(_theme);
        if (!branch.View.SetNoteEmbedChild(identity.DocumentId, identity.Revision, identity.TextGeneration, slot.ObjectId, child))
            return null; // The parent can be fitting a new frame while I/O was in flight.

        MarkdownImageProvider images = null;
        var keep = false;
        try
        {
            images = new MarkdownImageProvider(origin.Grant, origin.RelativePath);
            if (heading != null)
                child.RestrictNoteEmbedToHeading(heading);
            child.SetImageProvider(images, 1);
            var update = await child.SetDocumentWithExtensionsAsync(Guid.NewGuid(), 1, source, _extensions)
                .AsCompletionTask(token);
            token.ThrowIfCancellationRequested();
            if (update.Status == DocumentUpdateStatus.NotLoaded)
                return null;
            if (update.Status != DocumentUpdateStatus.Ready)
                return new Note(identity, null);
            _mounted++;
            _sourceBytes += source.LongLength;
            keep = true;
            return new Note(identity, new Branch(child, origin, source, branch, heading, images));
        }
        finally
        {
            if (!keep)
                Detach(branch, identity, slot.ObjectId, child, images);
        }
    }

    private async ValueTask<bool> IsCycleAsync(Branch branch, NoteOrigin origin, string heading,
        CancellationToken token, bool? currentMatch = null)
    {
        var sameFile = currentMatch ?? await _snapshots.SameFileAsync(branch.Origin, origin, token);
        var localSection = heading != null && sameFile;
        for (var parent = branch; parent != null; parent = parent.Parent)
            if ((!localSection || string.Equals(heading, parent.Heading, StringComparison.OrdinalIgnoreCase)) &&
                (ReferenceEquals(parent, branch) ? sameFile : await _snapshots.SameFileAsync(parent.Origin, origin, token)))
                return true;
        return false;
    }

    private void Retire(Branch branch, uint id)
    {
        if (!branch.Notes.Remove(id, out var note) || note.Child == null)
            return;
        RetireChildren(note.Child);
        _sourceBytes -= note.Child.Source.LongLength;
        _mounted--;
        Detach(branch, note.Identity, id, note.Child.View, note.Child.Images);
    }

    private void RetireChildren(Branch branch)
    {
        foreach (var id in branch.Notes.Keys.ToArray())
            Retire(branch, id);
    }

    private void Detach(Branch branch, MarkdownSelection identity, uint id, MarkdownView child,
        MarkdownImageProvider images)
    {
        try
        {
            child.Cancel();
            child.SetImageProvider(null, 2);
        }
        finally
        {
            try { branch.View.SetNoteEmbedChild(identity.DocumentId, identity.Revision, identity.TextGeneration, id, null); }
            finally
            {
                if (images != null)
                {
                    try { images.Dispose(); }
                    finally
                    {
                        _retiredImages.RemoveAll(task => task.IsCompletedSuccessfully);
                        if (!images.Completion.IsCompletedSuccessfully)
                            _retiredImages.Add(images.Completion);
                    }
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { RetireChildren(_root); }
        finally { await Task.WhenAll(_retiredImages); }
    }
}
