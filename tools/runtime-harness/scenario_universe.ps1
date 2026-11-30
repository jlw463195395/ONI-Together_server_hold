# Shared universe on 188, end to end. The host generates a new universe without clicks (ONI_TOGETHER_AUTO=new|...; a seed
# whose worldgen fails is retried with the next one) and hosts it; `worlds` must show 16 worlds, one printing pod on each of
# the six homes and the first crew only on the start world.
#  - listen server (default): the host owns the start world with its worldgen crew (claimed before hosting); the client
#    joins and claims the first fresh home with a crew it rolled itself (ONI_TOGETHER_AUTO_CLAIM=first).
#  - dedicated server (-Server, ONI_TOGETHER_SERVER=1): the start world stays free; the client (player A) takes it over with
#    its worldgen crew (ONI_TOGETHER_AUTO_CLAIM=<start world>, nothing printed), then quits and joins again as player B
#    (ONI_TOGETHER_PLAYER_KEY) and claims the first fresh home.
# Each claim: both sides show the crew on its home (same NetIds), the home discovered and the same claims, and a per-entity
# diff of 0. Refusals: the client's local checks, the host's answers to forced client requests (`claim ... force`) and the
# host's own claim of a taken world (listen: and of a second home). Then the host saves, both quit, the host reloads and the
# client (A) rejoins: claims, homes and crews persist, nobody is printed twice, per-entity diff 0. Finally both run
# -RunMinutes at speed 3 with crews on two worlds, then clocks, census, per-entity diff (all worlds) and pause/resume from
# both sides. Ends by quitting both instances and restoring mods.json; harness folders and Player.logs go to
# D:\oni-test\runs\<time>-universe.
param([int]$Seed = 424242, [string]$Colony = 'OTUniverseTest', [int]$WorldGenTimeoutSec = 1800, [int]$RunMinutes = 3,
    [switch]$Server, [switch]$SkipReload, [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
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
# One-shot environment for the next launch of $Instance (read and renamed by launch_instance.ps1).
function Set-OniEnv([string]$Instance, [hashtable]$Vars) {
    $lines = @($Vars.GetEnumerator() | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value })
    [IO.File]::WriteAllLines("$script:OniRoot\$Instance\env.txt", $lines, (New-Object Text.UTF8Encoding($false)))
}
# -Recurse: a subfolder left in harness\ (older picker runs kept one) made Remove-Item fail and commands.txt survive.
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Recurse -Force -ErrorAction SilentlyContinue
}
# Polls "claims NAME" until $Until accepts the JSON (claims_NAME.json).
function Wait-Claims([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ($true) {
        Assert-OniSingle
        $line = Invoke-Oni $Instance "claims $Name" 20
        $json = Get-OniJson $Instance "claims_$Name"
        if ($null -ne $json -and (& $Until $json)) { return @{ Ok = $true; Json = $json; Line = $line } }
        if ((Get-Date) -gt $deadline) { return @{ Ok = $false; Json = $json; Line = $line } }
        Start-Sleep -Seconds 1
    }
}
function Get-Home($Json, [int]$World) { return @($Json.homes | Where-Object { $_.world -eq $World }) | Select-Object -First 1 }
function Get-Dupes([string]$Instance, [string]$Name) {
    Invoke-Oni $Instance "dupes $Name" 30 | Out-Null
    $json = Get-OniJson $Instance "dupes_$Name"
    if ($null -eq $json) { return @() }
    return @($json)
}
function Get-WorldDupes($Dupes, [int]$World) { return @($Dupes | Where-Object { $null -ne $_ -and $_.world -eq $World }) }
function Get-NetIds($Dupes) { return ((@($Dupes | ForEach-Object { $_.netId }) | Sort-Object) -join ',') }
function Show-Home($Entry) { if ($null -eq $Entry) { return 'missing' }; "w{0} {1} pod={2} dupes={3} discovered={4} founded={5} owner={6}" -f $Entry.world, $Entry.worldName, $Entry.pod, $Entry.dupes, $Entry.discovered, $Entry.founded, $Entry.owner }
# "worlds NAME": the summary line and the per-world list (world, start, discovered, pods, podCells, dupes, size, ...).
function Get-Worlds([string]$Instance, [string]$Name) {
    $line = Invoke-Oni $Instance "worlds $Name" 30
    $json = Get-OniJson $Instance "worlds_$Name"
    $width = if ($null -ne $json -and $json.grid -match '^(\d+)x') { [int]$Matches[1] } else { 0 }
    return @{ Line = ($line -replace '^.*=> \S+ ', ''); List = @(if ($null -ne $json) { $json.worlds }); Width = $width }
}
function Get-World($List, [int]$World) { return @($List | Where-Object { $_.world -eq $World }) | Select-Object -First 1 }
function Get-Discovered($List) { return ((@($List | Where-Object { $_.discovered } | ForEach-Object { [int]$_.world }) | Sort-Object) -join ',') }
# The client's homes are the host's last snapshot: owner, discovered, pod, founded and colony must agree.
function Compare-Claims($HostJson, $ClientJson) {
    $diffs = @()
    foreach ($h in @($HostJson.homes)) {
        $c = Get-Home $ClientJson ([int]$h.world)
        if ($null -eq $c) { $diffs += "w$($h.world) missing on the client"; continue }
        foreach ($f in 'owner', 'discovered', 'pod', 'founded', 'colony') { if ("$($h.$f)" -ne "$($c.$f)") { $diffs += "w$($h.world).$f host=$($h.$f) client=$($c.$f)" } }
    }
    if (@($ClientJson.homes).Count -ne @($HostJson.homes).Count) { $diffs += "homes host=$(@($HostJson.homes).Count) client=$(@($ClientJson.homes).Count)" }
    return $diffs
}
function Get-XY([int]$Cell, [int]$Width) { return @(($Cell % $Width), [int][Math]::Floor($Cell / $Width)) }
# NewBaseScreen-style arrival is (pod x + i + 1, pod y); the crew may have taken a few steps since.
function Test-NearPod($Dupes, $WorldEntry, [int]$Width, [int]$Dx = 8, [int]$Dy = 4) {
    if ($Width -le 0 -or $null -eq $WorldEntry -or @($WorldEntry.podCells).Count -eq 0 -or @($Dupes).Count -eq 0) { return $false }
    $pod = Get-XY ([int]@($WorldEntry.podCells)[0]) $Width
    foreach ($d in $Dupes) {
        $p = Get-XY ([int]$d.cell) $Width
        if ([Math]::Abs($p[0] - $pod[0]) -gt $Dx -or [Math]::Abs($p[1] - $pod[1]) -gt $Dy) { return $false }
    }
    return $true
}
function Show-Spots($Dupes, $WorldEntry, [int]$Width) {
    if ($Width -le 0) { return 'no grid width' }
    $pod = if ($null -ne $WorldEntry -and @($WorldEntry.podCells).Count -gt 0) { (Get-XY ([int]@($WorldEntry.podCells)[0]) $Width) -join ',' } else { '?' }
    "pod=$pod " + ((@($Dupes) | ForEach-Object { "$($_.name)#$($_.netId)@" + ((Get-XY ([int]$_.cell) $Width) -join ',') }) -join ' ')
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
# Census of both sides by prefab (like scenario_smoke.ps1).
function Compare-Census([string]$Tag) {
    Invoke-Oni host "census h$Tag" 30 | Out-Null
    Invoke-Oni client "census c$Tag" 30 | Out-Null
    $h = Get-OniJson host "census_h$Tag"; $k = Get-OniJson client "census_c$Tag"
    $out = @("CENSUS $Tag ids host=$($h.ids) client=$($k.ids)")
    $names = @($h.prefabs.PSObject.Properties.Name) + @($k.prefabs.PSObject.Properties.Name) | Sort-Object -Unique
    foreach ($n in $names) {
        $hv = 0; $kv = 0
        if ($h.prefabs.$n) { $hv = $h.prefabs.$n[0] }
        if ($k.prefabs.$n) { $kv = $k.prefabs.$n[0] }
        if ($hv -ne $kv) { $out += "  DIFF {0} host={1} client={2}" -f $n, $hv, $kv }
    }
    return $out
}
# "toggle" on $Who (the space bar); both sides must report paused=$Expect within 10 s.
function Test-Toggle([string]$Who, [string]$Expect) {
    $t0 = Get-Date
    Invoke-Oni $Who 'toggle' 20 | Out-Null
    $deadline = $t0.AddSeconds(10); $hs = ''; $cs = ''
    while ((Get-Date) -lt $deadline) {
        $hs = Invoke-Oni host 'status' 20; $cs = Invoke-Oni client 'status' 20
        if ((Get-Field $hs 'paused') -eq $Expect -and (Get-Field $cs 'paused') -eq $Expect) { break }
        Start-Sleep -Milliseconds 300
    }
    $ok = (Get-Field $hs 'paused') -eq $Expect -and (Get-Field $cs 'paused') -eq $Expect
    return @{ Ok = $ok; Detail = ("{0} toggle -> paused={1}: +{2:N1}s host paused={3} pauses={4} hold={5} client paused={6} pauses={7}" -f $Who, $Expect, ((Get-Date) - $t0).TotalSeconds, (Get-Field $hs 'paused'), (Get-Field $hs 'pauses'), (Get-Field $hs 'hold'), (Get-Field $cs 'paused'), (Get-Field $cs 'pauses')) }
}
function Count-Log([string]$Instance, [string]$Pattern) {
    return @(Select-String -Path "$script:OniRoot\$Instance\Player.log" -Pattern $Pattern -ErrorAction SilentlyContinue).Count
}
# Both harness folders and Player.logs of a phase (every launch rewrites Player.log) into this run's folder.
function Save-Phase([string]$Phase) {
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$Phase-$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$Phase-$instance-Player.log" -ErrorAction SilentlyContinue
    }
}
# Tree branches on the client (PlantBranchSync): grown from the host's reports, adopted, refused, or self-destroyed
# for want of a trunk (the M4 claim-flow loss: a branch spawned without its trunk).
function Get-BranchLog([string]$Tag) {
    $missing = Count-Log client 'missing trunk reference'
    "BRANCHES $Tag client: grown={0} adopted={1} gaveUp={2} refused={3} missingTrunk={4} occupied={5}" -f (Count-Log client '\[PlantBranch\] Grew'), (Count-Log client '\[PlantBranch\] Slot .* takes the host'), (Count-Log client '\[PlantBranch\] Gave up'), (Count-Log client '\[PlantBranch\] Not growing'), $missing, (Count-Log client 'SetOccupyGridSpace already occupied')
    Check "no branch without a trunk on the client ($Tag)" ($missing -eq 0) "missingTrunk=$missing"
    # The printing pod's bonus delivery for bionic starters is spawned by the host only (TelepadBonusDeliveryClientPatch).
    $hostBonus = @(Select-String -Path "$script:OniRoot\host\harness\entities_h$Tag.json" -Pattern 'SpawnExtraPowerBanks' -AllMatches -ErrorAction SilentlyContinue | ForEach-Object { $_.Matches.Count } | Measure-Object -Sum).Sum
    $clientBonus = @(Select-String -Path "$script:OniRoot\client\harness\entities_c$Tag.json" -Pattern 'SpawnExtraPowerBanks' -AllMatches -ErrorAction SilentlyContinue | ForEach-Object { $_.Matches.Count } | Measure-Object -Sum).Sum
    "BONUS $Tag journal births from SpawnExtraPowerBanks: host={0} client={1}" -f [int]$hostBonus, [int]$clientBonus
    Check "no client-local bonus delivery ($Tag)" ([int]$clientBonus -eq 0) "client=$([int]$clientBonus)"
}
function Show-LogLines([string]$Instance, [string]$Pattern, [int]$Max) {
    @(Select-String -Path "$script:OniRoot\$Instance\Player.log" -Pattern $Pattern -ErrorAction SilentlyContinue | Select-Object -First $Max) |
        ForEach-Object { $t = $_.Line.Trim(); "  LOG {0}: {1}" -f $Instance, $t.Substring(0, [Math]::Min(230, $t.Length)) }
}

"MODE seed=$Seed colony=$Colony server=$Server reload=$(-not $SkipReload) runMinutes=$RunMinutes"
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-universe'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
$quitDone = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
try {
    # --- 1. new universe on the host ---------------------------------------------------------------
    Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $t0 = Get-Date
    $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
    $autoLines = @(Get-OniResultLines host | Where-Object { $_ -match 'auto new' })
    $autoLines | ForEach-Object { "  $_" }
    $homeLine = @($autoLines | Where-Object { $_ -match 'auto new: host home' }) | Select-Object -Last 1
    if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed after $([int]((Get-Date) - $t0).TotalSeconds) s: $hosting" }
    $savePath = if ($hosting -match 'save=(.+?\.sav)') { $Matches[1] } else { '' }
    "HOST HOSTING after {0:N0}s save=$savePath" -f ((Get-Date) - $t0).TotalSeconds
    Check 'new universe saved' ($savePath -ne '' -and (Test-Path $savePath)) $savePath
    "WORLDGEN LOG: failures={0} template={1} spacePOI={2} errors={3} exceptions={4}" -f (Count-Log host 'Worldgen Failure'), (Count-Log host 'TemplateSpawning|Could not place'), (Count-Log host 'no room for a Space POI'), (Count-Log host '\[ERROR\]'), (Count-Log host 'Exception')
    Show-LogLines host 'Worldgen Failure|WorldgenException|TemplateSpawning:|no room for a Space POI|\[ERROR\]' 14
    Show-LogLines host 'Opened the base of' 8
    "UNIVERSE " + (Invoke-Oni host 'universe' 20)
    "SEED " + (Invoke-Oni host 'seed' 20)
    "STATUS " + (Invoke-Oni host 'status' 20)

    $w0 = Get-Worlds host 'h0'
    "WORLDS host: " + $w0.Line
    $homesW = @($w0.List | Where-Object { $_.pods -gt 0 })
    Check 'sixteen worlds' ($w0.List.Count -eq 16) "worlds=$($w0.List.Count)"
    Check 'one printing pod on each of six worlds' ($homesW.Count -eq 6 -and @($w0.List | Where-Object { $_.pods -gt 1 }).Count -eq 0) (($w0.List | ForEach-Object { "w$($_.world)=$($_.pods)" }) -join ' ')
    Check 'no printing pod left pending in worldgen' (@($w0.List | Where-Object { $_.pendingPods -gt 0 }).Count -eq 0) (($w0.List | Where-Object { $_.pendingPods -gt 0 } | ForEach-Object { "w$($_.world)=$($_.pendingPods)" }) -join ' ')
    Check 'first crew only on the start world' (@($w0.List | Where-Object { $_.dupes -gt 0 -and -not $_.start }).Count -eq 0 -and @($w0.List | Where-Object { $_.start -and $_.dupes -ge 1 }).Count -eq 1) (($w0.List | Where-Object { $_.dupes -gt 0 } | ForEach-Object { "w$($_.world)=$($_.dupes)" }) -join ' ')
    "INFO discovered worlds before any claim: " + (Get-Discovered $w0.List)
    $h0 = Wait-Claims host 'h0' { param($j) $j.shared } 30
    "HOST CLAIMS " + $h0.Line
    $homes = @($h0.Json.homes)
    $hostKey = $h0.Json.localKey
    Check 'shared universe with six claimable homes' ($h0.Ok -and $homes.Count -eq 6) ("homes={0}" -f $homes.Count)
    Check 'the pods are on the six homes' ((((@($homesW | ForEach-Object { [int]$_.world }) | Sort-Object) -join ',') -eq ((@($homes | ForEach-Object { [int]$_.world }) | Sort-Object) -join ','))) ("pods on {0}; homes {1}" -f ((@($homesW | ForEach-Object { $_.world }) | Sort-Object) -join ','), ((@($homes | ForEach-Object { $_.world }) | Sort-Object) -join ','))
    Check 'every home has a printing pod' (@($homes | Where-Object { -not $_.pod }).Count -eq 0) (($homes | ForEach-Object { "w$($_.world)=$($_.pod)" }) -join ' ')
    $start = @($homes | Where-Object { $_.start }) | Select-Object -First 1
    Check 'start world holds the first crew and is discovered' ($null -ne $start -and $start.dupes -ge 1 -and $start.discovered) (Show-Home $start)
    Check 'other homes start without duplicants' (@($homes | Where-Object { -not $_.start -and $_.dupes -gt 0 }).Count -eq 0) (($homes | ForEach-Object { Show-Home $_ }) -join '; ')
    "INFO homes discovered before any claim: " + ((@($homes | Where-Object { $_.discovered }) | ForEach-Object { "w$($_.world)" }) -join ',')
    if ($Server) {
        Check 'dedicated host leaves the start world free' ($h0.Json.claimed -eq 0 -and $null -ne $start -and "$($start.owner)" -eq '') ("claimed={0} {1}" -f $h0.Json.claimed, (Show-Home $start))
        Check 'flow reports no host home' ($homeLine -match 'host home none \(dedicated server\)') $homeLine
    } else {
        Check 'listen host owns the start world' ($h0.Json.claimed -eq 1 -and $null -ne $start -and $start.owner -eq $hostKey -and $start.dupes -ge 1) ("claimed={0} {1} hostKey={2}" -f $h0.Json.claimed, (Show-Home $start), $hostKey)
        Check 'flow reports the host home' ($homeLine -match ("host home w{0} ClaimedExistingColony" -f $start.world)) $homeLine
    }
    $startDupes = @(Get-WorldDupes (Get-Dupes host 'h0') $start.world)

    # --- 2. client joins and claims: listen = the first fresh home with its own crew, dedicated = the start world -----
    $autoClaim = if ($Server) { "$($start.world)" } else { 'first' }
    $expectCrew = if ($Server) { $startDupes.Count } else { 3 }
    Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = $autoClaim }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $c = Wait-Status client 'client=InGame' 600
    "CLIENT READY after {0:N0}s: {1}" -f $c.Seconds, $c.Status
    if (-not $c.Ok) { throw 'client did not get into the game' }
    $c1 = Wait-Claims client 'c1' { param($j) $j.phase -eq 'HasHome' } 120
    "CLIENT CLAIMS " + $c1.Line
    $clientKey = $c1.Json.localKey
    $clientHome = [int]$c1.Json.home
    Check 'client claimed a home by itself' $c1.Ok ("phase={0} home={1} last={2} '{3}'" -f $c1.Json.phase, $clientHome, $c1.Json.last, $c1.Json.lastMessage)
    if ($Server) {
        Check 'client took over the start world' ($c1.Ok -and $null -ne $start -and $clientHome -eq $start.world -and $c1.Json.last -eq 'ClaimedExistingColony') ("home={0} start={1} last={2}" -f $clientHome, $start.world, $c1.Json.last)
    } else {
        Check 'client claimed a fresh non-start home' ($c1.Ok -and $null -ne $start -and $clientHome -ne $start.world) "home=$clientHome start=$($start.world)"
    }
    Show-LogLines host 'Sent universe info|Claim request|Holding claim|\] Claim ' 6

    $h1 = Wait-Claims host 'h1' { param($j) (Get-Home $j $clientHome).owner -eq $clientKey -and (Get-Home $j $clientHome).dupes -ge $expectCrew } 30
    $hh = Get-Home $h1.Json $clientHome
    Check 'host records the client as owner' ($null -ne $hh -and $hh.owner -eq $clientKey) (Show-Home $hh)
    Check 'client home is discovered on the host' ($null -ne $hh -and $hh.discovered) (Show-Home $hh)
    Check 'client crew is on its home (host)' ($null -ne $hh -and $hh.dupes -eq $expectCrew) ("{0} expected={1}" -f (Show-Home $hh), $expectCrew)
    $hd = Get-Dupes host 'h1'; $cd = Get-Dupes client 'c1'
    $wh1 = Get-Worlds host 'h1'; $wc1 = Get-Worlds client 'c1'
    "WORLDS host: " + $wh1.Line
    "WORLDS client: " + $wc1.Line
    $hw = Get-WorldDupes $hd $clientHome; $cw = Get-WorldDupes $cd $clientHome
    "DUPES host total={0} on w{1}: {2}" -f $hd.Count, $clientHome, (Show-Spots $hw (Get-World $wh1.List $clientHome) $wh1.Width)
    "DUPES client total={0} on w{1}: {2}" -f $cd.Count, $clientHome, (Show-Spots $cw (Get-World $wc1.List $clientHome) $wc1.Width)
    Check 'host dump: the crew on the client home' ($hw.Count -eq $expectCrew) "count=$($hw.Count) expected=$expectCrew"
    Check 'client dump: the same duplicants on its home' ($cw.Count -eq $expectCrew -and (Get-NetIds $hw) -eq (Get-NetIds $cw)) ("host={0} client={1}" -f (Get-NetIds $hw), (Get-NetIds $cw))
    if ($Server) {
        Check 'taking over printed nobody: the worldgen crew' ((Get-NetIds $hw) -eq (Get-NetIds $startDupes) -and $hd.Count -eq $startDupes.Count) ("now={0} worldgen={1} total={2}" -f (Get-NetIds $hw), (Get-NetIds $startDupes), $hd.Count)
        $takeLines = @(Select-String -Path "$script:OniRoot\host\Player.log" -Pattern '\] Claim .*ClaimedExistingColony crew=0' -ErrorAction SilentlyContinue)
        Check 'host answered ClaimedExistingColony with crew=0' ($takeLines.Count -ge 1) ("{0} line(s)" -f $takeLines.Count)
    } else {
        Check 'the crew arrived at the home pod (both sides)' ((Test-NearPod $hw (Get-World $wh1.List $clientHome) $wh1.Width) -and (Test-NearPod $cw (Get-World $wc1.List $clientHome) $wc1.Width)) 'within 8 cells across, 4 up or down'
    }
    $expectTotal = if ($Server) { $startDupes.Count } else { $startDupes.Count + 3 }
    Check 'total duplicants agree' ($hd.Count -eq $cd.Count -and $hd.Count -eq $expectTotal) "host=$($hd.Count) client=$($cd.Count) expected=$expectTotal"
    Check 'client home is discovered on the client' ((Get-World $wc1.List $clientHome).discovered -eq $true) ("client discovered: " + (Get-Discovered $wc1.List))
    Check 'same discovered worlds on both sides' ((Get-Discovered $wh1.List) -eq (Get-Discovered $wc1.List)) ("host={0} client={1}" -f (Get-Discovered $wh1.List), (Get-Discovered $wc1.List))
    $cc1 = Wait-Claims client 'c1b' { param($j) $true } 5
    $diffs = @(Compare-Claims $h1.Json $cc1.Json)
    Check 'claims match on host and client' ($diffs.Count -eq 0) ($(if ($diffs.Count -eq 0) { "homes=$(@($h1.Json.homes).Count) claimed=$($h1.Json.claimed)" } else { $diffs -join '; ' }))

    $p = Test-Toggle host 'True'
    Check 'host pauses for the claim diff' $p.Ok $p.Detail
    Start-Sleep -Seconds 8
    $e = Invoke-EntDiff 'claim'
    $e.Lines
    Check 'per-entity diff 0 after the client claim' ($e.Divergent -eq 0) "divergent=$($e.Divergent)"
    Get-BranchLog 'claim'
    $p = Test-Toggle host 'False'
    Check 'host resumes after the claim diff' $p.Ok $p.Detail
    # --- 3. the second home (listen: the host's start world, claimed before hosting; dedicated: player B); refusals ---
    $keyA = $clientKey; $homeA = $clientHome
    if ($Server) {
        # Player A quits; the same client instance joins again as player B (another key) and claims the first fresh home.
        Invoke-Oni client 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue).Count -gt 1) { Start-Sleep -Seconds 2 }
        Save-Phase 'p1a'
        Clear-OniHarness client
        $keyB = 'guid:' + [guid]::NewGuid().ToString('N')
        Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = 'first'; ONI_TOGETHER_PLAYER_KEY = $keyB }
        Start-OniInstance client
        if (-not (Wait-OniReady client 90)) { throw 'client harness not ready for player B' }
        $cb = Wait-Status client 'client=InGame' 600
        "PLAYER B READY after {0:N0}s: {1}" -f $cb.Seconds, $cb.Status
        if (-not $cb.Ok) { throw 'player B did not get into the game' }
        $b1 = Wait-Claims client 'b1' { param($j) $j.phase -eq 'HasHome' } 120
        "PLAYER B CLAIMS " + $b1.Line
        $homeB = [int]$b1.Json.home
        Check 'player B joins with its own key' ($b1.Json.localKey -eq $keyB -and $keyB -ne $keyA) ("B={0} A={1}" -f $b1.Json.localKey, $keyA)
        Check 'player B sees the start world as player A home' ((Get-Home $b1.Json $start.world).owner -eq $keyA) (Show-Home (Get-Home $b1.Json $start.world))
        Check 'player B claimed a fresh home' ($b1.Ok -and $homeB -ge 0 -and $homeB -ne $start.world -and $b1.Json.last -eq 'Claimed') ("home={0} last={1} '{2}'" -f $homeB, $b1.Json.last, $b1.Json.lastMessage)
        $hb = Wait-Claims host 'hb' { param($j) (Get-Home $j $homeB).owner -eq $keyB -and (Get-Home $j $homeB).dupes -ge 3 } 30
        Check 'host records player B as owner' $hb.Ok (Show-Home (Get-Home $hb.Json $homeB))
        $hdB = Get-Dupes host 'hB'; $cdB = Get-Dupes client 'cB'
        $whB = Get-Worlds host 'hB'; $wcB = Get-Worlds client 'cB'
        $hwB = Get-WorldDupes $hdB $homeB; $cwB = Get-WorldDupes $cdB $homeB
        "DUPES host total={0} on w{1}: {2}" -f $hdB.Count, $homeB, (Show-Spots $hwB (Get-World $whB.List $homeB) $whB.Width)
        "DUPES client total={0} on w{1}: {2}" -f $cdB.Count, $homeB, (Show-Spots $cwB (Get-World $wcB.List $homeB) $wcB.Width)
        Check 'player B crew printed on its home (same NetIds)' ($hwB.Count -eq 3 -and (Get-NetIds $hwB) -eq (Get-NetIds $cwB)) ("host={0} client={1}" -f (Get-NetIds $hwB), (Get-NetIds $cwB))
        Check 'player B crew at the home pod (both sides)' ((Test-NearPod $hwB (Get-World $whB.List $homeB) $whB.Width) -and (Test-NearPod $cwB (Get-World $wcB.List $homeB) $wcB.Width)) 'within 8 cells across, 4 up or down'
        Check 'player A crew unchanged' ((Get-NetIds (Get-WorldDupes $hdB $homeA)) -eq (Get-NetIds $startDupes)) ("w{0}: {1}" -f $homeA, (Get-NetIds (Get-WorldDupes $hdB $homeA)))
        Check 'total duplicants agree (start crew + 3)' ($hdB.Count -eq $cdB.Count -and $hdB.Count -eq $startDupes.Count + 3) "host=$($hdB.Count) client=$($cdB.Count)"
        Check 'same discovered worlds on both sides (player B)' ((Get-Discovered $whB.List) -eq (Get-Discovered $wcB.List)) ("host={0} client={1}" -f (Get-Discovered $whB.List), (Get-Discovered $wcB.List))
        $diffs = @(Compare-Claims $hb.Json (Wait-Claims client 'b1b' { param($j) $true } 5).Json)
        Check 'claims match on host and client (player B)' ($diffs.Count -eq 0) ($(if ($diffs.Count -eq 0) { "claimed=$($hb.Json.claimed)" } else { $diffs -join '; ' }))
        $p = Test-Toggle host 'True'
        Check 'host pauses for the second claim diff' $p.Ok $p.Detail
        Start-Sleep -Seconds 8
        $e = Invoke-EntDiff 'claim2'
        $e.Lines
        Check 'per-entity diff 0 after the second claim' ($e.Divergent -eq 0) "divergent=$($e.Divergent)"
        Get-BranchLog 'claim2'
        $p = Test-Toggle host 'False'
        Check 'host resumes after the second claim diff' $p.Ok $p.Detail
        $clientHome = $homeB; $clientKey = $keyB # the player connected for the refusals below
        $otherHome = $homeA
    } else {
        $keyB = $hostKey; $homeB = $start.world
        $otherHome = $start.world
        $r = Invoke-Oni host 'claim first random' 30
        "HOST CLAIM $r"
        Check 'listen host already has its home (the start world)' ($r -match 'AlreadyHasHome') $r
        $cs2 = Wait-Claims client 'c2' { param($j) (Get-Home $j $start.world).owner -eq $hostKey } 10
        Check 'client sees the start world as the host home' $cs2.Ok (Show-Home (Get-Home $cs2.Json $start.world))
    }

    # Refused before sending (client-side checks).
    $deny = Invoke-Oni client "claim $otherHome" 20
    Check 'client cannot claim the other player home (local check)' ($deny -match 'not sent: ') $deny
    $deny2 = Invoke-Oni client 'claim first' 20
    Check 'client cannot claim a second home (local check)' ($deny2 -match 'not sent: (already own|no fresh home)') $deny2
    # Refused by the host: forced client requests and the host's own claims.
    $refusedBefore = Count-Log host 'Claim refused'
    $f1 = Invoke-Oni client "claim $otherHome force" 20
    $cf1 = Wait-Claims client 'cf1' { param($j) $j.last -eq 'TakenByOther' } 30
    Check 'host refuses the client a taken world' ($f1 -match 'sent request' -and $cf1.Ok -and $cf1.Json.phase -eq 'HasHome' -and [int]$cf1.Json.home -eq $clientHome) ("{0} -> phase={1} home={2} last={3} '{4}'" -f ($f1 -replace '^.*=> ', ''), $cf1.Json.phase, $cf1.Json.home, $cf1.Json.last, $cf1.Json.lastMessage)
    $f2 = Invoke-Oni client 'claim first force' 20
    $cf2 = Wait-Claims client 'cf2' { param($j) $j.last -eq 'AlreadyHasHome' } 30
    Check 'host refuses the client a second home' ($f2 -match 'sent request' -and $cf2.Ok -and $cf2.Json.phase -eq 'HasHome' -and [int]$cf2.Json.home -eq $clientHome) ("{0} -> phase={1} home={2} last={3} '{4}'" -f ($f2 -replace '^.*=> ', ''), $cf2.Json.phase, $cf2.Json.home, $cf2.Json.last, $cf2.Json.lastMessage)
    $hr1 = Invoke-Oni host "claim $clientHome" 30
    Check 'host cannot claim the client home' ($hr1 -match 'TakenByOther') ($hr1 -replace '^.*=> ', '')
    if (-not $Server) {
        $hr2 = Invoke-Oni host 'claim first' 30
        Check 'host cannot claim a second home' ($hr2 -match 'AlreadyHasHome') ($hr2 -replace '^.*=> ', '')
    }
    Start-Sleep -Seconds 2
    "INFO host 'Claim refused' lines: {0} -> {1}" -f $refusedBefore, (Count-Log host 'Claim refused')
    $hd2 = Get-Dupes host 'h2r'; $cd2 = Get-Dupes client 'c2r'
    Check 'refusals printed nobody' ($hd2.Count -eq $startDupes.Count + 3 -and $cd2.Count -eq $hd2.Count) "host=$($hd2.Count) client=$($cd2.Count)"
    $hc2 = Wait-Claims host 'h2b' { param($j) $true } 5
    $cc2 = Wait-Claims client 'c2b' { param($j) $true } 5
    $diffs = @(Compare-Claims $hc2.Json $cc2.Json)
    Check 'claims still match after the refusals' ($diffs.Count -eq 0 -and $hc2.Json.claimed -eq 2) ($(if ($diffs.Count -eq 0) { "claimed=$($hc2.Json.claimed)" } else { $diffs -join '; ' }))
    # --- 4. save, quit, reload, rejoin -------------------------------------------------------------------
    $allIds = Get-NetIds $hd2
    $s = Invoke-Oni host 'save' 180
    "SAVE $s"
    Check 'host saved the colony' ($s -match 'saved .*claims=2') $s
    Invoke-Oni client 'quit' 15 | Out-Null
    Invoke-Oni host 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
    Stop-OniProcesses
    $quitDone = $true
    Save-Phase 'p1'

    if (-not $SkipReload) {
        Clear-OniHarness host; Clear-OniHarness client
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" }
        $t3 = Get-Date
        Start-OniInstance host -Server:$Server
        $quitDone = $false
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready after the reload' }
        $r3 = Wait-Status host 'inSession=True.*inGame=True' 600
        "HOST RELOADED after {0:N0}s (from launch {1:N0}s): {2}" -f $r3.Seconds, ((Get-Date) - $t3).TotalSeconds, $r3.Status
        if (-not $r3.Ok) { throw 'host did not reload the universe save' }
        "UNIVERSE " + (Invoke-Oni host 'universe' 20)
        Show-LogLines host 'Loaded .* known players|\[SharedUniverse\] Save data' 4
        $h3 = Wait-Claims host 'h3' { param($j) $j.shared } 30
        $a = Get-Home $h3.Json $homeA; $b = Get-Home $h3.Json $homeB
        $crewA = if ($homeA -eq $start.world) { $startDupes.Count } else { 3 }
        $crewB = if ($homeB -eq $start.world) { $startDupes.Count } else { 3 }
        # "founded" marks a home whose crew was printed; the start world's crew came with worldgen.
        Check 'first claim persisted' ($null -ne $a -and $a.owner -eq $keyA -and $a.discovered -and $a.dupes -eq $crewA -and ($homeA -eq $start.world -or $a.founded)) (Show-Home $a)
        Check 'second claim persisted' ($null -ne $b -and $b.owner -eq $keyB -and $b.discovered -and $b.dupes -eq $crewB -and ($homeB -eq $start.world -or $b.founded)) (Show-Home $b)
        $hd3 = Get-Dupes host 'h3'
        $wh3 = Get-Worlds host 'h3'
        "WORLDS host after reload: " + $wh3.Line
        Check 'reloaded dump: crews on their homes, nobody twice' ((Get-WorldDupes $hd3 $homeA).Count -eq $crewA -and (Get-WorldDupes $hd3 $homeB).Count -eq $crewB -and (Get-NetIds $hd3) -eq $allIds) ("w{0}={1} w{2}={3} total={4} ids same={5}" -f $homeA, (Get-WorldDupes $hd3 $homeA).Count, $homeB, (Get-WorldDupes $hd3 $homeB).Count, $hd3.Count, ((Get-NetIds $hd3) -eq $allIds))
        Check 'reloaded worlds: both homes discovered' ((Get-World $wh3.List $homeA).discovered -eq $true -and (Get-World $wh3.List $homeB).discovered -eq $true -and (Get-World $wh3.List $start.world).discovered -eq $true) ("discovered=" + (Get-Discovered $wh3.List))

        # Player A rejoins with the auto claim still on: a client that already has a home must not claim again.
        Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = 'first' }
        Start-OniInstance client
        if (-not (Wait-OniReady client 90)) { throw 'client harness not ready for the rejoin' }
        $c3s = Wait-Status client 'client=InGame' 600
        "CLIENT REJOINED after {0:N0}s: {1}" -f $c3s.Seconds, $c3s.Status
        if (-not $c3s.Ok) { throw 'client did not rejoin' }
        $c3 = Wait-Claims client 'c3' { param($j) $j.phase -eq 'HasHome' } 60
        Check 'rejoined client still owns its home' ($c3.Ok -and [int]$c3.Json.home -eq $homeA -and $c3.Json.localKey -eq $keyA) ("phase={0} home={1} auto attempts: {2}" -f $c3.Json.phase, $c3.Json.home, ($c3.Line -replace '^.*auto=', ''))
        Start-Sleep -Seconds 3
        $hd4 = Get-Dupes host 'h4'; $cd4 = Get-Dupes client 'c4'
        Check 'rejoin: same duplicants on both sides, nobody printed twice' ((Get-NetIds $hd4) -eq $allIds -and (Get-NetIds $cd4) -eq $allIds) ("host={0} client={1} expected={2}" -f $hd4.Count, $cd4.Count, @($allIds -split ',').Count)
        Check 'rejoin: no claim was processed again' ((Count-Log host '\] Claim ') -eq 0 -and (Count-Log client 'Auto claim') -eq 0) ("host claim lines={0} client auto-claim lines={1}" -f (Count-Log host '\] Claim '), (Count-Log client 'Auto claim'))
        $wc4 = Get-Worlds client 'c4'
        Check 'rejoin: same discovered worlds on both sides' ((Get-Discovered $wh3.List) -eq (Get-Discovered $wc4.List)) ("host={0} client={1}" -f (Get-Discovered $wh3.List), (Get-Discovered $wc4.List))
        $diffs = @(Compare-Claims (Wait-Claims host 'h4' { param($j) $true } 5).Json $c3.Json)
        Check 'rejoin: claims match on host and client' ($diffs.Count -eq 0) ($diffs -join '; ')
        $s4 = Invoke-Oni host 'status' 20
        if ((Get-Field $s4 'paused') -ne 'True') { $p = Test-Toggle host 'True'; Check 'host pauses for the rejoin diff' $p.Ok $p.Detail }
        Start-Sleep -Seconds 8
        $e = Invoke-EntDiff 'rejoin'
        $e.Lines
        Check 'per-entity diff 0 after reload and rejoin' ($e.Divergent -eq 0) "divergent=$($e.Divergent)"
        Get-BranchLog 'rejoin'

        # --- 5. both run at speed 3 with crews on two worlds, then compare ---------------------------------
        $s5 = Invoke-Oni host 'status' 20
        if ((Get-Field $s5 'paused') -eq 'True') { $p = Test-Toggle host 'False'; "RESUME before the run: " + $p.Detail }
        Invoke-Oni host 'speed 2' 20 | Out-Null
        $s5 = Invoke-Oni host 'status' 20
        $runStart = Get-Date; $time0 = [double](Get-Field $s5 'time')
        "RUN {0} min at speed 3 from game time {1} (paused={2}), crews on w{3} and w{4}" -f $RunMinutes, $time0, (Get-Field $s5 'paused'), $homeA, $homeB
        $runEnd = $runStart.AddMinutes($RunMinutes); $nextReport = $runStart.AddSeconds(60)
        while ((Get-Date) -lt $runEnd) {
            Start-Sleep -Seconds 5
            Assert-OniSingle
            if ((Get-Date) -ge $nextReport) {
                $nextReport = $nextReport.AddSeconds(60)
                $hs = Invoke-Oni host 'status' 20; $cs = Invoke-Oni client 'status' 20
                "  t+{0:N0}s host time={1} speed={2} paused={3} ids={4} | client time={5} paused={6} ids={7}" -f ((Get-Date) - $runStart).TotalSeconds, (Get-Field $hs 'time'), (Get-Field $hs 'speed'), (Get-Field $hs 'paused'), (Get-Field $hs 'ids'), (Get-Field $cs 'time'), (Get-Field $cs 'paused'), (Get-Field $cs 'ids')
            }
        }
        $hs = Invoke-Oni host 'status' 20
        $wall = ((Get-Date) - $runStart).TotalSeconds
        "RATE host game seconds per wall second: {0:N2} ({1:N1} game s in {2:N0} s; 3.00 = full speed 3)" -f (([double](Get-Field $hs 'time') - $time0) / $wall), ([double](Get-Field $hs 'time') - $time0), $wall
        Get-Process OxygenNotIncluded | ForEach-Object { "  proc pid={0} cpu_s={1:N0} ws_mb={2:N0} path={3}" -f $_.Id, $_.CPU, ($_.WorkingSet64 / 1MB), $_.Path }
        $p = Test-Toggle host 'True'
        Check 'host pauses after the run' $p.Ok $p.Detail
        Start-Sleep -Seconds 8
        $hs = Invoke-Oni host 'status' 20; $cs = Invoke-Oni client 'status' 20
        "CLOCK host={0} client={1} cycle host={2} client={3}" -f (Get-Field $hs 'time'), (Get-Field $cs 'time'), (Get-Field $hs 'cycle'), (Get-Field $cs 'cycle')
        Check 'clocks agree after the run' ([Math]::Abs([double](Get-Field $hs 'time') - [double](Get-Field $cs 'time')) -lt 1.0) ("host={0} client={1}" -f (Get-Field $hs 'time'), (Get-Field $cs 'time'))
        Compare-Census 'run' | Select-Object -First 30
        "RECON host: " + ((Invoke-Oni host 'recon' 20) -replace '^.*=> ', '')
        "RECON client: " + ((Invoke-Oni client 'recon' 20) -replace '^.*=> ', '')
        $e = Invoke-EntDiff 'run'
        $e.Lines
        Check 'per-entity diff 0 after the run (all worlds)' ($e.Divergent -eq 0) "divergent=$($e.Divergent)"
        Get-BranchLog 'run'
        $hd5 = Get-Dupes host 'h5'; $cd5 = Get-Dupes client 'c5'
        $perWorld = foreach ($wid in (@($start.world, $homeA, $homeB) | Sort-Object -Unique)) { "w{0}: host={1} client={2} same={3}" -f $wid, (Get-WorldDupes $hd5 $wid).Count, (Get-WorldDupes $cd5 $wid).Count, ((Get-NetIds (Get-WorldDupes $hd5 $wid)) -eq (Get-NetIds (Get-WorldDupes $cd5 $wid))) }
        Check 'after the run: same crews on the same worlds' ((Get-NetIds $hd5) -eq $allIds -and (Get-NetIds $cd5) -eq $allIds -and @($perWorld | Where-Object { $_ -match 'same=False' }).Count -eq 0) ($perWorld -join '; ')
        foreach ($step in @(@('host', 'False'), @('client', 'True'), @('client', 'False'), @('host', 'True'))) {
            $p = Test-Toggle $step[0] $step[1]
            Check "pause/resume: $($step[0]) toggles to paused=$($step[1])" $p.Ok $p.Detail
            Start-Sleep -Seconds 2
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
        Invoke-Oni client 'quit' 15 | Out-Null
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    } else {
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    Remove-Item "$script:OniRoot\host\env.txt", "$script:OniRoot\client\env.txt" -Force -ErrorAction SilentlyContinue
    Save-Phase 'final'
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
