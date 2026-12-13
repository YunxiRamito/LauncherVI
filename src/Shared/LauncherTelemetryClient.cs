using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;
using Microsoft.Win32;

namespace LauncherVI;

internal sealed class HardwareTelemetryPayload
{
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
    public int ExitCode { get; init; }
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
    private const string StatsSummaryEndpoint = "https://vi.ramirinko.top/api/stats/summary";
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

    internal static async Task<bool> ReportHardwareAsync(HardwareTelemetryPayload payload, string? accessToken, CancellationToken ct = default)
    {
        if (payload is null)
            return false;

        string jsonBody = JsonSerializer.Serialize(payload, s_jsonOptions);
        try
        {
            using var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            using var request = new HttpRequestMessage(HttpMethod.Post, HardwareEndpoint)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            request.Headers.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
            if (!string.IsNullOrWhiteSpace(accessToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Trim());

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LauncherLog.Write("telemetry", $"hardware failed HTTP {(int)response.StatusCode}");
                return false;
            }

            string responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseStarScoutGranted(responseBody);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"hardware skipped: {error.GetType().Name}");
            return false;
        }
    }

    internal static async Task<bool> ReportBenchmarkAsync(BenchmarkTelemetryPayload payload, string? accessToken, CancellationToken ct = default)
    {
        if (payload is null || string.IsNullOrWhiteSpace(payload.Repo))
            return false;

        string jsonBody = JsonSerializer.Serialize(payload, s_jsonOptions);
        try
        {
            using var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            using var request = new HttpRequestMessage(HttpMethod.Post, BenchmarkEndpoint)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            request.Headers.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
            if (!string.IsNullOrWhiteSpace(accessToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Trim());

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LauncherLog.Write("telemetry", $"benchmark:{payload.Repo.Trim()} failed HTTP {(int)response.StatusCode}");
                return false;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"benchmark:{payload.Repo.Trim()} skipped: {error.GetType().Name}");
            return false;
        }
    }

    internal static async Task<bool> UpdateStarScoutConsentAsync(bool consented, string? accessToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return false;

        string jsonBody = JsonSerializer.Serialize(new { consented }, s_jsonOptions);
        try
        {
            using var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            using var request = new HttpRequestMessage(HttpMethod.Post, ConsentEndpoint)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            request.Headers.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Trim());
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LauncherLog.Write("telemetry", $"consent({consented}) failed HTTP {(int)response.StatusCode}");
                return false;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"consent({consented}) skipped: {error.GetType().Name}");
            return false;
        }
    }

    internal static async Task<int> FetchStarScoutCountAsync(CancellationToken ct = default)
    {
        try
        {
            using var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            using var request = new HttpRequestMessage(HttpMethod.Get, StatsSummaryEndpoint);
            request.Headers.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return 0;

            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
                return 0;

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return 0;

            if (root.TryGetProperty("totals", out var totals) && totals.ValueKind == JsonValueKind.Object)
            {
                if (totals.TryGetProperty("starScouts", out var sc) && sc.ValueKind == JsonValueKind.Number && sc.TryGetInt32(out int starScouts) && starScouts > 0)
                    return starScouts;
                if (totals.TryGetProperty("devices", out var dev) && dev.ValueKind == JsonValueKind.Number && dev.TryGetInt32(out int devices) && devices > 0)
                    return devices;
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private static bool ParseStarScoutGranted(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (root.TryGetProperty("starScoutGranted", out var direct) && direct.ValueKind == JsonValueKind.True)
                return true;
            if (root.TryGetProperty("starScout", out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                if (nested.TryGetProperty("granted", out var g) && g.ValueKind == JsonValueKind.True)
                    return true;
                if (nested.TryGetProperty("alreadyGranted", out var ag) && ag.ValueKind == JsonValueKind.True)
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static async Task PostQuietlyAsync(string url, string jsonBody, string label, string? accessToken, CancellationToken cancellation)
    {
        try
        {
            using var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };
            request.Headers.UserAgent.ParseAdd($"LauncherVI/{LauncherBuildInfo.DisplayVersion}");
            if (!string.IsNullOrWhiteSpace(accessToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Trim());
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                LauncherLog.Write("telemetry", $"{label} failed HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on shutdown.
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"{label} skipped: {error.GetType().Name}");
        }
    }
}
