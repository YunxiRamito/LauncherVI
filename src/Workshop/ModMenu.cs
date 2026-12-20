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
    internal IEnumerable<Field> Inputs => Fields.SelectMany(field => field.Fields ?? [field]);

    internal sealed record Field(string Key, string Type, Dictionary<string, string> Label, JsonElement Default,
        double Min = 0, double Max = 100, string[]? Choices = null, int MaxLength = 256,
        double Step = 1, bool Expanded = false, Field[]? Fields = null)
    {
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
            "color" => value.ValueKind == JsonValueKind.String &&
                       Regex.IsMatch(value.GetString()!, @"\A#(?:[A-Fa-f0-9]{2})?[A-Fa-f0-9]{6}\z"),
            "hotkey" => value.ValueKind == JsonValueKind.String && (value.GetString() is "" ||
                        Regex.IsMatch(value.GetString()!, @"\A(?:Ctrl\+)?(?:Alt\+)?(?:Shift\+)?(?:[A-Z0-9]|F[1-9]|F1[0-2])\z")),
            "file" or "folder" => value.ValueKind == JsonValueKind.String &&
                                  ValidPlayerPath(value.GetString()!, Type == "folder"),
            _ => false,
        };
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
                "key" or "type" or "label" => true,
                "default" => type != "group",
                "min" or "max" => type is "slider" or "number",
                "step" => type == "number",
                "choices" => type == "choice",
                "maxLength" => type == "text",
                "expanded" or "fields" => type == "group",
                _ => false,
            };
            if (!allowed || !names.Add(property.Name)) throw new JsonException();
        }
    }

    private static Field[] ParseFields(JsonElement fields, HashSet<string> keys, bool nested = false)
    {
        if (fields.GetArrayLength() == 0 || fields.GetArrayLength() > 24 - keys.Count) throw new JsonException();
        var result = new List<Field>();
        foreach (var node in fields.EnumerateArray())
        {
            string type = node.GetProperty("type").GetString() ?? throw new JsonException();
            CheckProperties(node, type);
            string? key = node.GetProperty("key").GetString();
            if (!ValidKey(key) || !keys.Add(key!) || keys.Count > 24) throw new JsonException();
            var label = new Dictionary<string, string>();
            foreach (var item in node.GetProperty("label").EnumerateObject())
            {
                string? text = item.Value.GetString();
                if (!ValidText(text) || !label.TryAdd(item.Name, text!)) throw new JsonException();
            }
            if (label.Count is 0 or > 8) throw new JsonException();
            if (type == "group")
            {
                if (nested) throw new JsonException();
                result.Add(new Field(key!, type, label, default,
                    Expanded: node.TryGetProperty("expanded", out var expanded) && expanded.GetBoolean(),
                    Fields: ParseFields(node.GetProperty("fields"), keys, nested: true)));
                continue;
            }

            double Bound(string name, double fallback) => !node.TryGetProperty(name, out var bound) ? fallback :
                type == "slider" ? bound.GetInt32() : bound.GetDouble();
            var field = new Field(key!, type, label, node.GetProperty("default").Clone(),
                Min: Bound("min", 0), Max: Bound("max", 100),
                Choices: node.TryGetProperty("choices", out var choices) ? choices.Deserialize<string[]>(Options) : null,
                MaxLength: node.TryGetProperty("maxLength", out var length) ? length.GetInt32() : 256,
                Step: node.TryGetProperty("step", out var step) ? step.GetDouble() : 1);
            if (!field.Accepts(field.Default) || (type is "file" or "folder" && field.Default.GetString() != ""))
                throw new JsonException();
            result.Add(field);
        }
        return result.ToArray();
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
                return new(id, ParseFields(root.GetProperty("fields"), new(StringComparer.OrdinalIgnoreCase)));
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
