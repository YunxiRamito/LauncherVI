using System.Diagnostics;
using System.Text;

namespace LauncherVI.Engine;

internal static class LauncherHttpAccess
{
    internal static HttpClient Client { get; } = new(new HttpClientHandler { UseProxy = false });
}

internal static class LauncherLog
{
    internal static void Write(string category, string message) => Console.WriteLine($"[{category}] {message}");
}

internal sealed class InstalledPort
{
    public string Repo { get; set; } = "";
    public string PortDir { get; set; } = "";
    public string Version { get; set; } = "";
    public string Exe { get; set; } = "";
    public string Source { get; set; } = "";
    public string DeployedAt { get; set; } = "";
}

internal sealed class LauncherSettings
{
    internal SaveSettings Saves { get; } = new();
    internal UiSettings Ui { get; } = new();

    // LauncherSaves 现在也会扫游戏目录（PR #47），桩里得有这个字段。
    internal string GameDir { get; set; } = string.Empty;
    internal string GameExe { get; set; } = string.Empty;
    internal string ShaderRoot { get; set; } = string.Empty;
    internal Dictionary<string, InstalledPort> Installed { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    internal string EffectiveShaderDir => !string.IsNullOrWhiteSpace(ShaderRoot)
        ? ShaderRoot
        : string.IsNullOrWhiteSpace(GameDir)
            ? string.Empty
            : Path.Combine(GameDir, "cache");
    internal InstalledPort? FindInstalled(string? repo) =>
        string.IsNullOrWhiteSpace(repo) || !Installed.TryGetValue(repo, out var entry) ? null : entry;
}

internal sealed class UiSettings
{
    internal bool LogMode { get; set; }
}

internal static class LauncherRuntime
{
    internal static LauncherSettings Settings { get; } = new();
}

internal static class LauncherExe
{
    internal static Process StartTracked(string fileName, IEnumerable<string> arguments, string workdir,
        IReadOnlyDictionary<string, string> environment, Action<string> onLine, bool logMode) =>
        throw new NotSupportedException("Stub does not spawn port commands.");
}

internal enum LauncherNetworkScope { Download }
internal enum LauncherProxyMode { Disabled, System, Manual }
internal enum LauncherConnectionSource { GitHub, GhproxyNet, GhProxyCom, Ghfast }

internal sealed class LauncherConnectionSettings
{
    internal (LauncherProxyMode Mode, Uri? Address) ProxyFor(LauncherNetworkScope scope) =>
        (LauncherProxyMode.Disabled, null);
}

internal sealed record LauncherConnectionResolution(LauncherConnectionSource EffectiveSource);

internal static class LauncherConnectionRuntime
{
    internal static LauncherConnectionSettings Settings { get; } = new();
    internal static object? LastProbeResults => null;
}

internal static class LauncherConnectionRoutes
{
    internal static LauncherConnectionResolution Resolve(LauncherConnectionSettings settings, object? probes) =>
        new(LauncherConnectionSource.GitHub);
}

internal sealed class SaveSettings
{
    internal string Dir { get; set; } = string.Empty;
    internal string BackupDir { get; set; } = string.Empty;
    internal bool AutoBackup { get; set; } = true;
    internal int KeepBackups { get; set; } = 10;
    internal string ActiveSlot { get; set; } = string.Empty;
    internal Dictionary<string, string> ActiveSlots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> PendingSlotSources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> PendingSlotActivations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal readonly record struct ProcessResult(int ExitCode, string Output, string Error)
{
    internal bool Ok => ExitCode == 0;
    internal string Combined => string.IsNullOrEmpty(Error) ? Output : $"{Output}{Environment.NewLine}{Error}";
}

internal static class LauncherProcess
{
    internal static string? SystemTool(string name)
    {
        string candidate = Path.Combine(Environment.SystemDirectory, name);
        return File.Exists(candidate) ? candidate : null;
    }

    internal static ProcessStartInfo StartInfo(string fileName, IEnumerable<string> arguments, string? workdir = null,
        IReadOnlyDictionary<string, string>? environment = null, bool redirect = true)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
        };
        if (redirect)
        {
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
        }
        if (!string.IsNullOrWhiteSpace(workdir))
            info.WorkingDirectory = workdir;
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
                info.Environment[key] = value;
        }
        return info;
    }

    internal static string FirstLine(string text) =>
        text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? string.Empty;
}

internal static class LauncherJob
{
    internal static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
