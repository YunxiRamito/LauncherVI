using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Mcp;

/// <summary>Allowlisted, read-only machine facts. No inventory identifiers or raw errors cross MCP.</summary>
internal sealed class LocalHardwareReader
{
    private readonly string _launcherVersion;
    private readonly string _fileVersion;
    private readonly Func<CancellationToken, Task<string>> _query;
    private readonly Func<IEnumerable<DisplayCandidate>>? _displayFallback;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private Task<JsonObject>? _sample;
    private DateTimeOffset _expires;

    internal LocalHardwareReader(string launcherVersion, string fileVersion,
        Func<CancellationToken, Task<string>>? query = null, TimeSpan? timeout = null,
        Func<IEnumerable<DisplayCandidate>>? displayFallback = null)
    {
        _launcherVersion = launcherVersion;
        _fileVersion = fileVersion;
        _query = query ?? QueryCimAsync;
        _displayFallback = displayFallback ?? (query is null && OperatingSystem.IsWindows() ? ReadDesktopDisplays : null);
        _timeout = timeout ?? TimeSpan.FromSeconds(6);
    }

    // Share an in-flight sample and cache for one minute; callers receive independent JSON trees.
    internal async Task<JsonObject> ReadAsync(CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
            return Empty("cancelled");
        Task<JsonObject> sample;
        lock (_gate)
        {
            if (_sample is null || (_sample.IsCompleted && DateTimeOffset.UtcNow >= _expires))
            {
                _expires = DateTimeOffset.UtcNow.AddMinutes(1);
                _sample = CollectAsync();
            }
            sample = _sample;
        }
        try
        {
            return (JsonObject)(await sample.WaitAsync(cancellation).ConfigureAwait(false)).DeepClone();
        }
        catch (OperationCanceledException) { return Empty("cancelled"); }
    }

    private async Task<JsonObject> CollectAsync()
    {
        using var deadline = new CancellationTokenSource(_timeout);
        JsonObject sample;
        try
        {
            // WaitAsync also bounds non-cooperative providers; the real child is killed on cancellation.
            string json = await Task.Run(() => _query(deadline.Token), CancellationToken.None)
                .WaitAsync(deadline.Token).ConfigureAwait(false);
            sample = Normalize(json);
        }
        catch (OperationCanceledException) { sample = Empty("timeout"); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Never return error.Message: WMI/PowerShell exceptions may include account names and paths.
            sample = Empty("unavailable");
        }
        if (sample["primaryGpu"] is not null || _displayFallback is null) return sample;
        try
        {
            // No WMI retry. Only use the independent desktop display API when there is a
            // single unambiguous PCI model. Never assume which GPU a game runs on.
            var names = await Task.Run(() => _displayFallback().Take(32).Where(IsPhysicalDisplay)
                .Select(d => d.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray())
                .WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            if (names.Length != 1) return sample;
            var gpu = new JsonObject
            {
                ["model"] = names[0], ["dedicatedMemoryBytes"] = null, ["dedicatedMemoryGiB"] = null,
                ["memorySource"] = "unavailable", ["wmiAdapterRamReliable"] = false,
                ["memoryReason"] = "desktop_display_has_no_vram"
            };
            sample["gpus"]!.AsArray().Add(gpu);
            sample["primaryGpu"] = gpu.DeepClone();
            sample["primaryGpuReason"] = "desktop_pci_display_not_verified_game_adapter";
            sample["collectionStatus"] = "partial";
            foreach (string field in new[] { "warnings", "partialReasons" })
            {
                var warnings = sample[field]!.AsArray();
                for (int i = warnings.Count - 1; i >= 0; i--)
                    if (warnings[i]?.ToString() is "gpu_unavailable" or "physical_gpu_unavailable") warnings.RemoveAt(i);
                warnings.Add("desktop_display_fallback_no_vram");
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Keep the sanitized original failure and never surface registry paths or native errors.
        }
        return sample;
    }

    internal readonly record struct DisplayCandidate(string Name, string Id, uint Flags);

    internal static bool IsSoftwareDisplay(string name) => Regex.IsMatch(name,
        @"(?i)virtual|remote|basic (?:display|render)|indirect display|parsec|spacedesk|iddcx|gameviewer|sunshine|software|mirror|hyper-v|vmware|citrix|anydesk|rdp|warp|dummy|displaylink|qxl|virtio");

    private static bool IsPhysicalDisplay(DisplayCandidate adapter)
    {
        const uint attached = 1, mirror = 8, remote = 0x04000000;
        if ((adapter.Flags & (attached | mirror | remote)) != attached ||
            Model(JsonValue.Create(adapter.Name)) is not { } name || IsSoftwareDisplay(name)) return false;
        var match = Regex.Match(adapter.Id, @"^PCI\\VEN_(10DE|1002|8086)&DEV_[0-9A-F]{4}(?:&|$)", RegexOptions.IgnoreCase);
        return match.Groups[1].Value.ToUpperInvariant() switch
        {
            "10DE" => name.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase),
            "1002" => name.Contains("Radeon", StringComparison.OrdinalIgnoreCase),
            "8086" => name.StartsWith("Intel", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Description;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Key;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool EnumDisplayDevicesW(nint device, uint index, ref DisplayDevice display, uint flags);

    private static IEnumerable<DisplayCandidate> ReadDesktopDisplays()
    {
        for (uint i = 0; i < 32; i++)
        {
            var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevicesW(0, i, ref device, 0)) yield break;
            yield return new DisplayCandidate(device.Description, device.Id, device.Flags);
        }
    }

    private JsonObject Empty(string status) => new()
    {
        ["ok"] = true,
        ["collectionStatus"] = status,
        ["sampledAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
        ["cacheMaxAgeSeconds"] = 60,
        ["primaryGpu"] = null,
        ["primaryGpuDedicatedGib"] = null,
        ["primaryGpuReason"] = "hardware_" + status,
        ["partialReasons"] = new JsonArray(JsonValue.Create("hardware_" + status)),
        ["gpus"] = new JsonArray(),
        ["cpu"] = new JsonObject { ["processors"] = new JsonArray(), ["physicalCores"] = null, ["logicalThreads"] = null },
        ["memory"] = new JsonObject { ["totalBytes"] = null },
        ["os"] = new JsonObject
        {
            ["description"] = RuntimeInformation.OSDescription,
            ["version"] = Environment.OSVersion.Version.ToString(),
            ["architecture"] = RuntimeInformation.OSArchitecture.ToString()
        },
        ["runtime"] = new JsonObject
        {
            ["dotnet"] = RuntimeInformation.FrameworkDescription,
            ["processArchitecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["launcherVersion"] = _launcherVersion,
            ["launcherFileVersion"] = _fileVersion
        },
        ["warnings"] = new JsonArray(JsonValue.Create("hardware_" + status))
    };

    internal JsonObject Normalize(string json)
    {
        if (json.Length > 65536)
            throw new JsonException("Hardware response too large");
        var raw = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 12 }) as JsonObject
            ?? throw new JsonException("Expected object");
        var result = Empty("partial");
        var warnings = new JsonArray();
        var gpus = (JsonArray)result["gpus"]!;
        foreach (var item in (raw["gpus"] as JsonArray ?? new JsonArray()).Take(16))
        {
            string? model = Model(item?["model"]);
            if (model is null || item?["pciDisplay"] is JsonValue pci && pci.TryGetValue<bool>(out bool physical) && !physical) continue;
            long? vram = Positive(item?["dedicatedMemoryBytes"]);
            // A 32-bit Win32_VideoController.AdapterRAM value is NOT dedicated VRAM: it wraps at 4 GiB.
            gpus.Add(new JsonObject
            {
                ["model"] = model,
                ["dedicatedMemoryBytes"] = vram,
                ["dedicatedMemoryGiB"] = vram is null ? null : Math.Round(vram.Value / 1073741824d, 2),
                ["memorySource"] = vram is null ? "unavailable" : "driver_registry_qword",
                // The 32-bit WMI value can wrap or clamp. Never present it as a second VRAM estimate.
                ["wmiAdapterRamReliable"] = false,
                ["memoryReason"] = vram is null ? "dedicated_memory_unknown_wmi_32bit_unreliable" : null
            });
            if (vram is null) warnings.Add("gpu_dedicated_memory_unavailable");
        }
        if (gpus.Count == 0) warnings.Add("gpu_unavailable");
        var primary = gpus.OfType<JsonObject>()
            .Where(g => !IsSoftwareDisplay(g["model"]!.GetValue<string>()))
            .OrderByDescending(g => Regex.IsMatch(g["model"]!.GetValue<string>(),
                @"(?i)\b(?:geforce|rtx|gtx|quadro|radeon\s+(?:rx|pro)\s*\d|arc(?:\(tm\))?\s+[ab]\d)"))
            .ThenByDescending(g => g["dedicatedMemoryBytes"]?.GetValue<long>() ?? 0)
            .FirstOrDefault();
        result["primaryGpu"] = primary?.DeepClone();
        result["primaryGpuDedicatedGib"] = primary?["dedicatedMemoryGiB"]?.DeepClone();
        result["primaryGpuReason"] = primary is null ? "no_physical_adapter" :
            gpus.Count == 1 ? "only_adapter" : "preferred_discrete_then_vram_not_verified_game_adapter";
        if (primary is null && gpus.Count > 0) warnings.Add("physical_gpu_unavailable");

        var processors = new JsonArray();
        foreach (var item in (raw["processors"] as JsonArray ?? new JsonArray()).Take(64))
        {
            string? model = Model(item?["model"]);
            if (model is null) continue;
            processors.Add(new JsonObject
            {
                ["model"] = model,
                ["physicalCores"] = Positive(item?["physicalCores"], 65536),
                ["logicalThreads"] = Positive(item?["logicalThreads"], 65536)
            });
        }
        long? Sum(string key) => processors.Count == 0 || processors.Any(p => p?[key] is null)
            ? null : processors.Sum(p => p![key]!.GetValue<long>());
        result["cpu"] = new JsonObject
        {
            ["processors"] = processors,
            ["physicalCores"] = Sum("physicalCores"),
            ["logicalThreads"] = Sum("logicalThreads")
        };
        if (processors.Count == 0 || Sum("physicalCores") is null || Sum("logicalThreads") is null)
            warnings.Add("cpu_unavailable_or_partial");
        long? ram = Positive(raw["totalMemoryBytes"]);
        result["memory"] = new JsonObject
        {
            ["totalBytes"] = ram,
            ["totalGiB"] = ram is null ? null : Math.Round(ram.Value / 1073741824d, 2)
        };
        if (ram is null) warnings.Add("memory_unavailable");
        // Never propagate arbitrary provider fields (PNP IDs, serials, users, paths, tokens, errors).
        result["warnings"] = warnings;
        result["partialReasons"] = new JsonArray(warnings.DistinctBy(n => n?.ToString())
            .Select(n => n?.DeepClone()).ToArray());
        result["collectionStatus"] = warnings.Count == 0 ? "complete" : "partial";
        return result;
    }

    private static long? Positive(JsonNode? node, long max = 1L << 50) =>
        node is JsonValue value && value.TryGetValue<long>(out long number) && number > 0 && number <= max ? number : null;

    private static string? Model(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (text.Length > 160 || text.Any(char.IsControl) || text.IndexOfAny(['\\', '/', ':', '=', '<', '>']) >= 0
            || Regex.IsMatch(text, @"\b(token|password|secret|serial|username|bearer|api.?key)\b", RegexOptions.IgnoreCase)) return null;
        return text;
    }

    internal static JsonObject Summarize(JsonObject hardware) => new()
    {
        ["collectionStatus"] = hardware["collectionStatus"]?.DeepClone(),
        ["sampledAtUtc"] = hardware["sampledAtUtc"]?.DeepClone(),
        ["primaryGpu"] = hardware["primaryGpu"]?.DeepClone(),
        ["primaryGpuDedicatedGib"] = hardware["primaryGpuDedicatedGib"]?.DeepClone(),
        ["primaryGpuReason"] = hardware["primaryGpuReason"]?.DeepClone(),
        ["partialReasons"] = hardware["partialReasons"]?.DeepClone(),
        ["gpus"] = hardware["gpus"]?.DeepClone(),
        ["cpu"] = hardware["cpu"]?.DeepClone(),
        ["memory"] = hardware["memory"]?.DeepClone(),
        ["warnings"] = hardware["warnings"]?.DeepClone()
    };

    private static async Task<string> QueryCimAsync(CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // Fixed, trusted system executable; no PATH lookup, user profile, shell or interpolated input.
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(CimScript)) }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        process.StandardInput.Close();
        using var registration = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        });
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellation);
        Task<string> errors = process.StandardError.ReadToEndAsync(cancellation);
        await Task.WhenAll(output, errors, process.WaitForExitAsync(cancellation)).ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException();
        return await output.ConfigureAwait(false);
    }

    // Select properties at source; PNPDeviceID is only used locally to match the adapter's 64-bit
    // driver memory value. It and the registry location never enter the serialized result.
    private const string CimScript = """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $gpus = @(); $cpus = @(); $ram = $null
        try {
            $gpus = @(Get-CimInstance Win32_VideoController -Property Name,AdapterRAM,PNPDeviceID -OperationTimeoutSec 2 | ForEach-Object {
                $memory = $null
                try {
                    $driver = (Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Enum\' + $_.PNPDeviceID) -Name Driver).Driver
                    if ($driver -match '^\{[0-9a-fA-F-]{36}\}\\\d{4}$') {
                        $key = Get-Item -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Control\Class\' + $driver)
                        try {
                            if ($key.GetValueKind('HardwareInformation.qwMemorySize') -eq [Microsoft.Win32.RegistryValueKind]::QWord) {
                                $candidate = [long]$key.GetValue('HardwareInformation.qwMemorySize')
                                if ($candidate -gt 0) { $memory = $candidate }
                            }
                        } finally { $key.Close() }
                    }
                } catch { }
                @{ model = $_.Name; pciDisplay = [bool]($_.PNPDeviceID -match '^PCI\\VEN_[0-9a-f]{4}&DEV_[0-9a-f]{4}'); dedicatedMemoryBytes = $memory; reportedAdapterRamBytes = [long]$_.AdapterRAM }
            })
        } catch { }
        try {
            $cpus = @(Get-CimInstance Win32_Processor -Property Name,NumberOfCores,NumberOfLogicalProcessors -OperationTimeoutSec 2 | ForEach-Object {
                @{ model = $_.Name; physicalCores = [long]$_.NumberOfCores; logicalThreads = [long]$_.NumberOfLogicalProcessors }
            })
        } catch { }
        try { $ram = [long](Get-CimInstance Win32_ComputerSystem -Property TotalPhysicalMemory -OperationTimeoutSec 2).TotalPhysicalMemory } catch { }
        @{ gpus = @($gpus); processors = @($cpus); totalMemoryBytes = $ram } | ConvertTo-Json -Compress -Depth 5
        """;
}
