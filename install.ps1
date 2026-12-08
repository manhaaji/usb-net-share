<#
  USB Net Share - installer (per user, no admin rights needed).

  What it does:
    1. copies the app to %LOCALAPPDATA%\Programs\UsbNetShare
    2. downloads the two third-party pieces it needs (Gnirehtet for Android,
       Android platform-tools for adb) and checks Gnirehtet's SHA-256
    3. makes Start Menu and Desktop shortcuts
    4. registers itself in "Apps & features" so it can be removed cleanly

  It does NOT touch drivers. The iPhone path needs a separate one-time setup
  ("إعداد مرة واحدة" inside the app) because it installs a filter driver.
#>
[CmdletBinding()]
param(
    [switch]$SkipDownloads,
    [switch]$NoShortcuts
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$script:Version = '1.0.1'
$Src  = Split-Path -Parent $PSCommandPath
$Dest = Join-Path $env:LOCALAPPDATA 'Programs\UsbNetShare'
$BinDir = Join-Path $Dest 'bin'
$GnDir  = Join-Path $BinDir 'gnirehtet'
$PtDir  = Join-Path $BinDir 'platform-tools'

$GnUrl = 'https://github.com/Genymobile/gnirehtet/releases/download/v2.5.1/gnirehtet-rust-win64-v2.5.1.zip'
$GnSha = '7f5b1063e7895182aa60def1437e50363c3758144088dcd079037bb7c3c46a1c'
$PtUrl = 'https://dl.google.com/android/repository/platform-tools-latest-windows.zip'

$AppFiles = @(
    'UsbNetShare.ps1', 'UsbNetShare.cmd', 'UsbNetShare.vbs', 'app.ico.b64',
    'iphone-share.ps1', 'iphone-setup.ps1', 'iphone-uninstall.ps1', 'iphone_mode.py',
    'install.ps1', 'install.cmd', 'uninstall.ps1', 'uninstall.cmd',
    'README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md'
)

function Say($m) { Write-Host "  $m" }
function Step($m) { Write-Host ''; Write-Host "== $m" -ForegroundColor Cyan }
function Ok($m) { Write-Host "  $m" -ForegroundColor Green }
function Warn($m) { Write-Host "  $m" -ForegroundColor Yellow }

function Get-File($Url, $Out) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    try {
        Invoke-WebRequest -Uri $Url -OutFile $Out -UseBasicParsing
    } catch {
        $wc = New-Object System.Net.WebClient
        $wc.DownloadFile($Url, $Out)
    }
}

Write-Host ''
Write-Host '  USB Net Share - التثبيت' -ForegroundColor White
Write-Host '  ------------------------'

# ------------------------------------------------------------------ 1. copy
Step 'نسخ ملفات البرنامج'
if (-not (Test-Path $Dest)) { New-Item -ItemType Directory -Path $Dest -Force | Out-Null }
if (-not (Test-Path $BinDir)) { New-Item -ItemType Directory -Path $BinDir -Force | Out-Null }

$copied = 0
foreach ($f in $AppFiles) {
    $from = Join-Path $Src $f
    if ($from -eq (Join-Path $Dest $f)) { continue }
    if (Test-Path $from) {
        Copy-Item -Path $from -Destination (Join-Path $Dest $f) -Force
        $copied++
    } else {
        Warn "ناقص: $f"
    }
}
Ok "اتنسخ $copied ملف إلى $Dest"

# الأيقونة بتوصل كنص base64 (المستودع نص بس) وبتتحول هنا لملف ico
$b64 = Join-Path $Dest 'app.ico.b64'
$ico = Join-Path $Dest 'app.ico'
if ((Test-Path $b64) -and -not (Test-Path $ico)) {
    try {
        $raw = ((Get-Content -Path $b64 -Raw) -replace '\s', '')
        [IO.File]::WriteAllBytes($ico, [Convert]::FromBase64String($raw))
        Ok 'الأيقونة اتعملت'
    } catch {
        Warn "الأيقونة مش اتكونت: $($_.Exception.Message)"
    }
}

# ------------------------------------------------------------------ 2. gnirehtet
Step 'تنزيل Gnirehtet (أندرويد)'
if ($SkipDownloads) {
    Warn 'اتخطى التنزيل (-SkipDownloads)'
} elseif ((Test-Path (Join-Path $GnDir 'gnirehtet.exe')) -and (Test-Path (Join-Path $GnDir 'gnirehtet.apk'))) {
    Ok 'موجود بالفعل'
} else {
    $tmp = Join-Path $env:TEMP ('gnirehtet-' + [guid]::NewGuid().ToString('N') + '.zip')
    try {
        Say "بنزّل من GitHub..."
        Get-File $GnUrl $tmp
        $hash = (Get-FileHash -Path $tmp -Algorithm SHA256).Hash.ToLower()
        if ($hash -ne $GnSha) { throw "ملف Gnirehtet مش مطابق للبصمة. المتوقع $GnSha وطلع $hash" }
        Ok 'البصمة SHA-256 سليمة'
        $expand = Join-Path $env:TEMP ('gnirehtet-' + [guid]::NewGuid().ToString('N'))
        Expand-Archive -Path $tmp -DestinationPath $expand -Force
        $inner = Get-ChildItem -Path $expand -Directory | Select-Object -First 1
        if (-not (Test-Path $GnDir)) { New-Item -ItemType Directory -Path $GnDir -Force | Out-Null }
        Copy-Item -Path (Join-Path $inner.FullName '*') -Destination $GnDir -Force
        Remove-Item $expand -Recurse -Force -ErrorAction SilentlyContinue
        Ok 'اتفك في bin\gnirehtet'
    } finally {
        Remove-Item $tmp -Force -ErrorAction SilentlyContinue
    }
}

# ------------------------------------------------------------------ 3. adb
Step 'تنزيل Android platform-tools (adb)'
$adb = Join-Path $PtDir 'adb.exe'
if ($SkipDownloads) {
    Warn 'اتخطى التنزيل (-SkipDownloads)'
} elseif (Test-Path $adb) {
    Ok 'موجود بالفعل'
} else {
    $tmp = Join-Path $env:TEMP ('platform-tools-' + [guid]::NewGuid().ToString('N') + '.zip')
    try {
        Say 'بنزّل من Google...'
        Get-File $PtUrl $tmp
        Say ('SHA-256: ' + (Get-FileHash -Path $tmp -Algorithm SHA256).Hash.ToLower())
        $expand = Join-Path $env:TEMP ('platform-tools-' + [guid]::NewGuid().ToString('N'))
        Expand-Archive -Path $tmp -DestinationPath $expand -Force
        $root = Get-ChildItem -Path $expand -Directory | Select-Object -First 1
        if (-not (Test-Path $PtDir)) { New-Item -ItemType Directory -Path $PtDir -Force | Out-Null }
        foreach ($f in @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll')) {
            $p = Join-Path $root.FullName $f
            if (Test-Path $p) { Copy-Item -Path $p -Destination (Join-Path $PtDir $f) -Force }
            else { Warn "مش لاقي $f جوه الحزمة" }
        }
        Remove-Item $expand -Recurse -Force -ErrorAction SilentlyContinue
        Ok 'اتفك في bin\platform-tools'
    } finally {
        Remove-Item $tmp -Force -ErrorAction SilentlyContinue
    }
}

# ------------------------------------------------------------------ 4. shortcuts
Step 'الاختصارات'
if ($NoShortcuts) {
    Warn 'اتخطت (-NoShortcuts)'
} else {
    try {
        $ws = New-Object -ComObject WScript.Shell
        $target = Join-Path $Dest 'UsbNetShare.vbs'
        $icon = Join-Path $Dest 'app.ico'
        $places = @(
            (Join-Path ([Environment]::GetFolderPath('Programs')) 'USB Net Share.lnk'),
            (Join-Path ([Environment]::GetFolderPath('Desktop')) 'USB Net Share.lnk')
        )
        foreach ($p in $places) {
            $lnk = $ws.CreateShortcut($p)
            $lnk.TargetPath = $target
            $lnk.WorkingDirectory = $Dest
            if (Test-Path $icon) { $lnk.IconLocation = $icon }
            $lnk.Description = 'USB Net Share - share the PC internet with your phone over USB'
            $lnk.Save()
        }
        Ok 'اختصار على سطح المكتب وفي قائمة ابدأ'
    } catch {
        Warn "مش عارف أعمل الاختصارات: $($_.Exception.Message)"
    }
}

# ------------------------------------------------------------------ 5. apps & features
Step 'تسجيل البرنامج في «التطبيقات والمميزات»'
try {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\UsbNetShare'
    if (-not (Test-Path $key)) { New-Item -Path $key -Force | Out-Null }
    $sizeKb = 0
    try { $sizeKb = [int](((Get-ChildItem -Path $Dest -Recurse -File -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum) / 1KB) } catch { }
    Set-ItemProperty -Path $key -Name 'DisplayName' -Value 'USB Net Share'
    Set-ItemProperty -Path $key -Name 'DisplayVersion' -Value $script:Version
    Set-ItemProperty -Path $key -Name 'Publisher' -Value 'Mazen Khaled'
    Set-ItemProperty -Path $key -Name 'InstallLocation' -Value $Dest
    Set-ItemProperty -Path $key -Name 'DisplayIcon' -Value (Join-Path $Dest 'app.ico')
    Set-ItemProperty -Path $key -Name 'UninstallString' -Value ('powershell.exe -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $Dest 'uninstall.ps1') + '"')
    Set-ItemProperty -Path $key -Name 'NoModify' -Value 1 -Type DWord
    Set-ItemProperty -Path $key -Name 'NoRepair' -Value 1 -Type DWord
    if ($sizeKb -gt 0) { Set-ItemProperty -Path $key -Name 'EstimatedSize' -Value $sizeKb -Type DWord }
    Ok 'تقدر تشيله من الإعدادات > التطبيقات'
} catch {
    Warn "مش عارف أسجل البرنامج: $($_.Exception.Message)"
}

# ------------------------------------------------------------------ 6. verify
Step 'التأكد'
$ok = $true
if (Test-Path (Join-Path $GnDir 'gnirehtet.exe')) { Ok 'gnirehtet.exe موجود' } else { Warn 'gnirehtet.exe ناقص'; $ok = $false }
if (Test-Path (Join-Path $GnDir 'gnirehtet.apk')) { Ok 'gnirehtet.apk موجود' } else { Warn 'gnirehtet.apk ناقص'; $ok = $false }
if (Test-Path (Join-Path $PtDir 'adb.exe')) { Ok 'adb.exe موجود' } else { Warn 'adb.exe ناقص'; $ok = $false }

Write-Host ''
if ($ok) {
    Write-Host '  التثبيت خلص.' -ForegroundColor Green
} else {
    Write-Host '  التثبيت خلص بس فيه ملفات ناقصة (غالباً النت قطع أثناء التنزيل).' -ForegroundColor Yellow
    Write-Host '  شغّل install.cmd تاني وهو بيكمّل الناقص.' -ForegroundColor Yellow
}
Write-Host ''
Write-Host '  الخطوات الجاية:' -ForegroundColor White
Write-Host '   1. افتح «USB Net Share» من سطح المكتب.'
Write-Host '   2. أندرويد: فعّل «تصحيح USB» في الموبايل، وصّل الكابل، واضغط «ابدأ المشاركة».'
Write-Host '   3. آيفون: اضغط «إعداد مرة واحدة» (محتاج صلاحية مدير و Python 3)، وبعدها «ابدأ المشاركة».'
Write-Host '   4. الإيقاف: زر «إيقاف» جنب كل نوع، أو «إيقاف الكل وفصل الاتصال».'
Write-Host ''
