using System.Globalization;
using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class GamePreflight(Func<LauncherSettings> read, Func<string> gameExePath,
    Func<string?, bool> selectGameDirectory, Func<string, string> localize)
{
    internal async Task<string?> ResolveNestedGameDirectoryAsync(CancellationToken token, LauncherJob? job = null, Func<bool>? current = null)
    {
        var settings = read();
        string root = settings.GameDir;
        string gameExe = settings.GameExe;
        if (root.Length == 0 || (gameExe.Length > 0 && !string.Equals(gameExe,
            LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase)))
            return null;

        string nested = await Task.Run(() => LauncherGameAssets.FindNestedGameDirectory(root), token).WaitAsync(token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        if (nested.Length == 0 || current?.Invoke() == false)
            return null;

        // Keep the existing deployment and shader cache roots and leave both game copies untouched.
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(settings, read()) || settings.GameDir != root || settings.GameExe != gameExe) return null;
        if (!selectGameDirectory(nested)) throw new IOException(localize("updatePreferenceSaveFailed"));
        job?.Log($"启动前预检：已定位到含游戏程序和完整归档的子目录 {nested}");
        return nested;
    }

    internal async Task<LaunchPreflightFailure?> CheckAsync(LauncherJob job, bool needsPath, CancellationToken token, Func<bool>? current = null)
    {
        token.ThrowIfCancellationRequested();
        var settings = read();
        if (!needsPath)
        {
            // 契约里没有 {gameExe}/{gameDir}：这个端口不需要外部游戏，不拿游戏目录去拦它。
            job.Log("启动前预检：契约没有引用游戏路径，跳过游戏目录检查");
            return null;
        }

        if (!ArchiveCheckDisabled(settings.Params))
            await ResolveNestedGameDirectoryAsync(token, job, current).ConfigureAwait(true);
        if (current?.Invoke() == false) throw new OperationCanceledException(token);
        settings = read();
        var directory = settings.GameDir;
        var executable = gameExePath();
        if (executable.Length > 0)
        {
            var result = await DescribeArchiveProblemAsync(job, settings, executable, token).ConfigureAwait(true);
            if (current?.Invoke() == false || !ReferenceEquals(settings, read()) ||
                settings.GameDir != directory || gameExePath() != executable)
                throw new OperationCanceledException(token);
            token.ThrowIfCancellationRequested();
            if (result is { } problem)
            {
                return new(problem.Operation, problem.Message, null);
            }
            job.Log($"启动前预检：游戏目录就绪 {settings.GameDir}");
            return null;
        }

        bool empty = string.IsNullOrWhiteSpace(settings.GameDir);
        string detail = empty
            ? "未设置游戏目录"
            : $"游戏目录里找不到游戏程序（gameDir={settings.GameDir}，gameExe={(settings.GameExe.Length > 0 ? settings.GameExe : LauncherScan.GameExeName)}）";
        job.Log($"启动前预检未通过：{detail}；这份契约的启动参数引用了游戏路径，"
                + "端口没有它就会在自己的目录里找游戏然后退出。请到「设置 → 游戏目录」里指定。", "error");
        // 留在这里直到用户处理：状态行本身也会写「游戏目录未设置（设置 → 游戏目录）」，
        // 这条只是把"你刚点的这一下为什么没动"当场说清楚。
        return new(empty ? "Missing" : "Invalid", detail, empty ? "launchGameDirMissingHint" : "launchGameDirInvalidHint");
    }

    /// <summary>
    /// 归档预检：游戏程序在、<c>.rpf</c> 不在旁边时返回要说给用户的话；能继续启动时返回 null。
    /// <para>
    /// 端口（Darner / VIctory）只在游戏 exe 旁边找归档，缺一个就自己 exit 1，
    /// 用户看到的是「游戏异常退出（代码 1）」。这里把同一件事提前判掉，并指出
    /// 整套归档其实在哪一层 —— 常见原因是解压时多套了一个文件夹。
    /// </para>
    /// <para>
    /// 用户在启动参数里显式关掉端口的归档检查（<c>--set DARNER_ARCHIVE_CHECK=0</c>）
    /// 时不拦：那是给知道自己目录结构的用户留的口子，端口本身也认这个开关。
    /// </para>
    /// </summary>
    private async Task<(string Operation, string Message)?> DescribeArchiveProblemAsync(
        LauncherJob job, LauncherSettings settings, string gameExe, CancellationToken token)
    {
        if (ArchiveCheckDisabled(settings.Params))
        {
            job.Log("启动前预检：已用 --set DARNER_ARCHIVE_CHECK=0 关掉端口归档检查，跳过归档预检");
            return null;
        }

        LauncherGameAssets.ArchiveCheck check;
        try
        {
            // 子目录探测是真的读盘（多套两层时最坏要列几百个目录），别占 UI 线程。
            check = await Task.Run(() => LauncherGameAssets.Inspect(gameExe), token).WaitAsync(token).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            job.Log($"启动前预检：归档检查读盘失败（{error.GetType().Name} {error.Message}），跳过", "warn");
            return null;
        }

        string gameDir = Path.GetDirectoryName(gameExe) ?? settings.GameDir;
        if (check.Ok)
        {
            if (string.Equals(Path.GetFileName(gameExe), LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase)
                && LauncherGameAssets.MissingArchives(gameDir).Count < LauncherGameAssets.Archives.Length)
            {
                var missingDlls = LauncherGameAssets.MissingTitleDlls(gameDir);
                if (missingDlls.Count > 0)
                {
                    job.Log($"启动前预检警告：{gameDir} 缺少 {missingDlls.Count} 个随附标题 DLL（{string.Join("、", missingDlls)}），" +
                            "运行时可能报 missing binding 并在初始化阶段崩溃", "warn");
                }
            }
            return null;
        }

        // 标题的导入表引用这 4 个随附 DLL 的导出。缺了 larp 会在绑定阶段打印
        // 「0 title, N missing」，随后在系统初始化阶段触发 0x80000003；
        // 归档的问题一并说清楚，用户才知道这一份目录到底缺什么。
        var absentDlls = LauncherGameAssets.MissingTitleDlls(gameDir);
        string dllNote = absentDlls.Count == 0
            ? string.Empty
            : "\n" + string.Format(CultureInfo.CurrentCulture, localize("launchGameTitleDllsMissingFormat"),
                absentDlls.Count, string.Join("、", absentDlls), gameDir);
        if (absentDlls.Count > 0)
            job.Log($"启动前预检未通过：{gameDir} 还缺 {absentDlls.Count} 个随附标题 DLL（{string.Join("、", absentDlls)}）", "error");

        if (check.ArchiveDir.Length > 0)
        {
            job.Log($"启动前预检未通过：{gameDir} 里没有归档，整套 .rpf 在 {check.ArchiveDir}", "error");
            return ("ArchivesNested", string.Format(CultureInfo.CurrentCulture, localize("launchGameArchivesNestedFormat"),
                check.ArchiveDir, gameDir) + dllNote);
        }

        if (check.Missing.Count == LauncherGameAssets.Archives.Length)
        {
            job.Log($"启动前预检未通过：{gameDir} 里一个游戏归档都没有", "error");
            return ("ArchivesEmpty", string.Format(CultureInfo.CurrentCulture, localize("launchGameArchivesEmptyFormat"), gameDir) + dllNote);
        }

        string list = string.Join("、", check.Missing);
        job.Log($"启动前预检未通过：{gameDir} 缺 {check.Missing.Count} 个归档 —— {list}", "error");
        return ("ArchivesPartial", string.Format(CultureInfo.CurrentCulture, localize("launchGameArchivesPartialFormat"),
            check.Missing.Count, list, gameDir) + dllNote);
    }

    /// <summary>用户在启动参数里关掉了端口的归档检查吗（<c>DARNER_ARCHIVE_CHECK=0</c>）。</summary>
    private static bool ArchiveCheckDisabled(LaunchParamsSettings parameters)
    {
        foreach (var entry in parameters.ExtraSets ?? [])
        {
            if (entry is { Enabled: true } && string.Equals(entry.Name?.Trim(), "DARNER_ARCHIVE_CHECK", StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Value?.Trim(), "0", StringComparison.Ordinal))
                return true;
        }
        foreach (string argument in parameters.ExtraArgs)
        {
            if (string.Equals(argument.Trim(), "DARNER_ARCHIVE_CHECK=0", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
