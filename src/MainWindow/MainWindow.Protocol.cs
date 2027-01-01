using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly ProtocolRequests _protocol = new();
    private LauncherProtocolRequest? _pendingProtocolRequest;
    private ContentDialog? _activeProtocolDialog;

    /// <summary>
    /// 协议激活的接收端：本进程持有主窗口，所以由它监听命名管道，把第二个进程
    /// 送来的 account / open / repo / theme / plugin / mod 激活切到现有窗口上。
    /// </summary>
    private void StartActivationListener()
    {
        _ = _modules.Core.RunAsync("protocol.listener", () => _listener.RunAsync(DispatchProtocolRequest, _modules.Core.Token));
    }

    private bool DispatchProtocolRequest(LauncherProtocolRequest request)
    {
        if (_closed)
            return false;

        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                if (_closed)
                    return;
                if (request.Activation == LauncherProtocolActivation.ReloadSettings)
                {
                    HandleProtocolRequest(request);
                    return;
                }
                ShowFromTray();
                HandleProtocolRequest(request);
                Activate();
            }))
            return false;
        return true;
    }

    internal void HandleProtocolActivation(LauncherProtocolActivation activation) =>
        HandleProtocolRequest(new LauncherProtocolRequest(activation));

    internal void HandleProtocolRequest(LauncherProtocolRequest request)
    {
        if (_closed)
            return;

        if (!_protocol.Accept(request, Environment.TickCount64))
        {
            LauncherLog.Write("protocol", $"忽略重复协议激活：{request.Activation} target={request.Target ?? "(none)"}");
            return;
        }

        LauncherLog.Write("protocol", $"收到协议激活：{request.Activation} target={request.Target ?? "(none)"}");
        _hasProtocolActivation = true;
        SkipWordmark();
        if (request.Activation == LauncherProtocolActivation.Open)
            return;

        if (_preparingHome || WelcomeHost.Visibility == Visibility.Visible)
        {
            // Route the latest deep link once the shell can accept navigation.
            _pendingProtocolRequest = request;
            return;
        }
        if (Root.IsLoaded)
        {
            StartProtocolRequest(request);
            return;
        }

        _pendingProtocolRequest = request;
        Root.Loaded -= Root_LoadedForProtocol;
        Root.Loaded += Root_LoadedForProtocol;
    }

    private void Root_LoadedForProtocol(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= Root_LoadedForProtocol;
        var pending = _pendingProtocolRequest;
        _pendingProtocolRequest = null;
        if (pending is not null && !_closed)
            StartProtocolRequest(pending);
    }

    private void StartProtocolRequest(LauncherProtocolRequest request)
    {
        _ = _modules.Core.RunAsync("protocol.request", () => _protocol.RunAsync(_modules.Core.Token, generation =>
        {
            if (ProtocolRequests.Tracks(request.Activation))
                RecordUiAction(request, generation, "pending");
            else _lastUiAction = null;
            TryHideActiveProtocolDialog();
        }, generation => ExecuteProtocolRequestAsync(request, generation)));
    }

    private async Task ExecuteProtocolRequestAsync(LauncherProtocolRequest request, int generation)
    {
        try
        {
            await _protocol.DispatchAsync(request, generation, RequiredUpdateBlocking,
                new(() => OpenAccountSettings(), () => HandleRepoProtocolAsync(request, generation),
                    OpenWorkshopProtocolTarget, HandleOpenPageProtocolAsync, () => CaptureAiLauncherContext()?.Page,
                    OpenRepositoryPickerForAsync,
                    () => (RepositoryPicker.IsOpen, RepositoryPickerPanel.AiViewingRepository),
                    HandleDeleteRepoProtocolAsync, ReloadSettingsFromDisk),
                outcome => RecordUiAction(request, generation, outcome));
        }
        catch (OperationCanceledException)
        {
            // Window closing or superseded by a newer protocol request.
        }
        catch (Exception error)
        {
            if (_lastUiAction is not null) RecordUiAction(request, generation, "failed");
            LauncherLog.Write("protocol", $"处理协议激活失败 ({request.Activation} {request.Target ?? "(none)"}): {error}");
        }
    }

    private async Task HandleRepoProtocolAsync(LauncherProtocolRequest request, int generation)
    {
        string repoId = request.Target ?? string.Empty;
        var info = new StringBuilder();
        info.AppendLine($"仓库标识：{repoId}");
        if (!string.IsNullOrEmpty(request.Version))
            info.AppendLine($"指定版本：{request.Version}");
        if (!string.IsNullOrEmpty(request.Build))
            info.AppendLine($"指定构建：{request.Build}");
        info.AppendLine();
        info.Append("将在首页打开「仓库选择」面板并定位到该社区仓库，确认版本后即可部署。");

        var dialog = CreateProtocolDialog(
            $"部署社区仓库 · {repoId}",
            info.ToString(),
            primaryText: "打开仓库选择",
            closeText: "取消",
            secondaryText: "仓库管理");
        var choice = await ShowProtocolDialogAsync(dialog, generation);
        var token = _protocol.TokenFor(generation);
        if (_closed || token.IsCancellationRequested) return;
        if (choice == ContentDialogResult.Primary)
            await OpenRepositoryPickerForAsync(repoId, request.Version, token);
        else if (choice == ContentDialogResult.Secondary)
            OpenSettingsCategory(PreferencesPane.SelectRepositoryCategory, initialCategory: "repositorySection");
    }

    /// <summary>
    /// 官网创意工坊的插件 / Mod / 主题链接不再弹出模态确认框，直接打开「设置 → 创意工坊」
    /// 并定位高亮对应卡片，交由用户在工坊内直接安装、应用或跳转。
    /// </summary>
    private void OpenWorkshopProtocolTarget(string kind, string targetId)
    {
        if (_closed)
            return;
        OpenSettingsCategory(() => _ = _modules.Workshop.RunAsync("FocusWorkshopItemSafe", () => FocusWorkshopItemSafeAsync(kind, targetId)), initialCategory: "workshopSection");
    }

    private async Task FocusWorkshopItemSafeAsync(string kind, string id)
    {
        try
        {
            await PreferencesPane.FocusWorkshopItemAsync(kind, id);
        }
        catch (Exception error)
        {
            LauncherLog.Write("protocol", $"定位创意工坊条目失败 ({kind}:{id}): {error.Message}");
        }
    }

    private ContentDialog? CreateProtocolDialog(
        string title,
        string body,
        string? primaryText,
        string closeText,
        string? secondaryText = null)
    {
        if (Root.XamlRoot is not { } xamlRoot)
            return null;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = LauncherDialog.Create(
            xamlRoot,
            theme,
            title,
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: string.IsNullOrEmpty(primaryText) ? null : primaryText,
            secondaryButtonText: string.IsNullOrEmpty(secondaryText) ? null : secondaryText,
            closeButtonText: closeText,
            defaultButton: string.IsNullOrEmpty(primaryText) ? ContentDialogButton.Close : ContentDialogButton.Primary);
        AttachDialogBackSound(dialog);
        return dialog;
    }

    private async Task<ContentDialogResult> ShowProtocolDialogAsync(ContentDialog? dialog, int generation)
    {
        var token = _protocol.TokenFor(generation);
        bool Current() => !_closed && !token.IsCancellationRequested && generation == _protocol.Generation;
        if (dialog is null || !Current() || Root.XamlRoot is null)
            return ContentDialogResult.None;

        TryHideActiveProtocolDialog();

        if (HasOtherOpenContentDialog())
        {
            await Task.Delay(50, token);
            if (_closed || generation != _protocol.Generation || HasOtherOpenContentDialog())
            {
                LauncherLog.Write("protocol", "已有其他应用内弹窗打开，本次协议弹窗暂不叠加显示。");
                return ContentDialogResult.None;
            }
        }

        var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
        {
            sender.Closed -= OnClosed;
            closedTcs.TrySetResult();
        }

        dialog.Closed += OnClosed;
        _activeProtocolDialog = dialog;
        try
        {
            var result = await LauncherDialog.TryShowSerializedAsync(dialog, "protocol", Current, token);
            if (result == null || !Current()) return ContentDialogResult.None;
            await Task.WhenAny(closedTcs.Task, Task.Delay(150, token));
            return Current() ? result.Value : ContentDialogResult.None;
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80000019))
        {
            LauncherLog.Write("protocol", $"协议弹窗未能打开（已有活动 ContentDialog）：{ex.Message}");
            return ContentDialogResult.None;
        }
        catch (InvalidOperationException ex)
        {
            LauncherLog.Write("protocol", $"协议弹窗未能打开：{ex.Message}");
            return ContentDialogResult.None;
        }
        finally
        {
            dialog.Closed -= OnClosed;
            if (ReferenceEquals(_activeProtocolDialog, dialog))
                _activeProtocolDialog = null;
        }
    }

    private void TryHideActiveProtocolDialog()
    {
        var active = _activeProtocolDialog;
        if (active is null)
            return;
        try
        {
            active.Hide();
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            LauncherLog.Write("protocol", $"关闭旧协议弹窗失败：{error.Message}");
        }
    }

    private bool HasOtherOpenContentDialog()
    {
        if (_errorDialogOpen)
            return true;
        if (Root.XamlRoot is not { } xamlRoot)
            return false;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
        {
            if (popup.Child is ContentDialog)
                return true;
        }
        return false;
    }

    private async Task HandleOpenPageProtocolAsync(string page, CancellationToken token)
    {
        if (_closed)
            return;

        switch (page.ToLowerInvariant())
        {
            case "home":
                RepositoryPickerPanel.Dismiss();
                if ((PreferencesPane.IsOpen && !await PreferencesPane.DismissAsync()) || _closed || token.IsCancellationRequested)
                    return;
                if (ConsolePane.IsOpen)
                    ConsolePane.Dismiss();
                if (ParamsFlyout.IsOpen)
                    ParamsFlyout.Dismiss();
                if (AiChatDrawer.IsOpen)
                    AiChatDrawer.Dismiss();
                return;
            case "repository-picker":
                await OpenRepositoryPickerForAsync(null, token: token);
                return;
            case "diagnostics":
                RepositoryPickerPanel.Dismiss();
                if ((PreferencesPane.IsOpen && !await PreferencesPane.DismissAsync()) || _closed || token.IsCancellationRequested)
                    return;
                OpenConsolePane();
                return;
            case "settings":
            case "settings/general":
                OpenSettingsCategory(PreferencesPane.SelectGeneralCategory, initialCategory: "general");
                return;
            case "settings/notifications":
                OpenSettingsCategory(PreferencesPane.SelectNotificationsCategory, initialCategory: "notifications");
                return;
            case "settings/account":
                OpenSettingsCategory(PreferencesPane.SelectAccountCategory, initialCategory: "account");
                return;
            case "settings/appearance":
                OpenSettingsCategory(PreferencesPane.SelectPersonalizationCategory, initialCategory: "personalization");
                return;
            case "settings/widgets":
                OpenSettingsCategory(PreferencesPane.SelectWidgetsCategory, initialCategory: "widgets");
                return;
            case "settings/connection":
                OpenSettingsCategory(PreferencesPane.SelectConnectionCategory, initialCategory: "connection");
                return;
            case "settings/directories":
                OpenSettingsCategory(PreferencesPane.SelectGameDirectoryCategory, initialCategory: "gameDirectory");
                return;
            case "launch-params":
            case "settings/launch-params":
                OpenSettingsCategory(PreferencesPane.SelectLaunchParamsCategory, initialCategory: "launchParams");
                return;
            case "saves":
            case "settings/saves":
                OpenSettingsCategory(PreferencesPane.SelectSavesCategory, initialCategory: "savesSection");
                return;
            case "repositories":
            case "settings/repositories":
                OpenSettingsCategory(PreferencesPane.SelectRepositoryCategory, initialCategory: "repositorySection");
                return;
            case "settings/shaders":
                OpenSettingsCategory(PreferencesPane.SelectPrecompileCategory, initialCategory: "precompile");
                return;
            case "mods":
            case "settings/mods":
                OpenSettingsCategory(PreferencesPane.SelectModsCategory, initialCategory: "modsSection");
                return;
            case "settings/updates":
                OpenSettingsCategory(PreferencesPane.SelectUpdatesCategory, initialCategory: "updates");
                return;
            case "workshop":
            case "settings/workshop":
                OpenSettingsCategory(PreferencesPane.SelectWorkshopCategory, initialCategory: "workshopSection");
                return;
            case "themes":
            case "settings/themes":
                OpenSettingsCategory(PreferencesPane.SelectThemesCategory, initialCategory: "themesSection");
                return;
            case "plugins":
            case "settings/plugins":
                OpenSettingsCategory(PreferencesPane.SelectPluginsCategory, initialCategory: "pluginsSection");
                return;
            case "settings/ai":
                OpenSettingsCategory(PreferencesPane.SelectAiIntegrationCategory, initialCategory: "aiIntegration");
                return;
            case "settings/about":
                OpenSettingsCategory(PreferencesPane.SelectAboutCategory, initialCategory: "about");
                return;
        }
    }

    private Task<string> HandleDeleteRepoProtocolAsync(string repoId, CancellationToken token)
    {
        if (_closed || token.IsCancellationRequested) return Task.FromResult("cancelled");
        OpenSettingsCategory(PreferencesPane.SelectRepositoryCategory, initialCategory: "repositorySection");
        return _closed || token.IsCancellationRequested ? Task.FromResult("cancelled")
            : PreferencesPane.RequestRepositoryUninstallAsync(repoId, token);
    }

    private bool ReloadSettingsFromDisk()
    {
        if (_closed || _exitRequested) return false;
        string? language = null;
        return SettingsReload.Run(_modules, () => language = _settingsSession.Reload().Ui.Language,
            _network.ReloadRoutes, ReloadAppearance, () => _text.SetLanguage(language),
            () => ThemePlayback.CaptionLanguage = _text.Language, () => InitializeLabels(),
            () => ApplyConfiguration(_configuration), () => _pluginHost?.Events.RaiseLanguageChanged(_text.Language),
            () => _widgetsSurface?.SetLanguage(_text.Language), () => ApplyAppearance(),
            () => RefreshRepositoryList(deferPanelLoad: false, useSavedSelection: true),
            ArmPortUpdateTimer, _updateCoordinator.NotifyConcurrencyChanged, RefreshPortUpdatePanel);

        void ReloadAppearance()
        {
            PreferencesPane.InvalidatePendingWallpaperImport();
            var loaded = _appearanceSession.Reload();
            bool ratioChanged = loaded.WindowRatio != _appearance.WindowRatio;
            _appearance = loaded;
            PreferencesPane.SetAppearanceSaveFailed(false);
            if (ratioChanged) ApplyWindowRatio();
        }
    }

    private async Task OpenRepositoryPickerForAsync(string? repoId, string? version = null, CancellationToken token = default)
    {
        // PickerButton owns focus both on entry and after dismissal. Its Stage
        // can still be collapsed under Settings or Workshop opened from Database.
        if (_closed || token.IsCancellationRequested || _launchLoadingScreenOpen || PreferencesPane.HasOpenTransientPopup) return;
        if (_visiblePage != ShellPage.Home || PreferencesPane.IsOpen || Stage.Visibility != Visibility.Visible)
        {
            var origin = _visiblePage;
            var path = _pagePath.Where(page => page != ShellPage.Home && page != origin).ToArray();
            var navigation = NavigateToAsync(ShellPage.Home);
            int ticket = _navigationGeneration;
            await navigation;
            if (_closed || token.IsCancellationRequested || ticket != _navigationGeneration || _visiblePage != ShellPage.Home || MainInteractionBlocked)
                return;
            if (origin != ShellPage.Home)
            {
                _pagePath.Clear();
                _pagePath.AddRange(path);
                _pagePath.Add(origin);
            }
        }
        if (_closed || token.IsCancellationRequested || _launchLoadingScreenOpen || Stage.Visibility != Visibility.Visible)
            return;

        RepositoryPicker.FocusTargetButton.Focus(FocusState.Keyboard);
        SuppressNextRepositoryPickerOpenSound();
        if (!string.IsNullOrWhiteSpace(repoId))
            RepositoryPickerPanel.ShowVersion(repoId, version ?? string.Empty);
        else
            RepositoryPickerPanel.Show(SelectedRepository);
    }

    private void OpenAccountSettings(Control? returnFocus = null) =>
        OpenSettingsCategory(PreferencesPane.SelectAccountCategory, returnFocus, "account");

    private void OpenSettingsCategory(Action selectCategory, Control? returnFocus = null, string? initialCategory = null)
    {
        if (_closed)
            return;

        RepositoryPickerPanel.Dismiss();
        if (!PreferencesPane.IsOpenAndActive)
        {
            SetMainInteractive(false);
            PreferencesPane.Open(returnFocus ?? (initialCategory switch
            {
                "workshopSection" or "pluginsSection" or "modsSection" or "themesSection" => NavWorkshop,
                _ => NavSettings
            }), SuppressPageMotion, _text.Get, initialCategory);
        }
        selectCategory();
    }
}
