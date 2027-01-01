using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// Stand-in bridge used before the window exists (tests, headless checks) and whenever a
/// plugin asks for a window service at a moment the window has not been created yet.
///
/// Everything here is honest: no theme beyond the defaults, no window state, notices go to
/// the log instead of a window that is not there. Nothing throws.
/// </summary>
internal sealed class DefaultHostBridge : IPluginHostBridge
{
    internal static readonly DefaultHostBridge Instance = new();

    public ThemeSnapshot SnapshotTheme() => new()
    {
        IsDark = true,
        Rounded = true,
        WindowStyle = "Windows11",
        Material = "Solid",
        MotionEffects = "Full",
        UiScale = 1,
        Palette = new Dictionary<string, Windows.UI.Color>(StringComparer.OrdinalIgnoreCase),
    };

    public IReadOnlyList<ThemePackInfo> ThemePacks() => [];

    public bool ActivateThemePack(string themePackId) => false;

    public bool WindowIsActive => false;

    public bool WindowIsMinimized => false;

    public void ShowNotice(string title, string detail) =>
        LauncherVI.Engine.LauncherLog.Write("plugins", $"[通知] {title}：{detail}");

    public void CopyText(string text) =>
        LauncherVI.Engine.LauncherLog.Write("plugins", $"[剪贴板] 窗口未就绪，{text.Length} 个字符未写入");

    public Task<ThemePackInfo?> InstallThemePackAsync(string archivePath, CancellationToken token) =>
        Task.FromResult<ThemePackInfo?>(null);

    public Task<bool> UninstallThemePackAsync(string themePackId, CancellationToken token) => Task.FromResult(false);

    public Task<string?> PickPathAsync(PluginPathRequest request) => Task.FromResult<string?>(null);

    /// <summary>窗口还没起来时没有真标签可借：返回 null，插件自己决定退回什么。</summary>
    public Microsoft.UI.Xaml.FrameworkElement? CreateRankBadge(string rankId, string? colorId) => null;

    public Microsoft.UI.Xaml.FrameworkElement? CreateRankBadge(string rankId, string? colorId, double fontSize) => null;

    public MachineLoad ReadMachineLoad() => new(-1, -1, -1);

    public ModBridgeSnapshot GetModStatus(string modId) => new() { ModId = modId ?? string.Empty };

    public void OpenWorkshopMod(string modId) =>
        LauncherVI.Engine.LauncherLog.Write("plugins", $"[工坊跳转] 窗口未就绪，未打开 Mod {modId}");

    public void OpenInstalledMods(string? modId = null) =>
        LauncherVI.Engine.LauncherLog.Write("plugins", $"[Mod 管理跳转] 窗口未就绪（{modId ?? "all"}）");

    public Task<ModBridgeActionResult> RequestRepairModAsync(string modId, CancellationToken cancellation = default) =>
        Task.FromResult(new ModBridgeActionResult(false, "Window is not ready."));

    public Task<bool> ConfirmPluginDialogAsync(string title, string message, string confirmText, string cancelText,
        bool destructive = false, CancellationToken cancellation = default) => Task.FromResult(false);

    public Task<string?> PickPluginHotkeyAsync(string title, string currentKey, string? defaultKey = "F3",
        string? hint = null, CancellationToken cancellation = default) => Task.FromResult<string?>(null);

    public Task<IPluginQrDialog?> ShowPluginQrDialogAsync(string title, string subtitle,
        string? initialStatus = null, CancellationToken cancellation = default) => Task.FromResult<IPluginQrDialog?>(null);
}
