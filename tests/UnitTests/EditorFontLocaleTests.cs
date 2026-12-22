// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Features.Preferences;

namespace Notepads.UnitTests;

public sealed class EditorFontLocaleTests
{
    [Fact]
    public void UnavailableLanguageListKeepsTheOriginalLocale()
    {
        Assert.Equal("en-GB", EditorFontLocaleResolver.Resolve("en-GB", "de-DE", null));
    }

    [Theory]
    [InlineData("en-US", "zh-CN", "en-US", "zh-CN")]
    [InlineData("en-US", "zh-TW", "ja-JP", "zh-TW")]
    [InlineData("en", "ja-JP", "zh-CN", "ja-JP")]
    [InlineData("en-US", "en-US", "en-US,zh-Hans-CN", "zh-Hans-CN")]
    [InlineData("en-US", "en-US", "en-US,zh-Hant", "zh-Hant")]
    [InlineData("en-US", "en-US", "en-US,ja-JP,zh-CN", "ja-JP")]
    [InlineData("en-US", "en-US", "en-US,ko-KR", "ko-KR")]
    [InlineData("EN-gb", "en-US", "zh,zh-Hant-HK", "zh-Hant-HK")]
    [InlineData("en-US", "en-US", "zho,kan,jam,kok-IN", "en-US")]
    [InlineData("en-GB", "de-DE", "en-US", "en-GB")]
    [InlineData("zh-TW", "zh-CN", "zh-CN", "zh-TW")]
    [InlineData("zh-CN", "en-US", "ja-JP", "zh-CN")]
    [InlineData("zh", "zh-HK", "zh-CN", "zh-HK")]
    [InlineData("zh", "ja-JP", "ko-KR,zh-TW", "zh-TW")]
    [InlineData("zh", "ko-KR", "ja-JP", "zh")]
    [InlineData("ja-JP", "zh-CN", "zh-CN", "ja-JP")]
    [InlineData("ko-KR", "zh-TW", "ja-JP", "ko-KR")]
    [InlineData("fr-FR", "zh-CN", "zh-CN", "fr-FR")]
    [InlineData("sr-Latn-RS", "zh-CN", "zh-CN", "sr-Latn-RS")]
    [InlineData("", "zh-HK", "en-US", "zh-HK")]
    [InlineData("", "en-US", "en-US,zh-CN", "zh-CN")]
    [InlineData("", "de-DE", "en-US", "de-DE")]
    [InlineData("", "", "", "en-us")]
    public void FontFallbackUsesTheMostSpecificAvailablePreference(
        string appLanguage, string region, string preferred, string expected)
    {
        var languages = preferred.Split(',', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected, EditorFontLocaleResolver.Resolve(appLanguage, region, languages));
    }
}
