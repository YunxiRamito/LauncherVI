using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI;

// Package menus contain data only. No paths, reflection, programs, URI handlers or commands.
internal sealed record ModMenu(string Id, ModMenu.Field[] Fields)
{
    internal sealed record Field(string Key, string Type, Dictionary<string, string> Label, JsonElement Default,
        int Min = 0, int Max = 100, string[]? Choices = null)
    {
        internal bool Accepts(JsonElement value) => Type switch
        {
            "toggle" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "slider" => Min >= -100000 && Min < Max && Max <= 100000 && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt32(out int n) && n >= Min && n <= Max,
            "choice" => Choices is { Length: >= 2 and <= 32 } && Choices.All(ValidText) &&
                        Choices.Distinct().Count() == Choices.Length &&
                        value.ValueKind == JsonValueKind.String && Choices.Contains(value.GetString()),
            _ => false,
        };
    }

    private sealed record Declaration(int Schema, Field[] Fields);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 8,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static bool ValidText(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 100 && !s.Any(char.IsControl);
    private static bool ValidKey(string? s) => s is { Length: > 0 and <= 96 } &&
        Regex.IsMatch(s, @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]*\z", RegexOptions.CultureInvariant);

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
                var menu = JsonSerializer.Deserialize<Declaration>(bytes, Options);
                if (menu is not { Schema: 1, Fields: { Length: > 0 and <= 24 } fields } ||
                    fields.Any(f => f is null || !ValidKey(f.Key) || f.Label is not { Count: > 0 and <= 8 } ||
                        !f.Label.Values.All(ValidText) || !f.Accepts(f.Default)) ||
                    fields.DistinctBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Count() != fields.Length) continue;
                return new(id, fields);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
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
        foreach (var field in Fields)
        {
            if (!values.TryGetValue(field.Key, out var value) || !field.Accepts(value)) throw new InvalidDataException();
            stored[field.Key] = value;
        }
        var json = JsonSerializer.Serialize(stored, Options);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 65536) throw new InvalidDataException();
        LauncherPaths.WriteAllTextAtomic(SettingsPath(), json);
    }
}
