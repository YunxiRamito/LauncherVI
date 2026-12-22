using System.Text.Json;

namespace BetterRadio.Quick;

// One instance per private connection. The plugin cannot choose a path, endpoint or executable.
internal interface IBetterRadioClient : IDisposable
{
    Capabilities? Session { get; }
    Task<Reply> SendAsync(string method, object parameters, CancellationToken cancellation = default);
}

internal sealed record Capabilities(string InstanceId, string[] Methods, string[] LoginIntents)
{
    public bool Has(string method) => Methods.Contains(method, StringComparer.Ordinal);

    public bool CanLogin(string intent) => LoginIntents.Contains(intent, StringComparer.Ordinal)
        && Has("get_account") && Has("login_qr") && Has("poll_login") && Has("cancel_login");
}

internal sealed record Reply(string Id, JsonElement Result, string? Error = null, int? RetryAfterMs = null)
{
    public bool Ok => Error is null;
    public static Reply Failure(string code, string id = "", int? delay = null) => new(id, default, code, delay);
}
