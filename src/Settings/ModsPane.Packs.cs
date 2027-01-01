using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace LauncherVI;

public sealed partial class ModsPane
{
    internal Func<WorkshopInstalledRecord, PackManageAction, Task>? ManagePackAsync { get; set; }
    internal Func<WorkshopInstalledRecord, string, string>? ReadPackLicense { get; set; }

    // Even a partial pack record must never fall through to ZIP repair or rollback.
    private static bool IsPack(WorkshopInstalledRecord mod) =>
        mod.PackComponents is not null || mod.PackLayout is not null;

    private string PackText(string cn, string tw, string en, string ja) =>
        LauncherWorkshopStore.Loc(_language, cn, tw, en, ja);

    private Grid PackHeading(TextBlock title)
    {
        var badge = new Border
        {
            Background = _accentSoftBrush,
            Padding = new Thickness(6, 1, 6, 1),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = PackText("MOD包", "MOD包", "MOD Pack", "MODパック"),
                Foreground = _onAccentSoftBrush, FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            },
        };
        LauncherCornerStyle.Apply(badge, Border.CornerRadiusProperty, new CornerRadius(4), _rounded);
        if (ModMotionEnabled) LauncherButtonMotion.AttachFade(badge);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(title, 1);
        row.Children.Add(badge);
        row.Children.Add(title);
        return row;
    }

    private void AppendPackMetadata(WorkshopInstalledRecord mod, TextBlock meta)
    {
        if (mod.PackComponents is not { Count: > 0 } parts) return;
        // Never use the disk preview as an authoritative component count. If a component
        // was retired, it remains installed and is no longer in the catalog denominator.
        var item = _catalog.GetValueOrDefault(mod.Id);
        string count = item?.Pack is { } pack && pack.Layout == mod.PackLayout &&
            item.TargetRepos.Contains(mod.TargetRepo, StringComparer.OrdinalIgnoreCase) &&
            parts.Count <= pack.Components.Count &&
            parts.All(part => part is not null && pack.Components.Any(c => c.Id.Equals(part.Id, StringComparison.OrdinalIgnoreCase)))
            ? string.Format(CultureInfo.CurrentCulture,
                PackText("已装 {0}/{1} 个组件", "已裝 {0}/{1} 個元件", "{0}/{1} installed", "{0}/{1} 件導入済み"),
                parts.Count, pack.Components.Count)
            : string.Format(CultureInfo.CurrentCulture,
                PackText("已装 {0} 个组件", "已裝 {0} 個元件", "Installed: {0}", "{0} 件導入済み"), parts.Count);
        meta.Inlines.Add(new Run { Text = " · " + count });
        if (UpdateFor(mod)?.ComponentUpdates is { Count: > 0 } changes)
        {
            string updates = string.Format(CultureInfo.CurrentCulture,
                PackText("{0} 个组件可更新", "{0} 個元件可更新", "Updates: {0}", "更新 {0} 件"), changes.Count);
            meta.Inlines.Add(new Run { Text = " · " + updates, Foreground = _accentBrush });
        }
        if (ReadPackLicense?.Invoke(mod, _language) is { Length: > 0 } license)
            meta.Inlines.Add(new Run { Text = " · " + PackText("授权", "授權", "License", "認証") + " " + license });
    }

    private string? PackFolder(WorkshopInstalledRecord mod) =>
        _folders.FirstOrDefault(f => f.Build is { } b && LauncherWorkshopStore.MatchesPackTarget(mod,
            new ModTargetBuild(b.Repo, b.Version, b.BuildId, b.Directory, b.FileName)))?.Build?.Directory;

    private string ReviewPackUpdates(int count) =>
        string.Format(CultureInfo.CurrentCulture, PackText("查看更新 ({0})", "查看更新 ({0})",
            "Review updates ({0})", "更新を確認 ({0})"), count);

    private string PackRemovalSummary(WorkshopInstalledRecord mod)
    {
        string count = string.Format(CultureInfo.CurrentCulture,
            PackText("将移除全部 {0} 个组件", "將移除全部 {0} 個元件",
                "All {0} components will be removed", "全 {0} 件の構成を削除します"), mod.PackComponents?.Count ?? 0);
        if (UrsaLicenseSession.IsUrsaInstallation(mod))
            count += " · " + PackText("保留本机授权", "保留本機授權", "Local license retained", "端末のライセンスは保持");
        return count;
    }

    private string? PackBlock(WorkshopInstalledRecord mod, ModHealth health)
    {
        if (mod.PackComponents is not { Count: > 0 } || mod.SourceType != "workshop" || ManagePackAsync is null)
            return T("modsCheckFailed", "无法核对模组状态，请稍后重试。");
        if (PackFolder(mod) is null)
            return PackText("请先恢复此构建的安装目录", "請先還原此版本的安裝目錄",
                "Restore this build’s installation folder first", "このビルドのインストール先を復元してください");
        if (health == ModHealth.Conflict || (!mod.Enabled && health == ModHealth.Missing))
            return PackText("请核对文件，必要时卸载后重装", "請核對檔案，必要時解除安裝後重裝",
                "Check the files, then uninstall and reinstall if needed", "ファイルを確認し、必要なら削除後に再インストールしてください");
        return mod.Enabled ? null : PackText("启用后可管理组件", "啟用後可管理元件",
            "Enable to manage components", "有効にすると構成を管理できます");
    }

    internal void ShowPackStatus(string message) => StatusText.Text = message;

    private async Task OpenPackAsync(WorkshopInstalledRecord mod, PackManageAction action)
    {
        if (!IsModsPageActive || !IsLoaded) return;
        if (PackBlock(mod, HealthOf(mod)) is { } blocker)
        {
            StatusText.Text = blocker;
            return;
        }
        if (ManagePackAsync is { } open) await open(mod, action);
    }

    private void RefreshPackButton(WorkshopInstalledRecord mod, Button button)
    {
        string label = HasUpdate(mod)
            ? PackText("查看更新", "查看更新", "Review updates", "更新を確認")
            : PackText("管理组件", "管理元件", "Manage components", "構成を管理");
        string? block = PackBlock(mod, HealthOf(mod));
        button.Content = label;
        button.IsEnabled = block is null;
        ToolTipService.SetToolTip(button, block ?? label);
        AutomationProperties.SetName(button, $"{ModTitle(mod)} · {mod.TargetRepo} {mod.TargetVersion} · {label}");
    }
}
