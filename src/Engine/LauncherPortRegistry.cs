using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// 端口画像的单一来源。
///
/// 「这个仓库属于哪个家族、它的主进程叫什么、存档写在哪个 home、无窗口模式用哪个 exe」
/// 这四个问题以前分散在四份手写清单里：
/// <list type="bullet">
/// <item><c>LauncherSaves</c> 的 <c>PortHints</c>（repo → 存档 home）</item>
/// <item><c>LauncherPipelineWarmup.IsLarpRepo</c>（repo → larp 家族）</item>
/// <item><c>LauncherWorkshopStore</c> 的进程名表（Mod 目标进程）</item>
/// <item><c>LauncherHeadless</c> 的 <c>Known</c> 表（无窗口入口 exe）</item>
/// </list>
/// 新增一个端口要同时命中四张表才算「完整支持」，漏一张就是某个功能静默失效
/// （比如工作坊漏了 foxhound，那个端口就装不了 Mod，而且不会报错）。
///
/// 现在表住在这里，四处只做查询。改端口信息时只改这个文件。
/// </summary>
internal static class LauncherPortRegistry
{
    // Nerr 7.x ships a desktop entry point, while the 5.x/6.x releases run larp.exe directly.
    internal static bool IsNerrNative(string? repo, string? version) =>
        string.Equals(repo, "kodachromez/nerr-kodachrome", StringComparison.OrdinalIgnoreCase)
        && Version.TryParse(version?.TrimStart('v', 'V'), out var parsed) && parsed.Major == 7;

    private static string RepositoryName(string? repo)
    {
        string trimmed = repo?.Trim() ?? string.Empty;
        return trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    internal static bool IsEngineHook(string? repo) =>
        RepositoryName(repo).Equals("enginehook", StringComparison.OrdinalIgnoreCase);

    internal static bool UsesVersionIsolatedCache(string? repo, string mode) =>
        mode == "perPort" && !IsEngineHook(repo);

    // Suspect and Beer share the pipeline layout, not LARP launch arguments or crash recovery.
    internal static bool UsesLarpPipeline(string? repo)
    {
        if (IsLarpFamily(repo))
            return true;
        string name = RepositoryName(repo);
        return name.Equals("Suspect", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Beer", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool UsesEngineHookSaveLayout(string? repo) => IsEngineHook(repo);

    /// <summary>端口主进程名（大小写不敏感），工作坊用它判断 Mod 该挂到哪个进程。</summary>
    internal static readonly string[] KnownProcessNames =
    [
        "larp",
        "vodka",
        "vodka-continued",
        "tequila",
        "clancy",
        "beer",
        "coroq-engine",
        "wingvin",
        "yukibare",
        "minixs",
        "darner",
        "victory",
        "victory-amd",
        "revictory",
        "leonida",
        "vida",
        "mandy",
        "jaxe",
        "foxhound",
        "enginehook",
        "suspect-classic",
        "victory-suspect",
        "game_scarlett_master",
    ];

    /// <summary>存档 home 目录名：<c>Saved Games\&lt;home&gt;</c> 或 <c>LocalAppData\&lt;home&gt;</c>。</summary>
    internal static readonly string[] KnownSaveHomes =
    [
        "darner", "KLBF Lab", "victory", "ScarlettPort", "leonida", "ztrx", "larp", "jaxe", "foxhound", "enginehook", "Suspect", "beer", "Coroq", "yukibare",
    ];

    /// <summary>仓库名 → 存档 home。顺序有意义：先命中先用。</summary>
    private static readonly (Regex Pattern, string Home)[] SaveHomeHints =
    [
        (new Regex(@"(^|/)enginehook$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "enginehook"),
        (new Regex(@"(larp|delusion|vodka|minixs|\bnerr\b|nerr-|tequila)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "larp"),
        (new Regex("suspect", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Suspect"),
        (new Regex(@"(^|/)beer$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "beer"),
        (new Regex(@"(^|/)coroq$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Coroq"),
        (new Regex(@"(^|/)yukibare$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "yukibare"),
        (new Regex("(mandy|leonida)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "leonida"),
        (new Regex("jaxe", RegexOptions.IgnoreCase | RegexOptions.Compiled), "jaxe"),
        (new Regex("foxhound", RegexOptions.IgnoreCase | RegexOptions.Compiled), "victory"),
        (new Regex("darner", RegexOptions.IgnoreCase | RegexOptions.Compiled), "darner"),
        (new Regex("klbf", RegexOptions.IgnoreCase | RegexOptions.Compiled), "KLBF Lab"),
        (new Regex("scarlett", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ScarlettPort"),
        (new Regex("ztrx", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ztrx"),
        (new Regex("(victory|victoria|vividia|vice-?tay|yuk1|lnx|vi$|^vi)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "victory"),
    ];

    /// <summary>无窗口运行的候选入口：仓库名命中正则时，用哪个 exe、带什么参数。</summary>
    internal static readonly (Regex Pattern, string Relative, string[] Args, string Note)[] HeadlessCandidates =
    [
        (new Regex(@"^(?:wingvindev[_-])?wingvin$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "WingVIn.exe", ["run", "--game", "{gameDir}"],
            "WingVIn.exe run --game <dir>"),
        (new Regex("scarlettport", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "runtime/ScarlettPort-Runtime.exe", ["run", "{gameExe}", "--execute"],
            "ScarlettPort.exe 只是窗口，runtime/ScarlettPort-Runtime.exe 才能无界面运行"),
        (new Regex("leonida", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "leonida/leonida.exe", ["run", "{gameExe}", "--execute"],
            "leonida.exe run <exe> --execute"),
        (new Regex("xsemu", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "XSEmu.exe", ["run", "{gameExe}", "--execute"],
            "XSEmu 自带命令行运行器"),
        (new Regex("percyscarlett", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "PercyScarlett-runtime/victory.exe", ["play", "{gameExe}"],
            "PercyScarlett 的运行时是 victory 同源 CLI"),
        (new Regex("victory|cool[_-]?fox|victory-nvidia", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "victory.exe", ["play", "{gameExe}"],
            "victory play <exe>"),
    ];

    /// <summary>larp 家族（larp / larp-amd / Larp-D / CNF-Larp / DelusionFix / VODKA / Tequila / LarpSandwich / MiniXS / nerr / GimzzyLarp / larpcity-neo / victory-bogdy 等）。</summary>
    internal static bool IsLarpFamily(string? repo)
    {
        string name = RepositoryName(repo);
        return name.Equals("larp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("larp-amd", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("larp-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("larpcity", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-larp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("larp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("LarpSandwich", StringComparison.OrdinalIgnoreCase)
            || name.Equals("DelusionFix", StringComparison.OrdinalIgnoreCase)
            || name.Equals("vodka", StringComparison.OrdinalIgnoreCase)
            || name.Equals("vodka-continued", StringComparison.OrdinalIgnoreCase)
            || name.Equals("vodka-rdna", StringComparison.OrdinalIgnoreCase)
            || name.Equals("tequila", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MiniXS", StringComparison.OrdinalIgnoreCase)
            || name.Equals("nerr-kodachrome", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("nerr-", StringComparison.OrdinalIgnoreCase)
            || name.Equals("victory-bogdy", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>仓库名对应的存档 home；未知仓库返回空串。</summary>
    internal static string SaveHomeFor(string? repo)
    {
        string name = repo ?? string.Empty;
        if (name.Length == 0)
            return string.Empty;
        foreach (var (pattern, home) in SaveHomeHints)
        {
            if (pattern.IsMatch(name))
                return home;
        }
        return string.Empty;
    }

    /// <summary>
    /// 显式设置 <c>*_DATA_DIR={dataDir}</c> 的端口（larp 全系、ProjectLeonida/mandy、Beer 与 Coroq）把存档直接写在
    /// <c>&lt;dataDir&gt;/&lt;titleId&gt;/saves</c>，中间不套 <c>data/</c>。
    /// </summary>
    internal static bool UsesDirectDataDir(string? repo) =>
        SaveHomeFor(repo) is "larp" or "leonida" or "beer" or "Coroq";
}
