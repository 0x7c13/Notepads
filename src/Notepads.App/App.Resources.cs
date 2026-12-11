// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using Windows.UI.Xaml;

namespace Notepads;

public sealed partial class App
{
    private bool _controlResourcesInitialized;

    private void InitializeControlResources()
    {
        if (_controlResourcesInitialized) return;
        // These styles contain eager setters that use the app's themed palette.
        // Application.Resources is available after construction, at activation.
        // Prepare every source before adding dictionaries in their original order.
        var resources = Resources;
        var sources = new[]
        {
            "CustomSliderStyle", "CustomRadioButtonStyle", "CustomToggleSwitchStyle",
            "CustomNavigationViewItemStyle", "CustomAppBarButtonStyle"
        };
        var dictionaries = new ResourceDictionary[sources.Length];
        for (var index = 0; index < sources.Length; ++index)
            dictionaries[index] = new ResourceDictionary
            {
                Source = new Uri($"ms-appx:///Resource/{sources[index]}.xaml")
            };
        foreach (var dictionary in dictionaries) resources.MergedDictionaries.Add(dictionary);
        _controlResourcesInitialized = true;
    }
}
