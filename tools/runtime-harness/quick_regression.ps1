# Regression suite on one test bed, one scenario after another, with short settings by default. Two beds split the suite:
# -Bed A (warehouse save: smoke, pause, identity, storage, commands, rocket slice 1) and -Bed B (shared universe: claim
# flow, printing pods, commands on a home, rocket flight); -Bed all runs both halves on one machine. -Level full adds the
# long variants (listen + dedicated, full run times, claim UI, netsync, host flow, three players). Every scenario keeps
# its own [ERROR] check and per-entity diffs. Each scenario's whole output goes to <root>\runs\quick-<time>\<id>.log;
# the console shows FAIL / ABORT / LOGERROR / RESULT lines and a table with the minutes per scenario. Exit code 1 if any
# scenario failed. -List prints the plan (with estimates from 188) and exits; -Only / -Skip take ids (comma-separated).
param([ValidateSet('all', 'A', 'B')][string]$Bed = 'all', [ValidateSet('quick', 'full')][string]$Level = 'quick',
    [string]$Only = '', [string]$Skip = '', [switch]$StopOnFail, [switch]$List)
$ErrorActionPreference = 'Continue'
$scripts = $PSScriptRoot
$root = if ($env:ONI_TEST_ROOT) { $env:ONI_TEST_ROOT.TrimEnd('\') } elseif ((Split-Path $PSScriptRoot -Leaf) -eq 'scripts') { Split-Path $PSScriptRoot -Parent } else { 'D:\oni-test' }

# Id, bed, level (quick = in both levels, full = only -Level full), script, quick arguments, full arguments, estimated
# minutes (quick / full; 188 run folders of 2026-11-30 where measured, else guessed).
$suite = @(
    @('smoke', 'A', 'quick', 'scenario_smoke.ps1', '-RunSeconds 30', '', 2.2, 2.5),
    @('pause-server', 'A', 'quick', 'scenario_pause.ps1', '-Server -RunSeconds 10', '-Server', 1.3, 1.5),
    @('identity', 'A', 'quick', 'scenario_identity.ps1', '', '', 3.5, 3.5),
    @('storage', 'A', 'quick', 'scenario_storage.ps1', '-RunSeconds 60 -ReconcileSeconds 45 -Spawns 4', '', 3.0, 5.0),
    @('commands', 'A', 'quick', 'scenario_commands.ps1', '', '', 2.5, 2.5),
    @('rocket', 'A', 'quick', 'scenario_rocket.ps1', '-SkipReload', '', 2.5, 3.5),
    @('universe-server', 'B', 'quick', 'scenario_universe.ps1', '-Server -RunMinutes 1', '-Server', 6.5, 8.5),
    @('immigration', 'B', 'quick', 'scenario_immigration.ps1', '-Server -SkipSwitch', '', 5.0, 7.0),
    @('commands-universe', 'B', 'quick', 'scenario_commands.ps1', '-Universe', '-Universe', 3.0, 3.0),
    @('rocket-flight', 'B', 'quick', 'scenario_rocket.ps1', '-Flight', '-Flight', 6.0, 6.0),
    @('smoke-2', 'A', 'full', 'scenario_smoke.ps1', '', '', 0, 2.5),
    @('storage-noreconcile', 'A', 'full', 'scenario_storage.ps1', '', '-NoStorageReconcile', 0, 5.0),
    @('netsync', 'A', 'full', 'scenario_netsync.ps1', '', '-RunMinutes 5', 0, 7.5),
    @('netsync-resync-off', 'A', 'full', 'scenario_netsync.ps1', '', '-Resync off -Inject', 0, 14.0),
    @('netsync-resync-on', 'A', 'full', 'scenario_netsync.ps1', '', '-Resync on -Inject', 0, 14.0),
    @('universe-listen', 'B', 'full', 'scenario_universe.ps1', '', '', 0, 7.5),
    @('claim-ui', 'B', 'full', 'scenario_claim_ui.ps1', '', '', 0, 5.0),
    @('claim-ui-server', 'B', 'full', 'scenario_claim_ui.ps1', '', '-Server', 0, 5.0),
    @('immigration-listen', 'B', 'full', 'scenario_immigration.ps1', '', '', 0, 7.0),
    @('host-flow', 'B', 'full', 'scenario_host_flow.ps1', '', '-Style Mixed', 0, 5.0),
    @('host-flow-server', 'B', 'full', 'scenario_host_flow.ps1', '', '-Server -Style Classic', 0, 5.0),
    @('three-players', 'B', 'full', 'scenario_three_players.ps1', '', '', 0, 22.0)
) | ForEach-Object { [pscustomobject]@{ Id = $_[0]; Bed = $_[1]; Level = $_[2]; Script = $_[3]; Quick = $_[4]; Full = $_[5]; EstQuick = $_[6]; EstFull = $_[7] } }

$onlyIds = @($Only -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$skipIds = @($Skip -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$plan = @($suite | Where-Object {
        ($Bed -eq 'all' -or $_.Bed -eq $Bed) -and ($Level -eq 'full' -or $_.Level -eq 'quick') -and
        ($onlyIds.Count -eq 0 -or $onlyIds -contains $_.Id) -and -not ($skipIds -contains $_.Id) })
foreach ($id in $onlyIds + $skipIds) { if (-not ($suite | Where-Object { $_.Id -eq $id })) { "unknown scenario id '$id' (ids: $(($suite | ForEach-Object Id) -join ', '))"; exit 2 } }
$estimate = 0.0
"PLAN bed=$Bed level=$Level root=$root"
foreach ($s in $plan) {
    $scenarioArgs = if ($Level -eq 'full') { $s.Full } else { $s.Quick }
    $est = if ($Level -eq 'full') { $s.EstFull } else { $s.EstQuick }
    $estimate += $est
    "  {0,-20} bed {1}  ~{2,4:N1} min  {3} {4}" -f $s.Id, $s.Bed, $est, $s.Script, $scenarioArgs
}
"  estimated total {0:N0} min" -f $estimate
if ($List) { exit 0 }

$runDir = "$root\runs\quick-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + "-$Bed-$Level"
New-Item -ItemType Directory -Force $runDir | Out-Null
$klei = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Klei\OxygenNotIncluded'
$dll = "$klei\mods\Dev\ONI_Together_dev\ONI_Together.dll"
"BUILD dev mod sha256=" + $(if (Test-Path $dll) { (Get-FileHash $dll -Algorithm SHA256).Hash.ToLower() } else { 'missing' })
if (-not (Test-Path "$root\mods.json.original")) { "no $root\mods.json.original: run setup_188.ps1 first (it takes the pristine backup)"; exit 2 }
if (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue) { 'ONI is running: close it (or let the running scenario finish) first'; exit 2 }
$rows = @()
$t0 = Get-Date
foreach ($s in $plan) {
    $scenarioArgs = if ($Level -eq 'full') { $s.Full } else { $s.Quick }
    $log = "$runDir\$($s.Id).log"
    "=== {0} {1} {2} ({3:HH:mm:ss})" -f $s.Id, $s.Script, $scenarioArgs, (Get-Date)
    $start = Get-Date
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "$scripts\$($s.Script)") + @($scenarioArgs -split ' ' | Where-Object { $_ })
    & powershell.exe @argList 2>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath $log |
        Where-Object { $_ -match '^(FAIL |ABORT|RESULT|ARTIFACTS|  LOGERROR|  LOGCHECK unreadable|LOGCHECK .*new \[ERROR\])' }
    $code = $LASTEXITCODE
    $minutes = ((Get-Date) - $start).TotalMinutes
    $text = [IO.File]::ReadAllText($log)
    # Case-sensitive and at a line start: -match also took "results=0 rejected" from a COMMANDS line.
    $result = if ($text -cmatch '(?m)^RESULT[^\r\n]*') { $Matches[0] } else { 'no RESULT line' }
    $rows += [pscustomobject]@{ Id = $s.Id; Minutes = [Math]::Round($minutes, 1); Exit = $code
        Pass = ([regex]::Matches($text, '(?m)^PASS ')).Count; Fail = ([regex]::Matches($text, '(?m)^FAIL ')).Count; Result = $result }
    "--- {0}: exit={1} {2:N1} min pass={3} fail={4}" -f $s.Id, $code, $minutes, $rows[-1].Pass, $rows[-1].Fail
    if ($StopOnFail -and $code -ne 0) { "STOP after the first failure (-StopOnFail)"; break }
}
& "$scripts\oni_mods.ps1" -Mode restore
""
"SUMMARY bed=$Bed level=$Level total {0:N1} min, logs in $runDir" -f ((Get-Date) - $t0).TotalMinutes
$rows | Format-Table -AutoSize | Out-String -Width 200
$rows | Export-Csv "$runDir\summary.csv" -NoTypeInformation -Encoding UTF8
$failed = @($rows | Where-Object { $_.Exit -ne 0 })
"QUICK RESULT scenarios=$($rows.Count) failed=$($failed.Count)" + $(if ($failed.Count -gt 0) { ' (' + (($failed | ForEach-Object Id) -join ', ') + ')' } else { '' })
if ($failed.Count -gt 0) { exit 1 }
