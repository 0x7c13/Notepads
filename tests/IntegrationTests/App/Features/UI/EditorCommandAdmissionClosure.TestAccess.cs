// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace Notepads.Presentation.Controls.TextEditor
{
    public sealed partial class TextEditorCore
    {
        internal object TestClosureRawMatch => _markdownSearchMatch;
        internal long TestClosureMatchSerial => _markdownSearchSerial;
        internal ulong TestClosureDocumentAttachmentGeneration => _view.DocumentAttachmentGeneration;
        internal long TestClosureLoadGeneration => _loadGeneration;
        internal long TestClosureDisableStateGeneration => _inputDisableState.Generation;
        internal long TestClosureInputDisableGeneration => _inputDisableGeneration;
        // Instance-owned observations retain the original keyboard paste tasks.
        // Never filter completed/faulted work or invoke the command a second time.
        private readonly List<Task> _testClosurePasteCommands = new();
        partial void ObservePasteCommandTask(Task work) => _testClosurePasteCommands.Add(work);
        internal int TestClosurePasteCommandCount => _testClosurePasteCommands.Count;
        internal Task TestClosureDrainPasteCommandsAsync() => Task.WhenAll(_testClosurePasteCommands.ToArray());
        internal Func<bool> TestBeforeCopyDiffSelection;
        partial void BeforeCopyDiffSelection(ref bool handled) =>
            handled = TestBeforeCopyDiffSelection?.Invoke() == true;
    }

    public sealed partial class TextEditor
    {
        internal long TestClosureSourcePresentationEpoch => _sourcePresentationEpoch;
        internal long TestClosureOuterDisableStateGeneration => _inputDisableState.Generation;
        internal bool TestClosurePresentationEverLoaded => _presentationEverLoaded;
        internal bool TestClosureCachedPresentationHidden => _cachedPresentationHidden;
        internal bool TestClosureEscapeCommand() => TryHandleEscapeCommand();
        // Invokes TextEditor_KeyDown(this, null) to exercise the CanExecuteOuterCommand
        // forwarding gate without fabricating WinRT KeyRoutedEventArgs. Because
        // TextEditor_KeyDown forwards e unchanged and NotepadsMainPage.OnTextEditorKeyDown
        // dereferences e.Key for the selected hosted editor, callers may invoke this ONLY
        // when CanExecuteOuterCommand is false (blocked hosted checks) OR on a never-loaded
        // standalone TextEditor with no Workspace/Page KeyDown subscribers. Real Page and
        // core keyboard dispatch are covered by typed core keyboard adapters, EditingUiTests,
        // and Automation/Navigation gates rather than null-arg forwarding.
        internal void TestClosureForwardOuterKeyDown() => TextEditor_KeyDown(this, null);
        internal void TestClosureFindAllRow(int index) => NavigateFindAllResult(index);
        internal void TestClosureFindAllClose() => FindAllClose_Click(this, new RoutedEventArgs());
        internal Func<Task> TestBeforeSearchPresentation;
        partial void BeforeSearchResultPresentation(ref Task wait) => wait = TestBeforeSearchPresentation?.Invoke();
    }

    public sealed partial class TextEditorContextFlyout
    {
        // Instance-owned observations retain the original returned tasks. Never
        // filter completed/faulted work or invoke the command a second time.
        private readonly List<Task> _testClosureContextCommands = new();
        partial void ObserveContextCommandTask(Task work) => _testClosureContextCommands.Add(work);
        internal Task TestClosureDrainContextCommandsAsync() => Task.WhenAll(_testClosureContextCommands.ToArray());
        internal IEnumerable<MenuFlyoutItem> TestClosureClickItems => Items.OfType<MenuFlyoutItem>()
            .Concat(_lineTools.Items.OfType<MenuFlyoutItem>());
        internal Task TestClosurePasteAsync() => PasteFromContextAsync();
        internal void TestClosureToggleScrollSync() => PreviewScrollSync.IsChecked = !PreviewScrollSync.IsChecked;
    }
}

namespace Notepads.Presentation.Controls.FindAndReplace
{
    public sealed partial class FindAndReplaceControl
    {
        internal Button TestClosureDismissButton => DismissButton;
        internal MenuFlyoutItem TestClosureFindAllButton => FindAllButton;
        internal KeyboardAccelerator TestClosureFindAllAccelerator => FindAndReplaceRootGrid.KeyboardAccelerators
            .OfType<KeyboardAccelerator>()
            .Single(a => a.Key == VirtualKey.Enter && a.Modifiers == VirtualKeyModifiers.Control);
        internal void TestClosureInvokeFindAllAccelerator() => FindAllAccelerator_Invoked(TestClosureFindAllAccelerator, null);
        internal void TestClosureRefreshOptionFlyout() => OptionButtonFlyout_Opening(OptionButton.Flyout, null);
    }
}

namespace Notepads.Presentation.Controls.GoTo
{
    public sealed partial class GoToControl
    {
        internal Button TestClosureDismissButton => DismissButton;
        internal void TestClosureSubmit() => SearchButton_OnClick(SearchButton, new RoutedEventArgs());
        // These entry checks must return before inspecting a routed payload.
        // Live key behavior is covered by the existing keyboard/UIA fixtures.
        internal void TestClosureBlockedKeyEntries()
        {
            GoToBar_OnKeyDown(GoToBar, null);
            GoToRootGrid_KeyDown(this, null);
        }
        internal void TestClosureDismiss() => DismissButton_OnClick(this, new RoutedEventArgs());
    }
}
