using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Mcp;

/// <summary>
/// Read-only evidence for a managed Workshop extension. It deliberately returns
/// facts about the selected installation without exposing its path or file names.
/// A registered record is never treated as proof that the game loaded it.
/// </summary>
internal static class McpWorkshopDiagnostics
{
    private static readonly string[] ViseLogNames = ["vise.log", "logs/vise.log", "vise_core.log"];

    internal static McpToolResult Inspect(JsonObject args, CancellationToken cancellation)
    {
        if (!Validate(args, out string? id, out string? repo, out string? version))
            return McpToolResult.Fail("invalid_arguments", "modId, targetRepo and targetVersion must be short text values.");

        cancellation.ThrowIfCancellationRequested();
        List<WorkshopInstalledRecord> records;
        try { records = LauncherWorkshopRegistry.Default().Load(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return McpToolResult.Fail("workshop_registry_unavailable", "The Workshop installation records could not be read.");
        }

        IEnumerable<WorkshopInstalledRecord> query = records;
        if (!string.IsNullOrWhiteSpace(id))
            query = query.Where(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(repo))
            query = query.Where(r => string.Equals(r.TargetRepo, repo, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(version))
            query = query.Where(r => string.Equals(r.TargetVersion, version, StringComparison.OrdinalIgnoreCase));

        var builds = LauncherInstalledBuilds.Load();
        var rows = new JsonArray();
        foreach (var record in query.Take(64))
        {
            cancellation.ThrowIfCancellationRequested();
            rows.Add(InspectRecord(record, records, builds));
        }

        return McpToolResult.Ok(new JsonObject
        {
            ["ok"] = true,
            ["status"] = rows.Count == 0 ? "not_found" : "inspected",
            ["items"] = rows,
            ["loadedEvidenceMeans"] = "A log marker from the matching build is evidence of a load attempt, not proof that the in-game feature worked."
        });
    }

    private static bool Validate(JsonObject args, out string? id, out string? repo, out string? version)
    {
        bool idOk = TryText(args, "modId", out id);
        bool repoOk = TryText(args, "targetRepo", out repo);
        bool versionOk = TryText(args, "targetVersion", out version);
        return idOk && repoOk && versionOk && args.Select(p => p.Key).All(k => k is "modId" or "targetRepo" or "targetVersion");
    }

    private static bool TryText(JsonObject args, string name, out string? result)
    {
        result = null;
        if (!args.ContainsKey(name)) return true;
        if (args[name] is not JsonValue value || !value.TryGetValue<string>(out var text) ||
            text is null || text.Length > 160 || text.Any(char.IsControl)) return false;
        result = text.Trim();
        return result.Length > 0;
    }

    private static JsonObject InspectRecord(WorkshopInstalledRecord record,
        IReadOnlyList<WorkshopInstalledRecord> all, IReadOnlyList<InstalledBuild> builds)
    {
        bool directoryPresent = false;
        int expected = record.Files?.Count ?? 0;
        int present = 0;
        try { directoryPresent = Path.IsPathFullyQualified(record.InstalledPath) && Directory.Exists(record.InstalledPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }

        if (directoryPresent)
        {
            foreach (string raw in (record.Files ?? []).Take(2048))
            {
                if (!LauncherPaths.TryResolveFileInside(record.InstalledPath, raw, out var full)) continue;
                try { if (File.Exists(full) || File.Exists(full + ".disabled")) present++; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }

        ModHealth health = string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase)
            ? SafeHealth(record)
            : directoryPresent && present == expected ? ModHealth.Ready : ModHealth.Missing;
        var target = builds.FirstOrDefault(b =>
            string.Equals(b.Repo, record.TargetRepo, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.Version, record.TargetVersion, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(record.TargetBuildId) || string.Equals(b.BuildId, record.TargetBuildId, StringComparison.OrdinalIgnoreCase)));
        var dependencies = new JsonArray();
        foreach (string dependency in LauncherWorkshopStore.Requires(record).Distinct(StringComparer.OrdinalIgnoreCase).Take(32))
        {
            var dep = all.FirstOrDefault(r => string.Equals(r.Id, dependency, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.TargetRepo, record.TargetRepo, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.TargetVersion, record.TargetVersion, StringComparison.OrdinalIgnoreCase));
            dependencies.Add(new JsonObject
            {
                ["id"] = dependency,
                ["registered"] = dep is not null,
                ["enabled"] = dep?.Enabled ?? false,
                ["state"] = dep is null ? "missing" : dep.Enabled ? HealthName(SafeHealth(dep)) : "disabled"
            });
        }

        var logs = InspectLogs(target?.Directory, record);
        return new JsonObject
        {
            ["id"] = record.Id,
            ["kind"] = record.Kind,
            ["displayName"] = record.EffectiveDisplayName,
            ["version"] = record.Version,
            ["targetRepo"] = record.TargetRepo,
            ["targetVersion"] = record.TargetVersion,
            ["targetBuildId"] = record.TargetBuildId,
            ["registered"] = true,
            ["enabled"] = record.Enabled,
            ["installLayout"] = record.InstallLayout,
            ["deployment"] = !directoryPresent ? "missing_directory" : present < expected ? "incomplete" : HealthName(health),
            ["expectedFiles"] = expected,
            ["presentFiles"] = present,
            ["targetBuildPresent"] = target is not null,
            ["dependencies"] = dependencies,
            ["loadEvidence"] = logs
        };
    }

    private static JsonObject InspectLogs(string? buildDirectory, WorkshopInstalledRecord record)
    {
        bool viseRecord = string.Equals(record.InstallLayout, LauncherWorkshopCatalogParser.LayoutVisePlugins, StringComparison.OrdinalIgnoreCase) ||
            (record.Files ?? []).Any(file => file.EndsWith(".asi", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".luau", StringComparison.OrdinalIgnoreCase) ||
                file.Contains("vise", StringComparison.OrdinalIgnoreCase));
        if (!viseRecord)
            return new JsonObject { ["state"] = "not_applicable" };
        if (string.IsNullOrWhiteSpace(buildDirectory))
            return new JsonObject { ["state"] = "no_matching_build" };
        foreach (string relative in ViseLogNames)
        {
            if (!LauncherPaths.TryResolveFileInside(buildDirectory, relative, out var path) || !File.Exists(path)) continue;
            try
            {
                var info = new FileInfo(path);
                string tail = ReadTail(path, 64 * 1024);
                bool marker = tail.Contains(record.Id, StringComparison.OrdinalIgnoreCase) ||
                    tail.Contains("loaded", StringComparison.OrdinalIgnoreCase) ||
                    tail.Contains("register", StringComparison.OrdinalIgnoreCase);
                return new JsonObject
                {
                    ["state"] = marker ? "marker_found" : "file_present_no_marker",
                    ["freshnessUtc"] = info.LastWriteTimeUtc.ToString("O"),
                    ["sizeBytes"] = info.Length
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return new JsonObject { ["state"] = "not_found" };
    }

    private static string ReadTail(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long start = Math.Max(0, stream.Length - maxBytes);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string HealthName(ModHealth health) => health switch
    {
        ModHealth.Ready => "ready",
        ModHealth.Missing => "missing_files",
        ModHealth.Conflict => "conflict",
        _ => "unknown"
    };

    private static ModHealth SafeHealth(WorkshopInstalledRecord record)
    {
        try { return LauncherWorkshopStore.GetModHealth(record); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        { return ModHealth.Conflict; }
    }
}
