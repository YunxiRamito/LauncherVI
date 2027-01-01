using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ActivationState = LauncherVI.WorkshopActivationClient.Status;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private bool _packActivationOpen;
    internal UrsaLicenseSession PackLicenses { get; set; } = new();

    private static bool CanShowPackActivation(WorkshopItem item) =>
        item is { Kind: "mod", Id: "community.ursa", Pack: { IsUrsa: true, ActivationProvider: "ursa" } };

    private string PackActivationLabel(WorkshopItem item) => CanShowPackActivation(item)
        ? PackText("激活 Ursa", "啟用 Ursa", "Activate Ursa", "Ursa を有効化")
        : "";

    private string ActivateNowLabel => PackText("立即激活", "立即啟用", "Activate now", "今すぐ認証");

    private string ActivationPrivacy => PackText(
        "首次激活需要联网。官方工具会先检查本机授权，已激活时不会重复申请。继续激活会提交机器短码和匿名订单编号，一个账号最多绑定 5 台设备。",
        "首次啟用需要連線。官方工具會先檢查本機授權，已啟用時不會重複申請。繼續啟用會提交機器短碼和匿名訂單編號，一個帳號最多綁定 5 台裝置。",
        "The official tool checks this PC first. If needed, activation goes online and submits the device code and an anonymous order ID. Each account supports up to five devices.",
        "公式ツールでこの PC の認証状態を確認します。未認証の場合のみ、オンラインでデバイスコードと匿名の注文番号を送信します。1 アカウントにつき 5 台まで登録できます。");

    private async Task OfferPackActivationAsync(WorkshopItem item, WorkshopInstalledRecord record, Func<bool> current)
    {
        if (_packActivationOpen || !CanShowPackActivation(item) || !UrsaLicenseSession.IsUrsaInstallation(record) ||
            item.Pack?.Layout != record.PackLayout ||
            !record.Enabled || _lifetime.IsCancellationRequested || XamlRoot is not { } root || !current()) return;
        _packActivationOpen = true;
        try
        {
            bool Current() => !_lifetime.IsCancellationRequested && XamlRoot == root && current();
            var dialog = LauncherDialog.Create(root, DialogTheme,
                PackText("Ursa 已安装", "Ursa 已安裝", "Ursa installed", "Ursa のインストールが完了しました"),
                LauncherDialog.Text(ActivationPrivacy + "\n\n" + PackText(
                    "也可以稍后在「管理组件」中激活。", "也可稍後在「管理元件」中啟用。",
                    "You can also activate later in Manage components.", "後から「構成を管理」で認証することもできます。"), DialogTheme),
                primaryButtonText: ActivateNowLabel, closeButtonText: PackText("稍后", "稍後", "Later", "後で"),
                defaultButton: ContentDialogButton.Close);
            AutomationProperties.SetAutomationId(dialog, "WorkshopOfferPackActivation");
            if (await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", Current) == ContentDialogResult.Primary && Current())
                await ShowPackActivationAsync(item, record, Current, activateOnOpen: true);
        }
        finally { _packActivationOpen = false; }
    }

    private async Task ActivatePackAsync(WorkshopItem item, WorkshopInstalledRecord record, Func<bool>? current = null)
    {
        if (_packActivationOpen || !CanShowPackActivation(item) || !UrsaLicenseSession.IsUrsaInstallation(record) ||
            item.Pack?.Layout != record.PackLayout ||
            !record.Enabled || _lifetime.IsCancellationRequested || XamlRoot is not { } root) return;
        bool Current() => !_lifetime.IsCancellationRequested && XamlRoot == root &&
            (current?.Invoke() ?? (IsWorkshopPageActive && _items.Contains(item)));
        if (!Current()) return;
        _packActivationOpen = true;
        try { await ShowPackActivationAsync(item, record, Current, activateOnOpen: false); }
        finally { _packActivationOpen = false; }
    }

    private async Task ShowPackActivationAsync(WorkshopItem item, WorkshopInstalledRecord record, Func<bool> current,
        bool activateOnOpen)
    {
        if (!current()) return;
        var login = LauncherAccountClient.CurrentSession;
        if (LauncherAccountClient.AccessTokenFor(login) is null)
        {
            await PromptLoginAsync(ActivationMessage(ActivationState.SignIn));
            return;
        }

        var licenses = PackLicenses;
        var directory = UrsaLicenseSession.InstalledUrsaDirectory(record);
        var activator = Path.Combine(directory, UrsaLicenseSession.UrsaActivatorName);
        var locate = new Button
        {
            Content = PackText("定位激活器", "顯示啟用工具", "Show activator in folder", "認証ツールの場所を開く"),
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(locate, "WorkshopLocateActivator");
        var codeLabel = PackText("机器短码", "機器短碼", "Device code", "デバイスコード");
        var input = new TextBox
        {
            Header = codeLabel, PlaceholderText = "URSA-XXXX-XXXX", MaxLength = 32,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(input, "WorkshopActivationDeviceCode");
        AutomationProperties.SetName(input, codeLabel);
        var privacy = LauncherDialog.Text(ActivationPrivacy, DialogTheme);
        var notice = new InfoBar { IsClosable = false };
        AutomationProperties.SetAutomationId(notice, "WorkshopActivationNotice");
        var body = new StackPanel { Spacing = 12, Children = { notice, privacy, locate, input } };
        var dialog = WorkshopForm("WorkshopActivationDialog", PackActivationLabel(item), body, ActivateNowLabel);
        dialog.CloseButtonText = T("close", "关闭");
        dialog.IsPrimaryButtonEnabled = false;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, licenses.Lifetime);
        var cancellation = lifetime.Token;
        bool activated = false, canActivate = false, pending = false;
        bool Current() => !cancellation.IsCancellationRequested && ReferenceEquals(licenses, PackLicenses) && current() &&
            LauncherAccountClient.AccessTokenFor(login) is not null;
        void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
        {
            notice.Severity = severity;
            notice.Message = message;
            notice.IsOpen = true;
        }
        void UpdateControls()
        {
            dialog.PrimaryButtonText = activated ? T("done", "完成") : canActivate ? ActivateNowLabel :
                PackText("重新检查", "重新檢查", "Check again", "再確認");
            input.IsEnabled = locate.IsEnabled = !pending;
            dialog.IsPrimaryButtonEnabled = !pending && (!canActivate || input.Visibility != Visibility.Visible ||
                WorkshopActivationClient.ValidCode(input.Text));
        }
        void ManualEntry()
        {
            input.Visibility = locate.Visibility = Visibility.Visible;
            Notify(PackText("请在官方激活器或游戏内按 F3 查看机器短码，再输入短码激活。",
                "請在官方啟用工具或遊戲內按 F3 查看機器短碼，再輸入短碼啟用。",
                "Enter the device code shown by the official activator or press F3 in the game to find it.",
                "公式ツールまたはゲーム内で F3 を押してデバイスコードを確認し、入力してください。"), InfoBarSeverity.Warning);
        }
        void MarkActivated()
        {
            activated = true;
            canActivate = false;
            input.Text = "";
            privacy.Visibility = input.Visibility = locate.Visibility = Visibility.Collapsed;
            Notify(PackText("Ursa 已在本机激活，可以开始使用。", "Ursa 已在本機啟用，可以開始使用。",
                "Ursa is activated on this PC.", "Ursa はこの PC で認証済みです。"), InfoBarSeverity.Success);
        }
        string invalidFiles = PackText("无法验证官方激活器或安装位置。请在「管理组件」中检查并修复核心文件。",
            "無法驗證官方啟用工具或安裝位置。請在「管理元件」中檢查並修復核心檔案。",
            "The installation or official activator could not be verified. Check and repair the core in Manage components.",
            "インストール先または公式ツールを検証できません。「構成を管理」でコアを確認し、修復してください。");

        async Task CheckOrActivateAsync(bool requestActivation)
        {
            if (pending || activated || !Current()) return;
            pending = true;
            canActivate = false;
            UpdateControls();
            try
            {
                using var operation = _deployment.TryEnter();
                if (operation is null)
                {
                    Notify(T("repoAdoptBusy", "启动或安装操作正在进行，请稍后再试。"), InfoBarSeverity.Warning);
                    return;
                }

                if (licenses.BeginCheck(record) is not { } probe)
                {
                    Notify(invalidFiles, InfoBarSeverity.Error);
                    return;
                }
                Notify(PackText("正在检查 Ursa 激活状态…", "正在檢查 Ursa 啟用狀態…",
                    "Checking Ursa activation status…", "Ursa の認証状態を確認しています…"));
                // Keep the verified executable read-locked through the vendor calls and
                // the request. The catalog must not change an installed target's prefix.
                using var verified = await Task.Run(() => UrsaLicenseSession.LockInstalledActivator(item, record, cancellation), cancellation);
                if (!Current()) return;
                if (verified is null)
                {
                    Notify(invalidFiles, InfoBarSeverity.Error);
                    return;
                }
                var status = await UrsaActivatorCli.CheckStatusAsync(activator, directory, cancellation);
                if (!Current()) return;
                if (!licenses.TryComplete(record, probe, status.Status))
                {
                    Notify(PackText("无法确认本机激活状态，请重新检查。", "無法確認本機啟用狀態，請重新檢查。",
                        "Could not confirm this PC’s activation status. Check again.",
                        "この PC の認証状態を確認できません。もう一度確認してください。"), InfoBarSeverity.Warning);
                    return;
                }
                if (status.Status == UrsaActivatorCli.State.Activated)
                {
                    MarkActivated();
                    return;
                }
                canActivate = true;
                if (!requestActivation)
                {
                    Notify(PackText("本机尚未激活 Ursa。", "本機尚未啟用 Ursa。",
                        "Ursa is not activated on this PC.", "この PC では Ursa が未認証です。"));
                    return;
                }

                string? code = input.Visibility == Visibility.Visible ? input.Text : null;
                if (code is null)
                {
                    Notify(PackText("正在读取本机机器短码…", "正在讀取本機機器短碼…",
                        "Reading this PC’s device code…", "この PC のデバイスコードを取得しています…"));
                    var rescue = await UrsaActivatorCli.PrintRescueCodeAsync(activator, directory, cancellation);
                    if (!Current()) return;
                    code = rescue.RescueCode;
                }
                if (code is null || !WorkshopActivationClient.ValidCode(code))
                {
                    ManualEntry();
                    return;
                }

                if (!licenses.CanActivate(record, probe))
                {
                    canActivate = false;
                    Notify(PackChangedMessage, InfoBarSeverity.Warning);
                    return;
                }
                Notify(PackText("正在为本机申请一次性激活凭证…", "正在為本機申請一次性啟用憑證…",
                    "Requesting a one-time activation token…", "ワンタイム認証トークンを取得しています…"));
                using var online = new OnlineOperation(OnlineFeature.Workshop, cancellation);
                var issued = await WorkshopActivationClient.IssueAsync(LauncherData.Http,
                    new Uri(LauncherAccountClient.DefaultAuthOrigin), LauncherAccountClient.AccessTokenFor(login),
                    code, cancellation);
                if (!Current()) return;
                if (issued.ActivationToken is null)
                {
                    if (issued.State == ActivationState.InvalidCode) ManualEntry();
                    else Notify(ActivationMessage(issued.State), InfoBarSeverity.Warning);
                    return;
                }

                if (licenses.BeginActivation(record, probe) is not { } activating)
                {
                    canActivate = false;
                    Notify(PackChangedMessage, InfoBarSeverity.Warning);
                    return;
                }
                var activation = await UrsaActivatorCli.ActivateAsync(activator, directory, issued.ActivationToken, cancellation);
                if (!Current()) return;
                if (licenses.TryComplete(record, activating, activation.Status)) MarkActivated();
                else Notify(PackText("未能完成激活。请检查网络和安装目录的写入权限后重试。",
                    "未能完成啟用。請檢查網路和安裝目錄的寫入權限後重試。",
                    "Activation failed. Check your connection and write access to the installation folder.",
                    "認証できませんでした。ネットワークとインストール先の書き込み権限を確認してください。"), InfoBarSeverity.Warning);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception)
            {
                // Never surface vendor output or request data through the action logger.
                if (Current()) Notify(ActivationMessage(ActivationState.Failed), InfoBarSeverity.Warning);
            }
            finally
            {
                pending = false;
                if (Current()) UpdateControls();
                else if (!cancellation.IsCancellationRequested) dialog.Hide();
            }
        }

        Task running = Task.CompletedTask;
        input.TextChanged += (_, _) => { if (Current()) UpdateControls(); };
        locate.Click += (_, _) =>
        {
            if (!Current() || pending) return;
            if (LauncherPaths.TryResolveFileInside(directory, activator, out var path)) LauncherPaths.RevealInExplorer(path);
            else Notify(invalidFiles, InfoBarSeverity.Warning);
        };
        dialog.Opened += (_, _) => running = CheckOrActivateAsync(activateOnOpen);
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (activated) return;
            args.Cancel = true;
            if (!Current()) { dialog.Hide(); return; }
            if (!pending) running = CheckOrActivateAsync(canActivate);
        };
        dialog.Closing += (_, _) => lifetime.Cancel();
        try { await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", Current); }
        finally
        {
            lifetime.Cancel();
            await running;
            input.Text = "";
        }
    }

    private string ActivationMessage(ActivationState state)
    {
        string L(string cn, string tw, string en, string ja) => LauncherWorkshopStore.Loc(_language, cn, tw, en, ja);
        return state switch
        {
            ActivationState.Issued => L("已获取一次性激活凭证，请重试自动激活。", "已取得一次性啟用憑證，請重試自動啟用。",
                "A one-time activation token was issued. Retry automatic activation.", "ワンタイム認証トークンを取得しました。自動認証を再試行してください。"),
            ActivationState.Recovered => L("已获取本机一次性激活凭证，请重试自动激活。", "已取得本機一次性啟用憑證，請重試自動啟用。",
                "A one-time activation token was recovered. Retry automatic activation.", "ワンタイム認証トークンを再取得しました。自動認証を再試行してください。"),
            ActivationState.SignIn => L("请登录 Launcher VI 后开始激活。", "請登入 Launcher VI 後開始啟用。",
                "Sign in to Launcher VI to start activation.", "Launcher VI にログインして認証を開始してください。"),
            ActivationState.InvalidCode => L("机器短码无效，请核对后重试。", "機器短碼無效，請核對後重試。",
                "Check the device code and try again.", "デバイスコードを確認して再試行してください。"),
            ActivationState.DeviceLimit => L("此账号已绑定五台设备，暂时无法继续绑定。", "此帳號已綁定五台裝置，暫時無法繼續綁定。",
                "This account already has five linked devices.", "このアカウントには 5 台のデバイスが登録されています。"),
            ActivationState.RateLimited => L("请求过于频繁，请稍后再试。", "請求過於頻繁，請稍後再試。",
                "Too many requests. Try again later.", "リクエストが多すぎます。しばらくしてから再試行してください。"),
            ActivationState.Quota => L("今日激活额度已用完，请改日再试。", "今日啟用額度已用完，請改日再試。",
                "Today’s activation quota is exhausted. Try again another day.", "本日の認証上限に達しました。後日お試しください。"),
            ActivationState.Unavailable => L("激活服务暂未开放，请稍后再试。", "啟用服務暫未開放，請稍後再試。",
                "Activation service is unavailable. Try later.", "認証サービスを利用できません。後でもう一度お試しください。"),
            _ => L("无法确认激活结果，请稍后用相同短码重试。", "無法確認啟用結果，請稍後用相同短碼重試。",
                "Could not confirm activation. Try the same code later.", "認証を確認できません。同じコードで後ほど再試行してください。"),
        };
    }
}
