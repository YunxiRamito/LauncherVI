using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LauncherVI;

internal enum FrameRateSource { Empty, Estimate, Version, Device, Repository }

internal readonly record struct FrameProjection(VersionFps? Version, SiteRepoGpuStatsEntry? Device,
    double? Estimate, double? Rate, FrameRateSource Source, bool SummaryCached, bool DetailsCached)
{
    internal static string SelectGpu(string local, string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? local : configured.Trim();

    internal static Task<string> DetectGpuAsync(CancellationToken token) =>
        Task.Run(PortWatchParser.DetectLocalGpu, token);

    internal static FrameProjection From(PortWatchSnapshot? snapshot, string repo, string name, string gpu)
    {
        if (snapshot is null) return default;
        var (version, device) = PortWatchParser.ForPreview(snapshot, repo, name, gpu);
        var estimate = version?.Estimate(gpu);
        var rate = estimate ?? version?.Average ?? device?.AvgFps ?? snapshot.SiteStats?.Repos
            .FirstOrDefault(row => string.Equals(row.Repo, repo, StringComparison.OrdinalIgnoreCase))?.AvgFps;
        var source = rate is not > 0 ? FrameRateSource.Empty : estimate.HasValue ? FrameRateSource.Estimate
            : version != null ? FrameRateSource.Version : device != null ? FrameRateSource.Device : FrameRateSource.Repository;
        return new(version, device, estimate, rate, source,
            rate > 0 && snapshot.PreviewFromCache(repo, source == FrameRateSource.Device ? device : null),
            snapshot.PreviewFromCache(repo, device));
    }
}

internal sealed class PortWatchSnapshot
{
    public DateTimeOffset? UpdatedAt { get; set; }
    public int? LiveViewers { get; set; }
    public int TotalTesters { get; set; }
    public int TotalReports { get; set; }
    public List<PlayabilityBuildEntry> TopBuilds { get; set; } = [];
    public List<PlayabilityBuildEntry> AllBuilds { get; set; } = [];
    public LabSamplesData? LabSamples { get; set; }
    public SiteStatsSnapshot? SiteStats { get; set; }
    public string LastError { get; set; } = string.Empty;
    public bool FromCache { get; set; }
    // The live counter, lab and version summary can succeed independently.
    public bool SiteStatsFromCache { get; set; }
    public bool LabSamplesFromCache { get; set; }

    public bool PreviewFromCache(string repo, SiteRepoGpuStatsEntry? reference)
    {
        if (FromCache || SiteStatsFromCache) return true;
        return reference is not null && LabSamplesFromCache && SiteStats?.Repos
            .FirstOrDefault(r => string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase))?
            .ByGpu.Contains(reference) != true;
    }
}

internal sealed class PlayabilityBuildEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Repo { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public double Score { get; set; }
    public double? Fps { get; set; }
    public int Testers { get; set; }
    public string Reached { get; set; } = string.Empty;
}

internal sealed class LabSamplesData
{
    public List<string> Gpus { get; set; } = [];
    public List<LabBuildSamples> Builds { get; set; } = [];
}

internal sealed class LabBuildSamples
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>Each tuple: (GpuIndex, AvgFps, Low1Fps)</summary>
    public List<(int GpuIndex, double Fps, double? Low1)> Points { get; set; } = [];
}

internal sealed class RepoFpsEstimate
{
    public string SelectedRepo { get; set; } = string.Empty;
    public string DetectedGpu { get; set; } = string.Empty;
    public string MatchedGpu { get; set; } = string.Empty;
    public string MatchedBuildName { get; set; } = string.Empty;
    public double? MedianFps { get; set; }
    public double? MedianLow1 { get; set; }
    public int SampleCount { get; set; }
    public int TestersCount { get; set; }
    public bool HasData => MedianFps.HasValue;
}

internal sealed record VersionFps(double Average, double? Low1, int Samples, int Machines, double? Reference)
{
    // Keep single reports visible as observations. Don't extrapolate them,
    // or borrow a baseline from a different version, machine or fork.
    public double? Estimate(string? gpu)
    {
        if (Samples < 3 || Reference is not > 0 || PortWatchParser.MatchGpuScore(gpu) is not double score)
            return null;
        double estimate = Math.Round(Reference.Value * score / 100, 1);
        return estimate is >= 1 and <= 400 ? estimate : null;
    }
}

internal sealed class SiteStatsSnapshot
{
    public int TotalDevices { get; set; }
    public int TotalSamples { get; set; }
    public int StarScouts { get; set; }
    public List<SiteRepoStatsEntry> Repos { get; set; } = [];
}

internal sealed class SiteRepoStatsEntry
{
    public string Repo { get; set; } = string.Empty;
    public string Build { get; set; } = string.Empty;
    public double? AvgFps { get; set; }
    public double? Low1Fps { get; set; }
    public double? RefFps { get; set; }
    public double? RefLow1Fps { get; set; }
    public int Samples { get; set; }
    public int Testers { get; set; }
    public Dictionary<string, VersionFps> Versions { get; } = new(StringComparer.Ordinal);
    public List<SiteRepoGpuStatsEntry> ByGpu { get; set; } = [];
}

internal sealed class SiteRepoGpuStatsEntry
{
    public string Gpu { get; set; } = string.Empty;
    public double AvgFps { get; set; }
    public double? Low1Fps { get; set; }
    public int Samples { get; set; }
}

internal static partial class PortWatchParser
{
    public static int? ParseLiveViewers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("n", out var n) &&
            n.ValueKind == JsonValueKind.Number &&
            n.TryGetInt32(out int count) &&
            count >= 0)
        {
            return count;
        }
        return null;
    }

    public static void ParseCommunity(string json, PortWatchSnapshot target)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("totals", out var totals) && totals.ValueKind == JsonValueKind.Object)
        {
            target.TotalTesters = ReadInt(totals, "testers");
            target.TotalReports = ReadInt(totals, "reports");
        }

        var list = new List<PlayabilityBuildEntry>();
        if (root.TryGetProperty("builds", out var builds) && builds.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in builds.EnumerateObject())
            {
                var item = prop.Value;
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string status = ReadString(item, "status");
                double score = 0;
                string reached = string.Empty;
                if (item.TryGetProperty("lab", out var lab) && lab.ValueKind == JsonValueKind.Object)
                {
                    score = ReadDouble(lab, "score") ?? 0;
                    reached = ReadString(lab, "reached");
                }
                if (score <= 0)
                    score = ReadDouble(item, "siteScore") ?? 0;

                double? fps = null;
                if (item.TryGetProperty("gta", out var gta) && gta.ValueKind == JsonValueKind.Object)
                    fps = ReadDouble(gta, "fps");

                int testers = ReadInt(item, "testers");
                if (score <= 0 && testers <= 0)
                    continue;

                list.Add(new PlayabilityBuildEntry
                {
                    Id = prop.Name,
                    Name = ReadString(item, "name", prop.Name),
                    Repo = ReadString(item, "repo"),
                    Status = status,
                    Score = Math.Clamp(score, 0, 100),
                    Fps = fps,
                    Testers = testers,
                    Reached = reached,
                });
            }
        }

        target.AllBuilds = list;
        target.TopBuilds = list
            .OrderByDescending(b => !string.Equals(b.Status, "retired", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(b => b.Score)
            .ThenByDescending(b => b.Testers)
            .Take(3)
            .ToList();
    }

    public static void ParseSamples(string json, PortWatchSnapshot target)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var data = new LabSamplesData();
        if (root.TryGetProperty("gpus", out var gpus) && gpus.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in gpus.EnumerateArray())
            {
                if (g.ValueKind == JsonValueKind.String)
                    data.Gpus.Add(g.GetString() ?? string.Empty);
            }
        }

        if (root.TryGetProperty("builds", out var builds))
        {
            IEnumerable<JsonElement> items = builds.ValueKind switch
            {
                JsonValueKind.Array => builds.EnumerateArray(),
                JsonValueKind.Object => builds.EnumerateObject().Select(p => p.Value),
                _ => [],
            };

            foreach (var b in items)
            {
                if (b.ValueKind != JsonValueKind.Object)
                    continue;
                var entry = new LabBuildSamples
                {
                    Id = ReadString(b, "id"),
                    Name = ReadString(b, "name", ReadString(b, "id")),
                };
                if (b.TryGetProperty("modes", out var modes) && modes.ValueKind == JsonValueKind.Object)
                {
                    JsonElement modeArr = default;
                    if (modes.TryGetProperty("off", out var offArr) && offArr.ValueKind == JsonValueKind.Array)
                    {
                        modeArr = offArr;
                    }
                    else
                    {
                        foreach (var m in modes.EnumerateObject())
                        {
                            if (m.Value.ValueKind == JsonValueKind.Array)
                            {
                                modeArr = m.Value;
                                break;
                            }
                        }
                    }

                    if (modeArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var row in modeArr.EnumerateArray())
                        {
                            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 6)
                                continue;
                            if (row[0].ValueKind != JsonValueKind.Number || row[5].ValueKind != JsonValueKind.Number)
                                continue;
                            int gpuIdx = row[0].GetInt32();
                            double fps = row[5].GetDouble();
                            if (fps <= 0 || fps > 400)
                                continue;
                            double? low1 = row.GetArrayLength() >= 7 && row[6].ValueKind == JsonValueKind.Number
                                ? row[6].GetDouble()
                                : null;
                            entry.Points.Add((gpuIdx, fps, low1));
                        }
                    }
                }
                if (entry.Points.Count > 0)
                    data.Builds.Add(entry);
            }
        }

        target.LabSamples = data;
    }

    public static SiteStatsSnapshot? ParseSiteStats(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var snapshot = new SiteStatsSnapshot();
        if (root.TryGetProperty("totals", out var totals) && totals.ValueKind == JsonValueKind.Object)
        {
            snapshot.TotalDevices = ReadInt(totals, "devices");
            snapshot.TotalSamples = ReadInt(totals, "samples");
            snapshot.StarScouts = ReadInt(totals, "starScouts");
            if (snapshot.StarScouts <= 0)
                snapshot.StarScouts = snapshot.TotalDevices;
        }

        var repoMap = new Dictionary<string, SiteRepoStatsEntry>(StringComparer.OrdinalIgnoreCase);

        void MergeRepoArray(JsonElement container)
        {
            IEnumerable<(string Key, JsonElement Value)> items = container.ValueKind switch
            {
                JsonValueKind.Array => container.EnumerateArray()
                    .Where(el => el.ValueKind == JsonValueKind.Object).Select(el => (ReadString(el, "repo"), el)),
                JsonValueKind.Object => container.EnumerateObject().Select(p => (p.Name, p.Value)),
                _ => [],
            };

            foreach (var (keyHint, item) in items)
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                string repo = ReadString(item, "repo", keyHint);
                if (repo.Length == 0)
                    continue;

                if (!repoMap.TryGetValue(repo, out var entry))
                {
                    entry = new SiteRepoStatsEntry { Repo = repo };
                    repoMap[repo] = entry;
                }

                if (item.TryGetProperty("buildStats", out var versions) && versions.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in versions.EnumerateArray())
                    {
                        if (row.ValueKind != JsonValueKind.Object) continue;
                        string id = ReadString(row, "build");
                        double? avg = ReadDouble(row, "avgFps");
                        double? low = ReadDouble(row, "low1Fps");
                        int count = ReadInt(row, "fpsSamples");
                        if (id.Length == 0 || avg is not (> 0 and <= 400) || count <= 0) continue;
                        if (entry.Versions.TryGetValue(id, out var existing) && existing.Samples >= count) continue;
                        double? baseline = ReadDouble(row, "refFps");
                        entry.Versions[id] = new VersionFps(avg.Value, low is > 0 and <= 400 ? low : null,
                            count, Math.Max(0, ReadInt(row, "machines")), baseline is > 0 and <= 400 ? baseline : null);
                    }
                }
                string build = ReadString(item, "build");
                if (build.Length > 0 && entry.Build.Length == 0)
                    entry.Build = build;
                if (entry.Build.Length == 0 && item.TryGetProperty("builds", out var repoBuilds) && repoBuilds.ValueKind == JsonValueKind.Array)
                {
                    foreach (var bEl in repoBuilds.EnumerateArray())
                    {
                        if (bEl.ValueKind == JsonValueKind.String)
                        {
                            string bStr = (bEl.GetString() ?? string.Empty).Trim();
                            if (bStr.Length > 0)
                            {
                                entry.Build = bStr;
                                break;
                            }
                        }
                    }
                }

                double? avgFps = ReadDouble(item, "avgFps") ?? ReadDouble(item, "medianFps") ?? ReadDouble(item, "fps");
                double? low1 = ReadDouble(item, "low1Fps") ?? ReadDouble(item, "low1");
                double? refFps = ReadDouble(item, "refFps");
                double? refLow1 = ReadDouble(item, "refLow1Fps");
                int samples = Math.Max(ReadInt(item, "samples"), Math.Max(ReadInt(item, "sampleCount"), ReadInt(item, "count")));
                int testers = Math.Max(ReadInt(item, "testers"), Math.Max(ReadInt(item, "devices"), ReadInt(item, "deviceCount")));

                string gpu = ReadString(item, "gpu");
                if (gpu.Length > 0 && avgFps is > 0 and <= 400)
                {
                    entry.ByGpu.Add(new SiteRepoGpuStatsEntry
                    {
                        Gpu = gpu,
                        AvgFps = avgFps.Value,
                        Low1Fps = low1 is > 0 and <= 400 ? low1 : null,
                        Samples = Math.Max(1, samples),
                    });
                }
                else
                {
                    if (avgFps is > 0 and <= 400 && (!entry.AvgFps.HasValue || samples >= entry.Samples))
                    {
                        entry.AvgFps = avgFps;
                        entry.Low1Fps = low1 is > 0 and <= 400 ? low1 : entry.Low1Fps;
                    }
                    if (refFps is > 0 and <= 400 && (!entry.RefFps.HasValue || samples >= entry.Samples))
                    {
                        entry.RefFps = refFps;
                        if (refLow1 is > 0 and <= 400)
                            entry.RefLow1Fps = refLow1;
                    }
                    if (samples > entry.Samples)
                        entry.Samples = samples;
                    if (testers > entry.Testers)
                        entry.Testers = testers;
                }

                if ((item.TryGetProperty("topGpus", out var byGpu) ||
                     item.TryGetProperty("byGpu", out byGpu) ||
                     item.TryGetProperty("gpus", out byGpu)) &&
                    byGpu.ValueKind == JsonValueKind.Array)
                {
                    foreach (var g in byGpu.EnumerateArray())
                    {
                        if (g.ValueKind != JsonValueKind.Object)
                            continue;
                        string gName = ReadString(g, "gpu", ReadString(g, "name"));
                        double? gFps = ReadDouble(g, "avgFps") ?? ReadDouble(g, "medianFps") ?? ReadDouble(g, "fps");
                        if (gName.Length == 0 || gFps is not (> 0 and <= 400))
                            continue;
                        double? gLow1 = ReadDouble(g, "low1Fps") ?? ReadDouble(g, "low1");
                        int gSamples = g.TryGetProperty("fpsSamples", out _)
                            ? ReadInt(g, "fpsSamples") : Math.Max(ReadInt(g, "samples"), ReadInt(g, "count"));
                        if (gSamples <= 0) continue;
                        entry.ByGpu.Add(new SiteRepoGpuStatsEntry
                        {
                            Gpu = gName,
                            AvgFps = gFps.Value,
                            Low1Fps = gLow1 is > 0 and <= 400 ? gLow1 : null,
                            Samples = gSamples,
                        });
                    }
                }
            }
        }

        if (root.TryGetProperty("repos", out var reposEl))
            MergeRepoArray(reposEl);
        if (root.TryGetProperty("repoStats", out var repoStatsEl))
            MergeRepoArray(repoStatsEl);
        if (root.TryGetProperty("benchmarks", out var benchEl))
            MergeRepoArray(benchEl);
        if (root.TryGetProperty("builds", out var buildsEl))
            MergeRepoArray(buildsEl);
        if (root.TryGetProperty("gpuBenchmarks", out var gpuBenchEl))
            MergeRepoArray(gpuBenchEl);

        snapshot.Repos = [.. repoMap.Values];
        return snapshot;
    }

    // Repository-wide GPU figures have a separate label. Never infer a version
    // from position, a localized display name or a fork with the same slug.
    internal static (VersionFps? Version, SiteRepoGpuStatsEntry? Gpu) ForPreview(
        PortWatchSnapshot? snapshot, string repo, string version, string gpu)
    {
        if (snapshot is null || !repo.Contains('/') || version.Length == 0) return default;
        var entry = snapshot.SiteStats?.Repos.FirstOrDefault(row =>
            string.Equals(row.Repo, repo, StringComparison.OrdinalIgnoreCase));
        var build = entry?.Versions.GetValueOrDefault(version);
        if (string.IsNullOrWhiteSpace(gpu)) return (build, null);
        var sameGpu = entry?.ByGpu.FirstOrDefault(row => string.Equals(row.Gpu, gpu, StringComparison.OrdinalIgnoreCase));
        if (sameGpu is not null) return (build, sameGpu);

        // A PortWatch sample can be used only if its stable id maps back to
        // this exact project. Literal model matching keeps desktop and mobile apart.
        var community = snapshot.AllBuilds.FirstOrDefault(row =>
            string.Equals(row.Repo, repo, StringComparison.OrdinalIgnoreCase));
        if (snapshot.LabSamples is { } lab && !string.IsNullOrEmpty(community?.Id))
        {
            var data = lab.Builds.FirstOrDefault(row => row.Id == community.Id);
            int index = lab.Gpus.FindIndex(name => string.Equals(name, gpu, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && data is not null)
            {
                var samples = data.Points.Where(p => p.GpuIndex == index && p.Fps is > 0 and <= 400).ToList();
                if (samples.Count > 0)
                    sameGpu = new SiteRepoGpuStatsEntry { Gpu = gpu, Samples = samples.Count, AvgFps = samples.Average(p => p.Fps) };
            }
        }
        return (build, sameGpu);
    }

    public static RepoFpsEstimate? EstimateFromSiteStats(SiteStatsSnapshot? stats, string? selectedRepo, string? gpuOverride)
    {
        if (stats is null || stats.Repos.Count == 0)
            return null;

        string repo = (selectedRepo ?? string.Empty).Trim();
        if (repo.Length == 0)
            return null;

        var matched = stats.Repos.FirstOrDefault(r =>
            string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            string normSlug = NormalizeSlug(ExtractRepoSlug(repo));
            if (normSlug.Length > 0)
            {
                matched = stats.Repos.FirstOrDefault(r =>
                    string.Equals(NormalizeSlug(ExtractRepoSlug(r.Repo)), normSlug, StringComparison.Ordinal));
            }
        }

        if (matched is null)
            return null;

        string rawGpu = !string.IsNullOrWhiteSpace(gpuOverride) ? gpuOverride.Trim() : DetectLocalGpu();
        var result = new RepoFpsEstimate
        {
            SelectedRepo = repo,
            DetectedGpu = rawGpu,
            MatchedBuildName = matched.Build.Length > 0 ? matched.Build : matched.Repo,
            TestersCount = matched.Testers > 0 ? matched.Testers : stats.TotalDevices,
        };

        if (matched.ByGpu.Count > 0 && rawGpu.Length > 0)
        {
            var gpuNames = matched.ByGpu.Select(g => g.Gpu).ToList();
            int idx = MatchGpuIndex(gpuNames, rawGpu);
            if (idx >= 0)
            {
                var gpuRow = matched.ByGpu[idx];
                result.MatchedGpu = gpuRow.Gpu;
                result.MedianFps = Math.Round(gpuRow.AvgFps, 1);
                result.MedianLow1 = gpuRow.Low1Fps.HasValue ? Math.Round(gpuRow.Low1Fps.Value, 1) : null;
                result.SampleCount = gpuRow.Samples;
                return result;
            }
        }

        if (matched.RefFps is > 0 && rawGpu.Length > 0)
        {
            double? gpuScore = MatchGpuScore(rawGpu);
            if (gpuScore is > 0)
            {
                double scale = gpuScore.Value / 100.0;
                result.MatchedGpu = rawGpu;
                result.MedianFps = Math.Clamp(Math.Round(matched.RefFps.Value * scale, 1), 1.0, 400.0);
                if (matched.RefLow1Fps is > 0)
                    result.MedianLow1 = Math.Clamp(Math.Round(matched.RefLow1Fps.Value * scale, 1), 1.0, 400.0);
                result.SampleCount = matched.Samples;
                return result;
            }
        }

        if (matched.AvgFps is > 0)
        {
            result.MedianFps = Math.Round(matched.AvgFps.Value, 1);
            result.MedianLow1 = matched.Low1Fps.HasValue ? Math.Round(matched.Low1Fps.Value, 1) : null;
            result.SampleCount = matched.Samples;
            return result;
        }

        return null;
    }

    public static RepoFpsEstimate EstimateForSelectedRepo(PortWatchSnapshot snap, string? selectedRepo, string? gpuOverride)
    {
        string repo = (selectedRepo ?? string.Empty).Trim();
        string rawGpu = !string.IsNullOrWhiteSpace(gpuOverride) ? gpuOverride.Trim() : DetectLocalGpu();
        var result = new RepoFpsEstimate
        {
            SelectedRepo = repo,
            DetectedGpu = rawGpu,
            TestersCount = snap.TotalTesters,
        };

        if (repo.Length == 0)
            return result;

        // 1. Match selected repo ("owner/repo") to a community build entry first (exact repo or slug/name).
        var matchedCommunity = FindCommunityBuildForRepo(snap.AllBuilds, repo);
        if (matchedCommunity is not null && matchedCommunity.Testers > 0)
            result.TestersCount = matchedCommunity.Testers;

        // 2. Find corresponding build in /api/lab/samples.
        var samples = snap.LabSamples;
        if (samples is null || samples.Gpus.Count == 0 || samples.Builds.Count == 0)
            return result;

        var matchedSampleBuild = FindSampleBuild(samples.Builds, matchedCommunity, repo);
        if (matchedSampleBuild is null)
            return result;

        result.MatchedBuildName = matchedSampleBuild.Name;

        int gpuIdx = rawGpu.Length > 0 ? MatchGpuIndex(samples.Gpus, rawGpu) : -1;
        if (gpuIdx < 0)
            return result;

        result.MatchedGpu = samples.Gpus[gpuIdx];
        var pts = matchedSampleBuild.Points.Where(p => p.GpuIndex == gpuIdx).ToList();
        if (pts.Count == 0)
            return result;

        result.MedianFps = Math.Round(Median(pts.Select(p => p.Fps)), 1);
        var lows = pts.Where(p => p.Low1.HasValue && p.Low1.Value > 0).Select(p => p.Low1!.Value).ToList();
        if (lows.Count > 0)
            result.MedianLow1 = Math.Round(Median(lows), 1);
        result.SampleCount = pts.Count;
        return result;
    }

    private static PlayabilityBuildEntry? FindCommunityBuildForRepo(IReadOnlyList<PlayabilityBuildEntry> builds, string selectedRepo)
    {
        if (builds.Count == 0)
            return null;

        // Exact "owner/repo" match first.
        var exact = builds.FirstOrDefault(b =>
            b.Repo.Length > 0 && string.Equals(b.Repo, selectedRepo, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        // Match by repo slug (part after '/').
        string slug = ExtractRepoSlug(selectedRepo);
        string normSlug = NormalizeSlug(slug);
        if (normSlug.Length == 0)
            return null;

        return builds.FirstOrDefault(b =>
            string.Equals(NormalizeSlug(ExtractRepoSlug(b.Repo)), normSlug, StringComparison.Ordinal) ||
            string.Equals(NormalizeSlug(b.Id), normSlug, StringComparison.Ordinal) ||
            string.Equals(NormalizeSlug(b.Name), normSlug, StringComparison.Ordinal));
    }

    private static LabBuildSamples? FindSampleBuild(IReadOnlyList<LabBuildSamples> builds, PlayabilityBuildEntry? community, string selectedRepo)
    {
        if (community is not null)
        {
            var byId = builds.FirstOrDefault(b =>
                string.Equals(b.Id, community.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(b.Name, community.Name, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
                return byId;
        }

        string normSlug = NormalizeSlug(ExtractRepoSlug(selectedRepo));
        if (normSlug.Length == 0)
            return null;

        return builds.FirstOrDefault(b =>
            string.Equals(NormalizeSlug(b.Id), normSlug, StringComparison.Ordinal) ||
            string.Equals(NormalizeSlug(b.Name), normSlug, StringComparison.Ordinal));
    }

    private static string ExtractRepoSlug(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return string.Empty;
        int slash = repo.LastIndexOf('/');
        return slash >= 0 && slash < repo.Length - 1 ? repo[(slash + 1)..] : repo;
    }

    private static string NormalizeSlug(string text) =>
        NonAlnumRegex().Replace((text ?? string.Empty).ToUpperInvariant(), string.Empty);

    internal static string DetectLocalGpu()
    {
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (baseKey is null)
                return string.Empty;

            var candidates = new List<string>();
            foreach (string subName in baseKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsDigit))
                    continue;
                using var sub = baseKey.OpenSubKey(subName);
                string? desc = sub?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc) || IsVirtualAdapter(desc))
                    continue;
                candidates.Add(desc.Trim());
            }

            return candidates.OrderByDescending(GpuPriority).FirstOrDefault() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsVirtualAdapter(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.Contains("microsoft basic") ||
               lower.Contains("parsec") ||
               lower.Contains("virtual") ||
               lower.Contains("oray") ||
               lower.Contains("idd") ||
               lower.Contains("remote");
    }

    private static int GpuPriority(string name)
    {
        string upper = name.ToUpperInvariant();
        if (upper.Contains("RTX") || upper.Contains("GTX")) return 100;
        if (upper.Contains("RX ") || upper.Contains("RADEON RX")) return 95;
        if (upper.Contains("ARC")) return 85;
        if (upper.Contains("NVIDIA")) return 70;
        if (upper.Contains("RADEON")) return 60;
        return 20;
    }

    internal static int MatchGpuIndex(IReadOnlyList<string> gpus, string rawGpu)
    {
        string normInput = NormalizeGpu(rawGpu);
        if (normInput.Length == 0)
            return -1;

        int bestIdx = -1;
        int bestScore = 0;

        for (int i = 0; i < gpus.Count; i++)
        {
            string normCandidate = NormalizeGpu(gpus[i]);
            if (normCandidate.Length == 0)
                continue;
            if (normInput == normCandidate)
                return i;

            int score = 0;
            if (normInput.Contains(normCandidate, StringComparison.Ordinal))
                score = 80 + normCandidate.Length;
            else if (normCandidate.Contains(normInput, StringComparison.Ordinal))
                score = 70 + normInput.Length;
            else
            {
                var inputTokens = normInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var candTokens = normCandidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int common = inputTokens.Intersect(candTokens, StringComparer.Ordinal).Count();
                if (common >= 2)
                    score = common * 25 - Math.Abs(inputTokens.Length - candTokens.Length) * 4;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        return bestScore >= 40 ? bestIdx : -1;
    }

    private static readonly (string Pattern, double Score)[] s_gpuRelativeScores =
    [
        // Reference baseline: RTX 4070 = 100.0. Most-specific variants first.
        ("RTX 5090", 215),
        ("RTX 5080", 165),
        ("RTX 5070 TI", 142),
        ("RTX 5070", 118),
        ("RTX 5060 TI", 95),
        ("RTX 5060", 78),
        ("RTX 4090", 182),
        ("RTX 4080 SUPER", 148),
        ("RTX 4080", 145),
        ("RTX 4070 TI SUPER", 128),
        ("RTX 4070 TI", 120),
        ("RTX 4070 SUPER", 113),
        ("RTX 4070", 100),
        ("RTX 4060 TI", 78),
        ("RTX 4060", 66),
        ("RTX 4050", 48),
        ("RTX 3090 TI", 122),
        ("RTX 3090", 114),
        ("RTX 3080 TI", 112),
        ("RTX 3080", 102),
        ("RTX 3070 TI", 86),
        ("RTX 3070", 80),
        ("RTX 3060 TI", 72),
        ("RTX 3060", 56),
        ("RTX 3050", 38),
        ("RTX 2080 TI", 78),
        ("RTX 2080 SUPER", 68),
        ("RTX 2080", 64),
        ("RTX 2070 SUPER", 60),
        ("RTX 2070", 53),
        ("RTX 2060 SUPER", 52),
        ("RTX 2060", 46),
        ("GTX 1660 TI", 38),
        ("GTX 1660 SUPER", 38),
        ("GTX 1660", 34),
        ("GTX 1650", 24),
        ("GTX 1080 TI", 56),
        ("GTX 1080", 44),
        ("GTX 1070 TI", 40),
        ("GTX 1070", 36),
        ("GTX 1060", 26),
        ("RX 9070 XT", 138),
        ("RX 9070", 118),
        ("RX 7900 XTX", 148),
        ("RX 7900 XT", 128),
        ("RX 7900 GRE", 110),
        ("RX 7800 XT", 104),
        ("RX 7700 XT", 90),
        ("RX 7600 XT", 64),
        ("RX 7600", 60),
        ("RX 6950 XT", 112),
        ("RX 6900 XT", 104),
        ("RX 6800 XT", 98),
        ("RX 6800", 86),
        ("RX 6750 XT", 74),
        ("RX 6700 XT", 70),
        ("RX 6650 XT", 58),
        ("RX 6600 XT", 55),
        ("RX 6600", 48),
        ("RX 5700 XT", 52),
        ("RX 5700", 46),
        ("RX 5600 XT", 42),
        ("ARC B580", 68),
        ("ARC B570", 58),
        ("ARC A770", 62),
        ("ARC A750", 58),
        ("ARC A580", 48),
        ("ARC A380", 25),
        ("890M", 28),
        ("780M", 24),
        ("680M", 18),
    ];

    internal static double? MatchGpuScore(string? rawGpu)
    {
        if (string.IsNullOrWhiteSpace(rawGpu))
            return null;

        string upperRaw = rawGpu.ToUpperInvariant();
        bool isLaptop = upperRaw.Contains("LAPTOP", StringComparison.Ordinal) ||
                        upperRaw.Contains("MOBILE", StringComparison.Ordinal) ||
                        upperRaw.Contains("MAX-Q", StringComparison.Ordinal);

        string norm = NormalizeGpu(rawGpu);
        if (norm.Length == 0)
            return null;

        foreach (var (pattern, score) in s_gpuRelativeScores)
        {
            if (ContainsTokenSequence(norm, pattern))
            {
                bool isMobileNative = pattern.EndsWith('M');
                return isLaptop && !isMobileNative ? Math.Round(score * 0.78, 1) : score;
            }
        }

        return null;
    }

    private static bool ContainsTokenSequence(string normalized, string sequence)
    {
        int idx = normalized.IndexOf(sequence, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || normalized[idx - 1] == ' ';
            int end = idx + sequence.Length;
            bool rightOk = end == normalized.Length || normalized[end] == ' ';
            if (leftOk && rightOk)
                return true;
            idx = normalized.IndexOf(sequence, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static string NormalizeGpu(string raw)
    {
        string s = raw.ToUpperInvariant();
        s = NoiseWordsRegex().Replace(s, " ");
        s = NonAlnumRegex().Replace(s, " ");
        return MultiSpaceRegex().Replace(s, " ").Trim();
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return 0;
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    private static string ReadString(JsonElement obj, string prop, string fallback = "") =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? fallback).Trim()
            : fallback;

    private static int ReadInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
            ? v
            : 0;

    private static double? ReadDouble(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)
            ? v
            : null;

    [GeneratedRegex(@"\b(NVIDIA|GEFORCE|AMD|RADEON|INTEL|GRAPHICS|SERIES|LAPTOP|GPU|EDITION|FOUNDERS)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseWordsRegex();

    [GeneratedRegex(@"[^A-Z0-9]+")]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}

internal static class PortWatchStrings
{
    public static string Pick(string lang, string key)
    {
        string bucket = Normalize(lang);
        return (bucket, key) switch
        {
            ("zh-Hant", "playabilityTitle") => "PortWatch 可玩性榜單",
            ("en", "playabilityTitle") => "PortWatch Playability",
            ("ja", "playabilityTitle") => "PortWatch プレイ可能ランキング",
            (_, "playabilityTitle") => "PortWatch 可玩性榜单",

            ("zh-Hant", "fpsTitle") => "倉庫 FPS 估算",
            ("en", "fpsTitle") => "Repository FPS Estimate",
            ("ja", "fpsTitle") => "リポジトリ FPS 予測",
            (_, "fpsTitle") => "仓库 FPS 估算",

            ("zh-Hant", "watchingFormat") => "{0} 人在看",
            ("en", "watchingFormat") => "{0} watching",
            ("ja", "watchingFormat") => "{0} 人が閲覧中",
            (_, "watchingFormat") => "{0} 人在看",

            ("zh-Hant", "loading") => "正在同步資料…",
            ("en", "loading") => "Syncing data…",
            ("ja", "loading") => "データを同期中…",
            (_, "loading") => "正在同步数据…",

            ("zh-Hant", "offline") => "暫時無法連線",
            ("en", "offline") => "Offline",
            ("ja", "offline") => "オフライン",
            (_, "offline") => "暂时无法连接",

            ("zh-Hant", "noData") => "暫無資料",
            ("en", "noData") => "No data yet",
            ("ja", "noData") => "データなし",
            (_, "noData") => "暂无数据",

            ("zh-Hant", "noRepoSelected") => "未選擇倉庫",
            ("en", "noRepoSelected") => "No repository selected",
            ("ja", "noRepoSelected") => "リポジトリ未選択",
            (_, "noRepoSelected") => "未选择仓库",

            ("zh-Hant", "testers") => "名測試者",
            ("en", "testers") => "testers",
            ("ja", "testers") => "人のテスター",
            (_, "testers") => "名测试者",

            ("zh-Hant", "samples") => "份樣本",
            ("en", "samples") => "samples",
            ("ja", "samples") => "件のサンプル",
            (_, "samples") => "份样本",

            ("zh-Hant", "resetLayout") => "重設卡片位置",
            ("en", "resetLayout") => "Reset card positions",
            ("ja", "resetLayout") => "カード位置をリセット",
            (_, "resetLayout") => "复位卡片位置",

            ("zh-Hant", "lockLayout") => "鎖定排版",
            ("en", "lockLayout") => "Lock layout",
            ("ja", "lockLayout") => "レイアウトをロック",
            (_, "lockLayout") => "锁定排版",

            ("zh-Hant", "unlockLayout") => "解鎖排版",
            ("en", "unlockLayout") => "Unlock layout",
            ("ja", "unlockLayout") => "レイアウトのロックを解除",
            (_, "unlockLayout") => "解锁排版",

            ("zh-Hant", "hideWidget") => "隱藏此小工具",
            ("en", "hideWidget") => "Hide this widget",
            ("ja", "hideWidget") => "このウィジェットを非表示",
            (_, "hideWidget") => "隐藏此小组件",

            _ => key,
        };
    }

    private static string Normalize(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return "zh-CN";
        string trimmed = lang.Trim();
        if (trimmed.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase))
            return "zh-Hant";
        if (trimmed.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            return "ja";
        if (trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return "en";
        return "zh-CN";
    }
}
