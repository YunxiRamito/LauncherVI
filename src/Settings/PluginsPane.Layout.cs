using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class PluginsPane
{
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _updateIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _motion = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
    internal event Action<string>? UpdatesRequested;

    internal void SetUpdates(IReadOnlyList<WorkshopPluginUpdate> updates)
    {
        var ids = updates.Select(u => u.Item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_updateIds.SetEquals(ids)) return;
        _updateIds = ids;
        if (Visibility == Visibility.Visible) Refresh();
    }

    private void InitializeListMotion()
    {
        if (!_motion) return;
        foreach (var element in new UIElement[] { PluginHeader, StatusText, PolicyAlertBanner, PluginListFrame,
                     PermissionsCard, PolicyBody, EmptyLibrary, InstallLabel, OpenFolderLabel })
            LauncherButtonMotion.AttachFade(element);
        // Disable list child transitions to avoid cross-tab ghosting and rebuild stalls.
        PluginList.ChildrenTransitions = null;
    }

    private static bool IsFocusable(Control control)
    {
        if (!control.IsEnabled) return false;
        for (FrameworkElement? element = control; element is not null; element = element.Parent as FrameworkElement)
            if (element.Visibility == Visibility.Collapsed) return false;
        return true;
    }

    private void PluginHeader_SizeChanged(object sender, SizeChangedEventArgs args) => ArrangeCommands(args.NewSize.Width);

    private void ArrangeCommands(double width)
    {
        bool wideLabels = UiLanguage is "en" or "ja";
        InstallLabel.Visibility = width >= (wideLabels ? 450 : 325) ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderLabel.Visibility = width >= (wideLabels ? 615 : 448) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PolicyToggle_Click(object sender, RoutedEventArgs args)
    {
        bool open = PolicyBody.Visibility != Visibility.Visible;
        PolicyBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        PolicyChevron.Glyph = open ? "\uE70E" : "\uE70D";
        SoundRequested?.Invoke(this, open ? "selected" : "back");
        UpdatePolicyBanner(_host?.Plugins.Where(p => !p.IsDanmakuWidget).ToList() ?? []);
    }

    private static FontIcon PluginIcon(string glyph, double size, Brush brush) => new()
    {
        Glyph = glyph, FontSize = size, Foreground = brush,
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
    };

    private FrameworkElement BuildRow(LoadedPlugin plugin)
    {
        var manifest = plugin.Manifest;
        string id = manifest.Id;
        string name = string.IsNullOrWhiteSpace(manifest.Name) ? id : manifest.Name;
        var pending = plugin.IsBuiltIn ? PendingPluginOperation.None : LauncherWorkshopStore.GetPendingPluginOperation(id);
        bool editable = !_busy && pending == PendingPluginOperation.None;
        bool failed = plugin.Error.Length > 0;
        bool open = _expanded.Contains(id);
        var card = new Border
        {
            BorderBrush = _lineBrush, BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8, 10, 8),
        };
        AutomationProperties.SetAutomationId(card, $"PluginRow_{id}");
        var body = new StackPanel { Spacing = 8 };
        var header = new Grid { ColumnSpacing = 10, RowSpacing = 2, MinHeight = 36 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            header.ColumnDefinitions.Add(new() { Width = width });
        header.RowDefinitions.Add(new() { Height = GridLength.Auto });
        header.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var icon = PluginIcon(failed ? "\uE7BA" : "\uEA86", 17, plugin.Enabled || failed ? _accentBrush : _mutedBrush);
        Grid.SetRowSpan(icon, 2);
        header.Children.Add(icon);
        var title = new TextBlock
        {
            Text = name, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Foreground = _textBrush, MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTipService.SetToolTip(title, name);
        Grid.SetColumn(title, 1);
        header.Children.Add(title);
        var metadata = new Grid { ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
        metadata.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        metadata.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var version = new TextBlock
        {
            Text = "v" + manifest.Version, FontSize = 12, MaxWidth = 110, MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = _mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(version, version.Text);
        metadata.Children.Add(version);
        bool showState = pending != PendingPluginOperation.None || failed || (!plugin.Enabled && !plugin.UserDisabled);
        var state = new TextBlock
        {
            Text = _text(pending switch
            {
                PendingPluginOperation.Update => "workshopPluginPendingUpdate",
                PendingPluginOperation.Remove => "workshopPluginPendingRemove",
                PendingPluginOperation.Rollback => "workshopPluginPendingRollback",
                _ when failed => "pluginsFailedShort",
                _ when plugin.Enabled => "pluginsEnabled",
                _ when plugin.UserDisabled => "pluginsDisabled",
                _ => "pluginsStateInactive",
            }),
            Foreground = pending != PendingPluginOperation.None || failed ? _accentBrush : _mutedBrush,
            FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Visibility = showState ? Visibility.Visible : Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(state, $"PluginStatus_{id}");
        if (failed) ToolTipService.SetToolTip(state, plugin.Error);
        Grid.SetColumn(state, 1);
        metadata.Children.Add(state);
        Grid.SetColumn(metadata, 2);
        header.Children.Add(metadata);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        Button? update = null;
        if (editable && !plugin.IsBuiltIn && _updateIds.Contains(id))
        {
            update = RegisterFocusStop(new Button
            {
                Content = _text("workshopUpdate"), Foreground = _accentBrush, Background = _softBrush,
                BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(6),
                MinHeight = 30, Padding = new Thickness(9, 4, 9, 4), FontSize = 12,
            });
            AutomationProperties.SetAutomationId(update, $"PluginUpdates_{id}");
            AutomationProperties.SetName(update, _text("workshopUpdate") + " · " + name);
            ToolTipService.SetToolTip(update, _text("workshopUpdate"));
            update.Click += (_, _) =>
            {
                SoundRequested?.Invoke(this, "selected");
                UpdatesRequested?.Invoke(id);
            };
            actions.Children.Add(update);
        }
        actions.Children.Add(BuildToggle(plugin, name, editable));
        var arrow = PluginIcon(open ? "\uE70E" : "\uE70D", 11, _mutedBrush);
        var expand = RegisterFocusStop(new Button
        {
            Content = arrow, MinWidth = 0, Width = 32, Height = 32, Padding = new Thickness(0),
            BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        });
        AutomationProperties.SetAutomationId(expand, $"PluginDetails_{id}");
        AutomationProperties.SetName(expand, _text("pluginsDetails") + " · " + name);
        ToolTipService.SetToolTip(expand, _text("pluginsDetails"));
        actions.Children.Add(expand);
        Grid.SetColumn(actions, 3);
        Grid.SetRowSpan(actions, 2);
        header.Children.Add(actions);
        header.SizeChanged += (_, args) =>
        {
            double width = args.NewSize.Width;
            bool compact = width < (UiLanguage is "en" or "ja" ? 590 : 488);
            Grid.SetRowSpan(title, compact ? 1 : 2);
            Grid.SetRowSpan(metadata, compact ? 1 : 2);
            Grid.SetRow(metadata, compact ? 1 : 0);
            Grid.SetColumn(metadata, compact ? 1 : 2);
            Grid.SetColumnSpan(metadata, compact ? 2 : 1);
            Grid.SetColumnSpan(title, compact ? 2 : 1);
            metadata.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            icon.Visibility = width < 340 ? Visibility.Collapsed : Visibility.Visible;
            version.MaxWidth = width < 380 ? 72 : 110;
            if (update is not null && (update.Content is FontIcon) != (width < 420))
                update.Content = width < 420 ? PluginIcon("\uE895", 14, _accentBrush) : _text("workshopUpdate");
        };
        body.Children.Add(header);
        if (pending != PendingPluginOperation.None)
        {
            string pendingText = _text(pending switch
            {
                PendingPluginOperation.Update => "workshopPluginPendingUpdate",
                PendingPluginOperation.Remove => "workshopPluginPendingRemove",
                _ => "workshopPluginPendingRollback",
            });
            body.Children.Add(BuildRestartActionNotice($"{pendingText} · {_text("workshopPluginRestartHint")}", urgent: true));
        }
        else if (HasUnprotectedRevokeFailure(id))
        {
            body.Children.Add(BuildRestartActionNotice(_text("pluginsCapRevokeUnprotectedInline"),
                PluginTextOr("pluginsRestartAfterPermissionFix", "检查权限后重启", "檢查權限後重啟", "Restart launcher", "ランチャーを再起動"),
                urgent: true));
        }
        var details = BuildDetails(plugin, name, pending);
        details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (_motion) LauncherButtonMotion.AttachFade(details);
        expand.Click += (_, _) =>
        {
            open = !open;
            if (open) _expanded.Add(id); else _expanded.Remove(id);
            details.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            arrow.Glyph = open ? "\uE70E" : "\uE70D";
            SoundRequested?.Invoke(this, open ? "selected" : "back");
        };
        body.Children.Add(details);
        card.Child = body;
        LauncherCornerStyle.Sweep(card);
        return card;
    }

    private FrameworkElement BuildDetails(LoadedPlugin plugin, string name, PendingPluginOperation pending)
    {
        var manifest = plugin.Manifest;
        string id = manifest.Id;
        var details = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 2, 6) };
        AutomationProperties.SetAutomationId(details, $"PluginDetailsBody_{id}");
        void Note(string text, Brush brush)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            details.Children.Add(new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                Foreground = brush, FontSize = 12,
            });
        }
        var identity = new List<string> { id };
        if (!string.IsNullOrWhiteSpace(manifest.Author)) identity.Add(manifest.Author);
        if (plugin.IsBuiltIn) identity.Add(_text("pluginsBuiltInBadge"));
        Note(string.Join(" · ", identity), _mutedBrush);
        Note(manifest.Description, _textBrush);
        string contributions = DescribeState(plugin);
        if (manifest.Mods.Count > 0)
            contributions += " · " + string.Format(CultureInfo.CurrentCulture, _text("pluginsModCountFormat"), manifest.Mods.Count);
        if (contributions != _text("pluginsStateDisabled") && contributions != _text("pluginsStateInactive"))
            Note(contributions, plugin.Error.Length > 0 ? _accentBrush : _mutedBrush);
        if (manifest.Capabilities.Count > 0)
            Note(_text("workshopCompanionCapabilitiesPrefix") + string.Join(ListSeparator, manifest.Capabilities), _mutedBrush);
        if (pending != PendingPluginOperation.None) return details;
        if (BuildCapabilitiesSection(plugin, name) is { } caps) details.Children.Add(caps);

        var actions = new Grid { ColumnSpacing = 6, RowSpacing = 6, Margin = new Thickness(0, 3, 0, 0) };
        actions.Children.Add(RegisterFocusStop(BuildMoreButton(plugin, name)));
        if (!plugin.IsBuiltIn)
        {
            if (LauncherPaths.TryResolveInside(LauncherPluginHost.UserPluginRoot(), id, out var target) &&
                LauncherWorkshopRegistry.SameNormalizedPath(target, plugin.Folder) &&
                LauncherWorkshopStore.GetPluginRollbackVersion(id) is { Length: > 0 } version)
                actions.Children.Add(BuildRollbackButton(id, name, manifest.Version, version, plugin));
            actions.Children.Add(BuildRemoveButton(plugin, name));
        }
        for (int n = 0; n < actions.Children.Count; n++)
        {
            actions.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            actions.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetColumn((FrameworkElement)actions.Children[n], n);
        }
        actions.SizeChanged += (_, args) =>
        {
            bool stack = args.NewSize.Width < (actions.Children.Count > 2 ? 460 : 305);
            for (int n = 0; n < actions.Children.Count; n++)
            {
                var child = (FrameworkElement)actions.Children[n];
                Grid.SetColumn(child, stack ? 0 : n);
                Grid.SetRow(child, stack ? n : 0);
            }
        };
        details.Children.Add(actions);
        return details;
    }
}
