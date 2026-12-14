using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>
    /// 还没选游戏目录时，主界面那个按钮就是「选择游戏目录」：挑一个目录、先检查
    /// 「目录结构 + 主程序」，通过之后才落盘，并把「仓库位置 / 着色器位置」里还没设过的
    /// 两项定位到游戏目录下的默认位置（全部收在 <see cref="LauncherRuntime.SelectGameDirectory"/> 里）。
    /// <para>
    /// 目录里没有 <c>game_scarlett_master.exe</c> 时**不落盘**：弹一窗把要找的文件名和选中的目录
    /// 都写清楚，按钮继续停在「选择游戏目录」—— 用户报「选了目录却启动不了」时，大多是选到了
    /// 解压多套了一层的外层文件夹，或者游戏还没解压完。
    /// </para>
    /// 取消选择什么都不做。
    /// </summary>
    private async Task ChooseGameDirectoryAsync()
    {
        LauncherLog.Write("settings", "主界面：打开游戏目录选择器");
        string? picked = await PickGameDirectoryAsync();
        if (picked is null)
        {
            LauncherLog.Write("settings", "主界面：没有选择游戏目录（取消或选择器不可用）");
            return;
        }

        GameDirectoryProbe probe = await Task.Run(() => LauncherGameDirProbe.Inspect(picked)).ConfigureAwait(true);
        string exe = LauncherGameAssets.ScarlettExecutable;
        switch (probe.State)
        {
            case GameDirectoryState.Missing:
                LauncherLog.Write("settings", $"主界面：游戏目录不存在或不可访问：{picked}");
                ShowLauncherNotice("directory.missing", _text.Get("gameDirCheckTitle"),
                    string.Format(CultureInfo.CurrentCulture, _text.Get("gameDirCheckMissingPath"), picked));
                SetLaunchHintSticky(_text.Get("gameDirStatusMissing"));
                return;

            case GameDirectoryState.ExeMissing:
                LauncherLog.Write("settings", $"主界面：游戏目录检查未通过：{picked} 里没有 {exe}，子目录里也没有找到");
                ShowLauncherNotice("directory.exe", _text.Get("gameDirCheckTitle"),
                    string.Format(CultureInfo.CurrentCulture, _text.Get("gameDirCheckExeMissingPath"), exe, picked));
                // 提示窗关掉之后这一行还在：状态行是最容易被回头看一眼的位置。
                SetLaunchHintSticky(string.Format(CultureInfo.CurrentCulture,
                    _text.Get("gameDirCheckExeMissing"), exe));
                return;

            case GameDirectoryState.Ambiguous:
                LauncherLog.Write("settings",
                    $"主界面：游戏目录检查未通过：{picked} 的多个子目录里都有 {exe}，无法自动选择");
                ShowLauncherNotice("directory.ambiguous", _text.Get("gameDirCheckTitle"),
                    string.Format(CultureInfo.CurrentCulture, _text.Get("gameDirCheckAmbiguous"), exe, picked));
                return;

            case GameDirectoryState.Nested:
                LauncherLog.Write("settings",
                    $"主界面：游戏目录检查：{picked} 里没有 {exe}，已切到子目录 {probe.NestedDirectory}");
                LauncherRuntime.SelectGameDirectory(probe.NestedDirectory);
                UpdateLaunchAvailability();
                SetLaunchHint(string.Format(CultureInfo.CurrentCulture, _text.Get("gameDirCheckNested"),
                    Path.GetFileName(probe.Executable), probe.NestedDirectory));
                return;

            case GameDirectoryState.Ready:
                LauncherRuntime.SelectGameDirectory(picked);
                UpdateLaunchHint();
                UpdateLaunchAvailability();
                if (probe.HasStructureWarning)
                {
                    LauncherLog.Write("settings",
                        $"主界面：游戏目录结构提醒：{picked}；缺归档 {probe.MissingArchives.Count} 个；"
                        + $"完整归档位置：{(probe.ArchiveDirectory.Length > 0 ? probe.ArchiveDirectory : "无")}");
                    ShowLauncherNotice("directory.archives", _text.Get("launchGameArchivesTitle"), DescribeStructure(probe));
                }
                return;
        }
    }

    /// <summary>结构提醒的正文：归档被解到了别的层 / 主程序旁边缺了几个。</summary>
    private string DescribeStructure(GameDirectoryProbe probe)
    {
        if (probe.ArchiveDirectory.Length > 0)
            return string.Format(CultureInfo.CurrentCulture,
                _text.Get("gameDirCheckArchivesElsewhere"), probe.ArchiveDirectory);
        if (probe.MissingArchives.Count > 0)
            return string.Format(CultureInfo.CurrentCulture,
                _text.Get("gameDirCheckArchivesMissing"), probe.MissingArchives.Count, probe.MissingArchives[0]);
        return string.Empty;
    }

    /// <summary>
    /// 目录选择器：HWND 取不到时 InitializeWithWindow 会失败，所以先判一次空句柄，
    /// 拿不到句柄宁可不开（记一行日志），也不让异常从 async void 里逃出去。
    /// </summary>
    private async Task<string?> PickGameDirectoryAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception error) when (error is InvalidOperationException
                                          or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException
                                          or IOException)
        {
            // 选择器起不来（没有前台、HWND 无效、被策略拦下）时只记日志：按钮停原样，别把异常抛进 async void。
            LauncherLog.Write("settings",
                $"主界面：打开游戏目录选择器失败：{error.GetType().Name} 0x{error.HResult:X8} {error.Message}");
            return null;
        }
    }
}
