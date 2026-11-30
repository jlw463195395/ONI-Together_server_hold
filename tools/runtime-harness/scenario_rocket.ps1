# Rocket sync slice 1 on 188 (host + client, LAN): rocket assembly and interior worlds created by the host only.
#  1. join; both sides list the same crafts (NetId, name, hex, status, modules with cell/NetId, interior world) and worlds
#  2. host: debug instant build of a launch pad, then engine + habitat (rocketbuild) -> the client has the same craft,
#     modules, NetIds and the same interior world (id, offset, size); the client created it from the host's announcement
#  3. client: rocketop add (a cargo bay between engine and habitat) -> request; the host places a construction site and
#     the client replays it (habitat moves up on both); client: rocketop remove of that site -> both back to two modules
#  4. host save, both quit, host reloads, client rejoins -> crafts and interiors still identical (saved craft NetIds)
#  5. host removes the habitat -> the interior world goes on both sides, no fallback deletion, no conflicts
# Every step compares rockets_<name>.json of both sides. Not run yet (written with slice 1; parse-checked only).
param([int]$World = -1, [string]$Engine = 'KeroseneEngineClusterSmall', [string]$Habitat = 'HabitatModuleSmall', [string]$Cargo = 'SolidCargoBaySmall', [switch]$SkipReload)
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
function Start-Pair([string]$Stage) {
    Remove-Item D:\oni-test\host\harness\*, D:\oni-test\client\harness\* -Force -ErrorAction SilentlyContinue
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw "$Stage host harness not ready within 90 s" }
    $r = Wait-Status host 'inSession=True.*inGame=True' 300
    if (-not $r.Ok) { throw "$Stage host did not load the save and start the server" }
    "$Stage HOST READY after {0:N0}s" -f $r.Seconds
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw "$Stage client harness not ready within 90 s" }
    $c = Wait-Status client 'client=InGame' 300
    if (-not $c.Ok) { throw "$Stage client did not get into the game" }
    "$Stage CLIENT READY after {0:N0}s" -f $c.Seconds
    Start-Sleep -Seconds 5   # the host's craft roster follows the client's Ready
}
# Quits both and keeps this phase's harness folders and Player.logs (the next Start-Pair clears the folders).
function Stop-Pair([string]$Phase) {
    Invoke-Oni client 'quit' 15 | Out-Null
    Invoke-Oni host 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
    Stop-OniProcesses
    foreach ($instance in 'host', 'client') {
        Copy-Item "D:\oni-test\$instance\harness" "$script:Run\$Phase-$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "D:\oni-test\$instance\Player.log" "$script:Run\$Phase-$instance-Player.log" -ErrorAction SilentlyContinue
    }
}
function Get-Rockets([string]$Name) {
    $hl = Invoke-Oni host "rockets h$Name" 30
    $cl = Invoke-Oni client "rockets c$Name" 30
    return @{ Host = (Get-OniJson host "rockets_h$Name"); Client = (Get-OniJson client "rockets_c$Name"); HostLine = $hl; ClientLine = $cl }
}
function Format-Craft($c) {
    $mods = @($c.modules | ForEach-Object { '{0}{1}@{2}#{3}' -f $_.prefab, $(if ($_.complete) { '' } else { '~' }), $_.cell, $_.netId }) -join ','
    return '{0}:{1}@{2}/{3}[{4}]w{5}@{6}/{7}' -f $c.netId, $c.name, $c.location, $c.status, $mods, $c.interior, $c.interiorOffset, $c.interiorSize
}
function Format-World($w) { return '{0}:{1}@{2}/{3}i{4}p{5}' -f $w.id, $w.name, $w.offset, $w.size, $w.interior, $w.parent }
# Same crafts (every field above) and same worlds on both sides.
function Compare-Rockets([string]$Stage, $R) {
    $hc = @($R.Host.crafts | ForEach-Object { Format-Craft $_ } | Sort-Object)
    $cc = @($R.Client.crafts | ForEach-Object { Format-Craft $_ } | Sort-Object)
    $craftDiff = @(Compare-Object $hc $cc | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" })
    Check "$Stage crafts identical" ($craftDiff.Count -eq 0) ("host={0} client={1} {2}" -f $hc.Count, $cc.Count, ($craftDiff -join ' '))
    $hw = @($R.Host.worlds | ForEach-Object { Format-World $_ } | Sort-Object)
    $cw = @($R.Client.worlds | ForEach-Object { Format-World $_ } | Sort-Object)
    $worldDiff = @(Compare-Object $hw $cw | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" })
    Check "$Stage worlds identical" ($worldDiff.Count -eq 0) ("host={0} client={1} {2}" -f $hw.Count, $cw.Count, ($worldDiff -join ' '))
    Check "$Stage client check clean" ($R.Client.check -match 'missing=0 differing=0 extra=0') $R.Client.check
    Check "$Stage no interior conflicts" (($R.ClientLine -match 'conflicts=0 ') -and ($R.ClientLine -match 'mismatched=0 ') -and ($R.ClientLine -match 'doorGuards=0')) ((Get-Field $R.ClientLine 'conflicts') + ' ' + (Get-Field $R.ClientLine 'mismatched') + ' ' + (Get-Field $R.ClientLine 'doorGuards'))
}
function Find-Craft($Json, [int]$NetId) { return @($Json.crafts | Where-Object { $_.netId -eq $NetId }) | Select-Object -First 1 }

"MODE world=$World engine=$Engine habitat=$Habitat cargo=$Cargo reload=$(-not $SkipReload)"
$aborted = $false
Clear-OniTest
# The host writes its running game back to warehouse.sav at every join; the scenario puts the original back.
$script:Run = 'D:\oni-test\runs\' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-rocket'
New-Item -ItemType Directory -Force $script:Run | Out-Null
$saveFile = 'D:\oni-test\host\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav'
Copy-Item $saveFile "$script:Run\warehouse.sav.before"
try {
    Start-Pair 'JOIN'
    Invoke-Oni host 'pause' 20 | Out-Null
    Compare-Rockets 'save' (Get-Rockets '0')

    # 2. host: pad + engine + habitat, debug instant build
    $find = Invoke-Oni host $(if ($World -ge 0) { "rocketbuild findpad $World" } else { 'rocketbuild findpad' }) 60
    $padCell = Get-Field $find 'padcell'
    if (-not $padCell) { throw "no launch pad location: $find" }
    $pad = Invoke-Oni host "rocketbuild pad $padCell" 30
    Check 'host built a launch pad' ($pad -match '^pad=') $pad
    Start-Sleep -Seconds 2
    $built = Invoke-Oni host "rocketbuild cell:$padCell $Engine $Habitat" 30
    Check 'host built engine + habitat' ($built -match '^built craft=') $built
    $craft = [int](Get-Field $built 'craft')
    Start-Sleep -Seconds 4
    $r = Get-Rockets '1'
    Compare-Rockets 'built' $r
    $hostCraft = Find-Craft $r.Host $craft
    $clientCraft = Find-Craft $r.Client $craft
    Check 'craft has an interior on the host' ($null -ne $hostCraft -and $hostCraft.interior -ge 0) (Format-Craft $hostCraft)
    Check 'client has the craft under the host NetId' ($null -ne $clientCraft) "craft=$craft"
    # created=A+B: A after a wait for the announcement, B inside the door's own spawn (announcement first)
    $created = (Get-Field $r.ClientLine 'created') -split '\+' | Where-Object { $_ -match '^\d+$' } | ForEach-Object { [int]$_ } | Measure-Object -Sum
    Check 'client created the host interior (not its own)' ($created.Sum -ge 1) ('created=' + (Get-Field $r.ClientLine 'created') + ' deferred=' + (Get-Field $r.ClientLine 'deferred'))

    # 3. client request: a cargo bay above the engine (a site), then remove it again
    $add = Invoke-Oni client "rocketop add craft:${craft}:bottom $Cargo" 30
    Check 'client add is a request' ($add -match '^requested') $add
    Start-Sleep -Seconds 4
    $r = Get-Rockets '2'
    Compare-Rockets 'site added' $r
    $hostCraft = Find-Craft $r.Host $craft
    Check 'host placed the cargo site between engine and habitat' ($null -ne $hostCraft -and @($hostCraft.modules).Count -eq 3 -and -not $hostCraft.modules[1].complete) (Format-Craft $hostCraft)
    Check 'client request answered (not refused)' ((Get-Field $r.ClientLine 'refused') -match '/0$') ('refused=' + (Get-Field $r.ClientLine 'refused'))
    $remove = Invoke-Oni client "rocketop remove craft:${craft}:1" 30
    Check 'client remove is a request' ($remove -match '^requested') $remove
    Start-Sleep -Seconds 4
    $r = Get-Rockets '3'
    Compare-Rockets 'site removed' $r
    $hostCraft = Find-Craft $r.Host $craft
    Check 'back to engine + habitat' ($null -ne $hostCraft -and @($hostCraft.modules).Count -eq 2) (Format-Craft $hostCraft)

    # 4. save, both quit, host reloads, client rejoins
    if (-not $SkipReload) {
        $save = Invoke-Oni host 'save' 60
        Check 'host saved' ($save -match '^saved') $save
        Stop-Pair 'built'
        Start-Pair 'RELOAD'
        Invoke-Oni host 'pause' 20 | Out-Null
        $r = Get-Rockets '4'
        Compare-Rockets 'reloaded' $r
        Check 'craft kept its NetId across the reload' ($null -ne (Find-Craft $r.Host $craft)) "craft=$craft"
    }

    # 5. host removes the habitat: the interior world goes on both sides
    $before = @($r.Host.worlds).Count
    $gone = Invoke-Oni host "rocketop remove craft:${craft}:top" 30
    Check 'host removed the habitat' ($gone -match '^done') $gone
    Start-Sleep -Seconds 5
    $r = Get-Rockets '5'
    Compare-Rockets 'habitat removed' $r
    Check 'interior world gone' (@($r.Host.worlds).Count -eq ($before - 1)) ("worlds before={0} after={1}" -f $before, @($r.Host.worlds).Count)
    Check 'no fallback deletion on the client' ($r.ClientLine -match 'destroyFallbacks=0 ') ('destroyFallbacks=' + (Get-Field $r.ClientLine 'destroyFallbacks'))
}
catch {
    $aborted = $true
    Stop-OniTest $_.Exception.Message
}
finally {
    if ($aborted) {
        $script:Failures++
    } else {
        Stop-Pair 'final'
        & D:\oni-test\scripts\oni_mods.ps1 -Mode restore
    }
    Copy-Item $saveFile "$script:Run\warehouse.sav.after" -ErrorAction SilentlyContinue
    Copy-Item "$script:Run\warehouse.sav.before" $saveFile -Force
    "save restored identical=" + ((Get-FileHash $saveFile).Hash -eq (Get-FileHash "$script:Run\warehouse.sav.before").Hash) + " artifacts=$script:Run"
    "RESULT failures=$script:Failures aborted=$aborted"
}
