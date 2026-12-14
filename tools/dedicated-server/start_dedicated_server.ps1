<#
.SYNOPSIS
    Cross-platform-friendly Windows watchdog for ONI Together Dedicated Server (OniMoono).
.DESCRIPTION
    Launches OniMoono.exe with --dedicated-server --run-home <ServerDir> --game <GameDir> --gc low-memory,
    monitors process exit and <ServerDir>/server_status.json heartbeat freshness, restarts with exponential
    backoff on crashes or hangs, and traps Ctrl+C to send /stop via <ServerDir>/control/cmd.txt and wait for
    a clean save & graceful exit.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ServerDir,

    [Parameter(Mandatory = $true)]
    [string]$GameDir,

    [string]$MoonoExe = "",
    [string]$GcMode = "low-memory",
    [int]$HeartbeatTimeoutSec = 90,
    [int]$StartupGraceSec = 180,
    [int]$InitialBackoffSec = 5,
    [int]$MaxBackoffSec = 300,
    [int]$StopGraceSec = 45,
    [string[]]$ExtraArgs = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$resolvedServerDir = [System.IO.Path]::GetFullPath($ServerDir)
$resolvedGameDir = [System.IO.Path]::GetFullPath($GameDir)

# Safety guard: never allow targeting the user's interactive Documents\Klei\OxygenNotIncluded profile.
$personalDocs = [Environment]::GetFolderPath("MyDocuments")
if (-not [string]::IsNullOrWhiteSpace($personalDocs)) {
    $protectedKlei = [System.IO.Path]::GetFullPath((Join-Path $personalDocs "Klei\OxygenNotIncluded"))
    if ($resolvedServerDir.Equals($protectedKlei, [System.StringComparison]::OrdinalIgnoreCase) -or
        $resolvedServerDir.StartsWith($protectedKlei + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to run dedicated server inside personal Klei profile '$protectedKlei'. Use an isolated --run-home directory."
    }
}

if ([string]::IsNullOrWhiteSpace($MoonoExe)) {
    $candidates = @(
        (Join-Path $resolvedGameDir "OniMoono.exe"),
        (Join-Path $resolvedServerDir "OniMoono.exe"),
        (Join-Path (Split-Path $resolvedGameDir -Parent) "OniMoono.exe")
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c) {
            $MoonoExe = $c
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($MoonoExe) -or -not (Test-Path -LiteralPath $MoonoExe)) {
    throw "OniMoono.exe not found. Pass -MoonoExe <path-to-OniMoono.exe>."
}

$resolvedMoono = [System.IO.Path]::GetFullPath($MoonoExe)
New-Item -ItemType Directory -Path $resolvedServerDir -Force | Out-Null
$controlDir = Join-Path $resolvedServerDir "control"
New-Item -ItemType Directory -Path $controlDir -Force | Out-Null
$cmdFile = Join-Path $controlDir "cmd.txt"
$statusFile = Join-Path $resolvedServerDir "server_status.json"
$logDir = Join-Path $resolvedServerDir "logs"
New-Item -ItemType Directory -Path $logDir -Force | Out-Null

$script:CurrentProc = $null

# Compiled C# Ctrl+C handler compatible with both Windows PowerShell 5.1 and PowerShell 7+.
if (-not ("OniWatchdogSignal" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Threading;
public static class OniWatchdogSignal {
    private static int _stop;
    private static int _installed;
    public static bool StopRequested { get { return Volatile.Read(ref _stop) != 0; } }
    public static void Reset() { Volatile.Write(ref _stop, 0); }
    public static void Install() {
        if (Interlocked.Exchange(ref _installed, 1) == 0) {
            try { Console.CancelKeyPress += Handler; } catch { }
        }
    }
    public static void Uninstall() {
        if (Interlocked.Exchange(ref _installed, 0) != 0) {
            try { Console.CancelKeyPress -= Handler; } catch { }
        }
    }
    private static void Handler(object sender, ConsoleCancelEventArgs e) {
        e.Cancel = true;
        Volatile.Write(ref _stop, 1);
    }
}
"@
}
[OniWatchdogSignal]::Reset()

function Format-WindowsArg {
    param([string]$Arg)
    if ($null -eq $Arg) { return '""' }
    if ($Arg.Length -eq 0) { return '""' }
    if ($Arg -notmatch '[\s"]') { return $Arg }
    $escaped = [System.Text.RegularExpressions.Regex]::Replace($Arg, '(\\*)"', '$1$1\"')
    $escaped = [System.Text.RegularExpressions.Regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Write-WatchdogLog {
    param([string]$Message)
    $ts = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    Write-Host "[$ts] [Watchdog] $Message"
}

function Send-GracefulStopCommand {
    param([System.Diagnostics.Process]$Proc)
    if ($null -eq $Proc -or $Proc.HasExited) { return }
    try {
        Write-WatchdogLog "Sending /stop via control channel '$cmdFile'..."
        $tmpCmd = "$cmdFile.tmp"
        [System.IO.File]::WriteAllText($tmpCmd, "/stop`n", (New-Object System.Text.UTF8Encoding($false)))
        Move-Item -LiteralPath $tmpCmd -Destination $cmdFile -Force
    }
    catch {
        Write-WatchdogLog "Warning: could not write control/cmd.txt: $($_.Exception.Message)"
    }

    $deadline = (Get-Date).AddSeconds($StopGraceSec)
    while (-not $Proc.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }

    if (-not $Proc.HasExited) {
        Write-WatchdogLog "Process PID $($Proc.Id) did not exit within ${StopGraceSec}s; terminating."
        try { $Proc.Kill() } catch {}
    }
    else {
        Write-WatchdogLog "Server exited cleanly with code $($Proc.ExitCode)."
    }
}

[OniWatchdogSignal]::Install()

$backoff = [Math]::Max(1, $InitialBackoffSec)

try {
    Write-WatchdogLog "Starting ONI Together Dedicated Server watchdog"
    Write-WatchdogLog "  MoonoExe : $resolvedMoono"
    Write-WatchdogLog "  ServerDir: $resolvedServerDir"
    Write-WatchdogLog "  GameDir  : $resolvedGameDir"
    Write-WatchdogLog "  GcMode   : $GcMode"

    while (-not [OniWatchdogSignal]::StopRequested) {
        $argList = @(
            "--dedicated-server",
            "--run-home", $resolvedServerDir,
            "--game", $resolvedGameDir,
            "--gc", $GcMode
        ) + $ExtraArgs
        $quotedArgs = ($argList | ForEach-Object { Format-WindowsArg $_ }) -join " "

        $stamp = (Get-Date).ToString("yyyyMMdd_HHmmss")
        $stdoutLog = Join-Path $logDir "moono_${stamp}.out.log"
        $stderrLog = Join-Path $logDir "moono_${stamp}.err.log"

        $env:ONI_TOGETHER_DEDICATED = "1"
        $env:ONI_MOONO_DEDICATED = "1"
        $env:ONI_DEDICATED_RUN_HOME = $resolvedServerDir

        Write-WatchdogLog "Launching OniMoono -> logs/moono_${stamp}.out.log"
        $startedAt = Get-Date
        $startedAtUtc = $startedAt.ToUniversalTime()
        $proc = Start-Process -FilePath $resolvedMoono `
            -ArgumentList $quotedArgs `
            -WorkingDirectory $resolvedServerDir `
            -RedirectStandardOutput $stdoutLog `
            -RedirectStandardError $stderrLog `
            -PassThru
        # Touching .Handle forces Windows PowerShell 5.1 to retain the native handle so .ExitCode is populated after exit.
        try { $null = $proc.Handle } catch {}
        $script:CurrentProc = $proc
        Write-WatchdogLog "Server started (PID=$($proc.Id)). Press Ctrl+C for graceful save & shutdown."

        $hangDetected = $false
        while (-not $proc.HasExited) {
            if ([OniWatchdogSignal]::StopRequested) {
                Write-WatchdogLog "Ctrl+C received; initiating graceful shutdown..."
                Send-GracefulStopCommand -Proc $proc
                break
            }

            Start-Sleep -Seconds 2
            $uptime = ((Get-Date) - $startedAt).TotalSeconds

            if ($HeartbeatTimeoutSec -gt 0 -and $uptime -ge $StartupGraceSec) {
                try {
                    if (Test-Path -LiteralPath $statusFile) {
                        $fi = Get-Item -LiteralPath $statusFile -ErrorAction Stop
                        $ageSec = ((Get-Date).ToUniversalTime() - $fi.LastWriteTimeUtc).TotalSeconds
                        if ($ageSec -gt $HeartbeatTimeoutSec) {
                            $ageRounded = [Math]::Round($ageSec)
                            Write-WatchdogLog "Heartbeat stale (${ageRounded}s > ${HeartbeatTimeoutSec}s); attempting graceful /stop then restart."
                            $hangDetected = $true
                            Send-GracefulStopCommand -Proc $proc
                            break
                        }
                    }
                    else {
                        # Guard against 1ms atomic File.Move gap: only treat as missing after consecutive misses
                        Start-Sleep -Milliseconds 300
                        if (-not (Test-Path -LiteralPath $statusFile)) {
                            Write-WatchdogLog "Heartbeat '$statusFile' still missing after ${StartupGraceSec}s; restarting."
                            $hangDetected = $true
                            Send-GracefulStopCommand -Proc $proc
                            break
                        }
                    }
                }
                catch {
                    Write-WatchdogLog "Transient heartbeat stat error (ignored): $($_.Exception.Message)"
                }
            }
        }

        $script:CurrentProc = $null
        if ([OniWatchdogSignal]::StopRequested) {
            break
        }

        try { $proc.WaitForExit() } catch {}
        try { $proc.Refresh() } catch {}
        $ranSeconds = ((Get-Date) - $startedAt).TotalSeconds
        $ranRounded = [Math]::Round($ranSeconds)
        $exitCode = if ($proc.HasExited -and $null -ne $proc.ExitCode) { [int]$proc.ExitCode } else { -1 }

        if (-not $hangDetected -and $exitCode -eq 0 -and (Test-Path -LiteralPath $statusFile)) {
            try {
                $statusInfo = Get-Item -LiteralPath $statusFile
                if ($statusInfo.LastWriteTimeUtc -ge $startedAtUtc) {
                    $statusJson = Get-Content -LiteralPath $statusFile -Raw | ConvertFrom-Json
                    if ($statusJson.state -eq "stopped") {
                        Write-WatchdogLog "Server stopped cleanly via /stop command. Watchdog exiting."
                        break
                    }
                }
            }
            catch {}
        }

        if ($ranSeconds -ge 120) {
            $backoff = [Math]::Max(1, $InitialBackoffSec)
        }

        Write-WatchdogLog "Server exited unexpectedly (code=$exitCode, uptime=${ranRounded}s, hang=$hangDetected). Restarting in ${backoff}s..."
        for ($w = 0; $w -lt $backoff -and -not [OniWatchdogSignal]::StopRequested; $w++) {
            Start-Sleep -Seconds 1
        }
        $backoff = [Math]::Min($MaxBackoffSec, $backoff * 2)
    }
}
finally {
    if ($null -ne $script:CurrentProc -and -not $script:CurrentProc.HasExited) {
        Send-GracefulStopCommand -Proc $script:CurrentProc
    }
    [OniWatchdogSignal]::Uninstall()
    Write-WatchdogLog "Watchdog terminated."
}
