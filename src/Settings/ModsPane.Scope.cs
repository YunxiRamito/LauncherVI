using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class ModsPane
{
    private readonly bool ModMotionEnabled = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
    private readonly Dictionary<WorkshopInstalledRecord, ModHealth> _health = [];
    private List<WorkshopInstalledRecord> _inventory = [];
    // Hidden installations still own their files when another EXE shares the folder.
    private IReadOnlyList<WorkshopInstalledRecord> _trackedFilesInventory = [];
    private HashSet<WorkshopInstalledRecord> _configurableRows = [];
    private Action? _refreshModTitles;
    private WorkshopInstalledRecord[] _scope = [];
    private WorkshopInstalledRecord[] _visibleMods = [];
    private bool _checkingUpdates;
    internal Func<Task>? RefreshUpdatesAsync { get; set; }
    private WorkshopInstalledRecord[] _missing = [];
    private IReadOnlyList<WorkshopModUpdate> _updates = [];
    private IReadOnlyDictionary<string, WorkshopItem> _catalog = new Dictionary<string, WorkshopItem>();
    private Button? _filter;
    private bool _showAllBuilds;
    private bool ShowDependencies => _filter == FilterDependencies;

    private ModHealth HealthOf(WorkshopInstalledRecord mod) =>
        _health.TryGetValue(mod, out var value) ? value : _health[mod] = LauncherWorkshopStore.GetModHealth(mod);

    private string ModTitle(WorkshopInstalledRecord mod) =>
        mod.SourceType == "workshop" ? WorkshopTitle(mod.Id, mod.EffectiveDisplayName) : mod.EffectiveDisplayName;

    // Older ledgers contain only the title in the installation language. A live catalog always wins.
    private string WorkshopTitle(string id, string fallback) =>
        _catalog.TryGetValue(id, out var item) ? item.LocalizedTitle(_language) : T("modsTitle." + id, fallback);

    private void ScopeBar_SizeChanged(object sender, SizeChangedEventArgs args) => LayoutScope();

    private void LayoutScope()
    {
        bool empty = EmptyLibrary.Visibility == Visibility.Visible;
        bool longLabels = _language is "en" or "ja";
        bool wide = !empty && ScopeBar.ActualWidth >= (longLabels ? 705 : 580);
        bool folderLabel = ScopeBar.ActualWidth >= (wide ? longLabels ? 930 : 735 : longLabels ? 465 : 380);
        OpenFolderButtonText.Visibility = folderLabel ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderButton.Background = (Brush)Resources[folderLabel ? "ModsCommandBrush" : "ModsTransparentBrush"];
        OpenFolderButton.BorderBrush = (Brush)Resources[folderLabel ? "ModsCommandStrokeBrush" : "ModsTransparentBrush"];
        Grid.SetColumnSpan(ScopeChoice, wide ? 1 : 2);
        Grid.SetColumn(ScopeCommands, wide ? 1 : 0);
        Grid.SetColumnSpan(ScopeCommands, wide ? 1 : 2);
        Grid.SetRow(ScopeCommands, wide ? 0 : 1);
        ScopeCommands.Margin = empty ? new Thickness(0, 54, 0, 34) : new Thickness(0, wide ? 0 : 8, 0, 0);
        AddCommands.HorizontalAlignment = empty ? HorizontalAlignment.Center : HorizontalAlignment.Left;
    }

    private bool HasOtherBuilds => !_showAllBuilds && _inventory.Count > 0 &&
        _scope.Length == 0 && string.IsNullOrWhiteSpace(ModSearch.Text);

    private void UpdateWorkshopLink()
    {
        string label = T("modsOpenWorkshop", "前往创意工坊");
        if (!_showAllBuilds && SelectedFolder()?.Build is { Source: not "custom" } build && _catalog.Count > 0)
        {
            // Count explicit catalog declarations. Installation still checks the package and dependencies.
            int count = _catalog.Values.Count(item => item.TargetRepos.Contains(build.Repo, StringComparer.OrdinalIgnoreCase));
            label = string.Format(PackText("前往工坊 · {0} 项适配", "前往工坊 · {0} 項適配",
                "Workshop · {0} for this port", "ワークショップ · 対応 {0} 件"), count);
        }
        OpenWorkshopButtonText.Text = label;
        AutomationProperties.SetName(OpenWorkshopButton, label);
    }

    private bool HasTransferSource()
    {
        if (_showAllBuilds || SelectedFolder()?.Build is not { } build || !string.IsNullOrWhiteSpace(ModSearch.Text) ||
            _filter != FilterAll) return false;
        var sources = _folders.Select(f => f.Build).OfType<InstalledBuild>()
            .Where(b => b.Repo.Equals(build.Repo, StringComparison.OrdinalIgnoreCase) &&
                string.CompareOrdinal(b.InstalledAt, build.InstalledAt) < 0)
            .Select(b => new ModTargetBuild(b.Repo, b.Version, b.BuildId, b.Directory, b.FileName)).ToArray();
        if (sources.Length == 0) return false;
        var current = _scope.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _inventory.Any(m => !IsPack(m) && !current.Contains(m.Id) &&
            sources.Any(source => LauncherWorkshopStore.MatchesTargetBuild(m, source)));
    }

    private void ShowInventoryState()
    {
        SyncHint.Visibility = HasTransferSource() ? Visibility.Visible : Visibility.Collapsed;
        // _scope already includes the search query. A failed search or another
        // folder must never hide the controls needed to get back to the list.
        bool filtered = !string.IsNullOrWhiteSpace(ModSearch.Text) || _filter != FilterAll;
        bool hasLocal = LocalFilesExpander.Visibility == Visibility.Visible;
        bool empty = _inventory.Count == 0 && !hasLocal && !filtered;
        EmptyLibrary.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        UpdateBar.Visibility = FilterBar.Visibility = _inventory.Count == 0 && !filtered
            ? Visibility.Collapsed : Visibility.Visible;
        NoMatches.Visibility = !HasOtherBuilds && _visibleMods.Length == 0 && (filtered || (!empty && !hasLocal))
            ? Visibility.Visible : Visibility.Collapsed;
        HeaderCard.BorderThickness = new Thickness(0, 0, 0, empty ? 0 : 1);
        ImportLocalButton.MinHeight = OpenWorkshopButton.MinHeight = empty ? 42 : 34;
        LayoutScope();
    }

    private void UpdateBar_SizeChanged(object sender, SizeChangedEventArgs args) => LayoutUpdates();

    private void LayoutUpdates()
    {
        bool longLabels = _language is "en" or "ja";
        ModSearch.PlaceholderText = UpdateBar.ActualWidth >= (longLabels ? 760 : 535)
            ? T("modsSearch", "搜索名称或 ID，勾选后可同步到其他仓库")
            : T("modsSearchShort", "搜索名称或 ID");
        bool wide = UpdateBar.ActualWidth >= (longLabels ? 560 : 440);
        Grid.SetColumnSpan(ModSearch, wide ? 1 : 2);
        Grid.SetRow(UpdateCommands, wide ? 0 : 1);
        Grid.SetColumn(UpdateCommands, wide ? 1 : 0);
        Grid.SetColumnSpan(UpdateCommands, wide ? 1 : 2);
        UpdateCommands.Margin = new Thickness(0, wide ? 0 : 6, 0, 0);
        bool inline = UpdateBar.ActualWidth >= (longLabels ? 680 : 540);
        Grid.SetColumnSpan(Filters, inline ? 1 : 2);
        Grid.SetRow(UpdateSummary, inline ? 0 : 1);
        Grid.SetColumn(UpdateSummary, inline ? 1 : 0);
        Grid.SetColumnSpan(UpdateSummary, inline ? 1 : 2);
    }

    private WorkshopModUpdate? UpdateFor(WorkshopInstalledRecord record) => _updates.FirstOrDefault(update => update.Matches(record));
    private bool HasUpdate(WorkshopInstalledRecord record) => UpdateFor(record) is not null;

    internal void SetCatalog(IReadOnlyList<WorkshopItem> catalog, IReadOnlyList<WorkshopModUpdate> updates)
    {
        // Background checks must not discard a selection or close an expanded section.
        _catalog = catalog.Where(item => item.Kind == "mod").DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        _pluginCatalog = catalog.Where(item => item.Kind == "plugin").ToArray();
        var previous = _updates;
        _updates = updates;
        if (!IsModsPageActive) return;
        ResolveCompanionHints();
        if ((_filter == FilterUpdates && _scope.Any(m => previous.Any(u => u.Matches(m)) != HasUpdate(m))) ||
            (_scope.Length == 0 && !string.IsNullOrWhiteSpace(ModSearch.Text)))
            RenderResults();
        else
        {
            _refreshModTitles?.Invoke();
            UpdateCounts();
        }
    }

    private bool InScope(WorkshopInstalledRecord mod)
    {
        if (_showAllBuilds) return true;
        var folder = SelectedFolder();
        if (folder?.Build is not { } build)
            return !IsPack(mod) && folder != null && LauncherWorkshopRegistry.SameNormalizedPath(mod.InstalledPath, folder.Path);
        var target = new ModTargetBuild(build.Repo, build.Version, build.BuildId, build.Directory, build.FileName);
        return IsPack(mod) ? LauncherWorkshopStore.MatchesPackTarget(mod, target)
            : LauncherWorkshopStore.MatchesTargetBuild(mod, target);
    }

    private List<WorkshopInstalledRecord> FilterInventory(List<WorkshopInstalledRecord> all)
    {
        _filter ??= FilterAll;
        string query = ModSearch.Text.Trim();
        _scope = all.Where(mod => InScope(mod) && (query.Length == 0 ||
            ModTitle(mod).Contains(query, StringComparison.OrdinalIgnoreCase) ||
            mod.EffectiveDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            mod.Id.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        var filtered = _scope.Where(mod =>
            _filter == FilterAll || (_filter == FilterEnabled && mod.Enabled && HealthOf(mod) == ModHealth.Ready) ||
            (_filter == FilterUpdates && HasUpdate(mod)) || (_filter == FilterIssues && HealthOf(mod) != ModHealth.Ready) ||
            (ShowDependencies && IsSharedDependency(mod, all))).ToList();
        _visibleMods = filtered.ToArray();
        UpdateCounts();
        _missing = filtered.Where(m => HealthOf(m) == ModHealth.Missing).ToArray();
        IssueSummary.Visibility = _missing.Length > 0 && !_showAllBuilds ? Visibility.Visible : Visibility.Collapsed;
        IssueLabel.Text = string.Format(T("modsMissingCount", "{0} 个 Mod 缺少文件"), _missing.Length);
        return filtered;
    }

    private void UpdateCounts()
    {
        UpdateWorkshopLink();
        void Set(Button button, string label, int count)
        {
            button.Content = $"{label}  {count}";
            button.Style = (Style)Resources[button == _filter ? "ModsAccentButtonStyle" : "ModsSecondaryButtonStyle"];
            AutomationProperties.SetName(button, $"{label} {count}");
        }
        Set(FilterAll, T("modsFilterAll", "全部"), _scope.Length);
        Set(FilterEnabled, T("modsFilterEnabled", "已启用"), _scope.Count(m => m.Enabled && HealthOf(m) == ModHealth.Ready));
        Set(FilterUpdates, T("modsFilterUpdates", "可更新"), _scope.Count(HasUpdate));
        Set(FilterIssues, T("modsFilterIssues", "异常"), _scope.Count(m => HealthOf(m) != ModHealth.Ready));
        Set(FilterDependencies, T("modsFilterDeps", "前置"), _scope.Count(m => IsSharedDependency(m, _inventory)));
        UpdateCommandsState();
    }

    private void UpdateCommandsState(bool checkedNow = false, bool failed = false)
    {
        var targets = WorkshopModUpdate.InScope(_updates, _visibleMods);
        int mods = WorkshopModUpdate.ModCount(targets);
        CheckScope.IsEnabled = !_checkingUpdates && _inventory.Any(m => m.SourceType == "workshop");
        UpdateScope.IsEnabled = !_checkingUpdates && targets.Length > 0;
        UpdateScope.Visibility = targets.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool review = targets.Any(t => IsPack(t.Installed));
        string updateLabel = review ? ReviewPackUpdates(targets.Length) : string.Format(T("modsUpdateAll", "全部更新 ({0})"), targets.Length);
        UpdateScope.Content = updateLabel;
        AutomationProperties.SetName(UpdateScope, updateLabel);
        // The parent uses an Auto column. Give both star columns the same finite allocation.
        double commandWidth = _language switch { "en" => 132, "ja" => 118, _ => 96 };
        if (review) commandWidth += 16;
        UpdateCommands.Width = targets.Length > 0 ? 2 * commandWidth + 6 : commandWidth;
        UpdateCommands.ColumnDefinitions[1].Width = targets.Length > 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        UpdateCommands.ColumnSpacing = targets.Length > 0 ? 6 : 0;
        UpdateSummary.Text = _checkingUpdates ? T("updateChecking", "正在检查更新…")
            : failed ? T("modsCheckFailed", "无法核对模组状态，请稍后重试。")
            : targets.Length > 0 ? string.Format(T("modsUpdateScope", "{0} 个模组，涉及 {1} 份安装"), mods, targets.Length)
            : checkedNow ? T("modsNoVisibleUpdates", "当前列表没有可用更新。") : "";
        LayoutUpdates();
    }

    private void OnModToggled()
    {
        _health.Clear();
        if (_filter == FilterEnabled) RenderResults();
        else UpdateCounts();
    }

    private void RenderResults()
    {
        RenderWorkshopMods();
        RenderRememberedExtras();
        ShowInventoryState();
    }

    private void Filter_Click(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, _filter)) return;
        _filter = (Button)sender;
        SoundRequested?.Invoke(this, "select");
        RenderResults();
    }

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        if (!_syncingCombo && _text != null) RenderResults();
    }

    private async void CheckScope_Click(object sender, RoutedEventArgs args)
    {
        if (_checkingUpdates || _modActionBusy || RefreshUpdatesAsync is not { } refresh) return;
        SoundRequested?.Invoke(this, "selected");
        _checkingUpdates = true;
        UpdateCommandsState();
        bool failed = false;
        try { await refresh(); }
        catch (Exception error)
        {
            failed = true;
            LauncherLog.Write("mods", $"Update check failed: {error.Message}");
        }
        finally
        {
            _checkingUpdates = false;
            UpdateCommandsState(checkedNow: true, failed: failed);
        }
    }

    private async void UpdateScope_Click(object sender, RoutedEventArgs args)
    {
        var targets = _visibleMods.Where(HasUpdate).ToArray();
        if (targets.Length == 0 || _modActionBusy || _checkingUpdates) return;
        SoundRequested?.Invoke(this, "selected");
        await ApplySelectionAsync(targets, "update");
    }

    private async void RepairMissing_Click(object sender, RoutedEventArgs args)
    {
        if (!_showAllBuilds && _missing.Length > 0) await ApplySelectionAsync(_missing, "repair");
    }
}
