using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace LauncherVI;

/// <summary>
/// 本地目录扫描与手动纳管（Issue #1）：
/// 支持扫描部署目录（<c>ports/</c>）内未登记的子目录，或直接选择本机任意目录，
/// 按主程序 EXE SHA-256 自动匹配官方仓库与版本，并允许用户手动修正后纳管登记。
/// </summary>
public sealed partial class RepositoryManagePane
{
    private bool _adoptDialogOpen;

    private async void ImportLocal_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _uninstallDialogOpen || _adoptDialogOpen || XamlRoot is not { } root)
            return;

        _adoptDialogOpen = true;
        try
        {
            await ShowAdoptDialogAsync(root);
        }
        finally
        {
            _adoptDialogOpen = false;
        }
    }

    private async Task ShowAdoptDialogAsync(XamlRoot root)
    {
        var theme = DialogTheme();
        var catalog = _catalog ?? LauncherRuntime.RepositoryCatalog;
        var settings = LauncherRuntime.Settings;

        var repoOptions = (catalog?.Repositories ?? [])
            .OrderBy(r => r.Repo, StringComparer.OrdinalIgnoreCase)
            .Select(r => (r.Repo, Label: r.Repo))
            .ToList();

        var candidates = new List<LocalPortCandidate>();
        LocalPortCandidate? activeCandidate = null;
        bool busy = false;

        var scanButton = new Button
        {
            Content = _loc("repoAdoptScanPorts"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var browseButton = new Button
        {
            Content = _loc("repoAdoptPickFolder"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var topActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        topActions.Children.Add(scanButton);
        topActions.Children.Add(browseButton);

        var statusText = new TextBlock
        {
            Text = _loc("repoAdoptInitialHint"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(theme.Muted),
        };

        var candidateBox = new ComboBox
        {
            Header = _loc("repoAdoptFoundFolders"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };

        var dirText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(theme.Muted),
            Visibility = Visibility.Collapsed,
        };

        var matchBanner = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(theme.Accent),
            Visibility = Visibility.Collapsed,
        };

        var repoBox = new ComboBox
        {
            Header = _loc("repoAdoptRepoLabel"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEditable = true,
            PlaceholderText = _loc("repoAdoptRepoPlaceholder"),
            Visibility = Visibility.Collapsed,
        };
        foreach (var item in repoOptions)
            repoBox.Items.Add(item.Repo);

        var versionBox = new TextBox
        {
            Header = _loc("repoAdoptVersionLabel"),
            PlaceholderText = _loc("repoAdoptVersionPlaceholder"),
            Visibility = Visibility.Collapsed,
        };

        var exeBox = new ComboBox
        {
            Header = _loc("repoAdoptExeLabel"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };

        var noteText = new TextBlock
        {
            Text = _loc("repoAdoptPolicyNote"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(theme.Muted),
        };

        var body = new StackPanel { Spacing = 10, MinWidth = 420 };
        body.Children.Add(topActions);
        body.Children.Add(statusText);
        body.Children.Add(candidateBox);
        body.Children.Add(dirText);
        body.Children.Add(matchBanner);
        body.Children.Add(repoBox);
        body.Children.Add(versionBox);
        body.Children.Add(exeBox);
        body.Children.Add(noteText);

        var dialog = LauncherDialog.Create(
            root,
            theme,
            _loc("repoAdoptTitle"),
            LauncherDialog.Scroll(body, 420),
            primaryButtonText: _loc("repoAdoptConfirm"),
            closeButtonText: _loc("cancel"));
        dialog.IsPrimaryButtonEnabled = false;

        string SelectedRepo() =>
            (repoBox.SelectedItem as string ?? repoBox.Text ?? string.Empty).Trim();

        string SelectedExe() =>
            (exeBox.SelectedItem as string ?? string.Empty).Trim();

        void UpdatePrimaryEnabled()
        {
            dialog.IsPrimaryButtonEnabled = !busy
                && activeCandidate is not null
                && SelectedRepo().Length > 0
                && SelectedExe().Length > 0;
        }

        void ApplyCandidate(LocalPortCandidate? candidate)
        {
            activeCandidate = candidate;
            bool has = candidate is not null;
            dirText.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            matchBanner.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            repoBox.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            versionBox.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            exeBox.Visibility = has ? Visibility.Visible : Visibility.Collapsed;

            if (candidate is null)
            {
                UpdatePrimaryEnabled();
                return;
            }

            dirText.Text = string.Format(CultureInfo.CurrentCulture, _loc("repoAdoptDirFormat"), candidate.Directory);
            if (candidate.Match is { } match)
            {
                matchBanner.Foreground = new SolidColorBrush(theme.Accent);
                matchBanner.Text = string.Format(CultureInfo.CurrentCulture,
                    _loc("repoAdoptHashMatched"), match.Repo, match.VersionDisplay);
            }
            else if (candidate.SuggestedRepo.Length > 0)
            {
                matchBanner.Foreground = new SolidColorBrush(theme.Muted);
                matchBanner.Text = string.Format(CultureInfo.CurrentCulture,
                    _loc("repoAdoptFolderGuessed"), candidate.SuggestedRepo);
            }
            else
            {
                matchBanner.Foreground = new SolidColorBrush(theme.Muted);
                matchBanner.Text = _loc("repoAdoptNoHashMatch");
            }

            if (candidate.SuggestedRepo.Length > 0)
            {
                int idx = repoOptions.FindIndex(r => string.Equals(r.Repo, candidate.SuggestedRepo, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                    repoBox.SelectedIndex = idx;
                else
                {
                    repoBox.SelectedIndex = -1;
                    repoBox.Text = candidate.SuggestedRepo;
                }
            }
            else
            {
                repoBox.SelectedIndex = -1;
                repoBox.Text = string.Empty;
            }

            versionBox.Text = candidate.SuggestedVersion;

            var exes = LauncherPortAdoption.ListExecutables(candidate.Directory);
            exeBox.Items.Clear();
            foreach (string rel in exes)
                exeBox.Items.Add(rel);
            int exeIdx = exes.ToList().FindIndex(e => string.Equals(e, candidate.RelativeExe, StringComparison.OrdinalIgnoreCase));
            exeBox.SelectedIndex = exeIdx >= 0 ? exeIdx : (exes.Count > 0 ? 0 : -1);

            UpdatePrimaryEnabled();
        }

        async Task RunScanAsync()
        {
            if (busy) return;
            busy = true;
            scanButton.IsEnabled = false;
            browseButton.IsEnabled = false;
            statusText.Text = _loc("repoAdoptScanning");
            UpdatePrimaryEnabled();
            try
            {
                var found = await Task.Run(() => LauncherPortAdoption.ScanUnregisteredPorts(
                    settings.EffectivePortsDir,
                    catalog,
                    LauncherInstalledBuilds.Load(),
                    settings.Installed)).ConfigureAwait(true);

                candidates.Clear();
                candidates.AddRange(found);
                candidateBox.Items.Clear();

                if (candidates.Count == 0)
                {
                    candidateBox.Visibility = Visibility.Collapsed;
                    statusText.Text = _loc("repoAdoptScanEmpty");
                    ApplyCandidate(null);
                }
                else
                {
                    foreach (var c in candidates)
                    {
                        string tag = c.Match is { } m ? $"{m.Repo} · {m.VersionDisplay}" : Path.GetFileName(c.Directory);
                        candidateBox.Items.Add($"{tag}  ({c.RelativeExe})");
                    }
                    candidateBox.Visibility = Visibility.Visible;
                    candidateBox.SelectedIndex = 0;
                    statusText.Text = string.Format(CultureInfo.CurrentCulture, _loc("repoAdoptScanFound"), candidates.Count);
                    ApplyCandidate(candidates[0]);
                }
            }
            catch (Exception error)
            {
                statusText.Text = error.Message;
            }
            finally
            {
                busy = false;
                scanButton.IsEnabled = true;
                browseButton.IsEnabled = true;
                UpdatePrimaryEnabled();
            }
        }

        scanButton.Click += async (_, _) => await RunScanAsync();

        browseButton.Click += async (_, _) =>
        {
            if (busy) return;
            string? picked = await PickAdoptFolderAsync();
            if (string.IsNullOrWhiteSpace(picked))
                return;

            busy = true;
            scanButton.IsEnabled = false;
            browseButton.IsEnabled = false;
            statusText.Text = _loc("repoAdoptInspecting");
            UpdatePrimaryEnabled();
            try
            {
                var inspected = await Task.Run(() => LauncherPortAdoption.InspectDirectory(picked, catalog)).ConfigureAwait(true);
                if (inspected is null)
                {
                    statusText.Text = _loc("repoAdoptNoExeFound");
                    ApplyCandidate(null);
                }
                else
                {
                    candidateBox.Visibility = Visibility.Collapsed;
                    statusText.Text = _loc("repoAdoptFolderReady");
                    ApplyCandidate(inspected);
                }
            }
            finally
            {
                busy = false;
                scanButton.IsEnabled = true;
                browseButton.IsEnabled = true;
                UpdatePrimaryEnabled();
            }
        };

        candidateBox.SelectionChanged += (_, _) =>
        {
            if (candidateBox.SelectedIndex >= 0 && candidateBox.SelectedIndex < candidates.Count)
                ApplyCandidate(candidates[candidateBox.SelectedIndex]);
        };
        repoBox.SelectionChanged += (_, _) => UpdatePrimaryEnabled();
        repoBox.TextSubmitted += (_, _) => UpdatePrimaryEnabled();
        repoBox.LostFocus += (_, _) => UpdatePrimaryEnabled();
        exeBox.SelectionChanged += (_, _) => UpdatePrimaryEnabled();

        // Opening the dialog immediately scans ports/ once so users who dropped a port there see it right away.
        dialog.Opened += async (_, _) => await RunScanAsync();

        var result = await LauncherDialog.ShowSerializedAsync(dialog, "repository-adopt");
        if (result != ContentDialogResult.Primary || activeCandidate is null)
            return;

        string chosenRepo = SelectedRepo();
        string chosenVersion = versionBox.Text.Trim();
        string chosenExe = Path.Combine(activeCandidate.Directory, SelectedExe().Replace('/', Path.DirectorySeparatorChar));
        string? chosenBuildId = activeCandidate.Match is { } m &&
            string.Equals(m.Repo, chosenRepo, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.Version, chosenVersion, StringComparison.OrdinalIgnoreCase)
            ? m.BuildId
            : "adopt";

        var outcome = await Task.Run(() => LauncherPortAdoption.Adopt(
            chosenRepo,
            chosenVersion,
            activeCandidate.Directory,
            chosenExe,
            chosenBuildId,
            catalog,
            settings)).ConfigureAwait(true);

        if (!outcome.Ok)
        {
            var errDialog = LauncherDialog.Create(
                root,
                theme,
                _loc("repoAdoptTitle"),
                LauncherDialog.Scroll(LauncherDialog.Text(outcome.Error, theme)),
                closeButtonText: _loc("close"));
            await LauncherDialog.ShowSerializedAsync(errDialog, "repository-adopt-error");
            return;
        }

        LauncherLog.Write("repository",
            $"已纳管本地移植版：{outcome.Port!.Repo} v{outcome.Port.Version} ({outcome.Port.PortDir} -> {outcome.Port.Exe})");
        _focusRepo = outcome.Port.Repo;
        Reload();
        RepositoryStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static async Task<string?> PickAdoptFolderAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            nint handle = App.MainWindowHandle();
            if (handle != 0)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception error)
        {
            LauncherLog.Write("repository", $"打开纳管目录选择器失败：{error.Message}");
            return null;
        }
    }
}
