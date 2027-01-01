#if MODULE_FAULT_TESTS
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

internal sealed partial class PluginWorker
{
    internal static bool ProbeAdmin => Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_ADMIN") == "1";
    internal static bool ProbeSignedIn => Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_STYLE") == "1";
    internal static string StyleFile(string pid) => System.IO.Path.Combine(Engine.LauncherPaths.DataDir, "probe-style-" + pid);
    private sealed class OfflineDanmaku : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (ProbeSignedIn && request.RequestUri?.AbsolutePath == "/api/launcher/preferences")
            {
                string file = StyleFile(Environment.ProcessId.ToString());
                if (request.Method == HttpMethod.Put && request.Content != null)
                {
                    string json = await request.Content.ReadAsStringAsync(token);
                    System.IO.File.WriteAllText(file + ".tmp", json);
                    System.IO.File.Move(file + ".tmp", file, true);
                }
                var preferences = JsonSerializer.Deserialize<JsonElement>(System.IO.File.Exists(file)
                    ? System.IO.File.ReadAllText(file) : """{"color":"default","rankTags":[]}""");
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        colors = new[] { "default", "sky" }, rankTags = new[] { "sponsor" }, preferences
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/danmaku/like" &&
                request.Content != null)
            {
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
                var id = body.RootElement.GetProperty("id").GetGuid();
                System.IO.File.WriteAllText(StyleFile(Environment.ProcessId.ToString()) + ".like", id.ToString());
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"count":1}""") };
            }
            const string sample = "00000000-0000-4000-8000-000000000101";
            const string third = "00000000-0000-4000-8000-000000000104";
            const string second = "00000000-0000-4000-8000-000000000103";
            if (ProbeAdmin && request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsolutePath == "/api/launcher/danmaku/admin/word-review" && request.Content != null)
            {
                string marker = StyleFile(Environment.ProcessId.ToString());
                if (System.IO.File.Exists(marker + ".revoke")) return new(HttpStatusCode.Forbidden);
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
                if (body.RootElement.GetProperty("messageId").GetString() == third &&
                    body.RootElement.GetProperty("action").GetString() == "ban" &&
                    body.RootElement.GetProperty("duration").GetString() == "17d")
                {
                    System.IO.File.AppendAllText(marker + ".custom", "1");
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"status":"banned","muted":true}""") };
                }
                if (body.RootElement.GetProperty("messageId").GetString() == second &&
                    body.RootElement.GetProperty("action").GetString() == "ban" &&
                    body.RootElement.GetProperty("duration").GetString() == "24h")
                {
                    System.IO.File.AppendAllText(marker + ".ban", "1");
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"status":"banned","muted":true}""") };
                }
                if (body.RootElement.GetProperty("messageId").GetString() != sample ||
                    body.RootElement.GetProperty("action").GetString() != "release")
                    return new(HttpStatusCode.BadRequest);
                System.IO.File.AppendAllText(marker + ".release", "1");
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"status":"released"}""") };
            }
            const string mute = "00000000-0000-4000-8000-000000000102";
            if (ProbeAdmin && request.Method == HttpMethod.Delete &&
                request.RequestUri?.AbsolutePath == "/api/launcher/danmaku/admin/mutes/" + mute)
            {
                string marker = StyleFile(Environment.ProcessId.ToString());
                if (System.IO.File.Exists(marker + ".revoke")) return new(HttpStatusCode.Forbidden);
                System.IO.File.AppendAllText(marker + ".lift", "1");
                return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
            if (request.Method != HttpMethod.Get) return new(HttpStatusCode.MethodNotAllowed);
            var path = request.RequestUri?.AbsolutePath;
            if (ProbeAdmin && path != null && path.StartsWith("/api/launcher/danmaku/", StringComparison.Ordinal))
            {
                string marker = StyleFile(Environment.ProcessId.ToString());
                bool granted = !System.IO.File.Exists(marker + ".revoke");
                if (path.EndsWith("/status", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                        { canModerate = granted, staff = granted ? "moderator" : "", muted = false })) };
                if (granted && path.EndsWith("/nonce", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"nonce":"offline-review"}""") };
                if (path.EndsWith("/mutes", StringComparison.Ordinal) || path.EndsWith("/word-review", StringComparison.Ordinal))
                {
                    if (!granted) return new(HttpStatusCode.Forbidden);
                    System.IO.File.WriteAllText(marker + "." + System.IO.Path.GetFileName(path), "read");
                    if (path.EndsWith("/mutes", StringComparison.Ordinal) && !System.IO.File.Exists(marker + ".lift"))
                        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            mutes = new[] { new { id = mute, nickname = "Offline", duration = "1h" } }
                        })) };
                    if (path.EndsWith("/word-review", StringComparison.Ordinal) && !System.IO.File.Exists(marker + ".custom"))
                        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            records = new[] { new { id = System.IO.File.Exists(marker + ".ban") ? third : System.IO.File.Exists(marker + ".release") ? second : sample, status = "pending", message = new { text = "Offline review" } } }
                        })) };
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"mutes":[],"records":[]}""") };
                }
            }
            if (path == "/api/danmaku/events")
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (path == "/api/danmaku/mentions")
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"entries":[{"uid":1,"nickname":"Tester","online":true,"type":"account"},{"uid":2,"nickname":"TestTwo","online":true,"type":"account"},{"uid":3,"nickname":"TestOff","online":false,"type":"account"}]}""",
                        Encoding.UTF8, "application/json")
                };
            int count = path switch
            {
                "/api/danmaku/history" => 50,
                "/api/danmaku/recent" => 12,
                _ => 0
            };
            if (count == 0) return new(HttpStatusCode.NotFound);
            var messages = Enumerable.Range(1, count).Select(i => new
            {
                id = $"00000000-0000-4000-8000-{i:D12}", text = $"离线回放 · History {i}", nickname = $"Tester {i}"
            });
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { messages }), Encoding.UTF8, "application/json")
            };
        }
    }
}
#endif
