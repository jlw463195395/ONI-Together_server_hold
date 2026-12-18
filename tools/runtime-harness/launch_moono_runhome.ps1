# Starts one harness instance on OniMoono in an isolated run home, headless (2026-12-18, used on the owner's PC while 188 is away).
# --run-home <root>\<instance>\home redirects the game's Documents (saves, mods, mods.json), local application data and
# Unity's persistent paths, so nothing of the user's own game is read or written (Moono Options.RunHome): the dev mod and
# a mods.json that enables only it are put into the run home; the user's Documents\Klei and installed mods stay untouched.
# --headless: no window on any desktop. The test root's processes are recognised by their command line (--game <root>).
param([Parameter(Mandatory)][string]$Instance, [Parameter(Mandatory)][string]$ModSource, [switch]$Server, [string]$Root = '')
$ErrorActionPreference = 'Stop'
if ($Root -eq '') { $Root = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'E:\oni-test' } }
$d = "$Root\$Instance"
$runHome = "$d\home"
$klei = "$runHome\Documents\Klei\OxygenNotIncluded"
if (-not (Test-Path "$d\OxygenNotIncluded_Data")) { throw "no game copy in $d" }
New-Item -ItemType Directory -Force "$klei\mods\Dev", "$d\harness" | Out-Null

# The dev mod, fresh every launch.
$dev = "$klei\mods\Dev\ONI_Together_dev"
if (Test-Path $dev) { Remove-Item $dev -Recurse -Force }
Copy-Item $ModSource $dev -Recurse
# mods.json with only the dev mod (KMod registers an unknown dev mod as disabled and waits on a dialog).
$entry = [ordered]@{
    label = [ordered]@{ distribution_platform = 4; id = 'ONI_Together_dev'; title = 'Oxygen Not Included Together'; version = -448208471 }
    status = 1; enabled = $true; enabledForDlc = @('', 'EXPANSION1_ID'); crash_count = 0; reinstall_path = $null; staticID = 'ONI_Together'
}
$json = [ordered]@{ version = 1; mods = @($entry); mod_load_in_progress = $false }
[IO.File]::WriteAllText("$klei\mods\mods.json", ($json | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding($false)))

# Saves and settings: the instance's own klei folder, as on 188 (the harness redirects Util.GetKleiRootPath to
# ONI_TOGETHER_KLEI_ROOT once the mod is loaded; the mods themselves load from the run home before that).
$save = "$d\klei\OxygenNotIncluded\save_files\warehouse\warehouse.sav"
if ($Instance -eq 'host' -and -not (Test-Path $save)) { throw "no save $save" }

$env:ONI_TOGETHER_TEST_DIR = "$d\harness"
$env:ONI_TOGETHER_KLEI_ROOT = "$d\klei"
if ($Instance -eq 'host') { $env:ONI_TOGETHER_AUTO = "host|$save|127.0.0.1|8090" } else { $env:ONI_TOGETHER_AUTO = 'join|127.0.0.1|8090' }
if ($Server) { $env:ONI_TOGETHER_SERVER = '1' } else { Remove-Item Env:ONI_TOGETHER_SERVER -ErrorAction SilentlyContinue }
$env:ONI_MOONO_ALLOW_MULTIPLE = '1'
$env:ONI_HOST_NO_DIALOG = '1'
$env:ONI_MOONO_CRASH_DIALOG = '0'
$moonoExe = Join-Path $env:LOCALAPPDATA 'oni-moono\player\OniMoono.exe'
$arguments = @('--game', "`"$d`"", '--run-home', "`"$runHome`"", '--log', "`"$d\Player.log`"", '--headless', '--allow-multiple',
    '--crash-dialog', 'off', '--no-focus', '-screen-fullscreen', '0', '-screen-width', '1024', '-screen-height', '576')
$p = Start-Process -FilePath $moonoExe -ArgumentList $arguments -WorkingDirectory $d -PassThru
"started $Instance pid=$($p.Id) home=$runHome server=$Server"
