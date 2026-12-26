# BaleZip uninstaller: supports User and Machine scopes. Pure ASCII + CRLF.
param(
    [ValidateSet('Ask', 'User', 'Machine')]
    [string]$Scope = 'Ask'
)
$ErrorActionPreference = 'Stop'

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

$uDest = Join-Path $env:LOCALAPPDATA 'Programs\BaleZip'
$mDest = Join-Path $env:ProgramFiles 'BaleZip'

if ($Scope -eq 'Ask') {
    Write-Host ''
    Write-Host '=== BaleZip Uninstaller ===' -ForegroundColor Cyan
    Write-Host "  [1] Current user only  (installed: $(Test-Path -LiteralPath $uDest))"
    Write-Host "  [2] All users          (installed: $(Test-Path -LiteralPath $mDest))"
    Write-Host ''
    $choice = Read-Host 'Choose 1 or 2 (default 1)'
    if ([string]::IsNullOrWhiteSpace($choice) -or $choice -eq '1') { $Scope = 'User' }
    elseif ($choice -eq '2') { $Scope = 'Machine' }
    else { throw 'Invalid choice.' }
}

if ($Scope -eq 'Machine' -and -not (Test-IsAdmin)) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Scope', 'Machine')
    Write-Host 'Requesting administrator privileges (UAC)...' -ForegroundColor Yellow
    Start-Process -FilePath 'powershell.exe' -ArgumentList $argList -Verb RunAs | Out-Null
    exit 0
}

if ($Scope -eq 'Machine') {
    $dest = $mDest
    $sm = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
    $unreg = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BaleZip'
} else {
    $dest = $uDest
    $sm = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    $unreg = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BaleZip'
}

Get-Process BaleZip -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item -LiteralPath (Join-Path $sm 'BaleZip.lnk') -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $dest -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path $unreg -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "Uninstalled BaleZip ($Scope). Self-contained: no runtime was installed or modified."
