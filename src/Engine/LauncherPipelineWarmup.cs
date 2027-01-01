using System.Globalization;
using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// 管线预热的两条判据，纯逻辑（tests/repository-builds 直接编这个文件，能真跑）。
/// <para>
/// 一、「端口到底产出没产出」：白名单，只认 <c>warm-done.txt</c> 有内容，
/// 或者 <c>host-pipelines.bin</c> 的写入时间晚于本次预编译的开始时间。
/// 以前这里是黑名单 —— <c>pipelines</c> 目录里除了三本台账，非空的文件全算产物；
/// 而 Darner 那个目录里剩下的全是索引（<c>known-pipelines.bin</c> 53 MB、<c>adapters</c> 1 B……），
/// 于是玩家玩过一局、端口刚写下清单，启动器就把这一版永久打上 warm 标，管线一条都没热过。
/// </para>
/// <para>
/// 二、「上次的记录还算不算数」：记录里存着当时的索引指纹（<c>known-pipelines.bin</c> 的大小 +
/// 最后写入时间）。又玩了一局、索引变了，说明有新的管线可以热，这一版就该再补一次。
/// </para>
/// </summary>
internal static class LauncherPipelineWarmup
{
    private static readonly EnumerationOptions ArtifactSearch = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <summary>
    /// 判断 <c>blobs*</c> 目录里的文件是否为已编译管线缓存：
    /// 除常规 <c>.blob/.bin/.pso</c> 外，还识别 VODKA/larp 内容寻址的
    /// 无扩展名十六进制 blob（<c>blobs/&lt;2hex&gt;/&lt;30hex&gt;</c>）以及 Suspect
    /// 的管线打包文件（<c>blobs-windows-v1-*/blobs.data</c>）。
    /// </summary>
    internal static bool IsCompiledBlobFileName(string fileName, string? parentDirName, bool includeManifests)
    {
        if (IsLarpWarmManifestFile(fileName))
            return includeManifests;
        if (string.Equals(fileName, "blobs.data", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(fileName, "blobs.index", StringComparison.OrdinalIgnoreCase))
            return includeManifests;
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".blob" or ".bin" or ".pso")
            return true;
        return ext.Length == 0
            && fileName.Length is >= 16 and <= 64
            && IsHexString(fileName)
            && parentDirName is { Length: 2 }
            && IsHexString(parentDirName);
    }

    private static bool IsHexString(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
            return false;
        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 端口预热阶段的成果台账：每预热成功一条管线写一行 <c>&lt;host key&gt; &lt;pipeline hash&gt;</c>，
    /// 中断后再跑会接着它往下做。真机确认过：它不是「一次跑完了」的一次性标记 —— 我中止在一趟
    /// 预热的开头，它就停在了 111 行 / 5,550 字节，而 <c>host-pipelines.bin</c> 根本没写出来。
    /// <para>
    /// 但它仍然只有**预热**阶段会写（玩一局不会碰它，只有索引 <c>known-*.bin</c> 会被写），
    /// 所以「有内容」能证明管线那一半真的跑过、并且落下了成果，这跟索引是两码事。
    /// </para>
    /// </summary>
    internal const string DoneFile = "warm-done.txt";

    /// <summary>端口预热出来的管线库：它的写入时间能证明「这一轮真的做出了东西」。</summary>
    internal const string LibraryFile = "host-pipelines.bin";

    /// <summary>端口记「我知道哪些管线」的清单。这是输入不是产物，但它变了就该再热一次。</summary>
    internal const string IndexFile = "known-pipelines.bin";

    /// <summary>larp 运行时记录的已绘制管线清单（也可由仓库 extras 预置种子）。</summary>
    internal const string LarpDrawnPipelinesFile = "drawn-pipelines.txt";

    /// <summary>larp 运行时记录的已创建管线清单。</summary>
    internal const string LarpCreatedPipelinesFile = "created-pipelines.bin";

    // Diagnostic only. Shader bodies alone do not make a reusable pipeline index.
    internal static string DescribeCreatedFiles(string cacheDir)
    {
        string Describe(string name)
        {
            try
            {
                foreach (string dir in new[] { cacheDir, Path.Combine(cacheDir, "pipelines") })
                {
                    var file = new FileInfo(Path.Combine(dir, name));
                    if (file.Exists)
                        return $"{name} {file.Length} B";
                }
                return $"{name} 未找到";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                return $"{name} 无法读取";
            }
        }
        return $"{Describe(LarpCreatedPipelinesFile)}，{Describe("created-shaders.bin")}";
    }

    /// <summary>larp v1.2.4+ 预热完成后写出的管线预热清单（v1）。</summary>
    internal const string LarpWarmManifestFile = "warm-manifest-v1.bin";

    /// <summary>VODKA 0.7.x+ 按身份哈希分文件写出的管线预热清单前缀（<c>warm-manifest-v2-&lt;identity&gt;.bin</c>）。</summary>
    internal const string LarpWarmManifestV2Prefix = "warm-manifest-v2-";

    /// <summary>是否为 larp/VODKA 的管线预热清单文件（兼容 v1 与按配置哈希命名的 v2）。</summary>
    internal static bool IsLarpWarmManifestFile(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return false;
        if (string.Equals(fileName, LarpWarmManifestFile, StringComparison.OrdinalIgnoreCase))
            return true;
        return fileName.StartsWith(LarpWarmManifestV2Prefix, StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
            && fileName.Length > LarpWarmManifestV2Prefix.Length + ".bin".Length;
    }

    /// <summary>larp 存放已编译管线驱动 blob 的子目录。</summary>
    internal const string LarpBlobsDir = "blobs";

    /// <summary>着色器预编译中途取消或失败后留在缓存目录的未完成标记；存在时不可把半成品当已就绪。</summary>
    internal const string ShaderIncompleteMarker = ".launcher-shaders-incomplete";

    /// <summary>管线预热中途取消或失败后留在缓存目录的未完成标记；存在时不可把半截 warm-done.txt 当已完成。</summary>
    internal const string PipelineIncompleteMarker = ".launcher-pipelines-incomplete";

    /// <summary>预热与缓存布局兼容 LARP 的端口，包括单独实现启动协议的 Suspect。</summary>
    internal static bool IsLarpRepo(string? repo) => LauncherPortRegistry.UsesLarpPipeline(repo);

    /// <summary>索引指纹：大小 + 最后写入时间（UTC ticks）。</summary>
    internal readonly record struct IndexStamp(long Size, long WriteTicks)
    {
        /// <summary>旧记录里根本没有指纹：不知道当时索引长什么样，不能拿它当「已经预热过」。</summary>
        internal static readonly IndexStamp Unknown = new(-1, -1);

        /// <summary>记录时目录里没有索引：端口读不到清单，那时预热必然 0 条。</summary>
        internal static readonly IndexStamp Missing = new(-1, 0);

        /// <summary>索引在不在（0 字节的索引算不在：端口从它里面读不出任何管线）。</summary>
        internal bool Exists => Size >= 0;

        /// <summary>读一次索引指纹。<paramref name="pipelinesDir"/> 是端口的 <c>pipelines</c> 目录（或 larp 的管线缓存根）。</summary>
        internal static IndexStamp Read(string pipelinesDir) => Read(pipelinesDir, isLarp: false);

        /// <summary>按端口家族读一次索引指纹：Darner/VIctory 读 <c>known-pipelines.bin</c>，larp 合并读 <c>created-pipelines.bin</c> 与 <c>drawn-pipelines.txt</c>。</summary>
        internal static IndexStamp Read(string pipelinesDir, bool isLarp)
        {
            if (string.IsNullOrEmpty(pipelinesDir))
                return Missing;
            if (!isLarp)
            {
                try
                {
                    var file = new FileInfo(Path.Combine(pipelinesDir, IndexFile));
                    return file.Exists && file.Length > 0
                        ? new IndexStamp(file.Length, file.LastWriteTimeUtc.Ticks)
                        : Missing;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                                  or NotSupportedException or PathTooLongException)
                {
                    return Missing;
                }
            }

            long totalBytes = 0;
            long latestTicks = 0;
            void InspectFile(string path)
            {
                try
                {
                    var file = new FileInfo(path);
                    if (!file.Exists || file.Length <= 0)
                        return;
                    totalBytes += file.Length;
                    if (file.LastWriteTimeUtc.Ticks > latestTicks)
                        latestTicks = file.LastWriteTimeUtc.Ticks;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                                  or NotSupportedException or PathTooLongException)
                {
                }
            }

            InspectFile(Path.Combine(pipelinesDir, LarpCreatedPipelinesFile));
            InspectFile(Path.Combine(pipelinesDir, LarpDrawnPipelinesFile));
            // 兼容未设 LARP_PIPELINE_CACHE_DIR 时 larp 落到 <cacheDir>\pipelines 的布局。
            if (totalBytes == 0)
            {
                string nested = Path.Combine(pipelinesDir, "pipelines");
                if (Directory.Exists(nested))
                {
                    InspectFile(Path.Combine(nested, LarpCreatedPipelinesFile));
                    InspectFile(Path.Combine(nested, LarpDrawnPipelinesFile));
                }
            }

            return totalBytes > 0 ? new IndexStamp(totalBytes, latestTicks) : Missing;
        }

        internal static bool TryParse(string? size, string? ticks, out IndexStamp stamp)
        {
            stamp = Unknown;
            if (!long.TryParse(size, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes)
                || !long.TryParse(ticks, NumberStyles.Integer, CultureInfo.InvariantCulture, out long written))
                return false;
            stamp = new IndexStamp(bytes, written);
            return true;
        }
    }

    /// <summary>端口管线目录里到底有没有产出，以及证据是哪个文件。</summary>
    internal readonly record struct WarmOutput(bool Produced, string Evidence, string Dir)
    {
        internal static WarmOutput None(string dir) => new(false, string.Empty, dir);
    }

    /// <summary>
    /// 这个 <c>pipelines</c> 目录里的产物判据（白名单）。
    /// <para>
    /// <paramref name="sinceUtc"/> 是本次预编译的开始时间；给 <c>null</c> 表示「没有本次运行」，
    /// 这时只有 <c>warm-done.txt</c> 有内容才算 —— 旧库文件是上一轮的，不能替这一轮作证。
    /// </para>
    /// 索引（<c>known-*.bin</c>）、锁（<c>host-pipelines.lock</c>）、<c>adapters</c>、
    /// <c>hardware-*</c>、<c>early-/slow-pipelines.txt</c>、<c>static-samplers.txt</c>、
    /// <c>warm-bad.txt</c> 一律不算：它们是输入、锁或副作用。
    /// <para>
    /// 已知的保守之处：<c>warm-done.txt</c> 是增量台账，所以「预热跑了一部分就被中止」也会留下内容、
    /// 于是被记成已预热。要把它区开只能拿台账行数去比端口报的管线总数，那是下一轮的事；
    /// 这一版至少堵住了「玩过一局就永久打 warm 标」这条彻底不预热的路径。
    /// </para>
    /// </summary>
    internal static WarmOutput Output(string pipelinesDir, DateTime? sinceUtc)
    {
        if (string.IsNullOrEmpty(pipelinesDir) || !Directory.Exists(pipelinesDir))
            return WarmOutput.None(pipelinesDir);

        if (NonEmpty(Path.Combine(pipelinesDir, DoneFile)))
            return new WarmOutput(true, DoneFile, pipelinesDir);

        if (sinceUtc is { } since)
        {
            try
            {
                var library = new FileInfo(Path.Combine(pipelinesDir, LibraryFile));
                if (library.Exists && library.Length > 0 && library.LastWriteTimeUtc > since)
                    return new WarmOutput(true, LibraryFile, pipelinesDir);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException or PathTooLongException)
            {
                // 读不到就当没有：宁可多跑一次预热，也别凭一个读不出来的时间打 warm 标。
            }
        }

        return WarmOutput.None(pipelinesDir);
    }

    /// <summary>端口可能把东西留在好几个候选目录里：谁先产出就算谁的。</summary>
    internal static WarmOutput Output(IEnumerable<string> pipelinesDirs, DateTime? sinceUtc) =>
        Output(pipelinesDirs, sinceUtc, isLarp: false);

    internal static WarmOutput Output(IEnumerable<string> pipelinesDirs, DateTime? sinceUtc, bool isLarp)
    {
        var candidates = pipelinesDirs as IReadOnlyCollection<string> ?? pipelinesDirs.ToList();
        foreach (string dir in candidates)
        {
            var output = isLarp ? OutputLarp(dir, sinceUtc) : Output(dir, sinceUtc);
            if (output.Produced)
                return output;
        }
        return WarmOutput.None(candidates.Count > 0 ? candidates.First() : string.Empty);
    }

    /// <summary>
    /// larp 的管线预热产物判据：认 <c>warm-manifest-v1.bin</c>（v1.2.4+，在缓存根或 <c>blobs-*</c> 子目录下）
    /// 以及 <c>blobs</c> / <c>blobs-*</c> 目录下的驱动管线文件。
    /// <paramref name="sinceUtc"/> 为 null 时只看是否已有预热清单或 blob；非 null 时要求在本次预编译开始后有写入。
    /// </summary>
    internal static WarmOutput OutputLarp(string cacheDir, DateTime? sinceUtc)
    {
        if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir))
            return WarmOutput.None(cacheDir);

        static WarmOutput CheckManifest(string dir, DateTime? since)
        {
            try
            {
                var manifest = new FileInfo(Path.Combine(dir, LarpWarmManifestFile));
                if (manifest.Exists && manifest.Length > 0 && (since is null || manifest.LastWriteTimeUtc >= since.Value))
                    return new WarmOutput(true, LarpWarmManifestFile, dir);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException or PathTooLongException)
            {
            }

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(dir, LarpWarmManifestV2Prefix + "*.bin", SearchOption.TopDirectoryOnly))
                {
                    string fileName = Path.GetFileName(filePath);
                    if (!IsLarpWarmManifestFile(fileName))
                        continue;
                    var info = new FileInfo(filePath);
                    if (info.Exists && info.Length > 0 && (since is null || info.LastWriteTimeUtc >= since.Value))
                        return new WarmOutput(true, fileName, dir);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException or PathTooLongException)
            {
            }
            return WarmOutput.None(dir);
        }

        static WarmOutput CheckBlobDir(string blobDir, DateTime? since)
        {
            var manifest = CheckManifest(blobDir, since);
            if (manifest.Produced)
                return manifest;
            try
            {
                foreach (string blob in Directory.EnumerateFiles(blobDir, "*", ArtifactSearch))
                {
                    var info = new FileInfo(blob);
                    if (!IsCompiledBlobFileName(info.Name, info.Directory?.Name, includeManifests: false)
                        || info.Length <= 0)
                        continue;
                    if (since is null || info.LastWriteTimeUtc >= since.Value)
                        return new WarmOutput(true, Path.GetFileName(blobDir), blobDir);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException or PathTooLongException)
            {
            }
            return WarmOutput.None(blobDir);
        }

        static WarmOutput CheckDir(string dir, DateTime? since)
        {
            var rootManifest = CheckManifest(dir, since);
            if (rootManifest.Produced)
                return rootManifest;

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (!name.Equals(LarpBlobsDir, StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith(LarpBlobsDir + "-", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    var blobResult = CheckBlobDir(sub, since);
                    if (blobResult.Produced)
                        return blobResult;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException or PathTooLongException)
            {
            }

            return WarmOutput.None(dir);
        }

        var direct = CheckDir(cacheDir, sinceUtc);
        if (direct.Produced)
            return direct;

        string nested = Path.Combine(cacheDir, "pipelines");
        if (Directory.Exists(nested))
        {
            var nestedResult = CheckDir(nested, sinceUtc);
            if (nestedResult.Produced)
                return nestedResult;
        }

        return WarmOutput.None(cacheDir);
    }

    /// <summary>
    /// 本地缓存目录里是否已有可直接复用的着色器或管线产物（<c>shaders/</c> 中存在非空编译文件，
    /// 或 larp 的 <c>blobs*</c> / <c>warm-manifest-v1.bin</c> 已落盘）。
    /// 用于仓库升级且未开「版本隔离」时避免误提示重跑着色器预编译；仅有输入清单（如 <c>drawn-pipelines.txt</c>）
    /// 或上次着色器编译中途中断（存在 <see cref="ShaderIncompleteMarker"/>）时一律不算就绪。
    /// </summary>
    internal static bool HasReusableCache(string cacheDir, bool isLarp, string? pipelineDir = null)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
            return false;

        if (HasShaderIncompleteMarker(cacheDir))
            return false;

        try
        {
            string shadersDir = Path.Combine(cacheDir, "shaders");
            if (Directory.Exists(shadersDir) && !File.GetAttributes(shadersDir).HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (string file in Directory.EnumerateFiles(shadersDir, "*", ArtifactSearch))
                {
                    if (Path.GetExtension(file).ToLowerInvariant() is ".dxil" or ".dxbc" or ".spv" or ".bin" or ".cache" or ".cso"
                        && new FileInfo(file).Length > 0)
                        return true;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
        }

        return isLarp && OutputLarp(pipelineDir ?? cacheDir, null).Produced;
    }

    /// <summary>开始一轮预编译/预热前写下未完成标记；只有进程正常跑完（退出码 0）才会清除。</summary>
    internal static void MarkIncomplete(string cacheDir, bool shaders, bool pipelines)
    {
        if (string.IsNullOrWhiteSpace(cacheDir))
            return;
        try
        {
            Directory.CreateDirectory(cacheDir);
            string stamp = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + Environment.NewLine;
            if (shaders)
                File.WriteAllText(Path.Combine(cacheDir, ShaderIncompleteMarker), stamp);
            if (pipelines)
                File.WriteAllText(Path.Combine(cacheDir, PipelineIncompleteMarker), stamp);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
        }
    }

    /// <summary>预编译/预热正常完成后清除未完成标记。</summary>
    internal static void ClearIncomplete(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir))
            return;
        DeleteQuietly(Path.Combine(cacheDir, ShaderIncompleteMarker));
        DeleteQuietly(Path.Combine(cacheDir, PipelineIncompleteMarker));
    }

    internal static bool HasShaderIncompleteMarker(string cacheDir) =>
        !string.IsNullOrWhiteSpace(cacheDir) && File.Exists(Path.Combine(cacheDir, ShaderIncompleteMarker));

    internal static bool HasPipelineIncompleteMarker(string cacheDir) =>
        !string.IsNullOrWhiteSpace(cacheDir) && File.Exists(Path.Combine(cacheDir, PipelineIncompleteMarker));

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
        }
    }

    private static bool NonEmpty(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 一条预热记录：<c>版本|次数|UTC|索引大小|索引写入ticks[|warm]</c>。
    /// <para>
    /// 老格式是 <c>版本|次数|UTC[|warm]</c>，解出来索引指纹是 <see cref="IndexStamp.Unknown"/>：
    /// 那时打 warm 标用的就是「目录里有非空文件」这条坏判据，所以这种记录一律当没预热过，
    /// 要按磁盘重新记账一次。真预热过的机器上 <c>warm-done.txt</c> 有内容，那一趟立即按证据
    /// 重新打标，不会真去重跑几小时。
    /// </para>
    /// </summary>
    internal readonly record struct WarmRecord(string Version, int Attempts, bool Warmed, IndexStamp Index)
    {
        // 坏串一律当没记过：宁可多试一次，也不要因为一串手改坏的字符把管线预热永久关掉。
        internal static bool TryParse(string? raw, out WarmRecord record)
        {
            record = default;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string[] parts = raw.Split('|');
            if (parts.Length < 2)
                return false;

            string version = parts[0].Trim();
            if (version.Length == 0
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int attempts))
                return false;

            bool warmed = false;
            var index = IndexStamp.Unknown;
            if (parts.Length >= 5)
            {
                // 新格式：3、4 段是索引指纹，5 段才是 warm。
                IndexStamp.TryParse(parts[3], parts[4], out index);
                warmed = parts.Length >= 6 && string.Equals(parts[5], "warm", StringComparison.OrdinalIgnoreCase);
            }
            else if (parts.Length == 4)
            {
                // 老格式：第 4 段只有 warm。
                warmed = string.Equals(parts[3], "warm", StringComparison.OrdinalIgnoreCase);
            }

            record = new WarmRecord(version, Math.Clamp(attempts, 0, 99), warmed, index);
            return true;
        }

        internal string Encode() => string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2:o}|{3}|{4}{5}",
            Version, Attempts, DateTime.UtcNow, Index.Size, Index.WriteTicks,
            Warmed ? "|warm" : string.Empty);

        /// <summary>
        /// 「这一版、这本索引」还算预热过吗。索引一变（又玩了一局、解锁了新管线）就得补一次；
        /// 指纹是 <see cref="IndexStamp.Unknown"/>（老格式）时一律不算。
        /// </summary>
        internal bool IsWarmFor(string version, IndexStamp index) =>
            Warmed
            && string.Equals(Version, version, StringComparison.OrdinalIgnoreCase)
            && Index != IndexStamp.Unknown
            && Index == index;
    }
}
