using System.IO;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>
/// 无损、保留注释与空行、去除 UTF-8 BOM 的原子 INI 文档模型。
/// 匹配 VODKA / larp 的 <c>settings.ini</c>（<c>[picture]</c> / <c>[untested]</c>）与
/// <c>controls.ini</c> / 旁路 INI（如 <c>RTX40MFG-UI.ini</c>）读写语义：
/// 读取时兼容 UTF-8 BOM 与 CRLF/LF，写回时一律 UTF-8 无 BOM 并原子替换，
/// 避免 Rust 侧逐行解析 <c>[section]</c> 时被 BOM 破坏首行。
/// </summary>
internal sealed class PortIniDocument
{
    private enum LineKind
    {
        Raw,
        Section,
        KeyValue,
    }

    private sealed class IniLine
    {
        internal LineKind Kind { get; init; }
        internal string RawText { get; set; } = string.Empty;
        internal string Section { get; set; } = string.Empty;
        internal string Indent { get; set; } = string.Empty;
        internal string Key { get; set; } = string.Empty;
        internal string KeyRaw { get; set; } = string.Empty;
        internal string Delimiter { get; set; } = " = ";
        internal string Value { get; set; } = string.Empty;
        internal string InlineComment { get; set; } = string.Empty;

        internal string Format() => Kind switch
        {
            LineKind.KeyValue => $"{Indent}{KeyRaw}{Delimiter}{Value}{InlineComment}",
            _ => RawText,
        };
    }

    private readonly List<IniLine> _lines;
    private readonly string _newline;
    private readonly string _defaultDelimiter;

    internal PortIniDocument(string defaultDelimiter = " = ", string newline = "\n")
    {
        _lines = [];
        _defaultDelimiter = string.IsNullOrEmpty(defaultDelimiter) ? " = " : defaultDelimiter;
        _newline = newline is "\r\n" or "\n" ? newline : "\n";
    }

    private PortIniDocument(List<IniLine> lines, string defaultDelimiter, string newline)
    {
        _lines = lines;
        _defaultDelimiter = defaultDelimiter;
        _newline = newline;
    }

    internal static PortIniDocument Load(string filePath, string defaultDelimiter = " = ")
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new PortIniDocument(defaultDelimiter);

        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            string text = DecodeUtf8BomSafe(bytes);
            return Parse(text, defaultDelimiter);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            LauncherLog.Write("port-ini", $"读取 INI 失败 ({filePath})：{error.Message}");
            return new PortIniDocument(defaultDelimiter);
        }
    }

    internal static PortIniDocument Parse(string content, string defaultDelimiter = " = ")
    {
        if (string.IsNullOrEmpty(content))
            return new PortIniDocument(defaultDelimiter);

        if (content[0] == '\uFEFF')
            content = content[1..];

        string newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] rawLines = normalized.Split('\n');

        // 末尾的单一换行切出来的最后一段空串不是额外空行。
        int count = rawLines.Length;
        if (count > 0 && rawLines[count - 1].Length == 0)
            count -= 1;

        var lines = new List<IniLine>(count);
        string currentSection = string.Empty;
        string? observedDelimiter = null;

        for (int i = 0; i < count; i++)
        {
            string raw = rawLines[i];
            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed[0] is ';' or '#')
            {
                lines.Add(new IniLine { Kind = LineKind.Raw, RawText = raw, Section = currentSection });
                continue;
            }

            if (trimmed[0] == '[')
            {
                int close = trimmed.IndexOf(']');
                if (close > 1)
                {
                    string afterClose = trimmed[(close + 1)..].TrimStart();
                    if (afterClose.Length == 0 || afterClose[0] is ';' or '#')
                    {
                        currentSection = trimmed[1..close].Trim();
                        lines.Add(new IniLine
                        {
                            Kind = LineKind.Section,
                            RawText = raw,
                            Section = currentSection,
                        });
                        continue;
                    }
                }
            }

            int eq = raw.IndexOf('=');
            if (eq > 0)
            {
                string left = raw[..eq];
                string keyTrimmed = left.Trim();
                if (keyTrimmed.Length > 0 && keyTrimmed[0] is not (';' or '#'))
                {
                    int keyStart = left.IndexOf(keyTrimmed, StringComparison.Ordinal);
                    string indent = keyStart > 0 ? left[..keyStart] : string.Empty;
                    string beforeEqSpace = left[(keyStart + keyTrimmed.Length)..];
                    string right = raw[(eq + 1)..];
                    int valueOffset = 0;
                    while (valueOffset < right.Length && right[valueOffset] is ' ' or '\t')
                        valueOffset++;
                    string afterEqSpace = right[..valueOffset];
                    string delimiter = beforeEqSpace + "=" + afterEqSpace;
                    observedDelimiter ??= delimiter;

                    string rest = right[valueOffset..];
                    var (value, inlineComment) = SplitInlineComment(rest);

                    lines.Add(new IniLine
                    {
                        Kind = LineKind.KeyValue,
                        RawText = raw,
                        Section = currentSection,
                        Indent = indent,
                        Key = keyTrimmed,
                        KeyRaw = keyTrimmed,
                        Delimiter = delimiter,
                        Value = value,
                        InlineComment = inlineComment,
                    });
                    continue;
                }
            }

            lines.Add(new IniLine { Kind = LineKind.Raw, RawText = raw, Section = currentSection });
        }

        return new PortIniDocument(lines, observedDelimiter ?? defaultDelimiter, newline);
    }

    internal string? Get(string section, string key)
    {
        string targetSection = (section ?? string.Empty).Trim();
        string targetKey = (key ?? string.Empty).Trim();
        if (targetKey.Length == 0)
            return null;

        string? matched = null;
        foreach (IniLine line in _lines)
        {
            if (line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, targetSection, StringComparison.OrdinalIgnoreCase)
                && string.Equals(line.Key, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                // 同节同名键以最后一条为准，与主流 INI 解析器一致。
                matched = line.Value;
            }
        }
        return matched;
    }

    internal IReadOnlyDictionary<string, string> GetSection(string section)
    {
        string targetSection = (section ?? string.Empty).Trim();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (IniLine line in _lines)
        {
            if (line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, targetSection, StringComparison.OrdinalIgnoreCase))
            {
                map[line.Key] = line.Value;
            }
        }
        return map;
    }

    internal bool Set(string section, string key, string value)
    {
        string targetSection = (section ?? string.Empty).Trim();
        string targetKey = (key ?? string.Empty).Trim();
        string targetValue = (value ?? string.Empty).Trim();
        if (targetKey.Length == 0)
            return false;

        int existingIndex = -1;
        for (int i = 0; i < _lines.Count; i++)
        {
            IniLine line = _lines[i];
            if (line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, targetSection, StringComparison.OrdinalIgnoreCase)
                && string.Equals(line.Key, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                if (existingIndex < 0)
                {
                    existingIndex = i;
                }
                else
                {
                    // 去重时保留最后一条的值语义，把前面的重复行清掉。
                    _lines.RemoveAt(existingIndex);
                    i -= 1;
                    existingIndex = i;
                }
            }
        }

        if (existingIndex >= 0)
        {
            IniLine existing = _lines[existingIndex];
            if (string.Equals(existing.Value, targetValue, StringComparison.Ordinal))
                return false;
            existing.Value = targetValue;
            return true;
        }

        string delimiter = FindSectionDelimiter(targetSection) ?? _defaultDelimiter;
        var entry = new IniLine
        {
            Kind = LineKind.KeyValue,
            Section = targetSection,
            Key = targetKey,
            KeyRaw = targetKey,
            Delimiter = delimiter,
            Value = targetValue,
        };

        if (targetSection.Length == 0)
        {
            int insertAt = _lines.FindIndex(line => line.Kind == LineKind.Section);
            if (insertAt < 0)
                insertAt = _lines.Count;
            while (insertAt > 0 && IsBlank(_lines[insertAt - 1]))
                insertAt -= 1;
            _lines.Insert(insertAt, entry);
            return true;
        }

        int sectionStart = -1;
        for (int i = 0; i < _lines.Count; i++)
        {
            if (_lines[i].Kind == LineKind.Section
                && string.Equals(_lines[i].Section, targetSection, StringComparison.OrdinalIgnoreCase))
            {
                sectionStart = i;
            }
        }

        if (sectionStart >= 0)
        {
            int sectionEnd = sectionStart + 1;
            while (sectionEnd < _lines.Count && _lines[sectionEnd].Kind != LineKind.Section)
                sectionEnd += 1;
            while (sectionEnd > sectionStart + 1 && IsBlank(_lines[sectionEnd - 1]))
                sectionEnd -= 1;
            _lines.Insert(sectionEnd, entry);
            return true;
        }

        if (_lines.Count > 0 && !IsBlank(_lines[^1]))
            _lines.Add(new IniLine { Kind = LineKind.Raw, RawText = string.Empty, Section = _lines[^1].Section });

        _lines.Add(new IniLine
        {
            Kind = LineKind.Section,
            RawText = $"[{targetSection}]",
            Section = targetSection,
        });
        _lines.Add(entry);
        return true;
    }

    /// <summary>
    /// 写入键值；当 <paramref name="elideDefault"/> 为真且新值等于 <paramref name="defaultValue"/>（或为空）时，
    /// 直接从节内省略该键，与 VODKA / larp 的 <c>settings.rs</c> 保持一致。
    /// </summary>
    internal bool SetOrElide(string section, string key, string? value, string defaultValue = "default",
        bool elideDefault = true)
    {
        string trimmed = (value ?? string.Empty).Trim();
        string normalizedDefault = (defaultValue ?? string.Empty).Trim();
        bool matchesDefault = trimmed.Length == 0
                              || (normalizedDefault.Length > 0
                                  && string.Equals(trimmed, normalizedDefault, StringComparison.OrdinalIgnoreCase));

        if (elideDefault && matchesDefault)
            return Remove(section, key);

        if (trimmed.Length == 0)
            return Remove(section, key);

        return Set(section, key, trimmed);
    }

    internal bool Remove(string section, string key)
    {
        string targetSection = (section ?? string.Empty).Trim();
        string targetKey = (key ?? string.Empty).Trim();
        if (targetKey.Length == 0)
            return false;

        bool removed = false;
        for (int i = _lines.Count - 1; i >= 0; i--)
        {
            IniLine line = _lines[i];
            if (line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, targetSection, StringComparison.OrdinalIgnoreCase)
                && string.Equals(line.Key, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                _lines.RemoveAt(i);
                removed = true;
            }
        }
        return removed;
    }

    internal int ResetKeys(string section, IEnumerable<string> keys)
    {
        int removed = 0;
        foreach (string key in keys)
        {
            if (Remove(section, key))
                removed += 1;
        }
        return removed;
    }

    internal string Serialize()
    {
        if (_lines.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        for (int i = 0; i < _lines.Count; i++)
        {
            sb.Append(_lines[i].Format());
            sb.Append(_newline);
        }
        return sb.ToString();
    }

    internal void SaveAtomic(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("INI 路径不能为空", nameof(filePath));
        LauncherPaths.WriteAllTextAtomic(filePath, Serialize());
    }

    internal bool TrySaveAtomic(string filePath, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            error = "INI 路径不能为空";
            return false;
        }
        try
        {
            SaveAtomic(filePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = ex.Message;
            LauncherLog.Write("port-ini", $"写入 INI 失败 ({filePath})：{ex.Message}");
            return false;
        }
    }

    private string? FindSectionDelimiter(string section)
    {
        foreach (IniLine line in _lines)
        {
            if (line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase))
            {
                return line.Delimiter;
            }
        }
        return null;
    }

    private static bool IsBlank(IniLine line) =>
        line.Kind == LineKind.Raw && string.IsNullOrWhiteSpace(line.RawText);

    private static string DecodeUtf8BomSafe(byte[] bytes)
    {
        int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
    }

    private static (string Value, string InlineComment) SplitInlineComment(string raw)
    {
        bool inQuotes = false;
        char quoteChar = '\0';
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (inQuotes)
            {
                if (c == quoteChar)
                    inQuotes = false;
                continue;
            }

            if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
                continue;
            }

            // `;` 始终视为行内注释起点；`#` 仅在前面有空白时视为行内注释（保留 #RRGGBB 色值）。
            bool isCommentStart = c == ';' || (c == '#' && i > 0 && raw[i - 1] is ' ' or '\t');
            if (!isCommentStart)
                continue;

            int commentStart = i;
            while (commentStart > 0 && raw[commentStart - 1] is ' ' or '\t')
                commentStart -= 1;

            return (raw[..commentStart].TrimEnd(), raw[commentStart..]);
        }

        return (raw.TrimEnd(), string.Empty);
    }
}

/// <summary>端口 INI 存储路径解析与读写入口（UI 与启动引擎共用，确保路径完全一致）。</summary>
internal static class LauncherPortIniStore
{
    internal const string DefaultTitleId = "7952987A";

    internal static string ResolveDataRoot(PortLaunchProfile profile, string? dataDir = null)
    {
        string baseDir = !string.IsNullOrWhiteSpace(dataDir) ? dataDir.Trim() : LauncherPaths.DataDir;
        if (string.Equals(profile.Storage.DataLayout, "data-subdir", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(baseDir, "data");
        return baseDir;
    }

    internal static string ResolveTitleId(PortLaunchProfile profile, string? dataDir = null)
    {
        string declared = string.IsNullOrWhiteSpace(profile.Storage.TitleId)
            ? DefaultTitleId
            : profile.Storage.TitleId.Trim();
        string root = ResolveDataRoot(profile, dataDir);
        if (root.Length == 0 || !Directory.Exists(root))
            return declared;

        string preferred = Path.Combine(root, declared);
        if (Directory.Exists(preferred))
            return declared;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(root).Take(64))
            {
                string name = Path.GetFileName(dir);
                if (name.Length != 8 || !name.All(Uri.IsHexDigit))
                    continue;
                if (File.Exists(Path.Combine(dir, "settings.ini"))
                    || File.Exists(Path.Combine(dir, "controls.ini"))
                    || Directory.Exists(Path.Combine(dir, "saves")))
                {
                    return name;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }

        return declared;
    }

    internal static string ResolveSettingsIniPath(PortLaunchProfile profile, string? dataDir = null,
        string? installDir = null)
    {
        PortIniStorageSpec? spec = profile.Storage.SettingsIni;
        if (spec is null || spec.RelativePath.Length == 0)
            return string.Empty;
        return ExpandStoragePath(profile, spec.RelativePath, dataDir, installDir, spec.BaseDir);
    }

    internal static string ResolveControlsIniPath(PortLaunchProfile profile, string? dataDir = null,
        string? installDir = null)
    {
        PortIniStorageSpec? spec = profile.Storage.ControlsIni;
        if (spec is null || spec.RelativePath.Length == 0)
            return string.Empty;

        string primary = ExpandStoragePath(profile, spec.RelativePath, dataDir, installDir, spec.BaseDir);
        if (File.Exists(primary) || spec.FallbackPaths.Count == 0)
            return primary;

        foreach (string fallback in spec.FallbackPaths)
        {
            string candidate = ExpandStoragePath(profile, fallback, dataDir, installDir, spec.BaseDir);
            if (candidate.Length > 0 && File.Exists(candidate))
                return candidate;
        }
        return primary;
    }

    internal static string ResolveSidecarPath(PortProfileSidecar sidecar, string installDir, string dataDir, string gameDir)
    {
        if (sidecar.RelativePath.Length == 0)
            return string.Empty;

        string root = sidecar.BaseDir.ToLowerInvariant() switch
        {
            "datadir" => dataDir,
            "gamedir" => gameDir,
            _ => installDir,
        };
        if (string.IsNullOrWhiteSpace(root))
            return string.Empty;

        return LauncherPaths.TryResolveInside(root, sidecar.RelativePath, out string resolved)
            ? resolved
            : string.Empty;
    }

    internal static PortIniDocument LoadSettings(PortLaunchProfile profile, string? dataDir = null,
        string? installDir = null)
    {
        string path = ResolveSettingsIniPath(profile, dataDir, installDir);
        string delimiter = profile.Storage.SettingsIni?.Delimiter is { Length: > 0 } d ? d : " = ";
        return PortIniDocument.Load(path, delimiter);
    }

    internal static bool SaveSettings(PortLaunchProfile profile, PortIniDocument document, out string error,
        string? dataDir = null, string? installDir = null)
    {
        string path = ResolveSettingsIniPath(profile, dataDir, installDir);
        return document.TrySaveAtomic(path, out error);
    }

    private static string ExpandStoragePath(PortLaunchProfile profile, string relativePath, string? dataDir,
        string? installDir = null, string? baseDir = null)
    {
        string rawDataDir = !string.IsNullOrWhiteSpace(dataDir) ? dataDir.Trim() : LauncherPaths.DataDir;
        string rawInstallDir = !string.IsNullOrWhiteSpace(installDir) ? installDir.Trim() : rawDataDir;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = (baseDir ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "installdir" => rawInstallDir,
            "localappdata" => localAppData,
            "datadir" => rawDataDir,
            _ => ResolveDataRoot(profile, dataDir),
        };
        if (root.Length == 0)
            return string.Empty;

        string titleId = ResolveTitleId(profile, dataDir);
        string expanded = relativePath
            .Replace("{titleId}", titleId, StringComparison.OrdinalIgnoreCase)
            .Replace("{dataDir}", rawDataDir, StringComparison.OrdinalIgnoreCase)
            .Replace("{installDir}", rawInstallDir, StringComparison.OrdinalIgnoreCase)
            .Replace("{localAppData}", localAppData, StringComparison.OrdinalIgnoreCase);

        if (Path.IsPathFullyQualified(expanded))
            return Path.GetFullPath(expanded);

        return LauncherPaths.TryResolveInside(root, expanded, out string resolved)
            ? resolved
            : Path.GetFullPath(Path.Combine(root, expanded));
    }
}
