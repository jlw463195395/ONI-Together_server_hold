param([string]$Instance, [switch]$NoHarness, [switch]$Server, [string]$Root = '')
# Runs inside the interactive desktop session (started by a scheduled task created in oni_task.ps1). -Root: the test root
# (oni_task.ps1 passes its own; else $env:ONI_TEST_ROOT, the folder above this scripts folder, or D:\oni-test).
if ($Root -eq '') { $Root = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'D:\oni-test' } }
$d = "$Root\$Instance"
if (-not $NoHarness) {
    $env:ONI_TOGETHER_TEST_DIR = "$d\harness"
    $env:ONI_TOGETHER_KLEI_ROOT = "$d\klei"
    if ($Instance -eq 'host') { $env:ONI_TOGETHER_AUTO = "host|$d\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav|127.0.0.1|8090" }
    else { $env:ONI_TOGETHER_AUTO = 'join|127.0.0.1|8090' }
}
# Server pause policy: resume once every player is ready, pause while nobody is connected.
if ($Server) { $env:ONI_TOGETHER_SERVER = '1' }
# One-shot overrides from a scenario (e.g. ONI_TOGETHER_AUTO=new|..., ONI_TOGETHER_AUTO_CLAIM=first): NAME=VALUE lines
# in $d\env.txt, applied only if written in the last 10 minutes, then renamed so they never leak into the next launch.
$envFile = "$d\env.txt"
if (Test-Path $envFile) {
    if (((Get-Date) - (Get-Item $envFile).LastWriteTime).TotalMinutes -lt 10) {
        foreach ($line in [IO.File]::ReadAllLines($envFile)) {
            $i = $line.IndexOf('=')
            if ($i -gt 0) { [Environment]::SetEnvironmentVariable($line.Substring(0, $i).Trim(), $line.Substring($i + 1), 'Process') }
        }
    }
    Move-Item $envFile "$d\env.used.txt" -Force
}
$arguments = @('-logFile', "`"$d\Player.log`"", '-screen-fullscreen', '0', '-screen-width', '1024', '-screen-height', '576')
Start-Process -FilePath "$d\OxygenNotIncluded.exe" -ArgumentList $arguments -WorkingDirectory $d
