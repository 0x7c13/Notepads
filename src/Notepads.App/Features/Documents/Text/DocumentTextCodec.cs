// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;

namespace Notepads.Features.Documents.Text;

internal sealed class DocumentTextProgress
{
    public DocumentTextProgress(long inputBytes, long outputBytes)
    {
        InputBytes = inputBytes;
        OutputBytes = outputBytes;
    }

    public long InputBytes { get; }
    public long OutputBytes { get; }
}

internal sealed class DocumentDecodeResult
{
    public DocumentDecodeResult(Encoding encoding, LineEnding lineEnding, long inputBytes, long canonicalBytes, string sourceSha256)
    {
        Encoding = (Encoding)encoding.Clone();
        LineEnding = lineEnding;
        InputBytes = inputBytes;
        CanonicalBytes = canonicalBytes;
        SourceSha256 = sourceSha256;
    }

    public Encoding Encoding { get; }
    public LineEnding LineEnding { get; }
    public long InputBytes { get; }
    public long CanonicalBytes { get; }
    public string SourceSha256 { get; }
    public bool UsedFallback { get; init; }
    public bool AmbiguousUtf8ForRecovery { get; init; }
}

/// <summary>
/// Fixed-memory conversion between encoded files and the editor's UTF-8/CR
/// representation. Callers own streams and publish completed candidates.
/// </summary>
internal static class DocumentTextCodec
{
    // Record actual decoder fallback without mistaking a literal U+FFFD for lost bytes.
    private sealed class TrackedFallback(DecoderFallback original) : DecoderFallback
    {
        public bool Used { get; private set; }
        public override int MaxCharCount => original.MaxCharCount;
        public override DecoderFallbackBuffer CreateFallbackBuffer() => new Buffer(this, original.CreateFallbackBuffer());

        private sealed class Buffer(TrackedFallback owner, DecoderFallbackBuffer inner) : DecoderFallbackBuffer
        {
            public override bool Fallback(byte[] bytesUnknown, int index)
            {
                owner.Used = true;
                return inner.Fallback(bytesUnknown, index);
            }

            public override int Remaining => inner.Remaining;
            public override char GetNextChar() => inner.GetNextChar();
            public override bool MovePrevious() => inner.MovePrevious();
            public override void Reset() => inner.Reset();
        }
    }

    internal const int BufferSize = 64 * 1024;
    private static readonly Encoding CanonicalEncoding = new UTF8Encoding(false, true);

    public static async Task<DocumentDecodeResult> DecodeToCanonicalUtf8Async(
        Stream input,
        Stream canonicalOutput,
        Encoding sourceEncoding,
        int preambleLength = 0,
        IProgress<DocumentTextProgress> progress = null,
        CancellationToken cancellationToken = default,
        long maximumCanonicalBytes = DocumentLimits.MaximumCanonicalByteLength,
        IncrementalHash utf16BomHash = null)
    {
        ValidateStreams(input, canonicalOutput);
        ArgumentNullException.ThrowIfNull(sourceEncoding);
        ArgumentOutOfRangeException.ThrowIfNegative(preambleLength);
        if (maximumCanonicalBytes < 0 || maximumCanonicalBytes > DocumentLimits.MaximumCanonicalByteLength)
            throw new ArgumentOutOfRangeException(nameof(maximumCanonicalBytes));

        sourceEncoding = (Encoding)sourceEncoding.Clone();
        // A custom decoder can change valid text as well as malformed input.
        var directUtf8 = sourceEncoding.GetType() == typeof(UTF8Encoding) &&
            sourceEncoding.DecoderFallback is DecoderExceptionFallback or DecoderReplacementFallback { DefaultString: "\uFFFD" };
        // Some code pages consult the encoding's fallback even after GetDecoder.
        var originalFallback = sourceEncoding.DecoderFallback;
        // Direct UTF-8 already validates each chunk. Wrapping its built-in
        // replacement would allocate a byte array for every malformed scalar.
        var invalidUtf8 = false;
        var fallback = directUtf8 || originalFallback is DecoderExceptionFallback ? null : new TrackedFallback(originalFallback);
        if (fallback != null) sourceEncoding.DecoderFallback = fallback;
        var decoder = sourceEncoding.GetDecoder();
        var inputCapacity = directUtf8 ? BufferSize + 3 : BufferSize;
        var characterCapacity = sourceEncoding.GetMaxCharCount(inputCapacity);
        using var byteBuffer = MemoryPool<byte>.Shared.Rent(inputCapacity);
        using var characterBuffer = MemoryPool<char>.Shared.Rent(characterCapacity);
        using var encodedBuffer = MemoryPool<byte>.Shared.Rent(CanonicalEncoding.GetMaxByteCount(characterCapacity));
        var bytes = byteBuffer.Memory[..inputCapacity];
        var characters = characterBuffer.Memory[..characterCapacity];
        var writer = new EncodedWriter(canonicalOutput, CanonicalEncoding, encodedBuffer.Memory, maximumCanonicalBytes);
        var endings = new InputLineEndings();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long inputBytes = 0;

        while (preambleLength > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await input.ReadAsync(bytes[..Math.Min(preambleLength, BufferSize)], CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0) throw new EndOfStreamException("The file changed before its encoding preamble could be read.");
            hash.AppendData(bytes.Span[..count]);
            utf16BomHash?.AppendData(bytes.Span[..count]);
            inputBytes += count;
            preambleLength -= count;
        }

        var hasNul = false;
        var carry = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // WinRT stream adapters may cancel their Task before native I/O releases
            // the pooled memory. Drain each bounded chunk before honoring cancellation.
            var count = await input.ReadAsync(bytes.Slice(carry, BufferSize), CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(bytes.Span.Slice(carry, count));
            if (utf16BomHash != null)
            {
                utf16BomHash.AppendData(bytes.Span.Slice(carry, count));
                hasNul |= bytes.Span.Slice(carry, count).Contains((byte)0);
            }
            inputBytes = checked(inputBytes + count);
            var final = count == 0;
            var available = carry + count;
            carry = directUtf8 && !final ? IncompleteUtf8Suffix(bytes.Span[..available]) : 0;
            var complete = bytes[..(available - carry)];
            if (directUtf8 && Utf8.IsValid(complete.Span))
            {
                var canonicalCount = endings.Normalize(complete.Span, (byte)'\r', (byte)'\n');
                await writer.WriteBytesAsync(complete[..canonicalCount], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // A known UTF-8 chunk ends before any pending scalar. Use the
                // original decoder for malformed bytes and its exact fallback.
                if (directUtf8) invalidUtf8 = true;
                var flush = final || directUtf8;
                var offset = 0;
                bool converted;
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    decoder.Convert(complete.Span[offset..], characters.Span, flush,
                        out var bytesUsed, out var charactersUsed, out converted);
                    offset += bytesUsed;
                    var canonicalCount = endings.Normalize(characters.Span[..charactersUsed], '\r', '\n');
                    try
                    {
                        await writer.WriteAsync(characters[..canonicalCount], flush && converted, cancellationToken).ConfigureAwait(false);
                    }
                    catch (EncoderFallbackException error)
                    {
                        // UTF-7 can emit an unpaired surrogate without invoking
                        // its decoder fallback. This is invalid source text too.
                        throw new DecoderFallbackException("The source encoding produced invalid Unicode text.", error);
                    }
                    if (!converted && bytesUsed == 0 && charactersUsed == 0)
                        throw new InvalidDataException("The document decoder could not make progress.");
                }
                while (!converted);
            }
            if (carry > 0) bytes.Span.Slice(available - carry, carry).CopyTo(bytes.Span);
            progress?.Report(new DocumentTextProgress(inputBytes, writer.BytesWritten));
            if (final) break;
        }

        endings.Complete();
        cancellationToken.ThrowIfCancellationRequested();
        if (fallback != null) sourceEncoding.DecoderFallback = originalFallback;
        return new DocumentDecodeResult(sourceEncoding, endings.DetectedEnding, inputBytes, writer.BytesWritten,
            Convert.ToHexString(hash.GetHashAndReset()))
        {
            UsedFallback = invalidUtf8 || fallback?.Used == true,
            // UTF-16 code units can look like separate CR and LF bytes in valid UTF-8.
            // Normalizing them would change the original text on the next save.
            AmbiguousUtf8ForRecovery = utf16BomHash != null && inputBytes % 2 == 0 &&
                (hasNul || endings.HasBareCrAndLf)
        };
    }

    internal static int IncompleteUtf8Suffix(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes[^1] < 0x80) return 0;
        var start = bytes.Length - 1;
        while (start > 0 && bytes.Length - start < 4 && (bytes[start] & 0xc0) == 0x80) start--;
        return Rune.DecodeFromUtf8(bytes[start..], out _, out _) == OperationStatus.NeedMoreData ? bytes.Length - start : 0;
    }

    internal static async Task<long> EncodeAsync(Stream canonicalUtf8Reader, Stream encodedDestination,
        Encoding requestedEncoding, LineEnding requestedLineEnding, CancellationToken cancellationToken)
    {
        ValidateStreams(canonicalUtf8Reader, encodedDestination);
        ArgumentNullException.ThrowIfNull(requestedEncoding);
        var ending = GetLineEnding(requestedLineEnding);
        requestedEncoding = (Encoding)requestedEncoding.Clone();
        // A saved baseline must describe the exact text committed to disk.
        // Replacement and best-fit fallbacks can silently change that text.
        requestedEncoding.EncoderFallback = EncoderFallback.ExceptionFallback;
        var decoder = CanonicalEncoding.GetDecoder();
        var characterCapacity = CanonicalEncoding.GetMaxCharCount(BufferSize);
        var encodedCharacterCapacity = checked(characterCapacity * 2);
        using var byteBuffer = MemoryPool<byte>.Shared.Rent(BufferSize);
        using var characterBuffer = MemoryPool<char>.Shared.Rent(characterCapacity);
        using var encodedCharacterBuffer = MemoryPool<char>.Shared.Rent(encodedCharacterCapacity);
        using var encodedBuffer = MemoryPool<byte>.Shared.Rent(requestedEncoding.GetMaxByteCount(encodedCharacterCapacity));
        var bytes = byteBuffer.Memory[..BufferSize];
        var characters = characterBuffer.Memory[..characterCapacity];
        var encodedCharacters = encodedCharacterBuffer.Memory[..encodedCharacterCapacity];
        var writer = new EncodedWriter(encodedDestination, requestedEncoding, encodedBuffer.Memory, long.MaxValue);
        long canonicalBytes = 0;
        var pendingEscape = string.Empty;
        var preamble = requestedEncoding.GetPreamble();
        cancellationToken.ThrowIfCancellationRequested();
        if (preamble.Length > 0)
            await encodedDestination.WriteAsync(preamble, CancellationToken.None).ConfigureAwait(false);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await canonicalUtf8Reader.ReadAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (count > DocumentLimits.MaximumCanonicalByteLength - canonicalBytes)
                throw new NotSupportedException("The document exceeds the supported canonical UTF-8 size.");
            canonicalBytes += count;
            var final = count == 0;
            var offset = 0;
            bool complete;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                decoder.Convert(bytes.Span.Slice(offset, count - offset), characters.Span, final,
                    out var bytesUsed, out var charactersUsed, out complete);
                offset += bytesUsed;
                if (requestedEncoding.CodePage is 50220 or 50225)
                    pendingEscape = CheckIso2022Text(characters.Span[..charactersUsed], requestedEncoding.CodePage, pendingEscape);
                var convertedCount = ExpandLineEndings(characters.Span[..charactersUsed], encodedCharacters.Span, ending);
                await writer.WriteAsync(encodedCharacters[..convertedCount], final && complete, cancellationToken).ConfigureAwait(false);
                if (!complete && bytesUsed == 0 && charactersUsed == 0)
                    throw new InvalidDataException("The native UTF-8 decoder could not make progress.");
            }
            while (!complete);

            if (final) break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return canonicalBytes;
    }

    // The attempt owns its candidate and resets its source. Never append a
    // fallback decode to the already partially decoded first generation.
    public static async Task<T> RetryDecodeAsync<T>(Func<Encoding, Task<T>> attempt, Encoding encoding, Encoding fallbackEncoding)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(fallbackEncoding);
        try { return await attempt(encoding).ConfigureAwait(false); }
        catch (DecoderFallbackException) { return await attempt(fallbackEncoding).ConfigureAwait(false); }
    }

    internal static Encoding DetectPreamble(ReadOnlySpan<byte> sample, Encoding selectedEncoding, out int preambleLength)
    {
        ArgumentNullException.ThrowIfNull(selectedEncoding);
        Encoding encoding = selectedEncoding;
        preambleLength = 0;
        if (sample.StartsWith<byte>([0xff, 0xfe, 0x00, 0x00]))
        {
            encoding = new UTF32Encoding(false, true);
            preambleLength = 4;
        }
        else if (sample.StartsWith<byte>([0x00, 0x00, 0xfe, 0xff]))
        {
            encoding = new UTF32Encoding(true, true);
            preambleLength = 4;
        }
        else if (sample.StartsWith<byte>([0xef, 0xbb, 0xbf]))
        {
            encoding = new UTF8Encoding(true);
            preambleLength = 3;
        }
        else if (sample.StartsWith<byte>([0xff, 0xfe]))
        {
            encoding = new UnicodeEncoding(false, true);
            preambleLength = 2;
        }
        else if (sample.StartsWith<byte>([0xfe, 0xff]))
        {
            encoding = new UnicodeEncoding(true, true);
            preambleLength = 2;
        }
        else
        {
            var preamble = encoding.Preamble;
            if (!preamble.IsEmpty && sample.StartsWith(preamble)) preambleLength = preamble.Length;
        }
        return encoding;
    }

    private static void ValidateStreams(Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (!input.CanRead) throw new ArgumentException("A readable input stream is required.", nameof(input));
        if (!output.CanWrite) throw new ArgumentException("A writable output stream is required.", nameof(output));
        if (ReferenceEquals(input, output)) throw new ArgumentException("Input and output must be separate streams.");
    }

    private static string GetLineEnding(LineEnding ending)
    {
        return ending switch
        {
            LineEnding.Cr => "\r",
            LineEnding.Lf => "\n",
            LineEnding.Crlf => "\r\n",
            _ => throw new ArgumentOutOfRangeException(nameof(ending)),
        };
    }

    private static int ExpandLineEndings(ReadOnlySpan<char> input, Span<char> output, ReadOnlySpan<char> ending)
    {
        var written = 0;
        foreach (var character in input)
        {
            if (character == '\n')
                throw new InvalidDataException("The native document is not in canonical CR format.");
            if (character == '\r')
            {
                ending.CopyTo(output[written..]);
                written += ending.Length;
            }
            else output[written++] = character;
        }
        return written;
    }

    // ExceptionFallback does not catch CP50220's half-width conversion or literal
    // controls which the ISO-2022 decoder consumes as shifts instead of text.
    private static string CheckIso2022Text(ReadOnlySpan<char> text, int codePage, string pending)
    {
        if (codePage == 50220 && text.ContainsAnyInRange('\uFF61', '\uFF9F'))
            throw new EncoderFallbackException("ISO-2022-JP cannot preserve half-width katakana.");
        if (text.ContainsAny('\u000e', '\u000f'))
            throw new EncoderFallbackException("ISO-2022 cannot preserve literal shift controls.");

        if (pending.Length != 0) text = string.Concat(pending.AsSpan(), text);
        int escape;
        while ((escape = text.IndexOf('\u001b')) >= 0)
        {
            var tail = text[(escape + 1)..];
            if (codePage == 50220
                ? tail is ['(', 'B' or 'H' or 'I' or 'J', ..] or ['$', '@' or 'B', ..] or ['$', '(', 'D', ..] or ['&', '@', ..]
                : tail is ['$', ')', 'C', ..])
                throw new EncoderFallbackException("ISO-2022 cannot preserve a literal encoding escape sequence.");
            // An escape may span up to four characters across short reads.
            if (tail.Length < 3) return text[escape..].ToString();
            text = tail;
        }
        return string.Empty;
    }

    private sealed class EncodedWriter
    {
        private readonly Stream _output;
        private readonly Encoder _encoder;
        private readonly Memory<byte> _bytes;
        private readonly long _maximumBytes;

        public EncodedWriter(Stream output, Encoding encoding, Memory<byte> bytes, long maximumBytes)
        {
            _output = output;
            _encoder = encoding.GetEncoder();
            _bytes = bytes;
            _maximumBytes = maximumBytes;
        }

        public long BytesWritten { get; private set; }

        public async ValueTask WriteAsync(ReadOnlyMemory<char> characters, bool final, CancellationToken cancellationToken)
        {
            var offset = 0;
            bool complete;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                _encoder.Convert(characters.Span[offset..], _bytes.Span, final,
                    out var charactersUsed, out var bytesUsed, out complete);
                offset += charactersUsed;
                CheckWriteSize(bytesUsed);
                if (bytesUsed > 0)
                {
                    await _output.WriteAsync(_bytes[..bytesUsed], CancellationToken.None).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    BytesWritten += bytesUsed;
                }
                if (!complete && bytesUsed == 0 && charactersUsed == 0)
                    throw new InvalidDataException("The document encoder could not make progress.");
            }
            while (!complete);
        }

        public async ValueTask WriteBytesAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckWriteSize(bytes.Length);
            if (bytes.IsEmpty) return;
            await _output.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            BytesWritten += bytes.Length;
        }

        private void CheckWriteSize(int count)
        {
            if (count > _maximumBytes - BytesWritten)
                throw new NotSupportedException("The document exceeds the supported encoded size.");
        }
    }

    private sealed class InputLineEndings
    {
        private bool _afterCr;
        private bool _hasCr;
        private bool _hasLf;
        private bool _hasCrlf;

        public bool HasBareCrAndLf => _hasCr && _hasLf;
        public LineEnding DetectedEnding => _hasCrlf ? LineEnding.Crlf : _hasCr ? LineEnding.Cr : _hasLf ? LineEnding.Lf : LineEnding.Crlf;

        public int Normalize<T>(Span<T> input, T cr, T lf) where T : unmanaged, IEquatable<T>
        {
            if (input.IsEmpty) return 0;
            var remaining = input;
            if (_afterCr)
            {
                if (remaining[0].Equals(lf))
                {
                    _hasCrlf = true;
                    remaining = remaining[1..];
                }
                else _hasCr = true;
            }
            _afterCr = !remaining.IsEmpty && remaining[^1].Equals(cr);
            var firstCr = remaining.IndexOf(cr);
            if (firstCr < 0)
            {
                if (remaining.Length != input.Length) remaining.CopyTo(input);
                ReplaceBareLfs(input[..remaining.Length], cr, lf);
                return remaining.Length;
            }
            if (!remaining.Contains(lf))
            {
                _hasCr |= firstCr < remaining.Length - (_afterCr ? 1 : 0);
                if (remaining.Length != input.Length) remaining.CopyTo(input);
                return remaining.Length;
            }

            // Bulk copies skip long runs of text. Very short rows are cheaper
            // to normalize directly in a single pass.
            if (remaining[firstCr..].Count(cr) > remaining.Length / 8)
                return CompactDenseEndings(remaining, input, cr, lf);
            var written = CompactSparseEndings(remaining, input, firstCr, cr, lf);
            ReplaceBareLfs(input[..written], cr, lf);
            return written;
        }

        private void ReplaceBareLfs<T>(Span<T> normalized, T cr, T lf) where T : unmanaged, IEquatable<T>
        {
            var firstLf = normalized.IndexOf(lf);
            if (firstLf >= 0)
            {
                _hasLf = true;
                normalized[firstLf..].Replace(lf, cr);
            }
        }

        private int CompactSparseEndings<T>(Span<T> remaining, Span<T> output, int firstCr, T cr, T lf)
            where T : unmanaged, IEquatable<T>
        {
            var written = 0;
            var shifted = remaining.Length != output.Length;
            for (var index = firstCr; index >= 0; index = remaining.IndexOf(cr))
            {
                var next = index + 1;
                if (shifted) remaining[..next].CopyTo(output[written..]);
                written += next;
                if (next < remaining.Length)
                {
                    if (remaining[next].Equals(lf))
                    {
                        _hasCrlf = true;
                        shifted = true;
                        next++;
                    }
                    else _hasCr = true;
                }
                remaining = remaining[next..];
            }
            if (shifted) remaining.CopyTo(output[written..]);
            return written + remaining.Length;
        }

        private int CompactDenseEndings<T>(Span<T> input, Span<T> output, T cr, T lf)
            where T : unmanaged, IEquatable<T>
        {
            var written = 0;
            for (var index = 0; index < input.Length; index++)
            {
                var value = input[index];
                if (value.Equals(cr) && index + 1 < input.Length)
                {
                    if (input[index + 1].Equals(lf))
                    {
                        _hasCrlf = true;
                        index++;
                    }
                    else _hasCr = true;
                }
                else if (value.Equals(lf))
                {
                    _hasLf = true;
                    value = cr;
                }
                output[written++] = value;
            }
            return written;
        }

        public void Complete()
        {
            if (_afterCr) _hasCr = true;
        }
    }
}
