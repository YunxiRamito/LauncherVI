using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record MultiplayerSource(string? Archive);
internal sealed record MultiplayerProbe(LaunchTarget? Target, string? Executable,
    MultiplayerEnvironmentResult Result, Func<bool> Current, string? MissingRepository = null)
{
    internal string? Repository => Target?.Repo ?? MissingRepository;
    internal static readonly MultiplayerProbe Retry = new(null, null,
        new(MultiplayerEnvironmentIssue.Inaccessible), static () => true);
}

// Observe a specific deployment. Direct join never installs a game or selects another version.
internal sealed class MultiplayerSetup(WindowSettings settings, RepositoryAccess repositories,
    LauncherPortOperation ports, LauncherUpdateCoordinator updates, WindowNetwork network,
    Func<LaunchSelection> selection, Func<bool> jobsActive)
{
    internal async Task<MultiplayerProbe> InspectAsync(MultiplayerServer server, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var owner = settings.Current;
        string? Resolve() => server.ResolveRepository(name => owner.FindInstalled(name) is not null,
            server.Listing is null ? selection().Repo : null);
        var repo = Resolve();
        if (repo is null || owner.FindInstalled(repo) is not { } installed)
            return new(null, null, new(MultiplayerEnvironmentIssue.GameMissing),
                () => ReferenceEquals(owner, settings.Current) && Resolve() == repo &&
                    (repo is null || owner.FindInstalled(repo) is null), repo);

        var target = LaunchTarget.From(installed);
        var watch = LaunchTarget.Watch(installed, settings.Read);
        bool Current() => watch() && Resolve() == repo;
        try
        {
            var catalog = repositories.Current;
            var contract = catalog?.Find(repo)?.Versions.FirstOrDefault(item =>
                string.Equals(item.Name, target.Version, StringComparison.OrdinalIgnoreCase));
            var isolated = owner.WithIsolatedParameters(repo);
            var adapter = repositories.AdapterFor(repo);
            var exe = await Task.Run(() => LauncherLaunch.PlanFor(contract, isolated, installed, adapter, catalog,
                false, out _)?.Exe, token);
            token.ThrowIfCancellationRequested();
            if (!Current()) return MultiplayerProbe.Retry;
            var result = string.IsNullOrWhiteSpace(exe) ? new MultiplayerEnvironmentResult(MultiplayerEnvironmentIssue.GameMissing)
                : await Task.Run(() => MultiplayerEnvironment.Inspect(exe, server.RequiresUrsa, token,
                    server.Listing?.AllowedBuilds, server.Listing?.RequiresFairPlay == true), token);
            token.ThrowIfCancellationRequested();
            return new(target, exe, result, Current);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return MultiplayerProbe.Retry;
        }
    }

    internal async Task InstallAsync(MultiplayerProbe probe, MultiplayerServer server, MultiplayerView view,
        Func<bool> authorized, CancellationToken token)
    {
        if (probe.Target is not { } target || Path.GetDirectoryName(probe.Executable) is not { Length: > 0 } directory)
            throw new MultiplayerInstallException(MultiplayerInstallFailure.UnsafePath);
        int? required = server.Listing?.AllowedBuilds switch
        {
            null => null,
            var builds when !builds.Contains(215) => 214,
            var builds when !builds.Contains(214) => 215,
            _ => null
        };
        if (await view.Source(directory, required == 214, token) is not { } source) return;
        token.ThrowIfCancellationRequested();
        bool Current() => probe.Current() && authorized() && !view.Busy() && !jobsActive();
        using var lease = ports.TryEnter();
        if (lease is null || view.Busy() || jobsActive())
            throw new MultiplayerInstallException(MultiplayerInstallFailure.Busy);
        if (!Current()) throw new OperationCanceledException(token);
        using var write = await updates.AcquireRepoWriteLockAsync(target.Repo, token);
        if (!Current()) throw new OperationCanceledException(token);
        var now = await InspectAsync(server, token);
        if (!Current() || !now.Current() || now.Target != target || now.Result != probe.Result ||
            !string.Equals(now.Executable, probe.Executable, StringComparison.OrdinalIgnoreCase))
            throw new OperationCanceledException(token);

        if (source.Archive == null && network.ManualOffline)
            throw new MultiplayerInstallException(MultiplayerInstallFailure.DownloadFailed);
        var route = source.Archive == null ? network.NetworkToken : default;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, route);
        view.Paint("prepare");
        // Hashing and extraction run on a worker. Serialize the final generation check and
        // non-overwriting rename pair with picker changes, after any pending download.
        var scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        Task CommitAsync(Action publish) => Task.Factory.StartNew(() =>
        {
            request.Token.ThrowIfCancellationRequested();
            if (!Current() || !now.Current() || source.Archive == null &&
                (network.ManualOffline || route != network.NetworkToken)) throw new OperationCanceledException(token);
            publish();
        }, request.Token, TaskCreationOptions.None, scheduler);
        await MultiplayerComponentInstaller.InstallAsync(directory, source.Archive, required, request.Token, CommitAsync);
    }
}
