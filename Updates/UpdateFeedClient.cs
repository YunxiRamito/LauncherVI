using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace LauncherVI.Updates;

public sealed record UpdateFeedProbeResult(Uri FeedUri, string SourceLabel, bool Reachable, long LatencyMs, string? Error = null);

public sealed class UpdateRelease
{
    internal UpdateRelease(string version, string comparableVersion, string channel, string packageFile, Uri feedUri, string runtime, string sha256, long sizeBytes, byte[] envelope, IReadOnlyList<Uri>? rankedFeedUris = null)
        => (Version, ComparableVersion, Channel, PackageFile, FeedUri, Runtime, Sha256, SizeBytes, Envelope, RankedFeedUris)
            = (version, comparableVersion, channel, packageFile, feedUri, runtime, sha256, sizeBytes, envelope, rankedFeedUris ?? [feedUri]);

    /// <summary>清单里写的版本原文（四段版本或 0.1.0-alpha.1 这样的发布标签）。</summary>
    public string Version { get; }

    /// <summary>用于「谁更新」比较的四段版本，由 <see cref="Version"/> 归一化得到。</summary>
    internal string ComparableVersion { get; }

    public string Channel { get; }
    public string PackageFile { get; }
    public Uri FeedUri { get; }

    /// <summary>本次测速或手动指定的候选源顺序。</summary>
    public IReadOnlyList<Uri> RankedFeedUris { get; }
    internal IReadOnlySet<Uri>? ReachableFeeds { get; init; }

    /// <summary>
    /// 这份包假设安装目录里有哪一套运行时（见 <see cref="UpdateRuntimeIdentity"/>）。
    /// 自更新 zip 不带运行时，所以覆盖之前必须和本机的指纹对上，否则会得到一个起不来的安装。
    /// </summary>
    public string Runtime { get; }

    public string Sha256 { get; }
    public long SizeBytes { get; }
    internal byte[] Envelope { get; }
    public byte[] ExportSignedManifest() => (byte[])Envelope.Clone();

    // Current update envelopes describe complete application packages. Font
    // patch metadata is intentionally absent until a separately signed patch
    // schema is published, so a complete package is always safe to apply.
    public bool HasRequiredFonts(string installDirectory) => true;
}

public sealed partial class UpdateFeedClient : IDisposable
{
    private const int ProbeMaxTimeoutMs = 3500;
    private const int ProbeFastGraceMs = 600;
    private const int MaxGitHubRedirects = 4;
    private const string BridgeVersion = "1.2.1.0";
    private const string PreviewFloor = "1.9.0.0";
    private const string V2Floor = "2.0.0.0";
    internal const string DirectEdgeIpHost = "156.233.227.16";
    private static readonly byte[] DirectEdgeIpSpkiSha256 =
        Convert.FromHexString("2BC23E5A19C5024620534C0727986E3807CAD54C21E803572720FD9112B31FE2");

    private readonly string _trustedRsaPublicKeyPem;
    private readonly string _expectedChannel;
    private readonly Uri[] _feedUris;
    private HttpClient _http = CreateDefaultHttpClient();

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        handler.SslOptions.RemoteCertificateValidationCallback = ValidatePinnedEdgeCertificate;
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static bool ValidatePinnedEdgeCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        if (sslPolicyErrors == SslPolicyErrors.None)
            return true;
        if (sender is SslStream ssl &&
            string.Equals(ssl.TargetHostName, DirectEdgeIpHost, StringComparison.OrdinalIgnoreCase) &&
            certificate is not null)
        {
            byte[] spki;
            if (certificate is X509Certificate2 cert2)
                spki = cert2.PublicKey.ExportSubjectPublicKeyInfo();
            else
            {
                using var temp = new X509Certificate2(certificate);
                spki = temp.PublicKey.ExportSubjectPublicKeyInfo();
            }
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(spki), DirectEdgeIpSpkiSha256);
        }
        return false;
    }

    /// <summary>最近一次 <see cref="CheckAsync"/> 的并发测速结果（已按延迟排序）；关闭自动测速时为空。</summary>
    public IReadOnlyList<UpdateFeedProbeResult> LastProbeResults { get; private set; } = [];

    /// <summary>最近一次 <see cref="CheckAsync"/> 实际返回有效签名清单的源。</summary>
    public Uri? LastActiveFeedUri { get; private set; }

    /// <summary>最近一次 <see cref="DownloadVerifiedAsync"/> 实际交付校验通过压缩包的源。</summary>
    public Uri? LastDownloadFeedUri { get; private set; }

    /// <summary>仅同一网络会话内的自动下载使用近期实测结果。未指定时不共享记录。</summary>
    public CancellationToken NetworkSession { get; init; }
    public Action<string>? TransferLog { get; init; }

    private static readonly ConcurrentDictionary<Uri, (CancellationToken Session, long At, long BytesPerSecond)> RecentTransfers = new();

    private long TransferScore(Uri feed) =>
        NetworkSession.CanBeCanceled && !NetworkSession.IsCancellationRequested &&
        RecentTransfers.TryGetValue(feed, out var sample) && sample.Session == NetworkSession &&
        Stopwatch.GetElapsedTime(sample.At) < TimeSpan.FromMinutes(10) ? sample.BytesPerSecond : 0;

    public UpdateFeedClient() : this(UpdateTrustConfiguration.Compiled, null) { }

    // Each user-triggered operation owns this immutable, scope-selected handler until it completes.
    public UpdateFeedClient(HttpMessageHandler handler) : this(UpdateTrustConfiguration.Compiled, handler ?? throw new ArgumentNullException(nameof(handler))) { }

    internal UpdateFeedClient(HttpMessageHandler handler, string publicKeyPem, string channel, IEnumerable<Uri> feeds)
        : this(UpdateTrustConfiguration.ForTesting(publicKeyPem, feeds, channel), handler, channel) { }

    internal UpdateFeedClient(UpdateTrustConfiguration trust, HttpMessageHandler? handler = null, string? channel = null)
    {
        _trustedRsaPublicKeyPem = trust.ManifestPublicKeyPem;
        _expectedChannel = channel ?? trust.Channel;
        if (!StringComparer.Ordinal.Equals(_expectedChannel, trust.Channel)) throw new InvalidDataException("Configured update channel does not match the compiled trust profile.");
        _feedUris = trust.FeedUris.ToArray();
        if (handler is not null)
        {
            _http.Dispose();
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    public static string FormatSourceLabel(Uri feedUri)
    {
        string host = feedUri.Host;
        if (host.Equals("dl.ramirinko.top", StringComparison.OrdinalIgnoreCase)) return "R2";
        if (host.Equals("vi.ramirinko.top", StringComparison.OrdinalIgnoreCase)) return "VI";
        if (host.Equals("vix.ramirinko.top", StringComparison.OrdinalIgnoreCase)) return "VIX";
        if (host.Equals("vi.ramirinko.cc", StringComparison.OrdinalIgnoreCase)) return "VI-CC";
        if (host.Equals(DirectEdgeIpHost, StringComparison.OrdinalIgnoreCase)) return "IP";
        if (host.Equals("ghproxy.net", StringComparison.OrdinalIgnoreCase)) return "ghproxy.net";
        if (host.Equals("gh-proxy.com", StringComparison.OrdinalIgnoreCase)) return "gh-proxy";
        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return "GitHub";
        return host;
    }

    internal static bool IsGitHubReleaseUri(Uri uri) =>
        uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/YunxiRamito/LauncherVI/releases/", StringComparison.Ordinal);

    internal static bool IsGitHubProxyReleaseUri(Uri uri) =>
        uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("gh-proxy.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("ghproxy.net", StringComparison.OrdinalIgnoreCase))
        && uri.AbsolutePath.StartsWith("/https://github.com/YunxiRamito/LauncherVI/releases/", StringComparison.Ordinal);

    internal static bool IsAllowedGitHubRedirectHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    internal static Uri ResolvePackageUri(Uri feedUri, string packageFile) =>
        IsGitHubReleaseUri(feedUri) || IsGitHubProxyReleaseUri(feedUri)
            ? new Uri(feedUri, packageFile)
            : new Uri(feedUri, "packages/" + packageFile);

    public Task<UpdateRelease?> CheckAsync(string installedVersion, CancellationToken cancellationToken = default) =>
        CheckAsync(installedVersion, autoProbe: true, preferredSourceLabel: null, cancellationToken);

    public async Task<UpdateRelease?> CheckAsync(string installedVersion, bool autoProbe,
        string? preferredSourceLabel = null, CancellationToken cancellationToken = default,
        Func<string, bool>? acceptedRelease = null)
    {
        EnsureConfigured();
        if (!UpdateVersion.IsValid(installedVersion)) throw new ArgumentException("Invalid installed version.", nameof(installedVersion));
        LastActiveFeedUri = null;
        Uri[] rankedFeeds;
        if (autoProbe)
        {
            rankedFeeds = await RankFeedsByLatencyAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            LastProbeResults = [];
            rankedFeeds = OrderFeedsByPreference(preferredSourceLabel);
        }

        List<string> errors = [];
        bool trustedResponse = false;
        // Production's historic channel is named "alpha". Never publish previews to it.
        // The v2 lookup is independent of a legacy manifest's availability or expiry.
        bool production = _expectedChannel == "alpha";
        bool bridge = production && UpdateVersion.Compare(installedVersion, BridgeVersion) >= 0;
        var requests = rankedFeeds.Take(bridge ? 2 : 0).Select(feed => (feed, v2: true))
            .Concat(rankedFeeds.Select(feed => (feed, v2: false)));
        foreach (var (feedUri, v2) in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(v2 ? 1250 : 6000));
            try
            {
                // Only the GET path changes. Keep the compiled URI for package lookup and helper verification.
                Uri manifestUri = v2 ? new Uri(feedUri, "manifest-v2.json") : feedUri;
                using HttpResponseMessage response = await GetAsync(manifestUri, deadline.Token).ConfigureAwait(false);
                if (response.Content.Headers.ContentLength is > 262144) throw new InvalidDataException("Update manifest exceeds the size limit.");
                byte[] envelopeBytes = await ReadBoundedAsync(response.Content, 262144, deadline.Token).ConfigureAwait(false);
                UpdateRelease release = VerifyEnvelope(envelopeBytes, _trustedRsaPublicKeyPem, feedUri, rankedFeeds,
                    autoProbe ? LastProbeResults.Where(p => p.Reachable).Select(p => p.FeedUri).Append(feedUri).ToHashSet() : null);
                if (!StringComparer.Ordinal.Equals(release.Channel, _expectedChannel))
                    throw new InvalidDataException("Update feed channel does not match the configured channel.");
                if (v2 && (!UpdateVersion.IsValid(release.Version) ||
                    UpdateVersion.Compare(release.Version, V2Floor) < 0))
                    continue;
                trustedResponse = true;
                LastActiveFeedUri ??= feedUri;
                if (acceptedRelease is not null && !acceptedRelease(release.Version))
                    continue;
                if (!v2 && production && UpdateVersion.Compare(release.ComparableVersion, PreviewFloor) >= 0)
                    continue;
                if (UpdateVersion.Compare(release.ComparableVersion, installedVersion) > 0)
                {
                    LastActiveFeedUri = feedUri;
                    return release;
                }
                // 关闭自动测速时，首选/回退源已返回有效签名清单且本机已是最新，直接结束以免继续等待后续慢源超时。
                if (v2 || !autoProbe)
                    return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { errors.Add($"{FormatSourceLabel(feedUri)}: timed out"); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or CryptographicException or InvalidDataException or FormatException or OverflowException or KeyNotFoundException or InvalidOperationException)
            {
                errors.Add($"{FormatSourceLabel(feedUri)}: {ex.GetType().Name}");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (trustedResponse) return null;
        throw new InvalidOperationException("No trusted update feed could be read. " + string.Join(" | ", errors));
    }

    private Uri[] OrderFeedsByPreference(string? preferredSourceLabel)
    {
        if (string.IsNullOrWhiteSpace(preferredSourceLabel) || _feedUris.Length <= 1)
            return _feedUris;

        string target = preferredSourceLabel.Trim();
        int match = Array.FindIndex(_feedUris, uri => FormatSourceLabel(uri).Equals(target, StringComparison.OrdinalIgnoreCase));
        if (match <= 0)
            return _feedUris;

        Uri[] ordered = new Uri[_feedUris.Length];
        ordered[0] = _feedUris[match];
        int dest = 1;
        for (int i = 0; i < _feedUris.Length; i++)
        {
            if (i != match)
                ordered[dest++] = _feedUris[i];
        }
        return ordered;
    }

    public async Task<string> DownloadVerifiedAsync(UpdateRelease release, string stagingDirectory, CancellationToken cancellationToken = default,
        Action<long, long>? progress = null)
    {
        EnsureConfigured();
        LastDownloadFeedUri = null;
        var reachable = release.ReachableFeeds;
        IReadOnlyList<Uri> rankedOrder = release.RankedFeedUris;
        release = VerifyConfiguredEnvelope(release.Envelope, release.FeedUri);
        cancellationToken.ThrowIfCancellationRequested();
        string staging = Path.GetFullPath(stagingDirectory);
        UpdateInstallTransaction.EnsureNoReparsePoints(staging);
        Directory.CreateDirectory(staging);
        UpdateInstallTransaction.EnsureNoReparsePoints(staging);
        string destination = Path.Combine(staging, $"{Guid.NewGuid():N}-{release.PackageFile}");
        IEnumerable<Uri> orderedFeeds = rankedOrder
            .Prepend(release.FeedUri)
            .Concat(_feedUris)
            .Where(feed => _feedUris.Contains(feed))
            .Distinct();
        // Sort stably within the trusted list. A failed package transfer is a
        // stronger signal than a fast manifest HEAD. Never reorder fixed mode.
        if (reachable is not null)
            orderedFeeds = orderedFeeds.OrderByDescending(reachable.Contains).ThenByDescending(TransferScore);
        Uri[] sources = orderedFeeds.ToArray();
        if (await TryRebuildAsync(release, sources, destination, progress, cancellationToken).ConfigureAwait(false))
            return destination;

        LastDownloadFeedUri = await DownloadArtifactAsync(new(release.PackageFile, release.SizeBytes, release.Sha256),
            sources, destination, progress, cancellationToken).ConfigureAwait(false);
        return destination;
    }

    private readonly record struct Artifact(string PackageFile, long SizeBytes, string Sha256);

    private async Task<Uri> DownloadArtifactAsync(Artifact artifact, IEnumerable<Uri> orderedFeeds, string destination,
        Action<long, long>? progress, CancellationToken cancellationToken)
    {
        string partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        var target = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            131072, FileOptions.Asynchronous | FileOptions.WriteThrough);
        bool moved = false;
        try
        {
            foreach (Uri feed in orderedFeeds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (target.Length >= artifact.SizeBytes) target.SetLength(0);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromMinutes(15));
                try
                {
                    await DownloadFromAsync(artifact, feed, target, deadline.Token, cancellationToken, progress).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { continue; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException) { continue; }
                cancellationToken.ThrowIfCancellationRequested();
                await target.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(partial, destination);
                moved = true;
                return feed;
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("No trusted node delivered the verified update package.");
        }
        finally
        {
            if (!moved)
            {
                try { await target.DisposeAsync().ConfigureAwait(false); }
                finally { DeltaArchive.TryDeleteTemporary(partial); }
            }
        }
    }

    public UpdateRelease VerifyConfiguredEnvelope(ReadOnlySpan<byte> envelope, Uri feedUri)
    {
        EnsureConfigured();
        if (!_feedUris.Contains(feedUri)) throw new ArgumentException("Unknown feed URI.", nameof(feedUri));
        UpdateRelease release = VerifyEnvelope(envelope, _trustedRsaPublicKeyPem, feedUri);
        if (release.Channel != _expectedChannel) throw new InvalidDataException("Wrong update channel.");
        return release;
    }

    private void EnsureConfigured()
    {
        if (_feedUris.Length is < 2 or > 8 || string.IsNullOrEmpty(_trustedRsaPublicKeyPem))
            throw new InvalidOperationException("Self-update is disabled until an approved signing key and trusted production HTTPS feeds are embedded.");
    }

    public Task<string> ApplyZipAsync(UpdateRelease release, string packagePath, string installDirectory, string installedVersion,
        Func<string, CancellationToken, Task<bool>> confirmNewVersionStartedAsync, CancellationToken cancellationToken = default)
    {
        UpdateRelease verified = VerifyConfiguredEnvelope(release.Envelope, release.FeedUri);
        if (UpdateVersion.Compare(verified.ComparableVersion, installedVersion) <= 0)
            throw new InvalidOperationException("Update must be newer than the installed version.");
        return UpdateInstallTransaction.ApplyZipAsync(verified, packagePath, installDirectory, confirmNewVersionStartedAsync, cancellationToken,
            previousVersion: installedVersion);
    }

    /// <summary>
    /// 并发探测所有受信任更新源的延迟并从低到高排序：首个源响应后再给其余源 600ms 宽限窗口以比较真实延迟，
    /// 避免被国内不可达源（如直连 GitHub）拖满 3.5s 超时。不可达源排在末尾留作回退。
    /// </summary>
    private async Task<Uri[]> RankFeedsByLatencyAsync(CancellationToken cancellationToken)
    {
        if (_feedUris.Length <= 1)
            return _feedUris;

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(ProbeMaxTimeoutMs);
        int fastWindowTriggered = 0;

        async Task<(int Index, UpdateFeedProbeResult Result)> ProbeOneAsync(int index, Uri feedUri)
        {
            string label = FormatSourceLabel(feedUri);
            var sw = Stopwatch.StartNew();
            try
            {
                using HttpResponseMessage response = await SendAsync(HttpMethod.Head, feedUri, probeCts.Token, acceptMethodNotAllowed: true)
                    .ConfigureAwait(false);
                sw.Stop();
                if (Interlocked.Exchange(ref fastWindowTriggered, 1) == 0)
                {
                    try { probeCts.CancelAfter(ProbeFastGraceMs); }
                    catch (ObjectDisposedException) { }
                }
                return (index, new UpdateFeedProbeResult(feedUri, label, Reachable: true, LatencyMs: sw.ElapsedMilliseconds));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                return (index, new UpdateFeedProbeResult(feedUri, label, Reachable: false, LatencyMs: sw.ElapsedMilliseconds, Error: "timeout"));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or InvalidDataException)
            {
                sw.Stop();
                return (index, new UpdateFeedProbeResult(feedUri, label, Reachable: false, LatencyMs: sw.ElapsedMilliseconds, Error: ex.GetType().Name));
            }
        }

        var tasks = new Task<(int Index, UpdateFeedProbeResult Result)>[_feedUris.Length];
        for (int i = 0; i < _feedUris.Length; i++)
            tasks[i] = ProbeOneAsync(i, _feedUris[i]);

        (int Index, UpdateFeedProbeResult Result)[] measured = await Task.WhenAll(tasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var ordered = measured
            .OrderByDescending(item => item.Result.Reachable)
            .ThenBy(item => item.Result.Reachable ? item.Result.LatencyMs : long.MaxValue)
            .ThenBy(item => item.Index)
            .ToArray();

        LastProbeResults = ordered.Select(item => item.Result).ToArray();
        return ordered.Select(item => item.Result.FeedUri).ToArray();
    }

    private Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, uri, ct, acceptMethodNotAllowed: false);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, CancellationToken ct, bool acceptMethodNotAllowed, long offset = 0)
    {
        // GitHub 与 gh-proxy 独立测速；换源只由外层按可信列表执行。
        bool proxy = IsGitHubProxyReleaseUri(uri);
        string proxyHost = proxy ? uri.Host : string.Empty;
        bool allowGitHubRedirects = proxy || IsGitHubReleaseUri(uri);
        Uri current = uri;

        for (int hop = 0; hop <= (allowGitHubRedirects ? MaxGitHubRedirects : 0); hop++)
        {
            using var request = new HttpRequestMessage(method, current);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if ((response.StatusCode == HttpStatusCode.OK || offset > 0 && response.StatusCode == HttpStatusCode.PartialContent)
                && response.Content.Headers.ContentEncoding.Count == 0)
                return response;
            if (acceptMethodNotAllowed && response.StatusCode == HttpStatusCode.MethodNotAllowed)
                return response;

            if (allowGitHubRedirects && hop < MaxGitHubRedirects && IsRedirectStatus(response.StatusCode)
                && response.Headers.Location is { } location)
            {
                Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                if (!next.IsAbsoluteUri || next.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(next.UserInfo)
                    || !next.IsDefaultPort || !(IsAllowedGitHubRedirectHost(next.Host)
                        || (proxy && IsGitHubProxyReleaseUri(next) && next.Host.Equals(proxyHost, StringComparison.OrdinalIgnoreCase))))
                    throw new HttpRequestException($"Blocked untrusted redirect target '{next.Host}'.");
                current = next;
                continue;
            }

            response.Dispose();
            throw new HttpRequestException("Unexpected update response status or encoding.", null, response.StatusCode);
        }

        throw new HttpRequestException("Too many redirects while reading update source.");
    }

    private static bool IsRedirectStatus(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private async Task DownloadFromAsync(Artifact release, Uri feed, FileStream target,
        CancellationToken deadline, CancellationToken caller, Action<long, long>? progress)
    {
        var uri = ResolvePackageUri(feed, release.PackageFile);
        while (true)
        {
            long offset = target.Length;
            var started = Stopwatch.GetTimestamp();
            string outcome = "interrupted";
            try
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline);
                idle.CancelAfter(TimeSpan.FromSeconds(45));
                using var response = await SendAsync(HttpMethod.Get, uri, idle.Token, false, offset).ConfigureAwait(false);
                var headers = response.Content.Headers;
                bool resumed = response.StatusCode == HttpStatusCode.PartialContent;
                long start = resumed ? offset : 0;
                if (resumed)
                {
                    var range = headers.ContentRange;
                    if (range is null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
                        range.From != offset || range.To != release.SizeBytes - 1 || range.Length != release.SizeBytes)
                        throw new InvalidDataException("Invalid package range.");
                }
                else if (headers.Contains("Content-Range"))
                    throw new InvalidDataException("Unexpected range on full package.");
                if (headers.ContentLength is long length && length != release.SizeBytes - start)
                    throw new InvalidDataException("Package length does not match the signed manifest.");

                await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                // A server may ignore Range. Consume that same 200 as a fresh
                // package and never append its bytes to the previous prefix.
                if (!resumed && offset > 0) target.SetLength(0);
                target.Position = start;
                await CopyPackageAsync(source, target, release.SizeBytes, idle, deadline, progress).ConfigureAwait(false);
                target.Position = 0;
                byte[] digest = await SHA256.HashDataAsync(target, deadline).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(release.Sha256)))
                    throw new InvalidDataException("Package SHA-256 does not match the signed manifest.");
                caller.ThrowIfCancellationRequested();
                outcome = resumed ? "verified-resumed" : offset > 0 ? "verified-full-restart" : "verified";
                if (NetworkSession.CanBeCanceled && !NetworkSession.IsCancellationRequested && release.SizeBytes - start >= 262144)
                    RecentTransfers[feed] = (NetworkSession, Stopwatch.GetTimestamp(),
                        (long)((release.SizeBytes - start) / Math.Max(.001, Stopwatch.GetElapsedTime(started).TotalSeconds)));
                return;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidDataException)
            {
                outcome = caller.IsCancellationRequested ? "cancelled" : ex switch
                {
                    OperationCanceledException => "timeout",
                    HttpRequestException { StatusCode: { } code } => $"HTTP-{(int)code}",
                    _ => ex.GetType().Name
                };
                caller.ThrowIfCancellationRequested();
                // An invalid combined digest cannot identify the bad contributor.
                // Give this source one standalone attempt, even on the last mirror.
                if (offset > 0 && (ex is InvalidDataException ||
                    ex is HttpRequestException { StatusCode: HttpStatusCode.RequestedRangeNotSatisfiable }))
                {
                    target.SetLength(0);
                    outcome += "-restart";
                    continue;
                }
                if (NetworkSession.CanBeCanceled && !NetworkSession.IsCancellationRequested)
                    RecentTransfers[feed] = (NetworkSession, Stopwatch.GetTimestamp(), -1);
                throw;
            }
            finally
            {
                if (TransferLog is not null)
                {
                    try
                    {
                        TransferLog($"source={FormatSourceLabel(feed)} result={outcome} requestedOffset={offset} " +
                            $"staged={target.Length}/{release.SizeBytes} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
                    }
                    catch (Exception) { /* Diagnostics must not trigger a second download or suppress cancellation. */ }
                }
            }
        }
    }

    private static async Task CopyPackageAsync(Stream source, FileStream target, long signedSize,
        CancellationTokenSource idle, CancellationToken deadline, Action<long, long>? progress)
    {
        byte[] buffer = new byte[131072];
        long lastReported = target.Position;
        long reportStep = Math.Max(1, signedSize / 100);
        progress?.Invoke(lastReported, signedSize);
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            int read = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) break;
            if (target.Position + read > signedSize) throw new InvalidDataException("Package exceeds the signed size.");
            await target.WriteAsync(buffer.AsMemory(0, read), deadline).ConfigureAwait(false);
            if (target.Position == signedSize || target.Position - lastReported >= reportStep)
            {
                lastReported = target.Position;
                progress?.Invoke(lastReported, signedSize);
            }
        }
        if (target.Position != signedSize) throw new EndOfStreamException("Package ended before the signed size.");
        await target.FlushAsync(deadline).ConfigureAwait(false);
    }

    private static UpdateRelease VerifyEnvelope(ReadOnlySpan<byte> envelopeBytes, string publicKeyPem, Uri feedUri,
        IReadOnlyList<Uri>? rankedFeedUris = null, IReadOnlySet<Uri>? reachableFeeds = null)
    {
        using JsonDocument doc = ReadSignedPayload(envelopeBytes, publicKeyPem);
        return ParseRelease(doc.RootElement, envelopeBytes, feedUri, rankedFeedUris, reachableFeeds);
    }

    private static JsonDocument ReadSignedPayload(ReadOnlySpan<byte> envelopeBytes, string publicKeyPem)
    {
        if (envelopeBytes.Length > 262144) throw new InvalidDataException("Update manifest exceeds the size limit.");
        using JsonDocument envelope = JsonDocument.Parse(envelopeBytes.ToArray());
        JsonElement root = envelope.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("payload", out JsonElement payloadElement)
            || !root.TryGetProperty("signature", out JsonElement signatureElement)
            || payloadElement.ValueKind != JsonValueKind.String || signatureElement.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Signed manifest envelope is malformed.");
        byte[] payload = Convert.FromBase64String(payloadElement.GetString()!);
        byte[] signature = Convert.FromBase64String(signatureElement.GetString()!);
        if (Convert.ToBase64String(payload) != payloadElement.GetString() || Convert.ToBase64String(signature) != signatureElement.GetString())
            throw new InvalidDataException("Noncanonical manifest envelope.");
        using RSA rsa = RSA.Create();
        rsa.ImportFromPem(publicKeyPem);
        if (rsa.KeySize < 2048 || !rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException("Update manifest signature is invalid.");
        return JsonDocument.Parse(payload);
    }

    private static UpdateRelease ParseRelease(JsonElement data, ReadOnlySpan<byte> envelopeBytes, Uri feedUri,
        IReadOnlyList<Uri>? rankedFeedUris, IReadOnlySet<Uri>? reachableFeeds)
    {
        string version = RequiredString(data, "version", 64);
        // tools/build-installer.ps1 写进清单的是发布标签（0.1.0-alpha.1），而比较要用四段版本。
        string comparableVersion = ComparableVersionOf(version);
        string channel = RequiredString(data, "channel", 24);
        string packageFile = RequiredString(data, "packageFile", 128);
        // 运行时指纹可以缺（老清单没有这个字段）：缺了就当「不可用于 zip 覆盖」，
        // 由策略层退化成「请用安装包重装」，而不是让整个更新检查报错。
        string runtime = string.Empty;
        if (data.TryGetProperty("runtime", out JsonElement runtimeElement))
        {
            if (runtimeElement.ValueKind != JsonValueKind.String) throw new InvalidDataException("Manifest field 'runtime' must be a string.");
            runtime = runtimeElement.GetString()!;
        }
        string hash = RequiredString(data, "sha256", 64);
        long size = data.GetProperty("sizeBytes").GetInt64();
        string timestamp = RequiredString(data, "publishedAt", 24);
        if (!DateTimeOffset.TryParseExact(timestamp, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out DateTimeOffset published))
            throw new InvalidDataException("Invalid manifest timestamp.");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (data.GetProperty("schema").GetInt32() != 1
            || !System.Text.RegularExpressions.Regex.IsMatch(channel, @"\A[a-z0-9-]{1,24}\z")
            || packageFile != $"LauncherVI-{version}.zip"
            || (runtime.Length != 0 && !System.Text.RegularExpressions.Regex.IsMatch(runtime, @"\Anet=[0-9.]+;winui=[0-9.]+;sdk=[0-9.]+\z"))
            || !System.Text.RegularExpressions.Regex.IsMatch(hash, @"\A[a-f0-9]{64}\z") || size is < 1 or > 2147483648
            || published > now.AddMinutes(10) || published < now.AddDays(-90))
            throw new InvalidDataException("Signed manifest fields are invalid.");
        return new UpdateRelease(version, comparableVersion, channel, packageFile, feedUri, runtime, hash, size, envelopeBytes.ToArray(), rankedFeedUris)
            { ReachableFeeds = reachableFeeds };
    }

    private static string ComparableVersionOf(string version)
    {
        try { return UpdateVersion.Comparable(version); }
        catch (ArgumentException) { throw new InvalidDataException("Signed manifest version is invalid."); }
    }

    private static string RequiredString(JsonElement data, string name, int maxLength)
    {
        if (!data.TryGetProperty(name, out JsonElement property) || property.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Manifest field '{name}' is missing.");
        string value = property.GetString()!;
        if (value.Length is 0 || value.Length > maxLength) throw new InvalidDataException($"Manifest field '{name}' has invalid length.");
        return value;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) != 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException("Update manifest exceeds the size limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public void Dispose() => _http.Dispose();
}

internal static class UpdateInstallTransaction
{
    internal const string LockFileName = ".launchervi-update.lock";
    internal const string ReplacedFileMarker = ".launchervi-replaced-";

    /// <summary>
    /// 覆盖式更新时延后写入的顶层核心二进制：先把 XAML(.xbf)/PRI/资源全部落盘，
    /// 最后再替换核心 DLL 与 EXE，避免中途被外部抢跑启动读到半新半旧的资源树。
    /// </summary>
    private static readonly string[] DeferredCoreEntries =
    [
        "LauncherVI.deps.json",
        "LauncherVI.PluginApi.dll",
        "LauncherVI.Updates.dll",
        "LauncherVI.dll",
        "LauncherVI.exe",
    ];

    /// <summary>
    /// 若同目录的 <see cref="LockFileName"/> 正被 UpdateHelper 独占（覆盖或回滚进行中），
    /// 轮询等待直到锁释放或超时，防止用户在更新写盘中途双击启动读到混合版本文件。
    /// </summary>
    internal static bool WaitForInstallLockRelease(string installDirectory, TimeSpan timeout) =>
        WaitForInstallLockRelease(installDirectory, timeout, out _);

    internal static bool WaitForInstallLockRelease(string installDirectory, TimeSpan timeout, out bool waited)
    {
        waited = false;
        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        string? parent = Directory.GetParent(install)?.FullName;
        if (string.IsNullOrEmpty(parent))
            return true;
        string lockPath = Path.Combine(parent, LockFileName);
        if (!File.Exists(lockPath))
            return true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (!File.Exists(lockPath))
                return true;
            try
            {
                EnsureNoReparsePoints(lockPath);
                using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                waited = true;
                if (sw.Elapsed >= timeout)
                    return false;
                Thread.Sleep(150);
            }
        }
    }

    /// <summary>尝试清理历史热替换留下的 <c>*.launchervi-replaced-*.old</c> 占位文件。</summary>
    internal static void CleanupReplacedArtifacts(string installDirectory, Action<string>? log = null)
    {
        if (!Directory.Exists(installDirectory))
            return;
        try
        {
            EnsureNoReparsePoints(installDirectory);
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            foreach (string stale in Directory.EnumerateFiles(installDirectory, "*" + ReplacedFileMarker + "*.old", options))
            {
                try
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(stale),
                        @"^.+\.launchervi-replaced-[0-9a-f]{32}\.old\z")) continue;
                    EnsureNoReparsePoints(stale);
                    File.Delete(stale);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"Deferred cleanup of '{Path.GetFileName(stale)}': {error.Message}");
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Cleanup scan skipped: {error.Message}");
        }
    }

    /// <summary>
    /// 旧布局留下的目录：新版本不再发布它们，但覆盖式更新不会自动收拾，留着就是几百 MB 的死重量。
    /// （0.2.1.x 及以前把 InfoHost 的整套运行时放在 <c>info-host\</c>。）
    /// </summary>
    private static readonly string[] LegacyRemovedDirectories = ["info-host"];

    internal static async Task<string> ApplyZipAsync(UpdateRelease release, string packagePath, string installDirectory, Func<string, CancellationToken, Task<bool>> confirmNewVersionStartedAsync, CancellationToken cancellationToken, IReadOnlyDictionary<string, byte[]>? preservedFiles = null, Action<string>? log = null, string? previousVersion = null, FileStream? activeInstallLock = null, Func<string, bool>? installationInUse = null)
    {
        ArgumentNullException.ThrowIfNull(confirmNewVersionStartedAsync);
        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        string parent = Directory.GetParent(install)?.FullName ?? throw new InvalidOperationException("Install directory cannot be a volume root.");
        string executable = Path.Combine(install, "LauncherVI.exe");
        EnsureNoReparsePoints(executable);
        if (!File.Exists(executable)) throw new DirectoryNotFoundException("Expected an existing Launcher VI installation.");
        packagePath = Path.GetFullPath(packagePath);
        EnsureNoReparsePoints(packagePath);
        await using var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.Asynchronous);
        if (package.Length != release.SizeBytes || !CryptographicOperations.FixedTimeEquals(
            await SHA256.HashDataAsync(package, cancellationToken), Convert.FromHexString(release.Sha256)))
            throw new InvalidDataException("Staged package no longer matches the trusted manifest.");
        package.Position = 0;
        UpdateHelperStaging.EnsureAvailableSpace(parent, checked(package.Length + UpdateHelperStaging.FreeSpaceReserveBytes));
        string lockPath = Path.Combine(parent, LockFileName);
        EnsureNoReparsePoints(lockPath);
        if (activeInstallLock is not null)
            ValidateActiveInstallLock(activeInstallLock, lockPath);
        if (installationInUse?.Invoke(executable) == true)
            throw new IOException("Launcher VI is still running; update was not applied.");
        using FileStream? ownedInstallLock = activeInstallLock is null
            ? new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
            : null;
        if (UpdateReclamation.PendingExists(install))
            throw new InvalidOperationException("An earlier update still needs recovery or promotion.");
        if (string.IsNullOrWhiteSpace(previousVersion) || !UpdateVersion.IsValid(previousVersion))
            throw new InvalidDataException("A previous version is required for recoverable updates.");
        string staging = Path.Combine(parent, ".launchervi-update-" + Guid.NewGuid().ToString("N"));
        string prepared = Path.Combine(staging, "prepared");
        string backup = Path.Combine(parent, ".launchervi-rollback-" + Guid.NewGuid().ToString("N"));
        UpdateReclamation.Register(install, staging);
        UpdateReclamation.Register(install, backup);
        PendingUpdateRecord? recovery = null;
        bool confirmed = false;
        var journal = new OverlayJournal(install, backup, log: log);
        try
        {
            Directory.CreateDirectory(prepared);
            ExtractSafeZip(package, prepared, cancellationToken);
            if (!File.Exists(Path.Combine(prepared, "LauncherVI.exe"))) throw new InvalidDataException("Update ZIP lacks LauncherVI.exe at its root.");
            if (preservedFiles is not null)
            {
                foreach ((string name, byte[] contents) in preservedFiles)
                {
                    string target = Path.Combine(prepared, name);
                    if (File.Exists(target) || Directory.Exists(target)) throw new InvalidDataException("Update ZIP attempts to replace preserved user settings.");
                    await using var preserved = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough);
                    await preserved.WriteAsync(contents, cancellationToken);
                    await preserved.FlushAsync(cancellationToken);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            // 覆盖式应用：zip 里没有的东西（运行时、SDK、用户拖进来的插件）原地留着。
            // 以前是「整个目录换掉」，那也是 app-only zip 会立刻把运行时删光的原因。
            log?.Invoke($"Applying overlay from staging to '{install}' (backup='{backup}').");
            await journal.ApplyAsync(prepared, cancellationToken, () =>
            {
                Directory.CreateDirectory(backup);
                string[] pruned = LegacyRemovedDirectories.Where(name =>
                    Directory.Exists(Path.Combine(install, name)) && !Directory.Exists(Path.Combine(prepared, name))).ToArray();
                foreach (string name in pruned)
                    UpdateHelperStaging.EnsureNoReparseTree(Path.Combine(install, name));
                var record = new PendingUpdateRecord(1, release.ComparableVersion, UpdateVersion.Comparable(previousVersion),
                    backup, journal.CreatedFiles.ToArray(), pruned, DateTimeOffset.UtcNow.ToString("O"),
                    0, UpdateWatchdog.DefaultMaxCrashBoots, install)
                {
                    RecoveryRequired = true,
                    CreatedFileHashes = journal.CreatedFileHashes,
                    BackupHashes = journal.OverwrittenFiles.ToDictionary(relative => relative,
                        relative => UpdateWatchdog.RecoveryHash(backup, relative), StringComparer.OrdinalIgnoreCase)
                };
                UpdateWatchdog.WritePendingUpdate(install, record);
                recovery = record;
            });
            journal.PruneLegacyDirectories(recovery!.PrunedDirectories, prepared);
            log?.Invoke($"Overlay applied (overwritten={journal.OverwrittenCount}, created={journal.CreatedCount}); confirming new version startup.");
            if (!await confirmNewVersionStartedAsync(install, cancellationToken)) throw new InvalidOperationException("New version did not confirm startup.");
            // The child is live. If this atomic transition fails, keep the recovery point
            // for the next cold start instead of overwriting files underneath the child.
            confirmed = true;
            UpdateWatchdog.WritePendingUpdate(install, recovery with { RecoveryRequired = false });
            UpdateWatchdog.TryClearRollbackState(install);
            CleanupReplacedArtifacts(install, log);
            log?.Invoke("New version confirmed; update transaction committed.");
            return backup;
        }
        catch (Exception failure) when (!confirmed)
        {
            log?.Invoke($"Update transaction failed ({failure.GetType().Name}: {failure.Message}); starting rollback from '{backup}'.");
            try
            {
                journal.Rollback();
                if (recovery is not null) File.Delete(UpdateWatchdog.GetPendingUpdatePath(install));
                UpdateReclamation.Release(install, backup, log);
                log?.Invoke("Rollback completed cleanly.");
            }
            catch (Exception restoreError)
            {
                log?.Invoke($"Rollback encountered unrecoverable error(s): {restoreError}");
                throw new IOException($"Update rollback failed; original files are retained at '{backup}'.", new AggregateException(failure, restoreError));
            }
            throw;
        }
        finally
        {
            UpdateReclamation.Release(install, staging, log);
        }
    }

    /// <summary>
    /// 覆盖式应用的账本：覆盖前把原文件拷进 <c>backup</c>，新建的文件/目录记下来，
    /// 剪掉的旧目录整体移到 <c>backup</c>。任何一步失败都能按这份账本原样退回去。
    /// 只有内容真的不一样的文件会写盘 —— 内容相同的直接跳过，这样运行时的 mtime 不会被无谓刷新。
    /// </summary>
    internal sealed class OverlayJournal(
        string installDirectory,
        string backupDirectory,
        int[]? applyRetryDelaysMs = null,
        int[]? rollbackPass1RetryDelaysMs = null,
        int[]? rollbackPass2RetryDelaysMs = null,
        Action<string>? log = null)
    {
        // 默认重试预算：单文件累计约 5 秒，足以覆盖 child.Kill() 后的内核 SEC_IMAGE 释放或 Windows Defender 短暂扫描锁。
        internal static readonly int[] DefaultApplyRetryDelaysMs = [50, 100, 150, 250, 400, 600, 800, 1000, 1000];
        internal static readonly int[] DefaultRollbackPass1RetryDelaysMs = [50, 100, 200, 400, 750];
        internal static readonly int[] DefaultRollbackPass2RetryDelaysMs = [250, 500, 750, 1000, 1000];

        private readonly string _install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        private readonly string _backup = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupDirectory));
        private readonly int[] _applyRetryDelaysMs = applyRetryDelaysMs ?? DefaultApplyRetryDelaysMs;
        private readonly int[] _rollbackPass1RetryDelaysMs = rollbackPass1RetryDelaysMs ?? DefaultRollbackPass1RetryDelaysMs;
        private readonly int[] _rollbackPass2RetryDelaysMs = rollbackPass2RetryDelaysMs ?? DefaultRollbackPass2RetryDelaysMs;
        private readonly Action<string>? _log = log;
        private readonly List<string> _createdFiles = [];
        private readonly List<string> _createdDirectories = [];
        private readonly List<string> _overwrittenFiles = [];
        private readonly List<string> _prunedDirectories = [];
        // The persistent plan is complete before the first write. In-process rollback must only
        // undo entries this instance actually touched, even if the persistence callback failed.
        private readonly List<string> _appliedCreates = [];
        private readonly List<string> _appliedOverwrites = [];
        private readonly Dictionary<string, string> _createdFileHashes = new(StringComparer.OrdinalIgnoreCase);

        internal int OverwrittenCount => _overwrittenFiles.Count;
        internal int CreatedCount => _createdFiles.Count;
        internal IReadOnlyList<string> CreatedFiles => _createdFiles;
        internal IReadOnlyDictionary<string, string> CreatedFileHashes => _createdFileHashes;
        internal IReadOnlyList<string> OverwrittenFiles => _overwrittenFiles;

        internal async Task ApplyAsync(string prepared, CancellationToken cancellationToken, Action? beforeFirstWrite = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            prepared = Path.GetFullPath(prepared);
            EnsureNoReparsePoints(_install);
            EnsureNoReparsePoints(_backup);
            var plan = new List<(string Relative, string Source, string Target, bool Overwrite)>();
            // 先覆盖 XBF/PRI/资源与子目录文件，最后再替换核心 DLL/EXE，避免覆盖中途被抢跑加载半新半旧 XAML。
            var orderedSources = EnumeratePlainFiles(prepared, cancellationToken)
                .Select(source => ValidateSafeRelativePath(Path.GetRelativePath(prepared, source)))
                .OrderBy(CoreEntryOrder).ThenBy(relative => relative, StringComparer.OrdinalIgnoreCase);
            foreach (string relative in orderedSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string source = Path.Combine(prepared, relative);
                string target = Path.Combine(_install, relative);
                EnsureNoReparsePoints(source);
                EnsureNoReparsePoints(target);
                if (Directory.Exists(target))
                    throw new InvalidDataException("Package entry collides with an existing installation directory.");
                for (string? parent = Path.GetDirectoryName(target);
                     parent is not null && parent.Length >= _install.Length && !Directory.Exists(parent);
                     parent = Path.GetDirectoryName(parent))
                    if (File.Exists(parent))
                        throw new InvalidDataException($"Package directory collides with a file: '{relative}'.");
                bool overwrite = File.Exists(target);
                if (overwrite && await HasSameContentAsync(source, target, cancellationToken).ConfigureAwait(false))
                    continue;
                plan.Add((relative, source, target, overwrite));
                if (!overwrite)
                {
                    await using var input = File.OpenRead(source);
                    _createdFileHashes.Add(relative, Convert.ToHexString(
                        await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false)));
                    _createdFiles.Add(relative);
                }
            }

            // An all-new overlay still needs a durable backup root for pending rollback.
            Directory.CreateDirectory(_backup);
            foreach (var entry in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.Overwrite) continue;
                string preserved = Path.Combine(_backup, entry.Relative);
                EnsureNoReparsePoints(preserved);
                Directory.CreateDirectory(Path.GetDirectoryName(preserved)!);
                await CopyFileWithRetryAsync(entry.Target, preserved, _applyRetryDelaysMs, cancellationToken, _log,
                    $"backup:{entry.Relative}").ConfigureAwait(false);
                _overwrittenFiles.Add(entry.Relative);
            }

            cancellationToken.ThrowIfCancellationRequested();
            beforeFirstWrite?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureNoReparsePoints(entry.Target);
                if (entry.Overwrite)
                {
                    string preserved = Path.Combine(_backup, entry.Relative);
                    EnsureNoReparsePoints(preserved);
                    if (!await HasSameContentAsync(preserved, entry.Target, cancellationToken).ConfigureAwait(false))
                        throw new IOException($"Installation changed after backup: '{entry.Relative}'.");
                }
                else if (File.Exists(entry.Target) || Directory.Exists(entry.Target))
                    throw new IOException($"A new installation path is already occupied: '{entry.Relative}'.");
                CreateDirectoryChain(Path.GetDirectoryName(entry.Target)!);
                await ReplaceFileWithRetryAsync(entry.Source, entry.Target, _applyRetryDelaysMs, cancellationToken,
                    _log, entry.Relative, entry.Overwrite).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        private static IEnumerable<string> EnumeratePlainFiles(string root, CancellationToken token)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out string? directory))
            {
                token.ThrowIfCancellationRequested();
                EnsureNoReparsePoints(directory);
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    FileAttributes attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Update files must not use reparse points.");
                    if ((attributes & FileAttributes.Directory) != 0)
                        pending.Push(path);
                    else
                        yield return path;
                }
            }
        }

        /// <summary>剪掉旧布局留下的目录（整体移到备份目录，回滚时再移回去）。</summary>
        internal void PruneLegacyDirectories(IEnumerable<string> names, string prepared)
        {
            foreach (string name in names)
            {
                ValidateSafeSingleDirectoryName(name);
                string path = Path.Combine(_install, name);
                EnsureNoReparsePoints(path);
                if (!Directory.Exists(path)) continue;
                // 新包里还有这个目录就别剪：那说明它还是当前布局的一部分。
                if (Directory.Exists(Path.Combine(prepared, name))) continue;
                string preserved = Path.Combine(_backup, name);
                EnsureNoReparsePoints(preserved);
                if (Directory.Exists(preserved) || File.Exists(preserved))
                    throw new IOException($"Cannot prune '{name}': its backup path is occupied.");
                UpdateHelperStaging.EnsureNoReparseTree(path);
                Directory.CreateDirectory(_backup);
                Directory.Move(path, preserved);
                _prunedDirectories.Add(name);
            }
        }

        internal void Rollback()
        {
            if (_appliedCreates.Count == 0 && _appliedOverwrites.Count == 0
                && _createdDirectories.Count == 0 && _prunedDirectories.Count == 0)
                return;
            RestoreCore(_install, _backup, _appliedCreates, _prunedDirectories, _rollbackPass1RetryDelaysMs,
                _rollbackPass2RetryDelaysMs, _log, _appliedOverwrites, _createdDirectories, _createdFileHashes);
            _appliedCreates.Clear();
            _appliedOverwrites.Clear();
            _createdDirectories.Clear();
            _prunedDirectories.Clear();
        }

        /// <summary>Old pending records predate the overwritten-file list. Only those records enumerate the backup.</summary>
        internal static void RestoreFromBackup(
            string installDirectory,
            string backupDirectory,
            IReadOnlyList<string> createdFiles,
            IReadOnlyList<string> prunedDirectories,
            int[]? pass1RetryDelaysMs = null,
            int[]? pass2RetryDelaysMs = null,
            Action<string>? log = null,
            IReadOnlyList<string>? overwrittenFiles = null,
            IReadOnlyDictionary<string, string>? createdFileHashes = null)
        {
            string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            string backup = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupDirectory));
            RestoreCore(install, backup, createdFiles, prunedDirectories,
                pass1RetryDelaysMs ?? DefaultRollbackPass1RetryDelaysMs,
                pass2RetryDelaysMs ?? DefaultRollbackPass2RetryDelaysMs,
                log, overwrittenFiles, null, createdFileHashes);
        }

        private static void RestoreCore(string install, string backup, IReadOnlyList<string> createdFiles,
            IReadOnlyList<string> prunedDirectories, int[] pass1, int[] pass2, Action<string>? log,
            IReadOnlyList<string>? overwrittenFiles, IReadOnlyList<string>? createdDirectories,
            IReadOnlyDictionary<string, string>? createdFileHashes)
        {
            EnsureNoReparsePoints(install);
            UpdateHelperStaging.EnsureNoReparseTree(backup);
            var pruned = prunedDirectories.Select(ValidateSafeSingleDirectoryName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool IsPruned(string path) => pruned.Contains(path.Split(Path.DirectorySeparatorChar, 2)[0]);
            var created = createdFiles.Select(ValidateSafeRelativePath).ToArray();
            var overwritten = overwrittenFiles is null
                ? EnumeratePlainFiles(backup, CancellationToken.None).Select(path => Path.GetRelativePath(backup, path))
                    .Where(path => !IsPruned(path)).Select(ValidateSafeRelativePath).ToArray()
                : overwrittenFiles.Select(ValidateSafeRelativePath).ToArray();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string relative in created.Concat(overwritten))
                if (!unique.Add(relative) || IsPruned(relative))
                    throw new InvalidDataException($"Conflicting rollback entries for '{relative}'.");

            var failures = new List<Exception>();
            var emptyDirs = new HashSet<string>(createdDirectories ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (string relative in created)
            {
                string target = Path.Combine(install, relative);
                try
                {
                    DeleteWithRetry(target, relative, pass1, log, createdFileHashes);
                    if (createdDirectories is null)
                    {
                        for (string? dir = Path.GetDirectoryName(target);
                             dir is not null && dir.Length > install.Length; dir = Path.GetDirectoryName(dir))
                            emptyDirs.Add(dir);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failures.Add(new IOException($"Failed to delete newly created file '{relative}'.", error));
                }
            }

            foreach (string directory in emptyDirs.OrderByDescending(path => path.Length))
            {
                try
                {
                    EnsureNoReparsePoints(directory);
                    if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory, recursive: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"Left directory in place during rollback: {error.Message}");
                }
            }

            foreach (string name in pruned)
            {
                string preserved = Path.Combine(backup, name);
                string restored = Path.Combine(install, name);
                try
                {
                    EnsureNoReparsePoints(preserved);
                    EnsureNoReparsePoints(restored);
                    if (File.Exists(preserved) || File.Exists(restored))
                        throw new IOException("A file occupies a pruned directory path.");
                    if (!Directory.Exists(preserved))
                    {
                        if (Directory.Exists(restored)) continue; // Not pruned yet, or already restored.
                        throw new DirectoryNotFoundException("Neither original nor backup directory exists.");
                    }
                    if (Directory.Exists(restored))
                        throw new IOException("Both backup and destination directories exist.");
                    MoveDirectoryWithRetry(preserved, restored, pass1, log, name);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"Rollback failed to restore pruned directory '{name}': {error.Message}");
                    failures.Add(new IOException($"Failed to restore pruned directory '{name}'.", error));
                }
            }

            // Continue after a locked or missing item so all other binaries and resources are restored.
            var deferred = new List<(string Relative, string Preserved, string Target)>();
            foreach (string relative in overwritten)
            {
                string preserved = Path.Combine(backup, relative);
                string target = Path.Combine(install, relative);
                if (!File.Exists(preserved))
                {
                    failures.Add(new IOException($"Missing rollback backup for '{relative}'."));
                    continue;
                }
                try
                {
                    ReplaceFileWithRetrySync(preserved, target, pass1, log, relative, allowRenameFallback: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"Rollback pass 1 deferred '{relative}' ({error.GetType().Name}: {error.Message}).");
                    deferred.Add((relative, preserved, target));
                }
            }
            foreach ((string relative, string preserved, string target) in deferred)
            {
                try
                {
                    ReplaceFileWithRetrySync(preserved, target, pass2, log, relative, allowRenameFallback: true);
                    log?.Invoke($"Rollback pass 2 recovered '{relative}'.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"Rollback pass 2 failed for '{relative}': {error.GetType().Name}: {error.Message}");
                    failures.Add(new IOException($"Failed to restore '{relative}'.", error));
                }
            }

            if (failures.Count > 0)
                throw new AggregateException($"Rollback could not restore {failures.Count} item(s).", failures);
        }

        internal static string ValidateSafeRelativePath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > 1024 || Path.IsPathRooted(raw) || raw.StartsWith('/') || raw.StartsWith('\\')
                || raw.Contains(':') || raw.Contains('\0'))
                throw new InvalidDataException($"Unsafe relative path in pending update record: '{raw}'.");
            string normalized = raw.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string[] segments = normalized.Split(Path.DirectorySeparatorChar);
            if (segments.Any(segment => segment.Length is 0 or > 255 || segment.EndsWith('.') || segment.EndsWith(' ')
                || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException($"Traversal path in pending update record: '{raw}'.");
            return normalized;
        }

        private static string ValidateSafeSingleDirectoryName(string raw)
        {
            if (ValidateSafeRelativePath(raw).Contains(Path.DirectorySeparatorChar))
                throw new InvalidDataException($"Unsafe pruned directory name in pending update record: '{raw}'.");
            return raw;
        }

        private static async Task CopyFileWithRetryAsync(string source, string destination, int[] retryDelaysMs,
            CancellationToken cancellationToken, Action<string>? log, string label)
        {
            for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    EnsureNoReparsePoints(source);
                    EnsureNoReparsePoints(destination);
                    // Publish only a complete, flushed backup. A cancelled copy cannot masquerade
                    // as a recoverable file, or overwrite an existing backup from another transaction.
                    string temp = Path.Combine(Path.GetDirectoryName(destination)!, $".backup-{Guid.NewGuid():N}.tmp");
                    try
                    {
                        await using var input = File.OpenRead(source);
                        await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                            FileShare.None, 131072, FileOptions.Asynchronous))
                        {
                            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                            cancellationToken.ThrowIfCancellationRequested();
                            output.Flush(flushToDisk: true);
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        File.Move(temp, destination, overwrite: false);
                    }
                    finally { TryDeleteFileBestEffort(temp); }
                    if (attempt > 0)
                        log?.Invoke($"Apply recovered '{label}' on retry #{attempt}.");
                    return;
                }
                catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && attempt < retryDelaysMs.Length)
                {
                    int delay = retryDelaysMs[attempt];
                    log?.Invoke($"Apply retry #{attempt + 1} for '{label}' after {delay}ms ({error.GetType().Name}: {error.Message}).");
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task ReplaceFileWithRetryAsync(string source, string target, int[] retryDelaysMs,
            CancellationToken cancellationToken, Action<string>? log, string label, bool overwrite)
        {
            bool touched = false;
            void MarkTouched()
            {
                if (touched) return;
                touched = true;
                (overwrite ? _appliedOverwrites : _appliedCreates).Add(label);
            }
            Exception? lastError = null;
            for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool isLastAttempt = attempt == retryDelaysMs.Length;
                try
                {
                    ReplaceFileOnce(source, target, isLastAttempt, overwrite, MarkTouched);
                    MarkTouched();
                    if (attempt > 0)
                        log?.Invoke($"Apply recovered '{label}' on retry #{attempt}.");
                    return;
                }
                catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && !isLastAttempt)
                {
                    lastError = error;
                    int delay = retryDelaysMs[attempt];
                    log?.Invoke($"Apply retry #{attempt + 1} for '{label}' after {delay}ms ({error.GetType().Name}: {error.Message}).");
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            if (lastError is not null)
                throw lastError;
        }

        private static void ReplaceFileWithRetrySync(string source, string target, int[] retryDelaysMs,
            Action<string>? log, string label, bool allowRenameFallback)
        {
            Exception? lastError = null;
            for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
            {
                bool isLastAttempt = attempt == retryDelaysMs.Length;
                try
                {
                    ReplaceFileOnce(source, target, allowRenameFallback && isLastAttempt);
                    if (attempt > 0)
                        log?.Invoke($"Rollback recovered '{label}' on retry #{attempt}.");
                    return;
                }
                catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && !isLastAttempt)
                {
                    lastError = error;
                    int delay = retryDelaysMs[attempt];
                    log?.Invoke($"Rollback retry #{attempt + 1} for '{label}' after {delay}ms ({error.GetType().Name}: {error.Message}).");
                    if (delay > 0)
                        Thread.Sleep(delay);
                }
            }
            if (lastError is not null)
                throw lastError;
        }

        private static int CoreEntryOrder(string relative)
        {
            for (int i = 0; i < DeferredCoreEntries.Length; i++)
            {
                if (StringComparer.OrdinalIgnoreCase.Equals(relative, DeferredCoreEntries[i]))
                    return i + 1;
            }
            return 0;
        }

        private static void ReplaceFileOnce(string source, string target, bool allowRenameFallback,
            bool overwrite = true, Action? onDisplaced = null)
        {
            EnsureNoReparsePoints(source);
            EnsureNoReparsePoints(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temporary = target + ".launchervi-swap-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, temporary, overwrite: false);
                // Never publish an incomplete temporary file or truncate the existing binary in place.
                try
                {
                    File.Move(temporary, target, overwrite);
                }
                catch (Exception error) when (overwrite && allowRenameFallback && File.Exists(target)
                    && error is IOException or UnauthorizedAccessException)
                {
                    // Some mapped binaries allow renaming but not overwrite. Record the first
                    // mutation immediately so rollback can recover even if both moves below fail.
                    string displaced = target + ReplacedFileMarker + Guid.NewGuid().ToString("N") + ".old";
                    File.Move(target, displaced, overwrite: false);
                    onDisplaced?.Invoke();
                    try
                    {
                        File.Move(temporary, target, overwrite: false);
                    }
                    catch
                    {
                        if (!File.Exists(target))
                            File.Move(displaced, target, overwrite: false);
                        throw;
                    }
                    TryDeleteFileBestEffort(displaced);
                }
            }
            finally
            {
                TryDeleteFileBestEffort(temporary);
            }
        }

        private static void MoveDirectoryWithRetry(string source, string destination, int[] retryDelaysMs,
            Action<string>? log, string label)
        {
            for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
            {
                try
                {
                    EnsureNoReparsePoints(source);
                    EnsureNoReparsePoints(destination);
                    Directory.Move(source, destination);
                    return;
                }
                catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && attempt < retryDelaysMs.Length)
                {
                    int delay = retryDelaysMs[attempt];
                    log?.Invoke($"Rollback retry #{attempt + 1} moving directory '{label}' after {delay}ms ({error.GetType().Name}: {error.Message}).");
                    if (delay > 0)
                        Thread.Sleep(delay);
                }
            }
        }

        private void CreateDirectoryChain(string directory)
        {
            var pending = new Stack<string>();
            for (string? candidate = directory;
                 candidate is not null && !StringComparer.OrdinalIgnoreCase.Equals(candidate, _install) && !Directory.Exists(candidate);
                 candidate = Path.GetDirectoryName(candidate))
                pending.Push(candidate);
            while (pending.Count != 0)
            {
                string created = pending.Pop();
                Directory.CreateDirectory(created);
                _createdDirectories.Add(created);
            }
        }

        private static void DeleteWithRetry(string path, string relative, int[] retryDelaysMs, Action<string>? log,
            IReadOnlyDictionary<string, string>? expectedHashes)
        {
            int maxAttempts = Math.Min(3, retryDelaysMs.Length);
            for (int attempt = 0; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    EnsureNoReparsePoints(path);
                    if (expectedHashes is not null)
                    {
                        using var input = File.OpenRead(path);
                        if (!expectedHashes.TryGetValue(relative, out string? expected)
                            || !StringComparer.OrdinalIgnoreCase.Equals(expected, Convert.ToHexString(SHA256.HashData(input))))
                            throw new IOException($"The new file '{relative}' has changed. Refusing to delete it.");
                    }
                    File.Delete(path);
                    return;
                }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (attempt == maxAttempts)
                    {
                        log?.Invoke($"Rollback could not delete newly created file '{relative}': {error.GetType().Name}: {error.Message}");
                        throw;
                    }
                    int delay = retryDelaysMs[attempt];
                    if (delay > 0)
                        Thread.Sleep(delay);
                }
            }
        }

        private static void TryDeleteFileBestEffort(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        private static async Task<bool> HasSameContentAsync(string first, string second, CancellationToken cancellationToken)
        {
            if (new FileInfo(first).Length != new FileInfo(second).Length) return false;
            try
            {
                await using var firstStream = File.OpenRead(first);
                await using var secondStream = File.OpenRead(second);
                byte[] left = await SHA256.HashDataAsync(firstStream, cancellationToken).ConfigureAwait(false);
                byte[] right = await SHA256.HashDataAsync(secondStream, cancellationToken).ConfigureAwait(false);
                return CryptographicOperations.FixedTimeEquals(left, right);
            }
            catch (IOException) { return false; }
        }
    }

    internal static void EnsureNoReparsePoints(string path)
    {
        for (string? candidate = path; candidate is not null; candidate = Path.GetDirectoryName(candidate))
        {
            try
            {
                if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Update paths must not use reparse points.");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    private static void ValidateActiveInstallLock(FileStream installLock, string lockPath)
    {
        if (!installLock.CanWrite || installLock.SafeFileHandle.IsClosed || installLock.SafeFileHandle.IsInvalid
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(installLock.Name), Path.GetFullPath(lockPath)))
            throw new InvalidOperationException("ApplyZipAsync requires the active installation lock.");
    }

    private static void ExtractSafeZip(Stream package, string destination, CancellationToken ct)
    {
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > 40000) throw new InvalidDataException("Package contains too many entries.");
        long expanded = 0;
        byte[] buffer = new byte[131072];
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string[] segments = entry.FullName.TrimEnd('/').Split('/');
            if (segments.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.Contains('\\') || part.Contains(':') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || System.Text.RegularExpressions.Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:[.]|\z)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                throw new InvalidDataException("Unsafe package entry path.");
            string target = Path.GetFullPath(Path.Combine(destination, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(destination.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Package entry escapes staging directory.");
            if (((entry.ExternalAttributes >> 16) & 0xF000) is not (0 or 0x4000 or 0x8000) || (entry.ExternalAttributes & 0x400) != 0)
                throw new InvalidDataException("Special entries are not allowed in update packages.");
            if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
            expanded = checked(expanded + entry.Length);
            if (expanded > 4294967296) throw new InvalidDataException("Expanded package exceeds 4 GiB.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream source = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long written = 0;
            int read;
            while ((read = source.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                written += read;
                if (written > entry.Length) throw new InvalidDataException("ZIP entry exceeds its declared length.");
                output.Write(buffer, 0, read);
            }
            if (written != entry.Length) throw new InvalidDataException("ZIP entry does not match its declared length.");
        }
    }
}
