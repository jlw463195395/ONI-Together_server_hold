param([ValidateSet('enable', 'restore', 'show')][string]$Mode)
# enable: turn on the dev build only for the test; restore: put the mods.json of before the test back byte for byte.
# The first enable of a test session copies the current mods.json to <root>\mods.json.session-bak (later enables of the
# same session keep it, so it always holds the state before the session); restore copies it back, checks the SHA-256
# and deletes it. A backup left by an aborted session is the state before that session, which is what the next restore
# should bring back. The fixed mods.json.original (setup_188.ps1) is no longer restored: on 188 it was a July file, and
# every scenario put that stale file back (2026-12-18, 188 rounds 1-4).
$klei = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
$path = "$klei\mods\mods.json"
$root = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'D:\oni-test' }
$session = "$root\mods.json.session-bak"
if ($Mode -eq 'restore') {
    if (-not (Test-Path $session)) { "restore: no session backup ($session); mods.json left as it is"; return }
    $want = (Get-FileHash $session -Algorithm SHA256).Hash
    Copy-Item $session $path -Force
    $got = (Get-FileHash $path -Algorithm SHA256).Hash
    if ($got -eq $want) {
        Remove-Item $session -Force
        "restored identical=True sha256=$got"
    }
    else { "restored identical=False sha256=$got expected=$want (session backup kept: $session)" }
    return
}
if ($Mode -eq 'enable' -and -not (Test-Path $session)) {
    Copy-Item $path $session -Force
    "session backup sha256=$((Get-FileHash $session -Algorithm SHA256).Hash) -> $session"
}
$json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
if ($Mode -eq 'enable') {
    # A restored mods.json can lack the dev mod (the owner's own file never had it); KMod would then re-register it as
    # a new, disabled mod at boot (no harness, game waits on a dialog).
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
