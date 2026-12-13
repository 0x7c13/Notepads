// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.TextEditor;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Automation.Provider;
using Windows.UI.Xaml.Automation.Text;
using Windows.UI.Xaml.Controls;
using static NotepadsEditorTests.EditorTestLayout;

namespace NotepadsEditorTests;

internal static class AutomationNavigationTests
{
    public static async Task RunAsync(StringBuilder log, TextEditorCore core)
    {
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(view);
        var provider = (ITextProvider)peer.GetPattern(PatternInterface.Text);
        var standardEditType = new TextBoxAutomationPeer(new TextBox()).GetLocalizedControlType();
        Check(!string.IsNullOrEmpty(standardEditType) && peer.GetLocalizedControlType() == standardEditType,
            "editor uses the platform's localized Edit control type");
        var width = core.Width;
        var wrapping = core.TextWrapping;
        try
        {
            await CheckPointGeometryAsync();
            await CheckSignedPointEdgesAsync();
            await CheckFoldedVisibleRangesAsync();
            core.TextWrapping = TextWrapping.NoWrap;
            await core.LoadTextAsync(string.Empty);
            CheckUnits(core, native, provider, TextUnit.Word, ["  ", "alpha,\t", "beta  ", "你好 😀 ", "end "]);
            CheckUnits(core, native, provider, TextUnit.Word, ["😀,\t\r "]);
            CheckUnits(core, native, provider, TextUnit.Word, ["hello"]);
            CheckUnits(core, native, provider, TextUnit.Line, ["alpha\r", "\r", "你好 😀\r", "end"]);
            CheckUnits(core, native, provider, TextUnit.Line, ["alpha\r", "\r"]);
            CheckUnits(core, native, provider, TextUnit.Paragraph, ["alpha\r", "\r", "你好 😀\r", "end"]);
            CheckNormalization(core, native, provider);
            CheckFallbacks(core, provider);
            CheckEmpty(core, provider);
            CheckStaleOffset(core, provider);
            CheckStaleReads(core, provider);
            CheckStaleActions(core, native, provider);
            CheckRangeIdentity(core, provider);
            CheckRawLineEndings(core, native, provider);
            CheckTextSearch(core, native, provider);
            CheckLegacyTextSearch();
            CheckByteBoundaries(core, native, provider);
            CheckCurrentLineBounds();
            CheckDetachedDocumentCreation(core, native);
            await CheckImmediateWrappingAsync(core, native, provider);
            await CheckPendingSyntaxWrappingAsync(core, native, provider);

            core.TextWrapping = TextWrapping.Wrap;
            foreach (var testWidth in new[] { 220.0, 420.0 })
            {
                var text = string.Concat(System.Linq.Enumerable.Repeat("alpha 你好 😀 beta, ", 15)) + "\r\rfinal";
                await AfterPaintAsync(native, () =>
                {
                    core.Width = testWidth;
                    core.SetText(text);
                    core.UpdateLayout();
                });
                Check(native.WrapCount(0) > 1, "fixture has wrapped visual lines");

                // The oracle is rendered character Y coordinates, independent
                // of the provider's layout-range implementation.
                var boundaries = new List<long> { 0 };
                var previousY = native.PointYFromPosition(0);
                for (long position = native.PositionAfter(0); position < native.Length; position = native.PositionAfter(position))
                {
                    var y = native.PointYFromPosition(position);
                    if (y != previousY) boundaries.Add(position);
                    previousY = y;
                }
                boundaries.Add(native.Length);
                var bytes = Encoding.UTF8.GetBytes(text);
                var units = new string[boundaries.Count - 1];
                for (var i = 0; i < units.Length; ++i)
                    units[i] = Encoding.UTF8.GetString(bytes, (int)boundaries[i], (int)(boundaries[i + 1] - boundaries[i]));
                CheckPartition(native, provider, TextUnit.Line, units);

                var paragraph = At(provider, 2);
                paragraph.ExpandToEnclosingUnit(TextUnit.Paragraph);
                Equal(text[..(text.IndexOf('\r') + 1)], paragraph.GetText(-1), "paragraph remains a complete logical line when wrapped");
                var firstLine = At(provider, 2);
                firstLine.ExpandToEnclosingUnit(TextUnit.Line);
                Check(firstLine.GetText(-1).Length < paragraph.GetText(-1).Length, "visual line is smaller than its logical paragraph");
            }
        }
        finally
        {
            core.Width = width;
            core.TextWrapping = wrapping;
            core.UpdateLayout();
        }
        log.AppendLine("PASS: UIA word, visual-line and paragraph navigation, trailing separators, Unicode, empty/EOF boundaries, normalization, endpoint crossing, supported-unit fallback, wrapped layout, bounded text search and unchanged editor state.");
    }

    private static async Task CheckFoldedVisibleRangesAsync()
    {
        using var core = new TextEditorCore { Width = 240, Height = 120, IsHitTestVisible = false };
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        var provider = (ITextProvider)FrameworkElementAutomationPeer.CreatePeerForElement(view).GetPattern(PatternInterface.Text);
        var host = Window.Current.Content as Panel;
        Check(host != null, "The folded visible-range fixture has a real panel host");
        try
        {
            host.Children.Add(core);
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                "The folded visible-range fixture actually loads");
            foreach (var hidden in new[] { 2, 20000 })
            {
                await AfterPaintAsync(native, () =>
                {
                    core.SetText("first\r" + string.Concat(Enumerable.Repeat("hidden\r", hidden)) + "last");
                    native.HideLines(1, hidden);
                    core.UpdateLayout();
                });
                Check(!native.GetLineVisible(1) && native.VisibleFromDocLine(hidden + 1) == 1,
                    "The real contraction state folds the complete physical-line span into one display transition");
                var ranges = provider.GetVisibleRanges();
                Check(ranges is { Length: 2 } && ranges[0].GetText(-1) == "first" && ranges[1].GetText(-1) == "last",
                    "UIA visible ranges exclude every folded row and allocate only the two actual visible document ranges");
            }
        }
        finally { host.Children.Remove(core); }
    }

    private static async Task CheckSignedPointEdgesAsync()
    {
        using var core = new TextEditorCore { Width = 300, Height = 90, IsHitTestVisible = false, TextWrapping = TextWrapping.NoWrap };
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        var native = view.Editor;
        var provider = (ITextProvider)FrameworkElementAutomationPeer.CreatePeerForElement(view).GetPattern(PatternInterface.Text);
        var host = Window.Current.Content as Panel;
        Check(host != null, "The signed-point regression has a real panel host");
        try
        {
            host.Children.Add(core);
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                "The signed-point editor is actually arranged before querying its geometry");
            // Compare the ordinary layout with the unwrapped line-origin path
            // before a paint or hit test can warm the long line.
            double[] reference = null;
            foreach (var size in new[] { 65535, 65536, 4 * 1024 * 1024 })
            {
                core.SetText(new string('x', size));
                native.SetSel(0, 0);
                native.XOffset = 0;
                At(provider, 0).GetBoundingRectangles(out var origin);
                Check(origin is { Length: 4 } && (reference == null || origin.SequenceEqual(reference)),
                    $"The unwrapped LTR caret at byte zero must have the same screen bounds at {size} bytes.");
                reference = origin;
            }
            foreach (var fixture in new[] { (Text: "abcdef", Rtl: false), (Text: "abc אבג def", Rtl: false), (Text: "אבג", Rtl: true) })
            {
                await AfterPaintAsync(native, () =>
                {
                    core.RightToLeftReadingOrder = fixture.Rtl;
                    core.SetText(fixture.Text);
                    native.SetSel(0, 0);
                    native.GotoPos(0);
                    core.UpdateLayout();
                });
                Check(native.Bidirectional == (fixture.Rtl ? WinUIEditor.Bidirectional.R2l : WinUIEditor.Bidirectional.L2r),
                    "The signed-point fixture reaches the real native paragraph direction");
                var state = (native.DocumentRevision, native.SelectionRevision, native.CurrentPos, native.Anchor);
                var leftPosition = fixture.Rtl ? native.Length : 0;
                var rightPosition = fixture.Rtl ? 0 : native.Length;
                var leftCharacter = fixture.Rtl ? Encoding.UTF8.GetByteCount(fixture.Text[..^1]) : 0;
                var rightCharacter = fixture.Rtl ? 0 : Encoding.UTF8.GetByteCount(fixture.Text[..^1]);
                var y = native.PointYFromPosition(0) + native.TextHeight(0) / 2;
                foreach (var x in new[] { -1, -37, -4096, int.MinValue })
                {
                    var actualPosition = native.PositionFromPoint(x, y);
                    var actualCharacter = native.CharPositionFromPoint(x, y);
                    var correct = actualPosition == leftPosition && actualCharacter == leftCharacter;
                    Check(correct,
                        "Negative native X resolves the physical left edge in caret and character modes: " + fixture.Text + "; x=" + x +
                        (correct ? string.Empty : FailureDetails(x, y, actualPosition, actualCharacter, leftPosition, leftCharacter, state)));
                    Check(native.PositionFromPointClose(x, y) == -1 && native.CharPositionFromPointClose(x, y) == -1,
                        "Close point queries still reject points outside the native viewport");
                }
                Check(native.PositionFromPoint(1_000_000, y) == rightPosition && native.CharPositionFromPoint(1_000_000, y) == rightCharacter,
                    "A genuinely positive far-right point reaches the opposite visual edge");
                var first = native.PointXFromPosition(0);
                var following = native.PointXFromPosition(native.PositionAfter(0));
                var normal = (int)(first + (following - first) / 4.0);
                Check(native.PositionFromPoint(normal, y) == 0 && native.CharPositionFromPoint(normal, y) == 0 &&
                    native.PositionFromPointClose(normal, y) == 0 && native.CharPositionFromPointClose(normal, y) == 0,
                    "Ordinary positive glyph geometry retains its leading caret and character");

                provider.DocumentRange.GetBoundingRectangles(out var visible);
                At(provider, 0, 1).GetBoundingRectangles(out var firstGlyph);
                Check(visible is { Length: >= 4 } && firstGlyph is { Length: >= 4 } && firstGlyph[2] > 0 && firstGlyph[3] > 0,
                    "UIA signed-point expectations use actual visible glyph rectangles");
                var left = Enumerable.Range(0, visible.Length / 4).Min(index => visible[index * 4]);
                var right = Enumerable.Range(0, visible.Length / 4).Max(index => visible[index * 4] + visible[index * 4 + 2]);
                var rootY = firstGlyph[1] + firstGlyph[3] / 2;
                var leftRange = provider.RangeFromPoint(new Windows.Foundation.Point(left - 4096, rootY));
                var rightRange = provider.RangeFromPoint(new Windows.Foundation.Point(right + 4096, rootY));
                Check(leftRange != null && leftRange.Compare(At(provider, fixture.Rtl ? fixture.Text.Length : 0)) &&
                    rightRange != null && rightRange.Compare(At(provider, fixture.Rtl ? 0 : fixture.Text.Length)),
                    "UIA negative local X returns the nearest visible left caret rather than the far-right caret");
                var normalRootX = firstGlyph[0] + firstGlyph[2] * (fixture.Rtl ? 0.75 : 0.25);
                var normalRange = provider.RangeFromPoint(new Windows.Foundation.Point(normalRootX, rootY));
                Check(normalRange != null && normalRange.Compare(At(provider, 0)),
                    "An ordinary UIA point agrees with the rendered first glyph's leading caret");
                Check(state == (native.DocumentRevision, native.SelectionRevision, native.CurrentPos, native.Anchor),
                    "Native/UIA signed-point queries preserve document and selection state");
            }
            string FailureDetails(int x, int y, long actualPosition, long actualCharacter, long expectedPosition, long expectedCharacter,
                (ulong Document, ulong Selection, long Caret, long Anchor) before)
            {
                // These observations run only after a failed query; geometry getters
                // must not prime layout before the point behavior under diagnosis.
                return string.Concat(
                    FormattableString.Invariant($"; actualPosition={actualPosition}; actualCharacter={actualCharacter}; expectedPosition={expectedPosition}; expectedCharacter={expectedCharacter}; "),
                    FormattableString.Invariant($"y={y}; textHeight={native.TextHeight(0)}; bidi={native.Bidirectional}; xOffset={native.XOffset}; firstVisible={native.FirstVisibleLine}; scrollWidth={native.ScrollWidth}; codePage={native.CodePage}; "),
                    FormattableString.Invariant($"nativeFont0={native.StyleGetFont(0)}; nativeSize0={native.StyleGetSizeFractional(0)}; nativeFontDefault={native.StyleGetFont(32)}; nativeSizeDefault={native.StyleGetSizeFractional(32)}; "),
                    FormattableString.Invariant($"hostFont={core.FontFamily?.Source}; hostSize={core.FontSize}; dpi={view.XamlRoot?.RasterizationScale}; view={view.ActualWidth}x{view.ActualHeight}; core={core.ActualWidth}x{core.ActualHeight}; "),
                    FormattableString.Invariant($"marginLeft={native.MarginLeft}; marginRight={native.MarginRight}; gutters={native.GetMarginWidthN(0)},{native.GetMarginWidthN(1)},{native.GetMarginWidthN(2)},{native.GetMarginWidthN(3)},{native.GetMarginWidthN(4)}; "),
                    FormattableString.Invariant($"xStartAfterFailure={native.PointXFromPosition(0)}; xEndAfterFailure={native.PointXFromPosition(native.Length)}; length={native.Length}; stateBefore={before}; "),
                    FormattableString.Invariant($"stateAfter=({native.DocumentRevision},{native.SelectionRevision},{native.CurrentPos},{native.Anchor}); wrap={core.TextWrapping}"));
            }
        }
        finally { host.Children.Remove(core); }
    }

    private static async Task CheckPointGeometryAsync()
    {
        using var detached = new TextEditorCore { Width = 180, Height = 80, IsHitTestVisible = false };
        var view = (WinUIEditor.EditorBaseControl)((Grid)detached.Content).Children[0];
        var provider = (ITextProvider)FrameworkElementAutomationPeer.CreatePeerForElement(view).GetPattern(PatternInterface.Text);
        Check(!view.IsLoaded && provider.RangeFromPoint(new Windows.Foundation.Point(0, 0)) == null && view.GutterBounds.Width == 0,
            "A never-loaded owner with unset DPI exposes no point or gutter geometry");
        var host = Window.Current.Content as Panel;
        Check(host != null, "The UIA geometry fixture has an actual panel host");
        try
        {
            host.Children.Add(detached);
            await NotepadsWorkspaceTests.WorkspaceTestUI.UntilAsync(() => view.IsLoaded && view.ActualWidth > 0 && view.ActualHeight > 0,
                "The UIA geometry fixture actually loads before detachment");
            string State(string stage) => $" (stage={stage}, loaded={view.IsLoaded}, width={view.ActualWidth}, height={view.ActualHeight})";
            Check(provider.RangeFromPoint(new Windows.Foundation.Point(0, 0)) != null,
                "A loaded and arranged fixture has usable ordinary point geometry" + State("ordinary"));
            await AfterPaintAsync(view.Editor, () => detached.SetText("visible geometry"));
            var liveRange = provider.DocumentRange;
            liveRange.GetBoundingRectangles(out var liveBounds);
            Check(provider.GetVisibleRanges() is { Length: > 0 } && liveBounds is { Length: > 0 },
                "Ancestor visibility regression first proves actual visible text geometry");
            detached.Visibility = Visibility.Collapsed;
            liveRange.GetBoundingRectangles(out var hiddenBounds);
            Check(view.Visibility == Visibility.Visible && view.IsLoaded &&
                (provider.GetVisibleRanges()?.Length ?? 0) == 0 && (hiddenBounds?.Length ?? 0) == 0 &&
                provider.RangeFromPoint(new Windows.Foundation.Point(0, 0)) == null,
                "A visible loaded editor inside a collapsed ancestor exposes no visible text or point geometry");
            detached.Visibility = Visibility.Visible;
            var nonFiniteCase = 0;
            foreach (var point in new[] { new Windows.Foundation.Point(double.NaN, 0), new Windows.Foundation.Point(0, double.NaN),
                new Windows.Foundation.Point(double.PositiveInfinity, 0), new Windows.Foundation.Point(0, double.NegativeInfinity) })
                Check(provider.RangeFromPoint(point) == null,
                    "Non-finite UIA points have no usable geometry" + State("nonfinite-" + nonFiniteCase++));
            var finiteCase = 0;
            foreach (var point in new[] { new Windows.Foundation.Point(1e20, 1e20), new Windows.Foundation.Point(-1e20, -1e20) })
                Check(provider.RangeFromPoint(point) != null,
                    "Finite UIA points beyond int32 coordinates still resolve the nearest caret safely" + State("finite-" + finiteCase++));
            view.RenderTransform = new Windows.UI.Xaml.Media.ScaleTransform { ScaleX = 0, ScaleY = 1 };
            Check(provider.RangeFromPoint(new Windows.Foundation.Point(0, 0)) == null,
                "A non-invertible loaded visual transform exposes no point range");
            view.RenderTransform = null;
            view.RenderTransform = new Windows.UI.Xaml.Media.ScaleTransform { ScaleX = 1e38, ScaleY = 1 };
            liveRange.GetBoundingRectangles(out var extremeBounds);
            Check(extremeBounds == null || extremeBounds.All(double.IsFinite),
                "A public overflowing visual transform cannot publish non-finite UIA rectangle coordinates");
            view.RenderTransform = null;
            var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler handler = (_, _) => unloaded.TrySetResult();
            view.Unloaded += handler;
            try
            {
                host.Children.Remove(detached);
                await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { view.Unloaded -= handler; }
            Check(!view.IsLoaded && provider.RangeFromPoint(new Windows.Foundation.Point(0, 0)) == null && view.GutterBounds.Width == 0,
                "An actually detached owner exposes no stale point or gutter geometry");
        }
        finally { host.Children.Remove(detached); }
    }

    private static void CheckDetachedDocumentCreation(TextEditorCore core, WinUIEditor.Editor native)
    {
        core.SetText("first\rsecond\rthird\rlast");
        native.HideLines(1, 2);
        native.SetSel(2, 4);
        var state = (native.VisibleFromDocLine(3), native.CurrentPos, native.Anchor, native.DocumentRevision, native.SelectionRevision);
        Check(!native.GetLineVisible(1) && !native.GetLineVisible(2), "Detached document regression starts with real hidden source lines");
        ulong document = 0;
        try
        {
            document = native.CreateDocument(0, (WinUIEditor.DocumentOption)0);
            Check(document != 0 && !native.GetLineVisible(1) && !native.GetLineVisible(2) &&
                state == (native.VisibleFromDocLine(3), native.CurrentPos, native.Anchor, native.DocumentRevision, native.SelectionRevision) &&
                core.GetText() == "first\rsecond\rthird\rlast",
                "Creating an unattached document preserves the active document, contraction state and selection");
        }
        finally
        {
            if (document != 0) native.ReleaseDocument(document);
            native.ShowLines(1, 2);
        }
    }

    private static void CheckCurrentLineBounds()
    {
        using var core = new TextEditorCore();
        var native = ((WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0]).Editor;
        native.SetText("before\r\n你好😀\r\nlast");
        native.GotoPos(native.PositionFromLine(1));
        foreach (var (length, expected) in new[] { (0, ""), (1, ""), (2, ""), (3, "你"), (4, "你"),
            (5, "你"), (6, "你好"), (7, "你好"), (8, "你好"), (9, "你好"), (10, "你好😀"),
            (11, "你好😀\r"), (12, "你好😀\r\n"), (int.MaxValue, "你好😀\r\n") })
            Equal(expected, native.GetCurLine(length), "A counted current-line string keeps complete UTF8 scalars and its line terminator");
        native.ClearAll();
        native.CodePage = 932;
        var bytes = new byte[] { 0x82, 0xa0, 0x82, 0xa2, 13, 10 };
        native.AddTextFromBuffer(bytes.Length, bytes.AsBuffer());
        native.SetSel(0, 0);
        foreach (var (length, expected) in new[] { (1, ""), (2, "あ"), (3, "あ"), (4, "あい"), (5, "あい\r"), (6, "あい\r\n") })
            Equal(expected, native.GetCurLine(length), "A counted current-line string keeps complete DBCS characters");
        var raw = new byte[4];
        native.GetCurLineWriteBuffer(3, raw.AsBuffer());
        Check(raw.Take(3).SequenceEqual(bytes.Take(3)),
            "The byte-buffer current-line API retains its counted byte-oriented behavior");
    }

    private static void CheckTextSearch(TextEditorCore core, WinUIEditor.Editor native, ITextProvider provider)
    {
        const string text = "first Äpfel 中文 😀\rsecond äPFEL 中文 😀\rliteral a.b\0tail";
        core.SetText(text);
        native.SetSel(2, 5);
        native.TargetStart = 3;
        native.TargetEnd = 7;
        native.SearchFlags = WinUIEditor.FindOption.WholeWord | WinUIEditor.FindOption.RegExp;
        var state = (native.CurrentPos, native.Anchor, native.TargetStart, native.TargetEnd,
            native.SearchFlags, native.FirstVisibleLine, native.XOffset, native.CanUndo(), native.Modify);
        var document = provider.DocumentRange;
        var unchanged = document.Clone();

        Match(document, "Äpfel", false, false, "Äpfel", text.IndexOf("Äpfel", StringComparison.Ordinal));
        Match(document, "äpfel", true, true, "äPFEL", text.IndexOf("äPFEL", StringComparison.Ordinal));
        Match(document, "äpfel", false, true, "Äpfel", text.IndexOf("Äpfel", StringComparison.Ordinal));
        Match(document, "中文 😀", true, false, "中文 😀", text.LastIndexOf("中文 😀", StringComparison.Ordinal));
        Match(document, "😀\rsecond", false, false, "😀\rsecond", text.IndexOf("😀", StringComparison.Ordinal));
        Match(document, "a.b\0tail", false, false, "a.b\0tail", text.IndexOf("a.b", StringComparison.Ordinal));
        Match(document, "\0", true, false, "\0", text.IndexOf('\0'));
        Check(document.FindText("not present", false, false) == null, "UIA missing text returns no range");
        Check(document.FindText("ÄPFEL", false, false) == null, "UIA case-sensitive search preserves case");
        Check(At(provider, 0).FindText("first", false, false) == null, "UIA empty range cannot match text");
        var partial = At(provider, 6, 4);
        Check(partial.FindText("Äpfel", false, true) == null, "UIA match cannot cross the range end");
        Check(partial.FindText("first", true, true) == null, "UIA backward match cannot escape the range start");
        Match(partial, "Äpfe", true, false, "Äpfe", 6);
        var rejectedEmpty = false;
        try { document.FindText(string.Empty, false, false); }
        catch (ArgumentException) { rejectedEmpty = true; }
        Check(rejectedEmpty, "UIA rejects an empty search string");
        Check(document.Compare(unchanged), "UIA search does not modify its source range");
        Check(state == (native.CurrentPos, native.Anchor, native.TargetStart, native.TargetEnd,
            native.SearchFlags, native.FirstVisibleLine, native.XOffset, native.CanUndo(), native.Modify),
            "UIA search preserves selection, target, flags, viewport and edit state");
        Equal(text, core.GetText(), "UIA search preserves document bytes");

        foreach (var backward in new[] { false, true })
        foreach (var ignoreCase in new[] { false, true })
        {
            core.SetText("abcd");
            var bounded = At(provider, 0, 3);
            Check(bounded.FindText("cd", backward, ignoreCase) == null,
                "UIA candidate near range end cannot match text outside the range");
            Match(bounded, "bc", backward, ignoreCase, "bc", 1);
            Match(bounded, "c", backward, ignoreCase, "c", 2);
            core.SetText("abc");
            Check(provider.DocumentRange.FindText("c\0", backward, ignoreCase) == null,
                "UIA search cannot treat the byte after EOF as a real NUL");
            core.SetText("abc\0");
            Match(provider.DocumentRange, "c\0", backward, ignoreCase, "c\0", 2);
            core.SetText("甲乙丙");
            bounded = At(provider, 0, 2);
            Check(bounded.FindText("乙丙", backward, ignoreCase) == null,
                "UIA multibyte match cannot extend past the range end");
            Match(bounded, "甲乙", backward, ignoreCase, "甲乙", 0);
        }

        core.SetText("one 中文 😀");
        var multipleSelection = native.MultipleSelection;
        native.MultipleSelection = true;
        try
        {
            native.SetSelection(3, 0);
            native.AddSelection(10, 4);
            native.AddSelection(15, 11);
            var selections = provider.GetSelection();
            Check(selections.Length == 3, "UIA returns all disjoint selections");
            Equal("one", selections[0].GetText(-1), "UIA first selection");
            Equal("中文", selections[1].GetText(-1), "UIA second selection");
            Equal("😀", selections[2].GetText(-1), "UIA third selection");
        }
        finally
        {
            native.SetSel(0, 0);
            native.MultipleSelection = multipleSelection;
        }

        core.SetText("abc");
        var stale = provider.DocumentRange;
        core.SetText("x😀B");
        Check(stale.FindText("😀", false, false) == null, "UIA stale range ending inside UTF-8 cannot expose a partial match");
        core.SetText("abc");
        Match(document, "bc", true, false, "bc", 1);
        core.SetText("\uFFFD");
        foreach (var backward in new[] { false, true })
        foreach (var ignoreCase in new[] { false, true })
        {
            Check(provider.DocumentRange.FindText("\uD800", backward, ignoreCase) == null,
                "UIA malformed UTF-16 query must not match a replacement character");
            Match(provider.DocumentRange, "\uFFFD", backward, ignoreCase, "\uFFFD", 0);
        }
        core.SetText(string.Empty);
        Check(document.FindText("a", true, false) == null, "UIA stale range clamps to an empty document");
        native.SearchFlags = WinUIEditor.FindOption.None;

        void Match(ITextRangeProvider range, string query, bool backward, bool ignoreCase, string expected, int utf16Offset)
        {
            var result = range.FindText(query, backward, ignoreCase);
            Check(result != null, "UIA text match exists: " + query);
            Equal(expected, result.GetText(-1), "UIA returns the exact matched text");
            var prefix = core.GetText()[..utf16Offset];
            var position = At(provider, CharacterCount(prefix));
            Check(result.CompareEndpoints(TextPatternRangeEndpoint.Start, position, TextPatternRangeEndpoint.Start) == 0,
                "UIA match uses document UTF-8 coordinates");
            Check(result.CompareEndpoints(TextPatternRangeEndpoint.End, position, TextPatternRangeEndpoint.Start) > 0 &&
                position.CompareEndpoints(TextPatternRangeEndpoint.Start, result, TextPatternRangeEndpoint.End) < 0,
                "UIA endpoint comparison preserves ordering in both directions");
        }
    }

    private static void CheckLegacyTextSearch()
    {
        // Exercise the generic control without changing Notepads' UTF-8 host.
        var view = new WinUIEditor.EditorBaseControl();
        var native = view.Editor;
        native.CodePage = 0;
        native.StyleSetCharacterSet((int)WinUIEditor.StylesCommon.Default, WinUIEditor.CharacterSet.Ansi);
        byte[] bytes = [(byte)'?', (byte)'A', 0, 0xE9, (byte)'?', (byte)'A'];
        native.AddTextFromBuffer(bytes.Length, bytes.AsBuffer());
        var provider = (ITextProvider)FrameworkElementAutomationPeer.CreatePeerForElement(view).GetPattern(PatternInterface.Text);
        var document = provider.DocumentRange;
        var state = (native.CurrentPos, native.Anchor, native.TargetStart, native.TargetEnd,
            native.SearchFlags, native.CanUndo(), native.Modify);
        foreach (var backward in new[] { false, true })
        foreach (var ignoreCase in new[] { false, true })
        {
            Check(document.FindText("漢", backward, ignoreCase) == null,
                "UIA CP1252 query must not match a substituted question mark");
            Check(document.FindText("\uFF21", backward, ignoreCase) == null,
                "UIA CP1252 query must not match a best-fit ASCII letter");
            Check(document.FindText("😀", backward, ignoreCase) == null,
                "UIA CP1252 query must not substitute a supplementary character");
            Match("?", backward ? 4 : 0, 1);
            Match("A", backward ? 5 : 1, 1);
            Match("é", 3, 1);
            Match("A\0é", 1, 3);
            if (ignoreCase) Match("É", 3, 1);
            else Check(document.FindText("É", backward, false) == null, "UIA CP1252 search preserves case");

            void Match(string query, int start, int length)
            {
                var result = document.FindText(query, backward, ignoreCase);
                Check(result != null && result.Compare(At(provider, start, length)),
                    "UIA CP1252 query returns the exact expected byte range");
            }
        }
        Check(state == (native.CurrentPos, native.Anchor, native.TargetStart, native.TargetEnd,
            native.SearchFlags, native.CanUndo(), native.Modify), "UIA legacy search preserves editor state");
        Check(native.Length == bytes.Length, "UIA legacy search preserves document length");
        for (var index = 0; index < bytes.Length; ++index)
            Check(unchecked((byte)native.GetCharAt(index)) == bytes[index], "UIA legacy search preserves document bytes");
        GC.KeepAlive(view);
    }

    private static void CheckByteBoundaries(TextEditorCore core, WinUIEditor.Editor native, ITextProvider provider)
    {
        try
        {
            foreach (var fixture in new[]
            {
                (CodePage: 65001, Bytes: new byte[] { 0x61, 0x80, 0x62 }, Text: "a\uFFFDb"),
                (CodePage: 65001, Bytes: new byte[] { 0x61, 0x80, 0x80 }, Text: "a\uFFFD\uFFFD"),
                (CodePage: 65001, Bytes: new byte[] { 0x61, 0xc3, 0x28, 0x62 }, Text: "a\uFFFD(b"),
                (CodePage: 65001, Bytes: new byte[] { 0x61, 0xe1, 0x80, 0x62 }, Text: "a\uFFFD\uFFFDb"),
                (CodePage: 65001, Bytes: new byte[] { 0xc0, 0xaf, 0x62 }, Text: "\uFFFD\uFFFDb"),
                (CodePage: 65001, Bytes: new byte[] { 0xf0, 0x9f, 0x98 }, Text: "\uFFFD\uFFFD\uFFFD"),
                (CodePage: 0, Bytes: new byte[] { 0xe9, 10, 0xc3, 0xa9 }, Text: "é\nÃ©"),
                (CodePage: 932, Bytes: new byte[] { 0x82, 0xa0, 10, 0x82, 0xa2 }, Text: "あ\nい"),
                (CodePage: 932, Bytes: new byte[] { 0x81, 0x20 }, Text: "・ "),
                (CodePage: 932, Bytes: new byte[] { 0x81, 10, 0x61 }, Text: "・\na")
            })
            {
                core.SetText("abcd");
                var stale = At(provider, 2, 1);
                var midpoint = At(provider, 1, 1);
                native.ClearAll();
                native.CodePage = fixture.CodePage;
                native.StyleSetCharacterSet((int)WinUIEditor.StylesCommon.Default, WinUIEditor.CharacterSet.Default);
                native.AddTextFromBuffer(fixture.Bytes.Length, fixture.Bytes.AsBuffer());
                Equal(fixture.Text, provider.DocumentRange.GetText(-1), "UIA decodes raw text with the owning document code page");
                Equal(fixture.Text, core.GetText(), "The general host getter shares document ACP and UIA malformed-byte decoding");
                native.SetSel(0, native.Length);
                Equal(fixture.Text, native.GetSelText(), "Selected source text uses the document decoder");
                native.SetTargetRange(0, native.Length);
                Equal(fixture.Text, native.GetTargetText(), "Target source text uses the document decoder");
                var newline = fixture.Text.IndexOf('\n');
                var firstLine = newline < 0 ? fixture.Text : fixture.Text[..(newline + 1)];
                Equal(firstLine, native.GetLine(0), "Line source text uses the document decoder");
                native.SetSel(0, 0);
                Equal(firstLine, native.GetCurLine(native.Length + 1), "The current-line getter uses the document decoder");
                var cursor = At(provider, 0);
                for (var index = 0; index < fixture.Text.Length; index++)
                {
                    var prior = cursor.Clone();
                    Check(cursor.Move(TextUnit.Character, 1) == 1 &&
                        cursor.CompareEndpoints(TextPatternRangeEndpoint.Start, prior, TextPatternRangeEndpoint.Start) > 0,
                        "Each UIA character movement advances across malformed UTF-8 bytes and legacy characters");
                    Equal(fixture.Text.Substring(index, 1), At(provider, index, 1).GetText(1),
                        "UIA character reads share the native document's scalar boundaries");
                }
                if (fixture.CodePage == 65001)
                    Equal(fixture.Text[2..3], stale.GetText(-1), "A stale read does not expand backward across standalone bad bytes");
                if (fixture.CodePage == 932 && fixture.Bytes[1] == 0xa0)
                {
                    Equal(string.Empty, midpoint.GetText(-1), "A stale DBCS range retains only complete characters");
                    midpoint.Select();
                    Check(native.CurrentPos == 2 && native.Anchor == 2, "A stale DBCS action cannot split the first character");
                }
                native.CodePage = 65001;
            }
            foreach (var (codePage, charset, text) in new[] {
                (0, WinUIEditor.CharacterSet.ShiftJis, "・\uF8F0\n"),
                (932, WinUIEditor.CharacterSet.Ansi, "あ\n") })
            {
                native.ClearAll();
                native.CodePage = codePage;
                native.StyleSetCharacterSet((int)WinUIEditor.StylesCommon.Default, charset);
                byte[] bytes = [0x82, 0xa0, 10];
                native.AddTextFromBuffer(bytes.Length, bytes.AsBuffer());
                Equal(text, provider.DocumentRange.GetText(-1), "UIA separates document geometry from style charset conversion");
                Equal(text, core.GetText(), "The host getter shares ACP geometry for single-byte documents with a DBCS font charset");
                for (var index = 0; index < text.Length; ++index)
                    Equal(text.Substring(index, 1), At(provider, index, 1).GetText(1),
                        "Each UIA character is exactly one document character when code page and style charset differ");
            }
            native.StyleSetCharacterSet((int)WinUIEditor.StylesCommon.Default, WinUIEditor.CharacterSet.Default);
            native.CodePage = 65001;
            var chunked = new string('x', 8191) + "中😀\rTail";
            core.SetText(chunked);
            Equal(chunked, provider.DocumentRange.GetText(-1), "UIA decodes across bounded native chunks without splitting valid UTF-8 scalars");
            native.ClearAll();
            var malformedChunks = Encoding.UTF8.GetBytes(new string('x', 8191)).Concat(new byte[] { 0xe1, 0x80, 0x62 }).ToArray();
            native.AddTextFromBuffer(malformedChunks.Length, malformedChunks.AsBuffer());
            Equal(new string('x', 8191) + "\uFFFD\uFFFDb", provider.DocumentRange.GetText(-1),
                "UIA malformed-byte replacement matches document ACP units even across native chunk boundaries");
            foreach (var prefix in new[] { 8190, 8191, 8192 })
            {
                native.ClearAll();
                native.CodePage = 932;
                var bytes = Encoding.ASCII.GetBytes(new string('x', prefix)).Concat(new byte[] { 0x81, 10, 0x61 }).ToArray();
                native.AddTextFromBuffer(bytes.Length, bytes.AsBuffer());
                var expected = new string('x', prefix) + "・\na";
                Equal(expected, provider.DocumentRange.GetText(-1), "DBCS malformed decoding is independent of native chunk boundaries");
                Equal(expected, core.GetText(), "The general document getter preserves the same malformed DBCS line ending across chunks");
            }
            native.CodePage = 65001;
            var noncharacters = new[] { "\uFFFF", "\uFDD0", "\U0001FFFF", "\r", "a" };
            var noncharacterText = string.Concat(noncharacters);
            core.SetText(noncharacterText);
            Equal(noncharacterText, provider.DocumentRange.GetText(-1), "UIA preserves well-formed Unicode noncharacter values");
            Equal(noncharacterText, core.GetText(), "The host getter preserves the same Unicode noncharacters");
            for (var index = 0; index < noncharacters.Length; ++index)
                Equal(noncharacters[index], At(provider, index, 1).GetText(-1),
                    "UIA character movement groups noncharacters as scalars and retains the following newline/text boundaries");
        }
        finally { native.CodePage = 65001; }
    }

    private static void CheckUnits(TextEditorCore core, WinUIEditor.Editor native, ITextProvider provider, TextUnit unit, string[] units)
    {
        core.SetText(string.Concat(units));
        core.UpdateLayout();
        CheckPartition(native, provider, unit, units);
    }

    private static void CheckPartition(WinUIEditor.Editor native, ITextProvider provider, TextUnit unit, string[] units)
    {
        native.SetSel(0, native.PositionAfter(0));
        var caret = native.CurrentPos;
        var anchor = native.Anchor;
        var offset = 0;
        for (var index = 0; index < units.Length; ++index)
        {
            var characters = CharacterCount(units[index]);
            for (var within = 0; within < characters; ++within)
            {
                var expanded = At(provider, offset + within);
                expanded.ExpandToEnclosingUnit(unit);
                Equal(units[index], expanded.GetText(-1), unit + " expansion and exact boundary ownership");
            }
            var forward = At(provider, offset);
            forward.ExpandToEnclosingUnit(unit);
            var original = forward.Clone();
            Check(forward.Move(unit, 0) == 0 && forward.Compare(original), unit + " zero count preserves range");
            Check(forward.Move(unit, int.MaxValue) == units.Length - index - 1, unit + " positive movement clamps count");
            Equal(units[^1], forward.GetText(-1), unit + " movement retains final nonempty unit");
            original = forward.Clone();
            Check(forward.Move(unit, 1) == 0 && forward.Compare(original), unit + " final range cannot move beyond EOF");
            Check(forward.Move(unit, int.MinValue) == -(units.Length - 1), unit + " negative movement clamps count");
            Equal(units[0], forward.GetText(-1), unit + " movement reaches first unit");

            var empty = At(provider, offset);
            Check(empty.Move(unit, 1) == 1 && empty.GetText(-1) == "", unit + " degenerate movement remains empty");
            var next = At(provider, offset + characters);
            Check(empty.Compare(next), unit + " degenerate movement reaches following boundary");
            Check(empty.Move(unit, -1) == -1 && empty.Compare(At(provider, offset)), unit + " reverse movement reaches preceding boundary");
            offset += characters;
        }
        var eof = At(provider, offset);
        var eofOriginal = eof.Clone();
        eof.ExpandToEnclosingUnit(unit);
        Equal(unit != TextUnit.Word && (units[^1].EndsWith('\r') || units[^1].EndsWith('\n')) ? "" : units[^1], eof.GetText(-1),
            unit + " EOF expansion preserves final word or logical line");
        eof = eofOriginal.Clone();
        Check(eof.Move(unit, 1) == 0 && eof.Compare(eofOriginal), unit + " degenerate movement stops at EOF");
        Check(eof.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, unit, int.MinValue) == -units.Length,
            unit + " backward endpoint count includes final unit");
        Equal(string.Concat(units), eof.GetText(-1), unit + " backward endpoint spans entire document");
        Check(eof.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, unit, int.MaxValue) == units.Length,
            unit + " forward endpoint count includes final unit");
        Check(eof.Compare(eofOriginal), unit + " endpoint returns to EOF");
        Check(native.CurrentPos == caret && native.Anchor == anchor && native.Selections == 1,
            unit + " navigation never moves the editor selection");
    }

    private static void CheckNormalization(TextEditorCore core, WinUIEditor.Editor native, ITextProvider provider)
    {
        core.SetText("alpha beta gamma");
        var range = At(provider, 7, 2); // "et" inside beta
        Check(range.Move(TextUnit.Word, 1) == 1, "word normalization is not included in movement count");
        Equal("gamma", range.GetText(-1), "positive move normalizes around original start");
        range = At(provider, 7, 2);
        Check(range.Move(TextUnit.Word, -1) == -1, "negative word movement count");
        Equal("alpha ", range.GetText(-1), "negative move normalizes around original start");
        range = At(provider, 1, 2);
        var original = range.Clone();
        Check(range.Move(TextUnit.Word, -1) == 0 && range.Compare(original), "failed move preserves unnormalized original range");
        range = At(provider, 12, 2);
        original = range.Clone();
        Check(range.Move(TextUnit.Word, 1) == 0 && range.Compare(original), "failed final move preserves original subrange");

        range = At(provider, 7, 2);
        Check(range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Word, 1) == 1,
            "start endpoint from inside word reaches next boundary");
        Check(range.Compare(At(provider, 11)), "start crossing end collapses at moved start");
        range = At(provider, 7, 2);
        Check(range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Word, -1) == -1,
            "end endpoint from inside word reaches current start");
        Check(range.Compare(At(provider, 6)), "end crossing start collapses at moved end");

        core.SetText("你😀x");
        range = provider.DocumentRange;
        Check(range.Move(TextUnit.Character, int.MaxValue) == 2, "character movement counts Unicode scalars");
        Equal("x", range.GetText(-1), "character movement keeps last scalar");
        Check(range.Move(TextUnit.Character, -1) == -1, "reverse character movement count");
        Equal("😀", range.GetText(-1), "character range does not split emoji");
        Check(native.Length == Encoding.UTF8.GetByteCount("你😀x"), "navigation leaves native document unchanged");
    }

    private static void CheckFallbacks(TextEditorCore core, ITextProvider provider)
    {
        core.SetText("alpha beta\rfinal");
        var format = At(provider, 2);
        format.ExpandToEnclosingUnit(TextUnit.Format);
        Equal("alpha ", format.GetText(-1), "unsupported Format promotes to Word");
        Check(format.Move(TextUnit.Format, 1) == 1, "Format movement uses Word boundaries");
        Equal("beta\r", format.GetText(-1), "Format movement includes separators");
        foreach (var unit in new[] { TextUnit.Page, TextUnit.Document })
        {
            var range = At(provider, 2, 3);
            var original = range.Clone();
            Check(range.Move(unit, 1) == 0 && range.Compare(original), unit + " cannot move a nonempty document unit");
            range.ExpandToEnclosingUnit(unit);
            Check(range.Compare(provider.DocumentRange), unit + " expands to document");
            range = At(provider, 2);
            Check(range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, unit, int.MaxValue) == 1,
                unit + " positive endpoint stops at document end");
            Equal("pha beta\rfinal", range.GetText(-1), unit + " endpoint keeps original start");
            Check(range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, unit, int.MinValue) == -1,
                unit + " negative endpoint stops at document start");
            Check(range.Compare(At(provider, 0)), unit + " endpoint crossing collapses range");
        }
    }

    private static void CheckEmpty(TextEditorCore core, ITextProvider provider)
    {
        core.SetText(string.Empty);
        foreach (var unit in new[] { TextUnit.Character, TextUnit.Word, TextUnit.Format, TextUnit.Line, TextUnit.Paragraph, TextUnit.Page, TextUnit.Document })
        {
            var range = provider.DocumentRange;
            range.ExpandToEnclosingUnit(unit);
            Check(range.GetText(-1) == "" && range.Move(unit, int.MaxValue) == 0 && range.Move(unit, int.MinValue) == 0,
                unit + " empty document range");
            Check(range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, unit, int.MaxValue) == 0 &&
                range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, unit, int.MinValue) == 0, unit + " empty endpoints");
        }
    }

    private static void CheckStaleOffset(TextEditorCore core, ITextProvider provider)
    {
        core.SetText("abcd");
        var stale = At(provider, 2);
        var staleCharacter = stale.Clone();
        core.SetText("😀 beta");
        stale.ExpandToEnclosingUnit(TextUnit.Word);
        Equal("😀 ", stale.GetText(-1), "word expansion aligns an obsolete byte offset to a Unicode boundary");
        staleCharacter.ExpandToEnclosingUnit(TextUnit.Character);
        Equal("😀", staleCharacter.GetText(-1), "character expansion aligns an obsolete byte offset to a Unicode boundary");
    }

    private static void CheckStaleReads(TextEditorCore core, ITextProvider provider)
    {
        foreach (var test in new[]
        {
            (Start: 0, Length: 3, Text: "😀z", Expected: ""),
            (Start: 0, Length: 3, Text: "x😀B", Expected: "x"),
            (Start: 2, Length: 3, Text: "😀z", Expected: "z"),
            (Start: 2, Length: 4, Text: "x😀B", Expected: "B"),
            (Start: 2, Length: 1, Text: "😀z", Expected: ""),
            (Start: 2, Length: 0, Text: "😀z", Expected: ""),
            (Start: 2, Length: 6, Text: "😀z中q", Expected: "z中")
        })
        {
            core.SetText("0123456789");
            var range = At(provider, test.Start, test.Length);
            var unchanged = range.Clone();
            core.SetText(test.Text);
            Equal(test.Expected, range.GetText(-1), "stale reads include only complete scalars inside the old byte range");
            Equal("", range.GetText(0), "zero-length stale read");
            Equal(test.Expected.Length == 0 ? "" : test.Expected[..1], range.GetText(1), "bounded stale read starts at a scalar boundary");
            Check(range.Compare(unchanged), "GetText does not move stale range endpoints");
        }
    }

    private static void CheckStaleActions(TextEditorCore core, WinUIEditor.Editor native, ITextProvider provider)
    {
        var multipleSelection = native.MultipleSelection;
        try
        {
            foreach (var test in new[]
            {
                (Start: 0, Length: 3, Text: "😀z", From: 0L, To: 0L, Remaining: "😀z"),
                (Start: 2, Length: 3, Text: "😀z", From: 4L, To: 5L, Remaining: "😀"),
                (Start: 2, Length: 6, Text: "😀z", From: 4L, To: 5L, Remaining: "😀"),
                (Start: 2, Length: 1, Text: "😀z", From: 4L, To: 4L, Remaining: "😀z"),
                (Start: 2, Length: 0, Text: "😀z", From: 4L, To: 4L, Remaining: "😀z"),
                (Start: 8, Length: 2, Text: "😀z", From: 5L, To: 5L, Remaining: "😀z"),
                (Start: 2, Length: 2, Text: "中z", From: 3L, To: 4L, Remaining: "中"),
                (Start: 0, Length: 10, Text: "", From: 0L, To: 0L, Remaining: ""),
                (Start: 0, Length: 10, Text: "😀z", From: 0L, To: 5L, Remaining: "")
            })
            {
                core.SetText("0123456789");
                var range = At(provider, test.Start, test.Length);
                var unchanged = range.Clone();
                core.SetText(test.Text);
                native.SetSel(0, 0);
                var revision = native.DocumentRevision;
                var selectionRevision = native.SelectionRevision;
                range.ScrollIntoView(true);
                Check(native.DocumentRevision == revision && native.SelectionRevision == selectionRevision,
                    "scrolling a stale range changes neither text nor selection");
                range.Select();
                Check(native.Anchor == test.From && native.CurrentPos == test.To && native.DocumentRevision == revision,
                    "stale Select clamps endpoints and selects only complete scalars");
                Check(range.Compare(unchanged), "stale actions do not move their stored range endpoints");
                if (test.From != test.To)
                {
                    native.Clear();
                    Equal(test.Remaining, StrictText(), "deleting a stale UIA selection preserves valid UTF-8");
                }

                core.SetText(test.Text);
                native.SetSel(0, 0);
                native.MultipleSelection = true;
                range.AddToSelection();
                Check(native.Selections == 2 && native.Anchor == test.From && native.CurrentPos == test.To,
                    "stale AddToSelection uses the same complete scalar range as Select");
                for (var index = 0; index < native.Selections; index++)
                    Check(Boundary(native.GetSelectionNStart(index)) && Boundary(native.GetSelectionNEnd(index)),
                        "every added selection endpoint is within the document at a scalar boundary");
                range.RemoveFromSelection();
                Check(native.Selections == 1 && native.Anchor == 0 && native.CurrentPos == 0,
                    "a stale range removes the normalized selection it added");
                Equal(test.Text, StrictText(), "adding and removing stale selections preserves the document bytes");
            }
        }
        finally { native.MultipleSelection = multipleSelection; }

        bool Boundary(long position) => position >= 0 && position <= native.Length &&
            (position == native.Length || (native.GetCharAt(position) & 0xc0) != 0x80);

        string StrictText()
        {
            var length = checked((int)native.Length);
            var bytes = new byte[length + 1];
            native.GetTextWriteBuffer(bytes.Length, bytes.AsBuffer());
            return new UTF8Encoding(false, true).GetString(bytes, 0, length);
        }
    }

    private static void CheckRangeIdentity(TextEditorCore core, ITextProvider provider)
    {
        var other = new TextEditorCore();
        try
        {
            core.SetText("same");
            other.SetText("same");
            var view = (WinUIEditor.EditorBaseControl)((Grid)other.Content).Children[0];
            var otherProvider = (ITextProvider)FrameworkElementAutomationPeer.CreatePeerForElement(view).GetPattern(PatternInterface.Text);
            var first = provider.DocumentRange;
            var second = otherProvider.DocumentRange;
            var unchanged = first.Clone();
            Check(first.Compare(unchanged) && unchanged.Compare(first) &&
                first.CompareEndpoints(TextPatternRangeEndpoint.Start, unchanged, TextPatternRangeEndpoint.Start) == 0 &&
                first.CompareEndpoints(TextPatternRangeEndpoint.End, unchanged, TextPatternRangeEndpoint.End) == 0,
                "Cloned ranges from the same editor retain compatible private identity and endpoints");
            var collapsed = first.Clone();
            collapsed.MoveEndpointByRange(TextPatternRangeEndpoint.Start, first, TextPatternRangeEndpoint.End);
            Check(collapsed.GetText(-1).Length == 0 &&
                collapsed.CompareEndpoints(TextPatternRangeEndpoint.Start, first, TextPatternRangeEndpoint.End) == 0 &&
                collapsed.CompareEndpoints(TextPatternRangeEndpoint.End, first, TextPatternRangeEndpoint.End) == 0,
                "A compatible same-editor range can move and collapse at another range's endpoint");
            Check(!second.Compare(first), "Cross-editor range comparison rejects in both directions");
            Reject(second, "another editor");
            Reject(null, "null");

            // Always exercise a genuine foreign CCW. A platform TextBox need
            // not expose the Text pattern on every supported Windows device.
            var foreign = new ForeignTextRangeProvider();
            var foreignAbi = WinRT.MarshalInterface<ITextRangeProvider>.FromManaged(foreign);
            try
            {
                Check(foreignAbi != IntPtr.Zero, "The foreign fixture exposes a real ITextRangeProvider CCW");
                QueryForeign(new Guid("0274688d-06e9-4f66-9446-28a5be98fbd0"), 0,
                    "The foreign CCW supports the public ITextRangeProvider IID");
                QueryForeign(new Guid("baca40b1-d4c3-490a-bee9-9cd1af9a1133"), unchecked((int)0x80004002),
                    "The foreign CCW rejects the native editor's private identity IID");
                Reject(foreign, "a foreign managed CCW");
                Check(foreign.MethodCalls == 0, "Rejecting foreign ranges queries identity without invoking their public methods");

                void QueryForeign(Guid iid, int expected, string message)
                {
                    var status = Marshal.QueryInterface(foreignAbi, ref iid, out var result);
                    try { Check(status == expected && (result != IntPtr.Zero) == (expected == 0), message); }
                    finally { if (result != IntPtr.Zero) Marshal.Release(result); }
                }
            }
            finally { WinRT.MarshalInterface<ITextRangeProvider>.DisposeAbi(foreignAbi); }

            void Reject(ITextRangeProvider incompatible, string description)
            {
                Check(!first.Compare(incompatible), "Compare rejects " + description);
                Check(first.Compare(unchanged), "Rejected Compare preserves its range: " + description);
                foreach (var endpoint in new[] { TextPatternRangeEndpoint.Start, TextPatternRangeEndpoint.End })
                foreach (var targetEndpoint in new[] { TextPatternRangeEndpoint.Start, TextPatternRangeEndpoint.End })
                {
                    Invalid(() => first.CompareEndpoints(endpoint, incompatible, targetEndpoint));
                    Invalid(() => first.MoveEndpointByRange(endpoint, incompatible, targetEndpoint));
                    Check(first.Compare(unchanged), "Rejected endpoint operations preserve both endpoints: " + description);
                }
            }

            static void Invalid(Action action)
            {
                try { action(); }
                catch (Exception error) when (error.HResult == unchecked((int)0x80070057)) { return; }
                throw new InvalidOperationException("Cross-control, foreign and null endpoint operations must reject incompatible text ranges.");
            }
        }
        finally { other.Dispose(); }
    }

    private static void CheckRawLineEndings(TextEditorCore core, WinUIEditor.Editor native, ITextProvider provider)
    {
        foreach (var ending in new[] { "\r\n", "\n" })
        {
            string[] units = ["alpha" + ending, ending, "你好 😀" + ending, "end" + ending];
            // Bypass the application's intentional CR normalization.
            native.SetText(string.Concat(units));
            Equal(string.Concat(units), provider.DocumentRange.GetText(-1), "raw line endings reach native storage unchanged");
            core.UpdateLayout();
            CheckPartition(native, provider, TextUnit.Line, units);
            CheckPartition(native, provider, TextUnit.Paragraph, units);
        }

        native.SetText("a\r\n");
        var character = At(provider, 1);
        character.ExpandToEnclosingUnit(TextUnit.Character);
        Equal("\r", character.GetText(-1), "character expansion uses scalar boundaries within CRLF");
        var range = At(provider, 1, 2);
        Check(range.Move(TextUnit.Character, int.MaxValue) == 1, "CRLF EOF movement reports the actual scalar destination");
        Equal("\n", range.GetText(-1), "CRLF EOF movement reaches the final scalar");
        var original = range.Clone();
        Check(range.Move(TextUnit.Character, int.MaxValue) == 0 && range.Compare(original),
            "CRLF final scalar reports no movement when endpoints stay unchanged");
        Check(range.Move(TextUnit.Character, int.MinValue) == -2, "CRLF reverse movement counts CR and LF consistently");
        Equal("a", range.GetText(-1), "CRLF reverse movement reaches document start");
    }

    private static async Task CheckImmediateWrappingAsync(TextEditorCore core, WinUIEditor.Editor native, ITextProvider provider)
    {
        var text = string.Concat(System.Linq.Enumerable.Repeat("alpha 你好 😀 beta, ", 15));
        await AfterPaintAsync(native, () =>
        {
            core.Width = 420;
            core.TextWrapping = TextWrapping.NoWrap;
            core.SetText(text);
            core.UpdateLayout();
        });

        string FirstLine()
        {
            var range = At(provider, 0);
            range.ExpandToEnclosingUnit(TextUnit.Line);
            return range.GetText(-1);
        }

        string wide = null;
        await AfterPaintAsync(native, () =>
        {
            core.TextWrapping = TextWrapping.Wrap;
            wide = FirstLine(); // Deliberately no yield/paint after changing mode.
            Check(wide.Length < text.Length, "wrap enable applies to the first synchronous UIA query");
        });
        VerifyPaintedLine(wide);

        string narrow = null;
        await AfterPaintAsync(native, () =>
        {
            core.Width = 220;
            core.UpdateLayout(); // Gives the native control its new size.
            narrow = FirstLine();
            Check(narrow.Length < wide.Length, "resize applies before the next native paint");
        });
        VerifyPaintedLine(narrow);

        await AfterPaintAsync(native, () =>
        {
            core.TextWrapping = TextWrapping.NoWrap;
            Equal(text, FirstLine(), "wrap disable applies before the next native paint");
        });
        await AfterPaintAsync(native, () =>
        {
            core.TextWrapping = TextWrapping.Wrap;
            Equal(narrow, FirstLine(), "wrap re-enable immediately restores current-width boundaries");
        });
        VerifyPaintedLine(narrow);

        await AfterPaintAsync(native, () =>
        {
            core.Width = 420;
            core.UpdateLayout();
            Equal(wide, FirstLine(), "widening immediately restores wider line boundaries");
        });
        VerifyPaintedLine(wide);

        void VerifyPaintedLine(string immediate)
        {
            var y = native.PointYFromPosition(0);
            long end = 0;
            while (end < native.Length && native.PointYFromPosition(end) == y)
                end = native.PositionAfter(end);
            var bytes = Encoding.UTF8.GetBytes(text);
            Equal(Encoding.UTF8.GetString(bytes, 0, (int)end), immediate,
                "synchronous UIA boundaries agree with subsequent rendered character positions");
        }
    }

    private static async Task CheckPendingSyntaxWrappingAsync(TextEditorCore core, WinUIEditor.Editor native, ITextProvider provider)
    {
        var profile = SyntaxLanguageProfile.Create("csharp", "navigation.cs");
        try
        {
            await AfterPaintAsync(native, () =>
            {
                core.Width = 220;
                core.TextWrapping = TextWrapping.Wrap;
                core.SetText(string.Empty);
                native.SetLexerLanguage(profile.Lexer, profile.Keywords, profile.PropertyNames, profile.PropertyValues);
                core.UpdateLayout();
            });

            var text = string.Concat(System.Linq.Enumerable.Repeat("abc+123*functionName(\"text\");", 20));
            for (var edit = 0; edit < 2; ++edit)
            {
                string immediate = null;
                string pending = null;
                if (edit != 0) text = "999-" + text;
                await AfterPaintAsync(native, () =>
                {
                    if (edit == 0) native.SetText(text);
                    else native.InsertText(0, "999-");
                    // Query directly after the edit, before any paint/yield or
                    // lexer reset. TSF may already have styled this line while
                    // processing the edit; both notification orders are valid.
                    immediate = FirstLine();

                    // Separately exercise explicitly pending tokenization.
                    native.SetLexerLanguage(profile.Lexer, profile.Keywords, profile.PropertyNames, profile.PropertyValues);
                    pending = FirstLine();
                });

                var y = native.PointYFromPosition(0);
                long end = 0;
                while (end < native.Length && native.PointYFromPosition(end) == y)
                    end = native.PositionAfter(end);
                var bytes = Encoding.UTF8.GetBytes(text);
                var rendered = Encoding.UTF8.GetString(bytes, 0, (int)end);
                Equal(rendered, immediate,
                    "synchronous lexer-enabled line query agrees with subsequent painting after load/edit");
                Equal(rendered, pending,
                    "synchronous line query with pending tokenization agrees with subsequent painting");
                Check(native.GetStyleAt(0) != native.GetStyleAt(3), "syntax fixture contains different token styles");
            }

            string FirstLine()
            {
                var range = At(provider, 0);
                range.ExpandToEnclosingUnit(TextUnit.Line);
                return range.GetText(-1);
            }
        }
        finally
        {
            // The surrounding navigation fixtures use the plain-text profile;
            // direct lexer configuration does not change their managed state.
            native.SetLexerLanguage(string.Empty, [], [], []);
        }
    }

    private static ITextRangeProvider At(ITextProvider provider, int characters, int length = 0)
    {
        var range = provider.DocumentRange;
        range.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
        if (characters != 0)
            Check(range.Move(TextUnit.Character, characters) == characters, "fixture character offset");
        if (length != 0)
            Check(range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, length) == length, "fixture character length");
        return range;
    }

    private static int CharacterCount(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) ++count;
        return count;
    }

    private static void Equal(string expected, string actual, string message) => Check(expected == actual,
        message + $"; expected [{expected.Replace("\r", "\\r", StringComparison.Ordinal)}], actual [{actual.Replace("\r", "\\r", StringComparison.Ordinal)}]");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

// This CCW implements the public Windows contract independently of the editor.
// No public method should run while the native provider rejects its identity.
[WinRT.GeneratedWinRTExposedType]
internal sealed partial class ForeignTextRangeProvider : ITextRangeProvider
{
    internal int MethodCalls { get; private set; }

    private Exception Unexpected()
    {
        ++MethodCalls;
        return new InvalidOperationException("A foreign text range's public method was unexpectedly invoked.");
    }

    public ITextRangeProvider Clone() => throw Unexpected();
    public bool Compare(ITextRangeProvider textRangeProvider) => throw Unexpected();
    public int CompareEndpoints(TextPatternRangeEndpoint endpoint, ITextRangeProvider textRangeProvider,
        TextPatternRangeEndpoint targetEndpoint) => throw Unexpected();
    public void ExpandToEnclosingUnit(TextUnit unit) => throw Unexpected();
    public ITextRangeProvider FindAttribute(int attributeId, object value, bool backward) => throw Unexpected();
    public ITextRangeProvider FindText(string text, bool backward, bool ignoreCase) => throw Unexpected();
    public object GetAttributeValue(int attributeId) => throw Unexpected();
    public void GetBoundingRectangles(out double[] returnValue) => throw Unexpected();
    public IRawElementProviderSimple GetEnclosingElement() => throw Unexpected();
    public string GetText(int maxLength) => throw Unexpected();
    public int Move(TextUnit unit, int count) => throw Unexpected();
    public int MoveEndpointByUnit(TextPatternRangeEndpoint endpoint, TextUnit unit, int count) => throw Unexpected();
    public void MoveEndpointByRange(TextPatternRangeEndpoint endpoint, ITextRangeProvider textRangeProvider,
        TextPatternRangeEndpoint targetEndpoint) => throw Unexpected();
    public void Select() => throw Unexpected();
    public void AddToSelection() => throw Unexpected();
    public void RemoveFromSelection() => throw Unexpected();
    public void ScrollIntoView(bool alignToTop) => throw Unexpected();
    public IRawElementProviderSimple[] GetChildren() => throw Unexpected();
}
