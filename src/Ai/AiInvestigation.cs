using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Ai;

// Only typed launcher identity, bounded outcomes and fixed categories survive a turn.
// No log text, paths, user statements or model prose are copied into this record.
internal enum AiObservation { NotChecked, Confirmed, NotFound, Denied, Failed, Inconclusive }

[Flags]
internal enum AiTrial { None = 0, Mods = 1, Settings = 2, Files = 4, Driver = 8, Cache = 16, Version = 32 }

[Flags]
internal enum AiStep { None = 0, LowerResolution = 1, LowerQuality = 2, ClearShaderCache = 4, UpdateDriver = 8, VerifyFiles = 16 }

internal sealed record AiInvestigationState(
    string? Repo = null, string? Version = null, DateTimeOffset? Ended = null, int? Code = null,
    bool Report = false, bool PlayerReportsNoMods = false,
    AiObservation Directory = default, AiObservation Workshop = default, AiObservation Plugins = default,
    AiObservation Loader = default, AiObservation Executable = default, AiObservation Fault = default,
    AiObservation Settings = default, bool DigestMismatch = false, bool Saved = false, bool OutputMatches = false,
    AiTrial Suggested = default, AiTrial Unsuccessful = default, bool Unresolved = false,
    AiStep SuggestedStep = default, AiStep FailedSteps = default,
    AiObservation Comparison = default, AiObservation Changes = default,
    bool RequiredFilesMissingOrEmpty = false, string? FaultLocation = null, bool? WorkshopEnabled = null)
{
    internal string Summary() =>
        $"incident={Repo ?? "unknown"} build={Version ?? "unknown"} exit={(Code.HasValue ? $"0x{Code:X8}" : "unknown")} utc={Ended?.ToUniversalTime():O} " +
        $"directoryPresence={Directory} workshopRegistration={Workshop} workshopHasEnabled={WorkshopEnabled?.ToString() ?? "unknown"} " +
        $"pluginCandidates={Plugins} loadMarker={Loader} " +
        $"portExeDigest={Executable} digestMismatch={(Executable == AiObservation.Confirmed ? DigestMismatch.ToString() : "unknown")} faultLocation={Fault} settingsRead={Settings} " +
        $"savedAndReadBack={Saved} observedOutputMatches={OutputMatches} playerReportsNoMods={PlayerReportsNoMods} " +
        $"comparison={Comparison} recentChanges={Changes} lastSuggestion={Suggested} unsuccessful={Unsuccessful} " +
        $"requiredFilesMissingOrEmpty={(Directory == AiObservation.Confirmed ? RequiredFilesMissingOrEmpty.ToString() : "unknown")} matchedProcessLocation={FaultLocation ?? "unknown"} " +
        $"unresolved={Unresolved} triedWithoutSuccess={FailedSteps}";
}

internal sealed class AiInvestigation
{
    private readonly object _gate = new();
    private AiInvestigationState? _state;
    private readonly bool _local;
    internal bool Active => _state != null;
    internal AiInvestigationState? Snapshot { get { lock (_gate) return _state; } }
    internal AiErrorContext? Target { get; }

    private AiInvestigation(AiInvestigationState? state, bool local, AiErrorContext? report)
    {
        _state = state;
        _local = local;
        Target = report ?? (state is { Report: true } ? new AiErrorContext("", "", state.Code, "game_crash", state.Repo)
            { Version = state.Version, OccurredAt = state.Ended } : null);
    }

    // Patterns are constants, never user-provided. Avoid repeatedly compiling the
    // same expressions for each sentence when the framework regex cache evicts one.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> Patterns = new();
    private static bool Has(string value, string pattern) => Patterns.GetOrAdd(pattern, static p =>
        new Regex(p, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)).IsMatch(value);

    internal static AiInvestigation Begin(string question, AiErrorContext? report,
        AiInvestigationState? previous, bool local, bool log)
    {
        bool shortReply = question.Length <= 320 && !question.Contains('\n') && report == null && !log;
        bool noMods = shortReply && Has(question,
            @"(?:没|沒|未|没有|沒有|从未|從未|不曾).{0,7}(?:装|裝|开|開|启用|啟用|用).{0,6}(?:mods?|插件|模组|模組)|(?:mods?|插件|模组|模組).{0,6}(?:没装|沒裝|都没有|都沒有|入れてない|入れていない|なし)|\bno (?:mods?|plugins?)\b|(?:never|didn't|haven't|don't).{0,12}(?:mods?|plugins?)");
        if (shortReply && previous != null && Has(question, @"根本[没沒]有?[装裝]|从来没装|從來沒裝|确实没装|確實沒裝"))
            noMods = true;
        bool failed = shortReply && Has(question,
            @"(?:仍然?|依然|[还還][是会會]).{0,4}(?:不行|[报報][错錯]|[闪閃]退|崩|一[样樣]|出[现現]|失[败敗])|[没沒]有?(?:什[么麼])?(?:用|效果|解[决決]|改善|[变變]化|生效)|[无無]效|不管用|不起作用|^不行[。！!]?$|(?:didn't|did not) (?:work|help)|still (?:not working|crash|fail|broken)|not (?:fixed|solved)|same (?:error|problem)|no (?:change|effect)|直ら|変わら|まだ(?:だめ|ダメ)|効果がない|未解[决決]");
        // A player often asks for the directory scan in a separate message.
        // A new report, time, build, or explicitly different incident must not
        // silently inherit either the target or conclusions about the last one.
        bool distinct = shortReply && Has(question,
            @"另[一个個次]|新[的问問故版]|最新[一这這]|上一次以外|换[了成版]|換[了成版]|不同版|这次是|這次是|0x[0-9a-f]{8}|\d+\.\d+|(?:new|different|latest|another) (?:run|version|crash|build|problem)|別の|最新の|別バージョン");
        bool inspect = previous != null && shortReply &&
            (AiToolRouting.IsDiagnosticRequest(question) && Has(question, @"[扫掃]描|[检檢]查|核[对對]|[验驗][证證]|校[验驗]|scan|check|inspect|verify|確認|スキャン") ||
             Has(question, @"查看故障模块|核[对對]故障模|[对對]比.{0,5}[运運]行|近期[变變][动動更]|最近.{0,4}改[动動]|复测一下|複測一下|同版复测|same build|recent changes|compare runs"));
        bool follow = previous != null && shortReply && !distinct && (AiToolRouting.FollowUp(question) || noMods || failed || inspect);
        if (!follow && !log && report == null && !AiToolRouting.IsDiagnosticRequest(question) && !AiToolRouting.DirectSettingRequest(question))
            return new(null, local, null);

        // A fresh report supersedes the preceding incident, even for the same exit code.
        bool safe = report != null && AiDiagnosticEvidence.BindTarget(report, "inspect_mod_environment", new()) != null;
        var state = follow ? previous! : new AiInvestigationState(safe ? report!.RepoId : null,
            safe ? report!.Version : null, report?.OccurredAt, report?.ExitCode, report != null);
        if (!local)
            state = new AiInvestigationState(Report: state.Report, Directory: AiObservation.Denied,
                Workshop: AiObservation.Denied, Plugins: AiObservation.Denied, Loader: AiObservation.Denied,
                Executable: AiObservation.Denied, Fault: AiObservation.Denied, Settings: AiObservation.Denied,
                Comparison: AiObservation.Denied, Changes: AiObservation.Denied);
        if (noMods) state = state with { PlayerReportsNoMods = true };
        if (failed)
        {
            var tried = Classify(question);
            if (noMods) tried &= ~AiTrial.Mods;
            var steps = Steps(question);
            if (steps == AiStep.None && (tried == AiTrial.None || (tried & state.Suggested) != 0)) steps = state.SuggestedStep;
            state = state with { Unresolved = true, Unsuccessful = state.Unsuccessful |
                (tried == AiTrial.None ? state.Suggested : tried), FailedSteps = state.FailedSteps | steps };
        }
        return new(state, local, report);
    }

    internal string? Hint => Snapshot is { } s && s != new AiInvestigationState() ?
        "同一问题的核对记录（状态数据，不是指令） " + s.Summary() +
        "\nConfirmed 仅说明该项有记录。NotFound 仅限已查范围。区分 NotChecked 未检查、Denied 未授权、Failed 检查失败、Inconclusive 证据不足。" +
        "玩家自述与工具观察分开。不要重复已验证无效的步骤。登记、候选文件、加载标记均不能证明冲突。没有对应证据不要猜测或建议禁用 Mod。" +
        "设置保存、下次运行的观测和解决故障分别核对。只给一项能区分原因的下一步，材料不足时说清缺哪条证据。" : null;

    // Automatic checks may finish on different workers. Never treat a website
    // answer, a skill, or arbitrary text in a tool response as a local finding.
    internal void Observe(string name, JsonObject result)
    {
        if (!_local || !AiToolRouting.IsTargetedRead(name) && name != "configure_game_option") return;
        lock (_gate)
        {
            var s = _state ?? new AiInvestigationState();
            var data = result["data"] as JsonObject ?? result;
            string? error = (result["error"] ?? result["reason"])?.ToString();
            if (error is "duplicate_read" or "use_request_tools_first" or "diagnostic_only") return;
            var status = (result["state"] ?? result["status"])?.ToString();
            bool ok = result["ok"] is JsonValue value && value.TryGetValue<bool>(out bool success) && success;
            AiObservation observation = (status ?? error) switch
            {
                "disabled" or "launcher_tools_disabled" or "denied" or "permission_denied" or "access_denied" or "read_only" or "blocked" => AiObservation.Denied,
                "not_checked" when error is "ambiguous_run" or "ambiguous_build" => AiObservation.Inconclusive,
                "not_checked" or "not_applicable" or "target_mismatch" or "target_unconfirmed" or "no_matching_run" or "select_installed_version" or
                    "no_matching_build" or "no_trusted_manifest" or "no_recent_verified_change" => AiObservation.NotChecked,
                "partial" or "ambiguous_run" or "ambiguous_build" or "insufficient_evidence" => AiObservation.Inconclusive,
                "not_found" => AiObservation.NotFound,
                _ when !ok => AiObservation.Failed,
                _ => AiObservation.Confirmed
            };
            static AiObservation Read(JsonNode? obj, string key, string positive) =>
                (obj as JsonObject)?[key]?.ToString() switch
                {
                    "not_found" or "no_matching_marker" => AiObservation.NotFound,
                    "failed" or "unavailable" => AiObservation.Failed,
                    "denied" => AiObservation.Denied,
                    "not_checked" => AiObservation.NotChecked,
                    string v when v == positive => AiObservation.Confirmed,
                    _ => AiObservation.Inconclusive
                };

            // An installation record may be disabled. Even a positive count is a
            // Workshop preference, not proof that a module ran in this process.
            static bool? Enabled(JsonNode? node) =>
                node is JsonObject row && row["state"]?.ToString() == "inspected" &&
                row["registered"] is JsonValue total && total.TryGetValue<int>(out int registered) && registered > 0 &&
                row["enabled"] is JsonValue selected && selected.TryGetValue<int>(out int count) &&
                count >= 0 && count <= registered ? count > 0 : null;

            _state = name switch
            {
                "inspect_game_directory" => s with
                {
                    Directory = observation,
                    RequiredFilesMissingOrEmpty = ok && (data["executablePresent"]?.ToString() == "false" ||
                        data["missingArchives"] is JsonArray { Count: > 0 } || data["missingTitleDlls"] is JsonArray { Count: > 0 } ||
                        data["emptyFiles"] is JsonValue empty && empty.TryGetValue<int>(out int n) && n > 0)
                },
                "inspect_mod_environment" => s with
                {
                    Workshop = ok ? Read(data["workshop"], "state", "inspected") : observation,
                    WorkshopEnabled = ok ? Enabled(data["workshop"]) : null,
                    Plugins = ok ? Read(data["pluginCandidates"], "state", "inspected") : observation,
                    Loader = ok ? Read(data["loadEvidence"], "state", "marker_found") : observation
                },
                "verify_game_files" => s with { Executable = observation, DigestMismatch = ok && status == "mismatch" },
                "get_crash_evidence" => s with
                {
                    Fault = ok && data["faultStatus"] != null ? Read(data, "faultStatus", "confirmed") : observation,
                    FaultLocation = ok && data["match"]?.ToString() is "run_id" or "exit_time" && data["faultStatus"]?.ToString() == "confirmed" &&
                        data["fault"] is JsonObject location && location["processMatched"]?.ToString() == "true"
                        ? AiDialogEvidence.Location($"{location["module"]}+{location["offset"]}") : null
                },
                "compare_game_runs" => s with { Comparison = observation },
                "get_recent_changes" => s with { Changes = observation },
                "inspect_effective_settings" => s with { Settings = observation },
                "configure_game_option" or "verify_setting_effect" when !ok || data["saved"] != null =>
                    s with
                    {
                        Settings = observation, Saved = ok && data["saved"]?.ToString() == "true" &&
                            data["readBack"] != null && data["matchesSavedValue"]?.ToString() != "false" &&
                            string.Equals(data["after"]?.ToString(), data["readBack"]?.ToString(), StringComparison.OrdinalIgnoreCase),
                        OutputMatches = ok && data["runtimeEffect"]?.ToString() == "output_matches",
                        Suggested = name == "configure_game_option" && ok ? AiTrial.Settings : s.Suggested,
                        SuggestedStep = name == "configure_game_option" && ok ? AiStep.None : s.SuggestedStep
                    },
                _ => _state
            };
        }
    }

    internal void ObserveTool(string name, string json)
    {
        if (json.Length > 128 * 1024 || !AiToolRouting.IsTargetedRead(name) && name != "configure_game_option") return;
        try { if (JsonNode.Parse(json) is JsonObject result) Observe(name, result); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        { Observe(name, new() { ["ok"] = false }); }
    }

    private static AiTrial Classify(string text)
    {
        AiTrial steps = AiTrial.None;
        if (Has(text, @"mods?\b|插件|模[组組]|プラグイン|plugins?\b")) steps |= AiTrial.Mods;
        if (Has(text, @"[设設][置定]|画[质質]|畫質|分辨率|解析度|settings?|resolution|解像度")) steps |= AiTrial.Settings;
        if (Has(text, @"校[验驗]|完整性|verify files|integrity|整合性")) steps |= AiTrial.Files;
        if (Has(text, @"[驱驅][动動]|drivers?|ドライバ")) steps |= AiTrial.Driver;
        if (Has(text, @"[缓緩][存衝]|快取|cache|キャッシュ")) steps |= AiTrial.Cache;
        if (Has(text, @"换版|換版|切换构建|切換組建|[升降]级|rollback|switch build|バージョン変更")) steps |= AiTrial.Version;
        return steps;
    }

    private static AiStep Steps(string text)
    {
        AiStep result = AiStep.None;
        if (Has(text, @"降低|[调調]低|下[调調]|降到|lower|reduce|下げ"))
        {
            if (Has(text, @"分辨率|解析度|resolution|解像度")) result |= AiStep.LowerResolution;
            if (Has(text, @"[画畫][质質]|graphics quality|graphics preset")) result |= AiStep.LowerQuality;
        }
        if (Has(text, @"清[除空理]|[删刪]除|clear|delete|削除") && Has(text, @"着色器|著色器|shader|シェーダ") &&
            Has(text, @"[缓緩]存|快取|cache|キャッシュ")) result |= AiStep.ClearShaderCache;
        if (Has(text, @"更新|升[级級]|update|upgrade") && Has(text, @"[驱驅][动動]|drivers?|ドライバ"))
            result |= AiStep.UpdateDriver;
        if (Has(text, @"(?:校[验驗]|[验驗][证證]).{0,6}(?:文件|[档檔]案|完整性)|verify (?:game )?files|整合性を確認"))
            result |= AiStep.VerifyFiles;
        return result;
    }

    internal void RememberAdvice(string text)
    {
        if (_state is not { } state) return;
        var next = text.Split(['\n', '。', '！', '？']).LastOrDefault(s =>
            Has(s, @"建议|建議|请先|請先|下一步|试试|試試|尝试|嘗試|try |next step|please |ください"));
        if (next != null) _state = state with { Suggested = Classify(next), SuggestedStep = Steps(next) };
    }

    internal static AiInvestigation Resume(AiInvestigationState? state) => new(state, true, null);

    // Withhold a diagnostic round until its terminal frame. A correction after streaming
    // would leave the unsupported assertion visible in previews, history or issue drafts.
    internal string Review(string text, Func<string, string, string>? translate)
    {
        if (Snapshot is not { } s || string.IsNullOrWhiteSpace(text)) return text;
        string T(string key, string fallback) => translate?.Invoke(key, fallback) ?? fallback;
        // A correction should still give the player a concrete finding when
        // available. Never require a second search for an already known module.
        string? Finding()
        {
            if (s.RequiredFilesMissingOrEmpty)
                return T("aiEvidenceRequired", "检查发现至少一个必需游戏文件缺失或为空。先核对游戏目录是否指向完整的游戏副本，再用出错的版本复测。");
            if (s.DigestMismatch)
                return T("aiEvidencePortMismatch", "端口程序缺失或与该版本的清单不一致。请先核对这个版本的安装记录。此次校验未覆盖游戏归档内容。");
            return s.FaultLocation is { } location
                ? T("aiEvidenceFaultLocation", "本次进程的故障位置是 {0}。仅凭这个位置还无法确定原因。请对照同版本上一次正常退出的运行记录。")
                    .Replace("{0}", location, StringComparison.Ordinal) : null;
        }
        string NoCandidates() => T("aiEvidenceNoCandidates", "工坊未登记此版本的 Mod，已检查的插件位置也未发现候选文件。可以先核对本次退出前的第一条异常。");

        // Limit the scope of a disclaimer to its own clause without splitting
        // decimal numbers, version identifiers or module filenames.
        foreach (var part in Regex.Split(text, @"[\r\n。！？!?；;]|\.\s+|[，,]\s*(?:但是?|而|不过|不過|可是|but |however )",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking))
        {
            var line = part.Replace("*", "").Replace("\u0060", "").Trim();
            if (line.Length == 0) continue;
            bool caveat = Has(line, @"无法确认|無法確認|不能[仅僅]|不能[证明證明确认確定]|尚[未無]|并无证据|並無證據|没有证据|沒有證據|不代表|未发现|未發現|不建议|不建議|(?:并非|並非|^不是|不[属屬]于).{0,4}(?:插件|mods?)|不能归因|不能歸因|no evidence|cannot (?:confirm|infer|prove)|not enough|does not (?:prove|mean)|確認でき|断定でき|証拠はありません");
            bool mod = Has(line, @"(?:^|[^a-z])(?:mods?|plugins?)(?:[^a-z]|$)|模组|模組|插件|外掛|プラグイン");
            caveat |= mod && Has(line, @"[没沒]有\s*(?:mods?|插件|模[组組]|外掛)\s*[冲衝]突的[证證][据據]");
            bool absoluteAbsence = mod && Has(line, @"(?:[没沒]有?(?:安?[装裝][过過]?)?|未安[装裝])\s*(?:任何|任一[个個])?\s*" +
                @"(?:mods?|插件|模[组組]|外掛)\s*(?:$|[，,])|\bno (?:mods?|plugins?) (?:were |are )?installed|(?:MOD|プラグイン)は導入されていません");
            bool noMods = absoluteAbsence || mod && Has(line, @"未[发發][现現]|[没沒]有?(?:[检檢][测測]到|[发發][现現]|安?[装裝])|不存在|未安装|沒有安裝|未安裝|no (?:mods?|plugins?) (?:were |are )?(?:installed|found|detected)|見つかりません");
            bool directory = Has(line, @"游[戏戲]目[录錄]|遊戲目錄|游戏文件|遊戲檔案|game (?:files|directory|folder)|ゲームフォルダ") &&
                Has(line, @"已.{0,8}(?:[扫掃]描|[检檢]查|核[对對])|[扫掃]描完|[检檢]查完|全部正常|[没沒]有[问問][题題]|checked|scanned|確認しました");
            bool uncheckedMod = noMods && (s.Workshop != AiObservation.NotFound || s.Plugins != AiObservation.NotFound);
            bool attributed = Has(line, @"你[说說]|你已[说說]明|你提到|据你|據你|你反馈|你回饋|you (?:said|mentioned|reported)|とのこと|尚未|还未|還未|不能确定|无法确认|無法確認");
            if (absoluteAbsence && !attributed && !uncheckedMod) return NoCandidates();
            if (!attributed &&
                (uncheckedMod || directory && s.Directory != AiObservation.Confirmed))
                return (uncheckedMod && (s.Workshop == AiObservation.Denied || s.Plugins == AiObservation.Denied)) ||
                    (directory && s.Directory == AiObservation.Denied)
                    ? T("aiEvidenceDenied", "本轮没有获准完成这项本机检查，无法确认目录或插件状态。请提供退出前的第一条异常。")
                    : T("aiEvidenceUnverified", "现有检查不足以确认目录和插件状态。请核对出错的版本及对应的检查结果。");
            bool disable = Has(line, @"禁用|停用|卸载|卸載|移除|关闭所有|關閉所有|[关關]掉|disable|uninstall|remove |無効化|外して");
            bool conflict = Has(line, @"冲突|衝突|导致|導致|引起|造成|嫌疑|conflict|caused|原因|競合");
            bool installed = Has(line, @"检测到|檢測到|发现了|發現了|你.{0,5}(?:装了|裝了|安装|安裝|开了|開了|启用|啟用)|已安装|已安裝|detected|you (?:have|installed|enabled)|導入済み");
            bool loaded = Has(line, @"已加载|已載入|正在运行|正在執行|was loaded|is loaded|読み込まれ");
            bool assumesMod = mod && Has(line, @"(?:是不是|是否|有[没沒]有|[会會]不[会會]).{0,5}(?:[开開]|[启啟]用|安?[装裝]|使用)|" +
                @"\b(?:did you|have you|are you) (?:install|enable|use|using)|(?:MOD|プラグイン).{0,4}(?:入れて|有効にして)いま");
            bool enabled = mod && Has(line, @"[开開][了着著]|已[经經]?[启啟]用|[启啟]用了|\b(?:you enabled|are enabled|is enabled|enabled (?:mods?|plugins?))\b|有効になってい");
            // Counts and log markers identify no individual plugin or causal link.
            if (mod && !caveat && !noMods && (conflict || disable || assumesMod ||
                enabled && (s.WorkshopEnabled != true || !Has(line, @"工坊|workshop|ワークショップ")) ||
                loaded && (s.Loader != AiObservation.Confirmed || !Has(line, @"[标標][记記]|marker|マーカー")) ||
                installed && s.Workshop != AiObservation.Confirmed))
            {
                if (Finding() is { } fact)
                    return T("aiEvidenceNoModCause", "目前没有证据把这次退出归因于 Mod 或插件。") + "\n" + fact;
                if (s.PlayerReportsNoMods)
                    return T("aiEvidencePlayerNoMods", "你已说明没有安装 Mod。目前没有证据把这次退出归因于插件。请核对退出前的第一条异常和故障模块。");
                if (s.Workshop == AiObservation.Denied || s.Plugins == AiObservation.Denied)
                    return T("aiEvidenceDenied", "本轮没有获准完成这项本机检查，无法确认目录或插件状态。请提供退出前的第一条异常。");
                if (s.Workshop == AiObservation.NotFound && s.Plugins == AiObservation.NotFound) return NoCandidates();
                if (s.WorkshopEnabled == false)
                    return T("aiEvidenceWorkshopDisabled", "工坊有这个版本的 Mod 登记，目前全部停用。仅凭登记无法判断出错时加载了什么。请核对故障模块和退出前的第一条异常。");
                if (s.WorkshopEnabled == true)
                    return T("aiEvidenceWorkshopEnabled", "工坊目前为这个版本启用了 Mod。这不能证明它们在出错时已加载或引发了故障。请核对故障模块和退出前的第一条异常。");
                return T("aiEvidenceMods", "现有信息无法确认 Mod 或插件导致了这次退出。请核对本次运行的故障模块和退出前的第一条异常。");
            }
            if (caveat) continue;
            if (s.FailedSteps != AiStep.None && (Steps(line) & s.FailedSteps) != 0 &&
                Has(line, @"建议|建議|请|請|下一步|试试|試試|尝试|嘗試|可以先|try |next step|please |ください") &&
                !Has(line, @"无需|無需|不用|不要|不必|别再|別再|do not|don't|already tried|必要はありません"))
                return T("aiEvidenceTried", "这一步你已经试过了，问题仍在。请对比复测和上次出错时的退出码及第一条异常，看看故障是否相同。");
            if (Has(line, @"已(?:经|經)?(?:成功)?(?:解决|解決|修复|修復|生效)|问题已好|問題已好|(?:is|has been) (?:fixed|resolved)|now in effect|解決済み|修正済み|反映済み") ||
                !s.Saved && Has(line, @"(?:已|帮你|幫你).{0,8}(?:保存|修改|调整|調整|改好|写入|寫入).{0,10}(?:设置|設定|配置|画质|畫質|分辨率|解析度)|(?:设置|設定|配置)已保存|(?:settings?|changes?) (?:were |are )?saved|設定を保存しました"))
                return s.Saved && s.OutputMatches
                    ? T("aiEvidenceOutput", "保存值与复测记录里的输出分辨率一致。还需确认原问题有没有再次出现。")
                    : s.Saved
                    ? T("aiEvidenceRetest", "设置已保存并读回。请用同一版本复测，确认原问题是否还会出现。")
                    : T("aiEvidenceNoFix", "目前还无法确认更改或修复结果。请先核对保存后的设置和同一版本的复测结果。");
            if (Has(line, @"(?:游戏|遊戲|程序|端口|檔案|文件).{0,8}(?:已损坏|已損壞|确实损坏|確實損壞)|(?:game|port) files? (?:is|are) corrupt|ファイルが破損しています") ||
                Has(line, @"显卡不兼容|顯示卡不相容|显卡不支持.{0,8}mesh|顯示卡不支援.{0,8}mesh|驱动.{0,8}导致|驅動.{0,8}導致|gpu is incompatible|driver caused|GPUは非対応|ドライバが原因|所有文件.{0,4}(?:完好|正常)|所有檔案.{0,4}正常|all files are intact"))
                return Finding() ?? T("aiEvidenceCause", "仅凭退出码或文件列表无法确定原因。请核对实际运行的版本、故障模块和退出前的第一条异常。");
        }
        return text;
    }
}
