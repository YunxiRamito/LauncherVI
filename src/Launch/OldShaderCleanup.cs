using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Mcp;

namespace LauncherVI;

internal sealed record OldShaderRequest(string Session, string Repo, string? Version, string? PreviewId,
    bool Writable, Func<bool> Allowed, Func<bool> WritePermission, CancellationToken Cancellation);

internal sealed class OldShaderCleanup(TimeProvider? clock = null)
{
    internal bool Active { get; private set; }
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private sealed record OldShaderApproval(string Session, string Id, string Repo, string Version, string Active,
        string Selected, DateTimeOffset Expires, OldShaderSnapshot Snapshot);
    private OldShaderApproval? _oldShaderApproval;

    private sealed record OldShaderPlan(string Active, string Selected, CacheCleanupPlan Plan, string Port,
        string[] Registered, string[] Protected)
    {
        internal string Status(string version, out VersionCacheDir? item) =>
            OldShaderFiles.Eligibility(Plan, Port, version, Active, Selected, Registered, Protected, out item);
    }

    private static OldShaderPlan? ReadOldShaderPlan(LauncherSettings settings, string repo)
    {
        var same = StringComparer.OrdinalIgnoreCase;
        string port = LauncherPrecompile.PortFolder(repo);
        string active = LauncherPrecompile.InstalledVersionOf(settings, repo);
        if (string.IsNullOrWhiteSpace(active) || !same.Equals(settings.Ui.SelectedRepo, repo) ||
            LauncherPrecompile.HasUserCacheDir(settings) || settings.Precompile.CacheMode != "perPort") return null;
        var root = McpLocalPath.Parse(LauncherPaths.DefaultPortsDir);
        if (McpLauncherFilePolicy.Load().Blocks(root) || LauncherPaths.HasReparsePoint(root.Root, root.Value)) return null;
        // Validate the same inventory we use for ownership. A partial or unreadable
        // registry must not be interpreted as an empty list of installations.
        IReadOnlyList<InstalledBuild> builds;
        try { builds = LauncherInstalledBuilds.ReadForRemoval(); }
        catch (IOException) { return null; }
        if (settings.Installed.Keys.Concat(builds.Select(b => b.Repo))
            .Any(r => !same.Equals(r, repo) && same.Equals(LauncherPrecompile.PortFolder(r), port))) return null;
        var registered = builds.Where(b => same.Equals(b.Repo, repo)).Select(b => b.Version).Append(active).ToArray();
        string[] protect = [settings.GameDir, LauncherSaves.ResolveSavesDirFor(settings, repo),
            LauncherSaves.BackupDirOf(settings), LauncherPaths.SaveBackupDir, AppContext.BaseDirectory,
            LauncherPrecompile.PrivateCacheDir(repo), LauncherPrecompile.ResolveCacheDir(settings, repo),
            .. settings.Installed.Values.Select(v => v.PortDir), .. builds.Select(v => v.Directory)];
        return new(active, settings.Ui.SelectedVersion, LauncherPrecompile.OldCacheCleanupPlan(settings), port, registered, protect);
    }

    internal async Task<(bool, string, string)> RunAsync(OldShaderRequest request, WindowSettings settingsSession,
        LauncherPortOperation operationGate, LauncherText text, CancellationToken lifetime, Func<bool> idle,
        Func<bool> clearing, Action<bool> busy, Func<string, string, OldShaderSnapshot, CancellationToken, Task<bool>> confirm)
    {
        (bool, string, string) Fail(string error) => (false, JsonSerializer.Serialize(new { ok = false, error }),
            error == "cancelled" ? text.Get("cancel") : text.Get("aiOldShaderStopped"));
        (bool, string, string) Preview(object payload) =>
            (true, JsonSerializer.Serialize(payload), text.Get("aiOldShaderPreview"));
        var pending = Interlocked.Exchange(ref _oldShaderApproval, null);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, request.Cancellation);
        var ct = linked.Token;
        var settings = settingsSession.Current;
        string repo = settings.Ui.SelectedRepo;
        if (!string.Equals(repo, request.Repo, StringComparison.OrdinalIgnoreCase) || repo == LauncherLocalRepository.Id)
            return Fail("select_installed_repository");
        if (settings.Precompile.CacheMode != "perPort" || LauncherPrecompile.HasUserCacheDir(settings))
            return Fail("shared_or_custom_cache_protected");
        if (ct.IsCancellationRequested || !request.Allowed()) return Fail("cancelled");
        bool larp = LauncherPipelineWarmup.IsLarpRepo(repo);
        string selected = settings.Ui.SelectedVersion;
        string active = LauncherPrecompile.InstalledVersionOf(settings, repo);
        bool Idle() => !ct.IsCancellationRequested && idle();
        bool SameTarget() => settings == settingsSession.Current && repo == settings.Ui.SelectedRepo &&
            selected == settings.Ui.SelectedVersion && active == LauncherPrecompile.InstalledVersionOf(settings, repo) &&
            settings.Precompile.CacheMode == "perPort" && !LauncherPrecompile.HasUserCacheDir(settings);
        if (request.PreviewId is null)
        {
            var plan = await Task.Run(() => ReadOldShaderPlan(settings, repo), ct);
            if (ct.IsCancellationRequested) return Fail("cancelled");
            if (plan is null || !SameTarget() || !request.Allowed()) return Fail("unverified_repository_or_registry");
            if (request.Version is not { } version)
            {
                var versions = plan.Plan.Removable.Select(v => (v.PortName, v.Version))
                    .Concat(plan.Plan.Kept.Select(v => (v.PortName, v.Version)))
                    .Where(v => string.Equals(plan.Port, v.PortName, StringComparison.OrdinalIgnoreCase))
                    .Select(v => v.Version).Where(v => v.Length is > 0 and <= 96 &&
                        v.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+'))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(65).ToArray();
                return Preview(new { ok = true, repoId = repo, current = plan.Active, truncated = versions.Length > 64,
                    versions = versions.Take(64).Select(v => new { version = v, status = plan.Status(v, out _) }) });
            }
            string reason = plan.Status(version, out var item);
            if (item is null) return Fail(reason);
            var files = await Task.Run(() => OldShaderFiles.Preview(item, larp, ct), ct);
            if (ct.IsCancellationRequested) return Fail("cancelled");
            if (!SameTarget() || !request.Allowed()) return Fail("target_changed");
            if (request.Writable && files.Files > 0)
                _oldShaderApproval = new(request.Session, Guid.NewGuid().ToString("N"), repo, version, plan.Active,
                    plan.Selected, _clock.GetUtcNow().AddMinutes(5), files);
            return Preview(new { ok = true, repoId = repo, version, files = files.Files, bytes = files.Bytes,
                previewId = _oldShaderApproval?.Id, status = files.Files == 0 ? "empty" : request.Writable ? "preview" : "read_only" });
        }

        if (!request.Writable || pending is null || pending.Session != request.Session || pending.Id != request.PreviewId ||
            pending.Repo != repo || pending.Version != request.Version || _clock.GetUtcNow() >= pending.Expires)
            return Fail("preview_required");
        if (pending.Selected != selected || pending.Active != active) return Fail("target_changed");
        using var operation = operationGate.TryEnter();
        if (operation is null || !Idle() || clearing() || McpToolHelpers.DetectRunningGameProcesses(settings).Running)
            return Fail("busy");
        Active = true;
        try
        {
            busy(true);
            var snapshot = pending.Snapshot;
            if (!request.Allowed() || !await confirm(repo, pending.Version, snapshot, ct) ||
                ct.IsCancellationRequested || !request.Allowed()) return Fail("cancelled");

            var current = await Task.Run(() => ReadOldShaderPlan(settings, repo), ct);
            if (current is null || pending.Active != current.Active || pending.Selected != current.Selected ||
                current.Status(pending.Version, out var target) != "available" || target is null ||
                !SameTarget() || !request.Allowed() || _clock.GetUtcNow() >= pending.Expires) return Fail("target_changed");
            if (!Idle() || McpToolHelpers.DetectRunningGameProcesses(settings).Running) return Fail("busy");
            // Allowed reads WinUI state. Only the persisted permission can run on the file worker.
            bool Continue() => Idle() && SameTarget() && request.WritePermission() && _clock.GetUtcNow() < pending.Expires;
            var result = await Task.Run(() => OldShaderFiles.Clear(target, larp, snapshot, Continue, ct), ct);
            bool ok = result.Status == "completed";
            return (ok, JsonSerializer.Serialize(new { ok, status = result.Status, repoId = repo,
                version = pending.Version, files = result.Files, bytes = result.Bytes }),
                ok ? string.Format(text.Get("shaderCleanupDone"), result.Files, LauncherPaths.FormatBytes(result.Bytes))
                   : text.Get("aiOldShaderStopped"));
        }
        finally
        {
            Active = false;
            busy(false);
        }
    }
}
