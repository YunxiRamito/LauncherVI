# Run through the managed Windows workspace runner with -Script pointing to this file.
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or !$env:GTAVI_ROOT -or !$env:GTAVI_TMP) { throw 'Use the Windows workspace runner.' }
$tmp = (Resolve-Path -LiteralPath $env:GTAVI_TMP).Path
if ($tmp.StartsWith('C:', [StringComparison]::OrdinalIgnoreCase) -or
    ![IO.Path]::GetRelativePath($env:GTAVI_ROOT, $tmp).StartsWith('.tmp\')) { throw 'Invalid workspace temp.' }
$src = (Resolve-Path "$PSScriptRoot/../../src").Path
$work = New-Item -ItemType Directory -Path "$tmp/folder-checks"
Copy-Item -LiteralPath "$PSScriptRoot/FolderChecks.csproj","$PSScriptRoot/Program.cs" -Destination $work.FullName
Push-Location $work.FullName
try {
    # Use the real enum and the real COM declarations, excluding theme history and host services.
    Copy-Item -LiteralPath "$src/Theme/LauncherThemeFilePicker.cs","$src/Plugins/LauncherPluginFileDialog.cs" -Destination .
    $enum = [regex]::Match((Get-Content "$src/Plugins/PluginHostServices.cs" -Raw), '(?s)internal enum PluginPathKind\s*\{[^}]+\}').Value
    "namespace LauncherVI; $enum" | Set-Content Kind.cs
    dotnet build --disable-build-servers -p:UseSharedCompilation=false -p:NuGetAudit=false -v:q
    if ($LASTEXITCODE) { throw 'Build failed.' }
    $process = Start-Process -FilePath $env:LAUNCHER_DOTNET -ArgumentList 'exec bin/Debug/net8.0-windows/FolderChecks.dll' -NoNewWindow -PassThru
    try {
        if (!$process.WaitForExit(35000)) { throw 'Dialog timeout.' }
        if ($process.ExitCode) { throw 'Native folder checks failed.' }
    } finally {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
} finally { Pop-Location }
