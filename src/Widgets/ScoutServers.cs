using System.IO;
using System.Net.Http;
using System.Text.Json;
using static LauncherVI.ScoutDatabase;

namespace LauncherVI;

internal sealed record ScoutOnlineItem(string Key, string Kind, string Version, int Count, double Share);
internal sealed record ScoutOnlineSnapshot(int Total, DateTimeOffset UpdatedAt,
    IReadOnlyList<ScoutOnlineItem> Items, bool FromCache = false);

internal static class ScoutServers
{
    internal const int CollapsedCount = 9;
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);

    // The public endpoint is no-store. Retain only the last chart in this session,
    // flagged as stale on failure, without persisting online counts across launches.
    private static volatile ScoutOnlineSnapshot? _last;

    internal static async Task<ScoutOnlineSnapshot?> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (LauncherOnlineStatus.Current.Mode != OnlineMode.Offline)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, LauncherOnlineStatus.NetworkToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(11));
            var client = LauncherConnectionHttp.GetSharedClient(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            var primary = LauncherData.ServiceOrigin("LAUNCHER_TRAFFIC_ORIGIN", "https://vi.ramirinko.top");
            foreach (var origin in LauncherSiteRoutes.OrderedSiteOrigins(primary))
            {
                if (deadline.IsCancellationRequested) break;
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(4));
                    // Each server already includes the other sites. Never add responses together.
                    using var response = await client.GetAsync(new Uri(origin, "/api/traffic/breakdown"),
                        HttpCompletionOption.ResponseHeadersRead, attempt.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode || (response.Headers.TryGetValues("X-Traffic-Scope", out var scope)
                        && scope.Contains("local", StringComparer.OrdinalIgnoreCase))) continue;
                    string json = await LauncherConnectionHttp.ReadBoundedStringAsync(response.Content, 128 * 1024, attempt.Token).ConfigureAwait(false);
                    if (Parse(json) is not { } snapshot) continue;
                    deadline.Token.ThrowIfCancellationRequested();
                    _last = snapshot;
                    return snapshot;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return _last is { } previous ? previous with { FromCache = true } : null;
    }

    internal static ScoutOnlineSnapshot? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            int total = Count(root, "total", -1);
            var time = Field(root, "updatedAt");
            if (total < 0 || time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out var updated)
                || Field(root, "items").ValueKind != JsonValueKind.Array) return null;

            var items = new List<ScoutOnlineItem>();
            long sum = 0;
            foreach (var row in Rows(root, "items"))
            {
                int count = Count(row, "count");
                if (count == 0) continue;
                sum += count;
                if (sum > total) return null;
                string kind = Text(row, "kind");
                if (kind is not ("main" or "mirror" or "mirror_cc" or "launcher")) return null;
                string version = Text(row, "version");
                if (kind == "launcher" && version.Length == 0) version = "legacy";
                items.Add(new ScoutOnlineItem(Text(row, "key"), kind, version, count, (double)count / total));
            }
            if (sum != total) return null;

            // Match stats-winui.js: keep site rows in the collapsed legend and use
            // the same order for segments, labels and colors after expanding.
            int promote = items.Skip(CollapsedCount).Count(item => item.Kind != "launcher");
            if (promote > 0)
            {
                int keep = CollapsedCount - promote;
                var head = new List<ScoutOnlineItem>();
                var tail = new List<ScoutOnlineItem>();
                foreach (var item in items)
                {
                    if (item.Kind != "launcher" || head.Count < keep) head.Add(item);
                    else tail.Add(item);
                }
                head.AddRange(tail);
                items = head;
            }
            return new ScoutOnlineSnapshot(total, updated, items.AsReadOnly());
        }
        catch (JsonException) { return null; }
    }
}
