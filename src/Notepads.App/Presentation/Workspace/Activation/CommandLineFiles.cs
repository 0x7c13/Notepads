// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Storage;
using Windows.Storage;

namespace Notepads.Presentation.Workspace.Activation;

public static class CommandLineFiles
{
    public static bool IsFullPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0 &&
        Path.IsPathFullyQualified(path);

    // Resolve against the activating shell, including drive roots, UNC shares
    // and both WSL share names. The receiving process may have another cwd.
    public static string GetAbsolutePath(string basePath, string path) =>
        Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : Path.GetFullPath(path, basePath);

    public static async Task<StorageFile> OpenFileFromCommandLineAsync(string dir, string args, string applicationName)
    {
        string path = null;

        try
        {
            args = ReplaceEnvironmentVariables(args).Trim(' ', '\t');
            var first = ReadToken(args, out int end);
            if (first == null) return null;
            var argument = args.Contains('"') ? first : args;
            if (IsAlias(first, applicationName, end < args.Length))
            {
                argument = args[end..].TrimStart(' ', '\t');
                // A qualified prefix may belong to a literal file like .\Notepads.exe notes.txt.
                if (!args.Contains('"') && Path.GetFileName(first).Length != first.Length &&
                    CanProbeLiteral(argument))
                {
                    var literal = await FileStorage.GetFileAsync(GetAbsolutePath(dir, args));
                    if (literal != null) return literal;
                }
                if (argument.Contains('"')) argument = ReadToken(argument, out _);
            }
            if (!string.IsNullOrWhiteSpace(argument)) path = GetAbsolutePath(dir, argument);
        }
        catch (Exception ex)
        {
            LoggingService.LogError($"[{nameof(CommandLineFiles)}] Failed to parse command line: {args} with Exception: {ex}");
        }

        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        LoggingService.LogInfo($"[{nameof(CommandLineFiles)}] OpenFileFromCommandLine: {path}");

        return await FileStorage.GetFileAsync(path);
    }

    private static string ReplaceEnvironmentVariables(string args)
    {
        if (args.Contains("%homepath%", StringComparison.OrdinalIgnoreCase))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            args = args.Replace("%homedrive%%homepath%", profile, StringComparison.OrdinalIgnoreCase)
                .Replace("%homepath%", profile, StringComparison.OrdinalIgnoreCase);
        }

        if (args.Contains("%localappdata%", StringComparison.OrdinalIgnoreCase))
        {
            args = args.Replace("%localappdata%",
                UserDataPaths.GetDefault().LocalAppData,
                StringComparison.OrdinalIgnoreCase);
        }

        if (args.Contains("%temp%", StringComparison.OrdinalIgnoreCase))
        {
            args = args.Replace("%temp%",
                (string)Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Environment",
                "TEMP",
                Environment.GetEnvironmentVariable("temp")),
                StringComparison.OrdinalIgnoreCase);
        }

        if (args.Contains("%tmp%", StringComparison.OrdinalIgnoreCase))
        {
            args = args.Replace("%tmp%",
                (string)Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Environment",
                "TMP",
                Environment.GetEnvironmentVariable("tmp")),
                StringComparison.OrdinalIgnoreCase);
        }

        return Environment.ExpandEnvironmentVariables(args);
    }

    // Either path may have quotes around just one segment, e.g. "C:\Program Files"\Notepads.exe.
    private static string ReadToken(string args, out int end)
    {
        bool quoted = false;
        for (end = 0; end < args.Length; end++)
        {
            if (args[end] == '"') quoted = !quoted;
            // Other Unicode spaces can be part of the filename.
            else if (!quoted && args[end] is ' ' or '\t') break;
        }
        return quoted ? null : args[..end].Replace("\"", string.Empty);
    }

    private static bool CanProbeLiteral(ReadOnlySpan<char> argument)
    {
        if (argument.IsEmpty || Path.IsPathRooted(argument)) return false;
        // The first segment is attached to the alias. Only reject ".." if it
        // would erase that segment and select a file beside the executable.
        int depth = 0;
        foreach (var range in argument.SplitAny("\\/"))
        {
            var part = argument[range];
            if (range.Start.Value == 0)
            {
                if (part.SequenceEqual(".") || part.SequenceEqual("..")) return false;
                continue;
            }
            if (part.IsEmpty || part.SequenceEqual(".")) continue;
            if (part.SequenceEqual(".."))
            {
                if (--depth < 0) return false;
            }
            else depth++;
        }
        return true;
    }

    private static bool IsAlias(ReadOnlySpan<char> first, string appName, bool hasArgument)
    {
        var token = Path.GetFileName(first);
        if (token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) token = token[..^4];
        // Keep a standalone path like .\Notepads as a document.
        else if (token.Length != first.Length && !hasArgument) return false;
        return token.Equals(appName, StringComparison.OrdinalIgnoreCase) ||
               token.Equals($"{appName}-Dev", StringComparison.OrdinalIgnoreCase) ||
               token.Equals($"{appName}-GitHub", StringComparison.OrdinalIgnoreCase);
    }
}
