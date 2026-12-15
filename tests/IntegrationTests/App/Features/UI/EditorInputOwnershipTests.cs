// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Preferences;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Helpers;
using Notepads.Presentation.Workspace;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Data;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsIntegrationTests;

internal static partial class EditorInputOwnershipTests
{
    internal static async Task RunAsync(FeatureTestHost host, StringBuilder log)
    {
        await DeclinedTransferDuringCloseAsync(host, log);
        await NestedDiffReloadAsync(host, log);
        await NativeLoadAndIndentationAsync(host, log);
        await PreserveLocalAndBindingAsync(host, log);
        await RetireDuringAcquisitionAsync(host, log);
        await TerminalMoveOwnershipAsync(host, log);
    }

    private static bool IsUnset(Control control) =>
        ReferenceEquals(control.ReadLocalValue(Control.IsEnabledProperty), DependencyProperty.UnsetValue);


    private static string QuoteText(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"")
        .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

    private static string DescribeInput(FeatureTestHost host, TextEditor editor, string expected = null)
    {
        var core = editor.TestNativeCore;
        core.GetTextSelectionPosition(out var start, out var end);
        var local = core.ReadLocalValue(Control.IsEnabledProperty);
        var localValue = ReferenceEquals(local, DependencyProperty.UnsetValue) ? "Unset" : local?.ToString() ?? "null";
        return $"pageEnabled={host.Page.IsEnabled}, outerEnabled={editor.IsEnabled}, coreEnabled={core.IsEnabled}, " +
            $"loaded={editor.IsLoaded}/{core.IsLoaded}, coreLocal={localValue}, isClosing={((NotepadsCore)host.Core).IsClosing}, " +
            $"canChangeLanguage={editor.CanChangeLanguage}, polling={editor.TestPollingActive}, modified={editor.IsModified}, " +
            $"selectionUtf16=[{start},{end}], actualText={QuoteText(editor.GetText())}" +
            (expected == null ? "" : $", expectedText={QuoteText(expected)}");
    }

    private static async Task DeclinedTransferDuringCloseAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "input-close-transfer.txt", "base"u8.ToArray());
        editor.TypeText(" dirty draft");
        var text = editor.GetText();
        var core = editor.TestNativeCore;
        core.ClearValue(Control.IsEnabledProperty);
        core.GetTextSelectionPosition(out var selectionStart, out var selectionEnd);
        Check(editor.IsModified && selectionStart >= 0 && selectionStart == selectionEnd && selectionEnd <= text.Length,
            "The close fixture owns a dirty source and a valid collapsed UTF-16 selection. " + DescribeInput(host, editor, text));
        const string resumedTyping = " after Cancel";
        var expectedAfterTyping = text[..selectionStart] + resumedTyping + text[selectionEnd..];
        var snapshots = ApplicationPreferences.IsSessionSnapshotEnabled;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task held = null;
        Task<bool> transfer = null, closing = null;
        var removal = false;
        var intent = false;
        var sawClosing = false;
        using var events = new EditorEnablementEvents(editor, log);
        try
        {
            await host.Page.TestSnapshotSettingAsync(false);
            held = editor.TestHoldDocumentOperationAsync(async () => { entered.TrySetResult(); await release.Task; });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            transfer = editor.TryCommitTransferAsync(() =>
            {
                sawClosing = ((NotepadsCore)host.Core).IsClosing && !host.Page.IsEnabled;
                return !((NotepadsCore)host.Core).IsClosing;
            }, () => { intent = true; return Task.CompletedTask; }, () => removal = true);
            var disabled = events.AfterCoreChanged(false);
            closing = host.Page.TestCloseWindowAsync();
            await events.WaitAsync(disabled, "Real MainPage close disables the inherited core before the admitted transfer runs.");
            await UntilAsync(() => ((NotepadsCore)host.Core).IsClosing && !host.Page.IsEnabled,
                "The real close reaches its document-operation drain before the queued transfer is released.");
            Check(IsUnset(core) && !closing.IsCompleted,
                "The close guard's false is inherited and has no local core value before transfer admission.");
            release.TrySetResult();
            await held;
            Check(!await transfer.WaitAsync(TimeSpan.FromSeconds(15)) && sawClosing && !intent && !removal &&
                IsUnset(core) && editor.GetText() == text,
                "A real queued transfer declines removal during close without converting inherited false into a local disable. " +
                DescribeInput(host, editor, text));
            var enabled = events.AfterCoreChanged(true);
            await ChooseDialogAsync(closing, "CloseButton");
            Check(!await closing, "Cancel must keep the real source workspace open.");
            await events.WaitAsync(enabled, "Cancel's actual inherited enable callback reaches the surviving transfer source.");
            core.GetTextSelectionPosition(out var resumedStart, out var resumedEnd);
            events.Assert(editor.GetText() == text && resumedStart == selectionStart && resumedEnd == selectionEnd,
                $"Cancel preserves the exact dirty source and its pre-close selection [{selectionStart},{selectionEnd}]. " +
                DescribeInput(host, editor, text));
            editor.TypeText(resumedTyping);
            core.GetTextSelectionPosition(out var typedStart, out var typedEnd);
            events.Assert(host.Page.IsEnabled && IsUnset(core) && editor.CanChangeLanguage && editor.GetText() == expectedAfterTyping &&
                typedStart == selectionStart + resumedTyping.Length && typedEnd == typedStart,
                "The surviving source is editable after Cancel, with its original unset local intent and exact typing at the preserved selection. " +
                $"Pre-close selection=[{selectionStart},{selectionEnd}], expected typed caret={selectionStart + resumedTyping.Length}. " +
                DescribeInput(host, editor, expectedAfterTyping));
        }
        finally
        {
            release.TrySetResult();
            if (held != null) await held.WaitAsync(TimeSpan.FromSeconds(20));
            if (transfer != null) await transfer.WaitAsync(TimeSpan.FromSeconds(20));
            if (closing != null && !closing.IsCompleted) await ChooseDialogAsync(closing, "CloseButton");
            if (closing != null) await closing.WaitAsync(TimeSpan.FromSeconds(20));
            await host.Page.TestSnapshotSettingAsync(snapshots);
            await editor.TestStopFileChecksAsync();
        }
        log.AppendLine("PASS: InputOwnership.CloseTransfer — actual MainPage close drains an admitted declined transfer; Cancel restores inherited input and exact typing without a local false latch.");
    }

    private static async Task NestedDiffReloadAsync(FeatureTestHost host, StringBuilder log)
    {
        const string baseline = "saved baseline\r";
        var editor = await OpenAsync(host, "input-diff-reload.txt", Encoding.UTF8.GetBytes(baseline));
        var core = editor.TestNativeCore;
        core.ClearValue(Control.IsEnabledProperty);
        editor.ClearValue(Control.IsEnabledProperty);
        editor.TypeText("dirty");
        using var events = new EditorEnablementEvents(editor, log);
        try
        {
            await editor.OpenSideBySideDiffViewerAsync();
            Check(editor.Mode == TextEditorMode.DiffPreview && !core.IsInputEnabled && !core.TestInputGate.IsEnabled,
                "A real ready diff generation retains the hidden source input fence.");
            host.Page.IsEnabled = false;
            await editor.WithWindowMoveAsync(async (_, _) =>
            {
                await Task.Yield();
                Check(!editor.TestInputGate.IsEnabled && !core.IsInputEnabled && editor.Mode == TextEditorMode.DiffPreview,
                    "A real reserved move composes its outer/core fences with a ready diff under a disabled ancestor.");
            }, CancellationToken.None);
            Check(IsUnset(editor) && !core.IsInputEnabled && editor.Mode == TextEditorMode.DiffPreview,
                "Releasing the move restores outer local intent while the persistent diff still owns core disablement.");
            await editor.ReloadFromEditingFileAsync();
            Check(editor.Mode == TextEditorMode.Editing && IsUnset(core) && IsUnset(editor) && !core.IsEnabled &&
                editor.GetText() == baseline,
                "Reload, its document/native loads and diff retirement release all nested owners without caching ancestor false locally.");
            var enabled = events.AfterCoreChanged(true);
            host.Page.IsEnabled = true;
            await events.WaitAsync(enabled, "The nested diff/reload source receives the actual ancestor enable callback.");
            editor.TypeText("editable");
            Check(editor.CanChangeLanguage && editor.GetText().Contains("editable", StringComparison.Ordinal) && IsUnset(core),
                "Nested diff/reload preserves exact saved source and returns normal typing after ancestor re-enable.");
        }
        finally
        {
            host.Page.IsEnabled = true;
            editor.CloseSideBySideDiffViewer();
            await editor.TestStopFileChecksAsync();
        }
        log.AppendLine("PASS: InputOwnership.DiffReload — persistent diff, reserved move, reload and nested native loading share local disable ownership under a real MainPage ancestor.");
    }

    private static async Task NativeLoadAndIndentationAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "input-native-load.txt", "\tloaded\r"u8.ToArray());
        var core = editor.TestNativeCore;
        core.ClearValue(Control.IsEnabledProperty);
        using var events = new EditorEnablementEvents(editor, log);
        try
        {
            await events.SetOwnerEnabledAsync(host.Page, false, "The native load begins behind actual inherited MainPage disable callbacks.");
            // Use the real document operation so its native load and recovery
            // journal stay coordinated, including the preserved undo document.
            await editor.ReloadFromEditingFileAsync();
            Check(IsUnset(core) && !core.IsEnabled && core.GetText() == "\tloaded\r",
                "A real native load restores unset local intent while its ancestor remains disabled.");
            await events.SetOwnerEnabledAsync(host.Page, true, "Ancestor re-enable follows the actual native load lease release.");
            var replacementObserved = false;
            var previous = core.TestIndentationReplacementStarted;
            core.SetIndentationOverride(-1);
            core.TestIndentationReplacementObservationFailure = null;
            core.TestIndentationReplacementStarted = () => { replacementObserved = true; host.Page.IsEnabled = false; };
            try { await core.ConvertIndentationAsync(false, host.Core.DocumentOwnerId); }
            finally { core.TestIndentationReplacementStarted = previous; }
            Check(replacementObserved && core.TestIndentationReplacementObservationFailure == null && !host.Page.IsEnabled &&
                IsUnset(core) && core.GetText() == "    loaded\r",
                "An ancestor disabled during the real undoable native replacement cannot become the conversion's restored local value.");
            var enabled = events.AfterCoreChanged(true);
            host.Page.IsEnabled = true;
            await events.WaitAsync(enabled, "Actual enable follows indentation completion behind an ancestor guard.");
            editor.TypeText("typed");
            Check(editor.CanChangeLanguage && IsUnset(core) && core.GetText().Contains("typed", StringComparison.Ordinal),
                "The converted native document is still editable with its original local ownership.");
        }
        finally { host.Page.IsEnabled = true; await editor.TestStopFileChecksAsync(); }
        log.AppendLine("PASS: InputOwnership.NativeLoad — native content load and actual indentation replacement preserve ancestor ownership and resumed typing.");
    }

    private static string DescribeEnabledControl(Control control)
    {
        var local = control.ReadLocalValue(Control.IsEnabledProperty);
        var localValue = ReferenceEquals(local, DependencyProperty.UnsetValue) ? "Unset" : local?.ToString() ?? "null";
        var binding = control.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding;
        var bindingIdentity = binding == null ? "null" : $"{binding.GetType().FullName}#{RuntimeHelpers.GetHashCode(binding):X}";
        return $"control={control.GetType().FullName}#{RuntimeHelpers.GetHashCode(control):X}, effective={control.IsEnabled}, " +
            $"local={localValue}, localType={local?.GetType().FullName ?? "null"}, isUnset={ReferenceEquals(local, DependencyProperty.UnsetValue)}, " +
            $"binding={bindingIdentity}";
    }

    private static string DescribeLocalControls(FeatureTestHost host, TextEditor editor) =>
        "page=(" + DescribeEnabledControl(host.Page) + "), outer=(" + DescribeEnabledControl(editor) +
        "), core=(" + DescribeEnabledControl(editor.TestNativeCore) + ")";

    private static async Task PreserveLocalAndBindingAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "input-local-binding.txt", "binding source"u8.ToArray());
        var core = editor.TestNativeCore;
        using var events = new EditorEnablementEvents(editor, log);
        void Observe(string stage) => log.AppendLine("OBS: InputOwnership.LocalBinding " + stage + ": " + DescribeLocalControls(host, editor));
        async Task TraceMoveAsync(string phase, Action body)
        {
            var previous = ControlDisableState.TestBeforeLeaseAllocation;
            var acquisitions = 0;
            try
            {
                ControlDisableState.TestBeforeLeaseAllocation = control =>
                {
                    previous?.Invoke(control);
                    if (ReferenceEquals(control, editor) || ReferenceEquals(control, core))
                        Observe(phase + " before actual lease allocation/capture #" + ++acquisitions +
                            (ReferenceEquals(control, editor) ? " (outer)" : " (core)"));
                };
                Observe(phase + " before move; source order is outer acquire, then core acquire");
                await editor.WithWindowMoveAsync((_, _) =>
                {
                    Observe(phase + " inside move after both acquisitions");
                    body?.Invoke();
                    Observe(phase + " inside move before release");
                    return Task.CompletedTask;
                }, CancellationToken.None);
            }
            finally
            {
                ControlDisableState.TestBeforeLeaseAllocation = previous;
                Observe(phase + " after move return/unwind and both releases");
            }
        }
        foreach (var origin in new[] { true, false })
        {
            Observe("origin=" + origin + " before setting explicit locals");
            if (core.IsEnabled != origin) await events.SetCoreEnabledAsync(origin, "The explicit local origin reaches its actual core callback.");
            core.SetValue(Control.IsEnabledProperty, origin);
            Observe("origin=" + origin + " after core local set, before outer local set");
            editor.SetValue(Control.IsEnabledProperty, origin);
            Observe("origin=" + origin + " after both explicit local setters");
            await TraceMoveAsync("origin=" + origin, null);
            Check(core.ReadLocalValue(Control.IsEnabledProperty) is bool value && value == origin && core.IsEnabled == origin &&
                editor.ReadLocalValue(Control.IsEnabledProperty) is bool outer && outer == origin && editor.IsEnabled == origin,
                "A real move preserves both controls' explicit local bools, including an intentional false. Origin=" + origin +
                ". " + DescribeLocalControls(host, editor));
        }
        editor.ClearValue(Control.IsEnabledProperty);
        core.ClearValue(Control.IsEnabledProperty);
        await UntilAsync(() => core.IsEnabled, "Clearing the explicit test origin restores the control's inherited true state.");
        var source = new Button { IsEnabled = true };
        var binding = new Binding { Source = source, Path = new PropertyPath("IsEnabled"), Mode = BindingMode.OneWay };
        Observe("before installing live core binding");
        core.SetBinding(Control.IsEnabledProperty, binding);
        Observe("after installing live core binding; expected Binding#" + RuntimeHelpers.GetHashCode(binding).ToString("X"));
        try
        {
            await TraceMoveAsync("live binding", () =>
            {
                Check(source.IsEnabled, "Taking a disable lease must not write false into its binding source.");
                source.IsEnabled = false;
                Observe("live binding source set false inside move");
            });
            Check(ReferenceEquals(core.GetBindingExpression(Control.IsEnabledProperty)?.ParentBinding, binding) && !core.IsEnabled,
                "The move restores the original real Binding definition and evaluates its current false source. Expected Binding#" +
                RuntimeHelpers.GetHashCode(binding).ToString("X") + ". " + DescribeLocalControls(host, editor));
            var enabled = events.AfterCoreChanged(true);
            Observe("before restoring live binding source true");
            source.IsEnabled = true;
            Observe("immediately after restoring live binding source true");
            await events.WaitAsync(enabled, "The original binding still delivers source changes after the move.");
            editor.TypeText(" bound typing");
            Check(core.GetText().Contains("bound typing", StringComparison.Ordinal) && source.IsEnabled,
                "Restored binding identity remains live and supports normal input without mutating source intent.");
        }
        finally { core.ClearValue(Control.IsEnabledProperty); await editor.TestStopFileChecksAsync(); }
        log.AppendLine("PASS: InputOwnership.LocalBinding — actual operations retain explicit true/false values and restore a live original Binding definition rather than a boxed expression.");
    }

    private static async Task RetireDuringAcquisitionAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "input-retire-in-property.txt", "property callback source"u8.ToArray());
        var tab = host.Core.GetTab(editor);
        var core = editor.TestNativeCore;
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = false;
        var invoking = false;
        var synchronous = false;
        var bodyAfterRetirement = false;
        Exception callbackFailure = null;
        var gate = editor.TestInputGate;
        var registration = gate.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) =>
        {
            if (gate.IsEnabled || observed) return;
            observed = true;
            synchronous = invoking;
            try { editor.Dispose(); retired.TrySetResult(); }
            catch (Exception error) { callbackFailure = error; retired.TrySetException(error); }
        });
        Task moving = null;
        try
        {
            invoking = true;
            moving = editor.WithWindowMoveAsync(async (_, _) =>
            {
                bodyAfterRetirement = observed;
                // Keep the actual fence active until even a deferred property
                // callback can retire its owner. Inline delivery must reject
                // acquisition before this body can be entered at all.
                await retired.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }, CancellationToken.None);
            invoking = false;
            try { await moving.WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (ObjectDisposedException) when (observed && callbackFailure == null) { }
            catch (OperationCanceledException) when (observed && callbackFailure == null) { }
            await retired.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            Check(observed && callbackFailure == null && !bodyAfterRetirement &&
                IsUnset(editor) && IsUnset(core) && !editor.TestInputGate.IsEnabled && !core.TestInputGate.IsEnabled,
                "An actual dependency-property retirement returns no post-retirement operation admission and cannot be undone by late cleanup.");
            log.AppendLine("OBS: InputOwnership.PropertyRetirement actual callback was " + (synchronous ? "within the invoking UI call" : "deferred to a later UI turn") + ".");
        }
        finally
        {
            invoking = false;
            gate.UnregisterPropertyChangedCallback(Control.IsEnabledProperty, registration);
            editor.Dispose();
            retired.TrySetResult();
            if (moving != null)
            {
                try { await moving.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (ObjectDisposedException) { }
                catch (OperationCanceledException) { }
            }
            await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
            host.Core.DeleteTab(tab);
        }
        log.AppendLine("PASS: InputOwnership.PropertyRetirement — actual input property callbacks retire the owner during acquisition or its held operation, with exact timing reported separately.");
    }

    private static async Task TerminalMoveOwnershipAsync(FeatureTestHost host, StringBuilder log)
    {
        var editor = await OpenAsync(host, "input-retired-owner.txt", "retired text"u8.ToArray());
        var tab = host.Core.GetTab(editor);
        var core = editor.TestNativeCore;
        await editor.WithWindowMoveAsync(async (_, _) =>
        {
            editor.Dispose();
            await Task.Yield();
        }, CancellationToken.None);
        await editor.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(20));
        Check(IsUnset(editor) && IsUnset(core) && !editor.TestInputGate.IsEnabled && !core.TestInputGate.IsEnabled &&
            !editor.IsEditorEnabled() && !core.IsInputEnabled,
            "Terminal disposal retires both input owners before their admitted move leases unwind; no release re-enables either control.");
        host.Core.DeleteTab(tab);
        log.AppendLine("PASS: InputOwnership.Terminal — actual parent disposal wins over late reserved-move lease releases.");
    }
}
