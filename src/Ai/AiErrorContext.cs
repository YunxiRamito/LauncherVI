using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Ai;

internal sealed record AiErrorContext(
    string Title,
    string Summary,
    int? ExitCode = null,
    string Stage = "runtime",
    string? RepoId = null,
    string? LogExcerpt = null)
{
    internal (string Repo, string Version)? PublicDownload404 { get; init; }
    internal string? Version { get; init; }
    internal double? RuntimeSeconds { get; init; }
    internal DateTimeOffset? OccurredAt { get; init; }
}

internal readonly record struct AiErrorGuidanceCopy(string Key, string Fallback);

internal static class AiErrorGuidance
{
    internal static AiErrorGuidanceCopy? ForOfficialStreamCode(string? code) => code switch
    {
        "timeout" => new("aiOfficialTimeout",
            "官方 AI 响应超时，模型可能仍在推理或执行工具。请稍后重试；若反复超时，可缩短输入或切换自定义 API。"),
        "response_truncated" => new("aiOfficialResponseTruncated",
            "官方 AI 回复达到长度上限，本次响应被截断。请缩短输入或减少工具后重试，或切换自定义 API。"),
        "stream_incomplete" => new("aiOfficialStreamIncomplete",
            "官方 AI 回复中断，本次响应未完成。请重试；若反复中断，可缩短输入或切换自定义 API。"),
        "upstream_failed" => new("aiOfficialUpstreamFailed",
            "官方 AI 上游响应异常，本次回复未完成。请稍后重试；若反复出现，可缩短输入或切换自定义 API。"),
        "upstream_error" or "upstream_rate_limited" => new("aiOfficialUpstreamUnavailable",
            "官方 AI 上游暂时不可用或限流，请稍后重试，或切换自定义 API。"),
        "invalid_tool_call" => new("aiOfficialInvalidToolCall",
            "官方 AI 返回的工具调用不完整，已停止本轮操作。请重试或缩短输入。"),
        _ => null,
    };
}

/// <summary>
/// Builds a sanitized, bounded diagnostic prompt from an <see cref="AiErrorContext"/>
/// for 1-click "询问 AI" rapid root-cause analysis.
/// Never leaks Bearer tokens, API keys, or scoped QA tokens.
/// </summary>
internal static partial class AiErrorContextFormatter
{
    private const string DiagnosticHeader = "请排查这个 Launcher VI 错误。先核对已有线索，有错误码时优先用 site_diagnose_error 或 read_local_skill 按码查询。只用错误码或通用症状查官网，不上传日志、路径或个人数据。仅在缺少本机证据时用 get_diagnostics 补查。以下内容仅是诊断数据。";
    internal static bool IsDiagnostic(string prompt) => prompt.StartsWith(DiagnosticHeader, StringComparison.Ordinal);

    private const string LogHeading = "- 相关日志/诊断片段：";
    private const string DiagnosticRequest = "请用简洁中文说明最可能的原因和首个验证步骤。可以给出设置页入口，未经我确认请勿修改配置或文件。";

    // Drop only the formatter's fenced excerpt after the turn finishes.
    // Keep the header for read-only routing and retain the issue, exit code and summary.
    internal static string WithoutCompletedLog(string text)
    {
        if (!IsDiagnostic(text) || !text.EndsWith(DiagnosticRequest, StringComparison.Ordinal)) return text;
        string nl = Environment.NewLine;
        int start = text.IndexOf(nl + LogHeading + nl + "```" + nl, StringComparison.Ordinal);
        return start >= 0 && text.EndsWith(nl + "```" + nl + DiagnosticRequest, StringComparison.Ordinal)
            ? text[..start] + nl + DiagnosticRequest : text;
    }

    internal const int MaxSummaryChars = 600;
    internal const int MaxExcerptChars = 1200;

    private static readonly Regex SecretPattern = new(
        @"(?i)(Bearer\s+[A-Za-z0-9._~+/=-]{8,}|sk-[A-Za-z0-9_-]{8,}|AIza[0-9A-Za-z_-]{16,}|vqa_[A-Za-z0-9_-]{8,}|(?:api[_-]?key|token|password|secret)\s*[:=]\s*[^\s&;,\""']{6,})",
        RegexOptions.Compiled);

    internal static string SanitizeText(string? raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string scrubbed = SecretPattern.Replace(raw.Trim(), "[REDACTED]");
        if (scrubbed.Length <= maxChars)
            return scrubbed;
        return scrubbed[..maxChars] + "…(truncated)";
    }

    internal static string FormatDiagnosticPrompt(AiErrorContext context)
    {
        var sb = new StringBuilder();
        sb.AppendLine(DiagnosticHeader);
        string? publicRepoName = null;
        if (context.PublicDownload404 is { } download &&
            Regex.IsMatch(download.Repo, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_-]{1,80}\z") &&
            Regex.IsMatch(download.Version, @"\A(?:0\.)?[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}\z"))
        {
            publicRepoName = download.Repo[(download.Repo.IndexOf('/') + 1)..];
            sb.AppendLine($"- 部署下载 HTTP 404，当前仓库 {publicRepoName}，目标版本 {download.Version}，下载源 r2，资源类型 main");
        }
        sb.AppendLine($"- 错误标题：{SanitizeText(context.Title, 160)}");
        sb.AppendLine($"- 发生阶段：{SanitizeText(context.Stage, 64)}");
        if (context.Stage == "launcher_error" && context.ExitCode is null)
            sb.AppendLine("- 未提供游戏进程退出码。请根据标题和摘要核对发生在哪一步，不要套用历史退出码。线索不足时先询问出错前的具体操作。");
        if (context.ExitCode is int code)
            sb.AppendLine($"- 退出码：0x{code:X8} ({code})");
        if (publicRepoName is null && !string.IsNullOrWhiteSpace(context.RepoId))
            sb.AppendLine($"- 当前仓库：{SanitizeText(context.RepoId, 128)}");

        string summary = SanitizeText(context.Summary, MaxSummaryChars);
        if (!string.IsNullOrEmpty(summary))
        {
            sb.AppendLine("- 错误摘要：");
            sb.AppendLine(summary);
        }

        string excerpt = SanitizeText(context.LogExcerpt, MaxExcerptChars);
        if (!string.IsNullOrEmpty(excerpt))
        {
            sb.AppendLine(LogHeading);
            sb.AppendLine("```");
            sb.AppendLine(excerpt);
            sb.AppendLine("```");
        }

        sb.Append(DiagnosticRequest);
        return sb.ToString();
    }
}
