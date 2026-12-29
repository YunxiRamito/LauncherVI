using System.IO;
using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Lightweight cached fetcher for portwatch-vi.xyz:
/// - /data/community.json + /api/lab/samples (refreshed on configured interval)
/// - /api/live (lightweight 60s poll for live viewer count)
/// Uses <see cref="PluginHttpAccess"/> so it strictly follows the launcher's default network
/// and proxy settings.
/// </summary>
internal sealed class PortWatchClient : IDisposable
{
    private const string BaseUrl = "https://portwatch-vi.xyz";
    private const string SiteStatsUrl = "https://vi.ramirinko.top/api/stats/summary";
    private const string CommunityFile = "community.json";
    private const string SamplesFile = "samples.json";
    private const string SiteStatsFile = "site-stats.json";

    private readonly PluginHttpAccess _http = new();
    private readonly Func<TimeSpan> _refreshInterval;
    private readonly Action _onUpdated;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _fetchGate = new(1, 1);

    private volatile PortWatchSnapshot _snapshot = new();
    private volatile bool _pollingPaused;
    internal void SetPollingPaused(bool paused) => _pollingPaused = paused;
    private DateTimeOffset _lastDataFetch = DateTimeOffset.MinValue;

    public PortWatchClient(Func<TimeSpan> refreshInterval, Action onUpdated)
    {
        _refreshInterval = refreshInterval;
        _onUpdated = onUpdated;
    }

    public PortWatchSnapshot Current => _snapshot;

    private static string CacheDir => Path.Combine(LauncherPaths.DataDir, "portwatch-cache");

    public void Start()
    {
        LoadDiskCache();
        _ = RunLoopAsync(_cts.Token);
    }

    private readonly Dictionary<string, DateTimeOffset> _parseWarnCooldowns = new(StringComparer.Ordinal);
    private static readonly TimeSpan ParseWarnInterval = TimeSpan.FromMinutes(5);

    private void LogParseFailure(string source, Exception error)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_parseWarnCooldowns)
        {
            if (_parseWarnCooldowns.TryGetValue(source, out var last) && now - last < ParseWarnInterval)
                return;
            _parseWarnCooldowns[source] = now;
        }
        LauncherLog.Warn("portwatch", $"解析 {source} 失败：{error.GetType().Name}: {error.Message}");
    }

    private void LoadDiskCache()
    {
        var cached = new PortWatchSnapshot { FromCache = true, SiteStatsFromCache = true, LabSamplesFromCache = true };
        bool any = false;

        if (TryReadCache(CommunityFile, out string comm) && comm.Length > 2)
        {
            try { PortWatchParser.ParseCommunity(comm, cached); any = true; }
            catch (Exception error) { LogParseFailure("cache:community", error); }
        }
        if (TryReadCache(SamplesFile, out string smp) && smp.Length > 2)
        {
            try { PortWatchParser.ParseSamples(smp, cached); any = true; }
            catch (Exception error) { LogParseFailure("cache:samples", error); }
        }
        if (TryReadCache(SiteStatsFile, out string siteStats) && siteStats.Length > 2)
        {
            try { cached.SiteStats = PortWatchParser.ParseSiteStats(siteStats); any |= cached.SiteStats is not null; }
            catch (Exception error) { LogParseFailure("cache:site-stats", error); }
        }

        if (any)
        {
            _snapshot = cached;
            _onUpdated();
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(600), ct).ConfigureAwait(false);
            if (!_pollingPaused) await FetchAllAsync(forceData: true, ct).ConfigureAwait(false);

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!_pollingPaused) await FetchAllAsync(forceData: false, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LauncherLog.Write("widgets", $"PortWatch 后台刷新循环异常：{ex.Message}");
        }
    }

    private async Task FetchAllAsync(bool forceData, CancellationToken ct)
    {
        if (!await _fetchGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        try
        {
            var now = DateTimeOffset.UtcNow;
            bool fetchData = forceData || (now - _lastDataFetch) >= _refreshInterval();

            using var client = _http.CreateClient();
            var next = CloneBase(_snapshot);
            bool changed = false;

            Task<string?> liveTask = FetchTextAsync(client, "/api/live", ct);
            Task<string?>? commTask = fetchData ? FetchTextAsync(client, "/data/community.json", ct) : null;
            Task<string?>? smpTask = fetchData ? FetchTextAsync(client, "/api/lab/samples", ct) : null;
            Task<string?>? siteStatsTask = fetchData ? FetchAbsoluteTextAsync(client, SiteStatsUrl, ct) : null;

            if (commTask is not null && smpTask is not null && siteStatsTask is not null)
                await Task.WhenAll(liveTask, commTask, smpTask, siteStatsTask).ConfigureAwait(false);
            else
                await liveTask.ConfigureAwait(false);

            if (liveTask.Result is { Length: > 2 } liveJson)
            {
                try
                {
                    int? viewers = PortWatchParser.ParseLiveViewers(liveJson);
                    if (viewers.HasValue && viewers != next.LiveViewers)
                    {
                        next.LiveViewers = viewers;
                        changed = true;
                    }
                }
                catch (Exception error) { LogParseFailure("live", error); }
            }

            if (fetchData && commTask is not null && smpTask is not null)
            {
                int okCount = 0;
                next.SiteStatsFromCache = next.SiteStats is not null;
                next.LabSamplesFromCache = next.LabSamples is not null;
                if (commTask.Result is { Length: > 2 } comm)
                {
                    try { PortWatchParser.ParseCommunity(comm, next); SaveCache(CommunityFile, comm); okCount++; }
                    catch (Exception error) { LogParseFailure("community", error); }
                }
                if (smpTask.Result is { Length: > 2 } smp)
                {
                    try
                    {
                        PortWatchParser.ParseSamples(smp, next);
                        next.LabSamplesFromCache = false;
                        SaveCache(SamplesFile, smp);
                        okCount++;
                    }
                    catch (Exception error) { LogParseFailure("samples", error); }
                }
                if (siteStatsTask?.Result is { Length: > 2 } siteStatsJson)
                {
                    try
                    {
                        var parsed = PortWatchParser.ParseSiteStats(siteStatsJson);
                        if (parsed is not null)
                        {
                            next.SiteStats = parsed;
                            next.SiteStatsFromCache = false;
                            SaveCache(SiteStatsFile, siteStatsJson);
                            okCount++;
                        }
                    }
                    catch (Exception error) { LogParseFailure("site-stats", error); }
                }

                if (okCount > 0)
                {
                    _lastDataFetch = now;
                    next.UpdatedAt = now;
                    next.FromCache = false;
                    next.LastError = string.Empty;
                }
                else
                {
                    next.LastError = "offline";
                }
                changed = true;
            }

            if (changed)
            {
                _snapshot = next;
                _onUpdated();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LauncherLog.Write("widgets", $"PortWatch 数据拉取失败：{ex.Message}");
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    private Task<string?> FetchTextAsync(HttpClient client, string path, CancellationToken ct) =>
        FetchAbsoluteTextAsync(client, BaseUrl + path, ct);

    private static async Task<string?> FetchAbsoluteTextAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(12));
            using var response = await client.GetAsync(url, reqCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadCache(string fileName, out string content)
    {
        content = string.Empty;
        try
        {
            string path = Path.Combine(CacheDir, fileName);
            if (!File.Exists(path))
                return false;
            content = File.ReadAllText(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SaveCache(string fileName, string content)
    {
        string? tempPath = null;
        try
        {
            string dir = CacheDir;
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, fileName);
            tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, content);
            File.Move(tempPath, path, overwrite: true);
            tempPath = null;
        }
        catch
        {
        }
        finally
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static PortWatchSnapshot CloneBase(PortWatchSnapshot src) => new()
    {
        UpdatedAt = src.UpdatedAt,
        LiveViewers = src.LiveViewers,
        TotalTesters = src.TotalTesters,
        TotalReports = src.TotalReports,
        TopBuilds = [.. src.TopBuilds],
        AllBuilds = [.. src.AllBuilds],
        LabSamples = src.LabSamples,
        SiteStats = src.SiteStats,
        LastError = src.LastError,
        FromCache = src.FromCache,
        SiteStatsFromCache = src.SiteStatsFromCache,
        LabSamplesFromCache = src.LabSamplesFromCache,
    };

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _fetchGate.Dispose();
    }
}
