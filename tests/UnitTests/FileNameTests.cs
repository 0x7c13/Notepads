// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Features.Documents.FileTypes;
using Notepads.Features.Documents.IO;

namespace Notepads.UnitTests;

public sealed class FileNameTests
{
    [Theory]
    [InlineData(null, "", FileType.Unknown)]
    [InlineData("README", "", FileType.Unknown)]
    [InlineData("note.", ".", FileType.Unknown)]
    [InlineData("archive.backup.TXT", ".TXT", FileType.TextFile)]
    [InlineData("notes.MARKDOWN", ".MARKDOWN", FileType.MarkdownFile)]
    [InlineData(".md", ".md", FileType.MarkdownFile)]
    [InlineData("notes.md.txt", ".txt", FileType.TextFile)]
    [InlineData("notes.txt.exe", ".exe", FileType.Unknown)]
    public void FileTypeUsesOnlyTheLastExtension(string filename, string extension, FileType type)
    {
        Assert.Equal(extension, FileTypeUtility.GetFileExtension(filename));
        Assert.Equal(type, FileTypeUtility.GetFileTypeByFileName(filename));
    }

    [Theory]
    [InlineData("alpha;beta.txt")]
    [InlineData("报价¥100.txt")]
    [InlineData("COM０.txt")]
    [InlineData("COM0.txt")]
    [InlineData("LPT0.txt")]
    [InlineData("note.txt")]
    [InlineData("notes with spaces.md")]
    [InlineData("\u00ad abc.txt")]
    [InlineData("abc \u00ad")]
    [InlineData("中文 😀.txt")]
    [InlineData(".gitignore")]
    [InlineData("CONSOLE.txt")]
    [InlineData("nul-history.txt")]
    [InlineData("archive.tar.gz")]
    public void OrdinaryNamesAreAccepted(string name)
    {
        Assert.True(FileNameRules.IsFilenameValid(name, out var error));
        Assert.Equal(InvalidFilenameError.None, error);
    }

    [Fact]
    public void WindowsPickerRejectsAllEmbeddedControlCharacters()
    {
        for (var value = 0; value < 32; value++)
        {
            Assert.False(FileNameRules.IsFilenameValid($"a{(char)value}b.txt", out var error));
            Assert.Equal(InvalidFilenameError.ContainsInvalidCharacters, error);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" leading.txt")]
    [InlineData("trailing.txt ")]
    [InlineData("trailing.")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("NUL.log")]
    [InlineData("COM1.txt")]
    [InlineData("COM¹.txt")]
    [InlineData("LPT².txt")]
    [InlineData("LPT³.txt")]
    [InlineData("CON .txt")]
    [InlineData("CON  .txt")]
    [InlineData("note\u3000")]
    [InlineData("lpt9")]
    [InlineData("AUX")]
    [InlineData("PRN")]
    [InlineData("child/name.txt")]
    [InlineData("child\\name.txt")]
    [InlineData("a:b.txt")]
    [InlineData("wild*.txt")]
    [InlineData("question?.txt")]
    [InlineData("quote\".txt")]
    [InlineData("pipe|.txt")]
    [InlineData("less<.txt")]
    [InlineData("greater>.txt")]
    [InlineData("embedded\0.txt")]
    [InlineData("control\u001f.txt")]
    public void NamesUnsuitableForTheWindowsFilePickerAreRejected(string name)
    {
        Assert.False(FileNameRules.IsFilenameValid(name, out var error));
        Assert.NotEqual(InvalidFilenameError.None, error);
    }

    [Fact]
    public void WorkbookMatchesTheManifestMarkdownAssociation()
    {
        const string file = "notes.WORKBOOK";
        Assert.Equal(FileType.MarkdownFile, FileTypeUtility.GetFileTypeByFileName(file));
        Assert.Equal("markdown", DocumentLanguages.Detect(file, "").Id);
        Assert.True(FileExtensionProvider.AllSupportedFileExtensions.Contains(FileTypeUtility.GetFileExtension(file)));
    }

    [Theory]
    [InlineData("settings.INI")]
    [InlineData("patch.DIFF")]
    [InlineData("app.CONFIG")]
    public void SupportedExtensionsAreIndependentOfRegionalCasing(string file)
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("tr-TR");
            Assert.True(FileExtensionProvider.AllSupportedFileExtensions.Contains(FileTypeUtility.GetFileExtension(file)));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void FilenameLengthBoundaryIsEnforced()
    {
        Assert.True(FileNameRules.IsFilenameValid(new string('a', 255), out _));
        Assert.False(FileNameRules.IsFilenameValid(new string('a', 256), out var error));
        Assert.Equal(InvalidFilenameError.TooLong, error);
    }
}
