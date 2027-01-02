using System.IO;
using System.Runtime.Loader;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// Loads plugins from the <c>plugins</c> folder next to the launcher.
///
/// External DLLs always run in workers. The home danmaku component is compiled into
/// the launcher and shares only the settings, services and overlay registration here.
/// </summary>
internal sealed class LauncherPluginHost
{
    private readonly List<LoadedPlugin> _plugins = [];
    // Reserve CPU for workers already initializing their UI. Their callback clocks
    // are running while the next batch of CLRs starts, especially on small hosts.
    private static readonly int BootLimit = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
    private readonly SemaphoreSlim _workerBoots = new(BootLimit, BootLimit);
    private readonly Dictionary<string, IPluginSettings> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _replacing = new(StringComparer.OrdinalIgnoreCase);
    private readonly PluginCapabilityPolicyStore _capabilityPolicy;
    private readonly PluginCapabilitySessionRegistry _capabilitySessions = new();
    // 禁用列表不存在时按首次扫描处理，内置弹幕除外。
    private bool _disabledListExisted;
    private bool _pluginSettingsReadFailed;
    private bool _danmakuCleanupScheduled;
    private readonly LauncherPluginServices _services;
    private readonly PluginAccountService _account;
    private bool _started;
    private int _shutdown;
    private bool Closed => Volatile.Read(ref _shutdown) != 0;

    /// <summary>
    /// Palette brushes replaced by plugins, keyed by palette key. The first plugin to claim
    /// a key wins; a later claim is refused and logged rather than silently fighting.
    /// </summary>
    private readonly Dictionary<string, (string PluginId, Windows.UI.Color Color, long Order)> _brushOverrides =
        new(StringComparer.OrdinalIgnoreCase);
    // Zero denotes a live claim. Saved claims compete in scan order, independent of disk latency.
    private long _loadOrder;
    private readonly Dictionary<string, long> _clearedThrough =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised after <see cref="_brushOverrides"/> changed, so the window can repaint.</summary>
    internal Action? ThemeOverridesChanged;

    private bool _inThemeNotification;

    /// <summary>
    /// Set when a brush changed while a theme notification was in flight: the repaint would
    /// re-enter the notification that produced it, so it is deferred until the notification ends.
    /// </summary>
    private bool _pendingRepaint;

    /// <summary>
    /// Guards <see cref="_brushOverrides"/>. The contract lets a plugin restyle a brush from any
    /// thread while the UI thread is reading the table during ApplyAppearance, so the dictionary
    /// must not be touched without it.
    /// </summary>
    private readonly object _overridesGate = new();

    /// <summary>The shared language / repository bus for this window.</summary>
    internal PluginEventBus Events => _services.Events;

    /// <summary>Notifies companion plugins subscribed to <see cref="IModBridgeService.Changed"/>.</summary>
    internal void NotifyModBridgeChanged() => _services.ModBridgeBus.RaiseChanged();

    /// <summary>
    /// Host-registered Workshop Mod repair / same-version redeploy handler invoked by
    /// <see cref="IModBridgeService.RequestRepairModAsync"/> ONLY after explicit user confirmation.
    /// </summary>
    internal Func<ModBridgeSnapshot, CancellationToken, Task<(bool Ok, string Message)>>? ModRepairHandler { get; set; }

    /// <summary>The in-process plugin message bus; one instance per window.</summary>
    internal PluginBus Bus { get; } = new();

    private readonly PluginStartupPolicy.Session _entryPolicy;
    internal IDanmakuNotifications? DanmakuNotifications { get; init; }
    internal PluginNotificationCatalog NotificationCatalog { get; init; } = new();

    internal LauncherPluginHost(LauncherPluginServices services)
    {
        _services = services;
        _services.Events.RepositoryChanged += (_, _) => _services.ModBridgeBus.RaiseChanged();
        // One instance for the whole session: a plugin may keep the reference it got in
        // Initialize, so replacing the object later would silently stop its Changed event.
        _account = new PluginAccountService();
        LoadDisabledList();
        LoadPreferences();
        _entryPolicy = new(Environment.GetEnvironmentVariable("LAUNCHER_VI_DECLARATIVE_ONLY") == "1", _pluginSettingsReadFailed);
        _capabilityPolicy = new PluginCapabilityPolicyStore(
            Path.Combine(LauncherPaths.DataDir, "plugins-capabilities.json"),
            Path.Combine(LauncherPaths.DataDir, "plugins-capabilities.fail-closed"));
        _capabilityPolicy.Load();
    }

    /// <summary>
    /// Network access handed to every plugin, so plugin traffic obeys the player's 连接
    /// settings. Assigned by the window before <see cref="Start"/>; plugins loaded without
    /// it get a direct-connection fallback rather than a null.
    /// </summary>
    internal IHttpAccess Http { get; set; } = new PluginHttpAccess();

    /// <summary>Window foreground / minimisation state handed to every plugin.</summary>
    internal IHostWindowState Window { get; set; } = new HostWindowState();

    /// <summary>The account capability every plugin sees as <see cref="IPluginHost.Account"/>.</summary>
    internal IPluginAccount Account => _account;

    /// <summary>
    /// The window points the capability at "where the current account lives". Called once,
    /// before <see cref="Start"/>, so plugins can already read it from Initialize.
    /// </summary>
    internal void AttachAccount(Func<LauncherAccount?> current, Func<string, CancellationToken, Task<bool>>? onAuthRejected = null) =>
        _account.SetSource(current, onAuthRejected);

    /// <summary>
    /// Tell the loaded plugins that the account switched (sign-in / sign-out / another
    /// account). Only subscribers of <see cref="IPluginAccount.Changed"/> hear it, each one
    /// isolated: a faulty handler must not stop the others, nor reach the account UI.
    /// </summary>
    internal void NotifyAccountChanged() => _account.Publish();

    internal event EventHandler? AccountPreferencesUpdated
    {
        add => _account.PreferencesUpdated += value;
        remove => _account.PreferencesUpdated -= value;
    }

    internal IReadOnlyList<LoadedPlugin> Plugins => _plugins;

    /// <summary>Raised when a plugin calls <see cref="IPluginHost.RequestRefresh"/>.</summary>
    internal event EventHandler<string>? WidgetRefreshRequested;

    private static void ReportCallbackFailure(Exception error) =>
        LauncherLog.Write("plugins", $"刷新回调失败 —— {error.Message}");

    private void RefreshWidget(string id) =>
        PluginCallbacks.Publish(WidgetRefreshRequested, handler => handler(this, id), ReportCallbackFailure);

    /// <summary>Executes a declared command on the specified plugin, logging any failure.</summary>
    internal void ExecuteCommand(string pluginId, string commandId) =>
        DispatchCommand(pluginId, commandId, null, fromWidget: false);

    /// <summary>
    /// Executes a parameterized command (contract v10) on the specified plugin:
    /// tries <see cref="ICommandProviderV10.TryExecuteCommand"/> first, then falls back to
    /// <see cref="ICommandProvider"/>.
    /// </summary>
    internal void ExecuteCommand(string pluginId, string commandId, string? argument) =>
        DispatchCommand(pluginId, commandId, argument, fromWidget: true);

    internal Action<string, string?> BindWidgetCommand(LoadedPlugin plugin, bool parameterized)
    {
        var worker = plugin.Worker;
        var instance = plugin.Instance;
        return (command, argument) =>
        {
            if (plugin.Enabled && ReferenceEquals(plugin.Worker, worker) && ReferenceEquals(plugin.Instance, instance)
                && ReferenceEquals(FindPlugin(plugin.Manifest.Id), plugin))
                DispatchCommand(plugin.Manifest.Id, command, argument, parameterized);
        };
    }

    private void DispatchCommand(string pluginId, string commandId, string? argument, bool fromWidget)
    {
        if (Closed) return;
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(commandId))
            return;

        var plugin = _plugins.FirstOrDefault(p =>
            p.Enabled && string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null)
            return;

        if (fromWidget && plugin.CommandProviderV10 is { } providerV10)
        {
            try
            {
                if (providerV10.TryExecuteCommand(commandId, argument))
                    return;
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"{pluginId} 参数化命令 {commandId} 执行失败：{error.Message}");
                return;
            }
        }

        var command = plugin.Commands.FirstOrDefault(c =>
            string.Equals(c.Id, commandId, StringComparison.OrdinalIgnoreCase));
        if (command?.Execute is null)
            return;

        try
        {
            command.Execute();
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"{pluginId} 命令 {commandId} 执行失败：{error.Message}");
        }
    }

    // ---- user-facing management -------------------------------------------------

    private static string DisabledListPath()
    {
        string dataDir = LauncherPaths.DataDir;
        return Path.Combine(dataDir, "plugins-disabled.json");
    }

    private void LoadDisabledList()
    {
        try
        {
            var ids = PluginStartupPolicy.ReadSettings<List<string>>(DisabledListPath(), PluginJson.Options);
            if (ids is null) return;
            _disabledListExisted = true;
            if (ids.Any(string.IsNullOrWhiteSpace)) throw new System.Text.Json.JsonException();
            foreach (string id in ids)
                _disabled.Add(id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException)
        {
            _disabledListExisted = _pluginSettingsReadFailed = true;
            LauncherLog.Write("plugins", $"禁用列表读取失败：{error.Message}");
        }
    }

    private void SaveDisabledList()
    {
        try
        {
            string path = DisabledListPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            System.Text.Json.JsonSerializer.Serialize(stream, _disabled.ToList(), PluginJson.Options);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"禁用列表写入失败：{error.Message}");
        }
    }

    internal bool IsDisabled(string pluginId) => _disabled.Contains(pluginId);

    // ---- small on/off preferences shared by the plugin page ----------------------

    private readonly Dictionary<string, bool> _prefs = new(StringComparer.OrdinalIgnoreCase);

    private static string PreferencesPath() =>
        Path.Combine(LauncherPaths.DataDir, "plugins-prefs.json");

    private void LoadPreferences()
    {
        try
        {
            var stored = PluginStartupPolicy.ReadSettings<Dictionary<string, bool>>(PreferencesPath(), PluginJson.Options);
            if (stored is null) return;
            foreach (var pair in stored)
                _prefs[pair.Key] = pair.Value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException)
        {
            _pluginSettingsReadFailed = true;
            LauncherLog.Write("plugins", $"插件偏好读取失败：{error.Message}");
        }
    }


    private void SavePreferences()
    {
        try
        {
            string path = PreferencesPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            System.Text.Json.JsonSerializer.Serialize(stream, _prefs, PluginJson.Options);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"插件偏好写入失败：{error.Message}");
        }
    }

    private void EnsureCapabilityPolicyMigrated()
    {
        if (_capabilityPolicy.Migrated) return;
        bool saved = _capabilityPolicy.Migrate();
        LauncherLog.Write("plugins", saved
            ? "能力授权策略已建立：不自动授予已有插件能力"
            : $"能力授权初始化写入失败（{_capabilityPolicy.LastWriteResult.Protection}）");
    }
    private readonly PluginStartupPolicy.Compatibility _legacy = new(LauncherPaths.DataDir);

    internal bool LegacyRequested(LoadedPlugin plugin) => _legacy.Requested(plugin.Identity);

    internal bool RequestLegacy(LoadedPlugin plugin, bool allow) =>
        !Closed && _plugins.Contains(plugin) && !plugin.NativeWidget && (!allow || _entryPolicy.AllowsEntry(plugin.Manifest)) &&
        _legacy.Set(plugin.Identity, allow);

    internal bool GetPreference(string key, bool fallback) =>
        _prefs.TryGetValue(key, out bool value) ? value : fallback;

    internal void SetPreference(string key, bool value)
    {
        if (Closed) return;
        _prefs[key] = value;
        SavePreferences();
    }

    /// <summary>Preference key for "do not warn again before removing a plugin".</summary>
    internal const string SkipRemoveWarningKey = "skipRemoveWarning";

    /// <summary>
    /// Preference key recording that the player explicitly turned a plugin on or off.
    /// A <c>defaultEnabled: false</c> plugin stays off until this says otherwise.
    /// </summary>
    private static string EnabledPreferenceKey(string pluginId) => $"plugin:{pluginId}:enabled";

    // Keep a single preference for the built-in widget, including explicit
    // choices from older welcome screens and the former plugin toggle.
    internal LoadedPlugin? DanmakuWidget => _plugins.FirstOrDefault(p => p.IsDanmakuWidget);

    internal bool SetDanmakuWidgetEnabled(bool enabled) =>
        DanmakuWidget is { } widget && SetEnabled(widget.Manifest.Id, enabled);

    internal void DanmakuMountFailed(LoadedPlugin widget)
    {
        if (Closed || !widget.Enabled || !ReferenceEquals(DanmakuWidget, widget)) return;
        // A failed visual is retryable. Only an explicit user action may persist an opt-out.
        widget.Enabled = false;
        _capabilitySessions.Deactivate(widget);
        PluginCallbacks.Run(widget.ReleaseReferences, ReportCallbackFailure);
        RefreshWidget(widget.Manifest.Id);
    }

    /// <summary>Preference key for the built-in home canvas being switched on.</summary>
    internal const string CanvasEnabledKey = "canvasEnabled";

    /// <summary>Preference key: let plugins append arguments, environment and files to a launch.</summary>
    internal const string AllowModsKey = "allowMods";

    /// <summary>Preference key: let plugins replace palette brushes.</summary>
    internal const string AllowThemeOverridesKey = "allowThemeOverrides";

    /// <summary>Preference key: let plugins read and write their own data folder.</summary>
    internal const string AllowStorageKey = "allowStorage";

    internal bool AllowMods => GetPreference(AllowModsKey, true);

    internal bool AllowThemeOverrides => GetPreference(AllowThemeOverridesKey, true);

    internal bool AllowStorage => GetPreference(AllowStorageKey, true);

    internal void SetAllowMods(bool value)
    {
        if (Closed) return;
        if (!value)
            foreach (var plugin in _plugins) plugin.RevokeMods();
        SetPreference(AllowModsKey, value);
    }

    internal void SetAllowThemeOverrides(bool value)
    {
        if (Closed) return;
        SetPreference(AllowThemeOverridesKey, value);
        if (!value)
        {
            foreach (var plugin in _plugins) plugin.Theme?.RevokeWrites();
            ClearAllBrushOverrides();
        }
    }

    internal void SetAllowStorage(bool value) => SetPreference(AllowStorageKey, value);

    /// <summary>
    /// Turn a plugin on or off. A disabled plugin contributes no widgets; the choice is
    /// remembered so it stays off on the next start. Turning one back on reloads it in
    /// place, so no restart is needed.
    /// </summary>
    internal bool SetEnabled(string pluginId, bool enabled)
    {
        if (Closed) return false;
        var plugin = _plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null)
            return false;

        if (enabled)
        {
            if (!_entryPolicy.AllowsEntry(plugin.Manifest)) return false;
            SetPreference(EnabledPreferenceKey(pluginId), true);
            if (_disabled.Remove(pluginId))
                SaveDisabledList();
            if (plugin.Enabled) return true;
            return Restart(plugin);
        }

        _disabled.Add(pluginId);
        SetPreference(EnabledPreferenceKey(pluginId), false);
        SaveDisabledList();
        plugin.UserDisabled = true;
        plugin.Enabled = false;
        _capabilitySessions.Deactivate(plugin);
        // Unload the assembly as well, so "disabled" also means "not resident".
        plugin.ReleaseReferences();
        return true;
    }

    /// <summary>Copy a plugin folder (or a folder containing one) into user <c>plugins/</c>.</summary>
    internal (bool Ok, string Message) Install(string sourceDirectory)
    {
        if (Closed) return (false, "Plugin host closed");
        try
        {
            if (!Directory.Exists(sourceDirectory))
                return (false, "目录不存在");

            // Accept either the plugin folder itself or a parent that contains it.
            string root = File.Exists(Path.Combine(sourceDirectory, PluginContract.ManifestFileName))
                ? sourceDirectory
                : FindManifestParent(sourceDirectory);
            if (root.Length == 0)
                return (false, $"没有找到 {PluginContract.ManifestFileName}");

            try
            {
                using var stream = File.OpenRead(Path.Combine(root, PluginContract.ManifestFileName));
                var incoming = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options);
                if (incoming is not null && incoming.Id.Length > 0
                    && (DanmakuWidgetPackage.ReservedId(incoming.Id) ||
                        _plugins.Any(p => p.IsBuiltIn && string.Equals(p.Manifest.Id, incoming.Id, StringComparison.OrdinalIgnoreCase))))
                {
                    return (false, $"与内置插件 {incoming.Id} 冲突，无法覆盖内置插件");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                // Let LoadOne report invalid manifest after copy if unreadable, unless another copy failed.
            }

            string userRoot = UserPluginRoot();
            string name = Path.GetFileName(root);
            if (name.StartsWith('.') || DanmakuWidgetPackage.ReservedId(name))
                return (false, $"与内置组件 {name} 冲突，无法覆盖内置组件");
            string target = Path.Combine(userRoot, name);
            if (LauncherPaths.HasReparsePoint(userRoot, target) ||
                (Directory.Exists(target) && !LauncherWorkshopStore.IsPluginDataOnly(target)))
                return (false, $"已存在同名插件目录：{name}");

            Directory.CreateDirectory(userRoot);
            string stage = Path.Combine(userRoot, $".removed-{Guid.NewGuid():N}");
            try
            {
                CopyTree(root, stage);
                LauncherWorkshopStore.PreservePluginData(target, stage);
                LauncherPaths.ReplaceDirectory(stage, target);
            }
            finally { LauncherPaths.DeleteTree(stage); }
            ScanForNew();
            return (true, $"已安装：{Path.GetFileName(target)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return (false, error.Message);
        }
    }

    private static string FindManifestParent(string directory)
    {
        try
        {
            foreach (string child in Directory.GetDirectories(directory))
            {
                if (File.Exists(Path.Combine(child, PluginContract.ManifestFileName)))
                    return child;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
        return string.Empty;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (string child in Directory.GetDirectories(source))
            CopyTree(child, Path.Combine(destination, Path.GetFileName(child)));
    }

    /// <summary>
    /// Keep the live plugin and its preferences until a locked removal actually succeeds.
    /// </summary>
    internal (bool Ok, string Message) Remove(string pluginId, string language = "zh-CN")
    {
        if (Closed) return (false, "Plugin host closed");
        var plugin = _plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null)
            return (false, "没有找到插件");
        if (plugin.IsBuiltIn)
            return (false, "内置插件随启动器分发，请使用开关停用");

        try
        {
            bool wasEnabled = PreparePluginReplace(pluginId);
            var result = LauncherWorkshopStore.RemovePlugin(UserPluginRoot(), pluginId,
                Path.GetFileName(plugin.Folder), LauncherWorkshopRegistry.Default(), language);
            if (!result.Ok || result.PendingRestart)
            {
                CompletePluginReplace(pluginId, wasEnabled);
                return (result.Ok, result.Message);
            }

            _replacing.Remove(pluginId);
            _settings.Remove(pluginId);
            RefreshWidget(pluginId);
            return (true, result.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (false, error.Message);
        }
    }

    private static readonly HashSet<string> RetiredPluginIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.launcher.canvas",
        "com.launcher.portwatch",
    };

    /// <summary>Delete folders left behind by an earlier <see cref="Remove"/> and retired built-in plugins.</summary>
    internal void CleanupRemoved()
    {
        CleanupRetiredPlugins();
        foreach (var (root, _) in PluginScanRoots())
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;
                foreach (string dir in Directory.GetDirectories(root, ".removed-*"))
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        LauncherLog.Write("plugins", $"已清理残留插件目录：{Path.GetFileName(dir)}");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // Still locked; try again next time.
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal static string PluginRootForManagement() => UserPluginRoot();

    internal static string BuiltInPluginRoot() =>
        Path.Combine(AppContext.BaseDirectory, PluginContract.PluginDirectoryName);

    internal static string UserPluginRoot() =>
        Path.Combine(LauncherPaths.DataDir, PluginContract.PluginDirectoryName);

    internal static string PluginRoot() => BuiltInPluginRoot();

    internal static IReadOnlyList<(string Root, bool IsBuiltIn)> PluginScanRoots()
    {
        string builtIn = BuiltInPluginRoot();
        string user = UserPluginRoot();
        string normBuiltIn = Path.GetFullPath(builtIn).TrimEnd('\\', '/');
        string normUser = Path.GetFullPath(user).TrimEnd('\\', '/');
        if (string.Equals(normBuiltIn, normUser, StringComparison.OrdinalIgnoreCase))
            return [(builtIn, true)];
        return [(builtIn, true), (user, false)];
    }

    /// <summary>Remove retired built-in plugins (such as legacy com.launcher.canvas) left behind by hot updates.</summary>
    private void CleanupRetiredPlugins()
    {
        foreach (var (root, _) in PluginScanRoots())
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;
                foreach (string dir in Directory.GetDirectories(root))
                {
                    string folderName = Path.GetFileName(dir);
                    if (DanmakuWidgetPackage.ReservedId(folderName)) continue;
                    if (folderName.StartsWith(".removed-", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!IsRetiredPluginFolder(dir, folderName))
                        continue;
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        LauncherLog.Write("plugins", $"已自动清理退役插件目录：{folderName}");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        try
                        {
                            string retiredPath = Path.Combine(root, $".removed-retired-{Guid.NewGuid():N}");
                            Directory.Move(dir, retiredPath);
                            LauncherLog.Write("plugins", $"已隔离退役插件目录：{folderName}");
                        }
                        catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
                        {
                            LauncherLog.Write("plugins", $"退役插件目录暂无法删除（将在加载阶段拦截）：{folderName}");
                        }
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }

        bool changed = false;
        foreach (string retiredId in RetiredPluginIds)
        {
            if (_disabled.Remove(retiredId))
                changed = true;
        }
        if (changed)
            SaveDisabledList();
    }

    private static bool IsRetiredPluginFolder(string folder, string folderName)
    {
        if (RetiredPluginIds.Contains(folderName))
            return true;
        string manifestPath = Path.Combine(folder, PluginContract.ManifestFileName);
        if (!File.Exists(manifestPath))
            return false;
        try
        {
            using var stream = File.OpenRead(manifestPath);
            var manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options);
            return manifest is not null && RetiredPluginIds.Contains(manifest.Id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException or InvalidDataException)
        {
            return false;
        }
    }

    internal Action StartBound(Func<LauncherAccount?> current,
        Func<string, CancellationToken, Task<bool>> rejected, Action repaint,
        EventHandler preferences, EventHandler<string> refresh)
    {
        void Stop()
        {
            ThemeOverridesChanged = null;
            AccountPreferencesUpdated -= preferences;
            WidgetRefreshRequested -= refresh;
            PluginCallbacks.Run(Shutdown, ReportCallbackFailure);
        }

        try
        {
            AttachAccount(current, rejected);
            ThemeOverridesChanged = repaint;
            AccountPreferencesUpdated += preferences;
            WidgetRefreshRequested += refresh;
            CleanupRemoved();
            Start();
#if MODULE_FAULT_TESTS
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_FAIL_START") == "home.rollback")
                throw new InvalidOperationException("Injected post-start failure");
#endif
            return Stop;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    /// <summary>Discover, validate and initialize every plugin. Never throws.</summary>
    internal void Start()
    {
        if (Closed) return;
        if (_started)
            return;
        _started = true;
        LoadDanmaku();
        var updated = new List<WorkshopInstalledRecord>();
        LauncherWorkshopStore.ApplyPendingPluginOperations(UserPluginRoot(), LauncherWorkshopRegistry.Default(), updated);
        CleanupRetiredPlugins();
        var discovered = ScanForNew(initiallyDisabled: !_disabledListExisted);
        foreach (var item in updated)
        {
            var plugin = FindPlugin(item.Id);
            // A valid DLL intentionally blocked by the current policy did not fail its update.
            if (!item.Enabled || plugin is { IsBuiltIn: true } or { UserDisabled: true } or { Enabled: true }
                or { EntryBlocked: true }) continue;
            var result = LauncherWorkshopStore.RollbackPlugin(item.Id, preparePluginReplace: PreparePluginReplace,
                completePluginReplace: CompletePluginReplace, restoreEnabled: true);
            LauncherLog.Write("plugins", $"{item.Id}：更新后加载失败，{result.Message}");
        }
        if (!_disabledListExisted && discovered.Count > 0)
            SaveDisabledList();
        // A health probe can start before the updater writes its pending marker.
        if (!UpdateHealth.IsUpdateHealthProbeActive()) CleanupLegacyDanmaku();
    }

    internal void CleanupLegacyDanmaku()
    {
        if (_danmakuCleanupScheduled || DanmakuWidget is not { } widget ||
            (!widget.UserDisabled && (!widget.Enabled || widget.OverlayProvider is null || widget.Identity.Length == 0)))
            return;
        string install = AppContext.BaseDirectory;
        if (Directory.GetParent(Path.TrimEndingDirectorySeparator(install)) is null ||
            File.Exists(Updates.UpdateWatchdog.GetPendingUpdatePath(install))) return;
        string data = LauncherPaths.DataDir;
        _danmakuCleanupScheduled = true;
        _ = Task.Run(() => DanmakuWidgetPackage.Cleanup(install, data,
            message => LauncherLog.Write("widgets", message)));
    }

    /// <summary>
    /// Pick up plugin folders added while the launcher is running.
    ///
    /// This is what makes "drop the folder in and it works" true: the launcher re-scans
    /// whenever its window becomes active, so a plugin copied into <c>plugins/</c> shows
    /// up without restarting. Already loaded ids are skipped.
    /// </summary>
    internal List<LoadedPlugin> ScanForNew(bool initiallyDisabled = false)
    {
        if (Closed) return [];
        EnsureCapabilityPolicyMigrated();
        var added = new List<LoadedPlugin>();
        foreach (var (root, isBuiltIn) in PluginScanRoots())
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                LauncherLog.Write("plugins", $"无法读取插件目录：{error.Message}");
                continue;
            }

            string[] folders;
            try
            {
                folders = Directory.GetDirectories(root);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("plugins", $"枚举插件失败：{error.Message}");
                continue;
            }

            Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            foreach (string folder in folders)
            {
                if (DanmakuWidgetPackage.ReservedId(Path.GetFileName(folder))) continue;
                string name = Path.GetFileName(folder);
                if (name.StartsWith(".removed-", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".previous-", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".pending-", StringComparison.OrdinalIgnoreCase) ||
                    LauncherWorkshopStore.IsPluginBackup(name))
                    continue;
                int before = _plugins.Count;
                if (IsAlreadyLoaded(folder))
                    continue;
                LoadOne(folder, initiallyDisabled, isBuiltIn);
                if (_plugins.Count > before)
                    added.Add(_plugins[^1]);
            }
        }

        if (added.Count > 0)
            LauncherLog.Write("plugins",
                $"新增插件 {added.Count} 个，当前可用 {_plugins.Count(p => p.Enabled)} 个");
        return added;
    }

    private bool IsAlreadyLoaded(string folder)
    {
        string name = Path.GetFileName(folder);
        if (_plugins.Any(plugin => string.Equals(plugin.Folder, folder, StringComparison.OrdinalIgnoreCase)))
            return true;

        // A folder that has no manifest yet is not a plugin; leave it alone silently.
        string manifestPath = Path.Combine(folder, PluginContract.ManifestFileName);
        if (!File.Exists(manifestPath))
            return true;

        try
        {
            using var stream = File.OpenRead(manifestPath);
            var manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options);
            if (manifest is not null && manifest.Id.Length > 0 &&
                _plugins.Any(plugin => string.Equals(plugin.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException or InvalidDataException)
        {
            // Fall through: LoadOne reports the parse error with the folder name.
        }

        _ = name;
        return false;
    }

    private void LoadDanmaku()
    {
        if (Closed || DanmakuWidget != null) return;
        const string id = PluginStartupPolicy.DanmakuId;
        LoadedPlugin? widget = null;
        try
        {
            // Read settings metadata from our assembly only. An old installation may
            // still have both a DLL and a manifest on disk with the same id.
            var assembly = typeof(LauncherPluginHost).Assembly;
            using var resource = assembly.GetManifestResourceStream("LauncherVI.Danmaku.Settings.json")
                ?? throw new InvalidDataException("缺少内置弹幕设置资源");
            var manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(resource, PluginJson.Options);
            if (manifest is not { Id: id, Overlay: true, Settings: not null } ||
                !PluginStartupPolicy.IsDeclarative(manifest))
                throw new InvalidDataException("内置弹幕设置资源无效");

            widget = new LoadedPlugin(manifest, DanmakuWidgetPackage.Folder(AppContext.BaseDirectory),
                NotificationCatalog, isBuiltIn: true)
            {
                IsDanmakuWidget = true,
                Identity = $"builtin:{id}:{assembly.ManifestModule.ModuleVersionId:N}",
                LoadOrder = Interlocked.Increment(ref _loadOrder)
            };
            _plugins.Add(widget);
            bool? choice = _prefs.TryGetValue(EnabledPreferenceKey(id), out bool enabled) ? enabled : null;
            if (PluginStartupPolicy.ShouldDisable(manifest, id, true, false, _disabled.Contains(id),
                    choice, _pluginSettingsReadFailed))
            {
                widget.UserDisabled = true;
                _disabled.Add(id);
                return;
            }
            if (_disabled.Remove(id)) SaveDisabledList();

            widget.DanmakuHttp = new DanmakuHttpAccess();
            var services = new PluginHostFacade(manifest, _services, _settings, this, widget.Identity, widget);
            _capabilitySessions.Activate(widget, widget.Identity);
            widget.Theme = services.ThemeService;
            services.RefreshRequested += (_, _) =>
            {
                // StartBound dispatches this notification to the window's UI queue.
                if (!Closed && _capabilitySessions.IsActive(widget, widget.Identity)) RefreshWidget(id);
            };
            var component = new LauncherV.Danmaku.DanmakuComponent();
            widget.OverlayProvider = component;
            component.Initialize(services);
            widget.Enabled = true;
        }
        catch (Exception error)
        {
            if (widget != null)
            {
                _capabilitySessions.Deactivate(widget);
                widget.Error = error.Message;
                PluginCallbacks.Run(widget.ReleaseReferences, ReportCallbackFailure);
            }
            LauncherLog.Write("widgets", $"内置弹幕初始化失败：{error.Message}");
        }
    }

    private void LoadOne(string folder, bool initiallyDisabled = false, bool isBuiltIn = false)
    {
        if (Closed) return;
        string name = Path.GetFileName(folder);
        string manifestPath = Path.Combine(folder, PluginContract.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            LauncherLog.Write("plugins", $"{name}：缺少 {PluginContract.ManifestFileName}，已跳过");
            return;
        }

        PluginManifest manifest;
        try
        {
            using var stream = File.OpenRead(manifestPath);
            manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options)
                       ?? throw new InvalidDataException("清单为空");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException or InvalidDataException)
        {
            LauncherLog.Write("plugins", $"{name}：清单解析失败 —— {error.Message}");
            return;
        }

        if (DanmakuWidgetPackage.ReservedId(manifest.Id))
        {
            LauncherLog.Write("plugins", $"{name}：弹幕组件标识仅供启动器内部使用");
            return;
        }
        // 清单校验规则放在契约里（PluginManifest.IsLoadable），测试与宿主共用同一份判定。
        if (!manifest.IsLoadable(out string reason))
        {
            LauncherLog.Write("plugins", $"{name}：{reason}，已跳过");
            return;
        }
        // 0 = 未声明：老清单照常加载，但没有版本信息就没法在将来做归因。
        if (manifest.ContractVersion == 0)
        {
            LauncherLog.Write("plugins",
                $"{name}：清单未声明 contractVersion，按「未声明」处理；建议写清编译时的契约版本");
        }
        if (RetiredPluginIds.Contains(manifest.Id))
        {
            LauncherLog.Write("plugins", $"{name}：已退役插件 {manifest.Id}，已拦截不加载");
            return;
        }
        if (_replacing.Contains(manifest.Id))
            return; // An activation-triggered rescan must not reload the outgoing files.
        if (_plugins.Any(p => string.Equals(p.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
        {
            LauncherLog.Write("plugins", $"{name}：插件 id {manifest.Id} 重复，已跳过");
            return;
        }

        var loaded = new LoadedPlugin(manifest, folder, NotificationCatalog, isBuiltIn) { LoadOrder = Interlocked.Increment(ref _loadOrder) };

        bool? explicitChoice = _prefs.TryGetValue(EnabledPreferenceKey(manifest.Id), out bool enabled)
            ? enabled : null;
        if (PluginStartupPolicy.ShouldDisable(manifest, name, isBuiltIn, initiallyDisabled,
                _disabled.Contains(manifest.Id), explicitChoice, _pluginSettingsReadFailed))
        {
            _disabled.Add(manifest.Id);
            loaded.UserDisabled = true;
            loaded.Enabled = false;
            _plugins.Add(loaded);
            return;
        }

        // Apply the same policy on first scan, rescan and hot replacement, before loading any DLL.
        bool EntryBlocked()
        {
            if (_entryPolicy.AllowsEntry(manifest)) return false;
            loaded.EntryBlocked = true;
            loaded.Enabled = false;
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：当前策略不允许加载 DLL 入口");
            return true;
        }
        if (EntryBlocked()) return;

        // 清除旧版自动禁用记录，不把默认开启伪装成玩家手动选择。
        if (_disabled.Remove(manifest.Id))
            SaveDisabledList();

        // A manifest-only plugin declares its widgets as data. It has no code to load,
        // which is what makes "drop the folder in and it works" true.
        if (PluginStartupPolicy.IsDeclarative(manifest))
        {
            loaded.Identity = PluginIdentity(manifest, folder);
            if (loaded.Identity.Length > 0)
                PruneDormantCapabilities(loaded);
            else
                LauncherLog.Write("plugins", $"{name}：清单身份不可验证，受控能力保持拒绝");
            loaded.DeclarativeWidgets.AddRange(manifest.Widgets);
            loaded.Enabled = true;
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：已加载声明式插件（{manifest.Widgets.Count} 个组件）");
            return;
        }

        // 清单里的 entryAssembly 是插件自己写的，不能让它把加载路径指到插件目录外面：
        // "..\..\..\Windows\System32\x.dll" 这种一样是合法相对路径。
        if (!LauncherPaths.TryResolveInside(folder, manifest.EntryAssembly, out string assemblyPath))
        {
            loaded.Error = $"入口程序集越出插件目录：{manifest.EntryAssembly}";
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：{loaded.Error}");
            return;
        }
        bool hotReplace = !isBuiltIn && manifest.ContractVersion >= 10;
        bool IsPluginFile(string path) => LauncherPaths.TryResolveFileInside(folder, path, out _);
        if (!File.Exists(assemblyPath) || (hotReplace && !IsPluginFile(assemblyPath)))
        {
            loaded.Error = $"入口程序集不存在：{manifest.EntryAssembly}";
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：{loaded.Error}");
            return;
        }

        loaded.Identity = PluginIdentity(manifest, folder);
        if (loaded.Identity.Length > 0)
            PruneDormantCapabilities(loaded);
        else
            LauncherLog.Write("plugins", $"{name}：入口程序集身份不可验证，受控能力保持拒绝");

        // Computing the package identity can take time. Recheck the grant at the load boundary.
        if (EntryBlocked()) return;
        try
        {
            loaded.Compatibility = !_pluginSettingsReadFailed && _legacy.Allowed(loaded.Identity);
            loaded.Enabled = true;
            var bridge = new PluginHostFacade(manifest, _services, _settings, this, loaded.Identity, loaded);
            _capabilitySessions.Activate(loaded, loaded.Identity);
            loaded.Theme = bridge.ThemeService;
            loaded.Worker = new PluginWorker(loaded, bridge, _services.Language, worker =>
            {
                if (!loaded.Enabled)
                {
                    _capabilitySessions.Deactivate(loaded);
                    if (_plugins.Contains(loaded)) DropRuntimeBrushes(manifest.Id);
                }
                RefreshWidget(manifest.Id);
            });
            loaded.CommandProviderV10 = loaded.Worker;
            _plugins.Add(loaded);
            _ = StartWorkerAsync(loaded, loaded.Worker);
        }
        catch (Exception error)
        {
            loaded.Enabled = false;
            loaded.Error = error.Message;
            _capabilitySessions.Deactivate(loaded);
            PluginCallbacks.Run(loaded.ReleaseReferences, ReportCallbackFailure);
            PluginCallbacks.Run(() => DropRuntimeBrushes(manifest.Id), ReportCallbackFailure);
            if (!_plugins.Contains(loaded))
                _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：加载失败 —— {error}");
        }
    }

    /// <summary>
    /// Compares what the manifest promises with what the plugin actually offers.
    ///
    /// The settings page reads the manifest while the plugin may be switched off, so the two
    /// lists can drift apart after an edit. Neither side is fatal: the plugin's own list is
    /// the truth for launching, and the difference is only worth a log line.
    /// </summary>
    internal static void CrossCheckMods(PluginManifest manifest, Func<IEnumerable<ModDefinition>> read)
    {
        try
        {
            var offered = read()
                .Where(mod => mod.Id.Length > 0)
                .Select(mod => mod.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var declared = manifest.Mods
                .Where(mod => mod.Id.Length > 0)
                .Select(mod => mod.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string id in offered.Except(declared, StringComparer.OrdinalIgnoreCase))
                LauncherLog.Write("plugins", $"{manifest.Id}：Mod {id} 没有写进清单，设置页看不到");
            foreach (string id in declared.Except(offered, StringComparer.OrdinalIgnoreCase))
                LauncherLog.Write("plugins", $"{manifest.Id}：清单里的 Mod {id} 运行时不提供");
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"{manifest.Id}：Mod 清单校验失败 —— {error.Message}");
        }
    }

    internal IPluginSettings SettingsFor(string pluginId)
    {
        if (_settings.TryGetValue(pluginId, out var existing))
            return existing;
        var created = new PluginSettingsStore(pluginId);
        _settings[pluginId] = created;
        return created;
    }

    /// <summary>
    /// Tell one running plugin that its settings file changed.
    ///
    /// Only plugins that implement <see cref="IPluginSettingsObserver"/> hear about it; the
    /// rest just read the new values next time they are loaded. Nothing here is allowed to
    /// propagate: a plugin that throws while applying a setting must not take the settings
    /// page (or the launcher) with it.
    /// </summary>
    internal void NotifySettingsChanged(string pluginId)
    {
        var plugin = FindPlugin(pluginId);
        plugin?.Worker?.SettingsChanged();
        if (plugin is null || !plugin.Enabled) return;
        var observer = plugin.IsDanmakuWidget ? plugin.OverlayProvider as IPluginSettingsObserver :
            plugin.Instance as IPluginSettingsObserver;
        if (observer is null)
            return;

        try
        {
            observer.OnSettingsChanged();
            LauncherLog.Write("plugins", $"{pluginId}：设置已更新并在运行中生效");
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"{pluginId}：应用新设置失败 —— {error.Message}");
        }
    }

    /// <summary>
    /// Unload and load one plugin again in place. This is the fallback for a plugin that
    /// does not observe settings changes (and for a manifest edited by hand on disk): the
    /// player gets the new behaviour without restarting the launcher.
    /// </summary>
    internal bool Reload(string pluginId)
    {
        if (Closed) return false;
        var plugin = FindPlugin(pluginId);
        if (plugin is null || !plugin.Enabled || !_entryPolicy.AllowsEntry(plugin.Manifest))
            return false;

        return Restart(plugin);
    }

    private bool Restart(LoadedPlugin plugin)
    {
        _capabilitySessions.Deactivate(plugin);
        plugin.ReleaseReferences();
        _plugins.Remove(plugin);
        if (plugin.IsDanmakuWidget) LoadDanmaku();
        else LoadOne(plugin.Folder, isBuiltIn: plugin.IsBuiltIn);
        return FindPlugin(plugin.Manifest.Id)?.Enabled == true;
    }

    /// <summary>
    /// Safe hot-replace phase 1: unloads an existing non-built-in plugin's
    /// <see cref="AssemblyLoadContext"/> and releases DLL file locks without modifying
    /// <see cref="_disabled"/> or clearing saved plugin settings.
    /// Returns <c>true</c> if the plugin was previously loaded and enabled.
    /// </summary>
    internal bool PreparePluginReplace(string pluginId)
    {
        if (Closed) return false;
        if (string.IsNullOrWhiteSpace(pluginId))
            return false;

        var plugin = FindPlugin(pluginId);
        if (plugin is null)
            return false;
        if (plugin.IsBuiltIn)
        {
            LauncherLog.Write("plugins", $"{pluginId}：内置插件不允许热替换");
            return false;
        }

        bool wasEnabled = plugin.Enabled;
        _replacing.Add(pluginId);
        _capabilitySessions.Deactivate(plugin);
        plugin.ReleaseReferences();
        plugin.Enabled = false;
        _plugins.Remove(plugin);

        // Drop in-memory brush overrides for this plugin without erasing persisted settings;
        // CompletePluginReplace will restore them if the replaced plugin re-enables.
        DropRuntimeBrushes(pluginId);

        if (plugin.Manifest.ContractVersion < 10)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        LauncherLog.Write("plugins", $"{pluginId}：已卸载准备热替换（原启用状态={(wasEnabled ? "启用" : "停用")}）");
        return wasEnabled;
    }

    /// <summary>
    /// Safe hot-replace phase 2: re-scans/reloads the plugin folder after files are written,
    /// respects <paramref name="restoreEnabled"/> (enabling when true, preserving disabled state
    /// otherwise), and raises a widget refresh so updated cards appear immediately.
    /// </summary>
    internal void CompletePluginReplace(string pluginId, bool restoreEnabled)
    {
        if (Closed || DanmakuWidgetPackage.ReservedId(pluginId)) return;
        if (string.IsNullOrWhiteSpace(pluginId))
            return;

        _replacing.Remove(pluginId);
        ScanForNew();
        var loaded = FindPlugin(pluginId);
        if (loaded is not null)
        {
            if (restoreEnabled && !loaded.Enabled && loaded.Error.Length == 0)
            {
                SetEnabled(pluginId, true);
            }
            else if (!restoreEnabled && loaded.Enabled && _disabled.Contains(pluginId))
            {
                SetEnabled(pluginId, false);
            }
        }

        RefreshWidget(pluginId);
    }

    private LoadedPlugin? FindPlugin(string pluginId) =>
        _plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Enabled plugins that provide a live UI surface.</summary>
    internal IEnumerable<LoadedPlugin> SurfacePlugins() =>
        _plugins.Where(plugin => plugin.Enabled && plugin.SurfaceProvider is not null);

    /// <summary>
    /// Enabled plugins that draw an overlay above the home screen. Unlike surfaces these
    /// stack — every one of them is mounted.
    /// </summary>
    internal IEnumerable<LoadedPlugin> OverlayPlugins() =>
        _plugins.Where(plugin => plugin.Enabled && plugin.OverlayProvider is not null);

    /// <summary>Every widget contributed by a working plugin, already namespaced.</summary>
    internal IEnumerable<(LoadedPlugin Plugin, WidgetDescriptor Descriptor)> AllWidgets()
    {
        foreach (var plugin in _plugins)
        {
            if (!plugin.Enabled)
                continue;
            foreach (var descriptor in plugin.CodeWidgets)
                yield return (plugin, descriptor);

            // A declarative plugin has no entry type and therefore no instance: its widgets exist
            // only as manifest data. Leaving them out of this list (they used to be counted in the
            // settings page but never rendered) means such a plugin loads "successfully" and then
            // contributes nothing to the canvas.
            foreach (DeclarativeWidget widget in plugin.DeclarativeWidgets)
            {
                yield return (plugin, new WidgetDescriptor
                {
                    Id = widget.Id,
                    Title = widget.Title,
                    Titles = widget.Titles,
                    Glyph = widget.Glyph,
                    PreferredWidth = widget.Width,
                    PreferredHeight = widget.Height,
                    Body = widget.Body,
                });
            }
        }
    }

    // ---- capabilities -----------------------------------------------------------

    internal IPluginLog LogFor(string pluginId) => new PluginLogger(pluginId);

    /// <summary>
    /// The plugin's own folder, or empty when it is no longer loaded.
    ///
    /// Deliberately not falling back to a shared root: a disabled plugin whose background thread
    /// still holds the facade would otherwise write into the plugin root, outside its own sandbox.
    /// The storage service turns the empty string into "refuse everything".
    /// </summary>
    internal string FolderFor(string pluginId) =>
        _plugins.FirstOrDefault(plugin =>
            string.Equals(plugin.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))?.Folder
        ?? string.Empty;

    /// <summary>The global switches; per-plugin choices are evaluated below them.</summary>
    internal CapabilityGrants CurrentGrants => new(AllowThemeOverrides, AllowMods, AllowStorage);

    private LoadedPlugin? ActivePlugin(PluginManifest manifest)
    {
        return _plugins.FirstOrDefault(plugin =>
            ReferenceEquals(plugin.Manifest, manifest) &&
            plugin.Enabled &&
            _capabilitySessions.IsActive(plugin, plugin.Identity));
    }

    internal bool CanUse(PluginManifest manifest, string identity, LoadedPlugin session,
        string capability, out string reason)
    {
        if (!session.Enabled || !ReferenceEquals(session.Manifest, manifest) ||
            !_capabilitySessions.IsActive(session, identity))
        {
            reason = "插件会话未处于可授权状态";
            return false;
        }
        return _capabilityPolicy.Decide(manifest, capability, CurrentGrants, identity, out reason);
    }

    internal bool CanUse(PluginManifest manifest, string capability, out string reason)
    {
        var session = ActivePlugin(manifest);
        if (session is null)
        {
            reason = "插件会话未处于可授权状态";
            return false;
        }
        return CanUse(manifest, session.Identity, session, capability, out reason);
    }

    internal bool CanThemeOverride(PluginManifest manifest, out string reason) =>
        CanUse(manifest, PluginCapabilities.ThemeOverride, out reason);

    internal bool CanThemeOverride(PluginManifest manifest, string identity, LoadedPlugin session,
        out string reason) =>
        CanUse(manifest, identity, session, PluginCapabilities.ThemeOverride, out reason);

    internal bool CanLoadMods(PluginManifest manifest, out string reason) =>
        CanUse(manifest, PluginCapabilities.ModsLaunch, out reason);

    internal bool CanLoadMods(PluginManifest manifest, string identity, LoadedPlugin session,
        out string reason) =>
        CanUse(manifest, identity, session, PluginCapabilities.ModsLaunch, out reason);

    internal bool CanUseStorage(PluginManifest manifest, out string reason) =>
        CanUse(manifest, PluginCapabilities.StorageWrite, out reason);

    internal bool CanUseStorage(PluginManifest manifest, string identity, LoadedPlugin session,
        out string reason) =>
        CanUse(manifest, identity, session, PluginCapabilities.StorageWrite, out reason);

    /// <summary>Read-only host status for UI integration; unavailable facts stay explicit.</summary>
    internal PluginCapabilityStatus GetPluginCapabilityStatus(string pluginId, string capability)
    {
        var plugin = FindPlugin(pluginId);
        return new PluginCapabilityStatus(
            Consent: plugin is null
                ? PluginCapabilityConsentState.Unset
                : _capabilityPolicy.GetConsentState(pluginId, capability, plugin.Identity),
            PluginFound: plugin is not null,
            PluginEnabled: plugin?.Enabled ?? false,
            UserDisabled: plugin?.UserDisabled ?? false,
            LoadRejected: plugin is not null && !plugin.Enabled && !plugin.UserDisabled && plugin.Error.Length > 0,
            PolicyMigrated: _capabilityPolicy.Migrated,
            MigratedThisSession: _capabilityPolicy.MigratedThisSession,
            FailClosedOnLoad: _capabilityPolicy.FailClosedOnLoad)
        {
            IdentityUnavailable = plugin is not null && plugin.Enabled && plugin.Identity.Length == 0,
        };
    }

    internal bool CapabilityPolicyFailClosedOnLoad => _capabilityPolicy.FailClosedOnLoad;
    internal bool CapabilityPolicyMigratedThisSession => _capabilityPolicy.MigratedThisSession;
    internal PluginCapabilityWriteResult LastCapabilityWriteResult => _capabilityPolicy.LastWriteResult;

    /// <summary>Returns the actual saved / restart-protection outcome for UI hints.</summary>
    internal PluginCapabilityWriteResult SetPluginCapabilityWithResult(string pluginId,
        string capability, bool granted)
    {
        var plugin = FindPlugin(pluginId);
        if (Closed || plugin is null || !plugin.Enabled || plugin.Identity.Length == 0 ||
            !plugin.Manifest.HasCapability(capability) ||
            !PluginCapabilityPolicyState.IsGated(capability))
            return new PluginCapabilityWriteResult(false, true, PluginCapabilityWriteProtection.Rejected);
        if (!granted && PluginCapabilityPolicyState.Canonical(capability) == PluginCapabilities.ModsLaunch)
            plugin.RevokeMods();
        PluginCapabilityWriteResult result = _capabilityPolicy.SetGrantWithResult(
            plugin.Manifest.Id, capability, granted, plugin.Identity);
        if (!granted && PluginCapabilityPolicyState.Canonical(capability) == PluginCapabilities.ThemeOverride)
        {
            plugin.Theme?.RevokeWrites();
            ClearBrushOverrides(plugin.Manifest.Id, SettingsFor(plugin.Manifest.Id));
        }
        return result;
    }

    /// <summary>Drop grants for capabilities a plugin no longer declares.</summary>
    private void PruneDormantCapabilities(LoadedPlugin plugin)
    {
        PluginCapabilityWriteResult result = _capabilityPolicy.PruneUndeclaredCapabilities(
            plugin.Manifest.Id, plugin.Identity, plugin.Manifest.Capabilities);
        if (!result.Saved)
            LauncherLog.Write("plugins",
                $"{plugin.Manifest.Id}：已收缩的能力授权未能持久化（{result.Protection}）");
    }

    /// <summary>
    /// Identity is the manifest identity fields plus a streaming hash of the entry
    /// assembly (or of the declarative manifest without its capability list). A
    /// missing/unreadable/unsafe file yields an empty identity; such a plugin is
    /// loaded but can never satisfy a controlled-capability session check.
    /// </summary>
    private static string PluginIdentity(PluginManifest manifest, string folder)
    {
        var material = new System.Text.StringBuilder();
        material.Append("plugin-v2\0").Append(manifest.Id).Append('\0')
            .Append(manifest.Name).Append('\0').Append(manifest.Author).Append('\0')
            .Append(manifest.EntryAssembly).Append('\0').Append(manifest.EntryType);
        try
        {
            if (!string.IsNullOrWhiteSpace(manifest.EntryAssembly))
            {
                if (!LauncherPaths.TryResolveFileInside(Path.GetFullPath(folder),
                        manifest.EntryAssembly, out string entry))
                    return string.Empty;
                using var stream = new FileStream(entry, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 131072, FileOptions.SequentialScan);
                using var hash = System.Security.Cryptography.SHA256.Create();
                material.Append('\0').Append(Convert.ToHexString(hash.ComputeHash(stream)));
            }
            else
            {
                // Declarative plugins have no code; their manifest is the payload. Exclude
                // the capability list so removing/re-adding a permission keeps the same
                // identity and the dormant grant can be pruned instead of reviving.
                if (!LauncherPaths.TryResolveFileInside(Path.GetFullPath(folder),
                        PluginContract.ManifestFileName, out string manifestPath))
                    return string.Empty;
                using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 65536, FileOptions.SequentialScan);
                System.Text.Json.Nodes.JsonNode? node = System.Text.Json.Nodes.JsonNode.Parse(
                    stream, documentOptions: new System.Text.Json.JsonDocumentOptions
                    {
                        CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });
                if (node is not System.Text.Json.Nodes.JsonObject obj)
                    return string.Empty;
                foreach (string key in obj.Select(pair => pair.Key)
                             .Where(key => string.Equals(key, "capabilities", StringComparison.OrdinalIgnoreCase))
                             .ToList())
                    obj.Remove(key);
                material.Append('\0').Append(Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(obj.ToJsonString()))));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException
                                          or System.Security.SecurityException)
        {
            return string.Empty;
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(material.ToString())));
    }
    // ---- theme overrides --------------------------------------------------------

    private static string OverrideSettingKey(string brushKey) => "theme.brush." + brushKey;

    internal static string FormatColor(Windows.UI.Color color) =>
        $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static bool TryParseColor(string text, out Windows.UI.Color color)
    {
        color = default;
        string value = text.Trim().TrimStart('#');
        if (value.Length == 6)
            value = "FF" + value;
        if (value.Length != 8 ||
            !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint packed))
            return false;
        color = Windows.UI.Color.FromArgb(
            (byte)(packed >> 24), (byte)(packed >> 16), (byte)(packed >> 8), (byte)packed);
        return true;
    }

    internal IReadOnlyDictionary<string, Windows.UI.Color> OverridesOf(string pluginId)
    {
        var result = new Dictionary<string, Windows.UI.Color>(StringComparer.OrdinalIgnoreCase);
        lock (_overridesGate)
        {
            foreach (var (key, entry) in _brushOverrides)
            {
                if (string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                    result[key] = entry.Color;
            }
        }
        return result;
    }

    /// <summary>Every override, for the window to paint and for a theme plugin to read back.</summary>
    internal IReadOnlyDictionary<string, Windows.UI.Color> AllBrushOverrides()
    {
        var result = new Dictionary<string, Windows.UI.Color>(StringComparer.OrdinalIgnoreCase);
        lock (_overridesGate)
        {
            foreach (var (key, entry) in _brushOverrides)
                result[key] = entry.Color;
        }
        return result;
    }

    /// <summary>What the window should paint <paramref name="brushKey"/> with, if a plugin claimed it.</summary>
    internal Windows.UI.Color? BrushOverrideFor(string brushKey)
    {
        lock (_overridesGate)
            return _brushOverrides.TryGetValue(brushKey, out var entry) ? entry.Color : null;
    }

    internal bool SetBrushOverride(string pluginId, string brushKey, Windows.UI.Color color, IPluginSettings settings, Action? persist = null)
    {
        lock (_overridesGate)
        {
            if (_brushOverrides.TryGetValue(brushKey, out var existing) &&
                !string.Equals(existing.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
            {
                LauncherLog.Write("plugins", $"{pluginId}：{brushKey} 已被 {existing.PluginId} 占用，先到先得");
                return false;
            }

            // Writing the same colour again is common (a theme plugin re-applying its palette on
            // every tick). Skipping it keeps that from becoming a repaint request each time.
            if (existing.Color == color &&
                string.Equals(existing.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
            {
                _brushOverrides[brushKey] = (pluginId, color, 0);
                return true;
            }

            _brushOverrides[brushKey] = (pluginId, color, 0);
        }

        // Persisting and repainting stay outside the lock: both can be slow and neither may run
        // while another plugin is reading the table.
        settings.Set(OverrideSettingKey(brushKey), FormatColor(color));
        (persist ?? settings.Save)();
        RequestRepaint();
        return true;
    }

    internal bool ClearBrushOverride(string pluginId, string brushKey, IPluginSettings settings, Action? persist = null)
    {
        lock (_overridesGate)
        {
            if (!_brushOverrides.TryGetValue(brushKey, out var existing) ||
                !string.Equals(existing.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                return false;

            _brushOverrides.Remove(brushKey);
            _clearedThrough[brushKey] = Volatile.Read(ref _loadOrder);
        }

        settings.Set(OverrideSettingKey(brushKey), string.Empty);
        (persist ?? settings.Save)();
        RequestRepaint();
        return true;
    }

    private void ClearAllBrushOverrides()
    {
        string[] pluginIds;
        lock (_overridesGate)
        {
            pluginIds = _brushOverrides.Values
                .Select(entry => entry.PluginId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        foreach (string pluginId in pluginIds)
            ClearBrushOverrides(pluginId, SettingsFor(pluginId));
    }

    private void DropRuntimeBrushes(string pluginId)
    {
        lock (_overridesGate)
        {
            string[] owned = _brushOverrides
                .Where(pair => string.Equals(pair.Value.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key)
                .ToArray();
            foreach (string key in owned)
                _brushOverrides.Remove(key);
            if (owned.Length == 0) return;
        }
        RequestRepaint();
    }

    internal void ClearBrushOverrides(string pluginId, IPluginSettings settings, Action? persist = null)
    {
        string[] mine;
        lock (_overridesGate)
        {
            mine = _brushOverrides
                .Where(pair => string.Equals(pair.Value.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key)
                .ToArray();
            foreach (string key in mine)
            {
                _brushOverrides.Remove(key);
                _clearedThrough[key] = Volatile.Read(ref _loadOrder);
            }
        }

        if (mine.Length == 0)
            return;

        foreach (string key in mine)
            settings.Set(OverrideSettingKey(key), string.Empty);
        (persist ?? settings.Save)();
        RequestRepaint();
    }

    /// <summary>
    /// Repaints the shell for a brush change, but never while a theme notification is in
    /// flight: a handler that restyles a brush would otherwise re-enter the same repaint.
    /// </summary>
    private void RequestRepaint()
    {
        if (_inThemeNotification)
        {
            _pendingRepaint = true;
            return;
        }
        PluginCallbacks.Publish(ThemeOverridesChanged, handler => handler(), ReportCallbackFailure);
    }

    private async Task StartWorkerAsync(LoadedPlugin plugin, PluginWorker worker)
    {
        var manifest = plugin.Manifest;
        bool Current() => !worker.Lifetime.IsCancellationRequested && plugin.Enabled && plugin.Worker == worker;
        try
        {
            if (CanThemeOverride(manifest, plugin.Identity, plugin, out _) &&
                SettingsFor(manifest.Id) is PluginSettingsStore store)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(worker.Lifetime);
                wait.CancelAfter(TimeSpan.FromSeconds(3));
                if (await store.LoadAsync(wait.Token).WaitAsync(wait.Token) && Current())
                {
                    RestoreBrushOverrides(manifest, store, plugin);
                    RequestRepaint();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { LauncherLog.Write("plugins", $"{manifest.Id} theme restore: {error.Message}"); }
        if (Current()) worker.Start(_workerBoots);
    }

    /// <summary>Reads the overrides a theme plugin stored last time, without waking the plugin.</summary>
    internal void RestoreBrushOverrides(PluginManifest manifest, IPluginSettings settings,
        LoadedPlugin session)
    {
        if (!CanThemeOverride(manifest, session.Identity, session, out _))
            return;
        if (settings is not PluginSettingsStore store)
            return;

        foreach (var (key, value) in store.Snapshot())
        {
            if (!key.StartsWith("theme.brush.", StringComparison.OrdinalIgnoreCase))
                continue;
            string brushKey = key["theme.brush.".Length..];
            if (!PluginPaletteKeys.IsOverridable(brushKey) || !TryParseColor(value, out var color))
                continue;

            // 全透明的可读性画刷在写入时就被拒，恢复路径也必须拒绝：设置文件是插件自己写的，
            // 绕过 OverrideBrush 直接改文件不能成为后门。
            if (color.A == 0 && PluginPaletteKeys.MustStayVisible(brushKey))
                continue;

            lock (_overridesGate)
            {
                if (_clearedThrough.TryGetValue(brushKey, out long cleared) && session.LoadOrder <= cleared)
                    continue;
                if (_brushOverrides.TryGetValue(brushKey, out var existing) && existing.Order <= session.LoadOrder)
                    continue;
                _brushOverrides[brushKey] = (manifest.Id, color, session.LoadOrder);
            }
        }
    }

    internal void RaiseThemeChanged()
    {
        if (_inThemeNotification)
            return;
        _inThemeNotification = true;
        try
        {
            foreach (var plugin in _plugins.Where(candidate => candidate.Enabled && candidate.Theme is not null))
                plugin.Theme!.RaiseChanged();
        }
        finally
        {
            _inThemeNotification = false;
        }

        // A handler that restyled a brush asked for a repaint that could not run inside the
        // notification. Run it now, once, so the change is not silently lost.
        if (!_pendingRepaint)
            return;
        _pendingRepaint = false;
        PluginCallbacks.Publish(ThemeOverridesChanged, handler => handler(), ReportCallbackFailure);
    }

    // ---- mods -------------------------------------------------------------------

    internal IReadOnlyList<ModDefinition> ModsFor(string pluginId)
    {
        var result = new List<ModDefinition>();
        foreach (var plugin in _plugins)
        {
            if (!string.Equals(plugin.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                continue;
            result.AddRange(plugin.Manifest.Mods);
            if (plugin.WorkerMods is { } mods) result.AddRange(mods);
            if (plugin.ModProvider is { } provider)
            {
                try
                {
                    result.AddRange(provider.GetMods());
                }
                catch (Exception error)
                {
                    LauncherLog.Write("plugins", $"{pluginId}：GetMods 失败 —— {error.Message}");
                }
            }
        }
        return result;
    }

    /// <summary>Everything the settings page needs to show a plugin's mods without loading it.</summary>
    internal IReadOnlyList<ModDefinition> AllDeclaredMods()
    {
        var result = new List<ModDefinition>();
        foreach (var plugin in _plugins)
        {
            result.AddRange(plugin.Manifest.Mods);
            if (plugin.WorkerMods is { } mods) result.AddRange(mods);
            if (plugin.ModProvider is { } provider)
            {
                try
                {
                    result.AddRange(provider.GetMods());
                }
                catch (Exception error)
                {
                    LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：GetMods 失败 —— {error.Message}");
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Lets every enabled mod plugin contribute to the launch that is about to happen.
    ///
    /// Returns the lines the caller should write into the launch job log. File actions are
    /// confined to the game directory; anything that resolves outside it is dropped and
    /// logged, so a plugin cannot use a mod as a way to write anywhere.
    /// </summary>
    internal async Task<List<string>> ApplyModsAsync(LauncherVI.Engine.LaunchPlan plan, string repositoryId,
        string repositoryName, string repositoryVersion, CancellationToken token)
    {
        var notes = new List<string>();
        token.ThrowIfCancellationRequested();
        // This is also the preparation barrier for observers that contribute no Mods.
        // Pin the original sessions and grants before yielding to a reload or revocation.
        var launchPlugins = _plugins.Where(p => p.Enabled)
            .Select(p => (Plugin: p, Version: p.ModVersion, Ready: p.Worker?.InitialSnapshot)).ToArray();
        var starting = launchPlugins.Where(p => p.Ready is { IsCompleted: false }).ToArray();
        if (starting.Length != 0)
        {
            try
            {
                await Task.WhenAll(starting.Select(p => p.Ready!)).WaitAsync(TimeSpan.FromSeconds(3), token);
            }
            catch (TimeoutException)
            {
                foreach (var waiting in starting.Where(p => !p.Ready!.IsCompleted))
                    notes.Add($"{waiting.Plugin.Manifest.Id}：插件尚未就绪，游戏将继续启动。");
            }
        }
        token.ThrowIfCancellationRequested();
        if (Closed || !AllowMods)
            return notes;

        var contributions = new List<LauncherModMerge.Contribution>();
        var plugins = new Dictionary<string, (LoadedPlugin Plugin, int Version)>(StringComparer.OrdinalIgnoreCase);

        async Task<(ModContribution? Payload, string? Error)> CollectAsync(LoadedPlugin plugin)
        {
            try
            {
                var context = new ModLaunchContext
                {
                    RepositoryId = repositoryId, RepositoryName = repositoryName, RepositoryVersion = repositoryVersion,
                    GameExecutable = plan.Exe, GameDirectory = plan.Workdir, Arguments = plan.Args.ToArray(),
                    Environment = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal)
                };
                if (plugin.Worker is { } worker)
                    return (await worker.ContributeAsync(context, token), null);
                if (token.IsCancellationRequested || !plugin.Enabled || plugin.ModProvider is not { } provider ||
                    !CanLoadMods(plugin.Manifest, plugin.Identity, plugin, out _)) return default;
                context.Settings = SettingsFor(plugin.Manifest.Id);
                context.Log = LogFor(plugin.Manifest.Id);
                var contribution = provider.Contribute(context);
                return (contribution == null ? null : LauncherModMerge.Snapshot(contribution), null);
            }
            catch (Exception error) { return (null, error.Message); }
        }

        var candidates = launchPlugins.Where(item => item.Plugin.ModVersion == item.Version &&
                (item.Ready == null || item.Ready.IsCompletedSuccessfully && item.Ready.Result))
            .Select(item => item.Plugin).Where(p => p.Enabled && (p.ModProvider != null || p.WorkerMods != null)
            && CanLoadMods(p.Manifest, p.Identity, p, out _)).ToArray();
        var versions = candidates.Select(p => p.ModVersion).ToArray();
        // Queue isolated work before any synchronous legacy callback. Store tasks by their
        // original index because merge precedence must not depend on the execution mode.
        var pending = new Task<(ModContribution? Payload, string? Error)>[candidates.Length];
        for (int i = 0; i < candidates.Length; i++)
            if (candidates[i].Worker != null) pending[i] = CollectAsync(candidates[i]);
        for (int i = 0; i < candidates.Length; i++)
            pending[i] ??= CollectAsync(candidates[i]);
        var results = await Task.WhenAll(pending);
        token.ThrowIfCancellationRequested();
        for (int i = 0; i < candidates.Length; i++)
        {
            var plugin = candidates[i];
            if (!plugin.Enabled || plugin.ModVersion != versions[i] ||
                !CanLoadMods(plugin.Manifest, plugin.Identity, plugin, out _)) continue;
            var (contribution, error) = results[i];
            if (error != null)
            {
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：Mod 贡献失败 —— {error}");
                notes.Add($"{plugin.Manifest.Id} 的 Mod 未能加载：{error}");
                continue;
            }
            if (contribution is null || contribution.IsEmpty) continue;

            contributions.Add(new LauncherModMerge.Contribution(
                plugin.Manifest.Id, contribution, plugin.Manifest.Mods));
            plugins[plugin.Manifest.Id] = (plugin, versions[i]);
        }

        // 依赖 / 冲突在这里判：不合规的贡献整份拒绝，而不是应用一半。
        bool Current(string id)
        {
            var (plugin, version) = plugins[id];
            return !Closed && plugin.Enabled && version == plugin.ModVersion &&
                plugin.Worker?.Lifetime.IsCancellationRequested != true &&
                CanLoadMods(plugin.Manifest, plugin.Identity, plugin, out _);
        }
        LauncherModMerge.Result merged = await LauncherModMerge.ApplyAsync(plan, contributions, Current,
            (id, action) =>
            {
                var (plugin, version) = plugins[id];
                return ApplyQueuedModFile(plugin, version, plan.Workdir, action);
            },
            (id, error) =>
            {
                LauncherLog.Write("plugins", $"{id}：{error}");
                notes.Add($"{id}：{error}");
            }, token);
        notes.AddRange(merged.Notes);
        foreach (LauncherModMerge.Refusal refusal in merged.Refusals)
            LauncherLog.Write("plugins", $"{refusal.PluginId}：Mod 未加载 —— {refusal.Reason}");

        foreach (LauncherModMerge.Contribution applied in merged.Applied)
        {
            var plugin = plugins[applied.PluginId].Plugin;
            ModContribution contribution = applied.Payload;
            foreach (string note in contribution.Notes)
                notes.Add($"{plugin.Manifest.Id}：{note}");

            notes.Add($"{plugin.Manifest.Id}：Mod 已加载（{contribution.Arguments.Count} 个参数，"
                      + $"{contribution.Environment.Count} 个环境变量，{contribution.Files.Count} 个文件操作）");
            LauncherLog.Write("plugins",
                $"{plugin.Manifest.Id}：本次启动追加 {contribution.Arguments.Count} 个参数、"
                + $"{contribution.Environment.Count} 个环境变量、{contribution.Files.Count} 个文件操作");
        }

        return notes;
    }

    // A reload can retire the session after the dispatcher approved this step but
    // before the worker starts it. Check the original instance, even for the same identity.
    private string ApplyQueuedModFile(LoadedPlugin plugin, int version, string directory, ModFileAction action)
    {
        if (Closed || !plugin.Enabled || plugin.ModVersion != version ||
            plugin.Worker?.Lifetime.IsCancellationRequested == true ||
            !_capabilitySessions.IsActive(plugin, plugin.Identity)) return string.Empty;
        string folder = plugin.Folder;
        return ApplyModFileAction(directory, action, folder, Path.Combine(folder, "data"));
    }

    /// <summary>
    /// Applies one file step inside the game directory. Returns an error, or empty.
    ///
    /// The implementation lives in <see cref="LauncherModFiles"/> so it can be tested without
    /// WinUI; it keeps the same fences (path containment, reparse points, copy source ownership)
    /// and adds the pre-mod backup / restore pair.
    /// </summary>
    internal static string ApplyModFileAction(string gameDirectory, ModFileAction action,
        string? pluginFolder = null, string? pluginDataDir = null) =>
        LauncherModFiles.Apply(gameDirectory, action, pluginFolder, pluginDataDir);

    // ---- launch observers -------------------------------------------------------

    internal void NotifyProcess(GameProcessEvent change) => PublishLaunch(n => n.Notify(change));

    internal void NotifyLaunching(LaunchSessionInfo session) => PublishLegacy(n => n.Launching(session));
    internal void NotifyStarted(LaunchSessionInfo session) => PublishLegacy(n => n.Started(session));
    internal void NotifyExited(GameExitInfo exit) => PublishLegacy(n => n.Exited(exit));

    private void PublishLegacy(Action<PluginLaunchNotifications> notify)
    {
        PublishLaunch(notify);
        if (!Closed) NotifyModBridgeChanged();
    }

    private void PublishLaunch(Action<PluginLaunchNotifications> notify)
    {
        if (Closed) return;
        // Queue workers before a synchronous compatibility callback can block or reload plugins.
        var subscriptions = _plugins
            .Where(p => p.Enabled && p.LaunchNotifications != null)
            .OrderByDescending(p => p.Worker != null)
            .Select(p => (Plugin: p, Observer: p.LaunchNotifications!))
            .ToArray();
        foreach (var (plugin, observer) in subscriptions)
        {
            if (Closed) return;
            if (plugin.Enabled && ReferenceEquals(plugin.LaunchNotifications, observer))
                PluginCallbacks.Run(() => notify(observer), ReportCallbackFailure);
        }
    }

    /// <summary>Runs a plugin callback so a faulty plugin cannot break the caller.</summary>
    internal T? Guard<T>(LoadedPlugin plugin, Func<T> action)
    {
        if (Closed) return default;
        try
        {
            return action();
        }
        catch (Exception error)
        {
            plugin.Failures++;
            if (plugin.Failures <= 3)
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：回调失败 —— {error}");
            if (plugin.Failures == 3)
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：连续失败，后续错误不再记录");
            return default;
        }
    }

    internal void StopWorkers()
    {
        foreach (var plugin in _plugins.ToArray())
            if (plugin.Worker != null) PluginCallbacks.Run(plugin.Stop, ReportCallbackFailure);
    }

    internal void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) != 0) return;
        var plugins = _plugins.ToArray();
        foreach (var plugin in plugins)
        {
            plugin.Enabled = false;
            PluginCallbacks.Run(() => _capabilitySessions.Deactivate(plugin), ReportCallbackFailure);
        }
        PluginCallbacks.Run(StopWorkers, ReportCallbackFailure);
        foreach (var plugin in plugins)
            PluginCallbacks.Run(plugin.ReleaseReferences, ReportCallbackFailure);
    }
}

/// <summary>One discovered plugin and its runtime state.</summary>
internal sealed class LoadedPlugin
{
    internal PluginNotifications Notifications { get; }

    internal LoadedPlugin(PluginManifest manifest, string folder, PluginNotificationCatalog catalog, bool isBuiltIn = false)
    {
        Manifest = manifest;
        Notifications = new(manifest, catalog);
        Folder = folder;
        IsBuiltIn = isBuiltIn;
    }

    internal PluginManifest Manifest { get; }
    internal string Folder { get; }
    internal string Identity { get; set; } = string.Empty;
    internal bool IsBuiltIn { get; }
    private int _modVersion;
    internal int ModVersion => Volatile.Read(ref _modVersion);
    internal void RevokeMods() => Interlocked.Increment(ref _modVersion);

    internal long LoadOrder { get; init; }
    internal bool Compatibility { get; set; }
    internal PluginWorker? Worker { get; set; }
    internal bool NativeWidget => IsDanmakuWidget;
    internal bool IsDanmakuWidget { get; init; }
    internal bool Enabled { get; set; }
    internal PluginEventBus? Events { get; set; }
    internal DanmakuHttpAccess? DanmakuHttp { get; set; }

    /// <summary>True when the player switched it off in settings (not a load failure).</summary>
    internal bool UserDisabled { get; set; }
    internal bool EntryBlocked { get; set; }

    internal string Error { get; set; } = string.Empty;
    internal int Failures { get; set; }
    internal AssemblyLoadContext? Context { get; set; }
    internal ILauncherPlugin? Instance { get; set; }

    /// <summary>Set when the plugin is an <see cref="ISurfaceProvider"/>; built lazily.</summary>
    internal ISurfaceProvider? SurfaceProvider { get; set; }

    /// <summary>Set when the plugin is an <see cref="IOverlaySurfaceProvider"/>; may coexist with a surface.</summary>
    internal IOverlaySurfaceProvider? OverlayProvider { get; set; }

    /// <summary>Set when the plugin loads mods into the game.</summary>
    internal ModDefinition[]? WorkerMods { get; set; }
    internal IModProvider? ModProvider { get; set; }

    internal PluginLaunchNotifications? LaunchNotifications { get; set; }

    /// <summary>Set when the plugin handles v10 parameterized commands.</summary>
    internal ICommandProviderV10? CommandProviderV10 { get; set; }

    /// <summary>This plugin's theme service, kept so a theme change can reach its handler.</summary>
    internal PluginThemeService? Theme { get; set; }

    /// <summary>
    /// Drop every reference into the plugin's load context so it can actually be
    /// unloaded: the instance, its contract objects and the delegates the canvas holds.
    /// </summary>
    private bool _stopped;

    internal void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        if (OverlayProvider is LauncherV.Danmaku.DanmakuComponent component)
            PluginCallbacks.Run(component.Shutdown, Report);
        if (Theme is { } theme) PluginCallbacks.Run(theme.RevokeWrites, Report);
        PluginCallbacks.Run(Notifications.Dispose, Report);
        if (Worker is { } worker) PluginCallbacks.Run(worker.Dispose, Report);
        Worker = null;
        if (Events is { } events) PluginCallbacks.Run(events.Dispose, Report);
        void Report(Exception error) => LauncherLog.Write("plugins", $"{Manifest.Id}：关闭失败 —— {error.Message}");
        if (DanmakuHttp is { } http) PluginCallbacks.Run(http.Dispose, Report);
        if (Instance is { } instance) PluginCallbacks.Run(instance.Shutdown, Report);
    }

    internal void ReleaseReferences()
    {
        Stop();
        Instance = null;
        SurfaceProvider = null;
        OverlayProvider = null;
        ModProvider = null;
        WorkerMods = null;
        LaunchNotifications = null;
        CommandProviderV10 = null;
        Theme = null;
        SetWorkerContent([], []);
        DeclarativeWidgets.Clear();

        if (Context is { IsCollectible: true } context)
        {
            context.Unload();
            Context = null;
        }
    }
    // A new frame replaces the command and card lists together. Consumers can
    // finish reading the previous frame while a worker publishes its next one.
    private sealed record WorkerContent(WidgetDescriptor[] Cards, PluginCommand[] Commands);
    private volatile WorkerContent _content = new([], []);
    internal void SetWorkerContent(WidgetDescriptor[] cards, PluginCommand[] commands) =>
        _content = new(cards, commands);
    internal IReadOnlyList<WidgetDescriptor> CodeWidgets => _content.Cards;
    internal List<DeclarativeWidget> DeclarativeWidgets { get; } = [];
    internal IReadOnlyList<PluginCommand> Commands => _content.Commands;
}
