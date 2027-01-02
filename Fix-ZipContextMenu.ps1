# Optional (not required): keep Windows' built-in zip handler out of Explorer
# when you right-click a .zip file.
#
# Why this exists:
#   When a third-party archiver takes over the .zip file association, it
#   usually only replaces the ProgID under HKCR\.zip. The built-in Windows zip
#   handler stays registered as a context menu handler under
#   HKCR\SystemFileAssociations\.zip\shellex\ContextMenuHandlers
#   (CLSID {b8cdcb65-b1bf-4b42-9428-1dfdb7ee92af}, "Compressed (zipped)
#   Folder Menu"). That handler is what puts "Extract All" in the toolbar and
#   the "Extract All / Extract to ..." entries in the .zip context menu, and
#   it has to open the whole archive inside explorer.exe to build them.
#   Measured on a real 25.29 GiB / 55,732 entry ZIP64: explorer.exe pinned a
#   core (109-190 % of one core) and read ~144 MB/s while the archive was
#   open, and the right-click menu took seconds to appear.
#
#   NOTE: this is extra CPU/IO overhead, not the cause of the minute-long
#   freeze when opening a downloaded archive. That freeze comes from the
#   Windows Attachment Manager's "Open File - Security Warning" dialog, shown
#   for files carrying Zone.Identifier (ZoneId=3) via ShellExecuteEx, waiting
#   on Explorer's UI thread for a click. BaleZip's COM context-menu entry
#   launches directly from the shell extension and does not trigger it.
#
#   This script adds that CLSID to the per-user shell extension block list
#   (HKCU\...\Shell Extensions\Blocked). No administrator rights are needed,
#   the machine-wide registration is left untouched, and -Restore puts
#   everything back.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File Fix-ZipContextMenu.ps1           # block it
#   powershell -ExecutionPolicy Bypass -File Fix-ZipContextMenu.ps1 -Restore  # unblock it
#
# Notes:
#   - Windows' own "Extract All / Extract to ..." entries disappear from the
#     .zip right-click menu and toolbar. Your default archiver keeps its own.
#   - Double-clicking a .zip still opens the default archiver, and the
#     "Compressed (zipped) Folder" navigation still works.
#   - Explorer must be restarted (or the machine rebooted) to pick this up.
#
# Keep this file pure ASCII + CRLF (project convention).

param(
    [switch]$Restore
)

$ErrorActionPreference = 'Stop'

$clsid = '{b8cdcb65-b1bf-4b42-9428-1dfdb7ee92af}'
$blockedPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked'
$regPath = 'HKCR\SystemFileAssociations\.zip\shellex\ContextMenuHandlers'

function Get-BlockedKey {
    if (-not (Test-Path $blockedPath)) {
        New-Item -Path $blockedPath -Force | Out-Null
    }
    return (Get-Item $blockedPath)
}

if ($Restore) {
    if (-not (Test-Path $blockedPath)) {
        Write-Output "Nothing to restore: $blockedPath does not exist."
        exit 0
    }
    $key = Get-Item $blockedPath
    if ($key.GetValueNames() -notcontains $clsid) {
        Write-Output "Already unblocked: $clsid"
        exit 0
    }
    Remove-ItemProperty -Path $blockedPath -Name $clsid -ErrorAction Stop
    Write-Output "Unblocked: $clsid"
    Write-Output "Restart Explorer to pick this up."
    exit 0
}

$key = Get-BlockedKey
if ($key.GetValueNames() -contains $clsid) {
    Write-Output "Already blocked: $clsid"
    Write-Output "Restart Explorer to pick this up."
    exit 0
}

New-ItemProperty -Path $blockedPath -Name $clsid -Value '' -PropertyType String -Force | Out-Null
Write-Output "Blocked: $clsid"
Write-Output "  (system-wide registration under $regPath is untouched)"
Write-Output "Restart Explorer to pick this up, then right-click a .zip again."
Write-Output "To undo: powershell -ExecutionPolicy Bypass -File Fix-ZipContextMenu.ps1 -Restore"
