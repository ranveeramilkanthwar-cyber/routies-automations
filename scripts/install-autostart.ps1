$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
$hostDll = Join-Path $root "apps\windows-engine\publish\host\Routines.Host.dll"
$relayJs = Join-Path $root "apps\cloud-relay\dist\adapters\nodeServer.js"

$startupDir = [Environment]::GetFolderPath("Startup")
$cmdPath = Join-Path $startupDir "RoutinesAutomations.cmd"
$content = @"
@echo off
cd /d "$root"
start "" /B node "$relayJs"
start "" /B "$dotnet" "$hostDll"
"@
Set-Content -Path $cmdPath -Value $content -Encoding ASCII
Write-Host "Registered auto-start launcher at: $cmdPath"
Write-Host "Control Center will be available automatically at http://127.0.0.1:48321 after login."
