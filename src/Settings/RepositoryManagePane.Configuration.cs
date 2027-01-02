using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class RepositoryManagePane
{
    private LauncherJobManager _jobs = null!;
    private LaunchExtraChoices _choices = null!;
    private InstalledBuild? _activeTarget;
    private RepositoryVersion? _contract;
    private RepositoryConfiguration? _config;
    private readonly List<(CheckBox Box, PendingRepositoryExtra Item)> _checks = [];
    private readonly Dictionary<string, InstalledBuild> _pickedBuilds = new(StringComparer.OrdinalIgnoreCase);
    private MenuFlyout? _buildMenu;
    private CancellationTokenSource? _request;
    private LauncherJob? _applying;
    private bool _bindingPreferences;
    private string _feedback = "";
    private Storyboard? _sectionTransition;

    private void LocalizeConfig()
    {
        ComponentsTab.Text = _loc("modsExtrasTitle");
        ModsTab.Text = _loc("extraSectionModsTitle");
        MaintenanceTab.Text = _loc("repoConfigMaintenance");
        ReviewPrevious.Content = _loc("repoConfigReviewPrevious");
        ToolTipService.SetToolTip(ApplyConfig, _loc("repoConfigApplyHint"));
        AutomationProperties.SetName(Sections, _loc("repoManageHeading"));
        RememberModsLabel.Text = _loc("repoConfigRememberMods");
        RemoveOldLabel.Text = _loc("repoConfigRemoveOld");
        AutomationProperties.SetName(RememberMods, RememberModsLabel.Text);
        AutomationProperties.SetName(RemoveOld, RemoveOldLabel.Text);
        ToolTipService.SetToolTip(RememberMods, _loc("repoConfigRememberModsHint"));
        ToolTipService.SetToolTip(RemoveOld, _loc("repoConfigRemoveOldHint"));
        if (Sections.SelectedIndex < 0) Sections.SelectedIndex = 0;
        if (_applying == null) ResetConfig();
    }

    private void ResetConfig()
    {
        _request?.Cancel();
        _request = null;
        _applying?.Cancel();
        _config = null;
        _contract = null;
        _activeTarget = null;
        _feedback = "";
        ModChoices.Content = null;
        ComponentChoices.Children.Clear();
        ComponentInventory.Children.Clear();
        _checks.Clear();
    }

    private static bool SameBuild(InstalledBuild? a, InstalledBuild b) => a != null && Same(a.Repo, b.Repo) &&
        Same(a.Version, b.Version) && Same(a.BuildId, b.BuildId) && Same(a.Directory, b.Directory) &&
        Same(a.FileName, b.FileName) && Same(a.Sha256, b.Sha256) && Same(a.Source, b.Source);

    private bool IsLaunchBuild(InstalledBuild build) => _access.Current.FindInstalled(build.Repo) is { } current &&
        Same(current.Version, build.Version) && Same(current.PortDir, build.Directory);

    private InstalledBuild? TargetOf(LocalRepository repository)
    {
        if (_pickedBuilds.TryGetValue(repository.Repo, out var chosen))
        {
            var match = repository.Targets.FirstOrDefault(t => SameBuild(chosen, t));
            if (match != null) return match;
            _pickedBuilds.Remove(repository.Repo);
        }
        return repository.Targets.FirstOrDefault(IsLaunchBuild) ?? repository.Targets.FirstOrDefault();
    }

    private string BuildLabel(LocalRepository repository, InstalledBuild build)
    {
        var record = (_repos.Current ?? _catalog)?.Find(repository.Repo);
        string label = LabelOf(record, build.Version);
        return repository.Targets.Any(t => !SameBuild(t, build) && Same(LabelOf(record, t.Version), label))
            ? $"{label} · {build.BuildId}" : label;
    }

    private Button? BuildButton() => List.SelectedIndex >= 0 &&
        List.ContainerFromIndex(List.SelectedIndex) is ListViewItem { ContentTemplateRoot: FrameworkElement row }
        ? row.FindName("BuildButton") as Button : null;

    private void ChooseBuild_Click(object sender, RoutedEventArgs args)
    {
        if (!_active || _busy || sender is not Button { DataContext: RepoManageListItem item } button ||
            !_items.Contains(item)) return;
        List.SelectedItem = item;
        var repository = _repositories.FirstOrDefault(r => Same(r.Repo, item.Repo));
        if (repository == null || repository.Targets.Count < 2) return;
        _buildMenu?.Hide();
        var menu = _buildMenu = new MenuFlyout();
        foreach (var build in repository.Targets.OrderByDescending(IsLaunchBuild).ThenByDescending(t => t.Version))
        {
            string label = LabelOf((_repos.Current ?? _catalog)?.Find(build.Repo), build.Version);
            string title = $"{label} · {build.BuildId}";
            if (IsLaunchBuild(build)) title += " · " + _loc("repoConfigLaunchVersion");
            var entry = new MenuFlyoutItem { Text = title };
            if (SameBuild(_activeTarget, build)) entry.Icon = new SymbolIcon(Symbol.Accept);
            AutomationProperties.SetAutomationId(entry, $"RepositoryBuild_{build.Version}_{build.BuildId}");
            entry.Click += (_, _) => SelectBuild(build);
            menu.Items.Add(entry);
        }
        LauncherDialog.ApplyFlyoutPalette(menu, DialogTheme());
        menu.Closed += (_, _) => { if (_buildMenu == menu) _buildMenu = null; };
        menu.ShowAt(button);
    }

    private void SelectBuild(InstalledBuild build)
    {
        if (!_active || _busy || !Same(_focusRepo, build.Repo) || List.SelectedItem is not RepoManageListItem row ||
            !Same(row.Repo, build.Repo)) return;
        var repo = _repositories.FirstOrDefault(r => Same(r.Repo, build.Repo));
        if (repo == null || !repo.Targets.Any(t => SameBuild(t, build))) return;
        _pickedBuilds[build.Repo] = build;
        row.CurrentLine = BuildLabel(repo, build);
        if (List.ContainerFromItem(row) is ListViewItem container) AutomationProperties.SetName(container, row.AutomationName);
        if (Sections.SelectedIndex == 2) Sections.SelectedIndex = 0;
        UpdateTarget();
    }

    private void BindTargets(LocalRepository? repository)
    {
        RepositoryPreferences.Visibility = Sections.Visibility = repository == null ? Visibility.Collapsed : Visibility.Visible;
        if (repository == null) { ConfigCommands.Visibility = Visibility.Collapsed; ResetConfig(); return; }
        UpdateTarget();
    }

    private void UpdateTarget()
    {
        var repository = _repositories.FirstOrDefault(r => Same(r.Repo, _focusRepo));
        var target = repository == null ? null : TargetOf(repository);
        var contract = (_repos.Current ?? _catalog)?.Find(_focusRepo)?.Versions.FirstOrDefault(v =>
            target != null && Same(v.Name, target.Version));
        if (target == null || !SameBuild(_activeTarget, target) || !ReferenceEquals(contract, _contract))
        {
            ResetConfig();
            _activeTarget = target;
            _contract = contract;
        }
        SyncPreferences();
        ShowSection();
    }

    private void SyncPreferences()
    {
        _bindingPreferences = true;
        try
        {
            RememberMods.IsOn = _config?.RemembersMods ?? true;
            RememberMods.IsEnabled = _config != null && !_busy;
            RemoveOld.IsOn = RepositoryExtras.RemoveOldEnabled(_access.Current.LaunchProfileFor(_focusRepo));
            ReviewPrevious.Visibility = RemoveOld.IsOn && HasPreviousBuild(_focusRepo) ? Visibility.Visible : Visibility.Collapsed;
            ReviewPrevious.IsEnabled = !_busy && _request == null;
            RemoveOld.IsEnabled = !_busy && _request == null &&
                _access.Current.FindInstalled(_focusRepo) is { IsBuilt: false, IsAdopted: false };
        }
        finally { _bindingPreferences = false; }
    }

    private async void ReviewPrevious_Click(object sender, RoutedEventArgs args)
    {
        if (!_active || _busy || _request != null || !RemoveOld.IsOn) return;
        await ReviewPreviousBuildAsync(_focusRepo);
        if (_active) SyncPreferences();
    }

    private void PreferenceChanged(object sender, RoutedEventArgs args)
    {
        if (_bindingPreferences || !_active || _busy || _focusRepo.Length == 0) return;
        bool saved = _config != null
            ? _config.ChangePreference(ReferenceEquals(sender, RememberMods) ? RememberMods.IsOn : null, RemoveOld.IsOn)
            : ReferenceEquals(sender, RemoveOld) && _choices.SetRemoveOld(_focusRepo, RemoveOld.IsOn);
        if (!saved) Notice(_loc("repoConfigSaveFailed"));
        SyncPreferences();
    }

    private void SectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_active || Sections.SelectedIndex < 0) return;
        if (_config != null) _feedback = "";
        ShowSection();
        _sectionTransition?.Stop();
        if (_reduceMotion || IsHighContrast()) return;
        var fade = new DoubleAnimation
        {
            From = 0.45, To = 1, Duration = TimeSpan.FromMilliseconds(167),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, DetailCard);
        Storyboard.SetTargetProperty(fade, "Opacity");
        _sectionTransition = new Storyboard { Children = { fade } };
        _sectionTransition.Begin();
    }

    private void ShowSection()
    {
        bool maintenance = Sections.SelectedIndex == 2;
        VersionSection.Visibility = StorageSummaryCard.Visibility = HealthCheckCard.Visibility =
            UninstallButton.Visibility = maintenance ? Visibility.Visible : Visibility.Collapsed;
        ConfigPanel.Visibility = maintenance ? Visibility.Collapsed : Visibility.Visible;
        if (maintenance) { ConfigCommands.Visibility = Visibility.Collapsed; return; }
        if (_activeTarget != null && _contract != null && _config == null && _request == null &&
            _applying == null && _feedback.Length == 0) _ = LoadConfigAsync(_activeTarget, _contract);
        RenderConfig();
    }

    private TextBlock ComponentHeading(string title, int count) => new()
    {
        Text = $"{title} ({count})", FontSize = 14, FontWeight = FontWeights.SemiBold,
        Foreground = _textBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 2),
    };

    private void ShowComponentInventory(RepositoryConfiguration config)
    {
        ComponentInventory.ChildrenTransitions = _reduceMotion || IsHighContrast() ? null
            : new TransitionCollection { new AddDeleteThemeTransition(), new RepositionThemeTransition() };
        foreach (var group in config.Components.GroupBy(item => item.RequiredStatus != null))
        {
            string heading = _loc(group.Key ? "requiredExtraTitle" : "repoManageStatusInstalled");
            ComponentInventory.Children.Add(ComponentHeading(heading, group.Count()));
            foreach (var item in group)
            {
                var detail = new StackPanel { Spacing = 3 };
                detail.Children.Add(new TextBlock
                {
                    Text = item.Title, FontSize = 14, FontWeight = FontWeights.SemiBold,
                    Foreground = _textBrush, TextWrapping = TextWrapping.Wrap,
                });
                if (item.Description.Length > 0) detail.Children.Add(new TextBlock
                {
                    Text = item.Description, FontSize = 12, Foreground = _mutedBrush, TextWrapping = TextWrapping.Wrap,
                });
                if (item.RequiredStatus != null) detail.Children.Add(new TextBlock
                {
                    Text = item.RequiredStatus, FontSize = 12, Foreground = _textBrush, TextWrapping = TextWrapping.Wrap,
                });
                var row = new Border
                {
                    Child = detail, MinHeight = 48, Padding = new Thickness(16, 12, 16, 12),
                    Background = _rowNormalBrush, BorderBrush = _lineBrush,
                    BorderThickness = new Thickness(1), CornerRadius = FieldCorner,
                };
                AutomationProperties.SetAutomationId(row, (group.Key ? "RepositoryRequired_" : "RepositoryInstalled_") + item.Id);
                AutomationProperties.SetName(row, $"{item.Title} · {item.RequiredStatus ?? heading}");
                ComponentInventory.Children.Add(row);
            }
        }
    }

    private async Task LoadConfigAsync(InstalledBuild target, RepositoryVersion contract)
    {
        using var request = new CancellationTokenSource();
        _request = request;
        try
        {
            var config = new RepositoryConfiguration(target, contract, _transfers, _choices, _launcherText!, _access);
            bool ready = await config.LoadAsync(request.Token);
            if (request.IsCancellationRequested || !_active || _request != request) return;
            if (!ready) { _feedback = _loc("repoConfigUnavailable"); return; }
            var theme = LauncherDialogTheme.FromBrushes(_cardBrush, _lineBrush, _textBrush, _textBrush,
                _mutedBrush, _accentBrush, _rounded);
            var pending = config.Items.Where(i => !i.Extra.IsMod).ToArray();
            if (pending.Length > 0)
                ComponentChoices.Children.Add(ComponentHeading(_loc("extraSectionComponentsTitle"), pending.Length));
            foreach (var item in pending)
            {
                var detail = new StackPanel { Spacing = 3 };
                detail.Children.Add(new TextBlock
                {
                    Text = item.Title + (item.SizeBytes > 0 ? "  ·  " + LauncherPaths.FormatBytes(item.SizeBytes) : ""),
                    FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = _textBrush, TextWrapping = TextWrapping.Wrap,
                });
                if (item.Description.Length > 0) detail.Children.Add(new TextBlock
                {
                    Text = item.Description, FontSize = 12, Foreground = _mutedBrush, TextWrapping = TextWrapping.Wrap,
                });
                var box = new CheckBox
                {
                    Content = detail, MinWidth = 0, IsChecked = config.CheckedIds.Contains(item.Extra.Id),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                };
                AutomationProperties.SetAutomationId(box, "RepositoryExtra_" + item.Extra.Id);
                AutomationProperties.SetName(box, item.Title);
                box.Click += (_, _) => UpdateSelectionSummary();
                _checks.Add((box, item));
                ComponentChoices.Children.Add(new Border
                {
                    Child = box, Padding = new Thickness(12, 8, 12, 8), Background = _rowNormalBrush,
                    BorderBrush = _lineBrush, BorderThickness = new Thickness(1), CornerRadius = FieldCorner,
                });
            }
            ShowComponentInventory(config);
            var mods = config.Items.Where(i => i.Extra.IsMod).ToArray();
            if (mods.Length > 0) ModChoices.Content = new ExtraGallery(mods, _launcherText!, theme, config.CheckedIds, UpdateSelectionSummary);
            LauncherCornerStyle.Sweep(ConfigPanel, _rounded);
            _config = config;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (request != _request) return;
            LauncherLog.Write("extras", error.GetType().Name);
            _feedback = _loc("repoConfigFailed");
        }
        finally
        {
            if (_request == request) { _request = null; RenderConfig(); }
        }
    }

    private PendingRepositoryExtra[] SelectedExtras() => _checks.Where(i => i.Box.IsChecked == true)
        .Select(i => i.Item).Concat((ModChoices.Content as ExtraGallery)?.Selected ?? []).ToArray();

    private void UpdateSelectionSummary()
    {
        var selected = SelectedExtras();
        int count = selected.Count(i => !i.Extra.IsMod);
        SelectionSummary.Text = string.Format(_loc("extraGallerySummary"), count, selected.Length - count);
        SelectionSummary.Visibility = selected.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplyConfig.Content = _loc(_applying == null ? "repoConfigApply" : "cancel");
    }

    private void RenderConfig()
    {
        bool mods = Sections.SelectedIndex == 1;
        bool applying = _applying != null;
        bool loading = _request != null;
        bool any = _config?.Items.Any(i => i.Extra.IsMod == mods) == true;
        ConfigProgress.Visibility = applying || loading ? Visibility.Visible : Visibility.Collapsed;
        ConfigCommands.Visibility = Sections.SelectedIndex != 2 && _config?.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ComponentChoices.Visibility = !mods && any ? Visibility.Visible : Visibility.Collapsed;
        ModChoices.Visibility = mods && any ? Visibility.Visible : Visibility.Collapsed;
        bool inventory = !mods && _config?.Components.Count > 0;
        ComponentInventory.Visibility = inventory ? Visibility.Visible : Visibility.Collapsed;
        var installed = mods ? _config?.InstalledMods ?? [] : [];
        InstalledSummary.Visibility = installed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InstalledSummary.Text = _loc("repoManageStatusInstalled") + " · " + string.Join(" · ", installed);
        ConfigStatus.Text = _feedback.Length > 0 ? _feedback : loading ? _loc("repoConfigLoading")
            : _config == null ? _loc("repoConfigUnavailable")
            : mods && !_config.CatalogAvailable ? _loc("repoConfigOffline")
            : any || inventory || installed.Count > 0 ? "" : _loc("repoConfigEmpty");
        ConfigStatus.Visibility = ConfigStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncPreferences();
        foreach (var (box, _) in _checks) box.IsEnabled = !applying;
        ModChoices.IsEnabled = !applying;
        UpdateSelectionSummary();
    }

    private async void ApplyConfig_Click(object sender, RoutedEventArgs args)
    {
        if (_applying is { } running) { running.Cancel(); return; }
        if (!_active || _busy || _config is not { } config || _activeTarget is not { } target ||
            (_repos.Current ?? _catalog) is not { } catalog) return;
        using var lease = _deployment.TryEnter();
        if (lease == null || PortInUse?.Invoke() == true) { _feedback = _loc("shaderCleanupBusy"); RenderConfig(); return; }
        var selected = SelectedExtras();
        var job = _applying = _jobs.Start("extras", _loc("repoConfigApply"), target.Repo);
        _busy = true;
        Sections.IsEnabled = List.IsEnabled = SearchBox.IsEnabled = RefreshButton.IsEnabled = ImportLocalButton.IsEnabled = false;
        _feedback = _loc("repoConfigLoading");
        RenderConfig();
        bool Current() => _active && _config == config && ReferenceEquals(catalog, _repos.Current ?? _catalog)
            && SameBuild(_activeTarget, target) && PortInUse?.Invoke() != true;
        string? failure;
        try
        {
            failure = await config.ApplyAsync(catalog, job, selected, Current,
                message => { if (Current()) ConfigStatus.Text = message; }, job.Token);
            job.Finish(failure == null ? LauncherJobState.Done : LauncherJobState.Failed, error: failure);
        }
        catch (OperationCanceledException)
        {
            failure = _loc("consoleStateCancelled");
            job.Finish(LauncherJobState.Cancelled);
        }
        catch (Exception error)
        {
            failure = _loc("repoConfigFailed");
            job.Log(error.GetType().Name, "error");
            job.Finish(LauncherJobState.Failed, error: failure);
        }
        finally
        {
            _applying = null;
            _busy = false;
            Sections.IsEnabled = List.IsEnabled = SearchBox.IsEnabled = RefreshButton.IsEnabled = ImportLocalButton.IsEnabled = true;
        }
        if (!_active) return;
        if (_config != config) { UpdateTarget(); return; }
        if (failure == null || config.IsStale || job.State == LauncherJobState.Cancelled)
        {
            ResetConfig();
            UpdateTarget();
        }
        _feedback = failure ?? _loc("repoConfigSaved");
        RenderConfig();
    }

    private static void AddConfigStops(DependencyObject root, List<Control> stops)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { Visibility: Visibility.Collapsed } or Control { IsEnabled: false }) continue;
            if (child is Control { IsTabStop: true } control && control is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or TextBox or ComboBox)
            {
                if (!stops.Contains(control)) stops.Add(control);
            }
            else AddConfigStops(child, stops);
        }
    }
}
