// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Workspace;
using NotepadsIntegrationTests;
using Windows.Storage;
using Windows.UI.Xaml;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static partial class WorkspaceShutdownTests
{
    // IsLoaded/IsEnabled can change before the corresponding inherited-tree
    // callback reaches the editor. Its handlers queue presentation work, so
    // observe that work too, independently of the polling and LOG assertions.
    private sealed partial class EditorPresentationLifecycle : IDisposable
    {
        private readonly Notepads.Presentation.Views.MainPage.NotepadsMainPage _page;
        private readonly TextEditor _editor;
        private readonly System.Text.StringBuilder _trace = new();
        private int _loaded, _unloaded, _enabled, _disabled, _nativeEnabled, _nativeDisabled;
        private int _presentationEnabled, _presentationDisabled;

        internal EditorPresentationLifecycle(Notepads.Presentation.Views.MainPage.NotepadsMainPage page, TextEditor editor)
        {
            _page = page;
            _editor = editor;
            ((FrameworkElement)editor).Loaded += Loaded;
            editor.Unloaded += Unloaded;
            editor.IsEnabledChanged += EnabledChanged;
            editor.TestNativeCore.IsEnabledChanged += NativeEnabledChanged;
            editor.InputReadinessChanged += PresentationUpdated;
            Observe("subscribed");
        }

        private void Observe(string stage) => _trace.AppendLine($"{stage}: pageEnabled={_page.IsEnabled}, {_editor.TestPresentationState}");
        private void Loaded(object sender, RoutedEventArgs args) { ++_loaded; Observe("base Loaded completed"); }
        private void Unloaded(object sender, RoutedEventArgs args) { ++_unloaded; Observe("Unloaded completed"); }
        private void EnabledChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if ((bool)args.NewValue) ++_enabled; else ++_disabled;
            Observe("editor IsEnabledChanged completed");
        }
        private void NativeEnabledChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if ((bool)args.NewValue) ++_nativeEnabled; else ++_nativeDisabled;
            Observe("native IsEnabledChanged completed");
        }

        private void PresentationUpdated(object sender, EventArgs args)
        {
            if (_editor.IsPresentationEnabled) ++_presentationEnabled; else ++_presentationDisabled;
            Observe("queued input presentation completed");
        }

        internal Func<bool> AfterLoaded()
        {
            var previous = _loaded;
            return () => _loaded > previous && _editor.IsLoaded;
        }
        internal Func<bool> AfterUnloaded()
        {
            var previous = _unloaded;
            return () => _unloaded > previous && !_editor.IsLoaded;
        }
        internal Func<bool> AfterEnabledChanged(bool enabled)
        {
            var previous = enabled ? _enabled : _disabled;
            var nativePrevious = enabled ? _nativeEnabled : _nativeDisabled;
            var presentationPrevious = enabled ? _presentationEnabled : _presentationDisabled;
            return () => (enabled ? _enabled : _disabled) > previous &&
                (enabled ? _nativeEnabled : _nativeDisabled) > nativePrevious &&
                (enabled ? _presentationEnabled : _presentationDisabled) > presentationPrevious &&
                _editor.IsEnabled == enabled && _editor.TestNativeCore.IsEnabled == enabled;
        }
        internal async Task WaitAsync(Func<bool> completed, string message)
        {
            Observe("before wait: " + message);
            try { await UntilAsync(completed, message); }
            catch (TimeoutException error) { Observe("timed out"); throw new TimeoutException(message + "\n" + _trace, error); }
            Observe("after wait: " + message);
        }
        internal async Task SetPageEnabledAsync(bool enabled, string message)
        {
            var completed = AfterEnabledChanged(enabled);
            Observe("before page IsEnabled=" + enabled);
            _page.IsEnabled = enabled;
            Observe("after page IsEnabled=" + enabled);
            await WaitAsync(completed, message);
        }
        internal string Diagnostic => _trace + $"current: pageEnabled={_page.IsEnabled}, {_editor.TestPresentationState}";
        public void Dispose()
        {
            ((FrameworkElement)_editor).Loaded -= Loaded;
            _editor.Unloaded -= Unloaded;
            _editor.IsEnabledChanged -= EnabledChanged;
            _editor.TestNativeCore.IsEnabledChanged -= NativeEnabledChanged;
            _editor.InputReadinessChanged -= PresentationUpdated;
        }
    }

    private static async Task VerifyClosePresentationFencesAsync(System.Text.StringBuilder log)
    {
        await VerifyResetClosePresentationAsync();
        await VerifyQueuedClosePresentationAsync();
        await VerifyDeferredLoadedPresentationAsync();
        log.AppendLine("PASS: snapshot OFF/window Cancel and queued closes keep parked .LOG presentation behind the whole input fence; deferred Loaded admits once on inherited enable and ordinary text edited into .LOG is not reopened by Cancel.");
    }

    private static async Task<(WorkspaceTab Tab, TextEditor Editor)> ParkLogAsync(FeatureTestHost host, string name)
    {
        var core = (NotepadsCore)host.Core;
        core.IsEditorPresentationPaused = true;
        var file = await host.Folder.CreateFileAsync(name);
        await FileIO.WriteTextAsync(file, ".LOG\rparked content");
        var editor = (TextEditor)await core.CreateTextEditorAsync(Guid.NewGuid(), file);
        var tab = new WorkspaceTab(editor);
        core.OpenTab(tab, atIndex: 1, select: false);
        Check(!tab.HasBeenPresented && !editor.IsLoaded && !editor.TestPollingActive && editor.GetText() == ".LOG\rparked content",
            "The real initialized .LOG document is parked before its first visual Loaded.");
        return (tab, editor);
    }

    private static async Task VerifyResetClosePresentationAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        await using var host = await FeatureTestHost.CreateAsync(isPrimaryInstance: false);
        var page = host.Page;
        var controller = page.TestController;
        var core = (NotepadsCore)host.Core;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task disabling = null;
        Task<bool> closing = null;
        try
        {
            core.GetSelectedReadyEditor().TypeText("unsaved neighbor");
            var parked = await ParkLogAsync(host, "reset-close.log");
            core.SwitchTo(parked.Tab);
            await page.TestSnapshotSettingAsync(true);
            controller.BeforeRecoveryReset = async () => { entered.TrySetResult(); await release.Task; };
            disabling = page.TestSnapshotSettingAsync(false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            closing = page.TestCloseWindowAsync();
            Check(!page.IsEnabled && !core.IsClosing && !closing.IsCompleted,
                "The real close keeps native reset/demand admission available while fencing input and visual presentation.");
            release.TrySetResult();
            await disabling.WaitAsync(TimeSpan.FromSeconds(15));
            await ChooseDialogAsync(closing, "CloseButton", whileDialogOpen: async () =>
            {
                await Task.Yield();
                Check(!parked.Tab.HasBeenPresented && !parked.Editor.IsLoaded && !parked.Editor.TestPollingActive &&
                    parked.Editor.GetText() == ".LOG\rparked content" && page.TestContentHost(parked.Tab).Content is not ITextEditor,
                    "Reset's ResumeRestoration cannot mount or poll the selected parked .LOG while the close has disabled input.");
            });
            Check(!await closing && page.IsEnabled, "Cancel restores actual page input after the reset finishes.");
            await UntilAsync(() => parked.Tab.HasBeenPresented && parked.Editor.GetText().Length > ".LOG\rparked content".Length,
                "The actual first enabled Loaded must append the deferred .LOG timestamp.");
            var text = parked.Editor.GetText();
            using var lifecycle = new EditorPresentationLifecycle(page, parked.Editor);
            await lifecycle.SetPageEnabledAsync(false, "The mounted editor and native control receive inherited disable callbacks.");
            Check(!parked.Editor.TestPollingActive, "Disabling an already mounted editor stops polling. " + lifecycle.Diagnostic);
            await lifecycle.SetPageEnabledAsync(true, "The mounted editor and native control receive inherited enable callbacks.");
            await UntilAsync(() => parked.Editor.TestPollingActive, "Re-enabling the mounted editor resumes polling.");
            Check(parked.Editor.GetText() == text, "Re-enabling a mounted .LOG does not append another entry. " + lifecycle.Diagnostic);
        }
        finally
        {
            release.TrySetResult();
            if (disabling != null) await disabling.WaitAsync(TimeSpan.FromSeconds(15));
            if (closing != null) await closing.WaitAsync(TimeSpan.FromSeconds(15));
            controller.BeforeRecoveryReset = null;
            await page.TestSnapshotSettingAsync(snapshots);
        }
    }

    private static async Task VerifyQueuedClosePresentationAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        await using var host = await FeatureTestHost.CreateAsync(isPrimaryInstance: false);
        var page = host.Page;
        var core = (NotepadsCore)host.Core;
        Task first = null, second = null;
        try
        {
            await page.TestSnapshotSettingAsync(false);
            var firstTab = core.GetSelectedTab();
            firstTab.ReadyEditor.TypeText("dirty first");
            var other = await core.CreateNewTextEditorAsync("dirty second");
            other.TypeText("dirty second");
            core.OpenTextEditor(other);
            var secondTab = core.GetTab(other);
            var parked = await ParkLogAsync(host, "queued-close.log");
            core.SwitchTo(firstTab);
            var observed = false;
            page.TestAfterTabCloseRestorationResumed = () =>
            {
                if (observed) return;
                observed = true;
                Check(!page.IsEnabled && core.ContainsTab(parked.Tab) && !parked.Tab.HasBeenPresented &&
                    page.TestContentHost(parked.Tab).Content is not ITextEditor && !parked.Editor.TestPollingActive,
                    "The first queued close's worker resume keeps presentation parked until the final input owner releases.");
            };
            first = page.TestCloseTabAsync(firstTab);
            second = page.TestCloseTabAsync(secondTab);
            await ChooseDialogAsync(first, "SecondaryButton");
            await first.WaitAsync(TimeSpan.FromSeconds(15));
            await ChooseDialogAsync(second, "CloseButton");
            await second.WaitAsync(TimeSpan.FromSeconds(15));
            Check(observed && page.IsEnabled && core.ContainsTab(parked.Tab), "Both actual close decisions must release their input owners.");
            core.SwitchTo(parked.Tab);
            await UntilAsync(() => parked.Tab.HasBeenPresented && parked.Editor.GetText().Length > ".LOG\rparked content".Length,
                "The parked .LOG appends after the whole queued-close input fence releases.");
        }
        finally
        {
            page.TestAfterTabCloseRestorationResumed = null;
            if (first != null) await first.WaitAsync(TimeSpan.FromSeconds(15));
            if (second != null) await second.WaitAsync(TimeSpan.FromSeconds(15));
            await page.TestSnapshotSettingAsync(snapshots);
        }
    }

    private static async Task VerifyDeferredLoadedPresentationAsync()
    {
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        await using var host = await FeatureTestHost.CreateAsync(isPrimaryInstance: false);
        var page = host.Page;
        var core = (NotepadsCore)host.Core;
        try
        {
            await page.TestSnapshotSettingAsync(false);
            var file = await host.Folder.CreateFileAsync("late-loaded.log");
            await FileIO.WriteTextAsync(file, ".LOG\rlate Loaded");
            var editor = (TextEditor)await core.CreateTextEditorAsync(Guid.NewGuid(), file);
            var tab = new WorkspaceTab(editor);
            using var lifecycle = new EditorPresentationLifecycle(page, editor);
            var attached = lifecycle.AfterLoaded();
            core.OpenTab(tab);
            page.IsEnabled = false; // Attach and input disable share one UI turn.
            // Initial inheritance can establish disabled state without a change event.
            await lifecycle.WaitAsync(() => attached() && !editor.IsEnabled && !editor.TestNativeCore.IsEnabled,
                "The actual attached tree loads with inherited page input disabled.");
            editor.TestLoadedCallback(); // Repeat the actual boundary without trusting event ordering.
            Check(!tab.HasBeenPresented && !editor.TestPollingActive && editor.GetText() == ".LOG\rlate Loaded",
                "Disabled Loaded cannot mark the tab presented, start polling or consume its .LOG admission. " + lifecycle.Diagnostic);
            await lifecycle.SetPageEnabledAsync(true, "The deferred editor and native control receive inherited enable callbacks.");
            await UntilAsync(() => tab.HasBeenPresented && editor.TestPollingActive && editor.GetText().Length > ".LOG\rlate Loaded".Length,
                "The real inherited enable transition retries the pending presentation after both editor controls become enabled.");

            var ordinary = await DocumentFeatureAssertions.OpenAsync(host, "ordinary-to-log.txt", System.Text.Encoding.UTF8.GetBytes("ordinary text"));
            ordinary.TestNativeCore.SelectAll();
            ordinary.TypeText(".LOG\rtyped after opening");
            var before = ordinary.GetText();
            using var ordinaryLifecycle = new EditorPresentationLifecycle(page, ordinary);
            var ordinaryEnabled = ordinaryLifecycle.AfterEnabledChanged(true);
            var close = page.TestCloseWindowAsync();
            await ChooseDialogAsync(close, "CloseButton");
            await ordinaryLifecycle.WaitAsync(ordinaryEnabled, "Cancel's inherited enable reaches the ordinary editor and its native control.");
            Check(!await close && page.IsEnabled && ordinary.GetText() == before && ordinary.TestPollingActive,
                "Cancel resumes polling without treating ordinary text edited into .LOG as a new opening. " + ordinaryLifecycle.Diagnostic);
            var ordinaryTab = core.GetTab(ordinary);
            var ordinaryUnloaded = ordinaryLifecycle.AfterUnloaded();
            core.SwitchTo(tab);
            await ordinaryLifecycle.WaitAsync(ordinaryUnloaded, "The ordinary-to-LOG document actually unloads on tab switch.");
            var ordinaryLoaded = ordinaryLifecycle.AfterLoaded();
            core.SwitchTo(ordinaryTab);
            await ordinaryLifecycle.WaitAsync(() => ordinaryLoaded() && ordinary.TestPollingActive, "The ordinary-to-LOG document actually reloads on tab return.");
            Check(ordinary.GetText() == before, "Tab return cannot re-arm the initial LOG check after an ordinary document was edited.");

            var reentrantFile = await host.Folder.CreateFileAsync("loaded-subscriber.log");
            await FileIO.WriteTextAsync(reentrantFile, ".LOG\rsubscriber close");
            var reentrant = (TextEditor)await core.CreateTextEditorAsync(Guid.NewGuid(), reentrantFile);
            using var reentrantLifecycle = new EditorPresentationLifecycle(page, reentrant);
            var reentrantAttached = reentrantLifecycle.AfterLoaded();
            var reentrantDisabled = reentrantLifecycle.AfterEnabledChanged(false);
            var loaded = 0;
            reentrant.Loaded += (_, _) => { ++loaded; page.IsEnabled = false; };
            core.OpenTab(new WorkspaceTab(reentrant));
            await reentrantLifecycle.WaitAsync(() => reentrantAttached() && reentrantDisabled() && loaded == 1 && !page.IsEnabled,
                "The actual public Loaded subscriber disables its owning page synchronously.");
            Check(reentrant.GetText() == ".LOG\rsubscriber close" && !reentrant.TestPollingActive,
                "A reentrant disable during Loaded keeps its separate one-shot .LOG attempt pending. " + reentrantLifecycle.Diagnostic);
            await reentrantLifecycle.SetPageEnabledAsync(true, "The reentrant editor and native control receive inherited enable callbacks.");
            await UntilAsync(() => reentrant.TestPollingActive && reentrant.GetText().Length > ".LOG\rsubscriber close".Length,
                "Re-enabling retries the deferred .LOG work after the already-delivered Loaded event.");
            Check(loaded == 1, "Retrying the deferred .LOG work cannot deliver public Loaded twice.");
        }
        finally
        {
            page.IsEnabled = true;
            await page.TestSnapshotSettingAsync(snapshots);
        }
    }
}
