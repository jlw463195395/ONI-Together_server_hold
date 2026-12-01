# Sync HUD (Shift+F3) and frame caps on 188, warehouse save. The host (-Server: dedicated) and the client turn the HUD on
# through the harness ("hud on", the same switch as Shift+F3); its text must show the title, the role's lines and sane
# values (host measured ticks/s, client traffic in, position updates, host clock offset on one machine); screenshots
# shot_hud_host.png / shot_hud_client.png (ScreenCapture, includes the IMGUI box). "hud off" / "hud toggle" switch it.
# Frame caps: "fps" on both (targetFrameRate, vSyncCount, refresh rate, focus), then netstats frameMs / serverTicksPerSec /
# position samples for -ProbeSeconds at 3x speed as launched, and again after "fps <TargetFps> 0" on the host (vsync off),
# unless -NoVsyncProbe. Quits both, restores mods.json; artifacts in <root>\runs\<time>-hud\.
param([int]$ProbeSeconds = 20, [switch]$Server, [switch]$NoVsyncProbe, [int]$TargetFps = 60, [string[]]$AllowErrorPattern = @())
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\oni_ctl.ps1"
$script:Failures = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { "PASS $Name :: $Detail" } else { $script:Failures++; "FAIL $Name :: $Detail" }
}
function Wait-Status([string]$Instance, [string]$Pattern, [int]$TimeoutSec) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $s = ''
    while ((Get-Date) -lt $deadline) {
        Assert-OniSingle
        $s = Invoke-Oni $Instance 'status' 20
        if ($s -match $Pattern) { return $s }
        Start-Sleep -Milliseconds 500
    }
    return $s
}
function Get-Numbers([string]$Line) { @([regex]::Matches($Line, '[-+]?\d+(\.\d+)?') | ForEach-Object { [double]$_.Value }) }
function Get-HudLines([string]$Result) {
    if ($Result -notmatch 'text=(.*)$') { return @() }
    return @($Matches[1] -split ' \| ')
}
function Show-Probe([string]$Tag) {
    foreach ($instance in 'host', 'client') { Invoke-Oni $instance "netstats $Tag" 30 | Out-Null }
    $h = Get-OniJson host "netstats_$Tag"; $c = Get-OniJson client "netstats_$Tag"
    $dupe = @($h.types | Where-Object { $_.dir -eq 'sent' -and $_.type -eq 'SyncVarPacket' -and $_.channel -match 'Unreliable' })
    "PROBE {0} host frameMs p50={1} p95={2} mean={3} ticks/s={4} unreliableSyncVar/s={5} | client frameMs p50={6} p95={7} samples/s={8} meanBufferMs={9}" -f $Tag,
        $h.frameMs.p50, $h.frameMs.p95, $h.frameMs.mean, $h.serverTicksPerSec, (($dupe | Measure-Object msgsPerSec -Sum).Sum),
        $c.frameMs.p50, $c.frameMs.p95, $c.entitySync.samplesPerSec, $c.entitySync.meanBufferMs
}

"MODE server=$Server probe=${ProbeSeconds}s vsyncProbe=$(-not $NoVsyncProbe)"
$aborted = $false
Clear-OniTest
Start-OniLogWatch $AllowErrorPattern
Remove-Item "$script:OniRoot\host\harness\*", "$script:OniRoot\client\harness\*" -Force -ErrorAction SilentlyContinue
try {
    Start-OniInstance host -Server:$Server
    if (-not (Wait-OniReady host 90)) { throw 'host harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status host 'inSession=True.*inGame=True' 300
    if ($s -notmatch 'inGame=True') { throw 'host did not load the save and start the server' }
    $off = Invoke-Oni host 'hud' 20
    "HUD host before join: $off"
    Start-OniInstance client
    if (-not (Wait-OniReady client 90)) { throw 'client harness not ready within 90 s (dev mod not loaded?)' }
    $s = Wait-Status client 'client=InGame' 300
    if ($s -notmatch 'client=InGame') { throw 'client did not get into the game' }
    Invoke-Oni host 'toggle' 20 | Out-Null
    Wait-Status host 'paused=False' 30 | Out-Null
    Invoke-Oni host 'speed 2' 20 | Out-Null
    Start-Sleep -Seconds 5

    # --- HUD ---
    $hostOn = Invoke-Oni host 'hud on' 20; $clientOn = Invoke-Oni client 'hud on' 20
    Check 'hud on switches the HUD on (host, client)' ($hostOn -match 'visible=True' -and $clientOn -match 'visible=True') "$hostOn / $clientOn"
    Start-Sleep -Seconds 3
    $ht = Invoke-Oni host 'hud' 20; $ct = Invoke-Oni client 'hud' 20
    $hl = Get-HudLines $ht; $cl = Get-HudLines $ct
    "HUD host:"; $hl | ForEach-Object { "  $_" }
    "HUD client:"; $cl | ForEach-Object { "  $_" }
    Check 'host HUD: title, 8+ lines, no error' ($hl.Count -ge 8 -and $hl[0] -match 'Shift\+F3' -and $ht -notmatch 'Sync HUD:') "lines=$($hl.Count)"
    Check 'client HUD: title, 11 lines, no error' ($cl.Count -ge 11 -and $cl[0] -match 'Shift\+F3' -and $ct -notmatch 'Sync HUD:') "lines=$($cl.Count)"
    if ($hl.Count -ge 8 -and $cl.Count -ge 11) {
        $tick = Get-Numbers $hl[1]
        Check 'host HUD: configured TPS and measured ticks/s' ($tick.Count -ge 2 -and $tick[0] -gt 0 -and $tick[1] -gt 5 -and $tick[1] -le $tick[0] * 1.1) $hl[1]
        $in = Get-Numbers $cl[4]
        Check 'client HUD: traffic in > 0' ($in.Count -ge 2 -and $in[0] -gt 0 -and $in[1] -gt 0) $cl[4]
        $pos = Get-Numbers $cl[6]
        Check 'client HUD: position updates > 0, drawn 100-700 ms behind' ($pos.Count -ge 2 -and $pos[0] -gt 0 -and $pos[1] -ge 100 -and $pos[1] -le 700) $cl[6]
        $clock = Get-Numbers $cl[10]
        Check 'client HUD: host clock offset within 2 s on one machine' ($clock.Count -ge 1 -and [Math]::Abs($clock[$clock.Count - 1]) -le 2000) $cl[10]
    }
    "SHOT " + (Invoke-Oni host 'picker shot hud_host' 20)
    "SHOT " + (Invoke-Oni client 'picker shot hud_client' 20)
    Start-Sleep -Seconds 2
    $t1 = Invoke-Oni client 'hud off' 20; $t2 = Invoke-Oni client 'hud'
    $t3 = Invoke-Oni client 'hud toggle' 20; $t4 = Invoke-Oni client 'hud toggle' 20
    Check 'hud off / toggle / toggle' ($t1 -match 'visible=False' -and $t2 -match 'visible=False' -and $t3 -match 'visible=True' -and $t4 -match 'visible=False') "$t1; $t3; $t4"
    Invoke-Oni host 'hud off' 20 | Out-Null

    # --- frame caps ---
    "FPS host: " + (Invoke-Oni host 'fps' 20)
    "FPS client: " + (Invoke-Oni client 'fps' 20)
    foreach ($instance in 'host', 'client') { Invoke-Oni $instance 'netstats reset' 20 | Out-Null }
    Start-Sleep -Seconds $ProbeSeconds
    Show-Probe 'caps1'
    if (-not $NoVsyncProbe) {
        "FPS host vsync off: " + (Invoke-Oni host "fps $TargetFps 0" 20)
        foreach ($instance in 'host', 'client') { Invoke-Oni $instance 'netstats reset' 20 | Out-Null }
        Start-Sleep -Seconds $ProbeSeconds
        Show-Probe 'caps2'
        "FPS host after: " + (Invoke-Oni host 'fps' 20)
    }
}
catch {
    $aborted = $true
    "ABORT at line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"
    Stop-OniTest $_.Exception.Message
}
finally {
    if (-not $aborted) {
        Invoke-Oni client 'quit' 15 | Out-Null
        Start-Sleep -Seconds 3
        Invoke-Oni host 'quit' 15 | Out-Null
        $deadline = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $deadline -and (Get-Process OxygenNotIncluded -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
        Stop-OniProcesses
        & "$script:OniRoot\scripts\oni_mods.ps1" -Mode restore
    }
    else { $script:Failures++ }
    $run = "$script:OniRoot\runs\" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-hud'
    New-Item -ItemType Directory -Force $run | Out-Null
    foreach ($instance in 'host', 'client') {
        Copy-Item "$script:OniRoot\$instance\harness" "$run\$instance-harness" -Recurse -ErrorAction SilentlyContinue
        Copy-Item "$script:OniRoot\$instance\Player.log" "$run\$instance-Player.log" -ErrorAction SilentlyContinue
    }
    "ARTIFACTS $run"
    Assert-OniLogClean
    "RESULT failures=$script:Failures aborted=$aborted"
    if ($aborted -or $script:Failures -gt 0) { exit 1 }
}
