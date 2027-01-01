using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static LauncherVI.AiChatDrawerPane;

namespace LauncherVI.Engine
{
    internal static partial class LauncherSaves
    {
        // Every thread of the isolated WinUI host uses its disposable player directory.
        static partial void UseCnfFixture(ref string path) =>
            path = Path.Combine(LauncherVI.Program.Root, "cnf", "GameSave", CnfPlayer);
    }
}

namespace LauncherVI
{
    public sealed partial class LauncherRepositoryPane
    {
        private async Task CheckCnfSavesAsync(TcpListener server, Func<string, Task<ContentDialog>> wait,
            Func<Button, string, bool, Task> respond)
        {
            const string repo = "recklessfish/cnf-v2";
            const string service = "scid-fixture";
            var settings = _access.Current;
            settings.Ui.SelectedRepo = repo;
            string player = LauncherSaves.CnfSavesDir;
            if (player != Path.Combine(Program.Root, "cnf", "GameSave", "000900002C4E0001"))
                throw new InvalidOperationException("Expected the isolated CNF player directory.");
            string slot = LauncherSaves.SaveFolderSlotId(15);
            string dir = Directory.CreateDirectory(Path.Combine(player, service, slot[9..], "v1")).FullName;
            string data = Path.Combine(dir, "1");
            File.WriteAllBytes(Path.Combine(dir, "0"), [.. new byte[0x24], .. Encoding.Unicode.GetBytes("Native (71%)\0")]);
            File.WriteAllText(data, "ASAV fixture");
            using (var manifest = new BinaryWriter(File.Create(Path.Combine(dir, "manifest"))))
            {
                void WriteName(string name)
                {
                    var bytes = Encoding.UTF8.GetBytes(name);
                    manifest.Write(bytes.Length);
                    manifest.Write(bytes);
                }
                WriteName(slot[..8]);
                WriteName(slot[..8]);
                manifest.Write(2);
                WriteName("Save Game Header");
                WriteName("Save Game Data");
            }
            RefreshSaves();
            await Until(() => SaveRowsCurrent && !_readingSlots && _saveCards is [{ IsAutosave: true }],
                "isolated CNF autosave");
            Press(_saveCards.Single().Card);
            await Until(() => SaveCloudBackupButton.IsEnabled && SavesExportButton.IsEnabled, "CNF backup commands");
            if (CanUseSelectedSlot || !SavesRestoreButton.IsEnabled || SavesImportToggle.IsEnabled ||
                SaveShareActionButton.IsEnabled || SaveSetActiveActionButton.IsEnabled || SaveDeleteActionButton.IsEnabled)
                throw new InvalidOperationException("CNF must offer native restore without legacy editing.");
            foreach (var language in new[] { "zh-CN", "zh-Hant", "en", "ja" })
            {
                var text = new LauncherText(CultureInfo.GetCultureInfo(language), language);
                ApplyLanguage(language);
                ApplyLocalization(text.Get);
                if (!SaveSlotWarning.Contains("CNF") || SaveSlotWarning != text.Get("savesCnfHint"))
                    throw new InvalidOperationException($"Missing CNF help in {language}.");
                foreach (int width in new[] { 938, 440 })
                {
                    Width = width;
                    UpdateLayout();
                    await Until(() => CheckCloudLayout(width), $"{language} CNF controls fit at {width} DIP");
                }
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            string entry = $"GameSave/{Path.GetFileName(player)}/{service}/{slot[9..]}/v1/1";
            var transfer = ReceiveCloudSaveAsync(server, slot, ct, nativeEntry: entry);
            await respond(SaveCloudBackupButton, "SavesCloudConfirmBackup", true);
            var (item, zip) = await transfer;
            var catalog = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, format = "cnf-v1", items = new[] { item } }, LauncherData.Json);
            async Task<ContentDialog> Browse()
            {
                Press(SavesCloudButton);
                await SendCloudFixtureAsync(server, "", catalog, ct, cnf: true);
                var list = await wait("SavesCloudList");
                var choice = FindCloudChoice(list, "SavesCloudItem_0")!;
                if (!AutomationProperties.GetName(choice).Contains(Get("savesSlotAutosaveBadge")))
                    throw new InvalidOperationException("CNF autosave labeled as a manual slot.");
                choice.IsChecked = true;
                return list;
            }

            File.WriteAllText(data, "ASAV changed");
            foreach (bool replace in new[] { false, true })
            {
                await ClickDialogAsync(await Browse(), true);
                await SendCloudFixtureAsync(server, "/" + item.Id, zip, ct, cnf: true);
                var review = await wait("SavesCloudCnfRestore");
                if (review.DefaultButton != ContentDialogButton.Close || review.Content is not StackPanel body ||
                    !body.Children.OfType<TextBlock>().Any(t => t.Text.Contains(Get("savesSlotAutosaveBadge"))))
                    throw new InvalidOperationException("Expected explicit confirmation of the original CNF autosave.");
                await ClickDialogAsync(review, replace);
                await Until(() => !_savesBusy && !_readingSlots, "CNF original-slot restore settled");
                if (File.ReadAllText(data) != (replace ? "ASAV fixture" : "ASAV changed") ||
                    _saveCards is not [{ IsAutosave: true }])
                    throw new InvalidOperationException("Unexpected CNF restore target or progress.");
            }

            var remove = await Browse();
            await Until(() => FindButton(remove, "SecondaryButton") is { IsEnabled: true }, "CNF cloud delete command");
            Press(FindButton(remove, "SecondaryButton")!);
            var confirm = await wait("SavesCloudConfirmDelete");
            if (confirm.DefaultButton != ContentDialogButton.Close || server.Pending())
                throw new InvalidOperationException("CNF deletion requires confirmation.");
            await ClickDialogAsync(confirm, true);
            var deleted = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, format = "cnf-v1" });
            await SendCloudFixtureAsync(server, "/" + item.Id, deleted, ct, cnf: true, delete: true);
            await Until(() => !_savesBusy, "CNF cloud delete completed");
            if (File.ReadAllText(data) != "ASAV fixture") throw new InvalidOperationException("Cloud deletion changed local data.");
            Program.Record("PASS CNF four-language cloud actions, native upload, cancel, autosave restore and deletion");

            var stale = await Browse();
            settings.Ui.SelectedRepo = "fixture";
            await ClickDialogAsync(stale, true);
            await Until(() => !_savesBusy, "stale CNF list released");
            if (server.Pending()) throw new InvalidOperationException("Stale CNF selection sent a download.");
            settings.Ui.SelectedRepo = repo;
            Press(SavesHistoryTab);
            await Until(() => _historyRead == null && _saveHistoryStops.OfType<Button>().Any(b => b.IsEnabled),
                "CNF pre-restore backup in history");
            var history = _saveHistoryStops.OfType<Button>().Single();
            await respond(history, "SavesRestoreConfirmDialog", true);
            await Until(() => !_readingSlots, "local CNF history restore settled");
            if (File.ReadAllText(data) != "ASAV changed")
                throw new InvalidOperationException("CNF safety backup did not restore the prior autosave.");
            Program.Record("PASS repository change invalidates old cloud selection and CNF history restores prior progress");
        }
    }
}
