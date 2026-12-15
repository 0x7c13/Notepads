// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Infrastructure.Threading;
using Windows.UI.Xaml;

namespace Notepads.Features.Documents.IO
{
    internal static partial class DocumentEncodingPolicy
    {
        internal static System.Text.Encoding TestAnalyzeEncoding(UtfUnknown.DetectionResult result) => AnalyzeAndGuessEncoding(result);
    }
}

namespace Notepads.Presentation.Controls.TextEditor
{
    public sealed partial class TextEditorCore
    {
        internal bool TestReadingTimerEnabled => _readingTimer?.IsEnabled == true;
        internal void TestStartReadingTimer() => _readingTimer.Start();
        internal byte[] TestReadReadingRange(long start, long end) => ReadReadingBytes(start, end);
        internal void TestReadingTick() => ReadingTimer_Tick(this, null);
        // Successful canonical attachment requires an unjournaled core. A journaled
        // owner may only exercise intentional pre-publication EOF/cancel/admission faults.
        internal Task TestLoadNativeStreamAsync(Stream stream, ulong expectedBytes, CancellationToken cancellation) =>
            LoadNativeDocumentAsync(async () =>
            {
                using var input = stream.AsInputStream();
                await Native.LoadUtf8Async(input, expectedBytes, false).AsCompletionTask(cancellation);
            });
    }
}

namespace Notepads.Presentation.Controls.FindAndReplace
{
    public sealed partial class FindAndReplaceControl
    {
        internal void TestInvokeFindAllClick() => FindAllButton_Click(FindAllButton, null);
        internal void TestInvokeFindAllAccelerator() => FindAllAccelerator_Invoked(null, null);
        internal bool TestFindAllEnabled => FindAllButton.IsEnabled;
        internal void TestSetFindAllEnabled(bool enabled) => FindAllButton.IsEnabled = enabled;
    }
}

namespace Notepads.Presentation.Controls.Dialog
{
    public sealed partial class FileRenameDialog
    {
        internal void TestSetRenameDraft(string text) { _fileNameTextBox.Text = text; UpdateValidation(); }
        internal bool TestConfirmRename() => TryRename();
    }
}

namespace Notepads.Presentation.Views.Settings
{
    public sealed partial class TextAndEditorSettingsPage
    {
        internal void TestUnbindReadingPreferences() => TextAndEditorSettings_Unloaded(this, new RoutedEventArgs());
        internal void TestRebindReadingPreferences() => TextAndEditorSettings_Loaded(this, new RoutedEventArgs());
        internal void TestPauseReadingPreferenceEvents() => Notepads.Features.Preferences.ApplicationPreferences.ReadingAidsChanged -= ReadingAids_Changed;
        internal void TestResumeReadingPreferenceEvents() => Notepads.Features.Preferences.ApplicationPreferences.ReadingAidsChanged += ReadingAids_Changed;
    }
}

namespace Notepads.Presentation.Workspace
{
    internal sealed partial class SessionController
    {
        internal Task TestHoldSessionOperationAsync(Func<Task> action) => _sessionOperations.RunAsync(_ => action());
    }
}

namespace Notepads.Presentation.Views.MainPage
{
    public sealed partial class NotepadsMainPage
    {
        internal Task TestOfferRecoveryFolderAsync() => OfferRecoveryFolderAsync();
        internal Task TestOpenRecoveryFolderAsync() => OpenRecoveryFolderAsync();
        internal void TestOpenContainingFolder() => OpenContainingFolderAsync(this, new RoutedEventArgs());
    }
}
