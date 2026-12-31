# Installs Sill for the current Windows user (no admin rights needed).
#   Run: right-click install.ps1 > Run with PowerShell   (or: powershell -ExecutionPolicy Bypass -File install.ps1)
$ErrorActionPreference = "Stop"
$src  = $PSScriptRoot
$dest = Join-Path $env:LOCALAPPDATA "Programs\Sill"

# Windows 10 1809+ ships .NET Framework 4.8. Check it, because the app needs it.
$rel = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue).Release
if (-not $rel -or $rel -lt 528040) {
    Write-Host "Máy thiếu .NET Framework 4.8. Tải tại: https://dotnet.microsoft.com/download/dotnet-framework/net48" -ForegroundColor Yellow
    return
}

Get-Process Sill -ErrorAction SilentlyContinue | Stop-Process -Force
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $src "Sill.exe") $dest -Force
Copy-Item (Join-Path $src "uninstall.ps1") $dest -Force

# Calendar: the app imports this file once on first start, then deletes it.
if (Test-Path (Join-Path $src "import.ics")) {
    New-Item -ItemType Directory -Force (Join-Path $env:LOCALAPPDATA "Sill") | Out-Null
    Copy-Item (Join-Path $src "import.ics") (Join-Path $env:LOCALAPPDATA "Sill\import.ics") -Force
}

# Start menu shortcut
$lnk = Join-Path ([Environment]::GetFolderPath("Programs")) "Sill.lnk"
$sh = New-Object -ComObject WScript.Shell
$s = $sh.CreateShortcut($lnk)
$s.TargetPath = Join-Path $dest "Sill.exe"
$s.WorkingDirectory = $dest
$s.Description = "Sill - notch công cụ cho Windows"
$s.Save()

Start-Process (Join-Path $dest "Sill.exe")
Write-Host "Đã cài Sill vào $dest. Mở bằng Start menu, rê chuột lên mép trên màn hình, hoặc Ctrl+Alt+Space." -ForegroundColor Green
Write-Host "Vào tab Calendar > Kết nối Google để xem lịch của bạn trên máy này."
