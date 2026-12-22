// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Globalization;
using Notepads.Infrastructure.Diagnostics;

namespace NotepadsUnitTests;

public sealed class ErrorEventNameTests
{
    [Fact]
    public void ErrorDetailsNeverChangeTheExternalIdentifier()
    {
        var first = new DiagnosticException("sample message one", unchecked((int)0x80070005), new Exception("sample inner one"));
        first.Data["sample key"] = "sample value one";
        var second = new DiagnosticException("sample message two", unchecked((int)0x80070005), new Exception("sample inner two"));
        second.Data["sample key"] = "sample value two";

        Assert.Equal("Error_DiagnosticException_0x80070005", ErrorEventName.FromException(first));
        Assert.Equal(ErrorEventName.FromException(first), ErrorEventName.FromException(second));
    }

    [Fact]
    public void FormattingNeverReadsExceptionText()
    {
        Assert.Equal("Error_TextAccessThrowsException_0x80070002",
            ErrorEventName.FromException(new TextAccessThrowsException()));
    }

    [Fact]
    public void TypeAndHResultDistinguishDiagnosticCategories()
    {
        var first = new DiagnosticException("sample", 1);
        var second = new DiagnosticException("sample", 2);
        Assert.Equal("Error_DiagnosticException_0x00000001", ErrorEventName.FromException(first));
        Assert.Equal("Error_DiagnosticException_0x00000002", ErrorEventName.FromException(second));
        Assert.NotEqual(ErrorEventName.FromException(new Exception()), ErrorEventName.FromException(new InvalidOperationException()));
    }

    [Fact]
    public void HexadecimalHResultIsIndependentOfTheCurrentCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            Assert.Equal("Error_DiagnosticException_0x80004005",
                ErrorEventName.FromException(new DiagnosticException("sample", unchecked((int)0x80004005))));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void MissingExceptionUsesAFixedIdentifier()
    {
        Assert.Equal("Error_Unknown_0x00000000", ErrorEventName.FromException(null));
    }

    private sealed class DiagnosticException : Exception
    {
        public DiagnosticException(string message, int hResult, Exception inner = null) : base(message, inner)
        {
            HResult = hResult;
        }
    }

    private sealed class TextAccessThrowsException : Exception
    {
        public TextAccessThrowsException() => HResult = unchecked((int)0x80070002);
        public override string Message => throw new InvalidOperationException("Message must not be read");
        public override string StackTrace => throw new InvalidOperationException("StackTrace must not be read");
        public override string ToString() => throw new InvalidOperationException("ToString must not be called");
    }
}
