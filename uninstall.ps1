<#
  USB Net Share - uninstaller (per user).
  Stops everything, removes shortcuts, the "Apps & features" entry and the
  program files. Driver changes made by the iPhone one-time setup are NOT
  reverted here: run iphone-uninstall.ps1 as administrator for that.
#>
[CmdletBinding()]
param([switch]$KeepFiles)

$ErrorActionPreference = 'Continue'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$Dest = Join-Path $env:LOCALAPPDATA 'Programs\UsbNetShare'
$here = Split-Path -Parent $PSCommandPath
if (-not (Test-Path $Dest)) { $Dest = $here }

function Say($m) { Write-Host "  $m" }
function Step($m) { Write-Host ''; Write-Host "== $m" -ForegroundColor Cyan }
function Ok($m) { Write-Host "  $m" -ForegroundColor Green }

Write-Host ''
Write-Host '  USB Net Share - إزالة التثبيت' -ForegroundColor White

Step 'إيقاف أي مشاركة شغالة'
$app = Join-Path $Dest 'UsbNetShare.ps1'
if (Test-Path $app) {
    try { & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $app -Action stop-all 2>&1 | Out-Null } catch { }
    Ok 'اتوقف'
} else { Say 'مفيش برنامج متثبت في المسار المعتاد' }

Step 'الاختصارات'
foreach ($p in @(
    (Join-Path ([Environment]::GetFolderPath('Programs')) 'USB Net Share.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Desktop')) 'USB Net Share.lnk')
)) {
    if (Test-Path $p) { Remove-Item $p -Force -ErrorAction SilentlyContinue; Ok "اتشال: $p" }
}

Step 'التسجيل في «التطبيقات والمميزات»'
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\UsbNetShare'
if (Test-Path $key) { Remove-Item $key -Recurse -Force -ErrorAction SilentlyContinue; Ok 'اتشال' }

Step 'ملفات البرنامج'
if ($KeepFiles) {
    Say 'اتسابت (-KeepFiles)'
} else {
    if ($Dest -ne $here) {
        Remove-Item -Path $Dest -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $Dest) { Say "في ملفات مش عايزة تتمسح، امسحها يدوي: $Dest" } else { Ok 'اتمسحت' }
    } else {
        Get-ChildItem -Path $Dest -Exclude 'uninstall.ps1', 'uninstall.cmd' | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        Say "المجلد الحالي اتفرّغ ما عدا ملفات الإزالة: $Dest"
    }
}

Write-Host ''
Write-Host '  خلص.' -ForegroundColor Green
Write-Host '  ملاحظة: لو كنت عملت «إعداد الآيفون مرة واحدة»، الدرايفر لسه متثبت.' -ForegroundColor Yellow
Write-Host '  عشان تشيله: افتح PowerShell كمسؤول وشغّل iphone-uninstall.ps1 من مجلد البرنامج.' -ForegroundColor Yellow
Write-Host ''
