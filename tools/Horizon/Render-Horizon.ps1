# Rebuild the masks, fog and illustrated backgrounds (Windows PowerShell or pwsh on Windows).
# Source silhouettes are the launcher's own. Do not add generated per-repository screenshots.
# Run only when revising the artwork. No WPF, blur filter or generator runs in the launcher.
[CmdletBinding()]
param([string] $Dest = (Join-Path $PSScriptRoot '..\..\Resources\Horizon'))
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName PresentationCore,PresentationFramework,WindowsBase
if(!(Test-Path -LiteralPath $Dest)){[IO.Directory]::CreateDirectory($Dest)|Out-Null}
[xml]$doc=Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'Coast.xml')
$paths=@{}
foreach($el in $doc.GetElementsByTagName('Path')){
    $paths[$el.GetAttribute('Name')]=[Windows.Media.Geometry]::Parse($el.Data)
}
$random=[Random]::new(232)
function Get-RandomUnit { $random.NextDouble() }
function Get-Symmetric { (Get-RandomUnit)+(Get-RandomUnit)+(Get-RandomUnit)-1.5 }
function New-Layer([string]$Name,[int]$X,[int]$Y,[int]$W,[int]$H,[double]$Radius,[scriptblock]$Draw,[double]$Density=1) {
    $visual=[Windows.Media.DrawingVisual]::new()
    $dc=$visual.RenderOpen()
    $dc.PushTransform([Windows.Media.ScaleTransform]::new($Density,$Density))
    $dc.PushTransform([Windows.Media.TranslateTransform]::new(-$X,-$Y))
    & $Draw
    $dc.Pop()
    $dc.Pop()
    $dc.Close()
    if($Radius -gt 0) {
        $effect=[Windows.Media.Effects.BlurEffect]::new()
        $effect.KernelType='Gaussian'
        $effect.Radius=$Radius*$Density
        $effect.RenderingBias='Quality'
        $visual.Effect=$effect
    }
    $image=[Windows.Media.Imaging.RenderTargetBitmap]::new([int]($W*$Density),[int]($H*$Density),96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $image.Render($visual)
    $encoder=[Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($image))
    $out=[IO.File]::Create((Join-Path $Dest ($Name+'.png')))
    try{$encoder.Save($out)}finally{$out.Dispose()}
}
function Add-Plane([string]$Name,[double]$Opacity=1,[double]$Stroke=0){
    $dc.PushOpacity($Opacity)
    if($Stroke -gt 0){$dc.DrawGeometry($null,[Windows.Media.Pen]::new([Windows.Media.Brushes]::White,$Stroke),$paths[$Name])}
    else{$dc.DrawGeometry([Windows.Media.Brushes]::White,$null,$paths[$Name])}
    $dc.Pop()
}
function Add-Glint([double]$X,[double]$Y,[double]$W,[double]$H,[double]$Opacity) {
    $dc.PushOpacity([Math]::Max(0.0,[Math]::Min($Opacity,1.0)))
    $dc.DrawEllipse([Windows.Media.Brushes]::White,$null,[Windows.Point]::new($X,$Y),$W,$H)
    $dc.Pop()
}
function Add-Shape([string]$Data, [double]$Alpha=1, [double]$Thickness=0) {
    $geometry=[Windows.Media.Geometry]::Parse($Data)
    $dc.PushOpacity($Alpha)
    if ($Thickness -gt 0) {
        $dc.DrawGeometry($null,[Windows.Media.Pen]::new([Windows.Media.Brushes]::White,$Thickness),$geometry)
    } else {
        $dc.DrawGeometry([Windows.Media.Brushes]::White,$null,$geometry)
    }
    $dc.Pop()
}

function Add-Motif([double]$X,[double]$Y,[double]$Size,[scriptblock]$Paint,[double]$Angle=0) {
    $dc.PushTransform([Windows.Media.TranslateTransform]::new($X,$Y))
    $dc.PushTransform([Windows.Media.ScaleTransform]::new($Size,$Size))
    $dc.PushTransform([Windows.Media.RotateTransform]::new($Angle))
    & $Paint
    $dc.Pop()
    $dc.Pop()
    $dc.Pop()
}

. (Join-Path $PSScriptRoot 'Waterfront.ps1')
$random=[Random]::new(232)

New-Layer "Harbor" -80 180 1600 380 18.5 {
    Add-Plane Far 0.33
    Add-Plane City 0.79
    Add-Plane Island 0.64
} 0.6
New-Layer "Promenade" 380 265 1130 320 2.25 {
    # Let the bridge disappear into the distant bank instead of ending behind a short wordmark.
    $fog=[Windows.Media.LinearGradientBrush]::new([Windows.Media.Colors]::Transparent,[Windows.Media.Colors]::White,0)
    $fog.GradientStops.Add([Windows.Media.GradientStop]::new([Windows.Media.Colors]::White,0.35))
    $dc.PushOpacityMask($fog)
    Add-Plane Deck 1
    Add-Plane Cables 0.92 2.2
    Add-Avenue
    $dc.Pop()
}
New-Layer "CityLights" 420 294 1130 260 5.2 {
    for($i=0;$i -lt 172;$i++) {
        $x=480+980*(Get-RandomUnit)
        $y=507+(Get-Symmetric)*9 -0.014*($x-760)
        $r=1+5.4*[Math]::Pow((Get-RandomUnit),3)
        Add-Glint $x $y $r $r (0.4+0.58*(Get-RandomUnit))
    }
    Add-Plane WindowsLit 0.44
    Add-Plane ShoreLights 0.72
}
New-Layer "Ripples" 350 510 1160 300 2.25 {
    for($i=0;$i -lt 2000;$i++){
        $v=[Math]::Pow((Get-RandomUnit),1.45)
        $y=525+270*$v
        $x=1018+(Get-Symmetric)*(77+130*$v)
        $w=1+(Get-RandomUnit)*(13-5*$v)
        $h=0.3+((Get-RandomUnit)*1.1)
        Add-Glint $x $y $w $h ((0.25+0.65*(Get-RandomUnit))*(1-$v))
    }
    for($i=0;$i -lt 1250;$i++){
        $x=360+1140*(Get-RandomUnit)
        $y=525+220*[Math]::Pow((Get-RandomUnit),2)
        Add-Glint $x $y (1+27*(Get-RandomUnit)) (0.35+0.75*(Get-RandomUnit)) (0.18*(Get-RandomUnit))
    }
}
New-Layer "Wisps" 0 0 1440 500 8 {
    foreach ($spot in @(@(840,137,415,37,-10),@(1265,228,260,30,-7),@(627,283,250,24,-7),@(1034,370,178,8,-2),@(636,392,180,13,-3),@(1458,118,182,20,-4))){
        $cx,$cy,$sx,$sy,$angle=$spot
        $dc.PushTransform([Windows.Media.RotateTransform]::new($angle,$cx,$cy))
        for($i=0;$i -lt 90;$i++){
            $v=(Get-Symmetric)
            Add-Glint ($cx+$sx*$v) ($cy+(Get-Symmetric)*$sy) ($sx*(.06+.63*(Get-RandomUnit))) ($sy*(.02+.22*(Get-RandomUnit))) (0.017+0.20*(Get-RandomUnit))
        }
        $dc.Pop()
    }
} 0.5

New-Layer "Daybreak" 260 -100 1340 740 16 {
    # Soft wash crossing the cloud banks. Narrow streaks are brightest just below the sun.
    foreach ($spot in @(@(941,183,525,7,12,0.12),@(893,166,455,14,18,0.30),@(1070,385,520,9,-4,0.32),@(724,375,453,21,-7,0.34),@(752,251,376,19,8,0.32),@(859,493,270,14,-19,0.26),@(1154,284,284,6,-20,0.39),@(1035,395,325,3,-2,0.42),@(1058,400,379,13,-2,0.37),@(1108,338,301,4,0,0.64))){
        $x,$y,$w,$h,$a,$o=$spot
        $dc.PushTransform([Windows.Media.RotateTransform]::new($a,$x,$y))
        Add-Glint $x $y $w $h $o
        $dc.Pop()
    }
} 0.5
& (Join-Path $PSScriptRoot 'Render-Art.ps1') -Dest $Dest -IncludeReflections
