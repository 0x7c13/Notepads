// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Features.WebSearch;
using Notepads.Infrastructure.Settings;

namespace Notepads.UnitTests;

public sealed class SearchUrlTests
{
    [Theory]
    [InlineData(SearchEngine.Bing, "https://www.bing.com/search?q={0}&form=NPCTXT")]
    [InlineData(SearchEngine.Google, "https://www.google.com/search?q={0}&oq={0}")]
    [InlineData(SearchEngine.DuckDuckGo, "https://duckduckgo.com/?q={0}&ia=web")]
    public void BuiltInEngineKeepsItsQuerySlotAndIgnoresCustomSetting(SearchEngine engine, string expected) =>
        Assert.Equal(expected, SearchUrls.GetSearchUrlBySearchEngine(engine, "https://custom.invalid/?q={0}"));

    [Fact]
    public void CustomEnginePreservesTheUserTemplate()
    {
        const string template = "https://custom.invalid/?query={0}&scope=中文";
        Assert.Equal(template, SearchUrls.GetSearchUrlBySearchEngine(SearchEngine.Custom, template));
    }

    [Theory]
    [InlineData("https://example.test/search?q={0}")]
    [InlineData("http://example.test/{0}")]
    [InlineData("https://example.test/?q={0}&again={0}")]
    [InlineData("https://example.test/?q={0}&scope=中文")]
    [InlineData("https://example.test/?q={0}&literal={{0}}")]
    [InlineData("https://example.test/?q={0,20}")]
    [InlineData("https://example.test/?q={0,-20}&scope=中文")]
    [InlineData("https://example.test/?q={0:ignored}&literal={{x}}")]
    public void CustomTemplateRequiresAFormattableHttpQuery(string template)
    {
        Assert.True(SearchTemplateValidator.IsValidCustomTemplate(template));
        Assert.True(SearchTemplateValidator.TryCreateSearchUri(template, "encoded-query", out var uri));
        Assert.Equal(string.Format(template, "encoded-query"), uri.OriginalString);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("/search?q={0}")]
    [InlineData("file:///C:/search/{0}")]
    [InlineData("ftp://example.test/{0}")]
    [InlineData("mailto:search@example.test?body={0}")]
    [InlineData("https://example.test/search")]
    [InlineData("https://example.test/?q=%7B0%7D")]
    [InlineData("https://example.test/?q={{0}}")]
    [InlineData("https://example.test/?q={{ignored}}")]
    [InlineData("https://example.test/?q={1}")]
    [InlineData("https://example.test/?q={0")]
    public void InvalidCustomTemplatesCannotBecomeSearchConfiguration(string template) =>
        Assert.False(SearchTemplateValidator.IsValidCustomTemplate(template));

    [Fact]
    public void TemplateLengthIsBoundedBeforeFormatting()
    {
        var template = "https://example.test/?q={0}&padding=".PadRight(SearchTemplateValidator.MaximumTemplateLength, 'x');
        Assert.True(SearchTemplateValidator.IsValidCustomTemplate(template));
        Assert.False(SearchTemplateValidator.IsValidCustomTemplate(template + "x"));
        Assert.False(SearchTemplateValidator.TryCreateSearchUri(template + "x", "query", out _));
    }

    [Fact]
    public void AlignmentExpansionIsBoundedWithoutAllocatingItsOutput()
    {
        Assert.True(SearchTemplateValidator.IsValidCustomTemplate("https://example.test/?q={0}"));
        var template = "https://example.test/?q=" + string.Concat(Enumerable.Repeat("{0,999999}", 300));
        Assert.True(template.Length < SearchTemplateValidator.MaximumTemplateLength);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(SearchTemplateValidator.IsValidCustomTemplate(template));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 2 * 1024 * 1024,
            "Reject alignment padding within bounded formatting storage, without materializing its hundreds of millions of characters.");
    }

    [Fact]
    public void ExpandedUrlHasAnExactApplicationBudget()
    {
        const string prefix = "https://example.test/?q=";
        var width = SearchTemplateValidator.MaximumExpandedUrlLength - prefix.Length;
        Assert.True(SearchTemplateValidator.TryCreateSearchUri($"{prefix}{{0,{width}}}", "a", out var uri));
        Assert.Equal(SearchTemplateValidator.MaximumExpandedUrlLength, uri.OriginalString.Length);
        Assert.False(SearchTemplateValidator.TryCreateSearchUri($"{prefix}{{0,{width + 1}}}", "a", out _));
    }

    [Fact]
    public void ActualQueryExpansionMustFitEvenWhenValidationProbesFit()
    {
        var template = "https://example.test/?q=" + string.Concat(Enumerable.Repeat("{0}", 40));
        Assert.True(SearchTemplateValidator.IsValidCustomTemplate(template));
        Assert.True(SearchTemplateValidator.TryCreateSearchUri(template, "small", out _));
        Assert.False(SearchTemplateValidator.TryCreateSearchUri(template, new string('x', 2000), out _));
    }
}
