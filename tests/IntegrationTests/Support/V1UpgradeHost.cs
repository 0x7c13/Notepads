// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

// Compiled only into the fetched V1 application by Test-V1Upgrade.ps1.
// Its real RichEdit controls, SessionManager, serializer and file writer produce the fixture.
namespace Notepads
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Notepads.Controls;
    using Notepads.Core;
    using Notepads.Models;
    using Notepads.Services;
    using Notepads.Utilities;
    using Windows.ApplicationModel;
    using Windows.ApplicationModel.Activation;
    using Windows.Storage;
    using Windows.UI.Xaml;

    internal sealed class UpgradeData
    {
        public static UpgradeData Current { get; private set; }
        public static Guid RunId { get; private set; }
        public StorageFolder LocalFolder { get; private set; }
        public ApplicationDataContainer LocalSettings { get; private set; }
        public StorageFolder TemporaryFolder { get { return LocalFolder; } }

        public static void Configure(IActivatedEventArgs activation)
        {
            var launch = activation as LaunchActivatedEventArgs;
            var parts = (launch == null ? "" : launch.Arguments).Split(' ');
            Guid run;
            if (!Package.Current.Id.Name.StartsWith("Notepads.Upgrade.Tests.", StringComparison.Ordinal) ||
                parts.Length != 3 || parts[0] != "--test-run" || parts[2] != "--v1-upgrade-seed" ||
                !Guid.TryParseExact(parts[1], "N", out run) || run == Guid.Empty)
                throw new InvalidOperationException("V1 upgrade host requires its unique test identity and explicit run ID.");
            RunId = run;
            Current = Task.Run(async () =>
            {
                var actual = Windows.Storage.ApplicationData.Current;
                var workspace = await actual.LocalFolder.CreateFolderAsync("WorkspaceTests", CreationCollisionOption.OpenIfExists);
                return new UpgradeData
                {
                    LocalFolder = await workspace.CreateFolderAsync(run.ToString("N"), CreationCollisionOption.FailIfExists),
                    LocalSettings = actual.LocalSettings.CreateContainer("IntegrationTests-" + run.ToString("N"), ApplicationDataCreateDisposition.Always)
                };
            }).GetAwaiter().GetResult();
            App.ApplicationName = Package.Current.Id.Name;
        }
    }

    internal static class UpgradeSettings
    {
        public static object Read(string key)
        {
            object value;
            return UpgradeData.Current.LocalSettings.Values.TryGetValue(key, out value) ? value : null;
        }
        public static void Write(string key, object value)
        {
            if (value == null) UpgradeData.Current.LocalSettings.Values.Remove(key);
            else UpgradeData.Current.LocalSettings.Values[key] = value;
        }
        public static bool Remove(string key) { return UpgradeData.Current.LocalSettings.Values.Remove(key); }
    }

    public sealed class UpgradeExpected
    {
        public Guid Owner { get; set; }
        public Guid Selected { get; set; }
        public List<UpgradeExpectedRow> Rows { get; set; } = new List<UpgradeExpectedRow>();
    }

    public sealed class UpgradeExpectedRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Text { get; set; }
        public string SavedText { get; set; }
        public Controls.TextEditor.TextEditorStateMetaData Metadata { get; set; }
        public string FilePath { get; set; }
        public string Token { get; set; }
    }

    internal static class UpgradeFixture
    {
        public static async Task RunAsync()
        {
            var root = UpgradeData.Current.LocalFolder;
            var stage = "settings";
            try
            {
                // Use real persisted V1 settings; V2 opens this same container after the OS update.
                UpgradeData.Current.LocalSettings.Values["EditorFontSizeInt"] = 19;
                UpgradeData.Current.LocalSettings.Values["EditorDefaultTabIndentsInt"] = 8;
                UpgradeData.Current.LocalSettings.Values["EditorEnableSessionBackupAndRestoreBool"] = true;
                ThemeSettingsService.Initialize();
                AppSettingsService.Initialize();
                var sets = new SetsView();
                var core = new NotepadsCore(sets, null, Window.Current.Dispatcher);
                Window.Current.Content = sets;
                Window.Current.Activate();
                var editors = new List<Controls.TextEditor.ITextEditor>();
                var cases = new[]
                {
                    new { Name = "utf8-draft", Encoding = (Encoding)new UTF8Encoding(false), Text = "草稿 العربية e\u0301 😀\r第二行\r", File = false, Dirty = true },
                    new { Name = "utf8-bom", Encoding = (Encoding)new UTF8Encoding(true), Text = "BOM 世界 Ω😀\r\r末行", File = true, Dirty = true },
                    new { Name = "utf16-le", Encoding = (Encoding)new UnicodeEncoding(false, true), Text = "LE 日本語 𐐷\r行", File = true, Dirty = true },
                    new { Name = "utf16-be", Encoding = (Encoding)new UnicodeEncoding(true, true), Text = "BE Україна 😀\r行", File = true, Dirty = true },
                    new { Name = "utf16-no-bom", Encoding = (Encoding)new UnicodeEncoding(false, false), Text = "无 BOM 世界 Ω\r行", File = true, Dirty = true },
                    new { Name = "utf32", Encoding = (Encoding)new UTF32Encoding(false, true), Text = "UTF32 😀𐐷\r行", File = true, Dirty = true },
                    new { Name = "cp1251", Encoding = Encoding.GetEncoding(1251), Text = "Привет Україна\rстрока", File = true, Dirty = true },
                    new { Name = "gbk", Encoding = Encoding.GetEncoding(936), Text = "中文简体\r第二行", File = true, Dirty = true },
                    new { Name = "shift-jis", Encoding = Encoding.GetEncoding(932), Text = "日本語\r次の行", File = true, Dirty = true },
                    new { Name = "empty-pending", Encoding = (Encoding)new UTF8Encoding(false), Text = "", File = true, Dirty = true },
                    new { Name = "metadata-only", Encoding = (Encoding)new UTF8Encoding(false), Text = "same content\r", File = true, Dirty = true },
                    new { Name = "clean-file", Encoding = (Encoding)new UTF8Encoding(false), Text = "clean untouched 世界\r", File = true, Dirty = false }
                };
                var files = await root.CreateFolderAsync("V1Files", CreationCollisionOption.FailIfExists);
                for (var index = 0; index < cases.Length; index++)
                {
                    stage = "document " + index;
                    var item = cases[index];
                    var saved = index == 10 || !item.Dirty ? item.Text : "saved " + item.Name + "\r";
                    var ending = (LineEnding)(index % 3);
                    StorageFile file = null;
                    if (item.File)
                    {
                        file = await files.CreateFileAsync(item.Name + ".txt", CreationCollisionOption.FailIfExists);
                        await FileSystemUtility.WriteTextToFileAsync(file, LineEndingUtility.ApplyLineEnding(saved, ending), item.Encoding);
                    }
                    var editor = core.CreateTextEditor(Guid.NewGuid(),
                        new TextFile(item.File ? saved : "", item.Encoding, ending), file, item.Name + ".txt", item.Dirty);
                    core.OpenTextEditor(editor);
                    var state = editor.GetTextEditorStateMetaData();
                    state.FontZoomFactor = 1.25;
                    state.WrapWord = index % 2 == 0;
                    state.SelectionStartPosition = 0;
                    state.SelectionEndPosition = Math.Min(2, item.Text.Length);
                    if (index == 10) { state.RequestedEncoding = "UTF-16 LE BOM"; state.RequestedLineEnding = "LF"; }
                    editor.ResetEditorState(state, item.Text);
                    editors.Add(editor);
                }
                stage = "select and checkpoint";
                if (core.GetAllTextEditors().Length != cases.Length) throw new InvalidOperationException("V1 did not retain the full live document roster.");
                core.SwitchTo(editors[3]);
                var prefix = "Secondary-" + UpgradeData.RunId.ToString("N") + "-";
                using (var manager = new SessionManager(core, prefix + "BackupFiles", prefix + "NotepadsSessionData.json"))
                {
                    manager.IsBackupEnabled = true;
                    await manager.SaveSessionAsync();
                }
                stage = "read V1 checkpoint";
                var manifest = await root.GetFileAsync(prefix + "NotepadsSessionData.json");
                var serialized = await FileIO.ReadTextAsync(manifest);
                var roster = JsonSerializer.Deserialize<Core.SessionDataModels.NotepadsSessionDataV1>(serialized);
                if (roster.TextEditors.Count != cases.Length) throw new InvalidOperationException("V1 failed to persist its complete roster.");
                var expected = new UpgradeExpected
                {
                    Owner = UpgradeData.RunId, Selected = roster.SelectedTextEditor
                };
                for (var index = 0; index < editors.Count; index++)
                {
                    var editor = editors[index];
                    expected.Rows.Add(new UpgradeExpectedRow
                    {
                        Id = editor.Id, Name = cases[index].Name, Text = editor.GetText(), SavedText = editor.LastSavedSnapshot.Content,
                        Metadata = editor.GetTextEditorStateMetaData(), FilePath = editor.EditingFilePath,
                        Token = editor.EditingFile == null ? null : editor.Id.ToString("N")
                    });
                }
                var expectedJson = JsonSerializer.Serialize(expected, new JsonSerializerOptions { WriteIndented = true });
                if (JsonSerializer.Deserialize<UpgradeExpected>(expectedJson).Rows.Count != cases.Length)
                    throw new InvalidOperationException("V1 test expectation serialization lost document rows.");
                await FileIO.WriteTextAsync(await root.CreateFileAsync("v1-upgrade.expected.json", CreationCollisionOption.FailIfExists),
                    expectedJson);
                // A renamed file checks the surviving V1 FutureAccessList grant rather than its stale path hint.
                await editors[1].EditingFile.RenameAsync("renamed-after-v1-checkpoint.txt");
                await FileIO.WriteTextAsync(await root.CreateFileAsync("v1-upgrade.ready", CreationCollisionOption.FailIfExists),
                    "PASS: released V1 SessionManager persisted 12 real RichEdit documents and grants.");
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (!System.IO.File.Exists(System.IO.Path.Combine(root.Path, "v1-upgrade.exit")))
                {
                    if (DateTime.UtcNow >= deadline) throw new TimeoutException("The runner did not retain the V1 producer.");
                    await Task.Delay(50);
                }
            }
            catch (Exception error)
            {
                await FileIO.WriteTextAsync(await root.CreateFileAsync("v1-upgrade.failed", CreationCollisionOption.ReplaceExisting), stage + ": " + error);
            }
            Application.Current.Exit();
        }
    }
}
