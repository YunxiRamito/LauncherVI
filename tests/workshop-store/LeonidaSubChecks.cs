using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace LauncherVI;

internal static class LeonidaSubChecks
{
    internal static void Run(string testRoot) =>
        LauncherWorkshopStore.CheckLeonidaSubAsync(testRoot).GetAwaiter().GetResult();
}

// Keep the fixture pins, alternate manifests and test transport out of the application build.
internal static partial class LauncherWorkshopStore
{
    // Offline preflight for the workshop maintainer. Use the candidate catalog and the final
    // repacked VISE archive, never the author's standalone download.
    internal static void CheckLeonidaRelease(string catalog, string package)
    {
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(File.ReadAllText(catalog)).Items
            .Single(i => i.Id == "community.leonidasub");
        using var file = File.OpenRead(package);
        if (!IsLeonidaPackage(item, out var build) || file.Length != item.SizeBytes ||
            !Convert.ToHexString(SHA256.HashData(file)).Equals(item.PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unverified LeonidaSub {item.Version} workshop archive or subtitle mapping.");
        if (build == null) return;
        file.Position = 0;
        using var program = new ZipArchive(file, ZipArchiveMode.Read);
        if (!VerifyLeonidaBuildAsync(program, build, default).GetAwaiter().GetResult())
            throw new InvalidDataException($"Invalid LeonidaSub {item.Version} payload or subtitle generation.");
    }

    private sealed class LibraryMeter : IProgress<double>
    {
        internal readonly List<double> Values = [];
        public void Report(double value) => Values.Add(value);
    }

    private sealed class LibraryHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(files[request.RequestUri!.AbsoluteUri])
            });
        }
    }

    internal static async Task CheckLeonidaSubAsync(string testRoot)
    {
        static void Expect(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
        }
        static byte[] Pack(IEnumerable<string> names)
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
                foreach (string name in names)
                {
                    using var data = zip.CreateEntry(name).Open();
                    data.WriteByte(42);
                }
            return memory.ToArray();
        }
        static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

        var root = Directory.CreateDirectory(Path.Combine(testRoot, "leonida")).FullName;
        string path = Path.Combine(root, "program.zip");
        byte[] program = Pack(["plugins/LeonidaSub.asi", "plugins/LeonidaSub/NOTICE.md"]);
        File.WriteAllBytes(path, program);
        var files = new Dictionary<string, byte[]>();
        const string rootUrl = "https://dl.ramirinko.top/workshop/data/leonidasub/2026.12.7/";
        Expect(LeonidaRelease == rootUrl, "Subtitle requests must use the project mirror");
        Expect(LeonidaLibraries.Select(a => (a.Channel, a.Bytes)).SequenceEqual(
            [("Music", 50_673_095L), ("Radio", 36_241_317L), ("NPC", 83_148_109L)]), "Wrong pinned subtitle sizes");
        var libraries = LeonidaLibraries.Select(a =>
        {
            var members = a.Members.Select(m => (m.File, Bytes: 1L)).ToArray();
            byte[] data = Pack(members.Select(m => $"GameSub/{a.Channel.ToLowerInvariant()}/{m.File}")
                .Append("GameSub/../../untrusted.exe").Append("plugins/untrusted.asi"));
            files[$"{rootUrl}LocalizationPlus-Database-{a.Channel}-2026.12.7.zip"] = data;
            return new LeonidaArchive(a.Channel, data.Length, Digest(data), members);
        }).ToArray();
        var handler = new LibraryHandler(files);
        using var http = new HttpClient(handler);
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"id":"unrelated","kind":"mod","version":"0.2.1"}]}
            """).Items.Single();
        var meter = new LibraryMeter();
        var review = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"id":"community.leonidasub","kind":"mod","version":"0.2.9","packageMode":"mod-package",
              "installLayout":"vise-plugins","dependencies":["community.vise"],
              "visePackage":{"sizeBytes":1708047,"sha256":"54faeebe1b2fee9b5fdea89bf53c934fb4c1c132553eea3263d299895e18d7b3"}}]}
            """).Items.Single();
        Expect(IsLeonidaPackage(review), "Current VISE catalog entry must accept the reviewed libraries");
        foreach (var (version, hash) in new[] {
            ("0.2.1", Leonida021Sha256), ("0.2.2", Leonida022Sha256),
            ("0.2.7", Leonida027Sha256), ("0.2.8", Leonida028Sha256), ("0.2.9", Leonida029Sha256) })
        {
            var release = review with { Version = version, PackageSha256 = hash.ToUpperInvariant() };
            Expect(IsLeonidaPackage(release) && !IsLeonidaPackage(release with { Version = "0.2.3" }) &&
                   !IsLeonidaPackage(release with { PackageSha256 = new string('0', 64) }),
                   $"Expected an exact program and subtitle pairing for {version}");
        }
        Expect(!IsLeonidaPackage(review with { Version = "0.2.7" }) &&
               !IsLeonidaPackage(review with { InstallLayout = "mods-dir" }) &&
               !IsLeonidaPackage(review with { Id = "unrelated" }) &&
               !IsLeonidaPackage(review with { PackageSha256 = null }), "Rejected pairing accepted");

        var current = review with {
            Version = "1.0.0", PackageSha256 = Digest(program), SizeBytes = program.Length,
            PackageUrl = "https://dl.ramirinko.top/workshop/mods/community.leonidasub/1.0.0/LeonidaSub-1.0.0-vise.zip"
        };
        Expect(IsLeonidaPackage(current, out var reviewed) && reviewed == Leonida100 &&
            !IsLeonidaPackage(current with { Version = "1.0.1" }) &&
            !IsLeonidaPackage(current with { PackageUrl = current.PackageUrl + "?other" }) &&
            !IsLeonidaPackage(current with { PackageHosting = "github" }) &&
            !IsLeonidaPackage(current with { PackageSha256 = new string('z', 64) }) &&
            !IsLeonidaPackage(current with { SizeBytes = 0 }) &&
            !IsLeonidaPackage(current with { InstallLayout = "mods-dir" }), "Bad LeonidaSub catalog preflight");
        try
        {
            await AppendLeonidaSubAsync(current, path, null, default, http, "en");
            throw new InvalidOperationException("Matching catalog hash authorized an unreviewed program");
        }
        catch (InvalidDataException) { }
        Expect(handler.Requests == 0 && File.ReadAllBytes(path).SequenceEqual(program),
            "Unverified build changed the original program or requested subtitles");

        // An outer package hash can change without changing the reviewed payload.
        var fixture = new LeonidaBuild(1, Digest([42]), Digest([43]));
        static byte[] Repack(string marker, string readme = "README.md", byte asi = 42, byte example = 43,
            string? link = null, CompressionLevel level = CompressionLevel.Fastest)
        {
            using var data = new MemoryStream();
            using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
            {
                foreach (var name in new[] { "WORKSHOP.txt", "CHANGELOG.md", "LICENSE", "NOTICE.md", "README.en.md",
                    readme, "THIRD-PARTY-LICENSES.txt", "plugins/LeonidaSub.asi", "plugins/LeonidaSub.example.toml" })
                {
                    var entry = zip.CreateEntry(name, level);
                    if (link == name) entry.ExternalAttributes = unchecked((int)0xa1ff0000);
                    using var content = entry.Open();
                    if (name == "WORKSHOP.txt") content.Write(System.Text.Encoding.UTF8.GetBytes(marker));
                    else content.WriteByte(name.EndsWith(".asi") ? asi : example);
                }
            }
            return data.ToArray();
        }
        async Task<bool> Accept(byte[] packed, LeonidaBuild build)
        {
            using var archive = new ZipArchive(new MemoryStream(packed), ZipArchiveMode.Read);
            return await VerifyLeonidaBuildAsync(archive, build, default);
        }
        byte[] valid = Repack(LeonidaManifest);
        byte[] other = Repack($"Info\r\n{LeonidaManifest}\r\n", level: CompressionLevel.NoCompression);
        Expect(Digest(valid) != Digest(other) && await Accept(valid, fixture) && await Accept(other, fixture) &&
            !await Accept(valid, Leonida100), "Only identical reviewed contents may be repacked");
        foreach (var invalid in new[] { Repack("unknown"), Repack(LeonidaManifest + "\n" + LeonidaManifest),
            Repack(LeonidaManifest, asi: 99), Repack(LeonidaManifest, example: 99),
            Repack(LeonidaManifest, "plugins/LeonidaSub.toml"), Repack(LeonidaManifest, "plugins/extra.asi"),
            Repack(LeonidaManifest, "LICENSE"), Repack(LeonidaManifest, "../README.md"),
            Repack(LeonidaManifest, link: "plugins/LeonidaSub.asi") })
            Expect(!await Accept(invalid, fixture), "Invalid repack accepted");
        Expect(ReferenceEquals(LeonidaProgramProgress(item, meter), meter), "Other Mods must keep their progress");
        LeonidaProgramProgress(item with { Id = "community.leonidasub" }, meter)!.Report(1);
        Expect(meter.Values.Single() == 0.01, "Program download should occupy one percent");
        await AppendLeonidaSubAsync(item, path, null, default, http, "en");
        try
        {
            await AppendLeonidaSubAsync(item with { Id = "community.leonidasub", Version = "0.2.2",
                InstallLayout = "vise-plugins", PackageMode = "mod-package", PackageSha256 = Leonida021Sha256 },
                path, null, default, http, "en");
            throw new InvalidOperationException("Unreviewed version accepted");
        }
        catch (InvalidDataException) { }
        Expect(handler.Requests == 0, "Unrelated and unreviewed releases must not download subtitle assets.");

        async Task Reject(LeonidaArchive[] plan, string? expected = null, CancellationToken cancellation = default)
        {
            try
            {
                await MergeLeonidaLibrariesAsync(path, expected ?? Digest(program), plan, null, cancellation, http, "en");
                throw new InvalidOperationException("Invalid subtitle input accepted");
            }
            catch (InvalidDataException) when (!cancellation.IsCancellationRequested) { }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            Expect(File.ReadAllBytes(path).SequenceEqual(program), "Failed merge changed the verified program");
            Expect(Directory.EnumerateFiles(root).Count() == 1, "Partial subtitles left behind");
        }

        await Reject(libraries, cancellation: new CancellationToken(true));
        await Reject(libraries, new string('0', 64));
        Expect(handler.Requests == 0, "Cancelled or unverified program triggered a download");
        await Reject([libraries[0], libraries[1] with { Digest = new string('0', 64) }]);
        await Reject([libraries[0] with { Members = [("tracks.sqlite", 2)] }]);
        await Reject([libraries[0] with { Members = [("missing.sqlite", 1)] }]);
        await Reject([libraries[0] with { Members = [("tracks.sqlite", MaxPackageBytes * 2)] }]);
        int baseline = handler.Requests;
        await MergeLeonidaLibrariesAsync(path, Digest(program), libraries, meter, default, http, "en");
        // Music was fully verified before the earlier Radio digest failure. Retry only the missing channels.
        Expect(handler.Requests == baseline + 2, "Expected to reuse verified Music and fetch Radio and NPC");
        string next = Path.Combine(root, "other-build.zip");
        File.WriteAllBytes(next, program);
        await MergeLeonidaLibrariesAsync(next, Digest(program), libraries, null, default, http, "en");
        Expect(handler.Requests == baseline + 2, "New builds must reuse all three verified archives");
        Expect(meter.Values.SequenceEqual(meter.Values.Order()) && Math.Abs(meter.Values[^1] - 0.98) < 1e-9,
            "Subtitle progress must increase monotonically and finish at 98 percent");
        using var merged = ZipFile.OpenRead(path);
        Expect(merged.Entries.Count == 11 && merged.GetEntry("plugins/LeonidaSub.asi") != null &&
            merged.GetEntry("plugins/LeonidaSub/NOTICE.md") != null, "Lost original files or copied extra files");
        foreach (var library in libraries)
            foreach (var (name, _) in library.Members)
            {
                var entry = merged.GetEntry($"{LeonidaDbRoot}{library.Channel.ToLowerInvariant()}/{name}");
                using var content = entry!.Open();
                Expect(content.ReadByte() == 42 && content.ReadByte() == -1, $"Bad subtitle contents for {name}");
            }
    }
}
