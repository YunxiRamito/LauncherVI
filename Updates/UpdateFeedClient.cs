using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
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

    /// <summary>本次测速后按延迟从低到高排出的候选源顺序（用于下载阶段优先从最快源拉包并依次回退）。</summary>
    public IReadOnlyList<Uri> RankedFeedUris { get; }

    /// <summary>
    /// 这份包假设安装目录里有哪一套运行时（见 <see cref="UpdateRuntimeIdentity"/>）。
    /// 自更新 zip 不带运行时，所以覆盖之前必须和本机的指纹对上，否则会得到一个起不来的安装。
    /// </summary>
    public string Runtime { get; }

    public string Sha256 { get; }
    public long SizeBytes { get; }
    internal byte[] Envelope { get; }
    public byte[] ExportSignedManifest() => (byte[])Envelope.Clone();
}

public sealed class UpdateFeedClient : IDisposable
{
    private const int ProbeMaxTimeoutMs = 3500;
    private const int ProbeFastGraceMs = 600;
    private const int MaxGitHubRedirects = 4;

    private readonly string _trustedRsaPublicKeyPem;
    private readonly string _expectedChannel;
    private readonly Uri[] _feedUris;
    private HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>最近一次 <see cref="CheckAsync"/> 的并发测速结果（已按延迟排序）；关闭自动测速时为空。</summary>
    public IReadOnlyList<UpdateFeedProbeResult> LastProbeResults { get; private set; } = [];

    /// <summary>最近一次 <see cref="CheckAsync"/> 实际返回有效签名清单的源。</summary>
    public Uri? LastActiveFeedUri { get; private set; }

    /// <summary>最近一次 <see cref="DownloadVerifiedAsync"/> 实际交付校验通过压缩包的源。</summary>
    public Uri? LastDownloadFeedUri { get; private set; }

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
        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return "GitHub";
        return host;
    }

    internal static bool IsGitHubReleaseUri(Uri uri) =>
        uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith("/YunxiRamito/LauncherVI/releases/", StringComparison.Ordinal);

    internal static bool IsAllowedGitHubRedirectHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    internal static Uri ResolvePackageUri(Uri feedUri, string packageFile) =>
        IsGitHubReleaseUri(feedUri)
            ? new Uri(feedUri, packageFile)
            : new Uri(feedUri, "packages/" + packageFile);

    public Task<UpdateRelease?> CheckAsync(string installedVersion, CancellationToken cancellationToken = default) =>
        CheckAsync(installedVersion, autoProbe: true, preferredSourceLabel: null, cancellationToken);

    public async Task<UpdateRelease?> CheckAsync(string installedVersion, bool autoProbe,
        string? preferredSourceLabel = null, CancellationToken cancellationToken = default)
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
        foreach (Uri feedUri in rankedFeeds)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                using HttpResponseMessage response = await GetAsync(feedUri, deadline.Token).ConfigureAwait(false);
                if (response.Content.Headers.ContentLength is > 262144) throw new InvalidDataException("Update manifest exceeds the size limit.");
                byte[] envelopeBytes = await ReadBoundedAsync(response.Content, 262144, deadline.Token).ConfigureAwait(false);
                UpdateRelease release = VerifyEnvelope(envelopeBytes, _trustedRsaPublicKeyPem, feedUri, rankedFeeds);
                if (!StringComparer.Ordinal.Equals(release.Channel, _expectedChannel))
                    throw new InvalidDataException("Update feed channel does not match the configured channel.");
                trustedResponse = true;
                LastActiveFeedUri ??= feedUri;
                if (UpdateVersion.Compare(release.ComparableVersion, installedVersion) > 0)
                {
                    LastActiveFeedUri = feedUri;
                    return release;
                }
                // 关闭自动测速时，首选/回退源已返回有效签名清单且本机已是最新，直接结束以免继续等待后续慢源超时。
                if (!autoProbe)
                    return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { errors.Add($"{FormatSourceLabel(feedUri)}: timed out"); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or CryptographicException or InvalidDataException or FormatException or KeyNotFoundException or InvalidOperationException)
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
        IReadOnlyList<Uri> rankedOrder = release.RankedFeedUris;
        release = VerifyConfiguredEnvelope(release.Envelope, release.FeedUri);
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
        foreach (Uri feed in orderedFeeds)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            try
            {
                string path = await DownloadFromAsync(release, ResolvePackageUri(feed, release.PackageFile), destination, deadline.Token, progress)
                    .ConfigureAwait(false);
                LastDownloadFeedUri = feed;
                return path;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException) { }
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException("No trusted node delivered the verified update package.");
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
        return UpdateInstallTransaction.ApplyZipAsync(verified, packagePath, installDirectory, confirmNewVersionStartedAsync, cancellationToken);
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

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, CancellationToken ct, bool acceptMethodNotAllowed)
    {
        bool allowGitHubRedirects = IsGitHubReleaseUri(uri);
        Uri current = uri;

        for (int hop = 0; hop <= (allowGitHubRedirects ? MaxGitHubRedirects : 0); hop++)
        {
            using var request = new HttpRequestMessage(method, current);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentEncoding.Count == 0)
                return response;
            if (acceptMethodNotAllowed && response.StatusCode == HttpStatusCode.MethodNotAllowed)
                return response;

            if (allowGitHubRedirects && hop < MaxGitHubRedirects && IsRedirectStatus(response.StatusCode)
                && response.Headers.Location is { } location)
            {
                Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                if (!next.IsAbsoluteUri || next.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(next.UserInfo)
                    || !IsAllowedGitHubRedirectHost(next.Host))
                    throw new HttpRequestException($"Blocked untrusted redirect target '{next.Host}'.");
                current = next;
                continue;
            }

            response.Dispose();
            throw new HttpRequestException("Expected HTTP 200 without redirect or content encoding.");
        }

        throw new HttpRequestException("Too many redirects while reading update source.");
    }

    private static bool IsRedirectStatus(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private async Task<string> DownloadFromAsync(UpdateRelease release, Uri packageUri, string destination, CancellationToken cancellationToken,
        Action<long, long>? progress)
    {
        string partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        bool ownsPartial = false;
        try
        {
            using HttpResponseMessage response = await GetAsync(packageUri, cancellationToken);
            if (response.Content.Headers.ContentLength is long length && length != release.SizeBytes)
                throw new InvalidDataException("Package length does not match the signed manifest.");
            await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.WriteThrough);
            ownsPartial = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[131072];
            long total = 0;
            long lastReported = 0;
            long reportStep = Math.Max(1, release.SizeBytes / 100);
            int read;
            progress?.Invoke(0, release.SizeBytes);
            while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0)
            {
                total += read;
                if (total > release.SizeBytes) throw new InvalidDataException("Package exceeds the signed size.");
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                if (total == release.SizeBytes || total - lastReported >= reportStep)
                {
                    lastReported = total;
                    progress?.Invoke(total, release.SizeBytes);
                }
            }
            await target.FlushAsync(cancellationToken);
            if (total != release.SizeBytes || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(release.Sha256)))
                throw new InvalidDataException("Package SHA-256 does not match the signed manifest.");
            target.Close();
            File.Move(partial, destination);
            return destination;
        }
        finally
        {
            if (ownsPartial) File.Delete(partial);
        }
    }

    private static UpdateRelease VerifyEnvelope(ReadOnlySpan<byte> envelopeBytes, string publicKeyPem, Uri feedUri, IReadOnlyList<Uri>? rankedFeedUris = null)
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
        using JsonDocument doc = JsonDocument.Parse(payload);
        JsonElement data = doc.RootElement;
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
        return new UpdateRelease(version, comparableVersion, channel, packageFile, feedUri, runtime, hash, size, envelopeBytes.ToArray(), rankedFeedUris);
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
    /// <summary>
    /// 旧布局留下的目录：新版本不再发布它们，但覆盖式更新不会自动收拾，留着就是几百 MB 的死重量。
    /// （0.2.1.x 及以前把 InfoHost 的整套运行时放在 <c>info-host\</c>。）
    /// </summary>
    private static readonly string[] LegacyRemovedDirectories = ["info-host"];

    internal static async Task<string> ApplyZipAsync(UpdateRelease release, string packagePath, string installDirectory, Func<string, CancellationToken, Task<bool>> confirmNewVersionStartedAsync, CancellationToken cancellationToken, IReadOnlyDictionary<string, byte[]>? preservedFiles = null)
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
        string lockPath = Path.Combine(parent, ".launchervi-update.lock");
        EnsureNoReparsePoints(lockPath);
        using var installLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string staging = Path.Combine(parent, ".launchervi-update-" + Guid.NewGuid().ToString("N"));
        string prepared = Path.Combine(staging, "prepared");
        string backup = Path.Combine(parent, ".launchervi-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(prepared);
        var journal = new OverlayJournal(install, backup);
        try
        {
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
            await journal.ApplyAsync(prepared, cancellationToken);
            journal.PruneLegacyDirectories(LegacyRemovedDirectories, prepared);
            if (!await confirmNewVersionStartedAsync(install, cancellationToken)) throw new InvalidOperationException("New version did not confirm startup.");
            // 新版本已经确认起来了：旧布局目录的副本没有保留价值 —— 不删的话等于把这 210 MB
            // 从 info-host\ 挪到备份目录，用户还是没省下空间。
            journal.DropPrunedLegacyDirectories();
            return backup;
        }
        catch (Exception failure)
        {
            try { journal.Rollback(); }
            catch (Exception restoreError)
            {
                throw new IOException($"Update rollback failed; original files are retained at '{backup}'.", new AggregateException(failure, restoreError));
            }
            throw;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 覆盖式应用的账本：覆盖前把原文件拷进 <c>backup</c>，新建的文件/目录记下来，
    /// 剪掉的旧目录整体移到 <c>backup</c>。任何一步失败都能按这份账本原样退回去。
    /// 只有内容真的不一样的文件会写盘 —— 内容相同的直接跳过，这样运行时的 mtime 不会被无谓刷新。
    /// </summary>
    internal sealed class OverlayJournal(string installDirectory, string backupDirectory)
    {
        private readonly string _install = installDirectory;
        private readonly string _backup = backupDirectory;
        private readonly string _installPrefix = installDirectory + Path.DirectorySeparatorChar;
        private readonly List<string> _createdFiles = [];
        private readonly List<string> _createdDirectories = [];
        private readonly List<string> _overwrittenFiles = [];
        private readonly List<string> _prunedDirectories = [];

        internal async Task ApplyAsync(string prepared, CancellationToken cancellationToken)
        {
            string preparedPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(prepared)) + Path.DirectorySeparatorChar;
            foreach (string source in Directory.EnumerateFiles(prepared, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = source[preparedPrefix.Length..];
                string target = Path.GetFullPath(Path.Combine(_install, relative));
                if (!target.StartsWith(_installPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Package entry escapes the installation directory.");
                if (Directory.Exists(target))
                    throw new InvalidDataException("Package entry collides with an existing installation directory.");
                EnsureNoReparsePoints(target);
                CreateDirectoryChain(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    if (await HasSameContentAsync(source, target, cancellationToken)) continue;
                    string preserved = Path.Combine(_backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(preserved)!);
                    File.Copy(target, preserved, overwrite: true);
                    _overwrittenFiles.Add(relative);
                }
                else
                {
                    _createdFiles.Add(relative);
                }
                // 先写临时文件再原子替换：中途被打断也不会留下半个 exe。
                string temporary = target + ".launchervi-new";
                File.Copy(source, temporary, overwrite: true);
                File.Move(temporary, target, overwrite: true);
            }
        }

        /// <summary>剪掉旧布局留下的目录（整体移到备份目录，回滚时再移回去）。</summary>
        internal void PruneLegacyDirectories(IEnumerable<string> names, string prepared)
        {
            foreach (string name in names)
            {
                string path = Path.Combine(_install, name);
                if (!Directory.Exists(path)) continue;
                // 新包里还有这个目录就别剪：那说明它还是当前布局的一部分。
                if (Directory.Exists(Path.Combine(prepared, name))) continue;
                string preserved = Path.Combine(_backup, name);
                if (Directory.Exists(preserved)) continue;
                Directory.CreateDirectory(_backup);
                Directory.Move(path, preserved);
                _prunedDirectories.Add(name);
            }
        }

        /// <summary>
        /// 新版本已确认启动后调用：把剪掉的旧布局目录副本删掉。留着它等于把几百 MB 从
        /// <c>info-host\</c> 挪到备份目录，用户一点空间都没省下来。
        /// </summary>
        internal void DropPrunedLegacyDirectories()
        {
            foreach (string name in _prunedDirectories)
            {
                string preserved = Path.Combine(_backup, name);
                try
                {
                    if (Directory.Exists(preserved)) Directory.Delete(preserved, recursive: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // 删不掉就留着（下次运维/用户清理），但不能再参与回滚。
                }
            }
            _prunedDirectories.Clear();
        }

        internal void Rollback()        {
            foreach (string relative in _createdFiles)
                TryDelete(_install, relative);
            foreach (string directory in _createdDirectories.OrderByDescending(path => path.Length))
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            foreach (string name in _prunedDirectories)
            {
                string preserved = Path.Combine(_backup, name);
                string restored = Path.Combine(_install, name);
                if (Directory.Exists(preserved) && !Directory.Exists(restored)) Directory.Move(preserved, restored);
            }
            foreach (string relative in _overwrittenFiles)
            {
                string preserved = Path.Combine(_backup, relative);
                if (File.Exists(preserved)) File.Copy(preserved, Path.Combine(_install, relative), overwrite: true);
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

        private static void TryDelete(string install, string relative)
        {
            try
            {
                string path = Path.Combine(install, relative);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        private static async Task<bool> HasSameContentAsync(string first, string second, CancellationToken cancellationToken)
        {
            if (new FileInfo(first).Length != new FileInfo(second).Length) return false;
            try
            {
                byte[] left = SHA256.HashData(await File.ReadAllBytesAsync(first, cancellationToken));
                byte[] right = SHA256.HashData(await File.ReadAllBytesAsync(second, cancellationToken));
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
