using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI;

// Package menus contain data only. Paths can come only from the player and are never opened here.
internal sealed record ModMenu(string Id, ModMenu.Field[] Fields)
{
    internal IEnumerable<Field> Inputs => EnumerateInputs(Fields);

    private static IEnumerable<Field> EnumerateInputs(Field[] fields)
    {
        foreach (var field in fields)
        {
            if (field.Fields == null)
                yield return field;
            else
                foreach (var child in EnumerateInputs(field.Fields))
                    yield return child;
        }
    }

    internal sealed record Layout(int Row, int Column, int Span, int MinHeight);
    internal sealed record VisibilityCondition(string Key, JsonElement EqualsValue);

    internal sealed record Field(string Key, string Type, Dictionary<string, string> Label, JsonElement Default,
        double Min = 0, double Max = 100, string[]? Choices = null, int MaxLength = 256,
        double Step = 1, bool Expanded = false, Field[]? Fields = null)
    {
        internal Layout Layout { get; init; } = new(1, 1, 2, 0);
        internal string[]? Palette { get; init; }
        internal VisibilityCondition? VisibleWhen { get; init; }
        private bool ValidRange => Min >= -100000 && Min < Max && Max <= 100000;

        internal bool Accepts(JsonElement value) => Type switch
        {
            "toggle" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "slider" => ValidRange && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt32(out int n) && n >= Min && n <= Max,
            "choice" => Choices is { Length: >= 2 and <= 32 } && Choices.All(ValidText) &&
                        Choices.Distinct().Count() == Choices.Length &&
                        value.ValueKind == JsonValueKind.String && Choices.Contains(value.GetString()),
            "number" => ValidRange && Step is > 0 and <= 200000 && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetDouble(out double d) && d >= Min && d <= Max,
            "text" => MaxLength is >= 1 and <= 1024 && value.ValueKind == JsonValueKind.String &&
                      value.GetString() is { } text && text.Length <= MaxLength && !text.Any(char.IsControl),
            "color" => value.ValueKind == JsonValueKind.String && ValidColor(value.GetString()),
            "font" => value.ValueKind == JsonValueKind.String && ValidFont(value.GetString()!),
            "hotkey" => value.ValueKind == JsonValueKind.String && (value.GetString() is "" ||
                        Regex.IsMatch(value.GetString()!, @"\A(?:Ctrl\+)?(?:Alt\+)?(?:Shift\+)?(?:[A-Z0-9]|F[1-9]|F1[0-2]|" +
                            @"Space|Enter|Left|Right|Up|Down|Home|End|PageUp|PageDown|Insert|Delete|" +
                            @"NumPad(?:[0-9]|Add|Subtract|Multiply|Divide|Decimal|Enter))\z")),
            "file" or "folder" => value.ValueKind == JsonValueKind.String &&
                                  ValidPlayerPath(value.GetString()!, Type == "folder"),
            _ => false,
        };
    }

    private static bool ValidFont(string name) => name.Length == 0 ||
        (ValidText(name) && name == name.Trim() && name is not ("." or "..") &&
         name.AsSpan().IndexOfAny("\\/:*?\"<>|#") < 0);

    private static bool ValidColor(string? text) => text != null &&
        Regex.IsMatch(text, @"\A#(?:[A-Fa-f0-9]{2})?[A-Fa-f0-9]{6}\z");

    private static string[]? ParsePalette(JsonElement node)
    {
        if (!node.TryGetProperty("palette", out var palette)) return null;
        if (palette.GetArrayLength() is < 1 or > 16) throw new JsonException();
        var colors = palette.Deserialize<string[]>(Options)!;
        if (!colors.All(ValidColor) || colors.Distinct(StringComparer.OrdinalIgnoreCase).Count() != colors.Length)
            throw new JsonException();
        return colors;
    }

    private static bool ValidPlayerPath(string path, bool folder)
    {
        if (path.Length == 0) return true;
        if (path.Length is < 3 or > 32767 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/') || path.Any(char.IsControl) || path.AsSpan(3).IndexOfAny(":*?\"<>|") >= 0)
            return false;
        if (path.Length == 3) return folder;
        var parts = path[3..].Split('\\', '/');
        for (int i = 0; i < parts.Length; ++i)
        {
            var part = parts[i];
            if (part.Length == 0) return folder && i == parts.Length - 1;
            if (part.Length > 255 || part[^1] is '.' or ' ') return false;
            var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "AUX" or "NUL" or "PRN" or "CON" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3])))
                return false;
        }
        return true;
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        // Root, fields, submenu, fields, group, fields, input, then label/choices/layout/palette/visibleWhen.
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 8,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static bool ValidText(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 100 && !s.Any(char.IsControl);
    private static bool ValidKey(string? s) => s is { Length: > 0 and <= 96 } &&
        Regex.IsMatch(s, @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]*\z", RegexOptions.CultureInvariant);

    // Check property presence before applying defaults. Even an explicit null or a default-valued
    // property is invalid when it belongs to another control type.
    private static void CheckProperties(JsonElement node, string? type = null)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in node.EnumerateObject())
        {
            bool allowed = type == null ? property.Name is "schema" or "fields" : property.Name switch
            {
                "key" or "type" or "label" or "layout" or "visibleWhen" => true,
                "default" => type is not ("group" or "submenu"),
                "min" or "max" => type is "slider" or "number",
                "step" => type == "number",
                "choices" => type == "choice",
                "palette" => type == "color",
                "maxLength" => type == "text",
                "expanded" => type == "group",
                "fields" => type is "group" or "submenu",
                _ => false,
            };
            if (!allowed || !names.Add(property.Name)) throw new JsonException();
        }
    }

    private static VisibilityCondition? ParseCondition(JsonElement node)
    {
        if (!node.TryGetProperty("visibleWhen", out var condition)) return null;
        if (condition.EnumerateObject().Count() != 2 ||
            !condition.TryGetProperty("key", out var key) || !condition.TryGetProperty("equals", out var value))
            throw new JsonException();
        return new(key.GetString() ?? throw new JsonException(), value.Clone());
    }

    // Only permanently reachable controls can determine visibility, including across pages.
    // Collect sources first so a condition may refer to a later field.
    private static void ValidateConditions(Field[] fields)
    {
        var sources = new Dictionary<string, Field>(StringComparer.Ordinal);
        var conditions = new List<VisibilityCondition>();
        void Visit(Field[] siblings, bool conditionalParent)
        {
            foreach (var field in siblings)
            {
                if (field.VisibleWhen is { } condition) conditions.Add(condition);
                bool conditional = conditionalParent || field.VisibleWhen != null;
                if (!conditional && field.Type is ("toggle" or "choice")) sources.Add(field.Key, field);
                if (field.Fields != null) Visit(field.Fields, conditional);
            }
        }
        Visit(fields, false);
        foreach (var condition in conditions)
            if (!sources.TryGetValue(condition.Key, out var source) || !source.Accepts(condition.EqualsValue))
                throw new JsonException();
    }

    private static Layout ParseLayout(JsonElement node, int defaultRow)
    {
        if (!node.TryGetProperty("layout", out var layout)) return new(defaultRow, 1, 2, 0);
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var property in layout.EnumerateObject())
        {
            int value = property.Value.GetInt32();
            bool valid = property.Name switch
            {
                "row" => value is >= 1 and <= 24,
                "column" or "span" => value is 1 or 2,
                "minHeight" => value is >= 32 and <= 320,
                _ => false,
            };
            if (!valid || !values.TryAdd(property.Name, value)) throw new JsonException();
        }
        if (values.Count == 0) throw new JsonException();
        int column = values.GetValueOrDefault("column", 1);
        int span = values.GetValueOrDefault("span", 3 - column);
        if (column + span > 3) throw new JsonException();
        return new(values.GetValueOrDefault("row", defaultRow), column, span, values.GetValueOrDefault("minHeight"));
    }

    private static Field[] ParseFields(JsonElement fields, HashSet<string> keys, string? parent = null)
    {
        if (fields.GetArrayLength() == 0 || fields.GetArrayLength() > 24 - keys.Count) throw new JsonException();
        var result = new List<Field>();
        // Layout coordinates are local to the page or group. Keys are global across the whole menu.
        var occupied = new HashSet<(int Row, int Column)>();
        foreach (var node in fields.EnumerateArray())
        {
            string type = node.GetProperty("type").GetString() ?? throw new JsonException();
            CheckProperties(node, type);
            string key = node.GetProperty("key").GetString() ?? throw new JsonException();
            if (!ValidKey(key) || !keys.Add(key) || keys.Count > 24) throw new JsonException();
            var layout = ParseLayout(node, result.Count + 1);
            var condition = ParseCondition(node);
            for (int col = layout.Column; col < layout.Column + layout.Span; ++col)
                if (!occupied.Add((layout.Row, col))) throw new JsonException();
            var label = new Dictionary<string, string>();
            foreach (var item in node.GetProperty("label").EnumerateObject())
            {
                string? text = item.Value.GetString();
                if (!ValidText(text) || !label.TryAdd(item.Name, text!)) throw new JsonException();
            }
            if (label.Count is 0 or > 8) throw new JsonException();
            if (type is "group" or "submenu")
            {
                if (parent == "group" || (type == "submenu" && parent != null)) throw new JsonException();
                result.Add(new Field(key, type, label, default,
                    Expanded: node.TryGetProperty("expanded", out var expanded) && expanded.GetBoolean(),
                    Fields: ParseFields(node.GetProperty("fields"), keys, type))
                    { Layout = layout, VisibleWhen = condition });
                continue;
            }

            double Bound(string name, double fallback) => !node.TryGetProperty(name, out var bound) ? fallback :
                type == "slider" ? bound.GetInt32() : bound.GetDouble();
            var field = new Field(key, type, label, node.GetProperty("default").Clone(),
                Min: Bound("min", 0), Max: Bound("max", 100),
                Choices: node.TryGetProperty("choices", out var choices) ? choices.Deserialize<string[]>(Options) : null,
                MaxLength: node.TryGetProperty("maxLength", out var length) ? length.GetInt32() : 256,
                Step: node.TryGetProperty("step", out var step) ? step.GetDouble() : 1)
                { Layout = layout, VisibleWhen = condition, Palette = ParsePalette(node) };
            if (!field.Accepts(field.Default) || (type is "file" or "folder" && field.Default.GetString() != ""))
                throw new JsonException();
            result.Add(field);
        }
        return result.OrderBy(f => f.Layout.Row).ThenBy(f => f.Layout.Column).ToArray();
    }

    // Resolve once per Mod ID for every installed build. Switching repositories never switches preferences.
    internal static ModMenu? Resolve(IEnumerable<WorkshopInstalledRecord> installations)
    {
        foreach (var record in installations.OrderByDescending(r => r.InstalledAt, StringComparer.Ordinal))
        {
            if (record.Kind != "mod" || record.SourceType != "workshop" || !ValidKey(record.Id)) continue;
            string id = record.Id.ToLowerInvariant();
            var candidates = record.Files.Where(f => string.Equals(Path.GetFileName(f), $"{id}.vi-menu.json",
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (candidates.Length != 1 || !record.FileHashes.TryGetValue(candidates[0], out var hash) ||
                !LauncherPaths.TryResolveFileInside(record.InstalledPath, candidates[0], out var path)) continue;
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length is <= 0 or > 32768) continue;
                byte[] bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase)) continue;
                using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = Options.MaxDepth });
                var root = doc.RootElement;
                CheckProperties(root);
                if (root.GetProperty("schema").GetInt32() != 1) continue;
                var fields = ParseFields(root.GetProperty("fields"), new(StringComparer.OrdinalIgnoreCase));
                ValidateConditions(fields);
                return new(id, fields);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                or KeyNotFoundException or InvalidOperationException or FormatException) { }
        }
        return null;
    }

    private string SettingsPath()
    {
        string root = LauncherPaths.DataDir;
        if (!ValidKey(Id) || !LauncherPaths.TryResolveInside(root, $"mod-menus/mod-{Id}.json", out var path) ||
            LauncherPaths.HasReparsePoint(root, Path.GetDirectoryName(path)!) ||
            (File.Exists(path) && !LauncherPaths.TryResolveFileInside(root, path, out _)))
            throw new IOException();
        return path;
    }

    internal Dictionary<string, JsonElement> Read()
    {
        string path = SettingsPath();
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 65536) throw new InvalidDataException();
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(stream, Options) ?? throw new JsonException();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
    }

    internal void Save(Dictionary<string, JsonElement> values)
    {
        var stored = Read();
        foreach (var field in Inputs)
        {
            if (!values.TryGetValue(field.Key, out var value) || !field.Accepts(value)) throw new InvalidDataException();
            stored[field.Key] = value;
        }
        var json = JsonSerializer.Serialize(stored, Options);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 65536) throw new InvalidDataException();
        LauncherPaths.WriteAllTextAtomic(SettingsPath(), json);
    }
}
