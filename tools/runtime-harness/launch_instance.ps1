param([string]$Instance, [switch]$NoHarness, [switch]$Server)
# Runs inside the interactive desktop session (started by a scheduled task created in oni_task.ps1).
$d = "D:\oni-test\$Instance"
if (-not $NoHarness) {
    $env:ONI_TOGETHER_TEST_DIR = "$d\harness"
    $env:ONI_TOGETHER_KLEI_ROOT = "$d\klei"
    if ($Instance -eq 'host') { $env:ONI_TOGETHER_AUTO = "host|$d\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav|127.0.0.1|8090" }
    else { $env:ONI_TOGETHER_AUTO = 'join|127.0.0.1|8090' }
}
# Server pause policy: resume once every player is ready, pause while nobody is connected.
if ($Server) { $env:ONI_TOGETHER_SERVER = '1' }
$arguments = @('-logFile', "`"$d\Player.log`"", '-screen-fullscreen', '0', '-screen-width', '1024', '-screen-height', '576')
Start-Process -FilePath "$d\OxygenNotIncluded.exe" -ArgumentList $arguments -WorkingDirectory $d
