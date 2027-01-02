using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI;

// Player-selected paths are preferences only. Package images are read from the menu's verified installation.
internal sealed partial record ModMenu(string Id, ModMenu.Field[] Fields)
{
    private WorkshopInstalledRecord? Installation { get; init; }
    internal IEnumerable<Field> Inputs => EnumerateFields(Fields).Where(field => field.IsInput);

    private static IEnumerable<Field> EnumerateFields(Field[] fields)
    {
        foreach (var field in fields)
        {
            yield return field;
            if (field.Fields != null)
                foreach (var child in EnumerateFields(field.Fields))
                    yield return child;
        }
    }

    internal sealed record Layout(int Row, int Column, int Span, int MinHeight);
    internal sealed record VisibilityCondition(string Key, JsonElement EqualsValue);
    internal sealed record ScriptAction(string Op, string? Key, JsonElement Value, string? Url);

    internal sealed record Field(string Key, string Type, Dictionary<string, string> Label, JsonElement Default,
        double Min = 0, double Max = 100, string[]? Choices = null, int MaxLength = 256,
        double Step = 1, bool Expanded = false, Field[]? Fields = null)
    {
        internal Layout Layout { get; init; } = new(1, 1, 2, 0);
        internal string[]? Palette { get; init; }
        internal Dictionary<string, string>? Description { get; init; }
        internal VisibilityCondition? VisibleWhen { get; init; }
        internal ScriptAction[]? Script { get; init; }
        internal Binding? Config { get; init; }
        internal bool IsInput => Type is not ("group" or "submenu" or "label" or "image" or "button");
        internal string Source { get; init; } = "";
        internal string Shape { get; init; } = "rounded";
        internal int Size { get; init; } = 96;
        internal string Align { get; init; } = "start";
        internal string Style { get; init; } = "body";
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
            if (!ValidPathSegment(part)) return false;
        }
        return true;
    }

    private static bool ValidPathSegment(string part)
    {
        if (part.Length is 0 or > 255 || part[^1] is '.' or ' ') return false;
        var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("AUX" or "NUL" or "PRN" or "CON" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3]));
    }

    private static bool ValidImageSource(string source) =>
        source.Length is >= 1 and <= 240 && !source.Any(char.IsControl) &&
        source.AsSpan().IndexOfAny("\\:*?\"<>|") < 0 && source.Split('/').All(ValidPathSegment) &&
        Path.GetExtension(source).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";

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
                "key" or "type" or "label" or "layout" or "visibleWhen" => true,
                "default" => type is not ("group" or "submenu" or "label" or "image" or "button"),
                "script" => type == "button",
                "binding" => type is "toggle" or "choice" or "slider" or "number" or "hotkey",
                "align" => type is "label" or "image",
                "style" => type == "label",
                "source" or "shape" or "size" => type == "image",
                "min" or "max" => type is "slider" or "number",
                "step" => type == "number",
                "choices" => type == "choice",
                "palette" => type == "color",
                "description" => type == "hotkey",
                "maxLength" => type == "text",
                "expanded" => type == "group",
                "fields" => type is "group" or "submenu",
                _ => false,
            };
            if (!allowed || !names.Add(property.Name)) throw new JsonException();
        }
    }

    private static Dictionary<string, string> ParseLabel(JsonElement node)
    {
        var label = new Dictionary<string, string>();
        foreach (var item in node.EnumerateObject())
        {
            string? text = item.Value.GetString();
            if (!ValidText(text) || !label.TryAdd(item.Name, text!)) throw new JsonException();
        }
        if (label.Count is 0 or > 8) throw new JsonException();
        return label;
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

    private static bool ValidScriptUrl(string url)
    {
        if (url.Length is 0 or > 1024 || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || url.Contains('\\') ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback || uri.Port != 443 ||
            uri.UserInfo.Length != 0 || !uri.IsWellFormedOriginalString()) return false;

        // Reject even an empty user-info segment. A DNS host must have at least two real labels.
        string authority = url[8..].Split('/', '?', '#')[0];
        if (authority.Contains('@') || authority.EndsWith(':')) return false;
        string host = uri.IdnHost;
        if (!host.Contains('.') || host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.Split('.').Any(s => s.Length is 0 or > 63 || s[0] == '-' || s[^1] == '-' ||
                s.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))) return false;

        // A script can only point at a literal URL. Check escaped templates as well.
        string decoded = Uri.UnescapeDataString(url);
        return decoded.AsSpan().IndexOfAny("\\{}<>") < 0 && !decoded.Any(char.IsControl) &&
            !Regex.IsMatch(decoded, @"\$[A-Za-z_(]|%[A-Za-z_][A-Za-z0-9_]*%");
    }

    private static ScriptAction[] ParseScript(JsonElement script)
    {
        if (script.GetArrayLength() is < 1 or > 8) throw new JsonException();
        var actions = new List<ScriptAction>();
        foreach (var action in script.EnumerateArray())
        {
            string op = action.GetProperty("op").GetString() ?? throw new JsonException();
            if (op is not ("set" or "reset" or "page" or "openUrl") ||
                (op is ("page" or "openUrl") && actions.Count != script.GetArrayLength() - 1))
                throw new JsonException();

            // Require every named property below. The exact count rules out duplicates and extras.
            if (action.EnumerateObject().Count() != (op == "set" ? 3 : 2)) throw new JsonException();
            if (op == "openUrl")
            {
                string url = action.GetProperty("url").GetString() ?? throw new JsonException();
                if (!ValidScriptUrl(url)) throw new JsonException();
                actions.Add(new(op, null, default, url));
            }
            else
            {
                string key = action.GetProperty("key").GetString() ?? throw new JsonException();
                actions.Add(new(op, key, op == "set" ? action.GetProperty("value").Clone() : default, null));
            }
        }
        return actions.ToArray();
    }

    // Button presses are the only entry point. No action may target another button.
    private static void ValidateScripts(Field[] fields)
    {
        var byKey = EnumerateFields(fields).ToDictionary(f => f.Key, StringComparer.Ordinal);
        foreach (var field in byKey.Values)
        {
            if (field.Script == null) continue;
            foreach (var action in field.Script)
            {
                if (action.Op == "openUrl") continue;
                if (!byKey.TryGetValue(action.Key!, out var target)) throw new JsonException();
                bool allowed = action.Op switch
                {
                    "set" => target.IsInput && target.Type is not ("file" or "folder") && target.Accepts(action.Value),
                    "reset" => target.IsInput,
                    "page" => target.Type == "submenu", // ParseFields limits submenus to the root.
                    _ => false,
                };
                if (!allowed) throw new JsonException();
            }
        }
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

    private static Field ParseDisplay(JsonElement node, Field field)
    {
        string Option(string name, string fallback) => node.TryGetProperty(name, out var property)
            ? property.GetString() ?? throw new JsonException() : fallback;
        string align = Option("align", field.Align);
        if (align is not ("start" or "center" or "end")) throw new JsonException();
        if (field.Type == "label")
        {
            string style = Option("style", field.Style);
            if (style is not ("body" or "title" or "muted")) throw new JsonException();
            return field with { Align = align, Style = style };
        }

        string source = node.GetProperty("source").GetString() ?? throw new JsonException();
        string shape = Option("shape", field.Shape);
        int size = node.TryGetProperty("size", out var dimension) ? dimension.GetInt32() : field.Size;
        if (!ValidImageSource(source) || shape is not ("circle" or "square" or "rounded") ||
            size is < 24 or > 256) throw new JsonException();
        return field with { Align = align, Source = source, Shape = shape, Size = size };
    }

    private sealed class FieldLimits
    {
        private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
        private int _groups;

        internal void Add(string key, string type)
        {
            if (!ValidKey(key) || !_keys.Add(key)) throw new JsonException();
            // Each group needs at least one child, so the former 24-node limit
            // allowed at most 12 groups. Keep that bound across all pages.
            if (type == "group") _groups++;
            if (_groups > 12 || _keys.Count - _groups > 24) throw new JsonException();
        }
    }

    private static Field[] ParseFields(JsonElement fields, FieldLimits limits, string? parent = null)
    {
        if (fields.GetArrayLength() is < 1 or > 24) throw new JsonException();
        var result = new List<Field>();
        // Layout coordinates are local to the page or group. Keys are global across the whole menu.
        var occupied = new HashSet<(int Row, int Column)>();
        foreach (var node in fields.EnumerateArray())
        {
            string type = node.GetProperty("type").GetString() ?? throw new JsonException();
            CheckProperties(node, type);
            string key = node.GetProperty("key").GetString() ?? throw new JsonException();
            limits.Add(key, type);
            var layout = ParseLayout(node, result.Count + 1);
            var condition = ParseCondition(node);
            for (int col = layout.Column; col < layout.Column + layout.Span; ++col)
                if (!occupied.Add((layout.Row, col))) throw new JsonException();
            var label = ParseLabel(node.GetProperty("label"));
            if (type == "button")
            {
                result.Add(new Field(key, type, label, default)
                    { Layout = layout, VisibleWhen = condition, Script = ParseScript(node.GetProperty("script")) });
                continue;
            }
            if (type is "label" or "image")
            {
                result.Add(ParseDisplay(node, new Field(key, type, label, default)
                    { Layout = layout, VisibleWhen = condition }));
                continue;
            }
            if (type is "group" or "submenu")
            {
                if (parent == "group" || (type == "submenu" && parent != null)) throw new JsonException();
                result.Add(new Field(key, type, label, default,
                    Expanded: node.TryGetProperty("expanded", out var expanded) && expanded.GetBoolean(),
                    Fields: ParseFields(node.GetProperty("fields"), limits, type))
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
                {
                    Layout = layout, VisibleWhen = condition, Palette = ParsePalette(node),
                    Config = node.TryGetProperty("binding", out var binding) ? ParseBinding(binding, type) : null,
                    Description = node.TryGetProperty("description", out var description) ? ParseLabel(description) : null,
                };
            if (!field.Accepts(field.Default) || (type is "file" or "folder" && field.Default.GetString() != ""))
                throw new JsonException();
            result.Add(field);
        }
        return result.OrderBy(f => f.Layout.Row).ThenBy(f => f.Layout.Column).ToArray();
    }

    // Resolve once per Mod ID for every installed build. Switching repositories never switches preferences.
    private static ModMenu? FromPackage(IEnumerable<WorkshopInstalledRecord> installations,
        Func<string, Stream?>? openMissingPackMenu = null)
    {
        foreach (var record in installations.OrderByDescending(r => r.InstalledAt, StringComparer.Ordinal))
        {
            if (record.Kind != "mod" || record.SourceType != "workshop" || !ValidKey(record.Id)) continue;
            string id = record.Id.ToLowerInvariant();
            var candidates = record.Files.Where(f => string.Equals(Path.GetFileName(f), $"{id}.vi-menu.json",
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (candidates.Length != 1 || !record.FileHashes.TryGetValue(candidates[0], out var hash)) continue;
            try
            {
                // A same-version repair may supply the missing declaration. It still has
                // to match the installed digest and every binding must belong to this record.
                using var stream = LauncherPaths.TryResolveFileInside(record.InstalledPath, candidates[0], out var path)
                    ? File.OpenRead(path) : openMissingPackMenu?.Invoke(candidates[0]);
                if (stream is null || stream.Length is <= 0 or > 32768) continue;
                byte[] bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase)) continue;
                // A button in a submenu's group adds an action array and an action object.
                using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 10 });
                var menu = ParseMenu(id, doc.RootElement) with { Installation = record };
                string prefix = "";
                if (menu.HasBindings && record.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins)
                {
                    var files = menu.Inputs.Select(f => f.Config).OfType<Binding>().Select(c => c.File);
                    if (LauncherWorkshopStore.ViseMenuPrefix(record.InstalledPath, candidates[0], files) is not { } resolved)
                        continue;
                    prefix = resolved;
                    menu = menu with { ConfigRoot = Path.Combine(record.InstalledPath, prefix) };
                }
                if (menu.Inputs.Any(f => f.Config is { } c && !record.Files.Any(path =>
                    path.Replace('\\', '/').Equals(prefix + c.File, StringComparison.OrdinalIgnoreCase)))) continue;
                return menu;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                or KeyNotFoundException or InvalidOperationException or FormatException) { }
        }
        return null;
    }

    internal byte[]? ReadImage(Field field)
    {
        if (field.Type != "image" || Installation is not { } record ||
            !EnumerateFields(Fields).Any(item => ReferenceEquals(item, field)) ||
            !ValidImageSource(field.Source)) return null;
        try
        {
            string source = field.Source;
            string root = record.InstalledPath;
            if (!record.Files.Any(f => string.Equals(f?.Replace('\\', '/'), source, StringComparison.OrdinalIgnoreCase)) ||
                !record.FileHashes.TryGetValue(source, out var hash) || hash is not { Length: 64 } ||
                !Path.IsPathFullyQualified(root) || Path.GetPathRoot(root) is not { } drive ||
                LauncherPaths.HasReparsePoint(drive, root) ||
                !LauncherPaths.TryResolveFileInside(root, source, out var path)) return null;

            using var stream = File.OpenRead(path);
            long length = stream.Length;
            if (length is <= 0 or > 2 * 1024 * 1024) return null;
            byte[] bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (!WorkshopPreview.MatchesType(source, bytes) ||
                !Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                return null;
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException or CryptographicException)
        {
            return null;
        }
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

    private Dictionary<string, JsonElement> ReadPreferences()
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
        var stored = ReadPreferences();
        foreach (var field in Inputs)
        {
            if (!values.TryGetValue(field.Key, out var value) || !field.Accepts(value)) throw new InvalidDataException();
            stored[field.Key] = value;
        }
        var json = JsonSerializer.Serialize(stored, Options);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 65536) throw new InvalidDataException();
        SaveBindings(values, () => LauncherPaths.WriteAllTextAtomic(SettingsPath(), json));
    }
}
