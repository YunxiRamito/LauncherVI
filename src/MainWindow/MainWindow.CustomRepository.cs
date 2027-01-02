using System.IO;
using System.Collections.Generic;
using System.Linq;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private const string CustomRepositoryId = LauncherLocalRepository.Id;
    private bool _customRepositoryDialogOpen;


    private async Task ConfigureCustomRepositoryAsync()
    {
        if (_closed || _customRepositoryDialogOpen || _launchInFlight || Root.XamlRoot is not { } root)
            return;

        var ui = _settingsSession.Current.Ui;
        var baseline = new CustomRepositoryBaseline(ui);
        string path = ui.CustomRepositoryExecutable;
        string gameDir = _settingsSession.Current.GameDir;
        var environment = ui.CustomRepositoryEnvironment is { } storedEnvironment
            ? new Dictionary<string, string>(storedEnvironment, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? verifiedRepo = null;
        bool busy = false;
        bool executableFound = false;
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var modes = new RadioButtons
        {
            ItemsSource = new[] { _text.Get("customRepositoryAddressMode"), _text.Get("customRepositoryLocalMode") },
            SelectedIndex = ui.SelectedRepo == CustomRepositoryId ? 1 : 0,
        };
        AutomationProperties.SetAutomationId(modes, "CustomRepositoryMode");
        var address = new TextBox
        {
            Header = _text.Get("customRepositoryAddressMode"),
            PlaceholderText = "https://github.com/owner/repo",
            Text = ui.SelectedRepo == CustomRepositoryId ? string.Empty : ui.SelectedRepo,
            MaxLength = 512,
        };
        AutomationProperties.SetAutomationId(address, "CustomRepositoryAddress");
        var gamePath = new TextBox
        {
            Header = _text.Get("customRepositoryGamePath"),
            Text = gameDir.Length > 0 ? gameDir : _text.Get("customRepositoryGamePathUnset"),
            IsReadOnly = true,
        };
        AutomationProperties.SetAutomationId(gamePath, "CustomRepositoryGamePath");
        var gameHint = LauncherDialog.Text(_text.Get("customRepositoryGamePathHint"), theme);
        var gameDirLink = new HyperlinkButton
        {
            Content = _text.Get("customRepositoryGamePathOpen"),
            Padding = new Thickness(0),
        };
        AutomationProperties.SetAutomationId(gameDirLink, "CustomRepositoryOpenGameDirectory");
        var file = new TextBox { Header = _text.Get("customRepositoryExecutable"), Text = path, IsReadOnly = true };
        AutomationProperties.SetAutomationId(file, "CustomRepositoryExecutable");
        var browse = new Button { Content = _text.Get("customRepositoryChoose") };
        AutomationProperties.SetAutomationId(browse, "CustomRepositoryBrowse");
        var argumentEditor = RepositoryOptionDialog.CreateLocalArgumentsEditor(_text, theme,
            ui.CustomRepositoryArguments, out var arguments,
            ui.CustomRepositoryPassLaunchParams, out var passLaunchParams, path, out var setArgumentTarget);
        var environmentBox = new TextBox
        {
            Header = _text.Get("customRepositoryEnvironment"),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 48,
            MaxHeight = 110,
        };
        AutomationProperties.SetAutomationId(environmentBox, "CustomRepositoryEnvironment");
        var status = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        AutomationProperties.SetAutomationId(status, "CustomRepositoryStatus");
        var detect = new Button
        {
            Content = _text.Get("customRepositoryDetectArguments"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(detect, "CustomRepositoryDetectArguments");
        var detectScript = new Button
        {
            Content = _text.Get("customRepositoryDetectScript"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(detectScript, "CustomRepositoryDetectScript");
        ToolTipService.SetToolTip(detectScript, _text.Get("customRepositoryDetectScriptHint"));
        var detectRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { detect, detectScript },
        };
        argumentEditor.Children.Insert(1, detectRow);
        var localControls = new StackPanel
        {
            Spacing = 8,
            Children = { gamePath, gameHint, gameDirLink, file, browse, argumentEditor, environmentBox },
        };
        var info = LauncherDialog.Text(string.Empty, theme);
        var content = new StackPanel { Spacing = 12, Children = { modes, info, address, localControls, status } };
        var dialog = LauncherDialog.Create(root, theme, _text.Get("customRepository"), LauncherDialog.Scroll(content),
            primaryButtonText: _text.Get("customRepositoryUse"),
            secondaryButtonText: path.Length > 0 ? _text.Get("customRepositoryRemove") : null,
            closeButtonText: _text.Get("cancel"), defaultButton: ContentDialogButton.None);

        bool IsLocal() => modes.SelectedIndex == 1;
        void Refresh()
        {
            bool local = IsLocal();
            address.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
            localControls.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            gamePath.Text = gameDir.Length > 0 ? gameDir : _text.Get("customRepositoryGamePathUnset");
            info.Text = _text.Get(local ? "customRepositoryHelp" : "customRepositoryAddressHelp");
            bool hasExecutable = local && executableFound;
            bool wing = LauncherLocalRepository.IsWingVIn(path);
            setArgumentTarget(path);
            gameHint.Text = _text.Get(wing ? "wingVInGamePathHint" : "customRepositoryGamePathHint");
            arguments.IsEnabled = !busy && hasExecutable;
            passLaunchParams.IsEnabled = !busy && hasExecutable;
            detect.IsEnabled = !busy && hasExecutable && !wing;
            environmentBox.Text = string.Join("\r\n", environment
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}={pair.Value}"));
            environmentBox.Visibility = environment.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = !busy && (local ? hasExecutable : address.Text.Trim().Length > 0);
        }
        void ShowStatus(string key) => SetStatus(_text.Get(key), InfoBarSeverity.Warning);
        void SetStatus(string message, InfoBarSeverity severity)
        {
            status.Message = message;
            status.Severity = severity;
            status.IsOpen = true;
        }
        void SetBusy(bool value)
        {
            busy = value;
            modes.IsEnabled = address.IsEnabled = browse.IsEnabled = !value;
            detectScript.IsEnabled = !value;
            dialog.IsSecondaryButtonEnabled = !value;
            Refresh();
        }
        modes.SelectionChanged += (_, _) =>
        {
            status.IsOpen = false;
            Refresh();
        };
        address.TextChanged += (_, _) =>
        {
            status.IsOpen = false;
            Refresh();
        };
        var token = _modules.Repository.Token;
        detect.Click += (_, _) => _ = _modules.Repository.RunAsync("repository.arguments", async () =>
        {
            if (busy || _closed) return;
            var selected = path;
            try
            {
                SetBusy(true);
                var found = await LauncherLocalRepository.DetectAsync(selected, token);
                if (_closed || token.IsCancellationRequested || path != selected) return;
                if (found is not { } result)
                {
                    ShowStatus("customRepositoryDetectMissing");
                    return;
                }
                arguments.Text = string.Join("\r\n", result.Arguments);
                SetStatus(string.Format(_text.Get("customRepositoryDetectDoneFormat"),
                    Path.GetFileName(result.Source)), InfoBarSeverity.Success);
            }
            finally { if (!_closed) SetBusy(false); }
        });
        detectScript.Click += (_, _) => _ = _modules.Repository.RunAsync("repository.script", async () =>
        {
            if (busy) return;
            try
            {
                SetBusy(true);
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add(".cmd");
                picker.FileTypeFilter.Add(".bat");
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                var script = await picker.PickSingleFileAsync();
                if (_closed || script is null)
                    return;
                var game = _gamePaths.GameExePath();
                var parsed = await LauncherLocalRepository.ReadScriptAsync(script.Path, game, token);
                if (_closed || token.IsCancellationRequested || game != _gamePaths.GameExePath()) return;
                if (!parsed.Valid)
                {
                    SetStatus(string.Format(_text.Get("customRepositoryDetectScriptFailed"), parsed.Error), InfoBarSeverity.Warning);
                    return;
                }
                executableFound = await CustomRepositoryLookup.ExistsAsync(parsed.Path, token);
                if (_closed || token.IsCancellationRequested) return;
                path = file.Text = parsed.Path;
                arguments.Text = string.Join("\r\n", parsed.Arguments);
                environment = parsed.Environment;
                SetStatus(string.Format(_text.Get("customRepositoryDetectScriptDoneFormat"),
                    Path.GetFileName(script.Path), environment.Count), InfoBarSeverity.Success);
                Refresh();
            }
            finally { if (!_closed) SetBusy(false); }
        });

        async Task PickLocalAsync()
        {
            if (busy)
                return;
            status.IsOpen = false;
            try
            {
                SetBusy(true);
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                var picker = new FileOpenPicker { FileTypeFilter = { ".exe" } };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                if (await picker.PickSingleFileAsync() is not { } selected || _closed)
                    return;
                if (LauncherExe.IsXboxTitle(selected.Path))
                {
                    ShowStatus("launchXboxTitleAsPort");
                    return;
                }
                if (!await CustomRepositoryLookup.ExistsAsync(selected.Path, token))
                {
                    ShowStatus("customRepositoryMissing");
                    return;
                }
                if (_closed || token.IsCancellationRequested) return;
                executableFound = true;
                path = file.Text = selected.Path;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                                 or System.Runtime.InteropServices.COMException)
            {
                ShowStatus("customRepositoryMissing");
            }
            finally
            {
                SetBusy(false);
            }
        }
        browse.Click += (_, _) => _ = _modules.Repository.RunAsync("repository.pick-local", PickLocalAsync);
        gameDirLink.Click += (_, _) =>
        {
            dialog.Hide();
            OpenSettingsCategory(PreferencesPane.SelectGameDirectoryCategory);
        };
        dialog.Closing += (_, args) => args.Cancel = busy;
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            if (busy || _closed) return;
            _ = _modules.Repository.RunAsync("repository.verify", async () =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    SetBusy(true);
                    if (IsLocal())
                    {
                        executableFound = await CustomRepositoryLookup.ExistsAsync(path, token);
                        if (_closed || token.IsCancellationRequested) return;
                        args.Cancel = !executableFound;
                        if (args.Cancel) ShowStatus("customRepositoryMissing");
                        return;
                    }
                    string repo = CustomRepositoryLookup.Normalize(address.Text, GithubApi.IsValidRepo);
                    if (repo.Length == 0)
                    {
                        ShowStatus("customRepositoryAddressHelp");
                        return;
                    }
                    verifiedRepo = await CustomRepositoryLookup.VerifyAsync(_repositories.Catalog, repo,
                        _modules.Repository.Token, _repositories.FetchCatalog);
                    if (_closed) return;
                    if (verifiedRepo is null) ShowStatus("customRepositoryNotFound");
                    else args.Cancel = false;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                                     or OperationCanceledException or UnauthorizedAccessException)
                {
                    if (!_closed) ShowStatus("customRepositoryCatalogUnavailable");
                }
                finally
                {
                    try { SetBusy(false); }
                    finally { deferral.Complete(); }
                }
            });
        };
        Refresh();

        _customRepositoryDialogOpen = true;
        SetMainInteractive(false);
        try
        {
            if (path.Length > 0)
            {
                executableFound = await CustomRepositoryLookup.ExistsAsync(path, token);
                if (_closed || token.IsCancellationRequested) return;
                Refresh();
            }
            var result = await LauncherDialog.ShowSerializedAsync(dialog, "repository");
            if (_closed || token.IsCancellationRequested || result == ContentDialogResult.None) return;
            bool useLocal = result == ContentDialogResult.Primary && IsLocal();
            if (useLocal && !await CustomRepositoryLookup.ExistsAsync(path, token)) return;
            if (_closed || token.IsCancellationRequested) return;
            var current = _settingsSession.Current.Ui;
            if (CustomRepositoryLookup.Choose(current.SelectedRepo, current.SelectedVersion,
                result == ContentDialogResult.Secondary, useLocal ? path : null,
                verifiedRepo, _repositories.Current) is not { } choice) return;
            var (repo, version, executable) = choice;
            bool local = !string.IsNullOrEmpty(executable);
            bool selectionChanged = repo != current.SelectedRepo || version != current.SelectedVersion;
            if (!_launchWrites.SaveCustomRepository(baseline, repo, version, executable,
                local ? LauncherLocalRepository.ParseArguments(arguments.Text) : [],
                local && passLaunchParams.IsChecked == true, local ? environment : []))
            {
                ShowLauncherNotice("repository.save", _text.Get("customRepository"),
                    GameText("未能保存，请重新加载设置后重试。", "未能儲存，請重新載入設定後重試。",
                        "Could not save. Reload settings and retry.", "保存できませんでした。設定を再読み込みして再試行してください。"));
                return;
            }
            if (repo.Length == 0) RepositoryPickerPanel.ClearSelection();
            else RepositoryPickerPanel.AdoptSelection(repo, version);
            RefreshSelectionAfterCatalog();
            if (selectionChanged)
            {
                _repositoryChanged.Publish(repo);
            }
        }
        finally
        {
            _customRepositoryDialogOpen = false;
            if (!_closed)
            {
                SetMainInteractive(true);
                RepositoryPicker.FocusTargetButton.Focus(FocusState.Programmatic);
            }
        }
    }

    private Task LaunchCustomRepositoryAsync(bool fromButton, IDisposable operation, int generation)
    {
        var dispatcher = DispatcherQueue;
        string version = RepositoryPickerPanel.SelectedVersion;
        var launch = new CustomLaunchCoordinator(_preparation, _modules.GameLaunch, _gamePreflight,
            () => _settingsSession.Current, _gamePaths.GameExePath,
            () => CanContinueGameExit(generation) && !RequiredUpdateBlocking &&
                SelectedRepository == CustomRepositoryId && RepositoryPickerPanel.SelectedVersion == version);
        return launch.RunAsync(
            configure: ConfigureCustomRepositoryAsync,
            expand: fromButton, expandButton: ExpandLaunchButton,
            showLoading: () => _modules.Theme.RunAsync("custom.loading", () => BeginGameLaunchLoadingAsync()),
            started: () => StartStage(_text.Get("launchStarting")), paint: AwaitLaunchPaintAsync,
            dismiss: () => ReturnFromLaunchLoadingAsync(),
            chooseMode: ChooseLarpModeAsync,
            prepareHeap: (plan, gpu, token) => PrepareLarpShaderHeapAsync(plan.Exe, plan.Args, plan.Workdir, token),
            clean: token => CleanMemoryBeforeGameAsync(token),
            begin: (plan, token) => BeginPluginLaunchAsync(plan, CustomRepositoryId, string.Empty,
                note => LauncherLog.Write("plugins", note), token: token),
            progress: () =>
            {
                int stage = _stageGeneration;
                var progress = new GameStartupProgress(ShaderBandEnd, TimeProvider.System);
                return line => ApplyGameStartupLine(line, stage, progress);
            },
            safeMode: run => dispatcher.TryEnqueue(() => ConfirmGameSafeMode(run)),
            updateStop: UpdateForceStopButton,
            release: (attempt, code) => ReleaseGameProcess(attempt, code),
            hint: key => SetLaunchHint(_text.Get(key)),
            error: (title, detail) => ShowErrorDialogAsync(_text.Get(title), detail),
            text: _text.Get,
            report: failure => _operationReports.ReportLaunchFailure(failure.Stage, null, failure.Error, failure.Code,
                CustomRepositoryId, failure.Stage == "launch-executable" ? "XboxTitle" : "Custom", failure.Seconds),
            watch: (attempt, plan, output, gpu, cloud) => WatchGameExitAsync(attempt, plan, CustomRepositoryId, output, gpu, cloud: cloud),
            ensureWatcher: attempt => EnsureStartupWatcher(attempt),
            restore: () => FinishLaunchUiAsync(generation, CustomRepositoryId),
            repo: CustomRepositoryId, operation: operation, prepareCloud: _cloud.PrepareAsync);
    }
}
