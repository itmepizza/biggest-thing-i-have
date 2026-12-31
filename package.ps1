# Builds Sill and packs it for installing on another PC:
#   dist\Sill-setup\  -> Sill.exe, install.ps1, uninstall.ps1
#   dist\Sill-setup.zip -> the same folder, ready to send
# Usage:  powershell -ExecutionPolicy Bypass -File package.ps1
param([switch]$AllowNoGoogle)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$gid = Select-String -Path "src\Core\GoogleAuth.cs" -Pattern 'ClientId = "([^"]+)"' | ForEach-Object { $_.Matches[0].Groups[1].Value }
if ($gid -like "PUT_CLIENT_ID*") {
    if (-not $AllowNoGoogle) {
        Write-Error "GoogleAuth.cs còn ClientId mẫu. Điền Client ID (Desktop app) từ Google Cloud, hoặc chạy lại với -AllowNoGoogle để đóng gói bản chưa có Google."
    }
    Write-Warning "Bản này KHÔNG có đăng nhập Google (Calendar sẽ báo chưa cấu hình)."
}

& powershell -ExecutionPolicy Bypass -File build.ps1 -Out bin\Sill.exe
if ($LASTEXITCODE -ne 0) { throw "Build lỗi" }

$out = "dist\Sill-setup"
Remove-Item dist -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item bin\Sill.exe $out
Copy-Item packaging\install.ps1, packaging\uninstall.ps1 $out
if (Test-Path packaging\import.ics) { Copy-Item packaging\import.ics $out }

Compress-Archive -Path "$out\*" -DestinationPath "dist\Sill-setup.zip" -Force
$mb = [math]::Round((Get-Item dist\Sill-setup.zip).Length / 1KB)
"Xong: dist\Sill-setup.zip (~$mb KB). Gửi file này cho máy khác, giải nén, chạy install.ps1."
