using LauncherVI.Engine;
using System.Net.Http;
using System.Text.Json;

namespace LauncherVI;

internal static class AccountRestore
{
    internal static async Task<RestoredAccount?> RunAsync(Action restoring, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var expected = LauncherAccountClient.CurrentSession;
        var stored = await Task.Run(LauncherAccountClient.LoadStoredSession, token);
        token.ThrowIfCancellationRequested();
        if (stored is null || !ReferenceEquals(expected, LauncherAccountClient.CurrentSession))
            return null;

        var profile = stored.Profile;
        if (string.IsNullOrWhiteSpace(stored.Token))
        {
            LauncherLog.Write("account", LauncherAccountClient.DescribeMissingTokenLog(stored.TokenClearedReason));
            return expected.Token == null ? new(profile, expected) : null;
        }

        if (LauncherAccountClient.ResumeStoredToken(expected, stored) is not { } session) return null;
        restoring();
        bool signedIn = LauncherAccountClient.CanEditPreferences;
        if (!LauncherOnlineStatus.AccountsDisabled && (!signedIn || LauncherAccountClient.TokenNeedsRenewal))
        {
            LauncherRenewalOutcome outcome = await TrySilentRenewWithOutcomeAsync(profile, session, token).ConfigureAwait(true);
            if (token.IsCancellationRequested || !session.SameLogin(LauncherAccountClient.CurrentSession)) return null;
            signedIn = LauncherAccountClient.ShouldKeepSessionOnRestore(
                outcome,
                LauncherAccountClient.CanEditPreferences,
                LauncherAccountClient.TokenExpiresAt,
                DateTimeOffset.UtcNow);
            if (!signedIn)
            {
                string reason = outcome == LauncherRenewalOutcome.Rejected ? "rejected" : "expired";
                var cleared = LauncherAccountClient.ForgetToken(session, profile, reason);
                return cleared == null ? null : new(profile, cleared);
            }
            if (outcome == LauncherRenewalOutcome.TransientFailure)
            {
                LauncherLog.Write("account", "启动时静默续期遇到临时网络异常，已保留本地会话令牌等待稍后重试");
            }
        }

        return new(profile, session);
    }

    private static async Task<LauncherRenewalOutcome> TrySilentRenewWithOutcomeAsync(LauncherAccount profile,
        LauncherSessionState.Snapshot session, CancellationToken token)
    {
        if (LauncherOnlineStatus.AccountsDisabled) return LauncherRenewalOutcome.TransientFailure;
        if (token.IsCancellationRequested || !LauncherAccountClient.CanEditPreferences)
            return LauncherRenewalOutcome.Rejected;
        try
        {
            return await LauncherAccountClient.RenewWithOutcomeAsync(profile, session, token).ConfigureAwait(true);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or InvalidDataException or OperationCanceledException
                                          or System.Net.Sockets.SocketException)
        {
            LauncherLog.Write("account", $"静默续期失败：{error.GetType().Name}");
            return LauncherRenewalOutcome.TransientFailure;
        }
    }
}
