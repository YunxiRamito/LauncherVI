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
    public string Repo { get; init; } = "";
    public string PortDir { get; init; } = "";
    public string Version { get; init; } = "";
    public string Exe { get; init; } = "";
    public string Source { get; init; } = "";
    public string DeployedAt { get; init; } = "";
    public long SizeBytes { get; init; }
    public string AdapterId { get; init; } = "";
    public AdapterLaunch? Launch { get; init; }
    public AdapterPreload? Preload { get; init; }
    internal bool IsAdopted => string.Equals(Source, "adopt", StringComparison.OrdinalIgnoreCase);
}

internal sealed class AdapterLaunch { }
internal sealed class AdapterPreload { }
internal sealed class LauncherAdapter
{
    internal string Id { get; init; } = "";
    internal AdapterLaunch? Launch { get; init; }
    internal AdapterPreload? Preload { get; init; }
}

internal sealed class LauncherSettings
{
    private readonly Dictionary<string, Dictionary<string,string>> _options = new();
    internal Dictionary<string, Dictionary<string,string>> PortProfileValues => _options;
    internal IReadOnlyDictionary<string,string> PortProfileValuesFor(string repo) =>
        _options.GetValueOrDefault(repo) ?? new Dictionary<string,string>();
    internal void SetPortProfileValue(string repo, string key, string? value)
    {
        if (!_options.TryGetValue(repo, out var values)) _options.Add(repo, values = new());
        if (value is null) values.Remove(key);
        else values[key] = value;
    }
    internal LauncherSettings CopyProfileOptions()
    {
        var copy = new LauncherSettings();
        foreach (var (repo, options) in _options)
            copy._options.Add(repo, new(options));
        return copy;
    }
    internal SaveSettings Saves { get; } = new();
    // Workshop rollback now records the skipped version in the shared update
    // settings. Keep the engine-only test host compatible with that contract.
    internal UpdateSettings Updates { get; } = new();
    internal UiSettings Ui { get; } = new();
    internal Dictionary<string, InstalledPort> Installed { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal InstalledPort? FindInstalled(string repo) => Installed.GetValueOrDefault(repo);

    // LauncherSaves 现在也会扫游戏目录（PR #47），桩里得有这个字段。
    internal string GameDir { get; set; } = string.Empty;
}

internal sealed class UpdateSettings
{
    internal Dictionary<string, string> SkippedModVersions { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal static class LauncherSettingsStore
{
    internal static bool FailSave { get; set; }
    internal static Action? BeforeProfileSave { get; set; }
    internal static LauncherSettings? SavedProfile { get; private set; }
    internal static bool Save(LauncherSettings settings) => !FailSave;
    internal static bool TryCommit(Func<LauncherSettings, bool> edit, Action<LauncherSettings, LauncherSettings> publish)
    {
        var live = LauncherRuntime.Settings;
        var draft = live.CopyProfileOptions();
        if (!edit(draft)) return false;
        BeforeProfileSave?.Invoke();
        if (FailSave) return false;
        SavedProfile = draft;
        publish(live, draft);
        return true;
    }
    internal static LauncherSettings Current { get; } = new();
    internal static void SaveInstallation(InstalledPort port) => Current.Installed[port.Repo] = port;
}

internal sealed class UiSettings
{
    internal string SelectedVersion { get; set; } = string.Empty;
    internal string SelectedRepo { get; set; } = string.Empty;
    internal bool LogMode { get; set; }
}

internal static class LauncherRuntime
{
    internal static RepositoryCatalog? RepositoryCatalog { get; set; }
    internal static LauncherPortOperation PortOperation { get; } = new();
    internal static LauncherSettings Settings { get; } = new();
    internal static bool Save() => LauncherSettingsStore.Save(LauncherSettingsStore.Current);
    internal static LauncherAdapter? AdapterFor(string repo) => null;
    internal static InstalledPort RegisterInstalledPort(LauncherSettings settings, string repo,
        InstalledBuild build, LauncherAdapter? adapter)
    {
        var port = new InstalledPort
        {
            Repo = repo,
            PortDir = build.Directory,
            Exe = build.FileName,
            Version = build.Version,
            DeployedAt = build.InstalledAt,
            SizeBytes = build.SizeBytes,
            AdapterId = adapter?.Id ?? string.Empty,
            Source = string.IsNullOrWhiteSpace(build.Source) ? "repository" : build.Source,
        };
        settings.Installed[repo] = port;
        return port;
    }
}

internal static class LauncherExe
{
    internal static IReadOnlyList<string> Candidates(string dir) =>
        Directory.EnumerateFiles(dir, "*.exe", SearchOption.AllDirectories).ToList();
    internal static string? Find(string dir) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*.exe", SearchOption.AllDirectories).FirstOrDefault()
            : null;
    internal static string RelativeExe(string root, string exe) => Path.GetRelativePath(root, exe);
    internal static Process StartTracked(string fileName, IEnumerable<string> arguments, string workdir,
        IReadOnlyDictionary<string, string> environment, Action<string> onLine, bool logMode) =>
        throw new NotSupportedException("Stub does not spawn port commands.");
}

internal enum LauncherNetworkScope { Download }
internal enum LauncherProxyMode { Disabled, System, Manual }

internal sealed class LauncherConnectionSettings
{
    internal (LauncherProxyMode Mode, Uri? Address) ProxyFor(LauncherNetworkScope scope) =>
        (LauncherProxyMode.Disabled, null);
}

internal static class LauncherConnectionRuntime
{
    internal static LauncherConnectionSettings Settings { get; } = new();
}

internal sealed class SaveSettings
{
    internal long? CloudBackupOwner { get; set; }
    internal Dictionary<string, int> ReservedManualSlots { get; } = new();
    public int Profile { get; set; }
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
