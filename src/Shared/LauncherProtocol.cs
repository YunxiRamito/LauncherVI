using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace LauncherVI;

internal enum LauncherProtocolActivation
{
    Open,
    Account,
    Repo,
    Theme,
    Plugin,
    Mod
}

internal sealed record LauncherProtocolRequest(
    LauncherProtocolActivation Activation,
    string? Target = null,
    string? Version = null,
    string? Build = null,
    string? Repo = null)
{
    internal static readonly LauncherProtocolRequest Open = new(LauncherProtocolActivation.Open);
}

internal static partial class LauncherProtocol
{
    private const string Scheme = "ramirinkovi";
    internal const string ReturnLink = Scheme + "://";

    private static readonly Regex s_segmentPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$", RegexOptions.Compiled);
    private static readonly Regex s_repoPattern = new(@"^[A-Za-z0-9._-]{1,64}/[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex s_valuePattern = new(@"^[A-Za-z0-9._+\- ]{1,80}$", RegexOptions.Compiled);

    internal static bool TryReturnToRunningWindow()
    {
        if (Environment.ProcessPath is not { } executable)
            return false;

        using var current = Process.GetCurrentProcess();
        nint window = 0;
        DateTime latest = DateTime.MinValue;
        foreach (var candidate in Process.GetProcessesByName(current.ProcessName))
        {
            using (candidate)
            {
                try
                {
                    if (candidate.Id == current.Id || candidate.SessionId != current.SessionId)
                        continue;
                    nint handle = candidate.MainWindowHandle;
                    if (handle == 0 || !string.Equals(candidate.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var started = candidate.StartTime;
                    if (started <= latest)
                        continue;

                    latest = started;
                    window = handle;
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                {
                    // A window may have closed while we enumerated the launcher processes.
                }
            }
        }

        if (window == 0 || !IsWindow(window))
            return false;
        if (IsIconic(window))
            ShowWindowAsync(window, 9); // SW_RESTORE
        if (!SetForegroundWindow(window))
            FlashWindow(window, true);
        return true;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool invert);

    internal static bool TryGetActivation(string? launchArguments, string[] commandLineArguments,
        out LauncherProtocolActivation activation)
    {
        if (TryGetRequest(launchArguments, commandLineArguments, out var request))
        {
            activation = request.Activation;
            return true;
        }
        activation = default;
        return false;
    }

    internal static bool TryGetRequest(string? launchArguments, string[] commandLineArguments,
        out LauncherProtocolRequest request)
    {
        if (TryParseRequest(launchArguments, out request))
            return true;

        for (var index = 1; index < commandLineArguments.Length; index++)
            if (TryParseRequest(commandLineArguments[index], out request))
                return true;

        request = LauncherProtocolRequest.Open;
        return false;
    }

    internal static bool TryParseRequest(string? value, out LauncherProtocolRequest request)
    {
        request = LauncherProtocolRequest.Open;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 ||
            !Uri.TryCreate(value.Trim().Trim('"'), UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase) ||
            uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 || uri.Port != -1)
            return false;

        string host = uri.Host.ToLowerInvariant();
        string rawPath = uri.AbsolutePath.Trim('/');

        if (host.Length == 0 && rawPath.Length == 0 && uri.Query.Length == 0)
        {
            request = LauncherProtocolRequest.Open;
            return true;
        }

        if (host is "open" or "launcher")
        {
            if (rawPath.Length != 0 || uri.Query.Length != 0)
                return false;
            request = LauncherProtocolRequest.Open;
            return true;
        }

        if (host == "account")
        {
            if (rawPath.Length != 0 || uri.Query.Length != 0)
                return false;
            request = new LauncherProtocolRequest(LauncherProtocolActivation.Account);
            return true;
        }

        if (!TryParseQuery(uri.Query, out var query))
            return false;

        if (host == "repo")
        {
            string decoded = Uri.UnescapeDataString(rawPath);
            if (!IsSafeRepoId(decoded))
                return false;
            string? version = query.TryGetValue("version", out var v) && s_valuePattern.IsMatch(v) ? v : null;
            string? build = query.TryGetValue("build", out var b) && s_valuePattern.IsMatch(b) ? b : null;
            request = new LauncherProtocolRequest(LauncherProtocolActivation.Repo, Target: decoded, Version: version, Build: build);
            return true;
        }

        if (host is "theme" or "plugin" or "mod")
        {
            string decoded = Uri.UnescapeDataString(rawPath);
            if (decoded.Contains('/') || decoded.Contains('\\') || decoded is "." or ".." || !s_segmentPattern.IsMatch(decoded))
                return false;
            string? targetRepo = null;
            if (query.TryGetValue("repo", out var r))
            {
                if (!IsSafeRepoId(r))
                    return false;
                targetRepo = r;
            }
            var kind = host switch
            {
                "theme" => LauncherProtocolActivation.Theme,
                "plugin" => LauncherProtocolActivation.Plugin,
                _ => LauncherProtocolActivation.Mod,
            };
            request = new LauncherProtocolRequest(kind, Target: decoded, Repo: targetRepo);
            return true;
        }

        return false;
    }

    private static bool IsSafeRepoId(string value)
    {
        if (!s_repoPattern.IsMatch(value))
            return false;
        string[] parts = value.Split('/');
        return parts.Length == 2 && parts[0] is not ("." or "..") && parts[1] is not ("." or "..");
    }

    private static bool TryParseQuery(string rawQuery, out Dictionary<string, string> result)
    {
        result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(rawQuery))
            return true;
        string trimmed = rawQuery.StartsWith('?') ? rawQuery[1..] : rawQuery;
        if (trimmed.Length == 0)
            return true;
        foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;
            string key = Uri.UnescapeDataString(pair[..eq]).Trim();
            string val = Uri.UnescapeDataString(pair[(eq + 1)..]).Trim();
            if (key.Length == 0 || val.Length == 0 || val.Length > 128)
                continue;
            if (key is "version" or "build" or "repo")
                result[key] = val;
        }
        return true;
    }
}
