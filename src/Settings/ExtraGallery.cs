using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>Selection lives outside the filtered view. Never mutate the caller's saved pack on cancel.</summary>
internal sealed class ExtraGalleryChoices(IReadOnlyList<PendingRepositoryExtra> items, string language)
{
    private readonly Dictionary<string, PendingRepositoryExtra> _selected = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<PendingRepositoryExtra> Selected => items.Where(i => _selected.ContainsKey(i.Extra.Id))
        .Select(i => _selected[i.Extra.Id]).ToArray();

    internal PendingRepositoryExtra? Get(PendingRepositoryExtra item) => _selected.GetValueOrDefault(item.Extra.Id);

    // A migration copies an existing installation, not an editable catalog pack.
    internal static WorkshopPack? Pack(PendingRepositoryExtra item) => item.Migrate ? null : item.Workshop?.Pack;

    internal void Set(PendingRepositoryExtra item, bool check, string[]? components = null)
    {
        var pending = new Queue<PendingRepositoryExtra>();
        var changes = new Dictionary<string, PendingRepositoryExtra>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue(item);
        while (pending.TryDequeue(out var current))
        {
            if (!changes.TryAdd(current.Extra.Id, current)) continue;
            if (check && Pack(current) is { } pack)
            {
                var chosen = current == item && components != null ? components : current.PackComponents ?? [];
                var plan = WorkshopPackPlanner.Plan(pack, null, chosen, [], language);
                changes[current.Extra.Id] = current with
                {
                    PackComponents = plan.Downloads.Select(c => c.Id).ToArray(),
                    SizeBytes = plan.Downloads.Sum(c => c.SizeBytes),
                };
            }
            if (current.ModId is null) continue;
            foreach (var other in items)
            {
                if (other.ModId is null || (Get(other) != null) == check) continue;
                bool linked = check
                    ? current.Requires?.Contains(other.ModId, StringComparer.OrdinalIgnoreCase) == true
                    : other.Requires?.Contains(current.ModId, StringComparer.OrdinalIgnoreCase) == true;
                if (linked) pending.Enqueue(other);
            }
        }
        // Apply only after the entire dependency chain has a valid plan.
        foreach (var (id, value) in changes)
        {
            if (check) _selected[id] = value;
            else _selected.Remove(id);
        }
    }
}

/// <summary>Shared by repository settings and the launch/deployment dialog. The host owns scrolling.</summary>
internal sealed class ExtraGallery : UserControl
{
    private readonly LauncherText _text;
    private readonly LauncherDialogTheme _theme;
    private readonly ExtraGalleryChoices _choices;
    private readonly ExtraGalleryTiles _tiles;
    private readonly TextBlock _warning;
    private readonly Action _selectionChanged;
    private readonly List<(PendingRepositoryExtra Item, ExtraGalleryTiles.Tile Tile)> _cards = [];

    internal IReadOnlyList<PendingRepositoryExtra> Selected => _choices.Selected;

    internal ExtraGallery(IReadOnlyList<PendingRepositoryExtra> items, LauncherText text, LauncherDialogTheme theme,
        IReadOnlyCollection<string> checkedIds, Action selectionChanged)
    {
        _text = text;
        _theme = theme;
        _selectionChanged = selectionChanged;
        _tiles = new(theme);
        _choices = new(items, text.Language);
        _warning = Label("");
        _warning.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(this, "ExtraGallery");
        var initial = checkedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(i => initial.Contains(i.Extra.Id)))
            Change(item, true, notify: false);

        var body = new StackPanel { Spacing = 10 };
        Content = body;
        var search = new TextBox { PlaceholderText = text.Get("extraGallerySearch"), MinWidth = 0 };
        AutomationProperties.SetAutomationId(search, "ExtraGallerySearch");
        AutomationProperties.SetName(search, search.PlaceholderText);
        LauncherComboBox Picker(string id, string label, params string[] keys)
        {
            var combo = new LauncherComboBox
            {
                ItemsSource = keys.Select(k => text.Get(k)).ToArray(), SelectedIndex = 0,
                MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(combo, id);
            AutomationProperties.SetName(combo, text.Get(label));
            return combo;
        }
        var kind = Picker("ExtraGalleryFilter", "workshopPresetFilter", "workshopFilterAll", "extraGalleryPack", "extraGallerySingle");
        var sort = Picker("ExtraGallerySort", "workshopSortLabel", "workshopSortDownloads", "workshopSortNewest",
            "extraGallerySmallest", "workshopSortName");
        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new());
        toolbar.ColumnDefinitions.Add(new());
        toolbar.ColumnDefinitions.Add(new());
        toolbar.Children.Add(search);
        toolbar.Children.Add(kind);
        toolbar.Children.Add(sort);
        void LayoutToolbar(double width)
        {
            bool narrow = width < 540;
            toolbar.RowSpacing = narrow ? 8 : 0;
            toolbar.ColumnDefinitions[0].Width = new GridLength(narrow ? 0 : 1, GridUnitType.Star);
            toolbar.ColumnDefinitions[1].Width = narrow ? new GridLength(2, GridUnitType.Star) : new GridLength(132);
            toolbar.ColumnDefinitions[2].Width = narrow ? new GridLength(3, GridUnitType.Star) : new GridLength(184);
            Grid.SetColumnSpan(search, narrow ? 3 : 1);
            Grid.SetRow(kind, narrow ? 1 : 0);
            Grid.SetColumn(kind, narrow ? 0 : 1);
            Grid.SetColumnSpan(kind, narrow ? 2 : 1);
            Grid.SetRow(sort, narrow ? 1 : 0);
            Grid.SetColumn(sort, 2);
        }
        LayoutToolbar(0);
        toolbar.SizeChanged += (_, e) =>
        {
            if ((e.PreviousSize.Width < 540) != (e.NewSize.Width < 540)) LayoutToolbar(e.NewSize.Width);
        };
        body.Children.Add(toolbar);
        if (items.Any(i => i.Migrate)) body.Children.Add(Label(text.Get("modsTransferNote")));
        body.Children.Add(_warning);
        var empty = Label(text.Get("modsNoMatches"));
        body.Children.Add(empty);
        var grid = ExtraGalleryTiles.CreateGrid();
        body.Children.Add(grid);
        foreach (var item in items)
        {
            var source = item.Workshop;
            bool pack = ExtraGalleryChoices.Pack(item) != null;
            string description = source?.LocalizedDescription(text.Language) ?? "";
            string title = pack ? $"{text.Get("extraGalleryPack")} · {item.Title}" : item.Title;
            var tile = _tiles.Create("ExtraItem_" + item.Extra.Id, title, source, source?.PreviewImage ?? source?.PreviewImages.FirstOrDefault(),
                pack, item.Description, description, source?.Downloads);
            _cards.Add((item, tile));
            if (tile.Button is ToggleButton toggle)
            {
                toggle.Checked += (_, _) => { if (_choices.Get(item) == null) Change(item, true); };
                toggle.Unchecked += (_, _) => { if (_choices.Get(item) != null) Change(item, false); };
            }
            else tile.Button.Click += (_, _) => EditPack(item, tile.Button);
        }
        void Filter()
        {
            string query = search.Text.Trim();
            var matches = _cards.Where(c => (kind.SelectedIndex switch
            {
                1 => ExtraGalleryChoices.Pack(c.Item) != null,
                2 => ExtraGalleryChoices.Pack(c.Item) == null,
                _ => true,
            }) && Matches(c.Item, query));
            var ordered = sort.SelectedIndex switch
            {
                1 => matches.OrderByDescending(c => c.Item.Workshop is { } w ? WorkshopCatalogSort.EffectiveUpdatedAt(w) : DateTimeOffset.MinValue),
                2 => matches.OrderBy(c => Size(c.Item) is > 0 and var size ? size : long.MaxValue),
                3 => matches.OrderBy(c => c.Item.Title, StringComparer.CurrentCultureIgnoreCase),
                _ => matches.OrderByDescending(c => c.Item.Workshop?.Downloads ?? -1),
            };
            grid.Children.Clear();
            foreach (var card in ordered.ThenBy(c => c.Item.Title, StringComparer.CurrentCultureIgnoreCase))
                grid.Children.Add(card.Tile.Button);
            ExtraGalleryTiles.Layout(grid);
            empty.Visibility = grid.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        search.TextChanged += (_, _) => Filter();
        kind.SelectionChanged += (_, _) => Filter();
        sort.SelectionChanged += (_, _) => Filter();
        RefreshCards();
        Filter();
        LauncherCornerStyle.Sweep(body, theme.Rounded);
    }

    private bool Matches(PendingRepositoryExtra item, string query)
    {
        bool Has(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        return query.Length == 0 || Has(item.Title) || Has(item.Extra.Id) || Has(item.Description) ||
            Has(item.Workshop?.DisplayAuthor) || Has(item.Workshop?.LocalizedDescription(_text.Language)) ||
            ExtraGalleryChoices.Pack(item)?.Components.Any(c => Has(c.LocalizedTitle(_text.Language))) == true;
    }

    private static long Size(PendingRepositoryExtra item) => ExtraGalleryChoices.Pack(item)?.Components.Sum(c => c.SizeBytes)
        ?? (item.Workshop is { SizeBytes: > 0 } w ? w.SizeBytes : item.SizeBytes);

    private void Change(PendingRepositoryExtra item, bool check, string[]? components = null, bool notify = true)
    {
        try
        {
            _choices.Set(item, check, components);
        }
        catch (InvalidOperationException error)
        {
            _warning.Text = $"{item.Title} · {error.Message}";
            _warning.Visibility = Visibility.Visible;
            RefreshCards();
            return;
        }
        if (!notify) return;
        _warning.Visibility = Visibility.Collapsed;
        RefreshCards();
        _selectionChanged();
    }

    private void RefreshCards()
    {
        foreach (var (item, tile) in _cards)
        {
            var selected = _choices.Get(item);
            long bytes = Size(item);
            string size = bytes > 0 ? LauncherPaths.FormatBytes(bytes) : "";
            if (ExtraGalleryChoices.Pack(item) is { } pack)
                size = selected?.PackComponents is { } parts
                    ? string.Format(CultureInfo.CurrentCulture, _text.Get("extraGalleryPackTotal"), parts.Length,
                        pack.Components.Count, LauncherPaths.FormatBytes(selected.SizeBytes))
                    : string.Format(CultureInfo.CurrentCulture, _text.Get("extraGalleryMax"), size);
            _tiles.Mark(tile, selected != null, size);
        }
    }

    private TextBlock Label(string caption) => new()
    {
        Text = caption, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(_theme.Muted),
    };

    private void EditPack(PendingRepositoryExtra item, ButtonBase sender)
    {
        if (ExtraGalleryChoices.Pack(item) is not { } pack || XamlRoot is not { } root) return;
        // The flyout owns a draft. Light dismissal, Escape and Cancel leave the current choice intact.
        var draft = (_choices.Get(item)?.PackComponents ?? item.PackComponents ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        draft.IntersectWith(pack.Components.Select(c => c.Id));
        var panel = new StackPanel { Spacing = 10 };
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Full };
        var header = Label(item.Title);
        header.FontSize = 18;
        header.FontWeight = FontWeights.SemiBold;
        header.Foreground = new SolidColorBrush(_theme.Title);
        panel.Children.Add(header);
        panel.Children.Add(Label(_text.Get("extraGalleryPackHint")));
        if (pack is { Layout: "ursa-v1", ActivationProvider: "ursa" })
            panel.Children.Add(Label(WorkshopPackActivation.Notice(pack, _text.Language)));
        var list = new StackPanel { Spacing = 8 };
        var grid = ExtraGalleryTiles.CreateGrid();
        var viewport = LauncherDialog.Scroll(list);
        panel.Children.Add(viewport);
        var options = new List<(PackComponent Part, ExtraGalleryTiles.Tile Tile)>();
        foreach (var part in pack.Components)
        {
            string name = part.LocalizedTitle(_text.Language);
            if (part.Required)
            {
                var required = Label($"{_text.Get("workshopCompanionRequired")} · {name}   {LauncherPaths.FormatBytes(part.SizeBytes)}");
                required.FontWeight = FontWeights.SemiBold;
                required.Foreground = new SolidColorBrush(_theme.Title);
                list.Children.Add(required);
                continue;
            }
            var tile = _tiles.Create("ExtraPackPart_" + part.Id, name, item.Workshop, part.ImageUrl, false);
            options.Add((part, tile));
            grid.Children.Add(tile.Button);
        }
        list.Children.Add(grid);
        var summary = Label("");
        AutomationProperties.SetAutomationId(summary, "ExtraPackSummary");
        panel.Children.Add(summary);
        var footer = new Grid { ColumnSpacing = 8, RowSpacing = 6 };
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Button Command(string id, string key)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = _text.Get(key), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(button, id);
            footer.ColumnDefinitions.Add(new());
            Grid.SetColumn(button, footer.Children.Count);
            footer.Children.Add(button);
            return button;
        }
        var drop = Command("ExtraPackDrop", "extraGalleryDrop");
        var cancel = Command("ExtraPackCancel", "cancel");
        var confirm = Command("ExtraPackConfirm", "extraGalleryConfirm");
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var style) && style is Style accent)
            confirm.Style = accent;
        panel.Children.Add(footer);
        bool syncing = false;
        void Refresh()
        {
            var effective = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var plan = WorkshopPackPlanner.Plan(pack, null, draft, [], _text.Language);
                effective.UnionWith(plan.Downloads.Select(c => c.Id));
                summary.Text = string.Format(CultureInfo.CurrentCulture, _text.Get("extraGalleryPackTotal"),
                    effective.Count, pack.Components.Count, LauncherPaths.FormatBytes(plan.Downloads.Sum(c => c.SizeBytes)));
                confirm.IsEnabled = true;
            }
            catch (InvalidOperationException error)
            {
                summary.Text = error.Message;
                confirm.IsEnabled = false;
                effective.UnionWith(draft);
            }
            foreach (var (part, tile) in options)
            {
                bool included = effective.Contains(part.Id);
                bool dependency = included && !draft.Contains(part.Id);
                tile.Button.IsEnabled = !dependency;
                string prefix = dependency ? _text.Get("workshopCompanionRequired") + " · " : "";
                syncing = true;
                try { _tiles.Mark(tile, included, prefix + LauncherPaths.FormatBytes(part.SizeBytes)); }
                finally { syncing = false; }
            }
        }
        foreach (var (part, tile) in options)
        {
            var toggle = (ToggleButton)tile.Button;
            toggle.Checked += (_, _) => { if (!syncing && draft.Add(part.Id)) Refresh(); };
            toggle.Unchecked += (_, _) => { if (!syncing && draft.Remove(part.Id)) Refresh(); };
        }
        drop.Click += (_, _) => { flyout.Hide(); Change(item, false); };
        cancel.Click += (_, _) => flyout.Hide();
        confirm.Click += (_, _) => { flyout.Hide(); Change(item, true, draft.ToArray()); };
        void Resize(XamlRoot senderRoot, XamlRootChangedEventArgs? _)
        {
            panel.Width = Math.Clamp(senderRoot.Size.Width - 94, 180, 670);
            viewport.MaxHeight = Math.Clamp(senderRoot.Size.Height - 304, 100, 420);
            bool narrow = panel.Width < 440;
            Grid.SetColumnSpan(drop, narrow ? 3 : 1);
            Grid.SetColumn(cancel, narrow ? 0 : 1);
            Grid.SetColumnSpan(cancel, narrow ? 2 : 1);
            Grid.SetRow(cancel, narrow ? 1 : 0);
            Grid.SetRow(confirm, narrow ? 1 : 0);
        }
        Refresh();
        Resize(root, null);
        flyout.Opening += (_, _) =>
        {
            LauncherDialog.ApplyFlyoutPalette(flyout, _theme);
            var presenter = new Style(typeof(FlyoutPresenter)) { BasedOn = flyout.FlyoutPresenterStyle };
            presenter.Setters.Add(new Setter { Property = MaxWidthProperty, Value = 716d });
            presenter.Setters.Add(new Setter { Property = MaxHeightProperty, Value = 680d });
            flyout.FlyoutPresenterStyle = presenter;
            LauncherCornerStyle.Sweep(panel, _theme.Rounded);
        };
        void Hide(object o, RoutedEventArgs args) => flyout.Hide();
        flyout.Opened += (_, _) =>
        {
            root.Changed += Resize;
            Unloaded += Hide;
        };
        flyout.Closed += (_, _) =>
        {
            root.Changed -= Resize;
            Unloaded -= Hide;
        };
        flyout.ShowAt(sender);
    }
}
