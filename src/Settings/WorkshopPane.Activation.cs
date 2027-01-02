using ActivationState = LauncherVI.WorkshopActivationClient.Status;
using Outcome = LauncherVI.UrsaActivation.Outcome;
using Stage = LauncherVI.UrsaActivation.Stage;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    internal UrsaLicenseSession PackLicenses { get; set; } = new();

    private static bool CanShowPackActivation(WorkshopItem item) =>
        item is { Kind: "mod", Id: "community.ursa", Pack: { IsUrsa: true, ActivationProvider: "ursa" } };

    private string PackActivationLabel(WorkshopItem item) => CanShowPackActivation(item)
        ? PackText("检查并激活", "檢查並啟用授權", "Check and activate", "確認して認証") : "";

    private async Task ActivatePackAsync(WorkshopItem item, WorkshopInstalledRecord record, RowState state,
        LauncherSessionState.Snapshot login, Func<bool> current, Action<string>? report,
        UrsaLicenseSession? committedSession = null)
    {
        var session = committedSession ?? PackLicenses;
        var result = await CheckPackLicenseAsync(item, record, login, current, default, committedSession, () =>
        {
            state.Busy = true;
            state.Activity = null;
            state.Progress = 0;
            state.Message = WorkshopPackActivation.Checking(_language);
            if (current())
            {
                report?.Invoke(state.Message);
                RenderList();
            }
        });
        if (session.Lifetime.IsCancellationRequested || _lifetime.IsCancellationRequested ||
            !ReferenceEquals(session, PackLicenses) || (committedSession is null && !current())) return;
        state.Message = WorkshopPackActivation.Message(result, _language);
        state.IsError = result.State != Outcome.Activated;
        if (current()) report?.Invoke(state.Message);
    }

    private async Task<UrsaActivation.Result> CheckPackLicenseAsync(WorkshopItem item, WorkshopInstalledRecord record,
        LauncherSessionState.Snapshot login, Func<bool> current, CancellationToken cancellation,
        UrsaLicenseSession? committedSession = null, Action? started = null)
    {
        // Once the player has confirmed an install, the module owns its license check.
        // Page and search changes only affect which view can receive the result.
        var licenses = committedSession ?? PackLicenses;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, licenses.Lifetime, cancellation);
        bool Current() => !lifetime.IsCancellationRequested && ReferenceEquals(licenses, PackLicenses) &&
            (committedSession is not null || current());
        var trace = WorkshopPackActivation.NewTrace(committedSession is null
            ? UrsaActivation.Origin.Manual : UrsaActivation.Origin.Core);
        if (!Current())
        {
            trace.Report(Stage.Cancelled);
            return new(Outcome.Changed);
        }
        using var operation = _deployment.TryEnter();
        if (operation is null)
        {
            trace.Report(Stage.Busy);
            return new(Outcome.Busy);
        }

        started?.Invoke();
        var result = await WorkshopPackActivation.RunAsync(item, record, licenses, login, Current, lifetime.Token, trace);
        return Current() ? result : new(Outcome.Changed);
    }
}

// Both the workshop and the deployment wizard hold their own exclusive operation.
// Neither a catalog nor the UI can supply a helper path, provider URL or credential.
internal static class WorkshopPackActivation
{
    internal static UrsaActivation.Trace NewTrace(UrsaActivation.Origin origin) =>
        new(origin, message => Engine.LauncherLog.Write("workshop", message));

    internal static string Checking(string language) => LauncherWorkshopStore.Loc(language,
        "正在检查 Ursa 授权…", "正在檢查 Ursa 授權…", "Checking the Ursa license…", "Ursa の認証を確認しています…");

    internal static string Notice(WorkshopPack pack, string language) =>
        !LauncherWorkshopStore.IsolatedUrsaCore(pack.Components[0].Version) ? Unsupported(language) :
        LauncherWorkshopStore.Loc(language,
            "安装、更新或修复核心后，启动器会自动检查授权。首次激活会联网提交机器短码和匿名订单号，每个账号限 5 台设备。",
            "安裝、更新或修復核心後，啟動器會自動檢查授權。首次啟用會連線提交機器短碼與匿名訂單編號，每個帳號限 5 台裝置。",
            "Launcher VI checks the license after installing, updating or repairing the core. First activation sends a device code and anonymous order ID online. Limit of 5 devices per account.",
            "コアのインストール、更新、修復後に認証状態を自動確認します。初回認証時に端末コードと匿名の注文番号をオンラインで送信します。1 アカウントにつき 5 台までです。");

    private static string Unsupported(string language) => LauncherWorkshopStore.Loc(language,
        "此版本的 Ursa 核心不支持自动激活。请在工坊更新核心后重试。",
        "此版本的 Ursa 核心不支援自動啟用。請在工作坊更新核心後重試。",
        "This Ursa core does not support automatic activation. Update the core in Workshop and try again.",
        "この Ursa コアは自動認証に対応していません。ワークショップでコアを更新してから再試行してください。");

    internal static async Task<UrsaActivation.Result> RunAsync(WorkshopItem item, WorkshopInstalledRecord record,
        UrsaLicenseSession licenses, LauncherSessionState.Snapshot login, Func<bool> current, CancellationToken cancellation,
        UrsaActivation.Trace trace)
    {
        bool SignedIn() => LauncherAccountClient.AccessTokenFor(login) is not null;
        async Task<WorkshopActivationClient.Result> IssueAsync(string code, CancellationToken token)
        {
            using var online = new OnlineOperation(OnlineFeature.Workshop, token);
            return await WorkshopActivationClient.IssueAsync(LauncherData.Http,
                new Uri(LauncherAccountClient.DefaultAuthOrigin), LauncherAccountClient.AccessTokenFor(login), code, token);
        }

        trace.Report(Stage.Start);
        UrsaActivation.Result result;
        try
        {
            using var verified = await Task.Run(() =>
                UrsaLicenseSession.LockInstalledActivator(item, record, cancellation), cancellation);
            result = verified is null ? new(Outcome.InvalidFiles) :
                await UrsaActivation.RunVerifiedAsync(record, licenses, current, SignedIn, IssueAsync, cancellation, trace: trace);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            trace.Report(Stage.Cancelled);
            throw;
        }
        // Never forward vendor output, process arguments or provider exceptions to the batch log.
        catch (Exception) { result = new(Outcome.Failed); }
        trace.Report(Stage.Complete, issue: result.IssueStatus, outcome: result.State);
        return result;
    }

    internal static string Message(UrsaActivation.Result result, string language)
    {
        string L(string cn, string tw, string en, string ja) => LauncherWorkshopStore.Loc(language, cn, tw, en, ja);
        return result.State switch
        {
            Outcome.Activated => L("Ursa 已在本机激活。", "Ursa 已在本機啟用。",
                "Ursa is activated on this PC.", "Ursa はこの PC で認証済みです。"),
            Outcome.Unsupported => Unsupported(language),
            Outcome.Busy => L("启动或安装操作正在进行，请稍后重试。", "啟動或安裝作業正在進行，請稍後重試。",
                "A launch or installation is in progress. Try again later.", "起動またはインストール中です。後でもう一度お試しください。"),
            Outcome.InvalidFiles => L("无法验证安装位置或激活工具，请在 Mod 管理中修复核心。",
                "無法驗證安裝位置或啟用工具，請在 Mod 管理中修復核心。",
                "Could not verify the installation or activator. Repair the core in Mods.",
                "インストール先または認証ツールを確認できません。Mod 管理でコアを修復してください。"),
            Outcome.Changed => L("安装状态已改变，请重新检查授权。", "安裝狀態已變更，請重新檢查授權。",
                "Installation changed. Check the license again.", "インストール状態が変わりました。認証を再確認してください。"),
            Outcome.WriteFailed => L("授权未能同步到游戏目录。请检查写入权限后再点「检查并激活」。",
                "授權未能同步到遊戲目錄。請檢查寫入權限後再點「檢查並啟用授權」。",
                "Could not sync the license. Check folder permissions, then choose Check and activate.",
                "認証情報を同期できません。書き込み権限を確認してから「確認して認証」を選んでください。"),
            _ => result.IssueStatus switch
            {
                ActivationState.SignIn => L("请登录 Launcher VI 后开始激活。", "請登入 Launcher VI 後開始啟用。",
                    "Sign in to Launcher VI to start activation.", "Launcher VI にログインして認証を開始してください。"),
                ActivationState.DeviceLimit => L("此账号已绑定五台设备，暂时无法继续绑定。", "此帳號已綁定五台裝置，暫時無法繼續綁定。",
                    "This account already has five linked devices.", "このアカウントには 5 台のデバイスが登録されています。"),
                ActivationState.RateLimited => L("请求过于频繁，请稍后再试。", "請求過於頻繁，請稍後再試。",
                    "Too many requests. Try again later.", "リクエストが多すぎます。しばらくしてから再試行してください。"),
                ActivationState.Quota => L("今日激活额度已用完，请改日再试。", "今日啟用額度已用完，請改日再試。",
                    "Today’s activation quota is exhausted. Try again another day.", "本日の認証上限に達しました。後日お試しください。"),
                ActivationState.Unavailable => L("激活服务暂未开放，请稍后再试。", "啟用服務暫未開放，請稍後再試。",
                    "Activation service is unavailable. Try later.", "認証サービスを利用できません。後でもう一度お試しください。"),
                _ => L("暂未确认 Ursa 授权，请稍后在 Mod 管理中选择「检查并激活」。",
                    "暫未確認 Ursa 授權，請稍後在 Mod 管理中選擇「檢查並啟用授權」。",
                    "Could not confirm the Ursa license. Try Check and activate in Mods later.",
                    "Ursa の認証を確認できません。後で Mod 管理から「確認して認証」を選んでください。"),
            },
        };
    }
}
