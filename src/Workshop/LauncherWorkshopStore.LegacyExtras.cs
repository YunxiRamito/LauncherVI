using System.Globalization;
using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    internal const string EmotesId = "community.vi-emotes";
    internal const string EmotesExtra = "vi-emotes";
    internal const string EmotesArchive = "4141b67f0c73a31d62f3fa47cf11ab55e0179df65adbf4ccf131b47525671a68";

    internal static bool LegacyExtraPending(string id, ModTargetBuild target) =>
        id.Equals(EmotesId, StringComparison.OrdinalIgnoreCase) &&
        LauncherInstalledBuilds.Load().Any(b => b.Extras?.ContainsKey(EmotesExtra) == true &&
            LauncherWorkshopRegistry.SameNormalizedPath(b.Directory, target.Directory));

    private static string LegacyExtraNotice(string language) => Loc(language,
        "旧版 VI Emotes 清单与本地文件不一致。请检查原组件后重启启动器，已保留现有文件。",
        "舊版 VI Emotes 清單與本機檔案不一致。請檢查原元件後重新啟動啟動器，已保留現有檔案。",
        "The old VI Emotes installation could not be verified. Check the original component and restart the launcher. Your files were kept.",
        "以前の VI Emotes を確認できませんでした。元のコンポーネントを確認してランチャーを再起動してください。ファイルは保持されています。");

    internal static bool SupportsWorkshopBuild(string id, ModTargetBuild target)
    {
        if (id == ViceHookId)
            return target.Repo.ToLowerInvariant() is "gamingwithhomie/larp" or "larp-more-better/larp-more-better" or "skuza-oss/vodka";
        if (!id.Equals(EmotesId, StringComparison.OrdinalIgnoreCase)) return true;
        if (!Version.TryParse(target.Version.Split('-', 2)[0], out var version)) return false;
        return target.Repo.ToLowerInvariant() switch
        {
            "skuza-oss/vodka" => version >= new Version(0, 7, 6),
            "larp-more-better/larp-more-better" => version >= new Version(0, 6, 1),
            _ => false
        };
    }

    // Old manifests only record paths and lengths. Use the publisher's hashes for cleanup,
    // never the hash of an arbitrary file found on disk. The old ZIP filter omitted the INI.
    internal sealed record LegacyFile(long Size, string Sha256);
    internal static readonly Lazy<Dictionary<string, LegacyFile>> EmotesFiles = new(() =>
    {
        using var stream = typeof(LauncherWorkshopStore).Assembly.GetManifestResourceStream("LauncherVI.LegacyWorkshopFiles")
            ?? throw new InvalidDataException();
        using var reader = new StreamReader(stream);
        var result = new Dictionary<string, LegacyFile>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            if (fields.Length != 3 || !SafeVisePath(fields[2]) || fields[0].Length != 64 || !fields[0].All(Uri.IsHexDigit))
                throw new InvalidDataException();
            result.Add(fields[2], new(long.Parse(fields[1], CultureInfo.InvariantCulture), fields[0]));
        }
        return result.Count == 495 ? result : throw new InvalidDataException();
    });

    internal static WorkshopInstalledRecord? InspectLegacyEmotes(InstalledBuild build, InstalledExtraManifest extra,
        IReadOnlyDictionary<string, LegacyFile> inventory)
    {
        var root = build.Directory;
        if (!EmotesArchive.Equals(extra.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(extra.Target ?? "") ||
            !LauncherWorkshopRegistry.SameNormalizedPath(root, extra.Target) ||
            !SupportsWorkshopBuild(EmotesId, new(build.Repo, build.Version, build.BuildId, root)) ||
            !LauncherPaths.TryResolveFileInside(root, build.FileName, out var exe) ||
            new FileInfo(exe).Length != build.SizeBytes || extra.Files?.Count != inventory.Count) return null;

        var record = new WorkshopInstalledRecord
        {
            Kind = "mod", Id = EmotesId, DisplayName = "VI Emotes", Version = "1.2.1", Sha256 = EmotesArchive,
            TargetRepo = build.Repo, TargetVersion = build.Version, TargetBuildId = build.BuildId,
            InstalledPath = root, InstalledAt = build.InstalledAt, InstallLayout = LauncherWorkshopCatalogParser.LayoutVisePlugins,
            Dependencies = [LauncherWorkshopCatalogParser.ViseRuntimeId, "community.vise-luau"]
        };
        bool? enabled = null;
        foreach (var file in extra.Files)
        {
            if (file?.RelativePath is not { Length: > 0 } relative) return null;
            var rel = relative.Replace('\\', '/');
            if (!inventory.TryGetValue(rel, out var trusted) || file.SizeBytes != trusted.Size ||
                !record.FileHashes.TryAdd(rel, trusted.Sha256)) return null;
            var entry = IsToggleablePlugin(rel);
            bool disabled = entry && File.Exists(Path.Combine(root, rel + DisabledSuffix));
            string actual = disabled ? rel + DisabledSuffix : rel;
            if (!LauncherPaths.TryResolveFileInside(root, actual, out var path) ||
                new FileInfo(path).Length != trusted.Size) return null;
            if (entry)
            {
                if (Path.Exists(Path.Combine(root, disabled ? rel : rel + DisabledSuffix)) ||
                    (enabled.HasValue && enabled.Value != !disabled) ||
                    !trusted.Sha256.Equals(ComputeFileSha256(path), StringComparison.OrdinalIgnoreCase)) return null;
                enabled = !disabled;
                if (disabled) record.DisabledFiles.Add(actual);
            }
            record.Files.Add(rel);
        }
        if (enabled == null) return null;
        record.Enabled = enabled.Value;
        return record;
    }
}

internal sealed partial class LauncherWorkshopRegistry
{
    // Run before the first window loads either inventory. A crash after the first atomic
    // write leaves the extra intact. The next launch recognizes the committed record.
    internal void AdoptLegacyExtras()
    {
        AdoptLegacyExtras(() => LauncherWorkshopStore.EmotesFiles.Value);
    }

    internal void AdoptLegacyExtras(Func<IReadOnlyDictionary<string, LauncherWorkshopStore.LegacyFile>> inventory)
    {
        try
        {
            lock (s_gate)
            {
                LauncherInstalledBuilds.TransferExtras(builds =>
                {
                    List<WorkshopInstalledRecord>? records = null;
                    bool adopted = false, retired = false;
                    foreach (var build in builds)
                    {
                        if (build.Extras == null || !build.Extras.TryGetValue(LauncherWorkshopStore.EmotesExtra, out var extra)
                            || extra == null) continue;
                        records ??= LoadCore(strict: true);
                        var record = LauncherWorkshopStore.InspectLegacyEmotes(build, extra, inventory());
                        if (record == null) continue;
                        var owners = records.Where(r => SameNormalizedPath(r.InstalledPath, build.Directory) &&
                            (r.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase) ||
                             r.Files.Any(f => !string.IsNullOrEmpty(f) && record.FileHashes.ContainsKey(f.Replace('\\', '/'))))).ToArray();
                        if (owners.Length == 0)
                        {
                            records.Add(record);
                            adopted = true;
                        }
                        else if (owners is not [var prior] || prior.Id != record.Id || prior.SourceType != "workshop" ||
                            prior.Kind != "mod" || prior.TargetRepo != build.Repo || prior.TargetVersion != build.Version ||
                            prior.TargetBuildId != build.BuildId || prior.Sha256 != record.Sha256 ||
                            prior.Enabled != record.Enabled || prior.InstallLayout != record.InstallLayout ||
                            !prior.Files.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(record.Files) ||
                            !prior.DisabledFiles.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(record.DisabledFiles) ||
                            !record.Files.All(f => prior.FileHashes.GetValueOrDefault(f) == record.FileHashes[f])) continue;
                        build.Extras.Remove(LauncherWorkshopStore.EmotesExtra);
                        retired = true;
                    }
                    if (adopted) SaveCore(records!);
                    return retired;
                });
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            LauncherLog.Write("workshop", $"Legacy extra transfer deferred ({e.GetType().Name}).");
        }
    }
}
