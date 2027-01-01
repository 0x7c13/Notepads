// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.Storage;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Threading;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Input;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Workspace;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using WinUIEditor;

namespace Notepads.Presentation.Controls.TextEditor;

/// <summary>
/// Scintilla owns text, line indices and undo history. Full text is only materialized
/// for explicit snapshots/exports; selection and line operations use native ranges.
/// The external selection contract remains UTF-16 with one CR per line ending so
/// existing session files remain readable. Internally positions are UTF-8 bytes.
/// </summary>
public sealed partial class TextEditorCore : UserControl, IDisposable
{
    private readonly EditorBaseControl _view;
    private readonly Grid _surface;
    private readonly Border _lineNumberReveal;
    private readonly LinearGradientBrush _lineNumberGlow;
    private readonly GradientStop _lineNumberGlowStart;
    private readonly GradientStop _lineNumberGlowCenter;
    private readonly GradientStop _lineNumberGlowEnd;
    private EditorColorPalette _palette;
    private FontRenderingMode _fontRendering = FontRenderingMode.Grayscale;
    private double _dpiScale = 1;
    private readonly AccessibilitySettings _accessibility = new();
    private Editor Native { get; }
    private readonly KeyboardCommandHandler _keyboardCommandHandler;
    private volatile bool _disposed;
    private bool _settingText;
    private bool _displayLineNumbers;
    private bool _displayLineHighlighter;
    private TextWrapping _textWrapping;
    private double _fontSize;
    private double _fontZoomFactor = 100;
    private const double _minimumZoomFactor = 10;
    private const double _maximumZoomFactor = 500;
    private const ModificationFlags TextModifications = ModificationFlags.InsertText | ModificationFlags.DeleteText;
    private double _horizontalOffset;
    private double _verticalOffset;
    private int? _firstVisibleDocumentLine;
    private int _firstVisibleSubLine;
    private int _lineNumberDigits;
    private long _loadGeneration;
    internal Func<Func<bool>> CaptureOwnerCommandAdmission { get; set; }

    public event EventHandler TextChanging;
    public event RoutedEventHandler TextChanged;
    public event RoutedEventHandler SelectionChanged;
    public event EventHandler ModificationStateChanged;
    public event EventHandler CopyTextToWindowsClipboardRequested;
    public event EventHandler CutSelectedTextToWindowsClipboardRequested;
    public event EventHandler<TextWrapping> TextWrappingChanged;
    internal event EventHandler TextLayoutChanged;
    public event EventHandler<double> FontSizeChanged;
    public event EventHandler<double> FontZoomFactorChanged;

    internal bool CanEdit => IsInputEnabled && IsDiffOwnerAdmitted && !Native.ReadOnly;
    internal bool CanSelect => IsInputEnabled && !_movingToWindow && IsDiffOwnerAdmitted;

    public bool HasSelection => !Native.SelectionEmpty;
    public bool IsDocumentEmpty => Native.Length == 0;
    public long DocumentLength => Native.Length;
    public bool IsDocumentModified => Native.Modify;
    public bool CanUndo => CurrentUndoAction != UndoAction.None;
    public bool CanRedo => !HasPendingReplacement && !HasCurrentLineTransformation && Native.CanRedo();
    public long ContentVersion { get; private set; }
    internal long LeadingTextVersion { get; private set; }
    internal ulong DocumentSequence => Native.DocumentSequence;

    // Reading order belongs to this document. Keep the XAML/native canvas LTR
    // so the bitmap, gutter, and input coordinates are never mirrored.
    public bool RightToLeftReadingOrder
    {
        get => Native.Bidirectional == Bidirectional.R2l;
        set
        {
            if (_disposed || _movingToWindow || RightToLeftReadingOrder == value) return;
            Native.Bidirectional = value ? Bidirectional.R2l : Bidirectional.L2r;
            UpdateLineNumberMargin();
            HideLineNumberGlow();
            TextLayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public TextWrapping TextWrapping
    {
        get => _textWrapping;
        set
        {
            if (_disposed || _movingToWindow) return;
            if (_diffPreview) value = TextWrapping.NoWrap;
            _textWrapping = value;
            Native.WrapMode = value == TextWrapping.NoWrap ? Wrap.None : Wrap.Word;
            TextWrappingChanged?.Invoke(this, value);
        }
    }

    public new double FontSize
    {
        get => _fontSize;
        set
        {
            if (_disposed || _movingToWindow || double.IsNaN(value) || double.IsInfinity(value)) return;
            var fontSize = Math.Max(_minimumZoomFactor * ApplicationPreferences.EditorFontSize / 100,
                Math.Min(_maximumZoomFactor * ApplicationPreferences.EditorFontSize / 100, value));
            if (fontSize != _fontSize)
            {
                _fontSize = fontSize;
                base.FontSize = fontSize;
                ApplyFont();
            }
            FontSizeChanged?.Invoke(this, _fontSize);
            var zoom = Math.Round(_fontSize * 100 / ApplicationPreferences.EditorFontSize);
            if (Math.Abs(zoom - _fontZoomFactor) >= 1)
            {
                _fontZoomFactor = zoom;
                FontZoomFactorChanged?.Invoke(this, zoom);
            }
        }
    }

    public bool DisplayLineNumbers
    {
        get => _displayLineNumbers;
        set
        {
            if (_disposed) return;
            var previous = _displayLineNumbers;
            _displayLineNumbers = _diffPreview || value;
            UpdateLineNumberMargin();
            if (previous != _displayLineNumbers) TextLayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool DisplayLineHighlighter
    {
        get => _displayLineHighlighter;
        set { if (_disposed) return; _displayLineHighlighter = !_diffPreview && value; ApplyCaretLineAppearance(); }
    }

    private readonly ControlDisableState _inputDisableState;
    internal IDisposable AcquireInputDisable()
    {
        _replacement?.Cancellation.Cancel();
        return _inputDisableState.Acquire();
    }
    internal void RetireInputDisable() => _inputDisableState.Retire();

    public TextEditorCore()
    {
        // XAML RTL mirrors the native bitmap, including glyphs and line numbers.
        // Native BiDi places text and the gutter without reflecting their glyphs.
        FlowDirection = FlowDirection.LeftToRight;
        _view = new EditorBaseControl();
        Native = _view.Editor;
        _inputDisableState = new(this, _view, () => _disposed);
        _view.MouseWheelZoomEnabled = false;
        _lineNumberGlowStart = new GradientStop { Color = Colors.Transparent };
        _lineNumberGlowCenter = new GradientStop { Color = Colors.Transparent };
        _lineNumberGlowEnd = new GradientStop { Color = Colors.Transparent };
        _lineNumberGlow = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = { _lineNumberGlowStart, _lineNumberGlowCenter, _lineNumberGlowEnd }
        };
        _lineNumberReveal = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            BorderThickness = new Thickness(0),
            BorderBrush = _lineNumberGlow,
            IsHitTestVisible = false
        };
        _surface = new Grid();
        _surface.Children.Add(_view);
        _surface.Children.Add(_lineNumberReveal);
        Content = _surface;
        RegisterPropertyChangedCallback(PaddingProperty, (_, __) => ApplyEditorPadding());
        // The native image target handles context requests before they reach this
        // UserControl. Pass the app flyout to the native control explicitly.
        RegisterPropertyChangedCallback(ContextFlyoutProperty, (_, __) => _view.ContextFlyout = ContextFlyout);
        _view.DpiChanged += OnNativeDpiChanged;
        _view.ViewportGeometryChanged += OnNativeViewportGeometryChanged;
        _view.ScrollStarted += OnNativeScrollStarted;
        Native.CodePage = (int)EditorConstants.ScCpUtf8;
        Native.SetFontLocale(LanguageOptions.EditorFontLocale);
        // Reuse visible line measurements across viewport restoration and paint tiles.
        // Native layout bounds retained source capacity, allowing one oversized active line.
        Native.LayoutCache = LineCache.Page;
        // New documents start with an LTR paragraph base, independently of the
        // app language. A saved or explicitly chosen reading order overrides it.
        Native.Bidirectional = Bidirectional.L2r;
        Native.SelectionLayer = Layer.UnderText;
        // One CR is also the old RichEdit/session representation. Import/export
        // converts CRLF/LF at the boundary, never on the typing path.
        Native.EOLMode = EndOfLine.Cr;
        Native.ModEventMask = TextModifications | IndentationUndoNotifications;
        Native.TabWidth = 4;
        Native.MultiPaste = MultiPaste.Each;
        // Scintilla defaults to a 2000-pixel document width, which displays a
        // horizontal scrollbar even for an empty document.
        Native.ScrollWidth = 1;
        Native.ScrollWidthTracking = true;
        Native.SetMarginTypeN(0, MarginType.Number);
        Native.SetMarginWidthN(1, 0);
        Native.SetMarginWidthN(2, 0);
        FontFamily = new FontFamily(ApplicationPreferences.EditorFontFamily);
        FontStyle = ApplicationPreferences.EditorFontStyle.ToFontStyle();
        FontWeight = ApplicationPreferences.EditorFontWeight.ToFontWeight();
        // Sets the font and the theme palette; must precede DisplayLineHighlighter.
        FontSize = ApplicationPreferences.EditorFontSize;
        TextWrapping = ApplicationPreferences.EditorDefaultWordWrap.ToTextWrapping();
        DisplayLineNumbers = ApplicationPreferences.EditorDisplayLineNumbers;
        DisplayLineHighlighter = ApplicationPreferences.EditorDisplayLineHighlighter;
        _view.ModificationSummary += OnNativeModified;
        Native.CharAdded += OnNativeCharAdded;
        Native.UpdateUI += OnNativeUpdateUI;
        Loaded += MarkdownViewport_Loaded;
        Unloaded += MarkdownViewport_Unloaded;
        Unloaded += OnCoreUnloaded;
        HookInputEnablement();
        Native.SavePointReached += OnSavePointReached;
        Native.SavePointLeft += OnSavePointLeft;
        _keyboardCommandHandler = GetKeyboardCommandHandler();
        // Handle shortcuts before the native control consumes them.
        _view.PreviewKeyDown += OnEditorPreviewKeyDown;
        _view.PointerWheelChanged += OnPointerWheelChanged;
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnEditorPointerMoved), true);
        AddHandler(PointerExitedEvent, new PointerEventHandler(OnEditorPointerExited), true);
        Loading += OnLoading;
        Loaded += ReadingAids_Loaded;
        Unloaded += ReadingAids_Unloaded;
        ActualThemeChanged += OnActualThemeChanged;
        ThemeSettingsService.OnThemeChanged += OnAppThemeChanged;
        _accessibility.HighContrastChanged += OnHighContrastChanged;
        HookExternalEvents();
    }

    // Loading runs on every tab switch. Font and theme apply when they change;
    // restyling here would re-wrap the whole document each time.
    private void OnLoading(FrameworkElement sender, object args)
    {
        ApplyEditorPadding();
    }

    private void ApplyEditorPadding()
    {
        // Keep the painted top inset below the tab strip. Bottom space belongs
        // to the text target, so the horizontal scrollbar reaches the status bar.
        _surface.Padding = new Thickness(0, Padding.Top, 0, 0);
        _view.Padding = new Thickness(0, 0, 0, Padding.Bottom);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => ApplyTheme();

    private async void OnAppThemeChanged(object sender, ElementTheme theme) => await UpdateThemeAsync();

    private Task UpdateThemeAsync() => this.UpdatePresentationAsync(() => !_disposed, () => ApplyTheme());

    private void OnNativeDpiChanged(object sender, double scale)
    {
        _dpiScale = scale;
        UpdateLineNumberMargin();
        TextLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void OnHighContrastChanged(AccessibilitySettings sender, object args) =>
        await UpdateThemeAsync();

    private static int ToScintillaColor(Color color) => color.R | color.G << 8 | color.B << 16;

    internal void SetFontRendering(FontRenderingMode rendering)
    {
        if (_fontRendering == rendering) return;
        _fontRendering = rendering;
        ApplyTheme(force: true);
    }

    private void ApplyTheme(bool force = false)
    {
        if (_disposed) return;
        var palette = EditorColorPalette.ForTheme(ThemeSettingsService.ThemeMode, _accessibility.HighContrast);
        // Restyling re-wraps the whole document. Light and dark palettes are shared,
        // so a repeated theme notification skips it; high contrast always reapplies.
        if (!force && palette == _palette) return;
        _palette = palette;
        var foreground = ToScintillaColor(palette[EditorColorRole.Foreground]);
        var clearType = _fontRendering == FontRenderingMode.ClearType;
        var background = palette[clearType ? EditorColorRole.OpaqueBackground : EditorColorRole.Background];
        // Paint the insets whenever the native surface is opaque, including
        // grayscale in high contrast. Otherwise let the page backdrop show.
        _surface.Background = background.A == byte.MaxValue ? new SolidColorBrush(background) : null;
        Native.StyleSetFore((int)StylesCommon.Default, foreground);
        // ClearType needs opaque pixels in the native text target itself;
        // an opaque XAML backdrop alone is insufficient. Grayscale keeps the
        // palette's alpha (transparent normally, solid in high contrast).
        _view.SetBackgroundColor(background);
        Native.StyleClearAll();
        // StyleClearAll assigns the platform chrome color to line numbers.
        // Restore alpha after copying the default style.
        _view.SetBackgroundColor(background);
        ApplySyntaxColors();
        Native.StyleSetFore((int)StylesCommon.LineNumber, ToScintillaColor(palette[EditorColorRole.LineNumber]));
        Native.FontQuality = clearType ? WinUIEditor.FontQuality.QualityLcdOptimized
            : WinUIEditor.FontQuality.QualityAntialiased;
        Native.CaretFore = foreground;
        ApplyCaretLineAppearance();
        HideLineNumberGlow();
        _lineNumberReveal.BorderBrush = _accessibility.HighContrast ? null : _lineNumberGlow;
        ApplySelectionAppearance();
        ApplyReadingAids();
        UpdateLineNumberMargin();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplySelectionAppearance()
    {
        var color = _accessibility.HighContrast
            ? (Color)Application.Current.Resources["SystemColorHighlightColor"]
            : ThemeSettingsService.AppAccentColor;
        var background = unchecked((int)(0xff000000u | (uint)ToScintillaColor(color)));
        var foreground = unchecked((int)(0xff000000u | (uint)ToScintillaColor(_palette[EditorColorRole.SelectionText])));
        // Rectangular selection uses an additional range for each other row.
        // Keep all ranges consistent, including when Find holds focus.
        Native.SetElementColour(Element.SelectionBack, background);
        Native.SetElementColour(Element.SelectionAdditionalBack, background);
        Native.SetElementColour(Element.SelectionSecondaryBack, background);
        Native.SetElementColour(Element.SelectionInactiveBack, background);
        Native.SetElementColour(Element.SelectionInactiveAdditionalBack, background);
        Native.SetElementColour(Element.SelectionText, foreground);
        Native.SetElementColour(Element.SelectionAdditionalText, foreground);
        Native.SetElementColour(Element.SelectionSecondaryText, foreground);
        Native.SetElementColour(Element.SelectionInactiveText, foreground);
        Native.SetElementColour(Element.SelectionInactiveAdditionalText, foreground);
    }

    private void ApplyCaretLineAppearance()
    {
        // Scintilla's Base layer forces caret-line colors to full opacity.
        Native.CaretLineLayer = Layer.UnderText;
        var color = _palette[EditorColorRole.CaretLine];
        Native.SetElementColour(Element.CaretLineBack, ToScintillaColor(color) | color.A << 24);
        Native.CaretLineVisible = _displayLineHighlighter && !_accessibility.HighContrast;
    }

    private static int ToNativeFontSize(double size)
    {
        var fractional = Math.Round(size * 75); // XAML DIPs -> hundredths of a point
        if (double.IsNaN(fractional) || fractional < 1) return 1;
        return fractional >= int.MaxValue ? int.MaxValue : (int)fractional;
    }

    private void ApplyFont()
    {
        if (_disposed || _view == null) return;
        // Capture caret visibility while the previous line layout is still valid.
        Native.StyleSetSizeFractional((int)StylesCommon.Default, ToNativeFontSize(_fontSize));
        Native.StyleSetFont((int)StylesCommon.Default, FontFamily.Source);
        Native.StyleSetItalic((int)StylesCommon.Default, FontStyle != FontStyle.Normal);
        Native.StyleSetWeight((int)StylesCommon.Default, (WinUIEditor.FontWeight)FontWeight.Weight);
        // StyleClearAll copies the new default font to every style.
        ApplyTheme(force: true);
        // A new base font can move a match without changing the zoom ratio.
        TextLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateLineNumberMargin()
    {
        _lineNumberDigits = LineNumberDigits();
        var gutterPadding = _diffPreview || RightToLeftReadingOrder ? 12 : 8;
        var width = _displayLineNumbers
            ? Native.TextWidth((int)StylesCommon.LineNumber, new string('9', _lineNumberDigits)) +
                (int)Math.Round(gutterPadding * _dpiScale)
            : 0;
        Native.SetMarginWidthN(0, width);
        var gap = (int)Math.Round(6 * _dpiScale);
        // Keep text away from both viewport edges, including when the vertical
        // scrollbar is hidden. Native margins also constrain wrapping and hits.
        Native.MarginLeft = gap;
        Native.MarginRight = gap;
        _lineNumberReveal.Width = width / _dpiScale;
        UpdateLineNumberRevealLayout();
        _lineNumberReveal.Visibility = _displayLineNumbers ? Visibility.Visible : Visibility.Collapsed;
        if (!_displayLineNumbers) HideLineNumberGlow();
    }

    private int LineNumberDigits() => Math.Max(2, Native.LineCount.ToString().Length);

    private void OnNativeViewportGeometryChanged(object sender, object args)
    {
        UpdateLineNumberRevealLayout();
        // Reflow at a fixed scroll position need not raise SCN_UPDATEUI.
        QueueReadingAids();
        NotifyMarkdownViewportGeometryChanged();
    }
    private void OnNativeScrollStarted(object sender, object args)
    {
        InvalidateMarkdownFollowDispatch();
        ScrollStarted?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateLineNumberRevealLayout()
    {
        var bounds = _view.GutterBounds;
        var rtl = RightToLeftReadingOrder;
        // The native viewport excludes the vertical scrollbar. Keep the reveal
        // halfway into the physical gap at the gutter's text-facing edge.
        var gap = (rtl ? Native.MarginRight : Native.MarginLeft) / (2 * _dpiScale);
        var left = rtl ? bounds.Left - gap : bounds.Left + gap;
        var margin = new Thickness(left, 0, 0, 0);
        if (_lineNumberReveal.Margin != margin) _lineNumberReveal.Margin = margin;
    }

    private void OnEditorPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_view).Position;
        UpdateLineNumberGlow(point.X, point.Y);
    }

    private void OnEditorPointerExited(object sender, PointerRoutedEventArgs args) => HideLineNumberGlow();

    private void UpdateLineNumberGlow(double x, double y)
    {
        const double radius = 80;
        var height = _view.ActualHeight;
        var rtl = RightToLeftReadingOrder;
        var edge = _lineNumberReveal.Margin.Left + (rtl ? 0 : _lineNumberReveal.Width);
        var distance = Math.Abs(x - edge);
        if (!_displayLineNumbers || _accessibility.HighContrast || x < 0 || y < 0 || y >= height || distance >= radius)
        {
            HideLineNumberGlow();
            return;
        }

        // A short vertical gradient follows the pointer near the gutter edge.
        // A constant reveal border would draw a bright line across the whole editor.
        var center = y / height;
        var spread = radius / height;
        _lineNumberGlowStart.Offset = Math.Max(0, center - spread);
        _lineNumberGlowCenter.Offset = center;
        _lineNumberGlowEnd.Offset = Math.Min(1, center + spread);
        var alpha = (byte)Math.Round(150 * (1 - distance / radius));
        var glow = _palette[EditorColorRole.Foreground];
        _lineNumberGlowCenter.Color = Color.FromArgb(alpha, glow.R, glow.G, glow.B);
        var border = rtl ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
        if (_lineNumberReveal.BorderThickness != border) _lineNumberReveal.BorderThickness = border;
    }

    private void HideLineNumberGlow() => _lineNumberReveal.BorderThickness = new Thickness(0);

    private void OnNativeModified(int type, int position, int length, int linesAdded, int token)
    {
        if ((type & (int)ModificationFlags.ChangeStyle) != 0) InvalidateBraceStyles();
        var textChanged = (type & (int)TextModifications) != 0;
        if (textChanged) ContentVersion++;
        if ((type & (int)IndentationUndoNotifications) != 0) OnIndentationUndoNotification((ModificationFlags)type, token);
        if (!textChanged) return;
        ClearMarkdownSearchMatch();
        if (position <= DocumentTitle.SampleBytes) LeadingTextVersion++;
        _lastInsertionStart = (type & (int)ModificationFlags.InsertText) != 0 ? position : -1;
        _lastInsertionEnd = (long)position + length;
        if (_settingText) return;
        NotifyMarkdownModification(type, position, length);
        UpdateSyntaxStatus();
        if (position <= IndentationDetector.SampleBytes) QueueIndentationStatus();
        if (position <= DocumentLanguages.DetectionSampleBytes) QueueLanguageDetection();
        if (linesAdded != 0 && LineNumberDigits() != _lineNumberDigits)
            UpdateLineNumberMargin();
        TextChanging?.Invoke(this, EventArgs.Empty);
        TextChanged?.Invoke(this, new RoutedEventArgs());
    }

    private void OnNativeUpdateUI(Editor sender, UpdateUIEventArgs args)
    {
        var previous = _markdownUpdateUIContext;
        _markdownUpdateUIContext = CaptureMarkdownUpdateUI();
        try
        {
            InvalidateMarkdownSearchMatch();
            UpdateSyntaxStatus();
            if ((args.Updated & (int)(Update.Content | Update.Selection | Update.VScroll | Update.HScroll)) != 0) QueueReadingAids();
            // Scintilla reports a content update without a separate selection flag
            // when typing replaces a selection. The status bar still needs the
            // final caret/selection after that edit.
            if ((args.Updated & (int)(Update.Content | Update.Selection)) != 0) SelectionChanged?.Invoke(this, new RoutedEventArgs());
            if ((args.Updated & (int)(Update.VScroll | Update.HScroll)) != 0) ViewportChanged?.Invoke(this, EventArgs.Empty);
            if ((args.Updated & (int)Update.VScroll) != 0) NotifyMarkdownViewportChanged();
        }
        finally { _markdownUpdateUIContext = previous; }
    }

    private void OnSavePointReached(Editor sender, SavePointReachedEventArgs args) => ModificationStateChanged?.Invoke(this, EventArgs.Empty);
    private void OnSavePointLeft(Editor sender, SavePointLeftEventArgs args) => ModificationStateChanged?.Invoke(this, EventArgs.Empty);

    public void SetText(string text)
    {
        _settingText = true;
        try
        {
            // AddText is counted, unlike SetText, and preserves embedded NULs.
            var normalized = LineEndingUtility.ApplyLineEnding(text ?? string.Empty, LineEnding.Cr);
            Native.UndoCollection = false;
            Native.ClearAll();
            Native.Allocate(Encoding.UTF8.GetByteCount(normalized));
            Native.AddText(Encoding.UTF8.GetByteCount(normalized), normalized);
            Native.SetSel(0, 0);
            Native.EmptyUndoBuffer();
            Native.SetSavePoint();
            ResetDetectedIndentation();
            UpdateLineNumberMargin();
        }
        finally
        {
            Native.UndoCollection = true;
            _settingText = false;
            NotifyMarkdownReset();
        }
        TextChanged?.Invoke(this, new RoutedEventArgs());
    }

    internal Task LoadBaselineAsync(DocumentBaseline baseline, bool preserveUndo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        return LoadNativeDocumentAsync(async () =>
        {
            using var stream = await baseline.OpenReadStreamAsync(cancellationToken);
            using var input = stream.AsInputStream();
            await Native.LoadUtf8Async(input, checked((ulong)baseline.ByteLength), preserveUndo)
                .AsCompletionTask(cancellationToken);
        });
    }

    internal Task RestoreBaselineAsync(DocumentBaseline baseline, EditorJournalCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        return LoadNativeDocumentAsync(async () =>
        {
            using var stream = await baseline.OpenReadStreamAsync(cancellationToken);
            using var input = stream.AsInputStream();
            await Native.RestoreUtf8Async(input, checked((ulong)baseline.ByteLength), checkpoint)
                .AsCompletionTask(cancellationToken);
        });
    }

    private async Task LoadNativeDocumentAsync(Func<Task> loadAsync)
    {
        IDisposable inputDisable = null;
        Exception failure = null;
        _settingText = true;
        var syntaxInstallationFailed = false;
        try
        {
            inputDisable = AcquireInputDisable();
            var memoryPausedAtEntry = Native.SyntaxHighlightingPauseReason == EditorSyntaxPauseReason.Memory;
            await loadAsync();
            if (_disposed) return;
            // Native content has committed even if a later lexer allocation
            // fails. Publish its versions and selection exactly once.
            Native.SetEmptySelection(0);
            ContentVersion++;
            LeadingTextVersion++;
            ResetDetectedIndentation();
            UpdateLineNumberMargin();
            // A full load retries a preexisting pause, and a fresh attachment
            // needs its lexer. Keep a new post-publication OOM latched unless
            // a newer language/profile request actually requires installation.
            if (_syntaxInstallPending || memoryPausedAtEntry || Native.SyntaxHighlightingPauseReason != EditorSyntaxPauseReason.Memory)
            {
                try { InstallSyntaxProfile(); }
                catch { syntaxInstallationFailed = true; throw; }
            }
            // Reveal only after the final metrics are installed. A detached
            // editor must wait for its real DPI and viewport before shaping.
            if (!_view.IsViewportRestorePending)
            {
                if (_view.IsLoaded) Native.ScrollCaret();
                else if (!_diffPreview) SetScrollViewerInitPosition(0, 0);
            }
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            _settingText = false;
            // A rejected install remains pending for a future admission, rather
            // than retrying the same allocation inside this failure's unwind.
            try { DrainDeferredNativePresentation(failure, !syntaxInstallationFailed); }
            finally
            {
                inputDisable?.Dispose();
                NotifyMarkdownReset();
            }
        }
        if (!_disposed) TextChanged?.Invoke(this, new RoutedEventArgs());
    }

    internal EditorUtf8Reader AcquireDocumentReader() => Native.AcquireUtf8Reader();

    internal EditorUtf8Reader AcquireSaveReader() => _view.AcquireSaveReader();

    internal Windows.Storage.Streams.IBuffer ReadCurrentUtf8Range(long offset, int maxBytes) =>
        Native.ReadUtf8Range(offset, maxBytes);

    internal void StartJournal(DocumentJournal journal) => Native.StartJournal(journal.File.Path, Native.DocumentSequence);

    internal EditorJournalCheckpoint AcquireJournalCheckpoint() => Native.AcquireJournalCheckpoint();

    internal Task StopJournalAsync() => Native.StopJournalAsync().AsTask();

    internal bool IsJournalFaulted => Native.JournalFaulted;

    internal Task StartJournalFromCheckpointAsync(DocumentJournal journal, EditorJournalCheckpoint checkpoint,
        CancellationToken cancellationToken) => Native.StartJournalFromCheckpointAsync(journal.File.Path, checkpoint)
            .AsCompletionTask(cancellationToken);

    internal Task RotateJournalAsync(DocumentJournal journal, ulong expectedSequence,
        CancellationToken cancellationToken) => Native.RotateJournalAsync(journal.File.Path, expectedSequence)
            .AsCompletionTask(cancellationToken);

    public string GetText() => Native.GetText(Native.Length + 1);

    private string ReadRange(long start, long end)
    {
        var native = Native;
        var previousStart = native.TargetStart;
        var previousEnd = native.TargetEnd;
        var startSpace = native.TargetStartVirtualSpace;
        var endSpace = native.TargetEndVirtualSpace;
        try { native.SetTargetRange(start, end); return native.GetTargetText(); }
        finally
        {
            // SetTargetRange clears both virtual offsets, including when
            // restoring a reversed target between pages of a web search.
            native.SetTargetRange(previousStart, previousEnd);
            if (startSpace != 0) native.TargetStartVirtualSpace = startSpace;
            if (endSpace != 0) native.TargetEndVirtualSpace = endSpace;
        }
    }

    private long ReplaceRange(long start, long end, string text)
    {
        Native.SetTargetRange(start, end);
        return Native.ReplaceTarget(Encoding.UTF8.GetByteCount(text), text);
    }

    public string GetSelectedText() => Native.GetSelText();
    public void SelectAll() { if (CanSelect) Native.SelectAll(); }
    private enum UndoAction { None, CancelReplacement, Defer, CancelTransformation, History }

    private UndoAction CurrentUndoAction
    {
        get
        {
            if (_disposed || !CanSelect || HasPendingReplacementUndo) return UndoAction.None;
            if (HasPendingReplacement) return UndoAction.CancelReplacement;
            if (CanEdit)
            {
                if (HasCurrentLineTransformation) return UndoAction.CancelTransformation;
                return Native.CanUndo() ? UndoAction.History : UndoAction.None;
            }

            // A stale regex cannot publish after a selection change. A completed
            // zero-width no-op has no edit of its own. In either case Undo should
            // reach the same history entry as it would just after lease release.
            if (_replacement is { RegexActive: true } command &&
                command.Attachment == _view.DocumentAttachmentGeneration && Native.UndoCurrent > 0 &&
                (command.PublishedVersion == ContentVersion ||
                 command.Version == ContentVersion && command.SelectionBeforeEdit is { } before && before != Native.SelectionRevision))
                return UndoAction.Defer;
            return UndoAction.None;
        }
    }

    public void Undo()
    {
        switch (CurrentUndoAction)
        {
            case UndoAction.CancelReplacement:
                _replacement.Cancellation.Cancel();
                break;
            case UndoAction.Defer:
                var command = _replacement;
                command.Undo = new(Native.UndoCurrent, ContentVersion, Native.DocumentRevision,
                    CaptureSearchAdmission(command, forUndo: true));
                command.Cancellation.Cancel();
                break;
            case UndoAction.CancelTransformation:
                TryCancelLineTransformation();
                break;
            case UndoAction.History:
                Native.Undo();
                break;
        }
    }

    public void Redo() { if (CanEdit && CanRedo) Native.Redo(); }

    internal bool TryHandlePendingHistoryAlias(VirtualKey key, VirtualKeyModifiers modifiers)
    {
        if (!HasPendingReplacement && !HasCurrentLineTransformation && CurrentUndoAction != UndoAction.Defer) return false;
        if (key == VirtualKey.Back && modifiers == VirtualKeyModifiers.Menu)
        {
            Undo();
            return true;
        }
        // Leave the regular redo history alone until the pending command ends.
        return key == VirtualKey.Y && modifiers == VirtualKeyModifiers.Control;
    }

    public void ClearUndoQueue()
    {
        var modified = Native.Modify;
        Native.EmptyUndoBuffer();
        if (modified) MarkModified();
    }
    public void MarkSaved() => Native.SetSavePoint();
    public void MarkModified() => Native.UndoSavePoint = -1;

    // Scintilla's maintained UTF-16 line index avoids counting from the beginning
    // of a large document on every caret move.
    private long ToUtf16(long position)
    {
        var line = Native.LineFromPosition(position);
        return Native.IndexPositionFromLine(line, LineCharacterIndexType.Utf16)
            + Native.CountCodeUnits(Native.PositionFromLine(line), position);
    }

    private long FromUtf16(long position)
    {
        position = Math.Max(0, Math.Min(position,
            Native.IndexPositionFromLine(Native.LineCount, LineCharacterIndexType.Utf16)));
        var line = Native.LineFromIndexPosition(position, LineCharacterIndexType.Utf16);
        var start = Native.PositionFromLine(line);
        var index = Native.IndexPositionFromLine(line, LineCharacterIndexType.Utf16);
        var result = Native.PositionRelativeCodeUnits(start, position - index);
        if (result < 0) return Native.Length;
        // CountCodeUnits excludes an incomplete final scalar. A smaller round
        // trip identifies the API's surrogate midpoint, without mistaking a
        // standalone malformed byte for a continuation inside a valid scalar.
        if (Native.CountCodeUnits(start, result) < position - index)
            result = Native.PositionRelativeCodeUnits(result, 1);
        return result;
    }

    public void GetTextSelectionPosition(out int startPosition, out int endPosition)
    {
        startPosition = checked((int)ToUtf16(Native.SelectionStart));
        endPosition = checked((int)ToUtf16(Native.SelectionEnd));
    }

    public void SetTextSelectionPosition(int startPosition, int endPosition) => Native.SetSel(FromUtf16(startPosition), FromUtf16(endPosition));

    internal void RestoreTextSelectionPosition(int startPosition, int endPosition)
    {
        // The saved viewport is applied at first paint. Reset selection mode
        // and notify the text store without measuring a temporary viewport.
        var start = FromUtf16(startPosition);
        var end = FromUtf16(endPosition);
        Native.SetEmptySelection(end);
        Native.Anchor = start;
    }

    public void GetLineColumnSelection(out int startLineIndex, out int endLineIndex,
        out int startColumnIndex, out int endColumnIndex, out int selectedCount,
        out int lineCount, LineEnding lineEnding = LineEnding.Crlf)
    {
        var start = Native.SelectionStart;
        var end = Native.SelectionEnd;
        var startLine = Native.LineFromPosition(start);
        var endLine = Native.LineFromPosition(end);
        startLineIndex = checked((int)startLine + 1);
        endLineIndex = checked((int)endLine + 1);
        startColumnIndex = checked((int)Native.CountCodeUnits(Native.PositionFromLine(startLine), start) + 1);
        endColumnIndex = start == end ? startColumnIndex : checked((int)Native.CountCodeUnits(Native.PositionFromLine(endLine), end) + 1);
        long selectedLength = 0;
        for (var selection = 0; selection < Native.Selections; selection++)
        {
            var rangeStart = Native.GetSelectionNStart(selection);
            var rangeEnd = Native.GetSelectionNEnd(selection);
            if (rangeEnd == rangeStart) continue;
            selectedLength += ToUtf16(rangeEnd) - ToUtf16(rangeStart);
            if (lineEnding == LineEnding.Crlf)
            {
                selectedLength += Native.LineFromPosition(rangeEnd) - Native.LineFromPosition(rangeStart);
            }
        }
        selectedCount = checked((int)selectedLength);
        lineCount = checked((int)Native.LineCount);
        if (end > start && endColumnIndex == 1)
        {
            endLineIndex--;
            endColumnIndex = checked((int)Native.CountCodeUnits(Native.PositionFromLine(endLine - 1), Native.GetLineEndPosition(endLine - 1)) + 1);
        }
    }

    public bool GoTo(int line)
    {
        if (!CanSelect || line < 1 || line > Native.LineCount) return false;
        Native.GotoLine(line - 1);
        MarkdownNavigateRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public double GetSingleLineHeight() => Native.TextHeight(0);
    public double GetFontZoomFactor() => _fontZoomFactor;
    public void SetFontZoomFactor(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return;
        value = Math.Max(_minimumZoomFactor, Math.Min(_maximumZoomFactor, Math.Round(value)));
        FontSize = value * ApplicationPreferences.EditorFontSize / 100;
    }

    public void GetScrollViewerPosition(out double horizontalOffset, out double verticalOffset)
    {
        // A tab that was never shown keeps the offsets it was restored with.
        if (_view.IsViewportRestorePending)
        {
            horizontalOffset = _horizontalOffset;
            verticalOffset = _verticalOffset;
            return;
        }
        horizontalOffset = _view.DisplayHorizontalOffset;
        verticalOffset = Native.FirstVisibleLine * GetSingleLineHeight() / _dpiScale + _view.DisplayVerticalOffset;
    }

    public void GetViewportAnchor(out int? documentLine, out int subLine)
    {
        if (_view.IsViewportRestorePending)
        {
            documentLine = _firstVisibleDocumentLine;
            subLine = _firstVisibleSubLine;
            return;
        }
        var row = Native.FirstVisibleLine;
        documentLine = (int)Native.DocLineFromVisible(row);
        subLine = (int)(row - Native.VisibleFromDocLine(documentLine.Value));
    }

    public void SetScrollViewerInitPosition(double horizontalOffset, double verticalOffset,
        int? documentLine = null, int subLine = 0, bool preservePreferredColumn = false, double rowOffset = 0)
    {
        _horizontalOffset = horizontalOffset; _verticalOffset = verticalOffset;
        // A missing anchor follows the caret: V1 import has only RichEdit pixel
        // offsets, and automatic .LOG insertion must show the new entry.
        _firstVisibleDocumentLine = documentLine;
        _firstVisibleSubLine = subLine;
        _view.RestoreViewport(horizontalOffset, documentLine ?? -1, subLine, rowOffset, preservePreferredColumn);
    }

    internal double FirstVisibleRowOffset => _view.DisplayVerticalOffset;

    public new bool Focus(FocusState state) => _view.Focus(state);
    public void ResetFocusAndScrollToPreviousPosition() => _view.Focus(FocusState.Programmatic);
    public void TypeText(string text) => TryTypeText(text);

    partial void BeforePasteText();
    partial void ValidateClipboardPaste(string text);

    private bool TryTypeText(string text, bool notifyOnFailure = true)
    {
        if (!CanEdit) return false;
        try
        {
            BeforePasteText();
            Native.PasteText(LineEndingUtility.ApplyLineEnding(text, LineEnding.Cr));
            return true;
        }
        catch (Exception ex) when (ex is OutOfMemoryException || ex.HResult == unchecked((int)0x8007050C)) // ERROR_IMPLEMENTATION_LIMIT
        {
            if (notifyOnFailure) NotificationCenter.Instance.PostNotification(ex.Message, 3500);
            return false;
        }
    }

    public void DeleteSelection()
    {
        if (CanEdit && HasSelection) Native.Clear();
    }
    public void SelectCurrentLine()
    {
        if (!CanSelect) return;
        var line = Native.LineFromPosition(Native.CurrentPos);
        Native.SetSel(Native.PositionFromLine(line), Native.PositionFromLine(line + 1));
    }

    public void SmartlyTrimTextSelection()
    {
        if (!CanSelect || !HasSelection) return;
        GetClipboardText(smartCopy: true, out var start, out var end, out var selectionChanges);
        if (selectionChanges) ApplyClipboardSelection(start, end);
    }

    // Computing a clipboard payload never expands or trims native selection.
    // Only a successful clipboard transaction may commit the returned range.
    internal string GetClipboardText(bool smartCopy, out long start, out long end, out bool selectionChanges)
    {
        start = Native.SelectionStart;
        end = Native.SelectionEnd;
        selectionChanges = false;
        if (!HasSelection)
        {
            var line = Native.LineFromPosition(Native.CurrentPos);
            start = Native.PositionFromLine(line);
            end = Native.PositionFromLine(line + 1);
            if (end < 0) end = Native.Length;
            selectionChanges = true;
            // Match Scintilla's selected-text policy so NUL-terminated clipboard readers keep the suffix.
            return Native.GetLine(line).Replace('\0', ' ');
        }
        var text = GetSelectedText();
        if (!smartCopy || Native.SelectionIsRectangle || Native.Selections != 1 || string.IsNullOrWhiteSpace(text)) return text;
        var trimmedStart = text.AsSpan().TrimStart(" \t\r");
        var leading = text.AsSpan(0, text.Length - trimmedStart.Length);
        var offset = leading.LastIndexOf('\r') + 1;
        var trailing = trimmedStart.Length - trimmedStart.TrimEnd(" \t\r").Length;
        start += Encoding.UTF8.GetByteCount(text.AsSpan(0, offset));
        end -= Encoding.UTF8.GetByteCount(text.AsSpan(text.Length - trailing));
        selectionChanges = offset != 0 || trailing != 0;
        return text.Substring(offset, text.Length - offset - trailing);
    }

    internal void ApplyClipboardSelection(long start, long end)
    {
        if (CanSelect) Native.SetSel(start, end);
    }

    public Task PastePlainTextFromWindowsClipboardAsync(TextControlPasteEventArgs args) =>
        PastePlainTextFromWindowsClipboardAsync(args, null);

    internal Task PastePlainTextFromWindowsClipboardForCommandAsync(Func<bool> canExecute) =>
        PastePlainTextFromWindowsClipboardAsync(null, canExecute);

    private void OnCoreUnloaded(object sender, RoutedEventArgs e)
    {
        _loadGeneration++;
        if (!KeepReplacementOnViewExit()) _replacement?.Cancellation.Cancel();
    }

    private async Task PastePlainTextFromWindowsClipboardAsync(TextControlPasteEventArgs args, Func<bool> canExecute)
    {
        if (args != null) args.Handled = true;
        canExecute ??= CaptureOwnerCommandAdmission?.Invoke();
        if (!CanEdit || canExecute?.Invoke() == false) return;
        var wasLoaded = IsLoaded;
        var loadGeneration = _loadGeneration;
        var attachment = _view.DocumentAttachmentGeneration;
        var documentRevision = Native.DocumentRevision;
        var selectionRevision = Native.SelectionRevision;
        var contentVersion = ContentVersion;
        var disableGeneration = _inputDisableState.Generation;
        var inputDisableGeneration = _inputDisableGeneration;
        try
        {
            var data = Clipboard.GetContent();
            if (data.Contains(StandardDataFormats.Text))
            {
                var text = await data.GetTextAsync();
                ValidateClipboardPaste(text);
                if (CanEdit &&
                    attachment == _view.DocumentAttachmentGeneration &&
                    Native.DocumentRevision == documentRevision &&
                    Native.SelectionRevision == selectionRevision &&
                    ContentVersion == contentVersion &&
                    _inputDisableState.Generation == disableGeneration &&
                    _inputDisableGeneration == inputDisableGeneration &&
                    _loadGeneration == loadGeneration &&
                    (!wasLoaded || IsLoaded) &&
                    canExecute?.Invoke() != false)
                {
                    TypeText(text);
                }
            }
        }
        catch (Exception ex) { LoggingService.LogError($"[{nameof(TextEditorCore)}] Paste failed: {ex.Message}"); }
    }

    private void OnEditorPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!IsInputEnabled || !IsDiffOwnerAdmitted) return;
        // Apply the preceding closer before TSF observes the next key and
        // snapshots its insertion range. Editing between KeyDown and TextUpdating
        // can otherwise cancel that key's pending text update.
        if (_typedIndentationQueued) FlushTypedIndentation();
        if (args.Handled) return;
        // Handle only pending edits here. Outside that case these aliases
        // retain Scintilla's native key routing, including its text-store queue.
        if ((args.Key is VirtualKey.Back or VirtualKey.Y) && (_lineTransformation != null || _replacement != null) &&
            TryHandlePendingHistoryAlias(args.Key, KeyboardCommandHandler.GetCurrentModifiers()))
        {
            args.Handled = true;
            return;
        }
        // A lock covers one TSF update, while composition spans multiple
        // updates. Keep indentation keys on the native input path in both
        // cases, including its queue for keys received during a lock.
        if (args.Key is VirtualKey.Back or VirtualKey.Tab or VirtualKey.Enter
            && (_view.IsComposing || _view.HasTextStoreLock)) return;
        if (HandleEditorCommand(args.Key, KeyboardCommandHandler.GetCurrentModifiers())) args.Handled = true;
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (!IsInputEnabled || !IsDiffOwnerAdmitted) return;
        var properties = args.GetCurrentPoint(_view).Properties;
        if (!args.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) ||
            args.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift) || properties.IsHorizontalMouseWheel)
        {
            return;
        }

        var delta = properties.MouseWheelDelta;
        if (delta > 0) IncreaseFontSize(0.1); else if (delta < 0) DecreaseFontSize(0.1);
        args.Handled = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _replacement?.Cancellation.Cancel();
        DiffOwnerCommandAdmission = null;
        CaptureOwnerCommandAdmission = null;
        ClearMarkdownSearchMatch();
        UnhookInputEnablement();
        RetireInputDisable();
        if (_indentationStatusTimer != null)
        {
            _indentationStatusTimer.Stop();
            _indentationStatusTimer.Tick -= OnIndentationStatusTick;
        }
        UnhookExternalEvents();
        _view.ModificationSummary -= OnNativeModified;
        Native.CharAdded -= OnNativeCharAdded;
        Native.UpdateUI -= OnNativeUpdateUI;
        Native.Painted -= OnNativeMarkdownPainted;
        AfterFindReflow(null);
        Loaded -= MarkdownViewport_Loaded;
        Unloaded -= MarkdownViewport_Unloaded;
        Unloaded -= OnCoreUnloaded;
        _markdownViewportAwaitingLayout = false;
        _readingTimer?.Stop();
        if (_readingTimer != null) _readingTimer.Tick -= ReadingTimer_Tick;
        Loaded -= ReadingAids_Loaded;
        Unloaded -= ReadingAids_Unloaded;
        Native.SavePointReached -= OnSavePointReached;
        Native.SavePointLeft -= OnSavePointLeft;
        _view.PreviewKeyDown -= OnEditorPreviewKeyDown;
        _view.PointerWheelChanged -= OnPointerWheelChanged;
        RemoveHandler(PointerMovedEvent, new PointerEventHandler(OnEditorPointerMoved));
        RemoveHandler(PointerExitedEvent, new PointerEventHandler(OnEditorPointerExited));
        _view.DpiChanged -= OnNativeDpiChanged;
        _view.ViewportGeometryChanged -= OnNativeViewportGeometryChanged;
        _view.ScrollStarted -= OnNativeScrollStarted;
        Loading -= OnLoading;
        ActualThemeChanged -= OnActualThemeChanged;
        ThemeSettingsService.OnThemeChanged -= OnAppThemeChanged;
        _accessibility.HighContrastChanged -= OnHighContrastChanged;
        // Free the text now, not at the next GC. A read lease or journal refuses this.
        try { Native.DetachDocument(); }
        catch (Exception ex) { LoggingService.LogError($"[{nameof(TextEditorCore)}] Document release failed: {ex.Message}"); }
    }
}
