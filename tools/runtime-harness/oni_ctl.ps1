# Dot-source me. File-based control of the TestHarness in E:\oni-test\<instance>\harness.
$script:OniRoot = 'D:\oni-test'

function Get-OniResultLines([string]$Instance) {
    $path = "$script:OniRoot\$Instance\harness\results.txt"
    if (-not (Test-Path $path)) { return @() }
    $stream = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
    try { $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8); $text = $reader.ReadToEnd() } finally { $stream.Dispose() }
    return @($text -split "`n" | Where-Object { $_.Trim() -ne '' })
}

function Wait-OniResult([string]$Instance, [string]$Pattern, [int]$After = 0, [int]$TimeoutSec = 60) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $lines = Get-OniResultLines $Instance
        for ($i = $After; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match $Pattern) { return $lines[$i] }
        }
        Start-Sleep -Milliseconds 400
    }
    return "TIMEOUT waiting for /$Pattern/ on $Instance"
}

function Invoke-Oni([string]$Instance, [string]$Command, [int]$TimeoutSec = 30) {
    $before = (Get-OniResultLines $Instance).Count
    $path = "$script:OniRoot\$Instance\harness\commands.txt"
    [IO.File]::AppendAllText($path, $Command + "`n", (New-Object Text.UTF8Encoding($false)))
    $escaped = [regex]::Escape($Command)
    return Wait-OniResult $Instance "\] $escaped =>" $before $TimeoutSec
}

function Get-OniJson([string]$Instance, [string]$Name) {
    $path = "$script:OniRoot\$Instance\harness\$Name.json"
    if (Test-Path $path) { return Get-Content $path -Raw | ConvertFrom-Json }
    return $null
}
