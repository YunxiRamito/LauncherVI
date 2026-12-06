using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// Executable discovery and PE inspection.
/// The deploy engine must never "invent" a launch target: it scores the .exe
/// files it finds, and the subsystem check keeps a GUI program out of the
/// silent-launch probe (a GUI program never answers on a pipe).
/// </summary>
internal static class LauncherExe
{
    private static readonly Regex SkipName = new(
        "^(unins|setup|install|vc_?redist|dxsetup|dotnet|crashpad|elevate|notification|squirrel)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BoostName = new(
        "(victory|scarlett|gta|larp|leonida|americas|launcher|port|runtime|xenia|emulator|play)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DemoteName = new(
        "(crash|report|updater|helper|service|benchmark|test|probe|sample)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SkipDirectory = new(
        "^(node_modules|\\.git|docs?|src|target|crates|assets|shaders?|sdk)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, string> SubsystemCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheGate = new();

    /// <summary>Most plausible launch target under <paramref name="dir"/>, or null.</summary>
    internal static string? Find(string dir, string? hintedExe = null)
    {
        if (!string.IsNullOrWhiteSpace(hintedExe))
        {
            string direct = Path.Combine(dir, hintedExe.Replace('/', Path.DirectorySeparatorChar));
            if (!IsXboxTitle(direct) && File.Exists(direct))
                return direct;
        }

        var candidates = new List<(string Path, double Score)>();
        Walk(dir, 0, candidates);
        if (candidates.Count == 0)
            return null;

        return candidates.OrderByDescending(candidate => candidate.Score).First().Path;
    }

    private static void Walk(string dir, int depth, List<(string Path, double Score)> into)
    {
        if (depth > 4)
            return;
        IEnumerable<string> files;
        IEnumerable<string> directories;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.exe");
            directories = Directory.EnumerateDirectories(dir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            if (IsXboxTitle(name) || SkipName.IsMatch(name))
                continue;
            long size = 0;
            try { size = new FileInfo(file).Length; }
            catch (IOException) { }

            double score = Math.Log10(Math.Max(1, size)) * 4;
            if (BoostName.IsMatch(name)) score += 20;
            if (DemoteName.IsMatch(name)) score -= 25;
            if (depth == 0) score += 6;
            into.Add((file, score));
        }

        foreach (string child in directories)
        {
            string name = Path.GetFileName(child);
            if (SkipDirectory.IsMatch(name))
                continue;
            var info = new DirectoryInfo(child);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            Walk(child, depth + 1, into);
        }
    }

    internal static bool IsXboxTitle(string path) => string.Equals(Path.GetFileName(path),
        LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase);

    internal static string RelativeExe(string portDir, string exe)
    {
        try
        {
            string relative = Path.GetRelativePath(portDir, exe);
            return relative.StartsWith("..", StringComparison.Ordinal) ? exe : relative;
        }
        catch (ArgumentException)
        {
            return exe;
        }
    }

    private static readonly Dictionary<ushort, string> Subsystems = new()
    {
        [0] = "unknown",
        [1] = "native",
        [2] = "gui",
        [3] = "console",
        [5] = "os2",
        [7] = "posix",
        [9] = "windows-ce",
        [10] = "efi",
    };

    /// <summary>Read the PE subsystem without loading the binary.</summary>
    internal static string ReadSubsystem(string path)
    {
        lock (CacheGate)
        {
            if (SubsystemCache.TryGetValue(path, out var cached))
                return cached;
        }

        string result = "unknown";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);
            if (stream.Length > 0x200)
            {
                stream.Position = 0x3C;
                int peOffset = reader.ReadInt32();
                if (peOffset > 0 && peOffset + 24 < stream.Length)
                {
                    stream.Position = peOffset;
                    if (reader.ReadUInt32() == 0x00004550) // "PE\0\0"
                    {
                        stream.Position = peOffset + 24;
                        ushort magic = reader.ReadUInt16();
                        int subsystemOffset = magic == 0x20b ? peOffset + 24 + 0x44 : peOffset + 24 + 0x48;
                        if (subsystemOffset + 2 <= stream.Length)
                        {
                            stream.Position = subsystemOffset;
                            ushort value = reader.ReadUInt16();
                            result = Subsystems.GetValueOrDefault(value, "unknown");
                        }
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            result = "unknown";
        }

        lock (CacheGate)
        {
            if (SubsystemCache.Count > 400)
                SubsystemCache.Clear();
            SubsystemCache[path] = result;
        }
        return result;
    }

    internal static bool IsGuiExecutable(string path) => ReadSubsystem(path) == "gui";

    internal static bool IsScriptWrapper(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".cmd" or ".bat" or ".ps1";
    }

    /// <summary>Start a detached process (the game) with an explicit working directory.</summary>
    internal static Process StartDetached(string fileName, IEnumerable<string> arguments, string workdir,
        IReadOnlyDictionary<string, string>? environment = null, bool showConsole = false)
    {
        // redirect: false keeps the game attached to the desktop handles it expects and
        // stops the launcher from buffering its output. The encoding fields are omitted by
        // StartInfo in that mode because Process.Start rejects an encoding without redirection.
        // 这条路径不解析输出，所以日志模式直接给它一个原生控制台窗口就够了。
        var info = LauncherProcess.StartInfo(fileName, arguments, workdir, environment, redirect: false,
            nativeConsole: showConsole);
        var process = new Process { StartInfo = info };
        process.Start();
            // 立刻关掉 stdin：端口看到 EOF 就会走非交互分支，不会卡在提问上。
            try { process.StandardInput.Close(); } catch (InvalidOperationException) { }
        return process;
    }

    /// <summary>
    /// Start the game with its stdout/stderr pumped into <paramref name="sink"/>.
    /// Ports such as victory.exe print why they refuse to start (an unsupported switch,
    /// a missing DLL) and then exit; without this that text goes nowhere and the failure
    /// looks like "the game just does not start".
    /// </summary>
    internal static Process StartTracked(string fileName, IEnumerable<string> arguments, string workdir,
        IReadOnlyDictionary<string, string>? environment, Action<string> sink, bool showConsole = false)
    {
        var info = LauncherProcess.StartInfo(fileName, arguments, workdir, environment, redirect: true);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };

        // 日志模式：输出照旧重定向（进度解析靠它），同时每行再转发一份到镜像控制台窗口，
        // 这样窗口里能实时看到，启动器里的进度也不会断。
        LauncherConsoleMirror? mirror = showConsole ? LauncherConsoleMirror.Start(Path.GetFileName(fileName)) : null;

        void Relay(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            mirror?.Write(line);
            sink(line);
        }

        process.OutputDataReceived += (_, args) => Relay(args.Data);
        process.ErrorDataReceived += (_, args) => Relay(args.Data);
        if (mirror is not null)
        {
            mirror.Write($"── {Path.GetFileName(fileName)} ──");
            // 日志模式下这个窗口就是控制面：用户把它关掉，就等于要结束这次启动。
            mirror.WindowClosed += () =>
            {
                LauncherLog.Write("launch", "日志模式的命令行窗口被关闭，结束子进程");
                try
                {
                    if (!process.HasExited)
                        process.Kill(true);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                                  or NotSupportedException)
                {
                    LauncherLog.Write("launch", $"结束子进程失败：{error.Message}");
                }
            };
            process.Exited += (_, _) => mirror.Dispose();
        }
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }
}
