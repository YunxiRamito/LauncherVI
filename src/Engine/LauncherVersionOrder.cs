using System.Globalization;

namespace LauncherVI.Engine;

/// <summary>
/// 版本列表的排序口径：**目录里的自定义版本号优先**，构建时间兜底，版本名最后。
///
/// <para>为什么不是「按版本名序号倒序」：版本名 <c>20261209_8</c> 只是"当天第 8 次构建"。
/// 补建 AMD / Arc 包时序号被填得比语义版本更靠后，于是 <c>20261209_8</c>（其实是旧的 1.3.0）
/// 会压在新发布的 1.3.1 上面，玩家看到的是"越往下越新"的正序错觉。NVIDIA 那条线序号和
/// 发布时间刚好一致，所以只有 AMD / Intel 看起来是正序。</para>
/// </summary>
internal static class LauncherVersionOrder
{
    /// <summary>新的排前面：给 <see cref="Enumerable.OrderBy{TSource,TKey}(IEnumerable{TSource}, Func{TSource,TKey}, IComparer{TKey})"/> 用。</summary>
    internal static readonly IComparer<RepositoryVersion> NewestFirst = Comparer<RepositoryVersion>.Create(CompareNewestFirst);

    /// <summary>按同一口径排好的一份新列表。</summary>
    internal static List<RepositoryVersion> Sort(IEnumerable<RepositoryVersion> versions)
    {
        var list = versions.ToList();
        list.Sort(CompareNewestFirst);
        return list;
    }

    /// <summary>负数表示 <paramref name="left"/> 排在 <paramref name="right"/> 前面（更新）。</summary>
    internal static int CompareNewestFirst(RepositoryVersion? left, RepositoryVersion? right)
    {
        if (ReferenceEquals(left, right))
            return 0;
        if (left is null)
            return 1;
        if (right is null)
            return -1;

        bool leftLabelled = LauncherVersionNames.TryParseReleaseLabel(left.DisplayName, out long[] leftDigits);
        bool rightLabelled = LauncherVersionNames.TryParseReleaseLabel(right.DisplayName, out long[] rightDigits);
        if (leftLabelled && rightLabelled)
        {
            int byLabel = LauncherVersionNames.CompareReleaseDigits(leftDigits, rightDigits);
            if (byLabel != 0)
                return -byLabel;
        }

        int byTime = LauncherVersionNames.ParseTime(right.BuiltAt)
            .CompareTo(LauncherVersionNames.ParseTime(left.BuiltAt));
        if (byTime != 0)
            return byTime;

        // 同一时刻的两条（补建常见）按版本名序号兜底，免得每次重排顺序都在跳。
        LauncherVersionNames.TryParse(left.Name, out LauncherVersionStamp leftStamp);
        LauncherVersionNames.TryParse(right.Name, out LauncherVersionStamp rightStamp);
        int byDate = rightStamp.Date.CompareTo(leftStamp.Date);
        return byDate != 0 ? byDate : rightStamp.Ordinal.CompareTo(leftStamp.Ordinal);
    }
}
