# End-to-end multiplayer Quick SL (checkpoint save + rollback reload) + manual-resume + disconnect auto-pause on 188.
# Verifies:
#  1. Resumed host starts paused AND stays paused after client joins (no auto-resume); one manual toggle resumes both.
#  2. Host saves a manual Quick SL checkpoint (sl save manual) and verifies sl list + file written.
#  3. Both sides run at speed 3 to advance game clock past the checkpoint (simulating progress/mistake).
#  4. Host triggers sl load latest:
#     - Pre-SL backup is saved automatically;
#     - Host reloads the checkpoint save, restarts server, and stays paused;
#     - Client receives HostReloadingPacket, stays connected (does NOT drop to main menu), auto-reconnects,
#       downloads & loads the rolled-back checkpoint, and lands paused;
#     - Both sides match the rolled-back checkpoint game clock and have ENTDIFF divergent=0.
#  5. One manual toggle resumes both; then client disconnects -> host immediately auto-pauses.
#  6. Zero [ERROR] in either Player.log; restores warehouse save + mods.json.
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

$aborted = $false
$savePath = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav"
$saveBackup = "$savePath.slbak"
$cpDir = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files\warehouse\oni_together_checkpoints"

Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
if (Test-Path $savePath) { Copy-Item $savePath $saveBackup -Force }
if (Test-Path $cpDir) { Remove-Item $cpDir -Recurse -Force -ErrorAction SilentlyContinue }

try {
    # 1. Host resumes warehouse save; client joins -> stays paused until manual toggle
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s' }
    $h0 = Wait-Status host 'inSession=True.*inGame=True' 300
    "HOST READY after {0:N0}s: {1}" -f $h0.Seconds, $h0.Status
    if (-not $h0.Ok) { throw 'host did not load save' }
    Check 'host starts paused on resume' ((Get-Field $h0.Status 'paused') -eq 'True') $h0.Status

    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s' }
    $c0 = Wait-Status client 'client=InGame' 300
    "CLIENT READY after {0:N0}s: {1}" -f $c0.Seconds, $c0.Status
    if (-not $c0.Ok) { throw 'client did not enter game' }

    Start-Sleep -Seconds 3
    $hAfterJoin = Invoke-Oni host 'status' 20
    Check 'host stays paused after client joins (manual play required)' ((Get-Field $hAfterJoin 'paused') -eq 'True') $hAfterJoin

    $t1 = Invoke-Oni host 'toggle' 20
    Check 'single manual toggle resumes host' ($t1 -match 'paused=False') $t1
    $cRun = Wait-Status client 'paused=False' 15
    Check 'client follows manual resume' $cRun.Ok $cRun.Status

    # 2. Save manual checkpoint C1
    Invoke-Oni host 'speed 3' 20 | Out-Null
    Start-Sleep -Seconds 4
    Invoke-Oni host 'toggle' 20 | Out-Null
    Start-Sleep -Seconds 2
    $tBeforeCp = [double](Get-Field (Invoke-Oni host 'status' 20) 'time')
    $saveOut = Invoke-Oni host 'sl save manual' 40
    "SL SAVE: $saveOut"
    Check 'manual checkpoint saved' ($saveOut -match 'saved cp_manual_') $saveOut

    $listOut = Invoke-Oni host 'sl list before' 20
    $listJson = Get-OniJson host 'sl_before'
    Check 'checkpoint list contains 1 manual entry' ($null -ne $listJson -and $listJson.count -eq 1 -and $listJson.checkpoints[0].kind -eq 'Manual') $listOut

    # 3. Advance simulation significantly past C1 (speed 3 for 15s -> ~45s+ game time)
    Invoke-Oni host 'toggle' 20 | Out-Null
    Invoke-Oni host 'speed 3' 20 | Out-Null
    Start-Sleep -Seconds 15
    $tAdvanced = [double](Get-Field (Invoke-Oni host 'status' 20) 'time')
    Check 'game time advanced well past checkpoint' ($tAdvanced -gt ($tBeforeCp + 10.0)) ("cp={0:N1} advanced={1:N1}" -f $tBeforeCp, $tAdvanced)

    # 4. Trigger Quick SL rollback on host
    $loadOut = Invoke-Oni host 'sl load latest' 30
    "SL LOAD: $loadOut"
    Check 'host initiated Quick SL rollback' ($loadOut -match 'reloading cp_manual_') $loadOut

    # Wait for host to finish reloading and re-hosting (must see game time back near tBeforeCp and inSession=True)
    Start-Sleep -Seconds 6
    $deadline = (Get-Date).AddSeconds(240)
    $hostRolledBack = $false
    $hBack = ''
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $hBack = Invoke-Oni host 'status' 20
        $ht = Get-Field $hBack 'time'
        if ($hBack -match 'inSession=True.*inGame=True' -and $ht -ne '' -and ([double]$ht) -lt ($tBeforeCp + 5.0)) {
            $hostRolledBack = $true
            break
        }
        Start-Sleep -Seconds 2
    }
    "HOST AFTER ROLLBACK: $hBack"
    Check 'host rolled back to checkpoint time and re-hosted paused' ($hostRolledBack -and (Get-Field $hBack 'paused') -eq 'True') $hBack

    # Wait for client to auto-reconnect, download, reload, and return to client=InGame at rolled-back time
    $deadline = (Get-Date).AddSeconds(300)
    $clientRolledBack = $false
    $cBack = ''
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $cBack = Invoke-Oni client 'status' 20
        $ct = Get-Field $cBack 'time'
        if ($cBack -match 'client=InGame' -and $ct -ne '' -and ([double]$ct) -lt ($tBeforeCp + 5.0)) {
            $clientRolledBack = $true
            break
        }
        Start-Sleep -Seconds 2
    }
    "CLIENT AFTER ROLLBACK: $cBack"
    Check 'client auto-reconnected and rolled back without returning to menu' ($clientRolledBack -and (Get-Field $cBack 'paused') -eq 'True') $cBack

    # Verify Pre-SL backup was also created automatically
    $listAfter = Invoke-Oni host 'sl list after' 20
    $listAfterJson = Get-OniJson host 'sl_after'
    $hasPre = @($listAfterJson.checkpoints | Where-Object { $_.kind -eq 'PreReload' }).Count -ge 1
    Check 'Pre-SL backup checkpoint was saved before rollback' $hasPre $listAfter

    # Verify host stays paused after client finishes rollback load
    Start-Sleep -Seconds 3
    $hHold = Invoke-Oni host 'status' 20
    Check 'host stays paused after rollback until manual play' ((Get-Field $hHold 'paused') -eq 'True') $hHold

    # Verify entity agreement after rollback
    Invoke-Oni host 'entities sl_h' 60 | Out-Null
    Invoke-Oni client 'entities sl_c' 60 | Out-Null
    $diff = Invoke-Oni host "entdiff $script:OniRoot\host\harness\entities_sl_h.json $script:OniRoot\client\harness\entities_sl_c.json sl 150" 60
    "ENTDIFF $diff"
    $div = if ($diff -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    Check 'per-entity diff 0 after Quick SL rollback' ($div -eq 0) $diff

    # 5. Resume manually, then abruptly disconnect client -> host must auto-pause immediately
    $t2 = Invoke-Oni host 'toggle' 20
    Check 'manual toggle resumes after rollback' ($t2 -match 'paused=False') $t2
    Start-Sleep -Seconds 3
    Invoke-Oni client 'quit' 15 | Out-Null
    $hDisc = Wait-Status host 'players=1 ' 90
    $hDiscPause = Wait-Status host 'paused=True' 10
    Check 'host immediately auto-pauses when client disconnects' ($hDisc.Ok -and $hDiscPause.Ok) $hDiscPause.Status
}
catch {
    $aborted = $true
    "ABORT $_"
}
finally {
    if (Get-Command Save-OniArtifacts -ErrorAction SilentlyContinue) { Save-OniArtifacts | Select-Object -Last 1 }
    Stop-OniTest
    Start-Sleep -Seconds 2
    if (Test-Path $saveBackup) { Move-Item $saveBackup $savePath -Force; "restored warehouse.sav" }
    if (Test-Path $cpDir) { Remove-Item $cpDir -Recurse -Force -ErrorAction SilentlyContinue }
    Assert-OniLogClean
}
"RESULT failures=$script:Failures aborted=$aborted"
if ($aborted -or $script:Failures -gt 0) { exit 1 }
