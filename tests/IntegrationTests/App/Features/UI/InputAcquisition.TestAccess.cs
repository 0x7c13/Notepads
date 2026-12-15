// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Presentation.Controls.DiffViewer;
using Notepads.Presentation.Controls.TextEditor;
using Windows.UI.Xaml.Controls;

namespace Notepads.Presentation.Helpers
{
    internal sealed partial class ControlDisableState
    {
        internal static Action<Control> TestBeforeLeaseAllocation;
        static partial void BeforeLeaseAllocation(Control control) => TestBeforeLeaseAllocation?.Invoke(control);
    }
}

namespace Notepads.Features.Documents.Storage
{
    internal sealed partial class DocumentAssetLease
    {
        internal static int TestReferenceCount(string path)
        {
            lock (RegistrySync) return Registry.TryGetValue(path, out var asset) ? asset.LeaseCount : 0;
        }
    }
}

namespace Notepads.Presentation.Theming
{
    public static partial class ThemeSettingsService
    {
        internal static int TestLazyAccentSubscriberCount(object target)
        {
            var count = 0;
            foreach (var handler in OnAccentColorChanged?.GetInvocationList() ?? [])
                if (ReferenceEquals(handler.Target, target)) ++count;
            return count;
        }
        internal static int TestEditorSubscriberCount
        {
            get
            {
                var count = 0;
                foreach (var handler in OnThemeChanged?.GetInvocationList() ?? [])
                    if (handler.Target is TextEditorCore) ++count;
                return count;
            }
        }
    }
}

namespace Notepads.Presentation.Controls.TextEditor
{
    public sealed partial class TextEditorCore
    {
        internal bool TestInputDisposed => _disposed;
        internal Control TestInputGate => _view;
    }

    public sealed partial class TextEditor
    {
        internal Control TestInputGate => InputGate;
        internal IDisposable TestAcquireInputDisable() => _inputDisableState.Acquire();
        internal void TestUnloadInputGateLazy(string name)
        {
            if (FindName(name) is not Windows.UI.Xaml.DependencyObject element) return;
            // Match production DisposeUserInterface: x:Unload alone does not
            // dispose the lazy child's global theme subscription.
            if (name == "FindAndReplacePlaceholder" && FindAndReplacePlaceholder.Content is Notepads.Presentation.Controls.FindAndReplace.FindAndReplaceControl find)
            {
                FindAndReplacePlaceholder.Retire();
                find.Dispose();
            }
            else if (name == "GoToPlaceholder" && GoToPlaceholder.Content is Notepads.Presentation.Controls.GoTo.GoToControl goTo)
            {
                GoToPlaceholder.Retire();
                goTo.Dispose();
            }
            UnloadObject(element);
        }
        internal void TestInvokeGoToCallback(string line) => GoToControl_OnGoToButtonClicked(null,
            new Notepads.Presentation.Controls.GoTo.GoToEventArgs(line));
        internal static Action<SideBySideDiffViewer> TestAfterDiffViewerCreated;
        private sealed partial class DiffGeneration
        {
            static partial void AfterViewerCreated(SideBySideDiffViewer viewer) => TestAfterDiffViewerCreated?.Invoke(viewer);
        }
    }
}
