using System.Text;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherProtocolRequest? _pendingProtocolRequest;

    /// <summary>
    /// 协议激活的接收端：本进程持有主窗口，所以由它监听命名管道，把第二个进程
    /// 送来的 account / open / repo / theme / plugin / mod 激活切到现有窗口上。
    /// </summary>
    private void StartActivationListener()
    {
        _ = LauncherSingleInstance.RunServerAsync(DispatchProtocolRequest, _lifetime.Token);
    }

    private bool DispatchProtocolRequest(LauncherProtocolRequest request)
    {
        if (_closed)
            return false;

        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                if (_closed)
                    return;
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
        _hasProtocolActivation = true;
        if (request.Activation == LauncherProtocolActivation.Open)
            return;

        if (Root.IsLoaded)
        {
            _ = ExecuteProtocolRequestAsync(request);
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
        if (pending is not null)
            _ = ExecuteProtocolRequestAsync(pending);
    }

    private async Task ExecuteProtocolRequestAsync(LauncherProtocolRequest request)
    {
        if (_closed)
            return;

        switch (request.Activation)
        {
            case LauncherProtocolActivation.Account:
                OpenAccountSettings();
                return;
            case LauncherProtocolActivation.Repo:
                await HandleRepoProtocolAsync(request);
                return;
            case LauncherProtocolActivation.Theme:
                await HandleThemeProtocolAsync(request);
                return;
            case LauncherProtocolActivation.Plugin:
            case LauncherProtocolActivation.Mod:
                await HandleExtensionProtocolAsync(request);
                return;
        }
    }

    private async Task HandleRepoProtocolAsync(LauncherProtocolRequest request)
    {
        string repoId = request.Target ?? string.Empty;
        var info = new StringBuilder();
        info.AppendLine($"仓库标识：{repoId}");
        if (!string.IsNullOrEmpty(request.Version))
            info.AppendLine($"指定版本：{request.Version}");
        if (!string.IsNullOrEmpty(request.Build))
            info.AppendLine($"指定构建：{request.Build}");
        info.AppendLine();
        info.Append("将在设置中打开「仓库管理」页面，你可以直接选择并部署该社区仓库。");

        var dialog = CreateProtocolDialog($"部署社区仓库 · {repoId}", info.ToString(), "打开仓库管理", "取消");
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            OpenSettingsCategory(PreferencesPane.SelectRepositoryCategory);
        }
    }

    private async Task HandleThemeProtocolAsync(LauncherProtocolRequest request)
    {
        string themeId = request.Target ?? string.Empty;
        WorkshopThemeSummary? theme = null;
        try
        {
            theme = await LauncherWorkshopImport.FetchThemeAsync(themeId, _lifetime.Token);
        }
        catch (Exception error)
        {
            LauncherLog.Write("protocol", $"Fetch theme {themeId} failed: {error.Message}");
        }

        if (_closed)
            return;

        var info = new StringBuilder();
        if (theme is not null)
        {
            info.AppendLine($"主题名称：{theme.Name}");
            info.AppendLine($"作者：{theme.Author}");
            if (!string.IsNullOrWhiteSpace(theme.Description))
                info.AppendLine($"\n{theme.Description}");
        }
        else
        {
            info.AppendLine($"主题 ID：{themeId}");
        }
        info.Append("\n将在设置中打开「外观与主题」页面，前往主题商店安装或切换。");

        var dialog = CreateProtocolDialog($"导入主题包 · {theme?.Name ?? themeId}", info.ToString(), "前往外观与主题", "取消");
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            OpenSettingsCategory(PreferencesPane.SelectPersonalizationCategory);
        }
    }

    private async Task HandleExtensionProtocolAsync(LauncherProtocolRequest request)
    {
        string extId = request.Target ?? string.Empty;
        string kindLabel = request.Activation == LauncherProtocolActivation.Plugin ? "插件" : "Mod";
        WorkshopExtensionSummary? ext;
        try
        {
            ext = await LauncherWorkshopImport.FetchExtensionAsync(extId, _lifetime.Token);
        }
        catch (Exception error)
        {
            LauncherLog.Write("protocol", $"Fetch extension {extId} failed: {error.Message}");
            if (!_closed)
                await CreateProtocolDialog($"无法获取{kindLabel}信息", $"读取官网创意工坊目录失败：{error.Message}", null, "关闭").ShowAsync();
            return;
        }

        if (_closed)
            return;

        if (ext is null)
        {
            await CreateProtocolDialog($"未找到{kindLabel}", $"官网创意工坊中不存在标识为「{extId}」的条目。", null, "关闭").ShowAsync();
            return;
        }

        var body = new StringBuilder();
        body.AppendLine($"名称：{ext.Title}");
        body.AppendLine($"作者：{ext.Author} · 版本：v{ext.Version}");
        body.AppendLine($"接入方式：{ext.PackageMode}");
        if (ext.TargetRepos.Count > 0)
            body.AppendLine($"适配仓库：{string.Join("、", ext.TargetRepos)}");
        if (ext.Capabilities.Count > 0)
            body.AppendLine($"所需权限：{string.Join("、", ext.Capabilities)}");
        if (!string.IsNullOrEmpty(ext.PackageSha256))
            body.AppendLine($"SHA-256：{ext.PackageSha256[..16]}…");
        if (!string.IsNullOrWhiteSpace(ext.Description))
            body.AppendLine($"\n{ext.Description}");

        if (string.Equals(ext.PackageMode, "builtin", StringComparison.OrdinalIgnoreCase))
        {
            body.Append("\n该插件已随启动器内置，可直接前往插件管理页面启用。");
            var builtinDialog = CreateProtocolDialog($"启用内置{kindLabel} · {ext.Title}", body.ToString(), "前往插件管理", "取消");
            if (await builtinDialog.ShowAsync() == ContentDialogResult.Primary)
                OpenSettingsCategory(PreferencesPane.SelectPluginsCategory);
            return;
        }

        if (string.IsNullOrEmpty(ext.PackageUrl))
        {
            body.Append("\n该条目作为仓库可选组件分发，请前往仓库管理页面勾选部署。");
            var repoDialog = CreateProtocolDialog($"导入{kindLabel} · {ext.Title}", body.ToString(), "前往仓库管理", "取消");
            if (await repoDialog.ShowAsync() == ContentDialogResult.Primary)
                OpenSettingsCategory(PreferencesPane.SelectRepositoryCategory);
            return;
        }

        body.Append("\n确认后将从可信官方分发域下载并校验 SHA-256 后导入。");
        var confirm = CreateProtocolDialog($"确认导入{kindLabel} · {ext.Title}", body.ToString(), "确认下载并导入", "取消");
        if (await confirm.ShowAsync() != ContentDialogResult.Primary || _closed)
            return;

        var outcome = await LauncherWorkshopImport.DownloadAndInstallExtensionAsync(ext, request.Repo, _lifetime.Token);
        if (_closed)
            return;

        string primaryLabel = outcome.Ok
            ? (string.Equals(ext.Kind, "plugin", StringComparison.OrdinalIgnoreCase) ? "前往插件管理" : "打开所在目录")
            : string.Empty;
        var resultDialog = CreateProtocolDialog(
            outcome.Ok ? "导入完成" : "导入失败",
            outcome.Message,
            string.IsNullOrEmpty(primaryLabel) ? null : primaryLabel,
            "关闭");
        if (await resultDialog.ShowAsync() == ContentDialogResult.Primary && outcome.Ok)
        {
            if (string.Equals(ext.Kind, "plugin", StringComparison.OrdinalIgnoreCase))
                OpenSettingsCategory(PreferencesPane.SelectPluginsCategory);
            else if (!string.IsNullOrEmpty(outcome.InstalledPath))
                LauncherPaths.RevealInExplorer(outcome.InstalledPath);
        }
    }

    private ContentDialog CreateProtocolDialog(string title, string body, string? primaryText, string closeText)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = new TextBlock
            {
                Text = body,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
            CloseButtonText = closeText,
            DefaultButton = string.IsNullOrEmpty(primaryText) ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };
        if (!string.IsNullOrEmpty(primaryText))
            dialog.PrimaryButtonText = primaryText;
        return dialog;
    }

    private void OpenAccountSettings(Control? returnFocus = null) =>
        OpenSettingsCategory(PreferencesPane.SelectAccountCategory, returnFocus);

    private void OpenSettingsCategory(Action selectCategory, Control? returnFocus = null)
    {
        if (_closed)
            return;

        SetMainInteractive(false);
        PreferencesPane.Open(returnFocus ?? SettingsButton, _reduceMotion, _text.Get);
        selectCategory();
    }
}
