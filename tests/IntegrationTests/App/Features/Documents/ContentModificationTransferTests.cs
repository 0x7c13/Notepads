// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Storage;
using Notepads.Features.Sessions.Transfer;
using Notepads.Presentation.Controls.TextEditor;
using Notepads.Presentation.Workspace;
using Notepads.Presentation.Workspace.Activation;
using NotepadsIntegrationTests;
using Windows.Storage.AccessCache;
using static NotepadsWorkspaceTests.DocumentFeatureAssertions;
using static NotepadsWorkspaceTests.WorkspaceTestUI;

namespace NotepadsWorkspaceTests;

internal static class ContentModificationTransferTests
{
    private const string Original = "A\rΩ😀\0Z";

    internal static async Task RunAsync(StringBuilder log)
    {
        foreach (var settled in new[] { false, true }) await WindowMoveAsync(settled);
        await CancelledDragBackupAsync();
        await CancelledDragBackupAsync(expireCheckpoint: true);
        await CancelledDragBackupAsync(expireOffer: true);
        await DragReceiptAsync();
        await LiveReceiptPathAsync();
        log.AppendLine("PASS: pending/settled content equality survives new-window moves with original undo history; drag receipts retain frozen classification and reject changed content or save settings.");
    }

    private static async Task LiveReceiptPathAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var core = (NotepadsCore)host.Core;
        var editor = await OpenAsync(host, "receipt-before-rename.txt", Encoding.UTF8.GetBytes(Original));
        editor.TypeText("draft");
        var file = editor.EditingFile;
        using var initial = editor.CaptureRecoveryState();
        await initial.Checkpoint.FlushAsync();
        var descriptor = SessionDocumentStore.CaptureEditor(editor.Id, initial, file.Name, file.Path);
        var received = (TextEditor)await core.TestPrepareTransferredEditorAsync(descriptor, file);
        var tab = core.GetTab(editor);
        var operation = Guid.NewGuid();
        try
        {
            var oldPath = received.EditingFilePath;
            await file.RenameAsync("receipt-after-rename.txt");
            Check(received.EditingFilePath == oldPath && file.Path != oldPath,
                "The receipt fixture must retain an old editor path while the shared grant has refreshed.");
            var admission = core.TestBeginTabTransfer(operation, tab);
            Check(!admission.Cancel, "The renamed source must remain transferable.");
            var files = new Windows.ApplicationModel.DataTransfer.DataPackage();
            files.SetStorageItems(new[] { file }, readOnly: false);
            Check(TextEditorTransfer.ClassifyDrop(files.GetView()) == WorkspaceDropKind.StorageItems,
                "An ordinary file drop still opens the storage item.");
            var v1 = new Windows.ApplicationModel.DataTransfer.DataPackage();
            v1.SetStorageItems(new[] { file }, readOnly: false);
            v1.Properties.Add("NotepadsTextEditorMetaData", "{}");
            v1.Properties.Add("NotepadsTextEditorPendingContent", "unsaved");
            v1.Properties.Add("NotepadsInstanceId", Guid.NewGuid().ToString());
            Check(TextEditorTransfer.ClassifyDrop(v1.GetView()) == WorkspaceDropKind.Reject,
                "A Store V1 tab must not silently open the older content on disk.");
            var legacy = new Windows.ApplicationModel.DataTransfer.DataPackage();
            legacy.SetData("Notepads.DocumentTransfer.v5", "legacy");
            legacy.SetStorageItems(new[] { file }, readOnly: false);
            Check(TextEditorTransfer.ClassifyDrop(legacy.GetView()) == WorkspaceDropKind.Reject,
                "A v5 tab with a storage item must not fall through to an ordinary file drop.");
            var view = admission.Data.GetView();
            Check(TextEditorTransfer.ClassifyDrop(view) == WorkspaceDropKind.Tab &&
                !view.Contains("Notepads.DocumentTransfer.v5") &&
                !view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems),
                "A file-backed tab must not advertise a legacy move or an ordinary file drop.");
            var serialized = (string)await admission.Data.GetView().GetDataAsync(TextEditorTransfer.DataFormat);
            var token = JsonSerializer.Deserialize(serialized, SessionJsonContext.Default.TransferToken);
            TextEditorSessionDataV2 frozen;
            using (await SessionRecoveryTransaction.EnterAsync()) frozen = await TransferRootReader.ReadSourceTransferAsync(token);
            Check((await NotepadsCore.ResolveTransferFileAsync(frozen)).IsEqual(file),
                "The receiver must resolve the file from the published package-local grant.");
            var stamp = new RecoveryStamp { ScopeId = token.SourceOwnerId, EpochId = token.SourceEpochId };
            await core.TestProtectTransferredEditorAsync(received, token, stamp, frozen);
            using (await SessionRecoveryTransaction.EnterAsync())
            {
                var receipt = await TransferRootReader.ReadReceiptAsync(token);
                Check(receipt.Record.Editor.EditingFilePath == file.Path &&
                    receipt.Record.Editor.EditingFileName == file.Name,
                    "Receipt association must use the same live grant for its name and path.");
            }
        }
        finally
        {
            core.TestEndTabTransfer(operation, tab);
            await core.DiscardUnattachedEditorAsync(received);
        }
    }

    private static void ReplaceFirst(TextEditor editor, string value)
    {
        editor.TestNativeCore.SetTextSelectionPosition(0, 1);
        editor.TypeText(value);
    }

    private static async Task WindowMoveAsync(bool settled)
    {
        await using var source = await FeatureTestHost.CreateAsync();
        var editor = await OpenAsync(source, "equal-window.txt", Encoding.UTF8.GetBytes(Original));
        if (settled)
        {
            var sourceController = source.Page.TestController;
            var enabled = sourceController.IsBackupEnabled;
            sourceController.IsBackupEnabled = true;
            try { Check(await sourceController.SaveSessionAsync(), "Save a file-backed source checkpoint before the move."); }
            finally { sourceController.IsBackupEnabled = enabled; }
        }
        var tab = source.Core.GetTab(editor);
        source.Core.OpenTextEditor(await source.Core.CreateNewTextEditorAsync("remaining source tab"));
        ReplaceFirst(editor, "B");
        ReplaceFirst(editor, "A");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.TestComparisonPause = _ => { entered.TrySetResult(); return release.Task; };
        if (settled) release.TrySetResult();
        var comparison = editor.TestCompareContentAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (settled) await comparison;
        Check(editor.IsModified != settled && editor.TestNativeCore.IsDocumentModified,
            "The move starts with the intended pending/settled classification and a non-savepoint undo position.");
        FeatureTestHost receiver = null;
        TransferToken token = null;
        TestLauncher.DataLaunch = async (_, _, data) =>
        {
            token = JsonSerializer.Deserialize((string)data[WindowMoveActivation.DataKey], SessionJsonContext.Default.TransferToken);
            using (await SessionRecoveryTransaction.EnterAsync())
            {
                var frozen = await TransferRootReader.ReadSourceTransferAsync(token);
                Check(frozen.TextDirty != settled && frozen.StateMetaData.IsModified != settled,
                    "The source offer retains the classification at capture, before the pending comparison completes.");
            }
            release.TrySetResult();
            receiver = await FeatureTestHost.CreateAsync(token);
            return true;
        };
        try
        {
            if (settled) SessionDocumentStore.TestDeniedFileAccessEditor = editor.Id;
            try
            {
                Check(await source.Core.MoveTabToNewWindowAsync(tab).WaitAsync(TimeSpan.FromSeconds(40)),
                    "A move reuses any source checkpoint grant and preserves pending or settled comparison state.");
            }
            finally { SessionDocumentStore.TestDeniedFileAccessEditor = null; }
            Check(!source.Core.ContainsTab(tab), "A verified content-equivalent move retires the source.");
            var received = (TextEditor)receiver.Core.GetSelectedReadyEditor();
            await received.TestCompareContentAsync();
            Check(received.GetText() == Original && !received.IsModified && received.TestNativeCore.IsDocumentModified,
                "The receiver independently proves equality without relocating the undo save point.");
            received.TestNativeCore.Undo();
            Check(received.GetText()[0] == 'B' && received.IsModified, "Transferred undo restores the intermediate dirty edit.");
            if (settled)
            {
                string grant;
                using (await SessionRecoveryTransaction.EnterAsync())
                    grant = (await TransferRootReader.ReadReceiptAsync(token)).Record.Editor.EditingFileFutureAccessToken;
                var controller = receiver.Page.TestController;
                var enabled = controller.IsBackupEnabled;
                controller.IsBackupEnabled = true;
                SessionDocumentStore.TestDeniedFileAccessEditor = received.Id;
                try
                {
                    // Simulate a temporarily unresolvable grant during the first backup.
                    // Only the receiver's own fixture entry is removed and restored.
                    Check(grant != null, "The receiver must have its own file grant.");
                    var access = StorageApplicationPermissions.FutureAccessList;
                    access.Remove(grant);
                    try { Check(await controller.SaveSessionAsync(), "Publish the receiver's first checkpoint while offline."); }
                    finally { access.AddOrReplace(grant, received.EditingFile); }
                    using var plan = await receiver.Page.TestDiscoverRecoveryAsync();
                    Check(plan.Sources.Count == 1 && plan.Sources[0].Id == received.Id &&
                        plan.Sources[0].Metadata.IsModified && plan.Sources[0].EditingFileFutureAccessToken == grant &&
                        (await plan.Sources[0].ResolveEditingFileAsync())?.IsEqual(received.EditingFile) == true,
                        "The new dirty checkpoint must retain the receipt's grant when another registration would fail.");
                }
                finally
                {
                    SessionDocumentStore.TestDeniedFileAccessEditor = null;
                    controller.IsBackupEnabled = enabled;
                }
            }
            received.TestNativeCore.Undo();
            Check(received.GetText() == Original && !received.IsModified && !received.TestNativeCore.IsDocumentModified,
                "Transferred undo still reaches the original native save point.");
        }
        finally
        {
            release.TrySetResult();
            await comparison;
            if (receiver != null) await receiver.DisposeAsync();
        }
    }

    private static async Task CancelledDragBackupAsync(bool expireCheckpoint = false, bool expireOffer = false)
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var core = (NotepadsCore)host.Core;
        var editor = await OpenAsync(host, "cancelled-drag.txt", Encoding.UTF8.GetBytes(Original));
        var controller = host.Page.TestController;
        var enabled = controller.IsBackupEnabled;
        var access = StorageApplicationPermissions.FutureAccessList;
        if (expireCheckpoint)
        {
            controller.IsBackupEnabled = true;
            try { Check(await controller.SaveSessionAsync(), "Save a checkpoint before the cancelled drag."); }
            finally { controller.IsBackupEnabled = enabled; }
            using var previous = await host.Page.TestDiscoverRecoveryAsync();
            var oldGrant = previous.Sources.Single(item => item.Id == editor.Id).EditingFileFutureAccessToken;
            Check(oldGrant != null, "The checkpoint must retain the fixture file.");
            access.Remove(oldGrant);
        }
        var tab = core.GetTab(editor);
        var operation = Guid.NewGuid();
        var admission = core.TestBeginTabTransfer(operation, tab);
        string grant;
        try
        {
            var data = (string)await admission.Data.GetView().GetDataAsync(TextEditorTransfer.DataFormat);
            var token = JsonSerializer.Deserialize(data, SessionJsonContext.Default.TransferToken);
            using (await SessionRecoveryTransaction.EnterAsync())
                grant = (await TransferRootReader.ReadSourceTransferAsync(token)).EditingFileFutureAccessToken;
        }
        finally { core.TestEndTabTransfer(operation, tab); }
        await UntilAsync(() => core.TestTabTransferOperation(tab) == null, "Cancelled drag releases the source.");
        Check(grant != null && access.ContainsItem(grant), "The offer must have a live file grant.");
        if (expireOffer) access.Remove(grant);
        editor.TypeText("after cancellation");
        controller.IsBackupEnabled = true;
        if (!expireOffer) SessionDocumentStore.TestDeniedFileAccessEditor = editor.Id;
        try
        {
            Check(await controller.SaveSessionAsync(), "Back up the edited source after cancellation.");
            using var plan = await host.Page.TestDiscoverRecoveryAsync();
            var saved = plan.Sources.Single(item => item.Id == editor.Id);
            Check(saved.Metadata.IsModified && saved.EditingFileFutureAccessToken != null &&
                (saved.EditingFileFutureAccessToken != grant) == expireOffer &&
                (await saved.ResolveEditingFileAsync())?.IsEqual(editor.EditingFile) == true,
                "A newer source checkpoint must retain the cancelled offer's file association.");
        }
        finally
        {
            SessionDocumentStore.TestDeniedFileAccessEditor = null;
            controller.IsBackupEnabled = enabled;
        }
    }

    private static async Task DragReceiptAsync()
    {
        await using var host = await FeatureTestHost.CreateAsync();
        var core = (NotepadsCore)host.Core;
        var editor = await OpenAsync(host, "equal-drag.txt", Encoding.UTF8.GetBytes(Original));
        ReplaceFirst(editor, "B");
        ReplaceFirst(editor, "A");
        var tab = core.GetTab(editor);
        var operation = Guid.NewGuid();
        var admission = core.TestBeginTabTransfer(operation, tab); // Synchronous capture, before debounce.
        Check(!admission.Cancel && editor.IsModified, "Drag captures a still-pending equality decision.");
        try
        {
            var serialized = (string)await admission.Data.GetView().GetDataAsync(TextEditorTransfer.DataFormat);
            var token = JsonSerializer.Deserialize(serialized, SessionJsonContext.Default.TransferToken);
            TextEditorSessionDataV2 frozen;
            using (await SessionRecoveryTransaction.EnterAsync()) frozen = await TransferRootReader.ReadSourceTransferAsync(token);
            var stamp = new RecoveryStamp { ScopeId = token.SourceOwnerId, EpochId = token.SourceEpochId };
            Check(frozen.TextDirty && frozen.StateMetaData.IsModified, "The drag offer stores its conservative source classification.");
            var grant = frozen.EditingFileFutureAccessToken;
            frozen.EditingFileFutureAccessToken = null;
            var denied = false;
            try { await NotepadsCore.ResolveTransferFileAsync(frozen); }
            catch (IOException) { denied = true; }
            finally { frozen.EditingFileFutureAccessToken = grant; }
            Check(denied && core.ContainsTab(tab) && !await TransferRecoveryStore.HasReceiptAsync(token),
                "A missing source permission cannot authorize removal of the original tab.");
            var resolved = await NotepadsCore.ResolveTransferFileAsync(frozen);
            var rejectedOffer = Guid.NewGuid();
            denied = false;
            SessionDocumentStore.TestDeniedFileAccessEditor = frozen.Id;
            try
            {
                await TransferRecoveryStore.CreateSourceTransferAsync(rejectedOffer, token.SourceInstanceId,
                    Guid.NewGuid(), frozen, resolved, stamp);
            }
            catch (IOException) { denied = true; }
            finally { SessionDocumentStore.TestDeniedFileAccessEditor = null; }
            var missing = false;
            using (await SessionRecoveryTransaction.EnterAsync())
            {
                try { await RecoveryRootStore.ReadTransferAsync(rejectedOffer, RecoveryRecordKind.TransferOffer); }
                catch (FileNotFoundException) { missing = true; }
            }
            Check(denied && missing && core.ContainsTab(tab) && (await NotepadsCore.ResolveTransferFileAsync(frozen)).IsEqual(resolved),
                "Refused source access cannot publish an unbound offer over the existing file grant.");
            var received = (TextEditor)await core.TestPrepareTransferredEditorAsync(frozen, resolved);
            try
            {
                await received.TestCompareContentAsync();
                Check(!received.IsModified, "Target equality completes before receipt publication in this regression fixture.");
                denied = false;
                SessionDocumentStore.TestDeniedFileAccessEditor = received.Id;
                try { await core.TestProtectTransferredEditorAsync(received, token, stamp, frozen); }
                catch (IOException) { denied = true; }
                finally { SessionDocumentStore.TestDeniedFileAccessEditor = null; }
                Check(denied && !await TransferRecoveryStore.HasReceiptAsync(token) && core.ContainsTab(tab),
                    "A refused target grant must leave the source open without a receipt.");
                await core.TestProtectTransferredEditorAsync(received, token, stamp, frozen);
                Check(!received.IsModified && await TransferRecoveryStore.HasReceiptAsync(token),
                    "Receipt publication preserves both the frozen offer and the receiver's independent live state.");
                using (await SessionRecoveryTransaction.EnterAsync())
                {
                    var receipt = await TransferRootReader.ReadReceiptAsync(token);
                    Check(receipt.Record.Editor.TextDirty && receipt.Record.Editor.StateMetaData.IsModified,
                        "The durable receipt acknowledges the conservative source flags.");
                }
            }
            finally { await core.DiscardUnattachedEditorAsync(received); }

            foreach (var changeText in new[] { true, false })
            {
                var invalid = (TextEditor)await core.TestPrepareTransferredEditorAsync(frozen, editor.EditingFile);
                try
                {
                    if (changeText) ReplaceFirst(invalid, "B");
                    else invalid.TryChangeEncoding(Encoding.Unicode);
                    bool rejected = false;
                    try { await core.TestProtectTransferredEditorAsync(invalid, token, stamp, frozen); }
                    catch (InvalidDataException error)
                    {
                        rejected = error.Message == "The transfer target is not an independent, equivalent recovery generation.";
                    }
                    Check(rejected, "Frozen classification cannot authorize different target content or encoding settings.");
                }
                finally { await core.DiscardUnattachedEditorAsync(invalid); }
            }
        }
        finally
        {
            core.TestEndTabTransfer(operation, tab);
            await UntilAsync(() => core.TestTabTransferOperation(tab) == null, "The fixture's drag reservation retires.");
        }
    }
}
