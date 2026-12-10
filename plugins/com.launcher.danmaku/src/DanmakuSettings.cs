using System.Globalization;
using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 弹幕外观与过滤配置。
///
/// 存的是插件自己的 <see cref="IPluginSettings"/>（<c>plugins/com.launcher.danmaku/settings.json</c>），
/// 键名就是常量名，玩家可以直接改文件。读取时一律夹到安全区间：字号 50–200%、透明度 0–1、
/// 速度 60–600 px/s，坏值不会把渲染搞崩（也不会出现字号 0 那种「一条都看不见」的玄学故障）。
/// </summary>
internal sealed class DanmakuSettings
{
    /// <summary>官方弹幕流。改这个值就能把插件指向镜像或本地调试服务。</summary>
    internal const string DefaultStreamUrl = "https://vi.ramirinko.top/api/danmaku/events";

    private const string KeyFontScale = "fontScale";
    private const string KeyOpacity = "opacity";
    private const string KeyLanes = "lanes";
    private const string KeySpeed = "speed";
    private const string KeyShowGuests = "showGuests";
    private const string KeyBlockedWords = "blockedWords";
    private const string KeyStreamUrl = "streamUrl";
    internal const string KeyGroupTag = "groupTag";

    /// <summary>
    /// 设置项：管理面板「人工复核」上次停留的筛选（<c>pending</c> / <c>released</c> / <c>banned</c>）。
    /// 只有管理员会读到它，普通玩家这份键一直是默认值。
    /// </summary>
    internal const string KeyModerationFilter = "moderationFilter";

    private readonly IPluginSettings _store;

    internal DanmakuSettings(IPluginSettings store)
    {
        _store = store;
        Reload();
    }

    /// <summary>字号百分比（100 = 14px，与 WinUI 卡片正文一致）。</summary>
    internal double FontScale { get; private set; } = 100;

    /// <summary>弹幕卡片底色不透明度（0–1），只影响卡片背景，文字始终清晰。</summary>
    internal double Opacity { get; private set; } = 0.72;

    /// <summary>最大同屏条数 / 滚动轨道数；0 = 按窗口高度自动算。</summary>
    internal int Lanes { get; private set; }

    /// <summary>速度（px/秒，在 WinUI 卡片流中同时调节停留节奏）。</summary>
    internal double Speed { get; private set; } = 220;

    /// <summary>是否显示游客（未注册、无身份的匿名弹幕）。</summary>
    internal bool ShowGuests { get; private set; } = true;

    /// <summary>屏蔽词，命中即丢弃（服务端已经过滤过一轮，这里是玩家自己那份）。</summary>
    internal IReadOnlyList<string> BlockedWords { get; private set; } = [];

    internal string StreamUrl { get; private set; } = DefaultStreamUrl;

    /// <summary>发弹幕时附带的群号标签（1–8；0 = 不附带）。</summary>
    internal int GroupTag { get; private set; }

    internal double FontSize => Math.Round(14 * (FontScale / 100), 1);

    /// <summary>Re-read every value from the store (after a hand edit, or on a new mount).</summary>
    internal void Reload()
    {
        FontScale = Clamp(_store.GetNumber(KeyFontScale, 100), 50, 200);
        Opacity = Clamp(_store.GetNumber(KeyOpacity, 0.72), 0, 1);
        Lanes = (int)Clamp(_store.GetNumber(KeyLanes, 0), 0, 24);
        Speed = Clamp(_store.GetNumber(KeySpeed, 220), 60, 600);
        ShowGuests = _store.GetFlag(KeyShowGuests, true);

        string blocked = _store.Get(KeyBlockedWords, string.Empty);
        BlockedWords = blocked
            .Split([',', '，', '|', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(word => word.Length > 0)
            .ToArray();

        string url = _store.Get(KeyStreamUrl, DefaultStreamUrl).Trim();
        StreamUrl = url.Length > 0 && Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
                    (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp)
            ? url
            : DefaultStreamUrl;

        GroupTag = (int)Clamp(_store.GetNumber(KeyGroupTag, 0), 0, 8);
    }

    /// <summary>
    /// Write the defaults out once. The file is the only settings UI this plugin has, so it
    /// has to exist with every key spelled out instead of appearing only after the player
    /// guesses a key name.
    /// </summary>
    internal void EnsureDefaultsWritten()
    {
        const string missing = "\0";
        bool dirty = false;

        if (_store.Get(KeyFontScale, missing) == missing) { _store.SetNumber(KeyFontScale, 100); dirty = true; }
        if (_store.Get(KeyOpacity, missing) == missing) { _store.SetNumber(KeyOpacity, 0.72); dirty = true; }
        if (_store.Get(KeyLanes, missing) == missing) { _store.SetNumber(KeyLanes, 0); dirty = true; }
        if (_store.Get(KeySpeed, missing) == missing) { _store.SetNumber(KeySpeed, 220); dirty = true; }
        if (_store.Get(KeyShowGuests, missing) == missing) { _store.SetFlag(KeyShowGuests, true); dirty = true; }
        if (_store.Get(KeyBlockedWords, missing) == missing) { _store.Set(KeyBlockedWords, string.Empty); dirty = true; }
        if (_store.Get(KeyStreamUrl, missing) == missing) { _store.Set(KeyStreamUrl, DefaultStreamUrl); dirty = true; }
        if (_store.Get(KeyGroupTag, missing) == missing) { _store.SetNumber(KeyGroupTag, 0); dirty = true; }
        if (_store.Get(KeyModerationFilter, missing) == missing) { _store.Set(KeyModerationFilter, "pending"); dirty = true; }

        if (dirty)
            _store.Save();
    }

    internal bool IsBlocked(string text)
    {
        foreach (string word in BlockedWords)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static double Clamp(double value, double min, double max) =>
        double.IsNaN(value) ? min : Math.Min(max, Math.Max(min, value));

    internal string Describe() => string.Format(CultureInfo.InvariantCulture,
        "字号 {0:0}% · 透明度 {1:0.##} · 轨道 {2} · 速度 {3:0}px/s · 游客 {4} · 屏蔽词 {5} 个",
        FontScale, Opacity, Lanes == 0 ? "自动" : Lanes.ToString(CultureInfo.InvariantCulture),
        Speed, ShowGuests ? "显示" : "隐藏", BlockedWords.Count);
}
