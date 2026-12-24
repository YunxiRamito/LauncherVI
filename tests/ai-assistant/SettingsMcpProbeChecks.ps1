# Run under .Tools/scripts/workspace.ps1. Compile only the WinUI-independent
# production probe and exercise it against this fixture's own --mcp child.
$ErrorActionPreference = 'Stop'
if (!$env:GTAVI_TMP -or !$env:LAUNCHER_DOTNET -or (& $env:LAUNCHER_DOTNET --version) -ne '8.0.425') {
    throw 'Use the workspace task runner with SDK 8.0.425.'
}
$source = Get-Content -LiteralPath "$PSScriptRoot/../../src/Settings/AiIntegrationPane.xaml.cs" -Raw
$start = $source.IndexOf('private static async Task<string?> RunMcpHandshakeAsync(')
$end = $source.IndexOf('private string FormatMcpHandshake(')
if ($start -lt 0 -or $end -le $start) { throw 'Probe extraction failed' }
$method = $source.Substring($start, $end - $start)
[xml]$xaml = Get-Content -LiteralPath "$PSScriptRoot/../../src/Settings/AiIntegrationPane.xaml" -Raw
$focus = $source.Substring($source.IndexOf('internal Control[] FocusStops()'),
    $source.IndexOf('internal void ApplyPalette') - $source.IndexOf('internal Control[] FocusStops()'))
foreach ($node in $xaml.SelectNodes('//*')) {
    if ($node.LocalName -notin 'Button','ToggleSwitch','RadioButton','TextBox','ComboBox','LauncherComboBox','PasswordBox') { continue }
    $name = $node.GetAttribute('Name','http://schemas.microsoft.com/winfx/2006/xaml')
    if (!$name -or $focus -notmatch "\b$name\b") { throw "Missing focus stop $name" }
}
Write-Output 'PASS focus list covers all named settings controls'
$dir = Join-Path $env:GTAVI_TMP 'probe'
New-Item -ItemType Directory -Path $dir | Out-Null
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath "$dir/Probe.csproj"
$fixture = @'
using System.Diagnostics;
using System.Text;
using System.Text.Json;
class Probe
{
    static async Task Main(string[] args)
    {
        string pidFile = Path.Combine(AppContext.BaseDirectory, "child.pid");
        if (args is ["--mcp"])
        {
            File.WriteAllText(pidFile, Environment.ProcessId.ToString());
            Console.Error.Write(new string('S', 1024 * 1024));
            if (JsonDocument.Parse(Console.ReadLine()!).RootElement.GetProperty("method").GetString() != "initialize")
                throw new InvalidOperationException();
            if (Environment.GetEnvironmentVariable("PROBE_STALL") == "1") await Task.Delay(30000);
            Console.WriteLine("ok");
            Console.Write(new string('X', 1024 * 1024));
            return;
        }
        string exe = Environment.ProcessPath!;
        using var first = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        if (await RunMcpHandshakeAsync(exe, first.Token) is not ("ok" or "ok\r"))
            throw new Exception("Unexpected reply");
        Console.WriteLine("PASS concurrent pipe drainage with 1 MiB on each stream");
        Environment.SetEnvironmentVariable("PROBE_STALL", "1");
        File.Delete(pidFile);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await RunMcpHandshakeAsync(exe, timeout.Token); throw new Exception("No timeout"); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        int pid = int.Parse(File.ReadAllText(pidFile));
        try
        {
            using var child = Process.GetProcessById(pid);
            if (!child.HasExited) throw new Exception("Leaked child");
        }
        catch (ArgumentException) { }
        Console.WriteLine("PASS stalled child cancelled and terminated");
        File.Delete(pidFile);
        try { await RunMcpHandshakeAsync(exe, timeout.Token); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) when (!File.Exists(pidFile)) { }
        Console.WriteLine("PASS cancelled request starts no child");
    }
'@
($fixture + [Environment]::NewLine + $method + '}') | Set-Content -LiteralPath "$dir/Program.cs"
& $env:LAUNCHER_DOTNET build "$dir/Probe.csproj" --disable-build-servers -p:UseSharedCompilation=false -v:q
if ($LASTEXITCODE) { throw 'Probe build failed' }
& "$dir/bin/Debug/net8.0/Probe.exe"
if ($LASTEXITCODE) { throw 'Probe checks failed' }
