using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;

namespace LauncherVI.Ai;

// No GUI, file access or network in these model-facing projections.
internal static partial class AiKeyBindings
{
    internal static (bool, string, string) Project(PortKeybindSchema schema, PortIniDocument? ini,
        string section, string locale, string query, int offset)
    {
        static string Token(string? text)
        {
            string token = LauncherControlsIni.NormalizeToken(text);
            return token.Length <= 18 && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '+' or ' ')
                ? token : "[unknown]";
        }
        var rows = schema.Groups.SelectMany(g => g.Actions)
            .Where(a => a.Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                a.Label(locale).Contains(query, StringComparison.OrdinalIgnoreCase))
            .Skip(offset).Take(16).ToArray();
        var bindings = rows.Take(15).Select(a =>
        {
            string? raw = ini?.Get(a.Section.Length > 0 ? a.Section : section, a.Key);
            string[]? tokens = raw?.Split(',', StringSplitOptions.TrimEntries);
            string label = a.Label(locale);
            return new { action = label.Length <= 80 ? label : label[..80],
                key = a.Key.Length is > 0 and <= 48 &&
                    a.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ' ' or '.') ? a.Key : null,
                primary = Token(tokens is null ? a.DefaultBinding : tokens[0]),
                secondary = schema.DualSlot ? Token(tokens is null ? a.DefaultSecondary : tokens.ElementAtOrDefault(1)) : null,
                source = raw is null ? "profile_default" : "controls_ini" };
        });
        return (true, JsonSerializer.Serialize(new { bindings, nextOffset = rows.Length > 15 ? offset + 15 : (int?)null,
            page = "settings/launch-params" }, AiV2Actions.ProjectionJson), "Key bindings");
    }
}

internal static partial class AiV2Actions
{
    internal static readonly JsonSerializerOptions ProjectionJson = new(JsonSerializerOptions.Default)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static (bool, string, string) ProjectRanking(string toolName, JsonObject args, PortWatchSnapshot? snapshot)
    {
        if (toolName != "get_playability_ranking" || args.Count != 0)
            return (false, """{"error":"invalid_arguments"}""", "Invalid arguments");
        if (snapshot is not { TopBuilds.Count: > 0 })
            return (false, """{"error":"snapshot_unavailable"}""", "PortWatch VI");
        return (true, Serialize(snapshot), "PortWatch VI");
    }

    internal static string Serialize(PortWatchSnapshot snapshot)
    {
        static string Bound(string s) => s.Length <= 100 ? s : s[..100];
        return JsonSerializer.Serialize(new
        {
            source = "PortWatch VI", updatedAt = snapshot.UpdatedAt, fromCache = snapshot.FromCache,
            buildsCount = snapshot.AllBuilds.Count,
            topBuilds = snapshot.TopBuilds.Take(3).Select((b, index) => new
            {
                rank = index + 1, name = Bound(b.Name), repo = Bound(b.Repo), status = Bound(b.Status),
                score = b.Score, fps = b.Fps, testers = b.Testers, reached = Bound(b.Reached)
            })
        }, ProjectionJson);
    }
}
