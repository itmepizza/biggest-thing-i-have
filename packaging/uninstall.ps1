# Removes Sill from this user account. Your data is kept unless you pass -RemoveData.
#   powershell -ExecutionPolicy Bypass -File uninstall.ps1 [-RemoveData]
param([switch]$RemoveData)
Get-Process Sill -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item (Join-Path $env:LOCALAPPDATA "Programs\Sill") -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath("Programs")) "Sill.lnk") -Force -ErrorAction SilentlyContinue
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name Sill -ErrorAction SilentlyContinue
if ($RemoveData) {
    Remove-Item (Join-Path $env:LOCALAPPDATA "Sill") -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "Đã gỡ Sill và xóa dữ liệu."
} else {
    Write-Host "Đã gỡ Sill. Dữ liệu vẫn còn ở %LOCALAPPDATA%\Sill (thêm -RemoveData để xóa)."
}
