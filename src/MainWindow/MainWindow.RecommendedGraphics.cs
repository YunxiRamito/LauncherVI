using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _reviewingRecommendedGraphics;

    private void AddRecommendationActions(StackPanel content, ScoutFpsQuery query, ScoutFpsEstimate estimate)
    {
        var status = DbText("", 13, wrap: true);
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(status, "ScoutGraphicsStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        bool installed = SelectedGraphicsPort(query.Repo) is not null;
        if (!installed)
        {
            content.Children.Add(DbText(Db("ChooseBuildFirst"), 13, muted: true, wrap: true));
            content.Children.Add(RecommendationButton("BrowseRepo", "ScoutEstimateBrowse", () =>
                _ = ShowRecommendedRepositoryAsync(query.Repo)));
            return;
        }
        if (estimate.Recommendation is not { } advice || advice.TargetFps != query.TargetFps) return;
        if (!ScoutRecommendations.SameGpu(query.Gpu, _localGpu))
        {
            content.Children.Add(DbText(Db("LocalGpuRequired"), 13, muted: true, wrap: true));
            return;
        }
        var buttons = DbGrid(1, 1);
        DbPlace(buttons, RecommendationButton("ReviewGraphics", "ScoutGraphicsApply",
            () => _ = ReviewAsync(false)), 0);
        DbPlace(buttons, RecommendationButton("TryGraphics", "ScoutGraphicsTrial",
            () => _ = ReviewAsync(true)), 1);
        content.Children.Add(buttons);
        content.Children.Add(status);

        bool Current() => !_closed && _visiblePage == ShellPage.Launch && _scoutSection == ScoutSection.Estimate &&
            _estimateQuery == query && ReferenceEquals(estimate, _estimateResult) && content.IsLoaded;

        void Report(string key)
        {
            if (!Current()) return;
            status.Text = Db(key);
            status.Visibility = Visibility.Visible;
        }

        async Task ReviewAsync(bool trial)
        {
            if (_reviewingRecommendedGraphics || !Current() || Root.XamlRoot is not { } root) return;
            _reviewingRecommendedGraphics = true;
            status.Visibility = Visibility.Collapsed;
            try
            {
                if (LauncherRuntime.PortOperation.IsBusy || ShaderCacheInUse() || GameSettingsSession.IsRunning)
                {
                    Report("GraphicsBusy");
                    return;
                }
                var preview = PreviewRecommendedGraphics(query.Repo, advice, trial);
                if (preview is null || preview.Changes.Count == 0)
                {
                    Report(trial ? "NoTrialChanges" : "NoGraphicsChanges");
                    return;
                }
                string title = Db(trial ? "TrialTitle" : "SaveTitle");
                string detail = $"{RepositoryColors.Label(preview.Repo)}   {preview.Version}\n\n" +
                    string.Join("\n", preview.Lines) + "\n\n" + Db(trial ? "TrialNotice" : "SaveNotice");
                var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
                    _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
                var dialog = LauncherDialog.Create(root, theme, title, LauncherDialog.Scroll(LauncherDialog.Text(detail, theme)),
                    primaryButtonText: Db(trial ? "TrialStart" : "GraphicsSave"), closeButtonText: _text.Get("cancel"),
                    defaultButton: ContentDialogButton.Close);
                var confirmed = await LauncherDialog.TryShowSerializedAsync(dialog, "graphics", Current);
                if (confirmed != ContentDialogResult.Primary || !Current()) return;

                // Re-read values and pins after the dialog. The picker, INI or MCP can change
                // independently while the confirmation is open. Never apply a stale diff.
                if (ShaderCacheInUse() || GameSettingsSession.IsRunning)
                {
                    Report("GraphicsBusy");
                    return;
                }
                using var lease = trial ? null : LauncherRuntime.PortOperation.TryEnter();
                if ((!trial && lease is null) || (trial && LauncherRuntime.PortOperation.IsBusy))
                {
                    Report("GraphicsBusy");
                    return;
                }
                var current = PreviewRecommendedGraphics(query.Repo, advice, trial);
                if (current is null || current.Repo != preview.Repo || current.Version != preview.Version ||
                    current.Directory != preview.Directory || current.Profile.Id != preview.Profile.Id ||
                    !current.Lines.SequenceEqual(preview.Lines) || !current.Changes.SequenceEqual(preview.Changes))
                {
                    Report("GraphicsChanged");
                    return;
                }
                if (trial)
                {
                    await RunWithTrialSettingsAsync(current.Repo, current.Version, current.Changes);
                    return;
                }
                var plan = new GraphicsTierPlan(0, current.Changes, current.Lines, current.Changes.Count, 0, false);
                var (saved, error) = LauncherGraphicsTier.ApplyPortProfilePlan(current.Profile, current.Repo, plan,
                    LauncherRuntime.Settings, current.Directory);
                if (error is not null || saved != current.Changes.Count) { Report("GraphicsFailed"); return; }
                UpdateLaunchHint();
                Report("GraphicsSaved");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or InvalidOperationException or System.Text.Json.JsonException or
                System.Runtime.InteropServices.COMException)
            {
                Report("GraphicsFailed");
            }
            finally { _reviewingRecommendedGraphics = false; }
        }
    }

    private InstalledPort? SelectedGraphicsPort(string repo)
    {
        var ui = LauncherRuntime.Settings.Ui;
        if (repo == CustomRepositoryId || SelectedRepository is not { Length: > 0 } current ||
            !SameId(current, repo) || !SameId(ui.SelectedRepo, current) ||
            LauncherRuntime.InstalledFor(current) is not { Version.Length: > 0, PortDir.Length: > 0 } installed ||
            !SameId(installed.Repo, current) || !SameId(installed.Version, RepositoryPickerPanel.SelectedVersion) ||
            (ui.SelectedVersion.Length > 0 && !SameId(installed.Version, ui.SelectedVersion))) return null;
        return installed;
    }

    private sealed record GraphicsPreview(string Repo, string Version, string Directory, PortLaunchProfile Profile,
        Dictionary<string, string> Changes, List<string> Lines);

    private GraphicsPreview? PreviewRecommendedGraphics(string repo, ScoutFpsRecommendation advice, bool trial)
    {
        if (SelectedGraphicsPort(repo) is not { } port || !Directory.Exists(port.PortDir)) return null;
        var record = ActiveRepositoryCatalog?.Find(port.Repo);
        var version = record?.Versions.FirstOrDefault(v => SameId(v.Name, port.Version));
        if (version is { Retired: true } or { IsLauncherCompatible: false }) return null;
        var profile = LauncherPortProfiles.ResolveForRepo(port.Repo, version, record, port.PortDir);
        if (profile is null) return null;
        var mapped = PortGraphicsAdvice.Map(profile, advice.AvgFps, advice.TargetFps, advice.Resolution,
            advice.ConsoleProfile, advice.RayTracing, advice.Upscaler);
        if (mapped is null) return null;
        var stored = LauncherRuntime.Settings.PortProfileValuesFor(port.Repo);
        // The ordinary editor tolerates unreadable files. A confirmation must not
        // mistake an access failure for defaults and preview an incorrect change.
        PortIniDocument? ini = null;
        if (profile.Storage.SettingsIni is { } spec)
        {
            string path = LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: port.PortDir);
            try { ini = PortIniDocument.Parse(File.ReadAllText(path), spec.Delimiter is { Length: > 0 } d ? d : " = "); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
        var changes = new Dictionary<string, string>();
        var lines = new List<string>();
        string Display(PortProfileOption option, string raw) => LauncherPortProfiles.IsBooleanKind(option.Kind)
            ? Db(LauncherPortProfiles.IsTruthy(raw) ? "On" : "Off")
            : option.Choices.FirstOrDefault(c => c.Value == raw)?.Label(_text.Language) ??
                (raw.Length == 0 ? Db("Auto") : raw);

        var diff = mapped.Changes(profile, stored, ini,
            (option, value) => !trial || LaunchTrial.CanApply(profile, option, value));
        foreach (var (option, before, proposed) in diff)
        {
            lines.Add($"{option.Label(_text.Language)}    {Display(option, before)} → {Display(option, proposed)}");
            changes.Add(option.Key, proposed);
        }
        return new(port.Repo, port.Version, port.PortDir, profile, changes, lines);
    }
}
