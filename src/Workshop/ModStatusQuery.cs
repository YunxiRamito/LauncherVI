using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

internal sealed class ModStatusQuery(
    Func<IEnumerable<ModTargetBuild>> loadBuilds,
    Func<IEnumerable<WorkshopInstalledRecord>> readInventory,
    Action<Action> schedule, CancellationToken stop, Action changed)
{
    internal async Task<ModBridgeSnapshot> ReadAsync<T>(string id,
        Func<(string Repo, string Version, bool Running, bool Busy, T Target)> selection,
        Func<T, ModTargetBuild, int?> verifiedPid, CancellationToken cancellation)
    {
        stop.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        var before = selection();
        var result = await QueryAsync(token => Read(id, before.Repo, before.Version, before.Running, before.Busy,
            build => verifiedPid(before.Target, build), token), cancellation);
        stop.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        return before.Equals(selection()) ? result :
            new ModBridgeSnapshot { ModId = id, Busy = true, HealthStatus = "conflict" };
    }

    internal async Task<ModBridgeActionResult> RepairAsync(string id,
        Func<(string Repo, string Version, bool Unavailable)> selection,
        Func<Func<ModBridgeSnapshot, CancellationToken, Task<(bool Ok, string Message)>>?> service,
        Func<ModBridgeSnapshot, Task<bool>> confirm, ModBridgeActionResult unavailable,
        ModBridgeActionResult cancelled, ModBridgeActionResult missing, CancellationToken cancellation)
    {
        var expected = await RepairTargetAsync(id, selection, cancellation);
        if (expected is null) return unavailable;
        var handler = service();
        if (!await confirm(expected) || cancellation.IsCancellationRequested || stop.IsCancellationRequested)
            return cancelled;
        if (handler is null) return missing;
        try
        {
            var current = await RepairTargetAsync(id, selection, cancellation);
            if (!SameRepairTarget(expected, current) || handler != service()) return unavailable;
            var (ok, detail) = await handler(expected, cancellation);
            if (!stop.IsCancellationRequested) changed();
            return new(ok, detail ?? string.Empty);
        }
        catch (OperationCanceledException) { return cancelled; }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"IModBridgeService 修复 Mod 失败 ({id})：{error.Message}");
            return new(false, error.Message);
        }
    }

    internal async Task<ModBridgeSnapshot?> RepairTargetAsync(string id,
        Func<(string Repo, string Version, bool Unavailable)> selection, CancellationToken cancellation)
    {
        stop.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        var before = selection();
        if (before.Unavailable) return null;
        var target = await QueryAsync(token => Read(id, before.Repo, before.Version, false, false, _ => null, token),
            cancellation);
        stop.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        return target.CanRepair && before == selection() ? target : null;
    }

    private async Task<ModBridgeSnapshot> QueryAsync(Func<CancellationToken, ModBridgeSnapshot> query, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, cancellation);
        var token = linked.Token;
        var pending = Task.Run(() => query(token), token);
        try { return await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    internal static bool SameRepairTarget(ModBridgeSnapshot expected, ModBridgeSnapshot? current) =>
        current is { CanRepair: true } && expected.CanRepair && current.ModId == expected.ModId &&
        current.InstallId == expected.InstallId && current.SelectedRepository == expected.SelectedRepository &&
        current.SelectedVersion == expected.SelectedVersion && current.InstalledVersion == expected.InstalledVersion &&
        current.BuildId == expected.BuildId &&
        LauncherWorkshopRegistry.SameNormalizedPath(current.InstallPath, expected.InstallPath) &&
        LauncherWorkshopRegistry.SameNormalizedPath(current.SelectedBuildDirectory, expected.SelectedBuildDirectory);

    internal ModBridgeSnapshot Read(string normalizedId, string selectedRepo, string selectedVersion,
        bool running, bool busy, Func<ModTargetBuild, int?> verifiedPid, CancellationToken cancellation = default)
    {
        ModTargetBuild[] builds;
        WorkshopInstalledRecord[] records;
        try
        {
            builds = loadBuilds().Where(b =>
                b.Repo.Equals(selectedRepo, StringComparison.OrdinalIgnoreCase) &&
                (selectedVersion.Length == 0 || b.Version.Equals(selectedVersion, StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToArray();
            // A single-DLL package with its only file missing still needs a repair target.
            records = readInventory().Where(r =>
                r.Kind == "mod" && r.Id.Equals(normalizedId, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"Mod status unavailable ({error.GetType().Name})");
            return new ModBridgeSnapshot { ModId = normalizedId, SelectedRepository = selectedRepo,
                SelectedVersion = selectedVersion, HealthStatus = "conflict", Busy = true };
        }

        cancellation.ThrowIfCancellationRequested();
        var build = builds.Length == 1 ? builds[0] : null;
        WorkshopInstalledRecord[] matches = build is null ? [] :
            records.Where(r => LauncherWorkshopStore.MatchesTargetBuild(r, build)).ToArray();
        var record = matches.Length == 1 ? matches[0] : null;
        bool ambiguous = builds.Length > 1 || matches.Length > 1 || (record is not null &&
            (record.TargetVersion != build!.Version || record.TargetBuildId != build.BuildId));
        string health = ambiguous ? "conflict" : record is null ? "not-installed" :
            !record.Enabled ? "disabled" : LauncherWorkshopStore.GetModHealth(record) switch
            {
                ModHealth.Ready => "ready",
                ModHealth.Missing => "missing",
                _ => "conflict",
            };

        if (health == "ready" && !running && !busy && record is not null &&
            HasDamagedModEntry(record))
            health = "missing";

        return new ModBridgeSnapshot
        {
            ModId = normalizedId,
            SelectedRepository = selectedRepo,
            SelectedVersion = build?.Version ?? selectedVersion,
            BuildId = build?.BuildId ?? string.Empty,
            InstallId = record is null || ambiguous ? string.Empty : LauncherWorkshopStore.ModInstallId(record),
            InstallPath = record?.InstalledPath ?? string.Empty,
            GamePid = build is null || ambiguous || record is null ? null : verifiedPid(build),
            Busy = busy,
            CanRepair = !busy && !running && health is "ready" or "missing" &&
                record?.SourceType == "workshop" && !LauncherWorkshopStore.IsXboxTrigger(normalizedId),
            InstalledInSelectedRepo = matches.Length > 0,
            EnabledInSelectedRepo = record?.Enabled ?? false,
            InstalledAnywhere = records.Length > 0,
            InstalledVersion = record?.Version ?? string.Empty,
            SelectedBuildDirectory = build?.Directory ?? string.Empty,
            IsGameRunning = running,
            ActiveBuildCount = records.Length,
            HealthStatus = health,
            InstalledFilesCount = record?.Files.Count ?? 0,
        };
    }

    // Check single-entry packages off the UI thread. Do not turn a sharing violation,
    // an untracked file, or a user-edited configuration into evidence of corruption.
    private sealed class Check(long modified, long length, string expected)
    {
        internal readonly long Modified = modified;
        internal readonly long Length = length;
        internal readonly string Expected = expected;
        internal bool Damaged;
    }

    private readonly Dictionary<string, Check> _checks = new(StringComparer.OrdinalIgnoreCase);

    private bool HasDamagedModEntry(WorkshopInstalledRecord record)
    {
        if (record.SourceType != "workshop" || record.Files is not [var entry] ||
            !(entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
              entry.EndsWith(".asi", StringComparison.OrdinalIgnoreCase)) ||
            !record.FileHashes.TryGetValue(entry, out var expected) || expected.Length != 64 ||
            !expected.All(Uri.IsHexDigit) ||
            !LauncherPaths.TryResolveFileInside(record.InstalledPath, entry, out var file))
            return false;

        try
        {
            var info = new FileInfo(file);
            var pending = new Check(info.LastWriteTimeUtc.Ticks, info.Length, expected);
            lock (_checks)
            {
                if (_checks.TryGetValue(file, out var cached) && cached.Modified == pending.Modified &&
                    cached.Length == pending.Length && cached.Expected == expected)
                    return cached.Damaged;
                if (_checks.Count >= 128) _checks.Clear();
                _checks[file] = pending;
            }

            string root = record.InstalledPath;
            schedule(() =>
            {
                bool keep = false;
                try
                {
                    if (stop.IsCancellationRequested ||
                        !LauncherPaths.TryResolveFileInside(root, entry, out var path) ||
                        !string.Equals(path, file, StringComparison.OrdinalIgnoreCase)) return;
                    string actual = LauncherWorkshopStore.ComputeFileSha256(path);
                    info.Refresh();
                    if (!info.Exists || info.LastWriteTimeUtc.Ticks != pending.Modified || info.Length != pending.Length)
                        return;
                    lock (_checks)
                    {
                        if (stop.IsCancellationRequested || _checks.GetValueOrDefault(file) != pending) return;
                        pending.Damaged = !actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
                        keep = true;
                    }
                    if (pending.Damaged && !stop.IsCancellationRequested) changed();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                finally
                {
                    if (!keep)
                    {
                        lock (_checks)
                            if (_checks.GetValueOrDefault(file) == pending) _checks.Remove(file);
                    }
                }
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return false;
    }
}
