using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using Microsoft.Win32;

namespace LauncherVI.Mcp;

internal static class McpToolHelpers
{
    private static readonly Regex SafeLabelPattern = new(@"^[A-Za-z0-9._-]{1,32}$", RegexOptions.Compiled);

    internal static bool IsSafeLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label) && SafeLabelPattern.IsMatch(label.Trim());

    internal static bool IsLauncherGuiRunning(bool includeSelf = false)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            string? fullExe = string.IsNullOrWhiteSpace(exe) ? null : Path.GetFullPath(exe);
            using var current = Process.GetCurrentProcess();
            foreach (var candidate in Process.GetProcessesByName(current.ProcessName))
            {
                using (candidate)
                {
                    try
                    {
                        if ((!includeSelf && candidate.Id == current.Id) || candidate.SessionId != current.SessionId)
                            continue;
                        if (candidate.MainWindowHandle == IntPtr.Zero)
                            continue;
                        if (fullExe is not null)
                        {
                            string? path = TryGetProcessPath(candidate);
                            if (path is not null &&
                                !string.Equals(Path.GetFullPath(path), fullExe, StringComparison.OrdinalIgnoreCase))
                                continue;
                        }
                        return true;
                    }
                    catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                    {
                    }
                }
            }
        }
        catch
        {
        }

        return false;
    }

    internal static (bool Running, JsonArray Processes) DetectRunningGameProcesses(LauncherSettings settings)
    {
        var running = new JsonArray();
        var targetExeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFileNameWithoutExtension(LauncherScan.GameExeName)
        };
        if (!string.IsNullOrWhiteSpace(settings.GameExe))
            targetExeNames.Add(Path.GetFileNameWithoutExtension(settings.GameExe));
        foreach (var port in settings.Installed.Values)
        {
            if (!string.IsNullOrWhiteSpace(port.Exe))
                targetExeNames.Add(Path.GetFileNameWithoutExtension(port.Exe));
        }

        string portsRoot = settings.EffectivePortsDir;
        string gameDir = settings.GameDir;
        int currentPid = Environment.ProcessId;
        var seenPids = new HashSet<int>();

        foreach (string name in targetExeNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;
            try
            {
                foreach (var proc in Process.GetProcessesByName(name))
                {
                    using (proc)
                    {
                        try
                        {
                            if (proc.Id == currentPid || !seenPids.Add(proc.Id))
                                continue;
                            string? procPath = TryGetProcessPath(proc);
                            bool matchPath = true;
                            if (!string.IsNullOrWhiteSpace(procPath) &&
                                !string.Equals(name, Path.GetFileNameWithoutExtension(LauncherScan.GameExeName), StringComparison.OrdinalIgnoreCase))
                            {
                                bool inPorts = !string.IsNullOrWhiteSpace(portsRoot) && LauncherPaths.IsInside(portsRoot, procPath);
                                bool inGame = !string.IsNullOrWhiteSpace(gameDir) && LauncherPaths.IsInside(gameDir, procPath);
                                bool inInstalled = settings.Installed.Values.Any(p =>
                                    !string.IsNullOrWhiteSpace(p.PortDir) && LauncherPaths.IsInside(p.PortDir, procPath));
                                matchPath = inPorts || inGame || inInstalled;
                            }
                            if (!matchPath)
                                continue;
                            running.Add(new JsonObject
                            {
                                ["pid"] = proc.Id,
                                ["name"] = proc.ProcessName
                            });
                        }
                        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return (running.Count > 0, running);
    }

    internal static bool TryValidateDirectoryPath(string rawPath, string fieldName, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;

        string trimmed = rawPath.Trim();
        if (trimmed.Length == 0)
            return true; // Clearing override is allowed.

        if (trimmed.Any(char.IsControl))
        {
            error = $"{fieldName} contains control characters.";
            return false;
        }

        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            error = $"{fieldName} cannot use Windows device namespace prefixes.";
            return false;
        }

        if (trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(seg => seg is "." or ".."))
        {
            error = $"{fieldName} must not contain '.' or '..' traversal segments.";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = $"{fieldName} must be an absolute path.";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"{fieldName} is not a valid path: {ex.Message}";
            return false;
        }

        string? root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            error = $"{fieldName} cannot be a drive root ({root}\\).";
            return false;
        }

        if (LauncherIntegrity.IsLow)
        {
            error = $"{fieldName} cannot be changed while Launcher VI is running at Low Integrity Level.";
            return false;
        }

        string[] forbiddenRoots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            AppContext.BaseDirectory,
        ];

        foreach (string forbidden in forbiddenRoots)
        {
            if (string.IsNullOrWhiteSpace(forbidden))
                continue;
            string fullForbidden = Path.GetFullPath(forbidden).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (LauncherPaths.IsInside(fullForbidden, full))
            {
                error = $"{fieldName} cannot point inside protected system or installation directory ({fullForbidden}).";
                return false;
            }
        }

        normalized = full;
        return true;
    }

    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };
    private static readonly JsonSerializerOptions UiSettingsJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false, namingPolicy: null) }
    };

    // Read the live file directly. Load() may silently fall back to defaults or a .bak,
    // and comparing to the settings singleton would only verify our own in-memory write.
    private static bool MatchesSavedFile<T>(string path, T expected, JsonSerializerOptions json, bool smallFile = false)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (smallFile && input.Length > 4096)
                return false; // Appearance and connection readers reject larger files.
            return JsonNode.DeepEquals(JsonNode.Parse(input), JsonSerializer.SerializeToNode(expected, json));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool SaveSettingsWithBackup(LauncherSettings settings)
    {
        LauncherSettingsPaths.RollBeforeWrite("settings.json");
        return LauncherSettingsStore.Save(settings)
            && MatchesSavedFile(LauncherPaths.SettingsFile, settings, SettingsJson);
    }

    internal static bool SaveAppearanceVerified(LauncherAppearanceSettings appearance) =>
        LauncherAppearanceFile.Save(appearance) &&
        MatchesSavedFile(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR"))
                ? LauncherSettingsPaths.Current("appearance.json") : LauncherAppearanceFile.FilePath(),
            appearance, UiSettingsJson, smallFile: true);

    internal static bool SaveConnectionVerified(LauncherConnectionSettings connection)
    {
        string? directory = Environment.GetEnvironmentVariable("LAUNCHER_CONNECTION_DIR");
        string path = string.IsNullOrEmpty(directory)
            ? LauncherSettingsPaths.Current("connection.json") : Path.Combine(directory, "connection.json");
        return LauncherConnectionRuntime.Apply(connection)
            && MatchesSavedFile(path, connection.Normalize(), UiSettingsJson, smallFile: true);
    }

    internal static string? ExistingBackup(string fileName, string? overrideVariable = null)
    {
        if (overrideVariable is not null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(overrideVariable)))
            return null; // Explicit directory overrides skip the rolling backup.
        string backup = LauncherSettingsPaths.Backup(fileName);
        return File.Exists(backup) ? backup : null;
    }

    internal static bool NotifyRunningGuiReloadSettings()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("LAUNCHER_MCP_NO_GUI_LAUNCH"), "1", StringComparison.Ordinal))
            return false;
        if (!IsLauncherGuiRunning())
            return false;
        return LauncherSingleInstance.TrySendRequest(
            new LauncherProtocolRequest(LauncherProtocolActivation.ReloadSettings),
            budgetMilliseconds: 600);
    }

    internal static (bool Dispatched, string Delivery, string Uri) DeliverProtocolToUi(LauncherProtocolRequest request)
    {
        string uri = LauncherProtocol.BuildUri(request);
        if (string.Equals(Environment.GetEnvironmentVariable("LAUNCHER_MCP_NO_GUI_LAUNCH"), "1", StringComparison.Ordinal))
            return (false, "suppressed_by_env", uri);

        if (IsLauncherGuiRunning() && LauncherSingleInstance.TrySendRequest(request, budgetMilliseconds: 2500))
        {
            LauncherProtocol.TryReturnToRunningWindow();
            return (true, "ipc", uri);
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "executable_not_found", uri);

        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
            };
            psi.ArgumentList.Add(uri);
            using var proc = Process.Start(psi);
            return (proc is not null, proc is not null ? "cold_launch" : "launch_failed", uri);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            return (false, $"launch_error: {error.Message}", uri);
        }
    }

    internal static string[] ReadTailLines(string path, int maxLines)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return [];
        try
        {
            var queue = new Queue<string>(maxLines + 1);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            while (reader.ReadLine() is { } line)
            {
                queue.Enqueue(line);
                if (queue.Count > maxLines)
                    queue.Dequeue();
            }
            return queue.ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [$"<unreadable: {error.Message}>"];
        }
    }

    internal static JsonObject CheckRuntimeHealth()
    {
        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        bool vcRuntime = !string.IsNullOrWhiteSpace(sys32) &&
            File.Exists(Path.Combine(sys32, "vcruntime140.dll")) &&
            File.Exists(Path.Combine(sys32, "msvcp140.dll"));

        string? webView2Version = TryReadWebView2Version();
        bool selfContainedWinAppRuntime = File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.WindowsAppRuntime.dll"));

        return new JsonObject
        {
            ["dotnetVersion"] = Environment.Version.ToString(),
            ["osVersion"] = Environment.OSVersion.VersionString,
            ["is64BitProcess"] = Environment.Is64BitProcess,
            ["integrityLevel"] = LauncherIntegrity.Current.ToString(),
            ["isLowIntegrity"] = LauncherIntegrity.IsLow,
            ["vcRedistPresent"] = vcRuntime,
            ["webView2Installed"] = !string.IsNullOrWhiteSpace(webView2Version),
            ["webView2Version"] = webView2Version,
            ["windowsAppRuntimeBundled"] = selfContainedWinAppRuntime
        };
    }

    private static string? TryReadWebView2Version()
    {
        const string clientGuid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        string[] subKeys =
        [
            @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + clientGuid,
            @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + clientGuid,
        ];

        foreach (RegistryKey hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (string keyPath in subKeys)
            {
                try
                {
                    using var key = hive.OpenSubKey(keyPath, writable: false);
                    if (key?.GetValue("pv") is string pv && !string.IsNullOrWhiteSpace(pv) && pv != "0.0.0.0")
                        return pv;
                }
                catch
                {
                }
            }
        }
        return null;
    }

    private static string? TryGetProcessPath(Process proc)
    {
        try
        {
            return proc.MainModule?.FileName;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}
