# Two-instance ONI test bed on 188 under D:\oni-test (Windows PowerShell 5.1). Leaves the Steam install untouched.
# -Instance client2,client3 (one comma-separated string: -File cannot pass arrays) only adds those instance folders
# (own exe copy, junctions to the shared game data, harness\ and klei\ folders; the player key is created at the first
# launch) to an existing test bed, without mirroring the game data again.
# Another machine: copy the scripts to <root>\scripts (the root is the folder above, or $env:ONI_TEST_ROOT) and pass
# -GameDir <its ONI install>; the owner PC bed is E:\oni-test with -GameDir F:\steam\steamapps\common\OxygenNotIncluded.
param([string]$Instance = '', [string]$GameDir = 'D:\steam\steamapps\common\OxygenNotIncluded')
$ErrorActionPreference = 'Stop'
$src = $GameDir
$root = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'D:\oni-test' }
$shared = "$root\shared"
function New-OniInstanceFolder([string]$Name) {
    $d = "$root\$Name"
    New-Item -ItemType Directory -Force $d, "$d\harness", "$d\klei\OxygenNotIncluded\save_files" | Out-Null
    foreach ($file in 'OxygenNotIncluded.exe', 'UnityPlayer.dll', 'UnityCrashHandler64.exe', 'Restarter.exe') { Copy-Item "$src\$file" $d -Force }
    [IO.File]::WriteAllText("$d\steam_appid.txt", '457140')
    foreach ($link in 'OxygenNotIncluded_Data', 'MonoBleedingEdge', 'D3D12') {
        if (-not (Test-Path "$d\$link")) { New-Item -ItemType Junction -Path "$d\$link" -Target "$shared\$link" | Out-Null }
    }
}
if ($Instance -ne '') {
    $names = @($Instance -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
    foreach ($name in $names) { if ($name -notmatch '^client\d+$') { throw "-Instance $name`: expected clientN (host and client come with the full setup)" } }
    if (-not (Test-Path "$shared\OxygenNotIncluded_Data\boot.config")) { throw "no $shared yet: run setup_188.ps1 without -Instance first" }
    $running = @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $p = $_.Path; $p -and @($names | Where-Object { $p -like "$root\$_\*" }).Count -gt 0 })
    if ($running.Count -gt 0) { throw "instance being set up is running: $($running[0].Path)" }
    foreach ($name in $names) { New-OniInstanceFolder $name }
    $os = Get-CimInstance Win32_OperatingSystem
    "ram_gb={0:N1} free_gb={1:N1} commit_limit_gb={2:N1} commit_free_gb={3:N1}" -f ($os.TotalVisibleMemorySize / 1MB), ($os.FreePhysicalMemory / 1MB), ($os.TotalVirtualMemorySize / 1MB), ($os.FreeVirtualMemory / 1MB)
    foreach ($name in $names) {
        $d = "$root\$name"
        "{0}: exe={1} junctions={2} player_key={3}" -f $name, (Test-Path "$d\OxygenNotIncluded.exe"), @(Get-ChildItem $d -Force | Where-Object { $_.LinkType -eq 'Junction' }).Count, (Test-Path "$d\klei\OxygenNotIncluded\mods\config\ONI_Together\player_key.txt")
    }
    "instances=" + ((Get-ChildItem $root -Directory | Where-Object { Test-Path "$($_.FullName)\OxygenNotIncluded.exe" }).Name -join ',')
    "D free GB={0:N0}" -f ((Get-PSDrive D).Free / 1GB)
    return
}
New-Item -ItemType Directory -Force $shared | Out-Null
foreach ($dir in 'OxygenNotIncluded_Data', 'MonoBleedingEdge', 'D3D12') {
    robocopy "$src\$dir" "$shared\$dir" /MIR /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy $dir failed: $LASTEXITCODE" }
}
$bootConfig = "$shared\OxygenNotIncluded_Data\boot.config"
$lines = [IO.File]::ReadAllLines($bootConfig) | Where-Object { $_ -notmatch '^single-instance=' }
[IO.File]::WriteAllText($bootConfig, (($lines -join "`n") + "`n"))

foreach ($instance in 'host', 'client') { New-OniInstanceFolder $instance }
New-Item -ItemType Directory -Force "$root\host\klei\OxygenNotIncluded\save_files\warehouse" | Out-Null

$klei = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
New-Item -ItemType Directory -Force "$klei\mods\Dev" | Out-Null
$backup = "$root\mods.json.original"
if (-not (Test-Path $backup)) { Copy-Item "$klei\mods\mods.json" $backup }

$os = Get-CimInstance Win32_OperatingSystem
"ram_gb={0:N1} free_gb={1:N1}" -f ($os.TotalVisibleMemorySize / 1MB), ($os.FreePhysicalMemory / 1MB)
"shared_gb={0:N2} single-instance left={1}" -f ((Get-ChildItem $shared -Recurse -File | Measure-Object Length -Sum).Sum / 1GB), [bool](Select-String -Path $bootConfig -Pattern '^single-instance=' -Quiet)
"instances=" + ((Get-ChildItem $root -Directory).Name -join ',')
"mods.json backup sha16=" + (Get-FileHash $backup -Algorithm SHA256).Hash.Substring(0, 16)
"D free GB={0:N0}" -f ((Get-PSDrive D).Free / 1GB)
