using System.ComponentModel;
using System.Diagnostics;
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

    private static bool IsCustomExecutable(string path) => LauncherLocalRepository.IsExecutable(path);

    private static string NormalizeOfficialRepository(string input)
    {
        input = input.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
        {
            input = uri.AbsolutePath.Trim('/');
            if (input.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                input = input[..^4];
        }
        return GithubApi.IsValidRepo(input) ? input : string.Empty;
    }

    private async Task ConfigureCustomRepositoryAsync()
    {
        if (_closed || _customRepositoryDialogOpen || _launchInFlight || Root.XamlRoot is not { } root)
            return;

        var ui = LauncherRuntime.Settings.Ui;
        string path = ui.CustomRepositoryExecutable;
        string gameDir = LauncherRuntime.Settings.GameDir;
        var environment = ui.CustomRepositoryEnvironment is { } storedEnvironment
            ? new Dictionary<string, string>(storedEnvironment, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? verifiedRepo = null;
        bool busy = false;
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
            ui.CustomRepositoryPassLaunchParams, out var passLaunchParams);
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
        detect.Click += (_, _) =>
        {
            if (busy)
                return;
            if (!LauncherLocalRepository.TryDetectArguments(path, out var detected, out var source))
            {
                ShowStatus("customRepositoryDetectMissing");
                return;
            }
            arguments.Text = string.Join("\r\n", detected);
            status.Message = string.Format(_text.Get("customRepositoryDetectDoneFormat"), Path.GetFileName(source));
            status.Severity = InfoBarSeverity.Success;
            status.IsOpen = true;
        };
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
            bool hasExecutable = local && IsCustomExecutable(path);
            arguments.IsEnabled = !busy && hasExecutable;
            passLaunchParams.IsEnabled = !busy && hasExecutable;
            detect.IsEnabled = !busy && hasExecutable;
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
            detect.IsEnabled = !value && IsCustomExecutable(path);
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
        detectScript.Click += async (_, _) =>
        {
            if (busy)
                return;
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".cmd");
            picker.FileTypeFilter.Add(".bat");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var script = await picker.PickSingleFileAsync();
            if (script is null)
                return;
            if (!LauncherLocalRepository.TryReadBatchScript(script.Path, LauncherRuntime.GameExePath(),
                    out var scriptExecutable, out var scriptArguments, out var scriptEnvironment, out var scriptError))
            {
                SetStatus(string.Format(_text.Get("customRepositoryDetectScriptFailed"), scriptError), InfoBarSeverity.Warning);
                return;
            }
            path = file.Text = scriptExecutable;
            arguments.Text = string.Join("\r\n", scriptArguments);
            environment = scriptEnvironment;
            SetStatus(string.Format(_text.Get("customRepositoryDetectScriptDoneFormat"),
                Path.GetFileName(script.Path), environment.Count), InfoBarSeverity.Success);
            Refresh();
        };

        async Task PickLocalAsync()
        {
            if (busy)
                return;
            status.IsOpen = false;
            SetBusy(true);
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                var picker = new FileOpenPicker { FileTypeFilter = { ".exe" } };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                if (await picker.PickSingleFileAsync() is not { } selected)
                    return;
                if (LauncherExe.IsXboxTitle(selected.Path))
                {
                    ShowStatus("launchXboxTitleAsPort");
                    return;
                }
                if (!IsCustomExecutable(selected.Path))
                {
                    ShowStatus("customRepositoryMissing");
                    return;
                }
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
        browse.Click += async (_, _) => await PickLocalAsync();
        gameDirLink.Click += (_, _) =>
        {
            dialog.Hide();
            OpenSettingsCategory(PreferencesPane.SelectGameDirectoryCategory);
        };
        dialog.Closing += (_, args) => args.Cancel = busy;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (IsLocal())
            {
                if (!IsCustomExecutable(path))
                {
                    ShowStatus("customRepositoryMissing");
                    args.Cancel = true;
                }
                return;
            }
            string repo = NormalizeOfficialRepository(address.Text);
            if (repo.Length == 0)
            {
                args.Cancel = true;
                ShowStatus("customRepositoryAddressHelp");
                return;
            }
            var deferral = args.GetDeferral();
            SetBusy(true);
            try
            {
                var catalog = LauncherRuntime.RepositoryCatalog;
                if (catalog?.Find(repo) is null)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
                    catalog = await downloader.FetchCatalogAsync(timeout.Token);
                    LauncherRuntime.RepositoryCatalog = catalog;
                }
                verifiedRepo = catalog.Find(repo)?.Repo;
                args.Cancel = verifiedRepo is null;
                if (args.Cancel)
                    ShowStatus("customRepositoryNotFound");
                else
                    _repositoryCatalog = catalog;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                                 or OperationCanceledException or UnauthorizedAccessException)
            {
                args.Cancel = true;
                ShowStatus("customRepositoryCatalogUnavailable");
            }
            finally
            {
                SetBusy(false);
                deferral.Complete();
            }
        };
        Refresh();

        _customRepositoryDialogOpen = true;
        SetMainInteractive(false);
        try
        {
            var result = await LauncherDialog.ShowSerializedAsync(dialog, "repository");
            var current = LauncherRuntime.Settings.Ui;
            string repo = current.SelectedRepo, version = current.SelectedVersion;
            string? executable = null;
            if (result == ContentDialogResult.Primary && IsLocal() && IsCustomExecutable(path))
            {
                executable = path;
                (repo, version) = (CustomRepositoryId, string.Empty);
            }
            else if (result == ContentDialogResult.Primary && verifiedRepo is not null)
            {
                if (!string.Equals(repo, verifiedRepo, StringComparison.OrdinalIgnoreCase)) version = string.Empty;
                repo = verifiedRepo;
            }
            else if (result == ContentDialogResult.Secondary)
            {
                executable = string.Empty;
                if (repo == CustomRepositoryId) (repo, version) = (string.Empty, string.Empty);
            }
            else return;

            bool local = !string.IsNullOrEmpty(executable);
            bool selectionChanged = repo != current.SelectedRepo || version != current.SelectedVersion;
            if (!LauncherSettingsChanges.SaveCustomRepository(repo, version, executable,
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
                _pluginHost?.NotifyModBridgeChanged();
                _pluginHost?.Events.RaiseRepositoryChanged(repo, repo);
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

    private async Task LaunchCustomRepositoryAsync(bool fromButton)
    {
        var ui = LauncherRuntime.Settings.Ui;
        string path = ui.CustomRepositoryExecutable;
        if (!IsCustomExecutable(path))
        {
            await ConfigureCustomRepositoryAsync();
            return;
        }
        if (LauncherExe.IsXboxTitle(path))
        {
            ReportLaunchFailure("launch-executable", repo: CustomRepositoryId, operation: "XboxTitle");
            await ShowErrorDialogAsync(_text.Get("launchFailedTitle"), _text.Get("launchXboxTitleAsPort"));
            return;
        }

        _launchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _launchCancellation.Token;
        _launchInFlight = true;
        _forceStoppedByUser = false;
        _launchFlowStartedAt = DateTime.UtcNow;
        bool reported = false;
        string failureStage = "launch-plan";
        LaunchSessions.Attempt? attempt = null;
        Process process;
        void ReportCustomFailure(string stage, string? detail = null, Exception? error = null, int? code = null)
        {
            if (reported || _closed || _forceStoppedByUser || _lifetime.IsCancellationRequested)
                return;
            reported = true;
            ReportLaunchFailure(stage, detail, error, code, CustomRepositoryId, "Custom",
                (DateTime.UtcNow - _launchFlowStartedAt)?.TotalSeconds);
        }

        try
        {
            if (fromButton) ExpandLaunchButton();
            await BeginGameLaunchLoadingAsync();
            StartStage(_text.Get("launchStarting"));
            if (fromButton) await AwaitLaunchPaintAsync();
            token.ThrowIfCancellationRequested();
            var settings = LauncherRuntime.Settings;
            bool isLarp = LauncherLarpLaunch.IsPackage(path);
            bool autoLmb = LauncherLocalRepository.IsStandaloneLmb(path)
                && LauncherLocalRepository.NormalizeArguments(ui.CustomRepositoryArguments).Length == 0;
            if (isLarp || autoLmb)
                await ResolveNestedGameDirectoryAsync();
            token.ThrowIfCancellationRequested();
            string gameExe = LauncherRuntime.GameExePath();
            var passThrough = ui.CustomRepositoryPassLaunchParams && settings.Params.OverrideGameSettings
                ? LauncherLaunch.BuildLocalPassThrough(settings.Params)
                : null;
            var (effectiveArgs, effectiveEnv) = LauncherLocalRepository.BuildEffectiveLaunch(
                path, ui.CustomRepositoryArguments, settings.GameDir, gameExe,
                ui.CustomRepositoryEnvironment, passThrough);
            var localPlan = new LaunchPlan
            {
                Exe = path,
                Workdir = Path.GetDirectoryName(path)!,
                Args = [.. effectiveArgs],
                Env = effectiveEnv,
            };
            var gpu = isLarp ? LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect()) : null;
            localPlan = LauncherLarpLaunch.Prepare(localPlan, gpu, gameExe, LauncherPaths.DataDir);
            if ((isLarp && localPlan.Args.Count == 0) || (autoLmb && gameExe.Length == 0))
            {
                ReportCustomFailure("launch-game-dir");
                await ReturnFromLaunchLoadingAsync();
                await ShowErrorDialogAsync(_text.Get("launchFailedTitle"), _text.Get("launchGameDirInvalidHint"));
                return;
            }
            var mode = isLarp ? await ChooseLarpModeAsync(localPlan, token) : LarpSafeMode.Choice.Automatic;
            if (mode == LarpSafeMode.Choice.Cancel)
            {
                SetLaunchHint(_text.Get("launchCancelled"));
                return;
            }
            if (passThrough is not null)
                LauncherLaunch.SyncRuntimeMenuSettings(localPlan, settings.Params, LauncherPaths.DataDir);
            var output = isLarp ? new LauncherLarpLaunch.Output() : null;
            failureStage = "launch-process";
            if (output is null)
            {
                // 脚本/解释器仓库（powershell -File launch.ps1 之类）缺配置时会秒退，端口日志一条都不会留；
                // 把子进程的 stdout/stderr 收下来，两秒内退出就把它当成原因直接念出来。
                EnsureScriptPackageGameDir(localPlan);
                await CleanMemoryBeforeGameAsync(token);
                attempt = await BeginPluginLaunchAsync(localPlan, CustomRepositoryId, string.Empty, note => LauncherLog.Write("plugins", note));
                if (!attempt.IsVisible) throw new OperationCanceledException(token);
                token.ThrowIfCancellationRequested();
                var tail = new Queue<string>();
                int generation = _stageGeneration;
                process = LauncherExe.StartTracked(localPlan.Exe, localPlan.Args, localPlan.Workdir, localPlan.Env,
                    line =>
                    {
                        LauncherLog.WriteGameOutput("repo", line);
                        if (autoLmb) ApplyGameStartupLine(line, generation);
                        // stdout and stderr may deliver simultaneous callbacks.
                        lock (tail)
                        {
                            if (tail.Count == 12) tail.Dequeue();
                            tail.Enqueue(line);
                        }
                    }, settings.Ui.LogMode, IsConsoleHost(localPlan.Exe) ? ConsoleOutputEncoding() : null);
                // Keep the legacy two-second script grace before notifying Started.
                attempt.AttachGame(process, process.Id, deferStarted: true);
                UpdateForceStopButton();
                var exit = await ExitCodeSoonAsync(process, TimeSpan.FromSeconds(2));
                token.ThrowIfCancellationRequested();
                if (exit is { } early && early != 0)
                {
                    string detail = $"{localPlan.Exe}\n0x{early:X8}";
                    lock (tail)
                    {
                        if (tail.Count > 0)
                            detail += "\n\n" + string.Join("\n", tail);
                    }
                    if (early != unchecked((int)0xC000013A))
                        ReportCustomFailure("launch-early-exit", detail, code: early);
                    ReleaseGameProcess(attempt, early);
                    await ReturnFromLaunchLoadingAsync();
                    await ShowErrorDialogAsync(_text.Get("launchExitTitle"), detail);
                    return;
                }
                attempt.ReportStarted(process.Id);
            }
            else
            {
                await PrepareLarpShaderHeapAsync(localPlan, gpu, token);
                await CleanMemoryBeforeGameAsync(token);
                attempt = await BeginPluginLaunchAsync(localPlan, CustomRepositoryId, string.Empty, note => LauncherLog.Write("plugins", note));
                if (!attempt.IsVisible) throw new OperationCanceledException(token);
                var settingsRun = attempt.Settings;
                token.ThrowIfCancellationRequested();
                var dispatcher = DispatcherQueue;
                int generation = _stageGeneration;
                process = LauncherExe.StartTracked(localPlan.Exe, localPlan.Args, localPlan.Workdir,
                    LarpSafeMode.EnvironmentFor(localPlan, mode),
                    line =>
                    {
                        if (LarpSafeMode.IsBanner(line))
                            dispatcher.TryEnqueue(() => ConfirmGameSafeMode(settingsRun));
                        output.Observe(line);
                        ApplyGameStartupLine(line, generation);
                        LauncherLog.WriteGameOutput("larp", line);
                    }, settings.Ui.LogMode);
                attempt.AttachGame(process, process.Id);
            }
            _forceStoppedByUser = false;
            UpdateForceStopButton();
            if (autoLmb || isLarp)
                await ObserveStartupWindowAsync(process, token);
            await ReturnFromLaunchLoadingAsync();
            token.ThrowIfCancellationRequested();
            if (!_closeRequests.Requested(process))
            {
                SetLaunchHint(_text.Get("customRepositoryRunning"));
            }
            _ = WatchGameExitAsync(attempt, localPlan, CustomRepositoryId, output, gpu);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || attempt is { IsVisible: false })
        {
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException
                                           or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            attempt?.AbortPreparation();
            ReportCustomFailure(failureStage, error: error);
            await ReturnFromLaunchLoadingAsync();
            await ShowErrorDialogAsync(_text.Get("launchFailedTitle"), error.Message);
        }
        finally
        {
            EnsureStartupWatcher(attempt);
            _launchInFlight = false;
            ResumeDeferredContentCheck();
            if (_resumeSilentUpdate) ResumeSilentUpdate();
            _launchFlowStartedAt = null;
            _launchCancellation?.Dispose();
            _launchCancellation = null;
            if (!_closed)
            {
                StopStage();
                StopLaunchExpansion();
                await ReturnFromLaunchLoadingAsync();
                if (!_closed)
                {
                    UpdateLaunchAvailability();
                    UpdateForceStopButton();
                }
            }
        }
    }

    // powershell/cmd 按控制台代码页（中文机器 936）写错误，按 UTF-8 解会变乱码；其他端口（Rust 系）是 UTF-8，保持默认。
    private static bool IsConsoleHost(string path) =>
        Path.GetFileNameWithoutExtension(path) is var name &&
        (name.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("cmd", StringComparison.OrdinalIgnoreCase));

    private static System.Text.Encoding? ConsoleOutputEncoding()
    {
        try
        {
            int codePage = GetOEMCP();
            if (codePage is <= 0 or 65001)
                return null;
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            return System.Text.Encoding.GetEncoding(codePage);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern int GetOEMCP();

    /// <summary>
    /// larp 包里的 bin/launch.ps1 只认包目录的 game-dir.txt（configure.cmd 生成）。
    /// 启动器本来就知道游戏目录，缺这个文件就替用户写一份，省得脚本直接 throw。
    /// </summary>
    private static void EnsureScriptPackageGameDir(LaunchPlan plan)
    {
        string? script = plan.Args.FirstOrDefault(arg =>
            arg.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
            || arg.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || arg.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        if (script is null || !Path.IsPathFullyQualified(script))
            return;
        string? bin = Path.GetDirectoryName(script);
        if (bin is null || !string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase))
            return;
        string? package = Path.GetDirectoryName(bin);
        if (package is null || !LauncherLarpLaunch.IsPackage(Path.Combine(bin, "larp.exe")))
            return;
        string target = Path.Combine(package, "game-dir.txt");
        string gameDir = LauncherRuntime.Settings.GameDir;
        if (gameDir.Length == 0 || !Directory.Exists(gameDir) || !File.Exists(Path.Combine(gameDir, "game_scarlett_master.exe")))
            return;
        if (File.Exists(target))
        {
            // 文件在但指向的目录没有游戏（比如换过游戏目录），按当前配置纠正，否则脚本会一直找不到游戏。
            string current = File.ReadLines(target).FirstOrDefault()?.Trim() ?? string.Empty;
            if (current.Length > 0 && File.Exists(Path.Combine(current, "game_scarlett_master.exe")))
                return;
        }
        try
        {
            File.WriteAllText(target, gameDir + Environment.NewLine, new System.Text.UTF8Encoding(false));
            LauncherLog.Write("repo", $"已补写 game-dir.txt：{target} → {gameDir}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("repo", $"补写 game-dir.txt 失败：{ex.Message}");
        }
    }

    // 两秒内退出就返回退出码，还在跑返回 null。
    private static async Task<int?> ExitCodeSoonAsync(Process process, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await LauncherProcess.WaitForExitOffThreadAsync(process, cts.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }
}
