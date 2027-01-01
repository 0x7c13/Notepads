// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using Notepads.Presentation.Theming;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    internal System.Action TestBeforeSyntaxInstall;
    partial void BeforeSyntaxProfileInstallation() => TestBeforeSyntaxInstall?.Invoke();
    private int _testSyntaxInstallCount;
    partial void SyntaxProfileInstalled() => ++_testSyntaxInstallCount;
    internal int TestSyntaxInstallCount => _testSyntaxInstallCount;
    internal string TestInstalledSyntaxProfile => _syntaxProfileKey;
    internal string TestDesiredSyntaxProfile => _desiredSyntaxProfileKey;
    internal bool TestSyntaxInstallPending => _syntaxInstallPending;
    internal int TestNativeRegexOperations => _nativeLexerOperations;
    internal int TestNativeLexerOperations => _nativeLexerOperations;
    internal System.Action TestIndentationReplacementStarted;
    internal System.Exception TestIndentationReplacementObservationFailure;
    partial void NativeIndentationReplacementStarted()
    {
        try { TestIndentationReplacementStarted?.Invoke(); }
        catch (System.Exception error) { TestIndentationReplacementObservationFailure = error; }
    }
    internal SyntaxColorRole TestAppliedSyntaxRole(int style) => _syntaxProfile.Tokens[style];
}
