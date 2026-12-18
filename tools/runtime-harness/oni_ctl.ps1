# Dot-source me. File-based control of the TestHarness in <root>\<instance>\harness (root: D:\oni-test on 188).
# Test root: $env:ONI_TEST_ROOT, else the folder above this scripts folder (<root>\scripts), else D:\oni-test (188).
$script:OniRoot = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'D:\oni-test' }
# Instances of the scenario: Stop-OniTest prints their Player.log tails, Save-OniArtifacts copies them, Start-OniLogWatch
# watches them. Two by default (host, client); a scenario with more clients calls Set-OniInstances before
# Start-OniLogWatch. Extra instance folders (client2, client3, ...) come from setup_188.ps1 -Instance.
$script:OniInstances = @('host', 'client')

# $Instances: names or comma-separated lists ('host', 'client,client2'); every one needs its folder on this machine.
function Set-OniInstances([string[]]$Instances) {
    $list = @($Instances | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' } | Select-Object -Unique)
    foreach ($instance in $list) {
        if ($instance -notmatch '^(host|client\d*)$') { throw "instance '$instance': expected host, client or clientN" }
        if (-not (Test-Path "$script:OniRoot\$instance\OxygenNotIncluded.exe")) { throw "no instance folder $script:OniRoot\$instance (setup_188.ps1 -Instance $instance)" }
    }
    $script:OniInstances = $list
}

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
        $lines = @(Get-OniResultLines $Instance)
        for ($i = $After; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match $Pattern) { return $lines[$i] }
        }
        Start-Sleep -Milliseconds 400
    }
    return "TIMEOUT waiting for /$Pattern/ on $Instance"
}

function Invoke-Oni([string]$Instance, [string]$Command, [int]$TimeoutSec = 30) {
    $before = @(Get-OniResultLines $Instance).Count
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
    foreach ($instance in $script:OniInstances) {
        $log = "$script:OniRoot\$instance\Player.log"
        if (Test-Path $log) {
            "--- $instance Player.log tail ---"
            Get-Content $log -Tail 25 | ForEach-Object { $_.Substring(0, [Math]::Min(300, $_.Length)) }
        }
    }
    Stop-OniProcesses
    & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
}

# Test-root processes only, fail-closed: never by name alone. 188 also runs the live dedicated server (OniMoono.exe under
# D:\oni-dedicated) and the owner's PC its own game, so a Restarter / OxygenNotIncluded / OniMoono process counts only when
# its exe lives under <root>\ or its command line names <root>\ (a Moono client's --game "<root>\client"), and never when
# either mentions oni-dedicated. A process whose path and command line cannot be read (another session, access denied)
# is skipped, as is everything when the root is a bare drive.
function Get-OniTestProcesses {
    $root = $script:OniRoot.TrimEnd('\') + '\'
    if ($root.Length -le 3) { Write-Warning "test root '$($script:OniRoot)' is a drive root: no process counts as a test process"; return }
    Get-CimInstance Win32_Process -Filter "Name = 'Restarter.exe' OR Name = 'OxygenNotIncluded.exe' OR Name = 'OniMoono.exe'" |
        Where-Object {
            $exe = [string]$_.ExecutablePath; $cmd = [string]$_.CommandLine
            if (-not $exe -and -not $cmd) { return $false }
            if ($exe.IndexOf('oni-dedicated', [StringComparison]::OrdinalIgnoreCase) -ge 0 -or
                $cmd.IndexOf('oni-dedicated', [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $false }
            $exe.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -or $cmd.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0
        }
}

# Kill pending Restarter.exe first: once its game exits it starts a new instance with the same harness settings.
function Stop-OniProcesses {
    $all = @(Get-OniTestProcesses)
    foreach ($p in @($all | Where-Object { $_.Name -eq 'Restarter.exe' }) + @($all | Where-Object { $_.Name -ne 'Restarter.exe' })) {
        "force stopping $($p.Name) pid=$($p.ProcessId) path=$($p.ExecutablePath)"
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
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
    Step-OniLogLaunch $Instance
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

# Copies the instances' harness folders and Player.logs to <root>\runs\<time> (after the instances quit).
function Save-OniArtifacts {
    $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss')
    New-Item -ItemType Directory -Force $run | Out-Null
    foreach ($instance in $script:OniInstances) {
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

# --- Player.log [ERROR] check (every scenario) ---------------------------------------------------------------------
# ONI shows any logged error as a crash screen, so a scenario fails when the Player.log of any instance gains a line
# with the literal, case-sensitive token [ERROR] while it runs. Start-OniLogWatch (right after Clear-OniTest and
# Set-OniInstances) skips what the logs already hold; Start-OniInstance reads the rest of the instance's log before every
# launch, because the new process rewrites Player.log (a Player-prev.log that changed since the last look is read too, in
# case Unity rotated the log); Update-OniLogWatch can be called at any time (scenario_soak.ps1 does, to stop early);
# Assert-OniLogClean (finally block, after the instances quit) reads the rest, prints the first 10 lines per
# instance and records one Check per instance through the scenario's own Check. $AllowErrorPattern: regexes (-match)
# for known benign [ERROR] lines, counted as allowed=N instead of failing; default none.
$script:OniLogWatch = $null

function Get-OniFileStamp([string]$Path) {
    $item = Get-Item -LiteralPath $Path -ErrorAction SilentlyContinue
    if ($null -eq $item) { return '' }
    return '{0}|{1}' -f $item.Length, $item.LastWriteTimeUtc.Ticks
}

function Start-OniLogWatch([string[]]$AllowErrorPattern = @()) {
    # Clear-OniTest has just killed leftovers: let them die before the starting offsets are taken.
    $left = @(Get-OniTestProcesses | ForEach-Object { [int]$_.ProcessId })
    if ($left.Count -gt 0) { Wait-Process -Id $left -Timeout 15 -ErrorAction SilentlyContinue }
    $script:OniLogWatch = @{ Allow = @($AllowErrorPattern | Where-Object { $_ -ne $null -and $_ -ne '' }); Instances = (New-Object Collections.ArrayList) }
    foreach ($instance in $script:OniInstances) { Add-OniLogWatchEntry $instance }
    $allow = if ($script:OniLogWatch.Allow.Count -gt 0) { $script:OniLogWatch.Allow -join ' ; ' } else { 'none' }
    $which = if ($script:OniInstances.Count -eq 2) { 'both Player.logs' } else { '{0} Player.logs ({1})' -f $script:OniInstances.Count, ($script:OniInstances -join ',') }
    "LOGCHECK watching $which for [ERROR]; allowed patterns: $allow"
}

# Starts watching $Instance's Player.log from its current end (Start-OniLogWatch; Step-OniLogLaunch for an instance the
# scenario did not list).
function Add-OniLogWatchEntry([string]$Instance) {
    $log = "$script:OniRoot\$Instance\Player.log"
    $item = Get-Item -LiteralPath $log -ErrorAction SilentlyContinue
    $script:OniLogWatch[$Instance] = @{
        Offset = [long]$(if ($item) { $item.Length } else { 0 }); Stamp = (Get-OniFileStamp $log); Relaunched = $false
        Prev = (Get-OniFileStamp "$script:OniRoot\$Instance\Player-prev.log"); Launches = 0; Errors = 0; Allowed = 0
        Lines = (New-Object Collections.ArrayList); Problems = (New-Object Collections.ArrayList)
    }
    [void]$script:OniLogWatch.Instances.Add($Instance)
}

# Records the [ERROR] lines of $Text (complete lines) for $Instance.
function Add-OniLogErrors([string]$Instance, [string]$Text) {
    if ($Text.IndexOf('[ERROR]', [StringComparison]::Ordinal) -lt 0) { return }
    $w = $script:OniLogWatch[$Instance]
    foreach ($match in [regex]::Matches($Text, '[^\r\n]*\[ERROR\][^\r\n]*')) {
        $line = $match.Value.Trim()
        $allowed = $false
        foreach ($pattern in $script:OniLogWatch.Allow) { if ($line -match $pattern) { $allowed = $true; break } }
        if ($allowed) { $w.Allowed++; continue }
        $w.Errors++
        if ($w.Lines.Count -lt 10) { [void]$w.Lines.Add(('launch {0}: {1}' -f $w.Launches, $line.Substring(0, [Math]::Min(300, $line.Length)))) }
    }
}

# Scans $Path from byte $From (start over if the file got shorter) in 1M-char blocks; returns the end offset.
function Read-OniLogErrors([string]$Instance, [string]$Path, [long]$From) {
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        if ($From -gt $stream.Length) { $From = 0 }
        [void]$stream.Seek($From, 'Begin')
        $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8, $false, 65536)
        $buffer = New-Object char[] 1048576
        $carry = ''
        do {
            $read = $reader.Read($buffer, 0, $buffer.Length)
            $text = $carry
            if ($read -gt 0) { $text += [string]::new($buffer, 0, $read); $cut = $text.LastIndexOf([char]10) } else { $cut = $text.Length - 1 }
            $carry = $text.Substring($cut + 1)
            if ($cut -ge 0) { Add-OniLogErrors $Instance $text.Substring(0, $cut + 1) }
        } while ($read -gt 0)
        return $stream.Position
    } finally { $stream.Dispose() }
}

# Reads what $Instance's Player.log gained since the last scan; prints a line when it holds new [ERROR] lines.
function Update-OniLogWatch([string]$Instance) {
    if ($null -eq $script:OniLogWatch) { return }
    $w = $script:OniLogWatch[$Instance]
    if ($null -eq $w) { return }
    $log = "$script:OniRoot\$Instance\Player.log"
    $prev = "$script:OniRoot\$Instance\Player-prev.log"
    $before = $w.Errors
    try {
        $prevStamp = Get-OniFileStamp $prev
        if ($prevStamp -ne '' -and $prevStamp -ne $w.Prev) {
            # Unity moved the log being read to Player-prev.log: finish it there, then read the new Player.log from 0.
            [void](Read-OniLogErrors $Instance $prev $w.Offset)
            $w.Prev = Get-OniFileStamp $prev
            $w.Offset = [long]0; $w.Relaunched = $false
        }
        $stamp = Get-OniFileStamp $log
        if ($stamp -ne '') {
            # A launch since the last scan rewrote the file: its new content starts at 0.
            if ($w.Relaunched -and $stamp -ne $w.Stamp) { $w.Offset = [long]0; $w.Relaunched = $false }
            $w.Offset = [long](Read-OniLogErrors $Instance $log $w.Offset)
            $w.Stamp = Get-OniFileStamp $log
        }
    } catch {
        [void]$w.Problems.Add(('{0}: {1}' -f $Instance, $_.Exception.Message))
    }
    if ($w.Errors -gt $before) { "LOGCHECK $Instance launch $($w.Launches): $($w.Errors - $before) new [ERROR] line(s) (listed at the end)" }
}

# Start-OniInstance: finish the previous session's log before the new process rewrites it.
function Step-OniLogLaunch([string]$Instance) {
    if ($null -eq $script:OniLogWatch) { return }
    if ($null -eq $script:OniLogWatch[$Instance]) { Add-OniLogWatchEntry $Instance }
    Update-OniLogWatch $Instance
    $w = $script:OniLogWatch[$Instance]
    $w.Launches++
    $w.Relaunched = $true
}

# Finally block of every scenario, after the instances quit: one Check per watched instance (fails on any [ERROR] line
# not allowed by $AllowErrorPattern, or on a log that could not be read).
function Assert-OniLogClean {
    if ($null -eq $script:OniLogWatch) { return }
    foreach ($instance in @($script:OniLogWatch.Instances)) {
        Update-OniLogWatch $instance
        $w = $script:OniLogWatch[$instance]
        if ($w.Launches -gt 0 -and -not (Test-Path "$script:OniRoot\$instance\Player.log")) { [void]$w.Problems.Add("$instance Player.log missing") }
        foreach ($line in $w.Lines) { "  LOGERROR $instance $line" }
        if ($w.Errors -gt $w.Lines.Count) { "  LOGERROR $instance ... and $($w.Errors - $w.Lines.Count) more" }
        foreach ($problem in $w.Problems) { "  LOGCHECK unreadable: $problem" }
        Check "no [ERROR] in the $instance Player.log" ($w.Errors -eq 0 -and $w.Problems.Count -eq 0) ("errors={0} allowed={1} launches={2}" -f $w.Errors, $w.Allowed, $w.Launches)
    }
}
