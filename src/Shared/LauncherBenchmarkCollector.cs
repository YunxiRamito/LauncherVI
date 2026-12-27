using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using Microsoft.Win32;

namespace LauncherVI;

/// <summary>
/// Authoritative exit outcome captured by the process owner (<c>WatchGameExitAsync</c>) before
/// disposing the <see cref="Process"/> handle, preventing mid-game crash exit codes from being lost
/// when the PID handle is closed between polling ticks.
/// </summary>
internal readonly record struct GameRunExitOutcome(
    int? ExitCode,
    bool ForceStopped,
    string ErrorSummary);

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
        Func<bool> isConsented,
        CancellationToken ct = default,
        FallbackFpsCollector? fallbackFps = null,
        IReadOnlyDictionary<string, string>? launchEnv = null,
        LaunchParamsSettings? activeParams = null,
        DateTimeOffset? runStartedAt = null,
        Task<GameRunExitOutcome>? exitOutcomeTask = null,
        Action<ScoutCaptureFeedback>? captureFeedback = null,
        Func<BenchmarkTelemetryPayload, Task>? localReport = null)
    {
        if (process is null || string.IsNullOrWhiteSpace(repo) || !isConsented())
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

            Guid runId = Guid.NewGuid();
            DateTimeOffset startedAt = runStartedAt ?? DateTimeOffset.UtcNow;
            string resolution = string.Empty;
            string displayMode = string.Empty;
            bool sawWindow = false;
            long peakWorkingSetBytes = 0;
            long peakVramBytes = 0;
            var inferred = InferGraphicsSettings(launchArgs, launchEnv, activeParams);
            bool frameGenDetected = inferred.FrameGenDetected;
            string frameGenType = inferred.FrameGenType;
            int? frameGenMultiplier = inferred.FrameGenMultiplier;
            string rayTracing = inferred.RayTracing;
            string upscaler = inferred.Upscaler;
            string graphicsPreset = inferred.GraphicsPreset;
            string settingsSource = inferred.SettingsSource;
            string consoleProfile = inferred.ConsoleProfile;
            int? fpsCap = inferred.FpsCap;
            bool vsyncOn = inferred.VsyncOn;

            var fpsFallback = fallbackFps ?? new FallbackFpsCollector();
            using PlayerActivityGate? activityGate = isConsented()
                ? PlayerActivityGate.Start(pid, isConfirmedInWorld: () => fpsFallback.IsConfirmedInWorld)
                : null;
            if (activityGate is not null)
                fpsFallback.AttachActivityGate(() => activityGate.IsActive && activityGate.IsGameForeground);
            using IBenchmarkFrameSampler? frameSampler = isConsented() ? TryStartFrameSampler(pid, activityGate, fpsFallback) : null;
            using ProcessVramSampler? vramSampler = isConsented() ? ProcessVramSampler.TryCreate(pid) : null;

            // Low-frequency poll while game is running: zero network/disk I/O.
            while (!ct.IsCancellationRequested)
            {
                if (!isConsented()) return;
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
                        sawWindow = true;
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
                {
                    frameGenDetected = true;
                    if (frameGenType == "none")
                        frameGenType = "lossless";
                }

                try
                {
                    var delay = Task.Delay(PollIntervalMs, ct);
                    if (exitOutcomeTask != null &&
                        await Task.WhenAny(exitOutcomeTask, delay).ConfigureAwait(false) == exitOutcomeTask)
                        break;
                    await delay.ConfigureAwait(false);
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

            int? exitCode = null;
            bool forceStopped = false;
            string externalErrorSummary = string.Empty;
            bool hasExitOutcome = false;

            if (exitOutcomeTask is not null)
            {
                try
                {
                    var completed = await Task.WhenAny(exitOutcomeTask, Task.Delay(3000, ct)).ConfigureAwait(false);
                    if (ReferenceEquals(completed, exitOutcomeTask) && exitOutcomeTask.IsCompletedSuccessfully)
                    {
                        var outcome = await exitOutcomeTask.ConfigureAwait(false);
                        exitCode = outcome.ExitCode;
                        forceStopped = outcome.ForceStopped;
                        externalErrorSummary = outcome.ErrorSummary ?? string.Empty;
                        hasExitOutcome = exitCode.HasValue;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // Fall back to process handle query below.
                }
            }

            try
            {
                if (!hasExitOutcome)
                    exitCode = tracked.ExitCode;
                long finalPeak = Math.Max(tracked.PeakWorkingSet64, tracked.WorkingSet64);
                if (finalPeak > peakWorkingSetBytes)
                    peakWorkingSetBytes = finalPeak;
            }
            catch
            {
                // Keep defaults if process handle is no longer queryable.
            }

            DateTimeOffset endedAt = DateTimeOffset.UtcNow;
            try { endedAt = tracked.ExitTime.ToUniversalTime(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            int durationSec = ScoutCapture.SessionSeconds(startedAt, endedAt);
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
            BenchmarkFrameStats? fallbackStats = null;
            try
            {
                fallbackStats = fpsFallback.TryFinalize();
            }
            catch
            {
                fallbackStats = null;
            }
            if (!frameStats.HasValue)
                frameStats = fallbackStats;

            HardwareTelemetryPayload hw = GetHardwareSpec();
            double? peakRamGb = peakWorkingSetBytes > 0
                ? Math.Round(peakWorkingSetBytes / (1024d * 1024d * 1024d), 2)
                : null;
            long effectivePeakVramBytes = Math.Max(peakVramBytes, fpsFallback.DetectedPeakVramBytes);
            double? peakVramGb = effectivePeakVramBytes > 0
                ? Math.Round(effectivePeakVramBytes / (1024d * 1024d * 1024d), 2)
                : null;
            double? peakSharedVramGb = fpsFallback.DetectedPeakSharedVramBytes > 0
                ? Math.Round(fpsFallback.DetectedPeakSharedVramBytes / (1024d * 1024d * 1024d), 2)
                : null;
            double? gpuBusyPct = fpsFallback.ComputeAverageGpuBusyPct();
            bool? vramStreamPressure = fpsFallback.DetectedVramStreamPressure;
            bool? hdrEnabled = fpsFallback.DetectedHdr;
            string renderResolution = fpsFallback.DetectedRenderResolution;
            if (!string.IsNullOrEmpty(fpsFallback.DetectedOutputResolution))
                resolution = fpsFallback.DetectedOutputResolution;
            scoutToast?.SendProgress(40, "收集零碎的帧数碎片...");

            scoutToast?.SendProgress(58, "翻日志查字典中...");

            string errorSummary = string.Empty;
            if (!forceStopped && exitCode is not null and not 0)
            {
                string rawSummary = !string.IsNullOrWhiteSpace(externalErrorSummary)
                    ? externalErrorSummary
                    : !string.IsNullOrWhiteSpace(fpsFallback.DetectedErrorSummary)
                        ? fpsFallback.DetectedErrorSummary
                        : $"Process exited with code 0x{exitCode:X8} ({exitCode})";
                errorSummary = ScoutCapture.CrashCategory(rawSummary, exitCode.Value);
            }

            // 补入端口运行日志里识别到的显示模式 / 超分 / 光追 / 档位 / 锁帧 / 插帧信息
            if (string.IsNullOrEmpty(displayMode) && !string.IsNullOrEmpty(fpsFallback.DetectedWindowMode))
                displayMode = fpsFallback.DetectedWindowMode;
            if (!string.IsNullOrEmpty(fpsFallback.DetectedRayTracing)
                && (string.Equals(rayTracing, "unknown", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(settingsSource, "unknown", StringComparison.OrdinalIgnoreCase)))
            {
                rayTracing = fpsFallback.DetectedRayTracing;
                if (string.Equals(settingsSource, "unknown", StringComparison.OrdinalIgnoreCase))
                    settingsSource = "config";
            }
            if (!string.IsNullOrEmpty(fpsFallback.DetectedUpscaler)
                && (string.Equals(upscaler, "unknown", StringComparison.OrdinalIgnoreCase)
                    || (!upscaler.Contains('-') && fpsFallback.DetectedUpscaler.Contains('-'))))
            {
                upscaler = fpsFallback.DetectedUpscaler;
                if (string.Equals(settingsSource, "unknown", StringComparison.OrdinalIgnoreCase))
                    settingsSource = "config";
            }
            if (string.Equals(consoleProfile, "unknown", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(fpsFallback.DetectedConsoleProfile))
                consoleProfile = fpsFallback.DetectedConsoleProfile;
            if (!fpsCap.HasValue && fpsFallback.DetectedFpsCap.HasValue)
                fpsCap = fpsFallback.DetectedFpsCap;
            if (!string.IsNullOrEmpty(fpsFallback.DetectedFrameGenType))
            {
                frameGenDetected = true;
                if (frameGenType is "none" or "lossless")
                    frameGenType = fpsFallback.DetectedFrameGenType;
                if (frameGenType == "fsr" && !frameGenMultiplier.HasValue)
                    frameGenMultiplier = 2;
            }

            // 硬件能力校验：非 RTX 40/50 系显卡无法开启 DLSS 帧生成，避免配置残留或探测日志造成误标。
            if (frameGenType == "dlss" && !SupportsDlssFrameGen(hw.Gpu))
            {
                frameGenDetected = false;
                frameGenType = "none";
                frameGenMultiplier = null;
            }

            // 区分原始帧率与插帧后帧率：
            // - Lossless Scaling / 游戏自报原生帧率（basic 模式）：采到的本来就是原始帧率。
            // - ETW 模式下且明确启用了进程内 DXGI 插帧（DLSS / FSR）：ETW 采到的是插帧后输出帧率（presentedAvgFps）；
            //   优先使用端口日志同步记录的原生渲染帧率（fallbackStats）；若无日志帧率，仅在呈现帧率足够高（>= 45 FPS）时按倍率还原，
            //   避免插帧实际未生效时把 20–30 FPS 原生帧误除成 10 FPS。
            double? rawAvgFps = frameStats?.AvgFps;
            double? rawLow1Fps = frameStats?.Low1Fps;
            double? rawLow01Fps = frameStats?.Low01Fps;
            double? presentedAvgFps = null;
            ScoutFpsSegments segments = frameStats?.Segments ?? default;
            if (frameStats.HasValue && telemetryMode == "etw" && frameGenType is "dlss" or "fsr")
            {
                presentedAvgFps = frameStats.Value.AvgFps;
                if (fallbackStats.HasValue && fallbackStats.Value.AvgFps > 0)
                {
                    segments = fallbackStats.Value.Segments;
                    rawAvgFps = fallbackStats.Value.AvgFps;
                    rawLow1Fps = fallbackStats.Value.Low1Fps ?? rawLow1Fps;
                    rawLow01Fps = null;
                }
                else if (frameGenMultiplier is >= 2 and <= 4 && frameStats.Value.AvgFps >= 45.0)
                {
                    segments = segments.ToNative(frameGenMultiplier.Value);
                    rawAvgFps = Math.Round(frameStats.Value.AvgFps / frameGenMultiplier.Value, 1);
                    rawLow1Fps = frameStats.Value.Low1Fps.HasValue
                        ? Math.Round(frameStats.Value.Low1Fps.Value / frameGenMultiplier.Value, 1)
                        : null;
                    rawLow01Fps = frameStats.Value.Low01Fps.HasValue
                        ? Math.Round(frameStats.Value.Low01Fps.Value / frameGenMultiplier.Value, 1)
                        : null;
                }
                else
                {
                    segments = new(segments.DurationSec, null, null);
                    rawAvgFps = null;
                    rawLow1Fps = null;
                    rawLow01Fps = null;
                }
            }

            rawAvgFps = ScoutCapture.Fps(rawAvgFps);
            rawLow1Fps = ScoutCapture.Fps(rawLow1Fps);
            rawLow01Fps = ScoutCapture.Fps(rawLow01Fps);
            presentedAvgFps = ScoutCapture.Fps(presentedAvgFps, 1000);
            bool fpsCapped = DetectFpsCapped(rawAvgFps, rawLow1Fps, fpsCap, vsyncOn);
            int? activeGameplaySec = ScoutCapture.Seconds(activityGate?.ActiveGameplaySeconds);

            bool? gateTriggered = activityGate?.IsActive;
            bool? enteredWorld = fpsFallback.EnteredWorld;
            int? firstFrame = fpsFallback.FirstFrameSeconds(frameSampler?.FirstFrameTick);
            var window = sawWindow ? StartupWindowObservation.Seen : fpsFallback.StartupWindow;
            var capture = ScoutCapture.Classify(gateTriggered, activeGameplaySec ?? durationSec,
                rawAvgFps, presentedAvgFps, segments.DurationSec, durationSec, exitCode, forceStopped);
            var payload = new BenchmarkTelemetryPayload
            {
                RunId = runId,
                LauncherVersion = LauncherBuildInfo.DisplayVersion,
                CaptureStatus = capture.Status,
                CaptureFailureReason = capture.Reason,
                StartupEvidence = ScoutCapture.StartupEvidence(enteredWorld, window, firstFrame.HasValue),
                CaptureDetail = ScoutCapture.CaptureDetail(capture.Reason, activityGate?.SawForeground,
                    frameSampler?.Evidence ?? FrameEvidence.None, fpsFallback.Evidence),
                GpuBusyMissingReason = gpuBusyPct.HasValue ? null : fpsFallback.GpuBusyMissingReason,
                VramPressureMissingReason = vramStreamPressure.HasValue ? null : fpsFallback.VramPressureMissingReason,
                ActivityGateTriggered = gateTriggered,
                EnteredWorld = enteredWorld,
                TimeToFirstFrameSec = ScoutCapture.Seconds(firstFrame),
                TimeToGameplaySec = ScoutCapture.Seconds(fpsFallback.TimeToGameplaySec),
                SamplingDurationSec = ScoutCapture.Seconds(segments.DurationSec),
                EarlyAvgFps = ScoutCapture.Fps(segments.EarlyAvgFps),
                LateAvgFps = ScoutCapture.Fps(segments.LateAvgFps),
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
                PeakSharedVramGb = peakSharedVramGb,
                VramStreamPressure = vramStreamPressure,
                PeakRamGb = peakRamGb,
                OsVersion = hw.OsVersion,
                Resolution = resolution,
                RenderResolution = renderResolution,
                DisplayMode = displayMode,
                WindowMode = displayMode,
                RayTracing = rayTracing,
                Upscaler = upscaler,
                Hdr = hdrEnabled,
                GraphicsPreset = graphicsPreset,
                SettingsSource = settingsSource,
                ConsoleProfile = consoleProfile,
                FrameGenDetected = frameGenDetected,
                FrameGenType = frameGenType,
                FrameGenMultiplier = frameGenMultiplier is >= 2 and <= 4 ? frameGenMultiplier : null,
                AvgFps = rawAvgFps,
                PresentedAvgFps = presentedAvgFps,
                Low1Fps = rawLow1Fps,
                Low01Fps = rawLow01Fps,
                StutterPct = frameStats?.StutterPct,
                GpuBusyPct = gpuBusyPct,
                FpsCap = fpsCap is >= 15 and <= 500 ? fpsCap : null,
                FpsCapped = fpsCapped,
                ValidFrames = frameStats?.ValidFrames,
                PresentFrames = frameStats?.ValidFrames,
                DurationSec = Math.Min(durationSec, 86_400),
                ActiveGameplaySec = activeGameplaySec,
                ExitCode = exitCode,
                ForceStopped = forceStopped,
                ErrorSummary = errorSummary,
                TelemetryMode = telemetryMode,
            };
            LauncherLog.Write("telemetry",
                $"星探结算：mode={telemetryMode} dur={durationSec}s active={activeGameplaySec}s " +
                $"rawFps={rawAvgFps} presentedFps={presentedAvgFps} low1={rawLow1Fps} stutter={frameStats?.StutterPct}% " +
                $"res={resolution} render={renderResolution} win={displayMode} hdr={hdrEnabled} rt={rayTracing} up={upscaler} preset={graphicsPreset} " +
                $"profile={consoleProfile} fg={frameGenType}({frameGenMultiplier}) cap={fpsCap}(capped={fpsCapped}) " +
                $"vram={peakVramGb}GB shared={peakSharedVramGb}GB gpuBusy={gpuBusyPct}%");
            scoutToast?.SendProgress(75, "翻日志查字典中...");

            scoutToast?.SendProgress(85, "向星探总部发报中...");
            if (!isConsented() || ct.IsCancellationRequested) return;
            // A local report does not depend on the network result. The recipient checks
            // the launch's consent epoch again when the UI dispatcher dequeues the sample.
            try { if (localReport != null) await localReport(payload).ConfigureAwait(false); }
            catch (Exception error) { LauncherLog.Write("reports", error.GetType().Name); }
            if (!isConsented() || ct.IsCancellationRequested) return;
            bool sent = await LauncherTelemetryClient.ReportBenchmarkAsync(payload, ct).ConfigureAwait(false);
            if (sent)
                scoutToast?.SendProgress(100, "向星探总部发报中...");
            var feedback = ct.IsCancellationRequested
                ? ScoutCaptureFeedback.None
                : ScoutCapture.Feedback(isConsented(), forceStopped, exitCode, durationSec,
                    capture.Status, capture.Reason);
            if (feedback != ScoutCaptureFeedback.None)
            {
                try
                {
                    captureFeedback?.Invoke(feedback);
                }
                catch (Exception error) when (error is InvalidOperationException
                                                  or System.Runtime.InteropServices.COMException)
                {
                    LauncherLog.Write("telemetry", $"星探采样反馈通知失败：{error.GetType().Name}");
                }
            }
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

    private static IBenchmarkFrameSampler? TryStartFrameSampler(int pid, PlayerActivityGate? activityGate, FallbackFpsCollector fpsFallback)
    {
        var factory = FrameSamplerFactory;
        if (factory is null)
            return null;
        try
        {
            if (activityGate is not null && ReferenceEquals(factory, DefaultFrameSamplerFactory))
                return EtwDxgiFrameSampler.TryStart(pid, 0, () => activityGate.IsActive,
                    isInWorld: () => fpsFallback.IsInWorld, foreground: activityGate.Foreground);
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
        var (ramType, ramSpeedMhz, ramChannels) = DetectMemoryDetails(cpu);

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

    internal static (string? RamType, int? RamSpeedMhz, int? RamChannels) DetectMemoryDetails(string? cpuName = null)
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

            return ParseSmbiosMemoryDetails(buffer.AsSpan(0, (int)written), cpuName);
        }
        catch
        {
            return (null, null, null);
        }
    }

    internal static (string? RamType, int? RamSpeedMhz, int? RamChannels) ParseSmbiosMemoryDetails(ReadOnlySpan<byte> rawTable, string? cpuName = null)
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

        bool isHedtOrServer = !string.IsNullOrEmpty(cpuName)
            && (cpuName.Contains("Threadripper", StringComparison.OrdinalIgnoreCase)
                || cpuName.Contains("Xeon", StringComparison.OrdinalIgnoreCase)
                || cpuName.Contains("EPYC", StringComparison.OrdinalIgnoreCase));
        // 消费级主板插满 4 根内存（2DPC）仍为双通道；仅工作站/服务器平台或 >=6 根才归为 4 通道。
        int? ramChannels = populatedSlots switch
        {
            >= 6 => 4,
            >= 4 when isHedtOrServer => 4,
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
               lower.Contains("remote") ||
               lower.Contains("ctyun") ||
               lower.Contains("cvgdod") ||
               lower.Contains("sunshine") ||
               lower.Contains("apollo") ||
               lower.Contains("citrix") ||
               lower.Contains("vmware") ||
               lower.Contains("qxl") ||
               lower.Contains("todesk") ||
               lower.Contains("gameviewer") ||
               lower.Contains("sunflower") ||
               lower.Contains("spacedesk") ||
               lower.Contains("displaylink") ||
               lower.Contains("luminon");
    }

    internal static bool SupportsDlssFrameGen(string? gpu) =>
        !string.IsNullOrWhiteSpace(gpu) && DlssFrameGenGpuRegex().IsMatch(gpu);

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

    private static (
        string RayTracing,
        string Upscaler,
        string GraphicsPreset,
        string SettingsSource,
        string ConsoleProfile,
        bool FrameGenDetected,
        string FrameGenType,
        int? FrameGenMultiplier,
        int? FpsCap,
        bool VsyncOn)
        InferGraphicsSettings(string? launchArgs, IReadOnlyDictionary<string, string>? launchEnv, LaunchParamsSettings? activeParams)
    {
        string rt = InferRayTracing(launchArgs);
        string upscaler = InferUpscaler(launchArgs);
        string preset = "unknown";
        string source = "unknown";
        string consoleProfile = "unknown";
        bool fg = InferFrameGenFromArgs(launchArgs);
        string fgType = fg ? "dlss" : "none";
        int? fgMult = null;
        int? fpsCap = null;
        bool vsyncOn = false;

        if (activeParams is { OverrideGameSettings: true })
        {
            source = "launcher";
            consoleProfile = activeParams.SeriesS ? "series-s" : "series-x";

            string rtVal = (activeParams.RayTracing ?? string.Empty).Trim().ToLowerInvariant();
            if (rtVal is "off" or "0" or "false" or "none")
                rt = "off";
            else if (rtVal is "low" or "medium" or "high" or "ultra" or "on" or "1" or "true")
                rt = "on";

            string dlssVal = (activeParams.Dlss ?? string.Empty).Trim().ToLowerInvariant();
            if (dlssVal is "off" or "0" or "false" or "none")
                upscaler = "off";
            else if (dlssVal.Length > 0 && dlssVal != "auto")
                upscaler = NormalizeUpscalerWithTier(dlssVal);

            string texVal = (activeParams.TextureQuality ?? string.Empty).Trim().ToLowerInvariant();
            if (texVal is "low" or "medium" or "high" or "ultra")
                preset = texVal;
            else if (rtVal is "low" or "medium" or "high" or "ultra")
                preset = rtVal;

            if (activeParams.Framegen is >= 2 and <= 4)
            {
                fg = true;
                fgMult = activeParams.Framegen;
                string rawFgType = (activeParams.FgType ?? string.Empty).Trim().ToLowerInvariant();
                fgType = rawFgType.Contains("fsr") ? "fsr" : "dlss";
            }

            if (activeParams.Fps is >= 15 and <= 360)
                fpsCap = activeParams.Fps;

            string vsVal = (activeParams.VSync ?? string.Empty).Trim().ToLowerInvariant();
            vsyncOn = vsVal is "on" or "true" or "1";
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

        return (rt, upscaler, preset, source, consoleProfile, fg, fgType, fgMult, fpsCap, vsyncOn);
    }

    private static string NormalizeUpscalerWithTier(string raw)
    {
        string tech = raw.Contains("fsr") ? "fsr" : raw.Contains("xess") ? "xess" : "dlss";
        if (raw.Contains("ultra") && raw.Contains("perf")) return $"{tech}-ultra-performance";
        if (raw.Contains("perf")) return $"{tech}-performance";
        if (raw.Contains("bal")) return $"{tech}-balanced";
        if (raw.Contains("qual")) return $"{tech}-quality";
        if (raw.Contains("dlaa") || raw.Contains("native")) return $"{tech}-native";
        return tech;
    }

    private static bool DetectFpsCapped(double? avgFps, double? low1Fps, int? fpsCap, bool vsyncOn)
    {
        if (!avgFps.HasValue || avgFps.Value <= 0)
            return false;

        double avg = avgFps.Value;
        if (fpsCap is > 0 && avg >= fpsCap.Value * 0.94 && avg <= fpsCap.Value * 1.05)
            return true;

        bool nearCommonCap = (avg >= 28.8 && avg <= 31.2) || (avg >= 58.0 && avg <= 62.0);
        if (!nearCommonCap)
            return false;

        if (vsyncOn && (!low1Fps.HasValue || low1Fps.Value >= avg * 0.85))
            return true;

        return low1Fps.HasValue && low1Fps.Value >= avg * 0.90;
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

    [GeneratedRegex(@"\bRTX\s*[45]\d{3}\b", RegexOptions.IgnoreCase)]
    private static partial Regex DlssFrameGenGpuRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();
}

/// <summary>
/// Keep data collection independent from notification preferences and window lifetime.
/// </summary>
internal sealed class StarScoutReportHost : IDisposable
{
    internal int Percent { get; private set; }
    internal bool Done { get; private set; }
    internal bool Success { get; private set; }
    internal bool Canceled { get; private set; }

    internal static StarScoutReportHost TryStart() => new();

    internal void SendProgress(int percent, string _) => Update(percent, false, false, false);
    internal void Complete(bool ok, string _) => Update(100, true, ok, false);
    public void Dispose() => Update(0, true, false, true);

    private void Update(int percent, bool done, bool ok, bool canceled)
    {
        var client = LauncherInfoWindowClient.Current;
        client?.Dispatch(() =>
        {
            if (Done) return;
            Percent = percent;
            Done = done;
            Success = ok;
            Canceled = canceled;
            client.ScoutChanged(this);
        });
    }
}
