# A separate middle ground gives the night scene architectural detail while
# the distant blocks still fall away in haze. All building dimensions are DIPs.
$towers=@(
    @(487,448,33),@(523,430,27),@(553,406,32),@(589,448,29),@(621,391,33),
    @(659,367,31),@(692,409,20),@(714,337,30),@(750,279,43),@(794,378,24),
    @(821,328,39),@(864,426,27),@(897,452,28),@(930,466,35),@(967,481,25),
    @(1103,471,24),@(1131,425,26),@(1161,383,26),@(1192,400,34),@(1231,432,18),
    @(1255,397,30),@(1288,413,20),@(1311,367,33),@(1347,394,26),@(1376,353,32),
    @(1411,386,36),@(1450,377,40)
)
# Follow the rise from the west quay to the taller, brighter buildings.
function Get-TowerRise([double]$X) {
    $d=[Math]::Max(0.0,[Math]::Min(1.0,($X-470)/245))
    return $d*$d*(3-2*$d)
}

function Get-Facade([string]$Mode) {
    $lightsRand=[Random]::new(619)
    foreach($tower in $towers){
        $x,$y,$w=$tower
        $right=$x+$w
        if ($Mode -eq 'blocks') {
            Add-Shape "M$x,$y h$w V524 H$x Z" .94
            Add-Shape "M$($x+4),$y v-5 h$($w-9) v5Z" .91
            continue
        }
        # Same seeded set for the fine points and halo, across both banks.
        $neon=$Mode -eq 'neon'
        $rise=Get-TowerRise ($x+$w*.5)
        $east=[Math]::Max(0.0,[Math]::Min(1.0,(945-$x-$w*.5)/110))
        $exposure=1+.16*$rise*$east*$east*(3-2*$east)
        # Taper the low balconies into the smaller windows of the tower blocks.
        $paneW=3.4+.45*(1-$rise)
        $paneH=2.05+.62*(1-$rise)
        for($j=$y+8;$j -lt 511;$j+=7){
            $floor=$lightsRand.NextDouble()
            for($u=$x+4;$u -lt $right-3;$u+=6){
                $on=$lightsRand.NextDouble()
                $warm=$lightsRand.NextDouble()
                $level=$lightsRand.NextDouble()
                if ($floor -lt .18 -or $on -lt .48 -or $neon -ne ($warm -lt .19)) { continue }
                Add-Shape "M$u,$j h$($paneW)v$($paneH)h$(-$paneW)Z" ([Math]::Min(1.0, (.57+.43*$level)*$exposure))
            }
        }
        if ($neon -and $x -in 659,1311) {
            Add-Shape "M$($right-3),$($y+1) H$($x+4)" .42 1.5
        }
    }
    switch ($Mode) {
        'blocks' {
            Add-Shape 'M750 281V263H757V249H764V241H779V249H786V263H793V281Z M770 248V209H773V248Z M821 334V320L860 295V334Z'
            Add-Shape 'M317 516L453 483 634 498 739 475 890 503 1020 519 1249 497 1553 473V532H320Z'
        }
        'neon' {
            Add-Shape 'M761 257H781 M827 324L855 304' .68 2
            Add-Shape 'M772 223V234' .6 1.3
        }
        'amber' {
            Add-Shape 'M757 268H785 M750 284H792 M754 290H790 M716 340H742 M827 329L853 313' 1 2.1
            # The low roofs turn gradually towards the sun on their way up to the spire.
            Add-Shape 'M496 454H509 M526 430H541 M555 407H571 M577 407H583 M592 449H608 M631 391H650 M662 367H680' .67 1.7
            Add-Shape 'M529 444H538 M568 427H582 M622 409H640 M670 386H685' .46 1.6
            # Thin highlights face the sunset on the two tallest roofs.
            Add-Shape 'M764 242H779V248H786V258 M821 322L859 297V316 M724 333H739' .36 1.55
            Add-Glint 771 209 2.8 2.8 1
        }
    }
}
New-Layer 'Towers' 380 160 1160 400 8 { Get-Facade 'blocks' } .8
New-Layer 'Windows' 380 160 1160 400 3.7 { Get-Facade 'amber' }
New-Layer 'NeonTrim' 380 160 1160 400 4.0 { Get-Facade 'neon' }
New-Layer 'WindowBloom' 380 160 1160 400 11.5 {
    Get-Facade 'neon'
    Get-Facade 'amber'
    foreach($t in $towers){
        $x,$y,$w=$t
        Add-Glint ($x+$w/2) $y ($w*.67) 5 .27
    }
} .5
# The palm artwork followed 12 groups of 82 five-sample glints in the old seed.
# Preserve that stream when replacing the old hand-placed reflection layer.
for($i=0; $i -lt (12*82*5); $i++){ [void]$random.NextDouble() }

# The posts and both traffic lanes ride the same curved deck.
function Get-DeckHeight([double]$x) {
    if ($x -lt 1012) { return 466+.076*(1012-$x) }
    return 466-.046*($x-1012)-1.9*[Math]::Sin(($x-1012)*.006)
}
function Add-Avenue {
    for($i=0;$i -lt 29;$i++){
        $x=637+30.8*$i
        $y=Get-DeckHeight $x
        Add-Shape "M$x,$y v-7 h3" .78 1.1
    }
}
New-Layer 'Avenue' 405 290 1120 286 1.35 {
    for($i=0;$i -lt 29;$i++){
        $x=640+30.8*$i
        $y=Get-DeckHeight ($x-3)
        Add-Glint $x ($y-7) 1.9 1.55 1
        Add-Glint $x ($y-7) 4.7 3.9 .22
        Add-Glint ($x+11) ($y+.4) 4 .95 .9
        Add-Glint ($x+22) ($y+1) 2 .9 .76
    }
    Add-Shape 'M666 493 Q912 471 1012 465 Q1243 449 1550 440' .53 1
    Add-Shape 'M889 379H895 M903 379H909 M1227 330H1233 M1241 330H1247' 1 2
    Add-Shape 'M891 388V447 M906 388V447 M1229 343V422 M1243 343V421' .51 1.15
}

# The central rib is quadratic. Leaflets follow its tangent and then bow
# down under gravity, with slightly different lengths on either side.
function Add-Frond([double]$X,[double]$Y,[double]$Cx,[double]$Cy,[double]$TipX,[double]$TipY,[double]$Spread,[Text.StringBuilder]$Rim) {
    Add-Shape "M$X,$Y Q$Cx,$Cy $TipX,$TipY Q$Cx,$($Cy-8.2) $X,$($Y-6.0)Z"
    for($i=2;$i -lt 41;$i++){
        $t=$i/41.0
        $u=1-$t
        $px=$u*$u*$X+2*$u*$t*$Cx+$t*$t*$TipX
        $py=$u*$u*$Y+2*$u*$t*$Cy+$t*$t*$TipY
        $tx=($Cx-$X)*$u+($TipX-$Cx)*$t
        $ty=($Cy-$Y)*$u+($TipY-$Cy)*$t
        $norm=[Math]::Sqrt($tx*$tx+$ty*$ty)
        $tx/=$norm
        $ty/=$norm
        foreach($side in -1,1){
            $size=$Spread*[Math]::Pow([Math]::Sin($t*3.14159),.61)*(.53+.54*(Get-RandomUnit))
            $vx=$tx*.61-$side*$ty*.89
            $vy=$ty*.61+$side*$tx*.89
            $w=2.5+$size*.105
            $a=$px+$vx*$size*.66
            $b=$py+$vy*$size*.58
            $endX=$px+$vx*$size
            $endY=$py+($vy+.56)*$size
            Add-Shape "M$px,$py Q$($a-$ty*$w),$($b+$tx*$w) $endX,$endY Q$($a+$ty*$w),$($b-$tx*$w) $px,$py" .97
            # Save selected sunward curves from the actual crown. No extra random draws.
            if ($null -ne $Rim -and $py -lt -44 -and $endX -lt 38 -and
                $endY -lt $py -and $i % 7 -notin 0,3) {
                [void]$Rim.Append("M$px,$py Q$($a-$ty*$w),$($b+$tx*$w) $endX,$endY ")
            }
        }
    }
}
function Add-CoastalPalm([int]$Length=710,[Text.StringBuilder]$Rim) {
    Add-Shape "M-7 0 Q-53 257 50 $Length H92Q-22 335 6 0Z"
    Add-Glint 0 0 11 10 1
    foreach($branch in @(@(-205,-161,-285,46,48),@(-145,-52,-178,86,47),@(-81,24,-119,212,40),@(-87,-151,-236,-98,43),@(-37,-122,-116,-178,35),@(21,-156,122,-154,48),@(106,-144,210,-84,52),@(194,-49,205,104,48),@(64,-35,117,211,51),@(5,53,28,196,47))){
        Add-Frond 0 0 $branch[0] $branch[1] $branch[2] $branch[3] $branch[4] $Rim
    }
}
$highCrown=[Text.StringBuilder]::new()
$lowCrown=[Text.StringBuilder]::new()
New-Layer 'Fronds' 950 0 600 840 2.2 {
    Add-Motif 1395 245 .91 { Add-CoastalPalm -Rim $highCrown } -3
    Add-Motif 1332 500 .48 { Add-CoastalPalm 835 $lowCrown } -9
} 1.25

# A few short, warm edges facing the last daylight. The sky still shows
# between the outer leaves, and the shaded side has no full outline.
function Add-Rim([Text.StringBuilder]$Crown,[double]$Strength) {
    Add-Shape $Crown.ToString() $Strength 1.45
    Add-Shape 'M-122 -107 Q-157 -116 -198 -108 M-66 -131 Q-84 -154 -107 -171 M-14 -40 Q-27 -72 -43 -98 M7 -41 Q18 -83 36 -110' $Strength 1.5
    Add-Shape 'M-282 37 Q-246 -40 -190 -68 M-166 -76 Q-101 -93 -28 -30 M-171 65 Q-163 38 -123 7 M-102 -2 Q-65 -16 -15 -6' .68 1.65
    Add-Shape 'M-221 -101 Q-168 -116 -115 -94 M-85 -76 Q-57 -57 -32 -32 M-115 203 Q-96 108 -54 51 M-103 -159 Q-68 -124 -53 -102' .55 1.5
    Add-Shape 'M-10 14 Q-22 96 -19 147 M-19 167 Q-19 198 -17 215' .65 1.5
}
New-Layer 'FrondRim' 1090 60 350 560 1.45 {
    Add-Motif 1395 245 .91 { Add-Rim $highCrown .74 } -3
    Add-Motif 1332 500 .48 { Add-Rim $lowCrown .46 } -9
}

# Early sunlight hits the lower edges of the cloud banks. Their top and
# bottom contours converge towards the sun, above the far bank.
New-Layer 'Morning' -40 0 1520 470 9.7 {
    Add-Shape 'M-66 112 Q51 115 124 145 Q173 138 231 166 Q289 175 316 193 Q369 198 455 230 Q261 202 119 169 L-66 152Z' .63
    Add-Shape 'M-48 259 Q27 230 74 251 Q101 248 136 265 Q175 255 191 266 Q204 260 231 268 Q305 266 351 294 Q433 295 518 318 Q420 318 325 310 Q219 293 161 297 Q76 278 -48 294Z' .86
    Add-Shape 'M-50 304 Q93 300 221 312 T455 332 Q367 336 218 328 Q146 322 -50 328Z' .71
    Add-Shape 'M203 210 Q298 210 382 246 Q429 244 473 269 Q339 247 203 210Z' .72
    Add-Shape 'M356 100 Q454 106 537 153 Q557 147 606 182 Q662 190 719 233 C625 195 515 168 356 100Z' .57
    Add-Shape 'M464 282 Q520 282 542 293 Q575 288 593 307 Q660 316 711 336 Q650 327 511 305Z' .77
    Add-Shape 'M924 265 Q979 247 997 241 Q1026 220 1060 225 Q1107 186 1189 188 Q1232 159 1273 163 Q1367 131 1514 124 L1503 161 Q1372 164 1220 201 Q1084 222 924 265Z' .73
    Add-Shape 'M1133 290 Q1182 277 1224 276 Q1269 259 1315 265 L1481 233 V261 Q1221 293 1133 290Z' .81
    foreach($spot in @(@(108,178,217,9,9),@(33,225,154,6,6),@(369,125,185,7,19),@(277,302,168,6,5),@(448,270,151,3,11),@(689,347,244,6,5),@(848,374,245,3,0),@(1290,224,218,5,-11),@(1276,307,309,5,-5),@(944,421,396,4,-1))){
        $cx,$cy,$sx,$sy,$tilt=$spot
        $dc.PushTransform([Windows.Media.RotateTransform]::new($tilt,$cx,$cy))
        for($i=0;$i -lt 19;$i++){
            Add-Glint ($cx+$sx*(Get-Symmetric)) ($cy+$sy*(Get-Symmetric)) ($sx*(.15+.44*(Get-RandomUnit))) ($sy*(.23+.63*(Get-RandomUnit))) (.10+.34*(Get-RandomUnit))
        }
        $dc.Pop()
    }
} .65

# The breakwater is behind the title. Keep its highest palms in front of
# the low houses, leaving a clear slice of sky between the two towers.
$flats=@(
    @(-18,396,38,5),@(27,423,22,7),@(53,417,27,6),@(89,387,34,7),
    @(125,445,29,5),@(142,425,37,7),@(185,402,34,6),@(219,429,21,7),
    @(246,409,25,8),@(263,358,40,7),@(306,390,22,8),@(330,436,21,6),
    @(355,415,38,6),@(402,398,23,7),@(429,424,28,5),@(467,433,21,6)
)
# Record the same skyline once. The far bank falls farther out of focus
# at dusk, but the sunlit balconies keep their original morning detail.
$bank=[Windows.Media.DrawingGroup]::new()
$dc=$bank.Open()
try {
    foreach($tower in $flats){
        $x,$y,$w,$pitch=$tower
        $r=$x+$w
        Add-Shape "M$x,$y h$w V483 H$x Z" .57
        # A setback penthouse, shaded facade, balconies, and roof equipment.
        Add-Shape "M$($x+4),$y v-4 h$($w-11) v4Z M$($x+6),$($y-4) v-3 h6 v3Z" .67
        Add-Shape "M$x,$y h$([Math]::Floor($w*.34)) V480 H$x Z" .54
        if ($pitch -lt 7) {
            for($j=$y+5;$j -lt 460;$j+=$pitch){
                Add-Shape "M$($x-2),$j H$($r+1) v1.65 H$($x-2)Z" .68
            }
        }
    }
    Add-Shape 'M267 358V349H273V343H281V327H283V343H292V349H298V358Z M189 402V395H193V381H195V395H212V402Z M89 390V380H114V387Z M355 416V403L393 412V416Z M401 399V390H421V399Z' .67
    # Broken roof line along the water, with a covered promenade.
    Add-Shape 'M-42 463L23 461 59 468 131 460 227 476 314 463 398 470 471 464 Q495 483 555 482 T685 514 L534 514 380 493 263 495 118 488 25 491 -46 489Z' .88
    Add-Shape 'M-30 492L157 489 283 497 442 493 595 504 570 510 428 503 274 501 25 497 -30 499Z' .55
    Add-Shape 'M-19 445H22V468H-19Z M28 455V444L53 437 77 445V465H28Z M127 471V453H132V444H174V471Z M213 475V448H263V479Z M277 468V453H347V470Z M372 476V453H414V476Z M455 455H481V476H455Z' .77
    foreach($tree in @(@(-10,413,.21),@(31,425,.16),@(76,405,.21),@(115,441,.11),@(142,410,.18),@(162,435,.14),@(205,449,.1),@(253,440,.12),@(321,418,.17),@(349,432,.13),@(396,437,.13),@(443,438,.14),@(481,425,.17))){
        Add-Motif $tree[0] $tree[1] $tree[2] { Add-CoastalPalm 324 } -6
    }
} finally { $dc.Close() }
$bank.Freeze()
New-Layer 'DuskInlet' -32 304 752 240 6.3 { $dc.DrawDrawing($bank) } .875
New-Layer 'Inlet' -32 320 784 464 3.35 {
    $dc.DrawDrawing($bank)
    for($i=0;$i -lt 135;$i++){
        $x=-32+706*(Get-RandomUnit)
        $u=(Get-RandomUnit)
        Add-Glint $x (519+213*$u*$u) (4+39*(Get-RandomUnit)) (1.2+(Get-RandomUnit)) ((1-$u)*.23)
    }
    # The reflection now comes from the bank mask, independent of the daybreak spray.
    for($i=0; $i -lt (9*36*5); $i++){ [void]$random.NextDouble() }
} 1

# Dusk on the west bank. Keep light above the roof of the promenade, with
# small gaps across floors and separate, broken reflections below the quay.
New-Layer 'QuayLights' -32 304 704 336 4.05 {
    $rooms=[Random]::new(829)
    foreach($tower in $flats){
        $x,$y,$w,$pitch=$tower
        for($j=$y+5;$j -lt 452;$j+=$pitch){
            if ($rooms.NextDouble() -lt .23) { continue }
            for($k=$x+4;$k -lt $x+$w-4;$k+=6){
                if ($rooms.NextDouble() -lt .52) { continue }
                $wide=if ($pitch -lt 7) { 4.9 } else { 3.85 }
                Add-Shape "M$k,$j h$wide v3.35 h$(-$wide)Z" (.84+.16*$rooms.NextDouble())
            }
        }
    }
    Add-Shape 'M270 350H295 M265 358H302 M191 401H215 M358 407L388 414 M404 394H418' .85 2
    Add-Shape 'M132 450H141 M149 450H165 M221 451H242 M284 456H304 M317 456H337' .52 1.45
    # A little grazing light on staggered rooflines and a few seaward balconies.
    Add-Shape 'M92 384H111 M93 390H116 M190 407H212 M267 396H276 M294 396H300 M329 435H344 M361 425H379 M407 407H417 M469 434H483' .64 1.45
    Add-Shape 'M63 423H76 M147 442H163 M197 421H208 M263 425H275 M310 431H319 M375 432H384 M405 435H419 M434 447H442' .58 1.6
    # Light bleeding through the balconies, strongest near the tower crown.
    Add-Glint 282 380 24 36 .089
    Add-Glint 282 366 20 17 .054
    Add-Glint 200 418 18 15 .053
    Add-Glint 378 429 20 12 .045
    Add-Glint 282 327 2.65 2.65 .98
    Add-Glint 282 327 4.2 4.2 .14
    Add-Glint 282 327 7 7 .048
    foreach($cx in @(9,56,113,186,273,347,396,450,491)){
        for($i=0;$i -lt 12;$i++){
            $x=$cx+($rooms.NextDouble()-.5)*53
            $y=467+.032*$x+8*$rooms.NextDouble()
            Add-Glint $x $y (1.4+2.1*$rooms.NextDouble()) 1.52 (.44+.54*$rooms.NextDouble())
            Add-Glint $x $y 5.3 3.3 .12
        }
        # Keep the same random sequence for the next cluster on land.
        for($i=0; $i -lt (36*4); $i++){ [void]$rooms.NextDouble() }
    }
    # Carry the lamps around the foreshortened bend, in front of the breakwater.
    foreach($cx in 527,567,601,627){
        $rise=Get-TowerRise $cx
        for($i=0;$i -lt 10;$i++){
            $x=$cx+($rooms.NextDouble()-.5)*(42-16*$rise)
            $y=467+.032*$x+7*$rooms.NextDouble()
            $level=(.42+.54*$rooms.NextDouble())*(1-.22*$rise)
            Add-Glint $x $y (1.4+1.9*$rooms.NextDouble()) 1.5 $level
            Add-Glint $x $y 5 3.3 (.14*$level)
        }
    }
}

# A few glazed balconies pick up the light from the right. Thin highlights
# are interrupted by shadow instead of outlining the buildings.
New-Layer 'FirstLight' -32 300 1552 540 2.8 {
    # Catch the rising sun on a few glass faces. The east edge of each
    # reflection follows the same tower coordinates as the night windows.
    $glass=[Random]::new(502)
    foreach($tower in $towers){
        $x,$y,$w=$tower
        if ($x -lt 487 -or $x -gt 864) { continue }
        $rise=Get-TowerRise $x
        $right=$x+$w-3
        $y=[Math]::Max(303,$y)
        $edge=3+[Math]::Floor($w*.12)
        $end=446+[Math]::Floor(26*$glass.NextDouble())
        Add-Shape "M$right,$y l-$edge,9 V$end l$edge,-4 Z" (.07+.09*$rise)
        for($j=$y+5;$j -lt $end;$j+=7){
            if($glass.NextDouble() -lt .37){continue}
            $start=$right-3*[Math]::Floor($glass.NextDouble()*3)
            $span=[Math]::Floor($w*(.13+.38*$glass.NextDouble()))
            Add-Shape "M$start,$j h-$span v2 h$span Z" ((.19+.22*$rise)*(.4+.6*$glass.NextDouble()))
        }
    }
    $facades=[Random]::new(684)
    foreach($tower in $flats){
        $x,$y,$w,$pitch=$tower
        $r=$x+$w
        if ($pitch -gt 6) {
            Add-Shape "M$($r-6),$y h6 V450 h-6Z" .45
        }
        for($j=$y+5;$j -lt 455;$j+=$pitch){
            if ($pitch -lt 7) {
                Add-Shape "M$($x+7),$j h$($w-4) v1.6 h$(-$w+4)Z" (.32+.39*$facades.NextDouble())
            } else {
                for ($k=$x+4;$k -lt $r-3;$k+=5) {
                    if ($facades.NextDouble() -lt .52) { continue }
                    Add-Shape "M$k,$j h3 v3 h-3Z" (.29+.49*$facades.NextDouble())
                }
            }
        }
    }
    Add-Shape 'M272 350H294V353H272Z M279 360V418H281V360Z M285 360V409H287V360Z M188 404H220V406H188Z M130 449H178V452H130Z M212 449H264V451H212Z M278 455H350V457H278Z' .69
    foreach($stretch in @(@(-21,74),@(92,149),@(167,207),@(239,340),@(374,410),@(445,492))) {
        for($x=$stretch[0];$x -lt $stretch[1];$x+=6) {
            if ($facades.NextDouble() -lt .31) { continue }
            $y=467+.023*$x+1.5*$facades.NextDouble()
            Add-Glint $x $y (1+2*$facades.NextDouble()) 1.12 (.23+.49*$facades.NextDouble())
        }
    }
    for ($i=0;$i -lt 84;$i++){
        $x=513*$facades.NextDouble()
        Add-Glint $x (487+.018*$x+13*$facades.NextDouble()) (1+6*$facades.NextDouble()) .94 (.24+.39*$facades.NextDouble())
    }
    for($i=0;$i -lt 950;$i++){
        $x=-30+1520*(Get-RandomUnit)
        $u=Get-RandomUnit
        $y=527+287*$u*$u
        Add-Glint $x $y (1+(6+21*$u)*(Get-RandomUnit)) (.45+.93*(Get-RandomUnit)) (.15+.44*(Get-RandomUnit))
    }
    foreach($spot in @(@(17,311,145,2),@(230,325,134,2),@(481,350,127,2),@(958,424,106,2),@(1088,401,105,2),@(1196,372,83,3))){
        $x,$y,$w,$h=$spot
        Add-Glint $x $y $w $h .41
    }
} 1
