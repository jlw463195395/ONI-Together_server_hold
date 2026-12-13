<#
.SYNOPSIS
    Safely migrates a colony save + Quick SL checkpoints into a dedicated server --run-home directory.
.DESCRIPTION
    Copies <colony>.sav (plus optional .png) and oni_together_checkpoints/ into <ServerDir>/Documents/Klei/OxygenNotIncluded/save_files/<colony>/
    WITHOUT copying player_key.txt (so the dedicated server never inherits a personal player identity).
    Inspects both the .sav payload (decompressed) and checkpoint sidecars for legacy 'steam:' player keys and
    warns the operator if any exist.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SourceSave,

    [Parameter(Mandatory = $true)]
    [string]$ServerDir,

    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$resolvedServerDir = [System.IO.Path]::GetFullPath($ServerDir)

# Safety guard: never write into personal Documents\Klei\OxygenNotIncluded!
$personalDocs = [Environment]::GetFolderPath("MyDocuments")
if (-not [string]::IsNullOrWhiteSpace($personalDocs)) {
    $protectedKlei = [System.IO.Path]::GetFullPath((Join-Path $personalDocs "Klei\OxygenNotIncluded"))
    if ($resolvedServerDir.Equals($protectedKlei, [System.StringComparison]::OrdinalIgnoreCase) -or
        $resolvedServerDir.StartsWith($protectedKlei + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to write into personal Klei profile '$protectedKlei'. Choose a dedicated -ServerDir."
    }
}

$resolvedSrc = [System.IO.Path]::GetFullPath($SourceSave)
$savFile = ""
if (Test-Path -LiteralPath $resolvedSrc -PathType Leaf) {
    if (-not $resolvedSrc.EndsWith(".sav", [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "SourceSave '$resolvedSrc' is not a .sav file."
    }
    $savFile = $resolvedSrc
}
elseif (Test-Path -LiteralPath $resolvedSrc -PathType Container) {
    $candidates = @(Get-ChildItem -LiteralPath $resolvedSrc -Filter "*.sav" -File |
        Sort-Object LastWriteTimeUtc -Descending)
    if ($candidates.Count -eq 0) {
        throw "No .sav file found directly in directory '$resolvedSrc'."
    }
    $savFile = $candidates[0].FullName
}
else {
    throw "SourceSave path not found: '$resolvedSrc'"
}

$srcDir = Split-Path -Path $savFile -Parent
$colonyName = [System.IO.Path]::GetFileNameWithoutExtension($savFile)
# Canonical Windows OniMoono --run-home Klei save_files directory:
# RunHome redirects MyDocuments -> <ServerDir>\Documents, so SaveLoader.GetSavePrefix() is
# <ServerDir>\Documents\Klei\OxygenNotIncluded\save_files\.
$destSaveRoot = Join-Path $resolvedServerDir "Documents\Klei\OxygenNotIncluded\save_files"
$destColonyDir = Join-Path $destSaveRoot $colonyName
$destSavPath = Join-Path $destColonyDir ([System.IO.Path]::GetFileName($savFile))

if ((Test-Path -LiteralPath $destSavPath) -and -not $Force) {
    throw "Destination save already exists at '$destSavPath'. Re-run with -Force to overwrite."
}

New-Item -ItemType Directory -Path $destColonyDir -Force | Out-Null
Copy-Item -LiteralPath $savFile -Destination $destSavPath -Force
Write-Host "[migrate_save] Copied save -> $destSavPath"

$srcPng = [System.IO.Path]::ChangeExtension($savFile, ".png")
if (Test-Path -LiteralPath $srcPng) {
    Copy-Item -LiteralPath $srcPng -Destination ([System.IO.Path]::ChangeExtension($destSavPath, ".png")) -Force
}

# Copy oni_together_checkpoints/ while explicitly excluding player_key.txt anywhere.
$srcCheckpoints = Join-Path $srcDir "oni_together_checkpoints"
$copiedCheckpoints = 0
if (Test-Path -LiteralPath $srcCheckpoints -PathType Container) {
    $destCheckpoints = Join-Path $destColonyDir "oni_together_checkpoints"
    New-Item -ItemType Directory -Path $destCheckpoints -Force | Out-Null
    foreach ($item in (Get-ChildItem -LiteralPath $srcCheckpoints -File)) {
        if ($item.Name -ieq "player_key.txt") {
            Write-Host "[migrate_save] Skipped personal identity file: $($item.FullName)"
            continue
        }
        Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $destCheckpoints $item.Name) -Force
        $copiedCheckpoints++
    }
    Write-Host "[migrate_save] Copied $copiedCheckpoints checkpoint file(s) -> $destCheckpoints"
}

# Verify player_key.txt was NOT copied into ServerDir or colony folder.
$forbiddenKeys = @(
    (Join-Path $destColonyDir "player_key.txt"),
    (Join-Path $resolvedServerDir "player_key.txt")
)
foreach ($fk in $forbiddenKeys) {
    if (Test-Path -LiteralPath $fk) {
        Write-Warning "[migrate_save] Found unexpected '$fk' in server directory! Remove personal player_key.txt before hosting."
    }
}

# Inspect .sav (raw + zlib-decompressed body) and sidecar JSONs for legacy 'steam:' keys.
function Find-SteamKeysInBytes {
    param([byte[]]$Bytes)
    $found = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if ($null -eq $Bytes -or $Bytes.Length -eq 0) { return $found }
    $ascii = [System.Text.Encoding]::ASCII.GetString($Bytes)
    foreach ($m in [System.Text.RegularExpressions.Regex]::Matches($ascii, 'steam:[0-9]{5,25}')) {
        [void]$found.Add($m.Value)
    }
    return $found
}

function Try-DecompressOniSaveBody {
    param([byte[]]$FileBytes)
    # Locate zlib header (0x78 0x01 / 0x78 0x5E / 0x78 0x9C / 0x78 0xDA) after the JSON header.
    $limit = [Math]::Min($FileBytes.Length - 6, 512 * 1024)
    for ($i = 16; $i -lt $limit; $i++) {
        if ($FileBytes[$i] -eq 0x78 -and ($FileBytes[$i + 1] -eq 0x9C -or $FileBytes[$i + 1] -eq 0x01 -or $FileBytes[$i + 1] -eq 0x5E -or $FileBytes[$i + 1] -eq 0xDA)) {
            try {
                $offset = $i + 2
                $length = $FileBytes.Length - $offset
                $ms = [System.IO.MemoryStream]::new($FileBytes, $offset, $length)
                try {
                    $ds = [System.IO.Compression.DeflateStream]::new($ms, [System.IO.Compression.CompressionMode]::Decompress)
                    try {
                        $out = [System.IO.MemoryStream]::new()
                        try {
                            $ds.CopyTo($out)
                            if ($out.Length -gt 1024) {
                                return ,$out.ToArray()
                            }
                        }
                        finally { $out.Dispose() }
                    }
                    finally { $ds.Dispose() }
                }
                finally { $ms.Dispose() }
            }
            catch {}
        }
    }
    return $null
}

$steamKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
try {
    $rawBytes = [System.IO.File]::ReadAllBytes($destSavPath)
    foreach ($k in (Find-SteamKeysInBytes -Bytes $rawBytes)) { [void]$steamKeys.Add($k) }
    $decompressed = Try-DecompressOniSaveBody -FileBytes $rawBytes
    if ($null -ne $decompressed) {
        foreach ($k in (Find-SteamKeysInBytes -Bytes $decompressed)) { [void]$steamKeys.Add($k) }
    }
}
catch {
    Write-Warning "[migrate_save] Could not inspect .sav for steam: keys: $($_.Exception.Message)"
}

$destCpDir = Join-Path $destColonyDir "oni_together_checkpoints"
if (Test-Path -LiteralPath $destCpDir) {
    foreach ($sidecar in (Get-ChildItem -LiteralPath $destCpDir -Filter "*.json" -File)) {
        try {
            $txt = Get-Content -LiteralPath $sidecar.FullName -Raw
            foreach ($m in [System.Text.RegularExpressions.Regex]::Matches($txt, 'steam:[0-9]{5,25}')) {
                [void]$steamKeys.Add($m.Value)
            }
        }
        catch {}
    }
}

if ($steamKeys.Count -gt 0) {
    Write-Warning ("[migrate_save] Detected {0} legacy 'steam:' player key(s) in migrated save/checkpoints: {1}" -f $steamKeys.Count, (($steamKeys | Sort-Object) -join ", "))
    Write-Warning "[migrate_save] Note: Direct LAN/dedicated clients authenticate with persistent 'guid:' keys. Steam-owned homes will not auto-bind to LAN 'guid:' players unless reclaimed or migrated."
}
else {
    Write-Host "[migrate_save] Legacy 'steam:' key scan: clean (0 steam: keys found)."
}

Write-Host "[migrate_save] Done! To pin this colony in dedicated_server.json, set `"SavePath`": `"$colonyName`"."
