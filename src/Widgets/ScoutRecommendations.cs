namespace LauncherVI;

// The public GPU summary reports run counts, not unique devices per GPU. Keep the
// normalized rate for ordering only. The displayed median always comes from that
// exact model, never from the repository-wide sample or a similarly named GPU.
internal static class ScoutRecommendations
{
    internal sealed record Evidence(string Repo, double? Local, int Samples, double? Median,
        double? Reference, double? Low, int Outcomes, double? CrashRate);

    internal static bool SameGpu(string left, string right)
    {
        // Preserve mobile/desktop, Ti/Super, memory sizes and every model digit.
        static string Key(string value) => string.Concat(value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.ToUpperInvariant() is not ("NVIDIA" or "GEFORCE" or "AMD" or "RADEON" or "INTEL" or "GPU")));
        string key = Key(left);
        return key.Any(char.IsAsciiDigit) && key.Equals(Key(right), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool Valid(double? fps) => fps is > 0 and <= 400;

    internal static Evidence[] Rank(IEnumerable<Evidence> rows)
    {
        var pool = rows.Where(row => Valid(row.Local) || (row.Samples >= 3 && Valid(row.Median)))
            .DistinctBy(row => row.Repo, StringComparer.OrdinalIgnoreCase).ToArray();
        // Only compare like for like. No modelled numbers compete against real
        // measurements. Prefer personal history, then the larger sample cohort.
        bool normalized = pool.Count(row => !Valid(row.Local) && Valid(row.Reference)) >= 2;
        return pool.OrderByDescending(row => Valid(row.Local))
            .ThenByDescending(row => Valid(row.Local) || row.Samples >= 10)
            .ThenByDescending(row => !normalized || Valid(row.Local) || Valid(row.Reference))
            .ThenByDescending(row => Valid(row.Local) ? row.Local :
                normalized && Valid(row.Reference) ? row.Reference : row.Median)
            .ThenByDescending(row => row.Samples)
            .ThenBy(row => row.Repo, StringComparer.OrdinalIgnoreCase)
            .Take(3).ToArray();
    }
}
