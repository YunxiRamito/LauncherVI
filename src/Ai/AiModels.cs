using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

internal sealed record AiQuotaStatus
{
    public bool Ok { get; init; }
    public bool Enabled { get; init; }
    public string PersonaName { get; init; } = "哦鲸鲸";
    public string Model { get; init; } = string.Empty;
    public string Day { get; init; } = string.Empty;
    public string Timezone { get; init; } = "Asia/Shanghai";
    public string? QuotaGroup { get; init; }
    public long? FiveHourTokenLimit { get; init; }
    public long? WeeklyTokenLimit { get; init; }
    public long? FiveHourRemainingTokens { get; init; }
    public long? WeeklyRemainingTokens { get; init; }
    public DateTimeOffset? FiveHourResetAt { get; init; }
    public DateTimeOffset? WeeklyResetAt { get; init; }
    public long? GlobalDailyTokenLimit { get; init; }
    public long? GlobalDailyRemainingTokens { get; init; }
    public DateTimeOffset? GlobalDailyResetAt { get; init; }
    public string? QuotaMode { get; init; }

    internal bool HasFixedWindows => QuotaMode == "fixed";
    internal bool HasQuotaDetails => Ok || ErrorCode is "five_hour_quota_exceeded" or "weekly_quota_exceeded" or "daily_quota_exceeded" or "global_quota_exceeded";
    internal static double? RemainingPercent(long? count, long? limit) =>
        count >= 0 && limit > 0 ? Math.Clamp(count.Value * 100d / limit.Value, 0, 100) : null;
    internal double? FiveHourPercent => RemainingPercent(FiveHourRemainingTokens, FiveHourTokenLimit);
    internal double? WeeklyPercent => RemainingPercent(WeeklyRemainingTokens, WeeklyTokenLimit);
    internal double? GlobalDailyPercent => RemainingPercent(GlobalDailyRemainingTokens, GlobalDailyTokenLimit);
    internal double? LimitingPercent => IsUnlimited ? 100
        : FiveHourPercent is double h && WeeklyPercent is double w ? Math.Min(h, w) : null;

    internal static string FormatPercent(double value)
    {
        if (!double.IsFinite(value)) return "—";
        if (value <= 0) return "0%";
        if (value >= 100) return "100%";
        // Reserve 0% and 100% for the actual endpoints, even for very large windows.
        return value is < 1 or > 99 ? $"{Math.Clamp(value, .01, 99.99):0.##}%" : $"{value:0.#}%";
    }

    internal string FormatRemaining(double? percent, Func<string, string, string> t, bool personal = true) => personal && IsUnlimited
        ? t("aiNoCap", "不限额")
        : percent is double value ? string.Format(System.Globalization.CultureInfo.CurrentCulture,
            t("aiQuotaPercentLeft", "还剩 {0}"), FormatPercent(value)) : "—";

    internal string FormatPersonalSummary(Func<string, string, string> t) => IsUnlimited
        ? $"{t("aiQuotaPersonal", "个人额度")} {t("aiNoCap", "不限额")}"
        : $"{t("aiQuotaFiveHours", "5 小时额度")} {FormatRemaining(FiveHourPercent, t)}\n" +
          $"{t("aiQuotaSevenDays", "7 天额度")} {FormatRemaining(WeeklyPercent, t)}";

    internal string FormatSummary(Func<string, string, string> t) =>
        FormatPersonalSummary(t) + $"\n{t("aiQuotaGlobalDay", "全站今日额度")} {FormatRemaining(GlobalDailyPercent, t, personal: false)}";

    public long? WeeklyUsedTokens { get; init; }
    public long? ContextWindow { get; init; }
    public string ModelLabel { get; init; } = string.Empty;
    public bool SupportsReasoningEffort { get; init; }
    public long UsedTokens { get; init; }
    public long DailyTokenLimit { get; init; }
    public long RemainingTokens { get; init; }
    public int ConsecutiveCapDays { get; init; }
    public int BanThresholdDays { get; init; } = 3;
    public int BanDurationDays { get; init; } = 7;
    public bool Banned { get; init; }
    public string? BannedUntil { get; init; }
    public bool Silenced { get; init; }
    public string? SilencedUntil { get; init; }
    public int AbuseWarnCount { get; init; }
    public string? LastAbuseReason { get; init; }
    public bool Exempt { get; init; }
    public bool Unlimited { get; init; }
    public string? ExemptReason { get; init; }
    public string? ResetAt { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }

    internal bool IsUnlimited => Unlimited || Exempt;

    internal string UnlimitedBadgeLabel => ExemptReason?.ToLowerInvariant() switch
    {
        "cocreator" => "共创无限额",
        "owner" => "站长无限额",
        "admin" => "管理员无限额",
        _ => "官方无限额"
    };
}

internal sealed record AiModerationEvent(
    string Action,
    int WarningCount,
    int SilenceDays,
    string? SilencedUntil,
    string? Reason,
    string Message);


internal static class AiOfficialOriginPolicy
{
    internal static bool IsAllowed(Uri origin) =>
        origin.IsAbsoluteUri && origin.UserInfo.Length == 0 &&
        (origin.Scheme == Uri.UriSchemeHttps && origin.IsDefaultPort &&
            origin.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc" ||
         origin.IsLoopback && (origin.Scheme == Uri.UriSchemeHttp || origin.Scheme == Uri.UriSchemeHttps));

    internal static IReadOnlyList<Uri> Resolve(bool disabled, bool manualCc, Uri cc,
        IReadOnlyList<Uri> candidates, string? configuredAi)
    {
        if (disabled) return [];
        if (manualCc) return [cc];
        if (Uri.TryCreate(configuredAi?.Trim(), UriKind.Absolute, out var ai) && IsAllowed(ai))
            return [ai];
        return candidates.Where(IsAllowed).Distinct().ToArray();
    }
}

internal static class AiOfficialAccessPolicy
{
    internal static bool IsOfficialModelLocked(bool isSignedIn) => !isSignedIn;

    internal static bool CanSendOfficialRequest(bool isSignedIn, AiQuotaStatus? quota) =>
        isSignedIn && quota is not { Banned: true } && quota is not { Silenced: true };
}

internal sealed record AiToolCall(string Id, string Name, string ArgumentsJson);

// Display only a coarse topic or a verified tool event, never model reasoning or user-provided text.
internal static class AiActivityTopic
{
    internal static string ForPrompt(string prompt, IReadOnlyList<AiChatMessage>? history = null)
    {
        static bool FollowUp(string text) => text.Length <= 30 &&
            text.Trim().TrimEnd('？', '?', '。', '！', '!', '.').ToLowerInvariant() is
                "还有吗" or "還有嗎" or "还有呢" or "還有呢" or "还有什么问题" or "還有什麼問題" or
                "继续" or "繼續" or "然后呢" or "然後呢" or "anything else" or "go on" or "continue" or "他には" or "続けて";
        if (FollowUp(prompt))
        {
            var last = history?.Reverse().FirstOrDefault(m => m.Role == "user" && !FollowUp(m.Content));
            string topic = last is null ? "aiTopicGeneral" : ForPrompt(last.Content);
            return topic == "aiTopicGeneral" ? "aiTopicContinue" : topic;
        }
        bool Has(params string[] words) => words.Any(word => prompt.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (Has("上报", "上報", "issue", "report a bug", "不具合を報告")) return "aiTopicIssue";
        if (Has("额度", "額度", "限额", "限額", "上下文", "quota", "context window", "利用枠")) return "aiTopicQuota";
        if (Has("存档", "存檔", "备份", "備份", "save game", "backup", "セーブ")) return "aiTopicSaves";
        if (Has("着色器", "著色器", "缓存", "快取", "shader", "cache", "シェーダ")) return "aiTopicShader";
        if (Has("闪退", "閃退", "报错", "報錯", "崩溃", "错误", "找不到文件", "启动失败", "啟動失敗", "crash", "error", "エラー")) return "aiTopicError";
        if (Has("仓库", "倉庫", "移植", "repo", "リポジトリ")) return "aiTopicRepo";
        if (Has("帧", "幀", "性能", "显卡", "顯卡", "fps", "gpu", "フレーム")) return "aiTopicFps";
        if (Has("工具", "tool", "ツール")) return "aiTopicTools";
        return "aiTopicGeneral";
    }
}

internal static class AiConversationLimits
{
    internal const int MaxTurns = 16;
    internal const int MaxContextChars = 128 * 1024;
    internal const int OfficialTokens = 400_000;
    internal const int OfficialMessages = 128;
    internal const int OfficialRequestBytes = 4 * 1024 * 1024;

    // Estimate only for local history eviction. The provider's prompt_tokens drives the UI.
    internal static int Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int ascii = 0;
        foreach (char c in text) if (c < 128) ascii++;
        return (ascii + 2) / 3 + text.Length - ascii;
    }
}

internal sealed record AiChatMessage
{
    public string Role { get; init; } = "user";
    public string Content { get; init; } = string.Empty;
    public IReadOnlyList<AiToolCall>? ToolCalls { get; init; }
    public string? ToolCallId { get; init; }
    public bool ToolFailed { get; init; }
    public string? ToolName { get; init; }
    public string? ReasoningContent { get; init; }
    public IReadOnlyList<AiComposerAttachment>? Attachments { get; init; }
}

internal enum AiStreamEventKind
{
    Delta,
    ToolCalls,
    Quota,
    Moderation,
    Usage,
    Done,
    Error
}

internal sealed record AiStreamEvent(
    AiStreamEventKind Kind,
    string? DeltaText = null,
    IReadOnlyList<AiToolCall>? ToolCalls = null,
    AiQuotaStatus? Quota = null,
    string? FinishReason = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    AiModerationEvent? Moderation = null,
    long? PromptTokens = null,
    long? CompletionTokens = null,
    string? ReasoningContent = null);

internal sealed class AiApiException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }
    public AiQuotaStatus? QuotaStatus { get; }

    public AiApiException(int statusCode, string errorCode, string message, AiQuotaStatus? quotaStatus = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        QuotaStatus = quotaStatus;
    }
}

internal sealed record AiConnectionTestResult(bool Ok, int LatencyMs, string Summary);

internal sealed record AiWebsiteToolDef(string Name, string RemoteName, string Description, JsonObject InputSchema);
