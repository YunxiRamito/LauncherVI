using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class ModsPane
{
    internal Func<bool>? CanShowSync { get; set; }
    internal Func<WorkshopPane.Transfer>? StartTransfer { get; set; }
    private WorkshopTransferCard? _syncCard;

    internal void ShowTransferResult(string message)
    {
        if (Visibility == Visibility.Visible) StatusText.Text = message.Split('\n')[0];
    }

    internal void ShowTransfer(WorkshopPane.Transfer? transfer)
    {
        if (_syncCard == null)
        {
            if (transfer == null) return;
            _syncCard = new WorkshopTransferCard("Mods", _cardBrush, _lineBrush, _textBrush, _accentBrush);
            ModTransferHost.Child = _syncCard.Card;
            _syncCard.Card.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,
                (_, _) => ModTransferHost.Visibility = _syncCard.Card.Visibility);
        }
        _syncCard.Show(transfer, ModMotionEnabled, _rounded);
    }

    private string BuildLabel(ModTargetBuild build) => build.IsCustom
        ? $"{T("customRepository", "自定义仓库")} · {Path.Combine(build.Directory, build.FileName)}"
        : string.Join(" · ", new[] { build.Repo, build.Version, build.BuildId }.Where(s => !string.IsNullOrEmpty(s)));

    private async Task SyncModsAsync(IReadOnlyList<WorkshopInstalledRecord> selected)
    {
        if (selected.Count == 0 || _modActionBusy || XamlRoot is not { } root || StartTransfer == null) return;
        int lifetime = _configLifetime, scope = ScopeGeneration;
        string customPath = _access.Current.Ui.CustomRepositoryExecutable;
        bool Current() => lifetime == _configLifetime && scope == ScopeGeneration &&
            IsLoaded && XamlRoot == root && IsModsPageActive && customPath == _access.Current.Ui.CustomRepositoryExecutable;
        if (!Current()) return;
        _modActionBusy = true;
        var theme = DialogTheme;
        string title = T("modsSyncToBuilds", "同步到其他仓库");
        string cancel = T("cancel", "取消");
        async Task Report(string message)
        {
            if (!Current()) return;
            StatusText.Text = message.Split('\n')[0];
            await LauncherDialog.TryShowSerializedAsync(LauncherDialog.Create(root, theme, title,
                LauncherDialog.Scroll(LauncherDialog.Text(message, theme)), closeButtonText: T("close", "关闭")), "mods", Current);
        }
        bool started = false;
        try
        {
            var builds = await Task.Run(LauncherWorkshopStore.LoadManualModTargets);
            if (!Current()) return;
            var source = builds.FirstOrDefault(b => selected.All(r => LauncherWorkshopStore.MatchesTargetBuild(r, b)));
            var targets = builds.Where(b => !selected.Any(r => LauncherWorkshopStore.MatchesTargetBuild(r, b))).ToArray();
            if (source == null || targets.Length == 0)
            {
                await Report(T("modsSyncNoTarget", "请选择已部署的来源仓库，并确保还有其他可用仓库或版本。"));
                return;
            }

            var checkedTargets = new HashSet<ModTargetBuild>();
            bool allowNewerPackages = false;
            while (true)
            {
                var body = new StackPanel { Spacing = 8 };
                body.Children.Add(LauncherDialog.Text(string.Format(T("modsSyncFrom", "从 {0} 同步 {1} 个 Mod"),
                    BuildLabel(source), selected.Count), theme));
                body.Children.Add(LauncherDialog.Text(T("modsSyncHint", "选择目标仓库。将补齐缺失的前置，保留目标已有配置。"), theme));
                var picker = LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(body),
                    primaryButtonText: T("modsSyncPreview", "预览同步"), closeButtonText: cancel, defaultButton: ContentDialogButton.Close);
                AutomationProperties.SetAutomationId(picker, "ModsSyncPickerDialog");
                picker.IsPrimaryButtonEnabled = checkedTargets.Count != 0;
                int i = 0;
                foreach (var target in targets)
                {
                    var check = new CheckBox { Content = LauncherDialog.Text(BuildLabel(target), theme),
                        IsChecked = checkedTargets.Contains(target), HorizontalAlignment = HorizontalAlignment.Stretch };
                    ToolTipService.SetToolTip(check, target.Directory);
                    AutomationProperties.SetAutomationId(check, $"ModsSyncTarget{i++}");
                    AutomationProperties.SetName(check, BuildLabel(target));
                    check.Click += (_, _) =>
                    {
                        if (check.IsChecked == true) checkedTargets.Add(target);
                        else checkedTargets.Remove(target);
                        picker.IsPrimaryButtonEnabled = checkedTargets.Count > 0;
                        SoundRequested?.Invoke(this, "toggle");
                    };
                    body.Children.Add(check);
                }
                if (selected.Any(m => m.SourceType == "workshop") &&
                    targets.Any(t => string.Equals(t.Repo, source.Repo, StringComparison.OrdinalIgnoreCase)))
                {
                    string label = LauncherWorkshopStore.Loc(_language,
                        "同步到同仓库的其他构建时，允许为缺少的 Mod 安装工坊新版",
                        "同步到同儲存庫的其他組建時，允許為缺少的 Mod 安裝工坊新版",
                        "Use newer Workshop versions for missing mods on other builds of this repository",
                        "同じリポジトリの別ビルドに不足している Mod はワークショップの新版で補う");
                    var newer = new CheckBox { Content = LauncherDialog.Text(label, theme),
                        IsChecked = allowNewerPackages, HorizontalAlignment = HorizontalAlignment.Stretch };
                    AutomationProperties.SetAutomationId(newer, "ModsSyncAllowNewer");
                    AutomationProperties.SetName(newer, label);
                    newer.Click += (_, _) =>
                    {
                        allowNewerPackages = newer.IsChecked == true;
                        SoundRequested?.Invoke(this, "toggle");
                    };
                    body.Children.Add(newer);
                }
                LauncherCornerStyle.Sweep(body, _rounded);
                if (await LauncherDialog.TryShowSerializedAsync(picker, "mods", Current) != ContentDialogResult.Primary ||
                    !Current()) return;

                IReadOnlyList<ModSyncStep> plan;
                string language = _language;
                var selectedTargets = checkedTargets.ToArray();
                bool useNewer = allowNewerPackages;
                using (var preview = StartTransfer())
                {
                    preview.Stage(T("modsSyncPreview", "预览同步"));
                    var token = preview.Token;
                    IReadOnlyList<WorkshopItem> catalog = selected.Any(m => m.SourceType == "workshop")
                        ? (await LauncherWorkshopClient.FetchExtensionsAsync(token)).Items : [];
                    if (!Current()) return;
                    plan = await Task.Run(() => LauncherWorkshopStore.PlanModSync(selected, selectedTargets,
                        catalog, language, allowNewerPackages: useNewer), token);
                    token.ThrowIfCancellationRequested();
                }
                if (!Current()) return;
                var lines = new StackPanel { Spacing = 6 };
                foreach (var group in plan.GroupBy(item => item.Target))
                {
                    var header = LauncherDialog.Text(BuildLabel(group.Key), theme);
                    header.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                    header.Foreground = _accentBrush;
                    lines.Children.Add(header);
                    foreach (var step in group)
                    {
                        var prefix = step.IsDependency ? T("modsFilterDeps", "前置") + " · " : "";
                        var line = LauncherDialog.Text($"{prefix}{step.Title} — {step.Message}", theme);
                        if (!step.CanApply) line.Foreground = _mutedBrush;
                        lines.Children.Add(line);
                    }
                }
                int jobs = plan.Count(s => s.CanApply);
                var confirm = LauncherDialog.Create(root, theme, T("modsSyncPreview", "预览同步"), LauncherDialog.Scroll(lines),
                    primaryButtonText: jobs == 0 ? null : string.Format(T("modsSyncApply", "同步 {0} 项"), jobs),
                    secondaryButtonText: T("modsSyncBack", "重选目标"), closeButtonText: cancel, defaultButton: ContentDialogButton.Close);
                AutomationProperties.SetAutomationId(confirm, "ModsSyncPreviewDialog");
                var answer = await LauncherDialog.TryShowSerializedAsync(confirm, "mods", Current);
                if (!Current()) return;
                if (answer == ContentDialogResult.Secondary) continue;
                if (jobs == 0 || answer != ContentDialogResult.Primary) return;

                IReadOnlyList<ModSyncResult> results;
                bool cancelled;
                using (var operation = _deployment.TryEnter())
                {
                    if (operation == null)
                    {
                        await Report(T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"));
                        return;
                    }
                    started = true;
                    ImportLocalButton.IsEnabled = LocalFilesExpander.IsEnabled = false;
                    using var transfer = StartTransfer();
                    var token = transfer.Token;
                    transfer.Stage(title, 1, jobs);
                    int lastIndex = 0;
                    var progress = new Progress<(int Index, int Total, string Title, double Fraction)>(p =>
                    {
                        if (lastIndex != p.Index) transfer.Stage(p.Title, lastIndex = p.Index, p.Total);
                        transfer.Update(p.Fraction);
                    });
                    results = await Task.Run(() => LauncherWorkshopStore.RunModSyncAsync(plan, progress, token, language));
                    cancelled = token.IsCancellationRequested;
                }
                if (!Current()) return;
                var errors = results.Where(r => !r.Ok).ToList();
                string summary = string.Format(T("modsBulkSummary", "已完成 {0} 项，跳过 {1} 项，失败 {2} 项。"),
                    results.Count - errors.Count, plan.Count - results.Count, errors.Count);
                if (cancelled) summary = T("modsSyncCancelled", "同步已取消。") + " " + summary;
                if (!cancelled && errors.Count == 0 && results.Count == plan.Count)
                {
                    StatusText.Text = summary;
                    return;
                }
                await Report(string.Join("\n", new[] { summary }.Concat(errors.Select(e =>
                    $"{BuildLabel(e.Step.Target)} · {e.Step.Title} — {e.Message}"))));
                return;
            }
        }
        catch (OperationCanceledException)
        {
            if (Current()) StatusText.Text = T("modsSyncCancelled", "同步已取消。");
        }
        catch (Exception error)
        {
            LauncherLog.Write("mods", $"Mod sync: {error.Message}");
            await Report(T("modsActionFailed", "无法完成操作，请检查模组文件后重试。"));
        }
        finally
        {
            _modActionBusy = false;
            if (started)
            {
                ImportLocalButton.IsEnabled = LocalFilesExpander.IsEnabled = true;
                Refresh();
                ModsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
