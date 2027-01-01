// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using System.Threading.Tasks;
using Notepads.Infrastructure.Threading;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Windows.UI.Xaml.Controls;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsEditorTests;

internal static class RegexReplacementProgressTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        var core = new TextEditorCore();
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        try
        {
            foreach (var (pattern, replacement, previous, expected) in new[]
            {
                ("$", "!", false, "a!\rb!"),
                ("^", "> ", true, "> a\r> b"),
                ("^", "", false, "a\rb")
            })
            {
                core.SetText("a\rb");
                native.SetSel(previous ? native.Length : 0, previous ? native.Length : 0);
                var context = new SearchContext(pattern, useRegex: true);
                for (var index = 0; index < 2; ++index)
                    Check((await core.ReplaceAsync(context, replacement, previous)).Status == WinUIEditor.EditorSearchStatus.Found,
                        "Single regex replacement processes each empty match once in the requested direction.");
                Check(core.GetText() == expected, "Repeated Replace advances between lines instead of repeating its empty caret.");
                Check((await core.ReplaceAsync(context, replacement, previous)).Status == WinUIEditor.EditorSearchStatus.NotFound &&
                    core.GetText() == expected, "At the boundary another Replace cannot reprocess the last empty match.");
            }
            foreach (var (pattern, source, replacement, previous, expected) in new[]
            {
                ("a|$", "a", "x", false, "xx"),
                ("a|^", "a", "x", true, "xx"),
                ("a|$", "a", "", false, ""),
                ("a|^", "a", "", true, ""),
                ("😀|$", "😀", "中", false, "中中"),
                ("😀|^", "😀", "中", true, "中中")
            })
            {
                core.SetText(source);
                native.SetSel(previous ? native.Length : 0, previous ? native.Length : 0);
                var mixed = new SearchContext(pattern, useRegex: true);
                for (var index = 0; index < 2; ++index)
                    Check((await core.ReplaceAsync(mixed, replacement, previous)).Status == WinUIEditor.EditorSearchStatus.Found,
                        "A consuming replacement preserves its adjacent, unprocessed empty match.");
                Check(core.GetText() == expected &&
                    (await core.ReplaceAsync(mixed, replacement, previous)).Status == WinUIEditor.EditorSearchStatus.NotFound,
                    "Mixed consuming/empty patterns advance exactly once per match in either direction, including deletion and UTF-8 byte deltas.");
            }
            foreach (var (pattern, replacement, previous, count, expected) in new[]
            {
                ("a*", "x", true, 3, "xxx"),
                ("a|(?<=a)", "x", true, 2, "xx"),
                ("a|$", "", true, 3, ""),
                // ICU advances after an empty match; it does not expose the
                // same-start consuming alternative in these forward patterns.
                ("^|a", "", false, 1, "a"),
                ("(?=a)|a", "", false, 1, "a")
            })
            {
                core.SetText("a");
                native.SetSel(previous ? native.Length : 0, previous ? native.Length : 0);
                var touching = new SearchContext(pattern, useRegex: true);
                for (var index = 0; index < count; ++index)
                    Check((await core.ReplaceAsync(touching, replacement, previous)).Status == WinUIEditor.EditorSearchStatus.Found,
                        "Touching empty/consuming regex matches make finite progress under ICU enumeration.");
                Check(core.GetText() == expected &&
                    (await core.ReplaceAsync(touching, replacement, previous)).Status == WinUIEditor.EditorSearchStatus.NotFound,
                    "Touching-boundary replacement terminates without repeating a skipped empty match.");
            }

            core.SetText("a");
            native.SetSel(1, 1);
            var backwards = new SearchContext("a*", useRegex: true);
            Check((await core.FindAsync(backwards, previous: true, stopAtBoundary: true)).Start == 1 &&
                (await core.FindAsync(backwards, previous: true, stopAtBoundary: true)).Start == 0 &&
                native.SelectionStart == 0 && native.SelectionEnd == 1,
                "Repeated backward Find highlights the consuming match after skipping its touching empty boundary.");
            Check((await core.ReplaceAsync(backwards, "x", previous: true)).Status == WinUIEditor.EditorSearchStatus.Found &&
                core.GetText() == "x", "Replace honors the highlighted consuming match instead of requerying the skipped empty match.");

            foreach (var (source, pattern, following) in new[] { ("a", "a*", 1L), ("a\rb", "a|$", 1L) })
            {
                core.SetText(source);
                native.SetSel(1, 1);
                var direction = new SearchContext(pattern, useRegex: true);
                var emptyBefore = await core.FindAsync(direction, previous: true);
                var consumingBefore = await core.FindAsync(direction, previous: true);
                var emptyAfter = await core.FindAsync(direction);
                Check(emptyBefore.Status == WinUIEditor.EditorSearchStatus.Found && emptyBefore.Start == 1 && emptyBefore.End == 1 &&
                    consumingBefore.Status == WinUIEditor.EditorSearchStatus.Found && consumingBefore.Start == 0 && consumingBefore.End == 1 &&
                    emptyAfter.Status == WinUIEditor.EditorSearchStatus.Found && emptyAfter.Start == following && emptyAfter.End == following,
                    "Changing Find direction from a consuming match visits its touching empty match instead of retaining Replace's exclusion");
                if (source.Length > 1)
                {
                    var next = await core.FindAsync(direction);
                    Check(next.Status == WinUIEditor.EditorSearchStatus.Found && next.Start == 3 && next.End == 3,
                        "Find Next visits the touching empty boundary before the later line end");
                }
            }

            core.SetText("a");
            native.SetSel(0, 0);
            var forwards = new SearchContext("a|$", useRegex: true);
            await core.FindAsync(forwards, stopAtBoundary: true);
            Check((await core.FindAsync(forwards, stopAtBoundary: true)).Start == 1 &&
                (await core.ReplaceAsync(forwards, "x")).Status == WinUIEditor.EditorSearchStatus.Found &&
                core.GetText() == "ax", "An explicitly highlighted empty match remains eligible for replacement.");

            foreach (var (origin, excluded) in new[] { (-1L, -1L), (2L, -1L), (0L, -2L), (0L, 2L) })
            {
                core.SetText("a");
                native.SetSel(0, 0);
                var revision = native.DocumentRevision;
                var selection = native.SelectionRevision;
                try
                {
                    await native.ReplaceRegexWithEmptyExclusionAsync("a", false, "x", origin, false, false, excluded).AsCompletionTask(default);
                    throw new InvalidOperationException("Invalid regex positions were accepted.");
                }
                catch (Exception error) when (error.HResult == unchecked((int)0x80070057)) { }
                Check(core.GetText() == "a" && native.DocumentRevision == revision &&
                    native.SelectionRevision == selection && !native.ReadOnly,
                    "Invalid explicit regex origins/exclusions cannot edit or retain a read lease.");
            }
            core.SetText("a");
            Check((await native.ReplaceRegexWithEmptyExclusionAsync("a*", false, "x", 1, true, false, 1).AsCompletionTask(default)).Status ==
                WinUIEditor.EditorSearchStatus.Found && core.GetText() == "x",
                "The native explicit exclusion suppresses only the touching empty candidate.");
            core.SetText("a\ra");
            Check((await native.ReplaceRegexWithEmptyExclusionAsync("^", false, "x", native.Length, true, true, 0).AsCompletionTask(default)).Status ==
                WinUIEditor.EditorSearchStatus.Found && core.GetText() == "xa\rxa",
                "Replace All ignores a single-replacement exclusion and retains whole-document enumeration.");

            core.SetText("aaa");
            native.SetSel(0, 0);
            var consuming = new SearchContext("a", useRegex: true);
            for (var index = 0; index < 3; ++index)
                Check((await core.ReplaceAsync(consuming, "")).Status == WinUIEditor.EditorSearchStatus.Found,
                    "Adjacent nonempty matches remain eligible after deleting the preceding match.");
            Check(core.GetText() == "" && (await core.ReplaceAsync(consuming, "")).Status == WinUIEditor.EditorSearchStatus.NotFound,
                "Nonempty regex deletion terminates after consuming every match.");
        }
        finally { core.Dispose(); }
        log.AppendLine("PASS: single regex replacement advances empty matches forward/backward, including empty replacement and document boundaries; adjacent consuming matches remain eligible.");
    }
}
