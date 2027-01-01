using LauncherVI.Engine;
using System.Diagnostics;

if (args is ["--enginehook-stop"])
{
    Console.WriteLine("textures store walk: 100 / 200");
    Console.Error.WriteLine("INFO [boot] settings: 99 / 100");
    Console.WriteLine("preparation stopped; the next launch resumes where it left off");
    Console.WriteLine("prewarm done in 1.0 s");
    return 0;
}

if (args is ["--dual-output"])
{
    for (int i = 0; i < 128; i++)
    {
        Console.Out.WriteLine($"out {i}");
        Console.Error.WriteLine($"err {i}");
    }
    return 17;
}

if (args is ["--slow-compiler"])
{
    Console.WriteLine("compiling");
    Console.WriteLine("late progress");
    await Task.Delay(TimeSpan.FromMinutes(1));
    return 0;
}

// 「管线预热不更新进度」的回归检查。
// 关键事实：管线回执 `1,400 of 74,416 pipelines (1 %) about 85 min left` 在 ParseProgress 里
// 匹配不到任何形状（返回 null）。所以只要解析逻辑把管线判断挂在 ParseProgress 成功之后，
// 这条线就永远走不到 —— 这正是之前那个 bug。这里把两个函数的行为钉死。
int failures = 0;

void Check(string name, bool ok, string detail)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}");
    if (!ok)
        failures++;
}

foreach (bool cancelJob in new[] { false, true })
{
    using var invalid = new Process();
    var job = new LauncherJob("precompile", "cancel");
    if (cancelJob) job.Cancel();
    bool cancelled = false;
    try
    {
        await LauncherPrecompile.RunProcessAsync(job, invalid, _ => { }, new CancellationToken(canceled: !cancelJob));
    }
    catch (OperationCanceledException) { cancelled = true; }
    catch (InvalidOperationException) { } // Start 被调用后才会检查空文件名
    Check("取消后不会再尝试创建预编译进程", cancelled, $"cancelJob={cancelJob}, cancelled={cancelled}");
}

string exe = Environment.ProcessPath!;
string[] probeArgs = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
    ? [typeof(Program).Assembly.Location, "--dual-output"] : ["--dual-output"];
string[] stopArgs = [.. probeArgs[..^1], "--enginehook-stop"];
using (var child = new Process { StartInfo = LauncherProcess.StartInfo(exe, stopArgs) })
using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
{
    var stream = new EngineHookProgress();
    var receipts = new List<double>();
    await LauncherPrecompile.RunProcessAsync(new LauncherJob("precompile", "EngineHook"), child, line =>
    {
        if (line is not null && stream.Read(line) is { } stage) receipts.Add(stage.Percent);
    }, budget.Token);
    Check("EngineHook 窗口中止优先于退出码 0 和迟到的完成行",
        stream.Cancelled && child.ExitCode == 0 && receipts is [40], $"exit={child.ExitCode}, stages={receipts.Count}");
}

using (var child = new Process { StartInfo = LauncherProcess.StartInfo(exe, probeArgs) })
using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
{
    int active = 0, overlap = 0, lines = 0;
    await LauncherPrecompile.RunProcessAsync(new LauncherJob("precompile", "dual"), child, line =>
    {
        if (line is null) return;
        if (Interlocked.Increment(ref active) > 1) Interlocked.Increment(ref overlap);
        Thread.SpinWait(2000);
        Interlocked.Increment(ref lines);
        Interlocked.Decrement(ref active);
    }, budget.Token);
    Check("预编译双流回调串行且早退前读完所有输出", lines == 256 && overlap == 0 && child.ExitCode == 17,
        $"lines={lines}, overlap={overlap}, exit={child.ExitCode}");
}

using (var child = new Process { StartInfo = LauncherProcess.StartInfo(exe, probeArgs) })
using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
{
    int lines = 0;
    bool cancelled = false;
    try
    {
        await LauncherPrecompile.RunProcessAsync(new LauncherJob("precompile", "stop"), child, _ =>
        {
            Interlocked.Increment(ref lines);
            stop.Cancel();
        }, stop.Token);
    }
    catch (OperationCanceledException) { cancelled = true; }
    Check("中途取消后不再报告进度且不误报成功", cancelled && lines == 1 && child.WaitForExit(5000),
        $"lines={lines}, cancelled={cancelled}");
}

string[] slowArgs = [.. probeArgs[..^1], "--slow-compiler"];
using (var child = new Process { StartInfo = LauncherProcess.StartInfo(exe, slowArgs) })
using (var skip = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
{
    var launch = new LauncherJob("launch", "skip-precompile");
    var received = new List<string?>();
    bool cancelled = false;
    try
    {
        await LauncherPrecompile.RunProcessAsync(launch, child, line =>
        {
            received.Add(line);
            skip.Cancel();
        }, skip.Token);
    }
    catch (OperationCanceledException) when (skip.IsCancellationRequested) { cancelled = true; }
    // No extra wait here: the game may start writing to this cache as soon as the call returns.
    bool exited = child.HasExited;
    Check("跳过耗时预编译时，返回前进程已退出，启动任务仍有效且没有迟到进度",
        cancelled && exited && launch.IsRunning && !launch.Token.IsCancellationRequested && received is ["compiling"],
        $"cancelled={cancelled}, exited={exited}, launch={launch.State}, lines={received.Count}");
    if (!exited) LauncherJob.KillTree(child);
    launch.Finish();
}

string[] pipelineLines =
[
    "1,400 of 74,416 pipelines (1 %) about 85 min left",
    "74,416 of 74,416 pipelines (100 %)",
    // Darner 现在实际打的是这种，没有 pipelines 字样：
    "200 of 56940, 28 s",
];

foreach (string line in pipelineLines)
{
    var pipelines = LauncherPrecompileParsing.ParsePipelines(line);
    var progress = LauncherPrecompileParsing.ParseProgress(line);
    Check($"ParsePipelines 认得「{line}」", pipelines is not null,
        pipelines is null ? "返回 null（不该）" : $"done={pipelines.Value.Done} total={pipelines.Value.Total} percent={pipelines.Value.Percent}");
    Check($"ParseProgress 对它返回 null（这就是当初漏判的原因）", progress is null,
        progress is null ? "null，符合预期" : $"返回了 {progress}");
}

// 管线百分比是按 done/total 算的，且能带出「约剩几分钟」。
var withEta = LauncherPrecompileParsing.ParsePipelines("1,400 of 74,416 pipelines (1 %) about 85 min left");
Check("百分位按 done/total 兜底", withEta?.Percent == 1, $"percent={withEta?.Percent}");
Check("能解析出剩余分钟", withEta?.MinutesLeft == 85, $"minutesLeft={withEta?.MinutesLeft}");

// 反过来：着色器那几行不能被子串误判成管线。
foreach (string line in new[] { "file 12 of 345", "1200 shaders in the cache", "(3.2 %, 41.5% of bytes)" })
    Check($"「{line}」不会被当成管线", LauncherPrecompileParsing.ParsePipelines(line) is null, "null");

// Darner 真实输出里的几行，都不能被误判成管线。
foreach (string line in new[]
         {
             "2026-12-03T19:00:11.271904Z  INFO darner_gpu::pipeline: shader translated stage=\"pixel\" hash=8e6c9b77f9abc76f user_data=0 samplers=0 ms=1",
             "2026-12-03T19:00:11.528141Z  WARN darner_gpu::pipeline: shader does not translate; its pipelines' draws are dropped stage=\"compute\" hash=780546beec578f2c error=converter shader.dxil v1: GFX10 code at 0x0: no wave32 lowering for this wave64 program is not supported ms=185",
         })
{
    Check("Darner 的 shader 行不被当成管线", LauncherPrecompileParsing.ParsePipelines(line) is null, "null");
}

// 短形状要能算出百分比（200/56940 取整是 0），而且不去声称剩余时间。
var shortForm = LauncherPrecompileParsing.ParsePipelines("200 of 56940, 28 s");
Check("短形状认得计数", shortForm?.Done == 200 && shortForm?.Total == 56940,
    $"done={shortForm?.Done} total={shortForm?.Total}");
Check("短形状百分比由计数算出", shortForm?.Percent == 0, $"percent={shortForm?.Percent}");
Check("短形状不谎报剩余时间", shortForm?.MinutesLeft is null, $"minutesLeft={shortForm?.MinutesLeft}");

var doneShort = LauncherPrecompileParsing.ParsePipelines("56940 of 56940, 0 s");
Check("短形状跑完是 100%", doneShort?.Percent == 100, $"percent={doneShort?.Percent}");

// larp 原生 LARP_PRELOAD=1 的完成回执与阶段行
Check("larp preload 完成回执可识别",
    LauncherPrecompileParsing.IsLarpPreloadComplete("2026-12-08T10:00:00Z INFO larp_gpu: pipelines: preload done, leaving"),
    "preload done, leaving");
Check("larp host pipelines 完成回执可识别",
    LauncherPrecompileParsing.IsLarpPreloadComplete("host pipelines: all made"),
    "host pipelines: all made");
var larpDoneProgress = LauncherPrecompileParsing.ParseProgress("pipelines: preload done, leaving");
Check("larp 完成回执映射为 100%", larpDoneProgress is { Percent: 100 }, $"percent={larpDoneProgress?.Percent}");
var larpWorkers = LauncherPrecompileParsing.ParseProgress("host pipeline workers: started");
Check("larp worker 启动行映射为有效阶段进度", larpWorkers is { Percent: > 0 and < 100 }, $"percent={larpWorkers?.Percent}");

// larp 实机运行日志：每 5 秒上报一次待编译余量与启动入队数
var larpBeingMade = LauncherPrecompileParsing.ParseLarpBeingMade(
    "2026-12-08T11:23:56.903391Z  INFO larp_gpu::host: 30.0 fps, 33.3 ms/frame (0.4 ms preparing), 19 draws/frame; dropped per frame: 0 without a host pipeline (58816 being made), 0 indirect executions; the card about 17% busy");
Check("larp 实机 (58816 being made) 可解析出余量", larpBeingMade == 58816, $"remaining={larpBeingMade}");
var larpBeingMadeZero = LauncherPrecompileParsing.ParseLarpBeingMade("dropped per frame: 0 without a host pipeline (0 being made)");
Check("larp (0 being made) 解析为 0", larpBeingMadeZero == 0, $"remaining={larpBeingMadeZero}");
var larpQueued = LauncherPrecompileParsing.ParseLarpQueued(
    "2026-12-08T11:23:04.699271Z  INFO larp_gpu::pipeline::make: pipelines: those of the title's creations in earlier runs are queued listed=5517 queued=1200 quad_mask_variants=0");
Check("larp listed/queued 行可解析", larpQueued is { Listed: 5517, Queued: 1200 }, $"queued={larpQueued}");

// 预编译退出码与典型报错人话翻译
Check("0xC0000135 翻译为缺运行库提示",
    LauncherPrecompileParsing.DescribeExitFailure(unchecked((int)0xC0000135)).Contains("缺 DLL"),
    "0xC0000135");
Check("0xC000007B 翻译为无效映像提示",
    LauncherPrecompileParsing.DescribeExitFailure(unchecked((int)0xC000007B)).Contains("0xC000007B"),
    "0xC000007B");
Check("exit 1 + no recorded pipeline catalog 翻译为先正常进一次游戏",
    LauncherPrecompileParsing.DescribeExitFailure(1, ["Error: no recorded pipeline catalog; launch the title once"]).Contains("先正常进一次游戏"),
    "no recorded pipeline catalog");
Check("其他 exit 1 返回空提示",
    LauncherPrecompileParsing.DescribeExitFailure(1, ["other error"]).Length == 0,
    "empty");

// VODKA prepare-shaders --prepare-mode balanced 全阶段日志与计数匹配
var vodkaScanStart = LauncherPrecompileParsing.ParseProgress("containers   scanning for shaders");
Check("VODKA 扫描起始行可识别", vodkaScanStart is { Percent: > 0 and < 10 }, $"got={vodkaScanStart}");
Check("VODKA 扫描起始行不被误判为管线", LauncherPrecompileParsing.ParsePipelines("containers   scanning for shaders") is null, "null");

string vodkaScanLine = "containers   scanning for shaders (files scanned: 12, unique shaders: 3450, processed: 128)";
var vodkaScanProgress = LauncherPrecompileParsing.ParseProgress(vodkaScanLine);
var vodkaScanCounts = LauncherPrecompileParsing.ParseCounts(vodkaScanLine);
Check("VODKA 扫描进度行解析出百分比与中文提示",
    vodkaScanProgress is { Percent: > 0 and < 85 } && vodkaScanProgress.Value.Note.Contains("128 / 3450"),
    $"got={vodkaScanProgress}");
Check("VODKA 扫描进度行解析出 (processed, unique) 供主界面显示",
    vodkaScanCounts is { Current: 128, Total: 3450 },
    $"counts={vodkaScanCounts}");
Check("VODKA 扫描进度行不被误判为管线", LauncherPrecompileParsing.ParsePipelines(vodkaScanLine) is null, "null");

string vodkaProgressLine = "PROGRESS 4096/18420";
var vodkaProgress = LauncherPrecompileParsing.ParseProgress(vodkaProgressLine);
var vodkaProgressCounts = LauncherPrecompileParsing.ParseCounts(vodkaProgressLine);
Check("VODKA PROGRESS 行解析出准确百分比",
    vodkaProgress is { Percent: > 22 and < 23 } && vodkaProgress.Value.Note.Contains("4096 / 18420"),
    $"got={vodkaProgress}");
Check("VODKA PROGRESS 行解析出计数供主界面 launchShaderFormat 显示",
    vodkaProgressCounts is { Current: 4096, Total: 18420 },
    $"counts={vodkaProgressCounts}");
Check("VODKA PROGRESS 带后缀标签也能解析",
    LauncherPrecompileParsing.ParseCounts("PROGRESS 4/12 compiling") is { Current: 4, Total: 12 },
    "PROGRESS 4/12 compiling");
Check("VODKA PROGRESS 0/0 返回 null",
    LauncherPrecompileParsing.ParseProgress("PROGRESS 0/0") is null
    && LauncherPrecompileParsing.ParseCounts("PROGRESS 0/0") is null,
    "0/0 -> null");

string vodkaPreparedLine = "prepared     18400/18420 shaders (1200 cached, 17200 newly translated, 480 pipelines, 20 skipped)";
var vodkaPrepared = LauncherPrecompileParsing.ParseVodkaPrepared(vodkaPreparedLine);
var vodkaPreparedProgress = LauncherPrecompileParsing.ParseProgress(vodkaPreparedLine);
var vodkaPreparedCounts = LauncherPrecompileParsing.ParseCounts(vodkaPreparedLine);
Check("VODKA prepared 汇总行解析出完整统计",
    vodkaPrepared is { Done: 18400, Total: 18420, Cached: 1200, Translated: 17200, Pipelines: 480, Skipped: 20, HasBreakdown: true },
    $"prepared={vodkaPrepared}");
Check("VODKA prepared 汇总行映射为 100% 且含管线/缓存摘要",
    vodkaPreparedProgress is { Percent: 100 } && vodkaPreparedProgress.Value.Note.Contains("管线 480"),
    $"got={vodkaPreparedProgress}");
Check("VODKA prepared 汇总行解析出 (18400, 18420)",
    vodkaPreparedCounts is { Current: 18400, Total: 18420 },
    $"counts={vodkaPreparedCounts}");
Check("VODKA prepared 汇总行不被误判为管线进度行",
    LauncherPrecompileParsing.ParsePipelines(vodkaPreparedLine) is null,
    "null");
Check("VODKA prepared 0/0 返回 null（不误报 100%）",
    LauncherPrecompileParsing.ParseVodkaPrepared("prepared     0/0 shaders (no shader containers found)") is null
    && LauncherPrecompileParsing.ParseProgress("prepared     0/0 shaders (no shader containers found)") is null,
    "0/0 -> null");

string vodkaLegacyLine = "programs     59 translated of 60 (600 IR instructions)";
Check("VODKA 旧版 programs translated of 行解析精确进度与计数",
    LauncherPrecompileParsing.ParseProgress(vodkaLegacyLine) is { Percent: > 98 and < 99 }
    && LauncherPrecompileParsing.ParseCounts(vodkaLegacyLine) is { Current: 59, Total: 60 },
    $"got={LauncherPrecompileParsing.ParseProgress(vodkaLegacyLine)}");

// VODKA 典型退出报错人话翻译
Check("VODKA 旧版不支持 --prepare-mode 翻译为人话提示",
    LauncherPrecompileParsing.DescribeExitFailure(2, ["error: unexpected argument '--prepare-mode' found"]).Contains("VODKA 0.7.0"),
    "--prepare-mode");
Check("VODKA 缺少 shader-replace 目录翻译为人话提示",
    LauncherPrecompileParsing.DescribeExitFailure(1, ["Error: no replacement shaders: none of these folders exists: C:\\vodka\\shader-replace"]).Contains("shader-replace"),
    "no replacement shaders");
Check("VODKA 缺少 LARP_GAME_DIR 翻译为人话提示",
    LauncherPrecompileParsing.DescribeExitFailure(1, ["Error: no paths given and LARP_GAME_DIR is not set"]).Contains("LARP_GAME_DIR"),
    "LARP_GAME_DIR");

        // EngineHook prewarm 四阶段日志与计数匹配（覆盖 EngineHook 3.3 实机 stdout 与源码全部阶段行）
        Check("EngineHook prewarm device on 识别为阶段 1",
            LauncherPrecompileParsing.ParseProgress("prewarm        device on AMD Radeon RX 7900 XTX (vendor 1002)") is { Percent: > 0 and < 5 },
            "device on");
        Check("EngineHook pieces checking 无计数行识别为阶段 1",
            LauncherPrecompileParsing.ParseProgress("pieces         checking what there is to convert in the archives (once; later boots skip this)") is { Percent: > 0 and < 5 },
            "pieces checking");
        var ehPiecesCheck = LauncherPrecompileParsing.ParseProgress("pieces           checking update.rpf (1/12)");
        Check("EngineHook pieces checking 解析为阶段 1 进度", ehPiecesCheck is { Percent: > 0 and < 15 } && ehPiecesCheck.Value.Note.Contains("1/4"), $"got={ehPiecesCheck}");
        var ehPiecesItem = LauncherPrecompileParsing.ParseProgress("pieces           update.rpf (2/12): 600 / 1200");
        var ehPiecesCounts = LauncherPrecompileParsing.ParseCounts("pieces           update.rpf (2/12): 600 / 1200");
        Check("EngineHook pieces 进度在 0–15% 且准确加权", ehPiecesItem is { Percent: > 1.5 and < 2.5 } && ehPiecesCounts is { Current: 600, Total: 1200 }, $"got={ehPiecesItem}, counts={ehPiecesCounts}");
        Check("EngineHook pieces compacting 保持在 15% 且不误判为计数",
            LauncherPrecompileParsing.ParseProgress("pieces           compacting: 120 / 4096 MiB") is { Percent: 15 } pComp
            && pComp.Note.Contains("整理归档缓存空间")
            && LauncherPrecompileParsing.ParseCounts("pieces           compacting: 120 / 4096 MiB") is null,
            "pieces compacting");
        Check("EngineHook pieces 完成映射为 15%", LauncherPrecompileParsing.ParseProgress("pieces         converted for these archives") is { Percent: 15 }, "15%");

        var ehDryWalk = LauncherPrecompileParsing.ParseProgress("prewarm          store walk: 178550 / 357115");
        var ehDryCounts = LauncherPrecompileParsing.ParseCounts("prewarm          store walk: 178550 / 357115");
        Check("EngineHook 实机 dry-run store walk 进度映射在 15–65%",
            ehDryWalk is { Percent: > 39 and < 41 } && ehDryCounts is { Current: 178550, Total: 357115 },
            $"got={ehDryWalk}, counts={ehDryCounts}");
        var ehTexWalk = LauncherPrecompileParsing.ParseProgress("textures         store walk: 4250 / 8500");
        var ehTexCounts = LauncherPrecompileParsing.ParseCounts("textures         store walk: 4250 / 8500");
        Check("EngineHook textures store walk 进度在 15–65%（50% 处应为 40%）且中文化来源名",
            ehTexWalk is { Percent: 40 } && ehTexWalk.Value.Note.Contains("流式纹理库") && ehTexCounts is { Current: 4250, Total: 8500 },
            $"got={ehTexWalk}, counts={ehTexCounts}");
        Check("EngineHook textures compacting 保持在 65% 且不退回 15%",
            LauncherPrecompileParsing.ParseProgress("textures         compacting: 512 / 8192 MiB") is { Percent: 65 } tComp
            && tComp.Note.Contains("整理纹理缓存空间")
            && LauncherPrecompileParsing.ParseCounts("textures         compacting: 512 / 8192 MiB") is null,
            "textures compacting");
        Check("EngineHook textures stores walked 汇总映射为 64%",
            LauncherPrecompileParsing.ParseProgress("textures       57 stores walked (0 unchanged, not walked), 357115 pages") is { Percent: 64 },
            "64%");
        Check("EngineHook textures 完成映射为 65%", LauncherPrecompileParsing.ParseProgress("textures       done in 42.3 s") is { Percent: 65 }, "65%");

        var ehShItem = LauncherPrecompileParsing.ParseProgress("shaders          dxil: 9000 / 18000");
        var ehShCounts = LauncherPrecompileParsing.ParseCounts("shaders          dxil: 9000 / 18000");
        Check("EngineHook shaders 进度在 65–85%（50% 处应为 75%）", ehShItem is { Percent: 75 } && ehShCounts is { Current: 9000, Total: 18000 }, $"got={ehShItem}, counts={ehShCounts}");
        Check("EngineHook shaders 完成映射为 85%", LauncherPrecompileParsing.ParseProgress("shaders        precompiled for this image and translator") is { Percent: 85 }, "85%");

        var ehPipeItem = LauncherPrecompileParsing.ParseProgress("pipelines        7250 / 14500");
        var ehPipeCounts = LauncherPrecompileParsing.ParseCounts("pipelines        7250 / 14500");
        Check("EngineHook pipelines 进度在 85–99%（50% 处应为 92%）", ehPipeItem is { Percent: 92 } && ehPipeCounts is { Current: 7250, Total: 14500 }, $"got={ehPipeItem}, counts={ehPipeCounts}");
        Check("EngineHook prewarm pipelines 汇总映射为 99%", LauncherPrecompileParsing.ParseProgress("prewarm        pipelines: 14500 listed, 1200 created, 13300 cached") is { Percent: 99 }, "99%");
        Check("EngineHook prewarm done in 映射为 99.5%",
            LauncherPrecompileParsing.ParseProgress("prewarm        done in 104.7 s (pieces 1.0 s, textures 80.0 s, shaders 10.0 s, pipelines 13.7 s)") is { Percent: 99.5 },
            "99.5%");

        // EngineHook 中途停止（退出码 0）识别
        Check("EngineHook 各阶段 cancelled (stopped) 均识别为中途取消",
            LauncherPrecompileParsing.IsEngineHookCancelled("pieces         conversion cancelled (stopped); the next launch resumes where it left off")
            && LauncherPrecompileParsing.IsEngineHookCancelled("textures       conversion cancelled (stopped); the next launch resumes where it left off")
            && LauncherPrecompileParsing.IsEngineHookCancelled("shaders        translation cancelled (stopped); the next launch resumes where it left off")
            && LauncherPrecompileParsing.IsEngineHookCancelled("pipelines      cancelled (stopped); the next launch resumes where it left off")
            && LauncherPrecompileParsing.IsEngineHookCancelled("preparation    stopped; the next launch resumes where it left off")
            && !LauncherPrecompileParsing.IsEngineHookCancelled("textures       done in 42.3 s"),
            "cancelled (stopped)");

        // EngineHook 典型退出报错人话翻译（含实机退出码 101 STRICT STOP 与 Not enough disk space）
        Check("EngineHook ENGINEHOOK_DATA_DIR 报错翻译", LauncherPrecompileParsing.DescribeExitFailure(1, ["Error: ENGINEHOOK_DATA_DIR is no longer read: ENGINEHOOK_HOME names the whole data folder"]).Contains("ENGINEHOOK_HOME"), "ENGINEHOOK_DATA_DIR");
        Check("EngineHook data-folder-in-game-folder 报错翻译", LauncherPrecompileParsing.DescribeExitFailure(1, ["[data-folder-in-game-folder] cannot nest"]).Contains("游戏目录内"), "data-folder-in-game-folder");
        Check("EngineHook ags-library-missing 报错翻译", LauncherPrecompileParsing.DescribeExitFailure(1, ["[ags-library-missing] amd_ags_x64.dll"]).Contains("amd_ags_x64.dll"), "ags-library-missing");
        Check("EngineHook 实机退出码 101 standard-device-not-amd 报错翻译",
            LauncherPrecompileParsing.DescribeExitFailure(101, ["0.370 #000004 [stop] STRICT STOP seam=create/device refusal=standard-device-not-amd error=unsupported-shape"]).Contains("AMD"),
            "101 standard-device-not-amd");
        Check("EngineHook ags-device-not-amd 报错翻译", LauncherPrecompileParsing.DescribeExitFailure(101, ["STRICT STOP seam=create/device refusal=ags-device-not-amd"]).Contains("AMD"), "ags-device-not-amd");
        Check("EngineHook gpu-upload-required 报错翻译", LauncherPrecompileParsing.DescribeExitFailure(101, ["[gpu-upload-required]"]).Contains("Resizable BAR"), "gpu-upload-required");
        Check("EngineHook prewarm-driver-cache-new 报错翻译", LauncherPrecompileParsing.DescribeExitFailure(1, ["Error: prewarm-driver-cache-new: nearly all pipelines are new"]).Contains("驱动着色器缓存"), "prewarm-driver-cache-new");
        Check("EngineHook Not enough disk space 报错翻译",
            LauncherPrecompileParsing.DescribeExitFailure(1, ["pieces         Not enough disk space: converting the game's files needs about 180.0 GB free on the cache's drive, which has 78.9 GB free."]).Contains("200 GB"),
            "Not enough disk space");
        Check("EngineHook os error 112 报错翻译", LauncherPrecompileParsing.DescribeExitFailure(1, ["Error: No space left on device (os error 112)"]).Contains("200 GB"), "os error 112");
foreach (var (language, stage, texture, disk, graphics) in new[]
{
    ("zh-CN", "阶段", "流式纹理库", "磁盘空间不足", "显卡"),
    ("zh-Hant", "階段", "串流紋理庫", "磁碟空間不足", "顯示卡"),
    ("en", "Stage", "Texture store", "cache drive", "graphics card"),
    ("ja", "ステージ", "テクスチャストア", "空き容量", "グラフィックカード")
})
{
    var words = new PrecompileText(language);
    var stream = new EngineHookProgress(words);
    var archive = stream.Read("pieces checking archive.rpf (1/5)");
    var textures = stream.Read("textures store walk: 1 / 2");
    var shaders = stream.Read("shaders pixel forms: 1 / 2");
    var pipelines = stream.Read("pipelines 1 / 2");
    Check("EngineHook 四阶段使用本轮语言",
        archive?.Note.StartsWith(stage + " 1/4") == true && textures?.Note.StartsWith(stage + " 2/4") == true &&
        textures?.Note.Contains(texture) == true && shaders?.Note.StartsWith(stage + " 3/4") == true &&
        pipelines?.Note.StartsWith(stage + " 4/4") == true && pipelines?.Percent == 92, language);
    string Failure(string receipt) => LauncherPrecompileParsing.DescribeExitFailure(101, [receipt], words);
    Check("EngineHook 错误指引使用本轮语言", Failure("Not enough disk space:").Contains(disk) &&
        Failure("STRICT STOP refusal=standard-device-not-amd").Contains(graphics) &&
        Failure("driver-cache-over-index").Contains("driver-cache-over-index") &&
        Failure("STRICT STOP").Contains("STRICT STOP"), language);
}

// Suspect 离线 precompile 与 SUSPECT_PRELOAD=1 输出解析
string suspectStepLine = "precompile: 420/12000 compiled, 420 made, 0 faulty, 12.3/s";
var suspectPipe = LauncherPrecompileParsing.ParsePipelines(suspectStepLine);
Check("Suspect precompile 进度行解析出管线计数与百分比",
    suspectPipe is { Done: 420, Total: 12000, Percent: 4, MinutesLeft: null },
    $"got={suspectPipe}");
string suspectSummaryLine = "precompile: compiled=12000 made=11950 skipped_warm=50 faulty_skipped=0 wall_s=100.00 rate_per_s=120.0";
var suspectSum = LauncherPrecompileParsing.ParseSuspectPrecompileSummary(suspectSummaryLine);
var suspectSumProg = LauncherPrecompileParsing.ParseProgress(suspectSummaryLine);
Check("Suspect precompile 完成汇总行解析为 100% 且视作预热完成",
    suspectSum is { Compiled: 12000, Made: 11950, SkippedWarm: 50, FaultySkipped: 0 }
    && suspectSumProg is { Percent: 100 }
    && LauncherPrecompileParsing.IsLarpPreloadComplete(suspectSummaryLine),
    $"sum={suspectSum}, prog={suspectSumProg}");
Check("Suspect 首启缺少 created-pipelines.bin 跳过行被识别为空跑",
    LauncherPrecompileParsing.IsMissingCatalogSkip(
        "precompile: skipped (no created-pipelines.bin in G:\\cache\\DKSus17_Suspect\\pipelines yet; first boot builds on demand)")
    && !LauncherPrecompileParsing.IsMissingCatalogSkip(suspectStepLine),
    "skip-missing-catalog");
Check("Suspect SUSPECT_PRELOAD=1 标准退出行被识别为预热完成",
    LauncherPrecompileParsing.IsLarpPreloadComplete(
        "2026-12-30T19:00:00Z INFO suspect_gpu::pipeline::make: pipelines: preload done, leaving"),
    "suspect preload done");

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
