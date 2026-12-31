using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private enum ScoutSection { Overview, Personal, Repos, Gpu, Hardware, Stability, Estimate, Servers }
    private static readonly string[] ScoutTabKeys = ["Overview", "Personal", "Repos", "Gpu", "Hardware", "Stability", "Estimate", "Servers"];
    private ScoutSection _scoutSection;
    private ScoutSnapshot? _scoutData;
    private long _nextScoutRefresh;
    private bool UsesScoutSummary => _scoutSection is not (ScoutSection.Personal or ScoutSection.Servers);
    private bool _scoutLoading, _updatingDatabaseControls, _scoutFailed;
    private bool _databaseRevealQueued;
    private string? _scoutRepo;
    private int _scoutPage;
    private sealed record DatabaseLocation(ScoutSection Section, string? Repo, string Query,
        int Page, double Offset, string ButtonId);
    private readonly Stack<DatabaseLocation> _databaseHistory = new();
    private Button? _databaseInvoker;
    private DatabaseLocation? _databaseReturn;
    private Button? _databaseReturnTarget;
    private string _databaseQuery = "";
    private readonly List<(Button Tab, Border Mark, FontIcon Icon, TextBlock Label)> _scoutTabs = [];
    private const double DatabaseIconCell = 40;
    private const double DatabaseRailInset = 8;
    private const int ScoutPageSize = 12;
    private bool ScoutCompact => DatabaseDetail.ActualWidth < 510;

    private string Db(string key) => _text.Get("scoutDb" + key);
    private static string DbNumber(int value) => value.ToString("N0", CultureInfo.CurrentCulture);
    private static string DbValue(double? value) => value is double n && double.IsFinite(n) ? n.ToString("0.#") : "—";
    private static string DbRate(double? value) => value is >= 0 and <= 1 ? value.Value.ToString("P1") : "—";
    private static string DbDevices(int count) => count > 0 ? DbNumber(count) : "—";

    private void SyncDatabasePage(ScoutSection? section = null)
    {
        bool show = OnLaunchPage;
        Stage.Visibility = _basePage == ShellPage.Home ? Visibility.Visible : Visibility.Collapsed;
        DatabaseHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DatabaseHost.IsHitTestVisible = !MainInteractionBlocked;
        if (!show) return;
        HideFramePreview();
        if (section.HasValue) SelectScoutSection(section.Value, prepare: true);
        ConfigureDatabase();
        if (section.HasValue) DatabaseScroll.ChangeView(null, 0, null, true);
        SyncDatabaseSources();
    }

    private void SyncDatabaseSources()
    {
        _ = EnsurePersonalReportsAsync();
        if (UsesScoutSummary && Environment.TickCount64 >= _nextScoutRefresh)
            _ = RefreshDatabaseAsync();
    }

    private static void DbDescribe(Control control, string label)
    {
        AutomationProperties.SetName(control, label);
        ToolTipService.SetToolTip(control, label);
    }

    private void ConfigureDatabase()
    {
        _updatingDatabaseControls = true;
        try
        {
            DatabaseTitle.Text = Db("Title");
            DbDescribe(DatabaseRefresh, Db("Refresh"));
            DatabaseRetry.Content = _text.Get("taskCenterRetry");
            DbDescribe(DatabaseRetry, Db("Refresh"));
            DatabaseRefresh.Width = DatabaseRefresh.Height = DatabaseIconCell;
            LauncherFocusFrost.SetContentPadding(DatabaseRefresh, new Thickness(0), HorizontalAlignment.Center);
            if (DatabaseRefresh.Content is Grid wrapper &&
                wrapper.Children.OfType<ContentPresenter>().FirstOrDefault()?.Content is FontIcon refreshIcon)
                refreshIcon.FontSize = 16;
            DatabaseSearch.PlaceholderText = Db("Search");
            AutomationProperties.SetName(DatabaseSearch, Db("Search"));
            // Preserve tab focus and scroll position when revisiting the database.
            if (_scoutTabs.Count > 0)
            {
                for (int i = 0; i < _scoutTabs.Count; i++)
                {
                    var entry = _scoutTabs[i];
                    entry.Label.Text = Db(ScoutTabKeys[i]);
                    DbDescribe(entry.Tab, entry.Label.Text);
                }
            }
            else CreateDatabaseTabs();
        }
        finally { _updatingDatabaseControls = false; }
        UpdateDatabaseLayout();
        RenderDatabase();
    }

    private void CreateDatabaseTabs()
    {
        string[] glyphs = ["\uE9D9", "\uE77B", "\uE7B8", "\uE7F4", "\uE950", "\uE9F9", "\uE8EF", "\uE968"];
        foreach (var section in Enum.GetValues<ScoutSection>())
        {
            string key = ScoutTabKeys[(int)section], label = Db(key);
            var tab = DbButton(label, "Database" + key, () => SelectScoutSection(section));
            tab.HorizontalAlignment = tab.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            tab.VerticalContentAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(tab, label);
            // The selection mark overlays the icon cell. Hiding the caption
            // must not leave an empty column or shift the icon off centre.
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(DatabaseIconCell) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var mark = new Border { Width = 3, Height = 16, Margin = new Thickness(4, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(2), Background = DbBrush("GreetingAccentBrush") };
            var icon = new FontIcon { Glyph = glyphs[(int)section], FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") };
            var caption = DbText(label, 14, bold: true);
            DbPlace(row, mark, 0);
            DbPlace(row, icon, 0);
            DbPlace(row, caption, 1);
            tab.Content = row;
            (section is ScoutSection.Estimate or ScoutSection.Servers ? DatabaseTools : DatabaseTabs).Children.Add(tab);
            _scoutTabs.Add((tab, mark, icon, caption));
            _mainFocusFrost.Attach(tab);
        }
    }

    private bool TryBackDatabase()
    {
        if (_closed || !OnLaunchPage || MainInteractionBlocked || !_databaseHistory.TryPop(out var location))
            return false;
        SelectScoutSection(location.Section, location.Repo, location);
        return true;
    }

    private void SelectScoutSection(ScoutSection section, string? repo = null, DatabaseLocation? restore = null, bool prepare = false)
    {
        if (!prepare && restore is null && repo is null && _scoutRepo is null && section == _scoutSection)
            return;
        // Only drill-downs belong to the local history. Explicit navigation via a rail tab
        // or Ctrl+K starts a new route instead of forcing the user back through every tab.
        if (restore is null)
        {
            if (_databaseInvoker is { } source && !_scoutTabs.Any(x => x.Tab == source))
                _databaseHistory.Push(new(_scoutSection, _scoutRepo, DatabaseSearch.Text, _scoutPage,
                    DatabaseScroll.VerticalOffset, AutomationProperties.GetAutomationId(source)));
            else _databaseHistory.Clear();
        }
        _databaseReturn = restore;
        _databaseReturnTarget = null;
        int direction = restore is not null ? -1 : repo is not null ? 1 : _scoutRepo is not null && section == _scoutSection
            ? -1 : ((int)section).CompareTo((int)_scoutSection);
        _scoutSection = section;
        _scoutRepo = repo;
        QueueSkinPresentation();
        _scoutPage = restore?.Page ?? 0;
        _updatingDatabaseControls = true;
        DatabaseSearch.Text = _databaseQuery = restore?.Query ?? "";
        _updatingDatabaseControls = false;
        if (prepare) return;
        UpdateDatabaseLayout();
        RenderDatabase(resetScroll: true, animate: true, direction: direction);
        if (restore != null)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!ReferenceEquals(_databaseReturn, restore)) return;
                var target = _databaseReturnTarget;
                _databaseReturn = null;
                _databaseReturnTarget = null;
                if (_closed || !OnLaunchPage || MainInteractionBlocked) return;
                DatabaseScroll.UpdateLayout();
                if (target is { IsLoaded: true, IsEnabled: true }) target.Focus(FocusState.Programmatic);
                else if (DatabaseSearch.Visibility == Visibility.Visible) DatabaseSearch.Focus(FocusState.Programmatic);
                else _scoutTabs[(int)_scoutSection].Tab.Focus(FocusState.Programmatic);
                DatabaseScroll.ChangeView(null, Math.Min(restore.Offset, DatabaseScroll.ScrollableHeight), null, true);
            });
        SyncServerPolling();
        SyncDatabaseSources();
    }

    private void DatabaseSearch_TextChanged(object sender, TextChangedEventArgs args)
    {
        // TextChanged can be deferred beyond the programmatic restore. Do not reset
        // pagination or scroll position for text already applied to the rendered view.
        if (_updatingDatabaseControls || DatabaseHost.Visibility != Visibility.Visible || DatabaseSearch.Text == _databaseQuery) return;
        _databaseQuery = DatabaseSearch.Text;
        _databaseReturn = null;
        _databaseReturnTarget = null;
        _scoutPage = 0;
        RenderDatabase(resetScroll: true);
    }

    private void DatabaseHost_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_closed || DatabaseHost.Visibility != Visibility.Visible || args.NewSize.Width <= 0) return;
        UpdateDatabaseLayout();
    }

    private void DatabaseDetail_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_closed || DatabaseHost.Visibility != Visibility.Visible || args.NewSize.Width <= 0) return;
        static int Layout(double width) => width < 510 ? 0 : width < 735 ? 1 : 2;
        if (Layout(args.NewSize.Width) != Layout(args.PreviousSize.Width)) RenderDatabase();
    }

    private void UpdateDatabaseLayout()
    {
        if (_scoutTabs.Count == 0) return;
        bool search = _scoutRepo is null && _scoutSection is ScoutSection.Repos or ScoutSection.Gpu;
        double width = DatabaseHost.ActualWidth;
        // Keep the route clear of localized headings, search and inline notes.
        ChartQuietZone.Visibility = _scoutSection == ScoutSection.Overview && (width < 695 || width >= 920)
            ? Visibility.Collapsed : Visibility.Visible;
        bool compact = width < 695;
        double nav = compact ? DatabaseIconCell + 2 * DatabaseRailInset : 226;
        double detail = Math.Max(0, width - nav);
        bool shortPane = DatabaseHost.ActualHeight is > 0 and < 445;
        DatabaseNavColumn.Width = new GridLength(nav);
        DatabaseNav.RowDefinitions[0].MinHeight = compact ? 0 : ShellPageHeader.RowHeight;
        // Let the ScrollViewer use the full rail; keep the scrollbar outside
        // the hit targets and the fixed refresh button on the same axis.
        DatabaseNav.RowSpacing = compact ? 4 : 10;
        DatabaseNav.Margin = compact ? new Thickness(0, ShellPageHeader.Top(shortPane), 0, 8)
            : new Thickness(ShellPageHeader.Left - DatabaseTitle.Margin.Left, ShellPageHeader.Top(shortPane), 20, 10);
        DatabaseTabs.Spacing = DatabaseTools.Spacing = compact ? 4 : 1;
        DatabaseRefresh.Margin = compact ? new Thickness(DatabaseRailInset, 0, 0, 0) : new Thickness(0);
        DatabaseTitle.Visibility = DatabaseUpdated.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        DatabaseHeading.Text = Db(ScoutTabKeys[(int)_scoutSection]);
        DatabaseHeading.FontSize = compact || (search && detail < 700 && _text.Language is "en" or "ja") ? 24 : 32;
        ToolTipService.SetToolTip(DatabaseHeading, DatabaseHeading.Text);
        DatabaseDetail.Margin = new Thickness(compact ? 12 : detail < 900 ? 24 : 32, ShellPageHeader.DetailTop(shortPane),
            compact ? 6 : detail < 900 ? 28 : detail < 1300 ? 44 : 68, 0);
        DatabaseSearch.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
        DatabaseSearch.Width = Math.Clamp(detail * .38, 130, 250);
        for (int i = 0; i < _scoutTabs.Count; ++i)
        {
            var (tab, mark, icon, label) = _scoutTabs[i];
            bool active = i == (int)_scoutSection;
            tab.Height = DatabaseIconCell;
            tab.Width = compact ? DatabaseIconCell : double.NaN;
            tab.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            tab.Margin = DatabaseRefresh.Margin;
            LauncherFocusFrost.SetContentPadding(tab, compact ? new Thickness(0) : new Thickness(0, 0, 10, 0));
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            mark.Opacity = active ? 1 : 0;
            icon.Foreground = DbBrush(active && !_highContrast ? "GreetingAccentBrush" : "TextBrush");
            tab.Background = DbBrush(active && _highContrast ? "BadgeBrush" : "TransparentShellBrush");
            _mainFocusFrost.SetPinnedHighlight(tab, active);
            AutomationProperties.SetItemStatus(tab, active ? _text.Get("shellActive") : "");
        }
        if (_databaseRevealQueued) return;
        _databaseRevealQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _databaseRevealQueued = false;
            if (_closed || DatabaseHost.Visibility != Visibility.Visible || _scoutTabs.Count == 0) return;
            var current = _scoutTabs.FirstOrDefault(item => item.Tab.FocusState != FocusState.Unfocused).Tab
                ?? _scoutTabs[(int)_scoutSection].Tab;
            if (current.IsLoaded)
                current.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    private void DatabaseRefresh_Click(object sender, RoutedEventArgs args)
    {
        if (_scoutSection == ScoutSection.Personal) _ = UpdatePersonalReportsAsync();
        else if (_scoutSection == ScoutSection.Servers) SyncServerPolling(force: true);
        else _ = RefreshDatabaseAsync();
    }

    private async Task RefreshDatabaseAsync()
    {
        if (_scoutLoading || _closed) return;
        _scoutLoading = true;
        bool hadData = _scoutData is not null;
        UpdateDatabaseStatus();
        try
        {
            var result = await ScoutDatabase.LoadAsync(_modules.Token);
            if (_closed) return;
            _scoutFailed = result is null;
            // A failed refresh must not replace a newer in-memory result with older disk data.
            if (result is not null && (!result.FromCache || _scoutData is null || result.UpdatedAt > _scoutData.UpdatedAt))
                _scoutData = result;
            else if (result?.FromCache == true)
                _scoutFailed = true;
        }
        catch (OperationCanceledException) when (_modules.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            _scoutFailed = true;
            Engine.LauncherLog.Write("scout", error.GetType().Name);
        }
        finally
        {
            _scoutLoading = false;
            if (!_closed)
            {
                // Back off after failure or a cache hit. Explicit refresh always bypasses this delay.
                _nextScoutRefresh = Environment.TickCount64 +
                    (_scoutFailed || _scoutData?.FromCache == true ? 30_000 : 300_000);
                if (UsesScoutSummary && DatabaseHost.Visibility == Visibility.Visible)
                {
                    if (_scoutFailed && hadData) UpdateDatabaseStatus();
                    else RenderDatabase(animate: !hadData && _scoutData is not null);
                }
            }
        }
    }

    private void UpdateDatabaseStatus()
    {
        bool missing = UsesScoutSummary && _scoutData is null;
        DatabaseNotice.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        if (missing)
        {
            DatabaseNoticeText.Text = Db(_scoutLoading || !_scoutFailed ? "Loading" : "Offline");
            DatabaseRetry.Visibility = _scoutFailed ? Visibility.Visible : Visibility.Collapsed;
            DatabaseRetry.IsEnabled = !_scoutLoading;
        }
        if (_scoutSection == ScoutSection.Personal)
        {
            DatabaseBusy.Visibility = _reportsBusy ? Visibility.Visible : Visibility.Collapsed;
            DatabaseRefresh.IsEnabled = !_reportsBusy;
            DatabaseUpdated.Text = Db("LocalOnly");
            ToolTipService.SetToolTip(DatabaseUpdated, DatabaseUpdated.Text);
            return;
        }
        bool servers = _scoutSection == ScoutSection.Servers;
        bool busy = servers ? _serversLoading : _scoutLoading;
        DatabaseBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        DatabaseRefresh.IsEnabled = !busy;
        if (servers)
        {
            DatabaseUpdated.Text = _serverOnline is { } online
                ? (online.FromCache ? Db("Cached") + "  ·  " : "") + string.Format(Db("Updated"), online.UpdatedAt.ToLocalTime().ToString("T"))
                : busy ? Db("Loading") : "";
            ToolTipService.SetToolTip(DatabaseUpdated, DatabaseUpdated.Text);
            return;
        }
        string stamp = _scoutData?.UpdatedAt is { } updated
            ? string.Format(Db("Updated"), updated.ToLocalTime().ToString("g")) : Db("Source");
        if (_scoutFailed || _scoutData?.FromCache == true) stamp = Db("Cached") + "  ·  " + stamp;
        DatabaseUpdated.Text = missing ? "" : _scoutLoading ? Db("Loading") : stamp;
        ToolTipService.SetToolTip(DatabaseUpdated, DatabaseUpdated.Text);
    }

    private void RenderDatabase(bool resetScroll = false, bool animate = false, int direction = 0)
    {
        if (_closed || DatabaseHost.Visibility != Visibility.Visible) return;
        UpdateDatabaseStatus();
        if (resetScroll) DatabaseScroll.ChangeView(null, 0, null, true);
        StopEntrance(DatabaseBody);
        DatabaseBody.Children.Clear();
        if (_databaseHistory.Count > 0 && (_scoutRepo is null || _scoutData is null))
            DatabaseBody.Children.Add(DbButton("‹  " + _text.Get("back"), "ScoutBack", () => TryBackDatabase()));
        if (_scoutSection == ScoutSection.Personal) RenderPersonalReports();
        else if (_scoutSection == ScoutSection.Servers) RenderScoutServers();
        else if (_scoutData is not { } data)
        {
            if (_scoutSection == ScoutSection.Overview && _reports.Runs.Length > 0)
                RenderLocalRecommendations(null);
            if (DatabaseBody.Children.Count == 0) return;
        }
        else switch (_scoutSection)
        {
            case ScoutSection.Overview: RenderScoutOverview(data); break;
            case ScoutSection.Repos:
            case ScoutSection.Gpu: RenderScoutPerformance(data); break;
            case ScoutSection.Hardware: RenderScoutHardware(data); break;
            case ScoutSection.Stability: RenderScoutStability(data); break;
            case ScoutSection.Estimate: RenderScoutEstimate(data); break;
        }
        if (DatabaseBody.Children.Count == 0) DatabaseBody.Children.Add(DbText(Db("Empty"), 14, muted: true));
        LauncherCornerStyle.Sweep(DatabaseBody);
        if (animate && ShellMotion && _pageMotion is null && !PreferencesPane.IsOpen)
            AnimateEntrance(DatabaseBody, TimeSpan.Zero, fadeFrom: .45, direction: direction);
    }

    private Brush DbBrush(string name) => (Brush)Root.Resources[name];

    private TextBlock DbText(string value, double size = 14, bool muted = false, bool bold = false, bool wrap = false)
    {
        var text = new TextBlock
        {
            Text = value, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = DbBrush(muted ? "MutedBrush" : "TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        if (value.Length > 12) ToolTipService.SetToolTip(text, value);
        return text;
    }

    private Button DbButton(string label, string id, Action invoke)
    {
        var button = new Button { Content = label, Style = (Style)Root.Resources["ShellCommand"], Padding = new Thickness(8, 0, 8, 0), Height = 32 };
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetAutomationId(button, id);
        if (_databaseReturn?.ButtonId == id) _databaseReturnTarget = button;
        button.Click += (_, _) =>
        {
            PlayThemeSound("select");
            // UI Automation may invoke a button without moving keyboard focus to it.
            _databaseInvoker = button;
            try { invoke(); }
            finally { _databaseInvoker = null; }
        };
        return button;
    }

    private static Grid DbGrid(params double[] widths)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        foreach (double width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        return grid;
    }

    private static void DbPlace(Grid grid, FrameworkElement child, int column, int row = 0)
    {
        Grid.SetColumn(child, column);
        Grid.SetRow(child, row);
        grid.Children.Add(child);
    }

    private Border DbCard(UIElement child, int padding = 14) => new()
    {
        Background = DbBrush("DatabaseCardBrush"), BorderBrush = DbBrush("DatabaseLineBrush"),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
        Padding = new Thickness(padding), Child = child
    };

    private void ScoutTotals(params (string Key, int Value, string Glyph)[] metrics)
    {
        int columns = ScoutCompact && metrics.Length == 4 ? 2 : metrics.Length;
        var grid = DbGrid(Enumerable.Repeat(1d, columns).ToArray());
        for (int i = 0; i < metrics.Length; ++i)
        {
            if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var (key, value, glyph) = metrics[i];
            var content = new StackPanel { Spacing = 4 };
            var caption = new Grid { ColumnSpacing = 7 };
            caption.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            caption.ColumnDefinitions.Add(new ColumnDefinition());
            DbPlace(caption, new FontIcon { Glyph = glyph, FontSize = 15, Foreground = DbBrush("GreetingAccentBrush"),
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") }, 0);
            DbPlace(caption, DbText(Db(key), 13, muted: true), 1);
            content.Children.Add(caption);
            content.Children.Add(DbText(DbNumber(value), ScoutCompact ? 21 : 25, bold: true));
            DbPlace(grid, DbCard(content, ScoutCompact ? 10 : 14), i % columns, i / columns);
        }
        DatabaseBody.Children.Add(grid);
    }

    private void ScoutPairCards(FrameworkElement first, FrameworkElement second)
    {
        if (DatabaseDetail.ActualWidth < 735)
        {
            DatabaseBody.Children.Add(first);
            DatabaseBody.Children.Add(second);
            return;
        }
        var grid = DbGrid(1, 1);
        DbPlace(grid, first, 0);
        DbPlace(grid, second, 1);
        DatabaseBody.Children.Add(grid);
    }

    private FrameworkElement ScoutBars(string title, IEnumerable<(string Name, int Count, string Info)> items, ScoutSection? more = null, int? total = null)
    {
        var content = new StackPanel { Spacing = 10 };
        var heading = new Grid();
        var caption = DbText(Db(title), 16, bold: true);
        heading.Children.Add(caption);
        if (more is { } section)
        {
            var action = DbButton(Db("More"), "ScoutMore" + title, () => SelectScoutSection(section));
            action.HorizontalAlignment = HorizontalAlignment.Right;
            action.Foreground = DbBrush("GreetingAccentBrush");
            action.FontSize = 12;
            action.Height = 28;
            action.MinHeight = 0;
            caption.Margin = new Thickness(0, 0, 92, 0);
            heading.Children.Add(action);
        }
        content.Children.Add(heading);
        var entries = items.ToList();
        if (entries.Count == 0) content.Children.Add(DbText(Db("Empty"), 13, muted: true));
        double max = Math.Max(1, total ?? (entries.Count > 0 ? entries.Max(x => x.Count) : 0));
        foreach (var item in entries)
        {
            var grid = new Grid { ColumnSpacing = 8, RowSpacing = 5 };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            DbPlace(grid, DbText(item.Name, 13), 0);
            var count = DbText(item.Info, 12, muted: true);
            DbPlace(grid, count, 1);
            var track = DbGrid(Math.Max(0, item.Count / max), Math.Max(0, 1 - item.Count / max));
            track.ColumnSpacing = 0;
            track.Background = DbBrush("DatabaseLineBrush");
            track.Height = 4;
            DbPlace(track, new Border { Background = DbBrush("GreetingAccentBrush") }, 0);
            Grid.SetColumnSpan(track, 2);
            DbPlace(grid, track, 0, 1);
            content.Children.Add(grid);
        }
        return DbCard(content);
    }

    private FrameworkElement ScoutCounts(string title, IEnumerable<ScoutCount> counts, int take, ScoutSection? more = null) =>
        ScoutBars(title, counts.OrderByDescending(x => x.Count).Take(take).Select(x =>
            (x.Name, x.Count, x.Share is > 0 ? $"{DbNumber(x.Count)}  ·  {DbRate(x.Share)}" : DbNumber(x.Count))), more);

    private void RenderScoutOverview(ScoutSnapshot s)
    {
        ScoutTotals(("Samples", s.Samples, "\uE9D9"), ("Devices", s.Devices, "\uE7F4"),
            ("GpuCount", s.GpuCount, "\uE950"), ("RepoCount", s.RepoCount, "\uE7B8"));
        RenderLocalRecommendations(s);
        ScoutPairCards(ScoutBars("TopRepos", s.Repos.Where(x => x.Samples > 0).OrderByDescending(x => x.Samples)
            .Take(6).Select(x => (RepositoryColors.Label(x.Repo), x.Samples,
                $"{DbNumber(x.Samples)} {Db("Samples")}  ·  {DbValue(x.AvgFps)} FPS")), ScoutSection.Repos),
            ScoutCounts("TopGpus", s.Gpus, 6, ScoutSection.Hardware));
        ScoutTotals(("Active24", s.Active24h, "\uE823"), ("Active7", s.Active7d, "\uE787"),
            ("FpsDevices", s.FpsDevices, "\uE9F9"), ("Runs", s.Runs, "\uE768"));
        DatabaseBody.Children.Add(DbText(Db("MetricNote"), 12, muted: true, wrap: true));
    }

    private void RenderScoutHardware(ScoutSnapshot s)
    {
        ScoutPairCards(ScoutCounts("Card", s.Gpus, 12), ScoutCounts("Cpu", s.Cpus, 12));
        ScoutPairCards(ScoutCounts("Ram", s.Ram, 10), ScoutCounts("Os", s.Os, 10));
        if (s.RamTypes.Count > 0) DatabaseBody.Children.Add(ScoutCounts("RamType", s.RamTypes, 10));
    }

    private sealed record DbRow(string[] Cells, string? Repo = null);
    private void ScoutTable(string title, string[] columns, IEnumerable<DbRow> source, bool paged = false)
    {
        var rows = source.ToList();
        var box = new StackPanel { Spacing = 4 };
        if (title.Length > 0) box.Children.Add(DbText(title, 16, bold: true));
        var list = new StackPanel { Spacing = 1 };
        var widths = Enumerable.Repeat(1d, columns.Length).ToArray();
        widths[0] = columns[0] == Db("Card") ? 2.65 : 1.9;
        Grid Line(string[] cells, bool header)
        {
            var grid = DbGrid(widths);
            grid.ColumnSpacing = ScoutCompact ? 6 : 12;
            grid.MinHeight = header ? 32 : 38;
            grid.Padding = new Thickness(10, 0, 10, 0);
            for (int i = 0; i < columns.Length; ++i)
            {
                var cell = DbText(cells[i], header ? 12 : 13, muted: header, bold: !header && i == 0,
                    wrap: header || i == 0);
                cell.MaxLines = 2;
                if (i != 0) cell.TextAlignment = TextAlignment.Right;
                DbPlace(grid, cell, i);
            }
            return grid;
        }
        list.Children.Add(Line(columns, true));
        if (rows.Count == 0)
            list.Children.Add(DbText(Db(string.IsNullOrWhiteSpace(DatabaseSearch.Text) ? "Empty" : "NoMatch"), 14, muted: true));
        int pages = Math.Max(1, (rows.Count + ScoutPageSize - 1) / ScoutPageSize);
        if (paged) _scoutPage = Math.Clamp(_scoutPage, 0, pages - 1);
        int index = 0;
        foreach (var row in paged ? rows.Skip(_scoutPage * ScoutPageSize).Take(ScoutPageSize) : rows.AsEnumerable())
        {
            var line = Line(row.Cells, false);
            if (row.Repo is { } repo)
            {
                var open = DbButton(string.Join("  ", row.Cells), $"ScoutRow_{index}", () => SelectScoutSection(ScoutSection.Repos, repo));
                open.Content = line;
                open.Padding = new Thickness(0);
                open.HorizontalAlignment = open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                open.Height = double.NaN;
                open.MinHeight = 38;
                ToolTipService.SetToolTip(open, repo);
                list.Children.Add(open);
            }
            else list.Children.Add(line);
            ++index;
        }
        box.Children.Add(DbCard(list, 6));
        if (paged && pages > 1)
        {
            var pager = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10 };
            void Page(int delta) { _scoutPage += delta; RenderDatabase(true, true, delta); DatabaseSearch.Focus(FocusState.Programmatic); }
            var prev = DbButton(Db("Previous"), "DatabasePrevious", () => Page(-1));
            var next = DbButton(Db("Next"), "DatabaseNext", () => Page(1));
            prev.IsEnabled = _scoutPage > 0;
            next.IsEnabled = _scoutPage + 1 < pages;
            pager.Children.Add(prev);
            pager.Children.Add(DbText($"{_scoutPage + 1} / {pages}", 13, muted: true));
            pager.Children.Add(next);
            box.Children.Add(pager);
        }
        DatabaseBody.Children.Add(box);
    }

    private void RenderScoutPerformance(ScoutSnapshot data)
    {
        var query = DatabaseSearch.Text.Trim();
        bool Match(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        bool Fits(ScoutRepo r) => Match(r.Repo) || Match(RepositoryColors.Label(r.Repo));
        DatabaseBody.Children.Add(DbText(Db("MetricNote"), 12, muted: true, wrap: true));

        if (_scoutRepo is { } selected)
        {
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            heading.Children.Add(DbButton("‹  " + _text.Get("back"), "ScoutAllRepos", () => TryBackDatabase()));
            heading.Children.Add(DbText(RepositoryColors.Label(selected), 18, bold: true));
            DatabaseBody.Children.Add(heading);
            if (data.Repos.FirstOrDefault(x => x.Repo == selected) is not { } repo)
            {
                DatabaseBody.Children.Add(DbText(Db("NoMatch"), muted: true, wrap: true));
                return;
            }
            RenderRecommendationLinks(repo.Repo);
            RenderReportBookmarkActions(repo);
            void Detail(string key, IReadOnlyList<ScoutMetric> list)
            {
                if (list.Count == 0) return;
                ScoutTable(Db(key), [Db(key), Db("Samples"), Db("Fps"), Db("Low"), Db("Vram")],
                    list.OrderByDescending(m => m.Samples).Select(m => new DbRow([m.Name, DbNumber(m.Samples),
                        DbValue(m.AvgFps), DbValue(m.Low1Fps), m.PeakVramGb is { } gb ? $"{gb:0.#} GB" : "—"])));
            }
            Detail("Build", repo.Builds);
            Detail("Card", repo.Gpus);
            var pairs = data.BuildPairs.Where(x => x.Repo == repo.Repo).ToList();
            if (pairs.Count > 0)
                ScoutTable(Db("Compare"), [Db("Build"), Db("Devices"), Db("Delta")], pairs.Select(p =>
                    new DbRow([$"{p.From} → {p.To}", DbDevices(p.Devices), p.FpsChange is { } change ? $"{change:+0.#;-0.#;0}%" : "—"])));
            return;
        }

        if (_scoutSection == ScoutSection.Gpu)
        {
            var cards = data.Repos.SelectMany(r => r.Gpus.Where(m => Fits(r) || Match(m.Name))
                .Select(m => (Repo: r, Card: m))).OrderByDescending(pair => pair.Card.Samples);
            ScoutTable("", [Db("Card"), Db("Name"), Db("Samples"), Db("Fps"), Db("Low")],
                cards.Select(x => new DbRow([x.Card.Name, RepositoryColors.Label(x.Repo.Repo),
                    DbNumber(x.Card.Samples), DbValue(x.Card.AvgFps), DbValue(x.Card.Low1Fps)], x.Repo.Repo)), true);
            return;
        }

        var result = data.Repos.Where(r => Fits(r) || r.Builds.Any(x => Match(x.Name)) || r.Gpus.Any(x => Match(x.Name)))
            .OrderByDescending(r => r.Samples);
        ScoutTable("", [Db("Name"), Db("Samples"), Db("Devices"), Db("Fps"), Db("Low"), Db("Typical")],
            result.Select(r => new DbRow([RepositoryColors.Label(r.Repo) + "  ›", DbNumber(r.Samples), DbDevices(r.Devices),
                DbValue(r.AvgFps), DbValue(r.Low1Fps), r.FpsMin is { } min && r.FpsMax is { } max ? $"{min:0.#}–{max:0.#}" : "—"], r.Repo)), true);
    }

    private void RenderScoutStability(ScoutSnapshot data)
    {
        DatabaseBody.Children.Add(DbText(Db("Timing"), 12, muted: true, wrap: true));
        ScoutTable(Db("Stability"), [Db("Name"), Db("Outcomes"), Db("Success"), Db("Rate"), Db("Stable")],
            data.Repos.Where(r => r.Outcomes > 0).OrderByDescending(r => r.Outcomes).Select(r =>
                new DbRow([RepositoryColors.Label(r.Repo), DbNumber(r.Outcomes), DbRate(r.SuccessRate),
                    DbRate(r.CrashRate), DbRate(r.Stable30Rate)], r.Repo)));
        if (data.Daily.Count > 0)
            ScoutTable(Db("Daily"), [Db("Date"), Db("Runs"), Db("Normal"), Db("Crashes"), Db("Forced"), Db("Unknown")],
                data.Daily.OrderByDescending(d => d.Date).Take(14).Select(d =>
                    new DbRow([d.Date, DbNumber(d.Runs), DbNumber(d.Success), DbNumber(d.Crashes), DbNumber(d.Forced), DbNumber(d.Unknown)])));
        if (data.Crashes.Count > 0)
        {
            DatabaseBody.Children.Add(ScoutCounts("Crash", data.Crashes, 10));
            DatabaseBody.Children.Add(DbText(Db("CrashNote"), 12, muted: true, wrap: true));
        }
    }
}
