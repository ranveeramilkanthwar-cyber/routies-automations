$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dotnetDir = "$env:LOCALAPPDATA\Microsoft\dotnet"
$dotnet = Join-Path $dotnetDir "dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" } else { $env:DOTNET_ROOT = $dotnetDir }

$outDir = Join-Path $root "apps\windows-engine\publish\lenovo-bridge"
& $dotnet publish (Join-Path $root "apps\windows-engine\src\Routines.LenovoBridge\Routines.LenovoBridge.csproj") -c Release -r win-x64 --self-contained true -o $outDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$exe = Join-Path $outDir "Routines.LenovoBridge.exe"
Write-Host "Installing elevated Scheduled Task for Lenovo LOQ WMI Bridge (one-time UAC prompt)..."
& $exe --install-task
