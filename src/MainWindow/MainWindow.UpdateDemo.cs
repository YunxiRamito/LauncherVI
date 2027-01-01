using LauncherVI.Updates;
using Microsoft.UI.Xaml;

namespace LauncherVI;

/// <summary>
/// 仅 Debug 构建存在的更新演示入口：签名更新源还没配好时，用它验证
/// 设置页「更新」面板的各个状态、弹窗外观、模拟忽略状态 以及配色跟随主题。
/// Release 构建里这段代码会被完全编译掉。
/// 触发方式：启动前设置环境变量 <c>LAUNCHER_UPDATE_DEMO</c>：
/// <c>1</c> 弹窗演示；<c>panel</c> 只填面板；<c>latest</c> / <c>failed</c> / <c>ignored</c>
/// 分别对应「已是最新」「失败」「该版本已忽略」；<c>checking</c> / <c>downloading</c>
/// 验证检查中的转圈与下载进度条。
/// </summary>
public sealed partial class MainWindow
{
#if DEBUG
    private string? _demoUpdateNotes;
    private string? _demoSkippedTag;

    private async Task RunUpdateDialogDemoIfRequestedAsync()
    {
        string? mode = Environment.GetEnvironmentVariable("LAUNCHER_UPDATE_DEMO");
        if (mode is not ("1" or "panel" or "latest" or "failed" or "ignored" or "checking" or "downloading"))
            return;

        await Task.Delay(TimeSpan.FromSeconds(4), _modules.Update.Token).ConfigureAwait(true);
        if (_closed)
            return;

        const string demoVersion = "9.9.9-demo";
        switch (mode)
        {
            case "latest":
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.UpToDate, SourceConfigured: true));
                return;
            case "failed":
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Failed, demoVersion,
                    CanInstall: true, SourceConfigured: true));
                return;
            case "checking":
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Checking, IsWorking: true, SourceConfigured: true));
                return;
            case "downloading":
                _demoUpdateNotes = DemoNotes();
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Downloading, demoVersion, Progress: 42,
                    IsWorking: true, CanInstall: true, SourceConfigured: true));
                return;
        }

        _demoUpdateNotes = DemoNotes();
        if (mode == "ignored")
            _demoSkippedTag = demoVersion;
        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Available, demoVersion,
            CanInstall: true, SourceConfigured: true));
        if (mode == "panel")
            return;

        // 不构造 UpdateRelease（它的构造函数在 Updates 程序集里是 internal）：
        // 演示只验证弹窗与「稍后」写入，安装路径由真实检查流程覆盖。
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_modules.Update.Token);
        await ShowUpdateDialogAsync(demoVersion, action, _demoUpdateNotes, preview: true).ConfigureAwait(true);
    }

    /// <summary>够长的演示日志：验证面板里的滚动与「展开全文 / 收起」。</summary>
    private static string DemoNotes() => string.Join("\n", new[]
    {
        "## 0.1.0-alpha.2",
        "",
        "- 启动器自更新：发现新版本时弹窗显示更新日志，「立即安装」走签名校验 + helper 安装，",
        "  「稍后」只忽略当前版本。",
        "- 仓库面板：版本按构建日期排序，构建名显示为「2026-12-03 第3次构建」。",
        "- 弹窗统一接入主窗口调色板（背景 / 边框 / 标题 / 强调色），随暗色主题切换。",
        "- 设置页「更新」面板：版本与连接源、检查状态、更新日志预览、检查 / 立即安装都在同一处。",
        "- 端口更新：自动检查与可用更新列表移到「通用」页，和快捷栏、窗口比例同属后台行为。",
        "- 主题包：按钮音效允许 mp3，不再只认 wav。",
        "- 预编译：支持按端口配置任务数，缓存目录跟随游戏目录设置。",
        "",
        "> 这是 Debug 构建的演示文案，用来验证更新日志区域的滚动、折叠与排版。",
    });
#endif
}
