using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

namespace LauncherVI;

// Only the transport and account provider are simulated. Exercise the real route,
// same-login, cancellation and payload checks without sending player data.
internal static class CloudSaveChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS  cloud saves " + message);
    }

    private static async Task Reject<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T) { Check(true, message); return; }
        throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync()
    {
        var previous = LauncherAccountClient.CurrentSession;
        var status = LauncherOnlineStatus.Current;
        var network = LauncherOnlineStatus.NetworkToken;
        var request = LauncherData.RequestAsync;
        try
        {
            LauncherOnlineStatus.NetworkToken = default;
            LauncherOnlineStatus.Current = new();
            await ExerciseAsync();
        }
        finally
        {
            LauncherData.ResponseFormats = [];
            LauncherData.RequestAsync = request;
            LauncherAccountClient.CurrentSession = previous;
            LauncherOnlineStatus.Current = status;
            LauncherOnlineStatus.NetworkToken = network;
        }
    }

    private static async Task ExerciseAsync()
    {
        int renewals = 0;
        var access = new PreferenceAccess(() => LauncherAccountClient.CurrentSession, () => LauncherOnlineStatus.AccountRouting,
                () => LauncherOnlineStatus.Current, () => LauncherOnlineStatus.NetworkToken,
                () => { var site = LauncherConnectionRuntime.SiteRouteDecision; return (site.EffectiveSource, site.Automatic); },
                LauncherAccountClient.GetPreferencesAsync, LauncherAccountClient.SavePreferencesAsync);
        Task<bool> Renew(Snapshot login, CancellationToken token)
        {
            renewals++;
            LauncherAccountClient.CurrentSession = new(login.Uid, "renewed", null, login.Login);
            return Task.FromResult(true);
        }

        LauncherAccountClient.CurrentSession = new(1, null, null);
        Check(LauncherCloudSaveClient.Capture(access, Renew) is null, "a cached profile alone cannot access cloud saves");
        LauncherAccountClient.CurrentSession = new(1, "initial", null);
        foreach (var blocked in new[] { new OnlineStatusSnapshot(AccountsDisabled: true), new(ManualOffline: true) })
        {
            LauncherOnlineStatus.Current = blocked;
            Check(LauncherCloudSaveClient.Capture(access, Renew) is null, blocked.ManualOffline ? "manual offline" : "direct IP");
        }
        LauncherOnlineStatus.Current = new();
        var client = LauncherCloudSaveClient.Capture(access, Renew)!;
        const int chunk = 64 * 1024;
        byte[] archive = new byte[chunk * 2 + 7];
        new Random(42).NextBytes(archive);
        var item = new CloudSaveItem(new string('a', 32), DateTimeOffset.UtcNow, archive.Length,
            Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant(), "SARC0001~f3a9b5e1a0576e49");
        static byte[] Json(object data) => JsonSerializer.SerializeToUtf8Bytes(data, LauncherData.Json);
        var list = Json(new { ok = true, items = new[] { item } });
        const string path = "/api/launcher/cloud-saves";
        int calls = 0;
        var progress = new List<(long Sent, long Total)>();
        LauncherData.RequestAsync = async (message, limit, token) =>
        {
            calls++;
            var auth = message.Headers.Authorization;
            Check(auth?.Scheme == "Bearer" && message.Headers.CacheControl?.NoStore == true, "private authenticated request");
            if (calls > 1) Check(auth?.Parameter == "renewed", "same login uses the renewed credential");
            if (message.Method == HttpMethod.Post)
            {
                Check(message.RequestUri?.AbsolutePath == path && message.Headers.GetValues("X-Save-Slot").Single() == item.SlotId &&
                    message.Content?.Headers.ContentType?.MediaType == "application/zip" &&
                    message.Content.Headers.ContentLength == archive.Length &&
                    archive.SequenceEqual(await message.Content.ReadAsByteArrayAsync(token)), "single slot upload with a known length");
                if (calls == 1) throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
                return Json(new { ok = true, item });
            }
            if (message.RequestUri?.AbsolutePath == path) return list;
            Check(message.RequestUri?.AbsolutePath == $"{path}/{item.Id}", "item routes use the server id");
            if (message.Method == HttpMethod.Delete) return Json(new { ok = true });
            Check(limit == archive.Length, "download capped at advertised size");
            return archive;
        };
        Check(await client.UploadAsync(item.SlotId, archive, default, (sent, total) => progress.Add((sent, total))) == item &&
            renewals == 1, "retry once after a 401");
        long[] attempt = [0, chunk, 2 * chunk, archive.Length];
        Check(progress.All(p => p.Total == archive.Length) && progress.Select(p => p.Sent).SequenceEqual(attempt.Concat(attempt)),
            "report complete chunks and the last partial chunk, resetting on renewal");
        Check((await client.ListAsync(default)).Single() == item, "list backup metadata");
        Check(archive.SequenceEqual(await client.DownloadAsync(item, default)), "verified download");
        await client.DeleteAsync(item, default);
        Check(calls == 5, "delete acknowledged");

        const string format = "cnf-v1";
        const string repo = "recklessfish/cnf-v2";
        var cnf = client.ForRepository(repo);
        var native = item with { Format = format };
        Check(ReferenceEquals(cnf, cnf.ForRepository(repo.ToUpperInvariant())) &&
            ReferenceEquals(client, client.ForRepository("recklessfish/CNF-Larp")), "only standalone CNF uses a separate format");
        var methods = new List<HttpMethod>();
        LauncherData.RequestAsync = (message, _, _) =>
        {
            Check(message.Headers.GetValues("X-Save-Format").Single() == format, "CNF request pins native format");
            methods.Add(message.Method);
            if (message.Method == HttpMethod.Post)
            {
                Check(message.Headers.GetValues("X-Save-Slot").Single() == item.SlotId, "native slot identity");
                return Task.FromResult(Json(new { ok = true, format, item = native }));
            }
            if (message.Method == HttpMethod.Delete) return Task.FromResult(Json(new { ok = true, format }));
            return Task.FromResult(message.RequestUri!.AbsolutePath == path
                ? Json(new { ok = true, format, items = new[] { native } }) : archive);
        };
        LauncherData.ResponseFormats = [format];
        Check(await cnf.UploadAsync(item.SlotId, archive, default) == native &&
            (await cnf.ListAsync(default)).Single() == native &&
            archive.SequenceEqual(await cnf.DownloadAsync(native, default)), "CNF upload, list and verified download");
        await cnf.DeleteAsync(native, default);
        await Reject<InvalidDataException>(() => cnf.DeleteAsync(item, default), "CNF refuses a generic deletion");
        await Reject<InvalidDataException>(() => client.DownloadAsync(native, default), "generic client refuses CNF download");
        Check(methods.SequenceEqual([HttpMethod.Post, HttpMethod.Get, HttpMethod.Get, HttpMethod.Delete]),
            "mismatched items rejected before sending a request");
        foreach (var headers in new string[][] { [], ["other"], [format, format] })
        {
            LauncherData.ResponseFormats = headers;
            await Reject<InvalidDataException>(() => cnf.DownloadAsync(native, default),
                "missing, wrong or duplicated format header rejects even a matching archive");
        }
        LauncherData.ResponseFormats = [format];
        LauncherData.RequestAsync = (_, _, _) => Task.FromResult(Json(new { ok = true, items = Array.Empty<object>() }));
        await Reject<InvalidDataException>(() => cnf.ListAsync(default), "unmarked empty list from an old gateway");
        LauncherData.RequestAsync = (_, _, _) => Task.FromResult(Json(new { ok = true, format, items = new[] { item } }));
        await Reject<InvalidDataException>(() => cnf.ListAsync(default), "generic record in a CNF list");
        LauncherData.RequestAsync = (message, _, _) =>
        {
            Check(!message.Headers.Contains("X-Save-Format"), "switching back leaves generic requests unchanged");
            return Task.FromResult(list);
        };
        await Reject<InvalidDataException>(() => client.ListAsync(default), "generic client rejects a native response header");
        LauncherData.ResponseFormats = [];
        Check((await cnf.ForRepository("other/cnf-v2").ListAsync(default)).Single() == item, "generic list restored");

        using var interrupted = new CancellationTokenSource();
        using var body = new MemoryStream();
        LauncherData.RequestAsync = async (message, _, token) =>
        {
            await message.Content!.CopyToAsync(body, token);
            return Json(new { ok = true, item });
        };
        await Reject<OperationCanceledException>(() => client.UploadAsync(item.SlotId, archive, interrupted.Token, (sent, _) =>
        {
            if (sent == chunk && body.Length == sent) interrupted.Cancel();
        }), "cancel a partially sent upload");
        Check(body.Length == chunk, "progress follows each completed write and cancellation stops the next one");

        LauncherData.RequestAsync = (_, _, _) => Task.FromResult(new byte[archive.Length]);
        await Reject<InvalidDataException>(() => client.DownloadAsync(item, default), "corrupt download");
        LauncherData.RequestAsync = (_, _, _) => Task.FromResult(Json(new { ok = true, item = item with { Bytes = 3 } }));
        await Reject<InvalidDataException>(() => client.UploadAsync(item.SlotId, archive, default), "mismatched upload receipt");
        LauncherData.RequestAsync = (_, _, _) => Task.FromResult(Json(new { ok = true, items = new[] { item, item } }));
        await Reject<InvalidDataException>(() => client.ListAsync(default), "ambiguous id");
        calls = 0;
        LauncherData.RequestAsync = (_, _, _) => { calls++; throw new HttpRequestException(null, null, HttpStatusCode.BadGateway); };
        await Reject<InvalidDataException>(() => client.DeleteAsync(item with { Id = "../other" }, default), "invalid id");
        await Reject<OperationCanceledException>(() => client.ListAsync(new(true)), "cancel before transfer");
        await Reject<HttpRequestException>(() => client.UploadAsync(item.SlotId, archive, default), "lost write acknowledgement");
        Check(calls == 1, "no replay on another gateway after an ambiguous write");
        LauncherData.RequestAsync = (_, _, _) => throw new TaskCanceledException("timeout");
        await Reject<HttpRequestException>(() => client.UploadAsync(item.SlotId, archive, default), "timeout is a network failure, not caller cancellation");
        LauncherData.RequestAsync = (message, _, _) => message.RequestUri?.Host == "first.invalid"
            ? throw new HttpRequestException() : Task.FromResult(list);
        Check((await client.ListAsync(default)).Single() == item, "read falls back on a network failure");

        calls = 0;
        LauncherData.RequestAsync = (_, _, _) => { calls++; throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized); };
        await Reject<LauncherAuthorizationUnavailableException>(() => client.ListAsync(default), "rejected renewal stops the request");
        Check(calls == 2 && renewals == 2, "one renewal per operation and no 401 fallback");
        using var stopped = new CancellationTokenSource();
        LauncherData.RequestAsync = (_, _, _) =>
        {
            stopped.Cancel();
            return Task.FromResult(archive);
        };
        await Reject<OperationCanceledException>(() => client.DownloadAsync(item, stopped.Token), "cancelled download discarded");

        LauncherData.RequestAsync = (_, _, _) =>
        {
            LauncherAccountClient.CurrentSession = new(1, "signed-back-in", null);
            return Task.FromResult(archive);
        };
        await Reject<LauncherAuthorizationUnavailableException>(() => client.DownloadAsync(item, default), "late download after re-login");
        client = LauncherCloudSaveClient.Capture(access, Renew)!;
        LauncherOnlineStatus.Current = new(AccountRouteVersion: 2);
        await Reject<LauncherAuthorizationUnavailableException>(() => client.DeleteAsync(item, default), "stale route cannot delete");
        client = LauncherCloudSaveClient.Capture(access, Renew)!;
        LauncherAccountClient.CurrentSession = new(2, "other", null);
        await Reject<LauncherAuthorizationUnavailableException>(() => client.UploadAsync(item.SlotId, archive, default), "new login cannot publish an earlier selection");
    }
}
