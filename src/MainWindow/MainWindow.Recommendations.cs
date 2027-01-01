using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void RenderLocalRecommendations(ScoutSnapshot? data)
    {
        var card = new StackPanel { Spacing = 6 };
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        DbPlace(header, DbText(Db("ForThisPc"), 16, bold: true, wrap: true), 0);
        if (data != null)
            DbPlace(header, DbButton(Db("PredictGraphics"), "ScoutMyGraphics", () =>
                OpenGraphicsEstimate(SelectedRepository ?? "")), 1);
        card.Children.Add(header);
        if (_localGpu.Length > 0) card.Children.Add(DbText(_localGpu, 13, muted: true, wrap: true));

        var available = ActiveRepositoryCatalog;
        var published = data?.Repos ?? [];
        var localOnly = _reports.Runs.Select(run => run.Repo).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(repo => repo != CustomRepositoryId &&
                !published.Any(item => item.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)))
            .Select(repo => (Repo: repo, Installed: _settingsSession.Current.FindInstalled(repo)))
            .Where(x => x.Installed is { Version.Length: > 0 })
            .Select(x => new ScoutRecommendations.Evidence(x.Repo, LocalMeasuredFps(x.Repo, x.Installed!.Version),
                0, null, null, null, 0, null));
        var choices = ScoutRecommendations.Rank(published
            .Where(r => r.Repo != CustomRepositoryId &&
                (available is null || available.Find(r.Repo)?.LatestCompatible != null ||
                 _settingsSession.Current.FindInstalled(r.Repo) != null))
            .Select(r =>
            {
                var gpu = r.Gpus.FirstOrDefault(m => ScoutRecommendations.SameGpu(m.Name, _localGpu));
                var installed = _settingsSession.Current.FindInstalled(r.Repo);
                double? local = installed is { Version.Length: > 0 } ? LocalMeasuredFps(r.Repo, installed.Version) : null;
                return new ScoutRecommendations.Evidence(r.Repo, local, gpu?.Samples ?? 0, gpu?.AvgFps,
                    gpu?.RefFps, gpu?.Low1Fps, r.Outcomes, r.CrashRate);
            }).Concat(localOnly));

        int index = 0;
        foreach (var row in choices)
        {
            var local = ScoutRecommendations.Valid(row.Local);
            string name = RepositoryColors.Label(row.Repo);
            string fps = $"{DbValue(local ? row.Local : row.Median)} FPS";
            string detail = local ? Db("LocalMeasurement") : string.Format(Db("SameGpuSamples"), DbNumber(row.Samples));
            if (!local && row.Samples < 10) detail += "   " + Db("ConfidenceLow");
            if (!local && ScoutRecommendations.Valid(row.Low)) detail += $"   {Db("Low")} {DbValue(row.Low)}";
            if (row.Outcomes >= 20 && row.CrashRate is >= 0 and <= 1)
                detail += $"   {Db("AllBuildCrashes")} {DbRate(row.CrashRate)}";

            var label = DbText(name, 14, bold: true, wrap: true);
            var number = DbText(fps, 15, bold: true);
            number.Foreground = DbBrush("GreetingAccentBrush");
            var content = new Grid { ColumnSpacing = 12, RowSpacing = 2 };
            content.ColumnDefinitions.Add(new ColumnDefinition());
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            DbPlace(content, label, 0);
            DbPlace(content, number, 1);
            var note = DbText(detail, 12, muted: true, wrap: true);
            Grid.SetColumnSpan(note, 2);
            DbPlace(content, note, 0, 1);

            bool publishedRepo = published.Any(item => item.Repo.Equals(row.Repo, StringComparison.OrdinalIgnoreCase));
            var action = DbButton($"{name} {fps} {detail}", $"ScoutRecommendedRepo{index++}",
                () => SelectScoutSection(publishedRepo ? ScoutSection.Repos : ScoutSection.Personal,
                    publishedRepo ? row.Repo : null));
            action.Height = double.NaN;
            action.HorizontalAlignment = action.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            action.Padding = new Thickness(8, 6, 8, 6);
            action.Content = content;
            ToolTipService.SetToolTip(action, Db(publishedRepo ? "OpenRepoStats" : ScoutTabKeys[(int)ScoutSection.Personal]));
            card.Children.Add(action);
        }
        card.Children.Add(DbText(Db(choices.Length > 0 ? "RecommendationBasis" : "InsufficientMatches"),
            12, muted: true, wrap: true));
        DatabaseBody.Children.Add(DbCard(card));
    }

    private void OpenGraphicsEstimate(string repo)
    {
        if (_closed || !OnLaunchPage || MainInteractionBlocked) return;
        ClearScoutEstimate();
        _estimateQuery = new ScoutFpsQuery(repo, _localGpu, TargetFps: _estimateQuery?.TargetFps ?? 30);
        SelectScoutSection(ScoutSection.Estimate);
    }

    private async Task ShowRecommendedRepositoryAsync(string repo)
    {
        if (_closed || MainInteractionBlocked || !OnLaunchPage) return;
        await OpenRepositoryPickerForAsync(repo);
    }

    private void RenderRecommendationLinks(string repo)
    {
        var links = DbGrid(1, 1);
        DbPlace(links, RecommendationButton("BrowseRepo", "ScoutBrowseRepo", () =>
            _ = _modules.Repository.RunAsync("ShowRecommendedRepository", () => ShowRecommendedRepositoryAsync(repo))), 0);
        DbPlace(links, RecommendationButton("PredictGraphics", "ScoutRepoGraphics", () =>
            OpenGraphicsEstimate(repo)), 1);
        DatabaseBody.Children.Add(links);
    }

    private Button RecommendationButton(string key, string id, Action handler)
    {
        var button = DbButton(Db(key), id, handler);
        button.Template = (ControlTemplate)Root.Resources["SolidSurfaceButtonTemplate"];
        button.Background = DbBrush("ControlRestBrush");
        button.BorderBrush = DbBrush("ControlStrokeBrush");
        button.BorderThickness = new Thickness(1);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.Height = double.NaN;
        button.MinHeight = 34;
        button.Content = DbText(Db(key), 14, wrap: true);
        return button;
    }
}
