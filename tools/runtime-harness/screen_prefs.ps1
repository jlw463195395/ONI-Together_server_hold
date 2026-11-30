# The game's screen settings, shared by both test instances and the normal game on this machine: Unity's prefs
# (HKCU\Software\Klei\Oxygen Not Included, Screenmanager*) and ONI's own keys in Documents\Klei\OxygenNotIncluded\
# kplayerprefs.yaml (ResolutionWidth/ResolutionHeight/FullScreen/RefreshRate*, written by GraphicsOptionsScreen on every
# window resize and applied at boot). -Mode show | save | restore | set (-Width -Height -FullScreen 0|1).
# Other kplayerprefs keys are left as the game wrote them. Writes refuse while ONI runs (the game would overwrite them).
param([string]$Mode = 'show', [int]$Width = 0, [int]$Height = 0, [int]$FullScreen = -1)
$reg = 'HKCU:\Software\Klei\Oxygen Not Included'
$yaml = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded\kplayerprefs.yaml'
$root = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'D:\oni-test' }
$store = "$root\screen-prefs.json"
$keys = 'ResolutionWidth', 'ResolutionHeight', 'FullScreen', 'RefreshRateNumerator', 'RefreshRateDenominator'
function Get-Reg { @((Get-ItemProperty $reg -ErrorAction SilentlyContinue).PSObject.Properties | Where-Object { $_.Name -like 'Screenmanager*' }) }
function Get-Yaml {
    $map = [ordered]@{}
    if (Test-Path $yaml) { foreach ($line in [IO.File]::ReadAllLines($yaml)) { foreach ($k in $keys) { if ($line -match "^\s*$k\s*:\s*(-?\d+)\s*$") { $map[$k] = [int]$Matches[1] } } } }
    return $map
}
function Set-Yaml($values) {
    if (-not (Test-Path $yaml)) { return }
    $lines = [IO.File]::ReadAllLines($yaml)
    for ($i = 0; $i -lt $lines.Count; $i++) {
        foreach ($k in @($values.Keys)) { if ($lines[$i] -match "^(\s*)$k(\s*:\s*)-?\d+\s*$") { $lines[$i] = "$($Matches[1])$k$($Matches[2])$($values[$k])" } }
    }
    [IO.File]::WriteAllLines($yaml, $lines, (New-Object Text.UTF8Encoding($false)))
}
if (($Mode -in @('restore', 'set')) -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { 'ONI is running; screen prefs not written'; exit 1 }
switch ($Mode) {
    'save' {
        $regMap = [ordered]@{}; Get-Reg | ForEach-Object { $regMap[$_.Name] = $_.Value }
        @{ registry = $regMap; yaml = (Get-Yaml) } | ConvertTo-Json -Depth 3 | Set-Content $store -Encoding UTF8
        "saved screen prefs to $store"
    }
    'restore' {
        if (-not (Test-Path $store)) { "no $store"; break }
        $saved = Get-Content $store -Raw | ConvertFrom-Json
        foreach ($p in $saved.registry.PSObject.Properties) { Set-ItemProperty $reg -Name $p.Name -Value ([int]$p.Value) -Type DWord }
        $values = [ordered]@{}; foreach ($p in $saved.yaml.PSObject.Properties) { $values[$p.Name] = [int]$p.Value }
        Set-Yaml $values
        "restored screen prefs from $store"
    }
    'set' {
        $values = [ordered]@{}
        if ($Width -gt 0) { $values['ResolutionWidth'] = $Width }
        if ($Height -gt 0) { $values['ResolutionHeight'] = $Height }
        if ($FullScreen -ge 0) { $values['FullScreen'] = $FullScreen }
        Set-Yaml $values
        foreach ($p in Get-Reg) {
            if ($Width -gt 0 -and $p.Name -like 'Screenmanager Resolution Width_h*') { Set-ItemProperty $reg -Name $p.Name -Value $Width -Type DWord }
            if ($Height -gt 0 -and $p.Name -like 'Screenmanager Resolution Height_h*') { Set-ItemProperty $reg -Name $p.Name -Value $Height -Type DWord }
            if ($FullScreen -ge 0 -and $p.Name -like 'Screenmanager Fullscreen mode_h*') { Set-ItemProperty $reg -Name $p.Name -Value $(if ($FullScreen -eq 1) { 1 } else { 3 }) -Type DWord }
        }
        "set width=$Width height=$Height fullscreen=$FullScreen"
    }
}
"yaml: " + ((@((Get-Yaml).GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" })) -join ' ')
"registry: " + ((@(Get-Reg | Where-Object { $_.Name -match 'Resolution Width_h|Resolution Height_h|Fullscreen mode_h' } | ForEach-Object { "$($_.Name -replace '_h\d+$', '')=$($_.Value)" })) -join ' ')
