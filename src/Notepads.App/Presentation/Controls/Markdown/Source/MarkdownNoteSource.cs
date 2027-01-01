// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.IO;
using Notepads.Infrastructure.DocumentAssets;
using Notepads.Infrastructure.Storage;
using Notepads.Infrastructure.Threading;
using Windows.Storage;

namespace Notepads.Presentation.Controls.Markdown;

internal static class MarkdownNoteSource
{
    // For a brokered note, Grant stays the original StorageFile and RelativePath identifies the child.
    internal readonly record struct NoteOrigin(StorageFile Grant, string RelativePath = null)
    {
        public string DocumentPath
        {
            get
            {
                var path = Grant?.Path;
                return string.IsNullOrEmpty(path) || RelativePath == null ? path :
                    Path.Combine(Path.GetDirectoryName(path), RelativePath);
            }
        }
    }

    internal static string GetRelativeNotePath(string originPath, string target)
    {
        if (Path.IsPathRooted(target) || target.Contains(':')) return null;
        var parts = target.Replace('/', '\\').Split('\\');
        if (parts[^1] == "." ||
            parts.Any(part => part != "." && (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' '))))
            return null;
        var relative = string.Join('\\', parts.Where(part => part != "."));
        if (DocumentLanguages.Detect(relative, default).Id != "markdown") relative += ".md";
        return originPath == null ? relative : Path.Combine(Path.GetDirectoryName(originPath), relative);
    }

    internal static async Task<(NoteOrigin Origin, DocumentSnapshot Snapshot)> DecodeNoteAsync(
        NoteOrigin target, CancellationToken cancellation, bool preserveRelativeOrigin = false)
    {
        var options = new DocumentLoadOptions(decodingMode: DocumentDecodingMode.AutoDetect);
        const long maximumBytes = MarkdownSourceSession.MaximumSourceBytes;
        var file = target.Grant;
        if (target.RelativePath is string relative)
        {
            if (!string.IsNullOrEmpty(target.Grant.Path))
            {
                using var asset = await DocumentAssetClient.ReadDocumentAssetAsync(
                    target.Grant, relative, (ulong)maximumBytes, cancellation);
                if (asset != null)
                {
                    using var stream = asset.AsStream();
                    var decoded = await DocumentTextPipeline.DecodeSnapshotAsync(stream, options, Guid.NewGuid(),
                        cancellationToken: cancellation, maximumInputBytes: maximumBytes);
                    return (target, decoded);
                }
            }
            file = await ResolveNoteFileAsync(target.Grant, relative, cancellation);
            if (file == null) return default;
            // A print snapshot keeps the path and grant used for the reference.
            // A move of this child must not rebase a later relative lookup.
            if (!preserveRelativeOrigin || string.IsNullOrEmpty(target.Grant.Path))
                target = new NoteOrigin(file);
        }

        return (target, await DocumentTextPipeline.DecodeFileAsync(file, options, Guid.NewGuid(),
            cancellationToken: cancellation, maximumInputBytes: maximumBytes));
    }

    private static async Task<StorageFile> ResolveNoteFileAsync(StorageFile origin, string relative, CancellationToken cancellation)
    {
        try
        {
            var parent = await FileStorage.GetParentAsync(origin, cancellation);
            if (parent != null) return await parent.GetFileAsync(relative).AsCompletionTask(cancellation);
        }
        catch (UnauthorizedAccessException)
        {
            // The app can read package-local paths even when no parent grant was supplied.
            cancellation.ThrowIfCancellationRequested();
        }
        var directory = string.IsNullOrEmpty(origin.Path) ? null : Path.GetDirectoryName(origin.Path);
        return directory == null ? null :
            await StorageFile.GetFileFromPathAsync(Path.Combine(directory, relative)).AsCompletionTask(cancellation);
    }

    internal static async ValueTask<bool?> ProveNoteFileIdentityAsync(NoteOrigin left, NoteOrigin right,
        CancellationToken cancellation)
    {
        try
        {
            var (leftIdentity, leftMissing) = await ResolveNoteCaseAsync(left, cancellation);
            var (rightIdentity, rightMissing) = await ResolveNoteCaseAsync(right, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (leftIdentity != null && rightIdentity != null)
                return await leftIdentity.MatchesAsync(rightIdentity);

            // A rename can briefly hide both spellings in an ordinary folder.
            // Treat absence as distinct only for sibling names in a verified
            // case-sensitive directory.
            if ((leftMissing && rightIdentity?.FinalPath != null) ||
                (rightMissing && leftIdentity?.FinalPath != null))
            {
                var parent = Path.GetDirectoryName(left.DocumentPath);
                if (!string.IsNullOrEmpty(parent) && parent == Path.GetDirectoryName(right.DocumentPath) &&
                    await DocumentSaveTarget.IsCaseSensitiveDirectoryAsync(parent, cancellation))
                    return false;
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException ||
            DocumentSaveException.IsStorageError(error))
        {
            // File-only grants may allow brokered reads without permitting name lookup.
        }
        cancellation.ThrowIfCancellationRequested();
        return null;
    }

    private static async ValueTask<(DocumentSaveTarget.Identity Identity, bool Missing)> ResolveNoteCaseAsync(
        NoteOrigin origin, CancellationToken cancellation)
    {
        var file = origin.Grant;
        if (origin.RelativePath != null)
        {
            var parent = await FileStorage.GetParentAsync(file, cancellation);
            if (parent == null)
                return default;
            try
            {
                file = await parent.GetFileAsync(origin.RelativePath).AsCompletionTask(cancellation);
            }
            catch (Exception error) when (error.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003))
            {
                cancellation.ThrowIfCancellationRequested();
                return (null, true);
            }
        }
        return (await DocumentSaveTarget.ResolveAsync(file, cancellation), false);
    }

    // A case-only path match needs proof before choosing an open draft or rejecting a cycle.
    internal static bool? CompareNoteFile(NoteOrigin left, NoteOrigin right)
    {
        if (left.Grant == null || right.Grant == null) return left.Grant == null && right.Grant == null;
        var leftPath = left.DocumentPath;
        var rightPath = right.DocumentPath;
        var samePath = !string.IsNullOrEmpty(leftPath) && string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase);
        if (left.RelativePath == null && right.RelativePath == null)
        {
            if (!left.Grant.IsEqual(right.Grant)) return false;
        }
        else if (!samePath && !(left.Grant.IsEqual(right.Grant) &&
            string.Equals(left.RelativePath, right.RelativePath, StringComparison.OrdinalIgnoreCase)))
            return false;

        return samePath && leftPath != rightPath ? null : true;
    }

    internal static async ValueTask<bool> SameNoteFileAsync(NoteOrigin left, NoteOrigin right, CancellationToken cancellation)
    {
        if (CompareNoteFile(left, right) is bool same) return same;
        var verified = await ProveNoteFileIdentityAsync(left, right, cancellation);
        cancellation.ThrowIfCancellationRequested();
        return verified ?? true;
    }
}
