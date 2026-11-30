# M2 exit criterion: a dedicated server runs for -Hours (default 2; built to run 24) while clients join and leave on a
# schedule, and nothing is lost. The server (ONI_TOGETHER_SERVER=1) loads a copy of the warehouse save (or -Save, or
# -Universe: a new shared universe whose clients claim a home at their first join) and runs at speed 3. Each client of
# -Clients is online -OnlineMinutes, then offline -OfflineMinutes, staggered so the sessions overlap; every
# -HardLeaveEvery-th leave of a client kills the process instead of "quit" (0 = never). Online clients send a small
# command burst (dig + cancel near their pod) every -ActivityMinutes.
# Every -SampleMinutes, from the server and every online client: status, netstats (traffic, RTT, loss, frame time; reset
# each sample), command counters, process memory / handles / threads / CPU; server: player registry and printing pods.
# Every -DiffMinutes (paused, cell resync on hold): clocks, cells + celldiff drift, census, entities + entdiff, printing
# pods, host against every online client. Every -AutosaveMinutes the server saves (harness "save", timed).
# CSV time series in the run folder: samples.csv (one row per instance and sample), diffs.csv, events.csv (joins,
# leaves, saves, stops); summary.txt with the trends (memory and handles per hour, frame time, drift, lost items and
# commands, join times, [ERROR] lines). Stops early on a crash (a process that vanished), an [ERROR] line in any
# Player.log, an unresponsive server, low disk (-MinFreeDiskGB) or commit; keeps every log, harness folder (per client
# session) and save. Ends with a save, reload and one rejoin (-SkipFinalReload), and restores mods.json, the screen
# prefs and warehouse.sav. Console output also goes to console.log in the run folder (SSH may drop during 24 hours).
param([double]$Hours = 2, [string]$Clients = 'client,client2', [switch]$Universe, [int]$Seed = 424244, [ValidateRange(4, 6)][int]$Homes = 6,
    [string]$Save = '', [int]$OnlineMinutes = 25, [int]$OfflineMinutes = 5, [int]$HardLeaveEvery = 0,
    [int]$SampleMinutes = 10, [int]$DiffMinutes = 30, [int]$AutosaveMinutes = 30, [int]$ActivityMinutes = 5, [int]$Speed = 2,
    [string]$Window = '1024x576', [int]$MinCommitGB = 7, [int]$MinFreeDiskGB = 3, [int]$MaxJoinFailures = 3,
    [switch]$KeepDumps, [switch]$SkipFinalReload, [int]$WorldGenTimeoutSec = 1800, [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
. "$PSScriptRoot\oni_multi.ps1"
$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
$clientList = @($Clients -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($clientList.Count -lt 1) { '-Clients: at least one instance'; exit 2 }
$all = @('host') + $clientList
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-soak'
New-Item -ItemType Directory -Force $run, "$run\sessions", "$run\saves" | Out-Null
try { Start-Transcript -Path "$run\console.log" -Append | Out-Null; $transcript = $true } catch { $transcript = $false }
$t0 = Get-Date
$script:StopReason = ''
$script:Sample = 0; $script:Checkpoint = 0
$script:State = @{}   # client -> @{ Online; Session; NextJoin; LeaveAt; NextActivity; Cells; Leaves; Claimed; Joined }
$script:Cmd = @{ sent = 0; accepted = 0; partial = 0; rejected = 0; abandoned = 0; timedOut = 0; lost = 0; dropped = 0; pending = 0; unsettled = 0; sessions = 0 }
$script:Stats = @{ JoinFail = 0; Joins = @(); Saves = @(); SaveFail = 0; Divergent = @(); ClockBad = @(); ImmigrationBad = @(); Players = @() }
function Get-Minutes { return [Math]::Round(((Get-Date) - $t0).TotalMinutes, 2) }
function Add-Event([string]$Instance, [string]$What, $Seconds, [string]$Detail) {
    Add-OniCsvRow "$run\events.csv" ([ordered]@{ utc = (Get-Date).ToUniversalTime().ToString('s'); minute = (Get-Minutes); instance = $Instance; event = $What; seconds = $Seconds; detail = $Detail })
    "EVENT +{0:N1}min {1} {2} {3}" -f (Get-Minutes), $Instance, $What, $Detail
}
function Stop-Soak([string]$Why) { if ($script:StopReason -eq '') { $script:StopReason = $Why; "STOP $Why" } }
function Get-Online { return @($clientList | Where-Object { $script:State[$_].Online }) }
# Copies a client's harness folder and Player.log into sessions\<client>-<n> (before the next launch clears / rewrites them).
function Save-Session([string]$Client) {
    $n = $script:State[$Client].Session
    $dest = "$run\sessions\$Client-$n"
    New-Item -ItemType Directory -Force $dest | Out-Null
    Copy-Item "$script:OniRoot\$Client\harness\*" $dest -Recurse -ErrorAction SilentlyContinue
    Copy-Item "$script:OniRoot\$Client\Player.log" "$dest\Player.log" -ErrorAction SilentlyContinue
}
# Waits until the client's command pipeline has nothing pending, then adds the session's counters to the totals.
function Close-CommandSession([string]$Client, [string]$Tag) {
    $deadline = (Get-Date).AddSeconds(30); $s = ''
    do { $s = Invoke-Oni $Client 'commands' 20; if ((Get-Field $s 'pending') -eq '0') { break }; Start-Sleep -Seconds 1 } while ((Get-Date) -lt $deadline)
    Invoke-Oni $Client "commands $Tag" 20 | Out-Null
    $j = (Get-OniJson $Client "commands_$Tag").pipeline
    if ($null -eq $j) { "  commands of $Client unreadable"; $script:Cmd.unsettled++; return }
    foreach ($k in 'sent', 'accepted', 'partial', 'rejected', 'abandoned', 'timedOut', 'lost', 'dropped', 'pending') { $script:Cmd[$k] += [int]$j.$k }
    if ([int]$j.sent -ne ([int]$j.accepted + [int]$j.partial + [int]$j.rejected + [int]$j.abandoned)) { $script:Cmd.unsettled++ }
    $script:Cmd.sessions++
    "  COMMANDS {0}: sent={1} accepted={2} partial={3} rejected={4} abandoned={5} timedOut={6} lost={7} dropped={8} pending={9}" -f $Client, $j.sent, $j.accepted, $j.partial, $j.rejected, $j.abandoned, $j.timedOut, $j.lost, $j.dropped, $j.pending
}
# Solid, empty, diggable cells near the pod the client looks after (its home with -Universe), for the command bursts.
$script:Layers = 'Building', 'FoundationTile', 'ReplacementTile', 'DigPlacer', 'Wire', 'LiquidConduit', 'GasConduit', 'LogicWire',
    'Backwall', 'Plants', 'MopPlacer', 'WireTile', 'LiquidConduitTile', 'GasConduitTile', 'LogicWireTile'
function Find-ActivityCells([string]$Client, [int]$HomeWorld) {
    $w = Get-Worlds $Client "a$Client"
    $entry = if ($HomeWorld -ge 0) { Get-World $w.List $HomeWorld } else { @($w.List | Where-Object { $_.pods -gt 0 }) | Select-Object -First 1 }
    if ($null -eq $entry -or @($entry.podCells).Count -eq 0) { return @() }
    Invoke-Oni $Client "dumpc a$Client $(@($entry.podCells)[0]) 10" 60 | Out-Null
    $d = Get-OniJson $Client "dump_a$Client"
    if ($null -eq $d) { return @() }
    return @(@($d.cells) | Where-Object {
            $c = $_; $_.solid -and $_.el -notmatch 'Unobtanium|Neutronium' -and @($script:Layers | Where-Object { $c.PSObject.Properties.Name -contains $_ -and $c.$_ }).Count -eq 0
        } | Select-Object -First 2 | ForEach-Object { [int]$_.cell })
}
function Send-Activity([string]$Client) {
    $cells = @($script:State[$Client].Cells)
    if ($cells.Count -eq 0) { return }
    $lines = @($cells | ForEach-Object { "dig $_"; "cancel $_" })
    [IO.File]::AppendAllText("$script:OniRoot\$Client\harness\commands.txt", (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding($false)))
}
function Join-Client([string]$Client) {
    $st = $script:State[$Client]
    $st.Session++
    $launchEnv = if ($Universe -and -not $st.Claimed) { @{ ONI_TOGETHER_AUTO_CLAIM = 'first' } } else { @{} }
    Start-OniClient $Client $launchEnv 600 $MinCommitGB
    $j = $script:LastClient
    if (-not $j.Ok) {
        $script:Stats.JoinFail++
        Add-Event $Client 'join-failed' ([Math]::Round($j.Seconds)) $j.Why
        Stop-OniInstance $Client -Hard | Out-Null
        Save-Session $Client
        $st.NextJoin = (Get-Date).AddMinutes($OfflineMinutes)
        if ($script:Stats.JoinFail -ge $MaxJoinFailures) { Stop-Soak "$($script:Stats.JoinFail) failed joins" }
        return
    }
    Invoke-Oni $Client 'dialogs close' 20 | Out-Null
    $homeWorld = -1
    if ($Universe) {
        $cl = Wait-Claims $Client "j$($st.Session)" { param($x) $x.phase -eq 'HasHome' } 120
        $homeWorld = if ($cl.Ok) { [int]$cl.Json.home } else { -1 }
        if (-not $st.Claimed) { Check "$Client claimed a home at its first join" $cl.Ok ("phase={0} home={1}" -f $cl.Json.phase, $cl.Json.home) }
        elseif ($homeWorld -ne $st.Home) { Check "$Client kept its home across sessions" $false "home=$homeWorld before=$($st.Home)" }
        $st.Claimed = $true; if ($st.Home -lt 0) { $st.Home = $homeWorld }
    }
    if (@($st.Cells).Count -eq 0) { $st.Cells = @(Find-ActivityCells $Client $homeWorld) }
    $st.Online = $true; $st.Joined = $true
    $st.LeaveAt = (Get-Date).AddMinutes($OnlineMinutes)
    $st.NextActivity = (Get-Date).AddMinutes([Math]::Max(1, $ActivityMinutes))
    $script:Stats.Joins += $j.Seconds
    Add-Event $Client 'join' ([Math]::Round($j.Seconds)) ("session {0} activityCells={1}" -f $st.Session, (@($st.Cells) -join ','))
}
function Leave-Client([string]$Client, [switch]$Final) {
    $st = $script:State[$Client]
    $st.Leaves++
    Close-CommandSession $Client "leave$($st.Session)"
    $hard = (-not $Final) -and $HardLeaveEvery -gt 0 -and ($st.Leaves % $HardLeaveEvery) -eq 0
    $how = Stop-OniInstance $Client -Hard:$hard
    $st.Online = $false
    $st.NextJoin = (Get-Date).AddMinutes($OfflineMinutes)
    Save-Session $Client
    Add-Event $Client $(if ($hard) { 'kill' } else { 'leave' }) '' ("session {0}: {1}" -f $st.Session, (@($how) -join ' '))
}
function Invoke-Sample {
    $script:Sample++; $n = $script:Sample
    $m = Get-OniMemory
    $hostStatus = Invoke-Oni host 'status' 20
    if ($hostStatus -like 'TIMEOUT*') { Start-Sleep -Seconds 10; $hostStatus = Invoke-Oni host 'status' 30 }
    if ($hostStatus -like 'TIMEOUT*') { Stop-Soak 'server harness unresponsive'; return }
    $universeLine = Invoke-Oni host 'universe' 20
    $players = [int](Get-Field $universeLine 'players')
    $script:Stats.Players += [pscustomobject]@{ Minute = (Get-Minutes); Players = $players; AllJoined = (@($clientList | Where-Object { -not $script:State[$_].Joined }).Count -eq 0) }
    Invoke-Oni host "immigration s$n" 20 | Out-Null
    $imm = Get-OniJson host "immigration_s$n"
    $immText = if ($null -ne $imm -and $null -ne $imm.worlds) { (@($imm.worlds) | ForEach-Object { "w{0}:{1}/{2}" -f $_.world, $_.spawnIdx, [Math]::Round([double]$_.time) }) -join ' ' } else { '' }
    $line = @()
    foreach ($i in @('host') + @(Get-Online)) {
        $s = if ($i -eq 'host') { $hostStatus } else { Invoke-Oni $i 'status' 20 }
        Invoke-Oni $i "netstats s$n reset" 30 | Out-Null
        $ns = Get-OniJson $i "netstats_s$n"
        Invoke-Oni $i "commands s$n" 20 | Out-Null
        $cj = (Get-OniJson $i "commands_s$n").pipeline
        $p = Get-OniProcStats $i
        $f = if ($null -ne $ns) { $ns.frameMs } else { $null }
        $link = if ($null -ne $ns) { @($ns.links) | Select-Object -First 1 } else { $null }
        $w = $script:OniLogWatch[$i]
        $row = [ordered]@{ utc = (Get-Date).ToUniversalTime().ToString('s'); minute = (Get-Minutes); sample = $n; instance = $i
            session = $(if ($i -eq 'host') { 1 } else { $script:State[$i].Session }); gameTime = (Get-Field $s 'time'); cycle = (Get-Field $s 'cycle')
            speed = (Get-Field $s 'speed'); paused = (Get-Field $s 'paused'); players = (Get-Field $s 'players'); ids = (Get-Field $s 'ids')
            wsMB = $p.WsMB; privateMB = $p.PrivateMB; handles = $p.Handles; threads = $p.Threads; cpuSec = $p.CpuSec
            fps = $(if ($null -ne $f -and $f.count -gt 0) { [Math]::Round($f.count / [Math]::Max(1.0, [double]$ns.elapsed), 1) } else { '' })
            frameP50 = $f.p50; frameP95 = $f.p95; frameP99 = $f.p99; frameMax = $f.max
            sentBps = $ns.sent.bytesPerSec; recvBps = $ns.received.bytesPerSec; rttMs = $link.rttMs; lossPct = $link.lossPct; netErrors = $ns.errors
            cmdSent = $cj.sent; cmdAccepted = $cj.accepted; cmdRejected = $cj.rejected; cmdTimedOut = $cj.timedOut; cmdLost = $cj.lost; cmdDropped = $cj.dropped; cmdPending = $cj.pending
            hostApplied = $cj.applied; hostDuplicates = $cj.duplicates; hostLostSeq = $cj.lostSequences; hostQueued = $cj.queued
            knownPlayers = $(if ($i -eq 'host') { $players } else { '' }); immigration = $(if ($i -eq 'host') { $immText } else { '' })
            logErrors = $(if ($null -ne $w) { $w.Errors } else { '' }); availMB = $m.AvailMB; commitFreeMB = $m.CommitFreeMB; diskFreeGB = $m.DiskFreeGB }
        Add-OniCsvRow "$run\samples.csv" $row
        $line += "{0} t={1} fps={2} p95={3}ms priv={4}MB h={5} cmd={6}/{7}" -f $i, $row.gameTime, $row.fps, $row.frameP95, $row.privateMB, $row.handles, $row.cmdSent, $row.cmdLost
    }
    "SAMPLE {0} +{1:N0}min avail={2}MB commitFree={3}MB players={4} | {5}" -f $n, (Get-Minutes), $m.AvailMB, $m.CommitFreeMB, $players, ($line -join ' | ')
}
function Invoke-Checkpoint {
    $online = @(Get-Online)
    if ($online.Count -eq 0) { return }
    $script:Checkpoint++; $n = $script:Checkpoint
    Invoke-Oni host 'resync hold on' 20 | Out-Null
    Invoke-Oni host 'pause' 20 | Out-Null
    Start-Sleep -Seconds 5
    $times = @{}; foreach ($i in @('host') + $online) { $times[$i] = [double](Get-Field (Invoke-Oni $i 'status' 20) 'time') }
    foreach ($i in @('host') + $online) { Invoke-Oni $i "census c$n" 30 | Out-Null; Invoke-Oni $i "immigration k$n" 20 | Out-Null }
    $cells = Invoke-CellDiffAll 'host' $online "$n"
    $ents = @(Invoke-EntDiffAll 'host' $online "$n")
    Invoke-Oni host 'unpause' 20 | Out-Null
    Invoke-Oni host 'resync hold off' 20 | Out-Null
    $himm = Get-OniJson host "immigration_k$n"
    foreach ($c in $online) {
        $e = @($ents | Where-Object { $_.B -eq $c }) | Select-Object -First 1
        $cd = $cells[$c].Json
        $cen = Compare-CensusPair host $c "$n"
        $cimm = Get-OniJson $c "immigration_k$n"
        $immDiffs = @(foreach ($hw in @($himm.worlds)) {
                $cw = @($cimm.worlds | Where-Object { $_.world -eq $hw.world }) | Select-Object -First 1
                if ($null -eq $cw) { "w$($hw.world) missing" }
                elseif ([int]$cw.spawnIdx -ne [int]$hw.spawnIdx -or [bool]$cw.available -ne [bool]$hw.available -or [Math]::Abs([double]$cw.time - [double]$hw.time) -gt 2) { "w{0} host={1}/{2}/{3:N0} {4}={5}/{6}/{7:N0}" -f $hw.world, $hw.spawnIdx, $hw.available, [double]$hw.time, $c, $cw.spawnIdx, $cw.available, [double]$cw.time }
            })
        $delta = [Math]::Abs($times[$c] - $times['host'])
        Add-OniCsvRow "$run\diffs.csv" ([ordered]@{ utc = (Get-Date).ToUniversalTime().ToString('s'); minute = (Get-Minutes); checkpoint = $n; client = $c; session = $script:State[$c].Session
                hostTime = $times['host']; clientTime = $times[$c]; clockDelta = [Math]::Round($delta, 2)
                drifted = $cd.driftedPercent; elementPct = $cd.elementMismatchPercent; solidPct = $cd.solidMismatchPercent; massDriftPct = $cd.massDriftedPercent; tempDriftPct = $cd.temperatureDriftedPercent
                divergent = $e.Divergent; inFlight = $e.InFlight; internal = $e.Internal; matched = $e.Matched
                censusHost = $cen.RefIds; censusClient = $cen.OtherIds; censusDiffs = (($cen.Diffs | Select-Object -First 6) -join '; '); immigrationDiffs = ($immDiffs -join '; ') })
        if ($e.Divergent -ne 0) { $script:Stats.Divergent += "cp$n $c divergent=$($e.Divergent)"; $e.Lines | ForEach-Object { "    $_" } }
        if ($delta -ge 1.0) { $script:Stats.ClockBad += "cp$n $c delta=$([Math]::Round($delta, 2))" }
        if ($immDiffs.Count -gt 0) { $script:Stats.ImmigrationBad += "cp$n $c " + ($immDiffs -join '; ') }
        "CHECKPOINT {0} {1}: clock d={2:N2}s drifted={3}% divergent={4} internal={5} census {6}/{7} immigrationDiffs={8}" -f $n, $c, $delta, $cd.driftedPercent, $e.Divergent, $e.Internal, $cen.RefIds, $cen.OtherIds, $immDiffs.Count
    }
    if (-not $KeepDumps -and $script:Stats.Divergent.Count -eq 0) {
        foreach ($i in @('host') + $online) { Remove-Item "$script:OniRoot\$i\harness\entities_e$n.json", "$script:OniRoot\$i\harness\cells_k$n.json" -Force -ErrorAction SilentlyContinue }
    }
}
function Invoke-Autosave {
    $t = Get-Date
    $s = Invoke-Oni host 'save' 300
    $sec = ((Get-Date) - $t).TotalSeconds
    $ok = $s -match '=> saved '
    if ($ok) { $script:Stats.Saves += $sec } else { $script:Stats.SaveFail++ }
    Add-Event host $(if ($ok) { 'autosave' } else { 'autosave-failed' }) ([Math]::Round($sec, 1)) ($s -replace '^.*=> ', '')
    if ($ok -and (Test-Path $savePath)) {
        Copy-Item $savePath ("$run\saves\autosave-{0:D3}.sav" -f ($script:Stats.Saves.Count))
        # Keep the first and the last six copies.
        @(Get-ChildItem "$run\saves\autosave-*.sav" | Sort-Object Name) | Select-Object -Skip 1 | Select-Object -SkipLast 6 | Remove-Item -Force -ErrorAction SilentlyContinue
    }
}

"MODE hours=$Hours clients=$($clientList -join ',') universe=$Universe online=${OnlineMinutes}m offline=${OfflineMinutes}m hardLeaveEvery=$HardLeaveEvery sample=${SampleMinutes}m diff=${DiffMinutes}m autosave=${AutosaveMinutes}m activity=${ActivityMinutes}m run=$run"
$aborted = $false; $prefsSaved = $false; $hostUp = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
$warehouse = "$saveFiles\warehouse\warehouse.sav"
$colony = if ($Universe) { 'OTSoakUniverse' } else { 'OTSoak' }
$savePath = ''
Set-OniInstances $all
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
foreach ($i in $all) { Clear-OniHarness $i }
if (Test-Path $warehouse) { Copy-Item $warehouse "$run\warehouse.sav.before" }
Get-ChildItem $saveFiles -Directory -Filter "$colony*" -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item $_.FullName -Recurse -Force }
if ($Window -match '^(\d+)x(\d+)$') {
    & "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save | Select-Object -First 1
    $prefsSaved = $true
    & "$script:OniRoot\scripts\screen_prefs.ps1" -Mode set -Width ([int]$Matches[1]) -Height ([int]$Matches[2]) -FullScreen 0 | Select-Object -First 1
}
try {
    # --- server ---------------------------------------------------------------------------------------------------
    Assert-OniMemory host $MinCommitGB
    if ($Universe) {
        $cluster = if ($Homes -eq 6) { '' } else { "|clusters/OniTogetherSharedUniverseH$Homes" }
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$colony$cluster" }
        Start-OniInstance host -Server
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
        $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
        if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed: $hosting" }
        $savePath = if ($hosting -match 'save=(.+?\.sav)') { $Matches[1] } else { '' }
    } else {
        $source = if ($Save -ne '') { $Save } else { $warehouse }
        if (-not (Test-Path $source)) { throw "no save $source" }
        New-Item -ItemType Directory -Force "$saveFiles\$colony" | Out-Null
        $savePath = "$saveFiles\$colony\$colony.sav"
        Copy-Item $source $savePath -Force
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" }
        Start-OniInstance host -Server
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
        $r = Wait-Status host 'inSession=True.*inGame=True' 600
        if (-not $r.Ok) { throw "server did not load $savePath" }
    }
    $hostUp = $true
    Add-Event host 'hosting' ([Math]::Round(((Get-Date) - $t0).TotalSeconds)) $savePath
    "SPEED " + (Invoke-Oni host "speed $Speed" 20)
    # --- schedule ---------------------------------------------------------------------------------------------------
    $start = Get-Date
    $end = $start.AddHours($Hours)
    $period = $OnlineMinutes + $OfflineMinutes
    for ($k = 0; $k -lt $clientList.Count; $k++) {
        $script:State[$clientList[$k]] = @{ Online = $false; Session = 0; NextJoin = $start.AddMinutes($k * $period / $clientList.Count); LeaveAt = $null
            NextActivity = $null; Cells = @(); Leaves = 0; Claimed = $false; Joined = $false; Home = -1 }
    }
    $nextSample = $start; $nextDiff = $start.AddMinutes([Math]::Min($DiffMinutes, $OnlineMinutes / 2)); $nextSave = $start.AddMinutes($AutosaveMinutes)
    "SCHEDULE until {0:HH:mm} ({1} h); first joins: {2}" -f $end, $Hours, (($clientList | ForEach-Object { "{0}@{1:HH:mm}" -f $_, $script:State[$_].NextJoin }) -join ' ')
    while ((Get-Date) -lt $end -and $script:StopReason -eq '') {
        foreach ($c in $clientList) {
            $st = $script:State[$c]
            if ($script:StopReason -ne '') { break }
            if (-not $st.Online -and (Get-Date) -ge $st.NextJoin -and (Get-Date).AddMinutes(3) -lt $end) { Join-Client $c }
            elseif ($st.Online -and (Get-Date) -ge $st.LeaveAt) { Leave-Client $c }
            elseif ($st.Online -and $ActivityMinutes -gt 0 -and (Get-Date) -ge $st.NextActivity) { Send-Activity $c; $st.NextActivity = (Get-Date).AddMinutes($ActivityMinutes) }
        }
        # Crash: a process that should run is gone. [ERROR]: ONI shows it as a crash screen.
        if ($null -eq (Get-OniProc host)) { Stop-Soak 'the server process is gone (crash)' }
        foreach ($c in Get-Online) { if ($null -eq (Get-OniProc $c)) { Stop-Soak "$c process is gone (crash)"; $script:State[$c].Online = $false } }
        foreach ($i in $all) {
            $before = if ($null -ne $script:OniLogWatch[$i]) { $script:OniLogWatch[$i].Errors } else { 0 }
            Update-OniLogWatch $i
            if ($null -ne $script:OniLogWatch[$i] -and $script:OniLogWatch[$i].Errors -gt $before) { Stop-Soak "[ERROR] in the $i Player.log" }
        }
        $m = Get-OniMemory
        if ($m.DiskFreeGB -lt $MinFreeDiskGB) { Stop-Soak "disk free $($m.DiskFreeGB) GB < $MinFreeDiskGB GB" }
        if ($m.CommitFreeMB -lt 1024) { Stop-Soak "commit headroom $($m.CommitFreeMB) MB" }
        if ($script:StopReason -ne '') { break }
        if ((Get-Date) -ge $nextSample) { Invoke-Sample; $nextSample = $nextSample.AddMinutes($SampleMinutes) }
        if ((Get-Date) -ge $nextDiff -and @(Get-Online).Count -gt 0) { Invoke-Checkpoint; $nextDiff = (Get-Date).AddMinutes($DiffMinutes) }
        if ($AutosaveMinutes -gt 0 -and (Get-Date) -ge $nextSave) { Invoke-Autosave; $nextSave = $nextSave.AddMinutes($AutosaveMinutes) }
        Start-Sleep -Seconds 10
    }
    if ($script:StopReason -ne '') {
        Add-Event 'all' 'stop' '' $script:StopReason
        Invoke-Sample
    } else {
        # --- the end: last sample and checkpoint, everyone leaves cleanly, then save + reload + one rejoin -----------
        Invoke-Sample
        Invoke-Checkpoint
        foreach ($c in Get-Online) { Leave-Client $c -Final }
        Invoke-Autosave
        if (-not $SkipFinalReload) {
            $before = Get-NetIds (Get-Dupes host 'final')
            Invoke-Oni host 'census cfinal' 30 | Out-Null
            "QUIT host " + (Stop-OniInstance host)
            Clear-OniHarness host
            Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" }
            Start-OniInstance host -Server
            if (-not (Wait-OniReady host 90)) { throw 'host harness not ready for the final reload' }
            $r = Wait-Status host 'inSession=True.*inGame=True' 600
            Add-Event host 'reload' ([Math]::Round($r.Seconds)) "ok=$($r.Ok)"
            if (-not $r.Ok) { throw 'the server did not reload its last save' }
            $c = $clientList[0]
            $script:State[$c].Session++
            Start-OniClient $c @{} 600 $MinCommitGB
            if (-not $script:LastClient.Ok) { throw $script:LastClient.Why }
            Invoke-Oni $c 'dialogs close' 20 | Out-Null
            $after = Get-NetIds (Get-Dupes host 'reload')
            Check 'final reload: the same duplicants' ($after -eq $before) ("before={0} after={1}" -f @($before -split ',').Count, @($after -split ',').Count)
            Invoke-Oni host 'pause' 20 | Out-Null
            Start-Sleep -Seconds 8
            foreach ($e in (Invoke-EntDiffAll 'host' @($c) 'reload')) { "  " + $e.Summary; Check "final reload: per-entity diff 0 host-$c" ($e.Divergent -eq 0) "divergent=$($e.Divergent)" }
            $script:State[$c].Online = $true
        }
    }
}
catch {
    $aborted = $true
    Stop-Soak "aborted: $($_.Exception.Message)"
    Stop-OniTest $_.Exception.Message
}
finally {
    foreach ($c in $clientList) { if ($null -ne (Get-OniProc $c)) { Stop-OniInstance $c | Out-Null }; if ($script:State.ContainsKey($c) -and $script:State[$c].Session -gt 0) { Save-Session $c } }
    if ($null -ne (Get-OniProc host)) { Stop-OniInstance host | Out-Null }
    Stop-OniProcesses
    if ($savePath -ne '' -and (Test-Path $savePath)) { Copy-Item $savePath "$run\saves\last.sav" -ErrorAction SilentlyContinue }
    Copy-Item "$script:OniRoot\host\harness" "$run\host-harness" -Recurse -ErrorAction SilentlyContinue
    Copy-Item "$script:OniRoot\host\Player.log" "$run\host-Player.log" -ErrorAction SilentlyContinue
    & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    if ($prefsSaved) { & "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore | Select-Object -First 1 }
    if (Test-Path "$run\warehouse.sav.before") {
        if ((Get-FileHash $warehouse).Hash -ne (Get-FileHash "$run\warehouse.sav.before").Hash) { Copy-Item "$run\warehouse.sav.before" $warehouse -Force }
        "warehouse.sav restored identical=" + ((Get-FileHash $warehouse).Hash -eq (Get-FileHash "$run\warehouse.sav.before").Hash)
    }
    Get-ChildItem $saveFiles -Directory -Filter "$colony*" -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item $_.FullName -Recurse -Force }
    foreach ($i in $all) { Remove-Item "$script:OniRoot\$i\env.txt" -Force -ErrorAction SilentlyContinue }
    # --- summary: trends from the CSV files ----------------------------------------------------------------------
    function Get-Slope($Xs, $Ys) {
        $n = @($Xs).Count; if ($n -lt 3) { return $null }
        $mx = ($Xs | Measure-Object -Average).Average; $my = ($Ys | Measure-Object -Average).Average
        $num = 0.0; $den = 0.0
        for ($k = 0; $k -lt $n; $k++) { $num += ($Xs[$k] - $mx) * ($Ys[$k] - $my); $den += ($Xs[$k] - $mx) * ($Xs[$k] - $mx) }
        if ($den -le 0) { return $null }; return $num / $den
    }
    function Get-Num($Rows, [string]$Field) { return @($Rows | Where-Object { $_.$Field -ne '' } | ForEach-Object { [double]$_.$Field }) }
    $sum = @("SOAK planned {0} h, ran {1:N2} h, stop='{2}', samples={3}, checkpoints={4}" -f $Hours, ((Get-Date) - $t0).TotalHours, $script:StopReason, $script:Sample, $script:Checkpoint)
    $samples = if (Test-Path "$run\samples.csv") { @(Import-Csv "$run\samples.csv") } else { @() }
    $hostRows = @($samples | Where-Object { $_.instance -eq 'host' -and $_.privateMB -ne '' })
    $trend = @($hostRows | Where-Object { [double]$_.minute -ge 30 }); if ($trend.Count -lt 3) { $trend = $hostRows }
    if ($hostRows.Count -gt 0) {
        $hrs = @($trend | ForEach-Object { [double]$_.minute / 60 })
        $sum += "MEMORY server private MB first={0} last={1} max={2}; slope {3:N0} MB/h (after the first 30 min); working set slope {4:N0} MB/h; handles first={5} last={6} slope {7:N0}/h" -f $hostRows[0].privateMB, $hostRows[-1].privateMB, ((Get-Num $hostRows 'privateMB') | Measure-Object -Maximum).Maximum, (Get-Slope $hrs (Get-Num $trend 'privateMB')), (Get-Slope $hrs (Get-Num $trend 'wsMB')), $hostRows[0].handles, $hostRows[-1].handles, (Get-Slope $hrs (Get-Num $trend 'handles'))
        $third = [Math]::Max(1, [int]($hostRows.Count / 3))
        $sum += "FRAME server fps first third={0:N1} last third={1:N1}; frame p95 first third={2:N1} ms last third={3:N1} ms" -f ((Get-Num ($hostRows | Select-Object -First $third) 'fps') | Measure-Object -Average).Average, ((Get-Num ($hostRows | Select-Object -Last $third) 'fps') | Measure-Object -Average).Average, ((Get-Num ($hostRows | Select-Object -First $third) 'frameP95') | Measure-Object -Average).Average, ((Get-Num ($hostRows | Select-Object -Last $third) 'frameP95') | Measure-Object -Average).Average
        $lastHost = $hostRows[-1]
        $sum += "SERVER commands applied={0} duplicates={1} lostSequences={2} queued={3}" -f $lastHost.hostApplied, $lastHost.hostDuplicates, $lastHost.hostLostSeq, $lastHost.hostQueued
    }
    foreach ($c in $clientList) {
        $rows = @($samples | Where-Object { $_.instance -eq $c -and $_.privateMB -ne '' })
        if ($rows.Count -eq 0) { continue }
        $per = @($rows | Group-Object session | ForEach-Object { "s{0}:{1}MB/{2}h/{3:N0}fps" -f $_.Name, ((Get-Num $_.Group 'privateMB') | Measure-Object -Maximum).Maximum, ((Get-Num $_.Group 'handles') | Measure-Object -Maximum).Maximum, ((Get-Num $_.Group 'fps') | Measure-Object -Average).Average })
        $sum += "CLIENT $c peak private MB / handles / mean fps per session: " + ($per -join ' ')
    }
    $diffs = if (Test-Path "$run\diffs.csv") { @(Import-Csv "$run\diffs.csv") } else { @() }
    foreach ($c in $clientList) {
        $rows = @($diffs | Where-Object { $_.client -eq $c })
        if ($rows.Count -eq 0) { continue }
        $sum += "DRIFT $c drifted% first={0} last={1} max={2}; divergent max={3}; clock delta max={4}s; checkpoints={5}" -f $rows[0].drifted, $rows[-1].drifted, ((Get-Num $rows 'drifted') | Measure-Object -Maximum).Maximum, ((Get-Num $rows 'divergent') | Measure-Object -Maximum).Maximum, ((Get-Num $rows 'clockDelta') | Measure-Object -Maximum).Maximum, $rows.Count
    }
    $sum += "COMMANDS sessions={0} sent={1} accepted={2} partial={3} rejected={4} abandoned={5} timedOut={6} lost={7} dropped={8} pendingAtLeave={9} unsettled={10}" -f $script:Cmd.sessions, $script:Cmd.sent, $script:Cmd.accepted, $script:Cmd.partial, $script:Cmd.rejected, $script:Cmd.abandoned, $script:Cmd.timedOut, $script:Cmd.lost, $script:Cmd.dropped, $script:Cmd.pending, $script:Cmd.unsettled
    $joins = @($script:Stats.Joins)
    $sum += "JOINS ok={0} failed={1} seconds mean={2:N0} max={3:N0}; AUTOSAVES ok={4} failed={5} seconds mean={6:N1} max={7:N1}" -f $joins.Count, $script:Stats.JoinFail, ($joins | Measure-Object -Average).Average, ($joins | Measure-Object -Maximum).Maximum, $script:Stats.Saves.Count, $script:Stats.SaveFail, ($script:Stats.Saves | Measure-Object -Average).Average, ($script:Stats.Saves | Measure-Object -Maximum).Maximum
    $sum += "ERRORS " + (($all | ForEach-Object { "{0}={1}" -f $_, $(if ($null -ne $script:OniLogWatch[$_]) { $script:OniLogWatch[$_].Errors } else { '?' }) }) -join ' ')
    if ($script:Stats.Divergent.Count -gt 0) { $sum += "LOST/EXTRA ITEMS " + ($script:Stats.Divergent -join '; ') }
    if ($script:Stats.ImmigrationBad.Count -gt 0) { $sum += "PRINTING PODS " + (($script:Stats.ImmigrationBad | Select-Object -First 5) -join ' || ') }
    $sum | ForEach-Object { $_ }
    [IO.File]::WriteAllLines("$run\summary.txt", [string[]]$sum, (New-Object Text.UTF8Encoding($false)))
    Check 'soak ran to the end' ($script:StopReason -eq '') "stop='$($script:StopReason)'"
    Check 'every join succeeded' ($script:Stats.JoinFail -eq 0 -and $joins.Count -gt 0) "ok=$($joins.Count) failed=$($script:Stats.JoinFail)"
    Check 'every autosave succeeded' ($script:Stats.SaveFail -eq 0) "ok=$($script:Stats.Saves.Count) failed=$($script:Stats.SaveFail)"
    Check 'per-entity diff 0 at every checkpoint' ($script:Checkpoint -gt 0 -and $script:Stats.Divergent.Count -eq 0) ("checkpoints={0} {1}" -f $script:Checkpoint, ($script:Stats.Divergent -join '; '))
    Check 'clocks agree at every checkpoint' ($script:Stats.ClockBad.Count -eq 0) ($script:Stats.ClockBad -join '; ')
    Check 'no lost, timed-out, dropped or unsettled commands' (($script:Cmd.lost + $script:Cmd.timedOut + $script:Cmd.dropped + $script:Cmd.pending + $script:Cmd.unsettled) -eq 0) ("lost={0} timedOut={1} dropped={2} pending={3} unsettled={4}" -f $script:Cmd.lost, $script:Cmd.timedOut, $script:Cmd.dropped, $script:Cmd.pending, $script:Cmd.unsettled)
    if ($hostRows.Count -gt 0) { Check 'server saw no lost command sequences or duplicates' ("$($hostRows[-1].hostLostSeq)" -in @('', '0') -and "$($hostRows[-1].hostDuplicates)" -in @('', '0')) ("lostSequences={0} duplicates={1}" -f $hostRows[-1].hostLostSeq, $hostRows[-1].hostDuplicates) }
    $settled = @($script:Stats.Players | Where-Object { $_.AllJoined })
    if ($settled.Count -gt 0) { Check 'player registry stable once every client joined' ((@($settled | ForEach-Object Players | Sort-Object -Unique)).Count -eq 1) (($settled | ForEach-Object { "{0:N0}m={1}" -f $_.Minute, $_.Players }) -join ' ') }
    if ($Universe) { Check 'printing pods identical at every checkpoint' ($script:Stats.ImmigrationBad.Count -eq 0) ("{0} checkpoint(s) differ" -f $script:Stats.ImmigrationBad.Count) }
    elseif ($script:Stats.ImmigrationBad.Count -gt 0) { "INFO printing pod values differ at {0} checkpoint(s) (warehouse save; see diffs.csv)" -f $script:Stats.ImmigrationBad.Count }
    Assert-OniLogClean
    "ARTIFACTS $run"
    "RESULT failures=$script:Failures aborted=$aborted stop='$($script:StopReason)'"
    if ($transcript) { try { Stop-Transcript | Out-Null } catch { } }
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
