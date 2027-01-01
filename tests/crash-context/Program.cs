using System.Runtime.InteropServices;
using System.Text.Json;
using LauncherVI.Engine;
using Action = LauncherVI.Engine.LauncherCrashContext.Action;

string root = Path.Combine(Path.GetTempPath(), "synthetic-" + Guid.NewGuid().ToString("N"));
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
    const string transcript = """
        Previous session
        C:\Users\ExampleUser\AppData\Local\sample.txt person@example.org
        D:\PrivateGame\folder\sample.txt E:/PrivateData/cache
        Current session
        Authorization: Bearer synthetic-auth-value
        Cookie: id=synthetic-cookie
        https://sample:synthetic-password@example.org/test?token=synthetic-token
        [ERROR] 资源加载失败 🚙 (42)
        """;
    var share = new LauncherLogShare(transcript, @"E:\PrivateData", @"D:\PrivateGame");
    Check(!new[] { "ExampleUser", "person@", "PrivateGame", "PrivateData", "synthetic-" }.Any(share.Text.Contains)
        && share.Text.Contains("[ERROR] 资源加载失败 🚙 (42)") && share.Text.Contains("Previous session")
        && share.Text.Contains("Current session"), "log sharing redacts common private fields and keeps diagnostics");
    string directory = Path.Combine(root, "shares");
    try
    {
        share.Export(directory, new CancellationToken(canceled: true));
        throw new Exception("Canceled export succeeded");
    }
    catch (OperationCanceledException) { }
    Check(!Directory.Exists(directory), "canceled log export creates no directory");
    Directory.CreateDirectory(directory);
    string source = Path.Combine(directory, "launcher.log");
    File.WriteAllText(source, transcript);
    string firstCopy = share.Export(directory, CancellationToken.None);
    string secondCopy = share.Export(directory, CancellationToken.None);
    Check(firstCopy != secondCopy && File.ReadAllText(firstCopy) == share.Text && File.ReadAllText(secondCopy) == share.Text
        && !Directory.EnumerateFiles(directory, "*.tmp").Any(), "successive log exports match the redacted clipboard text");
    try
    {
        share.Export(source, CancellationToken.None);
        throw new Exception("Export to an existing file succeeded");
    }
    catch (IOException) { }
    Check(File.ReadAllText(source) == transcript && Directory.GetFiles(directory).Length == 3,
        "success and failure both leave the original log untouched");
    ReceiptUploadChecks.RunAsync(root, Check).GetAwaiter().GetResult();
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
    Check(!record.RootElement.TryGetProperty("faultModule", out _) &&
        !record.RootElement.TryGetProperty("faultOffset", out _), "ordinary receipt schema unchanged");
    const int accessViolation = unchecked((int)0xC0000005);
    var started = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
    var identity = new LauncherNativeFault(1234, started, started.AddSeconds(1), accessViolation, "TestGame.exe");
    string sample = $"""
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
          <System><Provider Name="Application Error"/><EventID>1000</EventID>
            <TimeCreated SystemTime="{started.AddMilliseconds(900):O}"/><Channel>Application</Channel></System>
          <EventData>
            <Data Name="ProcessId">0x4d2</Data>
            <Data Name="ProcessCreationTime">0x{started.ToFileTimeUtc():x}</Data>
            <Data Name="AppName">testgame.exe</Data><Data Name="ModuleName">D3D12Core.DLL</Data>
            <Data Name="ExceptionCode">c0000005</Data><Data Name="FaultingOffset">00000000abc01234</Data>
            <Data Name="ModulePath">D:\private\name@example.com\D3D12Core.DLL</Data>
          </EventData>
        </Event>
        """;
    var fault = identity.Match(sample);
    int reads = 0;
    var delayed = await LauncherNativeFault.ReadRecentAsync(() =>
        identity.Match(++reads == 1 ? sample.Replace("0x4d2", "0x4d3") : sample), CancellationToken.None);
    Check(delayed?.Module == "d3d12core.dll" && reads == 2, "retry a late event without accepting an unrelated process");
    reads = 0;
    Check(await LauncherNativeFault.ReadRecentAsync(() => { reads++; return null; }, CancellationToken.None)
        is null && reads == 3, "bound missing event retries");
    using (var stop = new CancellationTokenSource())
    {
        reads = 0;
        try
        {
            await LauncherNativeFault.ReadRecentAsync(() => { reads++; stop.Cancel(); return null; }, stop.Token);
            throw new Exception("cancellation ignored");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(reads == 1, "do not query again after the receipt deadline");
    }
    Check(fault is { Module: "d3d12core.dll", Offset: "0x00000000ABC01234" }, "named event fields and canonical offset");
    Check(identity.Match(sample.Replace("0x4d2", "1234").Replace("00000000abc01234", "0x1"))?.Offset
        == "0x0000000000000001", "decimal PID and hex-prefixed offset");
    foreach (var (value, other) in new[]
    {
        ("Application Error", "Other"), ("1000</EventID>", "1001</EventID>"), ("0x4d2", "1235"),
        ("testgame.exe", "other.exe"), ("c0000005", "c000001d"), ("00000000abc01234", "0xNOTHEX"),
        ("00000000abc01234", "FFFFFFFFFFFFFFFFF"), ($"0x{started.ToFileTimeUtc():x}", "0x1"),
        ($"{started.AddMilliseconds(900):O}", $"{started.AddSeconds(-1):O}"),
        ($"{started.AddMilliseconds(900):O}", $"{started.AddSeconds(6):O}"),
        ("</EventData>", "<Data Name=\"ModuleName\">dup.dll</Data></EventData>")
    })
        Check(sample.Contains(value) && identity.Match(sample.Replace(value, other)) is null, "ignore mismatched " + value);
    Check(identity.Match("<Event>") is null && identity.Match(new string('x', 32769)) is null &&
        identity.Match("<!DOCTYPE Event><Event/>") is null, "reject malformed, oversized or DTD-bearing event");
    foreach (string bad in new[] { @"D:\private\image.dll", "../private.dll", "private@example.com.dll",
        "sp ace.exe", "foo.exe:ads.dll", "name.exe\n", "github_pat_synthetic1234567890.dll",
        "12345678-abcd-4321-8765-123456789abc.exe", new string('a', 77) + ".dll", "unknown" })
        Check(identity.Match(sample.Replace("D3D12Core.DLL", bad)) is null, "reject private or invalid module");
    Check((identity with { ExitCode = 1 }).Match(sample.Replace("c0000005", "00000001")) is null &&
        (identity with { ExitCode = unchecked((int)0xC000013A) }).Match(sample.Replace("c0000005", "C000013A")) is null,
        "do not query regular errors or stop events");
    LauncherFailureReport Early(string version) => LauncherFailureReport.Create("launch-early-exit",
        @"D:\private\name@example.com", null, accessViolation, "owner/port", "EarlyExit", 0.5, version)!;
    var early = Early("0.7.3.1");
    Check(early.ShouldQueue(1) && !Early("0.7.3.1").ShouldQueue(2) && Early("0.7.4.1").ShouldQueue(3),
        "distinct installed versions are not deduplicated");
    string enriched = File.ReadAllText(early.Write("0.3.6.0", Path.Combine(root, "operations"), "zh-CN", fault)!);
    using var enrichedReceipt = JsonDocument.Parse(enriched);
    Check(enrichedReceipt.RootElement.GetProperty("faultModule").GetString() == "d3d12core.dll" &&
        enrichedReceipt.RootElement.GetProperty("faultOffset").GetString() == "0x00000000ABC01234" &&
        enrichedReceipt.RootElement.GetProperty("stackTrace").GetString() == early.Frames &&
        !enriched.Contains(@"D:\\") && !enriched.Contains("example.com") && !enriched.Contains("testgame") &&
        !enriched.Contains("ProcessId") && !enriched.Contains("ModulePath"), "only module and offset enrich the receipt");
    var unmatched = File.ReadAllText(early.Write("0.3.6.0", Path.Combine(root, "operations"), "zh-CN", identity.Match(""))!);
    Check(!unmatched.Contains("faultModule") && !unmatched.Contains("faultOffset"), "no fault fields without evidence");
    var custom = LauncherFailureReport.Create("launch-early-exit", "", null, unchecked((int)0xC0000135),
        @"D:\personal\repo", "Custom", 0.5, "personal-version")!;
    Check(custom.Source == "launch-failure" && custom.Message.Contains("dependency-missing") &&
        custom.Repo == "custom" && !custom.Message.Contains("personal"), "early exit and custom repo");
    foreach (string tag in new[] { "20261214_3", "amd-4.7.3", "v1213-r135", "2.2.0-rc.8", "0.7.3.1", "3.2.0-deluxe" })
        Check(LauncherFailureReport.Create("launch-early-exit", "", null, 78, "owner/port",
            "BeforeWindow", 9, tag)!.Message.Contains($"installed={tag} "), "catalog tag " + tag);
    foreach (string tag in new[] { "20261214_3\n", "amd-personal", "v1213-r135/private", "20261214_3 extra", "3.2.0-deluxe-personal" })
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
    foreach (string operation in new[] { "SaveInvalid", "SaveSourceMissing", "SaveBackup", "SaveCopy", "SavePersist",
        "SaveConflict", "ArchivesNested", "ArchivesEmpty", "ArchivesPartial" })
    {
        string stage = operation.StartsWith("Save", StringComparison.Ordinal) ? "launch-save" : "launch-archives";
        var classified = LauncherFailureReport.Create(stage, @"D:\private\HTTP 403\DNS", null,
            null, "owner/port", operation, 1, "0.7.5.1")!;
        Check(classified.Type == $"launch-failure.{stage}.{operation}" &&
              classified.Frames.Contains("op=" + operation) && !classified.ToString().Contains("private"),
            "report stable outcome without private paths " + operation);
        Check(LauncherFailureReport.Create("launch-process", null, null, null, "owner/port", operation,
            null, null)!.Type.EndsWith(".unclassified"), "reject outcome outside its stage " + operation);
    }
    Check(LauncherFailureReport.Create("launch-save", null, new UnauthorizedAccessException(),
        null, "owner/port", "SaveCopy", null, null)!.Type.EndsWith(".permission"), "keep concrete failure reason");
    Check(LauncherFailureReport.Create("launch-save", null, null, null, "owner/port",
        "SaveConflict/private", null, null)!.Type.EndsWith(".unclassified"), "ignore untrusted save operation");
    Check(LauncherFailureReport.Create("deploy-install", "SHA-256 mismatch", null, null, "owner/port", "Network",
        1, "v1.2")!.Type.EndsWith("integrity"), "checksum mismatch is separate from network");
    var secure = new HttpRequestException(HttpRequestError.SecureConnectionError, "private.invalid",
        new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
    foreach (string stage in new[] { "deploy-catalog", "deploy-download" })
    {
        var interrupted = LauncherFailureReport.Create(stage, null, secure, null, "owner/port", "Network", 1, "v1.2")!;
        Check(interrupted.Type == $"deploy-failure.{stage}.tls" && interrupted.Message.Contains("http=-")
            && !interrupted.ToString().Contains("private.invalid"), "structured TLS survives socket and localized text " + stage);
    }
    var authFailure = new IOException("private", new System.Security.Authentication.AuthenticationException("private"));
    Check(LauncherFailureReport.Create("deploy-download", null, authFailure, null, "owner/port", "Network",
        1, "v1.2")!.Type.EndsWith(".tls"), "stream authentication failure is classified as TLS");
    Check(LauncherFailureReport.Create("deploy-download", null,
        new HttpRequestException("connection", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)),
        null, "owner/port", "Network", 1, "v1.2")!.Type.EndsWith(".socket-ConnectionReset"), "plain reset retains socket classification");
    Check(LauncherFailureReport.Create("deploy-download", null, secure, null, "owner/port", "Quota",
        1, "v1.2")!.Type.EndsWith(".quota"), "quota takes priority over transport");
    Check(LauncherFailureReport.Create("launch-save", null, authFailure, null, "owner/port", "SaveCopy",
        1, "v1.2")!.Type.EndsWith(".SaveCopy"), "unrelated operation is not diagnosed as TLS");
    var avBlocked = LauncherFailureReport.Create("precompile", "blocked",
        new System.ComponentModel.Win32Exception(225), null, "ByBogdy/victory-bogdy", "Optional", 0.002, "2.4.0")!;
    Check(avBlocked.Type == "launch-failure.precompile-optional.antivirus-blocked"
        && avBlocked.Message.Contains("win32=225 ") && avBlocked.Message.Contains("exit=- "),
        "precompile AV block reports win32=225 instead of fake exit-FFFFFFFF");
    var optional = LauncherFailureReport.Create("precompile", null, null, 2, "owner/port", "Optional", 1, "6.0")!;
    var required = LauncherFailureReport.Create("precompile", null, null, 2, "owner/port", "Required", 1, "6.0")!;
    Check(optional.Type == "launch-failure.precompile-optional.exit-00000002" &&
        required.Type == "launch-failure.precompile.exit-00000002" &&
        optional.Message.Contains("stage=precompile operation=Optional") && required.Message.Contains("operation=Required"),
        "identical warmup failures separate optional skips from blocking exits");
    Check(LauncherFailureReport.Create("precompile", null, new FileNotFoundException(), null,
        "owner/port", "Optional", 0, "6.0")!.Type == "launch-failure.precompile-optional.missing",
        "a missing optional compiler preserves both cause and non-blocking mode");
    var precompileMissing = LauncherFailureReport.Create("precompile", @"预编译程序不存在：D:\private\victory-amd.exe",
        null, null, "ByBogdy/victory-bogdy", "Missing", 0.001, "2.4.0")!;
    Check(precompileMissing.Type == "launch-failure.precompile.missing"
        && precompileMissing.Message.Contains("exit=- ") && !precompileMissing.ToString().Contains("private"),
        "precompile missing executable reports missing with null exit");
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
