using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    private enum ContentFilter { All, Repositories, Plugins, Mods }
    private ContentFilter _contentFilter;
    private readonly List<Button> _contentFilters = [];
    private IReadOnlyList<WorkshopItem> _updateCatalog = [];
    private IReadOnlyList<WorkshopPluginUpdate> _pluginUpdates = [];
    private IReadOnlyList<WorkshopModUpdate> _modUpdates = [];
    private int _repositoryUpdateCount, _workshopChecks;
    private bool _workshopChecked, _applyingContent, _updateMotionAttached;
    private DateTimeOffset? _lastWorkshopCheckAt;
    private string _workshopFailure = "", _operationMessage = "";

    internal event Action<FrameworkElement>? TaskCenterRequested;

    private void InitializeUpdateCenter()
    {
        TaskCenterButton.Click += (_, _) => TaskCenterRequested?.Invoke(TaskCenterButton);
        foreach (var filter in Enum.GetValues<ContentFilter>())
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                MinHeight = 34, Padding = new Thickness(5, 4, 5, 4), BorderThickness = new Thickness(1),
                FontSize = 13, CornerRadius = new CornerRadius(6),
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center }
            };
            AutomationProperties.SetAutomationId(button, "UpdateFilter" + filter);
            SetPanelControlStates(button);
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6));
            button.Click += (_, _) =>
            {
                if (_contentFilter == filter) return;
                _contentFilter = filter;
                NotificationSoundRequested?.Invoke(this, "selected");
                RefreshUpdateFilters();
            };
            _contentFilters.Add(button);
            ContentFilters.Children.Add(button);
        }
        LayoutContentFilters(4);
        LauncherCornerStyle.Apply(PortOptionsButton, Control.CornerRadiusProperty, new CornerRadius(8));
        PluginsControl.UpdatesRequested += SelectPluginUpdates;
    }

    private void ShowWorkshopUpdates(WorkshopUpdateSnapshot snapshot)
    {
        _updateCatalog = snapshot.Catalog;
        _modUpdates = snapshot.Mods;
        _pluginUpdates = snapshot.Plugins;
        _workshopChecked = true;
        _lastWorkshopCheckAt = DateTimeOffset.Now;
        _workshopFailure = "";
        RenderUpdateCenter();
    }

    private void ShowWorkshopCheckFailure(string message)
    {
        _workshopFailure = message;
        RenderUpdateCenter();
    }

    internal void SelectPluginUpdates(string? pluginId = null)
    {
        _contentFilter = ContentFilter.Plugins;
        SelectUpdatesCategory();
        RefreshUpdateFilters();
        // The launcher card can take up most of a short window. Reveal the requested
        // package after the category switch has laid out its scroll viewer.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_contentFilter != ContentFilter.Plugins || UpdatesPageScrollViewer.Visibility != Visibility.Visible) return;
            var row = PluginSection.Children.OfType<FrameworkElement>().FirstOrDefault(child =>
                child.Tag is string id && (pluginId is null || id.Equals(pluginId, StringComparison.OrdinalIgnoreCase)));
            UpdatesPageScrollViewer.UpdateLayout();
            var viewer = UpdatesPageScrollViewer;
            var target = row ?? PortUpdateListCard;
            double top = target.TransformToVisual(viewer).TransformPoint(default).Y;
            if (top < 0 || top + target.ActualHeight > viewer.ViewportHeight)
            {
                double offset = viewer.VerticalOffset + top - Math.Max(0, (viewer.ViewportHeight - target.ActualHeight) * 0.65);
                viewer.ChangeView(null, Math.Clamp(offset, 0, viewer.ScrollableHeight), null, true);
            }
        });
    }

    private void ContentFilters_SizeChanged(object sender, SizeChangedEventArgs args) =>
        LayoutContentFilters(FilterColumns(args.NewSize.Width));

    private double _minimumDetailWidth;

    private int FilterColumns(double width)
    {
        // Keep the number of rows stable through both sides of the dial transition.
        if (_minimumDetailWidth > 0)
            width -= Math.Max(0, DetailBody.ActualWidth - _minimumDetailWidth);
        return width > 0 && width < (_launcherText?.Language is "ja" or "en" ? 410 : 292) ? 2 : 4;
    }

    private void LayoutContentFilters(int columns)
    {
        if (ContentFilters.ColumnDefinitions.Count == columns) return;
        ContentFilters.ColumnDefinitions.Clear();
        ContentFilters.RowDefinitions.Clear();
        for (int c = 0; c < columns; c++)
            ContentFilters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < _contentFilters.Count; i++)
        {
            if (i % columns == 0)
                ContentFilters.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_contentFilters[i], i % columns);
            Grid.SetRow(_contentFilters[i], i / columns);
        }
    }

    private void OpenUpdateCenter(bool reduceMotion)
    {
        if (!reduceMotion && !_updateMotionAttached)
        {
            foreach (var section in new UIElement[] { TaskCenterButton, RepositorySection, PluginSection, ModSection, WorkshopUpdateFeedback,
                PluginUpdateProgressBar, ContentEmpty, PortUpdateListCard, PortOptionsButton, PortUpdateOptionsCard })
                LauncherButtonMotion.AttachFade(section);
            _updateMotionAttached = true;
        }
        RenderUpdateCenter();
        if (!_workshopChecked && _workshopChecks == 0 && !LauncherOnlineStatus.ManualOffline &&
            _access.Current.Updates.AutoCheck)
            _ = CheckModUpdatesAsync(CancellationToken.None);
    }

    private void PortOptionsButton_Click(object sender, RoutedEventArgs args)
    {
        bool expand = PortUpdateOptionsCard.Visibility != Visibility.Visible;
        PortUpdateOptionsCard.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        UpdatePortOptionsLabel();
        NotificationSoundRequested?.Invoke(this, "toggle");
        if (expand)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (PortUpdateOptionsCard.Visibility != Visibility.Visible || UpdatesPageScrollViewer.Visibility != Visibility.Visible)
                    return;
                UpdatesPageScrollViewer.UpdateLayout();
                PortUpdateOptionsCard.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 1, AnimationDesired = !_reduceMotion });
            });
    }

    private void UpdatePortOptionsLabel()
    {
        TaskCenterButtonLabel.Text = _text("taskCenterTitle");
        AutomationProperties.SetName(TaskCenterButton, TaskCenterButtonLabel.Text);
        AutomationProperties.SetAcceleratorKey(TaskCenterButton, "Ctrl+J");
        bool expanded = PortUpdateOptionsCard.Visibility == Visibility.Visible;
        PortOptionsChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
        AutomationProperties.SetName(PortOptionsButton, _text("portUpdateOptions"));
        AutomationProperties.SetHelpText(PortOptionsButton, _text(expanded ? "repositoryPickerCollapse" : "repositoryPickerExpand"));
    }

    internal void ShowContentCheckStatus(string message)
    {
        if (_applyingContent) return;
        _operationMessage = message;
        RefreshUpdateFilters();
        RefreshUpdateFeedback();
    }

    internal void ShowContentCheckResult(UpdateCheckResult result)
    {
        string time = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);
        ShowContentCheckStatus(_workshopFailure.Length == 0
            ? result.WithSkipped(string.Format(_text("contentCheckResult"), time, result.Updates.Count,
                _pluginUpdates.Count, WorkshopModUpdate.ModCount(_modUpdates)), _text)
            : result.WithSkipped(string.Format(_text("portUpdateSummaryFormat"), result.Updates.Count,
                result.CheckedCount, time), _text));
    }

    private void SetUpdateCheckActivity()
    {
        bool checking = _portUpdatesWorking || _workshopChecks != 0;
        PortUpdateRing.IsActive = checking;
        PortUpdateRing.Visibility = checking ? Visibility.Visible : Visibility.Collapsed;
        PortCheckNowButton.IsEnabled = !checking && !_applyingContent;
    }

    private void RefreshUpdateFilters()
    {
        int mods = WorkshopModUpdate.ModCount(_modUpdates);
        int plugins = _pluginUpdates.Count;
        int[] counts = [_repositoryUpdateCount + plugins + mods, _repositoryUpdateCount, plugins, mods];
        string[] keys = ["workshopFilterAll", "updatesRepositories", "workshopFilterPlugin", "workshopFilterMod"];
        for (int i = 0; i < _contentFilters.Count; i++)
        {
            var button = _contentFilters[i];
            bool selected = i == (int)_contentFilter;
            string label = _text(keys[i]) + (counts[i] > 0 ? $"  {counts[i]}" : "");
            ((TextBlock)button.Content).Text = label;
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetItemStatus(button, selected ? _text("updatesSelected") : "");
            button.Background = (Brush)Resources[selected ? "AccentSoftBrush" : "CommandBrush"];
            button.Foreground = (Brush)Resources[selected ? "OnAccentSoftBrush" : "MutedBrush"];
            button.BorderBrush = (Brush)Resources[selected ? "AccentStrongBrush" : "CommandStrokeBrush"];
        }
        bool all = _contentFilter == ContentFilter.All;
        bool includeRepo = all || _contentFilter == ContentFilter.Repositories;
        RepositorySection.Visibility = includeRepo && (_repositoryUpdateCount > 0 || _portUpdatesWorking ||
            (!all && PortUpdateEmptyText.Visibility == Visibility.Visible))
            ? Visibility.Visible : Visibility.Collapsed;
        PluginSection.Visibility = plugins > 0 && (all || _contentFilter == ContentFilter.Plugins)
            ? Visibility.Visible : Visibility.Collapsed;
        ModSection.Visibility = mods > 0 && (all || _contentFilter == ContentFilter.Mods)
            ? Visibility.Visible : Visibility.Collapsed;
        RepositoryHeading.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
        bool empty = counts[(int)_contentFilter] == 0 && RepositorySection.Visibility == Visibility.Collapsed &&
            _workshopChecks == 0 && _workshopFailure.Length == 0 && _operationMessage.Length == 0;
        ContentEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            string message = _contentFilter == ContentFilter.Repositories
                ? _text("portUpdateNeverChecked")
                : _text(_workshopChecked ? "updatesNoCompatible" : "updatesCheckHint");
            if (all)
            {
                string summaryLines = BuildAllLastCheckedSummary();
                var parts = new List<string> { message };
                if (PortUpdateSummaryText.Text.Length != 0) parts.Add(PortUpdateSummaryText.Text);
                if (summaryLines.Length != 0) parts.Add(summaryLines);
                ContentEmpty.Text = string.Join("\n", parts);
            }
            else
            {
                ContentEmpty.Text = message;
            }
        }
    }

    private string BuildAllLastCheckedSummary()
    {
        string lang = _launcherText?.Language ?? "zh-CN";
        string never = _text("updatesNeverCheckedShort");
        if (string.Equals(never, "updatesNeverCheckedShort", StringComparison.Ordinal))
            never = lang switch { "zh-Hant" => "尚未檢查", "en" => "Not checked", "ja" => "未確認", _ => "尚未检查" };

        string FormatTime(DateTimeOffset? dt) =>
            dt is { } value ? value.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture) : never;

        string launcherTime = FormatTime(_lastLauncherCheckAt);
        string repoRaw = _access.Current.Updates.LastResult?.CheckedAt
            ?? _access.Current.Updates.LastCheckAt;
        string repoTime = string.IsNullOrWhiteSpace(repoRaw) ? never : DescribeCheckedAt(repoRaw);
        string workshopTime = FormatTime(_lastWorkshopCheckAt);

        string format = _text("updatesLastCheckedSummaryFormat");
        if (string.Equals(format, "updatesLastCheckedSummaryFormat", StringComparison.Ordinal))
        {
            format = lang switch
            {
                "zh-Hant" => "上次檢查 · 啟動器：{0} · 倉庫：{1} · 創意工坊：{2}",
                "en" => "Last checked · Launcher: {0} · Repositories: {1} · Workshop: {2}",
                "ja" => "最終確認 · ランチャー：{0} · リポジトリ：{1} · ワークショップ：{2}",
                _ => "上次检查 · 启动器：{0} · 仓库：{1} · 创意工坊：{2}",
            };
        }
        return string.Format(System.Globalization.CultureInfo.CurrentCulture, format, launcherTime, repoTime, workshopTime);
    }

    private void RefreshUpdateFeedback()
    {
        string status = string.Join("\n", new[] { _workshopFailure, _operationMessage }.Where(s => !string.IsNullOrWhiteSpace(s)));
        WorkshopUpdateStatus.Text = status;
        WorkshopUpdateFeedback.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderUpdateCenter()
    {
        LayoutContentFilters(FilterColumns(ContentFilters.ActualWidth));
        RefreshUpdateFilters();
        SetUpdateCheckActivity();
        string language = _launcherText?.Language ?? "zh-CN";
        RepositoryHeading.Text = _text("updatesRepositories");
        RefreshUpdateFeedback();

        void Section(StackPanel panel, string label)
        {
            panel.Children.Clear();
            var heading = new TextBlock { Text = _text(label), Style = (Style)Resources["AppearanceLabelStyle"] };
            AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3);
            panel.Children.Add(heading);
        }

        string CompanionNote(WorkshopItem item)
        {
            var links = LauncherWorkshopStore.UpdateCompanions(item, _updateCatalog);
            return string.Join("\n", links.Select(link => link.Recommended
                ? string.Format(_text("updatesRecommendedPair"),
                    link.Other.Kind == "mod" ? "Better Radio Mod" : "Better Radio Quick", link.Other.Version)
                : string.Format(_text("updatesRelatedContent"), link.Other.LocalizedTitle(language))));
        }

        Section(PluginSection, "workshopFilterPlugin");
        foreach (var plugin in _pluginUpdates)
        {
            var item = plugin.Item;
            var row = BuildContentUpdateRow(item.LocalizedTitle(language), plugin.InstalledVersion,
                item.Version, item.SizeBytes, item.DisplayAuthor, "PluginUpdate_" + item.Id,
                !_applyingContent, () => ApplyWorkshopContentAsync(plugin, null), CompanionNote(item));
            row.Tag = item.Id;
            PluginSection.Children.Add(row);
        }

        Section(ModSection, "workshopFilterMod");
        if (_modUpdates.Count > 1)
        {
            var batch = new Button
            {
                Content = _text("updatesReviewMods"), IsEnabled = !_applyingContent,
                Background = (Brush)Resources["AccentSoftBrush"], Foreground = (Brush)Resources["OnAccentSoftBrush"],
                BorderBrush = (Brush)Resources["LineBrush"]
            };
            LauncherCornerStyle.Apply(batch, Control.CornerRadiusProperty, new CornerRadius(6));
            AutomationProperties.SetAutomationId(batch, "ReviewModUpdates");
            batch.Click += (_, _) => ApplyWorkshopContentAsync(null, null);
            ModSection.Children.Add(batch);
        }
        var modGroups = _modUpdates
            .GroupBy(mod => mod.Item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.ToList())
            .ToList();
        foreach (var group in modGroups)
        {
            // A pack's overall version and archive total can stay the same when just
            // one installed component changes. Each build has its own selection.
            if (group[0].Item.Pack is not null)
            {
                foreach (var pack in group)
                {
                    var changes = pack.ComponentUpdates;
                    string count = string.Format(LauncherWorkshopStore.Loc(language,
                        "可更新组件 {0}", "可更新元件 {0}", "Components to update: {0}", "更新可能な構成 {0} 件"), changes.Count);
                    string summary = string.Join(" · ", changes.Take(3).Select(part => part.LocalizedTitle(language)));
                    if (changes.Count > 3) summary += $" +{changes.Count - 3}";
                    string scope = string.Join(" · ", new[] { pack.Build.Repo, pack.Build.Version, pack.Build.BuildId }
                        .Where(s => !string.IsNullOrWhiteSpace(s)));
                    ModSection.Children.Add(BuildContentUpdateRow(pack.Item.LocalizedTitle(language), count, "",
                        changes.Sum(part => part.SizeBytes), scope,
                        $"PackUpdate_{pack.Item.Id}_{LauncherWorkshopStore.ModInstallId(pack.Installed)}",
                        !_applyingContent, () => ApplyWorkshopContentAsync(null, pack), summary,
                        LauncherWorkshopStore.Loc(language, "查看更新", "查看更新", "Review updates", "更新を確認")));
                }
                continue;
            }
            if (group.Count == 1)
            {
                var mod = group[0];
                var item = mod.Item;
                string scope = string.Join(" · ", new[] { mod.Build.Repo, mod.Build.Version, mod.Build.BuildId }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                bool fixLayout = LauncherWorkshopStore.IsPandaMartLayoutFix(mod.Installed, item);
                ModSection.Children.Add(BuildContentUpdateRow(item.LocalizedTitle(language), fixLayout ? "mods/plugins/" : mod.Installed.Version,
                    fixLayout ? "VISE plugins/" : item.Version, item.SizeBytes, scope, $"ModUpdate_{item.Id}_{mod.Build.Repo}_{mod.Build.BuildId}",
                    !_applyingContent, () => ApplyWorkshopContentAsync(null, mod), CompanionNote(item)));
                continue;
            }

            var first = group[0];
            var groupedItem = first.Item;
            string[] currentVersions = group
                .Select(m => LauncherWorkshopStore.IsPandaMartLayoutFix(m.Installed, m.Item) ? "mods/plugins/" : m.Installed.Version)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            bool allFixLayout = group.All(m => LauncherWorkshopStore.IsPandaMartLayoutFix(m.Installed, m.Item));
            string currentText = currentVersions.Length == 1
                ? currentVersions[0]
                : AboutLoc("updatesMultipleVersions", "多个版本");
            string latestText = allFixLayout ? "VISE plugins/" : groupedItem.Version;
            string[] targets = group
                .Select(m => string.Join(" ", new[] { m.Build.Repo, m.Build.Version }.Where(s => !string.IsNullOrWhiteSpace(s))))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToArray();
            string targetSummary = string.Join(" · ", targets);
            string installCountLabel = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                AboutLoc("updatesModInstallCountFormat", "{0} 份安装"), group.Count);
            string groupedContext = string.IsNullOrWhiteSpace(targetSummary)
                ? installCountLabel
                : $"{installCountLabel} · {targetSummary}";
            var installs = group.Select(m => m.Installed).ToList();
            ModSection.Children.Add(BuildContentUpdateRow(groupedItem.LocalizedTitle(language), currentText,
                latestText, groupedItem.SizeBytes, groupedContext, $"ModUpdate_{groupedItem.Id}",
                !_applyingContent, () => ApplyWorkshopContentAsync(null, null, installs), CompanionNote(groupedItem)));
        }
    }

    private void SetPluginUpdateProgress(string title, double ratio)
    {
        bool starting = PluginUpdateProgressBar.Visibility != Visibility.Visible;
        int percent = (int)Math.Clamp(ratio * 100, 0, 100);
        _operationMessage = string.Format(_text(percent == 100 ? "updatesFinishingPlugin" : "updatesPluginProgress"), title, percent);
        WorkshopUpdateStatus.Text = _operationMessage;
        PluginUpdateProgressBar.IsIndeterminate = ratio <= 0 || percent == 100;
        PluginUpdateProgressBar.Value = percent;
        PluginUpdateProgressBar.Visibility = Visibility.Visible;
        if (starting)
        {
            AutomationProperties.SetName(PluginUpdateProgressBar, title);
            RenderUpdateCenter();
            RevealUpdateFeedback();
        }
    }

    private void RevealUpdateFeedback() => DispatcherQueue.TryEnqueue(() =>
    {
        if (UpdatesPageScrollViewer.Visibility != Visibility.Visible || WorkshopUpdateFeedback.Visibility != Visibility.Visible)
            return;
        UpdatesPageScrollViewer.UpdateLayout();
        WorkshopUpdateFeedback.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = !_reduceMotion });
    });

    private async void ApplyWorkshopContentAsync(WorkshopPluginUpdate? plugin, WorkshopModUpdate? mod,
        IReadOnlyList<WorkshopInstalledRecord>? modSelection = null)
    {
        if (_applyingContent || XamlRoot is not { } root) return;
        _applyingContent = true;
        // Keep the invoking button mounted while WinUI transfers focus to the dialog.
        _operationMessage = _text("updatesPreparing");
        WorkshopUpdateStatus.Text = _operationMessage;
        WorkshopUpdateFeedback.Visibility = Visibility.Visible;
        SetUpdateCheckActivity();
        try
        {
            if (plugin is not null)
            {
                string title = plugin.Item.LocalizedTitle(_launcherText?.Language ?? "zh-CN");
                var result = await WorkshopControl.ApplyPluginUpdateAsync(plugin, root, ratio => SetPluginUpdateProgress(title, ratio));
                string message = string.IsNullOrWhiteSpace(result.Message) && !result.Ok ? _text("updatesActionFailed") : result.Message;
                _operationMessage = string.IsNullOrWhiteSpace(message) ? "" : $"{title} · {message}";
            }
            else
            {
                int page = _pageTransitionGeneration;
                _operationMessage = "";
                await WorkshopControl.ShowModUpdatesAsync(root, mod?.Installed, modSelection,
                    () => IsOpenAndActive && page == _pageTransitionGeneration && UpdatesPageScrollViewer.Visibility == Visibility.Visible,
                    message => WorkshopUpdateStatus.Text = _operationMessage = message);
            }
        }
        catch (OperationCanceledException) { _operationMessage = ""; }
        catch (Exception error)
        {
            LauncherLog.Write("workshop", $"Content update failed: {error.Message}");
            _operationMessage = _text("updatesActionFailed");
        }
        finally
        {
            _applyingContent = false;
            PluginUpdateProgressBar.Visibility = Visibility.Collapsed;
            PluginUpdateProgressBar.IsIndeterminate = false;
            RenderUpdateCenter();
            if (_operationMessage.Length != 0) RevealUpdateFeedback();
        }
    }
}
