using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _clearingShaders;

    private bool ShaderCacheInUse() => _launchInFlight || _inlineLaunchLoading ||
        LauncherProcess.IsRunningNoPump(_gameProcess) || LauncherRuntime.Jobs.Active().Count != 0;

    private async Task<string> ClearShadersAsync()
    {
        if (_closed || _clearingShaders || ShaderCacheInUse())
            return _text.Get("shaderCleanupBusy");
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo))
            return _text.Get("precompileNoRepo");
        if (repo == LauncherLocalRepository.Id)
            return _text.Get("precompileLocalUnsupported");

        _clearingShaders = true;
        try
        {
            PreferencesPane.SetShaderCleanupBusy(true);
            string directory = LauncherPrecompile.PortCacheDir(settings, repo);
            if (!Path.IsPathFullyQualified(directory))
                return _text.Get("shaderCleanupUnsafe");
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            bool larp = LauncherPipelineWarmup.IsLarpRepo(repo);
            string version = LauncherPrecompile.InstalledVersionOf(settings, repo);
            string scope = settings.Precompile.CacheMode == "perPort"
                ? (version.Length == 0 ? repo : repo + " · " + version)
                : repo + " · " + _text.Get("shaderCleanupShared");
            var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
            var dialog = LauncherDialog.Create(Root.XamlRoot, theme, _text.Get("precompileClearCache"),
                LauncherDialog.Text($"{scope}\n{path}\n\n{_text.Get("shaderCleanupConfirm")}", theme),
                primaryButtonText: _text.Get("precompileClearCache"), closeButtonText: _text.Get("cancel"),
                defaultButton: ContentDialogButton.Close);
            if (await LauncherDialog.ShowSerializedAsync(dialog, "precompile") != ContentDialogResult.Primary || _closed)
                return string.Empty;
            if (ShaderCacheInUse() || settings != LauncherRuntime.Settings || repo != settings.Ui.SelectedRepo ||
                directory != LauncherPrecompile.PortCacheDir(settings, repo))
                return _text.Get("shaderCleanupBusy");

            var marks = settings.Precompile;
            var affected = marks.Compiled.Keys.Union(marks.PipelineWarm.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(key => string.Equals(path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                    LauncherPrecompile.PortCacheDir(settings, key))), StringComparison.OrdinalIgnoreCase)).ToArray();
            string[] protect = [LauncherPaths.DataDir, AppContext.BaseDirectory, settings.GameDir,
                settings.EffectivePortsDir, LauncherPaths.SaveBackupDir, LauncherSaves.ResolveSavesDirFor(settings, repo),
                .. settings.Installed.Values.Select(port => port.PortDir)];
            var result = await Task.Run(() => LauncherShaderCleanup.Clear(directory, larp, protect));
            // A partial cleanup also invalidates the previous success marks. Keep capability records.
            foreach (string key in affected)
            {
                marks.Compiled.Remove(key);
                marks.PipelineWarm.Remove(key);
            }
            bool saved = affected.Length == 0 || LauncherSettingsStore.Save(settings);
            LauncherLog.Write("precompile", $"{repo}: shader cleanup files={result.Files} bytes={result.Bytes} failed={result.Failed}");
            if (!saved)
                return _text.Get("shaderCleanupSaveFailed");
            if (result.Failed != 0)
                return string.Format(_text.Get("shaderCleanupPartial"), result.Failed);
            return result.Files == 0 ? _text.Get("shaderCleanupEmpty")
                : string.Format(_text.Get("shaderCleanupDone"), result.Files, LauncherPaths.FormatBytes(result.Bytes));
        }
        catch (Exception error)
        {
            LauncherLog.Write("precompile", $"{repo}: shader cleanup failed: {error.Message}");
            return error is InvalidOperationException or ArgumentException or NotSupportedException
                ? _text.Get("shaderCleanupUnsafe") : error.Message;
        }
        finally
        {
            _clearingShaders = false;
            if (!_closed)
            {
                PreferencesPane.SetShaderCleanupBusy(false);
                UpdateLaunchAvailability();
            }
        }
    }
}
