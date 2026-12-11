using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// 端口键鼠与键位配置文件（<c>bindings.ini</c> / <c>controls.ini</c> / <c>bindings.txt</c>）的
/// 无损解析与原子写回文档模型。基于 <see cref="PortIniDocument"/> 保留用户注释与未知键，
/// 支持 VODKA / Larp-D 的 <c>= none</c> 显式解绑语义与多键逗号列表（如 <c>Q, Mouse5</c>）。
/// </summary>
internal sealed class ControlsIniDocument
{
    private readonly HashSet<string> _writeNoneKeys;
    private readonly string _unboundToken;

    internal string FilePath { get; }
    internal PortIniDocument BackingIni { get; }
    internal string KeysSection { get; }

    internal ControlsIniDocument(string filePath, PortIniDocument backingIni, string keysSection = "",
        IEnumerable<string>? writeNoneKeys = null, string unboundToken = "none")
    {
        FilePath = filePath ?? string.Empty;
        BackingIni = backingIni;
        KeysSection = (keysSection ?? string.Empty).Trim();
        _writeNoneKeys = writeNoneKeys is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(writeNoneKeys.Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.OrdinalIgnoreCase);
        _unboundToken = (unboundToken ?? string.Empty).Trim();
    }

    internal string? GetSetting(string key, string section = "") =>
        BackingIni.Get(section, key);

    internal bool SetSetting(string key, string? value, string section = "", string? defaultValue = null,
        bool elideDefault = false) =>
        BackingIni.SetOrElide(section, key, value, defaultValue ?? string.Empty, elideDefault);

    internal string? GetBinding(string actionKey, string? section = null)
    {
        string targetSection = section is null ? KeysSection : section.Trim();
        string? raw = BackingIni.Get(targetSection, actionKey);
        return raw is null ? null : LauncherControlsIni.NormalizeToken(raw);
    }

    internal bool SetBinding(string actionKey, string? keyToken, string? section = null)
    {
        string normalized = LauncherControlsIni.NormalizeToken(keyToken);
        if (normalized.Length == 0)
            return ClearBinding(actionKey, section);
        string targetSection = section is null ? KeysSection : section.Trim();
        return BackingIni.Set(targetSection, actionKey, normalized);
    }

    internal bool ClearBinding(string actionKey, string? section = null)
    {
        string targetSection = section is null ? KeysSection : section.Trim();
        if (_unboundToken.Length > 0 && _writeNoneKeys.Contains(actionKey))
            return BackingIni.Set(targetSection, actionKey, _unboundToken);
        return BackingIni.Remove(targetSection, actionKey);
    }

    internal bool ResetBinding(string actionKey, string? defaultToken = null, string? section = null)
    {
        if (string.IsNullOrWhiteSpace(defaultToken))
            return ClearBinding(actionKey, section);
        return SetBinding(actionKey, defaultToken, section);
    }

    internal int ResetAll(PortKeybindSchema? schema = null)
    {
        int changed = 0;
        if (schema is not null)
        {
            foreach (PortProfileOption setting in schema.Settings)
            {
                if (BackingIni.Remove(setting.Section, setting.TargetKey))
                    changed += 1;
            }
            foreach (PortKeybindGroup group in schema.Groups)
            {
                foreach (PortKeybindAction action in group.Actions)
                {
                    string section = action.Section.Length > 0 ? action.Section : KeysSection;
                    if (BackingIni.Remove(section, action.Key))
                        changed += 1;
                }
            }
        }
        else
        {
            foreach (string key in BackingIni.GetSection(KeysSection).Keys.ToArray())
            {
                if (BackingIni.Remove(KeysSection, key))
                    changed += 1;
            }
        }
        return changed;
    }

    internal IReadOnlyDictionary<string, string> AllBindings()
    {
        var raw = BackingIni.GetSection(KeysSection);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in raw)
        {
            string normalized = LauncherControlsIni.NormalizeToken(value);
            if (normalized.Length > 0)
                result[key] = normalized;
        }
        return result;
    }

    internal string Serialize() => BackingIni.Serialize();

    internal void SaveAtomic(string? filePath = null)
    {
        string target = !string.IsNullOrWhiteSpace(filePath) ? filePath : FilePath;
        BackingIni.SaveAtomic(target);
    }

    internal bool TrySaveAtomic(out string error, string? filePath = null)
    {
        string target = !string.IsNullOrWhiteSpace(filePath) ? filePath : FilePath;
        return BackingIni.TrySaveAtomic(target, out error);
    }
}

/// <summary>
/// <c>bindings.ini</c> / <c>controls.ini</c> / <c>bindings.txt</c> 加载、保存与按键标识互转。
/// 按键名与 VODKA / Larp <c>bindings.rs</c> 完全对齐：
/// <c>A..Z</c>、<c>0..9</c>、<c>F1..F12</c>、<c>Num0..Num9</c>、<c>Mouse1..Mouse5</c>、
/// <c>WheelUp</c>/<c>WheelDown</c>、<c>Esc</c>、<c>Space</c>、命名键与 <c>0xNN</c> 十六进制 VK。
/// </summary>
internal static class LauncherControlsIni
{
    private static readonly Dictionary<int, string> VkToToken = new()
    {
        [0x08] = "Backspace",
        [0x09] = "Tab",
        [0x0D] = "Enter",
        [0x10] = "Shift",
        [0x11] = "Ctrl",
        [0x12] = "Alt",
        [0x14] = "CapsLock",
        [0x1B] = "Esc",
        [0x20] = "Space",
        [0x21] = "PageUp",
        [0x22] = "PageDown",
        [0x23] = "End",
        [0x24] = "Home",
        [0x25] = "Left",
        [0x26] = "Up",
        [0x27] = "Right",
        [0x28] = "Down",
        [0x2D] = "Insert",
        [0x2E] = "Delete",
        [0x60] = "Num0",
        [0x61] = "Num1",
        [0x62] = "Num2",
        [0x63] = "Num3",
        [0x64] = "Num4",
        [0x65] = "Num5",
        [0x66] = "Num6",
        [0x67] = "Num7",
        [0x68] = "Num8",
        [0x69] = "Num9",
        [0xA0] = "LShift",
        [0xA1] = "RShift",
        [0xA2] = "LCtrl",
        [0xA3] = "RCtrl",
        [0xA4] = "LAlt",
        [0xA5] = "RAlt",
    };

    private static readonly Dictionary<string, string> HexVkDisplay = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0xBA"] = ";",
        ["0xBB"] = "=",
        ["0xBC"] = ",",
        ["0xBD"] = "-",
        ["0xBE"] = ".",
        ["0xBF"] = "/",
        ["0xC0"] = "`",
        ["0xDB"] = "[",
        ["0xDC"] = "\\",
        ["0xDD"] = "]",
        ["0xDE"] = "'",
        ["0x6A"] = "Num *",
        ["0x6B"] = "Num +",
        ["0x6D"] = "Num -",
        ["0x6E"] = "Num .",
        ["0x6F"] = "Num /",
    };

    private static readonly Dictionary<string, string> MouseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["left"] = "Mouse1",
        ["lmb"] = "Mouse1",
        ["mouseleft"] = "Mouse1",
        ["mouse1"] = "Mouse1",
        ["right"] = "Mouse2",
        ["rmb"] = "Mouse2",
        ["mouseright"] = "Mouse2",
        ["mouse2"] = "Mouse2",
        ["middle"] = "Mouse3",
        ["mmb"] = "Mouse3",
        ["mousemiddle"] = "Mouse3",
        ["mouse3"] = "Mouse3",
        ["x1"] = "Mouse4",
        ["xbutton1"] = "Mouse4",
        ["mb4"] = "Mouse4",
        ["mouse4"] = "Mouse4",
        ["x2"] = "Mouse5",
        ["xbutton2"] = "Mouse5",
        ["mb5"] = "Mouse5",
        ["mouse5"] = "Mouse5",
        ["wheel_up"] = "WheelUp",
        ["wheelup"] = "WheelUp",
        ["scrollup"] = "WheelUp",
        ["wheel_down"] = "WheelDown",
        ["wheeldown"] = "WheelDown",
        ["scrolldown"] = "WheelDown",
    };

    internal static ControlsIniDocument Load(PortLaunchProfile profile, string? dataDir = null,
        string? installDir = null)
    {
        string path = LauncherPortIniStore.ResolveControlsIniPath(profile, dataDir, installDir);
        PortIniStorageSpec? spec = profile.Storage.ControlsIni;
        string keysSection = spec?.KeysSection ?? string.Empty;
        string delimiter = spec?.Delimiter is { Length: > 0 } d ? d : " = ";
        string unboundToken = spec?.UnboundToken ?? "none";
        IEnumerable<string>? writeNoneKeys = profile.KeybindSchema?.Groups
            .SelectMany(g => g.Actions)
            .Where(a => a.WriteNoneWhenEmpty)
            .Select(a => a.Key);
        return new ControlsIniDocument(path, PortIniDocument.Load(path, delimiter), keysSection, writeNoneKeys, unboundToken);
    }

    internal static ControlsIniDocument LoadFile(string filePath, string keysSection = "",
        string defaultDelimiter = " = ", IEnumerable<string>? writeNoneKeys = null, string unboundToken = "none") =>
        new(filePath, PortIniDocument.Load(filePath, defaultDelimiter), keysSection, writeNoneKeys, unboundToken);

    internal static ControlsIniDocument Parse(string content, string keysSection = "",
        string defaultDelimiter = " = ", IEnumerable<string>? writeNoneKeys = null, string unboundToken = "none") =>
        new(string.Empty, PortIniDocument.Parse(content, defaultDelimiter), keysSection, writeNoneKeys, unboundToken);

    internal static bool Save(PortLaunchProfile profile, ControlsIniDocument document, out string error,
        string? dataDir = null, string? installDir = null)
    {
        string path = LauncherPortIniStore.ResolveControlsIniPath(profile, dataDir, installDir);
        return document.TrySaveAtomic(out error, path);
    }

    internal static string? TokenFromVirtualKey(int virtualKey, bool isExtended = false)
    {
        if (virtualKey is >= 0x41 and <= 0x5A)
            return ((char)virtualKey).ToString();
        if (virtualKey is >= 0x30 and <= 0x39)
            return ((char)virtualKey).ToString();
        if (virtualKey is >= 0x70 and <= 0x7B)
            return $"F{virtualKey - 0x6F}";

        if (virtualKey == 0x10)
            return isExtended ? "RShift" : "LShift";
        if (virtualKey == 0x11)
            return isExtended ? "RCtrl" : "LCtrl";
        if (virtualKey == 0x12)
            return isExtended ? "RAlt" : "LAlt";

        if (VkToToken.TryGetValue(virtualKey, out string? token))
            return token;

        if (virtualKey is >= 0x01 and <= 0xFE)
            return $"0x{virtualKey:X2}";

        return null;
    }

    internal static string? TokenFromMouseButton(string? button)
    {
        string key = (button ?? string.Empty).Trim();
        if (key.Length == 0)
            return null;
        return MouseTokens.TryGetValue(key, out string? token) ? token : null;
    }

    internal static string NormalizeToken(string? raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return string.Empty;
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("unbound", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }
        return trimmed;
    }

    internal static string DisplayToken(string? token, string locale)
    {
        string normalized = NormalizeToken(token);
        if (normalized.Length == 0)
        {
            return locale switch
            {
                "en" => "Unbound",
                "ja" => "未設定",
                "zh-Hant" => "未綁定",
                _ => "未绑定",
            };
        }

        if (normalized.Contains(',', StringComparison.Ordinal))
        {
            var parts = normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => DisplaySingleToken(part, locale));
            return string.Join(", ", parts);
        }

        return DisplaySingleToken(normalized, locale);
    }

    private static string DisplaySingleToken(string token, string locale)
    {
        if (HexVkDisplay.TryGetValue(token, out string? friendlyHex))
            return friendlyHex;

        return token.ToLowerInvariant() switch
        {
            "lmb" or "mouse_left" or "mouse1" => locale switch
            {
                "en" => "LMB",
                "ja" => "左クリック",
                "zh-Hant" => "滑鼠左鍵",
                _ => "鼠标左键",
            },
            "rmb" or "mouse_right" or "mouse2" => locale switch
            {
                "en" => "RMB",
                "ja" => "右クリック",
                "zh-Hant" => "滑鼠右鍵",
                _ => "鼠标右键",
            },
            "mmb" or "mouse_middle" or "mouse3" => locale switch
            {
                "en" => "MMB",
                "ja" => "中クリック",
                "zh-Hant" => "滑鼠中鍵",
                _ => "鼠标中键",
            },
            "mouse4" or "mouse_x1" or "x1" or "mb4" => locale switch
            {
                "en" => "Mouse 4",
                "ja" => "マウス4",
                "zh-Hant" => "側鍵 4",
                _ => "侧键 4",
            },
            "mouse5" or "mouse_x2" or "x2" or "mb5" => locale switch
            {
                "en" => "Mouse 5",
                "ja" => "マウス5",
                "zh-Hant" => "側鍵 5",
                _ => "侧键 5",
            },
            "wheelup" or "wheel_up" => locale switch
            {
                "en" => "Wheel Up",
                "ja" => "ホイール上",
                "zh-Hant" => "滾輪向上",
                _ => "滚轮向上",
            },
            "wheeldown" or "wheel_down" => locale switch
            {
                "en" => "Wheel Down",
                "ja" => "ホイール下",
                "zh-Hant" => "滾輪向下",
                _ => "滚轮向下",
            },
            "space" => locale switch
            {
                "en" => "Space",
                "ja" => "スペース",
                "zh-Hant" => "空白鍵",
                _ => "空格",
            },
            "esc" or "escape" => "Esc",
            _ => token,
        };
    }
}
