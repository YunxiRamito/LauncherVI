namespace LauncherVI.Engine;

// Deliberately minimal profile. No INI files or live port metadata are accessed.
internal sealed record PortProfileChoice(string Value);
internal sealed record PortProfileOption(string Key, string Target, params PortProfileChoice[] Choices)
{
    internal string DefaultValue => "default";
    internal string DefaultAlias => "";
    internal string Section => "picture";
    internal string TargetKey => Key;
    internal bool AtLaunch => false;
    internal string Kind => "select";
    internal bool IsIniBacked => Target == "ini";
}
internal sealed record PortLaunchProfile(string Id, params PortProfileOption[] Options)
{
    internal PortLaunchProfile Storage => this;
    internal PortLaunchProfile? SettingsIni => Id == "vodka" ? this : null;
    internal string Delimiter => " = ";
    internal IEnumerable<PortProfileOption> AllOptions() => Options;
}
internal static class LauncherPortIniStore
{
    internal const string DefaultTitleId = "mock";
    internal static string ResolveSettingsIniPath(PortLaunchProfile p, string installDir) =>
        Path.Combine(installDir, "picture.ini");
}
internal sealed class PortIniDocument
{
    internal static PortIniDocument Parse(string value, string delimiter) => new();
}
internal static class LauncherPortProfiles
{
    internal static bool IsBooleanKind(string kind) => false;
    internal static bool MatchesEmittedOption(PortProfileOption option, string value, LaunchPlan plan) =>
        GameSettingPins.ExplicitValue(option.TargetKey, plan.Env, plan.Args) == value;
    internal static string ResolveEffectiveValue(PortLaunchProfile p, PortProfileOption o, IReadOnlyDictionary<string, string> stored,
        object? ini) => stored.GetValueOrDefault(o.Key, o.DefaultValue);
}
