using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using Microsoft.Win32;

namespace LauncherVI;

/// <summary>
/// Optional high-precision frame-time sampler contract (e.g. ETW DXGI/DwmCore Present timestamps
/// skipping the first 30s warmup). Kept cleanly extensible without requiring UAC elevation.
/// </summary>
internal interface IBenchmarkFrameSampler : IDisposable
{
    string TelemetryMode { get; }
    BenchmarkFrameStats? TryFinalize();
}

internal readonly record struct BenchmarkFrameStats(
    double AvgFps,
    double? Low1Fps,
    double? Low01Fps,
    int ValidFrames);

/// <summary>
/// Low-overhead hardware spec and gameplay telemetry collector.
/// Zero DLL injection, zero network/disk I/O while the game is running.
/// All telemetry is packaged and uploaded asynchronously only after the game exits.
/// </summary>
internal static partial class LauncherBenchmarkCollector
{
    private const int PollIntervalMs = 5000;
    private const int MaxErrorSummaryLength = 400;
    private const double WarmupSkipSeconds = 15.0;

    private static readonly Lazy<HardwareTelemetryPayload> s_hardwareSpec = new(CollectHardwareSpec);

    private static readonly Func<int, double, IBenchmarkFrameSampler?> DefaultFrameSamplerFactory = EtwDxgiFrameSampler.TryStart;

    /// <summary>
    /// Factory for an elevated ETW DXGI Present sampler. Defaults to <see cref="EtwDxgiFrameSampler.TryStart(int, double)"/>;
    /// when unavailable (e.g. non-elevated), collection gracefully falls back to stdout/window-title FPS sampling.
    /// </summary>
    internal static Func<int, double, IBenchmarkFrameSampler?>? FrameSamplerFactory { get; set; } = DefaultFrameSamplerFactory;

    internal static HardwareTelemetryPayload GetHardwareSpec() => s_hardwareSpec.Value;

    internal static async Task TrackGameRunAsync(
        Process process,
        string repo,
        string build,
        string launchArgs,
        Func<string?> getAccessToken,
        Func<bool> isConsented,
        CancellationToken ct = default,
        FallbackFpsCollector? fallbackFps = null,
        IReadOnlyDictionary<string, string>? launchEnv = null,
        GlobalLaunchParams? activeParams = null)
    {
        if (process is null || string.IsNullOrWhiteSpace(repo))
            return;

        int pid;
        try
        {
            pid = process.Id;
        }
        catch
        {
            return;
        }

        Process? tracked = null;
        bool ownsTracked = false;
        try
        {
            try
            {
                tracked = Process.GetProcessById(pid);
                ownsTracked = true;
            }
            catch
            {
                tracked = process;
                ownsTracked = false;
            }

            DateTimeOffset startedAt = DateTimeOffset.UtcNow;
            string resolution = string.Empty;
            string displayMode = string.Empty;
            long peakWorkingSetBytes = 0;
            long peakVramBytes = 0;
            var inferred = InferGraphicsSettings(launchArgs, launchEnv, activeParams);
            bool frameGenDetected = inferred.FrameGenDetected;
            string rayTracing = inferred.RayTracing;
            string upscaler = inferred.Upscaler;
            string graphicsPreset = inferred.GraphicsPreset;
            string settingsSource = inferred.SettingsSource;

            var fpsFallback = fallbackFps ?? new FallbackFpsCollector();
            using PlayerActivityGate? activityGate = isConsented() ? PlayerActivityGate.Start(pid) : null;
            if (activityGate is not null)
                fpsFallback.AttachActivityGate(() => activityGate.IsActive);
            using IBenchmarkFrameSampler? frameSampler = isConsented() ? TryStartFrameSampler(pid, activityGate) : null;
            using ProcessVramSampler? vramSampler = isConsented() ? ProcessVramSampler.TryCreate(pid) : null;

            // Low-frequency poll while game is running: zero network/disk I/O.
            while (!ct.IsCancellationRequested)
            {
                bool exited;
                try
                {
                    exited = tracked.HasExited;
                }
                catch
                {
                    break;
                }

                if (exited)
                    break;

                try
                {
                    tracked.Refresh();
                    long ws = Math.Max(tracked.PeakWorkingSet64, tracked.WorkingSet64);
                    if (ws > peakWorkingSetBytes)
                        peakWorkingSetBytes = ws;

                    if (vramSampler is not null)
                    {
                        long vram = vramSampler.SampleDedicatedBytes();
                        if (vram > peakVramBytes)
                            peakVramBytes = vram;
                    }

                    IntPtr hwnd = tracked.MainWindowHandle;
                    if (hwnd != IntPtr.Zero)
                    {
                        if (TryReadWindowMetrics(hwnd, out string res, out string mode))
                        {
                            resolution = res;
                            displayMode = mode;
                        }
                        string winTitle = ReadWindowTitle(hwnd);
                        if (winTitle.Length > 0)
                            fpsFallback.ObserveText(winTitle);
                    }
                }
                catch
                {
                    // Process may have exited between checks.
                }

                if (!frameGenDetected && IsLosslessScalingRunning())
                    frameGenDetected = true;

                try
                {
                    await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            // Ensure process has exited cleanly before reading exit code.
            try
            {
                if (!tracked.HasExited)
                    await tracked.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Ignore if already disposed or exited.
            }

            if (ct.IsCancellationRequested || !isConsented())
                return;

            int exitCode = 0;
            try
            {
                exitCode = tracked.ExitCode;
                long finalPeak = Math.Max(tracked.PeakWorkingSet64, tracked.WorkingSet64);
                if (finalPeak > peakWorkingSetBytes)
                    peakWorkingSetBytes = finalPeak;
            }
            catch
            {
                // Keep defaults if process handle is no longer queryable.
            }

            int durationSec = Math.Max(0, (int)Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds));
            using var scoutToast = durationSec >= 10 ? StarScoutReportHost.TryStart() : null;
            scoutToast?.SendProgress(15, "收集零碎的帧数碎片...");

            BenchmarkFrameStats? frameStats = null;
            string telemetryMode = "basic";
            if (frameSampler is not null)
            {
                try
                {
                    frameStats = frameSampler.TryFinalize();
                    if (frameStats.HasValue && frameStats.Value.ValidFrames > 0)
                        telemetryMode = frameSampler.TelemetryMode;
                }
                catch
                {
                    frameStats = null;
                }
            }
            if (!frameStats.HasValue)
            {
                try
                {
                    frameStats = fpsFallback.TryFinalize();
                }
                catch
                {
                    frameStats = null;
                }
            }

            HardwareTelemetryPayload hw = GetHardwareSpec();
            double? peakRamGb = peakWorkingSetBytes > 0
                ? Math.Round(peakWorkingSetBytes / (1024d * 1024d * 1024d), 2)
                : null;
            double? peakVramGb = peakVramBytes > 0
                ? Math.Round(peakVramBytes / (1024d * 1024d * 1024d), 2)
                : null;
            scoutToast?.SendProgress(40, "收集零碎的帧数碎片...");

            scoutToast?.SendProgress(58, "翻日志查字典中...");

            string errorSummary = exitCode != 0
                ? SanitizeErrorSummary($"Process exited with code 0x{exitCode:X8} ({exitCode})")
                : string.Empty;

            // 补入端口运行日志里识别到的显示模式 / 超分信息（仅补充当前仍为空/unknown 的字段）
            if (string.IsNullOrEmpty(displayMode) && !string.IsNullOrEmpty(fpsFallback.DetectedWindowMode))
                displayMode = fpsFallback.DetectedWindowMode;
            if (string.Equals(upscaler, "unknown", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(fpsFallback.DetectedUpscaler))
            {
                upscaler = fpsFallback.DetectedUpscaler;
                if (string.Equals(settingsSource, "unknown", StringComparison.OrdinalIgnoreCase))
                    settingsSource = "config";
            }

            var payload = new BenchmarkTelemetryPayload
            {
                MachineHash = hw.MachineHash,
                Repo = repo.Trim(),
                Build = string.IsNullOrWhiteSpace(build) ? "unknown" : build.Trim(),
                Gpu = hw.Gpu,
                GpuVramGb = hw.GpuVramGb,
                GpuDriver = hw.GpuDriver,
                Cpu = hw.Cpu,
                RamGb = hw.RamGb,
                RamType = hw.RamType,
                RamSpeedMhz = hw.RamSpeedMhz,
                RamChannels = hw.RamChannels,
                PeakVramGb = peakVramGb,
                PeakRamGb = peakRamGb,
                OsVersion = hw.OsVersion,
                Resolution = resolution,
                DisplayMode = displayMode,
                WindowMode = displayMode,
                RayTracing = rayTracing,
                Upscaler = upscaler,
                GraphicsPreset = graphicsPreset,
                SettingsSource = settingsSource,
                FrameGenDetected = frameGenDetected,
                AvgFps = frameStats?.AvgFps,
                Low1Fps = frameStats?.Low1Fps,
                Low01Fps = frameStats?.Low01Fps,
                ValidFrames = frameStats?.ValidFrames,
                PresentFrames = frameStats?.ValidFrames,
                DurationSec = durationSec,
                ExitCode = exitCode,
                ErrorSummary = errorSummary,
                TelemetryMode = telemetryMode,
            };
            scoutToast?.SendProgress(75, "翻日志查字典中...");

            scoutToast?.SendProgress(85, "向星探总部发报中...");
            string? token = null;
            try { token = getAccessToken?.Invoke(); } catch { }
            bool sent = await LauncherTelemetryClient.ReportBenchmarkAsync(payload, token, ct).ConfigureAwait(false);
            if (sent)
                scoutToast?.SendProgress(100, "向星探总部发报中...");
            scoutToast?.Complete(sent, sent ? "已送达总部，感谢星探贡献！" : "总部信号微弱，下次再试");
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on launcher shutdown.
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"benchmark collector skipped: {error.GetType().Name}");
        }
        finally
        {
            if (ownsTracked && tracked is not null)
                tracked.Dispose();
        }
    }

    internal static string SanitizeErrorSummary(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string sanitized = UserPathRegex().Replace(raw, @"C:\Users\<redacted>");
        sanitized = UnixUserPathRegex().Replace(sanitized, "/Users/<redacted>");
        sanitized = MultiWhitespaceRegex().Replace(sanitized, " ").Trim();
        if (sanitized.Length > MaxErrorSummaryLength)
            sanitized = sanitized[..MaxErrorSummaryLength];
        return sanitized;
    }

    private static IBenchmarkFrameSampler? TryStartFrameSampler(int pid, PlayerActivityGate? activityGate)
    {
        var factory = FrameSamplerFactory;
        if (factory is null)
            return null;
        try
        {
            if (activityGate is not null && ReferenceEquals(factory, DefaultFrameSamplerFactory))
                return EtwDxgiFrameSampler.TryStart(pid, 0, () => activityGate.IsActive);
            return factory(pid, WarmupSkipSeconds);
        }
        catch
        {
            return null;
        }
    }

    private static HardwareTelemetryPayload CollectHardwareSpec()
    {
        var (gpu, vramGb, driver) = ReadPrimaryGpuInfo();
        string cpu = ReadCpuName();
        double? ramGb = ReadTotalRamGb();
        var (ramType, ramSpeedMhz, ramChannels) = DetectMemoryDetails();

        return new HardwareTelemetryPayload
        {
            MachineHash = LauncherTelemetryClient.MachineHash,
            Gpu = gpu,
            GpuVramGb = vramGb,
            GpuDriver = driver,
            Cpu = cpu,
            RamGb = ramGb,
            RamType = ramType,
            RamSpeedMhz = ramSpeedMhz,
            RamChannels = ramChannels,
            OsVersion = Environment.OSVersion.VersionString,
            LauncherVersion = LauncherBuildInfo.DisplayVersion,
        };
    }

    internal static (string? RamType, int? RamSpeedMhz, int? RamChannels) DetectMemoryDetails()
    {
        try
        {
            uint requiredSize = GetSystemFirmwareTable(SmbiosProviderSignature, 0, null, 0);
            if (requiredSize < 8 || requiredSize > MaxSmbiosBufferSize)
                return (null, null, null);

            byte[] buffer = new byte[requiredSize];
            uint written = GetSystemFirmwareTable(SmbiosProviderSignature, 0, buffer, requiredSize);
            if (written < 8 || written > requiredSize)
                return (null, null, null);

            return ParseSmbiosMemoryDetails(buffer.AsSpan(0, (int)written));
        }
        catch
        {
            return (null, null, null);
        }
    }

    internal static (string? RamType, int? RamSpeedMhz, int? RamChannels) ParseSmbiosMemoryDetails(ReadOnlySpan<byte> rawTable)
    {
        // RawSMBIOSData header: 4 single-byte fields + 4-byte Length (8 bytes total).
        if (rawTable.Length < 8)
            return (null, null, null);

        uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(rawTable.Slice(4, 4));
        int availableLength = rawTable.Length - 8;
        int tableEnd = 8 + (declaredLength > 0 && declaredLength <= (uint)availableLength
            ? (int)declaredLength
            : availableLength);

        int populatedSlots = 0;
        string? ramType = null;
        int? ramSpeedMhz = null;

        int pos = 8;
        while (pos + 4 <= tableEnd)
        {
            byte structType = rawTable[pos];
            byte structLen = rawTable[pos + 1];
            if (structLen < 4 || pos + structLen > tableEnd)
                break;

            if (structType == 127) // End-of-Table
                break;

            if (structType == 17 && structLen >= 0x0E) // Type 17: Memory Device
            {
                ushort size = BinaryPrimitives.ReadUInt16LittleEndian(rawTable.Slice(pos + 0x0C, 2));
                if (size != 0 && size != 0xFFFF)
                {
                    populatedSlots++;

                    if (ramType is null && structLen >= 0x13)
                    {
                        ramType = MapSmbiosMemoryType(rawTable[pos + 0x12]);
                    }

                    ushort speed = 0;
                    if (structLen >= 0x22)
                    {
                        ushort configuredSpeed = BinaryPrimitives.ReadUInt16LittleEndian(rawTable.Slice(pos + 0x20, 2));
                        if (configuredSpeed > 0 && configuredSpeed < 0xFFFF)
                            speed = configuredSpeed;
                    }
                    if (speed == 0 && structLen >= 0x17)
                    {
                        ushort ratedSpeed = BinaryPrimitives.ReadUInt16LittleEndian(rawTable.Slice(pos + 0x15, 2));
                        if (ratedSpeed > 0 && ratedSpeed < 0xFFFF)
                            speed = ratedSpeed;
                    }

                    if (speed > 0 && (!ramSpeedMhz.HasValue || speed > ramSpeedMhz.Value))
                    {
                        ramSpeedMhz = speed;
                    }
                }
            }

            // Advance past formatted area and unformatted string-set (double-null terminator 0x00, 0x00).
            int next = pos + structLen;
            bool foundTerminator = false;
            while (next + 1 < tableEnd)
            {
                if (rawTable[next] == 0 && rawTable[next + 1] == 0)
                {
                    next += 2;
                    foundTerminator = true;
                    break;
                }
                next++;
            }

            if (!foundTerminator || next <= pos)
                break;

            pos = next;
        }

        int? ramChannels = populatedSlots switch
        {
            >= 4 => 4,
            >= 2 => 2,
            1 => 1,
            _ => null,
        };

        return (ramType, ramSpeedMhz, ramChannels);
    }

    private static string? MapSmbiosMemoryType(byte code) => code switch
    {
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x1E => "LPDDR4",
        0x1F => "LPDDR4X",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        0x24 => "LPDDR5X",
        _ => null,
    };

    private static (string Gpu, double? VramGb, string Driver) ReadPrimaryGpuInfo()
    {
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}", writable: false);
            if (baseKey is null)
                return (string.Empty, null, string.Empty);

            var candidates = new List<(string Name, double? VramGb, string Driver, int Priority)>();
            foreach (string subName in baseKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsDigit))
                    continue;
                using var sub = baseKey.OpenSubKey(subName, writable: false);
                if (sub is null)
                    continue;

                string? desc = sub.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc) || IsVirtualAdapter(desc))
                    continue;

                string name = desc.Trim();
                double? vramGb = ReadVramGb(sub);
                string driver = (sub.GetValue("DriverVersion") as string ?? string.Empty).Trim();
                candidates.Add((name, vramGb, driver, GpuPriority(name)));
            }

            if (candidates.Count == 0)
                return (string.Empty, null, string.Empty);

            var best = candidates
                .OrderByDescending(c => c.Priority)
                .ThenByDescending(c => c.VramGb ?? 0)
                .First();
            return (best.Name, best.VramGb, best.Driver);
        }
        catch
        {
            return (string.Empty, null, string.Empty);
        }
    }

    private static double? ReadVramGb(RegistryKey key)
    {
        try
        {
            ulong bytes = ReadRegistryUInt64(key.GetValue("HardwareInformation.qwMemorySize"));
            if (bytes == 0)
                bytes = ReadRegistryUInt64(key.GetValue("HardwareInformation.MemorySize"));
            if (bytes == 0)
                return null;

            double gb = Math.Round(bytes / (1024d * 1024d * 1024d), 1);
            return gb > 0 && gb <= 256 ? gb : null;
        }
        catch
        {
            return null;
        }
    }

    private static ulong ReadRegistryUInt64(object? value) => value switch
    {
        long l when l > 0 => (ulong)l,
        ulong ul => ul,
        int i when i > 0 => (ulong)(uint)i,
        uint ui => ui,
        byte[] { Length: >= 8 } b => BitConverter.ToUInt64(b, 0),
        byte[] { Length: >= 4 } b => BitConverter.ToUInt32(b, 0),
        _ => 0,
    };

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0", writable: false);
            string raw = key?.GetValue("ProcessorNameString") as string ?? string.Empty;
            return MultiWhitespaceRegex().Replace(raw, " ").Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static double? ReadTotalRamGb()
    {
        try
        {
            long bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (bytes <= 0)
                return null;
            return Math.Round(bytes / (1024d * 1024d * 1024d), 1);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsVirtualAdapter(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.Contains("microsoft basic") ||
               lower.Contains("parsec") ||
               lower.Contains("virtual") ||
               lower.Contains("oray") ||
               lower.Contains("idd") ||
               lower.Contains("remote");
    }

    private static int GpuPriority(string name)
    {
        string upper = name.ToUpperInvariant();
        if (upper.Contains("RTX") || upper.Contains("GTX")) return 100;
        if (upper.Contains("RX ") || upper.Contains("RADEON RX")) return 95;
        if (upper.Contains("ARC")) return 85;
        if (upper.Contains("NVIDIA")) return 70;
        if (upper.Contains("RADEON")) return 60;
        return 20;
    }

    private static bool IsLosslessScalingRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("LosslessScaling");
            bool running = procs.Length > 0;
            foreach (var p in procs)
                p.Dispose();
            return running;
        }
        catch
        {
            return false;
        }
    }

    private static (string RayTracing, string Upscaler, string GraphicsPreset, string SettingsSource, bool FrameGenDetected)
        InferGraphicsSettings(string? launchArgs, IReadOnlyDictionary<string, string>? launchEnv, GlobalLaunchParams? activeParams)
    {
        string rt = InferRayTracing(launchArgs);
        string upscaler = InferUpscaler(launchArgs);
        string preset = "unknown";
        string source = "unknown";
        bool fg = InferFrameGenFromArgs(launchArgs);

        if (activeParams is { OverrideGameSettings: true })
        {
            source = "launcher";
            string rtVal = (activeParams.RayTracing ?? string.Empty).Trim().ToLowerInvariant();
            if (rtVal is "off" or "0" or "false" or "none")
                rt = "off";
            else if (rtVal is "low" or "medium" or "high" or "ultra" or "on" or "1" or "true")
                rt = "on";

            string dlssVal = (activeParams.Dlss ?? string.Empty).Trim().ToLowerInvariant();
            if (dlssVal is "off" or "0" or "false" or "none")
                upscaler = "off";
            else if (dlssVal.Contains("dlss"))
                upscaler = "dlss";
            else if (dlssVal.Contains("fsr"))
                upscaler = "fsr";
            else if (dlssVal.Contains("xess"))
                upscaler = "xess";
            else if (dlssVal.Length > 0 && dlssVal != "auto")
                upscaler = "dlss";

            string texVal = (activeParams.TextureQuality ?? string.Empty).Trim().ToLowerInvariant();
            if (texVal is "low" or "medium" or "high" or "ultra")
                preset = texVal;
            else if (rtVal is "low" or "medium" or "high" or "ultra")
                preset = rtVal;

            if (activeParams.Framegen > 1)
                fg = true;
        }

        if (launchEnv is { Count: > 0 })
        {
            if (upscaler == "unknown")
            {
                if (launchEnv.TryGetValue("LARP_DLSS_PATH", out string? dlssPath) && !string.IsNullOrWhiteSpace(dlssPath))
                    upscaler = "dlss";
                else if (launchEnv.TryGetValue("LARP_FSR_PATH", out string? fsrPath) && !string.IsNullOrWhiteSpace(fsrPath))
                    upscaler = "fsr";
            }
            if (rt == "unknown" && launchEnv.TryGetValue("LARP_RAYTRACING", out string? envRt))
            {
                string v = envRt.Trim().ToLowerInvariant();
                if (v is "0" or "off" or "false") rt = "off";
                else if (v is "1" or "on" or "true" or "low" or "medium" or "high" or "ultra") rt = "on";
            }
            if (source == "unknown" && (rt != "unknown" || upscaler != "unknown"))
                source = "launcher";
        }

        if (source == "unknown" && (rt != "unknown" || upscaler != "unknown" || fg))
            source = "launcher";

        return (rt, upscaler, preset, source, fg);
    }

    private static string InferRayTracing(string? launchArgs)
    {
        if (string.IsNullOrWhiteSpace(launchArgs))
            return "unknown";
        string lower = launchArgs.ToLowerInvariant();
        if (lower.Contains("raytracing=off") || lower.Contains("raytracing off") ||
            lower.Contains("--rt=0") || lower.Contains("--rt 0") || lower.Contains("--no-rt"))
            return "off";
        if (lower.Contains("raytracing=low") || lower.Contains("raytracing=medium") ||
            lower.Contains("raytracing=high") || lower.Contains("raytracing=ultra") ||
            lower.Contains("raytracing=on") || lower.Contains("raytracing on") ||
            lower.Contains("--rt=1") || lower.Contains("--rt 1") || lower.Contains("--raytracing"))
            return "on";
        return "unknown";
    }

    private static string InferUpscaler(string? launchArgs)
    {
        if (string.IsNullOrWhiteSpace(launchArgs))
            return "unknown";
        string lower = launchArgs.ToLowerInvariant();
        if (lower.Contains("dlss=off") || lower.Contains("upscaler=off") || lower.Contains("--no-upscaler"))
            return "off";
        if (lower.Contains("dlss"))
            return "dlss";
        if (lower.Contains("fsr"))
            return "fsr";
        if (lower.Contains("xess"))
            return "xess";
        return "unknown";
    }

    private static bool InferFrameGenFromArgs(string? launchArgs)
    {
        if (string.IsNullOrWhiteSpace(launchArgs))
            return false;
        string lower = launchArgs.ToLowerInvariant();
        if (lower.Contains("framegen=0") || lower.Contains("framegen=off") || lower.Contains("framegeneration=0"))
            return false;
        return lower.Contains("framegen=2") || lower.Contains("framegen=3") || lower.Contains("framegen=4") ||
               lower.Contains("framegen=on") || lower.Contains("framegeneration=1") || lower.Contains("dlssg");
    }

    private static bool TryReadWindowMetrics(IntPtr hwnd, out string resolution, out string displayMode)
    {
        resolution = string.Empty;
        displayMode = string.Empty;
        if (!GetClientRect(hwnd, out RECT client))
            return false;

        int width = client.Right - client.Left;
        int height = client.Bottom - client.Top;
        if (width < 320 || height < 200)
            return false;

        resolution = $"{width}x{height}";
        displayMode = "windowed";

        if (GetWindowRect(hwnd, out RECT winRect))
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(monitor, ref info))
                {
                    int monW = info.rcMonitor.Right - info.rcMonitor.Left;
                    int monH = info.rcMonitor.Bottom - info.rcMonitor.Top;
                    int winW = winRect.Right - winRect.Left;
                    int winH = winRect.Bottom - winRect.Top;
                    if (Math.Abs(winW - monW) <= 2 && Math.Abs(winH - monH) <= 2)
                        displayMode = (Math.Abs(width - winW) <= 2 && Math.Abs(height - winH) <= 2) ? "fullscreen" : "borderless";
                }
            }
        }
        return true;
    }

    private const uint MonitorDefaultToNearest = 2;
    private const uint SmbiosProviderSignature = 0x52534D42; // 'RSMB'
    private const uint MaxSmbiosBufferSize = 4 * 1024 * 1024;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        try
        {
            char[] buffer = new char[256];
            int len = GetWindowTextW(hwnd, buffer, buffer.Length);
            return len > 0 ? new string(buffer, 0, len) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(
        uint firmwareTableProviderSignature,
        uint firmwareTableId,
        [Out] byte[]? pFirmwareTableBuffer,
        uint bufferSize);

    [GeneratedRegex(@"[A-Za-z]:\\Users\\[^\\/\r\n""'<>|]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserPathRegex();

    [GeneratedRegex(@"/Users/[^/\r\n""'<>|]+", RegexOptions.IgnoreCase)]
    private static partial Regex UnixUserPathRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();
}

/// <summary>
/// Launches <c>LauncherVI.InfoHost.exe --star-scout-report</c> and streams JSON progress
/// updates over stdin so the player sees the Star-Scout rocket progress toast after exiting.
/// </summary>
internal sealed class StarScoutReportHost : IDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _writer;
    private bool _disposed;

    private StarScoutReportHost(Process process, StreamWriter writer)
    {
        _process = process;
        _writer = writer;
    }

    internal static StarScoutReportHost? TryStart()
    {
        try
        {
            string exePath = Path.Combine(AppContext.BaseDirectory, "LauncherVI.InfoHost.exe");
            if (!File.Exists(exePath))
                exePath = Path.Combine(AppContext.BaseDirectory, "info-host", "LauncherVI.InfoHost.exe");
            if (!File.Exists(exePath))
                return null;

            string themeArg = LauncherAppearanceFile.Load().Theme == AppearanceTheme.Light ? "Light" : "Dark";
            var psi = new ProcessStartInfo(exePath, $"--star-scout-report --theme={themeArg}")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
            };
            var process = Process.Start(psi);
            if (process is null)
                return null;

            var writer = new StreamWriter(process.StandardInput.BaseStream, new System.Text.UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            return new StarScoutReportHost(process, writer);
        }
        catch
        {
            return null;
        }
    }

    internal void SendProgress(double percent, string text)
    {
        if (_disposed) return;
        try
        {
            string line = System.Text.Json.JsonSerializer.Serialize(new { percent, text, done = false, ok = true });
            _writer.WriteLine(line);
        }
        catch { }
    }

    internal void Complete(bool ok, string text)
    {
        if (_disposed) return;
        try
        {
            string line = System.Text.Json.JsonSerializer.Serialize(new { percent = 100, text, done = true, ok });
            _writer.WriteLine(line);
            _writer.Flush();
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _writer.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
    }
}
