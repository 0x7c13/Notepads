// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.FindAndReplace;
using Notepads.Presentation.Controls.GoTo;
using Notepads.Presentation.Theming;
using Notepads.Presentation.Views.Settings;
using Windows.UI;
using Windows.UI.Xaml;
using static NotepadsIntegrationTests.FeatureUI;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class AppearanceFeatureTests
{
    private static async Task CheckPresentationLifetimesAsync(FeatureTestHost host, StringBuilder log)
    {
        using var appearance = PreserveAppearance();
        FindAndReplaceControl find = null;
        GoToControl goTo = null;
        HostBackdropAcrylicBrush brush = null;
        TaskCompletionSource release = null;
        try
        {
            find = new FindAndReplaceControl();
            goTo = new GoToControl();
            brush = new HostBackdropAcrylicBrush
            {
                LuminosityColor = Color.FromArgb(255, 46, 46, 46),
                TintOpacity = .65f,
                NoiseTextureUri = new Uri("ms-appx:///Assets/noise_high.png")
            };
            using var listener = new Notepads.Controls.Helpers.ThemeListener();
            var listenerEvents = 0;
            var listenerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            listener.ThemeChanged += _ =>
            {
                ++listenerEvents;
                listenerEntered.TrySetResult();
                throw new InvalidOperationException("Injected theme subscriber failure.");
            };
            listener.TestQueueThemeUpdate();
            await listenerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(listenerEvents == 1, "A real queued ThemeListener callback contains a throwing subscriber.");
            listener.TestQueueThemeUpdate();
            listener.Dispose(); listener.Dispose();
            await host.Page.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            Check(listenerEvents == 1, "Queued ThemeListener notifications cannot publish after disposal.");
            using var whiteListener = Notepads.Controls.Helpers.ThemeListener.TestCreateWithAppearance(
                ApplicationTheme.Dark, true, "High Contrast White");
            Check(!whiteListener.IsHighContrast && whiteListener.CurrentTheme == ApplicationTheme.Light,
                "Construction immediately resolves injected High Contrast White to the same effective Light/non-contrast state as notifications.");
            var whiteEvents = 0;
            whiteListener.ThemeChanged += _ => ++whiteEvents;
            whiteListener.TestQueueChangedAppearance();
            whiteListener.TestQueueChangedAppearance();
            await host.Page.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => { });
            Check(whiteEvents == 0 && !whiteListener.IsHighContrast && whiteListener.CurrentTheme == ApplicationTheme.Light,
                "Queued unchanged-appearance callbacks compare effective High Contrast White state and do not publish again; the OS scheme itself is injected.");
            await CheckAppearancePublicationAsync(host, log);
            await CheckContrastPresentationAsync(host, log);
            await CheckSurfaceResourcesAsync(host, log);
            await CheckControlStateResourcesAsync(host, log);
            await CheckContrastSystemPaletteAsync(host, log);
            await CheckNotificationTemplatesAsync(host, log);
            var personalization = await SettingsAsync<PersonalizationSettingsPage>(host.Page, "Personalization");
            var retainedPicker = personalization.TestPickerColor;
            var retiredPageUpdate = personalization.TestRefreshAccentAsync();
            var retiredAvailability = personalization.TestRefreshAvailabilityAsync();
            personalization.TestUnbindPresentation();
            ThemeSettingsService.AppAccentColor = Colors.Orange;
            await Task.WhenAll(retiredPageUpdate, retiredAvailability);
            Check(personalization.TestPickerColor == retainedPicker,
                "Queued personalization callbacks leave an unloaded page unchanged.");
            personalization.TestBindPresentation();
            var currentPageUpdate = personalization.TestRefreshAccentAsync();
            ThemeSettingsService.AppAccentColor = Colors.Purple;
            await currentPageUpdate;
            Check(personalization.TestPickerColor == Colors.Purple && personalization.TestTintColor == ThemeSettingsService.GetEffectiveAccentColor(),
                "Reloaded personalization callbacks read the latest service color on the UI thread.");

            var retiredFindColor = find.TestSelectionColor;
            var retiredGoToColor = goTo.TestSelectionColor;
            ThemeSettingsService.AppAccentColor = Colors.Red;
            var findUpdate = find.TestRefreshAccentAsync();
            var goToUpdate = goTo.TestRefreshAccentAsync();
            find.Dispose(); find.Dispose();
            goTo.Dispose(); goTo.Dispose();
            await Task.WhenAll(findUpdate, goToUpdate);
            Check(find.TestSelectionColor == retiredFindColor && goTo.TestSelectionColor == retiredGoToColor,
                "Accent notifications queued before disposal cannot update retired Find/GoTo controls.");

            FindAndReplaceControl currentFind = null;
            GoToControl currentGoTo = null;
            try
            {
                currentFind = new FindAndReplaceControl();
                currentGoTo = new GoToControl();
                ThemeSettingsService.AppAccentColor = Colors.Blue;
                var pendingFind = currentFind.TestRefreshAccentAsync();
                var pendingGoTo = currentGoTo.TestRefreshAccentAsync();
                ThemeSettingsService.AppAccentColor = Colors.Green;
                await Task.WhenAll(pendingFind, pendingGoTo);
                Check(currentFind.TestSelectionColor == ThemeSettingsService.GetEffectiveAccentColor() && currentGoTo.TestSelectionColor == ThemeSettingsService.GetEffectiveAccentColor(),
                    "Queued accent notifications read the latest service color.");
            }
            finally { currentGoTo?.Dispose(); currentFind?.Dispose(); }

            var originalWindowProbe = ThemeSettingsService.TestPresentationWindow;
            try
            {
                if (ThemeSettingsService.TestIsHighContrast)
                    ThemeSettingsService.TestPresentationWindow = ThemeSettingsService.ThemeMode == ElementTheme.Light ? Colors.White : Colors.Black;
                var about = await SettingsAsync<AboutPage>(host.Page, "About");
                var icon = about.TestIcon;
                var aboutUpdate = about.TestRefreshThemeAsync();
                about.TestUnbindTheme();
                ThemeSettingsService.SetTheme(ThemeSettingsService.ThemeMode == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light);
                if (ThemeSettingsService.TestIsHighContrast)
                    ThemeSettingsService.TestPresentationWindow = ThemeSettingsService.ThemeMode == ElementTheme.Light ? Colors.White : Colors.Black;
                await aboutUpdate;
                Check(about.TestIcon == icon, "A queued About appearance callback cannot update an unloaded page.");
                about.TestBindTheme();
                Check(about.TestIcon != icon && about.TestIcon.AbsolutePath.EndsWith(ThemeSettingsService.GetEffectiveAssetTheme() == ElementTheme.Light
                    ? "appicon_b.png" : "appicon_w.png", StringComparison.Ordinal),
                    "Reloading About refreshes a distinct effective asset theme; HC Window polarity is injected when manual theme alone cannot change the asset.");
            }
            finally { ThemeSettingsService.TestPresentationWindow = originalWindowProbe; }

            foreach (var invalid in new[] { null, "", "#not-a-color", "#GGGGGGGG", "#1234567890" })
                Check(ThemeSettingsService.TestReadPersistedColor(invalid, Colors.Purple) == Colors.Purple,
                    "Corrupt persisted accent color falls back without interrupting startup: " + invalid);
            Check(ThemeSettingsService.TestReadPersistedColor("#FF1478A0", Colors.Purple) == Color.FromArgb(255, 20, 120, 160),
                "A valid retained color preserves its ARGB bytes.");
            Check(ThemeSettingsService.TestReadPersistedColor("#1478A0", Colors.Purple) == Color.FromArgb(255, 20, 120, 160),
                "A conventional RGB color receives opaque alpha.");
            foreach (var invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                AppearancePreferences.BackgroundTintOpacity = invalid;
                ThemeSettingsService.TestLoadTintOpacity();
                Check(ThemeSettingsService.AppBackgroundPanelTintOpacity == .75,
                    "Non-finite persisted opacity loads a finite default.");
                ThemeSettingsService.AppBackgroundPanelTintOpacity = invalid;
                Check(ThemeSettingsService.AppBackgroundPanelTintOpacity == .75 && AppearancePreferences.BackgroundTintOpacity == .75,
                    "Non-finite live opacity cannot enter composition or persisted settings.");
            }
            foreach (var (value, expected) in new[] { (-1.0, 0.0), (2.0, 1.0) })
            {
                AppearancePreferences.BackgroundTintOpacity = value;
                ThemeSettingsService.TestLoadTintOpacity();
                Check(ThemeSettingsService.AppBackgroundPanelTintOpacity == expected,
                    "Out-of-range persisted opacity is clamped to a valid composition scalar.");
            }
            ThemeSettingsService.AppBackgroundPanelTintOpacity = .65;
            if (!new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
            {
                var background = ThemeSettingsService.TestBackgroundBrush(ElementTheme.Light) as HostBackdropAcrylicBrush;
                Check(background != null, "The supported acrylic branch supplies the live background brush.");
                var dark = ThemeSettingsService.TestBackgroundBrush(ElementTheme.Dark);
                Check(ReferenceEquals(background, dark) && background.FallbackColor == background.LuminosityColor &&
                    background.FallbackColor == Color.FromArgb(255, 46, 46, 46),
                    "A reused acrylic background updates its fallback color with its current dark luminosity.");
            }
            else Check(ThemeSettingsService.TestBackgroundBrush(ElementTheme.Light) == null &&
                ThemeSettingsService.TestBackgroundBrush(ElementTheme.Dark) == null,
                "High contrast leaves the adaptive page background exposed instead of installing custom acrylic or grey.");

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            brush.TestHoldBuild(entered, release.Task);
            brush.TestConnect();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await brush.TestSystemChangeAsync();
            brush.TestDisconnect();
            Check(!brush.TestEventsBound, "Disconnect detaches system events before an in-flight rebuild settles.");
            release.TrySetResult();
            await brush.TestDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(!brush.TestHasCompositionBrush && brush.TestResources == null && !brush.TestEventsBound,
                "A disconnected generation and its queued rebuild cannot resurrect composition resources or subscriptions.");

            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            brush.TestHoldBuild(entered, release.Task);
            brush.TestConnect();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var disconnectedGeneration = brush.TestGeneration;
            brush.TestDisconnect();
            brush.TestConnect();
            var reconnectedGeneration = brush.TestGeneration;
            brush.TestHoldBuild(null, null);
            release.TrySetResult();
            if (brush != null) await brush.TestDrainAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Check(!brush.TestPublishedGenerations.Contains(disconnectedGeneration) &&
                brush.TestPublishedGenerations.Contains(reconnectedGeneration) && brush.TestEventsBound,
                "Disconnect and reconnect while a build is awaiting cannot publish or clear the newer connection's graph.");
            var previous = brush.TestResources;
            Check(previous != null && brush.TestHasCompositionBrush, "A new connection can build its own current resource graph.");
            await brush.TestSystemChangeAsync();
            if (brush != null) await brush.TestDrainAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Check(brush.TestResourcesDisposed(previous) && !ReferenceEquals(previous, brush.TestResources),
                "Replacing an acrylic graph deterministically disposes the prior graph and its owned noise resources.");

            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            brush.TestHoldPropertyCapture(entered, release.Task);
            await brush.TestSystemChangeAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var staleGeneration = brush.TestGeneration;
            await brush.TestSystemChangeAsync();
            var currentGeneration = brush.TestGeneration;
            Check(currentGeneration > staleGeneration, "Each queued system policy change retires the in-flight generation.");
            brush?.TestHoldPropertyCapture(null, null);
            release.TrySetResult();
            if (brush != null) await brush.TestDrainAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Check(!brush.TestPublishedGenerations.Contains(staleGeneration) &&
                brush.TestPublishedGenerations.Contains(currentGeneration),
                "Only the newest system policy can publish after an older build crossed an async boundary.");

            if (brush.TestPublishedProperties.Source1.HasValue)
            {
                foreach (var stage in new[] { 1, 2, 3 })
                {
                    brush.TestNoiseFailureStage = stage;
                    var created = brush.TestNoiseResourcesCreated;
                    var disposed = brush.TestNoiseResourcesDisposed;
                    await brush.TestSystemChangeAsync();
                    if (brush != null) await brush.TestDrainAsync().WaitAsync(TimeSpan.FromSeconds(20));
                    Check(brush.TestNoiseResourcesCreated - created == stage &&
                        brush.TestNoiseResourcesDisposed - disposed == stage && brush.TestOwnedResourceCount == 2,
                        "Partial noise failure disposes every local composition resource before retaining the no-noise graph: " + stage);
                }
                brush.TestNoiseFailureStage = 0;
                log.AppendLine("PASS: Appearance.AcrylicNoiseFailure — injected failures after real device/surface/brush creation dispose all partial resources before no-noise fallback.");
            }
            else log.AppendLine("QUALIFICATION: Appearance.AcrylicNoiseFailure requires enabled system effects; current policy chose color fallback.");

            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            brush.TestHoldPropertyCapture(entered, release.Task);
            await brush.TestSystemChangeAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // This gate follows effect-property capture and precedes bitmap
            // loading. The live DP callbacks can only update the previous graph.
            var latestColor = Color.FromArgb(255, 180, 60, 110);
            brush.LuminosityColor = latestColor;
            brush.TintOpacity = .8f;
            release.TrySetResult();
            if (brush != null) await brush.TestDrainAsync().WaitAsync(TimeSpan.FromSeconds(20));
            brush?.TestHoldPropertyCapture(null, null);
            var published = brush.TestPublishedProperties;
            Check(published.Color == latestColor && (!published.Source1.HasValue ||
                Math.Abs(published.Source1.Value - .13f) < .0001f && Math.Abs(published.Source2.Value - .87f) < .0001f),
                "A new acrylic or fallback graph publishes the latest color/tint after an in-flight property change.");
            if (published.Source1.HasValue)
            {
                foreach (var (value, expected) in new[] { (float.NaN, .8375f), (float.PositiveInfinity, .8375f),
                    (float.NegativeInfinity, .8375f), (-1f, .35f), (2f, 1f) })
                {
                    brush.TintOpacity = value;
                    var scalar = brush.TestPublishedProperties;
                    Check(Math.Abs(scalar.Source1.Value - (1 - expected)) < .0001f &&
                        Math.Abs(scalar.Source2.Value - expected) < .0001f,
                        "Live tint callbacks keep finite bounded composition amounts for invalid values.");
                }
            }
            log.AppendLine(published.Source1.HasValue
                ? "PASS: Appearance.AcrylicCurrentProperties — color/tint changed after effect capture survive bitmap work and graph publication; invalid live tint callbacks remain finite/bounded."
                : "PASS: Appearance.AcrylicFallbackCurrentProperties — the current system effects policy chose color fallback; gated publication uses the latest color. Effect-scalar checks require enabled system effects.");

            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            brush.TestHoldBuild(entered, release.Task);
            await brush.TestSystemChangeAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await brush.TestSystemChangeAsync();
            previous = brush.TestResources;
            brush.Dispose(); brush.Dispose();
            release.TrySetResult();
            await brush.TestDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
            brush.TestConnect();
            Check(!brush.TestHasCompositionBrush && brush.TestResources == null && !brush.TestEventsBound &&
                brush.TestResourcesDisposed(previous),
                "Dispose drains in-flight work without disposing a semaphore with waiters, closes resources and prevents reconnection.");
            log.AppendLine("PASS: Appearance.PresentationLifetime — retired/queued About callbacks switch to a distinct theme; Find/GoTo effective current-state reads, corrupt color/non-finite opacity and gated acrylic ownership." +
                (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast
                    ? " Windows contrast keeps effective selection colors stable, so RGB-based Find/GoTo retirement discrimination and custom acrylic reuse require non-contrast mode."
                    : " Distinct custom selection colors discriminate retired Find/GoTo guards; reused acrylic updates its fallback."));
        }
        finally
        {
            release?.TrySetResult();
            brush?.TestHoldPropertyCapture(null, null);
            brush?.Dispose(); goTo?.Dispose(); find?.Dispose();
            if (brush != null) await brush.TestDrainAsync().WaitAsync(TimeSpan.FromSeconds(20));
            appearance.Dispose();
        }
    }
}
