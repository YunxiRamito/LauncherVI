namespace LauncherVI.Engine;

internal static partial class LauncherPresets
{
    // Also validate the source catalogue before rendering or forwarding a file from another device.
    // Inputs cannot supply a path, an executable, an arbitrary environment name or command-line arguments.
    internal static bool IsPortablePreset(PresetData data) =>
        Valid(data) && LauncherPortProfiles.FindById(data.EndpointId) is { } profile &&
        data.Settings.All(pair => Schema(profile).TryGetValue(pair.Key, out var field) &&
            field.Target != "cli" && field.Accepts(pair.Value));

    internal static PresetData? CapturePortablePreset()
    {
        if (Capture() is not { } data || LauncherPortProfiles.FindById(data.EndpointId) is not { } profile)
            return null;
        var fields = Schema(profile);
        var result = data with { Settings = data.Settings.Where(p => fields.TryGetValue(p.Key, out var field)
            && field.Target != "cli").ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) };
        return IsPortablePreset(result) ? result : null;
    }
}
