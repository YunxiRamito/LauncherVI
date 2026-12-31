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
    private InstalledBuild[] _targets = [];
    private CancellationTokenSource? _request;
    private LauncherJob? _applying;
    private bool _bindingTargets;
    private string _feedback = "";
    private Storyboard? _sectionTransition;

    private void LocalizeConfig()
    {
        ComponentsTab.Text = _loc("extraSectionComponentsTitle");
        ModsTab.Text = _loc("extraSectionModsTitle");
        MaintenanceTab.Text = _loc("repoConfigMaintenance");
        BuildPicker.Header = _loc("repoConfigTarget");
        AutomationProperties.SetName(Sections, _loc("repoManageHeading"));
        AutomationProperties.SetName(BuildPicker, _loc("repoConfigTarget"));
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
        _checks.Clear();
    }

    private static bool SameBuild(InstalledBuild? a, InstalledBuild b) => a != null && Same(a.Repo, b.Repo) &&
        Same(a.Version, b.Version) && Same(a.BuildId, b.BuildId) && Same(a.Directory, b.Directory) &&
        Same(a.FileName, b.FileName) && Same(a.Sha256, b.Sha256) && Same(a.Source, b.Source);

    private void BindTargets(LocalRepository? repository)
    {
        Sections.Visibility = repository == null ? Visibility.Collapsed : Visibility.Visible;
        if (repository == null) { ResetConfig(); return; }
        var current = _access.Current.FindInstalled(repository.Repo);
        bool Active(InstalledBuild target) => current != null && Same(current.Version, target.Version) &&
            Same(current.PortDir, target.Directory);
        _bindingTargets = true;
        try
        {
            _targets = repository.Targets.OrderByDescending(Active).ThenByDescending(t => t.Version).ToArray();
            int index = Array.FindIndex(_targets, t => SameBuild(_activeTarget, t));
            BuildPicker.ItemsSource = _targets.Select(t => string.Join(" · ", new[]
            {
                LabelOf((_repos.Current ?? _catalog)?.Find(t.Repo), t.Version), t.BuildId, Active(t) ? _loc("repoManageStatusCurrent") : ""
            }.Where(s => s.Length > 0))).ToArray();
            BuildPicker.SelectedIndex = _targets.Length == 0 ? -1 : Math.Max(index, 0);
        }
        finally { _bindingTargets = false; }
        UpdateTarget();
    }

    private void BuildChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_bindingTargets && _active && !_busy) UpdateTarget();
    }

    private void UpdateTarget()
    {
        var target = _targets.ElementAtOrDefault(BuildPicker.SelectedIndex);
        var contract = (_repos.Current ?? _catalog)?.Find(_focusRepo)?.Versions.FirstOrDefault(v =>
            target != null && Same(v.Name, target.Version));
        if (target == null || !SameBuild(_activeTarget, target) || !ReferenceEquals(contract, _contract))
        {
            ResetConfig();
            _activeTarget = target;
            _contract = contract;
            ConfigDirectory.Text = target?.Directory ?? "";
        }
        ShowSection();
    }

    private void SectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_active || _bindingTargets || Sections.SelectedIndex < 0) return;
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
        if (maintenance) return;
        if (_activeTarget != null && _contract != null && _config == null && _request == null &&
            _applying == null && _feedback.Length == 0) _ = LoadConfigAsync(_activeTarget, _contract);
        RenderConfig();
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
            foreach (var item in config.Items.Where(i => !i.Extra.IsMod))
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
        if (_applying == null) ApplyConfig.Content = _loc(selected.Length == 0 ? "repoConfigRemember" : "repoConfigApply");
    }

    private void RenderConfig()
    {
        bool mods = Sections.SelectedIndex == 1;
        bool applying = _applying != null;
        bool loading = _request != null;
        bool any = _config?.Items.Any(i => i.Extra.IsMod == mods) == true;
        ConfigProgress.Visibility = applying || loading ? Visibility.Visible : Visibility.Collapsed;
        ConfigCommands.Visibility = _config?.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ComponentChoices.Visibility = !mods && any ? Visibility.Visible : Visibility.Collapsed;
        ModChoices.Visibility = mods && any ? Visibility.Visible : Visibility.Collapsed;
        var installed = _config?.Installed(mods) ?? [];
        InstalledSummary.Visibility = installed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InstalledSummary.Text = _loc("repoManageStatusInstalled") + " · " + string.Join(" · ", installed);
        ConfigStatus.Text = _feedback.Length > 0 ? _feedback : loading ? _loc("repoConfigLoading")
            : _config == null ? _loc("repoConfigUnavailable")
            : mods && !_config.CatalogAvailable ? _loc("repoConfigOffline")
            : any ? _loc("repoConfigHint") : _loc("repoConfigEmpty");
        BuildPicker.IsEnabled = !applying && _targets.Length > 1;
        foreach (var (box, _) in _checks) box.IsEnabled = !applying;
        ModChoices.IsEnabled = !applying;
        if (applying) ApplyConfig.Content = _loc("cancel");
        UpdateSelectionSummary();
    }

    private async void ApplyConfig_Click(object sender, RoutedEventArgs args)
    {
        if (_applying is { } running) { running.Cancel(); return; }
        if (!_active || _busy || _config is not { } config || _activeTarget is not { } target ||
            (_repos.Current ?? _catalog) is not { } catalog) return;
        using var lease = _deployment.TryEnter();
        if (lease == null || PortInUse?.Invoke() == true) { ConfigStatus.Text = _loc("shaderCleanupBusy"); return; }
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
