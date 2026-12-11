param([string]$Instance, [switch]$NoHarness, [switch]$Server)
# SSH sessions live in session 0 without a desktop; an /IT task runs in the logged-on user's session instead (also used
# when the scripts run locally on a desktop: the game then belongs to Task Scheduler, not to the calling shell).
$root = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'D:\oni-test' }
$name = "oni-test-$Instance"
$extra = ''
if ($NoHarness) { $extra += ' -NoHarness' }
if ($Server) { $extra += ' -Server' }
$action = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File $PSScriptRoot\launch_instance.ps1 -Instance $Instance -Root $root$extra"
schtasks /Create /TN $name /TR $action /SC ONCE /ST 23:59 /RU Administrator /IT /F | Out-Null
schtasks /Run /TN $name | Out-Null
# Immediately delete the one-shot scheduled task so it can never fire again later (e.g. at 23:59 while playing).
schtasks /Delete /TN $name /F 2>$null | Out-Null
Start-Sleep -Seconds 6
Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | ForEach-Object { "running pid=$($_.Id) session=$($_.SessionId) path=$($_.Path)" }
