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
    var denied = new HttpRequestException("https://private.invalid/secret?token=secret", null, System.Net.HttpStatusCode.Forbidden);
    var failure = LauncherFailureReport.Create("deploy-download", @"D:\private\name@example.com", denied,
        null, "owner/port", "Network", 2.75, "v1.2")!;
    Check(failure.Source == "deploy-failure" && failure.Message.Contains("reason=authorization")
        && failure.Message.Contains("http=403") && failure.Message.Contains("elapsedMs=2750"), "deployment fields");
    Check(failure.ShouldQueue(0) && !failure.ShouldQueue(59999) && failure.ShouldQueue(60000), "duplicate suppression");
    var receipt = failure.Write("0.3.6.0", Path.Combine(root, "operations"), "zh-CN")!;
    var raw = File.ReadAllText(receipt);
    Check(!raw.Contains("private.invalid") && !raw.Contains("example.com") && !raw.Contains("secret")
        && !raw.Contains("aaaaaa") && !raw.Contains(@"D:\\"), "no raw error, log, path or URL");
    if (args is ["--emit-fixture"]) Console.WriteLine(raw);
    using var record = JsonDocument.Parse(raw);
    Check(!record.RootElement.GetProperty("wasRollback").GetBoolean(), "no rollback");
    var custom = LauncherFailureReport.Create("launch-early-exit", "", null, unchecked((int)0xC0000135),
        @"D:\personal\repo", "Custom", 0.5, "personal-version")!;
    Check(custom.Source == "launch-failure" && custom.Message.Contains("dependency-missing") &&
        custom.Repo == "custom" && !custom.Message.Contains("personal"), "early exit and custom repo");
    foreach (string tag in new[] { "20261214_3", "amd-4.7.3", "v1213-r135", "2.2.0-rc.8", "0.7.3.1" })
        Check(LauncherFailureReport.Create("launch-early-exit", "", null, 78, "owner/port",
            "BeforeWindow", 9, tag)!.Message.Contains($"installed={tag} "), "catalog tag " + tag);
    foreach (string tag in new[] { "20261214_3\n", "amd-personal", "v1213-r135/private", "20261214_3 extra" })
        Check(LauncherFailureReport.Create("launch-early-exit", "", null, 78, "owner/port",
            "BeforeWindow", 9, tag)!.Message.Contains("installed=unknown "), "private tag excluded");
    Check(LauncherFailureReport.Create("launch-early-exit", "", null, 78, null,
        "Custom", 9, "20261214_3")!.Message.Contains("installed=unknown "), "custom version excluded");
    Check(LauncherFailureReport.Create("launch-process", null, new OperationCanceledException(), null,
        null, null, null, null) is null, "skip cancellation");
    Check(LauncherFailureReport.Create("launch-process", "", new System.ComponentModel.Win32Exception(1223),
        null, null, null, null, null) is null, "skip cancelled UAC");
    Check(LauncherFailureReport.Create("launch-cache", "", new IOException("private", unchecked((int)0x80070070)),
        null, null, "Write", null, null)!.Type.EndsWith("disk-full"), "disk error reason");
    Check(LauncherFailureReport.Create("private", "", null, null, null, null, null, null) is null, "unrecognized stage");
    Check(LauncherFailureReport.Create("deploy-install", "SHA-256 mismatch", null, null, "owner/port", "Network",
        1, "v1.2")!.Type.EndsWith("integrity"), "checksum mismatch is separate from network");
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
