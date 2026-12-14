using System.Text.Json;

namespace LauncherV.Danmaku;

// Private moderation data. Keep it out of DanmakuMessage and the public history cache.
internal readonly record struct DanmakuReceipt(string MessageId, int Received, int Deferred)
{
    internal static IReadOnlyList<DanmakuReceipt> Parse(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return [];
        try
        {
            using var document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return [];
            var snapshots = new List<DanmakuReceipt>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("messageId", out var id) || id.ValueKind != JsonValueKind.String ||
                    id.GetString() is not { Length: > 0 and <= 128 } key ||
                    !item.TryGetProperty("received", out var r) || r.ValueKind != JsonValueKind.Number ||
                    !r.TryGetInt32(out int received) || received < 0 ||
                    !item.TryGetProperty("deferred", out var d) || d.ValueKind != JsonValueKind.Number ||
                    !d.TryGetInt32(out int deferred) || deferred < 0)
                    continue;
                snapshots.Add(new(key, received, deferred));
            }
            return snapshots;
        }
        catch (JsonException) { return []; }
    }

    // Both the total audience and the delivered subset can only grow. A delayed GET must
    // not roll back a more recent SSE update when a deferred member has just received it.
    internal bool Supersedes(DanmakuReceipt previous) =>
        Received >= previous.Received && (long)Received + Deferred >= (long)previous.Received + previous.Deferred &&
        this != previous;
}
