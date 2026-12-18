# Slice 4a (2026-12-19) acceptance: B0 client native mirror (synccfg nativemirror, default 1) and the central SimMessages
# write whitelist, host + client on one machine (188). Also the U60 checks of B0 at runtime:
#  - sunlight: the client's native Grid.ExposedToSunlight must follow its cells at elapsed 0 (the host roofs a sunlit row
#    with a solid and removes it again; host and client exposure in view must match each time);
#  - radiation (DLC1 saves): the client's native field holds still at elapsed 0 (Slice 4b streams it from the host).
# Steps:
#  1. host loads the save (listen, or -Server; -Save PATH loads another save, -Claim lets the client claim a home), client
#     joins; both unpaused at 1x;
#  2. a netstats window: the client is a mirror (framesFrozen > 0), every dropped call's completion handle was honoured
#     (callbacks queued = delivered + failed + pending), no callback errors, no unbalanced scopes; blocked / structural
#     callers are printed for review;
#  3. sunlight roof test (if the world has sunlit cells), radiation hold test (if it has irradiated cells);
#  4. unless -SkipAB: nativemirror=0 (the client steps its sim again: framesFrozen stops), back to 1;
#  5. quit both, artifacts, no [ERROR] in either Player.log.
# Only processes of the test root are ever stopped (oni_ctl.ps1); 188's live dedicated server is never touched.
param([int]$ProbeSeconds = 20, [switch]$Server, [string]$Save = '', [switch]$Claim, [string[]]$AllowErrorPattern = @(),
    [int]$World = -1, [switch]$SkipAB, [string]$RoofElement = 'Granite', [int]$RoofWidth = 7)
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"

$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Wait-Status([string]$Instance, [string]$Pattern, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $s = ''
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $s = Invoke-Oni $Instance 'status' 20
        if ($s -match $Pattern) { return $s }
        Start-Sleep -Milliseconds 500
    }
    return $s
}
function Get-Field([string]$Text, [string]$Name) { if ($Text -match "\b$Name=([^ \]]+)") { return $Matches[1] } return '' }
function Get-Mirror([string]$Instance, [string]$Tag) {
    Invoke-Oni $Instance "netstats $Tag" 30 | Out-Null
    $n = Get-OniJson $Instance "netstats_$Tag"
    if ($null -eq $n) { return $null }
    return $n.nativeMirror
}
function Format-Map($m) {
    if ($null -eq $m) { return '{}' }
    $parts = @($m.PSObject.Properties | Sort-Object { -[double]$_.Value } | ForEach-Object { "$($_.Name)=$($_.Value)" })
    return '{' + ($parts -join ', ') + '}'
}
function Measure-Mirror([string]$Tag, [int]$Seconds) {
    foreach ($i in 'host', 'client') { Invoke-Oni $i 'netstats reset' 20 | Out-Null }
    Start-Sleep -Seconds $Seconds
    $h = Get-Mirror host "h$Tag"
    $c = Get-Mirror client "c$Tag"
    if ($c) {
        $f = $c.filter
        Write-Host ("MIRROR $Tag :: client enabled=$($c.enabled) active=$($c.active) framesFrozen=$($c.framesFrozen) framesZero=$($c.framesZero) " +
            "duringSwap=$($c.framesDuringSwap) testMode=$($c.framesTestMode) blockedTotal=$($f.blockedTotal) blocked=$(Format-Map $f.blocked) " +
            "allowed=$(Format-Map $f.allowed) structural=$(Format-Map $f.structural) scopes=$(Format-Map $f.allowedByScope) " +
            "callbacks queued=$($f.callbacksQueued) delivered=$($f.callbacksDelivered) failed=$($f.callbacksFailed) pending=$($f.callbacksPending) " +
            "maxDepth=$($f.callbacksMaxDepth) errors=$($f.callbackErrors) unbalanced=$($f.unbalancedPops)")
        Write-Host "MIRROR $Tag blockedCallers :: $(Format-Map $f.blockedCallers)"
        Write-Host "MIRROR $Tag structuralCallers :: $(Format-Map $f.structuralCallers)"
    }
    if ($h) { Write-Host "MIRROR $Tag :: host enabled=$($h.enabled) active=$($h.active) hostStreams=$($h.hostStreams) framesFrozen=$($h.framesFrozen) blockedTotal=$($h.filter.blockedTotal)" }
    return @{ Host = $h; Client = $c }
}
function Test-Mirror([string]$Tag, $w, [bool]$WantOn) {
    $c = $w.Client; $h = $w.Host
    if (-not $c -or -not $h) { Check "$Tag netstats nativeMirror on both" $false 'missing netstats or nativeMirror section'; return }
    $f = $c.filter
    if ($WantOn) {
        Check "$Tag client is a native mirror" ($c.enabled -eq $true -and $c.active -eq $true) "enabled=$($c.enabled) active=$($c.active)"
        Check "$Tag client native frames go out with elapsed 0" ([long]$c.framesFrozen -gt 0) "framesFrozen=$($c.framesFrozen) framesZero=$($c.framesZero)"
        Check "$Tag host is never frozen" ([long]$h.framesFrozen -eq 0 -and $h.active -eq $false -and [long]$h.filter.blockedTotal -eq 0) "host framesFrozen=$($h.framesFrozen) active=$($h.active) blocked=$($h.filter.blockedTotal)"
        $q = [long]$f.callbacksQueued; $done = [long]$f.callbacksDelivered + [long]$f.callbacksFailed + [long]$f.callbacksPending
        Check "$Tag every dropped call's completion handle honoured" ($q -eq $done -and [long]$f.callbacksPending -le 64) "queued=$q delivered=$($f.callbacksDelivered) failed=$($f.callbacksFailed) pending=$($f.callbacksPending)"
        Check "$Tag no callback errors, scopes balanced" ([long]$f.callbackErrors -eq 0 -and [long]$f.unbalancedPops -eq 0) "callbackErrors=$($f.callbackErrors) unbalancedPops=$($f.unbalancedPops)"
        $hostCells = [long]$f.allowedByScope.HostCells
        Check "$Tag host cell data passes through the HostCells scope" ($hostCells -gt 0) "HostCells=$hostCells"
    } else {
        Check "$Tag client steps its own sim (mirror off)" ($c.enabled -eq $false -and $c.active -eq $false -and [long]$c.framesFrozen -eq 0) "enabled=$($c.enabled) active=$($c.active) framesFrozen=$($c.framesFrozen)"
        Check "$Tag nothing filtered while off" ([long]$f.blockedTotal -eq 0) "blockedTotal=$($f.blockedTotal)"
    }
}
$script:Rect = ''
function Read-Fields([string]$Instance, [string]$Tag) {
    # the same fixed rectangle on both sides (camera areas differ by a row between a windowed and a headless instance)
    $r = Invoke-Oni $Instance "fields $Tag $script:Rect" 30
    $o = @{ Line = $r }
    if ($r -match 'rad: nonzero=(\d+) sum=(-?\d+) max=(-?\d+) hash=([0-9A-F]+) sun: nonzero=(\d+) sum=(\d+) hash=([0-9A-F]+) light: nonzero=(\d+) sum=(\d+)') {
        $o.RadN = [long]$Matches[1]; $o.RadSum = [double]$Matches[2]; $o.RadHash = $Matches[4]
        $o.SunN = [long]$Matches[5]; $o.SunSum = [double]$Matches[6]; $o.SunHash = $Matches[7]; $o.LightSum = [double]$Matches[9]
    }
    return $o
}
function Show-Fields([string]$Tag, $hf, $cf) {
    "FIELDS $Tag host :: $($hf.Line)"
    "FIELDS $Tag client :: $($cf.Line)"
}
$script:GridWidth = 0
function Compare-Thermal($h, $c) {
    # thermal_TAG.json (Slice 4b harness): buildings "cell:layer" -> K, items NetId -> [K, level, atmosphere, held],
    # radiation cell -> rads (non-zero only) over each side's camera area; compared where both have the key / area.
    if (-not $h -or -not $c) { return $null }
    $r = @{ B = 0; BOver = 0; BMax = 0.0; I = 0; IOver = 0; IMax = 0.0; Rot = 0; RotMiss = 0; R = 0; RZeroMiss = 0; ROver = 0 }
    foreach ($p in $h.buildings.PSObject.Properties) {
        $cv = $c.buildings.($p.Name)
        if ($null -eq $cv) { continue }
        $d = [math]::Abs([double]$p.Value - [double]$cv); $r.B++
        if ($d -gt $r.BMax) { $r.BMax = $d }
        if ($d -gt 1.05) { $r.BOver++ }
    }
    foreach ($p in $h.items.PSObject.Properties) {
        $cv = $c.items.($p.Name)
        if ($null -eq $cv) { continue }
        $hv = @($p.Value); $cw = @($cv)
        $d = [math]::Abs([double]$hv[0] - [double]$cw[0]); $r.I++
        if ($d -gt $r.IMax) { $r.IMax = $d }
        if ($d -gt 1.05) { $r.IOver++ }
        if ([int]$hv[1] -ge 0) {
            $r.Rot++
            if ([int]$hv[1] -ne [int]$cw[1] -or [int]$hv[2] -ne [int]$cw[2]) { $r.RotMiss++ }
        }
    }
    $ha = @($h.area); $ca = @($c.area); $gw = $script:GridWidth
    if ($gw -gt 0 -and $ha.Count -eq 4 -and $ca.Count -eq 4) {
        $x0 = [math]::Max([int]$ha[0], [int]$ca[0]); $y0 = [math]::Max([int]$ha[1], [int]$ca[1])
        $x1 = [math]::Min([int]$ha[2], [int]$ca[2]); $y1 = [math]::Min([int]$ha[3], [int]$ca[3])
        for ($y = $y0; $y -le $y1; $y++) {
            for ($x = $x0; $x -le $x1; $x++) {
                $key = [string]($y * $gw + $x)
                $hv = $h.radiation.$key; $cv = $c.radiation.$key
                $hr = if ($null -eq $hv) { 0.0 } else { [double]$hv }
                $cr = if ($null -eq $cv) { 0.0 } else { [double]$cv }
                if ($hr -eq 0 -and $cr -eq 0) { continue }
                $r.R++
                if (($hr -eq 0) -ne ($cr -eq 0)) { $r.RZeroMiss++ }
                elseif ([math]::Abs($hr - $cr) -gt [math]::Max(5.5, 0.055 * $hr)) { $r.ROver++ }
            }
        }
    }
    return $r
}
function Measure-Thermal([string]$Tag) {
    # paused: both sides hold still and the last packets land; the host's paused scan still goes out once
    Invoke-Oni host 'toggle' 20 | Out-Null
    [void](Wait-Status client '\bpaused=True' 15)
    Start-Sleep -Seconds 3
    $hl = Invoke-Oni host "thermal $Tag" 30; $cl = Invoke-Oni client "thermal $Tag" 30
    Write-Host "THERMAL $Tag host :: $hl" # Write-Host: the caller keeps the return value
    Write-Host "THERMAL $Tag client :: $cl"
    $h = Get-OniJson host "thermal_$Tag"; $c = Get-OniJson client "thermal_$Tag"
    Invoke-Oni host 'toggle' 20 | Out-Null
    [void](Wait-Status client '\bpaused=False' 15)
    $t = Compare-Thermal $h $c
    if ($t) { Write-Host "THERMAL $Tag compare :: buildings=$($t.B) over1K=$($t.BOver) max=$([math]::Round($t.BMax, 3)) | items=$($t.I) over1K=$($t.IOver) max=$([math]::Round($t.IMax, 3)) | rottables=$($t.Rot) mismatched=$($t.RotMiss) | radiation cells=$($t.R) zeroMismatch=$($t.RZeroMiss) over=$($t.ROver)" }
    else { Write-Host (Check "$Tag thermal dumps on both" $false 'missing thermal json') }
    return $t
}
function Wait-ClientMirror([bool]$Want, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $r = ''
    while ((Get-Date) -lt $deadline) {
        $r = Invoke-Oni client 'nativemirror state' 20
        if ((Get-Field $r 'active') -eq "$Want") { return $r }
        Start-Sleep -Milliseconds 500
    }
    return $r
}

"MODE server=$Server save=$Save claim=$Claim probe=${ProbeSeconds}s world=$World ab=$(-not $SkipAB) roof=$RoofElement x$RoofWidth"
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    $utf8 = New-Object Text.UTF8Encoding($false)
    if ($Save) {
        if (-not (Test-Path $Save)) { throw "no save $Save" }
        [IO.File]::WriteAllLines("$script:OniRoot\host\env.txt", @("ONI_TOGETHER_AUTO=host|$Save|127.0.0.1|8090"), $utf8)
    }
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status host 'inSession=True.*inGame=True' 300
    if ($s -notmatch 'inGame=True') { throw 'host did not load the save and start the server' }
    if ($Save) {
        Invoke-Oni host 'dialogs close' 20 | Out-Null
        $clientEnv = @('ONI_TOGETHER_AUTO=join|127.0.0.1|8090')
        if ($Claim) { $clientEnv += 'ONI_TOGETHER_AUTO_CLAIM=first,random' }
        [IO.File]::WriteAllLines("$script:OniRoot\client\env.txt", $clientEnv, $utf8)
    }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status client 'client=InGame' 300
    if ($s -notmatch 'client=InGame') { throw 'client did not get into the game' }
    if ($Save) { Invoke-Oni client 'dialogs close' 20 | Out-Null }
    "SYNCCFG host: " + (Invoke-Oni host 'synccfg' 20)
    $s = Invoke-Oni host 'status' 20
    if ($s -match 'paused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
    Invoke-Oni host 'speed 0' 20 | Out-Null # SetSpeed takes the index: 0 = 1x
    Start-Sleep -Seconds 4

    # --- 2. the mirror window ---
    $w = Measure-Mirror 'on1x' $ProbeSeconds
    Test-Mirror '1x' $w $true
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds 2
    $w = Measure-Mirror 'on3x' $ProbeSeconds
    Test-Mirror '3x' $w $true
    Invoke-Oni host 'speed 0' 20 | Out-Null

    # --- 3a. sunlight roof test ---
    $find = Invoke-Oni host $(if ($World -ge 0) { "fields find $World" } else { 'fields find' }) 30
    "FIELDS find :: $find"
    $fw = [int](Get-Field $find 'world'); $sun = [int](Get-Field $find 'sun'); $sunCells = [int](Get-Field $find 'sunCells')
    $rad = [int](Get-Field $find 'rad'); $radCells = [int](Get-Field $find 'radCells')
    $gw = [int](Get-Field $find 'gridWidth')
    $script:GridWidth = $gw
    function Set-Rect([int]$Cell) {
        if ($gw -le 0) { $script:Rect = ''; return }
        $cx = $Cell % $gw; $cy = [math]::Floor($Cell / $gw)
        $script:Rect = "$([math]::Max(0, $cx - 20)) $([math]::Max(0, $cy - 14)) $($cx + 20) $($cy + 14)"
    }
    if ($sun -ge 0 -and $sunCells -gt 0) {
        Set-Rect $sun
        "FIELDS rect :: $script:Rect (gridWidth=$gw)"
        foreach ($i in 'host', 'client') { Invoke-Oni $i "world $fw" 20 | Out-Null; Invoke-Oni $i "camera $sun 12" 20 | Out-Null }
        Start-Sleep -Seconds 4
        $h0 = Read-Fields host 'sun0'; $c0 = Read-Fields client 'sun0'
        Show-Fields 'sun0' $h0 $c0
        Check 'sunlight exposure in view: client = host (start)' ($h0.SunHash -and $h0.SunHash -eq $c0.SunHash) "host n=$($h0.SunN) sum=$($h0.SunSum) hash=$($h0.SunHash) | client n=$($c0.SunN) sum=$($c0.SunSum) hash=$($c0.SunHash)"
        Invoke-Oni host 'sandbox on' 20 | Out-Null
        $roof = @()
        for ($dx = - [int]($RoofWidth / 2); $dx -le [int]($RoofWidth / 2); $dx++) { $roof += ($sun + $dx) }
        foreach ($cell in $roof) { Invoke-Oni host "sandbox brush $cell $RoofElement 500" 20 | Out-Null }
        "ROOF host brushed $RoofElement at $($roof -join ',')"
        Start-Sleep -Seconds 6
        $h1 = Read-Fields host 'sun1'; $c1 = Read-Fields client 'sun1'
        Show-Fields 'sun1' $h1 $c1
        if ($h1.SunHash -eq $h0.SunHash) { "INFO the roof did not change the host's exposure in view (no sunlit cell below it?)" }
        Check 'B0: client sunlight exposure follows its cells (roof)' ($h1.SunHash -eq $c1.SunHash) "host n=$($h1.SunN) sum=$($h1.SunSum) hash=$($h1.SunHash) | client n=$($c1.SunN) sum=$($c1.SunSum) hash=$($c1.SunHash) (start host $($h0.SunHash))"
        Check 'B0: client light (exposure x sunlight intensity) = host (roof)' ([math]::Abs($h1.LightSum - $c1.LightSum) -le [math]::Max(50, 0.02 * $h1.LightSum)) "host light=$($h1.LightSum) client light=$($c1.LightSum)"
        foreach ($cell in $roof) { Invoke-Oni host "sandbox destroy $cell" 20 | Out-Null }
        Start-Sleep -Seconds 6
        $h2 = Read-Fields host 'sun2'; $c2 = Read-Fields client 'sun2'
        Show-Fields 'sun2' $h2 $c2
        Check 'B0: client sunlight exposure follows its cells (roof removed)' ($h2.SunHash -eq $c2.SunHash) "host n=$($h2.SunN) sum=$($h2.SunSum) hash=$($h2.SunHash) | client n=$($c2.SunN) sum=$($c2.SunSum) hash=$($c2.SunHash)"
    } else { "SKIP sunlight roof test :: no sunlit cell in world $fw ($find)" }

    # --- 3b. radiation (DLC1): the Slice 4b stream brings the host's field (the B0 client's own holds still) ---
    if ($rad -ge 0 -and $radCells -gt 0) {
        Set-Rect $rad
        foreach ($i in 'host', 'client') { Invoke-Oni $i "world $fw" 20 | Out-Null; Invoke-Oni $i "camera $rad 12" 20 | Out-Null }
        Start-Sleep -Seconds 6
        Invoke-Oni host 'speed 2' 20 | Out-Null
        Start-Sleep -Seconds $ProbeSeconds
        $hr1 = Read-Fields host 'rad1'; $cr1 = Read-Fields client 'rad1'
        Show-Fields 'rad1' $hr1 $cr1
        "INFO the fields rect is larger than the client's reported viewport (+8): the host streams only that; the check below uses both camera areas"
        $tr = Measure-Thermal 'rad'
        if ($tr) {
            Check 'B0 + Slice 4b: client radiation in view = host (0 <-> >0 exact, values within max(5, 5 %))' ($tr.R -gt 0 -and $tr.RZeroMiss -eq 0 -and $tr.ROver -le [math]::Max(1, [int]($tr.R * 0.01))) "cells=$($tr.R) zeroMismatch=$($tr.RZeroMiss) overThreshold=$($tr.ROver)"
        }
        Invoke-Oni host 'speed 0' 20 | Out-Null
    } else { "SKIP radiation test :: no irradiated cell in world $fw ($find)" }

    # --- 3c. Slice 4b at the base: building / item temperatures, rot states, radiation in view, mirror on (and off: control) ---
    $pf = Invoke-Oni host 'pipes find' 30
    $base = [int](Get-Field $pf 'best'); $bw = [int](Get-Field $pf 'world')
    if ($base -lt 0) { $base = $sun; $bw = $fw }
    foreach ($i in 'host', 'client') { Invoke-Oni $i "world $bw" 20 | Out-Null; Invoke-Oni $i "camera $base 14" 20 | Out-Null }
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds ([math]::Max(12, $ProbeSeconds))
    $t = Measure-Thermal 'th1'
    if ($t) {
        Check 'B0 + Slice 4b: building temperatures = host within 1 K' ($t.B -gt 0 -and $t.BOver -eq 0) "buildings=$($t.B) over1K=$($t.BOver) max=$([math]::Round($t.BMax, 3)) K"
        Check 'B0 + Slice 4b: item / food temperatures = host within 1 K' ($t.I -eq 0 -or $t.IOver -eq 0) "items=$($t.I) over1K=$($t.IOver) max=$([math]::Round($t.IMax, 3)) K"
        Check 'B0 + Slice 4b: food refrigeration level and atmosphere = host' ($t.RotMiss -eq 0) "rottables=$($t.Rot) mismatched=$($t.RotMiss)"
        Check 'B0 + Slice 4b: radiation in view = host (0 <-> >0 exact, values within max(5, 5 %))' ($t.RZeroMiss -eq 0 -and $t.ROver -le [math]::Max(1, [int]($t.R * 0.01))) "cells=$($t.R) zeroMismatch=$($t.RZeroMiss) overThreshold=$($t.ROver)"
    }
    Invoke-Oni host 'speed 0' 20 | Out-Null

    # --- 4. A/B ---
    if (-not $SkipAB) {
        "SYNCCFG host off: " + (Invoke-Oni host 'synccfg nativemirror=0' 20)
        $r = Wait-ClientMirror $false 15
        Check 'host nativemirror=0 turns the client mirror off' ((Get-Field $r 'active') -eq 'False') $r
        $w = Measure-Mirror 'off1x' ([math]::Max(10, [int]($ProbeSeconds / 2)))
        Test-Mirror 'off 1x' $w $false
        Invoke-Oni host 'speed 2' 20 | Out-Null
        Start-Sleep -Seconds ([math]::Max(12, $ProbeSeconds))
        $t0 = Measure-Thermal 'th0'
        if ($t0) { "INFO mirror off (the client's own sim, Slice 3): buildings=$($t0.B) over1K=$($t0.BOver) max=$([math]::Round($t0.BMax, 3)) K | items=$($t0.I) over1K=$($t0.IOver) | rottables=$($t0.Rot) mismatched=$($t0.RotMiss) | radiation cells=$($t0.R) zeroMismatch=$($t0.RZeroMiss) over=$($t0.ROver)" }
        Invoke-Oni host 'speed 0' 20 | Out-Null
        "SYNCCFG host on: " + (Invoke-Oni host 'synccfg nativemirror=1' 20)
        $r = Wait-ClientMirror $true 15
        Check 'host nativemirror=1 turns it back on' ((Get-Field $r 'active') -eq 'True') $r
        $w = Measure-Mirror 'reon1x' ([math]::Max(10, [int]($ProbeSeconds / 2)))
        Test-Mirror 'back on 1x' $w $true
    }
    "MIRROR final client :: " + (Invoke-Oni client 'nativemirror final' 30)
    "MIRROR final host :: " + (Invoke-Oni host 'nativemirror final' 30)
}
catch {
    $aborted = $true
    "ABORT at line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"
    Stop-OniTest $_.Exception.Message
}
finally {
    if (-not $aborted) {
        Invoke-Oni client 'quit' 15 | Out-Null
        Start-Sleep -Seconds 3
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and @(Get-OniTestProcesses).Count -gt 0) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    else { $script:Failures++ }
    foreach ($i in 'host', 'client') { Remove-Item "$script:OniRoot\$i\env.txt" -Force -ErrorAction SilentlyContinue }
    $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-nativemirror'
    New-Item -ItemType Directory -Force $run | Out-Null
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$instance-Player.log" -ErrorAction SilentlyContinue
    }
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
