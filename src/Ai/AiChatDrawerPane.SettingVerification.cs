using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Mcp;
using Verification = LauncherVI.Ai.AiSettingVerification;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    private static AiProfileFile ReadOptionFile(PortLaunchProfile profile, bool bindings, string installDir)
    {
        string file = AiProfileFile.Resolve(profile, bindings, LauncherPaths.DataDir, installDir);
        if (McpLauncherFilePolicy.Load().Blocks(McpLocalPath.Parse(file))) throw new InvalidDataException();
        return AiProfileFile.Read(file);
    }

    private static IReadOnlyDictionary<string, string> ReadProfileValues(string repo)
    {
        var disk = ReadManagedJson(LauncherPaths.SettingsFile, true);
        var loaded = LauncherSettingsStore.Load(persistMigration: false);
        // A pending telemetry preference or unrelated migration must not invalidate an INI read.
        if (!JsonNode.DeepEquals(disk["portProfileValues"],
            JsonSerializer.SerializeToNode(loaded.PortProfileValues, WebMaxDepth32Json)))
            throw new InvalidDataException();
        return loaded.PortProfileValuesFor(repo);
    }

    private static string? ReadOption(PortLaunchProfile profile, string installDir, string kind, string key,
        IReadOnlyDictionary<string, string> values, Lazy<PortIniDocument> ini)
    {
        var request = new AiDeepSettings.Request(kind, key, null, false);
        if (kind == "keybind")
        {
            if (profile.KeybindSchema == null || profile.Storage.ControlsIni is not { } spec ||
                spec.EnabledByOption.Length > 0 && (profile.FindOption(spec.EnabledByOption) is not { } gate ||
                !LauncherPortProfiles.IsTruthy(LauncherPortProfiles.ResolveEffectiveValue(profile, gate, values)))) return null;
            var bindings = ReadOptionFile(profile, true, installDir);
            return AiDeepSettings.Binding(request, profile, bindings.Parse(), "en").Current;
        }
        var options = AiDeepSettings.Options(profile, request);
        return AiDeepSettings.Graphics(request, profile, options, values,
            options is [{ Target: "ini" }] ? ini.Value : null, "en").Current;
    }

    private Task<(bool, string, string)> RequestSettingVerificationAsync(string name, JsonObject args, CancellationToken ct)
    {
        var result = new TaskCompletionSource<(bool, string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            string session = _orchestrator.SessionId, scope = _activeConversationScope;
            Guid conversationId = _activeLocalConversationId;
            bool Active()
            {
                if (!LauncherAiSettingsStore.TryLoad(out var persisted)) return false;
                return _turnCts?.Token == ct && !ct.IsCancellationRequested && _orchestrator.SessionId == session &&
                    _turnDrawerGeneration == _animationGeneration && IsLoaded && _isOpen && !_isClosing &&
                    !NeedsAcknowledgement && scope == _activeConversationScope && conversationId == _activeLocalConversationId &&
                    !ConversationScopeChanged(_settings) &&
                    !ConversationScopeChanged(persisted) && _settings.AllowLauncherTools && persisted.AllowLauncherTools &&
                    (persisted.Mode != AiServiceMode.Official || _officialConversationUid is > 0 && LauncherAuth.IsSignedIn);
            }
            void Finish(AiDeepSettings.Result outcome)
            {
                bool ok = outcome.Error == null;
                result.TrySetResult((ok, JsonSerializer.Serialize(new { ok, error = outcome.Error, data = outcome.Data },
                    AiV2Actions.ProjectionJson), T("launchParams", "启动参数")));
            }
            try
            {
                if (name is not ("inspect_effective_settings" or "verify_setting_effect") || !Verification.ValidArgs(args))
                { Finish(new("invalid_arguments")); return; }
                if (!Active()) { Finish(new("cancelled")); return; }
                var current = LauncherRuntime.Settings;
                string repo = current.Ui.SelectedRepo, selected = current.Ui.SelectedVersion;
                if (!LauncherProtocol.IsSafeRepoId(repo) || current.FindInstalled(repo) is not { } installed ||
                    !McpLocalPath.SafeName(installed.Version) || !Directory.Exists(installed.PortDir) ||
                    selected.Length > 0 && !string.Equals(selected, installed.Version, StringComparison.OrdinalIgnoreCase) ||
                    DeepSettingsPane?.AiLaunchParams.AiSelectedProfile() is not { } profile)
                { Finish(new("select_installed_version")); return; }
                string version = installed.Version, installDir = installed.PortDir;
                if (args["repo"] is { } r && !repo.Equals(r.ToString(), StringComparison.OrdinalIgnoreCase) ||
                    args["version"] is { } v && version != v.ToString())
                { Finish(new("target_mismatch")); return; }
                var outcome = await Task.Run(() => InspectSettings(name, args, profile, repo, version, installDir,
                    scope, conversationId, ct), ct);
                var live = LauncherRuntime.Settings;
                Finish(Active() && live.Ui.SelectedRepo == repo && live.Ui.SelectedVersion == selected &&
                    live.FindInstalled(repo) is { } target && target.Version == version && target.PortDir == installDir &&
                    DeepSettingsPane?.AiLaunchParams.AiSelectedProfile()?.Id == profile.Id ? outcome : new("target_changed"));
            }
            catch (OperationCanceledException) { Finish(new("cancelled")); }
            catch (Exception) { Finish(new("cannot_verify_settings")); }
        })) result.TrySetResult((false, """{"ok":false,"error":"gui_unavailable"}""", "GUI unavailable"));
        return result.Task;
    }

    private static AiDeepSettings.Result InspectSettings(string name, JsonObject args, PortLaunchProfile profile,
        string repo, string version, string installDir, string scope, Guid conversationId, CancellationToken ct)
    {
        Guid? selectedRun = null;
        if (args.ContainsKey("runId") || args.ContainsKey("occurredAt"))
        {
            var filter = (JsonObject)args.DeepClone();
            filter["repo"] = repo;
            filter["version"] = version;
            if (!McpRunEvidence.TryResolve(filter, ct, out var run, out var reason)) return new(reason);
            if (!run.SameRepo(repo) || run.Build != version) return new("target_mismatch");
            selectedRun = run.Id;
        }
        var values = ReadProfileValues(repo);
        var ini = new Lazy<PortIniDocument>(() => ReadOptionFile(profile, false, installDir).Parse());
        string? Value(string kind, string key)
        {
            ct.ThrowIfCancellationRequested();
            try { return ReadOption(profile, installDir, kind, key, values, ini); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or McpFileFault)
            { return null; }
        }
        if (name == "inspect_effective_settings")
        {
            var options = new List<object>();
            foreach (string kind in new[] { "graphics", "fps_display" })
                foreach (var o in AiDeepSettings.Options(profile, new(kind, "", null, false)))
                {
                    string? readBack = Value(kind, o.Key);
                    string source = readBack == null ? "unavailable" :
                        GameSettingPins.PinnedValue(profile, o, values) != null ? "pin" :
                        o.Target == "ini" ? ini.Value.Get(o.Section, o.Key) == null ? "default" : "ini" :
                        values.ContainsKey(o.Key) ? "profile" : "default";
                    options.Add(new { key = o.Key, readBack, source });
                }
            return new(Data: new { repo, version, options, scope = "current_profile_only", matchedRunId = selectedRun?.ToString("N"),
                runtimeEffect = "unconfirmed", fixConfirmed = false });
        }
        var receipt = SettingReceipts(scope).Read(conversationId);
        if (receipt == null) return new("no_recent_verified_change");
        if (receipt.Repo != repo || receipt.Version != version || receipt.Profile != profile.Id) return new("target_mismatch");
        string? current = Value(receipt.Kind, receipt.Key);
        PersonalRunHistory history;
        try
        {
            history = McpRunEvidence.ReadHistory(LauncherPaths.DataDir, ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or McpFileFault)
        {
            return new(Data: Verification.Compare(receipt, current, [], selectedRun, DateTimeOffset.UtcNow,
                historyAvailable: false));
        }
        var runs = history.Runs.Select(r => new Verification.Run(r.Id, r.Repo, r.Build, r.Ended, r.Seconds,
            r.ExitCode, r.Forced, r.BeforeWindow, r.Metrics?.Resolution));
        return new(Data: Verification.Compare(receipt, current, runs, selectedRun, DateTimeOffset.UtcNow));
    }

    private static Verification.ReceiptStore SettingReceipts(string scope)
    {
        if (scope.Length == 0 || scope.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new InvalidDataException();
        string path = Path.Combine(LauncherPaths.DataDir, "ai-conversations", scope, "last-setting.bin");
        if (LauncherPaths.HasReparsePoint(Path.GetPathRoot(path)!, path) ||
            File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        return new(path, scope);
    }

    private static bool SaveSettingReceipt(Verification.Receipt receipt)
    {
        try
        {
            SettingReceipts(receipt.Scope).Save(receipt, LauncherPaths.WriteAllTextAtomic);
            return true;
        }
        catch (Exception) { return false; } // Receipt storage is optional and distinct from the verified game edit.
    }

    private static bool CleanSettingReceipts(string scope, Guid? deleted = null)
    {
        try { SettingReceipts(scope).Clean(deleted); return true; }
        catch (Exception) { return false; }
    }
}
