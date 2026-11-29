# Per-world printing pods on 188 (plan D4). The host generates a new universe without clicks and hosts it; the client joins
# and claims the first fresh home (ONI_TOGETHER_AUTO_CLAIM=first,random). Driven by the TestHarness "immigration" command
# (open/pick/reject press the real screen buttons):
#  1. every home has a pod (needs liweijin's HomeBaseSpawner, 7de16bc7) and its own timer; the start world took vanilla's
#     global timer and runs on a listen server (halts while unclaimed on a dedicated one, -Server); unclaimed homes halt;
#     the global timer mirrors the start world. Homes are read from the host's claim data, never by name or count.
#  2. the client copies the host's values (compared while paused); the client's home restarted at the first interval;
#     timers run independently.
#  3. "immigration time" opens printables at the client's home only; the client opens its pod and the host locks the client's
#     cards for that world; on a listen server the host opens the start world's pod at the same time (two screens, two sets).
#  4. the client prints at its home: only that world's printables are consumed (print count +1, next interval) and the
#     host's screen on the start world stays open; the host prints there next; the client then rejects its next printables.
#  5. save, quit, reload: the per-world timers survive without a second migration.
# -SharedImmigration hosts the same universe with vanilla's shared timer (ONI_TOGETHER_PER_WORLD_IMMIGRATION=0) and checks
# that one print ends the printables of every pod. Ends by quitting both and restoring mods.json.
param([int]$Seed = 424242, [string]$Colony = 'OTImmigrationTest', [int]$WorldGenTimeoutSec = 1800, [switch]$Server,
      [switch]$SharedImmigration, [switch]$SkipReload)
$ErrorActionPreference = 'Continue'
. D:\oni-test\scripts\oni_ctl.ps1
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
function Set-OniEnv([string]$Instance, [hashtable]$Vars) {
    $lines = @($Vars.GetEnumerator() | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value })
    [IO.File]::WriteAllLines("$script:OniRoot\$Instance\env.txt", $lines, (New-Object Text.UTF8Encoding($false)))
}
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Force -ErrorAction SilentlyContinue
}
function Wait-Json([string]$Instance, [string]$Command, [string]$File, [scriptblock]$Until, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ($true) {
        Assert-OniSingle
        $line = Invoke-Oni $Instance $Command 20
        $json = Get-OniJson $Instance $File
        if ($null -ne $json -and (& $Until $json)) { return @{ Ok = $true; Json = $json; Line = $line } }
        if ((Get-Date) -gt $deadline) { return @{ Ok = $false; Json = $json; Line = $line } }
        Start-Sleep -Seconds 1
    }
}
function Wait-Claims([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) { Wait-Json $Instance "claims $Name" "claims_$Name" $Until $TimeoutSec }
function Wait-Pods([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) { Wait-Json $Instance "immigration $Name" "immigration_$Name" $Until $TimeoutSec }
function Get-Pod($Json, [int]$World) { if ($null -eq $Json) { return $null }; return @($Json.worlds | Where-Object { $_.world -eq $World }) | Select-Object -First 1 }
function Show-Pod($Pod) {
    if ($null -eq $Pod) { return 'missing' }
    "w{0} t={1:N1} avail={2} idx={3} part={4} run={5} pod={6} op={7} locked={8}" -f $Pod.world, [double]$Pod.time, $Pod.available, $Pod.spawnIdx, $Pod.takesPart, $Pod.running, $Pod.pod, $Pod.operational, $Pod.locked
}
function Show-Pods($Json) { return ((@($Json.worlds) | ForEach-Object { Show-Pod $_ }) -join ' | ') }
function Get-Locked($Json, [int]$World) { $p = Get-Pod $Json $World; if ($null -eq $p) { return '' }; return (@($p.lockedIds) -join '|') }
# The client's copy of every host timer: same printables and print count, time within the 1 s SyncVar step.
function Test-SamePods($HostJson, $ClientJson) {
    foreach ($p in @($HostJson.worlds)) {
        $c = Get-Pod $ClientJson ([int]$p.world)
        if ($null -eq $c) { return $false }
        if ([math]::Abs([double]$c.time - [double]$p.time) -gt 1.5 -or $c.available -ne $p.available -or [int]$c.spawnIdx -ne [int]$p.spawnIdx) { return $false }
    }
    return $true
}
function Get-Dupes([string]$Instance, [string]$Name) {
    Invoke-Oni $Instance "dupes $Name" 30 | Out-Null
    $json = Get-OniJson $Instance "dupes_$Name"
    if ($null -eq $json) { return @() }
    return @($json)
}
function Get-WorldDupes($Dupes, [int]$World) { return @($Dupes | Where-Object { $null -ne $_ -and $_.world -eq $World }) }
# One player toggle (the space bar) when the host is not in the wanted state; the client follows the host.
function Set-HostPaused([bool]$Paused) {
    $s = Invoke-Oni host 'status' 20
    if (($s -match ' paused=True') -ne $Paused) { Invoke-Oni host 'toggle' 20 | Out-Null }
    $w = Wait-Status host (' paused=' + $Paused) 15
    Wait-Status client (' paused=' + $Paused) 15 | Out-Null
    return $w.Ok
}
# Cards of the open printables screen, in screen order, once at least three are filled in.
function Wait-Cards([string]$Instance, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ($true) {
        $line = Invoke-Oni $Instance 'immigration cards' 20
        $text = if ($line -match '=> cards (.*)$') { $Matches[1].Trim() } else { '' }
        $cards = @($text -split ', ' | Where-Object { $_ -ne '' })
        if ($cards.Count -ge 3 -and -not ($cards -contains 'pending')) { return $cards }
        if ((Get-Date) -gt $deadline) { return $cards }
        Start-Sleep -Seconds 1
    }
}
# Host test hook: 1 s left on $World's timer, run until the host reports its printables, pause again.
function New-Printables([int]$World, [string]$Name) {
    $r = Invoke-Oni host "immigration time $World 1" 20
    "TIME $r"
    Set-HostPaused $false | Out-Null
    $w = Wait-Pods host $Name { param($j) (Get-Pod $j $World).available -or ($j.global.available -and -not $j.perWorld) } 60
    Set-HostPaused $true | Out-Null
    return $w
}

$perWorld = -not $SharedImmigration
"MODE seed=$Seed colony=$Colony server=$Server perWorld=$perWorld reload=$(-not $SkipReload)"
$aborted = $false
$quitDone = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Clear-OniHarness host; Clear-OniHarness client
Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
try {
    # --- 1. new universe; a timer per home on the host ------------------------------------------------------
    $hostEnv = @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
    if ($SharedImmigration) { $hostEnv['ONI_TOGETHER_PER_WORLD_IMMIGRATION'] = '0' }
    Set-OniEnv host $hostEnv
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $t0 = Get-Date
    $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
    if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed after $([int]((Get-Date) - $t0).TotalSeconds) s: $hosting" }
    $savePath = if ($hosting -match 'save=(.+?\.sav)') { $Matches[1] } else { '' }
    "HOST HOSTING after {0:N0}s save=$savePath" -f ((Get-Date) - $t0).TotalSeconds
    $settingsLine = @(Get-OniResultLines host | Where-Object { $_ -match 'auto new: settings' }) | Select-Object -Last 1
    $modeText = if ($perWorld) { 'per-world' } else { 'shared' }
    Check 'settings report the immigration mode' ($settingsLine -match "immigration=$modeText") $settingsLine

    # The homes come from the host's claim data (no world names or counts hard-coded: layouts change). Every home has a pod
    # once liweijin's HomeBaseSpawner (7de16bc7) opened their bases before hosting; each pod registers its home as it spawns.
    $hc = Wait-Claims host 'h0c' { param($j) $j.shared } 30
    $homeIds = @(@($hc.Json.homes) | ForEach-Object { [int]$_.world } | Sort-Object)
    $podHomes = @(@($hc.Json.homes) | Where-Object { $_.pod } | ForEach-Object { [int]$_.world } | Sort-Object)
    "HOMES [{0}] with a pod [{1}]" -f ($homeIds -join ','), ($podHomes -join ',')
    Check 'every home has a printing pod' ($homeIds.Count -ge 2 -and $podHomes.Count -eq $homeIds.Count) ("homes={0} pods={1} (needs HomeBaseSpawner)" -f $homeIds.Count, $podHomes.Count)
    $h0 = Wait-Pods host 'h0' { param($j) $j.resolved -and ((-not $j.perWorld) -or @($j.worlds).Count -ge $podHomes.Count) } 60
    "HOST PODS " + $h0.Line
    if (-not $h0.Ok) { throw 'host printing pods never resolved' }
    $start = [int]$h0.Json.start
    $initial = [double]$h0.Json.initial
    $schedule = @($h0.Json.schedule | ForEach-Object { [double]$_ })
    "SCHEDULE initial={0} intervals=[{1}]" -f $initial, ($schedule -join ',')
    $s0 = Get-Pod $h0.Json $start
    if ($perWorld) {
        Check 'host runs per-world printing pods' ($h0.Json.perWorld -and $h0.Json.authority -and $h0.Json.mode -eq 'PerWorld') ("mode={0} authority={1}" -f $h0.Json.mode, $h0.Json.authority)
        $pods = @($h0.Json.worlds)
        $timerHomes = @($pods | ForEach-Object { [int]$_.world } | Sort-Object)
        Check 'every home with a pod has its own timer' ($podHomes.Count -ge 1 -and ($timerHomes -join ',') -eq ($podHomes -join ',') -and @($pods | Where-Object { -not $_.pod }).Count -eq 0) ("timers=[{0}] :: {1}" -f ($timerHomes -join ','), (Show-Pods $h0.Json))
        Check 'start world took the global timer' ($h0.Json.migrated -eq $true) "migrated=$($h0.Json.migrated)"
        if ($Server) { Check 'dedicated: the unclaimed start world halts' ($null -ne $s0 -and -not $s0.takesPart) (Show-Pod $s0) }
        else { Check 'listen: the start world runs as the host home' ($null -ne $s0 -and $s0.takesPart) (Show-Pod $s0) }
        $others = @($pods | Where-Object { $_.world -ne $start })
        Check 'unclaimed homes halt at the first interval' (@($others | Where-Object { $_.takesPart -or $_.available -or [math]::Abs([double]$_.time - $initial) -gt 0.5 }).Count -eq 0) (($others | ForEach-Object { Show-Pod $_ }) -join ' | ')
        Check 'global timer mirrors the start world' ($null -ne $s0 -and [math]::Abs([double]$h0.Json.global.time - [double]$s0.time) -lt 0.5 -and [int]$h0.Json.global.spawnIdx -eq [int]$s0.spawnIdx) ("global t={0} idx={1}" -f $h0.Json.global.time, $h0.Json.global.spawnIdx)
        @($pods | Where-Object { -not $_.operational }) | ForEach-Object { "INFO pod not operational: " + (Show-Pod $_) }
    } else {
        Check 'host runs vanilla shared immigration' (-not $h0.Json.perWorld -and $h0.Json.mode -eq 'Shared') "mode=$($h0.Json.mode)"
    }

    # --- 2. the client joins, claims and copies the host ----------------------------------------------------
    Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = 'first,random' }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $c = Wait-Status client 'client=InGame' 600
    "CLIENT READY after {0:N0}s" -f $c.Seconds
    if (-not $c.Ok) { throw 'client did not get into the game' }
    $c0 = Wait-Claims client 'c0' { param($j) $j.phase -eq 'HasHome' } 180
    if (-not $c0.Ok) { throw "client got no home: phase=$($c0.Json.phase) last=$($c0.Json.last)" }
    $clientHome = [int]$c0.Json.home
    "CLIENT HOME w$clientHome"
    if (-not (Set-HostPaused $true)) { 'INFO host did not report a pause' }
    Start-Sleep -Seconds 2
    $h1 = Wait-Pods host 'h1' { param($j) (-not $j.perWorld) -or $null -ne (Get-Pod $j $clientHome) } 20
    $c1 = Wait-Pods client 'c1' { param($j) $j.resolved } 20
    if ($perWorld) {
        $hp = Get-Pod $h1.Json $clientHome
        Check 'client home restarted at the first interval and runs' ($null -ne $hp -and $hp.takesPart -and [int]$hp.spawnIdx -eq 0 -and [double]$hp.time -le $initial + 0.5 -and [double]$hp.time -gt $initial - 120) (Show-Pod $hp)
        Check 'client follows the per-world mode of the host save' ($c1.Json.perWorld -and -not $c1.Json.authority) ("mode={0} authority={1}" -f $c1.Json.mode, $c1.Json.authority)
        $c1b = Wait-Pods client 'c1b' { param($j) Test-SamePods $h1.Json $j } 20
        Check 'client has the host timer of every home' $c1b.Ok ("host: {0} || client: {1}" -f (Show-Pods $h1.Json), (Show-Pods $c1b.Json))
    } else {
        Check 'client follows vanilla shared immigration' (-not $c1.Json.perWorld) "mode=$($c1.Json.mode)"
    }

    if ($perWorld) {
        # --- 3. timers run on their own ---------------------------------------------------------------------
        Invoke-Oni host 'speed 2' 20 | Out-Null
        Set-HostPaused $false | Out-Null
        Start-Sleep -Seconds 8
        Set-HostPaused $true | Out-Null
        $h2 = Wait-Pods host 'h2' { param($j) $true } 10
        $a1 = Get-Pod $h1.Json $clientHome; $a2 = Get-Pod $h2.Json $clientHome
        Check 'client home counts down' ($null -ne $a2 -and ([double]$a2.time -lt [double]$a1.time - 1 -or $a2.available)) ("{0} -> {1}" -f (Show-Pod $a1), (Show-Pod $a2))
        $s1 = Get-Pod $h1.Json $start; $s2 = Get-Pod $h2.Json $start
        if ($Server) { Check 'dedicated: the start world stays halted' ([math]::Abs([double]$s2.time - [double]$s1.time) -lt 0.01) ("{0} -> {1}" -f (Show-Pod $s1), (Show-Pod $s2)) }
        else { Check 'listen: the start world counts down too' ([double]$s2.time -lt [double]$s1.time - 1 -or $s2.available) ("{0} -> {1}" -f (Show-Pod $s1), (Show-Pod $s2)) }
        $idle = @(@($h2.Json.worlds) | Where-Object { $_.world -ne $clientHome -and $_.world -ne $start })
        Check 'unclaimed homes did not move' (@($idle | Where-Object { [math]::Abs([double]$_.time - $initial) -gt 0.5 }).Count -eq 0) (($idle | ForEach-Object { Show-Pod $_ }) -join ' | ')

        # --- 4. printables at the client home only; the client opens its pod ---------------------------------
        if (-not $Server) { Invoke-Oni host "immigration time $start 100000" 20 | Out-Null }
        $h3 = New-Printables $clientHome 'h3'
        Check 'printables at the client home' $h3.Ok (Show-Pod (Get-Pod $h3.Json $clientHome))
        Check 'no other home got printables' (@(@($h3.Json.worlds) | Where-Object { $_.world -ne $clientHome -and $_.available }).Count -eq 0) (Show-Pods $h3.Json)
        $c3 = Wait-Pods client 'c3' { param($j) (Get-Pod $j $clientHome).available } 15
        Check 'client sees its printables' $c3.Ok (Show-Pod (Get-Pod $c3.Json $clientHome))
        $deny = Invoke-Oni client "immigration open $start" 20
        Check 'the start world pod offers nothing' ($deny -match 'button disabled') $deny
        $o = Invoke-Oni client "immigration open $clientHome" 20
        Check 'client opens its pod' ($o -match "opened w$clientHome") $o
        $clientCards = Wait-Cards client 20
        "CLIENT CARDS " + ($clientCards -join ' | ')
        $h4 = Wait-Pods host 'h4' { param($j) [int](Get-Pod $j $clientHome).locked -ge 3 } 15
        $lockedHome = Get-Locked $h4.Json $clientHome
        Check 'host locked the client cards for its home' ($h4.Ok -and $clientCards.Count -ge 3 -and $lockedHome -eq ($clientCards -join '|')) ("host=[{0}] client=[{1}]" -f $lockedHome, ($clientCards -join '|'))

        if (-not $Server) {
            # Two players, two worlds, two printables screens at the same time.
            $h5a = New-Printables $start 'h5a'
            Check 'printables at the host home' $h5a.Ok (Show-Pod (Get-Pod $h5a.Json $start))
            $o = Invoke-Oni host "immigration open $start" 20
            Check 'host opens the start world pod' ($o -match "opened w$start") $o
            $hostCards = Wait-Cards host 20
            "HOST CARDS " + ($hostCards -join ' | ')
            $h5 = Wait-Pods host 'h5' { param($j) [int](Get-Pod $j $start).locked -ge 3 } 15
            $lockedStart = Get-Locked $h5.Json $start
            Check 'two worlds keep two option sets' ($h5.Ok -and $lockedStart -eq ($hostCards -join '|') -and $lockedStart -ne $lockedHome -and (Get-Locked $h5.Json $clientHome) -eq $lockedHome) ("start=[{0}] home=[{1}]" -f $lockedStart, (Get-Locked $h5.Json $clientHome))
            $c5 = Wait-Pods client 'c5' { param($j) (Get-Locked $j $start) -eq $lockedStart } 15
            Check 'client got the host set for the start world' $c5.Ok ("client start=[{0}]" -f (Get-Locked $c5.Json $start))
            Check 'client screen still shows its own home' ($c5.Json.screen.open -and [int]$c5.Json.screen.world -eq $clientHome) ("open={0} world={1}" -f $c5.Json.screen.open, $c5.Json.screen.world)
        }

        # --- 5. the client prints at its home; only that world is consumed -----------------------------------
        $dupesBefore = @(Get-WorldDupes (Get-Dupes host 'd5') $clientHome).Count
        $pick = Invoke-Oni client 'immigration pick 0' 20
        Check 'client picks the first card' ($pick -match "picked 0 .* at w$clientHome") $pick
        $h6 = Wait-Pods host 'h6' { param($j) -not (Get-Pod $j $clientHome).available } 15
        $hp6 = Get-Pod $h6.Json $clientHome
        Check 'the print consumed only the client home' ($h6.Ok -and [int]$hp6.spawnIdx -eq 1 -and [int]$hp6.locked -eq 0) (Show-Pod $hp6)
        $nextWait = $schedule[[math]::Min(1, $schedule.Count - 1)]
        Check 'the client home waits for its next interval' ([math]::Abs([double]$hp6.time - $nextWait) -lt 1) ("t={0} expected={1}" -f $hp6.time, $nextWait)
        if (-not $Server) {
            $sp6 = Get-Pod $h6.Json $start
            Check 'the host home keeps its printables and its open screen' ($sp6.available -and [int]$sp6.locked -ge 3 -and $h6.Json.screen.open -and [int]$h6.Json.screen.world -eq $start) ("{0} screen open={1} world={2}" -f (Show-Pod $sp6), $h6.Json.screen.open, $h6.Json.screen.world)
        }
        $c6 = Wait-Pods client 'c6' { param($j) -not (Get-Pod $j $clientHome).available -and [int](Get-Pod $j $clientHome).spawnIdx -eq 1 } 15
        Check 'client sees the print and its screen closed' ($c6.Ok -and -not $c6.Json.screen.open) ("{0} screen open={1}" -f (Show-Pod (Get-Pod $c6.Json $clientHome)), $c6.Json.screen.open)
        if ($pick -match 'picked 0 [^(]*\(') {
            Start-Sleep -Seconds 3
            $dupesAfter = @(Get-WorldDupes (Get-Dupes host 'd6') $clientHome).Count
            $clientDupes = @(Get-WorldDupes (Get-Dupes client 'd6') $clientHome).Count
            Check 'a duplicant arrived at the client home on both sides' ($dupesAfter -eq $dupesBefore + 1 -and $clientDupes -eq $dupesAfter) "before=$dupesBefore host=$dupesAfter client=$clientDupes"
        } else { "INFO the first card was a care package: $pick" }

        if (-not $Server) {
            # --- 6. the host prints at the start world -------------------------------------------------------
            $pick2 = Invoke-Oni host 'immigration pick 0' 20
            "HOST PICK $pick2"
            $h7 = Wait-Pods host 'h7' { param($j) -not (Get-Pod $j $start).available } 15
            Check 'the host print consumed only the start world' ($h7.Ok -and [int](Get-Pod $h7.Json $start).spawnIdx -eq [int]$s0.spawnIdx + 1 -and [int](Get-Pod $h7.Json $clientHome).spawnIdx -eq 1) (Show-Pods $h7.Json)
            $c7 = Wait-Pods client 'c7' { param($j) -not (Get-Pod $j $start).available } 15
            Check 'client sees the start world print' $c7.Ok (Show-Pod (Get-Pod $c7.Json $start))
        }

        # --- 7. the client rejects its next printables -------------------------------------------------------
        $h8a = New-Printables $clientHome 'h8a'
        Check 'printables at the client home again' $h8a.Ok (Show-Pod (Get-Pod $h8a.Json $clientHome))
        Wait-Pods client 'c8a' { param($j) (Get-Pod $j $clientHome).available } 15 | Out-Null
        $o = Invoke-Oni client "immigration open $clientHome" 20
        Wait-Cards client 20 | Out-Null
        $rej = Invoke-Oni client 'immigration reject' 20
        "REJECT $o || $rej"
        $h8 = Wait-Pods host 'h8' { param($j) -not (Get-Pod $j $clientHome).available -and [int](Get-Pod $j $clientHome).spawnIdx -eq 2 } 15
        Check 'reject ends the client home cycle' $h8.Ok (Show-Pod (Get-Pod $h8.Json $clientHome))
    } else {
        # --- 3S. vanilla shared immigration: one print for every pod -----------------------------------------
        # Vanilla clients tick their own copy of the global timer, so keep running until the client has them too.
        "TIME " + (Invoke-Oni host "immigration time $clientHome 1" 20)
        Set-HostPaused $false | Out-Null
        $g3 = Wait-Pods host 'g3' { param($j) $j.global.available } 60
        $g3c = Wait-Pods client 'g3c' { param($j) $j.global.available } 30
        Set-HostPaused $true | Out-Null
        Check 'shared printables on both sides' ($g3.Ok -and $g3c.Ok) ("host avail={0} idx={1} client avail={2}" -f $g3.Json.global.available, $g3.Json.global.spawnIdx, $g3c.Json.global.available)
        $idx = [int]$g3.Json.global.spawnIdx
        $o = Invoke-Oni client "immigration open $clientHome" 20
        Check 'client opens its pod' ($o -match "opened w$clientHome") $o
        Wait-Cards client 20 | Out-Null
        $pick = Invoke-Oni client 'immigration pick 0' 20
        "PICK $pick"
        $g4 = Wait-Pods host 'g4' { param($j) -not $j.global.available } 15
        Check 'one print ends the shared printables' ($g4.Ok -and [int]$g4.Json.global.spawnIdx -eq $idx + 1) ("global avail={0} idx={1}" -f $g4.Json.global.available, $g4.Json.global.spawnIdx)
        $deny = Invoke-Oni host "immigration open $start" 20
        Check 'no pod offers printables afterwards' ($deny -match 'button disabled') $deny
    }

    # --- 8. save, quit, reload: the timers survive -------------------------------------------------------------
    if ($perWorld -and -not $SkipReload) {
        $h9a = Wait-Pods host 'h9a' { param($j) $true } 10
        $s = Invoke-Oni host 'save' 180
        "SAVE $s"
        Check 'host saved the colony' ($s -match 'saved ') $s
        Invoke-Oni client 'quit' 15 | Out-Null
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        $quitDone = $true
        Clear-OniHarness host; Clear-OniHarness client
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" }
        Start-OniInstance host -Server:$Server
        $quitDone = $false
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready after the reload' }
        $r9 = Wait-Status host 'inSession=True.*inGame=True' 600
        if (-not $r9.Ok) { throw 'host did not reload the universe save' }
        $h9 = Wait-Pods host 'h9' { param($j) $j.resolved } 60
        Check 'reloaded per-world without a second migration' ($h9.Json.perWorld -and $h9.Json.migrated -eq $false) ("mode={0} migrated={1}" -f $h9.Json.mode, $h9.Json.migrated)
        $lost = @(@($h9a.Json.worlds) | Where-Object { $p = Get-Pod $h9.Json ([int]$_.world); $null -eq $p -or $p.available -ne $_.available -or [int]$p.spawnIdx -ne [int]$_.spawnIdx -or [math]::Abs([double]$p.time - [double]$_.time) -gt 1 })
        Check 'every home timer survived the reload' ($lost.Count -eq 0) ("before: {0} || after: {1}" -f (Show-Pods $h9a.Json), (Show-Pods $h9.Json))
    }
}
catch {
    $aborted = $true
    Stop-OniTest $_.Exception.Message
}
finally {
    if ($aborted) {
        $script:Failures++
    } elseif (-not $quitDone) {
        Invoke-Oni client 'quit' 15 | Out-Null
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    } else {
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    }
    Remove-Item "$script:OniRoot\host\env.txt", "$script:OniRoot\client\env.txt" -Force -ErrorAction SilentlyContinue
    if (Get-Command Save-OniArtifacts -ErrorAction SilentlyContinue) { Save-OniArtifacts }
    "RESULT failures=$script:Failures aborted=$aborted"
}
