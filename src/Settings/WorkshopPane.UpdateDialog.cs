using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private readonly Dictionary<string, WorkshopItem> _pendingUpdateCompanions = new(StringComparer.OrdinalIgnoreCase);

    private async Task<WorkshopModUpdate[]> ConfirmModUpdatesAsync(XamlRoot root, LauncherDialogTheme theme,
        string title, IReadOnlyList<WorkshopModUpdate> updates, IReadOnlyList<WorkshopItem> catalog,
        Dictionary<WorkshopModUpdate, IReadOnlyList<WorkshopItem>> approved)
    {
        ReloadLocalState();
        _pendingUpdateCompanions.Clear();
        bool single = updates.Count == 1;
        var choices = new List<(CheckBox Box, WorkshopModUpdate Update)>();
        var all = new CheckBox { MinWidth = 0, Visibility = single ? Visibility.Collapsed : Visibility.Visible };
        AutomationProperties.SetAutomationId(all, "WorkshopModUpdateSelectAll");
        var rows = new StackPanel { Spacing = 6, Padding = new Thickness(0, 0, 8, 2) };
        if (_animateDetails)
            rows.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 6 } };
        var panel = new Grid { RowSpacing = 6 };
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var scroll = LauncherDialog.Scroll(rows);
        Grid.SetRow(all, 0);
        Grid.SetRow(scroll, 1);
        panel.Children.Add(all);
        panel.Children.Add(scroll);
        var dialog = LauncherDialog.Create(root, theme, title, panel, primaryButtonText: T("workshopUpdate", "更新"),
            closeButtonText: T("cancel", "取消"), defaultButton: ContentDialogButton.Primary, useNativeTitle: true);
        dialog.Resources["ContentDialogMaxWidth"] = 580d;
        AutomationProperties.SetAutomationId(dialog, "WorkshopModUpdateDialog");

        CompanionSelectionSection? companionSection = null;
        var preview = new WorkshopInstallPreview(theme, T, _language, s => SoundRequested?.Invoke(this, s),
            () => !_lifetime.IsCancellationRequested && !WorkshopOffline && ReferenceEquals(catalog, _modUpdateCatalog));
        WorkshopModUpdate[] Selected() => choices.Where(c => c.Box.IsEnabled && c.Box.IsChecked == true).Select(c => c.Update).ToArray();
        void RefreshSelection()
        {
            var selectable = choices.Where(c => c.Box.IsEnabled).ToArray();
            var selected = Selected();
            preview.SetPlan(selected.GroupBy(u => u.Item).Select(group => (
                group.Key, (IReadOnlyList<ModTargetBuild>)group.Select(u => u.Build).ToArray(),
                (IReadOnlyList<WorkshopModDialogs.Requirement>)WorkshopModDialogs.Requirements(group.Key, catalog, _language)
            )).ToArray(), []);
            if (companionSection is not null)
            {
                var activeCompanionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var upd in selected)
                {
                    foreach (var comp in upd.Item.CompanionPlugins)
                        activeCompanionIds.Add(comp.Id);
                }
                bool anyVisible = false;
                foreach (var (comp, card, _) in companionSection.Rows)
                {
                    bool visible = activeCompanionIds.Contains(comp.Declaration.Id);
                    card.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    if (visible) anyVisible = true;
                }
                companionSection.Root.Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            dialog.IsPrimaryButtonEnabled = selected.Length > 0;
            if (single) return;
            all.IsEnabled = selectable.Length > 0;
            all.IsChecked = selectable.Length == 0 || selected.Length == 0 ? false : selected.Length == selectable.Length ? true : null;
            all.Content = string.Format(T("extraBatchSelectAllFormat", "全选 ({0}/{1})"), selected.Length, selectable.Length);
            dialog.PrimaryButtonText = string.Format(T("workshopModUpdateSelected", "更新所选（{0}）"), selected.Length);
        }
        all.Click += (_, _) =>
        {
            var selectable = choices.Where(c => c.Box.IsEnabled).ToArray();
            if (selectable.Length == 0) return;
            // Clicking a mixed selection should select the remaining installations.
            bool select = selectable.Any(c => c.Box.IsChecked != true);
            foreach (var choice in selectable) choice.Box.IsChecked = select;
            SoundRequested?.Invoke(this, "toggle");
            RefreshSelection();
        };

        bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var muted = new SolidColorBrush(theme.Muted);
        var accent = new SolidColorBrush(theme.Accent);
        foreach (var group in updates.GroupBy(u => u.Build))
        {
            var build = group.Key;
            string target = string.Join(" · ", new[] { build.Repo, build.Version, build.BuildId }
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            var header = new TextBlock
            {
                Text = target, FontWeight = FontWeights.SemiBold, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, rows.Children.Count == 0 ? 0 : 8, 0, 2),
            };
            if (!highContrast) header.Foreground = muted;
            rows.Children.Add(header);
            var installedIds = ComputeInstalledExtensionIdsForTargets([build]);
            foreach (var update in group)
            {
                var (item, installed, _) = update;
                var plan = LauncherWorkshopCatalogParser.ResolveDependencies(item, catalog, installedIds);
                approved[update] = plan.MissingDependencies;
                var details = new List<string>();
                if (!installed.Enabled) details.Add(T("workshopModRepoInstalledDisabled", "已安装（已禁用）"));
                if (plan.MissingDependencies.Count > 0)
                    details.Add(T("workshopModUpdateRequires", "同时安装前置依赖：") +
                        string.Join(_language == "en" ? ", " : "、", plan.MissingDependencies.Select(dep => dep.LocalizedTitle(_language))));
                bool depBlocked = plan.UnresolvedDependencyIds.Count > 0 || plan.CycleDetected;
                if (depBlocked)
                {
                    string blockedReason = T("workshopModUpdateBlockedDep", "暂无法自动更新：前置依赖缺失或存在循环依赖，请先在创意工坊核对。");
                    if (plan.UnresolvedDependencyIds.Count > 0)
                        blockedReason += " (" + string.Join(", ", plan.UnresolvedDependencyIds) + ")";
                    details.Add(blockedReason);
                }

                string name = item.LocalizedTitle(_language);
                string from = "v" + installed.Version.TrimStart('v', 'V');
                string to = "v" + item.Version.TrimStart('v', 'V');
                if (LauncherWorkshopStore.IsPandaMartLayoutFix(installed, item))
                    (from, to) = ("mods/plugins/", "VISE plugins/");
                var content = new StackPanel { Spacing = 3 };
                content.Children.Add(UpdateVersionRow(name, from, to, highContrast, muted, accent));
                if (details.Count > 0)
                {
                    var detailText = new TextBlock { Text = string.Join("\n", details), FontSize = 12, TextWrapping = TextWrapping.Wrap };
                    if (depBlocked && !highContrast) detailText.Foreground = accent;
                    content.Children.Add(detailText);
                }
                var option = new CheckBox
                {
                    IsChecked = !depBlocked, IsEnabled = !depBlocked, MinWidth = 0, Content = content,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(option, string.Join("\n", new[] { $"{name}  {from} → {to}", target }.Concat(details)));
                AutomationProperties.SetAutomationId(option, $"WorkshopModUpdateTarget_{choices.Count + 1}");
                ToolTipService.SetToolTip(option, installed.InstalledPath);
                option.Click += (_, _) =>
                {
                    SoundRequested?.Invoke(this, "toggle");
                    RefreshSelection();
                };
                choices.Add((option, update));
                rows.Children.Add(option);
            }
        }
        var updatedMods = updates.Select(u => u.Item)
            .DistinctBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var updateCompanions = LauncherWorkshopStore.CollectBatchCompanions(
            updatedMods, catalog, _installedRecords, BuiltInPluginIds(), LoadedPluginVersions())
            .Where(c => c.State != WorkshopCompanionState.Unavailable || c.Declaration.Required)
            .ToList();
        if (updateCompanions.Count > 0)
        {
            companionSection = WorkshopModDialogs.BuildCompanionSection(
                updateCompanions, theme, _language, T,
                s => SoundRequested?.Invoke(this, s), "UpdateCompanionPlugin");
            companionSection.Root.Margin = new Thickness(0, 8, 0, 0);
            rows.Children.Add(companionSection.Root);
        }
        rows.Children.Add(preview.View);
        RefreshSelection();
        LauncherCornerStyle.Sweep(panel, theme.Rounded);
        dialog.Opened += (_, _) =>
        {
            Control target = single ? choices[0].Box : all;
            if (target.IsEnabled) target.Focus(FocusState.Programmatic);
        };
        if (await LauncherDialog.ShowSerializedAsync(dialog, "workshop") != ContentDialogResult.Primary ||
            _lifetime.IsCancellationRequested) return [];
        var chosenUpdates = Selected();
        if (companionSection is not null && chosenUpdates.Length > 0)
        {
            var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var upd in chosenUpdates)
            {
                foreach (var comp in upd.Item.CompanionPlugins)
                    activeIds.Add(comp.Id);
            }
            foreach (var plugin in companionSection.GetSelectedPlugins(activeIds))
                _pendingUpdateCompanions[plugin.Id] = plugin;
        }
        return chosenUpdates;
    }

    private static Grid UpdateVersionRow(string name, string from, string to, bool highContrast, Brush muted, Brush accent)
    {
        var title = new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var versions = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var next = new Run { Text = to, FontWeight = FontWeights.SemiBold };
        if (!highContrast)
        {
            versions.Foreground = muted;
            next.Foreground = accent;
        }
        versions.Inlines.Add(new Run { Text = $"{from} → " });
        versions.Inlines.Add(next);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new());
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.Children.Add(title);
        row.Children.Add(versions);
        void Layout(bool wide)
        {
            Grid.SetColumnSpan(title, wide ? 1 : 2);
            Grid.SetRow(versions, wide ? 0 : 1);
            Grid.SetColumn(versions, wide ? 1 : 0);
            Grid.SetColumnSpan(versions, wide ? 1 : 2);
            versions.TextAlignment = wide ? TextAlignment.Right : TextAlignment.Left;
        }
        Layout(true);
        row.SizeChanged += (_, args) => Layout(args.NewSize.Width >= 320);
        return row;
    }
}
