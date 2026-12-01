# Pause policy on 188: the host resumes by itself once the client is ready, one toggle pauses and
# resumes (from the host and from the client), and with -Server the host pauses when the client leaves.
# Ends with the usual clock/census comparison, quits both instances and restores mods.json.
param([int]$RunSeconds = 20, [switch]$Server, [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
function Get-Field([string]$Line, [string]$Name) { if ($Line -match "$Name=(\S+)") { return $Matches[1] }; return '' }
function Get-Pause([string]$Line) { "paused={0} pauses={1} hold={2} holdOwned={3} playerPaused={4}" -f (Get-Field $Line 'paused'), (Get-Field $Line 'pauses'), (Get-Field $Line 'hold'), (Get-Field $Line 'holdOwned'), (Get-Field $Line 'playerPaused') }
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

"MODE server=$Server run=${RunSeconds}s"
$clientQuit = $false
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $r = Wait-Status host 'inSession=True.*inGame=True' 300
    "HOST READY after {0:N0}s: {1}" -f $r.Seconds, $r.Status
    if (-not $r.Ok) { throw 'host did not load the save and start the server' }
    Check 'host holds the world before anyone joins' ((Get-Field $r.Status 'paused') -eq 'True') (Get-Pause $r.Status)

    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $c = Wait-Status client 'client=InGame' 300
    "CLIENT READY after {0:N0}s: {1}" -f $c.Seconds, $c.Status
    if (-not $c.Ok) { throw 'client did not get into the game' }

    # All modes now stay paused on resume and after players join until someone manually presses Play.
    Start-Sleep -Seconds 3
    $h = Invoke-Oni host 'status' 20
    Check 'host stays paused after join until manual play' ((Get-Field $h 'paused') -eq 'True' -and (Get-Field $h 'holdOwned') -eq 'False') (Get-Pause $h)
    $t = Invoke-Oni host 'toggle' 20
    Check 'one manual toggle resumes host after join' ($t -match 'paused=False') (Get-Pause $t)
    $k = Wait-Status client 'paused=False' 10
    Check 'client runs after manual play' $k.Ok ("+{0:N1}s {1}" -f $k.Seconds, (Get-Pause $k.Status))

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
    Assert-OniSingle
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
    $h = Wait-Status host 'paused=True' 10
    Check 'host auto-pauses immediately when client disconnects' $h.Ok ("+{0:N1}s {1}" -f $h.Seconds, (Get-Pause $h.Status))
}
catch {
    $aborted = $true
    Stop-OniTest $_.Exception.Message
}
finally {
    if ($aborted) {
        $script:Failures++
    } else {
        if (-not $clientQuit) { Invoke-Oni client 'quit' 15 | Out-Null }
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
