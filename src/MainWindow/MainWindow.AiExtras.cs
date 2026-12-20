using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // No local paths or download addresses leave the launcher. Only advertise a
    // component of the selected, installed build from the online catalog.
    private IReadOnlyList<(string Repo, string Build, string ExtraId)> ListAiInstallableExtras()
    {
        var plan = SelectedAiExtra();
        return plan is null ? [] : [(plan.Repo, plan.Version, plan.ExtraId)];
    }

    private ManagedExtraPlan? SelectedAiExtra()
    {
        if (_closed || !DispatcherQueue.HasThreadAccess || ShaderCacheInUse() ||
            SelectedRepository is not { Length: > 0 } repo || repo == CustomRepositoryId ||
            ActiveRepositoryCatalog?.ContentHash is not { Length: 64 } ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(RepositoryDownloader.CatalogUrlVariable)))
            return null;
        var settings = LauncherRuntime.Settings;
        if (settings.Ui.SelectedRepo != repo || RepositoryPickerPanel.SelectedRepo != repo ||
            settings.FindInstalled(repo) is not { } installed ||
            installed.Repo != repo || installed.Version != RepositoryPickerPanel.SelectedVersion ||
            VersionFor(repo, installed.Version) is not { Retired: false } version)
            return null;
        return ManagedExtraInstaller.Plan(installed, version, BuildContractContext(installed, version), "mingw-runtime");
    }

    private async Task<string> ConfirmAiExtraInstallAsync(string repo, string build, string extraId,
        Func<bool> canProceed, CancellationToken token)
    {
        if (!DispatcherQueue.HasThreadAccess || _closed || token.IsCancellationRequested || !canProceed())
            return "cancelled";
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null || ShaderCacheInUse()) return "busy";
        var settings = LauncherRuntime.Settings;
        var plan = SelectedAiExtra();
        if (plan is null || (plan.Repo, plan.Version, plan.ExtraId) != (repo, build, extraId))
            return "target_changed";

        ManagedExtraPlan? Current() =>
            !_closed && !token.IsCancellationRequested && canProceed() && settings == LauncherRuntime.Settings
                ? SelectedAiExtra() : null;

        // Pin the selected executable against replacement while its hash is verified,
        // during the dialog and until the last DLL is committed or rolled back.
        if (settings.FindInstalled(repo) is not { } port ||
            !LauncherPaths.TryResolveFileInside(settings.EffectivePortsDir, Path.Combine(plan.Target, port.Exe),
                out string executable)) return "target_changed";
        using var pin = File.OpenRead(executable);
        var local = await LauncherRepositoryInstall.FindVerifiedLocalAsync(
            ActiveRepositoryCatalog, settings, repo, build, token);
        if (local is null || !string.Equals(local.Directory, plan.Target, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(local.FileName, port.Exe, StringComparison.OrdinalIgnoreCase) ||
            Current()?.Identity != plan.Identity)
            return "target_changed";

        if (Root.XamlRoot is not { } root) return "cancelled";
        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string body = string.Format(CultureInfo.CurrentCulture, _text.Get("aiExtraInstallConfirm"),
            plan.Repo, plan.Version, plan.Target, string.Join("\n", plan.Files),
            LauncherPaths.FormatBytes(plan.Manifest.Sum(entry => (long)entry.File.SizeBytes)));
        var dialog = LauncherDialog.Create(root, theme, _text.Get("aiExtraInstallTitle"),
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: _text.Get("updateInstall"), closeButtonText: _text.Get("cancel"),
            defaultButton: ContentDialogButton.Close);
        var dispatcher = DispatcherQueue;
        void Dismiss()
        {
            try { dialog.Hide(); }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        dialog.Opened += (_, _) => { if (Current()?.Identity != plan.Identity) Dismiss(); };
        using (token.Register(() => dispatcher.TryEnqueue(Dismiss)))
        {
            if (await LauncherDialog.ShowSerializedAsync(dialog, "ai") != ContentDialogResult.Primary ||
                token.IsCancellationRequested || _closed || !canProceed()) return "cancelled";
        }
        var result = await ManagedExtraInstaller.InstallAsync(plan, Current, token);
        if (result == ManagedExtraResult.Changed) return "target_changed";
        if (result == ManagedExtraResult.MirrorQuota)
        {
            if (!_closed)
                ShowLauncherNotice("extras.quota", _text.Get("aiExtraInstallTitle"),
                    LauncherConnectionText.Get(_text.Language, "quotaRefused"));
            return "install_failed";
        }
        if (result == ManagedExtraResult.Failed) return "install_failed";
        // A later settings I/O error must not turn a committed repair into a second install.
        if (!_closed && settings == LauncherRuntime.Settings && SelectedAiExtra()?.Identity == plan.Identity &&
            ExtraState(settings, repo, extraId) != plan.InstalledState)
        {
            try { MarkExtraState(settings, repo, extraId, plan.InstalledState); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("ai", "install_extra: state_save_failed");
            }
        }
        return result == ManagedExtraResult.AlreadyInstalled ? "unchanged" : "completed";
    }
}
