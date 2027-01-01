using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

// Only compiled into WorkshopStoreChecks. No production setting selects a different trust root.
internal static class WorkshopCompatibility
{
    private static readonly AsyncLocal<WorkshopCompatibilityStore?> Fixture = new();
    internal static WorkshopCompatibilityEntry? Find(string id, string version, string sha256) =>
        Fixture.Value?.Find(id, version, sha256);

    internal static WorkshopCompatibilityStore? SwapFixture(WorkshopCompatibilityStore? store)
    {
        var previous = Fixture.Value;
        Fixture.Value = store;
        return previous;
    }
}

internal static class CompatibilityChecks
{
    private const string Id = "community.kerosene";
    private const string Version = "0.16.0-alpha";
    private static readonly string Digest = new('a', 64);

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handler(byte[] response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Require(request.Method == HttpMethod.Get &&
                request.RequestUri?.AbsoluteUri == "https://dl.ramirinko.top/workshop/compatibility/v1.json", "fixed feed");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(response) });
        }
    }

    private static void Require(bool success, string name)
    {
        if (!success) throw new InvalidOperationException(name);
    }

    // Offline preflight for the exact catalog to be published. The signer checks each
    // ZIP separately. This also checks ID, layout, package URL and built-in precedence.
    internal static void CheckCatalog(string envelopePath, string catalogPath)
    {
        var path = Path.GetFullPath(envelopePath);
        Require(new FileInfo(path).Length is > 0 and <= WorkshopCompatibilityManifest.MaxEnvelopeBytes, "envelope length");
        WorkshopCompatibilityManifest.Verify(File.ReadAllBytes(path), WorkshopCompatibilityManifest.PublicKeyPem,
            DateTimeOffset.UtcNow);
        var catalog = LauncherWorkshopCatalogParser.ParseExtensionsJson(File.ReadAllText(catalogPath));
        var store = new WorkshopCompatibilityStore(path, WorkshopCompatibilityManifest.PublicKeyPem, TimeProvider.System);
        var saved = WorkshopCompatibility.SwapFixture(store);
        try
        {
            foreach (var id in new[] { Id, "community.leonidasub" })
            {
                var item = catalog.Items.Single(i => i.Id == id);
                Require(item.TryPackage(out _) && LauncherWorkshopStore.IsCompatibleWorkshopPackage(item),
                    $"Unsupported workshop catalog item {id} {item.Version}.");
            }
        }
        finally { WorkshopCompatibility.SwapFixture(saved); }
    }

    internal static async Task RunAsync(string root)
    {
        using var key = RSA.Create(3072);
        var clock = new Clock();
        string path = Path.Combine(root, "compatibility", "signed.json");
        string pem = key.ExportSubjectPublicKeyInfoPem();
        WorkshopCompatibilityStore NewStore() => new(path, pem, clock);
        bool Allowed(WorkshopCompatibilityStore store) => store.Find(Id, Version, Digest.ToUpperInvariant()) != null;
        var active = NewStore();
        string entry = JsonSerializer.Serialize(new { id = Id, version = Version, packageSha256 = Digest });
        string entries = "[" + entry + "]";
        string Payload(long revision, string list, int offset = 0, int lifetime = 3600)
        {
            long start = clock.Now.ToUnixTimeSeconds() + offset;
            return $$"""{"schema":"launcher-vi.workshop-compatibility.v1","revision":{{revision}},"issuedAt":{{start}},"expiresAt":{{start + lifetime}},"entries":{{list}}}""";
        }

        byte[] Sign(string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            byte[] signature = key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            return JsonSerializer.SerializeToUtf8Bytes(new { payload, signature });
        }
        Task Load(WorkshopCompatibilityStore store, byte[] bytes) =>
            store.RefreshAsync(_ => new HttpClient(new Handler(bytes)), CancellationToken.None);
        void Reject(byte[] envelope, string name)
        {
            try { WorkshopCompatibilityManifest.Verify(envelope, pem, clock.Now); }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException or FormatException or JsonException)
            { return; }
            throw new InvalidOperationException(name);
        }

        var original = Sign(Payload(10, entries));
        string body = Payload(11, entries);
        Reject(Sign(body.Replace("\"revision\":11", "\"revision\":11,\"revision\":12")), "duplicate revision");
        Reject(Sign(Payload(11, "[" + entry + "," + entry + "]")), "duplicate entry");
        Reject(Sign(body.Replace(Id, "community.other")), "unexpected Mod");
        Reject(Sign(body.Replace(Version, "../1.0.0")), "invalid version");
        Reject(Sign(body.Replace(Digest, "invalid")), "invalid digest");
        Reject(Sign(body.Replace("\"id\":", "\"script\":\"no\",\"id\":")), "unknown property");
        Reject(Sign(Payload(11, entries, 1)), "not yet valid");
        Reject(Sign(Payload(11, entries, -3600)), "expired");
        Reject(Sign(Payload(11, entries, lifetime: 90 * 86400 + 1)), "excessive lifetime");
        Reject(new byte[65_537], "oversize");
        using var originalDoc = JsonDocument.Parse(original);
        byte[] tampered = JsonSerializer.SerializeToUtf8Bytes(new
        {
            payload = Encoding.UTF8.GetBytes(body),
            signature = originalDoc.RootElement.GetProperty("signature").GetString()
        });
        Reject(tampered, "tampered");
        Require(!Allowed(active), "not pre-authorized");
        await Load(active, original);
        Require(Allowed(active) && Allowed(NewStore()), "offline restart");
        Require(active.Find(Id, Version, new string('b', 64)) is null &&
            active.Find(Id, "0.16.1-alpha", Digest) is null, "exact match");

        foreach (var bad in new[] { tampered, Sign(Payload(9, "[]")), Sign(Payload(10, "[]")), new byte[65_537] })
        {
            var retry = NewStore();
            await Load(retry, bad);
            Require(Allowed(retry) && File.ReadAllBytes(path).SequenceEqual(original), "last good persisted");
        }
        var offline = NewStore();
        await offline.RefreshAsync(_ => throw new HttpRequestException("offline"), CancellationToken.None);
        Require(Allowed(offline), "offline grant");
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            try
            {
                await offline.RefreshAsync(_ => throw new Exception("unexpected fetch"), cts.Token);
                throw new InvalidOperationException("ignored cancellation");
            }
            catch (OperationCanceledException) { }
        }
        var broken = NewStore();
        int calls = 0;
        HttpClient Broken(TimeSpan timeout)
        {
            calls++;
            throw new System.ComponentModel.Win32Exception(5);
        }
        await broken.RefreshAsync(Broken, default);
        await broken.RefreshAsync(Broken, default);
        Require(Allowed(broken) && calls == 1, "client failure retains cached grants and backs off");
        clock.Now = clock.Now.AddMinutes(1);
        await broken.RefreshAsync(Broken, default);
        Require(calls == 2 && Allowed(broken), "optional feed retries after backoff");

        var concurrent = NewStore();
        int attempts = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => concurrent.RefreshAsync(timeout =>
        {
            Interlocked.Increment(ref attempts);
            return new HttpClient(new Handler(original));
        }, CancellationToken.None)));
        Require(attempts == 1, "refresh coalescing");

        var shared = NewStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var stop = new CancellationTokenSource())
        {
            int requests = 0;
            HttpClient Open(TimeSpan timeout)
            {
                Interlocked.Increment(ref requests);
                entered.TrySetResult();
                resume.Task.Wait(TimeSpan.FromSeconds(5));
                return new HttpClient(new Handler(original));
            }
            var first = shared.RefreshAsync(Open, stop.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var second = shared.RefreshAsync(Open, default);
            try
            {
                stop.Cancel();
                try { await first; throw new InvalidOperationException("cancelled view still waiting"); }
                catch (OperationCanceledException) { }
                Require(!second.IsCompleted, "other view retains shared request");
            }
            finally { resume.TrySetResult(); }
            await second;
            Require(requests == 1 && Allowed(shared), "one signed request despite view cancellation");
        }
        WorkshopCompatibility.SwapFixture(shared);
        await Task.Run(() =>
        {
            WorkshopCompatibility.SwapFixture(null);
            Require(WorkshopCompatibility.Find(Id, Version, Digest) == null, "isolated empty fixture");
        });
        Require(WorkshopCompatibility.Find(Id, Version, Digest) != null, "parent fixture preserved");
        WorkshopCompatibility.SwapFixture(null);

        clock.Now = clock.Now.AddHours(1);
        Require(!Allowed(active) && !Allowed(NewStore()), "expiry without restart");
        await Load(active, Sign(Payload(9, entries)));
        Require(!Allowed(active), "expired grant still sets floor");
        await Load(NewStore(), Sign(Payload(12, "[]")));
        var stale = NewStore();
        await Load(stale, Sign(Payload(11, entries)));
        Require(!Allowed(stale) && !Allowed(NewStore()), "empty signed rollback");
        File.WriteAllText(path, "not json");
        Require(!Allowed(NewStore()), "corrupt cache");

        long revision = 20;
        var saved = WorkshopCompatibility.SwapFixture(null);
        try
        {
            CompatibilityModChecks.Run(root, list =>
            {
                var fixture = NewStore();
                Load(fixture, Sign(Payload(++revision, list))).GetAwaiter().GetResult();
                WorkshopCompatibility.SwapFixture(fixture);
            });
        }
        finally { WorkshopCompatibility.SwapFixture(saved); }
    }
}
