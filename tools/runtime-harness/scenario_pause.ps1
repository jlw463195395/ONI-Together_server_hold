# Pause policy on 188: the host resumes by itself once the client is ready, one toggle pauses and
# resumes (from the host and from the client), and with -Server the host pauses when the client leaves.
# Ends with the usual clock/census comparison, quits both instances and restores mods.json.
param([int]$RunSeconds = 20, [switch]$Server)
$ErrorActionPreference = 'Continue'
. D:\oni-test\scripts\oni_ctl.ps1
function Get-Field([string]$Line, [string]$Name) { if ($Line -match "$Name=(\S+)") { return $Matches[1] }; return '' }
function Get-Pause([string]$Line) { "paused={0} pauses={1} hold={2} holdOwned={3} playerPaused={4}" -f (Get-Field $Line 'paused'), (Get-Field $Line 'pauses'), (Get-Field $Line 'hold'), (Get-Field $Line 'holdOwned'), (Get-Field $Line 'playerPaused') }
$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Wait-Status([string]$Instance, [string]$Pattern, [int]$TimeoutSec) {
    $t0 = Get-Date; $deadline = $t0.AddSeconds($TimeoutSec); $s = ''
    while ((Get-Date) -lt $deadline) {
        $s = Invoke-Oni $Instance 'status' 20
        if ($s -match $Pattern) { break }
        Start-Sleep -Milliseconds 500
    }
    return @{ Status = $s; Seconds = ((Get-Date) - $t0).TotalSeconds; Ok = ($s -match $Pattern) }
}

"MODE server=$Server run=${RunSeconds}s"
$clientQuit = $false
$aborted = $false
& D:\oni-test\scripts\oni_mods.ps1 -Mode enable | Select-String 'Together'
Remove-Item D:\oni-test\host\harness\*, D:\oni-test\client\harness\* -Force -ErrorAction SilentlyContinue
try {
    if ($Server) { & D:\oni-test\scripts\oni_task.ps1 -Instance host -Server } else { & D:\oni-test\scripts\oni_task.ps1 -Instance host }
    if (-not (Wait-OniReady host 90)) { $aborted = $true; Stop-OniTest 'host harness not ready within 90 s (dev mod not loaded?)'; return }
    $r = Wait-Status host 'inSession=True.*inGame=True' 300
    "HOST READY after {0:N0}s: {1}" -f $r.Seconds, $r.Status
    if (-not $r.Ok) { $aborted = $true; Stop-OniTest 'host did not load the save and start the server'; return }
    Check 'host holds the world before anyone joins' ((Get-Field $r.Status 'paused') -eq 'True') (Get-Pause $r.Status)

    & D:\oni-test\scripts\oni_task.ps1 -Instance client
    if (-not (Wait-OniReady client 90)) { $aborted = $true; Stop-OniTest 'client harness not ready within 90 s (dev mod not loaded?)'; return }
    $c = Wait-Status client 'client=InGame' 300
    "CLIENT READY after {0:N0}s: {1}" -f $c.Seconds, $c.Status
    if (-not $c.Ok) { $aborted = $true; Stop-OniTest 'client did not get into the game'; return }

    $h = Wait-Status host 'paused=False' 30
    Check 'host resumes after the join without an unpause' $h.Ok ("+{0:N1}s {1}" -f $h.Seconds, (Get-Pause $h.Status))
    $k = Wait-Status client 'paused=False' 10
    Check 'client runs after the join' $k.Ok ("+{0:N1}s {1}" -f $k.Seconds, (Get-Pause $k.Status))

    $t = Invoke-Oni host 'toggle' 20
    Check 'one host toggle pauses' ($t -match 'paused=True') (Get-Pause $t)
    $k = Wait-Status client 'paused=True' 10
    Check 'client follows the host pause' $k.Ok ("+{0:N1}s" -f $k.Seconds)
    $t = Invoke-Oni host 'toggle' 20
    Check 'one host toggle resumes' ($t -match 'paused=False') (Get-Pause $t)
    $k = Wait-Status client 'paused=False' 10
    Check 'client follows the host resume' $k.Ok ("+{0:N1}s" -f $k.Seconds)

    $t = Invoke-Oni client 'toggle' 20
    $h = Wait-Status host 'paused=True' 10
    Check 'one client toggle pauses the host' $h.Ok ("+{0:N1}s host {1}" -f $h.Seconds, (Get-Pause $h.Status))
    $t = Invoke-Oni client 'toggle' 20
    $h = Wait-Status host 'paused=False' 10
    Check 'one client toggle resumes the host' $h.Ok ("+{0:N1}s host {1}" -f $h.Seconds, (Get-Pause $h.Status))

    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds $RunSeconds
    Get-Process OxygenNotIncluded | ForEach-Object { "  proc pid={0} cpu_s={1:N0} ws_mb={2:N0}" -f $_.Id, $_.CPU, ($_.WorkingSet64 / 1MB) }
    Invoke-Oni host 'toggle' 20 | Out-Null
    Start-Sleep -Seconds 8
    $hs = Invoke-Oni host 'status' 20
    $cs = Invoke-Oni client 'status' 20
    "CLOCK host={0} client={1} paused host={2} client={3}" -f (Get-Field $hs 'time'), (Get-Field $cs 'time'), (Get-Field $hs 'paused'), (Get-Field $cs 'paused')
    Invoke-Oni host 'census h' 30 | Out-Null
    Invoke-Oni client 'census c' 30 | Out-Null
    $hc = Get-OniJson host 'census_h'; $kc = Get-OniJson client 'census_c'
    "CENSUS ids host=$($hc.ids) client=$($kc.ids)"
    $t = Invoke-Oni host 'toggle' 20
    Check 'host runs again before the client leaves' ($t -match 'paused=False') (Get-Pause $t)

    Invoke-Oni client 'quit' 15 | Out-Null
    $clientQuit = $true
    # The LAN host counts itself, so players=1 means the client is gone.
    $h = Wait-Status host 'players=1 ' 90
    "HOST AFTER CLIENT LEFT (+{0:N0}s): {1}" -f $h.Seconds, $h.Status
    if ($Server) {
        $h = Wait-Status host 'paused=True' 10
        Check 'host pauses once the last client left' ($h.Ok -and (Get-Field $h.Status 'hold') -match 'Empty') (Get-Pause $h.Status)
    } else {
        Start-Sleep -Seconds 3
        $s = Invoke-Oni host 'status' 20
        Check 'listen host keeps running after the client left' ($s -match 'paused=False') (Get-Pause $s)
    }
}
finally {
    if ($aborted) {
        $script:Failures++
    } else {
        if (-not $clientQuit) { Invoke-Oni client 'quit' 15 | Out-Null }
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | ForEach-Object { "force stopping pid=$($_.Id)"; Stop-Process -Id $_.Id -Force }
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    }
    "RESULT failures=$script:Failures aborted=$aborted"
}
