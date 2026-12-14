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
