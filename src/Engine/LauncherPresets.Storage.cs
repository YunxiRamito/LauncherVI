using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherVI.Engine;

internal static partial class LauncherPresets
{
    private static string LocalDirectory => Path.Combine(LauncherPaths.DataDir, "workshop-presets");

    // Keep the original bytes in memory only, so rollback preserves comments, BOM and line endings.
    private sealed record Document(string Root, string Path, byte[]? Original, PortIniDocument Ini)
    {
        internal static Document Read(string path, PortIniStorageSpec? spec, string? installDir)
        {
            if (path.Length == 0) return new("", "", null, new());
            string root = LauncherPaths.DataDir;
            if (spec?.BaseDir == "localAppData")
                root = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "revictory");
            else if (spec?.BaseDir == "installDir" && !LauncherPaths.IsInside(root, path))
                root = installDir ?? "";
            CheckFile(root, path);
            byte[]? raw = ReadBytes(path);
            string content = raw is null ? "" : new UTF8Encoding(false, true).GetString(raw).TrimStart('\uFEFF');
            return new(root, path, raw, PortIniDocument.Parse(content, spec?.Delimiter ?? " = "));
        }

        private static byte[]? ReadBytes(string path)
        {
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length > 2 * 1024 * 1024) throw new InvalidDataException();
                byte[] bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                return bytes;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        }

        internal void Commit()
        {
            CheckFile(Root, Path);
            byte[]? now = ReadBytes(Path);
            if ((now is null) != (Original is null) || !now.AsSpan().SequenceEqual(Original))
                throw new InvalidOperationException("Configuration changed after preview.");
            Ini.SaveAtomic(Path);
        }

        internal void Undo()
        {
            CheckFile(Root, Path);
            // Another program may have changed or removed the file after our commit.
            // Never roll that edit back as if it were still this transaction's output.
            if (ReadBytes(Path) is not { } current || !current.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(Ini.Serialize())))
                throw new IOException("Configuration changed during rollback.");
            if (Original is null) { File.Delete(Path); return; }
            LauncherPaths.WriteAllTextAtomic(Path, Encoding.UTF8.GetString(Original));
        }
    }

    private static void CheckFile(string root, string path)
    {
        if (string.IsNullOrEmpty(root) || !LauncherPaths.IsInside(root, path)
            || LauncherPaths.HasReparsePoint(root, Path.GetDirectoryName(path)!)
            || (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException("Unsafe configuration path.");
    }

    private sealed record State(PresetData Data, PortLaunchProfile Profile, Document SettingsFile, Document ControlsFile,
        ControlsIniDocument Controls, IReadOnlyDictionary<string, string> Stored, bool Shared)
    {
        internal PortIniDocument Ini => SettingsFile.Ini;

        internal string Stamp(PresetData source)
        {
            // Include original bytes, including unrecognised keys that are deliberately absent from the transfer DTO.
            byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Data, Source = source, Shared, Settings = SettingsFile.Path, Bindings = ControlsFile.Path,
                // Changing a pin can leave the effective value identical. Include local state
                // in the transient digest, never in the preset or the backup payload.
                Stored,
                Catalogue = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(LauncherPortProfiles.BuiltInProfiles),
                LastSettingsWrite = File.GetLastWriteTimeUtc(LauncherPaths.SettingsFile),
                OriginalSettings = SettingsFile.Original is null ? null : SHA256.HashData(SettingsFile.Original),
                OriginalBindings = ControlsFile.Original is null ? null : SHA256.HashData(ControlsFile.Original),
            });
            return Convert.ToHexString(SHA256.HashData(encoded));
        }

        internal void Set(Field field, string value, bool pinSupported, Dictionary<string, string?> pending)
        {
            if (field.Action is { } action)
            {
                string section = action.Section.Length > 0 ? action.Section : Controls.KeysSection;
                if (Same(value, field.DefaultBinding)) Controls.BackingIni.Remove(section, action.Key);
                else Controls.SetBinding(action.Key, value, section);
                return;
            }

            var option = field.Option!;
            string key = option.TargetKey.Length == 0 ? field.Key : option.TargetKey;
            if (field.Target == "ini" && GameSettingPins.CanPin(Profile, option))
            {
                bool pin = pinSupported && field.CanPin(this, value);
                GameSettingPins.SetPin((_, name, setting) => pending[name] = setting,
                    Data.RepositoryId, Profile, option, pin ? value : null);
                if (pin) return;
            }
            bool toggle = LauncherPortProfiles.IsBooleanKind(option.Kind);
            if (toggle && option.IsIniBacked)
                value = option.DefaultValue.ToLowerInvariant() switch
                {
                    "0" or "1" => value == "true" ? "1" : "0",
                    "on" or "off" => value == "true" ? "on" : "off",
                    _ => value,
                };
            if (field.Target == "ini")
                Ini.SetOrElide(option.Section, key, value, option.DefaultValue, Profile.Storage.SettingsIni!.ElideDefault);
            else if (field.Target == "controls-ini")
                Controls.SetSetting(key, value, option.Section, option.DefaultValue, Profile.Storage.ControlsIni!.ElideDefault);
            else
            {
                bool reset = toggle ? LauncherPortProfiles.IsTruthy(option.DefaultValue) == (value == "true")
                    : value == option.DefaultValue || (value.Length == 0 && option.Nullable);
                pending[field.Key] = reset ? null : value;
            }
        }
    }

    private static State? ReadState()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo) || Same(repo, "local")) return null;
        var installed = settings.FindInstalled(repo);
        var record = (LauncherRuntime.RepositoryCatalog ?? LauncherRepositoryContractCache.LoadOffline())?.Find(repo);
        string build = settings.Ui.SelectedVersion.Length > 0 ? settings.Ui.SelectedVersion
            : installed?.Version ?? record?.LatestCompatible?.Name ?? "";
        if (string.IsNullOrWhiteSpace(build)) return null;
        var version = record?.Versions.FirstOrDefault(v => Same(v.Name, build)) ?? new RepositoryVersion { Name = build };
        string? dir = installed?.PortDir;
        var profile = LauncherPortProfiles.ResolveForRepo(repo, version, record, dir);
        if (profile is null || LauncherPortProfiles.FindById(profile.Id) is not { } basis) return null;

        // A version override may narrow the option set. It cannot redirect a preset to another file.
        string settingsPath = LauncherPortIniStore.ResolveSettingsIniPath(basis, installDir: dir);
        string controlsPath = LauncherPortIniStore.ResolveControlsIniPath(basis, installDir: dir);
        if (!Same(settingsPath, LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: dir))
            || !Same(controlsPath, LauncherPortIniStore.ResolveControlsIniPath(profile, installDir: dir))) return null;
        var ini = Document.Read(settingsPath, basis.Storage.SettingsIni, dir);
        bool allowControls = basis.Storage.ControlsIni?.BaseDir != "installDir" ||
            installed is not null && Same(installed.Version, build) && !string.IsNullOrWhiteSpace(dir);
        var bindings = Document.Read(allowControls ? controlsPath : "", basis.Storage.ControlsIni, dir);
        var spec = profile.Storage.ControlsIni;
        var controls = new ControlsIniDocument(bindings.Path, bindings.Ini, spec?.KeysSection ?? "",
            profile.KeybindSchema?.Groups.SelectMany(g => g.Actions).Where(a => a.WriteNoneWhenEmpty).Select(a => a.Key),
            spec?.UnboundToken ?? "none");
        var data = new PresetData(1, repo, build, profile.Id, new(StringComparer.Ordinal));
        // PortProfileValues are repository-wide and INIs under the data directory can span repositories.
        bool shared = record?.Versions.Count > 1 || installed is not null && !Same(installed.Version, build)
            || settingsPath.Length > 0 || bindings.Path.Length > 0 && spec?.BaseDir != "installDir";
        var state = new State(data, profile, ini, bindings, controls, settings.PortProfileValuesFor(repo), shared);
        foreach (var field in Schema(profile).Values)
        {
            if (field.Target == "ini" && settingsPath.Length == 0 ||
                field.Target == "controls-ini" && bindings.Path.Length == 0) continue;
            if (!Schema(basis).ContainsKey(field.Key)) continue;
            string value = field.Read(state);
            if (CanUse(basis, profile, field.Key, value)) data.Settings.Add(field.Key, value);
        }
        return Valid(data) ? state : null;
    }

    internal static void Apply(PresetPreview preview, IEnumerable<string> keys, bool pinSupported = false)
    {
        using var lease = LauncherRuntime.PortOperation.TryEnter();
        if (lease is null || Mcp.McpToolHelpers.DetectRunningGameProcesses(LauncherRuntime.Settings).Running)
            throw new InvalidOperationException("The game or another port operation is running.");
        State state = ReadState() ?? throw new InvalidOperationException();
        var source = preview.Source;
        if (!Valid(source) || !SameFamily(source, state.Data) || state.Stamp(source) != preview.Stamp ||
            LauncherPortProfiles.FindById(source.EndpointId) is not { } from)
            throw new InvalidOperationException("Preset or target changed after preview.");

        var changes = new List<Field>();
        foreach (string key in keys.Distinct(StringComparer.Ordinal))
        {
            if (!source.Settings.TryGetValue(key, out string? next) || !state.Data.Settings.TryGetValue(key, out string? old)
                || !CanUse(from, state.Profile, key, next)) throw new InvalidDataException();
            var field = Schema(state.Profile)[key];
            if (next != old || field.IsPinned(state) != (pinSupported && field.CanPin(state, next))) changes.Add(field);
        }
        if (changes.Count == 0) return;

        // Backups are per-selection. Recovering one never rewrites unrelated settings or arbitrary private values.
        Store("", state.Data with { Settings = changes.ToDictionary(f => f.Key, f => state.Data.Settings[f.Key]) }, true);
        var pending = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in changes)
            state.Set(field, source.Settings[field.Key], pinSupported, pending);
        var original = pending.Where(pair => state.Stored.GetValueOrDefault(pair.Key) != pair.Value)
            .ToDictionary(pair => pair.Key, pair => state.Stored.GetValueOrDefault(pair.Key));
        var committed = new Stack<Document>();
        try
        {
            foreach (var (target, file) in new[] { ("ini", state.SettingsFile), ("controls-ini", state.ControlsFile) })
            {
                if (!changes.Any(f => f.Target == target && !(pinSupported && f.CanPin(state, source.Settings[f.Key]))))
                    continue;
                file.Commit();
                committed.Push(file);
            }
            string repo = state.Data.RepositoryId;
            // A slider or editor elsewhere may have uncommitted changes. Commit only this selection.
            if (original.Count > 0 && !LauncherSettingsStore.TryCommit(draft =>
            {
                var disk = draft.PortProfileValuesFor(repo);
                var live = LauncherRuntime.Settings.PortProfileValuesFor(repo);
                if (original.Any(p => disk.GetValueOrDefault(p.Key) != p.Value ||
                                      live.GetValueOrDefault(p.Key) != p.Value)) return false;
                foreach (var key in original.Keys)
                    draft.SetPortProfileValue(repo, key, pending[key]);
                return draft.PortProfileValues.Count <= 64 && draft.PortProfileValuesFor(repo).Count <= 256;
            }, (live, draft) =>
            {
                var saved = draft.PortProfileValuesFor(repo);
                foreach (var key in original.Keys)
                    live.SetPortProfileValue(repo, key, saved.GetValueOrDefault(key));
            }))
                throw new IOException("Could not persist launcher settings.");
        }
        catch
        {
            List<Exception> failures = [];
            foreach (var file in committed)
                try { file.Undo(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { failures.Add(e); }
            if (failures.Count > 0) throw new AggregateException("Rollback failed. Use the local backup.", failures);
            throw;
        }
    }

    internal static void SaveLocal(string name, PresetData data)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl)
            || Capture() is not { } current || Compatibility(data, current) != "exact"
            || data.Settings.Any(pair => current.Settings.GetValueOrDefault(pair.Key) != pair.Value))
            throw new InvalidDataException();
        Store(name.Trim(), data, false);
    }

    private static string LocalFile(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException();
        string path = Path.Combine(LocalDirectory, id + ".json");
        CheckFile(LauncherPaths.DataDir, path);
        return path;
    }

    private static void Store(string name, PresetData data, bool backup)
    {
        string id = Guid.NewGuid().ToString("N");
        var item = new LocalPreset(id, name, data, backup, DateTimeOffset.UtcNow);
        LauncherPaths.WriteAllTextAtomic(LocalFile(id), JsonSerializer.Serialize(item));
    }

    internal static IReadOnlyList<LocalPreset> ListLocal()
    {
        var items = new List<LocalPreset>();
        if (!Directory.Exists(LocalDirectory) || LauncherPaths.HasReparsePoint(LauncherPaths.DataDir, LocalDirectory))
            return items;
        foreach (string path in Directory.EnumerateFiles(LocalDirectory, "*.json"))
        {
            try
            {
                string id = Path.GetFileNameWithoutExtension(path);
                if (!Guid.TryParseExact(id, "N", out _) || new FileInfo(LocalFile(id)).Length > 256 * 1024) continue;
                var item = JsonSerializer.Deserialize<LocalPreset>(File.ReadAllText(path));
                if (item is { Name.Length: <= 120 } && item.Id == id && Valid(item.Data)) items.Add(item);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                // One damaged entry should not hide older recovery points.
            }
        }
        return items.OrderByDescending(i => i.CreatedAt).ToArray();
    }

    internal static void DeleteLocal(string id) => File.Delete(LocalFile(id));
}
