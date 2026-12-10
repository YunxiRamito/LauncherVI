using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// Everything a plugin asks the window to do rather than ask a service: a notice, the
/// clipboard, a native dialog, installing or removing a theme pack.
///
/// The dialogs and the clipboard are marshalled here because WinUI requires the UI thread for
/// both; a plugin may call them from its own worker and simply await the result.
/// </summary>
public sealed partial class MainWindow
{
    void IPluginHostBridge.CopyText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        try
        {
            CopyToClipboard(text);
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"写剪贴板失败：{error.Message}");
        }
    }

    async Task<ThemePackInfo?> IPluginHostBridge.InstallThemePackAsync(string archivePath)
    {
        try
        {
            if (_themePackStore is null)
                _themePackStore = new LauncherThemePackStore();
            LauncherThemePack installed = await _themePackStore.InstallArchiveAsync(archivePath, _lifetime.Token);
            RefreshInstalledThemePacks();
            return ToThemePackInfo(installed);
        }
        catch (Exception error) when (error is LauncherThemePackStoreException or IOException
                                          or UnauthorizedAccessException or InvalidDataException
                                          or InvalidOperationException)
        {
            LauncherLog.Write("plugins", $"插件安装主题包失败：{error.Message}");
            return null;
        }
    }

    bool IPluginHostBridge.UninstallThemePack(string themePackId)
    {
        var store = _themePackStore;
        if (store is null || string.IsNullOrWhiteSpace(themePackId))
            return false;

        try
        {
            bool wasActive = string.Equals(_appearance.ActiveThemePackId, themePackId, StringComparison.OrdinalIgnoreCase);
            if (!store.Uninstall(themePackId))
                return false;

            if (wasActive)
            {
                _appearance = _appearance with
                {
                    ActiveThemePackId = null,
                    UseLauncherIntro = false,
                    UseThemeColorOverride = false,
                    UseGameLoadingScreen = false,
                };
                _ = LauncherAppearanceFile.Save(_appearance);
            }

            RefreshInstalledThemePacks();
            ApplyAppearance();
            // 卸掉的正是当前包时这里已经变成「无主题」：那条 launcher 渲染器得跟着收掉。
            RequestLauncherThemeRendererSync("插件卸载主题包");
            return true;
        }
        catch (Exception error) when (error is LauncherThemePackStoreException or IOException
                                          or UnauthorizedAccessException or InvalidDataException)
        {
            LauncherLog.Write("plugins", $"插件卸载主题包失败：{error.Message}");
            return false;
        }
    }

    Task<string?> IPluginHostBridge.PickPathAsync(PluginPathRequest request)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Pick()
        {
            try
            {
                nint owner = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
                completion.SetResult(LauncherPluginFileDialog.Show(
                    owner, request.Kind, request.Title, request.SuggestedFileName, request.Patterns));
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }

        if (DispatcherQueue.HasThreadAccess)
            Pick();
        else if (!DispatcherQueue.TryEnqueue(Pick))
            completion.SetResult(null);

        return completion.Task;
    }

    private static ThemePackInfo ToThemePackInfo(LauncherThemePack pack) => new()
    {
        Id = pack.Id,
        Name = pack.DisplayName,
        Author = string.Empty,
        Version = string.Empty,
        AccentHex = pack.DanmakuAccent ?? string.Empty,
    };
}
