using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private static async Task<string?> RuntimeEvidenceAsync(RepositoryVersion version, string portDir,
        CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMilliseconds(600));
        var checkToken = limit.Token;
        try
        {
            return await Task.Run(() => RepositoryLaunchCheck.OptionalRuntimeKeyAsync(version, portDir, checkToken),
                checkToken).WaitAsync(checkToken).ConfigureAwait(false);
        }
        catch (Exception) { return null; } // Optional diagnostics cannot suppress the original crash dialog.
    }

    /// <summary>
    /// 为启动前存档同步失败补充简洁、安全、可操作的本地化恢复建议：
    /// 始终保留原本展示给用户的具体失败原因，且不额外向错误弹窗、AI 或日志拼接本地路径。
    /// </summary>
    private string SaveFailureGuidance(string? operation, string detail) =>
        FormatSaveFailureGuidance(operation, detail, _text.Get);

    internal static string FormatSaveFailureGuidance(
        string? operation,
        string? detail,
        Func<string, string> localize)
    {
        string rawDetail = detail ?? string.Empty;
        string? key = SaveFailureGuidanceKey(operation);
        if (key is null)
            return rawDetail;

        string guidance = localize(key);
        if (string.IsNullOrWhiteSpace(guidance) || string.Equals(guidance, key, StringComparison.Ordinal))
            return rawDetail;

        string trimmedDetail = rawDetail.TrimEnd();
        string trimmedGuidance = guidance.Trim();
        if (trimmedDetail.Length == 0)
            return trimmedGuidance;
        if (trimmedDetail.Contains(trimmedGuidance, StringComparison.Ordinal))
            return rawDetail;

        return $"{trimmedDetail}\n\n{trimmedGuidance}";
    }

    internal static string? SaveFailureGuidanceKey(string? operation)
    {
        if (string.IsNullOrWhiteSpace(operation))
            return null;

        string trimmed = operation.Trim();
        if (string.Equals(trimmed, "SaveInvalid", StringComparison.OrdinalIgnoreCase))
            return "launchSaveFailureGuideInvalid";
        if (string.Equals(trimmed, "SaveSourceMissing", StringComparison.OrdinalIgnoreCase))
            return "launchSaveFailureGuideSourceMissing";
        if (string.Equals(trimmed, "SaveBackup", StringComparison.OrdinalIgnoreCase))
            return "launchSaveFailureGuideBackup";
        if (string.Equals(trimmed, "SaveCopy", StringComparison.OrdinalIgnoreCase))
            return "launchSaveFailureGuideCopy";
        if (string.Equals(trimmed, "SavePersist", StringComparison.OrdinalIgnoreCase))
            return "launchSaveFailureGuidePersist";
        if (string.Equals(trimmed, "SaveConflict", StringComparison.OrdinalIgnoreCase))
            return "launchSaveFailureGuideConflict";
        return null;
    }
}
