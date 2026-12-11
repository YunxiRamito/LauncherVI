using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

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
    private const string SchemeDescription = "URL:Launcher VI Protocol";
    internal const string ReturnLink = Scheme + "://";

    /// <summary>
    /// Ensures <c>HKCU\Software\Classes\ramirinkovi</c> points to the currently running executable
    /// so browser deep links always wake this installation instead of a stale/deleted path.
    /// Skips when running under an isolated <c>LAUNCHER_VI_DATA</c> devtools session or Low IL.
    /// </summary>
    internal static void EnsureCurrentUserRegistration()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LAUNCHER_SKIP_PROTOCOL_REG")))
            return;

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            return;

        try
        {
            string resolvedExe = Path.GetFullPath(executable);
            string expectedCommand = $"\"{resolvedExe}\" \"%1\"";
            const string schemePath = @"Software\Classes\" + Scheme;

            using var existing = Registry.CurrentUser.OpenSubKey(schemePath, writable: false);
            if (existing is not null)
            {
                string? desc = existing.GetValue(string.Empty) as string;
                if (!string.IsNullOrEmpty(desc) && !string.Equals(desc, SchemeDescription, StringComparison.Ordinal))
                    return; // Owned by another application; never overwrite.

                using var existingCmd = existing.OpenSubKey(@"shell\open\command", writable: false);
                string? currentCmd = existingCmd?.GetValue(string.Empty) as string;
                if (string.Equals(currentCmd, expectedCommand, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            using var schemeKey = Registry.CurrentUser.CreateSubKey(schemePath, writable: true);
            if (schemeKey is null)
                return;
            schemeKey.SetValue(string.Empty, SchemeDescription, RegistryValueKind.String);
            schemeKey.SetValue("URL Protocol", string.Empty, RegistryValueKind.String);

            using var iconKey = schemeKey.CreateSubKey("DefaultIcon", writable: true);
            iconKey?.SetValue(string.Empty, $"\"{resolvedExe}\",0", RegistryValueKind.String);

            using var cmdKey = schemeKey.CreateSubKey(@"shell\open\command", writable: true);
            cmdKey?.SetValue(string.Empty, expectedCommand, RegistryValueKind.String);
            Engine.LauncherLog.Write("protocol", $"Auto-registered {Scheme}:// -> {resolvedExe}");
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Engine.LauncherLog.Write("protocol", $"Skipped {Scheme}:// auto-registration: {error.Message}");
        }
    }

    private static readonly Regex s_segmentPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$", RegexOptions.Compiled);
    private static readonly Regex s_repoPattern = new(@"^[A-Za-z0-9._-]{1,64}/[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex s_valuePattern = new(@"^[A-Za-z0-9._+\- ]{1,80}$", RegexOptions.Compiled);

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int SwRestore = 9;

    internal static bool TryReturnToRunningWindow()
    {
        if (Environment.ProcessPath is not { } executable)
            return false;

        string resolvedExecutable = Path.GetFullPath(executable);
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
                    if (handle == 0)
                        continue;

                    string? candidatePath = TryGetProcessImagePath(candidate);
                    if (string.IsNullOrEmpty(candidatePath) ||
                        !string.Equals(Path.GetFullPath(candidatePath), resolvedExecutable, StringComparison.OrdinalIgnoreCase))
                        continue;

                    DateTime started = TryGetProcessStartTime(candidate);
                    if (window != 0 && started <= latest)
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
            ShowWindowAsync(window, SwRestore);
        _ = BringWindowToTop(window);
        if (!SetForegroundWindow(window))
            FlashWindow(window, true);
        return true;
    }

    private static string? TryGetProcessImagePath(Process candidate)
    {
        // QueryFullProcessImageNameW with PROCESS_QUERY_LIMITED_INFORMATION succeeds across
        // Medium IL -> High IL for the same user, where Process.MainModule throws Access Denied.
        nint processHandle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, candidate.Id);
        if (processHandle != 0)
        {
            try
            {
                int capacity = 512;
                while (capacity <= 32768)
                {
                    char[] buffer = new char[capacity];
                    uint length = (uint)buffer.Length;
                    if (QueryFullProcessImageNameW(processHandle, 0, buffer, ref length))
                        return new string(buffer, 0, (int)length);

                    const int ErrorInsufficientBuffer = 122;
                    if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                        break;
                    capacity *= 2;
                }
            }
            finally
            {
                _ = CloseHandle(processHandle);
            }
        }

        try
        {
            return candidate.MainModule?.FileName;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static DateTime TryGetProcessStartTime(Process candidate)
    {
        try
        {
            return candidate.StartTime;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return DateTime.MinValue;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        nint processHandle,
        uint flags,
        [Out] char[] exeName,
        ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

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
    private static extern bool BringWindowToTop(nint window);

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
