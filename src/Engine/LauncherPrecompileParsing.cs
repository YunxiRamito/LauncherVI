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

        if (ParseEngineHookProgress(text) is { } engineHookProgress)
            return engineHookProgress;

        var exact = Regex.Match(text, @"(\d+)\s*/\s*(\d+)");
        if (exact.Success && int.TryParse(exact.Groups[2].Value, out int exactTotal) && exactTotal > 0)
        {
            int done = int.TryParse(exact.Groups[1].Value, out int parsedExact) ? parsedExact : 0;
            return (done * 100.0 / exactTotal, $"{done}/{exactTotal}");
        }

        if (ParseSuspectPrecompileSummary(text) is { } suspectSummary)
        {
            string note = $"Suspect 预编译完成：新编译 {suspectSummary.Compiled}，命中缓存 {suspectSummary.SkippedWarm}"
                + (suspectSummary.FaultySkipped > 0 ? $"，跳过异常 {suspectSummary.FaultySkipped}" : string.Empty);
            return (100, note);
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

    /// <summary>
    /// EngineHook 在自带进度窗口被用户取消或中止时，会打印停止行后以退出码 0 结束；
    /// 必须识别并视为未完成，避免误把半成品资产/管线记为「预编译完成」。
    /// </summary>
    internal static bool IsEngineHookCancelled(string text) =>
        text.Contains("cancelled (stopped)", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(text, @"^\s*preparation\s+stopped\b", RegexOptions.IgnoreCase);

    /// <summary>
    /// EngineHook <c>prewarm</c> 四阶段进度解析（按 EngineHook 3.3 实机 stdout 与源码对齐）：
    /// 1) <c>pieces</c>（0–15%）、2) <c>textures</c>（15–65%）、3) <c>shaders</c>（65–85%）、
    /// 4) <c>pipelines</c> / <c>prewarm pipelines:</c>（85–99.5%）。
    /// </summary>
    internal static (double Percent, string Note)? ParseEngineHookProgress(string text, PrecompileText words = default)
    {
        var line = text.AsSpan().TrimStart();
        if (!line.StartsWith("prewarm", StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith("pieces", StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith("textures", StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith("shaders", StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith("pipelines", StringComparison.OrdinalIgnoreCase))
            return null;

        if (Regex.IsMatch(text, @"^\s*prewarm\s+device\s+on\b", RegexOptions.IgnoreCase))
            return (0.5, words.Stage(1, "已初始化 AMD D3D12 设备", "已初始化 AMD D3D12 裝置",
                "AMD D3D12 device ready", "AMD D3D12 デバイスの準備完了"));

        var piecesCompact = Regex.Match(text,
            @"^\s*pieces\s+compacting\s*:\s*([\d,]+)\s*/\s*([\d,]+)\s*MiB\b",
            RegexOptions.IgnoreCase);
        if (piecesCompact.Success
            && TryParseCommaInt(piecesCompact.Groups[1].Value, out int pCompDone)
            && TryParseCommaInt(piecesCompact.Groups[2].Value, out int pCompTotal))
        {
            return (15, words.Stage(1, "整理归档缓存空间", "整理封存檔快取空間", "Compacting archive cache",
                "アーカイブキャッシュの整理中") + $" · {pCompDone} / {pCompTotal} MiB");
        }

        var piecesItem = Regex.Match(text,
            @"^\s*pieces\s+(.+?)\s*\((\d+)\s*/\s*(\d+)\)\s*:\s*([\d,]+)\s*/\s*([\d,]+)\b",
            RegexOptions.IgnoreCase);
        if (piecesItem.Success
            && int.TryParse(piecesItem.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int archIdx)
            && int.TryParse(piecesItem.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int archCount)
            && archCount > 0
            && TryParseCommaInt(piecesItem.Groups[4].Value, out int pieceDone)
            && TryParseCommaInt(piecesItem.Groups[5].Value, out int pieceTotal)
            && pieceTotal > 0)
        {
            double frac = Math.Clamp((Math.Max(0, archIdx - 1) + Math.Clamp((double)pieceDone / pieceTotal, 0, 1)) / archCount, 0, 1);
            double pct = Math.Clamp(frac * 15.0, 0.5, 15.0);
            string archive = piecesItem.Groups[1].Value.Trim();
            return (pct, words.Stage(1, "转换归档", "轉換封存檔", "Converting archive", "アーカイブの変換中")
                + $" · {archive} ({archIdx}/{archCount}) · {pieceDone} / {pieceTotal}");
        }

        var piecesCheck = Regex.Match(text,
            @"^\s*pieces\s+checking\s+(.+?)\s*\((\d+)\s*/\s*(\d+)\)",
            RegexOptions.IgnoreCase);
        if (piecesCheck.Success
            && int.TryParse(piecesCheck.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int checkIdx)
            && int.TryParse(piecesCheck.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int checkCount)
            && checkCount > 0)
        {
            double pct = Math.Clamp(Math.Max(0, checkIdx - 1) * 15.0 / checkCount, 0.5, 14.5);
            return (pct, words.Stage(1, "检查归档", "檢查封存檔", "Checking archive", "アーカイブの確認中")
                + $" · {piecesCheck.Groups[1].Value.Trim()} ({checkIdx}/{checkCount})");
        }

        if (Regex.IsMatch(text, @"^\s*pieces\s+checking\b", RegexOptions.IgnoreCase))
            return (0.5, words.Stage(1, "正在检查游戏归档", "正在檢查遊戲封存檔", "Checking game archives", "ゲームアーカイブの確認中"));

        if (Regex.IsMatch(text, @"^\s*pieces\s+converting\b", RegexOptions.IgnoreCase))
            return (1, words.Stage(1, "正在转换游戏归档", "正在轉換遊戲封存檔", "Converting game archives", "ゲームアーカイブの変換中"));

        if (Regex.IsMatch(text, @"^\s*pieces\s+(?:converted|checked\s*:)", RegexOptions.IgnoreCase))
            return (15, words.Stage(1, "游戏归档已就绪", "遊戲封存檔已就緒", "Game archives ready", "ゲームアーカイブの準備完了"));

        var texturesCompact = Regex.Match(text,
            @"^\s*textures\s+compacting\s*:\s*([\d,]+)\s*/\s*([\d,]+)\s*MiB\b",
            RegexOptions.IgnoreCase);
        if (texturesCompact.Success
            && TryParseCommaInt(texturesCompact.Groups[1].Value, out int tCompDone)
            && TryParseCommaInt(texturesCompact.Groups[2].Value, out int tCompTotal))
        {
            return (65, words.Stage(2, "整理纹理缓存空间", "整理紋理快取空間", "Compacting texture cache",
                "テクスチャキャッシュの整理中") + $" · {tCompDone} / {tCompTotal} MiB");
        }

        var prewarmStoreWalk = Regex.Match(text,
            @"^\s*prewarm\s+store\s+walk\s*:\s*([\d,]+)\s*/\s*([\d,]+)\b",
            RegexOptions.IgnoreCase);
        if (prewarmStoreWalk.Success
            && TryParseCommaInt(prewarmStoreWalk.Groups[1].Value, out int dryDone)
            && TryParseCommaInt(prewarmStoreWalk.Groups[2].Value, out int dryTotal)
            && dryTotal > 0)
        {
            double pct = Math.Clamp(15.0 + Math.Clamp((double)dryDone / dryTotal, 0, 1) * 50.0, 15.0, 65.0);
            return (pct, words.Stage(2, "扫描流式纹理库", "掃描串流紋理庫", "Scanning streamed textures",
                "ストリーミングテクスチャのスキャン中") + $" · {dryDone} / {dryTotal}");
        }

        var texturesItem = Regex.Match(text,
            @"^\s*textures\s+(.+?)\s*:\s*([\d,]+)\s*/\s*([\d,]+)\b",
            RegexOptions.IgnoreCase);
        if (texturesItem.Success
            && TryParseCommaInt(texturesItem.Groups[2].Value, out int texDone)
            && TryParseCommaInt(texturesItem.Groups[3].Value, out int texTotal)
            && texTotal > 0)
        {
            double pct = Math.Clamp(15.0 + Math.Clamp((double)texDone / texTotal, 0, 1) * 50.0, 15.0, 65.0);
            string rawSource = texturesItem.Groups[1].Value.Trim();
            string source = rawSource.ToLowerInvariant() switch
            {
                "store walk" => words.Pick("流式纹理库", "串流紋理庫", "Texture store", "テクスチャストア"),
                "play's list" => words.Pick("运行期列表", "執行階段清單", "Runtime list", "実行時リスト"),
                _ => rawSource,
            };
            return (pct, words.Stage(2, "转换流式纹理", "轉換串流紋理", "Converting streamed textures",
                "ストリーミングテクスチャの変換中") + $" · {source} · {texDone} / {texTotal}");
        }

        if (Regex.IsMatch(text, @"^\s*textures\s+checking\b", RegexOptions.IgnoreCase))
            return (16, words.Stage(2, "正在检查并转换流式纹理", "正在檢查並轉換串流紋理",
                "Checking and converting streamed textures", "ストリーミングテクスチャの確認と変換中"));

        if (Regex.IsMatch(text, @"^\s*textures\s+[\d,]+\s+stores\s+walked\b", RegexOptions.IgnoreCase))
            return (64, words.Stage(2, "流式纹理扫描与转换汇总完成", "串流紋理掃描與轉換彙整完成",
                "Streamed textures scanned and converted", "ストリーミングテクスチャのスキャンと変換が完了"));

        if (Regex.IsMatch(text, @"^\s*textures\s+(?:done\s+in|converted|checked\s*:)", RegexOptions.IgnoreCase))
            return (65, words.Stage(2, "流式纹理已就绪", "串流紋理已就緒", "Streamed textures ready", "ストリーミングテクスチャの準備完了"));

        var shadersItem = Regex.Match(text,
            @"^\s*shaders\s+(.+?)\s*:\s*([\d,]+)\s*/\s*([\d,]+)\b",
            RegexOptions.IgnoreCase);
        if (shadersItem.Success
            && TryParseCommaInt(shadersItem.Groups[2].Value, out int shDone)
            && TryParseCommaInt(shadersItem.Groups[3].Value, out int shTotal)
            && shTotal > 0)
        {
            double pct = Math.Clamp(65.0 + Math.Clamp((double)shDone / shTotal, 0, 1) * 20.0, 65.0, 85.0);
            string pass = shadersItem.Groups[1].Value.Trim();
            return (pct, words.Stage(3, "翻译着色器", "轉譯著色器", "Translating shaders", "シェーダーの変換中")
                + $" · {pass} · {shDone} / {shTotal}");
        }

        if (Regex.IsMatch(text, @"^\s*shaders\s+(?:translating|checking)\b", RegexOptions.IgnoreCase))
            return (66, words.Stage(3, "正在扫描与翻译着色器", "正在掃描與轉譯著色器",
                "Scanning and translating shaders", "シェーダーのスキャンと変換中"));

        if (Regex.IsMatch(text, @"^\s*shaders\s+(?:precompiled|checked\s*:|listed\s+pixel\s+forms\s*:)", RegexOptions.IgnoreCase))
            return (85, words.Stage(3, "着色器已预翻译", "著色器已預先轉譯", "Shader translation complete", "シェーダーの変換完了"));

        var ehPipelines = Regex.Match(text,
            @"^\s*pipelines\s+([\d,]+)\s*/\s*([\d,]+)\b",
            RegexOptions.IgnoreCase);
        if (ehPipelines.Success
            && TryParseCommaInt(ehPipelines.Groups[1].Value, out int pipeDone)
            && TryParseCommaInt(ehPipelines.Groups[2].Value, out int pipeTotal)
            && pipeTotal > 0)
        {
            double pct = Math.Clamp(85.0 + Math.Clamp((double)pipeDone / pipeTotal, 0, 1) * 14.0, 85.0, 99.0);
            return (pct, words.Stage(4, "预热管线", "預熱管線", "Warming up pipelines", "パイプラインの準備中")
                + $" · {pipeDone} / {pipeTotal}");
        }

        var ehPrewarmSummary = Regex.Match(text,
            @"^\s*prewarm\s+pipelines\s*:\s*([\d,]+)\s+listed,\s*([\d,]+)\s+created\b",
            RegexOptions.IgnoreCase);
        if (ehPrewarmSummary.Success
            && TryParseCommaInt(ehPrewarmSummary.Groups[1].Value, out int listed)
            && TryParseCommaInt(ehPrewarmSummary.Groups[2].Value, out int created))
        {
            return (99, words.Stage(4, "管线预热汇总", "管線預熱彙整", "Pipelines created", "作成したパイプライン")
                + $" · {created} / {listed}");
        }

        if (Regex.IsMatch(text, @"^\s*prewarm\s+done\s+in\b", RegexOptions.IgnoreCase))
            return (99.5, words.Stage(4, "资产与管线准备完成", "資源與管線準備完成", "Assets and pipelines ready", "アセットとパイプラインの準備完了"));

        return null;
    }

    private static (int Current, int Total)? ParseEngineHookCounts(string text)
    {
        if (Regex.IsMatch(text, @"^\s*(?:pieces|textures)\s+compacting\s*:", RegexOptions.IgnoreCase))
            return null;

        var pieces = Regex.Match(text, @"^\s*pieces\s+.+?\(\d+\s*/\s*\d+\)\s*:\s*([\d,]+)\s*/\s*([\d,]+)\b", RegexOptions.IgnoreCase);
        if (pieces.Success && TryParseCommaInt(pieces.Groups[1].Value, out int pDone) && TryParseCommaInt(pieces.Groups[2].Value, out int pTotal) && pTotal > 0)
            return (pDone, pTotal);

        var prewarmWalk = Regex.Match(text, @"^\s*prewarm\s+store\s+walk\s*:\s*([\d,]+)\s*/\s*([\d,]+)\b", RegexOptions.IgnoreCase);
        if (prewarmWalk.Success && TryParseCommaInt(prewarmWalk.Groups[1].Value, out int wDone) && TryParseCommaInt(prewarmWalk.Groups[2].Value, out int wTotal) && wTotal > 0)
            return (wDone, wTotal);

        var keyed = Regex.Match(text, @"^\s*(?:textures|shaders)\s+.+?\s*:\s*([\d,]+)\s*/\s*([\d,]+)\b", RegexOptions.IgnoreCase);
        if (keyed.Success && TryParseCommaInt(keyed.Groups[1].Value, out int kDone) && TryParseCommaInt(keyed.Groups[2].Value, out int kTotal) && kTotal > 0)
            return (kDone, kTotal);

        var pipes = Regex.Match(text, @"^\s*pipelines\s+([\d,]+)\s*/\s*([\d,]+)\b", RegexOptions.IgnoreCase);
        if (pipes.Success && TryParseCommaInt(pipes.Groups[1].Value, out int dDone) && TryParseCommaInt(pipes.Groups[2].Value, out int dTotal) && dTotal > 0)
            return (dDone, dTotal);

        return null;
    }

    private static bool TryParseCommaInt(string raw, out int value) =>
        int.TryParse(raw.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out value);

    /// <summary>larp / Suspect 原生 <c>*_PRELOAD=1</c> 或离线预编译完成后的标准退出回执。</summary>
    internal static bool IsLarpPreloadComplete(string text) =>
        text.Contains("pipelines: preload done, leaving", StringComparison.OrdinalIgnoreCase)
        || text.Contains("host pipelines: all made", StringComparison.OrdinalIgnoreCase)
        || ParseSuspectPrecompileSummary(text) is { Compiled: > 0 } or { SkippedWarm: > 0 };

    /// <summary>Suspect 离线 <c>precompile --skip-missing-catalog</c> 首启空跳过回执（不应消耗预热尝试额度）。</summary>
    internal static bool IsMissingCatalogSkip(string text) =>
        text.Contains("precompile: skipped (no created-pipelines.bin", StringComparison.OrdinalIgnoreCase);

    /// <summary>Suspect 离线 <c>precompile</c> 进度行：<c>precompile: 420/12000 compiled, 420 made, 0 faulty, 12.3/s</c>。</summary>
    internal static (int Done, int Total, int Percent)? ParseSuspectPrecompileProgress(string text)
    {
        var match = Regex.Match(text,
            @"\bprecompile:\s*(\d+)\s*/\s*(\d+)\s+compiled\b",
            RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int done)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int total)
            || total <= 0)
            return null;
        int pct = (int)Math.Clamp(Math.Round(done * 100.0 / total), 0, 100);
        return (done, total, pct);
    }

    /// <summary>Suspect 离线 <c>precompile</c> 完成汇总行：<c>precompile: compiled=12000 made=12000 skipped_warm=0 faulty_skipped=0 ...</c>。</summary>
    internal static (int Compiled, int Made, int SkippedWarm, int FaultySkipped)? ParseSuspectPrecompileSummary(string text)
    {
        var match = Regex.Match(text,
            @"\bprecompile:\s*compiled=(\d+)\s+made=(\d+)\s+skipped_warm=(\d+)\s+faulty_skipped=(\d+)\b",
            RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int compiled)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int made)
            || !int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int skippedWarm)
            || !int.TryParse(match.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int faultySkipped))
            return null;
        return (compiled, made, skippedWarm, faultySkipped);
    }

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
        if (ParseSuspectPrecompileProgress(text) is { } suspectProgress)
            return (suspectProgress.Done, suspectProgress.Total, suspectProgress.Percent, null);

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

        if (ParseEngineHookCounts(text) is { } ehCounts)
            return ehCounts;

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
    internal static string DescribeExitFailure(int exitCode, IReadOnlyList<string>? outputLines = null, PrecompileText words = default)
    {
        string dep = unchecked((uint)exitCode) switch
        {
            0xC0000135 => words.Pick("预编译进程缺 DLL 无法启动，请补装该版本的 VC++ / MinGW 运行库。",
                "預編譯程序缺少 DLL，請補裝此版本的 VC++ / MinGW 執行階段。",
                "A required DLL is missing. Install the VC++ or MinGW runtime for this build.",
                "必要な DLL がありません。このバージョン用の VC++ または MinGW ランタイムをインストールしてください。"),
            0xC000007B => words.Pick("预编译进程启动失败（0xC000007B 无效映像），请检查 DLL 的位数并补装运行库。",
                "預編譯程序啟動失敗（0xC000007B 無效映像），請檢查 DLL 的位元數並補裝執行階段。",
                "Invalid image (0xC000007B). Check the DLL architecture and install the required runtime.",
                "無効なイメージです（0xC000007B）。DLL のビット数を確認し、必要なランタイムをインストールしてください。"),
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
            if (outputLines.Any(line => line.Contains("ENGINEHOOK_DATA_DIR", StringComparison.OrdinalIgnoreCase)))
            {
                return words.EngineHookHome;
            }
            if (outputLines.Any(line => line.Contains("data-folder-in-game-folder", StringComparison.OrdinalIgnoreCase)))
            {
                return words.EngineHookOverlap;
            }
            if (outputLines.Any(line =>
                    line.Contains("ags-library-missing", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("amd_ags_x64.dll", StringComparison.OrdinalIgnoreCase)))
            {
                return words.Pick("缺少 amd_ags_x64.dll，请修复 EngineHook 安装或改选 Standard 构建。",
                    "缺少 amd_ags_x64.dll，請修復 EngineHook 安裝或改選 Standard 版本。",
                    "amd_ags_x64.dll is missing. Repair EngineHook or select the Standard build.",
                    "amd_ags_x64.dll がありません。EngineHook を修復するか、Standard ビルドを選択してください。");
            }
            if (outputLines.Any(line =>
                    line.Contains("ags-device-not-amd", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("standard-device-not-amd", StringComparison.OrdinalIgnoreCase)))
            {
                return words.Pick("EngineHook 3.3 不支持当前显卡，请选择受支持的 AMD 显卡。",
                    "EngineHook 3.3 不支援目前的顯示卡，請選擇支援的 AMD 顯示卡。",
                    "EngineHook 3.3 requires a supported AMD graphics card.",
                    "EngineHook 3.3 には対応する AMD グラフィックカードが必要です。");
            }
            if (outputLines.Any(line => line.Contains("gpu-upload-required", StringComparison.OrdinalIgnoreCase)))
            {
                return words.Pick("显卡或驱动不支持 D3D12 GPU Upload Heaps，请开启 Resizable BAR 或 Smart Access Memory 并更新 AMD 驱动。",
                    "顯示卡或驅動程式不支援 D3D12 GPU Upload Heaps，請開啟 Resizable BAR 或 Smart Access Memory 並更新 AMD 驅動程式。",
                    "D3D12 GPU Upload Heaps are unavailable. Enable Resizable BAR or Smart Access Memory and update the AMD driver.",
                    "D3D12 GPU Upload Heaps を利用できません。Resizable BAR または Smart Access Memory を有効にし、AMD ドライバーを更新してください。");
            }
            if (outputLines.Any(line => line.Contains("prewarm-driver-cache-new", StringComparison.OrdinalIgnoreCase)))
            {
                return words.Pick("显卡驱动着色器缓存刚初始化完成，请重新执行一次预编译以完成管线预热。",
                    "顯示卡驅動程式的著色器快取剛初始化完成，請再次執行預編譯以完成管線預熱。",
                    "The graphics driver just initialized its shader cache. Run precompilation again to finish warming up the pipelines.",
                    "グラフィックドライバーのシェーダーキャッシュを初期化しました。もう一度事前コンパイルを実行してください。");
            }
            if (outputLines.Any(line => line.Contains("driver-cache-over-index", StringComparison.OrdinalIgnoreCase)))
            {
                return words.Pick("显卡驱动的管线缓存超过单文件上限，本次管线预热未完成。",
                    "顯示卡驅動程式的管線快取超過單一檔案上限，本次管線預熱未完成。",
                    "The driver pipeline cache exceeds the single-file limit. Pipeline warm-up did not finish.",
                    "ドライバーのパイプラインキャッシュがファイルサイズの上限を超えたため、準備が完了しませんでした。")
                    + " (driver-cache-over-index)";
            }
            if (outputLines.Any(line =>
                    line.Contains("no space left", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("not enough space", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("not enough disk space", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("disk full", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("os error 112", StringComparison.OrdinalIgnoreCase)))
            {
                return words.EngineHookSpace;
            }
            if (outputLines.Any(line => line.Contains("STRICT STOP", StringComparison.OrdinalIgnoreCase)))
            {
                return words.Pick("EngineHook 无法继续准备，请查看日志中的 STRICT STOP 原因。",
                    "EngineHook 無法繼續準備，請查看記錄中的 STRICT STOP 原因。",
                    "EngineHook stopped preparation. Check the STRICT STOP entry in the log.",
                    "EngineHook の準備が停止しました。ログの STRICT STOP を確認してください。");
            }
        }
        return string.Empty;
    }

    private static double Ramp(int count, double scale) => 1 - Math.Exp(-count / scale);
}
