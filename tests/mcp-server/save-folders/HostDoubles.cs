using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using LauncherVI.Mcp;

// The real save scanner, copier, archive writer, file-policy and approval flow
// run here. No desktop, running processes, profile discovery or real settings.
namespace LauncherVI.Ai
{
    internal sealed class LauncherAiSettingsStore
    {
        internal static LauncherAiSettingsStore Load() => Instance;
        private static readonly LauncherAiSettingsStore Instance = new();
        internal McpFileAccessMode FileAccessMode { get; set; } = McpFileAccessMode.Ask;
    }
}

namespace LauncherVI.Mcp
{
    internal static class McpToolHelpers
    {
        internal static bool Running;
        internal static (bool Running, JsonArray Processes) DetectRunningGameProcesses(LauncherSettings _) => (Running, []);
        internal static bool TryValidateDirectoryPath(string target, string _, out string normalized, out string error)
        {
            normalized = Path.GetFullPath(target);
            error = "";
            return Path.IsPathFullyQualified(target);
        }
        internal static bool SaveSettingsWithBackup(LauncherSettings settings)
        {
            File.WriteAllText(LauncherPaths.SettingsFile, JsonSerializer.Serialize(settings));
            return true;
        }
        internal static string? ExistingBackup(string _) => null;
        internal static bool NotifyRunningGuiReloadSettings() => false;
    }
}

namespace LauncherVI.Engine
{
    // Route all save-home discovery in the linked engine to the fixture.
    internal static class Environment
    {
        internal static int ProcessId => System.Environment.ProcessId;
        internal static string? GetEnvironmentVariable(string key) => System.Environment.GetEnvironmentVariable(key);
        internal static class SpecialFolder
        {
            internal const System.Environment.SpecialFolder UserProfile = System.Environment.SpecialFolder.UserProfile;
            internal const System.Environment.SpecialFolder LocalApplicationData = System.Environment.SpecialFolder.LocalApplicationData;
            internal const System.Environment.SpecialFolder Windows = System.Environment.SpecialFolder.Windows;
            internal const System.Environment.SpecialFolder ProgramFiles = System.Environment.SpecialFolder.ProgramFiles;
            internal const System.Environment.SpecialFolder ProgramFilesX86 = System.Environment.SpecialFolder.ProgramFilesX86;
        }
        internal static string GetFolderPath(System.Environment.SpecialFolder folder) =>
            folder is SpecialFolder.UserProfile or SpecialFolder.LocalApplicationData
                ? Path.Combine(GetEnvironmentVariable("LAUNCHER_VI_DATA")!, "fake-profile", folder.ToString())
                : System.Environment.GetFolderPath(folder);
    }
    internal sealed class LauncherSettings
    {
        public SaveSettings Saves { get; set; } = new();
        public UiSettings Ui { get; set; } = new();
        internal string GameDir => "";
        internal bool WelcomePending { get; init; }
        internal LauncherSettings Normalize() => this;
    }
    internal sealed class UiSettings
    {
        public string SelectedRepo { get; set; } = "test/port";
        public string SelectedVersion { get; set; } = "1";
    }
    internal sealed class SaveSettings
    {
        public string Dir { get; set; } = "";
        public int Profile { get; set; }
        public string BackupDir { get; set; } = "";
        public int KeepBackups { get; set; } = 10;
        public bool AutoBackup { get; set; }
        public string ActiveSlot { get; set; } = "";
        public Dictionary<string, string> ActiveSlots { get; set; } = [];
        public Dictionary<string, string> PendingSlotSources { get; set; } = [];
        public Dictionary<string, string> PendingSlotActivations { get; set; } = [];
    }
    internal static class LauncherRuntime
    {
        internal static LauncherPortOperation PortOperation { get; } = new();
        internal static LauncherSettings Settings => McpSaveTools.ReadSettings();
    }
    internal static class LauncherPortRegistry
    {
        internal static string[] KnownSaveHomes => [];
        internal static bool UsesDirectDataDir(string? repo) => repo == "test/direct";
        internal static bool UsesEngineHookSaveLayout(string? repo) => repo == "test/enginehook";
        internal static string SaveHomeFor(string? _) => "";
    }
    internal static class LauncherScan { internal const string GameExeName = "fake.exe"; }
    internal static class LauncherIntegrity { internal static bool IsLow { get; set; } }
    internal static class LauncherArchive
    {
        internal const int MaxEntries = 60000;
        internal const long MaxExpandedBytes = 24L * 1024 * 1024 * 1024;
        internal static Task ExtractAsync(string file, string destination, object? _, CancellationToken ct) => throw new NotSupportedException();
    }
}
