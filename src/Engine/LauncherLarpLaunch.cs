using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>Launch defaults and per-process recovery for the upstream Windows larp package.</summary>
internal static class LauncherLarpLaunch
{
    private static readonly Regex PipelineHashPattern = new(
        @"\[vertex\s+[0-9a-fA-F]+\s*,\s*pixel\s+[0-9a-fA-F]+\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal enum Rdna4CrashKind
    {
        None = 0,
        /// <summary>RDNA 4 启动期断点可能与超分初始化有关，可尝试关闭超分。</summary>
        UpscalerInitBreakpoint = 1,
        /// <summary>MiniXS 等端口在 AMD RDNA 4 上触发 0x887A0005 / 0x887A0020 驱动内部错误，改配置无法规避。</summary>
        MiniXsDriverInternalError = 2,
    }

    [Flags]
    internal enum Failure
    {
        None = 0,
        DeviceLost = 1,
        OutOfMemory = 2,
        DriverCapability = 4,
        /// <summary>Windows 的提交内存（RAM + 页面文件）被耗尽，不是显存。</summary>
        CommitExhausted = 8,
        /// <summary>显卡驱动内部错误（DXGI_ERROR_DRIVER_INTERNAL_ERROR / 0x887A0020），降低流式预算重试无效。</summary>
        DriverInternalError = 16,
    }

    internal sealed class Output
    {
        private int _failures;
        private string? _lastPipelineHash;
        internal Failure Failures => (Failure)Volatile.Read(ref _failures);
        internal string LastPipelineHash => Volatile.Read(ref _lastPipelineHash) ?? string.Empty;

        internal void Observe(string line)
        {
            var failure = Classify(line);
            if (failure != Failure.None)
                Interlocked.Or(ref _failures, (int)failure);
            if (ExtractPipelineHash(line) is { Length: > 0 } hash)
                Volatile.Write(ref _lastPipelineHash, hash);
        }
    }

    internal static string? ExtractPipelineHash(string line)
    {
        if (string.IsNullOrEmpty(line) || !line.Contains("[vertex", StringComparison.Ordinal))
            return null;
        Match match = PipelineHashPattern.Match(line);
        return match.Success ? match.Value : null;
    }

    internal static bool IsPackage(string exe) =>
        string.Equals(Path.GetFileName(exe), "larp.exe", StringComparison.OrdinalIgnoreCase)
        && Path.GetDirectoryName(exe) is { Length: > 0 } bin
        && Directory.Exists(Path.Combine(bin, "shader-replace"));

    internal static bool IsVodkaPackage(string exe)
    {
        string name = Path.GetFileName(exe);
        bool matched = string.Equals(name, "vodka.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "vodka-continued.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "tequila.exe", StringComparison.OrdinalIgnoreCase);
        return matched
            && Path.GetDirectoryName(exe) is { Length: > 0 } bin
            && Directory.Exists(Path.Combine(bin, "shader-replace"));
    }

    internal static GpuAdapter? SelectGpu(IReadOnlyList<GpuAdapter> adapters)
    {
        // Exclude small integrated adapters in hybrid laptops. If multiple discrete
        // adapters remain, we don't know which one larp will actually use.
        var discrete = adapters.Where(adapter => adapter.DedicatedMemoryMiB >= 4 * 1024).Take(2).ToArray();
        return discrete.Length == 1 ? discrete[0] : adapters.Count == 1 ? adapters[0] : null;
    }

    // Windows can report slightly less dedicated memory than the nominal capacity
    // (an 8 GiB RTX 5060 reports 8151 MiB). Allow 512 MiB for that difference,
    // without promoting 6 GiB cards to the 8 GiB policy or 10 GiB cards to 12 GiB.
    internal static int ShaderHeapMiB(GpuAdapter? gpu) => gpu switch
    {
        { Vendor: "Nvidia", DedicatedMemoryMiB: >= 12 * 1024 - 512 } => 2048,
        { Vendor: "Nvidia", DedicatedMemoryMiB: >= 8 * 1024 - 512 } => 1024,
        _ => 0,
    };

    internal static LaunchPlan Prepare(LaunchPlan plan, GpuAdapter? gpu, string gameExe, string dataDir)
    {
        bool vodkaPackage = IsVodkaPackage(plan.Exe);
        if (!IsPackage(plan.Exe) && !vodkaPackage)
            return plan;

        var args = new List<string>(plan.Args);
        var env = CopyEnvironment(plan);
        var notes = new List<string>(plan.Notes);
        string bin = Path.GetDirectoryName(plan.Exe)!;

        if (args.Count == 0 && File.Exists(gameExe))
        {
            args.AddRange(["run", gameExe, "--execute"]);
            AddDefault(env, "LARP_GAME_DIR", Path.GetDirectoryName(gameExe)!);
            AddDefault(env, "LARP_DATA_DIR", dataDir);
            AddDefault(env, "LARP_HOME", dataDir);
            notes.Add("larp: configured the game executable from the selected game directory");
        }
        if (!args.Contains("run", StringComparer.Ordinal))
            return plan;

        // 只提供 DLSS / FSR 组件目录路径让 larp 自动发现并开放游戏内菜单选项，
        // 不强制注入 LARP_UPSCALER 或 --console series-s，避免游戏内超分和 S/X 档位被环境变量/命令行锁死。
        ApplyRuntimeMediaEnv(env, bin, preferBundledStreamline: vodkaPackage);

        return CopyPlan(plan, args, env, notes);
    }

    // Overlay the validated destination only on the actual game process. Never put it in
    // launch plans shared with plugins, logs, crash recovery, precompilation or telemetry.
    internal static Dictionary<string, string> MultiplayerEnvironmentFor(string exe,
        IReadOnlyDictionary<string, string> source, string address, bool official)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in source) env[pair.Key] = pair.Value;
        env["VODKA_PLAY_ONLINE"] = "1";
        env["FASTERMP_NO_ANALYTICS"] = "1";
        env["SIXM_LAUNCH_JOIN"] = address;
        if (official)
        {
            env["LARP_LAZY_PIPELINES"] = "1";
            env["LARP_ANISO_16"] = "1";
            env["LARP_SHARPENING"] = "0.5";
        }
        ApplyRuntimeMediaEnv(env, Path.GetDirectoryName(exe)!, preferBundledStreamline: IsVodkaPackage(exe));
        return env;
    }

    private static void ApplyRuntimeMediaEnv(Dictionary<string, string> env, string bin,
        bool preferBundledStreamline = false)
    {
        AddBundledRuntime(env, bin, "dlss", "nvngx_dlss.dll", "LARP_DLSS_PATH");
        AddBundledRuntime(env, bin, "fsr", "amd_fidelityfx_loader_dx12.dll", "LARP_FSR_PATH",
            "amd_fidelityfx_upscaler_dx12.dll");
        // VODKA reads inherited LARP_STREAMLINE_DIR before looking beside vodka.exe.
        // Prefer this package's installed runtime when no launch-specific value was chosen.
        AddBundledRuntime(env, bin, "streamline", "sl.interposer.dll", "LARP_STREAMLINE_DIR",
            preferBundled: preferBundledStreamline);

        if (env.TryGetValue("LARP_UPSCALER_SCALE", out string? scale))
        {
            string normalized = scale.Trim().ToLowerInvariant() switch
            {
                "native" => "1",
                "ultra quality" => "0.77",
                "quality" => "0.667",
                "balanced" => "0.58",
                "performance" => "0.5",
                "ultra performance" => "0.333",
                _ => scale,
            };
            env["LARP_UPSCALER_SCALE"] = normalized;
        }
    }

    /// <summary>
    /// 补齐 larp 预编译计划（<c>LARP_PRELOAD=1</c>）：复用与启动一致的显卡安全档位、
    /// 数据/缓存目录、超分环境变量归一化与并行线程数，确保预编译与正式启动读写同一份缓存。
    /// </summary>
    internal static PrecompilePlan PreparePrecompile(PrecompilePlan plan, GpuAdapter? gpu, string gameExe,
        string dataDir, int jobs)
    {
        bool vodkaPackage = IsVodkaPackage(plan.Exe);
        if (!IsPackage(plan.Exe) && !vodkaPackage)
            return plan;

        var args = new List<string>(plan.Args);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in plan.Env)
            env[name] = value;

        if (args.Count == 0 && File.Exists(gameExe))
            args.AddRange(["run", gameExe, "--execute"]);

        if (File.Exists(gameExe))
            AddDefault(env, "LARP_GAME_DIR", Path.GetDirectoryName(gameExe)!);
        AddDefault(env, "LARP_DATA_DIR", dataDir);
        AddDefault(env, "LARP_HOME", dataDir);
        if (plan.CacheDir.Length > 0)
        {
            // 绝不无条件写入或覆盖 LARP_PIPELINE_CACHE_DIR：该变量已由版本契约统一从 precompile/launch 继承，
            // 未显式声明时留给端口使用自身默认的 <cacheDir>/pipelines/ 布局，避免与正式启动分叉。
            env["LARP_CACHE_DIR"] = plan.CacheDir;
        }
        if (Path.GetDirectoryName(plan.Exe) is { Length: > 0 } bin)
            ApplyRuntimeMediaEnv(env, bin, preferBundledStreamline: vodkaPackage);
        env["LARP_PRELOAD"] = "1";
        if (jobs > 0 && !env.ContainsKey("LARP_PRELOAD_THREADS"))
            env["LARP_PRELOAD_THREADS"] = jobs.ToString(CultureInfo.InvariantCulture);

        return new PrecompilePlan
        {
            Exe = plan.Exe,
            Args = args,
            Env = env,
            Workdir = plan.Workdir,
            CacheDir = plan.CacheDir,
            Notes = plan.Notes,
            RequireBeforeLaunch = plan.RequireBeforeLaunch,
        };
    }

    /// <summary>
    /// 按行去重合并管线清单（<c>drawn-pipelines.txt</c> / <c>quad-pipelines.txt</c>）：
    /// 保留玩家本地已有条目与顺序，只追加种子里尚未出现的新条目，原子替换落盘。
    /// </summary>
    internal static (int ExistingCount, int AddedCount) MergePipelineListFile(string existingPath, string seedPath)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<string>();
        int existingCount = 0;

        if (File.Exists(existingPath))
        {
            foreach (string raw in File.ReadLines(existingPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || !seen.Add(line))
                    continue;
                merged.Add(line);
                existingCount++;
            }
        }

        int addedCount = 0;
        if (File.Exists(seedPath))
        {
            foreach (string raw in File.ReadLines(seedPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || !seen.Add(line))
                    continue;
                merged.Add(line);
                addedCount++;
            }
        }

        if (addedCount > 0 || !File.Exists(existingPath))
        {
            string? dir = Path.GetDirectoryName(existingPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string temp = existingPath + $".merge-{Guid.NewGuid():N}.tmp";
            try
            {
                string content = merged.Count > 0 ? string.Join('\n', merged) + "\n" : string.Empty;
                File.WriteAllText(temp, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temp, existingPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        return (existingCount, addedCount);
    }

    internal static Failure Classify(string line)
    {
        if (line.AsSpan().TrimStart().StartsWith("[advisor]", StringComparison.OrdinalIgnoreCase))
            return Failure.None;
        if (Contains(line, "enhanced barriers") && (Contains(line, "require") || Contains(line, "not support")))
            return Failure.DriverCapability;
        // Windows 的提交上限（RAM + 页面文件）见底：larp 会先在 pager/纹理堆上拿到
        // ERROR_COMMITMENT_LIMIT / ERROR_NO_SYSTEM_RESOURCES，再在分配处崩掉；
        // 这类崩溃的退出码常常是 0xC0000409（abort）或 0xC0000005，而不是「显存不足」。
        // 先判它，别让同一行里同时出现的 E_OUTOFMEMORY 抢走归因。
        if (Contains(line, "os error 1455") || Contains(line, "error_commitment_limit")
            || Contains(line, "页面文件太小") || Contains(line, "paging file is too small")
            || Contains(line, "commit headroom fell below") || Contains(line, "0x800705aa")
            || Contains(line, "insufficient system resources"))
            return Failure.CommitExhausted;
        if (Contains(line, "E_OUTOFMEMORY") || Contains(line, "out of video memory") || Contains(line, "0x8007000e"))
            return Failure.OutOfMemory;
        // 驱动内部错误（0x887A0020 / DXGI_ERROR_DRIVER_INTERNAL_ERROR）：往往与 0x887A0005 同行出现，
        // 单独标出以免走「降 stream-budget 自动重试」的无效分支。
        if (Contains(line, "0x887a0020") || Contains(line, "DXGI_ERROR_DRIVER_INTERNAL_ERROR")
            || Contains(line, "driver internal error"))
            return Failure.DriverInternalError | Failure.DeviceLost;
        // The larp advisor can mention 0x887A0005 in a warning before a successful run.
        if (Contains(line, "host GPU failure") || Contains(line, "host GPU device removed")
            || (Contains(line, "device removed") && Contains(line, "0x887a0005")))
            return Failure.DeviceLost;
        return Failure.None;
    }

    internal static LaunchPlan? RecoveryPlan(LaunchPlan plan, GpuAdapter? gpu, int exitCode,
        Failure failures, bool alreadyRetried)
    {
        if (alreadyRetried || exitCode == 0 || !IsPackage(plan.Exe)
            || !plan.Args.Contains("run", StringComparer.Ordinal) || failures.HasFlag(Failure.DriverCapability)
            // 提交内存已经见底或驱动报内部错误（0x887A0020）：降 stream-budget 无济于事，重试只会再崩一次。
            || failures.HasFlag(Failure.CommitExhausted)
            || failures.HasFlag(Failure.DriverInternalError))
            return null;
        switch (unchecked((uint)exitCode))
        {
            case 0x887A0005 or 0x887A0006 or 0x887A0007: failures |= Failure.DeviceLost; break;
            case 0x8007000E: failures |= Failure.OutOfMemory; break;
        }
        if (failures == Failure.None)
            return null;

        var env = CopyEnvironment(plan);
        AddDefault(env, "LARP_D3D12_DRED", "1");
        var recovery = CopyPlan(plan, [.. plan.Args], env, plan.Notes);
        ApplyRecoveryLimits(recovery, gpu);
        return recovery;
    }

    // Called again after plugin contributions. Keep exactly one bounded option in
    // the launcher section and never rewrite the game's passthrough arguments.
    internal static void ApplyRecoveryLimits(LaunchPlan recovery, GpuAdapter? gpu)
    {
        const string option = "--stream-budget";
        const string prefix = option + "=";
        int limit = gpu is { DedicatedMemoryMiB: > 0 and <= 6 * 1024 } ? 1600 : 2000;
        var args = recovery.Args;
        int first = -1;
        bool joined = false;
        int i = 0;
        while (i < args.Count && args[i] != "--")
        {
            bool inline = args[i].StartsWith(prefix, StringComparison.Ordinal);
            if (!inline && args[i] != option)
            {
                i++;
                continue;
            }
            if (first < 0)
            {
                first = i;
                joined = inline;
            }
            bool separate = !inline && i + 1 < args.Count && !args[i + 1].StartsWith('-');
            string value = inline ? args[i][prefix.Length..] : separate ? args[i + 1] : string.Empty;
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int current) && current > 0)
                limit = Math.Min(limit, current);
            args.RemoveRange(i, separate ? 2 : 1);
        }
        int position = first < 0 ? i : first;
        string budget = limit.ToString(CultureInfo.InvariantCulture);
        if (joined) args.Insert(position, prefix + budget);
        else args.InsertRange(position, [option, budget]);
        recovery.Env["LARP_FRAME_GENERATION"] = "off";
    }

    private static bool HasOption(IEnumerable<string> args, string name) =>
        args.Any(arg => arg == name || arg.StartsWith(name + "=", StringComparison.Ordinal));

    private static bool HasSavedUpscaler(string dataDir)
    {
        if (!Directory.Exists(dataDir))
            return false;
        try
        {
            // F10 stores settings under the eight-digit Xbox title ID. Be conservative if several
            // title profiles are present, because setting the environment would override their choices.
            foreach (string dir in Directory.EnumerateDirectories(dataDir).Take(64))
            {
                string name = Path.GetFileName(dir);
                if (name.Length != 8 || !name.All(Uri.IsHexDigit))
                    continue;
                string ini = Path.Combine(dir, "settings.ini");
                if (!File.Exists(ini))
                    continue;
                foreach (string line in File.ReadLines(ini).Take(256))
                {
                    string[] pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
                    if (pair.Length == 2 && pair[0].Equals("upscaler", StringComparison.OrdinalIgnoreCase)
                        && !pair[1].Split(';', 2)[0].Trim().Equals("default", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool AddBundledRuntime(Dictionary<string, string> env, string bin, string subdir, string file,
        string variable, string? companionFile = null, bool preferBundled = false)
    {
        string? selected = env.GetValueOrDefault(variable);
        string bundled = Path.Combine(bin, subdir);
        bool bundledPresent = File.Exists(Path.Combine(bundled, file))
            && (companionFile is null || File.Exists(Path.Combine(bundled, companionFile)));
        if (selected is null && preferBundled && bundledPresent)
        {
            env[variable] = bundled;
            return true;
        }
        selected ??= Environment.GetEnvironmentVariable(variable);
        string folder = selected ?? bundled;
        if (folder.Length == 0 || !File.Exists(Path.Combine(folder, file))
            || (companionFile is not null && !File.Exists(Path.Combine(folder, companionFile))))
            return false;
        return selected is not null || AddDefault(env, variable, folder);
    }

    private static bool AddDefault(Dictionary<string, string> env, string name, string value) =>
        Environment.GetEnvironmentVariable(name) is null && env.TryAdd(name, value);

    private static bool Contains(string text, string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> CopyEnvironment(LaunchPlan plan)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in plan.Env)
            env[name] = value;
        return env;
    }

    internal static Rdna4CrashKind DiagnoseRdna4Crash(
        string? repo,
        string? exe,
        int exitCode,
        Failure failures,
        string? detail,
        IReadOnlyDictionary<string, string>? env,
        bool startupExit,
        IReadOnlyList<GpuAdapter>? adapters = null,
        string? upscalerKey = "LARP_UPSCALER",
        IReadOnlyList<string>? args = null)
    {
        var gpuList = adapters ?? LauncherGpuInventory.Detect();
        if (!string.Equals(SelectGpu(gpuList)?.Architecture, "RDNA 4", StringComparison.OrdinalIgnoreCase))
            return Rdna4CrashKind.None;

        if (!IsRdna4Target(repo, exe))
            return Rdna4CrashKind.None;

        uint code = unchecked((uint)exitCode);
        string text = detail ?? string.Empty;

        // 1. MiniXS 在 RDNA 4 上触发 0x887A0005 / 0x887A0020 驱动内部错误（改配置无法规避）。
        bool isMiniXs = (!string.IsNullOrWhiteSpace(repo) && Contains(repo, "minixs"))
            || (!string.IsNullOrWhiteSpace(exe) && Contains(Path.GetFileName(exe), "minixs"));
        bool hasDriverInternalError = failures.HasFlag(Failure.DriverInternalError)
            || code == 0x887A0020
            || Contains(text, "0x887A0020")
            || Contains(text, "DXGI_ERROR_DRIVER_INTERNAL_ERROR");
        bool hasDeviceRemoved = code is 0x887A0005 or 0x887A0006 or 0x887A0007
            || failures.HasFlag(Failure.DeviceLost)
            || Contains(text, "0x887A0005")
            || Contains(text, "DXGI_ERROR_DEVICE_REMOVED");
        if ((isMiniXs && (hasDeviceRemoved || hasDriverInternalError)) || hasDriverInternalError)
            return Rdna4CrashKind.MiniXsDriverInternalError;

        // A breakpoint during gameplay is not evidence of an initialization failure.
        // Preserve specific memory, device and driver diagnostics even on early exit.
        if (!startupExit || failures != Failure.None || hasDeviceRemoved)
            return Rdna4CrashKind.None;

        bool isBreakpoint = code == 0x80000003 || Contains(text, "0x80000003");
        if (upscalerKey is null || LaunchPlan.ArgumentValue(upscalerKey, args) is not null)
            return Rdna4CrashKind.None;
        bool upscalerAlreadyOff = env?.Any(pair => pair.Key.Equals(upscalerKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pair.Value.Trim(), "off", StringComparison.OrdinalIgnoreCase)) == true;
        if (isBreakpoint && !upscalerAlreadyOff)
            return Rdna4CrashKind.UpscalerInitBreakpoint;

        return Rdna4CrashKind.None;
    }

    internal const string DisableUpscalerProfileKey = "disableUpscalerEnv";

    internal static bool IsRdna4Target(string? repo, string? exe) =>
        LauncherPortRegistry.IsLarpFamily(repo) || (!string.IsNullOrEmpty(exe) && IsPackage(exe));

    internal static bool Rdna4Enabled(string? repo, IReadOnlySet<string> repos, string? exe = null) =>
        !string.IsNullOrWhiteSpace(repo) && repos.Contains(repo.Trim()) && IsRdna4Target(repo, exe);

    /// <summary>
    /// 保存当前仓库的 AMD RDNA 4 禁用超分选项。
    /// 命中专项配置档且包含 <c>disableUpscalerEnv</c> 时写入配置档字典，否则记录到 <paramref name="rdna4DisableUpscalerRepos"/>。
    /// </summary>
    internal static bool EnableUpscalerOffWorkaround(
        IDictionary<string, Dictionary<string, string>> launchProfiles,
        ISet<string> rdna4DisableUpscalerRepos,
        string repo,
        PortLaunchProfile? profile = null)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return false;
        string trimmed = repo.Trim();
        if (profile?.FindOption(DisableUpscalerProfileKey) is not null)
        {
            if (!launchProfiles.TryGetValue(trimmed, out var bag) || bag is null)
            {
                bag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                launchProfiles[trimmed] = bag;
            }
            bag[DisableUpscalerProfileKey] = "true";
            return true;
        }
        rdna4DisableUpscalerRepos.Add(trimmed);
        return true;
    }

    /// <summary>仅为没有配置档的旧版 LARP 仓库补入规避。专项配置档已在合并图钉时处理。</summary>
    internal static LaunchPlan ApplyRdna4Workaround(
        LaunchPlan plan,
        string? repo,
        IReadOnlySet<string> rdna4DisableUpscalerRepos,
        PortLaunchProfile? profile = null)
    {
        if (profile is not null || !Rdna4Enabled(repo, rdna4DisableUpscalerRepos, plan.Exe)
            || LaunchPlan.ArgumentValue("LARP_UPSCALER", plan.Args) is not null)
            return plan;

        var env = CopyEnvironment(plan);
        if (env.ContainsKey("LARP_UPSCALER"))
            return plan;
        env["LARP_UPSCALER"] = "off";
        var notes = new List<string>(plan.Notes)
        {
            "RDNA 4 规避：已注入 LARP_UPSCALER=off 以跳过超分层初始化",
        };
        return CopyPlan(plan, new List<string>(plan.Args), env, notes);
    }

    private static LaunchPlan CopyPlan(LaunchPlan plan, List<string> args, Dictionary<string, string> env, List<string> notes) => new()
    {
        Exe = plan.Exe, Workdir = plan.Workdir, Args = args, Env = env, Context = plan.Context, Notes = notes,
    };
}
