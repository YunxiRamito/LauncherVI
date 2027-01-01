using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Updates;

namespace LauncherVI;

internal static class UpdateCheck
{
    internal readonly record struct State(bool Closing, CancellationToken Network, bool Manual,
        bool AutoProbe, string PreferredSource, Func<string, bool>? Required, UpdateRelease? Release,
        VerifiedUpdatePackage? Package, bool Downloading);

    internal readonly record struct Result(UpdateRelease? Release, UpdateDiscovery.Decision Decision,
        IReadOnlyList<UpdateFeedProbeResult> Probes, Uri? ActiveFeed);

    internal static async Task RunAsync(UpdateDiscovery query, bool interactive, string installed,
        UpdateOperation operation, UpdateUiActivity previous, Func<State> read, Func<UpdateFeedClient> create,
        Action<UpdateUiSnapshot> publish, Action<Result> accept, Action<Exception> failed,
        Action resume, Action<UpdateRelease> loadNotes, CancellationToken lifetime,
        CancellationToken caller, CancellationToken network)
    {
        using var action = CancellationTokenSource.CreateLinkedTokenSource(lifetime, caller, network);
        if (action.IsCancellationRequested || !operation.TryBegin(action, automatic: query.Automatic)) return;

        bool Current(State state) => !state.Closing && !action.IsCancellationRequested && network == state.Network
            && query.StillApplies(state.Manual, state.AutoProbe, state.PreferredSource, state.Required is not null);

        bool CanContinue(UpdateRelease release)
        {
            var state = read();
            return !operation.Busy && ReferenceEquals(release, state.Release) && Current(state)
                && (state.Required is null || state.Required(release.Version));
        }

        var activity = previous;
        UpdateRelease? discovered = null;
        try
        {
            publish(new(UpdateUiActivity.Checking, IsWorking: true, SourceConfigured: true));
            if (!operation.Owns(action) || !Current(read())) return;
            using var feed = create();
            UpdateRelease? release;
            using (var online = new OnlineOperation(OnlineFeature.Updates, action.Token))
            {
                release = await query.CheckAsync(feed, installed, action.Token);
                online.Complete(true);
            }
            var state = read();
            if (!operation.Owns(action) || !Current(state)) return;

            var decision = UpdateDiscovery.Evaluate(release, state.Required, state.Release, state.Package);
            activity = decision.Activity;
            if (!decision.Accept) return;
            accept(new(release, decision, feed.LastProbeResults, feed.LastActiveFeedUri));
            discovered = release;
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or InvalidDataException or CryptographicException or JsonException or ArgumentException or OperationCanceledException)
        {
            var state = read();
            if (!operation.Owns(action) || !Current(state)) return;
            activity = UpdateDiscovery.Failure(interactive, state.Release, state.Package);
            failed(error);
        }
        finally
        {
            // Download uses the same operation slot. Release it before any callbacks can reenter.
            if (operation.End(action))
            {
                var state = read();
                if (!state.Closing && !state.Downloading)
                    publish(new(activity, state.Release?.Version, CanInstall: state.Release is not null,
                        SourceConfigured: UpdateTrustConfiguration.Compiled.IsConfigured));
                if (discovered is not null && CanContinue(discovered))
                {
                    resume();
                    if (CanContinue(discovered)) loadNotes(discovered);
                }
            }
        }
    }
}
