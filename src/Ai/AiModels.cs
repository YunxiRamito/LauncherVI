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
    public bool Rolling { get; init; }

    internal static string TimeLeft(TimeSpan span)
    {
        if (span <= TimeSpan.Zero) return "";
        if (span.TotalMinutes < 1) return "<1m";
        var t = TimeSpan.FromMinutes(Math.Ceiling(span.TotalMinutes));
        if (t.Days > 0) return t.Hours == 0 ? $"{t.Days}d" : $"{t.Days}d {t.Hours}h";
        if (t.Hours > 0) return t.Minutes == 0 ? $"{t.Hours}h" : $"{t.Hours}h {t.Minutes}m";
        return $"{t.Minutes}m";
    }
    internal bool HasRollingLimits => Rolling || (FiveHourTokenLimit > 0 && WeeklyTokenLimit > 0);
    internal bool HasQuotaDetails => Ok || ErrorCode is "five_hour_quota_exceeded" or "weekly_quota_exceeded" or "daily_quota_exceeded";
    internal static double? RemainingPercent(long? count, long? limit) =>
        count >= 0 && limit > 0 ? Math.Clamp(count.Value * 100d / limit.Value, 0, 100) : null;
    internal double? FiveHourPercent => RemainingPercent(FiveHourRemainingTokens, FiveHourTokenLimit);
    internal double? WeeklyPercent => RemainingPercent(WeeklyRemainingTokens, WeeklyTokenLimit);
    internal double? LimitingPercent => IsUnlimited ? 100 : !HasRollingLimits
        ? RemainingPercent(RemainingTokens, DailyTokenLimit)
        : FiveHourPercent is double h && WeeklyPercent is double w ? Math.Min(h, w) : null;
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
        origin.IsAbsoluteUri &&
        (string.Equals(origin.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
         (string.Equals(origin.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && origin.IsLoopback));
}

internal static class AiOfficialAccessPolicy
{
    internal static bool IsOfficialModelLocked(bool isSignedIn) => !isSignedIn;

    internal static bool CanSendOfficialRequest(bool isSignedIn, AiQuotaStatus? quota) =>
        isSignedIn && quota is not { Banned: true } && quota is not { Silenced: true };
}

internal sealed record AiToolCall(string Id, string Name, string ArgumentsJson);

internal static class AiConversationLimits
{
    internal const int MaxTurns = 16;
    internal const int MaxContextChars = 128 * 1024;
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
