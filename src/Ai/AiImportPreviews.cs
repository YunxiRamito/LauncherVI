using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Ai;

// After CompactHistory drops completed tool messages, keep only the opaque IDs
// needed to refer to a local preview. Never copy filenames or titles into schema text.
internal sealed class AiImportPreviews(TimeProvider clock)
{
    internal AiSavePicker Saves { get; } = new(clock);
    private sealed record Preview(string Description, DateTimeOffset Expires);
    private Preview? _saves, _mods;
    private Preview? _previousSaves, _previousMods;
    private const string PreviewNumber = @"(?:[1-9]|[12][0-9]|3[0-2])";
    private const string OrdinalNumber = PreviewNumber + @"|[一二三四五六七八九]|二?十[一二三四五六七八九]?|三十[一二]?";
    private const string ModChoices = "m" + PreviewNumber +
        @"(?:(?: *[,、] *| +and +)m" + PreviewNumber + ")*";
    private static readonly Regex ModSelection = new(
        @"\A(?:只?(?:导入|匯入|導入) *|(?:import only|only import|import) +)?" + ModChoices + @"\z|\A" +
        ModChoices + @" *(?:だけ(?:を)?インポート|(?:を)?インポート)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex OrdinalSelection = new(
        @"\A(?:(?:选|選|导入|匯入|導入) *)?第 *(?:" + OrdinalNumber + @") *[个個]吧?\z|" +
        @"\A(?:import |select |choose )?(?:the )?(?:first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth|" +
        @"eleventh|twelfth|thirteenth|fourteenth|fifteenth|sixteenth|seventeenth|eighteenth|nineteenth|twentieth|" +
        @"twenty[- ](?:first|second|third|fourth|fifth|sixth|seventh|eighth|ninth)|thirtieth|thirty[- ](?:first|second)) one\z|" +
        @"\A(?:" + OrdinalNumber + @")つ目(?:をインポート)?\z",
        RegexOptions.CultureInvariant);

    internal void BeginTurn()
    {
        if (_saves?.Expires <= clock.GetUtcNow()) ForgetSaves();
        if (_mods?.Expires <= clock.GetUtcNow()) ForgetMods();
        _previousSaves = _saves;
        _previousMods = _mods;
    }

    internal void ForgetSaves()
    {
        _saves = null;
        Saves.Clear();
    }
    internal void ForgetMods() => _mods = null;

    private static string? Text(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal void RememberSaves(JsonObject scan)
    {
        _saves = null;
        if (scan["roots"] is not JsonArray roots) return;
        var index = new JsonArray();
        foreach (var root in roots.OfType<JsonObject>())
        {
            if (Text(root["root"]) is not { } reference || !Regex.IsMatch(reference, @"\Asave-ref-[a-f0-9]{16}\z") ||
                root["slots"] is not JsonArray slots) continue;
            var numbers = new JsonObject();
            foreach (var slot in slots.OfType<JsonObject>())
            {
                if (Text(slot["id"]) is not { } id || !Regex.IsMatch(id, @"\A[Ss][Aa][Rr][Cc][0-9]{4}~[A-Fa-f0-9]{16}\z") ||
                    slot["slotNumber"] is not JsonValue n || !n.TryGetValue<int>(out var number) || number is < 0 or > 15)
                    continue;
                numbers[id] = number;
            }
            if (numbers.Count > 0) index.Add(new JsonObject { ["sourceRoot"] = reference, ["idToSlotNumber"] = numbers });
        }
        if (index.Count == 0) return;
        var json = index.ToJsonString();
        // Never send a partial mapping that could renumber the player's choices.
        if (json.Length <= 3072)
            _saves = new("Prior local preview. Use only the requested slot IDs from one sourceRoot. Ask if ambiguous. " + json,
                Saves.Expires);
    }

    internal void RememberMods(string result)
    {
        _mods = null;
        JsonObject? scan;
        try { scan = JsonNode.Parse(result) as JsonObject; }
        catch (JsonException) { return; }
        if (scan is null || Text(scan["scanId"]) is not { Length: 32 } id ||
            !Guid.TryParseExact(id, "N", out _) || scan["items"] is not JsonArray { Count: <= 32 } items) return;
        var ready = new JsonArray();
        foreach (var item in items.OfType<JsonObject>())
            if (Text(item["status"]) == "ready" && Text(item["itemId"]) is { } key && Regex.IsMatch(key, @"\Am(?:[1-9]|[12][0-9]|3[0-2])\z"))
                ready.Add(key);
        if (ready.Count == 0) return;
        var index = new JsonObject { ["scanId"] = id, ["readyItemIds"] = ready };
        _mods = new("Prior local preview. Use only requested items. Ask if ambiguous. " + index.ToJsonString(),
            clock.GetUtcNow().AddMinutes(10));
    }

    // A short selection may omit the subject entirely. Keep only pending
    // import tools in reach, with no extra permissions or automatic execution.
    internal IEnumerable<string> SelectionTools(string prompt)
    {
        if (_saves is null && _mods is null) yield break;
        var text = prompt.Trim();
        if (text.Length > 128) yield break;
        // Fold full-width ASCII without changing other characters in the player's input.
        text = string.Create(text.Length, text, static (output, input) =>
        {
            for (int i = 0; i < input.Length; i++)
                output[i] = input[i] switch
                {
                    >= '！' and <= '～' => (char)(input[i] - ('！' - '!')),
                    '　' => ' ',
                    _ => input[i]
                };
        }).TrimEnd('。', '!', '.').ToLowerInvariant();
        bool modOnly = ModSelection.IsMatch(text);
        if (!modOnly && !OrdinalSelection.IsMatch(text) &&
            text is not ("都导入" or "都匯入" or "全部导入" or "全部匯入" or "全选" or "全選" or
                "import all" or "最初のもの" or "全部インポート")) yield break;
        var now = clock.GetUtcNow();
        if (!modOnly && _saves?.Expires > now) yield return "import_saves_from_directory";
        if (_mods?.Expires > now) yield return "import_local_mods";
    }

    internal void Describe(JsonArray? tools)
    {
        if (tools is null) return;
        foreach (var tool in tools.OfType<JsonObject>())
        {
            // A fresh scan is already in this turn's messages. A second scan or
            // import attempt invalidates the old hint, even on cancellation.
            if (Text(tool["name"]) == "import_saves_from_directory")
                Attach(tool, "slotIds", _saves, _previousSaves);
            if (Text(tool["name"]) == "import_local_mods")
                Attach(tool, "itemIds", _mods, _previousMods);
        }
    }

    private void Attach(JsonObject tool, string field, Preview? current, Preview? previous)
    {
        if (current is not null && ReferenceEquals(current, previous) && current.Expires > clock.GetUtcNow() &&
            tool["inputSchema"]?["properties"]?[field] is JsonObject parameter)
            parameter["description"] = current.Description;
    }
}

internal sealed class AiImportReceipt
{
    private readonly List<int> _saveSlots = [];
    internal IReadOnlyList<int> SaveSlots => _saveSlots;
    internal bool CheckSaves { get; private set; }
    internal bool Mods { get; private set; }
    internal bool HasResults => _saveSlots.Count > 0 || CheckSaves || Mods;

    internal void Observe(string name, bool ok, string json)
    {
        if (!ok || name is not ("import_saves_from_directory" or "import_local_mods") ||
            string.IsNullOrWhiteSpace(json)) return;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject result ||
                result.ContainsKey("error") || result["ok"] is not JsonValue success ||
                !success.TryGetValue<bool>(out bool completed) || !completed)
                return;

            if (name == "import_local_mods")
            {
                if (Text(result["status"]) == "completed" && result["imported"] is JsonArray { Count: >= 1 and <= 16 } mods)
                {
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    Mods |= mods.All(item => Text(item) is { } id &&
                        Regex.IsMatch(id, @"\Am(?:[1-9]|[12][0-9]|3[0-2])\z") && ids.Add(id));
                }
                return;
            }

            if (result["imported"] is not JsonValue count || !count.TryGetValue<int>(out int imported) ||
                imported is < 1 or > 64) return;
            var slots = new List<int>();
            int written = 0;
            if (result["mappings"] is JsonArray mappings)
                foreach (var item in mappings.OfType<JsonObject>())
                {
                    if (Text(item["action"]) is not ("added" or "replaced")) continue;
                    written++;
                    if (item["verified"] is JsonValue verified && verified.TryGetValue<bool>(out bool readBack) && readBack &&
                        item["targetSlot"] is JsonValue target && target.TryGetValue<int>(out int slot) &&
                        slot is >= 0 and <= 14 && !slots.Contains(slot))
                        slots.Add(slot);
                }

            CheckSaves |= imported != written || imported != slots.Count;
            if (slots.Count > imported) return;
            foreach (int slot in slots)
                if (!_saveSlots.Contains(slot)) _saveSlots.Add(slot);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            // A malformed local result cannot establish a successful import.
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
