using LauncherVI.Plugins;

sealed class BadgeTestSettings : IPluginSettings
{
    public string Saved { get; set; } = "{}";
    private Dictionary<string, bool>? _flags;
    private Dictionary<string, bool> Flags => _flags ??=
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, bool>>(Saved)!;
    public bool GetFlag(string key, bool defaultValue = false) => Flags.GetValueOrDefault(key, defaultValue);
    public void SetFlag(string key, bool value) => Flags[key] = value;
    public void Save() => Saved = System.Text.Json.JsonSerializer.Serialize(Flags);
    public string Get(string key, string defaultValue = "") => throw new NotSupportedException();
    public double GetNumber(string key, double defaultValue = 0) => throw new NotSupportedException();
    public void Set(string key, string value) => throw new NotSupportedException();
    public void SetNumber(string key, double value) => throw new NotSupportedException();
}
