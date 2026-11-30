# Player identity on 188 (listen server, LAN, one host + one client, warehouse save). Called
# scenario_universe.ps1 until the m4/claim-flow merge; that name now belongs to the shared-universe claim scenario.
#  1. after the join the host's registry ("universe") lists both players online under persistent guid keys
#     that match each instance's own localKey;
#  2. the client quits and rejoins: it maps back to the same key (prints whether the LAN id changed) and
#     the registry does not grow;
#  3. both quit, the host reloads the save it wrote at the last join: both keys come back (offline), and the
#     client's next join is a Reconnected, not a NewPlayer; both keys are the same as in step 1.
# Quits both instances, restores mods.json and copies every phase's harness folder and Player.log
# (plus the [SharedUniverse] log lines) to D:\oni-test\runs\<time>-identity.
# The host writes its running game back to warehouse.sav at every join (SaveHelper.GetWorldSave), and
# the listen host keeps running between the quit and the rejoin, so the save is put back at the end.
param([string[]]$AllowErrorPattern = @())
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
# "... online=2 [guid:0123abcd...=Name@3 home=-1; guid:...=Name@offline home=-1] claimable=[...]" -> one object per player.
function Get-Players([string]$Line) {
    if ($Line -notmatch 'online=\d+ \[(.*?)\](?: claimable=|\s*$)') { return }
    foreach ($entry in ($Matches[1] -split '; ')) {
        if ($entry -match '^(?<key>[^=]+)=(?<name>.*)@(?<conn>\w+) home=(?<home>-?\d+)$') {
            [pscustomobject]@{ Key = $Matches['key']; Name = $Matches['name']; Conn = $Matches['conn']; Home = $Matches['home'] }
        }
    }
}
function Find-Player($Players, [string]$Key) { return $Players | Where-Object { $_.Key -eq $Key } | Select-Object -First 1 }
function Wait-Universe([string]$Instance, [string]$Pattern, [int]$TimeoutSec) {
    $t0 = Get-Date; $deadline = $t0.AddSeconds($TimeoutSec); $u = ''
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $u = Invoke-Oni $Instance 'universe' 20
        if ($u -match $Pattern) { break }
        Start-Sleep -Milliseconds 700
    }
    return @{ Line = $u; Seconds = ((Get-Date) - $t0).TotalSeconds; Ok = ($u -match $Pattern) }
}
function Start-Phase([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*" -Force -ErrorAction SilentlyContinue
    Start-OniInstance $Instance
    if (-not (Wait-OniReady $Instance 90)) { throw "$Instance harness not ready within 90 s (dev mod not loaded?)" }
    $pattern = if ($Instance -eq 'host') { 'inSession=True.*inGame=True' } else { 'client=InGame' }
    $r = Wait-Status $Instance $pattern 300
    "{0} READY after {1:N0}s: {2}" -f $Instance.ToUpper(), $r.Seconds, $r.Status
    if (-not $r.Ok) { throw "$Instance did not get into the game" }
}
function Stop-Instance([string]$Instance) {
    Invoke-Oni $Instance 'quit' 15 | Out-Null
    $exe = "$script:OniRoot\$Instance\OxygenNotIncluded.exe"
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }).Count -gt 0) { Start-Sleep -Seconds 1 }
    Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | ForEach-Object { "force stopping $Instance pid=$($_.Id)"; Stop-Process -Id $_.Id -Force }
}
function Save-Phase([string]$Instance, [string]$Phase) {
    Copy-Item "$script:OniRoot\$Instance\harness" "$run\$Phase-$Instance-harness" -Recurse -ErrorAction SilentlyContinue
    Copy-Item "$script:OniRoot\$Instance\Player.log" "$run\$Phase-$Instance-Player.log" -ErrorAction SilentlyContinue
    Select-String -Path "$script:OniRoot\$Instance\Player.log" -Pattern '\[SharedUniverse\]' -ErrorAction SilentlyContinue |
        ForEach-Object { $t = $_.Line.Trim(); "  LOG {0} {1} :: {2}" -f $Phase, $Instance, $t.Substring(0, [Math]::Min(220, $t.Length)) }
}
function Count-Log([string]$Instance, [string]$Text) {
    return @(Select-String -Path "$script:OniRoot\$Instance\Player.log" -SimpleMatch -Pattern $Text -ErrorAction SilentlyContinue).Count
}

$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-identity'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
$save = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav"
Copy-Item $save "$run\warehouse.sav.before"
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    # --- 1. host loads, client joins ---
    Start-Phase host
    "UNIVERSE host after load: " + ((Invoke-Oni host 'universe' 20) -replace '^.*=> ', '')
    Start-Phase client
    $u = Wait-Universe host 'online=2 ' 30
    "UNIVERSE host after join (+{0:N1}s): {1}" -f $u.Seconds, ($u.Line -replace '^.*=> ', '')
    $cu = Invoke-Oni client 'universe' 20
    "UNIVERSE client: " + ($cu -replace '^.*=> ', '')
    $hostKey = Get-Field $u.Line 'localKey'; $clientKey = Get-Field $cu 'localKey'
    $players1 = @(Get-Players $u.Line)
    $hp = Find-Player $players1 $hostKey; $cp = Find-Player $players1 $clientKey
    Check 'keys are persistent guid keys, one per instance' ($hostKey -like 'guid:*' -and $clientKey -like 'guid:*' -and $hostKey -ne $clientKey) "host=$hostKey client=$clientKey"
    Check 'host registry lists both players online' ($u.Ok -and $hp -and $cp -and $hp.Conn -ne 'offline' -and $cp.Conn -ne 'offline') ("players={0} host@{1} client@{2}" -f $players1.Count, $hp.Conn, $cp.Conn)
    $conn1 = $cp.Conn

    # --- 2. client quits and rejoins ---
    $reconnectsBefore = Count-Log host "Reconnected: $clientKey"
    Stop-Instance client
    $u = Wait-Universe host 'online=1 ' 60
    $cp = Find-Player @(Get-Players $u.Line) $clientKey
    Check 'client goes offline in the host registry' ($u.Ok -and $cp -and $cp.Conn -eq 'offline') ("+{0:N1}s {1}" -f $u.Seconds, ($u.Line -replace '^.*=> ', ''))
    Save-Phase client 'p1'
    Start-Phase client
    $u = Wait-Universe host 'online=2 ' 30
    "UNIVERSE host after rejoin: " + ($u.Line -replace '^.*=> ', '')
    $clientKey2 = Get-Field (Invoke-Oni client 'universe' 20) 'localKey'
    $players2 = @(Get-Players $u.Line)
    $cp = Find-Player $players2 $clientKey
    Check 'rejoined client keeps its key' ($clientKey2 -eq $clientKey) "before=$clientKey after=$clientKey2"
    Check 'rejoined client maps back to the same registry entry' ($u.Ok -and $cp -and $cp.Conn -ne 'offline' -and $players2.Count -eq $players1.Count) ("players {0} -> {1}, client @{2} -> @{3}" -f $players1.Count, $players2.Count, $conn1, $cp.Conn)
    "INFO LAN id changed on rejoin: {0} ({1} -> {2})" -f ($cp.Conn -ne $conn1), $conn1, $cp.Conn
    Check 'host logged the rejoin as Reconnected' ((Count-Log host "Reconnected: $clientKey") -gt $reconnectsBefore) ("Reconnected lines {0} -> {1}" -f $reconnectsBefore, (Count-Log host "Reconnected: $clientKey"))

    # --- 3. host reloads the save written at the last join ---
    Stop-Instance client
    Stop-Instance host
    Save-Phase host 'p2'; Save-Phase client 'p2'
    Start-Phase host
    $u = Invoke-Oni host 'universe' 20
    "UNIVERSE host after reload: " + ($u -replace '^.*=> ', '')
    $players3 = @(Get-Players $u)
    $hp = Find-Player $players3 $hostKey; $cp = Find-Player $players3 $clientKey
    Check 'host key is stable across restarts' ((Get-Field $u 'localKey') -eq $hostKey) ("{0} vs {1}" -f (Get-Field $u 'localKey'), $hostKey)
    Check 'both keys survive the host save and reload' ($hp -and $cp -and $players3.Count -eq $players1.Count -and $cp.Conn -eq 'offline') ("players={0} host@{1} client@{2}" -f $players3.Count, $hp.Conn, $cp.Conn)
    Check 'host log reports the loaded players' ((Count-Log host 'known players') -gt 0) ("'Loaded N known players' lines: {0}" -f (Count-Log host 'known players'))
    Start-Phase client
    $u = Wait-Universe host 'online=2 ' 30
    "UNIVERSE host after reload + join: " + ($u.Line -replace '^.*=> ', '')
    $players4 = @(Get-Players $u.Line)
    $cp = Find-Player $players4 $clientKey
    Check 'client key is stable across restarts' ((Get-Field (Invoke-Oni client 'universe' 20) 'localKey') -eq $clientKey) $clientKey
    Check 'client is recognised after the reload' ($u.Ok -and $cp -and $cp.Conn -ne 'offline' -and $players4.Count -eq $players1.Count) ("players={0} client@{1}" -f $players4.Count, $cp.Conn)
    Check 'reload + join is a Reconnected, not a NewPlayer' ((Count-Log host "Reconnected: $clientKey") -gt 0 -and (Count-Log host "NewPlayer: $clientKey") -eq 0) ("Reconnected={0} NewPlayer={1}" -f (Count-Log host "Reconnected: $clientKey"), (Count-Log host "NewPlayer: $clientKey"))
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
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    Save-Phase host 'p3'; Save-Phase client 'p3'
    if (-not (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) {
        Copy-Item $save "$run\warehouse.sav.after"
        Copy-Item "$run\warehouse.sav.before" $save -Force
        "save restored identical=" + ((Get-FileHash $save).Hash -eq (Get-FileHash "$run\warehouse.sav.before").Hash)
    } else { 'save NOT restored: ONI still running' }
    $documents = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei'
    foreach ($root in "$script:OniRoot\host\klei", "$script:OniRoot\client\klei", $documents) {
        Get-ChildItem $root -Recurse -Filter 'player_key.txt' -ErrorAction SilentlyContinue | ForEach-Object { "KEYFILE {0} = {1}" -f $_.FullName, (Get-Content $_.FullName -Raw).Trim() }
    }
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
