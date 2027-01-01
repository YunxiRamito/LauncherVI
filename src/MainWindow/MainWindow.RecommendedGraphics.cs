using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly GraphicsReview _graphicsReview = new();

    private void AddRecommendationActions(StackPanel content, ScoutFpsQuery query, ScoutFpsEstimate estimate)
    {
        var status = DbText("", 13, wrap: true);
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(status, "ScoutGraphicsStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        if (SelectedGraphicsPort(query.Repo) is not { } installed)
        {
            content.Children.Add(DbText(Db("ChooseBuildFirst"), 13, muted: true, wrap: true));
            content.Children.Add(RecommendationButton("BrowseRepo", "ScoutEstimateBrowse", () =>
                _ = _modules.Repository.RunAsync("ShowRecommendedRepository", () => ShowRecommendedRepositoryAsync(query.Repo))));
            return;
        }
        var target = new GraphicsTarget(installed.Repo, installed.Version, installed.PortDir);
        GraphicsEligibility Eligibility() => GraphicsTarget.Eligibility(estimate.Recommendation?.TargetFps,
            query.TargetFps, query.Gpu, _localGpu);
        var eligibility = Eligibility();
        if (eligibility == GraphicsEligibility.NoAdvice || estimate.Recommendation is not { } advice) return;
        if (eligibility == GraphicsEligibility.DifferentGpu)
        {
            content.Children.Add(DbText(Db("LocalGpuRequired"), 13, muted: true, wrap: true));
            return;
        }
        var buttons = DbGrid(1, 1);
        DbPlace(buttons, RecommendationButton("ReviewGraphics", "ScoutGraphicsApply",
            () => _ = _modules.GameLaunch.RunAsync("Review", () => ReviewAsync(false))), 0);
        DbPlace(buttons, RecommendationButton("TryGraphics", "ScoutGraphicsTrial",
            () => _ = _modules.GameLaunch.RunAsync("Review", () => ReviewAsync(true))), 1);
        content.Children.Add(buttons);
        content.Children.Add(status);

        bool Current() => !_closed && !_exitRequested && _visiblePage == ShellPage.Launch && _scoutSection == ScoutSection.Estimate &&
            _estimateQuery == query && ReferenceEquals(estimate, _estimateResult) && content.IsLoaded;

        void Report(string key)
        {
            if (!Current()) return;
            status.Text = Db(key);
            status.Visibility = Visibility.Visible;
        }

        async Task ReviewAsync(bool trial)
        {
            if (!Current() || Root.XamlRoot is not { } root) return;
            var owner = _settingsSession.Current;
            var token = _modules.GameLaunch.Token;
            bool Valid() => Current() && owner == _settingsSession.Current && Eligibility() == GraphicsEligibility.Ready
                && SelectedGraphicsPort(query.Repo) is { } port
                && new GraphicsTarget(port.Repo, port.Version, port.PortDir) == target;
            Task<GraphicsPreview?> Preview() => RecommendedGraphics.PreviewAsync(
                () => SelectedGraphicsPort(query.Repo), () => ActiveRepositoryCatalog, owner, advice, trial,
                _text.Language, Db("On"), Db("Off"), Db("Auto"), token);
            async Task<bool> Confirm(GraphicsPreview preview)
            {
                string title = Db(trial ? "TrialTitle" : "SaveTitle");
                string detail = $"{RepositoryColors.Label(preview.Repo)}   {preview.Version}\n\n" +
                    string.Join("\n", preview.Lines) + "\n\n" + Db(trial ? "TrialNotice" : "SaveNotice");
                var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
                    _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
                var dialog = LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(LauncherDialog.Text(detail, theme)),
                    primaryButtonText: Db(trial ? "TrialStart" : "GraphicsSave"), closeButtonText: _text.Get("cancel"),
                    defaultButton: ContentDialogButton.Close);
                var confirmed = await LauncherDialog.TryShowSerializedAsync(dialog, "graphics", Valid);
                return confirmed == ContentDialogResult.Primary;
            }
            try
            {
                status.Visibility = Visibility.Collapsed;
                var result = await _graphicsReview.RunAsync(trial, _portOperation, Valid,
                    () => ShaderCacheInUse() || _settingsSession.Game.IsRunning, Preview, Confirm,
                    preview => RecommendedGraphics.Save(_settingsSession.Profiles, _settingsSession.Read, preview), RunWithTrialSettingsAsync, token);
                if (!Valid() || result is null) return;
                if (result == "GraphicsSaved") UpdateLaunchHint();
                Report(result);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or InvalidOperationException or System.Text.Json.JsonException or
                System.Runtime.InteropServices.COMException)
            {
                Report("GraphicsFailed");
            }
        }
    }

    private InstalledPort? SelectedGraphicsPort(string repo)
    {
        var settings = _settingsSession.Current;
        if (settings.FindInstalled(SelectedRepository) is not { } port) return null;
        var target = new GraphicsTarget(port.Repo, port.Version, port.PortDir);
        return target.Matches(repo, SelectedRepository, RepositoryPickerPanel.SelectedVersion,
            settings.Ui.SelectedRepo, settings.Ui.SelectedVersion) ? port : null;
    }
}
