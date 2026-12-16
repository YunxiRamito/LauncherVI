using System.IO;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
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
        var builds = LauncherInstalledBuilds.Load();
        // A corrupted registry is not evidence that no builds are installed.
        if (File.Exists(LauncherInstalledBuilds.StoreFile))
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(LauncherInstalledBuilds.StoreFile));
            if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() != builds.Count) return null;
        }
        if (settings.Installed.Keys.Concat(builds.Select(b => b.Repo))
            .Any(r => !same.Equals(r, repo) && same.Equals(LauncherPrecompile.PortFolder(r), port))) return null;
        var registered = builds.Where(b => same.Equals(b.Repo, repo)).Select(b => b.Version).Append(active).ToArray();
        string[] protect = [settings.GameDir, LauncherSaves.ResolveSavesDirFor(settings, repo),
            LauncherSaves.BackupDirOf(settings), LauncherPaths.SaveBackupDir, AppContext.BaseDirectory,
            LauncherPrecompile.PrivateCacheDir(repo), LauncherPrecompile.ResolveCacheDir(settings, repo),
            .. settings.Installed.Values.Select(v => v.PortDir), .. builds.Select(v => v.Directory)];
        return new(active, settings.Ui.SelectedVersion, LauncherPrecompile.OldCacheCleanupPlan(settings), port, registered, protect);
    }

    private async Task<(bool, string, string)> ManageAiOldShaderCacheAsync(OldShaderRequest request)
    {
        (bool, string, string) Fail(string error) => (false, JsonSerializer.Serialize(new { ok = false, error }),
            error == "cancelled" ? _text.Get("cancel") : _text.Get("aiOldShaderStopped"));
        (bool, string, string) Preview(object payload) =>
            (true, JsonSerializer.Serialize(payload), _text.Get("aiOldShaderPreview"));
        var pending = _oldShaderApproval;
        _oldShaderApproval = null;
        var ct = request.Cancellation;
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (!string.Equals(repo, request.Repo, StringComparison.OrdinalIgnoreCase) || repo == LauncherLocalRepository.Id)
            return Fail("select_installed_repository");
        if (settings.Precompile.CacheMode != "perPort" || LauncherPrecompile.HasUserCacheDir(settings))
            return Fail("shared_or_custom_cache_protected");
        if (_closed || !request.Allowed()) return Fail("cancelled");
        bool larp = LauncherPipelineWarmup.IsLarpRepo(repo);
        bool Idle() => !_closed && !ShaderCacheInUse() && Volatile.Read(ref _autoPruningShaders) == 0;
        bool SameTarget() => settings == LauncherRuntime.Settings && repo == settings.Ui.SelectedRepo &&
            settings.Precompile.CacheMode == "perPort" && !LauncherPrecompile.HasUserCacheDir(settings);
        if (request.PreviewId is null)
        {
            var plan = await Task.Run(() => ReadOldShaderPlan(settings, repo), ct);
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
            if (!SameTarget() || !request.Allowed()) return Fail("target_changed");
            if (request.Writable && files.Files > 0)
                _oldShaderApproval = new(request.Session, Guid.NewGuid().ToString("N"), repo, version, plan.Active,
                    plan.Selected, DateTimeOffset.UtcNow.AddMinutes(5), files);
            return Preview(new { ok = true, repoId = repo, version, files = files.Files, bytes = files.Bytes,
                previewId = _oldShaderApproval?.Id, status = files.Files == 0 ? "empty" : request.Writable ? "preview" : "read_only" });
        }

        if (!request.Writable || pending is null || pending.Session != request.Session || pending.Id != request.PreviewId ||
            pending.Repo != repo || pending.Version != request.Version || DateTimeOffset.UtcNow >= pending.Expires)
            return Fail("preview_required");
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null || !Idle() || _clearingShaders || McpToolHelpers.DetectRunningGameProcesses(settings).Running)
            return Fail("busy");
        _clearingShaders = true;
        try
        {
            PreferencesPane.SetShaderCleanupBusy(true);
            var snapshot = pending.Snapshot;
            string detail = $"{repo} · {pending.Version}\n{snapshot.Root}\n\n" +
                string.Format(_text.Get("aiOldShaderDetail"), snapshot.Files, LauncherPaths.FormatBytes(snapshot.Bytes));
            var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
            var dialog = LauncherDialog.Create(Root.XamlRoot, theme, _text.Get("aiOldShaderTitle"), LauncherDialog.Text(detail, theme),
                primaryButtonText: _text.Get("precompileClearCache"), closeButtonText: _text.Get("cancel"),
                defaultButton: ContentDialogButton.Close);
            using var cancel = ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
            if (!request.Allowed() || await LauncherDialog.ShowSerializedAsync(dialog, "precompile") != ContentDialogResult.Primary ||
                !request.Allowed()) return Fail("cancelled");

            var current = await Task.Run(() => ReadOldShaderPlan(settings, repo), ct);
            if (current is null || pending.Active != current.Active || pending.Selected != current.Selected ||
                current.Status(pending.Version, out var target) != "available" || target is null ||
                !SameTarget() || !request.Allowed() || DateTimeOffset.UtcNow >= pending.Expires) return Fail("target_changed");
            if (!Idle() || McpToolHelpers.DetectRunningGameProcesses(settings).Running) return Fail("busy");
            bool Continue() => Idle() && SameTarget() && !ct.IsCancellationRequested &&
                pending.Selected == settings.Ui.SelectedVersion && pending.Active == LauncherPrecompile.InstalledVersionOf(settings, repo);
            var result = await Task.Run(() => OldShaderFiles.Clear(target, larp, snapshot, Continue, ct), ct);
            bool ok = result.Status == "completed";
            return (ok, JsonSerializer.Serialize(new { ok, status = result.Status, repoId = repo,
                version = pending.Version, files = result.Files, bytes = result.Bytes }),
                ok ? string.Format(_text.Get("shaderCleanupDone"), result.Files, LauncherPaths.FormatBytes(result.Bytes))
                   : _text.Get("aiOldShaderStopped"));
        }
        finally
        {
            _clearingShaders = false;
            if (!_closed)
            {
                PreferencesPane.SetShaderCleanupBusy(false);
                UpdateLaunchAvailability();
            }
        }
    }
}
