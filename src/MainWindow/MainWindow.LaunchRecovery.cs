using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private PortLaunchProfile? RecoveryProfile(InstalledPort installed) =>
        LauncherPortProfiles.ResolveForRepo(installed.Repo, VersionFor(installed.Repo, installed.Version),
            ActiveRepositoryCatalog?.Find(installed.Repo), installed.PortDir);

    private Task RunWithTrialSettingsAsync(string repo, string version, IReadOnlyDictionary<string, string> values)
    {
        var installed = _settingsSession.Current.FindInstalled(repo);
        if (installed is null || RecoveryProfile(installed) is not { } profile)
        {
            SetLaunchHintSticky(_text.Get("recoverySelectionChanged"));
            return Task.CompletedTask;
        }
        return StartTrialAsync(new(repo, version, profile.Id, new Dictionary<string, string>(values))
            { ExpectedDirectory = installed.PortDir });
    }

    private async Task StartTrialAsync(LaunchTrial trial)
    {
        if (_closed || _exitRequested) return;
        await NavigateToAsync(ShellPage.Home);
        if (_closed || _exitRequested || _launchInFlight || _visiblePage != ShellPage.Home || _settingsSession.Game.IsRunning ||
            !string.Equals(SelectedRepository, trial.Repo, StringComparison.OrdinalIgnoreCase) ||
            !trial.Matches(_settingsSession.Current.FindInstalled(trial.Repo)))
        {
            if (!_closed) SetLaunchHintSticky(_text.Get("recoverySelectionChanged"));
            return;
        }
        await RunLaunchFlowAsync(trial: trial);
    }

    private Task ShowLaunchRecoveryAsync() => ReviewRecoveryAsync(SelectedRepository);

    private async Task ReviewRecoveryAsync(string? repo)
    {
        if (_closed || Root.XamlRoot is not { } root) return;
        try
        {
            var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
                _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
            var stack = new StackPanel { Spacing = 10 };
            void Line(string value, double size = 14) => stack.Children.Add(LauncherDialog.Text(value, theme, fontSize: size));
            LaunchTrial? trial = null;
            bool versionChanged = false;
            var owner = _settingsSession.Current;
            var installed = string.IsNullOrEmpty(repo) || repo == CustomRepositoryId ? null : owner.FindInstalled(repo);
            var target = installed is null ? null : new RecoveryTarget(installed.Repo, installed.Version, installed.PortDir);
            bool Current() => !_closed && !_exitRequested && !_launchInFlight && Root.XamlRoot == root &&
                owner == _settingsSession.Current && (target is null || target.Matches(owner.FindInstalled(target.Repo)));
            if (!Current()) return;
            if (installed is null)
                Line(_text.Get("recoveryNoInstall"));
            else if (await _recovery.ReviewAsync(owner, installed, RecoveryProfile, Current,
                _modules.GameLaunch.Token) is not { } review)
                Line(_text.Get("recoveryNoRun"));
            else
            {
                var prior = review.Prior;
                var now = review.Now;
                Line(string.Format(_text.Get("recoverySummary"), repo, prior.Version,
                    prior.Started.ToLocalTime().ToString("g"), prior.Seconds / 60), 16);
                versionChanged = prior.Version != now.Version;
                if (versionChanged) Line(string.Format(_text.Get("recoveryVersion"), prior.Version, now.Version));
                var changes = new List<string>();
                foreach (var change in review.Changes)
                {
                    string label = change.Option?.Label(_text.Language) ?? RecoveryLabel(change.Key);
                    string row = $"{label}    {change.Before ?? "—"} → {change.After ?? "—"}";
                    changes.Add(change.Usable ? row : string.Format(_text.Get("recoveryViewOnly"), row));
                }
                if (prior.Mods is null || now.Mods is null) changes.Add(_text.Get("recoveryNoMods"));
                else
                {
                    string Describe(KnownGoodRun.Mod? item) => item is null ? "—" :
                        $"{item.Version} {_text.Get(item.Enabled ? "modsStateEnabled" : "modsStateDisabled")}";
                    foreach (var (before, after) in prior.ModChanges(now))
                    {
                        var mod = (after ?? before)!;
                        var name = string.IsNullOrWhiteSpace(mod.Name) ? mod.Id : mod.Name;
                        changes.Add($"{name}    {Describe(before)} → {Describe(after)}");
                    }
                }
                Line(changes.Count > 0 ? string.Join('\n', changes) : _text.Get("recoveryNoChanges"));
                trial = review.Trial;
                if (trial is not null)
                    Line(string.Format(_text.Get("recoveryTrialHint"), trial.Values.Count), 13);
            }
            if (!Current()) return;
            var dialog = LauncherDialog.Create(root, theme, _text.Get("recoveryTitle"), stack,
                primaryButtonText: trial is not null ? _text.Get("recoveryTrial") : null,
                secondaryButtonText: versionChanged ? _text.Get("recoveryVersions") : null,
                closeButtonText: _text.Get("close"), defaultButton: ContentDialogButton.Close, useNativeTitle: true);
            AutomationProperties.SetAutomationId(dialog, "LaunchRecovery");
            var result = await LauncherDialog.TryShowSerializedAsync(dialog, "launch",
                Current);
            if (!Current()) return;
            if (result == ContentDialogResult.Primary && trial is not null)
                await StartTrialAsync(trial);
            else if (result == ContentDialogResult.Secondary && versionChanged)
            {
                await NavigateToAsync(ShellPage.Home);
                if (Current() && SelectedRepository == repo) OpenRepositoryPicker();
            }
        }
        catch (OperationCanceledException) when (_modules.GameLaunch.Token.IsCancellationRequested) { }
        catch (Exception e)
        {
            LauncherLog.Write("launch", $"Recovery review unavailable ({e.GetType().Name})");
            if (!_closed) SetLaunchHintSticky(_text.Get("recoveryUnavailable"));
        }
    }

    private string RecoveryLabel(string key) => key switch
    {
        "res" => _text.Get("launchParamsResolution"),
        "dlss" => _text.Get("launchParamsDlss"),
        "fps" => "FPS",
        "framegen" => _text.Get("launchParamsFramegenMultiplier"),
        "fgType" => _text.Get("launchParamsFramegen"),
        "seriesS" => "Series S",
        "texture_quality" => _text.Get("launchParamsTextureQuality"),
        "rayTracing" => _text.Get("launchParamsRayTracing"),
        "vsync" => "VSync",
        _ => key
    };
}
