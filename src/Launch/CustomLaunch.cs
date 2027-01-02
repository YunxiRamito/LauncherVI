using System.Diagnostics;
using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class CustomLaunch
{
    internal const string WingVInRepository = "wingvindev/WingVIn";
    internal const string WingVInProfile = "wingvin";

    // Keep local selection and process tracking under @local. Only profile
    // settings share the canonical repository key with a catalog installation.
    internal static string ProfileRepo(UiSettings ui)
    {
        if (ui.SelectedRepo != LauncherLocalRepository.Id || !LauncherLocalRepository.IsWingVIn(ui.CustomRepositoryExecutable))
            return ui.SelectedRepo;
        return LauncherLocalRepository.NormalizeArguments(ui.CustomRepositoryArguments).FirstOrDefault() is null or "run"
            ? WingVInRepository : ui.SelectedRepo;
    }

    internal static async Task<bool> HandoffAsync(bool larp, Func<bool> current, Action prepareScript,
        Func<Task> prepareHeap, Func<Task> clean, Func<Task<bool>> begin, CancellationToken token)
    {
        bool Active() => !token.IsCancellationRequested && current();
        if (!Active()) return false;
        if (larp) await prepareHeap();
        else prepareScript();
        if (!Active()) return false;
        await clean();
        if (!Active()) return false;
        return await begin() && Active();
    }

    private readonly string _repository;
    private readonly string _version;
    private readonly string _gameDir;
    private readonly string _gameExe;
    internal bool ConsoleEnabled { get; }
    internal string Executable { get; }
    private readonly string[] _arguments;
    private readonly Dictionary<string, string> _environment;
    private readonly LaunchParamsSettings? _parameters;
    private readonly Dictionary<string, string>? _wingVInValues;
    internal bool Exists { get; private set; }
    internal bool IsLarp { get; private set; }
    internal bool AutoLmb { get; private set; }
    internal bool AutoWingVIn => _wingVInValues is not null && _arguments.Length == 0;

    // Snapshot on the UI thread before even the first file probe. A picker edit
    // can change the live settings in place while a slow drive is responding.
    private CustomLaunch(LauncherSettings settings)
    {
        var ui = settings.Ui;
        _repository = ui.SelectedRepo;
        _version = ui.SelectedVersion;
        _gameDir = settings.GameDir;
        _gameExe = settings.GameExe;
        ConsoleEnabled = ui.LogMode;
        Executable = ui.CustomRepositoryExecutable;
        _arguments = LauncherLocalRepository.NormalizeArguments(ui.CustomRepositoryArguments);
        _environment = LauncherLocalRepository.NormalizeEnvironment(ui.CustomRepositoryEnvironment);
        if (LauncherLocalRepository.IsWingVIn(Executable))
            _wingVInValues = new(settings.PortProfileValuesFor(WingVInRepository), StringComparer.OrdinalIgnoreCase);
        if (ui.CustomRepositoryPassLaunchParams && (_wingVInValues is not null || settings.Params.OverrideGameSettings))
            _parameters = settings.Params.Clone();
    }

    internal static async Task<CustomLaunch?> CaptureAsync(Func<LauncherSettings> read, Func<bool> current,
        CancellationToken token, Func<string, bool>? isExecutable = null)
    {
        if (token.IsCancellationRequested || !current()) return null;
        var owner = read();
        var launch = new CustomLaunch(owner);
        (launch.Exists, launch.IsLarp, launch.AutoLmb) = await Task.Run(() =>
        {
            string path = launch.Executable;
            bool exists = (isExecutable ?? LauncherLocalRepository.IsExecutable)(path);
            token.ThrowIfCancellationRequested();
            return (exists, exists && LauncherLarpLaunch.IsPackage(path),
                exists && launch._arguments.Length == 0 && LauncherLocalRepository.IsStandaloneLmb(path));
        }, token).WaitAsync(token);
        return !token.IsCancellationRequested && current() && ReferenceEquals(owner, read()) && launch.Matches(owner)
            ? launch : null;
    }

    internal bool Matches(LauncherSettings settings, string? resolvedDirectory = null)
    {
        var ui = settings.Ui;
        if (ui.SelectedRepo != _repository || ui.SelectedVersion != _version || ui.LogMode != ConsoleEnabled ||
            ui.CustomRepositoryExecutable != Executable || settings.GameDir != (resolvedDirectory ?? _gameDir) ||
            settings.GameExe != (resolvedDirectory is null ? _gameExe : LauncherScan.GameExeName) ||
            !_arguments.SequenceEqual(LauncherLocalRepository.NormalizeArguments(ui.CustomRepositoryArguments)))
            return false;
        var env = LauncherLocalRepository.NormalizeEnvironment(ui.CustomRepositoryEnvironment);
        if (env.Count != _environment.Count || !_environment.All(pair =>
            env.TryGetValue(pair.Key, out var value) && value == pair.Value)) return false;

        var current = settings.Params;
        if (_wingVInValues is not null)
        {
            var live = settings.PortProfileValuesFor(WingVInRepository);
            if (live.Count != _wingVInValues.Count || !_wingVInValues.All(pair =>
                live.TryGetValue(pair.Key, out var value) && value == pair.Value)) return false;
        }
        if (!ui.CustomRepositoryPassLaunchParams || (_wingVInValues is null && !current.OverrideGameSettings))
            return _parameters is null;
        return _parameters is { } saved &&
            (saved.Res, saved.Dlss, saved.Framegen, saved.FgType, saved.Fps, saved.RayTracing,
                saved.TextureQuality, saved.VSync, saved.SeriesS) ==
            (current.Res, current.Dlss, current.Framegen, current.FgType, current.Fps, current.RayTracing,
                current.TextureQuality, current.VSync, current.SeriesS) &&
            saved.ExtraArgs.SequenceEqual(current.ExtraArgs) &&
            saved.ExtraSets.Select(e => (e.Name, e.Value, e.Enabled)).SequenceEqual(
                current.ExtraSets.Where(e => e != null).Select(e => (e.Name, e.Value, e.Enabled)));
    }

    internal static LaunchPlan Preview(LauncherSettings settings, string gameExe) =>
        new CustomLaunch(settings).BuildPlan(settings.GameDir, gameExe);

    private LaunchPlan BuildPlan(string gameDir, string gameExe)
    {
        var passThrough = _parameters is null ? null : LauncherLaunch.BuildLocalPassThrough(_parameters);
        var (effectiveArgs, effectiveEnv) = LauncherLocalRepository.BuildEffectiveLaunch(
            Executable, _arguments, gameDir, gameExe, _environment, passThrough);
        var localPlan = new LaunchPlan
        {
            Exe = Executable,
            Workdir = Path.GetDirectoryName(Executable) ?? string.Empty,
            Args = [.. effectiveArgs],
            Env = effectiveEnv,
        };
        if (_wingVInValues is not null && localPlan.Args.FirstOrDefault() == "run"
            && LauncherPortProfiles.FindById(WingVInProfile) is { } profile)
            return LauncherPortProfiles.ApplyToLaunchPlan(profile, localPlan, _wingVInValues,
                localPlan.Workdir, LauncherPaths.DataDir, gameDir, applySidecars: false);
        return localPlan;
    }

    internal (LaunchPlan Plan, GpuAdapter? Gpu, LaunchParamsSettings? MenuSettings, bool MissingGame)
        Prepare(string gameDir, string gameExe)
    {
        var localPlan = BuildPlan(gameDir, gameExe);
        var gpu = IsLarp ? LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect()) : null;
        localPlan = LauncherLarpLaunch.Prepare(localPlan, gpu, gameExe, LauncherPaths.DataDir);
        return (localPlan, gpu, _wingVInValues is null ? _parameters : null,
            (IsLarp && localPlan.Args.Count == 0) || ((AutoLmb || AutoWingVIn) && !File.Exists(gameExe)));
    }

    // powershell/cmd 按控制台代码页（中文机器 936）写错误，按 UTF-8 解会变乱码；其他端口（Rust 系）是 UTF-8，保持默认。
    internal static bool IsConsoleHost(string path) =>
        Path.GetFileNameWithoutExtension(path) is var name &&
        (name.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("cmd", StringComparison.OrdinalIgnoreCase));

    internal static System.Text.Encoding? ConsoleOutputEncoding()
    {
        try
        {
            int codePage = GetOEMCP();
            if (codePage is <= 0 or 65001)
                return null;
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            return System.Text.Encoding.GetEncoding(codePage);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern int GetOEMCP();

    /// <summary>
    /// larp 包里的 bin/launch.ps1 只认包目录的 game-dir.txt（configure.cmd 生成）。
    /// 启动器本来就知道游戏目录，缺这个文件就替用户写一份，省得脚本直接 throw。
    /// </summary>
    internal static void EnsureScriptPackageGameDir(LaunchPlan plan, string gameDir)
    {
        if (!IsConsoleHost(plan.Exe) || !Path.IsPathFullyQualified(gameDir) ||
            !File.Exists(Path.Combine(gameDir, LauncherScan.GameExeName))) return;
        string? script = plan.Args.FirstOrDefault(arg =>
            arg.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
            || arg.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || arg.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        if (script is null || !Path.IsPathFullyQualified(script) || !File.Exists(script))
            return;
        string? bin = Path.GetDirectoryName(Path.GetFullPath(script));
        if (bin is null || !string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase))
            return;
        string? package = Path.GetDirectoryName(bin);
        if (package is null || LauncherPaths.HasReparsePoint(Path.GetPathRoot(bin)!, bin) ||
            !LauncherPaths.TryResolveFileInside(bin, Path.GetFileName(script), out _) ||
            !LauncherPaths.TryResolveFileInside(bin, "larp.exe", out var larp) || !LauncherLarpLaunch.IsPackage(larp))
            return;
        string target = Path.Combine(package, "game-dir.txt");
        try
        {
            if (File.Exists(target))
            {
                if (!LauncherPaths.TryResolveFileInside(package, "game-dir.txt", out _) ||
                    new FileInfo(target).Length > 64 * 1024) return;
                string current = File.ReadLines(target).FirstOrDefault()?.Trim() ?? string.Empty;
                if (current.Length > 0 && File.Exists(Path.Combine(current, LauncherScan.GameExeName))) return;
            }
            LauncherPaths.WriteAllTextAtomic(target, gameDir + Environment.NewLine);
            LauncherLog.Write("repo", "已补写 game-dir.txt");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("repo", $"补写 game-dir.txt 失败：{ex.GetType().Name}");
        }
    }

    // 两秒内退出就返回退出码，还在跑返回 null。
    internal static async Task<int?> ExitCodeSoonAsync(Process process, TimeSpan timeout, CancellationToken cancellation = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        cts.CancelAfter(timeout);
        try
        {
            await LauncherProcess.WaitForExitOffThreadAsync(process, cts.Token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && cts.IsCancellationRequested)
        {
            return null;
        }
    }
}

internal sealed class ScriptOutput
{
    private readonly Queue<string> _tail = new();
    internal void Observe(string line)
    {
        lock (_tail)
        {
            if (_tail.Count == 12) _tail.Dequeue();
            _tail.Enqueue(line);
        }
    }

    internal string? Error(string executable, int? exit)
    {
        if (exit is null or 0) return null;
        string detail = $"{executable}\n0x{exit.Value:X8}";
        lock (_tail)
            return _tail.Count == 0 ? detail : detail + "\n\n" + string.Join("\n", _tail);
    }
}
