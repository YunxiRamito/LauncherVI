using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// Shared per-window change notifier for <see cref="IModBridgeService"/>.
/// Isolates subscriber exceptions so one plugin never blocks another.
/// </summary>
internal sealed class PluginModBridgeBus
{
    internal PluginModStatusCache Status { get; } = new();

    public event EventHandler? Changed;

    internal void RaiseChanged()
    {
        Status.Clear();
        var handlers = Changed;
        if (handlers is null)
            return;

        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler)d)(this, EventArgs.Empty);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"IModBridgeService.Changed 处理失败：{error.Message}");
            }
        }
    }
}

/// <summary>Per-plugin facade over the window's Workshop Mod bridge (contract v10).</summary>
internal sealed class PluginModBridgeService : IModBridgeService
{
    private readonly Func<IPluginHostBridge> _bridge;
    private readonly PluginModBridgeBus _bus;

    internal PluginModBridgeService(Func<IPluginHostBridge> bridge, PluginModBridgeBus bus)
    {
        _bridge = bridge;
        _bus = bus;
    }

    internal Task<ModBridgeSnapshot> GetModStatusAsync(string modId, CancellationToken cancellation)
    {
        string id = (modId ?? string.Empty).Trim();
        return id.Length == 0 ? Task.FromResult(new ModBridgeSnapshot()) :
            _bus.Status.ReadAsync(id, _bridge().GetModStatusAsync, Environment.TickCount64, cancellation);
    }

    public ModBridgeSnapshot GetModStatus(string modId)
    {
        string normalized = (modId ?? string.Empty).Trim();
        return normalized.Length == 0 ? new ModBridgeSnapshot() :
            _bus.Status.Read(normalized, _bridge().GetModStatus, Environment.TickCount64);
    }

    public event EventHandler? Changed
    {
        add => _bus.Changed += value;
        remove => _bus.Changed -= value;
    }

    public void OpenWorkshopMod(string modId)
    {
        string normalized = (modId ?? string.Empty).Trim();
        if (normalized.Length == 0)
            return;
        _bridge().OpenWorkshopMod(normalized);
    }

    public void OpenInstalledMods(string? modId = null) =>
        _bridge().OpenInstalledMods(string.IsNullOrWhiteSpace(modId) ? null : modId.Trim());

    public async Task<ModBridgeActionResult> RequestRepairModAsync(string modId, CancellationToken cancellation = default)
    {
        string normalized = (modId ?? string.Empty).Trim();
        if (normalized.Length == 0)
            return new ModBridgeActionResult(false, "Missing modId.");
        var result = await _bridge().RequestRepairModAsync(normalized, cancellation).ConfigureAwait(false);
        _bus.Status.Clear();
        return result;
    }
}
