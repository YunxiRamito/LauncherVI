using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ActivationState = LauncherVI.WorkshopActivationClient.Status;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private bool CanShowPackActivation(WorkshopItem item) => item.Pack?.ActivationProvider == "ursa";

    private string PackActivationLabel(WorkshopItem item) => CanShowPackActivation(item)
        ? LauncherWorkshopStore.Loc(_language, "激活 Ursa", "啟用 Ursa", "Activate Ursa", "Ursa を有効化")
        : "";

    private async Task ActivatePackAsync(WorkshopItem item, WorkshopInstalledRecord record)
    {
        if (!CanShowPackActivation(item) || !record.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase) ||
            record.PackLayout != item.Pack?.Layout || !record.Enabled || _lifetime.IsCancellationRequested ||
            XamlRoot is null || !Path.IsPathFullyQualified(record.InstalledPath)) return;

        string L(string cn, string tw, string en, string ja) => LauncherWorkshopStore.Loc(_language, cn, tw, en, ja);
        var login = LauncherAccountClient.CurrentSession;
        if (LauncherAccountClient.AccessTokenFor(login) is null)
        {
            await PromptLoginAsync(ActivationMessage(ActivationState.SignIn));
            return;
        }

        var build = new ModTargetBuild(record.TargetRepo, record.TargetVersion, record.TargetBuildId, record.InstalledPath);
        var directory = LauncherWorkshopStore.UrsaInstallDirectory(item.Pack!, build);
        var activator = Path.Combine(directory, "Ursa_卡密激活器.exe");
        var license = Path.Combine(directory, "mods", "ursa_4s", "ursa_seat.lic");

        var instructions = LauncherDialog.Text(L(
            "Launcher VI 会优先自动检查并激活 Ursa。若自动流程不可用，可打开激活器或在游戏中按 F3 查看机器短码后继续。",
            "Launcher VI 會優先自動檢查並啟用 Ursa。若自動流程不可用，可開啟啟用工具或在遊戲中按 F3 查看機器短碼後繼續。",
            "Launcher VI first checks and activates Ursa automatically. If that is unavailable, open the activator or press F3 in-game to find the device code and continue.",
            "Launcher VI は Ursa の状態を確認して自動で有効化します。利用できない場合は認証ツールを開くか、ゲーム内で F3 を押してデバイスコードを確認し、続行してください。"), DialogTheme);
        var locate = new Button { Content = L("定位激活器", "顯示啟用工具", "Show activator in folder", "認証ツールの場所を開く") };
        AutomationProperties.SetAutomationId(locate, "WorkshopLocateActivator");
        var codeLabel = L("机器短码", "機器短碼", "Device code", "デバイスコード");
        var input = new TextBox
        {
            Header = codeLabel, PlaceholderText = "URSA-XXXX-XXXX", MaxLength = 32,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetAutomationId(input, "WorkshopActivationDeviceCode");
        AutomationProperties.SetName(input, codeLabel);
        var privacy = LauncherDialog.Text(L(
            "点击开始后，Launcher VI 会将短码和匿名订单编号提交给 Ursa。一个账号最多绑定五台设备，客户端只接收一次性凭证并调用官方激活器。",
            "點選開始後，Launcher VI 會將短碼和匿名訂單編號提交給 Ursa。一個帳號最多綁定五台裝置，客戶端只接收一次性憑證並呼叫官方啟用工具。",
            "Start sends this code and an anonymous order ID to Ursa. One account can bind up to five devices. The launcher receives a one-time token and calls the official activator.",
            "開始すると Launcher VI がコードと匿名の注文番号を Ursa に送ります。1 アカウントにつき最大 5 台を登録できます。ランチャーはワンタイムトークンだけを受け取り、公式ツールを呼び出します。"), DialogTheme);
        var notice = new InfoBar { IsClosable = false };
        AutomationProperties.SetAutomationId(notice, "WorkshopActivationNotice");
        void Notify(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
        {
            notice.Severity = severity;
            notice.Message = message;
            notice.IsOpen = true;
        }
        locate.Click += (_, _) =>
        {
            if (File.Exists(activator)) LauncherPaths.RevealInExplorer(activator);
            else Notify(L("未找到激活器，请检查底座文件。", "找不到啟用工具，請檢查底座檔案。",
                "Activator missing. Check the core files.", "認証ツールが見つかりません。コアファイルを確認してください。"), InfoBarSeverity.Warning);
        };
        if (File.Exists(license)) Notify(L(
            "检测到本地授权文件。请在 Ursa 中确认是否有效，已激活时无需再次操作。",
            "偵測到本機授權檔案。請在 Ursa 中確認是否有效，已啟用時無需再次操作。",
            "A local license file exists. Check it in Ursa. If already activated, you can close this dialog.",
            "ライセンスファイルがあります。Ursa で有効か確認してください。認証済みなら再取得は不要です。"));

        var body = new StackPanel { Spacing = 12, Children = { instructions, locate, input, privacy, notice } };

        var dialog = WorkshopForm("WorkshopActivationDialog", L("激活 Ursa", "啟用 Ursa", "Activate Ursa", "Ursa の認証"),
            body, PackActivationLabel(item));
        dialog.CloseButtonText = T("close", "关闭");
        dialog.IsPrimaryButtonEnabled = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        var cancellation = lifetime.Token;
        bool activated = false;
        bool pending = false;
        bool Current() => !cancellation.IsCancellationRequested && IsLoaded && LauncherAccountClient.AccessTokenFor(login) != null;
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
            !pending && !activated && WorkshopActivationClient.ValidCode(input.Text);
        void MarkActivated()
        {
            activated = true;
            privacy.Visibility = input.Visibility = Visibility.Collapsed;
            locate.Visibility = Visibility.Collapsed;
            dialog.PrimaryButtonText = T("done", "完成");
            dialog.IsPrimaryButtonEnabled = true;
            Notify(L("Ursa 已在本机激活，可以开始使用。", "Ursa 已在本機啟用，可以開始使用。",
                "Ursa is activated on this PC.", "Ursa はこの PC で有効化されています。"), InfoBarSeverity.Success);
        }
        async Task TrySilentActivationAsync()
        {
            if (pending || activated || cancellation.IsCancellationRequested || !Current() || !File.Exists(activator)) return;
            pending = true;
            input.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
            Notify(L("正在检查 Ursa 激活状态…", "正在檢查 Ursa 啟用狀態…",
                "Checking Ursa activation status…", "Ursa の認証状態を確認しています…"));
            try
            {
                using var online = new OnlineOperation(OnlineFeature.Workshop, cancellation);
                var status = await UrsaActivatorCli.CheckStatusAsync(activator, directory, cancellation);
                if (cancellation.IsCancellationRequested || !Current()) return;
                if (status.Status == UrsaActivatorCli.State.Activated)
                {
                    MarkActivated();
                    return;
                }
                if (status.Status != UrsaActivatorCli.State.NotActivated)
                {
                    Notify(L("无法自动确认 Ursa 状态，请输入机器短码后重试。", "無法自動確認 Ursa 狀態，請輸入機器短碼後重試。",
                        "Ursa status could not be checked. Enter the device code and retry.", "Ursa の状態を確認できません。デバイスコードを入力して再試行してください。"), InfoBarSeverity.Warning);
                    return;
                }

                Notify(L("正在读取本机机器短码…", "正在讀取本機機器短碼…",
                    "Reading this PC’s device code…", "この PC のデバイスコードを取得しています…"));
                var rescue = await UrsaActivatorCli.PrintRescueCodeAsync(activator, directory, cancellation);
                if (cancellation.IsCancellationRequested || !Current()) return;
                if (rescue.Status != UrsaActivatorCli.State.NotActivated ||
                    !UrsaActivatorCli.ValidRescueCode(rescue.RescueCode))
                {
                    Notify(L("无法读取机器短码，请输入短码后重试。", "無法讀取機器短碼，請輸入短碼後重試。",
                        "Could not read the device code. Enter it and retry.", "デバイスコードを読み取れません。入力して再試行してください。"), InfoBarSeverity.Warning);
                    return;
                }

                Notify(L("正在为本机申请一次性激活凭证…", "正在為本機申請一次性啟用憑證…",
                    "Requesting a one-time activation token…", "ワンタイム認証トークンを取得しています…"));
                string rescueCode = rescue.RescueCode!;
                var issued = await WorkshopActivationClient.IssueAsync(LauncherData.Http,
                    new Uri(LauncherAccountClient.DefaultAuthOrigin), LauncherAccountClient.AccessTokenFor(login),
                    rescueCode, cancellation);
                if (cancellation.IsCancellationRequested || !Current()) return;
                if (issued.ActivationToken is not null)
                {
                    // Keep the token in memory only for this call. Never display or persist it.
                    var token = issued.ActivationToken;
                    var activation = await UrsaActivatorCli.ActivateAsync(activator, directory, token, cancellation);
                    token = null;
                    if (cancellation.IsCancellationRequested || !Current()) return;
                    if (activation.Status == UrsaActivatorCli.State.Activated)
                    {
                        MarkActivated();
                        return;
                    }
                    Notify(L("Ursa 自动激活失败，请检查网络后重试。", "Ursa 自動啟用失敗，請檢查網路後重試。",
                        "Automatic Ursa activation failed. Check the network and retry.", "Ursa の自動認証に失敗しました。ネットワークを確認して再試行してください。"), InfoBarSeverity.Warning);
                    return;
                }

                Notify(ActivationMessage(issued.State), InfoBarSeverity.Warning);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                pending = false;
                if (!cancellation.IsCancellationRequested && !activated)
                    input.IsEnabled = true;
                if (!cancellation.IsCancellationRequested && !activated &&
                    WorkshopActivationClient.ValidCode(input.Text)) dialog.IsPrimaryButtonEnabled = true;
            }
        }
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (activated)
            {
                args.Cancel = false;
                return;
            }
            args.Cancel = true;
            if (pending || cancellation.IsCancellationRequested) return;
            pending = true;
            input.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
            Notify(L("正在申请一次性激活凭证…", "正在申請一次性啟用憑證…", "Requesting a one-time activation token…", "ワンタイム認証トークンを取得しています…"));
            try
            {
                using var online = new OnlineOperation(OnlineFeature.Workshop, cancellation);
                var result = await WorkshopActivationClient.IssueAsync(LauncherData.Http,
                    new Uri(LauncherAccountClient.DefaultAuthOrigin), LauncherAccountClient.AccessTokenFor(login), input.Text, cancellation);
                if (cancellation.IsCancellationRequested) return;
                if (!Current()) { dialog.Hide(); return; }
                if (result.ActivationToken is null)
                {
                    Notify(ActivationMessage(result.State), InfoBarSeverity.Warning);
                    return;
                }
                var activation = await UrsaActivatorCli.ActivateAsync(activator, directory,
                    result.ActivationToken, cancellation);
                if (cancellation.IsCancellationRequested || !Current()) return;
                if (activation.Status == UrsaActivatorCli.State.Activated)
                {
                    MarkActivated();
                    return;
                }
                Notify(L("Ursa 自动激活失败，请检查网络后重试。", "Ursa 自動啟用失敗，請檢查網路後重試。",
                    "Automatic Ursa activation failed. Check the network and try again.", "Ursa の自動認証に失敗しました。ネットワークを確認して再試行してください。"), InfoBarSeverity.Warning);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                pending = false;
                if (!cancellation.IsCancellationRequested && !activated)
                    input.IsEnabled = dialog.IsPrimaryButtonEnabled = true;
            }
        };
        dialog.Opened += async (_, _) =>
        {
            input.Focus(FocusState.Programmatic);
            await TrySilentActivationAsync();
        };
        dialog.Closing += (_, _) => lifetime.Cancel();
        try { await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", Current); }
        finally
        {
            lifetime.Cancel();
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
