param([ValidateSet('enable', 'restore', 'show')][string]$Mode)
# enable: turn on the dev build only for the test; restore: put the owner's mods.json back byte for byte.
$klei = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
$path = "$klei\mods\mods.json"
$backup = 'D:\oni-test\mods.json.original'
if ($Mode -eq 'restore') {
    Copy-Item $backup $path -Force
    "restored identical=" + ((Get-FileHash $path).Hash -eq (Get-FileHash $backup).Hash)
    return
}
$json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
if ($Mode -eq 'enable') {
    foreach ($mod in $json.mods) {
        $isDev = $mod.label.id -eq 'ONI_Together_dev' -and $mod.label.distribution_platform -eq 4
        if ($isDev) { $mod.enabled = $true; $mod.enabledForDlc = @('', 'EXPANSION1_ID') }
        elseif ($mod.label.title -match 'Multiplayer|Together') { $mod.enabled = $false; $mod.enabledForDlc = @() }
    }
    [IO.File]::WriteAllText($path, ($json | ConvertTo-Json -Depth 20), (New-Object Text.UTF8Encoding($false)))
    $json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
}
"mod_load_in_progress=$($json.mod_load_in_progress)"
foreach ($mod in $json.mods) { "{0} [{1}/{2}] dlc=[{3}]" -f $mod.label.title, $mod.label.distribution_platform, $mod.label.id, (($mod.enabledForDlc | ForEach-Object { "'$_'" }) -join ',') }
