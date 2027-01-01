using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using Microsoft.VisualBasic;

namespace LauncherVI;

internal sealed class LauncherText
{
    /// <summary>
    /// 可以显式挑选的界面语言：(语言代码, 该语言的自称)。
    /// 自称一律写成母语本身，不随当前界面语言翻译 —— 一个看不懂当前界面的人，
    /// 也得能在下拉框里认出自己那一行。
    /// </summary>
    private static readonly (string Code, string Self)[] LanguageChoices =
    [
        ("zh-CN", "简体中文"),
        ("zh-Hant", "繁體中文"),
        ("en", "English"),
        ("ja", "日本語"),
    ];

    private readonly Dictionary<string, Dictionary<string, string>> _strings =
        LauncherData.ReadResource<Dictionary<string, Dictionary<string, string>>>("LauncherVI.Strings");

    private readonly CultureInfo _culture;

    /// <summary>真正在用的文案语言（四种之一），已经按系统区域或设置覆盖解析完。</summary>
    internal string Language { get; private set; }

    /// <summary>设置里存的语言覆盖；空串 = 跟随系统。</summary>
    internal string LanguageOverride { get; private set; }

    internal LauncherText(CultureInfo culture) : this(culture, string.Empty)
    {
    }

    internal LauncherText(CultureInfo culture, string? languageOverride)
    {
        _culture = culture;
        LanguageOverride = NormalizeOverride(languageOverride, _strings);
        Language = LanguageOverride.Length > 0 ? LanguageOverride : DetectLanguage(culture);
    }

    // 系统区域的映射：繁体中文的几种写法归到 zh-Hant，其余按两字母语言名收敛，
    // 认不出的一律当简体中文（词表里 zh-CN 是兜底语言，键最全）。
    private static string DetectLanguage(CultureInfo culture) =>
        culture.Name.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
        culture.Name is "zh-TW" or "zh-HK" or "zh-MO" ? "zh-Hant" : culture.TwoLetterISOLanguageName switch
        {
            "en" => "en",
            "ja" => "ja",
            _ => "zh-CN"
        };

    /// <summary>
    /// 下拉框实际要列出的语言：只有词表里真实存在的那几种。
    /// 用词表而不是这份常量表来判定，以后 <c>launcher-strings.json</c> 少了/多了语言，
    /// 界面跟着变，不会列出一种切过去整页都是键名的语言。
    /// </summary>
    internal IReadOnlyList<(string Code, string Self)> AvailableLanguages() =>
        LanguageChoices.Where(choice => _strings.ContainsKey(choice.Code)).ToArray();

    /// <summary>
    /// 就地换语言。窗口里每一处都持有同一个 <see cref="LauncherText"/> 实例，
    /// 换这个实例的语言而不是换实例，已经拿到引用的面板下一次取文案就是新语言，
    /// 不必把引用逐层换掉（那等于整窗重建）。
    /// </summary>
    /// <returns>语言是否真的变了。</returns>
    internal bool SetLanguage(string? languageOverride)
    {
        string normalized = NormalizeOverride(languageOverride, _strings);
        string language = normalized.Length > 0 ? normalized : DetectLanguage(_culture);
        if (normalized == LanguageOverride && language == Language)
            return false;

        LanguageOverride = normalized;
        Language = language;
        return true;
    }

    /// <summary>
    /// 设置文件里语言值的合法性：认不出的值等同于"跟随系统"。
    /// 手改坏一个语言代码不该让启动器崩，也不该把界面钉在一份不存在的词表上。
    /// </summary>
    internal static string NormalizeLanguage(string? languageOverride)
    {
        if (string.IsNullOrWhiteSpace(languageOverride))
            return string.Empty;

        string trimmed = languageOverride.Trim();
        foreach (var choice in LanguageChoices)
        {
            if (string.Equals(choice.Code, trimmed, StringComparison.OrdinalIgnoreCase))
                return choice.Code;
        }
        return string.Empty;
    }

    // 覆盖值还要再过一道词表：语言代码认得，但这次构建里确实没有它的词条，同样当跟随系统。
    private static string NormalizeOverride(string? languageOverride, Dictionary<string, Dictionary<string, string>> strings)
    {
        string code = NormalizeLanguage(languageOverride);
        return code.Length > 0 && strings.ContainsKey(code) ? code : string.Empty;
    }

    internal string Get(string key) => TranslateChinese(_strings.GetValueOrDefault(Language)?.GetValueOrDefault(key) ??
                                                        _strings["zh-CN"].GetValueOrDefault(key) ?? key);

    internal string Greeting(LauncherGreeting entry) =>
        entry.Translations?.GetValueOrDefault(Language) is { Length: > 0 } value ? value : TranslateChinese(entry.Text);

    // 词表里的 zh-Hant 也可能没写全（缺的键会回落到 zh-CN 的简体文本），所以出词之后
    // 再做一次简→繁映射。
    //
    // 这里**不能**传 LCID 0x0404：那等于要求本机装了"繁体中文"这个区域数据，
    // 没装可选语言包的机器上 StrConv 会直接抛 ArgumentException（"This system does not
    // contain support for the Traditional Chinese locale."）。文案是在界面重建的路径上
    // 逐条取的，一条抛出去就会把整次重建打断（启动时更是直接崩）。不带 LocaleID 走的是
    // 与区域安装无关的简繁映射，任何 Windows 上都能用。
    private string TranslateChinese(string value)
    {
        if (Language != "zh-Hant")
            return value;

        try
        {
            return Strings.StrConv(value, VbStrConv.TraditionalChinese) ?? value;
        }
        catch (ArgumentException)
        {
            // 真碰上转换不了的环境，宁可原样显示，也不能让一条文案把界面重刷弄崩。
            return value;
        }
    }
}

internal sealed record LauncherRepository(string Id, string Name, bool Enabled);

internal sealed record LauncherGreeting(string Id, string Text, Dictionary<string, string>? Translations,
                                        int[] Days, string Start, string End, bool Enabled)
{
    internal bool Matches(DateTime localTime)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(Text) || Days is null)
            return false;

        var day = (int)localTime.DayOfWeek;
        if (Start == "" && End == "")
            return Days.Length == 0 || Days.Contains(day);

        if (!TimeOnly.TryParseExact(Start, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(End, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || start == end)
            return false;

        var time = TimeOnly.FromDateTime(localTime);
        if (start < end)
            return time >= start && time < end && (Days.Length == 0 || Days.Contains(day));

        // After midnight, match against the day the greeting interval began.
        if (time < end)
            day = (day + 6) % 7;
        else if (time < start)
            return false;
        return Days.Length == 0 || Days.Contains(day);
    }
}

internal sealed record LauncherBackground(string Color, string ImageUrl);

internal sealed record LauncherConfiguration(int Version, LauncherRepository[] Repositories, LauncherGreeting[] Greetings,
                                             LauncherBackground Background)
{
    internal static LauncherConfiguration BuiltIn() => LauncherData.ReadResource<LauncherConfiguration>("LauncherVI.DefaultConfig");

    internal static async Task<LauncherConfiguration?> FetchAsync(CancellationToken cancellation)
    {
        var origin = LauncherData.ServiceOrigin("LAUNCHER_CONFIG_ORIGIN", "https://launcher.vi.ramirinko.top");
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        attempt.CancelAfter(TimeSpan.FromSeconds(6));
        var data = await LauncherData.GetPublicAsync(new Uri(origin, "/api/launcher/config"), 384 * 1024, attempt.Token);
        var config = JsonSerializer.Deserialize<LauncherConfiguration>(data, LauncherData.Json);
        return config is { Version: 1, Repositories.Length: <= 200, Greetings.Length: <= 200, Background: not null } ? config : null;
    }
}

internal static class LauncherData
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };
    internal static readonly HttpClient Http = CreateDefaultHttpClient();

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        LauncherConnectionHttp.ConfigurePinnedEdgeTls(handler);
        return new HttpClient(OnlineOperation.Guard(handler));
    }

    internal static T ReadResource<T>(string name)
    {
        using var raw = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException(name);
        // Embedded payloads are gzip-compressed; decompress when the gzip magic is present
        // so both compressed and legacy plain-text resources deserialize identically.
        System.IO.Stream stream = raw;
        System.IO.Compression.GZipStream? decompressed = null;
        if (raw.CanSeek)
        {
            long origin = raw.Position;
            Span<byte> magic = stackalloc byte[2];
            int read = raw.Read(magic);
            raw.Position = origin;
            if (read == 2 && magic[0] == 0x1F && magic[1] == 0x8B)
            {
                decompressed = new System.IO.Compression.GZipStream(raw, System.IO.Compression.CompressionMode.Decompress);
                stream = decompressed;
            }
        }

        try
        {
            return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidOperationException(name);
        }
        finally
        {
            decompressed?.Dispose();
        }
    }

    // Developer overrides are limited to an explicitly ported IPv4 loopback origin.
    internal static Uri ServiceOrigin(string variable, string production)
    {
        var local = Environment.GetEnvironmentVariable(variable);
        return Uri.TryCreate(local, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp &&
               uri.Host == "127.0.0.1" && !uri.IsDefaultPort && uri.Port > 0 &&
               uri.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment | UriComponents.UserInfo, UriFormat.UriEscaped) == "/" &&
               (local == uri.GetLeftPart(UriPartial.Authority) || local == uri.GetLeftPart(UriPartial.Authority) + "/")
            ? uri : new Uri(production);
    }

    internal static async Task<byte[]> GetAsync(Uri uri, int maxBytes, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        return await RequestAsync(request, maxBytes, cancellation).ConfigureAwait(false);
    }

    internal static async Task<byte[]> GetPublicAsync(Uri uri, int maxBytes, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        return await RequestPublicAsync(request, maxBytes, cancellation).ConfigureAwait(false);
    }

    // Explicit opt-in for the anonymous website content/configuration/heartbeat call sites only.
    // Account and OAuth code continue using the original direct, cookie-free client.
    internal static Task<byte[]> RequestPublicAsync(HttpRequestMessage request, int maxBytes, CancellationToken cancellation)
    {
        if (!LauncherConnectionHttp.IsPublicWebsiteRequest(request))
            throw new InvalidOperationException("This request is not eligible for the public website proxy.");

        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        var client = new HttpClient(OnlineOperation.Guard(handler), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        return RequestPublicOwnedAsync(client, request, maxBytes, cancellation);
    }

    private static async Task<byte[]> RequestPublicOwnedAsync(HttpClient client, HttpRequestMessage request, int maxBytes,
        CancellationToken cancellation)
    {
        using (client)
            return await RequestWithClientAsync(client, request, maxBytes, cancellation).ConfigureAwait(false);
    }

    internal static Task<byte[]> RequestAsync(HttpRequestMessage request, int maxBytes, CancellationToken cancellation) =>
        RequestWithClientAsync(Http, request, maxBytes, cancellation);

    internal static Task<byte[]> RequestCheckedAsync(HttpRequestMessage request, int maxBytes,
        CancellationToken cancellation, Action<HttpResponseHeaders> validateHeaders) =>
        RequestWithClientAsync(Http, request, maxBytes, cancellation, validateHeaders);

    private static async Task<byte[]> RequestWithClientAsync(HttpClient client, HttpRequestMessage request, int maxBytes,
        CancellationToken cancellation, Action<HttpResponseHeaders>? validateHeaders = null)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Launcher service request failed.", null, response.StatusCode);
        validateHeaders?.Invoke(response.Headers);
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("Launcher response exceeded the size limit.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) > 0)
        {
            if (bytes.Length + count > maxBytes)
                throw new InvalidDataException("Launcher response exceeded the size limit.");
            bytes.Write(buffer, 0, count);
        }
        return bytes.ToArray();
    }
}
