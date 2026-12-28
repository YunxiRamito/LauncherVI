using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Shared;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private enum PreflightDestination { Repository, Mods, Storage, Parameters }
    private (LauncherJob Job, PreflightDestination Target)? _preflightDestination;

    // Game directory, title archives, contract, port EXE, cache writability and required
    // extras already have dedicated checks. Do not rerun the full health scan here.
    private async Task<LaunchPlan?> RunSmartPreflightAsync(LauncherJob job, string repo, InstalledPort installed,
        LaunchPlan plan, LarpSafeMode.Choice mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var contract = VersionFor(repo, installed.Version)?.ShaderCache;
        IEnumerable<string> cacheKeys = contract is null
            ? LauncherRuntime.AdapterFor(repo)?.Launch?.CacheEnvKeys ?? []
            : contract.Supported ? [contract.EnvironmentVariable] : [];
        string cache = LaunchPreflight.CacheDirectory(plan, cacheKeys);
        var build = new ModTargetBuild(repo, installed.Version, "", installed.PortDir);
        bool safe = mode == LarpSafeMode.Choice.Safe || (LauncherPortRegistry.IsLarpFamily(repo)
            || string.Equals(Path.GetFileName(plan.Exe), "larp.exe", StringComparison.OrdinalIgnoreCase))
            && LarpSafeMode.ExplicitlySafe(plan);

        var (blocked, space, fallback, explicitDlss) = await Task.Run(() =>
        {
            bool missing = LaunchPreflight.MissingWorkdir(plan.Workdir);
            var disk = LaunchPreflight.CheckDisk(cache);
            bool locked = false;
            var alternative = missing || safe ? null : LaunchPreflight.WithoutDlss(plan, out locked);
            if ((alternative != null || locked) && LauncherGpuInventory.DlssAdvisoryKey("dlss") == null)
                return (missing, disk, (LaunchPlan?)null, false);
            return (missing, disk, alternative, locked);
        }, token);
        token.ThrowIfCancellationRequested();
        if (!Current()) return null;

        var messages = new List<string>();
        PreflightDestination? destination = null;
        if (blocked)
        {
            destination = PreflightDestination.Repository;
            messages.Add(_text.Get("smartPreflightWorkdir"));
        }
        else
        {
            if (!safe && await ProbeLaunchModsAsync(build, job, token) is { } issue)
            {
                destination = PreflightDestination.Mods;
                messages.Add(issue);
            }
            if (space == LaunchPreflight.Space.Critical)
            {
                destination ??= PreflightDestination.Storage;
                messages.Add(_text.Get("smartPreflightDisk"));
            }
            else if (space == LaunchPreflight.Space.Low)
                job.Log(_text.Get("healthResult_" + LauncherHealthCodes.StorageDiskLow), "warn");
            if (explicitDlss) destination ??= PreflightDestination.Parameters;
            if (fallback != null || explicitDlss) messages.Add(_text.Get("smartPreflightDlss"));
        }

        token.ThrowIfCancellationRequested();
        if (!Current()) return null;
        if (messages.Count == 0) return plan;
        foreach (string message in messages) job.Log(message, blocked ? "error" : "warn");
        if (Root.XamlRoot is not { } root) return null;
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(LauncherDialog.Text(string.Join("\n\n", messages), theme));
        CheckBox? once = null;
        if (destination != null && fallback != null)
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
        dialog.Opened += (_, _) => { if (!Current()) Dismiss(); };
        using var registration = token.Register(() => dispatcher.TryEnqueue(Dismiss));
        var answer = await LauncherDialog.TryShowSerializedAsync(dialog, "launch", Current);
        token.ThrowIfCancellationRequested();
        if (!Current()) return null;
        if (!blocked && answer == ContentDialogResult.Secondary)
        {
            if (once?.IsChecked != true) return plan;
            job.Log(_text.Get("smartPreflightApplied"));
            return fallback;
        }
        if (answer != ContentDialogResult.Primary) return null;
        if (destination is { } target)
        {
            _preflightDestination = (job, target);
            return null;
        }
        job.Log(_text.Get("smartPreflightApplied"));
        return fallback;

        bool Current() => !_closed && !token.IsCancellationRequested && ReferenceEquals(_launchJob, job);
    }

    private async Task<string?> ProbeLaunchModsAsync(
        ModTargetBuild build, LauncherJob job, CancellationToken token)
    {
        // Dependency scans are advisory. A busy ledger, slow disk or future schema must
        // never prevent offline launch. Never re-enable or install files during the probe.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var probeToken = budget.Token;
        budget.CancelAfter(TimeSpan.FromMilliseconds(160));
        try
        {
            string language = _text.Language;
            string format = _text.Get("smartPreflightDependency");
            return await Task.Run(() => LauncherWorkshopStore.LaunchModWarning(build, language, format, probeToken),
                probeToken).WaitAsync(probeToken);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            job.Log("启动前检查：Mod 检查超时，已跳过。", "warn");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            job.Log($"启动前检查：无法确认 Mod 依赖（{e.GetType().Name}）。", "warn");
        }
        return null;
    }

    // Navigate only after the loading overlay closes, and only for the requesting job.
    private void OpenPreflightDestination(LauncherJob job)
    {
        if (_preflightDestination is not { } next || !ReferenceEquals(job, next.Job)) return;
        _preflightDestination = null;
        if (_closed || _launchInFlight) return;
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
