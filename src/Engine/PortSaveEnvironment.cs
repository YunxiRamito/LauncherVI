namespace LauncherVI.Engine;

// Older launch plans also contain a prefix derived from the executable. Keep those
// aliases within their own runtime, regardless of environment insertion order.
internal static class PortSaveEnvironment
{
    private const string DataSuffix = "_DATA_DIR";
    private const string HomeSuffix = "_HOME";

    internal static string RuntimePrefix(string prefix) => prefix.ToUpperInvariant() switch
    {
        "COROQENGINE" => "COROQ",
        "VICTORYAMD" => "BOGDY",
        "SUSPECTCLASSIC" or "VICTORYSUSPECT" => "SUSPECT",
        "VODKA" or "VODKACONTINUED" or "TEQUILA" => "LARP",
        var other => other,
    };

    internal static string DefaultDataRoot(string prefix, string home) =>
        prefix is "COROQ" or "BEER" or "CLANCY" or "LARP" ? home : Path.Combine(home, "data");

    internal static bool RouteProfile(Dictionary<string, string> env, string home, string prefix)
    {
        string owner = RuntimePrefix(prefix);
        bool isolated = owner is "COROQ" or "BOGDY" or "SUSPECT" or "LARP" or "BEER" or "CLANCY"
            or "VICTORY" or "DARNER" or "YUKIBARE" or "LEONIDA";
        var keys = new List<string>();
        foreach ((string key, string value) in env)
        {
            bool data = key.EndsWith(DataSuffix, StringComparison.OrdinalIgnoreCase);
            if (!data && !key.EndsWith(HomeSuffix, StringComparison.OrdinalIgnoreCase)) continue;
            string port = RuntimePrefix(data ? key[..^DataSuffix.Length] : key[..^HomeSuffix.Length]);
            // Legacy custom commands can intentionally configure multiple layouts.
            if (port == owner || (!isolated && port is "LARP" or "LEONIDA" or "DARNER"))
                keys.Add(key);
            else if (data && !string.IsNullOrWhiteSpace(value))
                return false;
        }
        if (keys.Count == 0) return false;
        string root = Path.Combine(home, "data");
        foreach (string key in keys)
            env[key] = key.EndsWith(HomeSuffix, StringComparison.OrdinalIgnoreCase) ? home : root;
        if (isolated && !keys.Contains(owner + DataSuffix, StringComparer.OrdinalIgnoreCase))
            env[owner + DataSuffix] = root;
        return true;
    }

    // A missing data variable falls back to HOME. Conflicting owners have no safe
    // destination for slot activation, cloud backups or a home-page preview.
    internal static bool TryDataRoot(IReadOnlyDictionary<string, string> env, out string? root)
    {
        root = null;
        foreach ((string key, string value) in env)
        {
            if (!key.EndsWith(DataSuffix, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(value))
                continue;
            string actual = RuntimePrefix(key[..^DataSuffix.Length]) + DataSuffix;
            if (!key.Equals(actual, StringComparison.OrdinalIgnoreCase) && env.Any(pair =>
                pair.Key.Equals(actual, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value)))
                continue;
            if (root is not null && !StringComparer.OrdinalIgnoreCase.Equals(root, value)) return false;
            root = value;
        }
        return true;
    }
}
