using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class AiChatDrawerPane
{
    // Like regular answers these may be sent with a later question. No paths,
    // account details, connection addresses, or arbitrary setting values.
    private async Task<string> BuildLocalOverviewAsync(bool shaders, CancellationToken ct)
    {
        var s = await Task.Run(() => LauncherSettingsStore.Load(persistMigration: false), ct);
        ct.ThrowIfCancellationRequested();
        string Clean(string value) => value.Length is > 0 and <= 120 &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.' or '+') ? value : "—";
        string auto = s.Precompile.AutoPruneCache
            ? string.Format(T("aiLocalAutoPrune", "自动清理上限 {0} GB"), s.Precompile.AutoPruneMaxGb)
            : T("aiLocalNoPrune", "自动清理已关闭");
        if (shaders)
        {
            var roots = LauncherPrecompile.ManagedShaderCacheRoots(s).ToArray();
            var sizes = await Task.Run(() => LauncherShaderCleanup.MeasureRoots(roots)
                .Select(item => { ct.ThrowIfCancellationRequested(); return item.Bytes; }).ToArray(), ct);
            ct.ThrowIfCancellationRequested();
            return string.Format(T("aiLocalCacheSummary", "已检查 {0} 个缓存目录，共占用 {1}。{2}。本次没有删除文件。"),
                sizes.Length, LauncherPaths.FormatBytes(sizes.Sum()), auto)
                + "\n[[launcher-actions]]{\"actions\":[{\"type\":\"page\",\"target\":\"settings/shaders\"}]}[[/launcher-actions]]";
        }
        var appearance = LauncherAppearanceFile.Load();
        return string.Format(T("aiLocalSettingsSummary", "Launcher VI {0}\n当前仓库 {1} · {2}\n界面主题 {3} · 缩放 {4:P0}\n着色器缓存 · {5}"),
            LauncherBuildInfo.DisplayVersion, Clean(s.Ui.SelectedRepo), Clean(s.Ui.SelectedVersion),
            appearance.Theme, appearance.EffectiveScalePercent(XamlRoot?.Size.Width ?? ActualWidth,
                XamlRoot?.Size.Height ?? ActualHeight) / 100d, auto)
            + "\n[[launcher-actions]]{\"actions\":[{\"type\":\"page\",\"target\":\"settings\"},{\"type\":\"page\",\"target\":\"launch-params\"}]}[[/launcher-actions]]";
    }
}
