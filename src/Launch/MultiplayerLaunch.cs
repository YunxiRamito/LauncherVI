using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

// Keep an unresolved directory entry while policy, save and plugin prompts are open.
// Only the last handoff can obtain an endpoint. It never enters the launch plan.
internal sealed class MultiplayerLaunch(MultiplayerServer server, LaunchTarget target, string executable,
    int build, Func<bool> current, Func<CancellationToken, Task<MultiplayerServer>> connect, Func<Task> record)
{
    internal string Repo => target.Repo;
    internal bool RequiresTicketTransport => server.Listing is not null || server.IsOfficial;
    internal Task RecordAsync() => record();

    internal bool Matches(string? selectedRepo, string selectedVersion, InstalledPort? installed) =>
        current() && server.Compatible(Repo) && target.Matches(installed) &&
        string.Equals(selectedRepo, Repo, StringComparison.OrdinalIgnoreCase) &&
        (selectedVersion.Length == 0 || LauncherRepositoryInstall.Same(selectedVersion, target.Version)) &&
        (server.Listing is { Joinable: true, Supported: true, SupportsAccess: true } listing ? listing.Accepts(build) :
            server.Listing is null && !server.IsOfficial && MultiplayerServer.IsValidAddress(server.Address));

    internal bool MatchesExecutable(string exe) => Path.IsPathFullyQualified(exe) &&
        string.Equals(exe, executable, StringComparison.OrdinalIgnoreCase);

    internal async Task<MultiplayerServer?> ResolveAsync(string exe, Func<bool> active, CancellationToken token)
    {
        bool Valid() => !token.IsCancellationRequested && active() && current();
        async Task<bool> VerifiedAsync()
        {
            var verified = await Task.Run(() => MultiplayerEnvironment.Inspect(exe, server.RequiresUrsa, token,
                [build], server.Listing?.RequiresFairPlay == true), token);
            return Valid() && verified.IsReady && verified.Build == build;
        }

        if (!Valid() || !MatchesExecutable(exe) || !await VerifiedAsync()) return null;
        try
        {
            var resolved = await connect(token);
            if (!Valid() || resolved.Key != server.Key || resolved.Listing != server.Listing || resolved.IsOfficial != server.IsOfficial ||
                !MultiplayerServer.IsValidAddress(resolved.Address) || !Fresh(resolved)) return null;
            // The file locks from the first inspection do not span the connection request.
            // Recheck both the installed files and the grant after the last asynchronous step.
            return await VerifiedAsync() && Fresh(resolved) ? resolved : null;
        }
        catch (HttpRequestException error)
        {
            token.ThrowIfCancellationRequested();
            // Preserve the status for the localized UI, never an endpoint, response or inner exception.
            throw new HttpRequestException(null, null, error.StatusCode);
        }
        catch (Exception error) when (error is IOException or JsonException or
            InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            // Do not pass HTTP details or response data to diagnostics.
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static bool Fresh(MultiplayerServer connection) =>
        connection.Listing is null ? !connection.IsOfficial && connection.Ticket is null :
            connection.Listing.SupportsAccess && connection.Ticket is { Fresh: true };
}
