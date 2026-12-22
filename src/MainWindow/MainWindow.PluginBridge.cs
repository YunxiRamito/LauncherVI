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
            ["GreetingOnlineBrush"] = _palette.IsDark
                ? Color.FromArgb(255, 44, 203, 108)
                : Color.FromArgb(255, 22, 116, 71),
            ["BackgroundBrush"] = _palette.Background,
            ["TitleBrush"] = _palette.Title,
            ["AccentStrongBrush"] = _palette.AccentStrong,
            ["AccentSoftBrush"] = _palette.AccentSoft,
        };

        // A plugin override is what the shell actually paints with, so report it too: a theme
        // plugin that restyles itself must see its own colour when it reads the palette back.
        if (_pluginHost is not null)
        {
            foreach (var (key, color) in _pluginHost.AllBrushOverrides())
                palette[key] = color;
        }

        return new ThemeSnapshot
        {
            ThemePackId = _appearance.ActiveThemePackId ?? string.Empty,
            ThemePackName = _activeThemePack?.DisplayName ?? string.Empty,
            IsDark = _palette.IsDark,
            HighContrast = _highContrast,
            Rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11,
            WindowStyle = _appearance.WindowStyle.ToString(),
            Material = _appearance.EffectiveMaterial.ToString(),
            MotionEffects = _appearance.MotionEffects.ToString(),
            UiScale = (_appearance.UiScale ?? 100) / 100.0,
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
                IsActive = string.Equals(pack.Id, _appearance.ActiveThemePackId, StringComparison.OrdinalIgnoreCase),
            });
        }
        return result;
    }

    bool IPluginHostBridge.ActivateThemePack(string themePackId)
    {
        if (!LauncherThemeSupport.IsSupported)
            return false;
        if (!_installedThemePacks.Any(pack =>
                string.Equals(pack.Id, themePackId, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (string.Equals(_appearance.ActiveThemePackId, themePackId, StringComparison.Ordinal))
            return true;

        PreserveKeySoundSource();
        _appearance = _appearance with { ActiveThemePackId = themePackId };
        LauncherAppearanceFile.Save(_appearance);
        RefreshInstalledThemePacks();
        ApplyAppearance();
        LauncherLog.Write("plugins", $"插件切换主题包：{themePackId}");
        return true;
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
    private FrameworkElement? CreateRankBadge(string rankId, string? colorId, double fontSize)
    {
        string id = (rankId ?? string.Empty).Trim();
        // "ai" 是弹幕里的「AI 纪委」：站点不让玩家自选（IsTitle 保持 false），
        // 但插件该借到主界面那枚带金属动效的标签，所以这里单独放行。
        bool ai = string.Equals(id, "ai", StringComparison.Ordinal);
        if (!ai && !LauncherPreferenceLabels.IsTitle(id))
            return null;

        var badge = new LauncherRankBadge
        {
            DataContext = new LauncherRankBadgeData(
                id,
                ai ? _text.Get("rankAi") : LauncherPreferenceLabels.RankName(id, _text.Language, _text.Get),
                string.Equals(id, "sponsor", StringComparison.Ordinal) ? colorId : null,
                _highContrast,
                _reduceMotion,
                fontSize),
        };
        // 先让紧凑圆角落地（DataContext 一到手 ApplyData 就按字号改 _frame.CornerRadius），
        // 再登记设计值；顺序反了 LauncherCornerStyle 记的是构造函数里的 3，
        // Win10 切回 Win11 时弹幕那枚就会弹回大圆角。
        LauncherCornerStyle.Sweep(badge);
        return badge;
    }

    MachineLoad IPluginHostBridge.ReadMachineLoad() => SampleMachineLoad();

    ModBridgeSnapshot IPluginHostBridge.GetModStatus(string modId)
    {
        string normalizedId = (modId ?? string.Empty).Trim();
        string selectedRepo;
        string selectedVersion;
        if (DispatcherQueue.HasThreadAccess)
        {
            selectedRepo = (SelectedRepository ?? LauncherRuntime.Settings.Ui.SelectedRepo ?? string.Empty).Trim();
            selectedVersion = (RepositoryPickerPanel?.SelectedVersion ?? LauncherRuntime.Settings.Ui.SelectedVersion ?? string.Empty).Trim();
        }
        else
        {
            var ui = LauncherRuntime.Settings.Ui;
            selectedRepo = (ui.SelectedRepo ?? string.Empty).Trim();
            selectedVersion = (ui.SelectedVersion ?? string.Empty).Trim();
        }

        ModTargetBuild[] builds;
        WorkshopInstalledRecord[] records;
        try
        {
            builds = LauncherWorkshopStore.LoadDeployedBuilds().Where(b =>
                b.Repo.Equals(selectedRepo, StringComparison.OrdinalIgnoreCase) &&
                (selectedVersion.Length == 0 || b.Version.Equals(selectedVersion, StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToArray();
            // A single-DLL package with its only file missing still needs a repair target.
            records = LauncherWorkshopRegistry.Default().ReadInventory().Where(r =>
                r.Kind == "mod" && r.Id.Equals(normalizedId, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"Mod status unavailable ({error.GetType().Name})");
            return new ModBridgeSnapshot { ModId = normalizedId, SelectedRepository = selectedRepo,
                SelectedVersion = selectedVersion, HealthStatus = "conflict", Busy = true };
        }

        var build = builds.Length == 1 ? builds[0] : null;
        WorkshopInstalledRecord[] matches = build is null ? [] :
            records.Where(r => LauncherWorkshopStore.MatchesTargetBuild(r, build)).ToArray();
        var record = matches.Length == 1 ? matches[0] : null;
        bool ambiguous = builds.Length > 1 || matches.Length > 1 || (record is not null &&
            (record.TargetVersion != build!.Version || record.TargetBuildId != build.BuildId));
        bool running = _pluginSession is not null || LauncherProcess.IsRunningNoPump(_gameProcess)
            || LauncherProcess.IsRunningNoPump(_watchedGameProcess);
        bool busy = LauncherRuntime.PortOperation.IsBusy;
        string health = ambiguous ? "conflict" : record is null ? "not-installed" :
            !record.Enabled ? "disabled" : LauncherWorkshopStore.GetModHealth(record) switch
            {
                ModHealth.Ready => "ready",
                ModHealth.Missing => "missing",
                _ => "conflict",
            };

        if (health == "ready" && !running && !busy && record is not null &&
            HasDamagedModEntry(record))
            health = "missing";

        return new ModBridgeSnapshot
        {
            ModId = normalizedId,
            SelectedRepository = selectedRepo,
            SelectedVersion = build?.Version ?? selectedVersion,
            BuildId = build?.BuildId ?? string.Empty,
            InstallId = record is null || ambiguous ? string.Empty : LauncherWorkshopStore.ModInstallId(record),
            InstallPath = record?.InstalledPath ?? string.Empty,
            GamePid = build is null || ambiguous || record is null ? null : VerifiedPluginGamePid(build),
            Busy = busy,
            CanRepair = !busy && !running && health is "ready" or "missing" &&
                record?.SourceType == "workshop" && !LauncherWorkshopStore.IsXboxTrigger(normalizedId),
            InstalledInSelectedRepo = matches.Length > 0,
            EnabledInSelectedRepo = record?.Enabled ?? false,
            InstalledAnywhere = records.Length > 0,
            InstalledVersion = record?.Version ?? string.Empty,
            SelectedBuildDirectory = build?.Directory ?? string.Empty,
            IsGameRunning = running,
            ActiveBuildCount = records.Length,
            HealthStatus = health,
            InstalledFilesCount = record?.Files.Count ?? 0,
        };
    }

    // Check single-entry packages off the UI thread. Do not turn a sharing violation,
    // an untracked file, or a user-edited configuration into evidence of corruption.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,
        (long Modified, long Length, string Expected, bool Damaged)> _modEntryChecks =
        new(StringComparer.OrdinalIgnoreCase);

    private bool HasDamagedModEntry(WorkshopInstalledRecord record)
    {
        if (record.SourceType != "workshop" || record.Files is not [var entry] ||
            !(entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
              entry.EndsWith(".asi", StringComparison.OrdinalIgnoreCase)) ||
            !record.FileHashes.TryGetValue(entry, out var expected) || expected.Length != 64 ||
            !expected.All(Uri.IsHexDigit) ||
            !LauncherPaths.TryResolveFileInside(record.InstalledPath, entry, out var file))
            return false;

        try
        {
            var info = new FileInfo(file);
            var pending = (Modified: info.LastWriteTimeUtc.Ticks, Length: info.Length, Expected: expected, Damaged: false);
            if (_modEntryChecks.TryGetValue(file, out var cached) &&
                cached.Modified == pending.Modified && cached.Length == pending.Length && cached.Expected == expected)
                return cached.Damaged;
            if (_modEntryChecks.Count >= 128) _modEntryChecks.Clear();
            _modEntryChecks[file] = pending;
            _ = Task.Run(() =>
            {
                try
                {
                    if (!LauncherPaths.TryResolveFileInside(record.InstalledPath, entry, out var path)) return;
                    string actual = LauncherWorkshopStore.ComputeFileSha256(path);
                    info.Refresh();
                    if (info.Exists && info.LastWriteTimeUtc.Ticks == pending.Modified && info.Length == pending.Length &&
                        !actual.Equals(expected, StringComparison.OrdinalIgnoreCase) &&
                        _modEntryChecks.TryUpdate(file, (pending.Modified, pending.Length, expected, true), pending))
                        QueueModBridgeChanged();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    _modEntryChecks.TryRemove(file, out _);
                }
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return false;
    }

    // A script host, intermediary, old PID or another repository is never a playback target.
    private int? VerifiedPluginGamePid(ModTargetBuild build)
    {
        var session = _pluginSession;
        var process = _gameProcess;
        if (session is null || process is null || session.ProcessId <= 0 ||
            !session.RepositoryId.Equals(build.Repo, StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            if (process.HasExited || process.Id != session.ProcessId ||
                !LauncherPortRegistry.KnownProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase) ||
                !LauncherPaths.TryResolveFileInside(build.Directory, build.FileName, out var actual) ||
                !LauncherWorkshopRegistry.SameNormalizedPath(session.Executable, actual) ||
                !LauncherWorkshopRegistry.SameNormalizedPath(process.MainModule?.FileName, actual))
                return null;
            return process.Id;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    void IPluginHostBridge.OpenWorkshopMod(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId) || _closed)
            return;
        string targetId = modId.Trim();
        void Navigate()
        {
            if (_closed)
                return;
            OpenSettingsCategory(() => _ = OpenPickerAsync(), initialCategory: "workshopSection");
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

    Task<ModBridgeActionResult> IPluginHostBridge.RequestRepairModAsync(string modId, CancellationToken cancellation)
    {
        if (DispatcherQueue.HasThreadAccess)
            return RepairPluginModOnUiAsync(modId, cancellation);

        var result = new TaskCompletionSource<ModBridgeActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try { result.TrySetResult(await RepairPluginModOnUiAsync(modId, cancellation)); }
                catch (OperationCanceledException) { result.TrySetCanceled(cancellation); }
                catch (Exception error) { result.TrySetException(error); }
            }))
            result.TrySetResult(new(false, "Unavailable."));
        return result.Task;
    }

    private async Task<ModBridgeActionResult> RepairPluginModOnUiAsync(string modId, CancellationToken cancellation)
    {
        string normalized = (modId ?? string.Empty).Trim();
        if (normalized.Length == 0 || _closed)
            return new ModBridgeActionResult(false, "Unavailable.");

        string lang = _text.Language;
        cancellation.ThrowIfCancellationRequested();
        var expected = ((IPluginHostBridge)this).GetModStatus(normalized);
        var unavailable = new ModBridgeActionResult(false, LocPluginBridge(lang,
            "当前无法确认修复目标，请检查所选版本、文件归属和占用情况。",
            "目前無法確認修復目標，請檢查所選版本、檔案歸屬和佔用情況。",
            "Repair unavailable. Check the selected version, file ownership and running tasks.",
            "修復できません。選択中のバージョン、ファイルの所有元と使用状況を確認してください。"));
        if (!expected.CanRepair)
            return unavailable;
        string title = LocPluginBridge(lang, "修复 Mod", "修復 Mod", "Repair Mod", "Mod を修復");
        string message = LocPluginBridge(
            lang,
            $"是否重新校验并修复「{normalized}」？这会还原缺失或损坏的 Mod 文件，并保留你的个人配置。",
            $"是否重新校驗並修復「{normalized}」？這會還原缺失或損壞的 Mod 檔案，並保留你的個人設定。",
            $"Re-verify and repair \"{normalized}\"? Missing or damaged mod files will be restored while preserving your personal settings.",
            $"「{normalized}」を再検証して修復しますか？不足または破損した Mod ファイルを復元し、個人設定は保持されます。");
        string confirm = LocPluginBridge(lang, "立即修复", "立即修復", "Repair Now", "今すぐ修復");
        string cancel = LocPluginBridge(lang, "取消", "取消", "Cancel", "キャンセル");

        bool confirmed = await ((IPluginHostBridge)this).ConfirmPluginDialogAsync(
            title, $"{message}\n\n{expected.SelectedRepository} · {expected.SelectedVersion}\n{expected.InstallPath}",
            confirm, cancel, destructive: false);
        if (!confirmed || cancellation.IsCancellationRequested)
        {
            return new ModBridgeActionResult(false,
                LocPluginBridge(lang, "已取消修复。", "已取消修復。", "Repair cancelled.", "修復をキャンセルしました。"));
        }

        var handler = _pluginHost?.ModRepairHandler;
        if (handler is null)
        {
            return new ModBridgeActionResult(false,
                LocPluginBridge(lang, "当前未注册修复服务，请在「设置 → Mod」中手动重新部署。",
                    "目前未註冊修復服務，請在「設定 → Mod」中手動重新部署。",
                    "Repair service is not registered. Please redeploy from Settings → Mods.",
                    "修復サービスが登録されていません。「設定 → Mod」から再配置してください。"));
        }

        try
        {
            var current = ((IPluginHostBridge)this).GetModStatus(normalized);
            if (_closed || !current.CanRepair || current.InstallId != expected.InstallId ||
                current.SelectedRepository != expected.SelectedRepository || current.SelectedVersion != expected.SelectedVersion ||
                current.InstalledVersion != expected.InstalledVersion || current.BuildId != expected.BuildId ||
                !LauncherWorkshopRegistry.SameNormalizedPath(current.SelectedBuildDirectory, expected.SelectedBuildDirectory))
                return unavailable;
            var (ok, detail) = await handler(expected, cancellation);
            QueueModBridgeChanged();
            return new ModBridgeActionResult(ok, detail ?? string.Empty);
        }
        catch (OperationCanceledException)
        {
            return new ModBridgeActionResult(false,
                LocPluginBridge(lang, "已取消修复。", "已取消修復。", "Repair cancelled.", "修復をキャンセルしました。"));
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"IModBridgeService 修复 Mod 失败 ({normalized})：{error.Message}");
            return new ModBridgeActionResult(false, error.Message);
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
        string cancelText, bool destructive) =>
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
                destructive);

    Task<string?> IPluginHostBridge.PickPluginHotkeyAsync(string title, string currentKey, string? defaultKey,
        string? hint) =>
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
                hint);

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
