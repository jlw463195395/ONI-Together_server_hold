# Slice 3c acceptance (protocol 39, 2026-12-18): automation pulses of 0.1-0.5 s must rise and fall on the same host logic
# ticks on host and client, and a door driven by them must follow the host without fighting. Host + client on one machine
# (188), the bed's save. The host builds a rig next to the printing pod with instant build (p30 find_open 3, p30
# build_direct, ubuild): a timer sensor (cell S), a logic wire S..D and a door (cell D = its logic port). Every window: the
# timer holds (logictick timer S 0 0), both sides watch D (logictick watch D: the network's edges by host logic tick and
# the door's control-state changes and opens/closes, counted where Door.SetWorldState runs), the timer pulses for
# -WindowSeconds, holds again, both settle, both dump (logictick dump) and the script compares: rising and falling tick
# lists equal, the door's control-state changes equal (every host logic latch applied once on the client), host ch3 queue
# depth P95 <= 8, client late ticks 0, no bundle or replay errors, the client's own door latch suppressed and the host's
# latch events applied. Door fights (|opens host - client| + |closes host - client|) must be 0 in the slow window (2.0/3.0
# s: the door finishes every move); in the fast windows a pulse can land within a frame of the end of a door animation on
# one side only, so there they are printed, not checked. Windows: 1x 0.2/0.3 s, 1x 0.1/0.1 s, 3x 0.2/0.3 s, 1x 2.0/3.0 s
# (door), 1x with the rig's world paused and resumed in the middle (no logic entries while paused, edges after the
# resume), then synccfg logictickbundle=0 (the old behaviour, the control: reported, not checked; the client's edges then
# count its own ticks) and =1 again (must match again).
# Only processes of the test root are ever stopped (oni_ctl.ps1 Get-OniTestProcesses): 188 also runs the live dedicated
# server (OniMoono.exe under D:\oni-dedicated). -Server: the host starts as a dedicated server. -RunHome -ModSource DIR:
# both instances on headless OniMoono in their own run homes (launch_moono_runhome.ps1), Documents\Klei untouched.
# -PerWorldPause: the host starts with ONI_TOGETHER_PER_WORLD_PAUSE=1 (host env.txt, one launch), so the s1pause window can
# pause the rig's world alone on the bed's save (otherwise "worldpause" has no per-world timeline there and the window SKIPs).
# Per-world pause only exists in a shared universe (WorldTimelineState: IsSharedUniverse and PerWorldPause), so the bed's
# warehouse save always SKIPs s1pause. -UniverseSave PATH: the host loads that shared-universe save with per-world pause on
# (ONI_TOGETHER_AUTO=host|PATH, ONI_TOGETHER_PER_WORLD_PAUSE=1) and the client joins with ONI_TOGETHER_AUTO_CLAIM=first,random
# (the caller backs the save up). -PauseOnly: only s1p23 and s1pause.
# -NativeMirror 1|0 (Slice 4c, scenario_extreme.ps1 -Steps logictick): the host sets synccfg nativemirror=N once the client is
# in; default -1 leaves it alone.
param([int]$WindowSeconds = 20, [switch]$Server, [switch]$RunHome, [string]$ModSource = '', [string[]]$AllowErrorPattern = @(),
    [string]$DoorPrefab = 'Door', [string]$Material = 'Copper', [switch]$SkipWorldPause, [switch]$SkipOffControl, [switch]$PerWorldPause,
    [string]$UniverseSave = '', [switch]$PauseOnly, [int]$NativeMirror = -1)
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"

if ($RunHome) {
    if (-not $ModSource -or -not (Test-Path "$ModSource\ONI_Together.dll")) { "ABORT: -RunHome needs -ModSource <dir with ONI_Together.dll>"; exit 2 }
    function Start-OniInstance([string]$Instance, [switch]$Server) {
        Step-OniLogLaunch $Instance
        & "$PSScriptRoot\launch_moono_runhome.ps1" -Instance $Instance -ModSource $ModSource -Server:$Server -Root $script:OniRoot
    }
    function Stop-OniTest([string]$Why) {
        "ABORT: $Why"
        foreach ($instance in $script:OniInstances) {
            $log = "$script:OniRoot\$instance\Player.log"
            if (Test-Path $log) { "--- $instance Player.log tail ---"; Get-Content $log -Tail 25 | ForEach-Object { $_.Substring(0, [Math]::Min(300, $_.Length)) } }
        }
        Stop-OniProcesses
    }
}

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
function Get-Field([string]$Text, [string]$Name) { if ($Text -match "(^|\s)$Name=([^ \]]+)") { return $Matches[2] } return '' }
function Join-Ticks($List) { if ($null -eq $List) { return '' } return (@($List) | ForEach-Object { [string]$_ }) -join ',' }
function Get-Dump([string]$Instance, [string]$Tag) {
    Invoke-Oni $Instance "logictick dump $Tag" 30 | Out-Null
    return Get-OniJson $Instance "logictick_$Tag"
}
function Get-BundleLine($H, $C) {
    return "host bundles=$($H.bundles) sends=$($H.bundleSends) keyframes=$($H.keyframeSends) ticksPerBundle=$($H.ticksPerBundle) maxTicks=$($H.maxTicksPerBundle) entries=$($H.entriesBundled) bytes=$($H.bytes) bytesPerSend=$($H.bytesPerSend) ch3Depth=$($H.ch3DepthP50)/$($H.ch3DepthP95)/$($H.ch3DepthMax) n=$($H.ch3DepthSamples) doorEventsSent=$($H.doorEventsSent) pausedSkipped=$($H.pausedNetworksSkipped) errors=$($H.errors)" +
        " | client frozen=$($C.clientFrozen) bundles=$($C.bundles) ticksReplayed=$($C.ticksReplayed) late=$($C.lateTicks) unresolved=$($C.unresolved) frozenOverrides=$($C.frozenOverrides) (blocked=$($C.frozenBlocked) substituted=$($C.frozenSubstituted) gates=$($C.gateRestores)) nativeSkipped=$($C.nativeTicksSkipped) doorEvents=$($C.doorEventsApplied) stale=$($C.doorEventsStale) latchesIgnored=$($C.doorLatchesIgnored) openCorrections=$($C.doorOpenCorrections) replayErrors=$($C.replayErrors) errors=$($C.errors) held=$($C.heldNotReady)"
}

# One window. $Enforce = $false: the control (bundle mode off), reported only. -DoorFights: door fights must be 0.
function Invoke-Window([string]$Tag, [int]$Speed, [string]$On, [string]$Off, [int]$MinRising, [bool]$Enforce = $true, [switch]$WorldPause, [switch]$DoorFights) {
    Invoke-Oni host "speed $($Speed - 1)" 20 | Out-Null # SetSpeed takes the index: 0 = 1x, 2 = 3x
    Invoke-Oni host "logictick timer $script:Sensor 0 0" 20 | Out-Null
    Start-Sleep -Seconds 5 # the door finishes moving, the last bundles arrive
    foreach ($i in 'host', 'client') {
        "WATCH $Tag $i :: " + (Invoke-Oni $i "logictick watch $script:DoorCell" 20)
        Invoke-Oni $i 'logictick reset' 20 | Out-Null
    }
    "WINDOW $Tag :: speed=${Speed}x on=${On}s off=${Off}s :: " + (Invoke-Oni host "logictick timer $script:Sensor $On $Off" 20)
    $resumeTick = -1; $pauseTick = -1; $pauseEndTick = -1; $pausedEntries = -1; $pauseOk = $false
    if ($WorldPause) {
        $lead = [int]($WindowSeconds / 3)
        Start-Sleep -Seconds $lead
        $before = [long](Get-Field (Invoke-Oni host 'logictick status' 20) 'entriesBundled')
        $p = Invoke-Oni host "worldpause pause $script:World" 20
        Start-Sleep -Seconds 1
        $st = Invoke-Oni host 'worldpause status' 20
        $pauseOk = $st -match 'anyPaused=True'
        $pauseTick = [long](Get-Field (Invoke-Oni host 'logictick status' 20) 'hostTick')
        "WORLDPAUSE $Tag :: $p :: $st"
        Start-Sleep -Seconds 5
        $after = Invoke-Oni host 'logictick status' 20
        $pausedEntries = [long](Get-Field $after 'entriesBundled') - $before
        "WORLDPAUSE $Tag paused :: entriesBundled +$pausedEntries pausedNetworksSkipped=$(Get-Field $after 'pausedNetworksSkipped')"
        $pauseEndTick = [long](Get-Field (Invoke-Oni host 'logictick status' 20) 'hostTick') # still paused here
        "WORLDPAUSE $Tag resume :: " + (Invoke-Oni host "worldpause resume $script:World" 20)
        Start-Sleep -Seconds 1
        $s = Invoke-Oni host 'status' 20
        if ($s -match 'paused=True') { "WORLDPAUSE $Tag :: the game stayed paused after the resume: unpause :: " + (Invoke-Oni host 'unpause' 20) }
        $resumeTick = [long](Get-Field (Invoke-Oni host 'logictick status' 20) 'hostTick')
        Start-Sleep -Seconds ([Math]::Max(5, $WindowSeconds - $lead - 7))
    }
    else {
        Start-Sleep -Seconds $WindowSeconds
    }
    Invoke-Oni host "logictick timer $script:Sensor 0 0" 20 | Out-Null
    Start-Sleep -Seconds 6 # settle: both doors end their moves, the client replays the last ticks
    $h = Get-Dump host $Tag; $c = Get-Dump client $Tag
    if (-not $h -or -not $c -or @($h.edges).Count -eq 0 -or @($c.edges).Count -eq 0) {
        Check "$Tag dumps" $false "host=$([bool]$h) client=$([bool]$c)"
        return
    }
    $he = @($h.edges)[0]; $ce = @($c.edges)[0]
    $hr = Join-Ticks $he.rising; $cr = Join-Ticks $ce.rising; $hf = Join-Ticks $he.falling; $cf = Join-Ticks $ce.falling
    $nh = @($he.rising).Count; $nc = @($ce.rising).Count
    "EDGES $Tag :: host rising=$nh falling=$(@($he.falling).Count) client ($($c.edgeTicks)) rising=$nc falling=$(@($ce.falling).Count)"
    "EDGES $Tag host rising :: $hr"
    "EDGES $Tag client rising :: $cr"
    $hd = @($h.doors)[0]; $cd = @($c.doors)[0]
    $fights = -1
    if ($hd -and $cd) { $fights = [Math]::Abs([long]$hd.opens - [long]$cd.opens) + [Math]::Abs([long]$hd.closes - [long]$cd.closes) }
    $doorLine = "host opens=$($hd.opens) closes=$($hd.closes) controlChanges=$($hd.controlChanges) now=$($hd.controlState)/$($hd.isOpen) | client opens=$($cd.opens) closes=$($cd.closes) controlChanges=$($cd.controlChanges) now=$($cd.controlState)/$($cd.isOpen) | fights=$fights"
    "DOOR $Tag :: $doorLine"
    "BUNDLE $Tag :: " + (Get-BundleLine $h $c)
    if (-not $Enforce) {
        $missing = @(@($he.rising) | Where-Object { @($ce.rising) -notcontains $_ }).Count
        "CONTROL $Tag :: bundle mode off: rising host=$nh client=$nc (client ticks are its own), door fights=$fights, host rising ticks missing on the client=$missing (informational)"
        return
    }
    Check "$Tag rising edges identical on host and client (by host logic tick)" ($hr -eq $cr -and $nh -ge $MinRising) "host=$nh client=$nc min=$MinRising"
    Check "$Tag falling edges identical on host and client" ($hf -eq $cf) "host=$(@($he.falling).Count) client=$(@($ce.falling).Count)"
    Check "$Tag door takes every host logic latch once (equal control-state changes)" ($hd -and $cd -and [long]$hd.controlChanges -gt 0 -and [long]$hd.controlChanges -eq [long]$cd.controlChanges) $doorLine
    if ($DoorFights) { Check "$Tag door follows the host: 0 fights (equal opens and closes)" ($fights -eq 0 -and [long]$hd.opens -gt 0) $doorLine }
    else { "INFO $Tag door fights=$fights (fast pulses: checked in the slow door window)" }
    Check "$Tag ch3 queue depth P95 <= 8" ([int]$h.ch3DepthSamples -gt 0 -and [int]$h.ch3DepthP95 -ge 0 -and [int]$h.ch3DepthP95 -le 8) "p50/p95/max=$($h.ch3DepthP50)/$($h.ch3DepthP95)/$($h.ch3DepthMax) samples=$($h.ch3DepthSamples)"
    Check "$Tag client replays in tick order (0 late ticks, 0 replay errors, frozen)" ([long]$c.lateTicks -eq 0 -and [long]$c.replayErrors -eq 0 -and [long]$c.ticksReplayed -gt 0 -and $c.clientFrozen -eq $true) (Get-BundleLine $h $c)
    Check "$Tag client door ignores its own latch and applies the host's" ([long]$c.doorLatchesIgnored -gt 0 -and [long]$c.doorEventsApplied -gt 0 -and [long]$h.doorEventsSent -gt 0) "latchesIgnored=$($c.doorLatchesIgnored) applied=$($c.doorEventsApplied) sent=$($h.doorEventsSent) stale=$($c.doorEventsStale)"
    Check "$Tag no bundle errors" ([long]$h.errors -eq 0 -and [long]$c.errors -eq 0) "host=$($h.errors) client=$($c.errors)"
    if ($WorldPause) {
        if (-not $pauseOk) { "SKIP $Tag world pause :: the rig's world $script:World did not pause (no per-world timeline on this save?)"; return }
        $after = @(@($he.rising) | Where-Object { [long]$_ -gt $resumeTick }).Count
        # The rig's own edges between the pause and the resume (by host tick), on both sides; entriesBundled counts every
        # world's networks (in a shared universe the other worlds keep running), so it is printed, not checked.
        $inPause = { param($list) @(@($list) | Where-Object { [long]$_ -gt $pauseTick -and [long]$_ -le $pauseEndTick }).Count }
        $hp = (& $inPause $he.rising) + (& $inPause $he.falling); $cp = (& $inPause $ce.rising) + (& $inPause $ce.falling)
        Check "$Tag paused world: the rig's network has no edges while paused (host and client)" ($pauseTick -ge 0 -and $pauseEndTick -gt $pauseTick -and $hp -eq 0 -and $cp -eq 0) "ticks $pauseTick..$pauseEndTick host edges=$hp client edges=$cp; all worlds' entriesBundled +$pausedEntries"
        Check "$Tag resumed world: pulses continue on both sides" ($after -gt 0) "host rising after tick $resumeTick = $after"
    }
}

$engineCfg = "$script:OniRoot\engine_config.json"
"MODE engines=$(if (Test-Path $engineCfg) { (Get-Content $engineCfg -Raw).Trim() } else { 'vanilla' }) server=$Server runHome=$RunHome window=${WindowSeconds}s door=$DoorPrefab material=$Material"
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    $utf8 = New-Object Text.UTF8Encoding($false)
    if ($UniverseSave) {
        if (-not (Test-Path $UniverseSave)) { throw "no save $UniverseSave" }
        [IO.File]::WriteAllLines("$script:OniRoot\host\env.txt", @("ONI_TOGETHER_AUTO=host|$UniverseSave|127.0.0.1|8090", 'ONI_TOGETHER_PER_WORLD_PAUSE=1'), $utf8)
    }
    elseif ($PerWorldPause) { [IO.File]::WriteAllLines("$script:OniRoot\host\env.txt", @('ONI_TOGETHER_PER_WORLD_PAUSE=1'), $utf8) }
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status host 'inSession=True.*inGame=True' 300
    if ($s -notmatch 'inGame=True') { throw 'host did not load the save and start the server' }
    if ($UniverseSave) {
        Invoke-Oni host 'dialogs close' 20 | Out-Null
        [IO.File]::WriteAllLines("$script:OniRoot\client\env.txt", @('ONI_TOGETHER_AUTO=join|127.0.0.1|8090', 'ONI_TOGETHER_AUTO_CLAIM=first,random'), $utf8)
    }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status client 'client=InGame' 300
    if ($s -notmatch 'client=InGame') { throw 'client did not get into the game' }
    if ($UniverseSave) { Invoke-Oni client 'dialogs close' 20 | Out-Null; "WORLDS host :: " + (Invoke-Oni host 'worldpause status' 20) }
    "SYNCCFG host: " + (Invoke-Oni host 'synccfg' 20)
    if ($NativeMirror -ge 0) {
        "SYNCCFG host nativemirror=$NativeMirror :: " + (Invoke-Oni host "synccfg nativemirror=$NativeMirror" 20)
        $want = "$($NativeMirror -eq 1)"; $deadline = (Get-Date).AddSeconds(15); $r = ''
        do { Start-Sleep -Milliseconds 500; $r = Invoke-Oni client 'nativemirror state' 20 } while ((Get-Date) -lt $deadline -and (Get-Field $r 'active') -ne $want)
        Check "host nativemirror=$NativeMirror reaches the client" ((Get-Field $r 'active') -eq $want) $r
    }
    $s = Invoke-Oni host 'status' 20
    if ($s -match 'paused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
    Invoke-Oni host 'speed 0' 20 | Out-Null

    # --- the rig: timer sensor S, logic wire S..D, door D (its logic port is its bottom cell) ---
    $open = Invoke-Oni host 'p30 find_open 3' 20
    $cells = if ($open -match 'cells=\[([0-9,]+)\]') { @($Matches[1] -split ',' | ForEach-Object { [int]$_ }) } else { @() }
    if ($cells.Count -eq 0) { throw "no open 3-wide spot near the printing pod: $open" }
    $center = $cells[0]
    $script:Sensor = $center - 1; $script:DoorCell = $center + 1
    "RIG cells :: sensor=$script:Sensor wire=$script:Sensor..$script:DoorCell door=$script:DoorCell :: $open"
    "RIG sensor :: " + (Invoke-Oni host "p30 build_direct LogicTimerSensor $script:Sensor $Material" 30)
    "RIG door :: " + (Invoke-Oni host "p30 build_direct $DoorPrefab $script:DoorCell $Material" 30)
    Invoke-Oni host 'p30 instantbuild on' 20 | Out-Null
    "RIG wire :: " + (Invoke-Oni host "ubuild LogicWire $Material $script:Sensor $center $script:DoorCell" 30)
    Invoke-Oni host 'p30 instantbuild off' 20 | Out-Null
    Start-Sleep -Seconds 3
    Invoke-Oni host "logictick timer $script:Sensor 0 0" 20 | Out-Null
    Start-Sleep -Seconds 4
    $hp = Invoke-Oni host "logictick probe $script:DoorCell" 20; $cp = Invoke-Oni client "logictick probe $script:DoorCell" 20
    $hs = Invoke-Oni host "logictick probe $script:Sensor" 20; $cs = Invoke-Oni client "logictick probe $script:Sensor" 20
    "PROBE host door :: $hp"; "PROBE client door :: $cp"; "PROBE host sensor :: $hs"; "PROBE client sensor :: $cs"
    $script:World = Get-Field $hp 'world'
    $rigHost = ($hp -match ' door open=') -and ($hp -notmatch 'network=-1') -and ($hs -match 'sender=LogicEventSender') -and ($hs -match ' timer on=')
    $rigClient = ($cp -match ' door open=') -and ($cp -notmatch 'network=-1') -and ($cs -match 'sender=LogicEventSender')
    Check 'rig built on the host (timer, wire, door on one network)' $rigHost "$hp | $hs"
    Check 'rig replicated on the client' $rigClient "$cp | $cs"
    if (-not ($rigHost -and $rigClient)) { throw 'no rig: nothing to measure' }

    Invoke-Window 's1p23' 1 '0.2' '0.3' $WindowSeconds
    if ($PauseOnly) { $SkipOffControl = $true }
    else {
        Invoke-Window 's1p11' 1 '0.1' '0.1' $WindowSeconds
        Invoke-Window 's3p23' 3 '0.2' '0.3' $WindowSeconds
        Invoke-Window 's1door' 1 '2.0' '3.0' 3 -DoorFights
    }
    if (-not $SkipWorldPause) { Invoke-Window 's1pause' 1 '0.2' '0.3' ([int]($WindowSeconds / 2)) -WorldPause }
    if (-not $SkipOffControl) {
        "SWITCH off :: " + (Invoke-Oni host 'synccfg logictickbundle=0' 20)
        Start-Sleep -Seconds 3
        Invoke-Window 's1off' 1 '0.2' '0.3' 0 $false
        "SWITCH on :: " + (Invoke-Oni host 'synccfg logictickbundle=1' 20)
        Start-Sleep -Seconds 3
        Invoke-Window 's1back' 1 '0.2' '0.3' $WindowSeconds
    }
    Invoke-Oni host 'netstats logictick' 30 | Out-Null
    Invoke-Oni client 'netstats logictick' 30 | Out-Null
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
        if (-not $RunHome) { & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore }
    }
    else { $script:Failures++ }
    $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-logictick'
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
