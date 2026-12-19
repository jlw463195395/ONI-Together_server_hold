# Phase 0 gates + Phase 1 Sim-Edge acceptance on 188 (2026-12-18), warehouse save, host + client on one machine.
# Phase 0 (client): G2 numFramesProcessed of 0 s native calls (simprobe counters), G1 a local ModifyCell visible right
# after one 0 s call (paused and running), G3 the same with mirror=b1 (no real active region; the dummy region falls back
# to a Neutronium block on single-world saves), B0 (mirror=b0: step processed/calls decides; plus a ModifyCell completion
# callback that only fires on a processed native call), G4 the cost of the client 0 s flush (clientflush=1).
# Phase 1 (host + client): cell latency from the native step edge to the client Grid (latprobe; one machine shares the
# Stopwatch clock) at each -Speeds, edge on vs off (simedge=0 = protocol 38 timing) and with the client flush; the host's
# conduit edge scans; lowmass on vs off traffic. Prints GATE / LAT / TRAFFIC lines; fails on harness errors, [ERROR] log
# lines, missing data, or the new hooks not running. Needs both instances on the vanilla engine (engine_config.json).
# Only processes of the test root are ever stopped (oni_ctl.ps1's Stop-OniProcesses, fail-closed): 188 also runs the live
# dedicated server (OniMoono.exe under D:\oni-dedicated), which must never be touched.
# -RunHome -ModSource DIR (the owner's PC while 188 is away): both instances on OniMoono, headless, each in its own run
# home (launch_moono_runhome.ps1): no window, the user's Documents\Klei (installed mods, mods.json, saves) untouched,
# oni_mods.ps1 never called. The Phase 0 gates (camera, native textures) are skipped there; Phase 1 runs as usual.
# -ClientFps N runs the client at N fps (vsync off): above 60 fps at 1x some frames hold less than one 1/60 s sim sub-tick
# and the game makes its own 0 s native call there, the case the pipelined flush must skip. -SkipExtras drops the b0
# preview and the lowmass comparison.
# -LossTest (protocol 39) drops 10 % of the host's unreliable cell packets (synccfg droppct=10) for one 1x window with the
# pipelined flush and chunk resync held: reliable latest must resend the still-newest cells, the loss-to-ack recovery P95
# within one RTO (the RTO in effect, max(2 RTT, 100 ms, SRTT + 4 RTTVAR)), and after a pause (the drain) the client's
# cells must match the host's (cells + celldiff); the same window with rl=0 is the control. Every speed prints an RL line (sent, acked, lost, spurious, superseded,
# resent, ack delay, RTO, recovery, ch0 queue depth) and checks loss rate < 5 % and ch0 depth P95 <= 8.
# -FpsProbe: 10 s of the host alone at 1x before the client starts, then, after the join, 10 s of frame times on both
# instances per window layout: covered (as launched: the client, started last, covers the host), aside (the client's
# window moved off the screen, still the foreground: the host visible but unfocused), back (the client covers the host
# again), hostfront / clientfront (winctl.ps1 swaps the foreground window), ecoqos / timeres (client in front, both
# games opted out of one of Windows' power throttling kinds: EcoQoS, the timer resolution of occluded windows), hostcpu
# (host priority class AboveNormal), hostgpu (host priority class back, its GPU scheduling priority class raised),
# clientcap10 / clientuncap (client fps 10 0, then back to fps -1 1; with vsync on Unity ignores the cap), cellslow (host
# synccfg viewportms=1000 worldms=2000 otherms=10000 resync=0: cell scans 4x less often, no cell resync). -FpsPhases picks the phases
# (default covered, clientcap10, clientuncap, hostfront, clientfront, cellslow; cfg:KEY=VALUE sets a host synccfg key, e.g.
# cfg:hotcell=0 then cfg:hotcell=1 for the host frame cost of a Slice 3 feature). Each
# phase prints both games' GPU scheduling priority class, CPU set allocation (Game Mode reserves CPU sets) and the CPU
# (cores busy, busiest threads) and 3D engine share per process; prints FPS lines and stops (why 188 ran at ~30 fps).
# -BudgetAB (with -Server: only the dedicated profile scales the budget) adds, at each speed, the pipelined flush with the
# flat 48 KiB/s cell budget (budgetspeed=0) against the speed-scaled one (48/72/96 KiB/s at 1x/2x/3x): LAT and TRAFFIC
# lines with starvedViewport and the governed budget. clientflush defaults to 1 since Slice 1; the gates and the edge /
# timer windows set it to 0 themselves.
# Slice 3a: every speed prints a HOT line (hot-cell set: classes, promotions per source; the first client's hot lane: runs,
# cells, updates, bytes, capped) and checks that the lane ran and stayed within 25 % of the cell budget. -HotAB adds, at each
# speed, the pipelined flush with the hot lane off (synccfg hotcell=0) and on: LAT and TRAFFIC lines.
# Slice 4a: -MirrorAB adds, at each speed, the pipelined flush with the client's native mirror off (synccfg nativemirror=0,
# the client steps its own sim) and on (B0): LAT, G4 (the client's 0 s flush cost) and TRAFFIC lines, and the per-client
# cell bandwidth checked against the governed budget.
param([int]$ProbeSeconds = 25, [int[]]$Speeds = @(1, 3), [switch]$Server, [switch]$SkipGates, [switch]$RunHome, [string]$ModSource = '',
    [string[]]$AllowErrorPattern = @(), [int]$ClientFps = 0, [switch]$SkipExtras, [switch]$BudgetAB, [switch]$LossTest, [switch]$HotAB,
    [switch]$FpsProbe, [string[]]$FpsPhases = @('covered', 'clientcap10', 'clientuncap', 'hostfront', 'clientfront', 'cellslow'),
    [switch]$MirrorAB)
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"

# Get-OniTestProcesses / Stop-OniProcesses (oni_ctl.ps1): test-root processes only, never by name alone (188 runs the
# live OniMoono.exe dedicated server too).
if ($RunHome) {
    if (-not $ModSource -or -not (Test-Path "$ModSource\ONI_Together.dll")) { "ABORT: -RunHome needs -ModSource <dir with ONI_Together.dll>"; exit 2 }
    $SkipGates = $true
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
function Measure-Latency([string]$Tag) {
    foreach ($i in 'host', 'client') { Invoke-Oni $i 'latprobe on' 20 | Out-Null }
    Start-Sleep -Seconds $ProbeSeconds
    $h = Invoke-Oni host "latprobe dump $Tag" 30; $c = Invoke-Oni client "latprobe dump $Tag" 30
    $hf = ($h -split ' -> ')[-1].Trim(); $cf = ($c -split ' -> ')[-1].Trim()
    $r = Invoke-Oni host "latprobe report $hf $cf $Tag" 60
    Write-Host "LAT $Tag :: $r" # host stream: a caller that keeps only the report string still prints the line
    foreach ($i in 'host', 'client') { Invoke-Oni $i 'latprobe off' 20 | Out-Null }
    return $r
}
function Restore-Cell([string]$Before, [int]$Cell) {
    # Puts the probed cell back as the client saw it (the host never changed it; CellResync would repair it later).
    $elem = Get-Field $Before 'elem'; $mass = Get-Field $Before 'mass'; $temp = Get-Field $Before 'temp'
    if ($elem -and $mass -and $temp) { Invoke-Oni client "simprobe modify $Cell $elem $mass $temp flush" 20 | Out-Null }
}
function Test-Modify([string]$Label, [int]$Cell, [switch]$Callback) {
    $extra = if ($Callback) { ' cb' } else { '' }
    $r = Invoke-Oni client "simprobe modify $Cell Water 50 300 flush$extra" 20
    $before = if ($r -match 'before\[([^\]]*)\]') { $Matches[1] } else { '' }
    $after = if ($r -match 'after\[([^\]]*)\]') { $Matches[1] } else { '' }
    $seen = $r -match 'seen=True'
    $texChanged = (Get-Field $before 'liquidTex') -ne (Get-Field $after 'liquidTex')
    "GATE $Label :: gridAfterOneZeroCall=$seen liquidTexChanged=$texChanged flushFrames=$(Get-Field $r 'flushFrames') :: $r"
    if ($Callback) {
        Start-Sleep -Seconds 4 # several native steps (or 0 s frames) for the callback to come back
        Invoke-Oni client "simprobe dump cb_$($Label -replace '\W', '')" 30 | Out-Null
        $j = Get-OniJson client "simprobe_cb_$($Label -replace '\W', '')"
        "GATE $Label callback :: fired=$($j.watch.callbackFired) nativeCallsUntil=$($j.watch.nativeCallsUntilCallback) msUntil=$($j.watch.msUntilCallback) nativeCallsSoFar=$($j.watch.nativeCallsSoFar) pendingCallbacks=$($j.pendingCallbacksLast)"
    }
    Restore-Cell $before $Cell
}
function Get-RlLine($n) {
    $r = @($n.cellSync.clients)[0].reliableLatest
    if (-not $r) { return 'no reliableLatest stats' }
    return "sent=$($r.sent) tracked=$($r.trackedSent) acked=$($r.acked) lost=$($r.lost) spurious=$($r.spuriousLosses) lossRate=$($r.lossRate) lostCells=$($r.lostCells) superseded=$($r.supersededCells) resent=$($r.resentCells) deferred=$($r.resendDeferred) inFlight=$($r.inFlight) awaiting=$($r.awaitingResend) reused=$($r.reusedUnacked) ackRttMs=$($r.ackRttMs) rtoMs=$($r.rtoMs) acks=$($r.acksReceived) ackLatestAgeMs=$($r.ackLatestAgeMs) recoveries=$($r.recoveries) recoveryMs=$($r.recoveryMsP50)/$($r.recoveryMsP95)/$($r.recoveryMsMax) ch0Depth=$($r.ch0DepthP50)/$($r.ch0DepthP95)/$($r.ch0DepthMax) ch3Depth=$($r.ch3DepthP50)/$($r.ch3DepthP95)/$($r.ch3DepthMax) drops=$($n.cellSync.injectedDrops)"
}
function Get-HotLine($n) {
    $hc = $n.cellSync.hotCells; $hl = @($n.cellSync.clients)[0].hotLane
    if (-not $hc) { return 'no hotCells stats' }
    $src = (@($hc.bySource.PSObject.Properties) | Where-Object { [long]$_.Value -gt 0 } | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ','
    return "enabled=$($hc.enabled) inSet=$($hc.inSet) hot/fine/critical=$(@($hc.active) -join '/') promotions=$($hc.promotions) added=$($hc.added) evicted=$($hc.evicted) expired=$($hc.expired) stateSkippedFull=$($hc.stateSkippedFull) sources=[$src] lane: runs=$($hl.runs) cells=$($hl.cells) updates=$($hl.updates) bytes=$($hl.bytes) capped=$($hl.capped) budgetBps=$($hl.budgetBps) fineStateUpdates=$($hl.fineStateUpdates) cellBytes=$(@($n.cellSync.clients)[0].estimatedBytes)"
}
function Get-Drift([string]$Tag) {
    # host paused by the caller: cell digests on both sides, then host vs client (scenario_netsync's Invoke-CellDiff)
    $hb = (Get-OniResultLines host).Count; $cb = (Get-OniResultLines client).Count
    Invoke-Oni host "cells h$Tag" 20 | Out-Null
    Invoke-Oni client "cells c$Tag" 20 | Out-Null
    [void](Wait-OniResult host "cells h$Tag (done|FAILED)" $hb 180)
    [void](Wait-OniResult client "cells c$Tag (done|FAILED)" $cb 180)
    $line = Invoke-Oni client "celldiff $script:OniRoot\host\harness\cells_h$Tag.json $script:OniRoot\client\harness\cells_c$Tag.json d$Tag 10" 180
    $j = Get-OniJson client "celldiff_d$Tag"
    $elem = 0; foreach ($w in @($j.worlds)) { $elem += [int]$w.elementMismatch }
    return @{ Line = ($line -replace '^.*=> ', ''); Json = $j; ElementMismatch = $elem }
}
function Get-CellTraffic([string]$Tag) {
    Invoke-Oni host "netstats $Tag" 30 | Out-Null
    $n = Get-OniJson host "netstats_$Tag"
    $c = @($n.cellSync.clients)[0]
    return "unreliable=$($c.unreliableUpdates) reliable=$($c.reliableUpdates) packets=$($c.packets) bytes=$($c.estimatedBytes) starvedTicks=$($c.starvedTicks)/$($c.ticks) starvedViewport=$($c.starvedViewportTicks) tempOnly=$($c.temperatureOnly) backoff=$($c.backoff) budget=$($c.governedBudgetBps)"
}
function Invoke-WinCtl([string]$Do, [int]$ProcessId, [string]$Pids, [int]$X = 0, [int]$Y = 0) {
    # winctl.ps1 in the desktop session (one-shot /IT task like oni_task.ps1); its lines come back through a file
    $out = "$script:OniRoot\winctl_out.txt"
    Remove-Item $out -Force -ErrorAction SilentlyContinue
    $action = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File $script:OniRoot\scripts\winctl.ps1 -Do $Do -ProcessId $ProcessId -Pids $Pids -X:$X -Y:$Y -Out $out"
    schtasks /Create /TN oni-test-winctl /TR $action /SC ONCE /ST 23:59 /RU Administrator /IT /F | Out-Null
    schtasks /Run /TN oni-test-winctl | Out-Null
    schtasks /Delete /TN oni-test-winctl /F 2>$null | Out-Null
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline -and -not (Test-Path $out)) { Start-Sleep -Milliseconds 300 }
    Start-Sleep -Milliseconds 300
    if (Test-Path $out) { return ((Get-Content $out) -join ' | ') }
    return "winctl $Do gave no output"
}
function Measure-Load([int]$Seconds, [hashtable]$Games) {
    # Waits $Seconds while sampling: CPU per process over the window (cores busy) and the 3D engine share per process
    # (the WMI perf classes, whose names are not localized; 188 runs Windows in Chinese).
    $label = @{}; foreach ($k in $Games.Keys) { $label[[int]$Games[$k]] = $k }
    $before = @{}
    foreach ($p in Get-Process) { try { $before[$p.Id] = $p.TotalProcessorTime.TotalSeconds } catch {} }
    $thrBefore = @{}
    foreach ($k in $Games.Keys) {
        $gp = Get-Process -Id $Games[$k] -ErrorAction SilentlyContinue
        if ($gp) { foreach ($t in $gp.Threads) { try { $thrBefore["$($Games[$k]):$($t.Id)"] = $t.TotalProcessorTime.TotalSeconds } catch {} } }
    }
    $gpu = @{}; $n = 0; $cpu = 0.0
    $t0 = Get-Date
    while (((Get-Date) - $t0).TotalSeconds -lt $Seconds) {
        foreach ($e in @(Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -ErrorAction SilentlyContinue)) {
            if ($e.Name -match '^pid_(\d+)_.*engtype_3D$') { $k = [int]$Matches[1]; $gpu[$k] = [double]$gpu[$k] + [double]$e.UtilizationPercentage }
        }
        $c = Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" -ErrorAction SilentlyContinue
        if ($c) { $cpu += [double]$c.PercentProcessorTime }
        $n++
        Start-Sleep -Milliseconds 1000
    }
    $wall = ((Get-Date) - $t0).TotalSeconds
    $rows = @(foreach ($p in Get-Process) {
        if ($before.ContainsKey($p.Id)) {
            try { [pscustomobject]@{ Id = $p.Id; Name = $p.ProcessName; Cores = ($p.TotalProcessorTime.TotalSeconds - $before[$p.Id]) / $wall } } catch {}
        }
    })
    $threads = foreach ($k in $Games.Keys) {
        $gp = Get-Process -Id $Games[$k] -ErrorAction SilentlyContinue
        if (-not $gp) { continue }
        $ts = @(foreach ($t in $gp.Threads) {
            $key = "$($Games[$k]):$($t.Id)"
            if ($thrBefore.ContainsKey($key)) { try { [pscustomobject]@{ Id = $t.Id; Pct = 100.0 * ($t.TotalProcessorTime.TotalSeconds - $thrBefore[$key]) / $wall } } catch {} }
        })
        "$k=" + (($ts | Sort-Object Pct -Descending | Select-Object -First 4 | ForEach-Object { "$($_.Id):$([math]::Round($_.Pct))%" }) -join ',')
    }
    $name = { param($id, $fallback) if ($label.ContainsKey([int]$id)) { $label[[int]$id] } else { "$fallback($id)" } }
    $top = $rows | Sort-Object Cores -Descending | Select-Object -First 6 | ForEach-Object { "$(& $name $_.Id $_.Name)=$([math]::Round($_.Cores, 2))" }
    $g = $gpu.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 4 | ForEach-Object {
        "$(& $name $_.Key (Get-Process -Id $_.Key -ErrorAction SilentlyContinue).ProcessName)=$([math]::Round($_.Value / [math]::Max(1, $n), 1))%"
    }
    return "cpuTotal=$([math]::Round($cpu / [math]::Max(1, $n), 1))% of $([Environment]::ProcessorCount) threads; cores busy: $($top -join ' '); gpu3D: $($g -join ' '); busiest threads: $($threads -join ' '); samples=$n"
}

# Both instances must be the windowed vanilla game: the gates read Camera.main and the native PropertyTextures.
$engineCfg = "$script:OniRoot\engine_config.json"
if (-not $RunHome -and (Test-Path $engineCfg)) {
    $engines = Get-Content $engineCfg -Raw | ConvertFrom-Json
    # Only the gates need Camera.main and the native PropertyTextures. -FpsProbe and -SkipGates also run with headless
    # Moono instances (the bed's default client; -FpsProbe needs a windowed host), like the live dedicated server.
    if (($engines.host -eq 'moono' -and ($FpsProbe -or -not $SkipGates)) -or ($engines.client -eq 'moono' -and -not ($FpsProbe -or $SkipGates))) {
        "ABORT: $engineCfg selects moono ($((Get-Content $engineCfg -Raw).Trim())); the gates need vanilla on both (-SkipGates runs headless Moono; -FpsProbe needs a vanilla host)"
        exit 2
    }
}

"MODE engines=$(if (Test-Path $engineCfg) { (Get-Content $engineCfg -Raw).Trim() } else { 'vanilla' }) server=$Server runHome=$RunHome probe=${ProbeSeconds}s speeds=$($Speeds -join ',') gates=$(-not $SkipGates) clientFps=$ClientFps extras=$(-not $SkipExtras)"
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status host 'inSession=True.*inGame=True' 300
    if ($s -notmatch 'inGame=True') { throw 'host did not load the save and start the server' }
    if ($FpsProbe) {
        # the host alone (mod loaded, no remote player yet) at 1x: what the save itself costs on this machine
        $s = Invoke-Oni host 'status' 20
        if ($s -match 'paused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
        Invoke-Oni host 'speed 0' 20 | Out-Null
        Start-Sleep -Seconds 3
        $hostPid = @(Get-OniTestProcesses | Where-Object { $_.Name -eq 'OxygenNotIncluded.exe' -and $_.ExecutablePath -like "*\host\*" })[0].ProcessId
        "FPS host alone winctl :: " + (Invoke-WinCtl query 0 "$hostPid")
        Invoke-Oni host 'netstats reset' 20 | Out-Null
        "FPS host alone load :: " + (Measure-Load 10 @{ host = $hostPid })
        Invoke-Oni host 'netstats fpsalone' 30 | Out-Null
        $n = Get-OniJson host 'netstats_fpsalone'
        $f = $n.frameMs
        "FPS host alone :: fps=$(if ($f -and [double]$f.mean -gt 0) { [math]::Round(1000.0 / [double]$f.mean, 1) } else { -1 }) frameMs mean=$($f.mean) p50=$($f.p50) p95=$($f.p95) max=$($f.max) n=$($f.count) cycle=$($n.cycle) caps :: $(Invoke-Oni host 'fps' 20)"
        "FPS host alone syncCost :: " + ($n.syncCost | ConvertTo-Json -Depth 3 -Compress)
    }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status client 'client=InGame' 300
    if ($s -notmatch 'client=InGame') { throw 'client did not get into the game' }
    "SYNCCFG host: " + (Invoke-Oni host 'synccfg' 20)
    if ($FpsProbe) {
        foreach ($i in 'host', 'client') { "FPS $i caps :: " + (Invoke-Oni $i 'fps' 20) }
        $games = @{}
        foreach ($p in @(Get-OniTestProcesses | Where-Object { $_.Name -ne 'Restarter.exe' })) {
            $gp = Get-Process -Id $p.ProcessId -ErrorAction SilentlyContinue
            $inst = if ($p.ExecutablePath -match '\\(host|client)\\[^\\]+$') { $Matches[1] }
                elseif ($p.CommandLine -match '--game\s+"?[^"]*\\(host|client)"?(\s|$)') { $Matches[1] } # Moono: --game <root>\client
                else { 'other' }
            if ($inst -ne 'other') { $games[$inst] = [int]$p.ProcessId }
            "FPS process :: $inst $($p.Name) pid=$($p.ProcessId) priority=$($gp.PriorityClass) path=$($p.ExecutablePath)"
        }
        $pids = "$($games['host']),$($games['client'])"
        # Power throttling opt-out (SetProcessInformation ProcessPowerThrottling, StateMask 0: EXECUTION_SPEED = never EcoQoS,
        # IGNORE_TIMER_RESOLUTION = always honor the timer resolution, Windows 11 only) and the scheduling state per process
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class OniPowerThrottle {
    [StructLayout(LayoutKind.Sequential)] public struct State { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetProcessInformation(IntPtr h, int infoClass, ref State s, int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    public static string OptOut(int pid, uint mask) {
        IntPtr h = OpenProcess(0x0200, false, pid);
        if (h == IntPtr.Zero) return "OpenProcess failed " + Marshal.GetLastWin32Error();
        State s = new State { Version = 1, ControlMask = mask, StateMask = 0 };
        bool ok = SetProcessInformation(h, 4, ref s, Marshal.SizeOf(typeof(State)));
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        CloseHandle(h);
        return ok ? "ok" : "SetProcessInformation failed " + err;
    }
}
public static class OniSched {
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("gdi32.dll")] static extern int D3DKMTGetProcessSchedulingPriorityClass(IntPtr h, out int prio);
    [DllImport("gdi32.dll")] static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr h, int prio);
    [DllImport("ntdll.dll")] static extern int RtlAdjustPrivilege(int privilege, bool enable, bool thread, out bool wasEnabled);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetSystemCpuSetInformation(IntPtr info, uint len, out uint returned, IntPtr process, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessDefaultCpuSets(IntPtr h, uint[] ids, uint count, out uint required);
    // D3DKMT_SCHEDULINGPRIORITYCLASS: 0 idle, 1 below normal, 2 normal, 3 above normal, 4 high, 5 realtime
    public static string GpuPriority(int pid) {
        IntPtr h = OpenProcess(0x0400, false, pid);
        if (h == IntPtr.Zero) return "open failed " + Marshal.GetLastWin32Error();
        int prio; int st = D3DKMTGetProcessSchedulingPriorityClass(h, out prio);
        CloseHandle(h);
        return st == 0 ? prio.ToString() : "status 0x" + st.ToString("X8");
    }
    public static string SetGpuPriority(int pid, int prio) {
        bool was; int adj = RtlAdjustPrivilege(14, true, false, out was); // SeIncreaseBasePriorityPrivilege
        IntPtr h = OpenProcess(0x0200 | 0x0400, false, pid);
        if (h == IntPtr.Zero) return "open failed " + Marshal.GetLastWin32Error();
        int st = D3DKMTSetProcessSchedulingPriorityClass(h, prio);
        CloseHandle(h);
        return (st == 0 ? "ok" : "status 0x" + st.ToString("X8")) + " privilege=0x" + adj.ToString("X8");
    }
    public static string CpuSets(int pid) {
        IntPtr h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return "open failed " + Marshal.GetLastWin32Error();
        uint len;
        GetSystemCpuSetInformation(IntPtr.Zero, 0, out len, h, 0);
        if (len == 0) { CloseHandle(h); return "no cpu set info " + Marshal.GetLastWin32Error(); }
        IntPtr buf = Marshal.AllocHGlobal((int)len);
        try {
            if (!GetSystemCpuSetInformation(buf, len, out len, h, 0)) return "cpu set query failed " + Marshal.GetLastWin32Error();
            int off = 0, total = 0, allocated = 0, mine = 0, parked = 0;
            while (off + 20 <= len) {
                int size = Marshal.ReadInt32(buf, off);
                byte flags = Marshal.ReadByte(buf, off + 19);
                total++;
                if ((flags & 1) != 0) parked++;
                if ((flags & 2) != 0) allocated++;
                if ((flags & 4) != 0) mine++;
                if (size <= 0) break;
                off += size;
            }
            uint req; uint[] ids = new uint[64];
            string def = GetProcessDefaultCpuSets(h, ids, 64, out req) ? (req == 0 ? "none" : req.ToString()) : "err " + Marshal.GetLastWin32Error();
            return "cpuSets=" + total + " allocated=" + allocated + " allocatedToIt=" + mine + " parked=" + parked + " defaultSets=" + def;
        } finally { Marshal.FreeHGlobal(buf); CloseHandle(h); }
    }
}
'@
        $s = Invoke-Oni host 'status' 20
        if ($s -match 'paused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
        Invoke-Oni host 'speed 0' 20 | Out-Null
        $os = Get-CimInstance Win32_OperatingSystem
        $gd = Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers' -ErrorAction SilentlyContinue
        $gb = Get-ItemProperty 'HKCU:\Software\Microsoft\GameBar' -ErrorAction SilentlyContinue
        "FPS system :: $($os.Caption) build $($os.BuildNumber) ($($os.Version)) HwSchMode=$($gd.HwSchMode) AutoGameModeEnabled=$($gb.AutoGameModeEnabled)"
        $hostPrio = (Get-Process -Id $games['host']).PriorityClass
        foreach ($phase in @($FpsPhases -split ',' | Where-Object { $_ })) { # powershell -File passes "a,b" as one string
            switch ($phase) {
                'hostcpu' { $gp = Get-Process -Id $games['host']; $gp.PriorityClass = 'AboveNormal'; "FPS $phase :: host priority $hostPrio -> $($gp.PriorityClass)" }
                'hostgpu' {
                    $gp = Get-Process -Id $games['host']; $gp.PriorityClass = $hostPrio
                    $r = [OniSched]::SetGpuPriority($games['host'], 4)
                    if ($r -notlike 'ok*') { $r += '; above normal: ' + [OniSched]::SetGpuPriority($games['host'], 3) }
                    "FPS $phase :: host priority back to $($gp.PriorityClass), GPU priority class: $r"
                }
                'clientcap10' { "FPS $phase :: " + (Invoke-Oni client 'fps 10 0' 20) }
                'clientuncap' { "FPS $phase :: " + (Invoke-Oni client 'fps -1 1' 20) }
                'cellslow' { "FPS $phase :: " + (Invoke-Oni host 'synccfg viewportms=1000 worldms=2000 otherms=10000 resync=0' 20) }
                # Slice 3: host frame cost of a Slice 3 feature, off then on again ("cfg:KEY=VALUE" sets any host synccfg key)
                { $_ -like 'cfg:*' } { "FPS $phase :: " + (Invoke-Oni host ('synccfg ' + $phase.Substring(4)) 20) }
                'covered' { "FPS $phase winctl :: " + (Invoke-WinCtl query 0 $pids) }
                'hostfront' { "FPS $phase winctl :: " + (Invoke-WinCtl front $games['host'] $pids) }
                'clientfront' { "FPS $phase winctl :: " + (Invoke-WinCtl front $games['client'] $pids) }
                'aside' { "FPS $phase winctl :: " + (Invoke-WinCtl move $games['client'] $pids 1930 0) }
                'back' { "FPS $phase winctl :: " + (Invoke-WinCtl move $games['client'] $pids -7 0) }
                'ecoqos' { foreach ($k in 'host', 'client') { "FPS $phase $k :: " + [OniPowerThrottle]::OptOut($games[$k], 0x1) } }
                'timeres' { foreach ($k in 'host', 'client') { "FPS $phase $k :: " + [OniPowerThrottle]::OptOut($games[$k], 0x4) } }
            }
            "FPS $phase sched :: " + (@(foreach ($k in 'host', 'client') { $gp = Get-Process -Id $games[$k] -ErrorAction SilentlyContinue; "$k cpu=$($gp.PriorityClass) gpu=$([OniSched]::GpuPriority($games[$k])) $([OniSched]::CpuSets($games[$k]))" }) -join ' | ')
            Start-Sleep -Seconds 2
            foreach ($i in 'host', 'client') { Invoke-Oni $i 'netstats reset' 20 | Out-Null }
            $load = Measure-Load 10 $games
            foreach ($i in 'host', 'client') {
                $tag = $phase -replace '\W', '' # cfg:hotcell=0 -> cfghotcell0 (a file name)
                Invoke-Oni $i "netstats fps$tag" 30 | Out-Null
                $n = Get-OniJson $i "netstats_fps$tag"
                $f = $n.frameMs
                $fps = if ($f -and [double]$f.mean -gt 0) { [math]::Round(1000.0 / [double]$f.mean, 1) } else { -1 }
                "FPS $i $phase :: fps=$fps frameMs mean=$($f.mean) p50=$($f.p50) p95=$($f.p95) p99=$($f.p99) max=$($f.max) n=$($f.count) ticks/s=$($n.serverTicksPerSec)"
                if ($i -eq 'host') { "FPS host $phase syncCost :: " + ($n.syncCost | ConvertTo-Json -Depth 3 -Compress) }
            }
            "FPS $phase load :: $load"
        }
        return
    }
    if ($ClientFps -gt 0) { "CLIENTFPS :: " + (Invoke-Oni client "fps $ClientFps 0" 20) }

    if (-not $SkipGates) {
        # --- Phase 0, paused (host paused: only 0 s native calls on the client); no client flush (default 1) here ---
        Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
        Invoke-Oni client 'simprobe reset' 20 | Out-Null
        Invoke-Oni client 'simprobe on' 20 | Out-Null
        Start-Sleep -Seconds 5
        "GATE G2 paused :: " + (Invoke-Oni client 'simprobe dump g2paused' 30)
        $j = Get-OniJson client 'simprobe_g2paused'
        Check 'G2 probe sees 0 s native calls while paused' ($j -and $j.dt0.calls -gt 0 -and $j.dt0.noData -eq 0) "dt0 calls=$($j.dt0.calls) processed=$($j.dt0.processed) noData=$($j.dt0.noData)"
        "GATE G2 verdict paused :: dt0 processed/calls = $($j.dt0.processed)/$($j.dt0.calls) (processed>0: 0 s frames run World.UpdateCellInfo)"
        $gas = Invoke-Oni client 'simprobe findgas' 20
        $cell = [int](Get-Field $gas 'cell')
        Check 'test gas cell near the client camera' ($cell -gt 0) $gas
        if ($cell -gt 0) { Test-Modify 'G1 paused' $cell -Callback }

        # --- Phase 0, running at 3x ---
        Invoke-Oni host 'toggle' 20 | Out-Null
        Wait-Status host 'paused=False' 30 | Out-Null
        Invoke-Oni host 'speed 2' 20 | Out-Null # SetSpeed takes the index (Speed % 3): 2 = 3x
        Invoke-Oni client 'simprobe reset' 20 | Out-Null
        Start-Sleep -Seconds 8
        "GATE G2 running :: " + (Invoke-Oni client 'simprobe dump g2run' 30)
        $j = Get-OniJson client 'simprobe_g2run'
        Check 'G2 probe sees native steps while running' ($j -and $j.step.calls -gt 10 -and $j.step.processed -gt 0) "step calls=$($j.step.calls) processed=$($j.step.processed); dt0 $($j.dt0.processed)/$($j.dt0.calls)"
        if ($cell -gt 0) { Test-Modify 'G1 3x' $cell -Callback }

        # --- G3: mirror b1 (one dummy region outside every world, or a Neutronium block on a single-world save) ---
        $m = Invoke-Oni client 'synccfg mirror=b1' 20
        $b1ok = $m -match 'mirror=b1:'
        Check 'G3 mirror=b1 dummy region resolved' $b1ok ("mirror=" + (Get-Field $m 'mirror'))
        if ($b1ok -and $cell -gt 0) {
            Start-Sleep -Seconds 2
            Test-Modify 'G3 b1' $cell -Callback
        }
        Invoke-Oni client 'synccfg mirror=off' 20 | Out-Null

        # --- B0: every region with elapsed 0. Verdict: step processed == 0 means the B0 trap (callbacks, solid and
        # liquid change events, nav updates never run); the ModifyCell callback shows it directly. ---
        Invoke-Oni client 'synccfg mirror=b0' 20 | Out-Null
        Invoke-Oni client 'simprobe reset' 20 | Out-Null
        Start-Sleep -Seconds 8
        "GATE B0 :: " + (Invoke-Oni client 'simprobe dump b0' 30)
        $j = Get-OniJson client 'simprobe_b0'
        $trap = ($j.step.calls -gt 0 -and $j.step.processed -eq 0)
        "GATE B0 verdict :: trap=$trap step processed/calls=$($j.step.processed)/$($j.step.calls) dt0 processed/calls=$($j.dt0.processed)/$($j.dt0.calls) pendingCallbacksMax=$($j.pendingCallbacksMax)"
        if ($cell -gt 0) { Test-Modify 'G1 b0' $cell -Callback }
        Invoke-Oni client 'synccfg mirror=off' 20 | Out-Null
        Start-Sleep -Seconds 2
        "GATE B0 after mirror=off :: " + (Invoke-Oni client 'simprobe' 20)
    }
    else {
        Invoke-Oni host 'toggle' 20 | Out-Null
        Wait-Status host 'paused=False' 30 | Out-Null
    }

    # --- Phase 1: cell latency per speed, edge on / off, client flush on ---
    foreach ($speed in $Speeds) {
        Invoke-Oni host "speed $($speed - 1)" 20 | Out-Null # index: 0 = 1x, 1 = 2x, 2 = 3x
        Start-Sleep -Seconds 3
        Invoke-Oni host 'synccfg simedge=1' 20 | Out-Null
        Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
        Invoke-Oni host 'netstats reset' 20 | Out-Null
        $edge = Measure-Latency "s${speed}edge"
        Invoke-Oni host 'synccfg simedge=0' 20 | Out-Null
        $null = Measure-Latency "s${speed}timer"
        Invoke-Oni host 'synccfg simedge=1' 20 | Out-Null
        # clientflush=1: pipelined (one 0 s call per frame); clientflush=2: immediate (all missing calls at once)
        foreach ($mode in 1, 2) {
            Invoke-Oni client "synccfg clientflush=$mode" 20 | Out-Null
            Invoke-Oni client 'simprobe reset' 20 | Out-Null
            Invoke-Oni client 'simprobe on' 20 | Out-Null
            $null = Measure-Latency "s${speed}flush$mode"
            "GATE G4 s$speed flush=$mode :: " + (Invoke-Oni client 'simprobe' 20)
        }
        Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
        Check "latency probe matched samples at ${speed}x" ([int](Get-Field $edge 'matched') -gt 20) $edge
        Invoke-Oni host "netstats simedge$speed" 30 | Out-Null
        $n = Get-OniJson host "netstats_simedge$speed"
        $hooks = "edgeTicks=$($n.cellSync.simEdge.edgeTicks) gateClosed=$($n.cellSync.simEdge.gateClosed) splits=$($n.cellSync.simEdge.unreliableSplits) conduitEdge=$($n.conduitEdge.edgeScans)/$($n.conduitEdge.timerScans) logicDigest=$($n.logicTick.digestSends)/$($n.logicTick.digestPasses) wheelSteps/s=$($n.wheelStepsPerSec) ticks/s=$($n.serverTicksPerSec)"
        Check "Sim-Edge cell ticks run on the host at ${speed}x" ($n -and $n.cellSync.simEdge.edgeTicks -gt 0) $hooks
        Check "conduit tick edge runs on the host at ${speed}x (ConduitFlow.Sim200ms patch live)" ($n -and $n.conduitEdge.edgeScans -gt 0) $hooks
        # Slice 3c: with logic tick bundles on, the per-tick digest pass is held on purpose (the bundles carry every tick):
        # then the host's per-tick sender scan must run instead.
        $lb = $n.logicTickBundle
        if ($n -and $n.logicTick.heldByBundle) {
            Check "logic tick bundles scan every host logic tick at ${speed}x (Slice 3c; digest pass held)" ($lb -and $lb.hostActive -and [long]$lb.ticksScanned -gt 0) "ticksScanned=$($lb.ticksScanned) bundles=$($lb.bundles) sends=$($lb.bundleSends) keyframes=$($lb.keyframeSends) entries=$($lb.entriesBundled) bytes=$($lb.bytes) :: $hooks"
        }
        else { Check "logic tick digest passes run on the host at ${speed}x" ($n -and $n.logicTick.digestPasses -gt 0) $hooks }
        $rlc = @($n.cellSync.clients)[0].reliableLatest
        "RL s$speed :: " + (Get-RlLine $n)
        Invoke-Oni client "netstats rlclient$speed" 30 | Out-Null
        $cn = Get-OniJson client "netstats_rlclient$speed"
        "RLCLIENT s$speed :: acksSent=$($cn.cellOrder.acksSent) acksReceivedPackets=$($cn.cellOrder.acksReceived) dup=$($cn.cellOrder.ackDuplicates) newStreams=$($cn.cellOrder.ackNewStreams) staleCells=$($cn.cellOrder.staleCells) stalePackets=$($cn.cellOrder.stalePackets)"
        Check "cell stream acknowledged at ${speed}x (protocol 39 reliable latest)" ($rlc -and $rlc.acked -gt 0 -and $rlc.lossRate -lt 0.05) (Get-RlLine $n)
        Check "ch0 reliable queue depth P95 <= 8 at ${speed}x" ($rlc -and $rlc.ch0DepthP95 -ge 0 -and $rlc.ch0DepthP95 -le 8) (Get-RlLine $n)
        # Slice 3: the event lane (ch3: doors, spawns, logic tick bundles) must not queue up either (-1 = no samples: no ch3 traffic)
        Check "ch3 event lane queue depth P95 <= 8 at ${speed}x" ($rlc -and $rlc.ch3DepthP95 -le 8) (Get-RlLine $n)
        # Slice 3a: the hot-cell set (sources, classes) and the hot lane of the first client (at most 25 % of its cell budget)
        $hotLine = Get-HotLine $n
        "HOT s$speed :: $hotLine"
        $hc = $n.cellSync.hotCells; $hl = @($n.cellSync.clients)[0].hotLane
        Check "hot-cell lane active at ${speed}x (Slice 3a)" ($hc -and $hc.enabled -and $hc.promotions -gt 0 -and $hl.runs -gt 0 -and $hl.updates -gt 0) $hotLine
        $hotCap = [double]$hl.budgetBps * ([double]$n.elapsed * 1.05 + 0.5) + 4000
        Check "hot lane within 25 % of the cell budget at ${speed}x" ($hl -and [double]$hl.bytes -le $hotCap) "bytes=$($hl.bytes) cap=$([Math]::Round($hotCap)) elapsed=$($n.elapsed) :: $hotLine"
        if ($HotAB) {
            # the same pipelined flush with the hot lane off, then on again: viewport latency must not get worse with it on
            Invoke-Oni client 'synccfg clientflush=1' 20 | Out-Null
            foreach ($h in 0, 1) {
                Invoke-Oni host "synccfg hotcell=$h" 20 | Out-Null
                Invoke-Oni host 'netstats reset' 20 | Out-Null
                $null = Measure-Latency "s${speed}hot$h"
                "TRAFFIC s$speed hotcell=$h :: " + (Get-CellTraffic "s${speed}hot$h")
            }
            Invoke-Oni host 'synccfg hotcell=1' 20 | Out-Null
            Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
        }
        if ($MirrorAB) {
            # Slice 4a: the pipelined flush with the client's native mirror off (its own sim steps), then on (B0, the
            # default): viewport latency, the client's 0 s flush cost (G4) and the per-client cell bytes against the budget
            Invoke-Oni client 'synccfg clientflush=1' 20 | Out-Null
            foreach ($m in 0, 1) {
                Invoke-Oni host "synccfg nativemirror=$m" 20 | Out-Null
                Start-Sleep -Seconds 3
                Invoke-Oni client 'simprobe reset' 20 | Out-Null
                Invoke-Oni client 'simprobe on' 20 | Out-Null
                Invoke-Oni host 'netstats reset' 20 | Out-Null
                $null = Measure-Latency "s${speed}mirror$m"
                "GATE G4 s$speed nativemirror=$m :: " + (Invoke-Oni client 'simprobe' 20)
                "TRAFFIC s$speed nativemirror=$m :: " + (Get-CellTraffic "s${speed}mirror$m")
                $tn = Get-OniJson host "netstats_s${speed}mirror$m"
                $tc = @($tn.cellSync.clients)[0]
                if ($tc -and $tn.elapsed -gt 0) {
                    $bps = [math]::Round([double]$tc.estimatedBytes / [double]$tn.elapsed)
                    # Compare the window average against the window's nominal budget ceiling (a brief late-window
                    # governor dip reflects only the final tick, not the average budget over the full window).
                    $nominal = if ($Server -and $speed -ge 3) { 96 * 1024 } elseif ($Server -and $speed -eq 2) { 72 * 1024 } else { 48 * 1024 }
                    $budgetRef = [math]::Max([double]$tc.governedBudgetBps, [double]$nominal)
                    $cap = $budgetRef * 1.05 + 2000
                    Check "per-client cell bandwidth within the budget at ${speed}x (nativemirror=$m)" ($bps -le $cap) "bytes/s=$bps governed=$($tc.governedBudgetBps) nominal=$nominal"
                }
            }
            Invoke-Oni host 'synccfg nativemirror=1' 20 | Out-Null
            Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
        }
        if ($BudgetAB) {
            # flat 48 KiB/s (budgetspeed=0) against the speed-scaled cell budget, both with the pipelined flush
            Invoke-Oni client 'synccfg clientflush=1' 20 | Out-Null
            foreach ($b in 0, 1) {
                Invoke-Oni host "synccfg budgetspeed=$b" 20 | Out-Null
                Invoke-Oni host 'netstats reset' 20 | Out-Null
                $null = Measure-Latency "s${speed}budget$b"
                "TRAFFIC s$speed budgetspeed=$b :: " + (Get-CellTraffic "s${speed}budget$b")
            }
            Invoke-Oni host 'synccfg budgetspeed=1' 20 | Out-Null
            Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
        }
    }

    if ($LossTest) {
        # protocol 39: 10 % of the unreliable cell packets never leave the host; reliable latest resends what is still newest.
        # Chunk resync is held, so only the stream itself can repair; then pause (drain) and compare every cell.
        Invoke-Oni host 'speed 0' 20 | Out-Null
        Invoke-Oni client 'synccfg clientflush=1' 20 | Out-Null
        Invoke-Oni host 'resync hold on' 20 | Out-Null
        Invoke-Oni host 'synccfg rl=1 droppct=10' 20 | Out-Null
        Invoke-Oni host 'netstats reset' 20 | Out-Null
        $null = Measure-Latency 's1loss10'
        Invoke-Oni host 'netstats loss10' 30 | Out-Null
        $n = Get-OniJson host 'netstats_loss10'
        $rlc = @($n.cellSync.clients)[0].reliableLatest
        "RL loss10 :: " + (Get-RlLine $n)
        Check 'injected losses are resent (reliable latest)' ($rlc -and $rlc.lost -gt 0 -and $rlc.resentCells -gt 0 -and $rlc.recoveries -gt 0) (Get-RlLine $n)
        Check 'loss recovery P95 within one RTO' ($rlc -and $rlc.recoveryMsP95 -ge 0 -and $rlc.recoveryMsP95 -le $rlc.rtoMs) (Get-RlLine $n)
        # DedicatedModalGuard blocks direct host Pause under -Server; route pause/unpause through the client so
        # GameSpeedSyncer authorizes it, verify both peers really paused, and allow a 5 s drain before dumping cells.
        $pauseActor = if ($Server) { 'client' } else { 'host' }
        Invoke-Oni $pauseActor 'pause' 20 | Out-Null
        $hp1 = Wait-Status host 'paused=True' 15; $cp1 = Wait-Status client 'paused=True' 15
        Check 'loss test (rl=1): both peers paused before drift dump' ($hp1 -match 'paused=True' -and $cp1 -match 'paused=True') "host=[$hp1] client=[$cp1]"
        Start-Sleep -Seconds 5
        $d1 = Get-Drift 'loss10rl1'
        "DRIFT rl=1 loss=10% :: elementMismatch=$($d1.ElementMismatch) :: $($d1.Line)"
        Invoke-Oni $pauseActor 'unpause' 20 | Out-Null
        Wait-Status host 'paused=False' 15 | Out-Null
        # the control: the same loss without reliable latest (element changes back on reliable ch0, no resends)
        Invoke-Oni host 'synccfg rl=0' 20 | Out-Null
        Start-Sleep -Seconds $ProbeSeconds
        Invoke-Oni $pauseActor 'pause' 20 | Out-Null
        $hp0 = Wait-Status host 'paused=True' 15; $cp0 = Wait-Status client 'paused=True' 15
        Check 'loss test (rl=0): both peers paused before drift dump' ($hp0 -match 'paused=True' -and $cp0 -match 'paused=True') "host=[$hp0] client=[$cp0]"
        Start-Sleep -Seconds 5
        $d0 = Get-Drift 'loss10rl0'
        "DRIFT rl=0 loss=10% :: elementMismatch=$($d0.ElementMismatch) :: $($d0.Line)"
        Invoke-Oni $pauseActor 'unpause' 20 | Out-Null
        Wait-Status host 'paused=False' 15 | Out-Null
        Invoke-Oni host 'synccfg rl=1 droppct=0' 20 | Out-Null
        Invoke-Oni host 'resync hold off' 20 | Out-Null
        # With chunk resync held the client's own physics drifts too (2026-12-18 on 188: 30 element-mismatch chunks with
        # rl=1 and rl=0 alike), so reliable latest is judged against the control: no more drift than without it.
        $ok = $d1.Json -and $d0.Json -and $d1.ElementMismatch -le $d0.ElementMismatch -and [double]$d1.Json.massDriftedPercent -le [double]$d0.Json.massDriftedPercent
        Check 'reliable latest: no more drift after 10 % loss than the rl=0 control (resync held, after the pause drain)' $ok ("rl=1 elementMismatch=$($d1.ElementMismatch) massDrifted=$($d1.Json.massDriftedPercent)% | rl=0 elementMismatch=$($d0.ElementMismatch) massDrifted=$($d0.Json.massDriftedPercent)%")
        Invoke-Oni client 'synccfg clientflush=0' 20 | Out-Null
    }
    if ($SkipExtras) { return }
    # --- route B preview at 1x: client physics frozen (mirror=b0) + the pipelined 0 s flush; G4 and latency there ---
    Invoke-Oni host 'speed 0' 20 | Out-Null
    Invoke-Oni client 'synccfg mirror=b0 clientflush=1' 20 | Out-Null
    Invoke-Oni client 'simprobe reset' 20 | Out-Null
    Invoke-Oni client 'simprobe on' 20 | Out-Null
    $null = Measure-Latency 's1b0flush'
    "GATE G4 b0 s1 :: " + (Invoke-Oni client 'simprobe dump g4b0' 30)
    Invoke-Oni client 'synccfg mirror=off clientflush=0' 20 | Out-Null

    # --- lowmass on vs off: per-client cell traffic over equal windows at 1x (3x fills the cell budget either way) ---
    Invoke-Oni host 'synccfg lowmass=1' 20 | Out-Null
    Invoke-Oni host 'netstats reset' 20 | Out-Null
    Start-Sleep -Seconds $ProbeSeconds
    $on = Get-CellTraffic 'lowmass1'
    Invoke-Oni host 'synccfg lowmass=0' 20 | Out-Null
    Invoke-Oni host 'netstats reset' 20 | Out-Null
    Start-Sleep -Seconds $ProbeSeconds
    $off = Get-CellTraffic 'lowmass0'
    Invoke-Oni host 'synccfg lowmass=1' 20 | Out-Null
    "TRAFFIC lowmass=1 :: $on"
    "TRAFFIC lowmass=0 :: $off"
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
