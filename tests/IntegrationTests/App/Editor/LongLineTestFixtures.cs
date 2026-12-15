// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;

namespace NotepadsEditorTests;

internal static class LongLineTestFixtures
{
    internal const int LongLineBytes = 324379;
    internal const int LongLineIndex = 446;

    // Version 1: ASCII makes byte length independent of locale/newline settings.
    // A complete SVG attribute spans one very long physical HTML line, at the
    // same row and byte length as the optional private reproduction input.
    internal static string CreateHtml()
    {
        var document = new StringBuilder(LongLineBytes + 20_000);
        document.Append("<!doctype html>\n<html><body><svg>\n");
        for (var line = 2; line < LongLineIndex; line++)
            document.Append("<path d=\"M0 0L1 1\"/>\n");
        const string opening = "<path d=\"";
        const string closing = "\"/>";
        const string commands = "M123.45 678.90L234.56 789.01 ";
        document.Append(opening);
        var remaining = LongLineBytes - opening.Length - closing.Length;
        while (remaining >= commands.Length)
        {
            document.Append(commands);
            remaining -= commands.Length;
        }
        document.Append(' ', remaining); // Keep complete SVG commands at the tail.
        document.Append(closing).Append('\n');
        for (var line = 0; line < 64; line++) document.Append("<path d=\"M2 2L3 3\"/>\n");
        return document.Append("</svg></body></html>\n").ToString();
    }
}
