// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Notepads.Features.WebSearch;
using Notepads.Infrastructure.Settings;
using Windows.Storage;

namespace Notepads.Features.Preferences;

public static partial class ApplicationPreferences
{
    internal const string SearchSelectionKey = "EditorSearchSelection";

    public static void SetSearchSelection(SearchEngine engine, string template)
    {
        if (!Enum.IsDefined(engine)) throw new ArgumentOutOfRangeException(nameof(engine));
        template ??= string.Empty;
        if (template.Length > SearchTemplateValidator.MaximumTemplateLength)
            throw new ArgumentOutOfRangeException(nameof(template));
        if (engine == SearchEngine.Custom && !SearchTemplateValidator.IsValidCustomTemplate(template))
            throw new ArgumentException("A custom search selection requires a valid bounded template.", nameof(template));
        PersistPreference(SearchSelectionKey, new ApplicationDataCompositeValue
        {
            ["Version"] = 1, ["Engine"] = engine.ToString(), ["Template"] = template
        });
        _editorDefaultSearchEngine = engine;
        _editorCustomMadeSearchUrl = template;
    }
}
