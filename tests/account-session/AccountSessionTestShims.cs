using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        internal static string DataDir { get; set; } = Path.Combine(Path.GetTempPath(), "LauncherVI-account-test");
    }

    internal static class LauncherLog
    {
        internal static readonly List<string> Entries = [];
        internal static void Write(string category, string message) => Entries.Add($"[{category}] {message}");
    }
}

namespace LauncherVI
{
    internal sealed record LauncherDanmakuStyle(string Id);
    internal sealed record LauncherAccount(string Username, string Nickname, string Avatar, string[] RankTags)
    {
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long Uid { get; init; }
        public LauncherDanmakuStyle? DanmakuStyle { get; init; }
    }

    internal enum LauncherRenewalOutcome
    {
        Renewed,
        Rejected,
        TransientFailure,
    }

    internal static class LauncherData
    {
        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        internal static Func<HttpRequestMessage, int, CancellationToken, Task<byte[]>> RequestAsync =
            (_, _, _) => throw new InvalidOperationException("Unexpected HTTP request.");
        internal static string[] ResponseFormats = [];
        internal static async Task<byte[]> RequestCheckedAsync(HttpRequestMessage request, int maxBytes,
            CancellationToken token, Action<System.Net.Http.Headers.HttpResponseHeaders> validate)
        {
            var bytes = await RequestAsync(request, maxBytes, token);
            using var response = new HttpResponseMessage();
            if (ResponseFormats.Length > 0) response.Headers.Add("X-Save-Format", ResponseFormats);
            validate(response.Headers);
            return bytes;
        }
    }

    internal static class LauncherBuildInfo
    {
        internal static string DisplayVersion => "0.3.0.1";
    }
}
