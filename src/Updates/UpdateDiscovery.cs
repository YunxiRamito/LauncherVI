using LauncherVI.Updates;

namespace LauncherVI;

// Capture the actual query, not a reference to the mutable settings object.
internal readonly record struct UpdateDiscovery(bool Automatic, bool AutoProbe, string PreferredSource,
    Func<string, bool>? RequiredRelease)
{
    internal enum Admission { Skip, Offline, NotConfigured, Check }

    internal static Admission Admit(bool interactive, bool verifyRequired, bool busy, bool requiredDialog,
        bool manual, bool offline, bool configured)
    {
        if (busy || (!verifyRequired && (requiredDialog || (!interactive && manual)))) return Admission.Skip;
        if (offline) return interactive ? Admission.Offline : Admission.Skip;
        if (!configured) return interactive ? Admission.NotConfigured : Admission.Skip;
        return Admission.Check;
    }

    internal Task<UpdateRelease?> CheckAsync(UpdateFeedClient feed, string installedVersion, CancellationToken token) =>
        feed.CheckAsync(installedVersion, AutoProbe, PreferredSource, token, RequiredRelease);

    // A filtered query may return null simply because all versions were rejected by an
    // advisory. After withdrawal it cannot establish that the installed version is current.
    internal bool StillApplies(bool manual, bool autoProbe, string preferredSource, bool hasAdvisory) =>
        !(Automatic && manual) && AutoProbe == autoProbe &&
        (AutoProbe || string.Equals(PreferredSource, preferredSource, StringComparison.OrdinalIgnoreCase)) &&
        (RequiredRelease is null || hasAdvisory);

    internal readonly record struct Decision(UpdateUiActivity Activity, bool Accept, bool ClearPackage,
        bool Blocked = false, string? ClearedVersion = null);

    internal static Decision Evaluate(UpdateRelease? release, Func<string, bool>? required,
        UpdateRelease? current, VerifiedUpdatePackage? package)
    {
        // A lagging mirror cannot supersede an advisory issued during this check.
        if (required is not null && (release is null || !required(release.Version)))
            return new(current is null ? UpdateUiActivity.Failed : UpdateUiActivity.Available, false, false);
        if (release is null)
            return new(UpdateUiActivity.UpToDate, true, package is not null);

        bool reuse = package?.Matches(release) == true;
        var rollback = CheckRollback(release.Version);
        return new(reuse ? UpdateUiActivity.ReadyToInstall : UpdateUiActivity.Available,
            true, package is not null && !reuse, rollback.Blocked, rollback.ClearedVersion);
    }

    internal static UpdateUiActivity Failure(bool interactive, UpdateRelease? current, VerifiedUpdatePackage? package) =>
        !interactive && current is not null && package?.Matches(current) == true
            ? UpdateUiActivity.Available : UpdateUiActivity.Failed;

    private static (bool Blocked, string? ClearedVersion) CheckRollback(string version)
    {
        if (UpdateWatchdog.TryGetCurrentInstallDirectory() is not { } directory) return default;
        var state = UpdateWatchdog.TryReadRollbackState(directory);
        bool blocked = UpdateWatchdog.ShouldSuppressAutoUpdate(state, version, out bool clear);
        if (clear && UpdateWatchdog.TryClearRollbackState(directory))
            return (blocked, state?.BlockedVersion);
        return (blocked, null);
    }
}

// A restored package may be installed, but only an online check can satisfy an advisory.
internal sealed class UpdateSelection
{
    private volatile VerifiedUpdatePackage? _package;
    internal VerifiedUpdatePackage? Package => _package;
    internal UpdateRelease? Release { get; private set; }
    internal bool Blocked { get; private set; }
    internal string? ConfirmedVersion { get; private set; }

    internal bool AllowsSilent(UpdateRelease release, bool silent, bool required, string? skipped) =>
        ReferenceEquals(Release, release) &&
        StartupUpdateCheck.Eligible(silent, required, Blocked, skipped, release.Version);

    internal void ResumeSilent(StartupUpdateCheck startup, bool busy, bool playing, bool preparing,
        bool prepared, bool offline, Func<UpdateRelease, bool> allows,
        Action<VerifiedUpdatePackage> prepare, Action<UpdateRelease> download)
    {
        var release = Release;
        var package = Package;
        bool eligible = !busy && !startup.Restoring && release is not null && allows(release);
        if (!ReferenceEquals(release, Release) || !ReferenceEquals(package, Package)) return;
        var next = startup.Resume(playing, busy, eligible, preparing,
            eligible && package?.Matches(release!) == true, prepared, offline);
        if (next == StartupUpdateCheck.Next.Prepare && package is not null) prepare(package);
        else if (next == StartupUpdateCheck.Next.Download && release is not null) download(release);
    }

    private int _revision;

    internal async Task<UpdateRelease?> RestoreAsync(
        Func<CancellationToken, Func<(UpdateRelease?, VerifiedUpdatePackage?)>, Func<bool>, Task<VerifiedUpdatePackage?>> load,
        Func<bool> open, CancellationToken token)
    {
        int revision = _revision;
        bool Current() => !token.IsCancellationRequested && open() && revision == _revision;
        if (!Current()) return null;
        var verified = await load(token, () => (Release, Package), Current);
        if (verified is null || !Current()) return null;
        Restore(verified);
        return verified.Release;
    }

    internal void Clear(Action invalidate, Action<VerifiedUpdatePackage> clear)
    {
        var package = Detach();
        int revision = _revision;
        try { invalidate(); }
        finally
        {
            if (package != null && revision == _revision) clear(package);
        }
    }

    internal void Restore(VerifiedUpdatePackage package)
    {
        _revision++;
        Release = package.Release;
        _package = package;
        Blocked = false;
        WithdrawConfirmation();
    }

    internal void WithdrawConfirmation() => ConfirmedVersion = null;

    internal void Accept(UpdateCheck.Result result, Action clearStaged, UpdateNotesRequest notes)
    {
        if (result.Decision.ClearPackage) clearStaged();
        notes.Stop();
        Bind(result.Release, result.Decision.Blocked);
    }

    internal void Bind(UpdateRelease? release, bool blocked)
    {
        if (_package is { } package && (release == null || !package.Matches(release)))
            throw new InvalidOperationException("Clear the stale update before selecting a different release.");
        _revision++;
        Release = release;
        Blocked = blocked;
        ConfirmedVersion = release?.Version;
    }

    internal bool Accept(UpdateRelease owner, VerifiedUpdatePackage package)
    {
        if (!ReferenceEquals(owner, Release) || !package.Matches(owner)) return false;
        _revision++;
        _package = package;
        return true;
    }

    internal VerifiedUpdatePackage? Detach()
    {
        _revision++;
        var previous = _package;
        _package = null;
        return previous;
    }
}
