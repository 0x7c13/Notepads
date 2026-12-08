// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Notepads.Markdown;

namespace Notepads.Presentation.Controls.Markdown;

public sealed partial class MarkdownExtensionView
{
    internal Func<MarkdownView, Task<DocumentUpdateResult>> TestNoteDocumentSubmission;
    internal Func<MarkdownView, ulong, Task<DocumentUpdateResult>, Task<DocumentUpdateResult>> TestDraftNoteSubmission;
    partial void ObserveDraftNoteSubmission(MarkdownView child, ulong revision, ref Task<DocumentUpdateResult> operation)
    {
        var observed = TestDraftNoteSubmission?.Invoke(child, revision, operation);
        if (observed != null) operation = observed;
    }
    internal Task TestNoteDraftWork(MarkdownView child) => _noteHosts[child].DraftWork;
    internal bool TestNoteIsCurrent(MarkdownView child) => _noteHosts.TryGetValue(child, out var note) && IsCurrentNote(note);
    internal ulong? TestNoteDraftRevision(MarkdownView child) => _noteHosts[child].DraftRevision;
    internal bool TestFailNoteDispatch;
    internal int TestNoteDispatchFailures;
    internal bool TestDeferNoteRefresh;
    internal int TestNoteRefillQueues;
    internal bool TestOnlyRefillRefresh;
    private bool _testInsideNoteRefill;
    internal List<string> TestNoteRefillPasses { get; } = new();
    internal Action<bool> TestNoteRefillObserver;

    // These report existing production gates; neither helper changes admission,
    // source state, native layout, budgets or the scheduled refill flag.
    private string TestNoteRefreshGate(MarkdownView owner)
    {
        if (!_active || _disposed || _view.Visibility != Windows.UI.Xaml.Visibility.Visible)
            return "root-inactive";
        if (!_session.IsCurrent) return "root-source-not-current";
        MountedNote parent = null;
        if (!ReferenceEquals(owner, _view) && !_noteHosts.TryGetValue(owner, out parent))
            return "owner-untracked";
        if (parent?.Depth >= MaximumNoteDepth) return "maximum-depth";
        if (!IsReadyNoteBranch(parent)) return "parent-source-not-ready";
        if (!IsNoteBranchVisible(parent)) return "branch-offscreen";
        if (!owner.GetSelection().IsAvailable) return "owner-reading-unavailable";
        if (parent != null && (!parent.SourceReady || parent.Child == null || !IsCurrentNote(parent)))
            return "parent-binding-not-current";
        return "eligible";
    }

    internal bool TestNoteRefreshReady(MarkdownView owner)
    {
        if (TestNoteRefreshGate(owner) != "eligible") return false;
        var source = owner.GetSourceState();
        var selection = owner.GetSelection();
        var anchor = owner.GetViewportAnchor();
        return source.StateKnown && source.HasSource && !source.NeedsResync &&
            selection.IsAvailable && selection.DocumentId == source.DocumentId && selection.Revision == source.Revision &&
            owner.DisplayedDocumentId == source.DocumentId && owner.DisplayedRevision == source.Revision &&
            anchor.IsAvailable && anchor.DocumentId == selection.DocumentId && anchor.Revision == selection.Revision &&
            anchor.TextGeneration == selection.TextGeneration && owner.ActualWidth > 0 && owner.ActualHeight > 0;
    }

    internal string TestNoteRefreshSnapshot(MarkdownView owner)
    {
        try
        {
            var source = owner.GetSourceState();
            var selection = owner.GetSelection();
            var anchor = owner.GetViewportAnchor();
            _noteHosts.TryGetValue(owner, out var parent);
            return $"gate={TestNoteRefreshGate(owner)}, session={_session.Status}/{_session.IsCurrent}, " +
                $"source={source.StateKnown}/{source.HasSource}/{source.NeedsResync}:{source.DocumentId}/{source.Revision}, " +
                $"selection={selection.IsAvailable}:{selection.DocumentId}/{selection.Revision}/{selection.TextGeneration}, " +
                $"displayed={owner.DisplayedDocumentId}/{owner.DisplayedRevision}, " +
                $"anchor={anchor.IsAvailable}:{anchor.DocumentId}/{anchor.Revision}/{anchor.TextGeneration}/layout{anchor.LayoutGeneration}, " +
                $"geometry={owner.ActualWidth:R}x{owner.ActualHeight:R}, loaded={owner.IsLoaded}, visible={owner.Visibility}, " +
                (parent == null ? "root" : $"binding={parent.Document}/{parent.Revision}/{parent.TextGeneration}, " +
                    $"depth={parent.Depth}, offscreen={parent.OffscreenSince}, retired={parent.Retired}, " +
                    $"ready={parent.SourceReady}, work={parent.Work.Status}, current={IsCurrentNote(parent)}");
        }
        catch (Exception error) { return "snapshot-error=" + error.GetType().Name + ":" + error.Message; }
    }

    partial void BeforeNoteEmbedsRefresh(ref bool defer) => defer = TestDeferNoteRefresh || TestOnlyRefillRefresh && !_testInsideNoteRefill;
    partial void OnNoteRefillRefresh(bool entering)
    {
        _testInsideNoteRefill = entering;
        TestNoteRefillPasses.Add($"{(entering ? "begin" : "end")}: queues={TestNoteRefillQueues}, usage={_noteAdmissions}/{_retainedNoteBytes}, scheduled={_noteRefillScheduled}");
        TestNoteRefillObserver?.Invoke(entering);
    }
    partial void OnNoteRefillQueued() => ++TestNoteRefillQueues;
    internal void TestQueueNoteRefill() => QueueNoteRefill();
    internal bool TestAllMountedNotesReady => _noteHosts.Count != 0 &&
        _noteHosts.Values.All(note => note.SourceReady && note.Work.IsCompletedSuccessfully);
    internal MarkdownView TestNoteChild(string target) => _noteHosts.Values
        .SingleOrDefault(note => note.Slot.Target == target)?.Child;
    internal long TestNoteSourceBytes(MarkdownView child) => _noteHosts[child].SourceBytes;
    internal bool TestWaitingNote(string target) => _notes.Values.Any(note =>
        note.Slot.Target == target && !note.Admitted && !note.Attempted && note.Child == null);

    partial void BeforeNoteCleanupDispatch()
    {
        if (!TestFailNoteDispatch) return;
        ++TestNoteDispatchFailures;
        throw new InvalidOperationException("Injected note cleanup dispatcher teardown.");
    }

    partial void BeforeNoteDocumentSubmission(MarkdownView child, ref Task<DocumentUpdateResult> submission) =>
        submission = TestNoteDocumentSubmission?.Invoke(child);

    internal bool TestIsActive => _active;
    internal Task TestRefreshPreviewThemeAsync() => DispatchThemeAsync();
    internal ulong TestThemeGeneration => _themeGeneration;
    internal Windows.UI.Color? TestAppliedAccent => _appliedStandardTheme?.Accent;
    internal void TestDeliverStaleUnloaded() => ViewUnloaded(this, new Windows.UI.Xaml.RoutedEventArgs());
    internal bool TestNoteSourceReady(MarkdownView child) =>
        _noteHosts.TryGetValue(child, out var note) && note.SourceReady;
    internal bool TestTracksNote(MarkdownView child) => _noteHosts.ContainsKey(child);
    internal Task TestNoteWork(MarkdownView child) => _noteHosts[child].Work;
    internal (int Admissions, long Bytes) TestNoteAdmissionUsage => (_noteAdmissions, _retainedNoteBytes);
    internal (int Admissions, long Bytes) TestNoteAdmissionLimits => (MaximumMountedNotes, MaximumRetainedNoteBytes);
    internal bool TestNoteRefillScheduled => _noteRefillScheduled;
    internal async Task<bool> TestRetireFaultedNoteAsync(MarkdownView child)
    {
        var note = _noteHosts[child];
        note.DraftWork = Task.FromException(new InvalidOperationException("Injected retired dependency fault."));
        RetireNoteEmbed(note);
        await _retirement;
        try { _ = note.Lifetime.Token; return false; }
        catch (ObjectDisposedException) { return true; }
    }
    internal Task TestDispatchNoteUnloadedAsync(MarkdownView child) => DispatchNoteCleanupAsync(() =>
    {
        if (_noteHosts.TryGetValue(child, out var note)) RetireNoteEmbed(note);
    });
    internal bool TestHasCurrentNoteLinkRequest(MarkdownView child) =>
        _noteHosts.TryGetValue(child, out var note) && note.LinkRequest is ulong request &&
        IsCurrentNoteLink(note, request);

    internal bool TestRootNoteLoadsCompleted => _notes.Count == _view.GetVisibleNoteEmbeds().Count &&
        _notes.Values.All(note => note.Work.IsCompleted);

    internal string TestRootNoteLoadSummary => string.Join(", ", _notes.Values.Select(note =>
        $"{note.Slot.Target}: work={note.Work.Status}, child={note.Child != null}, ready={note.SourceReady}, attempted={note.Attempted}, " +
        $"admitted={note.Admitted}, rejectedLayout={note.RejectedMountLayout}"));
}
