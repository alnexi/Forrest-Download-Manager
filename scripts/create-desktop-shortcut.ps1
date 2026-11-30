param(
    [string]$Configuration = "Release",
    [string]$Platform = "x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$exePath = Join-Path $repoRoot "src\Forrest.App\bin\$Platform\$Configuration\net10.0-windows10.0.19041.0\Forrest.App.exe"
$icoPath = Join-Path $repoRoot "src\Forrest.App\Assets\Forrest.ico"

if (-not (Test-Path $exePath)) {
    throw "Forrest.App.exe not found at '$exePath'. Build the solution first: dotnet build Forrest.sln -p:Platform=$Platform --configuration $Configuration"
}

if (-not (Test-Path $icoPath)) {
    throw "Forrest.ico not found at '$icoPath'."
}

$desktopPath = [Environment]::GetFolderPath("Desktop")
$shortcutPath = Join-Path $desktopPath "Forrest Download Manager.lnk"

$wshShell = New-Object -ComObject WScript.Shell
$shortcut = $wshShell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $exePath
$shortcut.WorkingDirectory = Split-Path -Parent $exePath
$shortcut.IconLocation = "$icoPath,0"
$shortcut.Description = "Forrest Download Manager"
$shortcut.Save()

# Refresh Windows Shell icon cache so the new Forrest.ico displays immediately
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class ShellIconRefresh {
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
"@
[ShellIconRefresh]::SHChangeNotify(0x08000000, 0x0000, [IntPtr]::Zero, [IntPtr]::Zero)

Write-Output "Created/Updated Desktop shortcut: $shortcutPath -> $exePath (Icon: $icoPath)"
