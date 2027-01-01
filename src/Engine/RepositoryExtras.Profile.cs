using System.Text.Json;

namespace LauncherVI.Engine;

internal static partial class RepositoryExtras
{
    /// <summary>设置里每条 extras 的结算状态键前缀；后面直接接契约里的 id。</summary>
    internal const string StateKeyPrefix = "extra.";

    /// <summary>「记住我的选择」标记：值为 <c>1</c> 时下次启动不再弹清单，直接按上次的勾选处理。</summary>
    internal const string RememberKey = StateKeyPrefix + "remember";

    /// <summary>上次勾选的 extras id（逗号分隔），与 <see cref="RememberKey"/> 配套。</summary>
    internal const string ChosenKey = StateKeyPrefix + "chosen";

    /// <summary>上次明确取消勾选的 extras id（逗号分隔）；新出现的条目则按类别默认处理。</summary>
    internal const string UnchosenKey = StateKeyPrefix + "unchosen";

    /// <summary>把逗号分隔的 id 串解析成集合（空串得到空集合）。</summary>
    internal static HashSet<string> ParseIdList(string? value) =>
        new((value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

    internal const string ModsKey = "rememberMods";
    internal const string RemoveOldKey = StateKeyPrefix + "removeOldAfterUpdate";
    internal const string PreviousBuildKey = StateKeyPrefix + "previousBuild";
    internal static bool RemoveOldEnabled(IReadOnlyDictionary<string, string> profile) =>
        profile.GetValueOrDefault(RemoveOldKey) == "1";

    private const string ChoicePrefix = StateKeyPrefix + "selection.";
    internal static string ChoiceScope(string version, string buildId) => ChoicePrefix +
        Convert.ToHexString(JsonSerializer.SerializeToUtf8Bytes(new[] { version.ToUpperInvariant(), buildId.ToUpperInvariant() })) + ".";

    internal static Dictionary<string, string> ChoicesFor(IReadOnlyDictionary<string, string> profile,
        string scope, bool allowLegacy = false)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in profile)
            if (key.StartsWith(scope, StringComparison.OrdinalIgnoreCase)) result[key[scope.Length..]] = value;
        // 老配置没有构建号，只在原有活动版本首次读取时沿用，不能给新部署的版本套用。
        if (allowLegacy && !profile.Keys.Any(k => k.StartsWith(ChoicePrefix, StringComparison.OrdinalIgnoreCase)))
            foreach (string key in new[] { RememberKey, ChosenKey, UnchosenKey })
                if (profile.TryGetValue(key, out var value)) result[key] = value;
        return result;
    }

    internal static void SaveChoices(Dictionary<string, string> profile, string scope,
        IReadOnlyDictionary<string, string> choices)
    {
        foreach (var key in profile.Keys.Where(k => k.StartsWith(scope, StringComparison.OrdinalIgnoreCase)).ToArray())
            profile.Remove(key);
        foreach (var (key, value) in choices) profile[scope + key] = value;
    }

    internal static bool HasChoices(IReadOnlyDictionary<string, string> profile) => profile.Any(pair =>
        pair.Value == "1" && (pair.Key.Equals(RememberKey, StringComparison.OrdinalIgnoreCase) ||
        pair.Key.StartsWith(ChoicePrefix, StringComparison.OrdinalIgnoreCase) &&
        pair.Key.EndsWith("." + RememberKey, StringComparison.OrdinalIgnoreCase)));

    internal static HashSet<string>? MigrationExclusions(IReadOnlyDictionary<string, string> profile)
    {
        if (profile.GetValueOrDefault(RememberKey) != "1") return null;
        return ParseIdList(profile.GetValueOrDefault(UnchosenKey))
            .Where(id => id.StartsWith("mod:", StringComparison.OrdinalIgnoreCase))
            .Select(id => id[4..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>remember / chosen / unchosen are user preferences, not per-component install state.</summary>
    internal static bool IsExtraPreferenceKey(string key) =>
        key.StartsWith(ChoicePrefix, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, RememberKey, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, ChosenKey, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, UnchosenKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Removes component settlement states from a launch profile while keeping the persisted
    /// remember/chosen/unchosen preferences. When <paramref name="onlyIds"/> is given, only
    /// those component states are removed.
    /// </summary>
    internal static bool RemoveExtraStates(Dictionary<string, string> profile, IEnumerable<string>? onlyIds = null)
    {
        HashSet<string>? targetKeys = onlyIds is null
            ? null
            : new HashSet<string>(onlyIds.Select(StateKey), StringComparer.OrdinalIgnoreCase);
        bool removed = false;
        foreach (string key in profile.Keys.ToList())
        {
            bool isState = key.StartsWith(StateKeyPrefix, StringComparison.OrdinalIgnoreCase)
                && !key.Equals(RemoveOldKey, StringComparison.OrdinalIgnoreCase)
                && !key.Equals(PreviousBuildKey, StringComparison.OrdinalIgnoreCase)
                && (targetKeys is not null || !IsExtraPreferenceKey(key));
            if (isState && (targetKeys is null || targetKeys.Contains(key)))
            {
                profile.Remove(key);
                removed = true;
            }
        }
        return removed;
    }

    internal static string StateKey(string id) => StateKeyPrefix + id;
}
