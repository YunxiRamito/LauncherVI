using LauncherVI.Engine;
using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class ModsPane
{
    internal Action<string>? InstalledConfigStatus { get; set; }
    private int _configLifetime;

    private sealed record ConfigView(XamlRoot Root, ModConfigOwner Owner, Action<string> Notify)
    {
        internal void Report(string message)
        {
            if (Owner.Current()) Notify(message);
        }
    }

    private string? ConfigError(ModConfigStatus status) => status switch
    {
        ModConfigStatus.Ready => null,
        ModConfigStatus.Busy => T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"),
        ModConfigStatus.Changed => LauncherWorkshopStore.Loc(_language,
            "安装记录已更改，请刷新后重新打开配置。", "安裝記錄已變更，請重新整理後再開啟設定。",
            "The installation changed. Refresh and reopen settings.", "インストール情報が変更されました。更新して設定を開き直してください。"),
        ModConfigStatus.DirectoryMissing => T("modsConfigMissing", "请先启动一次游戏生成配置，再退出游戏并重试。"),
        ModConfigStatus.WriteFailed => T("modsMenuWriteFailed", "无法保存设置，请检查数据目录和文件权限。"),
        _ => T("modsConfigConflict", "无法安全读写配置。请退出游戏，检查配置后重新打开菜单。")
    };

    private ConfigView? ManagementView()
    {
        if (XamlRoot is not { } root) return null;
        int lifetime = _configLifetime, scope = ScopeGeneration;
        bool Current() => lifetime == _configLifetime && scope == ScopeGeneration && IsLoaded &&
            XamlRoot == root && IsModsPageActive;
        return new(root, new(_deployment, Current, () => _access.Game.IsRunning),
            message => StatusText.Text = message);
    }

    private async Task ShowManagedMenuAsync(WorkshopInstalledRecord mod)
    {
        if (ManagementView() is { } view)
            await OpenInstalledConfigAsync(view, mod, ModTitle(mod), ModConfigEntry.Management);
    }

    private async Task ShowExtraMenuAsync(ModMenu menu, string title)
    {
        if (ManagementView() is not { } view) return;
        using var session = ModConfigSession.OpenExtra(view.Owner, menu);
        if (ConfigError(session.Check()) is { } error) view.Report(error);
        else await ShowMenuAsync(view, session, title);
    }

    // False is reserved for an unchanged installation with neither a verified menu nor a
    // declared configuration directory. Other outcomes must not open the installation picker.
    private async Task<bool> OpenInstalledConfigAsync(ConfigView view, WorkshopInstalledRecord requested,
        string title, ModConfigEntry entry)
    {
        var (status, opened) = await ModConfigSession.OpenInstalledAsync(view.Owner, LauncherWorkshopRegistry.Default(), requested, entry);
        using var session = opened;
        if (session is null) view.Report(ConfigError(status)!);
        else if (session.Menu is not null) await ShowMenuAsync(view, session, title);
        else
        {
            var result = session.Check();
            if (result == ModConfigStatus.NoConfig) return false;
            if (ConfigError(result) is { } error) view.Report(error);
            else if (session.ConfigDirectory is { } path) LauncherPaths.RevealInExplorer(path);
        }
        return true;
    }

    internal async Task<bool> TryOpenInstalledConfigAsync(WorkshopInstalledRecord requested, Func<bool> current)
    {
        if (!current()) return true;
        if (_modActionBusy)
        {
            InstalledConfigStatus?.Invoke(ConfigError(ModConfigStatus.Busy)!);
            return true;
        }
        _modActionBusy = true;
        int lifetime = _configLifetime;
        bool Current() => lifetime == _configLifetime && current();
        try
        {
            if ((CompanionWorkshop?.XamlRoot ?? XamlRoot) is not { } root)
            {
                InstalledConfigStatus?.Invoke(T("modsCheckFailed", "无法核对模组状态，请稍后重试。"));
                return true;
            }
            var view = new ConfigView(root, new(_deployment, Current, () => _access.Game.IsRunning),
                message => InstalledConfigStatus?.Invoke(message));
            return await OpenInstalledConfigAsync(view, requested, requested.EffectiveDisplayName, ModConfigEntry.Discovery);
        }
        catch (Exception error)
        {
            LauncherLog.Write("mods", $"Installed configuration unavailable: {error.GetType().Name}");
            if (Current()) InstalledConfigStatus?.Invoke(T("modsCheckFailed", "无法核对模组状态，请稍后重试。"));
            return true;
        }
        finally { _modActionBusy = false; }
    }
}
