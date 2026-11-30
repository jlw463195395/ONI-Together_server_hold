# Unity's screen prefs of ONI (HKCU\Software\Klei\Oxygen Not Included, shared by both test instances and the normal game):
# -Mode show | save (to D:\oni-test\screen-prefs.json) | restore (from it) | set -Width -Height -FullScreenMode (0..3).
param([string]$Mode = 'show', [int]$Width = 0, [int]$Height = 0, [int]$FullScreenMode = -1)
$key = 'HKCU:\Software\Klei\Oxygen Not Included'
$file = 'D:\oni-test\screen-prefs.json'
function Get-ScreenPrefs { (Get-ItemProperty $key).PSObject.Properties | Where-Object { $_.Name -like 'Screenmanager*' } }
switch ($Mode) {
    'save' { $map = @{}; Get-ScreenPrefs | ForEach-Object { $map[$_.Name] = $_.Value }; ($map | ConvertTo-Json) | Set-Content $file -Encoding UTF8; "saved $($map.Count) values to $file" }
    'restore' {
        if (-not (Test-Path $file)) { "no $file"; break }
        $saved = Get-Content $file -Raw | ConvertFrom-Json
        foreach ($p in $saved.PSObject.Properties) { Set-ItemProperty $key -Name $p.Name -Value ([int]$p.Value) -Type DWord }
        "restored $(@($saved.PSObject.Properties).Count) values"
    }
    'set' {
        foreach ($p in Get-ScreenPrefs) {
            if ($Width -gt 0 -and $p.Name -like 'Screenmanager Resolution Width_h*') { Set-ItemProperty $key -Name $p.Name -Value $Width -Type DWord }
            if ($Height -gt 0 -and $p.Name -like 'Screenmanager Resolution Height_h*') { Set-ItemProperty $key -Name $p.Name -Value $Height -Type DWord }
            if ($FullScreenMode -ge 0 -and $p.Name -like 'Screenmanager Fullscreen mode_h*') { Set-ItemProperty $key -Name $p.Name -Value $FullScreenMode -Type DWord }
        }
        "set width=$Width height=$Height mode=$FullScreenMode"
    }
}
Get-ScreenPrefs | Where-Object { $_.Name -match 'Resolution Width_h|Resolution Height_h|Fullscreen mode_h' } | ForEach-Object { "  {0}={1}" -f $_.Name, $_.Value }
