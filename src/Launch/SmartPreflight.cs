using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum PreflightDestination { Repository, Mods, Storage, Parameters }
internal enum PreflightAnswer { Cancel, Primary, Continue, ContinueOnce }
internal sealed record PreflightPrompt(bool Blocked, PreflightDestination? Destination, bool CanFallback,
    IReadOnlyList<string> Messages);

internal static class SmartPreflight
{
    internal static async Task<LaunchPlan?> RunAsync(LaunchPlan plan, string cache, bool safe,
        Func<bool> dlssWarning, Func<CancellationToken, string?> modWarning, Func<bool> current,
        Func<string, string> text, string lowDisk, Action<string, string> log,
        Func<PreflightPrompt, Task<PreflightAnswer>> confirm, Action<PreflightDestination> navigate,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!current()) return null;
        var (blocked, space, fallback, explicitDlss) = await Task.Run(() =>
        {
            bool missing = LaunchPreflight.MissingWorkdir(plan.Workdir);
            var disk = LaunchPreflight.CheckDisk(cache);
            bool locked = false;
            var alternative = missing || safe ? null : LaunchPreflight.WithoutDlss(plan, out locked);
            if ((alternative != null || locked) && !dlssWarning())
                return (missing, disk, (LaunchPlan?)null, false);
            return (missing, disk, alternative, locked);
        }, token).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (!current()) return null;

        var messages = new List<string>();
        PreflightDestination? destination = null;
        if (blocked)
        {
            destination = PreflightDestination.Repository;
            messages.Add(text("smartPreflightWorkdir"));
        }
        else
        {
            if (!safe && await ProbeLaunchModsAsync(modWarning, log, token) is { } issue)
            {
                token.ThrowIfCancellationRequested();
                if (!current()) return null;
                destination = PreflightDestination.Mods;
                messages.Add(issue);
            }
            if (space == LaunchPreflight.Space.Critical)
            {
                destination ??= PreflightDestination.Storage;
                messages.Add(text("smartPreflightDisk"));
            }
            else if (space == LaunchPreflight.Space.Low)
                log(lowDisk, "warn");
            if (explicitDlss) destination ??= PreflightDestination.Parameters;
            if (fallback != null || explicitDlss) messages.Add(text("smartPreflightDlss"));
        }

        token.ThrowIfCancellationRequested();
        if (!current()) return null;
        if (messages.Count == 0) return plan;
        foreach (string message in messages) log(message, blocked ? "error" : "warn");
        var answer = await confirm(new(blocked, destination, fallback is not null, messages));
        token.ThrowIfCancellationRequested();
        if (!current()) return null;
        if (answer == PreflightAnswer.Primary && destination is { } target)
        {
            navigate(target);
            return null;
        }
        if (blocked || answer == PreflightAnswer.Cancel) return null;
        if (answer == PreflightAnswer.Continue) return plan;
        if (fallback is null) return null;
        log(text("smartPreflightApplied"), "info");
        return fallback;
    }

    private static async Task<string?> ProbeLaunchModsAsync(
        Func<CancellationToken, string?> modWarning, Action<string, string> log, CancellationToken token)
    {
        // Dependency scans are advisory. A busy ledger, slow disk or future schema must
        // never prevent offline launch. Never re-enable or install files during the probe.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var probeToken = budget.Token;
        budget.CancelAfter(TimeSpan.FromMilliseconds(160));
        try
        {
            return await Task.Run(() => modWarning(probeToken), probeToken).WaitAsync(probeToken);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            log("启动前检查：Mod 检查超时，已跳过。", "warn");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            log($"启动前检查：无法确认 Mod 依赖（{e.GetType().Name}）。", "warn");
        }
        return null;
    }
}
