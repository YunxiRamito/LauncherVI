using System.Diagnostics;
using System.Text;

namespace LauncherVI.Engine;

internal static class LauncherHttpAccess
{
    internal static HttpClient Client => throw new InvalidOperationException("Unexpected network request");
}

internal static class LauncherLog
{
    internal static void Warn(string category, string message) => Write(category, message);
    internal static void Write(string category, string message) => Console.WriteLine($"[{category}] {message}");
}

internal static class LauncherRuntime
{
    internal static LauncherPortOperation PortOperation { get; } = new();
    internal static LauncherSettings Settings { get; } = new();
}

internal static class LauncherExe
{
    internal static Process StartTracked(string fileName, IEnumerable<string> arguments, string workdir,
        IReadOnlyDictionary<string, string> environment, Action<string> onLine, bool logMode) =>
        throw new NotSupportedException("Stub does not spawn port commands.");
}

internal enum LauncherNetworkScope { Download }
internal enum LauncherProxyMode { Disabled, System, Manual, Custom }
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

internal static class LauncherPrecompile
{
    internal static void LogOldCacheHint(LauncherSettings settings) { }
    internal static string PortCacheDir(LauncherSettings settings, string repo) => throw new NotSupportedException();
}

internal static class LauncherLocalRepository
{
    internal const string Id = "local";
    internal static string[] NormalizeArguments(string[] args) => args;
}

internal static class LauncherScan { internal const string GameExeName = "game.exe"; }
internal static class LauncherText { internal static string NormalizeLanguage(string language) => language; }

internal sealed class AdapterLaunch { }
internal sealed class AdapterPreload { }

internal static class GithubApi
{
    internal static bool IsValidRepo(string? repo) => repo?.Split('/') is [ { Length: > 0 }, { Length: > 0 } ];
}
