# M3 command pipeline on 188 (listen server, LAN, one host + one client, warehouse save), with the game paused so no
# duplicant changes the cells while they are compared:
#  1. both sides report the pipeline on (the host sent PlayerCommandModePacket when the client was Ready);
#  2. host-only obstacles: a virtual one ("commands obstacle add") on one dig cell and one build cell, and a real one
#     ("commands obstacle build": a finished tile only the host has) on another build cell, so the game's own placement
#     rules refuse the client's ladder there;
#  3. the client issues bursts of every tool near the start world's printing pod: dig, build (ladders), a wire path,
#     mop, prioritize, deconstruct + cancel, menu deconstruct + menu cancel, cancel of its own digs, harvest off/on, and
#     side-screen settings (a storage filter it did not change locally, a setting on an empty cell, an unknown setting),
#     plus deliberately invalid ones (dig in the air, build into rock);
#  4. after the results: nothing pending, nothing timed out, nothing lost (sent = accepted + partial + rejected), the
#     host applied every command once; the obstacle cells were refused and reverted on the client;
#  5. both sides dump the region and compare it cell by cell (objects on every layer, construction state, priority,
#     deconstruct marks, dig and mop markers), then per entity (entities / entdiff);
#  6. the host switches the clients to the legacy packets and back; the client follows.
# Quits both instances, restores mods.json and the save, copies harness folders and Player.logs to
# D:\oni-test\runs\<time>-commands. Parse-checked only: not yet run on 188.
param([int]$Radius = 12, [int]$Burst = 6)
$ErrorActionPreference = 'Continue'
. D:\oni-test\scripts\oni_ctl.ps1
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
function Start-Phase([string]$Instance) {
    Remove-Item "D:\oni-test\$Instance\harness\*" -Force -ErrorAction SilentlyContinue
    Start-OniInstance $Instance
    if (-not (Wait-OniReady $Instance 90)) { throw "$Instance harness not ready within 90 s (dev mod not loaded?)" }
    $pattern = if ($Instance -eq 'host') { 'inSession=True.*inGame=True' } else { 'client=InGame' }
    $r = Wait-Status $Instance $pattern 300
    "{0} READY after {1:N0}s: {2}" -f $Instance.ToUpper(), $r.Seconds, $r.Status
    if (-not $r.Ok) { throw "$Instance did not get into the game" }
}
function Stop-Instance([string]$Instance) {
    Invoke-Oni $Instance 'quit' 15 | Out-Null
    $exe = "D:\oni-test\$Instance\OxygenNotIncluded.exe"
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }).Count -gt 0) { Start-Sleep -Seconds 1 }
    Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | ForEach-Object { "force stopping $Instance pid=$($_.Id)"; Stop-Process -Id $_.Id -Force }
}
function Save-Phase([string]$Instance, [string]$Phase) {
    Copy-Item "D:\oni-test\$Instance\harness" "$run\$Phase-$Instance-harness" -Recurse -ErrorAction SilentlyContinue
    Copy-Item "D:\oni-test\$Instance\Player.log" "$run\$Phase-$Instance-Player.log" -ErrorAction SilentlyContinue
}
function Send([string]$Instance, [string]$Command) {
    $r = Invoke-Oni $Instance $Command 30
    "  {0}> {1} :: {2}" -f $Instance, $Command, ($r -replace '^.*=> ', '')
}
# A layer object of a dump cell: "Building", "FoundationTile", "DigPlacer", "Plants", ...
function Get-Layer($Cell, [string]$Layer) { if ($Cell.PSObject.Properties.Name -contains $Layer) { return $Cell.$Layer }; return $null }
function Test-Empty($Cell) {
    foreach ($l in 'Building', 'FoundationTile', 'ReplacementTile', 'DigPlacer', 'Wire', 'LiquidConduit', 'GasConduit', 'LogicWire', 'Backwall', 'Plants', 'MopPlacer') {
        if (Get-Layer $Cell $l) { return $false }
    }
    return $true
}
# One comparable line per cell: every layer object with its construction state, priority and deconstruct mark.
function Get-CellKey($Cell) {
    $parts = @()
    foreach ($l in 'Building', 'FoundationTile', 'ReplacementTile', 'DigPlacer', 'Wire', 'LiquidConduit', 'GasConduit', 'LogicWire', 'Backwall', 'Plants', 'MopPlacer') {
        $o = Get-Layer $Cell $l
        if ($o) { $parts += ('{0}={1}/{2}/p{3}/d{4}' -f $l, $o.prefab, $o.state, $o.prio, [bool]$o.deconstruct) }
    }
    return ($parts -join ' ')
}

$run = 'D:\oni-test\runs\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-commands'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
Clear-OniTest
$save = 'D:\oni-test\host\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav'
Copy-Item $save "$run\warehouse.sav.before"
Remove-Item D:\oni-test\host\harness\*, D:\oni-test\client\harness\* -Force -ErrorAction SilentlyContinue
try {
    # --- 1. join; the pipeline is on for the client ---
    Start-Phase host
    Start-Phase client
    Start-Sleep -Seconds 3
    $hs = Invoke-Oni host 'status' 20
    if ($hs -notmatch 'paused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
    $c0 = Invoke-Oni client 'commands' 20
    $h0 = Invoke-Oni host 'commands' 20
    "COMMANDS client: " + ($c0 -replace '^.*=> ', '')
    "COMMANDS host: " + ($h0 -replace '^.*=> ', '')
    Check 'client was told to use the pipeline' ($c0 -match 'client enabled=True') ($c0 -replace '^.*=> ', '')
    Check 'host pipeline is on' ($h0 -match 'host enabled=True') ''

    # --- choose cells around the start world's printing pod (client view) ---
    Invoke-Oni host 'worlds w' 30 | Out-Null
    $worlds = Get-OniJson host 'worlds_w'
    $start = @($worlds.worlds | Where-Object { $_.start -and $_.pods -gt 0 }) | Select-Object -First 1
    if (-not $start) { throw 'no start world with a printing pod' }
    $pod = [int]$start.podCells[0]
    Send host "camera $pod"
    Send client "camera $pod"
    Invoke-Oni client "dumpc before $pod $Radius" 60 | Out-Null
    $dump = Get-OniJson client 'dump_before'
    $cells = @($dump.cells)
    $byCell = @{}
    foreach ($c in $cells) { $byCell[[int]$c.cell] = $c }
    $solid = @($cells | Where-Object { $_.solid -and (Test-Empty $_) -and $_.el -notmatch 'Unobtanium|Neutronium' } | ForEach-Object { [int]$_.cell })
    $open = @($cells | Where-Object { -not $_.solid -and (Test-Empty $_) -and $_.el -match 'Oxygen|CarbonDioxide|Hydrogen|ContaminatedOxygen|Vacuum|ChlorineGas' } | ForEach-Object { [int]$_.cell })
    $width = [int](((Get-Field $hs 'grid') -split 'x')[0])
    # mop: liquid of at most 150 kg lying on a solid cell
    $liquid = @($cells | Where-Object { -not $_.solid -and (Test-Empty $_) -and $_.el -match 'Water|Brine|Oil|Ethanol|Petroleum' -and [double]$_.mass -lt 150 } |
        Where-Object { $below = $byCell[[int]$_.cell - $width]; $below -and $below.solid } | ForEach-Object { [int]$_.cell })
    $buildings = @($cells | Where-Object { (Get-Layer $_ 'Building') -and (Get-Layer $_ 'Building').state -eq 'complete' } | ForEach-Object { [int]$_.cell })
    $plants = @($cells | Where-Object { Get-Layer $_ 'Plants' } | ForEach-Object { [int]$_.cell })
    $storage = @($cells | Where-Object { (Get-Layer $_ 'Building') -and (Get-Layer $_ 'Building').prefab -match 'StorageLocker' } | ForEach-Object { [int]$_.cell })
    "CELLS solid={0} open={1} liquid={2} buildings={3} plants={4} storage={5}" -f $solid.Count, $open.Count, $liquid.Count, $buildings.Count, $plants.Count, $storage.Count
    if ($solid.Count -lt $Burst + 3 -or $open.Count -lt $Burst + 8) { throw "not enough free cells around the pod (radius $Radius)" }
    $digCells = $solid[0..($Burst - 1)]
    $digObstacle = $solid[$Burst]
    $buildCells = $open[0..($Burst - 1)]
    $buildObstacle = $open[$Burst]
    $realObstacle = $open[$Burst + 1]
    $wireCells = $open[($Burst + 2)..($Burst + 4)]

    # --- 2. host-only obstacles ---
    Send host "commands obstacle add $digObstacle $buildObstacle"
    Send host "commands obstacle build Tile $realObstacle SandStone"

    # --- 3. bursts from the client ---
    foreach ($cell in $digCells) { Send client "dig $cell" }
    Send client "dig $digObstacle"
    Send client "dig $($open[$open.Count - 1])"                      # invalid: nothing solid (no-op, accepted)
    foreach ($cell in $buildCells) { Send client "build Ladder $cell SandStone" }
    Send client "build Ladder $buildObstacle SandStone"              # refused by the virtual obstacle
    Send client "build Ladder $realObstacle SandStone"               # refused by the host's own tile
    Send client "build Ladder $($solid[$solid.Count - 1]) SandStone" # invalid: inside rock (no-op)
    Send client ("ubuild Wire Copper " + ($wireCells -join ' '))
    foreach ($cell in $digCells[0..1]) { Send client "commands tool prioritize $cell 9" }
    foreach ($cell in $liquid | Select-Object -First 3) { Send client "commands tool mop $cell" }
    if ($buildings.Count -gt 0) {
        Send client "deconstruct $($buildings[0])"
        Send client "cancel $($buildings[0])"
        if ($buildings.Count -gt 1) {
            Send client "commands tool menudecon $($buildings[1])"
            Send client "commands tool menucancel $($buildings[1])"
        }
        Send client "commands tool prioritize $($buildings[0]) 7"
    }
    Send client "cancel $($digCells[$digCells.Count - 1])"
    foreach ($cell in $plants | Select-Object -First 2) {
        Send client "commands tool harvest $cell off"
        Send client "commands tool harvest $cell on"
    }
    if ($storage.Count -gt 0) { Send client "commands setting $($storage[0]) StorageFilterAdd Water" }
    Send client "commands setting $($open[$open.Count - 2]) Threshold 25"   # invalid: no building there
    if ($buildings.Count -gt 0) { Send client "commands setting $($buildings[0]) NoSuchSetting 1" }  # invalid: unsupported
    Send client 'commands flush'

    # --- 4. every command answered, nothing lost ---
    $deadline = (Get-Date).AddSeconds(30)
    do { Start-Sleep -Seconds 1; $cs = Invoke-Oni client 'commands' 20 } while ((Get-Date) -lt $deadline -and (Get-Field $cs 'pending') -ne '0')
    Start-Sleep -Seconds 2
    Invoke-Oni client 'commands c' 20 | Out-Null
    Invoke-Oni host 'commands h' 20 | Out-Null
    $cj = (Get-OniJson client 'commands_c').pipeline
    $hj = (Get-OniJson host 'commands_h').pipeline
    "CLIENT " + ($cj | ConvertTo-Json -Compress -Depth 4)
    "HOST " + ($hj | ConvertTo-Json -Compress -Depth 4)
    Check 'nothing pending' ($cj.pending -eq 0) "pending=$($cj.pending) oldest=$($cj.oldestPendingSeconds)s"
    Check 'nothing timed out or lost' ($cj.timedOut -eq 0 -and $cj.lost -eq 0 -and $cj.dropped -eq 0) "timedOut=$($cj.timedOut) lost=$($cj.lost) dropped=$($cj.dropped)"
    Check 'every sent command was settled' ($cj.sent -eq ($cj.accepted + $cj.partial + $cj.rejected + $cj.abandoned)) ("sent={0} accepted={1} partial={2} rejected={3} abandoned={4}" -f $cj.sent, $cj.accepted, $cj.partial, $cj.rejected, $cj.abandoned)
    Check 'host applied each command once' ($hj.applied -eq $cj.sent -and $hj.queued -eq 0) ("host applied={0} duplicates={1} lostSequences={2} client sent={3}" -f $hj.applied, $hj.duplicates, $hj.lostSequences, $cj.sent)
    Check 'refusals reached the client' (($cj.rejected + $cj.partial) -ge 3 -and $cj.rejectedCells -ge 3) ("rejected={0} partial={1} rejectedCells={2} last={3}" -f $cj.rejected, $cj.partial, $cj.rejectedCells, (($cj.lastRejections | ForEach-Object { "$($_.kind)#$($_.seq):$($_.reason)@$($_.cell)" }) -join ' '))
    Check 'no correction failed' ($cj.convergeFailed -eq 0) "converged=$($cj.converged) skipped=$($cj.convergeSkipped) linked=$($cj.linked) relinked=$($cj.relinked) linkMisses=$($cj.linkMisses)"

    # --- 5. cell by cell, then per entity ---
    Invoke-Oni host 'commands obstacle clear' 20 | Out-Null
    Start-Sleep -Seconds 6   # entity reconciliation brings the host-only tile to the client
    Invoke-Oni host "dumpc after $pod $Radius" 60 | Out-Null
    Invoke-Oni client "dumpc after $pod $Radius" 60 | Out-Null
    $hd = Get-OniJson host 'dump_after'; $cd = Get-OniJson client 'dump_after'
    $hostCells = @{}; foreach ($c in $hd.cells) { $hostCells[[int]$c.cell] = $c }
    $mismatch = 0; $lines = @()
    foreach ($c in $cd.cells) {
        $h = $hostCells[[int]$c.cell]
        if (-not $h) { continue }
        $hk = Get-CellKey $h; $ck = Get-CellKey $c
        if ($hk -ne $ck) { $mismatch++; if ($lines.Count -lt 25) { $lines += "  CELL {0}: host [{1}] client [{2}]" -f $c.cell, $hk, $ck } }
    }
    $lines
    Check 'cells match host and client' ($mismatch -eq 0) "mismatched cells=$mismatch of $($cd.cells.Count)"
    $after = @($cd.cells | Where-Object { [int]$_.cell -eq $digObstacle }) | Select-Object -First 1
    Check 'refused dig reverted on the client' (-not (Get-Layer $after 'DigPlacer')) "cell $digObstacle"
    $afterBuild = @($cd.cells | Where-Object { [int]$_.cell -eq $buildObstacle }) | Select-Object -First 1
    Check 'refused site removed on the client' (-not (Get-Layer $afterBuild 'Building')) "cell $buildObstacle"
    $afterReal = @($cd.cells | Where-Object { [int]$_.cell -eq $realObstacle }) | Select-Object -First 1
    $tileOnClient = Get-Layer $afterReal 'FoundationTile'
    Check 'refused ladder gone, host-only tile on the client' (-not (Get-Layer $afterReal 'Building') -and $tileOnClient -and $tileOnClient.state -eq 'complete') ("cell {0}: {1}" -f $realObstacle, (Get-CellKey $afterReal))
    $okBuilt = @($buildCells | Where-Object { $o = Get-Layer $hostCells[$_] 'Building'; $o -and $o.prefab -match 'Ladder' }).Count
    Check 'accepted sites exist on the host' ($okBuilt -eq $buildCells.Count) "$okBuilt of $($buildCells.Count)"

    Invoke-Oni host 'entities h' 120 | Out-Null
    Invoke-Oni client 'entities c' 120 | Out-Null
    Invoke-Oni client 'entdiff D:\oni-test\host\harness\entities_h.json D:\oni-test\client\harness\entities_c.json hc 150' 180 | Out-Null
    $report = 'D:\oni-test\client\harness\entdiff_hc.txt'
    $summary = if (Test-Path $report) { (Get-Content $report | Select-String 'ENTDIFF' | Select-Object -First 1).Line } else { 'ENTDIFF missing' }
    $summary
    Check 'per-entity divergence is zero' ((Get-Field $summary 'divergent') -eq '0') $summary

    # --- 6. legacy fallback and back ---
    Send host 'commands mode off'
    Start-Sleep -Seconds 2
    $c1 = Invoke-Oni client 'commands' 20
    Check 'client follows the switch to the legacy packets' ($c1 -match 'client enabled=False') ($c1 -replace '^.*=> ', '')
    Send client "dig $($solid[$solid.Count - 2])"
    Send host 'commands mode config'
    Start-Sleep -Seconds 2
    $c2 = Invoke-Oni client 'commands' 20
    Check 'client is back on the pipeline' ($c2 -match 'client enabled=True') ''
}
catch {
    $aborted = $true
    $script:Failures++
    Stop-OniTest $_.Exception.Message
}
finally {
    if (-not $aborted) {
        Stop-Instance client
        Stop-Instance host
        Stop-OniProcesses
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    }
    Save-Phase host 'end'; Save-Phase client 'end'
    foreach ($instance in 'host', 'client') {
        Select-String -Path "D:\oni-test\$instance\Player.log" -Pattern '\[Commands\]' -ErrorAction SilentlyContinue | Select-Object -Last 40 |
            ForEach-Object { $t = $_.Line.Trim(); "  LOG {0} :: {1}" -f $instance, $t.Substring(0, [Math]::Min(220, $t.Length)) }
    }
    if (-not (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) {
        Copy-Item $save "$run\warehouse.sav.after"
        Copy-Item "$run\warehouse.sav.before" $save -Force
        "save restored identical=" + ((Get-FileHash $save).Hash -eq (Get-FileHash "$run\warehouse.sav.before").Hash)
    } else { 'save NOT restored: ONI still running' }
    "ARTIFACTS $run"
    "RESULT failures=$script:Failures aborted=$aborted"
}
