using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI;

internal sealed record ModConfigEdit(string Root, string File, string Format, string Section, string Key,
    string Value, string ValueType, string? ExpectedSha256 = null, bool CreateNew = false);

// Bindings already passed the menu's allowlist and value mapping. Only trusted script profiles can initialize a new JSON store.
internal static class ModConfigFiles
{
    private const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly object WriteLock = new();

    internal static string? Read(ModConfigEdit edit)
    {
        string path = Resolve(edit);
        using var parents = new DirectoryPins();
        parents.Pin(path);
        var doc = Decode(Verify(ReadBytes(path), edit));
        return Parse(doc.Text, edit, false).Value;
    }

    internal static void Apply(IReadOnlyList<ModConfigEdit> edits, Action commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        if (edits.Count > 4096) throw new InvalidDataException();
        lock (WriteLock)
        {
            using var parents = new DirectoryPins();
            var plans = new List<Plan>();
            long total = 0;
            foreach (var group in edits.GroupBy(Resolve, StringComparer.OrdinalIgnoreCase))
            {
                string path = group.Key;
                bool create = group.First().CreateNew;
                if (group.Any(edit => edit.CreateNew != create)) throw new InvalidDataException();
                parents.Pin(path, create);
                // Never adopt or overwrite a file created since the dialog opened.
                if (create && Path.Exists(path)) throw new IOException("Script storage already exists.");
                byte[] original = create ? "{}"u8.ToArray() : ReadBytes(path);
                if ((total += original.Length) > 32 * MaxBytes || plans.Count >= 256)
                    throw new InvalidDataException();
                var (encoding, text) = Decode(original);
                var keys = new HashSet<(string, string)>();
                foreach (var edit in group)
                {
                    Verify(original, edit);
                    string Id(string key) => edit.Format == "ini" ? key.ToUpperInvariant() : key;
                    if (!keys.Add((Id(edit.Section), Id(edit.Key))) || keys.Count > 24)
                        throw new InvalidDataException();
                    var change = Parse(text, edit, true);
                    text = change.Text;
                }
                byte[] replacement = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
                if (replacement.Length > MaxBytes) throw new InvalidDataException();
                plans.Add(new(path, original, replacement, create));
            }

            var replaced = new Stack<Plan>();
            try
            {
                foreach (var plan in plans)
                {
                    if (plan.Before.AsSpan().SequenceEqual(plan.After)) continue;
                    using (var file = new FileStream(plan.Temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        plan.Staged = true;
                        file.Write(plan.After);
                        file.Flush(true);
                    }
                }
                foreach (var plan in plans.Where(p => p.Staged))
                {
                    if (plan.CreateNew)
                    {
                        File.Move(plan.Temp, plan.Path, overwrite: false);
                        replaced.Push(plan);
                        continue;
                    }
                    CheckBytes(plan.Path, plan.Before);
                    File.Replace(plan.Temp, plan.Path, plan.Backup);
                    replaced.Push(plan);
                    // If a rename raced our check, the actual displaced file is the one to restore.
                    CheckBytes(plan.Backup, plan.Before);
                }
                // Keep the checked generation stable while the caller records its hashes.
                var installed = new List<SafeFileHandle>();
                try
                {
                    foreach (var plan in plans)
                    {
                        installed.Add(Open(plan.Path, false));
                        CheckBytes(plan.Path, plan.After);
                    }
                    commit();
                }
                finally { foreach (var handle in installed) handle.Dispose(); }
            }
            catch (Exception error)
            {
                var failures = new List<Exception>();
                foreach (var plan in replaced)
                {
                    try
                    {
                        CheckBytes(plan.Path, plan.After);
                        if (plan.CreateNew) File.Delete(plan.Path);
                        else File.Replace(plan.Backup, plan.Path, null);
                    }
                    catch (Exception rollback) { failures.Add(rollback); }
                }
                // A later external save wins. Leave its backup intact for manual recovery.
                if (failures.Count != 0) throw new AggregateException([error, .. failures]);
                throw;
            }
            finally
            {
                foreach (var plan in plans.Where(p => p.Staged)) Cleanup(plan.Temp);
            }
            foreach (var plan in replaced.Where(p => !p.CreateNew)) Cleanup(plan.Backup);
        }
    }

    private sealed class Plan(string path, byte[] before, byte[] after, bool createNew)
    {
        public bool CreateNew { get; } = createNew;
        public string Path { get; } = path;
        public byte[] Before { get; } = before;
        public byte[] After { get; } = after;
        public string Temp { get; } = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        public string Backup => Temp + ".bak";
        public bool Staged { get; set; }
    }

    private static void Cleanup(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static byte[] Verify(byte[] bytes, ModConfigEdit edit)
    {
        if (edit.ExpectedSha256 is { } expected &&
            !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Mod configuration changed since menu opened.");
        return bytes;
    }

    private static void CheckBytes(string path, byte[] expected)
    {
        if (!ReadBytes(path).AsSpan().SequenceEqual(expected))
            throw new IOException("Mod configuration changed during save.");
    }

    private static string Resolve(ModConfigEdit edit)
    {
        if (edit.CreateNew && (edit.Format != "json" || edit.ExpectedSha256 != null || edit.Section.Length != 0 ||
            !Regex.IsMatch(edit.File, @"\A\.data/[a-zA-Z0-9_-]{1,64}\.json\z"))) throw new InvalidDataException();
        if (edit.Format is not ("ini" or "json" or "toml" or "txt") ||
            edit.ValueType is not ("string" or "number" or "boolean") ||
            !Name(edit.Key) || edit.Section.Length > 519 ||
            (edit.Section != "" && (edit.Format == "txt" ||
                edit.Section.Split('.').Length > (edit.Format == "ini" ? 1 : 8) || !edit.Section.Split('.').All(Name))) ||
            edit.File.Length is 0 or > 240 || Path.IsPathRooted(edit.File) ||
            !Path.GetExtension(edit.File).Equals("." + edit.Format, StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(edit.Root) || Path.GetPathRoot(edit.Root)?.Length != 3)
            throw new InvalidDataException();

        foreach (string part in edit.File.Split('/', '\\'))
        {
            if (part.Length == 0 || part.EndsWith(' ') || part.EndsWith('.') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(part.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException();
        }
        return Path.GetFullPath(edit.File, Path.GetFullPath(edit.Root));
    }

    private static bool Name(string key) => key.Length is > 0 and <= 64 &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    // Hold each parent without FILE_SHARE_DELETE for the whole transaction. Open the link itself
    // so even a junction swapped in between path checks cannot redirect a file operation.
    private sealed class DirectoryPins : IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle> _handles = new(StringComparer.OrdinalIgnoreCase);
        public void Pin(string file, bool createStore = false)
        {
            string current = Path.GetPathRoot(file)!;
            string parent = Path.GetDirectoryName(file)!;
            foreach (string part in parent[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (_handles.ContainsKey(current)) continue;
                // All ancestors are pinned before creating the final .data folder.
                if (createStore && current == parent && part == ".data" && !Directory.Exists(current))
                    Directory.CreateDirectory(current);
                _handles.Add(current, Open(current, true));
            }
        }
        public void Dispose()
        {
            foreach (var handle in _handles.Values) handle.Dispose();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    private static SafeFileHandle Open(string path, bool directory)
    {
        const uint read = 0x80000000, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        // Resolve has already normalized the absolute drive path. Native CreateFileW needs
        // the extended form even when only the generated .tmp.bak name crosses MAX_PATH.
        string nativePath = path.Length >= 260 ? @"\\?\" + path : path;
        var handle = CreateFileW(nativePath, read, directory ? FileShare.ReadWrite : FileShare.Read,
            IntPtr.Zero, FileMode.Open, openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException("Cannot open mod configuration.", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        try
        {
            var mask = FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device;
            if ((File.GetAttributes(handle) & mask) != (directory ? FileAttributes.Directory : 0) ||
                !directory && (!GetFileInformationByHandle(handle, out var info) || info.NumberOfLinks != 1))
                throw new InvalidDataException();
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    // BY_HANDLE_FILE_INFORMATION — disallow hard-linked configuration aliases outside the build.
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInfoNative
    {
        [FieldOffset(40)] public uint NumberOfLinks;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);

    private static byte[] ReadBytes(string path)
    {
        using var handle = Open(path, false);
        using var file = new FileStream(handle, FileAccess.Read);
        if (file.Length > MaxBytes) throw new InvalidDataException();
        byte[] data = new byte[(int)file.Length];
        file.ReadExactly(data);
        return data;
    }

    private static (Encoding Encoding, string Text) Decode(byte[] data)
    {
        Encoding encoding = data switch
        {
            [0xef, 0xbb, 0xbf, ..] => new UTF8Encoding(true, true),
            [0xff, 0xfe, ..] => new UnicodeEncoding(false, true, true),
            [0xfe, 0xff, ..] => new UnicodeEncoding(true, true, true),
            _ => Utf8
        };
        string text = encoding.GetString(data.AsSpan(encoding.Preamble.Length));
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new InvalidDataException();
        return (encoding, text);
    }

    private static (string? Value, string Text) Parse(string text, ModConfigEdit edit, bool write)
    {
        if (write) Validate(edit.Value, edit, true);
        return edit.Format == "json" ? Json(text, edit, write) : Lines(text, edit, write);
    }

    private static void Validate(string value, ModConfigEdit edit, bool write)
    {
        bool plain = edit.Format is "ini" or "txt";
        if (value.Length > 1024 || value.Any(char.IsControl) ||
            (edit.ValueType == "number" && !Number(value)) ||
            (edit.ValueType == "boolean" && value is not ("true" or "false") &&
                !(plain && value.ToLowerInvariant() is "true" or "false" or "0" or "1" or "on" or "off" or "yes" or "no")) ||
            (plain && write && (value != value.Trim() || value.IndexOfAny(['#', ';', '=', '"', '\'']) >= 0)))
            throw new InvalidDataException();
    }

    private static bool Number(string value) =>
        Regex.IsMatch(value, @"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z", RegexOptions.NonBacktracking) &&
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n);

    // Record a byte slice instead of serializing the rest of the player's JSON again.
    private static (string? Value, string Text) Json(string text, ModConfigEdit edit, bool write)
    {
        byte[] bytes = Utf8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 32 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException();
        string[] path = edit.Section.Length == 0 ? [edit.Key] : [.. edit.Section.Split('.'), edit.Key];
        string? old = null;
        string replacement = write && edit.ValueType == "string" ? JsonSerializer.Serialize(edit.Value) : edit.Value;
        int start = 0, end = 0;

        void Visit(ref Utf8JsonReader cursor, int depth)
        {
            if (cursor.TokenType == JsonTokenType.StartArray)
            {
                while (cursor.Read() && cursor.TokenType != JsonTokenType.EndArray) Visit(ref cursor, -1);
                return;
            }
            if (cursor.TokenType != JsonTokenType.StartObject) return;
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (cursor.Read() && cursor.TokenType != JsonTokenType.EndObject)
            {
                string name = cursor.GetString()!;
                if (!names.Add(name) || !cursor.Read()) throw new InvalidDataException();
                if (depth < 0 || name != path[depth]) Visit(ref cursor, -1);
                else if (depth + 1 < path.Length)
                {
                    if (cursor.TokenType != JsonTokenType.StartObject) throw new InvalidDataException();
                    Visit(ref cursor, depth + 1);
                }
                else
                {
                    start = (int)cursor.TokenStartIndex;
                    end = (int)cursor.BytesConsumed;
                    old = (cursor.TokenType, edit.ValueType) switch
                    {
                        (JsonTokenType.String, "string") => cursor.GetString(),
                        (JsonTokenType.Number, "number") => Utf8.GetString(cursor.ValueSpan),
                        (JsonTokenType.True or JsonTokenType.False, "boolean") => Utf8.GetString(cursor.ValueSpan),
                        _ => throw new InvalidDataException()
                    };
                    Validate(old!, edit, false);
                }
            }
            if (write && depth >= 0 && !names.Contains(path[depth]))
            {
                start = end = (int)cursor.TokenStartIndex;
                for (int i = path.Length - 1; i > depth; i--)
                    replacement = "{\"" + path[i] + "\":" + replacement + "}";
                replacement = (names.Count == 0 ? "" : ",") + "\"" + path[depth] + "\":" + replacement;
            }
        }

        Visit(ref reader, 0);
        if (reader.Read()) throw new InvalidDataException();
        return (old, !write || old == edit.Value ? text :
            Utf8.GetString(bytes.AsSpan(0, start)) + replacement + Utf8.GetString(bytes.AsSpan(end)));
    }

    private static (string? Value, string Text) Lines(string text, ModConfigEdit edit, bool write)
    {
        bool toml = edit.Format == "toml";
        var cmp = edit.Format == "ini" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var sections = new HashSet<string>(cmp) { "" };
        var keys = new HashSet<string>(cmp);
        string section = "";
        string? old = null;
        int start = 0, length = 0, insert = edit.Section.Length == 0 ? 0 : -1;
        string replacement = edit.Value;
        if (toml && edit.ValueType == "string") replacement = JsonSerializer.Serialize(edit.Value);
        string newline = "";
        for (int pos = 0; pos < text.Length;)
        {
            int offset = pos;
            int end = text.IndexOfAny(['\r', '\n'], pos);
            if (end < 0) end = text.Length;
            pos = end;
            if (pos < text.Length)
            {
                if (text[pos++] == '\r' && pos < text.Length && text[pos] == '\n') pos++;
                if (newline.Length == 0) newline = text[end..pos];
            }
            string line = text[offset..end].Trim(' ', '\t');
            if (line.Length == 0 || line[0] == '#' || (!toml && line[0] == ';')) continue;
            if (line[0] == '[')
            {
                int close = line.IndexOf(']');
                if (edit.Format == "txt" || close < 2 || !Comment(line[(close + 1)..].TrimStart(), toml))
                    throw new InvalidDataException();
                section = line[1..close].Trim();
                if (!sections.Add(section) || section.Length > 519 ||
                    (toml && !section.Split('.').All(Name))) throw new InvalidDataException();
                if (cmp.Equals(section, edit.Section)) insert = pos;
                continue;
            }
            int equal = text.IndexOf('=', offset, end - offset);
            if (equal == -1) throw new InvalidDataException();
            string key = text[offset..equal].Trim(' ', '\t');
            if (key.Length == 0 || !keys.Add(section + "\0" + key) || (toml && !Name(key)))
                throw new InvalidDataException();
            bool target = cmp.Equals(section, edit.Section) && cmp.Equals(key, edit.Key);
            if (cmp.Equals(section, edit.Section)) insert = pos;
            if (!toml && !target) continue;
            int first = equal + 1;
            while (first < end && text[first] is ' ' or '\t') first++;
            string raw = text[first..end];
            int stop = ValueEnd(raw, toml);
            string token = raw[..stop].TrimEnd(' ', '\t');
            string decoded = toml ? TomlValue(token, target ? edit.ValueType : null) : token;
            if (!target) continue;
            start = first;
            length = token.Length;
            old = decoded;
            if (!toml && token.Length >= 2 && token[0] is '"' or '\'' && token[^1] == token[0])
            {
                old = token[1..^1];
                replacement = token[0] + replacement + token[0];
            }
            if (toml && token[0] == '\'' && !edit.Value.Contains('\'')) replacement = "'" + edit.Value + "'";
            if (toml && edit.ValueType == "number" && token.Contains('.') &&
                replacement.IndexOfAny(['.', 'e', 'E']) < 0) replacement += ".0";
            Validate(old, edit, false);
        }

        if (toml)
        {
            // Bare dotted tables cannot replace a scalar or a closed inline table.
            foreach (string table in sections.Append(edit.Section))
            {
                if (table == "") continue;
                string parent = "";
                foreach (string part in table.Split('.'))
                {
                    if (keys.Contains(parent + "\0" + part)) throw new InvalidDataException();
                    parent = parent.Length == 0 ? part : parent + "." + part;
                }
                string path = edit.Section.Length == 0 ? edit.Key : edit.Section + "." + edit.Key;
                if (table == path || table.StartsWith(path + ".", StringComparison.Ordinal))
                    throw new InvalidDataException();
            }
        }
        if (!write || old == edit.Value) return (old, text);
        if (old != null) return (old, text[..start] + replacement + text[(start + length)..]);

        if (newline == "") newline = Environment.NewLine;
        string added = edit.Key + "=" + replacement;
        if (insert == -1)
        {
            insert = text.Length;
            added = "[" + edit.Section + "]" + newline + added;
        }
        if (insert < text.Length || text.EndsWith('\n') || text.EndsWith('\r')) added += newline;
        if (insert > 0 && text[insert - 1] is not ('\n' or '\r')) added = newline + added;
        return (null, text.Insert(insert, added));
    }

    private static bool Comment(string tail, bool toml) =>
        tail.Length == 0 || tail[0] == '#' || (!toml && tail[0] == ';');

    private static int ValueEnd(string raw, bool toml)
    {
        char quote = '\0';
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else if (c == '\\' && quote == '"') i++;
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == '#' || (!toml && c == ';')) return i;
        }
        if (quote != '\0') throw new InvalidDataException();
        return raw.Length;
    }

    // Fail closed outside the supported one-line subset. Hex hotkeys and small inline tables
    // occur alongside the bound scalars in LeonidaSub and must survive unchanged.
    private static string TomlValue(string token, string? expected, bool inline = false)
    {
        if (token.Length == 0) throw new InvalidDataException();
        if (token[0] == '{' && token[^1] == '}' && expected == null && !inline)
        {
            var keys = new HashSet<string>();
            foreach (string pair in token[1..^1].Split(','))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0 || !Name(pair[..eq].Trim()) || !keys.Add(pair[..eq].Trim()))
                    throw new InvalidDataException();
                TomlValue(pair[(eq + 1)..].Trim(), null, true);
            }
            return token;
        }
        if (expected is null or "string")
        {
            if (token.StartsWith('"') && token.EndsWith('"') && !token.Contains("\\/"))
                return JsonSerializer.Deserialize<string>(token) ?? throw new InvalidDataException();
            if (token.Length > 1 && token[0] == '\'' && token[^1] == '\'' && !token[1..^1].Contains('\''))
                return token[1..^1];
        }
        if ((expected is null or "boolean" && token is "true" or "false") ||
            (expected is null or "number" && Number(token)) ||
            (expected == null && token.StartsWith("0x", StringComparison.Ordinal) &&
                long.TryParse(token.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _)))
            return token;
        throw new InvalidDataException();
    }
}
