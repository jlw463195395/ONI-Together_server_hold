# End-to-end Protocol 28 test: Per-Planet Independent Pause/Stasis, Independent Planet Timelines,
# Paused Planning + PodMail Hold on Paused World, Unfreeze Timestamp Compensation, Secondary Asteroid Claim,
# Self-Service Single-Planet Independent Rollback (.sav Splice + Reload), and Offline Auto-Freeze.
param(
    [int]$Seed = 424245,
    [string]$Colony = 'OTTimelineTest',
    [int]$Port = 18090,
    [int]$WorldGenTimeoutSec = 1800,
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
function Wait-WorldPause([string]$Instance, [int]$WorldId, [bool]$WantPaused, [int]$TimeoutSec = 20) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    $s = ''
    while ((Get-Date) -lt $deadline) {
        $s = Invoke-Oni $Instance 'worldpause status' 20
        $e = Parse-WorldEntry $s $WorldId
        if ($e.Found -and $e.Paused -eq $WantPaused) { return @{ Ok = $true; Entry = $e; Raw = $s } }
        Start-Sleep -Milliseconds 500
    }
    return @{ Ok = $false; Entry = (Parse-WorldEntry $s $WorldId); Raw = $s }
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

function Wait-HostReload([int]$PrevReloadCount, [int]$TimeoutSec = 240) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    $logPath = "$script:OniRoot\host\Player.log"
    $sawDoLoad = $false
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        if (-not $sawDoLoad) {
            $cnt = Get-HostDoLoadCount
            if ($cnt -gt $PrevReloadCount) {
                $sawDoLoad = $true
                Start-Sleep -Seconds 4
            }
        }
        if ($sawDoLoad) {
            $s = Invoke-Oni host 'status' 20
            if ($s -match 'inSession=True.*inGame=True' -and $s -notmatch 'hold=HardSync') {
                return @{ Ok = $true; Status = $s }
            }
        }
        Start-Sleep -Seconds 1
    }
    $last = Invoke-Oni host 'status' 15
    return @{ Ok = $false; Status = "sawDoLoad=$sawDoLoad $last" }
}
function Read-SharedText([string]$Path) {
    if (-not (Test-Path $Path)) { return '' }
    try {
        $fs = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite')
        try {
            $sr = New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)
            return $sr.ReadToEnd()
        } finally { $fs.Dispose() }
    } catch { return '' }
}
function Get-HostDoLoadCount {
    $txt = Read-SharedText "$script:OniRoot\host\Player.log"
    return ([regex]::Matches($txt, '\[QuickSL\] Calling LoadScreen\.DoLoad')).Count
}

"MODE seed=$Seed colony=$Colony port=$Port"
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-world-timeline'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
$clientQuit = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
$reuseSave = "$saveFiles\OTImmigrationTest\OTImmigrationTest.sav"
$reuseBackup = "$reuseSave.p28bak"
$useExisting = Test-Path $reuseSave

Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
if ($useExisting) {
    Copy-Item $reuseSave $reuseBackup -Force
    $cpDir = Join-Path (Split-Path $reuseSave -Parent) 'oni_together_checkpoints'
    if (Test-Path $cpDir) { Remove-Item $cpDir -Recurse -Force -ErrorAction SilentlyContinue }
} else {
    Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
}

try {
    # 1. Start SharedUniverse host + join client (claiming home B if fresh)
    if ($useExisting) {
        "Reusing existing SharedUniverse save: $reuseSave"
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$reuseSave|127.0.0.1|$Port"; ONI_TOGETHER_PER_WORLD_PAUSE = '1' }
    } else {
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|$Port|$Colony"; ONI_TOGETHER_PER_WORLD_PAUSE = '1' }
    }
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s' }
    if (-not $useExisting) {
        $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
        if ($hosting -notmatch 'auto new: hosting') { throw "worldgen failed: $hosting" }
    }
    $h0 = Wait-Status host 'inSession=True.*inGame=True' 300
    if (-not $h0.Ok) { throw 'host did not enter game' }
    "HOST READY: $($h0.Status)"
    Invoke-Oni host 'dialogs close' 20 | Out-Null

    Set-OniEnv client @{ ONI_TOGETHER_AUTO = "join|127.0.0.1|$Port"; ONI_TOGETHER_AUTO_CLAIM = 'first,random' }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s' }
    $c0 = Wait-Status client 'client=InGame' 300
    if (-not $c0.Ok) { throw 'client did not enter game' }
    "CLIENT READY: $($c0.Status)"
    Invoke-Oni client 'dialogs close' 20 | Out-Null

    # Wait for both homes to be claimed
    $claims = Wait-Json host 'claims init' 'claims_init' { param($j) @($j.homes | Where-Object { $_.owner }).Count -ge 2 } 90
    Check 'both host and client own separate homeworlds' $claims.Ok $claims.Line
    $claimedHomes = @($claims.Json.homes | Where-Object { $_.owner } | Sort-Object { [int]$_.world })
    $wHost = [int]$claimedHomes[0].world
    $wClient = [int]$claimedHomes[1].world
    "HOMES host=w$wHost client=w$wClient"

    # Unpause global simulation
    Invoke-Oni host 'toggle' 20 | Out-Null
    $cRun = Wait-Status client 'paused=False' 15
    Check 'global simulation running on both host and client' $cRun.Ok $cRun.Status

    $wpH0 = Invoke-Oni host 'worldpause status' 20
    $wpC0 = Invoke-Oni client 'worldpause status' 20
    Check 'PerWorldPause enabled and synced to client' (($wpH0 -match 'enabled=True') -and ($wpC0 -match 'enabled=True')) "H=$wpH0 | C=$wpC0"

    # 1b. Hardcore probe setup on wClient: 10kg @ 340K hot liquid pipe + worn Atmo_Suit at (0,0) + Geyser baseline!
    $probeSetup = Invoke-Oni host "worldpause probe setup $wClient" 30
    "PROBE SETUP: $probeSetup"
    $pipeCell = [int](Get-Field $probeSetup 'pipeCell')
    $pipeTemp0 = [double](Get-Field $probeSetup 'pipeTemp')
    $suitCount0 = [int](Get-Field $probeSetup 'suitCount')
    $suitTime0 = [double](Get-Field $probeSetup 'suitTimeEq')
    $geyserCount0 = [int](Get-Field $probeSetup 'geyserCount')
    $geyserShift0 = [double](Get-Field $probeSetup 'geyserShift')
    Check 'hardcore probe placed 340K hot water pipe & equipped Atmo_Suit on wClient' (
        $pipeCell -gt 0 -and $pipeTemp0 -gt 330.0 -and $suitCount0 -ge 1
    ) $probeSetup

    # 2. Test A: Client pauses ONLY its own planet wClient while Host's wHost keeps simulating!
    Invoke-Oni client "worldpause pause $wClient" 20 | Out-Null
    $wpH_p = Wait-WorldPause host $wClient $true 15
    $wpC_p = Wait-WorldPause client $wClient $true 15
    Check 'client paused ONLY its own planet (synced on host & client)' ($wpH_p.Ok -and $wpC_p.Ok -and -not (Parse-WorldEntry $wpH_p.Raw $wHost).Paused) "H=$($wpH_p.Raw) | C=$($wpC_p.Raw)"

    $tHostBefore = (Parse-WorldEntry $wpH_p.Raw $wHost).Time
    $tClientBefore = (Parse-WorldEntry $wpH_p.Raw $wClient).Time
    $gBefore = [double](Get-Field (Invoke-Oni host 'status' 20) 'time')

    # Run at speed 2 (3x) for 10s while wClient is paused; trigger RebuildConnections halfway through (Gap #1 stress)!
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds 5
    $rebuildRes = Invoke-Oni host 'worldpause probe rebuild' 20
    Start-Sleep -Seconds 5

    $probePaused = Invoke-Oni host "worldpause probe check $wClient $pipeCell" 20
    $pipeTempPaused = [double](Get-Field $probePaused 'pipeTemp')
    $pipeMassPaused = [double](Get-Field $probePaused 'pipeMass')
    Check 'paused hot pipe preserved 340K temperature & mass across EndFrame + RebuildConnections (no 0K!)' ([bool](
        ($rebuildRes -notmatch 'EXCEPTION') -and $pipeMassPaused -gt 9.0 -and $pipeTempPaused -gt 330.0
    )) "$rebuildRes | $probePaused"

    $wpH_after = Invoke-Oni host 'worldpause status' 20
    $gAfter = [double](Get-Field (Invoke-Oni host 'status' 20) 'time')
    $tHostAfter = (Parse-WorldEntry $wpH_after $wHost).Time
    $tClientAfter = (Parse-WorldEntry $wpH_after $wClient).Time
    $hostDelta = $tHostAfter - $tHostBefore
    $clientDelta = $tClientAfter - $tClientBefore
    $globalDelta = $gAfter - $gBefore

    Check 'global clock & unpaused host planet advanced while client planet stayed frozen' (
        $globalDelta -gt 8.0 -and $hostDelta -gt 8.0 -and $clientDelta -lt 0.5
    ) ("global=+{0:N1}s host_w{1}=+{2:N1}s client_w{3}=+{4:N1}s" -f $globalDelta, $wHost, $hostDelta, $wClient, $clientDelta)

    # 2b. Test A2: Save-While-Paused pre-flush (Gap #2) + All-worlds-paused auto-global-pause sync (P0-3) + Host HUD Global Pause (P0-16)!
    $slPausedSave = Invoke-Oni host 'sl save manual' 40
    Check 'Save-While-Paused succeeded without conduit 0K errors' ($slPausedSave -match 'saved cp_manual_') $slPausedSave
    $hostLogPreFlush = Read-SharedText "$script:OniRoot\host\Player.log"
    Check 'Save-While-Paused flushed paused debt before saving' ([bool]($hostLogPreFlush -match "Pre-save flushed \+.*paused debt for w$wClient")) "checked host Player.log"

    $probeAfterSave = Invoke-Oni host "worldpause probe check $wClient $pipeCell" 20
    $pipeTempSave = [double](Get-Field $probeAfterSave 'pipeTemp')
    $suitTimeSave = [double](Get-Field $probeAfterSave 'suitTimeEq')
    $geyserSerSave = [double](Get-Field $probeAfterSave 'geyserSerShift')
    Check 'Save-While-Paused preserved pipe temp & flushed Atmo_Suit/Geyser persisted timestamps' (
        $pipeTempSave -gt 330.0 -and ($suitTimeSave -gt ($suitTime0 + 0.005)) -and ($geyserCount0 -eq 0 -or $geyserSerSave -lt ($geyserShift0 - 5.0))
    ) "before=(suit=$suitTime0,geyser=$geyserShift0) after=$probeAfterSave"

    # Pause wHost too so ALL discovered worlds are paused -> autoGlobal=True synced to client, then client resumes its world!
    Invoke-Oni host "worldpause pause $wHost" 20 | Out-Null
    $wpAllH = Wait-WorldPause host $wHost $true 15
    Start-Sleep -Seconds 3
    $wpAllC = Invoke-Oni client 'worldpause status' 20
    $hAutoStatus = Invoke-Oni host 'status' 20
    Check 'all worlds paused synced autoGlobal=True to client and engaged global pause' (
        $wpAllH.Ok -and ($wpAllH.Raw -match 'autoGlobal=True') -and ($wpAllC -match 'autoGlobal=True') -and ((Get-Field $hAutoStatus 'paused') -eq 'True')
    ) "H=$($wpAllH.Raw) | C=$wpAllC | S=$hAutoStatus"

    # Resume wHost while wClient stays paused -> auto global pause lifts cleanly and ONLY wHost runs!
    Invoke-Oni host "worldpause resume $wHost" 20 | Out-Null
    $wpHostRes = Wait-WorldPause host $wHost $false 15
    Start-Sleep -Seconds 2
    $hAfterAutoLift = Invoke-Oni host 'status' 20
    Check 'resuming wHost lifted auto global pause cleanly' ($wpHostRes.Ok -and ((Get-Field $hAfterAutoLift 'paused') -eq 'False')) "H=$($wpHostRes.Raw) | S=$hAfterAutoLift"

    # Test Host HUD ToggleGlobalPause button (must toggle global pause without self-hijacking into single-world pause!)
    $gToggle1 = Invoke-Oni host 'worldpause global' 20
    Start-Sleep -Seconds 1
    $hStatG1 = Invoke-Oni host 'status' 20
    $wpStatG1 = Invoke-Oni host 'worldpause status' 20
    $gToggle2 = Invoke-Oni host 'worldpause global' 20
    Start-Sleep -Seconds 1
    $hStatG2 = Invoke-Oni host 'status' 20
    Check 'Host ToggleGlobalPause toggles global pause cleanly without hijacking wHost' (
        (Get-Field $hStatG1 'paused') -eq 'True' -and (-not (Parse-WorldEntry $wpStatG1 $wHost).Paused) -and (Get-Field $hStatG2 'paused') -eq 'False'
    ) "t1=$gToggle1($hStatG1) | t2=$gToggle2($hStatG2)"

    # 3. Test B: PodMail sent from wHost -> paused wClient waits until wClient resumes!
    Invoke-Oni host "mail fill $wHost Iron 25" 20 | Out-Null
    Invoke-Oni host "mail dest $wHost $wClient" 20 | Out-Null
    $sendLine = Invoke-Oni host "mail send $wHost" 20
    $mailSent = Wait-Json host 'mail m1' 'mail_m1' { param($j) @($j.shipments).Count -ge 1 } 15
    if ($mailSent.Ok) {
        # Fast-forward transit time to 0: shipment is due now, MUST stay held because wClient is paused!
        Invoke-Oni host 'mail ff all' 20 | Out-Null
        Start-Sleep -Seconds 2
        $mailHeld = Invoke-Oni host 'mail m_held' 20
        $mailHeldJson = Get-OniJson host 'mail_m_held'
        Check 'due PodMail stays held while recipient planet is paused' (@($mailHeldJson.shipments).Count -ge 1) $mailHeld
    } else {
        Check 'PodMail send succeeded for pause-hold check' $false $sendLine
    }

    # Resume wClient -> verify timestamp shift + immediate PodMail auto-delivery!
    Invoke-Oni client "worldpause resume $wClient" 20 | Out-Null
    $wpH_res = Wait-WorldPause host $wClient $false 15
    $wpC_res = Wait-WorldPause client $wClient $false 15
    Check 'client resumed its planet cleanly on both host & client' ($wpH_res.Ok -and $wpC_res.Ok) "H=$($wpH_res.Raw)"

    $mailDelivered = Wait-Json host 'mail m_deliv' 'mail_m_deliv' { param($j) @($j.shipments).Count -eq 0 } 15
    Check 'held PodMail auto-delivered immediately upon planet unfreeze' $mailDelivered.Ok $mailDelivered.Line

    # Verify timestamp shift logged on host AND pipe/suit/geyser stayed intact post-unfreeze
    $hostLogNow = Read-SharedText "$script:OniRoot\host\Player.log"
    Check 'unfreeze timestamp shift executed for wClient' ([bool]($hostLogNow -match "Shifted w$wClient timestamps ")) "checked host Player.log"
    Start-Sleep -Seconds 2
    $probeResumed = Invoke-Oni host "worldpause probe check $wClient $pipeCell" 20
    $pipeTempRes = [double](Get-Field $probeResumed 'pipeTemp')
    $pipeMassRes = [double](Get-Field $probeResumed 'pipeMass')
    $suitCountRes = [int](Get-Field $probeResumed 'suitCount')
    Check 'post-unfreeze pipe remained intact (~340K, no burst) & Atmo_Suit stayed equipped' (
        $pipeMassRes -gt 9.0 -and $pipeTempRes -gt 320.0 -and $suitCountRes -ge 1
    ) $probeResumed

    # 4. Test C: Save checkpoint C0, advance BOTH worlds, then Client triggers Self-Service Single-Planet Rollback of wClient ONLY!
    Start-Sleep -Seconds 2
    $wpAtC0 = Invoke-Oni host 'worldpause status' 20
    $tHostC0 = (Parse-WorldEntry $wpAtC0 $wHost).Time
    $tClientC0 = (Parse-WorldEntry $wpAtC0 $wClient).Time
    $slSave = Invoke-Oni host 'sl save manual' 40
    Check 'saved baseline manual checkpoint C0' ($slSave -match 'saved cp_manual_') $slSave
    $c0File = if ($slSave -match '(cp_manual_\S+\.sav)') { $Matches[1] } else { 'latest' }

    # Advance both worlds at speed 2 (3x) for 10s so both advance well past C0
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds 10
    $wpBeforeSplice = Invoke-Oni host 'worldpause status' 20
    $tHostLive = (Parse-WorldEntry $wpBeforeSplice $wHost).Time
    $tClientLive = (Parse-WorldEntry $wpBeforeSplice $wClient).Time
    Check 'both worlds advanced past C0 before single-planet rollback' (
        ($tHostLive - $tHostC0) -gt 6.0 -and ($tClientLive - $tClientC0) -gt 6.0
    ) ("wHost: {0:N1}->{1:N1}, wClient: {2:N1}->{3:N1}" -f $tHostC0, $tHostLive, $tClientC0, $tClientLive)

    # Client triggers self-service single-planet rollback of ONLY wClient to C0!
    $doLoadBeforeC1 = Get-HostDoLoadCount
    $rbReq = Invoke-Oni client "sl world $wClient $c0File" 30
    "CLIENT ROLLBACK REQ: $rbReq"
    Check 'client submitted self-service single-planet rollback request' ($rbReq -match 'requested client single-world rollback') $rbReq

    # Wait for host to ACTUALLY execute LoadScreen.DoLoad and finish re-hosting, then client reconnect!
    $hBack = Wait-HostReload $doLoadBeforeC1 240
    Check 'host completed single-world spliced save reload' $hBack.Ok $hBack.Status
    $cBack = Wait-Status client 'client=InGame' 300
    Check 'client auto-reconnected after single-world spliced reload' $cBack.Ok $cBack.Status

    Start-Sleep -Seconds 4
    $wpAfterRb = Invoke-Oni host 'worldpause status' 20
    $eHostAfter = Parse-WorldEntry $wpAfterRb $wHost
    $eClientAfter = Parse-WorldEntry $wpAfterRb $wClient
    "AFTER SINGLE-WORLD ROLLBACK: $wpAfterRb"

    Check 'host planet KEPT live T1 progress (ZERO rollback on other player planet!)' ($eHostAfter.Time -ge ($tHostLive - 2.5)) ("live={0:N1} after={1:N1} c0={2:N1}" -f $tHostLive, $eHostAfter.Time, $tHostC0)
    Check 'client planet REVERTED to C0 timeline and landed paused' ($eClientAfter.Time -le ($tClientC0 + 2.5) -and $eClientAfter.Paused) ("c0={0:N1} after={1:N1} live={2:N1} paused={3}" -f $tClientC0, $eClientAfter.Time, $tClientLive, $eClientAfter.Paused)

    # Verify ENTDIFF = 0 after single-world spliced reload!
    Invoke-Oni host 'entities p28_h' 60 | Out-Null
    Invoke-Oni client 'entities p28_c' 60 | Out-Null
    $diff = Invoke-Oni host "entdiff $script:OniRoot\host\harness\entities_p28_h.json $script:OniRoot\client\harness\entities_p28_c.json p28 150" 60
    "ENTDIFF $diff"
    $div = if ($diff -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    Check 'per-entity diff divergent=0 after single-world spliced reload' ($div -eq 0) $diff

    # 4b. Test C2: Host rolls back w0 (World 0!) -> verifies (0,0,0) starmap/proxy/global entities survive w0 splice cleanly!
    $hPreW0 = Invoke-Oni host 'status' 20
    if ((Get-Field $hPreW0 'paused') -eq 'True') { Invoke-Oni host 'toggle' 20 | Out-Null }
    Invoke-Oni client "worldpause resume $wClient" 20 | Out-Null
    Wait-WorldPause host $wClient $false 15 | Out-Null
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds 6
    $wpBeforeW0Rb = Invoke-Oni host 'worldpause status' 20
    $tClientBeforeW0Rb = (Parse-WorldEntry $wpBeforeW0Rb $wClient).Time
    $doLoadBeforeW0 = Get-HostDoLoadCount
    $w0Rb = Invoke-Oni host "sl world $wHost $c0File" 40
    Check 'host initiated single-world rollback of w0 (World 0)' ($w0Rb -match 'splicing|reloading|已开始独立回档') $w0Rb
    $hBackW0 = Wait-HostReload $doLoadBeforeW0 240
    $cBackW0 = Wait-Status client 'client=InGame' 300
    Start-Sleep -Seconds 4
    $wpAfterW0Rb = Invoke-Oni host 'worldpause status' 20
    $eHostW0 = Parse-WorldEntry $wpAfterW0Rb $wHost
    $eClientW0 = Parse-WorldEntry $wpAfterW0Rb $wClient
    Check 'w0 rollback preserved client live progress and paused w0 cleanly' (
        $hBackW0.Ok -and $cBackW0.Ok -and $eHostW0.Paused -and ($eHostW0.Time -le ($tHostC0 + 2.5)) -and ($eClientW0.Time -ge ($tClientBeforeW0Rb - 2.5))
    ) "afterW0=$wpAfterW0Rb (hostC0=$tHostC0, clientBefore=$tClientBeforeW0Rb)"
    $probeAfterW0Rb = Invoke-Oni host "worldpause probe check $wClient $pipeCell" 20
    $suitCountAfterW0Rb = [int](Get-Field $probeAfterW0Rb 'suitCount')
    Check 'w0 rollback preserved wClient worn Atmo_Suit at (0,0) (P0-7 verified!)' ($suitCountAfterW0Rb -ge 1) $probeAfterW0Rb
    Invoke-Oni host 'entities p28w0_h' 60 | Out-Null
    Invoke-Oni client 'entities p28w0_c' 60 | Out-Null
    $diffW0 = Invoke-Oni host "entdiff $script:OniRoot\host\harness\entities_p28w0_h.json $script:OniRoot\client\harness\entities_p28w0_c.json p28w0 150" 60
    $divW0 = if ($diffW0 -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    Check 'per-entity diff divergent=0 after w0 rollback' ($divW0 -eq 0) $diffW0

    # Resume wHost before Test D (Offline Auto-Freeze)
    Invoke-Oni host "worldpause resume $wHost" 20 | Out-Null
    Wait-WorldPause host $wHost $false 15 | Out-Null

    # 5. Test D: Offline Auto-Freeze! Unpause global if paused, resume wClient, then abruptly disconnect client -> Host stays RUNNING, ONLY wClient freezes!
    $hPreD = Invoke-Oni host 'status' 20
    if ((Get-Field $hPreD 'paused') -eq 'True') { Invoke-Oni host 'toggle' 20 | Out-Null }
    Invoke-Oni client "worldpause resume $wClient" 20 | Out-Null
    $wpBothRun = Wait-WorldPause host $wClient $false 15
    Start-Sleep -Seconds 2
    $hBeforeDisc = Invoke-Oni host 'status' 20
    Check 'both worlds running before client disconnect' ((Get-Field $hBeforeDisc 'paused') -eq 'False' -and $wpBothRun.Ok) $hBeforeDisc

    Invoke-Oni client 'quit' 15 | Out-Null
    $clientQuit = $true
    $hAfterDisc = Wait-Status host 'players=1 ' 90
    Start-Sleep -Seconds 3
    $hStatusAfterDisc = Invoke-Oni host 'status' 20
    $wpAfterDisc = Invoke-Oni host 'worldpause status' 20
    $eHostDisc = Parse-WorldEntry $wpAfterDisc $wHost
    $eClientDisc = Parse-WorldEntry $wpAfterDisc $wClient

    Check 'host did NOT globally pause when client went offline' ((Get-Field $hStatusAfterDisc 'paused') -eq 'False') $hStatusAfterDisc
    Check 'disconnected client planet auto-froze (Offline) while host planet kept running' (
        $eClientDisc.Paused -and ($eClientDisc.Reason -match 'Offline') -and (-not $eHostDisc.Paused)
    ) $wpAfterDisc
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
        if (-not $clientQuit) { Invoke-Oni client 'quit' 15 | Out-Null }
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
    if ($useExisting -and (Test-Path $reuseBackup)) {
        Move-Item $reuseBackup $reuseSave -Force
        $cpDir = Join-Path (Split-Path $reuseSave -Parent) 'oni_together_checkpoints'
        if (Test-Path $cpDir) { Remove-Item $cpDir -Recurse -Force -ErrorAction SilentlyContinue }
    }
    Assert-OniLogClean
    "ARTIFACTS $run"
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
