// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Workspace
{
    internal sealed partial class SessionController
    {
        internal void TestSetRestoreDrainFailure(Exception error) => _restoreDrainFailure = error;
        internal void TestHoldRestoreDrain(Task work)
        {
            if (!_restoreWorker.IsCompleted || _workerRunning) throw new InvalidOperationException("The fixture must wait for restoration before holding its drain.");
            _restoreWorker = work;
        }
    }

    public sealed partial class NotepadsCore
    {
        internal Task TestRefreshAccentPresentationAsync() => UpdateAccentPresentationAsync();
        internal void TestAccentEvent(Color staleColor) => ThemeSettingsService_OnAccentColorChanged(this, staleColor);
    }
}

namespace Notepads.Presentation.Views.MainPage
{
    public sealed partial class NotepadsMainPage
    {
        internal Task TestRefreshThemePresentationAsync() => UpdateThemePresentationAsync();
        internal Task TestRefreshAccentPresentationAsync() => UpdateAccentPresentationAsync();
        internal void TestUnbindPresentation() => UnbindViewEvents();
        internal void TestBindPresentation() => BindViewEvents();
        internal Brush TestBackground => RootGrid.Background;
        internal Color TestAccentPresentation => ((SolidColorBrush)((ResourceDictionary)Resources.ThemeDictionaries["Default"])["TextControlSelectionHighlightColor"]).Color;
        internal void TestStatusVisibilityEvent(bool staleVisible) => OnStatusBarVisibilityChanged(this, staleVisible);
        internal Task TestRefreshStatusPresentationAsync() => UpdateStatusBarPresentationAsync();
        internal bool TestStatusBarVisible => StatusBar != null;
        internal Action TestAfterTabCloseRestorationResumed;
        partial void TabCloseRestorationResumed() => TestAfterTabCloseRestorationResumed?.Invoke();
        internal bool TestTabCloseTailPending => !_tabCloseTail.IsCompleted;
    }
}

namespace Notepads.Presentation.Controls.TextEditor
{
    public sealed partial class TextEditorCore
    {
        internal void TestStalePreferenceEvents()
        {
            EditorSettingsService_OnFontFamilyChanged(this, "Consolas");
            EditorSettingsService_OnFontSizeChanged(this, 9);
            EditorSettingsService_OnFontStyleChanged(this, FontSlant.Normal);
            EditorSettingsService_OnFontWeightChanged(this, 400);
            EditorSettingsService_OnDefaultTextWrappingChanged(this, false);
            EditorSettingsService_OnDefaultDisplayLineNumbersViewStateChanged(this, true);
            EditorSettingsService_OnDefaultLineHighlighterViewStateChanged(this, true);
            EditorSettingsService_OnDefaultTabIndentsChanged(this, 2);
            OnReadingAidsChanged(this, EventArgs.Empty);
            ThemeSettingsService_OnAccentColorChanged(this, Colors.Red);
        }
        internal void TestFontSizePreferenceEvent(int staleValue) => EditorSettingsService_OnFontSizeChanged(this, staleValue);
    }
}
