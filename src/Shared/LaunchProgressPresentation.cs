using System.Globalization;
using System.Text.RegularExpressions;

namespace LauncherVI.Shared;

/// <summary>
/// 无主题内联启动进度卡片的纯展示模型：拆分阶段标题、可换行副文案、独立计时与真进度百分比，
/// 避免把长文案硬塞进窄启动按钮导致截断。
/// </summary>
public sealed record LaunchProgressSnapshot(
    string StageTitle,
    string DetailText,
    string ElapsedText,
    double? Percentage,
    string PercentText,
    bool IsIndeterminate,
    string StageGlyph,
    string AccessibleSummary);

public static partial class LaunchProgressPresentation
{
    // A stage percentage needs a real denominator. Job progress also contains estimated
    // bands for work that has not started, so it cannot be used on the inline card.
    internal static double? StagePercent(long completed, long total) =>
        total > 0 ? Math.Clamp(completed / (double)total * 100, 0, 100) : null;

    // Follow the latest measurement from the displayed value, independently of report
    // frequency. A 45 ms time constant closes 96% of the gap between 150 ms CC reports.
    internal static double AdvanceBar(double current, double target, TimeSpan elapsed, bool reduceMotion)
    {
        if (reduceMotion || target <= current)
            return target;

        double remaining = (target - current) * Math.Exp(-Math.Max(0, elapsed.TotalMilliseconds) / 45);
        return remaining < 0.02 ? target : target - remaining;
    }

    internal static bool OverlapsControls(double left, double top, double right, double bottom,
        double panelWidth, double panelHeight) =>
        panelWidth > 0 && panelHeight > 0 && right > left && bottom > top &&
        left < panelWidth + 8 && right > -8 && top < panelHeight + 8 && bottom > -8;

    public const string DownloadGlyph = "\uE896";
    public const string VerifyGlyph = "\uE895";
    public const string ShaderGlyph = "\uE945";
    public const string LaunchGlyph = "\uE768";

    [GeneratedRegex(@"\s*[·•]\s*(?<elapsed>\d{1,3}:\d{2})\s*$")]
    private static partial Regex TrailingElapsedRegex();

    public static LaunchProgressSnapshot Build(
        string? rawStatus,
        double? percentage,
        string fallbackStageTitle,
        TimeSpan? fallbackElapsed = null)
    {
        string safeFallback = string.IsNullOrWhiteSpace(fallbackStageTitle)
            ? "启动游戏中"
            : fallbackStageTitle.Trim();

        string trimmed = rawStatus?.Trim() ?? string.Empty;
        string elapsedText = string.Empty;
        string body = trimmed;

        if (body.Length > 0)
        {
            var match = TrailingElapsedRegex().Match(body);
            if (match.Success)
            {
                elapsedText = match.Groups["elapsed"].Value;
                body = body[..match.Index].TrimEnd();
            }
        }

        if (elapsedText.Length == 0 && fallbackElapsed is { } span && span >= TimeSpan.Zero)
        {
            elapsedText = $"{(int)span.TotalMinutes}:{span.Seconds:D2}";
        }

        double? clamped = percentage is { } value && double.IsFinite(value)
            ? Math.Clamp(value, 0, 100)
            : null;
        string percentText = clamped is { } pct
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(pct, MidpointRounding.AwayFromZero)}%")
            : string.Empty;

        string stageGlyph = PickStageGlyph(body);
        string stageTitle = safeFallback;
        string detailText = string.Equals(body, safeFallback, StringComparison.Ordinal) ? string.Empty : body;

        var summaryParts = new List<string>(4) { stageTitle };
        if (detailText.Length > 0) summaryParts.Add(detailText);
        if (percentText.Length > 0) summaryParts.Add(percentText);
        if (elapsedText.Length > 0) summaryParts.Add(elapsedText);

        return new LaunchProgressSnapshot(
            StageTitle: stageTitle,
            DetailText: detailText,
            ElapsedText: elapsedText,
            Percentage: clamped,
            PercentText: percentText,
            IsIndeterminate: clamped is null,
            StageGlyph: stageGlyph,
            AccessibleSummary: string.Join(" · ", summaryParts));
    }

    public static string PickStageGlyph(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return LaunchGlyph;

        if (ContainsAny(text, "下载", "download", "ダウンロード", "下載", "MB", "KB", "GB"))
            return DownloadGlyph;
        if (ContainsAny(text, "着色器", "管线", "预热", "预编译", "shader", "pipeline", "シェーダー", "著色器"))
            return ShaderGlyph;
        if (ContainsAny(text, "校验", "解压", "验证", "部署", "verify", "extract", "deploy", "検証", "展開", "校驗"))
            return VerifyGlyph;
        return LaunchGlyph;
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (string needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
