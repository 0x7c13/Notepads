// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.Text;
using Notepads.Features.WebSearch;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Settings;
using Windows.Storage;

namespace Notepads.Features.Preferences;

public static partial class ApplicationPreferences
{
    public static event EventHandler<string> OnFontFamilyChanged;
    public static event EventHandler<FontSlant> OnFontStyleChanged;
    public static event EventHandler<ushort> OnFontWeightChanged;
    public static event EventHandler<int> OnFontSizeChanged;
    public static event EventHandler<bool> OnDefaultTextWrappingChanged;
    public static event EventHandler<bool> OnDefaultLineHighlighterViewStateChanged;
    public static event EventHandler<bool> OnDefaultDisplayLineNumbersViewStateChanged;
    public static event EventHandler<LineEnding> OnDefaultLineEndingChanged;
    public static event EventHandler<Encoding> OnDefaultEncodingChanged;
    public static event EventHandler<int> OnDefaultTabIndentsChanged;
    public static event EventHandler<bool> OnStatusBarVisibilityChanged;
    // User writes request workspace reconciliation; cache synchronization only updates settings UI.
    public static event EventHandler<bool> OnSessionBackupAndRestoreOptionChanged;
    public static event EventHandler<bool> OnSessionSnapshotSettingSynchronized;

    private static string _editorFontFamily;

    public static string EditorFontFamily
    {
        get => _editorFontFamily;
        set => SetPreference(ref _editorFontFamily, value, SettingsKey.EditorFontFamilyStr, value, OnFontFamilyChanged);
    }

    private static int _editorFontSize;

    public static int EditorFontSize
    {
        get => _editorFontSize;
        set => SetPreference(ref _editorFontSize, value, SettingsKey.EditorFontSizeInt, value, OnFontSizeChanged);
    }

    private static FontSlant _editorFontSlant;

    public static FontSlant EditorFontStyle
    {
        get => _editorFontSlant;
        set => SetPreference(ref _editorFontSlant, value, SettingsKey.EditorFontStyleStr, value.ToString(), OnFontStyleChanged);
    }

    private static ushort _editorFontWeight;

    public static ushort EditorFontWeight
    {
        get => _editorFontWeight;
        set => SetPreference(ref _editorFontWeight, value, SettingsKey.EditorFontWeightUshort, value, OnFontWeightChanged);
    }

    private static bool _editorDefaultTextWrapping;

    public static bool EditorDefaultWordWrap
    {
        get => _editorDefaultTextWrapping;
        set => SetPreference(ref _editorDefaultTextWrapping, value, SettingsKey.EditorDefaultTextWrappingStr, value ? "Wrap" : "NoWrap", OnDefaultTextWrappingChanged);
    }

    private static bool _editorDisplayLineHighlighter;

    public static bool EditorDisplayLineHighlighter
    {
        get => _editorDisplayLineHighlighter;
        set => SetPreference(ref _editorDisplayLineHighlighter, value, SettingsKey.EditorDefaultLineHighlighterViewStateBool, value, OnDefaultLineHighlighterViewStateChanged);
    }

    private static LineEnding _editorDefaultLineEnding;

    public static LineEnding EditorDefaultLineEnding
    {
        get => _editorDefaultLineEnding;
        set => SetPreference(ref _editorDefaultLineEnding, value, SettingsKey.EditorDefaultLineEndingStr, value.ToString(), OnDefaultLineEndingChanged);
    }

    private static Encoding _editorDefaultEncoding;

    public static Encoding EditorDefaultEncoding
    {
        get => _editorDefaultEncoding;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            // Code page and BOM are one preference. A composite setting commits
            // atomically; retaining the old scalar keys permits legacy reads
            // without exposing a half-written pair to the current initializer.
            var setting = new ApplicationDataCompositeValue
            {
                ["Version"] = 1,
                ["CodePage"] = value.CodePage,
                ["EmitBom"] = !value.Preamble.IsEmpty
            };
            SetPreference(ref _editorDefaultEncoding, value, SettingsKey.EditorDefaultEncodingSetting,
                setting, OnDefaultEncodingChanged);
        }
    }

    private static Encoding _editorDefaultDecoding;

    public static Encoding EditorDefaultDecoding
    {
        get
        {
            if (_editorDefaultDecoding == null)
            {
                return null;
            }
            // If it is not UTF-8 meaning user is using ANSI decoding,
            // We should always try get latest system ANSI code page.
            else if (_editorDefaultDecoding is not UTF8Encoding)
            {
                if (EncodingCatalog.TryGetSystemDefaultANSIEncoding(out var systemDefaultANSIEncoding))
                {
                    _editorDefaultDecoding = systemDefaultANSIEncoding;
                }
                else if (EncodingCatalog.TryGetCurrentCultureANSIEncoding(out var currentCultureANSIEncoding))
                {
                    _editorDefaultDecoding = currentCultureANSIEncoding;
                }
                else
                {
                    _editorDefaultDecoding = new UTF8Encoding(false); // Fall back to UTF-8 (no BOM)
                }
            }
            return _editorDefaultDecoding;
        }
        set => SetPreference(ref _editorDefaultDecoding, value, SettingsKey.EditorDefaultDecodingCodePageInt, value?.CodePage ?? -1);
    }

    private static int _editorDefaultTabIndents;

    public static int EditorDefaultTabIndents
    {
        get => _editorDefaultTabIndents;
        set => SetPreference(ref _editorDefaultTabIndents, value, SettingsKey.EditorDefaultTabIndentsInt, value, OnDefaultTabIndentsChanged);
    }

    private static SearchEngine _editorDefaultSearchEngine;

    public static SearchEngine EditorDefaultSearchEngine
    {
        get => _editorDefaultSearchEngine;
        set => SetSearchSelection(value, _editorCustomMadeSearchUrl);
    }

    private static string _editorCustomMadeSearchUrl;

    public static string EditorCustomMadeSearchUrl
    {
        get => _editorCustomMadeSearchUrl;
        set => SetSearchSelection(_editorDefaultSearchEngine == SearchEngine.Custom &&
            !SearchTemplateValidator.IsValidCustomTemplate(value) ? SearchEngine.Bing : _editorDefaultSearchEngine, value);
    }

    private static bool _showStatusBar;

    public static bool ShowStatusBar
    {
        get => _showStatusBar;
        set => SetPreference(ref _showStatusBar, value, SettingsKey.EditorShowStatusBarBool, value, OnStatusBarVisibilityChanged);
    }

    private static SessionSnapshotSetting _sessionSnapshotSetting;
    private static SessionSnapshotSettingStore _sessionSnapshotSettings;
    private static SessionSnapshotSettingStore SessionSnapshotSettings => _sessionSnapshotSettings ??= new(
        ApplicationData.Current.LocalFolder.Path, SettingsKey.EditorEnableSessionBackupAndRestoreBool,
        SettingsKey.EditorSessionSnapshotRevisionStr, ApplicationSettingsStore.Read, ApplicationSettingsStore.Write);

    internal static SessionSnapshotSetting CurrentSessionSnapshotSetting => _sessionSnapshotSetting;

    internal static bool PeekSessionSnapshotEnabled() => SessionSnapshotSettings.Read().Enabled;

    public static bool IsSessionSnapshotEnabled
    {
        get => _sessionSnapshotSetting.Enabled;
        set
        {
            ApplySessionSnapshotSetting(SessionSnapshotSettings.Write(value));
            OnSessionBackupAndRestoreOptionChanged?.Invoke(null, value);
        }
    }

    internal static bool TryRestoreSessionSnapshotSetting(SessionSnapshotSetting expected)
    {
        var restored = SessionSnapshotSettings.TryWrite(expected, true, out var current);
        // A failed comparison must converge this process to the real latest intent,
        // including a newer OFF whose Boolean value equals our stale cached OFF.
        ApplySessionSnapshotSetting(current);
        return restored;
    }

    private static void ApplySessionSnapshotSetting(SessionSnapshotSetting setting)
    {
        var changed = setting != CurrentSessionSnapshotSetting;
        _sessionSnapshotSetting = setting;
        // Publication and the mutex are finished before presentation callbacks run.
        if (changed) OnSessionSnapshotSettingSynchronized?.Invoke(null, setting.Enabled);
    }

    private static bool _exitWhenLastTabClosed;

    public static bool ExitWhenLastTabClosed
    {
        get => _exitWhenLastTabClosed;
        set => SetPreference(ref _exitWhenLastTabClosed, value, SettingsKey.ExitWhenLastTabClosed, value);
    }

    private static bool _alwaysOpenNewWindow;

    public static bool AlwaysOpenNewWindow
    {
        get => _alwaysOpenNewWindow;
        set => SetPreference(ref _alwaysOpenNewWindow, value, SettingsKey.AlwaysOpenNewWindowBool, value);
    }

    private static bool _displayLineNumbers;

    public static bool EditorDisplayLineNumbers
    {
        get => _displayLineNumbers;
        set => SetPreference(ref _displayLineNumbers, value, SettingsKey.EditorDefaultDisplayLineNumbersBool, value, OnDefaultDisplayLineNumbersViewStateChanged);
    }

    private static bool _isSmartCopyEnabled;

    public static bool IsSmartCopyEnabled
    {
        get => _isSmartCopyEnabled;
        set => SetPreference(ref _isSmartCopyEnabled, value, SettingsKey.EditorEnableSmartCopyBool, value);
    }

    // A rejected write must not publish a value that this process cannot restore.
    private static void SetPreference<T>(ref T field, T value, string key, object storedValue,
        EventHandler<T> changed = null)
    {
        PersistPreference(key, storedValue);
        field = value;
        changed?.Invoke(null, value);
    }

    private static void PersistPreference(string key, object value)
    {
        BeforePreferenceWrite(key, value);
        ApplicationSettingsStore.Write(key, value);
    }

    // Isolated tests implement this seam; the product has no implementation, so
    // the compiler removes both its declaration and calls from shipping output.
    static partial void BeforePreferenceWrite(string key, object value);

    public static void Initialize()
    {
        InitializeFontSettings();

        InitializeTextWrappingSettings();

        InitializeDisplaySettings();
        RefreshReadingAids();
        RefreshMarkdownFrontMatterStyle();

        InitializeSmartCopySettings();

        InitializeLineEndingSettings();

        InitializeEncodingSettings();

        InitializeDecodingSettings();

        InitializeTabIndentsSettings();

        InitializeSearchEngineSettings();

        InitializeStatusBarSettings();

        InitializeSessionSnapshotSettings();

        InitializeAppOpeningPreferencesSettings();

        InitializeAppClosingPreferencesSettings();
    }

    private static void InitializeStatusBarSettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.EditorShowStatusBarBool) is bool showStatusBar)
        {
            _showStatusBar = showStatusBar;
        }
        else
        {
            _showStatusBar = true;
        }
    }

    private static void InitializeSessionSnapshotSettings()
    {
        ApplySessionSnapshotSetting(SessionSnapshotSettings.Read());
    }

    // Each window is its own process: pick up a change another window stored. Returns whether it changed.
    public static bool RefreshSessionSnapshotSetting()
    {
        var cached = CurrentSessionSnapshotSetting;
        InitializeSessionSnapshotSettings();
        return CurrentSessionSnapshotSetting != cached;
    }

    private static void InitializeLineEndingSettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.EditorDefaultLineEndingStr) is string lineEndingStr &&
            Enum.TryParse<LineEnding>(lineEndingStr, out var lineEnding) && Enum.IsDefined(lineEnding))
        {
            _editorDefaultLineEnding = lineEnding;
        }
        else
        {
            _editorDefaultLineEnding = LineEnding.Crlf;
        }
    }

    private static void InitializeTextWrappingSettings()
    {
        var stored = ApplicationSettingsStore.Read(SettingsKey.EditorDefaultTextWrappingStr) as string;
        _editorDefaultTextWrapping = stored == "Wrap" || stored == "WrapWholeWords";
    }

    private static void InitializeDisplaySettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.EditorDefaultLineHighlighterViewStateBool) is bool displayLineHighlighter)
        {
            _editorDisplayLineHighlighter = displayLineHighlighter;
        }
        else
        {
            _editorDisplayLineHighlighter = true;
        }

        if (ApplicationSettingsStore.Read(SettingsKey.EditorDefaultDisplayLineNumbersBool) is bool displayLineNumbers)
        {
            _displayLineNumbers = displayLineNumbers;
        }
        else
        {
            _displayLineNumbers = true;
        }
    }

    private static void InitializeSmartCopySettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.EditorEnableSmartCopyBool) is bool enableSmartCopy)
        {
            _isSmartCopyEnabled = enableSmartCopy;
        }
        else
        {
            _isSmartCopyEnabled = false;
        }
    }

    private static void InitializeEncodingSettings()
    {
        Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        _editorDefaultEncoding = new UTF8Encoding(false);
        var rawSetting = ApplicationSettingsStore.Read(SettingsKey.EditorDefaultEncodingSetting);
        var stored = rawSetting as ApplicationDataCompositeValue;
        var composite = stored != null && stored.TryGetValue("Version", out var version) && version is int schema && schema == 1 &&
            stored.TryGetValue("CodePage", out var page) && page is int && stored.TryGetValue("EmitBom", out var bom) && bom is bool;
        // Presence makes this the authoritative record. An invalid/newer record
        // cannot revive obsolete pre-migration scalar preferences.
        if (rawSetting != null && !composite)
        {
            LoggingService.LogError($"[{nameof(ApplicationPreferences)}] Invalid or unsupported default encoding setting.");
            return;
        }
        var codePage = composite ? stored["CodePage"] : ApplicationSettingsStore.Read(SettingsKey.EditorDefaultEncodingCodePageInt);
        if (codePage is int encodingCodePage)
        {
            try
            {
                var encoding = Encoding.GetEncoding(encodingCodePage);
                var emitBom = composite ? stored["EmitBom"] is true :
                    ApplicationSettingsStore.Read(SettingsKey.EditorDefaultUtf8EncoderShouldEmitByteOrderMarkBool) is true;
                if (encoding is UTF8Encoding) encoding = new UTF8Encoding(emitBom);
                else if (composite)
                    encoding = encodingCodePage switch
                    {
                        1200 => new UnicodeEncoding(false, emitBom),
                        1201 => new UnicodeEncoding(true, emitBom),
                        12000 => new UTF32Encoding(false, emitBom),
                        12001 => new UTF32Encoding(true, emitBom),
                        _ => encoding
                    };
                _editorDefaultEncoding = encoding;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                LoggingService.LogError($"[{nameof(ApplicationPreferences)}] Invalid default encoding, code page: {encodingCodePage}, ex: {ex.Message}");
            }
        }
    }

    private static void InitializeDecodingSettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.EditorDefaultDecodingCodePageInt) is int decodingCodePage)
        {
            try
            {
                if (decodingCodePage == -1)
                {
                    _editorDefaultDecoding = null; // Meaning we should guess encoding during runtime
                }
                else
                {
                    Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                    _editorDefaultDecoding = Encoding.GetEncoding(decodingCodePage);
                    if (_editorDefaultDecoding is UTF8Encoding)
                    {
                        _editorDefaultDecoding = new UTF8Encoding(false);
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError($"[{nameof(ApplicationPreferences)}] Failed to get encoding, code page: {decodingCodePage}, ex: {ex.Message}");
                _editorDefaultDecoding = null;
            }
        }
        else
        {
            _editorDefaultDecoding = null; // Default to null
        }
    }

    private static void InitializeTabIndentsSettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.EditorDefaultTabIndentsInt) is int tabIndents && tabIndents is -1 or 2 or 4 or 8)
        {
            _editorDefaultTabIndents = tabIndents;
        }
        else
        {
            _editorDefaultTabIndents = 4;
        }
    }

    private static void InitializeSearchEngineSettings()
    {
        var stored = ApplicationSettingsStore.Read(SearchSelectionKey);
        if (stored != null)
        {
            _editorDefaultSearchEngine = SearchEngine.Bing;
            _editorCustomMadeSearchUrl = string.Empty;
            if (stored is ApplicationDataCompositeValue setting && setting.TryGetValue("Version", out var version) && version is int current && current == 1 &&
                setting.TryGetValue("Engine", out var engineValue) && engineValue is string engineName &&
                Enum.TryParse(engineName, out SearchEngine engine) && Enum.IsDefined(engine) &&
                setting.TryGetValue("Template", out var templateValue) && templateValue is string template &&
                template.Length <= SearchTemplateValidator.MaximumTemplateLength)
            {
                _editorCustomMadeSearchUrl = template;
                if (engine != SearchEngine.Custom || SearchTemplateValidator.IsValidCustomTemplate(template))
                    _editorDefaultSearchEngine = engine;
            }
            return;
        }
        if (ApplicationSettingsStore.Read(SettingsKey.EditorDefaultSearchEngineStr) is string searchEngineStr &&
            Enum.TryParse<SearchEngine>(searchEngineStr, out var searchEngine) && Enum.IsDefined(searchEngine))
        {
            _editorDefaultSearchEngine = searchEngine;
        }
        else
        {
            _editorDefaultSearchEngine = SearchEngine.Bing;
        }

        if (ApplicationSettingsStore.Read(SettingsKey.EditorCustomMadeSearchUrlStr) is string customMadeSearchUrl)
        {
            _editorCustomMadeSearchUrl = customMadeSearchUrl;
        }
        else
        {
            _editorCustomMadeSearchUrl = string.Empty;
        }
        if (_editorDefaultSearchEngine == SearchEngine.Custom && !SearchTemplateValidator.IsValidCustomTemplate(_editorCustomMadeSearchUrl))
            _editorDefaultSearchEngine = SearchEngine.Bing;
    }

    private static void InitializeFontSettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.EditorFontFamilyStr) is string fontFamily && !string.IsNullOrWhiteSpace(fontFamily))
        {
            _editorFontFamily = fontFamily;
        }
        else
        {
            _editorFontFamily = "Consolas";
        }

        // Native sizes use 75 fractional units per DIP, with up to 500% zoom.
        if (ApplicationSettingsStore.Read(SettingsKey.EditorFontSizeInt) is int fontSize && fontSize > 0 && fontSize <= int.MaxValue / 375)
        {
            _editorFontSize = fontSize;
        }
        else
        {
            _editorFontSize = 14;
        }

        if (ApplicationSettingsStore.Read(SettingsKey.EditorFontStyleStr) is string fontStyleStr &&
            Enum.TryParse<FontSlant>(fontStyleStr, out var fontStyle) && Enum.IsDefined(fontStyle))
        {
            _editorFontSlant = fontStyle;
        }
        else
        {
            _editorFontSlant = FontSlant.Normal;
        }

        if (ApplicationSettingsStore.Read(SettingsKey.EditorFontWeightUshort) is ushort fontWeight && fontWeight is >= 1 and <= 999)
        {
            _editorFontWeight = fontWeight;
        }
        else
        {
            _editorFontWeight = 400;
        }
    }

    private static void InitializeAppOpeningPreferencesSettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.AlwaysOpenNewWindowBool) is bool alwaysOpenNewWindow)
        {
            _alwaysOpenNewWindow = alwaysOpenNewWindow;
        }
        else
        {
            _alwaysOpenNewWindow = false;
        }
    }

    private static void InitializeAppClosingPreferencesSettings()
    {
        if (ApplicationSettingsStore.Read(SettingsKey.ExitWhenLastTabClosed) is bool exitWhenLastTabClosed)
        {
            _exitWhenLastTabClosed = exitWhenLastTabClosed;
        }
        else
        {
            _exitWhenLastTabClosed = false;
        }
    }
}
