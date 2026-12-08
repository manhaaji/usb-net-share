<#
  USB Net Share - share this PC's internet with a phone over a USB cable,
  and force the Windows Mobile Hotspot on when Windows refuses to.

  Android : Gnirehtet (adb reverse tethering). Needs USB debugging on the phone.
  iPhone  : the phone's USB CDC-NCM Ethernet interface + Windows Internet
            Connection Sharing. Needs a one-time driver setup.
  Hotspot : Windows Mobile Hotspot (Wi-Fi) with an ordered set of repair
            attempts and a named blocker when it cannot start.

  Third-party code and licenses: THIRD_PARTY_NOTICES.md.

  Usage (the window is the normal way; these exist for scripts and diagnosis):
    UsbNetShare.ps1 -Action gui
    UsbNetShare.ps1 -Action android-start | android-stop
    UsbNetShare.ps1 -Action iphone-setup | iphone-start | iphone-stop
    UsbNetShare.ps1 -Action hotspot-start | hotspot-stop | hotspot-fix | hotspot-diag
    UsbNetShare.ps1 -Action status | stop-all | selftest
#>
[CmdletBinding()]
param(
    [ValidateSet('gui', 'android-start', 'android-stop', 'iphone-setup', 'iphone-start', 'iphone-stop', 'iphone-run',
                 'hotspot-start', 'hotspot-stop', 'hotspot-fix', 'hotspot-diag', 'hotspot-scan',
                 'status', 'stop-all', 'selftest')]
    [string]$Action = 'gui',
    [ValidateSet('setup', 'on', 'off')]
    [string]$IphoneMode = 'off'
)

$ErrorActionPreference = 'Stop'

$script:Version   = '1.0.0'
$script:AppRoot   = Split-Path -Parent $PSCommandPath
$script:BinDir    = Join-Path $script:AppRoot 'bin'
$script:GnDir     = Join-Path $script:BinDir 'gnirehtet'
$script:PtDir     = Join-Path $script:BinDir 'platform-tools'
$script:AdbExe    = Join-Path $script:PtDir 'adb.exe'
$script:GnExe     = Join-Path $script:GnDir 'gnirehtet.exe'
$script:GnApk     = Join-Path $script:GnDir 'gnirehtet.apk'
$script:StateFile = Join-Path $script:AppRoot 'state.json'
$script:SetFile   = Join-Path $script:AppRoot 'settings.json'
$script:LogPath   = Join-Path $script:AppRoot 'usb-net-share.log'
$script:PolicyBackup = Join-Path $script:AppRoot 'policy-backup.json'
$script:WifiDirectPublisher = $null
$script:ScanDone = $false
$script:IphoneTailPath = $null
$script:IphoneTailOffset = 0
$script:IconPath  = Join-Path $script:AppRoot 'app.ico'
$script:LogBox    = $null

# ----------------------------------------------------------------------------- helpers

function Write-Ui {
    param([string]$Text)
    $line = '[{0}] {1}' -f (Get-Date -Format 'HH:mm:ss'), $Text
    try { Add-Content -Path $script:LogPath -Value $line -Encoding UTF8 -ErrorAction SilentlyContinue } catch { }
    if ($script:LogBox) {
        try {
            $script:LogBox.AppendText($line + "`r`n")
            $script:LogBox.SelectionStart = $script:LogBox.TextLength
            $script:LogBox.ScrollToCaret()
        } catch { }
    }
    Write-Host $line
}

function Test-Admin {
    try {
        $id = [Security.Principal.WindowsIdentity]::GetCurrent()
        return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch { return $false }
}

# Runs a console program with no window at all and returns its output.
function Invoke-Hidden {
    param([string]$FilePath, [string[]]$Arguments = @(), [int]$TimeoutSeconds = 90)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $quoted = @()
    foreach ($a in $Arguments) {
        if ($a -match '[\s"]') { $quoted += ('"' + ($a -replace '"', '\"') + '"') } else { $quoted += $a }
    }
    $psi.Arguments = ($quoted -join ' ')
    $proc = [System.Diagnostics.Process]::Start($psi)
    $out = $proc.StandardOutput.ReadToEnd()
    $err = $proc.StandardError.ReadToEnd()
    if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) { try { $proc.Kill() } catch { } }
    return [pscustomobject]@{ ExitCode = $proc.ExitCode; Out = $out; Err = $err }
}

# Starts a PowerShell child with no window and no console input (so scripts that
# wait for a keypress do not hang).
function Start-HiddenProcess {
    param([string]$FilePath, [string[]]$Arguments, [string]$LogName = 'child')
    $outLog = Join-Path $script:AppRoot ($LogName + '.out.log')
    $errLog = Join-Path $script:AppRoot ($LogName + '.err.log')
    $empty = Join-Path $env:TEMP 'usb-net-share-empty.txt'
    try { if (-not (Test-Path $empty)) { Set-Content -Path $empty -Value '' -Encoding ASCII } } catch { }
    return Start-Process -FilePath $FilePath -ArgumentList $Arguments -NoNewWindow -PassThru `
                         -RedirectStandardInput $empty -RedirectStandardOutput $outLog -RedirectStandardError $errLog
}

function Save-State {
    param([hashtable]$Values)
    try { ($Values | ConvertTo-Json) | Set-Content -Path $script:StateFile -Encoding UTF8 } catch { }
}

function Read-State {
    if (Test-Path $script:StateFile) {
        try { return (Get-Content $script:StateFile -Raw | ConvertFrom-Json) } catch { return $null }
    }
    return $null
}

function Clear-State { Remove-Item $script:StateFile -Force -ErrorAction SilentlyContinue }

function Test-GnirehtetRunning { return [bool](Get-Process -Name 'gnirehtet' -ErrorAction SilentlyContinue) }

function Get-Settings {
    if (Test-Path $script:SetFile) {
        try { return (Get-Content $script:SetFile -Raw | ConvertFrom-Json) } catch { }
    }
    return $null
}

function New-HotspotPassword {
    $chars = 'abcdefghjkmnpqrstuvwxyz23456789'
    $out = ''
    for ($i = 0; $i -lt 12; $i++) { $out += $chars[(Get-Random -Maximum $chars.Length)] }
    return $out
}

function Get-OrCreateSettings {
    $s = Get-Settings
    if (-not $s -or -not $s.HotspotSsid) {
        $s = [pscustomobject]@{ HotspotSsid = 'USBNetShare'; HotspotPassword = (New-HotspotPassword) }
        try { ($s | ConvertTo-Json) | Set-Content -Path $script:SetFile -Encoding UTF8 } catch { }
    }
    return $s
}

function Save-Settings {
    param($Settings)
    try { ($Settings | ConvertTo-Json) | Set-Content -Path $script:SetFile -Encoding UTF8 } catch { }
}

# ----------------------------------------------------------------------------- android

function Test-AndroidReady {
    if (-not (Test-Path $script:GnExe)) { throw 'gnirehtet مش موجود. شغّل install.cmd الأول.' }
    if (-not (Test-Path $script:AdbExe)) { throw 'adb مش موجود. شغّل install.cmd الأول.' }
}

# Parsed in its own function so it can be unit tested.
function ConvertFrom-AdbDevices {
    param([string[]]$Lines)
    $list = @()
    foreach ($line in $Lines) {
        if ($line -match '^([^\s]+)\s+(device|unauthorized|offline|recovery|sideload|bootloader|no permissions)') {
            $list += [pscustomobject]@{ Serial = $matches[1]; State = $matches[2] }
        }
    }
    return $list
}

function Get-AdbDevices {
    if (-not (Test-Path $script:AdbExe)) { return @() }
    try {
        $null = Invoke-Hidden -FilePath $script:AdbExe -Arguments @('start-server') -TimeoutSeconds 30
        $r = Invoke-Hidden -FilePath $script:AdbExe -Arguments @('devices') -TimeoutSeconds 30
        return (ConvertFrom-AdbDevices -Lines (($r.Out + "`n" + $r.Err) -split "`r?`n"))
    } catch {
        Write-Ui "adb: $($_.Exception.Message)"
        return @()
    }
}

function Start-Android {
    Write-Ui 'أندرويد: بجهّز...'
    Test-AndroidReady
    $env:ADB = $script:AdbExe
    $env:GNIREHTET_APK = $script:GnApk

    if (Test-GnirehtetRunning) {
        Write-Ui 'أندرويد: المشاركة شغالة بالفعل. لو عايز توقفها اضغط «إيقاف».'
        return
    }
    $devices = Get-AdbDevices
    if ($devices.Count -eq 0) {
        throw 'مفيش موبايل متصل. وصّل كابل داتا وفعّل «تصحيح USB» من خيارات المطور.'
    }
    $ok = @($devices | Where-Object { $_.State -eq 'device' })
    if ($ok.Count -eq 0) {
        $bad = $devices[0]
        if ($bad.State -eq 'unauthorized') {
            throw 'الموبايل متصل بس مش مسموح للكمبيوتر. بص على شاشة الموبايل واضغط Allow (اسمح).'
        }
        throw "الجهاز في حالة «$($bad.State)». افصل الكابل ووصّله تاني."
    }
    if ($ok.Count -gt 1) { throw 'فيه أكتر من موبايل متصل. افصل الزيادة وسيب واحد بس.' }
    $serial = $ok[0].Serial

    $outLog = Join-Path $script:BinDir 'gnirehtet.out.log'
    $errLog = Join-Path $script:BinDir 'gnirehtet.err.log'
    Remove-Item $outLog, $errLog -Force -ErrorAction SilentlyContinue

    $proc = Start-Process -FilePath $script:GnExe -ArgumentList @('run') `
                          -WorkingDirectory $script:GnDir -WindowStyle Hidden `
                          -RedirectStandardOutput $outLog -RedirectStandardError $errLog -PassThru
    Save-State @{ GnirehtetPid = $proc.Id; Serial = $serial; StartedAt = (Get-Date).ToString('o') }
    Write-Ui "أندرويد: بدأت المشاركة على $serial."
    Write-Ui 'أندرويد: لو الموبايل سأل «السماح باتصال VPN» اضغط OK (أول مرة بس).'
}

function Stop-Android {
    $didSomething = $false
    foreach ($p in @(Get-Process -Name 'gnirehtet' -ErrorAction SilentlyContinue)) {
        try {
            Write-Ui "أندرويد: بقفل عملية gnirehtet رقم $($p.Id)."
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            $didSomething = $true
        } catch { }
    }
    if (Test-Path $script:AdbExe) {
        $env:ADB = $script:AdbExe
        $devices = Get-AdbDevices
        $ready = @($devices | Where-Object { $_.State -eq 'device' })
        foreach ($d in $ready) {
            try {
                $null = Invoke-Hidden -FilePath $script:AdbExe -Arguments @('-s', $d.Serial, 'shell', 'am', 'start', '-a', 'com.genymobile.gnirehtet.STOP', '-n', 'com.genymobile.gnirehtet/.GnirehtetActivity') -TimeoutSeconds 30
                Write-Ui "أندرويد: بعت أمر الإيقاف للتطبيق على $($d.Serial)."
                $didSomething = $true
            } catch { Write-Ui "أندرويد: مش عارف أبعت أمر الإيقاف لـ $($d.Serial): $($_.Exception.Message)" }
            try {
                $null = Invoke-Hidden -FilePath $script:AdbExe -Arguments @('-s', $d.Serial, 'reverse', '--remove-all') -TimeoutSeconds 30
                Write-Ui "أندرويد: شلت أنفاق adb reverse على $($d.Serial)."
            } catch { }
        }
        if ($ready.Count -eq 0) {
            Write-Ui 'أندرويد: مفيش موبايل متصل دلوقتي، فمش قادر أبعت أمر الإيقاف للتطبيق.'
        }
    }
    Clear-State
    if ($didSomething) { Write-Ui 'أندرويد: تم الإيقاف.' } else { Write-Ui 'أندرويد: مفيش حاجة شغالة أصلاً.' }
    Write-Ui 'لو لسه شايف علامة المفتاح في شريط حالة الموبايل، افتح تطبيق Gnirehtet على الموبايل واضغط Stop.'
}

# ----------------------------------------------------------------------------- iphone

function Reset-IphoneTail {
    param([string]$Mode)
    $script:IphoneTailPath = Join-Path $script:AppRoot ('iphone-' + $Mode + '.log')
    $script:IphoneTailOffset = 0
    if (Test-Path $script:IphoneTailPath) {
        try { $script:IphoneTailOffset = (Get-Item $script:IphoneTailPath).Length } catch { }
    }
}

function Update-IphoneTail {
    if (-not $script:IphoneTailPath) { return }
    if (-not (Test-Path $script:IphoneTailPath)) { return }
    $fs = $null
    try {
        $fs = [System.IO.File]::Open($script:IphoneTailPath, 'Open', 'Read', 'ReadWrite')
        if ($fs.Length -gt $script:IphoneTailOffset) {
            $null = $fs.Seek($script:IphoneTailOffset, 'Begin')
            $sr = New-Object System.IO.StreamReader($fs)
            $text = $sr.ReadToEnd()
            $script:IphoneTailOffset = $fs.Length
            $sr.Dispose()
            foreach ($line in ($text -split "`r?`n")) {
                if ($line.Trim().Length -gt 0 -and $script:LogBox) {
                    $script:LogBox.AppendText('  ' + $line + "`r`n")
                }
            }
            if ($script:LogBox) {
                $script:LogBox.SelectionStart = $script:LogBox.TextLength
                $script:LogBox.ScrollToCaret()
            }
        }
    } catch { } finally { if ($fs) { try { $fs.Dispose() } catch { } } }
}

# Runs inside the child process: transcript + the upstream script, no window.
function Invoke-IphoneRun {
    param([string]$Mode)
    $file = if ($Mode -eq 'setup') { 'iphone-setup.ps1' } else { 'iphone-share.ps1' }
    $target = Join-Path $script:AppRoot $file
    $log = Join-Path $script:AppRoot ('iphone-' + $Mode + '.log')
    try { Start-Transcript -Path $log -Force | Out-Null } catch { }
    try {
        if ($Mode -eq 'setup') { & $target } else { & $target $Mode }
    } catch {
        Write-Host ('ERROR: ' + $_.Exception.Message)
    } finally {
        try { Stop-Transcript | Out-Null } catch { }
    }
}

function Start-IphoneScript {
    param([ValidateSet('setup', 'on', 'off')][string]$Mode)
    $file = if ($Mode -eq 'setup') { 'iphone-setup.ps1' } else { 'iphone-share.ps1' }
    $path = Join-Path $script:AppRoot $file
    if (-not (Test-Path $path)) { throw "مش لاقي $file جوه $($script:AppRoot)." }
    if ($Mode -ne 'setup' -and -not (Get-Command python -ErrorAction SilentlyContinue)) {
        throw 'طريقة الآيفون محتاجة Python 3 متثبت وموجود على PATH. ثبّته من python.org وفعّل «Add to PATH».'
    }
    Reset-IphoneTail -Mode $Mode
    $childArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $PSCommandPath + '"'), '-Action', 'iphone-run', '-IphoneMode', $Mode)
    if (Test-Admin) {
        Write-Ui "آيفون: بشغّل «$Mode» من غير أي نافذة — التفاصيل تحت."
        $null = Start-HiddenProcess -FilePath 'powershell.exe' -Arguments $childArgs -LogName ('iphone-' + $Mode)
    } else {
        Write-Ui 'آيفون: محتاج صلاحية مدير — هطلبها مرة واحدة بس، وبعدها مفيش أي نافذة.'
        Start-Process -FilePath 'powershell.exe' -Verb RunAs -WindowStyle Hidden -ArgumentList $childArgs
    }
}

function Get-IphoneInfo {
    $info = [pscustomobject]@{ Connected = $false; Adapter = $null; Shared = $false; Text = 'مفيش آيفون متصل' }
    $ad = $null
    try {
        $ad = Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue |
              Where-Object { $_.PnPDeviceID -like 'USB\VID_05AC&PID_12A*' } |
              Select-Object -First 1
    } catch { }
    if (-not $ad) { return $info }
    $info.Connected = $true
    $info.Adapter = $ad.Name
    $info.Text = "متصل - $($ad.Name) [$($ad.Status)]"
    try {
        $ics = New-Object -ComObject HNetCfg.HNetShare
        foreach ($c in @($ics.EnumEveryConnection)) {
            $props = $ics.NetConnectionProps($c)
            if ($props -and $props.Name -eq $ad.Name) {
                if ($ics.INetSharingConfigurationForINetConnection($c).SharingEnabled) { $info.Shared = $true }
            }
        }
    } catch { }
    if ($info.Shared) { $info.Text = $info.Text + ' - المشاركة شغالة' }
    return $info
}

# ----------------------------------------------------------------------------- hotspot
# The program builds its own access point instead of relying on the Settings
# toggle. Ordered attempts: (1) a Wi-Fi Direct autonomous group owner with
# legacy (SSID/passphrase) settings, (2) the WinRT tethering manager, (3) the
# legacy netsh hostednetwork. Policy locks are lifted for the duration and
# written to policy-backup.json so they can be put back exactly as they were.

function Get-HotspotPolicyTargets {
    return @(
        @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Network Connections'; Name = 'NC_ShowSharedAccessUI'; Label = 'منع واجهة مشاركة الاتصال (Group Policy)' },
        @{ Path = 'HKLM:\SOFTWARE\Microsoft\PolicyManager\current\device\WiFi'; Name = 'AllowWiFiHotSpotReporting'; Label = 'سياسة MDM: منع الهوت سبوت' },
        @{ Path = 'HKLM:\SOFTWARE\Microsoft\PolicyManager\default\WiFi\AllowWiFiHotSpotReporting'; Name = 'Value'; Label = 'سياسة MDM (default): منع الهوت سبوت' },
        @{ Path = 'HKLM:\SOFTWARE\Microsoft\PolicyManager\current\device\WiFi'; Name = 'AllowInternetSharing'; Label = 'سياسة MDM: منع مشاركة الاتصال' },
        @{ Path = 'HKLM:\SOFTWARE\Microsoft\PolicyManager\default\WiFi\AllowInternetSharing'; Name = 'Value'; Label = 'سياسة MDM (default): منع مشاركة الاتصال' }
    )
}

function Get-PolicyValue {
    param($Target)
    try {
        if (-not (Test-Path -Path $Target.Path)) { return $null }
        $item = Get-ItemProperty -Path $Target.Path -Name $Target.Name -ErrorAction Stop
        return $item.($Target.Name)
    } catch { return $null }
}

function Get-HotspotPolicyFindings {
    $out = @()
    foreach ($t in Get-HotspotPolicyTargets) {
        $v = Get-PolicyValue -Target $t
        if ($null -ne $v) {
            $out += [pscustomobject]@{
                Path     = $t.Path
                Name     = $t.Name
                Label    = $t.Label
                Value    = $v
                Blocking = ([int]$v -eq 0)
            }
        }
    }
    return $out
}

function Suspend-HotspotPolicy {
    $findings = @(Get-HotspotPolicyFindings | Where-Object { $_.Blocking })
    if ($findings.Count -eq 0) { return @() }
    if (-not (Test-Admin)) { throw 'محتاج صلاحية مدير عشان أرفع قفل السياسة مؤقتاً.' }

    $backup = @()
    if (Test-Path $script:PolicyBackup) {
        try { $backup = @(Get-Content $script:PolicyBackup -Raw | ConvertFrom-Json) } catch { $backup = @() }
    }
    $changed = @()
    foreach ($f in $findings) {
        $already = @($backup | Where-Object { $_.Path -eq $f.Path -and $_.Name -eq $f.Name })
        if ($already.Count -eq 0) {
            $backup += [pscustomobject]@{ Path = $f.Path; Name = $f.Name; Value = [int]$f.Value; Label = $f.Label }
        }
        try {
            Remove-ItemProperty -Path $f.Path -Name $f.Name -Force -ErrorAction Stop
            Write-Ui "هوت سبوت: رفعت القفل مؤقتاً: $($f.Label)"
            $changed += $f.Label
        } catch {
            Write-Ui "هوت سبوت: مش عارف أرفع «$($f.Label)»: $($_.Exception.Message)"
        }
    }
    if ($backup.Count -gt 0) {
        try { ($backup | ConvertTo-Json) | Set-Content -Path $script:PolicyBackup -Encoding UTF8 } catch { }
    }
    return $changed
}

function Restore-HotspotPolicy {
    if (-not (Test-Path $script:PolicyBackup)) { return @() }
    $backup = @()
    try { $backup = @(Get-Content $script:PolicyBackup -Raw | ConvertFrom-Json) } catch { $backup = @() }
    if ($backup.Count -eq 0) {
        Remove-Item $script:PolicyBackup -Force -ErrorAction SilentlyContinue
        return @()
    }
    $restored = @()
    foreach ($b in $backup) {
        try {
            if (-not (Test-Path -Path $b.Path)) { New-Item -Path $b.Path -Force | Out-Null }
            Set-ItemProperty -Path $b.Path -Name $b.Name -Value ([int]$b.Value) -Type DWord -ErrorAction Stop
            Write-Ui "هوت سبوت: رجّعت الإعداد الأصلي: $($b.Label)"
            $restored += $b.Label
        } catch {
            Write-Ui "هوت سبوت: مش عارف أرجّع «$($b.Label)»: $($_.Exception.Message)"
        }
    }
    if ($restored.Count -eq $backup.Count) { Remove-Item $script:PolicyBackup -Force -ErrorAction SilentlyContinue }
    return $restored
}

function Get-NetAdapterNames {
    try { return @(Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue | ForEach-Object { $_.Name }) } catch { return @() }
}

function Get-UplinkName {
    try {
        $route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Sort-Object RouteMetric | Select-Object -First 1
        if ($route) {
            $ad = Get-NetAdapter -IncludeHidden -InterfaceIndex $route.InterfaceIndex -ErrorAction SilentlyContinue
            if ($ad) { return $ad.Name }
        }
    } catch { }
    return $null
}

function Enable-IcsShare {
    param([string]$PublicName, [string]$PrivateName)
    $ics = New-Object -ComObject HNetCfg.HNetShare
    $map = @{}
    foreach ($c in @($ics.EnumEveryConnection)) {
        $props = $ics.NetConnectionProps($c)
        if ($props) { $map[$props.Name] = $ics.INetSharingConfigurationForINetConnection($c) }
    }
    foreach ($k in @($map.Keys)) {
        try { if ($map[$k].SharingEnabled) { $map[$k].DisableSharing() } } catch { }
    }
    if (-not $map.ContainsKey($PublicName)) { throw "مشاركة الاتصال مش شايفة $PublicName" }
    if (-not $map.ContainsKey($PrivateName)) { throw "مشاركة الاتصال مش شايفة الكارت $PrivateName" }
    $map[$PublicName].EnableSharing(0)
    $map[$PrivateName].EnableSharing(1)
    Write-Ui "هوت سبوت: المشاركة اتفعّلت: $PublicName -> $PrivateName"
}

function Disable-AllIcs {
    try {
        $ics = New-Object -ComObject HNetCfg.HNetShare
        foreach ($c in @($ics.EnumEveryConnection)) {
            try {
                $cfg = $ics.INetSharingConfigurationForINetConnection($c)
                if ($cfg.SharingEnabled) { $cfg.DisableSharing() }
            } catch { }
        }
    } catch { }
}

function Start-WifiDirectAp {
    param([string]$Ssid, [string]$Passphrase)
    Add-Type -AssemblyName System.Runtime.WindowsRuntime | Out-Null
    [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher, Windows.Devices.WiFiDirect, ContentType = WindowsRuntime] | Out-Null
    [Windows.Security.Credentials.PasswordCredential, Windows.Security.Credentials, ContentType = WindowsRuntime] | Out-Null

    $before = Get-NetAdapterNames
    $publisher = New-Object Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher
    $advertisement = $publisher.Advertisement
    $advertisement.IsAutonomousGroupOwnerEnabled = $true
    $legacy = $advertisement.LegacySettings
    $legacy.IsEnabled = $true
    $legacy.Ssid = $Ssid
    $cred = New-Object Windows.Security.Credentials.PasswordCredential('hotspot', $Passphrase)
    $legacy.Passphrase = $cred

    $publisher.Start()
    $script:WifiDirectPublisher = $publisher
    Write-Ui "هوت سبوت: شبكة Wi-Fi Direct اشتغلت بالاسم $Ssid، بستنى الكارت..."

    $adapter = $null
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 800
        $now = Get-NetAdapterNames
        $diff = @($now | Where-Object { $before -notcontains $_ })
        if ($diff.Count -gt 0) {
            $adapter = Get-NetAdapter -IncludeHidden -Name $diff[0] -ErrorAction SilentlyContinue
            if ($adapter) { break }
        }
    }
    if (-not $adapter) {
        try { $publisher.Stop() } catch { }
        $script:WifiDirectPublisher = $null
        throw 'الشبكة قامت بس الكارت الافتراضي مش ظهر (الدرايفر مش بيدعم Wi-Fi Direct Group Owner).'
    }
    Write-Ui "هوت سبوت: الكارت الافتراضي: $($adapter.Name) [$($adapter.Status)]"
    return $adapter.Name
}

function Get-WifiAdapters {
    try {
        return @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue |
                 Where-Object { $_.PhysicalMediaType -eq 'Native 802.11' -or $_.InterfaceDescription -match 'Wi-?Fi|Wireless|WLAN|802\.11' })
    } catch { return @() }
}

function Get-HotspotDiagnostics {
    $d = [ordered]@{}
    try {
        $os = Get-CimInstance Win32_OperatingSystem
        $d.OsName = [string]$os.Caption
        $d.OsBuild = [int]$os.BuildNumber
    } catch { $d.OsName = 'unknown'; $d.OsBuild = 0 }

    $wifi = Get-WifiAdapters
    $d.WifiCount = $wifi.Count
    $d.WifiText = @($wifi | ForEach-Object { "$($_.Name) [$($_.Status)] - $($_.InterfaceDescription)" }) -join ' ; '

    $d.WlanSvc = $null
    $d.IcsSvc = $null
    try { $d.WlanSvc = Get-Service -Name 'WlanSvc' -ErrorAction Stop } catch { }
    try { $d.IcsSvc = Get-Service -Name 'icssvc' -ErrorAction Stop } catch { }

    $d.WinRtOk = $false
    $d.Capability = $null
    $d.CapabilityText = 'مش متاح'
    try {
        Add-Type -AssemblyName System.Runtime.WindowsRuntime | Out-Null
        [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType = WindowsRuntime] | Out-Null
        [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType = WindowsRuntime] | Out-Null
        $d.WinRtOk = $true
        $profile = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
        if ($profile) {
            $d.ProfileName = [string]$profile.ProfileName
            try {
                $cap = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($profile)
                $d.Capability = [int]$cap
                $d.CapabilityText = ConvertTo-HotspotCapabilityText -Capability ([int]$cap)
            } catch { $d.CapabilityText = 'ويندوز مش بيرد على سؤال القدرات (تصريح التطبيق)' }
        } else { $d.ProfileName = '' }
    } catch { $d.CapabilityText = 'WinRT مش متاح' }

    $d.PolicyFindings = @(Get-HotspotPolicyFindings)
    return [pscustomobject]$d
}

function ConvertTo-HotspotStatusText {
    param([int]$Status)
    switch ($Status) {
        0  { return 'شغّال' }
        2  { return 'اتصال الموبايل برودباند في الكمبيوتر مقفول.' }
        3  { return 'الواي فاي في الكمبيوتر مقفول. شغّله من إعدادات ويندوز أو اقفل «وضع الطيران».' }
        4  { return 'الاتصال بالشبكة أخد وقت أطول من المسموح. جرّب تاني.' }
        5  { return 'الشبكة الحالية مش بتسمح بالمشاركة.' }
        6  { return 'فيه عملية شغالة بالفعل. استنى ثانية وجرّب تاني.' }
        7  { return 'البلوتوث مقفول (مطلوب في بعض الحالات).' }
        8  { return 'اتصال النت محدود. افتح أي موقع في المتصفح الأول وجرّب تاني.' }
        9  { return 'الهوت سبوت شغّال بالفعل.' }
        10 { return 'الكارت بيرفض النطاق المطلوب (مثلاً 6GHz محتاج أنتين). جرّب نطاق 2.4GHz.' }
        11 { return 'تعارض بين نطاق الهوت سبوت ونطاق اتصالك الحالي. جرّب نطاق 2.4GHz.' }
        default { return "فشل بسبب غير معروف (كود $Status)." }
    }
}

function ConvertTo-HotspotCapabilityText {
    param([int]$Capability)
    switch ($Capability) {
        0 { return 'مدعوم' }
        1 { return 'ممنوع بسياسة جروب بوليسي على الجهاز (Group Policy).' }
        2 { return 'الكارت أو الدرايفر مش بيدعم إنشاء شبكة لاسلكية (قيد هاردوير).' }
        3 { return 'ممنوع من مشغّل الشبكة.' }
        4 { return 'غير مدعوم في نسخة ويندوز دي (SKU).' }
        5 { return 'ناقص تطبيق مطلوب للمشاركة.' }
        6 { return 'ويندوز رافض المشاركة لسبب غير معروف.' }
        7 { return 'مش متاح للتطبيق ده (نقص تصريح في المانيفست) - مش عطل حقيقي في الغالب.' }
        default { return "حالة غير معروفة (كود $Capability)." }
    }
}

function Test-HotspotOn {
    if ($script:WifiDirectPublisher) { return $true }
    try {
        Add-Type -AssemblyName System.Runtime.WindowsRuntime | Out-Null
        [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType = WindowsRuntime] | Out-Null
        [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType = WindowsRuntime] | Out-Null
        $profile = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
        if (-not $profile) { return $false }
        $mgr = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($profile)
        return ([string]$mgr.TetheringOperationalState -eq 'On')
    } catch { return $false }
}

function Get-TetheringManager {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime | Out-Null
    [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType = WindowsRuntime] | Out-Null
    [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType = WindowsRuntime] | Out-Null
    $profile = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
    if (-not $profile) { throw 'الكمبيوتر نفسه مش متصل بالنت، فمفيش حاجة تتشارك. وصّل نت الأول.' }
    return [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($profile)
}

function Wait-WinRt($AsyncOperation, [Type]$ResultType) {
    $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    })[0]
    $netTask = $asTask.MakeGenericMethod($ResultType).Invoke($null, @($AsyncOperation))
    $netTask.Wait(-1) | Out-Null
    return $netTask.Result
}

function Wait-WinRtAction($AsyncAction) {
    $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction'
    })[0]
    $netTask = $asTask.Invoke($null, @($AsyncAction))
    $netTask.Wait(-1) | Out-Null
}

function Repair-HotspotPrerequisites {
    $fixed = @()
    $needsAdmin = @()
    foreach ($name in @('WlanSvc', 'icssvc')) {
        $svc = $null
        try { $svc = Get-Service -Name $name -ErrorAction Stop } catch { }
        if (-not $svc) {
            if ($name -eq 'WlanSvc') { Write-Ui "هوت سبوت: خدمة $name مش موجودة على الجهاز." }
            continue
        }
        if ($svc.Status -eq 'Running') { continue }
        if (-not (Test-Admin)) { $needsAdmin += "$name واقفة"; continue }
        try {
            if ($svc.StartType -eq 'Disabled') { Set-Service -Name $name -StartupType Manual -ErrorAction Stop }
            Start-Service -Name $name -ErrorAction Stop
            Write-Ui "هوت سبوت: شغّلت خدمة $name (كانت $($svc.Status))."
            $fixed += $name
        } catch {
            Write-Ui "هوت سبوت: مش عارف أشغّل خدمة $name : $($_.Exception.Message)"
            $needsAdmin += "$name مش بتشتغل"
        }
    }
    foreach ($ad in Get-WifiAdapters) {
        if ($ad.Status -eq 'Up') { continue }
        if ($ad.Status -eq 'Disabled' -and (Test-Admin)) {
            try {
                Enable-NetAdapter -Name $ad.Name -Confirm:$false -ErrorAction Stop
                Write-Ui "هوت سبوت: شغّلت كارت الواي فاي $($ad.Name) (كان مقفول)."
                $fixed += $ad.Name
            } catch { Write-Ui "هوت سبوت: مش عارف أشغّل الكارت $($ad.Name): $($_.Exception.Message)" }
        }
    }
    return [pscustomobject]@{ Fixed = $fixed; NeedsAdmin = $needsAdmin }
}

function Get-WifiAdapterReport {
    $out = @()
    foreach ($ad in Get-WifiAdapters) {
        $bus = ''
        try { $bus = [string]$ad.BusType } catch { }
        $kind = 'داخلي'
        if ($bus -match 'USB' -or $ad.InterfaceDescription -match 'USB') { $kind = 'خارجي (USB)' }
        $out += [pscustomobject]@{ Name = $ad.Name; Desc = $ad.InterfaceDescription; Status = [string]$ad.Status; Kind = $kind }
    }
    return $out
}

# Read-only. Changes nothing on the machine.
function Get-HotspotScan {
    $diag = Get-HotspotDiagnostics
    $adapters = @(Get-WifiAdapterReport)
    $locks = @($diag.PolicyFindings | Where-Object { $_.Blocking })

    $blockers = @()
    $actions = @()
    if ($adapters.Count -eq 0) { $blockers += 'مفيش كارت واي فاي على الجهاز.' }
    foreach ($l in $locks) { $blockers += ('قفل سياسة: ' + $l.Label) }
    if ($diag.WlanSvc -and [string]$diag.WlanSvc.Status -ne 'Running') {
        $blockers += ('خدمة WLAN AutoConfig (WlanSvc) واقفة: ' + [string]$diag.WlanSvc.Status)
    }
    if ($diag.IcsSvc -and [string]$diag.IcsSvc.Status -ne 'Running') {
        $blockers += ('خدمة Windows Mobile Hotspot (icssvc) واقفة: ' + [string]$diag.IcsSvc.Status)
    }
    $up = @($adapters | Where-Object { $_.Status -eq 'Up' })
    if ($adapters.Count -gt 0 -and $up.Count -eq 0) { $blockers += 'الواي فاي مقفول (مفيش كارت شغّال).' }
    if ($null -ne $diag.Capability -and [int]$diag.Capability -eq 2) {
        $blockers += 'ويندوز بيقول إن الكارت/الدرايفر مش بيدعم إنشاء شبكة (قيد هاردوير).'
    }

    if ($adapters.Count -gt 0) {
        foreach ($l in $locks) { $actions += ('هرفع القفل مؤقتاً: ' + $l.Label) }
        if ($diag.WlanSvc -and [string]$diag.WlanSvc.Status -ne 'Running') { $actions += 'هشغّل خدمة WlanSvc.' }
        if ($diag.IcsSvc -and [string]$diag.IcsSvc.Status -ne 'Running') { $actions += 'هشغّل خدمة icssvc.' }
        $actions += 'هعمل شبكة Wi-Fi خاصة من البرنامج (Wi-Fi Direct) بالاسم المحفوظ.'
        $actions += 'هوصل نت الكمبيوتر على الشبكة دي بمشاركة الاتصال.'
        $actions += 'لو الطريقة دي فشلت: هجرّب واجهة ويندوز الرسمية، وبعدين الطريقة القديمة (hostednetwork).'
    }

    $recorded = @(
        'سجل النظام (Event Log ← System) بيسجل تشغيل/إيقاف أي خدمة.',
        'سجل WLAN-AutoConfig بيسجل تشغيل/إيقاف الشبكة اللاسلكية.',
        'كارت شبكة افتراضي بيظهر في Device Manager وقت التشغيل بس.',
        'ملف لوج محلي في مجلد البرنامج (usb-net-share.log).'
    )
    if ($locks.Count -gt 0) { $recorded += 'سجل Group Policy ممكن يسجل تطبيق السياسة تاني بعد ما أرجّعها.' }
    $recorded += 'لو الجهاز متسجل في إدارة (MDM/دومين): السياسة هترجع تتطبق لوحدها بعد فترة (غالباً 90 دقيقة أو عند إعادة التشغيل) والجهاز بيبلّغ بحالته.'

    $verdict = 'yes'
    $verdictText = 'الكارت بيدعم إنشاء شبكة — نقدر نشغّل الهوت سبوت من البرنامج.'
    if ($adapters.Count -eq 0) {
        $verdict = 'no'
        $verdictText = 'مفيش كارت واي فاي. مفيش برنامج يقدر يعمل هوت سبوت من غير كارت.'
    } elseif ($null -ne $diag.Capability -and [int]$diag.Capability -eq 2) {
        $verdict = 'maybe'
        $verdictText = 'الطريقة الرسمية مقفولة بقيد هاردوير. هنحاول Wi-Fi Direct الأول — لو فشل كمان، المشكلة في الدرايفر ومفيش حل برمجي.'
    } elseif ($up.Count -eq 0) {
        $verdict = 'maybe'
        $verdictText = 'الواي فاي مقفول دلوقتي. شغّله الأول وبعدها نقدر نعمل الشبكة.'
    }

    return [pscustomobject]@{
        Adapters    = $adapters
        Blockers    = $blockers
        Actions     = $actions
        Recorded    = $recorded
        Verdict     = $verdict
        VerdictText = $verdictText
        Diag        = $diag
        Locks       = $locks
    }
}

function Write-HotspotScanReport {
    $scan = Get-HotspotScan
    Write-Ui '================ نتيجة الفحص ================'
    Write-Ui ('الحكم: ' + $scan.VerdictText)
    if ($scan.Adapters.Count -eq 0) {
        Write-Ui 'كروت الواي فاي: مفيش.'
    } else {
        Write-Ui 'كروت الواي فاي اللي شايفها:'
        foreach ($a in $scan.Adapters) {
            Write-Ui ("  • {0} — {1} — {2}" -f $a.Name, $a.Kind, $a.Status)
        }
    }
    Write-Ui ('ويندوز: ' + $scan.Diag.OsName + ' (build ' + $scan.Diag.OsBuild + ')')
    Write-Ui ('قدرات المشاركة عند ويندوز: ' + $scan.Diag.CapabilityText)
    if ($scan.Blockers.Count -eq 0) {
        Write-Ui 'اللي بيمنع دلوقتي: مفيش حاجة ظاهرة.'
    } else {
        Write-Ui 'اللي بيمنع دلوقتي:'
        foreach ($b in $scan.Blockers) { Write-Ui ('  • ' + $b) }
    }
    if ($scan.Actions.Count -gt 0) {
        Write-Ui 'هعمل إيه لما تدوس «شغّل الشبكة»:'
        $i = 0
        foreach ($a in $scan.Actions) { $i++; Write-Ui ("  $i. $a") }
    }
    Write-Ui 'هيتسجل في الويندوز (مش على الشاشة، بس في السجلات):'
    foreach ($r in $scan.Recorded) { Write-Ui ('  • ' + $r) }
    Write-Ui 'تفاصيل تقنية:'
    Write-Ui ('  WlanSvc: ' + $(if ($scan.Diag.WlanSvc) { [string]$scan.Diag.WlanSvc.Status } else { 'مش موجودة' }))
    Write-Ui ('  icssvc : ' + $(if ($scan.Diag.IcsSvc) { [string]$scan.Diag.IcsSvc.Status } else { 'مش موجودة' }))
    Write-Ui ('  ملفات  : gnirehtet=' + $(if (Test-Path $script:GnExe) { 'موجود' } else { 'ناقص' }) + ' , adb=' + $(if (Test-Path $script:AdbExe) { 'موجود' } else { 'ناقص' }))
    Write-Ui ('  سياسات : ' + $(if ($scan.Diag.PolicyFindings.Count -eq 0) { 'مفيش مفاتيح سياسة في المواضع المعروفة' } else { (@($scan.Diag.PolicyFindings | ForEach-Object { $_.Name + '=' + $_.Value }) -join ' , ') }))
    Write-Ui '============================================'
    $script:ScanDone = $true
    return $scan
}

function Get-AndroidGuide {
    return @(
        '=== خطوات أندرويد (كابل) ===',
        '١) على الموبايل: الإعدادات ← حول الهاتف ← اضغط «رقم البنية» ٧ مرات.',
        '٢) رجوع ← خيارات المطور ← فعّل «تصحيح USB».',
        '٣) وصّل كابل داتا (كابل شحن بس مش هينفع).',
        '٤) لو ظهرت رسالة على الموبايل «السماح بتصحيح USB» اضغط Allow.',
        '٥) في البرنامج: قسم أندرويد ← «ابدأ المشاركة».',
        '٦) أول مرة بس: الموبايل هيسأل عن اتصال VPN ← اضغط OK.',
        'المفروض تشوف: في اللوج «بدأت المشاركة على …»، وعلى الموبايل علامة مفتاح في شريط الحالة، والنت شغال.',
        'الإيقاف: قسم أندرويد ← «إيقاف» (بيبعت STOP للتطبيق ويشيل أنفاق adb reverse).',
        'لو علامة المفتاح فضلت: افتح تطبيق Gnirehtet على الموبايل واضغط Stop.'
    )
}

function Get-IphoneGuide {
    return @(
        '=== خطوات آيفون (كابل) ===',
        'مرة واحدة بس:',
        '١) على الكمبيوتر: ثبّت Python 3 من python.org وفعّل «Add python.exe to PATH».',
        '٢) وصّل الآيفون بكابل داتا (مش كابل شحن).',
        '٣) في البرنامج: قسم آيفون ← «إعداد مرة واحدة» ← وافق على نافذة الصلاحية.',
        'بعد كده كل مرة:',
        '٤) وصّل الآيفون ← قسم آيفون ← «ابدأ المشاركة».',
        '٥) استنى ١٥–٢٥ ثانية.',
        'المفروض تشوف: في الآيفون الإعدادات ← Ethernet وفيه عنوان 192.168.137.x، والنت شغال.',
        'الإيقاف: قسم آيفون ← «إيقاف» (بيقفل المشاركة ويرجّع إعداد USB زي ما كان).',
        'ملاحظات: استيراد الصور من الآيفون بالكابل بيقف بعد الإعداد (ترجّعه بـ iphone-uninstall.ps1).',
        'ولو تحديث ويندوز رجّع درايفر Apple القديم، شغّل «إعداد مرة واحدة» تاني.'
    )
}

function Start-Hotspot {
    Write-Ui 'هوت سبوت: بفحص الجهاز...'
    $diag = Get-HotspotDiagnostics
    Write-Ui ("هوت سبوت: ويندوز {0} (build {1})" -f $diag.OsName, $diag.OsBuild)
    if ($diag.WifiCount -eq 0) {
        Write-Ui 'هوت سبوت: مفيش كارت واي فاي على الجهاز.'
        Write-Ui 'هوت سبوت: الهوت سبوت محتاج كارت واي فاي بيدعم إنشاء شبكة. استخدم كابل USB أو كارت واي فاي خارجي.'
        return $false
    }
    Write-Ui "هوت سبوت: كروت الواي فاي: $($diag.WifiText)"
    Write-Ui "هوت سبوت: القدرات (من ويندوز): $($diag.CapabilityText)"

    $repair = Repair-HotspotPrerequisites
    if ($repair.NeedsAdmin.Count -gt 0) {
        Write-Ui ('هوت سبوت: محتاج صلاحية مدير عشان أصلح: ' + ($repair.NeedsAdmin -join ' , '))
        return 'needsadmin'
    }

    $locks = @($diag.PolicyFindings | Where-Object { $_.Blocking })
    if ($locks.Count -gt 0) {
        $names = @($locks | ForEach-Object { $_.Label }) -join ' , '
        Write-Ui "هوت سبوت: لقيت قفل سياسة: $names"
        if (-not (Test-Admin)) {
            Write-Ui 'هوت سبوت: محتاج صلاحية مدير عشان أرفع القفل مؤقتاً.'
            return 'needsadmin'
        }
        $null = Suspend-HotspotPolicy
    } else {
        Write-Ui 'هوت سبوت: مفيش قفل سياسة في المواضع المعروفة.'
    }

    $settings = Get-OrCreateSettings
    $ssid = $settings.HotspotSsid
    $pass = $settings.HotspotPassword
    $uplink = Get-UplinkName
    if ($uplink) { Write-Ui "هوت سبوت: النت جاي من: $uplink" } else { Write-Ui 'هوت سبوت: مش لاقي اتصال نت رئيسي أشاركه.' }

    # (1) own access point through Wi-Fi Direct
    Write-Ui 'هوت سبوت: (١) بشغّل شبكة خاصة من البرنامج (Wi-Fi Direct)...'
    try {
        $adapterName = Start-WifiDirectAp -Ssid $ssid -Passphrase $pass
        if ($uplink) {
            try { Enable-IcsShare -PublicName $uplink -PrivateName $adapterName }
            catch { Write-Ui "هوت سبوت: الشبكة قامت بس المشاركة فشلت: $($_.Exception.Message)" }
        }
        Save-State @{ Hotspot = 'wifidirect'; Adapter = $adapterName; Ssid = $ssid }
        $script:ScanDone = $false
        Write-Ui "هوت سبوت: شغّال من البرنامج. الشبكة: $ssid — كلمة السر: $pass"
        Write-Ui 'هوت سبوت: على الموبايل افتح الواي فاي واختار الشبكة دي.'
        return $true
    } catch {
        Write-Ui "هوت سبوت: (١) فشل: $($_.Exception.Message)"
    }

    # (2) the same API the Settings page uses
    Write-Ui 'هوت سبوت: (٢) بجرّب واجهة ويندوز الرسمية (NetworkOperatorTetheringManager)...'
    try {
        $mgr = Get-TetheringManager
        foreach ($band in @('Auto', 'TwoPointFourGigahertz')) {
            try {
                $cfg = New-Object Windows.Networking.NetworkOperators.NetworkOperatorTetheringAccessPointConfiguration
                $cfg.Ssid = $ssid
                $cfg.Passphrase = $pass
                if ($band -ne 'Auto') {
                    try { $cfg.Band = [Windows.Networking.NetworkOperators.TetheringWiFiBand]::$band } catch { }
                }
                Wait-WinRtAction ($mgr.ConfigureAccessPointAsync($cfg))
            } catch {
                Write-Ui "هوت سبوت: مش عارف أظبط اسم/كلمة سر الشبكة: $($_.Exception.Message)"
            }
            $result = Wait-WinRt ($mgr.StartTetheringAsync()) ([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult])
            $status = [int]$result.Status
            Write-Ui ("هوت سبوت: نتيجة واجهة ويندوز (نطاق $band): " + (ConvertTo-HotspotStatusText -Status $status))
            if ($status -eq 0 -or $status -eq 9) {
                Save-State @{ Hotspot = 'manager'; Ssid = $ssid }
                Write-Ui "هوت سبوت: شغّال. الشبكة: $ssid — كلمة السر: $pass"
                return $true
            }
            if ($status -ne 10 -and $status -ne 11) { break }
        }
    } catch {
        Write-Ui "هوت سبوت: (٢) فشل: $($_.Exception.Message)"
    }

    # (3) legacy hosted network
    Write-Ui 'هوت سبوت: (٣) بجرّب الطريقة القديمة (netsh hostednetwork)...'
    try {
        $before = Get-NetAdapterNames
        $setOut = Invoke-Hidden -FilePath 'netsh.exe' -Arguments @('wlan', 'set', 'hostednetwork', 'mode=allow', ("ssid=$ssid"), ("key=$pass"))
        foreach ($l in @(($setOut.Out + "`n" + $setOut.Err) -split "`r?`n")) { if ($l.Trim()) { Write-Ui "netsh: $l" } }
        $startOut = Invoke-Hidden -FilePath 'netsh.exe' -Arguments @('wlan', 'start', 'hostednetwork')
        foreach ($l in @(($startOut.Out + "`n" + $startOut.Err) -split "`r?`n")) { if ($l.Trim()) { Write-Ui "netsh: $l" } }
        Start-Sleep -Seconds 3
        $now = Get-NetAdapterNames
        $diff = @($now | Where-Object { $before -notcontains $_ })
        if ($diff.Count -gt 0) {
            if ($uplink) {
                try { Enable-IcsShare -PublicName $uplink -PrivateName $diff[0] }
                catch { Write-Ui "هوت سبوت: الشبكة القديمة قامت بس المشاركة فشلت: $($_.Exception.Message)" }
            }
            Save-State @{ Hotspot = 'hostednetwork'; Adapter = $diff[0]; Ssid = $ssid }
            Write-Ui "هوت سبوت: شغّال بالطريقة القديمة. الشبكة: $ssid — كلمة السر: $pass"
            return $true
        }
        Write-Ui 'هوت سبوت: (٣) الطريقة القديمة ما قامتش (شوف نص netsh فوق).'
    } catch {
        Write-Ui "هوت سبوت: (٣) مش متاحة: $($_.Exception.Message)"
    }

    if ($locks.Count -gt 0) {
        Write-Ui 'هوت سبوت: الخلاصة: كان فيه قفل سياسة ورفعته، وبرضه الشبكة مش قامت — يعني المشكلة في الكارت/الدرايفر نفسه مش في السياسة.'
    } else {
        Write-Ui 'هوت سبوت: الخلاصة: مفيش قفل سياسة، واللي بيمنع هو الكارت/الدرايفر نفسه. مفيش برنامج يقدر يخليه يعمل شبكة.'
    }
    Write-Ui 'هوت سبوت: البدائل: كابل USB (أندرويد/آيفون) أو كارت واي فاي خارجي بيدعم Soft AP / Wi-Fi Direct.'
    return $false
}

function Stop-Hotspot {
    $st = Read-State
    if ($script:WifiDirectPublisher) {
        try { $script:WifiDirectPublisher.Stop(); Write-Ui 'هوت سبوت: قفلت شبكة Wi-Fi Direct.' } catch { }
        $script:WifiDirectPublisher = $null
    }
    if ($st -and $st.Hotspot -eq 'manager') {
        try {
            $mgr = Get-TetheringManager
            $r = Wait-WinRt ($mgr.StopTetheringAsync()) ([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult])
            Write-Ui ("هوت سبوت: إيقاف واجهة ويندوز -> " + (ConvertTo-HotspotStatusText -Status ([int]$r.Status)))
        } catch { Write-Ui "هوت سبوت: $($_.Exception.Message)" }
    }
    try { $null = Invoke-Hidden -FilePath 'netsh.exe' -Arguments @('wlan', 'stop', 'hostednetwork') } catch { }
    Disable-AllIcs
    $restored = Restore-HotspotPolicy
    if ($restored.Count -gt 0) { Write-Ui 'هوت سبوت: رجّعت إعدادات الجهاز الأصلية زي ما كانت.' }
    Clear-State
    Write-Ui 'هوت سبوت: تم الإيقاف.'
}

function Invoke-HotspotStartupCleanup {
    $st = Read-State
    $leftover = $false
    if (Test-Path $script:PolicyBackup) { $leftover = $true }
    if ($st -and $st.Hotspot) { $leftover = $true }
    if (-not $leftover) { return }
    Write-Ui 'هوت سبوت: لقيت بقايا مشاركة من مرة سابقة، بنضّفها وبترجّع الإعدادات.'
    Disable-AllIcs
    $null = Restore-HotspotPolicy
    Clear-State
}

# ----------------------------------------------------------------------------- status

function Get-StatusText {
    $lines = @()
    $lines += "USB Net Share $($script:Version)"
    $lines += 'الملفات:'
    $lines += ('  gnirehtet : ' + $(if (Test-Path $script:GnExe) { 'موجود' } else { 'ناقص - شغّل install.cmd' }))
    $lines += ('  adb       : ' + $(if (Test-Path $script:AdbExe) { 'موجود' } else { 'ناقص - شغّل install.cmd' }))
    $lines += 'أندرويد:'
    $devices = Get-AdbDevices
    if ($devices.Count -eq 0) { $lines += '  الأجهزة  : مفيش' }
    else { foreach ($d in $devices) { $lines += "  الجهاز   : $($d.Serial) [$($d.State)]" } }
    $lines += ('  المشاركة : ' + $(if (Test-GnirehtetRunning) { 'شغالة' } else { 'واقفة' }))
    if (Test-Path $script:AdbExe) {
        try {
            $rev = (Invoke-Hidden -FilePath $script:AdbExe -Arguments @('reverse', '--list') -TimeoutSeconds 30).Out
            $lines += ('  reverse   : ' + $(if ($rev) { ($rev -join ' | ') } else { 'مفيش' }))
        } catch { }
    }
    $lines += 'آيفون:'
    $lines += ('  الجهاز   : ' + (Get-IphoneInfo).Text)
    $lines += ('  Python    : ' + $(if (Get-Command python -ErrorAction SilentlyContinue) { 'موجود' } else { 'ناقص' }))
    $lines += ('  libusb0   : ' + $(if (Get-Service libusb0 -ErrorAction SilentlyContinue) { 'متثبت' } else { 'مش متثبت (إعداد مرة واحدة)' }))
    $lines += 'هوت سبوت:'
    $d = Get-HotspotDiagnostics
    $lines += ('  ويندوز    : ' + $d.OsName + ' build ' + $d.OsBuild)
    $lines += ('  واي فاي   : ' + $(if ($d.WifiCount -eq 0) { 'مفيش كارت' } else { $d.WifiText }))
    $lines += ('  WlanSvc   : ' + $(if ($d.WlanSvc) { [string]$d.WlanSvc.Status } else { 'مش موجودة' }))
    $lines += ('  icssvc    : ' + $(if ($d.IcsSvc) { [string]$d.IcsSvc.Status } else { 'مش موجودة' }))
    $lines += ('  القدرات   : ' + $d.CapabilityText)
    $lines += ('  شغّال؟    : ' + $(if (Test-HotspotOn) { 'أيوه' } else { 'لأ' }))
    return $lines
}

# ----------------------------------------------------------------------------- gui

function New-Card {
    param([string]$Title, [int]$Top, [int]$Height)
    $box = New-Object System.Windows.Forms.GroupBox
    $box.Text = $Title
    $box.Location = New-Object System.Drawing.Point(18, $Top)
    $box.Size = New-Object System.Drawing.Size(724, $Height)
    $box.Font = New-Object System.Drawing.Font('Segoe UI', 10, [System.Drawing.FontStyle]::Bold)
    return $box
}

function New-Btn {
    param([string]$Text, [int]$X, [int]$Y, [int]$W, [int]$H, [bool]$Primary = $false)
    $b = New-Object System.Windows.Forms.Button
    $b.Text = $Text
    $b.Location = New-Object System.Drawing.Point($X, $Y)
    $b.Size = New-Object System.Drawing.Size($W, $H)
    $b.FlatStyle = 'Flat'
    $b.Font = New-Object System.Drawing.Font('Segoe UI', 9.5)
    if ($Primary) {
        $b.BackColor = [System.Drawing.Color]::FromArgb(31, 111, 235)
        $b.ForeColor = [System.Drawing.Color]::White
        $b.FlatAppearance.BorderSize = 0
    } else {
        $b.BackColor = [System.Drawing.Color]::FromArgb(246, 248, 250)
        $b.FlatAppearance.BorderColor = [System.Drawing.Color]::FromArgb(208, 215, 222)
    }
    return $b
}

function New-Lbl {
    param([string]$Text, [int]$X, [int]$Y, [int]$W, [int]$H, [int]$Size = 9.5, [bool]$Bold = $false)
    $l = New-Object System.Windows.Forms.Label
    $l.Text = $Text
    $l.Location = New-Object System.Drawing.Point($X, $Y)
    $l.Size = New-Object System.Drawing.Size($W, $H)
    if ($Bold) { $l.Font = New-Object System.Drawing.Font('Segoe UI', $Size, [System.Drawing.FontStyle]::Bold) }
    else { $l.Font = New-Object System.Drawing.Font('Segoe UI', $Size) }
    return $l
}

function Update-GuiStatus {
    param($LblAndroid, $LblIphone, $LblHotspot, $LblFiles)
    try {
        $devices = Get-AdbDevices
        $state = if (Test-GnirehtetRunning) { 'شغالة' } else { 'واقفة' }
        if ($devices.Count -eq 0) {
            $LblAndroid.Text = "مفيش جهاز متصل — المشاركة: $state"
        } else {
            $parts = @()
            foreach ($d in $devices) {
                if ($d.State -eq 'device') { $parts += "$($d.Serial) (جاهز)" }
                elseif ($d.State -eq 'unauthorized') { $parts += "$($d.Serial) (محتاج Allow على الموبايل)" }
                else { $parts += "$($d.Serial) ($($d.State))" }
            }
            $LblAndroid.Text = (($parts -join ' , ') + " — المشاركة: $state")
        }
    } catch { $LblAndroid.Text = 'تعذّر قراءة الحالة' }
    try { $LblIphone.Text = (Get-IphoneInfo).Text } catch { $LblIphone.Text = 'تعذّر قراءة الحالة' }
    try {
        if (Test-HotspotOn) { $LblHotspot.Text = 'شغّال' } else { $LblHotspot.Text = 'واقف' }
    } catch { $LblHotspot.Text = 'غير معروف' }
    try {
        $missing = @()
        if (-not (Test-Path $script:GnExe)) { $missing += 'gnirehtet' }
        if (-not (Test-Path $script:AdbExe)) { $missing += 'adb' }
        if ($missing.Count -gt 0) { $LblFiles.Text = 'ناقص: ' + ($missing -join ' , ') + ' — شغّل install.cmd'; $LblFiles.ForeColor = [System.Drawing.Color]::Firebrick }
        else { $LblFiles.Text = "الملفات جاهزة — الإصدار $($script:Version)"; $LblFiles.ForeColor = [System.Drawing.Color]::DarkGreen }
    } catch { }
}

function Show-Gui {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    [System.Windows.Forms.Application]::EnableVisualStyles()

    $form = New-Object System.Windows.Forms.Form
    $form.Text = 'USB Net Share'
    $form.Size = New-Object System.Drawing.Size(790, 860)
    $form.MinimumSize = New-Object System.Drawing.Size(770, 800)
    $form.StartPosition = 'CenterScreen'
    $form.RightToLeft = 'Yes'
    $form.Font = New-Object System.Drawing.Font('Segoe UI', 9.5)
    $form.BackColor = [System.Drawing.Color]::FromArgb(250, 251, 252)
    try { if (Test-Path $script:IconPath) { $form.Icon = New-Object System.Drawing.Icon($script:IconPath) } } catch { }

    # header
    $header = New-Object System.Windows.Forms.Panel
    $header.Location = New-Object System.Drawing.Point(0, 0)
    $header.Size = New-Object System.Drawing.Size(790, 72)
    $header.BackColor = [System.Drawing.Color]::FromArgb(22, 27, 34)
    $form.Controls.Add($header)

    $hTitle = New-Lbl 'USB Net Share' 24 12 300 30 15 $true
    $hTitle.ForeColor = [System.Drawing.Color]::White
    $header.Controls.Add($hTitle)

    $hSub = New-Lbl 'نت الكمبيوتر على موبايلك بالكابل — وهوت سبوت واي فاي لما ويندوز يرفض' 24 42 620 22 9.5 $false
    $hSub.ForeColor = [System.Drawing.Color]::FromArgb(201, 209, 217)
    $header.Controls.Add($hSub)

    $lblFiles = New-Lbl '' 18 80 724 20 8.5 $false
    $form.Controls.Add($lblFiles)

    # android
    $boxA = New-Card 'أندرويد — كابل + تصحيح USB' 106 104
    $form.Controls.Add($boxA)
    $lblAndroid = New-Lbl '' 14 26 694 22 9.5 $false
    $boxA.Controls.Add($lblAndroid)
    $btnAStart = New-Btn 'ابدأ المشاركة' 548 58 150 36 $true
    $btnAStop = New-Btn 'إيقاف' 388 58 150 36 $false
    $boxA.Controls.Add($btnAStart)
    $boxA.Controls.Add($btnAStop)

    # iphone
    $boxI = New-Card 'آيفون — USB Ethernet (إعداد مرة واحدة)' 216 104
    $form.Controls.Add($boxI)
    $lblIphone = New-Lbl '' 14 26 694 22 9.5 $false
    $boxI.Controls.Add($lblIphone)
    $btnIStart = New-Btn 'ابدأ المشاركة' 548 58 150 36 $true
    $btnIStop = New-Btn 'إيقاف' 388 58 150 36 $false
    $btnISetup = New-Btn 'إعداد مرة واحدة' 210 58 170 36 $false
    $boxI.Controls.Add($btnIStart)
    $boxI.Controls.Add($btnIStop)
    $boxI.Controls.Add($btnISetup)

    # hotspot
    $boxH = New-Card 'هوت سبوت واي فاي — إصلاح وتشغيل' 326 168
    $form.Controls.Add($boxH)
    $lblHotspot = New-Lbl '' 14 26 200 22 9.5 $true
    $boxH.Controls.Add($lblHotspot)

    $lblSsid = New-Lbl 'اسم الشبكة' 560 30 150 20 9 $false
    $txtSsid = New-Object System.Windows.Forms.TextBox
    $txtSsid.Location = New-Object System.Drawing.Point(420, 28)
    $txtSsid.Size = New-Object System.Drawing.Size(136, 26)
    $boxH.Controls.Add($txtSsid)
    $boxH.Controls.Add($lblSsid)

    $lblPass = New-Lbl 'كلمة السر' 290 30 110 20 9 $false
    $txtPass = New-Object System.Windows.Forms.TextBox
    $txtPass.Location = New-Object System.Drawing.Point(150, 28)
    $txtPass.Size = New-Object System.Drawing.Size(136, 26)
    $boxH.Controls.Add($txtPass)
    $boxH.Controls.Add($lblPass)

    $btnHStart = New-Btn 'شغّل شبكة من البرنامج' 528 66 170 36 $true
    $btnHStop = New-Btn 'إيقاف' 388 66 150 36 $false
    $btnHDiag = New-Btn 'فحص (بدون تغيير)' 268 66 110 36 $false
    $boxH.Controls.Add($btnHStart)
    $boxH.Controls.Add($btnHStop)
    $boxH.Controls.Add($btnHDiag)

    $lblHotspotNote = New-Lbl 'البرنامج بيعمل شبكة من جوّه نفسه (Wi-Fi Direct) من غير ما يفتح إعدادات ويندوز ومن غير أي إشعار. لو فيه قفل سياسة بيرفعه مؤقتاً وبيرجّعه زي ما كان عند الإيقاف. ولو المشكلة في الدرايفر نفسه بيقولك صريح.' 24 112 690 44 8.5 $false
    $lblHotspotNote.ForeColor = [System.Drawing.Color]::FromArgb(87, 96, 106)
    $boxH.Controls.Add($lblHotspotNote)

    # bottom
    $btnStopAll = New-Btn 'إيقاف الكل وفصل الاتصال' 18 506 220 40 $false
    $btnStopAll.BackColor = [System.Drawing.Color]::FromArgb(255, 235, 235)
    $form.Controls.Add($btnStopAll)
    $btnDiag = New-Btn 'تشخيص كامل' 246 506 110 40 $false
    $form.Controls.Add($btnDiag)
    $btnGuideA = New-Btn 'خطوات أندرويد' 364 506 140 40 $false
    $form.Controls.Add($btnGuideA)
    $btnGuideI = New-Btn 'خطوات آيفون' 512 506 140 40 $false
    $form.Controls.Add($btnGuideI)

    $lnkRepo = New-Object System.Windows.Forms.LinkLabel
    $lnkRepo.Text = 'github.com/manhaaji/usb-net-share'
    $lnkRepo.Location = New-Object System.Drawing.Point(18, 548)
    $lnkRepo.Size = New-Object System.Drawing.Size(340, 18)
    $lnkRepo.Font = New-Object System.Drawing.Font('Segoe UI', 8.5)
    $lnkRepo.Add_LinkClicked({ try { Start-Process 'https://github.com/manhaaji/usb-net-share' } catch { } })
    $form.Controls.Add($lnkRepo)

    $log = New-Object System.Windows.Forms.TextBox
    $log.Multiline = $true
    $log.ScrollBars = 'Vertical'
    $log.ReadOnly = $true
    $log.WordWrap = $false
    $log.Font = New-Object System.Drawing.Font('Consolas', 9)
    $log.Location = New-Object System.Drawing.Point(18, 568)
    $log.Size = New-Object System.Drawing.Size(724, 228)
    $log.Anchor = 'Top,Left,Right,Bottom'
    $log.BackColor = [System.Drawing.Color]::White
    $form.Controls.Add($log)
    $script:LogBox = $log

    $settings = Get-OrCreateSettings
    $txtSsid.Text = $settings.HotspotSsid
    $txtPass.Text = $settings.HotspotPassword

    Invoke-HotspotStartupCleanup
    Write-Ui "USB Net Share $($script:Version) — جاهز."
    if (Test-Admin) { Write-Ui 'البرنامج شغّال بصلاحية مدير: كل حاجة بتحصل من غير أي نافذة أو إشعار.' }
    else { Write-Ui 'البرنامج شغّال بدون صلاحية مدير: المهام اللي محتاجة صلاحية هتطلبها مرة واحدة بس.' }

    $btnAStart.Add_Click({
        try { Start-Android } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
        Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles
    })
    $btnAStop.Add_Click({
        try { Stop-Android } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
        Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles
    })
    $btnIStart.Add_Click({
        try { Start-IphoneScript -Mode 'on' } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
        Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles
    })
    $btnIStop.Add_Click({
        try { Start-IphoneScript -Mode 'off' } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
        Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles
    })
    $btnISetup.Add_Click({
        try { Start-IphoneScript -Mode 'setup' } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
    })
    $btnHStart.Add_Click({
        if (-not $script:ScanDone) {
            $null = Write-HotspotScanReport
            Write-Ui 'هوت سبوت: ده الفحص — مقدرتش أغير أي حاجة لسه. لو موافق اضغط «شغّل شبكة من البرنامج» تاني وهننفّذ.'
            return
        }
        try {
            $s = [pscustomobject]@{ HotspotSsid = $txtSsid.Text.Trim(); HotspotPassword = $txtPass.Text.Trim() }
            if ($s.HotspotSsid.Length -ge 1 -and $s.HotspotPassword.Length -ge 8) { Save-Settings $s }
            else { Write-Ui 'هوت سبوت: كلمة السر لازم 8 حروف على الأقل — هستخدم المحفوظة.' }
            $r = Start-Hotspot
            if ($r -eq 'needsadmin') {
                Write-Ui 'هوت سبوت: هفتح نافذة بصلاحية مدير تكمل الإصلاح.'
                Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @(
                    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $PSCommandPath + '"'), '-Action', 'hotspot-fix'
                )
            }
        } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
        Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles
    })
    $btnHStop.Add_Click({
        try { Stop-Hotspot } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
        Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles
    })
    $btnHDiag.Add_Click({ $null = Write-HotspotScanReport })
    $btnDiag.Add_Click({
        foreach ($l in Get-StatusText) { Write-Ui $l }
    })
    $btnGuideA.Add_Click({ foreach ($l in Get-AndroidGuide) { Write-Ui $l } })
    $btnGuideI.Add_Click({ foreach ($l in Get-IphoneGuide) { Write-Ui $l } })
    $btnStopAll.Add_Click({
        try { Stop-Android } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
        try { Stop-Hotspot } catch { }
        try { Start-IphoneScript -Mode 'off' } catch { Write-Ui "خطأ: $($_.Exception.Message)" }
        Write-Ui 'إيقاف الكل: خلص. لو ظهرت نافذة الآيفون، استنى لحد ما تكتب USB SHARE OFF.'
        Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles
    })

    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = 4000
    $timer.Add_Tick({ Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles; Update-IphoneTail })
    $timer.Start()

    Update-GuiStatus $lblAndroid $lblIphone $lblHotspot $lblFiles
    [void]$form.ShowDialog()
    $timer.Stop()
}

# ----------------------------------------------------------------------------- selftest

function Invoke-SelfTest {
    $script:fails = 0
    function Check([string]$Name, [bool]$Ok, [string]$Detail = '') {
        if ($Ok) { Write-Host ("PASS  " + $Name) }
        else { Write-Host ("FAIL  " + $Name + ' ' + $Detail); $script:fails++ }
    }

    $parsed = ConvertFrom-AdbDevices -Lines @(
        'List of devices attached',
        ('R58M12ABCDE' + "`t" + 'device'),
        ('emulator-5554' + "`t" + 'offline'),
        '',
        '* daemon started successfully'
    )
    Check 'adb parse: count' ($parsed.Count -eq 2) "got $($parsed.Count)"
    Check 'adb parse: serial' ($parsed[0].Serial -eq 'R58M12ABCDE') "got $($parsed[0].Serial)"
    Check 'adb parse: state' ($parsed[1].State -eq 'offline') "got $($parsed[1].State)"
    $unauth = ConvertFrom-AdbDevices -Lines @(('abc123' + "`t" + 'unauthorized'))
    Check 'adb parse: unauthorized' ($unauth.Count -eq 1 -and $unauth[0].State -eq 'unauthorized')
    Check 'adb parse: empty' ((ConvertFrom-AdbDevices -Lines @('List of devices attached', '')).Count -eq 0)

    Check 'hotspot status text 3' ((ConvertTo-HotspotStatusText -Status 3).Length -gt 5)
    Check 'hotspot status text 0' ((ConvertTo-HotspotStatusText -Status 0) -eq 'شغّال')
    Check 'hotspot capability text 2' ((ConvertTo-HotspotCapabilityText -Capability 2).Length -gt 5)
    $p = New-HotspotPassword
    Check 'password length' ($p.Length -eq 12) "got $($p.Length)"

    Check 'app root' (Test-Path $script:AppRoot) $script:AppRoot
    Check 'iphone-share.ps1' (Test-Path (Join-Path $script:AppRoot 'iphone-share.ps1'))
    Check 'iphone-setup.ps1' (Test-Path (Join-Path $script:AppRoot 'iphone-setup.ps1'))
    Check 'iphone_mode.py' (Test-Path (Join-Path $script:AppRoot 'iphone_mode.py'))
    Check 'launcher (vbs)' (Test-Path (Join-Path $script:AppRoot 'UsbNetShare.vbs'))
    Check 'policy targets' ((Get-HotspotPolicyTargets).Count -ge 5) "got $((Get-HotspotPolicyTargets).Count)"
    Check 'hidden runner' ([bool](Get-Command Invoke-Hidden -ErrorAction SilentlyContinue))

    Write-Host ''
    if ($script:fails -eq 0) { Write-Host 'SELFTEST OK'; return 0 }
    Write-Host "SELFTEST FAILED: $($script:fails)"
    return 1
}

# ----------------------------------------------------------------------------- main

switch ($Action) {
    'gui'           { Show-Gui }
    'android-start' { Start-Android }
    'android-stop'  { Stop-Android }
    'iphone-setup'  { Start-IphoneScript -Mode 'setup' }
    'iphone-start'  { Start-IphoneScript -Mode 'on' }
    'iphone-stop'   { Start-IphoneScript -Mode 'off' }
    'iphone-run'    { Invoke-IphoneRun -Mode $IphoneMode }
    'hotspot-start' { $null = Start-Hotspot }
    'hotspot-stop'  { Stop-Hotspot }
    'hotspot-fix'   {
        $r = Start-Hotspot
        if ($r -eq 'needsadmin') { Write-Host 'Still needs admin. Run this window as administrator.' }
        if (-not [Console]::IsInputRedirected) { Write-Host ''; Write-Host 'Press any key to close...'; $null = $Host.UI.RawUI.ReadKey('NoEcho,IncludeKeyDown') }
    }
    'hotspot-diag'  { Get-StatusText | ForEach-Object { Write-Host $_ } }
    'hotspot-scan'  { $null = Write-HotspotScanReport }
    'stop-all'      { Stop-Android; Stop-Hotspot; Start-IphoneScript -Mode 'off' }
    'status'        { Get-StatusText | ForEach-Object { Write-Host $_ } }
    'selftest'      { exit (Invoke-SelfTest) }
}
