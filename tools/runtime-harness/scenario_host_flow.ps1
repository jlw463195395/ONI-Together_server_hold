# "Host shared universe" dialog on 188 (M6 Stage D). Unlike scenario_universe.ps1 the host starts WITHOUT ONI_TOGETHER_AUTO
# and without ONI_TOGETHER_SERVER / _STORY_TRAITS / _PER_WORLD_IMMIGRATION: everything is chosen in the simplified Chinese
# dialog, driven by the TestHarness "hostui" command through the real controls (Multiplayer screen button, typed fields,
# value buttons, KButton.SignalClick on Create):
#  1. main menu -> Multiplayer -> "Host shared universe" (optional dual-resolution screenshots when -CaptureShots is set);
#  2. type colony / seed, choose -Scale (Standard=16w/6 homes, Large=32w/12 homes), -Style (Moonlet|Classic|Mixed),
#     story traits, printing / research / schedules / pod mail modes, play-as-host or -Server, direct LAN on port 8090;
#     verify auto-detected IP is populated and a bad seed is refused with a note;
#  3. Create: the settings land in config.json (hostui state "saved"), worldgen of the chosen preset; a host who plays
#     embarks with "hostui embark" and closes the welcome message ("hostui welcome"), a dedicated server does both itself;
#  4. hosting: the claims match the chosen preset (6 or 12 homes), listen host owns the start world, dedicated server not;
#  5. a client joins with ONI_TOGETHER_AUTO_CLAIM=first and claims a home; both sides list the same duplicants there.
# Ends by quitting both, putting the mod's config.json copies back, restoring screen prefs and mods.json.
param([int]$Seed = 424244, [string]$Colony = 'OTHostFlowTest',
      [ValidateSet('Standard', 'Large')][string]$Scale = 'Standard',
      [ValidateSet('Moonlet', 'Classic', 'Mixed')][string]$Style = 'Mixed',
      [switch]$Server,
      [ValidateSet('none', 'random', 'all')][string]$StoryTraits = 'none',
      [switch]$SharedImmigration, [switch]$GlobalResearch, [switch]$SharedSchedules, [switch]$DisableMail,
      [switch]$CaptureShots,
      [int]$WorldGenTimeoutSec = 1800,
      [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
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

$ExpectedHomes = if ($Scale -eq 'Large') { 12 } else { 6 }
$ExpectedWorlds = if ($Scale -eq 'Large') { 32 } else { 16 }
$ExpectedCluster = switch ("$Scale|$Style") {
    'Standard|Moonlet' { 'clusters/OniTogetherSharedUniverse' }
    'Standard|Classic' { 'clusters/OniTogetherSharedUniverseClassic' }
    'Standard|Mixed'   { 'clusters/OniTogetherSharedUniverseMixed' }
    'Large|Moonlet'    { 'clusters/OniTogetherSharedUniverseLarge' }
    'Large|Classic'    { 'clusters/OniTogetherSharedUniverseLargeClassic' }
    'Large|Mixed'      { 'clusters/OniTogetherSharedUniverseLargeMixed' }
}

"MODE seed=$Seed colony=$Colony scale=$Scale style=$Style cluster=$ExpectedCluster server=$Server stories=$StoryTraits sharedImmigration=$SharedImmigration globalResearch=$GlobalResearch sharedSchedules=$SharedSchedules disableMail=$DisableMail captureShots=$CaptureShots"
$aborted = $false
$savedBefore = $null
$prefsSaved = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
if ($CaptureShots) {
    "SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save) -join ' | ')
    $prefsSaved = $true
}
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
    # launch_instance.ps1 defaults host to ONI_TOGETHER_AUTO=host|warehouse.sav; clear it so we stay on MainMenu.
    Set-OniEnv host @{ ONI_TOGETHER_AUTO = '' }
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    Start-Sleep -Seconds 5 # main menu settled
    "DIALOGS " + (Invoke-Oni host 'dialogs close' 20)

    if ($CaptureShots) {
        "RES_1024 " + (Invoke-Oni host 'resolution 1024 576' 20)
        Start-Sleep -Seconds 2
        "OPENMENU_1024 " + (Invoke-Oni host 'hostui openmenu' 20)
        Start-Sleep -Seconds 1
        "LAYOUT_MENU_1024 " + (Invoke-Oni host 'hostui layout menu_1024' 20)
        $lm1024 = Get-OniJson host 'hostui_layout_menu_1024'
        Check 'multiplayer menu hides Steam/Custom tabs at 1024x576' ($null -ne $lm1024 -and $lm1024.multiplayer.open -and $lm1024.multiplayer.steamTabsHidden) ("open=$($lm1024.multiplayer.open) steamHidden=$($lm1024.multiplayer.steamTabsHidden)")
        "SHOT_MENU_1024 " + (Invoke-Oni host 'hostui shot menu_1024' 20)
        Start-Sleep -Seconds 2
        "MENU_1024 " + (Invoke-Oni host 'hostui menu' 30)
        Start-Sleep -Seconds 1
        "LAYOUT_HOST_1024 " + (Invoke-Oni host 'hostui layout host_1024' 20)
        $lh1024 = Get-OniJson host 'hostui_layout_host_1024'
        Check 'host dialog fits inside 1024x576 with scroll and visible Create/Cancel' ($null -ne $lh1024 -and $lh1024.dialogOpen -and $lh1024.scrollActive -and $lh1024.dialogRect.inScreen -and $lh1024.createRect.inScreen -and $lh1024.cancelRect.inScreen) ("screen=$($lh1024.screenW)x$($lh1024.screenH) scroll=$($lh1024.scrollActive) dialog=$($lh1024.dialogRect.width)x$($lh1024.dialogRect.height) inScreen=$($lh1024.dialogRect.inScreen) createIn=$($lh1024.createRect.inScreen) cancelIn=$($lh1024.cancelRect.inScreen)")
        "SHOT_HOST_1024 " + (Invoke-Oni host 'hostui shot host_1024' 20)
        Start-Sleep -Seconds 2
        "CLOSE_1024 " + (Invoke-Oni host 'hostui close' 20)
        "RES_HI " + (Invoke-Oni host 'resolution 2560 1440' 20)
        Start-Sleep -Seconds 2
        "OPENMENU_HI " + (Invoke-Oni host 'hostui openmenu' 20)
        Start-Sleep -Seconds 1
        "LAYOUT_MENU_HI " + (Invoke-Oni host 'hostui layout menu_hi' 20)
        $lmHi = Get-OniJson host 'hostui_layout_menu_hi'
        $menuJoined = (@($lmHi.multiplayer.texts) -join ' | ')
        Check 'multiplayer menu translated to Chinese without English Host/Join leftovers' ($menuJoined -match '\u65b0\u5efa\u5171\u4eab\u5b87\u5b99' -and $menuJoined -notmatch '\b(Host Game|Join Game|Host shared universe|Play via Steam)\b') $menuJoined.Substring(0, [Math]::Min(180, $menuJoined.Length))
        "SHOT_MENU_HI " + (Invoke-Oni host 'hostui shot menu_hi' 20)
        Start-Sleep -Seconds 2
    }

    $menu = Invoke-Oni host 'hostui menu' 30
    "MENU $menu"
    $s0 = Get-HostUi 'h0'
    Check 'dialog opens from the Multiplayer screen button' ($null -ne $s0.Json -and $s0.Json.open) $menu
    if ($null -eq $s0.Json -or -not $s0.Json.open) { throw 'host dialog did not open' }
    if ($CaptureShots) {
        Start-Sleep -Seconds 1
        "LAYOUT_HOST_HI " + (Invoke-Oni host 'hostui layout host_hi' 20)
        $lhHi = Get-OniJson host 'hostui_layout_host_hi'
        $hostJoined = (@($lhHi.dialogTexts) -join ' | ')
        Check 'host dialog fits inside hi-res screen without scroll and with Chinese labels' ($null -ne $lhHi -and $lhHi.dialogOpen -and (-not $lhHi.scrollActive) -and $lhHi.dialogRect.inScreen -and $lhHi.createRect.inScreen -and $lhHi.cancelRect.inScreen -and ($hostJoined -match '\u521b\u5efa\u5e76\u5f00\u670d') -and ($hostJoined -notmatch '\b(Host shared universe|Story traits|Printing pods)\b')) ("screen=$($lhHi.screenW)x$($lhHi.screenH) scroll=$($lhHi.scrollActive) dialog=$($lhHi.dialogRect.width)x$($lhHi.dialogRect.height) inScreen=$($lhHi.dialogRect.inScreen) createIn=$($lhHi.createRect.inScreen)")
        "SHOT_HOST_HI " + (Invoke-Oni host 'hostui shot host_hi' 20)
        Start-Sleep -Seconds 2
    }
    $savedBefore = $s0.Json.saved
    "SAVED BEFORE $savedBefore"
    Check 'auto-detected host IP is populated' ("$($s0.Json.detectedIp)" -match '^\d+\.\d+\.\d+\.\d+$') ("detectedIp={0} kind={1}" -f $s0.Json.detectedIp, $s0.Json.detectedKind)
    $btnList = @($s0.Json.buttons)
    Check 'direct-connect UI exposes preset controls without Steam transport toggle' (($btnList -contains 'scale') -and ($btnList -contains 'style') -and ($btnList -contains 'research') -and ($btnList -contains 'schedules') -and ($btnList -contains 'mail') -and -not ($btnList -contains 'transport')) ("buttons=" + ($btnList -join ','))

    # --- 2. fill the dialog --------------------------------------------------------------------------
    "SET " + (Invoke-Oni host 'hostui set seed 12x' 20)
    "CREATE(bad seed) " + (Invoke-Oni host 'hostui press create' 20)
    $bad = Get-HostUi 'bad'
    Check 'a bad seed is refused with a note' ($bad.Json.open -and "$($bad.Json.note)" -ne '' -and -not $bad.Json.flowRunning) ("note='{0}' flow={1}" -f $bad.Json.note, $bad.Json.flowRunning)
    "SET " + (Invoke-Oni host "hostui set colony $Colony" 20)
    "SET " + (Invoke-Oni host "hostui set seed $Seed" 20)
    Check "scale set to $Scale" (Set-ByPressing 'scale' { param($j) $j.scale -eq $Scale } 3) "scale=$Scale"
    Check "style set to $Style" (Set-ByPressing 'style' { param($j) $j.style -eq $Style } 4) "style=$Style"
    Check "story traits set to $StoryTraits" (Set-ByPressing 'stories' { param($j) $j.stories -eq $StoryTraits } 4) $StoryTraits
    $perWorld = -not $SharedImmigration
    $perResearch = -not $GlobalResearch
    $perSchedules = -not $SharedSchedules
    $mailOn = -not $DisableMail
    Check "printing per-world=$perWorld" (Set-ByPressing 'printing' { param($j) [bool]$j.perWorld -eq $perWorld } 2) "perWorld=$perWorld"
    Check "research per-player=$perResearch" (Set-ByPressing 'research' { param($j) [bool]$j.research -eq $perResearch } 2) "research=$perResearch"
    Check "schedules per-player=$perSchedules" (Set-ByPressing 'schedules' { param($j) [bool]$j.schedules -eq $perSchedules } 2) "schedules=$perSchedules"
    Check "pod mail enabled=$mailOn" (Set-ByPressing 'mail' { param($j) [bool]$j.mail -eq $mailOn } 5) "mail=$mailOn"
    Check "role dedicated=$Server" (Set-ByPressing 'role' { param($j) [bool]$j.dedicated -eq $Server.IsPresent } 2) "dedicated=$Server"
    "SET " + (Invoke-Oni host 'hostui set ip 127.0.0.1' 20)
    "SET " + (Invoke-Oni host 'hostui set port 8090' 20)
    $s1 = Get-HostUi 'h1'
    "FILLED " + $s1.Line
    Check 'fields hold the typed values and preset cluster' ($s1.Json.colony -eq $Colony -and $s1.Json.seed -eq "$Seed" -and $s1.Json.port -eq '8090' -and $s1.Json.cluster -eq $ExpectedCluster -and $s1.Json.transport -eq 'Lan') ("colony={0} seed={1} port={2} cluster={3} transport={4}" -f $s1.Json.colony, $s1.Json.seed, $s1.Json.port, $s1.Json.cluster, $s1.Json.transport)

    # --- 3. create -----------------------------------------------------------------------------------
    $t0 = Get-Date
    "CREATE " + (Invoke-Oni host 'hostui press create' 20)
    $s2 = Get-HostUi 'h2'
    Check 'dialog closed and flow running' (-not $s2.Json.open -and $s2.Json.flowRunning) $s2.Line
    $dedicatedText = "dedicated=" + $Server.IsPresent
    Check 'settings saved to config.json' ("$($s2.Json.saved)" -match "scale=$Scale" -and "$($s2.Json.saved)" -match "style=$Style" -and "$($s2.Json.saved)" -match $dedicatedText -and "$($s2.Json.saved)" -match "stories=$StoryTraits") $s2.Json.saved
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
    Check 'worldgen used the chosen preset' ($settingsLine -match ("cluster=$([regex]::Escape($ExpectedCluster)) ") -and $settingsLine -match "worlds=$ExpectedWorlds ") $settingsLine
    Check 'worldgen used the typed seed (or a retry after it)' ($settingsLine -match 'seed=\d+') $settingsLine

    # --- 4. the universe -----------------------------------------------------------------------------
    $h0 = Wait-Claims host 'h0' { param($j) $j.shared } 30
    "HOST CLAIMS " + $h0.Line
    $start = @($h0.Json.homes | Where-Object { $_.start }) | Select-Object -First 1
    Check "$ExpectedHomes claimable homes" ($h0.Ok -and @($h0.Json.homes).Count -eq $ExpectedHomes) ("homes={0}" -f @($h0.Json.homes).Count)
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
    Start-Sleep -Seconds 2
    foreach ($f in $configBackups) { if (Test-Path "$f.m6bak") { Move-Item "$f.m6bak" $f -Force; "restored $f" } }
    if ($prefsSaved) { "SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore) -join ' | ') }
    Assert-OniLogClean
}
"RESULT failures=$script:Failures aborted=$aborted"
if ($aborted -or $script:Failures -gt 0) { exit 1 }
