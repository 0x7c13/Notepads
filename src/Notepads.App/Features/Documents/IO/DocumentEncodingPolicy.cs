// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Text;
using Notepads.Features.Documents.Text;
using Notepads.Infrastructure.Diagnostics;
using UtfUnknown;

namespace Notepads.Features.Documents.IO;

internal static partial class DocumentEncodingPolicy
{
    public static bool TryGuessEncoding(Stream stream, out Encoding encoding)
    {
        encoding = null;

        try
        {
            var result = CharsetDetector.DetectFromStream(stream);
            if (result.Detected?.Encoding != null) // Detected can be null
            {
                encoding = AnalyzeAndGuessEncoding(result);
                return true;
            }
            else if (stream.Length > 0) // We do not care about empty file
            {
                AnalyticsService.TrackEvent("UnableToDetectEncoding");
            }
        }
        catch (Exception)
        {
            AnalyticsService.TrackEvent("TryGuessEncodingFailedWithException");
        }

        return false;
    }

    private static Encoding AnalyzeAndGuessEncoding(DetectionResult result)
    {
        Encoding encoding = result.Detected.Encoding;
        var confidence = result.Detected.Confidence;
        var foundBetterMatch = false;

        // Let's treat ASCII as UTF-8 for better accuracy
        if (EncodingCatalog.Equals(encoding, Encoding.ASCII)) encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        // If confidence is above 80%, we should just use it
        if (confidence > 0.80f && result.Details.Count == 1) return NormalizeGuessedEncoding(encoding);

        // Try find a better match based on User's current Windows ANSI code page
        // Priority: UTF-8 > SystemDefaultANSIEncoding (Codepage: 0) > CurrentCultureANSIEncoding
        if (encoding is not UTF8Encoding)
        {
            EncodingCatalog.TryGetSystemDefaultANSIEncoding(out var systemDefaultEncoding);
            EncodingCatalog.TryGetCurrentCultureANSIEncoding(out var currentCultureEncoding);
            var bestPriority = int.MaxValue;
            foreach (var detail in result.Details)
            {
                if (detail.Confidence <= 0.5f)
                {
                    continue;
                }
                var priority = detail.Encoding is UTF8Encoding ? 0 :
                    systemDefaultEncoding != null && EncodingCatalog.Equals(systemDefaultEncoding, detail.Encoding) ? 1 :
                    currentCultureEncoding != null && EncodingCatalog.Equals(currentCultureEncoding, detail.Encoding) ? 2 : int.MaxValue;
                if (priority < bestPriority)
                {
                    bestPriority = priority;
                    foundBetterMatch = true;
                    encoding = detail.Encoding;
                    confidence = detail.Confidence;
                }
            }
        }

        // We should fall back to UTF-8 and give it a try if:
        // 1. Detected Encoding is not UTF-8
        // 2. Detected Encoding is not SystemDefaultANSIEncoding (Codepage: 0)
        // 3. Detected Encoding is not CurrentCultureANSIEncoding
        // 4. Confidence of detected Encoding is below 50%
        if (!foundBetterMatch && confidence < 0.5f)
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        }

        return NormalizeGuessedEncoding(encoding);
    }

    // Detection examines a prefix; invalid UTF-8 later in the same source
    // must reject the candidate and admit a complete ANSI retry.
    private static Encoding NormalizeGuessedEncoding(Encoding encoding) =>
        encoding is UTF8Encoding ? new UTF8Encoding(false, true) : encoding;
}
