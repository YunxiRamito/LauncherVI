using System.Text.Json.Serialization;

namespace LauncherVI;

/// <summary>Declarative skin metadata. All paths name validated resources inside the installed pack.</summary>
internal sealed partial class LauncherSkin
{
    [JsonPropertyName("layoutVersion")] public int LayoutVersion { get; init; } = 1;
    [JsonPropertyName("layouts")] public Dictionary<string, string> Layouts { get; init; } = new();
    [JsonPropertyName("styles")] public List<string> Styles { get; init; } = new();
    [JsonPropertyName("backgrounds")] public Dictionary<string, string> Backgrounds { get; init; } = new();
    [JsonPropertyName("imageAspectRatio")] public double? ImageAspectRatio { get; init; }
    [JsonPropertyName("launcherIcon")] public string? LauncherIcon { get; init; }
    [JsonPropertyName("assets")] public List<string> Assets { get; init; } = new();
    [JsonPropertyName("appearance")] public LauncherSkinAppearance Appearance { get; init; } = new();
    [JsonPropertyName("animations")] public Dictionary<string, string> Animations { get; init; } = new();
    [JsonPropertyName("sounds")] public Dictionary<string, string> Sounds { get; init; } = new();
}

internal sealed class LauncherSkinAppearance
{
    [JsonPropertyName("windowStyle")] public string WindowStyle { get; init; } = "user";
    [JsonPropertyName("cornerRadius")] public double? CornerRadius { get; init; }
    [JsonPropertyName("homeLayout")] public string HomeLayout { get; init; } = "native";
    [JsonPropertyName("settingsLayout")] public string SettingsLayout { get; init; } = "native";
    [JsonPropertyName("widgetStyle")] public string WidgetStyle { get; init; } = "native";
    [JsonPropertyName("material")] public string Material { get; init; } = "native";
    [JsonPropertyName("mode")] public string Mode { get; init; } = "user";
    [JsonPropertyName("light")] public LauncherSkinColors? Light { get; init; }
    [JsonPropertyName("dark")] public LauncherSkinColors? Dark { get; init; }

    [JsonIgnore] internal bool SupportsDualMode =>
        Mode == "user" && Light is { IsValid: true } && Dark is { IsValid: true };
}

internal sealed class LauncherSkinColors
{
    [JsonPropertyName("accent")] public string? Accent { get; init; }
    [JsonPropertyName("background")] public string? Background { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }

    [JsonIgnore] internal bool IsValid =>
        (Accent != null || Background != null || Text != null) &&
        (Accent == null || IsRgbHexColor(Accent)) &&
        (Background == null || IsRgbHexColor(Background)) &&
        (Text == null || IsRgbHexColor(Text));

    internal static bool IsRgbHexColor(string value) =>
        value.Length == 7 && value[0] == '#' && value.Skip(1).All(char.IsAsciiHexDigit);
}
