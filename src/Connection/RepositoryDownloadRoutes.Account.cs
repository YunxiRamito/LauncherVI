using System.IO;
using System.Net.Http;

namespace LauncherVI;

internal static partial class RepositoryDownloadRoutes
{
    private sealed record Proof(string Grant);
    private static AccountProof? _proof;

    // Only the fixed HTTPS login gateway receives the account token. The IP download
    // service gets a short-lived proof for its own challenge, never the bearer token.
    static partial void GetAccountGrant(string? challenge, CancellationToken cancellation, bool issuingTicket, ref Task<AccountProof?>? result)
    {
        var status = LauncherOnlineStatus.AccountRouting;
        if (status.AccountsDisabled) return;
        string? token = LauncherAccountClient.CurrentAccessToken;
        if (string.IsNullOrEmpty(token) || LauncherAccountClient.TokenRemaining <= TimeSpan.Zero) return;
        if (challenge != null)
            result = ExchangeAsync(token, challenge, status.AccountRouteVersion, cancellation);
        else if (Volatile.Read(ref _proof) is { } proof &&
            // Allow the quota and optional size checks to finish before ticket issue.
            // The server enforces its own 300-second expiry from challenge creation.
            Environment.TickCount64 - proof.Created < (issuingTicket ? 270_000 : 240_000) &&
            proof.IsCurrent())
            result = Task.FromResult<AccountProof?>(proof);
    }

    private static async Task<AccountProof?> ExchangeAsync(string token, string challenge, long version, CancellationToken cancellation)
    {
        var session = new WeakReference<string>(token);
        bool IsCurrent() => LauncherOnlineStatus.Current.AccountRouteVersion == version &&
            session.TryGetTarget(out string? saved) && ReferenceEquals(saved, LauncherAccountClient.CurrentAccessToken) &&
            !(LauncherAccountClient.TokenRemaining <= TimeSpan.Zero);
        try
        {
            if (!IsCurrent()) return null;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(LauncherSiteRoutes.Get(LauncherSiteSource.ViCc).AuthOrigin, "/api/launcher/repository/grant"));
            request.Headers.Authorization = new("Bearer", token);
            request.Headers.Add("X-Repository-Challenge", challenge);
            var proof = await ReadAsync<Proof>(LauncherData.Http, request, cancellation).ConfigureAwait(false);
            if (proof.Grant is { Length: 150 } value && value.StartsWith(challenge, StringComparison.Ordinal) &&
                value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
                IsCurrent())
            {
                var current = new AccountProof(value, Environment.TickCount64, IsCurrent);
                Volatile.Write(ref _proof, current);
                return current;
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or FormatException)
        {
            cancellation.ThrowIfCancellationRequested();
        }
        return null;
    }
}
