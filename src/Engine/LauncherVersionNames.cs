using System.Globalization;

namespace LauncherVI.Engine;

/// <summary>仓库版本名拆出来的日期与当日序号。</summary>
internal readonly record struct LauncherVersionStamp(DateTime Date, int Ordinal);

/// <summary>
/// 仓库索引里的版本名是 <c>&lt;上游日期&gt;_&lt;当日第几次&gt;</c>，例如 <c>20261203_1</c>。
/// 这里只负责把它拆成日期 + 序号（界面再翻成"2026-12-03 第1次构建"），
/// 以及给"按更新时间排序"提供一个可比较的时间。
/// </summary>
internal static class LauncherVersionNames
{
    /// <summary>把 <c>20261203_1</c> 拆成 (2026-12-03, 1)；不符合规律的返回 false。</summary>
    internal static bool TryParse(string? name, out LauncherVersionStamp stamp)
    {
        stamp = default;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        string text = name.Trim();
        int separator = text.LastIndexOf('_');
        if (separator <= 0 || separator == text.Length - 1)
            return false;

        string datePart = text[..separator];
        string ordinalPart = text[(separator + 1)..];
        if (datePart.Length != 8)
            return false;
        if (!DateTime.TryParseExact(datePart, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime date))
            return false;
        if (!int.TryParse(ordinalPart, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal) || ordinal <= 0)
            return false;

        stamp = new LauncherVersionStamp(date, ordinal);
        return true;
    }

    /// <summary>版本名解析不出来时退回目录里的构建时间；都没有就返回 <see cref="DateTime.MinValue"/>。</summary>
    internal static DateTime DateOf(string? versionName, string? builtAt)
    {
        if (TryParse(versionName, out var stamp))
            return stamp.Date;
        return ParseTime(builtAt);
    }

    internal static DateTime ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DateTime.MinValue;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed)
            ? parsed.ToUniversalTime()
            : DateTime.MinValue;
    }

    /// <summary>
    /// 把目录里的自定义版本号（<c>v1.3.1-rc.2</c> / <c>1.3.0</c>）拆成一串可比较的数字。
    /// <para>为什么需要它：版本名 <c>20261209_8</c> 只是"当天第 8 次构建"，补建 AMD / Arc 包时
    /// 序号会被填成比语义版本更靠后的数字（<c>20261209_8</c> 其实是更旧的 1.3.0），只按序号排
    /// 就会出现"旧版本压在 1.3.1 上面"的正序错觉。前缀不是版本号写法（例如 <c>main 35006bc3</c>）
    /// 返回 false，调用方继续拿构建时间兜底。</para>
    /// </summary>
    internal static bool TryParseReleaseLabel(string? label, out long[] digits)
    {
        digits = [];
        if (string.IsNullOrWhiteSpace(label))
            return false;

        string text = label.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
            text = text[1..];
        if (text.Length == 0 || !char.IsAsciiDigit(text[0]))
            return false;

        int index = 0;
        var parts = new List<long>(5);
        while (index < text.Length)
        {
            if (!char.IsAsciiDigit(text[index]))
            {
                index++;
                continue;
            }

            int start = index;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
                index++;
            // 只保留"主版本号里这段数字"：超过 9 位的是 sha 或日期，不是版本号的一部分。
            string group = text[start..index];
            if (group.Length > 9)
                return false;
            if (!long.TryParse(group, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
                return false;
            parts.Add(value);
        }

        // 至少要有三段（X.Y.Z），否则 <c>v2</c> 这种写法会把日期当版本号。
        if (parts.Count < 3)
            return false;

        digits = [.. parts];
        return true;
    }

    /// <summary>
    /// 比较两串版本号数字：逐段比，前缀相同的短串更新（<c>1.3.1</c> 是正式版，比它的 pre-release 新）。
    /// 返回值语义同 <see cref="IComparable"/>：&gt;0 表示左边更新。
    /// </summary>
    internal static int CompareReleaseDigits(long[] left, long[] right)
    {
        int shared = Math.Min(left.Length, right.Length);
        for (int index = 0; index < shared; index++)
        {
            if (left[index] != right[index])
                return left[index] < right[index] ? -1 : 1;
        }
        if (left.Length == right.Length)
            return 0;
        return left.Length < right.Length ? 1 : -1;
    }
}
