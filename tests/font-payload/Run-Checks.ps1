#requires -Version 7.5
# No publisher, signing key, installer, network access or machine-wide fonts needed.
$ErrorActionPreference = 'Stop'
if (!$env:GTAVI_TMP) { throw 'Run inside a managed temporary task.' }
$root = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
. (Join-Path $root 'tools/LauncherPayload.ps1')

function Assert-FontCheck([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
}
function Assert-FontRejection([scriptblock]$Action, [string]$Reason) {
    try { & $Action | Out-Null } catch { return }
    throw $Reason
}

$app = Join-Path $env:GTAVI_TMP 'fixture'
$resources = New-Item -Path "$app/Resources" -ItemType Directory -Force
Copy-Item -LiteralPath "$root/Resources/fonts" -Destination $resources.FullName -Recurse
[IO.File]::WriteAllText("$app/LauncherVI.exe", 'fixture')
[IO.File]::WriteAllText("$app/LICENSE.md", 'fixture')
$payload = Split-LauncherPayload -Root $app
$previous = Get-LauncherFontInventory -Payload $payload -Version '1.9.0.0' -Channel preview
$current = Get-LauncherFontInventory -Payload $payload -Version '1.9.0.1' -Channel preview
$path = Join-Path $env:GTAVI_TMP 'font-inventory.json'
Write-LauncherFontInventory -Inventory $previous -Path $path
$baseline = Read-LauncherFontBaseline -Path $path
$required = @(Get-LauncherUnchangedFonts -Current $current -Baseline $baseline)
Assert-FontCheck ($required.Count -eq 6 -and $current.files.Count -eq 15) 'Expected six TTFs and nine text files.'
$fullPath = Join-Path $env:GTAVI_TMP 'full.zip'
$full = Write-LauncherAppOnlyZip -Payload $payload -Destination $fullPath
Assert-LauncherZipFonts -Path $fullPath -Inventory $current
$test = Write-LauncherOfflineFontTestZip -Payload $payload -Current $current -Baseline $baseline
Assert-FontCheck ($test.Count -eq $full.Count - 6 -and $test.Path -like '*offline-font-test-1.9.0.1.zip') 'Unsafe offline package.'
Assert-FontRejection { Assert-LauncherZipFonts -Path $test.Path -Inventory $current } 'Thin package passed as a full ZIP.'
Assert-LauncherZipFonts -Path $fullPath -Inventory $current
$delta = (Get-Item -LiteralPath $fullPath).Length - (Get-Item -LiteralPath $test.Path).Length
Assert-FontCheck ($delta -gt 0) 'Expected a smaller offline fixture.'
Write-Host "PASS: six TTFs omitted in offline fixture only, all nine text files retained; saved $delta compressed bytes."

foreach ($name in 'Audiowide-Regular.ttf', 'SmileySans-OFL.txt', 'RussoOne-FONTLOG.txt') {
    $target = Join-Path "$app/Resources/fonts" $name
    $bytes = [IO.File]::ReadAllBytes($target)
    $bytes[0] = $bytes[0] -bxor 1
    [IO.File]::WriteAllBytes($target, $bytes)
    $changed = Get-LauncherFontInventory -Payload $payload -Version '1.9.0.1' -Channel preview
    Assert-FontCheck ($null -eq (Write-LauncherOfflineFontTestZip -Payload $payload -Current $changed -Baseline $baseline)) "Reused $name after a byte change."
    Assert-FontRejection { Assert-LauncherZipFonts -Path $fullPath -Inventory $changed } "Accepted stale ZIP resource $name."
    Remove-Item -LiteralPath $target
    Assert-FontRejection { Get-LauncherFontInventory -Payload (Split-LauncherPayload -Root $app) -Version '1.9.0.1' -Channel preview } "Accepted missing $name."
    Copy-Item -LiteralPath "$root/Resources/fonts/$name" -Destination $target
}
foreach ($field in 'version','channel','missing','duplicate','digest','size') {
    $other = Read-LauncherFontBaseline -Path $path
    switch ($field) {
        version { $other.version = '1.9.0.1' }
        channel { $other.channel = 'alpha' }
        missing { $other.files = $other.files[1..14] }
        duplicate { $other.files[0] = $other.files[1] }
        digest { $other.files[0].sha256 = '0' * 64 }
        size { $other.files[0].sizeBytes++ }
    }
    Assert-FontCheck (@(Get-LauncherUnchangedFonts -Current $current -Baseline $other).Count -eq 0) "Unexpected reuse: $field."
}
$json = [IO.File]::ReadAllText($path)
[IO.File]::WriteAllText($path, $json.Replace('"schema":1', '"schema":"1"'))
Assert-FontRejection { Read-LauncherFontBaseline -Path $path } 'Accepted malformed schema.'
[IO.File]::WriteAllText($path, $json.Replace('"schema":1', '"schema":1,"schema":1'))
Assert-FontRejection { Read-LauncherFontBaseline -Path $path } 'Accepted duplicate keys.'
Assert-FontRejection { Read-LauncherFontBaseline -Path ($path + '.missing') } 'Accepted missing inventory.'
Write-Host 'PASS: changed, omitted, stale, cross-channel and malformed baselines fall back to full packages.'
