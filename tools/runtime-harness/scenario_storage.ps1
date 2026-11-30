# Storage contents on 188 (StorageReconciler): warehouse save, host + client. Items go into storages both ways:
# debug spawn straight into storages on the host (`store`, born in storage: no packet announces them) and duplicant
# deliveries while the game runs at speed 3. Then pause, wait out the reconciliation window (digests keep coming while
# paused) and require per-entity divergence 0 and internal=0 (no stored item on one side only), plus the same items
# under the same NetIds in every storage the scenario filled.
param([int]$RunSeconds = 120, [int]$ReconcileSeconds = 90, [int]$Spawns = 6, [switch]$NoStorageReconcile, [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
$script:Failures = 0
function Get-Field([string]$Line, [string]$Name) { if ($Line -match "$Name=(\S+)") { return $Matches[1] }; return '' }
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Get-Storages([string]$Instance, [string]$Filter) {
    $r = Invoke-Oni $Instance "storages $Filter" 60
    $safe = ($Filter -replace '[^A-Za-z0-9-]', '_')
    $file = "$script:OniRoot\$Instance\harness\storages_$safe.txt"
    if (-not (Test-Path $file)) { return @{ Summary = $r; Lines = @() } }
    return @{ Summary = ($r -replace '^.*=> ', ''); Lines = @(Get-Content $file) }
}
# "STORAGE prefab#holder:index cell=N covered=True items=K :: Item#id 1kg 293K; ..." -> holder key and sorted "Item#id" list
function Get-Contents($Line) {
    if ($Line -notmatch '^STORAGE (\S+) cell=(\d+) covered=(\S+) items=(\d+) :: ?(.*)$') { return $null }
    $items = @($Matches[5] -split '; ' | Where-Object { $_ } | ForEach-Object { ($_ -split ' ')[0] } | Sort-Object)
    return @{ Key = $Matches[1]; Cell = [int]$Matches[2]; Covered = $Matches[3] -eq 'True'; Items = ($items -join ',') }
}

$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -Recurse -ErrorAction SilentlyContinue
try {
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $t0 = Get-Date; $deadline = $t0.AddSeconds(300); $s = ''
    while ((Get-Date) -lt $deadline) { Start-Sleep -Seconds 4; Assert-OniSingle; $s = Invoke-Oni host 'status' 20; if ($s -match 'inGame=True' -and $s -match 'inSession=True') { break } }
    "HOST READY after {0:N0}s: {1}" -f ((Get-Date) - $t0).TotalSeconds, $s
    if (-not ($s -match 'inGame=True' -and $s -match 'inSession=True')) { throw 'host did not load the save and start the server' }
    if ($NoStorageReconcile) { "RECON host " + (Invoke-Oni host 'recon storage off' 20) }

    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $t0 = Get-Date; $deadline = $t0.AddSeconds(300); $c = ''
    while ((Get-Date) -lt $deadline) { Start-Sleep -Seconds 4; Assert-OniSingle; $c = Invoke-Oni client 'status' 20; if ($c -match 'client=InGame') { break } }
    "CLIENT READY after {0:N0}s: {1}" -f ((Get-Date) - $t0).TotalSeconds, $c
    if (-not ($c -match 'client=InGame')) { throw 'client did not get into the game' }
    if ($NoStorageReconcile) { "RECON client " + (Invoke-Oni client 'recon storage off' 20) }
    Start-Sleep -Seconds 3
    $s = Invoke-Oni host 'status' 20
    $unpauses = 0
    while ($unpauses -lt 5 -and $s -match 'paused=True') { Invoke-Oni host 'unpause' 20 | Out-Null; $unpauses++; Start-Sleep -Milliseconds 700; $s = Invoke-Oni host 'status' 20 }

    # 1. Debug spawn into building storages on the host (bins first, then fabricators and buffers).
    $hostList = Get-Storages host 'all'
    "STORAGES host: " + $hostList.Summary
    $candidates = @($hostList.Lines | ForEach-Object { Get-Contents $_ } | Where-Object { $_ -and $_.Covered -and $_.Key -notmatch '^(Minion|.*Locator)' })
    $preferred = @($candidates | Where-Object { $_.Key -match '^(StorageLocker|RationBox|Refrigerator|RockCrusher|Kiln|MetalRefinery|Electrolyzer|FlushToilet|WaterPurifier|Desalinator|LiquidPump|GasPump)' })
    $targets = @(($preferred + $candidates) | Group-Object { $_.Key } | ForEach-Object { $_.Group[0] } | Select-Object -First $Spawns)
    Check 'host has reconciled storages to fill' ($targets.Count -gt 0) "covered=$($candidates.Count) chosen=$($targets.Count)"
    $filled = @()
    $items = @(@('Sand', 25), @('Water', 5), @('FieldRation', 1), @('Carbon', 40), @('Oxygen', 0.5), @('Algae', 12))
    for ($i = 0; $i -lt $targets.Count; $i++) {
        $t = $targets[$i]; $it = $items[$i % $items.Count]
        $index = [int](($t.Key -split ':')[-1])
        $r = Invoke-Oni host ("store {0} {1} {2} {3}" -f $t.Cell, $it[0], $it[1], $index) 20
        "STORE " + ($r -replace '^.*=> ', '')
        if ($r -match 'stored ') { $filled += $t }
    }
    Check 'debug spawn stored items on the host' ($filled.Count -gt 0) "filled=$($filled.Count)/$($targets.Count)"

    # 2. Duplicant deliveries (fabricators, construction sites, fridges, bins) at speed 3.
    Invoke-Oni host 'speed 3' 20 | Out-Null
    Start-Sleep -Seconds $RunSeconds
    Assert-OniSingle
    Get-Process OxygenNotIncluded | ForEach-Object { "  proc pid={0} cpu_s={1:N0} ws_mb={2:N0}" -f $_.Id, $_.CPU, ($_.WorkingSet64 / 1MB) }
    Invoke-Oni host 'pause' 20 | Out-Null

    # 3. Reconciliation window: the game is paused, digests and storage states still flow.
    $t0 = Get-Date
    while (((Get-Date) - $t0).TotalSeconds -lt $ReconcileSeconds) {
        Start-Sleep -Seconds 15
        "RECON client +{0:N0}s: {1}" -f ((Get-Date) - $t0).TotalSeconds, ((Invoke-Oni client 'recon' 20) -replace '^.*=> ', '')
    }
    $hr = (Invoke-Oni host 'recon' 20) -replace '^.*=> ', ''
    $cr = (Invoke-Oni client 'recon' 20) -replace '^.*=> ', ''
    "RECON host: $hr"
    "RECON client: $cr"
    if (-not $NoStorageReconcile) {
        Check 'host sent storage digests' ($hr -match 'storage=True/\S+ sd(\d+)/' -and [int]$Matches[1] -gt 0) $hr
        Check 'client checked storage digests and applied states' ($cr -match 'sd\d+/(\d+)-smm\d+-sreq\d+-sst\d+/(\d+)' -and [int]$Matches[1] -gt 0 -and [int]$Matches[2] -gt 0) $cr
        Check 'client applied every queued storage' ($cr -match 'queue0-') $cr
    }

    # 4. Per-entity diff of both sides.
    $hs = Invoke-Oni host 'status' 20; $cs = Invoke-Oni client 'status' 20
    "CLOCK host={0} client={1}" -f (Get-Field $hs 'time'), (Get-Field $cs 'time')
    "ENTITIES host: " + ((Invoke-Oni host 'entities h' 120) -replace '^.*=> ', '')
    "ENTITIES client: " + ((Invoke-Oni client 'entities c' 120) -replace '^.*=> ', '')
    $d = Invoke-Oni client "entdiff $script:OniRoot\host\harness\entities_h.json $script:OniRoot\client\harness\entities_c.json hc 150" 180
    $report = "$script:OniRoot\client\harness\entdiff_hc.txt"
    $lines = if (Test-Path $report) { @(Get-Content $report) } else { @("ENTDIFF missing: $d") }
    $lines | Select-Object -First 60
    $summary = $lines[0]
    $divergent = if ($summary -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    $internal = if ($summary -match 'internal=(\d+)') { [int]$Matches[1] } else { -1 }
    Check 'per-entity diff 0' ($divergent -eq 0) "divergent=$divergent"
    Check 'no stored item on one side only after the reconciliation window' ($internal -eq 0) "internal=$internal storedId=$(Get-Field $summary 'storedId') storedMass=$(Get-Field $summary 'storedMass') helpers=$(Get-Field $summary 'helpers')"

    # 5. The storages the scenario filled hold the same items under the same NetIds on both sides.
    foreach ($t in $filled) {
        $holder = (($t.Key -split '#')[1] -split ':')[0]
        $h = @((Get-Storages host $holder).Lines | ForEach-Object { Get-Contents $_ } | Where-Object { $_ -and $_.Key -eq $t.Key }) | Select-Object -First 1
        $k = @((Get-Storages client $holder).Lines | ForEach-Object { Get-Contents $_ } | Where-Object { $_ -and $_.Key -eq $t.Key }) | Select-Object -First 1
        $hi = if ($h) { $h.Items } else { 'missing' }; $ki = if ($k) { $k.Items } else { 'missing' }
        Check "same contents in $($t.Key)" ($null -ne $h -and $hi -eq $ki) "host=[$hi] client=[$ki]"
    }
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
