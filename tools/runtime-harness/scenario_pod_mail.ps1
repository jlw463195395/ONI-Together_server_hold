# M6 printing-pod mail on 188, driven by the TestHarness "mail" command.
# The host generates a new shared universe (seed 424244) and hosts it; the client joins and claims home B.
#  1. Both sides resolve mail on (default 0.5 cycle = 300 s) with both claimed homes active; mail screen works.
#  2. Host fills home A's outbox with Iron (50 kg) + FieldRation (2 units), sets destination to home B, sends.
#     Both host and client see shipment #1 in transit, outbox empty, transit populated, mass conserved.
#  3. Save, quit, host reloads, client rejoins while shipment #1 is IN TRANSIT (-SkipReload skips):
#     verify shipment #1 and its transit items survive save/load intact with 0 load warnings on both sides.
#  4. Host fast-forwards delivery ("mail ff all"): shipment arrives at home B on both sides; mass moves from
#     transit:wA to world:wB identically on host and client.
#  5. Reverse direction (client -> host): host fills home B's outbox with Cuprite (40 kg); CLIENT sets dest
#     to home A and sends; both see shipment in transit; host delivers; items arrive at home A on both sides.
#  6. Per-entity diff (entdiff) between host and client is divergent=0; 0 [ERROR] in both Player.logs.
param([int]$Seed = 424244, [string]$Colony = 'OTPodMailTest', [int]$WorldGenTimeoutSec = 1800, [switch]$Server,
      [switch]$SkipReload, [string[]]$AllowErrorPattern = @())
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
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Recurse -Force -ErrorAction SilentlyContinue
}
function Save-Phase([string]$Phase) {
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$Phase-$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$Phase-$instance-Player.log" -ErrorAction SilentlyContinue
    }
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
function Wait-Mail([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) { Wait-Json $Instance "mail $Name" "mail_$Name" $Until $TimeoutSec }
function Get-Pod($Json, [int]$World) { return @($Json.pods | Where-Object { [int]$_.world -eq $World }) | Select-Object -First 1 }
function Get-CensusVal($Json, [string]$Tag, [string]$Place) {
    if ($null -eq $Json -or $null -eq $Json.tags) { return 0.0 }
    $t = $Json.tags.PSObject.Properties[$Tag]
    if ($null -eq $t -or $null -eq $t.Value) { return 0.0 }
    $p = $t.Value.PSObject.Properties[$Place]
    if ($null -eq $p) { return 0.0 }
    return [double]$p.Value
}
function Get-MailCensus([string]$Instance, [string]$Name, [string]$Tags) {
    $line = Invoke-Oni $Instance "mail census $Name $Tags" 20
    $json = Get-OniJson $Instance "mailcensus_$Name"
    return @{ Line = $line; Json = $json }
}
function Show-Mail($Json) {
    $pods = (@($Json.pods | Where-Object { $_.active } | ForEach-Object { "w$($_.world)->w$($_.destination) out=$($_.outboxKg)kg/$($_.outboxItems) tr=$($_.transitKg)kg/$($_.transitItems)" }) -join '; ')
    $ships = (@($Json.shipments | ForEach-Object { "#$($_.id) w$($_.from)->w$($_.to) $($_.mass)kg/$($_.items) rem=$($_.remaining)s" }) -join '; ')
    return "en=$($Json.enabled) tr=$($Json.transitSeconds)s warn=$(@($Json.warnings).Count) pods=[$pods] ships=[$ships]"
}

"MODE seed=$Seed colony=$Colony server=$Server reload=$(-not $SkipReload)"
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-pod-mail'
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
    # --- 1. new universe, client claims home B ----------------------------------------------------------------
    Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s' }
    $t0 = Get-Date
    $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
    if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed after $([int]((Get-Date) - $t0).TotalSeconds) s: $hosting" }
    $savePath = if ($hosting -match 'save=(.+?\.sav)') { $Matches[1] } else { '' }
    "HOST HOSTING after {0:N0}s save=$savePath" -f ((Get-Date) - $t0).TotalSeconds
    "DIALOGS host: " + ((Invoke-Oni host 'dialogs close' 20) -replace '^.*=> ', '')

    $hc = Wait-Claims host 'h0c' { param($j) $j.shared } 30
    $homeA = [int](@($hc.Json.homes | Where-Object { $_.start }) | Select-Object -First 1).world

    Join-Client @{ ONI_TOGETHER_AUTO_CLAIM = 'first,random' } 'join'
    $c0 = Wait-Claims client 'c0' { param($j) $j.phase -eq 'HasHome' } 180
    if (-not $c0.Ok) { throw "client got no home: phase=$($c0.Json.phase) last=$($c0.Json.last)" }
    $homeB = [int]$c0.Json.home
    "HOMES A=w$homeA B=w$homeB"
    if ($homeA -eq $homeB) { throw "host and client ended up on the same world w$homeA (use listen mode, not -Server, or claim a second home)" }

    # Pause while testing so duplicants do not eat FieldRation or haul Iron away.
    Invoke-Oni host 'pause' 20 | Out-Null
    Start-Sleep -Seconds 2

    $m0h = Wait-Mail host 'm0h' { param($j) $j.enabled -and (Get-Pod $j $homeA).active -and (Get-Pod $j $homeB).active } 30
    $m0c = Wait-Mail client 'm0c' { param($j) $j.enabled -and (Get-Pod $j $homeA).active -and (Get-Pod $j $homeB).active } 30
    "HOST MAIL " + (Show-Mail $m0h.Json)
    "CLIENT MAIL " + (Show-Mail $m0c.Json)
    Check 'both sides resolve pod mail on with both homes active' ($m0h.Ok -and $m0c.Ok -and [Math]::Abs([double]$m0h.Json.transitSeconds - 300.0) -lt 1.0) "host=$(Show-Mail $m0h.Json)"

    $scrH = Invoke-Oni host "mail screen $homeA" 20
    $scrC = Invoke-Oni client "mail screen $homeB" 20
    Check 'mail screen opens on both pods and offers the other home' ($scrH -match "offered=\[$homeB=" -and $scrC -match "offered=\[$homeA=") "host=$scrH || client=$scrC"

    # --- 2. Host -> Client shipment (Iron 50 kg + FieldRation 2 units) ---------------------------------------
    $tagsAB = 'Iron,FieldRation'
    $cBeforeH = Get-MailCensus host 'before_h' $tagsAB
    $cBeforeC = Get-MailCensus client 'before_c' $tagsAB
    $baseIronTotal = Get-CensusVal $cBeforeH.Json 'Iron' 'total'
    $baseFoodTotal = Get-CensusVal $cBeforeH.Json 'FieldRation' 'total'
    $baseIronB = Get-CensusVal $cBeforeH.Json 'Iron' "world:w$homeB"
    $baseFoodB = Get-CensusVal $cBeforeH.Json 'FieldRation' "world:w$homeB"

    $f1 = Invoke-Oni host "mail fill $homeA Iron 50" 20
    $f2 = Invoke-Oni host "mail fill $homeA FieldRation 2" 20
    "FILL $f1 || $f2"
    $d1 = Invoke-Oni host "mail dest $homeA $homeB" 20
    "DEST $d1"
    # Wait for client to mirror outbox before sending
    $mFillC = Wait-Mail client 'mfillc' { param($j) (Get-Pod $j $homeA).outboxKg -ge 51.0 -and [int](Get-Pod $j $homeA).destination -eq $homeB } 20
    Check 'client mirrors filled outbox and destination' $mFillC.Ok (Show-Mail $mFillC.Json)

    $send1 = Invoke-Oni host "mail send $homeA" 20
    "SEND A->B: $send1"
    Check 'host dispatched A->B shipment' ($send1 -match 'sent shipment #') $send1

    $mTrH = Wait-Mail host 'mtrh' { param($j) @($j.shipments).Count -eq 1 -and (Get-Pod $j $homeA).outboxItems -eq 0 -and (Get-Pod $j $homeA).transitKg -ge 51.0 } 20
    $mTrC = Wait-Mail client 'mtrc' { param($j) @($j.shipments).Count -eq 1 -and (Get-Pod $j $homeA).outboxItems -eq 0 -and (Get-Pod $j $homeA).transitKg -ge 51.0 } 20
    Check 'both sides see shipment in transit (outbox empty, transit populated)' ($mTrH.Ok -and $mTrC.Ok) ("host=$(Show-Mail $mTrH.Json) || client=$(Show-Mail $mTrC.Json)")

    $cTrH = Get-MailCensus host 'tr_h' $tagsAB
    $cTrC = Get-MailCensus client 'tr_c' $tagsAB
    $trIronH = Get-CensusVal $cTrH.Json 'Iron' "transit:w$homeA"
    $trIronC = Get-CensusVal $cTrC.Json 'Iron' "transit:w$homeA"
    $trFoodH = Get-CensusVal $cTrH.Json 'FieldRation' "transit:w$homeA"
    $trFoodC = Get-CensusVal $cTrC.Json 'FieldRation' "transit:w$homeA"
    Check 'in-transit census matches on both sides' ([Math]::Abs($trIronH - 50.0) -lt 0.1 -and [Math]::Abs($trIronC - 50.0) -lt 0.1 -and $trFoodH -ge 1.9 -and [Math]::Abs($trFoodH - $trFoodC) -lt 0.1) "iron=$trIronH/$trIronC food=$trFoodH/$trFoodC"

    # --- 3. Save, quit, reload, rejoin WHILE IN TRANSIT ------------------------------------------------------
    if (-not $SkipReload) {
        $sv = Invoke-Oni host 'save' 180
        Check 'host saved while shipment in transit' ($sv -match 'saved ') $sv
        $path = if ($sv -match 'saved (\S+\.sav)') { $Matches[1] } else { $savePath }
        Stop-Both
        $quitDone = $true
        Save-Phase 'p1'

        Start-Host @{ ONI_TOGETHER_AUTO = "host|$path|127.0.0.1|8090" } 'reload'
        $quitDone = $false
        Invoke-Oni host 'pause' 20 | Out-Null
        # Wait > 3s so Reconcile() runs on the host (2s after resolve)
        Start-Sleep -Seconds 4
        $mRelH = Wait-Mail host 'mrelh' { param($j) $j.enabled -and @($j.shipments).Count -eq 1 -and (Get-Pod $j $homeA).transitKg -ge 51.0 } 30
        Check 'shipment and transit items survive host save/reload with 0 warnings' ($mRelH.Ok -and @($mRelH.Json.warnings).Count -eq 0) (Show-Mail $mRelH.Json)

        Join-Client $null 'rejoin'
        # Re-pause after rejoin (ResumeWhenAllReady unpauses) so duplicants do not haul or eat FieldRation mid-census.
        Invoke-Oni host 'pause' 20 | Out-Null
        Start-Sleep -Seconds 2
        $mRelC = Wait-Mail client 'mrelc' { param($j) $j.enabled -and @($j.shipments).Count -eq 1 -and (Get-Pod $j $homeA).transitKg -ge 51.0 } 30
        Check 'rejoined client sees the in-transit shipment and items intact' $mRelC.Ok (Show-Mail $mRelC.Json)
    }

    # --- 4. Fast-forward delivery A -> B ---------------------------------------------------------------------
    $ff1 = Invoke-Oni host 'mail ff all' 20
    "FF A->B: $ff1"
    Check 'fast-forward delivered shipment A->B' ($ff1 -match 'arrived 1, left 0') $ff1

    $mDelH = Wait-Mail host 'mdelh' { param($j) @($j.shipments).Count -eq 0 -and (Get-Pod $j $homeA).transitItems -eq 0 } 20
    $mDelC = Wait-Mail client 'mdelc' { param($j) @($j.shipments).Count -eq 0 -and (Get-Pod $j $homeA).transitItems -eq 0 } 20
    Check 'both sides clear transit after A->B arrival' ($mDelH.Ok -and $mDelC.Ok) ("host=$(Show-Mail $mDelH.Json) || client=$(Show-Mail $mDelC.Json)")

    Start-Sleep -Seconds 3
    $cDelH = Get-MailCensus host 'del_h' $tagsAB
    $cDelC = Get-MailCensus client 'del_c' $tagsAB
    $ironBH = Get-CensusVal $cDelH.Json 'Iron' "world:w$homeB"
    $ironBC = Get-CensusVal $cDelC.Json 'Iron' "world:w$homeB"
    $foodBH = Get-CensusVal $cDelH.Json 'FieldRation' "world:w$homeB"
    $foodBC = Get-CensusVal $cDelC.Json 'FieldRation' "world:w$homeB"
    $ironTotH = Get-CensusVal $cDelH.Json 'Iron' 'total'
    $ironTotC = Get-CensusVal $cDelC.Json 'Iron' 'total'
    Check 'delivered Iron (+50 kg) and FieldRation arrived at home B on both sides' (
        [Math]::Abs(($ironBH - $baseIronB) - 50.0) -lt 0.2 -and
        [Math]::Abs($ironBH - $ironBC) -lt 0.2 -and
        ($foodBH - $baseFoodB) -ge 1.9 -and
        [Math]::Abs($foodBH - $foodBC) -lt 0.2 -and
        [Math]::Abs(($ironTotH - $baseIronTotal) - 50.0) -lt 0.2 -and
        [Math]::Abs($ironTotH - $ironTotC) -lt 0.2
    ) "B iron=$($ironBH-$baseIronB)/$($ironBC-$baseIronB) food=$($foodBH-$baseFoodB)/$($foodBC-$baseFoodB) totIron=$ironTotH/$ironTotC"

    # --- 5. Reverse direction: Client -> Host (Cuprite 40 kg) ------------------------------------------------
    $cRevBefore = Get-MailCensus host 'rev_before' 'Cuprite'
    $baseCupA = Get-CensusVal $cRevBefore.Json 'Cuprite' "world:w$homeA"
    $f3 = Invoke-Oni host "mail fill $homeB Cuprite 40" 20
    "FILL B: $f3"
    $d2 = Invoke-Oni client "mail dest $homeB $homeA" 20
    "CLIENT DEST B->A: $d2"
    $mDest2 = Wait-Mail host 'mdest2' { param($j) [int](Get-Pod $j $homeB).destination -eq $homeA -and (Get-Pod $j $homeB).outboxKg -ge 39.9 } 20
    Check 'client destination setting reached host for home B' $mDest2.Ok (Show-Mail $mDest2.Json)

    $send2 = Invoke-Oni client "mail send $homeB" 20
    "CLIENT SEND B->A: $send2"
    $mTr2H = Wait-Mail host 'mtr2h' { param($j) @($j.shipments).Count -eq 1 -and (Get-Pod $j $homeB).transitKg -ge 39.9 } 20
    $mTr2C = Wait-Mail client 'mtr2c' { param($j) @($j.shipments).Count -eq 1 -and (Get-Pod $j $homeB).transitKg -ge 39.9 } 20
    Check 'client send request dispatched B->A shipment on both sides' ($mTr2H.Ok -and $mTr2C.Ok) ("host=$(Show-Mail $mTr2H.Json) || client=$(Show-Mail $mTr2C.Json)")

    $ff2 = Invoke-Oni host 'mail ff all' 20
    "FF B->A: $ff2"
    Check 'fast-forward delivered shipment B->A' ($ff2 -match 'arrived 1, left 0') $ff2
    Start-Sleep -Seconds 3
    $cRevH = Get-MailCensus host 'rev_h' 'Cuprite'
    $cRevC = Get-MailCensus client 'rev_c' 'Cuprite'
    $cupAH = Get-CensusVal $cRevH.Json 'Cuprite' "world:w$homeA"
    $cupAC = Get-CensusVal $cRevC.Json 'Cuprite' "world:w$homeA"
    Check 'delivered Cuprite (+40 kg) arrived at home A on both sides' ([Math]::Abs(($cupAH - $baseCupA) - 40.0) -lt 0.2 -and [Math]::Abs($cupAH - $cupAC) -lt 0.2) "A cuprite=$($cupAH-$baseCupA)/$($cupAC-$baseCupA)"

    # --- 6. Per-entity diff -----------------------------------------------------------------------------------
    # Let EntityReconciler finish reconciling any post-rejoin world chunks on w0 before comparing entities.
    Invoke-Oni client "world $homeA" 20 | Out-Null
    Invoke-Oni host 'unpause' 20 | Out-Null
    Start-Sleep -Seconds 6
    Invoke-Oni host 'pause' 20 | Out-Null
    Start-Sleep -Seconds 2
    Invoke-Oni host 'entities mail_h' 30 | Out-Null
    Invoke-Oni client 'entities mail_c' 30 | Out-Null
    $diff = Invoke-Oni host "entdiff $script:OniRoot\host\harness\entities_mail_h.json $script:OniRoot\client\harness\entities_mail_c.json mail 150" 30
    "ENTDIFF $diff"
    $div = if ($diff -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    Check 'per-entity diff 0 after bidirectional pod mail' ($div -eq 0) $diff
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
