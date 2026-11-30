# Per-world printing pods on 188 (plan D4), driven by the TestHarness "immigration" command (open/pick/reject press the real
# screen buttons). The host generates a new universe without clicks and hosts it (listen server; -Server: dedicated); the
# client joins and claims the first fresh home (ONI_TOGETHER_AUTO_CLAIM=first,random). Homes come from the host's claim
# data, never by name or count.
#  1. every home has a pod and its own timer; the start world took vanilla's global timer and runs on a listen server (halts
#     while unclaimed on a dedicated one); unclaimed homes halt; the global timer mirrors the start world; SCHEDULE logs the
#     vanilla interval table.
#  2. the client copies the host's values; its home restarted at the first interval; claimed homes tick on their own.
#  3. printables at the client home only. Notification rule (owner decision): only the home's owner and players viewing that
#     world get the "printables available" notification; the pod's status item stays for everyone (":quiet" copy). The
#     client opens its pod and the host locks the client's cards; on a listen server the host opens the start world's pod
#     at the same time (two screens, two option sets).
#  4. the client prints at its home (only that world is consumed), the host prints at the start world, the client rejects
#     its next printables; both sides count the new duplicants; the host delivers a critter care package at the start
#     world ("immigration package", -PackageCritter) and runs a few seconds: the critter exists once on each side (the
#     host's); per-entity diff 0.
#  5. printables left open at the client home, save, quit, reload: the save holds every home's timer as before, no second
#     migration; the client rejoins, gets every home's state and prints the kept printables; per-entity diff 0.
#  6. switch (-SkipSwitch skips): reload with ONI_TOGETHER_PER_WORLD_IMMIGRATION=0, vanilla's shared timer continues from
#     the start world and one print ends the printables of every pod; save; reload per-world: the start world takes the
#     shared timer again, the other homes keep their per-world timers.
# -SharedImmigration: a new universe on vanilla's shared timer. -OldSave <path>: a shared-universe save written before
# per-world pods (with -Server for a dedicated-server save: the empty server stays paused, so the timers hold still): its
# global timer is read with the shared timer, then per world the start world inherits it, other homes start at the first
# interval, the client joins and copies the host, and a reload keeps the migrated data. Ends by quitting both, restoring
# mods.json and the screen settings; artifacts go to D:\oni-test\runs\<time>-immigration.
param([int]$Seed = 424244, [string]$Colony = 'OTImmigrationTest', [int]$WorldGenTimeoutSec = 1800, [switch]$Server,
      [switch]$SharedImmigration, [switch]$SkipReload, [switch]$SkipSwitch, [string]$OldSave = '',
      [string]$PackageCritter = 'SquirrelBaby', [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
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
# -Recurse: a subfolder left in harness\ made Remove-Item fail and commands.txt survive.
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Recurse -Force -ErrorAction SilentlyContinue
}
function Get-PrefabCount($Census, [string]$Prefab) {
    if ($null -eq $Census -or $null -eq $Census.prefabs) { return -1 }
    $row = $Census.prefabs.$Prefab; if ($null -eq $row) { return 0 }; return [int]@($row)[0]
}
function Get-Field([string]$Line, [string]$Name) { if ($Line -match "$Name=(\S+)") { return $Matches[1] }; return '' }
function Count-Log([string]$Instance, [string]$Pattern) {
    return @(Select-String -Path "$script:OniRoot\$Instance\Player.log" -Pattern $Pattern -ErrorAction SilentlyContinue).Count
}
function Show-LogLines([string]$Instance, [string]$Pattern, [int]$Max) {
    @(Select-String -Path "$script:OniRoot\$Instance\Player.log" -Pattern $Pattern -ErrorAction SilentlyContinue | Select-Object -First $Max) |
        ForEach-Object { $t = $_.Line.Trim(); "  LOG {0}: {1}" -f $Instance, $t.Substring(0, [Math]::Min(260, $t.Length)) }
}
# Both harness folders and Player.logs of a phase (every launch rewrites Player.log) into this run's folder.
function Save-Phase([string]$Phase) {
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$Phase-$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$Phase-$instance-Player.log" -ErrorAction SilentlyContinue
    }
}
# Dumps every networked object on both sides (paused) and diffs them; Divergent = -1 when the report is missing.
function Invoke-EntDiff([string]$Tag) {
    $he = Invoke-Oni host "entities h$Tag" 120
    $ce = Invoke-Oni client "entities c$Tag" 120
    Invoke-Oni client "entdiff $script:OniRoot\host\harness\entities_h$Tag.json $script:OniRoot\client\harness\entities_c$Tag.json hc$Tag 150" 180 | Out-Null
    $report = "$script:OniRoot\client\harness\entdiff_hc$Tag.txt"
    $out = @("ENTITIES host: " + ($he -replace '^.*=> ', ''), "ENTITIES client: " + ($ce -replace '^.*=> ', ''))
    if (-not (Test-Path $report)) { return @{ Divergent = -1; Lines = $out + "ENTDIFF $Tag missing" } }
    $lines = @(Get-Content $report)
    $out += @($lines | Where-Object { $_ -match '^(ENTDIFF|  PREFAB)' } | Select-Object -First 16)
    $divergent = if ($lines.Count -gt 0 -and $lines[0] -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    return @{ Divergent = $divergent; Lines = $out }
}
function Stop-Both([switch]$HostOnly) {
    if (-not $HostOnly) { Invoke-Oni client 'quit' 15 | Out-Null }
    Invoke-Oni host 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
    Stop-OniProcesses
}
# Host loads a save ($Env: ONI_TOGETHER_AUTO=host|path|ip|port and other one-shot variables) and hosts it.
function Start-Host([hashtable]$Env, [string]$Phase) {
    Clear-OniHarness host; Clear-OniHarness client
    Set-OniEnv host $Env
    $t = Get-Date
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw "host harness not ready ($Phase)" }
    $r = Wait-Status host 'inSession=True.*inGame=True' 600
    "HOST LOADED ($Phase) after {0:N0}s: {1}" -f ((Get-Date) - $t).TotalSeconds, $r.Status
    if (-not $r.Ok) { throw "host did not load the save ($Phase)" }
    "DIALOGS host: " + ((Invoke-Oni host 'dialogs close' 20) -replace '^.*=> ', '')
}
function Join-Client([hashtable]$Env, [string]$Phase) {
    if ($null -ne $Env) { Set-OniEnv client $Env }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw "client harness not ready ($Phase)" }
    $c = Wait-Status client 'client=InGame' 600
    "CLIENT IN GAME ($Phase) after {0:N0}s" -f $c.Seconds
    if (-not $c.Ok) { throw "client did not get into the game ($Phase)" }
    "DIALOGS client: " + ((Invoke-Oni client 'dialogs close' 20) -replace '^.*=> ', '')
}
# The pod of $World with printables notifies this side ($Expect) or shows the status item's quiet copy. Polls a few frames:
# Telepad.Update swaps the status item on its next frame.
function Wait-Notes([string]$Instance, [string]$Name, [int]$World, [bool]$Expect) {
    $status = if ($Expect) { 'NewDuplicantsAvailable' } else { 'NewDuplicantsAvailable:quiet' }
    $w = Wait-Pods $Instance $Name { param($j) $q = Get-Pod $j $World; $null -ne $q -and $q.status -eq $status -and (([int]$q.notified -gt 0) -eq $Expect) } 10
    $p = Get-Pod $w.Json $World
    $what = if ($Expect) { 'gets' } else { 'does not get' }
    Check "$Instance $what the printables notification of w$World" ($w.Ok -and $null -ne $p -and [bool]$p.notifies -eq $Expect) ("status={0} notified={1} notifies={2} localHome={3} activeWorld={4}" -f $p.status, $p.notified, $p.notifies, $w.Json.localHome, $w.Json.activeWorld)
}
# Saved per-world data of a JSON (immigration NAME) as world -> @{ time; available; spawnIdx }.
function Get-SavedPods($Json) {
    $map = @{}
    $saved = $Json.saved
    if ($null -eq $saved) { return $map }
    $ids = @($saved.worldIds); $times = @($saved.timeRemaining); $idx = @($saved.spawnIdx); $avail = @($saved.availableWorldIds | ForEach-Object { [int]$_ })
    for ($i = 0; $i -lt $ids.Count; $i++) { $map[[int]$ids[$i]] = @{ time = [double]$times[$i]; available = ($avail -contains [int]$ids[$i]); spawnIdx = [int]$idx[$i] } }
    return $map
}
# Homes of $Before (a paused snapshot) whose saved data in $After differs (time within 0.5 s).
function Compare-Saved($Before, $After, [int[]]$Skip = @()) {
    $saved = Get-SavedPods $After
    $diffs = @()
    foreach ($p in @($Before.worlds)) {
        $w = [int]$p.world
        if ($Skip -contains $w) { continue }
        $s = $saved[$w]
        if ($null -eq $s) { $diffs += "w$w not saved"; continue }
        if ($s.available -ne [bool]$p.available -or $s.spawnIdx -ne [int]$p.spawnIdx -or [math]::Abs($s.time - [double]$p.time) -gt 0.5) { $diffs += ("w{0} saved t={1:N1} avail={2} idx={3} before t={4:N1} avail={5} idx={6}" -f $w, $s.time, $s.available, $s.spawnIdx, [double]$p.time, $p.available, $p.spawnIdx) }
    }
    return $diffs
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
# Host test hook: 1 s left on $World's timer, run until the host reports its printables, pause again. Returns only the
# Wait-Pods result (any other output would turn it into an array); the hook's answer is in .Time.
function New-Printables([int]$World, [string]$Name) {
    $r = Invoke-Oni host "immigration time $World 1" 20
    Set-HostPaused $false | Out-Null
    $w = Wait-Pods host $Name { param($j) (Get-Pod $j $World).available -or ($j.global.available -and -not $j.perWorld) } 60
    Set-HostPaused $true | Out-Null
    $w.Time = ($r -replace '^.*=> ', '')
    return $w
}
# Vanilla shared immigration: printables for every pod at once (vanilla clients tick their own copy of the global timer,
# so keep running until the client has them too); the client's print at its home ends them everywhere.
function Test-SharedPrint([string]$Tag) {
    "TIME " + (Invoke-Oni host "immigration time $clientHome 1" 20)
    Set-HostPaused $false | Out-Null
    $g = Wait-Pods host "${Tag}h" { param($j) $j.global.available } 60
    $gc = Wait-Pods client "${Tag}c" { param($j) $j.global.available } 30
    Set-HostPaused $true | Out-Null
    Check "shared printables on both sides ($Tag)" ($g.Ok -and $gc.Ok) ("host avail={0} idx={1} client avail={2}" -f $g.Json.global.available, $g.Json.global.spawnIdx, $gc.Json.global.available)
    $idx = [int]$g.Json.global.spawnIdx
    $o = Invoke-Oni client "immigration open $clientHome" 20
    Check "client opens its pod ($Tag)" ($o -match "opened w$clientHome") $o
    Wait-Cards client 20 | Out-Null
    $pick = Invoke-Oni client 'immigration pick 0' 20
    "PICK $pick"
    $ge = Wait-Pods host "${Tag}e" { param($j) -not $j.global.available } 15
    Check "one print ends the shared printables ($Tag)" ($ge.Ok -and [int]$ge.Json.global.spawnIdx -eq $idx + 1) ("global avail={0} idx={1}" -f $ge.Json.global.available, $ge.Json.global.spawnIdx)
    $deny = Invoke-Oni host "immigration open $start" 20
    $deny2 = Invoke-Oni client "immigration open $start" 20
    Check "no pod offers printables afterwards ($Tag)" ($deny -match 'button disabled' -and $deny2 -match 'button disabled') "host: $deny || client: $deny2"
}

# -OldSave: a shared-universe save written before per-world printing pods (no WorldImmigrationState data), on a copy.
function Invoke-OldSaveFlow {
    $dir = "$saveFiles\OTImmigrationOld"
    $old = "$dir\" + (Split-Path $OldSave -Leaf)
    if (-not (Test-Path $OldSave)) { throw "no old save at $OldSave" }
    function Copy-OldSave { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $dir | Out-Null; Copy-Item $OldSave $old -Force }

    # A. vanilla's view of the old save: the global timer as it was saved.
    Copy-OldSave
    "OLD SAVE {0} -> {1} sha256={2}" -f $OldSave, $old, (Get-FileHash $old -Algorithm SHA256).Hash.Substring(0, 16)
    Start-Host @{ ONI_TOGETHER_AUTO = "host|$old|127.0.0.1|8090"; ONI_TOGETHER_PER_WORLD_IMMIGRATION = '0' } 'old-shared'
    $script:quitDone = $false
    $o1 = Wait-Pods host 'o1' { param($j) $j.resolved } 60
    "HOST PODS (shared) " + $o1.Line
    Check 'old save: no per-world data, shared timer' ($o1.Ok -and $null -eq $o1.Json.saved -and $o1.Json.mode -eq 'Shared') ("mode={0} saved={1}" -f $o1.Json.mode, ($null -ne $o1.Json.saved))
    $vanilla = $o1.Json.global
    $initial = [double]$o1.Json.initial
    "SCHEDULE initial={0} intervals=[{1}]" -f $initial, (@($o1.Json.schedule) -join ',')
    "OLD GLOBAL t={0} avail={1} idx={2}" -f $vanilla.time, $vanilla.available, $vanilla.spawnIdx
    $hc = Wait-Claims host 'o1c' { param($j) $j.shared } 30
    $homes = @($hc.Json.homes)
    "OLD HOMES " + (($homes | ForEach-Object { "w{0} owner={1} pod={2}" -f $_.world, $(if ("$($_.owner)" -ne '') { "$($_.owner)".Substring(0, [Math]::Min(13, "$($_.owner)".Length)) } else { '-' }), $_.pod }) -join '; ')
    Stop-Both -HostOnly
    $script:quitDone = $true
    Save-Phase 'old-shared'

    # B. per world: the start world inherits that timer, the other homes start at the first interval.
    Copy-OldSave
    Start-Host @{ ONI_TOGETHER_AUTO = "host|$old|127.0.0.1|8090" } 'old-perworld'
    $script:quitDone = $false
    $podCount = @($homes | Where-Object { $_.pod }).Count
    $o2 = Wait-Pods host 'o2' { param($j) $j.resolved -and $j.perWorld -and @($j.worlds).Count -ge $podCount } 60
    "HOST PODS " + $o2.Line
    Show-LogLines host '\[SharedUniverse\] Printing pod' 12
    $start = [int]$o2.Json.start
    $s = Get-Pod $o2.Json $start
    Check 'old save migrates to per-world pods' ($o2.Ok -and $o2.Json.migrated -eq $true -and $null -eq $o2.Json.saved) ("mode={0} migrated={1} timers={2}/{3}" -f $o2.Json.mode, $o2.Json.migrated, @($o2.Json.worlds).Count, $podCount)
    $lg = $o2.Json.loadedGlobal
    Check 'the global timer loaded as vanilla saw it' ([math]::Abs([double]$lg.time - [double]$vanilla.time) -le 0.5 -and [int]$lg.spawnIdx -eq [int]$vanilla.spawnIdx -and [bool]$lg.available -eq [bool]$vanilla.available) ("loaded t={0} avail={1} idx={2}" -f $lg.time, $lg.available, $lg.spawnIdx)
    Check 'the start world inherited the global timer' ($null -ne $s -and [int]$s.spawnIdx -eq [int]$vanilla.spawnIdx -and [bool]$s.available -eq [bool]$vanilla.available -and [double]$s.time -le [double]$vanilla.time + 0.5 -and [double]$s.time -ge [double]$vanilla.time - 30) ("{0} vanilla t={1} idx={2}" -f (Show-Pod $s), $vanilla.time, $vanilla.spawnIdx)
    $claimed = @($homes | Where-Object { "$($_.owner)" -ne '' } | ForEach-Object { [int]$_.world })
    $others = @(@($o2.Json.worlds) | Where-Object { [int]$_.world -ne $start })
    Check 'the other homes start at the first interval' ($others.Count -ge 1 -and @($others | Where-Object { [int]$_.spawnIdx -ne 0 -or $_.available -or [double]$_.time -gt $initial + 0.5 -or [double]$_.time -lt $initial - 30 }).Count -eq 0) (($others | ForEach-Object { Show-Pod $_ }) -join ' | ')
    Check 'claimed homes take part, unclaimed homes halt' (@(@($o2.Json.worlds) | Where-Object { [bool]$_.takesPart -ne (($claimed -contains [int]$_.world) -or ([int]$_.world -eq $start -and -not $Server)) }).Count -eq 0) ("claimed=[{0}] :: {1}" -f ($claimed -join ','), (Show-Pods $o2.Json))
    Check 'global timer mirrors the start world' ($null -ne $s -and [math]::Abs([double]$o2.Json.global.time - [double]$s.time) -lt 0.5 -and [int]$o2.Json.global.spawnIdx -eq [int]$s.spawnIdx) ("global t={0} idx={1}" -f $o2.Json.global.time, $o2.Json.global.spawnIdx)

    # C. the client joins (its key may own a home of the old save) and copies the host.
    Join-Client $null 'old'
    $oc = Wait-Claims client 'o3c' { param($j) $j.phase -ne 'WaitingForInfo' } 60
    "CLIENT CLAIMS " + ($oc.Line -replace '^.*=> ', '')
    if (-not (Set-HostPaused $true)) { 'INFO host did not report a pause' }
    Start-Sleep -Seconds 2
    $o3 = Wait-Pods host 'o3' { param($j) $true } 10
    $o3c = Wait-Pods client 'o3p' { param($j) $j.resolved -and $j.perWorld -and (Test-SamePods $o3.Json $j) } 30
    Check 'client copies every home timer of the migrated save' $o3c.Ok ("host: {0} || client: {1}" -f (Show-Pods $o3.Json), (Show-Pods $o3c.Json))
    Check 'client runs the host save per world without migrating' ($o3c.Json.perWorld -and -not $o3c.Json.authority -and $o3c.Json.migrated -eq $false) ("mode={0} authority={1} migrated={2}" -f $o3c.Json.mode, $o3c.Json.authority, $o3c.Json.migrated)
    $e = Invoke-EntDiff 'old'
    $e.Lines
    Check 'per-entity diff 0 on the migrated save' ($e.Divergent -eq 0) "divergent=$($e.Divergent)"

    # D. the migrated data survives a reload (no second migration).
    $o4 = Wait-Pods host 'o4' { param($j) $true } 10
    $sv = Invoke-Oni host 'save' 180
    Check 'host saved the migrated colony' ($sv -match 'saved ') $sv
    Stop-Both
    $script:quitDone = $true
    Save-Phase 'old-perworld'
    Start-Host @{ ONI_TOGETHER_AUTO = "host|$old|127.0.0.1|8090" } 'old-reload'
    $script:quitDone = $false
    $o5 = Wait-Pods host 'o5' { param($j) $j.resolved } 60
    $lost = @(Compare-Saved $o4.Json $o5.Json)
    Check 'the reloaded save keeps the migrated timers, no second migration' ($o5.Json.perWorld -and $o5.Json.migrated -eq $false -and [int]$o5.Json.saved.version -eq 1 -and [int]$o5.Json.saved.mode -eq 1 -and $lost.Count -eq 0) ("migrated={0} saved v{1} mode={2} {3}" -f $o5.Json.migrated, $o5.Json.saved.version, $o5.Json.saved.mode, ($lost -join '; '))
}

$perWorld = -not $SharedImmigration
"MODE seed=$Seed colony=$Colony server=$Server perWorld=$perWorld reload=$(-not $SkipReload) switch=$(-not $SkipSwitch) oldSave=$OldSave"
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-immigration'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
$quitDone = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
"SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save) -join ' | ')
if ($OldSave -eq '') {
    Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
}
try {
    if ($OldSave -ne '') { Invoke-OldSaveFlow; return }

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
    "DIALOGS host: " + ((Invoke-Oni host 'dialogs close' 20) -replace '^.*=> ', '')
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
    Join-Client @{ ONI_TOGETHER_AUTO_CLAIM = 'first,random' } 'join'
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
        # Notification rule: the home's owner and players viewing that world; the pod's status item stays for everyone.
        $hostView = [int]$h3.Json.activeWorld
        $hostHome = if ($Server) { -1 } else { $start }
        Check 'host local home' ([int]$h3.Json.localHome -eq $hostHome) ("localHome={0} expected={1} activeWorld={2}" -f $h3.Json.localHome, $hostHome, $hostView)
        Check 'client local home' ([int]$c3.Json.localHome -eq $clientHome) ("localHome={0} activeWorld={1}" -f $c3.Json.localHome, $c3.Json.activeWorld)
        Wait-Notes client 'n3c' $clientHome $true
        Wait-Notes host 'n3h' $clientHome ($hostView -eq $clientHome)
        $away = if ($hostView -ne $clientHome) { $hostView } else { $start }
        "VIEW host: " + ((Invoke-Oni host "immigration view $clientHome" 20) -replace '^.*=> ', '')
        Wait-Notes host 'n3v' $clientHome $true
        "VIEW host: " + ((Invoke-Oni host "immigration view $away" 20) -replace '^.*=> ', '')
        Wait-Notes host 'n3b' $clientHome $false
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
            Wait-Notes host 'n5h' $start $true
            $c5n = Wait-Pods client 'c5n' { param($j) (Get-Pod $j $start).available } 15
            Wait-Notes client 'n5c' $start ([int]$c5n.Json.activeWorld -eq $start)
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
            $startBefore = @(Get-WorldDupes (Get-Dupes host 'd6s') $start).Count
            $pick2 = Invoke-Oni host 'immigration pick 0' 20
            "HOST PICK $pick2"
            $h7 = Wait-Pods host 'h7' { param($j) -not (Get-Pod $j $start).available } 15
            Check 'the host print consumed only the start world' ($h7.Ok -and [int](Get-Pod $h7.Json $start).spawnIdx -eq [int]$s0.spawnIdx + 1 -and [int](Get-Pod $h7.Json $clientHome).spawnIdx -eq 1) (Show-Pods $h7.Json)
            $c7 = Wait-Pods client 'c7' { param($j) -not (Get-Pod $j $start).available } 15
            Check 'client sees the start world print' $c7.Ok (Show-Pod (Get-Pod $c7.Json $start))
            if ($pick2 -match 'picked 0 [^(]*\(') {
                Start-Sleep -Seconds 3
                $startHost = @(Get-WorldDupes (Get-Dupes host 'd7') $start).Count
                $startClient = @(Get-WorldDupes (Get-Dupes client 'd7') $start).Count
                Check 'a duplicant arrived at the host home on both sides' ($startHost -eq $startBefore + 1 -and $startClient -eq $startHost) "before=$startBefore host=$startHost client=$startClient"
            } else { "INFO the host's first card was a care package: $pick2" }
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
        $c8 = Wait-Pods client 'c8' { param($j) -not (Get-Pod $j $clientHome).available -and [int](Get-Pod $j $clientHome).spawnIdx -eq 2 } 15
        Check 'client sees the rejection' $c8.Ok (Show-Pod (Get-Pod $c8.Json $clientHome))

        # --- 7b. a critter care package printed by the host: only the host spawns the critter, the client gets that one
        # (before the fix the client's copy of the package spawned its own critter and the host's never reached it).
        Invoke-Oni host 'census pk0' 30 | Out-Null; Invoke-Oni client 'census pk0' 30 | Out-Null
        $pk0h = Get-PrefabCount (Get-OniJson host 'census_pk0') $PackageCritter; $pk0c = Get-PrefabCount (Get-OniJson client 'census_pk0') $PackageCritter
        $pkg = Invoke-Oni host "immigration package $start $PackageCritter 1" 20
        "CARE PACKAGE $pkg"
        Set-HostPaused $false | Out-Null
        Start-Sleep -Seconds 12
        Set-HostPaused $true | Out-Null
        Start-Sleep -Seconds 2
        Invoke-Oni host 'census pk1' 30 | Out-Null; Invoke-Oni client 'census pk1' 30 | Out-Null
        $pk1h = Get-PrefabCount (Get-OniJson host 'census_pk1') $PackageCritter; $pk1c = Get-PrefabCount (Get-OniJson client 'census_pk1') $PackageCritter
        Check 'a critter care package spawns its critter once, on both sides' ($pkg -match 'delivered ' -and $pk1h -eq $pk0h + 1 -and $pk1c -eq $pk1h) ("{0}: host {1} -> {2}, client {3} -> {4}" -f $PackageCritter, $pk0h, $pk1h, $pk0c, $pk1c)
        Show-LogLines client 'CarePackage|SpawnPrefabPacket.*Squirrel' 4

        Start-Sleep -Seconds 3
        $e = Invoke-EntDiff 'prints'
        $e.Lines
        Check 'per-entity diff 0 after the prints' ($e.Divergent -eq 0) "divergent=$($e.Divergent)"
    } else {
        # --- 3S. vanilla shared immigration: one print for every pod -----------------------------------------
        Test-SharedPrint 'g3'
    }

    # --- 8. printables kept across save, quit and reload; the client rejoins and prints them -----------------------
    if ($perWorld -and -not $SkipReload) {
        $h9p = New-Printables $clientHome 'h9p'
        Check 'printables at the client home before the save' $h9p.Ok (Show-Pod (Get-Pod $h9p.Json $clientHome))
        $h9a = Wait-Pods host 'h9a' { param($j) $true } 10
        $sv = Invoke-Oni host 'save' 180
        "SAVE $sv"
        Check 'host saved the colony' ($sv -match 'saved ') $sv
        Stop-Both
        $quitDone = $true
        Save-Phase 'p1'
        Start-Host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" } 'reload'
        $quitDone = $false
        $h9 = Wait-Pods host 'h9' { param($j) $j.resolved } 60
        Show-LogLines host '\[SharedUniverse\] Printing pods:' 2
        Check 'reloaded per-world without a second migration' ($h9.Json.perWorld -and $h9.Json.migrated -eq $false -and [int]$h9.Json.saved.version -eq 1 -and [int]$h9.Json.saved.mode -eq 1) ("mode={0} migrated={1} saved v{2} mode={3}" -f $h9.Json.mode, $h9.Json.migrated, $h9.Json.saved.version, $h9.Json.saved.mode)
        $lost = @(Compare-Saved $h9a.Json $h9.Json)
        Check 'the save holds every home timer as before the save' ($lost.Count -eq 0) ($(if ($lost.Count -eq 0) { Show-Pods $h9a.Json } else { $lost -join '; ' }))
        Check 'the kept printables survived the reload' ([bool](Get-Pod $h9.Json $clientHome).available) (Show-Pod (Get-Pod $h9.Json $clientHome))

        Join-Client $null 'rejoin'
        $c9 = Wait-Claims client 'c9' { param($j) $j.phase -eq 'HasHome' } 60
        Check 'rejoined client still owns its home' ($c9.Ok -and [int]$c9.Json.home -eq $clientHome) ("phase={0} home={1}" -f $c9.Json.phase, $c9.Json.home)
        if (-not (Set-HostPaused $true)) { 'INFO host did not report a pause' }
        Start-Sleep -Seconds 2
        $h10 = Wait-Pods host 'h10' { param($j) $true } 10
        $c10 = Wait-Pods client 'c10' { param($j) $j.perWorld -and (Test-SamePods $h10.Json $j) } 30
        Check 'rejoined client has every home timer of the host' $c10.Ok ("host: {0} || client: {1}" -f (Show-Pods $h10.Json), (Show-Pods $c10.Json))
        Check 'rejoined client sees the kept printables' ([bool](Get-Pod $c10.Json $clientHome).available) (Show-Pod (Get-Pod $c10.Json $clientHome))
        Wait-Notes client 'n10c' $clientHome $true
        $idx10 = [int](Get-Pod $h10.Json $clientHome).spawnIdx
        $o = Invoke-Oni client "immigration open $clientHome" 20
        Check 'rejoined client opens its pod' ($o -match "opened w$clientHome") $o
        $cards10 = Wait-Cards client 20
        "CLIENT CARDS " + ($cards10 -join ' | ')
        $pick = Invoke-Oni client 'immigration pick 0' 20
        $h11 = Wait-Pods host 'h11' { param($j) -not (Get-Pod $j $clientHome).available } 15
        Check 'the kept printables print after the rejoin' ($pick -match "picked 0 .* at w$clientHome" -and $h11.Ok -and [int](Get-Pod $h11.Json $clientHome).spawnIdx -eq $idx10 + 1) ("{0} || {1}" -f ($pick -replace '^.*=> ', ''), (Show-Pod (Get-Pod $h11.Json $clientHome)))
        Start-Sleep -Seconds 3
        $e = Invoke-EntDiff 'rejoin'
        $e.Lines
        Check 'per-entity diff 0 after the reload, rejoin and print' ($e.Divergent -eq 0) "divergent=$($e.Divergent)"

        # --- 9. switch to vanilla's shared timer and back ----------------------------------------------------------
        if (-not $SkipSwitch) {
            $h12 = Wait-Pods host 'h12' { param($j) $true } 10
            $sv = Invoke-Oni host 'save' 180
            Check 'host saved before the switch' ($sv -match 'saved ') $sv
            Stop-Both
            $quitDone = $true
            Save-Phase 'p2'
            Start-Host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090"; ONI_TOGETHER_PER_WORLD_IMMIGRATION = '0' } 'shared'
            $quitDone = $false
            $g1 = Wait-Pods host 'g1' { param($j) $j.resolved } 60
            $st = Get-Pod $h12.Json $start
            $lg = $g1.Json.loadedGlobal
            Check 'switched to the shared timer' ($g1.Ok -and -not $g1.Json.perWorld -and $g1.Json.mode -eq 'Shared' -and $g1.Json.migrated -eq $false) ("mode={0} migrated={1}" -f $g1.Json.mode, $g1.Json.migrated)
            Check 'the shared timer continues from the start world' ($null -ne $st -and [math]::Abs([double]$lg.time - [double]$st.time) -le 0.5 -and [int]$lg.spawnIdx -eq [int]$st.spawnIdx -and [bool]$lg.available -eq [bool]$st.available) ("loaded global t={0} avail={1} idx={2}; start world before {3}" -f $lg.time, $lg.available, $lg.spawnIdx, (Show-Pod $st))
            Join-Client $null 'shared'
            if (-not (Set-HostPaused $true)) { 'INFO host did not report a pause' }
            $g2 = Wait-Pods client 'g2' { param($j) $j.resolved } 30
            Check 'client follows the shared timer' ($g2.Ok -and -not $g2.Json.perWorld -and $g2.Json.mode -eq 'Shared') "mode=$($g2.Json.mode)"
            Test-SharedPrint 'g3'
            $g4 = Wait-Pods host 'g4' { param($j) $true } 10
            $sv = Invoke-Oni host 'save' 180
            Check 'host saved on the shared timer' ($sv -match 'saved ') $sv
            Stop-Both
            $quitDone = $true
            Save-Phase 'p3'
            Start-Host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" } 'back'
            $quitDone = $false
            $b1 = Wait-Pods host 'b1' { param($j) $j.resolved } 60
            $bs = Get-Pod $b1.Json $start
            $gg = $g4.Json.global
            Check 'back to per-world: the start world takes the shared timer again' ($b1.Json.perWorld -and $b1.Json.migrated -eq $true -and [int]$b1.Json.saved.mode -eq 0 -and $null -ne $bs -and [int]$bs.spawnIdx -eq [int]$gg.spawnIdx -and [bool]$bs.available -eq [bool]$gg.available -and [math]::Abs([double]$b1.Json.loadedGlobal.time - [double]$gg.time) -le 0.5) ("{0}; shared timer at the save t={1} avail={2} idx={3}; saved mode={4}" -f (Show-Pod $bs), $gg.time, $gg.available, $gg.spawnIdx, $b1.Json.saved.mode)
            $kept = @(Compare-Saved $h12.Json $b1.Json @($start))
            Check 'back to per-world: the other homes kept their per-world timers' ($kept.Count -eq 0) ($(if ($kept.Count -eq 0) { Show-Pods $b1.Json } else { $kept -join '; ' }))
        }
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
        Stop-Both
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    } else {
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    Remove-Item "$script:OniRoot\host\env.txt", "$script:OniRoot\client\env.txt" -Force -ErrorAction SilentlyContinue
    "SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore) -join ' | ')
    Save-Phase 'final'
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
