# Duplicant death sync on 188 (listen server, LAN, one host + one client, warehouse save):
#  1. start host and client, wait until both are in game and unpaused;
#  2. compare initial duplicant NetId sets and live counts;
#  3. kill X on the client first: blocked locally, host and client still show X alive;
#  4. kill X on the host: wait until X is dead and no longer live on the host;
#  5. wait until X is dead and no longer live on the client, live counts match (one fewer), Applied >= 1;
#  6. client quits and rejoins: X stays dead and not live on the client, live counts match;
#  7. wait >35s while running: host RosterSent >= 1, client has no errors;
#  8. quit both instances, restore warehouse.sav and mods.json, verify Player.logs have no [ERROR].
param([string[]]$AllowErrorPattern = @())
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
function Stop-Instance([string]$Instance) {
    $exe = "D:\oni-test\$Instance\OxygenNotIncluded.exe"
    $running = @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
    if ($running.Count -eq 0) { return }
    Invoke-Oni $Instance 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }).Count -gt 0) { Start-Sleep -Seconds 1 }
    Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | ForEach-Object { "force stopping $Instance pid=$($_.Id)"; Stop-Process -Id $_.Id -Force }
}
function Get-Dupes([string]$Instance, [string]$Tag) {
    Invoke-Oni $Instance "dupes $Tag" 30 | Out-Null
    return @(Get-OniJson $Instance "dupes_$Tag")
}
function Find-Dupe($Dupes, [int]$NetId) {
    return $Dupes | Where-Object { [int]$_.netId -eq $NetId } | Select-Object -First 1
}
function Wait-DupeDead([string]$Instance, [int]$NetId, [int]$TimeoutSec, [string]$Tag) {
    $t0 = Get-Date; $deadline = $t0.AddSeconds($TimeoutSec); $d = $null; $all = @()
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $all = Get-Dupes $Instance $Tag
        $d = Find-Dupe $all $NetId
        if ($d -and $d.dead -eq $true -and $d.live -eq $false) {
            return @{ Ok = $true; Seconds = ((Get-Date) - $t0).TotalSeconds; Dupe = $d; All = $all }
        }
        Start-Sleep -Milliseconds 700
    }
    return @{ Ok = $false; Seconds = ((Get-Date) - $t0).TotalSeconds; Dupe = $d; All = $all }
}
function Get-LiveCount($Dupes) { return @($Dupes | Where-Object { $_.live -eq $true }).Count }
function Get-NetIdList($Dupes) { return (@($Dupes | ForEach-Object { [int]$_.netId } | Sort-Object) -join ',') }

$run = 'D:\oni-test\runs\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-death'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
$save = 'D:\oni-test\host\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav'
Copy-Item $save "$run\warehouse.sav.before"
Remove-Item D:\oni-test\host\harness\*, D:\oni-test\client\harness\* -Force -ErrorAction SilentlyContinue
try {
    # 1. Start host and client
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $r = Wait-Status host 'inSession=True.*inGame=True' 300
    "HOST READY after {0:N0}s: {1}" -f $r.Seconds, $r.Status
    if (-not $r.Ok) { throw 'host did not load the save and start the server' }

    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $c = Wait-Status client 'client=InGame' 300
    "CLIENT READY after {0:N0}s: {1}" -f $c.Seconds, $c.Status
    if (-not $c.Ok) { throw 'client did not get into the game' }

    Invoke-Oni host 'toggle' 20 | Out-Null
    $hr = Wait-Status host 'paused=False' 30
    $cr = Wait-Status client 'paused=False' 30
    Check 'host and client running after manual unpause' ($hr.Ok -and $cr.Ok) "host=$($hr.Ok) client=$($cr.Ok)"
    Invoke-Oni host 'speed 1' 20 | Out-Null

    # 2. Initial duplicant census
    $hd0 = Get-Dupes host 'h0'
    $cd0 = Get-Dupes client 'c0'
    $hIds0 = Get-NetIdList $hd0
    $cIds0 = Get-NetIdList $cd0
    $hLive0 = Get-LiveCount $hd0
    $cLive0 = Get-LiveCount $cd0
    Check 'initial duplicant NetId sets match' ($hd0.Count -gt 0 -and $hIds0 -eq $cIds0) "count=$($hd0.Count) ids=$hIds0"
    Check 'initial live duplicant counts match' ($hLive0 -gt 0 -and $hLive0 -eq $cLive0) "host=$hLive0 client=$cLive0"

    $target = $hd0 | Where-Object { $_.live -eq $true -and $_.dead -eq $false -and [int]$_.netId -ne 0 } | Select-Object -First 1
    if (-not $target) { throw 'no live duplicant found to kill' }
    $targetNetId = [int]$target.netId
    $targetName = $target.name
    "TARGET duplicant: $targetName netId=$targetNetId"

    # 3. Client kill must be blocked
    $ck = Invoke-Oni client "kill $targetNetId" 20
    "CLIENT KILL: $ck"
    Start-Sleep -Seconds 5
    Assert-OniSingle
    $cd1 = Get-Dupes client 'c1'
    $hd1 = Get-Dupes host 'h1'
    $cDupe1 = Find-Dupe $cd1 $targetNetId
    $hDupe1 = Find-Dupe $hd1 $targetNetId
    $cDeaths1 = Invoke-Oni client 'deaths' 20
    "CLIENT DEATHS after client kill: $cDeaths1"
    $blocked = [int](Get-Field $cDeaths1 'blocked')
    Check 'client kill keeps target alive on client' ($cDupe1 -and $cDupe1.dead -eq $false -and $cDupe1.dying -eq $false) "dead=$($cDupe1.dead) dying=$($cDupe1.dying)"
    Check 'client kill increments Blocked counter' ($blocked -ge 1) "blocked=$blocked"
    Check 'client kill keeps target alive on host' ($hDupe1 -and $hDupe1.live -eq $true -and $hDupe1.dead -eq $false) "live=$($hDupe1.live) dead=$($hDupe1.dead)"

    # 4. Host kill
    $hk = Invoke-Oni host "kill $targetNetId" 20
    "HOST KILL: $hk"
    $hw = Wait-DupeDead host $targetNetId 60 'hpoll'
    Check 'target dies on host within 60s' $hw.Ok ("+{0:N1}s dead={1} live={2}" -f $hw.Seconds, $hw.Dupe.dead, $hw.Dupe.live)

    # 5. Client syncs death
    $cw = Wait-DupeDead client $targetNetId 15 'cpoll'
    Check 'target dies on client within 15s' $cw.Ok ("+{0:N1}s dead={1} live={2}" -f $cw.Seconds, $cw.Dupe.dead, $cw.Dupe.live)
    $hd2 = Get-Dupes host 'h2'
    $cd2 = Get-Dupes client 'c2'
    $hLive2 = Get-LiveCount $hd2
    $cLive2 = Get-LiveCount $cd2
    $cDeaths2 = Invoke-Oni client 'deaths' 20
    "CLIENT DEATHS after sync: $cDeaths2"
    $applied2 = [int](Get-Field $cDeaths2 'applied')
    Check 'live counts match after death and drop by 1' ($hLive2 -eq ($hLive0 - 1) -and $cLive2 -eq $hLive2) "before=$hLive0 host=$hLive2 client=$cLive2"
    Check 'client Applied counter >= 1' ($applied2 -ge 1) "applied=$applied2"

    # 6. Client quits and rejoins
    Copy-Item D:\oni-test\client\harness "$run\p1-client-harness" -Recurse -ErrorAction SilentlyContinue
    Stop-Instance client
    Start-Sleep -Seconds 2
    Remove-Item D:\oni-test\client\harness\* -Force -ErrorAction SilentlyContinue
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready on rejoin' }
    $c2 = Wait-Status client 'client=InGame' 300
    "CLIENT REJOINED after {0:N0}s: {1}" -f $c2.Seconds, $c2.Status
    if (-not $c2.Ok) { throw 'client did not get into the game on rejoin' }
    Invoke-Oni host 'toggle' 20 | Out-Null
    $cr2 = Wait-Status client 'paused=False' 30
    Check 'client running after rejoin and manual unpause' $cr2.Ok $cr2.Status

    $hd3 = Get-Dupes host 'h3'
    $cd3 = Get-Dupes client 'c3'
    $cDupe3 = Find-Dupe $cd3 $targetNetId
    $hLive3 = Get-LiveCount $hd3
    $cLive3 = Get-LiveCount $cd3
    Check 'rejoined client sees target dead and not live' ($cDupe3 -and $cDupe3.dead -eq $true -and $cDupe3.live -eq $false) "dead=$($cDupe3.dead) live=$($cDupe3.live)"
    Check 'rejoined client live count matches host' ($cLive3 -eq $hLive3 -and $hLive3 -eq ($hLive0 - 1)) "host=$hLive3 client=$cLive3"

    # 7. Wait >35s for periodic corpse roster sync
    Start-Sleep -Seconds 38
    Assert-OniSingle
    $hDeaths = Invoke-Oni host 'deaths' 20
    $cDeaths3 = Invoke-Oni client 'deaths' 20
    $cStatus = Invoke-Oni client 'status' 20
    "HOST DEATHS after roster wait: $hDeaths"
    "CLIENT DEATHS after roster wait: $cDeaths3"
    $rosterSent = [int](Get-Field $hDeaths 'roster')
    Check 'host periodic corpse roster sent >= 1' ($rosterSent -ge 1) "roster=$rosterSent ($hDeaths)"
    Check 'client stays in game cleanly after roster' ($cStatus -match 'client=InGame') $cStatus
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
    foreach ($instance in 'host', 'client') {
        Copy-Item "D:\oni-test\$instance\harness" "$run\final-$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "D:\oni-test\$instance\Player.log" "$run\final-$instance-Player.log" -ErrorAction SilentlyContinue
    }
    if (-not (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) {
        Copy-Item $save "$run\warehouse.sav.after"
        Copy-Item "$run\warehouse.sav.before" $save -Force
        "save restored identical=" + ((Get-FileHash $save).Hash -eq (Get-FileHash "$run\warehouse.sav.before").Hash)
    } else { 'save NOT restored: ONI still running' }
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
