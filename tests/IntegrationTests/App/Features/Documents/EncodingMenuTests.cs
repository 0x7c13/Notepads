// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.Text;
using Notepads.Presentation.Views.MainPage;
using NotepadsIntegrationTests;
using Windows.UI.Xaml.Controls;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class EncodingMenuTests
{
    internal static async Task RunAsync(FeatureTestHost host, StringBuilder log)
    {
        Check(EncodingCatalog.GetEncodingByName("Western (windows-1252)").CodePage == 1252 &&
            EncodingCatalog.GetAllSupportedANSIEncodings().Any(encoding => encoding.CodePage == 1252),
            "Encoding display-name lookup and supported-codepage enumeration retain their distinct dictionary contracts.");
        var page = host.Page;
        page.ShowHideStatusBar(true);
        await UntilAsync(() => page.TestFeatureStatusVisible, "The status bar is loaded.");
        var original = page.TestFeatureEncodingMenu;
        Check(original.Items.Count == 0, "Startup does not construct the unused encoding menu.");
        await OpenAndCheckAsync(page, canReopen: false);
        var entries = original.Items.ToArray();

        var editor = await OpenAsync(host, "encoding-menu.txt", Encoding.UTF8.GetBytes("menu Ω"));
        CheckEncodingIdentity(editor);
        await OpenAndCheckAsync(page, canReopen: true);
        Check(original.Items.SequenceEqual(entries), "Reopening reuses the menu without duplicate entries.");

        page.ShowHideStatusBar(false);
        await UntilAsync(() => !page.TestFeatureStatusVisible, "The status bar unloads.");
        page.ShowHideStatusBar(true);
        await UntilAsync(() => page.TestFeatureStatusVisible, "The status bar reloads.");
        Check(!ReferenceEquals(original, page.TestFeatureEncodingMenu) && page.TestFeatureEncodingMenu.Items.Count == 0,
            "Reloading the status bar recreates a deferred encoding menu.");
        await OpenAndCheckAsync(page, canReopen: true);

        File.Delete(editor.EditingFilePath);
        await editor.TestCheckFileStatusAsync();
        await OpenAndCheckAsync(page, canReopen: false);
        Check(editor.GetText() == "menu Ω", "Refreshing the encoding menu preserves document contents.");
        log.AppendLine("PASS: documents/encoding-menu loads on first open, reuses entries and survives status-bar recreation.");
        log.AppendLine("PASS: documents/encoding-menu refreshes reopen availability for untitled, saved and deleted files.");
        log.AppendLine("PASS: document encoding identity ignores fallback policy while preserving code page and BOM; strict equivalent encodings keep a saved editor clean.");
    }

    private static void CheckEncodingIdentity(Notepads.Presentation.Controls.TextEditor.TextEditor editor)
    {
        Check(EncodingCatalog.Equals(null, null) && !EncodingCatalog.Equals(null, Encoding.UTF8) &&
            !EncodingCatalog.Equals(Encoding.UTF8, null), "Encoding identity has symmetric null semantics.");
        var cases = new (Encoding Normal, Encoding Strict, string Name)[]
        {
            (new UTF8Encoding(false), new UTF8Encoding(false, true), "UTF-8"),
            (new UTF8Encoding(true), new UTF8Encoding(true, true), "UTF-8-BOM"),
            (new UnicodeEncoding(false, false), new UnicodeEncoding(false, false, true), "UTF-16 LE"),
            (new UnicodeEncoding(false, true), new UnicodeEncoding(false, true, true), "UTF-16 LE BOM"),
            (new UnicodeEncoding(true, false), new UnicodeEncoding(true, false, true), "UTF-16 BE"),
            (new UnicodeEncoding(true, true), new UnicodeEncoding(true, true, true), "UTF-16 BE BOM"),
            (new UTF32Encoding(false, false), new UTF32Encoding(false, false, true), "UTF-32 LE"),
            (new UTF32Encoding(false, true), new UTF32Encoding(false, true, true), "UTF-32 LE BOM"),
            (new UTF32Encoding(true, false), new UTF32Encoding(true, false, true), "UTF-32 BE"),
            (new UTF32Encoding(true, true), new UTF32Encoding(true, true, true), "UTF-32 BE BOM")
        };
        foreach (var (normal, strict, name) in cases)
            Check(EncodingCatalog.Equals(normal, strict) && EncodingCatalog.Equals(strict, normal) &&
                EncodingCatalog.GetEncodingName(strict) == name,
                "Strict fallback policy retains the exact named file representation: " + name);
        Check(!EncodingCatalog.Equals(new UTF8Encoding(false, true), new UTF8Encoding(true, true)) &&
            !EncodingCatalog.Equals(new UnicodeEncoding(false, false, true), new UnicodeEncoding(false, true, true)) &&
            !EncodingCatalog.Equals(new UTF32Encoding(false, false, true), new UTF32Encoding(false, true, true)) &&
            !EncodingCatalog.Equals(new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true)) &&
            !EncodingCatalog.Equals(new UTF8Encoding(false, true), new UnicodeEncoding(false, false, true)),
            "Different BOMs, endianness and code pages remain distinct encoding identities.");
        var equivalent = (Encoding)editor.GetEncoding().Clone();
        equivalent.EncoderFallback = EncoderFallback.ExceptionFallback;
        equivalent.DecoderFallback = DecoderFallback.ExceptionFallback;
        var baseline = editor.LastSavedSnapshot;
        var changed = 0;
        void EncodingChanged(object sender, EventArgs args) => changed++;
        editor.EncodingChanged += EncodingChanged;
        try
        {
            Check(!editor.TryChangeEncoding(equivalent) && !editor.IsModified && changed == 0 &&
                ReferenceEquals(editor.LastSavedSnapshot, baseline) && EncodingCatalog.GetEncodingName(equivalent) == "UTF-8",
                "Choosing a strict equivalent of the actual saved UTF-8 encoding cannot create a dirty override or encoding-change event.");
        }
        finally { editor.EncodingChanged -= EncodingChanged; }
    }

    private static async Task OpenAndCheckAsync(NotepadsMainPage page, bool canReopen)
    {
        var menu = page.TestFeatureEncodingMenu;
        var opened = false;
        var closed = false;
        void OnOpened(object sender, object args) => opened = true;
        void OnClosed(object sender, object args) => closed = true;
        menu.Opened += OnOpened;
        menu.Closed += OnClosed;
        try
        {
            page.TestFeatureOpenEncodingMenu();
            await UntilAsync(() => opened, "The real encoding flyout opens and invokes its XAML Opening handler.");
            Check(menu.Items.Count == 2, "The encoding flyout contains exactly its reopen and save groups.");
            var reopen = menu.Items.OfType<MenuFlyoutSubItem>().Single(item => item.Name == "ReopenWithEncoding");
            var save = menu.Items.OfType<MenuFlyoutSubItem>().Single(item => item.Name == "SaveWithEncoding");
            Check(reopen.IsEnabled == canReopen && save.IsEnabled && reopen.Items.Count >= 6 && save.Items.Count >= 4,
                "Encoding choices are populated and availability matches the current document.");
            menu.Hide();
            await UntilAsync(() => closed, "The encoding flyout closes before the next document transition.");
        }
        finally
        {
            menu.Opened -= OnOpened;
            menu.Closed -= OnClosed;
            menu.Hide();
        }
    }
}
