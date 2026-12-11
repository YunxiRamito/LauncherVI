namespace LauncherVI.Updates;

public enum UpdateUiActivity
{
    NotConfigured,
    Idle,
    Checking,
    Downloading,
    StartingHelper,
    UpToDate,
    Available,
    Failed
}

public sealed record UpdateUiSnapshot(
    UpdateUiActivity Activity,
    string? Version = null,
    double? Progress = null,
    bool IsWorking = false,
    bool CanInstall = false,
    bool SourceConfigured = false,
    // Release 日志原文（markdown）。设置页按纯文本预览，弹窗按富文本渲染，两处共用一次抓取。
    string? Notes = null,
    // 所有日志源都拉取失败（网络/限流/超时）时为 true，用于区分「拉取失败」与「该版本未提供日志」。
    bool NotesFailed = false,
    // 用户点过「该版本不再提醒」时记下的版本号；面板据此显示「已忽略 + 仍然安装」。
    string? SkippedTag = null,
    // 最近一次四源延迟测速结果（R2 / VI / VIX / GitHub），供更新页展示实时节点状态与延迟。
    IReadOnlyList<UpdateFeedProbeResult>? ProbeResults = null,
    // 当前选中的最快/生效更新源标签（R2 / VI / VIX / GitHub）。
    string? ActiveSourceLabel = null,
    // 是否在每次检查更新前自动并发测速选源（默认开启）。
    bool AutoProbeSource = true,
    // 关闭自动测速时固定优先使用的更新源标签（R2 / VI / VIX / GitHub）。
    string? PreferredSource = null)
{
    public double? ProgressPercent => Progress is { } value && double.IsFinite(value)
        ? Math.Clamp(value, 0, 100)
        : null;

    public string StatusKey => Activity switch
    {
        UpdateUiActivity.NotConfigured => "updateSourceNotConfigured",
        UpdateUiActivity.Idle => "updateIdle",
        UpdateUiActivity.Checking => "updateChecking",
        UpdateUiActivity.Downloading => "updateDownloading",
        UpdateUiActivity.StartingHelper => "updateStartingHelper",
        UpdateUiActivity.UpToDate => "updateLatest",
        UpdateUiActivity.Available => "updateAvailable",
        UpdateUiActivity.Failed => "updateFailed",
        _ => "updateFailed"
    };
}
