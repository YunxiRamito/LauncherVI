using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml.Media;
using Rect = Windows.Foundation.Rect;

namespace LauncherVI;

/// <summary>Shared serializer settings for every plugin-facing JSON file.</summary>
internal static class PluginJson
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// Everything a plugin may read from the launcher, resolved lazily so a slow save-folder
/// scan happens once per refresh rather than once per widget.
/// </summary>
internal sealed class LauncherPluginServices
{
    private readonly Func<string> _language;
    private readonly Func<string> _greeting;

    private readonly Func<LauncherSettings> _readSettings;
    private readonly Func<LauncherCatalog> _readCatalog;
    private readonly LauncherJobManager _jobs;

    internal LauncherPluginServices(Func<string> language, Func<string> greeting,
        Func<LauncherSettings> readSettings, Func<LauncherCatalog> readCatalog, LauncherJobManager jobs)
    {
        _readSettings = readSettings;
        _readCatalog = readCatalog;
        _jobs = jobs;
        _language = language;
        _greeting = greeting;
    }

    /// <summary>
    /// Window-side adapter. Set once the window exists; plugins that ask for a theme,
    /// window or system service before that get the neutral fallback instead of an
    /// exception in their Initialize.
    /// </summary>
    internal IPluginHostBridge Bridge { get; set; } = DefaultHostBridge.Instance;

    /// <summary>Shared language / repository bus for every plugin in this window.</summary>
    internal PluginEventBus Events { get; } = new();

    /// <summary>Shared ModBridge change notifier for companion plugins (contract v10).</summary>
    internal PluginModBridgeBus ModBridgeBus { get; } = new();

    internal MachineLoad ReadLoad() => _load?.Invoke() ?? new MachineLoad(-1, -1, -1);

    internal LauncherInfoSnapshot Snapshot()
    {
        var settings = _readSettings();
        var catalog = _readCatalog();
        var summary = catalog.Summary();

        var slots = new List<SaveSlotInfo>();
        try
        {
            string active = settings.Saves.ActiveSlot;
            foreach (var root in LauncherSaves.DiscoverRoots())
            {
                foreach (var slot in LauncherSaves.ListSlots(root.SavesDir))
                {
                    slots.Add(new SaveSlotInfo
                    {
                        Id = slot.Id,
                        Title = slot.Title.Length > 0 ? slot.Title : slot.Id,
                        Modified = slot.ModifiedLabel,
                        SizeBytes = slot.Size,
                        IsActive = string.Equals(slot.Id, active, StringComparison.OrdinalIgnoreCase),
                    });
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LauncherLog.Write("plugins", $"读取存档失败：{error.Message}");
        }

        var jobs = new List<JobInfo>();
        try
        {
            foreach (var job in _jobs.Active())
                jobs.Add(new JobInfo { Id = job.Id, Label = job.Label, Percent = job.Progress.Percent });
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            LauncherLog.Write("plugins", $"读取任务失败：{error.Message}");
        }

        // Archive details (progress, latest event, counts) come from the same catalogue the
        // old fixed dashboard cards used, so widgets and cards never disagree.
        double? progress = null;
        string milestone = string.Empty;
        string eventTitle = string.Empty;
        string eventDate = string.Empty;
        int projectCount = 0;
        int activeThisWeek = 0;
        bool stale = true;
        try
        {
            var projects = catalog.Projects();
            projectCount = projects.Count;
            activeThisWeek = projects.Count(project => project.DaysSincePush is >= 0 and <= 7);
            var news = catalog.News(24, 30).FirstOrDefault();
            if (news is not null)
            {
                eventTitle = news.Title.Length > 0 ? news.Title : news.KindLabel;
                eventDate = news.DateLabel;
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or JsonException)
        {
            LauncherLog.Write("plugins", $"读取档案摘要失败：{error.Message}");
        }

        return new LauncherInfoSnapshot
        {
            Version = LauncherBuildInfo.DisplayVersion,
            Language = _language(),
            Greeting = _greeting(),
            RepositoryCount = summary.Total,
            DeployedCount = summary.Installed,
            SelectedRepository = settings.Ui.SelectedRepo,
            ProjectProgress = progress,
            ProgressMilestone = milestone,
            LatestEventTitle = eventTitle,
            LatestEventDate = eventDate,
            ProjectCount = projectCount,
            ActiveThisWeek = activeThisWeek,
            ArchiveIsStale = stale,
            SaveSlots = slots,
            ActiveJobs = jobs,
            LoadSampler = _load ?? (() => new MachineLoad(-1, -1, -1)),
        };
    }

    /// <summary>Machine-load sampler, supplied by the window so plugins share one monitor.</summary>
    private Func<MachineLoad>? _load;

    internal void AttachLoadSampler(Func<MachineLoad> sampler) => _load = sampler;

    internal string Language => _language();
}

/// <summary>Immutable per-refresh view handed to plugins.</summary>
internal sealed class LauncherInfoSnapshot : ILauncherInfo
{
    public string Version { get; init; } = string.Empty;
    public string Language { get; init; } = string.Empty;
    public string Greeting { get; init; } = string.Empty;
    public int RepositoryCount { get; init; }
    public int DeployedCount { get; init; }
    public string SelectedRepository { get; init; } = string.Empty;

    /// <summary>Overall progress from the cloud archive, or null when unknown.</summary>
    public double? ProjectProgress { get; init; }
    public string ProgressMilestone { get; init; } = string.Empty;

    /// <summary>Most recent engineering event, for the timeline widget.</summary>
    public string LatestEventTitle { get; init; } = string.Empty;
    public string LatestEventDate { get; init; } = string.Empty;

    public int ProjectCount { get; init; }
    public int ActiveThisWeek { get; init; }
    public bool ArchiveIsStale { get; init; }

    public IReadOnlyList<SaveSlotInfo> SaveSlots { get; init; } = [];
    public IReadOnlyList<JobInfo> ActiveJobs { get; init; } = [];

    /// <summary>Sampler handed over so plugin widgets can read machine load on demand.</summary>
    internal Func<MachineLoad> LoadSampler { get; init; } = () => new MachineLoad(-1, -1, -1);

    public MachineLoad ReadMachineLoad() => LoadSampler();
}

/// <summary>
/// The <see cref="ISurfaceContext"/> a surface plugin receives. Brush resolution goes
/// through the window's palette so a plugin surface looks like part of the launcher.
/// </summary>
internal sealed class PluginSurfaceContext : ISurfaceContext
{
    private readonly Func<string, Brush> _brush;

    internal PluginSurfaceContext(Func<string, Brush> brush, Func<string, string> text, string language,
        ILauncherInfo launcher, IPluginSettings settings, IPluginLog log, string dataDirectory,
        double stageWidth, double stageHeight,
        Func<IReadOnlyList<HostWidgetContribution>> widgets,
        Func<IReadOnlyList<HostMovableElement>> movables)
    {
        _brush = brush;
        _text = text;
        Language = language;
        Launcher = launcher;
        Settings = settings;
        Log = log;
        DataDirectory = dataDirectory;
        StageWidth = stageWidth;
        StageHeight = stageHeight;
        _widgets = widgets;
        _movables = movables;
    }

    private readonly Func<string, string> _text;
    private readonly Func<IReadOnlyList<HostWidgetContribution>> _widgets;
    private readonly Func<IReadOnlyList<HostMovableElement>> _movables;

    public Brush Brush(string key) => _brush(key);
    public string Text(string key) => _text(key);

    /// <summary>Set by the window so a surface can lock the shell while editing.</summary>
    internal Action<bool>? ShellInteractive { get; init; }

    public void SetShellInteractive(bool enabled) => ShellInteractive?.Invoke(enabled);
    public string Language { get; }
    public ILauncherInfo Launcher { get; }
    public IPluginSettings Settings { get; }
    public IPluginLog Log { get; }
    public string DataDirectory { get; }
    public double StageWidth { get; }
    public double StageHeight { get; }
    public IReadOnlyList<HostWidgetContribution> Widgets => _widgets();
    public IReadOnlyList<HostMovableElement> Movables => _movables();
}

/// <summary>
/// The <see cref="IOverlayContext"/> an overlay plugin receives.
///
/// Differences from <see cref="PluginSurfaceContext"/> are deliberate: an overlay has no
/// stage (it fills whatever the window gives it, and is told when that changes), and it has
/// to be able to ask the host to make it clickable or to hide it without tearing it down.
/// Both requests are handed back to the window, which owns the container.
/// </summary>
internal sealed class PluginOverlayContext : IOverlayContext, IWidgetOverlayLayout
{
    private readonly Func<string, Brush> _brush;
    private readonly Func<string, string> _text;
    private double _width;
    private double _height;
    private double _rasterScale = 1;
    private Rect _anchorRect;

    internal PluginOverlayContext(Func<string, Brush> brush, Func<string, string> text, string language,
        ILauncherInfo launcher, IPluginSettings settings, IPluginLog log, string dataDirectory,
        IHostWindowState window)
    {
        _brush = brush;
        _text = text;
        Language = language;
        Launcher = launcher;
        Settings = settings;
        Log = log;
        DataDirectory = dataDirectory;
        Window = window;
    }

    /// <summary>Set by the window so pointer / visibility requests reach the container.</summary>
    internal Action<bool>? HitTestRequested { get; set; }

    internal Action<bool>? VisibleRequested { get; set; }

    internal Action<string>? SoundRequested { get; set; }

    public Brush Brush(string key) => _brush(key);

    public string Text(string key) => _text(key);

    public string Language { get; }

    public ILauncherInfo Launcher { get; }

    public IPluginSettings Settings { get; }

    public IPluginLog Log { get; }

    public string DataDirectory { get; }

    public double Width => _width;

    public double Height => _height;

    public Rect AnchorRect => _anchorRect;

    public IHostWindowState Window { get; }

    public event EventHandler<OverlayGeometryChangedEventArgs>? GeometryChanged;

    private Action<double, double>? _saveWidgetPosition;
    private Action? _resetWidgetPosition;
    public bool LayoutLocked { get; private set; } = true;
    public Windows.Foundation.Point? WidgetPosition { get; private set; }
    public Rect WidgetBounds { get; private set; }
    public event EventHandler? WidgetLayoutChanged;

    private Func<Rect, double, Rect>? _boundsAt;
    private Rect _rightColumn;
    public Rect WidgetBoundsAt(double xRatio) =>
        _boundsAt is null || !double.IsFinite(xRatio) ? WidgetBounds :
        xRatio >= 1 ? _rightColumn : _boundsAt(_anchorRect, Math.Max(0, xRatio));

    internal void Detach()
    {
        HitTestRequested = null;
        VisibleRequested = null;
        SoundRequested = null;
        _saveWidgetPosition = null;
        _resetWidgetPosition = null;
        _boundsAt = null;
        GeometryChanged = null;
        WidgetLayoutChanged = null;
    }

    internal void ConfigureWidgetLayout(Action<double, double> save, Action reset,
        Func<Rect, double, Rect>? boundsAt = null)
    {
        _boundsAt = boundsAt;
        _saveWidgetPosition = save;
        _resetWidgetPosition = reset;
    }

    public void SaveWidgetPosition(double xRatio, double yRatio)
    {
        if (!LayoutLocked && double.IsFinite(xRatio) && double.IsFinite(yRatio))
            _saveWidgetPosition?.Invoke(Math.Clamp(xRatio, 0, 1), Math.Clamp(yRatio, 0, 1));
    }

    public void ResetWidgetPosition()
    {
        if (!LayoutLocked)
            _resetWidgetPosition?.Invoke();
    }

    /// <summary>
    /// 记录新的可用区域并通知插件。半像素以内的变化不通知：窗口拖动会连着来几十次
    /// SizeChanged，每次都让插件清屏重排的话，画面会一直抖。
    /// </summary>
    internal void UpdateGeometry(double width, double height, double rasterScale, Rect anchorRect = default,
        Rect widgetBounds = default)
    {
        static bool Changed(Rect a, Rect b) =>
            Math.Abs(a.X - b.X) >= .5 || Math.Abs(a.Y - b.Y) >= .5 ||
            Math.Abs(a.Width - b.Width) >= .5 || Math.Abs(a.Height - b.Height) >= .5;

        // The account and widget column can move independently of the viewport.
        // Publish them with the anchor so the worker only sees complete layouts.
        var column = _boundsAt?.Invoke(anchorRect, 1) ?? default;
        bool widgetChanged = Changed(WidgetBounds, widgetBounds) || Changed(_rightColumn, column);
        bool geometryChanged = Math.Abs(_width - width) >= .5 || Math.Abs(_height - height) >= .5 ||
            Changed(_anchorRect, anchorRect) || _rasterScale != rasterScale;
        if (!widgetChanged && !geometryChanged)
            return;

        if (geometryChanged)
        {
            _width = width;
            _height = height;
            _rasterScale = rasterScale;
            _anchorRect = anchorRect;
        }
        WidgetBounds = widgetBounds;
        _rightColumn = column;
        if (widgetChanged) WidgetLayoutChanged?.Invoke(this, EventArgs.Empty);
        GeometryChanged?.Invoke(this, new OverlayGeometryChangedEventArgs
        {
            Width = _width,
            Height = _height,
            RasterScale = _rasterScale,
            AnchorRect = _anchorRect,
        });
    }

    public void SetHitTestVisible(bool visible) => HitTestRequested?.Invoke(visible);

    public void SetOverlayVisible(bool visible) => VisibleRequested?.Invoke(visible);

    public void PlaySound(string actionId) => SoundRequested?.Invoke(actionId);
}

/// <summary>The <see cref="IPluginHost"/> a plugin receives in Initialize.</summary>
internal sealed class PluginHostFacade : IPluginHost, IPluginHostV8
{
    private readonly LauncherPluginServices _services;
    private readonly Dictionary<string, IPluginSettings> _settings;
    private readonly LauncherPluginHost _owner;
    private readonly string _identity;
    private readonly LoadedPlugin _session;

    internal IDanmakuNotifications? DanmakuNotifications => _session.NativeWidget ? _owner.DanmakuNotifications : null;
    internal PluginNotifications Notifications => _session.Notifications;
    private PluginThemeService? _theme;
    private PluginWindowService? _window;
    private PluginStorageService? _storage;
    private PluginSystemService? _system;
    private PluginRankBadgeService? _badges;

    internal PluginHostFacade(PluginManifest manifest, LauncherPluginServices services,
        Dictionary<string, IPluginSettings> settings, LauncherPluginHost owner,
        string identity, LoadedPlugin session)
    {
        Manifest = manifest;
        Log = new PluginLogger(manifest.Id);
        _services = services;
        _settings = settings;
        _owner = owner;
        _identity = identity;
        _session = session;
        Events = session.Events = new PluginEventBus(services.Events);
    }

    public PluginManifest Manifest { get; }
    public IPluginLog Log { get; }

    public ILauncherInfo Launcher => _services.Snapshot();

    private IPluginHostBridge Bridge => _services.Bridge;

#if MODULE_FAULT_TESTS
    private PluginWorker.DanmakuProbeServices? _probe;
    private PluginWorker.DanmakuProbeServices? DanmakuProbe =>
        _session.IsDanmakuWidget ? _probe ??= new() : null;
#endif

    public IHttpAccess Http =>
#if MODULE_FAULT_TESTS
        (IHttpAccess?)DanmakuProbe ??
#endif
        _session.DanmakuHttp ?? _owner.Http;

    public IHostWindowState Window => _window ??= new PluginWindowService(Bridge, _owner.Window, Notifications);

    public IPluginAccount Account =>
#if MODULE_FAULT_TESTS
        (IPluginAccount?)DanmakuProbe ??
#endif
        _owner.Account;

    public IThemeService Theme =>
        _theme ??= new PluginThemeService(Manifest, _owner, Bridge, SettingsFor(), _identity, _session);

    /// <summary>Same instance as <see cref="Theme"/>, typed so the host can raise changes.</summary>
    internal PluginThemeService ThemeService => (PluginThemeService)Theme;

    public IStorageService Storage =>
        _storage ??= new PluginStorageService(Manifest.Id, () => _owner.FolderFor(Manifest.Id),
            () => _owner.CanUseStorage(Manifest, _identity, _session, out _));

    public ISystemService System => _system ??= new PluginSystemService(_services.ReadLoad);

    public ILauncherEvents Events { get; }

    public IRankBadgeService Badges => _badges ??= new PluginRankBadgeService(Bridge);

    public IReadOnlyList<ModDefinition> Mods => _owner.ModsFor(Manifest.Id);

    private IFilePickerService? _files;
    private IPluginBus? _bus;
    private PluginModBridgeService? _modBridge;
    private IPluginDialogService? _dialogs;

    public IFilePickerService Files => _files ??= new PluginFilePickerService(Bridge);

    public IPluginBus Bus => _bus ??= new PluginBusHandle(_owner.Bus, Manifest.Id);

    /// <summary>Contract v10 Workshop Mod bridge, resolved through <see cref="Services"/>.</summary>
    internal PluginModBridgeService ModBridge =>
        _modBridge ??= new PluginModBridgeService(() => _services.Bridge, _services.ModBridgeBus);

    /// <summary>Contract v10 native dialog service, resolved through <see cref="Services"/>.</summary>
    internal IPluginDialogService Dialogs =>
        _dialogs ??= new PluginDialogService(() => _services.Bridge, _session.Worker?.Lifetime ?? default);

    private IPluginServices? _serviceContainer;

    /// <summary>Typed service container (v7). See <see cref="PluginServiceBindings"/> for the table.</summary>
    public IPluginServices Services => _serviceContainer ??= new PluginServicesHandle(this);

    /// <summary>The capability switches this plugin's host currently presents.</summary>
    internal CapabilityGrants OwnerGrants => _owner.CurrentGrants;

    internal bool AllowsCapability(string capability) =>
        _owner.CanUse(Manifest, _identity, _session, capability, out _);

    public void ShowNotice(string title, string detail) =>
        Notifications.Show("general", title, detail);

    public void CopyToClipboard(string text) => Bridge.CopyText(text ?? string.Empty);

    public bool HasCapability(string capability) =>
        _owner.CanUse(Manifest, _identity, _session, capability, out _);

    internal event EventHandler<string>? RefreshRequested;

    public void RequestRefresh()
    {
        try
        {
            RefreshRequested?.Invoke(this, Manifest.Id);
        }
        catch (Exception error)
        {
            Log.Error("RequestRefresh 处理失败", error);
        }
    }

    public void ExecuteCommand(string commandId) => _owner.ExecuteCommand(Manifest.Id, commandId);

    internal IPluginSettings SettingsFor() =>
        _settings.TryGetValue(Manifest.Id, out var existing)
            ? existing
            : _settings[Manifest.Id] = new PluginSettingsStore(Manifest.Id);
}

internal sealed class PluginLogger : IPluginLog
{
    private readonly string _pluginId;

    internal PluginLogger(string pluginId) => _pluginId = pluginId;

    public void Info(string message) => LauncherLog.Write("plugins", $"{_pluginId}：{message}");

    public void Warn(string message) => LauncherLog.Warn("plugins", $"{_pluginId}：{message}");

    public void Error(string message, Exception? error = null) =>
        LauncherLog.Error("plugins", $"{_pluginId}：{message}{(error is null ? "" : $" :: {error}")}");
}

/// <summary>
/// Per-plugin key/value store under <c>LauncherPaths.DataDir/plugin-settings/&lt;id&gt;.json</c>
/// (with read fallback from legacy <c>plugins/&lt;dir&gt;/settings.json</c>). Values are
/// coerced on read, so a hand-edited file cannot crash a widget.
/// </summary>
internal sealed class PluginSettingsStore : IPluginSettings
{
    private readonly string _pluginId;
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly object _publish = new();
    private long _sequence, _committed;
    private bool _loaded;

    internal PluginSettingsStore(string pluginId)
    {
        _pluginId = pluginId;
    }

    private string PrimaryFilePath()
    {
        // 可逆转义，而不是"非法字符换成 '_'"：那种映射是多对一的，com/a 和 com_a
        // 会落到同一份 settings.json 上互相覆盖。超长 id 补哈希后缀，保证文件名够短。
        string safeId = Uri.EscapeDataString(_pluginId ?? string.Empty);
        if (safeId.Length == 0)
        {
            safeId = "plugin";
        }
        else if (safeId.Length > 96)
        {
            string hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(_pluginId!)))[..12];
            safeId = safeId[..96] + "-" + hash;
        }
        return Path.Combine(LauncherPaths.DataDir, "plugin-settings", $"{safeId}.json");
    }

    private string? LegacyFilePath()
    {
        foreach (string root in new[] { LauncherPluginHost.UserPluginRoot(), LauncherPluginHost.BuiltInPluginRoot() }
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // One folder per plugin id keeps settings next to the plugin that owns them.
            foreach (string dir in SafeDirectories(root))
            {
                string manifest = Path.Combine(dir, PluginContract.ManifestFileName);
                if (!File.Exists(manifest))
                    continue;
                try
                {
                    using var stream = File.OpenRead(manifest);
                    var parsed = JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options);
                    if (parsed is not null && string.Equals(parsed.Id, _pluginId, StringComparison.OrdinalIgnoreCase))
                    {
                        string legacy = Path.Combine(dir, "settings.json");
                        if (File.Exists(legacy))
                            return legacy;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or JsonException or InvalidDataException)
                {
                    continue;
                }
            }
        }
        return null;
    }

    private static IEnumerable<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private readonly SemaphoreSlim _loading = new(1, 1);

    internal async Task<bool> LoadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate) if (_loaded) return true;
        await _loading.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_gate) if (_loaded) return true;
            return await Task.Run(() => Load(token), token).ConfigureAwait(false);
        }
        finally { _loading.Release(); }
    }

    private void EnsureLoaded()
    {
        if (!_loaded) Load(default);
    }

    private bool Load(CancellationToken token)
    {
        Dictionary<string, string>? stored = null;
        try
        {
            string primary = PrimaryFilePath();
            string? path = File.Exists(primary) ? primary : LegacyFilePath();
            if (path != null && File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                stored = JsonSerializer.Deserialize<Dictionary<string, string>>(stream, PluginJson.Options);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：设置读取失败 —— {error.Message}");
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_loaded) return true;
                return _loaded = error is JsonException && ParkCorruptFile();
            }
        }
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_loaded) return true;
            if (stored != null)
                foreach (var pair in stored)
                    _values[pair.Key] = pair.Value;
            return _loaded = true;
        }
    }

    /// <summary>Renames an unreadable settings file aside so a later save cannot silently destroy it.</summary>
    private bool ParkCorruptFile()
    {
        try
        {
            string path = PrimaryFilePath();
            if (!File.Exists(path))
                return false;
            File.Move(path, $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}", overwrite: false);
            LauncherLog.Write("plugins", $"{_pluginId}：设置文件已损坏，已备份为 .corrupt-*");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：损坏设置备份失败 —— {error.Message}");
            return false;
        }
    }

    public string Get(string key, string defaultValue = "")
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _values.TryGetValue(key, out var value) ? value : defaultValue;
        }
    }

    public double GetNumber(string key, double defaultValue = 0) =>
        double.TryParse(Get(key), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value) ? value : defaultValue;

    public bool GetFlag(string key, bool defaultValue = false) =>
        bool.TryParse(Get(key), out bool value) ? value : defaultValue;

    /// <summary>
    /// A copy of every stored value. Used by the host to restore theme overrides without
    /// the plugin having to be asked; not part of the contract on purpose.
    /// </summary>
    internal IReadOnlyDictionary<string, string> Snapshot()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Set(string key, string value)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_loaded) _values[key] = value;
        }
    }

    public void SetNumber(string key, double value) =>
        Set(key, value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));

    public void SetFlag(string key, bool value) => Set(key, value ? "true" : "false");

    public void Save() => SaveCore(default);

    internal Task SaveAsync(CancellationToken token) => Task.Run(() => SaveCore(token), token);

    private void SaveCore(CancellationToken token)
    {
        Dictionary<string, string> snapshot;
        long version;
        lock (_gate)
        {
            // Set always loads first. A save before first use has nothing to persist.
            if (!_loaded) return;
            token.ThrowIfCancellationRequested();
            snapshot = new(_values, _values.Comparer);
            version = ++_sequence;
        }
        string? temporary = null;
        try
        {
            string path = PrimaryFilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
                JsonSerializer.Serialize(stream, snapshot, PluginJson.Options);
            lock (_publish)
            {
                token.ThrowIfCancellationRequested();
                if (version <= _committed) return;
                File.Move(temporary, path, overwrite: true);
                temporary = null;
                _committed = version;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：设置写入失败 —— {error.Message}");
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
