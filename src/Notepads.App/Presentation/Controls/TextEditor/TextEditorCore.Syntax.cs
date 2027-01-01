// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Threading;
using Notepads.Presentation.Theming;
using Windows.Foundation;
using Windows.UI.Core;
using WinUIEditor;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    private SyntaxLanguageProfile _syntaxProfile;
    private string _syntaxProfileKey;
    private SyntaxLanguageProfile _desiredSyntaxProfile;
    private string _desiredSyntaxProfileKey;
    private bool _syntaxInstallPending;
    private bool _installingSyntaxProfile;
    private int _nativeLexerOperations;
    private bool _languageDetectionQueued;
    private EditorSyntaxPauseReason _syntaxPauseReason;
    internal event EventHandler LanguageDetectionRequested;
    internal event EventHandler SyntaxStatusChanged;
    internal EditorSyntaxPauseReason SyntaxPauseReason => _syntaxPauseReason;

    internal void SetSyntaxLanguage(DocumentLanguage language, string fileName)
    {
        _language = language;
        var profileKey = language.Id + (fileName?.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) == true ? ":jsonc" : string.Empty);
        if (_desiredSyntaxProfileKey != profileKey)
        {
            _desiredSyntaxProfile = SyntaxLanguageProfile.Create(language.Id, fileName);
            _desiredSyntaxProfileKey = profileKey;
            _syntaxInstallPending = true;
        }
        if (_syntaxProfileKey != profileKey) _syntaxInstallPending = true;
        if (!_settingText && _syntaxInstallPending) InstallSyntaxProfile();
    }

    internal string GetLanguageDetectionSample()
        => GetTextPrefix(DocumentLanguages.DetectionSampleBytes);

    internal string GetTextPrefix(int maximumBytes)
    {
        var end = Math.Min(Native.Length, maximumBytes);
        while (end > 0 && end < Native.Length && (Native.GetCharAt(end) & 0xc0) == 0x80) end--;
        return ReadRange(0, end);
    }

    private void InstallSyntaxProfile()
    {
        if (_disposed || _desiredSyntaxProfile == null) return;
        _syntaxInstallPending = true;
        // Regex and undoable stream replacement own native style storage until
        // actual WinRT completion. Ordinary readers and read-only documents do not.
        if (_nativeLexerOperations != 0 || _installingSyntaxProfile) return;
        _installingSyntaxProfile = true;
        try
        {
            do
            {
                var profile = _desiredSyntaxProfile;
                var key = _desiredSyntaxProfileKey;
                _syntaxInstallPending = false;
                try
                {
                    BeforeSyntaxProfileInstallation();
                    Native.SetLexerLanguage(profile.Lexer, profile.Keywords, profile.PropertyNames, profile.PropertyValues);
                }
                catch { _syntaxInstallPending = true; throw; }
                // These caches describe the installed lexer, not a request that
                // native code rejected or a newer request from a reentrant event.
                _syntaxProfile = profile;
                _syntaxProfileKey = key;
                SyntaxProfileInstalled();
                if (_disposed) return;
                InvalidateBraceStyles();
                ApplySyntaxColors();
                UpdateSyntaxStatus();
            } while (_syntaxInstallPending && !_disposed && _nativeLexerOperations == 0);
        }
        finally { _installingSyntaxProfile = false; }
    }

    partial void BeforeSyntaxProfileInstallation();
    partial void SyntaxProfileInstalled();

    private Task<EditorSearchResult> RunNativeRegexAsync(Func<IAsyncOperation<EditorSearchResult>> start,
        CancellationToken cancellation, bool resumeOnOwner = false, Replacement replacement = null) =>
        RunNativeLexerOperationAsync(() => start().AsCompletionTask(cancellation, resumeOnOwner), replacement);

    private Task RunNativeLexerOperationAsync(Func<Task> start) =>
        RunNativeLexerOperationAsync(async () => { await start(); return default; }, replacement: null);

    partial void BeforeRegexCaretPublication(ref Task wait);

    private async Task<EditorSearchResult> RunNativeLexerOperationAsync(Func<Task<EditorSearchResult>> start, Replacement replacement)
    {
        ++_nativeLexerOperations; // Admit before the native factory can publish callbacks.
        Exception failure = null;
        try
        {
            var result = await start();
            if (replacement is { All: false, Literal: false } && result.Status == EditorSearchStatus.Found)
            {
                Task wait = null;
                BeforeRegexCaretPublication(ref wait);
                if (wait != null) await wait;
            }
            if (replacement != null) RecordNativePublication(replacement, result);
            return result;
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            // The supplied task must drain actual native completion, including
            // cancellation, before deferred style storage can be changed.
            if (--_nativeLexerOperations == 0)
                DrainDeferredNativePresentation(failure, preserveResult: replacement != null);
        }
    }

    private void DrainDeferredNativePresentation(Exception operationFailure = null, bool installPendingSyntax = true,
        bool preserveResult = false)
    {
        if (_disposed || _settingText || _nativeLexerOperations != 0) return;
        try
        {
            if (installPendingSyntax && _syntaxInstallPending) InstallSyntaxProfile();
            else UpdateSyntaxStatus();
        }
        catch (Exception error) when (operationFailure != null || preserveResult)
        {
            // Preserve a native error or completed replacement. A failed lexer
            // installation leaves its request pending for a later explicit retry.
            LoggingService.LogError($"[{nameof(TextEditorCore)}] Deferred syntax installation failed: {error.Message}");
        }
        finally
        {
            try { QueueReadingAids(); }
            catch (Exception error) when (operationFailure != null || preserveResult)
            {
                LoggingService.LogError($"[{nameof(TextEditorCore)}] Deferred reading aids failed: {error.Message}");
            }
        }
    }

    internal void RetrySyntaxHighlighting()
    {
        if (_disposed || _settingText) return;
        // A pause during idle styling may not have raised a notification yet.
        UpdateSyntaxStatus();
        if (_syntaxPauseReason == EditorSyntaxPauseReason.Memory) InstallSyntaxProfile();
    }

    private void ApplySyntaxColors()
    {
        if (_syntaxProfile == null) return;
        var palette = _accessibility.HighContrast ? null : SyntaxColorPalette.ForTheme(ThemeSettingsService.ThemeMode);
        var foreground = palette != null && _syntaxProfile.Lexer.Length != 0
            ? ToScintillaColor(palette[SyntaxColorRole.Default])
            : Native.StyleGetFore((int)StylesCommon.Default);
        for (var style = 0; style < _syntaxProfile.Tokens.Length; style++)
        {
            // Scintilla reserves 32..39 for default, margins and UI styles.
            if (style is >= (int)StylesCommon.Default and <= (int)StylesCommon.LastPredefined) continue;
            var token = _syntaxProfile.Tokens[style];
            Native.StyleSetFore(style, palette == null || token == SyntaxColorRole.Default
                ? foreground : ToScintillaColor(palette[token]));
        }
    }

    private void UpdateSyntaxStatus()
    {
        var reason = Native.SyntaxHighlightingPauseReason;
        if (reason == _syntaxPauseReason) return;
        _syntaxPauseReason = reason;
        InvalidateBraceStyles();
        SyntaxStatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void QueueLanguageDetection()
    {
        if (_languageDetectionQueued || _disposed) return;
        _languageDetectionQueued = true;
        try
        {
            await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                _languageDetectionQueued = false;
                if (!_disposed && !_settingText) LanguageDetectionRequested?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (Exception exception)
        {
            _languageDetectionQueued = false;
            if (!_disposed) LoggingService.LogException(exception);
        }
    }
}
