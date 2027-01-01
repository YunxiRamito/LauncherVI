using System.Runtime.InteropServices;
using LauncherVI.Engine;
using LauncherVI.Shared;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private (LauncherJob Job, PreflightDestination Target)? _preflightDestination;

    // Game directory, title archives, contract, port EXE, cache writability and required
    // extras already have dedicated checks. Do not rerun the full health scan here.
    private Task<LaunchPlan?> RunSmartPreflightAsync(LauncherJob job, string repo, InstalledPort installed,
        LaunchPlan plan, LarpSafeMode.Choice mode, Func<bool> launchCurrent, CancellationToken token)
    {
        bool Current() => !_closed && !_exitRequested && !token.IsCancellationRequested && launchCurrent();
        var version = VersionFor(repo, installed.Version);
        return LaunchAdvisories.ReviewAsync(job, repo, installed, plan, mode, version,
            version?.ShaderCache is null ? _repositories.AdapterFor(repo)?.Launch?.CacheEnvKeys ?? [] : [],
            Current, _text.Language, key => _text.Get(key), prompt => ConfirmPreflightAsync(prompt, Current, token),
            target => _preflightDestination = (job, target), token);
    }

    private async Task<PreflightAnswer> ConfirmPreflightAsync(PreflightPrompt prompt, Func<bool> current, CancellationToken token)
    {
        var destination = prompt.Destination;
        bool blocked = prompt.Blocked;
        if (Root.XamlRoot is not { } root) return PreflightAnswer.Cancel;
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(LauncherDialog.Text(string.Join("\n\n", prompt.Messages), theme));
        CheckBox? once = null;
        if (destination != null && prompt.CanFallback)
        {
            once = new CheckBox { Content = _text.Get("smartPreflightOnce") };
            content.Children.Add(once);
        }
        var dialog = LauncherDialog.Create(root, theme,
            _text.Get(blocked ? "smartPreflightBlocked" : "smartPreflightWarning"),
            LauncherDialog.Scroll(content),
            primaryButtonText: _text.Get(destination switch
            {
                PreflightDestination.Repository => "smartPreflightRepository",
                PreflightDestination.Mods => "smartPreflightMods",
                PreflightDestination.Storage => "smartPreflightStorage",
                PreflightDestination.Parameters => "launchParams",
                _ => "smartPreflightOnce",
            }),
            secondaryButtonText: blocked ? null : _text.Get("smartPreflightContinue"),
            closeButtonText: _text.Get("cancel"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "SmartLaunchPreflight");
        var dispatcher = DispatcherQueue;
        void Dismiss()
        {
            try { dialog.Hide(); }
            catch (Exception e) when (e is InvalidOperationException or COMException) { }
        }
        dialog.Opened += (_, _) => { if (!current()) Dismiss(); };
        using var registration = token.Register(() => dispatcher.TryEnqueue(Dismiss));
        var answer = await LauncherDialog.TryShowSerializedAsync(dialog, "launch", current);
        return answer switch
        {
            ContentDialogResult.Primary => PreflightAnswer.Primary,
            ContentDialogResult.Secondary when once?.IsChecked == true => PreflightAnswer.ContinueOnce,
            ContentDialogResult.Secondary => PreflightAnswer.Continue,
            _ => PreflightAnswer.Cancel
        };
    }

    // Navigate only after the loading overlay closes, and only for the requesting job.
    private void OpenPreflightDestination(LauncherJob job)
    {
        if (_preflightDestination is not { } next || !ReferenceEquals(job, next.Job)) return;
        _preflightDestination = null;
        if (_closed || _exitRequested || _launchInFlight) return;
        switch (next.Target)
        {
            case PreflightDestination.Repository:
                OpenSettingsCategory(PreferencesPane.SelectRepositoryCategory, initialCategory: "repositorySection");
                break;
            case PreflightDestination.Mods:
                OpenSettingsCategory(PreferencesPane.SelectModsCategory, initialCategory: "modsSection");
                break;
            case PreflightDestination.Parameters:
                OpenSettingsCategory(PreferencesPane.SelectLaunchParamsCategory, initialCategory: "launchParams");
                break;
            case PreflightDestination.Storage:
                OpenSettingsCategory(PreferencesPane.SelectGameDirectoryCategory, initialCategory: "gameDirectory");
                break;
        }
    }
}
