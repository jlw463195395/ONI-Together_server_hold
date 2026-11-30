# M6 per-player research and schedules on 188, driven by the TestHarness "research" and "schedules" commands. The host
# generates a new universe without clicks and hosts it (listen server; -Server: dedicated); the client joins and claims the
# first fresh home (ONI_TOGETHER_AUTO_CLAIM=first,random). Players come from the claim data, never by name.
#  1. both sides resolve per-player research and schedules (-GlobalResearch: research stays global); a listen host owns
#     the start world's schedule (its crew's shared schedule was adopted), research migrated vanilla's (empty) queue.
#  2. the client's crew sits in the client's own schedule on both sides; owners agree per index; each side's default view
#     shows its own schedules and hides the other player's; "view next" switches player and "own" changes an owner.
#  3. research: host and client pick different techs; each side's vanilla queue shows its own target, both see both
#     targets; a station on the client's home feeds the client's queue, unclaimed worlds feed the default owner.
#  4. both pick the same tech: points from both owners add to the one tech, it completes for both, both queues clear,
#     the tech is researched on the client too.
#  5. save, quit, reload, rejoin (-SkipReload skips): targets and schedule owners survive, no second migration.
# Ends by quitting both, restoring mods.json and the screen settings; artifacts go to D:\oni-test\runs\<time>-per-player.
# Parse-checked only when written (2026-11-30); see docs/progress/2026-11-30-m6-per-player.md for what 188 must confirm.
param([int]$Seed = 424244, [string]$Colony = 'OTPerPlayerTest', [int]$WorldGenTimeoutSec = 1800, [switch]$Server,
      [switch]$GlobalResearch, [switch]$SkipReload, [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. D:\oni-test\scripts\oni_ctl.ps1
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
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Recurse -Force -ErrorAction SilentlyContinue
}
function Save-Phase([string]$Phase) {
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$Phase-$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$Phase-$instance-Player.log" -ErrorAction SilentlyContinue
    }
}
function Show-LogLines([string]$Instance, [string]$Pattern, [int]$Max) {
    @(Select-String -Path "$script:OniRoot\$Instance\Player.log" -Pattern $Pattern -ErrorAction SilentlyContinue | Select-Object -First $Max) |
        ForEach-Object { $t = $_.Line.Trim(); "  LOG {0}: {1}" -f $Instance, $t.Substring(0, [Math]::Min(260, $t.Length)) }
}
function Stop-Both([switch]$HostOnly) {
    if (-not $HostOnly) { Invoke-Oni client 'quit' 15 | Out-Null }
    Invoke-Oni host 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
    Stop-OniProcesses
}
function Start-Host([hashtable]$Env, [string]$Phase) {
    Clear-OniHarness host; Clear-OniHarness client
    Set-OniEnv host $Env
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw "host harness not ready ($Phase)" }
    $r = Wait-Status host 'inSession=True.*inGame=True' 600
    "HOST LOADED ($Phase): " + $r.Status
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
function Set-HostPaused([bool]$Paused) {
    $s = Invoke-Oni host 'status' 20
    if (($s -match ' paused=True') -ne $Paused) { Invoke-Oni host 'toggle' 20 | Out-Null }
    $w = Wait-Status host (' paused=' + $Paused) 15
    Wait-Status client (' paused=' + $Paused) 15 | Out-Null
    return $w.Ok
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
function Wait-Research([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) { Wait-Json $Instance "research $Name" "research_$Name" $Until $TimeoutSec }
function Wait-Schedules([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) { Wait-Json $Instance "schedules $Name" "schedules_$Name" $Until $TimeoutSec }
function Get-Owner($Json, [string]$Key) { return @($Json.owners | Where-Object { "$($_.owner)" -eq $Key }) | Select-Object -First 1 }
function Get-Target($Json, [string]$Key) { $o = Get-Owner $Json $Key; if ($null -eq $o) { return '' }; return "$($o.target)" }
function Short([string]$Key) { if ($Key -eq '') { return 'unowned' }; return $Key.Substring(0, [Math]::Min(13, $Key.Length)) }
function Show-Research($Json) {
    return ("mode={0} default={1} vanilla={2}/{3} " -f $Json.mode, (Short "$($Json.default)"), $Json.vanillaTarget, $Json.vanillaActive) +
        ((@($Json.owners) | ForEach-Object { "{0}->{1} active={2} {3:N0}%" -f (Short "$($_.owner)"), $_.target, $_.active, [double]$_.percent }) -join '; ')
}
function Show-Schedules($Json) {
    return ("view={0} " -f (Short "$($Json.view)")) + ((@($Json.schedules) | ForEach-Object { "#{0} {1}={2} dupes={3} vis={4}" -f $_.index, $_.name, (Short "$($_.owner)"), @($_.dupes).Count, $_.visible }) -join '; ')
}
# Owner key per schedule index ("" = shared), joined, to compare host and client.
function Get-OwnerLine($Json) { return ((@($Json.schedules) | Sort-Object { [int]$_.index } | ForEach-Object { "$($_.name)=$($_.owner)" }) -join '|') }
# Every non-bionic duplicant on $World sits in a schedule owned by $Key (bionics keep vanilla's bionic default schedule).
function Test-CrewIn($Json, [int]$World, [string]$Key) {
    $n = 0
    foreach ($s in @($Json.schedules)) {
        foreach ($d in @($s.dupes)) {
            if ([int]$d.world -ne $World) { continue }
            if ($d.bionic -eq $true) { continue }
            $n++
            if ("$($s.owner)" -ne $Key) { return $false }
        }
    }
    return $n -gt 0
}
# First "avail" tech ids with their costs: @{ Id; Costs = @{ type = points } }.
function Get-AvailTechs([string]$Instance) {
    $line = Invoke-Oni $Instance 'research avail 12' 20
    $text = if ($line -match '=> avail (.*)$') { $Matches[1].Trim() } else { '' }
    $list = @()
    foreach ($item in @($text -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^(\w+)\[(.*)\]$' })) {
        if ($item -match '^(\w+)\[(.*)\]$') {
            $id = $Matches[1]
            $costSpec = $Matches[2]
            $costs = @{}
            foreach ($c in @($costSpec -split '\+' | Where-Object { $_ -match '=' })) { $kv = $c -split '='; $costs[$kv[0]] = [double]$kv[1] }
            $list += @{ Id = $id; Costs = $costs }
        }
    }
    return ,$list
}

$perPlayerResearch = -not $GlobalResearch
"MODE seed=$Seed colony=$Colony server=$Server perPlayerResearch=$perPlayerResearch reload=$(-not $SkipReload)"
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-per-player'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
$quitDone = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
"SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save) -join ' | ')
Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
try {
    # --- 1. new universe; both features resolve on the host ---------------------------------------------------
    $hostEnv = @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
    if ($GlobalResearch) { $hostEnv['ONI_TOGETHER_PER_PLAYER_RESEARCH'] = '0' }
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
    $researchText = if ($perPlayerResearch) { 'per-player' } else { 'global' }
    Check 'settings report both per-player switches' ($settingsLine -match "research=$researchText" -and $settingsLine -match 'schedules=per-player') $settingsLine

    $hc = Wait-Claims host 'h0c' { param($j) $j.shared } 30
    $start = [int](@($hc.Json.homes | Where-Object { $_.start }) | Select-Object -First 1).world
    $hostKey = "$($hc.Json.localKey)"
    $r0 = Wait-Research host 'r0' { param($j) $j.mode -ne '' } 60
    "HOST RESEARCH " + (Show-Research $r0.Json)
    $wantMode = if ($perPlayerResearch) { 'PerPlayer' } else { 'Global' }
    Check 'host research mode' ($r0.Ok -and $r0.Json.mode -eq $wantMode -and $r0.Json.authority) ("mode={0} authority={1}" -f $r0.Json.mode, $r0.Json.authority)
    if ($perPlayerResearch) { Check 'host migrated vanilla research once' ($r0.Json.migrated -eq $true) ("migrated={0} to={1} tech='{2}'" -f $r0.Json.migrated, (Short "$($r0.Json.migratedTo)"), $r0.Json.migratedTech) }
    $s0 = Wait-Schedules host 's0' { param($j) $j.mode -eq 'PerPlayer' } 60
    "HOST SCHEDULES " + (Show-Schedules $s0.Json)
    Check 'host runs per-player schedules' $s0.Ok "mode=$($s0.Json.mode)"
    if (-not $Server) {
        $s0b = Wait-Schedules host 's0b' { param($j) Test-CrewIn $j $start $hostKey } 30
        Check 'listen host owns the start world crew schedule' $s0b.Ok (Show-Schedules $s0b.Json)
    }

    # --- 2. the client claims; its crew gets its own schedule ----------------------------------------------------
    Join-Client @{ ONI_TOGETHER_AUTO_CLAIM = 'first,random' } 'join'
    $c0 = Wait-Claims client 'c0' { param($j) $j.phase -eq 'HasHome' } 180
    if (-not $c0.Ok) { throw "client got no home: phase=$($c0.Json.phase) last=$($c0.Json.last)" }
    $clientHome = [int]$c0.Json.home
    $clientKey = "$($c0.Json.localKey)"
    "CLIENT HOME w$clientHome key=$(Short $clientKey)"
    Set-HostPaused $false | Out-Null
    Start-Sleep -Seconds 5
    if (-not (Set-HostPaused $true)) { 'INFO host did not report a pause' }
    Start-Sleep -Seconds 2
    $s1 = Wait-Schedules host 's1' { param($j) Test-CrewIn $j $clientHome $clientKey } 30
    "HOST SCHEDULES " + (Show-Schedules $s1.Json)
    Show-LogLines host '\[PerPlayer\] Home w' 4
    Check 'host: the client crew is in the client schedule' $s1.Ok (Show-Schedules $s1.Json)
    $s1c = Wait-Schedules client 's1c' { param($j) (Get-OwnerLine $j) -eq (Get-OwnerLine $s1.Json) } 30
    "CLIENT SCHEDULES " + (Show-Schedules $s1c.Json)
    Check 'client has the same schedule owners as the host' $s1c.Ok ("host: {0} || client: {1}" -f (Get-OwnerLine $s1.Json), (Get-OwnerLine $s1c.Json))
    Check 'client: its crew is in its own schedule' (Test-CrewIn $s1c.Json $clientHome $clientKey) (Show-Schedules $s1c.Json)
    $mine = @($s1c.Json.schedules | Where-Object { "$($_.owner)" -eq $clientKey })
    $theirs = @($s1c.Json.schedules | Where-Object { "$($_.owner)" -ne $clientKey -and "$($_.owner)" -ne '' -and @($_.dupes | Where-Object { "$($_.owner)" -eq $clientKey }).Count -eq 0 })
    Check 'client view shows its schedules and hides the other player''s' ($mine.Count -ge 1 -and @($mine | Where-Object { -not $_.visible }).Count -eq 0 -and @($theirs | Where-Object { $_.visible }).Count -eq 0) (Show-Schedules $s1c.Json)
    $v = Invoke-Oni client 'schedules view next' 20
    $s2c = Wait-Schedules client 's2c' { param($j) "$($j.view)" -ne $clientKey } 10
    Check 'view next switches to another player' ($s2c.Ok -and @($s2c.Json.schedules | Where-Object { "$($_.owner)" -eq "$($s2c.Json.view)" -and -not $_.visible }).Count -eq 0) ("$v :: " + (Show-Schedules $s2c.Json))
    Invoke-Oni client 'schedules view me' 20 | Out-Null
    $shared = @($s1.Json.schedules | Where-Object { "$($_.owner)" -eq '' -and @($_.dupes).Count -eq 0 }) | Select-Object -First 1
    if ($null -ne $shared) {
        $own = Invoke-Oni client "schedules own $($shared.index) $clientKey" 20
        $s3 = Wait-Schedules host 's3' { param($j) "$((@($j.schedules | Where-Object { [int]$_.index -eq [int]$shared.index }) | Select-Object -First 1).owner)" -eq $clientKey } 15
        Check 'an owner set on the client reaches the host' $s3.Ok ("$own :: " + (Show-Schedules $s3.Json))
    } else { 'INFO no empty shared schedule to hand over' }

    # --- 3./4. research ---------------------------------------------------------------------------------------
    if ($perPlayerResearch) {
        $avail = Get-AvailTechs host
        "AVAIL " + ((@($avail) | ForEach-Object { "{0}[{1}]" -f $_.Id, (($_.Costs.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join '+') }) -join ' ')
        if (@($avail).Count -lt 2) { throw 'fewer than two researchable techs' }
        $t1 = $avail[0]; $t2 = $avail[1]
        "HOST SET " + (Invoke-Oni host "research set $(if ($Server) { 'world:' + $start } else { 'me' }) $($t1.Id)" 20)
        "CLIENT SET " + (Invoke-Oni client "research set me $($t2.Id)" 20)
        $hostOwner = if ($Server) { '' } else { $hostKey }
        $r1 = Wait-Research host 'r1' { param($j) (Get-Target $j $clientKey) -eq $t2.Id } 20
        "HOST RESEARCH " + (Show-Research $r1.Json)
        Check 'host holds both targets' ($r1.Ok -and ($Server -or (Get-Target $r1.Json $hostKey) -eq $t1.Id)) (Show-Research $r1.Json)
        $r1c = Wait-Research client 'r1c' { param($j) (Get-Target $j $clientKey) -eq $t2.Id -and $j.vanillaTarget -eq $t2.Id } 20
        "CLIENT RESEARCH " + (Show-Research $r1c.Json)
        Check 'client queue is its own; it sees the host target' ($r1c.Ok -and ($Server -or (Get-Target $r1c.Json $hostKey) -eq $t1.Id)) (Show-Research $r1c.Json)
        if (-not $Server) { Check 'host vanilla queue shows the host target' ($r1.Json.vanillaTarget -eq $t1.Id) ("vanilla={0}" -f $r1.Json.vanillaTarget) }
        $route = Invoke-Oni host "research route $clientHome" 20
        Check 'a station on the client home feeds the client' ($route -match ("-> " + [regex]::Escape((Short $clientKey)))) $route
        $routeStart = Invoke-Oni host "research route $start" 20
        "ROUTE start " + $routeStart
        Check 'research screen text is built on the client' ("$($r1c.Json.screenText)" -ne '') ("text=" + ("$($r1c.Json.screenText)" -replace "`n", ' / '))

        # Same tech for both: points of both owners add up, it completes for both.
        "CLIENT SET " + (Invoke-Oni client "research set me $($t1.Id)" 20)
        $r2 = Wait-Research host 'r2' { param($j) (Get-Target $j $clientKey) -eq $t1.Id } 20
        Check 'both players research the same tech' ($r2.Ok -and (Get-Owner $r2.Json $clientKey).active -eq $t1.Id) (Show-Research $r2.Json)
        $type = @($t1.Costs.Keys)[0]
        $cost = [double]$t1.Costs[$type]
        $half = [Math]::Max(1, [Math]::Floor($cost / 4))
        $p1 = Invoke-Oni host "research points $clientKey $type $half" 20
        $p2 = Invoke-Oni host "research points $(if ($Server) { 'world:' + $start } else { $hostKey }) $type $half" 20
        "POINTS $p1 || $p2"
        $r3 = Wait-Research host 'r3' { param($j) $true } 10
        $pc = [double](Get-Owner $r3.Json $clientKey).percent
        $expect = 100.0 * (2 * $half) / (@($t1.Costs.Values) | Measure-Object -Sum).Sum
        Check 'points of both owners add to the one tech' ([Math]::Abs($pc - $expect) -lt 1.0) ("percent={0:N1} expected={1:N1}" -f $pc, $expect)
        $rest = 0
        foreach ($k in @($t1.Costs.Keys)) { $need = [double]$t1.Costs[$k] - $(if ($k -eq $type) { 2 * $half } else { 0 }); if ($need -gt 0) { "POINTS " + (Invoke-Oni host "research points $clientKey $k $need" 20) } }
        $r4 = Wait-Research host 'r4' { param($j) (Get-Target $j $clientKey) -eq '' } 15
        Check 'the shared tech completes and clears both queues' ($r4.Ok -and ($Server -or (Get-Target $r4.Json $hostKey) -eq '')) (Show-Research $r4.Json)
        $r4c = Wait-Research client 'r4c' { param($j) (Get-Target $j $clientKey) -eq '' -and $j.vanillaTarget -eq '' } 15
        Check 'the client sees it researched and its queue empty' $r4c.Ok (Show-Research $r4c.Json)
        "CLIENT SET " + (Invoke-Oni client "research set me $($t2.Id)" 20)
        $r5 = Wait-Research host 'r5' { param($j) (Get-Target $j $clientKey) -eq $t2.Id } 15
        Check 'the client picks again' $r5.Ok (Show-Research $r5.Json)
    } else {
        $g = Wait-Research client 'g1' { param($j) $j.mode -eq 'Global' } 20
        Check 'client follows global research' $g.Ok "mode=$($g.Json.mode)"
        $refused = Invoke-Oni host 'research set me Jobs' 20
        Check 'per-player commands refuse in global mode' ($refused -match 'global research mode') $refused
    }

    # --- 5. save, reload, rejoin --------------------------------------------------------------------------------
    if (-not $SkipReload) {
        $before = Wait-Research host 'r6' { param($j) $true } 10
        $sb = Wait-Schedules host 's6' { param($j) $true } 10
        $sv = Invoke-Oni host 'save' 180
        Check 'host saved' ($sv -match 'saved ') $sv
        $path = if ($sv -match 'saved (\S+\.sav)') { $Matches[1] } else { $savePath }
        Stop-Both
        $quitDone = $true
        Save-Phase 'p1'
        Start-Host @{ ONI_TOGETHER_AUTO = "host|$path|127.0.0.1|8090" } 'reload'
        $quitDone = $false
        $r7 = Wait-Research host 'r7' { param($j) $j.mode -ne '' } 60
        $tb = ((@($before.Json.owners) | Sort-Object owner | ForEach-Object { "$($_.owner)=$($_.target)" }) -join '|')
        $ta = ((@($r7.Json.owners) | Sort-Object owner | ForEach-Object { "$($_.owner)=$($_.target)" }) -join '|')
        Check 'research targets survive the reload, no second migration' ($r7.Json.migrated -eq $false -and $ta -eq $tb) "before: $tb || after: $ta"
        $s7 = Wait-Schedules host 's7' { param($j) (Get-OwnerLine $j) -eq (Get-OwnerLine $sb.Json) } 30
        Check 'schedule owners survive the reload' $s7.Ok ("before: {0} || after: {1}" -f (Get-OwnerLine $sb.Json), (Get-OwnerLine $s7.Json))
        Join-Client $null 'rejoin'
        $s8 = Wait-Schedules client 's8' { param($j) (Get-OwnerLine $j) -eq (Get-OwnerLine $s7.Json) } 30
        Check 'the rejoined client gets the same owners' $s8.Ok ("host: {0} || client: {1}" -f (Get-OwnerLine $s7.Json), (Get-OwnerLine $s8.Json))
        if ($perPlayerResearch) {
            $r8 = Wait-Research client 'r8' { param($j) (Get-Target $j $clientKey) -eq (Get-Target $r7.Json $clientKey) -and $j.vanillaTarget -eq (Get-Target $r7.Json $clientKey) } 30
            Check 'the rejoined client shows its own queue again' $r8.Ok (Show-Research $r8.Json)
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
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    } else {
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    }
    Remove-Item "$script:OniRoot\host\env.txt", "$script:OniRoot\client\env.txt" -Force -ErrorAction SilentlyContinue
    "SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore) -join ' | ')
    Save-Phase 'final'
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
