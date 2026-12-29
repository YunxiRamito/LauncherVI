using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    internal Func<WorkshopInstalledRecord, Func<bool>, Task<bool>>? TryOpenInstalledConfigAsync { get; set; }
    internal void ShowInstalledConfigStatus(string message) => StatusText.Text = message;

    private string MissingModPackage => T("workshopModPackageUnavailable", "暂无可用的下载包，请刷新工坊后重试。");

    private string InstalledModVersionNotice(string minimum) =>
        LauncherVersionRequirement.Parse(minimum) is null
            ? LauncherVersionRequirement.Label(minimum, _language)
            : PackText($"下载和更新需启动器 {minimum} 以上", $"下載與更新需啟動器 {minimum} 以上",
                $"Downloads and updates require Launcher VI {minimum}+", $"追加・更新には Launcher VI {minimum} 以上が必要です");

    // Only transfers need a live, compatible catalogue. Settings belong to the
    // selected installation and must remain reachable after a minimum-version bump.
    private Button? AddModCardActions(WorkshopItem item, WorkshopModInstallSummary summary,
        StackPanel menu, bool busy, string? block)
    {
        bool installed = summary.InstalledRepoCount != 0;
        bool pack = item.Pack is not null;
        bool downloadable = pack || item.TryPackage(out _);
        bool skipped = !pack && installed && LauncherWorkshopStore.IsModVersionSkipped?.Invoke(item.Id, item.Version) == true;
        bool blockedUpdate = installed && LauncherWorkshopStore.HasVersionBlockedModUpdate(item, summary.ActiveRecords, _packBuilds);
        bool update = installed && !skipped && (summary.HasUpdate || blockedUpdate);
        string actionId = pack ? $"WorkshopPackManage_{item.Id}" : $"WorkshopInstall_mod_{item.Id}";

        Button? configure = null;
        if (installed)
        {
            configure = CreateActionButton(T("workshopModConfigure", "配置"), !update, !busy,
                update ? $"WorkshopOpenConfig_{item.Id}" : actionId);
            configure.Click += (_, _) => _ = pack
                ? ManagePackAsync(item, action: PackManageAction.Configure)
                : ConfigureInstalledModAsync(item, summary.ActiveRecords);
            if (!update) menu.Children.Add(configure);
        }

        if (!installed || update)
        {
            string label = update ? T("workshopUpdate", "更新") : T("workshopModDownload", "下载");
            var transfer = CreateActionButton(label, true,
                !busy && block is null && downloadable && !blockedUpdate, actionId);
            if (block is not null || !downloadable)
            {
                string reason = block ?? MissingModPackage;
                ToolTipService.SetToolTip(transfer, reason);
                AutomationProperties.SetHelpText(transfer, reason);
            }
            transfer.Click += (_, _) =>
            {
                if (InstallationBlock(item) is not null || !downloadable || blockedUpdate) return;
                if (!update) _ = ManageModAsync(item);
                else if (pack) _ = ManagePackAsync(item, action: PackManageAction.Update);
                else if (XamlRoot is { } root)
                {
                    SoundRequested?.Invoke(this, "selected");
                    string kind = _kindFilter, search = _searchQuery;
                    bool Current() => IsWorkshopPageActive && XamlRoot == root && kind == _kindFilter &&
                        search == _searchQuery && _items.Any(i => i.Kind == "mod" && i.Id == item.Id);
                    _ = ShowModUpdatesAsync(root, selection: summary.ActiveRecords, pageActive: Current);
                }
            };
            menu.Children.Add(transfer);
        }

        if (installed && !pack)
        {
            // A mod with its own settings still needs a way to change its install locations.
            var locations = CreateActionButton(T("workshopManageShort", "管理安装"), false, !busy,
                $"WorkshopModLocations_{item.Id}");
            locations.Click += (_, _) => _ = ManageModAsync(item, configureOnly: true);
            menu.Children.Add(locations);
        }
        return update ? configure : null;
    }

    private bool _openingInstalledConfig;

    private async Task ConfigureInstalledModAsync(WorkshopItem item, IReadOnlyList<WorkshopInstalledRecord> installed)
    {
        if (_openingInstalledConfig || installed.Count == 0 || XamlRoot is not { } root) return;
        int generation = _cardGeneration;
        bool Current() => IsWorkshopPageActive && !_lifetime.IsCancellationRequested && XamlRoot == root &&
            _cardGeneration == generation && _items.Contains(item);
        if (!Current()) return;
        _openingInstalledConfig = true;
        try
        {
            var chosen = installed[0];
            if (installed.Count > 1)
            {
                string label = PackText("要配置的安装位置", "要設定的安裝位置",
                    "Installation to configure", "設定するインストール先");
                var picker = new LauncherComboBox
                {
                    Header = label, MaxDropDownHeight = 280,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = installed.Select(r => string.Join(" · ", new[] { r.TargetRepo, r.TargetVersion,
                        r.TargetBuildId, "v" + r.Version }.Where(value => !string.IsNullOrWhiteSpace(value)))).ToArray()
                };
                picker.SelectedIndex = 0;
                AutomationProperties.SetAutomationId(picker, "WorkshopModConfigTarget");
                AutomationProperties.SetName(picker, label);
                picker.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(picker, _rounded);
                var location = LauncherDialog.Text(chosen.InstalledPath, DialogTheme);
                picker.SelectionChanged += (_, _) =>
                {
                    if (picker.SelectedIndex >= 0) location.Text = installed[picker.SelectedIndex].InstalledPath;
                };
                var body = new StackPanel { Spacing = 10, Children = { picker, location } };
                var dialog = WorkshopForm("WorkshopModConfigLocations", item.LocalizedTitle(_language),
                    body, T("workshopModConfigure", "配置"));
                dialog.Resources["ContentDialogMaxWidth"] = 640d;
                body.Width = Math.Clamp(root.Size.Width - 112, 180, 560);
                if (await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", Current) != ContentDialogResult.Primary ||
                    !Current() || picker.SelectedIndex < 0) return;
                chosen = installed[picker.SelectedIndex];
            }
            if (TryOpenInstalledConfigAsync is { } open && await open(chosen, Current)) return;
            if (Current()) await ManageModAsync(item, stillCurrent: Current, configureOnly: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (Current()) ShowInstalledConfigStatus(T("modsCheckFailed", "无法核对模组状态，请稍后重试。"));
        }
        finally { _openingInstalledConfig = false; }
    }
}
