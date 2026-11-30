# Rocket sync slice 1 on 188 (host + client, LAN): rocket assembly and interior worlds created by the host only.
#  1. join; both sides list the same crafts (NetId, name, hex, status, modules with cell/NetId, interior world) and worlds
#  2. host: debug instant build of a launch pad, then engine + habitat (rocketbuild) -> the client has the same craft,
#     modules, NetIds and the same interior world (id, offset, size); the client created it from the host's announcement
#  3. client: rocketop add (a cargo bay between engine and habitat) -> request; the host places a construction site and
#     the client replays it (habitat moves up on both); client: rocketop remove of that site -> both back to two modules
#  4. host save, both quit, host reloads, client rejoins -> crafts and interiors still identical (saved craft NetIds)
#  5. host removes the habitat -> the interior world goes on both sides, no fallback deletion, no conflicts
# Every step compares rockets_<name>.json of both sides. Not run yet (written with slice 1; parse-checked only).
#
# -Flight (slice 2, parse-checked only): a new shared universe (ONI_TOGETHER_AUTO=new), the client claims a fresh home B,
# the host (home A) builds a pad on A and on B, a rocket on A (engine, -Extra modules, habitat), fuels it and loads cargo:
#  1. host assigns its A duplicants as crew and summons them; waits until one is inside the interior (both sides agree)
#  2. client asks for destination B and B's pad, then launches (force: the game's debug launch) -> host Launching/InFlight,
#     the client plays the same launch from the host's state (launches>=1); flight, fog and POIs identical in flight
#  3. host fast-forwards the flight (rocketfly ff) -> lands on B's pad -> both Grounded on B's pad, interior parent = B
#  4. crew released on B; every crew duplicant is on the same world on both sides (and whether one stepped onto B)
#  5. client camera on B's pad; cargo, fog, POIs identical; rockets compare; per-entity diff 0
param([int]$World = -1, [string]$Engine = 'KeroseneEngineClusterSmall', [string]$Habitat = 'HabitatModuleSmall', [string]$Cargo = 'SolidCargoBaySmall', [switch]$SkipReload,
    [switch]$Flight, [int]$Seed = 424244, [string]$Colony = 'OTRocketFlight', [string]$Extra = 'SmallOxidizerTank,SolidCargoBaySmall',
    [string]$CargoItem = 'Iron', [int]$CargoKg = 200, [int]$BoardSeconds = 60, [int]$WorldGenTimeoutSec = 1800,
    [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
function Get-Field([string]$Line, [string]$Name) { if ($Line -match "$Name=(\S+)") { return $Matches[1] }; return '' }
$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Wait-Status([string]$Instance, [string]$Pattern, [int]$TimeoutSec) {
    $t0 = Get-Date; $deadline = $t0.AddSeconds($TimeoutSec); $s = ''
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $s = Invoke-Oni $Instance 'status' 20
        if ($s -match $Pattern) { break }
        Start-Sleep -Milliseconds 500
    }
    return @{ Status = $s; Seconds = ((Get-Date) - $t0).TotalSeconds; Ok = ($s -match $Pattern) }
}
function Start-Pair([string]$Stage) {
    Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw "$Stage host harness not ready within 90 s" }
    $r = Wait-Status host 'inSession=True.*inGame=True' 300
    if (-not $r.Ok) { throw "$Stage host did not load the save and start the server" }
    "$Stage HOST READY after {0:N0}s" -f $r.Seconds
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw "$Stage client harness not ready within 90 s" }
    $c = Wait-Status client 'client=InGame' 300
    if (-not $c.Ok) { throw "$Stage client did not get into the game" }
    "$Stage CLIENT READY after {0:N0}s" -f $c.Seconds
    Start-Sleep -Seconds 5   # the host's craft roster follows the client's Ready
}
# Quits both and keeps this phase's harness folders and Player.logs (the next Start-Pair clears the folders).
function Stop-Pair([string]$Phase) {
    Invoke-Oni client 'quit' 15 | Out-Null
    Invoke-Oni host 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
    Stop-OniProcesses
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$script:Run\$Phase-$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$script:Run\$Phase-$instance-Player.log" -ErrorAction SilentlyContinue
    }
}
function Get-Rockets([string]$Name) {
    $hl = Invoke-Oni host "rockets h$Name" 30
    $cl = Invoke-Oni client "rockets c$Name" 30
    return @{ Host = (Get-OniJson host "rockets_h$Name"); Client = (Get-OniJson client "rockets_c$Name"); HostLine = $hl; ClientLine = $cl }
}
function Format-Craft($c) {
    $mods = @($c.modules | ForEach-Object { '{0}{1}@{2}#{3}' -f $_.prefab, $(if ($_.complete) { '' } else { '~' }), $_.cell, $_.netId }) -join ','
    return '{0}:{1}@{2}/{3}[{4}]w{5}@{6}/{7}' -f $c.netId, $c.name, $c.location, $c.status, $mods, $c.interior, $c.interiorOffset, $c.interiorSize
}
function Format-World($w) { return '{0}:{1}@{2}/{3}i{4}p{5}' -f $w.id, $w.name, $w.offset, $w.size, $w.interior, $w.parent }
# Same crafts (every field above) and same worlds on both sides.
function Compare-Rockets([string]$Stage, $R) {
    $hc = @($R.Host.crafts | ForEach-Object { Format-Craft $_ } | Sort-Object)
    $cc = @($R.Client.crafts | ForEach-Object { Format-Craft $_ } | Sort-Object)
    $craftDiff = @(Compare-Object $hc $cc | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" })
    Check "$Stage crafts identical" ($craftDiff.Count -eq 0) ("host={0} client={1} {2}" -f $hc.Count, $cc.Count, ($craftDiff -join ' '))
    $hw = @($R.Host.worlds | ForEach-Object { Format-World $_ } | Sort-Object)
    $cw = @($R.Client.worlds | ForEach-Object { Format-World $_ } | Sort-Object)
    $worldDiff = @(Compare-Object $hw $cw | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" })
    Check "$Stage worlds identical" ($worldDiff.Count -eq 0) ("host={0} client={1} {2}" -f $hw.Count, $cw.Count, ($worldDiff -join ' '))
    Check "$Stage client check clean" ($R.Client.check -match 'missing=0 differing=0 extra=0') $R.Client.check
    Check "$Stage no interior conflicts" (($R.ClientLine -match '(^| )conflicts=0 ') -and ($R.ClientLine -match 'mismatched=0 ') -and ($R.ClientLine -match 'doorGuards=0')) ((Get-Field $R.ClientLine '(?<=^| )conflicts') + ' ' + (Get-Field $R.ClientLine 'mismatched') + ' ' + (Get-Field $R.ClientLine 'doorGuards'))
}
function Find-Craft($Json, [int]$NetId) { return @($Json.crafts | Where-Object { $_.netId -eq $NetId }) | Select-Object -First 1 }

# --- slice 2: flight between two homes ------------------------------------------------------------------------
function Set-OniEnv([string]$Instance, [hashtable]$Vars) {
    $lines = @($Vars.GetEnumerator() | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value })
    [IO.File]::WriteAllLines("$script:OniRoot\$Instance\env.txt", $lines, (New-Object Text.UTF8Encoding($false)))
}
function Get-Fly([string]$Name) {
    $hl = Invoke-Oni host "rocketfly list h$Name" 30
    $cl = Invoke-Oni client "rocketfly list c$Name" 30
    return @{ Host = (Get-OniJson host "rocketfly_h$Name"); Client = (Get-OniJson client "rocketfly_c$Name"); HostLine = $hl; ClientLine = $cl }
}
function Find-Fly($Json, [int]$NetId) { return @($Json.crafts | Where-Object { $_.netId -eq $NetId }) | Select-Object -First 1 }
# Polls both sides until the craft's flightKey matches $Pattern on both.
function Wait-Flight([int]$Craft, [string]$Pattern, [int]$TimeoutSec, [string]$Tag) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $i = 0
    while ($true) {
        Assert-OniSingle
        $i++; $f = Get-Fly "$Tag$i"
        $h = Find-Fly $f.Host $Craft; $c = Find-Fly $f.Client $Craft
        $ok = $null -ne $h -and $null -ne $c -and $h.flightKey -match $Pattern -and $c.flightKey -match $Pattern
        if ($ok -or (Get-Date) -gt $deadline) { return @{ Ok = $ok; F = $f; H = $h; C = $c } }
        Start-Sleep -Seconds 2
    }
}
function Compare-Fly([string]$Stage, $W, [switch]$WithCargo) {
    Check "$Stage flight identical" ($null -ne $W.H -and $null -ne $W.C -and $W.H.flightKey -eq $W.C.flightKey) ("host='{0}' client='{1}'" -f $W.H.flightKey, $W.C.flightKey)
    if ($WithCargo) { Check "$Stage cargo identical" ($W.H.cargo -eq $W.C.cargo) ("host='{0}' client='{1}'" -f $W.H.cargo, $W.C.cargo) }
    Check "$Stage fog identical" ($W.F.Host.fogDigest -eq $W.F.Client.fogDigest) ("host={0} client={1}" -f $W.F.Host.fog, $W.F.Client.fog)
    Check "$Stage space POIs identical" ($W.F.Host.space -eq $W.F.Client.space) ("host={0} client={1} pois={2}" -f $W.F.Host.space, $W.F.Client.space, (@($W.F.Host.pois).Count))
    Check "$Stage client flight counters clean" (($W.F.ClientLine -match 'flightConflicts=0 ') -and ($W.F.ClientLine -match 'noPad=0 ')) ((Get-Field $W.F.ClientLine 'flightConflicts') + ' noPad=' + (Get-Field $W.F.ClientLine 'noPad') + ' ' + (Get-Field $W.F.ClientLine 'lastConflict'))
}
# NetId -> world id of every duplicant (rocketfly dupes: "NetId:name@wWORLD/CELL").
function Get-DupeWorlds([string]$Instance) {
    $map = @{}
    foreach ($tok in ((Invoke-Oni $Instance 'rocketfly dupes' 30) -split ' ')) { if ($tok -match '^(\d+):.*@w(-?\d+)/') { $map[[int]$Matches[1]] = [int]$Matches[2] } }
    return $map
}
function Invoke-EntDiff([string]$Tag) {
    Invoke-Oni host "entities h$Tag" 120 | Out-Null
    Invoke-Oni client "entities c$Tag" 120 | Out-Null
    Invoke-Oni client "entdiff $script:OniRoot\host\harness\entities_h$Tag.json $script:OniRoot\client\harness\entities_c$Tag.json hc$Tag 150" 180 | Out-Null
    $report = "$script:OniRoot\client\harness\entdiff_hc$Tag.txt"
    if (-not (Test-Path $report)) { return @{ Divergent = -1; Lines = @("ENTDIFF $Tag missing") } }
    $lines = @(Get-Content $report)
    $divergent = if ($lines.Count -gt 0 -and $lines[0] -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    return @{ Divergent = $divergent; Lines = @($lines | Where-Object { $_ -match '^(ENTDIFF|  PREFAB)' } | Select-Object -First 16) }
}
function Invoke-FlightScenario {
    $saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
    Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item $_.FullName -Recurse -Force }
    Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Recurse -Force -ErrorAction SilentlyContinue
    Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s' }
    $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
    if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed: $hosting" }
    Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = 'first' }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s' }
    $c = Wait-Status client 'client=InGame' 600
    if (-not $c.Ok) { throw 'client did not get into the game' }
    $deadline = (Get-Date).AddSeconds(120); $homeB = -1
    while ((Get-Date) -lt $deadline -and $homeB -lt 0) {
        Invoke-Oni client 'claims cf' 20 | Out-Null
        $j = Get-OniJson client 'claims_cf'
        if ($null -ne $j -and $j.phase -eq 'HasHome') { $homeB = [int]$j.home } else { Start-Sleep -Seconds 2 }
    }
    Invoke-Oni host 'claims hf' 20 | Out-Null
    $hj = Get-OniJson host 'claims_hf'
    $homeA = [int](@($hj.homes | Where-Object { $_.owner -eq $hj.localKey }) | Select-Object -First 1).world
    Check 'two homes: host A and client B' ($homeB -ge 0 -and $homeA -ge 0 -and $homeA -ne $homeB) "A=$homeA B=$homeB"
    if ($homeB -lt 0) { throw 'client has no home' }
    Invoke-Oni host 'pause' 20 | Out-Null
    "WORLDS " + (Invoke-Oni host 'rocketfly worlds' 30)

    # pads on A and B, rocket on A
    $padA = Get-Field (Invoke-Oni host "rocketbuild findpad $homeA" 60) 'padcell'
    $padB = Get-Field (Invoke-Oni host "rocketbuild findpad $homeB" 60) 'padcell'
    if (-not $padA -or -not $padB) { throw "no pad location A=$padA B=$padB" }
    $pa = Invoke-Oni host "rocketbuild pad $padA" 30
    $pb = Invoke-Oni host "rocketbuild pad $padB" 30
    Check 'pads built on A and B' (($pa -match '=> pad=') -and ($pb -match '=> pad=')) "$pa | $pb"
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
    Compare-Rockets 'flight built' (Get-Rockets 'f1')

    # 1. crew
    $crew = Invoke-Oni host "rocketfly crew $craft all in" 30
    Check 'host assigned crew' ($crew -match '=> done crew in x[1-9]') $crew
    Invoke-Oni host "rocketfly board $craft request" 30 | Out-Null
    $w = Wait-Flight $craft 'crewReq=1 crew=\d' 20 'fc'
    Compare-Fly 'crew assigned' $w
    $interior = [int](Find-Craft (Get-Rockets 'f2').Host $craft).interior
    Invoke-Oni host 'speed 3' 20 | Out-Null
    Invoke-Oni host 'unpause' 20 | Out-Null
    $boarded = $false; $deadline = (Get-Date).AddSeconds($BoardSeconds)
    while ((Get-Date) -lt $deadline -and -not $boarded) {
        Start-Sleep -Seconds 5
        $hw = Get-DupeWorlds host
        $boarded = @($hw.Values | Where-Object { $_ -eq $interior }).Count -gt 0
    }
    Invoke-Oni host 'pause' 20 | Out-Null
    Start-Sleep -Seconds 2
    $hw = Get-DupeWorlds host; $cw = Get-DupeWorlds client
    $inside = @($hw.Keys | Where-Object { $hw[$_] -eq $interior })
    "INFO a crew duplicant boarded (host): interior=w$interior inside=$($inside -join ',')"
    if ($boarded) {
        Check 'boarded duplicants are inside on the client too' (@($inside | Where-Object { $cw[$_] -ne $interior }).Count -eq 0) (($inside | ForEach-Object { "$_ host=w$($hw[$_]) client=w$($cw[$_])" }) -join '; ')
    }

    # 2. client: destination B, B's pad, launch
    "REVEAL " + (Invoke-Oni host "rocketfly reveal world:$homeA world:$homeB" 30)
    Start-Sleep -Seconds 3
    $d = Invoke-Oni client "rocketfly dest $craft world:$homeB" 30
    Check 'client destination is a request' ($d -match '=> requested') $d
    Start-Sleep -Seconds 2
    $p = Invoke-Oni client "rocketfly pad $craft $padBNetId" 30
    Check 'client landing pad is a request' ($p -match '=> requested') $p
    Start-Sleep -Seconds 2
    $w = Wait-Flight $craft 'Grounded@.*pads=\d+:' 20 'fd'
    Compare-Fly 'destination set' $w
    $padBLanded = if ($w.H -and $w.H.flightKey -match "pads=.*\b${homeB}:(-?\d+)") { $Matches[1] } else { '-?[1-9]\d*' }
    $l = Invoke-Oni client "rocketfly launch $craft force" 30
    Check 'client launch is a request' ($l -match '=> requested') $l
    Invoke-Oni host 'unpause' 20 | Out-Null
    $w = Wait-Flight $craft '^InFlight@' 90 'fl'
    Check 'both sides in flight' $w.Ok ("host='{0}' client='{1}'" -f $w.H.flightKey, $w.C.flightKey)
    Check 'the client played the host launch' ([int](Get-Field $w.F.ClientLine 'launches') -ge 1) ('launches=' + (Get-Field $w.F.ClientLine 'launches') + ' blocked=' + (Get-Field $w.F.ClientLine 'blocked'))
    Invoke-Oni host 'pause' 20 | Out-Null
    Start-Sleep -Seconds 3
    $w = Wait-Flight $craft '^InFlight@' 10 'fm'
    Compare-Fly 'in flight' $w
    Check 'client interpolates progress below the next hex' ([double]$w.C.progress -lt 600) "host=$($w.H.progress) client=$($w.C.progress)"

    # 3. fast-forward to B and land on its pad
    "FF " + (Invoke-Oni host "rocketfly ff $craft" 60)
    Invoke-Oni host 'unpause' 20 | Out-Null
    $w = Wait-Flight $craft "^Grounded@.* pad=$padBLanded " 120 'fg'
    Invoke-Oni host 'pause' 20 | Out-Null
    Check 'landed on the pad of B on both sides' $w.Ok ("host='{0}' client='{1}'" -f $w.H.flightKey, $w.C.flightKey)
    Check 'the client played the host landing' ([int](Get-Field $w.F.ClientLine 'landings') -ge 1) ('landings=' + (Get-Field $w.F.ClientLine 'landings') + ' forced=' + (Get-Field $w.F.ClientLine 'forced'))
    $r = Get-Rockets 'f3'
    Compare-Rockets 'landed on B' $r
    $iw = @($r.Host.worlds | Where-Object { $_.id -eq $interior }) | Select-Object -First 1
    Check 'interior parent is B' ($null -ne $iw -and [int]$iw.parent -eq $homeB) ("interior=w$interior parent=" + $iw.parent)

    # 4. crew released on B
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
    $hw = Get-DupeWorlds host; $cw = Get-DupeWorlds client
    "INFO crew stepped onto B (host): $onB"
    Check 'crew duplicants on the same world on both sides' (@($inside | Where-Object { $hw[$_] -ne $cw[$_] }).Count -eq 0) (($inside | ForEach-Object { "$_ host=w$($hw[$_]) client=w$($cw[$_])" }) -join '; ')

    # 5. cargo (the client looks at B's pad so its chunk subscription carries the storages), fog, POIs, entities
    Invoke-Oni client "camera $padB 30" 20 | Out-Null
    Start-Sleep -Seconds 5
    $w = Wait-Flight $craft '^Grounded@' 10 'fz'
    Compare-Fly 'on B' $w -WithCargo
    $e = Invoke-EntDiff 'f'
    $e.Lines | ForEach-Object { "  $_" }
    Check 'per-entity diff 0 after the flight' ($e.Divergent -eq 0) "divergent=$($e.Divergent)"
}

"MODE world=$World engine=$Engine habitat=$Habitat cargo=$Cargo reload=$(-not $SkipReload)"
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
# The host writes its running game back to warehouse.sav at every join; the scenario puts the original back.
$script:Run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-rocket'
New-Item -ItemType Directory -Force $script:Run | Out-Null
$saveFile = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav"
Copy-Item $saveFile "$script:Run\warehouse.sav.before"
try {
    if ($Flight) { Invoke-FlightScenario; return }
    Start-Pair 'JOIN'
    Invoke-Oni host 'pause' 20 | Out-Null
    Compare-Rockets 'save' (Get-Rockets '0')

    # 2. host: pad + engine + habitat, debug instant build
    $find = Invoke-Oni host $(if ($World -ge 0) { "rocketbuild findpad $World" } else { 'rocketbuild findpad' }) 60
    $padCell = Get-Field $find 'padcell'
    if (-not $padCell) { throw "no launch pad location: $find" }
    $pad = Invoke-Oni host "rocketbuild pad $padCell" 30
    Check 'host built a launch pad' ($pad -match '=> pad=') $pad
    Start-Sleep -Seconds 2
    $built = Invoke-Oni host "rocketbuild cell:$padCell $Engine $Habitat" 30
    Check 'host built engine + habitat' ($built -match '=> built craft=') $built
    $craft = [int](Get-Field $built 'craft')
    Start-Sleep -Seconds 4
    $r = Get-Rockets '1'
    Compare-Rockets 'built' $r
    $hostCraft = Find-Craft $r.Host $craft
    $clientCraft = Find-Craft $r.Client $craft
    Check 'craft has an interior on the host' ($null -ne $hostCraft -and $hostCraft.interior -ge 0) (Format-Craft $hostCraft)
    Check 'client has the craft under the host NetId' ($null -ne $clientCraft) "craft=$craft"
    # created=A+B: A after a wait for the announcement, B inside the door's own spawn (announcement first)
    $created = (Get-Field $r.ClientLine 'created') -split '\+' | Where-Object { $_ -match '^\d+$' } | ForEach-Object { [int]$_ } | Measure-Object -Sum
    Check 'client created the host interior (not its own)' ($created.Sum -ge 1) ('created=' + (Get-Field $r.ClientLine 'created') + ' deferred=' + (Get-Field $r.ClientLine 'deferred'))

    # 3. client request: a cargo bay above the engine (a site), then remove it again
    $add = Invoke-Oni client "rocketop add craft:${craft}:bottom $Cargo" 30
    Check 'client add is a request' ($add -match '=> requested') $add
    Start-Sleep -Seconds 4
    $r = Get-Rockets '2'
    Compare-Rockets 'site added' $r
    $hostCraft = Find-Craft $r.Host $craft
    Check 'host placed the cargo site between engine and habitat' ($null -ne $hostCraft -and @($hostCraft.modules).Count -eq 3 -and -not $hostCraft.modules[1].complete) (Format-Craft $hostCraft)
    Check 'client request answered (not refused)' ((Get-Field $r.ClientLine 'refused') -match '/0$') ('refused=' + (Get-Field $r.ClientLine 'refused'))
    $remove = Invoke-Oni client "rocketop remove craft:${craft}:1" 30
    Check 'client remove is a request' ($remove -match '=> requested') $remove
    Start-Sleep -Seconds 4
    $r = Get-Rockets '3'
    Compare-Rockets 'site removed' $r
    $hostCraft = Find-Craft $r.Host $craft
    Check 'back to engine + habitat' ($null -ne $hostCraft -and @($hostCraft.modules).Count -eq 2) (Format-Craft $hostCraft)

    # 4. save, both quit, host reloads, client rejoins
    if (-not $SkipReload) {
        $save = Invoke-Oni host 'save' 60
        Check 'host saved' ($save -match '^saved') $save
        Stop-Pair 'built'
        Start-Pair 'RELOAD'
        Invoke-Oni host 'pause' 20 | Out-Null
        $r = Get-Rockets '4'
        Compare-Rockets 'reloaded' $r
        Check 'craft kept its NetId across the reload' ($null -ne (Find-Craft $r.Host $craft)) "craft=$craft"
    }

    # 5. host removes the habitat: the interior world goes on both sides
    $before = @($r.Host.worlds).Count
    $gone = Invoke-Oni host "rocketop remove craft:${craft}:top" 30
    Check 'host removed the habitat' ($gone -match '=> done') $gone
    Start-Sleep -Seconds 5
    $r = Get-Rockets '5'
    Compare-Rockets 'habitat removed' $r
    Check 'interior world gone' (@($r.Host.worlds).Count -eq ($before - 1)) ("worlds before={0} after={1}" -f $before, @($r.Host.worlds).Count)
    Check 'no fallback deletion on the client' ($r.ClientLine -match 'destroyFallbacks=0 ') ('destroyFallbacks=' + (Get-Field $r.ClientLine 'destroyFallbacks'))
}
catch {
    $aborted = $true
    Stop-OniTest $_.Exception.Message
}
finally {
    if ($aborted) {
        $script:Failures++
    } else {
        Stop-Pair 'final'
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    Copy-Item $saveFile "$script:Run\warehouse.sav.after" -ErrorAction SilentlyContinue
    Copy-Item "$script:Run\warehouse.sav.before" $saveFile -Force
    "save restored identical=" + ((Get-FileHash $saveFile).Hash -eq (Get-FileHash "$script:Run\warehouse.sav.before").Hash) + " artifacts=$script:Run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
