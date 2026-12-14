using System.Runtime.InteropServices;
using System.Text.Json;
using LauncherVI.Engine;
using Action = LauncherVI.Engine.LauncherCrashContext.Action;

string root = Path.Combine(AppContext.BaseDirectory, "synthetic-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    LauncherCrashContext.StartWindow();
    for (int i = 0; i < 20; ++i) LauncherCrashContext.Record(Action.Focus, "TextBox");
    LauncherCrashContext.Record(Action.Settings, "ConnectionButton");
    LauncherCrashContext.Record(Action.Tap, @"D:\private\name@example.com");
    var exception = new COMException("Synthetic", unchecked((int)0x80070490));
    var log = Path.Combine(root, "test.log");
    File.WriteAllText(log, new string('a', 30000));
    var file = LauncherCrashReporter.WriteCrashReceipt("0.3.6.0", "xaml", exception,
        queueDirectory: root, launcherLogPath: log) ?? throw new Exception("Missing receipt");
    byte[] data = File.ReadAllBytes(file);
    using var json = JsonDocument.Parse(data);
    string tail = json.RootElement.GetProperty("logTail").GetString()!;
    void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }
    Check(data.Length <= 32768, "payload bound");
    Check(tail.Contains("hr=0x80070490 stack=absent uiThread=True"), "stackless COM failure");
    Check(tail.Contains("Settings/ConnectionButton") && tail.Contains("Tap/Other"), "recent UI actions");
    Check(tail.Split("Focus/TextBox").Length == 11, "12 entry ring");
    Check(!tail.Contains(@"\private\"), "no custom path");
    Check(!tail.Contains("name@example") && !tail.Contains(@"D:\"), "unknown controls discarded");
    Check(json.RootElement.GetProperty("stackTrace").GetString() == exception.ToString(), "stable stack");
    Check(Task.Run(() => LauncherCrashContext.Describe(null)).Result.Contains("uiThread=False"), "background thread");
}
finally
{
    Directory.Delete(root, true);
}

namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        public static string CrashQueueDir => throw new InvalidOperationException();
        public static string LogFile => throw new InvalidOperationException();
        public static string DataDir => AppContext.BaseDirectory;
    }
    internal static class LauncherLog { public static void Write(string area, string message) { } }
}
