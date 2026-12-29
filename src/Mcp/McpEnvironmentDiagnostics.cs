using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using static LauncherVI.Mcp.McpEnvironmentProbe;
using static LauncherVI.Mcp.McpWindowsFiles;

namespace LauncherVI.Mcp;

internal static class McpEnvironmentDiagnostics
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static JsonObject Inspect(string name, JsonObject args, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            if (name is not ("inspect_game_directory" or "inspect_mod_environment" or "verify_game_files") ||
                args.Any(p => p.Key is not ("repo" or "version" or "runId" or "occurredAt") ||
                    p.Value is not JsonValue value || !value.TryGetValue<string>(out var text) ||
                    string.IsNullOrWhiteSpace(text) || text.Length > 160 || text.Any(char.IsControl)))
                return Result("invalid_arguments");
            var ct = budget.Token;
            string? repo = (string?)args["repo"], version = (string?)args["version"];
            Window? window = null;
            DateTimeOffset? runEnded = null;
            if (args.ContainsKey("runId") || args.ContainsKey("occurredAt") || repo is null || version is null)
            {
                if (!McpRunEvidence.TryResolve(args, ct, out var run, out string reason) || run is null)
                    return Result("not_checked", reason);
                if ((repo is not null && !Same(repo, run.Repo)) || (version is not null && !Same(version, run.Build)))
                    return Result("not_checked", "target_mismatch");
                repo = run.Repo;
                version = run.Build;
                runEnded = run.Ended;
                if (run.Seconds is > 0 and <= 86400)
                    window = new Window(run.Ended.AddSeconds(-run.Seconds.Value), run.Ended);
            }
            if (Same(repo, LauncherLocalRepository.Id)) return Result("not_applicable", "custom_repository");
            if (McpGameRunDiagnostics.Label(repo, repository: true) is null ||
                McpGameRunDiagnostics.Label(version) is null)
                return Result("not_checked", "target_unknown");
            using var data = Pin(LauncherPaths.DataDir);
            using var ledger = Open(data.Directory, "launcher-builds.json", read: true, missingOk: true);
            if (ledger is null) return Result("not_checked", "no_installation_inventory");
            var builds = JsonSerializer.Deserialize<InstalledBuild[]>(Read(ledger, 8 * 1024 * 1024, ct), Web);
            if (builds is null || builds.Length > 4096 || builds.Any(b => b is null))
                return Result("failed", "invalid_installation_inventory");
            var targets = builds.Where(b => Same(b.Repo, repo) && Same(b.Version, version)).Take(2).ToArray();
            if (targets.Length != 1) return Result("not_checked", targets.Length == 0 ? "no_matching_build" : "ambiguous_build");
            var target = targets[0];
            if (string.IsNullOrWhiteSpace(target.BuildId) || string.IsNullOrWhiteSpace(target.Directory) ||
                string.IsNullOrWhiteSpace(target.FileName) || string.IsNullOrWhiteSpace(target.Sha256))
                return Result("failed", "invalid_installation_inventory");
            if (builds.Any(b => !ReferenceEquals(b, target) && Same(b.Directory, target.Directory)))
                return Result("not_checked", "ambiguous_build");
            // A version can be installed again under the same identity. Only a
            // complete timestamp with an explicit zone can establish the order.
            if (runEnded is { } ended && DateTimeOffset.TryParseExact(target.InstalledAt,
                ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:sszzz",
                 "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var installed) && installed > ended)
                return Result("not_checked", "reinstalled_after_run");
            var contract = LauncherRuntime.RepositoryCatalog?.Find(target.Repo)?.Versions.FirstOrDefault(v => Same(v.Name, version));
            // A fresh stdio host and an offline GUI may have no in-memory catalog.
            // Never fetch a catalog, update the installation ledger or guess a path here.
            bool fromSnapshot = contract is null;
            contract ??= CachedVersion(data.Directory, target, ct);
            var asset = contract?.Builds.FirstOrDefault(b => LauncherRepositoryContractCache.MatchesBuild(target, b))?.Asset;
            if (asset is null || asset.SizeBytes <= 0 || asset.Sha256.Length != 64 ||
                !asset.Sha256.All(char.IsAsciiHexDigit) || !McpLocalPath.SafeName(asset.FileName))
                return Result("not_checked", "no_trusted_manifest");

            // Read only the three path fields. Do not migrate, persist or repair settings.
            using var config = Open(data.Directory, "settings.json", read: true, missingOk: true);
            if (config is null) return Result("not_checked", "settings_missing");
            using var document = JsonDocument.Parse(Read(config, 512 * 1024, ct));
            string Field(string key) => document.RootElement.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
            var settings = new LauncherSettings { GameDir = Field("gameDir"), GameExe = Field("gameExe"), DeployRoot = Field("deployRoot") };
            var expected = settings.RepoDirFor(target.Repo, target.Version, target.BuildId);
            if (string.IsNullOrWhiteSpace(expected) || !Same(expected, target.Directory) ||
                !McpFilePolicy.AtOrBelow(expected, settings.EffectivePortsDir.TrimEnd('\\')))
                return Result("blocked", "unverified_installation_root");
            using var port = Pin(expected);
            using var pending = Open(port.Directory, LauncherInstalledBuilds.PendingInstall, missingOk: true);
            if (pending is not null) return Result("not_checked", "installation_pending");

            // These are observations of the installation as it exists now.
            // For a manual log the latest matching run may be unrelated.
            JsonObject WithTarget(JsonObject result)
            {
                result["repo"] = McpGameRunDiagnostics.Label(repo, repository: true);
                result["version"] = McpGameRunDiagnostics.Label(version);
                result["match"] = args.ContainsKey("runId") ? "run_id" :
                    args.ContainsKey("occurredAt") ? "exit_time" : runEnded.HasValue ? "latest_matching" : "installed_build";
                result["observedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                return result;
            }

            if (name == "verify_game_files")
            {
                var verification = Verify(port.Directory, asset.FileName, asset.SizeBytes, asset.Sha256, ct);
                verification["reference"] = fromSnapshot || contract?.Retired == true ? "installation_snapshot" : "catalog";
                return WithTarget(verification);
            }
            if (name == "inspect_game_directory")
            {
                if (contract is null || !LauncherVersionContract.NeedsGamePath(contract))
                    return Result("not_applicable", "game_directory_not_required");
                if (string.IsNullOrWhiteSpace(settings.GameDir)) return Result("not_checked", "game_directory_unset");
                if (settings.GameExe.Length > 0 && !Same(settings.GameExe, LauncherGameAssets.ScarlettExecutable))
                    return Result("not_applicable", "custom_game_layout");
                return WithTarget(DirectorySummary(settings.GameDir, ct));
            }
            return WithTarget(Mods(port.Directory, expected, Workshop(data.Directory, target, ct), window, ct));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { return Result("not_checked", "time_limit"); }
        catch (McpFileFault e)
        {
            return e.Code switch
            {
                "invalid_path" or "unsafe_path" or "unsupported_filesystem" or "access_denied" => Result("blocked", e.Code),
                "not_found" => Result("not_checked", "directory_missing"),
                _ => Result("failed", "directory_unavailable")
            };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or ArgumentException or InvalidOperationException)
        { return Result("failed", "inventory_unavailable"); }
    }

    private static RepositoryVersion? CachedVersion(Node data, InstalledBuild target, CancellationToken ct)
    {
        using var snapshot = Open(data, "repo-contract-v2-cache.json", read: true, missingOk: true);
        if (snapshot == null) return null;
        using var doc = JsonDocument.Parse(Read(snapshot, 8 * 1024 * 1024, ct));
        if (!doc.RootElement.TryGetProperty("schema", out var schema) || !schema.TryGetInt32(out int format) || format != 1 ||
            !doc.RootElement.TryGetProperty("entries", out var entries) || entries.GetArrayLength() > 4096) return null;
        RepositoryVersion? match = null;
        foreach (var entry in entries.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.TryGetProperty("repo", out var repo) || !Same(repo.GetString(), target.Repo) ||
                !entry.TryGetProperty("version", out var version) || !Same(version.GetString(), target.Version)) continue;
            if (match != null || !entry.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) return null;
            // Reuse the repository parser, then require the same build, filename, size
            // and digest as the independent installation record before using it.
            var versions = RepositoryCatalog.Parse("[" + item.GetRawText() + "]").Find(target.Repo)?.Versions;
            if (versions is not [var one] || !Same(one.Name, target.Version)) return null;
            match = one;
        }
        return match;
    }

    // Missing, malformed and empty ledgers carry different evidence. Only use
    // recorded paths for comparison, never as roots for reading files.
    private static Inventory Workshop(Node data, InstalledBuild target, CancellationToken ct)
    {
        try
        {
            using var file = Open(data, "workshop-installed.json", read: true, missingOk: true);
            if (file is null) return new(Result("not_checked", "ledger_missing"), null);
            using var doc = JsonDocument.Parse(Read(file, 4 * 1024 * 1024, ct));
            var rows = doc.RootElement;
            if (rows.ValueKind == JsonValueKind.Object)
            {
                if (!rows.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out int version) ||
                    version != LauncherWorkshopRegistry.CurrentSchemaVersion || !rows.TryGetProperty("records", out var records))
                    throw new InvalidDataException();
                rows = records;
            }
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 4096) throw new InvalidDataException();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int count = 0, enabled = 0, total = 0;
            foreach (var row in rows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var record = row.Deserialize<WorkshopInstalledRecord>(Web);
                if (record is null || string.IsNullOrWhiteSpace(record.Id)) throw new InvalidDataException();
                if (!Same(record.Kind, "mod") || !Same(record.TargetRepo, target.Repo) ||
                    !Same(record.TargetVersion, target.Version) ||
                    (!string.IsNullOrWhiteSpace(record.TargetBuildId) && !Same(record.TargetBuildId, target.BuildId))) continue;
                count++;
                if (record.Enabled) enabled++;
                if (record.Files is null || string.IsNullOrWhiteSpace(record.InstalledPath)) throw new InvalidDataException();
                foreach (var relative in record.Files)
                {
                    if (++total > 16384 || string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
                        throw new InvalidDataException();
                    var path = McpLocalPath.Parse(Path.Combine(record.InstalledPath, relative.Replace('/', '\\')));
                    if (McpFilePolicy.AtOrBelow(path.Value, target.Directory)) paths.Add(path.Value);
                }
            }
            return new(new JsonObject
            {
                ["state"] = count == 0 ? "not_found" : "inspected",
                ["registered"] = count, ["enabled"] = enabled
            }, paths);
        }
        catch (Exception e) when (e is McpFileFault or IOException or InvalidDataException or
            JsonException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { return new(Result("failed", "ledger_unavailable"), null); }
    }
}
