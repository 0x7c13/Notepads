// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Infrastructure.Settings;
using Notepads.Infrastructure.Threading;
using Notepads.Presentation.Theming;
using NotepadsEditorTests;
using NotepadsIntegrationTests;
using NotepadsTestIsolation;
using NotepadsWorkspaceTests;
using Windows.ApplicationModel.Activation;
using Windows.UI.Xaml;

namespace Notepads;

// Actual product resources and services; only bootstrap and declared outbound
// boundaries differ. Every ordinary phase gets a fresh process and test run ID.
public sealed partial class App : Application
{
    public App()
    {
        TraceStartup("Managed App constructor entered.");
        WinRtAsyncExtensions.CancellationFailureReporter = static error => LoggingService.LogException(error);
        UnhandledException += (_, args) => WriteResult("FAIL: unhandled " + args.Exception);
        TraceStartup("Before InitializeComponent.");
        try
        {
            InitializeComponent();
            TraceStartup("After InitializeComponent.");
        }
        catch (Exception error)
        {
            TraceStartup("InitializeComponent threw: " + error);
            throw;
        }
    }

    // Keep construction-stage evidence separate from the actual phase result.
    // ApplicationData is the host's existing owned-run storage facade.
    private static void TraceStartup(string text)
    {
        try
        {
            File.AppendAllText(Path.Combine(ApplicationData.Current.LocalFolder.Path, "startup-stages.txt"),
                DateTime.UtcNow.ToString("O") + " " + text + Environment.NewLine);
        }
        catch
        {
            // Diagnostic storage failure must not replace the original startup outcome.
        }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var log = new StringBuilder();
        var phase = TestApplicationData.Arguments;
        if (phase.StartsWith("--markdown", StringComparison.Ordinal))
        {
            // The visual fixtures restore their original size. A persisted maximized
            // window can exceed TryResizeView's admitted restored-window bounds.
            Windows.UI.ViewManagement.ApplicationView.PreferredLaunchViewSize = new Windows.Foundation.Size(1100, 760);
            Windows.UI.ViewManagement.ApplicationView.PreferredLaunchWindowingMode =
                Windows.UI.ViewManagement.ApplicationViewWindowingMode.PreferredLaunchViewSize;
        }
        var watch = Stopwatch.StartNew();
        var success = false;
        try
        {
            // Even --test-cleanup can finish before ActivateApplication returns.
            // Yield the activation callback until the runner verifies and retains us.
            await TestProcessLifetime.WaitForRetentionAsync(ApplicationData.Current.LocalFolder.Path);
            TraceStartup("Before InitializeControlResources.");
            InitializeControlResources();
            TraceStartup("After InitializeControlResources.");
            await LoggingService.InitializeAsync(new WorkspaceLogSink());
            if (phase == "--test-cleanup")
            {
                TestApplicationData.RemoveOwnedSettings();
                log.AppendLine("PASS: owned settings container removed.");
            }
            else
            {
                InitializePreferences(phase);
                if (phase.StartsWith("--workspace-", StringComparison.Ordinal) && phase != "--workspace-commands" || phase == "--workspace")
                    await WorkspaceSuite.RunAsync(phase, log);
                else await RunFeatureAsync(phase, log);
                if (phase.StartsWith("--interactive-test ", StringComparison.Ordinal)) return;
            }
            TestApplicationData.ValidatePreservedFileGrants();
            success = true;
            log.AppendLine($"PASS: {phase} ({watch.ElapsedMilliseconds} ms).");
        }
        catch (Exception error) { log.AppendLine("FAIL: " + error); }
        try { await LoggingService.FlushAsync(); }
        catch (Exception error) { success = false; log.AppendLine("FAIL: diagnostics cleanup " + error); }
        TestReport.Write(phase, success, watch.ElapsedMilliseconds);
        WriteResult(log.ToString());
        // The test host owns its process status after awaited fixture cleanup.
        // UWP Application.Exit does not specify a numeric success exit code.
        // Keep the UI dispatcher available while CLR/COM shutdown releases
        // apartment-bound resources; blocking this thread can deadlock teardown.
        _ = Task.Run(() => Environment.Exit(success ? 0 : 1));
    }

    private static void InitializePreferences(string phase)
    {
        // Explicit restart phases retain values written by the seed process.
        if (phase is not ("--preferences-seed" or "--preferences-restart" or
            "--v1-upgrade-import" or "--v1-upgrade-restart" or "--v1-upgrade-save"))
        {
            ApplicationSettingsStore.Write(SettingsKey.RequestedThemeStr, "Dark");
            ApplicationSettingsStore.Write(SettingsKey.UseWindowsThemeBool, false);
            ApplicationSettingsStore.Write(SettingsKey.UseWindowsAccentColorBool, false);
            ApplicationSettingsStore.Write(SettingsKey.AppAccentColorHexStr, "#FF1E90FF");
            ApplicationSettingsStore.Write(SettingsKey.EditorDefaultDisplayLineNumbersBool, true);
            ApplicationSettingsStore.Write(SettingsKey.EditorDefaultLineHighlighterViewStateBool, true);
            ApplicationSettingsStore.Write(SettingsKey.EditorDefaultTextWrappingStr, "NoWrap");
            ApplicationSettingsStore.Write(SettingsKey.EditorDefaultTabIndentsInt, 4);
            ApplicationSettingsStore.Write(SettingsKey.EditorShowStatusBarBool, true);
            ApplicationSettingsStore.Write(SettingsKey.EditorEnableSessionBackupAndRestoreBool,
                phase.StartsWith("--workspace", StringComparison.Ordinal) && phase != "--workspace-commands");
            ApplicationSettingsStore.Write(SettingsKey.ExitWhenLastTabClosed, false);
        }
        ThemeSettingsService.Initialize();
        ApplicationPreferences.Initialize();
    }

    private static Task RunFeatureAsync(string phase, StringBuilder log) => phase switch
    {
        "--v1-upgrade-import" or "--v1-upgrade-restart" or "--v1-upgrade-save" => V1UpgradeTests.RunAsync(phase, log),
        "--document-content" => ContentModificationTests.RunAsync(log),
        "--document-drafts" => SaveCloseRaceTests.RunAsync(log, SaveCloseRaceTests.Batch.Drafts),
        "--document-save-all" => SaveCloseRaceTests.RunAsync(log, SaveCloseRaceTests.Batch.SaveAll),
        "--document-close" => SaveCloseRaceTests.RunAsync(log, SaveCloseRaceTests.Batch.Close),
        "--documents" => DocumentWorkflowsTests.RunAsync(log),
        "--activation" => ShellWorkflowTests.RunActivationAsync(log),
        "--open-picker" => ShellWorkflowTests.RunOpenPickerAsync(log),
        "--outbound" => ShellWorkflowTests.RunOutboundAsync(log),
        "--printing" => ShellWorkflowTests.RunPrintingAsync(log),
        "--editing-ui" => EditingUiTests.RunAsync(log),
        "--clipboard" => ClipboardContractTests.RunAsync(log),
        "--clipboard-rejected-cut" => ClipboardContractTests.RunRejectedCutAsync(log),
        "--workspace-commands" => WorkspaceCommandFeatureTests.RunAsync(log),
        "--controls-migration" => ControlsMigrationTests.RunAsync(log),
        "--markdown" => MarkdownFeatureTests.RunAsync(log),
        "--markdown-disclosures" => MarkdownFeatureTests.RunDisclosuresAsync(log),
        "--markdown-mermaid" => MarkdownMermaidTests.RunAsync(log),
        "--markdown-math-cases" => MarkdownMathCasesTests.RunAsync(log),
        "--markdown-quickwins" => MarkdownFeatureTests.RunQuickWinsAsync(log),
        "--markdown-cache-lifecycle" => MarkdownFeatureTests.RunCacheLifecycleAsync(log),
        "--markdown-cache-reflow" => MarkdownFeatureTests.RunCacheReflowAsync(log),
        "--markdown-scroll-sync-menu" => MarkdownFeatureTests.RunScrollSyncMenuAsync(log),
        "--markdown-yaml" => MarkdownFeatureTests.RunYamlAsync(log),
        "--markdown-html-controls" => MarkdownFeatureTests.RunHtmlControlsAsync(log),
        "--markdown-html-tables" => MarkdownFeatureTests.RunHtmlTablesAsync(log),
        "--markdown-selection-stability" => MarkdownFeatureTests.RunSelectionStabilityAsync(log),
        "--markdown-image-cache-stability" => MarkdownFeatureTests.RunImageCacheStabilityAsync(log),
        "--markdown-wrapped-stability" => MarkdownFeatureTests.RunWrappedStabilityAsync(log),
        "--markdown-source-find" => MarkdownFeatureTests.RunSourceFindAsync(log),
        "--markdown-viewport-geometry" => MarkdownFeatureTests.RunViewportTemplateGeometryAsync(log),
        "--markdown-viewport-refresh" => MarkdownFeatureTests.RunViewportRefreshAsync(log),
        "--markdown-host-state-repair" => MarkdownFeatureTests.RunHostStateRepairAsync(log),
        "--markdown-host-io" => MarkdownHostIoTests.RunAsync(log),
        "--markdown-broker-notes" => MarkdownFeatureTests.RunBrokerNotesAsync(log),
        "--markdown-startup-perf" => MarkdownStartupPerformanceTests.RunAsync(log),
        "--markdown-json-startup" => MarkdownStartupPerformanceTests.RunJsonAsync(log),
        "--markdown-lab-edit-replay" => MarkdownLabEditReplayTests.RunAsync(log),
        "--markdown-lab-viewport-highlight" => MarkdownLabViewportHighlightTests.RunAsync(log),
        "--markdown-resource-deferral" => MarkdownResourceDeferralTests.RunAsync(log),
        "--markdown-image-geometry" => MarkdownResourceDeferralTests.RunStableImageGeometryAsync(log),
        "--markdown-theme-width" => MarkdownThemeWidthTests.RunAsync(log),
        "--markdown-source-viewport-span" => MarkdownSourceViewportTests.RunAsync(log),
        "--markdown-source-viewport-pending-wrap" => MarkdownSourceViewportPendingWrapTests.RunAsync(log),
        "--markdown-viewport-interpolation" => MarkdownViewportInterpolationTests.RunAsync(log),
        "--markdown-core-interop" => MarkdownFeatureTests.RunCoreInteropAsync(log),
        "--markdown-core-reading" => MarkdownCoreReadingTests.RunAsync(log),
        "--markdown-core-images" => MarkdownCoreImageTests.RunAsync(log),
        "--markdown-core-highlight" => MarkdownCoreHighlightTests.RunAsync(log),
        "--print-state" => WorkspaceCommandFeatureTests.RunPrintStateAsync(log),
        "--preferences" => PreferenceFeatureTests.RunAsync(log),
        "--preferences-store" => PreferenceFeatureTests.RunStoreAsync(log),
        "--preferences-corrupt-encoding" => PreferenceFeatureTests.RunCorruptEncodingAsync(log),
        "--preferences-seed" => PreferenceFeatureTests.SeedAsync(log),
        "--preferences-restart" => PreferenceFeatureTests.VerifyRestartAsync(log),
        "--appearance" => AppearanceFeatureTests.RunAsync(log),
        "--zoom-language" => AppearanceFeatureTests.RunZoomAndLanguageAsync(log),
        "--view-modes" => AppearanceFeatureTests.RunViewModeAsync(log),
        "--editor" => EditorSuite.RunAsync("", log),
        "--bidi" => BidiTests.RunAsync(log),
        "--bidi-performance" => BidiPerformanceTests.RunAsync(log),
        "--bidi-direction-comparison" => BidiPerformanceTests.CompareDirectionsAsync(log),
        "--reading-order" => ReadingOrderFeatureTests.RunAsync(log),
        "--scroll-restoration" => ScrollRestorationTests.RunAsync(log),
        "--document-format-performance" => DocumentFormatPerformanceTests.RunAsync(log),
        "--smooth-scroll-performance" => ScrollPerformanceTests.RunAsync(log),
        "--scroll-cadence" => ScrollCadenceTests.RunAsync(log),
        "--jsonl-performance" => LongLineScrollPerformanceTests.RunJsonlAsync(log),
        "--jsonl-trace" => LongLineScrollPerformanceTests.RunJsonlAsync(log, traceScroll: true),
        "--long-line-risk-performance" => LongLineScrollPerformanceTests.RunRiskAsync(log),
        "--short-line-performance" => LongLineScrollPerformanceTests.RunShortLineAsync(log),
        "--short-line-trace" => LongLineScrollPerformanceTests.RunShortLineAsync(log, traceScroll: true),
        "--long-line-scroll" => LongLineScrollPerformanceTests.RunAsync(log),
        "--long-line-scroll-external" => LongLineScrollPerformanceTests.RunAsync(log, externalInput: true),
        "--long-lines" => LongLineScrollPerformanceTests.RunCorrectnessAsync(log),
        "--persistence" or "--session-resilience" or "--syntax" or "--diff" or "--search" or
        "--automation-navigation" or "--native-storage" or "--window-move" or "--native-faults" or "--regex-memory" or "--literal-performance" or "--performance" or
        "--preview" or "--bidi-preview" => EditorSuite.RunAsync(phase, log),
        _ when phase.StartsWith("--lease-", StringComparison.Ordinal) || phase.StartsWith("--restore-perf-", StringComparison.Ordinal) ||
            phase.StartsWith("--interactive-test ", StringComparison.Ordinal) => EditorSuite.RunAsync(phase, log),
        _ => throw new ArgumentException("Unknown integration phase: " + phase)
    };

    private static void WriteResult(string text) => File.WriteAllText(Path.Combine(ApplicationData.Current.LocalFolder.Path, "results.txt"), text);
}
