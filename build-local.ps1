# Local self-contained build for BaleZip.
#
# Why this script exists:
#   The framework-dependent Debug output resolves the Windows App Runtime from the
#   MSIX package installed on the machine. On machines where many Windows App
#   Runtime revisions coexist (1.3 ... 2.7 etc.), that package activation can
#   fail and the app dies at XAML startup with a fail-fast 0xC000027B inside
#   Microsoft.UI.Xaml.dll. A self-contained build ships the runtime next to the
#   exe, never touches package activation, and starts on every machine.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File build-local.ps1            # build only
#   powershell -ExecutionPolicy Bypass -File build-local.ps1 --run      # build and run
#   powershell -ExecutionPolicy Bypass -File build-local.ps1 --selftest # run self test
#
# Keep this file pure ASCII + CRLF (project convention).

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root 'src\BaleZip.csproj'

$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $dotnet = 'dotnet'
}
Write-Host "using dotnet: $dotnet"

Write-Host '>> restore (win-x64)'
& $dotnet restore $project -r win-x64
if ($LASTEXITCODE -ne 0) { throw "restore failed with exit code $LASTEXITCODE" }

Write-Host '>> build (Debug, self-contained)'
& $dotnet build $project -c Debug -r win-x64 --self-contained true `
    -p:WindowsAppSDKSelfContained=true --no-restore
if ($LASTEXITCODE -ne 0) { throw "build failed with exit code $LASTEXITCODE" }

$exe = Join-Path $root 'src\bin\Debug\net10.0-windows10.0.26100.0\win-x64\BaleZip.exe'
if (-not (Test-Path $exe)) { throw "expected exe not found: $exe" }
Write-Host "built: $exe"

if ($args -contains '--selftest') {
    & $exe --selftest
    $report = Join-Path $env:TEMP 'BaleZip_selftest.txt'
    if (Test-Path $report) { Get-Content $report }
    exit 0
}

if ($args -contains '--run') {
    Write-Host '>> run'
    & $exe
}
