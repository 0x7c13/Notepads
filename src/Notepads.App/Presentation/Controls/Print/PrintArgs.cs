// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Controls.Markdown;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Workspace;
using Windows.ApplicationModel.Resources;
using Windows.Foundation;
using Windows.Graphics.Printing;
using Windows.Graphics.Printing.OptionDetails;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Printing;

namespace Notepads.Presentation.Controls.Print;

public static partial class PrintArgs
{
    private const string MarkdownFormatOption = "MarkdownFormat";
    private const string MarkdownPreview = "Preview";
    private const string MarkdownSource = "Source";
    private const string LeftMargin = "LeftMargin";
    private const string TopMargin = "TopMargin";
    private const string HeaderText = "HeaderText";
    private const string FooterText = "FooterText";

    internal sealed record Document(string Text, bool RightToLeft, bool IsMarkdown, StorageFile File);
    private readonly record struct TextOptions(double HorizontalMargin, double VerticalMargin, string Header, string Footer);
    private readonly record struct PageSettings(Size Paper, Rect ImageableArea, TextOptions Options, bool RenderMarkdown);
    private sealed record PrintPage(FrameworkElement TextPage, MarkdownPrintRenderer Renderer = null,
        MarkdownPrintRenderer.PageImage Image = null)
    {
        public FrameworkElement Create() => TextPage ?? Renderer.CreatePage(Image);

        public void Submit(double decodeScale, Action<UIElement> addPage)
        {
            if (Renderer == null)
                addPage(TextPage);
            else
                Renderer.SubmitPage(Image, decodeScale, addPage);
        }
    }

    // Published before ShowPrintUIAsync. Only the UI dispatcher changes the
    // active request; Windows callbacks carry this same request identity.
    private sealed class PrintRequest(IPrintDocumentSource source, CoreDispatcher dispatcher,
        bool hasMarkdown, TextOptions options)
    {
        private readonly object _optionGate = new();
        private int _claimed;
        private bool _closed;
        private PrintTaskOptionDetails _details;
        private TypedEventHandler<PrintTaskOptionDetails, PrintTaskOptionChangedEventArgs> _optionChanged;

        public IPrintDocumentSource Source { get; } = source;
        public CoreDispatcher Dispatcher { get; } = dispatcher;
        public bool HasMarkdown { get; } = hasMarkdown;
        public TextOptions Options { get; } = options;
        public MarkdownPrintNoteSnapshots NoteSnapshots { get; } = new();
        public PrintTaskOptionDetails Details => Volatile.Read(ref _details);
        public Size? ErrorPreviewPaper { get; set; }
        public bool PaginationErrorShown { get; set; }
        public bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;

        public bool Listen(PrintTaskOptionDetails details,
            TypedEventHandler<PrintTaskOptionDetails, PrintTaskOptionChangedEventArgs> handler)
        {
            lock (_optionGate)
            {
                if (_closed)
                    return false;
                details.OptionChanged += handler;
                _details = details;
                _optionChanged = handler;
                return true;
            }
        }

        public void Close()
        {
            lock (_optionGate)
            {
                _closed = true;
                if (_details == null)
                    return;
                try { _details.OptionChanged -= _optionChanged; }
                catch (Exception error) { LoggingService.LogException(error); }
                finally
                {
                    _optionChanged = null;
                    _details = null;
                }
            }
        }
    }

    private sealed class Pagination(PageSettings settings)
    {
        public PageSettings Settings { get; } = settings;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource<List<PrintPage>> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<List<PrintPage>> Pages => Completion.Task;
    }

    private static TextOptions _textOptions = new(0.075, 0.03, string.Empty, string.Empty);
    private static Page _sourcePage;
    private static PrintDocument _printDocument;
    private static IPrintDocumentSource _printDocumentSource;
    private static PrintRequest _activeRequest;
    private static Document[] _documents = [];
    private static bool _hasMarkdown;
    private static Pagination _pagination;
    private static Task _retirement = Task.CompletedTask;
    private static FrameworkElement _previewPage;
    private static Canvas PrintCanvas => (Canvas)_sourcePage.FindName("PrintCanvas");
    private static readonly ResourceLoader _resourceLoader = ResourceLoader.GetForCurrentView();

    internal static IReadOnlyList<Document> PreparedDocuments => _documents;

    public static bool PreparePrintContent(ITextEditor[] textEditors)
    {
        if (_printDocument == null || _activeRequest != null)
            return false;

        var documents = new List<Document>();
        _hasMarkdown = false;
        foreach (var editor in textEditors)
        {
            var text = editor.GetText();
            if (string.IsNullOrEmpty(text))
                continue;
            var isMarkdown = FileTypeUtility.IsPreviewSupported(editor.FileType, editor.DocumentLanguage?.Id);
            documents.Add(new Document(text, editor.GetTextEditorStateMetaData().RightToLeftReadingOrder,
                isMarkdown, isMarkdown ? editor.EditingFile : null));
            _hasMarkdown |= isMarkdown;
        }
        _documents = documents.ToArray();
        return _documents.Length != 0;
    }

    public static void RegisterForPrinting(Page sourcePage)
    {
        _sourcePage = sourcePage;
        _printDocument = new PrintDocument();
        _printDocumentSource = _printDocument.DocumentSource;
        _printDocument.Paginate += CreatePrintPreviewPages;
        _printDocument.GetPreviewPage += GetPrintPreviewPage;
        _printDocument.AddPages += AddPrintPages;
        PrintManager.GetForCurrentView().PrintTaskRequested += PrintTaskRequested;
    }

    public static void UnregisterForPrinting(Page sourcePage = null)
    {
        if (_printDocument == null || (sourcePage != null && !ReferenceEquals(_sourcePage, sourcePage)))
            return;

        _printDocument.Paginate -= CreatePrintPreviewPages;
        _printDocument.GetPreviewPage -= GetPrintPreviewPage;
        _printDocument.AddPages -= AddPrintPages;
        PrintManager.GetForCurrentView().PrintTaskRequested -= PrintTaskRequested;
        CloseRequest(Interlocked.Exchange(ref _activeRequest, null));
        _documents = [];
        _hasMarkdown = false;
        _printDocumentSource = null;
        _printDocument = null;
        _sourcePage = null;
    }

    private static void RemovePreviewPage()
    {
        if (_previewPage == null)
            return;
        PrintCanvas.Children.Remove(_previewPage);
        _previewPage = null;
    }

    private static void ClearPages()
    {
        var pagination = _pagination;
        _pagination = null;
        _previewPage = null;
        if (pagination != null)
            _retirement = RetirePaginationAsync(pagination);
        PrintCanvas.Children.Clear();
    }

    private static async Task RetirePaginationAsync(Pagination pagination)
    {
        try
        {
            // A throwing cancellation callback must not release the retirement gate.
            try { pagination.Cancellation.Cancel(); }
            catch (AggregateException error) { LoggingService.LogException(error); }
            (await pagination.Pages).FirstOrDefault(page => page.Renderer != null)?.Renderer.Dispose();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { LoggingService.LogException(error); }
        finally { pagination.Cancellation.Dispose(); }
    }

    private static void CloseRequest(PrintRequest request)
    {
        request?.Close();
        try { ClearPages(); }
        finally
        {
            if (request != null)
                _retirement = RetireNoteSnapshotsAsync(_retirement, request.NoteSnapshots);
        }
    }

    private static async Task RetireNoteSnapshotsAsync(Task retired, MarkdownPrintNoteSnapshots snapshots)
    {
        try
        {
            try { await retired; }
            finally { await snapshots.DisposeAsync(); }
        }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    private static Pagination GetPagination(PrintTaskOptions options, bool retryFailed = false)
    {
        var description = options.GetPageDescription(0);
        var details = PrintTaskOptionDetails.GetFromPrintTaskOptions(options);
        var renderMarkdown = _hasMarkdown &&
            (!details.Options.TryGetValue(MarkdownFormatOption, out var format) || !Equals(format.Value, MarkdownSource));
        var settings = new PageSettings(description.PageSize, description.ImageableRect, ReadTextOptions(details), renderMarkdown);

        if (_pagination?.Settings == settings && (!retryFailed || !_pagination.Pages.IsFaulted))
            return _pagination;

        var snapshots = _activeRequest.NoteSnapshots;
        ClearPages();
        var pagination = new Pagination(settings);
        _pagination = pagination;
        _ = CompletePaginationAsync(pagination, _retirement, PrintCanvas, _documents, snapshots);
        return pagination;
    }

    private static async Task CompletePaginationAsync(Pagination pagination, Task retired, Canvas canvas, Document[] documents,
        MarkdownPrintNoteSnapshots snapshots)
    {
        var token = pagination.Cancellation.Token;
        try
        {
            await retired;
            token.ThrowIfCancellationRequested();
            pagination.Completion.SetResult(await PaginateAsync(canvas, documents, pagination.Settings, token, snapshots));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            pagination.Completion.SetCanceled(token);
        }
        catch (Exception error)
        {
            pagination.Completion.SetException(error);
        }
    }

    private static async Task<List<PrintPage>> PaginateAsync(Canvas canvas, Document[] documents,
        PageSettings settings, CancellationToken token, MarkdownPrintNoteSnapshots snapshots)
    {
        var pages = new List<PrintPage>();
        var options = settings.Options;
        var horizontalMargin = settings.Paper.Width * options.HorizontalMargin;
        var verticalMargin = settings.Paper.Height * options.VerticalMargin;
        var left = Math.Max(horizontalMargin, settings.ImageableArea.Left);
        var top = Math.Max(verticalMargin, settings.ImageableArea.Top);
        var printable = new Rect(left, top,
            Math.Max(0, Math.Min(settings.Paper.Width - horizontalMargin, settings.ImageableArea.Right) - left),
            Math.Max(0, Math.Min(settings.Paper.Height - verticalMargin, settings.ImageableArea.Bottom) - top));
        var font = new FontFamily(ApplicationPreferences.EditorFontFamily);
        var fontSize = ApplicationPreferences.EditorFontSize;
        var renderer = new MarkdownPrintRenderer(canvas, settings.Paper, printable, options.Header, options.Footer,
            font, fontSize);
        var extensions = MarkdownSourceSession.ExtensionsFor(ApplicationPreferences.MarkdownFrontMatterView);
        try
        {
            foreach (var document in documents)
            {
                token.ThrowIfCancellationRequested();
                if (settings.RenderMarkdown && document.IsMarkdown)
                {
                    var images = await renderer.RenderAsync(document.Text, document.File, extensions, token, snapshots);
                    if (images.Count == 0)
                        pages.Add(new PrintPage(null, renderer));
                    foreach (var image in images)
                        pages.Add(new PrintPage(null, renderer, image));
                    continue;
                }

                foreach (var page in PaginateText(canvas, document, settings.Paper, printable,
                    options.Header, options.Footer, token))
                {
                    pages.Add(new PrintPage(page));
                    if (pages.Count % 8 == 0)
                    {
                        await Task.Yield();
                        token.ThrowIfCancellationRequested();
                    }
                }
            }
            return pages;
        }
        catch
        {
            renderer.Dispose();
            foreach (var page in pages)
            {
                if (page.TextPage != null)
                    canvas.Children.Remove(page.TextPage);
            }
            throw;
        }
    }

    internal static PrintPageFormat CreateTextPage(Document document, string header, string footer) =>
        new(document.Text, new FontFamily(ApplicationPreferences.EditorFontFamily), ApplicationPreferences.EditorFontSize,
            header, footer, document.RightToLeft);

    internal static IEnumerable<FrameworkElement> PaginateText(Canvas canvas, Document document, Size paper,
        Rect printable, string header, string footer, CancellationToken token)
    {
        if (printable.Width <= 1 || printable.Height <= 1)
            throw new InvalidOperationException("The printable area has no room for text.");
        var font = new FontFamily(ApplicationPreferences.EditorFontFamily);
        var fontSize = ApplicationPreferences.EditorFontSize;
        FrameworkElement page = new PrintPageFormat(document.Text, font, fontSize, header, footer, document.RightToLeft);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            page.Width = paper.Width;
            page.Height = paper.Height;
            var area = (Grid)page.FindName("PrintableArea");
            area.Margin = new Thickness(printable.Left, printable.Top,
                paper.Width - printable.Right, paper.Height - printable.Bottom);
            canvas.Children.Add(page);
            yield return page; // The caller now owns cleanup, including failed layout.
            canvas.UpdateLayout();

            var overflow = (RichTextBlockOverflow)page.FindName("ContinuationPageLinkedContainer");
            if (!overflow.HasOverflowContent || overflow.Visibility != Visibility.Visible)
                yield break;
            // The first page can advance in its RichTextBlock even if its
            // overflow section has no room. Continuation pages must advance.
            if (page is ContinuationPageFormat &&
                !(overflow.ContentStart is { } start && overflow.ContentEnd is { } end && end.Offset > start.Offset))
                throw new InvalidOperationException("The printable area has no room for text.");
            page = new ContinuationPageFormat(overflow, font, fontSize, header, footer);
        }
    }

    private static bool IsCurrent(PrintDocument document, Pagination pagination) =>
        document == _printDocument && pagination == _pagination && _activeRequest != null;

    private static async void CreatePrintPreviewPages(object sender, PaginateEventArgs e)
    {
        var document = (PrintDocument)sender;
        var request = _activeRequest;
        if (document != _printDocument || request == null)
            return;

        Pagination pagination = null;
        try
        {
            pagination = GetPagination(e.PrintTaskOptions, retryFailed: true);
            var pages = await pagination.Pages;
            if (IsCurrent(document, pagination))
            {
                request.ErrorPreviewPaper = null;
                document.SetPreviewPageCount(pages.Count, PreviewPageCountType.Final);
                UpdatePaginationError(false);
            }
        }
        catch (OperationCanceledException) when (pagination != null && !IsCurrent(document, pagination)) { }
        catch (Exception error)
        {
            if (ReferenceEquals(request, _activeRequest) &&
                (pagination == null || IsCurrent(document, pagination)))
            {
                ReportFailure(error);
                request.ErrorPreviewPaper = (pagination ?? _pagination)?.Settings.Paper ?? new Size(816, 1056);
                UpdatePaginationError(true);
                try
                {
                    document.SetPreviewPageCount(1, PreviewPageCountType.Final);
                }
                catch (Exception publicationError) { LoggingService.LogException(publicationError); }
            }
        }
    }

    private static async void GetPrintPreviewPage(object sender, GetPreviewPageEventArgs e)
    {
        var document = (PrintDocument)sender;
        var request = _activeRequest;
        var pagination = _pagination;
        if (document != _printDocument || request == null)
            return;

        var number = 0;
        try
        {
            number = e.PageNumber;
            if (request.ErrorPreviewPaper is { } paper)
            {
                if (number == 1)
                    SetPreviewPage(document, number, CreateErrorPage(paper), requiresAttachment: true);
                return;
            }
            if (pagination == null)
                return;
            var pages = await pagination.Pages;
            var index = number - 1;
            if (!IsCurrent(document, pagination) || (uint)index >= (uint)pages.Count)
                return;
            var entry = pages[index];
            SetPreviewPage(document, number, entry.Create(), requiresAttachment: entry.Renderer != null);
        }
        catch (OperationCanceledException) when (!IsCurrent(document, pagination)) { }
        catch (Exception error)
        {
            if (!IsCurrent(document, pagination))
                return;
            if (pagination?.Pages.IsFaulted == true && number == 1)
            {
                try { SetPreviewPage(document, number, CreateErrorPage(pagination.Settings.Paper), requiresAttachment: true); }
                catch (Exception publicationError) { LoggingService.LogException(publicationError); }
            }
            else
                ReportFailure(error);
        }
    }

    private static void SetPreviewPage(PrintDocument document, int number, FrameworkElement page, bool requiresAttachment)
    {
        RemovePreviewPage();
        if (requiresAttachment)
        {
            _previewPage = page;
            PrintCanvas.Children.Add(page);
            PrintCanvas.UpdateLayout();
        }
        document.SetPreviewPage(number, page);
    }

    private static FrameworkElement CreateErrorPage(Size paper) => new Border
    {
        Width = paper.Width,
        Height = paper.Height,
        Background = new SolidColorBrush(Colors.White),
        HighContrastAdjustment = ElementHighContrastAdjustment.None,
        Child = new TextBlock
        {
            Text = _resourceLoader.GetString("Print_NotificationMsg_PrintFailed"),
            Foreground = new SolidColorBrush(Colors.Black),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(32),
        },
    };

    private static void UpdatePaginationError(bool failed)
    {
        var request = _activeRequest;
        if (request == null || request.PaginationErrorShown == failed)
            return;
        try
        {
            var optionId = request.HasMarkdown ? MarkdownFormatOption : HeaderText;
            if (request.Details?.Options.TryGetValue(optionId, out var option) == true)
            {
                option.ErrorText = failed ? _resourceLoader.GetString("Print_NotificationMsg_PrintFailed") : string.Empty;
                request.PaginationErrorShown = failed;
            }
        }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    private static async void AddPrintPages(object sender, AddPagesEventArgs e)
    {
        var document = (PrintDocument)sender;
        var request = _activeRequest;
        Pagination pagination = null;
        try
        {
            if (document != _printDocument || request == null)
                return;
            pagination = GetPagination(e.PrintTaskOptions);
            var pages = await pagination.Pages;
            if (!IsCurrent(document, pagination))
                return;

            RemovePreviewPage();
            var selected = SelectPages(e.PrintTaskOptions.CustomPageRanges, pages.Count)
                .Select(index => pages[index]).ToArray();
            var decodeScale = MarkdownPrintRenderer.SubmissionScale(selected.Sum(page => page.Image?.PixelCount ?? 0));
            void AddIfCurrent(UIElement page)
            {
                // Arranging a rendered page can run XAML callbacks before AddPage.
                if (IsCurrent(document, pagination))
                    document.AddPage(page);
            }
            foreach (var page in selected)
            {
                if (!IsCurrent(document, pagination))
                    return;
                page.Submit(decodeScale, AddIfCurrent);
            }
        }
        catch (OperationCanceledException) when (!ReferenceEquals(request, _activeRequest) ||
            (pagination != null && (pagination.Cancellation.IsCancellationRequested || !IsCurrent(document, pagination)))) { }
        catch (Exception error)
        {
            if (ReferenceEquals(request, _activeRequest))
                ReportFailure(error);
            else
                LoggingService.LogException(error);
        }
        finally
        {
            // This releases the Windows callback even when rendering failed. A
            // failed pagination is surfaced in the dialog before submission.
            try { document.AddPagesComplete(); }
            catch (Exception error) { LoggingService.LogException(error); }
        }
    }

    internal static IEnumerable<int> SelectPages(IList<PrintPageRange> ranges, int count)
    {
        if (ranges == null || ranges.Count == 0)
        {
            for (var index = 0; index < count; index++)
                yield return index;
            yield break;
        }

        var seen = new HashSet<int>();
        foreach (var range in ranges)
        {
            var first = range.FirstPageNumber;
            var last = range.LastPageNumber;
            var lower = Math.Max(1, Math.Min(first, last));
            var upper = Math.Min(count, Math.Max(first, last));
            if (lower > upper)
                continue;

            var step = first <= last ? 1 : -1;
            var start = step > 0 ? lower : upper;
            var end = step > 0 ? upper : lower;
            for (var page = start; ; page += step)
            {
                if (seen.Add(page))
                    yield return page - 1;
                if (page == end)
                    break;
            }
        }
    }

    private static void PrintTaskRequested(PrintManager sender, PrintTaskRequestedEventArgs e)
    {
        var request = Volatile.Read(ref _activeRequest);
        if (request == null || !request.TryClaim())
            return;

        var ready = new TaskCompletionSource<PrintTask>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var task = e.Request.CreatePrintTask("Notepads", async args =>
            {
                PrintTaskSourceRequestedDeferral deferral = null;
                try
                {
                    deferral = args.GetDeferral();
                    var createdTask = await ready.Task;
                    if (ReferenceEquals(request, Volatile.Read(ref _activeRequest)) &&
                        ConfigureOptions(request, createdTask.Options))
                        args.SetSource(request.Source);
                }
                catch (Exception error)
                {
                    _ = DispatchPrintCallbackAsync(request, () => FinishRequest(request, error));
                }
                finally
                {
                    try { deferral?.Complete(); }
                    catch (Exception error)
                    {
                        _ = DispatchPrintCallbackAsync(request, () => FinishRequest(request, error));
                    }
                }
            });
            // A task can finish without ever requesting its document source.
            task.Completed += (finishedTask, args) =>
            {
                try
                {
                    var failed = args.Completion == PrintTaskCompletion.Failed;
                    _ = DispatchPrintCallbackAsync(request, () =>
                    {
                        if (FinishRequest(request) && failed)
                            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("Print_NotificationMsg_PrintFailed"), 1500);
                    });
                }
                catch (Exception error)
                {
                    _ = DispatchPrintCallbackAsync(request, () => FinishRequest(request, error));
                }
            };
            ready.SetResult(task);
        }
        catch (Exception error)
        {
            ready.TrySetCanceled();
            _ = DispatchPrintCallbackAsync(request, () => FinishRequest(request, error));
        }
    }

    private static async Task DispatchPrintCallbackAsync(PrintRequest request, Action callback)
    {
        try
        {
            await request.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (!ReferenceEquals(_activeRequest, request))
                    return;
                try { callback(); }
                catch (Exception error) { ReportFailure(error); }
            });
        }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    private static bool ConfigureOptions(PrintRequest request, PrintTaskOptions options)
    {
        var details = PrintTaskOptionDetails.GetFromPrintTaskOptions(options);
        var displayed = options.DisplayedOptions;
        displayed.Clear();
        displayed.Add(StandardPrintTaskOptions.Orientation);
        displayed.Add(StandardPrintTaskOptions.Copies);
        displayed.Add(StandardPrintTaskOptions.MediaSize);
        displayed.Add(StandardPrintTaskOptions.InputBin);
        if (request.HasMarkdown)
        {
            var format = details.CreateItemListOption(MarkdownFormatOption,
                _resourceLoader.GetString("Print_MarkdownFormat_Title"));
            format.AddItem(MarkdownPreview, _resourceLoader.GetString("Print_MarkdownFormat_Preview"));
            format.AddItem(MarkdownSource, _resourceLoader.GetString("Print_MarkdownFormat_Source"));
            format.TrySetValue(MarkdownPreview);
            displayed.Add(MarkdownFormatOption);
        }

        var left = details.CreateTextOption(LeftMargin, _resourceLoader.GetString("Print_LeftMarginEntry_Title"));
        var top = details.CreateTextOption(TopMargin, _resourceLoader.GetString("Print_TopMarginEntry_Title"));
        left.Description = top.Description = _resourceLoader.GetString("Print_MarginEntry_Description");
        left.TrySetValue(Math.Round(100 * request.Options.HorizontalMargin, 1).ToString());
        top.TrySetValue(Math.Round(100 * request.Options.VerticalMargin, 1).ToString());
        displayed.Add(LeftMargin);
        displayed.Add(TopMargin);

        var header = details.CreateTextOption(HeaderText, _resourceLoader.GetString("Print_HeaderEntry_Title"));
        var footer = details.CreateTextOption(FooterText, _resourceLoader.GetString("Print_FooterEntry_Title"));
        header.TrySetValue(request.Options.Header);
        footer.TrySetValue(request.Options.Footer);
        displayed.Add(HeaderText);
        displayed.Add(FooterText);
        var ranges = options.PageRangeOptions;
        ranges.AllowAllPages = true;
        ranges.AllowCurrentPage = true;
        ranges.AllowCustomSetOfPages = true;
        displayed.Add(StandardPrintTaskOptions.CustomPageRanges);
        displayed.Add(StandardPrintTaskOptions.Duplex);
        displayed.Add(StandardPrintTaskOptions.Collation);
        displayed.Add(StandardPrintTaskOptions.MediaType);
        displayed.Add(StandardPrintTaskOptions.Bordering);
        displayed.Add(StandardPrintTaskOptions.PrintQuality);
        displayed.Add(StandardPrintTaskOptions.HolePunch);
        displayed.Add(StandardPrintTaskOptions.Staple);
        options.MediaSize = PrintMediaSize.Default;

        return request.Listen(details, (sender, args) =>
        {
            try
            {
                var id = args.OptionId?.ToString();
                if (id is MarkdownFormatOption or HeaderText or FooterText or LeftMargin or TopMargin)
                    _ = DispatchPrintCallbackAsync(request, () => ApplyOption(sender, id));
            }
            catch (Exception error)
            {
                _ = DispatchPrintCallbackAsync(request, () => ReportFailure(error));
            }
        });
    }

    private static TextOptions ReadTextOptions(PrintTaskOptionDetails details)
    {
        string Read(string id, string fallback = null) =>
            details.Options.TryGetValue(id, out var option) ? option.Value?.ToString() ?? string.Empty : fallback;

        return new TextOptions(
            GetMarginError(Read(LeftMargin), out var horizontal) == null ? horizontal : _textOptions.HorizontalMargin,
            GetMarginError(Read(TopMargin), out var vertical) == null ? vertical : _textOptions.VerticalMargin,
            Read(HeaderText, _textOptions.Header),
            Read(FooterText, _textOptions.Footer));
    }

    private static string GetMarginError(string text, out double fraction)
    {
        fraction = 0;
        if (!double.TryParse(text, out var value) || !double.IsFinite(value) || value < 0 || value >= 50)
            return "Print_ErrorMsg_ValueOutOfRange";
        if (Math.Round(value, 1) != value)
            return "Print_ErrorMsg_DecimalOutOfRange";
        fraction = Math.Round(value / 100, 3);
        return null;
    }

    private static void ApplyOption(PrintTaskOptionDetails details, string id)
    {
        if (id is LeftMargin or TopMargin)
        {
            var margin = details.Options[id];
            var errorResource = GetMarginError(margin.Value?.ToString(), out _);
            try { margin.ErrorText = errorResource == null ? string.Empty : _resourceLoader.GetString(errorResource); }
            catch (Exception error) { LoggingService.LogException(error); }
            if (errorResource != null)
                return;
        }

        _textOptions = ReadTextOptions(details);
        UpdatePaginationError(false);
        _printDocument.InvalidatePreview();
    }

    public static async Task ShowPrintUIAsync()
    {
        var request = new PrintRequest(_printDocumentSource, _sourcePage.Dispatcher, _hasMarkdown, _textOptions);
        Volatile.Write(ref _activeRequest, request);
        try
        {
            // Showing the dialog and the system claiming its document source
            // are separate callbacks. Keep the request until it finishes.
            if (!await PrintManager.ShowPrintUIAsync())
                FinishRequest(request);
        }
        catch (Exception error)
        {
            if (FinishRequest(request))
                NotificationCenter.Instance.PostNotification(
                    _resourceLoader.GetString("Print_NotificationMsg_PrintError") + " " + error.Message + ", hr=" + error.HResult, 1500);
        }
    }

    private static bool FinishRequest(PrintRequest request, Exception error = null)
    {
        if (!ReferenceEquals(_activeRequest, request))
            return false;
        Volatile.Write(ref _activeRequest, null);
        try { CloseRequest(request); }
        finally
        {
            _documents = [];
            _hasMarkdown = false;
        }
        if (error != null)
            ReportFailure(error);
        return true;
    }

    internal static void ReportFailure(Exception error)
    {
        LoggingService.LogException(error);
        try
        {
            NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("Print_NotificationMsg_PrintFailed"), 2500);
        }
        catch (Exception notificationError) { LoggingService.LogException(notificationError); }
    }
}
