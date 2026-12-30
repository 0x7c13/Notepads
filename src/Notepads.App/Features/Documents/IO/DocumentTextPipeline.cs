// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.Storage;
using Notepads.Features.Documents.Text;
using Notepads.Infrastructure.Storage;
using Windows.Storage;

namespace Notepads.Features.Documents.IO;

internal static class DocumentTextPipeline
{
    public static async Task<DocumentSnapshot> DecodeFileAsync(
        StorageFile file,
        DocumentLoadOptions options,
        Guid ownerId,
        IProgress<DocumentTextProgress> progress = null,
        CancellationToken cancellationToken = default,
        long maximumInputBytes = long.MaxValue,
        string encodingVersion = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(options);
        var selected = options.GetInitialEncoding();
        cancellationToken.ThrowIfCancellationRequested();
        var target = await DocumentSaveTarget.ResolveAsync(file, cancellationToken).ConfigureAwait(false);
        var properties = await FileStorage.GetFilePropertiesAsync(file, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumInputBytes < 0 || properties.Size > (ulong)maximumInputBytes)
            throw new NotSupportedException("The original file exceeds the supported input size.");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sample = new byte[DocumentTextCodec.BufferSize];
        using var source = await FileStorage.OpenStreamForReadAsync(file, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!source.CanSeek)
            throw new NotSupportedException("Document loading requires a seekable source for complete encoding retries.");
        var inputLength = (ulong)source.Length;
        if (inputLength > (ulong)maximumInputBytes)
            throw new NotSupportedException("The original file exceeds the supported input size.");
        // A broker can report the size of a link entry while its granted stream
        // contains the target. Recheck both observations before accepting a mismatch.
        if (inputLength != properties.Size) await ValidateSourceAsync().ConfigureAwait(false);

        async Task ValidateSourceAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observed = await DocumentSaveTarget.ResolveAsync(file, cancellationToken).ConfigureAwait(false);
            await DocumentSaveTarget.RequireLocationAsync(target.FinalPath, observed.FinalPath).ConfigureAwait(false);
            var current = await FileStorage.GetFilePropertiesAsync(file, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (current.Size != properties.Size || current.DateModified != properties.DateModified ||
                (ulong)source.Length != inputLength)
            {
                throw new IOException("The file changed while its document was being loaded.");
            }
        }

        return await DecodeSourceAsync(source, sample, selected, ownerId, inputLength,
            ValidateSourceAsync, () => properties.DateModified.ToFileTime(), target.FinalPath, progress,
            cancellationToken, encodingVersion).ConfigureAwait(false);
    }

    /// <summary>
    /// Decode the complete immutable snapshot without taking ownership of its stream.
    /// The caller keeps the seekable source open and unchanged through all retries.
    /// </summary>
    public static async Task<DocumentSnapshot> DecodeSnapshotAsync(
        Stream source,
        DocumentLoadOptions options,
        Guid ownerId,
        IProgress<DocumentTextProgress> progress = null,
        CancellationToken cancellationToken = default,
        long maximumInputBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        var selected = options.GetInitialEncoding();
        cancellationToken.ThrowIfCancellationRequested();
        if (!source.CanRead)
            throw new ArgumentException("A readable input stream is required.", nameof(source));
        if (!source.CanSeek)
            throw new NotSupportedException("Document loading requires a seekable source for complete encoding retries.");
        var sourceLength = source.Length;
        if (maximumInputBytes < 0 || sourceLength > maximumInputBytes)
            throw new NotSupportedException("The original file exceeds the supported input size.");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sample = new byte[DocumentTextCodec.BufferSize];
        source.Position = 0;

        Task ValidateSourceAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Length != sourceLength)
                throw new IOException("The snapshot stream changed while its document was being loaded.");
            return Task.CompletedTask;
        }

        return await DecodeSourceAsync(source, sample, selected, ownerId, (ulong)sourceLength,
            ValidateSourceAsync, () => 0, null, progress, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DocumentSnapshot> DecodeSourceAsync(
        Stream source,
        byte[] sample,
        Encoding selected,
        Guid ownerId,
        ulong expectedInputBytes,
        Func<Task> validateSourceAsync,
        Func<long> getDateModifiedFileTime,
        string targetPath,
        IProgress<DocumentTextProgress> progress,
        CancellationToken cancellationToken,
        string encodingVersion = null)
    {
        var sampleCount = 0;
        while (sampleCount < sample.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await source.ReadAsync(sample, sampleCount, sample.Length - sampleCount, cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            sampleCount += count;
        }

        await validateSourceAsync().ConfigureAwait(false);
        // Retain the existing UTF-7-signature behavior: StreamReader's BOM
        // detector does not recognize UTF-7 and starts with default UTF-8.
        var legacyUtf7Signature = sampleCount >= 3 && sample[0] == 0x2b && sample[1] == 0x2f && sample[2] == 0x76;
        var bomEncoding = DocumentTextCodec.DetectPreamble(sample.AsSpan(0, sampleCount), new UTF8Encoding(false), out var knownPreamble);
        // A conversion may have removed only the BOM. Don't treat interleaved NULs as UTF-8.
        bool tryUtf8 = knownPreamble == 0 && sampleCount > 0 && selected is UnicodeEncoding && encodingVersion != null &&
            !sample.AsSpan(0, sampleCount).Contains((byte)0);
        if (knownPreamble > 0)
        {
            selected = bomEncoding;
        }
        else if (selected == null && legacyUtf7Signature)
        {
            selected = new UTF8Encoding(false);
        }
        else if (selected == null)
        {
            using var boundedSample = new MemoryStream(sample, 0, sampleCount, writable: false);
            selected = DocumentEncodingPolicy.TryGuessEncoding(boundedSample, out var guessed) ?
                guessed : new UTF8Encoding(false, true);

            // A split scalar can distort the guess even after complete UTF-8 characters.
            // Let the strict streaming decoder finish it and validate the entire file.
            // Keep the original guess for real legacy data, even on a late failure.
            var suffix = DocumentTextCodec.IncompleteUtf8Suffix(sample.AsSpan(0, sampleCount));
            tryUtf8 = selected is not UTF8Encoding && (ulong)sampleCount < expectedInputBytes &&
                suffix > 0 && Utf8.IsValid(sample.AsSpan(0, sampleCount - suffix));
        }

        bool ambiguousUtf8 = false;
        if (tryUtf8)
        {
            try
            {
                // If only the UTF-16 BOM disappeared, even the unchanged payload may
                // be valid UTF-8. Compare the old bytes in the same pass as decoding.
                using var withBom = encodingVersion == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                withBom?.AppendData(selected.Preamble);
                using var utf8 = await DecodeCandidateAsync(new UTF8Encoding(false, true), withBom).ConfigureAwait(false);
                if (withBom == null ||
                    !string.Equals(encodingVersion, Convert.ToHexString(withBom.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
                {
                    if (!ambiguousUtf8) return utf8.Retain();
                    // Prefer the old byte order only if it decodes the same bytes without replacement.
                    using var utf16 = await DecodeCandidateAsync(selected, expectedHash: utf8.FileVersion.Sha256).ConfigureAwait(false);
                    return (utf16.FileVersion.Sha256 == null ? utf8 : utf16).Retain();
                }
            }
            catch (DecoderFallbackException) { /* Retry the original encoding on the same source lease. */ }
        }

        async Task<DocumentSnapshot> DecodeCandidateAsync(Encoding candidateEncoding, IncrementalHash withBom = null,
            string expectedHash = null)
        {
            // A fallback owns a fresh output and rewinds the same source
            // lease; it cannot accidentally observe a newly opened file.
            await validateSourceAsync().ConfigureAwait(false);
            source.Position = 0;
            var encoding = DocumentTextCodec.DetectPreamble(sample.AsSpan(0, sampleCount), candidateEncoding, out var preambleLength);
            DocumentDecodeResult decoded = null;
            var baseline = await DocumentBaseline.CreateAsync(async canonical =>
            {
                decoded = await DocumentTextCodec.DecodeToCanonicalUtf8Async(source, canonical,
                    encoding, preambleLength, progress, cancellationToken, utf16BomHash: withBom).ConfigureAwait(false);
            }, ownerId, cancellationToken).ConfigureAwait(false);
            try
            {
                await validateSourceAsync().ConfigureAwait(false);
                if ((ulong)decoded.InputBytes != expectedInputBytes || (expectedHash != null && decoded.SourceSha256 != expectedHash))
                    throw new IOException("The file changed while its document was being loaded.");
                if (withBom != null) ambiguousUtf8 = decoded.AmbiguousUtf8ForRecovery;
                var savedEncoding = encoding is UTF8Encoding ? new UTF8Encoding(preambleLength == 3) : encoding;
                return new DocumentSnapshot(baseline, savedEncoding, decoded.LineEnding, getDateModifiedFileTime(),
                    decoded.UsedFallback ? null : decoded.SourceSha256, targetPath,
                    hadUtf16Bom: encoding is UnicodeEncoding && preambleLength == 2);
            }
            finally { await baseline.DisposeAsync().ConfigureAwait(false); }
        }

        return await DocumentTextCodec.RetryDecodeAsync(candidate => DecodeCandidateAsync(candidate), selected,
            EncodingCatalog.GetFallbackEncoding()).ConfigureAwait(false);
    }
}
