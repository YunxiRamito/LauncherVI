using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed partial record ModMenu
{
    internal sealed record Binding(string File, string Format, string Section, string Key, string TrueValue, string FalseValue,
        bool InitializeStorage = false, bool Indexed = false);
    private sealed record Target(string Root, string Build, string Label, Field[] Fields);
    private sealed record Profile(string Id, string Version, string Sha256, string Anchor, JsonElement Menu,
        string? LocalAppData = null, bool LegacyExtra = false, string? Title = null,
        Dictionary<string, string>? CompatibleReleases = null, bool ScriptStorage = false, string? IndexedChoice = null);
    private static readonly Lazy<Profile[]> Profiles = new(() =>
    {
        using var stream = typeof(ModMenu).Assembly.GetManifestResourceStream("LauncherVI.ModConfigProfiles")
            ?? throw new InvalidDataException();
        return JsonSerializer.Deserialize<Profile[]>(stream, Options) ?? throw new InvalidDataException();
    });

    private static Binding ParseBinding(JsonElement node, string type)
    {
        var props = new Dictionary<string, string>();
        foreach (var p in node.EnumerateObject())
            if (p.Name is not ("file" or "format" or "section" or "key" or "trueValue" or "falseValue") ||
                p.Value.GetString() is not { Length: > 0 } text || !props.TryAdd(p.Name, text)) throw new JsonException();
        string format = props["format"], file = props["file"], section = props.GetValueOrDefault("section", "");
        static bool Token(string s) => Regex.IsMatch(s, @"\A[a-zA-Z0-9_-]{1,64}\z");
        string name = Path.GetFileName(file).ToLowerInvariant();
        if (format is not ("ini" or "txt" or "json" or "toml") || file.Length > 160 ||
            !file.Split('/').All(s => ValidPathSegment(s) && Regex.IsMatch(s, @"\A[a-zA-Z0-9_.-]{1,64}\z")) ||
            !name.EndsWith("." + format, StringComparison.Ordinal) || name is "manifest.json" or "package.json" ||
            name.EndsWith(".vi-menu.json", StringComparison.Ordinal) || name.EndsWith(".runtimeconfig.json", StringComparison.Ordinal) ||
            name.EndsWith(".deps.json", StringComparison.Ordinal) || !Token(props["key"]) ||
            section.Length > 0 && (format == "txt" || section.Split('.').Length > (format == "ini" ? 1 : 8) ||
                !section.Split('.').All(Token))) throw new JsonException();

        string yes = props.GetValueOrDefault("trueValue", "true"), no = props.GetValueOrDefault("falseValue", "false");
        if (props.ContainsKey("trueValue") || props.ContainsKey("falseValue"))
            if (type != "toggle" || !props.ContainsKey("trueValue") || !props.ContainsKey("falseValue") ||
                (yes, no) is not (("true", "false") or ("1", "0") or ("on", "off") or ("yes", "no"))) throw new JsonException();
        return new(file, format, section, props["key"], yes, no);
    }

    private static ModMenu ParseMenu(string id, JsonElement root)
    {
        CheckProperties(root);
        if (root.GetProperty("schema").GetInt32() != 1) throw new JsonException();
        var fields = ParseFields(root.GetProperty("fields"), new FieldLimits());
        ValidateConditions(fields);
        ValidateScripts(fields);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in EnumerateFields(fields))
            if (field.Config is { } c && !seen.Add($"{c.File}/{c.Section}/{c.Key}")) throw new JsonException();
        return new(id, fields);
    }

    private Target[] Targets { get; init; } = [];
    private string? ConfigRoot { get; init; }
    // null denotes a package declaration. Compatible releases share their reviewed profile's version.
    private string? ProfileVersion { get; init; }
    internal string? ExtraSnapshot { get; private init; }

    // A declaration or anchor can disappear even if the installation ledger is unchanged.
    // Compare the verified destinations without replacing a form's original file snapshots.
    internal bool HasSameTargets(ModMenu? other) => other is not null && Id == other.Id && ProfileVersion == other.ProfileVersion &&
        ExtraSnapshot == other.ExtraSnapshot && Targets.Select(t => (t.Root, t.Build))
            .SequenceEqual(other.Targets.Select(t => (t.Root, t.Build)));

    private static ModMenu? Combine(IEnumerable<ModMenu?> candidates)
    {
        var menus = candidates.OfType<ModMenu>().ToList();
        if (menus.FirstOrDefault() is not { } first) return null;
        // Each destination needs its own verified declaration. Never project one build's path onto another.
        return first with { Targets = menus.Where(m => m.Id == first.Id && m.ProfileVersion == first.ProfileVersion)
            .Select(m =>
            {
                var inst = m.Installation!;
                string label = string.Join(" · ", new[] { inst.TargetRepo, inst.TargetVersion }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (label.Length == 0) label = Path.GetFileName(inst.InstalledPath);
                return new Target(m.ConfigRoot ?? inst.InstalledPath, inst.InstalledPath, label,
                    m.Inputs.Where(f => f.Config != null).ToArray());
            }).ToArray() };
    }

    private static IEnumerable<ModMenu> VerifiedMenus(IEnumerable<WorkshopInstalledRecord> installations) =>
        installations.OrderByDescending(r => r.InstalledAt, StringComparer.Ordinal)
            .Select(r => FromPackage([r]) ?? FromProfile(r)).OfType<ModMenu>();

    internal static ModMenu? Resolve(IEnumerable<WorkshopInstalledRecord> installations) =>
        Combine(VerifiedMenus(installations));

    // The settings are shared, but a different release with the same ID must qualify on its own.
    internal static Dictionary<WorkshopInstalledRecord, ModMenu> ResolveRows(IEnumerable<WorkshopInstalledRecord> records)
    {
        var result = new Dictionary<WorkshopInstalledRecord, ModMenu>();
        // An older built-in profile must not hide a package declaration (or vice versa)
        // on a different build. Only share writable targets within one menu family.
        var menus = VerifiedMenus(records.Where(r => r.SourceType == "workshop"));
        foreach (var group in menus.GroupBy(m => (m.Id, m.ProfileVersion)))
        {
            if (Combine(group) is not { } shared) continue;
            foreach (var menu in group) result[menu.Installation!] = shared;
        }
        return result;
    }

    private static string? AnchorDirectory(WorkshopInstalledRecord record, string anchor)
    {
        if (!Path.IsPathFullyQualified(record.InstalledPath)) return null;
        var anchors = record.Files.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Replace('\\', '/')).Where(f =>
                !Path.IsPathRooted(f) && !f.Contains(':') && !f.Split('/').Any(part => part is "" or "." or "..") &&
                Path.GetFileName(f).Equals(anchor, StringComparison.OrdinalIgnoreCase))
            .Where(f => LauncherPaths.TryResolveFileInside(record.InstalledPath, f, out _) ||
                LauncherPaths.TryResolveFileInside(record.InstalledPath, f + LauncherWorkshopStore.DisabledSuffix, out _))
            .Select(f => Path.GetDirectoryName(Path.Combine(record.InstalledPath, f))!)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return anchors.Length == 1 ? anchors[0] : null;
    }

    private static bool MatchesRelease(Profile profile, string version, string sha256, bool allowCompatible,
        bool allowSigned = true)
    {
        if (profile.Version == version)
            return profile.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase);
        if (!allowCompatible || string.IsNullOrEmpty(version)) return false;
        if (profile.CompatibleReleases?.TryGetValue(version, out var digest) == true)
            return digest.Equals(sha256, StringComparison.OrdinalIgnoreCase);
        // Only extend the existing typed Kerosene menu. Its fields, paths and actions remain local.
        return allowSigned && IsKeroseneProfile(profile) &&
            LauncherWorkshopStore.NewCompatibilityEntry(profile.Id, version, sha256) is not null;
    }

    private static bool IsKeroseneProfile(Profile profile) =>
        profile.Id == LauncherWorkshopStore.KeroseneId && profile.Anchor == "Kerosene.asi";

    internal static bool IsEmbeddedKeroseneVersion(string version) =>
        Profiles.Value.Any(p => IsKeroseneProfile(p) &&
            (p.Version == version || p.CompatibleReleases?.ContainsKey(version) == true));

    internal static bool IsKnownKeroseneHash(string sha256) =>
        // The known Darner variant cannot be relabelled as a later LARP archive either.
        string.Equals(sha256, "81c969857d45c5081376b77d2fdc1965701e415bd3a9864126dd71951efe7224",
            StringComparison.OrdinalIgnoreCase) ||
        Profiles.Value.Any(p => IsKeroseneProfile(p) && (p.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase) ||
            p.CompatibleReleases?.Values.Contains(sha256, StringComparer.OrdinalIgnoreCase) == true));

    internal static bool IsReviewedKeroseneRelease(string version, string sha256, bool allowSigned = true) =>
        Profiles.Value.Any(p => IsKeroseneProfile(p) &&
            MatchesRelease(p, version, sha256, allowCompatible: true, allowSigned: allowSigned));

    private static ModMenu? FromProfile(WorkshopInstalledRecord record, bool extra = false)
    {
        if (record.Kind != "mod" || record.SourceType != (extra ? "extra" : "workshop") ||
            record.PackComponents is not null || record.PackLayout is not null) return null;
        var profile = Profiles.Value.FirstOrDefault(p => (!extra || p.LegacyExtra) &&
            p.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase) &&
            MatchesRelease(p, record.Version, record.Sha256, allowCompatible: !extra));
        if (profile == null || AnchorDirectory(record, profile.Anchor) is not { } root) return null;
        if (profile.LocalAppData != null)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local.Length == 0) return null;
            root = Path.Combine(local, profile.LocalAppData);
        }
        var menu = ParseMenu(profile.Id, profile.Menu) with { Installation = record, ConfigRoot = root, ProfileVersion = profile.Version };
        // Flat VISE scripts persist preferences by filename. Only reviewed built-in profiles
        // may initialize that exact store. The public package schema never accepts these flags.
        if (profile.ScriptStorage && profile.Anchor.EndsWith(".luau", StringComparison.Ordinal))
        {
            string store = $".data/{Path.GetFileNameWithoutExtension(profile.Anchor)}.json";
            for (int i = 0; i < menu.Fields.Length; i++)
            {
                var f = menu.Fields[i];
                if (f.Config is not { Format: "json", Section: "" } c || c.File != store) continue;
                menu.Fields[i] = f with { Config = c with
                {
                    InitializeStorage = true,
                    Indexed = f.Type == "choice" && f.Key == profile.IndexedChoice,
                }};
            }
        }
        return menu;
    }

    // Copy-only rules for settings outside the menu. These do not grant menu editing rights.
    private static IEnumerable<(string Root, string File)> RuntimeConfigs(WorkshopInstalledRecord record)
    {
        if (record.Kind != "mod" || record.SourceType != "workshop") yield break;
        switch (record.Id.ToLowerInvariant())
        {
            case "community.jf-pc-native-controls":
                if (AnchorDirectory(record, "native_input.dll") is { } input)
                    foreach (var file in new[] { "native-bindings.ini", "bindings.ini", "native-input.ini" })
                        yield return (input, "native-input/" + file);
                yield break;
            case "community.gps-hud":
                if (AnchorDirectory(record, "GpsArrows.asi") is { } plugins)
                    yield return (plugins, "GpsArrows.ini");
                yield break;
            case "community.x3gps":
                if (AnchorDirectory(record, "x3GPS.dll") is { } gps)
                    yield return (gps, "x3gps.ini");
                yield break;
        }
        if (FromProfile(record) is not { ConfigRoot: { } root } menu ||
            !LauncherPaths.IsInside(record.InstalledPath, root)) yield break;
        foreach (var file in menu.Inputs.Select(f => f.Config).OfType<Binding>()
                     .Select(c => c.File).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return (root, file);
    }

    internal static IEnumerable<string> AvailableConfigs(WorkshopInstalledRecord source)
    {
        foreach (var (root, file) in RuntimeConfigs(source))
            if (LauncherPaths.TryResolveFileInside(source.InstalledPath, Path.Combine(root, file), out var path))
                yield return Path.GetRelativePath(source.InstalledPath, path).Replace('\\', '/');
    }

    // Resolve both anchors independently because an upgrade can move the VISE directory.
    internal static IEnumerable<(string? Source, string Destination)> GeneratedConfigs(
        WorkshopInstalledRecord source, WorkshopInstalledRecord target)
    {
        if (!source.Id.Equals(target.Id, StringComparison.OrdinalIgnoreCase)) yield break;
        var destinations = RuntimeConfigs(target).ToDictionary(c => c.File, c => c.Root, StringComparer.OrdinalIgnoreCase);
        foreach (var (from, file) in RuntimeConfigs(source))
        {
            if (!destinations.TryGetValue(file, out var to) ||
                !LauncherPaths.TryResolveInside(source.InstalledPath, Path.Combine(from, file), out var src) ||
                !LauncherPaths.TryResolveInside(target.InstalledPath, Path.Combine(to, file), out var dst)) continue;
            var relative = Path.GetRelativePath(source.InstalledPath, src).Replace('\\', '/');
            if (!source.Files.Contains(relative, StringComparer.OrdinalIgnoreCase))
                yield return (LauncherPaths.TryResolveFileInside(source.InstalledPath, src, out _) ? src : null, dst);
        }
    }

    // Keep settings accessible for old components that could not be safely adopted.
    internal static IEnumerable<(string Id, string Title, ModMenu Menu)> ExtraMenus(IEnumerable<InstalledBuild> builds)
    {
        foreach (var p in Profiles.Value.Where(p => p.LegacyExtra))
        {
            var menus = new List<ModMenu?>();
            var sources = new List<object>();
            foreach (var build in builds)
            foreach (var (key, manifest) in build.Extras?.AsEnumerable() ?? [])
            {
                if (manifest?.Files == null || !p.Sha256.Equals(manifest.SourceSha256, StringComparison.OrdinalIgnoreCase)
                    || !Path.IsPathFullyQualified(manifest.Target ?? "") ||
                    !LauncherPaths.TryResolveInside(build.Directory, manifest.Target!, out var target)) continue;
                var menu = FromProfile(new WorkshopInstalledRecord
                {
                    Kind = "mod", SourceType = "extra", Id = p.Id, Version = p.Version, Sha256 = manifest.SourceSha256,
                    Files = manifest.Files.OfType<InstalledExtraFile>().Select(f => f.RelativePath).ToList(), InstalledPath = target,
                }, true);
                if (menu is null) continue;
                menus.Add(menu with { Installation = new() { InstalledPath = build.Directory } });
                sources.Add(new { build.Repo, build.Version, build.BuildId, build.Directory, build.InstalledAt,
                    build.FileName, build.SizeBytes, build.Sha256, key, manifest });
            }
            if (Combine(menus) is { } combined)
                yield return (p.Id, p.Title ?? p.Id, combined with { ExtraSnapshot = JsonSerializer.Serialize(sources) });
        }
    }

    private sealed record Snapshot(Field Field, ModConfigEdit Edit, string Build, JsonElement Previous);

    // Keep the vendor digest in the ledger. Editing an option must not turn a player's file
    // into a new vendor default that can later be deleted by maintenance.
    internal static HashSet<string> ModifiedConfigs(WorkshopInstalledRecord record,
        Func<string, Stream?>? openMissingPackMenu = null)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in record.PlayerConfigs ?? [])
            if (record.Files.Contains(rel, StringComparer.OrdinalIgnoreCase) &&
                LauncherPaths.TryResolveFileInside(record.InstalledPath, rel, out _) &&
                Path.GetExtension(rel).ToLowerInvariant() is ".ini" or ".txt" or ".json" or ".toml")
                keep.Add(rel);
        var menu = openMissingPackMenu is not null && record.PackComponents is { Count: > 0 }
            ? FromPackage([record], openMissingPackMenu) : Resolve([record]);
        if (menu == null || !menu.HasBindings) return keep;
        foreach (var c in menu.Inputs.Select(f => f.Config).OfType<Binding>().DistinctBy(c => c.File))
        {
            if (!LauncherPaths.TryResolveFileInside(menu.ConfigRoot ?? record.InstalledPath, c.File, out var path)
                || !LauncherPaths.IsInside(record.InstalledPath, path)) continue;
            string rel = Path.GetRelativePath(record.InstalledPath, path).Replace('\\', '/');
            if (record.FileHashes.TryGetValue(rel, out var digest) &&
                !digest.Equals(LauncherWorkshopStore.ComputeFileSha256(path), StringComparison.OrdinalIgnoreCase))
                keep.Add(rel);
        }
        return keep;
    }

    // On a new installation only apply confirmed, still valid preferences to pristine package files.
    // Generated configs and existing player files are only written from the interactive menu.
    internal static void ApplyPreferences(WorkshopInstalledRecord record)
    {
        try
        {
            var menu = Resolve([record]);
            if (menu == null || !menu.HasBindings) return;
            var saved = menu.ReadPreferences();
            if (saved.Count == 0) return;
            var edits = new List<ModConfigEdit>();
            foreach (var field in menu.Inputs)
            {
                if (field.Config is not { } c || !saved.TryGetValue(field.Key, out var value) || !field.Accepts(value))
                    continue;
                string root = menu.ConfigRoot ?? record.InstalledPath;
                if (!LauncherPaths.TryResolveFileInside(root, c.File, out var path) ||
                    !LauncherPaths.IsInside(record.InstalledPath, path)) continue;
                string rel = Path.GetRelativePath(record.InstalledPath, path).Replace('\\', '/');
                if (record.FileHashes.TryGetValue(rel, out var digest))
                    edits.Add(new(root, c.File, c.Format, c.Section, c.Key, Encode(field, value), ValueType(field), digest));
            }
            if (edits.Count > 0) ModConfigFiles.Apply(edits, () => { });
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or ArgumentException or AggregateException)
        {
            LauncherLog.Write("workshop", "Skipped incompatible or modified configuration during deployment.");
        }
    }
    private readonly List<Snapshot> _snapshots = [];
    internal bool MissingConfig { get; private set; }
    internal IReadOnlyList<string> MissingConfigBuilds { get; private set; } = [];
    internal bool HasWritableTargets => !HasBindings || _snapshots.Count > 0;
    internal bool HasBindings => Inputs.Any(f => f.Config != null);
    private static string ValueType(Field field) => field.Type switch
    {
        "number" or "slider" => "number",
        "choice" when field.Config?.Indexed == true => "number",
        "toggle" when field.Config is { Format: "json" or "toml", TrueValue: "1" } => "number",
        "toggle" when field.Config is { Format: "json" or "toml", TrueValue: "on" or "yes" } => "string",
        "toggle" => "boolean",
        _ => "string",
    };

    private static JsonElement Decode(Field field, string? raw)
    {
        if (raw is null) return default;
        var binding = field.Config!;
        if (binding.Indexed)
        {
            if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var index) ||
                index < 1 || index > field.Choices!.Length || index != decimal.Truncate(index))
                throw new InvalidDataException();
            return JsonSerializer.SerializeToElement(field.Choices[(int)index - 1]);
        }
        if (field.Type == "toggle")
        {
            if (raw.Equals(binding.TrueValue, StringComparison.OrdinalIgnoreCase)) return JsonSerializer.SerializeToElement(true);
            if (raw.Equals(binding.FalseValue, StringComparison.OrdinalIgnoreCase)) return JsonSerializer.SerializeToElement(false);
            if (binding.Format is "ini" or "txt" && raw.ToLowerInvariant() is "1" or "0" or "yes" or "no" or "on" or "off" or "true" or "false")
                return JsonSerializer.SerializeToElement(raw.ToLowerInvariant() is "1" or "yes" or "true" or "on");
            throw new InvalidDataException();
        }
        if (field.Type is "slider" or "number")
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n))
                throw new InvalidDataException();
            return JsonSerializer.SerializeToElement(n);
        }
        return JsonSerializer.SerializeToElement(raw);
    }

    private static string Encode(Field field, JsonElement value) => field.Type switch
    {
        "choice" when field.Config?.Indexed == true =>
            (Array.IndexOf(field.Choices!, value.GetString()) + 1).ToString(CultureInfo.InvariantCulture),
        "toggle" => value.GetBoolean() ? field.Config!.TrueValue : field.Config!.FalseValue,
        "number" or "slider" => value.GetDouble().ToString("R", CultureInfo.InvariantCulture),
        _ => value.GetString()!,
    };

    internal Dictionary<string, JsonElement> Read()
    {
        var values = ReadPreferences();
        _snapshots.Clear();
        MissingConfig = false;
        MissingConfigBuilds = [];
        if (!HasBindings) return values;
        var snapshots = new List<Snapshot>();
        var missingBuilds = new List<string>();
        var missingSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inputs = Inputs.ToDictionary(f => f.Key);
        foreach (var target in Targets)
        foreach (var field in target.Fields)
        {
            if (!inputs.TryGetValue(field.Key, out var input) || input.Type != field.Type || input.Config == null) continue;
            var c = field.Config!;
            if (!LauncherPaths.TryResolveFileInside(target.Root, c.File, out var path))
            {
                if (c.InitializeStorage && LauncherPaths.TryResolveInside(target.Root, c.File, out path) &&
                    !Path.Exists(path) && !LauncherPaths.HasReparsePoint(Path.GetPathRoot(path)!, Path.GetDirectoryName(path)!))
                {
                    if (seen.Add($"{path}/{c.Section}/{c.Key}"))
                        snapshots.Add(new(field, new(target.Root, c.File, c.Format, c.Section, c.Key, "",
                            ValueType(field), CreateNew: true), target.Build, default));
                }
                else
                {
                    MissingConfig = true;
                    string buildLabel = string.IsNullOrWhiteSpace(target.Label) ? target.Build : target.Label;
                    if (missingSeen.Add(target.Build))
                        missingBuilds.Add(buildLabel);
                }
                continue;
            }
            if (!seen.Add($"{path}/{c.Section}/{c.Key}")) continue;
            if (!files.TryGetValue(path, out var digest))
            {
                if (files.Count >= 256 || new FileInfo(path).Length > 1024 * 1024 ||
                    LauncherPaths.HasReparsePoint(Path.GetPathRoot(path)!, target.Root)) throw new InvalidDataException();
                files[path] = digest = LauncherWorkshopStore.ComputeFileSha256(path);
            }
            var edit = new ModConfigEdit(target.Root, c.File, c.Format, c.Section, c.Key, "", ValueType(field), digest);
            var old = Decode(field, ModConfigFiles.Read(edit));
            if (old.ValueKind != JsonValueKind.Undefined && (!field.Accepts(old) || !input.Accepts(old)))
                throw new InvalidDataException();
            snapshots.Add(new(field, edit, target.Build, old));
            if ((!values.TryGetValue(field.Key, out var stored) || !input.Accepts(stored)) && input.Accepts(old))
                values[field.Key] = old;
        }
        _snapshots.AddRange(snapshots);
        MissingConfigBuilds = missingBuilds;
        return values;
    }

    private void SaveBindings(Dictionary<string, JsonElement> values, Action commit)
    {
        if (!HasBindings) { commit(); return; }
        if (_snapshots.Count == 0) throw new InvalidDataException();
        var edits = new List<ModConfigEdit>();
        foreach (var snapshot in _snapshots)
        {
            var field = snapshot.Field;
            var value = values[field.Key];
            if (!field.Accepts(value)) throw new InvalidDataException();
            var encoded = Encode(field, value);
            if (snapshot.Previous.ValueKind != JsonValueKind.Undefined && Encode(field, snapshot.Previous) == encoded) continue;
            edits.Add(snapshot.Edit with { Value = encoded });
        }
        foreach (var build in _snapshots.Select(s => s.Build).Distinct(StringComparer.OrdinalIgnoreCase))
            if (LauncherWorkshopStore.FindRunningProcessLockingRepo(build) != null) throw new IOException();
        foreach (var snapshot in _snapshots.DistinctBy(s => (s.Edit.Root, s.Edit.File)))
            if (!snapshot.Edit.CreateNew) _ = ModConfigFiles.Read(snapshot.Edit);
        ModConfigFiles.Apply(edits, commit);
        _snapshots.Clear();
    }
}
