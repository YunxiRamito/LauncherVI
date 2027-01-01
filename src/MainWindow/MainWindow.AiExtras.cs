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
        if (_closed || !DispatcherQueue.HasThreadAccess || ShaderCacheInUse()) return null;
        var settings = _settingsSession.Current;
        return ManagedExtraRequest.Select(SelectedRepository, CustomRepositoryId, settings.Ui.SelectedRepo,
            RepositoryPickerPanel.SelectedRepo, RepositoryPickerPanel.SelectedVersion,
            ActiveRepositoryCatalog?.ContentHash, Environment.GetEnvironmentVariable(RepositoryDownloader.CatalogUrlVariable),
            repo => settings.FindInstalled(repo), VersionFor, BuildContractContext);
    }

    private async Task<string> ConfirmAiExtraInstallAsync(string repo, string build, string extraId,
        Func<bool> canProceed, CancellationToken token)
    {
        if (!DispatcherQueue.HasThreadAccess || _closed || token.IsCancellationRequested || !canProceed())
            return "cancelled";
        var settings = _settingsSession.Current;
        bool Current() => !_closed && !_exitRequested && settings == _settingsSession.Current && canProceed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _modules.AI.Token,
            _modules.Repository.Token, _modules.GameLaunch.Token);
        return await _extraChoices.InstallManagedAsync(_portOperation, settings, ActiveRepositoryCatalog,
            repo, build, extraId, ShaderCacheInUse, Current, SelectedAiExtra, AskAiExtraAsync,
            () => ShowLauncherNotice("extras.quota", _text.Get("aiExtraInstallTitle"),
                LauncherConnectionText.Get(_text.Language, "quotaRefused")), linked.Token);
    }

    private async Task<bool> AskAiExtraAsync(ManagedExtraPlan plan, Func<bool> current, CancellationToken token)
    {
        if (Root.XamlRoot is not { } root) return false;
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
        dialog.Opened += (_, _) => { if (!current()) Dismiss(); };
        using (token.Register(() => dispatcher.TryEnqueue(Dismiss)))
        {
            if (await LauncherDialog.ShowSerializedAsync(dialog, "ai") != ContentDialogResult.Primary ||
                token.IsCancellationRequested || _closed || !current()) return false;
        }
        return true;
    }
}
