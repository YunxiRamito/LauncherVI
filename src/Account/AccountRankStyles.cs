using System.Net.Http;

namespace LauncherVI;

internal sealed class AccountRankStyles
{
    private DateTimeOffset _next;
    private int _generation;

    internal async Task<bool> RefreshAsync(Func<HttpClient> client, CancellationToken lifetime, CancellationToken network)
    {
        if (lifetime.IsCancellationRequested || network.IsCancellationRequested || DateTimeOffset.UtcNow < _next)
            return false;
        var generation = ++_generation;
        _next = DateTimeOffset.UtcNow.AddMinutes(10);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime, network);
        cancel.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var response = await client().GetAsync("https://vi.ramirinko.top/api/launcher/rank-styles",
                HttpCompletionOption.ResponseHeadersRead, cancel.Token);
            if (!response.IsSuccessStatusCode || cancel.IsCancellationRequested) return false;
            var data = await LauncherConnectionHttp.ReadBoundedBytesAsync(response.Content, LauncherRankStyles.MaxBytes, cancel.Token);
            if (generation != _generation || cancel.IsCancellationRequested || !LauncherRankStyles.TryApply(data)) return false;
            _next = DateTimeOffset.UtcNow.AddHours(3);
            return true;
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            if (network.IsCancellationRequested && generation == _generation) _next = default;
        }
    }

    internal static string[] Worn(string[] granted, string[]? selection)
    {
        if (selection is { } worn)
            return worn.Intersect(granted, StringComparer.Ordinal).ToArray();
        var auto = new List<string>(3);
        // 站点 parseItem 只认一个 staff 角色，优先级 owner > admin > moderator。
        foreach (string staff in new[] { "owner", "admin", "moderator" })
        {
            if (granted.Contains(staff, StringComparer.Ordinal))
            {
                auto.Add(staff);
                break;
            }
        }
        // Owner may select all public badges. That choice does not make the account a creator.
        if (!granted.Contains("owner", StringComparer.Ordinal) && granted.Contains("creator", StringComparer.Ordinal))
            auto.Add("creator");
        if (granted.Contains("sponsor", StringComparer.Ordinal))
            auto.Add("sponsor");
        return [.. auto];
    }
}
