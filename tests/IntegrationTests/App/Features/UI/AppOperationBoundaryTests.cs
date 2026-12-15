// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.IO;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.Dialog;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Views.Settings;
using Windows.ApplicationModel.Resources;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using UtfUnknown;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static class AppOperationBoundaryTests
{
    internal static async Task RunAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        await UntilAsync(() => host.Core.GetSelectedReadyEditor() is TextEditor editor && editor.TestNativeCore.IsLoaded,
            "Boundary tests use the actual loaded document presentation.");
        await VerifyEditorEnablementAsync(host, log);
        await EditorInputOwnershipTests.RunAsync(host, log);
        await PrivateInputGateTests.RunAsync(host, log);
        await EditorCommandAdmissionTests.RunAsync(host, log);
        await InputAcquisitionFailureTests.RunAsync(host, log);
        await FileStatusPollingTests.RunAsync(host, log);
        await VerifyDetectedUtf8RetryAsync(host);
        VerifyNormalizedRename();
        await VerifyReadingPreferencesAsync(host);
        await VerifyLoadTerminalReplayAsync(host, canceled: false);
        await VerifyLoadTerminalReplayAsync(host, canceled: true);
        await VerifyLoadSyntaxFailureAsync(host, persistent: false);
        await VerifyLoadSyntaxFailureAsync(host, persistent: true);
        await VerifyReadOnlyAidsAsync(host);
        await VerifyFindAllAdmissionAsync(host);
        await VerifyBackgroundSnapshotIntentAsync(host);
        await VerifyRecoveryLaunchFenceAsync(host);
        log.AppendLine("PASS: bounded UTF-8 detection retries the whole late-invalid source; rename commits exactly its validated normalized name; native load failure/cancel drains the latest syntax; read-only aids, latest reading preferences, empty Ctrl+Enter, obsolete background notices and recovery shell faults respect their owning boundaries.");
    }

    private static async Task VerifyEditorEnablementAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await NotepadsWorkspaceTests.DocumentFeatureAssertions.OpenAsync(host,
            "enablement-polling.txt", Encoding.UTF8.GetBytes("\talpha\r"));
        var core = editor.TestNativeCore;
        using var events = new EditorEnablementEvents(editor, log);
        editor.StartCheckingFileStatusPeriodically();
        events.Assert(editor.TestPollingActive, "A real loaded saved foreground tab can start its file-status task.");
        await events.SetCoreEnabledAsync(false, "The actual core disable callback completes after its constructor handler.");
        events.Assert(!editor.TestPollingActive && !editor.CanChangeLanguage,
            "Actual core disablement cancels polling and closes language command admission.");
        await events.SetCoreEnabledAsync(true, "The actual core enable callback completes after its constructor handler.");
        events.Assert(editor.TestPollingActive, "Core re-enablement resumes a previously active foreground presentation.");
        editor.StopCheckingFileStatus();
        await events.SetCoreEnabledAsync(false, "An explicitly paused editor receives its actual core disable callback.");
        await events.SetCoreEnabledAsync(true, "An explicitly paused editor receives its actual core enable callback.");
        events.Assert(!editor.TestPollingActive, "An explicit window polling pause survives both actual core enablement events.");
        core.SetIndentationOverride(-1);
        var convertedEvents = events.AfterCoreRoundTrip();
        await core.ConvertIndentationAsync(false, host.Core.DocumentOwnerId);
        events.Observe("native indentation conversion returned before checking its final enable callback");
        await events.WaitAsync(convertedEvents, "The conversion's actual disable and final enable callbacks both complete.");
        events.Assert(!editor.TestPollingActive && editor.CanChangeLanguage && core.GetText() == "    alpha\r",
            "A real native indentation conversion cannot resurrect explicitly paused polling on completion.");
        await events.SetOwnerEnabledAsync(editor, false, "Outer disablement reaches the actual editor and inherited core callbacks.");
        events.Assert(!editor.CanChangeLanguage && !editor.TestPollingActive,
            "Outer presentation disablement also closes language commands and file polling.");
        await events.SetOwnerEnabledAsync(editor, true, "Outer re-enablement reaches the actual editor and inherited core callbacks.");
        events.Assert(editor.TestPollingActive,
            "A genuine outer presentation re-enable retains the existing modal-cancel polling resume behavior.");
        editor.StopCheckingFileStatus();
        editor.StartCheckingFileStatusPeriodically();
        events.Assert(editor.TestPollingActive, "A later actual activation request can explicitly resume polling.");
        await editor.TestStopFileChecksAsync();

        const string logSource = ".LOG\rcore-disabled initial presentation";
        var logFile = await host.Folder.CreateFileAsync("core-disabled-load.log");
        await Windows.Storage.FileIO.WriteTextAsync(logFile, logSource);
        var logEditor = (TextEditor)await ((Notepads.Presentation.Workspace.NotepadsCore)host.Core)
            .CreateTextEditorAsync(Guid.NewGuid(), logFile);
        var logCore = logEditor.TestNativeCore;
        using var logEvents = new EditorEnablementEvents(logEditor, log);
        logEvents.Assert(!logEditor.IsLoaded && !logCore.IsLoaded && logCore.IsEnabled,
            "The prepared LOG core starts detached and enabled before its initial local intent is set.");
        logEvents.Observe("before detached LOG core disable");
        logCore.IsEnabled = false;
        logEvents.Observe("immediately after detached LOG core disable");
        logEvents.Assert(logCore.ReadLocalValue(Control.IsEnabledProperty) is false && !logCore.IsEnabled &&
            !logEditor.CanChangeLanguage && !logEditor.TestPollingActive && logEditor.GetText() == logSource,
            "The detached core immediately retains local disable intent, closes its direct command gate and preserves the unadmitted LOG source.");
        var loaded = logEvents.AfterLoaded();
        host.Core.OpenTextEditor(logEditor);
        await logEvents.WaitAsync(loaded,
            "The LOG fixture's actual base Loaded callback completes after the constructor's presentation handler.");
        logEvents.Assert(logEditor.IsEnabled && logCore.ReadLocalValue(Control.IsEnabledProperty) is false &&
            !logCore.IsEnabled && !logEditor.CanChangeLanguage &&
            !logEditor.TestPollingActive && logEditor.GetText() == logSource,
            "Core-disabled initial Loaded retains LOG admission without polling or language commands.");
        await logEvents.SetCoreEnabledAsync(true, "The actual LOG core enable callback completes its pending presentation admission.");
        logEvents.Assert(logEditor.TestPollingActive && logEditor.GetText().Length > logSource.Length,
            "The actual core enable event admits the pending LOG append and foreground polling.");
        var admittedLog = logEditor.GetText();
        await logEvents.SetCoreEnabledAsync(false, "The admitted LOG receives a later actual core disable callback.");
        await logEvents.SetCoreEnabledAsync(true, "The admitted LOG receives a later actual core enable callback.");
        logEvents.Assert(logEditor.GetText() == admittedLog,
            "Later core enable events cannot consume the same LOG presentation admission twice.");
        await logEditor.TestStopFileChecksAsync();
    }

    private static async Task VerifyLoadSyntaxFailureAsync(FeatureTestHost host, bool persistent)
    {
        var workspaceCore = ((TextEditor)host.Core.GetSelectedReadyEditor()).TestNativeCore;
        var workspaceText = workspaceCore.GetText();
        using (var activeCheckpoint = workspaceCore.AcquireJournalCheckpoint())
            Check(activeCheckpoint != null, "The live workspace has an active journal that canonical attachment must not replace.");
        var surface = (Panel)host.Page.Content;
        using var core = new TextEditorCore
        {
            Width = 620, Height = 400, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        var nativeView = (WinUIEditor.EditorBaseControl)core.TestInputGate;
        try
        {
            // Overlay a real standalone core without unloading the workspace.
            surface.Children.Add(core);
            await UntilAsync(() => core.IsLoaded && nativeView.IsLoaded && !nativeView.IsViewportRestorePending,
                "The unjournaled syntax-load fixture has actual loaded native presentation and viewport geometry.");
            var noJournal = false;
            try { using var unexpected = core.AcquireJournalCheckpoint(); }
            catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { noJournal = true; }
            Check(noJournal, "The fresh loaded canonical-load target has no active recovery journal.");
            core.SetSyntaxLanguage(DocumentLanguages.PlainText, "before.txt");
            core.SetText("old text");
            var version = core.ContentVersion;
            var leading = core.LeadingTextVersion;
            var installed = core.TestSyntaxInstallCount;
            var attempts = 0;
            var expected = new IOException("Owned lexer installation boundary failure.");
            core.TestBeforeSyntaxInstall = () => { if (++attempts == 1 || persistent) throw expected; };
            Exception failure = null;
            try
            {
                const string text = "class Loaded {}";
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
                var work = core.TestLoadNativeStreamAsync(stream, checked((ulong)stream.Length), CancellationToken.None);
                Check(!work.IsCompleted && !core.IsInputEnabled && !core.TestInputGate.IsEnabled, "The syntax-failure fixture owns a real asynchronous native content load.");
                core.SetSyntaxLanguage(DocumentLanguages.Find("csharp"), "loaded.cs");
                try { await work; }
                catch (Exception error) { failure = error; }
                core.GetTextSelectionPosition(out var start, out var end);
                var committedLoadMatches = ReferenceEquals(failure, expected) && attempts == 1 && core.TestSyntaxInstallPending &&
                    core.TestSyntaxInstallCount == installed && core.GetText() == text && core.ContentVersion == version + 1 &&
                    core.LeadingTextVersion == leading + 1 && start == 0 && end == 0 && core.IsInputEnabled &&
                    !core.TestFeatureNative.ReadOnly && !core.CanUndo && !core.CanRedo;
                Check(committedLoadMatches,
                    "A committed native load records content/selection once, preserves the actual lexer error and read/undo state, and makes no same-unwind retry." +
                    (committedLoadMatches ? string.Empty :
                        $"\nSyntaxLoadFailure: persistent={persistent}, referenceError={ReferenceEquals(failure, expected)}, " +
                        $"errorType={failure?.GetType().FullName ?? "null"}, errorHResult={(failure == null ? "null" : $"0x{failure.HResult:X8}")}, " +
                        $"expectedType={expected.GetType().FullName}, expectedHResult=0x{expected.HResult:X8}, attempts={attempts}, " +
                        $"pending={core.TestSyntaxInstallPending}, installs={installed}->{core.TestSyntaxInstallCount}, " +
                        $"installedProfile={core.TestInstalledSyntaxProfile}, desiredProfile={core.TestDesiredSyntaxProfile}, " +
                        $"sourceEqual={core.GetText() == text}, contentVersion={version}->{core.ContentVersion}, leadingVersion={leading}->{core.LeadingTextVersion}, " +
                        $"selection=[{start},{end}], fixture=standaloneLoadedCore, publicCore={core.IsEnabled}, loaded={core.IsLoaded}/{core.TestInputGate.IsLoaded}, " +
                        $"inputReady={core.IsInputEnabled}, privateNative={core.TestInputGate.IsEnabled}, " +
                        $"readOnly={core.TestFeatureNative.ReadOnly}, canUndo={core.CanUndo}, canRedo={core.CanRedo}"));
                core.TestBeforeSyntaxInstall = () => ++attempts;
                core.SetSyntaxLanguage(DocumentLanguages.Find("csharp"), "loaded.cs");
                Check(attempts == 2 && !core.TestSyntaxInstallPending && core.TestSyntaxInstallCount == installed + 1 &&
                    core.TestInstalledSyntaxProfile == "csharp" && core.TestFeatureNative.GetLexerLanguage() == "cpp" &&
                    core.ContentVersion == version + 1 && core.LeadingTextVersion == leading + 1,
                    "One later explicit language admission retries the retained request without duplicating native text publication.");
            }
            finally { core.TestBeforeSyntaxInstall = null; }
        }
        finally { surface.Children.Remove(core); }
        using var preservedCheckpoint = workspaceCore.AcquireJournalCheckpoint();
        Check(preservedCheckpoint != null && workspaceCore.GetText() == workspaceText,
            "Standalone syntax-failure testing leaves the live workspace journal and exact source intact.");
    }

    private static async Task VerifyDetectedUtf8RetryAsync(FeatureTestHost host)
    {
        DetectionDetail Detail(Encoding encoding, float confidence) =>
            new(encoding.WebName, confidence, null, null, null) { Encoding = encoding };
        EncodingCatalog.TryGetSystemDefaultANSIEncoding(out var systemAnsi);
        var details = new List<DetectionDetail> { Detail(Encoding.GetEncoding(1251), 0.9f) };
        if (systemAnsi != null) details.Add(Detail(systemAnsi, 0.7f));
        details.Add(Detail(Encoding.UTF8, 0.6f));
        var ranked = DocumentEncodingPolicy.TestAnalyzeEncoding(new DetectionResult(details));
        Check(ranked.CodePage == 65001 && ranked.DecoderFallback is DecoderExceptionFallback,
            "A later qualifying UTF-8 detail outranks an earlier qualifying system ANSI detail, and every selected UTF-8 factory is strict.");
        var direct = DocumentEncodingPolicy.TestAnalyzeEncoding(new DetectionResult(Detail(Encoding.UTF8, 0.99f)));
        Check(direct.DecoderFallback is DecoderExceptionFallback, "The direct high-confidence UTF-8 return also uses strict decoding.");
        var prefix = Encoding.UTF8.GetBytes(new string('é', 32768));
        using (var sample = new MemoryStream(prefix))
        {
            Check(DocumentEncodingPolicy.TryGuessEncoding(sample, out var guessed) && guessed is UTF8Encoding &&
                guessed.DecoderFallback is DecoderExceptionFallback,
                "Actual UTF-8 detector output is strict even when the bounded sample has high confidence.");
        }
        var bytes = prefix.Concat(new byte[] { 0xe9 }).ToArray();
        using var source = new MemoryStream(bytes);
        using var decoded = await DocumentTextPipeline.DecodeSnapshotAsync(source,
            new DocumentLoadOptions(decodingMode: DocumentDecodingMode.AutoDetect), host.Core.DocumentOwnerId);
        var fallback = EncodingCatalog.GetFallbackEncoding();
        var expected = fallback.GetString(bytes);
        var actual = await decoded.ReadTextAsync();
        Check(decoded.Encoding.CodePage == fallback.CodePage && actual == expected,
            "A non-ASCII UTF-8 sample followed by an invalid byte beyond 64 KiB retries the original complete source with the actual ANSI fallback, without retaining the successful UTF-8 prefix.");
    }

    private static void VerifyNormalizedRename()
    {
        string committed = null;
        var dialog = new FileRenameDialog("same.txt", fileExists: true, name => committed = name);
        dialog.TestSetRenameDraft("\u00a0same.txt");
        Check(!dialog.IsPrimaryButtonEnabled && !dialog.TestConfirmRename() && committed == null,
            "Trimming cannot turn a supposedly changed name into a committed unchanged name.");
        dialog.TestSetRenameDraft("\u00a0different.txt\u00a0");
        Check(dialog.IsPrimaryButtonEnabled && dialog.TestConfirmRename() && committed == "different.txt",
            "The name validated for extension, identity and legality is exactly the normalized name committed.");
        var draft = new FileRenameDialog("same.txt", fileExists: false, name => committed = name, allowUnchangedName: true);
        draft.TestSetRenameDraft("\u00a0same.txt");
        Check(draft.TestConfirmRename() && committed == "same.txt", "Automatic drafts still allow explicitly pinning their displayed unchanged title.");
    }

    private static async Task VerifyReadingPreferencesAsync(FeatureTestHost host)
    {
        var original = ApplicationPreferences.EditorReadingAids;
        var writes = 0;
        var previousWrite = ApplicationPreferences.TestBeforePreferenceWrite;
        try
        {
            ApplicationPreferences.EditorReadingAids = ReadingAids.None;
            var settings = await SettingsAsync<TextAndEditorSettingsPage>(host.Page, "TextAndEditor");
            var whitespace = Named<ToggleSwitch>(settings, "WhitespaceToggle");
            var occurrences = Named<ToggleSwitch>(settings, "OccurrencesToggle");
            ApplicationPreferences.TestBeforePreferenceWrite = (key, value) =>
            {
                previousWrite?.Invoke(key, value);
                if (key == "EditorReadingAids") ++writes;
            };
            ApplicationPreferences.EditorReadingAids = ReadingAids.Occurrences;
            await UntilAsync(() => occurrences.IsOn && !whitespace.IsOn,
                "A bound settings page reflects externally accepted reading-aid preferences.");
            Check(writes == 1, "Reading preference rebinding never echoes an external update back to storage.");
            settings.TestUnbindReadingPreferences();
            ApplicationPreferences.EditorReadingAids = ReadingAids.IndentGuides;
            Check(occurrences.IsOn, "The detached settings fixture retains its deliberately stale control state.");
            settings.TestRebindReadingPreferences();
            Check(!occurrences.IsOn && Named<ToggleSwitch>(settings, "IndentGuidesToggle").IsOn && writes == 2,
                "Reload reads the latest aggregate without persisting stale toggles.");
            // Remove just the external event subscription, keeping actual toggle
            // handlers bound, to hold a real stale-UI window deterministically.
            settings.TestPauseReadingPreferenceEvents();
            try
            {
                ApplicationPreferences.EditorReadingAids = ReadingAids.Braces;
                whitespace.IsOn = true;
                Check(ApplicationPreferences.EditorReadingAids == (ReadingAids.Braces | ReadingAids.Whitespace),
                    "A changed toggle merges only its flag with the latest preference, preserving another window's unseen changes.");
            }
            finally { settings.TestResumeReadingPreferenceEvents(); }
            await CloseSettingsAsync(host.Page);
        }
        finally
        {
            ApplicationPreferences.TestBeforePreferenceWrite = previousWrite;
            ApplicationPreferences.EditorReadingAids = original;
            if (host.Page.TestFeatureSettingsOpen) await CloseSettingsAsync(host.Page);
        }
    }

    private static async Task VerifyLoadTerminalReplayAsync(FeatureTestHost host, bool canceled)
    {
        var core = ((TextEditor)host.Core.GetSelectedReadyEditor()).TestNativeCore;
        core.SetSyntaxLanguage(DocumentLanguages.PlainText, "terminal.txt");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("old"));
        using var cancellation = new CancellationTokenSource();
        var installs = core.TestSyntaxInstallCount;
        var work = core.TestLoadNativeStreamAsync(stream, canceled ? 3UL : 100UL, cancellation.Token);
        Exception failure = null;
        try
        {
            Check(!work.IsCompleted && !core.IsInputEnabled && !core.TestInputGate.IsEnabled, "The terminal-load fixture holds a real native load on its owner UI turn.");
            core.SetSyntaxLanguage(DocumentLanguages.Find("csharp"), "terminal.cs");
            core.SetSyntaxLanguage(DocumentLanguages.Find("python"), "terminal.py");
            Check(core.TestSyntaxInstallPending && core.TestSyntaxInstallCount == installs,
                "Desired language requests are held by the actual managed document load.");
            if (canceled) cancellation.Cancel();
        }
        finally
        {
            try { await work; }
            catch (Exception error) { failure = error; }
        }
        Check(failure != null && (canceled ? failure is OperationCanceledException : failure.HResult == unchecked((int)0x80070026)) && core.IsInputEnabled &&
            !core.TestSyntaxInstallPending && core.TestInstalledSyntaxProfile == "python" &&
            core.TestFeatureNative.GetLexerLanguage() == "python" && core.TestSyntaxInstallCount == installs + 1,
            "Failed/canceled real native load preserves its error and installs exactly the latest pending lexer after actual terminal completion.");
    }

    private static async Task VerifyReadOnlyAidsAsync(FeatureTestHost host)
    {
        var editor = (TextEditor)host.Core.GetSelectedReadyEditor();
        var core = editor.TestNativeCore;
        var native = core.TestFeatureNative;
        var original = ApplicationPreferences.EditorReadingAids;
        try
        {
            editor.SetLanguageOverride("plaintext");
            core.SetText("(中文😀) 中文😀\0"); native.SetSel(1, 11);
            ApplicationPreferences.EditorReadingAids = ReadingAids.Braces | ReadingAids.Occurrences;
            var revision = native.DocumentRevision;
            var contentVersion = core.ContentVersion;
            var styledEnd = native.EndStyled;
            native.SetTargetRange(2, 5);
            native.TargetStartVirtualSpace = 2;
            native.TargetEndVirtualSpace = 3;
            using (var reader = native.AcquireUtf8Reader())
            {
                Check(native.ReadOnly && core.IsEnabled && core.IsLoaded,
                    "The ordinary reader fixture keeps the actual loaded editor enabled while retaining its native read lease.");
                Check(native.Length == 24 && core.TestReadReadingRange(2, 5).SequenceEqual(new byte[] { 0xb8, 0xad, 0xe6 }) &&
                    core.TestReadReadingRange(22, 24).SequenceEqual(new byte[] { 0x80, 0x00 }),
                    "The legal counted copy preserves unaligned UTF-8 byte edges and an embedded NUL under the actual ordinary reader lease.");
                core.TestReadingTick();
                Check(native.IndicatorValueAt(8, 1) != 0 && native.IndicatorValueAt(8, 13) != 0 &&
                    native.CurrentPos == 11 && native.Anchor == 1 && native.TargetStart == 2 && native.TargetEnd == 5 &&
                    native.TargetStartVirtualSpace == 2 && native.TargetEndVirtualSpace == 3,
                    "An actual ordinary reader permits counted Unicode occurrence highlighting without borrowing a forbidden pointer or altering selection/target.");
                native.SetSel(0, 0);
                core.RefreshReadingAids();
                Check(core.TestHighlightedBracePair == (0L, 11L) && native.TargetStart == 2 && native.TargetEnd == 5 &&
                    native.TargetStartVirtualSpace == 2 && native.TargetEndVirtualSpace == 3 &&
                    native.DocumentRevision == revision && core.ContentVersion == contentVersion && native.EndStyled == styledEnd && !core.TestReadingTimerEnabled,
                    "An actual ordinary reader permits style-aware brace pairing while preserving byte offsets, text revision, target and settled timer.");
            }
            Check(!native.ReadOnly, "The actual ordinary reader releases its temporary read-only lease.");
            core.SelectAll(); editor.TypeText("(x) x"); native.SetSel(1, 2);
            native.ReadOnly = true;
            core.TestReadingTick();
            Check(native.IndicatorValueAt(8, 1) != 0 && native.IndicatorValueAt(8, 4) != 0 && !core.TestReadingTimerEnabled,
                "Permanent read-only mode computes legal occurrence indicators once and does not rearm a hot timer.");
            native.SetSel(0, 0); core.RefreshReadingAids();
            Check(core.TestHighlightedBracePair == (0L, 2L), "Read-only brace navigation keeps its legal style-aware pairing.");
            ApplicationPreferences.EditorReadingAids = ReadingAids.None;
            core.TestReadingTick();
            Check(native.IndicatorValueAt(8, 1) == 0 && !core.TestReadingTimerEnabled,
                "Disabling aids clears a read-only editor's old indicators without creating a retry loop.");
            var search = core.FindAsync(new SearchContext("x", useRegex: true));
            try
            {
                Check(!search.IsCompleted && core.TestNativeRegexOperations > 0,
                    "The read-only aids fixture also admits a real native regex worker.");
                core.TestReadingTick();
                Check(!core.TestReadingTimerEnabled, "Reading aids do not poll while a real managed native operation owns style storage.");
            }
            finally { await search; }
            Check(core.TestReadingTimerEnabled, "Actual native regex terminal completion schedules the deferred reading-aid refresh once.");
            core.TestReadingTick();
            Check(!core.TestReadingTimerEnabled, "The terminal refresh settles without an ongoing read-only retry.");
        }
        finally { native.ReadOnly = false; ApplicationPreferences.EditorReadingAids = original; }
        await Task.CompletedTask;
    }

    private static async Task VerifyFindAllAdmissionAsync(FeatureTestHost host)
    {
        var editor = (TextEditor)host.Core.GetSelectedReadyEditor();
        editor.TestNativeCore.SetText(string.Empty);
        editor.ShowFindAndReplaceControl(false);
        var find = editor.TestFindControl;
        await UntilAsync(() => find?.IsLoaded == true, "The Ctrl+Enter fixture owns the actual Find panel.");
        var query = find.TestFindInput;
        var calls = 0;
        SearchContext lastContext = null;
        void FindAll(object sender, FindAndReplaceEventArgs args)
        {
            if (args.FindAndReplaceMode != FindAndReplaceMode.FindAll) return;
            ++calls;
            lastContext = args.SearchContext;
        }

        async Task SetQueryAsync(string text, Action beforeTextChanged = null)
        {
            Check(query.Text != text, "The Find admission fixture changes the actual query before observing TextChanged.");
            var changed = false;
            void Changed(object sender, TextChangedEventArgs args)
            {
                if (query.Text == text) changed = true;
            }
            query.TextChanged += Changed;
            try
            {
                query.Text = text;
                if (beforeTextChanged != null)
                {
                    Check(!changed, "The latest-text admission guard is exercised before the asynchronous TextChanged projection.");
                    beforeTextChanged();
                }
                // TextChanged is asynchronous. Observe its real delivery before
                // asserting the command state projected by the owning handler.
                await UntilAsync(() => changed && query.Text == text,
                    "The actual Find query delivers TextChanged before checking its command projection.");
            }
            finally { query.TextChanged -= Changed; }
        }

        find.OnFindAndReplaceButtonClicked += FindAll;
        try
        {
            Check(query.Text == string.Empty && !find.TestFindAllEnabled,
                "An initially empty loaded Find panel disables its actual Find All command.");
            find.TestInvokeFindAllClick();
            find.TestInvokeFindAllAccelerator();
            Check(calls == 0 && !editor.TestSearchPending && !editor.TestFindAllVisible,
                "An initially empty Find panel rejects both click and Ctrl+Enter.");
            editor.TestNativeCore.SetText("x x");
            await SetQueryAsync("x");
            Check(find.TestFindAllEnabled, "A real nonempty TextChanged enables the Find All command.");
            await SetQueryAsync(string.Empty, () =>
            {
                Check(find.TestFindAllEnabled, "The empty-query guard is tested while the previous nonempty button projection is still enabled.");
                find.TestInvokeFindAllClick();
                find.TestInvokeFindAllAccelerator();
                Check(calls == 0 && !editor.TestSearchPending && !editor.TestFindAllVisible,
                    "The latest empty text rejects click and Ctrl+Enter before the button projection catches up.");
            });
            Check(!find.TestFindAllEnabled, "The actual Find All button rejects an empty search.");
            find.TestInvokeFindAllAccelerator();
            Check(calls == 0 && !editor.TestFindAllVisible, "Ctrl+Enter preserves the disabled/empty command admission policy.");
            await SetQueryAsync("x");
            Check(find.TestFindAllEnabled, "A later nonempty TextChanged re-enables the Find All command.");
            find.TestSetFindAllEnabled(false);
            find.TestInvokeFindAllClick();
            find.TestInvokeFindAllAccelerator();
            Check(calls == 0, "A nonempty query does not bypass an explicitly disabled Find All command.");
            find.TestSetFindAllEnabled(true);
            find.TestInvokeFindAllAccelerator();
            Check(calls == 1, "Ctrl+Enter admits a nonempty enabled Find All request exactly once.");
            await UntilAsync(() => !editor.TestSearchPending, "The admitted Find All worker drains before cleanup.");
            Check(lastContext?.SearchText == "x" && !lastContext.UseRegex,
                "The admitted accelerator request carries the latest literal search context.");

            await SetQueryAsync("x x");
            Invoke(Named<MenuFlyoutItem>(find, "FindAllButton"));
            await UntilAsync(() => calls == 2 && !editor.TestSearchPending,
                "The actual menu click admits exactly one nonempty request and drains its worker.");
            Check(lastContext?.SearchText == "x x" && !lastContext.UseRegex,
                "The actual Find All menu click carries the latest literal query.");

            Named<ToggleMenuFlyoutItem>(find, "UseRegexToggle").IsChecked = true;
            await SetQueryAsync("[");
            Check(find.TestFindAllEnabled, "A nonempty invalid regex is admitted for actual engine validation.");
            find.TestInvokeFindAllAccelerator();
            Check(calls == 3 && lastContext?.SearchText == "[" && lastContext.UseRegex,
                "Ctrl+Enter admits an invalid nonempty regex exactly once with the actual regex option.");
            var resources = ResourceLoader.GetForCurrentView();
            var summary = Named<TextBlock>(editor, "FindAllFullSummary");
            await UntilAsync(() => !editor.TestSearchPending && editor.TestFindAllVisible &&
                summary.Text.Contains(
                    resources.GetString("FindAndReplace_NotificationMsg_InvalidRegex"), StringComparison.Ordinal),
                "The admitted invalid regex reaches the real engine error presentation.");

            await SetQueryAsync(string.Empty, () =>
            {
                find.TestInvokeFindAllClick();
                find.TestInvokeFindAllAccelerator();
                Check(calls == 3 && !editor.TestSearchPending,
                    "Clearing an invalid regex rejects click and Ctrl+Enter before TextChanged without starting another worker.");
            });
            Check(!find.TestFindAllEnabled && !editor.TestFindAllVisible,
                "The empty TextChanged disables Find All and clears the obsolete regex error.");
            Named<ToggleMenuFlyoutItem>(find, "UseRegexToggle").IsChecked = false;
            await SetQueryAsync("x");
            Invoke(Named<MenuFlyoutItem>(find, "FindAllButton"));
            await UntilAsync(() => calls == 4 && !editor.TestSearchPending,
                "A valid nonempty query after the empty regex transition admits one real menu request.");
            Check(find.TestFindAllEnabled && lastContext?.SearchText == "x" && !lastContext.UseRegex,
                "The final command uses the latest nonempty text and restored literal option.");
        }
        finally { find.OnFindAndReplaceButtonClicked -= FindAll; editor.HideFindAndReplaceControl(); }
    }

    private static async Task VerifyBackgroundSnapshotIntentAsync(FeatureTestHost host)
    {
        var original = ApplicationPreferences.IsSessionSnapshotEnabled;
        try
        {
            await host.Page.TestSnapshotSettingAsync(true);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = host.Page.TestController.TestHoldSessionOperationAsync(async () => { entered.SetResult(); await release.Task; });
            await entered.Task;
            var notices = host.Page.TestBackupFailureNoticeCount;
            Task background = null;
            Task disabled = null;
            try
            {
                background = host.Page.TestEnteredBackgroundAsync();
                Check(!background.IsCompleted, "The actual background save waits behind an admitted session operation.");
                disabled = host.Page.TestSnapshotSettingAsync(false);
                await UntilAsync(() => !host.Page.TestController.IsBackupEnabled,
                    "OFF closes backup admission before the held save enters capture.");
            }
            finally
            {
                release.TrySetResult();
                await held;
                if (background != null) await background;
                if (disabled != null) await disabled;
            }
            Check(host.Page.TestBackupFailureNoticeCount == notices,
                "An obsolete background save declined after OFF does not report a save failure.");
            await host.Page.TestSnapshotSettingAsync(true);
            host.Page.TestController.BeforeSessionPublication = () => throw new IOException("Real background publication failure fixture.");
            try { await host.Page.TestEnteredBackgroundAsync(); }
            finally { host.Page.TestController.BeforeSessionPublication = null; }
            Check(host.Page.TestBackupFailureNoticeCount == notices + 1 && host.Page.TestController.IsBackupEnabled,
                "A current genuine background failure remains visible and preserves backup ownership/admission.");
        }
        finally { await host.Page.TestSnapshotSettingAsync(original); }
    }

    private static async Task VerifyRecoveryLaunchFenceAsync(FeatureTestHost host)
    {
        TestLauncher.Reset();
        try
        {
            TestLauncher.Failure = new IOException("Recovery shell launcher failure fixture.");
            await ChooseDialogAsync(host.Page.TestOfferRecoveryFolderAsync(), "PrimaryButton",
                ResourceLoader.GetForCurrentView().GetString("SessionCorruptionErrorDialog_BlockedContent"));
            Check(TestLauncher.Requests.Count == 1 && TestLauncher.Requests[0].FolderPath != null,
                "The actual recovery dialog action observes a failing shell boundary without an escaping async-void exception.");
            await host.Page.TestDisposeWindowAsync();
            await host.Page.TestOpenRecoveryFolderAsync();
            host.Page.TestOpenContainingFolder();
            Check(TestLauncher.Requests.Count == 1, "A retained recovery action cannot invoke the shell after its page closes.");
        }
        finally { TestLauncher.Reset(); }
    }
}

// XAML getters can change before inherited-tree events are delivered. These
// observers are registered after the production constructor handlers. Waits
// prove the specific callback boundary; polling and text remain separate oracles.
// Detached initialization checks local intent at real Loaded without requiring
// an IsEnabledChanged callback for the initial unloaded property assignment.
internal sealed partial class EditorEnablementEvents : IDisposable
{
    private readonly TextEditor _editor;
    private readonly TextEditorCore _core;
    private readonly StringBuilder _log;
    private readonly StringBuilder _trace = new();
    private int _loaded, _unloaded, _outerEnabled, _outerDisabled, _coreEnabled, _coreDisabled;
    private int _nativeEnabled, _nativeDisabled, _readyCoreEnabled, _readyCoreDisabled, _readyOuterEnabled, _readyOuterDisabled, _readyNativeEnabled;

    internal EditorEnablementEvents(TextEditor editor, StringBuilder log = null)
    {
        _editor = editor;
        _core = editor.TestNativeCore;
        _log = log;
        ((FrameworkElement)editor).Loaded += Loaded;
        editor.Unloaded += Unloaded;
        editor.IsEnabledChanged += OuterChanged;
        _core.IsEnabledChanged += CoreChanged;
        _core.TestInputGate.IsEnabledChanged += NativeGateChanged;
        _editor.InputReadinessChanged += ReadinessReconciled;
        Observe("subscribed after constructor handlers");
    }

    private string State => $"outer={_editor.IsEnabled}, core={_core.IsEnabled}, loaded={_editor.IsLoaded}/{_core.IsLoaded}, " +
        $"inputReady={_core.IsInputEnabled}, privateNative={_core.TestInputGate.IsEnabled}, privateOuter={_editor.TestInputGate.IsEnabled}, polling={_editor.TestPollingActive}, canChangeLanguage={_editor.CanChangeLanguage}, contentVersion={_core.ContentVersion}, " +
        $"events loaded/unloaded={_loaded}/{_unloaded}, outerEnabled/disabled={_outerEnabled}/{_outerDisabled}, coreEnabled/disabled={_coreEnabled}/{_coreDisabled}";
    internal void Observe(string stage)
    {
        var line = stage + ": " + State;
        _trace.AppendLine(line);
        _log?.AppendLine("OBS: EditorEnablementEvents — " + line);
    }
    internal void Assert(bool condition, string message) => Check(condition, message + "\n" + _trace + "current: " + State);
    private void Loaded(object sender, RoutedEventArgs args) { ++_loaded; Observe("actual base Loaded callback completed"); }
    private void Unloaded(object sender, RoutedEventArgs args) { ++_unloaded; Observe("actual Unloaded callback completed"); }
    private void OuterChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if ((bool)args.NewValue) ++_outerEnabled; else ++_outerDisabled;
        Observe("actual outer IsEnabledChanged callback completed; NewValue=" + args.NewValue);
    }
    private void CoreChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if ((bool)args.NewValue) ++_coreEnabled; else ++_coreDisabled;
        Observe("actual core IsEnabledChanged callback completed; NewValue=" + args.NewValue);
    }
    private void NativeGateChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if ((bool)args.NewValue) ++_nativeEnabled; else ++_nativeDisabled;
        Observe("actual private native gate event; NewValue=" + args.NewValue);
    }
    private void ReadinessReconciled(object sender, EventArgs args)
    {
        _readyCoreEnabled = _coreEnabled; _readyCoreDisabled = _coreDisabled;
        _readyOuterEnabled = _outerEnabled; _readyOuterDisabled = _outerDisabled;
        _readyNativeEnabled = _nativeEnabled;
        Observe("production input/presentation reconciliation completed");
    }
    internal Func<bool> AfterCoreChanged(bool enabled)
    {
        var previous = enabled ? _coreEnabled : _coreDisabled;
        return () => (enabled ? _readyCoreEnabled : _readyCoreDisabled) > previous && _core.IsInputEnabled == enabled;
    }
    private Func<bool> AfterOuterChanged(bool enabled)
    {
        var previous = enabled ? _outerEnabled : _outerDisabled;
        var corePrevious = enabled ? _coreEnabled : _coreDisabled;
        return () => (enabled ? _readyOuterEnabled : _readyOuterDisabled) > previous &&
            (enabled ? _readyCoreEnabled : _readyCoreDisabled) > corePrevious &&
            _editor.IsEnabled == enabled && _core.IsEnabled == enabled;
    }
    internal Func<bool> AfterCoreRoundTrip()
    {
        var disabled = _nativeDisabled;
        var enabled = _nativeEnabled;
        return () => _nativeDisabled > disabled && _readyNativeEnabled > enabled && _core.IsInputEnabled;
    }
    internal Func<bool> AfterLoaded()
    {
        var previous = _loaded;
        return () => _loaded > previous && _editor.IsLoaded && _core.IsLoaded;
    }
    internal Func<bool> AfterUnloaded()
    {
        var previous = _unloaded;
        return () => _unloaded > previous && !_editor.IsLoaded;
    }
    internal async Task WaitAsync(Func<bool> completed, string message)
    {
        Observe("before event wait: " + message);
        try { await UntilAsync(completed, message); }
        catch (TimeoutException error) { Observe("event wait timed out"); throw new TimeoutException(message + "\n" + _trace, error); }
        Observe("after event wait: " + message);
    }
    internal async Task SetCoreEnabledAsync(bool enabled, string message)
    {
        Assert(_core.IsEnabled != enabled, "The fixture must request a real core transition.");
        var completed = AfterCoreChanged(enabled);
        Observe("before core IsEnabled=" + enabled);
        _core.IsEnabled = enabled;
        Observe("immediately after core IsEnabled=" + enabled);
        if (!enabled) Assert(!_editor.CanChangeLanguage, "The direct command gate closes before any delayed core event side effect.");
        await WaitAsync(completed, message);
    }
    internal async Task SetOwnerEnabledAsync(Control owner, bool enabled, string message)
    {
        Assert(owner.IsEnabled != enabled && _editor.IsEnabled != enabled && _core.IsEnabled != enabled,
            "The fixture must request a real outer and inherited core transition.");
        var completed = AfterOuterChanged(enabled);
        Observe("before owning control IsEnabled=" + enabled);
        owner.IsEnabled = enabled;
        Observe("immediately after owning control IsEnabled=" + enabled);
        if (!enabled && (ReferenceEquals(owner, _editor) || !_editor.IsEnabled || !_core.IsEnabled))
            Assert(!_editor.CanChangeLanguage, "The direct command gate closes as soon as an actual effective getter is disabled.");
        await WaitAsync(completed, message);
        if (!enabled) Assert(!_editor.CanChangeLanguage, "The inherited command gate is closed after both actual disable callbacks.");
    }
    public void Dispose()
    {
        ((FrameworkElement)_editor).Loaded -= Loaded;
        _editor.Unloaded -= Unloaded;
        _editor.IsEnabledChanged -= OuterChanged;
        _core.IsEnabledChanged -= CoreChanged;
        _core.TestInputGate.IsEnabledChanged -= NativeGateChanged;
        _editor.InputReadinessChanged -= ReadinessReconciled;
    }
}
