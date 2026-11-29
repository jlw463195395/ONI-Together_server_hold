param([string]$Instance, [switch]$NoHarness, [switch]$Server)
# SSH sessions live in session 0 without a desktop; an /IT task runs in the logged-on user's session instead.
$name = "oni-test-$Instance"
$extra = ''
if ($NoHarness) { $extra += ' -NoHarness' }
if ($Server) { $extra += ' -Server' }
$action = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File D:\oni-test\scripts\launch_instance.ps1 -Instance $Instance$extra"
schtasks /Create /TN $name /TR $action /SC ONCE /ST 23:59 /RU Administrator /IT /F | Out-Null
schtasks /Run /TN $name | Out-Null
Start-Sleep -Seconds 6
Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | ForEach-Object { "running pid=$($_.Id) session=$($_.SessionId) path=$($_.Path)" }
