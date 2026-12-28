using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>One-way, per-message sound claims. Neither the pairing hash nor the OAuth state goes on the wire.</summary>
internal static class MentionSoundSync
{
    private static string FilePath => Path.Combine(LauncherPaths.DataDir, "notice-pair.dat");
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static void Pair(string state)
    {
        try { File.WriteAllText(FilePath, Hash("notice-v1:" + state)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void Claim(string id) => _ = Task.Run(async () =>
    {
        try
        {
            if (!File.Exists(FilePath) || File.GetLastWriteTimeUtc(FilePath) < DateTime.UtcNow.AddDays(-90)) return;
            string pair = await File.ReadAllTextAsync(FilePath);
            if (pair.Length != 64 || !pair.All(char.IsAsciiHexDigit)) return;
            var client = LauncherConnectionHttp.GetSharedClient(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = await client.PostAsJsonAsync("https://vi.ramirinko.top/api/danmaku/notice-sound",
                new { claim = Hash(pair + ":" + id) }, timeout.Token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException) { }
    });
}
