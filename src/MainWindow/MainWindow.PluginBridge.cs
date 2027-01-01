using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// The window's answers to the plugin contract. Everything here reads state the window
/// already keeps for itself and never creates a second copy of it, so a plugin can not see
/// a palette the player does not.
/// </summary>
public sealed partial class MainWindow : IPluginHostBridge
{
    ThemeSnapshot IPluginHostBridge.SnapshotTheme()
    {
        var palette = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
        {
            ["SurfaceBrush"] = _palette.Surface,
            ["LineBrush"] = _palette.Line,
            ["TextBrush"] = _palette.Text,
            ["MutedBrush"] = _palette.Muted,
            ["AccentBrush"] = _palette.Accent,
            ["AccentLabelBrush"] = _palette.AccentText,
            ["BadgeBrush"] = _palette.AccentSoft,
            ["BadgeLabelBrush"] = _palette.OnAccentSoft,
            ["FocusBrush"] = _palette.AccentStrong,
            ["FocusHaloBrush"] = _palette.Background,
            ["GreetingAccentBrush"] = _palette.AccentStrong,
            ["GreetingOnlineBrush"] = _highContrast ? _shellPalette.Text : _shellPalette.AccentStrong,
            ["BackgroundBrush"] = _palette.Background,
            ["TitleBrush"] = _palette.Title,
            ["AccentStrongBrush"] = _palette.AccentStrong,
            ["AccentSoftBrush"] = _palette.AccentSoft,
        };

        // A plugin override is what the shell actually paints with, so report it too: a theme
        // plugin that restyles itself must see its own colour when it reads the palette back.
        if (!_highContrast && _pluginHost is not null)
        {
            foreach (var (key, color) in _pluginHost.AllBrushOverrides())
                palette[key] = color;
        }

        return new ThemeSnapshot
        {
            ThemePackId = ActiveSkinPack?.Id ?? string.Empty,
            ThemePackName = ActiveSkinPack?.DisplayName ?? string.Empty,
            IsDark = _palette.IsDark,
            HighContrast = _highContrast,
            Rounded = EffectiveWindowStyle == AppearanceWindowStyle.Windows11,
            WindowStyle = EffectiveWindowStyle.ToString(),
            Material = EffectiveShellMaterial.ToString(),
            WidgetStyle = EffectiveWidgetStyle,
            CornerRadius = _skinPolicy.Radius,
            MotionEffects = _appearance.MotionEffects.ToString(),
            UiScale = EffectiveUiScaleFactor(),
            Palette = palette,
            AccentHex = $"{_palette.Accent.R:X2}{_palette.Accent.G:X2}{_palette.Accent.B:X2}",
        };
    }

    IReadOnlyList<ThemePackInfo> IPluginHostBridge.ThemePacks()
    {
        var result = new List<ThemePackInfo>();
        foreach (var pack in _installedThemePacks)
        {
            result.Add(new ThemePackInfo
            {
                Id = pack.Id,
                Name = pack.DisplayName,
                Author = string.Empty,
                Version = string.Empty,
                AccentHex = pack.DanmakuAccent ?? string.Empty,
                IsActive = ReferenceEquals(pack, ActiveSkinPack),
            });
        }
        return result;
    }

    bool IPluginHostBridge.ActivateThemePack(string themePackId)
    {
        if (_closed || SkinEditorOpen || RequiredUpdateBlocking ||
            !LauncherSkinPolicy.AllowsSkin(_appearance, _highContrast, _skinRecovery)) return false;
        var installed = _installedThemePacks.FirstOrDefault(pack =>
            (pack.Skin is not null || LauncherThemeSupport.IsSupported) &&
            string.Equals(pack.Id, themePackId, StringComparison.OrdinalIgnoreCase));
        if (installed is null) return false;
        if (ReferenceEquals(installed, ActiveSkinPack)) return true;

        PreserveKeySoundSource();
        AppearanceChanged(this, _appearance with { ActiveThemePackId = installed.Id });
        RequestLauncherThemeRendererSync("插件切换主题");
        LauncherLog.Write("plugins", $"插件切换主题包：{installed.Id}");
        return ReferenceEquals(ActiveSkinPack, installed);
    }

    bool IPluginHostBridge.WindowIsActive => _windowActive;

    bool IPluginHostBridge.WindowIsMinimized =>
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    void IPluginHostBridge.ShowNotice(string title, string detail) =>
        ShowLauncherNotice("plugins.general", title, detail);

    /// <summary>
    /// 插件要身份标签就给主界面那枚：同一个控件、同一套金属薄膜动效，圆角与高对比度也归窗口管，
    /// 插件不必自己画一份会"不动"的静态副本。
    /// </summary>
    FrameworkElement? IPluginHostBridge.CreateRankBadge(string rankId, string? colorId) =>
        CreateRankBadge(rankId, colorId, 0);

    FrameworkElement? IPluginHostBridge.CreateRankBadge(string rankId, string? colorId, double fontSize) =>
        CreateRankBadge(rankId, colorId, fontSize);

    /// <summary>
    /// <paramref name="fontSize"/> &lt;= 0 就是主界面那枚（12 DIP）。弹幕传 9.7 DIP 左右要小一档。
    /// </summary>
    private FrameworkElement? CreateRankBadge(string rankId, string? colorId, double fontSize) =>
        LauncherRankBadge.CreateForPlugin(rankId, colorId, fontSize, _text.Language, _text.Get,
            _highContrast, _reduceMotion);

    MachineLoad IPluginHostBridge.ReadMachineLoad() => SampleMachineLoad();

    private (string Repo, string Version, bool Running, bool Busy,
        (GameProcessEvent Session, System.Diagnostics.Process Process)? Target) ModSelection()
    {
        var ui = _settingsSession.Current.Ui;
        bool onUi = DispatcherQueue.HasThreadAccess;
        return (((onUi ? SelectedRepository : null) ?? ui.SelectedRepo ?? string.Empty).Trim(),
            ((onUi ? RepositoryPickerPanel?.SelectedVersion : null) ?? ui.SelectedVersion ?? string.Empty).Trim(),
            _pluginSession is not null || AnyGameRunning,
            _portOperation.IsBusy, Sessions.VisibleGame);
    }

    ModBridgeSnapshot IPluginHostBridge.GetModStatus(string modId)
    {
        var state = ModSelection();
        return _modStatus.Read((modId ?? string.Empty).Trim(), state.Repo, state.Version, state.Running, state.Busy,
            build => GamePlaybackTarget.VerifiedGamePid(state.Target, build));
    }

    Task<ModBridgeSnapshot> IPluginHostBridge.GetModStatusAsync(string modId, CancellationToken cancellation) =>
        _modStatus.ReadAsync(modId, ModSelection, GamePlaybackTarget.VerifiedGamePid, cancellation);

    void IPluginHostBridge.OpenWorkshopMod(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId) || _closed)
            return;
        string targetId = modId.Trim();
        void Navigate()
        {
            if (_closed)
                return;
            OpenSettingsCategory(() => _ = _modules.Workshop.RunAsync("OpenPicker", () => OpenPickerAsync()), initialCategory: "workshopSection");
        }
        async Task OpenPickerAsync()
        {
            try
            {
                await PreferencesPane.OpenWorkshopModPickerAsync(targetId);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"打开 Mod 安装选择失败 ({targetId})：{error.Message}");
            }
        }
        if (DispatcherQueue.HasThreadAccess)
            Navigate();
        else
            DispatcherQueue.TryEnqueue(Navigate);
    }

    void IPluginHostBridge.OpenInstalledMods(string? modId)
    {
        if (_closed)
            return;
        void Navigate()
        {
            if (_closed)
                return;
            OpenSettingsCategory(PreferencesPane.SelectModsCategory, initialCategory: "modsSection");
        }
        if (DispatcherQueue.HasThreadAccess)
            Navigate();
        else
            DispatcherQueue.TryEnqueue(Navigate);
    }

    async Task<ModBridgeActionResult> IPluginHostBridge.RequestRepairModAsync(string modId, CancellationToken request)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request, _modules.Mod.Token);
        var cancellation = linked.Token;
        if (DispatcherQueue.HasThreadAccess)
            return await RepairPluginModOnUiAsync(modId, cancellation);

        var result = new TaskCompletionSource<ModBridgeActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() => _ = _modules.Mod.CompleteAsync("mod.repair.dispatch", async () =>
            {
                if (cancellation.IsCancellationRequested) { result.TrySetCanceled(cancellation); return; }
                try { result.TrySetResult(await RepairPluginModOnUiAsync(modId, cancellation)); }
                catch (OperationCanceledException) { result.TrySetCanceled(cancellation); }
                catch (Exception error) { result.TrySetException(error); }
            })))
            result.TrySetResult(new(false, "Unavailable."));
        return await result.Task.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private (string Repo, string Version, bool Unavailable) RepairSelection()
    {
        if (_closed) return ("", "", true);
        var ui = _settingsSession.Current.Ui;
        return ((SelectedRepository ?? ui.SelectedRepo ?? string.Empty).Trim(),
            (RepositoryPickerPanel?.SelectedVersion ?? ui.SelectedVersion ?? string.Empty).Trim(),
            _portOperation.IsBusy || _pluginSession is not null || AnyGameRunning);
    }

    private async Task<ModBridgeActionResult> RepairPluginModOnUiAsync(string modId, CancellationToken cancellation)
    {
        string normalized = (modId ?? string.Empty).Trim();
        if (normalized.Length == 0 || _closed)
            return new ModBridgeActionResult(false, "Unavailable.");

        string lang = _text.Language;
        var unavailable = new ModBridgeActionResult(false, LocPluginBridge(lang,
            "当前无法确认修复目标，请检查所选版本、文件归属和占用情况。",
            "目前無法確認修復目標，請檢查所選版本、檔案歸屬和佔用情況。",
            "Repair unavailable. Check the selected version, file ownership and running tasks.",
            "修復できません。選択中のバージョン、ファイルの所有元と使用状況を確認してください。"));
        var cancelled = new ModBridgeActionResult(false,
                LocPluginBridge(lang, "已取消修复。", "已取消修復。", "Repair cancelled.", "修復をキャンセルしました。"));
        var missing = new ModBridgeActionResult(false,
                LocPluginBridge(lang, "当前未注册修复服务，请在「设置 → Mod」中手动重新部署。",
                    "目前未註冊修復服務，請在「設定 → Mod」中手動重新部署。",
                    "Repair service is not registered. Please redeploy from Settings → Mods.",
                    "修復サービスが登録されていません。「設定 → Mod」から再配置してください。"));
        return await _modStatus.RepairAsync(normalized, RepairSelection, () => _pluginHost?.ModRepairHandler,
            ConfirmAsync, unavailable, cancelled, missing, cancellation);

        Task<bool> ConfirmAsync(ModBridgeSnapshot expected)
        {
            string title = LocPluginBridge(lang, "修复 Mod", "修復 Mod", "Repair Mod", "Mod を修復");
            string message = LocPluginBridge(
                lang,
                $"是否重新校验并修复「{normalized}」？这会还原缺失或损坏的 Mod 文件，并保留你的个人配置。",
                $"是否重新校驗並修復「{normalized}」？這會還原缺失或損壞的 Mod 檔案，並保留你的個人設定。",
                $"Re-verify and repair \"{normalized}\"? Missing or damaged mod files will be restored while preserving your personal settings.",
                $"「{normalized}」を再検証して修復しますか？不足または破損した Mod ファイルを復元し、個人設定は保持されます。");
            string confirm = LocPluginBridge(lang, "立即修复", "立即修復", "Repair Now", "今すぐ修復");
            string cancel = LocPluginBridge(lang, "取消", "取消", "Cancel", "キャンセル");

            return ((IPluginHostBridge)this).ConfirmPluginDialogAsync(
                title, $"{message}\n\n{expected.SelectedRepository} · {expected.SelectedVersion}\n{expected.InstallPath}",
                confirm, cancel, destructive: false);
        }
    }

    private static string LocPluginBridge(string language, string zhCn, string zhHant, string en, string ja)
    {
        string value = (language ?? string.Empty).Trim().ToLowerInvariant();
        if (value.StartsWith("zh-hant") || value.StartsWith("zh-tw") || value.StartsWith("zh-hk"))
            return zhHant;
        if (value.StartsWith("en"))
            return en;
        if (value.StartsWith("ja"))
            return ja;
        return zhCn;
    }

    private LauncherDialogTheme CurrentPluginDialogTheme() =>
        LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

    Task<bool> IPluginHostBridge.ConfirmPluginDialogAsync(string title, string message, string confirmText,
        string cancelText, bool destructive, CancellationToken cancellation) =>
        _closed
            ? Task.FromResult(false)
            : PluginDialogHost.ConfirmAsync(
                DispatcherQueue,
                () => _closed ? null : Root.XamlRoot,
                CurrentPluginDialogTheme,
                AttachDialogBackSound,
                PlayThemeSound,
                _text.Language,
                title,
                message,
                confirmText,
                cancelText,
                destructive, cancellation);

    Task<string?> IPluginHostBridge.PickPluginHotkeyAsync(string title, string currentKey, string? defaultKey,
        string? hint, CancellationToken cancellation) =>
        _closed
            ? Task.FromResult<string?>(null)
            : PluginDialogHost.PickHotkeyAsync(
                DispatcherQueue,
                () => _closed ? null : Root.XamlRoot,
                CurrentPluginDialogTheme,
                AttachDialogBackSound,
                PlayThemeSound,
                _text.Language,
                title,
                currentKey,
                defaultKey,
                hint, cancellation);

    Task<IPluginQrDialog?> IPluginHostBridge.ShowPluginQrDialogAsync(string title, string subtitle,
        string? initialStatus, CancellationToken cancellation) =>
        _closed
            ? Task.FromResult<IPluginQrDialog?>(null)
            : PluginDialogHost.ShowQrDialogAsync(
                DispatcherQueue,
                () => _closed ? null : Root.XamlRoot,
                CurrentPluginDialogTheme,
                AttachDialogBackSound,
                _text.Language,
                title,
                subtitle,
                initialStatus,
                cancellation);
}
