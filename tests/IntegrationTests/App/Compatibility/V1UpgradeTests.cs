// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Notepads.Features.Documents.Contracts;
using Notepads.Features.Documents.IO;
using Notepads.Features.Documents.Text;
using Notepads.Features.Preferences;
using Notepads.Features.Sessions;
using Notepads.Features.Sessions.Contracts;
using Notepads.Features.Sessions.Recovery;
using Notepads.Features.Sessions.Storage;
using Notepads.Infrastructure.Settings;
using Notepads.Presentation.Controls.TextEditor;
using NotepadsEditorTests;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace NotepadsIntegrationTests;

internal sealed class V1UpgradeExpected
{
    public Guid Owner { get; set; }
    public Guid Selected { get; set; }
    public List<V1UpgradeRow> Rows { get; set; }
}

internal sealed class V1UpgradeRow
{
    public Guid Id { get; set; }
    public string Name { get; set; }
    public string Text { get; set; }
    public string SavedText { get; set; }
    public DocumentMetadata Metadata { get; set; }
    public string FilePath { get; set; }
    public string Token { get; set; }
}

[JsonSerializable(typeof(V1UpgradeExpected))]
internal sealed partial class V1UpgradeJson : JsonSerializerContext { }

internal static class V1UpgradeTests
{
    private static string Root => ApplicationData.Current.LocalFolder.Path;

    internal static async Task RunAsync(string phase, StringBuilder log)
    {
        var expected = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(Root, "v1-upgrade.expected.json")),
            V1UpgradeJson.Default.V1UpgradeExpected);
        Check(expected?.Rows?.Count == 12 && expected.Owner != Guid.Empty, "The real V1 producer did not supply its complete fixture.");
        Check((int)ApplicationSettingsStore.Read("EditorFontSizeInt") == 19 &&
            (int)ApplicationSettingsStore.Read("EditorDefaultTabIndentsInt") == 8 && ApplicationPreferences.EditorFontSize == 19,
            "The OS update or V2 preference initialization changed persisted V1 settings.");
        var prefix = SessionScopeData.GetSecondaryPrefix(expected.Owner);
        using var legacyIndex = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, SessionScopeData.GetManifestFileName(expected.Owner))));
        var expectedTabOffset = legacyIndex.RootElement.GetProperty("TabScrollViewerHorizontalOffset").GetDouble();
        var immutable = Directory.GetFiles(Path.Combine(Root, "V1Files"))
            .Concat(Directory.GetFiles(Path.Combine(Root, prefix + "BackupFiles")))
            .Append(Path.Combine(Root, SessionScopeData.GetManifestFileName(expected.Owner)))
            .ToDictionary(path => path, Hash);
        var host = new StackPanel();
        var oldContent = Window.Current.Content;
        var editors = new List<TextEditor>();
        Window.Current.Content = new ScrollViewer { Content = host };
        Window.Current.Activate();
        var faults = new AdoptionFault();
        var store = new RecoveryRecordStore(RecoveryRootStore.CreateStore().Paths.RootPath, faults);
        var service = SessionTestProtocol.CreateService(expected.Owner, store);
        Exception primaryFailure = null;
        try
        {
            await service.InitializeAuthorityAsync();
            if (phase == "--v1-upgrade-import") await VerifyRetryAsync(service, expected, log);
            using var plan = await service.DiscoverRecoveryAsync();
            Check(plan.Sources.Select(source => source.Id).SequenceEqual(expected.Rows.Select(row => row.Id)) &&
                plan.SelectedEditorId == expected.Selected && plan.TabScrollOffset == expectedTabOffset,
                "Migration/restart lost V1 tab order, selected identity or tab scroll offset.");
            var importing = phase == "--v1-upgrade-import";
            Check(plan.Sources.All(source => source.IsOwned != importing), "Legacy rows were lost or were imported again after restart.");
            using var capture = new SessionCapture { ExpectedStamp = plan.ExpectedStamp, SelectedEditorId = expected.Selected, TabScrollOffset = expectedTabOffset };
            for (var index = 0; index < expected.Rows.Count; index++)
            {
                var row = expected.Rows[index];
                var source = plan.Sources[index];
                using var prepared = await RecoveryDocumentPreparation.PrepareAsync(source, expected.Owner, new DocumentLoadOptions(), CancellationToken.None);
                Check(prepared != null && await prepared.SavedSnapshot.ReadTextAsync() == row.SavedText,
                    row.Name + ": saved baseline changed during migration/restart.");
                var editor = new TextEditor { Id = row.Id, DocumentOwnerId = expected.Owner, Height = 160 };
                editors.Add(editor);
                host.Children.Add(editor);
                if (prepared.Checkpoint != null)
                    await editor.RestoreV2Async(prepared.SavedSnapshot, prepared.RecoveryBaseline, prepared.Journal,
                        prepared.Checkpoint, prepared.EditingFile, prepared.Metadata, prepared.TextDirty);
                else if (prepared.InitializeFromFile)
                {
                    await editor.InitAsync(prepared.SavedSnapshot, prepared.EditingFile);
                    editor.ResetEditorState(prepared.Metadata);
                }
                else
                    await editor.RestoreAsync(prepared.SavedSnapshot, prepared.EditingFile, prepared.Metadata, prepared.RecoveryBaseline);
                editor.StopCheckingFileStatus();
                Check(editor.GetText() == row.Text, row.Name + ": exact V1 text was lost or changed.");
                var metadata = editor.GetTextEditorStateMetaData();
                Check(metadata.LastSavedEncoding == row.Metadata.LastSavedEncoding &&
                    metadata.LastSavedLineEnding == row.Metadata.LastSavedLineEnding &&
                    metadata.RequestedEncoding == row.Metadata.RequestedEncoding &&
                    metadata.RequestedLineEnding == row.Metadata.RequestedLineEnding &&
                    metadata.IsModified == row.Metadata.IsModified && metadata.WrapWord == row.Metadata.WrapWord &&
                    Math.Abs(metadata.FontZoomFactor - row.Metadata.FontZoomFactor) < 0.001 &&
                    metadata.SelectionStartPosition == row.Metadata.SelectionStartPosition &&
                    metadata.SelectionEndPosition == row.Metadata.SelectionEndPosition,
                    row.Name + ": migration/restart changed encoding, EOL, selection, wrap or zoom.");
                if (row.Token != null)
                {
                    var granted = await StorageApplicationPermissions.FutureAccessList.GetFileAsync(row.Token);
                    Check(editor.EditingFile != null && editor.EditingFile.IsEqual(granted), row.Name + ": V1 file grant no longer resolves to the same file.");
                }
                var document = new SessionDocumentCapture
                {
                    Id = row.Id, Source = source, FileAccessBinding = prepared.FileAccessBinding,
                    Recovery = editor.CaptureRecoveryState(), EditingFile = editor.EditingFile,
                    EditingFileName = editor.EditingFileName, EditingFilePath = editor.EditingFilePath
                };
                capture.Documents.Add(document);
                if (importing)
                {
                    if (index == 0)
                    {
                        faults.Enabled = true;
                        try
                        {
                            await service.PublishAdoptionAsync(document, plan.ExpectedStamp);
                            throw new InvalidOperationException("Injected adoption publication failure was silently accepted.");
                        }
                        catch (IOException) { }
                        finally { faults.Enabled = false; }
                        using var retry = await service.DiscoverRecoveryAsync();
                        Check(retry.Sources.Any(item => item.Id == row.Id && !item.IsOwned), "A failed adoption consumed the only V1 source.");
                    }
                    await service.PublishAdoptionAsync(document, plan.ExpectedStamp);
                }
            }
            Check((await service.SaveAsync(capture, CancellationToken.None)).Succeeded, "The complete migrated checkpoint did not commit.");
            await service.RunMaintenanceAsync(CancellationToken.None);
            using (await SessionRecoveryTransaction.EnterAsync())
            {
                var authority = await SessionRecoveryCatalog.ReadScopeAsync(expected.Owner);
                Check(authority.Decisions.Count(read => read.Record.Kind == RecoveryRecordKind.AdoptLegacy) == expected.Rows.Count,
                    "Migration/restart duplicated or omitted a durable legacy adoption.");
            }
            if (phase == "--v1-upgrade-save")
            {
                var output = await ApplicationData.Current.LocalFolder.CreateFolderAsync("V2SaveAs", CreationCollisionOption.FailIfExists);
                for (var index = 0; index < editors.Count; index++)
                {
                    var editor = editors[index];
                    var row = expected.Rows[index];
                    if (row.Name == "utf16-be")
                    {
                        try
                        {
                            await editor.SaveContentToFileAndUpdateEditorStateAsync(editor.EditingFile);
                            throw new InvalidOperationException("Migrated V1 state overwrote an externally changed file without confirmation.");
                        }
                        catch (DocumentSaveException error) when (error.Stage == DocumentSaveStage.Unverified) { }
                    }
                    // Independent of the V2 editor's encoding/EOL getters and its save codec.
                    var encoding = ExpectedEncoding(row.Name);
                    var separator = (row.Metadata.RequestedLineEnding ?? row.Metadata.LastSavedLineEnding) switch
                    { "CR" => "\r", "LF" => "\n", "CRLF" => "\r\n", _ => throw new InvalidDataException("Unknown V1 EOL.") };
                    var text = row.Text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", separator);
                    var expectedBytes = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
                    var target = await output.CreateFileAsync(row.Name + ".txt", CreationCollisionOption.FailIfExists);
                    var version = await editor.ReadPickedFileVersionAsync(target, CancellationToken.None);
                    await editor.SaveContentToFileAndUpdateEditorStateAsync(target, version);
                    Check(File.ReadAllBytes(target.Path).SequenceEqual(expectedBytes), row.Name + ": V2 Save As changed encoded bytes/BOM/EOL.");
                }
                log.AppendLine("PASS: V2 Save As preserves exact content, requested encoding, BOM and EOL for all real V1 documents.");
            }
            log.AppendLine("PASS: 12 real V1 RichEdit documents retain text, saved baseline, metadata, order, selection, settings and surviving grants; exactly one adoption per row.");
        }
        catch (Exception error)
        {
            primaryFailure = error;
            throw;
        }
        finally
        {
            var cleanupErrors = new List<Exception>();
            var disposals = new List<Task>();
            foreach (var editor in editors)
            {
                try
                {
                    editor.Dispose();
                    disposals.Add(editor.DisposalCompletion);
                }
                catch (Exception error) { cleanupErrors.Add(error); }
            }
            try { await Task.WhenAll(disposals); }
            catch (Exception error) { cleanupErrors.Add(error); }
            try { await service.DisposeAsync(); }
            catch (Exception error) { cleanupErrors.Add(error); }
            try { Window.Current.Content = oldContent; }
            catch (Exception error) { cleanupErrors.Add(error); }
            foreach (var entry in immutable)
            {
                try
                {
                    Check(File.Exists(entry.Key) && Hash(entry.Key) == entry.Value,
                        "V2 modified/deleted immutable V1 or external file: " + entry.Key);
                }
                catch (Exception error) { cleanupErrors.Add(error); }
            }
            if (cleanupErrors.Count != 0)
            {
                // Keep the original phase failure first, alongside every cleanup
                // and immutability failure, instead of replacing its evidence.
                if (primaryFailure != null) cleanupErrors.Insert(0, primaryFailure);
                throw new AggregateException("V1 upgrade cleanup or source preservation failed.", cleanupErrors);
            }
        }
        log.AppendLine("PASS: SHA-256 of every original V1 index, backup and external file is unchanged.");
    }

    private static async Task VerifyRetryAsync(SessionService service, V1UpgradeExpected expected, StringBuilder log)
    {
        using var plan = await service.DiscoverRecoveryAsync();
        var source = plan.Sources.Single(item => item.Id == expected.Rows[0].Id);
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try
            {
                using var rejected = await RecoveryDocumentPreparation.PrepareAsync(source, expected.Owner, new DocumentLoadOptions(), cancellation.Token);
                throw new InvalidOperationException("Cancelled migration unexpectedly succeeded.");
            }
            catch (OperationCanceledException) { }
        }
        var path = source.LegacyDescriptor.PendingBackupFilePath;
        var parked = path + ".temporarily-unavailable";
        File.Move(path, parked);
        try
        {
            try
            {
                using var rejected = await RecoveryDocumentPreparation.PrepareAsync(source, expected.Owner, new DocumentLoadOptions(), CancellationToken.None);
                throw new InvalidOperationException("Missing V1 backup unexpectedly succeeded.");
            }
            catch (Exception error) when (error is FileNotFoundException || error.HResult == unchecked((int)0x80070002)) { }
            using var retry = await service.DiscoverRecoveryAsync();
            Check(retry.Sources.Count == expected.Rows.Count && retry.Sources.All(item => !item.IsOwned),
                "Cancellation or missing backup consumed a V1 source before durable adoption.");
        }
        finally { File.Move(parked, path); }
        log.AppendLine("PASS: cancelled preparation, unavailable backup and retry preserve all unconsumed V1 sources.");
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static Encoding ExpectedEncoding(string name) => name switch
    {
        "utf8-draft" or "empty-pending" or "clean-file" => new UTF8Encoding(false),
        "utf8-bom" => new UTF8Encoding(true),
        "utf16-le" or "metadata-only" => new UnicodeEncoding(false, true),
        "utf16-be" => new UnicodeEncoding(true, true),
        "utf16-no-bom" => new UnicodeEncoding(false, false),
        "utf32" => new UTF32Encoding(false, true),
        "cp1251" => Encoding.GetEncoding(1251), "gbk" => Encoding.GetEncoding(936), "shift-jis" => Encoding.GetEncoding(932),
        _ => throw new InvalidDataException("Unknown V1 fixture.")
    };
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class AdoptionFault : IRecoveryStorageFaults
    {
        public bool Enabled;
        public void OnStep(RecoveryStorageStep step, RecoveryAddress address, string copy)
        {
            if (Enabled && step == RecoveryStorageStep.BeforeTemporaryWrite && address.Area.Kind == RecoveryAreaKind.Decisions)
                throw new IOException("Injected failure before V1 adoption write.");
        }
    }
}
