$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dotnetDir = "$env:LOCALAPPDATA\Microsoft\dotnet"
$dotnet = Join-Path $dotnetDir "dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" } else { $env:DOTNET_ROOT = $dotnetDir }

Write-Host "Starting Cloud Relay (http://127.0.0.1:8787)..."
Start-Process powershell -ArgumentList "-NoExit", "-Command", "cd '$root'; npm run build:cloud; npm run dev:cloud"

Write-Host "Starting Windows Routines Engine + Tray (http://127.0.0.1:48321)..."
Start-Process powershell -ArgumentList "-NoExit", "-Command", "cd '$root'; `$env:DOTNET_ROOT='$dotnetDir'; & '$dotnet' run --project 'apps\windows-engine\src\Routines.Host\Routines.Host.csproj'"

Write-Host "Starting Samsung-Style Control Center UI (http://127.0.0.1:5173)..."
Start-Process powershell -ArgumentList "-NoExit", "-Command", "cd '$root'; npm run dev:ui"
