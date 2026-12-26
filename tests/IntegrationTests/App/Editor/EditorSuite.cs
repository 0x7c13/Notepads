// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Theming;
using Windows.ApplicationModel.Activation;
using Windows.Graphics.Display;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace NotepadsEditorTests;

internal static partial class EditorSuite
{
    private const int DefaultStyle = (int)WinUIEditor.StylesCommon.Default;
    private const int LineNumberStyle = (int)WinUIEditor.StylesCommon.LineNumber;
    private const int IllegalMethodCall = unchecked((int)0x8000000E); // E_ILLEGAL_METHOD_CALL
    private const int ObjectClosed = unchecked((int)0x80000013); // RO_E_CLOSED

    private static void WriteDiagnostic(string text) => System.IO.File.WriteAllText(
        System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, "diagnostic.txt"), text);

    internal static async Task RunAsync(string arguments, StringBuilder log)
    {
        WriteDiagnostic("Launching tests");

        try
        {
            if (arguments.StartsWith("--restore-perf-", StringComparison.Ordinal))
            {
                await SessionControllerTests.RunRestorePerformanceAsync(arguments, log);
                return;
            }
            if (arguments.StartsWith("--interactive-test ", StringComparison.Ordinal))
            {
                await InteractiveEditorHost.StartAsync(arguments);
                return;
            }
            if (arguments.StartsWith("--lease-", StringComparison.Ordinal))
            {
                await SessionLeaseProcessTests.RunAsync(arguments);
                return;
            }
            if (arguments == "--performance")
            {
                await SessionPerformanceTests.RunAsync(log);
                return;
            }
            if (arguments is "--persistence" or "--session-resilience")
            {
                if (arguments == "--persistence") await DocumentBaselineTests.RunAsync(log);
                await SessionStorageTests.RunAsync(log);
                await SessionRecoveryTests.RunAsync(log);
                await SessionServiceTests.RunAsync(log);
                if (arguments == "--persistence")
                {
                    await SessionRegistryTests.RunAsync(log);
                    await SessionControllerTests.RunAsync(log);
                    await SessionRecoveryBindingTests.RunAsync(log);
                    await DocumentFileWriterTests.RunAsync(log);
                }
                return;
            }
            await CheckColdNativeFactoryAsync();
            using var appearance = NotepadsIntegrationTests.AppearanceFeatureTests.PreserveAppearance();
            log.AppendLine("PASS: journal static factory activates from packaged metadata before any native editor exists.");
            WriteDiagnostic("Constructing native control");
            // Keep fit/overflow assertions independent of the remembered UWP
            // window bounds and the developer's display resolution.
            var core = new TextEditorCore
            {
                Width = 620, Height = 400,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
            };
            Windows.UI.Xaml.Automation.AutomationProperties.SetAutomationId(
                (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0], "SuiteEditor");
            WriteDiagnostic("Editor adapter constructed");
            var lineNumberReveal = (Border)((Grid)core.Content).Children[1];
            Check(lineNumberReveal.BorderThickness.Right == 0, "line-number hover border hidden by default");
            var backdrop = new Grid
            {
                Background = new Windows.UI.Xaml.Media.LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0),
                    EndPoint = new Windows.Foundation.Point(1, 1),
                    GradientStops =
                {
                    new Windows.UI.Xaml.Media.GradientStop { Color = Windows.UI.Color.FromArgb(255, 30, 36, 52), Offset = 0 },
                    new Windows.UI.Xaml.Media.GradientStop { Color = Windows.UI.Color.FromArgb(255, 64, 48, 36), Offset = 1 }
                }
                }
            };
            backdrop.Children.Add(core);
            Window.Current.Content = backdrop;
            WriteDiagnostic("Editor attached to window");
            Window.Current.Activate();
            if (string.IsNullOrEmpty(arguments))
                await AutomationNavigationTests.RunAsync(log, core);
            WriteDiagnostic("Window activated; importing initial text");
            const string imported = "你好😀\r\nx\nz\r\0end\r";
            const string normalized = "你好😀\rx\rz\r\0end\r";
            core.SetText(imported);
            WriteDiagnostic("Initial text loaded");
            var initialText = core.GetText();
            var nativeView = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
            var native = nativeView.Editor;
            Check(native.GetFontLocale() == LanguageOptions.EditorFontLocale,
                "Scintilla must receive the resolved DirectWrite locale.");
            if (string.IsNullOrEmpty(arguments) || arguments is "--editor" or "--automation-navigation" or "--native-faults")
                await CheckQueuedThemeDisposalAsync(log);
            if (string.IsNullOrEmpty(arguments) || arguments is "--editor" or "--automation-navigation" or "--native-faults")
            {
                TextStoreReadTests.Run(log);
                await TextStoreReadTests.CheckDeferredDispatchAsync(log);
                CheckFontSizeBoundaries(log);
            }
            if (string.IsNullOrEmpty(arguments) || arguments == "--editor")
                await RegexReplacementProgressTests.RunAsync(log);
            if (arguments == "--automation-navigation")
            {
                await AutomationNavigationTests.RunAsync(log, core);
                core.Dispose();
                return;
            }
            Check((native.StyleGetFore(LineNumberStyle) & 0xffffff) == 0x969696 &&
                unchecked((uint)native.GetElementColour(WinUIEditor.Element.CaretLineBack)) == 0x18ffffff,
                "the constructor colors a new editor from the Dark palette before any theme change");
            if (arguments == "--diff")
            {
                await DiffViewTests.RunAsync(log, core);
                core.Dispose();
                return;
            }
            if (arguments == "--syntax")
            {
                await SyntaxHighlightingTests.RunAsync(log, core);
                core.Dispose();
                return;
            }
            if (arguments == "--native-faults")
            {
                await SyntaxHighlightingTests.RunFaultsAsync(log, core);
#if DEBUG
                await CheckNativeFinalizedLoadAsync();
                await CheckNativeStaleLoadAsync();
                CheckConcurrentNativeReadLeaseRelease();
                log.AppendLine("PASS: finalized native controls reject blocked and late loads; concurrent native lease cleanup restores document admission.");
                await CheckNativeFinalizedJournalPreparationAsync();
                log.AppendLine("PASS: finalized native journal creation and import reject publication and release their prepared file handles.");
#endif
                core.Dispose();
                return;
            }
            if (arguments == "--regex-memory")
            {
                const int documentBytes = 8 * 1024 * 1024;
                WriteDiagnostic("Regex allocation: preparing a bounded-line document");
                native.UndoCollection = false;
                native.WrapMode = WinUIEditor.Wrap.None;
                var allocationFixture = new StringBuilder(documentBytes);
                var allocationLine = new string('x', 1023) + "\r";
                for (var index = 0; index < documentBytes / allocationLine.Length; index++) allocationFixture.Append(allocationLine);
                native.SetText(allocationFixture.ToString());
                WriteDiagnostic("Regex allocation: warming the native search path");
                // Warm the API/cache before measuring its document view.
                await native.FindRegexAsync("\\A", true, 0, false, false, -1);
                await Task.Delay(50);
                var managedBefore = GC.GetTotalMemory(false);
                var nativeBefore = Windows.System.MemoryManager.AppMemoryUsage;
                var peakManaged = managedBefore;
                var peakNative = nativeBefore;
                var operation = native.FindRegexAsync("\\A", true, 0, false, false, -1);
                WriteDiagnostic("Regex allocation: observing native search completion");
                var completion = operation.AsTask();
                do
                {
                    peakManaged = Math.Max(peakManaged, GC.GetTotalMemory(false));
                    peakNative = Math.Max(peakNative, Windows.System.MemoryManager.AppMemoryUsage);
                    if (completion.IsCompleted) break;
                    await Task.Delay(1);
                } while (!completion.IsCompleted);
                var result = await completion;
                Check(result.Status == WinUIEditor.EditorSearchStatus.Found && result.Start == 0 && result.End == 0,
                    "native search over the allocation fixture uses full-subject anchors");
                core.Dispose();
                log.AppendLine($"PASS: native regex allocation observation; document={documentBytes} bytes, managed delta={peakManaged - managedBefore}, app memory delta={peakNative - nativeBefore}. This is not a maximum-size or frame-rate claim.");
                return;
            }
            if (arguments == "--literal-performance")
            {
                await MeasureLiteralPerformanceAsync(core, log);
                core.Dispose();
                log.AppendLine("PASS: literal search and replacement observations.");
                return;
            }
            if (arguments == "--search")
            {
                await CheckSearchBehaviorAsync(core);
                core.Dispose();
                log.AppendLine("PASS: V2 search parity and mutation admission while disabled or holding a native read lease.");
                return;
            }
            if (arguments == "--native-storage")
            {
                await EditorStateTransferTests.RunAsync(log);
                await CheckNativeUtf8ContractsAsync();
                await CheckNativeJournalContractsAsync();
                core.Dispose();
                log.AppendLine("PASS: native read leases, undo-preserving load, bounded journal checkpoints/replay/rotation.");
                return;
            }
            if (arguments == "--window-move")
            {
                await EditorStateTransferTests.RunAsync(log);
                await NotepadsIntegrationTests.WindowMoveFeatureTests.RunAsync(log);
                core.Dispose();
                return;
            }
            native.GotoPos(0);
            Equal("", native.GetText(-1), "native text getter rejects a negative byte length");
            Equal("", native.GetCurLine(-1), "native line getter rejects a negative byte length");
            Equal("你", native.GetText(3), "native text getter uses the requested UTF-8 byte length");
            Equal("你", native.GetCurLine(3), "native line getter uses the requested UTF-8 byte length");
            native.SetRepresentation("😀", "Unicode representation 中文");
            Equal("Unicode representation 中文", native.GetRepresentation("😀"),
                "generated getter retains a converted Unicode key across both native calls");
            native.ClearRepresentation("😀");
            WriteDiagnostic("Initial text read: " + initialText.Length);
            Equal(normalized, initialText, "import/NUL/trailing newline");
            Check(!nativeView.MouseWheelZoomEnabled, "host owns percentage wheel zoom");
            var standaloneView = new WinUIEditor.EditorBaseControl();
            Check(standaloneView.MouseWheelZoomEnabled, "native wheel zoom stays enabled by default");
            try
            {
                standaloneView.Template = nativeView.Template;
                Check(standaloneView.Template != null && standaloneView.ApplyTemplate(),
                    "The actual native control template is applied before tree attachment");
                Check(!standaloneView.IsLoaded && standaloneView.XamlRoot == null,
                    "A real native template can be applied before XamlRoot attachment");
            }
            finally { standaloneView.Editor.PrivateLexerCall(0x4e50000b, 0); }
            await CheckNativeFinalizerReleaseAsync();
            await CheckDisposeReleasesDocumentAsync();
            log.AppendLine("PASS: V2 native control release from managed finalizers with a live UI dispatcher, and document release on Dispose.");
            await CheckNativeUtf8ContractsAsync();
            log.AppendLine("PASS: owned canonical UTF-8 stream loading, bounded native readers, edit leases, and atomic undo-preserving replacement.");
            await CheckNativeScrollWidthContractsAsync();
            await ScintillaUpgradeTests.RunAsync(log);
            log.AppendLine("PASS: native document, deletion, and font invalidation refresh tracked widths while preserving explicit fixed widths.");
            CheckNativeNotificationLifetime();
            log.AppendLine("PASS: borrowed native notification payloads expire safely while requested owned snapshots remain readable.");
            await CheckNativeJournalContractsAsync();
            log.AppendLine("PASS: bounded native edit journaling, durable immutable prefixes, atomic replay, imported continuation, and frozen save rotation.");
            var automationPeer = FrameworkElementAutomationPeer.CreatePeerForElement(nativeView);
            var textProvider = (ITextProvider)automationPeer.GetPattern(PatternInterface.Text);
            Check(textProvider != null, "native text automation pattern");
            var valueProvider = (IValueProvider)automationPeer.GetPattern(PatternInterface.Value);
            valueProvider.SetValue("automation😀\0tail");
            Equal("automation😀\0tail", core.GetText(), "automation replacement preserves embedded NUL");
            native.Undo();
            Equal(normalized, core.GetText(), "automation replacement is one undo action");
            native.ReadOnly = true;
            Check(valueProvider.IsReadOnly, "automation exposes native read-only state");
            var rejectedReadOnlyValue = false;
            try { valueProvider.SetValue("read-only replacement"); }
            catch (Exception) { rejectedReadOnlyValue = true; }
            Check(rejectedReadOnlyValue, "automation cannot replace a read-only document");
            native.ReadOnly = false;
            core.IsEnabled = false;
            Check(valueProvider.IsReadOnly, "automation exposes disabled editor state");
            var rejectedDisabledValue = false;
            try { valueProvider.SetValue("disabled replacement"); }
            catch (Exception) { rejectedDisabledValue = true; }
            Check(rejectedDisabledValue, "automation cannot edit during disabled document preparation");
            core.IsEnabled = true;
            Equal(normalized, core.GetText(), "rejected automation edits leave the document unchanged");
            var rangeBeforeEdit = textProvider.DocumentRange;
            Equal(normalized, rangeBeforeEdit.GetText(-1), "automation full text with embedded NUL");
            Equal(normalized, textProvider.DocumentRange.GetText(1024), "automation oversized text limit returns the full range");
            Equal("你", textProvider.DocumentRange.GetText(1), "automation Unicode character limit");
            Equal("你好😀", textProvider.DocumentRange.GetText(3), "automation UTF-8 boundaries");
            Equal("", textProvider.DocumentRange.GetText(0), "automation zero-length request");
            var characterRange = textProvider.DocumentRange;
            characterRange.ExpandToEnclosingUnit(Windows.UI.Xaml.Automation.Text.TextUnit.Character);
            Equal("你", characterRange.GetText(-1), "automation character expansion");
            Check(characterRange.Move(Windows.UI.Xaml.Automation.Text.TextUnit.Character, 1) == 1,
                "automation character movement");
            Equal("好", characterRange.GetText(-1), "automation movement keeps UTF-8 boundaries");
            Check(characterRange.MoveEndpointByUnit(Windows.UI.Xaml.Automation.Text.TextPatternRangeEndpoint.End,
                Windows.UI.Xaml.Automation.Text.TextUnit.Character, 1) == 1,
                "automation endpoint movement");
            Equal("好😀", characterRange.GetText(-1), "automation endpoint keeps emoji intact");
            Equal("好😀", characterRange.GetText(1024), "automation oversized limit respects a nonzero range start");
            var normalizedMove = textProvider.DocumentRange;
            Check(normalizedMove.Move(Windows.UI.Xaml.Automation.Text.TextUnit.Character, 1) == 1,
                "automation movement normalizes a multi-character range");
            Equal("好", normalizedMove.GetText(-1), "automation moved range contains one character");
            var endRange = textProvider.DocumentRange;
            Check(endRange.MoveEndpointByUnit(Windows.UI.Xaml.Automation.Text.TextPatternRangeEndpoint.Start,
                Windows.UI.Xaml.Automation.Text.TextUnit.Character, int.MaxValue) > 0,
                "automation endpoint stops at the document end");
            Equal("", endRange.GetText(-1), "automation endpoint at EOF is degenerate");
            Check(endRange.Move(Windows.UI.Xaml.Automation.Text.TextUnit.Character, 1) == 0,
                "automation movement at EOF does not wrap to the start");
            endRange.ExpandToEnclosingUnit(Windows.UI.Xaml.Automation.Text.TextUnit.Character);
            Equal("", endRange.GetText(-1), "automation character expansion at EOF stays empty");
            var lastCharacter = textProvider.DocumentRange;
            Check(lastCharacter.Move(Windows.UI.Xaml.Automation.Text.TextUnit.Character, int.MaxValue) > 0,
                "automation character range stops on the final character");
            Equal("\r", lastCharacter.GetText(-1), "automation end movement retains the final character");
            Check(lastCharacter.Move(Windows.UI.Xaml.Automation.Text.TextUnit.Character, 1) == 0,
                "automation final character cannot move beyond EOF");
            Check(lastCharacter.Move(Windows.UI.Xaml.Automation.Text.TextUnit.Character, int.MinValue) < 0,
                "automation movement stops at the document start");
            Equal("你", lastCharacter.GetText(-1), "automation start movement keeps Unicode intact");
            core.SetTextSelectionPosition(-10, int.MaxValue);
            core.GetTextSelectionPosition(out var restoredStart, out var restoredEnd);
            Check(restoredStart == 0 && restoredEnd == normalized.Length,
                "restored selection clamps negative start and oversized end");
            Equal(normalized.Replace('\0', ' '), core.GetSelectedText(),
                "selected text uses the native clipboard policy for embedded NUL");
            core.SetTextSelectionPosition(int.MaxValue, int.MaxValue);
            core.GetTextSelectionPosition(out var clampedStart, out var clampedEnd);
            Check(clampedStart == normalized.Length && clampedEnd == normalized.Length,
                "restored caret beyond EOF stays at EOF");
            core.SetTextSelectionPosition(-10, -10);
            core.GetTextSelectionPosition(out clampedStart, out clampedEnd);
            Check(clampedStart == 0 && clampedEnd == 0, "restored negative caret stays at the start");
            core.SetTextSelectionPosition(2, 4);
            WriteDiagnostic("Initial selection set");
            var initialSelection = core.GetSelectedText();
            WriteDiagnostic("Initial selection read: " + initialSelection.Length);
            Equal("😀", initialSelection, "UTF-16 emoji selection");
            core.GetLineColumnSelection(out var startLine, out _, out var column, out _, out var selected, out var lines);
            WriteDiagnostic("Line metadata read");
            Check(startLine == 1 && column == 3 && selected == 2 && lines == 5, "line/column/count");
            core.MarkSaved();
            WriteDiagnostic("Marked saved");
            core.TypeText("替换");
            WriteDiagnostic("Selection replaced");
            Check(core.IsDocumentModified, "save point left");
            WriteDiagnostic("Before undo");
            core.Undo();
            WriteDiagnostic("After undo");
            Equal(normalized, core.GetText(), "undo");
            Check(!core.IsDocumentModified, "save point reached");
            core.Redo();
            WriteDiagnostic("After redo");
            Check(core.IsDocumentModified, "redo");
            core.MarkModified();
            core.ClearUndoQueue();
            Check(core.IsDocumentModified, "recovered dirty state survives history reset");
            WriteDiagnostic("After recovery save point checks");
            ThemeSettingsService.AppAccentColor = Windows.UI.Color.FromArgb(255, 210, 52, 56);
            await Task.Delay(50);
            Check(unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionBack)) == 0xff3834d2,
                "active selection follows custom accent color");
            Check(unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionInactiveBack)) == 0xff3834d2,
                "Find result keeps custom accent color while editor loses focus");
            const string arabic = "مرحبا بالعالم 123 ABC";
            core.SetText(arabic);
            Equal(arabic, core.GetText(), "Arabic/mixed text round trip");
            core.SetTextSelectionPosition(0, 5);
            Equal("مرحبا", core.GetSelectedText(), "Arabic UTF-16 selection");
            Check(native.Bidirectional == WinUIEditor.Bidirectional.L2r,
                "native mixed-direction text support enabled");
            backdrop.FlowDirection = FlowDirection.RightToLeft;
            Check(core.FlowDirection == FlowDirection.LeftToRight && nativeView.FlowDirection == FlowDirection.LeftToRight,
                "RTL app chrome does not mirror native text or line numbers");
            backdrop.FlowDirection = FlowDirection.LeftToRight;
            await Task.Delay(100);
            Check(native.PointXFromPosition(0) > native.PointXFromPosition(2),
                "Arabic caret advances right-to-left without mirroring glyphs");
            const string mixed = "ABC مرحبا بالعالم 123 DEF";
            core.SetText(mixed);
            core.SetTextSelectionPosition(4, 9);
            Equal("مرحبا", core.GetSelectedText(), "Arabic word selected in mixed-direction text");
            await Task.Delay(100);
            var arabicStartX = native.PointXFromPosition(4);
            var arabicNextX = native.PointXFromPosition(6);
            Check(arabicStartX > arabicNextX, "mixed-direction Arabic caret order");
            var hit = native.PositionFromPointClose((arabicStartX + arabicNextX) / 2,
                native.PointYFromPosition(4) + (int)core.GetSingleLineHeight() / 2);
            Check(hit == 4 || hit == 6, "hit testing follows the rendered Arabic character");
            core.TypeText("أهلا");
            Equal("ABC أهلا بالعالم 123 DEF", core.GetText(), "Arabic replacement uses logical document order");
            core.Undo();
            Equal(mixed, core.GetText(), "mixed-direction replacement undo");
            if (arguments == "--bidi-preview")
            {
                core.SetText("مرحبا بالعالم\rABC مرحبا بالعالم 123 DEF\rالعربية: 123 (ABC)\rעברית ABC 123\rمرحبا\tABC\rالسَّلَامُ عَلَيْكُمْ\rArabic: العربية — English: hello");
                core.SetTextSelectionPosition(17, 22);
                var reference = new TextBlock
                {
                    Text = "LTR paragraph reference:\nمرحبا بالعالم\nABC مرحبا بالعالم 123 DEF\nالعربية: 123 (ABC)\nעברית ABC 123\nمرحبا\tABC\nالسَّلَامُ عَلَيْكُمْ\nArabic: العربية — English: hello",
                    FontFamily = core.FontFamily,
                    FontSize = core.FontSize,
                    Foreground = new SolidColorBrush(Windows.UI.Colors.White),
                    Margin = new Thickness(40, 10, 0, 10),
                    FlowDirection = FlowDirection.LeftToRight
                };
                backdrop.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                backdrop.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(reference, 1);
                backdrop.Children.Add(reference);
                core.Focus(FocusState.Programmatic);
                await Task.Delay(20000);
                backdrop.Children.Remove(reference);
                backdrop.RowDefinitions.Clear();
            }
            core.SetText("alpha bravo\rcharl delta\rechoo foxxx");
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 0;
            native.RectangularSelectionCaret = 27;
            Check(native.Selections == 3, "rectangular selection creates one range per row");
            CheckEditorPalette();
            ThemeSettingsService.SetTheme(ElementTheme.Light);
            await Task.Delay(100);
            Check((native.StyleGetFore(DefaultStyle) & 0xffffff) == 0x000000,
                "light theme uses dark editor text");
            Check((native.StyleGetFore(LineNumberStyle) & 0xffffff) == 0x696969,
                "light theme keeps line numbers dim");
            Check(unchecked((uint)native.GetElementColour(WinUIEditor.Element.CaretLineBack)) == 0x18000000,
                "light theme line highlight comes from theme resources");
            Check(unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionText)) == 0xffffffff &&
                unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionInactiveText)) == 0xffffffff,
                "light theme selections and inactive Find results use white text");
            CheckSelectionPalette(native, 0xff3834d2);
            ThemeSettingsService.SetTheme(ElementTheme.Dark);
            await Task.Delay(100);
            Check((native.StyleGetFore(DefaultStyle) & 0xffffff) == 0xffffff,
                "dark theme restores light editor text");
            Check((native.StyleGetFore(LineNumberStyle) & 0xffffff) == 0x969696 &&
                unchecked((uint)native.GetElementColour(WinUIEditor.Element.CaretLineBack)) == 0x18ffffff,
                "dark theme line numbers and line highlight come from theme resources");
            Check(unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionInactiveBack)) == 0xff3834d2,
                "theme switches preserve inactive selection accent");
            Check(unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionText)) == 0xffffffff &&
                unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionInactiveText)) == 0xffffffff,
                "theme switches preserve white selected text");
            Check(native.Selections == 3, "theme change preserves rectangular ranges");
            CheckSelectionPalette(native, 0xff3834d2);
            ThemeSettingsService.AppAccentColor = Windows.UI.Colors.DodgerBlue;
            await Task.Delay(50);
            Check(unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionBack)) == 0xffff901e &&
                unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionInactiveBack)) == 0xffff901e,
                "live accent change updates active and inactive selections");
            Check(unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionText)) == 0xffffffff &&
                unchecked((uint)native.GetElementColour(WinUIEditor.Element.SelectionInactiveText)) == 0xffffffff,
                "live accent change preserves white selected text");
            CheckSelectionPalette(native, 0xffff901e);
            native.SelectionMode = WinUIEditor.SelectionMode.Stream;
            native.UndoCollection = false;
            WriteDiagnostic("Second reset: undo disabled");
            native.ClearAll();
            WriteDiagnostic("Second reset: cleared");
            native.UndoCollection = true;
            Check(core.IsDocumentEmpty, "clear existing Unicode text with undo disabled");
            Equal("", textProvider.DocumentRange.GetText(-1), "automation empty document");
            Equal("", rangeBeforeEdit.GetText(-1), "automation range after document reset");
            Check(native.CaretLineLayer == WinUIEditor.Layer.UnderText, "translucent line highlight layer");
            core.DisplayLineHighlighter = false;
            Check(!native.CaretLineVisible, "line highlight disabled");
            core.DisplayLineHighlighter = true;
            Check((uint)native.GetElementColour(WinUIEditor.Element.CaretLineBack) >> 24 == 24, "line highlight alpha after toggling");
            core.SetText("中文 test TEST tester\r中文");
            WriteDiagnostic("Search text loaded");
            core.SetTextSelectionPosition(0, 0);
            WriteDiagnostic("Search selection reset");
            Check(((await core.FindAsync(new SearchContext("中文"), false, false)).Status == WinUIEditor.EditorSearchStatus.Found), "Unicode search");
            WriteDiagnostic("After Unicode search");
            Equal("中文", core.GetSelectedText(), "Unicode search selection");
            Check(((await core.ReplaceAllAsync(new SearchContext("test", matchWholeWord: true), "😀")).Status == WinUIEditor.EditorSearchStatus.Found), "whole word replace all");
            WriteDiagnostic("After literal replacement");
            Equal("中文 😀 😀 tester\r中文", core.GetText(), "whole word/case folding");
            core.Undo();
            Equal("中文 test TEST tester\r中文", core.GetText(), "replace all is one undo action");
            core.SetText("a1\ra2");
            Check(((await core.ReplaceAllAsync(new SearchContext("^a(\\d)$", useRegex: true), "$1😀")).Status == WinUIEditor.EditorSearchStatus.Found), "regex replacement");
            WriteDiagnostic("After regex replacement");
            var regexReplacementText = core.GetText();
            WriteDiagnostic("Regex replacement text read");
            Equal("1😀\r2😀", regexReplacementText, ".NET regex captures/multiline");
            WriteDiagnostic("Starting search behavior checks");
            await CheckSearchBehaviorAsync(core);
            WriteDiagnostic("Search behavior checks completed");
            log.AppendLine("PASS: case-sensitive search, forward/backward wrap, whole-word boundaries, single replacement, regex captures/escapes, and invalid regex.");
            await CheckLoadedIndentationAsync(native);
            await CheckNativeEditingCommandsAsync(core, native);
            WriteDiagnostic("Native editing command checks completed");
            log.AppendLine("PASS: native indentation/dedentation, reversed and rectangular selections, line-boundary exclusion, Unicode line joining, and grouped undo.");
            var selectionEvents = 0;
            core.SelectionChanged += (_, __) => selectionEvents++;
            core.SetText("selected text");
            core.SelectAll();
            await Task.Delay(50);
            selectionEvents = 0;
            core.TypeText("replacement");
            await Task.Delay(100);
            Check(!core.HasSelection && selectionEvents > 0, "selection status updates after replacing selected text");
            core.DisplayLineNumbers = false;
            Check(native.GetMarginWidthN(0) == 0 && lineNumberReveal.Visibility == Visibility.Collapsed,
                "line numbers and hover disappear together");
            core.DisplayLineNumbers = true;
            Check(native.GetMarginWidthN(0) > 0 && lineNumberReveal.Visibility == Visibility.Visible,
                "line numbers and hover return together");
            var horizontalBar = FindNamedDescendant<ScrollBar>(nativeView, "HorizontalScrollBar");
            Check(horizontalBar != null, "horizontal scrollbar template part");
            core.SetText("short");
            await Task.Delay(100);
            Check(horizontalBar.Visibility == Visibility.Collapsed, "short line hides horizontal scrollbar");
            core.SetText(new string('x', 800));
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                () => horizontalBar.Visibility == Visibility.Visible, "overflow shows horizontal scrollbar");
            native.XOffset = 140;
            var previousXOffset = native.XOffset;
            var previousForeground = native.StyleGetFore(DefaultStyle);
            native.StyleSetFore(DefaultStyle, previousForeground ^ 0x00FFFFFF);
            native.StyleSetFore(DefaultStyle, previousForeground);
            native.StyleClearAll();
            nativeView.SetBackgroundColor(Windows.UI.Colors.Transparent);
            native.FontQuality = native.FontQuality;
            await Task.Delay(100);
            Check(previousXOffset > 0 && native.XOffset == previousXOffset,
                "color-only theme updates preserve the horizontal viewport after repaint");
            native.DeleteRange(0, 1);
            Check(horizontalBar.Visibility == Visibility.Visible && native.XOffset == previousXOffset,
                "deleting text keeps the horizontal scrollbar and viewport");
            await Task.Delay(150);
            Check(horizontalBar.Visibility == Visibility.Visible && native.XOffset == previousXOffset,
                "re-measuring after a deletion keeps the viewport while text still overflows");
            native.DeleteRange(0, native.Length - 5);
            await Task.Delay(150);
            Check(native.XOffset == previousXOffset, "re-measuring after an edit never moves the horizontal viewport");
            // At column 0, styling the lines below a long line must not shrink the width to theirs.
            core.SetSyntaxLanguage(DocumentLanguages.Find("csharp"), "sample.cs");
            await core.LoadTextAsync(new string('x', 800) + new StringBuilder().Insert(0, "\rint value = 1;", 400));
            await Task.Delay(150);
            var longLineWidth = native.ScrollWidth;
            native.FirstVisibleLine = 200;
            await Task.Delay(150);
            Check(native.FirstVisibleLine == 200 && native.XOffset == 0 && native.ScrollWidth >= longLineWidth &&
                horizontalBar.Visibility == Visibility.Visible, "paging a highlighted file past its long line keeps the horizontal scrollbar");
            core.SetSyntaxLanguage(DocumentLanguages.Find("python"), "sample.py");
            await Task.Delay(150);
            Check(native.ScrollWidth >= longLineWidth && horizontalBar.Visibility == Visibility.Visible,
                "a language reinstall that restyles the visible lines keeps the horizontal scrollbar");
            core.SetSyntaxLanguage(DocumentLanguages.PlainText, "sample.txt");
            core.SetText(new string('x', 800));
            await Task.Delay(100);
            var imageTarget = FindNamedDescendant<Border>(nativeView, "ImageTarget");
            Check(imageTarget != null && horizontalBar.ActualHeight > 0, "horizontal scrollbar laid out");
            var textBottom = imageTarget.TransformToVisual(nativeView)
                .TransformPoint(new Windows.Foundation.Point(0, imageTarget.ActualHeight)).Y;
            var barTop = horizontalBar.TransformToVisual(nativeView)
                .TransformPoint(new Windows.Foundation.Point()).Y;
            Check(textBottom <= barTop + 0.5, "horizontal scrollbar does not cover the text surface");
            core.TextWrapping = TextWrapping.Wrap;
            await Task.Delay(200);
            Check(horizontalBar.Visibility == Visibility.Collapsed, "Word Wrap hides horizontal scrolling");
            core.TextWrapping = TextWrapping.NoWrap;
            await Task.Delay(200);
            Check(horizontalBar.Visibility == Visibility.Visible, "disabling Word Wrap restores horizontal overflow");
            Check(Math.Abs(horizontalBar.Margin.Left - lineNumberReveal.Width) < 1,
                "horizontal scrollbar starts after line numbers");
            var scale = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362)
                ? nativeView.XamlRoot.RasterizationScale
                : DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
            var additionalMargin = (int)Math.Round(7 * scale);
            native.SetMarginWidthN(1, additionalMargin);
            Check(Math.Abs(horizontalBar.Margin.Left -
                (native.GetMarginWidthN(0) + additionalMargin) / scale) < 1,
                "native scrollbar follows all fixed margins synchronously");
            native.SetMarginWidthN(1, 0);
            core.SetFontZoomFactor(110);
            Check(Math.Abs(horizontalBar.Margin.Left - lineNumberReveal.Width) < 1,
                "horizontal scrollbar follows zoomed line numbers");
            core.SetFontZoomFactor(100);
            await Task.Delay(50);
            var defaultLineHeight = core.GetSingleLineHeight();
            core.SetFontZoomFactor(510);
            Check(core.GetFontZoomFactor() == 500 && native.StyleGetSizeFractional(DefaultStyle) == 5250,
                "zoom clamps at 500 percent with matching native font size");
            core.SetFontZoomFactor(500);
            Check(!nativeView.MouseWheelZoomEnabled && native.Zoom == 0 && core.GetFontZoomFactor() == 500 &&
                native.StyleGetSizeFractional(DefaultStyle) == 5250,
                "repeated upper-limit zoom keeps the application's percentage font size");
            core.SetFontZoomFactor(5);
            Check(core.GetFontZoomFactor() == 10 && native.StyleGetSizeFractional(DefaultStyle) == 105,
                "zoom clamps at 10 percent with matching native font size");
            core.SetFontZoomFactor(10);
            Check(native.Zoom == 0 && core.GetFontZoomFactor() == 10 && native.StyleGetSizeFractional(DefaultStyle) == 105,
                "repeated lower-limit zoom keeps the application's percentage font size");
            core.FontSize = 1400;
            Check(core.GetFontZoomFactor() == 500 && core.FontSize == 70,
                "direct font-size changes respect the zoom bounds");
            core.SetFontZoomFactor(100);
            await Task.Delay(50);
            Check(native.Zoom == 0 && core.GetFontZoomFactor() == 100 &&
                native.StyleGetSizeFractional(DefaultStyle) == 1050 && core.GetSingleLineHeight() == defaultLineHeight,
                "reset restores actual default font metrics after percentage zoom");
            await Task.Delay(150);
            Check(horizontalBar.Visibility == Visibility.Visible,
                "reset keeps horizontal scrolling when text still overflows");
            core.DisplayLineNumbers = false;
            Check(horizontalBar.Margin.Left == 0, "horizontal scrollbar reaches left edge without line numbers");
            core.DisplayLineNumbers = true;
            await EditorTestLayout.EnsureWindowVisibleAsync(nativeView);
            var overflowWidth = native.ScrollWidth;
            core.SelectAll();
            core.TypeText("short");
            Check(core.GetText() == "short" && !core.HasSelection, "replacing the overflowing line committed the short text");
            // Deletion retains the old width until the visible editor's width timer runs.
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                () => native.ScrollWidth < overflowWidth, "deleting overflow remeasures the tracked width", milliseconds: 200);
            Check(horizontalBar.Maximum == 0 && horizontalBar.Visibility == Visibility.Collapsed,
                $"deleting overflow hides horizontal scrollbar (width={native.ScrollWidth}, offset={native.XOffset}, viewport={horizontalBar.ViewportSize})");
            core.SetText(new string('x', 50));
            await Task.Delay(100);
            Check(horizontalBar.Visibility == Visibility.Collapsed, "zoom-reset fixture fits at default font size");
            core.SetFontZoomFactor(500);
            await Task.Delay(200);
            Check(horizontalBar.Visibility == Visibility.Visible, "enlarged font shows horizontal overflow");
            native.XOffset = 100;
            Check(native.XOffset > 0, "enlarged text can be scrolled horizontally");
            core.SetFontZoomFactor(100);
            await Task.Delay(200);
            Check(horizontalBar.Visibility == Visibility.Collapsed && native.XOffset == 0,
                "zoom reset hides scrollbar and clears offset when text fits again");
            core.SetText(new string('x', 800));
            core.SetFontZoomFactor(300);
            await Task.Delay(200);
            var zoomedWidth = native.ScrollWidth;
            native.XOffset = zoomedWidth;
            core.SetFontZoomFactor(100);
            await Task.Delay(200);
            Check(horizontalBar.Visibility == Visibility.Visible && native.XOffset > 0 && native.XOffset < native.ScrollWidth &&
                native.ScrollWidth < zoomedWidth, "zooming out while scrolled right keeps text in view");
            native.XOffset = 0;
            core.SetFontZoomFactor(500);
            core.TextWrapping = TextWrapping.Wrap;
            await Task.Delay(200);
            Check(native.WrapCount(0) > 2, "single document line wraps into multiple display rows");
            native.FirstVisibleLine = 2;
            await Task.Delay(50);
            Check(native.FirstVisibleLine >= 2, "wrapped document is scrolled below its first display row");
            var wrappedRanges = textProvider.GetVisibleRanges();
            Check(wrappedRanges.Length == 1 && wrappedRanges[0].GetText(1024).Length > 0,
                "automation maps wrapped display rows to valid document ranges");
            native.FirstVisibleLine = 0;
            core.SetFontZoomFactor(100);
            core.TextWrapping = TextWrapping.NoWrap;
            using (var neverShown = new TextEditorCore())
            {
                neverShown.SetScrollViewerInitPosition(12, 345);
                neverShown.GetScrollViewerPosition(out var pendingHorizontal, out var pendingVertical);
                Check(pendingHorizontal == 12 && pendingVertical == 345, "a tab that was never shown keeps its restored scroll offsets");
            }
            log.AppendLine("PASS: editor text, navigation, recovery and presentation.");
            log.AppendLine("  Text: normalization, NUL, UTF-16, line index, BiDi caret/hit testing/replacement, Unicode search.");
            log.AppendLine("  State: undo/save points, recovery, UI Automation text ranges, selection colors.");
            log.AppendLine("  View: zoom limits/reset, never-shown scroll offsets.");

            await core.LoadTextAsync("first😀\r\nsecond中文\nthird");
            Equal("first😀\rsecond中文\rthird", core.GetText(), "async loading applies V2 newline/Unicode normalization");
            Check(core.GoTo(3), "Go To navigates to the requested line");
            core.GetLineColumnSelection(out startLine, out _, out column, out _, out _, out lines);
            Check(startLine == 3 && column == 1 && lines == 3, "Go To reports the expected V2 line and column");
            Check(!core.GoTo(0) && !core.GoTo(4), "Go To rejects out-of-range lines");
            await core.LoadTextAsync("再次加载😀\r\nend");
            Equal("再次加载😀\rend", core.GetText(), "reload resets the V2 document correctly");
            Check((native.LineCharacterIndex & WinUIEditor.LineCharacterIndexType.Utf16) != 0,
                "native document attachment retains the UTF-16 index");
            var textBeforeCancellation = core.GetText();
            using (var stream = await CreateUtf8StreamAsync(Encoding.UTF8.GetBytes("cancelled candidate 😀\rsecond line")))
            using (var overlap = await CreateUtf8StreamAsync(Encoding.UTF8.GetBytes("overlapping candidate")))
            using (var input = stream.GetInputStreamAt(0))
            using (var overlapInput = overlap.GetInputStreamAt(0))
            {
                var canceledLoad = native.LoadUtf8Async(input, stream.Size, false);
                // Cancel() reports Canceled at once; this task waits until the worker stops reading the stream.
                var canceledCompletion = canceledLoad.AsTask();
                bool rejectedOverlap = false;
                try { await native.LoadUtf8Async(overlapInput, overlap.Size, false); }
                catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejectedOverlap = true; }
                Check(rejectedOverlap, "native loader rejects overlapping operations on one editor");
                canceledLoad.Cancel();
                bool observedCancellation = false;
                try { await canceledCompletion; }
                catch (OperationCanceledException) { observedCancellation = true; }
                Check(observedCancellation, "native loader reports cancellation");
            }
            Equal(textBeforeCancellation, core.GetText(), "cancelled and overlapping loads keep the existing document");
            await core.LoadTextAsync("after cancellation😀\r\nend");
            Equal("after cancellation😀\rend", core.GetText(), "native loader restarts immediately after cancellation and retired loads cannot overwrite it");
            log.AppendLine("PASS: V2 async load/reload, Go To boundaries, Word Wrap, and scrollbar layout.");
            core.RequestedTheme = ElementTheme.Dark;
            core.SetFontZoomFactor(110);
            core.SetFontZoomFactor(100);
            Check(native.CaretLineLayer == WinUIEditor.Layer.UnderText, "highlight after theme/font changes");
            Check(lineNumberReveal.BorderThickness.Right == 0, "line-number border remains hidden after theme/font changes");
            await CheckThemeAppliesOnlyOnChangeAsync(backdrop, core, native);
            log.AppendLine("PASS: editor colors from theme resources; tab re-entry, repeated theme notifications and unchanged font sizes keep applied styles.");
            await CheckDialogThemeResourcesAsync();
            log.AppendLine("PASS: dialog background and hyperlink colors follow a dialog theme that differs from the application theme.");
            // Runs before the syntax tests, which configure the native lexer directly.
            await IndentationTests.RunAsync(log, core);
            core.Focus(FocusState.Programmatic);
            if (arguments == "--preview") await Task.Delay(20000);
            await SyntaxHighlightingTests.RunAsync(log, core);
            await DiffViewTests.RunAsync(log, core);
            core.Dispose();
        }
        catch (Exception ex) { WriteDiagnostic(ex.ToString()); throw; }
    }

    private static void Check(bool condition, string test) { if (!condition) throw new Exception(test); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateNativeFinalizerFixtures()
    {
        var plain = new WinUIEditor.EditorBaseControl();
        var edited = new WinUIEditor.EditorBaseControl();
        edited.Editor.PasteText("finalizer resources😀");
        return [new WeakReference(plain), new WeakReference(edited)];
    }

    private static async Task<InMemoryRandomAccessStream> CreateUtf8StreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        try
        {
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static string ReadUtf8Buffer(IBuffer buffer)
    {
        var bytes = new byte[buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task CheckSaveReaderReadOnlyReentrancyAsync()
    {
        // Larger than the eager-copy threshold so the save cursor observes live
        // document offsets and would be corrupted by a spurious edit notification.
        var original = new byte[128 * 1024];
        for (var index = 0; index < original.Length; ++index) original[index] = (byte)(32 + index % 95);
        foreach (var notification in new[] { WinUIEditor.ModificationFlags.InsertCheck,
            WinUIEditor.ModificationFlags.BeforeInsert, WinUIEditor.ModificationFlags.BeforeDelete })
        {
            var control = new WinUIEditor.EditorBaseControl();
            var editor = control.Editor;
            editor.ModEventMask = WinUIEditor.ModificationFlags.EventMaskAll;
            using (var stream = await CreateUtf8StreamAsync(original))
            using (var input = stream.GetInputStreamAt(0))
                await editor.LoadUtf8Async(input, (ulong)original.Length, false);
            using var reader = control.AcquireSaveReader();
            var callbackReached = false;
            var rejected = false;
            WinUIEditor.ModifiedHandler changeReadOnly = (sender, modification) =>
            {
                if ((modification.ModificationType & (int)notification) == 0) return;
                callbackReached = true;
                try { sender.ReadOnly = true; }
                catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejected = true; }
            };
            editor.Modified += changeReadOnly;
            var delete = notification == WinUIEditor.ModificationFlags.BeforeDelete;
            const int position = 123;
            const string insertion = "inserted";
            try
            {
                if (delete) editor.DeleteRange(position, insertion.Length);
                else editor.InsertText(position, insertion);
            }
            finally { editor.Modified -= changeReadOnly; }
            // Check admission before reading: the unfixed insertion path can
            // request bytes past the unchanged live buffer's end.
            Check(callbackReached && rejected, $"{notification} must reject ReadOnly=true during an edit.");
            Check(!editor.ReadOnly, $"{notification} must leave the live document writable.");
            var before = Encoding.UTF8.GetString(original);
            var expected = delete ? before.Remove(position, insertion.Length) : before.Insert(position, insertion);
            Equal(expected, editor.GetText(editor.Length + 1), $"{notification} must allow the original edit to finish.");
            using var captured = new MemoryStream();
            while (captured.Length < original.Length)
            {
                var chunk = await reader.ReadAsync(captured.Length, 4093);
                var bytes = chunk.ToArray();
                Check(bytes.Length != 0, $"{notification} snapshot must make progress before EOF.");
                captured.Write(bytes);
            }
            Check(captured.ToArray().AsSpan().SequenceEqual(original), $"{notification} must preserve every captured save byte.");
        }
    }

    private static async Task CheckSaveReaderAsync()
    {
        var control = new WinUIEditor.EditorBaseControl();
        var editor = control.Editor;
        var random = new Random(247);
        var original = new byte[256 * 1024];
        for (var i = 0; i < original.Length; i++) original[i] = (byte)random.Next(32, 127);
        using var stream = await CreateUtf8StreamAsync(original);
        using var input = stream.GetInputStreamAt(0);
        await editor.LoadUtf8Async(input, (ulong)original.Length, false);
        using var reader = control.AcquireSaveReader();
        Check(!editor.ReadOnly, "A save cursor must leave input enabled.");
        using (var leased = editor.AcquireUtf8Reader())
        using (var nested = control.AcquireSaveReader())
            Check(nested.Length == reader.Length && editor.ReadOnly, "A save cursor preserves independent reader ownership.");
        using var deferredReader = control.AcquireSaveReader();
        Task<IBuffer> deferred = null;
        bool rejectedPartialEdit = false;
        editor.SetSavePoint();
        WinUIEditor.SavePointLeftHandler readFromEdit = (_, _) =>
        {
            try { reader.Read(0, 4); }
            catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejectedPartialEdit = true; }
            deferred = deferredReader.ReadAsync(0, 4).AsTask();
        };
        editor.SavePointLeft += readFromEdit;
        var closing = control.AcquireSaveReader();
        WinUIEditor.ModifiedHandler closeFromEdit = (_, _) => closing.Dispose();
        editor.Modified += closeFromEdit;
        try { editor.InsertText(0, "new"); }
        finally
        {
            editor.SavePointLeft -= readFromEdit;
            editor.Modified -= closeFromEdit;
            closing.Dispose();
        }
        Check(rejectedPartialEdit && deferred != null, "A synchronous read inside SavePointLeft must leave its cursor untouched.");
        var prefix = (await deferred.WaitAsync(TimeSpan.FromSeconds(5))).ToArray();
        Check(prefix.AsSpan().SequenceEqual(original.AsSpan(0, 4)), "An asynchronous read from the same notification returns the captured bytes.");
        using var actual = new MemoryStream();
        while (actual.Length < original.Length)
        {
            var chunk = await reader.ReadAsync(actual.Length, 4093);
            var bytes = chunk.ToArray();
            actual.Write(bytes);
            // Include edits at the cursor, in already-read text and in unread ranges.
            int pos = (int)Math.Min(actual.Length - 2, editor.Length - 4);
            editor.DeleteRange(pos, 4);
            editor.InsertText(pos, "undo");
            editor.Undo();
            editor.Redo();
            for (var i = 0; i < 4; i++)
            {
                pos = random.Next(0, (int)editor.Length - 30);
                editor.DeleteRange(pos, random.Next(1, 30));
                editor.InsertText(pos, "x");
            }
        }
        Check(actual.ToArray().AsSpan().SequenceEqual(original), "Streaming, overlapping edits and undo/redo must preserve every original byte.");
        Check(editor.Length != original.Length, "Concurrent edits reached the live document.");
    }

    private static async Task CheckNativePreservedStylesAsync()
    {
        foreach (var tokenBearing in new[] { false, true })
        {
            var view = new WinUIEditor.EditorBaseControl();
            var native = view.Editor;
            try
            {
                native.CodePage = 65001;
                native.SetText("before");
                var bytes = Encoding.UTF8.GetBytes("after");
                using (var stream = await CreateUtf8StreamAsync(bytes))
                using (var input = stream.GetInputStreamAt(0))
                {
                    var load = tokenBearing ? native.LoadUtf8WithUndoTokenAsync(input, (ulong)bytes.Length, 41) :
                        native.LoadUtf8Async(input, (ulong)bytes.Length, true);
                    var rejectedLexer = false;
                    try { native.SetILexer(0); }
                    catch (Exception error) when (error.HResult == IllegalMethodCall) { rejectedLexer = true; }
                    await load;
                    Check(rejectedLexer, "A stream replacement holds the same lexer policy admission through publication");
                }
                native.StartStyling(0, 0);
                native.SetStyling(native.Length, 7);
                Check(native.GetText(native.Length) == "after" &&
                    (native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) == 0 && native.GetStyleAt(1) == 7,
                    "Both preserved-undo stream APIs retain generic mandatory style storage: token=" + tokenBearing);
                native.SetSel(0, 0);
                native.StartStyling(1, 0);
                native.SetStyling(2, 5);
                var blocked = 0;
                void TryRestyle(Action changeStyle)
                {
                    try { changeStyle(); }
                    catch (Exception error) when (error.HResult == IllegalMethodCall) { blocked++; }
                }
                WinUIEditor.ModifiedHandler restyle = (sender, change) =>
                {
                    if ((change.ModificationType & (int)WinUIEditor.ModificationFlags.DeleteText) == 0) return;
                    TryRestyle(() => sender.AddStyledText(2, new byte[] { 65, 9 }));
                    TryRestyle(() => sender.StartStyling(1, 0));
                    TryRestyle(() => sender.SetStyling(1, 9));
                    TryRestyle(() => sender.SetStylingEx(1, "\t"));
                    TryRestyle(() => sender.ClearDocumentStyle());
                };
                native.ModEventMask = WinUIEditor.ModificationFlags.EventMaskAll;
                Check(native.PrivateLexerCall(0x4e50000e, 21) == 1, "Arm inline rollback with manual styling.");
                native.Modified += restyle;
                try
                {
                    var failed = await native.ReplaceAllLiteralAsync("ft", true, false, "longer");
                    Check(failed.Status == WinUIEditor.EditorSearchStatus.Failed && native.GetText(native.Length) == "after" &&
                        blocked == 5 && native.EndStyled == 3 && native.GetStyleAt(3) == 7 &&
                        native.GetStyleAt(0) == 7 && native.GetStyleAt(1) == 5 && native.GetStyleAt(2) == 5 && native.GetStyleAt(4) == 7,
                        "Rollback must preserve both removed and untouched manual styles.");
                }
                finally
                {
                    native.Modified -= restyle;
                    Check(native.PrivateLexerCall(0x4e50000e, 22) == 1, "The style rollback fault was consumed.");
                }
                native.Undo();
                Equal("before", native.GetText(native.Length), "Preserved mandatory styles retain the actual text undo operation");
                native.Redo();
                Equal("after", native.GetText(native.Length), "Preserved mandatory styles retain the actual text redo operation");
            }
            finally
            {
                try { native.PrivateLexerCall(0x4e50000b, 0); }
                finally { GC.KeepAlive(view); }
            }
        }
    }

    private static async Task CheckNativeUtf8ContractsAsync()
    {
        await CheckNativePreservedStylesAsync();
        // One chunk boundary is enough to verify the streaming contract;
        // this fixture makes no engine size/performance claim.
        var fixture = new WinUIEditor.EditorBaseControl();
        var editor = fixture.Editor;
        editor.CodePage = (int)WinUIEditor.EditorConstants.ScCpUtf8;
        var emptyRevision = editor.DocumentRevision;
        using (var stream = new InMemoryRandomAccessStream())
        using (var input = stream.GetInputStreamAt(0))
        {
            var rejected = false;
            try { await editor.LoadUtf8WithUndoTokenAsync(input, 0, 1); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected && editor.DocumentRevision == emptyRevision && !editor.CanUndo() && !editor.Modify,
                "An empty token-bearing load cannot create an action or dirty an empty document.");
        }
        var large = new string('a', 256 * 1024 - 1) + "😀\r中文" + new string('b', 768 * 1024);
        var largeBytes = Encoding.UTF8.GetBytes(large);
        using (var stream = await CreateUtf8StreamAsync(largeBytes))
        using (var input = stream.GetInputStreamAt(0))
            await editor.LoadUtf8Async(input, (ulong)largeBytes.Length, false);
        Equal(large, editor.GetText(editor.Length + 1), "large stream handles a split UTF-8 scalar");
        // The split emoji takes four UTF-8 bytes but two UTF-16 code units.
        var nextLine = large.IndexOf('\r') + 1;
        const WinUIEditor.LineCharacterIndexType utf16 = WinUIEditor.LineCharacterIndexType.Utf16;
        Check(editor.IndexPositionFromLine(1, utf16) == nextLine &&
            editor.LineFromIndexPosition(nextLine - 1, utf16) == 0 &&
            editor.LineFromIndexPosition(nextLine, utf16) == 1,
            "The long-line UTF-16 index must count a scalar split across load chunks.");
        // Test both unbroken sequences and transitions at a read boundary.
        // No rejected chunk may replace the previously attached document.
        foreach (var (offset, malformed) in new (int, byte[])[]
        {
            (12, [0xe4, 0x80, 0x41]), (33, [0xe4, 0x41, 0x80]), (65, [0x0a]),
            (256 * 1024 - 1, [0xe0, 0x9f, 0xbf, 0x61]), (256 * 1024 - 1, [0xed, 0xa0, 0x80, 0x61]),
            (256 * 1024 - 1, [0xf0, 0x8f, 0xbf, 0xbf]), (256 * 1024 - 1, [0xf4, 0x90, 0x80, 0x80]),
            (256 * 1024, [0xff]), (largeBytes.Length - 1, [0xe4])
        })
        {
            var invalid = (byte[])largeBytes.Clone();
            malformed.CopyTo(invalid, offset);
            using var stream = await CreateUtf8StreamAsync(invalid);
            using var input = stream.GetInputStreamAt(0);
            var rejected = false;
            try { await editor.LoadUtf8Async(input, (ulong)invalid.Length, false); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, $"Invalid canonical UTF-8 at byte {offset} was accepted.");
        }
        Equal(large, editor.GetText(editor.Length + 1), "failed large load replaced the original document");
        var canonical = new string('a', 65535) + "😀\0tail\r中文";
        var bytes = Encoding.UTF8.GetBytes(canonical);
        using (var stream = await CreateUtf8StreamAsync(bytes))
        using (var input = stream.GetInputStreamAt(0))
            await editor.LoadUtf8Async(input, (ulong)bytes.Length, false);
        Equal(canonical, editor.GetText(editor.Length + 1), "canonical streaming handles a split UTF-8 scalar and embedded NUL");
        await CheckSaveReaderReadOnlyReentrancyAsync();
        await CheckSaveReaderAsync();
        Check(editor.EOLMode == WinUIEditor.EndOfLine.Cr, "canonical stream loading owns the native CR editing policy");
        Equal("a", ReadUtf8Buffer(editor.ReadUtf8Range(65534, 4)), "bounded reads trim a partial UTF-8 scalar");
        Equal("😀", ReadUtf8Buffer(editor.ReadUtf8Range(65535, 4)), "bounded reads admit one complete four-byte scalar");
        var ownedChunk = editor.ReadUtf8Range(65535, 4);
        Equal("\0tai", ReadUtf8Buffer(editor.ReadUtf8Range(65539, 4)), "bounded reads preserve NUL bytes");
        Check(editor.ReadUtf8Range(editor.Length, 4).Length == 0, "bounded read returns an empty EOF buffer");
        var rejectedBoundary = false;
        try { editor.ReadUtf8Range(65536, 4); }
        catch (ArgumentException) { rejectedBoundary = true; }
        Check(rejectedBoundary, "bounded read rejects a continuation-byte offset");
        using (var reader = editor.AcquireUtf8Reader())
        {
            Check(reader.Length == (ulong)bytes.Length && editor.ReadOnly, "native reader pins length and freezes edits");
            editor.SetText("blocked mutation");
            Equal(canonical, editor.GetText(editor.Length + 1), "native read lease rejects ordinary text mutation");
            var rejectedUnfreeze = false;
            try { editor.ReadOnly = false; }
            catch (Exception) { rejectedUnfreeze = true; }
            Check(rejectedUnfreeze, "native read lease rejects programmatic unfreeze");
            var rejectedPointer = false;
            try { fixture.SendMessage(WinUIEditor.ScintillaMessage.GetCharacterPointer, 0, 0); }
            catch (Exception) { rejectedPointer = true; }
            Check(rejectedPointer, "native read lease rejects gap-moving raw pointers");
            editor.GotoPos(65539);
            Check(editor.CurrentPos == 65539, "native reader permits navigation");
            var fromWorker = await Task.Run(async () => ReadUtf8Buffer(await reader.ReadAsync(65535, 4)));
            Equal("😀", fromWorker, "reader marshals an async worker read to its native owner");
            using (var secondReader = editor.AcquireUtf8Reader()) secondReader.Dispose();
            Check(editor.ReadOnly, "one remaining reader keeps edits frozen");
        }
        Check(!editor.ReadOnly, "last reader restores the prior writable state");
        editor.ReadOnly = true;
        using (var readOnlyReader = editor.AcquireUtf8Reader()) { }
        Check(editor.ReadOnly, "reader restores a prior read-only document");
        editor.ReadOnly = false;
        foreach (var invalid in new[] { Encoding.UTF8.GetBytes("not\ncanonical"),
            Encoding.UTF8.GetBytes(new string('a', 65536) + "\ninvalid"), [0xf0, 0x9f], [0xed, 0xa0, 0x80] })
        {
            var rejected = false;
            using (var stream = await CreateUtf8StreamAsync(invalid))
            using (var input = stream.GetInputStreamAt(0))
            {
                try { await editor.LoadUtf8Async(input, (ulong)invalid.Length, false); }
                catch (ArgumentException) { rejected = true; }
            }
            Check(rejected, "native stream import rejects noncanonical or malformed UTF-8");
            Equal(canonical, editor.GetText(editor.Length + 1), "invalid stream import preserves the previous document");
        }
        using (var stream = await CreateUtf8StreamAsync(Encoding.UTF8.GetBytes("source")))
        using (var input = stream.GetInputStreamAt(0))
        {
            var rejectedCap = false;
            try { await editor.LoadUtf8Async(input, (ulong)int.MaxValue + 1, false); }
            catch (ArgumentException) { rejectedCap = true; }
            Check(rejectedCap && stream.Position == 0, "stream admission rejects Int32 overflow before reading");
        }
        editor.SetSel(0, 1);
        editor.PasteText("B");
        Equal("😀", ReadUtf8Buffer(ownedChunk), "owned byte buffers survive subsequent document edits");
        var edited = "B" + canonical.Substring(1);
        var replacement = Encoding.UTF8.GetBytes("replacement😀\0tail\rfinal");
        var rejectedTruncatedStream = false;
        using (var stream = await CreateUtf8StreamAsync(replacement))
        using (var input = stream.GetInputStreamAt(0))
        {
            try { await editor.LoadUtf8Async(input, (ulong)replacement.Length + 1, true); }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80070026)) { rejectedTruncatedStream = true; }
        }
        Check(rejectedTruncatedStream, "native replacement rejects a source truncated during preparation");
        Equal(edited, editor.GetText(editor.Length + 1), "failed stream preparation preserves the complete original text and undo owner");
        var rejectedCallbackAllocate = false;
        var rejectedCallbackUndoReset = false;
        WinUIEditor.ModifiedHandler transactionCallback = (sender, modification) =>
        {
            if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.BeforeDelete) == 0) return;
            try { sender.Allocate(sender.Length + 1048576); }
            catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejectedCallbackAllocate = true; }
            try { sender.EmptyUndoBuffer(); }
            catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejectedCallbackUndoReset = true; }
        };
        editor.Modified += transactionCallback;
        using (var stream = await CreateUtf8StreamAsync(replacement))
        using (var input = stream.GetInputStreamAt(0))
            await editor.LoadUtf8Async(input, (ulong)replacement.Length, true);
        editor.Modified -= transactionCallback;
        Check(rejectedCallbackAllocate && rejectedCallbackUndoReset, "atomic replacement rejects callback reallocation and undo-history destruction");
        Equal("replacement😀\0tail\rfinal", editor.GetText(editor.Length + 1), "undo-preserving stream replacement commits counted bytes");
        editor.Undo();
        Equal(edited, editor.GetText(editor.Length + 1), "one undo reverses the whole stream replacement");
        editor.Undo();
        Equal(canonical, editor.GetText(editor.Length + 1), "replacement retains prior native undo history");
        editor.Redo();
        editor.Redo();
        Equal("replacement😀\0tail\rfinal", editor.GetText(editor.Length + 1), "replacement history supports redo including NUL");
        using (var stream = await CreateUtf8StreamAsync(bytes))
        using (var input = stream.GetInputStreamAt(0))
        using (var nextStream = await CreateUtf8StreamAsync(Encoding.UTF8.GetBytes("successor")))
        using (var nextInput = nextStream.GetInputStreamAt(0))
        {
            var canceled = editor.LoadUtf8Async(input, (ulong)bytes.Length, true);
            canceled.Cancel();
            try { await canceled; }
            catch (OperationCanceledException) { }
            await editor.LoadUtf8Async(nextInput, 9, true);
        }
        Equal("successor", editor.GetText(editor.Length + 1), "canceled stream generation cannot publish over its successor");
        var ansiFixture = new WinUIEditor.EditorBaseControl();
        var ansiEditor = ansiFixture.Editor;
        ansiEditor.CodePage = 0;
        ansiEditor.SetText("unchanged");
        var rejectedAnsiRead = false;
        try { ansiEditor.ReadUtf8Range(0, 4); }
        catch (ArgumentException) { rejectedAnsiRead = true; }
        var rejectedAnsiLease = false;
        try { using var reader = ansiEditor.AcquireUtf8Reader(); }
        catch (ArgumentException) { rejectedAnsiLease = true; }
        var rejectedAnsiReplace = false;
        using (var stream = await CreateUtf8StreamAsync(Encoding.UTF8.GetBytes("canonical")))
        using (var input = stream.GetInputStreamAt(0))
        {
            try { await ansiEditor.LoadUtf8Async(input, 9, true); }
            catch (ArgumentException) { rejectedAnsiReplace = true; }
        }
        Check(rejectedAnsiRead && rejectedAnsiLease && rejectedAnsiReplace, "UTF-8 range, lease, and undo-preserving APIs reject an ANSI document");
        Equal("unchanged", ansiEditor.GetText(ansiEditor.Length + 1), "UTF-8 admission leaves an ANSI document unchanged");
        GC.KeepAlive(fixture);
        GC.KeepAlive(ansiFixture);
    }

    private static async Task CheckColdNativeFactoryAsync()
    {
        // A missing isolated file proves that cold activation reached native
        // validation. No editor, instance checkpoint, or factory cache exists.
        var path = System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path,
            "cold-journal-factory-" + Guid.NewGuid().ToString("N") + ".npj");
        var reachedNativeFileAccess = false;
        try { await WinUIEditor.EditorJournalCheckpoint.OpenAsync(path, 0, 0, 48, new string('0', 64)); }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { reachedNativeFileAccess = true; }
        Check(reachedNativeFileAccess, "cold static factory resolves through the package registration");
    }

    private static async Task CheckNativeScrollWidthContractsAsync()
    {
        // Exercise the component directly, without a host width reset. Width
        // re-measurement requires loaded controls and their real visual timers.
        var host = Window.Current.Content as Panel;
        Check(host != null, "native width fixtures have the real window panel");
        var fixture = new WinUIEditor.EditorBaseControl
        {
            Width = 500, Height = 150, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        var stylingFixture = new WinUIEditor.EditorBaseControl
        {
            Width = 500, Height = 150, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        var fixtureHost = new StackPanel
        {
            Width = 500, Height = 300, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        var editor = fixture.Editor;
        var stylingEditor = stylingFixture.Editor;
        try
        {
            await EditorTestLayout.EnsureWindowVisibleAsync(host);
            // AfterPaintAsync removes each one-shot handler before returning,
            // including on failure, so finalization cannot retain the delegates.
            await Task.WhenAll(
                EditorTestLayout.AfterPaintAsync(editor, () => fixtureHost.Children.Add(fixture)),
                EditorTestLayout.AfterPaintAsync(stylingEditor, () =>
                {
                    fixtureHost.Children.Add(stylingFixture);
                    host.Children.Add(fixtureHost);
                }));
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                () => fixture.IsLoaded && fixture.ActualWidth > 0 && fixture.ActualHeight > 0 &&
                    stylingFixture.IsLoaded && stylingFixture.ActualWidth > 0 && stylingFixture.ActualHeight > 0,
                "native width fixtures are loaded with measured geometry");
            editor.ScrollWidthTracking = true;
            editor.ScrollWidth = 9000;
            var bytes = Encoding.UTF8.GetBytes("original\rnext");
            using (var stream = await CreateUtf8StreamAsync(bytes))
            using (var input = stream.GetInputStreamAt(0))
                await editor.LoadUtf8Async(input, (ulong)bytes.Length, false);
            Check(editor.ScrollWidth < 9000, "document attachment retires the previous tracked pixel width");
            editor.ScrollWidth = 9000;
            editor.SelectAll();
            editor.Clear();
            Check(editor.ScrollWidth == 9000, "native deletion keeps the published width until it is measured again");
            await Task.Delay(150);
            Check(editor.ScrollWidth == 1, "native deletion re-measures tracked width even without a host modification handler");
            editor.PasteText("editable");
            editor.ScrollWidth = 9000;
            editor.StyleSetSizeFractional(DefaultStyle, editor.StyleGetSizeFractional(DefaultStyle) + 100);
            await Task.Delay(150);
            Check(editor.ScrollWidth < 9000, "native font-size changes retire stale tracked metrics");
            editor.StyleClearAll();
            editor.ScrollWidth = 9000;
            editor.XOffset = 140;
            var previousOffset = editor.XOffset;
            editor.StyleSetFore(0, 0x102030);
            editor.StyleSetBack(0, 0x405060);
            editor.SetElementColour(WinUIEditor.Element.SelectionBack, unchecked((int)0xFF123456));
            editor.StyleClearAll();
            editor.FontQuality = editor.FontQuality;
            Check(editor.ScrollWidth == 9000 && editor.XOffset == previousOffset,
                "color-only styles, selection colors, and identical fonts preserve tracked width and horizontal position");
            Check((editor.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) != 0,
                "canonical plain-text stream fixture omits per-byte style storage");
            Check((stylingEditor.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) == 0,
                "token-width fixture has native style storage");
            stylingEditor.PasteText("editable");
            stylingEditor.ScrollWidthTracking = true;
            stylingEditor.StyleSetSizeFractional(1, 3000);
            stylingEditor.StyleSetSizeFractional(2, 800);
            stylingEditor.StartStyling(0, 0);
            stylingEditor.SetStyling(stylingEditor.Length, 1);
            Check(stylingEditor.GetStyleAt(0) == 1, "token-width fixture applies the wide-font style");
            stylingEditor.ScrollWidth = 9000;
            stylingEditor.StartStyling(0, 0);
            stylingEditor.SetStyling(stylingEditor.Length, 2);
            await Task.Delay(150);
            Check(stylingEditor.GetStyleAt(0) == 2 && stylingEditor.ScrollWidth < 9000,
                "changing token runs from a wide font to a narrow font retires tracked metrics");
            stylingEditor.ScrollWidth = 9000;
            stylingEditor.StyleClearAll();
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                () => stylingEditor.ScrollWidth < 9000, "clearing styles with different font metrics retires tracked width");
            editor.ScrollWidth = 9000;
            var replacement = Encoding.UTF8.GetBytes("replacement");
            using (var stream = await CreateUtf8StreamAsync(replacement))
            using (var input = stream.GetInputStreamAt(0))
                await editor.LoadUtf8Async(input, (ulong)replacement.Length, true);
            Check(editor.ScrollWidth < 9000, "undo-preserving publication resets tracked width on the existing document");
            editor.ScrollWidth = 9000;
            editor.SelectAll();
            editor.Clear();
            editor.ScrollWidth = 9000;
            await Task.Delay(150);
            Check(editor.ScrollWidth == 9000, "a fixed width cancels a pending re-measure from the tracking policy");

            editor.ScrollWidthTracking = false;
            editor.ScrollWidth = 9000;
            editor.SelectAll();
            editor.Clear();
            Check(editor.ScrollWidth == 9000, "native deletion preserves an explicitly fixed scroll width");
            editor.StyleSetSizeFractional(DefaultStyle, 1100);
            Check(editor.ScrollWidth == 9000, "font invalidation preserves an explicitly fixed scroll width");
            using (var stream = await CreateUtf8StreamAsync(bytes))
            using (var input = stream.GetInputStreamAt(0))
                await editor.LoadUtf8Async(input, (ulong)bytes.Length, false);
            Check(editor.ScrollWidth == 9000, "document attachment preserves fixed scroll-width policy");
            using (var stream = await CreateUtf8StreamAsync(replacement))
            using (var input = stream.GetInputStreamAt(0))
                await editor.LoadUtf8Async(input, (ulong)replacement.Length, true);
            Check(editor.ScrollWidth == 9000, "undo-preserving publication preserves fixed scroll-width policy");
            editor.ScrollWidthTracking = true;
            Check(editor.ScrollWidth == 1, "enabling intrinsic tracking retires metrics from the previous fixed-width policy");
            GC.KeepAlive(fixture);
            GC.KeepAlive(stylingFixture);
        }
        finally
        {
            try
            {
                try { editor.PrivateLexerCall(0x4e50000b, 0); }
                finally { stylingEditor.PrivateLexerCall(0x4e50000b, 0); }
            }
            finally
            {
                host.Children.Remove(fixtureHost);
            }
        }
    }

    private static void CheckNativeNotificationLifetime()
    {
        var fixture = new WinUIEditor.EditorBaseControl();
        var editor = fixture.Editor;
        editor.CodePage = (int)WinUIEditor.EditorConstants.ScCpUtf8;
        var summaries = new System.Collections.Generic.Queue<(int, int, int, int, int)>();
        WinUIEditor.ModificationSummaryHandler summary = (type, position, length, lines, token) =>
            summaries.Enqueue((type, position, length, lines, token));
        var compared = 0;
        var matched = true;
        WinUIEditor.ModifiedHandler detail = (_, change) =>
        {
            matched &= summaries.Count == 1 && summaries.Dequeue() ==
                (change.ModificationType, change.Position, change.Length, change.LinesAdded, change.Token);
            compared++;
        };
        fixture.ModificationSummary += summary;
        editor.Modified += detail;
        editor.PasteText("a\r中😀");
        editor.Undo();
        editor.Redo();
        editor.SelectAll();
        editor.PasteText("");
        editor.Modified -= detail;
        fixture.ModificationSummary -= summary;
        Check(matched && compared >= 3 && summaries.Count == 0,
            "Every modification summary precedes and agrees with the public notification.");
        editor.SelectAll();
        WinUIEditor.ModifiedEventArgs borrowed = null, owned = null;
        WinUIEditor.ModifiedHandler borrowHandler = (sender, modification) =>
        {
            if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.InsertText) != 0) borrowed = modification;
        };
        editor.Modified += borrowHandler;
        editor.PasteText("borrowed😀\0tail");
        editor.Modified -= borrowHandler;
        Check(borrowed != null && borrowed.Length > 0, "notification metadata remains readable after dispatch");
        var rejectedLateText = false;
        try { var late = borrowed.Text; }
        catch (Exception ex) when (ex is ObjectDisposedException || ex.HResult == ObjectClosed) { rejectedLateText = true; }
        var rejectedLateBuffer = false;
        try { var late = borrowed.TextAsBuffer; }
        catch (Exception ex) when (ex is ObjectDisposedException || ex.HResult == ObjectClosed) { rejectedLateBuffer = true; }
        Check(rejectedLateText && rejectedLateBuffer, "unmaterialized borrowed payload cannot be dereferenced after its native notification");
        WinUIEditor.ModifiedHandler ownHandler = (sender, modification) =>
        {
            if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.InsertText) == 0) return;
            Equal("owned😀\0tail", modification.Text, "explicit notification text materialization preserves NUL");
            Equal("owned😀\0tail", ReadUtf8Buffer(modification.TextAsBuffer), "explicit notification byte materialization preserves NUL");
            owned = modification;
        };
        editor.Modified += ownHandler;
        editor.SelectAll();
        editor.PasteText("owned😀\0tail");
        editor.Modified -= ownHandler;
        editor.SelectAll();
        editor.PasteText("retire native storage");
        Equal("owned😀\0tail", owned.Text, "materialized notification text survives subsequent native edits");
        Equal("owned😀\0tail", ReadUtf8Buffer(owned.TextAsBuffer), "materialized notification bytes survive subsequent native edits");
        var rejectedUndoRetirement = false;
        var rejectedMidEditReader = false;
        var observedCountedPayload = false;
        const string callbackText = "callback😀\0tail";
        WinUIEditor.ModifiedHandler retireHandler = (sender, modification) =>
        {
            if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.InsertText) == 0) return;
            try { editor.EmptyUndoBuffer(); }
            catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejectedUndoRetirement = true; }
            try { using var midEdit = editor.AcquireUtf8Reader(); }
            catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejectedMidEditReader = true; }
        };
        WinUIEditor.ModifiedHandler inspectHandler = (sender, modification) =>
        {
            if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.InsertText) == 0) return;
            Equal(callbackText, modification.Text, "later native observers retain a valid counted payload");
            observedCountedPayload = true;
        };
        editor.Modified += retireHandler;
        editor.Modified += inspectHandler;
        editor.SelectAll();
        editor.PasteText(callbackText);
        editor.Modified -= retireHandler;
        editor.Modified -= inspectHandler;
        Check(rejectedUndoRetirement && rejectedMidEditReader && observedCountedPayload,
            "native modification observers cannot retire borrowed undo bytes or freeze an incomplete revision");
        editor.Undo();
        Equal("retire native storage", editor.GetText(editor.Length + 1), "callback protection preserves grouped paste undo");
        GC.KeepAlive(fixture);
    }

    private static async Task CheckNativeJournalPreparationAdmissionAsync()
    {
        foreach (var import in new[] { false, true })
        foreach (var replaceAll in new[] { false, true })
            await CheckNativeJournalPreparationCaseAsync(import, replaceAll);
        await CheckNativeJournalReadLeaseEolAsync();
        await CheckNativeJournalCodePageAdmissionAsync();
    }

    private static async Task CheckNativeJournalCodePageAdmissionAsync()
    {
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("native-journal-codepage-" + Guid.NewGuid().ToString("N"));
        var sourceView = new WinUIEditor.EditorBaseControl();
        var targetView = new WinUIEditor.EditorBaseControl();
        var source = sourceView.Editor;
        var target = targetView.Editor;
        try
        {
            source.CodePage = 65001;
            source.SetText("journal baseline");
            var initial = await folder.CreateFileAsync("source.npj");
            source.StartJournal(initial.Path, 0);
            using var checkpoint = source.AcquireJournalCheckpoint();
            await checkpoint.FlushAsync();
            target.CodePage = 0;
            target.SetText("journal baseline");
            var prepared = await folder.CreateFileAsync("prepared.npj");
            var refused = false;
            try { await target.StartJournalFromCheckpointAsync(prepared.Path, checkpoint); }
            catch (Exception error) when (error.HResult == unchecked((int)0x80070057)) { refused = true; }
            Check(refused, "Journal import rejects an ANSI document before preparation");
            target.CodePage = 65001;
            var revision = target.DocumentRevision;
            var preparation = target.StartJournalFromCheckpointAsync(prepared.Path, checkpoint);
            // Preparation always leaves this UI turn. Change the code page
            // before its owner continuation can attach the prepared writer.
            target.CodePage = 0;
            refused = false;
            try { await preparation; }
            catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { refused = true; }
            Check(refused && target.CodePage == 0 && target.DocumentRevision == revision &&
                target.GetText(target.Length) == "journal baseline",
                "Journal publication rechecks UTF-8 after asynchronous preparation without mutating the document");
            refused = false;
            try { using (target.AcquireJournalCheckpoint()) { } }
            catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { refused = true; }
            Check(refused, "Rejected code-page publication leaves no active journal");
        }
        finally
        {
            try { await source.StopJournalAsync(); }
            finally
            {
                try { await target.StopJournalAsync(); }
                finally
                {
                    GC.KeepAlive(sourceView);
                    GC.KeepAlive(targetView);
                    await folder.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
            }
        }
    }

    private static async Task CheckNativeJournalPreparationCaseAsync(bool import, bool replaceAll)
    {
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("native-journal-admission-" + Guid.NewGuid().ToString("N"));
        var view = new WinUIEditor.EditorBaseControl();
        var native = view.Editor;
        WinUIEditor.EditorJournalCheckpoint checkpoint = null;
        try
        {
            const string source = "{\"ok\":true}";
            native.CodePage = 65001;
            native.SetText(source);
            var initial = await folder.CreateFileAsync("initial.npj");
            native.StartJournal(initial.Path, 0);
            if (import)
            {
                checkpoint = native.AcquireJournalCheckpoint();
                await checkpoint.FlushAsync();
                await native.StopJournalAsync();
            }
            var file = await folder.CreateFileAsync("prepared.npj");
            var revision = native.DocumentRevision;
            var preparation = import ? native.StartJournalFromCheckpointAsync(file.Path, checkpoint) : native.RotateJournalAsync(file.Path, 0);
            Task<WinUIEditor.EditorSearchResult> replacing = null, finding = null;
            var replacement = default(WinUIEditor.EditorSearchResult);
            var result = default(WinUIEditor.EditorSearchResult);
            try
            {
                // Both preparations unconditionally leave the UI apartment.
                // Reject mutation while they are held, while preserving live
                // lexer installation and read-only regex search admission.
                replacing = native.ReplaceRegexAsync("true", false, "false", 0, false, replaceAll).AsTask();
                native.SetLexerLanguage("json", new[] { "false null true" }, Array.Empty<string>(), Array.Empty<string>());
                finding = native.FindRegexAsync("ok", true, 0, false, false, -1).AsTask();
            }
            finally
            {
                try { await preparation; }
                finally
                {
                    try { if (replacing != null) replacement = await replacing; }
                    finally { if (finding != null) result = await finding; }
                }
            }
            native.Colourise(0, -1);
            Check(replacement.Status == WinUIEditor.EditorSearchStatus.Stale && native.GetText(native.Length) == source && native.DocumentRevision == revision,
                "Held immutable journal preparation rejects mutating regex without attaching a replacement to the wrong writer: import=" + import + ", all=" + replaceAll);
            Check(native.GetLexerLanguage() == "json" && native.EndStyled == native.Length &&
                (native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) == 0 &&
                result.Status == WinUIEditor.EditorSearchStatus.Found && result.Start == 2 && result.End == 4 && native.DocumentSequence == 0,
                "Immutable journal preparation admits real lexer installation and regex search without changing content: import=" + import);
        }
        finally
        {
            try { await native.StopJournalAsync(); }
            finally
            {
                checkpoint?.Dispose();
                try { native.PrivateLexerCall(0x4e50000b, 0); }
                finally
                {
                    GC.KeepAlive(view);
                    await folder.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
            }
        }
    }

    private static async Task CheckNativeJournalReadLeaseEolAsync()
    {
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("native-journal-eol-" + Guid.NewGuid().ToString("N"));
        var view = new WinUIEditor.EditorBaseControl();
        var native = view.Editor;
        try
        {
            native.CodePage = 65001;
            native.SetText("leased journal source");
            native.EOLMode = WinUIEditor.EndOfLine.Lf;
            var rejectedFile = await folder.CreateFileAsync("rejected.npj");
            using (var reader = native.AcquireUtf8Reader())
            {
                var rejected = false;
                try { native.StartJournal(rejectedFile.Path, 0); }
                catch (Exception error) when (error.HResult == IllegalMethodCall) { rejected = true; }
                Check(rejected && native.EOLMode == WinUIEditor.EndOfLine.Lf && native.ReadOnly,
                    "Journal attachment cannot change EOL metadata under an actual read lease");
            }
            native.EOLMode = WinUIEditor.EndOfLine.Cr;
            var admittedFile = await folder.CreateFileAsync("admitted.npj");
            using (var reader = native.AcquireUtf8Reader())
            {
                native.StartJournal(admittedFile.Path, 0);
                using var checkpoint = native.AcquireJournalCheckpoint();
                Check(native.EOLMode == WinUIEditor.EndOfLine.Cr && native.ReadOnly && checkpoint.CommittedSequence == 0 &&
                    checkpoint.CommittedDocumentByteLength == (ulong)native.Length,
                    "Already-canonical journal attachment remains legal without rewriting leased EOL metadata");
                await native.StopJournalAsync();
            }
        }
        finally
        {
            try { await native.StopJournalAsync(); }
            finally
            {
                try { native.PrivateLexerCall(0x4e50000b, 0); }
                finally { GC.KeepAlive(view); await folder.DeleteAsync(StorageDeleteOption.PermanentDelete); }
            }
        }
    }

    private static async Task CheckNativeJournalContractsAsync()
    {
        await CheckNativeJournalPreparationAdmissionAsync();
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("native-journal-" + Guid.NewGuid().ToString("N"));
        var fixture = new WinUIEditor.EditorBaseControl();
        var editor = fixture.Editor;
        var restoredFixture = new WinUIEditor.EditorBaseControl();
        var restored = restoredFixture.Editor;
        const string baseline = "ab😀\0tail\r中文";
        var baselineBytes = Encoding.UTF8.GetBytes(baseline);
        WinUIEditor.EditorJournalCheckpoint first = null, latest = null, reopened = null;
        try
        {
            using (var stream = await CreateUtf8StreamAsync(baselineBytes))
            using (var input = stream.GetInputStreamAt(0))
                await editor.LoadUtf8Async(input, (ulong)baselineBytes.Length, false);
            var journal = await folder.CreateFileAsync("active.npj");
            editor.StartJournal(journal.Path, 0);
            var rejectedEolPolicy = false;
            try { editor.EOLMode = WinUIEditor.EndOfLine.CrLf; }
            catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejectedEolPolicy = true; }
            var rejectedEolConversion = false;
            try { editor.ConvertEOLs(WinUIEditor.EndOfLine.Lf); }
            catch (Exception ex) when (ex.HResult == IllegalMethodCall) { rejectedEolConversion = true; }
            Check(rejectedEolPolicy && rejectedEolConversion && editor.EOLMode == WinUIEditor.EndOfLine.Cr,
                "active journal prevents conflicting native EOL policy and conversion");
            editor.BeginUndoAction();
            editor.SetSel(1, 2);
            editor.PasteText("X\0中");
            editor.EndUndoAction();
            const string edited = "aX\0中😀\0tail\r中文";
            Equal(edited, editor.GetText(editor.Length + 1), "journal fixture has a counted grouped replacement");
            Check(editor.DocumentSequence == 1, "a grouped delete and insert commit one document sequence");
            first = editor.AcquireJournalCheckpoint();
            editor.Undo();
            Check(editor.DocumentSequence == 2, "undo advances the journal sequence independently of savepoint");
            Equal(baseline, editor.GetText(editor.Length + 1), "journal undo restores the baseline");
            editor.Redo();
            Check(editor.DocumentSequence == 3, "redo advances the journal sequence");
            var replacement = Encoding.UTF8.GetBytes("reload😀\0尾");
            using (var stream = await CreateUtf8StreamAsync(replacement))
            using (var input = stream.GetInputStreamAt(0))
                await editor.LoadUtf8Async(input, (ulong)replacement.Length, true);
            Check(editor.DocumentSequence == 4, "an atomic whole-document replacement commits one journal sequence");
            // Reload/Revert journal rotation relies on identical content also committing exactly one step.
            using (var stream = await CreateUtf8StreamAsync(replacement))
            using (var input = stream.GetInputStreamAt(0))
                await editor.LoadUtf8Async(input, (ulong)replacement.Length, true);
            Check(editor.DocumentSequence == 5, "an identical whole-document replacement still commits one journal sequence");
            latest = editor.AcquireJournalCheckpoint();
            await Task.WhenAll(first.FlushAsync().AsTask(), latest.FlushAsync().AsTask());
            await first.FlushAsync();
            Check(first.CommittedSequence == 1 && first.CommittedDocumentByteLength == (ulong)Encoding.UTF8.GetByteCount(edited),
                "checkpoint captures the exact committed revision and UTF-8 document length");
            Check(first.CommittedByteLength < latest.CommittedByteLength && first.PrefixSha256.Length == 64,
                "earlier committed prefixes remain independently hashable after later edits");
            using (var compacted = new InMemoryRandomAccessStream())
            using (var output = compacted.GetOutputStreamAt(0))
            using (var stream = await CreateUtf8StreamAsync(baselineBytes))
            using (var input = stream.GetInputStreamAt(0))
            {
                await first.WriteBaselineAsync(input, (ulong)baselineBytes.Length, output, 131072);
                var result = new byte[(int)compacted.Size];
                using (var read = compacted.GetInputStreamAt(0))
                    await read.ReadAsync(result.AsBuffer(), (uint)result.Length, InputStreamOptions.None);
                Equal(edited, Encoding.UTF8.GetString(result), "compaction reconstructs a retained prefix while the live editor has later edits");
                Equal("reload😀\0尾", editor.GetText(editor.Length + 1), "background compaction never mutates the live editor");
            }
            using (var rejectedOutput = new InMemoryRandomAccessStream())
            using (var output = rejectedOutput.GetOutputStreamAt(0))
            using (var stream = await CreateUtf8StreamAsync(baselineBytes))
            using (var input = stream.GetInputStreamAt(0))
            {
                var rejectedBudget = false;
                try { await first.WriteBaselineAsync(input, (ulong)baselineBytes.Length, output, (ulong)baselineBytes.Length); }
                catch (ArgumentException) { rejectedBudget = true; }
                Check(rejectedBudget && stream.Position == 0 && rejectedOutput.Size == 0,
                    "native compaction rejects an oversized candidate before reading or writing");
            }
            reopened = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(first.FilePath, first.BaseSequence,
                first.CommittedSequence, first.CommittedByteLength, first.PrefixSha256);
            using (var stream = await CreateUtf8StreamAsync(baselineBytes))
            using (var input = stream.GetInputStreamAt(0))
                await restored.RestoreUtf8Async(input, (ulong)baselineBytes.Length, reopened);
            Equal(edited, restored.GetText(restored.Length + 1), "recovery replays only the requested committed prefix and preserves NUL");
            var invalidPrefix = false;
            try
            {
                using var invalid = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(latest.FilePath, latest.BaseSequence,
                    latest.CommittedSequence, latest.CommittedByteLength - 1, latest.PrefixSha256);
            }
            catch (Exception) { invalidPrefix = true; }
            Check(invalidPrefix, "recovery rejects a torn committed prefix");
            Equal(edited, restored.GetText(restored.Length + 1), "prefix validation failure leaves the live document intact");
            var continuation = await folder.CreateFileAsync("continued.npj");
            await restored.StartJournalFromCheckpointAsync(continuation.Path, reopened);
            Check(restored.DocumentSequence == 1, "imported journals continue the restored sequence");
            restored.GotoPos(restored.Length);
            var appended = new string('k', 65535) + "😀\0Z";
            restored.PasteText(appended);
            using (var continued = restored.AcquireJournalCheckpoint())
            {
                await continued.FlushAsync();
                Check(continued.CommittedSequence == 2, "chunked INSERT payloads commit one native edit operation");
                using var verified = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(continued.FilePath, continued.BaseSequence,
                    continued.CommittedSequence, continued.CommittedByteLength, continued.PrefixSha256);
                using var stream = await CreateUtf8StreamAsync(baselineBytes);
                using var input = stream.GetInputStreamAt(0);
                await editor.StopJournalAsync();
                await editor.RestoreUtf8Async(input, (ulong)baselineBytes.Length, verified);
            }
            Equal(edited + appended, editor.GetText(editor.Length + 1), "imported journal retains its original prefix and split UTF-8 INSERT payload");
            using (var reader = restored.AcquireUtf8Reader())
            {
                Check(reader.Sequence == 2, "reader pins the complete native document sequence");
                var rotated = await folder.CreateFileAsync("rotated.npj");
                await restored.RotateJournalAsync(rotated.Path, reader.Sequence);
                using (var afterRotation = restored.AcquireJournalCheckpoint())
                {
                    await afterRotation.FlushAsync();
                    Check(afterRotation.BaseSequence == 2 && afterRotation.CommittedSequence == 2 && afterRotation.CommittedByteLength == 48,
                        "frozen rotation publishes a fresh journal at the saved revision");
                }
                Check(restored.ReadOnly, "rotation retains the reader's edit freeze");
            }
            Check(!restored.ReadOnly, "rotation restores writability after the final reader closes");
            restored.GotoPos(restored.Length);
            restored.PasteText("!");
            Check(restored.DocumentSequence == 3, "edits continue after save-time journal rotation");
            var nonempty = await folder.CreateFileAsync("nonempty.npj");
            await FileIO.WriteTextAsync(nonempty, "protected");
            var rejectedOverwrite = false;
            try { await restored.RotateJournalAsync(nonempty.Path, restored.DocumentSequence); }
            catch (ArgumentException) { rejectedOverwrite = true; }
            Check(rejectedOverwrite, "native journal creation rejects an existing nonempty destination");
            Equal("protected", await FileIO.ReadTextAsync(nonempty), "failed journal rotation never truncates existing bytes");
            using (var unchanged = restored.AcquireJournalCheckpoint())
                Check(unchanged.BaseSequence == 2 && unchanged.CommittedSequence == 3, "failed rotation retains the prior active writer");
            // Replay both sides of a grouped replacement across the 64 KiB
            // batch boundary. Pin the undo prefix while redo is still queued.
            var rotatedBaseline = Encoding.UTF8.GetBytes(edited + appended);
            var changed = appended + "after";
            restored.SetSel(0, restored.Length);
            restored.PasteText(changed);
            restored.Undo();
            using (var undone = restored.AcquireJournalCheckpoint())
            {
                restored.Redo();
                using var redone = restored.AcquireJournalCheckpoint();
                Check(undone.CommittedSequence == 5 && redone.CommittedSequence == 6,
                    "Grouped history commits once per operation.");
                foreach (var prefix in new[] { undone, redone })
                {
                    await prefix.FlushAsync();
                    using var verified = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(prefix.FilePath, prefix.BaseSequence,
                        prefix.CommittedSequence, prefix.CommittedByteLength, prefix.PrefixSha256);
                    using var stream = await CreateUtf8StreamAsync(rotatedBaseline);
                    using var input = stream.GetInputStreamAt(0);
                    await editor.RestoreUtf8Async(input, (ulong)rotatedBaseline.Length, verified);
                    Equal(prefix == undone ? edited + appended + "!" : changed, editor.GetText(editor.Length + 1),
                        "A retained history checkpoint restores complete UTF-8 frames across batches.");
                }
            }
            await CheckContainerJournalContractsAsync(folder);
            await CheckFaultedJournalRecoveryAsync(folder);
            await CheckHistoryJournalFailureAsync(folder);
            await CheckJournalFlushFormatAndImportAsync(folder);
        }
        finally
        {
            await editor.StopJournalAsync();
            var firstStop = restored.StopJournalAsync();
            var repeatedStop = restored.StopJournalAsync();
            await Task.WhenAll(firstStop.AsTask(), repeatedStop.AsTask());
            first?.Dispose(); latest?.Dispose(); reopened?.Dispose();
            await folder.DeleteAsync(StorageDeleteOption.PermanentDelete);
            GC.KeepAlive(fixture);
            GC.KeepAlive(restoredFixture);
        }
    }

    private static async Task CheckFaultedJournalRecoveryAsync(StorageFolder folder)
    {
        var fixture = new WinUIEditor.EditorBaseControl();
        var editor = fixture.Editor;
        try
        {
            editor.PasteText("base");
            // The sequence overflow guard is a real writer failure: the next edit latches it.
            var faulted = await folder.CreateFileAsync("faulted.npj");
            editor.StartJournal(faulted.Path, ulong.MaxValue);
            editor.GotoPos(editor.Length);
            editor.PasteText("X");
            Check(editor.JournalFaulted, "a failed journal write is observable");
            var captureFailed = false;
            try { using (editor.AcquireJournalCheckpoint()) { } }
            catch (Exception) { captureFailed = true; }
            Check(captureFailed, "a faulted journal cannot publish a recovery checkpoint");
            using (var reader = editor.AcquireUtf8Reader())
            {
                var rebased = await folder.CreateFileAsync("rebased.npj");
                await editor.RotateJournalAsync(rebased.Path, reader.Sequence);
            }
            Check(!editor.JournalFaulted, "rotating to a fresh baseline clears the journal fault");
            using (var checkpoint = editor.AcquireJournalCheckpoint()) await checkpoint.FlushAsync();
            // The retired writer's earlier failure must not fault shutdown.
            await editor.StopJournalAsync();
        }
        finally
        {
            await editor.StopJournalAsync();
            GC.KeepAlive(fixture);
        }
    }

    private static async Task CheckHistoryJournalFailureAsync(StorageFolder folder)
    {
        var fixture = new WinUIEditor.EditorBaseControl();
        var editor = fixture.Editor;
        try
        {
            // Undo restores a suffix spanning two journal frames, then removes
            // its disjoint prefix. Only the shifted source is still in bounds.
            var suffix = new string('x', 65537);
            editor.PasteText("gap" + suffix);
            editor.BeginUndoAction();
            editor.InsertText(0, "prefix");
            editor.DeleteRange(9, suffix.Length);
            editor.EndUndoAction();
            var file = await folder.CreateFileAsync("history-failure.npj");
            editor.StartJournal(file.Path, 0);
            editor.ModEventMask = WinUIEditor.ModificationFlags.EventMaskAll;
            var injected = false;
            WinUIEditor.ModifiedHandler failWriter = (sender, change) =>
            {
                if ((change.ModificationType & (int)WinUIEditor.ModificationFlags.BeforeDelete) != 0)
                    injected = sender.PrivateLexerCall(0x4e500010, 0) == 1;
            };
            editor.Modified += failWriter;
            try { editor.Undo(); }
            finally { editor.Modified -= failWriter; }
            Check(injected && editor.JournalFaulted && editor.DocumentSequence == 1,
                "A mid-batch writer failure faults recovery without splitting the undo.");
            Equal("gap" + suffix, editor.GetText(editor.Length + 1), "Undo completes after a history append fails.");
            var rejected = false;
            try { using (editor.AcquireJournalCheckpoint()) { } }
            catch (Exception) { rejected = true; }
            Check(rejected, "A partial history batch must never become a checkpoint.");
            var baseline = await folder.CreateFileAsync("history-rebased.npj");
            await editor.RotateJournalAsync(baseline.Path, editor.DocumentSequence);
            editor.Redo();
            Equal("prefixgap", editor.GetText(editor.Length + 1), "Redo survives journal recovery.");
            using var checkpoint = editor.AcquireJournalCheckpoint();
            await checkpoint.FlushAsync();
            Check(!editor.JournalFaulted && checkpoint.CommittedSequence == 2, "Redo commits once after rotation.");
        }
        finally
        {
            await editor.StopJournalAsync();
            GC.KeepAlive(fixture);
        }
    }

    private static async Task CheckJournalFlushFormatAndImportAsync(StorageFolder folder)
    {
        var fixture = new WinUIEditor.EditorBaseControl();
        var editor = fixture.Editor;
        var restoredFixture = new WinUIEditor.EditorBaseControl();
        var restored = restoredFixture.Editor;
        var baseline = Encoding.UTF8.GetBytes("base");
        const string edited = "baseX😀Y";
        try
        {
            editor.PasteText("base");
            var journal = await folder.CreateFileAsync("flush-format.npj");
            editor.StartJournal(journal.Path, 0);
            editor.GotoPos(editor.Length);
            editor.PasteText("X😀");
            ulong committedSequence, committedLength;
            using (var first = editor.AcquireJournalCheckpoint())
            {
                await first.FlushAsync();
                var firstHash = first.PrefixSha256;
                await first.FlushAsync();
                Check(first.PrefixSha256 == firstHash, "flushing an already flushed prefix returns the same verified prefix");
                editor.GotoPos(editor.Length);
                editor.PasteText("Y");
                using var second = editor.AcquireJournalCheckpoint();
                await first.FlushAsync();
                await second.FlushAsync();
                Check(second.CommittedByteLength > first.CommittedByteLength && first.PrefixSha256 == firstHash,
                    "a longer prefix beyond the flushed range is flushed on its own");
                using (var onDisk = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(second.FilePath, second.BaseSequence,
                    second.CommittedSequence, second.CommittedByteLength, second.PrefixSha256))
                    Check(onDisk.CommittedDocumentByteLength == second.CommittedDocumentByteLength,
                        "a flushed prefix validates from the file after an earlier skipped flush");
                committedSequence = second.CommittedSequence;
                committedLength = second.CommittedByteLength;
            }
            await editor.StopJournalAsync();

            var bytes = (await FileIO.ReadBufferAsync(journal)).ToArray();
            Check((ulong)bytes.Length == committedLength, "the stopped journal holds exactly the committed prefix");
            // Offsets follow the header and frame layouts documented in NativeJournal.cpp.
            var zeroed = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)) == 0;
            // Pre-D7 writers stored CRC32 values in these fields; readers now ignore whatever they hold.
            var legacy = (byte[])bytes.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(legacy.AsSpan(40), 0xFFFFFFFF);
            var lastPayload = 0;
            for (var offset = 48; offset < legacy.Length;)
            {
                var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(legacy.AsSpan(offset + 16));
                zeroed &= BinaryPrimitives.ReadUInt32LittleEndian(legacy.AsSpan(offset + 48)) == 0;
                BinaryPrimitives.WriteUInt32LittleEndian(legacy.AsSpan(offset + 48), 0xFFFFFFFF);
                if (count != 0) lastPayload = offset + 56;
                offset += 56 + count;
            }
            Check(zeroed, "journal writers store zero in the retired header and frame CRC fields");

            using (var current = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(journal.Path, 0, committedSequence,
                committedLength, Convert.ToHexStringLower(SHA256.HashData(bytes))))
            using (var stream = await CreateUtf8StreamAsync(baseline))
            using (var input = stream.GetInputStreamAt(0))
                await restored.RestoreUtf8Async(input, (ulong)baseline.Length, current);
            Equal(edited, restored.GetText(restored.Length + 1), "a journal with zero CRC fields validates and replays");

            var legacyFile = await folder.CreateFileAsync("legacy-crc.npj");
            await FileIO.WriteBytesAsync(legacyFile, legacy);
            using var checkpoint = await WinUIEditor.EditorJournalCheckpoint.OpenAsync(legacyFile.Path, 0, committedSequence,
                committedLength, Convert.ToHexStringLower(SHA256.HashData(legacy)));
            using (var stream = await CreateUtf8StreamAsync(baseline))
            using (var input = stream.GetInputStreamAt(0))
                await restored.RestoreUtf8Async(input, (ulong)baseline.Length, checkpoint);
            Equal(edited, restored.GetText(restored.Length + 1), "a legacy journal with nonzero CRC fields validates and replays");

            // Change validated bytes without breaking structure: only the prefix hash can catch it.
            legacy[lastPayload] ^= 0x01;
            await FileIO.WriteBytesAsync(legacyFile, legacy);
            var candidate = await folder.CreateFileAsync("rejected-import.npj");
            var rejectedImport = false;
            try { await restored.StartJournalFromCheckpointAsync(candidate.Path, checkpoint); }
            catch (Exception) { rejectedImport = true; }
            var adopted = true;
            try { using (restored.AcquireJournalCheckpoint()) { } }
            catch (Exception) { adopted = false; }
            Check(rejectedImport && !adopted, "journal import rejects a prefix whose bytes no longer match its hash");
            Equal(edited, restored.GetText(restored.Length + 1), "a rejected import leaves the document unchanged");
        }
        finally
        {
            await editor.StopJournalAsync();
            await restored.StopJournalAsync();
            GC.KeepAlive(fixture);
            GC.KeepAlive(restoredFixture);
        }
    }

    private static async Task CheckContainerJournalContractsAsync(StorageFolder folder)
    {
        var fixture = new WinUIEditor.EditorBaseControl();
        var editor = fixture.Editor;
        var restoredFixture = new WinUIEditor.EditorBaseControl();
        var restored = restoredFixture.Editor;
        var canceledFixture = new WinUIEditor.EditorBaseControl();
        var canceled = canceledFixture.Editor;
        var baseline = Encoding.UTF8.GetBytes("base");
        try
        {
            editor.PasteText("base");
            var journal = await folder.CreateFileAsync("container-boundary.npj");
            editor.StartJournal(journal.Path, 0);
            editor.BeginUndoAction();
            editor.AddUndoAction(101, WinUIEditor.UndoFlags.None);
            editor.GotoPos(editor.Length);
            editor.PasteText("X");
            editor.EndUndoAction();
            editor.Undo();
            Check(editor.DocumentSequence == 2, "a container action ending undo completes its text journal operation");
            using (var undo = editor.AcquireJournalCheckpoint()) await undo.FlushAsync();
            Equal("base", editor.GetText(editor.Length + 1), "container-ended undo restores the original text");
            editor.Redo();
            editor.BeginUndoAction();
            editor.GotoPos(editor.Length);
            editor.PasteText("Y");
            editor.AddUndoAction(102, WinUIEditor.UndoFlags.None);
            editor.EndUndoAction();
            editor.Undo();
            editor.Redo();
            Check(editor.DocumentSequence == 6, "a container action ending redo completes its text journal operation");
            using var checkpoint = editor.AcquireJournalCheckpoint();
            await checkpoint.FlushAsync();
            using (var stream = await CreateUtf8StreamAsync(baseline))
            using (var input = stream.GetInputStreamAt(0))
                await restored.RestoreUtf8Async(input, (ulong)baseline.Length, checkpoint);
            Equal("baseXY", restored.GetText(restored.Length + 1), "container-ended operations replay exactly into native recovery");
            using (var stream = await CreateUtf8StreamAsync(Encoding.UTF8.GetBytes("baseXY")))
            using (var input = stream.GetInputStreamAt(0))
                await canceled.LoadUtf8Async(input, 6, false);
            var candidate = await folder.CreateFileAsync("canceled-import.npj");
            var import = canceled.StartJournalFromCheckpointAsync(candidate.Path, checkpoint);
            Check(!canceled.ReadOnly, "immutable journal import preparation keeps editing enabled");
            import.Cancel();
            try { await import; }
            catch (OperationCanceledException) { }
            Check(!canceled.ReadOnly, "canceling journal preparation leaves no private edit freeze");
            using (var stream = await CreateUtf8StreamAsync(Encoding.UTF8.GetBytes("after canceled import")))
            using (var input = stream.GetInputStreamAt(0))
                await canceled.LoadUtf8Async(input, stream.Size, false);
            Equal("after canceled import", canceled.GetText(canceled.Length + 1),
                "a replacement can immediately follow canceled journal preparation");
        }
        finally
        {
            await editor.StopJournalAsync();
            await restored.StopJournalAsync();
            await canceled.StopJournalAsync();
            GC.KeepAlive(fixture);
            GC.KeepAlive(restoredFixture);
            GC.KeepAlive(canceledFixture);
        }
    }

    private static async Task CheckNativeFinalizerReleaseAsync()
    {
        WriteDiagnostic("Native lifecycle: forcing finalizer-thread release");
        var fixtures = CreateNativeFinalizerFixtures();
        WriteDiagnostic("Native lifecycle: fixtures created; starting collection");
        // Leave UI free while managed finalizers release their native objects.
        await Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); });
        await Task.Delay(100);
        Check(!fixtures[0].IsAlive && !fixtures[1].IsAlive,
            "native editor wrappers can be collected while owning UI remains active");
        WriteDiagnostic("Native lifecycle: finalizer-thread release completed");
    }

    private static async Task CheckDisposeReleasesDocumentAsync()
    {
        var closed = new TextEditorCore();
        await closed.LoadTextAsync("closed tab😀\r");
        var native = ((WinUIEditor.EditorBaseControl)((Grid)closed.Content).Children[0]).Editor;
        Check(native.Length != 0, "the disposal fixture has text");
        closed.Dispose();
        Check(native.Length == 0 && closed.GetText().Length == 0, "Dispose releases the native document");
        closed.Dispose();

        var leased = new TextEditorCore();
        await leased.LoadTextAsync("leased tab\r");
        var leasedNative = ((WinUIEditor.EditorBaseControl)((Grid)leased.Content).Children[0]).Editor;
        using (leasedNative.AcquireUtf8Reader()) leased.Dispose();
        Check(leasedNative.Length != 0, "Dispose keeps a document that a reader still leases");
    }

    private static void Equal(string expected, string actual, string test)
    {
        if (expected == actual) return;
        var offset = 0;
        while (offset < Math.Min(expected.Length, actual.Length) && expected[offset] == actual[offset]) offset++;
        Check(false, $"{test}: first difference at UTF-16 offset {offset}.\n" +
            $"  Expected ({expected.Length} chars): {EscapeText(expected, offset)}\n" +
            $"  Actual ({actual.Length} chars): {EscapeText(actual, offset)}");
    }

    private static string EscapeText(string text, int offset)
    {
        var start = Math.Max(0, offset - 16);
        var end = Math.Min(text.Length, offset + 32);
        // Keep supplementary characters intact at the excerpt edges.
        if (start > 0 && start < text.Length && char.IsSurrogatePair(text[start - 1], text[start])) start--;
        if (end > 0 && end < text.Length && char.IsSurrogatePair(text[end - 1], text[end])) end++;
        var escaped = text.Substring(start, end - start).Replace("\\", "\\\\").Replace("\0", "\\0").Replace("\r", "\\r")
            .Replace("\n", "\\n").Replace("\t", "\\t");
        return (start > 0 ? "..." : "") + '"' + escaped + '"' + (end < text.Length ? "..." : "");
    }

    private static void CheckSelectionPalette(WinUIEditor.Editor native, uint background)
    {
        foreach (var element in new[] { WinUIEditor.Element.SelectionBack, WinUIEditor.Element.SelectionAdditionalBack,
            WinUIEditor.Element.SelectionSecondaryBack, WinUIEditor.Element.SelectionInactiveBack,
            WinUIEditor.Element.SelectionInactiveAdditionalBack })
        {
            Check(unchecked((uint)native.GetElementColour(element)) == background, element + " uses accent for every selection range");
        }

        foreach (var element in new[] { WinUIEditor.Element.SelectionText, WinUIEditor.Element.SelectionAdditionalText,
            WinUIEditor.Element.SelectionSecondaryText, WinUIEditor.Element.SelectionInactiveText,
            WinUIEditor.Element.SelectionInactiveAdditionalText })
        {
            Check(unchecked((uint)native.GetElementColour(element)) == 0xffffffff, element + " uses white selected text");
        }
    }

    // EditorThemes.xaml keeps the editor colors that were previously hard-coded.
    private static void CheckEditorPalette()
    {
        var light = EditorColorPalette.ForTheme(ElementTheme.Light, highContrast: false);
        var dark = EditorColorPalette.ForTheme(ElementTheme.Dark, highContrast: false);
        Check(light[EditorColorRole.Background] == Windows.UI.Colors.Transparent &&
            dark[EditorColorRole.Background] == Windows.UI.Colors.Transparent, "editor background stays transparent");
        Check(light[EditorColorRole.Foreground] == Windows.UI.Colors.Black &&
            dark[EditorColorRole.Foreground] == Windows.UI.Colors.White, "editor foreground resources");
        Check(light[EditorColorRole.LineNumber] == Windows.UI.Color.FromArgb(255, 105, 105, 105) &&
            dark[EditorColorRole.LineNumber] == Windows.UI.Color.FromArgb(255, 150, 150, 150), "line number resources");
        Check(light[EditorColorRole.CaretLine] == Windows.UI.Color.FromArgb(24, 0, 0, 0) &&
            dark[EditorColorRole.CaretLine] == Windows.UI.Color.FromArgb(24, 255, 255, 255), "line highlight resources");
        Check(light[EditorColorRole.SelectionText] == Windows.UI.Colors.White &&
            dark[EditorColorRole.SelectionText] == Windows.UI.Colors.White, "selected text resources");
    }

    // Restyling re-wraps a wrapped document. A tab switch, a repeated theme
    // notification or an unchanged font size must keep the applied styles.
    private static void CheckFontSizeBoundaries(StringBuilder log)
    {
        // Keep extreme style values on an unloaded view, and restore them
        // synchronously before anything can lay out or render the font.
        using var core = new TextEditorCore();
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        var initialSize = core.FontSize;
        var initialZoom = core.GetFontZoomFactor();
        var initialNative = native.StyleGetSizeFractional(DefaultStyle);
        foreach (var invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            core.FontSize = invalid;
            core.SetFontZoomFactor(invalid);
            Check(core.FontSize == initialSize && core.GetFontZoomFactor() == initialZoom &&
                native.StyleGetSizeFractional(DefaultStyle) == initialNative,
                "Non-finite public font and zoom inputs preserve valid managed and native state");
        }
        foreach (var (size, expected) in new[]
        {
            (0.0, 1), (14.0, 1050), (int.MaxValue / 375 * 5.0, int.MaxValue / 375 * 375),
            (int.MaxValue / 75.0 + 1, int.MaxValue), (double.MaxValue, int.MaxValue)
        })
        {
            var actual = TextEditorCore.TestNativeFontSize(size);
            Check(actual == expected && actual > 0, "Font conversion clamps the rounded fractional size before its native int cast");
            try
            {
                native.StyleSetSizeFractional(DefaultStyle, actual);
                Check(native.StyleGetSizeFractional(DefaultStyle) == expected,
                    "The native style stores a positive fractional size at the maximum supported base-font and zoom boundary");
            }
            finally { native.StyleSetSizeFractional(DefaultStyle, initialNative); }
        }
        log.AppendLine("PASS: non-finite font/zoom inputs preserve state; extreme finite sizes clamp before the actual native fractional-size boundary.");
    }

    private static async Task CheckQueuedThemeDisposalAsync(StringBuilder log)
    {
        var fixture = new TextEditorCore();
        var view = (WinUIEditor.EditorBaseControl)((Grid)fixture.Content).Children[0];
        var native = view.Editor;
        var appearances = 0;
        fixture.AppearanceChanged += (_, _) => appearances++;
        try
        {
            fixture.TestInvalidateThemePalette();
            await fixture.TestQueueThemeUpdateAsync();
            Check(appearances == 1, "A live system theme notification still applies native colors and publishes AppearanceChanged");
            appearances = 0;
            fixture.TestInvalidateThemePalette();
            native.StyleSetFore(DefaultStyle, 0x123456);
            var handedOff = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            var background = Task.Run(async () =>
            {
                var queued = fixture.TestQueueThemeUpdateAsync();
                handedOff.TrySetResult(queued);
                await queued;
            });
            // Hold the UI thread until the production notification has queued.
            // Disposal then precedes its callback without depending on timing.
            Check(handedOff.Task.Wait(TimeSpan.FromSeconds(5)), "The background system notification queued its UI update");
            Check(!handedOff.Task.GetAwaiter().GetResult().IsCompleted,
                "The system notification is still queued behind the UI thread before disposal");
            fixture.Dispose();
            var afterDisposal = native.StyleGetFore(DefaultStyle);
            await background.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.TestForceThemeUpdate();
            Check(appearances == 0 && native.StyleGetFore(DefaultStyle) == afterDisposal,
                "A theme callback queued before disposal and a direct forced refresh leave the disposed native view untouched");
            await Task.Run(() => fixture.TestQueueThemeUpdateAsync()).WaitAsync(TimeSpan.FromSeconds(5));
            Check(appearances == 0, "A late background notification is rejected before accessing a retired view dispatcher");
        }
        finally { fixture.Dispose(); }
        log.AppendLine("PASS: live theme notifications publish appearance; queued and late notifications cannot restyle a disposed native editor.");
    }

    private static async Task CheckThemeAppliesOnlyOnChangeAsync(Panel host, TextEditorCore core, WinUIEditor.Editor native)
    {
        const int sentinel = 0x123456;
        native.StyleSetFore(LineNumberStyle, sentinel);
        var loaded = new TaskCompletionSource();
        void OnReloaded(object sender, RoutedEventArgs args) => loaded.TrySetResult();
        core.Loaded += OnReloaded;
        host.Children.Remove(core);
        await Task.Delay(50);
        host.Children.Add(core);
        await Task.WhenAny(loaded.Task, Task.Delay(2000));
        core.Loaded -= OnReloaded;
        Check(loaded.Task.IsCompleted && native.StyleGetFore(LineNumberStyle) == sentinel, "re-entering the visual tree keeps the applied styles");
        var requestedTheme = core.RequestedTheme;
        core.RequestedTheme = ThemeSettingsService.ThemeMode == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        await Task.Delay(50);
        core.RequestedTheme = requestedTheme;
        await Task.Delay(50);
        Check(native.StyleGetFore(LineNumberStyle) == sentinel, "an unchanged app theme skips ActualThemeChanged restyling");
        core.SetFontZoomFactor(core.GetFontZoomFactor());
        Check(native.StyleGetFore(LineNumberStyle) == sentinel, "an unchanged font size skips restyling");
        core.SetFontZoomFactor(core.GetFontZoomFactor() + 10);
        Check(native.StyleGetFore(LineNumberStyle) != sentinel, "a font size change restyles");
        core.SetFontZoomFactor(core.GetFontZoomFactor() - 10);
    }

    private static async Task CheckLoadedIndentationAsync(WinUIEditor.Editor editor)
    {
        var tabWidth = editor.TabWidth;
        var indent = editor.Indent;
        var useTabs = editor.UseTabs;
        var tabIndents = editor.TabIndents;
        var backspaceUnindents = editor.BackSpaceUnIndents;
        try
        {
            editor.TabWidth = 4;
            editor.UseTabs = false;
            editor.TabIndents = true;
            editor.BackSpaceUnIndents = true;
            foreach (var size in new[] { 0, 2 })
            {
                editor.Indent = size;
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes("    x"));
                using var input = stream.AsInputStream();
                await editor.LoadUtf8Async(input, (ulong)stream.Length, false);
                editor.SetSel(4, 4);
                editor.DeleteBack();
                Equal(size == 0 ? "x" : "  x", editor.GetText(editor.Length + 1),
                    "loaded documents retain actual backspace indentation with implicit and explicit indent size");
            }
        }
        finally
        {
            editor.TabWidth = tabWidth;
            editor.Indent = indent;
            editor.UseTabs = useTabs;
            editor.TabIndents = tabIndents;
            editor.BackSpaceUnIndents = backspaceUnindents;
        }
    }

    private static async Task CheckNativeEditingCommandsAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        WriteDiagnostic("Native editing: starting indentation checks");
        var previousIndent = ApplicationPreferences.EditorDefaultTabIndents;
        try
        {
            foreach (var indent in new[] { -1, 2, 4, 8 })
            {
                WriteDiagnostic("Native editing: indentation fixture " + indent);
                ApplicationPreferences.EditorDefaultTabIndents = indent;
                var prefix = indent < 0 ? "\t" : new string(' ', indent);
                core.SetText("ab");
                core.SetTextSelectionPosition(1, 1);
                core.TestIndentation(false);
                WriteDiagnostic("Native editing: inserted single Tab " + indent);
                Equal("a" + prefix + "b", core.GetText(), "single Tab inserts the configured fixed text");
                Check(native.TabWidth == 4, "Tab preference does not alter display of existing tabs");

                core.SetText("aa\rbb\rcc");
                core.SetTextSelectionPosition(6, 0);
                core.TestIndentation(false);
                Equal(prefix + "aa\r" + prefix + "bb\rcc", core.GetText(), "native indentation excludes an unselected final line");
                Check(native.CurrentPos < native.Anchor, "native indentation preserves reversed selection direction");
                core.TestIndentation(true);
                WriteDiagnostic("Native editing: dedented selected lines " + indent);
                Equal("aa\rbb\rcc", core.GetText(), "native dedentation restores selected lines");
                core.Undo();
                Equal(prefix + "aa\r" + prefix + "bb\rcc", core.GetText(), "dedentation is one undo action");
                core.Undo();
                Equal("aa\rbb\rcc", core.GetText(), "indentation is one undo action");

                core.SetText(prefix + prefix + "aa");
                core.SetTextSelectionPosition(core.GetText().Length, core.GetText().Length);
                core.TestIndentation(true);
                Equal(prefix + "aa", core.GetText(), "single Shift+Tab dedents even after the text");
                core.Undo();
                Equal(prefix + prefix + "aa", core.GetText(), "single dedentation undo");
            }
            ApplicationPreferences.EditorDefaultTabIndents = 4;
            async Task DragAsync(ulong mode, string message)
            {
                Check(native.PrivateLexerCall(0x4e50000e, mode) == 1, message);
                await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(
                    () => native.PrivateLexerCall(0x4e50000e, 200) == 1, message);
            }
            WriteDiagnostic("Native editing: same-document text moves");
            core.SetText("aa\rbb\rcc\rTAIL");
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 8;
            Check(native.Selections == 3 && core.GetSelectedText() == "a\rb\rc\r", "Three disjoint drag source ranges.");
            await DragAsync(24, "Move the rectangle to the start of the last line.");
            Equal("a\rb\rc\ra\rb\rc\rTAIL", core.GetText(), "Drop before TAIL accounts for all three deletions");
            Check(!native.SelectionIsRectangle && native.Selections == 1 && native.SelectionStart == 6 && native.SelectionEnd == 12,
                "The stream drop selects only the inserted text.");
            core.Undo();
            Equal("aa\rbb\rcc\rTAIL", core.GetText(), "One undo restores all rows of the dragged rectangle");
            core.Redo();
            Equal("a\rb\rc\ra\rb\rc\rTAIL", core.GetText(), "Redo restores the stream at the intended drop position");

            core.SetText("abc\rTAIL");
            native.SetSel(0, 2);
            var dragMask = native.ModEventMask;
            // Deletion itself collapses this range at zero. Move to a
            // distinct position so the callback actually redirects the caret.
            var dragRedirected = false;
            WinUIEditor.ModifiedHandler redirectDrag = (sender, _) =>
            {
                dragRedirected = true;
                sender.SetEmptySelection(sender.Length);
            };
            native.ModEventMask = WinUIEditor.ModificationFlags.DeleteText;
            native.Modified += redirectDrag;
            try { await DragAsync(24, "Move even if an observer redirects the selection."); }
            finally
            {
                native.Modified -= redirectDrag;
                native.ModEventMask = dragMask;
            }
            Equal("c\rabTAIL", core.GetText(), "A redirected move must not strand the removed bytes");
            Check(dragRedirected && native.CurrentPos == native.Length && native.SelectionEmpty,
                $"The observer keeps its caret after a move. Redirected={dragRedirected}, position={native.CurrentPos}/{native.Length}.");
            core.Undo();
            Equal("abc\rTAIL", core.GetText(), "A redirected move is one undo unit");

            // Two carets share one padding insertion. Its byte offsets must
            // stay aligned even if a filter rewrites a pair of ordinary spaces.
            core.SetText("abc");
            native.SetSelectionSerialized("3v1,3v2");
            var payloadChecks = 0;
            WinUIEditor.ModifiedHandler filterPadding = (sender, modification) =>
            {
                if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.InsertCheck) == 0) return;
                if (modification.Text == "  ") sender.ChangeInsertion(4, "\u00a0\u00a0");
                if (modification.Text == "X") payloadChecks++;
            };
            native.ModEventMask = dragMask | WinUIEditor.ModificationFlags.InsertCheck;
            native.Modified += filterPadding;
            try { native.PasteText("X"); }
            finally
            {
                native.Modified -= filterPadding;
                native.ModEventMask = dragMask;
            }
            var paddingBytes = string.Join(" ", Enumerable.Range(3, (int)native.Length - 3)
                .Select(i => (native.GetCharAt(i) & 0xff).ToString("X2")));
            Check(paddingBytes == "20 58 20 58" && payloadChecks == 2,
                $"Virtual padding preserves UTF-8 boundaries. Bytes={paddingBytes}, payload checks={payloadChecks}");
            core.Undo();
            Equal("abc", core.GetText(), "Undo filtered virtual paste and both columns of padding");

            core.SetText("xyz");
            var oldVirtualSpace = native.VirtualSpaceOptions;
            var rejectedDrops = 0;
            WinUIEditor.ModifiedHandler rejectDrop = (sender, modification) =>
            {
                if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.InsertCheck) == 0 ||
                    modification.Text != "b") return;
                rejectedDrops++;
                sender.ChangeInsertion(0, string.Empty);
            };
            try
            {
                native.VirtualSpaceOptions = WinUIEditor.VirtualSpace.UserAccessible;
                native.ModEventMask = dragMask | WinUIEditor.ModificationFlags.InsertCheck;
                native.Modified += rejectDrop;
                try { await DragAsync(30, "Rejected external drop cannot return a Move receipt"); }
                finally { native.Modified -= rejectDrop; }
                Check(rejectedDrops == 1 && core.GetText() == "xyz", "A rejected external drop leaves no virtual padding");
                await DragAsync(31, "Accept an external move into virtual space");
                Equal("xyz  b", core.GetText(), "Pad only the accepted drop");
                Equal("b", core.GetSelectedText(), "Only the dropped text is selected");
                core.Undo();
                Equal("xyz", core.GetText(), "Undo drops the padding with the payload");

                var sharedView = new WinUIEditor.EditorBaseControl();
                var shared = sharedView.Editor;
                WinUIEditor.ModifiedHandler rewriteDrop = (sender, modification) =>
                {
                    if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.InsertCheck) != 0 &&
                        modification.Text == "b") sender.ChangeInsertion(3, "中");
                };
                try
                {
                    shared.DocPointer = native.DocPointer;
                    shared.SetSelectionSerialized("3v1,3v3");
                    native.Modified += rewriteDrop;
                    try { await DragAsync(31, "A filtered external drop preserves peer UTF-8 positions"); }
                    finally { native.Modified -= rewriteDrop; }
                    Equal("xyz  中", core.GetText(), "A virtual drop inserts padding before accepted text");
                    Check(shared.GetSelectionNCaret(0) == 4 && shared.GetSelectionNCaret(1) == 8,
                        "Peer carets must land inside the padding or after the complete UTF-8 scalar");
                    shared.MainSelection = 0;
                    shared.ReplaceSel("X");
                    Equal("xyz X 中", core.GetText(), "A peer edit cannot split the dropped scalar");
                }
                finally
                {
                    shared.DocPointer = 0;
                    shared.PrivateLexerCall(0x4e50000b, 0);
                    GC.KeepAlive(sharedView);
                }
            }
            finally
            {
                native.ModEventMask = dragMask;
                native.VirtualSpaceOptions = oldVirtualSpace;
            }

            // A local move relocates bytes already accepted by the document.
            // A copy still inserts new content and must run InsertCheck.
            foreach (var copy in new[] { false, true })
            {
                core.SetText("abc\rTAIL");
                native.SetSel(1, 2);
                var checks = 0;
                WinUIEditor.ModifiedHandler checkDrag = (sender, modification) =>
                {
                    if ((modification.ModificationType & (int)WinUIEditor.ModificationFlags.InsertCheck) == 0) return;
                    checks++;
                    if (copy) sender.ChangeInsertion(1, "X");
                    else sender.ChangeInsertion(0, string.Empty);
                };
                native.ModEventMask = dragMask | WinUIEditor.ModificationFlags.InsertCheck;
                native.Modified += checkDrag;
                try { await DragAsync(copy ? 25UL : 24UL, "Drop with an insertion filter."); }
                finally
                {
                    native.Modified -= checkDrag;
                    native.ModEventMask = dragMask;
                }
                Equal(copy ? "abc\rXTAIL" : "ac\rbTAIL", core.GetText(), $"Respect insertion filters for copies only, copy={copy}");
                Check(checks == (copy ? 1 : 0), "Only drag copies request new text");
                core.Undo();
                Equal("abc\rTAIL", core.GetText(), "Undo the filtered drop as one edit");
            }

            core.SetText("A\0Ω😀tail\rEND");
            native.SetSel(0, 8);
            Equal("A Ω😀", core.GetSelectedText(), "The public clipboard text remains safe for NUL-terminated readers");
            await DragAsync(24, "Move a counted Unicode selection inside the document.");
            Equal("tail\rA\0Ω😀END", core.GetText(), "An internal move preserves embedded NUL and multibyte scalars");
            core.Undo();
            Equal("A\0Ω😀tail\rEND", core.GetText(), "One undo restores the original bytes after a Unicode move");

            native.SetSel(0, 8);
            await DragAsync(25, "Ctrl+drag copies the counted text.");
            Equal("A\0Ω😀tail\rA\0Ω😀END", core.GetText(), "A local copy keeps both NULs");
            core.Undo();
            native.SetSel(0, 8);
            var beforeReceipt = native.DocumentRevision;
            await DragAsync(26, "A public Move receipt cannot delete a lossy source.");
            Equal("A\0Ω😀tail\rEND", core.GetText(), "External NUL move retains the original bytes");
            Check(native.DocumentRevision == beforeReceipt && native.SelectionStart == 0 && native.SelectionEnd == 8,
                "A lossy receipt leaves the revision and selection untouched.");
            native.SetSel(2, 8);
            await DragAsync(26, "A lossless outgoing Move still removes its source.");
            Equal("A\0tail\rEND", core.GetText(), "Only the actual lossless selection is deleted");
            core.Undo();
            Equal("A\0Ω😀tail\rEND", core.GetText(), "Undo the outgoing move");

            core.SetText("aaaX\r1234\rbbbY");
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 3;
            native.RectangularSelectionCaret = 14;
            Equal("X\r4\rY\r", core.GetSelectedText(), "Start with three separate deletion ranges");
            await DragAsync(27, "Changing only the middle range invalidates both internal and external moves.");
            Equal("X\r3\rY\r", core.GetSelectedText(), "The same rectangle corners now enclose a different middle island");
            Equal("aaaX\r1234\rbbbY", core.GetText(), "Neither stale move can delete the new selection");

            foreach (var middle in new[] { "", "z" })
            {
                var original = $"aaaX\r{middle}\rbbbY";
                core.SetText(original);
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = 3;
                native.RectangularSelectionCaret = native.Length;
                Check(native.Selections == 3 && native.GetSelectionNStart(1) == native.GetSelectionNEnd(1),
                    "The short middle row contributes no bytes.");
                await DragAsync(28, "Drop at the unselected middle row's end.");
                Equal($"aaa\r{middle}X\r\rY\r\rbbb", core.GetText(), "Only earlier source bytes shift the destination");
                core.Undo();
                Equal(original, core.GetText(), "One undo restores the rectangle across a short row");
            }
            core.SetText("abcd\refgh");
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 8;
            await DragAsync(29, "A real selected span still blocks a drop into itself.");
            Equal("abcd\refgh", core.GetText(), "No insertion inside a selected span");

            // The same Ctrl+drop at the start of the last row must work
            // whether that row contains the active caret or the anchor.
            foreach (var reverse in new[] { false, true })
            {
                const string original = "abcd\refgh";
                core.SetText(original);
                native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                native.RectangularSelectionAnchor = reverse ? 7 : 0;
                native.RectangularSelectionCaret = reverse ? 0 : 7;
                Check(native.Selections == 2 && native.GetSelectionNStart(native.MainSelection) == (reverse ? 0 : 5),
                    "Reversing the rectangle switches the main row.");
                Equal("ab\ref\r", core.GetSelectedText(), "Both directions capture the same two source ranges");
                await DragAsync(25, "Ctrl+drop on a rectangle edge copies even on a non-main row.");
                Equal("abcd\rab\ref\refgh", core.GetText(), "Copy preserves both rows and inserts at the drop boundary");
                Check(!native.SelectionIsRectangle && native.Selections == 1 && native.SelectionStart == 5 && native.SelectionEnd == 11,
                    "Only the inserted stream is selected after copying.");
                core.Undo();
                Equal(original, core.GetText(), "One undo removes only the copied rectangle");
            }

            WriteDiagnostic("Native editing: rectangle Tab fixture");
            core.SetText("aa\rbb\rcc");
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 8;
            Check(native.Selections == 3, "three-row Tab fixture");
            core.TestIndentation(false);
            Equal("a   \rb   \rc   ", core.GetText(), "native Tab edits each rectangular range independently");
            core.Undo();
            Equal("aa\rbb\rcc", core.GetText(), "rectangular Tab is one undo action");
            native.SelectionMode = WinUIEditor.SelectionMode.Stream;

            WriteDiagnostic("Native editing: rectangle selection/deletion fixture");
            core.SetText(" \t\r  中😀word\r\t ");
            native.SetSel(native.Length, 0);
            core.SmartlyTrimTextSelection();
            Equal("  中😀word", core.GetSelectedText(), "smart copy trims by UTF-8 boundaries and preserves first-line indentation");
            core.SetText("aa\rbb\rcc");
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 8;
            core.GetLineColumnSelection(out _, out _, out _, out _, out var rectangleSelected, out _);
            Check(rectangleSelected == 3, "rectangular selected count includes only the selected glyphs");
            core.SmartlyTrimTextSelection();
            Check(native.SelectionIsRectangle && native.Selections == 3,
                "smart copy preserves rectangular selection ranges");
            native.RectangularSelectionCaret = 7;
            core.GetLineColumnSelection(out _, out _, out _, out _, out rectangleSelected, out _);
            Check(!core.HasSelection && rectangleSelected == 0,
                "zero-width rectangle has no selected characters");
            native.RectangularSelectionCaret = 8;
            core.DeleteSelection();
            Equal("a\rb\rc", core.GetText(), "rectangular deletion preserves unselected text between rows");
            core.Undo();
            Equal("aa\rbb\rcc", core.GetText(), "rectangular deletion is one undo action");

            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 8;
            core.TypeText("😀\0尾");
            WriteDiagnostic("Native editing: pasted rectangle Unicode/NUL text");
            Equal("a😀\0尾\rb😀\0尾\rc😀\0尾", core.GetText(), "counted native paste replaces every rectangular range");
            core.Undo();
            Equal("aa\rbb\rcc", core.GetText(), "rectangular Unicode and NUL paste is one undo action");

            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = 1;
            native.RectangularSelectionCaret = 8;
            core.TypeText("x\r\ny");
            WriteDiagnostic("Native editing: pasted rectangle multiline text");
            Equal("ax\ry\rbx\ry\rcx\ry", core.GetText(), "rectangular paste normalizes line endings in each range");
            core.Undo();
            Equal("aa\rbb\rcc", core.GetText(), "rectangular multiline paste is one undo action");
            native.SelectionMode = WinUIEditor.SelectionMode.Stream;

            var previousMultipleSelection = native.MultipleSelection;
            native.MultipleSelection = true;
            core.SetText("aaa bbb ccc");
            native.SetSelection(2, 1);
            native.AddSelection(10, 9);
            core.TypeText("X\0");
            Equal("aX\0a bbb cX\0c", core.GetText(), "native paste keeps disjoint selection ranges separate");
            core.Undo();
            Equal("aaa bbb ccc", core.GetText(), "multiple-range paste is one undo action");
            native.MultipleSelection = previousMultipleSelection;

            core.SetText("中文\r😀\rtail\runselected");
            core.SetTextSelectionPosition(0, 10);
            core.TestJoinLines();
            Equal("中文 😀 tail\runselected", core.GetText(), "native line join keeps Unicode and unselected lines");
            Equal("中文 😀 tail", core.GetSelectedText(), "line join selects the resulting native target");
            core.Undo();
            Equal("中文\r😀\rtail\runselected", core.GetText(), "line join is one undo action");
            core.SetText("one \rtwo\rthree");
            core.SelectAll();
            core.TestJoinLines();
            Equal("one two three", core.GetText(), "native join reuses an existing separating space");
            core.SetText("one\rtwo\rthree");
            core.SetTextSelectionPosition(0, 4);
            core.TestJoinLines();
            Equal("one\rtwo\rthree", core.GetText(), "join excludes an unselected final line");

            foreach (var (source, expected) in new[]
            {
                ("a\r\rb", "a b"),
                ("a \r\rb", "a b"),
                ("\r\rabc", " abc"),
                ("one\r  two \rthree", "one   two three"),
                ("a\r東\0京\r🌿\rאב", "a 東\0京 🌿 אב"),
            })
            {
                core.SetText(source);
                native.SetSel(native.Length, 0);
                core.TestJoinLines();
                Equal(expected, core.GetText(), "reverse join preserves separators and embedded NUL");
                Check(native.SelectionStart == 0 && native.SelectionEnd == Encoding.UTF8.GetByteCount(expected),
                    "joined range is measured in UTF-8 bytes");
                core.Undo();
                Equal(source, core.GetText(), "join restores every original break in one undo");
                core.Redo();
                Equal(expected, core.GetText(), "redo joins the same lines");
            }
            core.SetText("A \r\rBB\rCC");
            native.EmptyUndoBuffer();
            native.SetSel(0, native.Length);
            core.TestJoinLines();
            Equal("A BB CC", core.GetText(), "A run of empty rows must reuse the existing space");
            core.Undo();
            Check(core.GetText() == "A \r\rBB\rCC" && native.CurrentPos == 4,
                "Undo must stop after adjacent removed separators without crossing the next nonempty line");

            var emptyPrefix = "A " + new string('\r', 16385);
            var acrossBatches = emptyPrefix +
                string.Concat(System.Linq.Enumerable.Repeat(new string('x', 50000) + "\r", 5)) + "AAA";
            core.SetText(acrossBatches);
            native.EmptyUndoBuffer();
            native.SetSel(0, native.Length);
            core.TestJoinLines();
            core.Undo();
            Check(core.GetText() == acrossBatches && native.CurrentPos == emptyPrefix.Length,
                "Undo stops after the empty rows even when the first batch ends inside that run");

            var untouched = new string('z', 128 * 1024);
            core.SetText("A\r" + untouched + "\rB");
            native.EmptyUndoBuffer();
            native.SetSel(0, native.Length);
            core.TestJoinLines();
            Check(native.UndoActions == 4 && core.GetText() == "A " + untouched + " B",
                "Sparse joins must edit only the two separators without recording the whole middle row.");
            core.Undo();
            Check(core.GetText() == "A\r" + untouched + "\rB", "Sparse join must still undo in one step.");

            var sparseRows = string.Join("\r", System.Linq.Enumerable.Repeat(untouched, 64));
            core.SetText("A\r" + sparseRows + "\rB");
            native.EmptyUndoBuffer();
            native.SetSel(0, native.Length);
            core.TestJoinLines();
            Check(native.UndoActions == 130 && core.GetText() == "A " + sparseRows.Replace('\r', ' ') + " B",
                "Sparse joins beyond 64 breaks must not duplicate long rows into undo history.");
            core.Undo();
            Check(core.GetText() == "A\r" + sparseRows + "\rB", "A large sparse join must undo in one step.");

            // An unread save snapshot retains only deleted bytes, with a
            // 16 MiB limit. Exercise both that limit and >4096 snapshot ranges.
            const int wideRows = 2400;
            var nearLimit = string.Join("\r", Enumerable.Repeat(new string('q', 8 * 1024), wideRows));
            core.SetText(nearLimit);
            native.EmptyUndoBuffer();
            native.SetSel(0, native.Length);
            using (var pendingSave = core.AcquireSaveReader())
            {
                core.TestJoinLines();
                Check(native.UndoActions == (wideRows - 1) * 2 && core.GetText() == nearLimit.Replace('\r', ' '),
                    "Join below-threshold wide rows by editing only separators");
                var offset = 0;
                while (offset < nearLimit.Length)
                {
                    var chunk = (await pendingSave.ReadAsync(offset, 256 * 1024)).ToArray();
                    Check(chunk.Length != 0 && Encoding.UTF8.GetString(chunk).AsSpan().SequenceEqual(
                        nearLimit.AsSpan(offset, chunk.Length)), "A concurrent save reads the entire pre-join revision");
                    offset += chunk.Length;
                }
            }
            core.Undo();
            Check(core.GetText() == nearLimit, "Restore wide rows and their original breaks in one undo");

            // Exercise multiple shared batches beyond the 16 MiB copy budget.
            // Each reader must survive a partial read and the history's release.
            var compactRows = string.Join("\r", Enumerable.Range(0, 30000)
                .Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture).PadRight(599, 'm')));
            var compactText = compactRows.Replace('\r', ' ');
            async Task CheckJoinSnapshotAsync(string expected, Action change)
            {
                using var reader = core.AcquireSaveReader();
                var offset = 0;
                while (offset < expected.Length)
                {
                    var bytes = (await reader.ReadAsync(offset, 193 * 1024)).ToArray();
                    Check(bytes.Length > 0 && Encoding.UTF8.GetString(bytes).AsSpan().SequenceEqual(
                        expected.AsSpan(offset, bytes.Length)), "A partial save preserves the exact pre-edit revision");
                    if (offset == 0) change();
                    offset += bytes.Length;
                }
            }
            // Leave only 8 KiB for a join smaller than 64 KiB. The three
            // separators fit, but a copy of the unchanged 40 KB row would not.
            const int spent = 16 * 1024 * 1024 - 8192;
            var smallRows = "A\rB\r" + new string('c', 40000) + "\rZ";
            var beforeSmall = new string('p', spent) + smallRows;
            core.SetText(beforeSmall);
            native.EmptyUndoBuffer();
            using (var pendingSave = core.AcquireSaveReader())
            {
                native.DeleteRange(0, spent);
                native.SetSel(0, native.Length);
                core.TestJoinLines();
                var offset = 0;
                while (offset < beforeSmall.Length)
                {
                    var chunk = (await pendingSave.ReadAsync(offset, 256 * 1024)).ToArray();
                    Check(chunk.Length > 0 && Encoding.UTF8.GetString(chunk).AsSpan().SequenceEqual(
                        beforeSmall.AsSpan(offset, chunk.Length)), "A small join preserves the unread snapshot");
                    offset += chunk.Length;
                }
            }
            Check(core.GetText() == smallRows.Replace('\r', ' '), "Join three separators with a pending save");
            core.Undo();
            Check(core.GetText() == smallRows, "Undo the small join without restoring the earlier deletion");

            // Dense short rows used to copy all the unchanged characters into
            // the save reader. Only 8 KiB remain for this 12 KiB batch.
            var shortRows = string.Concat(Enumerable.Repeat("abcdefghijk\r", 1024)) + "Z";
            var joinedShort = shortRows.Replace('\r', ' ');
            var denseOriginal = new string('p', spent) + shortRows;
            core.SetText(denseOriginal);
            native.EmptyUndoBuffer();
            using (var pendingSave = core.AcquireSaveReader())
            {
                native.DeleteRange(0, spent);
                native.SetSel(0, native.Length);
                core.TestJoinLines();
                Check(native.UndoActions < 10 && core.GetText() == joinedShort,
                    "Dense rows stay batched during a save");
                core.Undo();
                Check(core.GetText() == shortRows, "Undo a dense join while saving");
                core.Redo();
                Check(core.GetText() == joinedShort, "Redo a dense join while saving");
                native.EmptyUndoBuffer();
                var offset = 0;
                while (offset < denseOriginal.Length)
                {
                    var chunk = (await pendingSave.ReadAsync(offset, 256 * 1024)).ToArray();
                    Check(chunk.Length > 0 && Encoding.UTF8.GetString(chunk).AsSpan().SequenceEqual(
                        denseOriginal.AsSpan(offset, chunk.Length)), "The dense snapshot outlives the undo history");
                    offset += chunk.Length;
                }
            }
            // Leave the joined bytes unread when undo deletes them. Ensure
            // the snapshot still owns the replacement after history release.
            var padding = new string('p', 256 * 1024) + "\r";
            core.SetText(padding + shortRows);
            native.EmptyUndoBuffer();
            native.SetSel(padding.Length, native.Length);
            core.TestJoinLines();
            await CheckJoinSnapshotAsync(padding + joinedShort, () => { core.Undo(); native.EmptyUndoBuffer(); });
            Check(core.GetText() == padding + shortRows, "Restore dense rows during a partial save");

            // Deleting 9 MiB has already spent most of the snapshot's 16 MiB
            // copy budget. A medium dense join must share the retained rows.
            var mediumRows = string.Join("\r", Enumerable.Repeat(new string('a', 3999), 1900));
            const int deleted = 9 * 1024 * 1024;
            var prior = new string('b', deleted) + mediumRows;
            core.SetText(prior);
            native.EmptyUndoBuffer();
            await CheckJoinSnapshotAsync(prior, () =>
            {
                native.DeleteRange(0, deleted);
                native.SetSel(0, native.Length);
                core.TestJoinLines();
            });
            Check(core.GetText() == mediumRows.Replace('\r', ' '), "Join the medium batch during an outstanding save");
            core.Undo();
            Check(core.GetText() == mediumRows && native.CurrentPos == 4000,
                "Undo must return to the first restored line break, independent of join batch size");
            core.Redo();
            Check(core.GetText() == mediumRows.Replace('\r', ' '), "Redo the medium batch");
            core.SetText(compactRows);
            native.EmptyUndoBuffer();
            native.SetSel(0, native.Length);
            await CheckJoinSnapshotAsync(compactRows, core.TestJoinLines);
            Check(native.UndoActions is > 2 and < 20 && core.GetText() == compactText,
                "Large joins must keep bounded batches and exact text");
            await CheckJoinSnapshotAsync(compactText, core.Undo);
            Check(core.GetText() == compactRows, "Restore every dense row with one undo");
            await CheckJoinSnapshotAsync(compactRows, () => { core.Redo(); native.EmptyUndoBuffer(); });
            Check(core.GetText() == compactText, "Redo does not depend on the save cursor");
            core.SetText(compactRows);
            native.SetSel(0, native.Length);
            core.TestJoinLines();
            await CheckJoinSnapshotAsync(compactText, () => { core.Undo(); native.InsertText(0, "!"); });
            Check(!native.CanRedo() && core.GetText() == "!" + compactRows, "A new branch retires the joined redo tail");

            var denseTail = string.Concat(System.Linq.Enumerable.Repeat("b\r", 128));
            var uneven = "A\r" + untouched + "\r" + denseTail + "Z";
            core.SetText(uneven);
            native.EmptyUndoBuffer();
            native.SetSel(0, native.Length);
            core.TestJoinLines();
            Check(native.UndoActions == 4 && core.GetText() == uneven.Replace('\r', ' '),
                "Batch the short separators on each side of a long row without copying the row itself.");
            core.Undo();
            Check(uneven == core.GetText(), "Undo joined runs on both sides of an untouched row");

            native.SetText("prefix\r\nAA\r\nB \r\nC\r\ntail");
            native.SetSel(8, 19);
            core.TestJoinLines();
            Equal("prefix\r\nAA B C\r\ntail", core.GetText(), "join leaves surrounding CRLF intact");
            Equal("AA B C", core.GetSelectedText(), "join selection excludes the untouched suffix");

        }
        finally { ApplicationPreferences.EditorDefaultTabIndents = previousIndent; }
    }

    private static async Task CheckReplacementTransferLimitAsync(TextEditorCore core)
    {
        // A gap of 24 bytes keeps the first batch sparse. Four adjacent
        // substitutions would add eight actions inline, but only six compacted.
        const int matches = 499_997;
        var text = new StringBuilder(matches * 25 + 4);
        for (var i = 0; i < matches; i++)
            text.Append('x').Append(' ', 23).Append(i % 128 == 127 ? '\r' : ' ');
        core.SetText(text.Append("yyyy").ToString());
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        native.EmptyUndoBuffer();
        Check((await core.ReplaceAllAsync(new SearchContext("x", matchCase: true), "z")).MatchCount == matches &&
            native.UndoCurrent == 999_994, "The first batch must leave six transfer actions available.");
        Check((await core.ReplaceAllAsync(new SearchContext("y", matchCase: true), "w")).MatchCount == 4 &&
            native.UndoActions == 1_000_000, "A small batch must also respect the remaining transfer budget.");
        using (var reader = native.AcquireStateReader())
            Check(reader.Length > 0, "The compacted history must still be exportable.");
        core.Undo();
        Check(native.UndoCurrent == 999_994 && native.GetLine(native.LineCount - 1).EndsWith("yyyy", StringComparison.Ordinal),
            "Compact undo must leave the sparse prefix intact.");
        core.Redo();
        Check(native.GetLine(native.LineCount - 1).EndsWith("wwww", StringComparison.Ordinal), "Compact redo must restore the suffix.");
    }

    private static async Task CheckCompactHistoryJournalAsync(TextEditorCore core)
    {
        // Both directions cross a large untouched gap. The left-hand edits shift
        // the still pending right-hand bytes when undo runs in reverse order.
        const int hits = 40_000;
        var cluster = string.Concat(System.Linq.Enumerable.Repeat("x" + new string(' ', 23) + "\r", hits / 2));
        var original = cluster + new string('g', 256 * 1024) + cluster;
        var expected = original.Replace("x", "猫");
        core.SetText(original);
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        native.EmptyUndoBuffer();
        var file = await ApplicationData.Current.LocalFolder.CreateFileAsync("history-" + Guid.NewGuid().ToString("N") + ".npj");
        try
        {
            native.StartJournal(file.Path, 0);
            var result = await core.ReplaceAllAsync(new SearchContext("x", matchCase: true), "猫");
            Check(result.MatchCount == hits && native.UndoActions == hits * 2, "Retain the individual history actions.");
            using var changed = native.AcquireJournalCheckpoint();
            core.Undo();
            using var undone = native.AcquireJournalCheckpoint();
            core.Redo();
            using var redone = native.AcquireJournalCheckpoint();
            Check(undone.CommittedSequence == 2 && redone.CommittedSequence == 3 &&
                undone.CommittedByteLength - changed.CommittedByteLength < hits * 26 &&
                redone.CommittedByteLength - undone.CommittedByteLength < hits * 28,
                "Undo and redo must coalesce nearby journal records without copying the distant gap.");
            var recovered = new WinUIEditor.EditorBaseControl();
            var baseline = Encoding.UTF8.GetBytes(original);
            foreach (var prefix in new[] { undone, redone })
            {
                await prefix.FlushAsync();
                using var stream = await CreateUtf8StreamAsync(baseline);
                using var input = stream.GetInputStreamAt(0);
                await recovered.Editor.RestoreUtf8Async(input, (ulong)baseline.Length, prefix);
                Equal(prefix == undone ? original : expected, recovered.Editor.GetText(recovered.Editor.Length + 1),
                    "Retained compact history prefixes replay exact UTF-8 bytes in both directions.");
            }
            GC.KeepAlive(recovered);
        }
        finally
        {
            await native.StopJournalAsync();
            await file.DeleteAsync();
        }
    }

    private static async Task CheckBatchedReplacementJournalAsync(TextEditorCore core)
    {
        // Distant edits keep separate Delete/Insert frames spanning multiple writes.
        const int hits = 640;
        var original = string.Concat(System.Linq.Enumerable.Repeat("cat" + new string('x', 125) + "\r", hits));
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        core.SetText(original);
        var file = await ApplicationData.Current.LocalFolder.CreateFileAsync("batch-" + Guid.NewGuid().ToString("N") + ".npj");
        try
        {
            native.StartJournal(file.Path, 0);
            using var before = native.AcquireJournalCheckpoint();
            var result = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "猫");
            using var after = native.AcquireJournalCheckpoint();
            core.Undo();
            using var undone = native.AcquireJournalCheckpoint();
            await undone.FlushAsync();
            await after.FlushAsync();
            await before.FlushAsync();
            Check(result.MatchCount == hits && before.CommittedByteLength == 48 && after.CommittedSequence == 1 &&
                after.CommittedByteLength == 48 + 2 * 56 + hits * (2 * 56 + 3) && undone.CommittedSequence == 2,
                "Batching preserves one journal transaction and every frame, including the final short write.");
            Equal(original, core.GetText(), "Batched replacement undoes in one step.");
            var baseline = Encoding.UTF8.GetBytes(original);
            var recovered = new WinUIEditor.EditorBaseControl();
            using (var stream = await CreateUtf8StreamAsync(baseline))
            using (var input = stream.GetInputStreamAt(0))
                await recovered.Editor.RestoreUtf8Async(input, (ulong)baseline.Length, after);
            Equal(original.Replace("cat", "猫"), recovered.Editor.GetText(recovered.Editor.Length + 1),
                "The hashed replacement prefix replays across batch boundaries without the later undo.");
            using (var stream = await CreateUtf8StreamAsync(baseline))
            using (var input = stream.GetInputStreamAt(0))
                await recovered.Editor.RestoreUtf8Async(input, (ulong)baseline.Length, undone);
            Equal(original, recovered.Editor.GetText(recovered.Editor.Length + 1),
                "The retained undo prefix replays all 640 delete/insert pairs across journal batches.");
            GC.KeepAlive(recovered);
        }
        finally
        {
            await native.StopJournalAsync();
            await file.DeleteAsync();
        }
    }

    private static async Task AbortReplacementAsync(TextEditorCore core, WinUIEditor.Editor observer,
        string match, string replacement)
    {
        // Fail only after the actual delete notification has moved the endpoints.
        var undoIndex = observer.UndoCurrent;
        Check(observer.PrivateLexerCall(0x4e50000e, 21) == 1, "Arm replacement rollback.");
        try
        {
            var failed = await core.ReplaceAllAsync(new SearchContext(match), replacement);
            Check(failed.Status == WinUIEditor.EditorSearchStatus.Failed && !observer.ReadOnly &&
                observer.UndoCurrent == undoIndex, "A failing observer must roll back the history cursor.");
        }
        finally
        {
            Check(observer.PrivateLexerCall(0x4e50000e, 22) == 1, "The delete observer consumed the fault.");
        }
    }

    private static async Task CheckLiteralSearchSlicesAsync(TextEditorCore core)
    {
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        // Exercise the native miss filter on the host architecture, including
        // unaligned gaps and candidates straddling a 32 KiB slice boundary.
        foreach (var offset in new[] { -65, -9, -1, 0, 1, 63, 64 })
        foreach (var (source, key, hit) in new[] {
            ("CaT", "cat", true), ("ßA", "ssa", true), ("K", "k", true),
            ("[a]", "[A]", true), ("{a}", "[A]", false), ("\ta!", "\tA!", true) })
        {
            var at = 32768 + offset;
            // Each source above occupies exactly three UTF-8 bytes.
            core.SetText(new string('x', at) + source + new string('x', 65536 - at - 3));
            native.InsertText(16385, "!");
            native.DeleteRange(16385, 1);
            foreach (var reverse in new[] { false, true })
            {
                using var scan = native.CreateLiteralSearch(key, false, false, reverse);
                var cursor = reverse ? native.Length : 0;
                var boundary = reverse ? 0 : native.Length;
                WinUIEditor.EditorSearchResult found;
                do
                {
                    found = scan.Next(cursor, true);
                    if (found.Status != WinUIEditor.EditorSearchStatus.NotFound) break;
                    Check(reverse ? found.Start >= 0 && found.Start < cursor : found.Start > cursor && found.Start <= boundary,
                        "Each folded slice advances toward the document boundary.");
                    cursor = found.Start;
                } while (cursor != boundary);
                Check(hit ? found.Status == WinUIEditor.EditorSearchStatus.Found &&
                    found.Start == at && found.End == at + 3 : found.Status == WinUIEditor.EditorSearchStatus.NotFound,
                    $"Folded search at {at}, reverse={reverse}, key={key} preserves byte ranges and punctuation.");
            }
        }

        var query = new SearchContext("abcd", matchCase: true);
        foreach (var previous in new[] { false, true })
        {
            var text = new string('x', 32766) + "abcd" + new string('z', 32766);
            core.SetText(text);
            var origin = previous ? text.Length : 0;
            core.SetTextSelectionPosition(origin, origin);
            var match = await core.FindAsync(query, previous, true);
            Check(match.Status == WinUIEditor.EditorSearchStatus.Found && match.Start == 32766 && match.End == 32770,
                "A literal match may straddle either direction's candidate boundary.");
            core.SetTextSelectionPosition(32768, 32768);
            Check((await core.FindAsync(query, previous, true)).Status == WinUIEditor.EditorSearchStatus.NotFound,
                "A sliced match cannot cross the original search limit.");
        }

        var large = new string('a', 1024 * 1024);
        core.SetText(large);
        core.SetTextSelectionPosition(0, 0);
        var missing = new SearchContext(new string('a', 127) + "b");
        var pending = core.ReplaceAsync(missing, "z");
        Check(!pending.IsCompleted, "A long unsuccessful literal scan must yield to the dispatcher.");
        core.SetTextSelectionPosition(1, 1);
        Check((await pending).Status == WinUIEditor.EditorSearchStatus.Stale && native.CurrentPos == 1,
            "Selection changes invalidate a suspended replacement.");
        foreach (var all in new[] { false, true })
        {
            using var cancellation = new System.Threading.CancellationTokenSource();
            var revision = native.DocumentRevision;
            var task = all ? core.ReplaceAllAsync(new SearchContext("a"), "aa", cancellation.Token) :
                core.FindAsync(missing, false, true, cancellation.Token);
            Check(!task.IsCompleted, "Large literal searches and replacements must return control before completion.");
            cancellation.Cancel();
            try { Check((await task).Status == WinUIEditor.EditorSearchStatus.Canceled, "A canceled literal operation cannot publish."); }
            catch (OperationCanceledException) { }
            Check(native.DocumentRevision == revision && !native.ReadOnly && native.CurrentPos == 1,
                "Cancellation drains the read lease without publishing a partial edit.");
        }

        using (var cancellation = new System.Threading.CancellationTokenSource())
        {
            var largeQuery = new SearchContext(new string('a', 128 * 1024) + "z");
            var task = core.FindAsync(largeQuery, false, true, cancellation.Token);
            cancellation.Cancel();
            try { Check((await task).Status == WinUIEditor.EditorSearchStatus.Canceled, "Background preparation must honor cancellation."); }
            catch (OperationCanceledException) { }
            Check(native.CurrentPos == 1 && native.Anchor == 1, "Canceling a long query cannot change the selection.");
        }

        core.SetText("cat foo");
        native.SetSel(7, 4);
        await core.ReplaceAllAsync(new SearchContext("cat"), "kitten");
        Check(native.Anchor == 10 && native.CurrentPos == 7, "Literal replacement maps a reversed selection past the edit.");

        core.Undo();
        Check(native.CurrentPos == 3 && core.GetText() == "cat foo", "Undo ends at the first original match.");
        core.Redo();
        Check(native.CurrentPos == 6 && core.GetText() == "kitten foo", "Redo ends at the last replacement.");

        foreach (var replacement in new[] { "kitten", "kit\rten" })
        {
            core.SetText("cat foo");
            var history = native.UndoSelectionHistory;
            try
            {
                native.UndoSelectionHistory = WinUIEditor.UndoSelectionHistoryOption.Enabled;
                native.SetSel(7, 4);
                var result = await core.ReplaceAllAsync(new SearchContext("cat"), replacement);
                Check(result.MatchCount == 1 && native.Anchor == replacement.Length + 4 &&
                    native.CurrentPos == replacement.Length + 1, "Batch edits project a reversed selection.");
                // Abort a second publication after its first delete notification.
                // A later SetSel must not overwrite the previous group's redo entry.
                native.SetSel(1, 1);
                await AbortReplacementAsync(core, native, "foo", replacement);
                Check(core.GetText() == replacement + " foo" && native.Anchor == 1 && native.CurrentPos == 1,
                    "A failing observer rolls back the text and selection.");
                native.SetSel(0, 0);
                core.Undo();
                Check(native.Anchor == 7 && native.CurrentPos == 4 && core.GetText() == "cat foo",
                    "Optional selection history restores the original range after inline and prepared edits.");
                core.Redo();
                Check(native.Anchor == replacement.Length + 4 && native.CurrentPos == replacement.Length + 1 &&
                    core.GetText() == replacement + " foo", "Redo restores the projected range.");
            }
            finally { native.UndoSelectionHistory = history; }
        }

        // A shared view also sees the tentative notifications. It has its own
        // redo snapshot even though another view owns the replacement.
        const string otherRows = "\rrow\rend";
        core.SetText("cat foo" + otherRows);
        var peerView = new WinUIEditor.EditorBaseControl();
        var peer = peerView.Editor;
        try
        {
            var sharedDocument = native.DocPointer;
            using (native.AcquireUtf8Reader())
            {
                var rejected = false;
                try { peer.DocPointer = sharedDocument; }
                catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { rejected = true; }
                Check(rejected && peer.DocPointer != sharedDocument, "A saved pointer cannot attach a view to leased bytes.");
            }
            peer.DocPointer = sharedDocument;
            var finding = native.FindRegexAsync("absent", true, 0, false, false, -1).AsTask();
            var lexerBlocked = false;
            var wordsBlocked = false;
            try { peer.SetLexerLanguage(string.Empty, [], [], []); }
            catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { lexerBlocked = true; }
            try { peer.SetWordChars("x"); }
            catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { wordsBlocked = true; }
            Check((await finding).Status == WinUIEditor.EditorSearchStatus.NotFound && lexerBlocked && wordsBlocked,
                "A peer cannot change the lexer or word classification while a search is reading.");
            foreach (var readOnly in new[] { false, true })
            {
                native.ReadOnly = readOnly;
                using var firstReader = native.AcquireUtf8Reader();
                using (var secondReader = peer.AcquireUtf8Reader())
                {
                    firstReader.Dispose();
                    Check(peer.ReadOnly && native.ReadOnly, "A second view still owns a read lease.");
                    var refused = false;
                    try { native.ReadOnly = false; }
                    catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { refused = true; }
                    Check(refused && native.ReadOnly, "A peer cannot unlock leased bytes.");
                }
                Check(native.ReadOnly == readOnly && peer.ReadOnly == readOnly,
                    "The last reader restores the document's configured read-only state.");
            }
            native.ReadOnly = false;
            peer.UndoSelectionHistory = WinUIEditor.UndoSelectionHistoryOption.Enabled;
            peer.SetSel(7, 4);
            var structural = await core.ReplaceAllAsync(new SearchContext("cat"), "kit\rten");
            Check(structural.MatchCount == 1 && peer.Anchor == 11 && peer.CurrentPos == 8,
                "A prepared replacement preserves a second view's reversed range.");
            peer.Undo();
            Check(peer.Anchor == 7 && peer.CurrentPos == 4 && core.GetText() == "cat foo" + otherRows,
                "Undo restores the second view's original range.");
            peer.Redo();
            Check(peer.Anchor == 11 && peer.CurrentPos == 8 && core.GetText() == "kit\rten foo" + otherRows,
                "Redo remembers the projection rather than the synthetic whole-document deletion.");
            peer.Undo();
            peer.SetSel(7, 4);
            var firstEdit = await core.ReplaceAllAsync(new SearchContext("cat"), "kitten");
            Check(firstEdit.MatchCount == 1 && peer.Anchor == 10 && peer.CurrentPos == 7,
                "A second view tracks successful edits.");
            async Task CheckPeerRollbackAsync()
            {
                peer.SetSel(9, 8);
                foreach (var replacement in new[] { "bar", "b\rar" })
                {
                    var sequence = peer.DocumentSequence;
                    await AbortReplacementAsync(core, peer, "foo", replacement);
                    Check(peer.DocumentSequence == sequence, "A nested undo group cannot commit an aborted peer replacement.");
                    Check(peer.Anchor == 9 && peer.CurrentPos == 8 && core.GetText() == "kitten foo" + otherRows,
                        "A peer recovers both endpoints inside the rolled-back deletion.");
                    Check(peer.VisibleFromDocLine(2) == 2, "Rollback keeps the peer's last row reachable.");
                }
            }
            await CheckPeerRollbackAsync();
            peer.SetSel(0, 0);
            peer.Undo();
            Check(peer.Anchor == 7 && peer.CurrentPos == 4 && core.GetText() == "cat foo" + otherRows,
                "The shared view retains its original undo selection.");
            peer.Redo();
            Check(peer.Anchor == 10 && peer.CurrentPos == 7 && core.GetText() == "kitten foo" + otherRows,
                "An aborted publication cannot replace the shared view's redo selection.");
            peer.UndoSelectionHistory = WinUIEditor.UndoSelectionHistoryOption.Disabled;
            var journal = await ApplicationData.Current.LocalFolder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".npj");
            try
            {
                peer.StartJournal(journal.Path, 0);
                await CheckPeerRollbackAsync();
                Check(peer.DocumentSequence == 0, "No partial delete commits to the observing journal on rollback.");
                var retry = await core.ReplaceAllAsync(new SearchContext("foo"), "bar");
                using var checkpoint = peer.AcquireJournalCheckpoint();
                await checkpoint.FlushAsync();
                Check(retry.MatchCount == 1 && checkpoint.CommittedSequence == 1, "The retry commits exactly once.");
                var restored = new WinUIEditor.EditorBaseControl();
                var bytes = Encoding.UTF8.GetBytes("kitten foo" + otherRows);
                using (var stream = await CreateUtf8StreamAsync(bytes))
                using (var input = stream.GetInputStreamAt(0))
                    await restored.Editor.RestoreUtf8Async(input, (ulong)bytes.Length, checkpoint);
                Equal("kitten bar" + otherRows, restored.Editor.GetText(restored.Editor.Length + 1),
                    "The observing journal replays only the successful replacement.");
                GC.KeepAlive(restored);
            }
            finally
            {
                await peer.StopJournalAsync();
                await journal.DeleteAsync();
            }

            foreach (var count in new[] { 1, 64 })
            {
                var prefix = string.Concat(System.Linq.Enumerable.Repeat("cat", count));
                core.SetText(prefix + "\rzzz");
                peer.RectangularSelectionAnchor = prefix.Length;
                peer.RectangularSelectionCaret = prefix.Length + 4;
                peer.SelectionMode = WinUIEditor.SelectionMode.Thin;
                var removed = await core.ReplaceAllAsync(new SearchContext("cat"), "");
                Check(removed.MatchCount == (ulong)count && peer.RectangularSelectionAnchor == 0 &&
                    peer.RectangularSelectionCaret == 4, "Both publishing paths map a peer's thin corners.");
                peer.SelectionMode = WinUIEditor.SelectionMode.Stream;
            }

            peer.UndoSelectionHistory = WinUIEditor.UndoSelectionHistoryOption.Enabled;
            foreach (var extra in new[] { 0, 256 })
            {
                core.SetText("abX\rzzY" + string.Concat(System.Linq.Enumerable.Repeat("\rab", extra)));
                peer.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                peer.RectangularSelectionAnchor = 2;
                peer.RectangularSelectionCaret = 7;
                peer.SetSelectionNCaretVirtualSpace(1, 2);
                bool Rows(int shift) => peer.SelectionIsRectangle && peer.Selections == 2 &&
                    peer.GetSelectionNAnchor(0) == 2 + shift && peer.GetSelectionNCaret(0) == 3 + shift &&
                    peer.GetSelectionNAnchor(1) == 6 + shift && peer.GetSelectionNCaret(1) == 7 + shift &&
                    peer.GetSelectionNCaretVirtualSpace(1) == 2;
                var changed = await core.ReplaceAllAsync(new SearchContext("ab", matchCase: true), "abc");
                Check(changed.MatchCount == (ulong)(extra + 1) && Rows(1), "The peer keeps both selected rows.");
                peer.SelectionMode = WinUIEditor.SelectionMode.Stream;
                peer.Undo();
                Check(Rows(0), "Undo restores each peer row and its virtual space.");
                peer.Redo();
                Check(Rows(1), "Redo preserves rows even when the mapped corners share a column.");
                peer.SelectionMode = WinUIEditor.SelectionMode.Stream;
            }
            peer.UndoSelectionHistory = WinUIEditor.UndoSelectionHistoryOption.Disabled;
            const int rows = 17000;
            core.SetText(string.Concat(System.Linq.Enumerable.Repeat("x\r", rows)) +
                string.Concat(System.Linq.Enumerable.Repeat("cat ", 32)));
            peer.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            peer.RectangularSelectionAnchor = 0;
            peer.RectangularSelectionCaret = rows * 2 - 1;
            var bulk = await core.ReplaceAllAsync(new SearchContext("cat"), "dog");
            Check(bulk.MatchCount == 32 && peer.Selections == rows && peer.GetSelectionNCaret(rows - 1) == rows * 2 - 1,
                "A large peer rectangle survives an inline batch.");
            peer.SelectionMode = WinUIEditor.SelectionMode.Stream;
        }
        finally
        {
            peer.DocPointer = 0;
            peer.PrivateLexerCall(0x4e50000b, 0);
            GC.KeepAlive(peerView);
        }

        foreach (var count in new[] { 1, 64 })
        {
            var prefix = string.Concat(System.Linq.Enumerable.Repeat("cat", count));
            core.SetText(prefix + "\rzzz");
            native.RectangularSelectionAnchor = prefix.Length;
            native.RectangularSelectionCaret = prefix.Length + 4;
            native.SelectionMode = WinUIEditor.SelectionMode.Thin;
            var removed = await core.ReplaceAllAsync(new SearchContext("cat"), "");
            Check(removed.MatchCount == (ulong)count && core.GetText() == "\rzzz" &&
                native.RectangularSelectionAnchor == 0 && native.RectangularSelectionCaret == 4,
                "Inline and prepared deletions must keep thin rectangle endpoints inside the document.");
            native.SelectionMode = WinUIEditor.SelectionMode.Stream;
        }

        var longPattern = new string('x', 32769);
        var rejectedLongPattern = false;
        try { using var oversized = native.CreateLiteralSearch(longPattern, true, false, false); }
        catch (ArgumentException) { rejectedLongPattern = true; }
        Check(rejectedLongPattern, "Long literals must use background preparation.");
        core.SetText(longPattern + " tail");
        native.SetSel(0, 0);
        Check((await core.FindAsync(new SearchContext(longPattern), false, true)).Status == WinUIEditor.EditorSearchStatus.Found,
            "Ordinary find does not inherit the 32K regex limit.");
        Check((await core.ReplaceAllAsync(new SearchContext(longPattern), "y")).MatchCount == 1 && core.GetText() == "y tail",
            "A long ordinary pattern also works for replace-all.");

        var standalone = new WinUIEditor.EditorBaseControl();
        try
        {
            standalone.Editor.CodePage = 65001;
            standalone.Editor.SetText(new string('x', 32767) + "ß!");
            using var session = await standalone.Editor.CreateLiteralSearchAsync(new string('z', 16), false, false, false);
            standalone.Editor.CodePage = 0;
            Check(session.Next(0, true).Status == WinUIEditor.EditorSearchStatus.Stale,
                "A suspended UTF-8 search cannot resume under a different code page.");
        }
        finally { standalone.Editor.PrivateLexerCall(0x4e50000b, 0); }

        // Exactly 32767 UTF-8 bytes while staying inside Find All's UTF-16 limit.
        var foldedPrefix = new string('x', 32764) + "中";
        var foldedText = foldedPrefix + "ß!";
        var foldedQuery = new SearchContext(foldedPrefix + "ss!");
        core.SetText(foldedText + " " + foldedText);
        using (var first = await native.CreateLiteralSearchAsync(foldedQuery.SearchText, false, false, false))
        using (var second = await native.CreateLiteralSearchAsync(foldedQuery.SearchText, false, false, false))
        {
            var partial = first.Next(0, true);
            Check(partial.Status == WinUIEditor.EditorSearchStatus.NotFound && partial.Start == 32767,
                "A partial fold must resume at a scalar boundary.");
            var other = second.Next(1, true);
            Check(other.Status == WinUIEditor.EditorSearchStatus.NotFound && other.Start > partial.Start,
                "Interleaved searches must advance independently.");
            var resumed = first.Next(partial.Start, true);
            Check(resumed.Status == WinUIEditor.EditorSearchStatus.Found && resumed.Start == 0 && resumed.End == 32770,
                "A resumed match must retain its prefix and original byte range.");
            var rows = await core.FindAllAsync(foldedQuery, default);
            Check(rows.Rows.Count == 2 && rows.Rows[1].Start == 32771 && rows.Rows[1].End == 65541,
                "Find All must carry a long folded pattern across hits and yields.");
            Check((await core.ReplaceAllAsync(foldedQuery, "ok")).MatchCount == 2 && core.GetText() == "ok ok",
                "Replace All must consume the same source ranges as Find All.");
            Check(second.Next(other.Start, true).Status == WinUIEditor.EditorSearchStatus.Stale,
                "Resuming after a document change must discard the old prefix.");
        }
        foreach (var previous in new[] { false, true })
        {
            core.SetText(foldedText);
            native.SetSel(100, 100);
            var wrapped = await core.FindAsync(foldedQuery, previous, false);
            Check(wrapped.Status == WinUIEditor.EditorSearchStatus.Found && wrapped.Start == 0 && wrapped.End == 32770,
                "Wrapping in either direction must start a fresh scan across the original caret.");
        }

        core.SetText(large + "cat");
        var fenced = core.ReplaceAllAsync(new SearchContext("cat"), "dog");
        using (core.AcquireInputDisable()) { }
        try
        {
            Check((await fenced).Status is WinUIEditor.EditorSearchStatus.Stale or WinUIEditor.EditorSearchStatus.Canceled,
                "Transient disables cancel staged edits.");
        }
        catch (OperationCanceledException) { }
        Equal(large + "cat", core.GetText(), "No stale replacement published after re-enable.");

        // Completion may run on the publishing apartment. Its very first
        // continuation must already be able to acquire a fresh write lease.
        var direct = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "dog");
        Check(direct.MatchCount == 1 && !native.ReadOnly && !core.HasPendingReplacement,
            "Literal completion drains the native read lease and managed command.");
        var followUp = await core.ReplaceAllAsync(new SearchContext("dog", matchCase: true), "cat");
        Check(followUp.MatchCount == 1 && !native.ReadOnly && core.GetText() == large + "cat",
            "A consecutive literal command must not observe the prior active job.");

        var oldWrap = core.TextWrapping;
        core.TextWrapping = TextWrapping.NoWrap;
        var middle = string.Concat(System.Linq.Enumerable.Repeat(new string('q', 127) + "\r", 10000));
        var journalFile = await ApplicationData.Current.LocalFolder.CreateFileAsync("sparse-" + Guid.NewGuid().ToString("N") + ".npj");
        try
        {
            core.SetText("cat\r" + middle + "cat tail");
            native.StartJournal(journalFile.Path, 0);
            using var before = native.AcquireJournalCheckpoint();
            await before.FlushAsync();
            // Drain layout from the wrap-mode switch and transient input
            // disable before taking the pre-edit anchor. No I/O between
            // measuring the viewport and starting the operation.
            await core.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => core.UpdateLayout());
            native.SetSel(128004, 128004);
            native.FirstVisibleLine = 800;
            var top = native.FirstVisibleLine;
            var sparse = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "kitten");
            Check(sparse.MatchCount == 2 && top > 0 && native.FirstVisibleLine == top && native.CurrentPos == 128007,
                $"Sparse edit status={sparse.Status}, hits={sparse.MatchCount}, top={top}->{native.FirstVisibleLine}, caret={native.CurrentPos}.");
            using var after = native.AcquireJournalCheckpoint();
            await after.FlushAsync();
            Check(native.FirstVisibleLine == top && native.CurrentPos == 128007,
                $"Sparse viewport changed after flush, top={top}->{native.FirstVisibleLine}, caret={native.CurrentPos}.");
            Check(after.CommittedSequence == before.CommittedSequence + 1 &&
                after.CommittedByteLength - before.CommittedByteLength < 1024,
                "Sparse replacements journal one group without untouched bytes.");
            var expected = "kitten\r" + middle + "kitten tail";
            Equal(expected, core.GetText(), "Sparse replacement content.");
            var baseline = Encoding.UTF8.GetBytes("cat\r" + middle + "cat tail");
            var recovered = new WinUIEditor.EditorBaseControl();
            using (var stream = await CreateUtf8StreamAsync(baseline))
            using (var input = stream.GetInputStreamAt(0))
                await recovered.Editor.RestoreUtf8Async(input, (ulong)baseline.Length, after);
            Equal(expected, recovered.Editor.GetText(recovered.Editor.Length + 1), "One delta group replays both distant edits.");
            GC.KeepAlive(recovered);
            core.Undo();
            Check(native.CurrentPos == 3 && core.GetText() == "cat\r" + middle + "cat tail", "One undo restores distant edits.");
            core.Redo();
            Check(native.CurrentPos == middle.Length + 13 && core.GetText() == "kitten\r" + middle + "kitten tail",
                "Redo stops before untouched trailing text.");
        }
        finally
        {
            await native.StopJournalAsync();
            await journalFile.DeleteAsync();
        }
        var dense = string.Concat(System.Linq.Enumerable.Repeat("cat x\r", 2000));
        core.SetText(dense);
        native.SetSel(6000, 6000);
        native.FirstVisibleLine = 800;
        var denseTop = native.FirstVisibleLine;
        Check((await core.ReplaceAllAsync(new SearchContext("cat"), "dog")).MatchCount == 2000 &&
            denseTop > 0 && native.FirstVisibleLine == denseTop && core.GetText() == dense.Replace("cat", "dog"),
            "Dense publication preserves the viewport.");
        core.Undo();
        Check(core.GetText() == dense && native.CurrentPos == 3, "Dense undo preserves the first match endpoint.");
        core.Redo();
        Check(native.CurrentPos == dense.Length - 3, "Dense redo stops before the untouched suffix.");
        foreach (var prefix in new[] { "", "catcat" })
        {
            core.SetText(prefix + dense);
            Check((await core.ReplaceAllAsync(new SearchContext("cat"), "")).MatchCount == (ulong)(2000 + prefix.Length / 3),
                "Dense deletion counts adjacent and separated matches.");
            Equal(dense.Replace("cat", ""), core.GetText(), "Dense deletion preserves gaps.");
            core.Undo();
            Check(core.GetText() == prefix + dense && native.CurrentPos == prefix.Length + 3,
                "Undo coalesces initial adjacent deletes, without consuming the first gap.");
            core.Redo();
            Check(native.CurrentPos == 1999 * 3 && core.GetText() == dense.Replace("cat", ""),
                "Redo stops at the last deletion.");
        }
        var lines = string.Concat(System.Linq.Enumerable.Repeat("cat\r", 2000));
        core.SetText(lines);
        native.FirstVisibleLine = 800;
        var firstLine = native.FirstVisibleLine;
        Check((await core.ReplaceAllAsync(new SearchContext("cat\r"), "dog\r")).MatchCount == 2000 &&
            native.FirstVisibleLine == firstLine, "A match ending exactly at the top line must not scroll up.");
        // Above the UI edit budget, a complete sparse list can still
        // supply a compact undo record and recovery frames.
        var block = "cat" + new string('z', 2045) + "\r";
        var scattered = string.Concat(System.Linq.Enumerable.Repeat(block, 129));
        core.SetText(scattered);
        var countBefore = native.UndoActions;
        Check((await core.ReplaceAllAsync(new SearchContext("cat"), "dog")).MatchCount == 129 &&
            native.UndoActions - countBefore == 258, "Sparse shadow publication retains individual changes for undo.");
        core.Undo();
        Equal(scattered, core.GetText(), "Sparse shadow undo restores distant matches.");
        await CheckBatchedReplacementJournalAsync(core);
        await CheckCompactHistoryJournalAsync(core);
        await CheckReplacementTransferLimitAsync(core);
        // Two dense clusters must not pull a distant, unchanged gap into
        // either undo or recovery. Exercise case-insensitive growth and pure deletion.
        var cluster = string.Concat(System.Linq.Enumerable.Repeat("cat x\r", 2500));
        var clusters = cluster + middle + cluster;
        foreach (var replacement in new[] { "猫\r猫", "" })
        {
            core.SetText(clusters);
            var file = await ApplicationData.Current.LocalFolder.CreateFileAsync("clusters-" + Guid.NewGuid().ToString("N") + ".npj");
            native.StartJournal(file.Path, 0);
            try
            {
                using var before = native.AcquireJournalCheckpoint();
                await before.FlushAsync();
                var changed = await core.ReplaceAllAsync(new SearchContext("CAT"), replacement);
                var expected = clusters.Replace("cat", replacement);
                using var after = native.AcquireJournalCheckpoint();
                await after.FlushAsync();
                Check(changed.MatchCount == 5000 && native.UndoActions <= 8 &&
                    after.CommittedByteLength - before.CommittedByteLength < 65536,
                    "Clustered changes leave the untouched region out of the journal.");
                Equal(expected, core.GetText(), "Clustered changes apply to both ends.");
                var baseline = Encoding.UTF8.GetBytes(clusters);
                var recovered = new WinUIEditor.EditorBaseControl();
                using (var stream = await CreateUtf8StreamAsync(baseline))
                using (var input = stream.GetInputStreamAt(0))
                    await recovered.Editor.RestoreUtf8Async(input, (ulong)baseline.Length, after);
                Equal(expected, recovered.Editor.GetText(recovered.Editor.Length + 1), "Cluster deltas replay in candidate coordinates.");
                GC.KeepAlive(recovered);
                core.Undo();
                Equal(clusters, core.GetText(), "Undo restores clustered changes and their gaps.");
                core.Redo();
                Equal(expected, core.GetText(), "Redo preserves untouched gaps.");
            }
            finally
            {
                await native.StopJournalAsync();
                await file.DeleteAsync();
            }
        }
        core.TextWrapping = oldWrap;

        core.SetText("ﬀ ff");
        Check((await core.ReplaceAllAsync(new SearchContext("ff"), "z")).MatchCount == 2,
            "A three-byte ligature folds to a two-byte query.");
        Equal("z z", core.GetText(), "Folded edits must remove the original UTF-8 byte lengths.");
        core.Undo();
        Equal("ﬀ ff", core.GetText(), "Undo restores a width-changing folded match.");
        core.SetText("ß SS ssx");
        var replaced = await core.ReplaceAllAsync(new SearchContext("SS", matchWholeWord: true), "$1\\n\r\nΩ");
        Check(replaced.Status == WinUIEditor.EditorSearchStatus.Found && replaced.MatchCount == 2,
            "Literal replace-all uses Scintilla's variable-length folding and word classes.");
        Equal("$1\\n\rΩ $1\\n\rΩ ssx", core.GetText(), "Literal replacements preserve dollar signs and slashes and normalize CRLF.");
        core.Undo();
        Equal("ß SS ssx", core.GetText(), "A staged replacement has one undo record.");

        foreach (var (selected, expected) in new[] {
            (new string(' ', 16383) + "😀Ω\0z", "😀Ω z"),
            (new string('x', 1999) + new string(' ', 32768) + "y", new string('x', 1999) + " "),
            (new string('x', 1999) + new string(' ', 32768), new string('x', 1999)),
            (new string('\u2003', 16384), string.Empty),
            (large, new string('a', 2000)) })
        {
            core.SetText(selected);
            core.SelectAll();
            native.SetTargetRange(native.Length, 0);
            native.TargetStartVirtualSpace = 2;
            native.TargetEndVirtualSpace = 3;
            Equal(expected, await core.ReadWebSearchTextAsync(), "Bounded web selection follows Trim, NUL and Unicode boundaries.");
            Check(native.TargetStart == native.Length && native.TargetEnd == 0 &&
                native.TargetStartVirtualSpace == 2 && native.TargetEndVirtualSpace == 3,
                "Web search preserves a reversed target and both virtual offsets across pages.");
        }
        core.SetText(new string(' ', 65536) + "late");
        core.SelectAll();
        var capture = core.CaptureOwnerCommandAdmission;
        try
        {
            var active = true;
            core.CaptureOwnerCommandAdmission = () => () => active;
            var deferred = core.ReadWebSearchTextAsync();
            Check(!deferred.IsCompleted, "A long leading blank selection yields before scanning to its end.");
            active = false;
            Check(await deferred == null, "A revoked web command does not dispatch a stale selection.");
        }
        finally { core.CaptureOwnerCommandAdmission = capture; }
        var superseded = core.ReadWebSearchTextAsync();
        var shared = core.TestWebSelectionRead;
        var latest = core.ReadWebSearchTextAsync();
        Check(shared != null && ReferenceEquals(shared, core.TestWebSelectionRead), "Concurrent web searches share the deferred read.");
        Check(await superseded == null && await latest == "late" && core.TestWebSelectionRead == null,
            "Only the latest request receives the text, and the completed read is released.");
        var acrossFence = core.ReadWebSearchTextAsync();
        using (core.AcquireInputDisable()) { }
        Check(await acrossFence == null, "A transient core input fence revokes a deferred web search.");
        core.SetText(large);
        var acrossDisable = core.FindAsync(missing, false, true);
        using (core.AcquireInputDisable()) { }
        Check((await acrossDisable).Status == WinUIEditor.EditorSearchStatus.Stale, "A re-enabled editor cannot publish a pre-disable search.");
        core.SetText("a needle");
        native.SetSel(0, 1);
        foreach (var pattern in new[] { "nee.le", "missing.*" })
        {
            var regexAcrossDisable = core.FindAsync(new SearchContext(pattern, useRegex: true));
            using (core.AcquireInputDisable()) { }
            Check((await regexAcrossDisable).Status == WinUIEditor.EditorSearchStatus.Stale &&
                native.SelectionStart == 0 && native.SelectionEnd == 1, "A revoked regex search cannot publish a result or move the selection.");
        }
        core.SetText("cat\rdog");
        native.SetSel(4, 7);
        native.AddSelection(3, 0);
        native.SetCopySeparator("|");
        try { Equal(core.GetSelectedText().Trim(), await core.ReadWebSearchTextAsync(), "Web search keeps native multiple selection order."); }
        finally { native.SetCopySeparator(string.Empty); native.SetSel(0, 0); }
        native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
        native.RectangularSelectionAnchor = 1;
        native.RectangularSelectionCaret = 6;
        Equal(core.GetSelectedText().Trim(), await core.ReadWebSearchTextAsync(), "Web search keeps rectangular row separators.");
        native.SelectionMode = WinUIEditor.SelectionMode.Stream;
        native.SetSel(0, 0);
        // Swap two ranges in a rectangle large enough to sort off-thread.
        var webRows = "a\rb\rc" + string.Concat(System.Linq.Enumerable.Repeat("\rx", 297));
        core.SetText(webRows);
        native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
        native.RectangularSelectionAnchor = 0;
        native.RectangularSelectionCaret = native.Length;
        Check(native.Selections == 300, "Build a rectangle with one range per row.");
        native.SetSelectionNAnchor(1, 4);
        native.SetSelectionNCaret(1, 5);
        native.SetSelectionNAnchor(2, 2);
        native.SetSelectionNCaret(2, 3);
        var sorting = core.ReadWebSearchTextAsync();
        var sortedRead = core.TestWebSelectionRead;
        var repeated = core.ReadWebSearchTextAsync();
        Check(sortedRead != null && ReferenceEquals(sortedRead, core.TestWebSelectionRead) &&
            await sorting == null && await repeated == webRows && core.TestWebSelectionRead == null,
            "An unordered rectangle is sorted once and delivered in document order to the latest command.");
        native.SelectionMode = WinUIEditor.SelectionMode.Stream;
        native.SetSel(0, 0);
    }

    private static async Task CheckRectangleHistoryAsync(TextEditorCore core, WinUIEditor.Editor native)
    {
        const int rows = 321;
        const string row = "cat012345678901234567890123456789X\r";
        var original = string.Concat(System.Linq.Enumerable.Repeat(row, rows));
        var history = native.UndoSelectionHistory;
        var mask = native.ModEventMask;
        try
        {
            core.TextWrapping = TextWrapping.NoWrap;
            core.SetText(original);
            native.UndoSelectionHistory = WinUIEditor.UndoSelectionHistoryOption.Enabled;
            native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
            native.RectangularSelectionAnchor = row.Length - 2;
            native.RectangularSelectionCaret = original.Length - 1;
            native.SetSelectionNCaretVirtualSpace(rows - 1, 2);
            var main = native.MainSelection;
            bool HasRows(int width) => native.SelectionIsRectangle && native.Selections == rows &&
                native.MainSelection == main && native.GetSelectionNAnchor(0) == width - 2 &&
                native.GetSelectionNCaret(rows / 2) == (rows / 2 + 1) * width - 1 &&
                native.GetSelectionNCaret(rows - 1) == rows * width - 1 &&
                native.GetSelectionNCaretVirtualSpace(rows - 1) == 2;
            Check(HasRows(row.Length), "Select the last column across a large rectangle.");
            var result = await core.ReplaceAllAsync(new SearchContext("cat", matchCase: true), "kitten");
            Check(result.MatchCount == rows && HasRows(row.Length + 3), "Replacement moves every rectangular row.");
            core.Undo();
            Check(HasRows(row.Length) && core.GetText() == original, "Undo restores the original rows and virtual space.");

            // Observe a suffix shift after two edits, before the final
            // selection is restored from history.
            long observed = -1;
            WinUIEditor.ModifiedHandler observe = (sender, change) =>
            {
                if (observed < 0 && (change.ModificationType & (int)WinUIEditor.ModificationFlags.InsertText) != 0)
                    observed = sender.GetSelectionNCaret(rows - 1);
            };
            native.ModEventMask = WinUIEditor.ModificationFlags.EventMaskAll;
            native.Modified += observe;
            try { core.Redo(); }
            finally { native.Modified -= observe; }
            Check(observed == original.Length + 2, "Observers see the translated row during history playback.");
            Check(HasRows(row.Length + 3) && core.GetText() == original.Replace("cat", "kitten"),
                "Redo restores the projected rows and virtual space.");
        }
        finally
        {
            native.ModEventMask = mask;
            native.SelectionMode = WinUIEditor.SelectionMode.Stream;
            native.UndoSelectionHistory = history;
        }
    }

    private static async Task CheckReplacementViewportAsync(TextEditorCore core)
    {
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        var wrapping = core.TextWrapping;
        try
        {
            await EditorTestLayout.EnsureWindowVisibleAsync(core);
            await CheckRectangleHistoryAsync(core, native);
            // The first row moves one column to the right. The two corners
            // then share a column, but X and Y must both stay selected.
            foreach (var extraHits in new[] { 0, 256 })
            {
                var history = native.UndoSelectionHistory;
                try
                {
                    core.TextWrapping = TextWrapping.NoWrap;
                    core.SetText("abX\rzzY" + string.Concat(System.Linq.Enumerable.Repeat("\rab", extraHits)));
                    native.UndoSelectionHistory = WinUIEditor.UndoSelectionHistoryOption.Enabled;
                    native.SelectionMode = WinUIEditor.SelectionMode.Rectangle;
                    native.RectangularSelectionAnchor = 2;
                    native.RectangularSelectionCaret = 7;
                    if (extraHits != 0) native.SetSelectionNCaretVirtualSpace(1, 2);
                    var main = native.MainSelection;
                    bool HasRows(int shift) => native.SelectionIsRectangle && native.Selections == 2 &&
                        native.MainSelection == main &&
                        native.GetSelectionNAnchor(0) == 2 + shift && native.GetSelectionNCaret(0) == 3 + shift &&
                        native.GetSelectionNAnchor(1) == 6 + shift && native.GetSelectionNCaret(1) == 7 + shift &&
                        native.GetSelectionNCaretVirtualSpace(1) == (extraHits == 0 ? 0 : 2);
                    Check(HasRows(0), "Select X and Y on separate rows.");
                    var result = await core.ReplaceAllAsync(new SearchContext("ab", matchCase: true), "abc");
                    Check(result.MatchCount == (ulong)(extraHits + 1) && HasRows(1), "Map each row through replacement.");
                    await AbortReplacementAsync(core, native, "X", extraHits == 0 ? "xx" : "x\rx");
                    Check(HasRows(1), "Rollback restores the shifted rectangle and virtual space.");
                    native.SelectionMode = WinUIEditor.SelectionMode.Stream;
                    native.SetSel(0, 0);
                    core.Undo();
                    Check(HasRows(0), "Undo restores the original rectangular ranges.");
                    core.Redo();
                    Check(HasRows(1), "Redo restores each shifted row even when the corners align.");
                }
                finally
                {
                    native.SelectionMode = WinUIEditor.SelectionMode.Stream;
                    native.UndoSelectionHistory = history;
                }
            }
            var text = new StringBuilder();
            for (var row = 0; row < 8000; ++row)
                text.Append("cat").Append(row.ToString("D5", System.Globalization.CultureInfo.InvariantCulture)).Append('\r');
            var input = text.ToString();
            foreach (var action in new[] { "stationary", "during", "after", "pending" })
            {
                await EditorTestLayout.AfterPaintAsync(native, () =>
                {
                    core.TextWrapping = TextWrapping.NoWrap;
                    core.SetText(input);
                    native.SetSel(0, 0);
                    native.FirstVisibleLine = 100;
                });
                Check(native.FirstVisibleLine == 100, "A nonzero viewport must be established before replacing.");
                var work = core.ReplaceAllAsync(new SearchContext("cat", matchCase: true),
                    action == "after" ? "dog" : "dog\rextra");
                if (action == "during")
                {
                    native.SetSel(16, 14);
                    native.FirstVisibleLine = 1800;
                }
                // Prevent a paint between publication and the user scroll.
                var hide = action is "after" or "pending";
                if (hide) view.Visibility = Visibility.Collapsed;
                WinUIEditor.EditorSearchResult result;
                try
                {
                    if (action == "pending") view.RestoreViewport(0, 400, 0, 0.375, false);
                    result = await work;
                    if (action == "pending")
                        Check(view.IsViewportRestorePending && view.DisplayVerticalOffset == 0.375,
                            "Publication must retain the unpainted fractional offset.");
                    if (action == "after")
                    {
                        Check(view.IsViewportRestorePending, "The test must supersede an outstanding restore.");
                        native.FirstVisibleLine = 800;
                    }
                }
                finally { if (hide) view.Visibility = Visibility.Visible; }
                if (action == "during")
                    Check(native.Anchor == 28 && native.CurrentPos == 26, "Streamed replacement maps the latest backward selection.");
                Check(result.MatchCount == 8000 && result.Status == WinUIEditor.EditorSearchStatus.Found,
                    "A viewport-only move must not cancel the replacement.");
                var expected = action == "during" ? 3600 : hide ? 800 : 200;
                if (hide || view.IsViewportRestorePending)
                    await EditorTestLayout.AfterPaintAsync(native, core.UpdateLayout, acceptsPaint: () => !view.IsViewportRestorePending);
                Check(native.FirstVisibleLine == expected,
                    $"A {action} viewport must preserve its content after paint. Expected {expected}, got {native.FirstVisibleLine}.");
            }

            // Change a paragraph well above its visible row. Exercise both the
            // streamed split and an inline edit that only changes soft breaks.
            var paragraph = new string('a', 6000) + "#" + new string('b', 30000);
            foreach (var action in new[] { "split", "inline", "unpainted redo", "rollback redo" })
            {
                await EditorTestLayout.AfterPaintAsync(native, () =>
                {
                    core.TextWrapping = TextWrapping.Wrap;
                    core.SetText(paragraph);
                    native.SetSel(0, 0);
                });
                var middle = native.WrapCount(0) / 2;
                await EditorTestLayout.AfterPaintAsync(native, () => native.FirstVisibleLine = middle);
                var anchor = native.PositionFromPoint(0, 1);
                Check(native.FirstVisibleLine == middle && anchor > 6001,
                    "The viewport must start below the replacement in the same paragraph.");
                var replacement = action == "inline" ? new string('x', 3000) : "\r";
                var history = native.UndoSelectionHistory;
                var redo = action is "unpainted redo" or "rollback redo";
                try
                {
                    if (redo) native.UndoSelectionHistory = WinUIEditor.UndoSelectionHistoryOption.Enabled |
                        WinUIEditor.UndoSelectionHistoryOption.Scroll;
                    var work = core.ReplaceAllAsync(new SearchContext("#", matchCase: true), replacement);
                    if (redo) view.Visibility = Visibility.Collapsed;
                    var result = await work;
                    Check(result.Status == WinUIEditor.EditorSearchStatus.Found, $"The {action} replacement must commit.");
                    if (redo)
                    {
                        Check(view.IsViewportRestorePending, "Undo must precede the first replacement paint.");
                        if (action == "rollback redo")
                        {
                            foreach (var change in new[] { "a", "a\ra" })
                            {
                                await AbortReplacementAsync(core, native, new string('a', 6000), change);
                                Check(view.IsViewportRestorePending, "Rollback must retain the first-paint anchor.");
                            }
                            native.SetSel(1, 1);
                        }
                        native.Undo();
                        Equal(paragraph, core.GetText(), "Undo restores the hidden paragraph.");
                        native.Redo();
                        await EditorTestLayout.AfterPaintAsync(native, () => view.Visibility = Visibility.Visible,
                            acceptsPaint: () => !view.IsViewportRestorePending);
                    }
                    else if (view.IsViewportRestorePending)
                        await EditorTestLayout.AfterPaintAsync(native, core.UpdateLayout, acceptsPaint: () => !view.IsViewportRestorePending);
                    Equal(paragraph.Replace("#", replacement), core.GetText(), $"The {action} text must be present.");
                    var mapped = anchor + replacement.Length - 1;
                    var top = native.PositionFromPoint(0, 1);
                    var next = native.PositionFromPoint(0, native.TextHeight(0) + 1);
                    Check(native.DocLineFromVisible(native.FirstVisibleLine) == (action == "inline" ? 0 : 1) &&
                        top <= mapped && mapped < next,
                        $"The {action} must retain byte {mapped} in the first visible row. Got [{top}, {next}).");
                }
                finally
                {
                    if (redo)
                    {
                        view.Visibility = Visibility.Visible;
                        native.UndoSelectionHistory = history;
                    }
                }
            }
        }
        finally { core.TextWrapping = wrapping; }
    }

    private static async Task CheckSearchBehaviorAsync(TextEditorCore core)
    {
        await CheckLiteralSearchSlicesAsync(core);
        await CheckReplacementViewportAsync(core);
        WriteDiagnostic("Search behavior: preparing case-sensitive text");
        var caseSensitive = new SearchContext("TEST", matchCase: true);
        core.SetText("test TEST tester test_value");
        core.SetTextSelectionPosition(0, 0);
        WriteDiagnostic("Search behavior: case-sensitive forward native search");
        Check(((await core.FindAsync(caseSensitive, false, true)).Status == WinUIEditor.EditorSearchStatus.Found), "case-sensitive next search");
        Equal("TEST", core.GetSelectedText(), "case-sensitive selection");
        Check(!((await core.FindAsync(caseSensitive, false, true)).Status == WinUIEditor.EditorSearchStatus.Found), "next search stops at EOF");
        Check(((await core.FindAsync(caseSensitive, false, false)).Status == WinUIEditor.EditorSearchStatus.Found), "next search wraps at EOF");
        core.SetTextSelectionPosition(0, 0);
        Check(((await core.FindAsync(caseSensitive, true, false)).Status == WinUIEditor.EditorSearchStatus.Found), "previous search wraps at BOF");
        Equal("TEST", core.GetSelectedText(), "case-sensitive previous selection");

        WriteDiagnostic("Search behavior: whole-word native search");
        core.SetText("test_value test");
        core.SetTextSelectionPosition(0, 0);
        var wholeWord = new SearchContext("test", matchWholeWord: true);
        Check(((await core.FindAsync(wholeWord, false, false)).Status == WinUIEditor.EditorSearchStatus.Found), "whole-word next search");
        core.GetTextSelectionPosition(out var start, out var end);
        Check(start == 11 && end == 15, "Scintilla whole-word search treats underscore as part of a word");
        foreach (var previous in new[] { false, true })
        {
            core.SetText("a needle b");
            core.SetTextSelectionPosition(5, 5);
            Check((await core.FindAsync(new SearchContext("needle"), previous, false)).Status == WinUIEditor.EditorSearchStatus.Found,
                $"wrapped search finds the sole match around the caret (previous: {previous})");
            core.GetTextSelectionPosition(out start, out end);
            Check(start == 2 && end == 8, $"wrapped search selects the sole match around the caret (previous: {previous})");
        }
        core.SetText("test TEST tester test_value");
        Check(((await core.ReplaceAllAsync(new SearchContext("test", matchCase: true, matchWholeWord: true), "X")).Status == WinUIEditor.EditorSearchStatus.Found), "combined case-sensitive whole-word replacement");
        Equal("X TEST tester test_value", core.GetText(), "case-sensitive whole-word replacement result");

        WriteDiagnostic("Search behavior: blocked mutation during native reads");
        var literal = new SearchContext("cat");
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        core.SetText("cat cat");
        core.SetTextSelectionPosition(0, 3);
        var contentVersion = core.ContentVersion;
        using (native.AcquireUtf8Reader())
        {
            Check(!((await core.ReplaceAllAsync(literal, string.Empty)).Status == WinUIEditor.EditorSearchStatus.Found),
                "read lease rejects literal deletion without looping");
            Check(!((await core.ReplaceAllAsync(new SearchContext("cat", useRegex: true), "dog")).Status == WinUIEditor.EditorSearchStatus.Found),
                "read lease rejects regex replacements");
            Check(!((await core.ReplaceAsync(literal, string.Empty, false)).Status == WinUIEditor.EditorSearchStatus.Found) &&
                !((await core.ReplaceAsync(literal, "dog", true)).Status == WinUIEditor.EditorSearchStatus.Found), "read lease rejects single replacements");
            core.TypeText("blocked");
            core.DeleteSelection();
            core.Undo();
            core.Redo();
            Check(core.ContentVersion == contentVersion, "read lease keeps command mutation out of the document");
            Equal("cat cat", core.GetText(), "read lease leaves every byte unchanged");
            core.GetTextSelectionPosition(out start, out end);
            Check(start == 0 && end == 3, "rejected replacement preserves the selected match");
        }
        core.IsEnabled = false;
        try
        {
            Check(!((await core.ReplaceAllAsync(literal, string.Empty)).Status == WinUIEditor.EditorSearchStatus.Found) &&
                !((await core.ReplaceAllAsync(new SearchContext("cat", useRegex: true), "dog")).Status == WinUIEditor.EditorSearchStatus.Found),
                "disabled editor rejects literal and regex Replace All");
            Check(!((await core.ReplaceAsync(literal, "dog", false)).Status == WinUIEditor.EditorSearchStatus.Found) &&
                !((await core.ReplaceAsync(literal, string.Empty, true)).Status == WinUIEditor.EditorSearchStatus.Found), "disabled editor rejects single replacements");
            Check(core.ContentVersion == contentVersion, "disabled replacement leaves the native generation unchanged");
            Equal("cat cat", core.GetText(), "disabled replacement leaves every byte unchanged");
        }
        finally { core.IsEnabled = true; }
        Check(((await core.ReplaceAllAsync(literal, string.Empty)).Status == WinUIEditor.EditorSearchStatus.Found), "writable empty replacement deletes every match");
        Equal(" ", core.GetText(), "empty replacement result");
        core.Undo();
        Equal("cat cat", core.GetText(), "empty Replace All retains a single undo boundary");

        WriteDiagnostic("Search behavior: single literal replacements");
        core.SetText("cat cat");
        core.SetTextSelectionPosition(0, 3);
        Check(((await core.ReplaceAsync(literal, "dog", false)).Status == WinUIEditor.EditorSearchStatus.Found), "single forward replacement");
        Equal("dog cat", core.GetText(), "single replacement edits selected match");
        Equal("cat", core.GetSelectedText(), "single replacement selects next match");
        core.SetText("cat cat");
        core.SetTextSelectionPosition(4, 7);
        Check(((await core.ReplaceAsync(literal, "dog", true)).Status == WinUIEditor.EditorSearchStatus.Found), "single backward replacement");
        Equal("cat dog", core.GetText(), "backward replacement edits selected match");
        Equal("cat", core.GetSelectedText(), "backward replacement selects previous match");

        var selfContaining = new SearchContext("foo");
        core.SetText("foo foo");
        core.SetTextSelectionPosition(4, 7);
        Check((await core.ReplaceAsync(selfContaining, "foobar", true)).Status == WinUIEditor.EditorSearchStatus.Found,
            "backward self-containing replacement succeeds");
        Equal("foo foobar", core.GetText(), "backward replacement changes the original second match once");
        Check(native.SelectionStart == 0 && native.SelectionEnd == 3, "backward replacement selects the preceding original match");
        Check((await core.ReplaceAsync(selfContaining, "foobar", true)).Status == WinUIEditor.EditorSearchStatus.Found,
            "backward replacement reaches the first original match");
        Equal("foobar foobar", core.GetText(), "backward replacement does not expand the inserted text");
        Check((await core.ReplaceAsync(selfContaining, "foobar", true)).Status == WinUIEditor.EditorSearchStatus.NotFound,
            "backward replacement stops at BOF");
        Equal("foobar foobar", core.GetText(), "BOF replacement leaves content unchanged");
        core.Undo();
        Equal("foo foobar", core.GetText(), "one undo restores one backward replacement");
        core.Redo();
        Equal("foobar foobar", core.GetText(), "redo repeats only that replacement");
        foreach (var previous in new[] { false, true })
        {
            core.SetText("unchanged selection");
            core.SetTextSelectionPosition(2, 8);
            var anchorBefore = native.Anchor;
            var caretBefore = native.CurrentPos;
            Check((await core.ReplaceAsync(new SearchContext("absent"), "anything", previous)).Status == WinUIEditor.EditorSearchStatus.NotFound,
                "unmatched literal replacement reports not found");
            Check(native.Anchor == anchorBefore && native.CurrentPos == caretBefore,
                "unmatched literal replacement preserves selection orientation and endpoints");
            Equal("unchanged selection", core.GetText(), "unmatched replacement preserves all text");
        }

        WriteDiagnostic("Search behavior: regex selection and replacements");
        var priorWrapping = core.TextWrapping;
        try
        {
            core.TextWrapping = TextWrapping.NoWrap;
            var across = new SearchContext("(?s)START.*?END", useRegex: true);
            foreach (var breaks in new[] { 200, 1 })
            {
                core.SetText(new string('x', 600) + "START" + new string('\r', breaks) + "target END");
                core.SetTextSelectionPosition(0, 0);
                native.XOffset = 0;
                Check((await core.FindAsync(across, false, false)).Status == WinUIEditor.EditorSearchStatus.Found &&
                    native.CurrentPos == native.Length && native.XOffset == 0,
                    $"Find keeps the short final row visible. breaks={breaks}, x={native.XOffset}");
                core.SetTextSelectionPosition(0, 0);
                var acrossHits = await core.FindAllAsync(across, default);
                Check(acrossHits.Rows.Count == 1 && core.NavigateSearchResult(acrossHits, 0) &&
                    native.CurrentPos == native.Length && native.XOffset == 0,
                    $"Find All keeps the short final row visible. breaks={breaks}, x={native.XOffset}");
            }
        }
        finally { core.TextWrapping = priorWrapping; }
        var regex = new SearchContext("^a(\\d)$", useRegex: true);
        core.SetText("a1\ra2");
        core.SetTextSelectionPosition(0, 0);
        Check(((await core.FindAsync(regex, false, false)).Status == WinUIEditor.EditorSearchStatus.Found), "multiline regex next search");
        Equal("a1", core.GetSelectedText(), "regex next selection");
        core.SetTextSelectionPosition(5, 5);
        Check(((await core.FindAsync(regex, true, false)).Status == WinUIEditor.EditorSearchStatus.Found), "multiline regex previous search");
        Equal("a2", core.GetSelectedText(), "regex previous selection");
        core.SetTextSelectionPosition(0, 0);
        Check(((await core.ReplaceAsync(regex, "$1", false)).Status == WinUIEditor.EditorSearchStatus.Found), "single regex replacement");
        Equal("$1\ra2", core.GetText(), "v1 single regex replacement preserves literal capture syntax");
        core.SetText("x a1 y\ra2 tail");
        core.SetTextSelectionPosition(0, 0);
        Check(((await core.ReplaceAsync(new SearchContext("a(\\d)", useRegex: true), "b", false)).Status == WinUIEditor.EditorSearchStatus.Found),
            "single regex replacement before undo");
        Equal("x b y\ra2 tail", core.GetText(), "single regex replacement edits only its match");
        core.Undo();
        Equal("x a1 y\ra2 tail", core.GetText(), "undo restores a single regex replacement");
        Check(native.CurrentPos <= 4, "undoing a single regex replacement keeps the caret at the match, not the document end");
        core.SetText("a1 x a2");
        core.SetTextSelectionPosition(7, 7);
        Check(((await core.ReplaceAsync(new SearchContext("a(\\d)", useRegex: true), "b", true)).Status == WinUIEditor.EditorSearchStatus.Found),
            "single backward regex replacement");
        Equal("a1 x b", core.GetText(), "single backward regex replacement edits only the previous match");
        core.Undo();
        Equal("a1 x a2", core.GetText(), "undo restores a single backward regex replacement");
        Check(native.CurrentPos >= 5, "undoing a single backward regex replacement keeps the caret at the match, not the document start");
        core.SetText("a1\ra2");
        Check(((await core.ReplaceAllAsync(regex, "$1\\tX\\n")).Status == WinUIEditor.EditorSearchStatus.Found), "regex replacement escapes");
        Equal("1\tX\r\r2\tX\r", core.GetText(), "regex capture and tab/newline expansion");
        WriteDiagnostic("Search behavior: empty regex replacements preserve history");
        core.SetText("aa");
        var lookahead = new SearchContext("(?=a)", useRegex: true);
        var boundaries = await core.FindAllAsync(lookahead, default);
        Check(boundaries.Rows.Count == 2 && core.NavigateSearchResult(boundaries, 0) && native.CurrentPos == 0 &&
            (await core.FindAsync(lookahead)).Status == WinUIEditor.EditorSearchStatus.Found && native.CurrentPos == 1,
            "F3 advances immediately after jumping to the first zero-width Find All result.");
        Check(core.NavigateSearchResult(boundaries, 1) &&
            (await core.FindAsync(lookahead, previous: true)).Status == WinUIEditor.EditorSearchStatus.Found && native.CurrentPos == 0,
            "Shift+F3 skips the selected zero-width Find All result.");
        Check(core.NavigateSearchResult(boundaries, 0) &&
            (await core.FindAsync(new SearchContext("(?=aa)", useRegex: true))).Status == WinUIEditor.EditorSearchStatus.Found &&
            native.CurrentPos == 0, "A different regex may still match at the selected empty position.");
        core.SetText("a");
        var mixed = new SearchContext("a*", useRegex: true);
        var matches = await core.FindAllAsync(mixed, default);
        Check(matches.Rows.Count == 2 && core.NavigateSearchResult(matches, 0) &&
            (await core.ReplaceAsync(mixed, "x", previous: true)).Status == WinUIEditor.EditorSearchStatus.Found &&
            core.GetText() == "x", "Reverse Replace honors the selected Find All row over a trailing empty match.");
        core.SetText("aa");
        native.SetSel(1, 1);
        Check((await core.FindAsync(mixed)).Status == WinUIEditor.EditorSearchStatus.Found &&
            native.SelectionStart == 1 && native.SelectionEnd == 2 &&
            (await core.ReplaceAsync(mixed, "x", previous: true)).Status == WinUIEditor.EditorSearchStatus.Found &&
            core.GetText() == "ax", "Changing direction cannot extend a greedy match outside the highlighted suffix.");
        core.Undo();
        Equal("aa", core.GetText(), "One undo restores the highlighted suffix.");
        core.SetText("ab");
        native.SetSel(2, 2);
        var wrappedPattern = new SearchContext("a", useRegex: true);
        Check((await core.FindAsync(wrappedPattern)).Start == 0 &&
            (await core.ReplaceAsync(wrappedPattern, "x", previous: true)).Status == WinUIEditor.EditorSearchStatus.Found &&
            core.GetText() == "xb", "A wrapped match is replayed from its actual search edge.");
        core.SetText("cat");
        native.EmptyUndoBuffer();
        native.SetSavePoint();
        native.SetSel(3, 3);
        core.TypeText("!");
        var undoPosition = native.UndoCurrent;
        var beforeEmpty = core.ContentVersion;
        var emptyStart = await core.ReplaceAllAsync(new SearchContext("^", useRegex: true), "");
        Check(emptyStart.Status == WinUIEditor.EditorSearchStatus.Found && emptyStart.MatchCount == 1 &&
            native.UndoCurrent == undoPosition && core.ContentVersion == beforeEmpty && native.Modify,
            "A zero-width Replace All reports the hit without adding an undo step.");
        core.Undo();
        Check(core.GetText() == "cat" && !native.Modify && native.CanRedo(),
            "One Undo reaches the actual edit before the empty replacement.");
        native.SetSel(2, 1);
        var revisionBeforeEmpty = native.DocumentRevision;
        var hits = await core.ReplaceAllAsync(new SearchContext("(?=())", useRegex: true), "$1");
        Check(hits.Status == WinUIEditor.EditorSearchStatus.Found && hits.MatchCount == 4 &&
            native.DocumentRevision == revisionBeforeEmpty && native.Anchor == 2 && native.CurrentPos == 1 &&
            !native.Modify && native.CanRedo(), "Empty capture expansion preserves selection, save point and redo.");
        core.Redo();
        Equal("cat!", core.GetText(), "Redo retains the original insertion after a no-op Replace All.");
        var inserted = await core.ReplaceAllAsync(new SearchContext("(?=(a?))", useRegex: true), "$1");
        Check(inserted.MatchCount == 5 && core.GetText() == "caat!",
            "An empty first expansion preserves the prefix when a later expansion inserts text.");
        core.Undo();
        var consumed = await core.ReplaceAllAsync(new SearchContext("^|a", useRegex: true), "");
        Check(consumed.MatchCount == 2 && core.GetText() == "ct!",
            "A consuming match after an empty match still commits a deletion.");
        core.Undo();
        Equal("cat!", core.GetText(), "Mixed zero-width and consuming matches undo together.");
        WriteDiagnostic("Search behavior: invalid regex reporting");
        core.SetText("unchanged");
        var invalidRegex = new SearchContext("[", useRegex: true);
        Check((await core.FindAsync(invalidRegex)).Status == WinUIEditor.EditorSearchStatus.InvalidPattern, "invalid regex search reports error");
        Check((await core.ReplaceAllAsync(invalidRegex, "X")).Status == WinUIEditor.EditorSearchStatus.InvalidPattern, "invalid regex replacement reports error");
        Equal("unchanged", core.GetText(), "invalid regex leaves document unchanged");

        WriteDiagnostic("Search behavior: bounded Find seed");
        var longWord = new string('x', (int)TextEditorCore.SearchPatternLimit + 1);
        core.SetText("seed " + longWord);
        core.SetTextSelectionPosition(0, 4);
        Equal("seed", core.GetSearchString(), "a normal selection seeds Find");
        core.SetTextSelectionPosition(0, 5 + longWord.Length);
        Equal(string.Empty, core.GetSearchString(), "a selection over the pattern cap does not seed Find");
        core.SetTextSelectionPosition(2, 2);
        Equal("seed", core.GetSearchString(), "the caret word seeds Find");
        core.SetTextSelectionPosition(10, 10);
        Equal(string.Empty, core.GetSearchString(), "a caret word over the pattern cap does not seed Find");
        var atLimit = longWord[..^1];
        core.SetText(atLimit + " 中文é " + longWord);
        native.SetSel(1, 1);
        Equal(atLimit, core.GetSearchString(), "a word at the exact byte limit still seeds Find");
        native.SetSel(atLimit.Length + 1, atLimit.Length + 1);
        Equal("中文é", core.GetSearchString(), "Unicode on a long line keeps Scintilla word boundaries");
        core.SetText("xx" + new string('a', 4 * 1024 * 1024));
        foreach (var caret in new[] { 0L, native.Length / 2, native.Length })
        {
            native.SetSel(caret, caret);
            native.SetTargetRange(5, 2);
            native.TargetStartVirtualSpace = 3;
            using (native.AcquireUtf8Reader())
                Equal(string.Empty, core.GetSearchString(), "a multi-MiB word never seeds Find");
            Check(native.CurrentPos == caret && native.TargetStart == 5 && native.TargetEnd == 2 &&
                native.TargetStartVirtualSpace == 3, "A bounded seed probe preserves the caret and target.");
        }
        try
        {
            native.SetWordChars("x");
            native.SetSel(1, 1);
            Equal("xx", core.GetSearchString(), "the seed probe honors custom ASCII word characters");
        }
        finally { native.SetCharsDefault(); }
        core.SetText(new string('中', 128 * 1024));
        foreach (var caret in new[] { 0L, native.Length / 2, native.Length })
        {
            native.SetSel(caret, caret);
            Equal(string.Empty, core.GetSearchString(), "a long Unicode word never seeds Find");
        }
        await CheckNativeRegexBehaviorAsync(core);
    }

    private static async Task CheckNativeRegexBehaviorAsync(TextEditorCore core)
    {
        WriteDiagnostic("Native regex: UTF-8 gaps, Unicode, multiline and substitutions");
        var fixture = new WinUIEditor.EditorBaseControl();
        var editor = fixture.Editor;
        editor.EOLMode = WinUIEditor.EndOfLine.Cr;
        editor.SetText("abc");
        editor.SetSel(1, 2);
        var searchedRevision = editor.DocumentRevision;
        var searchedSelection = editor.SelectionRevision;
        foreach (var (pattern, expectedStatus) in new[] { ("b", WinUIEditor.EditorSearchStatus.Found),
            ("missing", WinUIEditor.EditorSearchStatus.NotFound), ("[", WinUIEditor.EditorSearchStatus.InvalidPattern) })
        {
            var snapshot = await editor.FindRegexAsync(pattern, true, 0, false, false, -1);
            Check(snapshot.Status == expectedStatus && snapshot.Revision == searchedRevision && snapshot.SelectionRevision == searchedSelection && searchedSelection != 0 &&
                editor.DocumentRevision == searchedRevision && editor.SelectionRevision == searchedSelection,
                "Native regex read results retain the searched document and selection revisions without changing selection");
        }
        const string counted = "start😀\0\rعربي中文end";
        editor.SetText(string.Empty);
        editor.AddText(Encoding.UTF8.GetByteCount(counted), counted);
        var found = await editor.FindRegexAsync("😀.\\n(?=عربي)", true, 0, false, false, -1);
        Check(found.Status == WinUIEditor.EditorSearchStatus.Found && found.Start == 5 && found.End == 11,
            "native regex uses Unicode scalars and counted byte offsets across NUL and CR");
        editor.SetText("a\rb");
        var newline = await editor.ReplaceRegexAsync("(a\\n)", true, "$1\\n", 0, false, true);
        Check(newline.Status == WinUIEditor.EditorSearchStatus.Found, "native regex newline replacement succeeds");
        Equal("a\r\rb", editor.GetText(editor.Length + 1), "captured logical LF does not collapse a following replacement LF");
        editor.Undo();
        Equal("a\rb", editor.GetText(editor.Length + 1), "native regex replacement is one undo action");
        foreach (var token in new[] { "$1", "${1}", "$&", "$0", "$+" })
        {
            editor.SetText("a\rb");
            var result = await editor.ReplaceRegexAsync("(\\n)", true, "\\r" + token, 0, false, true);
            Check(result.Status == WinUIEditor.EditorSearchStatus.Found, "newline capture token commits: " + token);
            Equal("a\r\rb", editor.GetText(editor.Length + 1), "literal CR preserves leading source newline: " + token);
        }
        editor.SetText("b");
        await editor.ReplaceRegexAsync("(a)?b", true, "\\r$1\\n", 0, false, true);
        Equal("\r\r", editor.GetText(editor.Length + 1), "empty substitution separates literal newline tokens");
        await editor.ReplaceRegexAsync("\\n+", true, "\\r\\n", 0, false, true);
        Equal("\r", editor.GetText(editor.Length + 1), "CRLF inside a single literal token still folds");
        foreach (var (source, pattern, replacement, expected) in new[] {
            ("a\rb", "a", "\\r$'", "\r\rb\rb"),
            ("\ra", "a", "\\r$`", "\r\r\r"),
            ("\rb", "b", "\\r$_", "\r\r\rb") })
        {
            editor.SetText(source);
            var result = await editor.ReplaceRegexAsync(pattern, true, replacement, 0, false, true);
            Check(result.Status == WinUIEditor.EditorSearchStatus.Found, "Source-range newline substitution commits");
            Equal(expected, editor.GetText(editor.Length + 1), "Prefix/suffix/entire-source tokens retain independent leading newlines");
        }

        editor.SetText("ab");
        var groups = await editor.ReplaceRegexAsync("(?<x>a)(b)", true, "$1-${x}-$2-$+-$10-${missing}", 0, false, true);
        Check(groups.Status == WinUIEditor.EditorSearchStatus.Found, "mixed native capture replacement succeeds");
        Equal("a-a-b-b-$10-${missing}", editor.GetText(editor.Length + 1), "ICU numbering and unknown reference literals are explicit");
        editor.SetText("abc");
        await editor.ReplaceRegexAsync("(b)", true, "$`|$'|$_|$&|$$|$0|${0}", 0, false, true);
        Equal("aa|c|abc|b|$|b|bc", editor.GetText(editor.Length + 1), "prefix suffix entire input and complete match tokens");
        editor.SetText("y");
        await editor.ReplaceRegexAsync("(x)?y", true, "$1-${1}-${missing}-${-$", 0, false, true);
        Equal("--${missing}-${-$", editor.GetText(editor.Length + 1), "unmatched captures empty and malformed tokens literal");
        editor.SetText("a1 a2");
        await editor.ReplaceRegexAsync("a(\\d)", true, "X", 0, true, true);
        Equal("X X", editor.GetText(editor.Length + 1), "native Replace All ignores navigation direction and origin");
        editor.SetText("b");
        await editor.ReplaceRegexAsync("(a)?b", true, "$+", 0, false, true);
        Equal(string.Empty, editor.GetText(editor.Length + 1), "last participating capture is empty when no declared capture participates");
        core.SetText("aa");
        core.SetTextSelectionPosition(0, 1);
        Check((await core.ReplaceAsync(new SearchContext("a", useRegex: true), string.Empty)).Status == WinUIEditor.EditorSearchStatus.Found,
            "single regex deletion commits");
        Equal("a", core.GetText(), "single regex deletion preserves remaining text");
        Equal("a", core.GetSelectedText(), "single regex deletion finds the next match at the replacement start");

        core.SetText("😀\rx");
        core.SetTextSelectionPosition(0, 0);
        var empty = new SearchContext("^|$", useRegex: true);
        foreach (var position in new[] { 0, 2, 3, 4, 0 })
        {
            Check((await core.FindAsync(empty)).Status == WinUIEditor.EditorSearchStatus.Found, "zero-width next progresses and wraps");
            core.GetTextSelectionPosition(out var start, out var end);
            Check(start == position && end == position, "zero-width navigation uses scalar boundaries");
        }
        core.SetText("a\rb");
        core.SetTextSelectionPosition(0, 0);
        var lineStart = new SearchContext("^", useRegex: true);
        foreach (var (previous, position) in new[] { (false, 0), (false, 2), (true, 0), (false, 2) })
        {
            Check((await core.FindAsync(lineStart, previous)).Status == WinUIEditor.EditorSearchStatus.Found,
                "Reversing zero-width search direction progresses from the current match.");
            core.GetTextSelectionPosition(out var start, out var end);
            Check(start == position && end == position,
                "Zero-width line-start Next/Next/Previous/Next visits 0, 2, 0, 2 without repeating the current empty match.");
        }
        core.SetText("");
        core.SetTextSelectionPosition(0, 0);
        Check((await core.FindAsync(empty)).Status == WinUIEditor.EditorSearchStatus.Found, "first empty-document match at caret");
        Check((await core.FindAsync(empty)).Status == WinUIEditor.EditorSearchStatus.NotFound, "wrap excludes the same sole empty match");
        core.SetTextSelectionPosition(0, 0);
        Check((await core.FindAsync(empty)).Status == WinUIEditor.EditorSearchStatus.Found, "explicit navigation resets empty-match identity");
        core.SetText("aaaa");
        core.SetTextSelectionPosition(2, 2);
        Check((await core.FindAsync(new SearchContext("a+", useRegex: true), true, true)).Status == WinUIEditor.EditorSearchStatus.NotFound,
            "previous search excludes a full-input match spanning the origin");

        editor.SetText("unchanged");
        var limited = await editor.FindRegexAsync(new string('a', (int)TextEditorCore.SearchPatternLimit + 1), true, 0, false, false, -1);
        Check(limited.Status == WinUIEditor.EditorSearchStatus.ResourceLimit, "bounded pattern reports a distinct resource limit");
        editor.SetText(new string('a', 4096) + "!");
        var timeout = await editor.FindRegexAsync("(a+)+$", true, 0, false, false, -1);
        Check(timeout.Status == WinUIEditor.EditorSearchStatus.TimedOut || timeout.Status == WinUIEditor.EditorSearchStatus.ResourceLimit,
            "adversarial regex has a typed execution or stack budget");
        editor.EmptyUndoBuffer();
        var canceled = editor.FindRegexAsync("(a+)+$", true, 0, false, false, -1);
        await Task.Delay(10);
        Check(editor.ReadOnly, "native search holds its stable-buffer lease while the UI remains responsive");
        editor.SelectAll();
        editor.UpperCase();
        editor.Clear();
        Check(!editor.CanUndo(), "internal undo groups are frozen with leased text");
        canceled.Cancel();
        try { await canceled; }
        catch (OperationCanceledException) { }
        Check(!editor.ReadOnly, "canceled regex unwinds its native read lease before completion");
        using (var cancellation = new System.Threading.CancellationTokenSource())
        {
            await core.LoadTextAsync(new string('a', 4096) + "!");
            var pending = core.FindAsync(new SearchContext("(a+)+$", useRegex: true),
                cancellationToken: cancellation.Token);
            cancellation.Cancel();
            try { await pending; }
            catch (OperationCanceledException) { }
            Check(!((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor.ReadOnly,
                "managed cancellation awaits native cleanup before releasing admission");
        }
        foreach (var literal in new[] { false, true })
        {
            using var cancellation = new System.Threading.CancellationTokenSource();
            var retiringCore = new TextEditorCore();
            await retiringCore.LoadTextAsync(new string('a', 4096) + "!");
            var retiringEditor = ((WinUIEditor.EditorBaseControl)((Grid)retiringCore.Content).Children[0]).Editor;
            var retiringSearch = literal
                ? retiringCore.ReplaceAllAsync(new SearchContext("!", matchCase: true), "?", cancellation.Token)
                : retiringCore.FindAsync(new SearchContext("(a+)+$", useRegex: true), cancellationToken: cancellation.Token);
            if (literal) Check(!retiringSearch.IsCompleted && retiringEditor.ReadOnly,
                "Literal replacement must yield with the native read lease held.");
            retiringCore.Dispose();
            cancellation.Cancel();
            try
            {
                var outcome = await retiringSearch;
                if (literal) Check(outcome.Status != WinUIEditor.EditorSearchStatus.Found,
                    "A disposed editor cannot publish a pending literal replacement.");
            }
            catch (OperationCanceledException) { }
            Check(!retiringEditor.ReadOnly, "disposing the managed adapter during search retains and drains its native owner");
        }

        WriteDiagnostic("Native regex: atomic publication rejection and staged recovery journal");
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("regex-journal-" + Guid.NewGuid().ToString("N"));
        var file = await folder.CreateFileAsync("active.npj");
        const string baseline = "cat cat\r😀";
        editor.SetText(baseline);
        editor.EmptyUndoBuffer();
        editor.SetSavePoint();
        editor.StartJournal(file.Path, 0);
        try
        {
            var rejectedOperation = editor.ReplaceRegexAsync("cat", true, "dog", 0, false, true);
            editor.SetSel(1, 1);
            var rejected = await rejectedOperation;
            Check(rejected.Status == WinUIEditor.EditorSearchStatus.Stale, "navigation rejects stale prepared publication before commit");
            Equal(baseline, editor.GetText(editor.Length + 1), "rejected publication leaves every byte unchanged");
            Check(editor.DocumentSequence == 0 && !editor.CanUndo() && !editor.ReadOnly,
                "rejected publication restores undo savepoint journal sequence and mutation admission");
            var attemptedReentrantEdit = false;
            Windows.Foundation.IAsyncOperation<WinUIEditor.EditorSearchResult> committing = null;
            WinUIEditor.ModifiedHandler reentrant = (sender, args) =>
            {
                if ((args.ModificationType & (int)(WinUIEditor.ModificationFlags.BeforeDelete | WinUIEditor.ModificationFlags.InsertText)) == 0) return;
                attemptedReentrantEdit = true;
                sender.PasteText("must not enter a journal preparation");
                if ((args.ModificationType & (int)WinUIEditor.ModificationFlags.InsertText) != 0) committing.Cancel();
            };
            editor.Modified += reentrant;
            committing = editor.ReplaceRegexAsync("cat", true, "dog", 0, false, true);
            var committed = await committing;
            editor.Modified -= reentrant;
            Check(attemptedReentrantEdit && committed.Status == WinUIEditor.EditorSearchStatus.Found && editor.DocumentSequence == 1,
                "late cancellation preserves committed replacement and exactly one journal operation");
            Equal("dog dog\r😀", editor.GetText(editor.Length + 1), "reentrant edits remain blocked through journal Commit");
            using (var checkpoint = editor.AcquireJournalCheckpoint())
            {
                await checkpoint.FlushAsync();
                var recoveredFixture = new WinUIEditor.EditorBaseControl();
                var recovered = recoveredFixture.Editor;
                using (var stream = await CreateUtf8StreamAsync(Encoding.UTF8.GetBytes(baseline)))
                using (var input = stream.GetInputStreamAt(0))
                    await recovered.RestoreUtf8Async(input, (ulong)Encoding.UTF8.GetByteCount(baseline), checkpoint);
                Equal("dog dog\r😀", recovered.GetText(recovered.Length + 1), "Abort then Commit replay reconstructs the exact replacement");
                GC.KeepAlive(recoveredFixture);
            }
            editor.Undo();
            Equal(baseline, editor.GetText(editor.Length + 1), "journaled replacement supports one-step undo after an aborted candidate");
        }
        finally
        {
            await editor.StopJournalAsync();
            await folder.DeleteAsync(StorageDeleteOption.PermanentDelete);
            GC.KeepAlive(fixture);
        }
    }

#if DEBUG
    // These private opcodes are implemented only in native Debug builds. They
    // exercise the actual control and its document lease counter without a new ABI.
    private const int FinalizeNativeControl = 0x4E500003;
    private const int FinalizedNativeDocumentLength = 0x4E500004;
    private const int ConcurrentNativeReadLeaseRelease = 0x4E500005;
    private const int NotifyFinalizedNativeFocus = 0x4E500006;

    private static async Task CheckNativeStaleLoadAsync()
    {
        foreach (var changeAttachment in new[] { false, true })
        {
            var view = new WinUIEditor.EditorBaseControl();
            var native = view.Editor;
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("original")))
            using (var input = seed.AsInputStream())
                await native.LoadUtf8Async(input, (ulong)seed.Length, false);
            Check((native.DocumentOptions & WinUIEditor.DocumentOption.StylesNone) != 0,
                "The stale replacement starts with optional plain-text styles");
            using var backend = new FinalizationReadStream(Encoding.UTF8.GetBytes("replacement 😀"));
            using var heldInput = backend.AsInputStream();
            var loading = native.LoadUtf8Async(heldInput, (ulong)backend.Length, true).AsTask();
            try
            {
                await backend.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (changeAttachment) native.DocPointer = 0;
                else native.CodePage = 0;
                var expectedText = native.GetText(native.Length);
                var expectedOptions = native.DocumentOptions;
                var expectedRevision = native.DocumentRevision;
                var expectedUndo = native.CanUndo();
                if (changeAttachment)
                    Check((expectedOptions & WinUIEditor.DocumentOption.StylesNone) == 0,
                        "A fresh generic attachment retains mandatory style storage before stale publication");
                backend.Release.TrySetResult();
                var refused = false;
                try { await loading.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { refused = true; }
                Check(refused && native.GetText(native.Length) == expectedText && native.DocumentRevision == expectedRevision &&
                    native.DocumentOptions == expectedOptions && native.CanUndo() == expectedUndo && native.CodePage == (changeAttachment ? 65001 : 0),
                    "Undo-preserving load rejects a changed attachment or code page with text, styles and undo intact");
            }
            finally
            {
                backend.Release.TrySetResult();
                try { await loading.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception error) when (error.HResult == unchecked((int)0x8000000e)) { }
                native.PrivateLexerCall(FinalizeNativeControl, 0);
                GC.KeepAlive(view);
            }
        }
    }

    private static async Task CheckNativeFinalizedLoadAsync()
    {
        foreach (var preserveUndo in new[] { false, true })
        {
            var view = new WinUIEditor.EditorBaseControl();
            var native = view.Editor;
            native.CodePage = 65001;
            native.SetText("original");
            using var backend = new FinalizationReadStream(Encoding.UTF8.GetBytes("replacement document"));
            using var input = backend.AsInputStream();
            var loading = native.LoadUtf8Async(input, (ulong)backend.Length, preserveUndo).AsTask();
            var refused = false;
            try
            {
                await backend.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                native.PrivateLexerCall(FinalizeNativeControl, 0);
                backend.Release.TrySetResult();
                try { await loading.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception error) when (error.HResult == ObjectClosed || error is OperationCanceledException)
                {
                    refused = true;
                }
                Check(refused, "a blocked native load rejects publication after control finalization");
                Check(native.PrivateLexerCall(FinalizedNativeDocumentLength, 0) == 8,
                    "a finalized load preserves the original native document");
                Check(native.PrivateLexerCall(NotifyFinalizedNativeFocus, 0) == 1,
                    "late focus and selection callbacks are harmless after native finalization");
                native.PrivateLexerCall(FinalizeNativeControl, 0);

                var rejectedRead = false;
                try { native.ReadUtf8Range(0, 4); }
                catch (Exception error) when (error.HResult == ObjectClosed) { rejectedRead = true; }
                Check(rejectedRead, "a finalized native control rejects range readers");
                var rejectedLease = false;
                try { using var lateReader = native.AcquireUtf8Reader(); }
                catch (Exception error) when (error.HResult == ObjectClosed) { rejectedLease = true; }
                Check(rejectedLease, "a finalized native control rejects new document leases");
                using var lateBackend = new MemoryStream(Encoding.UTF8.GetBytes("late"));
                using var lateInput = lateBackend.AsInputStream();
                var rejectedLoad = false;
                try { await native.LoadUtf8Async(lateInput, 4, preserveUndo); }
                catch (Exception error) when (error.HResult == ObjectClosed) { rejectedLoad = true; }
                Check(rejectedLoad, "a finalized native control rejects new loads");
            }
            finally
            {
                backend.Release.TrySetResult();
                try { await loading.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception error) when (error.HResult == ObjectClosed || error is OperationCanceledException) { }
                GC.KeepAlive(view);
            }
        }
    }

    private static async Task CheckNativeFinalizedJournalPreparationAsync()
    {
        var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
            "finalized-native-journal-" + Guid.NewGuid().ToString("N"));
        foreach (var import in new[] { false, true })
        {
            var scenario = import ? "import" : "rotate";
            var sourceFile = await folder.CreateFileAsync(scenario + "-source.npj");
            var preparedFile = await folder.CreateFileAsync(scenario + "-prepared.npj");
            var sourceView = new WinUIEditor.EditorBaseControl();
            var source = sourceView.Editor;
            source.CodePage = 65001;
            source.SetText("journal baseline");
            source.StartJournal(sourceFile.Path, 0);
            var targetView = import ? new WinUIEditor.EditorBaseControl() : sourceView;
            var target = targetView.Editor;
            try
            {
                using var checkpoint = source.AcquireJournalCheckpoint();
                await checkpoint.FlushAsync();
                if (import)
                {
                    target.CodePage = 65001;
                    target.SetText("journal baseline");
                }
                var preparation = import
                    ? target.StartJournalFromCheckpointAsync(preparedFile.Path, checkpoint)
                    : target.RotateJournalAsync(preparedFile.Path, checkpoint.CommittedSequence);
                // Both paths first suspend on resume_background. Staying in this
                // UI turn finalizes the target before its owner continuation runs.
                target.PrivateLexerCall(FinalizeNativeControl, 0);
                var rejected = false;
                try { await preparation.AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception error) when (error.HResult == ObjectClosed || error is OperationCanceledException)
                {
                    rejected = true;
                }
                Check(rejected, $"finalized journal {scenario} rejects native publication");
                using (var exclusive = await OpenPreparedJournalExclusivelyAsync(preparedFile.Path, scenario))
                {
                    var magic = new byte[8];
                    exclusive.ReadExactly(magic);
                    Check(exclusive.Length == 48 && Encoding.ASCII.GetString(magic) == "NPJRNL02",
                        $"finalized journal {scenario} prepared a real journal header before releasing its writer");
                }
                File.Delete(preparedFile.Path);
                Check(!File.Exists(preparedFile.Path), $"finalized journal {scenario} releases its prepared file for deletion");
            }
            finally
            {
                await source.StopJournalAsync();
                if (import) await target.StopJournalAsync();
                GC.KeepAlive(sourceView);
                GC.KeepAlive(targetView);
            }
        }
        await folder.DeleteAsync(StorageDeleteOption.PermanentDelete);
    }

    private static async Task<FileStream> OpenPreparedJournalExclusivelyAsync(string path, string scenario)
    {
        const int sharingViolation = unchecked((int)0x80070020);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (error.HResult == sharingViolation)
            {
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(5))
                    throw new InvalidOperationException(
                        $"Finalized journal {scenario} left its unadopted native writer holding the prepared file.", error);
                await Task.Delay(10);
            }
        }
    }

    private static void CheckConcurrentNativeReadLeaseRelease()
    {
        var view = new WinUIEditor.EditorBaseControl();
        var native = view.Editor;
        native.CodePage = 65001;
        native.SetText("leased document");
        foreach (var originallyReadOnly in new[] { false, true })
        {
            native.ReadOnly = originallyReadOnly;
            using (var first = native.AcquireUtf8Reader())
            {
                using (var second = native.AcquireUtf8Reader())
                    Check(native.ReadOnly, "overlapping native readers retain read-only admission");
                Check(native.ReadOnly, "releasing one native reader keeps the remaining lease");
            }
            Check(native.ReadOnly == originallyReadOnly, "the last native reader restores the original read-only setting");
            Check(native.PrivateLexerCall(ConcurrentNativeReadLeaseRelease, 0) == 16384,
                "concurrent releases update the actual native control lease counter without losing decrements");
            Check(native.ReadOnly == originallyReadOnly,
                "concurrent native cleanup restores the original read-only setting");
        }
        native.ReadOnly = false;
        native.AppendText(1, "!");
        Check(native.GetText(native.Length + 1) == "leased document!",
            "concurrent cleanup restores native document mutation admission");
        GC.KeepAlive(view);
    }

    private sealed partial class FinalizationReadStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
            System.Threading.CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            return await base.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override async System.Threading.Tasks.ValueTask<int> ReadAsync(Memory<byte> buffer,
            System.Threading.CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task;
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
#endif

    // NotepadsDialog takes its theme from the app setting, while the application theme follows Windows.
    // The host's App.xaml copies the app's dialog and hyperlink resources; each must follow the dialog's theme.
    private static async Task CheckDialogThemeResourcesAsync()
    {
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            // Native AOT needs WinRT casts for objects the framework creates.
            var probes = WinRT.CastExtensions.As<StackPanel>(Windows.UI.Xaml.Markup.XamlReader.Load(
                "<StackPanel xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
                "<Border Background='{ThemeResource HyperlinkForegroundPointerOver}'/>" +
                "<Border Background='{ThemeResource HyperlinkForegroundPressed}'/></StackPanel>"));
            var dialog = new ContentDialog { RequestedTheme = theme, Content = probes, CloseButtonText = "Close" };
            var shown = dialog.ShowAsync().AsTask();
            // Opened can precede the template, so wait for the template's background element.
            Border element = null;
            for (var attempt = 0; element == null && attempt < 250; attempt++)
            {
                await Task.Delay(20);
                element = FindNamedDescendant<Border>(dialog, "BackgroundElement");
            }
            static Windows.UI.Color? ColorOf(object border) =>
                border == null ? null : WinRT.CastExtensions.As<SolidColorBrush>(WinRT.CastExtensions.As<Border>(border).Background).Color;
            var background = ColorOf(element);
            var pointerOver = ColorOf(probes.Children[0]);
            var pressed = ColorOf(probes.Children[1]);
            dialog.Hide();
            await shown;
            var ink = theme == ElementTheme.Light ? (byte)0 : (byte)255;
            Check(background == (theme == ElementTheme.Light ? Windows.UI.Colors.White : Windows.UI.Color.FromArgb(255, 16, 16, 16)) &&
                pointerOver == Windows.UI.Color.FromArgb(0x99, ink, ink, ink) && pressed == Windows.UI.Color.FromArgb(0x66, ink, ink, ink),
                $"a {theme} dialog under the {Application.Current.RequestedTheme} application theme uses its own theme's background " +
                $"and hyperlink colors (background {background}, pointer over {pointerOver}, pressed {pressed})");
        }
    }

    private static T FindNamedDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement element && element.Name == name)
                return WinRT.CastExtensions.As<T>(element);
            var nested = FindNamedDescendant<T>(child, name);
            if (nested != null) return nested;
        }
        return null;
    }
}
