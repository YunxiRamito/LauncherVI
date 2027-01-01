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

    async Task<ThemePackInfo?> IPluginHostBridge.InstallThemePackAsync(string archivePath, CancellationToken token)
    {
        // Importing a validated native skin does not require WebView2.
        try
        {
            if (_closed || _modules.Stopping) return null;
            var installed = await ImportThemeAsync(archivePath, token);
            return installed == null || _closed || _modules.Stopping || token.IsCancellationRequested
                ? null : ToThemePackInfo(installed);
        }
        catch (Exception error) when (error is LauncherThemePackStoreException or IOException
                                          or UnauthorizedAccessException or InvalidDataException
                                          or InvalidOperationException)
        {
            LauncherLog.Write("plugins", $"插件安装主题包失败：{error.Message}");
            return null;
        }
    }

    async Task<bool> IPluginHostBridge.UninstallThemePackAsync(string id, CancellationToken token)
    {
        if (_closed || _modules.Stopping || SkinEditorOpen) return false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _modules.Theme.Token);
        try
        {
            var removed = await _themeCatalog.RemovePluginThemeAsync(id, PreferencesPane.IsThemeBusy, lifetime.Token);
            return removed != null && RefreshRemovedTheme(removed);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (Exception error) when (ThemeCatalogSession.IsStoreError(error) || error is InvalidDataException)
        {
            LauncherLog.Write("plugins", $"插件卸载主题包失败：{error.Message}");
            return false;
        }
    }

    private bool RefreshRemovedTheme(string id)
    {
        if (_closed || _modules.Stopping) return false;
        PreferencesPane.ForgetThemeInstall(id);
        _ = _modules.Theme.RunAsync("plugin-themes", () => UpdateThemeInventoryAsync(BeginThemeScan()));
        return true;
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
