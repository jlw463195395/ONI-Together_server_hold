# Network sync measurement on 188 (M5 high-tick sync): host + client with the chosen sync switches, -RunMinutes at
# speed 3. Every -SampleSeconds both sides write "netstats" (traffic per packet type, channel and peer since the last
# sample, RTT, age of position updates, the M5 state) and, unless -NoCellDiff, the game pauses for a cell drift sample
# ("cells" on both sides, "celldiff" host vs client: chunks with other elements, mass and temperature error, worst
# chunks). Prints bandwidth per packet type and the drift metrics; artifacts: D:\oni-test\runs\<time>-netsync\.
# Also per sample: RTT, the age of position updates on the client (host send to apply), frame time of both instances and
# the main-thread cost of the periodic syncers (SyncStats run totals: "Gas/Liquid" is the legacy scan or CellDeltaSyncer).
# The warehouse save and the screen settings are restored at the end (the host rewrites the save when the client joins).
# Switches (host, live through "synccfg", nothing saved): -Legacy (every M5 behaviour off: duplicants broadcast at
# 30 Hz, the 1.5 s legacy cell scan), -NoDupeInterest, -NoCellInterest, -TempK, -MassRel, -Budget (bytes/s per player),
# -ViewportMs, -WorldMs, -OtherMs, -DupeHz, -SyncCfg 'key=value ...' (passed as is).
# World: the warehouse save; -ClientWorld N makes the client look at world N. -Universe generates the shared universe
# (-Seed) instead; the client claims the first free home (ONI_TOGETHER_AUTO_CLAIM=first) and looks at it.
# Chunk resync (M5): -Resync on|off switches it ("synccfg resync=1/0"; empty = the build default) and turns on the
# drift-over-time report: instead of a sample every -SampleSeconds, one at each of -DriftMinutes (default '0,2,5,10'
# minutes of running), with the share of chunks drifted (element or solid layout differs, mass > 1 %, mean temperature
# > 1 K; paused snapshots) and the resync counters of the window. Resync is held ("resync hold") while a sample is
# paused, so it cannot tidy up before the snapshot. -Inject (after the first checkpoint) makes the client cells under
# its camera drift (+40 K, half the fluid mass, four solid cells to vacuum: "resync inject") and waits up to
# -InjectWaitSec for the host to repair that chunk: expected with -Resync on, never with -Resync off.
param([int]$RunMinutes = 5, [int]$SampleSeconds = 60, [int]$Speed = 2, [int]$TopTypes = 14,
    [switch]$Legacy, [switch]$NoDupeInterest, [switch]$NoCellInterest, [double]$TempK = -1, [double]$MassRel = -1,
    [int]$Budget = 0, [int]$ViewportMs = 0, [int]$WorldMs = 0, [int]$OtherMs = 0, [double]$DupeHz = 0, [string]$SyncCfg = '',
    [int]$ClientWorld = -1, [switch]$NoCellDiff,
    [string]$Resync = '', [string]$DriftMinutes = '', [switch]$Inject, [int]$InjectWaitSec = 30,
    [switch]$Universe, [int]$Seed = 424244, [string]$Colony = 'OTNetSync', [int]$WorldGenTimeoutSec = 1800, [switch]$Server,
    [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
$inv = [Globalization.CultureInfo]::InvariantCulture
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
function Get-SyncArgs {
    $parts = @()
    if ($Legacy) { $parts += 'legacy' } else { $parts += 'm5' }
    if ($NoDupeInterest) { $parts += 'dupeInterest=0' }
    if ($NoCellInterest) { $parts += 'cellInterest=0' }
    if ($TempK -ge 0) { $parts += ('tempK=' + $TempK.ToString($inv)) }
    if ($MassRel -ge 0) { $parts += ('massRel=' + $MassRel.ToString($inv)) }
    if ($Budget -gt 0) { $parts += "budget=$Budget" }
    if ($ViewportMs -gt 0) { $parts += "viewportMs=$ViewportMs" }
    if ($WorldMs -gt 0) { $parts += "worldMs=$WorldMs" }
    if ($OtherMs -gt 0) { $parts += "otherMs=$OtherMs" }
    if ($DupeHz -gt 0) { $parts += ('dupeHz=' + $DupeHz.ToString($inv)) }
    if ($Resync -eq 'on') { $parts += 'resync=1' } elseif ($Resync -eq 'off') { $parts += 'resync=0' } elseif ($Resync -ne '') { throw "-Resync on|off, not '$Resync'" }
    if ($SyncCfg -ne '') { $parts += $SyncCfg }
    return ($parts -join ' ')
}
# Totals over every window: "dir|channel|type" -> bytes, msgs; seconds per side.
$script:Agg = @{ host = @{}; client = @{} }
$script:AggSeconds = @{ host = 0.0; client = 0.0 }
$script:Drift = @()
$script:SampleRows = @()  # not $script:Samples: PowerShell names are case-insensitive and $samples is the loop count
function Add-Sample([int]$N, $H, $C) {
    $rec = [ordered]@{ n = $N }
    foreach ($pair in @(@('h', $H), @('c', $C))) {
        $who = $pair[0]; $j = $pair[1]
        if ($null -eq $j) { continue }
        $rec["${who}Sent"] = [double]$j.sent.bytesPerSec; $rec["${who}Received"] = [double]$j.received.bytesPerSec
        $rec["${who}Rtt"] = (@($j.links) | ForEach-Object { $_.rttMs }) -join ','
        if ($null -ne $j.frameMs -and $j.frameMs.count -gt 0) { $rec["${who}Fps"] = [Math]::Round($j.frameMs.count / [Math]::Max(1.0, [double]$j.elapsed), 1); $rec["${who}FrameP50"] = $j.frameMs.p50; $rec["${who}FrameP95"] = $j.frameMs.p95; $rec["${who}FrameP99"] = $j.frameMs.p99 }
        if ($null -ne $j.syncCost) { foreach ($p in $j.syncCost.PSObject.Properties) { $rec["${who}Cost:" + $p.Name] = $p.Value.msPerSec } }
        if ($null -ne $j.positionAgeMs -and $j.positionAgeMs.count -gt 0) { $rec["${who}AgeN"] = $j.positionAgeMs.count; $rec["${who}AgeP50"] = $j.positionAgeMs.p50; $rec["${who}AgeP95"] = $j.positionAgeMs.p95; $rec["${who}AgeP99"] = $j.positionAgeMs.p99; $rec["${who}AgeMax"] = $j.positionAgeMs.max }
        $e = $j.entitySync
        if ($null -ne $e) { $rec["${who}SamplesPerSec"] = $e.samplesPerSec; $rec["${who}Snaps"] = $e.snaps; $rec["${who}Teleports"] = $e.teleports; $rec["${who}ResyncReq"] = $e.resyncRequests; $rec["${who}ResyncApplied"] = $e.resyncApplied; $rec["${who}ResyncServed"] = $e.resyncServed; $rec["${who}Holds"] = $e.holds }
        if ($null -ne $j.serverTicksPerSec) { $rec["${who}Ticks"] = $j.serverTicksPerSec }
    }
    $script:SampleRows += [pscustomobject]$rec
}
$script:Curve = @()
function Format-Reasons($R) {
    if ($null -eq $R) { return '' }
    return ((@($R.PSObject.Properties) | Where-Object { [double]$_.Value -gt 0 } | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ',')
}
function Add-Window([string]$Who, $J) {
    if ($null -eq $J) { return }
    $script:AggSeconds[$Who] += [double]$J.elapsed
    foreach ($row in @($J.types)) {
        $name = $row.type; if ($row.inner) { $name = "$name($($row.inner))" }
        $key = "$($row.dir)|$($row.channel)|$name"
        if (-not $script:Agg[$Who].ContainsKey($key)) { $script:Agg[$Who][$key] = @(0.0, 0.0) }
        $script:Agg[$Who][$key][0] += [double]$row.bytes
        $script:Agg[$Who][$key][1] += [double]$row.msgs
    }
}
function Show-NetStats([string]$Who, $J) {
    if ($null -eq $J) { "  $Who netstats missing"; return }
    "  {0} {1:N1}s sent {2} msg/s {3} B/s | received {4} msg/s {5} B/s | fragments sent={6} received={7} transport in={8} out={9} B/s" -f $Who, [double]$J.elapsed, $J.sent.msgsPerSec, $J.sent.bytesPerSec, $J.received.msgsPerSec, $J.received.bytesPerSec, $J.fragments.sent.msgs, $J.fragments.received.msgs, $J.transportBytesPerSec.in, $J.transportBytesPerSec.out
    foreach ($row in @($J.types | Select-Object -First $TopTypes)) {
        $name = $row.type; if ($row.inner) { $name = "$name($($row.inner))" }
        "    {0,-8} {1,-10} {2,-46} {3,9:N1} msg/s {4,11:N0} B/s avg {5} B" -f $row.dir, $row.channel, $name, [double]$row.msgsPerSec, [double]$row.bytesPerSec, $row.avgBytes
    }
    foreach ($p in @($J.peers)) { "    peer {0} {1,-8} {2,-10} {3,9:N1} msg/s {4,11:N0} B/s" -f $p.peer, $p.dir, $p.channel, [double]$p.msgsPerSec, [double]$p.bytesPerSec }
    foreach ($l in @($J.links)) { "    link {0} rtt={1} ms loss={2}% world={3} reported={4}" -f $l.peer, $l.rttMs, $l.lossPct, $l.activeWorld, $l.worldReported }
    $a = $J.positionAgeMs
    if ($null -ne $a -and $a.count -gt 0) { "    position age: n={0} mean={1} p50={2} p95={3} p99={4} max={5} ms (negative={6})" -f $a.count, $a.mean, $a.p50, $a.p95, $a.p99, $a.max, $a.negative }
    $e = $J.entitySync
    if ($null -ne $e) {
        "    entitySync: samples/s={0} buffer={1} ms snaps={2} teleports={3} resyncRequests={4} applied={5} served={6} unresolved={7} holds={8} extrapolations={9} outOfOrder={10} clockResets={11} ticks/s={12}" -f $e.samplesPerSec, $e.meanBufferMs, $e.snaps, $e.teleports, $e.resyncRequests, $e.resyncApplied, $e.resyncServed, $e.commandsUnresolved, $e.holds, $e.extrapolations, $e.outOfOrderDrops, $e.clockResets, $J.serverTicksPerSec
        if (@($e.resyncTargets).Count -gt 0) { "    resyncTargets: " + (@($e.resyncTargets) -join '; ') }
        if (@($e.commandTargets).Count -gt 0) { "    commandTargets: " + (@($e.commandTargets) -join '; ') }
    }
    $f = $J.frameMs
    if ($null -ne $f -and $f.count -gt 0) { "    frame: n={0} fps={1:N1} mean={2} p50={3} p95={4} p99={5} max={6} ms" -f $f.count, ($f.count / [Math]::Max(1.0, [double]$J.elapsed)), $f.mean, $f.p50, $f.p95, $f.p99, $f.max }
    if ($null -ne $J.syncCost) { "    sync cost (ms/s, runs, max ms): " + (($J.syncCost.PSObject.Properties | ForEach-Object { "{0}={1}/{2}/{3}" -f $_.Name, $_.Value.msPerSec, $_.Value.runs, $_.Value.maxMs }) -join ' ') }
    if ($J.host) {
        $d = $J.dupeInterest
        "    dupe interest: enabled={0} tracked={1} fullRate={2} skipped={3} snapshots={4} sends={5} switch={6} unchangedSlots={7}" -f $d.enabled, $d.tracked, $d.fullRateSends, $d.skippedSends, $d.snapshotsBuilt, $d.snapshotSends, $d.switchSends, $d.unchangedSlots
        $c = $J.cellSync
        "    cell sync: mode={0} chunks={1} baselineAge={2}s errors={3} {4}; last scan cells={5} ms={6}" -f $c.mode, $c.chunks, $c.baselineAgeS, $c.errors, $c.lastError, $c.lastScan.cells, $c.lastScan.ms
        foreach ($p in @($c.clients)) {
            "      player {0} world={1} tiers={2} scanned={3} cells={4} reliable={5} unreliable={6} tempOnly={7} packets={8} estBytes={9} starved={10}/{11} backoff={12} fromBaseline={13}" -f $p.peer, $p.activeWorld, ($p.tierChunks -join '/'), ($p.scannedChunks -join '/'), $p.cells, $p.reliableUpdates, $p.unreliableUpdates, $p.temperatureOnly, $p.packets, $p.estimatedBytes, $p.starvedTicks, $p.ticks, $p.backoff, $p.fromBaseline
        }
        $r = $J.cellResync
        if ($null -ne $r) {
            "    cell resync: enabled={0} hold={1} repairsLogged={2}" -f $r.enabled, $r.hold, $r.repairsLogged
            foreach ($p in @($r.players)) {
                "      player {0} world={1} rounds={2} requests={3} timeouts={4} stale={5} compared={6} mismatched={7} ({8}%) rechecks={9} cooldowns={10} repairs={11} cells={12} bytes={13} queue={14} budgetWaits={15} offers={16} worldResyncs={17}" -f $p.peer, $p.world, $p.rounds, $p.requests, $p.timeouts, $p.stale, $p.compared, $p.mismatched, $p.mismatchPercent, $p.rechecks, $p.cooldowns, $p.repairs, $p.repairCells, $p.repairBytes, $p.queue, $p.budgetWaits, $p.escalationOffers, $p.worldResyncs
                "        reasons: {0}; rtt p50/p95={1}/{2} ms; massScore p50/p95/p99={3}/{4}/{5}; tempScore p50/p95/p99={6}/{7}/{8} (1 = at the tolerance)" -f (Format-Reasons $p.reasons), $p.rttMs.p50, $p.rttMs.p95, $p.massScore.p50, $p.massScore.p95, $p.massScore.p99, $p.temperatureScore.p50, $p.temperatureScore.p95, $p.temperatureScore.p99
                foreach ($w in @($p.worlds)) { "        world {0}: last round {1}% of {2} chunks mismatched, {3} rounds in a row over the threshold" -f $w.world, $w.mismatchPercent, $w.observed, $w.consecutive }
            }
        }
    } elseif ($null -ne $J.cellResync) {
        $r = $J.cellResync
        "    cell resync (client): requests={0} chunks={1} repairs={2} cells={3} rejected={4} errors={5} reasons={6} last=[{7}]" -f $r.requests, $r.chunksDigested, $r.repairs, $r.repairCells, $r.rejected, $r.repairErrors, (Format-Reasons $r.reasons), $r.lastRepair
    }
}
function Invoke-CellDiff([string]$Tag) {
    Invoke-Oni host 'resync hold on' 20 | Out-Null
    Invoke-Oni host 'pause' 20 | Out-Null
    Start-Sleep -Seconds 4
    $hb = (Get-OniResultLines host).Count; $cb = (Get-OniResultLines client).Count
    "    cells host: " + ((Invoke-Oni host "cells h$Tag" 20) -replace '^.*=> ', '')
    "    cells client: " + ((Invoke-Oni client "cells c$Tag" 20) -replace '^.*=> ', '')
    $hd = Wait-OniResult host "cells h$Tag (done|FAILED)" $hb 120
    $cd = Wait-OniResult client "cells c$Tag (done|FAILED)" $cb 120
    "    $hd"; "    $cd"
    $diff = Invoke-Oni client "celldiff $script:OniRoot\host\harness\cells_h$Tag.json $script:OniRoot\client\harness\cells_c$Tag.json d$Tag 10" 120
    "  DRIFT $Tag " + ($diff -replace '^.*=> ', '')
    $j = Get-OniJson client "celldiff_d$Tag"
    if ($null -ne $j) {
        $script:Drift += $j
        "    drifted {0}% of {1} chunks (mass {2}%, temperature {3}%)" -f $j.driftedPercent, $j.matched, $j.massDriftedPercent, $j.temperatureDriftedPercent
        foreach ($w in @($j.worlds)) { "    world {0}: chunks={1} elementMismatch={2} ({3}%) solid={4} massErr={5}% tempErr={6} K" -f $w.world, $w.chunks, $w.elementMismatch, $w.elementMismatchPercent, $w.solidMismatch, $w.massErrorPercent, $w.temperatureErrorMeanK }
        foreach ($m in @($j.worstMass | Select-Object -First 5)) { "    worst mass w{0} chunk {1},{2}: host={3:N1} client={4:N1} kg ({5:N1}%) elements={6}" -f $m.World, $m.ChunkX, $m.ChunkY, [double]$m.HostMass, [double]$m.ClientMass, [double]$m.MassErrorPercent, $m.ElementMatch }
        foreach ($m in @($j.worstTemperature | Select-Object -First 5)) { "    worst temperature w{0} chunk {1},{2}: host={3:N2} client={4:N2} K" -f $m.World, $m.ChunkX, $m.ChunkY, [double]$m.HostTemperature, [double]$m.ClientTemperature }
    }
    Invoke-Oni host 'unpause' 20 | Out-Null
    Invoke-Oni host 'resync hold off' 20 | Out-Null
}
function Invoke-Inject {
    $t0 = Get-Date
    $target = $null
    foreach ($kind in 'heat', 'mass', 'solid') {
        $res = (Invoke-Oni client "resync inject $kind" 20) -replace '^.*=> ', ''
        "  INJECT $res"
        if ($res -match 'w(\d+) chunk (\d+),(\d+)') { $target = @([int]$Matches[1], [int]$Matches[2], [int]$Matches[3]) }
    }
    if ($null -eq $target) { 'INJECT failed: no chunk'; return }
    $found = $null
    $deadline = $t0.AddSeconds($InjectWaitSec)
    while ($null -eq $found -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        Invoke-Oni host 'resync inj' 20 | Out-Null
        $j = Get-OniJson host 'resync_inj'
        if ($null -ne $j) { $found = @($j.state.last) | Where-Object { $_.World -eq $target[0] -and $_.ChunkX -eq $target[1] -and $_.ChunkY -eq $target[2] } | Select-Object -First 1 }
    }
    $script:InjectSeconds = ((Get-Date) - $t0).TotalSeconds
    if ($null -ne $found) { "INJECT repaired=True after {0:N1}s: w{1} chunk {2},{3} reasons={4} attempt={5} cells={6} bytes={7} wait={8} ms" -f $script:InjectSeconds, $found.World, $found.ChunkX, $found.ChunkY, $found.Reasons, $found.Attempt, $found.Cells, $found.Bytes, $found.WaitMs }
    else { "INJECT repaired=False within {0} s (w{1} chunk {2},{3}; expected with -Resync off)" -f $InjectWaitSec, $target[0], $target[1], $target[2] }
}

$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
$save = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav"
$saveBackup = "$script:OniRoot\runs\netsync-warehouse.sav.before"
"SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save) -join ' | ')
if (-not $Universe) { Copy-Item $save $saveBackup -Force }
foreach ($i in 'host', 'client') { Remove-Item "$script:OniRoot\$i\harness\*", "$script:OniRoot\$i\env.txt" -Force -ErrorAction SilentlyContinue }
$syncArgs = Get-SyncArgs
if ($Resync -ne '' -and $DriftMinutes -eq '') { $DriftMinutes = '0,2,5,10' }
$checkpoints = @()
if ($DriftMinutes -ne '') { $checkpoints = @($DriftMinutes -split ',' | ForEach-Object { [double]::Parse($_.Trim(), $inv) } | Sort-Object) }
$script:InjectSeconds = 0.0
"NETSYNC run={0} min, sample every {1} s, speed {2}, universe={3}, synccfg: {4}" -f $RunMinutes, $SampleSeconds, $Speed, $Universe, $syncArgs
try {
    if ($Universe) {
        $saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
        Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
    }
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    if ($Universe) {
        $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
        if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed: $hosting" }
    }
    $h = Wait-Status host 'inSession=True.*inGame=True' 300
    "HOST READY after {0:N0}s: {1}" -f $h.Seconds, $h.Status
    if (-not $h.Ok) { throw 'host did not load the save and start the server' }
    "SYNCCFG " + ((Invoke-Oni host "synccfg $syncArgs" 20) -replace '^.*=> ', '')

    if ($Universe) { Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = 'first' } }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $c = Wait-Status client 'client=InGame' 600
    "CLIENT READY after {0:N0}s: {1}" -f $c.Seconds, $c.Status
    if (-not $c.Ok) { throw 'client did not get into the game' }

    $view = $ClientWorld
    if ($Universe -and $view -lt 0) {
        $deadline = (Get-Date).AddSeconds(120)
        while ((Get-Date) -lt $deadline) {
            Invoke-Oni client 'claims c0' 20 | Out-Null
            $claims = Get-OniJson client 'claims_c0'
            if ($null -ne $claims -and $claims.phase -eq 'HasHome') { $view = [int]$claims.home; break }
            Start-Sleep -Seconds 2
        }
        "CLIENT HOME w$view"
    }
    if ($view -ge 0) { "CLIENT VIEW " + ((Invoke-Oni client "world $view" 20) -replace '^.*=> ', '') }
    "HOST VIEW " + ((Invoke-Oni host 'seed' 20) -replace '^.*=> ', '')

    # The host gives its own pause back once the client is ready; count raw unpauses still needed after that.
    Start-Sleep -Seconds 3
    $s = Invoke-Oni host 'status' 20
    $unpauses = 0
    while ($unpauses -lt 5 -and $s -match 'paused=True') {
        Invoke-Oni host 'unpause' 20 | Out-Null; $unpauses++
        Start-Sleep -Milliseconds 700
        $s = Invoke-Oni host 'status' 20
    }
    "UNPAUSE commands needed: $unpauses"
    Invoke-Oni host "speed $Speed" 20 | Out-Null
    Start-Sleep -Seconds 5
    Invoke-Oni host 'netstats reset' 20 | Out-Null
    Invoke-Oni client 'netstats reset' 20 | Out-Null

    $samples = [Math]::Max(1, [int][Math]::Ceiling($RunMinutes * 60.0 / $SampleSeconds))
    if ($checkpoints.Count -gt 0) { $samples = 0 }
    $ran = 0.0
    for ($n = 1; $n -le $checkpoints.Count; $n++) {
        $t = $checkpoints[$n - 1]
        $wait = $t * 60.0 - $ran
        if ($wait -gt 0) { Start-Sleep -Milliseconds ([int]($wait * 1000)); $ran += $wait }
        Assert-OniSingle
        $tag = "t$n"
        ("CHECKPOINT t={0} min " -f $t) + ((Invoke-Oni host 'status' 20) -replace '^.*=> ', '')
        '    resync host: ' + ((Invoke-Oni host "resync r$tag" 20) -replace '^.*=> ', '')
        '    resync client: ' + ((Invoke-Oni client "resync r$tag" 20) -replace '^.*=> ', '')
        Invoke-Oni host "netstats h$tag reset" 30 | Out-Null
        Invoke-Oni client "netstats c$tag reset" 30 | Out-Null
        $hj = Get-OniJson host "netstats_h$tag"
        $cj = Get-OniJson client "netstats_c$tag"
        Add-Window 'host' $hj
        Add-Window 'client' $cj
        Add-Sample $n $hj $cj
        Show-NetStats 'host' $hj
        Show-NetStats 'client' $cj
        $before = $script:Drift.Count
        Invoke-CellDiff $tag
        $repairs = 0; $compared = 0; $mismatched = 0
        if ($null -ne $hj -and $null -ne $hj.cellResync) { foreach ($p in @($hj.cellResync.players)) { $repairs += [int]$p.repairs; $compared += [int]$p.compared; $mismatched += [int]$p.mismatched } }
        $d = $null
        if ($script:Drift.Count -gt $before) { $d = $script:Drift[$script:Drift.Count - 1] }
        $script:Curve += New-Object PSObject -Property @{ T = $t; Drift = $d; Repairs = $repairs; Compared = $compared; Mismatched = $mismatched }
        Invoke-Oni host 'netstats reset' 20 | Out-Null
        Invoke-Oni client 'netstats reset' 20 | Out-Null
        if ($Inject -and $n -eq 1) { Invoke-Inject; $ran += $script:InjectSeconds }
    }
    for ($n = 1; $n -le $samples; $n++) {
        Start-Sleep -Seconds $SampleSeconds
        Assert-OniSingle
        "SAMPLE $n/$samples " + ((Invoke-Oni host 'status' 20) -replace '^.*=> ', '')
        Invoke-Oni host "netstats h$n reset" 30 | Out-Null
        Invoke-Oni client "netstats c$n reset" 30 | Out-Null
        $hj = Get-OniJson host "netstats_h$n"
        $cj = Get-OniJson client "netstats_c$n"
        Add-Window 'host' $hj
        Add-Window 'client' $cj
        Add-Sample $n $hj $cj
        Show-NetStats 'host' $hj
        Show-NetStats 'client' $cj
        if (-not $NoCellDiff) {
            Invoke-CellDiff "$n"
            Invoke-Oni host 'netstats reset' 20 | Out-Null
            Invoke-Oni client 'netstats reset' 20 | Out-Null
        }
    }

    foreach ($who in 'host', 'client') {
        $secs = [Math]::Max(1.0, $script:AggSeconds[$who])
        "TOTAL $who over {0:N0} s of running (cell samples excluded):" -f $script:AggSeconds[$who]
        foreach ($dir in 'sent', 'received') {
            $rows = @($script:Agg[$who].GetEnumerator() | Where-Object { $_.Key.StartsWith("$dir|") } | Sort-Object { - $_.Value[0] } | Select-Object -First $TopTypes)
            foreach ($r in $rows) { $k = $r.Key -split '\|'; "    TYPE {0} {1,-8} {2,-10} {3,-46} {4,9:N1} msg/s {5,11:N0} B/s" -f $who, $k[0], $k[1], $k[2], ($r.Value[1] / $secs), ($r.Value[0] / $secs) }
        }
        $sent = 0.0; $received = 0.0
        foreach ($r in $script:Agg[$who].GetEnumerator()) { if ($r.Key.StartsWith('sent|')) { $sent += $r.Value[0] } else { $received += $r.Value[0] } }
        "    all sent {0:N0} B/s, all received {1:N0} B/s" -f ($sent / $secs), ($received / $secs)
    }
    "SAMPLES (h = host, c = client; B/s, RTT ms, fps, frame ms, sync cost ms/s, position age ms):"
    foreach ($r in $script:SampleRows) { "  SAMPLE " + (($r.PSObject.Properties | ForEach-Object { "{0}={1}" -f $_.Name, $_.Value }) -join ' ') }
    if ($script:Drift.Count -gt 0) {
        foreach ($d in $script:Drift) { "  DRIFTROW elem%={0} solid%={1} mass%={2} chunkMassP95%={3} tempMeanK={4} tempP95K={5} tempMaxK={6} matched={7} hostOnly={8} clientOnly={9}" -f $d.elementMismatchPercent, $d.solidMismatchPercent, $d.massErrorPercent, $d.chunkMassErrorP95Percent, $d.temperatureErrorMeanK, $d.temperatureErrorP95K, $d.temperatureErrorMaxK, $d.matched, $d.hostOnly, $d.clientOnly }
        "DRIFT per sample (elementMismatch % / massErr % / tempErrMean K / tempErrP95 K): " + (($script:Drift | ForEach-Object { "{0}/{1}/{2}/{3}" -f $_.elementMismatchPercent, $_.massErrorPercent, $_.temperatureErrorMeanK, $_.temperatureErrorP95K }) -join '  ')
        "DRIFT last: " + $script:Drift[$script:Drift.Count - 1].summary
    }
    if ($script:Curve.Count -gt 0) {
        $mode = $Resync; if ($mode -eq '') { $mode = 'default' }
        "DRIFT-OVER-TIME resync=$mode (paused snapshots; drifted = elements or solid layout differ, mass > 1 % or mean temperature > 1 K; repairs/compared/mismatched = resync in the window before the checkpoint)"
        $fmt = '    {0,6} {1,9} {2,9} {3,7} {4,10} {5,10} {6,9} {7,10} {8,9} {9,8} {10,9} {11,10}'
        $fmt -f 't(min)', 'drifted%', 'element%', 'solid%', 'massDrift%', 'tempDrift%', 'massErr%', 'tempMeanK', 'tempP95K', 'repairs', 'compared', 'mismatched'
        foreach ($c in $script:Curve) {
            if ($null -eq $c.Drift) { '    {0,6} cell sample missing' -f $c.T; continue }
            $x = $c.Drift
            $fmt -f $c.T, $x.driftedPercent, $x.elementMismatchPercent, $x.solidMismatchPercent, $x.massDriftedPercent, $x.temperatureDriftedPercent, $x.massErrorPercent, $x.temperatureErrorMeanK, $x.temperatureErrorP95K, $c.Repairs, $c.Compared, $c.Mismatched
        }
    }
}
catch {
    $aborted = $true
    Stop-OniTest ($_.Exception.Message + ' ' + ($_.InvocationInfo.PositionMessage -replace '\s+', ' '))
}
finally {
    if (-not $aborted) {
        Invoke-Oni client 'quit' 15 | Out-Null
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 1 }
    if (-not $Universe -and (Test-Path $saveBackup)) {
        if (-not (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) {
            Copy-Item $saveBackup $save -Force
            "save restored identical=" + ((Get-FileHash $save).Hash -eq (Get-FileHash $saveBackup).Hash)
        } else { 'save NOT restored: ONI still running' }
    }
    "SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore) -join ' | ')
    $saved = Save-OniArtifacts
    if ($saved -match '^ARTIFACTS (.+)$' -and (Test-Path $Matches[1])) {
        $dir = $Matches[1]
        Rename-Item $dir "$(Split-Path $dir -Leaf)-netsync" -ErrorAction SilentlyContinue
        "ARTIFACTS $dir-netsync"
    } else { $saved }
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted synccfg=$syncArgs checkpoints=$($checkpoints -join ',')"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
