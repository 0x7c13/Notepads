// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.IO;
using Notepads.Features.Preferences;
using Notepads.Features.WebSearch;
using Notepads.Infrastructure.DocumentAssets;
using Notepads.Infrastructure.Shell;
using Notepads.Presentation.Controls.FilePicker;
using Notepads.Presentation.Controls.Print;
using Notepads.Presentation.Controls.Markdown;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Views.MainPage;
using Notepads.Presentation.Workspace.Activation;
using NotepadsIntegrationTests;
using Windows.ApplicationModel;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Media;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class ShellWorkflowTests
{
    internal static async Task RunActivationAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var simple = await host.Folder.CreateFileAsync("simple.txt");
        var wideSpace = await host.Folder.CreateFileAsync("simple.txt\u3000copy name.txt");
        var leadingSpace = await host.Folder.CreateFileAsync("\u00a0simple.txt");
        var spaced = await host.Folder.CreateFileAsync("space name.txt");
        var executablePrefix = await host.Folder.CreateFileAsync("Notepads.exe notes.txt");
        var prefixed = await host.Folder.CreateFileAsync("Notepads notes.txt");
        var extensionless = await host.Folder.CreateFileAsync("Notepads");
        await FileIO.WriteTextAsync(simple, "simple");
        await FileIO.WriteTextAsync(spaced, "space");
        var child = await host.Folder.CreateFolderAsync("nested");
        await child.CreateFileAsync("notes.txt"); // A wrong alias split would silently open this file.
        await host.Folder.CreateFileAsync("child.txt"); // Must not win when the alias argument resolves under nested.
        var nested = await child.CreateFileAsync("child.txt");
        var prefixedDirectory = await host.Folder.CreateFolderAsync("Notepads.exe nested");
        var literalChild = await prefixedDirectory.CreateFileAsync("child.txt");
        await FileIO.WriteTextAsync(nested, "child");
        var cases = new[]
        {
            (host.Folder.Path, "notepads simple.txt", simple),
            (host.Folder.Path, "notepads simple.txt\u3000\"copy name\".txt", wideSpace),
            (host.Folder.Path, "notepads\t\u00a0simple.txt", leadingSpace),
            (host.Folder.Path, "\"space name.txt\"", spaced),
            (child.Path, "\"" + executablePrefix.Path + "\"", executablePrefix),
            (host.Folder.Path, @".\Notepads", extensionless),
            (host.Folder.Path, "\".\\Notepads\"", extensionless),
            (host.Folder.Path, "\".\\Notepads\" simple.txt", simple),
            (host.Folder.Path, @".\Notepads simple.txt", simple),
            (host.Folder.Path, "notepads \"nested\"\\child.txt", nested),
            (host.Folder.Path, "notepads .\\\"space name\".txt simple.txt", spaced),
            (host.Folder.Path, "\"C:\\Program Files\\Notepads-GitHub\" \"space name.txt\"", spaced),
            (host.Folder.Path, @".\Notepads notes.txt", prefixed),
            (child.Path, prefixed.Path, prefixed),
            (host.Folder.Path, @".\Notepads.exe notes.txt", executablePrefix),
            (child.Path, executablePrefix.Path, executablePrefix),
            (host.Folder.Path, @".\Notepads.exe nested\child.txt", literalChild),
            (host.Folder.Path, @".\Notepads.exe nested\drafts\..\child.txt", literalChild),
            (host.Folder.Path, @".\Notepads-GitHub.exe nested\child.txt", nested),
            (child.Path, @"..\Notepads-GitHub.exe nested\..\child.txt", nested),
            (child.Path, @"..\Notepads-GitHub.exe ./nested/../child.txt", nested),
            (host.Folder.Path, "\"C:\\Program Files\"\\Notepads-GitHub.exe \"nested\"\\child.txt", nested),
            (host.Folder.Path, "Notepads-Dev.exe simple.txt", simple),
            (host.Folder.Path, "Notepads-GitHub simple.txt", simple),
            (host.Folder.Path, @"C:\Tools\Notepads-GitHub.exe simple.txt", simple),
            (host.Folder.Path, @".\Notepads-GitHub.exe simple.txt", simple),
            (host.Folder.Path, "NOTEPADS-GITHUB.EXE \"space name.txt\"", spaced),
            (host.Folder.Path, "\"Notepads-GitHub.exe\" simple.txt", simple),
            (host.Folder.Path, "NOTEPADS.EXE \".\\space name.txt\"", spaced),
            (host.Folder.Path, "\"C:\\Program Files\\Notepads\\Notepads.exe\" \"space name.txt\"", spaced),
            (host.Folder.Path, "notepads .\\nested/child.txt", nested),
            (child.Path, "notepads ..\\simple.txt", simple),
            (host.Folder.Path, "notepads \"" + spaced.Path + "\"", spaced)
        };
        foreach (var (directory, command, expected) in cases)
        {
            var resolved = await CommandLineFiles.OpenFileFromCommandLineAsync(directory, command, "Notepads");
            Check(resolved?.IsEqual(expected) == true, "Command-line parsing/opening must resolve the expected scoped file: " + command);
        }
        const string variable = "NOTEPADS_INTEGRATION_DOCUMENT_ROOT";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, host.Folder.Path);
            var resolved = await CommandLineFiles.OpenFileFromCommandLineAsync(child.Path,
                "notepads \"%" + variable + "%\\space name.txt\"", "Notepads");
            Check(resolved?.IsEqual(spaced) == true, "Command-line opening must expand process environment variables before resolving a quoted path.");
            resolved = await CommandLineFiles.OpenFileFromCommandLineAsync(host.Folder.Path,
                "\"%" + variable + "%\"\\Notepads-GitHub.exe \"space name.txt\"", "Notepads");
            Check(resolved?.IsEqual(spaced) == true, "Quoting just the alias directory must still select the document argument.");
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
        foreach (var command in new[] { "", "notepads", "notepads \"unterminated", "notepads missing.txt" })
            Check(await CommandLineFiles.OpenFileFromCommandLineAsync(host.Folder.Path, command, "Notepads") == null,
                "Missing or malformed command-line input must not produce a file: " + command);
        Check(CommandLineFiles.IsFullPath(simple.Path) && !CommandLineFiles.IsFullPath("simple.txt") &&
            !CommandLineFiles.IsFullPath("\\simple.txt"), "Command-line full-path recognition must distinguish absolute, relative and root-relative paths.");
        Check(!CommandLineFiles.IsFullPath(@"C:relative.txt") &&
            CommandLineFiles.GetAbsolutePath(@"C:\Docs", @"C:relative.txt") == @"C:\Docs\relative.txt" &&
            CommandLineFiles.GetAbsolutePath(@"C:\Docs", @"\root.txt") == @"C:\root.txt" &&
            CommandLineFiles.GetAbsolutePath(@"C:\Docs", "//host/share/file.txt") == @"\\host\share\file.txt" &&
            CommandLineFiles.GetAbsolutePath(@"\\wsl$\Ubuntu\src", "/etc/hosts") == @"\\wsl$\Ubuntu\etc\hosts" &&
            CommandLineFiles.GetAbsolutePath(@"\\wsl.localhost\Ubuntu\src", "/etc/hosts") == @"\\wsl.localhost\Ubuntu\etc\hosts",
            "Rooted paths must resolve against the shell's drive or share.");
        var selected = await CommandLineFiles.OpenFileFromCommandLineAsync(host.Folder.Path, "notepads simple.txt", "Notepads");
        Check(await host.Page.OpenFileAsync(selected) && host.Core.GetSelectedReadyEditor().GetText() == "simple",
            "A command-line resolved StorageFile must open through actual MainPage/Core admission.");
        var count = host.Core.GetTabCount();
        Check(!await host.Page.OpenFileAsync(selected) && host.Core.GetTabCount() == count,
            "Reopening the same command-line file must reuse its existing tab.");
        log.AppendLine("PASS: shell/command-line resolves real quoted, relative, absolute and environment paths; malformed/missing input and duplicate admission are preserved.");

        var githubScheme = NotepadsProtocolService.SchemeForPackage("Notepads.GitHub");
        Check(githubScheme == "notepads-github" &&
            NotepadsProtocolService.SchemeForPackage("19282JackieLiu.Notepads-Beta") == "notepads" &&
            NotepadsProtocolService.GetOperationProtocol(new Uri("notepads-github://newinstance"), githubScheme) == NotepadsOperationProtocol.OpenNewInstance &&
            NotepadsProtocolService.GetOperationProtocol(new Uri("notepads://newinstance"), githubScheme) == NotepadsOperationProtocol.Unrecognized,
            "The GitHub channel must route its own protocol without intercepting Store launches.");
        var scheme = NotepadsProtocolService.CurrentScheme;
        var otherScheme = scheme == githubScheme ? "notepads" : githubScheme;
        foreach (var (uri, expected) in new[]
        {
            ($"{scheme}://newinstance", NotepadsOperationProtocol.OpenNewInstance),
            ($"{otherScheme}://newinstance", NotepadsOperationProtocol.Unrecognized),
            ($"{scheme.ToUpperInvariant()}://NEWINSTANCE/", NotepadsOperationProtocol.OpenNewInstance),
            ($"{scheme}://other", NotepadsOperationProtocol.Unrecognized),
            ($"{scheme}://newinstance/extra", NotepadsOperationProtocol.Unrecognized),
            ($"{scheme}://newinstance?payload=1", NotepadsOperationProtocol.Unrecognized),
            ("https://newinstance/", NotepadsOperationProtocol.Unrecognized)
        })
            Check(NotepadsProtocolService.GetOperationProtocol(new Uri(uri)) == expected,
                "Protocol parsing must match the supported operation exactly: " + uri);
        TestLauncher.Reset();
        try
        {
            Check(!await NotepadsProtocolService.LaunchProtocolAsync(NotepadsOperationProtocol.Unrecognized) && TestLauncher.Requests.Count == 0,
                "Unsupported protocol operations must not reach the launch boundary.");
            Check(await NotepadsProtocolService.LaunchProtocolAsync(NotepadsOperationProtocol.OpenNewInstance),
                "Supported protocol launch must return the launcher result.");
            var request = TestLauncher.Requests.Single();
            Check(request.Uri.Scheme == scheme && request.Uri.Host == "newinstance" &&
                request.Options.TargetApplicationPackageFamilyName == Package.Current.Id.FamilyName,
                "New-instance launch must target the current test package family and carry only its operation URI.");
            TestLauncher.Result = false;
            Check(!await NotepadsProtocolService.LaunchProtocolAsync(NotepadsOperationProtocol.OpenNewInstance),
                "A declined OS launch must remain a declined protocol action.");
            TestLauncher.Failure = new IOException("Injected launch failure");
            Check(!await NotepadsProtocolService.LaunchProtocolAsync(NotepadsOperationProtocol.OpenNewInstance),
                "A launcher exception must become protocol failure without escaping to the UI.");
        }
        finally { TestLauncher.Reset(); }
        log.AppendLine("PASS: shell/protocol parsing and launch target/result/error policies execute against the explicit outbound boundary.");
    }

    internal static async Task RunOpenPickerAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        TestFileOpenPicker.Reset();
        try
        {
            var before = host.Core.GetTabCount();
            TestFileOpenPicker.Results.Enqueue(Array.Empty<StorageFile>());
            await host.Page.TestOpenPickerAsync();
            Check(host.Core.GetTabCount() == before, "Canceling an Open picker must not create or close tabs.");
            Check(TestFileOpenPicker.LastCreated.FileTypeFilter.First() == "*" &&
                TestFileOpenPicker.LastCreated.FileTypeFilter.Contains(".txt") &&
                TestFileOpenPicker.LastCreated.FileTypeFilter.Contains(".workbook"),
                "The real open-picker factory must offer all files and supported text documents.");
            var first = await host.Folder.CreateFileAsync("picker-first.INI");
            var second = await host.Folder.CreateFileAsync("picker-second.unknown");
            await FileIO.WriteTextAsync(first, "first");
            await FileIO.WriteTextAsync(second, "second");
            TestFileOpenPicker.Results.Enqueue(new[] { first, second, first });
            await host.Page.TestOpenPickerAsync();
            Check(host.Core.GetTabs().Count(tab => tab.ReadyEditor?.EditingFile?.IsEqual(first) == true) == 1 &&
                host.Core.GetTabs().Count(tab => tab.ReadyEditor?.EditingFile?.IsEqual(second) == true) == 1,
                "Opening multiple picker results must create one tab per distinct file and reuse repeats.");
            Check(host.Core.GetSelectedReadyEditor().EditingFile.IsEqual(first) && host.Core.GetSelectedReadyEditor().GetText() == "first",
                "The final repeated picker result must select its existing document without replacing its text.");
            var culture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
                var picker = FilePickerFactory.GetFileSavePicker(host.Core.GetSelectedReadyEditor());
                Check(picker.SuggestedFileName == "picker-first.INI" &&
                    picker.FileTypeChoices.Keys.First() == "All Supported Files" &&
                    picker.FileTypeChoices["All Supported Files"].Contains(".ini"),
                    "Save As must keep the uppercase name and select the supported group under Turkish casing.");
                var other = host.Core.GetTabs().Single(tab => tab.ReadyEditor?.EditingFile?.IsEqual(second) == true);
                var unknown = FilePickerFactory.GetFileSavePicker(other.ReadyEditor);
                Check(unknown.SuggestedFileName == second.Name && unknown.FileTypeChoices.Keys.First() == "Unknown",
                    "The Save As fixture must distinguish an unknown extension from the supported group.");
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
                TestFileSavePicker.Reset();
            }
            log.AppendLine("PASS: the Save As factory preserves the .INI name and supported group under tr-TR.");
            // Opening the first file closes the startup draft asynchronously.
            // Snapshot only the two file tabs before injecting a picker failure.
            await UntilAsync(() => !host.Page.TestTabCloseTailPending && host.Core.GetTabCount() == 2,
                "Opening the picker results must finish closing the empty startup tab.");
            var retained = host.Core.GetTabs();
            TestFileOpenPicker.Failure = new IOException("Injected picker failure");
            await ChooseDialogAsync(host.Page.TestOpenPickerAsync(), "PrimaryButton", "Injected picker failure");
            Check(host.Core.GetTabs().SequenceEqual(retained), "A picker failure must preserve all existing tabs and their order after the real error dialog closes.");
            await CheckOpenRecentAsync(host, first, second, log);
        }
        finally { TestFileOpenPicker.Reset(); }
        log.AppendLine("PASS: shell/open-picker cancel, multiple results, duplicate reuse and actual error dialog preserve workspace state.");
    }

    private static async Task CheckOpenRecentAsync(FeatureTestHost host, StorageFile first, StorageFile second, StringBuilder log)
    {
        try
        {
            var paths = new HashSet<string>();
            Check(NotepadsMainPage.GetRecentFileLabel(paths, "", "same.txt") == "same.txt" &&
                NotepadsMainPage.GetRecentFileLabel(paths, "", "same.txt") == "same.txt" &&
                NotepadsMainPage.GetRecentFileLabel(paths, null, "other.txt") == "other.txt" && paths.Count == 0,
                "Pathless provider files must keep their names and remain distinct.");
            Check(NotepadsMainPage.GetRecentFileLabel(paths, "", "") == null &&
                NotepadsMainPage.GetRecentFileLabel(paths, " ", "  ") == null &&
                NotepadsMainPage.GetRecentFileLabel(paths, null, null) == null && paths.Count == 0,
                "Providers with neither a usable path nor a name must not create blank menu entries.");
            MRUService.TryClearAll();
            await host.Page.TestMainMenuOpeningAsync();
            Check(!host.Page.TestOpenRecentMenu.IsEnabled && host.Page.TestOpenRecentMenu.Items.Count == 0,
                "An empty recent-file list must not offer an enabled empty submenu.");
            var unopened = await host.Folder.CreateFileAsync("recent-unopened.txt");
            await FileIO.WriteTextAsync(unopened, "opened from recent Ω");
            // Simulate another process saving a file while this window has an empty menu.
            // Exercise the actual flyout subscription, not just the projection helper.
            MRUService.SeedForTest(second, host.Folder, unopened, first, first);
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Closed(object sender, object args) => closed.TrySetResult(true);
            var flyout = host.Page.TestMainFlyout;
            flyout.Closed += Closed;
            try
            {
                host.Page.TestShowMainMenu();
                await UntilAsync(() => host.Page.TestOpenRecentMenu.IsEnabled,
                    "Opening the main menu must pick up files added by another window.");
                flyout.Hide();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                flyout.Closed -= Closed;
                flyout.Hide();
            }
            var recent = host.Page.TestOpenRecentMenu;
            var commands = recent.Items.OfType<MenuFlyoutItem>().ToArray();
            Check(recent.IsEnabled && commands.Length == 4 &&
                commands.Take(3).Select(item => item.Text).SequenceEqual(new[] { second.Path, unopened.Path, first.Path }),
                "Open Recent must retain file order, suppress duplicate paths and omit non-file entries.");
            var count = host.Core.GetTabCount();
            FeatureUI.Invoke(commands.Single(item => item.Text == unopened.Path));
            await UntilAsync(() => host.Core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(unopened) == true &&
                MRUService.MostRecent is StorageFile latest && latest.IsEqual(unopened),
                "The actual recent-file command must open and record its scoped file.");
            await host.Page.TestMainMenuOpeningAsync();
            Check(host.Page.TestOpenRecentMenu.Items.OfType<MenuFlyoutItem>().FirstOrDefault()?.Text == unopened.Path,
                "The next menu opening must reflect the newly opened file first.");
            Check(host.Core.GetTabCount() == count + 1 && host.Core.GetSelectedReadyEditor().GetText() == "opened from recent Ω",
                "Opening an unopened recent file must create one ready tab with the file's content.");
            FeatureUI.Invoke(host.Page.TestOpenRecentMenu.Items.OfType<MenuFlyoutItem>().Single(item => item.Text == first.Path));
            await UntilAsync(() => host.Core.GetSelectedReadyEditor()?.EditingFile?.IsEqual(first) == true,
                "A recent-file command for an existing document must select its existing tab.");
            Check(host.Core.GetTabCount() == count + 1 && host.Core.GetSelectedReadyEditor().GetText() == "first",
                "Reopening a recent document must preserve the workspace count and existing content.");
            var clear = recent.Items.OfType<MenuFlyoutItem>().Last();
            MRUService.FailNextClear = true;
            FeatureUI.Invoke(clear);
            await UntilAsync(() => !MRUService.FailNextClear, "The Clear command must reach the system list.");
            Check(recent.IsEnabled && recent.Items.Contains(clear) && recent.Items.OfType<MenuFlyoutItem>().Any(item => item.Text == unopened.Path),
                "A failed Clear must keep recent files and the retry command available.");
            FeatureUI.Invoke(clear);
            await UntilAsync(() => !host.Page.TestOpenRecentMenu.IsEnabled && host.Page.TestOpenRecentMenu.Items.Count == 0,
                "Clear Recently Opened must rebuild the actual menu as disabled and empty.");
            Check((await MRUService.GetMostRecentlyUsedListAsync()).Count == 0 && host.Core.GetTabCount() == count + 1,
                "Clearing recents must clear the declared list boundary without closing document tabs.");
            MRUService.SeedForTest(first, second);
            await host.Page.TestMainMenuOpeningAsync();
            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<IList<IStorageItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task older = null;
            try
            {
                MRUService.ReadOverride = cancellation =>
                {
                    started.TrySetResult(cancellation);
                    return release.Task;
                };
                host.Page.TestRefreshMenu();
                Check(recent.IsEnabled && !started.Task.IsCompleted,
                    "Updating tab commands must leave the recent menu alone.");
                older = host.Page.TestMainMenuOpeningAsync();
                var olderToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(!older.IsCompleted && !recent.IsEnabled && recent.Items.Count == 0,
                    "A delayed read must not leave stale file commands available.");
                MRUService.ReadOverride = null;
                MRUService.TryClearAll();
                await host.Page.TestMainMenuOpeningAsync();
                Check(olderToken.IsCancellationRequested && !recent.IsEnabled && recent.Items.Count == 0,
                    "Reopening the menu must cancel the old read and see another window's Clear.");
                release.TrySetResult(new IStorageItem[] { first, second });
                await older.WaitAsync(TimeSpan.FromSeconds(10));
                Check(!host.Page.TestOpenRecentMenu.IsEnabled && host.Page.TestOpenRecentMenu.Items.Count == 0 &&
                    (await MRUService.GetMostRecentlyUsedListAsync()).Count == 0,
                    "A late older MRU read cannot resurrect entries after the newer Clear command has published.");
            }
            finally
            {
                MRUService.ReadOverride = null;
                release.TrySetResult(Array.Empty<IStorageItem>());
                if (older != null) await older;
            }
            log.AppendLine("PASS: shell/open-recent filters ordered file entries, opens/reuses actual tabs and clears only the recent list.");
            log.AppendLine("PASS: the main flyout observes cross-window additions and clears, even after a delayed older read.");
        }
        finally { MRUService.FailNextClear = false; MRUService.TryClearAll(); }
    }

    internal static async Task RunOutboundAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var engine = ApplicationPreferences.EditorDefaultSearchEngine;
        var template = ApplicationPreferences.EditorCustomMadeSearchUrl;
        try
        {
            ApplicationPreferences.SetSearchSelection(SearchEngine.Custom, "https://search.example.test/?q={0}");
            var editor = await OpenAsync(host, "web-search.txt", Encoding.UTF8.GetBytes("  https://example.test/path?q=one  \rΩ & two"));
            TestLauncher.Reset();
            editor.TestNativeCore.SetTextSelectionPosition(0, 0);
            await editor.TestNativeCore.SearchInWebAsync();
            Check(TestLauncher.Requests.Count == 0, "Web search without a selection must not dispatch an outbound request.");
            editor.TestNativeCore.SetTextSelectionPosition(0, 35);
            await editor.TestNativeCore.SearchInWebAsync();
            Check(TestLauncher.Requests.Single().Uri.AbsoluteUri == "https://example.test/path?q=one",
                "Selected HTTP(S) URLs must be trimmed and opened directly at the boundary.");
            TestLauncher.Reset();
            editor.TestNativeCore.SetTextSelectionPosition(36, 43);
            await editor.TestNativeCore.SearchInWebAsync();
            Check(TestLauncher.Requests.Single().Uri.AbsoluteUri == "https://search.example.test/?q=%CE%A9%20%26%20two",
                "Selected search text must be escaped once and placed in the configured query template.");

            var nonWeb = await OpenAsync(host, "web-search-scheme.txt", Encoding.UTF8.GetBytes("mailto:user@example.test"));
            nonWeb.TestNativeCore.SelectAll();
            TestLauncher.Reset();
            await nonWeb.TestNativeCore.SearchInWebAsync();
            Check(TestLauncher.Requests.Single().Uri.AbsoluteUri == "https://search.example.test/?q=mailto%3Auser%40example.test",
                "A non-HTTP(S) URI must become search text instead of dispatching its external scheme.");

            var longQuery = new string('x', 2001);
            var longEditor = await OpenAsync(host, "web-search-long.txt", Encoding.UTF8.GetBytes(longQuery));
            longEditor.TestNativeCore.SelectAll();
            TestLauncher.Reset();
            await longEditor.TestNativeCore.SearchInWebAsync();
            Check(TestLauncher.Requests.Single().Uri.Query == "?q=" + new string('x', 2000),
                "Web search must enforce its 2000-character outbound selection limit.");
            foreach (var (selected, expected) in new[]
            {
                (new string('x', 1999) + "😀tail", new string('x', 1999)),
                (new string('x', 1998) + "😀tail", new string('x', 1998) + "😀")
            })
            {
                var scalarEditor = await OpenAsync(host, $"web-search-surrogate-{expected.Length}.txt", Encoding.UTF8.GetBytes(selected));
                scalarEditor.TestNativeCore.SelectAll();
                TestLauncher.Reset();
                await scalarEditor.TestNativeCore.SearchInWebAsync();
                Check(TestLauncher.Requests.Single().Uri.Query == "?q=" + Uri.EscapeDataString(expected) &&
                    scalarEditor.GetText() == selected && !scalarEditor.IsModified,
                    "The 2000-unit query limit preserves a surrogate pair ending at the boundary and backs off before a pair crossing it.");
                Selection(scalarEditor, 0, selected.Length, "Bounded web search preserves the original Unicode selection.");
            }
            foreach (var rejected in new[]
            {
                "https://search.example.test/?q={{0}}",
                "https://search.example.test/?q={1}",
                "file:///C:/search/{0}",
                "https://search.example.test/?q=" + string.Concat(Enumerable.Repeat("{0,999999}", 300))
            })
            {
                TestLauncher.Reset();
                var acceptedEngine = ApplicationPreferences.EditorDefaultSearchEngine;
                var acceptedTemplate = ApplicationPreferences.EditorCustomMadeSearchUrl;
                try
                {
                    ApplicationPreferences.SetSearchSelection(SearchEngine.Custom, rejected);
                    throw new InvalidOperationException("An invalid custom search choice was accepted.");
                }
                catch (ArgumentException) { }
                Check(ApplicationPreferences.EditorDefaultSearchEngine == acceptedEngine &&
                    ApplicationPreferences.EditorCustomMadeSearchUrl == acceptedTemplate &&
                    TestLauncher.Requests.Count == 0 && longEditor.GetText() == longQuery && !longEditor.IsModified,
                    "Invalid custom choices are rejected before persistence or outbound dispatch, preserving the accepted pair and document.");
                Selection(longEditor, 0, 2001, "Rejected custom selection preserves the original query selection.");
            }
            // This template is valid at admission but exceeds the outbound
            // budget with the actual maximum-length query. Exercise the command.
            ApplicationPreferences.SetSearchSelection(SearchEngine.Custom,
                "https://search.example.test/?q=" + string.Concat(Enumerable.Repeat("{0}", 40)));
            TestLauncher.Reset();
            await longEditor.TestNativeCore.SearchInWebAsync();
            Check(TestLauncher.Requests.Count == 0 && longEditor.GetText() == longQuery && !longEditor.IsModified,
                "A valid custom template whose actual expansion exceeds the URL budget never dispatches or alters the document.");
            Selection(longEditor, 0, 2001, "Oversized custom expansion preserves the original query selection.");
            TestLauncher.Reset();
            editor.TestNativeCore.SetTextSelectionPosition(0, 35);
            await editor.TestNativeCore.SearchInWebAsync();
            Check(TestLauncher.Requests.Single().Uri.AbsoluteUri == "https://example.test/path?q=one",
                "A direct HTTP(S) selection remains usable independently of the custom search template.");
            const string formattedTemplate = "https://search.example.test/?q={0,20:ignored}&again={0}&literal={{x}}&scope=中文";
            ApplicationPreferences.SetSearchSelection(SearchEngine.Custom, formattedTemplate);
            TestLauncher.Reset();
            editor.TestNativeCore.SetTextSelectionPosition(36, 43);
            await editor.TestNativeCore.SearchInWebAsync();
            Check(TestLauncher.Requests.Single().Uri.OriginalString == string.Format(formattedTemplate, Uri.EscapeDataString("Ω & two")),
                "Bounded outbound formatting preserves alignment, format specifiers, repeated slots, escaped braces and exactly one query escape.");
            ApplicationPreferences.SetSearchSelection(SearchEngine.Custom, "https://search.example.test/?q={0}");
            TestLauncher.Failure = new IOException("Injected browser failure");
            await longEditor.TestNativeCore.SearchInWebAsync();
            Check(longEditor.GetText() == longQuery && !longEditor.IsModified,
                "An outbound browser failure must preserve document content and clean state.");
            Selection(longEditor, 0, 2001, "An outbound browser failure must preserve selection");
            TestLauncher.Reset();
            await CheckRectangularWebSearchAsync(host);
        }
        finally
        {
            TestLauncher.Reset();
            ApplicationPreferences.SetSearchSelection(engine, template);
        }
        log.AppendLine("PASS: shell/web-search selection admission, direct URLs, bounded template/query expansion, query escaping and failure preservation use the outbound launcher boundary.");
    }

    private static async Task CheckRectangularWebSearchAsync(FeatureTestHost host)
    {
        var text = string.Join("\r", Enumerable.Range(0, 384).Select(i => $"row{i:D3}"));
        var editor = await OpenAsync(host, "web-rectangle.txt", Encoding.UTF8.GetBytes(text));
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
        native.RectangularSelectionAnchor = native.Length;
        native.RectangularSelectionCaret = 0;
        Check(native.Selections == 384, "The reverse rectangle must span all display rows.");
        var expected = core.GetSelectedText().Trim();
        Check(expected.Length > 2000 && await core.ReadWebSearchTextAsync() == expected[..2000],
            "Paged web search preserves reverse rectangle order and separators across the query limit.");

        // Multiple islands on a bidi row may arrive out of logical order.
        // Swap two ranges explicitly so the fallback is independent of fonts.
        var row = native.Selections - 3;
        var anchor = native.GetSelectionNAnchor(row);
        var caret = native.GetSelectionNCaret(row);
        native.SetSelectionNAnchor(row, native.GetSelectionNAnchor(row + 1));
        native.SetSelectionNCaret(row, native.GetSelectionNCaret(row + 1));
        native.SetSelectionNAnchor(row + 1, anchor);
        native.SetSelectionNCaret(row + 1, caret);
        Check(await core.ReadWebSearchTextAsync() == expected[..2000],
            "Out-of-order rectangle ranges use native clipboard order.");

        native.RectangularSelectionCaret = 0;
        var deadline = TimeSpan.FromSeconds(30);
        var first = core.ReadWebSearchTextAsync();
        Check(!first.IsCompleted, "A pending selection read can be superseded by another Ctrl+E.");
        var latest = core.SearchInWebAsync();
        await Task.WhenAll(first, latest).WaitAsync(deadline);
        Check(await first == null && TestLauncher.Requests.Count == 1,
            "The pending read yields no query and only the latest overlapping web search launches.");
        TestLauncher.Reset();
        var pending = core.SearchInWebAsync();
        Check(!pending.IsCompleted, "A large rectangle yields before reading all the selected rows.");
        native.RectangularSelectionCaret = 1;
        await pending.WaitAsync(deadline);
        Check(TestLauncher.Requests.Count == 0 && native.Selections == 384 && !editor.IsModified,
            "Moving a rectangle corner without changing the row count revokes the outbound command.");
        var prior = core.TextWrapping;
        var read = core.ReadWebSearchTextAsync();
        try
        {
            Check(!read.IsCompleted, "Reading the rectangle must cross page boundaries.");
            core.TextWrapping = prior == Windows.UI.Xaml.TextWrapping.Wrap ?
                Windows.UI.Xaml.TextWrapping.NoWrap : Windows.UI.Xaml.TextWrapping.Wrap;
            Check(await read.WaitAsync(deadline) == null, "A wrap change cannot mix separators from two different layouts.");
        }
        finally { core.TextWrapping = prior; }
        var margin = native.GetMarginWidthN(0);
        var beforeResize = core.ReadWebSearchTextAsync();
        try
        {
            Check(!beforeResize.IsCompleted, "The margin must change between pages.");
            native.SetMarginWidthN(0, margin + 10);
            Check(await beforeResize.WaitAsync(deadline) == null, "Changing the text area invalidates a rectangle read.");
        }
        finally { native.SetMarginWidthN(0, margin); }
    }

    internal static async Task RunPrintingAsync(StringBuilder log)
    {
        await WinRtCompletionTests.CheckThrowingCancellationAsync(log);
        await PrintArgs.TestRetirementWaitsAfterCancellationErrorAsync();
        log.AppendLine("PASS: pagination retirement waits for completion when a cancellation callback throws.");
        TestPrintManager.ResetRequests();
        var subscribers = TestPrintManager.SubscriptionCount;
        Canvas canvas;
        try
        {
            await using (var host = await FeatureTestHost.CreateAsync())
            {
                canvas = host.Page.TestPrintCanvas;
                Check(TestPrintManager.SubscriptionCount == subscribers + 1,
                    "The actual MainPage must register exactly one print-task handler while loaded.");
                var first = await OpenAsync(host, "print-first.txt", Encoding.UTF8.GetBytes("first Ω\rnext"));
                first.TestNativeCore.SetTextSelectionPosition(0, 5);
                await host.Page.PrintAsync(first);
                Check(TestPrintManager.ShowCount == 1 && TestPrintManager.LastPrepared.Count == 1 && canvas.Children.Count == 0,
                    "Printing a nonempty attached editor must prepare content and request the print UI once.");
                var firstPage = PrintArgs.CreateTextPage(TestPrintManager.LastPrepared[0], string.Empty, string.Empty);
                Check(PrintText(firstPage) == "first Ω\rnext", "Printing must use the whole document even when only a word is selected.");
                var block = (RichTextBlock)firstPage.FindName("TextContent");
                Check(block.FontFamily.Source == ApplicationPreferences.EditorFontFamily && block.FontSize == ApplicationPreferences.EditorFontSize,
                    "Prepared print content must use the actual configured editor font.");
                var second = await OpenAsync(host, "print-second.txt", Encoding.UTF8.GetBytes("second"));
                await host.Page.PrintAllAsync(host.Core.GetTabs());
                Check(TestPrintManager.ShowCount == 2 && TestPrintManager.LastPrepared.Select(document => document.Text)
                    .SequenceEqual(new[] { "first Ω\rnext", "second" }),
                    "Print All must prepare nonempty documents in tab order and dispatch a single print UI request.");

                var unattached = await host.Core.CreateNewTextEditorAsync("unattached-print");
                try
                {
                    unattached.TypeText("must not print");
                    await host.Page.PrintAsync(unattached);
                    Check(TestPrintManager.ShowCount == 2 && TestPrintManager.LastPrepared.Count == 2 && PrintArgs.PreparedDocuments.Count == 0,
                        "Print admission must reject an editor that does not belong to a workspace tab.");
                }
                finally { await host.Core.DiscardUnattachedEditorAsync(unattached); }

                var empty = await OpenAsync(host, "print-empty.txt", Array.Empty<byte>());
                await host.Page.PrintAsync(empty);
                Check(TestPrintManager.ShowCount == 2 && PrintArgs.PreparedDocuments.Count == 0 && canvas.Children.Count == 0,
                    "An empty document must clear stale print content and never dispatch the chooser.");
                var oversized = await OpenAsync(host, "print-over-limit.txt", Encoding.UTF8.GetBytes(new string('Ω', 524289)));
                await host.Page.PrintAsync(oversized);
                Check(TestPrintManager.ShowCount == 2 && PrintArgs.PreparedDocuments.Count == 0 && canvas.Children.Count == 0,
                    "A document over the 1 MiB native-byte admission limit must not prepare print content or dispatch the chooser.");
                TestPrintManager.Supported = false;
                await host.Page.PrintAsync(second);
                Check(TestPrintManager.ShowCount == 2, "Unsupported printing must not request the OS print chooser.");
                TestPrintManager.Supported = true;
                TestPrintManager.ShowFailure = new IOException("Injected print chooser failure");
                await host.Page.PrintAsync(second);
                Check(TestPrintManager.ShowCount == 3 && canvas.Children.Count == 0 &&
                    second.GetText() == "second" && !second.IsModified,
                    "The real print error handler must contain chooser errors while preserving the document.");
                TestPrintManager.ShowFailure = null;
                await CheckPlainCodePaginationAsync(host, canvas, log);
                await CheckMarkdownPrintPagesAsync(canvas, host.Folder, log);
                await CheckPrintTableRowSpanAsync(canvas, host.Folder, log);
                await CheckEmbeddedPrintNoteAsync(canvas, host.Folder, log);
                await CheckCaseSpecificPrintNoteAsync(canvas, host.Folder, log);
                await CheckSmallPaperNoteLinesAsync(canvas, host.Folder, log);
                await CheckLatePrintNoteLayoutAsync(canvas, host.Folder, log);
                await CheckLateDeepPrintNoteLayoutAsync(canvas, host.Folder, log);
                await CheckFinalPaperNoteAsync(canvas, host.Folder, log);
                await MarkdownPrintImageTests.CheckAnimatedPageImageAsync(canvas, host.Folder, log);
                await CheckLongMarkdownPrintSpoolAsync(canvas, host.Folder, log);
                await MarkdownPrintImageTests.CheckPageAdmissionAsync(canvas, log);

                TestPrintManager.ShowResult = true;
                var requests = TestPrintManager.ShowCount;
                await host.Page.PrintAsync(second);
                Check(TestPrintManager.ShowCount == requests + 1 &&
                      PrintArgs.PreparedDocuments is [{ Text: "second" }],
                    "Once the system shows the dialog, the prepared print request must survive until the task arrives.");
                await host.Page.PrintAsync(first);
                Check(TestPrintManager.ShowCount == requests + 1 &&
                      PrintArgs.PreparedDocuments is [{ Text: "second" }],
                    "A subsequent print command must not replace the pending system request.");
            }
            Check(TestPrintManager.SubscriptionCount == subscribers && canvas.Children.Count == 0 &&
                  PrintArgs.PreparedDocuments.Count == 0,
                "Disposing MainPage must unregister its print-task handler and release the pending request and pages.");
            var formatted = new PrintPageFormat("body Ω", new FontFamily("Consolas"), 16, "Header", "Footer");
            Check(PrintText(formatted) == "body Ω" && ((TextBlock)formatted.FindName("HeaderTextBlock")).Text == "Header" &&
                ((TextBlock)formatted.FindName("FooterTextBlock")).Text == "Footer" &&
                ((StackPanel)formatted.FindName("Header")).Visibility == Visibility.Visible &&
                ((StackPanel)formatted.FindName("Footer")).Visibility == Visibility.Visible,
                "The actual print-page control must retain body, header and footer text.");
            log.AppendLine("PASS: shell/print uses actual content controls, document admission, tab ordering and registration cleanup; OS chooser/spooler is an external gate.");
        }
        finally { TestPrintManager.ResetRequests(); }
    }

    private static async Task CheckPlainCodePaginationAsync(FeatureTestHost host, Canvas canvas, StringBuilder log)
    {
        var json = "{\"value\":\"" + new string('a', 75_000) + "\",\"end\":true}";
        var nearLimitJson = "{\"value\":\"" + new string('a', 792_000) + "\",\"end\":true}";
        var html = "<!doctype html>\r\n" + string.Concat(Enumerable.Range(1, 1200)
            .Select(index => $"<p data-index=\"{index}\">Section {index}</p>\r\n"));
        var longHtml = "<script>" + string.Concat(Enumerable.Repeat("x='🧪';x+='e\u0301';", 7000)) + "</script>";
        foreach (var (name, text) in new[] { ("long.json", json), ("multiline.html", html),
                     ("long.html", longHtml), ("near-limit.json", nearLimitJson) })
        {
            var editor = await OpenAsync(host, name, Encoding.UTF8.GetBytes(text));
            var loadedText = editor.GetText();
            Check(loadedText.ReplaceLineEndings("\n") == text.ReplaceLineEndings("\n"),
                $"The test file {name} must open with its full content.");
            var requests = TestPrintManager.ShowCount;
            await host.Page.PrintAsync(editor);
            Check(TestPrintManager.ShowCount == requests + 1 &&
                  TestPrintManager.LastPrepared is [{ IsMarkdown: false } document] && document.Text == loadedText,
                $"The print command must take a complete raw snapshot of {name}.");
            var pages = new List<FrameworkElement>();
            try
            {
                var printable = new Rect(90, 30, 690, 960);
                pages.AddRange(PrintArgs.PaginateText(canvas, TestPrintManager.LastPrepared[0], new Size(816, 1056), printable,
                    string.Empty, string.Empty, CancellationToken.None));
                Check(pages.Count > 1 && PrintText((PrintPageFormat)pages[0]) == loadedText &&
                      !((RichTextBlockOverflow)pages[^1].FindName("ContinuationPageLinkedContainer")).HasOverflowContent,
                    "Code printed as text must paginate long lines and retain the full source.");
                log.AppendLine($"PASS: {name} flowed {loadedText.Length} UTF-16 units onto {pages.Count} print pages.");
                foreach (var page in new[] { (Page)pages[0], (Page)pages[^1] })
                {
                    page.RequestedTheme = ElementTheme.Dark;
                    canvas.UpdateLayout();
                    var area = (Grid)page.FindName("PrintableArea");
                    var origin = area.TransformToVisual(page).TransformPoint(new Point());
                    Check(page.Background is SolidColorBrush background && background.Color == Windows.UI.Colors.White &&
                          page.HighContrastAdjustment == ElementHighContrastAdjustment.None,
                        "Raw first and continuation pages must have white paper independently of the app theme.");
                    Check(origin.X == printable.X && origin.Y == printable.Y &&
                          area.ActualWidth == printable.Width && area.ActualHeight == printable.Height,
                        "Raw first and continuation pages must honor the printer's asymmetric imageable rectangle.");
                }
            }
            finally
            {
                foreach (var page in pages)
                    canvas.Children.Remove(page);
            }
        }
    }

    private static async Task CheckMarkdownPrintPagesAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        // A short page forces scrolling and a clamped final viewport.
        using var renderer = new MarkdownPrintRenderer(canvas, new Size(380, 245), new Rect(20, 10, 340, 225),
            "Header", "Footer", new FontFamily("Consolas"), 14);
        var document = await folder.CreateFileAsync("print-render.md");
        var prose = string.Join("\n\n", Enumerable.Range(1, 20).Select(number => $"Paragraph {number}"));
        const string fence = "\n\n~~~csharp\nvar text = \"highlighted\";\n~~~\n\n";
        var markdown = "# Print heading\n\n" + prose + fence + prose + fence + "Final paragraph.";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var children = canvas.Children.Count;
        var pages = await renderer.RenderAsync(markdown, document,
            MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView), timeout.Token);
        try
        {
            Check(pages.Count > 2 && pages[^1].Height < pages[0].Height,
                "Rendered Markdown must span multiple pages, with a shorter final page.");
            Check(canvas.Children.Count == children, "The temporary print Markdown view must detach after rendering.");
            var coloredPages = 0;
            for (var index = 0; index < pages.Count; index++)
            {
                var pixels = await DecodePrintPageAsync(pages[index]);
                Check(pixels.Any(channel => channel < 100), "Each rendered page must contain document ink.");
                // The string literals are the only red content in the fixture.
                var hasCodeColor = HasPrintColor(pixels, 2);
                if (index == 0)
                    Check(!hasCodeColor, "The first page must contain no fenced code.");
                if (hasCodeColor)
                    coloredPages++;
            }
            Check(coloredPages == 2, "Fences on two later paper pages must both wait for their own syntax colors.");
            var shortJobPixels = pages.Sum(page => page.PixelCount);
            var shortJobScale = MarkdownPrintRenderer.SubmissionScale(shortJobPixels);
            var longJobScale = MarkdownPrintRenderer.SubmissionScale(shortJobPixels * 1_000);
            Check(shortJobScale == 1 && longJobScale is > 0 and < 1,
                "Large jobs must reduce submission resolution while short jobs retain the full image.");
            var added = 0;
            foreach (var page in pages)
                renderer.SubmitPage(page, shortJobScale, element =>
                {
                    Check(canvas.Children.Count == children + 1, "Submission must mount only the page being sent.");
                    added++;
                });
            Check(canvas.Children.Count == children && added == pages.Count,
                "Submission must detach every rendered page after Windows consumes it.");
            var ranges = new[] { new Windows.Graphics.Printing.PrintPageRange(4),
                new Windows.Graphics.Printing.PrintPageRange(2, 3), new Windows.Graphics.Printing.PrintPageRange(3) };
            Check(PrintArgs.SelectPages(ranges, 5).SequenceEqual(new[] { 3, 1, 2 }),
                "Print submission must keep the requested range order without repeating overlaps.");
            log.AppendLine($"PASS: Markdown paper pagination produced {pages.Count} pages with syntax ink on {coloredPages} separate later pages.");
        }
        finally { Check(canvas.Children.Count == children, "The print canvas must return to its previous state."); }
    }

    private static async Task CheckLongMarkdownPrintSpoolAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        var document = await folder.CreateFileAsync("long-print-spool.md");
        var markdown = string.Join("\n\n", Enumerable.Range(1, 4500)
            .Select(line => $"Paragraph {line:D4} runs through the disk-backed Markdown print spool."));
        using var renderer = new MarkdownPrintRenderer(canvas, new Size(816, 1056), new Rect(60, 36, 696, 984),
            string.Empty, string.Empty, new FontFamily("Consolas"), 14);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var finished = new CancellationTokenSource();
        var startingMemory = Windows.System.MemoryManager.AppMemoryUsage;
        var samplePeak = Task.Run(async () =>
        {
            var peak = startingMemory;
            while (!finished.IsCancellationRequested)
            {
                peak = Math.Max(peak, Windows.System.MemoryManager.AppMemoryUsage);
                await Task.Delay(50).ConfigureAwait(false);
            }
            return peak;
        });
        try
        {
            var pages = await renderer.RenderAsync(markdown, document,
                MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView), timeout.Token);
            Check(pages.Count >= 100, "The spool fixture must fill at least 100 paper pages.");
            Check((await DecodePrintPageAsync(pages[0])).Any(channel => channel < 100) &&
                  (await DecodePrintPageAsync(pages[^1])).Any(channel => channel < 100),
                "The first and last spooled pages must be readable and contain ink.");
            finished.Cancel();
            var peak = await samplePeak;
            log.AppendLine($"PASS: Markdown spool stored {pages.Count} pages, {pages.Sum(page => (long)page.Length) / 1048576d:F1} MiB on disk. " +
                $"Sampled process memory {startingMemory / 1048576d:F1} MiB before and {peak / 1048576d:F1} MiB peak.");
        }
        finally
        {
            finished.Cancel();
            await samplePeak;
        }
    }

    private static async Task CheckPrintTableRowSpanAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        // At this font size, the first row ends inside the second line of the spanning cell.
        const string markdown = """
            <table><tbody>
            <tr><td rowspan="2">One<br>Two<br>Three<br>Four</td><td>First</td></tr>
            <tr><td>Second</td></tr>
            </tbody></table>
            """;
        var file = await folder.CreateFileAsync("print-table-span.md");
        using var renderer = new MarkdownPrintRenderer(canvas, new Size(380, 56), new Rect(20, 8, 340, 40),
            string.Empty, string.Empty, new FontFamily("Consolas"), 14);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pages = await renderer.RenderAsync(markdown, file,
            MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView), timeout.Token);
        Check(pages.Count > 1 && pages[0].Height is > 20 and < 31,
            $"The paper cut must keep the spanning cell's second line intact. First page: {pages[0].Height:F1} DIP.");
        log.AppendLine("PASS: printed HTML tables keep rowspan text intact at a paper boundary.");
    }

    private static async Task CheckEmbeddedPrintNoteAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        var document = await folder.CreateFileAsync("print-note-parent.md");
        var note = await folder.CreateFileAsync("print-note-child.md");
        var image = await folder.CreateFileAsync("print-note-green.svg");
        await FileIO.WriteTextAsync(note, "# Excluded\n\nUnprinted section.\n\n# Included\n\n" +
            "![A green note image](print-note-green.svg)\n\nPrinted section.");
        await FileIO.WriteTextAsync(image, "<svg xmlns='http://www.w3.org/2000/svg' width='96' height='32'>" +
            "<rect width='96' height='32' fill='#008000'/></svg>");
        using var renderer = new MarkdownPrintRenderer(canvas, new Size(440, 440), new Rect(20, 20, 400, 400),
            string.Empty, string.Empty, new FontFamily("Consolas"), 14);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pages = await renderer.RenderAsync("![[print-note-child#Included]]", document,
            MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView), timeout.Token);
        Check(pages.Count == 1 && HasPrintColor(await DecodePrintPageAsync(pages[0]), 1),
            "The rendered print must composite a heading-scoped note and its relative image.");
        log.AppendLine("PASS: printed note embed resolves its heading and draws its relative SVG.");

        // The text stays at the left edge. Only a clipped child should put
        // the three omission dots at the center of the final line.
        static async Task<int> CountDotsAsync(MarkdownPrintRenderer.PageImage printed)
        {
            var pixels = await DecodePrintPageAsync(printed);
            var width = printed.PixelWidth;
            int dots = 0;
            for (int y = 0; y < printed.PixelHeight; y++)
            {
                int runs = 0;
                for (int x = width / 2 - 20; x <= width / 2 + 20; x++)
                {
                    int offset = 4 * (y * width + x);
                    if (pixels[offset] < 100 && pixels[offset - 4] >= 100) runs++;
                }
                dots = Math.Max(dots, runs);
            }
            return dots;
        }

        var extensions = MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView);
        foreach (int lines in new[] { 4, 30 })
        {
            await FileIO.WriteTextAsync(note, string.Join("<br>", Enumerable.Repeat("x", lines)));
            var printed = (await renderer.RenderAsync("![[print-note-child]]", document, extensions, timeout.Token)).Single();
            int dots = await CountDotsAsync(printed);
            Check(dots == (lines == 4 ? 0 : 3) &&
                (await DecodePrintPageAsync(printed)).Take(printed.PixelWidth * 4 * 60).Any(x => x < 100),
                $"Printed note must include text and the expected overflow mark for {lines} lines. Dots={dots}.");
        }

        // The nominal page edge bisects the mark in the capped 224 DIP slot.
        using var small = new MarkdownPrintRenderer(canvas, new Size(440, 256), new Rect(20, 20, 400, 216),
            string.Empty, string.Empty, new FontFamily("Consolas"), 14);
        var split = await small.RenderAsync("![[print-note-child]]", document, extensions, timeout.Token);
        Check(split.Count == 2 && await CountDotsAsync(split[0]) == 0 && await CountDotsAsync(split[1]) == 3,
            "A small paper boundary must leave the complete omission mark on the last page.");

        // A paragraph that would fit on a fresh page has no next page inside
        // a capped note. Print its leading lines rather than moving it away.
        await FileIO.WriteTextAsync(note, "x<br>x\n\n" + string.Join("<br>", Enumerable.Repeat("x", 9)));
        var multi = (await renderer.RenderAsync("![[print-note-child]]", document, extensions, timeout.Token)).Single();
        static async Task<bool> HasMiddleTextAsync(MarkdownPrintRenderer.PageImage page)
        {
            var pixels = await DecodePrintPageAsync(page);
            for (int y = page.PixelHeight / 3; y < 2 * page.PixelHeight / 3; y++)
                for (int x = 2; x < page.PixelWidth / 3; x++)
                    if (pixels[4 * (y * page.PixelWidth + x)] < 100) return true;
            return false;
        }
        Check(await CountDotsAsync(multi) == 3 && await HasMiddleTextAsync(multi),
            "A clipped second paragraph must still draw complete lines above the omission mark.");
        var smallMulti = await small.RenderAsync("![[print-note-child]]", document, extensions, timeout.Token);
        Check(smallMulti.Count == 2 && smallMulti[0].Height > 120 && await HasMiddleTextAsync(smallMulti[0]),
            "Refining a page cut above the omission mark must keep the second paragraph on that page.");

        var inner = await folder.CreateFileAsync("print-note-inner.md");
        await FileIO.WriteTextAsync(inner, string.Join("<br>", Enumerable.Repeat("x", 30)));
        await FileIO.WriteTextAsync(note, "x<br>x\n\n![[print-note-inner]]");
        var nested = (await renderer.RenderAsync("![[print-note-child]]", document, extensions, timeout.Token)).Single();
        Check(await CountDotsAsync(nested) == 3 && await HasMiddleTextAsync(nested),
            "Truncation must preserve nested text even when the embed starts below a paragraph.");

        await FileIO.WriteTextAsync(note, "<table><tbody><tr><td>Head</td></tr><tr><td>" +
            string.Join("<br>", Enumerable.Repeat("x", 30)) + "</td></tr></tbody></table>");
        var table = (await renderer.RenderAsync("![[print-note-child]]", document, extensions, timeout.Token)).Single();
        Check(await HasMiddleTextAsync(table),
            "A tall final table row must retain visible lines instead of being dropped at the preceding row boundary.");

        var tallImage = await folder.CreateFileAsync("print-note-tall.svg");
        await FileIO.WriteTextAsync(tallImage, "<svg xmlns='http://www.w3.org/2000/svg' width='96' height='320'>" +
            "<rect width='96' height='320' fill='#008000'/></svg>");
        await FileIO.WriteTextAsync(note, "![Tall](print-note-tall.svg)");
        var tall = await small.RenderAsync("![[print-note-child]]", document, extensions, timeout.Token);
        Check(tall.Count == 2 && HasPrintColor(await DecodePrintPageAsync(tall[0]), 1) &&
            await CountDotsAsync(tall[0]) == 0 && await CountDotsAsync(tall[1]) == 3,
            "An oversized first image must keep its visible prefix and leave the complete omission mark on the last page.");
    }

    private static async Task CheckSmallPaperNoteLinesAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        const string lines = "One<br>Two<br>Three<br>Four";
        var document = await folder.CreateFileAsync("print-small-note-parent.md");
        var child = await folder.CreateFileAsync("print-small-note-child.md");
        var outer = await folder.CreateFileAsync("print-small-note-outer.md");
        await FileIO.WriteTextAsync(child, lines);
        await FileIO.WriteTextAsync(outer, "![[print-small-note-child]]");
        using var renderer = new MarkdownPrintRenderer(canvas, new Size(380, 56), new Rect(20, 8, 340, 40),
            string.Empty, string.Empty, new FontFamily("Consolas"), 14);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var extensions = MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView);
        var control = await renderer.RenderAsync(lines, document, extensions, timeout.Token);
        Check(control.Count >= 4 && control[0].Height is > 20 and < 31,
            "The small-paper fixture must fit one complete ordinary text line per page.");
        foreach (var target in new[] { "print-small-note-child", "print-small-note-outer" })
        {
            var pages = await renderer.RenderAsync($"![[{target}]]", document, extensions, timeout.Token);
            Check(pages.Count >= 4 && pages.Take(3).All(page => Math.Abs(page.Height - control[0].Height) < 0.25),
                "Direct and nested note text must use complete child lines at a small-paper boundary.");
        }
        await FileIO.WriteTextAsync(child, "# Oversize");
        using var oversizedRenderer = new MarkdownPrintRenderer(canvas, new Size(380, 56), new Rect(20, 8, 340, 40),
            string.Empty, string.Empty, new FontFamily("Consolas"), 24);
        var oversized = await oversizedRenderer.RenderAsync("![[print-small-note-child]]", document, extensions, timeout.Token);
        Check(oversized.Count > 1 && Math.Abs(oversized[0].Height - 40) < 0.25,
            "A child text line taller than the paper must retain the progress fallback.");
        log.AppendLine("PASS: small paper keeps direct and nested note lines intact and advances through oversized lines.");
    }

    private static async Task CheckLatePrintNoteLayoutAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        var document = await folder.CreateFileAsync("print-late-note-parent.md");
        var outer = await folder.CreateFileAsync("print-late-note-outer.md");
        var inner = await folder.CreateFileAsync("print-late-note-inner.md");
        var marker = await folder.CreateFileAsync("print-late-note-marker.svg");
        await FileIO.WriteTextAsync(outer, "Top<br>Middle<br>Third\n\n![[print-late-note-inner]]");
        await FileIO.WriteTextAsync(inner,
            "One<br>Two<br>Three\n\n<p><img src='print-late-note-marker.svg' width='16' height='16'></p>");
        await FileIO.WriteTextAsync(marker, "<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16'>" +
            "<rect width='16' height='16' fill='#008000'/></svg>");
        using var renderer = new MarkdownPrintRenderer(canvas, new Size(380, 56), new Rect(20, 8, 340, 40),
            string.Empty, string.Empty, new FontFamily("Consolas"), 14);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var extensions = MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView);
        const int occurrences = 4;
        var text = string.Join("\n\n", Enumerable.Repeat("![[print-late-note-outer]]", occurrences));
        var pages = await renderer.RenderAsync(text, document, extensions, timeout.Token);
        var markerPages = 0;
        foreach (var page in pages)
            if (HasPrintColor(await DecodePrintPageAsync(page), 1))
                markerPages++;
        Check(markerPages == occurrences,
            $"Repeated notes must both include late nested content. Pages: {pages.Count}, green markers: {markerPages}.");
        log.AppendLine($"PASS: late nested note layout settled across {pages.Count} small pages.");
    }

    private static async Task CheckCaseSpecificPrintNoteAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        const string leaf = "<img src='case-marker.svg' width='16' height='16'>";
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16'>" +
            "<rect width='16' height='16' fill='#008000'/></svg>";
        using var renderer = new MarkdownPrintRenderer(canvas, new Size(380, 480), new Rect(20, 16, 340, 448),
            string.Empty, string.Empty, new FontFamily("Consolas"), 14);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var extensions = MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView);

        async Task<bool> HasMarkerAsync(StorageFolder workspace, bool separateNote)
        {
            var root = await workspace.CreateFileAsync("note.md");
            var marker = await workspace.CreateFileAsync("case-marker.svg");
            await FileIO.WriteTextAsync(marker, svg);
            if (separateNote)
            {
                using var output = new FileStream(Path.Combine(workspace.Path, "NOTE.md"), FileMode.CreateNew, FileAccess.Write);
                output.Write(Encoding.UTF8.GetBytes(leaf));
            }
            else
            {
                // Resolve a case variant of the open note as self, without reading its disk text.
                await FileIO.WriteTextAsync(root, leaf);
            }

            await using var snapshots = new MarkdownPrintNoteSnapshots();
            async Task<bool> PrintHasMarkerAsync(MarkdownPrintRenderer activeRenderer)
            {
                var pages = await activeRenderer.RenderAsync("![[NOTE]]", root, extensions, timeout.Token, snapshots);
                foreach (var page in pages)
                    if (HasPrintColor(await DecodePrintPageAsync(page), 1))
                        return true;
                return false;
            }

            if (separateNote)
            {
                var previousProbe = DocumentSaveTarget.TestNamedMetadataUnavailable;
                var deniedQueries = 0;
                DocumentSaveTarget.TestNamedMetadataUnavailable = _ =>
                {
                    Interlocked.Increment(ref deniedQueries);
                    throw new UnauthorizedAccessException("Print test denies initial identity proof.");
                };
                try
                {
                    Check(!await PrintHasMarkerAsync(renderer) && deniedQueries > 0,
                        "An unknown proof must fall back conservatively without committing an identity result.");
                }
                finally { DocumentSaveTarget.TestNamedMetadataUnavailable = previousProbe; }
            }

            var hasMarker = await PrintHasMarkerAsync(renderer);
            if (separateNote && hasMarker)
            {
                var path = Path.Combine(workspace.Path, "NOTE.md");
                File.Move(path, path + ".moved");
                try
                {
                    using var changedPaper = new MarkdownPrintRenderer(canvas, new Size(340, 420), new Rect(20, 16, 300, 388),
                        string.Empty, string.Empty, new FontFamily("Consolas"), 14);
                    var newAnchor = await workspace.CreateFileAsync("print-case-anchor.md");
                    var priorProbe = DocumentSaveTarget.TestNamedMetadataUnavailable;
                    var reflowQueries = 0;
                    DocumentSaveTarget.TestNamedMetadataUnavailable = _ =>
                    {
                        Interlocked.Increment(ref reflowQueries);
                        throw new UnauthorizedAccessException("Print test denies repeat identity proof.");
                    };
                    try
                    {
                        Check(!await snapshots.SameFileAsync(new MarkdownNoteSource.NoteOrigin(newAnchor, "NOTE.md"),
                                new MarkdownNoteSource.NoteOrigin(newAnchor, "note.md"), timeout.Token) &&
                            await PrintHasMarkerAsync(changedPaper) && reflowQueries == 0,
                            "A verified case-sensitive comparison and note snapshot must survive a new origin, a file move and different paper.");
                    }
                    finally { DocumentSaveTarget.TestNamedMetadataUnavailable = priorProbe; }
                    log.AppendLine("PASS: a moved case-sensitive sibling remains distinct after changing paper.");

                    async Task<int> CountMarkerPixelsAsync(string reference)
                    {
                        var pages = await renderer.RenderAsync($"![[{reference}#Marker]]\n\n# Marker\n\n{leaf}",
                            root, extensions, timeout.Token);
                        var count = 0;
                        foreach (var page in pages)
                        {
                            var pixels = await DecodePrintPageAsync(page);
                            for (var offset = 0; offset < pixels.Length; offset += 4)
                                if (IsPrintColor(pixels, offset, 1))
                                    count++;
                        }
                        return count;
                    }

                    var control = await CountMarkerPixelsAsync("MISS");
                    var expectedDirectoryPath = @"\\?\" + workspace.Path;
                    string directoryProbe = null;
                    var originalProbe = DocumentSaveTarget.TestNamedMetadataUnavailable;
                    DocumentSaveTarget.TestNamedMetadataUnavailable = probe =>
                    {
                        if (probe == workspace.Path || probe == expectedDirectoryPath)
                            directoryProbe = probe;
                        return originalProbe?.Invoke(probe) == true;
                    };
                    try
                    {
                        Check(control > 0 && await CountMarkerPixelsAsync("NOTE") == control,
                            "A fresh request with a missing case-sensitive sibling must not print a heading from the current note.");
                        Check(directoryProbe == expectedDirectoryPath,
                            "Print must open the case-sensitive directory using the Windows extended-length path.");
                    }
                    finally { DocumentSaveTarget.TestNamedMetadataUnavailable = originalProbe; }
                    log.AppendLine("PASS: a missing case-sensitive heading reference prints no substitute from the open note.");
                }
                finally { File.Move(path + ".moved", path); }
            }
            return hasMarker;
        }

        var insensitive = await folder.CreateFolderAsync("print-case-insensitive");
        Check(!await HasMarkerAsync(insensitive, separateNote: false),
            "A differently cased reference to the current note must still be detected as a self-reference.");
        log.AppendLine("PASS: an ordinary case alias remains a print-note self-reference.");

        var unavailable = await folder.CreateFolderAsync("print-case-unavailable");
        var previousMetadata = DocumentSaveTarget.TestNamedMetadataUnavailable;
        var unavailableQueries = 0;
        DocumentSaveTarget.TestNamedMetadataUnavailable = path =>
        {
            if (!path.EndsWith(@"\print-case-unavailable\note.md", StringComparison.OrdinalIgnoreCase))
                return previousMetadata?.Invoke(path) == true;
            Interlocked.Increment(ref unavailableQueries);
            throw new UnauthorizedAccessException("Print test denies case-identity lookup.");
        };
        try
        {
            Check(!await HasMarkerAsync(unavailable, separateNote: false) && unavailableQueries > 0,
                "Without file-identity proof, an inaccessible case alias must not re-read the open document from disk.");
            log.AppendLine("PASS: unavailable case-identity proof preserves print-note self-reference handling.");
        }
        finally { DocumentSaveTarget.TestNamedMetadataUnavailable = previousMetadata; }

        var sensitive = await folder.CreateFolderAsync("print-case-sensitive");
        if (NotepadsEditorTests.DocumentFileWriterTests.TryEnableCaseSensitivity(sensitive, log))
        {
            Check(await HasMarkerAsync(sensitive, separateNote: true),
                "An exact case-sensitive sibling reference must print content from the separate file.");
            log.AppendLine("PASS: print note cycle detection preserves distinct case-sensitive siblings.");
        }
    }

    private static async Task CheckLateDeepPrintNoteLayoutAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        var document = await folder.CreateFileAsync("print-deep-note-parent.md");
        var outer = await folder.CreateFileAsync("print-deep-note-outer.md");
        var middle = await folder.CreateFileAsync("print-deep-note-middle.md");
        var leaf = await folder.CreateFileAsync("print-deep-note-leaf.md");
        var marker = await folder.CreateFileAsync("print-deep-note-marker.svg");
        await FileIO.WriteTextAsync(outer, "Outer one<br>Outer two\n\n![[print-deep-note-middle]]");
        await FileIO.WriteTextAsync(middle, "Middle one<br>Middle two\n\n![[print-deep-note-leaf]]");
        await FileIO.WriteTextAsync(leaf, "One<br>Two<br>Three\n\n<img src='print-deep-note-marker.svg' width='16' height='16'>");
        await FileIO.WriteTextAsync(marker, "<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16'>" +
            "<rect width='16' height='16' fill='#008000'/></svg>");
        using var renderer = new MarkdownPrintRenderer(canvas, new Size(380, 56), new Rect(20, 8, 340, 40),
            string.Empty, string.Empty, new FontFamily("Consolas"), 14);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var extensions = MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView);
        const string source = "![[print-deep-note-outer]]\n\nAfter the embed.";
        async Task<(double[] Heights, int Markers)> RenderAsync(MarkdownPrintRenderer activeRenderer = null,
            MarkdownPrintNoteSnapshots snapshots = null)
        {
            var pages = await (activeRenderer ?? renderer).RenderAsync(source, document, extensions, timeout.Token, snapshots);
            var markers = 0;
            foreach (var page in pages)
                if (HasPrintColor(await DecodePrintPageAsync(page), 1))
                    markers++;
            return (pages.Select(page => page.Height).ToArray(), markers);
        }

        var control = await RenderAsync();
        Check(control.Markers == 1, $"The three-level note must print the innermost image exactly once. Pages: {control.Heights.Length}, green markers: {control.Markers}.");
        log.AppendLine($"PASS: three-level note layout settled across {control.Heights.Length} small pages with its final image intact.");

        var middlePath = middle.Path;
        var leafPath = leaf.Path;
        var previousRead = DocumentAssetClient.TestRead;
        var moved = false;
        var leafReads = 0;
        DocumentAssetClient.TestRead = (_, relative, _, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (Path.GetFileName(relative) != "print-deep-note-leaf.md" || ++leafReads != 1)
                return Task.FromResult<IRandomAccessStream>(null);

            // The broker already captured the leaf. Moving both files now happens
            // after their source was read, before the leaf can trigger a rewind.
            var bytes = File.ReadAllBytes(leafPath);
            File.Move(leafPath, leafPath + ".moved");
            File.Move(middlePath, middlePath + ".moved");
            moved = true;
            return Task.FromResult(new MemoryStream(bytes, writable: false).AsRandomAccessStream());
        };
        try
        {
            var result = await RenderAsync();
            Check(moved && leafReads == 1 && result.Markers == 1 && result.Heights.SequenceEqual(control.Heights),
                $"Moving captured notes during pagination must preserve the note, image and page boundaries. Pages: {result.Heights.Length}, green markers: {result.Markers}, leaf reads: {leafReads}.");
            log.AppendLine("PASS: captured three-level notes keep their content and page boundaries when the source files move during a rewind.");
        }
        finally
        {
            DocumentAssetClient.TestRead = previousRead;
            if (File.Exists(leafPath + ".moved")) File.Move(leafPath + ".moved", leafPath);
            if (File.Exists(middlePath + ".moved")) File.Move(middlePath + ".moved", middlePath);
        }

        moved = false;
        DocumentAssetClient.TestRead = (_, relative, _, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (!moved && Path.GetFileName(relative) == "print-deep-note-leaf.md")
            {
                File.Move(leafPath, leafPath + ".moved");
                moved = true;
            }
            return Task.FromResult<IRandomAccessStream>(null);
        };
        try
        {
            var result = await RenderAsync();
            DocumentAssetClient.TestRead = previousRead;
            var missingFromStart = await RenderAsync();
            Check(moved && result.Markers == 0 && result.Heights.SequenceEqual(missingFromStart.Heights),
                "Moving a note before its first read must paginate like a missing note, using the same placeholder.");
            log.AppendLine("PASS: a note moved before its first read prints the ordinary missing-note placeholder.");
        }
        finally
        {
            DocumentAssetClient.TestRead = previousRead;
            if (File.Exists(leafPath + ".moved")) File.Move(leafPath + ".moved", leafPath);
        }

        await using (var jobSnapshots = new MarkdownPrintNoteSnapshots())
        {
            var first = await RenderAsync(snapshots: jobSnapshots);
            var movedFolder = await folder.CreateFolderAsync("print-moved-notes");
            var movedMiddle = Path.Combine(movedFolder.Path, middle.Name);
            var movedLeaf = Path.Combine(movedFolder.Path, leaf.Name);
            try
            {
                File.Move(middlePath, movedMiddle);
                File.Move(leafPath, movedLeaf);
                using var changedPaper = new MarkdownPrintRenderer(canvas, new Size(410, 62), new Rect(20, 8, 370, 46),
                    string.Empty, string.Empty, new FontFamily("Consolas"), 14);
                var repaginated = await RenderAsync(changedPaper, jobSnapshots);
                var newJob = await RenderAsync(changedPaper);
                Check(first.Markers == 1 && repaginated.Markers == 1 && !repaginated.Heights.SequenceEqual(first.Heights) &&
                      newJob.Markers == 0,
                    "Changing paper keeps the existing request's images and lays out different pages. A fresh request sees missing references.");
                log.AppendLine("PASS: changing paper in the same print request reuses moved note snapshots. A new request sees the missing files.");
            }
            finally
            {
                if (File.Exists(movedLeaf)) File.Move(movedLeaf, leafPath);
                if (File.Exists(movedMiddle)) File.Move(movedMiddle, middlePath);
            }
        }

        var previousPages = await renderer.RenderAsync("A previously rendered document.", document, extensions, timeout.Token);
        var previousEnd = previousPages[^1].Offset + previousPages[^1].Length;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var released = new List<string>();
        var canceled = false;
        var previousRelease = MarkdownPrintNoteSnapshots.TestReleasingBaseline;
        MarkdownPrintNoteSnapshots.TestReleasingBaseline = path =>
        {
            released.Add(path);
            cancellation.Cancel();
        };
        try { await renderer.RenderAsync(source, document, extensions, cancellation.Token); }
        catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token) { canceled = true; }
        finally { MarkdownPrintNoteSnapshots.TestReleasingBaseline = previousRelease; }
        var following = await renderer.RenderAsync("The next document after cancellation.", document, extensions, timeout.Token);
        Check(canceled && released.Count == 3 && released.All(path => !File.Exists(path)) &&
              following[0].Offset == previousEnd && (await DecodePrintPageAsync(previousPages[^1])).Any(channel => channel < 100),
            "Canceling during snapshot release cleans up the note files and rolls back only the canceled document's spooled pages.");
        log.AppendLine("PASS: cancellation during note snapshot release removes the canceled pages and preserves the previous document.");

        await CheckMovedAncestorAsync();
        await CheckCanceledImageReadAsync();

        async Task CheckMovedAncestorAsync()
        {
            var otherDocument = await folder.CreateFileAsync("print-deep-note-other-root.md");
            var bytes = File.ReadAllBytes(leafPath);
            var markerPath = marker.Path;
            var markerBytes = File.ReadAllBytes(markerPath);
            var ancestorMoved = false;
            var usedRootGrant = false;
            var printingOtherRoot = false;
            var usedOtherRootGrant = false;
            var leafReadCount = 0;
            File.Move(leafPath, leafPath + ".moved");
            DocumentAssetClient.TestRead = (grant, relative, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(relative);
                if (printingOtherRoot && name == "print-deep-note-marker.svg" && grant.IsEqual(otherDocument))
                {
                    usedOtherRootGrant = true;
                    return Task.FromResult(new MemoryStream(markerBytes, writable: false).AsRandomAccessStream());
                }
                if (name != "print-deep-note-leaf.md")
                    return Task.FromResult<IRandomAccessStream>(null);
                if (++leafReadCount != 1)
                    return Task.FromResult<IRandomAccessStream>(null);

                // The ancestor used local fallback. The leaf is only available
                // through the still-valid original document's broker grant.
                if (!ancestorMoved)
                {
                    File.Move(middlePath, middlePath + ".moved");
                    ancestorMoved = true;
                }
                usedRootGrant = grant.IsEqual(document) && File.Exists(grant.Path);
                return Task.FromResult(usedRootGrant
                    ? new MemoryStream(bytes, writable: false).AsRandomAccessStream() : null);
            };
            try
            {
                await using var jobSnapshots = new MarkdownPrintNoteSnapshots();
                var result = await RenderAsync(snapshots: jobSnapshots);
                async Task<bool> HasLeafMarkerAsync(StorageFile rootDocument)
                {
                    var pages = await renderer.RenderAsync("![[print-deep-note-leaf]]", rootDocument, extensions,
                        timeout.Token, jobSnapshots);
                    foreach (var page in pages)
                        if (HasPrintColor(await DecodePrintPageAsync(page), 1))
                            return true;
                    return false;
                }

                var hasDirectMarker = await HasLeafMarkerAsync(document);
                Check(ancestorMoved && usedRootGrant && result.Markers == 1 && hasDirectMarker && leafReadCount == 1,
                    "The original grant must resolve an uncaptured leaf after an ancestor moves and reuse it from another parent.");
                log.AppendLine("PASS: moving a captured ancestor before the leaf's first read preserves the original broker grant.");

                File.Move(markerPath, markerPath + ".moved");
                printingOtherRoot = true;
                Check(await HasLeafMarkerAsync(otherDocument) && usedOtherRootGrant && leafReadCount == 1,
                    "Print All must reuse the moved leaf's snapshot while resolving its relative image through the other root's grant.");
                log.AppendLine("PASS: two printed documents reuse the moved note's snapshot and retain their own asset grants.");
            }
            finally
            {
                DocumentAssetClient.TestRead = previousRead;
                if (File.Exists(markerPath + ".moved")) File.Move(markerPath + ".moved", markerPath);
                if (File.Exists(middlePath + ".moved")) File.Move(middlePath + ".moved", middlePath);
                File.Move(leafPath + ".moved", leafPath);
            }
        }

        async Task CheckCanceledImageReadAsync()
        {
            using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var providerCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DocumentAssetClient.TestRead = async (_, relative, _, token) =>
            {
                if (Path.GetFileName(relative) != "print-deep-note-marker.svg")
                    return null;
                using var registration = token.Register(() => providerCanceled.TrySetResult());
                entered.TrySetResult();
                await releaseRead.Task;
                token.ThrowIfCancellationRequested();
                return null;
            };
            var rendering = renderer.RenderAsync(source, document, extensions, jobCancellation.Token);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                jobCancellation.Cancel();
                await providerCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var settled = await Task.WhenAny(rendering, Task.Delay(250));
                Check(settled != rendering, "Print cancellation must wait for the canceled image read to leave its provider.");
            }
            finally
            {
                releaseRead.TrySetResult();
                try { await rendering; }
                catch (OperationCanceledException) when (jobCancellation.IsCancellationRequested) { }
                finally { DocumentAssetClient.TestRead = previousRead; }
            }
            Check(rendering.IsCanceled, "A canceled print image read must not publish pages.");
            log.AppendLine("PASS: cancellation drains the in-flight nested image read before completing.");
        }
    }

    private static async Task CheckFinalPaperNoteAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        var document = await folder.CreateFileAsync("print-final-note-parent.md");
        var note = await folder.CreateFileAsync("print-final-note-child.md");
        var image = await folder.CreateFileAsync("print-final-note-green.svg");
        await FileIO.WriteTextAsync(note, "![Green](print-final-note-green.svg)");
        await FileIO.WriteTextAsync(image, "<svg xmlns='http://www.w3.org/2000/svg' width='64' height='32'>" +
            "<rect width='64' height='32' fill='#008000'/></svg>");
        var source = Encoding.UTF8.GetBytes(string.Join("\n\n", Enumerable.Range(1, 8)
            .Select(index => $"![[print-final-note-missing-{index}]]")) + "\n\n![[print-final-note-child]]");
        var extensions = MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView);
        var theme = new Notepads.Markdown.MarkdownTheme { FontSize = 14, LineHeight = 22, Padding = 0 };
        var view = new Notepads.Markdown.MarkdownView { Width = 380, Height = 700 };
        view.ConfigureForPrinting();
        view.SetTheme(theme);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        canvas.Children.Add(view);
        try
        {
            canvas.UpdateLayout();
            var result = await view.SetDocumentWithExtensionsAsync(Guid.NewGuid(), 1, source, extensions).AsTask(token);
            Check(result.Status == Notepads.Markdown.DocumentUpdateStatus.Ready,
                "Print notes fixture must complete its initial viewport layout.");
            var visible = view.GetVisibleNoteEmbeds();
            Check(visible.Count == 8, "The ordinary viewport must fill all eight note slots.");
            var eighth = visible[^1].Bounds;
            var top = (double)eighth.Y + eighth.Height;
            const double height = 120;
            await using var snapshots = new MarkdownPrintNoteSnapshots();
            await using var notes = new MarkdownPrintNotes(view, document, source, theme, extensions, snapshots);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (view.PreparePrintViewport(top, height) && !await notes.UpdateVisibleAsync(top, height, token))
                {
                    var bitmap = view.RenderPrintPage(top, height, out var end);
                    Check(end >= 0, "The clamped final viewport must still have paper content.");
                    if (bitmap != null)
                    {
                        using var pixels = Windows.Storage.Streams.DataReader.FromBuffer(bitmap.PixelBuffer);
                        var bytes = new byte[pixels.UnconsumedBufferLength];
                        pixels.ReadBytes(bytes);
                        Check(HasPrintColor(bytes, 1),
                            "Off-paper notes must not displace the final printed note and its green SVG.");
                        break;
                    }
                }
                await Task.Delay(40, token);
            }
            log.AppendLine("PASS: a clamped final paper viewport prints the note after eight off-paper notes.");
        }
        finally
        {
            view.Cancel();
            canvas.Children.Remove(view);
        }
    }
    private static async Task<byte[]> DecodePrintPageAsync(MarkdownPrintRenderer.PageImage page)
    {
        using var stream = page.OpenRead();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        return (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage)).DetachPixelData();
    }

    private static bool HasPrintColor(byte[] pixels, int channel)
    {
        for (var i = 0; i < pixels.Length; i += 4)
            if (IsPrintColor(pixels, i, channel))
                return true;
        return false;
    }

    private static bool IsPrintColor(byte[] pixels, int offset, int channel) =>
        pixels[offset + channel] > pixels[offset] + 40 && pixels[offset + channel] > pixels[offset + (3 - channel)] + 40;

    private static string PrintText(PrintPageFormat page) =>
        string.Concat(((RichTextBlock)page.FindName("TextContent")).Blocks.OfType<Paragraph>()
            .SelectMany(paragraph => paragraph.Inlines.OfType<Run>()).Select(run => run.Text));
}
