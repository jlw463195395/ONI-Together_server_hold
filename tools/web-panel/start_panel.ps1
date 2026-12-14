<#
.SYNOPSIS
    Starts the ONI Together Dedicated Server Web Control Panel on Windows (188).
.DESCRIPTION
    Ensures production build artifacts exist, sets DATA_DIR and bind host/port, and runs Node 24 server/dist/index.js.
#>
[CmdletBinding()]
param(
    [string]$DataDir = "D:\oni-dedicated\panel-data",
    [string]$BindHost = "0.0.0.0",
    [int]$Port = 18080,
    [string]$AdminPassword = "",
    [switch]$Rebuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$panelDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $panelDir
try {
    $nodeVer = & node -v
    Write-Host "[WebPanel] Node.js: $nodeVer"

    if (-not (Test-Path -LiteralPath (Join-Path $panelDir "node_modules"))) {
        Write-Host "[WebPanel] Installing backend dependencies..."
        & npm install --no-audit --no-fund
    }
    if (-not (Test-Path -LiteralPath (Join-Path $panelDir "client\node_modules"))) {
        Write-Host "[WebPanel] Installing frontend dependencies..."
        & npm --prefix client install --no-audit --no-fund
    }

    $serverDist = Join-Path $panelDir "server\dist\src\index.js"
    $clientDist = Join-Path $panelDir "client\dist\index.html"
    if ($Rebuild -or -not (Test-Path -LiteralPath $serverDist) -or -not (Test-Path -LiteralPath $clientDist)) {
        Write-Host "[WebPanel] Building production server + client..."
        & npm run build
    }

    $env:NODE_ENV = "production"
    $env:DATA_DIR = $DataDir
    $env:PANEL_HOST = $BindHost
    $env:PANEL_PORT = [string]$Port
    if (-not [string]::IsNullOrWhiteSpace($AdminPassword)) {
        $env:PANEL_ADMIN_PASSWORD = $AdminPassword
    }

    Write-Host "[WebPanel] Launching ONI Together Web Panel on http://${BindHost}:${Port} (DATA_DIR=$DataDir)..."
    & node server/dist/src/index.js
}
finally {
    Pop-Location
}
