# Two-instance ONI test bed on 188 under D:\oni-test (Windows PowerShell 5.1). Leaves the Steam install untouched.
$ErrorActionPreference = 'Stop'
$src = 'D:\steam\steamapps\common\OxygenNotIncluded'
$root = 'D:\oni-test'
$shared = "$root\shared"
New-Item -ItemType Directory -Force $shared | Out-Null
foreach ($dir in 'OxygenNotIncluded_Data', 'MonoBleedingEdge', 'D3D12') {
    robocopy "$src\$dir" "$shared\$dir" /MIR /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy $dir failed: $LASTEXITCODE" }
}
$bootConfig = "$shared\OxygenNotIncluded_Data\boot.config"
$lines = [IO.File]::ReadAllLines($bootConfig) | Where-Object { $_ -notmatch '^single-instance=' }
[IO.File]::WriteAllText($bootConfig, (($lines -join "`n") + "`n"))

foreach ($instance in 'host', 'client') {
    $d = "$root\$instance"
    New-Item -ItemType Directory -Force $d, "$d\harness", "$d\klei\OxygenNotIncluded\save_files" | Out-Null
    foreach ($file in 'OxygenNotIncluded.exe', 'UnityPlayer.dll', 'UnityCrashHandler64.exe', 'Restarter.exe') { Copy-Item "$src\$file" $d -Force }
    [IO.File]::WriteAllText("$d\steam_appid.txt", '457140')
    foreach ($link in 'OxygenNotIncluded_Data', 'MonoBleedingEdge', 'D3D12') {
        if (-not (Test-Path "$d\$link")) { New-Item -ItemType Junction -Path "$d\$link" -Target "$shared\$link" | Out-Null }
    }
}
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
