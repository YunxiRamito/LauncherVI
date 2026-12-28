using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using ActivationState = LauncherVI.WorkshopActivationClient.Status;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private bool CanShowPackActivation(WorkshopItem item) => item.Pack?.ActivationProvider == "ursa";

    private string PackActivationLabel(WorkshopItem item) => CanShowPackActivation(item)
        ? LauncherWorkshopStore.Loc(_language, "领取或找回卡密", "領取或找回卡密", "Get key", "キーを取得")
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
        var directory = LauncherWorkshopStore.UrsaInstallDirectory(build);
        var activator = Path.Combine(directory, "Ursa_卡密激活器.exe");
        var license = Path.Combine(directory, "mods", "ursa_4s", "ursa_seat.lic");

        var instructions = LauncherDialog.Text(L(
            "打开 Ursa_卡密激活器.exe 或在游戏中按 F3，查看这台电脑的机器短码。",
            "開啟 Ursa_卡密激活器.exe 或在遊戲中按 F3，查看這台電腦的機器短碼。",
            "Open Ursa_卡密激活器.exe or press F3 in the game to find this PC’s device code.",
            "Ursa_卡密激活器.exe を開くか、ゲーム内で F3 を押してこの PC のデバイスコードを確認します。"), DialogTheme);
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
            "点击领取后，Launcher VI 会将短码和匿名订单编号提交给 Ursa。首次领取将绑定这台电脑，再次领取会找回原卡密。",
            "點選領取後，Launcher VI 會將短碼和匿名訂單編號提交給 Ursa。首次領取將綁定這台電腦，再次領取會找回原卡密。",
            "Get key sends this code and an anonymous order ID to Ursa. Your first request links this PC to your account. Later requests recover the same key.",
            "取得時に Launcher VI がコードと匿名の注文番号を Ursa に送ります。初回はこの PC を登録し、次回からは同じキーを取得します。"), DialogTheme);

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
            "检测到本地授权文件。请在 Ursa 中确认是否有效，已激活时无需再领取。",
            "偵測到本機授權檔案。請在 Ursa 中確認是否有效，已啟用時無需再領取。",
            "A local license file exists. Check it in Ursa. If already activated, you can close this dialog.",
            "ライセンスファイルがあります。Ursa で有効か確認してください。認証済みなら再取得は不要です。"));

        var reveal = new CheckBox { Content = L("显示卡密", "顯示卡密", "Show key", "キーを表示") };
        var copy = new Button { Content = L("复制卡密", "複製卡密", "Copy key", "キーをコピー") };
        var displayed = LauncherDialog.Text("", DialogTheme, monospace: true);
        displayed.IsTextSelectionEnabled = false;
        AutomationProperties.SetAutomationId(reveal, "WorkshopActivationReveal");
        AutomationProperties.SetAutomationId(copy, "WorkshopActivationCopy");
        var cardPanel = new StackPanel
        {
            Spacing = 8, Visibility = Visibility.Collapsed, Children = { displayed, reveal, copy },
        };
        var body = new StackPanel { Spacing = 12, Children = { instructions, locate, input, privacy, notice, cardPanel } };
        if (_animateDetails && !new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
            LauncherButtonMotion.AttachFade(cardPanel, 167);

        var dialog = WorkshopForm("WorkshopActivationDialog", L("激活 Ursa", "啟用 Ursa", "Activate Ursa", "Ursa の認証"),
            body, PackActivationLabel(item));
        dialog.CloseButtonText = T("close", "关闭");
        dialog.IsPrimaryButtonEnabled = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        var cancellation = lifetime.Token;
        string? card = null;
        bool pending = false;
        bool Current() => !cancellation.IsCancellationRequested && IsLoaded && LauncherAccountClient.AccessTokenFor(login) != null;
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
            !pending && card is null && WorkshopActivationClient.ValidCode(input.Text);
        reveal.Click += (_, _) => displayed.Text = reveal.IsChecked == true && Current() && card is not null
            ? card : "••••-••••-••••";
        copy.Click += (_, _) =>
        {
            if (!Current() || card is null) return;
            try
            {
                var data = new DataPackage();
                data.SetText(card);
                if (Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
                {
                    Notify(L("已复制，请粘贴到 Ursa 激活器完成激活。", "已複製，請貼到 Ursa 啟用工具完成啟用。",
                        "Copied. Paste into the Ursa activator to finish.", "コピーしました。Ursa 認証ツールに貼り付けてください。"));
                    return;
                }
            }
            catch (Exception) { /* Never record clipboard data or exception details. */ }
            Notify(L("复制失败，请显示卡密后手动输入。", "複製失敗，請顯示卡密後手動輸入。",
                "Could not copy. Show the key and enter it manually.", "コピーできません。キーを表示して手動で入力してください。"), InfoBarSeverity.Warning);
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (pending || card is not null || cancellation.IsCancellationRequested) return;
            pending = true;
            input.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
            Notify(L("正在申请卡密…", "正在申請卡密…", "Requesting key…", "キーを取得しています…"));
            try
            {
                using var online = new OnlineOperation(OnlineFeature.Workshop, cancellation);
                var result = await WorkshopActivationClient.IssueAsync(LauncherData.Http,
                    new Uri(LauncherAccountClient.DefaultAuthOrigin), LauncherAccountClient.AccessTokenFor(login), input.Text, cancellation);
                if (cancellation.IsCancellationRequested) return;
                if (!Current()) { dialog.Hide(); return; }
                if (result.Card is null)
                {
                    Notify(ActivationMessage(result.State), InfoBarSeverity.Warning);
                    return;
                }
                card = result.Card;
                displayed.Text = "••••-••••-••••";
                cardPanel.Visibility = Visibility.Visible;
                privacy.Visibility = input.Visibility = Visibility.Collapsed;
                dialog.PrimaryButtonText = "";
                Notify(ActivationMessage(result.State), InfoBarSeverity.Success);
                copy.Focus(FocusState.Programmatic);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                pending = false;
                if (!cancellation.IsCancellationRequested && card is null)
                    input.IsEnabled = dialog.IsPrimaryButtonEnabled = true;
            }
        };
        dialog.Opened += (_, _) => input.Focus(FocusState.Programmatic);
        dialog.Closing += (_, _) => lifetime.Cancel();
        try { await LauncherDialog.TryShowSerializedAsync(dialog, "workshop", Current); }
        finally
        {
            lifetime.Cancel();
            card = null;
            displayed.Text = input.Text = "";
        }
    }

    private string ActivationMessage(ActivationState state)
    {
        string L(string cn, string tw, string en, string ja) => LauncherWorkshopStore.Loc(_language, cn, tw, en, ja);
        return state switch
        {
            ActivationState.Issued => L("已领取本机卡密，请在 Ursa 激活器中完成激活。", "已領取本機卡密，請在 Ursa 啟用工具中完成啟用。",
                "Key issued. Enter it in the Ursa activator to finish.", "キーを取得しました。Ursa 認証ツールに入力してください。"),
            ActivationState.Recovered => L("已找回原卡密，请在 Ursa 激活器中完成激活。", "已找回原卡密，請在 Ursa 啟用工具中完成啟用。",
                "Original key recovered. Enter it in the Ursa activator.", "元のキーを取得しました。Ursa 認証ツールに入力してください。"),
            ActivationState.SignIn => L("请登录 Launcher VI 后领取卡密。", "請登入 Launcher VI 後領取卡密。",
                "Sign in to Launcher VI to request a key.", "Launcher VI にログインしてキーを取得してください。"),
            ActivationState.InvalidCode => L("机器短码无效，请核对后重试。", "機器短碼無效，請核對後重試。",
                "Check the device code and try again.", "デバイスコードを確認して再試行してください。"),
            ActivationState.DeviceLimit => L("此账号已绑定其他设备，请联系维护者换机。", "此帳號已綁定其他裝置，請聯絡維護者更換裝置。",
                "Another device is linked. Contact support to switch devices.", "他のデバイスに登録済みです。変更は管理者にご相談ください。"),
            ActivationState.RateLimited => L("请求过于频繁，请稍后再试。", "請求過於頻繁，請稍後再試。",
                "Too many requests. Try again later.", "リクエストが多すぎます。しばらくしてから再試行してください。"),
            ActivationState.Quota => L("今日发卡额度已用完，请改日再试。", "今日發卡額度已用完，請改日再試。",
                "Daily key limit reached. Try another day.", "本日の発行上限に達しました。後日お試しください。"),
            ActivationState.Unavailable => L("发卡服务暂未开放，请稍后再试。", "發卡服務暫未開放，請稍後再試。",
                "Key issuance is unavailable. Try later.", "現在キーを発行できません。後でもう一度お試しください。"),
            _ => L("无法确认领取结果，请稍后用相同短码重试。", "無法確認領取結果，請稍後用相同短碼重試。",
                "Could not confirm issuance. Try the same code later.", "発行を確認できません。同じコードで後ほど再試行してください。"),
        };
    }
}
