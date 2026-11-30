# "Host shared universe" dialog on 188 (M6). Unlike scenario_universe.ps1 the host starts WITHOUT ONI_TOGETHER_AUTO and
# without ONI_TOGETHER_SERVER / _STORY_TRAITS / _PER_WORLD_IMMIGRATION: everything is chosen in the dialog, driven by the
# TestHarness "hostui" command through the real controls (Multiplayer screen button, typed fields, value buttons,
# KButton.SignalClick on Create):
#  1. main menu -> Multiplayer -> "Host shared universe"; the dialog opens with the saved settings;
#  2. type colony / seed, choose -Homes (2-6), story traits, printing mode, play-as-host or -Server, LAN on port 8090;
#     a bad seed is refused with a note and nothing starts;
#  3. Create: the settings land in config.json (hostui state "saved"), worldgen of the chosen variant; a host who plays
#     embarks with "hostui embark" and closes the welcome message ("hostui welcome"), a dedicated server does both itself;
#  4. hosting: the claims match the variant (homes = -Homes), the listen host owns the start world, a dedicated server not;
#  5. a client joins with ONI_TOGETHER_AUTO_CLAIM=first and claims a home; both sides list the same duplicants there.
# Ends by quitting both, putting the mod's config.json copies back (the dialog stores its choices there) and restoring
# mods.json. Parse-checked only on the control host; first real run belongs to 188 (docs/progress/2026-11-30-m6-host-flow.md).
param([int]$Seed = 424244, [string]$Colony = 'OTHostFlowTest', [ValidateRange(2, 6)][int]$Homes = 3, [switch]$Server,
      [ValidateSet('none', 'random', 'all')][string]$StoryTraits = 'none', [switch]$SharedImmigration, [int]$WorldGenTimeoutSec = 1800,
      [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. D:\oni-test\scripts\oni_ctl.ps1
$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Set-OniEnv([string]$Instance, [hashtable]$Vars) {
    $lines = @($Vars.GetEnumerator() | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value })
    [IO.File]::WriteAllLines("$script:OniRoot\$Instance\env.txt", $lines, (New-Object Text.UTF8Encoding($false)))
}
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Recurse -Force -ErrorAction SilentlyContinue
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
function Get-HostUi([string]$Name) {
    $line = Invoke-Oni host "hostui state $Name" 20
    return @{ Line = $line; Json = (Get-OniJson host "hostui_$Name") }
}
# Presses a value button until the dialog state satisfies $Until (at most $Max presses).
function Set-ByPressing([string]$Key, [scriptblock]$Until, [int]$Max = 6) {
    for ($i = 0; $i -le $Max; $i++) {
        $s = Get-HostUi "cycle_$Key"
        if ($null -ne $s.Json -and (& $Until $s.Json)) { return $true }
        if ($i -lt $Max) { Invoke-Oni host "hostui press $Key" 20 | Out-Null }
    }
    return $false
}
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
function Get-WorldDupeIds([string]$Instance, [string]$Name, [int]$World) {
    Invoke-Oni $Instance "dupes $Name" 30 | Out-Null
    $json = Get-OniJson $Instance "dupes_$Name"
    return ((@($json) | Where-Object { $null -ne $_ -and $_.world -eq $World } | ForEach-Object { $_.netId } | Sort-Object) -join ',')
}

"MODE seed=$Seed colony=$Colony homes=$Homes server=$Server stories=$StoryTraits sharedImmigration=$SharedImmigration"
$aborted = $false
$savedBefore = $null
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
# The dialog stores its choices in the mod's config.json (PLib, mods\config\<staticID>\), which later scenarios read too
# (a stored DedicatedServer=true would make a listen-mode scenario's host homeless): back up every copy, restore at the end.
$configBackups = @()
foreach ($root in @("$script:OniRoot\host\klei", "$env:USERPROFILE\Documents\Klei")) {
    Get-ChildItem $root -Recurse -Filter config.json -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match '\\mods\\config\\' } | ForEach-Object {
        Copy-Item $_.FullName "$($_.FullName).m6bak" -Force; $configBackups += $_.FullName; "backed up $($_.FullName)"
    }
}
Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
try {
    # --- 1. main menu -> Multiplayer -> Host shared universe ------------------------------------------
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    Start-Sleep -Seconds 5 # main menu settled
    "DIALOGS " + (Invoke-Oni host 'dialogs close' 20)
    $menu = Invoke-Oni host 'hostui menu' 30
    "MENU $menu"
    $s0 = Get-HostUi 'h0'
    Check 'dialog opens from the Multiplayer screen button' ($null -ne $s0.Json -and $s0.Json.open) $menu
    if ($null -eq $s0.Json -or -not $s0.Json.open) { throw 'host dialog did not open' }
    $savedBefore = $s0.Json.saved
    "SAVED BEFORE $savedBefore"

    # --- 2. fill the dialog --------------------------------------------------------------------------
    "SET " + (Invoke-Oni host 'hostui set seed 12x' 20)
    "CREATE(bad seed) " + (Invoke-Oni host 'hostui press create' 20)
    $bad = Get-HostUi 'bad'
    Check 'a bad seed is refused with a note' ($bad.Json.open -and "$($bad.Json.note)" -ne '' -and -not $bad.Json.flowRunning) ("note='{0}' flow={1}" -f $bad.Json.note, $bad.Json.flowRunning)
    "SET " + (Invoke-Oni host "hostui set colony $Colony" 20)
    "SET " + (Invoke-Oni host "hostui set seed $Seed" 20)
    Check "homes set to $Homes" (Set-ByPressing 'homes' { param($j) [int]$j.homes -eq $Homes }) "homes=$Homes"
    Check "story traits set to $StoryTraits" (Set-ByPressing 'stories' { param($j) $j.stories -eq $StoryTraits } 3) $StoryTraits
    $perWorld = -not $SharedImmigration
    Check "printing per-world=$perWorld" (Set-ByPressing 'printing' { param($j) [bool]$j.perWorld -eq $perWorld } 2) "perWorld=$perWorld"
    Check "role dedicated=$Server" (Set-ByPressing 'role' { param($j) [bool]$j.dedicated -eq $Server.IsPresent } 2) "dedicated=$Server"
    Check 'transport LAN' (Set-ByPressing 'transport' { param($j) $j.transport -eq 'Lan' } 2) 'Lan'
    "SET " + (Invoke-Oni host 'hostui set ip 127.0.0.1' 20)
    "SET " + (Invoke-Oni host 'hostui set port 8090' 20)
    $s1 = Get-HostUi 'h1'
    "FILLED " + $s1.Line
    Check 'fields hold the typed values' ($s1.Json.colony -eq $Colony -and $s1.Json.seed -eq "$Seed" -and $s1.Json.port -eq '8090') ("colony={0} seed={1} port={2}" -f $s1.Json.colony, $s1.Json.seed, $s1.Json.port)

    # --- 3. create -----------------------------------------------------------------------------------
    $t0 = Get-Date
    "CREATE " + (Invoke-Oni host 'hostui press create' 20)
    $s2 = Get-HostUi 'h2'
    Check 'dialog closed and flow running' (-not $s2.Json.open -and $s2.Json.flowRunning) $s2.Line
    $dedicatedText = "dedicated=" + $Server.IsPresent
    Check 'settings saved to config.json' ("$($s2.Json.saved)" -match "homes=$Homes" -and "$($s2.Json.saved)" -match $dedicatedText -and "$($s2.Json.saved)" -match "stories=$StoryTraits") $s2.Json.saved
    if (-not $Server) {
        $embarkWait = Wait-OniResult host 'waiting for the player to choose the starting crew|auto new FAILED' 0 $WorldGenTimeoutSec
        if ($embarkWait -match 'FAILED') { throw "new universe failed: $embarkWait" }
        Start-Sleep -Seconds 3 # a player looks at the cards
        "EMBARK " + (Invoke-Oni host 'hostui embark' 20)
        $welcome = Wait-OniResult host 'waiting for the player to close the welcome message|auto new FAILED' 0 300
        if ($welcome -match 'FAILED') { throw "new universe failed: $welcome" }
        Start-Sleep -Seconds 2
        "WELCOME " + (Invoke-Oni host 'hostui welcome' 20)
    }
    $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED|auto new cancelled' 0 $WorldGenTimeoutSec
    @(Get-OniResultLines host | Where-Object { $_ -match 'auto new' }) | ForEach-Object { "  $_" }
    if ($hosting -notmatch 'auto new: hosting') { throw "new universe did not host after $([int]((Get-Date) - $t0).TotalSeconds) s: $hosting" }
    $settingsLine = @(Get-OniResultLines host | Where-Object { $_ -match 'auto new: settings' }) | Select-Object -Last 1
    Check 'worldgen used the chosen variant' ($settingsLine -match ("cluster=clusters/OniTogetherSharedUniverse" + $(if ($Homes -eq 6) { ' ' } else { "H$Homes " })) -and $settingsLine -match "worlds=$($Homes + 10) ") $settingsLine
    Check 'worldgen used the typed seed (or a retry after it)' ($settingsLine -match 'seed=\d+') $settingsLine

    # --- 4. the universe -----------------------------------------------------------------------------
    $h0 = Wait-Claims host 'h0' { param($j) $j.shared } 30
    "HOST CLAIMS " + $h0.Line
    $start = @($h0.Json.homes | Where-Object { $_.start }) | Select-Object -First 1
    Check "$Homes claimable homes" ($h0.Ok -and @($h0.Json.homes).Count -eq $Homes) ("homes={0}" -f @($h0.Json.homes).Count)
    if ($Server) { Check 'dedicated host leaves the start world free' ($null -ne $start -and "$($start.owner)" -eq '' -and $h0.Json.claimed -eq 0) $h0.Line }
    else { Check 'listen host owns the start world' ($null -ne $start -and $start.owner -eq $h0.Json.localKey -and $h0.Json.claimed -eq 1) $h0.Line }
    "IMMIGRATION " + (Invoke-Oni host 'immigration' 20)

    # --- 5. a client joins and claims ----------------------------------------------------------------
    Set-OniEnv client @{ ONI_TOGETHER_AUTO = 'join|127.0.0.1|8090'; ONI_TOGETHER_AUTO_CLAIM = 'first' }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s' }
    $c = Wait-Status client 'client=InGame' 600
    "CLIENT READY after {0:N0}s" -f $c.Seconds
    if (-not $c.Ok) { throw 'client did not get into the game' }
    $cc = Wait-Claims client 'c1' { param($j) $j.phase -eq 'HasHome' } 180
    "CLIENT CLAIMS " + $cc.Line
    Check 'client claimed a home' $cc.Ok $cc.Line
    $homeWorld = [int]$cc.Json.home
    Start-Sleep -Seconds 8
    $hostIds = Get-WorldDupeIds host 'hd' $homeWorld
    $clientIds = Get-WorldDupeIds client 'cd' $homeWorld
    Check 'both sides list the same duplicants on the claimed home' ($hostIds -ne '' -and $hostIds -eq $clientIds) "w$homeWorld host=[$hostIds] client=[$clientIds]"
}
catch {
    $aborted = $true
    "ABORT $_"
}
finally {
    # Put the host profile's server settings back: the dialog wrote this run's choices into its config.json.
    if ($null -ne $savedBefore) { "SAVED AFTER " + (Get-HostUi 'end').Json.saved; "SAVED BEFORE $savedBefore" }
    if (Get-Command Save-OniArtifacts -ErrorAction SilentlyContinue) { Save-OniArtifacts 'host-flow' | Select-Object -Last 1 }
    Stop-OniTest
    foreach ($f in $configBackups) { if (Test-Path "$f.m6bak") { Move-Item "$f.m6bak" $f -Force; "restored $f" } }
    Assert-OniLogClean
}
"RESULT failures=$script:Failures aborted=$aborted"
if ($aborted -or $script:Failures -gt 0) { exit 1 }
