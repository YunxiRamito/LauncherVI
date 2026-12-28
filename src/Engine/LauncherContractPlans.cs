namespace LauncherVI.Engine;

/// <summary>一次启动要跑的东西：exe、argv、环境、工作目录。全部是已展开的真实值。</summary>
internal sealed class LaunchPlan
{
    internal string Exe { get; init; } = string.Empty;
    internal List<string> Args { get; init; } = [];
    internal Dictionary<string, string> Env { get; init; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> Context { get; init; } = new(StringComparer.Ordinal);
    internal List<string> Notes { get; init; } = [];
    internal string Workdir { get; init; } = string.Empty;

    // --set applies to the launcher section only. The last assignment wins.
    internal static string? ArgumentValue(string name, IReadOnlyList<string>? args)
    {
        if (args is null) return null;
        string? requested = null;
        for (int i = 0; i < args.Count && args[i] != "--"; i++)
        {
            string assignment;
            if (args[i] == "--set" && i + 1 < args.Count) assignment = args[++i];
            else if (args[i].StartsWith("--set=", StringComparison.Ordinal)) assignment = args[i][6..];
            else continue;
            if (assignment.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                requested = assignment[(name.Length + 1)..];
        }
        return requested;
    }
}

/// <summary>一次预编译要跑的东西：入口、参数、环境、工作目录与缓存目录。</summary>
internal sealed class PrecompilePlan
{
    internal string Exe { get; init; } = string.Empty;
    internal List<string> Args { get; init; } = [];
    internal Dictionary<string, string> Env { get; init; } = new(StringComparer.Ordinal);
    internal string Workdir { get; init; } = string.Empty;
    internal string CacheDir { get; init; } = string.Empty;
    internal string Notes { get; init; } = string.Empty;
    /// <summary>为 true 时预编译失败将终止启动；默认 false（记 warn 并继续启动游戏）。</summary>
    internal bool RequireBeforeLaunch { get; init; }
}
