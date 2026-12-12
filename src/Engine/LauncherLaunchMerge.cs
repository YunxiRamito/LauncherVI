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
}
