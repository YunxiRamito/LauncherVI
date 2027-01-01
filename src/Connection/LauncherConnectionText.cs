using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

internal static class LauncherConnectionText
{
    private static readonly Dictionary<string, (string Zh, string Hant, string En, string Ja)> Strings = new()
    {
        ["siteRouteTitle"] = ("连接源", "連線來源", "Connection source", "接続先"),
        ["siteIpDirectLabel"] = ("IP 直连（受限）", "IP 直連（受限）", "Direct IP (limited)", "IP 直接接続（制限あり）"),
        ["siteRouteHint"] = ("用于官网、在线人数、弹幕、账号和官方 AI。自动模式下，三个域名都无法连接时才尝试 IP 直连，域名恢复后自动切回。", "用於官網、線上人數、彈幕、帳號和官方 AI。自動模式下，三個網域都無法連線時才嘗試 IP 直連，網域恢復後自動切回。", "Used for the website, online count, danmaku, account and official AI. Automatic mode uses direct IP only when all three domains are unreachable and switches back when one recovers.", "公式サイト、オンライン人数、弾幕、アカウント、公式 AI に使用します。自動選択では、3 つのドメインすべてに接続できない場合にのみ IP 直接接続を試し、いずれかが復旧すると自動で戻ります。"),
        ["siteRunTest"] = ("测试连接源延迟", "測試連線來源延遲", "Test connection source latency", "接続先の遅延を測定"),
        ["siteTestInProgress"] = ("正在测试连接源和在线目录…", "正在測試連線來源和線上目錄…", "Testing connections and online catalogs…", "接続先とオンラインカタログを確認中…"),
        ["catalogPartial"] = ("部分可用", "部分可用", "Partially available", "一部利用可能"),
        ["catalogReachable"] = ("可用", "可用", "Available", "接続可"),
        ["catalogStatus"] = ("仓库 {0} · 工坊 {1} · 主题 {2}", "儲存庫 {0} · 工坊 {1} · 主題 {2}", "Repositories {0} · Workshop {1} · Themes {2}", "リポジトリ {0} · ワークショップ {1} · テーマ {2}"),
        ["siteTestComplete"] = ("测速完成，{0}/{1} 个连接源可用。", "測試完成，{0}/{1} 個連線來源可用。", "Test complete. {0} of {1} connection sources reachable.", "測定完了。{1} 件中 {0} 件の接続先に接続できました。"),
        ["routeTitle"] = ("仓库下载源", "儲存庫下載來源", "Repository download source", "リポジトリのダウンロード元"),
        ["routeHint"] = ("用于所有仓库的版本包、依赖和可选组件。R2 不限流量。CC 按 IP 统计每周用量，访客限 1500 MB，登录后限 3000 MB，北京时间周一 00:00 重置。", "用於所有儲存庫的版本套件、相依檔案和選用元件。R2 不限流量。CC 按 IP 統計每週用量，訪客限 1500 MB，登入後限 3000 MB，北京時間週一 00:00 重設。", "Applies to all repository releases, dependencies and optional components. R2 has no data cap. CC counts weekly usage per IP. The limit is 1500 MB for guests and 3000 MB when signed in. It resets on Mondays at 00:00 Beijing time.", "すべてのリポジトリの配布ファイル、依存ファイル、オプションに適用します。R2 は無制限です。CC の週間利用量は IP ごとに集計され、上限はゲストで 1500 MB、ログイン時は 3000 MB です。毎週月曜 00:00（北京時間）にリセットされます。"),
        ["quotaLoading"] = ("正在查询 CC 本周用量…", "正在查詢 CC 本週用量…", "Checking this week’s CC usage…", "今週の CC 使用量を確認中…"),
        ["quotaUsage"] = ("CC 本周已用 {0} / {1}", "CC 本週已用 {0} / {1}", "CC usage this week · {0} / {1}", "今週の CC 使用量 · {0} / {1}"),
        ["quotaReset"] = ("下次重置时间为 {0}（北京时间）。", "下次重設時間為 {0}（北京時間）。", "Resets on {0} Beijing time.", "{0}（北京時間）にリセットされます。"),
        ["quotaUnavailable"] = ("暂时无法查询 CC 用量。", "暫時無法查詢 CC 用量。", "CC usage is currently unavailable.", "現在、CC の使用量を確認できません。"),
        ["quotaOffline"] = ("恢复在线后可查看 CC 用量。", "恢復連線後可查看 CC 用量。", "Go online to check CC usage.", "オンラインに戻ると CC の使用量を確認できます。"),
        ["quotaExhausted"] = ("本周额度已用尽。", "本週額度已用盡。", "Weekly limit reached.", "今週の上限に達しました。"),
        ["quotaAutomatic"] = ("自动模式可改用 R2 下载。", "自動模式可改用 R2 下載。", "Automatic mode can use R2 instead.", "自動選択では R2 を利用できます。"),
        ["quotaManual"] = ("请切换到 R2 下载。", "請切換到 R2 下載。", "Switch to R2 to download.", "ダウンロード元を R2 に切り替えてください。"),
        ["quotaRefused"] = ("CC 本周剩余流量不足或请求过于频繁。请在连接设置中切换到 R2，或稍后重试。", "CC 本週剩餘流量不足或請求過於頻繁。請在連線設定中切換到 R2，或稍後重試。", "CC has too little data left this week or has received too many requests. Switch to R2 in Connection settings or try again later.", "CC の今週の残量が不足しているか、リクエストが集中しています。接続設定で R2 に切り替えるか、しばらくしてから再試行してください。"),
        ["runTest"] = ("测试下载源延迟", "測試下載來源延遲", "Test download source latency", "ダウンロード元の遅延を測定"),
        ["autoTitle"] = ("自动选择最佳路线", "自動選擇最佳路線", "Automatically select the best route", "最適な接続先を自動で選ぶ"),
        ["autoLockedHint"] = ("已开启自动选择。上方显示测速首选，关闭自动选择后可手动指定。", "已開啟自動選擇。上方顯示測速首選，關閉自動選擇後可手動指定。", "The preferred route from the latency test is shown above. Turn off automatic selection to choose manually.", "測定結果に基づく優先ルートを表示しています。自動選択をオフにすると手動で選択できます。"),
        ["downloadAuto"] = ("自动选择（推荐）", "自動選擇（建議）", "Automatic (recommended)", "自動選択（推奨）"),
        ["downloadAutoHint"] = ("当前优先使用 {0}。启动器会根据连通性和近期下载速度自动选源。", "目前優先使用 {0}。啟動器會依連線狀況和近期下載速度自動選擇來源。", "{0} is currently preferred. The launcher chooses a source based on availability and recent download speeds.", "現在は {0} を優先します。接続状況と最近のダウンロード速度に応じて自動で選択します。"),
        ["downloadManualHint"] = ("新下载将只使用 {0}，不会自动切换。", "新下載將只使用 {0}，不會自動切換。", "New downloads will use only {0}. The launcher won’t switch sources automatically.", "新しいダウンロードには {0} のみを使います。自動では切り替わりません。"),
        ["download.route.current"] = ("{0} · {1}", "{0} · {1}", "{0} · {1}", "{0} · {1}"),
        ["download.route.switched"] = ("已切换至 {0} · {1}", "已切換至 {0} · {1}", "Switched to {0} · {1}", "{0} に切り替えました · {1}"),
        ["autoFallbackHint"] = ("自动选择已开启：暂无可用测速结果，先用你保存的手动首选，手动选择已锁定。", "自動選擇已開啟：目前沒有可用的測試結果，先用你儲存的手動首選，手動選擇已鎖定。", "Automatic selection is on: no usable test result yet, so your saved manual choice is used. Manual selection is locked.", "自動選択がオンですが、有効な測定結果がありません。保存した手動選択を使用し、手動選択はロックされています。"),
        ["testInProgress"] = ("正在测试各下载源…", "正在測試各下載來源…", "Testing download sources…", "ダウンロード元を測定中…"),
        ["testComplete"] = ("延迟测试完成，已连通 {0}/{1} 个下载源。", "延遲測試完成，已連上 {0}/{1} 個下載來源。", "Latency test complete. {0} of {1} download sources reachable.", "遅延測定が完了しました。{1} 件中 {0} 件のダウンロード元に接続できました。"),
        ["testNotRun"] = ("未测速", "尚未測試", "Not tested", "未測定"),
        ["testTimeout"] = ("超时", "逾時", "Timed out", "タイムアウト"),
        ["testUnavailable"] = ("不可用", "無法使用", "Unavailable", "接続不可"),
        ["proxyTitle"] = ("代理设置", "Proxy 設定", "Proxy settings", "プロキシ設定"),
        ["proxyHint"] = ("先选择代理模式，再决定哪些启动器请求使用它。不修改系统或浏览器的代理。", "先選擇 Proxy 模式，再決定哪些啟動器請求使用它。不會變更系統或瀏覽器的 Proxy。", "Choose a proxy mode, then choose which Launcher requests use it. This does not change system or browser settings.", "プロキシの種類と、適用する Launcher の通信を選びます。システムやブラウザーの設定は変更しません。"),
        ["proxyDisabled"] = ("关闭代理（直连）", "關閉 Proxy（直接連線）", "No proxy (direct connection)", "プロキシを使用しない（直接接続）"),
        ["proxySystem"] = ("系统代理", "系統 Proxy", "System proxy", "システムプロキシ"),
        ["proxyCustom"] = ("自定义代理", "自訂 Proxy", "Custom proxy", "カスタムプロキシ"),
        ["proxyProtocol"] = ("代理协议", "Proxy 通訊協定", "Proxy protocol", "プロキシプロトコル"),
        ["proxyHost"] = ("代理地址", "Proxy 位址", "Proxy host", "プロキシホスト"),
        ["proxyPort"] = ("端口", "連接埠", "Port", "ポート"),
        ["proxyInvalid"] = ("请输入主机名或 IP，以及 1–65535 的端口。不支持账号、密码或 URL。", "請輸入主機名稱或 IP，以及 1–65535 的連接埠。不支援帳號、密碼或網址。", "Enter a hostname or IP and a port from 1 to 65535. Usernames, passwords and URLs are not supported.", "ホスト名または IP アドレスと、1～65535 のポートを入力してください。ユーザー名・パスワード・URL は指定できません。"),
        ["proxyDownloads"] = ("使用代理进行下载加速", "使用 Proxy 加速下載", "Use proxy to speed up downloads", "プロキシでダウンロードを高速化"),
        ["proxyDownloadsHint"] = ("适用于 R2、仓库目录、工坊包、主题及启动器更新等。CC 仓库下载始终直连。", "適用於 R2、儲存庫目錄、工作坊套件、主題和啟動器更新等。CC 儲存庫下載一律直接連線。", "Applies to R2, repository catalogs, workshop packages, themes and launcher updates. CC repository downloads always connect directly.", "R2、リポジトリ一覧、ワークショップのパッケージ、テーマ、ランチャーの更新などに適用します。CC からのリポジトリのダウンロードは常に直接接続します。"),
        ["proxyWebsite"] = ("使用代理对网站加速", "使用 Proxy 加速網站", "Use proxy to speed up website requests", "プロキシでサイトへの通信を高速化"),
        ["proxyWebsiteHint"] = ("用于站点测速、公开数据、官方 AI 和工坊目录等请求。不更改外部浏览器的代理。", "用於網站測速、公開資料、官方 AI 和工作坊目錄等請求。不變更外部瀏覽器的 Proxy。", "Applies to site tests, public data, official AI and the workshop catalog. Your browser’s proxy settings stay unchanged.", "サイトの速度測定、公開データ、公式 AI、ワークショップの一覧などに適用します。外部ブラウザーのプロキシ設定は変更しません。"),
        ["saveError"] = ("本次运行已生效，但未能保存。", "本次執行已套用，但無法儲存。", "Applied for now, but could not save the settings.", "設定は適用されましたが、保存できませんでした。"),
        ["on"] = ("开启", "開啟", "On", "オン"),
        ["off"] = ("关闭", "關閉", "Off", "オフ"),
    };

    internal static string WithTransfer(string language, string text, RepositoryProgressValue value)
    {
        if (value.Source.Length == 0) return text;
        string detail = value.Speed > 0 ? Engine.LauncherPaths.FormatBytes(value.Speed) + "/s" : text;
        string status = string.Format(Get(language, value.Switched ? "download.route.switched" : "download.route.current"),
            value.Source, detail);
        return value.Speed > 0 ? $"{status} · {text}" : status;
    }

    internal static string Get(string language, string key)
    {
        var values = Strings[key];
        return language switch { "zh-Hant" => values.Hant, "en" => values.En, "ja" => values.Ja, _ => values.Zh };
    }
}
