// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Presentation.Controls.TextEditor;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Data;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class PrivateInputGateTests
{
    internal static async Task RunAsync(FeatureTestHost host, StringBuilder log)
    {
        await PredisabledAncestorAsync(host, log);
        await LaterCallerIntentAsync(host, log);
        await NestedOutOfOrderAsync(host, log);
        await TwoWaySourceAsync(host, log);
        await WrapperLifecycleAsync(host, log);
        await GoToInputFenceAsync(host, log);
        await ResumeUnrootedAdmissionAsync(host, log);
    }

    private static bool IsUnset(Control control) => ReferenceEquals(control.ReadLocalValue(Control.IsEnabledProperty), DependencyProperty.UnsetValue);
    private static string State(FeatureTestHost host, TextEditor editor) =>
        $"page={host.Page.IsEnabled}, outer={editor.IsEnabled}/{editor.ReadLocalValue(Control.IsEnabledProperty)}, " +
        $"core={editor.TestNativeCore.IsEnabled}/{editor.TestNativeCore.ReadLocalValue(Control.IsEnabledProperty)}, " +
        $"private={editor.TestInputGate.IsEnabled}/{editor.TestNativeCore.TestInputGate.IsEnabled}, ready={editor.IsEditorEnabled()}, " +
        $"language={editor.CanChangeLanguage}, text={editor.GetText()}";

    private static async Task PredisabledAncestorAsync(FeatureTestHost host, StringBuilder log)
    {
        foreach (var origin in new bool?[] { true, false, null })
        {
            var editor = await OpenAsync(host, "private-predisabled-" + (origin?.ToString() ?? "Unset") + ".txt", "preserved"u8.ToArray());
            var core = editor.TestNativeCore;
            if (origin.HasValue)
            {
                editor.SetValue(Control.IsEnabledProperty, origin.Value);
                core.SetValue(Control.IsEnabledProperty, origin.Value);
            }
            else { editor.ClearValue(Control.IsEnabledProperty); core.ClearValue(Control.IsEnabledProperty); }
            host.Page.IsEnabled = false;
            try
            {
                await editor.WithWindowMoveAsync(async (_, _) =>
                {
                    log.AppendLine("OBS: PrivateGate pre-disabled origin=" + origin + " acquired: " + State(host, editor));
                    Check(!editor.TestInputGate.IsEnabled && !core.TestInputGate.IsEnabled && !core.IsInputEnabled,
                        "Private gates fence an operation admitted behind an already-disabled ancestor. " + State(host, editor));
                    // Releasing the ancestor cannot release either owned gate.
                    host.Page.IsEnabled = true;
                    await Task.Yield();
                    editor.TypeText("must not insert");
                    Check(!editor.TestInputGate.IsEnabled && !core.TestInputGate.IsEnabled && !editor.CanChangeLanguage && editor.GetText() == "preserved",
                        "An ancestor re-enabled during a held move cannot punch through the private native/subtree fences. " + State(host, editor));
                }, CancellationToken.None);
                Check(origin.HasValue
                    ? editor.ReadLocalValue(Control.IsEnabledProperty) is bool outer && outer == origin.Value &&
                      core.ReadLocalValue(Control.IsEnabledProperty) is bool local && local == origin.Value && core.IsInputEnabled == origin.Value
                    : IsUnset(editor) && IsUnset(core) && core.IsInputEnabled,
                    "The final operation release preserves the original explicit true/false/unset caller values after ancestor re-enable. " + State(host, editor));
            }
            finally { host.Page.IsEnabled = true; editor.ClearValue(Control.IsEnabledProperty); core.ClearValue(Control.IsEnabledProperty); await editor.TestStopFileChecksAsync(); }
        }
        var bound = await OpenAsync(host, "private-predisabled-binding.txt", "bound original"u8.ToArray());
        var boundCore = bound.TestNativeCore;
        var bindingSource = new Button { IsEnabled = true };
        var binding = new Binding { Source = bindingSource, Path = new PropertyPath("IsEnabled"), Mode = BindingMode.OneWay };
        boundCore.SetBinding(Control.IsEnabledProperty, binding);
        host.Page.IsEnabled = false;
        try
        {
            await bound.WithWindowMoveAsync(async (_, _) =>
            {
                host.Page.IsEnabled = true;
                bindingSource.IsEnabled = false;
                bindingSource.IsEnabled = true;
                await Task.Yield();
                Check(!boundCore.IsInputEnabled && !boundCore.TestInputGate.IsEnabled &&
                    ReferenceEquals(boundCore.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding, binding),
                    "A pre-existing binding stays attached while the ancestor resumes behind held private gates. " + State(host, bound));
            }, CancellationToken.None);
            Check(bindingSource.IsEnabled && boundCore.IsInputEnabled &&
                ReferenceEquals(boundCore.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding, binding),
                "Pre-disabled ancestor work preserves exact binding identity and live current intent on final release. " + State(host, bound));
        }
        finally { host.Page.IsEnabled = true; boundCore.ClearValue(Control.IsEnabledProperty); await bound.TestStopFileChecksAsync(); }
        log.AppendLine("PASS: PrivateGate.PreDisabled — true/false/unset caller intent survives an operation admitted behind a disabled page and page re-enable during held work.");
    }

    private static async Task LaterCallerIntentAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "private-later-intent.txt", "latest intent"u8.ToArray());
        var core = editor.TestNativeCore;
        foreach (var latest in new bool?[] { false, true, null })
        {
            editor.SetValue(Control.IsEnabledProperty, true); core.SetValue(Control.IsEnabledProperty, true);
            await editor.WithWindowMoveAsync(async (_, _) =>
            {
                if (latest.HasValue)
                {
                    editor.SetValue(Control.IsEnabledProperty, latest.Value); core.SetValue(Control.IsEnabledProperty, latest.Value);
                }
                else { editor.ClearValue(Control.IsEnabledProperty); core.ClearValue(Control.IsEnabledProperty); }
                await Task.Yield();
                editor.TypeText("must not insert");
                Check(!core.IsInputEnabled && !editor.TestInputGate.IsEnabled && !core.TestInputGate.IsEnabled && editor.GetText() == "latest intent",
                    "Later public caller writes remain independent of an active operation's private fence. " + State(host, editor));
            }, CancellationToken.None);
            Check(latest.HasValue
                ? editor.ReadLocalValue(Control.IsEnabledProperty) is bool outer && outer == latest.Value &&
                  core.ReadLocalValue(Control.IsEnabledProperty) is bool local && local == latest.Value
                : IsUnset(editor) && IsUnset(core),
                "Release retains the latest caller bool or ClearValue rather than restoring a stale snapshot. " + State(host, editor));
        }
        editor.ClearValue(Control.IsEnabledProperty); core.ClearValue(Control.IsEnabledProperty);
        var source = new Button { IsEnabled = true };
        var binding = new Binding { Source = source, Path = new PropertyPath("IsEnabled"), Mode = BindingMode.OneWay };
        await editor.WithWindowMoveAsync(async (_, _) =>
        {
            core.SetBinding(Control.IsEnabledProperty, binding);
            source.IsEnabled = false;
            source.IsEnabled = true;
            await Task.Yield();
            Check(!core.IsInputEnabled && !core.TestInputGate.IsEnabled,
                "A new live binding installed during work cannot open the private native gate. " + State(host, editor));
        }, CancellationToken.None);
        Check(ReferenceEquals(core.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding, binding) && source.IsEnabled && core.IsInputEnabled,
            "Final release preserves the exact later binding definition and current source. " + State(host, editor));
        source.IsEnabled = false;
        Check(!core.IsInputEnabled, "The retained later binding remains live after operation completion.");
        core.ClearValue(Control.IsEnabledProperty);
        await editor.TestStopFileChecksAsync();
        log.AppendLine("PASS: PrivateGate.LaterIntent — later false/true/ClearValue and live binding writes survive held work without input punch-through or stale restore.");
    }

    private static async Task NestedOutOfOrderAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "private-out-of-order.txt", "nested source"u8.ToArray());
        var core = editor.TestNativeCore;
        IDisposable outer = null, first = null, second = null;
        try
        {
            // These are the real owners used by load/diff/move, on actual loaded
            // XAML/native controls. Output/input behavior is the oracle.
            host.Page.IsEnabled = false;
            outer = editor.TestAcquireInputDisable();
            first = core.AcquireInputDisable();
            second = core.AcquireInputDisable();
            outer.Dispose(); outer = null;
            first.Dispose(); first.Dispose(); first = null;
            host.Page.IsEnabled = true;
            await Task.Yield();
            editor.TypeText("must not insert");
            Check(editor.IsEnabled && core.IsEnabled && !core.IsInputEnabled && !core.TestInputGate.IsEnabled && editor.GetText() == "nested source",
                "Releasing outer and an earlier core owner out of order cannot release the last native input owner. " + State(host, editor));
            second.Dispose(); second = null;
            core.SetTextSelectionPosition(0, 0);
            editor.TypeText("typed ");
            Check(core.IsInputEnabled && IsUnset(editor) && IsUnset(core) && editor.GetText() == "typed nested source",
                "Only the final owner releases real typing, while caller local intent stays unset. " + State(host, editor));
        }
        finally { host.Page.IsEnabled = true; outer?.Dispose(); first?.Dispose(); second?.Dispose(); await editor.TestStopFileChecksAsync(); }
        log.AppendLine("PASS: PrivateGate.Nested — real native/subtree owners compose across outer and repeated core admissions, out-of-order/idempotent release, and exact resumed typing.");
    }

    private static async Task TwoWaySourceAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "private-two-way.txt", "two way"u8.ToArray());
        var core = editor.TestNativeCore;
        var source = new Button { IsEnabled = true };
        var binding = new Binding { Source = source, Path = new PropertyPath("IsEnabled"), Mode = BindingMode.TwoWay };
        core.SetBinding(Control.IsEnabledProperty, binding);
        try
        {
            using (core.AcquireInputDisable())
            {
                await Task.Yield();
                Check(source.IsEnabled && core.IsEnabled && !core.IsInputEnabled && !core.TestInputGate.IsEnabled &&
                    ReferenceEquals(core.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding, binding),
                    "A core-only private gate does not write back through the owner's actual TwoWay binding. " + State(host, editor));
            }
            Check(source.IsEnabled && core.IsInputEnabled && ReferenceEquals(core.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding, binding),
                "Core gate release leaves the TwoWay source and binding identity untouched.");
            await editor.WithWindowMoveAsync(async (_, _) =>
            {
                await Task.Yield();
                log.AppendLine("OBS: PrivateGate.TwoWay framework ancestor coercion during outer gate: source=" + source.IsEnabled + "; " + State(host, editor));
                Check(ReferenceEquals(core.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding, binding) && !core.IsInputEnabled,
                    "Outer gating retains the exact TwoWay binding and native fence independently of framework coercion write-back.");
            }, CancellationToken.None);
            log.AppendLine("OBS: PrivateGate.TwoWay after outer gate: source=" + source.IsEnabled + "; " + State(host, editor));
            source.IsEnabled = true;
            using (core.AcquireInputDisable())
            {
                core.RetireInputDisable();
            }
            Check(source.IsEnabled && !core.TestInputGate.IsEnabled && !core.IsInputEnabled &&
                ReferenceEquals(core.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding, binding),
                "Core-only retirement and late release never write public intent or its TwoWay source.");
        }
        finally
        {
            core.ClearValue(Control.IsEnabledProperty);
            host.Core.DeleteTab(host.Core.GetTab(editor));
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private static async Task ResumeUnrootedAdmissionAsync(FeatureTestHost host, StringBuilder log)
    {
        var owner = Guid.NewGuid();
        var registry = new Notepads.Composition.SessionRegistry();
        var scope = new Notepads.Features.Sessions.Contracts.SessionScopeData
        {
            OwnerId = owner, InstanceId = owner, Kind = Notepads.Features.Sessions.Contracts.SessionScopeData.Secondary
        };
        var service = new Notepads.Features.Sessions.SessionService(scope,
            Notepads.Features.Sessions.Contracts.SessionScopeData.GetSecondaryPrefix(owner) + "NotepadsSessionData.json", () => new[] { owner });
        Notepads.Presentation.Views.MainPage.NotepadsMainPage page = null;
        try
        {
            var context = new Notepads.Presentation.Workspace.WindowContext("Unrooted admission resume", owner, false, owner,
                Window.Current.Dispatcher, service, registry.Register, () => { });
            var frame = new Frame();
            Check(frame.Navigate(typeof(Notepads.Presentation.Views.MainPage.NotepadsMainPage),
                new Notepads.Presentation.Workspace.WorkspaceNavigation(context, null)),
                "The resume fixture composes the actual production page/Core without attaching its Frame.");
            page = (Notepads.Presentation.Views.MainPage.NotepadsMainPage)frame.Content;
            var core = (Notepads.Presentation.Workspace.NotepadsCore)page.TestCore;
            var first = (TextEditor)await core.CreateNewTextEditorAsync("unrooted admitted LOG");
            var second = (TextEditor)await core.CreateNewTextEditorAsync("unrooted later admission");
            const string firstText = ".LOG\runrooted committed source";
            first.TypeText(firstText);
            second.TypeText("later source");
            var firstTab = new Notepads.Presentation.Workspace.WorkspaceTab(first);
            var secondTab = new Notepads.Presentation.Workspace.WorkspaceTab(second);
            core.IsClosing = true;
            page.TestController.PauseRestoration();
            core.OpenTab(firstTab, allowWhileClosing: true);
            Check(!frame.IsLoaded && !page.IsLoaded && !first.IsLoaded && !page.TestContainer(firstTab).IsLoaded &&
                core.GetSelectedTab() == null && !firstTab.HasBeenPresented && !first.TestPollingActive && first.GetText() == firstText,
                "Committed first admission during closing remains unselected and unpresented before any real item Loaded fallback.");

            // These are the synchronous replay calls owned by window-close veto.
            // Do not yield to layout or let first item Loaded supply selection.
            core.IsClosing = false;
            page.TestController.ResumeRestoration();
            Check(ReferenceEquals(core.GetSelectedTab(), firstTab) && ReferenceEquals(core.GetSelectedReadyEditor(), first) &&
                !frame.IsLoaded && !first.IsLoaded && !page.TestContainer(firstTab).IsLoaded &&
                !firstTab.HasBeenPresented && !first.TestPollingActive && first.GetText() == firstText &&
                ReferenceEquals(page.TestContentHost(firstTab).Content, first),
                "Veto replay synchronously selects and remounts the admitted ready editor before layout without consuming LOG or polling.");

            core.IsClosing = true;
            page.TestController.PauseRestoration();
            core.OpenTab(secondTab, allowWhileClosing: true);
            Check(ReferenceEquals(core.GetSelectedTab(), firstTab), "Admission during another close preserves the current selected identity.");
            core.IsClosing = false;
            page.TestController.ResumeRestoration();
            Check(ReferenceEquals(core.GetSelectedTab(), firstTab) && !first.IsLoaded && !second.IsLoaded &&
                first.GetText() == firstText && second.GetText() == "later source",
                "Resume preserves a valid existing selection instead of replacing it with a later admitted tab.");
            core.SwitchTo(secondTab);
            core.ResumeEditorPresentation();
            Check(ReferenceEquals(core.GetSelectedReadyEditor(), second) && !frame.IsLoaded,
                "Repeated resume also preserves an explicitly selected later tab before first layout.");
        }
        finally
        {
            if (page != null) await page.TestDisposeWindowAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await service.DisposeAsync();
            Notepads.Presentation.Workspace.NotificationCenter.Instance.SetNotificationDelegate(host.Page);
            Window.Current.SetTitleBar((UIElement)host.Page.FindName("AppTitleBar"));
            await NotepadsEditorTests.SessionTestProtocol.CleanupAsync(owner);
        }
        log.AppendLine("PASS: PrivateGate.UnrootedResume — real Core close-veto replay restores absent selection synchronously before first Loaded, preserves current selection, and mounts no LOG/polling side effects without visual admission.");
    }

    private static async Task GoToInputFenceAsync(FeatureTestHost host, StringBuilder log)
    {
        const string source = "first\rsecond\rthird";
        var editor = await OpenAsync(host, "private-goto-fence.txt", Encoding.UTF8.GetBytes(source));
        var core = editor.TestNativeCore;
        editor.ShowGoToControl();
        Check(editor.TestGoToControl != null && editor.TestGoToNotification.IsOpen,
            "The real Go To control is open before its queued callback is exercised.");
        core.SetTextSelectionPosition(1, 1);
        try
        {
            foreach (var outer in new[] { false, true })
            {
                using var held = outer ? editor.TestAcquireInputDisable() : core.AcquireInputDisable();
                var version = core.ContentVersion;
                var undo = core.CanUndo;
                Check(!core.GoTo(3), "Direct high-level Go To rejects an active " + (outer ? "outer" : "core") + " input owner.");
                editor.TestInvokeGoToCallback("3");
                Selection(editor, 1, 1, "A callback admitted before private gating cannot move the fenced source selection.");
                Check(editor.GetText() == source && core.ContentVersion == version && core.CanUndo == undo,
                    "Rejected direct and queued Go To commands neither edit text nor alter native content/undo state. " + State(host, editor));
            }
            editor.TestInvokeGoToCallback("3");
            Selection(editor, "first\rsecond\r".Length, "first\rsecond\r".Length,
                "After final owner release the same real Go To callback navigates normally.");
            Check(editor.GetText() == source, "Successful Go To preserves exact source text.");
        }
        finally
        {
            await editor.TestStopFileChecksAsync();
            host.Core.DeleteTab(host.Core.GetTab(editor));
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        }
        Check(!core.GoTo(2), "A disposed source rejects direct Go To before accessing retired native state.");
        editor.TestInvokeGoToCallback("2");
        log.AppendLine("PASS: PrivateGate.GoTo — direct high-level navigation and a previously admitted dialog callback preserve fenced selection/text/undo under core or outer owners, resume after release, and reject retired owners.");
    }

    private static async Task WrapperLifecycleAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "private-wrapper.md", "# wrapper\rbody"u8.ToArray());
        var gate = (ContentControl)editor.TestInputGate;
        Check(!gate.IsTabStop && gate.Padding == new Thickness(0) && gate.BorderThickness == new Thickness(0) &&
            gate.ActualWidth > 0 && gate.ActualHeight > 0 && Math.Abs(gate.ActualWidth - editor.ActualWidth) <= 1 &&
            Math.Abs(gate.ActualHeight - editor.ActualHeight) <= 1,
            "The private wrapper adds no tab stop and stretches without padding/border. " + State(host, editor));
        foreach (var name in new[] { "FindAndReplacePlaceholder", "GoToPlaceholder", "FindAllPanel", "SplitPanel", "GridSplitter" })
        {
            var original = editor.FindName(name);
            Check(original != null, "Outer FindName must realize its existing lazy element through the private wrapper: " + name);
            var child = (original as ContentControl)?.Content;
            var ownsAccent = name is "FindAndReplacePlaceholder" or "GoToPlaceholder";
            if (ownsAccent) Check(Notepads.Presentation.Theming.ThemeSettingsService.TestLazyAccentSubscriberCount(child) == 1,
                "The realized lazy control owns one actual accent subscription: " + name);
            editor.TestUnloadInputGateLazy(name);
            if (ownsAccent) Check(Notepads.Presentation.Theming.ThemeSettingsService.TestLazyAccentSubscriberCount(child) == 0,
                "Retiring the old lazy subtree disposes its control and removes its global accent subscription before re-realization: " + name);
            var replacement = editor.FindName(name);
            Check(replacement != null && !ReferenceEquals(original, replacement),
                "Actual UnloadObject followed by outer FindName creates a new lazy element: " + name);
            if (ownsAccent) Check(Notepads.Presentation.Theming.ThemeSettingsService.TestLazyAccentSubscriberCount(((ContentControl)replacement).Content) == 1,
                "The replacement lazy control owns exactly one current accent subscription: " + name);
        }
        editor.ShowFindAndReplaceControl(false);
        editor.HideFindAndReplaceControl();
        editor.ShowGoToControl();
        editor.HideGoToControl();
        editor.Focus();
        await UntilAsync(() => editor.TestNativeCore.TestFeatureNative.Focus,
            "The private wrapper forwards editor focus to the actual native editor.");
        Check(editor.IsEditorEnabled() && !ReferenceEquals(Windows.UI.Xaml.Input.FocusManager.GetFocusedElement(), gate),
            "Editor focus continues to the real content rather than the private non-tabstop wrapper.");
        await editor.TestStopFileChecksAsync();
        log.AppendLine("PASS: PrivateGate.Wrapper — loaded sizing, tab policy, actual lazy FindName/UnloadObject and editor focus survive the private subtree wrapper.");
    }
}
