using System.IO;
using System.Net.Http;
using System.Text.Json;
using static LauncherVI.ScoutDatabase;

namespace LauncherVI;

internal sealed record ScoutFpsQuery(string Repo, string Gpu, string Resolution = "", string Upscaler = "",
    string ConsoleProfile = "", string RayTracing = "", int TargetFps = 30)
{
    // Same suggestions as the website. Free-form names still go to its GPU matcher.
    internal static string[] GpuChoices(ScoutSnapshot? snapshot) =>
        (snapshot?.Gpus.Select(gpu => gpu.Name) ?? [])
        .Concat([
            "NVIDIA GeForce RTX 4060 Laptop GPU", "NVIDIA GeForce RTX 4060", "NVIDIA GeForce RTX 4070",
            "NVIDIA GeForce RTX 5070 Ti", "AMD Radeon RX 6750 GRE 10GB", "AMD Radeon RX 9070 XT",
            "NVIDIA GeForce GTX 1080 Ti", "Intel Arc B580"
        ]).Distinct(StringComparer.OrdinalIgnoreCase).Take(150).ToArray();

    internal Uri ToUri() => new("https://vi.ramirinko.top/api/stats/estimate?" + QueryString());

    internal string ShareUrl() => string.IsNullOrWhiteSpace(Gpu)
        ? "https://vi.ramirinko.top/stats/#whatsmyfps"
        : "https://vi.ramirinko.top/stats/?" + QueryString() + "#whatsmyfps";

    private string QueryString()
    {
        var fields = new List<string>();
        void Add(string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                fields.Add(key + "=" + Uri.EscapeDataString(value.Trim()));
        }

        // Empty settings must be omitted so the service uses the community workload.
        Add("repo", Repo);
        Add("gpu", Gpu);
        Add("resolution", Resolution);
        Add("upscaler", Upscaler);
        Add("consoleProfile", ConsoleProfile);
        Add("rayTracing", RayTracing);
        Add("targetFps", TargetFps switch { 45 => "45", 60 => "60", _ => "30" });
        return string.Join("&", fields);
    }
}

internal sealed record ScoutFpsRecommendation(int TargetFps, double AvgFps, bool MeetsTarget,
    string Resolution, string Upscaler, string ConsoleProfile, string RayTracing);

// The website computes both direct and normalized predictions from per-device samples.
// The public summary has already aggregated those samples and can't reproduce the model.
internal sealed class ScoutFpsEstimate(JsonElement row, double avgFps)
{
    public double AvgFps { get; } = avgFps;
    public double? Low1Fps { get; } = Number(row, "low1Fps");
    public double? FpsMin { get; } = Range(row, 0);
    public double? FpsMax { get; } = Range(row, 1);
    public double? RefFps { get; } = Number(row, "refFps");
    public double? InferredVramGb { get; } = Number(row, "inferredVramGb");
    public int Samples { get; } = Count(row, "samples");
    public int Machines { get; } = Count(row, "machines");
    public int? MatchedMachines { get; } = Count(row, "matchedMachines", -1) is >= 0 and var count ? count : null;
    public string Method { get; } = Text(row, "method");
    public string Confidence { get; } = Text(row, "confidence");
    public string Basis { get; } = Text(row, "basis");
    public bool Blended { get; } = Field(row, "blended").ValueKind == JsonValueKind.True;
    public ScoutFpsRecommendation? Recommendation { get; } = ReadRecommendation(Field(row, "recommendation"));

    private static ScoutFpsRecommendation? ReadRecommendation(JsonElement rec)
    {
        int target = Count(rec, "targetFps");
        if (target <= 0 || Number(rec, "avgFps") is not double fps || fps <= 0) return null;
        return new(target, fps, Field(rec, "meetsTarget").ValueKind == JsonValueKind.True,
            Text(rec, "resolution"), Text(rec, "upscaler"), Text(rec, "consoleProfile"), Text(rec, "rayTracing"));
    }

    internal static ScoutFpsEstimate? Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var estimate = Field(document.RootElement, "estimate");
        if (estimate.ValueKind == JsonValueKind.Null) return null;
        if (Number(estimate, "avgFps") is not double fps)
            throw new JsonException("Missing FPS estimate.");
        return fps > 0 ? new ScoutFpsEstimate(estimate, fps) : null;
    }

    internal static async Task<ScoutFpsEstimate?> LoadAsync(ScoutFpsQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query.Repo) || string.IsNullOrWhiteSpace(query.Gpu)) return null;
        if (LauncherOnlineStatus.Current.Mode == OnlineMode.Offline)
            throw new HttpRequestException("Launcher VI is in offline mode.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, LauncherOnlineStatus.NetworkToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            // Match the existing first-launch graphics lookup's anonymous, size-limited transport.
            var data = await LauncherData.GetAsync(query.ToUri(), 32 * 1024, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return Parse(data);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException
            or JsonException or InvalidOperationException or HttpRequestException)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("FPS estimate unavailable.", error);
        }
    }
}
