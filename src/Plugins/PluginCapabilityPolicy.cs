using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI.Plugins;

/// <summary>The three player-controlled switches that still veto every per-plugin choice.</summary>
internal readonly record struct CapabilityGrants(bool AllowThemeOverrides, bool AllowMods, bool AllowStorage);

/// <summary>Read-only consent classification; never inferred without a stored record.</summary>
internal enum PluginCapabilityConsentState
{
    Granted,
    Revoked,
    Unset,
    IdentityMismatch,
}

/// <summary>Read-only host view; unavailable states stay explicit instead of guessed.</summary>
internal sealed record PluginCapabilityStatus(
    PluginCapabilityConsentState Consent,
    bool PluginFound,
    bool PluginEnabled,
    bool UserDisabled,
    bool LoadRejected,
    bool PolicyMigrated,
    bool MigratedThisSession,
    bool FailClosedOnLoad)
{
    internal bool IdentityMismatch => Consent == PluginCapabilityConsentState.IdentityMismatch;
    internal bool IdentityUnavailable { get; init; }
}

/// <summary>What a capability write actually achieved for a future restart.</summary>
internal enum PluginCapabilityWriteProtection
{
    Rejected,
    Saved,
    FailClosedPersisted,
    Unprotected,
}

internal sealed record PluginCapabilityWriteResult(
    bool Saved,
    bool RestartProtected,
    PluginCapabilityWriteProtection Protection);

/// <summary>
/// Binds capability checks to the live plugin session, not just a plugin id or
/// content identity. Disabling or reloading retires the old session token, so a
/// cached facade/service from the old instance cannot borrow the new one's grants.
/// </summary>
internal sealed class PluginCapabilitySessionRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<object, string> _active = new(ReferenceEqualityComparer.Instance);

    internal void Activate(object session, string identity)
    {
        string who = (identity ?? string.Empty).Trim();
        lock (_gate)
        {
            // Only one live session may hold a given content identity. A reload with
            // the same identity therefore retires the old instance immediately.
            foreach (object existing in _active
                         .Where(pair => string.Equals(pair.Value, who, StringComparison.Ordinal))
                         .Select(pair => pair.Key)
                         .ToList())
                _active.Remove(existing);
            _active[session] = who;
        }
    }

    internal void Deactivate(object session)
    {
        lock (_gate)
            _active.Remove(session);
    }

    internal bool IsActive(object? session, string identity)
    {
        if (session is null) return false;
        lock (_gate)
            return _active.TryGetValue(session, out string? active) &&
                   string.Equals(active, identity, StringComparison.Ordinal);
    }
}

internal sealed class PluginCapabilityRecord
{
    public string Identity { get; set; } = string.Empty;
    public Dictionary<string, bool> Grants { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class PluginCapabilityPolicyState
{
    public int Schema { get; set; }
    public Dictionary<string, PluginCapabilityRecord> Plugins { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore] internal bool Migrated => Schema >= 1;

    internal static bool IsGated(string? capability) =>
        capability is PluginCapabilities.ThemeOverride or PluginCapabilities.ModsLaunch or PluginCapabilities.StorageWrite;

    internal static string Canonical(string? capability) => (capability ?? string.Empty).Trim().ToLowerInvariant();
    internal static string CanonicalPlugin(string? pluginId) => (pluginId ?? string.Empty).Trim().ToLowerInvariant();

    internal void Normalize()
    {
        if (Plugins is null) Plugins = new(StringComparer.OrdinalIgnoreCase);
        var normalized = new Dictionary<string, PluginCapabilityRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Plugins)
        {
            string id = CanonicalPlugin(pair.Key);
            if (id.Length == 0 || pair.Value is null) continue;
            var grants = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var grant in pair.Value.Grants ?? [])
            {
                string cap = Canonical(grant.Key);
                if (IsGated(cap)) grants[cap] = grant.Value;
            }
            normalized[id] = new PluginCapabilityRecord
            {
                Identity = (pair.Value.Identity ?? string.Empty).Trim(),
                Grants = grants,
            };
        }
        Plugins = normalized;
        if (Schema < 0) Schema = 0;
    }

    internal void Migrate()
    {
        if (Schema >= 1) return;
        Schema = 1;
        Normalize();
    }

    internal void SetGrant(string pluginId, string capability, bool granted, string identity)
    {
        string id = CanonicalPlugin(pluginId);
        string cap = Canonical(capability);
        string who = (identity ?? string.Empty).Trim();
        if (id.Length == 0 || !IsGated(cap) || who.Length == 0) return;
        if (!Plugins.TryGetValue(id, out PluginCapabilityRecord? record) || record is null)
        {
            record = new PluginCapabilityRecord { Identity = who };
            Plugins[id] = record;
        }
        if (!string.Equals(record.Identity, who, StringComparison.Ordinal))
        {
            record = new PluginCapabilityRecord { Identity = who };
            Plugins[id] = record;
        }
        record.Grants[cap] = granted;
    }

    /// <summary>
    /// A capability removed from the manifest loses its stored choice, so adding it
    /// back later cannot revive a dormant true. Returns true when anything changed.
    /// </summary>
    internal bool PruneUndeclaredCapabilities(string pluginId, string identity,
        IEnumerable<string> declaredCapabilities)
    {
        if (!Migrated) return false;
        string id = CanonicalPlugin(pluginId);
        string who = (identity ?? string.Empty).Trim();
        if (id.Length == 0 || who.Length == 0 ||
            !Plugins.TryGetValue(id, out PluginCapabilityRecord? record) ||
            record is null || record.Identity.Length == 0 ||
            !string.Equals(record.Identity, who, StringComparison.Ordinal))
            return false;
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string capability in declaredCapabilities ?? Array.Empty<string>())
        {
            string cap = Canonical(capability);
            if (IsGated(cap)) declared.Add(cap);
        }
        bool changed = false;
        foreach (string cap in record.Grants.Keys.ToList())
        {
            if (declared.Contains(cap)) continue;
            record.Grants.Remove(cap);
            changed = true;
        }
        return changed;
    }

    internal PluginCapabilityConsentState GetConsentState(string pluginId, string capability, string identity)
    {
        if (!Migrated) return PluginCapabilityConsentState.Unset;
        string id = CanonicalPlugin(pluginId);
        string who = (identity ?? string.Empty).Trim();
        if (!Plugins.TryGetValue(id, out PluginCapabilityRecord? record) || record is null ||
            record.Identity.Length == 0 || who.Length == 0)
            return PluginCapabilityConsentState.Unset;
        if (!string.Equals(record.Identity, who, StringComparison.Ordinal))
            return PluginCapabilityConsentState.IdentityMismatch;
        if (!record.Grants.TryGetValue(Canonical(capability), out bool granted))
            return PluginCapabilityConsentState.Unset;
        return granted ? PluginCapabilityConsentState.Granted : PluginCapabilityConsentState.Revoked;
    }

    internal bool TryAllow(string pluginId, string capability, string identity, out string reason)
    {
        reason = string.Empty;
        if (!Migrated)
        {
            reason = "能力授权策略尚未建立";
            return false;
        }
        string id = CanonicalPlugin(pluginId);
        string who = (identity ?? string.Empty).Trim();
        if (!Plugins.TryGetValue(id, out PluginCapabilityRecord? record) || record is null)
        {
            reason = "插件尚未获得该能力授权";
            return false;
        }
        if (record.Identity.Length == 0 || who.Length == 0)
        {
            reason = "授权记录缺少身份证据，请重新授权";
            return false;
        }
        if (!string.Equals(record.Identity, who, StringComparison.Ordinal))
        {
            reason = "插件身份与授权时不一致，请重新授权";
            return false;
        }
        if (record.Grants.TryGetValue(Canonical(capability), out bool granted))
        {
            if (!granted) reason = "玩家已撤销该能力授权";
            return granted;
        }
        reason = "插件尚未获得该能力授权";
        return false;
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    internal string ToJson() => JsonSerializer.Serialize(this, IndentedJson);

    internal static PluginCapabilityPolicyState FromJson(string json)
    {
        var state = JsonSerializer.Deserialize<PluginCapabilityPolicyState>(json,
            CaseInsensitiveJson) ?? new PluginCapabilityPolicyState();
        state.Normalize();
        return state;
    }
}

internal static class PluginCapabilityPolicy
{
    internal static bool Decide(PluginManifest manifest, string capability, CapabilityGrants grants,
        out string reason) => Decide(manifest, capability, grants, null, string.Empty, out reason);

    internal static bool Decide(PluginManifest manifest, string capability, CapabilityGrants grants,
        PluginCapabilityPolicyState? state, string identity, out string reason)
    {
        reason = string.Empty;
        if (manifest is null)
        {
            reason = "插件清单缺失";
            return false;
        }
        if (string.IsNullOrWhiteSpace(capability))
        {
            reason = "能力名为空";
            return false;
        }
        if (PluginCapabilities.IsFree(capability))
            return true;
        if (!PluginCapabilities.IsKnown(capability))
        {
            reason = $"未知能力 {capability}";
            return false;
        }
        if (!manifest.HasCapability(capability))
        {
            reason = $"清单没有声明 {capability}";
            return false;
        }
        bool globalAllowed = capability switch
        {
            PluginCapabilities.ThemeOverride => grants.AllowThemeOverrides,
            PluginCapabilities.ModsLaunch => grants.AllowMods,
            PluginCapabilities.StorageWrite => grants.AllowStorage,
            _ => true,
        };
        if (!globalAllowed)
        {
            reason = capability switch
            {
                PluginCapabilities.ThemeOverride => "玩家在设置里关掉了「允许插件改主题」",
                PluginCapabilities.ModsLaunch => "玩家在设置里关掉了「允许插件挂载 Mod」",
                PluginCapabilities.StorageWrite => "玩家在设置里关掉了「允许插件写自己的数据目录」",
                _ => "全局开关拒绝了该能力",
            };
            return false;
        }
        if (!PluginCapabilityPolicyState.IsGated(capability))
            return true;
        if (state is null || !state.Migrated)
        {
            reason = "能力授权策略尚未建立";
            return false;
        }
        return state.TryAllow(manifest.Id, capability, identity, out reason);
    }
}

/// <summary>
/// Thread-safe persisted policy. A successful save is atomic. Failed grants roll
/// back the in-memory grant; failed revocations keep the revocation in force.
/// Each write reports whether restart protection actually exists: the marker
/// can itself fail to write, in which case the result is Unprotected and a UI
/// must not claim that restart is safe. Corrupt or missing policy data denies
/// gated capabilities instead of guessing consent.
/// </summary>
internal sealed class PluginCapabilityPolicyStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _failClosedPath;
    private PluginCapabilityPolicyState _state = new();
    private bool _failClosedOnLoad;
    private bool _migratedThisSession;
    private PluginCapabilityWriteResult _lastWriteResult =
        new(true, true, PluginCapabilityWriteProtection.Saved);

    internal PluginCapabilityPolicyStore(string path, string failClosedPath)
    {
        _path = path;
        _failClosedPath = failClosedPath;
    }

    internal bool Migrated { get { lock (_gate) return _state.Migrated; } }
    internal bool FailClosedOnLoad { get { lock (_gate) return _failClosedOnLoad; } }
    internal bool MigratedThisSession { get { lock (_gate) return _migratedThisSession; } }
    internal PluginCapabilityWriteResult LastWriteResult { get { lock (_gate) return _lastWriteResult; } }

    internal void Load()
    {
        lock (_gate)
        {
            _failClosedOnLoad = false;
            _migratedThisSession = false;
            _lastWriteResult = new(true, true, PluginCapabilityWriteProtection.Saved);
            try
            {
                if (File.Exists(_failClosedPath) || Directory.Exists(_failClosedPath))
                {
                    _state = new PluginCapabilityPolicyState { Schema = 1 };
                    _failClosedOnLoad = true;
                    return;
                }
                if (!File.Exists(_path))
                {
                    _state = new PluginCapabilityPolicyState();
                    return;
                }
                _state = PluginCapabilityPolicyState.FromJson(File.ReadAllText(_path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or JsonException or InvalidDataException or ArgumentException)
            {
                _state = new PluginCapabilityPolicyState { Schema = 1 };
                _failClosedOnLoad = true;
            }
        }
    }

    internal bool Migrate()
    {
        lock (_gate)
        {
            if (_state.Migrated) return true;
            _state.Migrate();
            PluginCapabilityWriteResult result = SaveLocked();
            _migratedThisSession = result.Saved;
            _lastWriteResult = result;
            return result.Saved;
        }
    }

    internal bool SetGrant(string pluginId, string capability, bool granted, string identity) =>
        SetGrantWithResult(pluginId, capability, granted, identity).Saved;

    internal PluginCapabilityWriteResult SetGrantWithResult(string pluginId, string capability,
        bool granted, string identity)
    {
        lock (_gate)
        {
            string? previous = granted ? _state.ToJson() : null;
            _state.SetGrant(pluginId, capability, granted, identity);
            PluginCapabilityWriteResult result = SaveLocked();
            if (!result.Saved && granted)
                _state = PluginCapabilityPolicyState.FromJson(previous!);
            _lastWriteResult = result;
            return result;
        }
    }

    internal PluginCapabilityWriteResult PruneUndeclaredCapabilities(string pluginId, string identity,
        IEnumerable<string> declaredCapabilities)
    {
        lock (_gate)
        {
            if (!_state.PruneUndeclaredCapabilities(pluginId, identity, declaredCapabilities))
                return new PluginCapabilityWriteResult(true, true, PluginCapabilityWriteProtection.Saved);
            PluginCapabilityWriteResult result = SaveLocked();
            _lastWriteResult = result;
            return result;
        }
    }

    internal PluginCapabilityConsentState GetConsentState(string pluginId, string capability, string identity)
    {
        lock (_gate)
            return _state.GetConsentState(pluginId, capability, identity);
    }

    internal bool? GetChoice(string pluginId, string capability, string identity)
    {
        lock (_gate)
        {
            PluginCapabilityConsentState consent = _state.GetConsentState(pluginId, capability, identity);
            return consent switch
            {
                PluginCapabilityConsentState.Granted => true,
                PluginCapabilityConsentState.Revoked => false,
                _ => null,
            };
        }
    }

    internal bool Decide(PluginManifest manifest, string capability, CapabilityGrants grants,
        string identity, out string reason)
    {
        lock (_gate)
            return PluginCapabilityPolicy.Decide(manifest, capability, grants, _state, identity, out reason);
    }

    private PluginCapabilityWriteResult SaveLocked()
    {
        string temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            string? directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(temp, _state.ToJson());
            File.Move(temp, _path, overwrite: true);
            if (File.Exists(_failClosedPath) || Directory.Exists(_failClosedPath)) File.Delete(_failClosedPath);
            _failClosedOnLoad = false;
            return new PluginCapabilityWriteResult(true, true, PluginCapabilityWriteProtection.Saved);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            try
            {
                string? directory = Path.GetDirectoryName(_failClosedPath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(_failClosedPath, "fail-closed\n");
            }
            catch (Exception markerError) when (markerError is IOException or UnauthorizedAccessException
                                                    or ArgumentException or NotSupportedException)
            {
            }
            bool markerPresent = File.Exists(_failClosedPath) || Directory.Exists(_failClosedPath);
            _failClosedOnLoad = markerPresent;
            return markerPresent
                ? new PluginCapabilityWriteResult(false, true, PluginCapabilityWriteProtection.FailClosedPersisted)
                : new PluginCapabilityWriteResult(false, false, PluginCapabilityWriteProtection.Unprotected);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException) { }
        }
    }
}
