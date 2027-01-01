using LauncherVI.Engine;

namespace LauncherVI;

internal static class PortUpdateNotice
{
    internal static void Refresh(WindowSettings settings, UpdateCheckResult result, bool pendingOnly,
        Func<string, bool> clear, Action<string, UpdateCheckResult, Action> enqueue, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        const string id = "ports.available";
        var owner = settings.Current;
        var notified = owner.Updates.NotifiedRepoVersions;
        var updates = UpdateSettings.FilterUnnotifiedUpdates(result.Updates, notified);
        if ((pendingOnly || updates.Count == 0) && (!clear(id) || updates.Count == 0)) return;

        // The visible acknowledgement can arrive after another check has replaced the candidates.
        var versions = updates.Select(u => new UpdateCandidate { Repo = u.Repo.Trim(), LatestVersion = u.LatestVersion.Trim() }).ToList();
        var baseline = versions.ToDictionary(u => u.Repo, u => notified.GetValueOrDefault(u.Repo), StringComparer.OrdinalIgnoreCase);
        enqueue(id, new UpdateCheckResult { Updates = updates }, () =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(settings.Current, owner)) return;
            var current = owner.Updates.NotifiedRepoVersions;
            var accepted = new List<UpdateCandidate>();
            settings.TryCommit(draft =>
            {
                var saved = draft.Updates.NotifiedRepoVersions;
                foreach (var update in versions)
                    if (current.GetValueOrDefault(update.Repo) == baseline[update.Repo] &&
                        saved.GetValueOrDefault(update.Repo) == baseline[update.Repo])
                        accepted.Add(update);
                return UpdateSettings.MarkUpdatesNotified(saved, accepted);
            }, (live, _) => UpdateSettings.MarkUpdatesNotified(live.Updates.NotifiedRepoVersions, accepted));
        });
    }
}
