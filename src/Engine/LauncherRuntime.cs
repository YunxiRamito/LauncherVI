using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// Process-wide engine services.
///
/// One place that owns the settings document, the adapter catalogue, the profile
/// cache and the job manager, so every pane reads the same instances instead of
/// re-parsing JSON on each navigation. All state lives under
/// <see cref="LauncherPaths.DataDir"/>; nothing here touches the game folder.
/// </summary>
internal sealed class LauncherRuntime(Func<LauncherSettings> read, Func<LauncherSettings, bool> save)
{
    private readonly object Gate = new();

    internal LauncherPortOperation PortOperation { get; } = new();
    internal LauncherUpdateCoordinator UpdateCoordinator { get; } = new(() => read().Updates.MaxConcurrency);

    // Keep the launch settings in sync with the build registered in launcher-builds.json.
    internal InstalledPort RegisterInstalledPort(LauncherSettings settings, string repo,
        InstalledBuild build, LauncherAdapter? adapter)
    {
        var port = new InstalledPort
        {
            Repo = repo,
            PortDir = build.Directory,
            Exe = build.FileName,
            Version = build.Version,
            DeployedAt = string.IsNullOrWhiteSpace(build.InstalledAt)
                ? DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture)
                : build.InstalledAt,
            SizeBytes = build.SizeBytes,
            AdapterId = adapter?.Id ?? settings.FindInstalled(repo)?.AdapterId ?? string.Empty,
            Source = string.IsNullOrWhiteSpace(build.Source) ? "repository" : build.Source,
            Launch = adapter?.Launch,
            Preload = adapter?.Preload,
        };
        settings.Installed[repo] = port;
        return port;
    }

    private LauncherAdapterRegistry? _adapters;
    private LauncherCatalog? _catalog;
    private LauncherProfileStore? _profiles;
    private LauncherJobManager? _jobs;
    private bool _started;

    /// <summary>最近一次拉取的在线仓库目录，供启动、预编译与启动参数预览共享。</summary>
    internal PublishedSnapshot<RepositoryCatalog> Repositories { get; } = new();

    internal LauncherSettings Settings => read();

    internal bool Save() => save(read());

    internal LauncherAdapterRegistry Adapters
    {
        get
        {
            lock (Gate)
            {
                _adapters ??= new LauncherAdapterRegistry();
                return _adapters;
            }
        }
    }

    internal LauncherCatalog Catalog
    {
        get
        {
            lock (Gate)
            {
                _catalog ??= new LauncherCatalog(Adapters, () => Settings);
                return _catalog;
            }
        }
    }

    internal LauncherProfileStore Profiles
    {
        get
        {
            lock (Gate)
            {
                _profiles ??= new LauncherProfileStore();
                return _profiles;
            }
        }
    }

    internal LauncherJobManager Jobs
    {
        get
        {
            lock (Gate)
            {
                _jobs ??= new LauncherJobManager();
                return _jobs;
            }
        }
    }

    /// <summary>Load the settings document and make sure the data directories exist.</summary>
    internal void Start()
    {
        lock (Gate)
        {
            if (_started) return;
            try
            {
                LauncherPaths.EnsureDir(LauncherPaths.DataDir);
                LauncherPaths.EnsureDir(LauncherPaths.LogDir);
                LauncherPaths.EnsureDir(LauncherPaths.CacheDir);
                LauncherPaths.EnsureDir(LauncherPaths.IconCacheDir);
                LauncherPaths.EnsureDir(LauncherPaths.DownloadDir);
                LauncherPaths.EnsureDir(LauncherPaths.SaveBackupDir);
                LauncherPaths.EnsureDir(LauncherPaths.DefaultPortsDir);
                LauncherLog.Write("runtime", $"启动器数据目录：{LauncherPaths.DataDir}");
                var settings = read();
                LauncherLog.Write("runtime",
                    $"设置已载入：已安装 {settings.Installed.Count} 个端口，游戏目录 {(settings.GameDir.Length > 0 ? settings.GameDir : "未设置")}");
                // 两个存储位置都只从游戏目录推出来：没选游戏目录时是「未定」，不是某个数据目录下的
                // 默认路径（以前会回落到 %LOCALAPPDATA%\LauncherVI\ports / cache）。
                LauncherLog.Write("runtime",
                    $"存储位置：仓库 {Describe(settings.EffectivePortsDir)}；着色器 {Describe(settings.EffectiveShaderDir)}");
                _started = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("runtime", $"初始化数据目录失败：{error.Message}");
            }
        }
    }

    /// <summary>The adapter for a repo, with any probed launch profile folded in.</summary>
    internal LauncherAdapter? AdapterFor(string? repo)
    {
        var adapter = Adapters.Get(repo);
        if (adapter is null)
            return null;
        var profile = Profiles.Get(repo ?? string.Empty);
        return profile is null ? adapter : LauncherProfile.EffectiveAdapter(adapter, profile);
    }

    /// <summary>The installed port for the selected repo, if any.</summary>
    internal InstalledPort? InstalledFor(string? repo) => Settings.FindInstalled(repo);

    /// <summary>Absolute path of the game executable, or empty when unset.</summary>
    internal string GameExePath() => LauncherLaunch.GameExePath(Settings);

    /// <summary>True when a game directory is set and still contains the title.</summary>
    internal bool GameReady() => GameExePath().Length > 0;

    /// <summary>
    /// 选过游戏目录了吗（只判「有没有选」，不判目录里有没有游戏程序）。
    /// 设置页「着色器位置 / 仓库位置」的禁用态、主界面启动按钮的三态都只读这一个判断，
    /// 别在各处自己拼 <c>string.IsNullOrWhiteSpace(settings.GameDir)</c>。
    /// </summary>
    internal bool HasGameDirectory => Settings.HasGameDirectory;

    /// <summary>日志/界面上代替空串的说法：还没有路径，是因为还没选游戏目录。</summary>
    internal string Describe(string path) => path.Length > 0 ? path : "未定（尚未选择游戏目录）";
}
