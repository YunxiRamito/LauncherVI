#requires -Version 7.5
param([Parameter(Mandatory)][string]$Scratch)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$work = (New-Item -ItemType Directory -Path (Join-Path $Scratch "delta-publish-$([guid]::NewGuid().ToString('N'))")).FullName
$target = Join-Path $work 'LauncherVI-2.0.4.0.zip'
$baseline = Join-Path $work 'LauncherVI-2.0.3.0.zip'
$manifest = Join-Path $work 'manifest-v2.json'
$project = Join-Path $root 'tools/DeltaBuilder/DeltaBuilder.csproj'
$signer = [Security.Cryptography.RSA]::Create(2048)
$padding = [Security.Cryptography.RSASignaturePadding]::Pss
$hash = [Security.Cryptography.HashAlgorithmName]::SHA256
function Get-SamplePayload([string]$Zip, [string]$Version) {
    [ordered]@{
        schema=1; channel='alpha'; version=$Version; packageFile=[IO.Path]::GetFileName($Zip)
        sizeBytes=(Get-Item -LiteralPath $Zip).Length; sha256=(Get-FileHash -LiteralPath $Zip).Hash.ToLowerInvariant()
        runtime='net=8.0.3126.42015;winui=3.1.8.2503;sdk=10.0.22621.55'
    } | ConvertTo-Json -Compress
}
try {
    $app = (New-Item -ItemType Directory -Path "$work/app").FullName
    $data = [byte[]]::new(65536)
    $rng = [Random]::new(42)
    $rng.NextBytes($data)
    [IO.File]::WriteAllBytes("$app/LauncherVI.dll", $data)
    $rng.NextBytes($data)
    [IO.File]::WriteAllBytes("$app/font.ttf", $data)
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $baseline)
    [IO.File]::AppendAllText("$app/LauncherVI.dll", "update")
    [IO.Compression.ZipFile]::CreateFromDirectory($app, "$work/raw.zip")
    & dotnet run --project $project -c Release -- canonicalize "$work/raw.zip" $target
    if ($LASTEXITCODE) { throw 'Cannot canonicalize ZIP' }
    $base = [Text.Encoding]::UTF8.GetBytes((Get-SamplePayload $baseline '2.0.3.0'))
    $envBody = @{payload=[Convert]::ToBase64String($base); signature=[Convert]::ToBase64String($signer.SignData($base, $hash, $padding))}
    [IO.File]::WriteAllText($manifest, ($envBody | ConvertTo-Json -Compress))
    $targetJson = Get-SamplePayload $target '2.0.4.0'
    $argsDelta = @{BaselineManifest=$manifest; TargetZip=$target; TargetPayload=$targetJson; Signer=$signer; OutputDirectory="$work/deltas"}
    & "$root/tools/New-LauncherDelta.ps1" @argsDelta
    $stem = "$work/deltas/LauncherVI-2.0.4.0-from-2.0.3.0"
    $index = Get-Content -Raw -LiteralPath "$stem.delta.json" | ConvertFrom-Json
    $body = [Convert]::FromBase64String($index.payload)
    $plan = [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json
    if (!$signer.VerifyData($body, [Convert]::FromBase64String($index.signature), $hash, $padding) -or
        $plan.kind -cne 'launcher-delta-v1' -or $plan.targetSha256 -ne (Get-FileHash -LiteralPath $target).Hash -or
        $plan.targetSize -ne (Get-Item -LiteralPath $target).Length -or $plan.from -cne '2.0.3.0' -or $plan.to -cne '2.0.4.0') {
        throw 'Unexpected signed delta target'
    }
    foreach ($mode in 'binary','files') {
        $patch = "$stem.$mode.delta"
        if ((Get-FileHash -LiteralPath $patch).Hash -ne $plan.$mode.sha256 -or
            (Get-Item -LiteralPath $patch).Length -ne $plan.$mode.sizeBytes) { throw "Wrong $mode artifact" }
    }
    [IO.File]::AppendAllText($baseline, 'changed')
    $argsDelta.OutputDirectory = "$work/tampered"
    try { & "$root/tools/New-LauncherDelta.ps1" @argsDelta; throw 'Accepted a modified baseline' }
    catch { if ($_.Exception.Message -notmatch '完整应用包和清单不匹配') { throw } }
    Write-Output 'PASS: isolated delta publication, signed index, both recipes, baseline drift rejected'
}
finally { $signer.Dispose() }
