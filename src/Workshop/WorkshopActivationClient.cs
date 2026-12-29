using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI;

// Keep the cooperation key, device policy and order identity on the account server.
// Never include a submitted code or returned token in a diagnostic message.
internal static class WorkshopActivationClient
{
    internal enum Status { Issued, Recovered, InvalidCode, SignIn, DeviceLimit, RateLimited, Quota, Unavailable, Failed }

    // Avoid the generated record formatter, which could print a vendor credential.
    internal sealed class Result(Status state, string? token = null)
    {
        internal Status State { get; } = state;
        internal string? ActivationToken { get; } = token;
    }

    private const string IssuePath = "/api/launcher/workshop/activation/ursa/issue";
    private const int ResponseLimit = 4096;

    internal static bool ValidCode(string value) =>
        Regex.IsMatch(value.Trim().ToUpperInvariant(), @"\AURSA-[A-Z0-9]{4}-[A-Z0-9]{4}\z");

    // The caller supplies the launcher account transport (no redirects) and its fixed
    // production origin. The catalog cannot name a server, path or request header.
    internal static async Task<Result> IssueAsync(HttpClient client, Uri accountOrigin, string? token, string code,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(token)) return new(Status.SignIn);
        if (!ValidCode(code)) return new(Status.InvalidCode);
        if (accountOrigin.Scheme != Uri.UriSchemeHttps || accountOrigin.UserInfo.Length != 0)
            return new(Status.Failed);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(accountOrigin, IssuePath));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { rescueCode = code.Trim().ToUpperInvariant() }));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized) return new(Status.SignIn);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return new(Status.Unavailable);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.BadRequest or
                HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)) return new(Status.Failed);

            if (response.Content.Headers.ContentLength > ResponseLimit) return new(Status.Failed);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            byte[] buffer = new byte[ResponseLimit + 1];
            int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false,
                cancellationToken: timeout.Token).ConfigureAwait(false);
            if (count > ResponseLimit) return new(Status.Failed);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 4 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok)) return new(Status.Failed);
            if (response.StatusCode == HttpStatusCode.OK && ok.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("idempotentReplay", out var replay) && replay.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                string? activationToken = root.TryGetProperty("activationToken", out var tokenValue) &&
                    tokenValue.ValueKind == JsonValueKind.String ? tokenValue.GetString() : null;
                if (activationToken is not null && !UrsaActivatorCli.ValidActivationToken(activationToken))
                    activationToken = null;
                if (activationToken is not null)
                    return new(replay.GetBoolean() ? Status.Recovered : Status.Issued, activationToken);
            }

            if (ok.ValueKind != JsonValueKind.False || !root.TryGetProperty("error", out var error) ||
                error.ValueKind != JsonValueKind.String) return new(Status.Failed);
            return new((response.StatusCode, error.GetString()) switch
            {
                (HttpStatusCode.BadRequest, "invalid_rescue_code") => Status.InvalidCode,
                (HttpStatusCode.Forbidden, "device_limit") => Status.DeviceLimit,
                (HttpStatusCode.TooManyRequests, "quota_exceeded") => Status.Quota,
                (HttpStatusCode.TooManyRequests, "rate_limited") => Status.RateLimited,
                _ => Status.Failed,
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException or FormatException)
        {
            // A timeout can mean the provider issued a token. Never retry automatically.
            return new(Status.Failed);
        }
    }
}
