// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Markdown;
using Notepads.Presentation.Controls.Markdown;
using Windows.Storage;
using Windows.UI.Core;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class MarkdownFeatureTests
{
    private static async Task NoteExtensionPreferencesAsync(StringBuilder log)
    {
        var originalStyle = ApplicationPreferences.MarkdownFrontMatterView;
        await using var host = await FeatureTestHost.CreateAsync();
        static string Document(string metadata, string body) => $"---\rtitle: {metadata}\r---\r\r{body}";
        var parentSource = Document("Parent metadata", "Parent body.\r\r![[extensions-nested]]");
        var siblingSource = Document("Sibling metadata", "Sibling body.");
        var nestedSource = Document("Nested metadata", "Nested body.");
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("extensions-parent.md"), parentSource);
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("extensions-sibling.md"), siblingSource);
        await FileIO.WriteTextAsync(await host.Folder.CreateFileAsync("extensions-nested.md"), nestedSource);
        var source = Document("Root metadata", "Root body.\r\r![[extensions-parent]]\r\r![[extensions-sibling]]\r\r" +
            string.Join("\r\r", Enumerable.Range(0, 100).Select(index => "Scrollable note preference tail " + index)));
        try
        {
            ApplicationPreferences.MarkdownFrontMatterView = MarkdownFrontMatterStyle.Table;
            var editor = await OpenAsync(host, "extensions-root.md", Encoding.UTF8.GetBytes(source));
            editor.ShowHideContentPreview();
            var extension = editor.TestMarkdownPreview;
            var preview = extension.PreviewView;
            preview.Height = 2000;
            await CurrentAsync(editor);
            extension.FollowSource = false;
            var expectedUsage = (3, (long)Encoding.UTF8.GetByteCount(parentSource + siblingSource + nestedSource));
            MarkdownView[] Children() => [extension.TestNoteChild("extensions-parent"),
                extension.TestNoteChild("extensions-sibling"), extension.TestNoteChild("extensions-nested")];
            static bool Matches(MarkdownView view, string metadata, string body, MarkdownFrontMatterStyle style)
            {
                if (view == null) return false;
                var state = view.GetSourceState();
                if (!state.StateKnown || !state.HasSource || state.NeedsResync ||
                    !HasReadingIdentity(view, state.DocumentId, state.Revision)) return false;
                var text = view.DisplayedText;
                return text.Contains(body, StringComparison.Ordinal) && (style switch
                {
                    MarkdownFrontMatterStyle.Table => text.Contains(metadata, StringComparison.Ordinal) &&
                        !text.Contains("title: " + metadata, StringComparison.Ordinal),
                    MarkdownFrontMatterStyle.CodeBlock => text.Contains("title: " + metadata, StringComparison.Ordinal),
                    _ => !text.Contains(metadata, StringComparison.Ordinal)
                });
            }
            async Task VerifyAsync(MarkdownFrontMatterStyle style)
            {
                await CurrentAsync(editor);
                await UntilAsync(() => extension.TestAllMountedNotesReady &&
                    extension.TestNoteAdmissionUsage == expectedUsage &&
                    Matches(preview, "Root metadata", "Root body.", style) &&
                    Matches(extension.TestNoteChild("extensions-parent"), "Parent metadata", "Parent body.", style) &&
                    Matches(extension.TestNoteChild("extensions-sibling"), "Sibling metadata", "Sibling body.", style) &&
                    Matches(extension.TestNoteChild("extensions-nested"), "Nested metadata", "Nested body.", style),
                    "The actual root, both external siblings and their nested note render the selected metadata mode: " + style);
                Check(extension.SourceSession.AcceptedExtensions == extension.SourceSession.Extensions && editor.GetText() == source,
                    "Note preference reparsing keeps the root's accepted configuration and exact editor source: " + style);
            }

            await VerifyAsync(MarkdownFrontMatterStyle.Table);
            var retained = Children();
            var native = editor.TestNativeCore.TestFeatureNative;
            native.SetEmptySelection(native.Length);
            editor.TypeText("\r\rRoot-only edit preserves external notes.");
            source += "\r\rRoot-only edit preserves external notes.";
            await VerifyAsync(MarkdownFrontMatterStyle.Table);
            Check(Children().Zip(retained).All(pair => ReferenceEquals(pair.First, pair.Second)),
                "An ordinary root edit adopts the same completed external branches before any preference changes.");

            foreach (var style in new[] { MarkdownFrontMatterStyle.CodeBlock, MarkdownFrontMatterStyle.Hide, MarkdownFrontMatterStyle.Table })
            {
                var previous = Children();
                ApplicationPreferences.MarkdownFrontMatterView = style;
                Check(extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(style) &&
                    !extension.SourceSession.IsCurrent &&
                    extension.SourceSession.AcceptedExtensions != extension.SourceSession.Extensions,
                    "Owning UI-thread YAML preference change synchronously updates session extensions and invalidates IsCurrent: " + style);
                await VerifyAsync(style);
                Check(previous.All(child => !extension.TestTracksNote(child) && !CoreValidationProbe.HasNoteEmbedParentPin(child)),
                    "A new parse configuration retires every previously adopted child and descendant through the normal lifetime: " + style);
            }
            var unchanged = Children();
            var submissions = extension.SourceSession.FullSubmissions;
            ApplicationPreferences.MarkdownFrontMatterView = MarkdownFrontMatterStyle.Table;
            Check(extension.SourceSession.FullSubmissions == submissions &&
                Children().Zip(unchanged).All(pair => ReferenceEquals(pair.First, pair.Second)),
                "Assigning the existing preference retains the same completed notes and root submission count.");

            Check(preview.TrySetVerticalScrollProgress(1), "The real root viewport scrolls past the mounted branch.");
            await UntilAsync(() => preview.GetViewportAnchor().IsAvailable && preview.GetVisibleNoteEmbeds().Count == 0 &&
                unchanged.All(extension.TestTracksNote), "The offscreen branches remain memoized with their source admissions.");
            Check(preview.TrySetVerticalScrollProgress(0), "The real root viewport returns to its memoized notes.");
            await VerifyAsync(MarkdownFrontMatterStyle.Table);
            Check(Children().Zip(unchanged).All(pair => ReferenceEquals(pair.First, pair.Second)),
                "Returning to the same parse configuration reuses the memoized siblings and descendant.");
            ApplicationPreferences.MarkdownFrontMatterView = MarkdownFrontMatterStyle.Hide;
            await VerifyAsync(MarkdownFrontMatterStyle.Hide);
            Check(unchanged.All(child => !extension.TestTracksNote(child)),
                "A preference change also invalidates branches which were reused from the viewport cache.");

            var cached = Children();
            Check(preview.TrySetVerticalScrollProgress(1), "The changed branches can be cached offscreen again.");
            await UntilAsync(() => preview.GetViewportAnchor().IsAvailable && preview.GetVisibleNoteEmbeds().Count == 0 &&
                cached.All(extension.TestTracksNote), "The hidden metadata branches are retained before another preference change.");
            ApplicationPreferences.MarkdownFrontMatterView = MarkdownFrontMatterStyle.CodeBlock;
            Check(extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.CodeBlock) &&
                !extension.SourceSession.IsCurrent,
                "Same-thread preference change while notes are cached offscreen immediately invalidates current session extensions.");
            await CurrentAsync(editor);
            await UntilAsync(() => cached.All(child => !extension.TestTracksNote(child)),
                "An offscreen memoized branch cannot survive a different accepted parse configuration.");
            Check(preview.TrySetVerticalScrollProgress(0), "The root returns after changing an offscreen note preference.");
            await VerifyAsync(MarkdownFrontMatterStyle.CodeBlock);

            // Off-thread / separate-window preference changes must queue onto the owning UI
            // dispatcher rather than mutating _session cross-thread, while synchronous lifecycle
            // transitions (UpdateActive, cached visibility show, TrySuspendForExplicitReopen)
            // must refresh current style before evaluating cached resumption or mounting notes.
            static void SetStyleFromOtherThread(MarkdownFrontMatterStyle style)
            {
                var offThread = Task.Run(() => ApplicationPreferences.MarkdownFrontMatterView = style);
                Check(offThread.Wait(TimeSpan.FromSeconds(10)),
                    "Off-thread/separate-window preference publication completes without blocking on the owning UI thread: " + style);
            }

            // 1. Inactive/suspended cached preview reviving via UpdateActive() before queued off-thread callback runs.
            {
                var beforeFull = extension.SourceSession.FullSubmissions;
                var beforeNotes = Children();
                extension.SetCachedPresentationVisible(false);
                extension.TestDeliverStaleUnloaded();
                preview.SuspendCachedDocument();
                Check(!extension.TestIsActive && preview.HasCachedDocument,
                    "Suspended cached preview is inactive with a retained native cache before off-thread preference change.");
                SetStyleFromOtherThread(MarkdownFrontMatterStyle.Hide);
                Check(extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.CodeBlock),
                    "Off-thread preference change queues onto the owning dispatcher without mutating _session cross-thread.");
                extension.SetCachedPresentationVisible(true);
                Check(extension.TestIsActive &&
                    extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Hide) &&
                    extension.SourceSession.Status == MarkdownSessionStatus.Updating &&
                    !extension.SourceSession.IsCurrent,
                    "UpdateActive() applies latest MarkdownFrontMatterView before _session.Start() instead of resuming a stale cached mode.");
                await VerifyAsync(MarkdownFrontMatterStyle.Hide);
                Check(extension.SourceSession.FullSubmissions > beforeFull &&
                    beforeNotes.All(child => !extension.TestTracksNote(child) && !CoreValidationProbe.HasNoteEmbedParentPin(child)),
                    "Reviving after an off-thread preference change submits full source, retires stale notes, and preserves exact slot/byte quotas.");
            }

            // 2. Active retained cached-hidden preview becoming visible before queued off-thread callback runs.
            {
                var beforeNotes = Children();
                extension.SetCachedPresentationVisible(false);
                Check(extension.TestIsActive && !preview.IsCachedPresentationSuspended,
                    "Retained cached-hidden preview remains active before off-thread preference change.");
                SetStyleFromOtherThread(MarkdownFrontMatterStyle.Table);
                Check(extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Hide),
                    "Off-thread preference change queues while cached-hidden preview awaits visibility return.");
                extension.SetCachedPresentationVisible(true);
                Check(extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Table) &&
                    extension.SourceSession.Status == MarkdownSessionStatus.Updating &&
                    !extension.SourceSession.IsCurrent,
                    "Showing a retained cached preview refreshes current style before waking or mounting note embeds.");
                await VerifyAsync(MarkdownFrontMatterStyle.Table);
                Check(beforeNotes.All(child => !extension.TestTracksNote(child) && !CoreValidationProbe.HasNoteEmbedParentPin(child)),
                    "Cached-show style refresh retires prior branches and converges to exact Table note quotas.");
            }

            // 3. TrySuspendForExplicitReopen() rejects suspending a stale document before queued off-thread callback runs,
            //    and pure off-thread queued delivery updates an active visible preview cleanly.
            {
                SetStyleFromOtherThread(MarkdownFrontMatterStyle.CodeBlock);
                Check(extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Table),
                    "Off-thread change on active preview queues before TrySuspendForExplicitReopen.");
                Check(!extension.TrySuspendForExplicitReopen() && extension.TestIsActive &&
                    extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.CodeBlock) &&
                    !extension.SourceSession.IsCurrent,
                    "TrySuspendForExplicitReopen refreshes current style and refuses to cache a stale mode.");
                await VerifyAsync(MarkdownFrontMatterStyle.CodeBlock);

                var beforeQueuedNotes = Children();
                SetStyleFromOtherThread(MarkdownFrontMatterStyle.Hide);
                Check(extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.CodeBlock),
                    "Pure off-thread change queues onto owning UI dispatcher without cross-thread mutation.");
                await UntilAsync(() => extension.SourceSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Hide),
                    "Queued off-thread FrontMatterStyleChanged callback delivers on the owning UI thread.");
                await VerifyAsync(MarkdownFrontMatterStyle.Hide);
                Check(beforeQueuedNotes.All(child => !extension.TestTracksNote(child) && !CoreValidationProbe.HasNoteEmbedParentPin(child)),
                    "Delivered off-thread preference change retires prior branches and preserves exact note quotas.");
            }

            // 4. Disposed preview safely ignores pre-disposal queued and post-disposal off-thread / on-thread preference changes.
            {
                var retiredSession = extension.SourceSession;
                var retiredNotes = Children();
                var retiredFull = retiredSession.FullSubmissions;
                // Suspend into reopen cache first (matching MarkdownLifecycleTests.cs:146-155) so terminal
                // TestSetMarkdownPreviewOpen(false) evicts with discardDocument:true (clearing GetSourceState().HasSource)
                // and disposes the preview; queue an off-thread change right before eviction while still undisposed.
                editor.ShowHideContentPreview();
                await extension.SuspensionCompletion.WaitAsync(TimeSpan.FromSeconds(20));
                Check(editor.TestHasMarkdownReopenEntry && !editor.TestMarkdownPanelOpen &&
                    !extension.IsExtensionEnabled && !extension.TestIsActive && !retiredSession.IsCurrent &&
                    retiredSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Hide),
                    "Explicit close suspends the Hide preview into the reopen cache before terminal disposal.");
                SetStyleFromOtherThread(MarkdownFrontMatterStyle.Table);
                Check(retiredSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Hide),
                    "Pre-disposal off-thread preference change queues without mutating retained session extensions cross-thread.");
                editor.TestSetMarkdownPreviewOpen(false);
                await extension.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(!editor.TestHasMarkdownReopenEntry && !editor.TestMarkdownPanelOpen &&
                    !extension.PreviewView.HasCachedDocument && !extension.PreviewView.GetSourceState().HasSource &&
                    retiredSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Hide) &&
                    retiredSession.FullSubmissions == retiredFull && !retiredSession.IsCurrent &&
                    extension.TestNoteAdmissionUsage == (0, 0L) &&
                    retiredNotes.All(child => !extension.TestTracksNote(child) && !CoreValidationProbe.HasNoteEmbedParentPin(child)),
                    "Terminal close evicts and disposes the preview, discards retained source, and blocks the pre-disposal queued callback.");
                SetStyleFromOtherThread(MarkdownFrontMatterStyle.CodeBlock);
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                ApplicationPreferences.MarkdownFrontMatterView = MarkdownFrontMatterStyle.Table;
                await editor.Dispatcher.RunAsync(CoreDispatcherPriority.Low, () => { });
                Check(!editor.TestHasMarkdownReopenEntry && !extension.PreviewView.GetSourceState().HasSource &&
                    retiredSession.Extensions == MarkdownSourceSession.ExtensionsFor(MarkdownFrontMatterStyle.Hide) &&
                    retiredSession.FullSubmissions == retiredFull && !retiredSession.IsCurrent &&
                    extension.TestNoteAdmissionUsage == (0, 0L) &&
                    retiredNotes.All(child => !extension.TestTracksNote(child) && !CoreValidationProbe.HasNoteEmbedParentPin(child)),
                    "Disposed preview stays retired with unchanged Hide extensions and zero note admissions/pins across post-disposal off-thread and owning-thread preference changes.");
            }

            log.AppendLine("PASS: Markdown.NoteExtensionPreferences — Table/Code/Hide update adopted external siblings and descendants; owning-UI sync fastpath invalidates immediately; off-thread/separate-window preference changes queue safely while UpdateActive, cached-show, and explicit-reopen suspension refresh current style; ordinary edits and matching viewport-cache returns retain views; changed settings retire stale cached branches and preserve exact slot/byte accounting and editor source.");
        }
        finally { ApplicationPreferences.MarkdownFrontMatterView = originalStyle; }
    }
}
