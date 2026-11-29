# Dot-source me. File-based control of the TestHarness in D:\oni-test\<instance>\harness.
$script:OniRoot = 'D:\oni-test'

function Get-OniResultLines([string]$Instance) {
    $path = "$script:OniRoot\$Instance\harness\results.txt"
    if (-not (Test-Path $path)) { return @() }
    $stream = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
    try { $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8); $text = $reader.ReadToEnd() } finally { $stream.Dispose() }
    return @($text -split "`n" | Where-Object { $_.Trim() -ne '' })
}

function Wait-OniResult([string]$Instance, [string]$Pattern, [int]$After = 0, [int]$TimeoutSec = 60) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $lines = Get-OniResultLines $Instance
        for ($i = $After; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match $Pattern) { return $lines[$i] }
        }
        Start-Sleep -Milliseconds 400
    }
    return "TIMEOUT waiting for /$Pattern/ on $Instance"
}

function Invoke-Oni([string]$Instance, [string]$Command, [int]$TimeoutSec = 30) {
    $before = (Get-OniResultLines $Instance).Count
    $path = "$script:OniRoot\$Instance\harness\commands.txt"
    [IO.File]::AppendAllText($path, $Command + "`n", (New-Object Text.UTF8Encoding($false)))
    $escaped = [regex]::Escape($Command)
    return Wait-OniResult $Instance "\] $escaped =>" $before $TimeoutSec
}

# Fail fast: true once the harness of $Instance has started (its mod loaded), false after $TimeoutSec.
function Wait-OniReady([string]$Instance, [int]$TimeoutSec = 90) {
    $line = Wait-OniResult $Instance 'harness ready' 0 $TimeoutSec
    Assert-OniSingle
    return -not ($line -like 'TIMEOUT*')
}

# Abort a scenario: show why and the Player.log tails, kill every instance, restore mods.json.
function Stop-OniTest([string]$Why) {
    "ABORT: $Why"
    foreach ($instance in 'host', 'client') {
        $log = "$script:OniRoot\$instance\Player.log"
        if (Test-Path $log) {
            "--- $instance Player.log tail ---"
            Get-Content $log -Tail 25 | ForEach-Object { $_.Substring(0, [Math]::Min(300, $_.Length)) }
        }
    }
    Stop-OniProcesses
    & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
}

# Kill pending Restarter.exe first: once its game exits it starts a new instance with the same harness settings.
function Stop-OniProcesses {
    foreach ($name in 'Restarter', 'OxygenNotIncluded') {
        Get-Process $name -ErrorAction SilentlyContinue | ForEach-Object { "force stopping $name pid=$($_.Id)"; Stop-Process -Id $_.Id -Force }
    }
}

# Start of every scenario: leftover instances, pending Restarters and other scenario scripts
# (a script whose SSH session dropped keeps running and writes into the next run's commands.txt).
function Clear-OniTest {
    Stop-OniProcesses
    Get-CimInstance Win32_Process -Filter "Name = 'powershell.exe'" |
        Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -match 'scenario_\w+\.ps1' } |
        ForEach-Object { "stopping stray scenario pid=$($_.ProcessId)"; Stop-Process -Id $_.ProcessId -Force }
}

# Enable only the dev mod right before each launch (the other instance's boot may have rewritten
# mods.json), then start exactly one instance in the desktop session.
function Start-OniInstance([string]$Instance, [switch]$Server) {
    & "$script:OniRoot\scripts\oni_mods.ps1" -Mode enable | Select-String 'mod_load_in_progress|ONI_Together_dev'
    if ($Server) { & "$script:OniRoot\scripts\oni_task.ps1" -Instance $Instance -Server }
    else { & "$script:OniRoot\scripts\oni_task.ps1" -Instance $Instance }
}

# Throws when two game processes share an exe path: something restarted an instance.
function Assert-OniSingle {
    $groups = @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Group-Object Path | Where-Object { $_.Count -gt 1 })
    if ($groups.Count -gt 0) {
        throw ("second instance of {0}: pids {1}" -f $groups[0].Name, (($groups[0].Group | ForEach-Object { $_.Id }) -join ','))
    }
}

# Copies both harness folders and Player.logs to D:\oni-test\runs\<time> (after the instances quit).
function Save-OniArtifacts {
    $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss')
    New-Item -ItemType Directory -Force $run | Out-Null
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$instance-Player.log" -ErrorAction SilentlyContinue
    }
    "ARTIFACTS $run"
}

# The harness writes UTF-8 without a BOM; Windows PowerShell 5.1's Get-Content would read the ANSI code page and turn
# Chinese world or duplicant names into invalid JSON.
function Get-OniJson([string]$Instance, [string]$Name) {
    $path = "$script:OniRoot\$Instance\harness\$Name.json"
    if (Test-Path $path) { return [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8) | ConvertFrom-Json }
    return $null
}
