# Stage E feasibility test for Shared Universe presets (Standard Classic 16w, Large Moonlet 32w, Large Classic 32w).
# Launches host with ONI_TOGETHER_AUTO=new|<Seed>|127.0.0.1|8090|<Colony>|<ClusterId>, verifies:
#  1. Worldgen succeeds within <= 3 seed attempts (0 unexpected [ERROR] lines; retries on bad seeds counted).
#  2. Exact world count (16 or 32), claimable home count (6 or 12), and every home has a Printing Pod.
#  3. Records grid WxH, worldgen seconds, and host RAM WorkingSet64 / PrivateMemorySize64 in GB (checks <= $MaxHostRamGb).
#  4. Client joins and claims home B, runs 3x speed for $RunMinutes min, checks entdiff divergent=0 and 0 [ERROR].
param(
    [string]$ClusterId = 'clusters/OniTogetherSharedUniverseLarge',
    [int]$ExpectedWorlds = 32,
    [int]$ExpectedHomes = 12,
    [int]$Seed = 424244,
    [string]$Colony = 'OTScaleTest',
    [int]$RunMinutes = 2,
    [double]$MaxHostRamGb = 14.0,
    [int]$WorldGenTimeoutSec = 1800,
    [string[]]$AllowErrorPattern = @()
)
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
function Stop-Both {
    Invoke-Oni client 'quit' 15 | Out-Null
    Invoke-Oni host 'quit' 15 | Out-Null
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
    Stop-OniProcesses
}
function Get-InstanceMemGb([string]$Instance) {
    $p = Get-CimInstance Win32_Process -Filter "Name='OxygenNotIncluded.exe'" | Where-Object { $_.ExecutablePath -like "*\$Instance\*" } | Select-Object -First 1
    if ($null -eq $p) { return @{ WsGb = -1.0; PrivGb = -1.0 } }
    $proc = Get-Process -Id $p.ProcessId -ErrorAction SilentlyContinue
    if ($null -eq $proc) { return @{ WsGb = -1.0; PrivGb = -1.0 } }
    return @{ WsGb = [Math]::Round($proc.WorkingSet64 / 1GB, 2); PrivGb = [Math]::Round($proc.PrivateMemorySize64 / 1GB, 2) }
}

"MODE cluster=$ClusterId expectedWorlds=$ExpectedWorlds expectedHomes=$ExpectedHomes seed=$Seed runMinutes=$RunMinutes maxRamGb=$MaxHostRamGb"
$run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-scale'
New-Item -ItemType Directory -Force $run | Out-Null
$aborted = $false
$saveFiles = "$script:OniRoot\host\klei\OxygenNotIncluded\save_files"
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Clear-OniHarness host; Clear-OniHarness client
"SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode save) -join ' | ')
Get-ChildItem $saveFiles -Directory -Filter "$Colony*" -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item $_.FullName -Recurse -Force }
try {
    Set-OniEnv host @{ ONI_TOGETHER_AUTO = "new|$Seed|127.0.0.1|8090|$Colony|$ClusterId" }
    Start-OniInstance host
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s' }
    $t0 = Get-Date
    $hosting = Wait-OniResult host 'auto new: hosting|auto new FAILED' 0 $WorldGenTimeoutSec
    $genSec = [Math]::Round(((Get-Date) - $t0).TotalSeconds, 1)
    if ($hosting -notmatch 'auto new: hosting') { throw "worldgen failed after ${genSec}s: $hosting" }
    "HOST HOSTING after ${genSec}s :: $hosting"
    "DIALOGS host: " + ((Invoke-Oni host 'dialogs close' 20) -replace '^.*=> ', '')

    $seedLine = Invoke-Oni host 'seed' 20
    $actualSeed = if ($seedLine -match 'seed=(\d+)') { [int]$Matches[1] } else { $Seed }
    $gridStr = if ($seedLine -match 'grid=(\d+x\d+)') { $Matches[1] } else { '?' }
    $seedAttempts = ($actualSeed - $Seed) + 1
    Check 'worldgen succeeded within 3 seeds' ($seedAttempts -ge 1 -and $seedAttempts -le 3) "seed=$actualSeed (requested $Seed, attempts=$seedAttempts, time=${genSec}s, grid=$gridStr)"

    $wLine = Invoke-Oni host 'worlds w0' 30
    $wJson = Get-OniJson host 'worlds_w0'
    $cLine = Invoke-Oni host 'claims hc0' 30
    $cJson = Get-OniJson host 'claims_hc0'
    $worldCount = @($wJson.worlds).Count
    $homeCount = @($cJson.homes).Count
    $podCount = @($cJson.homes | Where-Object { $_.hasPod -eq $true }).Count
    Check 'world and home counts match preset' ($worldCount -eq $ExpectedWorlds -and $homeCount -eq $ExpectedHomes -and $podCount -eq $ExpectedHomes) "worlds=$worldCount/$ExpectedWorlds homes=$homeCount/$ExpectedHomes homesWithPod=$podCount/$ExpectedHomes grid=$gridStr"

    $hostMem0 = Get-InstanceMemGb 'host'
    "MEMORY host (post-worldgen): ws=$($hostMem0.WsGb) GB priv=$($hostMem0.PrivGb) GB"
    Check "host working set <= $MaxHostRamGb GB after worldgen" ($hostMem0.WsGb -gt 0 -and $hostMem0.WsGb -le $MaxHostRamGb) "ws=$($hostMem0.WsGb) GB priv=$($hostMem0.PrivGb) GB"

    # Client joins and claims a home
    Set-OniEnv client @{ ONI_TOGETHER_AUTO_CLAIM = 'first,random' }
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s' }
    $c0 = Wait-Status client 'client=InGame' 600
    "CLIENT IN GAME after {0:N0}s" -f $c0.Seconds
    if (-not $c0.Ok) { throw 'client did not enter game' }
    "DIALOGS client: " + ((Invoke-Oni client 'dialogs close' 20) -replace '^.*=> ', '')

    $deadline = (Get-Date).AddSeconds(180)
    $claimed = $false
    while ((Get-Date) -lt $deadline) {
        Invoke-Oni client 'claims c0' 20 | Out-Null
        $cj = Get-OniJson client 'claims_c0'
        if ($null -ne $cj -and $cj.phase -eq 'HasHome') { $claimed = $true; break }
        Start-Sleep -Seconds 2
    }
    Check 'client claimed a home in the preset universe' $claimed "home=$($cj.home) phase=$($cj.phase)"

    if ($RunMinutes -gt 0) {
        Invoke-Oni host 'speed 3' 20 | Out-Null
        Invoke-Oni host 'unpause' 20 | Out-Null
        $runSec = $RunMinutes * 60
        "RUNNING 3x for ${runSec}s..."
        Start-Sleep -Seconds $runSec
        Invoke-Oni host 'pause' 20 | Out-Null
        Start-Sleep -Seconds 3
    }

    $hostMem1 = Get-InstanceMemGb 'host'
    $clientMem1 = Get-InstanceMemGb 'client'
    "MEMORY after ${RunMinutes}m: host ws=$($hostMem1.WsGb) GB priv=$($hostMem1.PrivGb) GB | client ws=$($clientMem1.WsGb) GB priv=$($clientMem1.PrivGb) GB"
    Check "host working set <= $MaxHostRamGb GB after run" ($hostMem1.WsGb -gt 0 -and $hostMem1.WsGb -le $MaxHostRamGb) "hostWs=$($hostMem1.WsGb) GB clientWs=$($clientMem1.WsGb) GB"

    Invoke-Oni host 'entities scale_h' 60 | Out-Null
    Invoke-Oni client 'entities scale_c' 60 | Out-Null
    $diff = Invoke-Oni host "entdiff $script:OniRoot\host\harness\entities_scale_h.json $script:OniRoot\client\harness\entities_scale_c.json scale 150" 60
    "ENTDIFF $diff"
    $div = if ($diff -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 }
    Check 'per-entity diff 0 after 3x run' ($div -eq 0) $diff
}
catch {
    $aborted = $true
    Stop-OniTest $_.Exception.Message
}
finally {
    if ($aborted) { $script:Failures++ }
    else { Stop-Both; & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore }
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$instance-Player.log" -ErrorAction SilentlyContinue
    }
    Remove-Item "$script:OniRoot\host\env.txt", "$script:OniRoot\client\env.txt" -Force -ErrorAction SilentlyContinue
    "SCREEN " + ((& "$script:OniRoot\scripts\screen_prefs.ps1" -Mode restore) -join ' | ')
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
