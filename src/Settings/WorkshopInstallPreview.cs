using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

// Preview is optional. Opening the picker, expanding the details and changing
// a target must never start a download. Only an explicit file check may do so.
internal sealed class WorkshopInstallPreview
{
    private readonly LauncherDialogTheme _theme;
    private readonly Func<string, string, string> _loc;
    private readonly string _language;
    private readonly Action<string>? _sound;
    private readonly Func<bool> _current;
    private readonly StackPanel _panel = new() { Spacing = 8 };
    private (CancellationTokenSource Source, TextBlock Status)? _check;
    private Action? _populate;
    internal Expander View { get; }

    private readonly LauncherUpdateCoordinator _coordinator;

    internal WorkshopInstallPreview(LauncherUpdateCoordinator coordinator, LauncherDialogTheme theme, Func<string, string, string> loc,
        string language, Action<string>? sound, Func<bool> current)
    {
        _coordinator = coordinator;
        (_theme, _loc, _language, _sound, _current) = (theme, loc, language, sound, current);
        View = new Expander
        {
            Header = loc("workshopInstallPreview", "安装预览"),
            Content = _panel,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(View, "WorkshopInstallPreview");
        View.Unloaded += (_, _) => CancelPreview();
        View.Expanding += (_, _) => { _sound?.Invoke("toggle"); _populate?.Invoke(); };
        View.Collapsed += (_, _) => { _sound?.Invoke("toggle"); CancelPreview(); };
        LauncherButtonMotion.AttachFade(View);
    }

    internal void SetPlan(IReadOnlyList<(WorkshopItem Item, IReadOnlyList<ModTargetBuild> Builds,
        IReadOnlyList<WorkshopModDialogs.Requirement> Required)> packages, IReadOnlyList<WorkshopInstalledRecord> removals)
    {
        CancelPreview();
        _panel.Children.Clear();
        View.Visibility = packages.Any(p => p.Builds.Count != 0) || removals.Count != 0 ?
            Visibility.Visible : Visibility.Collapsed;
        _populate = () => Populate(packages, removals);
        if (View.IsExpanded) _populate();
    }

    private void Populate(IReadOnlyList<(WorkshopItem Item, IReadOnlyList<ModTargetBuild> Builds,
        IReadOnlyList<WorkshopModDialogs.Requirement> Required)> packages, IReadOnlyList<WorkshopInstalledRecord> removals)
    {
        _populate = null;
        foreach (var (item, builds, required) in packages)
        {
            if (builds.Count == 0) continue;
            var labels = new List<string> { item.LocalizedTitle(_language) + "  " + item.Version };
            if (required.Count > 0)
                labels.Add(_loc("workshopDependenciesPrefix", "前置依赖：") + string.Join(", ", required.Select(r => r.Name)));
            foreach (var build in builds)
            {
                string root = item.InstallLayout == LauncherWorkshopCatalogParser.LayoutAppDataMods
                    ? LauncherWorkshopStore.ResolveAppDataModsDir(build.Repo, item.Id) : build.Directory;
                labels.Add(WorkshopModDialogs.TargetLabel(build, _loc) + "  " + root);
                if ((build.IsCustom || item.TargetRepos.Count > 0) && !item.TargetRepos.Contains(build.Repo, StringComparer.OrdinalIgnoreCase))
                    labels.Add(_loc("workshopPreviewUnverified", "作者未声明支持此仓库。"));
            }
            _panel.Children.Add(LauncherDialog.Text(string.Join("\n", labels), _theme));
            if (!item.TryPackage(out _)) continue;
            string label = string.Format(CultureInfo.CurrentCulture,
                _loc("workshopPreviewCheck", "下载并查看文件（{0}）"), LauncherPaths.FormatBytes(item.SizeBytes));
            var button = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetAutomationId(button, "WorkshopCheckFiles_" + item.Id);
            AutomationProperties.SetName(button, label + " " + item.LocalizedTitle(_language));
            var details = LauncherDialog.Text("", _theme, fontSize: 12);
            var results = new StackPanel { Spacing = 6 };
            AutomationProperties.SetAutomationId(details, "WorkshopFileChanges_" + item.Id);
            AutomationProperties.SetLiveSetting(details, AutomationLiveSetting.Polite);
            details.Visibility = Visibility.Collapsed;
            LauncherButtonMotion.AttachFade(details);
            button.Click += async (_, _) =>
            {
                _sound?.Invoke("selected");
                results.Children.Clear();
                await CheckAsync(item, builds, button, details, results);
            };
            _panel.Children.Add(button);
            _panel.Children.Add(details);
            _panel.Children.Add(results);
        }
        foreach (var record in removals)
        {
            string target = record.TargetRepo == LauncherLocalRepository.Id
                ? _loc("customRepository", "自定义仓库") + " · " + record.InstalledPath : record.TargetRepo;
            var title = string.Format(CultureInfo.CurrentCulture, _loc("workshopPreviewRemove",
                "卸载 {0}，已登记 {1} 个文件"), target, record.Files.Count);
            AddFiles(_panel, title, record.Files, "Remove_" + record.Id + "_" + record.TargetBuildId);
        }
        LauncherCornerStyle.Sweep(View, _theme.Rounded);
    }

    private void AddFiles(StackPanel host, string title, IReadOnlyList<string> files, string id)
    {
        const int limit = 12;
        string text = title + "\n" + string.Join("\n", files.Take(limit));
        var list = LauncherDialog.Text(text, _theme, fontSize: 12);
        host.Children.Add(list);
        if (files.Count <= limit) return;
        string more = string.Format(CultureInfo.CurrentCulture, _loc("workshopPreviewMore", "另有 {0} 个文件"), files.Count - limit);
        string expand = _loc("portProfileShowAll", "显示全部") + " (" + more + ")";
        var toggle = new Button { Content = expand };
        AutomationProperties.SetAutomationId(toggle, "WorkshopFileList_" + id);
        bool expanded = false;
        toggle.Click += (_, _) =>
        {
            expanded = !expanded;
            _sound?.Invoke("toggle");
            list.Text = expanded ? title + "\n" + string.Join("\n", files) : text;
            toggle.Content = expanded ? _loc("repositoryPickerCollapse", "收起") : expand;
        };
        host.Children.Add(toggle);
    }

    private void CancelPreview()
    {
        if (_check is not { } active) return;
        _check = null;
        active.Status.Text = _loc("consoleStateCancelled", "已取消");
        active.Source.Cancel();
    }

    private async Task CheckAsync(WorkshopItem item, IReadOnlyList<ModTargetBuild> builds, Button button, TextBlock details,
        StackPanel results)
    {
        if (!_current() || !View.IsLoaded) return;
        CancelPreview();
        using var request = new CancellationTokenSource();
        _check = (request, details);
        button.IsEnabled = false;
        string checking = _loc("workshopDownloading", "正在下载并校验安装包…");
        string failed = _loc("workshopPreviewFailed", "无法预览文件。请检查网络和安装包后重试。");
        string cancelled = _loc("consoleStateCancelled", "已取消");
        details.Text = checking;
        details.Visibility = Visibility.Visible;
        using var task = _coordinator.Track("mod", item.LocalizedTitle(_language),
            _loc("workshopInstallPreview", "安装预览"), isUpdate: false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(task.Token, request.Token);
        using var scope = task.BindDownload();
        bool Current() => ReferenceEquals(_check?.Source, request) && View.IsLoaded && _current();
        try
        {
            task.ReportStatus(checking);
            var plans = await Task.Run(() => LauncherWorkshopStore.PreviewModFilesAsync(item, builds, _language, linked.Token, bytes: task.ReportBytes),
                linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!Current()) { task.Cancelled(cancelled); return; }
            foreach (var plan in plans)
            {
                var target = item.Id + "_" + plan.Build.Repo + "_" + plan.Build.BuildId;
                results.Children.Add(LauncherDialog.Text(WorkshopModDialogs.TargetLabel(plan.Build, _loc) + "  " + plan.Build.Version, _theme));
                if (plan.Existing.Length != 0)
                    AddFiles(results, string.Format(CultureInfo.CurrentCulture, _loc("workshopPreviewExisting",
                        "已有同名文件（{0}）"), plan.Existing.Length), plan.Existing, "Existing_" + target);
                if (plan.Added.Length != 0)
                    AddFiles(results, string.Format(CultureInfo.CurrentCulture, _loc("workshopPreviewAdded",
                        "预计新增（{0}）"), plan.Added.Length), plan.Added, "Add_" + target);
            }
            LauncherCornerStyle.Sweep(results, _theme.Rounded);
            details.Text = _loc("workshopPreviewCheckNote", "仅列出本安装包。安装前会再次检查冲突和文件归属。");
            task.Complete(true, _loc("updatesDone", "已完成"));
        }
        catch (OperationCanceledException)
        {
            task.Cancelled(cancelled);
            if (Current()) details.Text = cancelled;
        }
        catch (Exception)
        {
            task.Complete(false, failed);
            if (Current()) details.Text = failed;
        }
        finally
        {
            if (ReferenceEquals(_check?.Source, request))
            {
                if (details.Text == checking) details.Text = cancelled;
                _check = null;
            }
            button.IsEnabled = true;
        }
    }
}
