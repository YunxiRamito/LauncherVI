using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // The exit observer and the consent-gated sampler can complete in either order.
    // Join by launch object, never by repository or PID, both of which may be reused.
    private sealed class ReportCapture
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal bool Exited;
        internal PersonalMetrics? Metrics;
        internal Func<bool>? Consent;
    }

    private readonly ConditionalWeakTable<LaunchSessions.Attempt, ReportCapture> _captures = new();
    private readonly SemaphoreSlim _reportsQueue = new(1, 1);
    private PersonalRunHistory _reports = PersonalRunHistory.Empty;
    private Task? _reportRead;
    private bool _reportsBusy, _reportError;
    private Guid? _viewedReport;
    private ReportBookmark? _bookmarkSelection;
    private ReportBookmark? _compareSelection;

    private static void ObservePersonalReport(Action record)
    {
        // A report is optional. Even the process owner's finally block can call this safely.
        try { record(); }
        catch (Exception error) { LauncherLog.Write("reports", error.GetType().Name); }
    }

    private async Task RecordPersonalMetricsAsync(LaunchSessions.Attempt attempt, BenchmarkTelemetryPayload sample,
        Func<bool> consent)
    {
        if (_closed || !consent()) return;
        var capture = _captures.GetValue(attempt, static _ => new());
        // ETW presentation with frame generation can back-calculate an underlying frame rate.
        // Only show the observed output in that case, never the inferred native value.
        bool native = sample.CaptureStatus == "ok" && !sample.PresentedAvgFps.HasValue;
        static string? Known(string? value) => PersonalRunHistory.ValidLabel(value)
            && value is not ("unknown" or "none") && !value!.Contains('/') ? value : null;
        var metrics = new PersonalMetrics(native ? sample.AvgFps : null, sample.PresentedAvgFps,
            native ? sample.Low1Fps : null, sample.PeakVramGb, sample.PeakRamGb, sample.StutterPct,
            native ? sample.EarlyAvgFps : null, native ? sample.LateAvgFps : null,
            Known(sample.Resolution), Known(sample.Upscaler), Known(sample.FrameGenType), sample.SamplingDurationSec);
        if (capture.Exited)
            await UpdatePersonalReportsAsync(history => consent() ? history.WithMetrics(capture.Id, metrics) : history);
        else
        {
            capture.Metrics = metrics;
            capture.Consent = consent;
        }
    }

    private async Task RecordPersonalRun(LaunchSessions.Attempt attempt, string repo, string? version, int code,
        double? seconds, DateTimeOffset? ended, bool forced, bool beforeWindow, LaunchPlan? plan)
    {
        try
        {
            if (!attempt.HasStartedGame || !PersonalRunHistory.ValidLabel(repo)) return;
            var capture = _captures.GetValue(attempt, static _ => new());
            if (capture.Exited) return;
            capture.Exited = true;
            _viewedReport = null;
            var run = new PersonalRun(capture.Id, repo,
                repo != CustomRepositoryId && PersonalRunHistory.ValidLabel(version) ? version : null,
                ended ?? DateTimeOffset.UtcNow, seconds is >= 0 and <= int.MaxValue ? (int)seconds.Value : null,
                code, forced, beforeWindow, null);
            await UpdatePersonalReportsAsync(history => history.Append(
                capture.Consent?.Invoke() == true ? run with { Metrics = capture.Metrics } : run));
        }
        catch (Exception error) { LauncherLog.Write("reports", error.GetType().Name); }
    }

    private Task EnsurePersonalReportsAsync() => _reportRead ??= UpdatePersonalReportsAsync();

    private async Task UpdatePersonalReportsAsync(Func<PersonalRunHistory, PersonalRunHistory>? edit = null)
    {
        await _reportsQueue.WaitAsync();
        try
        {
            _reportsBusy = true;
            if (!_closed && OnLaunchPage && _scoutSection == ScoutSection.Personal) UpdateDatabaseStatus();
            var path = Path.Combine(LauncherPaths.DataDir, "run-history.json");
            _reports = await Task.Run(() => PersonalRunHistory.ReadOrUpdate(path, edit));
            _reportError = false;
        }
        catch (Exception error)
        {
            _reportError = true;
            LauncherLog.Write("reports", error.GetType().Name);
        }
        finally
        {
            _reportsBusy = false;
            _reportsQueue.Release();
        }
        ObservePersonalReport(() =>
        {
            if (_closed || !OnLaunchPage) return;
            if (_scoutSection == ScoutSection.Personal || _scoutRepo != null ||
                (_scoutSection == ScoutSection.Overview && (edit != null || _reports.Runs.Length > 0)))
                RenderDatabase(animate: edit != null);
        });
    }

    private double? LocalMeasuredFps(string repo, string? build = null) => _reports.LastMeasuredFps(repo, build);

    private string RunLength(int? seconds) => seconds is int length
        ? $"{length / 3600:D2}:{length / 60 % 60:D2}:{length % 60:D2}" : "—";

    private string LastPersonalRunText(string repo)
    {
        var run = _reports.Runs.FirstOrDefault(x => x.SameRepo(repo) && x.Normal);
        return run is null ? "" : string.Format(Db("LastPlayed"), run.Ended.ToLocalTime().ToString("g"), RunLength(run.Seconds));
    }

    private string ReportTitle(string repo, string? build) =>
        (repo == CustomRepositoryId ? _text.Get("customRepository") : RepositoryColors.Label(repo)) +
        (build is null ? "" : "  " + build);

    private string RunStatus(PersonalRun run) => run.Forced ? Db("Forced") : run.Normal ? Db("Normal")
        : Db(run.BeforeWindow ? "BeforeWindow" : "Crashes") + (run.ExitCode == 0 ? "" : $"  0x{run.ExitCode:X8}");

    private void RenderReportBookmarkActions(ScoutRepo repo)
    {
        if (!PersonalRunHistory.ValidLabel(repo.Repo)) return;
        var versions = repo.Builds.Select(x => x.Name).Where(PersonalRunHistory.ValidLabel).Distinct().ToArray();
        var picker = new LauncherComboBox
        {
            ItemsSource = new[] { Db("WholeRepo") }.Concat(versions).ToArray(),
            MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = _bookmarkSelection is { Build: { } build } selected && selected.Repo == repo.Repo
                ? Array.IndexOf(versions, build) + 1 : 0
        };
        AutomationProperties.SetName(picker, Db("BookmarkTarget"));
        AutomationProperties.SetAutomationId(picker, "ReportBookmarkTarget");
        ReportBookmark Target() => new(repo.Repo, picker.SelectedIndex > 0 ? versions[picker.SelectedIndex - 1] : null);
        var button = DbButton(Db("Bookmark"), "ReportBookmark", () =>
        {
            if (_reportsBusy || !picker.IsLoaded) return;
            var item = Target();
            _bookmarkSelection = item;
            bool wanted = !_reports.Bookmarks.Contains(item);
            _ = UpdatePersonalReportsAsync(x => x.SetBookmark(item, wanted));
        });
        void Sync()
        {
            bool saved = _reports.Bookmarks.Contains(Target());
            bool full = !saved && _reports.Bookmarks.Length >= PersonalRunHistory.FavoriteLimit;
            var text = Db(saved ? "Unbookmark" : full ? "BookmarksFull" : "Bookmark");
            button.Content = text;
            button.IsEnabled = !_reportsBusy && !full;
            DbDescribe(button, text);
        }
        picker.SelectionChanged += (_, _) =>
        {
            _bookmarkSelection = Target();
            Sync();
        };
        Sync();
        var bar = new Grid { ColumnSpacing = 8 };
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        DbPlace(bar, picker, 0);
        DbPlace(bar, button, 1);
        DatabaseBody.Children.Add(bar);
        if (versions.Length > 1)
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var comparison = new StackPanel { Spacing = 6 };
            DatabaseBody.Children.Add(comparison);
            void ShowComparison()
            {
                comparison.Children.Clear();
                if (_compareSelection?.Repo != repo.Repo)
                {
                    comparison.Visibility = Visibility.Collapsed;
                    return;
                }
                comparison.Visibility = Visibility.Visible;
                var first = Target().Build ?? versions[0];
                var options = versions.Where(x => x != first).ToArray();
                var other = new LauncherComboBox
                {
                    ItemsSource = options, SelectedIndex = Math.Max(0, Array.IndexOf(options, _compareSelection.Build)),
                    HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0
                };
                AutomationProperties.SetName(other, Db("Build") + " B");
                AutomationProperties.SetAutomationId(other, "ReportCompareBuild");
                var columns = DbGrid(1.2, 1, 1);
                void UpdateComparison()
                {
                    if (other.SelectedIndex < 0) return;
                    string second = options[other.SelectedIndex];
                    _compareSelection = new(repo.Repo, second);
                    var a = repo.Builds.First(x => x.Name == first);
                    var b = repo.Builds.First(x => x.Name == second);
                    columns.Children.Clear();
                    columns.RowDefinitions.Clear();
                    void Line(string key, string left, string right)
                    {
                        int i = columns.RowDefinitions.Count;
                        columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        DbPlace(columns, DbText(Db(key), 13, muted: true, wrap: true), 0, i);
                        DbPlace(columns, DbText(left, bold: i == 0, wrap: true), 1, i);
                        DbPlace(columns, DbText(right, bold: i == 0, wrap: true), 2, i);
                    }
                    Line("Build", first, second);
                    Line("Samples", DbNumber(a.Samples), DbNumber(b.Samples));
                    Line("Fps", DbValue(a.AvgFps), DbValue(b.AvgFps));
                    Line("Low", DbValue(a.Low1Fps), DbValue(b.Low1Fps));
                    if (ShellMotion && columns.IsLoaded) AnimateEntrance(columns, TimeSpan.Zero);
                }
                other.SelectionChanged += (_, _) => UpdateComparison();
                UpdateComparison();
                var header = DbGrid(1, 1);
                DbPlace(header, DbText(Db("Build") + " B", muted: true, wrap: true), 0);
                DbPlace(header, other, 1);
                comparison.Children.Add(header);
                comparison.Children.Add(DbCard(columns));
                LauncherCornerStyle.Sweep(comparison);
                if (ShellMotion && comparison.IsLoaded) AnimateEntrance(comparison, TimeSpan.Zero);
            }
            var compare = DbButton(_text.Get("workshopPresetCompare"), "ReportCompare", () =>
            {
                if (_compareSelection?.Repo == repo.Repo) _compareSelection = null;
                else
                {
                    if (picker.SelectedIndex < 1) picker.SelectedIndex = 1;
                    _compareSelection = new(repo.Repo, null);
                }
                ShowComparison();
            });
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedIndex < 1) _compareSelection = null;
                ShowComparison();
            };
            DbPlace(bar, compare, 2);
            ShowComparison();
        }
        if (_reportError) DatabaseBody.Children.Add(DbText(Db("HistoryError"), 13, wrap: true));
    }

    private void RenderPersonalReports()
    {
        DatabaseBody.Children.Add(DbText(string.Format(Db("HistoryHint"), PersonalRunHistory.Limit), 13, muted: true, wrap: true));
        if (_reportError) DatabaseBody.Children.Add(DbText(Db("HistoryError"), 14, wrap: true));
        var runs = _reports.Runs;
        if (runs.Length > 0)
        {
            var current = runs.FirstOrDefault(x => x.Id == _viewedReport) ?? runs[0];
            var previous = runs.FirstOrDefault(x => x.Ended < current.Ended && x.SameRepo(current.Repo) && x.Normal);
            RenderPersonalReport(current, previous);
        }
        else if (!_reportsBusy && !_reportError)
            DatabaseBody.Children.Add(DbCard(DbText(Db("HistoryEmpty"), 14, wrap: true)));

        if (_reports.Bookmarks.Length > 0)
        {
            var pins = new StackPanel { Spacing = 4 };
            pins.Children.Add(DbText(Db("Bookmarks"), 16, bold: true));
            int index = 0;
            foreach (var item in _reports.Bookmarks)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                string label = ReportTitle(item.Repo, item.Build);
                var open = DbButton(label, "ReportOpen" + index, () =>
                {
                    _bookmarkSelection = item;
                    SelectScoutSection(ScoutSection.Repos, item.Repo);
                });
                open.Content = DbText(label, wrap: true);
                open.HorizontalAlignment = HorizontalAlignment.Stretch;
                open.HorizontalContentAlignment = HorizontalAlignment.Left;
                open.Height = double.NaN;
                DbPlace(row, open, 0);
                var remove = DbButton(Db("Unbookmark"), "ReportRemove" + index++, () =>
                {
                    if (!_reportsBusy) _ = UpdatePersonalReportsAsync(x => x.SetBookmark(item, false));
                });
                AutomationProperties.SetName(remove, Db("Unbookmark") + " " + label);
                DbPlace(row, remove, 1);
                pins.Children.Add(row);
            }
            DatabaseBody.Children.Add(DbCard(pins));
        }
        if (runs.Length == 0) return;
        var history = new StackPanel { Spacing = 4 };
        history.Children.Add(DbText(Db("History"), 16, bold: true));
        int pages = (runs.Length + ScoutPageSize - 1) / ScoutPageSize;
        _scoutPage = Math.Clamp(_scoutPage, 0, pages - 1);
        int i = 0;
        foreach (var run in runs.Skip(_scoutPage * ScoutPageSize).Take(ScoutPageSize))
        {
            string title = ReportTitle(run.Repo, run.Build);
            string details = $"{run.Ended.ToLocalTime():g}    {RunLength(run.Seconds)}    {RunStatus(run)}";
            if (run.Metrics?.Fps is double fps) details += $"    {DbValue(fps)} FPS";
            var open = DbButton(title + " " + details, "ReportView" + i++, () =>
            {
                _viewedReport = run.Id;
                RenderDatabase(true, true);
                DatabaseHeading.StartBringIntoView();
            });
            open.Content = new StackPanel { Children = { DbText(title, bold: true, wrap: true), DbText(details, 12, muted: true, wrap: true) } };
            open.Height = double.NaN;
            open.MinHeight = 48;
            open.HorizontalAlignment = HorizontalAlignment.Stretch;
            open.HorizontalContentAlignment = HorizontalAlignment.Left;
            history.Children.Add(open);
        }
        DatabaseBody.Children.Add(DbCard(history));
        if (pages > 1)
        {
            var pager = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            void Page(int delta) { _scoutPage += delta; RenderDatabase(animate: true, direction: delta); }
            var back = DbButton(Db("Previous"), "ReportPrevious", () => Page(-1));
            var next = DbButton(Db("Next"), "ReportNext", () => Page(1));
            back.IsEnabled = _scoutPage > 0;
            next.IsEnabled = _scoutPage < pages - 1;
            pager.Children.Add(back);
            pager.Children.Add(DbText($"{_scoutPage + 1} / {pages}", 13));
            pager.Children.Add(next);
            DatabaseBody.Children.Add(pager);
        }
        DatabaseBody.Children.Add(DbButton(Db("ClearHistory"), "ReportClear", () => _ = ClearPersonalReportsAsync()));
    }

    private void RenderPersonalReport(PersonalRun run, PersonalRun? previous)
    {
        var report = new StackPanel { Spacing = 8 };
        string title = ReportTitle(run.Repo, run.Build);
        string duration = RunLength(run.Seconds);
        report.Children.Add(DbText(title, 18, bold: true, wrap: true));
        report.Children.Add(DbText($"{run.Ended.ToLocalTime():g}    {duration}    {RunStatus(run)}", 13, muted: true, wrap: true));
        var metrics = new List<(string Key, string Value)>();
        void Metric(string key, double? value, string unit = "")
        {
            if (value.HasValue) metrics.Add((key, DbValue(value) + unit));
        }
        if (run.Metrics is { } m)
        {
            Metric("Fps", m.Fps);
            Metric("Presented", m.Presented);
            Metric("Low", m.Low);
            Metric("Vram", m.Vram, " GB");
            Metric("Memory", m.Memory, " GB");
            Metric("Stutter", m.Stutter, "%");
            Metric("Early", m.Early);
            Metric("Late", m.Late);
            if (m.Resolution is { } res) metrics.Add(("Resolution", res));
            if (m.Upscaler is { } up) metrics.Add(("Upscaler", up));
            if (m.FrameGeneration is { } fg) metrics.Add(("FrameGeneration", fg));
        }
        if (metrics.Count > 0)
        {
            int columns = ScoutCompact ? 2 : 3;
            var grid = DbGrid(Enumerable.Repeat(1d, columns).ToArray());
            for (int k = 0; k < metrics.Count; k++)
            {
                if (k % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var (key, value) = metrics[k];
                var field = new StackPanel { Spacing = 2 };
                field.Children.Add(DbText(Db(key), 12, muted: true, wrap: true));
                field.Children.Add(DbText(value, 16, bold: true, wrap: true));
                DbPlace(grid, field, k % columns, k / columns);
            }
            report.Children.Add(grid);
        }
        if (previous != null)
        {
            string summary = string.Format(Db("CompareLast"), previous.Ended.ToLocalTime().ToString("g"),
                previous.Build ?? Db("Unknown"), RunLength(previous.Seconds));
            if (run.Normal && run.Metrics?.Fps is > 0 && previous.Metrics?.Fps is > 0)
            {
                double delta = (run.Metrics.Fps.Value / previous.Metrics.Fps.Value - 1) * 100;
                summary += $"    {DbValue(previous.Metrics.Fps)} → {DbValue(run.Metrics.Fps)} FPS ({delta:+0.#;-0.#;0}%)";
            }
            report.Children.Add(DbText(summary, 13, wrap: true));
        }
        var feedback = DbText("", 12, muted: true, wrap: true);
        var copy = DbButton(Db("CopyReport"), "ReportCopy", () =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(string.Join(Environment.NewLine, new[] { title, duration + "  " + RunStatus(run) }
                    .Concat(metrics.Select(pair => Db(pair.Key) + "  " + pair.Value))));
                Clipboard.SetContent(data);
                feedback.Text = Db("Copied");
            }
            catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException)
            {
                feedback.Text = Db("CopyFailed");
            }
        });
        var actions = DbGrid(1, 1);
        DbPlace(actions, copy, 0);
        DbPlace(actions, feedback, 1);
        report.Children.Add(actions);
        DatabaseBody.Children.Add(DbCard(report));
    }

    private async Task ClearPersonalReportsAsync()
    {
        if (_reportsBusy || Root.XamlRoot is not { } root) return;
        var ids = _reports.Runs.Select(x => x.Id).ToHashSet();
        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = LauncherDialog.Create(root, theme, Db("ClearHistory"), LauncherDialog.Text(Db("ClearHistoryHint"), theme),
            primaryButtonText: Db("ClearHistory"), closeButtonText: _text.Get("cancel"), defaultButton: ContentDialogButton.Close);
        if (await LauncherDialog.ShowSerializedAsync(dialog) != ContentDialogResult.Primary || _closed) return;
        await UpdatePersonalReportsAsync(history => history with { Runs = history.Runs.Where(x => !ids.Contains(x.Id)).ToArray() });
    }
}
