using System.Globalization;

namespace BetterRadio.Quick;

internal static class Hotkeys
{
    public static int Parse(string label)
    {
        string key = label.Trim().ToUpperInvariant();
        if (key.StartsWith('F') && int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int n)
            && n is >= 1 and <= 12) return 0x6F + n;
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]) && Radio.ValidVk(key[0])) return key[0];
        foreach (string prefix in new[] { "NUM ", "NUMPAD", "NUMBERPAD", "NUM", "D", "NUMBER" })
            if (key.Length == prefix.Length + 1 && key.StartsWith(prefix, StringComparison.Ordinal) && char.IsAsciiDigit(key[^1]))
                return prefix is "D" or "NUMBER" ? key[^1] : 0x60 + key[^1] - '0';
        return key switch
        {
            ";" or "OEM1" or "OEMSEMICOLON" => 186,
            "=" or "+" or "OEMPLUS" => 187,
            "," or "OEMCOMMA" => 188,
            "-" or "OEMMINUS" => 189,
            "." or "OEMPERIOD" => 190,
            "/" or "OEM2" or "OEMQUESTION" => 191,
            "[" or "OEM4" or "OEMOPENBRACKETS" => 219,
            "\\" or "OEM5" or "OEMPIPE" => 220,
            "]" or "OEM6" or "OEMCLOSEBRACKETS" => 221,
            "'" or "OEM7" or "OEMQUOTES" => 222,
            _ => 0
        };
    }
}
