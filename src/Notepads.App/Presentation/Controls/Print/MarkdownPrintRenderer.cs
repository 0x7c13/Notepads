// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Threading;
using Notepads.Markdown;
using Notepads.Presentation.Controls.Markdown;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace Notepads.Presentation.Controls.Print;

internal sealed partial class MarkdownPrintRenderer(Canvas canvas, Size paperSize, Rect printableArea,
    string header, string footer, FontFamily font, double fontSize) : IDisposable
{
    private static readonly TimeSpan ResourceWait = TimeSpan.FromSeconds(65);
    private static readonly TimeSpan ViewportWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(40);
    // Windows can retain the decoded images until AddPagesComplete. Limit
    // their aggregate size while keeping individual preview pages sharp.
    private const long MaximumSubmissionPixels = 64L * 1024 * 1024;
    // The dialog needs the total page count before it knows the selected range.
    // Spool compressed pages to one private file and decode only requested pages.
    private FileStream _spool;

    internal sealed record PageImage(MarkdownPrintRenderer Renderer, long Offset, int Length,
        double Top, double Height, int PixelWidth, int PixelHeight)
    {
        public long PixelCount => (long)PixelWidth * PixelHeight;
        public IRandomAccessStream OpenRead() => Renderer.OpenPage(Offset, Length);
    }

    internal static double SubmissionScale(long pixels) =>
        pixels <= MaximumSubmissionPixels ? 1 : Math.Sqrt((double)MaximumSubmissionPixels / pixels);

    internal async Task<IReadOnlyList<PageImage>> RenderAsync(string text, StorageFile file,
        MarkdownExtensions extensions, CancellationToken token, MarkdownPrintNoteSnapshots snapshots = null)
    {
        // UWP publishes the arranged grid dimensions after it joins the visual tree.
        var paper = CreatePage(null, out var body);
        Size bodySize;
        canvas.Children.Add(paper);
        try
        {
            canvas.InvalidateMeasure();
            canvas.UpdateLayout();
            bodySize = new Size(body.ActualWidth, body.ActualHeight);
        }
        finally { canvas.Children.Remove(paper); }
        var height = bodySize.Height;
        if (bodySize.Width <= 1 || height <= 1)
            throw new InvalidOperationException("The printable area has no room for Markdown content.");

        var images = new List<PageImage>();
        var spoolStart = _spool?.Length ?? 0;
        var view = new MarkdownView
        {
            Width = bodySize.Width,
            Height = height + 2, // Allow for ScrollViewer layout rounding.
            FlowDirection = FlowDirection.LeftToRight,
            IsHitTestVisible = false,
            IsTabStop = false,
        };
        view.ConfigureForPrinting();
        var printFontSize = Math.Clamp(fontSize, 6, 144);
        var theme = new MarkdownTheme
        {
            FontSize = printFontSize,
            LineHeight = printFontSize * 1.55,
            CodeFontFamily = font.Source,
            Padding = 0,
        };
        view.SetTheme(theme);
        var source = Encoding.UTF8.GetBytes(text);
        var provider = new MarkdownImageProvider(file);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object sender, RoutedEventArgs args) => loaded.TrySetResult();
        try
        {
            await using (provider)
                await RenderPagesAsync();
            token.ThrowIfCancellationRequested();
            return images;
        }
        catch
        {
            try { DiscardPages(images, spoolStart); }
            catch (IOException error) { LoggingService.LogException(error); }
            throw;
        }

        async Task RenderPagesAsync()
        {
            view.Loaded += OnLoaded;
            try
            {
                view.SetImageProvider(provider, 1);
                await PaginateAsync();
            }
            finally
            {
                view.Loaded -= OnLoaded;
                view.Cancel();
                view.SetImageProvider(null, 2);
                canvas.Children.Remove(view);
            }
        }

        async Task PaginateAsync()
        {
            canvas.Children.Add(view);
            canvas.UpdateLayout();
            if (!view.IsLoaded)
                await loaded.Task.WaitAsync(ViewportWait, token);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(ResourceWait);
                var result = await view.SetDocumentWithExtensionsAsync(Guid.NewGuid(), 1, source,
                    extensions).AsCompletionTask(timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                if (result.Status != DocumentUpdateStatus.Ready)
                    throw new InvalidOperationException($"Markdown print layout failed with status {result.Status}.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Markdown print layout did not become ready.");
            }

            await using (var ownedSnapshots = snapshots == null ? new MarkdownPrintNoteSnapshots() : null)
            await using (var notes = new MarkdownPrintNotes(view, file, source, theme, extensions, snapshots ?? ownedSnapshots))
            {
                double top = 0;
                double end = 0;
                double furthestTop = 0;
                var paginationProgress = Stopwatch.StartNew();
                while (end != -1)
                {
                    using var pageTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    pageTimeout.CancelAfter(ResourceWait);
                    try
                    {
                        var pageToken = pageTimeout.Token;
                        while (true)
                        {
                            pageToken.ThrowIfCancellationRequested();
                            if (view.PreparePrintViewport(top, height) && !await notes.UpdateVisibleAsync(top, height, pageToken))
                            {
                                var bitmap = view.RenderPrintPage(top, height, out end);
                                if (end == -1)
                                    break;
                                if (end == -2)
                                {
                                    if (paginationProgress.Elapsed >= ResourceWait)
                                        throw new TimeoutException("Markdown paper layout did not make progress.");
                                    var changedTop = view.PrintRestartTop;
                                    var firstAffected = images.FindIndex(page => page.Top + page.Height > changedTop);
                                    if (firstAffected < 0)
                                        throw new InvalidOperationException("Markdown paper reflow did not identify an affected page.");
                                    var page = images[firstAffected];
                                    // Preserve unaffected pages and reflow the first
                                    // changed page with its currently fitted notes.
                                    DiscardPages(images, page.Offset, firstAffected);
                                    top = page.Top;
                                    break;
                                }
                                if (bitmap != null)
                                {
                                    images.Add(await EncodeAsync(bitmap, top, end - top, pageToken));
                                    top = end;
                                    if (top > furthestTop)
                                    {
                                        furthestTop = top;
                                        paginationProgress.Restart();
                                    }
                                    break;
                                }
                            }
                            await Task.Delay(RetryInterval, pageToken);
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException("Markdown print resources did not settle.");
                    }
                }
            }
        }
    }

    private void DiscardPages(List<PageImage> images, long spoolStart, int firstPage = 0)
    {
        if (_spool != null)
            _spool.SetLength(spoolStart);
        images.RemoveRange(firstPage, images.Count - firstPage);
    }

    private async Task<PageImage> EncodeAsync(WriteableBitmap bitmap, double top, double height, CancellationToken token)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsCompletionTask(token);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bitmap.PixelBuffer.ToArray());
        await encoder.FlushAsync().AsCompletionTask(token);
        var length = checked((int)stream.Size);
        _spool ??= new FileStream(Path.Combine(ApplicationData.Current.TemporaryFolder.Path, $"print-{Guid.NewGuid():N}.pngspool"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var offset = _spool.Length;
        _spool.Position = offset;
        stream.Seek(0);
        using var source = stream.AsStreamForRead();
        await source.CopyToAsync(_spool, token);
        return new PageImage(this, offset, length, top, height, bitmap.PixelWidth, bitmap.PixelHeight);
    }

    private IRandomAccessStream OpenPage(long offset, int length)
    {
        var bytes = new byte[length];
        _spool.Position = offset;
        _spool.ReadExactly(bytes);
        return new MemoryStream(bytes, writable: false).AsRandomAccessStream();
    }

    public void Dispose()
    {
        _spool?.Dispose();
        _spool = null;
    }

    internal Border CreatePage(PageImage image) => CreatePage(image, out _);

    internal void SubmitPage(PageImage image, double decodeScale, Action<UIElement> submit)
    {
        var page = CreatePage(image, out var body, decodeScale);
        canvas.Children.Add(page);
        try
        {
            canvas.UpdateLayout();
            submit(page);
        }
        finally
        {
            if (body.Children.Count > 0)
                ((Image)body.Children[0]).Source = null;
            canvas.Children.Remove(page);
        }
    }

    private Border CreatePage(PageImage image, out Grid body, double decodeScale = 1)
    {
        var grid = new Grid
        {
            Margin = new Thickness(printableArea.Left, printableArea.Top,
                paperSize.Width - printableArea.Right, paperSize.Height - printableArea.Bottom),
        };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = CreateLabel(header, fontSize + 4);
        heading.Margin = new Thickness(0, 0, 0, fontSize + 6);
        grid.Children.Add(heading);
        body = new Grid();
        Grid.SetRow(body, 1);
        grid.Children.Add(body);
        var footing = CreateLabel(footer, fontSize);
        Grid.SetRow(footing, 2);
        grid.Children.Add(footing);

        if (image != null)
        {
            var source = new BitmapImage();
            if (decodeScale < 1)
            {
                source.DecodePixelType = DecodePixelType.Physical;
                source.DecodePixelWidth = Math.Max(1, (int)(image.PixelWidth * decodeScale));
                source.DecodePixelHeight = Math.Max(1, (int)(image.PixelHeight * decodeScale));
            }
            using var stream = image.OpenRead();
            source.SetSource(stream);
            body.Children.Add(new Image
            {
                Source = source,
                Height = image.Height,
                Stretch = Stretch.Fill,
                VerticalAlignment = VerticalAlignment.Top,
            });
        }
        return new Border
        {
            Width = paperSize.Width,
            Height = paperSize.Height,
            Background = new SolidColorBrush(Colors.White),
            FlowDirection = FlowDirection.LeftToRight,
            HighContrastAdjustment = ElementHighContrastAdjustment.None,
            Child = grid,
        };
    }

    private TextBlock CreateLabel(string value, double size) => new()
    {
        Text = value,
        FontFamily = font,
        FontSize = size,
        Foreground = new SolidColorBrush(Colors.Black),
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible,
    };
}
