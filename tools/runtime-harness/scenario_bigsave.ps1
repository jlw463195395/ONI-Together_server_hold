# Slice 4c (2026-12-19): real big save smoke with the native mirror on (synccfg nativemirror=1, the branch default).
# The save is a COPY of the live server's colony (copy-prodsave.ps1 put it under the test bed); the live server's own
# directory is never read by the game here. Steps:
#  1. host loads -Save (default: the bed copy zhidong.sav; -Server: dedicated mode like the live server), the client joins
#     (homeless: its home picker is closed); both unpaused;
#  2. netstats windows at 1x and 3x: frame time on both, the client's 0 s flush cost (simprobe), the mirror's counters
#     (framesFrozen, dropped calls, every completion handle honoured), queue depths;
#  3. the spot check (-SpotWorld / -SpotCell, default w4 1094,239: the owner's eternal-fresh kitchen): both look at it,
#     the game pauses, both dump the area (dumpc: elements, masses) and, when Slice 4b is in, "thermal" (building / item
#     temperatures, rot states) and "fields" (sunlight, radiation); host vacuum cells that are not vacuum on the client
#     must be 0; rot states must match; sunlight exposure must match; radiation compared when the save has any;
#  4. quit both, artifacts, no [ERROR] in either Player.log.
param([string]$Save = 'D:\oni-test\host\klei\OxygenNotIncluded\save_files\zhidong\zhidong.sav', [switch]$Server,
    [int]$ProbeSeconds = 40, [int]$SpotWorld = 4, [string]$SpotCell = '1094,239', [int]$SpotRadius = 12,
    [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"

$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Wait-Status([string]$Instance, [string]$Pattern, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $s = ''
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $s = Invoke-Oni $Instance 'status' 20
        if ($s -match $Pattern) { return $s }
        Start-Sleep -Milliseconds 500
    }
    return $s
}
function Get-Field([string]$Text, [string]$Name) { if ($Text -match "\b$Name=([^ \]]+)") { return $Matches[1] } return '' }
function Format-Frame($f) { if (-not $f -or [double]$f.mean -le 0) { return 'n/a' } return "fps=$([math]::Round(1000.0 / [double]$f.mean, 1)) p50=$($f.p50) p95=$($f.p95) max=$($f.max)" }
function Measure-Window([string]$Tag, [int]$Seconds) {
    foreach ($i in 'host', 'client') { Invoke-Oni $i 'netstats reset' 20 | Out-Null }
    Invoke-Oni client 'simprobe reset' 20 | Out-Null
    Invoke-Oni client 'simprobe on' 20 | Out-Null
    Start-Sleep -Seconds $Seconds
    foreach ($i in 'host', 'client') { Invoke-Oni $i "netstats $i$Tag" 30 | Out-Null }
    $h = Get-OniJson host "netstats_host$Tag"; $c = Get-OniJson client "netstats_client$Tag"
    $probe = Invoke-Oni client 'simprobe' 20
    Invoke-Oni client 'simprobe off' 20 | Out-Null
    $m = $c.nativeMirror; $f = $m.filter
    $rl = @($h.cellSync.clients)[0].reliableLatest
    "WINDOW $Tag :: host $(Format-Frame $h.frameMs) | client $(Format-Frame $c.frameMs)"
    "WINDOW $Tag mirror :: active=$($m.active) framesFrozen=$($m.framesFrozen) blockedTotal=$($f.blockedTotal) callbacks queued=$($f.callbacksQueued) delivered=$($f.callbacksDelivered) failed=$($f.callbacksFailed) pending=$($f.callbacksPending) errors=$($f.callbackErrors)"
    "WINDOW $Tag flush :: $probe"
    "WINDOW $Tag queues :: ch0P95=$($rl.ch0DepthP95) ch3P95=$($rl.ch3DepthP95) lossRate=$($rl.lossRate)"
    Check "$Tag client is a native mirror" ($m.active -eq $true -and [long]$m.framesFrozen -gt 0) "active=$($m.active) framesFrozen=$($m.framesFrozen)"
    $q = [long]$f.callbacksQueued; $done = [long]$f.callbacksDelivered + [long]$f.callbacksFailed + [long]$f.callbacksPending
    Check "$Tag every dropped call's completion handle honoured" ($q -eq $done -and [long]$f.callbackErrors -eq 0) "queued=$q delivered=$($f.callbacksDelivered) failed=$($f.callbacksFailed) pending=$($f.callbacksPending) errors=$($f.callbackErrors)"
    Check "$Tag ch0 / ch3 queue depth P95 <= 8" ($rl -and $rl.ch0DepthP95 -le 8 -and $rl.ch3DepthP95 -le 8) "ch0P95=$($rl.ch0DepthP95) ch3P95=$($rl.ch3DepthP95)"
    if ($c.thermalSync) { "WINDOW $Tag thermal client :: " + ($c.thermalSync | ConvertTo-Json -Compress -Depth 4) }
    if ($h.thermalSync) { "WINDOW $Tag thermal host :: " + ($h.thermalSync | ConvertTo-Json -Compress -Depth 4) }
}

"MODE save=$Save server=$Server probe=${ProbeSeconds}s spot=w$SpotWorld $SpotCell r=$SpotRadius"
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    if (-not (Test-Path $Save)) { throw "no save $Save" }
    if ($Save -like '*oni-dedicated*') { throw 'refusing to load a save from the live server directory (use the bed copy)' }
    $utf8 = New-Object Text.UTF8Encoding($false)
    [IO.File]::WriteAllLines("$script:OniRoot\host\env.txt", @("ONI_TOGETHER_AUTO=host|$Save|127.0.0.1|8090"), $utf8)
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 120)) { throw 'host harness not ready within 120 s (dev mod not loaded?)' }
    $s = Wait-Status host 'inSession=True.*inGame=True' 480
    if ($s -notmatch 'inGame=True') { throw 'host did not load the save and start the server' }
    Invoke-Oni host 'dialogs close' 20 | Out-Null
    [IO.File]::WriteAllLines("$script:OniRoot\client\env.txt", @('ONI_TOGETHER_AUTO=join|127.0.0.1|8090'), $utf8)
    Start-OniInstance client
    if (-not (Wait-OniReady client 120)) { throw 'client harness not ready within 120 s (dev mod not loaded?)' }
    $s = Wait-Status client 'client=InGame' 600
    if ($s -notmatch 'client=InGame') { throw 'client did not get into the game' }
    Invoke-Oni client 'dialogs close' 20 | Out-Null
    Invoke-Oni client 'picker esc' 20 | Out-Null
    "SYNCCFG host: " + (Invoke-Oni host 'synccfg' 20)
    "WORLDS host :: " + (Invoke-Oni host 'worlds' 20)
    $s = Invoke-Oni host 'status' 20
    if ($s -match '\bpaused=True') { Invoke-Oni host 'toggle' 20 | Out-Null }
    Invoke-Oni host 'speed 0' 20 | Out-Null
    foreach ($i in 'host', 'client') { Invoke-Oni $i "world $SpotWorld" 20 | Out-Null; Invoke-Oni $i "camera $SpotCell 14" 20 | Out-Null }
    Start-Sleep -Seconds 5

    Measure-Window '1x' $ProbeSeconds
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds 3
    Measure-Window '3x' $ProbeSeconds
    Invoke-Oni host 'speed 0' 20 | Out-Null

    # --- the spot check, paused (both sides hold still; the last packets land) ---
    Invoke-Oni host 'toggle' 20 | Out-Null
    [void](Wait-Status client '\bpaused=True' 20)
    Start-Sleep -Seconds 3
    $xy = $SpotCell -split ','; $sx = [int]$xy[0]; $sy = [int]$xy[1]
    $rect = "$($sx - $SpotRadius) $($sy - $SpotRadius) $($sx + $SpotRadius) $($sy + $SpotRadius)"
    foreach ($i in 'host', 'client') { Invoke-Oni $i "dumpc spot $SpotCell $SpotRadius" 30 | Out-Null }
    $hd = Get-OniJson host 'dump_spot'; $cd = Get-OniJson client 'dump_spot'
    if ($hd -and $cd) {
        $hc = @{}; foreach ($e in @($hd.cells)) { $hc[[int]$e.cell] = $e }
        $vacMiss = 0; $elMiss = 0; $n = 0; $vac = 0
        foreach ($e in @($cd.cells)) {
            $h = $hc[[int]$e.cell]; if (-not $h) { continue }
            $n++
            if ($h.el -eq 'Vacuum') { $vac++; if ($e.el -ne 'Vacuum') { $vacMiss++ } }
            if ($h.el -ne $e.el) { $elMiss++ }
        }
        "SPOT cells :: n=$n hostVacuum=$vac clientNotVacuum=$vacMiss elementMismatch=$elMiss"
        Check 'spot: host vacuum cells are vacuum on the client' ($n -gt 0 -and $vacMiss -eq 0) "hostVacuum=$vac clientNotVacuum=$vacMiss"
        Check 'spot: cell elements agree' ($n -gt 0 -and $elMiss -le [math]::Max(1, [int]($n * 0.001))) "elementMismatch=$elMiss of $n"
    } else { Check 'spot dumps on both' $false 'missing dump_spot json' }
    $hf = Invoke-Oni host "fields spot $rect" 30; $cf = Invoke-Oni client "fields spot $rect" 30
    "SPOT fields host :: $hf"
    "SPOT fields client :: $cf"
    $hs = if ($hf -match 'sun: (nonzero=\d+ sum=\d+ hash=[0-9A-F]+)') { $Matches[1] } else { '' }
    $cs = if ($cf -match 'sun: (nonzero=\d+ sum=\d+ hash=[0-9A-F]+)') { $Matches[1] } else { '' }
    Check 'spot: sunlight exposure agrees' ($hs -ne '' -and $hs -eq $cs) "host [$hs] client [$cs]"
    $hr = if ($hf -match 'rad: (nonzero=\d+ sum=-?\d+)') { $Matches[1] } else { '' }
    $cr = if ($cf -match 'rad: (nonzero=\d+ sum=-?\d+)') { $Matches[1] } else { '' }
    "SPOT radiation :: host [$hr] client [$cr]"
    $ht = Invoke-Oni host 'thermal spot' 30; $ct = Invoke-Oni client 'thermal spot' 30
    "SPOT thermal host :: $ht"
    "SPOT thermal client :: $ct"
    Invoke-Oni host 'toggle' 20 | Out-Null
    Start-Sleep -Seconds 5
}
catch {
    $aborted = $true
    "ABORT at line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"
    Stop-OniTest $_.Exception.Message
}
finally {
    if (-not $aborted) {
        Invoke-Oni client 'quit' 15 | Out-Null
        Start-Sleep -Seconds 3
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(90)
        while ((Get-Date) -lt $deadline -and @(Get-OniTestProcesses).Count -gt 0) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    else { $script:Failures++ }
    foreach ($i in 'host', 'client') { Remove-Item "$script:OniRoot\$i\env.txt" -Force -ErrorAction SilentlyContinue }
    $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-bigsave'
    New-Item -ItemType Directory -Force $run | Out-Null
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$instance-Player.log" -ErrorAction SilentlyContinue
    }
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
