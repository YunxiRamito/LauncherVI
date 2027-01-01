using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class RecommendedGraphics
{
    internal static bool Save(LaunchProfileChanges profiles, Func<LauncherSettings> read, GraphicsPreview preview)
    {
        var plan = new GraphicsTierPlan(0, preview.Changes, preview.Lines, preview.Changes.Count, 0, false);
        var (saved, error) = LauncherGraphicsTier.ApplyPortProfilePlan(profiles, read,
            preview.Profile, preview.Repo, plan, read(), preview.Directory);
        return error is null && saved == preview.Changes.Count;
    }

    internal static async Task<GraphicsPreview?> PreviewAsync(Func<InstalledPort?> selected,
        Func<RepositoryCatalog?> catalog, LauncherSettings settings, ScoutFpsRecommendation advice, bool trial,
        string language, string on, string off, string auto, CancellationToken token)
    {
        if (selected() is not { } port) return null;
        var (repo, build, directory) = (port.Repo, port.Version, port.PortDir);
        var record = catalog()?.Find(repo);
        var version = record?.Versions.FirstOrDefault(v => string.Equals(v.Name, build, StringComparison.OrdinalIgnoreCase));
        if (version is { Retired: true } or { IsLauncherCompatible: false }) return null;
        var stored = new Dictionary<string, string>(settings.PortProfileValuesFor(repo), StringComparer.OrdinalIgnoreCase);
        var result = await Task.Run(() => Read(repo, build, directory, version, record, stored, advice, trial,
            language, on, off, auto), token).WaitAsync(token);
        if (selected() is not { } now || (now.Repo, now.Version, now.PortDir) != (repo, build, directory) ||
            !ReferenceEquals(record, catalog()?.Find(repo))) return null;
        var live = settings.PortProfileValuesFor(repo);
        return live.Count == stored.Count && stored.All(pair => live.TryGetValue(pair.Key, out var value) &&
            value == pair.Value) ? result : null;
    }

    private static GraphicsPreview? Read(string repo, string build, string directory, RepositoryVersion? version,
        RepositoryRecord? record, Dictionary<string, string> stored, ScoutFpsRecommendation advice, bool trial,
        string language, string on, string off, string auto)
    {
        if (!Directory.Exists(directory)) return null;
        var profile = LauncherPortProfiles.ResolveForRepo(repo, version, record, directory);
        if (profile is null) return null;
        var mapped = PortGraphicsAdvice.Map(profile, advice.AvgFps, advice.TargetFps, advice.Resolution,
            advice.ConsoleProfile, advice.RayTracing, advice.Upscaler);
        if (mapped is null) return null;
        // The ordinary editor tolerates unreadable files. A confirmation must not
        // mistake an access failure for defaults and preview an incorrect change.
        PortIniDocument? ini = null;
        if (profile.Storage.SettingsIni is { } spec)
        {
            string path = LauncherPortIniStore.ResolveSettingsIniPath(profile, installDir: directory);
            try { ini = PortIniDocument.Parse(File.ReadAllText(path), spec.Delimiter is { Length: > 0 } d ? d : " = "); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
        var changes = new Dictionary<string, string>();
        var lines = new List<string>();
        string Display(PortProfileOption option, string raw) => LauncherPortProfiles.IsBooleanKind(option.Kind)
            ? (LauncherPortProfiles.IsTruthy(raw) ? on : off)
            : option.Choices.FirstOrDefault(c => c.Value == raw)?.Label(language) ??
                (raw.Length == 0 ? auto : raw);

        var diff = mapped.Changes(profile, stored, ini,
            (option, value) => !trial || LaunchTrial.CanApply(profile, option, value));
        foreach (var (option, before, proposed) in diff)
        {
            lines.Add($"{option.Label(language)}    {Display(option, before)} → {Display(option, proposed)}");
            changes.Add(option.Key, proposed);
        }
        return new(repo, build, directory, profile, changes, lines);
    }
}
