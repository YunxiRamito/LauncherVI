using System.Globalization;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// 端口输出的解析：把一行回执翻译成进度百分比、计数、管线状态。
/// <para>
/// 这里全是纯函数（只依赖正则和数字），刻意从 <c>LauncherPrecompile</c> 里分出来：
/// 进程编排那半边要起进程、挂作业、看退出码，没法在测试里跑；这一半可以单独编译、单独钉死。
/// 管线那条回执（<c>1,400 of 74,416 pipelines (1 %)</c>）当初就是因为解析顺序不会被执行到
/// 而一直不更新，回归检查在 tests/precompile-progress。
/// </para>
/// </summary>
internal static class LauncherPrecompileParsing
{
    /// <summary>
    /// Translate one line of a port's output into a percentage.
    /// Each family reports differently and only some lines carry a total, so
    /// unrecognised lines return null and the caller keeps the bar alive with a
    /// slow time ramp instead of inventing precision.
    /// </summary>
    internal static (double Percent, string Note)? ParseProgress(string text)
    {
        var bytesPercent = Regex.Match(text, @"\(\s*\d+(?:\.\d+)?\s*%\s*,\s*(\d+(?:\.\d+)?)\s*%\s*of\s+bytes\s*\)",
            RegexOptions.IgnoreCase);
        var fileOf = Regex.Match(text, @"file\s+(\d+)\s+of\s+(\d+)", RegexOptions.IgnoreCase);
        if (fileOf.Success && int.TryParse(fileOf.Groups[2].Value, out int totalFiles) && totalFiles > 0)
        {
            int done = int.TryParse(fileOf.Groups[1].Value, out int parsedDone) ? parsedDone : 0;
            if (bytesPercent.Success &&
                double.TryParse(bytesPercent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double byBytes))
                return (byBytes, $"文件 {done}/{totalFiles}（按字节 {Math.Round(byBytes)}%）");
            double percent = done * 100.0 / totalFiles;
            return (percent, $"文件 {done}/{totalFiles}（{Math.Round(percent)}%）");
        }

        var vodkaScan = Regex.Match(text,
            @"containers\s+scanning\s+for\s+shaders\s*\(\s*files\s+scanned:\s*(\d+)\s*,\s*unique\s+shaders:\s*(\d+)\s*,\s*processed:\s*(\d+)\s*\)",
            RegexOptions.IgnoreCase);
        if (vodkaScan.Success
            && int.TryParse(vodkaScan.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int scannedFiles)
            && int.TryParse(vodkaScan.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int uniqueShaders)
            && int.TryParse(vodkaScan.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int processedShaders))
        {
            if (processedShaders > 0 && uniqueShaders > 0)
            {
                double pct = Math.Min(85, Ramp(processedShaders, 9000) * 85);
                return (pct, $"正在扫描并编译着色器 ({processedShaders} / {uniqueShaders}，已扫 {scannedFiles} 个文件)");
            }
            if (uniqueShaders > 0)
            {
                double pct = Math.Min(15, Ramp(uniqueShaders, 9000) * 15);
                return (pct, $"正在扫描着色器（已发现 {uniqueShaders} 个，已扫 {scannedFiles} 个文件）");
            }
            if (scannedFiles > 0)
                return (Math.Min(5, scannedFiles * 0.5), $"正在扫描游戏文件（已扫 {scannedFiles} 个）");
            return (2, "正在扫描着色器容器");
        }

        if (Regex.IsMatch(text, @"^\s*containers\s+scanning\s+for\s+shaders\s*$", RegexOptions.IgnoreCase))
            return (2, "正在扫描着色器容器");

        var vodkaProgress = Regex.Match(text, @"\bPROGRESS\s+(\d+)\s*/\s*(\d+)\b", RegexOptions.IgnoreCase);
        if (vodkaProgress.Success)
        {
            if (int.TryParse(vodkaProgress.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int progressTotal)
                && progressTotal > 0
                && int.TryParse(vodkaProgress.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int progressDone))
            {
                double pct = Math.Clamp(progressDone * 100.0 / progressTotal, 0, 100);
                return (pct, $"正在编译着色器 ({progressDone} / {progressTotal}，{Math.Round(pct)}%)");
            }
            return null;
        }

        if (ParseVodkaPrepared(text) is { } vodkaPrepared)
        {
            string note = vodkaPrepared.HasBreakdown
                ? $"预编译完成：{vodkaPrepared.Done}/{vodkaPrepared.Total} 着色器（缓存 {vodkaPrepared.Cached}，新译 {vodkaPrepared.Translated}，校验管线 {vodkaPrepared.Pipelines}）"
                : $"预编译完成：{vodkaPrepared.Done}/{vodkaPrepared.Total} 着色器";
            return (100, note);
        }

        var vodkaPrograms = Regex.Match(text, @"\bprograms\s+(\d+)\s+translated\s+of\s+(\d+)\b", RegexOptions.IgnoreCase);
        if (vodkaPrograms.Success
            && int.TryParse(vodkaPrograms.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int programTotal)
            && programTotal > 0
            && int.TryParse(vodkaPrograms.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int programDone))
        {
            double pct = Math.Clamp(programDone * 100.0 / programTotal, 0, 100);
            return (pct, $"正在编译着色器 ({programDone} / {programTotal}，{Math.Round(pct)}%)");
        }

        var translated = Regex.Match(text, @"(\d+)\s+translated", RegexOptions.IgnoreCase);
        var containers = Regex.Match(text, @"(\d+)\s+of\s+(\d+)\s+containers", RegexOptions.IgnoreCase);
        if (translated.Success || containers.Success)
        {
            int count = translated.Success && int.TryParse(translated.Groups[1].Value, out int parsed) ? parsed : 0;
            if (count > 0)
                return (Ramp(count, 9000) * 100, $"已翻译 {count} 个容器");
            if (containers.Success && int.TryParse(containers.Groups[2].Value, out int totalContainers) && totalContainers > 0)
            {
                int doneContainers = int.TryParse(containers.Groups[1].Value, out int parsedContainers) ? parsedContainers : 0;
                return (Math.Min(5, doneContainers * 5.0 / totalContainers), $"容器 {doneContainers}/{totalContainers}");
            }
        }

        var cached = Regex.Match(text, @"(\d+)\s+shaders in the cache", RegexOptions.IgnoreCase);
        if (cached.Success && int.TryParse(cached.Groups[1].Value, out int cachedCount))
            return (Ramp(cachedCount, 9000) * 100, $"{cachedCount} 个着色器已入缓存");

        var warmUp = Regex.Match(text, @"(\d+)\s+shaders so far", RegexOptions.IgnoreCase);
        if (warmUp.Success && int.TryParse(warmUp.Groups[1].Value, out int warmCount))
            return (Ramp(warmCount, 18000) * 100, $"{warmCount} 个着色器");

        var step = Regex.Match(text, @"prepare step\s+(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase);
        if (step.Success && int.TryParse(step.Groups[2].Value, out int stepTotal) && stepTotal > 0)
        {
            int index = int.TryParse(step.Groups[1].Value, out int parsedStep) ? parsedStep - 1 : 0;
            return (index * 100.0 / stepTotal, $"阶段 {index + 1}/{stepTotal}");
        }

        var exact = Regex.Match(text, @"(\d+)\s*/\s*(\d+)");
        if (exact.Success && int.TryParse(exact.Groups[2].Value, out int exactTotal) && exactTotal > 0)
        {
            int done = int.TryParse(exact.Groups[1].Value, out int parsedExact) ? parsedExact : 0;
            return (done * 100.0 / exactTotal, $"{done}/{exactTotal}");
        }

        if (IsLarpPreloadComplete(text))
            return (100, "管线预热完成");

        if (text.Contains("pipeline warm manifest: loaded", StringComparison.OrdinalIgnoreCase))
            return (10, "已加载管线预热清单");

        if (text.Contains("creations in earlier runs are queued", StringComparison.OrdinalIgnoreCase))
            return (15, "已排入待预热管线");

        if (text.Contains("host pipeline workers: started", StringComparison.OrdinalIgnoreCase))
            return (20, "正在预热管线");

        if (text.Contains("pipeline warm manifest: saved", StringComparison.OrdinalIgnoreCase))
            return (98, "正在保存管线预热清单");

        return null;
    }

    /// <summary>larp 原生 <c>LARP_PRELOAD=1</c> 完成后的标准退出回执。</summary>
    internal static bool IsLarpPreloadComplete(string text) =>
        text.Contains("pipelines: preload done, leaving", StringComparison.OrdinalIgnoreCase)
        || text.Contains("host pipelines: all made", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// larp 运行期每 5 秒打印一次待编译管线余量：<c>dropped per frame: 0 without a host pipeline (58816 being made)</c>。
    /// 返回剩余条数，调用方结合本轮峰值即可换算出「已完成 / 总计」与百分比。
    /// </summary>
    internal static int? ParseLarpBeingMade(string text)
    {
        var match = Regex.Match(text, @"\(\s*([\d,]+)\s+being\s+made\s*\)", RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;
        return int.TryParse(match.Groups[1].Value.Replace(",", string.Empty), NumberStyles.None,
            CultureInfo.InvariantCulture, out int remaining)
            ? remaining
            : null;
    }

    /// <summary>
    /// larp 启动入队回执：<c>creations in earlier runs are queued listed=5517 queued=1200 ...</c>。
    /// </summary>
    internal static (int Listed, int Queued)? ParseLarpQueued(string text)
    {
        var match = Regex.Match(text, @"\blisted=(\d+)\s+queued=(\d+)\b", RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;
        if (int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int listed)
            && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int queued))
            return (listed, queued);
        return null;
    }

    /// <summary>Asymptotic curve: keeps the bar moving without ever claiming completion.</summary>
    /// <summary>
    /// 管线阶段的回执：`1,400 of 74,416 pipelines (1 %) about 85 min left`。
    /// 着色器翻译完才轮到这段，而且总量是几万，必须单独解析，否则界面会停在着色器计数上。
    /// </summary>
    internal static (int Done, int Total, int Percent, int? MinutesLeft)? ParsePipelines(string text)
    {
        // 目前见过两种形状：
        //   1) `1,400 of 74,416 pipelines (1 %) about 85 min left`   ← 老回执，带 pipelines 字样和剩余分钟
        //   2) `200 of 56940, 28 s`                                  ← Darner 现在打的是这种，
        //      没有 "pipelines" 字样，尾部是逗号 + 秒数。那个秒数含义没法确认（可能是这一批的耗时），
        //      所以只拿它认计数、算百分比，不去对外声称"还剩多久"。
        var match = Regex.Match(text, @"([\d,]+)\s+of\s+([\d,]+)\s+pipelines", RegexOptions.IgnoreCase);
        bool shortForm = false;
        if (!match.Success)
        {
            match = Regex.Match(text, @"([\d,]+)\s+of\s+([\d,]+)\s*,\s*\d+(?:\.\d+)?\s*(?:s|secs?|seconds?)\b",
                RegexOptions.IgnoreCase);
            shortForm = true;
        }

        if (!match.Success)
            return null;

        int done = Digits(match.Groups[1].Value);
        int total = Digits(match.Groups[2].Value);
        if (total <= 0)
            return null;

        var percent = Regex.Match(text, @"\((\d+)\s*%\)");
        int percentValue = percent.Success && int.TryParse(percent.Groups[1].Value, out int parsed)
            ? parsed
            : (int)Math.Round(done * 100.0 / total);
        int? minutesLeft = null;
        if (!shortForm)
        {
            var left = Regex.Match(text, @"about\s+(\d+)\s*min", RegexOptions.IgnoreCase);
            if (left.Success && int.TryParse(left.Groups[1].Value, out int minutes))
                minutesLeft = minutes;
        }

        return (done, total, Math.Clamp(percentValue, 0, 100), minutesLeft);

        static int Digits(string value) =>
            int.TryParse(value.Replace(",", string.Empty), out int number) ? number : 0;
    }
    /// <summary>回执行里的 "N shaders in the cache" —— 着色器计数，界面拿它当主进度显示。</summary>
    internal static int? ParseShaderCount(string text)
    {
        var match = Regex.Match(text, @"(\d+)\s+shaders in the cache", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out int count) ? count : null;
    }

    /// <summary>
    /// VODKA <c>prepare-shaders</c> 完成汇总行：
    /// <c>prepared     18400/18420 shaders (1200 cached, 17200 newly translated, 480 pipelines, 20 skipped)</c>。
    /// <c>0/0</c> 返回 null，避免空扫描被误当成预编译完成。
    /// </summary>
    internal static (int Done, int Total, int Cached, int Translated, int Pipelines, int Skipped, bool HasBreakdown)?
        ParseVodkaPrepared(string text)
    {
        var match = Regex.Match(text,
            @"\bprepared\s+(\d+)\s*/\s*(\d+)\s+shaders(?:\s*\(\s*(\d+)\s+cached\s*,\s*(\d+)\s+newly\s+translated\s*,\s*(\d+)\s+pipelines\s*,\s*(\d+)\s+skipped\s*\))?",
            RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int done)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int total)
            || total <= 0)
            return null;

        int cached = 0, newlyTranslated = 0, pipelines = 0, skipped = 0;
        bool hasBreakdown = match.Groups[3].Success
            && int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out cached)
            && int.TryParse(match.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out newlyTranslated)
            && int.TryParse(match.Groups[5].Value, NumberStyles.None, CultureInfo.InvariantCulture, out pipelines)
            && int.TryParse(match.Groups[6].Value, NumberStyles.None, CultureInfo.InvariantCulture, out skipped);
        if (!hasBreakdown)
            return (done, total, 0, 0, 0, 0, false);

        return (done, total, cached, newlyTranslated, pipelines, skipped, true);
    }

    /// <summary>回执行里的计数（文件 12 / 345、容器 3 / 40、VODKA PROGRESS 64/18420…），给界面显示 "(12 / 345)"。</summary>
    internal static (int Current, int Total)? ParseCounts(string text)
    {
        var vodkaScan = Regex.Match(text,
            @"containers\s+scanning\s+for\s+shaders\s*\(\s*files\s+scanned:\s*\d+\s*,\s*unique\s+shaders:\s*(\d+)\s*,\s*processed:\s*(\d+)\s*\)",
            RegexOptions.IgnoreCase);
        if (vodkaScan.Success
            && int.TryParse(vodkaScan.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int scanUnique)
            && scanUnique > 0
            && int.TryParse(vodkaScan.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int scanProcessed))
            return (scanProcessed, scanUnique);

        var vodkaProgress = Regex.Match(text, @"\bPROGRESS\s+(\d+)\s*/\s*(\d+)\b", RegexOptions.IgnoreCase);
        if (vodkaProgress.Success)
        {
            if (int.TryParse(vodkaProgress.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int progressTotal)
                && progressTotal > 0
                && int.TryParse(vodkaProgress.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int progressDone))
                return (progressDone, progressTotal);
            return null;
        }

        if (ParseVodkaPrepared(text) is { } vodkaPrepared)
            return (vodkaPrepared.Done, vodkaPrepared.Total);

        var vodkaPrograms = Regex.Match(text, @"\bprograms\s+(\d+)\s+translated\s+of\s+(\d+)\b", RegexOptions.IgnoreCase);
        if (vodkaPrograms.Success
            && int.TryParse(vodkaPrograms.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int programTotal)
            && programTotal > 0
            && int.TryParse(vodkaPrograms.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int programDone))
            return (programDone, programTotal);

        var fileOf = Regex.Match(text, @"file\s+(\d+)\s+of\s+(\d+)", RegexOptions.IgnoreCase);
        if (fileOf.Success && int.TryParse(fileOf.Groups[2].Value, out int totalFiles) && totalFiles > 0)
        {
            int doneFiles = int.TryParse(fileOf.Groups[1].Value, out int parsedFiles) ? parsedFiles : 0;
            return (doneFiles, totalFiles);
        }

        var containers = Regex.Match(text, @"(\d+)\s+of\s+(\d+)\s+containers", RegexOptions.IgnoreCase);
        if (containers.Success && int.TryParse(containers.Groups[2].Value, out int totalContainers) && totalContainers > 0)
        {
            int doneContainers = int.TryParse(containers.Groups[1].Value, out int parsedContainers) ? parsedContainers : 0;
            return (doneContainers, totalContainers);
        }

        var translated = Regex.Match(text, @"(\d+)\s+translated", RegexOptions.IgnoreCase);
        if (translated.Success && int.TryParse(translated.Groups[1].Value, out int count) && count > 0)
            return (count, 0);

        return null;
    }

    /// <summary>
    /// 结合退出码与错误输出，把常见预编译退出原因翻译成可读的中文提示。
    /// 涵盖缺运行库（0xC0000135）、位数不匹配（0xC000007B）以及缺少已记录管线清单（no recorded pipeline catalog）。
    /// </summary>
    internal static string DescribeExitFailure(int exitCode, IReadOnlyList<string>? outputLines = null)
    {
        string dep = unchecked((uint)exitCode) switch
        {
            0xC0000135 => "预编译进程缺 DLL 无法启动，通常是缺 VC++ / MinGW 运行库；请补装该版本的可选文件",
            0xC000007B => "预编译进程启动失败（0xC000007B 无效映像）：位数不匹配或缺 DLL，"
                          + "通常是缺 VC++ / MinGW 运行库；请确认位数一致并补装该版本的可选文件",
            _ => string.Empty,
        };
        if (dep.Length > 0)
            return dep;
        if (exitCode == 1 && outputLines is not null
            && outputLines.Any(line => line.Contains("no recorded pipeline catalog", StringComparison.OrdinalIgnoreCase)))
        {
            return "这个端口要先正常进一次游戏以收集管线清单，才能预编译";
        }
        if (outputLines is not null)
        {
            if (outputLines.Any(line =>
                    (line.Contains("--prepare-mode", StringComparison.OrdinalIgnoreCase)
                     && line.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase))
                    || (line.Contains("prepare-shaders", StringComparison.OrdinalIgnoreCase)
                        && (line.Contains("unrecognized subcommand", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("unknown command", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase)))))
            {
                return "当前版本的 VODKA 不支持该预编译参数（prepare-shaders --prepare-mode），请升级至 VODKA 0.7.0 或更新版本";
            }
            if (outputLines.Any(line =>
                    line.Contains("no replacement shaders", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("replacement shaders' folder", StringComparison.OrdinalIgnoreCase)))
            {
                return "缺少 shader-replace 着色器替换目录，请先在可选组件中安装该版本的着色器替换文件";
            }
            if (outputLines.Any(line => line.Contains("LARP_GAME_DIR is not set", StringComparison.OrdinalIgnoreCase)))
            {
                return "未找到游戏目录（LARP_GAME_DIR），请先在「设置 → 游戏目录」中指定游戏路径";
            }
        }
        return string.Empty;
    }

    private static double Ramp(int count, double scale) => 1 - Math.Exp(-count / scale);
}
