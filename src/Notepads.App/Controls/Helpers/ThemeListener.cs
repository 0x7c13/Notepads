// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.
// Source: https://github.com/windows-toolkit/WindowsCommunityToolkit/blob/8464f8e5263686c1484732bdea86ebba3f30a075/Microsoft.Toolkit.Uwp.UI/Helpers/ThemeListener.cs


using System;
using Notepads.Infrastructure.Diagnostics;
using Windows.Foundation.Metadata;
using Windows.System;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;

namespace Notepads.Controls.Helpers;

/// <summary>
/// The Delegate for a ThemeChanged Event.
/// </summary>
/// <param name="sender">Sender ThemeListener</param>
public delegate void ThemeChangedEvent(ThemeListener sender);

/// <summary>
/// Class which listens for changes to Application Theme or High Contrast Modes
/// and Signals an Event when they occur.
/// </summary>
[AllowForWeb]
public sealed partial class ThemeListener : IDisposable
{
    /// <summary>
    /// Gets the Name of the Current Theme.
    /// </summary>
    public string CurrentThemeName => CurrentTheme.ToString();

    /// <summary>
    /// Gets or sets the Current Theme.
    /// </summary>
    public ApplicationTheme CurrentTheme { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the current theme is high contrast.
    /// </summary>
    public bool IsHighContrast { get; set; }

    /// <summary>
    /// Gets or sets which DispatcherQueue is used to dispatch UI updates.
    /// </summary>
    public DispatcherQueue DispatcherQueue { get; set; }

    /// <summary>
    /// An event that fires if the Theme changes.
    /// </summary>
    public event ThemeChangedEvent ThemeChanged;

    private readonly AccessibilitySettings _accessible = new();
    private readonly UISettings _settings = new();
    private readonly Windows.UI.Core.CoreWindow _window;
    private volatile bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemeListener"/> class.
    /// </summary>
    /// <param name="dispatcherQueue">The DispatcherQueue that should be used to dispatch UI updates, or null if this is being called from the UI thread.</param>
    public ThemeListener(DispatcherQueue dispatcherQueue = null)
    {
        var appearance = ResolveAppearance();
        CurrentTheme = appearance.Theme;
        IsHighContrast = appearance.HighContrast;

        DispatcherQueue = dispatcherQueue ?? DispatcherQueue.GetForCurrentThread();

        _accessible.HighContrastChanged += Accessible_HighContrastChanged;
        _settings.ColorValuesChanged += Settings_ColorValuesChanged;

        // Fallback in case either of the above fail, we'll check when we get activated next.
        _window = Window.Current?.CoreWindow;
        if (_window != null)
        {
            _window.Activated += CoreWindow_Activated;
        }
    }

    private void Accessible_HighContrastChanged(AccessibilitySettings sender, object args) => DispatchUpdate(false);

    // Note: This can get called multiple times during HighContrast switch, do we care?
    private void Settings_ColorValuesChanged(UISettings sender, object args) => DispatchUpdate(true);

    private void DispatchUpdate(bool onlyChanged)
    {
        if (_disposed) return;
        try
        {
            // A rejected/shutdown notification has no pending completion to
            // retain. Read current system values only inside the UI callback.
            DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Normal, () => UpdateSafely(onlyChanged));
        }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    private void CoreWindow_Activated(Windows.UI.Core.CoreWindow sender, Windows.UI.Core.WindowActivatedEventArgs args)
    {
        UpdateSafely(true);
    }

    private void UpdateSafely(bool onlyChanged)
    {
        try
        {
            if (_disposed) return;
            var appearance = ResolveAppearance();
            if (!onlyChanged || CurrentTheme != appearance.Theme || IsHighContrast != appearance.HighContrast)
                UpdateProperties(appearance.Theme, appearance.HighContrast);
        }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    private (ApplicationTheme Theme, bool HighContrast) ResolveAppearance()
    {
        var theme = Application.Current.RequestedTheme;
        var highContrast = _accessible.HighContrast;
        var scheme = _accessible.HighContrastScheme;
        ReadSystemAppearance(ref theme, ref highContrast, ref scheme);
        // Construction and later notifications use the same effective state.
        // Resolving it does not publish an event during construction.
        return highContrast && scheme?.IndexOf("white", StringComparison.OrdinalIgnoreCase) >= 0
            ? (ApplicationTheme.Light, false) : (theme, highContrast);
    }

    /// <summary>
    /// Set our current properties and fire a change notification.
    /// </summary>
    private void UpdateProperties(ApplicationTheme theme, bool highContrast)
    {
        IsHighContrast = highContrast;
        CurrentTheme = theme;
        ThemeChanged?.Invoke(this);
    }

    partial void ReadSystemAppearance(ref ApplicationTheme theme, ref bool highContrast, ref string scheme);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _accessible.HighContrastChanged -= Accessible_HighContrastChanged;
        _settings.ColorValuesChanged -= Settings_ColorValuesChanged;
        if (_window != null)
        {
            _window.Activated -= CoreWindow_Activated;
        }
    }
}
