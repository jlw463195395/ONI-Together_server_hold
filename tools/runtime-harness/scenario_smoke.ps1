# Host + client smoke on 188: join, run 45 s at 3x, pause, settle, compare clocks and entity census, quit, restore mods.json.
param([int]$RunSeconds = 45, [switch]$NoReconcile, [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
function Get-Field([string]$Line, [string]$Name) { if ($Line -match "$Name=(\S+)") { return $Matches[1] }; return '' }
$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}

$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $t0 = Get-Date
    $deadline = $t0.AddSeconds(300); $s = ''
    while ((Get-Date) -lt $deadline) { Start-Sleep -Seconds 4; Assert-OniSingle; $s = Invoke-Oni host 'status' 20; if ($s -match 'inGame=True' -and $s -match 'inSession=True') { break } }
    "HOST READY after {0:N0}s: {1}" -f ((Get-Date) - $t0).TotalSeconds, $s
    if (-not ($s -match 'inGame=True' -and $s -match 'inSession=True')) { throw 'host did not load the save and start the server' }
    if ($NoReconcile) { "RECON " + (Invoke-Oni host 'recon off' 20) }

    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $t0 = Get-Date
    $deadline = $t0.AddSeconds(300); $c = ''
    while ((Get-Date) -lt $deadline) { Start-Sleep -Seconds 4; Assert-OniSingle; $c = Invoke-Oni client 'status' 20; if ($c -match 'client=InGame') { break } }
    "CLIENT READY after {0:N0}s: {1}" -f ((Get-Date) - $t0).TotalSeconds, $c
    if (-not ($c -match 'client=InGame')) { throw 'client did not get into the game' }

    # The host gives its own pause back once the client is ready; count raw unpauses still needed after that.
    Start-Sleep -Seconds 3
    $s = Invoke-Oni host 'status' 20
    "HOST AFTER JOIN: $s"
    $unpauses = 0
    while ($unpauses -lt 5 -and $s -match 'paused=True') {
        Invoke-Oni host 'unpause' 20 | Out-Null; $unpauses++
        Start-Sleep -Milliseconds 700
        $s = Invoke-Oni host 'status' 20
    }
    "UNPAUSE commands needed: $unpauses"
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds $RunSeconds
    Assert-OniSingle
    Get-Process OxygenNotIncluded | ForEach-Object { "  proc pid={0} cpu_s={1:N0} ws_mb={2:N0}" -f $_.Id, $_.CPU, ($_.WorkingSet64 / 1MB) }
    Invoke-Oni host 'pause' 20 | Out-Null
    Start-Sleep -Seconds 8
    $hs = Invoke-Oni host 'status' 20
    $cs = Invoke-Oni client 'status' 20
    "CLOCK host={0} client={1} paused host={2} client={3}" -f (Get-Field $hs 'time'), (Get-Field $cs 'time'), (Get-Field $hs 'paused'), (Get-Field $cs 'paused')

    Invoke-Oni host 'census h' 30 | Out-Null
    Invoke-Oni client 'census c' 30 | Out-Null
    $h = Get-OniJson host 'census_h'; $k = Get-OniJson client 'census_c'
    "CENSUS ids host=$($h.ids) client=$($k.ids)"
    $names = @($h.prefabs.PSObject.Properties.Name) + @($k.prefabs.PSObject.Properties.Name) | Sort-Object -Unique
    foreach ($n in $names) {
        $hv = 0; $kv = 0
        if ($h.prefabs.$n) { $hv = $h.prefabs.$n[0] }
        if ($k.prefabs.$n) { $kv = $k.prefabs.$n[0] }
        if ($hv -ne $kv) { "  DIFF {0} host={1} client={2}" -f $n, $hv, $kv }
    }

    "RECON host: " + ((Invoke-Oni host 'recon' 20) -replace '^.*=> ', '')
    "RECON client: " + ((Invoke-Oni client 'recon' 20) -replace '^.*=> ', '')
    # Per-object diff of every live networked object, with the entity journals of both sides.
    $he = Invoke-Oni host 'entities h' 120
    $ce = Invoke-Oni client 'entities c' 120
    "ENTITIES host: " + ($he -replace '^.*=> ', '')
    "ENTITIES client: " + ($ce -replace '^.*=> ', '')
    $d = Invoke-Oni client "entdiff $script:OniRoot\host\harness\entities_h.json $script:OniRoot\client\harness\entities_c.json hc 150" 180
    $report = "$script:OniRoot\client\harness\entdiff_hc.txt"
    if (Test-Path $report) { Get-Content $report } else { "ENTDIFF missing: $d" }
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
    }
    Save-OniArtifacts
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
