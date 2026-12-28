using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _serverPoll;
    private ScoutOnlineSnapshot? _serverOnline;
    private Dictionary<string, ScoutServerMetrics> _metrics = [];
    private bool _serversLoading, _serversChecked, _sourcesExpanded;

    private void SyncServerPolling(bool force = false)
    {
        bool show = !_closed && !PreferencesPane.IsOpen && _visiblePage == ShellPage.Launch && _scoutSection == ScoutSection.Servers;
        if (show && !force && _serverPoll is not null) return;
        _serverPoll?.Cancel();
        _serverPoll = null;
        _serversLoading = false;
        if (!show) return;
        _serverPoll = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = PollServersAsync(_serverPoll, force);
    }

    private async Task PollServersAsync(CancellationTokenSource owner, bool force)
    {
        using (owner)
        try
        {
            while (!owner.IsCancellationRequested)
            {
                if (!_hiddenInTray && !_hostWindowState.IsMinimized)
                {
                    _serversLoading = force || !_serversChecked;
                    if (_serversLoading) UpdateDatabaseStatus();
                    var online = ScoutServers.LoadAsync(owner.Token);
                    var metrics = ScoutServerMetrics.LoadAsync(owner.Token);
                    try
                    {
                        await Task.WhenAll(online, metrics);
                    }
                    catch (Exception error) when (!owner.IsCancellationRequested)
                    {
                        Engine.LauncherLog.Write("scout-servers", error.GetType().Name);
                    }
                    if (owner.IsCancellationRequested || _closed) return;
                    _serverOnline = online.IsCompletedSuccessfully ? online.Result : null;
                    _metrics = metrics.IsCompletedSuccessfully ? metrics.Result : [];
                    _serversLoading = false;
                    _serversChecked = true;
                    force = false;
                    UpdateDatabaseStatus();
                    UpdateServerCards();
                }
                await Task.Delay(ScoutServers.RefreshInterval, owner.Token);
            }
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        finally
        {
            if (_serverPoll == owner) _serverPoll = null;
        }
    }

    private static string MetricBytes(double? bytes, bool rate = false)
    {
        if (bytes is not double n) return "—";
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        int unit = 0;
        while (n >= 1024 && unit < units.Length - 1) { n /= 1024; ++unit; }
        return n.ToString(n >= 100 ? "0" : "0.#") + " " + units[unit] + (rate ? "/s" : "");
    }

    private readonly ContentControl _serverCards = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    private Button? _sourcesToggle;

    private void RenderScoutServers()
    {
        DatabaseBody.Children.Add(_serverCards);
        _sourcesToggle = DbButton("", "ScoutOnlineToggle", () =>
        {
            _sourcesExpanded = !_sourcesExpanded;
            UpdateServerCards();
        });
        DatabaseBody.Children.Add(_sourcesToggle);
        UpdateServerCards();
    }

    private void UpdateServerCards()
    {
        if (_scoutSection != ScoutSection.Servers || _sourcesToggle is null) return;
        bool shortPane = DatabaseHost.ActualHeight < 445;
        var stack = new StackPanel { Spacing = shortPane ? 8 : 12 };
        var online = _serverOnline;
        string pending = Db("Loading");
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        header.Children.Add(DbText(Db("Online"), 15, bold: true));
        var total = DbText(online is null ? Db(_serversChecked ? "OnlineFailed" : "Loading") : DbNumber(online.Total),
            online is null ? 13 : 22, bold: online is not null);
        total.Foreground = DbBrush("GreetingAccentBrush");
        header.Children.Add(total);
        if (online?.FromCache == true) header.Children.Add(DbText(Db("Cached"), 12, muted: true));
        stack.Children.Add(header);

        (string Id, string Key)[] nodes = [("main", "MainName"), ("mirror", "MirrorName"), ("mirror_cc", "CcName")];
        int cols = ScoutCompact ? 1 : 3;
        var cards = DbGrid(Enumerable.Repeat(1d, cols).ToArray());
        cards.ColumnSpacing = 8;
        for (int i = 0; i < nodes.Length; ++i)
        {
            var (id, key) = nodes[i];
            if (i % cols == 0) cards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var panel = new StackPanel { Spacing = shortPane ? 3 : 6 };
            panel.Children.Add(DbText(Db(key), 15, bold: true, wrap: true));
            if (_metrics.TryGetValue(id, out var m))
            {
                void Pair(string name, string value)
                {
                    var line = new Grid { ColumnSpacing = 4 };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    line.ColumnDefinitions.Add(new ColumnDefinition());
                    DbPlace(line, DbText(name, 12, muted: true), 0);
                    var number = DbText(value, 12, wrap: true);
                    number.HorizontalAlignment = HorizontalAlignment.Right;
                    DbPlace(line, number, 1);
                    panel.Children.Add(line);
                }
                void Bar(string name, double? used, double? capacity)
                {
                    double? ratio = capacity > 0 && used <= capacity ? used / capacity : null;
                    Pair(name, ratio?.ToString("P0") ?? "—");
                    var bar = new ProgressBar { Value = ratio * 100 ?? 0, Height = 4, Foreground = DbBrush("GreetingAccentBrush"),
                        Background = DbBrush("DatabaseLineBrush") };
                    panel.Children.Add(bar);
                    if (name != "CPU") panel.Children.Add(DbText(MetricBytes(used) + " / " + MetricBytes(capacity), 12, muted: true, wrap: true));
                }
                Bar("CPU", m.Cpu, 100);
                Bar(Db("ServerMemory"), m.Memory, m.MemoryTotal);
                Bar(Db("Disk"), m.Disk, m.DiskTotal);
                Pair(Db("Read"), MetricBytes(m.Read, true));
                Pair(Db("Write"), MetricBytes(m.Write, true));
                panel.Children.Add(new Border { Height = 1, Background = DbBrush("DatabaseLineBrush") });
                Pair(Db("Download"), MetricBytes(m.Down, true));
                Pair(Db("Upload"), MetricBytes(m.Up, true));
                Pair(Db("Uploaded"), MetricBytes(m.Uploaded));
                panel.Children.Add(DbText(Db("MonitorStale") + "  " + m.Sampled.ToLocalTime().ToString("T"), 11, muted: true, wrap: true));
            }
            else panel.Children.Add(DbText(_serversChecked ? Db("MonitorUnavailable") : pending, 13, muted: true, wrap: true));
            DbPlace(cards, DbCard(panel, 10), i % cols, i / cols);
        }
        stack.Children.Add(cards);
        if (online is not null)
        {
            string Name(ScoutOnlineItem item) => item.Kind switch
            {
                "main" => Db("MainSite"), "mirror" => Db("Mirror"), "mirror_cc" => Db("CcName"),
                _ => "Launcher VI  " + (item.Version == "legacy" ? Db("Legacy") : item.Version)
            };
            var items = online.Items.Take(_sourcesExpanded ? int.MaxValue : ScoutServers.CollapsedCount);
            stack.Children.Add(ScoutBars("OnlineSources", items.Select(x =>
                (Name(x), x.Count, DbNumber(x.Count) + "  ·  " + DbRate(x.Share))), total: online.Total));
        }
        _serverCards.Content = stack;
        _sourcesToggle.Visibility = online?.Items.Count > ScoutServers.CollapsedCount ? Visibility.Visible : Visibility.Collapsed;
        _sourcesToggle.Content = Db(_sourcesExpanded ? "LessSources" : "MoreSources");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_sourcesToggle, (string)_sourcesToggle.Content);
    }
}
