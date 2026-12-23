namespace BetterRadio.Quick;

internal static class Localizer
{
    internal static readonly Dictionary<string, string[]> Labels = new()
    {
        ["status"] = ["电台状态", "電台狀態", "Radio status", "ラジオの状態"],
        ["refresh"] = ["刷新信息", "重新整理資訊", "Refresh", "情報を更新"],
        ["more"] = ["电台选项", "電台選項", "Radio options", "ラジオのオプション"],
        ["about"] = ["关于电台", "關於電台", "About the radio", "ラジオについて"],
        ["shortcut"] = ["快捷键", "快速鍵", "Hotkey", "ホットキー"],
        ["connected"] = ["网易云音乐 · 已登录", "網易雲音樂 · 已登入", "NetEase Cloud Music · Signed in", "NetEase Cloud Music · ログイン済み"],
        ["listen"] = ["进游戏，打开电台听歌", "進遊戲，開啟電台聽歌", "Select the radio in game", "ゲームでラジオを選択"],
        ["loginHint"] = ["登录后，在游戏里听歌", "登入後，在遊戲裡聽歌", "Sign in to listen in game", "ログインしてゲームで音楽を聴く"],
        ["repairing"] = ["正在修复电台…", "正在修復電台…", "Repairing the radio…", "ラジオを修復中…"],
        ["requested"] = ["本局点播歌单", "本局點播歌單", "Requested playlist", "今回のプレイリスト"],
        ["startWith"] = ["从《{0}》听起", "從《{0}》聽起", "Start with {0}", "「{0}」から再生"],
        ["waiting"] = ["等待接口连接…", "等待介面連線…", "Connecting to the radio…", "ラジオに接続中…"],
        ["installed"] = ["Mod 已安装", "Mod 已安裝", "Mod installed", "Mod 導入済み"],
        ["manageMod"] = ["管理 Mod", "管理 Mod", "Manage mod", "Mod を管理"],
        ["helperMissing"] = ["缺少电台助手，请重新安装配套插件。", "缺少電台助手，請重新安裝配套外掛。", "Radio helper missing. Reinstall the companion plugin.", "ラジオヘルパーがありません。連携プラグインを再インストールしてください。"],
        ["helperInvalid"] = ["电台助手校验失败，已停止连接。", "電台助手驗證失敗，已停止連線。", "Radio helper verification failed. Connection blocked.", "ラジオヘルパーを検証できないため、接続を中止しました。"],
        ["helperUnavailable"] = ["无法连接电台助手，请稍后刷新。", "無法連線到電台助手，請稍後重新整理。", "Can’t reach the radio helper. Refresh to try again.", "ラジオヘルパーに接続できません。後で更新してください。"],
        ["handoff"] = ["尚未确认电台助手已退出。", "尚未確認電台助手已結束。", "Waiting for the radio helper to exit.", "ラジオヘルパーの終了を確認できていません。"],
        ["observing"] = ["正在确认游戏状态，暂不读取账号。", "正在確認遊戲狀態，暫不讀取帳號。", "Checking game status before accessing your account.", "ゲームの状態を確認するまでアカウント情報は読み込みません。"],
        ["gameOnly"] = ["请在游戏内查看电台和账号。", "請在遊戲內查看電台與帳號。", "Check the radio and your account in the game.", "ラジオとアカウントはゲーム内で確認してください。"],
        ["accountBusy"] = ["电台正在使用账号，请稍后再试。", "電台正在使用帳號，請稍後再試。", "Radio account in use. Try again later.", "アカウントは使用中です。後でお試しください。"],
        ["profileUnavailable"] = ["暂时无法访问电台账号资料，请检查目录权限或稍后重试。", "暫時無法存取電台帳號資料，請檢查目錄權限或稍後重試。", "Can’t access radio account data. Check folder permissions or try again later.", "ラジオのアカウント情報にアクセスできません。フォルダーの権限を確認するか、後でお試しください。"],
        ["accountUnknown"] = ["暂时无法确认登录状态，请稍后刷新。", "暫時無法確認登入狀態，請稍後重新整理。", "Sign-in status unavailable. Refresh to try again.", "ログイン状態を確認できません。後で更新してください。"],
        ["unknown"] = ["待确认", "待確認", "Unconfirmed", "確認中"],
        ["conflict"] = ["请先核对文件归属", "請先核對檔案歸屬", "Check file ownership", "ファイルの所有元を確認してください"],
        ["absent"] = ["未安装 Mod", "未安裝 Mod", "Mod not installed", "Mod 未導入"],
        ["elsewhere"] = ["当前版本未安装 Mod", "目前版本未安裝 Mod", "Mod missing for this build", "このバージョンでは Mod 未導入"],
        ["install"] = ["去创意工坊安装 Mod", "前往創意工坊安裝 Mod", "Install mod from Workshop", "ワークショップで Mod を導入"],
        ["disabled"] = ["已停用", "已停用", "Disabled", "無効"],
        ["manage"] = ["管理", "管理", "Manage", "管理"],
        ["busy"] = ["正在使用，请稍后再试", "正在使用，請稍後再試", "Busy. Try again later.", "使用中です。後でお試しください"],
        ["unavailable"] = ["文件缺失，暂无法修复此版本", "檔案缺失，暫無法修復此版本", "Missing files. Repair unavailable for this version.", "ファイルが不足し、この版は修復できません"],
        ["missing"] = ["文件缺失或损坏", "檔案缺失或損壞", "Missing or damaged files", "ファイルが不足または破損しています"],
        ["repair"] = ["一键修复", "一鍵修復", "Repair", "修復"],
        ["restored"] = ["文件已恢复", "檔案已恢復", "Files restored", "ファイルを復元しました"],
        ["stopped"] = ["等待游戏启动", "等待遊戲啟動", "Waiting for the game", "ゲームの起動待ち"],
        ["starting"] = ["正在加载", "正在載入", "Loading", "読み込み中"],
        ["loaded"] = ["电台已加载", "電台已載入", "Radio loaded", "読み込み完了"],
        ["ready"] = ["电台已就绪", "電台已就緒", "Radio ready", "ラジオ準備完了"],
        ["error"] = ["电台服务异常", "電台服務異常", "Radio service error", "ラジオのエラー"],
        ["mismatch"] = ["联动版本不兼容", "連動版本不相容", "Incompatible service version", "連携バージョンが一致しません"],
        ["changed"] = ["内容已变化，请刷新后重试", "內容已變更，請重新整理後重試", "Data changed. Refresh and try again.", "内容が変更されました。更新後に再試行してください"],
        ["unconfirmed"] = ["结果待确认", "結果待確認", "Result unconfirmed", "結果は未確認です"],
        ["failed"] = ["操作失败", "操作失敗", "Action failed", "操作に失敗しました"],
        ["cancelled"] = ["已取消", "已取消", "Cancelled", "キャンセルしました"],
        ["cancel"] = ["取消", "取消", "Cancel", "キャンセル"],
        ["login"] = ["扫码登录", "掃碼登入", "Sign in with QR", "QR コードでログイン"],
        ["loginMusic"] = ["扫码登录网易云音乐", "掃碼登入網易雲音樂", "NetEase Cloud Music QR sign-in", "NetEase Cloud Music にログイン"],
        ["add"] = ["添加账号", "新增帳號", "Add account", "アカウントを追加"],
        ["expired"] = ["登录已过期，请在游戏内重新登录。", "登入已過期，請在遊戲內重新登入。", "Session expired. Sign in again in the game.", "ログインの期限が切れました。ゲーム内で再度ログインしてください。"],
        ["signedOut"] = ["未登录", "未登入", "Signed out", "未ログイン"],
        ["scan"] = ["请使用网易云音乐扫码", "請使用網易雲音樂掃碼", "Scan with NetEase Cloud Music", "NetEase Cloud Music で読み取ってください"],
        ["scanned"] = ["已扫码，请在手机上确认", "已掃碼，請在手機上確認", "Scanned. Confirm on your phone.", "読み取り済み。スマホで承認してください"],
        ["verifying"] = ["正在核实账号", "正在核實帳號", "Verifying account", "アカウントを確認中"],
        ["retry"] = ["重试验证", "重試驗證", "Retry verification", "再確認"],
        ["verification"] = ["暂时无法核实账号。用本次授权重试吗？", "暫時無法核實帳號。用本次授權重試嗎？", "Could not verify your account. Retry with the same authorization?", "確認できませんでした。同じ認証で再試行しますか？"],
        ["qrExpired"] = ["二维码已过期，请重新扫码", "QR Code 已過期，請重新掃碼", "QR code expired. Start sign-in again.", "QR コードの期限が切れました。再度ログインしてください"],
        ["switch"] = ["切换账号", "切換帳號", "Switch account", "アカウント切替"],
        ["switchHint"] = ["切换会影响此用户正在玩的电台，确定继续吗？", "切換會影響此使用者正在玩的電台，確定繼續嗎？", "Switching affects this user’s current radio playback. Continue?", "再生中のラジオにも影響します。切り替えますか？"],
        ["logout"] = ["退出登录", "登出", "Sign out", "ログアウト"],
        ["logoutHint"] = ["退出当前账号并停止播放吗？", "登出目前帳號並停止播放嗎？", "Sign out and stop playback?", "ログアウトして再生を停止しますか？"],
        ["remove"] = ["移除账号", "移除帳號", "Remove account", "アカウントを削除"],
        ["removeHint"] = ["移除此账号保存在本机的授权吗？歌单偏好会保留。", "移除此帳號儲存在本機的授權嗎？歌單偏好會保留。", "Remove this account’s local authorization? Playlist preferences will be kept.", "端末の認証を削除しますか？プレイリスト設定は残ります。"],
        ["expires"] = ["到期日", "到期日", "Expires", "有効期限"],
        ["default"] = ["默认歌单", "預設歌單", "Default playlist", "既定のプレイリスト"],
        ["resume"] = ["继续上次播放", "繼續上次播放", "Resume playback", "前回の続きから再生"],
        ["specified"] = ["已指定歌单", "已指定歌單", "Saved playlist", "指定プレイリスト"],
        ["play"] = ["本局点播", "本局點播", "Play this session", "今回再生"],
        ["shuffle"] = ["随机播放", "隨機播放", "Shuffle", "シャッフル"],
        ["queued"] = ["已排队", "已排隊", "Queued", "再生待ち"],
        ["playing"] = ["电台已开始播放", "電台已開始播放", "Radio playback started", "再生を開始しました"],
        ["key"] = ["音乐面板快捷键", "音樂面板快速鍵", "Music panel hotkey", "音楽パネルキー"],
        ["keyHint"] = ["按下新按键，Esc 取消。W、A、S、D、Q 不可用。", "按下新按鍵，Esc 取消。W、A、S、D、Q 不可用。", "Press a key or Esc to cancel. W, A, S, D and Q are reserved.", "キーを押してください。Esc で中止。W、A、S、D、Q は使用できません。"],
        ["invalidKey"] = ["不支持此按键", "不支援此按鍵", "Unsupported key", "未対応のキーです"],
        ["keyConflict"] = ["此按键已分配给电台栏", "此按鍵已指派給電台列", "Key already assigned to a station", "ラジオ局に割り当て済みです"],
        ["live"] = ["本局已生效", "本局已生效", "Applied to this session", "今回から有効です"],
        ["next"] = ["下次启动生效", "下次啟動生效", "Applies on next launch", "次回起動時に反映されます"]
    };

    internal static string Text(string? language, string key)
    {
        string lang = language?.ToLowerInvariant() ?? "zh-cn";
        int index = lang switch
        {
            "zh-tw" or "zh-hk" or "zh-mo" or "zh-hant" => 1,
            _ when lang.StartsWith("zh") => 0,
            _ when lang.StartsWith("ja") => 3,
            _ => 2
        };
        return Labels[key][index];
    }
}
