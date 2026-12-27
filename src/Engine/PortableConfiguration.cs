using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace LauncherVI.Engine;

// Transfer a positive list of scalar fields. Never serialize LauncherSettings, even to a local folder.
internal sealed record PortableConfiguration(string Scope, Dictionary<string, string> Values,
    string Repository = "", string Build = "", string Profile = "")
{
    internal const string Preferences = "preferences", Graphics = "graphics", Game = "game";
    private const string Prefix = "LVI1-";
    private const int MaxBytes = 128 * 1024;
    internal const int MaxCodeLength = (MaxBytes + 2) / 3 * 4 + 5;

    internal sealed record Field(string Key, string Label, Func<LauncherSettings, string> Read,
        Action<LauncherSettings, string> Write, Func<string, bool> Accept,
        (string Key, string Value)[]? Options = null)
    {
        internal string Display(string value, Func<string, string> text)
        {
            if (value is "true" or "false") return text(value == "true" ? "scoutDbOn" : "scoutDbOff");
            if (Options?.FirstOrDefault(item => item.Value == value).Key is { } key) return text(key);
            if (Key == "fps" && value == "1000") return text("launchParamsFpsUnlimited");
            return value;
        }
    }

    private static Field Toggle(string key, string label, Func<LauncherSettings, bool> read,
        Action<LauncherSettings, bool> write) => new(key, label,
            s => read(s) ? "true" : "false", (s, v) => write(s, v == "true"), v => v is "true" or "false");

    private static Field Number(string key, string label, Func<LauncherSettings, int> read,
        Action<LauncherSettings, int> write, int min, int max, Func<int, bool>? allowed = null) => new(key, label,
            s => read(s).ToString(CultureInfo.InvariantCulture), (s, v) => write(s, int.Parse(v, CultureInfo.InvariantCulture)),
            v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                && n >= min && n <= max && (allowed?.Invoke(n) ?? true) && n.ToString(CultureInfo.InvariantCulture) == v);

    private static readonly Field[] PreferencesFields =
    [
        Toggle("logMode", "consoleLogMode", s => s.Ui.LogMode, (s, v) => s.Ui.LogMode = v),
        Toggle("precompile", "precompileOnLaunchLabel", s => s.Precompile.OnLaunch, (s, v) => s.Precompile.OnLaunch = v),
        Toggle("quiet", "noticeQuietMode", s => s.Notifications.Quiet, (s, v) => s.Notifications.Quiet = v),
        Toggle("fullscreen", "noticeFullscreen", s => s.Notifications.AvoidFullscreen, (s, v) => s.Notifications.AvoidFullscreen = v),
        Toggle("message", "noticeSound", s => s.Notifications.MessageSound, (s, v) => s.Notifications.MessageSound = v),
        Toggle("mention", "noticeMentionSound", s => s.Notifications.MentionSound, (s, v) => s.Notifications.MentionSound = v),
        Toggle("scout", "noticeScoutSound", s => s.Notifications.ScoutSound, (s, v) => s.Notifications.ScoutSound = v),
        Number("volume", "noticeVolume", s => s.Notifications.Volume, (s, v) => s.Notifications.Volume = v, 0, 100),
    ];

    private static readonly Field[] GraphicsFields =
    [
        new("res", "launchParamsResolution", s => s.Params.Res, (s, v) => s.Params.Res = v,
            LauncherOptionSets.ResValues.Contains, LauncherOptionSets.Resolutions),
        new("dlss", "launchParamsDlss", s => s.Params.Dlss, (s, v) => s.Params.Dlss = v,
            LauncherOptionSets.DlssValues.Contains, LauncherOptionSets.DlssModes),
        new("fgType", "launchParamsFramegen", s => s.Params.FgType, (s, v) => s.Params.FgType = v,
            LauncherOptionSets.FgTypeValues.Contains, LauncherOptionSets.FgTypes),
        Number("framegen", "launchParamsFramegenMultiplier", s => s.Params.Framegen, (s, v) =>
        {
            s.Params.Framegen = v;
            s.Params.FramegenReady = v > 0;
        }, 0, 6, n => LauncherOptionSets.FramegenMultipliers.Any(item => item.Value == n)),
        Number("fps", "launchParamsFpsLimit", s => s.Params.Fps, (s, v) => s.Params.Fps = v, 30, 1000),
        new("rt", "launchParamsRayTracing", s => s.Params.RayTracing, (s, v) => s.Params.RayTracing = v,
            LauncherOptionSets.RayTracingValues.Contains, LauncherOptionSets.RayTracingModes),
        new("texture", "launchParamsTextureQuality", s => s.Params.TextureQuality, (s, v) => s.Params.TextureQuality = v,
            LauncherOptionSets.TextureQualityValues.Contains, LauncherOptionSets.TextureQualityModes),
        new("vsync", "launchParamsVSync", s => s.Params.VSync, (s, v) => s.Params.VSync = v,
            LauncherOptionSets.VSyncValues.Contains, LauncherOptionSets.VSyncModes),
        Toggle("seriesS", "launchParamsSeriesSTitle", s => s.Params.SeriesS, (s, v) => s.Params.SeriesS = v),
    ];

    internal static IReadOnlyList<Field> Fields(string scope) => scope switch
    {
        Preferences => PreferencesFields, Graphics => GraphicsFields, _ => throw new InvalidDataException()
    };

    internal static PortableConfiguration Capture(LauncherSettings settings, string scope) =>
        new(scope, Fields(scope).ToDictionary(f => f.Key, f => f.Read(settings), StringComparer.Ordinal));

    // The current process can still hold a valid in-memory view after another process has saved settings.
    // Refuse to publish that view until the user reloads, even if the shared copy itself has not changed.
    internal static bool IsLocalRevisionCurrent()
    {
        var saved = LauncherSettingsStore.Load(persistMigration: false).DiskRevision;
        return saved == LauncherSettingsStore.Current.DiskRevision &&
            (saved is not null || !File.Exists(LauncherPaths.SettingsFile));
    }

    internal PresetData Preset() => new(1, Repository, Build, Profile, Values);

    private void Validate()
    {
        if (Scope == Game)
        {
            if (!LauncherPresets.IsPortablePreset(Preset())) throw new InvalidDataException();
            return;
        }
        var fields = Fields(Scope);
        if (Repository != "" || Build != "" || Profile != "" || Values.Count != fields.Count ||
            fields.Any(f => !Values.TryGetValue(f.Key, out var value) || !f.Accept(value)))
            throw new InvalidDataException();
    }

    internal bool TryApply(PortableConfiguration before)
    {
        Validate();
        if (before.Scope != Scope || Scope == Game) return false;
        var fields = Fields(Scope);
        var edits = fields.Where(f => before.Values[f.Key] != Values[f.Key]).ToArray();
        return edits.Length > 0 && LauncherSettingsStore.TryCommit(draft =>
        {
            var live = LauncherSettingsStore.Current;
            if (fields.Any(f => f.Read(live) != before.Values[f.Key] || f.Read(draft) != before.Values[f.Key])) return false;
            var previous = Scope == Graphics ? draft.Params.Clone() : null;
            foreach (var field in edits) field.Write(draft, Values[field.Key]);
            if (previous != null) draft.SyncFollowingProfiles(previous);
            return true;
        }, (live, draft) =>
        {
            var previous = Scope == Graphics ? live.Params.Clone() : null;
            foreach (var field in edits) field.Write(live, field.Read(draft));
            if (previous != null) live.SyncFollowingProfiles(previous);
        });
    }

    internal byte[] Encode()
    {
        Validate();
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = 1, scope = Scope, repository = Repository, build = Build, profile = Profile, values = Values,
        });
        if (data.Length > MaxBytes) throw new InvalidDataException();
        return data;
    }

    internal static PortableConfiguration Decode(byte[] bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 6 ||
            !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.Number ||
            !format.TryGetInt32(out int version) || version != 1 ||
            !root.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException();

        string Read(string key) => root.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()! : throw new InvalidDataException();
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in values.EnumerateObject())
        {
            if (item.Value.ValueKind != JsonValueKind.String || data.Count >= 512 ||
                !data.TryAdd(item.Name, item.Value.GetString()!)) throw new InvalidDataException();
        }
        var result = new PortableConfiguration(Read("scope"), data, Read("repository"), Read("build"), Read("profile"));
        result.Validate();
        return result;
    }

    internal string ShareCode()
    {
        var bytes = Encode();
        byte[] buffer = new byte[BrotliEncoder.GetMaxCompressedLength(bytes.Length)];
        if (!BrotliEncoder.TryCompress(bytes, buffer, out int count, quality: 4, window: 18) || count > MaxBytes)
            throw new InvalidDataException();
        return Prefix + Convert.ToBase64String(buffer, 0, count);
    }

    internal static PortableConfiguration ParseCode(string code)
    {
        if (code.Length > MaxCodeLength || !code.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidDataException();
        byte[] compressed = Convert.FromBase64String(code[Prefix.Length..]);
        var destination = new byte[MaxBytes];
        using var decoder = new BrotliDecoder();
        if (decoder.Decompress(compressed, destination, out int consumed, out int written) != OperationStatus.Done ||
            consumed != compressed.Length) throw new InvalidDataException();
        return Decode(destination[..written]);
    }

    internal static byte[] ReadFile(string path)
    {
        // A cloud placeholder may itself be a reparse point. Reject links, not hydrated cloud files.
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".lviconfig", StringComparison.OrdinalIgnoreCase) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) && new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException();
        using var file = File.OpenRead(path);
        if (file.Length > MaxBytes) throw new InvalidDataException();
        var data = new byte[checked((int)file.Length)];
        file.ReadExactly(data);
        return data;
    }

    // The caller passes the exact bytes previewed for a sync replacement. An export never replaces an existing file.
    internal void Publish(string path, byte[]? expected)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".lviconfig", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var bytes = Encode();
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file) file.Write(bytes);
            if (expected is null) File.Move(temporary, path);
            else
            {
                // Only one local launcher may compare and publish this destination at a time.
                // A provider may still generate its own conflict copy for simultaneous offline edits.
                using var lease = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
                if (!ReadFile(path).AsSpan().SequenceEqual(expected)) throw new IOException();
                File.Replace(temporary, path, null);
            }
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
