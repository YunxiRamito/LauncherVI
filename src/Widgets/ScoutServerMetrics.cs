using System.Net.Http;
using System.Text.Json;
using static LauncherVI.ScoutDatabase;

namespace LauncherVI;

internal sealed record ScoutServerMetrics(DateTimeOffset Sampled, double? Cpu, double? Memory, double? MemoryTotal,
    double? Disk, double? DiskTotal, double? Down, double? Up, double? Uploaded, double? Read, double? Write)
{
    internal static async Task<Dictionary<string, ScoutServerMetrics>> LoadAsync(CancellationToken ct)
    {
        if (LauncherOnlineStatus.Current.Mode == OnlineMode.Offline) return [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, LauncherOnlineStatus.NetworkToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        using var client = new HttpClient(OnlineOperation.Guard(handler)) { MaxResponseContentBufferSize = 16384 };
        try
        {
            using var response = await client.GetAsync("https://vi.ramirinko.top/api/servers/metrics", deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return [];
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));
            var result = new Dictionary<string, ScoutServerMetrics>();
            // The edge and the sampler use UTC. The desktop clock can be out of sync.
            var now = response.Headers.Date ?? DateTimeOffset.UtcNow;
            foreach (var row in Rows(doc.RootElement, "servers"))
            {
                string id = Text(row, "id");
                if (id is not ("main" or "mirror" or "mirror_cc") || Number(row, "ts") is not double stamp ||
                    stamp < now.ToUnixTimeSeconds() - 90 || stamp > now.ToUnixTimeSeconds() + 30) continue;
                double? Metric(string key) => Number(row, key) is >= 0 and < 1e20 and double n ? n : null;
                result[id] = new(DateTimeOffset.FromUnixTimeSeconds((long)stamp), Metric("cpu") is <= 100 and double cpu ? cpu : null,
                    Metric("memUsed"), Metric("memTotal"), Metric("diskUsed"), Metric("diskTotal"), Metric("down"),
                    Metric("up"), Metric("tx"), Metric("read"), Metric("write"));
            }
            return result;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException or System.IO.IOException)
        {
            ct.ThrowIfCancellationRequested();
            return [];
        }
    }
}
