// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditorCore
{
    internal void HookExternalEvents()
    {
        ApplicationPreferences.ReadingAidsChanged += OnReadingAidsChanged;
        ApplicationPreferences.OnFontFamilyChanged += EditorSettingsService_OnFontFamilyChanged;
        ApplicationPreferences.OnDefaultTabIndentsChanged += EditorSettingsService_OnDefaultTabIndentsChanged;
        ApplicationPreferences.OnFontSizeChanged += EditorSettingsService_OnFontSizeChanged;
        ApplicationPreferences.OnFontStyleChanged += EditorSettingsService_OnFontStyleChanged;
        ApplicationPreferences.OnFontWeightChanged += EditorSettingsService_OnFontWeightChanged;
        ApplicationPreferences.OnDefaultTextWrappingChanged += EditorSettingsService_OnDefaultTextWrappingChanged;
        ApplicationPreferences.OnDefaultDisplayLineNumbersViewStateChanged += EditorSettingsService_OnDefaultDisplayLineNumbersViewStateChanged;
        ApplicationPreferences.OnDefaultLineHighlighterViewStateChanged += EditorSettingsService_OnDefaultLineHighlighterViewStateChanged;

        ThemeSettingsService.OnAccentColorChanged += ThemeSettingsService_OnAccentColorChanged;
    }

    internal void UnhookExternalEvents()
    {
        ApplicationPreferences.ReadingAidsChanged -= OnReadingAidsChanged;
        ApplicationPreferences.OnFontFamilyChanged -= EditorSettingsService_OnFontFamilyChanged;
        ApplicationPreferences.OnDefaultTabIndentsChanged -= EditorSettingsService_OnDefaultTabIndentsChanged;
        ApplicationPreferences.OnFontSizeChanged -= EditorSettingsService_OnFontSizeChanged;
        ApplicationPreferences.OnFontStyleChanged -= EditorSettingsService_OnFontStyleChanged;
        ApplicationPreferences.OnFontWeightChanged -= EditorSettingsService_OnFontWeightChanged;
        ApplicationPreferences.OnDefaultTextWrappingChanged -= EditorSettingsService_OnDefaultTextWrappingChanged;
        ApplicationPreferences.OnDefaultDisplayLineNumbersViewStateChanged -= EditorSettingsService_OnDefaultDisplayLineNumbersViewStateChanged;
        ApplicationPreferences.OnDefaultLineHighlighterViewStateChanged -= EditorSettingsService_OnDefaultLineHighlighterViewStateChanged;

        ThemeSettingsService.OnAccentColorChanged -= ThemeSettingsService_OnAccentColorChanged;
    }

    // Resolve values when the update actually applies, including after a move
    // reservation releases a coalesced preference callback.
    private Task UpdatePreferencePresentationAsync(string name, Action update) =>
        this.UpdatePresentationAsync(() => !_disposed, () => ApplyOrDeferMoveSetting(name, update));

    private async void EditorSettingsService_OnFontFamilyChanged(object sender, string fontFamily) =>
        await UpdatePreferencePresentationAsync(nameof(EditorSettingsService_OnFontFamilyChanged), () =>
        {
            FontFamily = new FontFamily(ApplicationPreferences.EditorFontFamily);
            ApplyFont();
        });

    private async void EditorSettingsService_OnDefaultTabIndentsChanged(object sender, int indentation) =>
        await UpdatePreferencePresentationAsync(nameof(EditorSettingsService_OnDefaultTabIndentsChanged),
            () => IndentationChanged?.Invoke(this, EventArgs.Empty));

    private async void EditorSettingsService_OnFontSizeChanged(object sender, int fontSize) =>
        await UpdatePreferencePresentationAsync(nameof(EditorSettingsService_OnFontSizeChanged), () => FontSize = ApplicationPreferences.EditorFontSize);

    private async void EditorSettingsService_OnFontStyleChanged(object sender, FontSlant fontStyle) =>
        await UpdatePreferencePresentationAsync(nameof(EditorSettingsService_OnFontStyleChanged), () =>
        {
            FontStyle = ApplicationPreferences.EditorFontStyle.ToFontStyle();
            ApplyFont();
        });

    private async void EditorSettingsService_OnFontWeightChanged(object sender, ushort fontWeight) =>
        await UpdatePreferencePresentationAsync(nameof(EditorSettingsService_OnFontWeightChanged), () =>
        {
            FontWeight = ApplicationPreferences.EditorFontWeight.ToFontWeight();
            ApplyFont();
        });

    private async void EditorSettingsService_OnDefaultTextWrappingChanged(object sender, bool textWrapping) =>
        await UpdatePreferencePresentationAsync(nameof(EditorSettingsService_OnDefaultTextWrappingChanged),
            () => TextWrapping = ApplicationPreferences.EditorDefaultWordWrap.ToTextWrapping());

    private async void EditorSettingsService_OnDefaultDisplayLineNumbersViewStateChanged(object sender, bool displayLineNumbers) =>
        await UpdatePreferencePresentationAsync(nameof(EditorSettingsService_OnDefaultDisplayLineNumbersViewStateChanged),
            () => DisplayLineNumbers = ApplicationPreferences.EditorDisplayLineNumbers);

    private async void EditorSettingsService_OnDefaultLineHighlighterViewStateChanged(object sender, bool displayLineHighlighter) =>
        await UpdatePreferencePresentationAsync(nameof(EditorSettingsService_OnDefaultLineHighlighterViewStateChanged),
            () => DisplayLineHighlighter = ApplicationPreferences.EditorDisplayLineHighlighter);

    private async void ThemeSettingsService_OnAccentColorChanged(object sender, Color color) =>
        await UpdatePreferencePresentationAsync(nameof(ThemeSettingsService_OnAccentColorChanged), () =>
        {
            // A contrast-scheme switch also arrives here: refresh every system color, not only the selection.
            if (_accessibility.HighContrast) ApplyTheme();
            else ApplySelectionAppearance();
        });
}
