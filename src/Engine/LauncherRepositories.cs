using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// One downloadable build of a repository version. A version may ship several
/// builds (for example one per GPU vendor); each build is a separate EXE with its
/// own hash, so downloading and installing always work per build.
/// </summary>
internal sealed class RepositoryBuildAsset
{
    internal string AssetId { get; init; } = string.Empty;
    internal Uri? PublicR2Url { get; init; }
    internal Uri? GitHubRelease { get; init; }
    internal string FileName { get; init; } = string.Empty;
    internal long SizeBytes { get; init; }
    internal string Sha256 { get; init; } = string.Empty;

    /// <summary>version.json 声明的入口文件名；启动与预编译都用它定位 exe。</summary>
    internal string EntryPoint { get; init; } = string.Empty;

    /// <summary>目录接口里的相对存储路径，仅供日志与排查使用。</summary>
    internal string StoragePath { get; init; } = string.Empty;

    internal string ConfigFile { get; init; } = string.Empty;

    internal bool IsUsable => AssetId.Length > 0 && FileName.Length > 0 && SizeBytes > 0;
}

internal sealed class RepositoryBuild
{
    internal string Id { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyList<string> Vendors { get; init; } = [];
    internal IReadOnlyList<string> Architectures { get; init; } = [];
    internal IReadOnlyList<string> Models { get; init; } = [];
    internal IReadOnlyList<string> Requires { get; init; } = [];
    internal RepositoryBuildAsset Asset { get; init; } = new();

    internal string Label(string locale)
    {
        foreach (string key in new[] { locale, "zh-CN", "en", "ja", "zh-TW" })
            if (Labels.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return Id;
    }

    /// <summary>Empty compatibility lists mean "no restriction", not "probed and matched".</summary>
    internal bool IsUnrestricted => Vendors.Count == 0 && Architectures.Count == 0 && Models.Count == 0;
}

internal sealed class RepositoryVersion
{
    /// <summary>内部版本标识（形如 <c>20261206_3</c>）：目录名、安装记录、比较全用它，别改。</summary>
    internal string Name { get; init; } = string.Empty;

    /// <summary>
    /// 给人看的版本标签（<c>v0.7.0</c> / <c>amd-4.5.1</c> 这种）。
    /// 目录里没写就退回 <see cref="Name"/>，界面只用这个属性，别拿 Name 当显示名。
    /// </summary>
    internal string Label { get; init; } = string.Empty;

    internal string DisplayName => Label.Length > 0 ? Label : Name;

    internal RepositoryLaunchRequirement Requirement { get; init; } = RepositoryLaunchRequirement.Legacy;
    internal string MinLauncherVersion => Requirement.Minimum;
    internal bool IsLauncherCompatible => Requirement.Allowed;
    internal bool AllowsAdapterPrecompile => ShaderCache.Supported && Requirement.AllowsLegacyFallback;
    internal string LauncherRequirementLabel(string language) => Requirement.Label(language);

    /// <summary>
    /// 线上目录已经没有这个版本（被保留策略裁掉 / 仓库下架 / 目录不可用），契约来自本机快照
    /// （见 <see cref="LauncherRepositoryContractCache"/>）。只能用来启动已装的构建：不提供下载，也不参与更新判定。
    /// </summary>
    internal bool Retired { get; set; }

    // 保留解析时的原始节点引用，登记时仅复制所选版本，未知契约字段也能原样保存。
    internal (JsonObject Repository, JsonObject Version)? ContractSource { get; init; }

    internal string BuiltAt { get; init; } = string.Empty;

    /// <summary>版本更新日志/构建说明（来自 <c>repos.json</c> 的 <c>notes</c> 数组或文本）。</summary>
    internal IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>可选的多语言版本更新日志（<c>notes</c> 为四语对象时填充，缺省为空）。</summary>
    internal IReadOnlyDictionary<string, IReadOnlyList<string>> LocalizedNotes { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>按界面语言取该版本的更新日志，缺译时按 zh-CN → en → ja → zh-TW 回退到通用 <see cref="Notes"/>。</summary>
    internal IReadOnlyList<string> NotesFor(string locale)
    {
        if (LocalizedNotes.Count > 0)
        {
            foreach (string key in new[] { locale, "zh-CN", "zh-Hant", "zh-TW", "en", "ja" })
            {
                if (!string.IsNullOrWhiteSpace(key)
                    && LocalizedNotes.TryGetValue(key, out var list)
                    && list.Count > 0)
                {
                    return list;
                }
            }
            foreach (var list in LocalizedNotes.Values)
            {
                if (list.Count > 0)
                    return list;
            }
        }
        return Notes;
    }

    /// <summary>version.json 声明的可调设置（分辨率、超分、缓存目录…）。</summary>
    internal IReadOnlyList<RepositorySetting> Settings { get; init; } = [];

    /// <summary>首次启动可能需要补的可选文件（DLSS 之类的厂商文件）。</summary>
    internal IReadOnlyList<RepositoryExtra> Extras { get; init; } = [];
    internal bool InvalidRequiredExtras { get; init; }
    /// <summary>version.json 的启动契约；缺失时为空契约（不可用）。</summary>
    internal RepositoryLaunchSpec Launch { get; init; } = new();

    /// <summary>version.json 的着色器缓存契约；缺失时 <see cref="RepositoryShaderCache.Supported"/> 为 false。</summary>
    internal RepositoryShaderCache ShaderCache { get; init; } = new();

    /// <summary>版本级 entryPoint 契约（多构建时每个 build 也会带一份）。</summary>
    internal RepositoryBuildAsset? Executable { get; init; }

    /// <summary>
    /// 可选的专项启动配置档声明（<c>version.json</c> / <c>repos.json</c> 里的 <c>launchProfile</c> 原始 JSON：
    /// 字符串 ID、<c>"none"</c> 或内联配置/增量覆盖对象）；缺失为 null，回落到内置 <c>launch-profiles.json</c> 匹配。
    /// </summary>
    internal string? LaunchProfileJson { get; init; }

    internal IReadOnlyList<RepositoryBuild> Builds { get; init; } = [];

    /// <summary>Old catalogs carry a single <c>executable</c> instead of <c>builds</c>.</summary>
    internal RepositoryBuild? LegacyBuild => Builds.Count == 1 && Builds[0].Id == "default" ? Builds[0] : null;
}

/// <summary>设置项的落地方式：写环境变量，或拼成一个命令行开关。</summary>
internal sealed class RepositorySettingApply
{
    /// <summary><c>environment</c> 或 <c>argument</c>；其它值一律当不支持。</summary>
    internal string Kind { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal string Value { get; init; } = string.Empty;
}

/// <summary>version.json 的 <c>settings[]</c> 条目。</summary>
internal sealed class RepositorySetting
{
    internal string Key { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary><c>select</c> / <c>boolean</c> / <c>integer</c> / <c>path</c>，其它值按原样转发。</summary>
    internal string Type { get; init; } = string.Empty;

    /// <summary>默认值统一转成字符串（布尔 true/false，数值用不变文化）。</summary>
    internal string DefaultValue { get; init; } = string.Empty;

    internal IReadOnlyList<string> Options { get; init; } = [];
    internal double? Min { get; init; }
    internal double? Max { get; init; }
    internal double? Step { get; init; }
    internal RepositorySettingApply Apply { get; init; } = new();
}

/// <summary>version.json 的 <c>launch</c> 契约，字段允许是占位符。</summary>
internal sealed class RepositoryLaunchSpec
{
    internal string WorkingDirectory { get; init; } = string.Empty;
    internal string Executable { get; init; } = string.Empty;
    internal IReadOnlyList<string> Arguments { get; init; } = [];
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    internal bool IsUsable => Executable.Length > 0;
}

/// <summary>version.json 的 <c>shaderCache.precompile</c> 契约。</summary>
internal sealed class RepositoryPrecompileSpec
{
    internal IReadOnlyList<string> Arguments { get; init; } = [];
    internal string WorkingDirectory { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    /// <summary>预编译失败时是否拦住启动；默认 false（仅记 warn 并继续启动游戏）。</summary>
    internal bool RequireBeforeLaunch { get; init; }
}

/// <summary>
/// version.json 的 <c>extras[]</c>：端口需要的可选文件（NVIDIA DLSS / AMD FidelityFX 这类）。
/// <para>
/// 装法有两种，都由契约声明、启动器不认仓库：
/// <list type="number">
/// <item><c>source</c>（后加的那套）：启动器自己下载，走「连接」页的代理 / 镜像 / 续传 / 重试，
/// 按 <c>target</c> 落盘。网络差的机器只有这条路能成。</item>
/// <item><c>command</c>（老契约只有这个）：跑端口自己的下载子命令，例如 <c>get-dlss</c>。
/// 它自己联网，多半不认我们的代理，所以是兜底而不是首选。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class RepositoryExtra
{
    internal string Id { get; init; } = string.Empty;
    internal bool Required { get; init; }
    internal IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Bodies { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Downloading { get; init; } = new Dictionary<string, string>();

    /// <summary>是否属于会改变游戏行为的 Mod（修改器、内容解锁等）；缺省时可由 mods/ 路径推断。</summary>
    internal bool IsMod { get; init; }

    /// <summary>文件要落在哪（占位符展开后是绝对路径）。</summary>
    internal string Target { get; init; } = string.Empty;

    /// <summary>
    /// 这个文件存在就算齐了；空表示不做存在性检查。
    /// 相对 <see cref="Target"/>，在整棵子树里找（端口常把归档解成自己的子目录层级），
    /// 支持 <c>*</c> / <c>?</c> 通配。
    /// </summary>
    internal string Marker { get; init; } = string.Empty;

    /// <summary>下载用的端口子命令，例如 <c>["get-dlss"]</c>；有 <see cref="Source"/> 时只是兜底。</summary>
    internal IReadOnlyList<string> Command { get; init; } = [];

    /// <summary>启动器代下的声明；null 表示老契约，只能靠端口自己的子命令。</summary>
    internal RepositoryExtraSource? Source { get; init; }

    /// <summary>只有这个设置项真的是"要用"时才装（例如 dlss 不为 off、fgType 不为 off）。</summary>
    internal string SettingKey { get; init; } = string.Empty;
    internal IReadOnlyList<string> SkipWhen { get; init; } = [];

    /// <summary>至少得有一条能装的路，否则这条 extras 没有意义。</summary>
    internal bool IsActionable => Source is { IsUsable: true } || Command.Count > 0;
}

/// <summary>
/// <c>extras[].source</c>：启动器代下的声明（纯 schema，不认识任何具体仓库）。
/// <para>
/// <c>kind = "zip"</c>（默认）：下一个归档，只取 <see cref="Entries"/> 里点名的条目；
/// <c>kind = "files"</c>：逐个下 <see cref="Files"/> 里的单文件（适合"官方仓库里几个固定 dll"这种源）。
/// </para>
/// </summary>
internal sealed class RepositoryExtraSource
{
    /// <summary><c>zip</c> 或 <c>files</c>；其它值按 <c>zip</c> 处理。</summary>
    internal string Kind { get; init; } = "zip";

    /// <summary>zip 模式的归档地址（绝对 http(s) URL，可用 <c>{dataDir}</c> 之类占位符）。</summary>
    internal string Url { get; init; } = string.Empty;

    /// <summary>归档登记的字节数；只用于日志与上限判断，缺省 0 = 不检查。</summary>
    internal long SizeBytes { get; init; }

    /// <summary>归档整包的 SHA-256（hex）；空 = 不校验整包。</summary>
    internal string Sha256 { get; init; } = string.Empty;

    /// <summary>
    /// 只取哪些条目：按 zip 内的完整相对路径做通配匹配（<c>*</c> 不跨目录，<c>**</c> 跨）。
    /// 空 = 全部条目。
    /// </summary>
    internal IReadOnlyList<string> Entries { get; init; } = [];

    /// <summary>true（默认）= 保留条目在归档里的相对目录；false = 只取文件名平铺到目标目录。</summary>
    internal bool KeepLayout { get; init; } = true;

    /// <summary>显式指定要去掉的归档内前缀；空 = 自动去掉所有选中条目的共同顶层目录。</summary>
    internal string StripPrefix { get; init; } = string.Empty;

    /// <summary>落盘时在 <c>extras[].target</c> 下面再套一层子目录（例如 <c>Streamline</c>）。</summary>
    internal string Dir { get; init; } = string.Empty;

    /// <summary><c>kind = files</c> 时的单文件清单。</summary>
    internal IReadOnlyList<RepositoryExtraFile> Files { get; init; } = [];

    internal bool IsUsable => Url.Length > 0 || Files.Any(file => file.Url.Length > 0);
}

/// <summary><c>extras[].source.files[]</c>：一个要单独下载的文件。</summary>
internal sealed class RepositoryExtraFile
{
    internal string Url { get; init; } = string.Empty;

    /// <summary>落盘文件名；空 = 取 URL 最后一段。</summary>
    internal string Name { get; init; } = string.Empty;

    /// <summary>在 <c>source.dir</c> 下面再套一层子目录；空 = 直接放。</summary>
    internal string Dir { get; init; } = string.Empty;

    /// <summary>这个文件的 SHA-256（hex）；空 = 不校验。</summary>
    internal string Sha256 { get; init; } = string.Empty;

    /// <summary>登记的文件字节数；只用于日志，缺省 0 = 不检查。</summary>
    internal long SizeBytes { get; init; }

    /// <summary>落盘文件名：声明的 name 优先，否则取 URL 最后一段（去掉查询串）。</summary>
    internal string FileName => Name.Length > 0 ? Name : FileNameOf(Url);

    private static string FileNameOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return string.Empty;
        string name = Path.GetFileName(uri.AbsolutePath);
        return name.Length > 0 ? Uri.UnescapeDataString(name) : string.Empty;
    }
}
/// <summary>version.json 的 <c>shaderCache</c> 契约；<see cref="RepositoryShaderCache.Supported"/> 为 false 时整块不参与。</summary>
internal sealed class RepositoryShaderCache
{
    internal bool Supported { get; init; }
    internal string SettingKey { get; init; } = string.Empty;
    internal string EnvironmentVariable { get; init; } = string.Empty;
    internal string DefaultPath { get; init; } = string.Empty;
    internal RepositoryPrecompileSpec? Precompile { get; init; }
}

internal sealed class RepositoryRecord
{
    internal string Repo { get; init; } = string.Empty;

    /// <summary>
    /// 兼容字段：等于 <see cref="Categories"/> 的第一个。旧代码只看这一个，别再往它上面加逻辑。
    /// </summary>
    internal string Category { get; init; } = string.Empty;

    /// <summary>
    /// 这个仓库适配的所有品牌（Nvidia / AMD / Intel，按这个顺序）。
    ///
    /// 以前只存一个字符串，于是「NVIDIA 和 AMD 都能跑」的仓库只能挑一个标，
    /// 用户看到 AMD 标签就以为 N 卡装不了（或者反过来）。现在目录里的
    /// <c>gpuVendor</c> 仍可能是单值，但 <c>builds[].gpuCompatibility.vendors</c>
    /// 本来就分构建写清楚了，两边并起来才是真实情况。
    /// </summary>
    internal IReadOnlyList<string> Categories { get; init; } = [];

    /// <summary>仅用于仓库列表排序和标记，不提供新的兼容性或安装权限。</summary>
    internal IReadOnlyList<string> RecommendedFor { get; init; } = [];

    internal string Icon { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyList<RepositoryVersion> Versions { get; init; } = [];
    internal RepositoryVersion? LatestCompatible => Versions
        .Where(version => version.IsLauncherCompatible && !version.Retired)
        .OrderBy(version => version, LauncherVersionOrder.NewestFirst).FirstOrDefault();

    /// <summary>仓库级可选专项启动配置档声明（原始 JSON，版本级优先）。</summary>
    internal string? LaunchProfileJson { get; init; }

    internal string Title(string locale) => Pick(Titles, locale) ?? Repo;

    /// <summary>同一个仓库换一份版本列表（其余字段原样带上）。</summary>
    internal RepositoryRecord WithVersions(IReadOnlyList<RepositoryVersion> versions) => new()
    {
        Repo = Repo,
        Category = Category,
        Categories = Categories,
        RecommendedFor = RecommendedFor,
        Icon = Icon,
        Titles = Titles,
        Descriptions = Descriptions,
        Versions = versions,
        LaunchProfileJson = LaunchProfileJson,
    };
    internal string Description(string locale) => Pick(Descriptions, locale) ?? string.Empty;

    private static string? Pick(IReadOnlyDictionary<string, string> map, string locale)
    {
        foreach (string key in new[] { locale, "zh-CN", "en", "ja", "zh-TW" })
            if (map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return null;
    }
}

internal static class RepositoryRecommendations
{
    /// <summary>按目录顺序为每个筛选品牌保留首个可用推荐。未筛选时显示各品牌推荐的并集。</summary>
    internal static IReadOnlySet<string> Select(IEnumerable<RepositoryRecord> visible, IEnumerable<string> selectedBrands)
    {
        var pending = selectedBrands.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (pending.Count == 0)
            pending.UnionWith(RepositoryBuildMatcher.VendorOrder);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in visible)
        {
            foreach (string brand in repo.RecommendedFor)
            {
                if (!pending.Contains(brand) ||
                    (repo.Categories.Count > 0 && !repo.Categories.Contains(brand, StringComparer.OrdinalIgnoreCase)))
                    continue;
                // 与列表的品牌筛选一致。预告、仅剩本地契约、需要新版启动器的构建不能占用推荐位。
                if (!repo.Versions.Any(version => version.IsLauncherCompatible && !version.Retired &&
                        version.Builds.Any(build => build.Asset.IsUsable &&
                            RepositoryBuildMatcher.MatchesSelectedVendors(build, [brand]))))
                    continue;
                selected.Add(repo.Repo);
                pending.Remove(brand);
            }
        }
        return selected;
    }
}

internal sealed class RepositoryCatalog
{
    internal IReadOnlyList<RepositoryRecord> Repositories { get; init; } = [];

    // 仅供桌面仓库列表展示。查找、选版和部署始终只遍历 Repositories。
    internal IReadOnlyList<RepositoryRecord> Previews { get; init; } = [];

    /// <summary>服务端响应头 ETag，用于启动前发送 If-None-Match 轻量对比云端契约。</summary>
    internal string? Etag { get; set; }
    internal Uri? EtagSource { get; set; }

    /// <summary>原始目录 JSON 的 SHA-256，代理省略 ETag 时仍可判断是否发生变更。</summary>
    internal string? ContentHash { get; set; }

    internal IEnumerable<(RepositoryRecord Repo, RepositoryVersion Version, RepositoryBuild Build)> Builds()
    {
        foreach (var repo in Repositories)
            foreach (var version in repo.Versions)
                foreach (var build in version.Builds)
                    yield return (repo, version, build);
    }

    internal RepositoryRecord? Find(string repo) =>
        Repositories.FirstOrDefault(item => string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Tolerant parser for <c>https://api.ramirinko.top/repos</c>. Unknown fields are
    /// ignored, unusable builds are dropped, and a broken entry never hides the rest.
    /// </summary>
    internal static RepositoryCatalog Parse(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"仓库目录不是有效 JSON：{error.Message}", error);
        }

        JsonArray? list = root switch
        {
            JsonArray array => array,
            JsonObject obj when obj["repos"] is JsonArray repos => repos,
            _ => null,
        };
        if (list is null)
            throw new InvalidDataException("仓库目录缺少 repos 数组");

        var repositories = new List<RepositoryRecord>();
        var previews = new List<RepositoryRecord>();
        foreach (JsonNode? node in list)
        {
            if (node is not JsonObject item)
                continue;
            string repo = Text(item["repo"]);
            if (!Regex.IsMatch(repo, @"^[\w.-]+/[\w.-]+$", RegexOptions.CultureInvariant))
                continue;

            // 看原始数组，不能把解析后恰好剩零个版本的损坏契约当成预告。
            if (item.TryGetPropertyValue("previewOnly", out var marker))
            {
                if (marker is not JsonValue value || !value.TryGetValue<bool>(out bool previewOnly))
                    continue;
                if (previewOnly)
                {
                    if (item["versions"] is JsonArray { Count: 0 })
                        previews.Add(new RepositoryRecord
                        {
                            Repo = repo,
                            Icon = Text(item["icon"]),
                            Titles = LocaleMap(item["title"]),
                            Descriptions = LocaleMap(item["description"]),
                        });
                    continue;
                }
            }

            var versions = new List<RepositoryVersion>();
            if (item["versions"] is JsonArray versionNodes)
            {
                foreach (JsonNode? versionNode in versionNodes)
                {
                    if (versionNode is not JsonObject versionObject)
                        continue;
                    var builds = ParseBuilds(versionObject);
                    if (builds.Count == 0)
                        continue;
                    var (notes, localizedNotes) = ParseNotes(versionObject["notes"]);
                    var extras = ParseExtras(versionObject["extras"], out bool invalidRequired);
                    versions.Add(new RepositoryVersion
                    {
                        ContractSource = (item, versionObject),
                        Requirement = RepositoryLaunchRequirement.Read(repo, versionObject),
                        Name = Text(versionObject["name"]),
                        Label = Text(versionObject["label"]),
                        BuiltAt = Text(versionObject["builtAt"]),
                        Notes = notes,
                        LocalizedNotes = localizedNotes,
                        Builds = builds,
                        // version.json 契约：设置表、启动、着色器缓存、入口点。
                        // 缺字段一律当"不支持"，坏条目不影响其它版本。
                        Settings = ParseSettings(versionObject["settings"]),
                        Launch = ParseLaunch(versionObject["launch"]),
                        ShaderCache = ParseShaderCache(versionObject["shaderCache"], repo, Text(versionObject["name"])),
                        Extras = extras,
                        InvalidRequiredExtras = invalidRequired,
                        Executable = versionObject["executable"] is JsonObject versionExecutable
                            ? BuildAsset(versionExecutable)
                            : null,
                        LaunchProfileJson = RawJsonOrNull(versionObject["launchProfile"]),
                    });
                }
            }
            if (versions.Count == 0)
                continue;

            // 品牌 = 目录声明的（gpuVendor/category，可能是 "nvidia, amd" 这种）∪ 各构建声明的 vendors。
            // 取并集而不是挑一个：一个仓库同时发 N 卡和 A 卡构建是很常见的，
            // 只标一个会让另一边的用户以为装不了。
            var declared = NormalizeCategories(Text(item["gpuVendor"]) is { Length: > 0 } vendor
                ? vendor
                : Text(item["category"]));
            var fromBuilds = versions
                .SelectMany(version => version.Builds)
                .SelectMany(build => build.Vendors)
                .Select(NormalizeCategory)
                .Where(name => name.Length > 0);
            var categories = declared
                .Concat(fromBuilds)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => Array.IndexOf(RepositoryBuildMatcher.VendorOrder, name) is var index && index >= 0
                    ? index
                    : int.MaxValue)
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            repositories.Add(new RepositoryRecord
            {
                Repo = repo,
                Category = categories.FirstOrDefault() ?? string.Empty,
                Categories = categories,
                RecommendedFor = Strings(item["recommendedFor"])
                    .Select(value => value.Trim().ToLowerInvariant())
                    .Where(value => RepositoryBuildMatcher.VendorOrder.Contains(value, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.Ordinal).ToArray(),
                Icon = Text(item["icon"]),
                Titles = LocaleMap(item["title"]),
                Descriptions = LocaleMap(item["description"]),
                Versions = versions,
                LaunchProfileJson = RawJsonOrNull(item["launchProfile"]),
            });
        }
        return Create(repositories, previews);
    }

    // 同名有效仓库（包括本机已安装的退役版本）优先，避免预告遮住可用安装。
    internal static RepositoryCatalog Create(IReadOnlyList<RepositoryRecord> repositories,
        IReadOnlyList<RepositoryRecord> previews) => new()
    {
        Repositories = repositories,
        Previews = previews.ExceptBy(repositories.Select(repo => repo.Repo),
            preview => preview.Repo, StringComparer.OrdinalIgnoreCase).ToList(),
    };

    private static List<RepositoryBuild> ParseBuilds(JsonObject version)
    {
        var builds = new List<RepositoryBuild>();
        if (version["builds"] is JsonArray declared)
        {
            foreach (JsonNode? node in declared)
            {
                if (node is not JsonObject build)
                    continue;
                RepositoryBuild? parsed = ParseBuild(build, Text(build["id"]), build["label"]);
                if (parsed is not null)
                    builds.Add(parsed);
            }
        }
        if (builds.Count == 0 && version["executable"] is JsonObject legacy)
        {
            RepositoryBuild? single = ParseBuild(version, "default", version["title"]);
            if (single is not null)
                builds.Add(single);
        }
        return builds;
    }

    private static RepositoryBuild? ParseBuild(JsonObject build, string id, JsonNode? label)
    {
        if (build["executable"] is not JsonObject executable)
            return null;
        string assetId = Text(executable["assetId"]);
        string fileName = Text(executable["fileName"]);
        long size = Number(executable["sizeBytes"]);
        if (assetId.Length == 0 || fileName.Length == 0 || size <= 0)
            return null;
        if (fileName.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            return null;
        string sha = NormalizeSha256(Text(executable["sha256"]));

        JsonObject compatibility = build["gpuCompatibility"] as JsonObject ?? [];
        return new RepositoryBuild
        {
            Id = id.Length > 0 ? id : "default",
            Labels = label is JsonObject map ? LocaleMap(map) : new Dictionary<string, string>(),
            Vendors = Strings(compatibility["vendors"]),
            Architectures = Strings(compatibility["architectures"]),
            Models = Strings(compatibility["models"]),
            Requires = Strings(build["requires"]),
            Asset = BuildAsset(executable, sha),
        };
    }

    /// <summary>assetId / fileName / size / sha256 + entryPoint / storagePath / configFile 的容错解析。</summary>
    private static RepositoryBuildAsset BuildAsset(JsonObject executable, string? sha256 = null) => new()
    {
        AssetId = Text(executable["assetId"]),
        PublicR2Url = PublicR2Url(executable),
        GitHubRelease = Text(executable["storage"]) == "github" &&
            HostedDownloads.ValidUrl(Text(executable["publicUrl"]), "github", out var release) ? release : null,
        FileName = SafeFileName(Text(executable["fileName"])),
        SizeBytes = Number(executable["sizeBytes"]),
        Sha256 = sha256 ?? NormalizeSha256(Text(executable["sha256"])),
        EntryPoint = SafeRelative(Text(executable["entryPoint"])),
        StoragePath = SafeRelative(Text(executable["storagePath"])),
        ConfigFile = SafeRelative(Text(executable["configFile"])),
    };

    private static Uri? PublicR2Url(JsonObject executable)
    {
        // Only an explicitly public R2 object can use the anonymous mirror.
        // Never derive a public path from a local asset ID or storagePath.
        if (Text(executable["storage"]) != "r2") return null;
        string key = Text(executable["objectKey"]);
        if (key.Length == 0 || key.Split('/').Any(segment => segment is "" or "." or "..") ||
            key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '.' or '_' or '-' or '+')))
            return null;
        string url = Text(executable["publicUrl"]);
        return url == "https://dl.ramirinko.top/" + key && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri : null;
    }

    // Any digest we are willing to skip verification for must first be a real SHA-256.
    // Whitespace-only or malformed values normalize to empty instead of masquerading as one.
    private static string NormalizeSha256(string value)
    {
        string sha = value.ToLowerInvariant();
        return Regex.IsMatch(sha, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant) ? sha : string.Empty;
    }

    /// <summary>落盘用的文件名：不带目录分隔符、不带盘符、不是 "." / ".."；不合法一律清空。</summary>
    private static string SafeFileName(string value)
    {
        if (value.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            return string.Empty;

        string name = value.Trim();
        return name is "" or "." or ".." ? string.Empty : name;
    }

    /// <summary>
    /// 目录内相对路径（entryPoint / storagePath / configFile）：拒绝绝对路径、盘符、控制字符与 ".." 段。
    /// 不合法直接清空，消费方会把它当成"不支持"而不是拿着越界路径去启动。
    /// </summary>
    private static string SafeRelative(string value)
    {
        if (value.Length == 0)
            return string.Empty;
        if (value.IndexOfAny([':', '\0']) >= 0)
            return string.Empty;
        if (value[0] is '/' or '\\' || Path.IsPathRooted(value))
            return string.Empty;

        foreach (string part in value.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part == "..")
                return string.Empty;
        }

        return value;
    }

    /// <summary>settings[]：缺 key/type 的条目直接丢掉，坏条目不影响整表。</summary>
    /// <summary>
    /// version.json 的 <c>extras[]</c>；坏的条目直接跳过，不影响启动。
    /// 每条要么有 <c>command</c>（端口自己下），要么有可用的 <c>source</c>（启动器代下）。
    /// </summary>
    private static IReadOnlyList<RepositoryExtra> ParseExtras(JsonNode? node, out bool invalidRequired)
    {
        invalidRequired = false;
        if (node is not JsonArray array)
            return [];

        var extras = new List<RepositoryExtra>();
        foreach (JsonNode? entry in array)
        {
            if (entry is not JsonObject item)
                continue;
            string id = Text(item["id"]);
            string target = Text(item["target"]);
            string marker = Text(item["marker"]);
            IReadOnlyList<string> command = Strings(item["command"]);
            RepositoryExtraSource? source = ParseExtraSource(item["source"]);
            bool isMod = ParseExtraIsMod(item["kind"], target, marker);
            bool required = item["required"] is JsonValue value && value.TryGetValue(out bool flag) && flag;
            // Only an explicit boolean opts in. Never silently turn a broken mandatory
            // file list into a shorter list, a command, or a skippable component.
            if (required && (id.Length == 0 || target.Length == 0 || isMod
                || source is not { Kind: "files", Files.Count: > 0 }
                || item["source"] is not JsonObject raw || raw["files"] is not JsonArray declared
                || source.Files.Count != declared.Count || Path.IsPathRooted(Text(raw["dir"]))
                || source.Files.Any(file => !IsAllowedExtraFileUrl(file.Url)
                    || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit)
                    || HasModsSegment(file.Dir) || HasModsSegment(file.FileName))
                || HasModsSegment(target) || HasModsSegment(source.Dir)))
            {
                invalidRequired = true;
                continue;
            }
            if (id.Length == 0 || target.Length == 0 || (command.Count == 0 && source is not { IsUsable: true }))
                continue;

            extras.Add(new RepositoryExtra
            {
                Id = id,
                Titles = LocaleMap(item["title"]),
                Bodies = LocaleMap(item["body"]),
                Downloading = LocaleMap(item["downloading"]),
                IsMod = isMod,
                Required = required,
                Target = target,
                Marker = marker,
                Command = command,
                Source = source,
                SettingKey = Text(item["settingKey"]),
                SkipWhen = Strings(item["skipWhen"]),
            });
        }
        var duplicateIds = extras
            .GroupBy(extra => extra.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .ToArray();
        invalidRequired |= duplicateIds.Any(group => group.Any(extra => extra.Required));

        // Required duplicates invalidate the version because a mandatory state or
        // file contract would otherwise be ambiguous. Optional duplicates are
        // dropped as a group so the surviving version never exposes two entries
        // that share one state, choice, or remembered-selection key.
        if (duplicateIds.Length > 0)
        {
            var optionalDuplicateIds = duplicateIds
                .Where(group => group.All(extra => !extra.Required))
                .Select(group => group.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (optionalDuplicateIds.Count > 0)
                extras = extras
                    .Where(extra => !optionalDuplicateIds.Contains(extra.Id))
                    .ToList();
        }

        return extras;
    }

    // Required files are downloaded per file by the launcher; never accept a scheme
    // that could address a local path or embed credentials in the URL.
    internal static bool IsAllowedExtraFileUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
        && uri.Scheme is ("http" or "https") && uri.UserInfo.Length == 0;

    /// <summary>
    /// <c>extras[].kind</c>：<c>mod</c> = 修改器 / 游戏行为扩展，<c>component</c> = 运行库 / 图形组件。
    /// 未知或缺省时按 target / marker 中是否包含独立的 mods 路径段兜底，兼容 WorldSmith 等旧目录。
    /// </summary>
    private static bool ParseExtraIsMod(JsonNode? node, string target, string marker)
    {
        string kind = Text(node).Trim();
        if (kind.Equals("mod", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("mods", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("trainer", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("cheat", StringComparison.OrdinalIgnoreCase))
            return true;
        if (kind.Equals("component", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("runtime", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("graphics", StringComparison.OrdinalIgnoreCase))
            return false;
        return HasModsSegment(target) || HasModsSegment(marker);
    }

    private static bool HasModsSegment(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.Equals("mods", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <c>extras[].source</c>：启动器代下的声明。写成"认得就收、认不得就当没写"，
    /// 这样以后加字段不会让老启动器读不出整条 extras。
    /// </summary>
    private static RepositoryExtraSource? ParseExtraSource(JsonNode? node)
    {
        if (node is not JsonObject item)
            return null;

        string kind = Text(item["kind"]).ToLowerInvariant();
        if (kind.Length == 0)
            kind = "zip";

        var files = new List<RepositoryExtraFile>();
        if (item["files"] is JsonArray fileArray)
        {
            foreach (JsonNode? entry in fileArray)
            {
                if (entry is not JsonObject file)
                    continue;
                string url = Text(file["url"]);
                if (url.Length == 0)
                    continue;
                files.Add(new RepositoryExtraFile
                {
                    Url = url,
                    Name = Text(file["name"]),
                    Dir = Text(file["dir"]),
                    Sha256 = Text(file["sha256"]).ToLowerInvariant(),
                    SizeBytes = Number(file["sizeBytes"]),
                });
            }
        }

        var source = new RepositoryExtraSource
        {
            Kind = kind,
            Url = Text(item["url"]),
            SizeBytes = Number(item["sizeBytes"]),
            Sha256 = Text(item["sha256"]).ToLowerInvariant(),
            Entries = Strings(item["entries"]),
            KeepLayout = !IsFalse(item["keepLayout"]),
            StripPrefix = Text(item["stripPrefix"]).Replace('\\', '/').Trim('/'),
            Dir = Text(item["dir"]).Replace('\\', '/').Trim('/'),
            Files = files,
        };
        return source.IsUsable ? source : null;
    }

    /// <summary>缺省 true，只有显式 false / 0 / "false" 才算关掉。</summary>
    private static bool IsFalse(JsonNode? node)
    {
        if (node is not JsonValue value)
            return false;
        if (value.TryGetValue(out bool flag))
            return !flag;
        if (value.TryGetValue(out double number))
            return number == 0;
        if (!value.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text))
            return false;
        string trimmed = text.Trim();
        return trimmed == "0" || string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase);
    }
    private static IReadOnlyList<RepositorySetting> ParseSettings(JsonNode? node)
    {
        if (node is not JsonArray array)
            return [];

        var settings = new List<RepositorySetting>();
        foreach (JsonNode? entry in array)
        {
            if (entry is not JsonObject item)
                continue;
            string key = Text(item["key"]);
            if (key.Length == 0)
                continue;

            JsonObject apply = item["apply"] as JsonObject ?? [];
            settings.Add(new RepositorySetting
            {
                Key = key,
                Labels = LocaleMap(item["label"]),
                Type = Text(item["type"]),
                DefaultValue = LauncherVersionContract.NormalizeDefault(item["default"]),
                Options = Strings(item["options"]),
                Min = OptionalNumber(item["min"]),
                Max = OptionalNumber(item["max"]),
                Step = OptionalNumber(item["step"]),
                Apply = new RepositorySettingApply
                {
                    Kind = Text(apply["kind"]),
                    Name = Text(apply["name"]),
                    Value = Text(apply["value"]),
                },
            });
        }
        return settings;
    }

    /// <summary>launch 契约：字段缺失就是空契约，调用方据此回落到适配器或直接报错。</summary>
    private static RepositoryLaunchSpec ParseLaunch(JsonNode? node)
    {
        if (node is not JsonObject launch)
            return new RepositoryLaunchSpec();

        return new RepositoryLaunchSpec
        {
            WorkingDirectory = Text(launch["workingDirectory"]),
            Executable = Text(launch["executable"]),
            Arguments = Strings(launch["arguments"]),
            Environment = StringMap(launch["environment"]),
        };
    }

    /// <summary>shaderCache 契约：supported 为假或缺失时整块当不支持。</summary>
    private static RepositoryShaderCache ParseShaderCache(JsonNode? node, string repo, string version)
    {
        if (node is not JsonObject cache)
            return new RepositoryShaderCache();

        RepositoryPrecompileSpec? precompile = cache["precompile"] is JsonObject preload
            ? new RepositoryPrecompileSpec
            {
                Arguments = Strings(preload["arguments"]),
                WorkingDirectory = Text(preload["workingDirectory"]),
                Environment = StringMap(preload["environment"]),
                RequireBeforeLaunch = preload["requireBeforeLaunch"] is JsonValue req && req.TryGetValue(out bool required) && required,
            }
            : null;

        // Offline snapshots can still advertise the removed standalone command.
        // Keep the cache mapping for normal runs and respect any revised contract.
        bool obsoletePreload = precompile is { RequireBeforeLaunch: false } && precompile.Arguments switch
        {
            ["preload", "{gameDir}", "--all"] => repo.Equals("TrustNo1/Darner", StringComparison.OrdinalIgnoreCase)
                && version is "20261225_1" or "20261226_1" or "20261227_1",
            ["prepare"] => repo.Equals("ByBogdy/victory-bogdy", StringComparison.OrdinalIgnoreCase)
                && version == "3.2.0-deluxe",
            _ => false
        };
        return new RepositoryShaderCache
        {
            Supported = !obsoletePreload && cache["supported"] is JsonValue flag && flag.TryGetValue(out bool supported) && supported,
            SettingKey = Text(cache["settingKey"]),
            EnvironmentVariable = Text(cache["environmentVariable"]),
            DefaultPath = Text(cache["defaultPath"]),
            Precompile = obsoletePreload ? null : precompile,
        };
    }

    private static IReadOnlyDictionary<string, string> StringMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj)
            {
                string text = Text(value);
                if (key.Length > 0 && text.Length > 0)
                    map[key] = text;
            }
        }
        return map;
    }

    private static double? OptionalNumber(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static IReadOnlyList<string> Strings(JsonNode? node)
    {
        if (node is not JsonArray array)
            return [];
        return array.Select(item => Text(item)).Where(value => value.Length > 0).ToArray();
    }

    /// <summary>
    /// 容错解析版本的 <c>notes</c> 更新日志：
    /// 既支持当前目录里的字符串数组，也兼容单段多行文本以及未来的四语对象（<c>{ "zh-CN": [...] }</c>）。
    /// </summary>
    private static (IReadOnlyList<string> Notes, IReadOnlyDictionary<string, IReadOnlyList<string>> Localized) ParseNotes(
        JsonNode? node)
    {
        var emptyMap = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (node is null)
            return ([], emptyMap);

        if (node is JsonArray array)
            return (NormalizeNoteLines(array.Select(Text)), emptyMap);

        if (node is JsonValue)
            return (NormalizeNoteLines([Text(node)]), emptyMap);

        if (node is JsonObject obj)
        {
            var localized = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach ((string key, JsonNode? value) in obj)
            {
                if (string.IsNullOrWhiteSpace(key) || value is null)
                    continue;
                IReadOnlyList<string> entries = value switch
                {
                    JsonArray arr => NormalizeNoteLines(arr.Select(Text)),
                    JsonValue => NormalizeNoteLines([Text(value)]),
                    _ => [],
                };
                if (entries.Count > 0)
                    localized[key] = entries;
            }
            IReadOnlyList<string> fallback = localized.TryGetValue("zh-CN", out var zh)
                ? zh
                : localized.Values.FirstOrDefault() ?? [];
            return (fallback, localized);
        }

        return ([], emptyMap);
    }

    private static IReadOnlyList<string> NormalizeNoteLines(IEnumerable<string> raw)
    {
        var lines = new List<string>();
        foreach (string item in raw)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;
            foreach (string part in item.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim();
                if (trimmed.Length > 0)
                    lines.Add(trimmed);
            }
        }
        return lines;
    }

    private static IReadOnlyDictionary<string, string> LocaleMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj)
            {
                string text = Text(value);
                if (text.Length > 0)
                    map[key] = text;
            }
        }
        else if (node is JsonValue value)
        {
            string text = Text(value);
            if (text.Length > 0)
                map["zh-CN"] = text;
        }
        return map;
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text)
        ? text ?? string.Empty
        : string.Empty;

    private static string? RawJsonOrNull(JsonNode? node) =>
        node is null ? null : node.ToJsonString();

    private static long Number(JsonNode? node)
    {
        if (node is not JsonValue value)
            return 0;
        if (value.TryGetValue(out long number))
            return number;
        if (value.TryGetValue(out double real) && real > 0 && real < long.MaxValue)
            return (long)real;
        return 0;
    }

    /// <summary>
    /// 把 "NVIDIA, AMD"、"nvidia/amd"、"nvidia amd" 这类多值串拆成规范化的品牌集合。
    /// 目录里目前是单值，但允许写成多值，省得以后还要改解析。
    /// </summary>
    private static List<string> NormalizeCategories(string raw)
    {
        var result = new List<string>();
        if (raw.Length == 0)
            return result;
        foreach (string piece in raw.Split([',', '/', ';', '|', ' ', '+'], StringSplitOptions.RemoveEmptyEntries))
        {
            string normalized = NormalizeCategory(piece);
            if (normalized.Length > 0 && !result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                result.Add(normalized);
        }
        return result;
    }

    private static string NormalizeCategory(string raw)
    {
        string lower = raw.Trim().ToLowerInvariant();
        if (lower.Contains("nvidia")) return "Nvidia";
        if (lower.Contains("amd") || lower.Contains("radeon")) return "AMD";
        if (lower.Contains("intel")) return "Intel";
        return string.Empty;
    }
}

/// <summary>One locally present display adapter, as far as the launcher can tell.</summary>
internal sealed record GpuAdapter(string Vendor, string Model, string Architecture, string Name)
{
    internal long DedicatedMemoryMiB { get; init; }
    internal string DriverVersion { get; init; } = string.Empty;

    internal static GpuAdapter Unknown(string name) => new(string.Empty, string.Empty, string.Empty, name);
}

internal sealed record RepositoryBuildMatch(RepositoryBuild Build, int Score, string Reason)
{
    internal const int ModelMatch = 3;
    internal const int ArchitectureMatch = 2;
    internal const int VendorMatch = 1;
    internal const int Unrestricted = 0;
}

internal static class RepositoryBuildMatcher
{
    internal static readonly string[] VendorOrder = ["Nvidia", "AMD", "Intel"];

    /// <summary>
    /// Picks the most specific compatible build: exact model first, then
    /// architecture, then vendor, then an unrestricted build. Returns null when
    /// nothing is compatible, so the caller can ask instead of guessing.
    /// </summary>
    internal static RepositoryBuildMatch? Select(IReadOnlyList<RepositoryBuild> builds,
        IReadOnlyList<GpuAdapter> adapters)
    {
        RepositoryBuildMatch? best = null;
        foreach (RepositoryBuild build in builds)
        {
            int score = Score(build, adapters);
            if (score < 0)
                continue;
            if (best is null || score > best.Score)
                best = new RepositoryBuildMatch(build, score, Reason(build, score));
        }
        return best;
    }

    internal static bool IsCompatible(RepositoryBuild build, IReadOnlyList<GpuAdapter> adapters) =>
        Score(build, adapters) >= 0;

    /// <summary>
    /// 版本级兼容判定：只要该版本至少有一个适配本机显卡的构建就算兼容；
    /// 没有声明任何构建的旧版条目按兼容处理。
    /// </summary>
    internal static bool IsVersionCompatible(RepositoryVersion version, IReadOnlyList<GpuAdapter> adapters) =>
        version.Builds.Count == 0 || Select(version.Builds, adapters) is not null;

    /// <summary>按本机显卡过滤可用版本；<paramref name="alwaysInclude"/> 可用于保留已安装版本。</summary>
    internal static IReadOnlyList<RepositoryVersion> FilterCompatibleVersions(
        IReadOnlyList<RepositoryVersion> versions,
        IReadOnlyList<GpuAdapter> adapters,
        Func<RepositoryVersion, bool>? alwaysInclude = null)
    {
        if (versions.Count == 0)
            return versions;

        var filtered = new List<RepositoryVersion>(versions.Count);
        foreach (RepositoryVersion version in versions)
        {
            if ((alwaysInclude is not null && alwaysInclude(version)) || IsVersionCompatible(version, adapters))
                filtered.Add(version);
        }
        return filtered;
    }

    /// <summary>
    /// 按「仓库页选中的显卡牌子」判定一个构建是否可选：构建没声明牌子（通用包）算可选，
    /// 声明了就和选中的牌子取交集。
    /// <para>和 <see cref="Score"/> 的区别：这里不看本机实测适配器，也不看架构/型号限制 ——
    /// 玩家把牌子切到 AMD 是想看 AMD 的构建，不是想被本机的 NVIDIA 卡拦住。</para>
    /// </summary>
    internal static bool MatchesSelectedVendors(RepositoryBuild build, IReadOnlyList<string> vendors)
    {
        if (vendors.Count == 0 || build.Vendors.Count == 0)
            return true;
        foreach (string vendor in build.Vendors)
            if (vendors.Contains(vendor, StringComparer.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// 版本级筛选：按选中的牌子，而不是本机实测适配器。<paramref name="alwaysInclude"/> 用来保留
    /// 已安装版本 —— 换了牌子不该让已经装好的那个从列表里消失。
    /// </summary>
    internal static IReadOnlyList<RepositoryVersion> FilterVersionsByVendors(
        IReadOnlyList<RepositoryVersion> versions,
        IReadOnlyList<string> vendors,
        Func<RepositoryVersion, bool>? alwaysInclude = null)
    {
        if (versions.Count == 0 || vendors.Count == 0)
            return versions;

        var filtered = new List<RepositoryVersion>(versions.Count);
        foreach (RepositoryVersion version in versions)
        {
            if ((alwaysInclude is not null && alwaysInclude(version)) ||
                version.Builds.Count == 0 ||
                version.Builds.Any(build => MatchesSelectedVendors(build, vendors)))
                filtered.Add(version);
        }
        return filtered;
    }

    /// <summary>
    /// 同一个版本里挑一个默认构建：按选中的牌子顺序找专属构建，找不到就退到通用构建，
    /// 再不行用第一个。返回 null 表示不用替玩家挑。
    /// </summary>
    internal static RepositoryBuild? SelectByVendors(IReadOnlyList<RepositoryBuild> builds,
        IReadOnlyList<string> vendors)
    {
        if (builds.Count == 0)
            return null;

        foreach (string vendor in vendors)
            foreach (RepositoryBuild build in builds)
                if (build.Vendors.Contains(vendor, StringComparer.OrdinalIgnoreCase))
                    return build;

        foreach (RepositoryBuild build in builds)
            if (build.IsUnrestricted)
                return build;

        return null;
    }

    /// <summary>-1 when no adapter can run this build, otherwise the specificity score.</summary>
    internal static int Score(RepositoryBuild build, IReadOnlyList<GpuAdapter> adapters)    {
        if (adapters.Count == 0)
            return build.IsUnrestricted ? RepositoryBuildMatch.Unrestricted : -1;
        int best = -1;
        foreach (GpuAdapter adapter in adapters)
        {
            if (build.Vendors.Count > 0 && !build.Vendors.Contains(adapter.Vendor, StringComparer.OrdinalIgnoreCase))
                continue;
            int score = build.Vendors.Count > 0 ? RepositoryBuildMatch.VendorMatch : RepositoryBuildMatch.Unrestricted;
            if (build.Architectures.Count > 0)
            {
                if (adapter.Architecture.Length == 0 ||
                    !build.Architectures.Contains(adapter.Architecture, StringComparer.OrdinalIgnoreCase))
                    continue;
                score = RepositoryBuildMatch.ArchitectureMatch;
            }
            if (build.Models.Count > 0)
            {
                if (adapter.Model.Length == 0 || !MatchesModel(build.Models, adapter.Model))
                    continue;
                score = RepositoryBuildMatch.ModelMatch;
            }
            best = Math.Max(best, score);
        }
        return best;
    }

    private static bool MatchesModel(IReadOnlyList<string> models, string model) =>
        models.Any(candidate => model.Contains(candidate, StringComparison.OrdinalIgnoreCase) ||
                                candidate.Contains(model, StringComparison.OrdinalIgnoreCase));

    private static string Reason(RepositoryBuild build, int score) => score switch
    {
        RepositoryBuildMatch.ModelMatch => "model",
        RepositoryBuildMatch.ArchitectureMatch => "architecture",
        RepositoryBuildMatch.VendorMatch => "vendor",
        _ => "universal",
    };
}

/// <summary>Rolling download quota reported by the console endpoint.</summary>
internal sealed record RepositoryQuota(string Scope, long LimitBytes, long RemainingBytes, string ResetAt)
{
    internal static RepositoryQuota? Parse(string json)
    {
        try
        {
            JsonNode? root = JsonNode.Parse(json);
            JsonNode? quota = root is JsonObject obj && obj["quota"] is JsonObject inner ? inner : root;
            if (quota is not JsonObject source)
                return null;
            long limit = Number(source["limitBytes"]);
            long remaining = Number(source["remainingBytes"]);
            if (limit <= 0)
                return null;
            return new RepositoryQuota(
                (source["scope"]?.GetValue<string>() ?? string.Empty),
                limit,
                Math.Max(0, remaining),
                source["resetAt"]?.GetValue<string>() ?? string.Empty);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }

        static long Number(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue(out long number) ? number : 0;
    }
}

/// <summary>The account's rolling download window is used up.</summary>
internal sealed class RepositoryQuotaException : Exception
{
    internal RepositoryQuotaException(int retryAfterSeconds, RepositoryQuota? quota, string message)
        : base(message)
    {
        RetryAfterSeconds = retryAfterSeconds;
        Quota = quota;
    }

    internal int RetryAfterSeconds { get; }
    internal RepositoryQuota? Quota { get; }
}

/// <summary>The launcher token is missing, expired or revoked.</summary>
internal sealed class RepositoryAuthorizationException : Exception
{
    internal RepositoryAuthorizationException(string message) : base(message) { }
}

internal readonly record struct RepositoryDownloadOutcome(string File, long Bytes, bool Reused);

// Per operation, never shared across retries of unrelated assets or parallel jobs.
internal sealed class RepositoryDownloadTrace(string? targetVersion)
{
    internal string? TargetVersion { get; set; } = targetVersion;
    internal string? TargetBuild { get; set; }
    internal string? AssetId { get; set; }
    internal string Source { get; set; } = "unknown";
    internal string Fallback { get; set; } = "none";
    internal bool MirrorTransferFailed { get; set; }
    internal bool CancelledFallbackByUser { get; set; }
}

internal sealed class RepositoryPublicDownloadNotFoundException()
    : HttpRequestException("下载失败 HTTP 404", null, HttpStatusCode.NotFound)
{
}

/// <summary>
/// 启动前对比云端仓库契约的结果：
/// <list type="bullet">
/// <item><see cref="NotModified"/> = true：服务器返回 304 或内容哈希一致，直接沿用当前目录；</item>
/// <item><see cref="Updated"/> = true：服务器契约有变更，已刷新本地快照并返回最新目录；</item>
/// <item><see cref="UsedFallback"/> = true：请求失败（404 / 超时 / 断网等），已回退到当前内存目录或本地快照。</item>
/// </list>
/// </summary>
internal readonly record struct CatalogRefreshResult(
    RepositoryCatalog? Catalog,
    bool Updated,
    bool NotModified,
    bool UsedFallback,
    string? Error);

/// <summary>
/// Downloads one build from the console endpoint. Resume, quota and hash handling
/// live here so the UI only reports progress.
/// </summary>
internal sealed class RepositoryDownloader
{
    internal const string ConsoleBase = "https://console.ramirinko.top";
    internal const string CatalogUrl = LauncherCatalogRoutes.RepositoryUrl;

    /// <summary>启动前云端契约轻量对比的默认超时：慢网或断网时迅速回退本地，绝不拖慢游戏启动。</summary>
    internal static readonly TimeSpan DefaultLaunchRefreshTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// 仓库目录的调试覆盖（与主题目录的 <c>LAUNCHER_THEME_CATALOG_URL</c> 同一个套路）。
    /// 为什么要有：契约里的新字段（<c>extras[].source</c> 之类）得先在本地试过再发到服务器，
    /// 否则"改了契约但启动器读不出来"只能靠用户踩。
    /// </summary>
    internal const string CatalogUrlVariable = "LAUNCHER_REPOSITORY_CATALOG_URL";

    private readonly HttpClient _client;

    private readonly string _consoleBase;
    private readonly string _catalogUrl;
    private readonly TimeProvider? _speedClock;

    internal RepositoryDownloader(HttpClient client, string consoleBase = ConsoleBase, string catalogUrl = CatalogUrl,
        TimeProvider? speedClock = null)
    {
        _client = client;
        _speedClock = speedClock;
        _consoleBase = consoleBase.TrimEnd('/');
        // 只在用默认目录地址时才看覆盖值：测试和别的调用方显式传了地址，就不该被环境变量带走。
        string configured = string.Equals(catalogUrl, CatalogUrl, StringComparison.Ordinal) && AllowCatalogOverride
            ? Environment.GetEnvironmentVariable(CatalogUrlVariable)?.Trim() ?? string.Empty
            : string.Empty;
        _catalogUrl = configured.Length > 0 ? configured : catalogUrl;
    }

    /// <summary>
    /// 目录地址覆盖只在调试构建里默认开启；Release 构建必须显式设
    /// <c>LAUNCHER_ALLOW_CATALOG_OVERRIDE=1</c> 才生效，免得"改个环境变量就能换仓库源"成为出厂能力。
    /// </summary>
    private static bool AllowCatalogOverride
    {
        get
        {
            string? flag = Environment.GetEnvironmentVariable("LAUNCHER_ALLOW_CATALOG_OVERRIDE");
#if DEBUG
            return flag != "0";
#else
            return flag == "1";
#endif
        }
    }

    internal Uri DownloadUri(string assetId) =>
        new($"{_consoleBase}/api/launcher/downloads/{Uri.EscapeDataString(assetId)}");

    internal async Task<RepositoryQuota?> QuotaAsync(string? accessToken, CancellationToken cancellation)
    {
        using var online = new OnlineOperation(OnlineFeature.Account, cancellation);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_consoleBase}/api/launcher/quota");
        Authorize(request, accessToken);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellation)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new RepositoryAuthorizationException("启动器授权已失效，请重新登录");
        string body = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"额度查询失败 HTTP {(int)response.StatusCode}", null, response.StatusCode);
        return RepositoryQuota.Parse(body);
    }

    // Only the picker may read this file. A cached listing must never authorize a deployment,
    // replace the installed contracts or be treated as a successful online update.
    internal static string ListingFile => Path.Combine(LauncherPaths.DataDir, "repo-listing-v2-cache.txt");

    private static void SaveListing(string body, string hash)
    {
        try
        {
            LauncherPaths.WriteAllTextAtomic(ListingFile, hash + "\n" + body);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("repository", $"写入仓库浏览缓存失败：{error.Message}");
        }
    }

    internal RepositoryCatalog? LoadListing()
    {
        if (_catalogUrl != CatalogUrl)
            return null;
        try
        {
            var file = new FileInfo(ListingFile);
            if (!file.Exists || file.Length is <= 65 or > 16 * 1024 * 1024)
                return null;
            TimeSpan age = DateTime.UtcNow - file.LastWriteTimeUtc;
            if (age < TimeSpan.Zero || age > TimeSpan.FromDays(7))
                return null;
            string content = File.ReadAllText(file.FullName);
            if (content.Length <= 65 || content[64] != '\n')
                return null;
            string body = content[65..];
            if (!string.Equals(content[..64], HashCatalogBody(body), StringComparison.Ordinal))
                return null;
            var listing = RepositoryCatalog.Parse(body);
            return listing.Repositories.Count == 0 ? null : listing;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                      or JsonException or InvalidOperationException or ArgumentException)
        {
            LauncherLog.Write("repository", $"读取仓库浏览缓存失败：{error.Message}");
            return null;
        }
    }

    private async Task<RepositoryCatalog> ReadOnlineAsync(RepositoryCatalog? current, TimeSpan timeout,
        CancellationToken cancellation, bool sharePending = false)
    {
        if (_catalogUrl != CatalogUrl || _consoleBase != ConsoleBase)
            return await ReadCatalogAsync(current, timeout, cancellation, sharePending).ConfigureAwait(false);

        var publish = DownloadPackageCache.BeginRepositoryCatalog();
        IEnumerable<string> available = [];
        try
        {
            var catalog = await ReadCatalogAsync(current, timeout, cancellation, sharePending).ConfigureAwait(false);
            available = DownloadablePackages(catalog);
            return catalog;
        }
        finally { publish(cancellation.IsCancellationRequested ? [] : available); }
    }

    private static IEnumerable<string> DownloadablePackages(RepositoryCatalog catalog)
    {
        // A successful online read can still include retired versions from local launch contracts.
        foreach (var version in catalog.Repositories.SelectMany(repo => repo.Versions))
        {
            if (version.Retired || !version.IsLauncherCompatible || version.InvalidRequiredExtras) continue;
            foreach (var build in version.Builds)
                if (build.Asset.IsUsable && IsSha256(build.Asset.Sha256)) yield return build.Asset.Sha256;
            foreach (var extra in version.Extras)
            {
                if (extra.Source is not { IsUsable: true } source) continue;
                if (source.Files.Count == 0 && IsSha256(source.Sha256) && RepositoryCatalog.IsAllowedExtraFileUrl(source.Url))
                    yield return source.Sha256;
                foreach (var file in source.Files)
                    if (IsSha256(file.Sha256) && RepositoryCatalog.IsAllowedExtraFileUrl(file.Url)) yield return file.Sha256;
            }
        }
    }

    private async Task<RepositoryCatalog> ReadCatalogAsync(RepositoryCatalog? current, TimeSpan timeout,
        CancellationToken cancellation, bool sharePending)
    {
        using var online = new OnlineOperation(OnlineFeature.Repository, cancellation);
        var routes = LauncherCatalogRoutes.Repositories(_catalogUrl);
        var client = _catalogUrl == CatalogUrl ? RepositoryDownloadRoutes.PackageClient(_client) : _client;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (int index = 0; index < routes.Count; index++)
        {
            var route = routes[index];
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            // A stalled primary must leave time for the other routes within the caller's budget.
            if (index + 1 < routes.Count && timeout != Timeout.InfiniteTimeSpan)
            {
                double remaining = (timeout - timer.Elapsed).TotalMilliseconds;
                // A complete compressed listing can take over ten seconds on the edge.
                // Reserve a second full attempt, and roll unused time forward after a reset.
                double slice = Math.Min(remaining, timeout.TotalMilliseconds / 2);
                if (route.AbsolutePath == LauncherCatalogRoutes.RepositoryV2Path)
                    slice = Math.Min(slice, remaining * 0.6);
                attempt.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, slice)));
            }
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, route);
                if (_catalogUrl == CatalogUrl)
                {
                    string version = RepositoryLaunchRequirement.Current.ToString(4);
                    request.Headers.UserAgent.ParseAdd($"LauncherVI/{version}");
                    request.Headers.Add("X-Launcher-Version", version);
                }
                bool conditional = current?.EtagSource == route && !string.IsNullOrWhiteSpace(current.Etag);
                if (conditional)
                    request.Headers.TryAddWithoutValidation("If-None-Match", current!.Etag);
                (RepositoryCatalog Catalog, string Hash) Parse(string json)
                {
                    string hash = HashCatalogBody(json);
                    if (current is not null && current.ContentHash == hash) return (current, hash);
                    try
                    {
                        var parsed = RepositoryCatalog.Parse(json);
                        if (_catalogUrl == CatalogUrl && parsed.Repositories.Count == 0)
                            throw new InvalidDataException("仓库目录没有可用仓库");
                        return (parsed, hash);
                    }
                    catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
                    {
                        throw new InvalidDataException("无效的仓库目录", error);
                    }
                }
                var (result, body, etag) = await CatalogHttpClient.ReadAsync(client, request, Parse,
                    sharePending, attempt.Token).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (body is null)
                {
                    current!.Etag = etag ?? current.Etag;
                    online.Complete(true);
                    return current;
                }
                if (_catalogUrl == CatalogUrl)
                    SaveListing(body, result.Hash);
                var merged = ReferenceEquals(current, result.Catalog) ? result.Catalog : LauncherRepositoryContractCache.Apply(result.Catalog);
                merged.Etag = etag;
                merged.EtagSource = route;
                merged.ContentHash = result.Hash;
                online.Complete(true);
                return merged;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                            or OperationCanceledException)
            {
                online.Complete(false);
                cancellation.ThrowIfCancellationRequested();
                if (index + 1 == routes.Count || deadline.IsCancellationRequested || OnlineOperation.SessionToken.IsCancellationRequested)
                    throw;
                LauncherLog.Write("repository", $"仓库目录第 {index + 1} 条线路失败，尝试备用线路：{error.Message}");
            }
        }
        throw new InvalidDataException("没有可用的仓库目录地址");
    }

    internal async Task<RepositoryCatalog> FetchCatalogAsync(CancellationToken cancellation, bool allowOffline = true,
        TimeSpan? timeout = null)
    {
        try
        {
            return await ReadOnlineAsync(null, timeout ?? TimeSpan.FromSeconds(30), cancellation,
                sharePending: allowOffline).ConfigureAwait(false);
        }
        catch (Exception error) when (allowOffline && !cancellation.IsCancellationRequested
                                      && (error is HttpRequestException or IOException or InvalidDataException
                                          or OperationCanceledException))
        {
            // 目录 404 / 服务器不可用 / 断网：已装版本用本地契约快照照常启动，仓库列表里也还看得到。
            var offline = LauncherRepositoryContractCache.LoadOffline();
            if (offline is null)
                throw;
            LauncherLog.Write("repository", $"仓库目录拉取失败（{error.Message}），改用本地启动契约快照：{offline.Repositories.Count} 个仓库");
            return offline;
        }
    }

    /// <summary>
    /// 启动前向云端目录做一次轻量条件对比（携带 <c>If-None-Match</c> 与短超时）：
    /// 服务端有更新就拉回最新契约并刷新本地快照；服务端返回 304 则零解析直接复用；
    /// 404 / 超时 / 断网时优雅回退到当前内存目录或本地快照，绝不拦截启动。
    /// </summary>
    internal async Task<CatalogRefreshResult> RefreshCatalogIfChangedAsync(RepositoryCatalog? current,
        CancellationToken cancellation, TimeSpan? timeout = null)
    {
        try
        {
            var budget = timeout is { } limit && limit > TimeSpan.Zero ? limit : DefaultLaunchRefreshTimeout;
            var merged = await ReadOnlineAsync(current, budget, cancellation).ConfigureAwait(false);
            bool same = ReferenceEquals(current, merged);
            if (same)
                LauncherRepositoryContractCache.Backfill(merged);
            return new CatalogRefreshResult(merged, Updated: !same, NotModified: same, UsedFallback: false, Error: null);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or OperationCanceledException or UnauthorizedAccessException)
        {
            string reason = error is OperationCanceledException ? "请求超时" : error.Message;
            RepositoryCatalog? fallback = current ?? LauncherRepositoryContractCache.LoadOffline();
            LauncherLog.Write("repository", fallback is not null
                ? $"启动前云端契约对比失败（{reason}），继续使用本地契约"
                : $"启动前云端契约对比失败（{reason}），且无本地契约快照");
            return new CatalogRefreshResult(fallback, Updated: false, NotModified: false, UsedFallback: true, Error: reason);
        }
    }

    private static string HashCatalogBody(string body) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));

    /// <summary>
    /// Writes only to the caller's staging directory. RepositoryDeployment owns final publication.
    /// An interrupted transfer resumes from its <c>.part</c>.
    /// </summary>
    internal async Task<RepositoryDownloadOutcome> DownloadAsync(RepositoryBuildAsset asset, string directory,
        string? accessToken, IProgress<(long Received, long Total)>? progress, CancellationToken cancellation,
        string? deployRoot = null, TimeSpan? idleTimeout = null, RepositoryDownloadTrace? trace = null,
        bool reusePackage = false, bool resumeByDigest = false)
    {
        if (trace != null) trace.AssetId = asset.AssetId;
        using var online = new OnlineOperation(OnlineFeature.Downloads, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (!asset.IsUsable)
            throw new InvalidDataException("构建缺少可下载资产");
        // 仓库位置没定（没选游戏目录、也没显式指定）时目录是空串：宁可在这里明确拒绝，
        // 也不要让 Directory.CreateDirectory("") 抛一个用户看不懂的 ArgumentException。
        // 这里抛 InvalidDataException，是因为所有调用方本来就捕获它（会显示成"下载失败：…"）。
        if (!Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("仓库位置还没定：请先在设置里选择游戏目录");
        // 目录名里的版本号与构建号来自远端目录响应，拼过一层之后再做一次落地校验，
        // 免得未来新增调用方又把未清洗的字段拼进来。
        if (!string.IsNullOrWhiteSpace(deployRoot) && !LauncherPaths.TryResolveInside(deployRoot, directory, out _))
            throw new InvalidDataException("仓库目录越界：构建的版本或构建号不合法");
        string root = string.IsNullOrWhiteSpace(deployRoot) ? directory : deployRoot;
        if (LauncherPaths.HasReparsePoint(root, directory) || Path.GetFileName(asset.FileName) != asset.FileName)
            throw new InvalidDataException("仓库目录越界或存在链接");
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, asset.FileName);
        string part = destination + ".part";

        static void CheckLeaf(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new InvalidDataException("下载文件或断点不能是链接或目录");
            }
            catch (FileNotFoundException) { } // A new download has neither file yet.
        }
        void ValidatePaths()
        {
            if (LauncherPaths.HasReparsePoint(root, directory))
                throw new InvalidDataException("仓库目录越界或存在链接");
            CheckLeaf(destination);
            CheckLeaf(part);
        }
        void PublishPartial(DateTime writeTime)
        {
            ValidatePaths();
            var current = new FileInfo(part);
            if (current.Length != asset.SizeBytes || current.LastWriteTimeUtc != writeTime)
                throw new InvalidDataException("断点已变化，请重新下载");
            cancellation.ThrowIfCancellationRequested();
            File.Move(part, destination, overwrite: true);
            progress?.Report((asset.SizeBytes, asset.SizeBytes));
        }

        using var package = await DownloadPackageCache.AcquireAsync(reusePackage ? asset.Sha256 : null, cancellation)
            .ConfigureAwait(false);
        // GUID staging directories are retired after every attempt. A single digest lease
        // owns the resumable bytes outside all build directories, including across repos.
        // Each caller still receives its own verified copy before this lease is released.
        if (resumeByDigest && package != null)
            part = Path.Combine(root, $".launchervi-{asset.Sha256.ToLowerInvariant()}.part");
        ValidatePaths();

        // This move completes the download. The installer checks cancellation again before publishing.
        async Task CachePublishedBuildAsync()
        {
            if (package is null || cancellation.IsCancellationRequested) return;
            try { await package.StoreAsync(destination, asset.SizeBytes, cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }

        if (File.Exists(destination))
        {
            var existing = new FileInfo(destination);
            if (existing.Length == asset.SizeBytes && await MatchesAsync(destination, asset.Sha256, cancellation)
                    .ConfigureAwait(false))
                return new RepositoryDownloadOutcome(destination, existing.Length, true);
            // Keep the installed file until a verified replacement can be moved into place.
        }

        if (package != null && await package.RestoreAsync(destination, asset.SizeBytes, cancellation, ValidatePaths)
            .ConfigureAwait(false))
        {
            if (trace != null) trace.Source = "cache";
            progress?.Report((asset.SizeBytes, asset.SizeBytes));
            return new RepositoryDownloadOutcome(destination, asset.SizeBytes, true);
        }

        long start = 0;
        if (File.Exists(part))
        {
            // Cancellation or a locked destination can leave the final bytes in
            // the partial. Only a full digest permits local recovery.
            var pending = new FileInfo(part);
            long partial = pending.Length;
            if (partial == asset.SizeBytes && IsSha256(asset.Sha256)
                && await MatchesAsync(part, asset.Sha256, cancellation).ConfigureAwait(false))
            {
                PublishPartial(pending.LastWriteTimeUtc);
                await CachePublishedBuildAsync().ConfigureAwait(false);
                return new RepositoryDownloadOutcome(destination, partial, true);
            }
            if (partial > 0 && partial < asset.SizeBytes)
                start = partial;
            else
                File.Delete(part);
        }

        var github = _consoleBase == ConsoleBase && IsSha256(asset.Sha256) && asset.GitHubRelease is { } release &&
            HostedDownloads.Release(release, asset.Sha256) ? release : null;
        var originUri = github ?? DownloadUri(asset.AssetId);
        TimeSpan timeout = idleTimeout ?? TimeSpan.FromSeconds(30);
        var original = github ?? (_consoleBase == ConsoleBase && IsSha256(asset.Sha256) ? asset.PublicR2Url : null);
        bool automatic = original != null && RepositoryDownloadRoutes.Automatic;
        var session = OnlineOperation.SessionToken;
        bool switched = false;
        bool triedCc = false;
        bool consoleUnavailable = false;
        Uri route = originUri;
        try
        {
            if (original != null)
            {
                var resolved = await RepositoryDownloadRoutes.ResolveAsync(original, asset.SizeBytes - start, cancellation,
                    onCcAttempt: () => { triedCc = true; if (trace != null) trace.Source = "cc"; }, sha256: asset.Sha256)
                    .ConfigureAwait(false);
                if (resolved != original) route = resolved;
                else switched = triedCc; // CC preflight already fell back to the console.
            }
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                bool mirror = route != originUri;
                try
                {
                    var attempt = await TransferAsync(route, mirror).ConfigureAwait(false);
                    if (attempt.Next is { } next)
                    {
                        // Both the response and the exclusive file handle have been disposed.
                        ValidatePaths();
                        if (new FileInfo(part).Length != attempt.Received)
                            throw new InvalidDataException("断点已变化，请重新下载");
                        start = attempt.Received;
                        route = next;
                        switched = true;
                        continue;
                    }
                    if (switched && trace != null) trace.Fallback = "succeeded";
                    return new RepositoryDownloadOutcome(destination, attempt.Received, false);
                }
                catch (Exception error) when (!mirror && !switched && !triedCc && automatic &&
                    github == null && original != null && IsConsoleOutage(error) &&
                    !cancellation.IsCancellationRequested && !session.IsCancellationRequested &&
                    !OnlineOperation.SessionToken.IsCancellationRequested && RepositoryDownloadRoutes.Automatic)
                {
                    // Only an explicitly public, hashed R2 asset on the official console
                    // reaches here. Never construct a mirror path from an asset ID.
                    ValidatePaths();
                    start = File.Exists(part) ? new FileInfo(part).Length : 0;
                    if (start >= asset.SizeBytes) throw;
                    var next = await RepositoryDownloadRoutes.ResolveAsync(original, asset.SizeBytes - start,
                        cancellation, forceCc: true, sha256: asset.Sha256).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    session.ThrowIfCancellationRequested();
                    if (next == original || !RepositoryDownloadRoutes.Automatic) throw;
                    route = next;
                    switched = true;
                    consoleUnavailable = true;
                }
                catch (Exception error) when (mirror && !cancellation.IsCancellationRequested &&
                    !OnlineOperation.SessionToken.IsCancellationRequested &&
                    (error is HttpRequestException or RepositoryMirrorQuotaException ||
                        automatic && error is RepositorySlowTransferException))
                {
                    if (!automatic && !(github != null && error is RepositoryNotMirroredException))
                    {
                        if (error is RepositoryMirrorQuotaException) throw;
                        throw new HttpRequestException("CC 下载失败，请稍后重试或切换到 R2。", null,
                            (error as HttpRequestException)?.StatusCode);
                    }
                    if (trace != null) trace.MirrorTransferFailed = error is HttpRequestException;
                    // A slow console can still resume after CC fails. A console
                    // that already failed this request must not be tried again.
                    if (consoleUnavailable) throw;
                    ValidatePaths();
                    start = File.Exists(part) ? new FileInfo(part).Length : 0;
                    if (start >= asset.SizeBytes) start = 0;
                    route = originUri;
                    switched = true;
                }
            }
        }
        catch
        {
            if (switched && trace != null) trace.Fallback = cancellation.IsCancellationRequested ? "cancelled" : "failed";
            throw;
        }

        async Task<PartResult> TransferAsync(Uri uri, bool mirror)
        {
            Task<PartResult> ReadAsync(long offset, bool retry) =>
                DownloadPartAsync(uri, asset, part, offset, mirror || github != null ? null : accessToken, progress,
                    cancellation, timeout, ValidatePaths, retry, mirror, trace, switched, automatic && !switched);
            var attempt = await ReadAsync(start, retry: false).ConfigureAwait(false);
            if (attempt.Delay is { } delay)
            {
                await Task.Delay(delay, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                ValidatePaths();
                if (attempt.Received > 0 && new FileInfo(part).Length != attempt.Received)
                    throw new InvalidDataException("断点已变化，请重新下载");
                attempt = await ReadAsync(attempt.Received, retry: true).ConfigureAwait(false);
            }
            if (attempt.Next != null) return attempt;
            ValidatePaths();
            var writeTime = File.GetLastWriteTimeUtc(part);
            if (!await MatchesAsync(part, asset.Sha256, cancellation).ConfigureAwait(false))
            {
                online.Complete(false);
                File.Delete(part);
                if (mirror) throw new HttpRequestException("CC 下载内容校验失败：SHA-256 不匹配");
                throw new InvalidDataException("下载内容校验失败：SHA-256 不匹配");
            }

            if (mirror || attempt.Meter != null) RepositoryDownloadRoutes.ReportRoute(mirror, switched, github != null);
            PublishPartial(writeTime);
            await CachePublishedBuildAsync().ConfigureAwait(false);
            attempt.Meter?.Complete();
            return attempt;
        }
    }

    private sealed class ResponseTimeoutException(string message = "下载响应超时，请重试。") : IOException(message);

    // Leave 503 and its Retry-After policy to the existing same-source retry.
    // Generic HTTP/IO errors can also mean rejected redirects, TLS or local disk errors.
    private static bool IsConsoleOutage(Exception error) => error is
        ResponseTimeoutException or
        HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError } or
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or (HttpStatusCode)520 or (HttpStatusCode)521 or
            (HttpStatusCode)522 or (HttpStatusCode)523 or (HttpStatusCode)524 };

    private static TimeSpan? RetryServiceUnavailable(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Retry-After", out var values)) return TimeSpan.FromMilliseconds(500);
        if (values.Count() != 1) return null;
        var retry = headers.RetryAfter;
        TimeSpan? delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
        // Leave long or unparseable server backoffs to an explicit user retry.
        if (delay is null || delay > TimeSpan.FromSeconds(5)) return null;
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    private static bool IsInterruptedRead(IOException error) =>
        error is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
        || error.InnerException is System.Net.Sockets.SocketException
            { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionReset
                or System.Net.Sockets.SocketError.ConnectionAborted or System.Net.Sockets.SocketError.TimedOut };

    private readonly record struct PartResult(long Received, TimeSpan? Delay = null, Uri? Next = null,
        RepositorySpeedMeter? Meter = null);

    private async Task<PartResult> DownloadPartAsync(Uri uri, RepositoryBuildAsset asset,
        string part, long start, string? accessToken, IProgress<(long Received, long Total)>? progress,
        CancellationToken cancellation, TimeSpan timeout, Action validatePaths, bool retry, bool mirror, RepositoryDownloadTrace? trace,
        bool switched, bool canSwitch)
    {
        if (trace != null) trace.Source = mirror ? "cc" : "console";
        Exception InvalidResponse(string message) =>
            mirror ? new HttpRequestException(message) : new InvalidDataException(message);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        Authorize(request, accessToken);
        using var ccClient = mirror ? RepositoryDownloadRoutes.CreateTransferClient(uri) : null;
        bool github = !mirror && uri == asset.GitHubRelease && HostedDownloads.Release(uri, asset.Sha256);
        using var upstream = github ? HostedDownloads.CreateClient(true) : null;
        if (mirror)
        {
            if (ccClient == null) throw new HttpRequestException("CC 文件地址无效。");
            validatePaths();
            RepositorySpeedMeter? parallelMeter = null;
            if (await RepositoryDownloadRoutes.TryParallelAsync(ccClient, uri, part, start, asset.SizeBytes,
                    asset.Sha256, progress, switched, timeout, cancellation,
                    onMeasured: value => parallelMeter = value).ConfigureAwait(false))
                return new(asset.SizeBytes, Meter: parallelMeter);
        }
        using var slot = mirror ? await RepositoryDownloadRoutes.EnterSlotAsync(cancellation).ConfigureAwait(false) : null;
        if (ccClient != null)
            await RepositoryDownloadRoutes.AttachTicketAsync(ccClient, request, cancellation).ConfigureAwait(false);
        if (start > 0)
            request.Headers.Range = new RangeHeaderValue(start, null);

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        async Task<HttpResponseMessage> GetHeadersAsync()
        {
            idle.CancelAfter(timeout);
            try
            {
                if (upstream != null)
                    return await HostedDownloads.SendAsync(upstream, uri, true, start, idle.Token).ConfigureAwait(false);
                return await (ccClient ?? _client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && idle.IsCancellationRequested)
            {
                if (mirror) throw new HttpRequestException("CC 下载响应超时，请重试。");
                throw new ResponseTimeoutException();
            }
            catch (IOException) when (mirror) { throw new HttpRequestException("CC 连接中断。"); }
            finally { idle.CancelAfter(Timeout.InfiniteTimeSpan); }
        }
        using var response = await GetHeadersAsync().ConfigureAwait(false);
        var origin = response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } actual
            ? actual.GetLeftPart(UriPartial.Authority) : null;
        if (trace != null && !mirror && origin != null)
            trace.Source = github ? "github" : origin switch
            {
                "https://dl.ramirinko.top" => "r2",
                ConsoleBase or "https://console.vi.ramirinko.top" => "console",
                _ => "unknown",
            };
        if (mirror && response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new RepositoryMirrorQuotaException();
        if (mirror && response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            throw new HttpRequestException($"CC 下载失败 HTTP {(int)response.StatusCode}", null, response.StatusCode);
        bool mayRetry = !retry && IsSha256(asset.Sha256)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback);
        if (mayRetry && response.StatusCode == HttpStatusCode.ServiceUnavailable
            && RetryServiceUnavailable(response.Headers) is { } delay)
            return new(start, delay);
        if (github && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests)
            throw new HttpRequestException($"GitHub HTTP {(int)response.StatusCode}", null, response.StatusCode);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new RepositoryAuthorizationException("启动器授权已失效，请重新登录");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw await QuotaExceededAsync(response, cancellation, timeout).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            validatePaths();
            if (!retry && !switched) File.Delete(part);
            throw new InvalidDataException("续传位置已失效，请重新下载");
        }
        // The console can return its own 404. Only a response from the public file
        // origin after following an official download redirect identifies R2.
        if (response.StatusCode == HttpStatusCode.NotFound &&
            string.Equals(uri.GetLeftPart(UriPartial.Authority), ConsoleBase, StringComparison.OrdinalIgnoreCase) &&
            response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } finalUri &&
            string.Equals(finalUri.GetLeftPart(UriPartial.Authority), "https://dl.ramirinko.top", StringComparison.OrdinalIgnoreCase))
            throw new RepositoryPublicDownloadNotFoundException();
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            throw new HttpRequestException($"下载失败 HTTP {(int)response.StatusCode}", null, response.StatusCode);

        bool resuming = response.StatusCode == HttpStatusCode.PartialContent;
        if (mirror && start > 0 && !resuming)
            throw new HttpRequestException("CC 未接受续传，已保留原断点。");
        if ((retry || switched) && start > 0 && !resuming)
            throw new InvalidDataException("服务器未接受续传，已保留原断点，请手动重试");
        if (resuming)
        {
            var range = response.Content.Headers.ContentRange;
            if (start == 0 || range is null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                || range.From != start || range.To != asset.SizeBytes - 1
                || (range.Length is long size && size != asset.SizeBytes))
                throw InvalidResponse("续传范围与请求不一致，已保留原断点");
        }

        long received = resuming ? start : 0;
        bool CanResume() => mayRetry && received > 0 && received < asset.SizeBytes
            && (resuming || response.Headers.AcceptRanges.Contains("bytes"));
        if (response.Content.Headers.ContentLength is long length && length != asset.SizeBytes - received)
            throw InvalidResponse($"下载体积 {length} 与预期剩余 {asset.SizeBytes - received} 不一致");
        // The request may have waited on headers while the directory changed.
        validatePaths();
        cancellation.ThrowIfCancellationRequested();
        var meter = mirror || github || origin == "https://dl.ramirinko.top" && _consoleBase == ConsoleBase
            ? new RepositorySpeedMeter(mirror, _speedClock) : null;
        await using (var target = new FileStream(part, resuming ? FileMode.Append : FileMode.Create, FileAccess.Write,
                         FileShare.None, 81920, useAsync: true))
        {
            idle.CancelAfter(timeout);
            Stream stream;
            try { stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && idle.IsCancellationRequested)
            {
                if (mirror) throw new HttpRequestException("CC 下载响应超时，请重试。");
                throw new ResponseTimeoutException();
            }
            catch (IOException) when (mirror) { throw new HttpRequestException("CC 连接中断。"); }
            await using var source = stream;
            using var body = new LauncherDownloadGate.Body(idle, timeout);
            byte[] buffer = new byte[81920];
            while (true)
            {
                // Scope recovery to the network read only, never file writes or callbacks.
                int read;
                try
                {
                    read = await body.ReadAsync(source, buffer).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && idle.IsCancellationRequested)
                {
                    if (CanResume() && !(mirror && canSwitch)) return new(received, TimeSpan.FromMilliseconds(500));
                    if (mirror) throw new HttpRequestException("CC 下载连接超时。");
                    throw new ResponseTimeoutException("下载连接超时，可以从已保存的进度重试。");
                }
                catch (IOException error) when (CanResume() && IsInterruptedRead(error))
                {
                    return new(received, TimeSpan.FromMilliseconds(500));
                }
                catch (IOException) when (mirror) { throw new HttpRequestException("CC 连接中断。"); }
                if (read == 0) break;
                if (read > asset.SizeBytes - received)
                    throw InvalidResponse("下载内容超过目录声明的大小");
                await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                received += read;
                if (meter != null) RepositoryDownloadRoutes.ReportRoute(mirror, switched, github);
                progress?.Report((received, asset.SizeBytes));
                if (meter?.Observe(read) == true && canSwitch && asset.SizeBytes - received > 1024 * 1024 &&
                    (resuming || response.Headers.AcceptRanges.Contains("bytes")) && RepositoryDownloadRoutes.Automatic)
                {
                    cancellation.ThrowIfCancellationRequested();
                    canSwitch = false;
                    // Keep the current stream open until CC has approved the remaining
                    // bytes. A denied or unavailable preflight must not interrupt R2.
                    var upstreamUri = asset.GitHubRelease ?? asset.PublicR2Url!;
                    var next = mirror ? asset.GitHubRelease ?? DownloadUri(asset.AssetId) :
                        await RepositoryDownloadRoutes.ResolveAsync(upstreamUri, asset.SizeBytes - received,
                            cancellation, forceCc: true, sha256: asset.Sha256).ConfigureAwait(false);
                    if (!mirror && next == upstreamUri) continue;
                    meter.Switched();
                    return new(received, Next: next);
                }
            }
        }

        cancellation.ThrowIfCancellationRequested();
        if (CanResume()) return new(received, TimeSpan.FromMilliseconds(500));
        if (received != asset.SizeBytes)
            throw InvalidResponse($"下载不完整：{received}/{asset.SizeBytes} 字节，已保留断点");
        return new(received, Meter: meter);
    }

    private static void Authorize(HttpRequestMessage request, string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    private static async Task<RepositoryQuotaException> QuotaExceededAsync(HttpResponseMessage response,
        CancellationToken cancellation, TimeSpan timeout)
    {
        int retryAfter = 60;
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta && delta.TotalSeconds > 0)
            retryAfter = (int)Math.Ceiling(delta.TotalSeconds);
        else if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
            retryAfter = Math.Max(1, (int)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        // The status alone proves the quota refusal. Don't hang on the optional details.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        idle.CancelAfter(timeout);
        RepositoryQuota? quota = null;
        try
        {
            string body = await response.Content.ReadAsStringAsync(idle.Token).ConfigureAwait(false);
            quota = RepositoryQuota.Parse(body);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && idle.IsCancellationRequested)
        {
            // Preserve Retry-After and report the quota without the optional remaining bytes.
        }
        string message = quota is null
            ? $"下载额度已用尽，约 {retryAfter} 秒后恢复"
            : $"下载额度已用尽（剩余 {FormatBytes(quota.RemainingBytes)}），约 {retryAfter} 秒后恢复";
        return new RepositoryQuotaException(retryAfter, quota, message);
    }

    internal static async Task<bool> MatchesAsync(string file, string sha256, CancellationToken cancellation)
    {
        if (sha256.Length == 0)
            return true;
        if (!IsSha256(sha256))
            return false;
        await using var stream = File.OpenRead(file);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSha256(string value) =>
        value.Length == 64 && value.All(character => Uri.IsHexDigit(character));

    internal static string FormatQuota(RepositoryQuota? quota) => quota is null
        ? string.Empty
        : $"{FormatBytes(quota.RemainingBytes)} / {FormatBytes(quota.LimitBytes)}";

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB"];
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit += 1;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }
}
