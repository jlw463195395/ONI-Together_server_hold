# Shared universe on 188: the host generates a new universe without clicks (ONI_TOGETHER_AUTO=new|...), the client
# joins and claims the first fresh home with a crew it rolled itself (ONI_TOGETHER_AUTO_CLAIM=first), the host claims
# another home with a random crew; both sides must show the crews on those worlds and the worlds discovered. Then the
# host saves, both quit, the host reloads the save (and the client rejoins): claims, crews and discovery must survive.
# Ends by quitting both instances and restoring mods.json.
param([int]$Seed = 424242, [string]$Colony = 'OTUniverseTest', [int]$WorldGenTimeoutSec = 1800, [switch]$Server, [switch]$SkipReload)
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
# One-shot environment for the next launch of $Instance (read and renamed by launch_instance.ps1).
function Set-OniEnv([string]$Instance, [hashtable]$Vars) {
    $lines = @($Vars.GetEnumerator() | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value })
    [IO.File]::WriteAllLines("$script:OniRoot\$Instance\env.txt", $lines, (New-Object Text.UTF8Encoding($false)))
}
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Force -ErrorAction SilentlyContinue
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
function Show-Home($Entry) { if ($null -eq $Entry) { return 'missing' }; "w{0} {1} pod={2} dupes={3} discovered={4} owner={5}" -f $Entry.world, $Entry.worldName, $Entry.pod, $Entry.dupes, $Entry.discovered, $Entry.owner }

"MODE seed=$Seed colony=$Colony server=$Server reload=$(-not $SkipReload)"
$aborted = $false
$quitDone = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Clear-OniHarness host; Clear-OniHarness client
Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
try {
    # --- 1. new universe on the host ---------------------------------------------------------------
    Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $t0 = Get-Date
    $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
    Get-OniResultLines host | Where-Object { $_ -match 'auto new' } | ForEach-Object { "  $_" }
    if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed after $([int]((Get-Date) - $t0).TotalSeconds) s: $hosting" }
    $savePath = if ($hosting -match 'save=(.+?\.sav)') { $Matches[1] } else { '' }
    "HOST HOSTING after {0:N0}s save=$savePath" -f ((Get-Date) - $t0).TotalSeconds
    Check 'new universe saved' ($savePath -ne '' -and (Test-Path $savePath)) $savePath
    "UNIVERSE " + (Invoke-Oni host 'universe' 20)
    "SEED " + (Invoke-Oni host 'seed' 20)

    $h0 = Wait-Claims host 'h0' { param($j) $j.shared } 30
    "HOST CLAIMS " + $h0.Line
    $homes = @($h0.Json.homes)
    $hostKey = $h0.Json.localKey
    Check 'shared universe with six claimable homes' ($h0.Ok -and $homes.Count -eq 6) ("homes={0}" -f $homes.Count)
    Check 'every home has a printing pod' (@($homes | Where-Object { -not $_.pod }).Count -eq 0) (($homes | ForEach-Object { "w$($_.world)=$($_.pod)" }) -join ' ')
    $start = @($homes | Where-Object { $_.start }) | Select-Object -First 1
    Check 'start world holds the first crew and is discovered' ($null -ne $start -and $start.dupes -ge 1 -and $start.discovered) (Show-Home $start)
    Check 'other homes start without duplicants' (@($homes | Where-Object { -not $_.start -and $_.dupes -gt 0 }).Count -eq 0) (($homes | ForEach-Object { Show-Home $_ }) -join '; ')
    # Informational: a home inside the start's revealed starmap radius may already be discovered.
    "INFO homes discovered before any claim: " + ((@($homes | Where-Object { $_.discovered }) | ForEach-Object { "w$($_.world)" }) -join ',')
    Check 'nothing claimed yet' ($h0.Json.claimed -eq 0) "claimed=$($h0.Json.claimed)"

    # --- 2. client joins and claims the first fresh home with its own crew ---------------------------
    Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = 'first' }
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
    Check 'client claimed a fresh non-start home' ($c1.Ok -and $null -ne $start -and $clientHome -ne $start.world) "home=$clientHome start=$($start.world)"

    $h1 = Wait-Claims host 'h1' { param($j) (Get-Home $j $clientHome).dupes -ge 1 } 30
    $hh = Get-Home $h1.Json $clientHome
    Check 'host records the client as owner' ($null -ne $hh -and $hh.owner -eq $clientKey) (Show-Home $hh)
    Check 'client home is discovered on the host' ($null -ne $hh -and $hh.discovered) (Show-Home $hh)
    Check 'client crew is on its home (host)' ($null -ne $hh -and $hh.dupes -eq 3) (Show-Home $hh)
    $ch = Get-Home $c1.Json $clientHome
    Check 'client sees its own claim' ($null -ne $ch -and $ch.owner -eq $clientKey) (Show-Home $ch)

    Start-Sleep -Seconds 3
    $hd = Get-Dupes host 'h1'; $cd = Get-Dupes client 'c1'
    $hw = Get-WorldDupes $hd $clientHome; $cw = Get-WorldDupes $cd $clientHome
    "DUPES host total={0} on w{1}: {2}" -f $hd.Count, $clientHome, (($hw | ForEach-Object { "$($_.name)#$($_.netId)" }) -join ', ')
    "DUPES client total={0} on w{1}: {2}" -f $cd.Count, $clientHome, (($cw | ForEach-Object { "$($_.name)#$($_.netId)" }) -join ', ')
    Check 'host dump: three duplicants on the client home' ($hw.Count -eq 3) "count=$($hw.Count)"
    Check 'client dump: the same duplicants on its home' ($cw.Count -eq 3 -and ((@($hw | ForEach-Object { $_.netId }) | Sort-Object) -join ',') -eq ((@($cw | ForEach-Object { $_.netId }) | Sort-Object) -join ',')) ("host={0} client={1}" -f ((@($hw | ForEach-Object { $_.netId }) | Sort-Object) -join ','), ((@($cw | ForEach-Object { $_.netId }) | Sort-Object) -join ','))
    Check 'total duplicants agree' ($hd.Count -eq $cd.Count) "host=$($hd.Count) client=$($cd.Count)"

    # --- 3. the listen-server host claims another home with a random crew ------------------------------
    $r = Invoke-Oni host 'claim first random' 30
    "HOST CLAIM $r"
    $hostHome = if ($r -match ' w(\d+) Claimed') { [int]$Matches[1] } else { -1 }
    Check 'host claim with a random crew' ($r -match 'Claimed crew=3') $r
    $h2 = Wait-Claims host 'h2' { param($j) $null -ne (Get-Home $j $hostHome) } 10
    $hh2 = Get-Home $h2.Json $hostHome
    Check 'host owns its home' ($null -ne $hh2 -and $hh2.owner -eq $hostKey -and $hh2.dupes -eq 3 -and $hh2.discovered) (Show-Home $hh2)
    $c2 = Wait-Claims client 'c2' { param($j) (Get-Home $j $hostHome).owner -eq $hostKey } 30
    Check 'client learns the host claim from the broadcast' $c2.Ok (Show-Home (Get-Home $c2.Json $hostHome))
    $deadline = (Get-Date).AddSeconds(30)
    do { Start-Sleep -Seconds 2; $cw2 = Get-WorldDupes (Get-Dupes client 'c2') $hostHome } while ($cw2.Count -lt 3 -and (Get-Date) -lt $deadline)
    Check 'client dump: the host crew arrived' ($cw2.Count -eq 3) "count=$($cw2.Count)"

    $deny = Invoke-Oni client "claim $hostHome" 20
    Check 'client cannot claim the host home' ($deny -match 'not sent: ') $deny
    $deny2 = Invoke-Oni client 'claim first' 20
    Check 'client cannot claim a second home' ($deny2 -match 'not sent: (already own|no fresh home)') $deny2

    # --- 4. save, quit, reload -------------------------------------------------------------------------
    $s = Invoke-Oni host 'save' 180
    "SAVE $s"
    Check 'host saved the colony' ($s -match 'saved .*claims=2') $s
    Invoke-Oni client 'quit' 15 | Out-Null
    Invoke-Oni host 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
    Stop-OniProcesses
    $quitDone = $true

    if (-not $SkipReload) {
        Clear-OniHarness host; Clear-OniHarness client
        Set-OniEnv host @{ ONI_TOGETHER_AUTO = "host|$savePath|127.0.0.1|8090" }
        Start-OniInstance host -Server:$Server
        $quitDone = $false
        if (-not (Wait-OniReady host 90)) { throw 'host harness not ready after the reload' }
        $r3 = Wait-Status host 'inSession=True.*inGame=True' 600
        "HOST RELOADED after {0:N0}s: {1}" -f $r3.Seconds, $r3.Status
        if (-not $r3.Ok) { throw 'host did not reload the universe save' }
        "UNIVERSE " + (Invoke-Oni host 'universe' 20)
        $h3 = Wait-Claims host 'h3' { param($j) $j.shared } 30
        $a = Get-Home $h3.Json $clientHome; $b = Get-Home $h3.Json $hostHome
        Check 'client claim persisted' ($null -ne $a -and $a.owner -eq $clientKey -and $a.discovered -and $a.dupes -eq 3) (Show-Home $a)
        Check 'host claim persisted' ($null -ne $b -and $b.owner -eq $hostKey -and $b.discovered -and $b.dupes -eq 3) (Show-Home $b)
        $hd3 = Get-Dupes host 'h3'
        Check 'reloaded dump: crews on their homes' ((Get-WorldDupes $hd3 $clientHome).Count -eq 3 -and (Get-WorldDupes $hd3 $hostHome).Count -eq 3) ("w{0}={1} w{2}={3}" -f $clientHome, (Get-WorldDupes $hd3 $clientHome).Count, $hostHome, (Get-WorldDupes $hd3 $hostHome).Count)

        Start-OniInstance client
        if (-not (Wait-OniReady client 90)) { throw 'client harness not ready for the rejoin' }
        $c3s = Wait-Status client 'client=InGame' 600
        if (-not $c3s.Ok) { throw 'client did not rejoin' }
        $c3 = Wait-Claims client 'c3' { param($j) $j.phase -eq 'HasHome' } 60
        Check 'rejoined client still owns its home' ($c3.Ok -and [int]$c3.Json.home -eq $clientHome -and $c3.Json.localKey -eq $clientKey) ("phase={0} home={1}" -f $c3.Json.phase, $c3.Json.home)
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
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    } else {
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    }
    Remove-Item "$script:OniRoot\host\env.txt", "$script:OniRoot\client\env.txt" -Force -ErrorAction SilentlyContinue
    if (Get-Command Save-OniArtifacts -ErrorAction SilentlyContinue) { Save-OniArtifacts }
    "RESULT failures=$script:Failures aborted=$aborted"
}
