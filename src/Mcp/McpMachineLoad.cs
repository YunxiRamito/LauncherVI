using System.Text.Json.Nodes;

namespace LauncherVI.Mcp;

internal static class McpMachineLoad
{
    private static int _countersPrimed;

    // Do not start a benchmark or finalize the player's consent-gated capture.
    // SystemMonitor needs two samples for CPU and GPU deltas.
    internal static async Task<JsonObject> ReadAsync(CancellationToken cancellation)
    {
        try
        {
            // PDH registration on the first call can take several seconds. Inventory is queried
            // in parallel, so this remains inside the hardware reader's six-second deadline.
            int timeoutSeconds = Volatile.Read(ref _countersPrimed) == 0 ? 5 : 2;
            var sample = await Task.Run(async () =>
            {
                using var monitor = new SystemMonitor();
                monitor.Sample();
                await Task.Delay(300, cancellation).ConfigureAwait(false);
                return monitor.Sample();
            }, cancellation).WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), cancellation).ConfigureAwait(false);
            Interlocked.Exchange(ref _countersPrimed, 1);
            return Describe(sample);
        }
        catch (OperationCanceledException) { return Describe(SystemLoad.Unknown, "cancelled"); }
        catch (TimeoutException) { return Describe(SystemLoad.Unknown, "timeout"); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Describe(SystemLoad.Unknown, "counters_unavailable"); }
    }

    internal static JsonObject Describe(SystemLoad sample, string? reason = null)
    {
        static double? Percent(double value) => value is >= 0 and <= 100 ? Math.Round(value, 1) : null;
        double? cpu = Percent(sample.Cpu), memory = Percent(sample.Memory);
        // The widget also returns zero on PDH buffer errors. Don't call that a measured idle GPU.
        double? gpu = sample.Gpu > 0 ? Percent(sample.Gpu) : null;
        return new JsonObject
        {
            ["scope"] = "system_not_game",
            ["sampledAtUtc"] = DateTimeOffset.UtcNow,
            ["cpuPercent"] = cpu,
            ["gpuPercent"] = gpu,
            ["memoryPercent"] = memory,
            ["reason"] = reason ?? (gpu is null ? "gpu_idle_or_counter_unavailable" :
                cpu is null || memory is null ? "partial_system_counters" : null),
            ["gameFps"] = null,
            ["gameFpsReason"] = "no_live_fps_endpoint_benchmark_results_only_after_capture"
        };
    }
}
