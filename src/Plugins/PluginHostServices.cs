using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// The window-side half of the plugin contract. Implemented by <see cref="MainWindow"/> so
/// plugin services never reach into window internals directly; the indirection also keeps
/// the services testable without a window.
/// </summary>
internal interface IPluginHostBridge
{
    ThemeSnapshot SnapshotTheme();

    IReadOnlyList<ThemePackInfo> ThemePacks();

    bool ActivateThemePack(string themePackId);

    bool WindowIsActive { get; }

    bool WindowIsMinimized { get; }

    void ShowNotice(string title, string detail);

    /// <summary>Copies text to the clipboard; the window marshals it to the UI thread.</summary>
    void CopyText(string text);

    /// <summary>Installs a .vitheme archive and returns the installed pack, or null on failure.</summary>
    Task<ThemePackInfo?> InstallThemePackAsync(string archivePath, CancellationToken token);

    /// <summary>Removes an installed theme pack. Returns false when it is unknown or in use.</summary>
    Task<bool> UninstallThemePackAsync(string themePackId, CancellationToken token);

    /// <summary>Native file / folder dialog; the window marshals it to the UI thread.</summary>
    Task<string?> PickPathAsync(PluginPathRequest request);

    /// <summary>建一枚和主界面一模一样的身份标签；认不出的 rank id 返回 null。</summary>
    FrameworkElement? CreateRankBadge(string rankId, string? colorId);

    /// <summary>同上，但按 <paramref name="fontSize"/> 缩放（弹幕里的标签要比昵称还小一档）。</summary>
    FrameworkElement? CreateRankBadge(string rankId, string? colorId, double fontSize);

    MachineLoad ReadMachineLoad();

    /// <summary>Inspects Workshop Mod status relative to the currently selected repository (v10).</summary>
    ModBridgeSnapshot GetModStatus(string modId);
    Task<ModBridgeSnapshot> GetModStatusAsync(string modId, CancellationToken cancellation) =>
        Task.FromResult(GetModStatus(modId));

    /// <summary>Opens Settings → Workshop focused on <paramref name="modId"/> (v10).</summary>
    void OpenWorkshopMod(string modId);

    /// <summary>Opens Settings → Installed Mods (v10).</summary>
    void OpenInstalledMods(string? modId = null);

    /// <summary>Prompts user confirmation then runs the registered Mod repair/redeploy handler (v10).</summary>
    Task<ModBridgeActionResult> RequestRepairModAsync(string modId, CancellationToken cancellation = default);

    /// <summary>Native themed confirmation dialog (v10).</summary>
    Task<bool> ConfirmPluginDialogAsync(string title, string message, string confirmText, string cancelText,
        bool destructive = false, CancellationToken cancellation = default);

    /// <summary>Native themed key-capture dialog (v10).</summary>
    Task<string?> PickPluginHotkeyAsync(string title, string currentKey, string? defaultKey = "F3",
        string? hint = null, CancellationToken cancellation = default);

    /// <summary>Native themed live QR code dialog (v10).</summary>
    Task<IPluginQrDialog?> ShowPluginQrDialogAsync(string title, string subtitle,
        string? initialStatus = null, CancellationToken cancellation = default);
}

/// <summary>What kind of path the plugin asked for.</summary>
internal enum PluginPathKind
{
    File,
    Folder,
    Save,
}

/// <summary>One dialog request, already reduced to what the native dialog needs.</summary>
internal sealed class PluginPathRequest
{
    internal PluginPathKind Kind { get; init; }

    internal string Title { get; init; } = string.Empty;

    internal string SuggestedFileName { get; init; } = string.Empty;

    /// <summary>Patterns such as <c>*.vitheme</c>; empty means "any file".</summary>
    internal IReadOnlyList<string> Patterns { get; init; } = [];
}

/// <summary>Palette keys the shell actually paints with, in a stable order.</summary>
internal static class PluginPaletteKeys
{
    internal static readonly string[] Overridable =
    [
        "SurfaceBrush", "LineBrush", "TextBrush", "MutedBrush", "AccentBrush",
        "AccentLabelBrush", "BadgeBrush", "BadgeLabelBrush", "FocusBrush", "FocusHaloBrush",
        "GreetingAccentBrush", "GreetingOnlineBrush", "SurfaceHoverBrush", "SurfacePressedBrush",
        "SurfaceHoverBorderBrush", "RailButtonHoverBrush", "RailButtonHoverForegroundBrush",
        "RailButtonPressedBrush",
    ];

    internal static bool IsOverridable(string key) =>
        Overridable.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Brush keys that would make the launcher unreadable when fully transparent.</summary>
    internal static bool MustStayVisible(string key) =>
        key is "SurfaceBrush" or "TextBrush" or "MutedBrush";
}

/// <summary>
/// Per-plugin view of the theme. Reads the live snapshot from the window, writes go through
/// the host's shared override table so several theme plugins cannot silently fight over one
/// brush without the launcher knowing.
/// </summary>
internal sealed class PluginThemeService : IThemeService
{
    private readonly PluginManifest _manifest;
    private readonly LauncherPluginHost _owner;
    private readonly IPluginHostBridge _bridge;
    private readonly IPluginSettings _settings;
    private readonly string _identity;
    private readonly LoadedPlugin _session;

    private CancellationTokenSource _writes = new();

    internal void RevokeWrites() => Interlocked.Exchange(ref _writes, new CancellationTokenSource()).Cancel();

    internal PluginThemeService(PluginManifest manifest, LauncherPluginHost owner,
        IPluginHostBridge bridge, IPluginSettings settings, string identity, LoadedPlugin session)
    {
        _manifest = manifest;
        _owner = owner;
        _bridge = bridge;
        _settings = settings;
        _identity = identity;
        _session = session;
    }

    public ThemeSnapshot Current => _bridge.SnapshotTheme();

    public event EventHandler<ThemeChangedEventArgs>? Changed;

    internal void RaiseChanged()
    {
        PluginCallbacks.Publish(Changed, handler => handler(this, new ThemeChangedEventArgs(Current)),
            error => _owner.LogFor(_manifest.Id).Error("主题变更处理失败", error));
    }

    public IReadOnlyList<ThemePackInfo> Packs => _bridge.ThemePacks();

    public bool ActivateThemePack(string themePackId)
    {
        if (!_owner.CanThemeOverride(_manifest, _identity, _session, out string reason))
        {
            _owner.LogFor(_manifest.Id).Warn($"切换主题包被拒绝：{reason}");
            return false;
        }
        if (string.IsNullOrWhiteSpace(themePackId))
            return false;
        bool switched = _bridge.ActivateThemePack(themePackId);
        if (!switched)
            _owner.LogFor(_manifest.Id).Warn($"主题包不存在：{themePackId}");
        return switched;
    }

    public Task<ThemePackInfo?> InstallThemePackAsync(string archivePath) => InstallThemePackAsync(archivePath, default);

    internal async Task<ThemePackInfo?> InstallThemePackAsync(string archivePath, CancellationToken token)
    {
        using var write = CancellationTokenSource.CreateLinkedTokenSource(token, Volatile.Read(ref _writes).Token);
        token = write.Token;
        if (!_owner.CanThemeOverride(_manifest, _identity, _session, out string reason))
        {
            _owner.LogFor(_manifest.Id).Warn($"安装主题包被拒绝：{reason}");
            return null;
        }
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            _owner.LogFor(_manifest.Id).Warn($"主题包文件不存在：{archivePath}");
            return null;
        }

        try
        {
            ThemePackInfo? installed = await _bridge.InstallThemePackAsync(archivePath, token);
            _owner.LogFor(_manifest.Id).Info(installed is null
                ? $"主题包安装失败：{archivePath}"
                : $"主题包已安装：{installed.Id}");
            return installed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            _owner.LogFor(_manifest.Id).Error($"主题包安装失败：{archivePath}", error);
            return null;
        }
    }

    // The synchronous API is implemented by WorkerHost. Host dispatch uses the async bridge.
    bool IThemeService.UninstallThemePack(string themePackId) => false;

    internal async Task<bool> UninstallThemePackAsync(string id, CancellationToken token)
    {
        using var write = CancellationTokenSource.CreateLinkedTokenSource(token, Volatile.Read(ref _writes).Token);
        return CanUninstall() && ReportRemoval(id, await _bridge.UninstallThemePackAsync(id, write.Token));
    }

    private bool CanUninstall()
    {
        if (!_owner.CanThemeOverride(_manifest, _identity, _session, out string reason))
        {
            _owner.LogFor(_manifest.Id).Warn($"卸载主题包被拒绝：{reason}");
            return false;
        }
        return true;
    }

    private bool ReportRemoval(string themePackId, bool removed)
    {
        _owner.LogFor(_manifest.Id).Info(removed
            ? $"主题包已卸载：{themePackId}"
            : $"主题包未卸载（不存在或被占用）：{themePackId}");
        return removed;
    }

    public IReadOnlyList<string> OverridableBrushKeys => PluginPaletteKeys.Overridable;

    public IReadOnlyDictionary<string, Color> BrushOverrides => _owner.OverridesOf(_manifest.Id);

    public bool OverrideBrush(string brushKey, Color color) => ApplyBrush(brushKey, color, null);

    internal async Task<bool> EditBrushAsync(string? key, Color? color, CancellationToken token)
    {
        if (_settings is not PluginSettingsStore store || !await store.LoadAsync(token)) return false;
        token.ThrowIfCancellationRequested();
        Task write = Task.CompletedTask;
        void Persist() => write = store.SaveAsync(token);
        bool applied = true;
        if (key == null) _owner.ClearBrushOverrides(_manifest.Id, store, Persist);
        else if (color is { } value) applied = ApplyBrush(key, value, Persist);
        else applied = _owner.ClearBrushOverride(_manifest.Id, key, store, Persist);
        await write;
        return applied;
    }

    private bool ApplyBrush(string brushKey, Color color, Action? persist)
    {
        if (!_owner.CanThemeOverride(_manifest, _identity, _session, out string reason))
        {
            _owner.LogFor(_manifest.Id).Warn($"改主题被拒绝：{reason}");
            return false;
        }
        if (!PluginPaletteKeys.IsOverridable(brushKey))
        {
            _owner.LogFor(_manifest.Id).Warn($"未知画刷键：{brushKey}");
            return false;
        }
        if (color.A == 0 && PluginPaletteKeys.MustStayVisible(brushKey))
        {
            _owner.LogFor(_manifest.Id).Warn($"拒绝把 {brushKey} 设为全透明（会让界面不可读）");
            return false;
        }

        return _owner.SetBrushOverride(_manifest.Id, brushKey, color, _settings, persist);
    }

    public bool ClearBrushOverride(string brushKey) =>
        _owner.ClearBrushOverride(_manifest.Id, brushKey, _settings);

    public void ClearBrushOverrides() => _owner.ClearBrushOverrides(_manifest.Id, _settings);
}

/// <summary>Window facts and the launcher's own notice window.</summary>
internal sealed class PluginWindowService : IHostWindowState
{
    private readonly IPluginHostBridge _bridge;
    private readonly IHostWindowState _state;

    private readonly IPluginNotifications? _notifications;
    internal PluginWindowService(IPluginHostBridge bridge, IHostWindowState state, IPluginNotifications? notifications = null)
    {
        _notifications = notifications;
        _bridge = bridge;
        _state = state;
    }

    public bool IsActive => _state.IsActive;

    public bool IsMinimized => _state.IsMinimized;

    public event EventHandler<bool>? ActiveChanged
    {
        add => _state.ActiveChanged += value;
        remove => _state.ActiveChanged -= value;
    }

    public event EventHandler<bool>? MinimizedChanged
    {
        add => _state.MinimizedChanged += value;
        remove => _state.MinimizedChanged -= value;
    }

    public void ShowNotice(string title, string detail)
    {
        if (_notifications is not null) _notifications.Show("general", title, detail);
        else _bridge.ShowNotice(title ?? string.Empty, detail ?? string.Empty);
    }
}

/// <summary>
/// 宿主自己的身份标签工厂。标签本身由窗口创建（动效、圆角、高对比度都在窗口那边），
/// 这里只做一层转发，插件拿到的就是主界面昵称旁那一枚。
/// </summary>
internal sealed class PluginRankBadgeService : IRankBadgeService
{
    private readonly IPluginHostBridge _bridge;

    internal PluginRankBadgeService(IPluginHostBridge bridge) => _bridge = bridge;

    public FrameworkElement? Create(string rankId, string? colorId = null) =>
        string.IsNullOrWhiteSpace(rankId) ? null : _bridge.CreateRankBadge(rankId.Trim(), colorId);

    public FrameworkElement? Create(string rankId, string? colorId, double fontSize) =>
        string.IsNullOrWhiteSpace(rankId) ? null : _bridge.CreateRankBadge(rankId.Trim(), colorId, fontSize);
}

/// <summary>
/// A plugin's own folder, with containment enforced here rather than trusted to the plugin.
/// </summary>
internal sealed class PluginStorageService : IStorageService
{
    private readonly string _pluginId;
    private readonly Func<string> _folder;
    private readonly Func<bool> _allowWrite;

    /// <param name="folder">Resolves the plugin's folder; empty once the plugin is no longer loaded.</param>
    /// <param name="allowWrite">
    /// Read on every call: the player can switch storage off while the plugin runs, and a value
    /// captured at construction would keep letting it write until the next restart.
    /// </param>
    internal PluginStorageService(string pluginId, Func<string> folder, Func<bool> allowWrite)
    {
        _pluginId = pluginId;
        _folder = folder;
        _allowWrite = allowWrite;
    }

    /// <summary>The plugin's data folder, or empty when it is no longer loaded.</summary>
    public string Directory
    {
        get
        {
            string folder = _folder();
            return string.IsNullOrEmpty(folder) ? string.Empty : Path.Combine(folder, "data");
        }
    }

    public string Resolve(string relativePath)
    {
        string root = Directory;
        if (root.Length == 0)
            return string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
            return root;

        string cleaned = relativePath.Replace('\\', '/').Trim();
        if (cleaned.StartsWith('/') || Path.IsPathRooted(relativePath))
            return string.Empty;
        if (cleaned.Split('/').Any(part => part == ".."))
            return string.Empty;

        string full = Path.GetFullPath(Path.Combine(root, cleaned));
        string rootFull = Path.GetFullPath(root);
        return full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               || string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase)
            ? full
            : string.Empty;
    }

    public bool TryReadText(string relativePath, out string text)
    {
        text = string.Empty;
        string path = Resolve(relativePath);
        if (path.Length == 0 || !File.Exists(path))
            return false;
        try
        {
            text = File.ReadAllText(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：读文件失败 {relativePath} —— {error.Message}");
            return false;
        }
    }

    public bool TryWriteText(string relativePath, string text)
    {
        if (!_allowWrite())
        {
            LauncherLog.Write("plugins", $"{_pluginId}：没有 storage.write 能力，拒绝写 {relativePath}");
            return false;
        }
        string path = Resolve(relativePath);
        if (path.Length == 0)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：拒绝写越界路径 {relativePath}");
            return false;
        }
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text ?? string.Empty);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：写文件失败 {relativePath} —— {error.Message}");
            return false;
        }
    }

    public bool TryDelete(string relativePath)
    {
        if (!_allowWrite())
        {
            LauncherLog.Write("plugins", $"{_pluginId}：没有 storage.write 能力，拒绝删除 {relativePath}");
            return false;
        }
        string path = Resolve(relativePath);
        if (path.Length == 0)
            return false;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            else if (System.IO.Directory.Exists(path))
                System.IO.Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：删除失败 {relativePath} —— {error.Message}");
            return false;
        }
    }

    public bool Exists(string relativePath)
    {
        string path = Resolve(relativePath);
        return path.Length > 0 && (File.Exists(path) || System.IO.Directory.Exists(path));
    }
}

/// <summary>Machine facts, sharing the launcher's sampler.</summary>
internal sealed class PluginSystemService : ISystemService
{
    private readonly Func<MachineLoad> _load;

    internal PluginSystemService(Func<MachineLoad> load) => _load = load;

    public int ProcessorCount => Environment.ProcessorCount;

    public string OsVersion => Environment.OSVersion.Version.ToString();

    public MachineLoad ReadLoad() => _load();
}
