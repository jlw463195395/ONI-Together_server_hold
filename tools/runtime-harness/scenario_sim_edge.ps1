# Phase 0 gates + Phase 1 Sim-Edge acceptance on 188 (2026-12-18), warehouse save, host + client on one machine.
# Phase 0 (client): G2 numFramesProcessed of 0 s native calls (simprobe counters), G1 a local ModifyCell visible right
# after one 0 s call (paused and running), G3 the same with mirror=b1 (no real active region), the B0 callback backlog
# (mirror=b0), G4 the cost of the client 0 s flush (clientflush=1). Phase 1 (host + client): cell latency from the native
# step edge to the client Grid (latprobe; one machine shares the Stopwatch clock) at each -Speeds, edge on vs off
# (simedge=0 = protocol 38 timing) and with the client flush. Prints GATE / LAT lines; fails only on harness errors,
# [ERROR] log lines, missing data, or Sim-Edge not running. Quits both, restores mods.json; artifacts in runs\<time>-simedge.
param([int]$ProbeSeconds = 25, [int[]]$Speeds = @(1, 3), [switch]$Server, [switch]$SkipGates, [string[]]$AllowErrorPattern = @())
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
function Get-Field([string]$Text, [string]$Name) { if ($Text -match "$Name=([^ \]]+)") { return $Matches[1] } return '' }
function Measure-Latency([string]$Tag) {
    foreach ($i in 'host', 'client') { Invoke-Oni $i 'latprobe on' 20 | Out-Null }
    Start-Sleep -Seconds $ProbeSeconds
    $h = Invoke-Oni host "latprobe dump $Tag" 30; $c = Invoke-Oni client "latprobe dump $Tag" 30
    $hf = ($h -split ' -> ')[-1].Trim(); $cf = ($c -split ' -> ')[-1].Trim()
    $r = Invoke-Oni host "latprobe report $hf $cf $Tag" 60
    "LAT $Tag :: $r"
    foreach ($i in 'host', 'client') { Invoke-Oni $i 'latprobe off' 20 | Out-Null }
    return $r
}
function Restore-Cell([string]$Before, [int]$Cell) {
    # Puts the probed cell back as the client saw it (the host never changed it; CellResync would repair it later).
    $elem = Get-Field $Before 'elem'; $mass = Get-Field $Before 'mass'; $temp = Get-Field $Before 'temp'
    if ($elem -and $mass -and $temp) { Invoke-Oni client "simprobe modify $Cell $elem $mass $temp flush" 20 | Out-Null }
}
function Test-Modify([string]$Label, [int]$Cell) {
    $r = Invoke-Oni client "simprobe modify $Cell Water 50 300 flush" 20
    $before = if ($r -match 'before\[([^\]]*)\]') { $Matches[1] } else { '' }
    $after = if ($r -match 'after\[([^\]]*)\]') { $Matches[1] } else { '' }
    $seen = $r -match 'seen=True'
    $texChanged = (Get-Field $before 'liquidTex') -ne (Get-Field $after 'liquidTex')
    "GATE $Label :: gridAfterOneZeroCall=$seen liquidTexChanged=$texChanged flushFrames=$(Get-Field $r 'flushFrames') :: $r"
    Restore-Cell $before $Cell
    return $seen
}

"MODE server=$Server probe=${ProbeSeconds}s speeds=$($Speeds -join ',') gates=$(-not $SkipGates)"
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

    if (-not $SkipGates) {
        # --- Phase 0, paused (host paused: only 0 s native calls on the client) ---
        Invoke-Oni client 'simprobe reset' 20 | Out-Null
        Invoke-Oni client 'simprobe on' 20 | Out-Null
        Start-Sleep -Seconds 5
        $g = Invoke-Oni client 'simprobe dump g2paused' 30
        "GATE G2 paused :: $g"
        $j = Get-OniJson client 'simprobe_g2paused'
        Check 'G2 probe sees 0 s native calls while paused' ($j -and $j.dt0.calls -gt 0 -and $j.dt0.noData -eq 0) "dt0 calls=$($j.dt0.calls) processed=$($j.dt0.processed) noData=$($j.dt0.noData)"
        "GATE G2 verdict paused :: dt0 processed/calls = $($j.dt0.processed)/$($j.dt0.calls) (processed>0 means 0 s frames run World.UpdateCellInfo)"
        $gas = Invoke-Oni client 'simprobe findgas' 20
        $cell = [int](Get-Field $gas 'cell')
        Check 'test gas cell near the client camera' ($cell -gt 0) $gas
        if ($cell -gt 0) { $null = Test-Modify 'G1 paused' $cell }

        # --- Phase 0, running at 3x ---
        Invoke-Oni host 'toggle' 20 | Out-Null
        Wait-Status host 'paused=False' 30 | Out-Null
        Invoke-Oni host 'speed 3' 20 | Out-Null
        Invoke-Oni client 'simprobe reset' 20 | Out-Null
        Start-Sleep -Seconds 8
        $g = Invoke-Oni client 'simprobe dump g2run' 30
        "GATE G2 running :: $g"
        $j = Get-OniJson client 'simprobe_g2run'
        Check 'G2 probe sees native steps while running' ($j -and $j.step.calls -gt 10 -and $j.step.processed -gt 0) "step calls=$($j.step.calls) processed=$($j.step.processed); dt0 $($j.dt0.processed)/$($j.dt0.calls)"
        if ($cell -gt 0) { $null = Test-Modify 'G1 3x' $cell }

        # --- G3: mirror b1 (one dummy region outside every world) ---
        $m = Invoke-Oni client 'synccfg mirror=b1' 20
        "GATE G3 mirror=b1 :: $m"
        Start-Sleep -Seconds 2
        if ($cell -gt 0 -and $m -notmatch 'no grid cell') { $null = Test-Modify 'G3 b1' $cell }
        Invoke-Oni client 'synccfg mirror=off' 20 | Out-Null

        # --- B0: all regions with elapsed 0; does the callback backlog grow? ---
        Invoke-Oni client 'synccfg mirror=b0' 20 | Out-Null
        Invoke-Oni client 'simprobe reset' 20 | Out-Null
        Start-Sleep -Seconds 8
        $g = Invoke-Oni client 'simprobe dump b0' 30
        "GATE B0 :: $g"
        $j = Get-OniJson client 'simprobe_b0'
        "GATE B0 verdict :: step processed/calls=$($j.step.processed)/$($j.step.calls) pendingCallbacksMax=$($j.pendingCallbacksMax) (0 processed + growing backlog = the B0 trap)"
        if ($cell -gt 0) { $null = Test-Modify 'G1 b0' $cell }
        Invoke-Oni client 'synccfg mirror=off' 20 | Out-Null
    }
    else {
        Invoke-Oni host 'toggle' 20 | Out-Null
        Wait-Status host 'paused=False' 30 | Out-Null
    }

    # --- Phase 1: cell latency per speed, edge on / off, client flush on ---
    foreach ($speed in $Speeds) {
        Invoke-Oni host "speed $speed" 20 | Out-Null
        Start-Sleep -Seconds 3
        Invoke-Oni host 'synccfg simedge=1' 20 | Out-Null
        Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
        $edge = Measure-Latency "s${speed}edge"
        Invoke-Oni host 'synccfg simedge=0' 20 | Out-Null
        $base = Measure-Latency "s${speed}timer"
        Invoke-Oni host 'synccfg simedge=1' 20 | Out-Null
        Invoke-Oni client 'synccfg clientflush=1' 20 | Out-Null
        Invoke-Oni client 'simprobe reset' 20 | Out-Null
        Invoke-Oni client 'simprobe on' 20 | Out-Null
        $flush = Measure-Latency "s${speed}flush"
        "GATE G4 s$speed :: " + (Invoke-Oni client 'simprobe' 20)
        Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
        Check "latency probe matched samples at ${speed}x" ([int](Get-Field $edge 'matched') -gt 20) $edge
        $edges = Invoke-Oni host 'netstats simedge' 30
        $n = Get-OniJson host 'netstats_simedge'
        Check "Sim-Edge ticks run on the host at ${speed}x" ($n -and $n.cellSync.simEdge.edgeTicks -gt 0) "edgeTicks=$($n.cellSync.simEdge.edgeTicks) gateClosed=$($n.cellSync.simEdge.gateClosed) splits=$($n.cellSync.simEdge.unreliableSplits) conduitEdge=$($n.conduitEdge.edgeScans)/$($n.conduitEdge.timerScans) logicDigest=$($n.logicTick.digestSends) wheelSteps/s=$($n.wheelStepsPerSec) ticks/s=$($n.serverTicksPerSec)"
    }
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
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    else { $script:Failures++ }
    $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-simedge'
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
