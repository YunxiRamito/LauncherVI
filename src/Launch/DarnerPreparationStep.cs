using System.Globalization;

namespace LauncherVI;

// The native window forwards "step 1 1 <stage> <done> <work> [<made> <missing>]".
// Only the last pair counts pipelines. The first pair measures compilation cost.
internal readonly record struct DarnerPreparationStep(bool Pipeline, long Done, long Work, int Current, int Total)
{
    internal static DarnerPreparationStep? Parse(string line)
    {
        if (line.Length > 160 || !line.StartsWith("step 1 1 ", StringComparison.Ordinal)) return null;
        string[] fields = line.Split(' ');
        if (fields.Length is not (6 or 8) || fields[3] is not ("native.step.programs" or "preload.step.build"))
            return null;
        if (!long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long done) ||
            !long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out long work) || done > work)
            return null;
        bool pipeline = fields[3] == "preload.step.build";
        if (!pipeline)
            return fields.Length == 6 && work <= int.MaxValue ? new(false, done, work, (int)done, (int)work) : null;
        if (fields.Length == 6) return new(true, done, work, 0, 0);
        return int.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out int made) &&
            int.TryParse(fields[7], NumberStyles.None, CultureInfo.InvariantCulture, out int missing) && made <= missing
            ? new(true, done, work, made, missing) : null;
    }
}
