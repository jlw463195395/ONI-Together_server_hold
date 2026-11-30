# Home picker on 188 (sibling of scenario_universe.ps1, the end-to-end claim scenario). The host generates a new universe
# without clicks; a listen-server host (default) must own the start world, a dedicated host (-Server) must leave it free.
# The client joins WITHOUT ONI_TOGETHER_AUTO_CLAIM: the picker has to open by itself, list six homes that match the client's
# claims, and is then driven through its real buttons with the TestHarness "picker" command (KButton.SignalClick, so
# disabled buttons stay disabled; "picker esc" is the Escape key through KScreenManager):
#  - listen:  the host's start world cannot be selected; the first fresh home is claimed with ONI's own starting-duplicant
#             cards (-Crew cards: open, reroll, Back, open, Escape, open, rename a card, confirm) or with a crew the host
#             rolls (-Crew random); the printed duplicants must carry the card names, the renamed one included.
#  - -Server: the start world is offered with its worldgen crew and is taken over: no duplicant is printed.
# Both: Later and Escape close the list (Escape opens no pause menu), the pause menu's "Home World" reopens it; after the
# claim the picker closes, the camera moves to the home, a second claim is impossible; the client quits and joins again:
# the picker stays closed for a player with a home, and the menu shows that home.
# Screenshots of the picker land in D:\oni-test\client\harness\shot_*.png (copied to D:\oni-test\runs\<time>\ with both
# harness folders and Player.logs). Ends by quitting both and restoring mods.json.
param([int]$Seed = 424244, [string]$Colony = 'OTClaimUiTest', [int]$WorldGenTimeoutSec = 1800, [switch]$Server,
      [ValidateSet('cards', 'random')][string]$Crew = 'cards', [string]$StoryTraits = '', [int]$ShotWidth = 1024, [int]$ShotHeight = 576,
      [string[]]$AllowErrorPattern = @())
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
# -Recurse: a subfolder left in harness\ (older picker runs kept one) made Remove-Item fail and commands.txt survive.
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Recurse -Force -ErrorAction SilentlyContinue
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
function Wait-Picker([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) { Wait-Json $Instance "picker state $Name" "picker_$Name" $Until $TimeoutSec }
function Get-Home($Json, [int]$World) { return @($Json.homes | Where-Object { $_.world -eq $World }) | Select-Object -First 1 }
function Get-Row($Json, [int]$World) { return @($Json.rows | Where-Object { $_.world -eq $World }) | Select-Object -First 1 }
function Get-Dupes([string]$Instance, [string]$Name) {
    Invoke-Oni $Instance "dupes $Name" 30 | Out-Null
    $json = Get-OniJson $Instance "dupes_$Name"
    if ($null -eq $json) { return @() }
    return @($json)
}
function Get-WorldDupes($Dupes, [int]$World) { return @($Dupes | Where-Object { $null -ne $_ -and $_.world -eq $World }) }
function Show-Home($Entry) { if ($null -eq $Entry) { return 'missing' }; "w{0} {1} pod={2} dupes={3} discovered={4} owner={5}" -f $Entry.world, $Entry.worldName, $Entry.pod, $Entry.dupes, $Entry.discovered, $Entry.owner }
function Show-Row($Row) { if ($null -eq $Row) { return 'missing' }; "w{0} {1} {2}/{3} state={4} arrival={5} owner='{6}' dupes={7} enabled={8}" -f $Row.world, $Row.name, $Row.biome, $Row.difficulty, $Row.state, $Row.arrival, $Row.owner, $Row.dupes, $Row.button.enabled }
function Get-CardNames($Json) { if ($null -eq $Json -or $null -eq $Json.crew -or $null -eq $Json.crew.cards) { return @() }; return @($Json.crew.cards | ForEach-Object { $_.name }) }
function Join-Sorted($Items) { return ((@($Items) | Where-Object { $_ } | Sort-Object) -join ',') }
# Picker rows against the client's claims (the host's last snapshot): one row per home, same duplicants, and the state the
# owner implies (Yours / Taken / NoPod / Free).
function Compare-RowsWithClaims($Picker, $Claims) {
    $diffs = @()
    $rows = @($Picker.rows); $homes = @($Claims.homes)
    if ($rows.Count -ne $homes.Count) { $diffs += "rows=$($rows.Count) homes=$($homes.Count)" }
    foreach ($h in $homes) {
        $row = Get-Row $Picker ([int]$h.world)
        if ($null -eq $row) { $diffs += "w$($h.world) has no row"; continue }
        $expect = if ("$($h.owner)" -ne '') { if ($h.owner -eq $Claims.localKey) { 'Yours' } else { 'Taken' } } elseif (-not $h.pod) { 'NoPod' } else { 'Free' }
        if ($row.state -ne $expect) { $diffs += "w$($h.world) state=$($row.state) expected=$expect" }
        if ([int]$row.dupes -ne [int]$h.dupes) { $diffs += "w$($h.world) dupes row=$($row.dupes) claims=$($h.dupes)" }
        if ([bool]$row.start -ne [bool]$h.start) { $diffs += "w$($h.world) start row=$($row.start) claims=$($h.start)" }
    }
    return $diffs
}

"MODE seed=$Seed colony=$Colony server=$Server crew=$Crew stories='$StoryTraits'"
$aborted = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
# The game keeps a changed window size in Unity's prefs (HKCU, shared with the normal game): saved here, put back at the end.
& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save | Select-Object -First 1
Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { "removing old colony folder $($_.FullName)"; Remove-Item $_.FullName -Recurse -Force }
try {
    # --- 1. new universe on the host; who owns the start world -------------------------------------
    $hostEnv = @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony" }
    if ($StoryTraits -ne '') { $hostEnv['ONI_TOGETHER_STORY_TRAITS'] = $StoryTraits }
    Set-OniEnv host $hostEnv
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $t0 = Get-Date
    $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
    $autoLines = @(Get-OniResultLines host | Where-Object { $_ -match 'auto new' })
    $autoLines | ForEach-Object { "  $_" }
    if ($hosting -notmatch 'auto new: hosting') { throw "new universe failed after $([int]((Get-Date) - $t0).TotalSeconds) s: $hosting" }
    $settingsLine = @($autoLines | Where-Object { $_ -match 'auto new: settings' }) | Select-Object -Last 1
    $homeLine = @($autoLines | Where-Object { $_ -match 'auto new: host home' }) | Select-Object -Last 1
    Check 'settings report the dedicated flag' ($settingsLine -match ("dedicated=" + $Server.IsPresent)) $settingsLine
    if ($StoryTraits -eq '' -or $StoryTraits -eq 'none') { Check 'no story traits by default' ($settingsLine -match 'stories=0\[') $settingsLine }
    else { Check 'story traits from the setting' ($settingsLine -match 'stories=[1-9]\d*\[') $settingsLine }

    $h0 = Wait-Claims host 'h0' { param($j) $j.shared } 30
    "HOST CLAIMS " + $h0.Line
    $hostKey = $h0.Json.localKey
    $start = @($h0.Json.homes | Where-Object { $_.start }) | Select-Object -First 1
    Check 'six claimable homes' ($h0.Ok -and @($h0.Json.homes).Count -eq 6) ("homes={0}" -f @($h0.Json.homes).Count)
    Check 'start world keeps its worldgen crew' ($null -ne $start -and $start.dupes -ge 1) (Show-Home $start)
    if ($Server) {
        Check 'dedicated host leaves the start world free' ($null -ne $start -and $start.owner -eq '' -and $h0.Json.claimed -eq 0) ("{0} claimed={1}" -f (Show-Home $start), $h0.Json.claimed)
        Check 'flow reports no host home' ($homeLine -match 'host home none \(dedicated server\)') $homeLine
    } else {
        Check 'listen host owns the start world' ($null -ne $start -and $start.owner -eq $hostKey -and $h0.Json.claimed -eq 1) ("{0} claimed={1} hostKey={2}" -f (Show-Home $start), $h0.Json.claimed, $hostKey)
        Check 'flow reports the host home' ($homeLine -match 'host home w\d+ ClaimedExistingColony') $homeLine
    }

    # --- 2. client joins without the auto-claim switch; the picker opens by itself ------------------------
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $c = Wait-Status client 'client=InGame' 600
    "CLIENT READY after {0:N0}s: {1}" -f $c.Seconds, $c.Status
    if (-not $c.Ok) { throw 'client did not get into the game' }
    "RESOLUTION " + (Invoke-Oni client "resolution $ShotWidth $ShotHeight" 20)
    $p0 = Wait-Picker client 'p0' { param($j) $j.open -and $j.step -eq 'homes' } 60
    # A freshly deployed dev build makes the game report its mod updates in a confirm dialog after loading; it sits above
    # every other screen and would take the first Escape. Dismiss it the way a player does (its OK button).
    "DIALOGS " + (Invoke-Oni client 'dialogs close' 20)
    Start-Sleep -Seconds 1
    $res = Invoke-Oni client 'resolution' 20
    "RESOLUTION " + $res
    Check 'client window at the screenshot size' ($res -match "screen=${ShotWidth}x${ShotHeight}") $res
    # Story traits are part of the save: the client shows what the host generated.
    $hs = (Invoke-Oni host 'stories' 20) -replace '^.*=> ', ''
    $cs = (Invoke-Oni client 'stories' 20) -replace '^.*=> ', ''
    "STORIES host: $hs"
    "STORIES client: $cs"
    $wantStories = if ($StoryTraits -eq '' -or $StoryTraits -eq 'none') { '^stories=0 ' } else { '^stories=[1-9]\d* ' }
    $hList = if ($hs -match '^(stories=\d+ \[[^\]]*\])') { $Matches[1] } else { 'none' }
    $cList = if ($cs -match '^(stories=\d+ \[[^\]]*\])') { $Matches[1] } else { 'none' }
    Check 'story traits match on host and client' ($hList -eq $cList -and $hList -match $wantStories) ("host='{0}' client='{1}'" -f $hList, $cList)
    "PICKER " + $p0.Line
    Check 'picker opened by itself after joining' ($p0.Ok -and $p0.Json.autoOpened) ("open={0} step={1} phase={2} auto={3}" -f $p0.Json.open, $p0.Json.step, $p0.Json.phase, $p0.Json.autoOpened)
    if (-not $p0.Ok) { throw 'the picker did not open' }
    Invoke-Oni client 'picker shot homes' 20 | Out-Null
    $rows = @($p0.Json.rows)
    $rows | ForEach-Object { "  ROW " + (Show-Row $_) }
    $c0 = Wait-Claims client 'c0' { param($j) $j.phase -eq 'Choosing' } 10
    $rowDiffs = @(Compare-RowsWithClaims $p0.Json $c0.Json)
    Check 'picker rows match the claims' ($c0.Ok -and $rowDiffs.Count -eq 0) ($(if ($rowDiffs.Count -eq 0) { "homes=$(@($c0.Json.homes).Count) claimed=$($c0.Json.claimed)" } else { $rowDiffs -join '; ' }))
    Check 'picker lists six homes with biome and difficulty' ($rows.Count -eq 6 -and @($rows | Where-Object { $_.biome -eq 'Unknown' -or $_.difficulty -eq 'Unknown' }).Count -eq 0) ("rows={0}" -f $rows.Count)
    $startRow = @($rows | Where-Object { $_.start }) | Select-Object -First 1
    Check 'pause menu offers Home World' ($p0.Json.menu -eq $true) "menu=$($p0.Json.menu)"
    if ($Server) {
        Check 'start world offered with its worldgen crew' ($null -ne $startRow -and $startRow.state -eq 'Free' -and $startRow.arrival -eq 'TakeOverColony' -and $startRow.dupes -ge 1) (Show-Row $startRow)
    } else {
        Check 'start world shown as the host home' ($null -ne $startRow -and $startRow.state -eq 'Taken' -and $startRow.owner -ne '' -and -not $startRow.button.enabled) (Show-Row $startRow)
        $deny = Invoke-Oni client "picker select $($startRow.world)" 20
        Check 'host home cannot be selected' ($deny -match 'button disabled') $deny
    }

    # Later -> closed; the pause menu entry opens it again.
    $r = Invoke-Oni client 'picker later' 20
    Check 'Later closes the picker' ($r -match 'later: pressed' -and $r -match 'open=False') $r
    $r = Invoke-Oni client 'picker menu' 20
    Check 'pause menu entry opens the picker' ($r -match "menu: pressed '" -and $r -match 'open=True') $r
    $r = Invoke-Oni client 'picker esc' 20
    Check 'Escape closes the list and opens no pause menu' ($r -match 'consumed=True' -and $r -match 'pauseMenu=False' -and $r -match 'open=False') $r
    $r = Invoke-Oni client 'picker menu' 20
    Check 'pause menu entry opens it again' ($r -match "menu: pressed '" -and $r -match 'open=True') $r

    $hostDupesBefore = (Get-Dupes host 'h1pre').Count
    if ($Server) {
        # --- 3S. dedicated: take over the start world -----------------------------------------------------
        $target = [int]$startRow.world
        $r = Invoke-Oni client "picker select $target" 20
        $p1 = Wait-Picker client 'p1' { param($j) $j.selected -eq $target } 10
        Check 'start world selected: take over, no crew cards' ($p1.Ok -and $p1.Json.arrival -eq 'TakeOverColony' -and $p1.Json.buttons.claim.enabled -and $null -eq $p1.Json.buttons.crew) ("arrival={0} claim={1} crew={2}" -f $p1.Json.arrival, $p1.Json.buttons.claim.enabled, ($null -ne $p1.Json.buttons.crew))
        $r = Invoke-Oni client 'picker claim' 20
        "CLAIM $r"
    } else {
        # --- 3L. listen: first fresh home, ONI's cards or a random crew ---------------------------------------
        $target = [int]$p0.Json.selected
        $targetRow = Get-Row $p0.Json $target
        Check 'default selection is a fresh home' ($null -ne $targetRow -and -not $targetRow.start -and $targetRow.arrival -eq 'PrintCrew' -and $p0.Json.buttons.crew.enabled -and $p0.Json.buttons.claim.enabled) (Show-Row $targetRow)
        if ($Crew -eq 'cards') {
            $r = Invoke-Oni client 'picker crew' 20
            $k0 = Wait-Picker client 'k0' { param($j) $j.step -eq 'crew' -and (Get-CardNames $j | Where-Object { $_ }).Count -eq 3 } 20
            "CARDS " + ((Get-CardNames $k0.Json) -join ', ') + " panel=$($k0.Json.crew.panel) sizes=" + ((@($k0.Json.crew.cards) | ForEach-Object { $_.size }) -join ',') + " screen=$($k0.Json.crew.screen) fit=$($k0.Json.crew.fit)"
            Check 'crew cards open with three rolled duplicants' $k0.Ok ("step={0} cards={1} error='{2}'" -f $k0.Json.step, ((Get-CardNames $k0.Json) -join ','), $k0.Json.crew.error)
            if (-not $k0.Ok) { throw 'the crew cards did not open' }
            Invoke-Oni client 'picker shot crew' 20 | Out-Null
            $r = Invoke-Oni client 'picker reroll 0' 20
            "REROLL $r"
            Check 'reroll rolls card 0 again' ($r -match 'card 0: \S') $r
            $r = Invoke-Oni client 'picker back' 20
            Check 'Back returns to the home list' ($r -match 'back: pressed' -and $r -match 'step=homes') $r
            $r = Invoke-Oni client 'picker crew' 20
            $kE = Wait-Picker client 'kE' { param($j) $j.step -eq 'crew' -and (Get-CardNames $j | Where-Object { $_ }).Count -eq 3 } 20
            $r = Invoke-Oni client 'picker esc' 20
            Check 'Escape on the cards returns to the home list' ($kE.Ok -and $r -match 'consumed=True' -and $r -match 'step=homes' -and $r -match 'open=True' -and $r -match 'pauseMenu=False') $r
            $r = Invoke-Oni client 'picker crew' 20
            $k1 = Wait-Picker client 'k1' { param($j) $j.step -eq 'crew' -and (Get-CardNames $j | Where-Object { $_ }).Count -eq 3 } 20
            $newName = 'OT Renamed'
            $r = Invoke-Oni client "picker rename 1 $newName" 20
            "RENAME $r"
            $k2 = Wait-Picker client 'k2' { param($j) @(Get-CardNames $j)[1] -eq $newName } 10
            Check 'rename through the card name field' $k2.Ok ("cards={0}" -f ((Get-CardNames $k2.Json) -join ', '))
            $cardNames = @(Get-CardNames $k2.Json)
            "CARDS AGAIN " + ($cardNames -join ', ')
            $r = Invoke-Oni client 'picker confirm' 20
            "CONFIRM $r"
            Check 'confirm sends the claim with the cards' ($r -match 'confirm: pressed') $r
        } else {
            $cardNames = @()
            $r = Invoke-Oni client 'picker claim' 20
            "CLAIM $r"
            Check 'random-crew claim sent' ($r -match 'claim: pressed') $r
        }
    }

    # --- 4. result: home, camera, crew -------------------------------------------------------------------
    $c1 = Wait-Claims client 'c1' { param($j) $j.phase -eq 'HasHome' } 120
    $clientKey = $c1.Json.localKey
    Check 'client owns the chosen home' ($c1.Ok -and [int]$c1.Json.home -eq $target) ("phase={0} home={1} last={2} '{3}'" -f $c1.Json.phase, $c1.Json.home, $c1.Json.last, $c1.Json.lastMessage)
    $p2 = Wait-Picker client 'p2' { param($j) -not $j.open -and $j.activeWorld -eq $target } 20
    Check 'picker closed and camera on the home' $p2.Ok ("open={0} step={1} activeWorld={2} target={3}" -f $p2.Json.open, $p2.Json.step, $p2.Json.activeWorld, $target)
    Invoke-Oni client 'picker shot home' 20 | Out-Null

    $expectDupes = if ($Server) { [int]$start.dupes } else { 3 }
    $h1 = Wait-Claims host 'h1' { param($j) (Get-Home $j $target).owner -eq $clientKey -and (Get-Home $j $target).dupes -ge $expectDupes } 30
    $hh = Get-Home $h1.Json $target
    Check 'host records the client as owner' ($h1.Ok -and $null -ne $hh -and $hh.owner -eq $clientKey -and $hh.discovered) (Show-Home $hh)
    Start-Sleep -Seconds 3
    $hd = Get-Dupes host 'h1'; $cd = Get-Dupes client 'c1'
    $hw = Get-WorldDupes $hd $target; $cw = Get-WorldDupes $cd $target
    "DUPES host total={0} on w{1}: {2}" -f $hd.Count, $target, (($hw | ForEach-Object { "$($_.name)#$($_.netId)" }) -join ', ')
    "DUPES client total={0} on w{1}: {2}" -f $cd.Count, $target, (($cw | ForEach-Object { "$($_.name)#$($_.netId)" }) -join ', ')
    Check 'duplicants on the home' ($hw.Count -eq $expectDupes) "count=$($hw.Count) expected=$expectDupes"
    Check 'client sees the same duplicants' ((Join-Sorted ($hw | ForEach-Object { $_.netId })) -eq (Join-Sorted ($cw | ForEach-Object { $_.netId }))) ("host={0} client={1}" -f (Join-Sorted ($hw | ForEach-Object { $_.netId })), (Join-Sorted ($cw | ForEach-Object { $_.netId })))
    if ($Server) {
        Check 'taking over printed nobody' ($hd.Count -eq $hostDupesBefore) "before=$hostDupesBefore after=$($hd.Count)"
    } else {
        Check 'claim printed three duplicants' ($hd.Count -eq $hostDupesBefore + 3) "before=$hostDupesBefore after=$($hd.Count)"
        if ($Crew -eq 'cards') {
            Check 'printed duplicants carry the card names' ((Join-Sorted ($hw | ForEach-Object { $_.name })) -eq (Join-Sorted $cardNames)) ("printed={0} cards={1}" -f (Join-Sorted ($hw | ForEach-Object { $_.name })), (Join-Sorted $cardNames))
        }
    }
    Check 'total duplicants agree' ($hd.Count -eq $cd.Count) "host=$($hd.Count) client=$($cd.Count)"

    # --- 5. a second home is impossible --------------------------------------------------------------------
    $r = Invoke-Oni client 'picker open' 20
    $p3 = Wait-Picker client 'p3' { param($j) $j.open } 10
    $claimButton = $p3.Json.buttons.claim
    Check 'picker shows the home and allows no second claim' ($p3.Json.block -eq 'HasHome' -and [int]$p3.Json.home -eq $target -and ($null -eq $claimButton -or -not $claimButton.enabled)) ("block={0} home={1} status='{2}'" -f $p3.Json.block, $p3.Json.home, $p3.Json.status)
    $r = Invoke-Oni client 'picker claim' 20
    Check 'claim button stays disabled' ($r -match 'disabled|no such button') $r
    Invoke-Oni client 'picker shot hashome' 20 | Out-Null
    Start-Sleep -Seconds 1
    Invoke-Oni client 'picker close' 20 | Out-Null

    # --- 6. the client joins again: a player with a home gets no picker -------------------------------------
    Invoke-Oni client 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue).Count -gt 1) { Start-Sleep -Seconds 2 }
    Copy-Item "$script:OniRoot\client\harness" "$script:OniRoot\client\harness-session1" -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item "$script:OniRoot\client\Player.log" "$script:OniRoot\client\harness-session1\Player-session1.log" -Force -ErrorAction SilentlyContinue
    Clear-OniHarness client
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready for the rejoin' }
    $c2s = Wait-Status client 'client=InGame' 600
    "CLIENT REJOINED after {0:N0}s: {1}" -f $c2s.Seconds, $c2s.Status
    if (-not $c2s.Ok) { throw 'client did not rejoin' }
    $c2 = Wait-Claims client 'c2' { param($j) $j.phase -eq 'HasHome' } 60
    Start-Sleep -Seconds 8 # longer than the picker's automatic-opening delay
    "DIALOGS " + (Invoke-Oni client 'dialogs close' 20)
    $p4 = Wait-Picker client 'p4' { param($j) $true } 5
    Check 'rejoined player with a home gets no picker' ($c2.Ok -and [int]$c2.Json.home -eq $target -and -not $p4.Json.open -and -not $p4.Json.autoOpened) ("phase={0} home={1} open={2} autoOpened={3}" -f $c2.Json.phase, $c2.Json.home, $p4.Json.open, $p4.Json.autoOpened)
    $r = Invoke-Oni client 'picker menu' 20
    Check 'the menu still opens it, showing the home' ($r -match 'open=True' -and $r -match 'block=HasHome' -and $r -match "home=$target") $r
    $r = Invoke-Oni client 'picker esc' 20
    Check 'Escape closes it again' ($r -match 'consumed=True' -and $r -match 'open=False' -and $r -match 'pauseMenu=False') $r
}
catch {
    $aborted = $true
    Stop-OniTest $_.Exception.Message
}
finally {
    if (-not $aborted) {
        Invoke-Oni client 'quit' 15 | Out-Null
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    } else {
        $script:Failures++
    }
    Remove-Item "$script:OniRoot\host\env.txt", "$script:OniRoot\client\env.txt" -Force -ErrorAction SilentlyContinue
    $artifacts = if (Get-Command Save-OniArtifacts -ErrorAction SilentlyContinue) { Save-OniArtifacts } else { '' }
    $artifacts
    if (Test-Path "$script:OniRoot\client\harness-session1") {
        # The first session's harness folder (screenshots, picker JSON) and Player.log go into the run folder, never into
        # client\harness (a subfolder there broke the next run's Clear-OniHarness).
        $runDir = if ("$artifacts" -match '^ARTIFACTS (.+)$') { $Matches[1].Trim() } else { '' }
        if ($runDir -ne '' -and (Test-Path $runDir)) {
            Copy-Item "$script:OniRoot\client\harness-session1" "$runDir\client-session1" -Recurse -Force -ErrorAction SilentlyContinue
            Get-ChildItem "$script:OniRoot\client\harness-session1" -Filter 'shot_*.png' -ErrorAction SilentlyContinue | Copy-Item -Destination "$runDir\" -ErrorAction SilentlyContinue
        }
        Remove-Item "$script:OniRoot\client\harness-session1" -Recurse -Force -ErrorAction SilentlyContinue
    }
    & "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore | Select-Object -First 1
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
