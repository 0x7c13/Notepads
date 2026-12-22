// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Presentation.Controls.TextEditor;
using Windows.Storage;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class FileStatusPollingTests
{
    internal static async Task RunAsync(FeatureTestHost host, StringBuilder log)
    {
        await DiffPresentationAsync(host, log);
        await RecoverSameOwnerAsync(host);
        await CancelHeldOwnerAsync(host, replace: false);
        await CancelHeldOwnerAsync(host, replace: true);
        log.AppendLine("PASS: FilePolling.Recovery — one injected metadata-provider failure retains the real owner and normal interval; a later actual metadata read detects an external edit without another Start/activation; cancellation and replacement drain held owners.");
    }

    private static async Task DiffPresentationAsync(FeatureTestHost host, StringBuilder log)
    {
        const string baseline = ".LOG\rvisible diff source";
        var file = await host.Folder.CreateFileAsync("poll-initial-diff.log", CreationCollisionOption.FailIfExists);
        await FileIO.WriteTextAsync(file, baseline);
        var editor = (TextEditor)await host.Core.CreateTextEditorAsync(Guid.NewGuid(), file);
        var core = editor.TestNativeCore;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource editingFenced = null;
        TaskCompletionSource editingReady = null;
        var reads = 0;
        var loads = 0;
        IDisposable nested = null;
        string State() => $"mode={editor.Mode}, readyView={editor.IsPresentationEnabled}, sourceReady={core.IsInputEnabled}, " +
            $"privateOuter={editor.TestInputGate.IsEnabled}, privateCore={core.TestInputGate.IsEnabled}, " +
            $"presented={host.Core.GetTab(editor)?.HasBeenPresented}, reads={reads}, customLoads={loads}, " +
            editor.TestPresentationState + ", text=" + editor.GetText();
        async Task WaitAsync(Task signal, string message)
        {
            try { await signal.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException error) { throw new TimeoutException(message + " " + State(), error); }
        }
        void OnLoaded(object sender, Windows.UI.Xaml.RoutedEventArgs args)
        {
            ++loads;
            loaded.TrySetResult();
        }
        void OnReadiness(object sender, EventArgs args)
        {
            if (editor.Mode != TextEditorMode.Editing) return;
            if (core.IsInputEnabled) editingReady?.TrySetResult();
            else editingFenced?.TrySetResult();
        }
        editor.Loaded += OnLoaded;
        editor.InputReadinessChanged += OnReadiness;
        editor.TestFileStatusMetadataRead = (observed, _) =>
        {
            if (!ReferenceEquals(observed, file)) throw new InvalidOperationException("Only the bound diff file may enter its metadata observation.");
            if (Interlocked.Increment(ref reads) == 1) firstRead.TrySetResult();
            else nextRead.TrySetResult();
            return Task.CompletedTask; // Continue into the actual file metadata read.
        };
        try
        {
            core.SetTextSelectionPosition(baseline.Length, baseline.Length);
            editor.TypeText(" dirty");
            var source = baseline + " dirty";
            Check(!editor.IsLoaded && editor.GetText() == source,
                "The actual prepared source is modified before its first visual attachment. " + State());
            await editor.OpenSideBySideDiffViewerAsync();
            Check(editor.Mode == TextEditorMode.DiffPreview && !core.IsInputEnabled && !core.TestInputGate.IsEnabled && loads == 0,
                "A prepared detached diff retains its source fence before any Loaded admission. " + State());
            host.Core.OpenTextEditor(editor);
            await WaitAsync(loaded.Task, "The real initial diff attachment publishes its custom Loaded admission.");
            Check(editor.IsLoaded && host.Core.GetTab(editor).HasBeenPresented && editor.IsPresentationEnabled &&
                !core.IsInputEnabled && !editor.CanChangeLanguage && editor.TestPollingActive && editor.GetText() == source,
                "A current published diff presents and polls while its source commands and initial LOG append remain fenced. " + State());
            await WaitAsync(firstRead.Task, "The visible diff enters its first real file metadata observation.");
            var owner = editor.TestFilePollingOwner;
            var completion = editor.TestFilePollingCompletion;
            await FileIO.WriteTextAsync(file, "external diff file update");
            File.SetLastWriteTimeUtc(file.Path,
                DateTime.FromFileTimeUtc(editor.LastSavedSnapshot.DateModifiedFileTime).AddMinutes(4));
            await WaitAsync(nextRead.Task, "The same foreground diff reaches its next normal-interval metadata read.");
            await UntilAsync(() => editor.FileModificationState == FileModificationState.Modified,
                "Actual diff polling publishes the external change without a new Start or activation.");
            Check(ReferenceEquals(owner, editor.TestFilePollingOwner) && !completion.IsCompleted && !core.IsInputEnabled && editor.GetText() == source,
                "Persistent diff source ownership does not stop or replace its live polling generation. " + State());

            Check(editor.SetCachedPresentationVisible(false) && !editor.TestPollingActive && !editor.IsPresentationEnabled,
                "Hiding the cached diff cancels current-view polling. " + State());
            Check(editor.SetCachedPresentationVisible(true) && editor.TestPollingActive && editor.IsPresentationEnabled &&
                !core.IsInputEnabled && editor.GetText() == source && loads == 1,
                "Returning the cached diff resumes presentation without enabling its source or consuming LOG. " + State());

            nested = core.AcquireInputDisable();
            // Earlier preparation callbacks belong to a different admission.
            // Arm only the receipt owned by this no-edge close transition.
            editingFenced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            editor.CloseSideBySideDiffViewer();
            await WaitAsync(editingFenced.Task, "Closing diff explicitly reconciles Editing while a nested source owner produces no gate edge.");
            Check(editor.Mode == TextEditorMode.Editing && !editor.TestPollingActive && !editor.IsPresentationEnabled &&
                !core.IsInputEnabled && editor.GetText() == source && host.Core.GetTab(editor).HasBeenPresented,
                "An unready Editing source stops polling while retaining its earlier actual presentation receipt. " + State());
            editingFenced = null;
            editor.StopCheckingFileStatus();
            editingReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            nested.Dispose(); nested = null;
            await WaitAsync(editingReady.Task, "The final real source-gate event replays pending Editing admission.");
            var admitted = editor.GetText();
            Check(core.IsInputEnabled && core.TestInputGate.IsEnabled && !editor.TestPollingActive && loads == 1 &&
                admitted.StartsWith(source + "\r", StringComparison.Ordinal) && admitted.Length > source.Length,
                "Source re-admission appends the deferred LOG once and preserves an explicit polling pause. " + State());
            editor.StartCheckingFileStatusPeriodically();
            editor.SetCachedPresentationVisible(false);
            editor.SetCachedPresentationVisible(true);
            Check(editor.TestPollingActive && editor.GetText() == admitted && loads == 1,
                "Later visible Editing admissions retain exact LOG text without a second append or Loaded receipt. " + State());
        }
        finally
        {
            editor.Loaded -= OnLoaded;
            editor.InputReadinessChanged -= OnReadiness;
            editor.TestFileStatusMetadataRead = null;
            nested?.Dispose();
            editor.SetCachedPresentationVisible(true);
            editor.CloseSideBySideDiffViewer();
            await editor.TestStopFileChecksAsync();
            if (host.Core.GetTab(editor) == null) await host.Core.DiscardUnattachedEditorAsync(editor);
        }
        log.AppendLine("PASS: FilePolling.InitialDiff — a real detached prepared diff receives initial Loaded/HasBeenPresented, polls actual external metadata with its source fenced, handles cached visibility and nested close, and later admits LOG once without clearing an explicit pause.");
    }

    private static async Task RecoverSameOwnerAsync(FeatureTestHost host)
    {
        var editor = await OpenAsync(host, "poll-provider-recovery.txt", "original"u8.ToArray());
        await UntilAsync(() => host.Core.GetTab(editor).HasBeenPresented,
            "The real presentation admission completes before the fixture records a polling owner.");
        await editor.TestStopFileChecksAsync();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        editor.TestFileStatusMetadataRead = (file, token) =>
        {
            if (!ReferenceEquals(file, editor.EditingFile)) throw new InvalidOperationException("Only the owned file may enter the metadata fixture.");
            if (Interlocked.Increment(ref calls) == 1)
            {
                failed.TrySetResult();
                return Task.FromException(new IOException("Owned transient metadata-provider failure before GetBasicPropertiesAsync."));
            }
            return Task.CompletedTask; // The actual FileStorage metadata read still runs.
        };
        try
        {
            editor.StartCheckingFileStatusPeriodically();
            var owner = editor.TestFilePollingOwner;
            var completion = editor.TestFilePollingCompletion;
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await FileIO.WriteTextAsync(editor.EditingFile, "external replacement");
            File.SetLastWriteTimeUtc(editor.EditingFile.Path,
                DateTime.FromFileTimeUtc(editor.LastSavedSnapshot.DateModifiedFileTime).AddMinutes(2));
            await UntilAsync(() => editor.FileModificationState == FileModificationState.Modified,
                "The same real poll owner retries a recoverable metadata fault and observes the later external edit without Start or activation.");
            Check(calls >= 2 && ReferenceEquals(owner, editor.TestFilePollingOwner) && !completion.IsCompleted &&
                ReferenceEquals(host.Core.GetSelectedReadyEditor(), editor) && editor.GetText() == "original",
                "Recovery retains the current CTS/generation, active tab and document bytes while the actual next metadata read publishes Modified.");
        }
        finally { editor.TestFileStatusMetadataRead = null; await editor.TestStopFileChecksAsync(); }
    }

    private static async Task CancelHeldOwnerAsync(FeatureTestHost host, bool replace)
    {
        var editor = await OpenAsync(host, "poll-held-owner-" + replace + ".txt", "held baseline"u8.ToArray());
        await UntilAsync(() => host.Core.GetTab(editor).HasBeenPresented,
            "The real presentation admission completes before holding its polling owner.");
        await editor.TestStopFileChecksAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        editor.TestFileStatusMetadataRead = async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        try
        {
            editor.StartCheckingFileStatusPeriodically();
            var oldOwner = editor.TestFilePollingOwner;
            var oldCompletion = editor.TestFilePollingCompletion;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await FileIO.WriteTextAsync(editor.EditingFile, "held external update");
            File.SetLastWriteTimeUtc(editor.EditingFile.Path,
                DateTime.FromFileTimeUtc(editor.LastSavedSnapshot.DateModifiedFileTime).AddMinutes(3));
            if (replace)
            {
                editor.StartCheckingFileStatusPeriodically();
                var nextOwner = editor.TestFilePollingOwner;
                Check(nextOwner != null && !ReferenceEquals(oldOwner, nextOwner), "A real Start replaces the held poll generation.");
                await oldCompletion.WaitAsync(TimeSpan.FromSeconds(15));
                Check(ReferenceEquals(nextOwner, editor.TestFilePollingOwner), "The older canceled completion cannot clear its replacement's CTS.");
                release.TrySetResult();
                await UntilAsync(() => editor.FileModificationState == FileModificationState.Modified,
                    "Only the replacement owner reaches its real metadata observation and publishes the external status.");
                Check(calls >= 2 && ReferenceEquals(nextOwner, editor.TestFilePollingOwner),
                    "Replacement polling remains live after the canceled held owner's cleanup.");
            }
            else
            {
                await editor.TestStopFileChecksAsync().WaitAsync(TimeSpan.FromSeconds(15));
                release.TrySetResult();
                Check(oldCompletion.IsCompletedSuccessfully && editor.TestFilePollingOwner == null && calls == 1 &&
                    editor.FileModificationState == FileModificationState.Untouched,
                    "Stop cancels the held metadata observation terminally, clears only its own CTS, and publishes no stale status or retry.");
            }
        }
        finally { release.TrySetResult(); editor.TestFileStatusMetadataRead = null; await editor.TestStopFileChecksAsync(); }
    }
}
