// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;

namespace Notepads.Presentation.Controls.TextEditor;

public sealed partial class TextEditor
{
    public event EventHandler IndentationChanged;
    public event EventHandler IndentationOverrideChanged;
    public int IndentationOverride => TextEditorCore.IndentationOverride;
    public int EffectiveIndentation => TextEditorCore.EffectiveIndentation;
    public bool CanChangeIndentation => CanChangeLanguage && Mode == TextEditorMode.Editing;
    public bool CanConvertIndentation => CanChangeIndentation && TextEditorCore.CanConvertIndentation;

    public void SetIndentationOverride(int value)
    {
        if (!CanChangeIndentation || value == -1 && DocumentLanguage.Id == "yaml") return;
        RestoreIndentationOverride(value);
    }

    private void RestoreIndentationOverride(int value) => TextEditorCore.SetIndentationOverride(value);

    public Task ConvertIndentationAsync(bool useTabs)
    {
        // Reject before RunDocumentOperationAsync can cancel an existing search.
        if (!CanExecuteSourceCommand || !CanChangeIndentation || useTabs && DocumentLanguage.Id == "yaml" ||
            ReplacementBusy() || !CanConvertIndentation) return Task.CompletedTask;
        return RunDocumentOperationAsync(async cancellation =>
        {
            if (!CanExecuteSourceCommand || ReplacementBusy() || !CanConvertIndentation || useTabs && DocumentLanguage.Id == "yaml") return;
            await TextEditorCore.ConvertIndentationAsync(useTabs, DocumentOwnerId, cancellation);
        });
    }

    private void OnIndentationChanged(object sender, EventArgs args) => IndentationChanged?.Invoke(this, EventArgs.Empty);
    private void OnIndentationOverrideChanged(object sender, EventArgs args) => IndentationOverrideChanged?.Invoke(this, EventArgs.Empty);
}
