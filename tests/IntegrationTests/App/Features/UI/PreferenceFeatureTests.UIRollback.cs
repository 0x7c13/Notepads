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
using Windows.Globalization;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests
{
    internal static partial class PreferenceFeatureTests
    {
        private static async Task<TextAndEditorSettingsPage> CheckSettingsWriteRollbackAsync(
            FeatureTestHost host, TextAndEditorSettingsPage settings, StringBuilder log)
        {
            var snapshot = new StoredPreferences(Keys);
            var language = ApplicationLanguages.PrimaryLanguageOverride;
            AdvancedSettingsPage advanced = null;
            try
            {
                void RejectUI(string key, Action change, Func<bool> accepted)
                {
                    var stored = ApplicationSettingsStore.Read(key);
                    var writes = 0;
                    ApplicationPreferences.TestBeforePreferenceWrite = (written, _) =>
                    {
                        ++writes;
                        Check(written == key, "A real settings callback attempts only its intended preference write.");
                        throw new IOException("Injected real settings callback persistence failure.");
                    };
                    try { change(); }
                    finally { ApplicationPreferences.TestBeforePreferenceWrite = null; }
                    Check(writes == 1 && accepted() && SameStoredPreference(stored, ApplicationSettingsStore.Read(key)),
                        "The loaded control rolls back the rejected value without a recursive write: " + key);
                }

                ApplicationPreferences.EditorDefaultDecoding = new UTF8Encoding(false);
                settings.TestRenderEditorChoice();
                var ansi = Named<RadioButton>(settings, "AnsiDecodingRadioButton");
                var auto = Named<RadioButton>(settings, "AutoGuessDecodingRadioButton");
                var decodingWrites = 0;
                TextAndEditorSettingsPage.TestAnsiDecodingUnavailable = true;
                ApplicationPreferences.TestBeforePreferenceWrite = (key, value) =>
                {
                    Check(key == SettingsKey.EditorDefaultDecodingCodePageInt && Equals(value, -1),
                        "The unavailable-ANSI fallback commits the actual automatic-decoding preference.");
                    ++decodingWrites;
                };
                try { ansi.IsChecked = true; }
                finally { ApplicationPreferences.TestBeforePreferenceWrite = null; }
                Check(decodingWrites == 1 && ApplicationPreferences.EditorDefaultDecoding == null && auto.IsChecked == true &&
                    ansi.IsChecked != true && Equals(ApplicationSettingsStore.Read(SettingsKey.EditorDefaultDecodingCodePageInt), -1),
                    "An actual ANSI radio callback persists Auto once and derives the final radio state from that accepted fallback.");
                ApplicationPreferences.EditorDefaultDecoding = new UTF8Encoding(false);
                settings.TestRenderEditorChoice();
                RejectUI(SettingsKey.EditorDefaultDecodingCodePageInt, () => ansi.IsChecked = true,
                    () => ApplicationPreferences.EditorDefaultDecoding is UTF8Encoding &&
                        Named<RadioButton>(settings, "Utf8DecodingRadioButton").IsChecked == true && !auto.IsChecked.GetValueOrDefault());
                TextAndEditorSettingsPage.TestAnsiDecodingUnavailable = false;

                foreach (var bigEndian in new[] { false, true })
                {
                    await CloseSettingsAsync(host.Page);
                    var withoutBom = new UnicodeEncoding(bigEndian, false);
                    ApplicationPreferences.EditorDefaultEncoding = withoutBom;
                    var storedEncoding = ApplicationSettingsStore.Read(SettingsKey.EditorDefaultEncodingSetting);
                    var initializationWrites = 0;
                    ApplicationPreferences.TestBeforePreferenceWrite = (_, _) => ++initializationWrites;
                    try { settings = await SettingsAsync<TextAndEditorSettingsPage>(host.Page, "TextAndEditor"); }
                    finally { ApplicationPreferences.TestBeforePreferenceWrite = null; }
                    Check(initializationWrites == 0 && new[] { "Utf8EncodingRadioButton", "Utf8BomEncodingRadioButton",
                        "Utf16LeBomEncodingRadioButton", "Utf16BeBomEncodingRadioButton" }
                        .All(name => Named<RadioButton>(settings, name).IsChecked != true) &&
                        ApplicationPreferences.EditorDefaultEncoding.CodePage == withoutBom.CodePage &&
                        ApplicationPreferences.EditorDefaultEncoding.Preamble.IsEmpty &&
                        SameStoredPreference(storedEncoding, ApplicationSettingsStore.Read(SettingsKey.EditorDefaultEncodingSetting)),
                        "A real reopened page leaves BOM-less UTF-16 unrepresented without changing the stored encoding.");
                    var withBom = new UnicodeEncoding(bigEndian, true);
                    Named<RadioButton>(settings, bigEndian ? "Utf16BeBomEncodingRadioButton" : "Utf16LeBomEncodingRadioButton").IsChecked = true;
                    Check(ApplicationPreferences.EditorDefaultEncoding.CodePage == withBom.CodePage &&
                        ApplicationPreferences.EditorDefaultEncoding.GetPreamble().SequenceEqual(withBom.GetPreamble()) &&
                        ApplicationSettingsStore.Read(SettingsKey.EditorDefaultEncodingSetting) is ApplicationDataCompositeValue choice &&
                        choice["CodePage"] is int codePage && codePage == withBom.CodePage && choice["EmitBom"] is true,
                        "Choosing the actual UTF-16 BOM radio commits a distinct BOM-bearing default after the unrepresented value.");
                }

                foreach (var (name, key, read) in new (string, string, Func<bool>)[]
                {
                    ("TextWrappingToggle", SettingsKey.EditorDefaultTextWrappingStr, () => ApplicationPreferences.EditorDefaultWordWrap),
                    ("LineHighlighterToggle", SettingsKey.EditorDefaultLineHighlighterViewStateBool, () => ApplicationPreferences.EditorDisplayLineHighlighter),
                    ("LineNumbersToggle", SettingsKey.EditorDefaultDisplayLineNumbersBool, () => ApplicationPreferences.EditorDisplayLineNumbers)
                })
                {
                    var control = Named<ToggleSwitch>(settings, name);
                    var old = read();
                    RejectUI(key, () => control.IsOn = !old, () => read() == old && control.IsOn == old);
                }
                var whitespace = Named<ToggleSwitch>(settings, "WhitespaceToggle");
                var aids = ApplicationPreferences.EditorReadingAids;
                RejectUI("EditorReadingAids", () => whitespace.IsOn = !whitespace.IsOn,
                    () => ApplicationPreferences.EditorReadingAids == aids && whitespace.IsOn == aids.HasFlag(ReadingAids.Whitespace));
                var eol = ApplicationPreferences.EditorDefaultLineEnding;
                var radio = Named<RadioButton>(settings, eol == Notepads.Features.Documents.Contracts.LineEnding.Lf ? "CrlfRadioButton" : "LfRadioButton");
                RejectUI(SettingsKey.EditorDefaultLineEndingStr, () => radio.IsChecked = true,
                    () => ApplicationPreferences.EditorDefaultLineEnding == eol && radio.IsChecked != true);
                var size = Named<ComboBox>(settings, "FontSizePicker");
                var oldSize = ApplicationPreferences.EditorFontSize;
                RejectUI(SettingsKey.EditorFontSizeInt, () => size.SelectedItem = oldSize == 20 ? 14 : 20,
                    () => ApplicationPreferences.EditorFontSize == oldSize && Equals(size.SelectedItem, oldSize));
                foreach (var name in new[] { "FontFamilyPicker", "FontSizePicker", "FontStylePicker", "FontWeightPicker" })
                {
                    var picker = Named<ComboBox>(settings, name);
                    var selected = picker.SelectedItem;
                    var writes = 0;
                    ApplicationPreferences.TestBeforePreferenceWrite = (_, _) => ++writes;
                    try { picker.SelectedItem = null; }
                    finally { ApplicationPreferences.TestBeforePreferenceWrite = null; }
                    Check(writes == 0 && Equals(picker.SelectedItem, selected),
                        "An actual empty AddedItems event restores the accepted combo selection without a write: " + name);
                }

                var family = ApplicationPreferences.EditorFontFamily;
                var acceptedFontSize = ApplicationPreferences.EditorFontSize;
                try
                {
                    const string unavailableFamily = "Notepads unavailable font family regression";
                    var familyPicker = Named<ComboBox>(settings, "FontFamilyPicker");
                    var sizePicker = Named<ComboBox>(settings, "FontSizePicker");
                    Check(!familyPicker.Items.Contains(unavailableFamily) && !sizePicker.Items.Contains(19),
                        "The rollback fixture uses valid accepted values outside the actual picker lists.");
                    ApplicationPreferences.EditorFontFamily = unavailableFamily;
                    ApplicationPreferences.EditorFontSize = 19;
                    settings.TestRenderEditorChoice();
                    Check(familyPicker.SelectedItem == null && sizePicker.SelectedItem == null,
                        "An accepted out-of-list font preference has an explicitly empty picker selection.");
                    RejectUI(SettingsKey.EditorFontFamilyStr,
                        () => familyPicker.SelectedItem = familyPicker.Items.OfType<string>().First(),
                        () => ApplicationPreferences.EditorFontFamily == unavailableFamily && familyPicker.SelectedItem == null);
                    RejectUI(SettingsKey.EditorFontSizeInt,
                        () => sizePicker.SelectedItem = sizePicker.Items.OfType<int>().First(),
                        () => ApplicationPreferences.EditorFontSize == 19 && sizePicker.SelectedItem == null);
                }
                finally
                {
                    ApplicationPreferences.EditorFontFamily = family;
                    ApplicationPreferences.EditorFontSize = acceptedFontSize;
                    settings.TestRenderEditorChoice();
                }

                const string oldTemplate = "https://old-ui.example.test/?q={0}";
                const string newTemplate = "https://new-ui.example.test/?q={0}";
                ApplicationPreferences.SetSearchSelection(SearchEngine.Custom, oldTemplate);
                settings.TestRenderSearchChoice();
                RejectUI(ApplicationPreferences.SearchSelectionKey,
                    () => Named<RadioButton>(settings, "GoogleRadioButton").IsChecked = true,
                    () => ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
                        Named<RadioButton>(settings, "CustomSearchUrlRadioButton").IsChecked == true &&
                        Named<TextBox>(settings, "CustomSearchUrl").IsEnabled);
                ApplicationPreferences.SetSearchSelection(SearchEngine.Google, oldTemplate);
                settings.TestRenderSearchChoice();
                var draft = Named<TextBox>(settings, "CustomSearchUrl");
                draft.Text = newTemplate;
                RejectUI(ApplicationPreferences.SearchSelectionKey,
                    () => Named<RadioButton>(settings, "CustomSearchUrlRadioButton").IsChecked = true,
                    () => ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Google &&
                        ApplicationPreferences.EditorCustomMadeSearchUrl == oldTemplate && draft.Text == newTemplate &&
                        Named<TextBlock>(settings, "CustomUrlErrorReport").Visibility == Visibility.Visible);
                settings.TestRenderSearchChoice();

                advanced = await SettingsAsync<AdvancedSettingsPage>(host.Page, "Advanced");
                foreach (var (name, key, read) in new (string, string, Func<bool>)[]
                {
                    ("ShowStatusBarToggleSwitch", SettingsKey.EditorShowStatusBarBool, () => ApplicationPreferences.ShowStatusBar),
                    ("EnableSmartCopyToggleSwitch", SettingsKey.EditorEnableSmartCopyBool, () => ApplicationPreferences.IsSmartCopyEnabled),
                    ("ExitWhenLastTabClosedToggleSwitch", SettingsKey.ExitWhenLastTabClosed, () => ApplicationPreferences.ExitWhenLastTabClosed),
                    ("AlwaysOpenNewWindowToggleSwitch", SettingsKey.AlwaysOpenNewWindowBool, () => ApplicationPreferences.AlwaysOpenNewWindow)
                })
                {
                    var control = Named<ToggleSwitch>(advanced, name);
                    var old = read();
                    RejectUI(key, () => control.IsOn = !old, () => read() == old && control.IsOn == old);
                }
                var snapshots = Named<ToggleSwitch>(advanced, "EnableSessionSnapshotToggleSwitch");
                var oldSnapshot = ApplicationPreferences.IsSessionSnapshotEnabled;
                var snapshotAttempts = 0;
                advanced.TestBeforeSnapshotChange = () => { ++snapshotAttempts; throw new IOException("Injected snapshot setting refusal."); };
                try { snapshots.IsOn = !oldSnapshot; }
                finally { advanced.TestBeforeSnapshotChange = null; }
                Check(snapshotAttempts == 1 && ApplicationPreferences.IsSessionSnapshotEnabled == oldSnapshot && snapshots.IsOn == oldSnapshot,
                    "The actual snapshot toggle callback contains a refused commit and restores its accepted value without recursion; storage faults remain separately qualified.");
                var pickerLanguage = Named<ComboBox>(advanced, "LanguagePicker");
                var selectedLanguage = pickerLanguage.SelectedItem;
                var restart = Named<TextBlock>(advanced, "RestartPrompt");
                var restartVisibility = restart.Visibility;
                var languageAttempts = 0;
                advanced.TestBeforeLanguageChange = _ => { ++languageAttempts; throw new IOException("Injected language override refusal."); };
                try { pickerLanguage.SelectedItem = pickerLanguage.Items.OfType<LanguageItem>().First(item => !Equals(item, selectedLanguage)); }
                finally { advanced.TestBeforeLanguageChange = null; }
                Check(languageAttempts == 1 && ApplicationLanguages.PrimaryLanguageOverride == language &&
                    Equals(pickerLanguage.SelectedItem, selectedLanguage) && restart.Visibility == restartVisibility,
                    "The actual language combo restores the accepted override and derives RestartPrompt from it after a refused commit.");
                pickerLanguage.SelectedItem = null;
                Check(ApplicationLanguages.PrimaryLanguageOverride == language && Equals(pickerLanguage.SelectedItem, selectedLanguage),
                    "The language combo also tolerates an actual empty AddedItems event.");
                log.AppendLine("PASS: Preferences.UIRollback — real loaded Text/Advanced toggles, radio/combo and custom search reject writes without recursion; empty AddedItems and language/restart state recover, snapshot refusal is an injected callback boundary.");
            }
            finally
            {
                ApplicationPreferences.TestBeforePreferenceWrite = null;
                TextAndEditorSettingsPage.TestAnsiDecodingUnavailable = false;
                if (advanced != null) { advanced.TestBeforeLanguageChange = null; advanced.TestBeforeSnapshotChange = null; }
                ApplicationLanguages.PrimaryLanguageOverride = language;
                snapshot.Dispose();
            }
            return await SettingsAsync<TextAndEditorSettingsPage>(host.Page, "TextAndEditor");
        }
    }
}

namespace Notepads.Presentation.Views.Settings
{
    public sealed partial class TextAndEditorSettingsPage
    {
        internal static bool TestAnsiDecodingUnavailable;
        static partial void BeforeAnsiDecodingLookup(ref bool unavailable) => unavailable = TestAnsiDecodingUnavailable;
        internal void TestRenderSearchChoice() => _preferenceCommit.Run(() => { }, RenderSearchEngineControls);
        internal void TestRenderEditorChoice() => _preferenceCommit.Run(() => { }, RenderEditorPreferences);
    }

    public sealed partial class AdvancedSettingsPage
    {
        internal Action<string> TestBeforeLanguageChange;
        internal Action TestBeforeSnapshotChange;
        partial void BeforeLanguageOverrideChanged(string language) => TestBeforeLanguageChange?.Invoke(language);
        partial void BeforeSessionSnapshotChanged() => TestBeforeSnapshotChange?.Invoke();
    }
}
