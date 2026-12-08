// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Text;

namespace Notepads.Infrastructure.Settings;

internal static class SearchTemplateValidator
{
    // Keep raw preferences within a conservative UTF-16 budget for LocalSettings' 8 KiB value limit.
    internal const int MaximumTemplateLength = 4095;
    // Bound formatting work before allocating a URL, including repeated query slots
    // and alignment padding. This is an application budget, not a platform URI limit.
    internal const int MaximumExpandedUrlLength = 64 * 1024;

    internal static bool IsValidCustomTemplate(string template) =>
        TryCreateSearchUri(template, "a", out _);

    // The caller escapes the query once. The same admission protects UI drafts,
    // persisted preferences and the actual outbound query from format expansion.
    internal static bool TryCreateSearchUri(string template, string escapedQuery, out Uri uri)
    {
        uri = null;
        if (template == null || template.Length > MaximumTemplateLength || !IsHttpUrl(template, out _)) return false;
        CompositeFormat format;
        try
        {
            format = CompositeFormat.Parse(template);
        }
        catch (FormatException) { return false; }
        // Exactly argument zero must be used: escaped braces are literal text,
        // and a missing slot or another argument index is not a search template.
        if (format.MinimumArgumentCount != 1) return false;

        var buffer = ArrayPool<char>.Shared.Rent(MaximumExpandedUrlLength);
        try
        {
            if (!buffer.AsSpan(0, MaximumExpandedUrlLength).TryWrite(null, format, out var written, escapedQuery)) return false;
            return IsHttpUrl(new string(buffer, 0, written), out uri);
        }
        finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
    }

    private static bool IsHttpUrl(string value, out Uri uri) => Uri.TryCreate(value, UriKind.Absolute, out uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
