using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using LauncherVI.Engine;
using System.Text.Json.Serialization;

namespace LauncherVI;

internal enum LauncherConnectionSource { R2, Cc }
internal enum LauncherSiteSource { ViTop, VixTop, ViCc, IpDirect }
internal enum LauncherProxyMode { Disabled, System, Custom }
internal enum LauncherProxyProtocol { Http, Https, Socks5 }
internal enum LauncherNetworkScope { Download, PublicWebsite }

internal sealed record LauncherConnectionSettings(
    // The saved manual preference only. Automatic routing resolves its own effective route at runtime
    // and never rewrites this value, so turning automatic mode off restores the user's last manual pick.
    LauncherConnectionSource ManualSource = LauncherConnectionSource.R2,
    // 默认自动选择最佳路线：新手不必理解"源"，能连通的那个就是对的；
    // 关掉自动后又回到 ManualSource 这个用户手动值。
    bool AutomaticSource = true,
    // 官网与接口连接源（vi.ramirinko.top / vix.ramirinko.top / vi.ramirinko.cc），同样默认开启自动选优。
    LauncherSiteSource ManualSiteSource = LauncherSiteSource.ViTop,
    bool AutomaticSiteSource = true,
    // 默认系统代理：Windows 里配好的代理自动生效，不会出现"我明明配了代理却还是直连"。
    LauncherProxyMode ProxyMode = LauncherProxyMode.System,
    LauncherProxyProtocol ProxyProtocol = LauncherProxyProtocol.Http,
    string ProxyHost = "127.0.0.1",
    int ProxyPort = 7890,
    bool ProxyDownloads = true,
    bool ProxyWebsite = false)
{
    internal static readonly LauncherConnectionSettings Defaults = new();

    internal LauncherConnectionSettings Normalize() => this with
    {
        ManualSource = Enum.IsDefined(ManualSource) ? ManualSource : Defaults.ManualSource,
        ManualSiteSource = Enum.IsDefined(ManualSiteSource) ? ManualSiteSource : Defaults.ManualSiteSource,
        ProxyMode = Enum.IsDefined(ProxyMode) ? ProxyMode : Defaults.ProxyMode,
        ProxyProtocol = Enum.IsDefined(ProxyProtocol) ? ProxyProtocol : Defaults.ProxyProtocol,
        ProxyHost = TryNormalizeHost(ProxyHost, out string host) ? host : Defaults.ProxyHost,
        ProxyPort = ProxyPort is > 0 and <= 65535 ? ProxyPort : Defaults.ProxyPort,
    };

    internal (LauncherProxyMode Mode, Uri? Address) ProxyFor(LauncherNetworkScope scope)
    {
        if (!(scope == LauncherNetworkScope.Download ? ProxyDownloads : ProxyWebsite) || ProxyMode == LauncherProxyMode.Disabled)
            return (LauncherProxyMode.Disabled, null);
        if (ProxyMode == LauncherProxyMode.System)
            return (LauncherProxyMode.System, null);
        if (ProxyMode != LauncherProxyMode.Custom || ProxyPort is < 1 or > 65535 || !TryNormalizeHost(ProxyHost, out string host))
            return (LauncherProxyMode.Disabled, null);

        string scheme = ProxyProtocol switch
        {
            LauncherProxyProtocol.Https => "https",
            LauncherProxyProtocol.Socks5 => "socks5",
            _ => "http",
        };
        string authority = host.Contains(':') ? $"[{host}]" : host;
        return (LauncherProxyMode.Custom, new Uri($"{scheme}://{authority}:{ProxyPort.ToString(CultureInfo.InvariantCulture)}"));
    }

    internal static bool TryNormalizeHost(string? value, out string host)
    {
        host = string.Empty;
        string raw = value?.Trim() ?? string.Empty;
        if (raw.Length is 0 or > 253)
            return false;
        bool bracketed = raw.StartsWith('[') && raw.EndsWith(']');
        if (raw.StartsWith('[') && !bracketed)
            return false;
        string candidate = bracketed ? raw[1..^1] : raw;
        if (candidate.Contains(':'))
        {
            if (candidate.Contains('%') || !IPAddress.TryParse(candidate, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
                return false;
            host = ip.ToString();
            return true;
        }
        if (bracketed || candidate.Length > 253 || candidate.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.')) ||
            Uri.CheckHostName(candidate) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            return false;
        host = candidate.ToLowerInvariant();
        return true;
    }

    internal static bool TryParsePort(string? value, out int port) =>
        int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;
}

internal static class LauncherConnectionRuntime
{
    private static LauncherConnectionSettings _settings = LauncherConnectionFile.Load();
    internal static LauncherConnectionSettings Settings => Volatile.Read(ref _settings);

    private static IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult> _lastProbeResults =
        new Dictionary<LauncherConnectionSource, LauncherProbeResult>();
    private static bool _hasProbeResults;

    private static readonly object SiteGate = new();
    internal sealed record SiteSnapshot(LauncherSiteRouteDecision Decision,
        IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> Results);
    private static SiteSnapshot _siteRouting = ResolveSiteSnapshot(_settings, new Dictionary<LauncherSiteSource, LauncherProbeResult>());
    private static bool _siteProbeInFlight;

    static LauncherConnectionRuntime()
    {
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            RepositorySpeedMeter.Reset();
            Volatile.Write(ref _lastProbeResults, new Dictionary<LauncherConnectionSource, LauncherProbeResult>());
            Volatile.Write(ref _hasProbeResults, false);
        };
        SyncPreferredSiteHost();
        LauncherOnlineStatus.ObserveSite(SiteRouting);
    }

    internal static IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult> LastProbeResults => Volatile.Read(ref _lastProbeResults);
    internal static bool HasProbeResults => Volatile.Read(ref _hasProbeResults);

    internal static SiteSnapshot SiteRouting => Volatile.Read(ref _siteRouting);
    internal static IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> LastSiteProbeResults => SiteRouting.Results;
    internal static bool HasSiteProbeResults => LastSiteProbeResults.Count != 0;

    // Resolved for this run only: the saved manual preference when automatic routing is off, otherwise the
    // automatic route (favoring unlimited R2 for unmeasured downloads). This is never persisted.
    internal static LauncherRouteDecision RouteDecision => LauncherConnectionRoutes.Resolve(Settings, LastProbeResults);
    internal static LauncherSiteRouteDecision SiteRouteDecision => SiteRouting.Decision;

    internal static bool Apply(LauncherConnectionSettings settings)
    {
        settings = settings.Normalize();
        // In-flight operations keep their old handler and only new requests pick up the change.
        lock (SiteGate)
        {
            var previous = SiteRouting;
            if (Settings.ProxyFor(LauncherNetworkScope.Download) != settings.ProxyFor(LauncherNetworkScope.Download))
                RepositorySpeedMeter.Reset();
            bool sameTransport = Settings.ProxyFor(LauncherNetworkScope.PublicWebsite) == settings.ProxyFor(LauncherNetworkScope.PublicWebsite);
            Volatile.Write(ref _settings, settings);
            SetSiteSnapshot(sameTransport
                ? ResolveSiteSnapshot(settings, previous.Results, previous.Decision)
                : ResolveSiteSnapshot(settings, new Dictionary<LauncherSiteSource, LauncherProbeResult>()));
        }
        Volatile.Write(ref _lastProbeResults, new Dictionary<LauncherConnectionSource, LauncherProbeResult>());
        Volatile.Write(ref _hasProbeResults, false);
        return LauncherConnectionFile.Save(settings);
    }

    internal static void PublishProbeResults(LauncherConnectionSettings measuredSettings,
        IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult> results)
    {
        if (Settings != measuredSettings)
            return; // Discard a measurement completed against a stale proxy configuration.
        Volatile.Write(ref _lastProbeResults, new Dictionary<LauncherConnectionSource, LauncherProbeResult>(results));
        Volatile.Write(ref _hasProbeResults, true);
    }

    internal static bool PublishSiteProbeResults(LauncherConnectionSettings measuredSettings,
        IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> results)
    {
        lock (SiteGate)
        {
            // Cached measurements are retained across unrelated settings edits. Only a fresh
            // round should replace the result reference observed by connection status consumers.
            if (LauncherOnlineStatus.ManualOffline || Settings != measuredSettings || ReferenceEquals(results, LastSiteProbeResults))
                return false;
            SetSiteSnapshot(ResolveSiteSnapshot(measuredSettings,
                new Dictionary<LauncherSiteSource, LauncherProbeResult>(results), SiteRouteDecision));
            return true;
        }
    }

    private static SiteSnapshot ResolveSiteSnapshot(LauncherConnectionSettings settings,
        IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> results, LauncherSiteRouteDecision previous = default)
    {
        var decision = LauncherSiteRoutes.Resolve(settings, results);
        // Enter automatic IP mode only after three transport failures. Once there, an HTTP
        // error is not recovery. Keep the working IP until a hostname validates.
        if (previous is { Automatic: true, EffectiveSource: LauncherSiteSource.IpDirect } &&
            decision is { Automatic: true, Measured: false } &&
            results.TryGetValue(LauncherSiteSource.IpDirect, out var ip) &&
            ip is { State: LauncherProbeState.Reachable, Milliseconds: >= 0 and < int.MaxValue })
            decision = decision with { EffectiveSource = LauncherSiteSource.IpDirect, Measured = true };
        return new(decision, results);
    }

    private static void SetSiteSnapshot(SiteSnapshot snapshot)
    {
        Volatile.Write(ref _siteRouting, snapshot);
        SyncPreferredSiteHost();
        LauncherOnlineStatus.ObserveSite(snapshot);
    }

    // Called from the existing presence heartbeat. Healthy hostnames and manual selections
    // require no additional polling. A failed business request can request a fresh round.
    internal static void EnsureStartupSiteProbe() => _ = RecheckSiteRoutesAsync(CancellationToken.None);

    internal static Task<bool> RecheckSiteRoutesAsync(CancellationToken cancellation, bool force = false) =>
        RecheckSiteRoutesAsync(LauncherSiteRoutes.ProbeAsync, cancellation, force);

    internal static async Task<bool> RecheckSiteRoutesAsync(
        Func<LauncherConnectionSettings, CancellationToken, Task<IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult>>> probe,
        CancellationToken cancellation, bool force = false)
    {
        LauncherConnectionSettings current;
        SiteSnapshot start;
        var network = LauncherOnlineStatus.NetworkToken;
        lock (SiteGate)
        {
            current = Settings;
            start = SiteRouting;
            if (_siteProbeInFlight || cancellation.IsCancellationRequested || network.IsCancellationRequested ||
                (!force && (!current.AutomaticSiteSource ||
                    (start.Decision.Measured && start.Decision.EffectiveSource != LauncherSiteSource.IpDirect))))
                return false;
            _siteProbeInFlight = true;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, network);
            var results = await Task.Run(() => probe(current, linked.Token), linked.Token).ConfigureAwait(false);
            lock (SiteGate)
            {
                // A settings change (including A → B → A) or a completed manual probe wins.
                if (linked.IsCancellationRequested || network != LauncherOnlineStatus.NetworkToken || !ReferenceEquals(start, SiteRouting))
                    return false;
                return PublishSiteProbeResults(current, results);
            }
        }
        catch (Exception)
        {
            // Best effort. Cancellations and unexpected failures never replace the last result.
            return false;
        }
        finally
        {
            lock (SiteGate) _siteProbeInFlight = false;
        }
    }

    private static void SyncPreferredSiteHost()
    {
        var route = LauncherSiteRoutes.Get(SiteRouteDecision.EffectiveSource);
        AppContext.SetData("LauncherVI.PreferredSiteHost", route.SiteOrigin.Host);
    }
}

internal static partial class RepositoryDownloadRoutes
{
    static partial void Configure(ref bool useCc, ref bool automatic, ref Func<HttpMessageHandler>? handler)
    {
        var settings = LauncherConnectionRuntime.Settings;
        var decision = LauncherConnectionRoutes.Resolve(settings, LauncherConnectionRuntime.LastProbeResults);
        useCc = decision.EffectiveSource == LauncherConnectionSource.Cc;
        automatic = decision.Automatic;
        handler = () => OnlineOperation.Guard(LauncherConnectionHttp.CreateDirectHandler());
    }
}

internal static class LauncherConnectionFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new SourceConverter(), new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    // Migrate only the old mirror preference. Preserve unrelated proxy and website settings.
    private sealed class SourceConverter : JsonConverter<LauncherConnectionSource>
    {
        public override LauncherConnectionSource Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && string.Equals(reader.GetString(), "CC", StringComparison.OrdinalIgnoreCase)
                ? LauncherConnectionSource.Cc : LauncherConnectionSource.R2;
        public override void Write(Utf8JsonWriter writer, LauncherConnectionSource value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value == LauncherConnectionSource.Cc ? "CC" : "R2");
    }

    internal static LauncherConnectionSettings Load()
    {
        try
        {
            string readPath = ReadPath();
            using var file = File.OpenRead(readPath);
            if (file.Length > 4096)
                return LauncherConnectionSettings.Defaults;
            return JsonSerializer.Deserialize<LauncherConnectionSettings>(file, Json)?.Normalize() ?? LauncherConnectionSettings.Defaults;
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            return LauncherConnectionSettings.Defaults;
        }
    }

    private static string ReadPath() => LauncherSettingsPaths.ForRead("connection.json",
        Environment.GetEnvironmentVariable("LAUNCHER_CONNECTION_DIR"), FilePath, CanRead);

    internal static bool Save(LauncherConnectionSettings settings)
    {
        string? temporary = null;
        try
        {
            string path = LauncherSettingsPaths.ForWrite("connection.json",
                Environment.GetEnvironmentVariable("LAUNCHER_CONNECTION_DIR"), FilePath, CanRead);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream($"{path}.{Guid.NewGuid():N}.tmp", FileMode.CreateNew))
            {
                temporary = file.Name;
                JsonSerializer.Serialize(file, settings, Json);
            }
            File.Move(temporary!, path, overwrite: true);
            temporary = null;
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            return false;
        }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception error) when (IsFileError(error)) { }
        }
    }

    private static bool CanRead(string path)
    {
        using var file = File.OpenRead(path);
        return file.Length <= 4096
            && JsonSerializer.Deserialize<LauncherConnectionSettings>(file, Json)?.Normalize() is not null;
    }

    private static string FilePath()
    {
        string? directory = Environment.GetEnvironmentVariable("LAUNCHER_CONNECTION_DIR");
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root;
        if (directory is not null && Path.IsPathFullyQualified(directory))
        {
            root = directory;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
                throw new IOException("Local application data is unavailable.");
#if LAUNCHER_PREVIEW
            root = global::LauncherVI.Engine.LauncherPaths.DataDir;
#else
            root = Path.Combine(localAppData, "Ramirinko", "LauncherVI");
#endif
        }
        return Path.Combine(root, "connection.json");
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException;
}
