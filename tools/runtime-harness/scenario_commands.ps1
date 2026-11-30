# M3 command pipeline on 188 (listen server, LAN, one host + one client), with the game paused so no duplicant changes the
# cells while they are compared. Default: the warehouse save, cells around the start world's printing pod. -Universe: a new
# shared universe (-Seed); the client claims the first free home and works there while the host views its own start world
# (BuildingDef.TryPlace / BuildPath used to refuse every cell outside the host's active world), on the pipeline and then on
# the legacy packets.
#  1. both sides report the pipeline on (the host sent PlayerCommandModePacket when the client was Ready);
#  2. host-only obstacles: virtual ones ("commands obstacle add") on a dig cell and a build cell, a real one ("commands
#     obstacle build": a finished tile only the host has) on another build cell;
#  3. the client issues bursts (the lines of a burst run in one frame, so each burst is one batched command): digs (with the
#     obstacle and a cell of air), ladders (with both obstacles and one in rock), a wire path, single-cell wire / liquid pipe
#     / gas pipe, prioritize, mop, deconstruct + cancel, menu deconstruct + menu cancel, cancel of its own dig, harvest off /
#     on, the dig tool's drag over a plant (the uproot travels with the dig command), side-screen settings (storage filter,
#     capacity, sweep-only, a setting on an empty cell, an unknown setting);
#  4. nothing pending, timed out or lost (sent = accepted + partial + rejected + abandoned), the host applied every command
#     once, the refusals reached the client with their reasons;
#  5. host and client dumps of the region match cell by cell (the object on every layer with its construction state,
#     priority, deconstruct / uproot / harvest marks, dig and mop markers; cells that already differed before the bursts are
#     reported apart), refused cells are reverted on the client, the host-only tile reached the client, per-entity diff 0;
#  6. legacy packets ("commands mode off"): the client digs, builds a ladder and a single wire cell (warehouse: the host one
#     wire cell too), both sides match; back to the pipeline ("commands mode config").
# Quits both, restores mods.json, the screen settings and (warehouse) the save; artifacts in D:\oni-test\runs\<time>-commands.
param([int]$Radius = 12, [int]$Burst = 6, [switch]$Universe, [int]$Seed = 424244, [string]$Colony = 'OTCommandsTest',
      [int]$WorldGenTimeoutSec = 1800, [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Get-Field([string]$Line, [string]$Name) { if ($Line -cmatch "(?:^|\s)$Name=(\S+)") { return $Matches[1] }; return '' }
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
# -Recurse: a subfolder left in harness\ made Remove-Item fail and commands.txt survive (an old "quit" replays at start).
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Recurse -Force -ErrorAction SilentlyContinue
}
function Save-Phase([string]$Phase) {
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$Phase-$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$Phase-$instance-Player.log" -ErrorAction SilentlyContinue
    }
}
function Short([string]$Text, [int]$Max = 220) { $t = ($Text -replace '^.*?=> ', '').Trim(); return $t.Substring(0, [Math]::Min($Max, $t.Length)) }
function Send([string]$Instance, [string]$Command) {
    $r = Invoke-Oni $Instance $Command 30
    "  {0}> {1} :: {2}" -f $Instance, $Command, (Short $r)
}
# The lines of a burst go into commands.txt in one write; the harness reads them in one poll and runs them in one frame.
function Send-Burst([string]$Instance, [string[]]$Commands, [string]$Label) {
    $Commands = @($Commands | Where-Object { $_ })
    if ($Commands.Count -eq 0) { "BURST $Label skipped (no cells)"; return }
    $before = (Get-OniResultLines $Instance).Count
    [IO.File]::AppendAllText("$script:OniRoot\$Instance\harness\commands.txt", (($Commands -join "`n") + "`n"), (New-Object Text.UTF8Encoding($false)))
    $last = Wait-OniResult $Instance ("\] " + [regex]::Escape($Commands[$Commands.Count - 1]) + " =>") $before 60
    if ($last -like 'TIMEOUT*') { "BURST $Label :: $last" }
    $lines = @(Get-OniResultLines $Instance)
    $frames = @($lines[$before..($lines.Count - 1)] | ForEach-Object { if ($_ -match '^\[([^\]]+)\]') { $Matches[1] } } | Select-Object -Unique)
    "BURST $Label ($($Commands.Count) lines, harness times $($frames -join ','))"
    for ($i = $before; $i -lt $lines.Count; $i++) { "  {0}> {1}" -f $Instance, (Short ($lines[$i] -replace '^\[[^\]]*\] ', '') 200) }
}
function Get-Dump([string]$Instance, [string]$Name, [int]$Center, [int]$R) {
    Invoke-Oni $Instance "dumpc $Name $Center $R" 60 | Out-Null
    return Get-OniJson $Instance "dump_$Name"
}
$script:Layers = 'Building', 'FoundationTile', 'ReplacementTile', 'DigPlacer', 'Wire', 'LiquidConduit', 'GasConduit', 'LogicWire',
    'Backwall', 'Plants', 'MopPlacer', 'WireTile', 'LiquidConduitTile', 'GasConduitTile', 'LogicWireTile'
function Get-Layer($Cell, [string]$Layer) { if ($null -ne $Cell -and $Cell.PSObject.Properties.Name -contains $Layer) { return $Cell.$Layer }; return $null }
function Test-Empty($Cell) {
    foreach ($l in $script:Layers) { if (Get-Layer $Cell $l) { return $false } }
    return $true
}
# One comparable line per cell: every layer object with its construction state, priority and marks.
function Get-CellKey($Cell) {
    if ($null -eq $Cell) { return '<no cell>' }
    $parts = @()
    foreach ($l in $script:Layers) {
        $o = Get-Layer $Cell $l
        if ($o) { $parts += ('{0}={1}/{2}/p{3}/d{4}/u{5}/h{6}/c{7}/w{8}/s{9}' -f $l, $o.prefab, $o.state, $o.prio, [bool]$o.deconstruct, [bool]$o.uproot, $o.harvest, $o.cap, $o.water, $o.sweepOnly) }
    }
    return ($parts -join ' ')
}
# Cells of the client dump whose key differs from the host dump (cells in $Skip are left out).
function Compare-Dumps($HostDump, $ClientDump, [hashtable]$Skip) {
    $h = @{}; foreach ($c in @($HostDump.cells)) { $h[[int]$c.cell] = $c }
    $cells = @(); $lines = @()
    foreach ($c in @($ClientDump.cells)) {
        $cell = [int]$c.cell
        if ($null -ne $Skip -and $Skip.ContainsKey($cell)) { continue }
        $hk = Get-CellKey $h[$cell]; $ck = Get-CellKey $c
        if ($hk -ne $ck) { $cells += $cell; if ($lines.Count -lt 20) { $lines += ("  CELL {0}: host [{1}] client [{2}]" -f $cell, $hk, $ck) } }
    }
    return @{ Count = $cells.Count; Cells = $cells; Lines = $lines; Total = @($ClientDump.cells).Count }
}
function Get-CellOf($Dump, [int]$Cell) { return @($Dump.cells | Where-Object { [int]$_.cell -eq $Cell }) | Select-Object -First 1 }
# Takes up to $Count cells of $From that are not in $Used yet, and marks them used.
function Select-Cells([int[]]$From, [int]$Count, [hashtable]$Used) {
    $out = @()
    foreach ($c in $From) { if ($out.Count -ge $Count) { break }; if (-not $Used.ContainsKey($c)) { $Used[$c] = $true; $out += $c } }
    return , $out
}
# Dumps every networked object on both sides (paused) and diffs them; Divergent = -1 when the report is missing.
function Invoke-EntDiff([string]$Tag) {
    $he = Invoke-Oni host "entities h$Tag" 120
    $ce = Invoke-Oni client "entities c$Tag" 120
    Invoke-Oni client "entdiff $script:OniRoot\host\harness\entities_h$Tag.json $script:OniRoot\client\harness\entities_c$Tag.json hc$Tag 150" 180 | Out-Null
    $report = "$script:OniRoot\client\harness\entdiff_hc$Tag.txt"
    $out = @("ENTITIES host: " + (Short $he 160), "ENTITIES client: " + (Short $ce 160))
    if (-not (Test-Path $report)) { return @{ Divergent = -1; Lines = $out + "ENTDIFF $Tag missing" } }
    $lines = @(Get-Content $report)
    $out += @($lines | Where-Object { $_ -match '^(ENTDIFF|  PREFAB)' } | Select-Object -First 12)
    $divergent = if ($lines.Count -gt 0 -and $lines[0] -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    return @{ Divergent = $divergent; Lines = $out }
}
function Set-HostPaused([bool]$Paused) {
    $s = Invoke-Oni host 'status' 20
    if (($s -match ' paused=True') -ne $Paused) { Invoke-Oni host 'toggle' 20 | Out-Null }
    $w = Wait-Status host (' paused=' + $Paused) 15
    Wait-Status client (' paused=' + $Paused) 15 | Out-Null
    return $w.Ok
}
function Wait-ClientMode([bool]$Enabled, [int]$TimeoutSec = 10) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $s = ''
    do { $s = Invoke-Oni client 'commands' 20; if ($s -match "client enabled=$Enabled") { break }; Start-Sleep -Milliseconds 500 } while ((Get-Date) -lt $deadline)
    return $s
}
# Waits until the client has nothing open, closed or pending.
function Wait-Settled([int]$TimeoutSec = 40) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $s = ''
    do {
        Start-Sleep -Seconds 1
        $s = Invoke-Oni client 'commands' 20
        $quiet = (Get-Field $s 'pending') -eq '0' -and (Get-Field $s 'batch') -eq '0' -and (Get-Field $s 'closed') -eq '0'
    } while ((Get-Date) -lt $deadline -and -not $quiet)
    return $s
}
function Get-Distance([int]$A, [int]$B) { $w = $script:Width; return [Math]::Abs(($A % $w) - ($B % $w)) + [Math]::Abs([Math]::Floor($A / $w) - [Math]::Floor($B / $w)) }
# Steps 2-6 around $Pod ($Tag names the dumps). -HostWire: the host also builds one wire cell over the legacy packets.
# -HostView W: the host keeps viewing world W (its camera stays put: moving it to the pod would switch its active world).
function Invoke-Battery([int]$Pod, [string]$Tag, [switch]$HostWire, [int]$HostView = -1) {
    if ($HostView -lt 0) { Send host "camera $Pod" }
    Send client "camera $Pod"
    # A built-up base may have no natural rock near the pod: the region grows (twice its radius, up to 40) until there is.
    $R = $Radius
    while ($true) {
        $hb = Get-Dump host "b$Tag" $Pod $R
        $cb = Get-Dump client "b$Tag" $Pod $R
        if ($null -eq $hb -or $null -eq $cb) { throw "region dumps missing ($Tag)" }
        $pre = Compare-Dumps $hb $cb $null
        "BEFORE ${Tag}: $($pre.Count) of $($pre.Total) cells already differ"
        $pre.Lines | Select-Object -First 6
        $skip = @{}; foreach ($x in $pre.Cells) { $skip[[int]$x] = $true }
        $byCell = @{}; foreach ($c in @($cb.cells)) { $byCell[[int]$c.cell] = $c }
        $cells = @($cb.cells | Where-Object { -not $skip.ContainsKey([int]$_.cell) } | Sort-Object { Get-Distance ([int]$_.cell) $Pod })
        $solid = @($cells | Where-Object { $_.solid -and (Test-Empty $_) -and $_.el -notmatch 'Unobtanium|Neutronium' } | ForEach-Object { [int]$_.cell })
        $open = @($cells | Where-Object { -not $_.solid -and (Test-Empty $_) -and $_.el -match '^(Oxygen|CarbonDioxide|Hydrogen|ContaminatedOxygen|Vacuum|ChlorineGas|Methane)$' } | ForEach-Object { [int]$_.cell })
        $liquid = @($cells | Where-Object { -not $_.solid -and (Test-Empty $_) -and $_.el -match 'Water|Brine|Oil|Ethanol|Petroleum' -and [double]$_.mass -lt 150 } |
            Where-Object { $below = $byCell[[int]$_.cell - $script:Width]; $below -and $below.solid } | ForEach-Object { [int]$_.cell })
        $seen = @{}; $buildings = @(); $storage = @(); $plants = @(); $harvestable = @()
        foreach ($c in $cells) {
            $o = Get-Layer $c 'Building'
            if ($o -and $o.state -eq 'complete' -and $o.netId -and $o.prefab -notmatch 'Headquarters|Telepad|Gravitas|Geyser|POI' -and -not $seen.ContainsKey("b$($o.netId)")) {
                $seen["b$($o.netId)"] = $true
                if ($o.prefab -match 'StorageLocker') { $storage += [int]$c.cell } else { $buildings += [int]$c.cell }
            }
            $p = Get-Layer $c 'Plants'
            if ($p -and -not $seen.ContainsKey("p$($p.netId)$(if (-not $p.netId) { $c.cell })")) {
                $seen["p$($p.netId)$(if (-not $p.netId) { $c.cell })"] = $true
                $ground = $byCell[[int]$c.cell - $script:Width]
                if ($null -ne $p.harvest) { $harvestable += [int]$c.cell } elseif ($ground -and $ground.solid -and (Test-Empty $ground)) { $plants += [int]$c.cell }
            }
        }
        # an uproot drag wants a plant on free ground; else the last harvestable one (also used for the harvest check if alone)
        if ($plants.Count -eq 0 -and $harvestable.Count -gt 0) { $plants = @($harvestable[$harvestable.Count - 1]); if ($harvestable.Count -gt 2) { $harvestable = @($harvestable[0..($harvestable.Count - 2)]) } }
        "CELLS ${Tag}: solid=$($solid.Count) open=$($open.Count) liquid=$($liquid.Count) buildings=$($buildings.Count) storage=$($storage.Count) plants=$($plants.Count) harvestable=$($harvestable.Count)"
        if (($solid.Count -ge $Burst + 5 -and $open.Count -ge $Burst + 14) -or $R -ge 40) { break }
        $R = [Math]::Min(40, $R * 2)
        "GROW ${Tag}: radius $R"
    }
    if ($solid.Count -lt $Burst + 5 -or $open.Count -lt $Burst + 14) { throw "not enough free cells around the pod $Pod (radius $R)" }
    $openSet = @{}; foreach ($x in $open) { $openSet[$x] = $true }
    $used = @{}
    $uproot = if ($plants.Count -gt 0) { $plants[0] } else { -1 }
    $uprootGround = -1
    if ($uproot -ge 0) { $g = $byCell[$uproot - $script:Width]; if ($g -and $g.solid -and (Test-Empty $g) -and -not $skip.ContainsKey([int]$g.cell)) { $uprootGround = [int]$g.cell; $used[$uprootGround] = $true } }
    $harvestCells = @($harvestable | Select-Object -First 2)
    $path = @()
    foreach ($x in $open) { if ($openSet.ContainsKey($x + 1) -and $openSet.ContainsKey($x + 2)) { $path = @($x, ($x + 1), ($x + 2)); break } }
    foreach ($x in $path) { $used[$x] = $true }
    $digCells = Select-Cells $solid $Burst $used
    $digObstacle = (Select-Cells $solid 1 $used)[0]; $rock = (Select-Cells $solid 1 $used)[0]; $legacyDig = (Select-Cells $solid 1 $used)[0]
    $buildCells = Select-Cells $open $Burst $used
    $buildObstacle = (Select-Cells $open 1 $used)[0]; $realObstacle = (Select-Cells $open 1 $used)[0]; $air = (Select-Cells $open 1 $used)[0]
    $single = Select-Cells $open 3 $used
    # a storage locker (1x2, on a floor) only the host builds; the entity reconciliation brings it to the client, whose
    # side-screen settings on it are the valid ones of the settings burst
    $locker = -1
    foreach ($x in $open) { $below = $byCell[$x - $script:Width]; if (-not $used.ContainsKey($x) -and $openSet.ContainsKey($x + $script:Width) -and -not $used.ContainsKey($x + $script:Width) -and $below -and $below.solid) { $locker = $x; $used[$x] = $true; $used[$x + $script:Width] = $true; break } }
    $empty = (Select-Cells $open 1 $used)[0]; $legacyBuild = (Select-Cells $open 1 $used)[0]; $legacyWire = (Select-Cells $open 1 $used)[0]; $hostCell = (Select-Cells $open 1 $used)[0]
    "PICK ${Tag}: dig=[$($digCells -join ',')] obstacle=$digObstacle rock=$rock ladders=[$($buildCells -join ',')] virtual=$buildObstacle real=$realObstacle air=$air path=[$($path -join ',')] single=[$($single -join ',')] uproot=$uproot/$uprootGround harvest=[$($harvestCells -join ',')] buildings=[$($buildings | Select-Object -First 3)] storage=[$($storage | Select-Object -First 1)]"

    # --- 2. host-only obstacles; 3. bursts from the client ---
    if ($locker -ge 0) {
        $built = Invoke-Oni host "commands obstacle build StorageLocker $locker SandStone" 30
        "  host> host-only locker: " + (Short $built 120)
        if ($built -notmatch 'host-only') { $locker = -1 }
    }
    if ($locker -ge 0) {
        $t0 = Get-Date; $box = $null
        do { $d = Get-Dump client "k$Tag" $locker 0; $box = Get-Layer (@($d.cells) | Select-Object -First 1) 'Building'; if ($box -and $box.prefab -match 'StorageLocker') { break }; $box = $null; Start-Sleep -Seconds 2 } while (((Get-Date) - $t0).TotalSeconds -lt 60)
        Check "$Tag host-only storage locker reached the client" ($null -ne $box) ("cell {0} after {1:N0}s" -f $locker, ((Get-Date) - $t0).TotalSeconds)
        if ($null -eq $box) { $locker = -1 } else { $storage = @($locker) + $storage }
    } else { 'INFO no floor for a storage locker: valid side-screen settings only if the region has one' }
    # the obstacles last: while waiting for the locker the reconciliation would bring the host tile to the client as well
    Send host "commands obstacle add $digObstacle $buildObstacle"
    Send host "commands obstacle build Tile $realObstacle SandStone"
    Send-Burst client (@($digCells | ForEach-Object { "dig $_" }) + @("dig $digObstacle", "dig $air")) 'dig'
    Send-Burst client (@($buildCells | ForEach-Object { "build Ladder $_ SandStone" }) + @("build Ladder $buildObstacle SandStone", "build Ladder $realObstacle SandStone", "build Ladder $rock SandStone")) 'build'
    $utility = @("ubuild Wire Copper $($single[0])", "ubuild LiquidConduit SandStone $($single[1])", "ubuild GasConduit SandStone $($single[2])")
    if ($path.Count -eq 3) { $utility = @("ubuild Wire Copper $($path -join ' ')") + $utility }
    Send-Burst client $utility 'utility'
    Send-Burst client @("commands tool prioritize $($digCells[0]) 9", "commands tool prioritize $($digCells[1]) 9", "commands tool prioritize $($buildCells[0]) 8") 'prioritize'
    Send-Burst client @($liquid | Select-Object -First 3 | ForEach-Object { "commands tool mop $_" }) 'mop'
    if ($buildings.Count -gt 0) { Send-Burst client @("deconstruct $($buildings[0])", "cancel $($buildings[0])", "commands tool prioritize $($buildings[0]) 7") 'deconstruct+cancel' }
    if ($buildings.Count -gt 1) { Send-Burst client @("commands tool menudecon $($buildings[1])", "commands tool menucancel $($buildings[1])") 'menu deconstruct+cancel' }
    if ($buildings.Count -gt 2) { Send-Burst client @("commands tool menudecon $($buildings[2])") 'menu deconstruct (kept)' }
    Send-Burst client @("cancel $($digCells[$digCells.Count - 1])") 'cancel own dig'
    Send-Burst client @($harvestCells | ForEach-Object { "commands tool harvest $_ off" }) 'harvest off'
    if ($harvestCells.Count -gt 1) { Send-Burst client @("commands tool harvest $($harvestCells[1]) on") 'harvest on' }
    if ($uproot -ge 0) { Send-Burst client @("commands tool dig $uproot", $(if ($uprootGround -ge 0) { "commands tool dig $uprootGround" })) 'dig drag over a plant' }
    $settings = @()
    if ($storage.Count -gt 0) { $settings += @("commands setting $($storage[0]) StorageFilterAdd Water", "commands setting $($storage[0]) Capacity 12345", "commands setting $($storage[0]) StorageSweepOnly 1") }
    $settings += "commands setting $empty Threshold 25"
    if ($buildings.Count -gt 0) { $settings += "commands setting $($buildings[0]) NoSuchSetting 1" }
    Send-Burst client $settings 'settings'
    Send client 'commands flush'
    if ($HostView -ge 0) {
        Invoke-Oni host "immigration hv$Tag" 20 | Out-Null
        $view = [int](Get-OniJson host "immigration_hv$Tag").activeWorld
        Check "$Tag host still views w$HostView after the bursts" ($view -eq $HostView) "activeWorld=$view"
    }

    # --- 4. every command answered, nothing lost ---
    $cs = Wait-Settled 40
    Start-Sleep -Seconds 1
    Invoke-Oni client "commands c$Tag" 20 | Out-Null
    Invoke-Oni host "commands h$Tag" 20 | Out-Null
    $cj = (Get-OniJson client "commands_c$Tag").pipeline
    $hj = (Get-OniJson host "commands_h$Tag").pipeline
    "COUNTS ${Tag}: sent={0} accepted={1} partial={2} rejected={3} timedOut={4} abandoned={5} dropped={6} lost={7} rejectedCells={8} correctedCells={9} resent={10} maxRtt={11}ms" -f $cj.sent, $cj.accepted, $cj.partial, $cj.rejected, $cj.timedOut, $cj.abandoned, $cj.dropped, $cj.lost, $cj.rejectedCells, $cj.correctedCells, $cj.resent, $cj.maxRttMs
    "CLIENT ${Tag}: converged={0} skipped={1} failed={2} linked={3} relinked={4} linkMisses={5}" -f $cj.converged, $cj.convergeSkipped, $cj.convergeFailed, $cj.linked, $cj.relinked, $cj.linkMisses
    "HOST ${Tag}: applied={0} accepted={1} partial={2} rejected={3} refusedCells={4} forwardedCells={5} duplicates={6} lostSequences={7} queued={8} kinds={9}" -f $hj.applied, $hj.accepted, $hj.partial, $hj.rejected, $hj.refusedCells, $hj.forwardedCells, $hj.duplicates, $hj.lostSequences, $hj.queued, ($hj.kinds | ConvertTo-Json -Compress)
    $rej = @($cj.lastRejections)
    $rej | ForEach-Object { "  REJECTION {0}#{1} {2} {3}/{4} {5} cell={6} {7}" -f $_.kind, $_.seq, $_.status, $_.rejectedCells, $_.entries, $_.reason, $_.cell, $_.text }
    Check "$Tag nothing pending" ($cj.pending -eq 0) "pending=$($cj.pending) oldest=$($cj.oldestPendingSeconds)s"
    Check "$Tag nothing timed out or lost" ($cj.timedOut -eq 0 -and $cj.lost -eq 0 -and $cj.dropped -eq 0) "timedOut=$($cj.timedOut) lost=$($cj.lost) dropped=$($cj.dropped)"
    Check "$Tag every sent command was settled" ($cj.sent -gt 0 -and $cj.sent -eq ($cj.accepted + $cj.partial + $cj.rejected + $cj.abandoned)) ("sent={0} = accepted {1} + partial {2} + rejected {3} + abandoned {4}" -f $cj.sent, $cj.accepted, $cj.partial, $cj.rejected, $cj.abandoned)
    Check "$Tag host applied each command once" ($hj.applied -eq $cj.sent -and $hj.queued -eq 0 -and $hj.lostSequences -eq 0) ("host applied={0} queued={1} lostSequences={2} client sent={3}" -f $hj.applied, $hj.queued, $hj.lostSequences, $cj.sent)
    $digRej = @($rej | Where-Object { $_.kind -eq 'dig' -and $_.status -eq 'Partial' -and [int]$_.rejectedCells -eq 1 -and [int]$_.cell -eq $digObstacle })
    Check "$Tag dig burst: only the obstacle cell refused" ($digRej.Count -eq 1) "Partial 1/$($Burst + 2) at $digObstacle expected"
    $buildRej = @($rej | Where-Object { $_.kind -eq 'build' -and $_.status -eq 'Partial' -and [int]$_.rejectedCells -eq 2 })
    Check "$Tag build burst: the virtual obstacle and the host tile refused" ($buildRej.Count -eq 1) "Partial 2/$($Burst + 3) expected"
    $setRej = @($rej | Where-Object { $_.kind -eq 'setting' -and $_.status -eq 'Rejected' })
    $wantSet = if ($buildings.Count -gt 0) { 2 } else { 1 }
    Check "$Tag invalid settings refused" ($setRej.Count -eq $wantSet) (($setRej | ForEach-Object { "$($_.reason)@$($_.cell)" }) -join ' ')
    $other = @($rej | Where-Object { $_.kind -notmatch '^(dig|build|setting)$' })
    Check "$Tag no other refusals" ($other.Count -eq 0) (($other | ForEach-Object { "$($_.kind)#$($_.seq):$($_.reason)@$($_.cell)" }) -join ' ')
    Check "$Tag no correction failed" ($cj.convergeFailed -eq 0) "converged=$($cj.converged) linkMisses=$($cj.linkMisses)"

    # --- 5. the host-only tile reaches the client; cell by cell; per entity ---
    Send host 'commands obstacle clear'
    $t0 = Get-Date; $tile = $null
    do {
        $d = Get-Dump client "t$Tag" $realObstacle 0
        $tile = Get-Layer (@($d.cells) | Select-Object -First 1) 'FoundationTile'
        if ($tile) { break }
        Start-Sleep -Seconds 2
    } while (((Get-Date) - $t0).TotalSeconds -lt 60)
    Check "$Tag host-only tile reached the client" ($null -ne $tile -and $tile.state -eq 'complete') ("after {0:N0}s" -f ((Get-Date) - $t0).TotalSeconds)
    $ha = Get-Dump host "a$Tag" $Pod $R
    $ca = Get-Dump client "a$Tag" $Pod $R
    $post = Compare-Dumps $ha $ca $skip
    $post.Lines
    Check "$Tag cells match host and client" ($post.Count -eq 0) "mismatched=$($post.Count) of $($post.Total) (left out: $($pre.Count) that differed before)"
    $hc = @{}; foreach ($c in @($ha.cells)) { $hc[[int]$c.cell] = $c }
    $cc = @{}; foreach ($c in @($ca.cells)) { $cc[[int]$c.cell] = $c }
    $okDig = @($digCells[0..($digCells.Count - 2)] | Where-Object { Get-Layer $hc[$_] 'DigPlacer' }).Count
    Check "$Tag accepted digs exist on the host, the cancelled one is gone" ($okDig -eq $digCells.Count - 1 -and -not (Get-Layer $hc[$digCells[$digCells.Count - 1]] 'DigPlacer') -and -not (Get-Layer $cc[$digCells[$digCells.Count - 1]] 'DigPlacer')) "$okDig of $($digCells.Count - 1)"
    Check "$Tag refused dig reverted on the client" (-not (Get-Layer $cc[$digObstacle] 'DigPlacer') -and -not (Get-Layer $hc[$digObstacle] 'DigPlacer')) "cell $digObstacle"
    $okBuilt = @($buildCells | Where-Object { $o = Get-Layer $hc[$_] 'Building'; $o -and $o.prefab -match 'Ladder' }).Count
    Check "$Tag accepted sites exist on the host" ($okBuilt -eq $buildCells.Count) "$okBuilt of $($buildCells.Count)"
    Check "$Tag refused site removed on the client" (-not (Get-Layer $cc[$buildObstacle] 'Building')) "cell $buildObstacle :: $(Get-CellKey $cc[$buildObstacle])"
    Check "$Tag refused ladder gone, the host tile in its place (a tile sits on the Building layer too)" ((Get-CellKey $cc[$realObstacle]) -notmatch 'Ladder' -and (Get-Layer $cc[$realObstacle] 'FoundationTile')) ("cell {0}: {1}" -f $realObstacle, (Get-CellKey $cc[$realObstacle]))
    foreach ($u in @(@($single[0], 'Wire'), @($single[1], 'LiquidConduit'), @($single[2], 'GasConduit'))) {
        $hk = Get-CellKey $hc[[int]$u[0]]; $ck = Get-CellKey $cc[[int]$u[0]]
        Check "$Tag single-cell $($u[1]) on both sides" ($hk -match $u[1] -and $hk -eq $ck) "cell $($u[0]): host [$hk] client [$ck]"
    }
    if ($path.Count -eq 3) { Check "$Tag wire path on both sides" (@($path | Where-Object { (Get-CellKey $hc[$_]) -match 'Wire' -and (Get-CellKey $hc[$_]) -eq (Get-CellKey $cc[$_]) }).Count -eq 3) "cells $($path -join ',')" }
    if ($uproot -ge 0) {
        $hp = Get-Layer $hc[$uproot] 'Plants'; $cp = Get-Layer $cc[$uproot] 'Plants'
        Check "$Tag dig drag over a plant: marked for uproot on both" ($hp -and $hp.uproot -and $cp -and $cp.uproot) ("cell {0} {1}: host uproot={2} client uproot={3}; ground dig host={4}" -f $uproot, $hp.prefab, $hp.uproot, $cp.uproot, [bool](Get-Layer $hc[$uprootGround] 'DigPlacer'))
    } else { 'INFO no plant on free ground in the region: dig over plants not tested here' }
    if ($harvestCells.Count -gt 0) {
        $h0 = Get-Layer $hc[$harvestCells[0]] 'Plants'; $c0 = Get-Layer $cc[$harvestCells[0]] 'Plants'
        Check "$Tag harvest off on both" ($h0 -and $h0.harvest -eq $false -and $c0 -and $c0.harvest -eq $false) "cell $($harvestCells[0]) host=$($h0.harvest) client=$($c0.harvest)"
    } else { 'INFO no harvestable plant in the region' }
    if ($storage.Count -gt 0) {
        $hs = Get-Layer $hc[$storage[0]] 'Building'; $cs = Get-Layer $cc[$storage[0]] 'Building'
        Check "$Tag storage settings applied on both (filter Water, capacity 12345, sweep only)" ($hs -and $hs.water -and [double]$hs.cap -eq 12345 -and $hs.sweepOnly -and $cs -and $cs.water -and [double]$cs.cap -eq 12345 -and $cs.sweepOnly) ("cell {0}: host [{1}] client [{2}]" -f $storage[0], (Get-CellKey $hc[$storage[0]]), (Get-CellKey $cc[$storage[0]]))
    }
    if ($buildings.Count -gt 2) { Check "$Tag menu deconstruct kept on both" ((Get-Layer $hc[$buildings[2]] 'Building').deconstruct -and (Get-Layer $cc[$buildings[2]] 'Building').deconstruct) "cell $($buildings[2])" }
    $e = Invoke-EntDiff $Tag
    $e.Lines
    Check "$Tag per-entity divergence is zero" ($e.Divergent -eq 0) "divergent=$($e.Divergent)"

    # --- 6. legacy packets and back ---
    Send host 'commands mode off'
    $c1 = Wait-ClientMode $false
    Check "$Tag client follows the switch to the legacy packets" ($c1 -match 'client enabled=False') (Short $c1 80)
    $sentBefore = [int](Get-Field $c1 'sent')
    Send-Burst client @("dig $legacyDig", "build Ladder $legacyBuild SandStone", "ubuild Wire Copper $legacyWire") 'legacy'
    if ($HostWire) { Send-Burst host @("ubuild Wire Copper $hostCell") 'host single wire' }
    Start-Sleep -Seconds 4
    $hl = Get-Dump host "l$Tag" $Pod $R
    $cl = Get-Dump client "l$Tag" $Pod $R
    $hc = @{}; foreach ($c in @($hl.cells)) { $hc[[int]$c.cell] = $c }
    $cc = @{}; foreach ($c in @($cl.cells)) { $cc[[int]$c.cell] = $c }
    $legacy = @(@($legacyDig, 'DigPlacer'), @($legacyBuild, 'Ladder'), @($legacyWire, 'Wire'))
    if ($HostWire) { $legacy += , @($hostCell, 'Wire') }
    foreach ($l in $legacy) {
        $hk = Get-CellKey $hc[[int]$l[0]]; $ck = Get-CellKey $cc[[int]$l[0]]
        Check "$Tag legacy $($l[1]) at $($l[0]) on both sides" ($hk -match $l[1] -and $hk -eq $ck) "host [$hk] client [$ck]"
    }
    $c2 = Invoke-Oni client 'commands' 20
    Check "$Tag legacy actions sent no command" ([int](Get-Field $c2 'sent') -eq $sentBefore) "sent $sentBefore -> $(Get-Field $c2 'sent')"
    $postL = Compare-Dumps $hl $cl $skip
    $postL.Lines | Select-Object -First 8
    Check "$Tag cells match after the legacy actions" ($postL.Count -eq 0) "mismatched=$($postL.Count) of $($postL.Total)"
    Send host 'commands mode config'
    $c3 = Wait-ClientMode $true
    Check "$Tag client is back on the pipeline" ($c3 -match 'client enabled=True') ''
}

$mode = if ($Universe) { "universe seed=$Seed colony=$Colony" } else { 'warehouse' }
"MODE $mode radius=$Radius burst=$Burst"
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-commands'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
$save = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav"
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
"SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save) -join ' | ')
if ($Universe) {
    Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
} else { Copy-Item $save "$run\warehouse.sav.before" }
try {
    # --- 1. join; the pipeline is on for the client ---
    if ($Universe) {
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
        Start-OniInstance host
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
        $t0 = Get-Date
        $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
        if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed after $([int]((Get-Date) - $t0).TotalSeconds) s: $hosting" }
        "HOST HOSTING after {0:N0}s" -f ((Get-Date) - $t0).TotalSeconds
        "DIALOGS host: " + (Short (Invoke-Oni host 'dialogs close' 20))
        Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = 'first,random' }
        Start-OniInstance client
        if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
        $c = Wait-Status client 'client=InGame' 600
        "CLIENT IN GAME after {0:N0}s" -f $c.Seconds
        if (-not $c.Ok) { throw 'client did not get into the game' }
        "DIALOGS client: " + (Short (Invoke-Oni client 'dialogs close' 20))
        $deadline = (Get-Date).AddSeconds(180); $claims = $null
        do { Start-Sleep -Seconds 2; Invoke-Oni client 'claims c0' 20 | Out-Null; $claims = Get-OniJson client 'claims_c0' } while ((Get-Date) -lt $deadline -and $claims.phase -ne 'HasHome')
        if ($claims.phase -ne 'HasHome') { throw "client got no home: phase=$($claims.phase) last=$($claims.last)" }
        $clientHome = [int]$claims.home
        "CLIENT HOME w$clientHome"
    } else {
        foreach ($instance in 'host', 'client') {
            Start-OniInstance $instance
            if (-not (Wait-OniReady $instance 90)) { throw "$instance harness not ready within 90 s (dev mod not loaded?)" }
            $pattern = if ($instance -eq 'host') { 'inSession=True.*inGame=True' } else { 'client=InGame' }
            $r = Wait-Status $instance $pattern 300
            "{0} READY after {1:N0}s: {2}" -f $instance.ToUpper(), $r.Seconds, (Short $r.Status 160)
            if (-not $r.Ok) { throw "$instance did not get into the game" }
        }
    }
    Start-Sleep -Seconds 3
    if (-not (Set-HostPaused $true)) { 'INFO host did not report a pause' }
    $hs = Invoke-Oni host 'status' 20
    $script:Width = [int](((Get-Field $hs 'grid') -split 'x')[0])
    $c0 = Wait-ClientMode $true
    $h0 = Invoke-Oni host 'commands' 20
    "COMMANDS client: " + (Short $c0 160)
    "COMMANDS host: " + (Short $h0 160)
    Check 'client was told to use the pipeline' ($c0 -match 'client enabled=True') ''
    Check 'host pipeline is on' ($h0 -match 'host enabled=True') ''

    if ($Universe) {
        # The client works on its own home; the host keeps viewing its start world.
        Send client "immigration view $clientHome"
        Invoke-Oni client 'worlds cw' 30 | Out-Null
        $homeWorld = @((Get-OniJson client 'worlds_cw').worlds | Where-Object { [int]$_.world -eq $clientHome }) | Select-Object -First 1
        if (-not $homeWorld -or @($homeWorld.podCells).Count -eq 0) { throw "no printing pod on the client home w$clientHome" }
        Invoke-Oni host 'immigration hv' 20 | Out-Null
        $hostView = [int](Get-OniJson host 'immigration_hv').activeWorld
        Check 'host views another world than the client home' ($hostView -ne $clientHome) "host activeWorld=$hostView client home=$clientHome"
        Invoke-Battery ([int]$homeWorld.podCells[0]) 'u' -HostView $hostView
        Invoke-Oni host 'immigration hv2' 20 | Out-Null
        $hostView2 = [int](Get-OniJson host 'immigration_hv2').activeWorld
        Check 'host view unchanged by the commands' ($hostView2 -eq $hostView) "activeWorld=$hostView2"
    } else {
        Invoke-Oni host 'worlds w' 30 | Out-Null
        $start = @((Get-OniJson host 'worlds_w').worlds | Where-Object { $_.start -and $_.pods -gt 0 }) | Select-Object -First 1
        if (-not $start) { throw 'no start world with a printing pod' }
        Invoke-Battery ([int]$start.podCells[0]) 'w' -HostWire
    }
}
catch {
    $aborted = $true
    $script:Failures++
    Stop-OniTest $_.Exception.Message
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
    # Stop-OniTest (abort) kills the instances; wait until they are gone before the save and the screen settings come back.
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 1 }
    Save-Phase 'end'
    foreach ($instance in 'host', 'client') {
        $log = "$script:OniRoot\$instance\Player.log"
        $n = @(Select-String -Path $log -Pattern '\[Commands\]' -ErrorAction SilentlyContinue).Count
        $ex = @(Select-String -Path $log -Pattern 'Exception' -ErrorAction SilentlyContinue).Count
        "LOG $instance [Commands] lines=$n exceptionLines=$ex"
        Select-String -Path $log -Pattern '\[Commands\].*(fail|Fail|threw|Gave up|No answer|never arrived|Dropped)|Exception' -ErrorAction SilentlyContinue | Select-Object -First 8 |
            ForEach-Object { "  LOG {0} :: {1}" -f $instance, (Short $_.Line 240) }
    }
    if (-not $Universe) {
        if (-not (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) {
            Copy-Item $save "$run\warehouse.sav.after"
            Copy-Item "$run\warehouse.sav.before" $save -Force
            "save restored identical=" + ((Get-FileHash $save).Hash -eq (Get-FileHash "$run\warehouse.sav.before").Hash)
        } else { 'save NOT restored: ONI still running' }
    }
    "SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore) -join ' | ')
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
