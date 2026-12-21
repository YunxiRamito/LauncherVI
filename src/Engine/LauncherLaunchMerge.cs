namespace LauncherVI.Engine;

/// <summary>
/// One written-down place for the launch-argument precedence.
///
/// A launch is built from three sources that can describe the same thing:
///
/// <list type="number">
/// <item><b>Contract</b> — <c>version.json</c>: default args/env, plus optional "preset" settings
///   that mirror the 启动参数 page (resolution, DLSS, frame generation…).</item>
/// <item><b>Adapter</b> — <c>adapters.json</c>: what a port accepts (<c>supportsSet</c>, <c>guiOnly</c>).</item>
/// <item><b>Port profile</b> — <c>launch-profiles.json</c>: the per-port options the player picks in
///   设置 → 启动参数 → 专项配置档 (INI / env / CLI / theme sync / sidecars).</item>
/// </list>
///
/// <para>The precedence these classes implement, highest first:</para>
///
/// <list type="number">
/// <item><b>Port profile option</b> — the player chose it for this port, so it wins over everything
///   the contract guessed. Implemented by <see cref="LauncherPortProfiles.ApplyToLaunchPlan"/>
///   overwriting the same key.</item>
/// <item><b>Contract preset</b> — the 启动参数 page values, applied inside
///   <see cref="LauncherVersionContract.BuildLaunchPlan"/> when there is no port profile.</item>
/// <item><b>Contract default</b> — what <c>version.json</c> ships when nobody overrides anything.</item>
/// </list>
///
/// <para>There is one deliberate inversion: <b>protected env keys</b>. When the contract preset path
/// emitted an env var for a setting the player explicitly enabled (<c>--set FOO=bar</c> semantics),
/// the port profile must not silently overwrite the same variable — the player asked for that value
/// twice, in two places, and the preset wins because it is the more specific statement.
/// <see cref="ProtectedEnvKeysFor"/> builds that set.</para>
///
/// <para>When a port profile exists the contract presets are switched off entirely
/// (<see cref="AppliesContractPresets"/>) — otherwise the same setting would be pushed twice:
/// once as contract argv/env, once as profile argv/env, and the last writer would depend on
/// ordering rather than on policy.</para>
/// </summary>
internal static class LauncherLaunchMerge
{
    /// <summary>
    /// Source names in descending precedence. Kept as data so a log line, a doc generator or a
    /// future merge test can print the policy instead of re-deriving it from control flow.
    /// </summary>
    internal static readonly string[] PrecedenceOrder =
    [
        "端口配置档（玩家选择）",
        "契约预设（启动参数页）",
        "契约默认值（version.json）",
    ];

    /// <summary>
    /// Contract presets apply only when the port has no profile of its own <em>and</em> the player
    /// turned the override on for this repository.
    /// </summary>
    internal static bool AppliesContractPresets(bool hasPortProfile, bool overrideGameSettings)
        => !hasPortProfile && overrideGameSettings;

    /// <summary>Maps a frame-generation choice to the runtime extra that implements it.</summary>
    internal static string? ExtraIdForFramegenType(string? fgType) =>
        string.Equals(fgType, "fsr", StringComparison.OrdinalIgnoreCase)
        || string.Equals(fgType, "fsr4", StringComparison.OrdinalIgnoreCase)
            ? "fsr"
            : string.Equals(fgType, "dlss", StringComparison.OrdinalIgnoreCase) ? "streamline" : null;

    /// <summary>
    /// Env vars the port profile must not overwrite: the ones the contract preset path emitted for
    /// <c>--set</c> entries, which only exist when the port does not accept <c>--set</c> itself
    /// (otherwise they travel through argv and cannot collide with env).
    /// </summary>
    internal static HashSet<string>? ProtectedEnvKeysFor(
        bool supportsSet, IEnumerable<string> enabledSetNames)
    {
        if (supportsSet)
            return null;
        var keys = new HashSet<string>(enabledSetNames, StringComparer.OrdinalIgnoreCase);
        return keys.Count == 0 ? null : keys;
    }

    /// <summary>Human-readable precedence, for logs and documentation.</summary>
    internal static string DescribePrecedence() => string.Join(" > ", PrecedenceOrder);

    // ---- LEONIDA 画面参数映射 ------------------------------------------------------
    //
    // 没有端口配置档的 leonida 家族端口走这一套（有配置档的走 launch-profiles.json 的
    // renderScale/upscale 选项）。这两份是同一件事的两份实现，已经漂移过一次：
    // balanced 这里曾写成 0.6，而配置档里是 DLSS 官方的 0.58。把它们放在一个纯文件里，
    // 测试能直接钉住每个档位，将来数据化时也只删这一处。

    /// <summary>DLSS 档位 → LEONIDA_RENDER_SCALE。返回空串表示不设置该变量。</summary>
    internal static string LeonidaRenderScale(string dlss, string res)
    {
        string mode = (dlss ?? string.Empty).Trim().ToLowerInvariant();
        return mode switch
        {
            "dlaa" => "1",
            "quality" => "0.6667",
            "balanced" => "0.58",
            "performance" => "0.5",
            "ultraperformance" => "0.3333",
            // 关掉超分但选了 1080to1440 档：端口自己按 0.75 渲染再放大。
            "off" when string.Equals(res, "1080to1440", StringComparison.OrdinalIgnoreCase) => "0.75",
            _ => string.Empty,
        };
    }

    /// <summary>分辨率档位 → LEONIDA_OUTPUT；显式「宽x高」原样透传，未知档位返回空串。</summary>
    internal static string LeonidaOutput(string res)
    {
        string value = (res ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "720" => "1280x720",
            "1080" => "1920x1080",
            "1440" or "1080to1440" => "2560x1440",
            "4k" => "3840x2160",
            _ when value.Contains('x', StringComparison.Ordinal) => value,
            _ => string.Empty,
        };
    }

    /// <summary>帧率上限：0 或 ≥1000 表示不封顶。</summary>
    internal static string LeonidaFpsCap(int fps) =>
        fps is <= 0 or >= 1000 ? "0" : fps.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>VSync → LEONIDA_TEARING；adapter/adaptive 等未知值返回 null（不设置）。</summary>
    internal static string? LeonidaTearing(string? vsync)
    {
        string mode = (vsync ?? string.Empty).Trim().ToLowerInvariant();
        return mode switch
        {
            "off" => "1",
            "on" => "0",
            _ => null,
        };
    }

    /// <summary>光追档位非 off/空 → 打开硬件光追。</summary>
    internal static bool LeonidaRayTracingEnabled(string? rayTracing)
    {
        string mode = (rayTracing ?? string.Empty).Trim();
        return mode.Length > 0 && !string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase);
    }
}
