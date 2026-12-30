using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI;

// A pack target is a capability declaration supplied by the trusted pack
// manifest.  The launcher never guesses a repository's layout from its name.
// Prefix is intentionally a tiny enum-like value instead of an arbitrary path.
internal sealed record WorkshopPackTarget(string Prefix, bool RuntimeProxy, string RuntimeProxyMinVersion);

internal sealed record WorkshopPack(string Layout, IReadOnlyList<PackComponent> Components, string ActivationProvider,
    IReadOnlyDictionary<string, WorkshopPackTarget>? Targets = null)
{
    internal bool IsUrsa => IsUrsaLayout(Layout);
    internal static bool IsUrsaLayout(string? layout) => layout is "ursa-v1" or "ursa-v2";

    internal static WorkshopPackTarget? DefaultTarget(string layout, string repo)
    {
        if (repo.Equals("skuza-oss/vodka", StringComparison.OrdinalIgnoreCase)) return new("", true, "0.9.6");
        if (repo.Equals("recompdev/tequila", StringComparison.OrdinalIgnoreCase) ||
            layout == "ursa-v2" && repo.Equals("TrustNo1/Darner", StringComparison.OrdinalIgnoreCase))
            return new("", false, "");
        return null;
    }
}

internal sealed record PackComponent(string Id, string Version, IReadOnlyDictionary<string, string> Titles,
    bool Required, string Group, string PackageUrl, long SizeBytes, string Sha256,
    IReadOnlyList<string> Requires, string Replaces, string MinCoreVersion, Uri? ImageUrl = null)
{
    internal string LocalizedTitle(string language) => WorkshopItem.PickLocalized(Titles, language, Id);
}

internal sealed record InstalledPackComponent(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("pinned")] bool Pinned,
    [property: JsonPropertyName("files")] List<string> Files,
    [property: JsonPropertyName("minCoreVersion")] string MinCoreVersion,
    [property: JsonPropertyName("requires")] string[] Requires,
    [property: JsonPropertyName("skippedSha256"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SkippedSha256 = null,
    [property: JsonPropertyName("required"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Required = null);

internal sealed record WorkshopPackPlan(IReadOnlyList<PackComponent> Downloads,
    IReadOnlyList<InstalledPackComponent> Retained, IReadOnlySet<string> Pinned,
    IReadOnlyList<InstalledPackComponent> Removed)
{
    internal bool RepairOnly { get; init; }
    internal bool KeepInstalled { get; init; }
}

internal static partial class LauncherWorkshopCatalogParser
{
    private static bool PackToken(string value, bool replacement = false) =>
        value.Length > 0 && value.Length <= (replacement ? 100 : 80) && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' || replacement && c == ':');

    private static bool PackVersion(string value) =>
        LauncherVersionRequirement.Parse(value) != null && value.Split('.').All(part =>
            (part.Length == 1 || part[0] != '0') && ushort.TryParse(part, out _));

    private static bool PackUrl(string value) =>
        value.Length <= 512 && value.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
        (value.StartsWith(PublicAssetsBaseUrl, StringComparison.OrdinalIgnoreCase) ||
         value.StartsWith("https://api.ramirinko.top/", StringComparison.OrdinalIgnoreCase)) &&
        value.Split('/').Skip(3).All(s => s.Length > 0 && s is not ("." or "..") &&
            s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'));

    // A malformed pack must never fall through to the single-archive installer.
    private static WorkshopPack? ReadPack(JsonElement item, string id, string minimum)
    {
        if (ReadString(item, "kind") != "mod" || ReadString(item, "packageMode") != "mod-pack" ||
            ReadString(item, "installLayout", LayoutModsDir) != LayoutModsDir ||
            !PackToken(id) || !PackVersion(ReadString(item, "version")) ||
            LauncherVersionRequirement.Parse(minimum) is not { } required || required < new Version(1, 9, 0, 2) ||
            item.TryGetProperty("package", out var single) && single.ValueKind != JsonValueKind.Null ||
            item.TryGetProperty("visePackage", out var vise) && vise.ValueKind != JsonValueKind.Null ||
            ReadStringArray(item, "dependencies").Count > 0 || ReadStringArray(item, "targetRepos").Count == 0 ||
            !item.TryGetProperty("pack", out var pack) || pack.ValueKind != JsonValueKind.Object ||
            !pack.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out int number) || number != 1 ||
            !pack.TryGetProperty("components", out var list) || list.ValueKind != JsonValueKind.Array ||
            list.GetArrayLength() is < 1 or > 128) return null;

        string layout = ReadString(pack, "layout");
        var targetRepos = ReadStringArray(item, "targetRepos");
        bool ursa = WorkshopPack.IsUrsaLayout(layout);
        if (ursa ? id != "community.ursa" : layout != "mods-dir") return null;
        var targets = new Dictionary<string, WorkshopPackTarget>(StringComparer.OrdinalIgnoreCase);
        if (ursa)
        {
            if (pack.TryGetProperty("targetProfiles", out var profileElement))
            {
                if (profileElement.ValueKind != JsonValueKind.Object || profileElement.EnumerateObject().Count() > 64)
                    return null;
                foreach (var profile in profileElement.EnumerateObject())
                {
                    string repo = profile.Name.Trim();
                    if (repo.Length is < 3 or > 160 || repo.Any(char.IsControl) ||
                        repo.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')) ||
                        !targetRepos.Contains(repo, StringComparer.OrdinalIgnoreCase) ||
                        profile.Value.ValueKind != JsonValueKind.Object) return null;
                    string prefix = ReadString(profile.Value, "prefix");
                    if (prefix is not ("" or "bin")) return null;
                    bool runtimeProxy = false;
                    if (profile.Value.TryGetProperty("runtimeProxy", out var runtime) &&
                        (runtime.ValueKind is not (JsonValueKind.True or JsonValueKind.False))) return null;
                    if (runtime.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        runtimeProxy = runtime.GetBoolean();
                    string runtimeMin = ReadString(profile.Value, "runtimeProxyMinVersion");
                    if (runtimeProxy && (runtimeMin.Length == 0 || !PackVersion(runtimeMin))) return null;
                    if (!runtimeProxy && runtimeMin.Length > 0 && !PackVersion(runtimeMin)) return null;
                    if (!targets.TryAdd(repo, new(prefix, runtimeProxy, runtimeMin))) return null;
                }
            }
            // Preserve the original schema for verified standard roots.
            // New repositories must carry an explicit targetProfiles declaration.
            foreach (string repo in targetRepos)
            {
                if (targets.ContainsKey(repo)) continue;
                if (WorkshopPack.DefaultTarget(layout, repo) is not { } standard) return null;
                targets[repo] = standard;
            }
        }
        string provider = "";
        if (pack.TryGetProperty("activation", out var activation))
        {
            if (activation.ValueKind != JsonValueKind.Object || !ursa ||
                ReadString(activation, "provider") != "ursa") return null;
            provider = "ursa";
        }
        else if (ursa) return null;

        var components = new List<PackComponent>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in list.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) return null;
            string key = ReadString(part, "id"), version = ReadString(part, "version");
            string url = ReadString(part, "packageUrl"), hash = ReadString(part, "sha256");
            string group = ReadString(part, "group"), replaces = ReadString(part, "replaces");
            string min = ReadString(part, "minCoreVersion");
            string imageRaw = ReadString(part, "imageUrl");
            Uri? image = string.IsNullOrWhiteSpace(imageRaw) ? null : PreviewUri(imageRaw, theme: false);
            var titles = ReadLocalizedMap(part, "titles");
            if (!PackToken(key) || !ids.Add(key) || !PackVersion(version) ||
                !part.TryGetProperty("required", out var mandatory) ||
                mandatory.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !part.TryGetProperty("sizeBytes", out var bytes) || bytes.ValueKind != JsonValueKind.Number ||
                !bytes.TryGetInt64(out long size) || !PackUrl(url) || !TryPackage(url, "", size, hash, out _) ||
                new[] { "zh-CN", "zh-TW", "en", "ja" }.Any(lang => !titles.TryGetValue(lang, out var text) ||
                    text.Length > 120 || text.Any(char.IsControl)) ||
                group.Length > 80 || group.Any(char.IsControl) || replaces.Length > 0 && !PackToken(replaces, true) ||
                min.Length > 0 && !PackVersion(min)) return null;
            if (imageRaw.Length > 0 && image is null) return null;
            var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (part.TryGetProperty("requires", out var refs))
            {
                if (refs.ValueKind != JsonValueKind.Array || refs.GetArrayLength() > 127) return null;
                foreach (var dep in refs.EnumerateArray())
                    if (dep.ValueKind != JsonValueKind.String || !PackToken(dep.GetString()!) ||
                        !deps.Add(dep.GetString()!)) return null;
            }
            components.Add(new(key, version, titles, mandatory.GetBoolean(), group, url, size,
                hash.ToLowerInvariant(), deps.ToArray(), replaces, min, image));
        }

        var core = components[0];
        if (!core.Required || components.Any(c => !LauncherVersionRequirement.Allows(c.MinCoreVersion,
            LauncherVersionRequirement.Parse(core.Version)))) return null;
        var byId = components.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Valid(string key)
        {
            if (done.Contains(key)) return true;
            if (!byId.TryGetValue(key, out var component) || !active.Add(key) ||
                !component.Requires.All(Valid)) return false;
            active.Remove(key);
            return done.Add(key);
        }
        return components.All(c => Valid(c.Id)) ? new(layout, components, provider, targets) : null;
    }
}

internal static class WorkshopPackPlanner
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    // Start with the same choices as the component dialog. New optional items
    // are opt-in, but a mandatory item or a new transitive dependency may be
    // needed even when no installed archive changed its digest.
    internal static IReadOnlyList<PackComponent> ComponentUpdates(WorkshopPack pack, WorkshopInstalledRecord record)
    {
        if (!record.Enabled || record.PackComponents is not { Count: > 0 } installed ||
            installed.Any(c => c is null) || pack.Components.Count == 0) return [];
        try
        {
            return Plan(pack, record, installed.Select(c => c.Id),
                installed.Where(c => c.Pinned).Select(c => c.Id), "en").Downloads;
        }
        catch (InvalidOperationException)
        {
            // An invalid ledger or a conflicting pin needs an explicit change
            // in Manage components. Never advertise a plan we cannot apply.
            return [];
        }
    }

    internal static bool HasUpdate(WorkshopPack pack, WorkshopInstalledRecord record) =>
        ComponentUpdates(pack, record).Count != 0;

    // No catalog participates in local configuration. Older ledgers can establish
    // ownership but cannot establish that a component was optional.
    internal static WorkshopPackPlan PlanInstalled(WorkshopInstalledRecord previous,
        IEnumerable<string> selected, IEnumerable<string> pinned, string language)
    {
        InvalidOperationException Invalid() => new(LauncherWorkshopStore.Loc(language,
            "无法核对已安装组件，请刷新后再试。", "無法核對已安裝元件，請重新整理後再試。",
            "Could not verify installed components. Refresh and try again.",
            "導入済みの構成を確認できません。更新して再試行してください。"));
        if (previous is not { Kind: "mod", SourceType: "workshop", Enabled: true, DisabledFiles.Count: 0,
                InstallLayout: LauncherWorkshopCatalogParser.LayoutModsDir, PackComponents: { Count: > 0 } installed } ||
            !LauncherWorkshopStore.ValidPackInventory(previous)) throw Invalid();
        var chosen = selected.ToHashSet(Ids);
        var locks = pinned.ToHashSet(Ids);
        var available = installed.Select(c => c.Id).ToHashSet(Ids);
        if (!chosen.IsSubsetOf(available) || !locks.IsSubsetOf(chosen)) throw Invalid();
        var retained = new List<InstalledPackComponent>();
        var removed = new List<InstalledPackComponent>();
        foreach (var component in installed)
        {
            if (string.IsNullOrWhiteSpace(component.Id) || !HostedDownloads.Digest(component.Sha256) ||
                string.IsNullOrWhiteSpace(component.Version) || LauncherVersionRequirement.Parse(component.Version) == null ||
                component.SkippedSha256 != null && !HostedDownloads.Digest(component.SkippedSha256) ||
                component.Requires == null ||
                component.Requires.Any(id => string.IsNullOrWhiteSpace(id) || !available.Contains(id))) throw Invalid();
            if (!chosen.Contains(component.Id))
            {
                if (component == installed[0] || component.Required != false)
                    throw new InvalidOperationException(component.Id + " · " + LauncherWorkshopStore.Loc(language,
                        "只能移除确认可选的组件。", "只能移除確認為選用的元件。",
                        "Only components known to be optional can be removed.",
                        "オプションと確認できた構成だけを削除できます。"));
                removed.Add(component);
                continue;
            }
            foreach (string dependency in component.Requires)
                if (!chosen.Contains(dependency))
                    throw new InvalidOperationException(LauncherWorkshopStore.Loc(language,
                        $"{component.Id} 需要 {dependency}", $"{component.Id} 需要 {dependency}",
                        $"{component.Id} requires {dependency}", $"{component.Id} には {dependency} が必要です。"));
            retained.Add(component with { Pinned = locks.Contains(component.Id) });
        }
        return new([], retained, locks, removed) { KeepInstalled = true };
    }

    // Only the installed ledger describes the requested configuration. Resolving
    // today's dependency graph here could silently add or upgrade components.
    internal static WorkshopPackPlan PlanRepair(WorkshopPack pack, WorkshopInstalledRecord previous,
        IEnumerable<string> repair, string language)
    {
        InvalidOperationException Invalid() => new(LauncherWorkshopStore.Loc(language,
            "无法按已装版本修复，请在“管理组件”中检查更新。", "無法依已裝版本修復，請在「管理元件」中檢查更新。",
            "Cannot repair the installed version. Check for updates in Manage components.",
            "インストール済みのバージョンを修復できません。「コンポーネントの管理」で更新を確認してください。"));
        if (previous is not { Kind: "mod", SourceType: "workshop", Enabled: true, PackComponents: { } installed } ||
            previous.PackLayout != pack.Layout || !LauncherWorkshopStore.ValidPackInventory(previous)) throw Invalid();

        var requested = repair.ToHashSet(Ids);
        var catalog = pack.Components.ToDictionary(c => c.Id, Ids);
        var downloads = new List<PackComponent>();
        var retained = new List<InstalledPackComponent>();
        foreach (var component in installed)
        {
            if (!requested.Remove(component.Id))
            {
                retained.Add(component);
                continue;
            }
            if (!catalog.TryGetValue(component.Id, out var source) || !HostedDownloads.Digest(component.Sha256) ||
                !Ids.Equals(component.Sha256, source.Sha256) || !LauncherWorkshopStore.NeedsPackRepair(previous, component))
                throw Invalid();
            downloads.Add(source);
        }
        if (requested.Count != 0 || downloads.Count == 0) throw Invalid();
        return new(downloads, retained, installed.Where(c => c.Pinned).Select(c => c.Id).ToHashSet(Ids), [])
            { RepairOnly = true };
    }

    internal static WorkshopPackPlan Plan(WorkshopPack pack, WorkshopInstalledRecord? previous,
        IEnumerable<string> selected, IEnumerable<string> pinned, string language, IEnumerable<string>? skip = null,
        bool keepInstalled = false)
    {
        InvalidOperationException Invalid() => new(LauncherWorkshopStore.Loc(language,
            "组件记录已变更，请刷新后再试。", "元件記錄已變更，請重新整理後再試。",
            "Component records changed. Refresh and try again.", "構成が変更されました。更新して再試行してください。"));
        var available = pack.Components.ToDictionary(c => c.Id, Ids);
        var old = new Dictionary<string, InstalledPackComponent>(Ids);
        if (previous != null)
        {
            if (previous.PackComponents is not { Count: > 0 } entries) throw Invalid();
            foreach (var entry in entries)
                if (entry == null || string.IsNullOrEmpty(entry.Id) || !old.TryAdd(entry.Id, entry) ||
                    entry.Requires == null || entry.Requires.Any(string.IsNullOrWhiteSpace) ||
                    entry.Files == null || !HostedDownloads.Digest(entry.Sha256) || string.IsNullOrEmpty(entry.Version) ||
                    LauncherVersionRequirement.Parse(entry.Version) == null) throw Invalid();
            if (keepInstalled && !Ids.Equals(entries[0].Id, pack.Components[0].Id)) throw Invalid();
        }

        var locks = pinned.ToHashSet(Ids);
        var skipped = skip?.ToHashSet(Ids) ?? old.Values.Where(c => available.TryGetValue(c.Id, out var part)
            && Ids.Equals(c.SkippedSha256, part.Sha256) && !locks.Contains(c.Id)).Select(c => c.Id).ToHashSet(Ids);
        if (!locks.IsSubsetOf(old.Keys) || !skipped.IsSubsetOf(old.Keys) || skipped.Overlaps(locks)) throw Invalid();
        var chosen = selected.ToHashSet(Ids);
        chosen.UnionWith(pack.Components.Where(c => c.Required).Select(c => c.Id));
        // Never silently drop a retired component or replace its dependencies with newer metadata.
        chosen.UnionWith(old.Keys.Where(id => !available.ContainsKey(id)));
        var pending = new Queue<string>(chosen);
        var retained = new List<InstalledPackComponent>();
        var downloads = new List<PackComponent>();
        var replaces = new HashSet<string>(Ids);
        string coreVersion = (keepInstalled && previous != null) ||
            locks.Contains(pack.Components[0].Id) || skipped.Contains(pack.Components[0].Id)
            ? old[pack.Components[0].Id].Version : pack.Components[0].Version;
        while (pending.TryDequeue(out var id))
        {
            available.TryGetValue(id, out var part);
            old.TryGetValue(id, out var installed);
            if (part == null && installed == null) throw Invalid();
            // Configuration may add a new option, but it cannot silently upgrade
            // a retained component or persist a lock the player never selected.
            bool keep = locks.Contains(id) || skipped.Contains(id) || part == null ||
                (keepInstalled && installed != null);
            var dependencies = keep ? installed!.Requires : part!.Requires;
            foreach (var dependency in dependencies)
                if (chosen.Add(dependency)) pending.Enqueue(dependency);
            string min = keep ? installed!.MinCoreVersion : part!.MinCoreVersion;
            if (!LauncherVersionRequirement.Allows(min, LauncherVersionRequirement.Parse(coreVersion)))
                throw new InvalidOperationException($"{part?.LocalizedTitle(language) ?? id} · " +
                    LauncherWorkshopStore.Loc(language, $"需要核心版本 {min} 或更高，请检查版本锁定。",
                        $"需要核心版本 {min} 或更新版本，請檢查版本鎖定。", $"Requires core {min} or later. Check version locks.",
                        $"コア {min} 以降が必要です。バージョン固定を確認してください。"));
            if (part is { Replaces.Length: > 0 } && !replaces.Add(part.Replaces))
                throw new InvalidOperationException(LauncherWorkshopStore.Loc(language,
                    "多个组件替换同一目标", "多個元件取代相同目標", "Conflicting replacements", "置換先が重複しています") + " · " + part.Replaces);
            if (keep) retained.Add(installed! with { Pinned = locks.Contains(id),
                SkippedSha256 = skipped.Contains(id) ? part?.Sha256 :
                    keepInstalled && skip == null ? installed!.SkippedSha256 : null });
            else if (installed != null && Ids.Equals(installed.Sha256, part!.Sha256))
                retained.Add(installed with { Pinned = false, SkippedSha256 = null, Version = part.Version,
                    MinCoreVersion = part.MinCoreVersion, Requires = part.Requires.ToArray() });
            else downloads.Add(part!);
        }
        locks.IntersectWith(chosen);
        return new(downloads, retained, locks, old.Values.Where(c => !chosen.Contains(c.Id)).ToArray())
            { KeepInstalled = keepInstalled && previous != null };
    }
}
