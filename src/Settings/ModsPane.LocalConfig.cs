using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class ModsPane
{
    internal Action<string>? InstalledConfigStatus { get; set; }

    private sealed record InstalledConfig(XamlRoot Root, Func<bool> Current, string Id, string Snapshot);

    // Called under the registry gate. Shared preferences can target multiple installations,
    // so a changed sibling is as significant as a replacement of the selected release.
    private static WorkshopInstalledRecord[] ConfigRecords(string id) =>
        LauncherWorkshopRegistry.Default().ReadInventory().Where(record =>
            record is { Kind: "mod", SourceType: "workshop" } && !IsPack(record) &&
            string.Equals(record.Id, id, StringComparison.OrdinalIgnoreCase)).ToArray();

    private string ConfigChanged => LauncherWorkshopStore.Loc(_language,
        "安装记录已更改，请刷新后重新打开配置。", "安裝記錄已變更，請重新整理後再開啟設定。",
        "The installation changed. Refresh and reopen settings.", "インストール情報が変更されました。更新して設定を開き直してください。");

    // Never hold an operation lease while a dialog is queued or the player edits settings.
    private string? UseInstalledConfig(InstalledConfig source, Action? apply = null)
    {
        if (!source.Current()) return ConfigChanged;
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        var gate = LauncherWorkshopRegistry.MutationGate;
        if (operation is null || !Monitor.TryEnter(gate))
            return T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。");
        try
        {
            if (JsonSerializer.Serialize(ConfigRecords(source.Id)) != source.Snapshot) return ConfigChanged;
            apply?.Invoke();
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException or AggregateException)
        {
            return T("modsConfigConflict", "无法安全读写配置。请退出游戏，检查配置后重新打开菜单。");
        }
        finally { Monitor.Exit(gate); }
    }

    // False is reserved for an unchanged installation with neither a verified menu nor a
    // declared configuration directory. Other outcomes must not open the installation picker.
    internal async Task<bool> TryOpenInstalledConfigAsync(WorkshopInstalledRecord requested, Func<bool> current)
    {
        if (!current()) return true;
        if (_modActionBusy || LauncherRuntime.PortOperation.IsBusy)
        {
            InstalledConfigStatus?.Invoke(T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"));
            return true;
        }
        _modActionBusy = true;
        try
        {
            if ((CompanionWorkshop?.XamlRoot ?? XamlRoot) is not { } root)
            {
                InstalledConfigStatus?.Invoke(T("modsCheckFailed", "无法核对模组状态，请稍后重试。"));
                return true;
            }
            string id = requested.Id, installedPath = requested.InstalledPath, expected = JsonSerializer.Serialize(requested);
            var data = await Task.Run(() =>
            {
                WorkshopInstalledRecord[] records;
                lock (LauncherWorkshopRegistry.MutationGate) records = ConfigRecords(id);
                var matches = records.Where(r => LauncherWorkshopRegistry.SameNormalizedPath(r.InstalledPath, installedPath)).ToArray();
                if (matches is not [var installed] || JsonSerializer.Serialize(installed) != expected ||
                    !LauncherWorkshopStore.IsRecordPresentOnDisk(installed)) return null;
                var menu = ModMenu.ResolveRows(records).GetValueOrDefault(installed);
                if (menu is not null && LauncherWorkshopStore.GetModHealth(installed) != ModHealth.Ready)
                    throw new InvalidDataException();
                return new { Installed = installed, Menu = menu, Snapshot = JsonSerializer.Serialize(records) };
            });
            if (!current()) return true;
            if (data is null)
            {
                InstalledConfigStatus?.Invoke(ConfigChanged);
                return true;
            }
            var source = new InstalledConfig(root, current, id, data.Snapshot);
            var record = data.Installed;
            if (data.Menu is { } menu)
            {
                await ShowMenuAsync(menu, record.EffectiveDisplayName, source);
                return true;
            }
            bool hasPath = !string.IsNullOrWhiteSpace(record.ConfigPath);
            bool missing = false;
            string? error = UseInstalledConfig(source, () =>
            {
                if (!hasPath) return;
                if (!LauncherWorkshopCatalogParser.TryResolveSafeConfigPath(record.ConfigPath, record.InstalledPath, out var path))
                    throw new InvalidDataException();
                if (Directory.Exists(path)) LauncherPaths.RevealInExplorer(path);
                else missing = true;
            });
            if (error is not null) InstalledConfigStatus?.Invoke(error);
            else if (missing) InstalledConfigStatus?.Invoke(T("modsConfigMissing", "请先启动一次游戏生成配置，再退出游戏并重试。"));
            return error is not null || hasPath;
        }
        catch (Exception error)
        {
            LauncherLog.Write("mods", $"Installed configuration unavailable: {error.GetType().Name}");
            if (current()) InstalledConfigStatus?.Invoke(T("modsCheckFailed", "无法核对模组状态，请稍后重试。"));
            return true;
        }
        finally { _modActionBusy = false; }
    }
}
