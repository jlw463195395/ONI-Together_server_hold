# Replace mods\Dev\ONI_Together_dev with a build staged on this machine and check the DLL hash.
#   scp -r <mod-output>/ONI_Together_dev Administrator@<test-host>:D:/oni-test/deploy/<commit>/
#   powershell -File deploy_mod.ps1 -Source D:\oni-test\deploy\<commit>\ONI_Together_dev -Expected <sha256>
param([string]$Source, [string]$Expected = '')
$klei = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
$target = "$klei\mods\Dev\ONI_Together_dev"
if (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue) { 'ONI is running; not deploying'; exit 1 }
if (-not (Test-Path "$Source\ONI_Together.dll")) { "missing $Source\ONI_Together.dll"; exit 1 }
if (Test-Path $target) { Remove-Item $target -Recurse -Force }
Copy-Item $Source $target -Recurse
$hash = (Get-FileHash "$target\ONI_Together.dll" -Algorithm SHA256).Hash.ToLower()
"deployed $target sha256=$hash"
if ($Expected -and $hash -ne $Expected.ToLower()) { 'HASH MISMATCH'; exit 1 }
Get-Content "$target\mod_info.yaml"
