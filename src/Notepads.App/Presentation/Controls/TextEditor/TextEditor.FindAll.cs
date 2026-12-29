// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Threading;
using CommunityToolkit.WinUI;
using Notepads.Presentation.Controls.FindAndReplace;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Automation;
using Windows.System;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditor
{
    private DocumentSearchResults _findAllResults;
    private SearchContext _findAllContext;
    private bool _findAllRunning;
    // Shared across editors for this process, including views on other UI threads.
    private static double _preferredFindAllHeight = 220;
    private long _findAllHeightCallback;
    private bool _applyingFindAllHeight;

    private void FindAllHeightChanged(DependencyObject sender, DependencyProperty property)
    {
        if (_disposed || _applyingFindAllHeight || FindAllPanel?.Visibility != Visibility.Visible ||
            !FindAllResultsRow.Height.IsAbsolute) return;
        Volatile.Write(ref _preferredFindAllHeight, Math.Clamp(FindAllResultsRow.Height.Value,
            FindAllResultsRow.MinHeight, FindAllResultsRow.MaxHeight));
    }

    private void FindAllArea_SizeChanged(object sender, SizeChangedEventArgs args) => ApplyFindAllHeight();

    private void FindAllPanel_Loaded(object sender, RoutedEventArgs args) => ApplyFindAllHeight();

    private void ApplyFindAllHeight()
    {
        if (_disposed) return;
        _applyingFindAllHeight = true;
        try
        {
            var visible = FindAllPanel?.Visibility == Visibility.Visible && Mode != TextEditorMode.DiffPreview;
            var height = Math.Max(0, Math.Min(ActualHeight, FindAllHost.ActualHeight));
            // Keep editing space in short windows without overwriting the user's
            // preferred height when a resize, tab switch or Diff temporarily clamps it.
            FindAllEditorRow.MinHeight = visible ? Math.Min(96, height / 2) : 0;
            var maximum = visible ? Math.Max(0, height - FindAllEditorRow.MinHeight) : 0;
            FindAllResultsRow.MinHeight = Math.Min(72, maximum);
            FindAllResultsRow.MaxHeight = maximum;
            FindAllResultsRow.Height = new GridLength(Math.Clamp(Volatile.Read(ref _preferredFindAllHeight),
                FindAllResultsRow.MinHeight, maximum));
        }
        finally { _applyingFindAllHeight = false; }
    }

    private void FindAllDocumentChanged(object sender, RoutedEventArgs args)
    {
        if (_findAllResults == null && !_findAllRunning) return;
        CancelSearch();
        ClearFindAllResults();
    }

    private void BeginFindAll(SearchContext context)
    {
        FindName(nameof(FindAllPanel));
        FindAllPanel.Visibility = Visibility.Visible;
        ApplyFindAllHeight();
        _findAllResults = null;
        _findAllContext = context;
        _findAllRunning = true;
        FindAllList.ItemsSource = null;
        UpdateFindAllHeader(_resourceLoader.GetString("EditorTools_FindAllSearchingTitle"), context,
            _resourceLoader.GetString("EditorTools_Searching"));
    }

    private void ShowFindAllResults(DocumentSearchResults results, SearchContext context)
    {
        FindName(nameof(FindAllPanel));
        FindAllPanel.Visibility = Visibility.Visible;
        ApplyFindAllHeight();
        _findAllResults = results;
        _findAllRunning = false;
        FindAllList.ItemsSource = results.Rows;
        var status = string.Format(_resourceLoader.GetString(results.Limited
            ? "EditorTools_FindAllPartialCount" : results.Rows.Count == 1
                ? "EditorTools_FindAllOne" : "EditorTools_FindAllCount"), results.Rows.Count);
        UpdateFindAllHeader(status, context, results.Limited
            ? string.Format(_resourceLoader.GetString("EditorTools_FindAllLimited"), results.Rows.Count) : null);
    }

    private void InvalidateFindAll()
    {
        if (_findAllResults == null && !_findAllRunning) return;
        var context = _findAllContext;
        _findAllRunning = false;
        _findAllResults = null;
        _findAllContext = null;
        FindAllList.ItemsSource = null;
        UpdateFindAllHeader(_resourceLoader.GetString("EditorTools_FindAllStaleTitle"), context,
            _resourceLoader.GetString("EditorTools_FindAllStale"));
    }

    private void UpdateFindAllHeader(string status, SearchContext context, string message = null)
    {
        FindAllStatus.Text = status;
        var summary = status;
        FindAllQueryText.Text = string.Empty;
        FindAllRulesText.Text = string.Empty;
        if (context != null)
        {
            // Keep control characters visible without changing the actual query.
            var query = context.SearchText.Replace("\r\n", "↵").Replace('\r', '␍').Replace('\n', '␊')
                .Replace('\t', '⇥').Replace('\0', '␀').Replace('\u2028', '↵').Replace('\u2029', '¶');
            var scope = _resourceLoader.GetString("EditorTools_FindAllScope");
            var rules = _resourceLoader.GetString(context.UseRegex ? "EditorTools_FindAllRegex" : "EditorTools_FindAllText") +
                " · " + _resourceLoader.GetString(context.MatchCase ? "EditorTools_FindAllCaseSensitive" : "EditorTools_FindAllCaseInsensitive");
            var fullRules = rules;
            if (!context.UseRegex)
            {
                var wordRule = _resourceLoader.GetString(context.MatchWholeWord ? "EditorTools_FindAllWholeWord" : "EditorTools_FindAllAnyWord");
                fullRules += " · " + wordRule;
                if (context.MatchWholeWord) rules += " · " + wordRule;
            }
            // Bound layout work before XAML's width-dependent ellipsis. Never cut
            // a surrogate pair or combining sequence; the tooltip retains all text.
            var end = 0;
            while (end < query.Length)
            {
                var next = end + StringInfo.GetNextTextElementLength(query.AsSpan(end));
                if (next > 160) break;
                end = next;
            }
            var preview = end < query.Length ? query[..end] + "…" : query;
            var queryFormat = _resourceLoader.GetString("EditorTools_FindAllQuery");
            FindAllQueryText.Text = " · " + string.Format(queryFormat, preview);
            FindAllRulesText.Text = " · " + scope + " · " + rules;
            summary += "\n" + scope + "\n" + string.Format(queryFormat, query) + "\n" + fullRules;
        }
        if (!string.IsNullOrEmpty(message)) summary += "\n" + message;
        FindAllFullSummary.Text = summary;
        AutomationProperties.SetName(FindAllStatus, summary);
    }

    private void FindAllQueryChanged(object sender, SearchContext context)
    {
        if (_disposed) return;
        if (_markdownSearchContext != null && !SameSearchContext(context, _markdownSearchContext))
        {
            ClearMarkdownSearch();
            if (TextEditorCore.HasUnsettledReplacement)
            {
                ++_deferredNavigation;
                TextEditorCore.SkipReplacementFollowUp();
            }
            else CancelSearch();
        }
        if (FindAllPanel?.Visibility != Visibility.Visible) return;
        // TextChanged can arrive after a command has already read the new text.
        // That notification must not cancel a search using those same options.
        if (_findAllContext != null && context.SearchText == _findAllContext.SearchText && context.MatchCase == _findAllContext.MatchCase &&
            context.MatchWholeWord == _findAllContext.MatchWholeWord && context.UseRegex == _findAllContext.UseRegex) return;
        // Alt+C/W/E can collapse the entire results panel, including its
        // close button and resize grip. Restore focus before it disappears.
        if (CanExecuteSourceCommand && FindAndReplacePlaceholder?.IsOpen == true &&
            FocusManager.GetFocusedElement() is DependencyObject focused &&
            focused.FindAscendant<Grid>(panel => ReferenceEquals(panel, FindAllPanel)) != null)
            FindAndReplaceControl.Focus(string.Empty, FindAndReplaceMode.FindOnly);
        CancelSearch();
        ClearFindAllResults();
    }

    private void FindAllClose_Click(object sender, RoutedEventArgs args)
    {
        if (!CanExecuteSourceCommand || !IsLoaded || FindAllPanel?.Visibility != Visibility.Visible) return;
        HideFindAndReplaceControl();
        TextEditorCore.Focus(FocusState.Programmatic);
    }

    private void ClearFindAllResults()
    {
        _findAllRunning = false;
        _findAllResults = null;
        _findAllContext = null;
        if (FindAllList != null) FindAllList.ItemsSource = null;
        if (FindAllPanel != null) FindAllPanel.Visibility = Visibility.Collapsed;
        ApplyFindAllHeight();
    }

    private void FindAllList_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (!CanExecuteSourceCommand || _findAllResults == null) return;
        NavigateFindAllResult(_findAllResults.Rows.IndexOf((DocumentSearchRow)args.ClickedItem));
    }

    private void NavigateFindAllResult(int index)
    {
        if (!CanExecuteSourceCommand || _findAllResults == null) return;
        if (TextEditorCore.NavigateSearchResult(_findAllResults, index))
        {
            RevealMatchBehindFindPanel();
            TextEditorCore.Focus(FocusState.Programmatic);
        }
    }

    private void FindAllList_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!CanExecuteSourceCommand || args.Handled || args.Key != VirtualKey.Enter || _findAllResults == null) return;
        var window = Window.Current.CoreWindow;
        if (window.GetKeyState(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down) ||
            window.GetKeyState(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down)) return;

        // ListViewItem consumes Enter to invoke ItemClick. Handle it during
        // preview so keyboard confirmation can also collapse the results.
        args.Handled = true;
        ConfirmFindAllResult();
    }

    private void ConfirmFindAllResult()
    {
        if (!CanExecuteSourceCommand || _findAllResults == null) return;
        if (TextEditorCore.NavigateSearchResult(_findAllResults, FindAllList.SelectedIndex))
        {
            CancelSearch();
            ClearFindAllResults();
            RevealMatchBehindFindPanel();
            TextEditorCore.Focus(FocusState.Programmatic);
        }
    }
}
