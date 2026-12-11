// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using Notepads.Markdown;
using Notepads.Presentation.Controls.Markdown;
using Notepads.Presentation.Theming;
using Windows.Foundation;
using Windows.Storage;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Core;
using Windows.UI.Xaml.Controls;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class MarkdownFeatureTests
{
    private static async Task SynchronousNoteRefundRefillAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        for (var index = 0; index < 6; ++index)
            await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync($"refill-fill-{index}.md"), "filler " + index);
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("refill-nested.md"), "nested");
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("refill-parent.md"), "![[refill-nested]]");
        const string waitingText = "waiting admission became ready";
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("refill-waiting.md"), waitingText);
        var roots = string.Join("\r\r", Enumerable.Range(0, 6).Select(index => $"![[refill-fill-{index}]]")) +
            "\r\r![[refill-parent]]";
        var editor = await OpenAsync(host, "refill-root.md", Encoding.UTF8.GetBytes(roots));
        editor.ShowHideContentPreview();
        var extension = editor.TestMarkdownPreview;
        var preview = extension.PreviewView;
        var height = preview.Height;
        try
        {
            // Give real native slots enough layout area to keep all seven root
            // children plus one nested child visible. No admission count or
            // production quota is synthesized or changed.
            preview.Height = 2000;
            extension = await CurrentAsync(editor);
            extension.FollowSource = false;
            await UntilAsync(() => extension.TestNoteAdmissionUsage.Admissions == extension.TestNoteAdmissionLimits.Admissions &&
                extension.TestAllMountedNotesReady && extension.TestNoteChild("refill-nested") != null,
                "Seven real root mounts and one completed nested mount fill the unchanged eight-note admission quota.");
            editor.TestNativeCore.TestFeatureNative.SetSel(0, 0);
            editor.TypeText("![[refill-waiting]]\r\r");
            await CurrentAsync(editor);
            await UntilAsync(() => extension.TestWaitingNote("refill-waiting") && extension.TestAllMountedNotesReady &&
                extension.TestNoteAdmissionUsage.Admissions == 8,
                "A newly inserted first visible root slot is denied while the eight completed children remain mounted.");
            var parent = extension.TestNoteChild("refill-parent");
            var nested = extension.TestNoteChild("refill-nested");
            var usage = extension.TestNoteAdmissionUsage;
            var refundedBytes = extension.TestNoteSourceBytes(nested);
            extension.TestDeferNoteRefresh = true;
            extension.TestFailNoteDispatch = true;
            // Hold host notifications while an actual new child frame removes
            // its nested slot. The next root refill must discover that removal
            // in its descendant pass, after already denying the waiting root.
            var source = parent.GetSourceState();
            var replacement = Encoding.UTF8.GetBytes("nested slot absent");
            Check(replacement.LongLength == extension.TestNoteSourceBytes(parent),
                "The native-only child replacement preserves the already charged parent source byte count.");
            var changed = await parent.SetDocumentWithExtensionsAsync(source.DocumentId, checked(source.Revision + 1),
                replacement, extension.SourceSession.AcceptedExtensions);
            await preview.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(changed.Status == DocumentUpdateStatus.Ready && changed.Published && parent.GetVisibleNoteEmbeds().Count == 0 &&
                extension.TestNoteAdmissionUsage == usage && extension.TestTracksNote(nested),
                "The native nested slot is gone while its completed managed admission remains pending descendant reconciliation.");
            // A child's published receipt can start a new fitted layout in its
            // parent. Keep ordinary host refresh deferred while both actual
            // native reading frames reach their current identities and geometry.
            // An empty embed list alone is also returned for unavailable frames.
            string previousFrames = null;
            try
            {
                await UntilAsync(() =>
                {
                    var childState = parent.GetSourceState();
                    if (!extension.TestNoteRefreshReady(preview) || !extension.TestNoteRefreshReady(parent) ||
                        childState.DocumentId != changed.DocumentId || childState.Revision != changed.Revision ||
                        parent.GetVisibleNoteEmbeds().Count != 0)
                    {
                        previousFrames = null;
                        return false;
                    }
                    var frames = extension.TestNoteRefreshSnapshot(preview) + " | " +
                        extension.TestNoteRefreshSnapshot(parent);
                    var stable = frames == previousFrames;
                    previousFrames = frames;
                    return stable;
                }, "The actual root and edited child reading identities, layouts and geometry settle before the sole refill pass.");
            }
            finally
            {
                log.AppendLine("OBS: Markdown.SynchronousNoteRefund/before-queue root=[" +
                    extension.TestNoteRefreshSnapshot(preview) + "]; parent=[" +
                    extension.TestNoteRefreshSnapshot(parent) + "].");
            }
            extension.TestNoteRefillObserver = entering => log.AppendLine(
                $"OBS: Markdown.SynchronousNoteRefund/{(entering ? "inside-begin" : "inside-end")} root=[" +
                extension.TestNoteRefreshSnapshot(preview) + "]; parent=[" +
                extension.TestNoteRefreshSnapshot(parent) + "].");
            extension.TestFailNoteDispatch = false;
            extension.TestOnlyRefillRefresh = true;
            extension.TestDeferNoteRefresh = false;
            var queued = extension.TestNoteRefillQueues;
            extension.TestQueueNoteRefill();
            void TraceRefill()
            {
                var waiting = extension.TestNoteChild("refill-waiting");
                var actual = extension.TestNoteAdmissionUsage;
                log.AppendLine($"OBS: Markdown.SynchronousNoteRefund queues={queued}->{extension.TestNoteRefillQueues}; usage={usage}->{actual}; " +
                    $"refundedBytes={refundedBytes}; expectedBytes={usage.Bytes - refundedBytes + Encoding.UTF8.GetByteCount(waitingText)}; " +
                    $"waitingBytes={(waiting == null ? -1 : extension.TestNoteSourceBytes(waiting))}; nestedTracked={extension.TestTracksNote(nested)}; " +
                    $"passes=[{string.Join("; ", extension.TestNoteRefillPasses)}].");
            }
            try
            {
                await UntilAsync(() => extension.TestNoteChild("refill-waiting") is { } waiting &&
                    extension.TestNoteSourceReady(waiting),
                    "Synchronous nested retirement during the first refill queues another pass that admits the earlier waiting root.");
            }
            finally { TraceRefill(); }
            Check(extension.TestNoteRefillQueues >= queued + 2 && !extension.TestTracksNote(nested) &&
                extension.TestNoteAdmissionUsage == (8, usage.Bytes - refundedBytes + Encoding.UTF8.GetByteCount(waitingText)),
                "The real slot/byte refund schedules a second refill and transfers exactly that capacity to the waiting root.");
            log.AppendLine("PASS: Markdown.SynchronousNoteRefund — eight actual native note mounts; inserted waiting root; held native child-frame removal; synchronous descendant refund queues the second pump pass and accounts exact slot/byte transfer.");
        }
        finally
        {
            extension.TestNoteRefillObserver = null;
            extension.TestFailNoteDispatch = false;
            extension.TestDeferNoteRefresh = false;
            extension.TestOnlyRefillRefresh = false;
            preview.Height = height;
        }
    }

    private static async Task NativeTerminalNoteAdmissionsAsync(StringBuilder log)
    {
        foreach (var cancelOperation in new[] { false, true })
        {
            using var appearance = AppearanceFeatureTests.PreserveAppearance();
            await using var host = await FeatureTestHost.CreateAsync();
            await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("native-admission-child.md"),
                "# Native child\r\rNative receipt child body.");
            var editor = await OpenAsync(host, "native-admission-parent.md", Encoding.UTF8.GetBytes("# Initial"));
            editor.ShowHideContentPreview();
            var extension = await CurrentAsync(editor);
            var overlay = (Canvas)extension.PreviewView.FindDescendant("ViewportOverlay");
            var entered = new TaskCompletionSource<MarkdownView>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backgroundCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            IAsyncOperation<DocumentUpdateResult> nativeOperation = null;
            extension.TestNoteDocumentSubmission = child =>
            {
                if (entered.Task.IsCompleted) return null;
                // A mounted embed's first receipt waits for its viewport. Zero
                // height keeps the real native AwaitPreview pending until the
                // test terminates it after registering the receipt callback.
                child.Height = 0;
                var dispatcher = child.Dispatcher;
                nativeOperation = child.SetDocumentWithExtensionsAsync(Guid.NewGuid(), 1,
                    Encoding.UTF8.GetBytes("# Held native child"), extension.SourceSession.AcceptedExtensions);
                var completion = new TaskCompletionSource<DocumentUpdateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                nativeOperation.Completed = (operation, _) =>
                {
                    backgroundCompletion.TrySetResult(!dispatcher.HasThreadAccess);
                    try { completion.TrySetResult(operation.GetResults()); }
                    catch (Exception error) { completion.TrySetException(error); }
                };
                entered.TrySetResult(child);
                return completion.Task;
            };
            try
            {
                editor.TestNativeCore.SetText("# Native receipt parent\r\r![[native-admission-child]]");
                await CurrentAsync(editor);
                var child = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var loading = extension.TestNoteWork(child);
                var admitted = extension.TestNoteAdmissionUsage;
                var limits = extension.TestNoteAdmissionLimits;
                Check(!loading.IsCompleted && admitted.Admissions == 1 && admitted.Bytes > 0 &&
                    admitted.Admissions <= limits.Admissions && admitted.Bytes <= limits.Bytes,
                    "A real pending native embed owns exactly one bounded admission and its source bytes.");
                extension.TestFailNoteDispatch = true;
                if (cancelOperation) nativeOperation.Cancel();
                else child.Cancel();
                await loading.WaitAsync(TimeSpan.FromSeconds(10));
                Check(await backgroundCompletion.Task.WaitAsync(TimeSpan.FromSeconds(10)),
                    "The terminal native AwaitPreview receipt actually completes away from the UI thread.");
                Check(!extension.TestTracksNote(child) && !overlay.Children.Contains(child) &&
                    extension.TestNoteAdmissionUsage == (0, 0L) && !extension.TestNoteRefillScheduled &&
                    extension.TestNoteDispatchFailures > 0,
                    "Native non-ready/fault completion detaches the child, refunds all quotas and contains dispatcher teardown.");
                extension.TestFailNoteDispatch = false;
                extension.TestNoteDocumentSubmission = null;
                editor.TestNativeCore.SetText("# Replacement parent\r\r![[native-admission-child]]\r\rNew identity.");
                await CurrentAsync(editor);
                MarkdownView replacement = null;
                await UntilAsync(() =>
                {
                    replacement = overlay.Children.OfType<MarkdownView>().SingleOrDefault();
                    return replacement != null && extension.TestNoteSourceReady(replacement);
                }, "A new parent identity admits a ready child after the native terminal receipt refunded its quotas.");
                ThemeSettingsService.AppAccentColor = Colors.Orange;
                var themeUpdate = extension.TestRefreshPreviewThemeAsync();
                ThemeSettingsService.AppAccentColor = Colors.Purple;
                await themeUpdate;
                Check(new AccessibilitySettings().HighContrast || extension.TestAppliedAccent == Colors.Purple,
                    "A queued Markdown theme update reads the latest service accent when it reaches the UI thread.");
                appearance.Dispose();
                extension.TestFailNoteDispatch = true;
                Check(await extension.TestRetireFaultedNoteAsync(replacement).WaitAsync(TimeSpan.FromSeconds(10)),
                    "A faulted retired dependency is observed and its cancellation source is always disposed.");
                await extension.TestDispatchNoteUnloadedAsync(replacement);
                Check(extension.TestNoteAdmissionUsage == (0, 0L) && !extension.TestNoteRefillScheduled,
                    "Faulted retirement and unloaded dispatch cannot retain a quota or a stuck refill flag.");
                themeUpdate = extension.TestRefreshPreviewThemeAsync();
                var themeGeneration = extension.TestThemeGeneration;
                editor.TestSetMarkdownPreviewOpen(false);
                await themeUpdate;
                await extension.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
                Check(extension.DisposalCompletion.IsCompletedSuccessfully && extension.TestThemeGeneration == themeGeneration,
                    "Observed note cleanup faults do not poison terminal preview disposal.");
            }
            finally
            {
                extension.TestNoteDocumentSubmission = null;
                extension.TestFailNoteDispatch = false;
                nativeOperation?.Cancel();
                appearance.Dispose();
            }
        }
        log.AppendLine("PASS: Markdown.NativeNoteAdmission — real native AwaitPreview background non-ready/cancelled operation receipts refund admission/byte quotas; injected dispatch/dependency cleanup faults settle disposal and release CTS. This complements the separate injected UI-completion reentrancy regression.");
    }

    private static async Task DeferredParentNoteReceiptAsync(StringBuilder log)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        const string parentText = "# Parent\r\r![[receipt-nested]]";
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("receipt-parent.md"), parentText);
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("receipt-nested.md"), "Nested source authority");
        var editor = await OpenAsync(host, "receipt-root.md", Encoding.UTF8.GetBytes("# Initial"));
        editor.ShowHideContentPreview();
        var extension = await CurrentAsync(editor);
        var ready = new TaskCompletionSource<MarkdownView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var availableViewportEvents = 0;
        Task load = null;
        MarkdownView parent = null;
        async Task<DocumentUpdateResult> SubmitAsync(MarkdownView child)
        {
            // Run the real native parser/layout/publication. Hold only delivery
            // of its actual Ready/Published receipt to the mounting coordinator.
            child.ViewportChanged += ObserveViewport;
            var receipt = await child.SetDocumentWithExtensionsAsync(Guid.NewGuid(), 1,
                Encoding.UTF8.GetBytes(parentText), extension.SourceSession.AcceptedExtensions);
            Check(receipt.Status == DocumentUpdateStatus.Ready && receipt.Published,
                "The parent readiness fixture holds a real published native document receipt.");
            ready.TrySetResult(child);
            await release.Task;
            return receipt;
        }
        void ObserveViewport(MarkdownView child, MarkdownViewportAnchor anchor)
        {
            if (anchor.IsAvailable) ++availableViewportEvents;
        }
        extension.TestNoteDocumentSubmission = child =>
        {
            if (load != null || parent != null) return null;
            parent = child;
            return SubmitAsync(child);
        };
        try
        {
            editor.TestNativeCore.SetText("# Root\r\r![[receipt-parent]]");
            await CurrentAsync(editor);
            parent = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            load = extension.TestNoteWork(parent);
            await UntilAsync(() => availableViewportEvents > 0 && parent.GetViewportAnchor().IsAvailable &&
                parent.GetVisibleNoteEmbeds().Count == 1,
                "Real parent viewport publication exposes its nested native slot while its mounting receipt remains held.");
            await parent.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
            Check(!load.IsCompleted && !extension.TestNoteSourceReady(parent) &&
                extension.TestNoteAdmissionUsage.Admissions == 1 && extension.TestNoteChild("receipt-nested") == null,
                "Actual native viewport events cannot admit a nested note before the parent's Ready/Published receipt is accepted.");
            release.TrySetResult();
            await load.WaitAsync(TimeSpan.FromSeconds(15));
            await UntilAsync(() => extension.TestNoteChild("receipt-nested") is { } nested &&
                extension.TestNoteSourceReady(nested),
                "Accepting the real parent receipt admits its nested source through the normal recursive refresh.");
            Check(extension.TestNoteAdmissionUsage.Admissions == 2,
                "Parent readiness admits exactly the actual parent and nested child under unchanged limits.");
        }
        finally
        {
            extension.TestNoteDocumentSubmission = null;
            release.TrySetResult();
            if (parent != null) parent.ViewportChanged -= ObserveViewport;
            if (load != null) await load.WaitAsync(TimeSpan.FromSeconds(15));
        }
        log.AppendLine("PASS: Markdown.ParentSourceReceipt — actual native viewport publication waits for the parent's held Ready/Published receipt before nested admission.");
    }

    private sealed class DraftNoteReceiptGate
    {
        internal DraftNoteReceiptGate(ulong rootRevision, Task<DocumentUpdateResult> nativeReceipt)
        {
            RootRevision = rootRevision;
            Delivery = HoldAsync(nativeReceipt);
        }

        internal ulong RootRevision { get; }
        internal TaskCompletionSource<DocumentUpdateResult> Published { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool FailDelivery;
        internal Task<DocumentUpdateResult> Delivery { get; }

        private async Task<DocumentUpdateResult> HoldAsync(Task<DocumentUpdateResult> nativeReceipt)
        {
            try
            {
                // Always drain the actual ApplyEdits operation and expose its
                // actual receipt before holding only coordinator delivery.
                var receipt = await nativeReceipt;
                Published.TrySetResult(receipt);
                await Release.Task;
                if (FailDelivery) throw new IOException("Owned stale draft receipt delivery failure after actual native completion.");
                return receipt;
            }
            catch (Exception error) { Published.TrySetException(error); throw; }
        }
    }

    private static async Task DraftParentSourceReceiptsAsync(StringBuilder log)
    {
        foreach (var failOlderDelivery in new[] { false, true })
        {
            await using var host = await FeatureTestHost.CreateAsync();
            const string nestedText = "Nested draft receipt authority";
            await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("draft-receipt-nested.md"), nestedText);
            // The editable source section is below the root viewport. Its
            // mounted section is visible at the top, so the new nested slot
            // belongs only to that child, not another visible root admission.
            var document = "# Root\r\r![[#Excerpt]]\r\r" +
                string.Join("\r\r", Enumerable.Range(0, 30).Select(i => "Outside padding paragraph " + i)) +
                "\r\r## Excerpt\r\rParent body.\r\r## Later\r\rOutside tail.";
            var editor = await OpenAsync(host, "draft-receipt-root.md", Encoding.UTF8.GetBytes(document));
            editor.ShowHideContentPreview();
            var extension = await CurrentAsync(editor);
            extension.FollowSource = false;
            var preview = extension.PreviewView;
            preview.Height = 360;
            preview.Width = 420;
            MarkdownView parent = null;
            await UntilAsync(() => (parent = extension.TestNoteChild("#Excerpt")) != null &&
                extension.TestNoteSourceReady(parent) && extension.TestNoteWork(parent).IsCompletedSuccessfully &&
                extension.TestNoteAdmissionUsage.Admissions == 1 && preview.GetVisibleNoteEmbeds().Count == 1,
                "One real same-file section is mounted while its source section remains outside the root viewport.");
            var rootBefore = preview.GetSelection();
            var parentDocument = parent.DisplayedDocumentId;
            var gates = new List<DraftNoteReceiptGate>();
            var availableViewportEvents = 0;
            Task draftWork = Task.CompletedTask;
            void ObserveViewport(MarkdownView child, MarkdownViewportAnchor anchor)
            {
                if (anchor.IsAvailable) ++availableViewportEvents;
            }
            parent.ViewportChanged += ObserveViewport;
            extension.TestDraftNoteSubmission = (child, rootRevision, actualReceipt) =>
            {
                if (!ReferenceEquals(child, parent)) return null;
                var gate = new DraftNoteReceiptGate(rootRevision, actualReceipt);
                gates.Add(gate);
                return gate.Delivery;
            };
            void InsertBeforeBody(string text)
            {
                var source = editor.GetText();
                var index = source.IndexOf("Parent body.", StringComparison.Ordinal);
                Check(index >= 0, "The draft fixture edits the actual owned source section.");
                var position = Encoding.UTF8.GetByteCount(source.AsSpan(0, index));
                editor.TestNativeCore.TestFeatureNative.SetSel(position, position);
                editor.TypeText(text);
            }
            try
            {
                InsertBeforeBody("first accepted edit\r\r");
                await CurrentAsync(editor);
                await UntilAsync(() => gates.Count == 1, "The first actual accepted root edit reaches the retained child ApplyEdits boundary.");
                var firstReceipt = await gates[0].Published.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Check(firstReceipt.Status == DocumentUpdateStatus.Ready && firstReceipt.Published &&
                    !extension.TestNoteSourceReady(parent) && extension.TestTracksNote(parent),
                    "The first real child publication remains unready to the coordinator while its exact receipt is held.");

                InsertBeforeBody("![[draft-receipt-nested]]\r\r");
                await CurrentAsync(editor);
                await UntilAsync(() => gates.Count == 2, "A second accepted edit is forwarded while the first receipt remains held.");
                draftWork = extension.TestNoteDraftWork(parent);
                var latestReceipt = await gates[1].Published.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await UntilAsync(() => extension.SourceSession.IsCurrent && extension.TestNoteIsCurrent(parent) &&
                    parent.DisplayedDocumentId == parentDocument && parent.DisplayedRevision == latestReceipt.Revision &&
                    parent.GetVisibleNoteEmbeds().Any(slot => slot.Target == "draft-receipt-nested") &&
                    availableViewportEvents > 0 && preview.GetVisibleNoteEmbeds().Count == 1,
                    "The current root adopts the same child and its actual latest native frame exposes the new nested slot before receipt delivery.");
                var rootAfter = preview.GetSelection();
                var ownedBytes = extension.SourceSession.AcceptedStamp.Length;
                Check(latestReceipt.Status == DocumentUpdateStatus.Ready && latestReceipt.Published &&
                    gates[1].RootRevision > gates[0].RootRevision && rootAfter.Revision > rootBefore.Revision &&
                    extension.TestNoteDraftRevision(parent) == extension.SourceSession.AcceptedRevision &&
                    !extension.TestNoteSourceReady(parent) && !draftWork.IsCompleted &&
                    extension.TestNoteAdmissionUsage == (1, ownedBytes) &&
                    extension.TestNoteChild("draft-receipt-nested") == null,
                    "Exact latest readiness is revoked across root adoption; native viewport publication cannot charge or mount a nested note early.");

                if (!failOlderDelivery)
                {
                    gates[0].Release.TrySetResult();
                    await gates[0].Delivery.WaitAsync(TimeSpan.FromSeconds(15));
                    await preview.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                    Check(!extension.TestNoteSourceReady(parent) && extension.TestNoteIsCurrent(parent) &&
                        extension.TestNoteAdmissionUsage == (1, ownedBytes) && extension.TestNoteChild("draft-receipt-nested") == null,
                        "An older actual Ready/Published receipt cannot restore a newer pending revision's descendant authority.");
                }
                gates[1].Release.TrySetResult();
                await UntilAsync(() => extension.TestNoteSourceReady(parent) &&
                    extension.TestNoteChild("draft-receipt-nested") is { } nested && extension.TestNoteSourceReady(nested),
                    "Only acceptance of the exact latest real ApplyEdits receipt permits normal nested admission.");
                var readyUsage = extension.TestNoteAdmissionUsage;
                Check(readyUsage == (2, ownedBytes + Encoding.UTF8.GetByteCount(nestedText)),
                    "The latest parent receipt adds exactly one real nested source under the unchanged admission and byte limits.");
                if (failOlderDelivery)
                {
                    // The older actual operation already returned Ready/Published.
                    // Inject only a stale delivery failure after the newer receipt
                    // has been accepted, to exercise its terminal ownership guard.
                    gates[0].FailDelivery = true;
                    gates[0].Release.TrySetResult();
                }
                var receiptDeadline = DateTime.UtcNow.AddSeconds(15);
                await draftWork.WaitAsync(TimeSpan.FromSeconds(15));
                Check(extension.TestTracksNote(parent) && extension.TestNoteSourceReady(parent) &&
                    parent.DisplayedDocumentId == parentDocument && parent.DisplayedRevision == latestReceipt.Revision &&
                    extension.TestNoteAdmissionUsage == readyUsage,
                    "Receipt completion immediately preserves the original tracked parent, exact ready publication and admitted branch quota.");
                // A published child can asynchronously fit its height in an
                // ancestor after its source receipt completes. Wait only for
                // that exact root frame, within the same owned-receipt budget.
                await UntilAsync(() =>
                {
                    var session = extension.SourceSession;
                    if (!session.IsCurrent || session.Status != MarkdownSessionStatus.Ready ||
                        session.DocumentId != rootAfter.DocumentId || session.AcceptedRevision != rootAfter.Revision) return false;
                    var accepted = preview.GetSourceState();
                    return accepted.StateKnown && accepted.HasSource && (!accepted.NeedsResync || preview.HasCachedDocument) &&
                        accepted.DocumentId == rootAfter.DocumentId && accepted.Revision == rootAfter.Revision &&
                        preview.DisplayedDocumentId == rootAfter.DocumentId && preview.DisplayedRevision == rootAfter.Revision &&
                        HasReadingIdentity(preview, rootAfter.DocumentId, rootAfter.Revision);
                }, "The exact accepted root reading frame returns after descendant fitting without extending the receipt budget.",
                    Math.Max(0, (int)Math.Ceiling((receiptDeadline - DateTime.UtcNow).TotalMilliseconds)));
                // Preserve the original short-circuit order and read each input
                // once. Null identifies a conjunct the predicate did not reach.
                bool? tracksParent = null, currentParent = null, readyParent = null;
                bool? sameDocument = null, sameRevision = null, sameUsage = null;
                Guid? displayedDocument = null;
                ulong? displayedRevision = null;
                (int Admissions, long Bytes) finalUsage = default;
                var preserved = (tracksParent = extension.TestTracksNote(parent)) == true &&
                    (currentParent = extension.TestNoteIsCurrent(parent)) == true &&
                    (readyParent = extension.TestNoteSourceReady(parent)) == true &&
                    (sameDocument = (displayedDocument = parent.DisplayedDocumentId) == parentDocument) == true &&
                    (sameRevision = (displayedRevision = parent.DisplayedRevision) == latestReceipt.Revision) == true &&
                    (sameUsage = (finalUsage = extension.TestNoteAdmissionUsage) == readyUsage) == true;
                if (!preserved)
                {
                    try
                    {
                        static string Observed(bool? value) => value?.ToString() ?? "not-evaluated";
                        log.AppendLine($"OBS: Markdown.DraftParentSourceReceipt/final-failure; failOlderDelivery={failOlderDelivery}; " +
                            $"conjuncts(tracks,current,ready,document,revision,usage)={Observed(tracksParent)},{Observed(currentParent)},{Observed(readyParent)},{Observed(sameDocument)},{Observed(sameRevision)},{Observed(sameUsage)}; " +
                            $"document={displayedDocument}/expected{parentDocument}; revision={displayedRevision}/expected{latestReceipt.Revision}; " +
                            $"usage={(sameUsage.HasValue ? finalUsage.ToString() : "not-evaluated")}/expected{readyUsage}; " +
                            $"rootRevisions={gates[0].RootRevision},{gates[1].RootRevision}; " +
                            $"nativeReceipts={firstReceipt.Status}/{firstReceipt.Published}:{firstReceipt.DocumentId}/{firstReceipt.Revision}," +
                            $"{latestReceipt.Status}/{latestReceipt.Published}:{latestReceipt.DocumentId}/{latestReceipt.Revision}; " +
                            $"deliveries={gates[0].Delivery.Status},{gates[1].Delivery.Status}; draftWork={draftWork.Status}; " +
                            $"availableViewportEvents={availableViewportEvents}; root=[{extension.TestNoteRefreshSnapshot(preview)}]; " +
                            $"parent=[{extension.TestNoteRefreshSnapshot(parent)}].");
                    }
                    catch (Exception error)
                    {
                        // Failure observations cannot replace the original Check.
                        try { log.AppendLine("OBS: Markdown.DraftParentSourceReceipt diagnostic failed: " + error.GetType().Name); }
                        catch { }
                    }
                }
                Check(preserved,
                    "A stale success/failure cannot retire, remount or revoke the exact newer child publication and its admitted branch.");
            }
            finally
            {
                extension.TestDraftNoteSubmission = null;
                parent.ViewportChanged -= ObserveViewport;
                foreach (var gate in gates) gate.Release.TrySetResult();
                if (extension.TestTracksNote(parent)) draftWork = extension.TestNoteDraftWork(parent);
                await draftWork.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
        log.AppendLine("PASS: Markdown.DraftParentSourceReceipt — retained/adopted same-file sections forward overlapping real ApplyEdits; only the exact latest receipt admits a visible nested slot, and stale success/failure preserves the newer branch.");
    }

    private static async Task FailedNoteAdmissionsAsync(StringBuilder log)
    {
        await DeferredParentNoteReceiptAsync(log);
        await DraftParentSourceReceiptsAsync(log);
        await using var host = await FeatureTestHost.CreateAsync();
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("admission-child.md"),
            "# Child\r\rAdmitted child body.");
        foreach (var throws in new[] { false, true })
        {
            var editor = await OpenAsync(host, $"admission-parent-{throws}.md", Encoding.UTF8.GetBytes("# Initial"));
            editor.ShowHideContentPreview();
            var extension = await CurrentAsync(editor);
            var preview = extension.PreviewView;
            var overlay = (Canvas)preview.FindDescendant("ViewportOverlay");
            var entered = new TaskCompletionSource<MarkdownView>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Inject UI-thread completion inside a real bulk replacement. This
            // deliberately tests reentrant admission, not the native renderer's
            // usual background-thread receipt completion schedule.
            var release = new TaskCompletionSource<DocumentUpdateResult>();
            extension.TestNoteDocumentSubmission = child =>
            {
                if (entered.Task.IsCompleted) return null;
                entered.TrySetResult(child);
                return release.Task;
            };
            Task loading = Task.CompletedTask;
            var native = editor.TestNativeCore.TestFeatureNative;
            WinUIEditor.ModifiedHandler failDuringReset = null;
            var invalid = new MarkdownView();
            try
            {
                var rejected = await invalid.SetDocumentWithExtensionsAsync(Guid.NewGuid(), 0, [],
                    extension.SourceSession.AcceptedExtensions);
                Check(rejected.Status == DocumentUpdateStatus.InvalidInput && !rejected.Published,
                    "The non-ready admission fixture uses a real terminal native receipt.");
                editor.TestNativeCore.SetText("# Before\r\r![[admission-child]]");
                await CurrentAsync(editor);
                var child = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await UntilAsync(() => child.IsLoaded && overlay.Children.Contains(child),
                    "The note child is mounted before its held source admission finishes.");
                loading = extension.TestNoteWork(child);
                Check(!loading.IsCompleted && !extension.TestNoteSourceReady(child),
                    "Mounted XAML and a running task do not certify a child source.");
                var oldRevision = extension.SourceSession.AcceptedRevision;
                var failedWhileStale = false;
                var completedInsideReset = false;
                failDuringReset = (_, _) =>
                {
                    if (release.Task.IsCompleted) return;
                    failedWhileStale = !extension.SourceSession.IsCurrent;
                    if (throws) release.TrySetException(new InvalidOperationException("Held note admission failed during parent replacement."));
                    else release.TrySetResult(rejected);
                    completedInsideReset = loading.IsCompleted;
                };
                native.Modified += failDuringReset;
                editor.TestNativeCore.SetText("# After\r\r![[admission-child]]\r\rNew parent identity.");
                native.Modified -= failDuringReset;
                failDuringReset = null;
                Check(failedWhileStale && completedInsideReset,
                    "Injected admission completion runs inside a real parent replacement, before reset retirement.");
                await loading.WaitAsync(TimeSpan.FromSeconds(10));
                Check(!extension.TestTracksNote(child),
                    "A failed admission detaches its blank child even before the newer parent frame publishes.");
                await CurrentAsync(editor);
                MarkdownView replacement = null;
                await UntilAsync(() =>
                {
                    replacement = overlay.Children.OfType<MarkdownView>().SingleOrDefault();
                    return replacement != null && !ReferenceEquals(replacement, child) &&
                        extension.TestNoteSourceReady(replacement) &&
                        replacement.DisplayedText.Contains("Admitted child body.", StringComparison.Ordinal);
                }, "The new parent reloads a ready child instead of adopting a successfully completed blank load.");
                Check(extension.SourceSession.AcceptedRevision > oldRevision && !overlay.Children.Contains(child),
                    "A real parent identity transition cannot retain the failed child.");
            }
            finally
            {
                if (failDuringReset != null) native.Modified -= failDuringReset;
                extension.TestNoteDocumentSubmission = null;
                release.TrySetException(new OperationCanceledException("Note admission fixture cleanup."));
                await loading.WaitAsync(TimeSpan.FromSeconds(10));
                invalid.Cancel();
            }
        }
        log.AppendLine("PASS: Markdown.NoteAdmission — injected non-ready/fault completions during real parent replacement detach and reload without blank adoption.");
    }
}
