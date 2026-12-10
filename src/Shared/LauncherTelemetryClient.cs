using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.Win32;

namespace LauncherVI;

/// <summary>
/// Anonymous, machine-hash deduplicated telemetry client for Launcher VI.
/// Only sends a salted SHA-256 hex digest of the local Windows MachineGuid — never raw hardware IDs or PII.
/// </summary>
internal static class LauncherTelemetryClient
{
    private const string InstallEndpoint = "https://vi.ramirinko.top/api/launcher/telemetry/install";
    private const string RepoDeployEndpoint = "https://vi.ramirinko.top/api/launcher/telemetry/repo-deploy";
    private const string Salt = "LauncherVI.Telemetry.v1:";
    private static readonly Lazy<string> s_machineHash = new(ComputeMachineHash);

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
        return PostQuietlyAsync(InstallEndpoint, payload, "install", cancellation);
    }

    internal static Task ReportRepoDeployAsync(string repositoryId, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(repositoryId))
            return Task.CompletedTask;
        string payload = JsonSerializer.Serialize(new
        {
            machineHash = MachineHash,
            repositoryId = repositoryId.Trim(),
        });
        return PostQuietlyAsync(RepoDeployEndpoint, payload, $"repo-deploy:{repositoryId.Trim()}", cancellation);
    }

    private static async Task PostQuietlyAsync(string url, string jsonBody, string label, CancellationToken cancellation)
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
