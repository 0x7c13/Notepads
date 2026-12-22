// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Features.WebSearch;
using Notepads.Infrastructure.Settings;
using Windows.Storage;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class PreferenceFeatureTests
{
    private static void CheckPreferencePublication(StringBuilder log)
    {
        using var restore = new StoredPreferences(Keys);
        // This fixture must distinguish cache-first from persist-first even
        // when a caller has already stored one of the requested test values.
        foreach (var key in Keys) ApplicationSettingsStore.Remove(key);
        ApplicationPreferences.Initialize();
        const string quotaKey = "ClassReviewQuotaProbe";
        var oversized = new string('x', 8192);
        var quotaRejected = false;
        try
        {
            try { ApplicationSettingsStore.Write(quotaKey, oversized); }
            catch (Exception error)
            {
                Check(error.HResult == unchecked((int)0x80073DC8),
                    $"The actual LocalSettings quota rejects this string, not an unrelated error: {error.GetType().Name}, 0x{error.HResult:X8}.");
                quotaRejected = true;
            }
            Check(quotaRejected && ApplicationSettingsStore.Read(quotaKey) == null,
                "The real isolated LocalSettings container rejects an oversized scalar before publishing it.");
            var template = ApplicationPreferences.EditorCustomMadeSearchUrl;
            var stored = ApplicationSettingsStore.Read(ApplicationPreferences.SearchSelectionKey);
            try
            {
                ApplicationPreferences.EditorCustomMadeSearchUrl = oversized;
                throw new InvalidOperationException("The oversized preference unexpectedly persisted.");
            }
            catch (ArgumentOutOfRangeException) { }
            Check(ApplicationPreferences.EditorCustomMadeSearchUrl == template &&
                SameStoredPreference(ApplicationSettingsStore.Read(ApplicationPreferences.SearchSelectionKey), stored),
                "A rejected raw template length cannot replace the cached or atomically persisted search choice.");
        }
        finally { ApplicationSettingsStore.Remove(quotaKey); }

        var notifications = 0;
        EventHandler<string> font = (_, _) => ++notifications;
        EventHandler<int> integer = (_, _) => ++notifications;
        EventHandler<bool> boolean = (_, _) => ++notifications;
        EventHandler<FontSlant> slant = (_, _) => ++notifications;
        EventHandler<ushort> weight = (_, _) => ++notifications;
        EventHandler<LineEnding> lineEnding = (_, _) => ++notifications;
        EventHandler<Encoding> encoding = (_, _) => ++notifications;
        EventHandler plain = (_, _) => ++notifications;
        ApplicationPreferences.OnFontFamilyChanged += font;
        ApplicationPreferences.OnFontSizeChanged += integer;
        ApplicationPreferences.OnFontStyleChanged += slant;
        ApplicationPreferences.OnFontWeightChanged += weight;
        ApplicationPreferences.OnDefaultTextWrappingChanged += boolean;
        ApplicationPreferences.OnDefaultLineHighlighterViewStateChanged += boolean;
        ApplicationPreferences.OnDefaultDisplayLineNumbersViewStateChanged += boolean;
        ApplicationPreferences.OnDefaultLineEndingChanged += lineEnding;
        ApplicationPreferences.OnDefaultEncodingChanged += encoding;
        ApplicationPreferences.OnDefaultTabIndentsChanged += integer;
        ApplicationPreferences.OnStatusBarVisibilityChanged += boolean;
        ApplicationPreferences.ReadingAidsChanged += plain;
        ApplicationPreferences.MarkdownFrontMatterStyleChanged += plain;
        try
        {
            Reject(SettingsKey.EditorFontFamilyStr, () => ApplicationPreferences.EditorFontFamily,
                value => ApplicationPreferences.EditorFontFamily = value, "Courier New");
            Reject(SettingsKey.EditorFontSizeInt, () => ApplicationPreferences.EditorFontSize,
                value => ApplicationPreferences.EditorFontSize = value, 20);
            Reject(SettingsKey.EditorFontStyleStr, () => ApplicationPreferences.EditorFontStyle,
                value => ApplicationPreferences.EditorFontStyle = value, FontSlant.Italic);
            Reject(SettingsKey.EditorFontWeightUshort, () => ApplicationPreferences.EditorFontWeight,
                value => ApplicationPreferences.EditorFontWeight = value, (ushort)700);
            Reject(SettingsKey.EditorDefaultTextWrappingStr, () => ApplicationPreferences.EditorDefaultWordWrap,
                value => ApplicationPreferences.EditorDefaultWordWrap = value, !ApplicationPreferences.EditorDefaultWordWrap);
            Reject(SettingsKey.EditorDefaultLineHighlighterViewStateBool, () => ApplicationPreferences.EditorDisplayLineHighlighter,
                value => ApplicationPreferences.EditorDisplayLineHighlighter = value, !ApplicationPreferences.EditorDisplayLineHighlighter);
            Reject(SettingsKey.EditorDefaultDisplayLineNumbersBool, () => ApplicationPreferences.EditorDisplayLineNumbers,
                value => ApplicationPreferences.EditorDisplayLineNumbers = value, !ApplicationPreferences.EditorDisplayLineNumbers);
            Reject(SettingsKey.EditorDefaultLineEndingStr, () => ApplicationPreferences.EditorDefaultLineEnding,
                value => ApplicationPreferences.EditorDefaultLineEnding = value, LineEnding.Lf);
            Reject(SettingsKey.EditorDefaultEncodingSetting, () => ApplicationPreferences.EditorDefaultEncoding,
                value => ApplicationPreferences.EditorDefaultEncoding = value, new UTF8Encoding(true));
            Reject(SettingsKey.EditorDefaultDecodingCodePageInt, () => ApplicationPreferences.EditorDefaultDecoding,
                value => ApplicationPreferences.EditorDefaultDecoding = value, new UTF8Encoding(false));
            Reject(SettingsKey.EditorDefaultTabIndentsInt, () => ApplicationPreferences.EditorDefaultTabIndents,
                value => ApplicationPreferences.EditorDefaultTabIndents = value, 8);
            Reject(ApplicationPreferences.SearchSelectionKey, () => ApplicationPreferences.EditorDefaultSearchEngine,
                value => ApplicationPreferences.EditorDefaultSearchEngine = value, SearchEngine.Google);
            Reject(ApplicationPreferences.SearchSelectionKey, () => ApplicationPreferences.EditorCustomMadeSearchUrl,
                value => ApplicationPreferences.EditorCustomMadeSearchUrl = value, "https://publication.example/?q={0}");
            Reject(SettingsKey.EditorShowStatusBarBool, () => ApplicationPreferences.ShowStatusBar,
                value => ApplicationPreferences.ShowStatusBar = value, !ApplicationPreferences.ShowStatusBar);
            Reject(SettingsKey.ExitWhenLastTabClosed, () => ApplicationPreferences.ExitWhenLastTabClosed,
                value => ApplicationPreferences.ExitWhenLastTabClosed = value, !ApplicationPreferences.ExitWhenLastTabClosed);
            Reject(SettingsKey.AlwaysOpenNewWindowBool, () => ApplicationPreferences.AlwaysOpenNewWindow,
                value => ApplicationPreferences.AlwaysOpenNewWindow = value, !ApplicationPreferences.AlwaysOpenNewWindow);
            Reject(SettingsKey.EditorEnableSmartCopyBool, () => ApplicationPreferences.IsSmartCopyEnabled,
                value => ApplicationPreferences.IsSmartCopyEnabled = value, !ApplicationPreferences.IsSmartCopyEnabled);
            Reject("EditorReadingAids", () => ApplicationPreferences.EditorReadingAids,
                value => ApplicationPreferences.EditorReadingAids = value,
                ApplicationPreferences.EditorReadingAids ^ ReadingAids.Whitespace);
            Reject(ApplicationPreferences.MarkdownFrontMatterStyleKey, () => ApplicationPreferences.MarkdownFrontMatterView,
                value => ApplicationPreferences.MarkdownFrontMatterView = value, ApplicationPreferences.MarkdownFrontMatterView == MarkdownFrontMatterStyle.Table
                    ? MarkdownFrontMatterStyle.CodeBlock : MarkdownFrontMatterStyle.Table);
            Check(notifications == 0, "No rejected preference write may notify a live editor or settings observer.");
        }
        finally
        {
            ApplicationPreferences.TestBeforePreferenceWrite = null;
            ApplicationPreferences.OnFontFamilyChanged -= font;
            ApplicationPreferences.OnFontSizeChanged -= integer;
            ApplicationPreferences.OnFontStyleChanged -= slant;
            ApplicationPreferences.OnFontWeightChanged -= weight;
            ApplicationPreferences.OnDefaultTextWrappingChanged -= boolean;
            ApplicationPreferences.OnDefaultLineHighlighterViewStateChanged -= boolean;
            ApplicationPreferences.OnDefaultDisplayLineNumbersViewStateChanged -= boolean;
            ApplicationPreferences.OnDefaultLineEndingChanged -= lineEnding;
            ApplicationPreferences.OnDefaultEncodingChanged -= encoding;
            ApplicationPreferences.OnDefaultTabIndentsChanged -= integer;
            ApplicationPreferences.OnStatusBarVisibilityChanged -= boolean;
            ApplicationPreferences.ReadingAidsChanged -= plain;
            ApplicationPreferences.MarkdownFrontMatterStyleChanged -= plain;
        }

        var sawSize = false;
        var sawEncoding = false;
        EventHandler<int> sizeCommitted = (_, value) =>
        {
            Check(Equals(ApplicationSettingsStore.Read(SettingsKey.EditorFontSizeInt), value) &&
                ApplicationPreferences.EditorFontSize == value, "A successful event observes its committed typed value and cache.");
            sawSize = true;
        };
        EventHandler<Encoding> encodingCommitted = (_, value) =>
        {
            Check(ApplicationSettingsStore.Read(SettingsKey.EditorDefaultEncodingSetting) is ApplicationDataCompositeValue setting &&
                Equals(setting["CodePage"], value.CodePage) && Equals(setting["EmitBom"], true) &&
                Equals(ApplicationPreferences.EditorDefaultEncoding, value), "Encoding observers see code page and BOM only after persistence completes.");
            sawEncoding = true;
        };
        ApplicationPreferences.OnFontSizeChanged += sizeCommitted;
        ApplicationPreferences.OnDefaultEncodingChanged += encodingCommitted;
        try
        {
            ApplicationPreferences.EditorFontSize = 20;
            ApplicationPreferences.EditorDefaultEncoding = new UTF8Encoding(true);
            Check(sawSize && sawEncoding, "Successful preference writes publish their existing notifications.");
        }
        finally
        {
            ApplicationPreferences.OnFontSizeChanged -= sizeCommitted;
            ApplicationPreferences.OnDefaultEncodingChanged -= encodingCommitted;
        }
        CheckAtomicEncodingPreference(log);
        log.AppendLine("PASS: Preferences.Publication — real quota rejection and 19 failed setter paths preserve caches/notifications; success publishes persisted typed values.");

        void Reject<T>(string key, Func<T> read, Action<T> write, T requested)
        {
            var cached = read();
            Check(!EqualityComparer<T>.Default.Equals(cached, requested),
                "The rejected-write fixture attempts a different typed value: " + key);
            var persisted = ApplicationSettingsStore.Read(key);
            var failure = new IOException("Injected preference persistence failure: " + key);
            ApplicationPreferences.TestBeforePreferenceWrite = (candidate, _) =>
            {
                if (candidate == key) throw failure;
            };
            try
            {
                try { write(requested); throw new InvalidOperationException("The failed preference write was not attempted: " + key); }
                catch (IOException error) when (ReferenceEquals(error, failure)) { }
                Check(EqualityComparer<T>.Default.Equals(cached, read()) && SameStoredPreference(persisted, ApplicationSettingsStore.Read(key)),
                    "A failed preference write retains its prior cache and stored value: " + key);
            }
            finally { ApplicationPreferences.TestBeforePreferenceWrite = null; }
        }
    }

    private static bool SameStoredPreference(object left, object right) =>
        left is ApplicationDataCompositeValue a && right is ApplicationDataCompositeValue b
            ? a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && Equals(pair.Value, value))
            : Equals(left, right);

    private static void CheckAtomicEncodingPreference(StringBuilder log)
    {
        ApplicationSettingsStore.Remove(SettingsKey.EditorDefaultEncodingSetting);
        ApplicationSettingsStore.Write(SettingsKey.EditorDefaultEncodingCodePageInt, 65001);
        ApplicationSettingsStore.Write(SettingsKey.EditorDefaultUtf8EncoderShouldEmitByteOrderMarkBool, false);
        ApplicationPreferences.Initialize();
        var failure = new IOException("Reject the whole encoding preference.");
        var writes = 0;
        ApplicationPreferences.TestBeforePreferenceWrite = (key, _) =>
        {
            ++writes;
            Check(key == SettingsKey.EditorDefaultEncodingSetting, "An encoding update has exactly one atomic storage target.");
            throw failure;
        };
        try
        {
            try { ApplicationPreferences.EditorDefaultEncoding = new UTF8Encoding(true); throw new InvalidOperationException("The encoding write unexpectedly succeeded."); }
            catch (IOException error) when (ReferenceEquals(error, failure)) { }
            Check(writes == 1 && ApplicationPreferences.EditorDefaultEncoding.GetPreamble().Length == 0,
                "A failed atomic encoding write does not publish its cache.");
        }
        finally { ApplicationPreferences.TestBeforePreferenceWrite = null; }
        ApplicationPreferences.Initialize();
        Check(ApplicationPreferences.EditorDefaultEncoding.GetPreamble().Length == 0 &&
            ApplicationSettingsStore.Read(SettingsKey.EditorDefaultEncodingSetting) == null &&
            ApplicationSettingsStore.Read(SettingsKey.EditorDefaultUtf8EncoderShouldEmitByteOrderMarkBool) is false,
            "Restart after failure restores the complete old encoding, including its BOM intent.");
        foreach (var encoding in new Encoding[] { new UTF8Encoding(true), new UnicodeEncoding(false, false, true),
            new UnicodeEncoding(true, true, true), new UTF32Encoding(false, false, true), new UTF32Encoding(true, true, true) })
        {
            ApplicationPreferences.EditorDefaultEncoding = encoding;
            ApplicationPreferences.Initialize();
            Check(EncodingCatalog.Equals(encoding, ApplicationPreferences.EditorDefaultEncoding),
                "One atomic value round-trips Unicode code page and BOM independently of fallback policy.");
        }
        log.AppendLine("PASS: Preferences.AtomicEncoding — legacy migration and failed/restarted writes preserve whole encoding; Unicode code page/BOM pairs round-trip.");
    }
}
