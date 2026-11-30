# One harness-less launch so KMod registers mods\Dev\ONI_Together_dev in mods.json, then close the game.
$ErrorActionPreference = 'Continue'
if (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue) { 'ONI is running; not starting the discovery launch'; exit 1 }
& "$PSScriptRoot\oni_task.ps1" -Instance host -NoHarness
$klei = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
$deadline = (Get-Date).AddSeconds(240)
$found = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    try { $j = Get-Content "$klei\mods\mods.json" -Raw -Encoding UTF8 | ConvertFrom-Json } catch { continue }
    $dev = $j.mods | Where-Object { $_.label.id -eq 'ONI_Together_dev' -and $_.label.distribution_platform -eq 4 }
    if ($dev -and -not $j.mod_load_in_progress) { $found = $true; break }
}
"dev registered=$found"
Start-Sleep -Seconds 20
Get-Process Restarter, OxygenNotIncluded -ErrorAction SilentlyContinue | ForEach-Object { "stopping $($_.Name) pid=$($_.Id) session=$($_.SessionId)"; Stop-Process -Id $_.Id -Force }
Start-Sleep -Seconds 3
"still running=" + [bool](Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)
