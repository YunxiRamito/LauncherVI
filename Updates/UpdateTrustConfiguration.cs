using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI.Updates;

public sealed class UpdateTrustConfiguration
{
    // 渠道不是一个自由字段：每个渠道只认固定形状的 feed 路径。
    // 这样嵌入的信任材料也无法把更新流量指到任意端点，Release 的稳定渠道规则原样保留。
    private static readonly Dictionary<string, Regex> FeedPaths = new(StringComparer.Ordinal)
    {
        ["stable"] = new Regex(@"\A/api/launcher/updates/stable/latest\z", RegexOptions.CultureInvariant),
        ["alpha"] = new Regex(
            @"\A(?:/launcher/manifest(?:-mirror)?\.json|/api/launcher/update/manifest\.json|(?:/https://github\.com)?/YunxiRamito/LauncherVI/releases/latest/download/manifest\.json)\z",
            RegexOptions.CultureInvariant),
    };

    private const int MinFeedCount = 2;
    private const int MaxFeedCount = 8;

    private static readonly Lazy<UpdateTrustConfiguration> Build = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly string _manifestPublicKeyPem;
    private readonly string _channel;
    private readonly Uri[] _feedUris;

    private UpdateTrustConfiguration(string publicKeyPem, string channel, Uri[] feeds)
        => (_manifestPublicKeyPem, _channel, _feedUris) = (publicKeyPem, channel, feeds);

    public static UpdateTrustConfiguration Compiled => Build.Value;
    public bool IsConfigured => _feedUris.Length is >= MinFeedCount and <= MaxFeedCount && _manifestPublicKeyPem.Length != 0;
    public IReadOnlyList<Uri> FeedUris => Array.AsReadOnly((Uri[])_feedUris.Clone());

    /// <summary>信任材料声明的更新渠道。首版 preview 仅支持手动下载安装器。</summary>
    public string Channel => _channel;

    public string StagingProductDirectory => Channel == "preview" ? "LauncherVI-Preview" : "LauncherVI";

    internal string ManifestPublicKeyPem => _manifestPublicKeyPem;

    internal static UpdateTrustConfiguration ForTesting(string publicKeyPem, IEnumerable<Uri> feedUris, string channel = "stable")
        => Validate(publicKeyPem, channel, feedUris);

    private static UpdateTrustConfiguration Load()
    {
        using Stream stream = typeof(UpdateTrustConfiguration).Assembly
            .GetManifestResourceStream("LauncherVI.Updates.Trust.json")
            ?? throw new InvalidOperationException("The release does not contain its compiled update trust resource.");
        if (stream.Length is < 1 or > 32768) throw new InvalidDataException("Compiled update trust resource has an invalid size.");
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        RequireExactProperties(root, "schema", "channel", "manifestPublicKeyPem", "feedUris");
        string channel = root.GetProperty("channel").GetString() ?? string.Empty;
        if (root.GetProperty("schema").GetInt32() != 1 || (channel != "preview" && !FeedPaths.ContainsKey(channel)))
            throw new InvalidDataException("Compiled update trust schema or channel is unsupported.");
        if (root.GetProperty("feedUris").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Compiled feed list is invalid.");
        string publicKey = root.GetProperty("manifestPublicKeyPem").GetString() ?? string.Empty;
        string[] feedValues = root.GetProperty("feedUris").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray();
        if (publicKey.Length == 0 && feedValues.Length == 0) return new UpdateTrustConfiguration(string.Empty, channel, []);
        // Keep preview out of FeedPaths. Even a malformed preview profile must never
        // opt this build into the historical "alpha" (production) endpoints.
        if (channel == "preview")
            throw new InvalidDataException("Preview installs use manual downloads only.");
        if (publicKey.Length == 0 || feedValues.Length is < MinFeedCount or > MaxFeedCount || feedValues.Any(string.IsNullOrEmpty))
            throw new InvalidDataException("Update trust must contain both the public key and between 2 and 8 trusted feeds, or remain fully unconfigured.");
        return Validate(publicKey, channel, feedValues.Select(value => new Uri(value, UriKind.Absolute)));
    }

    private static UpdateTrustConfiguration Validate(string publicKeyPem, string channel, IEnumerable<Uri> feeds)
    {
        Regex feedPath = FeedPath(channel);
        using RSA rsa = RSA.Create();
        rsa.ImportFromPem(publicKeyPem);
        if (rsa.KeySize < 2048) throw new InvalidDataException("Update manifest RSA key must be at least 2048 bits.");
        Uri[] endpoints = feeds.ToArray();
        if (endpoints.Length is < MinFeedCount or > MaxFeedCount || endpoints.Distinct().Count() != endpoints.Length)
            throw new InvalidDataException("Between 2 and 8 distinct trusted update feeds are required.");
        foreach (Uri endpoint in endpoints) ValidateFeedUri(endpoint, feedPath);
        return new UpdateTrustConfiguration(publicKeyPem, channel, endpoints);
    }

    internal static Uri ValidateFeedUri(Uri uri, string channel = "stable") => ValidateFeedUri(uri, FeedPath(channel));

    private static Uri ValidateFeedUri(Uri uri, Regex feedPath)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || !feedPath.IsMatch(uri.AbsolutePath))
            throw new InvalidDataException("Trusted feeds must be the exact HTTPS endpoints of the configured channel.");
        if (uri.AbsolutePath.StartsWith("/YunxiRamito/LauncherVI/releases/", StringComparison.Ordinal)
            && !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GitHub release update feed must use github.com.");
        if (uri.AbsolutePath.StartsWith("/https://github.com/YunxiRamito/LauncherVI/releases/", StringComparison.Ordinal)
            && !string.Equals(uri.Host, "gh-proxy.com", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Host, "ghproxy.net", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GitHub proxy update feed must use an approved GitHub proxy host.");
        return uri;
    }

    private static Regex FeedPath(string channel) =>
        FeedPaths.TryGetValue(channel, out Regex? feedPath)
            ? feedPath
            : throw new InvalidDataException("Unsupported update channel.");

    private static void RequireExactProperties(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Trust resource must be a JSON object.");
        var expected = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
            if (!expected.Remove(property.Name)) throw new InvalidDataException("Trust resource contains unknown or duplicate fields.");
        if (expected.Count != 0) throw new InvalidDataException("Trust resource is missing required fields.");
    }
}
