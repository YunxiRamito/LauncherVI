#requires -Version 7.5
# This script never writes either full manifest. Only files in the new output
# directory are candidates for optional static hosting or release attachments.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineManifest,
    [Parameter(Mandatory)][string]$TargetZip,
    [Parameter(Mandatory)][string]$TargetPayload,
    [Parameter(Mandatory)][System.Security.Cryptography.RSA]$Signer,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$hash = [Security.Cryptography.HashAlgorithmName]::SHA256
$padding = [Security.Cryptography.RSASignaturePadding]::Pss
$baseFile = Get-Item -LiteralPath $BaselineManifest
$envelope = [IO.File]::ReadAllText($baseFile.FullName) | ConvertFrom-Json
$bytes = [Convert]::FromBase64String($envelope.payload)
if (!$Signer.VerifyData($bytes, [Convert]::FromBase64String($envelope.signature), $hash, $padding)) {
    throw '差分基线签名无效'
}
$base = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -DateKind String
$target = $TargetPayload | ConvertFrom-Json -DateKind String
foreach ($item in @($base, $target)) {
    if ($item.schema -ne 1 -or $item.channel -cne 'alpha' -or !$item.runtime -or
        $item.version -cnotmatch '\A(?:[2-9]|[1-9][0-9]+)\.[0-9]+\.[0-9]+\.[0-9]+\z' -or
        ([version]$item.version).ToString(4) -cne $item.version -or
        $item.packageFile -cne "LauncherVI-$($item.version).zip") {
        throw '差分仅支持同一生产通道的正式版完整应用包'
    }
}
if ([version]$base.version -ge [version]$target.version -or $base.runtime -cne $target.runtime) {
    throw '差分要求版本递增且运行时一致'
}
$old = Get-Item -LiteralPath (Join-Path $baseFile.DirectoryName $base.packageFile)
$new = Get-Item -LiteralPath $TargetZip
foreach ($file in @($old, $new)) {
    $item = if ($file.FullName -ceq $old.FullName) { $base } else { $target }
    if ($file.Name -cne $item.packageFile -or $file.Length -ne $item.sizeBytes -or
        (Get-FileHash -LiteralPath $file.FullName).Hash -ne $item.sha256) {
        throw '完整应用包和清单不匹配'
    }
}
if ($new.FullName -eq $old.FullName) { throw '差分目标与基线重复' }
$out = (New-Item -ItemType Directory -Path $OutputDirectory -ErrorAction Stop).FullName
$stem = "LauncherVI-$($target.version)-from-$($base.version)"
$plan = [ordered]@{
    schema = 1
    kind = 'launcher-delta-v1'
    channel = $target.channel
    from = $base.version
    to = $target.version
    runtime = $target.runtime
    targetSha256 = $target.sha256
    targetSize = $new.Length
}
foreach ($mode in 'binary', 'files') {
    $path = Join-Path $out "$stem.$mode.delta"
    $options = @($old.FullName, $new.FullName, $path)
    if ($mode -eq 'files') { $options += '--files-only' }
    # The encoder replays every patch and compares the entire reconstructed ZIP.
    & $Dotnet run --project "$PSScriptRoot/DeltaBuilder/DeltaBuilder.csproj" -c Release -- @options
    if ($LASTEXITCODE) { throw "差分生成或整包还原校验失败 $mode" }
    $length = (Get-Item -LiteralPath $path).Length
    if ($length -ge $new.Length) {
        [IO.File]::Delete($path)
        continue
    }
    $plan[$mode] = [ordered]@{
        sizeBytes = $length
        sha256 = (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()
    }
}
if (!$plan.Contains('binary') -and !$plan.Contains('files')) { Write-Host '差分无体积收益，仅提供完整包'; return }
$body = [Text.Encoding]::UTF8.GetBytes(($plan | ConvertTo-Json -Depth 4 -Compress))
$index = [ordered]@{
    payload = [Convert]::ToBase64String($body)
    signature = [Convert]::ToBase64String($Signer.SignData($body, $hash, $padding))
} | ConvertTo-Json -Compress
[IO.File]::WriteAllText((Join-Path $out "$stem.delta.json"), $index + [Environment]::NewLine)
Write-Host "已完整复验 $stem，发布时先上传差分文件，再上传独立索引。"
