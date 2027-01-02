using Cli = LauncherVI.UrsaActivatorCli;
using Issue = LauncherVI.WorkshopActivationClient;

namespace LauncherVI;

internal static class UrsaActivation
{
    internal enum Outcome { Activated, Unsupported, Changed, Failed, WriteFailed, IssueFailed, InvalidFiles, Busy }
    internal readonly record struct Result(Outcome State, Issue.Status? IssueStatus = null);

    // Only closed enums can cross this boundary. Never accept provider text, identifiers or arguments.
    internal enum Origin { Core, Manual, Deployment }
    internal enum Stage { Start, Busy, Cancelled, Status, DeviceCode, Issue, Activate, Restore, Verify, Complete }
    internal sealed class Trace(Origin origin, Action<string> write)
    {
        internal void Report(Stage stage, Cli.State? cli = null, Issue.Status? issue = null, Outcome? outcome = null)
        {
            try
            {
                write($"Ursa activation source={origin} stage={stage}" +
                    (cli.HasValue ? $" cli={cli}" : "") + (issue.HasValue ? $" issue={issue}" : "") +
                    (outcome.HasValue ? $" outcome={outcome}" : ""));
            }
            catch (Exception) { /* A diagnostic sink cannot interrupt an activation. */ }
        }
    }

    internal static bool ShouldActivate(WorkshopItem item, WorkshopInstalledRecord installed,
        WorkshopInstalledRecord? previous, string[]? repaired)
    {
        if (item is not { Id: "community.ursa", Pack: { Layout: "ursa-v1", ActivationProvider: "ursa" } } ||
            installed.PackLayout != "ursa-v1" || !installed.Enabled || !UrsaLicenseSession.IsUrsaInstallation(installed))
            return false;
        var core = installed.PackComponents![0];
        return previous is null || previous.PackComponents is [var old, ..] &&
            (old.Version != core.Version || !string.Equals(old.Sha256, core.Sha256, StringComparison.OrdinalIgnoreCase) ||
             repaired?.Contains(core.Id, StringComparer.OrdinalIgnoreCase) == true);
    }

    // Caller owns the deployment lease and the verified executable's read lock.
    // A status check is local. Only an explicit negative result can lead to issuance.
    internal static async Task<Result> RunVerifiedAsync(WorkshopInstalledRecord record, UrsaLicenseSession licenses,
        Func<bool> current, Func<bool> signedIn, Func<string, CancellationToken, Task<Issue.Result>> issue,
        CancellationToken cancellation, Cli.ProcessRunner? runner = null, Trace? trace = null)
    {
        bool Current()
        {
            cancellation.ThrowIfCancellationRequested();
            return !licenses.Lifetime.IsCancellationRequested && current();
        }

        if (!Current() || licenses.BeginCheck(record) is not { } probe) return new(Outcome.Changed);
        if (!Cli.SupportsSilent(probe.Target.Activator)) return new(Outcome.Unsupported);
        var directory = probe.Target.Directory;
        var executable = Path.Combine(directory, UrsaLicenseSession.UrsaActivatorName);

        // A cache-only result cannot prove that this installation is usable.
        // Verify the current file after any write, without another sync.
        async Task<Result> VerifyAsync(UrsaLicenseSession.Probe pending, bool syncCache = false)
        {
            if (!Current() || licenses.BeginVerification(record, pending) is not { } check)
                return new(Outcome.Changed);
            if (syncCache)
            {
                var sync = await Cli.CheckStatusAsync(executable, directory, cancellation, runner);
                trace?.Report(Stage.Restore, sync.Status);
                if (!Current() || licenses.BeginVerification(record, check) is not { } restored)
                    return new(Outcome.Changed);
                if (sync.Status is not (Cli.State.Activated or Cli.State.CacheOnly)) return new(Outcome.WriteFailed);
                check = restored;
            }
            var confirmed = await Cli.CheckStatusAsync(executable, directory, cancellation, runner, syncCache: false);
            trace?.Report(Stage.Verify, confirmed.Status);
            if (!Current()) return new(Outcome.Changed);
            if (check.Length <= 0 || confirmed.Status is Cli.State.WriteFailed or Cli.State.CacheOnly)
                return new(Outcome.WriteFailed);
            if (confirmed.Status != Cli.State.Activated) return new(syncCache ? Outcome.WriteFailed : Outcome.Failed);
            return new(licenses.TryComplete(record, check, confirmed.Status) ? Outcome.Activated : Outcome.Changed);
        }

        var status = await Cli.CheckStatusAsync(executable, directory, cancellation, runner);
        trace?.Report(Stage.Status, status.Status);
        if (!Current()) return new(Outcome.Changed);
        if (status.Status is Cli.State.Activated or Cli.State.CacheOnly)
        {
            if (licenses.BeginVerification(record, probe) is not { } live) return new(Outcome.Changed);
            if (live != probe || status.Status == Cli.State.CacheOnly) return await VerifyAsync(live);
            if (live.Length <= 0) return new(Outcome.WriteFailed);
            return new(licenses.TryComplete(record, live, status.Status) ? Outcome.Activated : Outcome.Changed);
        }
        if (status.Status == Cli.State.Unsupported) return new(Outcome.Unsupported);
        if (status.Status == Cli.State.WriteFailed) return new(Outcome.WriteFailed);
        if (status.Status != Cli.State.NotActivated) return new(Outcome.Failed);
        if (!licenses.TryComplete(record, probe, status.Status)) return new(Outcome.Changed);
        if (!signedIn()) return new(Outcome.IssueFailed, Issue.Status.SignIn);

        var rescue = await Cli.PrintRescueCodeAsync(executable, directory, cancellation, runner);
        trace?.Report(Stage.DeviceCode, rescue.Status);
        if (!Current() || !licenses.CanActivate(record, probe)) return new(Outcome.Changed);
        if (rescue.RescueCode is not { } code || !Issue.ValidCode(code)) return new(Outcome.Failed);
        if (!signedIn()) return new(Outcome.IssueFailed, Issue.Status.SignIn);

        var issued = await issue(code, cancellation);
        trace?.Report(Stage.Issue, issue: issued.State);
        if (!Current()) return new(Outcome.Changed);
        if (!signedIn()) return new(Outcome.IssueFailed, Issue.Status.SignIn);
        if (issued.State is not (Issue.Status.Issued or Issue.Status.Recovered) || issued.ActivationToken is not { } token)
            return new(Outcome.IssueFailed, issued.State);
        if (licenses.BeginActivation(record, probe) is not { } activating) return new(Outcome.Changed);

        var activation = await Cli.ActivateAsync(executable, directory, token, cancellation, runner);
        trace?.Report(Stage.Activate, activation.Status);
        if (!Current()) return new(Outcome.Changed);
        if (activation.Status == Cli.State.Activated) return await VerifyAsync(activating);
        if (activation.CacheSaved) return await VerifyAsync(activating, syncCache: true);
        return new(activation.Status == Cli.State.WriteFailed ? Outcome.WriteFailed : Outcome.Failed);
    }
}
