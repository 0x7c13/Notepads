// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.FindAndReplace;
using Windows.System;
using Windows.UI.Xaml;

namespace Notepads.Presentation.Controls.TextEditor
{
    public sealed partial class TextEditor
    {
        internal long TestCommandSearchVersion => _searchRequestVersion;
        internal object TestCommandSearchContext => _markdownSearchContext;
        internal object TestCommandFindAllResults => _findAllResults;
        internal object TestCommandFindAllContext => _findAllContext;
        internal bool TestCommandFindAllRunning => _findAllRunning;
        internal Task TestCommandFindAsync(SearchContext context, FindAndReplaceMode mode = FindAndReplaceMode.FindOnly) =>
            HandleFindAndReplaceButtonAsync(null, new FindAndReplaceEventArgs(context, "replacement", mode));
        internal bool TestCommandPreviewKey(VirtualKey key, VirtualKeyModifiers modifiers) => HandleMarkdownPreviewCommand(key, modifiers);
        internal Func<Task> TestBeforeFindControlContinuation;
        partial void BeforeFindControlContinuation(ref Task wait) => wait = TestBeforeFindControlContinuation?.Invoke();
    }

    public sealed partial class TextEditorContextFlyout
    {
        internal int TestCommandShareRequests { get; private set; }
        partial void BeforeShowShareUI(ref bool handled)
        {
            ++TestCommandShareRequests;
            handled = true; // Only the actual outbound OS share boundary is intercepted.
        }
        internal void TestCommandWordWrapClick() => ToggleWordWrapFromContext();
        internal Task TestCommandWebClickAsync() => SearchWebFromContextAsync();
        internal void TestCommandShareClick() => ShareFromContext();
    }
}

namespace Notepads.Presentation.Controls.FindAndReplace
{
    public sealed partial class FindAndReplaceControl
    {
        internal void TestCommandSubmit(FindAndReplaceMode mode, bool previous = false)
        {
            switch (mode)
            {
                case FindAndReplaceMode.FindOnly:
                    if (previous) SearchBackwardButton_OnClick(FindBar, new RoutedEventArgs());
                    else SearchForwardButton_OnClick(FindBar, new RoutedEventArgs());
                    break;
                case FindAndReplaceMode.Replace: ReplaceButton_OnClick(ReplaceBar, new RoutedEventArgs()); break;
                case FindAndReplaceMode.ReplaceAll: ReplaceAllButton_OnClick(ReplaceBar, new RoutedEventArgs()); break;
                case FindAndReplaceMode.FindAll: FindAllButton_Click(FindAllButton, new RoutedEventArgs()); break;
            }
        }
    }
}
