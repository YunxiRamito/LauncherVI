using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// 直接放在 <c>mods/</c> 文件夹里的本地 Mod 的文件级管理。
///
/// Mod 页「当前 mods 文件夹内容」以前只列文件名：从创意工坊安装的 Mod 有启用/禁用开关和
/// 台账卸载，手动放进来的 <c>.dll</c> / <c>.asi</c> 却一项管理操作都没有。这里补上同样两件事 ——
/// <c>x.dll</c> ↔ <c>x.dll.disabled</c> 改名、删除单个文件/文件夹 —— 且全程只动
/// 调用方给定的 mods 根目录之内的条目，拒绝符号链接。
/// </summary>
internal static class LauncherLocalMods
{
    internal const string DisabledSuffix = LauncherWorkshopStore.DisabledSuffix;

    // File discovery is read-only. A repository extra or a loose file has no Workshop
    // identity and must never acquire package update, migration or uninstall rights.
    internal sealed record InstalledFile(string Path, string Repo, string Version, string BuildId,
        bool IsExtra, bool Enabled);

    internal static IReadOnlyList<InstalledFile> DiscoverInstalled(
        IEnumerable<(string Root, InstalledBuild? Build)> folders, IEnumerable<WorkshopInstalledRecord> tracked)
    {
        static string Key(string path) => IsDisabledName(path) ? path[..^DisabledSuffix.Length] : path;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in tracked)
        {
            if (!string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var relative in record.Files.Concat(record.DisabledFiles))
                if (LauncherPaths.TryResolveInside(record.InstalledPath, relative, out var full))
                    seen.Add(Key(full));
        }

        var result = new List<InstalledFile>();
        foreach (var (root, build) in folders)
        {
            try
            {
                if (!Directory.Exists(root) || LauncherPaths.HasReparsePoint(build?.Directory ?? root, root))
                    continue;
                var extras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (build?.Extras is { } manifests)
                {
                    foreach (var manifest in manifests.Values)
                    {
                        if (manifest?.Files is null || !Path.IsPathFullyQualified(manifest.Target ?? "")) continue;
                        foreach (var file in manifest.Files)
                            if (file is not null && LauncherPaths.TryResolveInside(manifest.Target!, file.RelativePath, out var path)
                                && LauncherPaths.IsInside(root, path))
                                extras.Add(Key(path));
                    }
                }
                // Only top-level loadable files. ZIPs remain available in the folder view.
                foreach (var entry in Directory.EnumerateFiles(root).OrderBy(IsDisabledName))
                {
                    if (!IsToggleableName(entry) || IsRadioFile(entry) || !LauncherPaths.TryResolveFileInside(root, entry, out var full)
                        || !seen.Add(Key(full))) continue;
                    result.Add(new(full, build?.Repo ?? "", build?.Version ?? "", build?.BuildId ?? "",
                        extras.Contains(Key(full)), !IsDisabledName(full)));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A disconnected build must not hide installations in other repositories.
                LauncherLog.Write("workshop", $"Cannot list local mods: {error.Message}");
            }
        }
        return result;
    }

    internal static bool IsRadioFile(string path) => LauncherPaths.IsRadioFile(path);

    // Presence is useful for discovery and removal warnings only. The adapter
    // must verify ownership and status before any radio operation.
    internal static bool HasRadioFiles(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return false;
        string mods = Path.Combine(directory, "mods");
        if (!Directory.Exists(mods) || LauncherPaths.HasReparsePoint(directory, mods)) return false;
        string owned = Path.Combine(mods, "Better Radio");
        return LauncherPaths.TryResolveFileInside(mods, "BetterRadio-GameAudio.dll", out _) ||
               LauncherPaths.TryResolveFileInside(mods, "BetterRadio-GameAudio.dll.disabled", out _) ||
               (Directory.Exists(owned) && !LauncherPaths.HasReparsePoint(mods, owned));
    }

    internal static bool RemovesRadioFiles(IReadOnlyList<string> folders, IEnumerable<InstalledBuild> installed) =>
        folders.Any(HasRadioFiles) || installed.Any(b => HasRadioFiles(b.Directory) &&
            folders.Any(root => LauncherPaths.IsInside(root, b.Directory)));

    internal static string RadioNotice(string language) => Loc(language,
        "请在 Better Radio 专用菜单中管理电台文件。",
        "請在 Better Radio 專用選單中管理電台檔案。",
        "Manage radio files from the Better Radio menu.",
        "ラジオのファイルは Better Radio 専用メニューで管理してください。");

    /// <summary>一次文件级操作的结果；<see cref="Message"/> 已经是当前语言的成品文案。</summary>
    internal readonly record struct Result(bool Ok, string Message, string Path);

    /// <summary>名字是不是「已禁用」形态（<c>.disabled</c> 结尾）。</summary>
    internal static bool IsDisabledName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>这个条目能不能在启用/禁用之间切换：<c>.dll</c> 与 <c>.asi</c> 两种插件文件可以。</summary>
    internal static bool CanToggle(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsRadioFile(path) || !File.Exists(path))
            return false;
        return IsToggleableName(Path.GetFileName(path));
    }

    /// <summary><c>.dll</c> / <c>.asi</c> 及其 <c>.disabled</c> 形态都算可开关的插件文件。</summary>
    private static bool IsToggleableName(string name) =>
        name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".dll" + DisabledSuffix, StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".asi", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".asi" + DisabledSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 文件名算不算「Mod 条目」：可切换的 <c>.dll</c> / <c>.asi</c>（含 <c>.disabled</c>），
    /// 以及 <c>.zip</c> 形态的 Mod 包。<c>.ini</c>、日志、说明文件都不算，界面上不列。
    /// </summary>
    internal static bool IsModFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        return IsToggleableName(name) || IsArchiveFileName(name);
    }

    /// <summary>是不是 <c>.zip</c> 形态的 Mod 包（不能开关，只能卸载或导入）。</summary>
    internal static bool IsArchiveFileName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 启用或禁用一个本地 <c>.dll</c> / <c>.asi</c>：禁用改成 <c>name.dll.disabled</c> /
    /// <c>name.asi.disabled</c>，启用改回来。不改文件内容；重新启用即可完全恢复。
    /// </summary>
    internal static Result SetEnabled(string modsRoot, string entryPath, bool enable, string language = "zh-CN",
        Func<string, string?>? runningProcessChecker = null)
    {
        if (!TryResolveEntry(modsRoot, entryPath, language, out string full, out Result invalid))
            return invalid;

        if (Directory.Exists(full) || !CanToggle(full))
        {
            return Fail(Loc(language,
                "只有 .dll / .asi 文件支持启用/禁用切换；文件夹和其他文件请直接卸载。",
                "只有 .dll / .asi 檔案支援啟用/停用切換；資料夾和其他檔案請直接解除安裝。",
                "Only .dll / .asi files can be enabled/disabled; uninstall folders and other files instead.",
                ".dll / .asi ファイルのみ有効化/無効化できます。フォルダーなどはアンインストールしてください。"), full);
        }

        string name = Path.GetFileName(full);
        bool disabled = IsDisabledName(name);
        // 提示里始终说用户认得的那个文件名（禁用态去掉 .disabled 后缀）。
        string baseName = disabled ? name[..^DisabledSuffix.Length] : name;
        if (disabled == !enable)
        {
            return Fail(disabled
                ? Loc(language, "该文件已经是禁用状态。", "該檔案已經是停用狀態。", "That file is already disabled.",
                    "そのファイルはすでに無効化されています。")
                : Loc(language, "该文件已经是启用状态。", "該檔案已經是啟用狀態。", "That file is already enabled.",
                    "そのファイルはすでに有効になっています。"), full);
        }

        string? running = RunningProcess(modsRoot, runningProcessChecker);
        if (!string.IsNullOrEmpty(running))
            return Fail(FormatProcessLocked(language, running), full);

        string target = enable ? full[..^DisabledSuffix.Length] : full + DisabledSuffix;
        if (!LauncherPaths.IsInside(Path.GetFullPath(modsRoot), target))
        {
            return Fail(Loc(language,
                "目标路径不在当前 mods 文件夹内，已取消操作。",
                "目標路徑不在目前 mods 資料夾內，已取消操作。",
                "The target path is outside the current mods folder. Nothing was changed.",
                "対象パスが現在の mods フォルダー外のため、操作を中止しました。"), full);
        }
        if (File.Exists(target) || Directory.Exists(target))
        {
            return Fail(string.Format(Loc(language,
                    "已存在同名文件「{0}」，未覆盖，请先处理它。",
                    "已存在同名檔案「{0}」，未覆寫，請先處理它。",
                    "A file named \"{0}\" already exists; nothing was overwritten.",
                    "同名の「{0}」が既に存在するため上書きしませんでした。"), Path.GetFileName(target)), full);
        }

        try
        {
            File.Move(full, target);
            LauncherLog.Write("workshop", $"Local mod {(enable ? "enabled" : "disabled")}: {full} -> {target}");
            return new Result(true, enable
                ? Loc(language, $"已启用「{baseName}」。", $"已啟用「{baseName}」。", $"Enabled \"{baseName}\".", $"「{baseName}」を有効化しました。")
                : string.Format(Loc(language,
                    "已禁用「{0}」（文件改名为 {1}，随时可恢复）。",
                    "已停用「{0}」（檔案改名為 {1}，隨時可恢復）。",
                    "Disabled \"{0}\" (renamed to {1}; enable it again to restore).",
                    "「{0}」を無効化しました（{1} に改名。いつでも元に戻せます）。"), baseName, Path.GetFileName(target)),
                target);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Fail(string.Format(Loc(language,
                "操作失败（文件可能被游戏占用，请先关闭游戏）：{0}",
                "操作失敗（檔案可能被遊戲佔用，請先關閉遊戲）：{0}",
                "Operation failed (the file may be in use; close the game first): {0}",
                "操作に失敗しました（ファイルが使用中の可能性があります。ゲームを終了してから再試行してください）：{0}"),
                error.Message), full);
        }
    }

    /// <summary>删除一个本地 mods 条目（文件或整个文件夹）。调用方负责先让用户确认。</summary>
    internal static Result Remove(string modsRoot, string entryPath, string language = "zh-CN",
        Func<string, string?>? runningProcessChecker = null)
    {
        if (!TryResolveEntry(modsRoot, entryPath, language, out string full, out Result invalid))
            return invalid;

        string root = Path.GetFullPath(modsRoot);
        if (LauncherWorkshopRegistry.SameNormalizedPath(full, root))
        {
            return Fail(Loc(language,
                "不能删除 mods 文件夹本身。",
                "不能刪除 mods 資料夾本身。",
                "The mods folder itself cannot be deleted.",
                "mods フォルダー自体は削除できません。"), full);
        }

        string? running = RunningProcess(modsRoot, runningProcessChecker);
        if (!string.IsNullOrEmpty(running))
            return Fail(FormatProcessLocked(language, running), full);

        string name = Path.GetFileName(full);
        try
        {
            if (Directory.Exists(full))
                Directory.Delete(full, recursive: true);
            else
                File.Delete(full);
            LauncherLog.Write("workshop", $"Removed local mod entry: {full}");
            return new Result(true, Loc(language,
                $"已删除「{name}」。",
                $"已刪除「{name}」。",
                $"Deleted \"{name}\".",
                $"「{name}」を削除しました。"), full);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Fail(string.Format(Loc(language,
                "删除失败（文件可能被占用，请先关闭游戏）：{0}",
                "刪除失敗（檔案可能被佔用，請先關閉遊戲）：{0}",
                "Delete failed (the file may be in use; close the game first): {0}",
                "削除に失敗しました（ファイルが使用中の可能性があります。ゲームを終了してから再試行してください）：{0}"),
                error.Message), full);
        }
    }

    /// <summary>一次「全部启用 / 全部禁用」的结果。</summary>
    internal readonly record struct BatchResult(bool Ok, int Changed, int Failed, string Message);

    /// <summary>
    /// 把当前 mods 文件夹里所有可切换的 <c>.dll</c> / <c>.asi</c> 一次禁用（<paramref name="enable"/> = false）
    /// 或一次启用（true）；其他条目原样不动。
    /// 单个文件失败不中断整批，最后汇总「成功几个 / 失败几个」。
    /// </summary>
    internal static BatchResult SetAllEnabled(string modsRoot, bool enable, string language = "zh-CN",
        Func<string, string?>? runningProcessChecker = null)
    {
        if (string.IsNullOrWhiteSpace(modsRoot) || !Directory.Exists(modsRoot))
        {
            return new BatchResult(false, 0, 0, Loc(language,
                "mods 文件夹不存在，请刷新后重试。",
                "mods 資料夾不存在，請重新整理後重試。",
                "The mods folder does not exist; refresh and try again.",
                "mods フォルダーが存在しません。更新してから再試行してください。"));
        }

        string? running = RunningProcess(modsRoot, runningProcessChecker);
        if (!string.IsNullOrEmpty(running))
            return new BatchResult(false, 0, 0, FormatProcessLocked(language, running));

        string root = Path.GetFullPath(modsRoot);
        List<string> targets;
        try
        {
            targets = Directory.EnumerateFileSystemEntries(root)
                .Where(path => File.Exists(path) && CanToggle(path))
                .Where(path => IsDisabledName(Path.GetFileName(path)) == enable)
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new BatchResult(false, 0, 0, string.Format(Loc(language,
                "读取 mods 文件夹失败：{0}",
                "讀取 mods 資料夾失敗：{0}",
                "Failed to read the mods folder: {0}",
                "mods フォルダーの読み取りに失敗しました：{0}"), error.Message));
        }

        if (targets.Count == 0)
        {
            return new BatchResult(true, 0, 0, enable
                ? Loc(language, "没有需要启用的 .dll / .asi。", "沒有需要啟用的 .dll / .asi。",
                    "No .dll / .asi files need enabling.", "有効化が必要な .dll / .asi はありません。")
                : Loc(language, "没有需要禁用的 .dll / .asi。", "沒有需要停用的 .dll / .asi。",
                    "No .dll / .asi files need disabling.", "無効化が必要な .dll / .asi はありません。"));
        }

        int changed = 0;
        int failed = 0;
        string firstError = string.Empty;
        foreach (string path in targets)
        {
            if (LauncherPaths.HasReparsePoint(root, path))
            {
                failed++;
                continue;
            }

            string destination = enable ? path[..^DisabledSuffix.Length] : path + DisabledSuffix;
            if (File.Exists(destination) || Directory.Exists(destination))
            {
                failed++;
                if (firstError.Length == 0)
                    firstError = Path.GetFileName(destination);
                continue;
            }

            try
            {
                File.Move(path, destination);
                changed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failed++;
                if (firstError.Length == 0)
                    firstError = error.Message;
            }
        }

        LauncherLog.Write("workshop",
            $"Batch {(enable ? "enabled" : "disabled")} {changed} local mods in {root} ({failed} failed)");

        string summary = enable
            ? string.Format(Loc(language, "已启用 {0} 个 Mod。", "已啟用 {0} 個 Mod。", "Enabled {0} mod(s).",
                "{0} 個の Mod を有効化しました。"), changed)
            : string.Format(Loc(language, "已禁用 {0} 个 Mod。", "已停用 {0} 個 Mod。", "Disabled {0} mod(s).",
                "{0} 個の Mod を無効化しました。"), changed);
        if (failed > 0)
        {
            summary += string.Format(Loc(language,
                "（{0} 个失败：{1}）",
                "（{0} 個失敗：{1}）",
                " ({0} failed: {1})",
                "（{0} 件失敗：{1}）"), failed, firstError);
        }
        return new BatchResult(failed == 0, changed, failed, summary);
    }

    /// <summary>
    /// 把用户给的条目解析成绝对路径，并保证它就在 <paramref name="modsRoot"/> 里、不经过符号链接。
    /// 任何一条不满足都直接带上成品文案返回。
    /// </summary>
    private static bool TryResolveEntry(string modsRoot, string entryPath, string language, out string full,
        out Result failure)
    {
        full = string.Empty;
        failure = default;

        if (string.IsNullOrWhiteSpace(modsRoot) || !Directory.Exists(modsRoot))
        {
            failure = Fail(Loc(language,
                "mods 文件夹不存在，请刷新后重试。",
                "mods 資料夾不存在，請重新整理後重試。",
                "The mods folder does not exist; refresh and try again.",
                "mods フォルダーが存在しません。更新してから再試行してください。"), entryPath ?? string.Empty);
            return false;
        }

        if (string.IsNullOrWhiteSpace(entryPath) || (!File.Exists(entryPath) && !Directory.Exists(entryPath)))
        {
            failure = Fail(Loc(language,
                "目标已不存在，可能已被移动或删除。",
                "目標已不存在，可能已被移動或刪除。",
                "The target no longer exists; it may have been moved or deleted.",
                "対象は既に存在しません（移動または削除された可能性があります）。"), entryPath ?? string.Empty);
            return false;
        }

        string root = Path.GetFullPath(modsRoot);
        if (!LauncherPaths.TryResolveInside(root, entryPath, out full) || LauncherPaths.HasReparsePoint(root, full))
        {
            failure = Fail(Loc(language,
                "路径不在当前 mods 文件夹内（或经过符号链接），已取消操作。",
                "路徑不在目前 mods 資料夾內（或經過符號連結），已取消操作。",
                "The path is outside the current mods folder (or goes through a symlink). Nothing was changed.",
                "パスが現在の mods フォルダー外（またはシンボリックリンク経由）のため中止しました。"), entryPath);
            return false;
        }

        if (IsRadioFile(full))
        {
            failure = Fail(RadioNotice(language), full);
            return false;
        }
        return true;
    }

    /// <summary>mods 目录里有没有正在运行的游戏把它锁住；有就返回进程名。</summary>
    private static string? RunningProcess(string modsRoot, Func<string, string?>? runningProcessChecker) =>
        runningProcessChecker?.Invoke(modsRoot) ?? LauncherWorkshopStore.FindRunningProcessLockingRepo(modsRoot);

    private static Result Fail(string message, string path) => new(false, message, path);

    private static string FormatProcessLocked(string language, string processName) => Loc(language,
        $"检测到 {processName} 正在运行，请先关闭游戏再操作 Mod。",
        $"偵測到 {processName} 正在執行，請先關閉遊戲再操作 Mod。",
        $"{processName} is running. Close the game before modifying mods.",
        $"{processName} が実行中です。Mod を変更する前にゲームを終了してください。");

    private static string Loc(string language, string zhCn, string zhTw, string en, string ja) =>
        language.ToLowerInvariant() switch
        {
            "zh-hant" or "zh-tw" => zhTw,
            "en" => en,
            "ja" => ja,
            _ => zhCn,
        };
}
