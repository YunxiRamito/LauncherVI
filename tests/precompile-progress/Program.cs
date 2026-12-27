using LauncherVI.Engine;
using System.Diagnostics;

if (args is ["--dual-output"])
{
    for (int i = 0; i < 128; i++)
    {
        Console.Out.WriteLine($"out {i}");
        Console.Error.WriteLine($"err {i}");
    }
    return 17;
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

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
