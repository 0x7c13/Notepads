// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NotepadsIntegrationTests;
using Notepads.Markdown;
using Notepads.Presentation.Controls.Markdown;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class MarkdownPrintImageTests
{
    private const int PolicySlots = 256;

    internal static async Task CheckAnimatedPageImageAsync(Canvas canvas, StorageFolder folder, StringBuilder log)
    {
        const double paperHeight = 88;
        var document = await folder.CreateFileAsync("print-animation.md");
        var gif = await folder.CreateFileAsync("print-animation.gif");
        await FileIO.WriteBytesAsync(gif, Convert.FromBase64String(MarkdownFeatureTests.TwoFrameGif));
        var view = new MarkdownView { Width = 220, Height = paperHeight + 2, IsHitTestVisible = false };
        view.ConfigureForPrinting();
        view.SetTheme(new MarkdownTheme { FontSize = 12, LineHeight = 16, Padding = 0 });
        using var provider = new MarkdownImageProvider(document);
        view.SetImageProvider(provider, 1);
        canvas.Children.Add(view);
        try
        {
            canvas.UpdateLayout();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var update = await view.SetDocumentWithExtensionsAsync(Guid.NewGuid(), 1,
                Encoding.UTF8.GetBytes("<img src='print-animation.gif' width='100' height='200'>"),
                MarkdownExtensions.HtmlBlocks | MarkdownExtensions.HtmlInline).AsTask(timeout.Token);
            Check(update.Status == DocumentUpdateStatus.Ready, "The animated print fixture must publish.");

            double secondTop = 0;
            WriteableBitmap first = null;
            await UntilAsync(() => (first = view.RenderPrintPage(0, paperHeight, out secondTop)) != null,
                "The first slice of the GIF must render on paper.");
            Check(secondTop > 0 && secondTop < view.MeasuredHeight && ContainsGifColor(first, 51, 75, 214),
                "The first slice of the GIF must use the red first frame and continue on the next page.");

            // Sample the next page for longer than both frames' combined duration.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                WriteableBitmap second = null;
                await UntilAsync(() => (second = view.RenderPrintPage(secondTop, paperHeight, out _)) != null,
                    "The second slice of the GIF must render on paper.");
                Check(ContainsGifColor(second, 51, 75, 214) && !ContainsGifColor(second, 127, 168, 33),
                    "The second slice of the GIF must use the same red frame after the animation advances.");
                await Task.Delay(85, timeout.Token);
            } while (clock.Elapsed < TimeSpan.FromMilliseconds(1200));
            log.AppendLine("PASS: both print pages keep the same first frame of a GIF across its animation cycle.");
        }
        finally
        {
            view.Cancel();
            view.SetImageProvider(null, 2);
            canvas.Children.Remove(view);
        }
    }

    private static bool ContainsGifColor(WriteableBitmap bitmap, byte blue, byte green, byte red)
    {
        var pixels = bitmap.PixelBuffer.ToArray();
        for (var index = 0; index + 3 < pixels.Length; index += 4)
            if (pixels[index] == blue && pixels[index + 1] == green && pixels[index + 2] == red)
                return true;
        return false;
    }

    internal static async Task CheckPageAdmissionAsync(Canvas canvas, StringBuilder log)
    {
        const double paperHeight = 420;
        const int imagesPerRow = 32;
        var rows = string.Join("\n\n", Enumerable.Range(0, PolicySlots).Chunk(imagesPerRow)
            .Select(row => "<p>Earlier images " + string.Concat(row.Select(index =>
                $"<img src='early-{index}.png' width='2' height='2'>")) + "</p>"));
        var filler = string.Concat(Enumerable.Repeat("\n\nFiller keeps the last image outside the first viewport.", 70));
        const string final = "\n\n<p>Final image <img src='final.png' alt='Capacity sentinel' width='40' height='40'></p>";
        var view = new MarkdownView { Width = 460, Height = paperHeight + 2, IsHitTestVisible = false };
        view.ConfigureForPrinting();
        view.SetTheme(new MarkdownTheme { FontSize = 12, LineHeight = 16, Padding = 0 });
        var provider = new PrintImages();
        view.SetImageProvider(provider, 1);

        canvas.Children.Add(view);
        try
        {
            canvas.UpdateLayout();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var source = Encoding.UTF8.GetBytes(rows + filler + final);
            var update = await view.SetDocumentWithExtensionsAsync(Guid.NewGuid(), 1, source,
                MarkdownExtensions.HtmlBlocks | MarkdownExtensions.HtmlInline)
                .AsTask(timeout.Token);
            Check(update.Status == DocumentUpdateStatus.Ready, "The image capacity print fixture must publish.");
            Check(view.DisplayedText.Count(character => character == '\uFFFC') == PolicySlots + 1,
                "The print fixture must contain every earlier image and the final image as native objects.");
            try
            {
                await UntilAsync(() => provider.EarlyRequests == PolicySlots,
                    "The native policy must begin a request for each earlier image.", 45000);
            }
            finally
            {
                log.AppendLine($"OBS: print image table probe saw {provider.EarlyRequests} earlier image requests.");
            }

            // Pause admissions before moving to the last page. The existing
            // full policy can publish with the final image still absent.
            view.IsResourceRenderingDeferred = true;
            var top = view.MeasuredHeight - paperHeight;
            await UntilAsync(() => view.PreparePrintViewport(top, paperHeight),
                "The last image page must publish with the earlier images still in the policy table.");
            var peer = FrameworkElementAutomationPeer.FromElement(view) ??
                FrameworkElementAutomationPeer.CreatePeerForElement(view);
            var sentinel = peer?.GetChildren()?.SingleOrDefault(child =>
                child.GetName().StartsWith("Capacity sentinel, ", StringComparison.Ordinal));
            Check(sentinel?.GetHelpText() == "Image not loaded: resource limit",
                "The on-paper final image must be absent from the full policy while admissions are paused.");
            Check(view.RenderPrintPage(top, paperHeight, out var next) == null && next == top,
                "A full table of earlier images must not let the final page settle before its image is admitted.");

            view.IsResourceRenderingDeferred = false;
            WriteableBitmap bitmap = null;
            await UntilAsync(() => (bitmap = view.RenderPrintPage(top, paperHeight, out _)) != null,
                "Releasing admission must let the final image reach the paper.");
            var pixels = bitmap.PixelBuffer.ToArray();
            var hasRed = false;
            for (var i = 0; i < pixels.Length; i += 4)
                if (pixels[i + 2] > pixels[i + 1] + 40 && pixels[i + 2] > pixels[i] + 40)
                {
                    hasRed = true;
                    break;
                }
            Check(hasRed, "The last page must contain the final image's red pixels.");
            log.AppendLine("PASS: a new print viewport waits for image admission when the preceding images fill the policy.");
        }
        finally
        {
            view.Cancel();
            canvas.Children.Remove(view);
        }
    }

    [WinRT.GeneratedWinRTExposedType]
    private sealed partial class PrintImages : IMarkdownImageProvider
    {
        private const string Png =
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAEklEQVR4nGP4z8DwHwyBNBgAAEnICff5q7YNAAAAAElFTkSuQmCC";
        private readonly HashSet<ulong> _early = [];
        internal int EarlyRequests => _early.Count;

        public IAsyncOperation<IRandomAccessStream> OpenAsync(MarkdownImageRequest request)
        {
            if (request.Destination.StartsWith("early-", StringComparison.Ordinal))
            {
                _early.Add(request.ImageId);
                return AsyncInfo.Run(_ => Task.FromResult<IRandomAccessStream>(null));
            }

            return AsyncInfo.Run<IRandomAccessStream>(async token =>
            {
                var stream = new InMemoryRandomAccessStream();
                try
                {
                    await stream.WriteAsync(Convert.FromBase64String(Png).AsBuffer());
                    token.ThrowIfCancellationRequested();
                    stream.Seek(0);
                    return stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            });
        }
    }
}
