using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

// The selection belongs to one rendered group, never to the package ID alone.
internal sealed class PackageSelection<T>
{
    private readonly List<(T Item, CheckBox Check)> _rows = [];
    private readonly CheckBox _all = new() { MinWidth = 0 };
    private readonly List<Control> _stops;
    private readonly Action _sound;
    private readonly bool _hideInactive;
    private bool _hasSelection;
    private readonly string _format;
    private readonly List<Button> _actions = [];
    internal string Id { get; }
    internal LauncherRankBadgeWrapPanel Tools { get; } = new();
    internal int Count => _rows.Count;
    internal event Action? SelectionChanged;
    internal T[] Selected => _rows.Where(r => r.Check.IsChecked == true).Select(r => r.Item).ToArray();

    internal PackageSelection(string id, Func<string, string, string> text, List<Control> stops, Action sound,
        bool hideInactive = false, bool animate = false, string? selectionFormat = null)
    {
        Id = id;
        _stops = stops;
        _sound = sound;
        _hideInactive = hideInactive;
        if (animate)
            Tools.ChildrenTransitions = new TransitionCollection { new AddDeleteThemeTransition(), new RepositionThemeTransition() };
        _format = selectionFormat ?? text("extraBatchSelectAllFormat", "全选 ({0}/{1})");
        AutomationProperties.SetAutomationId(_all, id + "SelectAll");
        _all.Click += (_, _) =>
        {
            bool select = Selected.Length != Count;
            foreach (var row in _rows) row.Check.IsChecked = select;
            _sound();
            Update();
        };
        Tools.Children.Add(_all);
        stops.Add(_all);
    }

    internal CheckBox Add(T item, string title, string id)
    {
        var box = new CheckBox { MinWidth = 0, Width = 28, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, title);
        AutomationProperties.SetAutomationId(box, id);
        box.Click += (_, _) => { _sound(); Update(); };
        _stops.Add(box);
        _rows.Add((item, box));
        Update();
        return box;
    }

    internal void Action(Button button, Func<T[], Task> invoke)
    {
        button.IsEnabled = false;
        button.Click += async (_, _) =>
        {
            var chosen = Selected;
            if (chosen.Length == 0) return;
            _sound();
            await invoke(chosen);
        };
        if (!_hideInactive) Tools.Children.Add(button);
        _actions.Add(button);
    }

    private void Update()
    {
        int n = _rows.Count(r => r.Check.IsChecked == true);
        _all.IsChecked = n == 0 ? false : n == Count ? true : null;
        _all.Content = string.Format(_format, n, Count);
        SelectionChanged?.Invoke();
        if (_hasSelection == (n != 0)) return;
        _hasSelection = n != 0;
        foreach (var button in _actions)
        {
            button.IsEnabled = _hasSelection;
            if (!_hideInactive) continue;
            if (_hasSelection) Tools.Children.Add(button);
            else Tools.Children.Remove(button);
        }
    }
}

public sealed partial class ModsPane
{
    internal Func<IReadOnlyList<WorkshopInstalledRecord>, Task>? CheckSelectedAsync { get; set; }

    private Grid CompactRow(Panel head, Panel actions, CheckBox pick, ToggleSwitch toggle, Border artwork)
    {
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.Children.Add(pick);
        head.VerticalAlignment = actions.VerticalAlignment = VerticalAlignment.Center;
        var content = new Grid();
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(artwork);
        Grid.SetColumn(head, 1);
        content.Children.Add(head);
        Grid.SetColumn(content, 1);
        row.Children.Add(content);
        row.Children.Add(actions);
        Grid.SetColumn(toggle, 3);
        row.Children.Add(toggle);
        void Layout(double width)
        {
            bool wide = width >= 460;
            artwork.Visibility = width >= 580 ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumnSpan(content, wide ? 1 : 2);
            Grid.SetColumn(actions, wide ? 2 : 1);
            Grid.SetColumnSpan(actions, wide ? 1 : 3);
            Grid.SetRow(actions, wide ? 0 : 1);
        }
        Layout(WorkshopModsHost.ActualWidth - 20);
        row.SizeChanged += (_, args) => Layout(args.NewSize.Width);
        return row;
    }

    private void AddBatchTools(PackageSelection<WorkshopInstalledRecord> batch)
    {
        var sync = CreateActionButton(T("modsSyncToBuilds", "同步到其他仓库"), batch.Id + "Sync");
        batch.Action(sync, SyncModsAsync);
        void Add(string action, string key, string label) =>
            batch.Action(CreateActionButton(T(key, label), batch.Id + action), selected => ApplySelectionAsync(selected, action));
        Add("enable", "modsBulkEnable", "启用");
        Add("disable", "modsBulkDisable", "禁用");
        var update = CreateActionButton("", batch.Id + "update");
        batch.Action(update, selected => ApplySelectionAsync(selected.Where(HasUpdate).ToArray(), "update"));
        void RefreshBatchUpdate()
        {
            var selected = batch.Selected;
            // Component sets are scoped to an installation. Do not offer bulk cloning.
            sync.Visibility = selected.Any(IsPack) ? Visibility.Collapsed : Visibility.Visible;
            var updates = selected.Where(HasUpdate).ToArray();
            int count = updates.Length;
            string label = updates.Any(IsPack) ? ReviewPackUpdates(count)
                : string.Format(T("workshopModUpdateSelected", "更新所选（{0}）"), count);
            update.Content = label;
            AutomationProperties.SetName(update, label);
            update.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            batch.Tools.InvalidateMeasure();
        }
        batch.SelectionChanged += RefreshBatchUpdate;
        _refreshModTitles += RefreshBatchUpdate;
        RefreshBatchUpdate();
        Add("verify", "modsVerify", "校验文件");
        Add("repair", "modsBulkRepair", "修复");
        Add("remove", "workshopUninstall", "卸载");
        LauncherCornerStyle.Sweep(batch.Tools, _rounded);
    }

    private async Task ApplySelectionAsync(WorkshopInstalledRecord[] selection, string action)
    {
        if (_modActionBusy || XamlRoot is not { } root) return;
        _modActionBusy = true;
        var theme = DialogTheme;
        async Task Report(string body)
        {
            StatusText.Text = body;
            await LauncherDialog.ShowSerializedAsync(LauncherDialog.Create(root, theme, T("modsSection", "Mod"),
                LauncherDialog.Scroll(LauncherDialog.Text(body, theme)), closeButtonText: T("close", "关闭")), "mods");
        }
        try
        {
            if (action == "update")
            {
                if (CheckSelectedAsync is not null) await CheckSelectedAsync(selection);
                return;
            }
            if (action is "verify" or "repair")
            {
                if (action == "repair" && selection.Length == 1 && IsPack(selection[0]))
                {
                    await OpenPackAsync(selection[0], PackManageAction.Repair);
                    return;
                }
                // Inspect all selected records on verify. Only the component planner can
                // restore a pack, and each installation needs its own review.
                var targets = action == "repair" ? selection.Where(item => !IsPack(item)).ToArray() : selection;
                int skippedPacks = selection.Length - targets.Length;
                string packNote = PackText("请从各模组包的更多菜单中选择「修复组件」。", "請從各模組包的更多選單選取「修復元件」。",
                    "Choose Repair components from each pack’s More menu.", "各パックのメニューから「構成を修復」を選んでください。");
                if (skippedPacks > 0 && targets.Length == 0)
                {
                    await Report(packNote);
                    return;
                }
                var titles = targets.ToDictionary(item => item, ModTitle);
                var results = await Task.Run(() =>
                {
                    var failures = new List<string>();
                    int skipped = skippedPacks;
                    foreach (var item in LauncherWorkshopStore.OrderForRepair(targets))
                    {
                        var health = LauncherWorkshopStore.GetModHealth(item, true);
                        if (health == ModHealth.Ready) { if (action == "repair") skipped++; continue; }
                        string reason = health == ModHealth.Missing ? T("modsFileMissing", "文件缺失") : T("modsFileChanged", "文件冲突");
                        if (action == "repair" && health == ModHealth.Missing)
                        {
                            var repair = LauncherWorkshopStore.RepairMod(item, _language);
                            if (repair.Ok) continue;
                            reason = repair.Message;
                        }
                        failures.Add(titles[item] + " · " + reason);
                    }
                    return (failures, skipped);
                });
                if (action == "repair") { Refresh(); ModsChanged?.Invoke(this, EventArgs.Empty); }
                if (results.failures.Count == 0 && skippedPacks == 0)
                {
                    StatusText.Text = string.Format(T("modsBulkSummary", ""), selection.Length - results.skipped, results.skipped, 0);
                    return;
                }
                await Report(string.Format(T("modsBulkSummary", "已完成 {0} 项，跳过 {1} 项，失败 {2} 项。"),
                    selection.Length - results.failures.Count - results.skipped, results.skipped, results.failures.Count)
                    + (skippedPacks > 0 ? "\n" + packNote : "")
                    + (results.failures.Count == 0 ? "" : "\n" + string.Join("\n", results.failures)));
                return;
            }
            bool? enable = action == "remove" ? null : action == "enable";
            var records = selection.Where(r => enable is null || r.Enabled != enable).ToList();
            if (records.Count == 0) return;
            if (enable.HasValue && records.FirstOrDefault(item => IsPack(item) &&
                (PackFolder(item) is null || HealthOf(item) != ModHealth.Ready)) is { } blocked)
            {
                await Report($"{ModTitle(blocked)} · " + (PackBlock(blocked, HealthOf(blocked)) ?? T("modsFileMissing", "文件缺失")));
                return;
            }
            IReadOnlyList<WorkshopInstalledRecord>? approved = enable == true ? [] : await ConfirmImpactAsync(records, enable is null);
            if (approved is null) return;
            if (enable is null && approved.Count == 0)
            {
                var dialog = LauncherDialog.Create(root, theme, string.Format(T("modsBulkRemove", "卸载选中的 {0} 个 Mod？"), records.Count),
                    LauncherDialog.Scroll(LauncherDialog.Text(string.Join("\n", records.Select(r =>
                        $"{ModTitle(r)} · {r.TargetRepo} {r.TargetVersion}" +
                        (IsPack(r) ? $"\n{r.InstalledPath}\n{PackRemovalSummary(r)}" : ""))), theme)),
                    primaryButtonText: T("workshopUninstall", "卸载"), closeButtonText: T("cancel", "取消"),
                    defaultButton: ContentDialogButton.Close);
                if (await LauncherDialog.ShowSerializedAsync(dialog, "mods") != ContentDialogResult.Primary) return;
            }
            var companions = enable is null
                ? LauncherWorkshopStore.CaptureModCompanionMap(records, _catalog.Values.ToArray()) : null;
            var result = await Task.Run(() => LauncherWorkshopStore.ChangeMods(records, enable, approved, language: _language));
            Refresh();
            ModsChanged?.Invoke(this, EventArgs.Empty);
            StatusText.Text = result.Message;
            if (!result.Ok) await Report(result.Message);
            if (companions is not null && CompanionWorkshop is { } workshop)
                await workshop.PromptAndRemoveOrphanCompanionsAsync(root, theme, _language, T,
                    records.Select(r => r.Id).ToArray(), companions, s => SoundRequested?.Invoke(this, s));
        }
        catch (Exception error)
        {
            LauncherLog.Write("mods", $"Batch {action}: {error.Message}");
            StatusText.Text = T("modsActionFailed", "无法完成操作，请检查模组文件后重试。");
        }
        finally { _modActionBusy = false; }
    }
}
