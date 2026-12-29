// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

// This partial is compiled only into the isolated source-linked harness.
using System.Linq;
using System.Threading.Tasks;
using Notepads.Controls;
using Notepads.Presentation.Workspace;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Notepads.Presentation.Views.MainPage;

public sealed partial class NotepadsMainPage
{
    internal static System.Action TestApplicationExit;
    internal static System.Action TestWindowConsolidating;
    static partial void BeforeWindowConsolidation(ref bool handled)
    {
        TestWindowConsolidating?.Invoke();
        // A fixture that observes process exit must also keep the actual test
        // window alive: OS consolidation can close it before Exit is intercepted.
        if (TestApplicationExit != null) handled = true;
    }

    static partial void BeforeApplicationExit(ref bool handled)
    {
        if (TestApplicationExit == null) return;
        handled = true;
        TestApplicationExit();
    }

    internal void TestCopyFullPath() => CopyFullPath(null, null);
    internal Task TestReloadSelectedAsync() => ReloadEditorAsync(NotepadsCore.GetSelectedReadyEditor());
    internal void TestRestoreEditorFocus() => RestoreEditorFocus();
    internal bool TestViewClosed => _viewClosed;
    internal bool TestLifecycleEventsBound => _lifecycleEventsBound;
    internal bool TestLastTabMoved => _lastTabMovedToAnotherInstance;
    internal int TestFileErrorDialogRequests { get; private set; }
    partial void FileErrorDialogRequested() => TestFileErrorDialogRequests++;
    internal INotepadsCore TestCore => NotepadsCore;
    internal SessionController TestController => (SessionController)SessionController;
    internal bool TestSessionBackupEnabled => !_viewClosed && _sessionManager?.IsBackupEnabled == true;
    internal bool TestStartupComplete => _loaded;
    internal bool TestStartupAdmissionSettled => _activationReady.Task.IsCompleted;
    internal bool TestRoutingReady => _context.IsRoutingReady;
    internal Task TestDisposeWindowAsync() => DisposeWindowAsync();
    internal Task TestPendingWriteBeforeClose() => PendingWriteBeforeClose();
    internal Task TestCloseTabAsync(WorkspaceTab tab) => RequestTabCloseAsync(tab);
    internal Task TestQueueActivationAsync(System.Func<Task> operation) => QueueActivationAsync(operation);
    internal Task<bool> TestCloseWindowAsync() => RequestWindowCloseAsync();
    internal Task TestSnapshotSettingAsync(bool enabled)
    {
        Notepads.Features.Preferences.ApplicationPreferences.IsSessionSnapshotEnabled = enabled;
        return _snapshotSettingTask;
    }
    internal long TestSnapshotSettingGeneration => _snapshotSettingRequest.Generation;
    internal Task TestSnapshotSettingTask => _snapshotSettingTask;
    internal bool TestSnapshotSettingDeferred => _snapshotSettingDeferred;
    internal bool TestSnapshotSettingRetryPending => _snapshotSettingRetryPending;
    internal void TestSessionWindowActivation(bool active) => UpdateSessionBackupForActivation(active);
    internal Task TestEnteredBackgroundAsync() => SaveSessionOnEnteredBackgroundAsync();
    internal bool TestLastTabCloseInProgress => _isLastTabCloseInProgress;
    internal Task<bool> TestSaveSelectedAsAsync() => SaveAsync(NotepadsCore.GetSelectedReadyEditor(), saveAs: true);
    internal void TestRefreshMenu() => UpdateMainMenuCommands();
    internal bool TestSaveAsEnabled => MenuSaveAsButton.IsEnabled;
    internal bool TestFindEnabled => MenuFindButton.IsEnabled;
    internal string TestStatusPath => PathIndicator?.Text;
    internal string TestStatusPosition => LineColumnIndicator?.Text;
    internal bool TestStatusModified => ModificationIndicator?.Visibility == Visibility.Visible;
    internal SetsViewItem TestContainer(WorkspaceTab tab) => Sets.Items.Cast<SetsViewItem>().Single(item => ReferenceEquals(item.Tag, tab));
    internal ContentControl TestContentHost(WorkspaceTab tab) => (ContentControl)TestContainer(tab).Content;
}
