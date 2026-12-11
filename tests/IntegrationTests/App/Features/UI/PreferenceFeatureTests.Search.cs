// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Features.WebSearch;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Views.Settings;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class PreferenceFeatureTests
{
    private static async Task<TextAndEditorSettingsPage> CheckCustomSearchAsync(
        FeatureTestHost host, TextAndEditorSettingsPage settings, StringBuilder log)
    {
        ApplicationPreferences.EditorCustomMadeSearchUrl = string.Empty;
        var custom = Named<RadioButton>(settings, "CustomSearchUrlRadioButton");
        var text = Named<TextBox>(settings, "CustomSearchUrl");
        text.Text = string.Empty;
        async Task BlurAsync()
        {
            Check(text.Focus(FocusState.Programmatic), "The custom URL receives focus.");
            await UntilAsync(() => ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), text),
                "The custom URL owns focus before blur.");
            var blurred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void LostFocus(object sender, RoutedEventArgs args) => blurred.TrySetResult();
            text.LostFocus += LostFocus;
            try
            {
                Check(custom.Focus(FocusState.Programmatic), "The custom URL can lose focus to its radio button.");
                // The production XAML handler was registered before this observer.
                await blurred.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { text.LostFocus -= LostFocus; }
        }
        custom.IsChecked = true;
        text.Text = "invalid";
        await BlurAsync();
        await UntilAsync(() => Named<RadioButton>(settings, "BingRadioButton").IsChecked == true,
            "The routed LostFocus event restores the usable engine after an invalid first URL.");
        Check(ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Bing &&
            Named<RadioButton>(settings, "BingRadioButton").IsChecked == true &&
            ApplicationPreferences.EditorCustomMadeSearchUrl == string.Empty,
            $"An invalid first custom URL restores the usable engine (engine={ApplicationPreferences.EditorDefaultSearchEngine}, " +
            $"Bing={Named<RadioButton>(settings, "BingRadioButton").IsChecked}, URL={ApplicationPreferences.EditorCustomMadeSearchUrl}).");
        Named<RadioButton>(settings, "GoogleRadioButton").IsChecked = true;
        foreach (var invalid in new[] { "invalid Google draft", "https://example.test/?q={{0}}" })
        {
            custom.IsChecked = true;
            text.Text = invalid;
            await BlurAsync();
            await UntilAsync(() => Named<RadioButton>(settings, "GoogleRadioButton").IsChecked == true,
                "An invalid first custom draft restores the selected Google engine.");
            Check(ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Google &&
                ApplicationPreferences.EditorCustomMadeSearchUrl == string.Empty,
                "Restoring the real engine does not commit an invalid or query-free draft, or force Bing.");
        }
        custom.IsChecked = true;
        const string valid = "https://example.test/search?q={0}";
        text.Text = valid;
        await BlurAsync();
        await UntilAsync(() => ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
            ApplicationPreferences.EditorCustomMadeSearchUrl == valid, "The valid URL has reached the persisted preferences.");
        Check(ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
            ApplicationPreferences.EditorCustomMadeSearchUrl == valid, "A valid custom URL is committed.");
        var boundary = "https://example.test/?q={0}&padding=".PadRight(SearchTemplateValidator.MaximumTemplateLength, 'x');
        text.Text = boundary;
        await BlurAsync();
        Check(ApplicationPreferences.EditorCustomMadeSearchUrl == boundary &&
            ReadStoredSearchTemplate() == boundary,
            "The maximum permitted UTF-16 template fits the actual atomic composite in isolated LocalSettings.");
        foreach (var invalid in new[]
        {
            boundary + "x",
            "https://example.test/?q=" + string.Concat(Enumerable.Repeat("{0,999999}", 300))
        })
        {
            text.Text = invalid;
            await BlurAsync();
            Check(ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
                ApplicationPreferences.EditorCustomMadeSearchUrl == boundary && text.Text == invalid &&
                ReadStoredSearchTemplate() == boundary &&
                Named<TextBlock>(settings, "CustomUrlErrorReport").Visibility == Visibility.Visible,
                "Oversized or expansion-heavy drafts stay visible without replacing the usable stored template.");
        }
        const string formatted = "https://example.test/?q={0,20:ignored}&literal={{x}}&scope=中文";
        text.Text = formatted;
        await BlurAsync();
        Check(ApplicationPreferences.EditorCustomMadeSearchUrl == formatted,
            "Bounded formatting retains benign alignment, format specifiers, escaped braces and Unicode.");
        text.Text = valid;
        await BlurAsync();
        var beforeWrite = ApplicationPreferences.TestBeforePreferenceWrite;
        const string retryTemplate = "https://retry.example.test/?q={0}";
        try
        {
            ApplicationPreferences.TestBeforePreferenceWrite = (key, value) =>
            {
                if (key == ApplicationPreferences.SearchSelectionKey) throw new IOException("Injected atomic search-choice settings write failure.");
                beforeWrite?.Invoke(key, value);
            };
            text.Text = retryTemplate;
            await BlurAsync();
            Check(ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
                ApplicationPreferences.EditorCustomMadeSearchUrl == valid && text.Text == retryTemplate &&
                ReadStoredSearchTemplate() == valid &&
                Named<TextBlock>(settings, "CustomUrlErrorReport").Visibility == Visibility.Visible,
                "A settings write failure retains the usable engine and template, and leaves the failed draft visible for retry.");
        }
        finally { ApplicationPreferences.TestBeforePreferenceWrite = beforeWrite; }
        await BlurAsync();
        Check(ApplicationPreferences.EditorCustomMadeSearchUrl == retryTemplate &&
            ReadStoredSearchTemplate() == retryTemplate &&
            Named<TextBlock>(settings, "CustomUrlErrorReport").Visibility == Visibility.Collapsed,
            "Retrying the same valid draft after storage recovers commits it and clears the error.");
        text.Text = valid;
        await BlurAsync();
        text.Text = "invalid again";
        await BlurAsync();
        await UntilAsync(() => Named<TextBlock>(settings, "CustomUrlErrorReport").Visibility == Visibility.Visible,
            "The invalid draft error finishes its routed UI update.");
        Check(custom.IsChecked == true && ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
            ApplicationPreferences.EditorCustomMadeSearchUrl == valid && text.Text == "invalid again" &&
            Named<TextBlock>(settings, "CustomUrlErrorReport").Visibility == Visibility.Visible,
            "Invalid edits preserve the last usable custom URL and show the draft error.");
        await SettingsAsync<AboutPage>(host.Page, "About");
        settings = await SettingsAsync<TextAndEditorSettingsPage>(host.Page, "TextAndEditor");
        Check(Named<RadioButton>(settings, "CustomSearchUrlRadioButton").IsChecked == true &&
            Named<TextBox>(settings, "CustomSearchUrl").Text == valid,
            "Reopening settings restores the committed custom URL.");
        Named<RadioButton>(settings, "DuckDuckGoRadioButton").IsChecked = true;
        Check(!Named<TextBox>(settings, "CustomSearchUrl").IsEnabled &&
            Named<TextBox>(settings, "CustomSearchUrl").Text == valid &&
            ApplicationPreferences.EditorCustomMadeSearchUrl == valid,
            "Rendering another engine retains the committed custom template and discards only its invalid draft.");
        Named<RadioButton>(settings, "CustomSearchUrlRadioButton").IsChecked = true;
        Check(ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
            ApplicationPreferences.EditorCustomMadeSearchUrl == valid &&
            Named<TextBox>(settings, "CustomSearchUrl").IsEnabled,
            "Selecting Custom again commits the retained valid template through the single draft path.");
        Named<RadioButton>(settings, "BingRadioButton").IsChecked = true;
        CheckAtomicSearchSelection(log);
        log.AppendLine("PASS: Preferences.CustomSearch — bounded formats and real LocalSettings limits preserve usable configuration across invalid drafts, failed writes and retry.");
        return settings;
    }

    private static string ReadStoredSearchTemplate() =>
        (ApplicationSettingsStore.Read(ApplicationPreferences.SearchSelectionKey) as Windows.Storage.ApplicationDataCompositeValue)?["Template"] as string;

    private static void CheckAtomicSearchSelection(StringBuilder log)
    {
        using var snapshot = new StoredPreferences(Keys);
        const string oldTemplate = "https://old.example.test/?q={0}";
        const string nextTemplate = "https://next.example.test/?q={0}";
        ApplicationPreferences.SetSearchSelection(SearchEngine.Google, oldTemplate);
        var stored = ApplicationSettingsStore.Read(ApplicationPreferences.SearchSelectionKey);
        var writes = 0;
        ApplicationPreferences.TestBeforePreferenceWrite = (key, _) =>
        {
            ++writes;
            Check(key == ApplicationPreferences.SearchSelectionKey, "A search choice has only one atomic storage target.");
            throw new IOException("Reject the complete custom-template/engine selection.");
        };
        try
        {
            try { ApplicationPreferences.SetSearchSelection(SearchEngine.Custom, nextTemplate); throw new InvalidOperationException("The rejected search selection persisted."); }
            catch (IOException) { }
            Check(writes == 1 && ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Google &&
                ApplicationPreferences.EditorCustomMadeSearchUrl == oldTemplate &&
                SameStoredPreference(stored, ApplicationSettingsStore.Read(ApplicationPreferences.SearchSelectionKey)),
                "Failure preserves the complete old engine/template cache and stored record.");
        }
        finally { ApplicationPreferences.TestBeforePreferenceWrite = null; }
        ApplicationPreferences.Initialize();
        Check(ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Google && ApplicationPreferences.EditorCustomMadeSearchUrl == oldTemplate,
            "Restart after the rejected choice restores the complete old engine and template.");
        writes = 0;
        ApplicationPreferences.TestBeforePreferenceWrite = (_, _) =>
        {
            if (++writes == 2) throw new IOException("The historical second settings write must never exist.");
        };
        try { ApplicationPreferences.SetSearchSelection(SearchEngine.Custom, nextTemplate); }
        finally { ApplicationPreferences.TestBeforePreferenceWrite = null; }
        Check(writes == 1 && ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
            ReadStoredSearchTemplate() == nextTemplate,
            "Selecting a new custom template and engine cannot partially fail on a second write because it performs exactly one.");
        ApplicationSettingsStore.Write(SettingsKey.EditorDefaultSearchEngineStr, "Custom");
        ApplicationSettingsStore.Write(SettingsKey.EditorCustomMadeSearchUrlStr, oldTemplate);
        ApplicationSettingsStore.Write(ApplicationPreferences.SearchSelectionKey, new Windows.Storage.ApplicationDataCompositeValue { ["Version"] = 2 });
        ApplicationPreferences.Initialize();
        Check(ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Bing && ApplicationPreferences.EditorCustomMadeSearchUrl == string.Empty,
            "A present newer-version search choice cannot resurrect obsolete valid legacy scalars.");
        log.AppendLine("PASS: Preferences.AtomicSearch — one complete choice write, failed/restarted preservation, no historical second-write window and absent-only legacy compatibility.");
    }
}
