// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Text.RegularExpressions;

namespace Notepads.Features.Documents.IO;

public enum InvalidFilenameError
{
    None = 0,
    EmptyOrAllWhitespace,
    ContainsLeadingSpaces,
    ContainsTrailingSpaces,
    ContainsInvalidCharacters,
    InvalidOrNotAllowed,
    TooLong,
}

public static class FileNameRules
{
    private static readonly Regex ReservedDeviceName = new(
        @"^(?:PRN|AUX|CLOCK\$|NUL|CON|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsFilenameValid(string filename, out InvalidFilenameError error)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            error = InvalidFilenameError.EmptyOrAllWhitespace;
            return false;
        }

        if (filename.Length > 255)
        {
            error = InvalidFilenameError.TooLong;
            return false;
        }

        // Check literal spaces. Culture-aware comparisons can skip a soft hyphen.
        if (filename[0] == ' ')
        {
            error = InvalidFilenameError.ContainsLeadingSpaces;
            return false;
        }

        if (filename[^1] == ' ')
        {
            error = InvalidFilenameError.ContainsTrailingSpaces;
            return false;
        }

        // Apply the Windows picker rules even when the shared tests run on another OS.
        foreach (var c in filename)
        {
            if (c is < ' ' or '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
            {
                error = InvalidFilenameError.ContainsInvalidCharacters;
                return false;
            }
        }

        if (filename[^1] == '.' || char.IsWhiteSpace(filename[^1]) || ReservedDeviceName.IsMatch(filename))
        {
            error = InvalidFilenameError.InvalidOrNotAllowed;
            return false;
        }

        error = InvalidFilenameError.None;
        return true;
    }

}
