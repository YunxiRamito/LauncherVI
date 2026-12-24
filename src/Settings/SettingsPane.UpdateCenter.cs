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
    private string _workshopFailure = "", _operationMessage = "";

    internal event Action<int>? PluginUpdateCountChanged;

    private void InitializeUpdateCenter()
    {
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
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(6));
            button.Click += (_, _) =>
            {
                _contentFilter = filter;
                RefreshUpdateFilters();
            };
            _contentFilters.Add(button);
            ContentFilters.Children.Add(button);
        }
        LayoutContentFilters(4);
        PluginsControl.UpdatesRequested += SelectPluginUpdates;
        WorkshopControl.CatalogChecked += (catalog, mods) =>
        {
            _updateCatalog = catalog;
            _modUpdates = mods;
        };
        WorkshopControl.PluginUpdatesChanged += plugins =>
        {
            _pluginUpdates = plugins;
            PluginsControl.SetUpdates(plugins);
            _workshopChecked = true;
            _workshopFailure = "";
            PluginUpdateCountChanged?.Invoke(plugins.Count);
            RenderUpdateCenter();
        };
        WorkshopControl.WorkshopCheckFailed += message =>
        {
            _workshopFailure = message;
            RenderUpdateCenter();
        };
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

    private int FilterColumns(double width) =>
        width > 0 && width < (_launcherText?.Language is "ja" or "en" ? 455 : 335) ? 2 : 4;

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
            foreach (var section in new UIElement[] { RepositorySection, PluginSection, ModSection, WorkshopUpdateStatus, PortUpdateListCard, PortUpdateOptionsCard })
                LauncherButtonMotion.AttachFade(section);
            _updateMotionAttached = true;
        }
        RenderUpdateCenter();
        if (!_workshopChecked && _workshopChecks == 0 && !LauncherOnlineStatus.ManualOffline &&
            LauncherRuntime.Settings.Updates.AutoCheck)
            _ = CheckModUpdatesAsync(CancellationToken.None);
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
            button.Background = (Brush)Resources[selected ? "AccentSoftBrush" : "SurfaceBrush"];
            button.Foreground = (Brush)Resources[selected ? "OnAccentSoftBrush" : "MutedBrush"];
            button.BorderBrush = (Brush)Resources[selected ? "AccentStrongBrush" : "LineBrush"];
        }
        RepositorySection.Visibility = VisibleFor(ContentFilter.Repositories);
        PluginSection.Visibility = VisibleFor(ContentFilter.Plugins);
        ModSection.Visibility = VisibleFor(ContentFilter.Mods);
        Visibility VisibleFor(ContentFilter filter)
        {
            bool show = _contentFilter == filter || (_contentFilter == ContentFilter.All &&
                (counts[0] == 0 || counts[(int)filter] != 0 || (filter == ContentFilter.Repositories && _portUpdatesWorking)));
            return show ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void RenderUpdateCenter()
    {
        LayoutContentFilters(FilterColumns(ContentFilters.ActualWidth));
        RefreshUpdateFilters();
        SetUpdateCheckActivity();
        string language = _launcherText?.Language ?? "zh-CN";
        RepositoryHeading.Text = _text("updatesRepositories");
        string status = string.Join("\n", new[] { _workshopFailure, _operationMessage }.Where(s => !string.IsNullOrWhiteSpace(s)));
        WorkshopUpdateStatus.Text = status;
        WorkshopUpdateStatus.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        void Section(StackPanel panel, string label, int count)
        {
            panel.Children.Clear();
            panel.Children.Add(new Border
            {
                Height = 1, Margin = new Thickness(0, 3, 0, 6), Background = (Brush)Resources["LineBrush"], Opacity = 0.65
            });
            var heading = new TextBlock { Text = _text(label), Style = (Style)Resources["AppearanceLabelStyle"] };
            panel.Children.Add(heading);
            if (count == 0 && _workshopFailure.Length == 0)
                panel.Children.Add(new TextBlock
                {
                    Text = _text(_workshopChecked ? "updatesNoCompatible" : "portUpdateNeverChecked"),
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)Resources["MutedBrush"]
                });
        }

        string CompanionNote(WorkshopItem item)
        {
            var links = LauncherWorkshopStore.UpdateCompanions(item, _updateCatalog);
            return string.Join("\n", links.Select(link => link.Recommended
                ? string.Format(_text("updatesRecommendedPair"),
                    link.Other.Kind == "mod" ? "Better Radio Mod" : "Better Radio Quick", link.Other.Version)
                : string.Format(_text("updatesRelatedContent"), link.Other.LocalizedTitle(language))));
        }

        Section(PluginSection, "workshopFilterPlugin", _pluginUpdates.Count);
        foreach (var plugin in _pluginUpdates)
        {
            var item = plugin.Item;
            var row = BuildContentUpdateRow(item.LocalizedTitle(language), plugin.InstalledVersion,
                item.Version, item.SizeBytes, item.DisplayAuthor, "PluginUpdate_" + item.Id,
                !_applyingContent, () => ApplyWorkshopContentAsync(plugin, null), CompanionNote(item));
            row.Tag = item.Id;
            PluginSection.Children.Add(row);
        }

        Section(ModSection, "workshopFilterMod", _modUpdates.Count);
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
        foreach (var mod in _modUpdates)
        {
            var item = mod.Item;
            string scope = string.Join(" · ", new[] { mod.Build.Repo, mod.Build.Version, mod.Build.BuildId }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            ModSection.Children.Add(BuildContentUpdateRow(item.LocalizedTitle(language), mod.Installed.Version,
                item.Version, item.SizeBytes, scope, $"ModUpdate_{item.Id}_{mod.Build.Repo}_{mod.Build.BuildId}",
                !_applyingContent, () => ApplyWorkshopContentAsync(null, mod), CompanionNote(item)));
        }
    }

    private async void ApplyWorkshopContentAsync(WorkshopPluginUpdate? plugin, WorkshopModUpdate? mod)
    {
        if (_applyingContent || XamlRoot is not { } root) return;
        _applyingContent = true;
        // Keep the invoking button mounted while WinUI transfers focus to the dialog.
        _operationMessage = _text("updatesPreparing");
        WorkshopUpdateStatus.Text = _operationMessage;
        WorkshopUpdateStatus.Visibility = Visibility.Visible;
        SetUpdateCheckActivity();
        try
        {
            if (plugin is not null)
            {
                var result = await WorkshopControl.ApplyPluginUpdateAsync(plugin, root);
                _operationMessage = result.Message;
            }
            else
            {
                await WorkshopControl.ShowModUpdatesAsync(root, mod?.Installed);
                _operationMessage = "";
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
            RenderUpdateCenter();
        }
    }
}
