using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;
using static LauncherVI.ScoutDatabase;

namespace LauncherVI;

internal sealed record ScoutCount(string Name, int Count, double? Share = null);
internal sealed record ScoutDay(string Date, int Runs, int Success, int Crashes, int Forced, int Unknown);
internal sealed record ScoutPair(string Repo, string From, string To, int Devices, double? FpsChange, double? LowChange);
internal sealed record ScoutDriver(string Repo, string Vendor, string Driver, int Outcomes, int Devices, double? CrashRate);

// The public summary calls the per-device median avgFps. fpsRange is its interquartile
// interval, not a best/worst case. Rates are fractions; stutterPct is already a percentage.
internal class ScoutMetric(string name, JsonElement row)
{
    public string Name { get; } = name;
    public int Samples { get; } = Count(row, "fpsSamples");
    public int Devices { get; } = Count(row, "machines");
    public double? AvgFps { get; } = Number(row, "avgFps");
    public double? Low1Fps { get; } = Number(row, "low1Fps");
    public double? RefFps { get; } = Number(row, "refFps");
    public double? FpsMin { get; } = Range(row, 0);
    public double? FpsMax { get; } = Range(row, 1);
    public double? PeakVramGb { get; } = Number(row, "peakVramGb");
    public double? PeakRamGb { get; } = Number(row, "peakRamGb");
    public double? StutterPct { get; } = Number(row, "stutterPct");
    public double? Stable30Rate { get; } = Number(row, "stable30Rate");
    public double? Stable45Rate { get; } = Number(row, "stable45Rate");
    public double? Stable60Rate { get; } = Number(row, "stable60Rate");
    public int Outcomes { get; } = Count(row, "outcomes");
    public double? SuccessRate { get; } = Number(row, "successRate");
    public double? CrashRate { get; } = Number(row, "crashRate");
    public double? CrashesPer100h { get; } = Number(row, "crashesPer100h");
    public double? EnteredRate { get; } = Number(row, "enteredRate");
    public double? VramPressureRate { get; } = Number(row, "vramPressureRate");
}

internal sealed class ScoutRepo(JsonElement row) : ScoutMetric(Text(row, "repo"), row)
{
    public string Repo => Name;
    public IReadOnlyList<ScoutMetric> Builds { get; } = Metrics(row, "buildStats", "build");
    public IReadOnlyList<ScoutMetric> Gpus { get; } = Metrics(row, "topGpus", "gpu");
    public IReadOnlyList<ScoutMetric> Slices { get; } = ReadSlices(row);

    private static ScoutMetric[] Metrics(JsonElement row, string collection, string key) =>
        Rows(row, collection).Select(item => new ScoutMetric(Text(item, key), item))
            .Where(item => item.Name.Length > 0).ToArray();

    private static ScoutMetric[] ReadSlices(JsonElement row)
    {
        var slices = new List<ScoutMetric>();
        foreach (string key in new[] { "rt", "profile", "resolution", "upscaler" })
        {
            var group = Field(row, key + "Breakdown");
            if (group.ValueKind != JsonValueKind.Object) continue;
            foreach (var part in group.EnumerateObject())
                if (part.Value.ValueKind == JsonValueKind.Object)
                    slices.Add(new ScoutMetric($"{key}:{part.Name}", part.Value));
        }
        return slices.ToArray();
    }
}

internal sealed class ScoutSnapshot
{
    public bool FromCache { get; }
    public DateTimeOffset? UpdatedAt { get; }
    public int Samples { get; }
    public int Devices { get; }
    public int FpsDevices { get; }
    public int GpuCount { get; }
    public int RepoCount { get; }
    public int StarScouts { get; }
    public int Runs { get; }
    public int Active24h { get; }
    public int Active7d { get; }
    public IReadOnlyList<ScoutRepo> Repos { get; }
    public IReadOnlyList<ScoutCount> Gpus { get; }
    public IReadOnlyList<ScoutCount> Cpus { get; }
    public IReadOnlyList<ScoutCount> Ram { get; }
    public IReadOnlyList<ScoutCount> RamTypes { get; }
    public IReadOnlyList<ScoutCount> Os { get; }
    public IReadOnlyList<ScoutCount> Crashes { get; }
    public IReadOnlyList<ScoutDay> Daily { get; }
    public IReadOnlyList<ScoutPair> BuildPairs { get; }
    public IReadOnlyList<ScoutPair> RepoPairs { get; }
    public IReadOnlyList<ScoutPair> Degradation { get; }
    public IReadOnlyList<ScoutDriver> Drivers { get; }

    internal ScoutSnapshot(JsonElement root, bool fromCache)
    {
        FromCache = fromCache;
        var totals = Field(root, "totals");
        var updated = Field(totals, "updatedAt");
        UpdatedAt = updated.ValueKind == JsonValueKind.String && updated.TryGetDateTimeOffset(out var time) ? time : null;
        Samples = Count(totals, "fpsSamples");
        Devices = Count(totals, "devices");
        FpsDevices = Count(totals, "fpsDevices");
        GpuCount = Count(totals, "gpusCount");
        RepoCount = Count(totals, "fpsReposCount", Count(totals, "reposCount"));
        StarScouts = Count(totals, "consentedAccounts", Count(totals, "starScouts"));
        Runs = Count(totals, "runs");
        Active24h = Count(totals, "active24h");
        Active7d = Count(totals, "active7d");
        Repos = Rows(root, "repos").Select(item => new ScoutRepo(item)).Where(r => r.Repo.Length > 0).ToArray();

        var hardware = Field(root, "hardware");
        ScoutCount[] Distribution(string group, string key = "name") => Rows(hardware, group)
            .Select(item => new ScoutCount(Text(item, key), Count(item, "count"), Number(item, "share")))
            .Where(item => item.Name.Length > 0).ToArray();
        Gpus = Distribution("gpus");
        Cpus = Distribution("cpus");
        Ram = Distribution("ram", "bucket");
        RamTypes = Distribution("ramTypes");
        Os = Distribution("os");
        // Deduplicated reports per repository and exit code, separate from daily run counts.
        Crashes = Rows(root, "crashes").Select(item =>
            new ScoutCount($"{Text(item, "repo")} · {Text(item, "exitCodeHex")}", Count(item, "count"))).ToArray();

        var insights = Field(root, "insights");
        Daily = Rows(insights, "daily").Select(d => new ScoutDay(Text(d, "date"), Count(d, "runs"),
            Count(d, "success"), Count(d, "crashes"), Count(d, "forced"), Count(d, "unknown"))).ToArray();
        ScoutPair[] Pairs(string group) => Rows(insights, group).Select(p => new ScoutPair(Text(p, "repo"),
            Text(p, "from"), Text(p, "to"), Count(p, "machines"), Number(p, "fpsChange"), Number(p, "lowChange"))).ToArray();
        BuildPairs = Pairs("buildPairs");
        RepoPairs = Pairs("repoPairs");
        Degradation = Pairs("degradation");
        Drivers = Rows(insights, "drivers").Select(d => new ScoutDriver(Text(d, "repo"), Text(d, "vendor"),
            Text(d, "driver"), Count(d, "outcomes"), Count(d, "machines"), Number(d, "crashRate"))).ToArray();
    }
}

internal static class ScoutDatabase
{
    private const string SummaryPath = "/api/stats/summary";
    private const int MaxBytes = 4 * 1024 * 1024;

    // Fetching this public aggregate never needs a telemetry identity or a running widget.
    internal static Task<ScoutSnapshot?> LoadAsync(CancellationToken ct = default) =>
        Task.Run(() => LoadCoreAsync(ct), ct);

    private static async Task<ScoutSnapshot?> LoadCoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string path = Path.Combine(LauncherPaths.CacheDir, "scout-summary.json");
        if (LauncherOnlineStatus.Current.Mode != OnlineMode.Offline)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, LauncherOnlineStatus.NetworkToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var client = LauncherConnectionHttp.GetSharedClient(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            // One deadline covers all routes. A successful HTTP status can still carry
            // a placeholder page, so validate each response before replacing the cache.
            foreach (var origin in LauncherSiteRoutes.OrderedSiteOrigins())
            {
                if (deadline.IsCancellationRequested) break;
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(5));
                    using var response = await client.GetAsync(new Uri(origin, SummaryPath),
                        HttpCompletionOption.ResponseHeadersRead, attempt.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) continue;
                    string json = await LauncherConnectionHttp.ReadBoundedStringAsync(response.Content, MaxBytes, attempt.Token).ConfigureAwait(false);
                    if (Parse(json) is not { } snapshot) continue;
                    deadline.Token.ThrowIfCancellationRequested();
                    try { LauncherPaths.WriteAllTextAtomic(path, json); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                    return snapshot;
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException
                    or IOException or InvalidOperationException)
                {
                    ct.ThrowIfCancellationRequested();
                }
            }
        }

        // A widget-only cache has counts, builds and GPUs, but no detailed charts.
        // Prefer the database's full snapshot whenever it is available offline.
        return await ReadCacheAsync(path, ct).ConfigureAwait(false) ??
            await ReadCacheAsync(Path.Combine(LauncherPaths.DataDir, "portwatch-cache", "site-stats.json"), ct).ConfigureAwait(false);
    }

    private static async Task<ScoutSnapshot?> ReadCacheAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var cache = new FileInfo(path);
            if (cache.Exists && cache.Length <= MaxBytes)
                return Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), fromCache: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static ScoutSnapshot? Parse(string json, bool fromCache = false)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var totals = Field(root, "totals");
            if (Count(totals, "devices", -1) < 0 || Count(totals, "fpsSamples", -1) < 0
                || Field(root, "repos").ValueKind != JsonValueKind.Array)
                return null;
            var snapshot = new ScoutSnapshot(root, fromCache);
            return snapshot.Samples > 0 && snapshot.Repos.Count == 0 ? null : snapshot;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    internal static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;

    internal static IEnumerable<JsonElement> Rows(JsonElement row, string key)
    {
        var values = Field(row, key);
        if (values.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in values.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object) yield return item;
    }

    internal static string Text(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.String } value ? value.GetString()?.Trim() ?? "" : "";

    internal static int Count(JsonElement row, string key, int fallback = 0) =>
        Field(row, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) && count >= 0
            ? count : fallback;

    internal static double? Number(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number)
            && double.IsFinite(number) ? number : null;

    internal static double? Range(JsonElement row, int index)
    {
        var range = Field(row, "fpsRange");
        return range.ValueKind == JsonValueKind.Array && index < range.GetArrayLength()
            && range[index].ValueKind == JsonValueKind.Number && range[index].TryGetDouble(out var number)
            && double.IsFinite(number) ? number : null;
    }
}
