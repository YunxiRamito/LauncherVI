using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

// Routing only changes the schemas sent to the model. Permissions are checked again at dispatch.
internal sealed class AiToolRouting
{
    internal const string Expand = "request_tools";
    private readonly Dictionary<string, JsonObject> _catalog = new(StringComparer.Ordinal);
    private readonly int _limit;
    internal bool DiagnosticOnly { get; }
    internal int DiagnosticWebsiteCount => _catalog.Keys.Count(name => name.StartsWith("site_", StringComparison.Ordinal));
    internal int DiagnosticLocalCount => _catalog.Count - DiagnosticWebsiteCount;

    // Only these public lookups are relevant to investigating a report. A new
    // site_* definition does not automatically inherit access to log context.
    private static bool DiagnosticRead(string name) => name is
            "site_diagnose_error" or "site_search_qa_issues" or "site_get_qa_issue" or "site_get_download_info" or
            "site_get_repository_versions" or "site_get_site_status" or "site_get_launch_profile" or
            "get_launcher_status" or "get_active_context" or "get_game_run_diagnostics" or "get_diagnostics" or "get_all_settings" or
            "get_local_hardware" or "get_storage_summary" or "list_repositories" or "list_saves_and_mods" or
            "get_key_bindings" or "check_updates" or "inspect_workshop_installation" or "read_local_skill" or "list_local_skills"
        || IsTargetedRead(name);

    internal static bool IsTargetedRead(string name) => name is
        "inspect_game_directory" or "inspect_mod_environment" or "verify_game_files" or
        "get_crash_evidence" or "compare_game_runs" or "get_recent_changes" or
        "inspect_effective_settings" or "verify_setting_effect";

    // These patterns contain only literals, character classes and short bounded
    // repeats. The DFA size limit is too small for the four-language alternatives.
    private const RegexOptions DiagnosticOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Rechecking a Mod picker after importing or migrating is a normal native
    // request. After an incident it instead inherits that incident's read scope.
    private static bool RecheckMods(string text) => text.Length <= 80 && Regex.IsMatch(text.Trim(),
        @"\A(?:(?:请|請|帮我|幫我)?(?:重新|再|再次)(?:检查|檢查|扫描|掃描)(?:一下)?\s*(?:mods?|模组|模組)|" +
        @"(?:please )?(?:(?:recheck|rescan) (?:the |my )?mods?|(?:check|scan) (?:the |my )?mods? again)|" +
        @"mods?を(?:再確認|再スキャン|もう一度確認)(?:して)?(?:ください)?)[。.！!？?]*\z", DiagnosticOptions);

    // Keep direct, single-line player requests to change a setting on the
    // existing native confirmation path. Logs and attachments never opt in.
    internal static bool DirectSettingRequest(string text) => text.Length <= 240 && !Regex.IsMatch(text,
        @"不要|别[帮改动]|別[幫改動]|不[用需必想]|无需|無需|禁止|只(?:排查|检查|檢查|想知道)|请问|請問|能解[决決]|有[没沒]有用|是否|建议|建議|" +
        @"\b(?:do not|don.t|never|just check|would|should|will it|what if|how to)\b|しないで|変更せず|教えて", DiagnosticOptions) &&
        !Regex.IsMatch(text,
        @"[\r\n`{}]|0x[0-9a-f]{8}|\[(?:ERROR|FATAL|EXCEPTION)\]|日志|日誌|ログ|\blogs?\b", DiagnosticOptions) &&
        Regex.IsMatch(text, @"(?:\A|[，,。.!！?？；;]\s*)(?:(?:帮我|幫我|请|請|替我|给我|給我|把|将|將)[^，,。.!！?？；;]{0,24}" +
            @"(?:改成|改为|改為|设为|設為|调到|調到|调整|調整|修改|调低|調低|降低|更改|关闭|關閉)|(?:please )?(?:set|change|lower|disable|turn off) )|" +
            @"(?:変更|設定|下げて|切って)ください", DiagnosticOptions) &&
        Regex.IsMatch(text, @"游戏设置|遊戲設定|帧率|幀率|分辨率|解析度|画质|畫質|画面|畫面|按键|按鍵|键位|鍵位|" +
            @"\b(?:resolution|fps|graphics|keybinds?|game settings)\b|解像度|画質|フレーム|キー配置", DiagnosticOptions);

    // Text can narrow a turn to safe reads. It never grants file access or
    // supplies the target for automatic collection, including pasted log lines.
    internal static bool IsDiagnosticRequest(string text)
    {
        if (AiErrorContextFormatter.IsDiagnostic(text)) return true;
        if (DirectSettingRequest(text) || RecheckMods(text)) return false;
        const RegexOptions options = DiagnosticOptions;
        if (Regex.IsMatch(text,
            @"崩溃|崩潰|闪退|閃退|崩了|报错|報錯|退出码|退出碼|异常退出|異常退出|故障排查|排查故障|排查日志|排查日誌|" +
            @"访问冲突|存取違規|错误日志|錯誤日誌|错误码|錯誤碼|启动不了|啟動不了|启动失败|啟動失敗|クラッシュ|強制終了|終了コード|異常終了|エラーログ|エラーコード|落ちる|" +
            @"\bcrash(?:es|ed|ing)?\b|\b(?:exit code|faulting module|access violation|unhandled exception|fatal error|error log|error code|launch error)\b|" +
            @"0x[0-9a-f]{8}|\[(?:ERROR|FATAL|EXCEPTION)\]|EXCEPTION_ACCESS_VIOLATION|DXGI_ERROR_|" +
            @"\b(?:exitCode|exceptionCode|faultingModule|crashReport|game_crash)\b[""']?\s*[:=]", options))
            return true;
        if (text.Contains('\n') && Regex.IsMatch(text,
            @"日志|日誌|ログ|\blogs?\b|\b(?:error|warn|fatal|exception)\b|\d\d:\d\d:\d\d|\[(?:INFO|DEBUG|TRACE)\]", options))
            return true;

        return Regex.IsMatch(text, @"游戏目录|遊戲目錄|游戏文件|遊戲檔案|游戏设置|遊戲設定|插件|模组|模組|\bmods?\b|\bplugins?\b|" +
            @"game (?:files|folder|directory|settings)|ゲーム(?:ファイル|フォルダ|設定)|プラグイン", options) &&
            Regex.IsMatch(text, @"扫描|掃描|检查|檢查|排查|核实|核實|校验|校驗|验证|驗證|是否生效|生效了吗|[没沒]有?(?:什[么麼])?效果|[没沒]生效|有[没沒]有安[装裝]|" +
                @"\b(?:scan|check|inspect|verify|not working|didn't work|no effect)\b|確認|スキャン|検証|動かない", options);
    }

    internal static bool IsDiagnosticAttachment(AiComposerAttachment file) =>
        AiComposerAttachments.IsLog(file.FileName) || !file.IsImage && IsDiagnosticRequest(file.Text);

    private readonly List<string> _visible = [];

    internal static bool IsGreeting(string text) =>
        text.Trim().TrimEnd('！', '!', '。', '.', '?', '？', '～', '~').ToLowerInvariant() is
            "你好" or "你好呀" or "早上好" or "晚上好" or "嗨" or "在吗" or "在嗎" or "谢谢" or "謝謝" or
            "hi" or "hello" or "thanks" or "thank you" or "こんにちは" or "ありがとう";

    // Only optimize standalone acknowledgements. Attribution and voting belong
    // to the official service, including when there is no matching solution.
    internal static bool IsSuccessReply(string text)
    {
        if (text.Length > 120) return false;
        string reply = text.Trim().TrimEnd('。', '.', '!', '！', '~', '～').ToLowerInvariant();
        foreach (string thanks in new[] { "谢谢", "謝謝", "thanks", "thank you", "ありがとう", "ありがとうございます" })
        {
            if (!reply.EndsWith(thanks, StringComparison.Ordinal)) continue;
            reply = reply[..^thanks.Length].TrimEnd(' ', '。', '.', '!', '！', ',', '，', '、');
            break;
        }
        return reply is "解决了" or "解決了" or "已解决" or "已解決" or "问题解决了" or "問題解決了" or
            "修好了" or "修复了" or "修復了" or "搞定了" or "没问题了" or "沒問題了" or "成功了" or
            "fixed" or "solved" or "resolved" or "it worked" or "that worked" or "this worked" or "it works now" or
            "problem solved" or "that fixed it" or "直った" or "直りました" or "解決しました" or "解決した" or "復旧しました";
    }

    // A retry can refer to a read-only report. Retain that scope even across
    // consecutive failures, without treating new instructions as a retry.
    internal static bool FollowUp(string text) => RecheckMods(text) || text.Length <= 120 &&
        text.Trim().TrimEnd('？', '?', '。', '！', '!', '.').ToLowerInvariant() is
            "继续" or "繼續" or "还有吗" or "還有嗎" or "然后呢" or "然後呢" or "可以" or "好" or "好的" or
            "试试" or "試試" or "就这个" or "就這個" or "怎么整" or "怎么做" or "怎麼做" or
            "还是不行" or "還是不行" or "不行" or "没解决" or "沒解決" or "未解决" or "未解決" or
            "没有解决" or "沒有解決" or "还是没解决" or "還是沒解決" or "没用" or "沒用" or "无效" or "無效" or
            "还是一样" or "還是一樣" or "还是报错" or "還是報錯" or "不起作用" or "换个方法" or "換個方法" or
            "ok" or "yes" or "next" or "go on" or "continue" or "anything else" or "do it" or
            "still failing" or "still not working" or "still broken" or "didn't work" or "did not work" or
            "not fixed" or "not solved" or "same error" or "same problem" or "no change" or
            "はい" or "続けて" or "他には" or "まだダメ" or "まだだめ" or "まだ直りません" or "直りません" or
            "解決していません" or "まだ解決していません" or "解決しません" or "効果がない";

    internal AiToolRouting(JsonArray? tools, int limit, string prompt, IReadOnlyList<AiChatMessage> history,
        AiImportPreviews? imports = null, bool forceDiagnostic = false)
    {
        _limit = limit;
        // Carry the user's subject through a short follow-up. Never use assistant
        // text, tool payloads or a previous session to select write capabilities.
        if (FollowUp(prompt) && history?.LastOrDefault(m => m.Role == "user" && !FollowUp(m.Content)) is { } previous &&
            (!RecheckMods(prompt) || IsDiagnosticRequest(previous.Content)))
            prompt = previous.Content;

        DiagnosticOnly = forceDiagnostic || IsDiagnosticRequest(prompt);
        if (tools is null) return;
        foreach (var item in tools.OfType<JsonObject>())
            if (item["name"]?.GetValue<string>() is { } name && name != Expand &&
                (!DiagnosticOnly || DiagnosticRead(name)))
                _catalog.TryAdd(name, item);

        // A generated report contains instructions, paths and arbitrary log text.
        // None of those are a player request to change files or install software.
        if (DiagnosticOnly)
        {
            bool generated = AiErrorContextFormatter.IsDiagnostic(prompt);
            bool download = generated && prompt.Contains("- 部署下载 HTTP 404，", StringComparison.Ordinal);
            string[] first = ["site_diagnose_error", "read_local_skill", "get_diagnostics", "get_active_context"];
            if (download)
                first = [.. first, "site_get_download_info", "site_get_repository_versions", "site_get_site_status", "list_repositories"];
            else if (generated && !prompt.Contains("- 退出码：", StringComparison.Ordinal))
                first = [.. first, "get_launcher_status", "get_game_run_diagnostics", "inspect_game_directory", "inspect_mod_environment"];
            else
                first = [.. first, "get_crash_evidence", "get_game_run_diagnostics", "inspect_game_directory",
                    "inspect_mod_environment", "inspect_workshop_installation", "verify_game_files", "compare_game_runs",
                    "get_recent_changes", "inspect_effective_settings", "verify_setting_effect", "get_local_hardware",
                    "site_search_qa_issues", "site_get_qa_issue"];
            _visible.AddRange(first.Where(Contains).Take(limit - 1));
            return;
        }

        string topic = AiActivityTopic.ForPrompt(prompt, history);
        bool Has(params string[] words) => words.Any(word => prompt.Contains(word, StringComparison.OrdinalIgnoreCase));
        bool saveSubject = Has("save", "存档", "存檔", "セーブ");
        bool modSubject = Has("模组", "模組", "工坊", "插件", "workshop", "プラグイン") ||
            Regex.IsMatch(prompt, @"(?<![a-z0-9_])mods?(?![a-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        bool dataSubject = Has("数据目录", "資料目錄", "數據目錄", "数据搬家", "資料搬家",
            "启动器数据", "啟動器資料", "啟動器數據", "启动器目录", "啟動器目錄", "回切数据", "回切資料",
            "data directory", "data folder", "launcher data",
            "データディレクトリ", "データフォルダ", "ランチャーデータ", "データ移動") ||
            Regex.IsMatch(prompt, @"(?<![a-z0-9_])move\s+data(?![a-z0-9_])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        bool movingData = Has("搬家", "搬遷", "换盘", "換盤", "换硬盘", "換硬碟", "引っ越し");
        bool moving = Has("移动", "移動") ||
            Regex.IsMatch(prompt, @"(?<![a-z0-9_])move(?![a-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        bool migrating = movingData || moving || Has("迁移", "遷移", "migrat", "移行", "transfer");
        bool unspecifiedMigration = migrating && !saveSubject && !modSubject && !dataSubject &&
            Has("迁移", "遷移", "migrat", "移行");
        bool dataMigration = dataSubject || unspecifiedMigration || (movingData && !saveSubject && !modSubject);
        bool focusedMigration = !unspecifiedMigration && (dataMigration || (migrating && (saveSubject || modSubject)));
        var selected = new HashSet<string>(StringComparer.Ordinal);
        if (imports is not null) selected.UnionWith(imports.SelectionTools(prompt).Where(Contains));
        void Include(params string[] names) => selected.UnionWith(names);
        if (Has("文件", "檔案", "目录", "目錄", "文件夹", "資料夾", "路径", "路徑", "file", "folder", "directory", "ファイル", "フォルダ"))
        {
            Include("file_list", "file_read", "get_storage_summary");
            if (Has("创建", "建立", "新建", "创建目录", "create", "作成")) Include("file_create_directory");
            if (Has("复制", "拷贝", "複製", "copy", "コピー")) Include("file_copy");
            if (!focusedMigration && moving) Include("file_move");
            if (Has("删除", "刪除", "delete", "削除")) Include("file_delete");
            if (Has("写入", "寫入", "修改", "write", "書き込")) Include("file_write");
        }
        if (Has("汉化", "漢化", "中文补丁", "中文補丁", "localization", "翻訳"))
            Include("site_search_workshop", "site_get_repository_versions", "site_search_qa_issues", "list_repositories");
        if (focusedMigration && saveSubject)
        {
            Include("list_saves_and_mods", "scan_saves_directory", "import_saves_from_directory", "backup_saves");
            if (Has("恢复", "恢復", "还原", "還原", "復元", "restore")) Include("restore_save_backup");
        }
        else if (!focusedMigration && (topic == "aiTopicSaves" || saveSubject || unspecifiedMigration))
            Include("list_saves_and_mods", "scan_saves_directory", "import_saves_from_directory", "backup_saves",
                "restore_save_backup", "file_list", "get_all_settings", "update_settings", "list_settings_backups",
                "restore_settings_backup");
        if (focusedMigration && modSubject)
            Include("list_saves_and_mods", "inspect_workshop_installation", "scan_local_mods", "import_local_mods");
        else if (!focusedMigration && (modSubject || unspecifiedMigration))
            Include("list_saves_and_mods", "inspect_workshop_installation", "inspect_mod_environment", "scan_local_mods", "import_local_mods", "set_mod_enabled",
                "site_search_workshop", "file_list", "list_repositories");
        if (Has("游戏目录", "遊戲目錄", "游戏文件", "遊戲檔案", "归档", "歸檔", ".rpf", ".dll",
            "game folder", "game directory", "game files", "ゲームフォルダ", "ゲームファイル"))
            Include("inspect_game_directory", "verify_game_files", "inspect_mod_environment", "get_diagnostics");
        if (topic is "aiTopicError" or "aiTopicShader" or "aiTopicIssue" ||
            Has("故障", "闪退", "閃退", "错误", "錯誤", "退出码", "退出碼", "0x", "crash", "error", "エラー", "诊断", "診斷",
                "404", "下载失败", "下載失敗", "下载不了", "下載不了", "下载出错", "下載出錯", "下载异常", "下載異常",
                "download fail", "failed to download", "cannot download", "can't download", "download error",
                "ダウンロード失敗", "ダウンロードできない", "ダウンロードエラー"))
            Include("site_diagnose_error", "site_search_qa_issues", "site_get_qa_issue", "get_game_run_diagnostics", "get_diagnostics",
                "get_all_settings", "get_local_hardware", "manage_shader_cache", "list_repositories", "check_updates",
                "update_settings", "update_repo_config", AiManagedAction.InstallExtra);
        if (topic is "aiTopicRepo" or "aiTopicFps" ||
            Has("推荐", "推薦", "排名", "排行", "榜单", "榜單", "可玩", "portwatch", "ranking", "recommend", "おすすめ", "ランキング", "性能"))
            Include("get_playability_ranking", "site_get_port_archive", "site_estimate_fps", "site_get_star_scout_stats",
                "get_local_hardware", "list_repositories", "check_updates", "download_repository", "delete_repository",
                "get_all_settings", "update_repo_config", "update_settings");
        if (Has("设置", "設定", "设定", "settings", "画质", "畫質", "画質", "分辨率", "参数", "參數"))
            Include("inspect_effective_settings", "verify_setting_effect", "get_all_settings", "update_settings", "update_repo_config",
                "list_settings_backups", "restore_settings_backup");
        if (Has("更新", "升级", "升級", "update", "アップデート"))
            Include("check_updates", "site_get_launcher_changelog", "list_repositories", "download_repository");
        if (Has("版本", "下载", "下載", "最新版", "version", "download", "バージョン", "ダウンロード", "更新", "升级", "升級"))
            Include("site_get_repository_versions", "site_get_download_info", "site_list_repositories",
                "list_repositories", "download_repository", "site_get_launcher_changelog", "check_updates");
        if (Has("连接", "連接", "连不上", "連不上", "官网", "官網", "镜像", "鏡像", "站点", "site status", "connection", "接続"))
            Include("site_get_site_status", "site_get_download_info", "get_all_settings", "get_diagnostics");
        if (Has("参数", "參數", "启动项", "啟動項", "launch profile", "launch option", "launch param", "起動オプション"))
            Include("site_get_launch_profile", "site_get_repository_versions", "list_repositories",
                "get_all_settings", "update_repo_config");
        if (topic == "aiTopicShader" || Has("着色器", "著色器", "缓存", "快取", "旧版", "舊版", "shader", "cache",
            "old version", "old build", "シェーダ", "キャッシュ", "旧バージョン"))
            Include("manage_old_shader_cache", "manage_shader_cache", "list_repositories", "get_all_settings");
        if (Has("磁盘", "磁碟", "硬盘", "硬碟", "空间", "空間", "占用", "佔用", "存储", "儲存", "disk", "storage", "容量", "ストレージ"))
            Include("get_storage_summary", "get_all_settings", "manage_old_shader_cache", "manage_shader_cache");
        if (Has("按键", "按鍵", "键位", "鍵位", "快捷键", "快捷鍵", "热键", "熱鍵", "手柄", "手把", "键鼠", "鍵鼠",
            "鼠标", "滑鼠", "键盘", "鍵盤", "控制器", "改键", "改鍵", "keybind", "key bind", "hotkey", "shortcut",
            "controller", "gamepad", "joystick", "mouse", "keyboard", "rebind", "button mapping",
            "キー配置", "キー設定", "コントローラー", "ゲームパッド", "ジョイスティック", "マウス", "キーボード",
            "キー割り当て", "キー変更", "ボタン割り当て"))
            Include("get_key_bindings", "get_all_settings", "configure_game_option");
        if (Has("游戏设置", "遊戲設定", "game settings", "ゲーム設定", "画面", "畫面", "画质", "画質", "畫質", "显示帧", "顯示幀", "帧率", "幀率", "帧数", "幀數", "fps",
            "overlay", "graphics", "分辨率", "解析度", "フレーム", "グラフィック", "解像度"))
            Include("configure_game_option", "inspect_effective_settings", "verify_setting_effect", "get_all_settings", "update_repo_config");
        if (Has("近期变化", "最近变更", "最近改动", "最近改了", "最近變更", "最近改動", "最近の変更", "recent changes", "recently changed"))
            Include("get_recent_changes", "get_game_run_diagnostics", "compare_game_runs", "verify_setting_effect");
        if (Has("对比运行", "比較執行", "运行对比", "对比上次", "比较上次", "比較上次", "运行记录", "執行紀錄",
            "compare runs", "compare game runs", "run history", "前回と比較", "実行履歴"))
            Include("get_game_run_diagnostics", "compare_game_runs", "get_recent_changes", "get_crash_evidence");
        if (dataMigration)
            Include("preview_data_migration", "get_storage_summary", "get_all_settings", "migrate_launcher_data");
        if ((!dataMigration || unspecifiedMigration || Has("设置", "設定", "设定", "settings")) &&
            Has("撤销", "撤銷", "撤回", "改回", "改回来", "还原", "還原", "恢复设置", "恢復設置", "復原",
            "恢复刚才", "恢復剛才", "恢复之前", "恢復之前", "恢复先前", "恢復先前", "恢复原", "恢復原", "恢复上", "恢復上",
            "改回去", "回退", "退回去", "退回", "undo", "revert", "roll back", "rollback", "restore previous",
            "restore my", "restore the setting", "restore settings", "set it back", "change it back", "put it back",
            "元に戻", "元へ戻", "前に戻", "前の設定", "設定を戻", "戻して", "取り消", "ロールバック"))
            Include("undo_ai_settings", "get_all_settings", "list_settings_backups", "restore_settings_backup");

        // An unclear question starts with a small read-only index. request_tools
        // still exposes every permitted name, without sending all schemas each round.
        if (selected.Count == 0 && topic != "aiTopicTools" && !Has("read only", "read-only", "只读", "唯讀", "読み取り専用"))
            Include("get_game_run_diagnostics", "get_diagnostics", "site_diagnose_error", "site_search_qa_issues",
                "site_get_port_archive", "list_repositories", "get_all_settings", "list_official_memes");
        if (selected.Count > 0)
            Include("get_launcher_status", "get_active_context", "open_launcher_page", "read_local_skill",
                "list_local_skills", AiTurnMemory.Tool);
        // An explicit tools overview retains the broad catalog and the provider cap.
        var candidates = _catalog.Keys.Where(n => selected.Count == 0 || selected.Contains(n))
            .OrderByDescending(n => n is "site_diagnose_error" or "site_get_port_archive" or "get_playability_ranking"
                or "site_estimate_fps" or "site_search_qa_issues" or "site_search_workshop" or AiManagedAction.InstallExtra);
        _visible.AddRange(candidates.Take(_catalog.Count > limit ? limit - 1 : limit));
    }

    internal bool Contains(string name) => _catalog.ContainsKey(name);
    private bool Deferred(string name) => Contains(name) && !_visible.Contains(name);

    internal void RemoveUnavailable(AiTurnProgress progress)
    {
        foreach (string name in _catalog.Keys.Where(progress.Unavailable).ToArray())
        {
            _visible.Remove(name);
            _catalog.Remove(name);
        }
    }

    internal bool TryExpand(JsonObject args)
    {
        if (args.Count != 1 || args["name"] is not JsonValue value || !value.TryGetValue<string>(out var name)
            || name is null || !Deferred(name)) return false;
        if (_visible.Count >= _limit - 1 && _catalog.Count > _limit) _visible.RemoveAt(_visible.Count - 1);
        _visible.Insert(0, name);
        return true;
    }

    internal JsonArray? Definitions()
    {
        if (_catalog.Count == 0) return null;
        var definitions = new JsonArray(_visible.Select(n => _catalog[n].DeepClone()).ToArray());
        if (_visible.Count < _catalog.Count)
        {
            var names = new JsonArray();
            foreach (string name in _catalog.Keys.Where(Deferred)) names.Add(name);
            definitions.Add(new JsonObject
            {
                ["name"] = Expand,
                ["description"] = "Make a missing tool available on the next step. Request only if needed. Does not execute it.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false,
                    ["properties"] = new JsonObject { ["name"] = new JsonObject { ["type"] = "string", ["enum"] = names } },
                    ["required"] = new JsonArray("name")
                }
            });
        }
        return definitions;
    }
}

internal sealed class AiTurnProgress
{
    private readonly List<(string Name, JsonObject Arguments)> _reads = [];
    private readonly HashSet<string> _fpsQueries = new(StringComparer.Ordinal);
    private bool _fileAccessStopped, _saveAccessStopped, _savePicked, _emptyQa;
    private bool _modScanDone, _modImportDone, _modBrowseStopped;
    private readonly HashSet<string> _diagnosed = new(StringComparer.OrdinalIgnoreCase);
    private const string FileHint = "Stop file searches and do not guess another path. Suggest the launcher's local folder picker (Settings > Saves for saves, scan_local_mods without path for Mods if available). Respect a refusal.";

    private static bool FileAccess(string name) => name.StartsWith("file_", StringComparison.Ordinal) || name == "scan_saves_directory";
    private bool ModStopped(string name) =>
        _modScanDone && name == "scan_local_mods" ||
        _modImportDone && name == "import_local_mods" ||
        _modBrowseStopped && name.StartsWith("file_", StringComparison.Ordinal);
    internal bool Unavailable(string name) =>
        ModStopped(name) ||
        _savePicked && name == "scan_saves_directory" ||
        _fileAccessStopped && FileAccess(name) ||
        _saveAccessStopped && name == "import_saves_from_directory" ||
        _emptyQa && name == "site_search_qa_issues";

    private static string Diagnosis(JsonObject args)
    {
        foreach (string field in new[] { "exitCode", "symptom", "query" })
            if (args[field] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s.Trim();
        return "";
    }

    internal (bool Ok, string ResultJson, string Summary)? Blocked(string name, JsonObject args)
    {
        if (_savePicked && name == "scan_saves_directory")
            return (false, """{"ok":false,"error":"save_preview_exists","hint":"Use the selected save preview. Do not scan again."}""",
                "请使用本轮已有结果");
        if (ModStopped(name))
            return (false, """{"ok":false,"error":"mod_request_stopped","hint":"Use the previous result. Do not repeat this request."}""",
                "请使用本轮已有结果");
        if (_saveAccessStopped && (FileAccess(name) || name == "import_saves_from_directory" ||
            name == "update_settings" && args["directories"] is JsonObject dirs && dirs.ContainsKey("savesDir")))
            return (false, """{"ok":false,"error":"save_access_stopped","hint":"Do not prompt again or try another path."}""",
                "本轮已停止访问存档");
        if (_fileAccessStopped && (FileAccess(name) ||
            name == "scan_local_mods" && args.ContainsKey("path")))
            return (false, new JsonObject { ["ok"] = false, ["error"] = "file_access_stopped", ["hint"] = FileHint }.ToJsonString(),
                "本轮已停止查找文件，请在启动器中选择文件夹");
        if (_emptyQa && (name == "site_search_qa_issues" ||
            name == "site_diagnose_error" && _diagnosed.Contains(Diagnosis(args))))
            return (true, """{"qaState":"empty_catalog","hint":"No public issues. Use existing guides and do not repeat QA searches."}""",
                "帮助中心暂无公开问题");
        return null;
    }

    internal string ObserveResult(string name, JsonObject args, bool ok, string payload)
    {
        // A Mod call can invalidate the general read cache. A repeated native save
        // scan would otherwise clear the selected references before rejecting the picker.
        if (ok && name == "scan_saves_directory" && args.Count == 0) _savePicked = true;
        bool save = name is "scan_saves_directory" or "import_saves_from_directory" ||
            name == "update_settings" && args["directories"] is JsonObject dirs && dirs.ContainsKey("savesDir");
        bool file = !ok && (save || FileAccess(name));
        bool mod = name is "scan_local_mods" or "import_local_mods";
        if (!file && !mod && name is not ("site_search_qa_issues" or "site_diagnose_error")) return payload;
        try
        {
            if (JsonNode.Parse(payload) is not JsonObject data) return payload;
            if (mod)
            {
                // There is one live Mod preview. Reopening the picker would replace its
                // ID before the player can use it. Never consume the separate save picker.
                if (ok && name == "scan_local_mods" && data["items"] is JsonArray items)
                {
                    _modScanDone = true;
                    _modImportDone |= !items.OfType<JsonObject>().Any(i => i["status"]?.ToString() == "ready");
                }
                else if (data["error"]?.ToString() is "cancelled" or "no_mod_folders" or
                    "protected_path" or "unsafe_path" or "access_denied" or "approval_required")
                {
                    _modScanDone = _modImportDone = _modBrowseStopped = true;
                    data["hint"] = data["error"]?.ToString() == "no_mod_folders"
                        ? "No accessible mods folder found. Suggest choosing the Mod folder directly next turn. Do not search again."
                        : "Stop Mod and file requests this turn. Do not guess paths.";
                    return data.ToJsonString(Compact);
                }
                else if (name == "import_local_mods" && ok)
                    _modImportDone = true;
                return payload;
            }
            if (file && data["error"]?.ToString() is "access_denied" or "approval_required" or
                "confirmation_required" or "protected_path" or "unsafe_path" or "unsafe_directory" or "cancelled")
            {
                _fileAccessStopped = true;
                _saveAccessStopped |= save;
                data["hint"] = _saveAccessStopped ? "Stop. Do not prompt again, guess another path or import saves this turn." : FileHint;
                return data.ToJsonString(Compact);
            }
            if (!file && ok && data["qaState"]?.ToString() == "empty_catalog")
            {
                _emptyQa = true;
                if (name == "site_diagnose_error" && Diagnosis(args) is { Length: > 0 } topic) _diagnosed.Add(topic);
                data["hint"] = "No public issues. Do not repeat QA searches. Use matching guides or local evidence.";
                return data.ToJsonString(Compact);
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        { /* A malformed result is not evidence of a denial or an empty catalog. */ }
        return payload;
    }

    internal bool DuplicateRead(string name, JsonObject args)
    {
        if (name == "site_estimate_fps") return !_fpsQueries.Add(AiPerformanceSession.Key(args));
        // Live job polling and UI verification must remain fresh. A write can invalidate any read.
        if (name == "get_active_context" && args.ContainsKey("jobId")) return false;
        bool oldShaderPreview = name == "manage_old_shader_cache" && !args.ContainsKey("previewId");
        if (name is "open_launcher_page" or "check_updates" ||
            (!oldShaderPreview && !McpToolDefinitions.IsReadOnlyCall(name, args) && !name.StartsWith("site_", StringComparison.Ordinal) &&
             name is not ("read_local_skill" or "list_local_skills" or "list_settings_backups" or
                 "list_official_memes" or "get_playability_ranking" or "get_storage_summary" or "get_key_bindings" or
                 "preview_data_migration" or "inspect_effective_settings" or "verify_setting_effect")))
        {
            _reads.Clear();
            return false;
        }
        // Match the executor's default without changing the dispatched arguments.
        if (name == "get_diagnostics" && AiToolProjection.IsDefaultDiagnostics(args))
            args = new JsonObject();
        if (_reads.Any(read => read.Name == name && JsonNode.DeepEquals(read.Arguments, args))) return true;
        _reads.Add((name, args));
        return false;
    }

    // Only compact completed turns. An interrupted operation needs its paired results on recovery.
    internal static List<AiChatMessage> CompactHistory(IReadOnlyList<AiChatMessage> history)
    {
        var copy = new List<AiChatMessage>();
        int start = 0;
        while (start < history.Count)
        {
            int end = start + 1;
            while (end < history.Count && history[end].Role != "user") end++;
            if (history[start].Role == "user" && history[end - 1] is { Role: "assistant", ToolCalls: null } final
                && !string.IsNullOrWhiteSpace(final.Content))
            {
                var user = history[start];
                string content = AiErrorContextFormatter.WithoutCompletedLog(user.Content);
                copy.Add(ReferenceEquals(user.Content, content) ? user : user with { Content = content });
                copy.Add(final with { ReasoningContent = null });
            }
            else for (int i = start; i < end; i++) copy.Add(history[i]);
            start = end;
        }
        return copy;
    }

    // These strings are JSON payloads inside a chat message, never inserted into HTML.
    internal static readonly JsonSerializerOptions Compact = new(JsonSerializerOptions.Default)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
