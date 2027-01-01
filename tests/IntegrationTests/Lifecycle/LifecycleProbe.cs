// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Notepads;
using Notepads.Features.Preferences;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Views.MainPage;
using Notepads.Presentation.Workspace;
using NotepadsTestIsolation;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using WinRT;

namespace NotepadsIntegrationTests;

internal static class LifecycleProbe
{
    private static int _activations;
    private static bool _bound;
    private static bool _prepared;
    private static long _activationTicks;
    private static long _paintTicks;
    private static long _readyTicks;
    private static int _observation;
    private static TaskCompletionSource<bool> _pendingActivation;
    private static Task _presentation;
    private static NotepadsMainPage _page;
    private static readonly TaskCompletionSource<bool> FirstPaint = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string Root => ApplicationData.Current.LocalFolder.Path;
    private static string Stem => "lifecycle-" + Environment.ProcessId;

    internal static void Declined(string status)
    {
        _prepared = true;
        _activations++;
        Publish(status);
    }

    internal static void Activated(IActivatedEventArgs args)
    {
        _activationTicks = Stopwatch.GetTimestamp();
        _activations++;
        var prelaunch = args is LaunchActivatedEventArgs { PrelaunchActivated: true };
        _prepared |= prelaunch;
        if (!_bound)
        {
            _bound = true;
            Window.Current.Activated += (_, _) => BindPage();
            Application.Current.UnhandledException += (_, error) => Fail(error.Exception);
            var dispatcher = Window.Current.Dispatcher;
            _ = Task.Run(() => WatchCommandsAsync(dispatcher));
        }
        _ = Window.Current.Dispatcher.RunAsync(CoreDispatcherPriority.Low, async () =>
        {
            try
            {
                if (prelaunch) Publish("prelaunch");
                else
                {
                    BindPage();
                    var activatedFile = args.Kind == ActivationKind.File ?
                        args.As<IFileActivatedEventArgs>().Files.OfType<StorageFile>().LastOrDefault() : null;
                    if (args.Kind == ActivationKind.File && activatedFile == null)
                        throw new InvalidOperationException("The file activation probe requires a real incoming StorageFile.");
                    await ReadyAsync(activatedFile);
                    if (LifecycleProgram.Phase == "--lifecycle-seed") await SeedAsync();
                    Publish(LifecycleProgram.Phase == "--lifecycle-seed" ? "seeded" : "ready");
                }
            }
            catch (Exception error) { Fail(error); }
        });
    }

    private static void BindPage()
    {
        if (_page != null || Window.Current.Content is not Frame { Content: NotepadsMainPage page }) return;
        _page = page;
        _page.TestCore.EditorAttached += (_, tab) => ObserveEditor(tab);
        var current = _page.TestCore.GetSelectedTab();
        if (current?.ReadyEditor != null) ObserveEditor(current);
    }

    private static void ObserveEditor(WorkspaceTab tab)
    {
        var core = ((TextEditor)tab.ReadyEditor).TestNativeCore;
        core.Width = 1512;
        core.Height = 843;
        var view = (WinUIEditor.EditorBaseControl)((Grid)core.Content).Children[0];
        view.Editor.Painted += (_, _) =>
        {
            if (_paintTicks != 0 || !ReferenceEquals(_page.TestCore.GetSelectedTab(), tab)) return;
            _paintTicks = Stopwatch.GetTimestamp();
            if (((App)Application.Current).TestOwnsPrimaryWorkspace && LifecycleProgram.Phase != "--lifecycle-seed" && File.Exists(Path.Combine(Root, "lifecycle-fixture.txt")) &&
                (!view.IsViewportRestorePending && view.Editor.DocLineFromVisible(view.Editor.FirstVisibleLine) == 80))
                FirstPaint.TrySetResult(true);
            else if (!((App)Application.Current).TestOwnsPrimaryWorkspace || LifecycleProgram.Phase == "--lifecycle-seed" || !File.Exists(Path.Combine(Root, "lifecycle-fixture.txt")))
                FirstPaint.TrySetResult(true);
            else FirstPaint.TrySetException(new InvalidOperationException("The first paint did not restore the saved viewport."));
        };
    }

    private static async Task ReadyAsync(StorageFile activatedFile = null, Action onReadinessBlocked = null)
    {
        if (_page == null) throw new InvalidOperationException("A real activation did not create the workspace.");
        if (activatedFile != null)
        {
            // A previous document's first paint is already complete on reuse.
            // Observe the actual activation binding; never open/select it here.
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (_page.TestCore.GetSelectedReadyEditor()?.EditingFile?.IsEqual(activatedFile) != true)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("The file activation did not select its incoming StorageFile: " + activatedFile.Name);
                await Task.Delay(25);
            }
        }
        await FirstPaint.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await NextFrameAsync();
        // The first XAML render can precede the broker's visibility notification.
        // Observe presentation without activating the window from the test probe.
        var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void VisibilityChanged(object sender, VisibilityChangedEventArgs args)
        {
            if (args.Visible) visible.TrySetResult();
        }
        Window.Current.VisibilityChanged += VisibilityChanged;
        try
        {
            if (!Window.Current.Visible) await visible.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { Window.Current.VisibilityChanged -= VisibilityChanged; }
        // FirstPaint belongs to this process's first selected document. A reused
        // activation can bind its new editor before that editor's native paint
        // consumes viewport restoration; one XAML frame does not prove readiness.
        var readyDeadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var editor = _page.TestCore.GetSelectedReadyEditor() as TextEditor;
            var view = editor == null ? null : (WinUIEditor.EditorBaseControl)((Grid)editor.TestNativeCore.Content).Children[0];
            var matches = activatedFile == null || editor?.EditingFile?.IsEqual(activatedFile) == true;
            var enabled = editor?.TestNativeCore.IsEnabled == true;
            var readOnly = view?.Editor.ReadOnly ?? true;
            var viewportPending = view?.IsViewportRestorePending ?? true;
            // A moved tab can paint while ReceiveWindowMoveAsync still awaits
            // cleanup. Only the caller enables ordinary routing after it returns.
            var routingReady = ((App)Application.Current).TestRoutingReady;
            if (matches && enabled && !readOnly && !viewportPending && routingReady) break;
            if (DateTime.UtcNow > readyDeadline)
                throw new TimeoutException($"The selected native editor did not become ready: matchesIncoming={matches}, " +
                    $"enabled={enabled}, nativeReadOnly={readOnly}, viewportRestorePending={viewportPending}, routingReady={routingReady}, " +
                    $"selectedFile={editor?.EditingFile?.Name ?? "(untitled or absent)"}, incomingFile={activatedFile?.Name ?? "(none)"}.");
            onReadinessBlocked?.Invoke();
            await Task.Delay(25);
        }
        _readyTicks = Stopwatch.GetTimestamp();
        _page.TestController.StopSessionBackup();
    }

    private static async Task NextFrameAsync()
    {
        var frame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Rendering(object sender, object args) => frame.TrySetResult(true);
        CompositionTarget.Rendering += Rendering;
        try { await frame.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { CompositionTarget.Rendering -= Rendering; }
    }

    private static async Task VerifyReadySelectionWaitAsync()
    {
        if (!FirstPaint.Task.IsCompletedSuccessfully || _page.TestCore.GetSelectedReadyEditor() is not TextEditor editor)
            throw new InvalidOperationException("The readiness regression requires an already painted selected editor.");
        var view = (WinUIEditor.EditorBaseControl)((Grid)editor.TestNativeCore.Content).Children[0];
        var readOnly = view.Editor.ReadOnly;
        if (readOnly || view.IsViewportRestorePending)
            throw new InvalidOperationException("The readiness regression must start from an editable native document.");
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task readiness = null;
        try
        {
            view.Editor.ReadOnly = true;
            readiness = ReadyAsync(editor.EditingFile, () => blocked.TrySetResult());
            await Task.WhenAny(blocked.Task, readiness).WaitAsync(TimeSpan.FromSeconds(10));
            if (!blocked.Task.IsCompletedSuccessfully || readiness.IsCompleted)
                throw new InvalidOperationException("Readiness must observe the actual blocked native state before editing is released.",
                    readiness.Exception?.GetBaseException());
            view.Editor.ReadOnly = false;
            await readiness.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            view.Editor.ReadOnly = readOnly;
            if (readiness is { IsCompletedSuccessfully: false }) _ = ObserveReadinessAsync(readiness);
        }

        static async Task ObserveReadinessAsync(Task pending)
        {
            // ReadyAsync already owns bounded waits. Cleanup observes a late
            // failure without adding a second timeout or replacing the diagnosis.
            try { await pending.ConfigureAwait(false); }
            catch { }
        }
    }

    private static async Task SeedAsync()
    {
        var editor = _page.TestCore.GetSelectedReadyEditor();
        editor.TypeText(string.Concat(Enumerable.Repeat("prelaunch 中文 Ελληνικά 😀 " + new string('x', 256) + "\r", 170)));
        var metadata = editor.GetTextEditorStateMetaData();
        metadata.WrapWord = false;
        metadata.FontZoomFactor = 1;
        metadata.SelectionStartPosition = metadata.SelectionEndPosition = 40;
        metadata.FirstVisibleDocumentLine = 80;
        metadata.FirstVisibleSubLine = 0;
        editor.ResetEditorState(metadata);
        await Task.Yield();
        if (!await _page.TestController.SaveSessionAsync()) throw new InvalidOperationException("Could not save the fixture.");
        File.WriteAllText(Path.Combine(Root, "lifecycle-fixture.txt"), Hash(editor.GetText()));
    }

    private static async Task WatchCommandsAsync(CoreDispatcher dispatcher)
    {
        try
        {
            var path = Path.Combine(Root, Stem + "-command.txt");
            string previous = null;
            while (true)
            {
                string command = null;
                try { if (File.Exists(path)) command = File.ReadAllText(path); }
                catch (IOException) { }
                if (!string.IsNullOrEmpty(command) && command != previous)
                {
                    previous = command;
                    var separator = command.IndexOf(':');
                    var commandId = int.Parse(command.AsSpan(0, separator), System.Globalization.CultureInfo.InvariantCulture);
                    var action = command[(separator + 1)..];
                    var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    await dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                    {
                        try
                        {
                            if (action == "exit")
                            {
                                if (_page != null) await _page.TestDisposeWindowAsync();
                                TestApplicationData.ValidatePreservedFileGrants();
                                Publish("exiting", commandId: commandId);
                                await TestProcessLifetime.WaitForRetentionAsync(ApplicationData.Current.LocalFolder.Path);
                                _ = Task.Run(() => Environment.Exit(0));
                            }
                            else
                            {
                                if (action is "begin-activation" or "begin-late-activation")
                                {
                                    if (_pendingActivation != null) throw new InvalidOperationException("An activation is already pending.");
                                    _pendingActivation = new(TaskCreationOptions.RunContinuationsAsynchronously);
                                    _presentation = action == "begin-activation" ? App.TestPresentActivation(_pendingActivation.Task) :
                                        App.TestLatePresentation(_pendingActivation.Task);
                                }
                                if (action is "complete-activation" or "dispose-activation")
                                {
                                    if (_pendingActivation == null) throw new InvalidOperationException("There is no pending activation.");
                                    // Page shutdown settles its canceled activation queue successfully.
                                    if (action == "dispose-activation") await _page.TestDisposeWindowAsync();
                                    _pendingActivation.SetResult(true);
                                    await _presentation;
                                    _pendingActivation = null;
                                }
                                if (action == "new-window") ApplicationPreferences.AlwaysOpenNewWindow = true;
                                if (action == "reuse-window") ApplicationPreferences.AlwaysOpenNewWindow = false;
                                if (action == "clear-active") ApplicationSettingsStore.Remove(SettingsKey.ActiveInstanceIdStr);
                                if (action.StartsWith("stale-active-", StringComparison.Ordinal))
                                    ApplicationSettingsStore.Write(SettingsKey.ActiveInstanceIdStr, Guid.Parse(action.AsSpan("stale-active-".Length)).ToString());
                                if (action.StartsWith("focus", StringComparison.Ordinal)) Window.Current.Activate();
                                if (action == "verify-ready-selection") await VerifyReadySelectionWaitAsync();
                                await WindowMoveLifecycle.CommandAsync(_page, action);
                                await SessionSnapshotSettingLifecycle.CommandAsync(_page, action);
                                Publish(action, commandId: commandId);
                            }
                        }
                        catch (Exception error) { Fail(error); }
                        finally { completed.TrySetResult(true); }
                    });
                    await completed.Task;
                }
                await Task.Delay(25);
            }
        }
        catch (Exception error)
        {
            await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => Fail(error));
        }
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string SettingsFingerprint() => Hash(string.Join("\n", ApplicationData.Current.LocalSettings.Values
        .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value?.GetType().FullName + ":" +
            Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture))));

    private static void Publish(string status, string error = null, int commandId = 0)
    {
        var app = (App)Application.Current;
        using var process = Process.GetCurrentProcess();
        var editor = _page?.TestCore.GetSelectedReadyEditor() as TextEditor;
        var core = editor?.TestNativeCore;
        var result = new LifecycleObservation
        {
            Status = status, Error = error, ProcessId = process.Id, Activations = _activations, Prepared = _prepared,
            PresentationRequests = App.TestPresentationRequests,
            StartTicks = process.StartTime.ToUniversalTime().Ticks,
            CommandId = commandId, EntryTicks = LifecycleProgram.EntryTicks, IsolationReadyTicks = LifecycleProgram.IsolationReadyTicks,
            SettingsBefore = LifecycleProgram.SettingsBefore, SettingsAfter = SettingsFingerprint(),
            HasWorkspace = app.TestHasWorkspace, Primary = app.TestOwnsPrimaryWorkspace, Visible = Window.Current.Visible,
            ActiveInstance = ApplicationSettingsStore.Read(SettingsKey.ActiveInstanceIdStr) as string,
            Instance = app.TestInstanceKey, ClipboardFlushes = TestClipboard.FlushCount,
            RoutingReady = app.TestRoutingReady,
            PendingWindowMove = app.TestPendingWindowMove,
            SnapshotEnabled = ApplicationPreferences.IsSessionSnapshotEnabled,
            SnapshotBackupEnabled = _page?.TestSessionBackupEnabled ?? false,
            SnapshotRevision = ApplicationPreferences.CurrentSessionSnapshotSetting.Revision.ToString("N"),
            FirstPaintTicks = _paintTicks, ReadyTicks = _readyTicks, ActivationTicks = _activationTicks,
            PrivateBytes = process.PrivateMemorySize64, CpuMilliseconds = process.TotalProcessorTime.TotalMilliseconds,
            TextHash = editor == null ? null : Hash(editor.GetText()), Tabs = _page?.TestCore.GetTabCount() ?? 0,
            FirstVisibleLine = core?.FirstVisibleRow ?? -1, Width = core?.ActualWidth ?? 0, Height = core?.ActualHeight ?? 0,
            FontSize = core?.FontSize ?? 0,
            MoveVerified = WindowMoveLifecycle.Verified, MoveMilliseconds = WindowMoveLifecycle.MoveMilliseconds
        };
        var json = JsonSerializer.Serialize(result, LifecycleJsonContext.Default.LifecycleObservation);
        var receipt = Path.Combine(Root, $"{Stem}-{status}-{result.StartTicks:D19}-{++_observation:D4}.json");
        File.WriteAllText(receipt + ".tmp", json);
        File.Move(receipt + ".tmp", receipt);
    }

    private static void Fail(Exception error) => Publish("failed", error.ToString());
}

internal sealed class LifecycleObservation
{
    public string Status { get; set; }
    public string Error { get; set; }
    public int ProcessId { get; set; }
    public long StartTicks { get; set; }
    public int CommandId { get; set; }
    public long EntryTicks { get; set; }
    public long IsolationReadyTicks { get; set; }
    public string SettingsBefore { get; set; }
    public string SettingsAfter { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double FontSize { get; set; }
    public int Activations { get; set; }
    public int PresentationRequests { get; set; }
    public bool Prepared { get; set; }
    public bool HasWorkspace { get; set; }
    public bool Primary { get; set; }
    public bool Visible { get; set; }
    public string ActiveInstance { get; set; }
    public string Instance { get; set; }
    public int ClipboardFlushes { get; set; }
    public long ActivationTicks { get; set; }
    public long FirstPaintTicks { get; set; }
    public long ReadyTicks { get; set; }
    public long PrivateBytes { get; set; }
    public double CpuMilliseconds { get; set; }
    public string TextHash { get; set; }
    public bool RoutingReady { get; set; }
    public bool PendingWindowMove { get; set; }
    public bool SnapshotEnabled { get; set; }
    public bool SnapshotBackupEnabled { get; set; }
    public string SnapshotRevision { get; set; }
    public int Tabs { get; set; }
    public long FirstVisibleLine { get; set; }
    public bool MoveVerified { get; set; }
    public double MoveMilliseconds { get; set; }
}

internal sealed class LifecycleMoveEntry
{
    public int ProcessId { get; set; }
    public long StartTicks { get; set; }
    public string TransferId { get; set; }
}

[JsonSerializable(typeof(LifecycleObservation))]
[JsonSerializable(typeof(LifecycleMoveEntry))]
[JsonSerializable(typeof(System.Collections.Generic.List<WindowMoveCaptureSample>))]
internal partial class LifecycleJsonContext : JsonSerializerContext;
