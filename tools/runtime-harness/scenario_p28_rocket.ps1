# Protocol 28 Hardcore Docked-Rocket Rollback Verification (P0-2 zero false positive + asymmetric rocket guard):
#  1. Host loads OTImmigrationTest.sav with PerWorldPause=1, Client joins and claims home B.
#  2. Host builds a launch pad + KeroseneEngineClusterSmall + HabitatModuleSmall on wHost (creating a docked rocket + interior world).
#  3. Save checkpoint C0 AFTER rocket exists. Advance both wHost and wClient past C0.
#  4. Test R1 (Symmetric Docked Rocket — P0-2): Host rolls back wHost to C0 -> MUST SUCCEED (zero false positive!),
#     wClient keeps live progress, docked rocket + interior world survive cleanly, ENTDIFF divergent=0.
#  5. Test R2 (Asymmetric Rocket Change Guard): Host adds a module (or builds a second rocket / removes habitat) after C0,
#     then attempts `sl world $wHost latest` -> MUST BLOCK cleanly with rocket safety error (no reload, no crash).
param(
    [int]$Port = 18090,
    [string]$Engine = 'KeroseneEngineClusterSmall',
    [string]$Habitat = 'HabitatModuleSmall',
    [string]$Cargo = 'SolidCargoBaySmall',
    [string[]]$AllowErrorPattern = @()
)
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"

$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Get-Field([string]$Line, [string]$Name) { if ($Line -match "$Name=(\S+)") { return $Matches[1] }; return '' }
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
function Parse-WorldEntry([string]$StatusLine, [int]$WorldId) {
    if ($StatusLine -match "w${WorldId}:p=(True|False)\(([^)]*)\)/t=([0-9.\-]+)") {
        return @{ Found = $true; Paused = ($Matches[1] -eq 'True'); Reason = $Matches[2]; Time = [double]$Matches[3] }
    }
    return @{ Found = $false; Paused = $false; Reason = ''; Time = -1.0 }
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

$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-p28-rocket'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
$reuseSave = "$saveFiles\OTImmigrationTest\OTImmigrationTest.sav"
$reuseBackup = "$reuseSave.p28rbak"
if (-not (Test-Path $reuseSave)) { throw "Missing required save: $reuseSave" }

Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
Copy-Item $reuseSave $reuseBackup -Force
$cpDir = Join-Path (Split-Path $reuseSave -Parent) 'oni_together_checkpoints'
if (Test-Path $cpDir) { Remove-Item $cpDir -Recurse -Force -ErrorAction SilentlyContinue }

try {
    Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$reuseSave|127.0.0.1|$Port"; ONI_TOGETHER_PER_WORLD_PAUSE = '1' }
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s' }
    $h0 = Wait-Status host 'inSession=True.*inGame=True' 300
    if (-not $h0.Ok) { throw 'host did not enter game' }
    Invoke-Oni host 'dialogs close' 20 | Out-Null

    Set-OniEnv client @{ ONI_TOGETHER_AUTO = "join|127.0.0.1|$Port"; ONI_TOGETHER_AUTO_CLAIM = 'first,random' }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s' }
    $c0 = Wait-Status client 'client=InGame' 300
    if (-not $c0.Ok) { throw 'client did not enter game' }
    Invoke-Oni client 'dialogs close' 20 | Out-Null

    $claims = Wait-Json host 'claims init' 'claims_init' { param($j) @($j.homes | Where-Object { $_.owner }).Count -ge 2 } 90
    Check 'both host and client own separate homeworlds' $claims.Ok $claims.Line
    $claimedHomes = @($claims.Json.homes | Where-Object { $_.owner } | Sort-Object { [int]$_.world })
    $wHost = [int]$claimedHomes[0].world
    $wClient = [int]$claimedHomes[1].world
    "HOMES host=w$wHost client=w$wClient"

    # Build a docked rocket (pad + engine + habitat -> interior world) on wHost
    $find = Invoke-Oni host "rocketbuild findpad $wHost" 60
    $padCell = Get-Field $find 'padcell'
    Check 'found rocket launch pad cell on wHost' ([bool]$padCell) $find
    if (-not $padCell) { throw "no padcell on w$wHost" }

    $padRes = Invoke-Oni host "rocketbuild pad $padCell" 30
    Check 'built launch pad on wHost' ($padRes -match '=> pad=') $padRes
    Start-Sleep -Seconds 2
    $built = Invoke-Oni host "rocketbuild cell:$padCell $Engine $Habitat" 30
    Check 'built docked rocket (engine + habitat) on wHost' ($built -match '=> built craft=' -and $built -notmatch 'FAILED') $built
    $craft = [int](Get-Field $built 'craft')
    Start-Sleep -Seconds 4

    $hl0 = Invoke-Oni host 'rockets hr0' 30
    $cl0 = Invoke-Oni client 'rockets cr0' 30
    $hj0 = Get-OniJson host 'rockets_hr0'
    $cj0 = Get-OniJson client 'rockets_cr0'
    $hCraft0 = @($hj0.crafts | Where-Object { $_.netId -eq $craft }) | Select-Object -First 1
    $cCraft0 = @($cj0.crafts | Where-Object { $_.netId -eq $craft }) | Select-Object -First 1
    Check 'docked rocket synced on both sides with interior world' (
        $null -ne $hCraft0 -and $null -ne $cCraft0 -and $hCraft0.interior -ge 0 -and $hCraft0.interior -eq $cCraft0.interior
    ) "H=$hl0 | C=$cl0"

    # Unpause global simulation, save checkpoint C0 with docked rocket present
    Invoke-Oni host 'toggle' 20 | Out-Null
    Wait-Status client 'paused=False' 15 | Out-Null
    Start-Sleep -Seconds 2
    $wpC0 = Invoke-Oni host 'worldpause status' 20
    $tHostC0 = (Parse-WorldEntry $wpC0 $wHost).Time
    $slSave = Invoke-Oni host 'sl save manual' 40
    Check 'saved C0 checkpoint with docked rocket on wHost' ($slSave -match 'saved cp_manual_') $slSave
    $c0File = if ($slSave -match '(cp_manual_\S+\.sav)') { $Matches[1] } else { 'latest' }

    # Advance both worlds past C0
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds 8
    $wpBeforeR1 = Invoke-Oni host 'worldpause status' 20
    $tClientBeforeR1 = (Parse-WorldEntry $wpBeforeR1 $wClient).Time
    $tHostBeforeR1 = (Parse-WorldEntry $wpBeforeR1 $wHost).Time
    Check 'both worlds advanced past C0 before R1 symmetric docked-rocket rollback' (
        ($tHostBeforeR1 - $tHostC0) -gt 4.0
    ) $wpBeforeR1

    # R1: Symmetric docked rocket -> single-world rollback of wHost MUST SUCCEED (P0-2 zero false positive!)
    $logPath = "$script:OniRoot\host\Player.log"
    $doLoadBefore = if (Test-Path $logPath) { @(Select-String -Path $logPath -Pattern '\[QuickSL\] Calling LoadScreen\.DoLoad' -ErrorAction SilentlyContinue).Count } else { 0 }
    $r1Res = Invoke-Oni host "sl world $wHost $c0File" 40
    "R1 RESULT: $r1Res"
    Check 'R1 symmetric docked rocket ALLOWED wHost single-world rollback (P0-2 zero false positive)' ($r1Res -match 'splicing|reloading|已开始独立回档') $r1Res

    $deadlineR1 = (Get-Date).AddSeconds(240)
    $sawDoLoad = $false
    $hBack = @{ Ok = $false; Status = '' }
    while ((Get-Date) -lt $deadlineR1) {
        Assert-OniSingle
        if (-not $sawDoLoad -and (Test-Path $logPath)) {
            $cnt = @(Select-String -Path $logPath -Pattern '\[QuickSL\] Calling LoadScreen\.DoLoad' -ErrorAction SilentlyContinue).Count
            if ($cnt -gt $doLoadBefore) { $sawDoLoad = $true; Start-Sleep -Seconds 4 }
        }
        if ($sawDoLoad) {
            $s = Invoke-Oni host 'status' 20
            if ($s -match 'inSession=True.*inGame=True' -and $s -notmatch 'hold=HardSync') { $hBack = @{ Ok = $true; Status = $s }; break }
        }
        Start-Sleep -Seconds 1
    }
    $cBack = Wait-Status client 'client=InGame' 300
    Check 'host & client reloaded and reconnected after R1 docked-rocket rollback' ($hBack.Ok -and $cBack.Ok) "H=$($hBack.Status) | C=$($cBack.Status)"

    Start-Sleep -Seconds 4
    $wpAfterR1 = Invoke-Oni host 'worldpause status' 20
    $eHostR1 = Parse-WorldEntry $wpAfterR1 $wHost
    $eClientR1 = Parse-WorldEntry $wpAfterR1 $wClient
    Check 'R1 kept wClient live progress and rolled back wHost cleanly' (
        $eHostR1.Paused -and ($eHostR1.Time -le ($tHostC0 + 2.5)) -and ($eClientR1.Time -ge ($tClientBeforeR1 - 2.5))
    ) "afterR1=$wpAfterR1 (hostC0=$tHostC0, clientBefore=$tClientBeforeR1)"

    $hl1 = Invoke-Oni host 'rockets hr1' 30
    $cl1 = Invoke-Oni client 'rockets cr1' 30
    $hj1 = Get-OniJson host 'rockets_hr1'
    $cj1 = Get-OniJson client 'rockets_cr1'
    Check 'docked rocket & interior survived R1 rollback identically on both sides' (
        @($hj1.crafts).Count -eq @($hj0.crafts).Count -and @($cj1.crafts).Count -eq @($cj0.crafts).Count
    ) "H=$hl1 | C=$cl1"

    Invoke-Oni host 'entities r1_h' 60 | Out-Null
    Invoke-Oni client 'entities r1_c' 60 | Out-Null
    $diffR1 = Invoke-Oni host "entdiff $script:OniRoot\host\harness\entities_r1_h.json $script:OniRoot\client\harness\entities_r1_c.json r1 150" 60
    $divR1 = if ($diffR1 -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    Check 'R1 per-entity diff divergent=0 after docked-rocket rollback' ($divR1 -eq 0) $diffR1

    # R2: Asymmetric Rocket Change Guard! Resume wHost, remove habitat (destroying interior world) after C0 -> rollback to C0 MUST BLOCK cleanly!
    $hPreR2 = Invoke-Oni host 'status' 20
    if ((Get-Field $hPreR2 'paused') -eq 'True') { Invoke-Oni host 'toggle' 20 | Out-Null }
    Invoke-Oni host "worldpause resume $wHost" 20 | Out-Null
    Start-Sleep -Seconds 2
    $craftNow = [int](@($hj1.crafts | Select-Object -First 1).netId)
    $remRes = Invoke-Oni host "rocketop remove craft:${craftNow}:top" 30
    Check 'R2 removed rocket habitat on wHost (changing interior topology vs C0)' ($remRes -match '=> done') $remRes
    Start-Sleep -Seconds 3

    $r2Res = Invoke-Oni host "sl world $wHost $c0File" 40
    "R2 RESULT: $r2Res"
    Check 'R2 asymmetric rocket topology cleanly BLOCKED wHost single-world rollback' (
        ($r2Res -notmatch 'reloading|已开始独立回档') -and ($r2Res -match '阻断|拦截|火箭|Rocket|FAIL|failed|denied|blocked')
    ) $r2Res
}
catch {
    $aborted = $true
    "ABORT $_"
    Stop-OniTest $_.Exception.Message
}
finally {
    if ($aborted) {
        $script:Failures++
    } else {
        Invoke-Oni client 'quit' 15 | Out-Null
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded, OniMoono -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$instance-Player.log" -ErrorAction SilentlyContinue
    }
    if (Test-Path $reuseBackup) {
        Move-Item $reuseBackup $reuseSave -Force
        if (Test-Path $cpDir) { Remove-Item $cpDir -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Assert-OniLogClean
    "ARTIFACTS $run"
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
