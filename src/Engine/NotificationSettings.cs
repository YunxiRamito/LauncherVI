namespace LauncherVI.Engine;

internal sealed class NotificationSettings
{
    public bool Enabled { get; set; } = true;
    public bool Quiet { get; set; }
    public bool AvoidFullscreen { get; set; } = true;
    public bool FullscreenMentions { get; set; } = true;
    public bool PrivateMentions { get; set; }
    public int Volume { get; set; } = 50;
    public bool MessageSound { get; set; } = true;
    public bool MentionSound { get; set; } = true;
    public bool ScoutSound { get; set; } = true;
    // The danmaku stream reads the initial receipt state while the UI can change a switch.
    public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Switches { get; set; } = new();
    internal bool Allows(string id, bool fallback = true) => Enabled && !Quiet &&
        Switches.GetValueOrDefault(id[..id.LastIndexOf('.')], true) && Switches.GetValueOrDefault(id, fallback);
}
