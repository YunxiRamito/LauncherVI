using System.Net;
using System.Text.Json;

namespace LauncherVI;

internal static class WorkshopActivationChecks
{
    private const string Device = "URSA-TEST-ABCD";
    private const string DemoToken = "URSATOK-ABCDEFGHIJKLMNOP";

    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal string Payload = "";
        internal bool Timeout;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (request.Method != HttpMethod.Post ||
                request.RequestUri?.AbsoluteUri != "https://account.invalid/api/launcher/workshop/activation/ursa/issue" ||
                request.Headers.Authorization?.Scheme != "Bearer" || request.Headers.Authorization.Parameter != "test-session" ||
                request.Headers.CacheControl?.NoStore != true || request.Content?.Headers.ContentType?.MediaType != "application/json")
                throw new InvalidOperationException("Wrong activation route, credential scope or cache policy");
            using var body = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync(token));
            var field = body.RootElement.EnumerateObject().Single();
            if (field.Name != "rescueCode" || field.Value.GetString() != Device)
                throw new InvalidOperationException("Activation payload must carry only the normalized device code");
            if (Timeout) throw new TaskCanceledException();
            return new HttpResponseMessage(Status) { Content = new StringContent(Payload) };
        }
    }

    internal static async Task RunAsync()
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var origin = new Uri("https://account.invalid");
        Task<WorkshopActivationClient.Result> Send(string? token = "test-session", string code = " ursa-test-abcd ",
            CancellationToken ct = default) => WorkshopActivationClient.IssueAsync(http, origin, token, code, ct);

        if ((await Send(token: null)).State != WorkshopActivationClient.Status.SignIn ||
            (await Send(code: "URSA-BAD")).State != WorkshopActivationClient.Status.InvalidCode ||
            (await WorkshopActivationClient.IssueAsync(http, new Uri("http://account.invalid"), "test-session",
                Device, default)).ActivationToken != null)
            throw new InvalidOperationException("Invalid activation preconditions");
        try
        {
            await Send(ct: new CancellationToken(canceled: true));
            throw new InvalidOperationException("Canceled activation was not stopped");
        }
        catch (OperationCanceledException) { }
        if (handler.Calls != 0) throw new InvalidOperationException("Invalid input reached HTTP");

        foreach (bool replay in new[] { false, true })
        {
            handler.Payload = JsonSerializer.Serialize(new { ok = true, activationToken = DemoToken, idempotentReplay = replay });
            var result = await Send();
            if (result.State != (replay ? WorkshopActivationClient.Status.Recovered : WorkshopActivationClient.Status.Issued) ||
                result.ActivationToken != DemoToken || result.ToString()!.Contains(DemoToken))
                throw new InvalidOperationException("Issued and recovered tokens must be distinguished and redacted");
        }
        foreach (var (status, error, state) in new[]
        {
            (400, "invalid_rescue_code", WorkshopActivationClient.Status.InvalidCode),
            (401, "unauthorized", WorkshopActivationClient.Status.SignIn),
            (403, "device_limit", WorkshopActivationClient.Status.DeviceLimit),
            (429, "quota_exceeded", WorkshopActivationClient.Status.Quota),
            (429, "rate_limited", WorkshopActivationClient.Status.RateLimited),
            (502, "provider_unavailable", WorkshopActivationClient.Status.Failed),
            (503, "activation_unavailable", WorkshopActivationClient.Status.Unavailable),
            (307, "redirect", WorkshopActivationClient.Status.Failed),
        })
        {
            handler.Status = (HttpStatusCode)status;
            handler.Payload = JsonSerializer.Serialize(new { ok = false, error });
            var result = await Send();
            if (result.State != state || result.ActivationToken != null) throw new InvalidOperationException("Wrong activation error handling");
        }
        handler.Status = HttpStatusCode.OK;
        foreach (string invalid in new[] { "", "{", "[]", new string('a', 5000), "{}",
            JsonSerializer.Serialize(new { ok = false, activationToken = DemoToken, idempotentReplay = false }),
            JsonSerializer.Serialize(new { ok = true, activationToken = "wrong-format", idempotentReplay = false }),
            JsonSerializer.Serialize(new { ok = true, activationToken = DemoToken }) })
        {
            handler.Payload = invalid;
            if ((await Send()).State != WorkshopActivationClient.Status.Failed)
                throw new InvalidOperationException("Malformed response exposed a key");
        }
        int previous = handler.Calls;
        handler.Timeout = true;
        if ((await Send()).State != WorkshopActivationClient.Status.Failed || handler.Calls != previous + 1)
            throw new InvalidOperationException("Uncertain requests must not be automatically retried");
    }
}
