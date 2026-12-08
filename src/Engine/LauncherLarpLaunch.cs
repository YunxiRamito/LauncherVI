using System.Globalization;
using System.IO;

namespace LauncherVI.Engine;

/// <summary>Launch defaults and per-process recovery for the upstream Windows larp package.</summary>
internal static class LauncherLarpLaunch
{
    [Flags]
    internal enum Failure { None = 0, DeviceLost = 1, OutOfMemory = 2, DriverCapability = 4 }

    internal sealed class Output
    {
        private int _failures;
        internal Failure Failures => (Failure)Volatile.Read(ref _failures);
        internal void Observe(string line) => Interlocked.Or(ref _failures, (int)Classify(line));
    }

    internal static bool IsPackage(string exe) =>
        string.Equals(Path.GetFileName(exe), "larp.exe", StringComparison.OrdinalIgnoreCase)
        && Path.GetDirectoryName(exe) is { Length: > 0 } bin
        && Directory.Exists(Path.Combine(bin, "shader-replace"));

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
        if (!IsPackage(plan.Exe))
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

        bool hasDlss = AddBundledRuntime(env, bin, "dlss", "nvngx_dlss.dll", "LARP_DLSS_PATH");
        bool hasFsr = AddBundledRuntime(env, bin, "fsr", "amd_fidelityfx_loader_dx12.dll", "LARP_FSR_PATH",
            "amd_fidelityfx_upscaler_dx12.dll");
        string runtimeData = env.GetValueOrDefault("LARP_DATA_DIR") ?? Environment.GetEnvironmentVariable("LARP_DATA_DIR") ?? dataDir;
        bool useUpscalerDefault = !env.ContainsKey("LARP_UPSCALER") && !HasSavedUpscaler(runtimeData);
        if (useUpscalerDefault && gpu is { Vendor: "Nvidia", Model: var model } && model.StartsWith("GeForce RTX", StringComparison.Ordinal)
            && hasDlss && AddDefault(env, "LARP_UPSCALER", "dlss"))
            notes.Add("larp: selected bundled DLSS for the detected RTX adapter");
        if (useUpscalerDefault && gpu is { Vendor: "AMD", DedicatedMemoryMiB: >= 4 * 1024 }
            && hasFsr && AddDefault(env, "LARP_UPSCALER", "fsr"))
            notes.Add("larp: selected bundled FSR for the detected AMD adapter");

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

        if (gpu is { DedicatedMemoryMiB: >= 4 * 1024 and <= 8 * 1024 })
        {
            if (!HasOption(args, "--console"))
                args.AddRange(["--console", "series-s"]);
            if (!HasOption(args, "--stream-budget"))
                args.AddRange(["--stream-budget", gpu.DedicatedMemoryMiB <= 6 * 1024 ? "2000" : "2500"]);
        }
        return CopyPlan(plan, args, env, notes);
    }

    /// <summary>
    /// 补齐 larp 预编译计划（<c>LARP_PRELOAD=1</c>）：复用与启动一致的显卡安全档位、
    /// 数据/缓存目录与并行线程数，确保预编译与正式启动读写同一份缓存。
    /// </summary>
    internal static PrecompilePlan PreparePrecompile(PrecompilePlan plan, GpuAdapter? gpu, string gameExe,
        string dataDir, int jobs)
    {
        if (!IsPackage(plan.Exe))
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
            env["LARP_CACHE_DIR"] = plan.CacheDir;
            env["LARP_PIPELINE_CACHE_DIR"] = plan.CacheDir;
        }
        env["LARP_PRELOAD"] = "1";
        if (jobs > 0 && !env.ContainsKey("LARP_PRELOAD_THREADS"))
            env["LARP_PRELOAD_THREADS"] = jobs.ToString(CultureInfo.InvariantCulture);

        if (gpu is { DedicatedMemoryMiB: >= 4 * 1024 and <= 8 * 1024 } && args.Contains("run", StringComparer.Ordinal))
        {
            if (!HasOption(args, "--console"))
                args.AddRange(["--console", "series-s"]);
            if (!HasOption(args, "--stream-budget"))
                args.AddRange(["--stream-budget", gpu.DedicatedMemoryMiB <= 6 * 1024 ? "2000" : "2500"]);
        }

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
        if (line.TrimStart().StartsWith("[advisor]", StringComparison.OrdinalIgnoreCase))
            return Failure.None;
        if (Contains(line, "enhanced barriers") && (Contains(line, "require") || Contains(line, "not support")))
            return Failure.DriverCapability;
        if (Contains(line, "E_OUTOFMEMORY") || Contains(line, "out of video memory") || Contains(line, "0x8007000e"))
            return Failure.OutOfMemory;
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
            || !plan.Args.Contains("run", StringComparer.Ordinal) || failures.HasFlag(Failure.DriverCapability))
            return null;
        switch (unchecked((uint)exitCode))
        {
            case 0x887A0005 or 0x887A0006 or 0x887A0007: failures |= Failure.DeviceLost; break;
            case 0x8007000E: failures |= Failure.OutOfMemory; break;
        }
        if (failures == Failure.None)
            return null;

        var args = new List<string>(plan.Args);
        int budgetIndex = args.FindIndex(argument => argument == "--stream-budget"
            || argument.StartsWith("--stream-budget=", StringComparison.Ordinal));
        int targetBudget = gpu is { DedicatedMemoryMiB: > 0 and <= 6 * 1024 } ? 1600 : 2000;
        if (budgetIndex < 0)
            args.AddRange(["--stream-budget", targetBudget.ToString(CultureInfo.InvariantCulture)]);
        else if (args[budgetIndex] is "--stream-budget" && budgetIndex + 1 < args.Count)
            args[budgetIndex + 1] = LowerBudget(args[budgetIndex + 1], targetBudget);
        else if (args[budgetIndex].StartsWith("--stream-budget=", StringComparison.Ordinal))
        {
            const string prefix = "--stream-budget=";
            args[budgetIndex] = prefix + LowerBudget(args[budgetIndex][prefix.Length..], targetBudget);
        }

        var env = CopyEnvironment(plan);
        env["LARP_FRAME_GENERATION"] = "off";
        AddDefault(env, "LARP_D3D12_DRED", "1");
        return CopyPlan(plan, args, env, plan.Notes);
    }

    private static string LowerBudget(string current, int target) =>
        int.TryParse(current, NumberStyles.None, CultureInfo.InvariantCulture, out int existing) && existing > 0
            ? Math.Min(existing, target).ToString(CultureInfo.InvariantCulture)
            : current;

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
        string variable, string? companionFile = null)
    {
        string? selected = env.GetValueOrDefault(variable) ?? Environment.GetEnvironmentVariable(variable);
        string folder = selected ?? Path.Combine(bin, subdir);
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

    private static LaunchPlan CopyPlan(LaunchPlan plan, List<string> args, Dictionary<string, string> env, List<string> notes) => new()
    {
        Exe = plan.Exe, Workdir = plan.Workdir, Args = args, Env = env, Context = plan.Context, Notes = notes,
    };
}
