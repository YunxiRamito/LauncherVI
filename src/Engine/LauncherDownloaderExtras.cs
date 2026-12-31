using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>一次可选组件（extras）安装的结果。失败带一句能直接写进日志的原因。</summary>
// NeedsProxy：失败原因是「没配代理 + 直连不上」。调用方据此提示去「连接」配代理，
// 也用来决定还要不要拿端口自己的命令重试（那条同样直连，只会白等）。
internal readonly record struct RepositoryExtraInstallOutcome(bool Ok, string Message, bool NeedsProxy = false)
{
    internal bool IntegrityFailure { get; init; }
    internal bool MirrorQuota { get; init; }
}

/// <summary>安装器的日志出口：一行文字 + 级别（"info" / "warn" / "error"），与作业日志同一套级别名。</summary>
internal delegate void ExtraLog(string line, string level);

/// <summary>
/// 端口的可选组件（DLSS / FidelityFX 这类厂商文件）的安装器。
/// <para>
/// 这一层只认 <c>version.json</c> 的 <c>extras[]</c> 契约，代码里没有任何"哪个仓库要装什么"的知识：
/// <list type="bullet">
/// <item><c>extras[].source</c> —— 启动器自己下载（走「连接」页的代理 / 镜像 / 续传），按 <c>target</c> 落盘；
/// 归档以 <c>source.sha256</c> 为键保留在统一下载缓存中；</item>
/// <item><c>extras[].command</c> —— 端口自己的下载子命令，只当 source 没写或没成时兜底；</item>
/// <item><c>extras[].marker</c> —— 就绪判据（相对 target，整棵子树里找，支持通配）；</item>
/// <item>设置里 <c>extra.&lt;id&gt;</c> —— 已结算记录：<c>skip</c> / <c>done</c> / <c>failed@&lt;秒&gt;</c>，
/// 全部按 id 走，不认识任何具体 id。</item>
/// </list>
/// </para>
/// <para>
/// 为什么要有这一层：端口的下载子命令自己联网，不认启动器的代理 / 镜像设置，网络差的机器上要么下不完、
/// 要么直接失败 —— 于是"缺文件"这个状态一直成立，每次启动又问一遍。把下载收回到启动器里，
/// 并且把结果记成"已结算"，问题才不会复发。
/// </para>
/// </summary>
internal static class RepositoryExtras
{
    /// <summary>设置里每条 extras 的结算状态键前缀；后面直接接契约里的 id。</summary>
    internal const string StateKeyPrefix = "extra.";

    /// <summary>「记住我的选择」标记：值为 <c>1</c> 时下次启动不再弹清单，直接按上次的勾选处理。</summary>
    internal const string RememberKey = StateKeyPrefix + "remember";

    /// <summary>上次勾选的 extras id（逗号分隔），与 <see cref="RememberKey"/> 配套。</summary>
    internal const string ChosenKey = StateKeyPrefix + "chosen";

    /// <summary>上次明确取消勾选的 extras id（逗号分隔）；新出现的条目则按类别默认处理。</summary>
    internal const string UnchosenKey = StateKeyPrefix + "unchosen";

    /// <summary>把逗号分隔的 id 串解析成集合（空串得到空集合）。</summary>
    internal static HashSet<string> ParseIdList(string? value) =>
        new((value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

    internal const string ModsKey = "rememberMods";
    internal const string RemoveOldKey = StateKeyPrefix + "removeOldAfterUpdate";
    internal const string PreviousBuildKey = StateKeyPrefix + "previousBuild";
    internal static bool RemoveOldEnabled(IReadOnlyDictionary<string, string> profile) =>
        profile.GetValueOrDefault(RemoveOldKey) == "1";

    private const string ChoicePrefix = StateKeyPrefix + "selection.";
    internal static string ChoiceScope(string version, string buildId) => ChoicePrefix +
        Convert.ToHexString(JsonSerializer.SerializeToUtf8Bytes(new[] { version.ToUpperInvariant(), buildId.ToUpperInvariant() })) + ".";

    internal static Dictionary<string, string> ChoicesFor(IReadOnlyDictionary<string, string> profile,
        string scope, bool allowLegacy = false)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in profile)
            if (key.StartsWith(scope, StringComparison.OrdinalIgnoreCase)) result[key[scope.Length..]] = value;
        // 老配置没有构建号，只在原有活动版本首次读取时沿用，不能给新部署的版本套用。
        if (allowLegacy && !profile.Keys.Any(k => k.StartsWith(ChoicePrefix, StringComparison.OrdinalIgnoreCase)))
            foreach (string key in new[] { RememberKey, ChosenKey, UnchosenKey })
                if (profile.TryGetValue(key, out var value)) result[key] = value;
        return result;
    }

    internal static void SaveChoices(Dictionary<string, string> profile, string scope,
        IReadOnlyDictionary<string, string> choices)
    {
        foreach (var key in profile.Keys.Where(k => k.StartsWith(scope, StringComparison.OrdinalIgnoreCase)).ToArray())
            profile.Remove(key);
        foreach (var (key, value) in choices) profile[scope + key] = value;
    }

    internal static bool HasChoices(IReadOnlyDictionary<string, string> profile) => profile.Any(pair =>
        pair.Value == "1" && (pair.Key.Equals(RememberKey, StringComparison.OrdinalIgnoreCase) ||
        pair.Key.StartsWith(ChoicePrefix, StringComparison.OrdinalIgnoreCase) &&
        pair.Key.EndsWith("." + RememberKey, StringComparison.OrdinalIgnoreCase)));

    internal static HashSet<string>? MigrationExclusions(IReadOnlyDictionary<string, string> profile)
    {
        if (profile.GetValueOrDefault(RememberKey) != "1") return null;
        return ParseIdList(profile.GetValueOrDefault(UnchosenKey))
            .Where(id => id.StartsWith("mod:", StringComparison.OrdinalIgnoreCase))
            .Select(id => id[4..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>remember / chosen / unchosen are user preferences, not per-component install state.</summary>
    internal static bool IsExtraPreferenceKey(string key) =>
        key.StartsWith(ChoicePrefix, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, RememberKey, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, ChosenKey, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, UnchosenKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Removes component settlement states from a launch profile while keeping the persisted
    /// remember/chosen/unchosen preferences. When <paramref name="onlyIds"/> is given, only
    /// those component states are removed.
    /// </summary>
    internal static bool RemoveExtraStates(Dictionary<string, string> profile, IEnumerable<string>? onlyIds = null)
    {
        HashSet<string>? targetKeys = onlyIds is null
            ? null
            : new HashSet<string>(onlyIds.Select(StateKey), StringComparer.OrdinalIgnoreCase);
        bool removed = false;
        foreach (string key in profile.Keys.ToList())
        {
            bool isState = key.StartsWith(StateKeyPrefix, StringComparison.OrdinalIgnoreCase)
                && !key.Equals(RemoveOldKey, StringComparison.OrdinalIgnoreCase)
                && !key.Equals(PreviousBuildKey, StringComparison.OrdinalIgnoreCase)
                && (targetKeys is not null || !IsExtraPreferenceKey(key));
            if (isState && (targetKeys is null || targetKeys.Contains(key)))
            {
                profile.Remove(key);
                removed = true;
            }
        }
        return removed;
    }

    /// <summary>结算状态：用户跳过，永不再自动装。</summary>
    internal const string SkipState = "skip";

    /// <summary>结算状态：已装好。</summary>
    internal const string DoneState = "done";

    /// <summary>
    /// 失败后多久内不再重试。为什么要退避：部署阶段刚失败过，紧接着的启动链路会再走一遍同一个安装，
    /// 不给退避就等于让用户在一次点击里白等两遍（端口的下载子命令最坏能拖满 20 分钟）。
    /// </summary>
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(30);

    /// <summary>单个下载的硬上限：只用来挡住契约里写错的地址，正常归档远小于它。</summary>
    private const long MaxDownloadBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>本地调试放行"没有 sha256 的可选文件"；默认拒绝。</summary>
    private static bool AllowUnverifiedExtras =>
        Environment.GetEnvironmentVariable("LAUNCHER_ALLOW_UNVERIFIED_EXTRAS") == "1";

    /// <summary>端口自己的下载子命令最长跑多久（老契约里它可能要下几百 MB）。</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(20);

    internal static string StateKey(string id) => StateKeyPrefix + id;

    /// <summary>用户点过"跳过"。</summary>
    internal static bool IsSkipState(string? state) =>
        string.Equals(state, SkipState, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 记成"已装好"且目标目录里确实存在契约声明的标记才算结算过。
    /// 为什么要按 <paramref name="marker"/> 判而不是按"目录非空"判：
    /// <c>state</c> 是按仓库记的（<c>extra.&lt;id&gt;</c>），但 <c>target</c> 是版本目录；
    /// 装完旧版本后 state = done，换到新版本时目录里已有端口 exe，
    /// 若只判"目录里有文件"会把新版本的整套 extras 当成已就绪直接跳过。
    /// </summary>
    internal static bool IsSettledState(string? state, string target, string marker)
    {
        if (string.IsNullOrWhiteSpace(state) || target.Length == 0)
            return false;
        bool isDone = string.Equals(state, DoneState, StringComparison.OrdinalIgnoreCase)
            || state.StartsWith(DoneState + ":", StringComparison.OrdinalIgnoreCase);
        if (!isDone)
            return false;
        return MarkerPresent(target, marker);
    }

    /// <summary>是否为可按行去重合并的管线种子清单文件。</summary>
    internal static bool IsPipelineSeedFile(string fileName) =>
        string.Equals(fileName, LauncherPipelineWarmup.LarpDrawnPipelinesFile, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, "quad-pipelines.txt", StringComparison.OrdinalIgnoreCase);

    /// <summary>这条 extras 是社区预置管线种子吗（落盘时需要按行合并，不能覆盖玩家已有记录）。</summary>
    internal static bool IsPipelineSeedExtra(RepositoryExtra extra)
    {
        if (IsPipelineSeedFile(Path.GetFileName(extra.Marker)))
            return true;
        return extra.Source?.Files.Any(file => IsPipelineSeedFile(file.FileName)) == true;
    }

    private static bool AcceptFileHash(RepositoryExtraFile file) =>
        CacheKeyOf(file.Sha256).Length > 0 || (AllowUnverifiedExtras && string.IsNullOrWhiteSpace(file.Sha256));

    internal enum RequiredTargetFailure
    {
        None,
        Manifest,
        Link,
        TypeConflict,
        Access,
        Io,
    }

    internal readonly record struct RequiredTargetValidation(
        bool Valid,
        string ExtraId = "",
        string RelativePath = "",
        RequiredTargetFailure Failure = RequiredTargetFailure.None);

    private static InvalidDataException RequiredError(RequiredTargetFailure failure, string path, string message)
    {
        var error = new InvalidDataException(message);
        error.Data["requiredFailure"] = failure;
        error.Data["requiredPath"] = path;
        return error;
    }

    internal readonly record struct RequiredFile(RepositoryExtraFile File, string Path, string Hash);

    private static bool ValidDirectory(string dir) =>
        dir.Length == 0 || dir.Split('/', '\\').All(ValidSegment);

    // GetAttributes 区分「缺文件」与「无权读取」，不把后者误当成允许离线继续的普通缺失。
    internal static bool RequiredPathExists(string path, bool directory)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw RequiredError(RequiredTargetFailure.Link, path, "必需组件路径包含链接");
        if (((attributes & FileAttributes.Directory) != 0) != directory)
            throw RequiredError(RequiredTargetFailure.TypeConflict, path, "必需组件路径的文件与目录类型不符");
        return true;
    }

    private static bool ValidSegment(string segment) =>
        segment.Length is > 0 and <= 255 && !segment.EndsWith(' ') && !segment.EndsWith('.')
        && segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !Regex.IsMatch(segment, @"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void CheckDirectories(string root, string directory)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(directory)
            || !LauncherPaths.IsInside(root, directory))
            throw RequiredError(RequiredTargetFailure.Manifest, directory, "必需组件目标不在端口目录内");
        RequiredPathExists(root, directory: true);
        string relative = Path.GetRelativePath(root, directory);
        if (relative == ".")
            return;
        foreach (string segment in relative.Split(Path.DirectorySeparatorChar))
        {
            if (!ValidSegment(segment))
                throw RequiredError(RequiredTargetFailure.Manifest, directory, "必需组件目录名无效");
            root = Path.Combine(root, segment);
            RequiredPathExists(root, directory: true);
        }
    }

    internal static List<RequiredFile> RequiredManifest(RepositoryExtra extra, string target, string? portDir,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (extra.IsMod || extra.Source is not { Files.Count: > 0 } source
            || !source.Kind.Equals("files", StringComparison.OrdinalIgnoreCase))
            throw RequiredError(RequiredTargetFailure.Manifest, target, "必需组件缺少有效的逐文件下载清单");
        CheckDirectories(portDir ?? target, target);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manifest = new List<RequiredFile>();
        foreach (var file in source.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!RepositoryCatalog.IsAllowedExtraFileUrl(file.Url))
                throw RequiredError(RequiredTargetFailure.Manifest, file.FileName, "必需组件下载地址无效");
            string hash = CacheKeyOf(file.Sha256);
            if (hash.Length == 0)
                throw RequiredError(RequiredTargetFailure.Manifest, file.FileName, "必需组件缺少有效的 SHA-256");
            if (!ValidSegment(file.FileName) || !ValidDirectory(source.Dir) || !ValidDirectory(file.Dir))
                throw RequiredError(RequiredTargetFailure.Manifest, file.FileName, "必需组件相对路径无效");
            string path = FileDestination(target, source, file, static (_, _) => { });
            if (path.Length == 0 || !paths.Add(path))
                throw RequiredError(RequiredTargetFailure.Manifest, path.Length > 0 ? path : file.FileName, "必需组件目标路径无效或重复");
            CheckDirectories(target, Path.GetDirectoryName(path)!);
            RequiredPathExists(path, directory: false);
            manifest.Add(new(file, path, hash));
        }
        if (HasDirectoryConflict(paths))
            throw RequiredError(RequiredTargetFailure.Manifest, target, "必需组件清单中的文件与目录冲突");
        return manifest;
    }

    // 文件尚未落盘时，目录属性检查无法发现清单把同一路径同时当成文件和另一个文件的父目录。
    private static bool HasDirectoryConflict(HashSet<string> paths)
    {
        foreach (string path in paths)
            for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                if (paths.Contains(parent)) return true;
        return false;
    }

    private static string SafeRelativePath(string portDir, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return ".";
        try
        {
            if (Path.IsPathFullyQualified(portDir) && Path.IsPathFullyQualified(candidate)
                && LauncherPaths.IsInside(portDir, candidate))
                return Path.GetRelativePath(portDir, candidate).Replace('\\', '/');

            // An invalid or out-of-tree target must not disclose the user's absolute path.
            string name = Path.GetFileName(candidate);
            return ValidSegment(name) ? name : ".";
        }
        catch (Exception error) when (IsFileCheckError(error))
        {
            return ".";
        }
    }

    internal static Task<RequiredTargetValidation> ValidateRequiredTargetsAsync(
        IReadOnlyList<(RepositoryExtra Extra, string Target)> items,
        string portDir, CancellationToken token) =>
        ValidateFileTargetsAsync(items, [], portDir, token);

    internal static async Task<bool> FileTargetsValidAsync(
        IReadOnlyList<(RepositoryExtra Extra, string Target)> required,
        IReadOnlyList<(RepositoryExtra Extra, string Target)> optional,
        string portDir, CancellationToken token) =>
        (await ValidateFileTargetsAsync(required, optional, portDir, token).ConfigureAwait(false)).Valid;

    // Check required and selected optional files together before any writes. Archive entries
    // are unknown until extraction and are handled separately.
    internal static Task<RequiredTargetValidation> ValidateFileTargetsAsync(
        IReadOnlyList<(RepositoryExtra Extra, string Target)> required,
        IReadOnlyList<(RepositoryExtra Extra, string Target)> optional,
        string portDir, CancellationToken token) => Task.Run(() =>
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string currentId = "";
        string currentPath = "";
        try
        {
            foreach (var item in required)
            {
                currentId = item.Extra.Id;
                currentPath = item.Target;
                foreach (var entry in RequiredManifest(item.Extra, item.Target, portDir, token))
                {
                    currentPath = entry.Path;
                    if (!paths.Add(entry.Path))
                        return new RequiredTargetValidation(false, currentId,
                            SafeRelativePath(portDir, entry.Path), RequiredTargetFailure.Manifest);
                }
            }
            foreach (var item in optional)
            {
                token.ThrowIfCancellationRequested();
                if (item.Extra.Source is not { Files.Count: > 0 } source)
                    continue;
                currentId = item.Extra.Id;
                currentPath = item.Target;
                foreach (var file in source.Files)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ValidSegment(file.FileName) || !ValidDirectory(source.Dir) || !ValidDirectory(file.Dir))
                        return new RequiredTargetValidation(false, currentId,
                            SafeRelativePath(portDir, file.FileName), RequiredTargetFailure.Manifest);
                    currentPath = FileDestination(item.Target, source, file, static (_, _) => { });
                    if (currentPath.Length == 0 || !paths.Add(currentPath))
                        return new RequiredTargetValidation(false, currentId,
                            SafeRelativePath(portDir, currentPath), RequiredTargetFailure.Manifest);
                }
            }
            if (HasDirectoryConflict(paths))
                return new RequiredTargetValidation(false, currentId, ".", RequiredTargetFailure.Manifest);
            return new RequiredTargetValidation(true);
        }
        catch (InvalidDataException error) when (error.Data["requiredFailure"] is RequiredTargetFailure failure)
        {
            string badPath = error.Data["requiredPath"] as string ?? currentPath;
            return new RequiredTargetValidation(false, currentId,
                SafeRelativePath(portDir, badPath), failure);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
        {
            token.ThrowIfCancellationRequested();
            return new RequiredTargetValidation(false, currentId,
                SafeRelativePath(portDir, currentPath), RequiredTargetFailure.Access);
        }
        catch (IOException)
        {
            token.ThrowIfCancellationRequested();
            return new RequiredTargetValidation(false, currentId,
                SafeRelativePath(portDir, currentPath), RequiredTargetFailure.Io);
        }
        catch (Exception error) when (IsFileCheckError(error))
        {
            token.ThrowIfCancellationRequested();
            return new RequiredTargetValidation(false, currentId,
                SafeRelativePath(portDir, currentPath), RequiredTargetFailure.Manifest);
        }
    }, token);

    internal static async Task<bool> RequiredTargetsValidAsync(IReadOnlyList<(RepositoryExtra Extra, string Target)> items,
        string portDir, CancellationToken token) =>
        (await ValidateRequiredTargetsAsync(items, portDir, token).ConfigureAwait(false)).Valid;

    internal static bool IsFileCheckError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException or CryptographicException;

    // 路径检查、打开句柄和计算摘要都在后台执行。前面缺件仍要继续检查后面的已装文件。
    internal static Task<(bool Installed, bool IntegrityFailure)> CheckRequiredFilesAsync(RepositoryExtra extra,
        string target, CancellationToken token, string? portDir = null) => Task.Run(async () =>
    {
        try
        {
            bool complete = true;
            foreach (var entry in RequiredManifest(extra, target, portDir, token))
            {
                token.ThrowIfCancellationRequested();
                if (!RequiredPathExists(entry.Path, directory: false))
                    complete = false;
                else if (entry.Hash != await LauncherNet.Sha256Async(entry.Path, token).ConfigureAwait(false))
                    return (false, true);
            }
            return (complete, false);
        }
        catch (Exception error) when (IsFileCheckError(error))
        {
            token.ThrowIfCancellationRequested();
            return (false, true);
        }
    }, token);

    private static Task<bool> CheckDeclaredFilesAsync(RepositoryExtra extra, string target, CancellationToken token) =>
        Task.Run(async () =>
        {
            try
            {
                if (extra.Source is not { Files.Count: > 0 } source
                    || !string.Equals(source.Kind, "files", StringComparison.OrdinalIgnoreCase))
                    return false;

                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (RepositoryExtraFile file in source.Files)
                {
                    token.ThrowIfCancellationRequested();
                    string hash = CacheKeyOf(file.Sha256);
                    string path = FileDestination(target, source, file, static (_, _) => { });
                    if (!AcceptFileHash(file) || path.Length == 0 || !paths.Add(path)
                        || !RequiredPathExists(path, directory: false))
                        return false;
                    // Pipeline seed files are merged with user generated entries, so
                    // their final bytes intentionally differ from the catalog digest.
                    if (hash.Length > 0 && !IsPipelineSeedFile(file.FileName)
                        && !string.Equals(hash, await LauncherNet.Sha256Async(path, token).ConfigureAwait(false),
                            StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return !HasDirectoryConflict(paths);
            }
            catch (Exception error) when (IsFileCheckError(error))
            {
                token.ThrowIfCancellationRequested();
                return false;
            }
        }, token);

    /// <summary>按仓库保存的成功记录需要区分目标版本、文件清单和种子更新。</summary>
    internal static string InstalledState(RepositoryExtra extra, string target)
    {
        if (extra.Source is { Files.Count: > 0 } source)
        {
            var identity = new
            {
                target, source.Dir,
                files = source.Files.Select(file => new { file.Dir, file.FileName, sha = CacheKeyOf(file.Sha256) }),
            };
            return DoneState + ":" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));
        }
        string key = IsPipelineSeedExtra(extra) ? CacheKeyOf(extra.Source?.Sha256 ?? "") : "";
        return key.Length > 0 ? $"{DoneState}:{key}" : DoneState;
    }

    // Older catalogs ship MinGW as optional. Keep the user's choice, but a saved
    // installation fingerprint cannot attest to the DLLs currently on disk.
    private static bool IsMinGwFiles(RepositoryExtra extra) =>
        !extra.IsMod && extra.Id.Equals("mingw-runtime", StringComparison.OrdinalIgnoreCase)
        && extra.Source is { Kind: "files", Files.Count: > 0 };

    internal static async Task<bool> IsOptionalInstalledForLaunchAsync(string? state, string target,
        RepositoryExtra extra, string portDir, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (extra.Source is { Files.Count: > 0 } source
            && string.Equals(source.Kind, "files", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(state, InstalledState(extra, target), StringComparison.OrdinalIgnoreCase))
                return false;
            return await CheckDeclaredFilesAsync(extra, target, token).ConfigureAwait(false);
        }
        if (!IsMinGwFiles(extra)) return IsInstalled(state, target, extra);
        if (!string.Equals(state, InstalledState(extra, target), StringComparison.OrdinalIgnoreCase))
            return false;
        return (await CheckRequiredFilesAsync(extra, target, token, portDir).ConfigureAwait(false)).Installed;
    }

    /// <summary>启动流程与设置页共用。旧版可能在拒绝无哈希文件前就留下了 marker 和普通 done。</summary>
    internal static bool IsInstalled(string? state, string target, RepositoryExtra extra)
    {
        if (extra.Source is { Files.Count: > 0 } source)
        {
            if (!string.Equals(state, InstalledState(extra, target), StringComparison.OrdinalIgnoreCase))
                return false;
            try
            {
                return source.Files.All(file => AcceptFileHash(file)
                    && File.Exists(FileDestination(target, source, file, static (_, _) => { })));
            }
            catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
        return (!IsPipelineSeedExtra(extra)
                || string.Equals(state, InstalledState(extra, target), StringComparison.OrdinalIgnoreCase))
            && MarkerPresent(target, extra.Marker);
    }

    /// <summary>失败状态的写法：<c>failed@&lt;unix 秒&gt;</c>，退避判断只靠它，不写进别的字段。</summary>
    internal static string FailureState() =>
        "failed@" + DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>最近一次失败还在退避窗口里。</summary>
    internal static bool InFailureBackoff(string? state)
    {
        if (state is null || !state.StartsWith("failed@", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!long.TryParse(state[7..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds))
            return false;
        TimeSpan age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(seconds);
        return age >= TimeSpan.Zero && age < FailureBackoff;
    }

    /// <summary>
    /// 契约声明的标记文件是否已经在 <paramref name="target"/> 里（含子目录）。
    /// 端口常把归档解成自己的层级（<c>…/Streamline/bin/x64/sl.interposer.dll</c>），所以必须递归找；
    /// marker 里可以写通配，让契约用一条模式覆盖端口换文件名的情况。
    /// </summary>
    internal static bool MarkerPresent(string target, string marker)
    {
        if (marker.Length == 0 || target.Length == 0)
            return false;
        try
        {
            // marker 可以是**目录**（larp 的 shader-replace/ 与 D3D12/ 就是目录）。
            // 以前只认文件，于是这两个 extras 每次启动都判「未就绪」→ 每次重下 11+4.5 MB，
            // 网络一抖就变成「装不上」，端口随后报 no replacement shaders 退出。
            string direct = Path.Combine(target, marker);
            if (File.Exists(direct) || Directory.Exists(direct))
                return true;
            if (!Directory.Exists(target))
                return false;

            string pattern = marker.Replace('\\', '/');
            int slash = pattern.LastIndexOf('/');
            string name = slash >= 0 ? pattern[(slash + 1)..] : pattern;
            if (name.Length == 0)
                return false;
            // 递归找时目录也要算：归档里目录本身可能就是 marker。
            if (Directory.EnumerateDirectories(target, name, SearchOption.AllDirectories).Any())
                return true;
            return Directory.EnumerateFiles(target, name, SearchOption.AllDirectories).Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// 把「连接」页当前生效的代理翻成 curl / Invoke-WebRequest 认的环境变量。
    /// <para>
    /// 为什么：<c>extras[].command</c> 是端口自己的下载器（Darner 那种是内嵌 PowerShell 脚本 + curl.exe），
    /// 它只认系统代理和环境变量，完全不看启动器的设置。不把代理交给它，用户配了代理也白配，
    /// 于是下载永远失败、每次启动都重问。socks5 统一写成 socks5h：让代理解 DNS，别在本地被污染。
    /// </para>
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ProxyEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var (mode, address) = LauncherConnectionRuntime.Settings.ProxyFor(LauncherNetworkScope.Download);
        if (mode == LauncherProxyMode.Disabled)
            return env;

        string proxy = mode == LauncherProxyMode.System ? SystemProxyAddress() : DescribeProxy(address);
        if (proxy.Length == 0)
            return env;

        // curl 认 ALL_PROXY / HTTPS_PROXY / HTTP_PROXY（大小写两种都试），一起给最省事。
        env["ALL_PROXY"] = proxy;
        env["HTTPS_PROXY"] = proxy;
        env["HTTP_PROXY"] = proxy;
        return env;
    }

    private static string DescribeProxy(Uri? address) => address is null
        ? string.Empty
        : address.Scheme.Equals("socks5", StringComparison.OrdinalIgnoreCase)
            ? $"socks5h://{address.Authority}"
            : address.GetLeftPart(UriPartial.Authority);

    private static string SystemProxyAddress()
    {
        try
        {
            var probe = new Uri("https://github.com/");
            Uri? resolved = WebRequest.GetSystemWebProxy()?.GetProxy(probe);
            return resolved is null || resolved == probe ? string.Empty : resolved.GetLeftPart(UriPartial.Authority);
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 装一条 extras。<c>source</c> 优先（启动器下载），没写或没成才跑端口的 <c>command</c>。
    /// 调用方负责判断"已就绪 / 已跳过 / 在退避"，这里只管装。
    /// </summary>
    internal static async Task<RepositoryExtraInstallOutcome> EnsureAsync(RepositoryExtra extra, string target,
        string portExe, string portDir, IReadOnlyDictionary<string, string> contractEnvironment,
        ExtraLog log, Action<string, double?> report, CancellationToken token,
        string repo = "", string version = "", bool logMode = true)
    {
        token.ThrowIfCancellationRequested();
        if (extra.Required || IsMinGwFiles(extra))
            return await Task.Run(() => InstallVerifiedFilesAsync(extra, target, portDir, log, report, token), token)
                .ConfigureAwait(false);
        if (extra.Id.Length == 0)
            return new(false, "契约里这条 extras 没有 id");
        if (target.Length == 0)
            return new(false, $"契约里的 target 展开为空，不知道装到哪（{extra.Target}）");

        // 整批预检，避免先发布前面的文件或合并种子，后发现缺少哈希。命令兜底也不能绕过此检查。
        if (extra.Source is { Files.Count: > 0 } declared)
        {
            foreach (var file in declared.Files)
            {
                token.ThrowIfCancellationRequested();
                if (!AcceptFileHash(file))
                    return new(false, $"契约里 {file.FileName} 缺少有效的 sha256，拒绝安装未校验的文件")
                        { IntegrityFailure = true };
            }
        }

        bool integrityFailure = false;
        if (extra.Source is { IsUsable: true } source)
        {
            var outcome = await InstallFromSourceAsync(extra, source, target, log, report, token, repo, version)
                .ConfigureAwait(false);
            if (outcome.Ok || outcome.MirrorQuota)
                return outcome;
            integrityFailure = outcome.IntegrityFailure;
            log($"可选文件 {extra.Id}：启动器下载没成功（{outcome.Message}）", "warn");
            if (extra.Command.Count == 0)
                return outcome;
            // 没配代理时端口自己的命令同样是直连（它只读系统代理/环境变量，看不到启动器的设置），
            // 再跑一遍只会白等几分钟，所以直接放弃，把「去配代理」交给界面提示。
            if (outcome.NeedsProxy)
            {
                log($"可选文件 {extra.Id}：没配代理，端口自己的命令同样直连，跳过重试（到「设置 → 连接」配好代理后会再试）", "warn");
                return outcome;
            }
            log($"可选文件 {extra.Id}：改试端口自己的下载命令 {string.Join(' ', extra.Command)}", "info");
        }
        else if (extra.Command.Count == 0)
        {
            return new(false, "契约既没有可用的 source，也没有 command，没法自动安装");
        }

        TimeSpan commandTimeout = extra.Source is { IsUsable: true } ? TimeSpan.FromMinutes(2) : CommandTimeout;
        var command = await RunCommandAsync(extra, target, portExe, portDir, contractEnvironment, log, report, commandTimeout, token, logMode)
            .ConfigureAwait(false);
        return !command.Ok && integrityFailure ? command with { IntegrityFailure = true } : command;
    }

    // ------------------------------------------------------------------ 启动器下载（source）
    private static async Task<RepositoryExtraInstallOutcome> InstallVerifiedFilesAsync(RepositoryExtra extra, string target,
        string portDir, ExtraLog log, Action<string, double?> report, CancellationToken token)
    {
        try
        {
            // 整批先验路径和摘要声明。禁止回退到端口命令，禁止用 marker、种子合并或调试开关替代哈希。
            if (extra.Id.Length == 0 || !Path.IsPathFullyQualified(portDir))
                throw new InvalidDataException("必需组件缺少标识或端口目录");
            var manifest = RequiredManifest(extra, target, portDir, token);
            foreach (var entry in manifest)
            {
                token.ThrowIfCancellationRequested();
                string directory = Path.GetDirectoryName(entry.Path)!;
                CheckDirectories(portDir, directory);
                if (RequiredPathExists(entry.Path, directory: false)
                    && entry.Hash == await LauncherNet.Sha256Async(entry.Path, token).ConfigureAwait(false))
                    continue;
                string staged = Path.Combine(directory, $".required-{Guid.NewGuid():N}.tmp");
                try
                {
                    var download = await DownloadWithFallbackAsync(extra, entry.File.Url, staged, entry.Hash,
                        entry.File.SizeBytes, log, report, token, entry.File.FileName).ConfigureAwait(false);
                    if (!download.Ok)
                    {
                        var status = await CheckRequiredFilesAsync(extra, target, token, portDir).ConfigureAwait(false);
                        return status.Installed ? new(true, "组件已校验")
                            : download with { IntegrityFailure = download.IntegrityFailure || status.IntegrityFailure };
                    }
                    // LauncherNet 已校验 .part 后才发布到随机暂存文件。原件直到此刻仍然可用。
                    CheckDirectories(portDir, directory);
                    RequiredPathExists(entry.Path, directory: false);
                    if (!RequiredPathExists(staged, directory: false)
                        || entry.Hash != await LauncherNet.Sha256Async(staged, token).ConfigureAwait(false))
                        throw new InvalidDataException("必需组件暂存文件 SHA-256 校验失败");
                    token.ThrowIfCancellationRequested();
                    File.Move(staged, entry.Path, overwrite: true);
                }
                finally
                {
                    DeleteTemporaryFile(staged);
                    DeleteTemporaryFile(staged + ".part");
                }
            }
            var final = await CheckRequiredFilesAsync(extra, target, token, portDir).ConfigureAwait(false);
            return final.Installed ? new(true, "组件已校验")
                : new(false, "组件写入后复核失败") { IntegrityFailure = true };
        }
        catch (Exception error) when (IsFileCheckError(error))
        {
            token.ThrowIfCancellationRequested();
            return new(false, error.Message) { IntegrityFailure = true };
        }
    }

    private static async Task<RepositoryExtraInstallOutcome> InstallFromSourceAsync(RepositoryExtra extra,
        RepositoryExtraSource source, string target, ExtraLog log, Action<string, double?> report,
        CancellationToken token, string repo = "", string version = "")
    {
        try
        {
            EnsureSafeOptionalDirectory(target);
            LauncherPaths.EnsureDir(target);
            return source.Files.Count > 0
                ? await InstallFilesAsync(extra, source, target, log, report, token).ConfigureAwait(false)
                : await InstallArchiveAsync(extra, source, target, log, report, token, repo, version).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // 连接超时走的也是 OperationCanceledException（HttpClient 的 ConnectTimeout=15s），
            // 直接把 error.Message 报出去会变成「The operation was canceled.」——
            // 用户会以为自己按了取消。这里换成明确的超时措辞。
            bool noProxy = ProxyEnvironment().Count == 0;
            return new(false, noProxy
                ? "连接超时：15 秒内没能连上（请检查网络和下载源）"
                : "连接超时：15 秒内没能连上（检查代理是否可用）", noProxy);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                          or HttpRequestException or NotSupportedException
                                          or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            bool noProxy = ProxyEnvironment().Count == 0;
            return new(false, error.Message, noProxy && error is HttpRequestException)
                { IntegrityFailure = IsIntegrityFailure(error) };
        }
    }

    private static string FileDestination(string target, RepositoryExtraSource source, RepositoryExtraFile file, ExtraLog log)
    {
        string relativeDir = Combine(source.Dir, file.Dir);
        string dir = relativeDir.Length == 0 ? target : SafeJoin(target, relativeDir, log);
        return dir.Length == 0 ? "" : SafeJoin(dir, file.FileName, log);
    }

    /// <summary><c>source.kind = "files"</c>：LauncherNet 先写 .part，哈希通过后才原子改名。</summary>
    private static async Task<RepositoryExtraInstallOutcome> InstallFilesAsync(RepositoryExtra extra,
        RepositoryExtraSource source, string target, ExtraLog log, Action<string, double?> report,
        CancellationToken token)
    {
        bool verified = true;
        foreach (RepositoryExtraFile file in source.Files)
        {
            token.ThrowIfCancellationRequested();
            string name = file.FileName;
            if (name.Length == 0)
                return new(false, $"files 里这条没有可用的文件名：{file.Url}") { IntegrityFailure = true };

            string destination = FileDestination(target, source, file, log);
            if (destination.Length == 0)
                return new(false, $"文件名不安全：{name}") { IntegrityFailure = true };

            string sha = CacheKeyOf(file.Sha256);
            verified &= sha.Length > 0;
            bool mergeSeed = IsPipelineSeedFile(name) && File.Exists(destination);
            string downloadPath = mergeSeed ? destination + $".seed-{Guid.NewGuid():N}.tmp" : destination;
            try
            {
                EnsureSafeOptionalPath(downloadPath);
                EnsureSafeOptionalPath(downloadPath + ".part");
                var outcome = await DownloadWithFallbackAsync(extra, file.Url, downloadPath, sha, file.SizeBytes,
                    log, report, token, name).ConfigureAwait(false);
                if (!outcome.Ok)
                    return outcome;
                if (mergeSeed)
                {
                    var (existingCount, addedCount) = LauncherLarpLaunch.MergePipelineListFile(destination, downloadPath);
                    log($"可选文件 {extra.Id}：{name} 已保留本地 {existingCount} 条记录，合并新增 {addedCount} 条预置管线", "info");
                }
            }
            finally
            {
                if (mergeSeed)
                    DeleteTemporaryFile(downloadPath);
                DeleteTemporaryFile(downloadPath + ".part");
            }
        }

        return Judge(extra, target, verified, log);
    }

    /// <summary>Keep resumable downloads separate from committed packages. A cancelled extraction
    /// must not invalidate the shared, verified archive.</summary>
    private static async Task<RepositoryExtraInstallOutcome> InstallArchiveAsync(RepositoryExtra extra,
        RepositoryExtraSource source, string target, ExtraLog log, Action<string, double?> report,
        CancellationToken token, string repo = "", string version = "")
    {
        if (source.Url.Length == 0)
            return new(false, "kind = zip 时 source.url 不能为空");

        string cacheKey = CacheKeyOf(source.Sha256);
        string staging = Path.Combine(LauncherPaths.DownloadDir, "extras");
        LauncherPaths.EnsureDir(staging);
        if (LauncherPaths.HasReparsePoint(LauncherPaths.DataDir, staging))
            throw new InvalidDataException("可选组件暂存目录不安全");
        using var lease = await DownloadPackageCache.AcquireAsync(cacheKey, token).ConfigureAwait(false);
        string archivePath = Path.Combine(staging, (lease == null ? Guid.NewGuid().ToString("N") : cacheKey) + ".zip");
        EnsureSafeOptionalPath(archivePath);
        EnsureSafeOptionalPath(archivePath + ".part");
        try
        {
            if (lease != null) report($"正在校验 {extra.Id}", null);
            bool hit = lease != null && await lease.RestoreAsync(archivePath, source.SizeBytes, token).ConfigureAwait(false);
            if (!hit)
            {
                var download = await DownloadCandidatesAsync(extra, [source.Url], archivePath, source.Sha256,
                    source.SizeBytes, log, report, token, TimeSpan.FromSeconds(25), FileNameOf(source.Url)).ConfigureAwait(false);
                if (!download.Ok) return download;
                if (lease != null) await lease.StoreAsync(archivePath, source.SizeBytes, token).ConfigureAwait(false);
            }
            else log($"可选文件 {extra.Id}：命中下载缓存，离线解包", "info");
            report(hit ? $"正在从缓存解包 {extra.Id}" : $"正在解包 {extra.Id}", null);
            return ExtractArchive(extra, source, archivePath, target, log, token, repo, version, cacheKey);
        }
        finally
        {
            try { File.Delete(archivePath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 按 entries 从归档里挑条目、算落位、解出来。解包本身的失败由调用方收拾归档。
    /// 若同一分卷内已有相同 <c>source.sha256</c> 的已装版本（记在 <c>launcher-builds.json</c>），
    /// 对内容与归档成员一致的既有文件建硬链接复用，失败时无感退回普通解包。
    /// </summary>
    internal static RepositoryExtraInstallOutcome ExtractArchive(RepositoryExtra extra, RepositoryExtraSource source,
        string archivePath, string target, ExtraLog log, CancellationToken token,
        string repo = "", string version = "", string cacheKey = "")
    {
        if (cacheKey.Length == 0)
            cacheKey = CacheKeyOf(source.Sha256);

        var entries = new List<(ZipArchiveEntry Entry, string Name)>();
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/') || entry.Name.Length == 0)
                continue;
            if (MatchesEntries(source.Entries, name))
                entries.Add((entry, name));
        }

        if (entries.Count == 0)
        {
            // 没命中时把归档里真实的路径抖几条出来：契约里写的是通配，写错了光看契约是看不出来的。
            var sample = archive.Entries
                .Where(item => item.Name.Length > 0)
                .Take(8)
                .Select(item => item.FullName.Replace('\\', '/'));
            log($"可选文件 {extra.Id}：归档里没有条目匹配 source.entries" +
                $"（{string.Join(", ", source.Entries)}）；归档里的路径举例：{string.Join("、", sample)}", "error");
            return new(false, "归档里没有条目匹配 source.entries");
        }

        // 归档里通常套着一层"<包名>/"；契约只要能只写 entries，就别逼它记住这个会变的目录名。
        string prefix = source.StripPrefix;
        if (prefix.Length == 0)
            prefix = CommonTopDirectory(entries.Select(item => item.Name).ToArray());

        Dictionary<string, (string FullPath, long SizeBytes)> reusable =
            CollectReusableFiles(repo, extra.Id, cacheKey, target);

        int copied = 0;
        int linked = 0;
        bool verified = source.Sha256.Length > 0;
        var manifestFiles = new List<InstalledExtraFile>(entries.Count);
        foreach ((ZipArchiveEntry entry, string name) in entries)
        {
            token.ThrowIfCancellationRequested();
            string relative = name.Length > 0 && prefix.Length > 0 && name.StartsWith(prefix, StringComparison.Ordinal)
                ? name[prefix.Length..].TrimStart('/')
                : name;
            if (relative.Length == 0)
                continue;
            if (!source.KeepLayout)
                relative = Path.GetFileName(relative);

            string relInTarget = Combine(source.Dir, relative);
            string destination = SafeJoin(target, relInTarget, log);
            if (destination.Length == 0)
                return new(false, $"归档条目路径不安全：{name}") { IntegrityFailure = true };

            LauncherPaths.EnsureDir(Path.GetDirectoryName(destination)!);

            bool hardLinked = false;
            if (reusable.TryGetValue(relInTarget, out var existing)
                && existing.SizeBytes == entry.Length
                && File.Exists(existing.FullPath))
            {
                hardLinked = TryLinkMatchingEntry(entry, destination, existing.FullPath);
            }

            if (hardLinked)
            {
                linked++;
            }
            else
            {
                // 同名目标可能已与别的版本硬链接，不能就地截断。
                string staging = destination + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    entry.ExtractToFile(staging);
                    File.Move(staging, destination, overwrite: true);
                }
                finally
                {
                    DeleteTemporaryFile(staging);
                }
                copied++;
                log($"  解出 {relInTarget}" +
                    $"（{LauncherPaths.FormatBytes(entry.Length)}）", "info");
            }

            manifestFiles.Add(new InstalledExtraFile
            {
                RelativePath = relInTarget,
                SizeBytes = entry.Length,
            });
        }

        if (linked > 0)
        {
            log($"可选文件 {extra.Id}：共落盘 {linked + copied} 个文件到 {JoinForDisplay(target, source.Dir)}" +
                $"（同分卷硬链接复用 {linked} 个，新解出 {copied} 个）", "info");
        }
        else
        {
            log($"可选文件 {extra.Id}：共解出 {copied} 个文件到 {JoinForDisplay(target, source.Dir)}", "info");
        }

        var outcome = Judge(extra, target, verified, log);
        if (outcome.Ok && cacheKey.Length > 0 && manifestFiles.Count > 0 && repo.Length > 0 && version.Length > 0)
        {
            LauncherInstalledBuilds.RecordExtraManifest(repo, version, extra.Id, new InstalledExtraManifest
            {
                SourceSha256 = cacheKey,
                Target = Path.GetFullPath(target),
                Files = manifestFiles,
            });
        }
        return outcome;
    }

    /// <summary>
    /// 从 <c>launcher-builds.json</c> 找同分卷内内容哈希一致的已落盘文件，供硬链接复用。
    /// 跨分卷、缺文件或路径越界的一律跳过，不把旧目录的脏状态带进新版本。
    /// </summary>
    private static Dictionary<string, (string FullPath, long SizeBytes)> CollectReusableFiles(
        string repo, string extraId, string cacheKey, string target)
    {
        var map = new Dictionary<string, (string FullPath, long SizeBytes)>(StringComparer.OrdinalIgnoreCase);
        if (cacheKey.Length == 0 || target.Length == 0)
            return map;

        string targetRoot = VolumeRootOf(target);
        if (targetRoot.Length == 0)
            return map;

        foreach (InstalledExtraManifest manifest in
                 LauncherInstalledBuilds.FindReusableExtraManifests(repo, extraId, cacheKey, target))
        {
            if (!string.Equals(VolumeRootOf(manifest.Target), targetRoot, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (InstalledExtraFile file in manifest.Files)
            {
                if (file.RelativePath.Length == 0 || file.SizeBytes < 0)
                    continue;
                string key = file.RelativePath.Replace('\\', '/');
                if (map.ContainsKey(key))
                    continue;
                string candidate = SafeJoin(manifest.Target, key, static (_, _) => { });
                if (candidate.Length > 0 && File.Exists(candidate))
                    map[key] = (candidate, file.SizeBytes);
            }
        }
        return map;
    }

    private static void DeleteTemporaryFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool TryLinkMatchingEntry(ZipArchiveEntry entry, string destination, string candidate)
    {
        try
        {
            // 旧清单只记路径和长度。直接以校验过的归档为准，并持有只读句柄直到链接创建完毕。
            using var existing = File.OpenRead(candidate);
            if (existing.Length != entry.Length)
                return false;
            using var expected = entry.Open();
            return SHA256.HashData(expected).AsSpan().SequenceEqual(SHA256.HashData(existing))
                && TryCreateHardLink(destination, candidate);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string VolumeRootOf(string path)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path)) ?? string.Empty;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>
    /// 在同分卷内为 <paramref name="existingFile"/> 建硬链接到 <paramref name="destination"/>。
    /// 任何失败（非 NTFS、权限不足、超过链接数上限等）都返回 false，由调用方退回普通解包。
    /// </summary>
    internal static bool TryCreateHardLink(string destination, string existingFile)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            string destFull = Path.GetFullPath(destination);
            string srcFull = Path.GetFullPath(existingFile);
            if (string.Equals(destFull, srcFull, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.Equals(Path.GetPathRoot(destFull), Path.GetPathRoot(srcFull), StringComparison.OrdinalIgnoreCase))
                return false;
            if (File.Exists(destFull))
                File.Delete(destFull);
            return CreateHardLinkW(destFull, srcFull, IntPtr.Zero);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>可选组件就绪状态，供启动参数设置页提前提示当前选中仓库的准备情况。</summary>
    internal enum ExtraReadiness { NotApplicable, Ready, Skipped, PendingDownload }

    /// <summary>契约声明的组件总字节数（优先整包 sizeBytes，其次逐文件累加，未知返回 0）。</summary>
    internal static long ExtraSizeBytes(RepositoryExtra extra)
    {
        if (extra.Source is not { } source)
            return 0;
        if (source.SizeBytes > 0)
            return source.SizeBytes;
        long total = 0;
        foreach (RepositoryExtraFile file in source.Files)
        {
            if (file.SizeBytes > 0)
                total += file.SizeBytes;
        }
        return total;
    }

    /// <summary>
    /// 按已识别显卡厂商跳过明显用不到的厂商超分包（例如 NVIDIA 卡且未选 FSR 时跳过 fsr，
    /// 纯 AMD/Intel 卡跳过 dlss），避免启动前下载或弹窗误导用户等待数百 MB 无用组件。
    /// 未识别到显卡时不跳过，交给用户或后续逻辑决定。
    /// </summary>
    internal static bool ShouldSkipForGpu(RepositoryExtra extra, IReadOnlyDictionary<string, string> resolved,
        IReadOnlyList<GpuAdapter> adapters, out string reason)
    {
        reason = string.Empty;
        if (adapters.Count == 0 || extra.Id.Length == 0)
            return false;

        bool hasNvidia = adapters.Any(a => string.Equals(a.Vendor, "Nvidia", StringComparison.OrdinalIgnoreCase));
        bool hasAmd = adapters.Any(a => string.Equals(a.Vendor, "AMD", StringComparison.OrdinalIgnoreCase));

        if (string.Equals(extra.Id, "dlss", StringComparison.OrdinalIgnoreCase) && !hasNvidia)
        {
            reason = "未检测到 NVIDIA 显卡，自动跳过 DLSS 可选组件";
            return true;
        }

        if ((string.Equals(extra.Id, "fsr", StringComparison.OrdinalIgnoreCase)
             || string.Equals(extra.Id, "fsr4", StringComparison.OrdinalIgnoreCase))
            && hasNvidia && !hasAmd)
        {
            string fgType = resolved.TryGetValue("fgType", out string? value) ? value : string.Empty;
            if (!string.Equals(fgType, "fsr", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fgType, "fsr4", StringComparison.OrdinalIgnoreCase))
            {
                reason = "检测到 NVIDIA 显卡且未选用 FSR，自动跳过 FSR 可选组件";
                return true;
            }
        }

        return false;
    }

    /// <summary>评估已装仓库版本里某条可选组件（如 dlss / fsr）当前的就绪状态。</summary>
    internal static ExtraReadiness CheckExtraReadiness(RepositoryVersion? version, VersionContractContext? context,
        IReadOnlyDictionary<string, string> profile, string extraId)
    {
        if (version is null || context is null || extraId.Length == 0)
            return ExtraReadiness.NotApplicable;

        RepositoryExtra? extra = version.Extras.FirstOrDefault(
            item => string.Equals(item.Id, extraId, StringComparison.OrdinalIgnoreCase));
        if (extra is null || !extra.IsActionable)
            return ExtraReadiness.NotApplicable;

        string target = LauncherVersionContract.Expand(extra.Target, context);
        if (target.Length == 0)
            return ExtraReadiness.NotApplicable;

        string stateKey = StateKeyPrefix + extra.Id;
        string state = profile.TryGetValue(stateKey, out string? saved) ? saved : string.Empty;
        if (IsInstalled(state, target, extra))
            return ExtraReadiness.Ready;
        if (IsSkipState(state))
            return ExtraReadiness.Skipped;
        return ExtraReadiness.PendingDownload;
    }

    /// <summary>
    /// 把契约里的 <c>source.sha256</c> 归一成缓存键；不是 64 位十六进制就返回空串。
    /// 为什么要挑食：缓存文件名直接由它拼出来，半个哈希或带路径的值当键，等于让契约决定往哪写文件。
    /// </summary>
    internal static string CacheKeyOf(string sha256)
    {
        string text = (sha256 ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length != 64 || !text.All(char.IsAsciiHexDigit))
            return string.Empty;
        return text;
    }

    private static long LengthOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    /// <summary>
    /// 装完的判据：契约的 marker 在 = 一定算成功；marker 不在但契约把文件清单和 SHA-256 都写死了
    /// （说明它自己就是权威清单，我们也逐个校验过）= 算成功，同时把"marker 对不上"记成一条警告，
    /// 让契约作者去改 —— 静默当成失败会变成每次启动都重下一遍。
    /// <para>
    /// 为什么"算成功"还要留警告：larp 的 <c>shader-replace/</c> 没落盘时，日志里看不出"没装对"，
    /// 只有端口自己报 <c>no replacement shaders</c> 然后退出，用户完全不知道是哪一层的问题。
    /// 这条 warning 把 extras 名、marker 名和"去查 dir / stripPrefix"摆在同一行上。
    /// </para>
    /// </summary>
    private static RepositoryExtraInstallOutcome Judge(RepositoryExtra extra, string target,
        bool contractVerified, ExtraLog log)
    {
        if (MarkerPresent(target, extra.Marker))
            return new(true, $"{extra.Id} 已就绪（标记 {extra.Marker}）");

        if (contractVerified)
        {
            log($"extras {extra.Id} 的 marker「{extra.Marker}」未命中，但文件已按契约落盘" +
                $"（逐文件 SHA-256 全部通过，落在 {target}），仍按已安装处理；" +
                "若端口报缺文件，请检查这条 extras 的 dir / stripPrefix（marker 是相对 target 的）", "warn");
            return new(true, $"{extra.Id} 已按契约清单装好（marker 与落盘不一致，已记日志）");
        }

        return new(false, $"文件已写入 {target}，但契约的标记「{extra.Marker}」仍然找不到");
    }

    /// <summary>
    /// 同一份文件用同一个 <c>.part</c>，自动选源时从 CC 回退 R2 仍可续传。
    /// <paramref name="displayName"/> 只影响日志：缓存里的文件名是哈希，日志里仍要让人看出下的是什么。
    /// </summary>
    private static async Task<RepositoryExtraInstallOutcome> DownloadWithFallbackAsync(RepositoryExtra extra,
        string url, string destination, string sha256, long declaredSize, ExtraLog log,
        Action<string, double?> report, CancellationToken token, string displayName = "")
    {
        using var lease = await DownloadPackageCache.AcquireAsync(sha256, token).ConfigureAwait(false);
        if (lease != null && await lease.RestoreAsync(destination, declaredSize, token).ConfigureAwait(false))
        {
            report($"正在从缓存安装 {displayName}", null);
            log($"可选文件 {extra.Id}：{displayName} 命中下载缓存", "info");
            return new(true, "已从缓存安装");
        }
        var result = await DownloadCandidatesAsync(extra, [url], destination, sha256, declaredSize, log, report, token,
            TimeSpan.FromSeconds(25), displayName).ConfigureAwait(false);
        if (result.Ok && lease != null)
            await lease.StoreAsync(destination, declaredSize, token).ConfigureAwait(false);
        return result;
    }

    // Keep log messages diagnostic and translate only the fixed progress headings, never filenames.
    internal static string LocalizeProgress(string text, Func<string, string> loc)
    {
        int split = text.IndexOf(' ');
        if (split < 0) return text;
        string? key = text[..split] switch
        {
            "正在校验" => "extraProgressVerify",
            "正在从缓存解包" => "extraProgressCachedExtract",
            "正在解包" => "extraProgressExtract",
            "正在从缓存安装" => "extraProgressCachedInstall",
            "正在下载" => "extraProgressDownload",
            "正在安装" => "extraProgressInstall",
            _ => null,
        };
        return key == null ? text : string.Format(CultureInfo.CurrentCulture, loc(key), text[(split + 1)..]);
    }

    private static bool IsIntegrityFailure(Exception error) =>
        error is InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException
            or PathTooLongException or DirectoryNotFoundException or ArgumentException or NotSupportedException
            or CryptographicException;

    internal static async Task<RepositoryExtraInstallOutcome> DownloadCandidatesAsync(RepositoryExtra extra,
        IReadOnlyList<string> candidates, string destination, string sha256, long declaredSize, ExtraLog log,
        Action<string, double?> report, CancellationToken token, TimeSpan idleTimeout, string displayName = "")
    {
        using var online = new OnlineOperation(OnlineFeature.Dependencies, token);
        string shown = displayName.Length > 0 ? displayName : Path.GetFileName(destination);
        var failures = new List<string>();
        bool integrityFailure = false;
        foreach (string candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            string label = "下载源";
            report($"正在下载 {shown}", null);
            try
            {
                var progress = new RepositoryProgress(value =>
                {
                    string size = value.Total > 0
                        ? $"{LauncherPaths.FormatBytes(value.Received)} / {LauncherPaths.FormatBytes(value.Total)}"
                        : LauncherPaths.FormatBytes(value.Received);
                    string source = value.Source.Length > 0 ? $" · {value.Source}" : "";
                    if (value.Speed > 0) source += $" · {LauncherPaths.FormatBytes(value.Speed)}/s";
                    report($"正在下载 {shown}{source} · {size}",
                        value.Total > 0 ? Math.Clamp(value.Received * 100.0 / value.Total, 0, 100) : null);
                });
                var result = await DownloadRoutedAsync(candidate, destination, declaredSize, MaxDownloadBytes, progress, token,
                    sha256, idleTimeout, source =>
                    {
                        label = source;
                        log($"可选文件 {extra.Id}：从 {label} 下载 {shown}" +
                            (declaredSize > 0 ? $"（登记 {LauncherPaths.FormatBytes(declaredSize)}）" : string.Empty), "info");
                    }).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                log($"可选文件 {extra.Id}：{shown} " +
                    $"{LauncherPaths.FormatBytes(result.Bytes)} 下载完成（{label}）", "info");
                return new(true, "下载完成");
            }
            catch (RepositoryMirrorQuotaException error)
            {
                token.ThrowIfCancellationRequested();
                log($"可选文件 {extra.Id}：{error.Message}", "warn");
                return new(false, error.Message) { MirrorQuota = true };
            }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                failures.Add($"{label}：连接超时");
                log($"可选文件 {extra.Id}：{label} 下载超时", "warn");
            }
            catch (Exception error) when (error is HttpRequestException or IOException || IsIntegrityFailure(error))
            {
                token.ThrowIfCancellationRequested();
                integrityFailure |= IsIntegrityFailure(error);
                if (IsIntegrityFailure(error)) online.Complete(false);
                failures.Add($"{label}：{error.Message}");
                log($"可选文件 {extra.Id}：{label} 下载失败：{error.Message}", "warn");
            }
        }

        token.ThrowIfCancellationRequested();
        return new(false, failures.Count == 0
            ? "没有可用的下载地址"
            : $"全部 {failures.Count} 个地址都失败 —— {string.Join("；", failures)}")
            { IntegrityFailure = integrityFailure };
    }

    // Older contracts pin these three DLLs to upstream. Map only exact paths and
    // carry the original digest through both the CC and R2 transfers.
    internal static string CanonicalExtraUrl(string url, string sha256)
    {
        const string legacy = "https://raw.githubusercontent.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/v2.4.0/Kits/FidelityFX/signedbin/";
        if (!url.StartsWith(legacy, StringComparison.Ordinal) || CacheKeyOf(sha256).Length == 0) return url;
        string name = url[legacy.Length..];
        return name is "amd_fidelityfx_loader_dx12.dll" or "amd_fidelityfx_upscaler_dx12.dll"
            or "amd_fidelityfx_framegeneration_dx12.dll"
            ? $"https://dl.ramirinko.top/FidelityFX/2.4.0/{name}" : url;
    }

    internal static async Task<DownloadResult> DownloadRoutedAsync(string url, string destination,
        long declaredSize, long maxBytes, IProgress<(long Received, long Total)>? progress,
        CancellationToken token, string sha256, TimeSpan? idleTimeout = null, Action<string>? selected = null)
    {
        token.ThrowIfCancellationRequested();
        var original = new Uri(CanonicalExtraUrl(url, sha256), UriKind.Absolute);
        string? expected = sha256.Length > 0 ? sha256 : null;
        bool github = HostedDownloads.Release(original, expected);
        if (github && declaredSize > 0) maxBytes = Math.Min(maxBytes, declaredSize);
        bool automatic = RepositoryDownloadRoutes.Automatic;
        long offset = LengthOf(destination + ".part");
        long remaining = declaredSize > 0 ? Math.Max(0, declaredSize - offset) : 0;
        bool onCc = false;
        Uri? alternate = null;
        async Task<bool> CanSwitch(long received)
        {
            if (!automatic || !RepositoryDownloadRoutes.Automatic || expected is not { Length: 64 }) return false;
            if (onCc) return true;
            var candidate = await RepositoryDownloadRoutes.ResolveAsync(original,
                declaredSize > 0 ? declaredSize - received : 0, token, received, forceCc: true, sha256: expected).ConfigureAwait(false);
            if (candidate == original) return false;
            alternate = candidate;
            return true;
        }
        try
        {
            var route = await RepositoryDownloadRoutes.ResolveAsync(original, remaining, token,
                declaredSize > 0 ? 0 : offset, sha256: expected).ConfigureAwait(false);
            if (route != original)
            {
                onCc = true;
                selected?.Invoke("CC");
                return await LauncherNet.DownloadAsync(route.AbsoluteUri, destination, maxBytes,
                    progress, token, expected, idleTimeout, declaredSize, tryAlternate: CanSwitch).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested && !OnlineOperation.SessionToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or TimeoutException)
        {
            if (!automatic && !(github && error is RepositoryNotMirroredException))
            {
                if (error is RepositoryMirrorQuotaException) throw;
                if (error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
                    throw new RepositoryMirrorQuotaException();
                if (error is InvalidDataException) throw new InvalidDataException("CC 下载内容校验失败。");
                throw new IOException("CC 下载失败，请切换到 R2 下载。");
            }
            // The same .part and declared SHA-256 are used when continuing on R2.
        }
        token.ThrowIfCancellationRequested();
        selected?.Invoke(original.Host == "dl.ramirinko.top" ? "R2" : original.HostNameType == UriHostNameType.Dns
            ? original.Host : "下载源");
        try
        {
            return await LauncherNet.DownloadAsync(original.OriginalString, destination, maxBytes,
                progress, token, expected, idleTimeout, declaredSize, switched: onCc, tryAlternate: CanSwitch)
                .ConfigureAwait(false);
        }
        catch (RepositorySlowTransferException) when (alternate != null && !token.IsCancellationRequested)
        {
            selected?.Invoke("CC");
            try
            {
                return await LauncherNet.DownloadAsync(alternate.AbsoluteUri, destination, maxBytes,
                    progress, token, expected, idleTimeout, declaredSize, switched: true).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested && !OnlineOperation.SessionToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
            {
                selected?.Invoke(github ? "github.com" : "R2");
                return await LauncherNet.DownloadAsync(original.OriginalString, destination, maxBytes,
                    progress, token, expected, idleTimeout, declaredSize, switched: true).ConfigureAwait(false);
            }
        }
    }

    // ------------------------------------------------------------------ 端口自己的下载命令（command）
    internal static async Task<bool> VerifyCommandFilesAsync(RepositoryExtraSource source, string target,
        ExtraLog log, CancellationToken token)
    {
        foreach (var file in source.Files)
        {
            token.ThrowIfCancellationRequested();
            string path = FileDestination(target, source, file, log);
            if (!AcceptFileHash(file) || !File.Exists(path))
                return false;
            string hash = CacheKeyOf(file.Sha256);
            if (hash.Length > 0 && hash != await LauncherNet.Sha256Async(path, token).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    private static async Task<RepositoryExtraInstallOutcome> RunCommandAsync(RepositoryExtra extra, string target,
        string portExe, string portDir, IReadOnlyDictionary<string, string> contractEnvironment, ExtraLog log,
        Action<string, double?> report, TimeSpan commandTimeout, CancellationToken token, bool logMode)
    {
        var network = OnlineOperation.SessionToken;
        if (network.IsCancellationRequested) return new(false, "已选择保持离线，暂不运行下载命令");
        if (portExe.Length == 0 || !File.Exists(portExe))
            return new(false, $"端口程序不在，跑不了下载命令：{portExe}");

        var env = new Dictionary<string, string>(contractEnvironment, StringComparer.Ordinal);
        var proxy = ProxyEnvironment();
        foreach ((string key, string value) in proxy)
            env[key] = value;

        string caption = $"{string.Join(' ', extra.Command)}（{Path.GetFileName(portExe)}）";
        log($"可选文件 {extra.Id}：跑端口自己的下载命令 {caption}，" +
            (proxy.Count > 0 ? $"代理 {proxy["ALL_PROXY"]}" : "没配代理，直连（端口不认启动器的镜像设置）"), "info");
        report($"正在安装 {extra.Id}", null);

        System.Diagnostics.Process? process = null;
        try
        {
            // 端口把每行都往日志里塞：它是自己联网的，出问题时日志里得有它的原话。
            process = LauncherExe.StartTracked(portExe, extra.Command, portDir, env,
                line => log(line, "info"), logMode);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, network);
            timeout.CancelAfter(commandTimeout);
            await (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
                ? Task.Run(() => process.WaitForExitAsync(timeout.Token), timeout.Token)
                : process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0)
                return new(false, $"端口下载命令退出码 {process.ExitCode}");
            if (extra.Source is { Files.Count: > 0 } source
                && !await VerifyCommandFilesAsync(source, target, log, token).ConfigureAwait(false))
                return new(false, "端口下载命令完成，但文件缺失或 SHA-256 不匹配") { IntegrityFailure = true };

            return MarkerPresent(target, extra.Marker)
                ? new(true, "端口下载命令完成")
                : new(false, $"端口下载命令退出码 0，但标记「{extra.Marker}」在 {target} 里还是找不到" +
                             "（它可能把文件放到了别的目录，建议契约补 source）");
        }
        catch (OperationCanceledException)
        {
            if (process is { HasExited: false })
                LauncherJob.KillTree(process);
            token.ThrowIfCancellationRequested();
            if (network.IsCancellationRequested) return new(false, "已暂停下载命令");
            return new(false, $"端口下载命令超过 {commandTimeout.TotalMinutes:0} 分钟没有结束，已结束它");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException
                                          or UnauthorizedAccessException
                                          or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return new(false, $"端口下载命令起不来：{error.Message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    // ------------------------------------------------------------------ 小工具
    private static string FileNameOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? Path.GetFileName(uri.AbsolutePath) : string.Empty;

    private static string Sanitize(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
            builder.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
        return builder.Length == 0 ? "download" : builder.ToString();
    }

    private static string Combine(string first, string second)
    {
        string left = first.Trim('/', '\\');
        string right = second.Trim('/', '\\');
        if (left.Length == 0)
            return right;
        return right.Length == 0 ? left : left + "/" + right;
    }

    private static string JoinForDisplay(string root, string relative) =>
        relative.Length == 0 ? root : Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static void EnsureSafeOptionalDirectory(string target)
    {
        EnsureSafeOptionalPath(target);
    }

    private static void EnsureSafeOptionalPath(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? throw new InvalidDataException("可选组件目标路径无效");
        if (LauncherPaths.HasReparsePoint(root, full) || IsReparsePointPath(full))
            throw new InvalidDataException("可选组件目标路径包含链接，拒绝写入");
    }

    private static bool IsReparsePointPath(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// 把相对路径接到目标目录下，并挡住归档里的 <c>..\</c>（zip-slip）：跳出去就直接判死，不写任何文件。
    /// </summary>
    private static string SafeJoin(string root, string relative, ExtraLog log)
    {
        string cleaned = relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (cleaned.Length == 0 || Path.IsPathRooted(cleaned))
        {
            log($"跳过不安全的归档条目：{relative}", "warn");
            return string.Empty;
        }

        string rootFull = Path.GetFullPath(root);
        string full = Path.GetFullPath(Path.Combine(rootFull, cleaned));
        string rootWithSeparator = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            log($"跳过跳出目标目录的条目：{relative}", "warn");
            return string.Empty;
        }

        string pathRoot = Path.GetPathRoot(rootFull) ?? rootFull;
        if (LauncherPaths.HasReparsePoint(pathRoot, full) || IsReparsePointPath(full))
        {
            log($"跳过包含链接的可选组件路径：{relative}", "warn");
            return string.Empty;
        }
        return full;
    }

    /// <summary>所有选中条目共同的顶层目录（含结尾的 /）；没有或不止一个就空串。</summary>
    private static string CommonTopDirectory(IReadOnlyList<string> names)
    {
        if (names.Count == 0)
            return string.Empty;
        int slash = names[0].IndexOf('/');
        if (slash <= 0)
            return string.Empty;
        string top = names[0][..(slash + 1)];
        return names.All(name => name.StartsWith(top, StringComparison.Ordinal)) ? top : string.Empty;
    }

    private static bool MatchesEntries(IReadOnlyList<string> patterns, string name)
    {
        if (patterns.Count == 0)
            return true;
        return patterns.Any(pattern => GlobMatch(pattern.Replace('\\', '/'), name));
    }

    /// <summary>
    /// 极简 glob：<c>*</c> 不跨 <c>/</c>，<c>**</c> 跨，<c>**/</c> 连"一层都没有"也算，<c>?</c> 一个字符。
    /// 为什么不让 <c>*</c> 跨目录：归档里常有 <c>development/bin/x64/</c> 这种同名层级，
    /// 一条 <c>*/bin/x64/*.dll</c> 就该只命中要的那一份；要"任意深度"就显式写 <c>**</c>。
    /// </summary>
    private static bool GlobMatch(string pattern, string name)
    {
        var regex = new System.Text.StringBuilder("^");
        for (int index = 0; index < pattern.Length; index++)
        {
            char c = pattern[index];
            switch (c)
            {
                case '*':
                    if (index + 1 < pattern.Length && pattern[index + 1] == '*')
                    {
                        index++;
                        // **/ 表示"零到任意层目录"：包在一层顶层目录里的归档和摊平的归档用同一条模式。
                        if (index + 1 < pattern.Length && pattern[index + 1] == '/')
                        {
                            regex.Append("(?:.*/)?");
                            index++;
                        }
                        else
                        {
                            regex.Append(".*");
                        }
                    }
                    else
                    {
                        regex.Append("[^/]*");
                    }
                    break;
                case '?':
                    regex.Append("[^/]");
                    break;
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        regex.Append('$');
        return Regex.IsMatch(name, regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }
}

