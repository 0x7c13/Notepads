// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.Storage;
using Notepads.Presentation.Controls.DiffViewer;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Theming;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class InputAcquisitionFailureTests
{
    internal static async Task RunAsync(FeatureTestHost host, StringBuilder log)
    {
        await NativeLoadFailureAsync(host);
        await DocumentLoadFailureAsync(host);
        await RestoreRetainsFailureAsync(host);
        await DiffConstructionFailureAsync(host);
        await DiffAcquisitionRetirementAsync(host, log);
        log.AppendLine("PASS: InputAcquisition — real lease-allocation faults restore native/readiness flags and asset ownership; rejected and unpublished diff constructions leave no subscribed child cores.");
    }

    private static OutOfMemoryException Fault() => new("Injected input lease allocation failure.");
    private static bool IsUnset(Control control) =>
        ReferenceEquals(control.ReadLocalValue(Control.IsEnabledProperty), DependencyProperty.UnsetValue);

    private static async Task ExpectAllocationFailureAsync(Func<Task> action)
    {
        Exception failure = null;
        try { await action().WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (Exception error) { failure = error; }
        Check(failure is OutOfMemoryException && failure.Message == "Injected input lease allocation failure.",
            "The owning operation must preserve the original injected allocation failure.");
    }

    private static async Task NativeLoadFailureAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "input-fault-native.txt", "native original"u8.ToArray());
        var core = editor.TestNativeCore;
        core.ClearValue(Control.IsEnabledProperty);
        var original = core.GetText();
        var prior = ControlDisableState.TestBeforeLeaseAllocation;
        try
        {
            ControlDisableState.TestBeforeLeaseAllocation = control => { if (ReferenceEquals(control, core)) throw Fault(); };
            using var input = new MemoryStream("never committed"u8.ToArray());
            await ExpectAllocationFailureAsync(() => core.TestLoadNativeStreamAsync(input, (ulong)input.Length, CancellationToken.None));
            Check(core.MarkdownCanRead && IsUnset(core) && core.GetText() == original,
                "Native load admission failure clears its notification/read suppression and preserves the original bytes/local intent.");
        }
        finally { ControlDisableState.TestBeforeLeaseAllocation = prior; }
        var changing = 0;
        var changed = 0;
        EventHandler changingHandler = (_, _) => ++changing;
        RoutedEventHandler changedHandler = (_, _) => ++changed;
        core.TextChanging += changingHandler;
        core.TextChanged += changedHandler;
        try
        {
            core.SetTextSelectionPosition(original.Length, original.Length);
            editor.TypeText(" after fault");
            Check(changing > 0 && changed > 0 && core.MarkdownCanRead && core.GetText() == original + " after fault",
                "Real typing after rejected native load still publishes changing/changed notifications and exact content.");
            await editor.ReloadFromEditingFileAsync();
            using var recovery = editor.CaptureRecoveryState();
            Check(core.GetText() == original && core.MarkdownCanRead,
                "A subsequent coordinated document/native reload succeeds and captures recovery after allocation failure.");
        }
        finally
        {
            core.TextChanging -= changingHandler;
            core.TextChanged -= changedHandler;
            await editor.TestStopFileChecksAsync();
        }
    }

    private static async Task DocumentLoadFailureAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "input-fault-document.txt", "document original"u8.ToArray());
        var core = editor.TestNativeCore;
        core.ClearValue(Control.IsEnabledProperty);
        await FileIO.WriteTextAsync(editor.EditingFile, "document replacement");
        var acquisitions = 0;
        var prior = ControlDisableState.TestBeforeLeaseAllocation;
        try
        {
            // Reload acquires first; reject its nested LoadAndInitialize before
            // native loading, while the real previous journal remains owned.
            ControlDisableState.TestBeforeLeaseAllocation = control =>
            {
                if (ReferenceEquals(control, core) && ++acquisitions == 2) throw Fault();
            };
            await ExpectAllocationFailureAsync(() => editor.ReloadFromEditingFileAsync());
            using var recovery = editor.CaptureRecoveryState();
            Check(acquisitions == 2 && core.GetText() == "document original" && IsUnset(core),
                "Rejected nested document admission restores prior readiness: recovery capture succeeds with original content and local intent.");
        }
        finally { ControlDisableState.TestBeforeLeaseAllocation = prior; }
        try
        {
            await editor.ReloadFromEditingFileAsync();
            using var recovery = editor.CaptureRecoveryState();
            Check(core.GetText() == "document replacement" && IsUnset(core),
                "Retrying the real reload adopts disk content and a valid recovery boundary after nested admission failure.");
        }
        finally { await editor.TestStopFileChecksAsync(); }
    }

    private static async Task RestoreRetainsFailureAsync(FeatureTestHost host)
    {
        var source = await OpenAsync(host, "input-fault-restore.txt", "recovery original"u8.ToArray());
        source.TypeText(" recovery draft");
        using var capture = source.CaptureRecoveryState();
        var paths = new[] { capture.SavedSnapshot.Baseline.File.Path, capture.RecoveryBaseline.File.Path }
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var references = paths.Select(DocumentAssetLease.TestReferenceCount).ToArray();
        var editor = new TextEditor { Id = Guid.NewGuid(), DocumentOwnerId = host.Core.DocumentOwnerId, FileNamePlaceholder = "fault restore" };
        editor.InitEmpty(Encoding.UTF8, LineEnding.Cr);
        var prior = ControlDisableState.TestBeforeLeaseAllocation;
        try
        {
            ControlDisableState.TestBeforeLeaseAllocation = control => { if (ReferenceEquals(control, editor.TestNativeCore)) throw Fault(); };
            await ExpectAllocationFailureAsync(() => editor.RestoreV2Async(capture.SavedSnapshot, capture.RecoveryBaseline,
                capture.DocumentJournal, capture.Checkpoint, source.EditingFile, capture.MetaData, capture.TextDirty));
            Check(paths.Select(DocumentAssetLease.TestReferenceCount).SequenceEqual(references),
                "Restore admission failure releases its extra saved/recovery retains from the actual asset registry while the source capture remains owned.");
            Check(editor.GetText() == "" && IsUnset(editor.TestNativeCore) && source.GetText().Contains("recovery draft", StringComparison.Ordinal),
                "Rejected recovery leaves both the empty target and captured source content unchanged.");
            ControlDisableState.TestBeforeLeaseAllocation = prior;
            await editor.RestoreV2Async(capture.SavedSnapshot, capture.RecoveryBaseline,
                capture.DocumentJournal, capture.Checkpoint, source.EditingFile, capture.MetaData, capture.TextDirty);
            Check(editor.GetText() == source.GetText(), "The same fresh target can complete real recovery after the admission fault is removed.");
        }
        finally
        {
            ControlDisableState.TestBeforeLeaseAllocation = prior;
            editor.Dispose();
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            await source.TestStopFileChecksAsync();
        }
        Check(paths.Select(DocumentAssetLease.TestReferenceCount).SequenceEqual(references),
            "Disposing the subsequently restored target returns actual asset references to the still-held source capture counts.");
    }

    private static async Task DiffConstructionFailureAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "input-fault-diff.txt", "diff saved"u8.ToArray());
        var core = editor.TestNativeCore;
        core.ClearValue(Control.IsEnabledProperty);
        editor.TypeText(" changed");
        var subscribers = ThemeSettingsService.TestEditorSubscriberCount;
        var created = 0;
        var priorAllocation = ControlDisableState.TestBeforeLeaseAllocation;
        var priorViewer = TextEditor.TestAfterDiffViewerCreated;
        TextEditorCore old = null, current = null;
        try
        {
            TextEditor.TestAfterDiffViewerCreated = _ => ++created;
            ControlDisableState.TestBeforeLeaseAllocation = control => { if (ReferenceEquals(control, core)) throw Fault(); };
            // The public command owns/logs its failure; it must not construct
            // either child editor when input admission was rejected.
            await editor.OpenSideBySideDiffViewerAsync();
            Check(created == 0 && ThemeSettingsService.TestEditorSubscriberCount == subscribers &&
                editor.Mode == TextEditorMode.Editing && IsUnset(core),
                "Diff lease allocation failure creates no globally subscribed child cores and restores source input.");
            ControlDisableState.TestBeforeLeaseAllocation = priorAllocation;
            TextEditor.TestAfterDiffViewerCreated = viewer =>
            {
                ++created;
                old = (TextEditorCore)viewer.FindName("OldEditor");
                current = (TextEditorCore)viewer.FindName("NewEditor");
                Check(ThemeSettingsService.TestEditorSubscriberCount == subscribers + 2,
                    "The fault is after construction of both actual globally subscribed diff cores.");
                throw Fault();
            };
            await editor.OpenSideBySideDiffViewerAsync();
            Check(created == 1 && old?.TestInputDisposed == true && current?.TestInputDisposed == true &&
                ThemeSettingsService.TestEditorSubscriberCount == subscribers && editor.Mode == TextEditorMode.Editing && IsUnset(core),
                "Unpublished diff construction failure disposes both completed real child cores and releases source input.");
            TextEditor.TestAfterDiffViewerCreated = priorViewer;
            await editor.OpenSideBySideDiffViewerAsync();
            Check(editor.Mode == TextEditorMode.DiffPreview, "A real diff can prepare and publish after both constructor admission failures.");
            editor.CloseSideBySideDiffViewer();
            Check(ThemeSettingsService.TestEditorSubscriberCount == subscribers && IsUnset(core),
                "Retiring the successful retry leaves only the original live source subscribers.");
        }
        finally
        {
            ControlDisableState.TestBeforeLeaseAllocation = priorAllocation;
            TextEditor.TestAfterDiffViewerCreated = priorViewer;
            editor.CloseSideBySideDiffViewer();
            await editor.TestStopFileChecksAsync();
        }
    }

    private static async Task DiffAcquisitionRetirementAsync(FeatureTestHost host, StringBuilder log)
    {
        var subscribers = ThemeSettingsService.TestEditorSubscriberCount;
        var editor = await OpenAsync(host, "input-retire-diff.txt", "diff retirement saved"u8.ToArray());
        var core = editor.TestNativeCore;
        core.ClearValue(Control.IsEnabledProperty);
        editor.TypeText(" changed");
        var tab = host.Core.GetTab(editor);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = false;
        var invoking = false;
        var inline = false;
        Exception callbackFailure = null;
        var gate = core.TestInputGate;
        var registration = gate.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) =>
        {
            if (gate.IsEnabled || observed) return;
            observed = true;
            inline = invoking;
            try { editor.Dispose(); retired.TrySetResult(); }
            catch (Exception error) { callbackFailure = error; retired.TrySetException(error); }
        });
        Task opening = null;
        try
        {
            invoking = true;
            opening = editor.OpenSideBySideDiffViewerAsync();
            invoking = false;
            await retired.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await opening.WaitAsync(TimeSpan.FromSeconds(20));
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Check(observed && callbackFailure == null && core.TestInputDisposed &&
                ThemeSettingsService.TestEditorSubscriberCount == subscribers &&
                IsUnset(core) && !gate.IsEnabled,
                "Actual source-core retirement during diff acquisition/prepare leaves no orphan subscribers or late input restoration.");
            log.AppendLine("OBS: InputAcquisition.DiffRetirement property callback was " + (inline ? "within the invoking UI call" : "deferred to a later UI turn") + ".");
        }
        finally
        {
            invoking = false;
            gate.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, registration);
            editor.Dispose();
            if (opening != null) await opening.WaitAsync(TimeSpan.FromSeconds(20));
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            host.Core.DeleteTab(tab);
        }
    }
}
