using System.IO;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>
/// Nerr 7.x owns Hustler preparation. Its desktop entry accepts one switch and reads
/// absolute directories from runtime/*.txt. Neither legacy LARP CLI options nor a
/// generated runtime/bin/larp.exe should be used as an alternative entry point.
/// </summary>
internal static class LauncherNerrNative
{
    internal static readonly string[] Dependencies =
    [
        "runtime/bin/hustler.exe", "runtime/bin/hustler_game.dll", "runtime/bin/D3D12/D3D12Core.dll",
        "runtime/bin/dxc.exe", "runtime/bin/dxcompiler.dll", "runtime/bin/dxil.dll", "runtime/bin/SDL3.dll",
        "lib/av_libglesv2.dll", "lib/libHarfBuzzSharp.dll", "lib/libSkiaSharp.dll",
    ];

    internal static LaunchPlan? Launch(RepositoryVersion version, VersionContractContext context,
        bool applySidecars, out string error)
    {
        var plan = LauncherVersionContract.BuildLaunchPlan(version, context, out error);
        if (plan is null || !Bind(context, version, plan.Exe, plan.Workdir, plan.Args, "--play",
                applySidecars, out error))
            return null;
        // The generic *_DATA_DIR fallback appends a second "data". Save sync must target
        // the same 7952987A directory that Nerr reads through runtime/data-dir.txt.
        plan.Env["NERR_DATA_DIR"] = context.DataDir;
        plan.Notes.Add("Nerr Native 由 Nerr.exe 准备运行时并启动，画面和输入选项由 Nerr 管理。");
        return plan;
    }

    internal static bool IsGameImage(string root, string? image, bool ownedChild) =>
        ownedChild && image is not null
        && LauncherPaths.TryResolveFileInside(root, "runtime/bin/larp.exe", out var expected)
        && SamePath(expected, image);

    internal static bool IsPreparation(PrecompilePlan? plan) =>
        plan?.Args is ["--prepare"] && Path.GetFileName(plan.Exe).Equals("Nerr.exe", StringComparison.OrdinalIgnoreCase);

    internal static PrecompilePlan? Precompile(RepositoryVersion version, VersionContractContext context, out string error)
    {
        var plan = LauncherVersionContract.BuildPrecompilePlan(version, context, out error, applyPresets: false);
        return plan is not null && Bind(context, version, plan.Exe, plan.Workdir, plan.Args, "--prepare",
            applySidecars: true, out error) ? plan : null;
    }

    private static bool Bind(VersionContractContext context, RepositoryVersion version, string exe, string workdir,
        IReadOnlyList<string> args, string command, bool applySidecars, out string error)
    {
        error = string.Empty;
        var words = context.Text;
        try
        {
            string root = FullDirectory(context.InstallDir, words);
            if (!string.Equals(version.Executable?.EntryPoint, "Nerr.exe", StringComparison.OrdinalIgnoreCase)
                || !SamePath(root, workdir) || !SamePath(Path.Combine(root, "Nerr.exe"), exe)
                || args.Count != 1 || args[0] != command)
                throw new IOException(words.MissingContract + $" (Nerr.exe {command})");

            foreach (string file in Dependencies.Prepend("Nerr.exe"))
            {
                if (!LauncherPaths.TryResolveFileInside(root, file, out var path) || new FileInfo(path).Length == 0)
                    throw new IOException(words.MissingFile("Nerr Native", file));
            }

            string game = FullDirectory(context.GameDir, words);
            string data = FullDirectory(context.DataDir, words);
            string cache = FullDirectory(Path.Combine(FullDirectory(context.CacheDir, words), "nerr-native"), words);
            if (!File.Exists(Path.Combine(game, "game_scarlett_master.exe")))
                throw new IOException(words.MissingGame);
            if (!SamePath(cache, LauncherVersionContract.Expand(version.ShaderCache.DefaultPath, context)))
                throw new IOException(words.Pick("Nerr Native 缓存目录不匹配，请刷新仓库目录。",
                    "Nerr Native 快取目錄不符，請重新整理儲存庫目錄。",
                    "The Nerr Native cache folder does not match. Refresh the repository catalog.",
                    "Nerr Native のキャッシュフォルダーが一致しません。リポジトリ一覧を更新してください。"));
            // Launcher VI's data root can also contain ports and caches. Only the title folder
            // is shared with Nerr. Never place game files or caches inside the save tree.
            string title = FullDirectory(Path.Combine(data, "7952987A"), words);
            if (Overlap(game, cache) || Overlap(title, cache) || Overlap(title, game)
                || Overlap(root, title) || Overlap(root, cache) || Overlap(root, game))
                throw new IOException(words.Pick("Nerr Native 的游戏、存档、缓存与程序目录必须分开。",
                    "Nerr Native 的遊戲、存檔、快取與程式目錄必須分開。",
                    "Choose separate folders for Nerr Native, the game, saves and cache.",
                    "Nerr Native、ゲーム、セーブデータ、キャッシュには別々のフォルダーを指定してください。"));

            var missing = new List<(string File, string Value)>();
            foreach (var (file, value) in new[] { ("game-dir.txt", game), ("data-dir.txt", data), ("cache-dir.txt", cache) })
            {
                string path = Path.Combine(root, "runtime", file);
                var pointer = new FileInfo(path);
                if (pointer.LinkTarget is not null || Directory.Exists(path))
                    throw new IOException($"Nerr runtime/{file} · " + words.Pick("不能是链接或目录。", "不能是連結或目錄。",
                        "A regular file is required.", "リンクやフォルダーではなく通常のファイルを指定してください。"));
                if (!pointer.Exists)
                    missing.Add((path, value));
                else if (!LauncherPaths.TryResolveFileInside(root, path, out _) || pointer.Length > 32 * 1024
                    || !SamePath(value, File.ReadAllText(path, Encoding.UTF8).Trim()))
                    throw new IOException($"Nerr runtime/{file} · " + words.Pick(
                        "与当前目录不一致，已保留原文件。请核对两边的目录设置。", "與目前目錄不符，已保留原檔案。請核對兩邊的目錄設定。",
                        "The folder differs from your settings. The original file was kept. Check both paths.",
                        "現在の設定とフォルダーが一致しないため、元のファイルを保持しました。両方のパスを確認してください。"));
            }

            if (applySidecars)
            {
                // Validate every existing pointer before creating any. Never replace a player's
                // choice, even if another process creates a file after the checks above.
                Directory.CreateDirectory(cache);
                foreach (var (file, value) in missing)
                {
                    string temp = $"{file}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.WriteAllText(temp, value + Environment.NewLine, new UTF8Encoding(false));
                        File.Move(temp, file, overwrite: false);
                    }
                    finally { File.Delete(temp); }
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = words.Pick("Nerr Native 目录准备失败", "Nerr Native 目錄準備失敗",
                "Nerr Native folder setup failed", "Nerr Native のフォルダーの準備に失敗しました") + " · " + ex.Message;
            return false;
        }
    }

    private static string FullDirectory(string value, PrecompileText words)
    {
        if (!Path.IsPathFullyQualified(value) || value.Contains('\r') || value.Contains('\n'))
            throw new IOException(words.AbsoluteDirectory);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (LauncherPaths.HasReparsePoint(Path.GetPathRoot(full)!, full))
            throw new IOException(words.LinkedDirectory);
        return full;
    }

    private static bool SamePath(string expected, string value) =>
        Path.IsPathFullyQualified(value) && string.Equals(expected,
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)), StringComparison.OrdinalIgnoreCase);

    private static bool Overlap(string first, string second) =>
        LauncherPaths.IsInside(first, second) || LauncherPaths.IsInside(second, first);
}
