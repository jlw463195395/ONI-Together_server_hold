# Dot-source after oni_ctl.ps1: helpers for scenarios with several clients (scenario_three_players.ps1,
# scenario_soak.ps1). Instances are folder names under the test root (host, client, client2, ...; setup_188.ps1 -Instance).
# The scenario defines Check (and $script:Failures) itself, as every scenario does.

function Get-Field([string]$Line, [string]$Name) { if ($Line -match "$Name=(\S+)") { return $Matches[1] }; return '' }
# One-shot environment for the next launch of $Instance (read and renamed by launch_instance.ps1).
function Set-OniEnv([string]$Instance, [hashtable]$Vars) {
    $lines = @($Vars.GetEnumerator() | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value })
    [IO.File]::WriteAllLines("$script:OniRoot\$Instance\env.txt", $lines, (New-Object Text.UTF8Encoding($false)))
}
# -Recurse: a subfolder left in harness\ made Remove-Item fail and commands.txt survive.
function Clear-OniHarness([string]$Instance) {
    Remove-Item "$script:OniRoot\$Instance\harness\*", "$script:OniRoot\$Instance\env.txt" -Recurse -Force -ErrorAction SilentlyContinue
}
function Wait-Status([string]$Instance, [string]$Pattern, [int]$TimeoutSec) {
    $t0 = Get-Date; $deadline = $t0.AddSeconds($TimeoutSec); $s = ''
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $s = Invoke-Oni $Instance 'status' 20
        if ($s -match $Pattern) { break }
        Start-Sleep -Milliseconds 500
    }
    return @{ Status = $s; Seconds = ((Get-Date) - $t0).TotalSeconds; Ok = ($s -match $Pattern) }
}
# Runs $Command until $Until accepts the JSON it wrote ($File.json).
function Wait-Json([string]$Instance, [string]$Command, [string]$File, [scriptblock]$Until, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ($true) {
        Assert-OniSingle
        $line = Invoke-Oni $Instance $Command 20
        $json = Get-OniJson $Instance $File
        if ($null -ne $json -and (& $Until $json)) { return @{ Ok = $true; Json = $json; Line = $line } }
        if ((Get-Date) -gt $deadline) { return @{ Ok = $false; Json = $json; Line = $line } }
        Start-Sleep -Seconds 1
    }
}
function Wait-Claims([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) { Wait-Json $Instance "claims $Name" "claims_$Name" $Until $TimeoutSec }
function Wait-Picker([string]$Instance, [string]$Name, [scriptblock]$Until, [int]$TimeoutSec) { Wait-Json $Instance "picker state $Name" "picker_$Name" $Until $TimeoutSec }
function Get-Home($Json, [int]$World) { return @($Json.homes | Where-Object { $_.world -eq $World }) | Select-Object -First 1 }
function Show-Home($Entry) { if ($null -eq $Entry) { return 'missing' }; "w{0} {1} pod={2} dupes={3} discovered={4} founded={5} owner={6}" -f $Entry.world, $Entry.worldName, $Entry.pod, $Entry.dupes, $Entry.discovered, $Entry.founded, $Entry.owner }
function Get-Dupes([string]$Instance, [string]$Name) {
    Invoke-Oni $Instance "dupes $Name" 30 | Out-Null
    $json = Get-OniJson $Instance "dupes_$Name"
    if ($null -eq $json) { return @() }
    return @($json)
}
function Get-WorldDupes($Dupes, [int]$World) { return @($Dupes | Where-Object { $null -ne $_ -and $_.world -eq $World }) }
function Get-NetIds($Dupes) { return ((@($Dupes | ForEach-Object { $_.netId }) | Sort-Object) -join ',') }
function Get-Worlds([string]$Instance, [string]$Name) {
    $line = Invoke-Oni $Instance "worlds $Name" 30
    $json = Get-OniJson $Instance "worlds_$Name"
    $width = if ($null -ne $json -and $json.grid -match '^(\d+)x') { [int]$Matches[1] } else { 0 }
    return @{ Line = ($line -replace '^.*=> \S+ ', ''); List = @(if ($null -ne $json) { $json.worlds }); Width = $width }
}
function Get-World($List, [int]$World) { return @($List | Where-Object { $_.world -eq $World }) | Select-Object -First 1 }
function Get-Discovered($List) { return ((@($List | Where-Object { $_.discovered } | ForEach-Object { [int]$_.world }) | Sort-Object) -join ',') }
# A client's homes are the host's last snapshot: owner, discovered, pod, founded and colony must agree.
function Compare-Claims($HostJson, $ClientJson) {
    $diffs = @()
    foreach ($h in @($HostJson.homes)) {
        $c = Get-Home $ClientJson ([int]$h.world)
        if ($null -eq $c) { $diffs += "w$($h.world) missing"; continue }
        foreach ($f in 'owner', 'discovered', 'pod', 'founded', 'colony') { if ("$($h.$f)" -ne "$($c.$f)") { $diffs += "w$($h.world).$f host=$($h.$f) other=$($c.$f)" } }
    }
    if (@($ClientJson.homes).Count -ne @($HostJson.homes).Count) { $diffs += "homes host=$(@($HostJson.homes).Count) other=$(@($ClientJson.homes).Count)" }
    return $diffs
}
function Get-XY([int]$Cell, [int]$Width) { return @(($Cell % $Width), [int][Math]::Floor($Cell / $Width)) }
# NewBaseScreen-style arrival is (pod x + i + 1, pod y); the crew may have taken a few steps since.
function Test-NearPod($Dupes, $WorldEntry, [int]$Width, [int]$Dx = 8, [int]$Dy = 4) {
    if ($Width -le 0 -or $null -eq $WorldEntry -or @($WorldEntry.podCells).Count -eq 0 -or @($Dupes).Count -eq 0) { return $false }
    $pod = Get-XY ([int]@($WorldEntry.podCells)[0]) $Width
    foreach ($d in $Dupes) {
        $p = Get-XY ([int]$d.cell) $Width
        if ([Math]::Abs($p[0] - $pod[0]) -gt $Dx -or [Math]::Abs($p[1] - $pod[1]) -gt $Dy) { return $false }
    }
    return $true
}

# --- processes and memory ---------------------------------------------------------------------------------------------
function Get-OniProc([string]$Instance) {
    $exe = "$script:OniRoot\$Instance\OxygenNotIncluded.exe"
    return @(Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) | Select-Object -First 1
}
# Working set, private bytes (commit), handles, threads and CPU seconds of $Instance's game process; $null when it is not running.
function Get-OniProcStats([string]$Instance) {
    $p = Get-OniProc $Instance
    if ($null -eq $p) { return $null }
    $p.Refresh()
    return @{ Pid = $p.Id; WsMB = [Math]::Round($p.WorkingSet64 / 1MB); PrivateMB = [Math]::Round($p.PrivateMemorySize64 / 1MB); PeakWsMB = [Math]::Round($p.PeakWorkingSet64 / 1MB)
        Handles = $p.HandleCount; Threads = $p.Threads.Count; CpuSec = [Math]::Round($p.TotalProcessorTime.TotalSeconds) }
}
# Machine memory from CIM (locale-independent): available physical memory and commit headroom (RAM + page file).
function Get-OniMemory {
    $os = Get-CimInstance Win32_OperatingSystem
    return @{ AvailMB = [Math]::Round($os.FreePhysicalMemory / 1KB); CommitFreeMB = [Math]::Round($os.FreeVirtualMemory / 1KB); CommitLimitMB = [Math]::Round($os.TotalVirtualMemorySize / 1KB)
        DiskFreeGB = [Math]::Round((Get-PSDrive D).Free / 1GB, 1) }
}
function Format-OniMemory([string[]]$Instances) {
    $m = Get-OniMemory
    $parts = foreach ($i in $Instances) { $s = Get-OniProcStats $i; if ($null -ne $s) { "{0} ws={1} priv={2} handles={3}" -f $i, $s.WsMB, $s.PrivateMB, $s.Handles } }
    return ("MEM avail={0}MB commitFree={1}/{2}MB diskFree={3}GB | {4}" -f $m.AvailMB, $m.CommitFreeMB, $m.CommitLimitMB, $m.DiskFreeGB, (@($parts) -join ' | '))
}
# Before launching one more instance: a game instance commits about 5-6 GB (16-world universe; the page file can hold what
# RAM cannot), so too little commit headroom means the new instance (or another one) would crash. Throws below
# $MinCommitGB; only warns when physical memory is short (paging slows the run, it does not break it).
function Assert-OniMemory([string]$Instance, [int]$MinCommitGB) {
    $m = Get-OniMemory
    "MEMGATE before ${Instance}: avail={0}MB commitFree={1}MB (need {2} GB) diskFree={3}GB" -f $m.AvailMB, $m.CommitFreeMB, $MinCommitGB, $m.DiskFreeGB
    if ($m.AvailMB -lt 4096) { "WARN less than 4 GB of physical memory available before $Instance; expect paging" }
    if ($MinCommitGB -gt 0 -and $m.CommitFreeMB -lt $MinCommitGB * 1024) { throw ("not enough commit headroom for {0}: {1} MB free, {2} GB needed (close other programs or use fewer clients)" -f $Instance, $m.CommitFreeMB, $MinCommitGB) }
}
function Wait-OniExit([string]$Instance, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline -and $null -ne (Get-OniProc $Instance)) { Start-Sleep -Seconds 1 }
    return $null -eq (Get-OniProc $Instance)
}
# Ends one instance: "quit" through its harness (unless -Hard), then kills what is left of it (its Restarter.exe first:
# it would start the same instance again).
function Stop-OniInstance([string]$Instance, [switch]$Hard, [int]$TimeoutSec = 60) {
    if (-not $Hard) {
        Invoke-Oni $Instance 'quit' 15 | Out-Null
        if (Wait-OniExit $Instance $TimeoutSec) { return 'quit' }
    }
    $dir = "$script:OniRoot\$Instance\"
    foreach ($name in 'Restarter', 'OxygenNotIncluded') {
        Get-Process $name -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($dir, [StringComparison]::OrdinalIgnoreCase) } |
            ForEach-Object { "force stopping $Instance $name pid=$($_.Id)"; Stop-Process -Id $_.Id -Force }
    }
    [void](Wait-OniExit $Instance 15)
    return $(if ($Hard) { 'killed' } else { 'quit timed out, killed' })
}
# Starts $Instance as a client (one-shot $LaunchEnv first) and waits until it is in the game. Prints the launch lines;
# the outcome goes to $script:LastClient = @{ Ok; Seconds; Status; Why } (a return value would be mixed with the lines).
function Start-OniClient([string]$Instance, [hashtable]$LaunchEnv = @{}, [int]$TimeoutSec = 600, [int]$MinCommitGB = 0) {
    $t0 = Get-Date
    $script:LastClient = @{ Ok = $false; Seconds = 0; Status = ''; Why = "$Instance not started" }
    Assert-OniMemory $Instance $MinCommitGB
    Clear-OniHarness $Instance
    if ($LaunchEnv.Count -gt 0) { Set-OniEnv $Instance $LaunchEnv }
    Start-OniInstance $Instance
    if (-not (Wait-OniReady $Instance 90)) { $script:LastClient = @{ Ok = $false; Seconds = ((Get-Date) - $t0).TotalSeconds; Status = ''; Why = "$Instance harness not ready within 90 s" }; return }
    $c = Wait-Status $Instance 'client=InGame' $TimeoutSec
    $script:LastClient = @{ Ok = $c.Ok; Seconds = ((Get-Date) - $t0).TotalSeconds; Status = $c.Status; Why = $(if ($c.Ok) { '' } else { "$Instance did not get into the game" }) }
}

# --- comparisons over every instance ----------------------------------------------------------------------------------
# "toggle" on $Who (the space bar); every instance in $Instances must report paused=$Expect within 10 s.
function Test-ToggleAll([string]$Who, [string]$Expect, [string[]]$Instances) {
    $t0 = Get-Date
    Invoke-Oni $Who 'toggle' 20 | Out-Null
    $deadline = $t0.AddSeconds(10); $states = @{}
    while ((Get-Date) -lt $deadline) {
        foreach ($i in $Instances) { $states[$i] = Invoke-Oni $i 'status' 20 }
        if (@($Instances | Where-Object { (Get-Field $states[$_] 'paused') -ne $Expect }).Count -eq 0) { break }
        Start-Sleep -Milliseconds 300
    }
    $ok = @($Instances | Where-Object { (Get-Field $states[$_] 'paused') -ne $Expect }).Count -eq 0
    $detail = ($Instances | ForEach-Object { "{0} paused={1} pauses={2}" -f $_, (Get-Field $states[$_] 'paused'), (Get-Field $states[$_] 'pauses') }) -join '; '
    return @{ Ok = $ok; Detail = ("{0} toggle -> paused={1}: +{2:N1}s {3}" -f $Who, $Expect, ((Get-Date) - $t0).TotalSeconds, $detail) }
}
# Every instance dumps its networked objects (entities e$Tag); $Ref (the host) is diffed against each other instance;
# -ClientPairs also diffs the clients with each other. entdiff treats its first file as the authority (a carried item
# only in the first dump is "in flight", only in the second it diverges), so client pairs are information, not checks.
function Invoke-EntDiffAll([string]$Ref, [string[]]$Others, [string]$Tag, [switch]$ClientPairs) {
    foreach ($i in @($Ref) + @($Others)) { Invoke-Oni $i "entities e$Tag" 180 | Out-Null }
    $pairs = @($Others | ForEach-Object { , @($Ref, $_, $true) })
    if ($ClientPairs) { for ($a = 0; $a -lt $Others.Count; $a++) { for ($b = $a + 1; $b -lt $Others.Count; $b++) { $pairs += , @($Others[$a], $Others[$b], $false) } } }
    $results = @()
    foreach ($pair in $pairs) {
        $a = $pair[0]; $b = $pair[1]; $name = "${a}_${b}_$Tag"
        Invoke-Oni $b "entdiff $script:OniRoot\$a\harness\entities_e$Tag.json $script:OniRoot\$b\harness\entities_e$Tag.json $name 150" 240 | Out-Null
        $report = "$script:OniRoot\$b\harness\entdiff_$name.txt"
        $lines = if (Test-Path $report) { @(Get-Content $report) } else { @() }
        $first = if ($lines.Count -gt 0) { $lines[0] } else { "ENTDIFF $name missing" }
        $results += @{ A = $a; B = $b; Check = $pair[2]; Divergent = $(if ($first -match 'divergent=(\d+)') { [int]$Matches[1] } else { -1 })
            Internal = [int](Get-Field $first 'internal'); InFlight = [int](Get-Field $first 'inFlight'); Matched = [int](Get-Field $first 'matched'); Summary = $first
            Lines = @($lines | Where-Object { $_ -match '^  (PREFAB|STORAGE)' } | Select-Object -First 12) }
    }
    return $results
}
# Census by prefab of $Ref and $Other (taken by the caller with "census c$Tag"); returns the DIFF lines and the id counts.
function Compare-CensusPair([string]$Ref, [string]$Other, [string]$Tag) {
    $h = Get-OniJson $Ref "census_c$Tag"; $k = Get-OniJson $Other "census_c$Tag"
    if ($null -eq $h -or $null -eq $k) { return @{ RefIds = -1; OtherIds = -1; Diffs = @('census missing') } }
    $names = @($h.prefabs.PSObject.Properties.Name) + @($k.prefabs.PSObject.Properties.Name) | Sort-Object -Unique
    $diffs = @(foreach ($n in $names) {
        $hv = 0; $kv = 0
        if ($h.prefabs.$n) { $hv = $h.prefabs.$n[0] }
        if ($k.prefabs.$n) { $kv = $k.prefabs.$n[0] }
        if ($hv -ne $kv) { "{0} {1}={2} {3}={4}" -f $n, $Ref, $hv, $Other, $kv }
    })
    return @{ RefIds = [int]$h.ids; OtherIds = [int]$k.ids; Diffs = $diffs }
}
# Cell digests on $Ref and every other instance (paused by the caller), then celldiff $Ref vs each; JSON per instance.
function Invoke-CellDiffAll([string]$Ref, [string[]]$Others, [string]$Tag) {
    $before = @{}
    foreach ($i in @($Ref) + @($Others)) { $before[$i] = (Get-OniResultLines $i).Count; Invoke-Oni $i "cells k$Tag" 20 | Out-Null }
    foreach ($i in @($Ref) + @($Others)) { [void](Wait-OniResult $i "cells k$Tag (done|FAILED)" $before[$i] 180) }
    $out = @{}
    foreach ($o in $Others) {
        $line = Invoke-Oni $o "celldiff $script:OniRoot\$Ref\harness\cells_k$Tag.json $script:OniRoot\$o\harness\cells_k$Tag.json k${o}$Tag 10" 180
        $out[$o] = @{ Line = ($line -replace '^.*=> ', ''); Json = (Get-OniJson $o "celldiff_k${o}$Tag") }
    }
    return $out
}

# --- CSV ------------------------------------------------------------------------------------------------------------
function Format-OniCsvValue($Value) {
    if ($null -eq $Value) { return '' }
    $s = if ($Value -is [double] -or $Value -is [single] -or $Value -is [decimal]) { $Value.ToString('0.###', [Globalization.CultureInfo]::InvariantCulture) } else { "$Value" }
    if ($s -match '[",\r\n]') { return '"' + $s.Replace('"', '""') + '"' }
    return $s
}
# Appends one row ([ordered] hashtable; the first row of a file writes the header from its keys).
function Add-OniCsvRow([string]$Path, $Row) {
    $enc = New-Object Text.UTF8Encoding($false)
    if (-not (Test-Path $Path)) { [IO.File]::AppendAllText($Path, ((@($Row.Keys) | ForEach-Object { Format-OniCsvValue $_ }) -join ',') + "`r`n", $enc) }
    [IO.File]::AppendAllText($Path, ((@($Row.Values) | ForEach-Object { Format-OniCsvValue $_ }) -join ',') + "`r`n", $enc)
}
