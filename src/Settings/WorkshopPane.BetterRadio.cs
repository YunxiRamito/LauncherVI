using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Radio = LauncherVI.BetterRadioBridge;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private bool _showingBetterRadio;
    private string WorkshopTitle(WorkshopItem item) => item.Kind == "mod" && LauncherWorkshopCatalogParser.IsRadio(item.Id)
        ? T("betterRadioTitle", "Better Radio - 网易云电台")
        : item.LocalizedTitle(_language);

    internal async Task ShowBetterRadioAsync(Radio.Target? initialBuild = null, string? initialAction = null)
    {
        if (_showingBetterRadio || _lifetime.IsCancellationRequested || XamlRoot is not { } root) return;
        _showingBetterRadio = true;
        try
        {
            var theme = WorkshopModDialogs.BuildDialogTheme(_cardBrush, _lineBrush, _textBrush, _mutedBrush, _accentBrush);
            bool pinned = initialBuild is not null;
            Radio.Target[] builds = Radio.ToolPresent ? Radio.SelectTargets(LauncherInstalledBuilds.Load()
                .Select(b => new Radio.Target(b.Repo, b.Version, b.BuildId, b.Directory, b.FileName)), initialBuild) : [];
            if (builds.Length == 0 || (pinned && builds.Length != 1))
            {
                var message = Radio.ToolPresent ? T("betterRadioNoBuild", "找不到匹配的已部署构建。请核对仓库版本和安装目录。") : T("betterRadioUnavailable", "Better Radio 工具暂不可用。");
                var notice = LauncherDialog.Create(root, theme, T("betterRadioTitle", "Better Radio - 网易云电台"),
                    LauncherDialog.Scroll(LauncherDialog.Text(message, theme)),
                    closeButtonText: T("close", "关闭"), defaultButton: ContentDialogButton.Close);
                AutomationProperties.SetAutomationId(notice, "BetterRadioUnavailable");
                await LauncherDialog.ShowSerializedAsync(notice, "workshop");
                return;
            }

            await ManageBetterRadioAsync(root, theme, builds, pinned, initialAction);
        }
        finally { _showingBetterRadio = false; }
    }

    private async Task ManageBetterRadioAsync(XamlRoot root, LauncherDialogTheme theme, Radio.Target[] builds,
        bool pinned, string? initialAction)
    {
        string[] actions = ["status", "install", "enable", "disable", "repair", "recover", "uninstall"];
        string close = T("close", "关闭"), cancel = T("cancel", "取消");
        string recheck = T("betterRadioRecheck", "状态待核对。请重新查询。");
        var picker = Choice("BetterRadioTarget", T("betterRadioBuild", "选择一个已部署的构建"));
        foreach (var b in builds) picker.Items.Add(BuildName(b));
        picker.SelectedIndex = builds.Length == 1 ? 0 : -1;
        picker.IsEnabled = !pinned;
        var action = Choice("BetterRadioAction", T("betterRadioAction", "操作"));
        foreach (var name in actions) action.Items.Add(ActionName(name));
        action.SelectedIndex = Math.Max(0, Array.IndexOf(actions, initialAction));
        var path = LauncherDialog.Text("", theme);
        var inspection = LauncherDialog.Text("", theme);
        var feedback = LauncherDialog.Text("", theme);
        var phase = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var selection = new StackPanel { Spacing = 8, Children = { picker, path, inspection, action } };
        var body = new StackPanel { Spacing = 8, Children = { selection, phase, feedback,
            LauncherDialog.Text(T("betterRadioLimits", "预览版不支持升级或跨构建迁移。尚未在游戏内验证，无法保证正常播放。"), theme, fontSize: 12) } };
        if (_animateDetails)
        {
            body.ChildrenTransitions = new TransitionCollection
                { new EntranceThemeTransition { FromVerticalOffset = 6 }, new RepositionThemeTransition() };
            phase.ContentTransitions = new TransitionCollection { new ContentThemeTransition() };
        }
        var scroll = LauncherDialog.Scroll(body, 420);
        var dialog = LauncherDialog.Create(root, theme, T("betterRadioTitle", "Better Radio - 网易云电台"), scroll,
            closeButtonText: close, defaultButton: ContentDialogButton.None);
        AutomationProperties.SetAutomationId(dialog, "BetterRadioDialog");
        AutomationProperties.SetAutomationId(inspection, "BetterRadioInspection");
        AutomationProperties.SetAutomationId(feedback, "BetterRadioResult");
        LauncherCornerStyle.Sweep(body, theme.Rounded);

        bool open = true;
        bool draining = false;
        bool nativeModsBlocked = false;
        long generation = 0;
        CancellationTokenSource? active = null;
        TaskCompletionSource<Radio.Approval?>? approval = null;
        CheckBox? consent = null;
        string componentLanguage = _language;
        var bridge = new Radio(Selected)
        {
            ComponentRoot = LauncherPaths.CacheDir,
            FetchComponent = (package, path, report, token) => LauncherWorkshopStore.FetchRadioComponentAsync(
                package.Address, path, package.Bytes, package.Sha256, report, token, componentLanguage),
        };
        Radio.Target? Selected()
        {
            int index = open ? picker.SelectedIndex : -1;
            return index >= 0 && index < builds.Length ? builds[index] : null;
        }
        string SelectedAction() => action.SelectedIndex >= 0 ? actions[action.SelectedIndex] : "status";

        static string BuildName(Radio.Target b) => $"{b.Repo} · {b.Version} · {b.BuildId}";
        static bool StillInstalled(Radio.Target b) => LauncherInstalledBuilds.Load().Any(i =>
            i.Repo == b.Repo && i.Version == b.Version && i.BuildId == b.BuildId &&
            i.Directory == b.Directory && i.FileName == b.FileName);

        ComboBox Choice(string id, string header)
        {
            var box = new ComboBox { Header = header, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(box, id);
            AutomationProperties.SetName(box, header);
            return box;
        }

        void Idle()
        {
            phase.Content = null;
            selection.Visibility = Visibility.Visible;
            picker.IsEnabled = !pinned;
            action.IsEnabled = Selected() is not null;
            dialog.IsPrimaryButtonEnabled = action.IsEnabled;
            dialog.PrimaryButtonText = SelectedAction() == "status" ? T("betterRadioStatus", "查询状态") : T("betterRadioCheck", "预检");
            dialog.CloseButtonText = close;
        }

        void TargetChanged()
        {
            ++generation;
            bridge.Invalidate();
            inspection.Text = feedback.Text = "";
            path.Text = Selected() is { } b ? $"{b.Directory}\n{b.FileName}" : "";
            if (active is null) Idle();
        }

        // Keep confirmation inside this ContentDialog. A second serialized dialog would wait on this one.
        async Task<Radio.Approval?> ConfirmAsync(Radio.Preview p, CancellationToken token)
        {
            if (p.Build != Selected() || p.Action != SelectedAction() || !StillInstalled(p.Build))
                throw new OperationCanceledException();
            bool enabling = p.PlannedState == "enabled" && p.Action is ("install" or "repair" or "enable");
            bool CanProceed()
            {
                nativeModsBlocked = enabling && !BetterRadioLaunchPolicy.SupportsNativeMods(p.Build);
                return !nativeModsBlocked;
            }
            if (!CanProceed()) return null;
            var plan = new StackPanel { Spacing = 8 };
            plan.Children.Add(LauncherDialog.Text($"{ActionName(p.Action)} · {BuildName(p.Build)}\n{p.Build.Directory}\n{p.Build.FileName}", theme));
            plan.Children.Add(LauncherDialog.Text(Describe($"{State(p.State)} → {State(p.PlannedState)}", p.Service), theme));
            if (Radio.NeedsComponents(p))
            {
                plan.Children.Add(LauncherDialog.Text(string.Format(T("betterRadioBytes", "预计下载量 · 音乐 {0:N0} 字节，字体 {1:N0} 字节"),
                    Radio.MusicPackage.Bytes, Radio.FontsPackage.Bytes), theme));
                string label = T("betterRadioConsent", "允许启动器下载音乐组件和字体包（约 165 MiB）。未勾选时只使用本机资源。");
                consent = new CheckBox
                {
                    IsChecked = false, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                };
                AutomationProperties.SetName(consent, label);
                AutomationProperties.SetAutomationId(consent, "BetterRadioDownloadConsent");
                consent.Click += (_, _) => SoundRequested?.Invoke(this, "toggle");
                plan.Children.Add(consent);
            }
            if (consent is not null || p.Action == "uninstall")
                plan.Children.Add(LauncherDialog.Text(T("betterRadioRetained", "取消或卸载后，已准备好的共享组件可能会保留。"), theme, fontSize: 12));
            LauncherCornerStyle.Sweep(plan, theme.Rounded);
            selection.Visibility = Visibility.Collapsed;
            phase.Content = plan;
            dialog.PrimaryButtonText = string.Format(T("betterRadioConfirm", "确认{0}"), ActionName(p.Action));
            approval = new(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.IsPrimaryButtonEnabled = true;
            try
            {
                scroll.ChangeView(null, 0, null, true);
                var answer = await approval.Task.WaitAsync(token);
                if (answer is null || token.IsCancellationRequested || p.Build != Selected()) return null;
                if (!StillInstalled(p.Build)) throw new OperationCanceledException();
                // The user may have changed launch settings while reviewing this plan.
                return CanProceed() ? answer : null;
            }
            finally
            {
                approval = null;
                consent = null;
                if (open && !_lifetime.IsCancellationRequested)
                {
                    selection.Visibility = Visibility.Visible;
                    dialog.IsPrimaryButtonEnabled = false;
                    phase.Content = LauncherDialog.Text(T("betterRadioWorking", "正在处理电台文件…"), theme);
                }
            }
        }

        async Task ExecuteAsync(string command)
        {
            if (active is not null || bridge.Busy || Selected() is not { } build || _lifetime.IsCancellationRequested) return;
            using var lease = LauncherRuntime.PortOperation.TryEnter();
            if (lease is null)
            {
                feedback.Text = T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。");
                return;
            }
            if (!StillInstalled(build) || !Radio.ToolPresent)
            {
                inspection.Text = "";
                feedback.Text = Radio.ToolPresent ? T("betterRadioNoBuild", "找不到匹配的已部署构建。请核对仓库版本和安装目录。") : T("betterRadioUnavailable", "Better Radio 工具暂不可用。");
                return;
            }

            using var cancelAction = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            active = cancelAction;
            nativeModsBlocked = false;
            long ticket = ++generation;
            bool Current() => open && !_lifetime.IsCancellationRequested && ticket == generation && Selected() == build;
            picker.IsEnabled = action.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
            dialog.CloseButtonText = cancel;
            inspection.Text = feedback.Text = "";
            phase.Content = LauncherDialog.Text(T("betterRadioChecking", "正在核对构建和状态…"), theme);
            var progress = new ProgressBar { Minimum = 0, Maximum = 100 };
            var stage = LauncherDialog.Text("", theme);
            var progressPanel = new StackPanel { Spacing = 6, Children = { stage, progress } };
            AutomationProperties.SetAutomationId(progress, "BetterRadioProgress");
            void Progress(Radio.Step step)
            {
                if (!Current() || cancelAction.IsCancellationRequested || approval is not null) return;
                string label = step.Stage switch
                {
                    "service_music" => T("betterRadioMusic", "正在准备音乐组件…"),
                    "service_fonts" => T("betterRadioFonts", "正在准备字体…"),
                    _ => T("betterRadioWorking", "正在处理电台文件…"),
                };
                stage.Text = $"{label} {step.Percent}%";
                progress.Value = step.Percent;
                if (!ReferenceEquals(phase.Content, progressPanel)) phase.Content = progressPanel;
            }

            async Task DrainAsync()
            {
                if (bridge.Busy && Current())
                {
                    // A timed-out child can take arbitrarily long to exit. Let the user
                    // dismiss this view, but retain the operation lease until it really exits.
                    draining = true;
                    dialog.CloseButtonText = close;
                    phase.Content = LauncherDialog.Text(T("betterRadioWaiting", "正在等待工具退出，稍后会重新核对状态。"), theme);
                }
                try { await bridge.DrainAsync(); }
                finally { draining = false; }
            }

            try
            {
                Radio.Result? receipt = null;
                if (command != "status")
                {
                    await bridge.RunAsync(command, ConfirmAsync, result =>
                    {
                        if (!Current() || result.Build != build || result.Action != command) return;
                        receipt = result;
                        if (nativeModsBlocked)
                            feedback.Text = T("betterRadioNativeMods", "无法确认此构建可加载电台。请启用原生模组并使用默认的 mods 目录，再重新预检。");
                        else if (result.State is null) feedback.Text = Outcome(result);
                    }, Progress, cancelAction.Token);
                    await DrainAsync();
                    if (!Current() || receipt?.Status == "declined") return;
                    if (receipt is null) feedback.Text = recheck;
                    if (!StillInstalled(build)) { feedback.Text = recheck; return; }
                }

                // A cancelled write may have committed. Inspect only after the tool has exited, with a fresh token.
                using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                active = read;
                dialog.CloseButtonText = cancel;
                phase.Content = LauncherDialog.Text(T("betterRadioChecking", "正在核对构建和状态…"), theme);
                bool inspected = false;
                await bridge.StatusAsync(now =>
                {
                    if (!Current() || now.Build != build || now.Action != "status") return;
                    inspected = true;
                    if (now.Status != "inspected" || now.State is null || !StillInstalled(build))
                    {
                        inspection.Text = now.Status == "needs_attention" ? Outcome(now) : recheck;
                        if (receipt?.State is not null) feedback.Text = recheck;
                        return;
                    }
                    inspection.Text = Describe(State(now.State), now.Service);
                    if (receipt?.State is not null)
                        feedback.Text = now.State == receipt.State &&
                            (command == "recover" || now.State != "enabled" || now.Service == "ready")
                            ? Outcome(receipt) : recheck;
                    ModsChanged?.Invoke(this, EventArgs.Empty);
                }, read.Token);
                await DrainAsync();
                if (Current() && !inspected) inspection.Text = recheck;
            }
            catch (Exception error)
            {
                LauncherLog.Write("workshop", $"Better Radio {command}: {error.GetType().Name}");
                if (Current()) feedback.Text = recheck;
            }
            finally
            {
                if (bridge.Busy) await bridge.DrainAsync();
                active = null;
                if (open && !_lifetime.IsCancellationRequested) Idle();
            }
        }

        TargetChanged();
        picker.SelectionChanged += (_, _) =>
        {
            TargetChanged();
            if (Selected() is not null) _ = ExecuteAsync("status");
        };
        action.SelectionChanged += (_, _) => { if (active is null) Idle(); };
        dialog.Opened += (_, _) =>
        {
            if (_lifetime.IsCancellationRequested) { dialog.Hide(); return; }
            if (Selected() is not null)
                _ = ExecuteAsync(pinned && initialAction == "uninstall" ? "uninstall" : "status");
        };
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            if (approval is not null)
            {
                dialog.IsPrimaryButtonEnabled = false;
                approval.TrySetResult(new Radio.Approval(DownloadConsent: consent?.IsChecked == true));
            }
            else if (active is null) _ = ExecuteAsync(SelectedAction());
        };
        dialog.Closing += (_, args) =>
        {
            if (!open || active is null || _lifetime.IsCancellationRequested) return;
            if (draining)
            {
                open = false;
                ++generation;
                bridge.Invalidate();
                return;
            }
            args.Cancel = true;
            if (approval is not null && approval.TrySetResult(null)) return;
            if (active.IsCancellationRequested) return;
            dialog.CloseButtonText = T("savesFolderCanceling", "正在取消…");
            active.Cancel();
        };
        try { await LauncherDialog.ShowSerializedAsync(dialog, "workshop"); }
        finally
        {
            open = false;
            ++generation;
            bridge.Invalidate();
            approval?.TrySetResult(null);
        }

        string ActionName(string value) => value switch
        {
            "install" => T("workshopInstall", "安装"),
            "enable" => T("modsLocalEnable", "启用"),
            "disable" => T("modsLocalDisable", "禁用"),
            "repair" => T("betterRadioRepair", "修复"),
            "recover" => T("betterRadioRecover", "恢复中断的操作"),
            "uninstall" => T("workshopUninstall", "卸载"),
            _ => T("betterRadioStatus", "查询状态"),
        };
        string State(string? value) => value switch
        {
            "enabled" => T("betterRadioEnabled", "已启用"),
            "disabled" => T("betterRadioDisabled", "已禁用"),
            "absent" => T("betterRadioAbsent", "未安装"),
            "incomplete" => T("betterRadioIncomplete", "不完整"),
            "interrupted" => T("betterRadioInterrupted", "操作中断"),
            "ready" => T("betterRadioReady", "已就绪"),
            "missing" => T("betterRadioMissing", "缺失"),
            _ => T("repoManageVersionUnknown", "未知"),
        };
        string Describe(string state, string? service) => string.Format(T("betterRadioState", "电台文件 · {0}\n共享组件 · {1}"), state, State(service));
        string Outcome(Radio.Result result) => result.Status switch
        {
            "unchanged" => T("betterRadioUnchanged", "未发生变更。"),
            "declined" => T("betterRadioDeclined", "已放弃本次操作。"),
            "installed" or "enabled" or "disabled" or "repaired" or "recovered" or "uninstalled" =>
                string.Format(T("betterRadioDone", "{0}已完成。"), ActionName(result.Action)),
            "component_unavailable" => T("betterRadioComponentUnavailable", "音乐组件或字体包暂时无法下载，未执行电台安装操作。"),
            "needs_attention" when result.ViseReviewRequired => T("betterRadioVise",
                "此构建启用了 VISE，电台可能无法初始化。请先停用 VISE 再预检，或保留现有配置。"),
            "needs_attention" => T("betterRadioAttention", "需要处理。") + " " + (result.ExitCode switch
            {
                10 => T("betterRadioError10", "该构建暂未适配。"),
                11 => T("betterRadioError11", "请核对游戏目录、入口文件和构建版本。"),
                12 => T("betterRadioError12", "请核对文件归属、安装记录和 VISE 兼容性后重新预检。"),
                13 => T("betterRadioError13", "请检查文件和访问权限。"),
                14 => T("betterRadioError14", "请关闭游戏或等待其他维护操作结束。"),
                15 => T("betterRadioError15", "请查询状态，确认是否需要恢复。"),
                16 => T("betterRadioError16", "工具已报告取消，请重新查询状态。"),
                17 => T("betterRadioError17", "请检查音乐组件和字体包。"),
                _ => recheck,
            }),
            _ => recheck,
        };
    }
}
