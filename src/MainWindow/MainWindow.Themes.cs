using System.Runtime.CompilerServices;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherThemePackStore? _themePackStore;
    private IReadOnlyList<LauncherThemePack> _installedThemePacks = Array.Empty<LauncherThemePack>();
    private IReadOnlyList<LauncherThemePackIncompatibility> _incompatibleThemes = [];
    private LauncherThemePack? _activeThemePack;
    private LauncherThemeSoundPlayer _themeSoundPlayer = new();
    private (LauncherThemePack? Pack, string? Profile) _preloadedThemeSound;
    private bool _themeSoundPreloadEnabled;
    private CancellationTokenSource? _themePreviewCancellation;
    private bool _launchLoadingScreenOpen;
    private bool _returningFromLaunchLoading;
    private Task? _returningFromLaunchLoadingTask;
    private bool _inlineLaunchLoading;
    private int _preLaunchDialogDepth;
    private bool _restoreThemePlaybackTabStop;
    private bool _hasProtocolActivation;
    private bool _themeStoreUnavailable;
    private bool _themeImportPending;
    private bool _suppressNextRepositoryPickerOpenSound;
    private readonly HashSet<Control> _themePointerTargets = new();
    private readonly ConditionalWeakTable<UIElement, object> _themeSoundKeyScopes = new();
    private PointerEventHandler? _themeSliderReleaseHandler;
    private object? _pendingThemeKeySound;

    // 主题包是运行期才会装上/选中的，而 launcher 模式的渲染器只在启动时按当时的包起过一次。
    // 这里记下「launcher 渲染器现在代表哪个包」，包一变就沿同一条启动路径重建。
    private string? _launcherRendererPackSignature;
    private bool _launcherRendererSyncRunning;
    private bool _launcherRendererSyncPending;
    private bool _launcherRendererDeferred;

    private sealed record ThemeInventory(bool Available, IReadOnlyList<LauncherThemePack> Packs,
        IReadOnlyList<LauncherThemePackIncompatibility> Incompatible);
    private Task _initialThemeLoad = Task.CompletedTask;
    private int _themeScanVersion;

    private Task<ThemeInventory> BeginThemeScan()
    {
        try
        {
            var store = _themePackStore ??= new LauncherThemePackStore();
            return Task.Run(() =>
            {
                bool available = store.TryLoadInstalled(out var packs, out var incompatible);
                return new ThemeInventory(available, packs, incompatible);
            });
        }
        catch (Exception error) when (IsThemeStoreError(error))
        {
            return Task.FromResult(new ThemeInventory(false, [], []));
        }
    }

    private void InitializeThemeSystem(Task<ThemeInventory> initialScan)
    {
        PreferencesPane.ThemePackInstallRequested += ThemePackInstallRequested;
        PreferencesPane.WallpaperImportRequested += WallpaperImportRequested;
        PreferencesPane.ThemePreviewRequested += ThemePreviewRequested;
        PreferencesPane.ThemePackUninstallRequested += ThemePackUninstallRequested;
        PreferencesPane.RemoveThemesAsync = RemoveThemesAsync;
        PreferencesPane.ThemePackStoreInstalled.Subscribe(_modules.Theme, "workshop.theme-inventory",
            args => ThemePackStoreInstalled(PreferencesPane, args));
        PreferencesPane.InitializeThemeStore(_themePackStore, _modules.Token);
        // 换包（下拉框「设为当前」/在线列表）最终都落成 AppearanceChanged。
        // 设置页在窗口完成提交和 ApplyAppearance 后才发布通知。
        PreferencesPane.AppearanceChanged += (_, _) => RequestLauncherThemeRendererSync("外观变更");
        PreferencesPane.Dismissed += (_, _) =>
        {
            if (!_launcherRendererDeferred)
                return;
            // 排到面板自己的收尾之后再补建：构造函数里那个 Dismissed 会恢复主界面交互，
            // 抢在它前面起开场，交互状态会当场被顶回去。
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => RequestLauncherThemeRendererSync("设置页收起"));
        };
        ThemePlayback.PlaybackFailed += key =>
        {
            var preview = _themePreviewCancellation;
            // Leave the media callback before closing any preview surface.
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (_closed) return;
                if (preview is not null && ReferenceEquals(preview, _themePreviewCancellation))
                    await ReturnFromLaunchLoadingAsync();
                if (_closed) return;
                PreferencesPane.SetThemePackStatus(_text.Get(key), error: true);
                ShowLauncherNotice("theme.playback", _text.Get("themePacksHeading"), _text.Get(key));
            });
        };
        ThemePlayback.ReturnRequested += (_, _) =>
        {
            if (_preLaunchDialogDepth > 0 || HasOtherOpenContentDialog())
                return;
            PlayThemeSound("back");
            _ = ReturnFromLaunchLoadingAsync();
        };
        Root.PreviewKeyDown += InlineLaunch_PreviewKeyDown;
        InitializeThemeSounds();
        ThemePlayback.SetLoadingScale(_appearance.LoadingStatusBarScalePercent);
        _initialThemeLoad = _modules.Theme.RunAsync("initial-themes", () => UpdateThemeInventoryAsync(initialScan, initial: true));
        // 第一次按方向键之前就把当前档位的播放器建好，别让那次按键替我们付开文件的钱。
        // 自更新健康探针期间延后到握手完成再预热，避免旧版 UpdateHelper 读取 child.MainModule 时
        // 与 MediaPlayer 加载 Media Foundation DLL 撞车（PEB 模块链变更引发 ERROR_PARTIAL_COPY）。
        if (!UpdateHealth.IsUpdateHealthProbeActive())
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, StartThemeSoundPreload);
    }

    private void StartThemeSoundPreload()
    {
        // A low-priority callback can outlive a failed constructor or a closed window.
        if (!_modules.Stopping) _modules.Theme.Start("PreloadThemeSoundPlayers", PreloadThemeSoundPlayers);
    }

    private static bool IsThemeStoreError(Exception error) => error is LauncherThemePackStoreException or IOException or
        UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
    private static LauncherAppearanceSettings WithoutThemePack(LauncherAppearanceSettings settings) =>
        LauncherAppearanceSession.WithoutThemePack(settings);

    private async void ThemePackInstallRequested(object? sender, EventArgs args)
    {
        // The runtime is only needed when playing web media. Native XML themes
        // can be imported and used on a machine without WebView2.
        if (_closed || _themeImportPending)
            return;
        if (_themePackStore is not { } store)
        {
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInvalidInstalled"), error: true);
            return;
        }

        _themeImportPending = true;
        bool picking = true;
        try
        {
            var selectedPath = LauncherThemeFilePicker.Pick(
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id), _text.Get("themePackInstall"));
            if (selectedPath is null || _closed)
                return;

            picking = false;
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInstalling"));
            LauncherThemePack installed = await store.InstallArchiveAsync(selectedPath, _modules.Token);
            PreferencesPane.ForgetThemeInstall(installed.Id);
            if (_closed)
                return;

            if (!await UpdateThemeInventoryAsync(BeginThemeScan())) return;
            PlayThemeSound(_themeStoreUnavailable ? "error" : "success");
            if (!_themeStoreUnavailable)
                PreferencesPane.SetThemePackStatus(string.Format(_text.Get("themePackInstalledFormat"), installed.DisplayName));
        }
        catch (OperationCanceledException) when (_modules.Token.IsCancellationRequested) { }
        catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            if (_closed)
                return;
            if (error is LauncherThemePackVersionException version)
            {
                PreferencesPane.SetThemePackStatus(LauncherVersionRequirement.Label(version.MinLauncherVersion, _text.Language), error: true);
                PlayThemeSound("error");
                return;
            }
            string key = picking ? "themePackPickerFailed" : error switch
            {
                LauncherThemePackAlreadyInstalledException => "themePackInstallConflict",
                LauncherThemePackValidationException { InnerException: NotSupportedException } => "themePackInstallUnsupported",
                LauncherThemePackValidationException or InvalidDataException => "themePackInstallInvalid",
                LauncherThemePackSpaceException => "themePackNoSpace",
                UnauthorizedAccessException or System.Security.SecurityException => "themePackInstallAccessDenied",
                IOException { HResult: unchecked((int)0x80070005) } => "themePackInstallAccessDenied",
                IOException => "themePackInstallStorageError",
                NotSupportedException => "themePackInstallUnsupported",
                _ => "themePackInstallFailed"
            };
            string message = _text.Get(key);
            if (picking || key is "themePackInstallFailed" or "themePackInstallAccessDenied" or "themePackInstallStorageError")
                message += $" (0x{error.HResult:X8})";
            PreferencesPane.SetThemePackStatus(message, error: true);
            PlayThemeSound("error");
        }
        finally
        {
            _themeImportPending = false;
        }
    }
    private bool _wallpaperImportPending;

    private async void WallpaperImportRequested(object? sender, EventArgs args)
    {
        if (_closed || _wallpaperImportPending)
            return;
        _wallpaperImportPending = true;
        int generation = PreferencesPane.WallpaperImportGeneration;
        try
        {
            string? selectedPath = LauncherWallpaperStore.PickMediaFile(
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id),
                _text.Get("wallpaperImport"),
                _text.Get("wallpaperFilterMediaFiles"),
                _text.Get("wallpaperFilterVideoFiles"),
                _text.Get("wallpaperFilterImageFiles"));
            if (selectedPath is null || _closed)
                return;

            PreferencesPane.SetWallpaperStatus(_text.Get("wallpaperImporting"));
            ImportedWallpaperResult imported = await Task.Run(() => LauncherWallpaperStore.ImportCustomFileAsync(selectedPath));
            if (_closed || generation != PreferencesPane.WallpaperImportGeneration)
            {
                LauncherWallpaperStore.RemoveImportedCopy(imported.StoredFileName);
                return;
            }
            PreferencesPane.ApplyImportedWallpaper(imported);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException
            or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            if (!_closed && generation == PreferencesPane.WallpaperImportGeneration)
                PreferencesPane.SetWallpaperStatus(string.Format(_text.Get("wallpaperImportFailedFormat"), error.Message), error: true);
        }
        finally
        {
            _wallpaperImportPending = false;
        }
    }

    private async void ThemePreviewRequested(LauncherThemePreviewKind kind)
    {
        if (_closed || _launchLoadingScreenOpen || _inlineLaunchLoading || _activeThemePack is not { } pack)
            return;
        if (_highContrast)
        {
            PreferencesPane.SetThemePackStatus(_text.Get("themePlaybackContrast"), error: false);
            return;
        }

        if (kind == LauncherThemePreviewKind.LauncherIntro ? !UseSkinIntroMedia : !UseSkinLoadingMedia)
            return;
        if (PreferencesPane.IsOpen && !await PreferencesPane.DismissAsync())
            return;
        if (_closed || !SkinMotionAllowed || MainInteractionBlocked || _inlineLaunchLoading || _launchInFlight || ActiveSkinPack?.Id != pack.Id)
            return;

        if (kind == LauncherThemePreviewKind.LauncherIntro)
        {
            if (pack.LauncherIntroFrames.Count == 0 && pack.LauncherIntroVideo is null && !pack.SupportsLayeredScenePlayback)
                return;
            SetMainInteractive(false);
            try
            {
                await ThemePlayback.PlayLauncherIntroAsync(pack, _text.Get, reduceMotion: false, isPreview: true);
            }
            finally
            {
                // 不能只看"加载页有没有开"：预览期间被协议激活抢开加载页时，
                // 这个 finally 曾经直接跳过恢复，主界面就永久点不动了。
                RefreshMainInteractive();
                if (!MainInteractionBlocked && !_inlineLaunchLoading)
                    LaunchButton.Focus(FocusState.Programmatic);
            }
            return;
        }

        await ShowGameLoadingPreviewAsync();
    }

    internal void SetGameLaunchLoadingStatus(string? information, double? percentage = null)
    {
        if (_launchLoadingScreenOpen)
        {
            ThemePlayback.SetLoadingStatus(information, percentage);
            return;
        }
        if (_inlineLaunchLoading)
        {
            UpdateInlineLaunchProgress(information, percentage,
                elapsed: _stageCaption.Length == 0 ? null : DateTime.UtcNow - _stageStartedAt);
        }
    }

    private async Task BeginGameLaunchLoadingAsync(string? installAction = null)
    {
        if (_launchLoadingScreenOpen || _inlineLaunchLoading || _closed)
            return;

        if (ActiveSkinPack is not { } theme || !UseSkinLoadingMedia)
        {
            _inlineLaunchLoading = true;
            SetLaunchButtonState(starting: true, installAction);
            return;
        }

        _launchLoadingScreenOpen = true;
        UpdateFocusTargets();
        SetLaunchButtonState(starting: true, installAction);
        if (!await ThemePlayback.ShowGameLaunchAsync(theme, _text.Get, _reduceMotion,
                _appearance.LoadingStatusBarScalePercent))
        {
            // Esc during the fade-in also returns false. Let the dismissal finish
            // without starting a second, inline loading session.
            if (_closed || _returningFromLaunchLoading || !_launchLoadingScreenOpen) return;
            // No playback layer could be attached. Keep the inline launch state cancellable.
            _launchLoadingScreenOpen = false;
            UpdateSkinPlaybackState();
            _inlineLaunchLoading = true;
            BeginInlineLaunchProgress();
        }
    }

    private void SetLaunchButtonState(bool starting, string? installAction = null)
    {
        if (starting && LaunchButton.FocusState != FocusState.Unfocused)
            RepositoryPicker.FocusTargetButton.Focus(FocusState.Programmatic);
        bool fadeLabel = starting ? installAction is not null : _buttonInstallAction is not null;
        _buttonInstallAction = starting ? installAction : null;
        _buttonDownloadId = null;
        LaunchButton.IsEnabled = !starting;
        SetLaunchSymbol(starting ? installAction is null ? "\uE895" : DownloadGlyph : null);
        LaunchLabel.Text = _text.Get(starting ? installAction ?? "themeLoadingInlineLabel" : "launch");
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
        LaunchProgressBar.IsIndeterminate = false;
        LaunchProgressBar.Value = 0;
        LaunchProgressBar.Visibility = Visibility.Collapsed;
        if (starting)
        {
            RefreshHomeSaves();
            SetLaunchHint(null);
            if (_inlineLaunchLoading && !_launchLoadingScreenOpen)
                BeginInlineLaunchProgress();
        }
        else
        {
            EndInlineLaunchProgress();
            UpdateLaunchHint();
            // 取消 / 失败 / 正常结束都按真实状态重算文案，避免停在「启动游戏」。
            UpdateLaunchAvailability();
        }
        if (fadeLabel && !_reduceMotion)
        {
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(LaunchLabel);
            var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0, .45f);
            fade.InsertKeyFrame(1, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(150);
            visual.StartAnimation("Opacity", fade);
        }
        UpdateForceStopButton();
    }

    private async Task ShowGameLoadingPreviewAsync()
    {
        if (_closed || _launchLoadingScreenOpen || _inlineLaunchLoading || !UseSkinLoadingMedia ||
            ActiveSkinPack is not { } theme)
            return;

        _launchLoadingScreenOpen = true;
        UpdateFocusTargets();
        LaunchButton.IsEnabled = false;
        _themePreviewCancellation?.Cancel();
        _themePreviewCancellation?.Dispose();
        _themePreviewCancellation = new CancellationTokenSource();
        CancellationToken cancellation = _themePreviewCancellation.Token;
        bool attached = await ThemePlayback.ShowGameLaunchAsync(theme, _text.Get, reduceMotion: false,
            _appearance.LoadingStatusBarScalePercent, isPreview: true);
        if (_closed || cancellation.IsCancellationRequested)
            return;
        if (!attached)
        {
            await ReturnFromLaunchLoadingAsync();
            return;
        }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(12), cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        if (!cancellation.IsCancellationRequested && !_closed)
            await ReturnFromLaunchLoadingAsync();
    }

    /// <summary>在线主题包已下载并通过校验安装：重新读目录，让已安装列表与当前主题立刻生效。</summary>
    private void ThemePackStoreInstalled(object? sender, EventArgs args)
    {
        if (_closed)
            return;
        _ = _modules.Theme.RunAsync("workshop-themes", () => UpdateThemeInventoryAsync(BeginThemeScan()));
    }

    /// <summary>
    /// One refresh path for every store entry (local import, online list, workshop and plugins).
    /// Updates keep the active theme and its preferences; if the active theme is no longer
    /// installed, clear only the active selection and its dependent switches.
    /// </summary>
    private async Task<bool> UpdateThemeInventoryAsync(Task<ThemeInventory> scan, bool initial = false)
    {
        int version = ++_themeScanVersion;
        int selectionVersion = _appearanceSession.ThemeSelectionVersion;
        var snapshot = await scan;
        if (_closed || version != _themeScanVersion) return false;
        if (!initial && selectionVersion == _appearanceSession.ThemeSelectionVersion) PreserveKeySoundSource();
        string? activeId = _appearance.ActiveThemePackId;
        _themeStoreUnavailable = !snapshot.Available;
        _installedThemePacks = snapshot.Packs;
        _incompatibleThemes = snapshot.Incompatible;
        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == activeId);
        if (_themeStoreUnavailable)
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInvalidInstalled"), error: true);
        if (initial)
        {
            // Startup owns the first intro. Refreshes must not play it a second time.
            _launcherRendererPackSignature = LauncherRendererSignature(UseSkinIntroMedia ? ActiveSkinPack : null);
            Engine.LauncherLog.Write("theme", $"Installed={_installedThemePacks.Count} active={_activeThemePack?.Id ?? "none"} " +
                $"available={snapshot.Available} recovery={_skinRecovery}");
        }
        // A failed enumeration does not mean that an active theme was uninstalled.
        if (!initial && !_themeStoreUnavailable && _themePackStore is not null && !string.IsNullOrEmpty(activeId) &&
            !_incompatibleThemes.Any(pack => pack.Id == activeId) &&
            !_installedThemePacks.Any(pack => string.Equals(pack.Id, activeId, StringComparison.Ordinal)) &&
            _appearanceSession.RemoveMissingTheme(selectionVersion) is { } result)
        {
            bool ratioChanged = _appearance.WindowRatio != result.Display.WindowRatio;
            _appearance = result.Display;
            PreferencesPane.SetAppearanceSaveFailed(!result.Saved || result.HasPreview);
            if (ratioChanged) ApplyWindowRatio();
        }
        PreferencesPane.SetThemePacks(_installedThemePacks, _incompatibleThemes, _themeStoreUnavailable);
        ApplyAppearance();
        if (!initial) RequestLauncherThemeRendererSync("主题包存储变更");
        return true;
    }

    private async Task RemoveThemesAsync(string[] ids)
    {
        if (_closed || _themePackStore is not { } store) return;
        int removed = 0;
        var inventory = _installedThemePacks;
        var incompatible = _incompatibleThemes;
        foreach (var id in ids)
        {
            if (_closed) return;
            if (!ReferenceEquals(inventory, _installedThemePacks) || !ReferenceEquals(incompatible, _incompatibleThemes)) break;
            var confirmed = incompatible.FirstOrDefault(p => p.Id == id);
            if (PreferencesPane.IsThemeBusy(id) || (confirmed is null && !inventory.Any(p => p.Id == id))) continue;
            try
            {
                if (!await Task.Run(() => store.Uninstall(id, confirmed))) continue;
                removed++;
                PreferencesPane.ForgetThemeInstall(id);
            }
            catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException)
            {
                LauncherLog.Write("theme", $"Batch uninstall failed: {error.GetType().Name}");
            }
        }
        if (_closed || !await UpdateThemeInventoryAsync(BeginThemeScan()) || _themeStoreUnavailable) return;
        PreferencesPane.SetThemePackStatus(string.Format(_text.Get("themeBatchResult"), removed, ids.Length - removed),
            error: removed != ids.Length);
    }

    private async void ThemePackUninstallRequested(string id)
    {
        if (_closed || _themePackStore is not { } store ||
            !(_installedThemePacks.Any(pack => pack.Id == id) || _incompatibleThemes.Any(pack => pack.Id == id)))
            return;
        if (PreferencesPane.IsThemeBusy(id))
        {
            PreferencesPane.SetThemePackStatus(_text.Get("skinPackageBusy"), error: true);
            return;
        }
        try
        {
            var confirmed = _incompatibleThemes.FirstOrDefault(pack => pack.Id == id);
            bool removed = await Task.Run(() => store.Uninstall(id, confirmed));
            if (_closed) return;
            if (removed) PreferencesPane.ForgetThemeInstall(id);
            if (!await UpdateThemeInventoryAsync(BeginThemeScan()) || _themeStoreUnavailable) return;
            PreferencesPane.SetThemePackStatus(_text.Get(removed ? "themePackRemoved" : "themePackRemoveFailed"), error: !removed);
        }
        catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException)
        {
            if (!_closed)
                PreferencesPane.SetThemePackStatus(_text.Get("themePackRemoveFailed"), error: true);
        }
    }

    /// <summary>
    /// 把当前音效档位的播放器提前建好（不发声）。「建 MediaPlayer + 开音频文件」是一次性重活，
    /// 留在第一次按键上会变成一次 ~130ms 的卡顿尖峰；放后台线程做掉，键盘路径就只剩 Seek+Play。
    /// </summary>
    private void PreloadThemeSoundPlayers()
    {
        _themeSoundPreloadEnabled = true;
        SyncThemeSoundProvider();
    }

    private void SyncThemeSoundProvider()
    {
        // Startup enables this after the update health handshake. Replacing an installed
        // bundle may reuse its paths, so retire the old decoders even for an unchanged ID.
        if (!_themeSoundPreloadEnabled || _closed) return;
        var current = EffectiveThemeSound;
        if (ReferenceEquals(_preloadedThemeSound.Pack, current.Pack) && _preloadedThemeSound.Profile == current.Profile)
            return;
        _preloadedThemeSound = current;
        var previous = _themeSoundPlayer;
        var next = _themeSoundPlayer = new LauncherThemeSoundPlayer();
        _ = Task.Run(() =>
        {
            previous.Dispose();
            if (current.Pack is not null && current.Profile is not null)
                next.Preload(current.Pack, current.Profile);
        });
    }
    private void InlineLaunch_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        // 装了主题时走的是主题加载页（_launchLoadingScreenOpen），Esc 也要能取消。
        if ((!_inlineLaunchLoading && !_launchLoadingScreenOpen) || args.Handled
            || args.Key is not (VirtualKey.Escape or VirtualKey.Back))
            return;
        // 启动前弹窗（可选组件 / 首次端口配置 / NVIDIA 提示）打开期间，保持游戏载入动画运行，
        // 同时吞掉宿主侧的 Esc/Back，避免落到后注册的 ThemePlayback.Playback_PreviewKeyDown 误关加载页。
        if (_preLaunchDialogDepth > 0 || HasOtherOpenContentDialog())
        {
            args.Handled = true;
            return;
        }
        args.Handled = true;
        // 预览与真实启动共用加载层。收起动画期间预览计时器已清空，
        // 连按返回也不能把仍在运行的游戏当成待取消的启动。
        if (args.KeyStatus.WasKeyDown || _returningFromLaunchLoading)
            return;
        if (_themePreviewCancellation is null && _launchInFlight)
        {
            ForceStopCurrentLaunch();
            return;
        }
        PlayThemeSound("back");
        if (_themePreviewCancellation is null && _portUpdates.Running) _portUpdates.CancelCurrent();
        _ = ReturnFromLaunchLoadingAsync();
    }

    /// <summary>
    /// 进入启动前模态弹窗作用域：保持游戏载入动画与内联加载态在后台持续运行，不收起也不重建 ThemePlayback；
    /// 仅在弹窗打开期间阻止加载层抢占焦点或被 Esc/Back 误关闭。
    /// </summary>
    private IDisposable EnterPreLaunchDialogScope()
    {
        if (_preLaunchDialogDepth == 0 && _launchLoadingScreenOpen)
        {
            _restoreThemePlaybackTabStop = ThemePlayback.IsTabStop;
            ThemePlayback.IsTabStop = false;
        }
        _preLaunchDialogDepth++;
        return new PreLaunchDialogScope(this);
    }

    private void ExitPreLaunchDialogScope()
    {
        if (_preLaunchDialogDepth <= 0)
            return;
        _preLaunchDialogDepth--;
        if (_preLaunchDialogDepth == 0)
        {
            bool restore = _restoreThemePlaybackTabStop;
            _restoreThemePlaybackTabStop = false;
            if (_launchLoadingScreenOpen && restore)
            {
                ThemePlayback.IsTabStop = true;
                if (!_closed)
                    ThemePlayback.Focus(FocusState.Programmatic);
            }
        }
    }

    private sealed class PreLaunchDialogScope(MainWindow owner) : IDisposable
    {
        private MainWindow? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ExitPreLaunchDialogScope();
    }

    private void InitializeThemeSounds()
    {
        PreferencesPane.BackNavigationRequested += (_, _) => PlayThemeSound("back");
        // 一级进二级是「按下」（selected）；select 只留给同层移动选中项。
        PreferencesPane.EnterLevelSoundRequested += (_, _) => PlayThemeSound("selected");
        PreferencesPane.SliderProgressSoundRequested += (_, _) => PlayThemeSound("progress");
        PreferencesPane.PluginsSoundRequested += (_, id) => PlayThemeSound(id);
        InitializeJobSounds();
        AttachThemeSoundKeyScope(Root);
        Root.Loaded += (_, _) =>
        {
            AttachThemeSoundHandlers();
            SkinMotionEffects.BindDialogs(Root, () => DialogPreset, AttachThemeSoundKeyScope);
        };
    }

    private void AttachThemeSoundKeyScope(UIElement scope)
    {
        if (_themeSoundKeyScopes.TryGetValue(scope, out _))
            return;
        _themeSoundKeyScopes.Add(scope, new object());
        // 注意主界面：空间导航（SpatialControl_PreviewKeyDown）也挂在 Root 上，且注册得比这里早，
        // 隧道阶段它会先把方向键吃掉（Handled=true）并把焦点挪走。所以这里不可能也不该处理主界面
        // 的方向键——「选择」音由真正移动焦点的那个人发（见 SpatialControl_PreviewKeyDown），
        // 保持一来一回各一声。改成 handledEventsToo 反而会让焦点快照取到「已经挪过去」的那个，
        // 判定必然 moved=False，照样没声音（0.2.1-alpha.5 之后的排查记录）。
        scope.PreviewKeyDown += ThemeNavigation_PreviewKeyDown;
        scope.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(ThemeScope_KeyUp), handledEventsToo: true);
        scope.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(ThemeScope_PointerPressed), handledEventsToo: true);
        scope.AddHandler(UIElement.PointerCanceledEvent,
            new PointerEventHandler((_, _) => _draggingThemeSlider = null), handledEventsToo: true);
        scope.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, _) => _draggingThemeSlider = null), handledEventsToo: true);
    }

    private void ThemeNavigation_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || _closed || Root.XamlRoot is not { } xamlRoot)
            return;

        ThemeKeySoundDiag($"进入判定 key={args.Key} focus={DescribeFocusedElement()}");

        _pendingThemeKeySound = null;
        var previousFocus = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
        var source = args.OriginalSource as DependencyObject ?? previousFocus;
        if (!args.KeyStatus.WasKeyDown && args.Key is VirtualKey.Enter or VirtualKey.Space)
            PrepareSkinInteraction(source);
        if (IsSliderKey(args.Key) && FindVisualAncestor<Slider>(source) is { IsEnabled: true } slider)
        {
            if (!ReferenceEquals(slider, _keyboardThemeSlider)) _keyboardSliderMoved = false;
            _keyboardThemeSlider = slider;
            AttachThemeSoundHandler(slider);
            return;
        }
        var selector = FindThemeSoundSelector(source) ?? FindThemeSoundSelector(previousFocus);
        var combo = selector as ComboBox;
        var key = args.Key;
        bool isAlt = args.KeyStatus.IsMenuKeyDown;

        // Let Alt+Down open the combo before the settings pane handles Down as focus navigation.
        if (key == VirtualKey.Down && isAlt && combo is { IsEnabled: true, IsDropDownOpen: false })
        {
            args.Handled = true;
            AttachThemeSoundHandler(combo);
            combo.IsDropDownOpen = true;
            return;
        }

        if (combo is { IsDropDownOpen: true })
        {
            if (key == VirtualKey.Escape)
            {
                // Keep native Escape cancellation (including restoring any tentative selection).
                QueueThemeKeySound("back", () => !combo.IsDropDownOpen);
                return;
            }
            if (key == VirtualKey.Back && !combo.IsEditable)
            {
                args.Handled = true;
                combo.IsDropDownOpen = false;
                PlayThemeSound("back");
                return;
            }
        }

        if (isAlt || key is not (VirtualKey.Tab or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down))
            return;

        int? previousIndex = selector?.SelectedIndex;
        bool dropdownWasOpen = combo?.IsDropDownOpen == true;
        QueueThemeKeySound("select", () =>
        {
            var currentFocus = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
            if (combo is not null && combo.IsDropDownOpen != dropdownWasOpen)
            {
                // Opening has its own sound; closing with Tab counts only if focus leaves the combo.
                return dropdownWasOpen && key == VirtualKey.Tab && currentFocus is not null &&
                    !Equals(combo, FindThemeSoundSelector(currentFocus));
            }
            bool moved = currentFocus is not null && !Equals(previousFocus, currentFocus);
            bool selectorMoved = selector?.SelectedIndex != previousIndex;
            ThemeKeySoundDiag(
                $"判定结果 key={key} moved={moved} selectorMoved={selectorMoved} " +
                $"prev={DescribeElement(previousFocus)} cur={DescribeElement(currentFocus)}");
            return moved || selectorMoved;
        });
    }

    /// <summary>
    /// 逐键音效诊断。默认不写：常开会把 launcher.log 刷满。
    /// 排查「按键该响没响」时设 <c>LAUNCHER_VI_KEY_SOUND_DIAG=1</c> 再启动。
    /// </summary>
    private static void ThemeKeySoundDiag(string message)
    {
        if (Environment.GetEnvironmentVariable("LAUNCHER_VI_KEY_SOUND_DIAG") == "1")
            LauncherLog.Write("sound", $"诊断 {message}");
    }

    private static string DescribeElement(DependencyObject? element)
    {
        if (element is null)
            return "null";
        if (element is not FrameworkElement framework)
            return element.GetType().Name;
        string id = AutomationProperties.GetAutomationId(framework);
        string name = AutomationProperties.GetName(framework);
        return $"{framework.GetType().Name}[id={(string.IsNullOrWhiteSpace(id) ? "-" : id)}, " +
               $"name={(string.IsNullOrWhiteSpace(name) ? "-" : name)}]";
    }

    private static Selector? FindThemeSoundSelector(DependencyObject? element) =>
        (FindVisualAncestor<SelectorItem>(element) is { } item
            ? ItemsControl.ItemsControlFromItemContainer(item) as Selector
            : null) ?? FindVisualAncestor<Selector>(element);

    private void PreserveKeySoundSource()
    {
        if (_themeStoreUnavailable)
            return;
        var pinned = _appearance.KeySound.Pin(_installedThemePacks, _activeThemePack);
        if (pinned.PackId is not null && pinned != _appearance.KeySound)
            AppearanceChanged(this, _appearance.WithKeySound(pinned));
    }

    private (LauncherThemePack? Pack, string? Profile) EffectiveThemeSound =>
        _skinRecovery ? default : LauncherThemeDefaults.EffectiveSound(
            _installedThemePacks, ActiveSkinPack, _appearance.SoundMode, _appearance.KeySound);

    private void QueueThemeKeySound(string actionId, Func<bool> didNavigate)
    {
        var (pack, profileId) = EffectiveThemeSound;
        if (pack is null || profileId is null)
        {
            ThemeKeySoundDiag($"跳过 {actionId}：档位={profileId ?? "无"}");
            return;
        }

        // Navigation may complete after PreviewKeyDown. Only the newest still-current input may speak.
        var request = new object();
        _pendingThemeKeySound = request;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !ReferenceEquals(_pendingThemeKeySound, request))
                return;
            _pendingThemeKeySound = null;
            var current = EffectiveThemeSound;
            if (ReferenceEquals(pack, current.Pack) && profileId == current.Profile && didNavigate())
                _themeSoundPlayer.Play(pack, profileId, actionId);
        }))
            _pendingThemeKeySound = null;
    }

    private void ThemeCombo_DropDownOpened(object? sender, object args)
    {
        bool suppressOpenSound = ReferenceEquals(sender, RepositoryPicker) && _suppressNextRepositoryPickerOpenSound;
        if (suppressOpenSound)
            _suppressNextRepositoryPickerOpenSound = false;
        else
            PlayThemeSound("selected");

        // Native drop-downs route keys through the popup tree, not always through Root.
        if (sender is ComboBox { XamlRoot: { } xamlRoot })
        {
            // 下拉候选是独立的可视树，主树遍历到不了；窗口风格是 Win10 档时这里补一次直角。
            SyncCornerRadiiForDropDown();
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
                if (popup.Child is { } child)
                    AttachThemeSoundKeyScope(child);
        }
    }

    private static string? ThemeToggleAction(object? source) => source switch
    {
        RadioButton => "select",
        ToggleSwitch toggle => toggle.IsOn ? "toggleOn" : "toggleOff",
        ToggleButton { Name: "ExpanderHeader" } header => header.IsChecked == true ? "expand" : "collapse",
        ToggleButton { IsChecked: bool value } => value ? "toggleOn" : "toggleOff",
        _ => null
    };

    private void ThemeSound_Click(object sender, RoutedEventArgs args) =>
        PlayThemeSound(ThemeToggleAction(sender) ?? "click");

    private void SuppressNextRepositoryPickerOpenSound() =>
        _suppressNextRepositoryPickerOpenSound = true;

    private void ThemeSlider_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not Slider { IsEnabled: true } slider)
            return;
        var point = args.GetCurrentPoint(slider);
        if (point.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
            point.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.LeftButtonReleased)
            PlayThemeSound("sliderRelease");
    }

    private void ThemeSound_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Control control)
            _themePointerTargets.Add(control);
    }

    private void ThemeSound_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Control control)
            _themePointerTargets.Remove(control);
    }

    private void TrackThemeSoundPointer(Control control)
    {
        control.PointerEntered -= ThemeSound_PointerEntered;
        control.PointerEntered += ThemeSound_PointerEntered;
        control.PointerExited -= ThemeSound_PointerExited;
        control.PointerExited += ThemeSound_PointerExited;
    }

    private void AttachThemeSoundHandlers()
    {
        foreach (var control in FindThemeSoundTargets(Root))
            AttachThemeSoundHandler(control);
    }

    private readonly ConditionalWeakTable<Control, object> _themeSoundTargets = new();

    private void AttachThemeSoundHandler(Control control)
    {
        if (control is not (ButtonBase or ComboBox or Slider or ToggleSwitch) ||
            _themeSoundTargets.TryGetValue(control, out _))
            return;
        _themeSoundTargets.Add(control, new object());
        switch (control)
        {
            case ButtonBase button:
                string automationId = AutomationProperties.GetAutomationId(button);
                if (!ReferenceEquals(button, LaunchButton) && !ReferenceEquals(button, ForceStopButton) &&
                    automationId is not ("SettingsBackButton" or "SettingsDetailSearchButton" or "ParamsCloseButton") &&
                    button.Name is not ("BackButton" or "CloseButton") &&
                    FindVisualAncestor<Slider>(button) is null && FindVisualAncestor<ComboBox>(button) is null)
                    button.Click += ThemeSound_Click;
                break;
            case ComboBox combo:
                combo.DropDownOpened += ThemeCombo_DropDownOpened;
                combo.SelectionChanged += ThemeCombo_SelectionChanged;
                break;
            case Slider slider:
                // The thumb/track can mark release handled before the slider sees it.
                var release = _themeSliderReleaseHandler ??= ThemeSlider_PointerReleased;
                slider.AddHandler(UIElement.PointerReleasedEvent, release, handledEventsToo: true);
                slider.ValueChanged += ThemeSlider_ValueChanged;
                slider.Unloaded += (_, _) =>
                {
                    if (ReferenceEquals(slider, _keyboardThemeSlider)) _keyboardThemeSlider = null;
                    if (ReferenceEquals(slider, _draggingThemeSlider)) _draggingThemeSlider = null;
                };
                break;
            case ToggleSwitch toggle:
                toggle.Toggled += ThemeToggle_Toggled;
                TrackThemeSoundPointer(toggle);
                toggle.Unloaded += (_, _) => _themePointerTargets.Remove(toggle);
                break;
        }
    }

    private static IEnumerable<Control> FindThemeSoundTargets(DependencyObject root)
    {
        var visited = new HashSet<DependencyObject>();
        return Visit(root);

        IEnumerable<Control> Visit(DependencyObject element)
        {
            if (!visited.Add(element))
                yield break;
            if (element is Control control)
                yield return control;

            var content = element is UserControl pane ? pane.Content : (element as ContentControl)?.Content;
            if (content is UIElement child)
                foreach (var target in Visit(child))
                    yield return target;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
                foreach (var target in Visit(VisualTreeHelper.GetChild(element, index)))
                    yield return target;
        }
    }

    private void ThemeToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleSwitch { IsEnabled: true } toggle &&
            (toggle.FocusState != FocusState.Unfocused || _themePointerTargets.Contains(toggle)))
            PlayThemeSound(toggle.IsOn ? "toggleOn" : "toggleOff");
    }

    private void PlayThemeSound(string actionId)
    {
        _pendingThemeKeySound = null;
        if (_closed || !_sliderSoundGate.Allow(actionId, Environment.TickCount64))
            return;
        var (pack, profileId) = EffectiveThemeSound;
        if (pack is null || profileId is null)
            return;

        // Older settings pages emit just "toggle". Resolve the direction only
        // when focus identifies a native switch, never guess from the prior event.
        if (actionId == "toggle" && profileId == "skin" && Root.XamlRoot is { } root)
            actionId = ThemeToggleAction(FocusManager.GetFocusedElement(root)) ?? actionId;
        bool played = _themeSoundPlayer.Play(pack, profileId, actionId);
        // 「这个手势怎么没声音」先看这一行：请求到底发出来没有、包与音档找没找到。
        // 音效档位为「无」时上面已经返回，所以这里没有档位特判。
        // 进度音是滑块方向的 50ms 自动重复，打进来会把日志刷满，只跳过它自己。
        if (!SkinMotionPolicy.IsSlider(actionId))
            Engine.LauncherLog.Write("sound", $"音效请求 action={actionId} profile={profileId} played={played}");
    }

    private static T? FindVisualAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        for (var current = start; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is T match)
                return match;
        return null;
    }

    /// <summary>
    /// 模态弹窗的 Esc / 关闭按钮也是「返回」手势，和面板用同一个声音。
    /// <para>
    /// Esc 由 ContentDialog 自己的 KeyDown 消化（结果 = None），所以必须
    /// <c>handledEventsToo</c> 才收得到；播放仍然走 <see cref="PlayThemeSound"/>，
    /// 不另开一条播放路径。
    /// </para>
    /// </summary>
    private void AttachDialogBackSound(ContentDialog dialog)
    {
        bool sent = false;
        void Play()
        {
            // 弹窗收起动画期间再来的第二个 Esc 不该再叠一声。
            if (sent)
                return;
            sent = true;
            PlayThemeSound("back");
        }

        dialog.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            // WasKeyDown 过滤按住不放的自动重复，一次按键只响一次。
            if (args.Key == VirtualKey.Escape && !args.KeyStatus.WasKeyDown)
                Play();
        }), handledEventsToo: true);
        dialog.CloseButtonClick += (_, _) => Play();
    }

    private async Task ReturnFromLaunchLoadingAsync()
    {
        if (_closed) return;
        if (_inlineLaunchLoading)
        {
            _inlineLaunchLoading = false;
            SetLaunchButtonState(starting: false);
            RefreshMainInteractive();
            if (!MainInteractionBlocked)
                LaunchButton.Focus(FocusState.Programmatic);
            ResumeDeferredLauncherThemeRenderer();
            return;
        }
        if (!_launchLoadingScreenOpen)
            return;
        if (_returningFromLaunchLoading)
        {
            // 已有一次收起在跑：把那个任务交给调用方 await，而不是直接返回让调用方
            // 以为"已经收好了"就去改按钮状态、和正在跑的隐藏动画抢控件。
            if (_returningFromLaunchLoadingTask is { } running)
                await running.ConfigureAwait(true);
            return;
        }

        _returningFromLaunchLoading = true;
        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _returningFromLaunchLoadingTask = completion.Task;
        _themePreviewCancellation?.Cancel();
        _themePreviewCancellation?.Dispose();
        _themePreviewCancellation = null;
        try
        {
            await ThemePlayback.HideAsync();
        }
        finally
        {
            // 隐藏动画失败也必须把状态清掉：留在 true 会让按钮永久禁用、后续启动直接返回。
            _launchLoadingScreenOpen = false;
            _returningFromLaunchLoading = false;
            _returningFromLaunchLoadingTask = null;
            completion.TrySetResult(true);
            UpdateSkinPlaybackState();
        }
        if (_closed)
            return;
        UpdateFocusTargets();
        SetLaunchButtonState(starting: false);
        RefreshMainInteractive();
        if (!MainInteractionBlocked)
            LaunchButton.Focus(FocusState.Programmatic);
        ResumeDeferredLauncherThemeRenderer();
    }

    /// <summary>
    /// 加载页/设置页只是「临时占着屏幕」：收起之后要把记着的重建补上，
    /// 否则换包那一刻被挡下来的 launcher 渲染器就永远没机会再建。
    /// </summary>
    private void ResumeDeferredLauncherThemeRenderer()
    {
        if (_launcherRendererDeferred)
            RequestLauncherThemeRendererSync("加载页收起");
    }

    /// <summary>
    /// 包的身份：id 之外还带上安装目录 —— 同 id 但换了来源/重装过的包也算变了。
    /// 只是把同一个包重新选中一次时签名不变，正在播的 launcher 场景就不该被掐掉重播。
    /// </summary>
    private static string? LauncherRendererSignature(LauncherThemePack? pack) =>
        pack is null ? null : $"{pack.Id}@{pack.RootPath}";

    /// <summary>
    /// 「生效的主题包」可能变（装完新包并设为当前、切到另一个已装包、卸载掉当前包），
    /// 而 launcher 模式的渲染器只在启动时按当时的包建过一次 —— 不补这一步，主界面会一直是素底。
    /// </summary>
    private void RequestLauncherThemeRendererSync(string reason)
    {
        if (_closed)
            return;
        if (_launcherRendererSyncRunning)
        {
            // 重建期间又变了：记一笔，等这一轮结束再用最新的「生效的包」重算。
            _launcherRendererSyncPending = true;
            return;
        }
        _ = SyncLauncherThemeRendererAsync(reason);
    }

    private async Task SyncLauncherThemeRendererAsync(string reason)
    {
        _launcherRendererSyncRunning = true;
        try
        {
            do
            {
                _launcherRendererSyncPending = false;
                await ApplyLauncherThemeRendererAsync(reason);
            }
            while (_launcherRendererSyncPending && !_closed);
        }
        finally
        {
            _launcherRendererSyncRunning = false;
        }
    }

    private async Task ApplyLauncherThemeRendererAsync(string reason)
    {
        string? desired = LauncherRendererSignature(UseSkinIntroMedia ? ActiveSkinPack : null);
        if (string.Equals(desired, _launcherRendererPackSignature, StringComparison.Ordinal))
            return;

        string previous = _launcherRendererPackSignature ?? "(无)";
        string next = ActiveSkinPack?.Id ?? "(无)";

        if (_closed)
            return;

        // launcher 场景要盖满整屏，这几种状态下启动路径本身就会拒播（PlayStartupThemeIntroAsync 里那句判断）。
        // 与其在这里另造一条被压在面板下面的半隐播放，不如先记着，等它们收起再补建 —— 那时用户正好在看主界面。
        if (desired is not null &&
            (PreferencesPane.IsOpen || _launchLoadingScreenOpen || _inlineLaunchLoading))
        {
            _launcherRendererDeferred = true;
            Engine.LauncherLog.Write("theme", $"主题包切换：{previous} → {next}，界面还在占用，等它收起后再建 launcher 渲染器");
            return;
        }

        _launcherRendererDeferred = false;

        if (ThemePlayback.HasLauncherRun)
        {
            // 换包必须先收掉旧的：PlayLauncherIntroAsync 遇到在跑的开场只会等它结束，不会重来；
            // 而且旧渲染器留在 SceneHost 里就是两份画面叠着。
            Engine.LauncherLog.Write("theme", $"主题包切换：{previous} → {next}，先停掉旧的 launcher 渲染器");
            await ThemePlayback.HideAsync();
        }

        _launcherRendererPackSignature = desired;
        if (desired is null)
        {
            Engine.LauncherLog.Write("theme", "主题包切换：已没有生效的主题包，launcher 渲染器不再重建");
            return;
        }

        Engine.LauncherLog.Write("theme", $"主题包切换：{previous} → {next}，换掉 launcher 渲染器但不重播开场");
        // 这里以前是复用启动那条路径（PlayStartupThemeIntroAsync）重建，结果每换一次主题包
        // 就把整段开场动画又放一遍 —— 用户看到的就是「退出设置时突然开始播启动动画」。
        // 换包只需要换背景：静态底（主题色/底图）由 ApplyAppearance 立刻换好，
        // 动画那一层等下次启动自然播。所以这里只保留「收掉旧渲染器」这一步。
        _launcherRendererDeferred = false;
    }

    private async Task PlayLauncherRendererAsync()
    {
        try
        {
            await PlayStartupThemeIntroAsync();
        }
        catch (Exception error)
        {
            // 开场播不出来只影响观感，不该把窗口带崩：落到日志里就够。
            Engine.LauncherLog.Write("theme", $"launcher 渲染器重建失败：{error.GetType().Name}: {error.Message}");
        }
    }

    private async Task PlayStartupThemeIntroAsync()
    {
        if (_closed || _hasProtocolActivation || PreferencesPane.IsOpen || !UseSkinIntroMedia ||
            ActiveSkinPack is not { } theme)
        {
            Engine.LauncherLog.Write("theme",
                $"跳过开场动画：closed={_closed} protocol={_hasProtocolActivation} paneOpen={PreferencesPane.IsOpen} " +
                $"intro={IntroPreset} pack={ActiveSkinPack?.Id ?? "(无)"} " +
                $"frames={_activeThemePack?.LauncherIntroFrames.Count} video={(_activeThemePack?.LauncherIntroVideo is not null)} " +
                $"layered={_activeThemePack?.SupportsLayeredScenePlayback}");
            return;
        }

        SetMainInteractive(false);
        try
        {
            await ThemePlayback.PlayLauncherIntroAsync(theme, _text.Get, _reduceMotion);
        }
        finally
        {
            RefreshMainInteractive();
            if (!MainInteractionBlocked && !_hasProtocolActivation && !_inlineLaunchLoading)
                LaunchButton.Focus(FocusState.Programmatic);

            // 浮层可见性看的是 ThemePlayback.HasLauncherRun 这个瞬态值；开场动画结束时
            // 没有任何事件通知它，之前只能等下一次无关重算，弹幕会整场消失。这里补一次。
            ApplyOverlayVisibility();
        }
    }
}
