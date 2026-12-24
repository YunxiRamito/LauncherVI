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
        if (!IsLeonidaPackage(item) || file.Length != item.SizeBytes ||
            !Convert.ToHexString(SHA256.HashData(file)).Equals(item.PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unverified LeonidaSub {item.Version} workshop archive or subtitle mapping.");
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
