using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

int count = 0;
void Check(bool pass, string description)
{
    if (!pass) throw new Exception(description);
    ++count;
}
void Reject(Action action)
{
    try { action(); }
    catch (Exception e) when (e is InvalidDataException or JsonException or FormatException or IOException)
    {
        ++count;
        return;
    }
    throw new Exception("Unexpectedly accepted input");
}

// The preview assumes fresh defaults. Never replace a sibling suite's settings or export.
var run = Directory.CreateDirectory(Path.Combine(LauncherPaths.DataDir, $"transfer-{Guid.NewGuid():N}"));
Environment.SetEnvironmentVariable("GTAVI_TMP", run.FullName);
var current = LauncherSettingsStore.Current;
current.GameDir = "PRIVATE";
var installed = LauncherRepositoryInstall.Verified = new() { Repo = "PRIVATE/Repo", Version = "PRIVATE" };
current.Installed[installed.Repo] = new InstalledPort { Repo = installed.Repo, Version = installed.Version, PortDir = "PRIVATE" };
current.Params.ExtraArgs.Add("PRIVATE");
current.Ui.CustomRepositoryEnvironment.Add("API_TOKEN", "PRIVATE");
current.Params.OverrideGameSettings = true;
current.Ui.LaunchProfiles[installed.Repo] = new() { ["fps"] = "1000", ["framegen"] = "3" };
Check(LauncherSettingsStore.Save(current), "initial save");
string dir = LauncherPaths.DataDir;
var settings = PortableConfiguration.Capture(current, PortableConfiguration.Preferences);
foreach (var source in new[] { settings, PortableConfiguration.Capture(current, PortableConfiguration.Graphics) })
{
    var bytes = source.Encode();
    var text = Encoding.UTF8.GetString(bytes);
    Check(!text.Contains("PRIVATE") && !text.Contains("OverrideGameSettings") && !text.Contains("API_TOKEN"), "privacy");
    Check(bytes.SequenceEqual(PortableConfiguration.Decode(bytes).Encode()), "file roundtrip");
    string code = source.ShareCode();
    Check(bytes.SequenceEqual(PortableConfiguration.ParseCode(code).Encode()), "code roundtrip");
    Reject(() => PortableConfiguration.ParseCode(code[..^5]));
    Reject(() => PortableConfiguration.ParseCode(code + "AAAA"));
    Reject(() => PortableConfiguration.ParseCode("LVI2-" + code[5..]));
    Reject(() => PortableConfiguration.Decode(Encoding.UTF8.GetBytes(text.Replace("{\"format\":", "{\"unexpected\":true,\"format\":"))));
    Reject(() => PortableConfiguration.Decode(Encoding.UTF8.GetBytes(text.Replace("{\"format\":", "{\"format\":1,\"format\":"))));
    Reject(() => PortableConfiguration.Decode(Encoding.UTF8.GetBytes(text.Replace("\"values\":{", "\"values\":{\"extraArgs\":\"--run\","))));
    Reject(() => PortableConfiguration.Decode(Encoding.UTF8.GetBytes(text.Replace("\"repository\":\"\"", "\"repository\":\"PRIVATE\""))));
    var invalid = PortableConfiguration.Decode(bytes);
    foreach (var (key, value) in source.Values)
    {
        invalid.Values[key] = "../private";
        Reject(() => invalid.Encode());
        invalid.Values[key] = value;
    }
}
Reject(() => PortableConfiguration.Decode(new byte[130 * 1024]));
var other = PortableConfiguration.Decode(settings.Encode());
other.Values["volume"] = "101";
Reject(() => other.Encode());
other.Values["volume"] = "45";
var file = Path.Combine(dir, "launcher.lviconfig");
settings.Publish(file, null);
Reject(() => other.Publish(file, null));
byte[] expected = PortableConfiguration.ReadFile(file);
using (var lease = File.Open(file + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None))
    Reject(() => other.Publish(file, expected));
File.Delete(file + ".lock");
Check(PortableConfiguration.ReadFile(file).SequenceEqual(expected), "busy destination preserved");
other.Publish(file, expected);
Check(!File.Exists(file + ".lock"), "publication releases destination");
Reject(() => settings.Publish(file, expected));
Check(PortableConfiguration.ReadFile(file).SequenceEqual(other.Encode()), "stale sync preserved");
Reject(() => other.Publish(Path.Combine(dir, "settings.json"), null));
Reject(() => other.Publish("invalid.lviconfig", null));
Reject(() => PortableConfiguration.ReadFile("invalid.lviconfig"));
current.Notifications.Volume = 44;
Check(!other.TryApply(settings, () => LauncherSettingsStore.Current, LauncherSettingsStore.TryCommit) && current.Notifications.Volume == 44, "stale preview rejected");
current.Notifications.Volume = 50;
LauncherPaths.DenyDirectory = true;
Check(!other.TryApply(settings, () => LauncherSettingsStore.Current, LauncherSettingsStore.TryCommit) && current.Notifications.Volume == 50, "failed write is not published");
LauncherPaths.DenyDirectory = false;
var saved = File.ReadAllText(LauncherPaths.SettingsFile);
LauncherPaths.Denied = true;
Check(!other.TryApply(settings, () => LauncherSettingsStore.Current, LauncherSettingsStore.TryCommit) && File.ReadAllText(LauncherPaths.SettingsFile) == saved, "file access denied");
LauncherPaths.Denied = false;
LauncherPaths.BeforeReplace = () => throw new IOException("interrupted commit");
Check(!other.TryApply(settings, () => LauncherSettingsStore.Current, LauncherSettingsStore.TryCommit) && current.Notifications.Volume == 50 &&
    File.ReadAllText(LauncherPaths.SettingsFile) == saved, "interrupted atomic save leaves settings intact");
LauncherPaths.BeforeReplace = null;
Check(other.TryApply(settings, () => LauncherSettingsStore.Current, LauncherSettingsStore.TryCommit) && current.Notifications.Volume == 45, "only selected settings published");
Check(current.Params.OverrideGameSettings && current.Params.ExtraArgs.Single() == "PRIVATE", "kept local overrides");
var graphics = PortableConfiguration.Capture(current, PortableConfiguration.Graphics);
var changed = PortableConfiguration.Decode(graphics.Encode());
changed.Values["fps"] = "60";
foreach (var unsupported in new[] { "1", "5", "6" })
{
    changed.Values["framegen"] = unsupported;
    Reject(() => changed.Encode());
}
changed.Values["framegen"] = "2";
Check(changed.TryApply(graphics, () => LauncherSettingsStore.Current, LauncherSettingsStore.TryCommit) && current.Params.Fps == 60 && current.Notifications.Volume == 45, "graphics applied");
Check(current.Params.FramegenReady && current.Params.Framegen == 2, "frame generation enabled consistently");
Check(current.Ui.LaunchProfiles[installed.Repo]["fps"] == "60" &&
      current.Ui.LaunchProfiles[installed.Repo]["framegen"] == "3" &&
      LauncherSettingsStore.Load(false).Ui.LaunchProfiles[installed.Repo]["fps"] == "60", "only following fields updated");
Check(graphics.TryApply(changed, () => LauncherSettingsStore.Current, LauncherSettingsStore.TryCommit) && !current.Params.FramegenReady, "frame generation disabled consistently");
Check(!other.TryApply(graphics, () => LauncherSettingsStore.Current, LauncherSettingsStore.TryCommit), "mixed scopes rejected");
Check(LauncherSettingsStore.Load(false).Installed[installed.Repo].Version == installed.Version,
    "local installation preserved");
Check(PortableConfiguration.IsLocalRevisionCurrent(LauncherSettingsStore.Load(false).DiskRevision, LauncherSettingsStore.Current), "local revision matches disk");
File.AppendAllText(LauncherPaths.SettingsFile, "\n");
Check(!PortableConfiguration.IsLocalRevisionCurrent(LauncherSettingsStore.Load(false).DiskRevision, LauncherSettingsStore.Current), "another instance saved before sync");
Console.WriteLine($"Passed {count} transfer checks");

namespace LauncherVI.Engine
{
    // These checks exercise the general preferences document. The game catalogue is absent in this test.
    internal static class LauncherPresets
    {
        internal static bool IsPortablePreset(PresetData data) => false;
    }
}
