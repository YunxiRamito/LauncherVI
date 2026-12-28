using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

internal sealed record WorkshopPluginUpdate(WorkshopItem Item, string InstalledVersion);

public sealed partial class WorkshopPane
{
    private static bool IsWorkshopPlugin(WorkshopInstalledRecord record) =>
        record.Kind == "plugin" && record.SourceType == "workshop";

    private string ManualPluginNotice => T("workshopPluginManual", "此插件由手动安装或已在工坊外更改，请前往插件管理核对。");

    private bool IsManualPlugin(string id, IReadOnlyList<WorkshopInstalledRecord> records, bool verifyFiles = false)
    {
        var installed = records.FirstOrDefault(r => r.Kind == "plugin" && r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        var loaded = _pluginHost?.Plugins.FirstOrDefault(p => p.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        string root = LauncherPluginHost.UserPluginRoot();
        if (!LauncherPaths.TryResolveInside(root, id, out string target) || LauncherPaths.HasReparsePoint(root, target))
            return true;
        if (installed is null)
            return loaded is not null || File.Exists(Path.Combine(target, "plugin.json"));
        if (!IsWorkshopPlugin(installed) || !LauncherWorkshopRegistry.SameNormalizedPath(target, installed.InstalledPath))
            return true;
        if (loaded is not null)
        {
            // Compare both ways so equivalent version labels (e.g. v1.0 and 1.0.0) remain valid.
            if (loaded.IsBuiltIn || !LauncherWorkshopRegistry.SameNormalizedPath(loaded.Folder, target) ||
                LauncherWorkshopStore.HasPluginUpdate(loaded.Manifest.Version, installed.Version) ||
                LauncherWorkshopStore.HasPluginUpdate(installed.Version, loaded.Manifest.Version)) return true;
            if (!verifyFiles) return false;
        }
        if (!Directory.Exists(target)) return loaded is not null;
        try
        {
            return !LauncherPaths.TryResolveFileInside(target, "plugin.json", out _) ||
                !id.Equals(LauncherWorkshopStore.ReadPluginId(target, installed.Version), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private WorkshopInstalledRecord? PluginUpdateSource(WorkshopItem item, IReadOnlyList<WorkshopInstalledRecord> records)
    {
        var record = records.FirstOrDefault(r => IsWorkshopPlugin(r) &&
            r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
        if (record is null || string.IsNullOrWhiteSpace(record.InstalledPath) ||
            !File.Exists(Path.Combine(record.InstalledPath, "plugin.json")) ||
            item.PackageMode == "builtin" || LauncherWorkshopStore.IsBundledWidgetId(item.Id) ||
            !LauncherVersionRequirement.Allows(item.MinLauncherVersion) || !item.TryPackage(out _) ||
            !HostedDownloads.Digest(item.PackageSha256) || item.SizeBytes > LauncherWorkshopStore.MaxPackageBytes ||
            LauncherWorkshopStore.GetPendingPluginOperation(item.Id) != PendingPluginOperation.None ||
            !LauncherWorkshopStore.HasPluginUpdate(record.Version, item.Version))
            return null;
        return IsManualPlugin(item.Id, records, verifyFiles: true) ? null : record;
    }

    private IReadOnlyList<WorkshopPluginUpdate> FindPluginUpdates(
        IReadOnlyList<WorkshopItem> catalog, IReadOnlyList<WorkshopInstalledRecord> records)
    {
        var updates = new List<WorkshopPluginUpdate>();
        if (!records.Any(IsWorkshopPlugin)) return updates;
        foreach (var item in catalog.Where(i => i.Kind == "plugin").DistinctBy(i => i.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (PluginUpdateSource(item, records) is { } record)
                updates.Add(new(item, record.Version));
        }
        return updates;
    }

    private string PendingPluginLabel(PendingPluginOperation pending) => pending switch
    {
        PendingPluginOperation.Update => T("workshopPluginPendingUpdate", "重启后更新"),
        PendingPluginOperation.Remove => T("workshopPluginPendingRemove", "重启后卸载"),
        PendingPluginOperation.Rollback => T("workshopPluginPendingRollback", "重启后回退"),
        _ => "",
    };

    private WorkshopItem? CurrentPluginUpdate(WorkshopPluginUpdate update)
    {
        var expected = update.Item;
        if (WorkshopOffline || _modUpdateCatalog is null) return null;
        var latest = _modUpdateCatalog.FirstOrDefault(item => item.Kind == "plugin" &&
            item.Id.Equals(expected.Id, StringComparison.OrdinalIgnoreCase));
        return latest is not null && latest.Version == expected.Version &&
            latest.PackageSha256 == expected.PackageSha256 && latest.PackageUrl == expected.PackageUrl &&
            latest.Capabilities.SequenceEqual(expected.Capabilities) &&
            PluginUpdateSource(latest, ReadUpdateInventory())?.Version == update.InstalledVersion ? latest : null;
    }

    internal async Task<(bool Ok, string Message)> ApplyPluginUpdateAsync(WorkshopPluginUpdate update, XamlRoot root,
        Action<double>? reportProgress = null)
    {
        var item = update.Item;
        string changed = T("workshopModUpdateChanged", "安装状态已改变，请重新检查更新。");
        try
        {
            if (_lifetime.IsCancellationRequested || _text is null || CurrentPluginUpdate(update) is null)
                return (false, changed);
            var installed = PluginsPane.InstalledCapabilities(item.Id);
            var content = PluginsPane.VersionChangeContent(DialogTheme, _text.Get,
                $"{item.LocalizedTitle(_language)} · {item.DisplayAuthor}\n{update.InstalledVersion} → {item.Version}",
                installed, item.Capabilities, item.LocalizedChangelog(_language));
            var dialog = LauncherDialog.Create(root, DialogTheme, T("workshopPluginUpdateTitle", "更新插件"),
                content, primaryButtonText: T("workshopUpdate", "更新"),
                closeButtonText: T("cancel", "取消"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
            AutomationProperties.SetAutomationId(dialog, "WorkshopPluginUpdateConfirm");
            var choice = await LauncherDialog.TryShowSerializedAsync(dialog, "workshop");
            if (choice is null) return (false, T("updatesActionFailed", "更新未完成，请重新检查后重试。"));
            if (choice != ContentDialogResult.Primary || _lifetime.IsCancellationRequested)
                return (false, T("consoleStateCancelled", "已取消"));

            // The selected install or catalog can change while another dialog is ahead of us.
            if (CurrentPluginUpdate(update) is not { } current ||
                !Enumerable.SequenceEqual(installed ?? [], PluginsPane.InstalledCapabilities(item.Id) ?? [],
                    StringComparer.OrdinalIgnoreCase))
                return (false, changed);
            return await InstallItemAsync(current, reportProgress);
        }
        catch (OperationCanceledException) { return (false, T("consoleStateCancelled", "已取消")); }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Plugin update failed: {error.Message}");
            return (false, T("updatesActionFailed", "更新未完成，请重新检查后重试。"));
        }
    }

    private async Task<WorkshopOperationResult> RestoreAfterPluginFailureAsync(LauncherPluginHost host, string id,
        string? previous, bool? wasEnabled)
    {
        string failure = T("workshopPluginUpdateFailed", "插件未能正常加载，请在插件管理中查看详情。");
        if (string.IsNullOrWhiteSpace(previous) || LauncherWorkshopStore.GetPluginRollbackVersion(id) != previous)
            return new(false, failure);
        try
        {
            var rollback = await PluginsPane.RestorePluginAsync(DispatcherQueue, host, id, _language, wasEnabled);
            if (rollback.Ok && rollback.PendingRestart)
                return new(false, $"{failure}\n{rollback.Message}", PendingRestart: true);
            if (rollback.Ok && PluginsPane.VersionLoaded(host, id, previous))
                return new(false, string.Format(T("workshopPluginAutoRollback", "新版未能加载，已恢复至 {0}。"), previous));
            if (!rollback.Ok) return new(false, $"{failure}\n{rollback.Message}");
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"Automatic rollback failed: {error.Message}");
        }
        return new(false, T("workshopPluginRollbackFailed", "未能恢复可用版本，请在插件管理中检查。"));
    }

    private async Task UpdateWorkshopPluginAsync(WorkshopItem item)
    {
        SoundRequested?.Invoke(this, "selected");
        var record = _installedRecords.FirstOrDefault(r => IsWorkshopPlugin(r) &&
            r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
        if (record is null || XamlRoot is null) return;
        var result = await ApplyPluginUpdateAsync(new(item, record.Version), XamlRoot);
        if (!result.Ok && !_lifetime.IsCancellationRequested)
            StatusText.Text = result.Message;
    }

    private (bool Ok, string Message) RemoveWorkshopPlugin(string id, string language)
    {
        var pending = LauncherWorkshopStore.GetPendingPluginOperation(id);
        if (pending != PendingPluginOperation.None) return (false, PendingPluginLabel(pending));
        if (IsManualPlugin(id, ReadUpdateInventory(), verifyFiles: true)) return (false, ManualPluginNotice);
        if (_pluginHost is { } host && host.Plugins.Any(p => p.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            return host.Remove(id, language);
        var result = LauncherWorkshopStore.UninstallExtension("plugin", id, language: language);
        return (result.Ok, result.Message);
    }
}
