# M4 exit criterion on one machine: three players each claim and start on their own home asteroid of one shared
# universe, and two of them meet by rocket. A dedicated server (ONI_TOGETHER_SERVER=1) creates a fresh universe (or
# loads this build's template of one, -Template), then the clients join one after another and claim three different
# fresh homes, each by another path:
#  - the 1st client through the home picker (opens by itself; real buttons: select the home, claim with a random crew),
#  - the 2nd with ONI_TOGETHER_AUTO_CLAIM=<world> (the picker must stay closed),
#  - the 3rd with "claim <world> force" while its picker is open (the host decides; the picker closes on the answer).
# After every claim: claims identical on the host and every client, the new crew (3) on its pod on every side, every
# crew under the same NetIds everywhere, same discovered worlds, per-entity diff 0 between the host and each client
# (paused; -ClientPairs also diffs client against client, as information). Then (phases skippable):
#  run   (-SkipRun)    -RunMinutes at speed 3, then clocks, census, per-entity diff, crews on their worlds;
#  rocket (-SkipRocket) the host builds pads on home A (1st client) and B (2nd client, or the start world with one
#        client), a rocket on A, fuels it, loads cargo and boards A's crew; the owner of A asks for destination B, B's pad
#        and the launch; the host fast-forwards the flight; landed on B on every side, the crew steps onto B, flight /
#        fog / POIs / cargo identical on every side, per-entity diff 0;
#  reload (-SkipReload) host save, everyone quits, the host reloads, the three rejoin without auto claim: same homes,
#        keys and crews, no picker, no claim processed again, per-entity diff 0 (and the rocket still on B).
# -Clients: 1 to 3 instance names (setup_188.ps1 -Instance client2,client3). Memory: see docs/progress/
# 2026-11-30-harness-multi-soak.md (four instances of a 16-world universe need about 22 GB of commit).
param([int]$Seed = 424244, [string]$Colony = 'OTThreePlayers', [ValidateRange(4, 6)][int]$Homes = 6,
    [string]$Clients = 'client,client2,client3', [int]$WorldGenTimeoutSec = 1800, [int]$RunMinutes = 3,
    [switch]$SkipRun, [switch]$SkipRocket, [switch]$SkipReload, [switch]$ClientPairs,
    [string]$Engine = 'KeroseneEngineClusterSmall', [string]$Habitat = 'HabitatModuleSmall', [string]$Extra = 'SmallOxidizerTank,SolidCargoBaySmall',
    [string]$CargoItem = 'Iron', [int]$CargoKg = 200, [int]$BoardSeconds = 60,
    [string]$Window = '1024x576', [int]$MinCommitGB = 7, [string]$Template = 'auto', [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
. "$PSScriptRoot\oni_multi.ps1"
$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
$clientList = @($Clients -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($clientList.Count -lt 1 -or $clientList.Count -gt 3) { "-Clients: one to three instances, not '$Clients'"; exit 2 }
$all = @('host') + $clientList
function Save-Phase([string]$Phase) {
    foreach ($i in $all) {
        Copy-Item "$script:OniRoot\$i\harness" "$run\$Phase-$i-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$i\Player.log" "$run\$Phase-$i-Player.log" -ErrorAction SilentlyContinue
    }
}
function Count-Log([string]$Instance, [string]$Pattern) { return @(Select-String -Path "$script:OniRoot\$Instance\Player.log" -Pattern $Pattern -ErrorAction SilentlyContinue).Count }
# Claims, crews and discovered worlds on the host and every client in $Online; $NewClient's crew must be at its pod.
$script:HomeOf = @{}   # client -> home world
$script:KeyOf = @{}    # client -> player key
$script:CrewMoved = $false   # after the flight, part of the crew of A is on B
function Test-Shared([string]$Tag, [string[]]$Online, [string]$NewClient = '') {
    $hc = Wait-Claims host "h$Tag" { param($j) $j.shared } 10
    foreach ($c in $Online) {
        $cc = Wait-Claims $c "c$Tag" { param($j) $true } 5
        $diffs = @(Compare-Claims $hc.Json $cc.Json)
        Check "claims identical on host and $c ($Tag)" ($diffs.Count -eq 0 -and [int]$hc.Json.claimed -eq $script:HomeOf.Count) ($(if ($diffs.Count -eq 0) { "claimed=$($hc.Json.claimed)" } else { $diffs -join '; ' }))
    }
    $dupes = @{}; $worlds = @{}
    foreach ($i in @('host') + $Online) { $dupes[$i] = Get-Dupes $i "$i$Tag"; $worlds[$i] = Get-Worlds $i "$i$Tag" }
    foreach ($c in @($script:HomeOf.Keys | Sort-Object)) {
        $w = $script:HomeOf[$c]
        $hw = Get-WorldDupes $dupes['host'] $w
        $same = @($Online | Where-Object { (Get-NetIds (Get-WorldDupes $dupes[$_] $w)) -ne (Get-NetIds $hw) })
        Check "crew of $c on w$w identical everywhere ($Tag)" (($script:CrewMoved -or $hw.Count -eq 3) -and $same.Count -eq 0) ("host={0} differing={1}" -f (Get-NetIds $hw), ($same -join ','))
        if ($c -eq $NewClient) {
            $far = @(@('host') + $Online | Where-Object { -not (Test-NearPod (Get-WorldDupes $dupes[$_] $w) (Get-World $worlds[$_].List $w) $worlds[$_].Width) })
            Check "crew of $c at the pod of w$w on every side ($Tag)" ($far.Count -eq 0) ("not near the pod on: " + ($far -join ','))
        }
    }
    $totals = @(@('host') + $Online | ForEach-Object { "{0}={1}" -f $_, @($dupes[$_]).Count })
    Check "same duplicant count everywhere ($Tag)" (@(@('host') + $Online | Where-Object { @($dupes[$_]).Count -ne @($dupes['host']).Count }).Count -eq 0) ($totals -join ' ')
    $disc = @(@('host') + $Online | ForEach-Object { "{0}=[{1}]" -f $_, (Get-Discovered $worlds[$_].List) })
    Check "same discovered worlds everywhere ($Tag)" (@($Online | Where-Object { (Get-Discovered $worlds[$_].List) -ne (Get-Discovered $worlds['host'].List) }).Count -eq 0) ($disc -join ' ')
    $script:SharedHostDupes = @($dupes['host'])
}
function Test-EntDiff([string]$Tag, [string[]]$Online) {
    foreach ($r in (Invoke-EntDiffAll 'host' $Online $Tag -ClientPairs:$ClientPairs)) {
        "  {0}-{1}: {2}" -f $r.A, $r.B, $r.Summary
        $r.Lines | ForEach-Object { "    $_" }
        if ($r.Check) { Check "per-entity diff 0 host-$($r.B) ($Tag)" ($r.Divergent -eq 0) "divergent=$($r.Divergent) internal=$($r.Internal) inFlight=$($r.InFlight)" }
        else { "INFO client pair {0}-{1} divergent={2} (entdiff is not symmetric; information only)" -f $r.A, $r.B, $r.Divergent }
    }
}
function Invoke-PausedDiff([string]$Tag, [string[]]$Online) {
    $p = Test-ToggleAll host 'True' (@('host') + $Online)
    Check "everyone paused for the diff ($Tag)" $p.Ok $p.Detail
    Start-Sleep -Seconds 8
    Test-EntDiff $Tag $Online
    $p = Test-ToggleAll host 'False' (@('host') + $Online)
    Check "everyone resumed after the diff ($Tag)" $p.Ok $p.Detail
}
# --- rockets (as scenario_rocket.ps1 -Flight, compared on every client) ---------------------------------------------
function Format-Craft($c) {
    $mods = @($c.modules | ForEach-Object { '{0}{1}@{2}#{3}' -f $_.prefab, $(if ($_.complete) { '' } else { '~' }), $_.cell, $_.netId }) -join ','
    return '{0}:{1}@{2}/{3}[{4}]w{5}@{6}/{7}' -f $c.netId, $c.name, $c.location, $c.status, $mods, $c.interior, $c.interiorOffset, $c.interiorSize
}
function Format-World($w) { return '{0}:{1}@{2}/{3}i{4}p{5}' -f $w.id, $w.name, $w.offset, $w.size, $w.interior, $w.parent }
function Compare-RocketsAll([string]$Stage, [string]$Tag) {
    $r = @{}; $lines = @{}
    foreach ($i in $all) { $lines[$i] = Invoke-Oni $i "rockets r$Tag" 30; $r[$i] = Get-OniJson $i "rockets_r$Tag" }
    $hc = @($r['host'].crafts | ForEach-Object { Format-Craft $_ } | Sort-Object)
    $hw = @($r['host'].worlds | ForEach-Object { Format-World $_ } | Sort-Object)
    foreach ($c in $clientList) {
        $craftDiff = @(Compare-Object $hc @($r[$c].crafts | ForEach-Object { Format-Craft $_ } | Sort-Object) | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" })
        $worldDiff = @(Compare-Object $hw @($r[$c].worlds | ForEach-Object { Format-World $_ } | Sort-Object) | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" })
        Check "$Stage crafts and worlds identical on host and $c" ($craftDiff.Count -eq 0 -and $worldDiff.Count -eq 0) (($craftDiff + $worldDiff) -join ' ')
        Check "$Stage $c rocket check clean" ($r[$c].check -match 'missing=0 differing=0 extra=0' -and $lines[$c] -match '(^| )conflicts=0 ' -and $lines[$c] -match 'mismatched=0 ') ("{0} conflicts={1} mismatched={2}" -f $r[$c].check, (Get-Field $lines[$c] '(?<=^| )conflicts'), (Get-Field $lines[$c] 'mismatched'))
    }
    $script:RocketsHost = $r['host']
}
function Get-FlyAll([string]$Tag) {
    $f = @{}
    foreach ($i in $all) { $line = Invoke-Oni $i "rocketfly list f$Tag" 30; $f[$i] = @{ Line = $line; Json = (Get-OniJson $i "rocketfly_f$Tag") } }
    return $f
}
function Find-Fly($Json, [int]$NetId) { if ($null -eq $Json) { return $null }; return @($Json.crafts | Where-Object { $_.netId -eq $NetId }) | Select-Object -First 1 }
function Wait-FlightAll([int]$Craft, [string]$Pattern, [int]$TimeoutSec, [string]$Tag) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $n = 0
    while ($true) {
        Assert-OniSingle
        $n++; $f = Get-FlyAll "$Tag$n"
        $bad = @($all | Where-Object { $x = Find-Fly $f[$_].Json $Craft; $null -eq $x -or $x.flightKey -notmatch $Pattern })
        if ($bad.Count -eq 0 -or (Get-Date) -gt $deadline) { return @{ Ok = ($bad.Count -eq 0); F = $f; Bad = $bad } }
        Start-Sleep -Seconds 2
    }
}
function Compare-FlyAll([string]$Stage, $W, [int]$Craft, [switch]$WithCargo) {
    $h = Find-Fly $W.F['host'].Json $Craft
    foreach ($c in $clientList) {
        $x = Find-Fly $W.F[$c].Json $Craft; $j = $W.F[$c].Json; $hj = $W.F['host'].Json
        $diffs = @()
        if ($null -eq $h -or $null -eq $x -or $h.flightKey -ne $x.flightKey) { $diffs += "flight host='$($h.flightKey)' $c='$($x.flightKey)'" }
        if ($WithCargo -and ($null -eq $x -or $h.cargo -ne $x.cargo)) { $diffs += "cargo host='$($h.cargo)' $c='$($x.cargo)'" }
        if ($hj.fogDigest -ne $j.fogDigest) { $diffs += "fog host=$($hj.fog) $c=$($j.fog)" }
        if ($hj.space -ne $j.space) { $diffs += "space host=$($hj.space) $c=$($j.space)" }
        if (-not (($W.F[$c].Line -match 'flightConflicts=0 ') -and ($W.F[$c].Line -match 'noPad=0 '))) { $diffs += "counters " + (Get-Field $W.F[$c].Line 'flightConflicts') + ' noPad=' + (Get-Field $W.F[$c].Line 'noPad') }
        Check "$Stage identical on host and $c$(if ($WithCargo) { ' (with cargo)' })" ($diffs.Count -eq 0) ($(if ($diffs.Count -eq 0) { "flight='$($h.flightKey)'$(if ($WithCargo) { " cargo='$($h.cargo)'" })" } else { $diffs -join '; ' }))
    }
}
# NetId -> world id of every duplicant (rocketfly dupes: "NetId:name@wWORLD/CELL").
function Get-DupeWorlds([string]$Instance) {
    $map = @{}
    foreach ($tok in ((Invoke-Oni $Instance 'rocketfly dupes' 30) -split ' ')) { if ($tok -match '^(\d+):.*@w(-?\d+)/') { $map[[int]$Matches[1]] = [int]$Matches[2] } }
    return $map
}

"MODE seed=$Seed homes=$Homes clients=$($clientList -join ',') run=$(-not $SkipRun) rocket=$(-not $SkipRocket) reload=$(-not $SkipReload) template=$Template"
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-three'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false; $quitDone = $false; $prefsSaved = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Set-OniInstances $all
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
foreach ($i in $all) { Clear-OniHarness $i }
Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
if ($Window -match '^(\d+)x(\d+)$') {
    # Four windows at the owner's resolution cost GPU memory; the prefs (shared with the normal game) come back at the end.
    & "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save | Select-Object -First 1
    $prefsSaved = $true
    & "$script:OniRoot\scripts\screen_prefs.ps1" -Mode set -Width ([int]$Matches[1]) -Height ([int]$Matches[2]) -FullScreen 0 | Select-Object -First 1
}
$cluster = if ($Homes -eq 6) { '' } else { "|clusters/OniTogetherSharedUniverseH$Homes" }
$dll = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded\mods\Dev\ONI_Together_dev\ONI_Together.dll'
$templatePath = if ($Template -eq 'auto') { "$script:OniRoot\templates\three-" + $(if (Test-Path $dll) { (Get-FileHash $dll -Algorithm SHA256).Hash.Substring(0, 16).ToLower() } else { 'nodll' }) + "-s$Seed-h$Homes.sav" } elseif ($Template -eq 'none') { '' } else { $Template }
try {
    # --- 1. dedicated server with a fresh universe (worldgen, or this build's template of the same seed) --------------
    Assert-OniMemory host $MinCommitGB
    if ($templatePath -ne '' -and (Test-Path $templatePath)) {
        New-Item -ItemType Directory -Force "$saveFiles\$Colony" | Out-Null
        $savePath = "$saveFiles\$Colony\$Colony.sav"
        Copy-Item $templatePath $savePath -Force
        "TEMPLATE loading $templatePath"
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" }
        Start-OniInstance host -Server
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
        $hs = Wait-Status host 'inSession=True.*inGame=True' 600
        if (-not $hs.Ok) { throw 'host did not load the template' }
        "HOST HOSTING the template after {0:N0}s" -f $hs.Seconds
    } else {
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony$cluster" }
        Start-OniInstance host -Server
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
        $t0 = Get-Date
        $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
        @(Get-OniResultLines host | Where-Object { $_ -match 'auto new' }) | ForEach-Object { "  $_" }
        if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed after $([int]((Get-Date) - $t0).TotalSeconds) s: $hosting" }
        $savePath = if ($hosting -match 'save=(.+?\.sav)') { $Matches[1] } else { '' }
        "HOST HOSTING after {0:N0}s save=$savePath" -f ((Get-Date) - $t0).TotalSeconds
        if ($templatePath -ne '' -and (Test-Path $savePath)) {
            New-Item -ItemType Directory -Force (Split-Path $templatePath -Parent) | Out-Null
            Copy-Item $savePath $templatePath -Force
            "TEMPLATE saved $templatePath (the next run with this build, seed and homes skips worldgen)"
        }
    }
    Check 'universe save exists' ($savePath -ne '' -and (Test-Path $savePath)) $savePath
    $h0 = Wait-Claims host 'h0' { param($j) $j.shared } 30
    $start = @($h0.Json.homes | Where-Object { $_.start }) | Select-Object -First 1
    $fresh = @($h0.Json.homes | Where-Object { $_.pod -and -not $_.start -and "$($_.owner)" -eq '' } | Sort-Object { [int]$_.world })
    Check "shared universe with $Homes homes, nothing claimed (dedicated)" ($h0.Ok -and @($h0.Json.homes).Count -eq $Homes -and [int]$h0.Json.claimed -eq 0) ("homes={0} claimed={1}" -f @($h0.Json.homes).Count, $h0.Json.claimed)
    if ($fresh.Count -lt $clientList.Count) { throw "only $($fresh.Count) fresh homes for $($clientList.Count) clients" }
    "TARGETS " + (($clientList | ForEach-Object -Begin { $k = 0 } -Process { "$_->w$($fresh[$k].world)"; $k++ }) -join ' ') + " start=w$($start.world)"
    Format-OniMemory $all

    # --- 2. the clients join one after another, each claims a fresh home by another path ----------------------------
    for ($k = 0; $k -lt $clientList.Count; $k++) {
        $c = $clientList[$k]; $w = [int]$fresh[$k].world
        $how = @('picker', 'auto-claim', 'forced')[$k]
        $launchEnv = if ($how -eq 'auto-claim') { @{ ONI_TOGETHER_AUTO_CLAIM = "$w" } } else { @{} }
        Start-OniClient $c $launchEnv 600 $MinCommitGB; $j = $script:LastClient
        "CLIENT $c READY after {0:N0}s ($how): {1}" -f $j.Seconds, $j.Status
        if (-not $j.Ok) { throw $j.Why }
        "DIALOGS $c " + (Invoke-Oni $c 'dialogs close' 20)
        if ($how -eq 'picker') {
            $p0 = Wait-Picker $c "p0$k" { param($x) $x.open -and $x.step -eq 'homes' } 60
            Check "$c picker opened by itself" ($p0.Ok -and $p0.Json.autoOpened) ("open={0} step={1} auto={2}" -f $p0.Json.open, $p0.Json.step, $p0.Json.autoOpened)
            $r = Invoke-Oni $c "picker select $w" 20
            $p1 = Wait-Picker $c "p1$k" { param($x) [int]$x.selected -eq $w } 10
            Check "$c selected w$w in the picker: a fresh home with a printed crew" ($p1.Ok -and $p1.Json.arrival -eq 'PrintCrew' -and $p1.Json.buttons.claim.enabled) ("{0} arrival={1}" -f ($r -replace '^.*=> ', ''), $p1.Json.arrival)
            $r = Invoke-Oni $c 'picker claim' 20
            Check "$c pressed the picker's claim button" ($r -match 'claim: pressed') $r
        } elseif ($how -eq 'forced') {
            $p0 = Wait-Picker $c "p0$k" { param($x) $x.open } 60
            Check "$c picker opened by itself" ($p0.Ok -and $p0.Json.autoOpened) ("open={0} auto={1}" -f $p0.Json.open, $p0.Json.autoOpened)
            $r = Invoke-Oni $c "claim $w force" 20
            Check "$c forced claim of w$w sent" ($r -match 'sent request') $r
        }
        $cl = Wait-Claims $c "c$k" { param($x) $x.phase -eq 'HasHome' } 120
        $script:HomeOf[$c] = [int]$cl.Json.home; $script:KeyOf[$c] = $cl.Json.localKey
        Check "$c owns w$w ($how)" ($cl.Ok -and [int]$cl.Json.home -eq $w) ("phase={0} home={1} last={2} '{3}'" -f $cl.Json.phase, $cl.Json.home, $cl.Json.last, $cl.Json.lastMessage)
        $pp = Wait-Picker $c "p2$k" { param($x) -not $x.open } 20
        if ($how -eq 'auto-claim') { Check "$c picker stayed closed (auto claim)" ($pp.Ok -and -not $pp.Json.autoOpened) ("open={0} auto={1}" -f $pp.Json.open, $pp.Json.autoOpened) }
        else { Check "$c picker closed on the answer, camera on the home" ($pp.Ok -and [int]$pp.Json.activeWorld -eq $w) ("open={0} activeWorld={1}" -f $pp.Json.open, $pp.Json.activeWorld) }
        $hk = Wait-Claims host "hk$k" { param($x) (Get-Home $x $w).owner -eq $script:KeyOf[$c] -and (Get-Home $x $w).dupes -ge 3 } 30
        Check "host records $c as owner of w$w with its crew" $hk.Ok (Show-Home (Get-Home $hk.Json $w))
        $online = @($clientList[0..$k])
        Test-Shared "claim$k" $online $c
        Invoke-PausedDiff "claim$k" $online
        Format-OniMemory $all
    }
    Check 'distinct player keys' (@($script:KeyOf.Values | Select-Object -Unique).Count -eq $clientList.Count) (($clientList | ForEach-Object { "$_=$($script:KeyOf[$_])" }) -join ' ')
    Check 'no claim refused by the host' ((Count-Log host 'Claim refused') -eq 0) ("refused={0}" -f (Count-Log host 'Claim refused'))
    $allIds = Get-NetIds (Get-Dupes host 'hall')

    # --- 3. everyone at speed 3 for -RunMinutes -------------------------------------------------------------------
    if (-not $SkipRun) {
        Invoke-Oni host 'speed 2' 20 | Out-Null
        $s = Invoke-Oni host 'status' 20
        $runStart = Get-Date; $time0 = [double](Get-Field $s 'time')
        "RUN {0} min at speed 3 from game time {1} (paused={2})" -f $RunMinutes, $time0, (Get-Field $s 'paused')
        $runEnd = $runStart.AddMinutes($RunMinutes); $nextReport = $runStart.AddSeconds(60)
        while ((Get-Date) -lt $runEnd) {
            Start-Sleep -Seconds 5
            Assert-OniSingle
            if ((Get-Date) -ge $nextReport) {
                $nextReport = $nextReport.AddSeconds(60)
                "  t+{0:N0}s " -f ((Get-Date) - $runStart).TotalSeconds + (($all | ForEach-Object { $x = Invoke-Oni $_ 'status' 20; "{0} time={1} paused={2} ids={3}" -f $_, (Get-Field $x 'time'), (Get-Field $x 'paused'), (Get-Field $x 'ids') }) -join ' | ')
            }
        }
        $s = Invoke-Oni host 'status' 20
        $wall = ((Get-Date) - $runStart).TotalSeconds
        "RATE host game seconds per wall second: {0:N2} (3.00 = full speed 3)" -f (([double](Get-Field $s 'time') - $time0) / $wall)
        Format-OniMemory $all
        $p = Test-ToggleAll host 'True' $all
        Check 'everyone paused after the run' $p.Ok $p.Detail
        Start-Sleep -Seconds 8
        $times = @{}; foreach ($i in $all) { $times[$i] = [double](Get-Field (Invoke-Oni $i 'status' 20) 'time') }
        Check 'clocks agree after the run' (@($clientList | Where-Object { [Math]::Abs($times[$_] - $times['host']) -ge 1.0 }).Count -eq 0) (($all | ForEach-Object { "$_=$($times[$_])" }) -join ' ')
        foreach ($i in $all) { Invoke-Oni $i 'census crun' 30 | Out-Null }
        foreach ($c in $clientList) { $cp = Compare-CensusPair host $c 'run'; ("CENSUS host={0} {1}={2} " -f $cp.RefIds, $c, $cp.OtherIds) + (($cp.Diffs | Select-Object -First 12) -join '; ') }
        Test-EntDiff 'run' $clientList
        Test-Shared 'run' $clientList
        $p = Test-ToggleAll host 'False' $all
        Check 'everyone resumed after the run checks' $p.Ok $p.Detail
    }

    # --- 4. rocket from home A (1st client) to home B (2nd client; the start world with one client) -----------------
    $craft = -1; $padBNetId = ''
    if (-not $SkipRocket) {
        $homeA = $script:HomeOf[$clientList[0]]
        $homeB = if ($clientList.Count -ge 2) { $script:HomeOf[$clientList[1]] } else { [int]$start.world }
        $owner = $clientList[0]
        Invoke-Oni host 'pause' 20 | Out-Null
        $padA = Get-Field (Invoke-Oni host "rocketbuild findpad $homeA" 60) 'padcell'
        $padB = Get-Field (Invoke-Oni host "rocketbuild findpad $homeB" 60) 'padcell'
        if (-not $padA -or -not $padB) { throw "no pad location A=$padA B=$padB" }
        $pa = Invoke-Oni host "rocketbuild pad $padA" 30
        $pb = Invoke-Oni host "rocketbuild pad $padB" 30
        Check "pads built on A (w$homeA) and B (w$homeB)" (($pa -match '=> pad=') -and ($pb -match '=> pad=')) "$pa | $pb"
        $padBNetId = "cell:$padB"
        Start-Sleep -Seconds 2
        $built = Invoke-Oni host "rocketbuild cell:$padA $Engine $Habitat" 30
        Check 'rocket built on A' (($built -match '=> built craft=') -and ($built -notmatch 'FAILED')) $built
        $craft = [int](Get-Field $built 'craft')
        if ($craft -ne 0 -and $Extra) {
            $extras = @($Extra -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
            for ($i = 0; $i -lt $extras.Count; $i++) {
                Start-Sleep -Seconds 1
                $ex = Invoke-Oni host "rocketbuild above craft:${craft}:$i $($extras[$i])" 30
                Check "rocket extra $($extras[$i]) added on A" (($ex -match '=> above ') -and ($ex -notmatch 'FAILED')) $ex
            }
        }
        Start-Sleep -Seconds 4
        "FUEL " + (Invoke-Oni host "rocketfly fuel $craft" 30)
        $load = Invoke-Oni host "rocketfly cargo $craft $CargoItem $CargoKg" 30
        Check 'cargo loaded on the host' ($load -match '=> stored') $load
        Compare-RocketsAll 'rocket built:' 'b'; $rh = $script:RocketsHost
        $interior = [int](@($rh.crafts | Where-Object { $_.netId -eq $craft }) | Select-Object -First 1).interior
        $crew = Invoke-Oni host "rocketfly crew $craft all in" 30
        Check "host assigned A's crew" ($crew -match '=> done crew in x[1-9]') $crew
        Invoke-Oni host "rocketfly board $craft request" 30 | Out-Null
        Invoke-Oni host 'speed 2' 20 | Out-Null
        Invoke-Oni host 'unpause' 20 | Out-Null
        $boarded = $false; $deadline = (Get-Date).AddSeconds($BoardSeconds)
        while ((Get-Date) -lt $deadline -and -not $boarded) {
            Start-Sleep -Seconds 5
            $hw = Get-DupeWorlds host
            $boarded = @($hw.Values | Where-Object { $_ -eq $interior }).Count -gt 0
        }
        Invoke-Oni host 'pause' 20 | Out-Null
        Start-Sleep -Seconds 2
        $hw = Get-DupeWorlds host
        $inside = @($hw.Keys | Where-Object { $hw[$_] -eq $interior })
        "INFO a crew duplicant boarded (host): interior=w$interior inside=$($inside -join ',')"
        if ($boarded) {
            foreach ($c in $clientList) { $cw = Get-DupeWorlds $c; Check "boarded duplicants inside on $c too" (@($inside | Where-Object { $cw[$_] -ne $interior }).Count -eq 0) (($inside | ForEach-Object { "$_ $c=w$($cw[$_])" }) -join '; ') }
        }
        # The owner of A asks for the flight (requests; the host decides).
        "REVEAL " + (Invoke-Oni host "rocketfly reveal world:$homeA world:$homeB" 30)
        Start-Sleep -Seconds 3
        $d = Invoke-Oni $owner "rocketfly dest $craft world:$homeB" 30
        Check "$owner destination B is a request" ($d -match '=> requested') $d
        Start-Sleep -Seconds 2
        $p = Invoke-Oni $owner "rocketfly pad $craft $padBNetId" 30
        Check "$owner landing pad is a request" ($p -match '=> requested') $p
        Start-Sleep -Seconds 2
        $fd = Wait-FlightAll $craft 'Grounded@.*pads=\d+:' 20 'd'
        Compare-FlyAll 'destination set:' $fd $craft
        $hc = if ($fd.F['host'] -and $fd.F['host'].Json) { Find-Fly $fd.F['host'].Json $craft } else { $null }
        $padBLanded = if ($hc -and $hc.flightKey -match "pads=.*\b${homeB}:(-?\d+)") { $Matches[1] } else { '-?[1-9]\d*' }
        $l = Invoke-Oni $owner "rocketfly launch $craft force" 30
        Check "$owner launch is a request" ($l -match '=> requested') $l
        Invoke-Oni host 'unpause' 20 | Out-Null
        $w = Wait-FlightAll $craft '^InFlight@' 90 'l'
        Check 'in flight on every side' $w.Ok ("not yet: " + ($w.Bad -join ','))
        foreach ($c in $clientList) { Check "$c played the host launch" ([int](Get-Field $w.F[$c].Line 'launches') -ge 1) ('launches=' + (Get-Field $w.F[$c].Line 'launches')) }
        Invoke-Oni host 'pause' 20 | Out-Null
        Start-Sleep -Seconds 3
        Compare-FlyAll 'in flight:' (Wait-FlightAll $craft '^InFlight@' 10 'm') $craft
        "FF " + (Invoke-Oni host "rocketfly ff $craft" 60)
        Invoke-Oni host 'unpause' 20 | Out-Null
        $w = Wait-FlightAll $craft "^Grounded@.* pad=$padBLanded " 120 'g'
        Invoke-Oni host 'pause' 20 | Out-Null
        Check "landed on the pad of B on every side" $w.Ok ("not yet: " + ($w.Bad -join ','))
        foreach ($c in $clientList) { Check "$c played the host landing" ([int](Get-Field $w.F[$c].Line 'landings') -ge 1) ('landings=' + (Get-Field $w.F[$c].Line 'landings')) }
        Compare-RocketsAll 'landed on B:' 'l'; $rh = $script:RocketsHost
        $iw = @($rh.worlds | Where-Object { $_.id -eq $interior }) | Select-Object -First 1
        Check 'interior parent is B' ($null -ne $iw -and [int]$iw.parent -eq $homeB) ("interior=w$interior parent=" + $iw.parent)
        $onB = $false
        if ($inside.Count -gt 0) {
            Invoke-Oni host "rocketfly board $craft release" 30 | Out-Null
            Invoke-Oni host 'unpause' 20 | Out-Null
            $deadline = (Get-Date).AddSeconds($BoardSeconds)
            while ((Get-Date) -lt $deadline -and -not $onB) {
                Start-Sleep -Seconds 5
                $hw = Get-DupeWorlds host
                $onB = @($inside | Where-Object { $hw[$_] -eq $homeB }).Count -gt 0
            }
            Invoke-Oni host 'pause' 20 | Out-Null
            Start-Sleep -Seconds 3
        }
        $hw = Get-DupeWorlds host
        $script:CrewMoved = $onB
        "INFO crew arrived on B (w$homeB, host): $onB"
        foreach ($c in $clientList) { $cw = Get-DupeWorlds $c; Check "crew on the same worlds on host and $c" (@($inside | Where-Object { $hw[$_] -ne $cw[$_] }).Count -eq 0) (($inside | ForEach-Object { "$_ host=w$($hw[$_]) $c=w$($cw[$_])" }) -join '; ') }
        # Cargo: each client looks at B's pad, so its chunk subscription carries the storages.
        foreach ($c in $clientList) { Invoke-Oni $c "camera $padB 30" 20 | Out-Null }
        Start-Sleep -Seconds 5
        Compare-FlyAll 'on B:' (Wait-FlightAll $craft '^Grounded@' 10 'z') $craft -WithCargo
        Test-EntDiff 'flight' $clientList
        Invoke-Oni host 'unpause' 20 | Out-Null
    }

    # --- 5. save, everyone quits, reload, the three rejoin -----------------------------------------------------------
    if (-not $SkipReload) {
        $allIds = Get-NetIds (Get-Dupes host 'hsave')
        $s = Invoke-Oni host 'save' 180
        Check 'host saved the universe' ($s -match ("saved .*claims={0}" -f $clientList.Count)) $s
        foreach ($c in $clientList) { "QUIT $c " + (Stop-OniInstance $c) }
        "QUIT host " + (Stop-OniInstance host)
        Stop-OniProcesses
        $quitDone = $true
        Save-Phase 'p1'
        foreach ($i in $all) { Clear-OniHarness $i }
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" }
        Assert-OniMemory host $MinCommitGB
        Start-OniInstance host -Server
        $quitDone = $false
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready after the reload' }
        $r3 = Wait-Status host 'inSession=True.*inGame=True' 600
        "HOST RELOADED after {0:N0}s" -f $r3.Seconds
        if (-not $r3.Ok) { throw 'host did not reload the universe save' }
        $h3 = Wait-Claims host 'h3' { param($x) $x.shared } 30
        foreach ($c in $clientList) { $e = Get-Home $h3.Json $script:HomeOf[$c]; Check "claim of $c persisted" ($null -ne $e -and $e.owner -eq $script:KeyOf[$c] -and $e.founded -and ($script:CrewMoved -or [int]$e.dupes -eq 3)) (Show-Home $e) }
        foreach ($c in $clientList) {
            Start-OniClient $c @{} 600 $MinCommitGB; $j = $script:LastClient
            "CLIENT $c REJOINED after {0:N0}s" -f $j.Seconds
            if (-not $j.Ok) { throw $j.Why }
            "DIALOGS $c " + (Invoke-Oni $c 'dialogs close' 20)
            $cl = Wait-Claims $c "r$c" { param($x) $x.phase -eq 'HasHome' } 60
            Check "$c rejoined with its home and key" ($cl.Ok -and [int]$cl.Json.home -eq $script:HomeOf[$c] -and $cl.Json.localKey -eq $script:KeyOf[$c]) ("phase={0} home={1} key={2}" -f $cl.Json.phase, $cl.Json.home, $cl.Json.localKey)
            Start-Sleep -Seconds 8   # longer than the picker's automatic-opening delay
            $pp = Wait-Picker $c "pr$c" { param($x) $true } 5
            Check "$c gets no picker (has a home)" (-not $pp.Json.open -and -not $pp.Json.autoOpened) ("open={0} auto={1}" -f $pp.Json.open, $pp.Json.autoOpened)
        }
        Check 'rejoin: no claim processed again' ((Count-Log host '\] Claim ') -eq 0) ("host claim lines={0}" -f (Count-Log host '\] Claim '))
        Test-Shared 'rejoin' $clientList; $hd = $script:SharedHostDupes
        Check 'rejoin: same duplicants as before the save, nobody printed twice' ((Get-NetIds $hd) -eq $allIds) ("now={0} before={1}" -f @($hd).Count, @($allIds -split ',').Count)
        if (-not $SkipRocket) {
            Compare-RocketsAll 'reloaded:' 'x'
            $f = Get-FlyAll 'x'
            $h = Find-Fly $f['host'].Json $craft
            Check 'the rocket is still on the pad of B after the reload' ($null -ne $h -and $h.flightKey -match "^Grounded@.* pad=$padBNetId ") ("'{0}'" -f $h.flightKey)
        }
        Invoke-PausedDiff 'rejoin' $clientList
    }
    Format-OniMemory $all
}
catch {
    $aborted = $true
    Stop-OniTest $_.Exception.Message
}
finally {
    if ($aborted) { $script:Failures++ }
    elseif (-not $quitDone) {
        foreach ($c in $clientList) { Stop-OniInstance $c | Out-Null }
        Stop-OniInstance host | Out-Null
        Stop-OniProcesses
    }
    & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    if ($prefsSaved) { & "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore | Select-Object -First 1 }
    foreach ($i in $all) { Remove-Item "$script:OniRoot\$i\env.txt" -Force -ErrorAction SilentlyContinue }
    Save-Phase 'final'
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
