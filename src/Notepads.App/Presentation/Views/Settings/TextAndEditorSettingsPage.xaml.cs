// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Features.WebSearch;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Windows.ApplicationModel.Resources;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace Notepads.Presentation.Views.Settings;

[WinRT.GeneratedBindableCustomProperty]
public sealed partial class FontStyleItem
{
    public FontStyle FontStyle { get; set; }

    public string FontStyleLocalizedName { get; set; }

    public override string ToString() => FontStyleLocalizedName ?? string.Empty;
}

[WinRT.GeneratedBindableCustomProperty]
public sealed partial class FontWeightItem
{
    public FontWeight FontWeight { get; set; }

    public string FontWeightLocalizedName { get; set; }

    public override string ToString() => FontWeightLocalizedName ?? string.Empty;
}

public sealed partial class TextAndEditorSettingsPage : Page
{
    private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForCurrentView();

    private IReadOnlyCollection<string> _availableFonts;
    public IReadOnlyCollection<string> AvailableFonts => _availableFonts ??= FontOptions.GetSystemFontFamilies();

    public int[] AvailableFontSizes = FontOptions.PredefinedFontSizes;

    private IList<FontStyleItem> _availableFontStyles;

    public IList<FontStyleItem> AvailableFontStyles
    {
        get
        {
            if (_availableFontStyles != null)
            {
                return _availableFontStyles;
            }

            _availableFontStyles = new List<FontStyleItem>();
            foreach (var (fontStyleName, fontStyle) in FontOptions.PredefinedFontStylesMap)
            {
                _availableFontStyles.Add(new FontStyleItem()
                {
                    FontStyle = fontStyle.ToFontStyle(),
                    FontStyleLocalizedName = _resourceLoader.GetString($"FontStyle_{fontStyleName}")
                });
            }

            return _availableFontStyles;
        }
    }

    private IList<FontWeightItem> _availableFontWeights;

    public IList<FontWeightItem> AvailableFontWeights
    {
        get
        {
            if (_availableFontWeights != null)
            {
                return _availableFontWeights;
            }

            _availableFontWeights = new List<FontWeightItem>();
            foreach (var (fontWeightName, fontWeight) in FontOptions.PredefinedFontWeightsMap)
            {
                _availableFontWeights.Add(new FontWeightItem()
                {
                    FontWeight = new FontWeight() { Weight = fontWeight },
                    FontWeightLocalizedName = _resourceLoader.GetString($"FontWeight_{fontWeightName}")
                });
            }

            return _availableFontWeights;
        }
    }

    private SettingsContext _context;
    private volatile bool _eventsBound;
    private bool _updatingReadingAidsControls;
    private bool _updatingSearchEngineControls;
    private readonly SettingsPreferenceCommit _preferenceCommit = new();

    public TextAndEditorSettingsPage()
    {
        InitializeComponent();
        InitializeRadioButtonGroup(LineEndingPanel);
        InitializeRadioButtonGroup(EncodingPanel);
        InitializeRadioButtonGroup(DecodingPanel);
        InitializeRadioButtonGroup(TabBehaviorPanel);
        InitializeRadioButtonGroup(SearchEnginePanel);
    }

    private static void InitializeRadioButtonGroup(Panel panel)
    {
        // Preferences initialize before this page joins the visual tree. Explicit
        // groups must distinguish both these panels and retired page instances.
        var groupName = Guid.NewGuid().ToString("N");
        foreach (var button in panel.Children.OfType<RadioButton>()) button.GroupName = groupName;
    }

    internal void Initialize(SettingsContext context)
    {
        if (_context != null)
        {
            if (!ReferenceEquals(_context, context)) throw new InvalidOperationException("A settings page cannot change its window context.");
            return;
        }
        _context = context ?? throw new ArgumentNullException(nameof(context));

        _preferenceCommit.Run(() => { }, RenderEditorPreferences);

        RenderSearchEngineControls();

        Loaded += TextAndEditorSettings_Loaded;
        Unloaded += TextAndEditorSettings_Unloaded;
    }

    private void RenderEditorPreferences()
    {
        TextWrappingToggle.IsOn = (ApplicationPreferences.EditorDefaultWordWrap.ToTextWrapping() == TextWrapping.Wrap);
        LineHighlighterToggle.IsOn = ApplicationPreferences.EditorDisplayLineHighlighter;
        LineNumbersToggle.IsOn = ApplicationPreferences.EditorDisplayLineNumbers;
        RenderReadingAidsControls();
        FontFamilyPicker.SelectedItem = AvailableFonts.Contains(ApplicationPreferences.EditorFontFamily) ? ApplicationPreferences.EditorFontFamily : null;
        FontSizePicker.SelectedItem = AvailableFontSizes.Contains(ApplicationPreferences.EditorFontSize) ? ApplicationPreferences.EditorFontSize : null;
        FontStylePicker.SelectedItem = AvailableFontStyles.FirstOrDefault(style => style.FontStyle == ApplicationPreferences.EditorFontStyle.ToFontStyle());
        FontWeightPicker.SelectedItem = AvailableFontWeights.FirstOrDefault(weight => weight.FontWeight.Weight == ApplicationPreferences.EditorFontWeight);
        FontStylePicker.FontFamily = FontWeightPicker.FontFamily = new FontFamily(ApplicationPreferences.EditorFontFamily);

        InitializeLineEndingSettings();

        InitializeEncodingSettings();

        InitializeDecodingSettings();

        InitializeTabIndentationSettings();
    }

    private void CommitEditorPreference(Action commit) => _preferenceCommit.Run(commit, RenderEditorPreferences);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Initialize(e.Parameter as SettingsContext ?? throw new ArgumentException("Settings navigation requires a context."));
    }

    private void InitializeLineEndingSettings()
    {
        switch (ApplicationPreferences.EditorDefaultLineEnding)
        {
            case LineEnding.Crlf:
                CrlfRadioButton.IsChecked = true;
                break;
            case LineEnding.Cr:
                CrRadioButton.IsChecked = true;
                break;
            case LineEnding.Lf:
                LfRadioButton.IsChecked = true;
                break;
        }
    }

    private void InitializeEncodingSettings()
    {
        if (ApplicationPreferences.EditorDefaultEncoding.CodePage == Encoding.UTF8.CodePage)
        {
            if (EncodingCatalog.Equals(ApplicationPreferences.EditorDefaultEncoding, new UTF8Encoding(false)))
            {
                Utf8EncodingRadioButton.IsChecked = true;
            }
            else
            {
                Utf8BomEncodingRadioButton.IsChecked = true;
            }
        }
        else if (EncodingCatalog.Equals(ApplicationPreferences.EditorDefaultEncoding, new UnicodeEncoding(false, true)))
        {
            Utf16LeBomEncodingRadioButton.IsChecked = true;
        }
        else if (EncodingCatalog.Equals(ApplicationPreferences.EditorDefaultEncoding, new UnicodeEncoding(true, true)))
        {
            Utf16BeBomEncodingRadioButton.IsChecked = true;
        }
        else
        {
            foreach (var button in EncodingPanel.Children.OfType<RadioButton>()) button.IsChecked = false;
        }
    }

    private void InitializeDecodingSettings()
    {
        if (ApplicationPreferences.EditorDefaultDecoding == null)
        {
            AutoGuessDecodingRadioButton.IsChecked = true;
        }
        else if (ApplicationPreferences.EditorDefaultDecoding.CodePage == Encoding.UTF8.CodePage)
        {
            Utf8DecodingRadioButton.IsChecked = true;
        }
        else
        {
            AnsiDecodingRadioButton.IsChecked = true;
        }
    }

    private void InitializeTabIndentationSettings()
    {
        if (ApplicationPreferences.EditorDefaultTabIndents == -1)
        {
            TabDefaultRadioButton.IsChecked = true;
        }
        else if (ApplicationPreferences.EditorDefaultTabIndents == 2)
        {
            TabTwoSpacesRadioButton.IsChecked = true;
        }
        else if (ApplicationPreferences.EditorDefaultTabIndents == 4)
        {
            TabFourSpacesRadioButton.IsChecked = true;
        }
        else if (ApplicationPreferences.EditorDefaultTabIndents == 8)
        {
            TabEightSpacesRadioButton.IsChecked = true;
        }
    }

    private void RenderSearchEngineControls()
    {
        _updatingSearchEngineControls = true;
        try
        {
            var engine = ApplicationPreferences.EditorDefaultSearchEngine;
            BingRadioButton.IsChecked = engine == SearchEngine.Bing;
            GoogleRadioButton.IsChecked = engine == SearchEngine.Google;
            DuckDuckGoRadioButton.IsChecked = engine == SearchEngine.DuckDuckGo;
            CustomSearchUrlRadioButton.IsChecked = engine == SearchEngine.Custom;
            CustomSearchUrl.IsEnabled = engine == SearchEngine.Custom;
            CustomSearchUrl.Text = ApplicationPreferences.EditorCustomMadeSearchUrl;
            CustomUrlErrorReport.Visibility = engine == SearchEngine.Custom &&
                !SearchTemplateValidator.IsValidCustomTemplate(CustomSearchUrl.Text) ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _updatingSearchEngineControls = false; }
    }

    private void TextAndEditorSettings_Loaded(object sender, RoutedEventArgs e)
    {
        if (_eventsBound) return;
        _eventsBound = true;
        ApplicationPreferences.ReadingAidsChanged += ReadingAids_Changed;
        RenderReadingAidsControls();
        TextWrappingToggle.Toggled += TextWrappingToggle_OnToggled;
        LineHighlighterToggle.Toggled += LineHighlighterToggle_OnToggled;
        WhitespaceToggle.Toggled += ReadingAids_OnToggled;
        IndentGuidesToggle.Toggled += ReadingAids_OnToggled;
        BraceMatchingToggle.Toggled += ReadingAids_OnToggled;
        OccurrencesToggle.Toggled += ReadingAids_OnToggled;
        LineNumbersToggle.Toggled += LineNumbersToggle_Toggled;
        FontFamilyPicker.SelectionChanged += FontFamilyPicker_OnSelectionChanged;
        FontSizePicker.SelectionChanged += FontSizePicker_OnSelectionChanged;
        FontStylePicker.SelectionChanged += FontStylePicker_OnSelectionChanged;
        FontWeightPicker.SelectionChanged += FontWeightPicker_OnSelectionChanged;

        CrlfRadioButton.Checked += LineEndingRadioButton_OnChecked;
        CrRadioButton.Checked += LineEndingRadioButton_OnChecked;
        LfRadioButton.Checked += LineEndingRadioButton_OnChecked;

        Utf8EncodingRadioButton.Checked += EncodingRadioButton_Checked;
        Utf8BomEncodingRadioButton.Checked += EncodingRadioButton_Checked;
        Utf16LeBomEncodingRadioButton.Checked += EncodingRadioButton_Checked;
        Utf16BeBomEncodingRadioButton.Checked += EncodingRadioButton_Checked;

        Utf8DecodingRadioButton.Checked += DecodingRadioButton_Checked;
        AnsiDecodingRadioButton.Checked += DecodingRadioButton_Checked;
        AutoGuessDecodingRadioButton.Checked += DecodingRadioButton_Checked;

        TabDefaultRadioButton.Checked += TabBehaviorRadioButton_Checked;
        TabTwoSpacesRadioButton.Checked += TabBehaviorRadioButton_Checked;
        TabFourSpacesRadioButton.Checked += TabBehaviorRadioButton_Checked;
        TabEightSpacesRadioButton.Checked += TabBehaviorRadioButton_Checked;

        BingRadioButton.Checked += SearchEngineRadioButton_Checked;
        GoogleRadioButton.Checked += SearchEngineRadioButton_Checked;
        DuckDuckGoRadioButton.Checked += SearchEngineRadioButton_Checked;
        CustomSearchUrlRadioButton.Checked += SearchEngineRadioButton_Checked;
    }

    private void TextAndEditorSettings_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!_eventsBound) return;
        _eventsBound = false;
        ApplicationPreferences.ReadingAidsChanged -= ReadingAids_Changed;
        TextWrappingToggle.Toggled -= TextWrappingToggle_OnToggled;
        LineHighlighterToggle.Toggled -= LineHighlighterToggle_OnToggled;
        WhitespaceToggle.Toggled -= ReadingAids_OnToggled;
        IndentGuidesToggle.Toggled -= ReadingAids_OnToggled;
        BraceMatchingToggle.Toggled -= ReadingAids_OnToggled;
        OccurrencesToggle.Toggled -= ReadingAids_OnToggled;
        LineNumbersToggle.Toggled -= LineNumbersToggle_Toggled;
        FontFamilyPicker.SelectionChanged -= FontFamilyPicker_OnSelectionChanged;
        FontSizePicker.SelectionChanged -= FontSizePicker_OnSelectionChanged;
        FontStylePicker.SelectionChanged -= FontStylePicker_OnSelectionChanged;
        FontWeightPicker.SelectionChanged -= FontWeightPicker_OnSelectionChanged;

        CrlfRadioButton.Checked -= LineEndingRadioButton_OnChecked;
        CrRadioButton.Checked -= LineEndingRadioButton_OnChecked;
        LfRadioButton.Checked -= LineEndingRadioButton_OnChecked;

        Utf8EncodingRadioButton.Checked -= EncodingRadioButton_Checked;
        Utf8BomEncodingRadioButton.Checked -= EncodingRadioButton_Checked;
        Utf16LeBomEncodingRadioButton.Checked -= EncodingRadioButton_Checked;
        Utf16BeBomEncodingRadioButton.Checked -= EncodingRadioButton_Checked;

        Utf8DecodingRadioButton.Checked -= DecodingRadioButton_Checked;
        AnsiDecodingRadioButton.Checked -= DecodingRadioButton_Checked;
        AutoGuessDecodingRadioButton.Checked -= DecodingRadioButton_Checked;

        TabDefaultRadioButton.Checked -= TabBehaviorRadioButton_Checked;
        TabTwoSpacesRadioButton.Checked -= TabBehaviorRadioButton_Checked;
        TabFourSpacesRadioButton.Checked -= TabBehaviorRadioButton_Checked;
        TabEightSpacesRadioButton.Checked -= TabBehaviorRadioButton_Checked;

        BingRadioButton.Checked -= SearchEngineRadioButton_Checked;
        GoogleRadioButton.Checked -= SearchEngineRadioButton_Checked;
        DuckDuckGoRadioButton.Checked -= SearchEngineRadioButton_Checked;
        CustomSearchUrlRadioButton.Checked -= SearchEngineRadioButton_Checked;
    }

    private void SearchEngineRadioButton_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton radioButton || _updatingSearchEngineControls) return;
        if (ReferenceEquals(radioButton, CustomSearchUrlRadioButton))
        {
            CustomSearchUrl.IsEnabled = true;
            CustomSearchUrl.Focus(FocusState.Programmatic);
            CustomSearchUrl.Select(CustomSearchUrl.Text.Length, 0);
            CustomSearchUrl_TextChanged(null, null);
            return;
        }
        _preferenceCommit.Run(() => ApplicationPreferences.EditorDefaultSearchEngine = radioButton.Name switch
        {
            "BingRadioButton" => SearchEngine.Bing,
            "GoogleRadioButton" => SearchEngine.Google,
            "DuckDuckGoRadioButton" => SearchEngine.DuckDuckGo,
            _ => ApplicationPreferences.EditorDefaultSearchEngine
        }, RenderSearchEngineControls);
    }

    private void TabBehaviorRadioButton_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton radioButton) return;

        CommitEditorPreference(() =>
        {
            switch (radioButton.Tag)
            {
                case "-1":
                    ApplicationPreferences.EditorDefaultTabIndents = -1;
                    break;
                case "2":
                    ApplicationPreferences.EditorDefaultTabIndents = 2;
                    break;
                case "4":
                    ApplicationPreferences.EditorDefaultTabIndents = 4;
                    break;
                case "8":
                    ApplicationPreferences.EditorDefaultTabIndents = 8;
                    break;
            }
            });
    }

    private void EncodingRadioButton_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton radioButton) return;

        CommitEditorPreference(() =>
        {
            switch (radioButton.Tag)
            {
                case "UTF-8":
                    ApplicationPreferences.EditorDefaultEncoding = new UTF8Encoding(false);
                    break;
                case "UTF-8-BOM":
                    ApplicationPreferences.EditorDefaultEncoding = new UTF8Encoding(true);
                    break;
                case "UTF-16 LE BOM":
                    ApplicationPreferences.EditorDefaultEncoding = new UnicodeEncoding(false, true);
                    break;
                case "UTF-16 BE BOM":
                    ApplicationPreferences.EditorDefaultEncoding = new UnicodeEncoding(true, true);
                    break;
            }
            });
    }

    private void DecodingRadioButton_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton radioButton) return;

        CommitEditorPreference(() =>
        {
            switch (radioButton.Tag)
            {
                case "Auto":
                    ApplicationPreferences.EditorDefaultDecoding = null;
                    break;
                case "UTF-8":
                    ApplicationPreferences.EditorDefaultDecoding = new UTF8Encoding(false);
                    break;
                case "ANSI":
                    if (TryGetAnsiDecodingEncoding(out var systemDefaultEncoding))
                    {
                        ApplicationPreferences.EditorDefaultDecoding = systemDefaultEncoding;
                    }
                    else
                    {
                        // Commit the accepted fallback in this transaction;
                        // its final render owns radio synchronization.
                        ApplicationPreferences.EditorDefaultDecoding = null;
                    }
                    break;
            }
            });
    }

    private static bool TryGetAnsiDecodingEncoding(out Encoding encoding)
    {
        encoding = null;
        var unavailable = false;
        BeforeAnsiDecodingLookup(ref unavailable);
        return !unavailable && (EncodingCatalog.TryGetSystemDefaultANSIEncoding(out encoding) ||
            EncodingCatalog.TryGetCurrentCultureANSIEncoding(out encoding));
    }

    static partial void BeforeAnsiDecodingLookup(ref bool unavailable);

    private void LineEndingRadioButton_OnChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton radioButton) return;

        CommitEditorPreference(() =>
        {
            switch (radioButton.Tag)
            {
                case "Crlf":
                    ApplicationPreferences.EditorDefaultLineEnding = LineEnding.Crlf;
                    break;
                case "Cr":
                    ApplicationPreferences.EditorDefaultLineEnding = LineEnding.Cr;
                    break;
                case "Lf":
                    ApplicationPreferences.EditorDefaultLineEnding = LineEnding.Lf;
                    break;
            }
            });
    }

    private void FontFamilyPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitEditorPreference(() =>
        {
            if (e.AddedItems.FirstOrDefault() is string family)
                ApplicationPreferences.EditorFontFamily = new FontFamily(family).Source;
        });
    }

    private void FontSizePicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitEditorPreference(() => { if (e.AddedItems.FirstOrDefault() is int size) ApplicationPreferences.EditorFontSize = size; });
    }

    private void FontStylePicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitEditorPreference(() => { if (e.AddedItems.FirstOrDefault() is FontStyleItem style) ApplicationPreferences.EditorFontStyle = style.FontStyle.ToFontSlant(); });
    }

    private void FontWeightPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitEditorPreference(() => { if (e.AddedItems.FirstOrDefault() is FontWeightItem weight) ApplicationPreferences.EditorFontWeight = weight.FontWeight.Weight; });
    }

    private void TextWrappingToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        CommitEditorPreference(() => ApplicationPreferences.EditorDefaultWordWrap = TextWrappingToggle.IsOn);
    }

    private void LineHighlighterToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        CommitEditorPreference(() => ApplicationPreferences.EditorDisplayLineHighlighter = LineHighlighterToggle.IsOn);
    }

    private void ReadingAids_OnToggled(object sender, RoutedEventArgs e)
    {
        if (!_eventsBound || _updatingReadingAidsControls || sender is not ToggleSwitch toggle) return;
        var flag = ReferenceEquals(toggle, WhitespaceToggle) ? ReadingAids.Whitespace :
            ReferenceEquals(toggle, IndentGuidesToggle) ? ReadingAids.IndentGuides :
            ReferenceEquals(toggle, BraceMatchingToggle) ? ReadingAids.Braces : ReadingAids.Occurrences;
        var enabled = toggle.IsOn;
        CommitEditorPreference(() =>
        {
            var current = ApplicationPreferences.EditorReadingAids;
            ApplicationPreferences.EditorReadingAids = enabled ? current | flag : current & ~flag;
        });
    }

    private async void ReadingAids_Changed(object sender, EventArgs args) =>
        await this.UpdatePresentationAsync(() => _eventsBound, RenderReadingAidsControls);

    private void RenderReadingAidsControls()
    {
        _updatingReadingAidsControls = true;
        try
        {
            var aids = ApplicationPreferences.EditorReadingAids;
            WhitespaceToggle.IsOn = aids.HasFlag(ReadingAids.Whitespace);
            IndentGuidesToggle.IsOn = aids.HasFlag(ReadingAids.IndentGuides);
            BraceMatchingToggle.IsOn = aids.HasFlag(ReadingAids.Braces);
            OccurrencesToggle.IsOn = aids.HasFlag(ReadingAids.Occurrences);
        }
        finally { _updatingReadingAidsControls = false; }
    }

    private void LineNumbersToggle_Toggled(object sender, RoutedEventArgs e)
    {
        CommitEditorPreference(() => ApplicationPreferences.EditorDisplayLineNumbers = LineNumbersToggle.IsOn);
    }

    private bool TryCommitCustomSearchDraft(out bool commitFailed)
    {
        commitFailed = false;
        if (!_eventsBound || _updatingSearchEngineControls || CustomSearchUrlRadioButton.IsChecked != true ||
            !SearchTemplateValidator.IsValidCustomTemplate(CustomSearchUrl.Text)) return false;
        try
        {
            if (ApplicationPreferences.EditorCustomMadeSearchUrl != CustomSearchUrl.Text ||
                ApplicationPreferences.EditorDefaultSearchEngine != SearchEngine.Custom)
                ApplicationPreferences.SetSearchSelection(SearchEngine.Custom, CustomSearchUrl.Text);
            return true;
        }
        catch (Exception error)
        {
            LoggingService.LogError($"[{nameof(TextAndEditorSettingsPage)}] Could not save the custom search preference: {error}");
            commitFailed = true;
            return false;
        }
    }

    private void CustomSearchUrl_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_eventsBound || _updatingSearchEngineControls) return;
        var valid = TryCommitCustomSearchDraft(out _);
        CustomUrlErrorReport.Visibility = CustomSearchUrlRadioButton.IsChecked == true && !valid
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CustomSearchUrl_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_eventsBound || _updatingSearchEngineControls || CustomSearchUrlRadioButton.IsChecked != true) return;
        if (TryCommitCustomSearchDraft(out var commitFailed))
        {
            CustomUrlErrorReport.Visibility = Visibility.Collapsed;
            return;
        }
        // A failed write keeps its draft for retry. Invalid edits also stay visible
        // when a usable custom URL is already committed.
        if (commitFailed || ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom &&
            SearchTemplateValidator.IsValidCustomTemplate(ApplicationPreferences.EditorCustomMadeSearchUrl))
        {
            CustomUrlErrorReport.Visibility = Visibility.Visible;
            return;
        }
        _preferenceCommit.Run(() =>
        {
            if (ApplicationPreferences.EditorDefaultSearchEngine == SearchEngine.Custom)
                ApplicationPreferences.EditorDefaultSearchEngine = SearchEngine.Bing;
        }, RenderSearchEngineControls);
    }
}
