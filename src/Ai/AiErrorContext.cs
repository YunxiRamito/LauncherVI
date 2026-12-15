using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Ai;

internal sealed record AiErrorContext(
    string Title,
    string Summary,
    int? ExitCode = null,
    string Stage = "runtime",
    string? RepoId = null,
    string? LogExcerpt = null);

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
        sb.AppendLine("我在 Launcher VI 遇到了一个错误，请你立即帮我排查根因并给出可执行修复步骤（可先调用 get_diagnostics / get_launcher_status，如已启用官网资料也可调用 site_diagnose_error）：");
        sb.AppendLine($"- 错误标题：{SanitizeText(context.Title, 160)}");
        sb.AppendLine($"- 发生阶段：{SanitizeText(context.Stage, 64)}");
        if (context.ExitCode is int code)
            sb.AppendLine($"- 退出码：0x{code:X8} ({code})");
        if (!string.IsNullOrWhiteSpace(context.RepoId))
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
            sb.AppendLine("- 相关日志/诊断片段：");
            sb.AppendLine("```");
            sb.AppendLine(excerpt);
            sb.AppendLine("```");
        }

        sb.Append("请用简洁中文指出最可能的原因；如果是安全可自动修复的配置问题，请说明后再调用工具调整或打开对应设置页。");
        return sb.ToString();
    }
}
