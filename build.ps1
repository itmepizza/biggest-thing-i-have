# Build Sill.exe with the C# compiler that ships with .NET Framework 4.8 (C# 5 syntax only).
#   .\build.ps1                      -> bin\Sill.exe (all modules)
#   .\build.ps1 -Only Notes,Links -Out bin\t-notes.exe   -> Core + only those module files
param([string]$Out = "bin\Sill.exe", [string[]]$Only)
$fx  = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$md  = "$env:WINDIR\System32\WinMetadata"   # WinRT metadata, used by Music.cs for "now playing"
$rt  = (Get-ChildItem "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL\System.Runtime\*\System.Runtime.dll" | Select-Object -First 1).FullName
$src = @("/recurse:src\*.cs")
if ($Only) { $Only = $Only -split ',' | ForEach-Object { $_.Trim() } }   # "-File" passes A,B as one string
if ($Only) { $src = @("src\Core\*.cs") + ($Only | ForEach-Object { "src\Modules\$_.cs"; Get-ChildItem "src\Modules\$_.*.cs" -ErrorAction SilentlyContinue | ForEach-Object FullName }) }
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
& "$fx\csc.exe" /nologo /target:winexe /optimize+ /nowarn:1591 /win32icon:assets\sill.ico /resource:assets\sill-logo.png,sill-logo.png /out:$Out `
  /r:System.dll /r:System.Core.dll /r:System.Xaml.dll /r:System.Xml.dll `
  /r:"$fx\WPF\WindowsBase.dll" /r:"$fx\WPF\PresentationCore.dll" /r:"$fx\WPF\PresentationFramework.dll" `
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
  /r:"$fx\WPF\UIAutomationClient.dll" /r:"$fx\WPF\UIAutomationTypes.dll" `
  /r:System.Net.Http.dll /r:System.Management.dll /r:System.Security.dll `
  /r:"$md\Windows.Media.winmd" /r:"$md\Windows.Foundation.winmd" /r:"$md\Windows.Storage.winmd" /r:"$rt" /r:"$fx\System.Runtime.InteropServices.WindowsRuntime.dll" $src
if ($LASTEXITCODE -eq 0) { "OK $Out" } else { exit 1 }
