using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    // Older repacks have no subtitle manifest marker. Keep their exact archive pairings.
    private const string Leonida021Sha256 = "2df9e0ba6ad54fe5b0d5078b455893f4c321d8de1bc95702dbeac51d619d4787";
    private const string Leonida022Sha256 = "86c8692f72a99c504227a4b47ec9770b7d2ea082fd88deca80421ed441e53ac5";
    private const string Leonida027Sha256 = "32d317249f95089f114e45f0adb8455bd4ebcfeba3556794feb2837d8583a47f";
    private const string Leonida028Sha256 = "20fe630a96b66d15a920b35c76980cb8f0ecbd0dfffe81b4110091282248c2cb";
    private const string Leonida029Sha256 = "54faeebe1b2fee9b5fdea89bf53c934fb4c1c132553eea3263d299895e18d7b3";
    // One known 1.0.0 repack. Recompression remains supported by verifying the inner ASI.
    private const string Leonida100Sha256 = "a1de4e74c89a9b59f0e3fb803a8073ccd9f04bf9987b404c94e8395b6dbcb7f8";
    private static readonly Dictionary<string, string> LegacyLeonidaPackages = new(StringComparer.Ordinal)
    {
        ["0.2.1"] = Leonida021Sha256, ["0.2.2"] = Leonida022Sha256,
        ["0.2.7"] = Leonida027Sha256, ["0.2.8"] = Leonida028Sha256, ["0.2.9"] = Leonida029Sha256
    };
    private static bool IsEmbeddedLeonidaHash(string hash) =>
        hash.Equals(Leonida100Sha256, StringComparison.OrdinalIgnoreCase) ||
        LegacyLeonidaPackages.Values.Contains(hash, StringComparer.OrdinalIgnoreCase);
    private const string LeonidaManifest = "Subtitle-Manifest-SHA256: " + WorkshopCompatibilityManifest.SubtitleDigest;
    private sealed record LeonidaBuild(long AsiBytes, string AsiSha256, string ExampleSha256);

    // Pin the installed payload independently of ZIP compression, documentation and timestamps.
    // The ASI matches both upstream Windows x64 and VISE releases. Only add builds reviewed
    // against the same crates/leonida-pack/subtitles.json as LeonidaManifest.
    private static readonly LeonidaBuild Leonida100 = new(3_822_080,
        "6b43eb381aa094f3d573bdbb1d068a20ef56f45fac8dd2b6bbdfefd63bf4bdf4",
        "8dcca3bcc6bb58be42b0e04666189ea342cb1000d34c880831d6b90ffb58451e");
    private const string LeonidaRelease =
        "https://dl.ramirinko.top/workshop/data/leonidasub/2026.12.7/";
    private const string LeonidaDbRoot = "plugins/LeonidaSub/db/";
    private const double LeonidaProgramShare = 0.01;
    private const double LeonidaDataShare = 0.97;

    internal static IProgress<double>? LeonidaProgramProgress(WorkshopItem item, IProgress<double>? progress) =>
        progress != null && string.Equals(item.Id, "community.leonidasub", StringComparison.OrdinalIgnoreCase)
            ? SegmentProgress(progress, 0, LeonidaProgramShare)
            : progress;

    private sealed record LeonidaArchive(string Channel, long Bytes, string Digest, (string File, long Bytes)[] Members);

    // All reviewed versions below share the 2026.12.7 crates/leonida-pack/subtitles.json manifest.
    // Pin the whole release assets, including their ZIP metadata, before reading any entry.
    // leonida-db/src/npc.rs also accepts the original fingerprints.sqlite as its tracks source.
    private static readonly LeonidaArchive[] LeonidaLibraries =
    [
        new("Music", 50_673_095, "b8fa55e98699c6a19a0a9612b8650a69946d120b3231d70df1e56ea6a59be3d8",
            [("subtitles.zh-Hans.sqlite", 4_603_904), ("subtitles.zh-Hant.sqlite", 4_603_904), ("tracks.sqlite", 2_981_888)]),
        new("Radio", 36_241_317, "752cbc5989043e1823670ee5f25161eb730424a6d623ffcccd90371cb5705186",
            [("subtitles.zh-Hans.sqlite", 6_737_920), ("subtitles.zh-Hant.sqlite", 6_733_824), ("tracks.sqlite", 7_536_640)]),
        new("NPC", 83_148_109, "59e95a3fbc1a602ab12f02780d0c74ffccabf9b3a3e5015f47881e62a3efc991",
            [("conversations.json", 5_193_325), ("fingerprints.sqlite", 53_387_264), ("subtitles.zh-Hans.sqlite", 40_484_864)])
    ];

    private static bool IsLeonidaPackage(WorkshopItem item) => IsLeonidaPackage(item, out _);

    private static bool IsLeonidaPackage(WorkshopItem item, out LeonidaBuild? build)
    {
        build = null;
        if (!string.Equals(item.Id, "community.leonidasub", StringComparison.OrdinalIgnoreCase) ||
            item.Kind != "mod" || item.PackageMode != "mod-package" ||
            item.InstallLayout != LauncherWorkshopCatalogParser.LayoutVisePlugins) return false;
        if (item.Version == "1.0.0")
        {
            build = Leonida100;
            return item.SizeBytes is > 0 and <= 16 * 1024 * 1024 && item.PackageSha256 is { } hash &&
                HostedDownloads.Digest(hash) && !LegacyLeonidaPackages.Values.Contains(hash, StringComparer.OrdinalIgnoreCase) &&
                !ModMenu.IsKnownKeroseneHash(hash) &&
                item.PackageHosting.Length == 0 &&
                item.PackageUrl == $"https://dl.ramirinko.top/workshop/mods/community.leonidasub/{item.Version}/LeonidaSub-{item.Version}-vise.zip";
        }
        if (LegacyLeonidaPackages.TryGetValue(item.Version, out var previous))
            return previous.Equals(item.PackageSha256, StringComparison.OrdinalIgnoreCase);
        if (!IsCompatibilityCandidate(item) || item.PackageSha256 is not { } digest ||
            NewCompatibilityEntry(item.Id, item.Version, digest) is not { } entry ||
            entry.AsiSha256 == Leonida100.AsiSha256 ||
            entry.SubtitleManifestSha256 != WorkshopCompatibilityManifest.SubtitleDigest)
            return false;
        build = new LeonidaBuild(entry.AsiBytes, entry.AsiSha256, entry.ExampleSha256);
        return true;
    }

    private static async Task<bool> VerifyLeonidaBuildAsync(ZipArchive program, LeonidaBuild build, CancellationToken cancellation)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "WORKSHOP.txt", "CHANGELOG.md", "LICENSE", "NOTICE.md", "README.en.md", "README.md",
            "THIRD-PARTY-LICENSES.txt", "plugins/LeonidaSub.asi", "plugins/LeonidaSub.example.toml"
        };
        if (program.Entries.Count != expected.Count) return false;
        foreach (var file in program.Entries)
        {
            if (!expected.Remove(file.FullName) || (file.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((file.ExternalAttributes >> 16) & 0xf000) is not (0 or 0x8000)) return false;
            bool asi = file.FullName == "plugins/LeonidaSub.asi";
            if (asi ? file.Length != build.AsiBytes : file.Length is <= 0 or > 512 * 1024) return false;
            if (file.FullName == "WORKSHOP.txt")
            {
                using var reader = new StreamReader(file.Open());
                string[] lines = (await reader.ReadToEndAsync(cancellation).ConfigureAwait(false)).Split('\n');
                if (!lines.Select(line => line.TrimEnd('\r')).Where(line =>
                    line.StartsWith("Subtitle-Manifest-SHA256:", StringComparison.OrdinalIgnoreCase))
                    .SequenceEqual([LeonidaManifest])) return false;
            }
            else if (asi || file.FullName == "plugins/LeonidaSub.example.toml")
            {
                using var entry = file.Open();
                byte[] hash = await SHA256.HashDataAsync(entry, cancellation).ConfigureAwait(false);
                if (!Convert.ToHexString(hash).Equals(asi ? build.AsiSha256 : build.ExampleSha256,
                    StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        return true;
    }

    internal static async Task AppendLeonidaSubAsync(WorkshopItem item, string tempFile, IProgress<double>? progress,
        CancellationToken cancellation, HttpClient? httpClientOverride, string language)
    {
        if (!string.Equals(item.Id, "community.leonidasub", StringComparison.OrdinalIgnoreCase)) return;
        if (!IsLeonidaPackage(item, out var build))
            throw new InvalidDataException(Loc(language,
                "当前启动器尚未确认此 LeonidaSub 安装包与字幕库兼容。请检查启动器更新。",
                "目前的啟動器尚未確認此 LeonidaSub 安裝套件與字幕庫相容。請檢查啟動器更新。",
                "This launcher has not verified this LeonidaSub package against the subtitle libraries. Check for launcher updates.",
                "このランチャーでは、今回の LeonidaSub パッケージと字幕データの互換性が未確認です。ランチャーの更新をご確認ください。"));

        await MergeLeonidaLibrariesAsync(tempFile, item.PackageSha256!, LeonidaLibraries, progress,
            cancellation, httpClientOverride, language, build, item.SizeBytes).ConfigureAwait(false);
    }

    private static async Task MergeLeonidaLibrariesAsync(string tempFile, string programHash,
        LeonidaArchive[] libraries, IProgress<double>? progress, CancellationToken cancellation,
        HttpClient? httpClientOverride, string language, LeonidaBuild? build = null, long programBytes = 0)
    {
        string candidate = tempFile + $".{Guid.NewGuid():N}.merge";
        string asset = candidate + ".download";
        string invalid = Loc(language,
            "LeonidaSub 字幕库校验失败，已停止安装。", "LeonidaSub 字幕庫驗證失敗，已停止安裝。",
            "LeonidaSub subtitle verification failed. Installation stopped.",
            "LeonidaSub の字幕ライブラリを検証できなかったため、インストールを中止しました。");
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (libraries.Any(a => !LauncherWorkshopCatalogParser.ValidPackageMetadata(a.Bytes, a.Digest)))
                throw new InvalidDataException(invalid);
            using (var source = File.OpenRead(tempFile))
            {
                if (source.Length is <= 0 or > MaxPackageBytes || (build != null && source.Length != programBytes) ||
                    !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(source, cancellation).ConfigureAwait(false)),
                        programHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(invalid);
                source.Position = 0;
                using var program = new ZipArchive(source, ZipArchiveMode.Read);
                if (build != null && !await VerifyLeonidaBuildAsync(program, build, cancellation).ConfigureAwait(false))
                    throw new InvalidDataException(invalid);
                long remaining = MaxExpandedBytes - libraries.Sum(a => a.Members.Sum(m => m.Bytes));
                using var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var zip = new ZipArchive(output, ZipArchiveMode.Create);
                foreach (var file in program.Entries)
                {
                    if (file.Name.Length == 0) continue;
                    if (file.Length > remaining || file.FullName.Replace('\\', '/').TrimStart('/')
                        .StartsWith(LeonidaDbRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(invalid);
                    remaining -= file.Length;
                    await CopyMember(file, file.FullName, file.Length).ConfigureAwait(false);
                }

                long downloaded = 0, total = libraries.Sum(a => a.Bytes);
                progress?.Report(LeonidaProgramShare);
                foreach (var library in libraries)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var uri = new Uri($"{LeonidaRelease}LocalizationPlus-Database-{library.Channel}-2026.12.7.zip");
                    var meter = progress is null ? null : SegmentProgress(progress,
                        LeonidaProgramShare + LeonidaDataShare * downloaded / total, LeonidaDataShare * library.Bytes / total);
                    var result = await DownloadAndVerifyAsync(uri, asset, library.Digest, meter, cancellation,
                        httpClientOverride, language, library.Bytes).ConfigureAwait(false);
                    if (!result.Ok) throw new InvalidDataException($"{library.Channel} • {result.Error}");
                    if (new FileInfo(asset).Length != library.Bytes)
                        throw new InvalidDataException($"{library.Channel} • {invalid}");
                    using (var archive = ZipFile.OpenRead(asset))
                    {
                        foreach (var (file, size) in library.Members)
                        {
                            string relative = $"{library.Channel.ToLowerInvariant()}/{file}";
                            var entry = archive.GetEntry("GameSub/" + relative) ?? throw new InvalidDataException(invalid);
                            await CopyMember(entry, LeonidaDbRoot + relative, size).ConfigureAwait(false);
                        }
                    }
                    File.Delete(asset);
                    downloaded += library.Bytes;
                    progress?.Report(LeonidaProgramShare + LeonidaDataShare * downloaded / total);
                }

                async Task CopyMember(ZipArchiveEntry entry, string name, long size)
                {
                    if (entry.Length != size || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                        throw new InvalidDataException(invalid);
                    using var input = entry.Open();
                    using var destination = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                    await input.CopyToAsync(destination, cancellation).ConfigureAwait(false);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            if (new FileInfo(candidate).Length > MaxPackageBytes) throw new InvalidDataException(invalid);
            File.Move(candidate, tempFile, overwrite: true);
        }
        finally
        {
            File.Delete(asset);
            File.Delete(candidate);
        }
    }

    private static IProgress<double> SegmentProgress(IProgress<double> progress, double start, double share)
    {
        var segment = new LeonidaProgress(progress, start, share);
        return progress is TransferProgress transfer ? new TransferProgress(segment, transfer.ReportBytes) : segment;
    }

    private sealed class LeonidaProgress(IProgress<double> progress, double start, double share) : IProgress<double>
    {
        public void Report(double value) => progress.Report(start + share * Math.Clamp(value, 0, 1));
    }
}
