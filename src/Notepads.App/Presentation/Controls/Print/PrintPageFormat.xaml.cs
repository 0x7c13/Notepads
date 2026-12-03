// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Controls.Print;

public sealed partial class PrintPageFormat : Page
{
    private const int MaximumPrintLineLength = 4096;

    public RichTextBlock TextContentBlock { get; set; }

    public PrintPageFormat(string textEditorText, FontFamily textEditorFontFamily, double textEditorFontSize,
        string headerText, string footerText, bool rightToLeftReadingOrder = false)
    {
        InitializeComponent();

        TextContent.FontFamily = textEditorFontFamily;
        TextContent.FontSize = textEditorFontSize;
        // Document direction is independent of the app's print-preview chrome.
        TextContent.FlowDirection = rightToLeftReadingOrder ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        TextContent.TextReadingOrder = TextReadingOrder.UseFlowDirection;
        TextContent.TextAlignment = rightToLeftReadingOrder ? TextAlignment.Right : TextAlignment.Left;
        TextContent.HorizontalAlignment = HorizontalAlignment.Stretch;
        ContinuationPageLinkedContainer.FlowDirection = TextContent.FlowDirection;
        TextContent.OverflowContentTarget = ContinuationPageLinkedContainer;

        if (!string.IsNullOrEmpty(headerText))
        {
            Header.Visibility = Visibility.Visible;
            Header.Margin = new Thickness(0, 0, 0, textEditorFontSize + 6);
            HeaderTextBlock.Text = headerText;
            HeaderTextBlock.FontFamily = textEditorFontFamily;
            HeaderTextBlock.FontSize = textEditorFontSize + 4;
        }
        else
        {
            Header.Visibility = Visibility.Collapsed;
            HeaderTextBlock.FontFamily = textEditorFontFamily;
            HeaderTextBlock.FontSize = textEditorFontSize + 4;
        }

        if (!string.IsNullOrEmpty(footerText))
        {
            Footer.Visibility = Visibility.Visible;
            FooterTextBlock.Text = footerText;
            FooterTextBlock.FontFamily = textEditorFontFamily;
            FooterTextBlock.FontSize = textEditorFontSize;
        }
        else
        {
            Footer.Visibility = Visibility.Collapsed;
            FooterTextBlock.FontFamily = textEditorFontFamily;
            FooterTextBlock.FontSize = textEditorFontSize;
        }

        SetDocumentText(textEditorText);
    }

    private void SetDocumentText(string text)
    {
        var paragraph = TextEditorContent;
        var runStart = 0;
        var lineStart = 0;
        while (lineStart < text.Length)
        {
            var separator = text.AsSpan(lineStart).IndexOfAny('\r', '\n');
            var lineEnd = separator < 0 ? text.Length : lineStart + separator;
            var chunkStart = lineStart;
            while (lineEnd - chunkStart > MaximumPrintLineLength)
            {
                // Give XAML a new paragraph within a pathological source line
                // so it does not shape that whole line in the print layout.
                var split = FindPrintLineSplit(text, chunkStart, lineEnd);
                paragraph.Inlines.Add(new Run { Text = text[runStart..split] });
                paragraph = new Paragraph();
                TextContent.Blocks.Add(paragraph);
                runStart = chunkStart = split;
            }
            lineStart = lineEnd + 1;
        }
        paragraph.Inlines.Add(new Run { Text = text[runStart..] });
    }

    private static int FindPrintLineSplit(string text, int start, int lineEnd)
    {
        // Look past the boundary so combining characters and emoji stay
        // together, even when the suggested split is within a text element.
        var scan = text.AsSpan(start, Math.Min(lineEnd - start, MaximumPrintLineLength + 2));
        var offset = 0;
        while (offset < MaximumPrintLineLength)
        {
            var next = offset + StringInfo.GetNextTextElementLength(scan[offset..]);
            if (next > MaximumPrintLineLength)
                break;
            offset = next;
        }
        if (offset != 0)
            return start + offset;

        // An unusually long combining sequence must still make progress.
        var limit = start + MaximumPrintLineLength;
        return char.IsHighSurrogate(text[limit - 1]) && char.IsLowSurrogate(text[limit]) ? limit - 1 : limit;
    }
}
