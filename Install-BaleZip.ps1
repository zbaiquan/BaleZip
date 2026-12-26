# BaleZip installer: User (per-user) and Machine (all users) scopes.
# Ships a fully self-contained build: no runtime download, no external dependency.
# Pure ASCII + CRLF so Windows PowerShell 5.1 parses it under any code page.
param(
    [ValidateSet('Ask', 'User', 'Machine')]
    [string]$Scope = 'Ask'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-BuildDir {
    foreach ($dir in (Get-ChildItem -LiteralPath $root -Directory | Where-Object { $_.Name -eq 'src' })) {
        $candidates = @(
            (Join-Path $dir.FullName 'bin\Release\net10.0-windows10.0.26100.0\win-x64'),
            (Join-Path $dir.FullName 'bin\Debug\net10.0-windows10.0.26100.0')
        )
        foreach ($c in $candidates) {
            if (Test-Path -LiteralPath (Join-Path $c 'BaleZip.exe')) { return $c }
        }
    }
    return $null
}

if ($Scope -eq 'Ask') {
    Write-Host ''
    Write-Host '=== BaleZip Installer ===' -ForegroundColor Cyan
    Write-Host '  [1] Current user only  (user-level, no admin, %LOCALAPPDATA%)'
    Write-Host '  [2] All users          (machine-wide, admin UAC, Program Files)'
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

$build = Get-BuildDir
if (-not $build) { throw 'BaleZip.exe build not found. Build the project first.' }

if ($Scope -eq 'Machine') {
    $dest = Join-Path $env:ProgramFiles 'BaleZip'
    $sm = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
    $unreg = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BaleZip'
} else {
    $dest = Join-Path $env:LOCALAPPDATA 'Programs\BaleZip'
    $sm = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    $unreg = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BaleZip'
}

New-Item -ItemType Directory -Force -Path $dest | Out-Null
Get-ChildItem -LiteralPath $build -Force | Copy-Item -Destination $dest -Recurse -Force
foreach ($doc in @('LICENSE-7zip.txt', 'LICENSE-SevenZipSharp.txt', 'THIRD-PARTY-NOTICES.md')) {
    $src = Join-Path $root $doc
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $dest -Force }
}

$ws = New-Object -ComObject WScript.Shell
$lnk = $ws.CreateShortcut((Join-Path $sm 'BaleZip.lnk'))
$lnk.TargetPath = Join-Path $dest 'BaleZip.exe'
$lnk.IconLocation = (Join-Path $dest 'Assets\BaleZip.ico') + ',0'
$lnk.WorkingDirectory = $dest
$lnk.Description = 'BaleZip - clean, ad-free archive tool'
$lnk.Save()

# Friendly UI uninstaller entry point (no console, no script to hunt for)
$uLnk = $ws.CreateShortcut((Join-Path $sm 'Uninstall BaleZip.lnk'))
$uLnk.TargetPath = Join-Path $dest 'BaleZip.exe'
$uLnk.Arguments = '--uninstall'
$uLnk.IconLocation = (Join-Path $dest 'Assets\BaleZip.ico') + ',0'
$uLnk.WorkingDirectory = $dest
$uLnk.Description = 'Uninstall BaleZip cleanly'
$uLnk.Save()

$uninstaller = '"' + (Join-Path $dest 'BaleZip.exe') + '" --uninstall'
New-Item -ItemType Directory -Force -Path $unreg | Out-Null
New-ItemProperty -Path $unreg -Name DisplayName -Value 'BaleZip' -PropertyType String -Force | Out-Null
$fileVer = (Get-Item -LiteralPath (Join-Path $build 'BaleZip.exe')).VersionInfo.FileVersion
if ([string]::IsNullOrWhiteSpace($fileVer)) { $fileVer = '1.0.0' }
New-ItemProperty -Path $unreg -Name DisplayVersion -Value $fileVer -PropertyType String -Force | Out-Null
New-ItemProperty -Path $unreg -Name Publisher -Value 'BaleZip' -PropertyType String -Force | Out-Null
New-ItemProperty -Path $unreg -Name InstallLocation -Value $dest -PropertyType String -Force | Out-Null
New-ItemProperty -Path $unreg -Name DisplayIcon -Value (Join-Path $dest 'Assets\BaleZip.ico') -PropertyType String -Force | Out-Null
New-ItemProperty -Path $unreg -Name UninstallString -Value $uninstaller -PropertyType String -Force | Out-Null

if ($Scope -eq 'Machine') {
    # Avoid two identical entries in the current user's Start Menu
    $userSm = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    foreach ($name in @('BaleZip.lnk', 'Uninstall BaleZip.lnk')) {
        $userLnk = Join-Path $userSm $name
        if (Test-Path -LiteralPath $userLnk) {
            Remove-Item -LiteralPath $userLnk -Force
            Write-Host "Removed duplicate user-level shortcut: $name" -ForegroundColor Yellow
        }
    }
}

Write-Host ''
Write-Host "Scope     : $Scope"
Write-Host "Installed : $dest"
Write-Host "Shortcut  : $(Join-Path $sm 'BaleZip.lnk')"
Write-Host 'No runtime download needed (self-contained).'
