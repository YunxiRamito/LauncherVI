using System.Text.RegularExpressions;

namespace LauncherVI.Updates;

internal static class UpdateVersion
{
    private static readonly Regex Pattern = new(@"\A(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\z", RegexOptions.CultureInvariant);

    internal static bool IsValid(string value) => value is { Length: <= 43 } && Pattern.IsMatch(value)
        && value.Split('.').All(part => int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _));

    internal static int Compare(string first, string second)
    {
        if (!IsValid(first) || !IsValid(second)) throw new ArgumentException("Versions must contain exactly four Int32 components.");
        int[] left = first.Split('.').Select(int.Parse).ToArray();
        int[] right = second.Split('.').Select(int.Parse).ToArray();
        for (int i = 0; i < 4; i++)
        {
            int result = left[i].CompareTo(right[i]);
            if (result != 0) return result;
        }
        return 0;
    }

    internal static string MapReleaseLabel(string value)
    {
        // 正式版：只写 X.Y.Z，四段版本就是 X.Y.Z.0（第四段 0 留给正式版）。
        Match plain = Regex.Match(value, @"\A(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\z",
            RegexOptions.CultureInvariant);
        if (plain.Success)
        {
            return $"{int.Parse(plain.Groups[1].Value)}.{int.Parse(plain.Groups[2].Value)}.{int.Parse(plain.Groups[3].Value)}.0";
        }

        Match match = Regex.Match(value, @"\A(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})-(alpha|rc)(?:\.([0-9]{1,9}))?\z", RegexOptions.CultureInvariant);
        if (!match.Success) throw new ArgumentException("Expected a release label such as 0.2.3.", nameof(value));
        int major = int.Parse(match.Groups[1].Value), minor = int.Parse(match.Groups[2].Value), patch = int.Parse(match.Groups[3].Value);
        // 旧标签（alpha / rc，已停用）第四段取预发布序号：0.2.0-alpha.1 ⇔ 0.2.0.1。
        // 保留这条是为了让老清单、老 release 仍然可比，新版本一律不带后缀。
        int ordinal = match.Groups[5].Success ? int.Parse(match.Groups[5].Value) : 1;
        if (ordinal == 0) ordinal = 1;
        return $"{major}.{minor}.{patch}.{ordinal}";
    }

    /// <summary>
    /// 清单里的 version 既可能是四段内部版本（0.1.1.0），也可能是发布标签（0.1.0-alpha.1，
    /// tools/build-installer.ps1 就是这么写清单的）。统一换成四段版本再比较；
    /// 两种写法都不成立时才报错。
    /// </summary>
    internal static string Comparable(string value) => IsValid(value) ? value : MapReleaseLabel(value);
}
