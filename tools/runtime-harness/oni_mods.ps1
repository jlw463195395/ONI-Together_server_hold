param([ValidateSet('enable', 'restore', 'show')][string]$Mode)
# enable: turn on the dev build only for the test; restore: put the owner's mods.json back byte for byte.
$klei = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
$path = "$klei\mods\mods.json"
$root = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'D:\oni-test' }
$backup = "$root\mods.json.original"
if ($Mode -eq 'restore') {
    Copy-Item $backup $path -Force
    "restored identical=" + ((Get-FileHash $path).Hash -eq (Get-FileHash $backup).Hash)
    return
}
$json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
if ($Mode -eq 'enable') {
    # The owner's backup predates the dev mod, so after a restore the entry is gone and KMod
    # would re-register it as a new, disabled mod at boot (no harness, game waits on a dialog).
    $hasDev = @($json.mods | Where-Object { $_.label.id -eq 'ONI_Together_dev' -and $_.label.distribution_platform -eq 4 }).Count -gt 0
    if (-not $hasDev) {
        $json.mods += [pscustomobject]@{
            label          = [pscustomobject]@{ distribution_platform = 4; id = 'ONI_Together_dev'; title = 'Oxygen Not Included Together'; version = -448208471 }
            status         = 1
            enabled        = $true
            enabledForDlc  = @('', 'EXPANSION1_ID')
            crash_count    = 0
            reinstall_path = $null
            staticID       = 'ONI_Together'
        }
    }
    foreach ($mod in $json.mods) {
        $isDev = $mod.label.id -eq 'ONI_Together_dev' -and $mod.label.distribution_platform -eq 4
        if ($isDev) { $mod.enabled = $true; $mod.enabledForDlc = @('', 'EXPANSION1_ID'); $mod.crash_count = 0 }
        # Every other mod stays off during tests: Mod Updater updates workshop mods at boot and
        # restarts the game through Restarter.exe, which spawned extra instances and safe-mode dialogs.
        else { $mod.enabled = $false; $mod.enabledForDlc = @() }
    }
    $json.mod_load_in_progress = $false
    [IO.File]::WriteAllText($path, ($json | ConvertTo-Json -Depth 20), (New-Object Text.UTF8Encoding($false)))
    $json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
}
"mod_load_in_progress=$($json.mod_load_in_progress)"
foreach ($mod in $json.mods) { "{0} [{1}/{2}] dlc=[{3}]" -f $mod.label.title, $mod.label.distribution_platform, $mod.label.id, (($mod.enabledForDlc | ForEach-Object { "'$_'" }) -join ',') }
