# BaleZip uninstaller (CLI fallback): opens the friendly UI (BaleZip.exe --uninstall).
# Pure ASCII + CRLF so Windows PowerShell 5.1 parses it under any code page.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

$candidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\BaleZip\BaleZip.exe'),
    (Join-Path $env:ProgramFiles 'BaleZip\BaleZip.exe'),
    (Join-Path $root 'src\bin\Release\net10.0-windows10.0.26100.0\win-x64\BaleZip.exe'),
    (Join-Path $root 'src\bin\Debug\net10.0-windows10.0.26100.0\BaleZip.exe')
)
$exe = $null
foreach ($c in $candidates) {
    if (Test-Path -LiteralPath $c) { $exe = $c; break }
}
if (-not $exe) { throw 'BaleZip.exe not found. Nothing was removed.' }

Start-Process -FilePath $exe -ArgumentList '--uninstall' | Out-Null
Write-Host 'BaleZip uninstall UI opened. Follow the window to finish.'
