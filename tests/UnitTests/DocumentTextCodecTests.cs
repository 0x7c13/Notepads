// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Text;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.Text;

namespace Notepads.UnitTests;

public sealed class DocumentTextCodecTests
{
    static DocumentTextCodecTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static readonly string[] Encodings =
    [
        "utf8", "utf8-bom", "utf16-le", "utf16-le-bom", "utf16-be", "utf16-be-bom",
        "utf32-le", "utf32-le-bom", "utf32-be", "utf32-be-bom", "1252", "1256", "932", "50220"
    ];

    public static IEnumerable<object[]> DecodeCases()
    {
        foreach (var encoding in Encodings)
        foreach (var sample in new[] { "empty", "leading-bom-content", "unicode", "mixed", "blank-lines", "buffer-boundary" })
        foreach (var readSize in new[] { 1, 7, DocumentTextCodec.BufferSize })
            yield return [encoding, sample, readSize];
    }

    [Theory]
    [MemberData(nameof(DecodeCases))]
    public async Task DecodeAcrossShortReadsAndCharacterBoundaries(string name, string sample, int readSize)
    {
        var encoding = EncodingFor(name);
        var text = Sample(sample);
        var encoded = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
        using var input = new ShortReadStream(encoded, readSize);
        using var output = new MemoryStream();
        var selected = DocumentTextCodec.DetectPreamble(encoded, encoding, out var preambleLength);
        // The BCL decoder is an independent reference for character/chunk behavior.
        // Fixed byte oracles below independently check BOM choice and EOL semantics.
        var decoded = selected.GetString(encoded, preambleLength, encoded.Length - preambleLength);
        var result = await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, selected, preambleLength,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Canonicalize(decoded), new UTF8Encoding(false, true).GetString(output.ToArray()));
        Assert.Equal(encoded.Length, result.InputBytes);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(encoded)), result.SourceSha256);
        Assert.Equal(output.Length, result.CanonicalBytes);
        input.AssertReadBoundaries();
        Assert.True(input.CanRead && output.CanWrite, "The codec must not dispose caller-owned streams.");
    }

    public static IEnumerable<object[]> SaveCases()
    {
        foreach (var encoding in Encodings)
        foreach (var ending in new[] { LineEnding.Cr, LineEnding.Lf, LineEnding.Crlf })
        foreach (var readSize in new[] { 1, 5, DocumentTextCodec.BufferSize })
            yield return [encoding, ending, readSize];
    }

    [Theory]
    [MemberData(nameof(SaveCases))]
    public async Task EncodeUsesRequestedEncodingAndEol(string name, LineEnding ending, int readSize)
    {
        var text = name switch
        {
            "1252" => "content\0café €\rnext\r",
            "1256" => "content\0العربية\rnext\r",
            "932" or "50220" => "content\0日本語\rnext\r",
            _ => "\ufeffcontent\0中文 العربية 日本語 😀\rnext\r"
        };
        var encoding = EncodingFor(name);
        var canonical = new UTF8Encoding(false, true).GetBytes(text);
        using var input = new ShortReadStream(canonical, readSize);
        using var destination = new MemoryStream();
        var copied = await DocumentTextCodec.EncodeAsync(input, destination, encoding, ending,
            cancellationToken: TestContext.Current.CancellationToken);
        var eol = ending == LineEnding.Cr ? "\r" : ending == LineEnding.Lf ? "\n" : "\r\n";
        Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(text.Replace("\r", eol))).ToArray(), destination.ToArray());
        Assert.Equal(canonical.Length, copied);
        input.AssertReadBoundaries();
        Assert.True(input.CanRead && destination.CanWrite, "Save must retain caller-owned streams.");
    }

    [Theory]
    [InlineData(1252, "中😀", 1)]
    [InlineData(1252, "∞", 7)]
    [InlineData(1252, "ﬁ", 1)]
    [InlineData(932, "😀", 5)]
    [InlineData(50220, "😀", 1)]
    [InlineData(50220, "ｶﾞ", 1)]
    [InlineData(50220, "ABC｡", 4)]
    [InlineData(50220, "日本語ﾟ", 7)]
    [InlineData(50220, "a\u000fb", 1)]
    [InlineData(50225, "a\u000eb", 1)]
    [InlineData(50220, "a\u001b(Bb", 2)]
    [InlineData(50220, "a\u001b$(Db", 1)]
    [InlineData(50225, "a\u001b$)Cb", 3)]
    [InlineData(936, "😀", 7)]
    [InlineData(28591, "Ａ", 1)]
    public async Task DefaultLegacyEncodersCannotSilentlyReplaceOrBestFit(int codePage, string text, int readSize)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var originalFallback = encoding.EncoderFallback;
        using var input = new ShortReadStream(new UTF8Encoding(false, true).GetBytes(text), readSize);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<EncoderFallbackException>(() => DocumentTextCodec.EncodeAsync(
            input, output, encoding, LineEnding.Cr, TestContext.Current.CancellationToken));
        Assert.Same(originalFallback, encoding.EncoderFallback);
        Assert.True(input.CanRead && output.CanWrite);
    }

    [Fact]
    public async Task Iso2022PreservesLiteralEscapeSequencesOutsideItsShiftSyntax()
    {
        const string text = "a\u001b[31mb\u001b[0m";
        foreach (var codePage in new[] { 50220, 50225 })
        {
            var encoding = Encoding.GetEncoding(codePage);
            using var input = new ShortReadStream(Encoding.UTF8.GetBytes(text), 1);
            using var output = new MemoryStream();
            await DocumentTextCodec.EncodeAsync(input, output, encoding, LineEnding.Cr, TestContext.Current.CancellationToken);
            Assert.Equal(text, encoding.GetString(output.ToArray()));
        }
    }

    [Fact]
    public async Task UnrepresentableCharacterAfterAFullBufferStillFails()
    {
        var canonical = new UTF8Encoding(false, true).GetBytes(new string('a', DocumentTextCodec.BufferSize - 1) + "😀");
        using var input = new ShortReadStream(canonical, DocumentTextCodec.BufferSize);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<EncoderFallbackException>(() => DocumentTextCodec.EncodeAsync(
            input, output, Encoding.GetEncoding(1252), LineEnding.Crlf, TestContext.Current.CancellationToken));
    }

    public static TheoryData<string, string, int, LineEnding> FixedByteOracles => new()
    {
        { "utf8-bom", "EFBBBF410D0AC3A900", 3, LineEnding.Crlf },
        { "utf16-le-bom", "FFFE41000D000A00E9000000", 2, LineEnding.Crlf },
        { "utf16-be-bom", "FEFF0041000D000A00E90000", 2, LineEnding.Crlf },
        { "utf32-le-bom", "FFFE0000410000000D0000000A000000E900000000000000", 4, LineEnding.Crlf },
        { "utf32-be-bom", "0000FEFF000000410000000D0000000A000000E900000000", 4, LineEnding.Crlf },
        { "utf8", "410AC3A900", 0, LineEnding.Lf }
    };

    [Theory]
    [MemberData(nameof(FixedByteOracles))]
    public async Task FixedBytesDetermineBomEncodingAndCanonicalOutput(string name, string hex, int bomLength, LineEnding ending)
    {
        var bytes = Convert.FromHexString(hex);
        var selected = DocumentTextCodec.DetectPreamble(bytes,
            bomLength == 0 ? new UTF8Encoding(false, true) : Encoding.ASCII, out var skipped);
        Assert.Equal(EncodingFor(name).CodePage, selected.CodePage);
        Assert.Equal(bomLength, skipped);
        using var input = new ShortReadStream(bytes, 1);
        using var output = new MemoryStream();
        var result = await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, selected, skipped,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 0x41, 0x0D, 0xC3, 0xA9, 0x00 }, output.ToArray());
        Assert.Equal(ending, result.LineEnding);
        Assert.Equal(bytes.Length, result.InputBytes);
        Assert.Equal(5, result.CanonicalBytes);
    }

    [Theory]
    [MemberData(nameof(FixedByteOracles))]
    public async Task FixedSaveBytesIncludeExactlyTheRequestedBomAndLineEnding(string name, string hex, int bomLength, LineEnding ending)
    {
        byte[] canonical = [0x41, 0x0D, 0xC3, 0xA9, 0x00];
        using var input = new ShortReadStream(canonical, 1);
        using var output = new MemoryStream();
        await DocumentTextCodec.EncodeAsync(input, output, EncodingFor(name), ending,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Convert.FromHexString(hex), output.ToArray());
        Assert.Equal(bomLength, EncodingFor(name).GetPreamble().Length);
    }

    [Theory]
    [InlineData("EF", 1)]
    [InlineData("EFBB", 2)]
    [InlineData("FF", 1)]
    [InlineData("00", 1)]
    [InlineData("0000FE", 3)]
    public void IncompletePreambleCannotConsumeContent(string hex, int available)
    {
        var bytes = Convert.FromHexString(hex);
        var fallback = Encoding.ASCII;
        var selected = DocumentTextCodec.DetectPreamble(bytes.AsSpan(0, available), fallback, out var skipped);
        Assert.Same(fallback, selected);
        Assert.Equal(0, skipped);
    }

    private static Encoding EncodingFor(string name) => name switch
    {
        "utf8" => new UTF8Encoding(false, true),
        "utf8-bom" => new UTF8Encoding(true, true),
        "utf16-le" => new UnicodeEncoding(false, false, true),
        "utf16-le-bom" => new UnicodeEncoding(false, true, true),
        "utf16-be" => new UnicodeEncoding(true, false, true),
        "utf16-be-bom" => new UnicodeEncoding(true, true, true),
        "utf32-le" => new UTF32Encoding(false, false, true),
        "utf32-le-bom" => new UTF32Encoding(false, true, true),
        "utf32-be" => new UTF32Encoding(true, false, true),
        "utf32-be-bom" => new UTF32Encoding(true, true, true),
        _ => Encoding.GetEncoding(int.Parse(name, System.Globalization.CultureInfo.InvariantCulture))
    };

    [Fact]
    public void PreambleDetectionUsesOnlyTheSuppliedSlice()
    {
        byte[] bytes = [0xcc, 0xff, 0xfe, 0x00, 0x00, 0xcc];
        var encoding = DocumentTextCodec.DetectPreamble(bytes.AsSpan(1, 2), Encoding.ASCII, out var length);
        Assert.Equal(1200, encoding.CodePage);
        Assert.Equal(2, length);
        Assert.Same(Encoding.ASCII, DocumentTextCodec.DetectPreamble(bytes.AsSpan(1, 1), Encoding.ASCII, out length));
        Assert.Equal(0, length);
    }

    [Fact]
    public async Task ConcurrentConversionsRetainBuffersUntilDelayedWritesFinish()
    {
        var firstWrites = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        async Task WaitForAllWritersAsync()
        {
            if (Interlocked.Increment(ref arrived) == 8) firstWrites.SetResult();
            await firstWrites.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
        {
            var text = new string((char)('a' + index), DocumentTextCodec.BufferSize + index) + "😀中\r\n\0tail";
            Encoding sourceEncoding = (index % 3) switch
            {
                0 => new UTF8Encoding(false, true),
                1 => new UTF32Encoding(true, false, true),
                _ => new UTF32Encoding(false, false, true)
            };
            using var input = new ShortReadStream(sourceEncoding.GetBytes(text), 8191);
            using var canonical = new DelayedWriteStream(WaitForAllWritersAsync);
            await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, canonical, sourceEncoding,
                cancellationToken: TestContext.Current.CancellationToken);
            var expected = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\r", StringComparison.Ordinal));
            Assert.Equal(expected, canonical.ToArray());

            canonical.Position = 0;
            using var encoded = new DelayedWriteStream();
            var destinationEncoding = new UnicodeEncoding(false, true, true);
            await DocumentTextCodec.EncodeAsync(canonical, encoded, destinationEncoding, LineEnding.Crlf,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(destinationEncoding.GetPreamble().Concat(destinationEncoding.GetBytes(text)).ToArray(), encoded.ToArray());
        }));
    }

    private sealed class DelayedWriteStream : MemoryStream
    {
        private Func<Task> _beforeFirstWrite;
        public DelayedWriteStream(Func<Task> beforeFirstWrite = null) => _beforeFirstWrite = beforeFirstWrite;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_beforeFirstWrite != null)
            {
                await _beforeFirstWrite();
                _beforeFirstWrite = null;
            }
            // Consume the borrowed memory only after other conversions can rent and use their buffers.
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            base.Write(buffer.Span);
        }
    }

    private static string Sample(string name) => name switch
    {
        "empty" => "",
        "leading-bom-content" => "\ufeffleading content\0tail",
        "unicode" => "中文 العربية 日本語 😀\r\n\0after\nlast\r",
        "mixed" => "a\rb\nc\r\nd\n\re\r",
        "blank-lines" => "\r\n\r\n",
        "buffer-boundary" => new string('a', DocumentTextCodec.BufferSize - 1) + "\r\n😀中文\0尾\r",
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    [Fact]
    public async Task WideEncodingAdmission()
    {
        // Admission follows native UTF-8 bytes, not the encoded file size.
        // UTF-32 can use more source/output bytes for the same small document.
        var encoding = new UTF32Encoding(false, false, true);
        var canonical = new UTF8Encoding(false, true).GetBytes("ab\0\r");
        var encoded = encoding.GetBytes("ab\0\r");
        using (var input = new ShortReadStream(encoded, 1))
        using (var output = new MemoryStream())
        {
            var result = await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, encoding,
                maximumCanonicalBytes: canonical.Length, cancellationToken: TestContext.Current.CancellationToken);
            EqualBytes(canonical, output.ToArray(), "wide-encoding canonical admission");
            if (result.InputBytes <= result.CanonicalBytes)
                throw new Exception("The wide-encoding admission fixture did not exercise distinct byte counts.");
        }
        using (var input = new ShortReadStream(canonical, 1))
        using (var output = new MemoryStream())
        {
            await DocumentTextCodec.EncodeAsync(input, output, encoding, LineEnding.Cr,
                cancellationToken: TestContext.Current.CancellationToken);
            EqualBytes(encoded, output.ToArray(), "wide-encoding saved output admission");
        }
    }

    [Fact]
    public async Task LateInvalidFallback()
    {
        var original = Enumerable.Repeat((byte)'a', DocumentTextCodec.BufferSize).Concat(new byte[] { 0xc3, 0xa9, 0xff }).ToArray();
        var unchanged = original.ToArray();
        var candidateStreams = new List<TrackingStream>();
        var attempts = 0;
        var fallback = Encoding.GetEncoding(1252);
        var actual = await DocumentTextCodec.RetryDecodeAsync(async encoding =>
        {
            attempts++;
            using var source = new ShortReadStream(original, 17);
            using var candidate = new TrackingStream();
            candidateStreams.Add(candidate);
            await DocumentTextCodec.DecodeToCanonicalUtf8Async(source, candidate, encoding,
                cancellationToken: TestContext.Current.CancellationToken);
            return candidate.ToArray();
        }, new UTF8Encoding(false, true), fallback);
        EqualBytes(new UTF8Encoding(false, true).GetBytes(fallback.GetString(original)), actual, "restart fallback from byte zero");
        EqualBytes(unchanged, original, "source not modified");
        if (attempts != 2 || candidateStreams.Count != 2 || candidateStreams.Any(candidate => !candidate.Disposed))
            throw new Exception("A late invalid decode did not discard its entire first candidate.");
        if (candidateStreams[0].BytesBeforeDispose == 0)
            throw new Exception("Late failure fixture did not exercise a partially written candidate.");

    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(DocumentTextCodec.BufferSize)]
    public async Task Utf8ReplacementMatchesDecoderAcrossMalformedAndValidChunks(int readSize)
    {
        var encoding = new UTF8Encoding(true);
        var prefix = new string('a', DocumentTextCodec.BufferSize - 1);
        // Includes overlong, surrogate, out-of-range and truncated sequences.
        var suffix = Convert.FromHexString("0D0AF080F09F98800DEDA080E282C3A9F49080800AF09F98");
        var original = encoding.GetPreamble().Concat(encoding.GetBytes(prefix)).Concat(suffix).ToArray();
        using var input = new ShortReadStream(original, readSize);
        using var output = new MemoryStream();
        var result = await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, encoding,
            encoding.Preamble.Length, cancellationToken: TestContext.Current.CancellationToken);
        var expected = Canonicalize(encoding.GetString(original.AsSpan(encoding.Preamble.Length)));
        Assert.Equal(Encoding.UTF8.GetBytes(expected), output.ToArray());
        Assert.Equal(LineEnding.Crlf, result.LineEnding);
        Assert.Equal(original.Length, result.InputBytes);
        Assert.True(result.UsedFallback);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)), result.SourceSha256);
    }

    [Theory]
    [InlineData("C3")]
    [InlineData("E282")]
    [InlineData("F09F98")]
    public async Task StrictUtf8RejectsIncompleteFinalScalar(string suffix)
    {
        using var input = new ShortReadStream(Convert.FromHexString("61" + suffix), 1);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<DecoderFallbackException>(() =>
            DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, new UTF8Encoding(false, true),
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(65001, "EFBFBD", false)]
    [InlineData(65001, "F09F98", true)]
    [InlineData(1200, "FDFF", false)]
    [InlineData(1200, "410042", true)]
    [InlineData(12000, "4100000042", true)]
    [InlineData(932, "82A0", false)]
    [InlineData(932, "4181", true)]
    public async Task DecodeTracksOnlyActualFallback(int codePage, string hex, bool expected)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(codePage);
        var bytes = Convert.FromHexString(hex);
        using var input = new ShortReadStream(bytes, 1);
        using var output = new MemoryStream();
        var result = await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, encoding,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.UsedFallback);
        Assert.Equal(encoding.GetString(bytes), Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task Utf8CustomReplacementRetainsItsTextAndEndings()
    {
        var encoding = (Encoding)new UTF8Encoding(false).Clone();
        encoding.DecoderFallback = new DecoderReplacementFallback("!\r\n?");
        using var input = new ShortReadStream([0x61, 0xff, 0x62], 1);
        using var output = new MemoryStream();
        var result = await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, encoding,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.UsedFallback);
        Assert.Same(encoding.DecoderFallback, result.Encoding.DecoderFallback);
        Assert.Equal("a!\r?b", Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(LineEnding.Crlf, result.LineEnding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DenseAndSparseChunksPreserveBareAndPairedLineEndings(bool wide)
    {
        Encoding encoding = wide ? new UnicodeEncoding(false, false, true) : new UTF8Encoding(false, true);
        var chunkCharacters = DocumentTextCodec.BufferSize / (wide ? 2 : 1);
        var text = new string('a', chunkCharacters - 1) + "\r\n" +
            string.Concat(Enumerable.Repeat("x\n\r\ny\rz\r\n", chunkCharacters / 3)) +
            new string('b', chunkCharacters) + "\n\r";
        using var input = new ShortReadStream(encoding.GetBytes(text), DocumentTextCodec.BufferSize);
        using var output = new MemoryStream();
        var result = await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, encoding,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Encoding.UTF8.GetBytes(Canonicalize(text)), output.ToArray());
        Assert.Equal(LineEnding.Crlf, result.LineEnding);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(DocumentTextCodec.BufferSize)]
    public async Task Utf7ValidScalarsSurviveStreamingBoundaries(int readSize)
    {
#pragma warning disable SYSLIB0001
        var utf7 = new UTF7Encoding();
#pragma warning restore SYSLIB0001
        var text = new string('a', DocumentTextCodec.BufferSize - 1) + "😀中文\r\nend";
        using var input = new ShortReadStream(utf7.GetBytes(text), readSize);
        using var output = new MemoryStream();
        await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, utf7,
            cancellationToken: TestContext.Current.CancellationToken);
        EqualBytes(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\r")), output.ToArray(),
            "UTF-7 supplementary scalars remain valid across source and canonical encoder chunks");
    }

    [Theory]
    [InlineData("+2AA-", 1)]
    [InlineData("+3AA-", 7)]
    [InlineData("+2AA-", DocumentTextCodec.BufferSize)]
    public async Task Utf7UnpairedSurrogateIsADecodeFailureAndRetriesWholeSource(string invalid, int readSize)
    {
#pragma warning disable SYSLIB0001
        var utf7 = new UTF7Encoding();
#pragma warning restore SYSLIB0001
        var bytes = Encoding.ASCII.GetBytes(new string('a', DocumentTextCodec.BufferSize) + invalid);
        using (var input = new ShortReadStream(bytes, readSize))
        using (var output = new MemoryStream())
        {
            var error = await Assert.ThrowsAsync<DecoderFallbackException>(() =>
                DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, utf7,
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.IsType<EncoderFallbackException>(error.InnerException);
            Assert.True(output.Length > 0, "The malformed scalar occurs after a real published candidate prefix.");
        }
        var attempts = 0;
        var fallback = Encoding.GetEncoding(1252);
        var decoded = await DocumentTextCodec.RetryDecodeAsync(async encoding =>
        {
            ++attempts;
            using var input = new ShortReadStream(bytes, readSize);
            using var output = new MemoryStream();
            await DocumentTextCodec.DecodeToCanonicalUtf8Async(input, output, encoding,
                cancellationToken: TestContext.Current.CancellationToken);
            return output.ToArray();
        }, utf7, fallback);
        Assert.Equal(2, attempts);
        EqualBytes(Encoding.UTF8.GetBytes(fallback.GetString(bytes)), decoded,
            "Malformed UTF-7 discards its partial canonical candidate and restarts from original byte zero");
    }

    [Fact]
    public async Task CancellationStopsDecodeAndRetainsCallerStreams()
    {
        var sourceBytes = new UTF8Encoding(false, true).GetBytes(new string('a', DocumentTextCodec.BufferSize + 11));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var source = new ShortReadStream(sourceBytes, 9);
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DocumentTextCodec.DecodeToCanonicalUtf8Async(source, output, new UTF8Encoding(false, true),
                progress: new InlineProgress(_ => cancellation.Cancel()), cancellationToken: cancellation.Token));
        Assert.True(source.CanRead && output.CanWrite);
        Assert.True(output.Length < sourceBytes.Length, "Canceled decode must stop before completing the document.");
    }

    [Fact]
    public async Task CanonicalLimitIsMeasuredInBytesAndEnforcedBeforeWritingBeyondTheLimit()
    {
        using var source = new ShortReadStream(new UTF8Encoding(false, true).GetBytes("汉汉汉"), 3);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            DocumentTextCodec.DecodeToCanonicalUtf8Async(source, output, new UTF8Encoding(false, true),
                maximumCanonicalBytes: 8, cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(output.Length <= 8);
    }

    [Fact]
    public async Task PreCanceledSaveWritesNeitherContentNorBom()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var source = new ShortReadStream([0x41], 1);
        using var encoded = new MemoryStream();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DocumentTextCodec.EncodeAsync(source, encoded, new UTF8Encoding(true), LineEnding.Crlf,
                cancellationToken: cancellation.Token));
        Assert.Equal(0, encoded.Length);
    }

    [Theory]
    [InlineData("FF", typeof(DecoderFallbackException))]
    [InlineData("6E6F740A63616E6F6E6963616C", typeof(InvalidDataException))]
    public async Task InvalidNativeCanonicalInputIsRejected(string hex, Type expectedException)
    {
        using var source = new ShortReadStream(Convert.FromHexString(hex), 1);
        using var encoded = new MemoryStream();
        await Assert.ThrowsAsync(expectedException, () =>
            DocumentTextCodec.EncodeAsync(source, encoded, new UTF8Encoding(false), LineEnding.Crlf,
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("", "", LineEnding.Crlf)]
    [InlineData("610D", "610D", LineEnding.Cr)]
    [InlineData("610A620D", "610D620D", LineEnding.Cr)]
    [InlineData("610D620A630D0A", "610D620D630D", LineEnding.Crlf)]
    [InlineData("0A0D00", "0D0D00", LineEnding.Cr)]
    public async Task FixedMixedEndingBytesKeepTheSpecifiedPriorityAcrossSingleByteReads(string hex, string canonicalHex, LineEnding expected)
    {
        using var source = new ShortReadStream(Convert.FromHexString(hex), 1);
        using var output = new MemoryStream();
        var result = await DocumentTextCodec.DecodeToCanonicalUtf8Async(source, output, new UTF8Encoding(false, true),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Convert.FromHexString(canonicalHex), output.ToArray());
        Assert.Equal(expected, result.LineEnding);
    }

    private static string Canonicalize(string text) => text.Replace("\r\n", "\r").Replace('\n', '\r');

    private static void EqualBytes(byte[] expected, byte[] actual, string label)
    {
        if (expected.SequenceEqual(actual)) return;
        var offset = 0;
        while (offset < Math.Min(expected.Length, actual.Length) && expected[offset] == actual[offset]) offset++;
        var expectedByte = offset < expected.Length ? $"0x{expected[offset]:X2}" : "<end>";
        var actualByte = offset < actual.Length ? $"0x{actual[offset]:X2}" : "<end>";
        throw new Exception($"{label}: first difference at byte {offset}.\n" +
            $"  Expected {expected.Length} bytes, {expectedByte} at this offset.\n" +
            $"  Actual {actual.Length} bytes, {actualByte} at this offset.");
    }

    private sealed class ShortReadStream : MemoryStream
    {
        private readonly int _maximumRead;
        private int _nonEmptyReads;
        private int _largestRead;
        public ShortReadStream(byte[] bytes, int maximumRead) : base(bytes, writable: false) { _maximumRead = maximumRead; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer[..Math.Min(buffer.Length, _maximumRead)], cancellationToken);
            if (count > 0) _nonEmptyReads++;
            _largestRead = Math.Max(_largestRead, count);
            return count;
        }

        public void AssertReadBoundaries()
        {
            Assert.InRange(_largestRead, 0, _maximumRead);
            Assert.True(_nonEmptyReads >= (Length + _maximumRead - 1) / _maximumRead,
                "The codec must exercise the configured short reads, not bypass the stream's async overrides.");
        }
    }

    private sealed class TrackingStream : MemoryStream
    {
        public bool Disposed { get; private set; }
        public long BytesBeforeDispose { get; private set; }
        protected override void Dispose(bool disposing)
        {
            if (!Disposed) BytesBeforeDispose = Length;
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class InlineProgress : IProgress<DocumentTextProgress>
    {
        private readonly Action<DocumentTextProgress> _report;
        public InlineProgress(Action<DocumentTextProgress> report) { _report = report; }
        public void Report(DocumentTextProgress progress) => _report(progress);
    }
}
