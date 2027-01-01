using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;
using Microsoft.Win32;

namespace LauncherVI;

internal sealed record HardwareTelemetryPayload
{
    public int TelemetrySchemaVersion => 2;
    public int ConsentVersion { get; init; }
    public string MachineHash { get; init; } = string.Empty;
    public string Gpu { get; init; } = string.Empty;
    public double? GpuVramGb { get; init; }
    public string GpuDriver { get; init; } = string.Empty;
    public string Cpu { get; init; } = string.Empty;
    public double? RamGb { get; init; }
    [JsonPropertyName("ramType")]
    public string? RamType { get; init; }
    [JsonPropertyName("ramSpeedMhz")]
    public int? RamSpeedMhz { get; init; }
    [JsonPropertyName("ramChannels")]
    public int? RamChannels { get; init; }
    public string OsVersion { get; init; } = string.Empty;
    public string LauncherVersion { get; init; } = string.Empty;
}

internal sealed class BenchmarkTelemetryPayload
{
    public int TelemetrySchemaVersion => 2;
    public required Guid RunId { get; init; }
    public required string LauncherVersion { get; init; }
    public required string CaptureStatus { get; init; }
    public string? CaptureFailureReason { get; init; }
    public string? StartupEvidence { get; init; }
    public string? CaptureDetail { get; init; }
    public string? GpuBusyMissingReason { get; init; }
    public string? VramPressureMissingReason { get; init; }
    public bool? ActivityGateTriggered { get; init; }
    public bool? EnteredWorld { get; init; }
    public int? TimeToFirstFrameSec { get; init; }
    public int? TimeToGameplaySec { get; init; }
    public int? SamplingDurationSec { get; init; }
    public double? EarlyAvgFps { get; init; }
    public double? LateAvgFps { get; init; }
    public string MachineHash { get; init; } = string.Empty;
    public string Repo { get; init; } = string.Empty;
    public string Build { get; init; } = string.Empty;
    public string Gpu { get; init; } = string.Empty;
    public double? GpuVramGb { get; init; }
    public string GpuDriver { get; init; } = string.Empty;
    public string Cpu { get; init; } = string.Empty;
    public double? RamGb { get; init; }
    [JsonPropertyName("ramType")]
    public string? RamType { get; init; }
    [JsonPropertyName("ramSpeedMhz")]
    public int? RamSpeedMhz { get; init; }
    [JsonPropertyName("ramChannels")]
    public int? RamChannels { get; init; }
    public double? PeakVramGb { get; init; }
    public double? PeakRamGb { get; init; }
    public string OsVersion { get; init; } = string.Empty;
    public string Resolution { get; init; } = string.Empty;
    public string RenderResolution { get; init; } = string.Empty;
    public string DisplayMode { get; init; } = string.Empty;
    public string WindowMode { get; init; } = string.Empty;
    public string RayTracing { get; init; } = "unknown";
    public string Upscaler { get; init; } = "unknown";
    public bool? Hdr { get; init; }
    public string GraphicsPreset { get; init; } = "unknown";
    public string SettingsSource { get; init; } = "unknown";
    public string ConsoleProfile { get; init; } = "unknown";
    public bool FrameGenDetected { get; init; }
    public string FrameGenType { get; init; } = "none";
    public int? FrameGenMultiplier { get; init; }
    public double? AvgFps { get; init; }
    public double? PresentedAvgFps { get; init; }
    public double? Low1Fps { get; init; }
    public double? Low01Fps { get; init; }
    public double? StutterPct { get; init; }
    public double? GpuBusyPct { get; init; }
    public double? PeakSharedVramGb { get; init; }
    public bool? VramStreamPressure { get; init; }
    public int? FpsCap { get; init; }
    public bool FpsCapped { get; init; }
    public int? ValidFrames { get; init; }
    public int? PresentFrames { get; init; }
    public int DurationSec { get; init; }
    public int? ActiveGameplaySec { get; init; }
    public int? ExitCode { get; init; }
    public bool ForceStopped { get; init; }
    public string ErrorSummary { get; init; } = string.Empty;
    public string TelemetryMode { get; init; } = "basic";
}

/// <summary>
/// Anonymous, machine-hash deduplicated telemetry client for Launcher VI.
/// Only sends a salted SHA-256 hex digest of the local Windows MachineGuid — never raw hardware IDs or PII.
/// </summary>
internal static class LauncherTelemetryClient
{
    private const string InstallEndpoint = "https://vi.ramirinko.top/api/launcher/telemetry/install";
    private const string RepoDeployEndpoint = "https://vi.ramirinko.top/api/launcher/telemetry/repo-deploy";
    private const string LaunchEndpoint = "https://vi.ramirinko.top/api/launcher/telemetry/launch";
    private const string HardwareEndpoint = "https://vi.ramirinko.top/api/launcher/telemetry/hardware";
    private const string BenchmarkEndpoint = "https://vi.ramirinko.top/api/launcher/telemetry/benchmark";
    private const string ConsentEndpoint = "https://vi.ramirinko.top/api/launcher/telemetry/consent";
    private const string StatsSummaryEndpoint = "https://vi.ramirinko.top/api/stats/summary?view=totals";
    private const string Salt = "LauncherVI.Telemetry.v1:";
    private static readonly Lazy<string> s_machineHash = new(ComputeMachineHash);
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static string MachineHash => s_machineHash.Value;

    internal static string ComputeMachineHash()
    {
        string raw = ReadMachineGuid();
        if (string.IsNullOrWhiteSpace(raw))
            raw = $"{Environment.MachineName}|{Environment.UserDomainName}";
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Salt + raw.Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string ReadMachineGuid()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", writable: false);
            return key?.GetValue("MachineGuid") as string ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static Task ReportInstallAsync(string version, CancellationToken cancellation)
    {
        string payload = JsonSerializer.Serialize(new
        {
            machineHash = MachineHash,
            version = string.IsNullOrWhiteSpace(version) ? "0.0.0" : version.Trim(),
        });
        return PostQuietlyAsync(InstallEndpoint, payload, "install", null, cancellation);
    }

    internal static Task ReportRepoDeployAsync(string repositoryId, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(repositoryId))
            return Task.CompletedTask;
        string trimmed = repositoryId.Trim();
        string payload = JsonSerializer.Serialize(new
        {
            machineHash = MachineHash,
            repo = trimmed,
            repositoryId = trimmed,
        });
        return PostQuietlyAsync(RepoDeployEndpoint, payload, $"repo-deploy:{trimmed}", null, cancellation);
    }

    internal static Task ReportGameLaunchAsync(string? repositoryId, string version, CancellationToken cancellation)
    {
        string? trimmedRepo = string.IsNullOrWhiteSpace(repositoryId) ? null : repositoryId.Trim();
        string payload = JsonSerializer.Serialize(new
        {
            machineHash = MachineHash,
            repo = trimmedRepo,
            version = string.IsNullOrWhiteSpace(version) ? "0.0.0" : version.Trim(),
        }, s_jsonOptions);
        return PostQuietlyAsync(LaunchEndpoint, payload, trimmedRepo is null ? "launch" : $"launch:{trimmedRepo}", null, cancellation);
    }

    // Hardware and run payloads are anonymous even while signed in. Authentication belongs
    // solely to the separate consent request, which never contains the machine hash.
    internal static Task<bool> ReportHardwareAsync(HardwareTelemetryPayload payload, CancellationToken ct = default)
        => PostQuietlyAsync(HardwareEndpoint, JsonSerializer.Serialize(payload, s_jsonOptions), "hardware", null, ct);

    internal static Task<bool> ReportBenchmarkAsync(BenchmarkTelemetryPayload payload, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(payload.Repo)
            ? Task.FromResult(false)
            : PostQuietlyAsync(BenchmarkEndpoint, JsonSerializer.Serialize(payload, s_jsonOptions), "benchmark", null, ct);

    internal static Task<bool> UpdateStarScoutConsentAsync(bool consented, string accessToken, bool syncOnly, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(accessToken)
            ? Task.FromResult(false)
            : PostQuietlyAsync(ConsentEndpoint, JsonSerializer.Serialize(new { consented, syncOnly, telemetrySchemaVersion = 2 }),
                "consent", accessToken, ct);

    internal static string BuildScoutAdviceUrl(bool accepted, string? catalogRepo, string? gpu)
    {
        const string page = "https://vi.ramirinko.top/stats/#whatsmyfps";
        if (!accepted || string.IsNullOrWhiteSpace(gpu) || gpu.Length > 120 || gpu.Any(char.IsControl))
            return page;
        // Website JavaScript reads the fragment for a user-initiated lookup. No account,
        // device identifier, driver or local executable ever belongs in this URL.
        string repo = !string.IsNullOrWhiteSpace(catalogRepo) && catalogRepo.Length <= 120
            ? $"repo={Uri.EscapeDataString(catalogRepo)}&" : string.Empty;
        return $"{page}?{repo}gpu={Uri.EscapeDataString(gpu.Trim())}&targetFps=30";
    }

    internal readonly record struct ScoutTotals(int Accounts, int Devices, int Samples);

    internal static async Task<ScoutTotals> FetchStarScoutTotalsAsync(CancellationToken ct = default)
    {
        try
        {
            var client = LauncherConnectionHttp.GetSharedClient(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var request = new HttpRequestMessage(HttpMethod.Get, StatsSummaryEndpoint);
            request.Headers.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return default;

            string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
                return default;

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return default;

            if (!root.TryGetProperty("totals", out var totals) || totals.ValueKind != JsonValueKind.Object)
                return default;

            int Count(string key) => totals.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n > 0 ? n : 0;
            // Device participation is not an account grant. Keep the three populations separate.
            int accounts = totals.TryGetProperty("consentedAccounts", out _) ? Count("consentedAccounts") : Count("starScouts");
            return new ScoutTotals(accounts, Count("devices"), Count("samples"));
        }
        catch
        {
            return default;
        }
    }

    private static async Task<bool> PostQuietlyAsync(string url, string jsonBody, string label, string? accessToken, CancellationToken cancellation)
    {
        try
        {
            var client = LauncherConnectionHttp.GetSharedClient(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            request.Headers.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
            if (!string.IsNullOrWhiteSpace(accessToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Trim());
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                LauncherLog.Write("telemetry", $"{label} failed HTTP {(int)response.StatusCode}");
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on shutdown.
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"{label} skipped: {error.GetType().Name}");
        }
        return false;
    }
}
