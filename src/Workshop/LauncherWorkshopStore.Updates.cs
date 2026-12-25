using System.Text.RegularExpressions;

namespace LauncherVI;

internal sealed record WorkshopModUpdate(WorkshopItem Item, WorkshopInstalledRecord Installed, ModTargetBuild Build)
{
    // A mod can have several installations. Deduplicate only for the summary, never for selection.
    internal static int ModCount(IEnumerable<WorkshopModUpdate> updates) =>
        updates.DistinctBy(update => update.Item.Id, StringComparer.OrdinalIgnoreCase).Count();

    internal static WorkshopModUpdate[] InScope(IEnumerable<WorkshopModUpdate> updates,
        IReadOnlyList<WorkshopInstalledRecord> installations) =>
        updates.Where(update => installations.Any(update.Matches)).ToArray();

    internal bool Matches(WorkshopInstalledRecord? current) =>
        current is { Kind: "mod", SourceType: "workshop" } &&
        current.Id.Equals(Item.Id, StringComparison.OrdinalIgnoreCase) &&
        current.Version == Installed.Version && current.Sha256 == Installed.Sha256 &&
        current.InstalledAt == Installed.InstalledAt && current.Enabled == Installed.Enabled &&
        current.InstallLayout == Installed.InstallLayout &&
        LauncherWorkshopStore.MatchesTargetBuild(current, Build) &&
        LauncherWorkshopRegistry.SameNormalizedPath(current.InstalledPath, Installed.InstalledPath);
}

internal static partial class LauncherWorkshopStore
{
    // Workshop versions include v6, dotted dates and prereleases. Opaque labels and
    // cosmetic changes are not evidence that a package is newer than the local copy.
    private static readonly Regex ModVersion = new(
        @"^v?([0-9]+(?:\.[0-9]+){0,3})(?:[-.]?(alpha|beta|rc)[.-]?([0-9]*))?(?:\+[a-z0-9.-]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool HasModUpdate(WorkshopInstalledRecord record, string? targetVersion)
    {
        if (record.SourceType != "workshop" || record.Kind != "mod" ||
            string.Equals(record.Version, targetVersion, StringComparison.OrdinalIgnoreCase)) return false;

        static int[]? Parse(string? value)
        {
            if (value is not { Length: > 0 and <= 96 }) return null;
            var match = ModVersion.Match(value.Trim());
            if (!match.Success) return null;
            var parts = match.Groups[1].Value.Split('.');
            int[] numbers = new int[6];
            for (int i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], out numbers[i])) return null;
            numbers[4] = match.Groups[2].Value.ToLowerInvariant() switch
            {
                "alpha" => 0, "beta" => 1, "rc" => 2, _ => 3,
            };
            if (match.Groups[3].Length > 0 && !int.TryParse(match.Groups[3].Value, out numbers[5])) return null;
            return numbers;
        }

        return Parse(record.Version) is { } current && Parse(targetVersion) is { } next &&
            next.AsSpan().SequenceCompareTo(current) > 0;
    }

    internal static IReadOnlyList<WorkshopModUpdate> FindModUpdates(IReadOnlyList<WorkshopItem> catalog,
        IReadOnlyList<WorkshopInstalledRecord> records, IReadOnlyList<ModTargetBuild> builds)
    {
        var result = new List<WorkshopModUpdate>();
        var runtime = catalog.FirstOrDefault(IsViseRuntimePackage);
        foreach (var item in catalog.Where(i => i.Kind == "mod").DistinctBy(i => i.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (!LauncherVersionRequirement.Allows(item.MinLauncherVersion) ||
                !item.TryPackage(out _) ||
                item.PackageSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
                item.SizeBytes > MaxPackageBytes || IsXboxTrigger(item.Id) ||
                (IsViseRuntime(item.Id) && !IsViseRuntimePackage(item)) ||
                (item.Id.Equals("community.leonidasub", StringComparison.OrdinalIgnoreCase) && !IsLeonidaPackage(item)) ||
                IsModVersionSkipped?.Invoke(item.Id, item.Version) == true)
                continue;

            foreach (var record in records)
            {
                if (!record.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) || !HasModUpdate(record, item.Version) ||
                    record.InstallLayout != item.InstallLayout ||
                    (item.TargetRepos.Count > 0 && !item.TargetRepos.Contains(record.TargetRepo, StringComparer.OrdinalIgnoreCase)) ||
                    !IsRecordPresentOnDisk(record)) continue;
                // A shared appdata-mods installation can serve multiple builds. Offer it only once.
                var build = builds.FirstOrDefault(b => MatchesTargetBuild(record, b));
                if (build is null || !SupportsWorkshopBuild(item.Id, build) ||
                    WorkshopModConflict.Find(item, build, records) is not null) continue;
                if (item.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins && VisePrefix(build.Directory) is null &&
                    (runtime is null || !CanAddViseRuntime(build, runtime) || WorkshopModConflict.Find(runtime, build, records) is not null))
                    continue;
                result.Add(new(item, record, build));
            }
        }
        return result;
    }

    internal static bool IsCurrentModUpdate(WorkshopModUpdate update) =>
        LoadDeployedBuilds().Contains(update.Build) &&
        LauncherWorkshopRegistry.Default().Load().Any(r => update.Matches(r) && IsRecordPresentOnDisk(r));

    // Only selected installations are scheduled. A selected dependency runs before its
    // dependents in the same build, while independent items and builds run concurrently.
    internal static async Task<IReadOnlyList<(WorkshopModUpdate Update, bool Ok, string Message)>> RunModUpdatesAsync(
        IReadOnlyList<WorkshopModUpdate> selected, string dependencyFailure,
        Func<WorkshopModUpdate, int, Task<(bool Ok, string Message)>> apply, CancellationToken cancellation)
    {
        var results = new List<(WorkshopModUpdate Update, bool Ok, string Message)>();
        var gate = new object();
        int startedIndex = 0;

        async Task RunBuildGroupAsync(IEnumerable<WorkshopModUpdate> items)
        {
            var remaining = items.DistinctBy(u => u.Item.Id, StringComparer.OrdinalIgnoreCase).ToList();
            var running = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var finishedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            while (!cancellation.IsCancellationRequested)
            {
                List<WorkshopModUpdate> toLaunch = [];
                List<WorkshopModUpdate> blockedByFailure = [];
                bool cycleDetected = false;
                Task waitFor = finishedSignal.Task;

                lock (gate)
                {
                    // Drop items whose dependencies already failed.
                    for (int i = remaining.Count - 1; i >= 0; i--)
                    {
                        var candidate = remaining[i];
                        if (candidate.Item.EffectiveDependencies.Any(failed.Contains))
                        {
                            remaining.RemoveAt(i);
                            blockedByFailure.Add(candidate);
                        }
                    }

                    // Launch any item whose selected dependencies have all completed (preserve input order).
                    for (int i = 0; i < remaining.Count; )
                    {
                        var candidate = remaining[i];
                        bool waiting = candidate.Item.EffectiveDependencies.Any(dep =>
                            remaining.Any(other => other.Item.Id.Equals(dep, StringComparison.OrdinalIgnoreCase)) ||
                            running.ContainsKey(dep));
                        if (!waiting)
                        {
                            remaining.RemoveAt(i);
                            toLaunch.Add(candidate);
                        }
                        else i++;
                    }

                    foreach (var item in blockedByFailure)
                    {
                        failed.Add(item.Item.Id);
                        results.Add((item, false, dependencyFailure));
                    }

                    if (toLaunch.Count == 0 && running.Count == 0)
                    {
                        if (remaining.Count > 0)
                        {
                            cycleDetected = true;
                            foreach (var cycle in remaining)
                                results.Add((cycle, false, dependencyFailure));
                            remaining.Clear();
                        }
                        break;
                    }

                    var launched = new List<(WorkshopModUpdate Next, int Index)>(toLaunch.Count);
                    foreach (var next in toLaunch)
                    {
                        int idx = ++startedIndex;
                        running[next.Item.Id] = Task.CompletedTask;
                        launched.Add((next, idx));
                    }

                    waitFor = finishedSignal.Task;
                    if (cycleDetected) break;
                    toLaunch.Clear();
                    foreach (var (next, idx) in launched)
                        toLaunch.Add(next);
                }

                // Start tasks only after releasing the lock so synchronous completions
                // cannot overwrite finishedSignal before we capture waitFor.
                int offset = startedIndex - toLaunch.Count;
                for (int i = 0; i < toLaunch.Count; i++)
                {
                    var next = toLaunch[i];
                    var task = InvokeOneAsync(next, offset + i + 1);
                    lock (gate)
                    {
                        if (running.ContainsKey(next.Item.Id))
                            running[next.Item.Id] = task;
                    }
                }
                try { await waitFor.ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            Task[] left;
            lock (gate) left = [.. running.Values];
            if (left.Length > 0)
            {
                try { await Task.WhenAll(left).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }

            async Task InvokeOneAsync(WorkshopModUpdate next, int idx)
            {
                (bool Ok, string Message) outcome;
                bool cancelled = false;
                try
                {
                    outcome = await apply(next, idx);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    cancelled = true;
                    outcome = (false, string.Empty);
                }
                catch (Exception error)
                {
                    outcome = (false, error.Message);
                }

                TaskCompletionSource nextSignal;
                lock (gate)
                {
                    running.Remove(next.Item.Id);
                    if (!cancelled)
                    {
                        if (outcome.Ok) completed.Add(next.Item.Id);
                        else failed.Add(next.Item.Id);
                        results.Add((next, outcome.Ok, outcome.Message));
                    }
                    nextSignal = finishedSignal;
                    finishedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                nextSignal.TrySetResult();
            }
        }

        await Task.WhenAll(selected.GroupBy(u => u.Build).Select(RunBuildGroupAsync)).ConfigureAwait(false);
        return results;
    }
}
