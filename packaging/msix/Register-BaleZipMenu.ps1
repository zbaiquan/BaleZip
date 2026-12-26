# BaleZip stage B helper: register / unregister the MSIX sparse package that
# puts our IExplorerCommand into the Windows 11 TOP-LEVEL context menu.
#
# This script is NEVER run automatically. It requires either Developer Mode
# (local testing only) or a code-signing certificate. It does not enable
# Developer Mode, install certificates, or change system settings by itself.
#
#   powershell -ExecutionPolicy Bypass -File Register-BaleZipMenu.ps1 -CertThumbprint <sha1>
#   powershell -ExecutionPolicy Bypass -File Register-BaleZipMenu.ps1 -Unregister
#
# See the package identity guide in the docs folder.

param(
    [string]$InstallDir = "$env:ProgramFiles\BaleZip",
    [string]$Publisher = 'CN=BaleZip',
    [string]$CertThumbprint = '',
    [switch]$Unregister
)

$ErrorActionPreference = 'Stop'
$PackageName = 'BaleZip.ShellExtension'

if ($Unregister) {
    $installed = Get-AppxPackage -Name $PackageName
    if ($installed) {
        Remove-AppxPackage -Package $installed.PackageFullName
        "Removed $($installed.PackageFullName)"
    } else {
        'No BaleZip sparse package is registered.'
    }
    return
}

if (-not (Test-Path -LiteralPath (Join-Path $InstallDir 'BaleZipShell.dll'))) {
    throw "BaleZipShell.dll not found in '$InstallDir'. Install the Setup.exe build first."
}

# Locate Windows SDK tools (MakeAppx.exe / SignTool.exe).
$sdkBin = Get-ChildItem -LiteralPath "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Directory -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending | Select-Object -First 1
if (-not $sdkBin) { throw 'Windows SDK not found (no Windows Kits\10\bin).' }
$makeAppx = Join-Path $sdkBin.FullName 'x64\MakeAppx.exe'
$signTool = Join-Path $sdkBin.FullName 'x64\SignTool.exe'
if (-not (Test-Path -LiteralPath $makeAppx)) { throw "MakeAppx.exe not found: $makeAppx" }

# Gate: signing certificate OR Developer Mode. Never auto-enable anything.
$devMode = ((Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock'
    -Name AllowDevelopmentWithoutDevLicense -ErrorAction SilentlyContinue).AllowDevelopmentWithoutDevLicense -eq 1)
$cert = $null
if ($CertThumbprint) {
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertThumbprint" -ErrorAction SilentlyContinue
    if (-not $cert) { throw "Certificate $CertThumbprint not found in Cert:\CurrentUser\My" }
    if ($Publisher -ne $cert.Subject) {
        "NOTE: -Publisher '$Publisher' differs from certificate Subject '$($cert.Subject)'. They must match."
        $Publisher = $cert.Subject
    }
}
if (-not $cert -and -not $devMode) {
    throw @'
Developer Mode is OFF and no code-signing certificate was supplied.
Windows only registers a sparse package when it is signed with a trusted
certificate (or when Developer Mode is ON for local testing).
This script will NOT enable Developer Mode or install a certificate for you.
See the package identity guide in the docs folder for the two supported paths.
'@
}

# Stage footprint files only: manifest + logo assets. Payload stays in InstallDir.
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$stage = Join-Path $env:TEMP 'BaleZip_msix_stage'
Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'Assets') | Out-Null
Copy-Item -LiteralPath (Join-Path $here 'AppxManifest.xml') -Destination $stage -Force
Copy-Item -LiteralPath (Join-Path $here 'Assets\*') -Destination (Join-Path $stage 'Assets') -Force

$manifest = Join-Path $stage 'AppxManifest.xml'
$text = [IO.File]::ReadAllText($manifest)
$text = $text.Replace('Publisher="CN=BaleZip"', 'Publisher="' + $Publisher + '"')
[IO.File]::WriteAllText($manifest, $text, (New-Object System.Text.UTF8Encoding($false)))

$msix = Join-Path $env:TEMP 'BaleZip.ShellExtension.msix'
Remove-Item -LiteralPath $msix -Force -ErrorAction SilentlyContinue
& $makeAppx pack /d $stage /nv /p $msix /o
if ($LASTEXITCODE -ne 0) { throw "MakeAppx failed with $LASTEXITCODE" }

if ($cert) {
    if (-not (Test-Path -LiteralPath $signTool)) { throw "SignTool.exe not found: $signTool" }
    & $signTool sign /sha1 $CertThumbprint /fd SHA256 /td SHA256 $msix
    if ($LASTEXITCODE -ne 0) { throw "SignTool failed with $LASTEXITCODE" }
} else {
    'Developer Mode path: registering an unsigned manifest (local testing only).'
}

Add-AppxPackage -Path $msix -ExternalLocation $InstallDir
"Registered $PackageName for '$InstallDir'."
'If the menu does not appear immediately, restart Explorer or sign out and back in.'
'Rollback: run this script again with -Unregister.'
