# Slice 4c (2026-12-19): the reviewer's "8 classes of extreme engineering" on real hardware, host + client on one machine
# (188), as an A/B of synccfg nativemirror=1 against nativemirror=0 (the control). Rigs 1-6 are TestHarness "rig" boxes
# (ONI_Together/DebugTools/RigHarness.cs, RigLayouts.cs): the host carves a sealed Unobtanium box in free sky and builds the
# rig instantly (clients get it through the normal sync paths), both sides look at it. Per rig and mirror value:
#   make (timers held) -> t0 measurement -> rig watch on both, 3x, rig run -> mid measurement after -Seconds/2 -> host
#   queue depth -> timers held, -SettleSeconds -> end measurement (door / droplet counts checked here only).
# Every measurement: pause on both, 2 s for the last packets, "rig dump" on both, "rig compare" on the host (the limits:
# Shared/Sync/RigCompareRules.cs), unpause. Prints "RIG <name> mirror=<n> <phase> :: <metrics>" and per limit PASS/FAIL
# (mirror=1; for mirror=0 only the both-mode limits: host physics and replication) or INFO (mirror=0, the control).
#   1 vacuumfood   vacuum + CO2 chambers with food: host-vacuum/client-not cells 0, refrigeration level and atmosphere
#                  quality equal per item (an item the host warmed while the client's stayed is a SKIP: Slice 4b).
#   2 liquidlock   15-45 g droplet lock between oxygen and hydrogen, 50-700 g trays: element 0 diff, per-cell mass within
#                  max(1 g, 2 %), the gases stay apart (host: both modes; client: mirror).
#   3 doorcompress three airlocks on one 1.5 s timer in a closed water / oxygen / CO2 cavity: cavity mass within 1 %,
#                  equal door open/close counts.
#   4 magmadrip    2000 K magma over an airlock pulsed 0.4 s onto tempshift plates on steel tiles: equal door counts,
#                  droplets (mass 5 %, events max(1, 10 %)), elements 0 diff, plate dT <= 0.5 K (SKIP while the Slice 4b
#                  building temperature stream is absent: the client's plates do not move at all).
#   5 pump         liquid pump in a petroleum-over-water pool into an outlet chamber: pipe elements 0 diff, chambers 1 %.
#   6 boiler       water dripping on 1000 K iron (0.2 s airlock): element mismatch <= 0.1 % of cells, near-phase (3 K)
#                  cells dT <= 0.3 K, host ch0 / ch3 queue depth P95 <= 8 (netstats cellSync reliableLatest).
#   7, 8           -Steps logictick,conduitfreeze: scenario_logic_tick.ps1 / scenario_conduit_freeze.ps1 -NativeMirror N
#                  after the rig session (their own instances); mirror=0 runs are the control (printed, not counted).
# -NativeMirror 1|0|both (default both), -Rigs subset, -Seconds per rig at 3x, -Server, -Save PATH (and -Claim) as in
# scenario_native_mirror.ps1. The test root's path must not contain spaces (the dump paths go into harness commands).
# Only processes of the test root are ever stopped (oni_ctl.ps1); 188's live dedicated server is never touched.
param([string[]]$Rigs = @('vacuumfood', 'liquidlock', 'doorcompress', 'magmadrip', 'pump', 'boiler'), [int]$Seconds = 60,
    [ValidateSet('1', '0', 'both')][string]$NativeMirror = 'both', [switch]$Server, [string]$Save = '', [switch]$Claim,
    [string[]]$AllowErrorPattern = @(), [string[]]$Steps = @('rigs'), [int]$World = -1, [int]$SettleSeconds = 5)
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
# powershell -File passes "-Rigs a,b" as one string "a,b" (no array parsing): split every list parameter on commas
$Rigs = @($Rigs | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
$Steps = @($Steps | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })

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
function Wait-ClientMirror([bool]$Want, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $r = ''
    while ((Get-Date) -lt $deadline) {
        $r = Invoke-Oni client 'nativemirror state' 20
        if ((Get-Field $r 'active') -eq "$Want") { return $r }
        Start-Sleep -Milliseconds 500
    }
    return $r
}
# The space bar's toggle on the host (the client follows); true when both sides report the wanted state.
function Set-Paused([bool]$Want) {
    $s = Invoke-Oni host 'status' 20
    if (($s -match '\bpaused=True') -ne $Want) { Invoke-Oni host 'toggle' 20 | Out-Null }
    $h = Wait-Status host "\bpaused=$Want" 8
    $c = Wait-Status client "\bpaused=$Want" 8
    return ($h -match "\bpaused=$Want") -and ($c -match "\bpaused=$Want")
}
function Get-RectText($Info) { $r = @($Info.rect); return "$($r[0]) $($r[1]) $($r[2]) $($r[3])" }
function Get-DumpPath([string]$Instance, [string]$Tag) { return "$script:OniRoot\$Instance\harness\rigdump_$Tag.json" }

# One measurement: paused dumps on both sides, the host's compare, the checks printed per mode.
function Measure-Rig($Info, [int]$Mirror, [string]$Phase) {
    $name = $Info.name; $tag = "${name}_$Phase"; $rect = Get-RectText $Info
    if (-not (Set-Paused $true)) { "WARN $name $Phase :: the game did not pause on both sides: measured live" }
    Start-Sleep -Seconds 2 # the last cell packets and door events land
    "DUMP $name $Phase host :: " + (Invoke-Oni host "rig dump h_$tag $rect" 30)
    "DUMP $name $Phase client :: " + (Invoke-Oni client "rig dump c_$tag $rect" 30)
    $base = ''
    if ($Phase -ne 't0') { $base = " base=$(Get-DumpPath host "h_${name}_t0"),$(Get-DumpPath client "c_${name}_t0")" }
    $line = Invoke-Oni host "rig compare $(Get-DumpPath host "h_$tag") $(Get-DumpPath client "c_$tag") $tag phase=$Phase$base" 60
    if (-not (Set-Paused $false)) { "WARN $name $Phase :: the game did not unpause on both sides" }
    $cmp = Get-OniJson host "rigcmp_$tag"
    if ($null -eq $cmp) { Check "$name $Phase compare" $false $line; return }
    "RIG $name mirror=$Mirror $Phase :: $($cmp.summary)"
    foreach ($c in @($cmp.checks)) {
        $label = "$name $Phase $($c.Name)"
        if ($c.Skip) { "SKIP $label :: $($c.Detail)" }
        elseif ($Mirror -eq 1 -or $c.Both) { Check $label ([bool]$c.Ok) $c.Detail }
        else { "INFO $label (control) ok=$($c.Ok) :: $($c.Detail)" }
    }
    $notes = @($cmp.result.Notes)
    if ($notes.Count -gt 0) { "NOTES $name $Phase :: $($notes -join ' | ')" }
}

# Host netstats: every client's cell-stream queue depth on LiteNetLib channel 0 and the event lane (channel 3).
function Get-QueueDepth([string]$Name) {
    Invoke-Oni host "netstats q_$Name" 30 | Out-Null
    $n = Get-OniJson host "netstats_q_$Name"
    $out = @()
    if ($n -and $n.cellSync) {
        foreach ($c in @($n.cellSync.clients)) {
            $rl = $c.reliableLatest
            if ($rl) { $out += [pscustomobject]@{ Peer = $c.peer; Ch0 = [int]$rl.ch0DepthP95; Ch3 = [int]$rl.ch3DepthP95; Ch0Max = [int]$rl.ch0DepthMax; Ch3Max = [int]$rl.ch3DepthMax } }
        }
    }
    return , $out
}

# One rig at one mirror value (the host's nativemirror is already set).
function Invoke-Rig([string]$Kind, [int]$Mirror) {
    $name = "${Kind}_m$Mirror"
    Invoke-Oni host 'speed 0' 20 | Out-Null # SetSpeed takes the index: 0 = 1x, 2 = 3x
    $worldArg = if ($World -ge 0) { " world=$World" } else { '' }
    $make = Invoke-Oni host "rig make $Kind as=$name$worldArg" 60
    "MAKE $name :: $make"
    $info = Get-OniJson host "rig_$name"
    if ($null -eq $info -or $make -notmatch '\bbuilt=') { Check "$name made on the host" $false $make; return }
    Check "$name built on the host (every part)" (@($info.failures).Count -eq 0 -and [int]$info.built -eq [int]$info.parts) "built=$($info.built)/$($info.parts) failures=$(@($info.failures) -join '; ')"
    # Open sky is a space zone, where a stepping native sim deletes gases and liquids; rig make set the host's cells to
    # zone 0 (as under a backwall), a client with its own sim (nativemirror=0) needs the same before its camera brings the cells.
    "ZONE $name client :: " + (Invoke-Oni client "rig zone $(Get-RectText $info)" 20)
    foreach ($i in 'host', 'client') {
        Invoke-Oni $i "world $($info.world)" 20 | Out-Null
        Invoke-Oni $i "camera $($info.camera) $($info.cameraSize)" 20 | Out-Null
    }
    Start-Sleep -Seconds 6 # the client gets the cells and buildings, the host stocks the items after 1.5 s
    Measure-Rig $info $Mirror 't0'
    $rect = Get-RectText $info
    foreach ($i in 'host', 'client') {
        "WATCH $name $i :: " + (Invoke-Oni $i "rig watch $rect" 20)
        Invoke-Oni $i 'netstats reset' 20 | Out-Null
    }
    Invoke-Oni host 'speed 2' 20 | Out-Null
    "RUN $name :: " + (Invoke-Oni host "rig run $name" 20)
    $half = [int]($Seconds / 2)
    Start-Sleep -Seconds $half
    Measure-Rig $info $Mirror 'mid'
    Start-Sleep -Seconds ([Math]::Max(1, $Seconds - $half))
    $queue = Get-QueueDepth $name # the run's window, before the hold
    $qText = if ($queue.Count -gt 0) { ($queue | ForEach-Object { "peer=$($_.Peer) ch0 P95=$($_.Ch0) max=$($_.Ch0Max) ch3 P95=$($_.Ch3) max=$($_.Ch3Max)" }) -join ' | ' } else { 'no reliableLatest section (rl off?)' }
    "QUEUE $name :: $qText"
    if ($Kind -eq 'boiler') {
        $sampled = $queue.Count -gt 0 -and @($queue | Where-Object { $_.Ch0 -lt 0 -or $_.Ch3 -lt 0 }).Count -eq 0
        $ok = $sampled -and @($queue | Where-Object { $_.Ch0 -gt 8 -or $_.Ch3 -gt 8 }).Count -eq 0
        if (-not $sampled) { "SKIP $name event-lane (ch3) and ch0 queue depth P95 <= 8 :: not sampled: $qText" }
        elseif ($Mirror -eq 1) { Check "$name event-lane (ch3) and ch0 queue depth P95 <= 8" $ok $qText }
        else { "INFO $name event-lane (ch3) and ch0 queue depth P95 <= 8 (control) ok=$ok :: $qText" }
    }
    "HOLD $name :: " + (Invoke-Oni host "rig hold $name" 20)
    Start-Sleep -Seconds $SettleSeconds # doors finish their moves, the last droplets land
    Measure-Rig $info $Mirror 'end'
    Invoke-Oni host 'speed 0' 20 | Out-Null
    "WATCH $name end host :: " + (Invoke-Oni host 'rig watch' 20)
    "WATCH $name end client :: " + (Invoke-Oni client 'rig watch' 20)
    foreach ($i in 'host', 'client') { Invoke-Oni $i 'rig watch off' 20 | Out-Null }
}

# 7 / 8: an existing scenario with -NativeMirror N (its own instances, log check and artifacts), in this process.
function Invoke-Step([string]$Step, [string]$Script, [int]$Mirror) {
    "STEP $Step mirror=$Mirror :: $Script -NativeMirror $Mirror"
    $global:LASTEXITCODE = 0
    $params = @{ NativeMirror = $Mirror; AllowErrorPattern = $AllowErrorPattern }
    if ($Server) { $params.Server = $true }
    $result = 'no RESULT line'
    & "$PSScriptRoot\$Script" @params | ForEach-Object { $_; if ("$_" -match '^RESULT failures=') { $result = "$_" } }
    $code = $LASTEXITCODE
    $ok = $code -eq 0 -and $result -match '^RESULT failures=0 aborted=False'
    if ($Mirror -eq 1) { Check "step $Step nativemirror=1" $ok "exit=$code $result" }
    else { "INFO step $Step nativemirror=0 (control) ok=$ok :: exit=$code $result" }
}

$mirrors = @(switch ($NativeMirror) { '1' { 1 } '0' { 0 } default { 1; 0 } })
"MODE rigs=$($Rigs -join ',') seconds=${Seconds} settle=${SettleSeconds}s mirror=$NativeMirror ($($mirrors -join ',')) server=$Server save=$Save claim=$Claim world=$World steps=$($Steps -join ',')"
$aborted = $false
if ($Steps -contains 'rigs') {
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
        if ((Invoke-Oni host 'status' 20) -match '\bpaused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
        Invoke-Oni host 'speed 0' 20 | Out-Null
        Start-Sleep -Seconds 4
        foreach ($m in $mirrors) {
            "SYNCCFG host nativemirror=$m :: " + (Invoke-Oni host "synccfg nativemirror=$m" 20)
            $r = Wait-ClientMirror ($m -eq 1) 15
            Check "host nativemirror=$m reaches the client" ((Get-Field $r 'active') -eq "$($m -eq 1)") $r
            foreach ($kind in $Rigs) { Invoke-Rig $kind $m }
        }
        if ($mirrors -notcontains 1 -or $mirrors[-1] -ne 1) { "SYNCCFG host back to nativemirror=1 :: " + (Invoke-Oni host 'synccfg nativemirror=1' 20) }
        "RIGS host :: " + (Invoke-Oni host 'rig list' 20)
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
        $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-extreme'
        New-Item -ItemType Directory -Force $run | Out-Null
        foreach ($instance in 'host', 'client') {
            Copy-Item "$script:OniRoot\$instance\harness" "$run\$instance-harness" -Recurse -ErrorAction SilentlyContinue
            Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$instance-Player.log" -ErrorAction SilentlyContinue
        }
        "ARTIFACTS $run"
        Assert-OniLogClean
        "RIGS RESULT failures=$script:Failures aborted=$aborted"
    }
}
if (-not $aborted) {
    foreach ($step in @('logictick', 'conduitfreeze')) {
        if ($Steps -notcontains $step) { continue }
        $file = if ($step -eq 'logictick') { 'scenario_logic_tick.ps1' } else { 'scenario_conduit_freeze.ps1' }
        foreach ($m in $mirrors) { Invoke-Step $step $file $m }
    }
}
"RESULT failures=$script:Failures aborted=$aborted"
if ($aborted -or $script:Failures -gt 0) { exit 1 }
