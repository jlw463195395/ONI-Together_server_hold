# Slice 3b (2026-12-18) acceptance: frozen client gas/liquid pipes, host + client on one machine (188), warehouse save.
# The client no longer moves pipe contents (ConduitFlow.Sim200ms only advances elapsedTime and runs the conduit updaters
# with pipe writes as dry runs); the first packet of each host conduit tick re-phases its visual (lastUpdateTime,
# elapsedTime, frame start); moving homogeneous loops get tick-edge pulses. Steps:
#  1. host loads the save (listen, or -Server), client joins; both unpaused at 1x;
#  2. host "pipes find [WORLD]" picks the 16x16 chunk with the most moving gas/liquid pipe cells; the client looks at it
#     ("world W", "camera CELL") and "pipes view" must count moving pipes in its camera area (else the save has no flow);
#  3. per -Speeds: netstats windows on both (conduitFreeze section): freeze active on the client, frozen ticks run, the
#     client re-phases about once per host tick edge sent to it (0.85-1.10) and per host tick of each moving flow, zero
#     phase fights (a host value finding a client-local change, or anything but a re-phase writing lastUpdateTime),
#     at most 5 % of re-phases more than 250 ms (game time) off one tick per second;
#  4. unless -SkipAB: host synccfg conduitfreeze=0 (clients unfreeze: local simulation from the current contents, the
#     unfrozen window prints the local overwrites the freeze removes), back to 1 (frozen again, no phase fights), then
#     the client's own switch (synccfg conduitfreeze=0/1 on the client only);
#  5. unless -SkipPause: paused game = no tick edges, pulses, re-phases or frozen ticks; after unpausing they resume
#     with no phase fights;
#  6. quit both, artifacts, no [ERROR] in either Player.log.
# Prints FREEZE lines (one per window) and PASS/FAIL lines; RESULT failures=N at the end. Only processes of the test root
# are ever stopped (oni_ctl.ps1); 188's live dedicated server under D:\oni-dedicated is never touched.
# -RunHome -ModSource DIR: both instances headless on OniMoono, each in its own run home (launch_moono_runhome.ps1).
# -NativeMirror 1|0 (Slice 4c, scenario_extreme.ps1 -Steps conduitfreeze): the host sets synccfg nativemirror=N once the client
# is in, and at the end a paused "rig dump" of the pipes around the moving chunk on both sides checks every pipe's element and
# the fine pipe cells (conduit temperature sensors, thermo aquatuners) within 0.1 K; default -1 leaves both alone.
param([int]$ProbeSeconds = 20, [int[]]$Speeds = @(1, 3), [switch]$Server, [switch]$RunHome, [string]$ModSource = '',
    [string[]]$AllowErrorPattern = @(), [int]$World = -1, [switch]$SkipAB, [switch]$SkipPause, [int]$NativeMirror = -1)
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
function Get-Field([string]$Text, [string]$Name) { if ($Text -match "$Name=([^ \]]+)") { return $Matches[1] } return '' }
function Get-Freeze([string]$Instance, [string]$Tag) {
    Invoke-Oni $Instance "netstats $Tag" 30 | Out-Null
    $n = Get-OniJson $Instance "netstats_$Tag"
    if ($null -eq $n) { return $null }
    $script:LastFrame[$Instance] = $n.frameMs # frame times of the same netstats window (client smoothness)
    return $n.conduitFreeze
}
$script:LastFrame = @{}
function Get-FrameText([string]$Instance) {
    $f = $script:LastFrame[$Instance]
    if (-not $f -or [double]$f.mean -le 0) { return "$Instance fps=n/a" }
    return "$Instance fps=$([math]::Round(1000.0 / [double]$f.mean, 1)) frameMs p50=$($f.p50) p95=$($f.p95) p99=$($f.p99) max=$($f.max)"
}
function Measure-Window([string]$Tag, [int]$Seconds) {
    foreach ($i in 'host', 'client') { Invoke-Oni $i 'netstats reset' 20 | Out-Null }
    Start-Sleep -Seconds $Seconds
    $h = Get-Freeze host "h$Tag"
    $c = Get-Freeze client "c$Tag"
    $line = 'no data'
    if ($h -and $c -and $h.host) {
        $line = "client active=$($c.active) hostFlag=$($c.hostFlag) frozenTicks=$($c.gas.frozenTicks)/$($c.liquid.frozenTicks) " +
            "rephases=$($c.gas.rephases)/$($c.liquid.rephases) ($($c.gas.rephasesPerSec)/$($c.liquid.rephasesPerSec) per s) pulses=$($c.pulses) " +
            "phaseFights=$($c.phaseFights) (overwrites frozen=$($c.localOverwritesFrozen) unfrozen=$($c.localOverwritesUnfrozen) phaseResets=$($c.localPhaseResets)) " +
            "phaseErrMs n=$($c.phaseErrorMs.n) mean=$($c.phaseErrorMs.meanAbs) max=$($c.phaseErrorMs.maxAbs) late=$($c.phaseErrorMs.late) early=$($c.phaseErrorMs.early) over250=$($c.phaseErrorMs.over250) stalled=$($c.phaseErrorMs.stalled) " +
            "stale=$($c.staleEntries) dry=$($c.dryAdds)/$($c.dryRemoves) init=$($c.initFrames)x$($c.initMsMean)ms(max $($c.initMsMax)) rebuilds=$($c.rebuilds) updaterErrors=$($c.updaterErrors) | " +
            "host flag=$($h.host.freezeFlag) ticks=$($h.host.gas.ticks)/$($h.host.liquid.ticks) ($($h.host.gas.ticksPerSec)/$($h.host.liquid.ticksPerSec) per s) " +
            "movingTicks=$($h.host.gas.movingTicks)/$($h.host.liquid.movingTicks) tickEdgeSends=$($h.host.gas.tickEdgeSends)/$($h.host.liquid.tickEdgeSends) " +
            "pulses=$($h.host.pulses) fineCells=$($h.host.gas.fineCells)/$($h.host.liquid.fineCells) fineSends=$($h.host.fineSends) flowMassSends=$($h.host.flowMassSends) " +
            "immediateSuppressed=$($h.host.immediateSuppressed) resends=$($h.host.freezeFlagResends)/$($h.host.resumeResends)"
    }
    # Write-Host: the caller keeps the return value; a plain output line would end up inside it.
    Write-Host "FREEZE $Tag :: $line"
    Write-Host "FRAMES $Tag :: $(Get-FrameText client) | $(Get-FrameText host)"
    return @{ Host = $h; Client = $c }
}
function Test-Frozen([string]$Tag, $w) {
    $c = $w.Client; $h = $w.Host
    if (-not $c -or -not $h -or -not $h.host) { Check "$Tag netstats conduitFreeze on both" $false 'missing netstats or conduitFreeze section'; return }
    Check "$Tag client pipes frozen" ($c.active -eq $true) "active=$($c.active) local=$($c.localSwitch) hostFlag=$($c.hostFlag)"
    Check "$Tag frozen client clock ticks (no local movement)" (([long]$c.gas.frozenTicks + [long]$c.liquid.frozenTicks) -gt 0) "frozenTicks gas=$($c.gas.frozenTicks) liquid=$($c.liquid.frozenTicks)"
    $sends = [long]$h.host.gas.tickEdgeSends + [long]$h.host.liquid.tickEdgeSends
    $re = [long]$c.gas.rephases + [long]$c.liquid.rephases
    $ratio = if ($sends -gt 0) { [math]::Round($re / $sends, 3) } else { 0 }
    Check "$Tag client re-phases on every host tick edge sent to it" ($sends -gt 0 -and $ratio -ge 0.85 -and $ratio -le 1.10) "rephases=$re hostTickEdgeSends=$sends ratio=$ratio"
    foreach ($f in 'gas', 'liquid') {
        $moving = [long]$h.host.$f.movingTicks; $ticks = [long]$h.host.$f.ticks; $cr = [long]$c.$f.rephases
        if ($moving -le 0) { "INFO $Tag ${f}: no moving $f pipe in the client's view (host ticks=$ticks)"; continue }
        $okRate = $cr -ge [math]::Floor(0.85 * $moving) -and $cr -le [math]::Ceiling(1.10 * $ticks) + 1
        Check "$Tag $f re-phase rate ~ host tick rate" $okRate "client $($c.$f.rephasesPerSec)/s rephases=$cr | host $($h.host.$f.ticksPerSec)/s ticks=$ticks movingTicks=$moving pulses=$($h.host.$f.pulses)"
    }
    Check "$Tag zero phase fights" ([long]$c.phaseFights -eq 0) "phaseFights=$($c.phaseFights) overwritesFrozen=$($c.localOverwritesFrozen) phaseResets=$($c.localPhaseResets)"
    $n = [long]$c.phaseErrorMs.n; $over = [long]$c.phaseErrorMs.over250
    Check "$Tag re-phase timing (<= 5 % over 250 ms game time)" ($n -gt 0 -and $over -le [math]::Max(1, [math]::Floor($n * 0.05))) "n=$n meanAbs=$($c.phaseErrorMs.meanAbs) maxAbs=$($c.phaseErrorMs.maxAbs) over250=$over late=$($c.phaseErrorMs.late) early=$($c.phaseErrorMs.early)"
    Check "$Tag frozen updaters without errors" ([long]$c.updaterErrors -eq 0) "updaterErrors=$($c.updaterErrors) dryAdds=$($c.dryAdds) dryRemoves=$($c.dryRemoves)"
}
function Wait-ClientFreeze([bool]$Want, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $r = ''
    while ((Get-Date) -lt $deadline) {
        $r = Invoke-Oni client 'pipes state' 20
        if ((Get-Field $r 'active') -eq "$Want") { return $r }
        Start-Sleep -Milliseconds 500
    }
    return $r
}

"MODE server=$Server runHome=$RunHome probe=${ProbeSeconds}s speeds=$($Speeds -join ',') world=$World ab=$(-not $SkipAB) pause=$(-not $SkipPause)"
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status host 'inSession=True.*inGame=True' 300
    if ($s -notmatch 'inGame=True') { throw 'host did not load the save and start the server' }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status client 'client=InGame' 300
    if ($s -notmatch 'client=InGame') { throw 'client did not get into the game' }
    "SYNCCFG host: " + (Invoke-Oni host 'synccfg' 20)
    if ($NativeMirror -ge 0) {
        "SYNCCFG host nativemirror=$NativeMirror :: " + (Invoke-Oni host "synccfg nativemirror=$NativeMirror" 20)
        $want = "$($NativeMirror -eq 1)"; $deadline = (Get-Date).AddSeconds(15); $r = ''
        do { Start-Sleep -Milliseconds 500; $r = Invoke-Oni client 'nativemirror state' 20 } while ((Get-Date) -lt $deadline -and (Get-Field $r 'active') -ne $want)
        Check "host nativemirror=$NativeMirror reaches the client" ((Get-Field $r 'active') -eq $want) $r
    }
    $s = Invoke-Oni host 'status' 20
    if ($s -match 'paused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
    Invoke-Oni host 'speed 0' 20 | Out-Null # SetSpeed takes the index: 0 = 1x
    Start-Sleep -Seconds 6 # a few conduit ticks: flow info on the host

    # --- moving pipes in the client's view ---
    $find = Invoke-Oni host $(if ($World -ge 0) { "pipes find $World" } else { 'pipes find' }) 30
    "PIPES find :: $find"
    $bestText = Get-Field $find 'best'; $worldText = Get-Field $find 'world'
    $best = if ($bestText -match '^-?\d+$') { [int]$bestText } else { -1 }
    $bw = if ($worldText -match '^-?\d+$') { [int]$worldText } else { -1 }
    Check 'moving gas/liquid pipes in the save' ($best -ge 0) $find
    if ($best -lt 0) { throw 'no moving gas or liquid pipe in the save (use a save with pipes in flow)' }
    Invoke-Oni client "world $bw" 20 | Out-Null
    Invoke-Oni client "camera $best 10" 20 | Out-Null
    # viewport report, then the host's sends: a steady pipe new to this view may wait for the 6 s force refresh
    $viewDeadline = (Get-Date).AddSeconds(14); $view = ''
    do { Start-Sleep -Seconds 2; $view = Invoke-Oni client 'pipes view' 20 } while ((Get-Date) -lt $viewDeadline -and [int](Get-Field $view 'moving') -le 0)
    "PIPES client view :: $view"
    Check 'client sees moving pipes' ([int](Get-Field $view 'moving') -gt 0) $view

    # --- frozen windows per speed ---
    foreach ($speed in $Speeds) {
        Invoke-Oni host "speed $([math]::Max(0, [math]::Min(2, $speed - 1)))" 20 | Out-Null
        Start-Sleep -Seconds 3
        $w = Measure-Window "frozen${speed}x" $ProbeSeconds
        Test-Frozen "${speed}x" $w
    }
    Invoke-Oni host 'speed 0' 20 | Out-Null

    if (-not $SkipAB) {
        # host switch: every client unfreezes (full resend carries the flag), then freezes again
        "SYNCCFG host off: " + (Invoke-Oni host 'synccfg conduitfreeze=0' 20)
        $r = Wait-ClientFreeze $false 15
        Check 'host conduitfreeze=0 unfreezes the client' ((Get-Field $r 'active') -eq 'False') $r
        $w = Measure-Window 'unfrozen1x' $ProbeSeconds
        if ($w.Client) { "INFO unfrozen 1x: local overwrites the freeze removes = $($w.Client.localOverwritesUnfrozen) (frozen windows: 0)" }
        Check 'unfrozen client simulates its pipes again' ($w.Client -and $w.Client.active -eq $false -and ([long]$w.Client.rephases) -eq 0) "active=$($w.Client.active) rephases=$($w.Client.rephases) turnedOff=$($w.Client.turnedOff)"
        "SYNCCFG host on: " + (Invoke-Oni host 'synccfg conduitfreeze=1' 20)
        $r = Wait-ClientFreeze $true 15
        Check 'host conduitfreeze=1 freezes the client again' ((Get-Field $r 'active') -eq 'True') $r
        Start-Sleep -Seconds 3
        $w = Measure-Window 'refrozen1x' ([math]::Max(10, [int]($ProbeSeconds / 2)))
        Test-Frozen 'refrozen 1x' $w
        # the client's own switch
        Invoke-Oni client 'synccfg conduitfreeze=0' 20 | Out-Null
        $r = Wait-ClientFreeze $false 10
        Check "client's own conduitfreeze=0 unfreezes it" ((Get-Field $r 'active') -eq 'False') $r
        Invoke-Oni client 'synccfg conduitfreeze=1' 20 | Out-Null
        $r = Wait-ClientFreeze $true 10
        Check "client's own conduitfreeze=1 freezes it again" ((Get-Field $r 'active') -eq 'True') $r
        Start-Sleep -Seconds 3
    }

    if (-not $SkipPause) {
        # what the space bar does (the host's pause reaches the client); the raw 'pause' counter call may not
        $s = Invoke-Oni host 'status' 20
        if ($s -notmatch 'paused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
        $hs = Wait-Status host '\bpaused=True' 6 # \b: not playerPaused=
        if ($hs -notmatch '\bpaused=True') {
            # A dedicated server drains a manual global pause while a claimed home runs (DedicatedTimelinePolicy): no window.
            "SKIP paused window :: the host did not pause after toggle (server=$Server): $(Get-Field $hs 'paused') hold=$(Get-Field $hs 'hold')"
            $SkipPause = $true
        }
    }
    if (-not $SkipPause) {
        $cs = Wait-Status client 'paused=True' 15
        $clientPaused = $cs -match 'paused=True'
        Start-Sleep -Seconds 3
        $w = Measure-Window 'paused' 8
        $c = $w.Client; $h = $w.Host
        $ok = $c -and $h -and $h.host -and ([long]$h.host.gas.tickEdgeSends + [long]$h.host.liquid.tickEdgeSends) -eq 0 -and [long]$h.host.pulses -eq 0 -and [long]$c.rephases -eq 0
        Check 'paused: no tick edges, pulses or re-phases' $ok "host tickEdgeSends=$($h.host.gas.tickEdgeSends)/$($h.host.liquid.tickEdgeSends) pulses=$($h.host.pulses) | client rephases=$($c.rephases) clientPaused=$clientPaused"
        if ($clientPaused) {
            Check 'paused: no frozen ticks on the client' ($c -and ([long]$c.gas.frozenTicks + [long]$c.liquid.frozenTicks) -eq 0) "frozenTicks=$($c.gas.frozenTicks)/$($c.liquid.frozenTicks)"
        } else { "INFO the client did not report paused=True within 15 s: frozen-tick check skipped ($cs)" }
        Invoke-Oni host 'toggle' 20 | Out-Null
        [void](Wait-Status client 'paused=False' 15)
        Start-Sleep -Seconds 2
        $w = Measure-Window 'resumed1x' 10
        Check 'resumed: re-phases again without phase fights' ($w.Client -and [long]$w.Client.rephases -gt 0 -and [long]$w.Client.phaseFights -eq 0) "rephases=$($w.Client.rephases) phaseFights=$($w.Client.phaseFights)"
    }
    if ($NativeMirror -ge 0) {
        $xy = Invoke-Oni host "xy $best" 20
        if ($xy -match '= (-?\d+),(-?\d+)') {
            $rect = "$([int]$Matches[1] - 10) $([int]$Matches[2] - 10) $([int]$Matches[1] + 10) $([int]$Matches[2] + 10)"
            if ((Invoke-Oni host 'status' 20) -notmatch '\bpaused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
            [void](Wait-Status client '\bpaused=True' 10)
            Start-Sleep -Seconds 2
            Invoke-Oni host "rig dump h_pipesfine $rect" 30 | Out-Null
            Invoke-Oni client "rig dump c_pipesfine $rect" 30 | Out-Null
            $line = Invoke-Oni host "rig compare $script:OniRoot\host\harness\rigdump_h_pipesfine.json $script:OniRoot\client\harness\rigdump_c_pipesfine.json pipesfine" 60
            if ((Invoke-Oni host 'status' 20) -match '\bpaused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
            [void](Wait-Status client '\bpaused=False' 10)
            $cmp = Get-OniJson host 'rigcmp_pipesfine'
            if ($null -eq $cmp) { Check "nativemirror=$NativeMirror pipes in view compared" $false $line }
            else {
                $res = $cmp.result
                "PIPESFINE nativemirror=$NativeMirror :: pipes=$($res.Pipes) missing=$($res.PipesMissing) elementMismatches=$($res.PipeElementMismatches) maxDT=$($res.PipeMaxDeltaK) fine bad/filled/all=$($res.FinePipeBad)/$($res.FinePipeFilled)/$($res.FinePipes) fineMaxDT=$($res.FinePipeMaxDeltaK)"
                # the pipes are frozen in both modes (Slice 3b): both are checked (scenario_extreme.ps1 prints mirror=0 as the control)
                Check "nativemirror=$NativeMirror pipe contents element equal in view (paused)" ([int]$res.Pipes -gt 0 -and [int]$res.PipesMissing -eq 0 -and [int]$res.PipeElementMismatches -eq 0) "pipes=$($res.Pipes) missing=$($res.PipesMissing) mismatches=$($res.PipeElementMismatches) maxDT=$($res.PipeMaxDeltaK) notes=$(@($res.Notes) -join ' | ')"
                if ([int]$res.FinePipeFilled -gt 0) { Check "nativemirror=$NativeMirror fine pipe cells |dT| <= 0.1 K" ([int]$res.FinePipeBad -eq 0) "bad=$($res.FinePipeBad)/$($res.FinePipeFilled) maxDT=$($res.FinePipeMaxDeltaK) K" }
                else { "SKIP nativemirror=$NativeMirror fine pipe cells |dT| <= 0.1 K :: no filled fine pipe cell (conduit temperature sensor / thermo aquatuner) within 10 cells of $best (fine cells=$($res.FinePipes)); the rig session's pump rig has one (scenario_extreme.ps1)" }
            }
        }
        else { "SKIP nativemirror=$NativeMirror pipes in view :: no position for $best ($xy)" }
    }
    "PIPES final client :: " + (Invoke-Oni client 'pipes final' 30)
    "PIPES final host :: " + (Invoke-Oni host 'pipes final' 30)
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
    $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-conduitfreeze'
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
