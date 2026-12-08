# Third-party notices

USB Net Share is a small front-end. Almost all of the real work is done by
projects written by other people, and every one of them keeps its own license.

## Gnirehtet (Android path)

- Project: Gnirehtet — https://github.com/Genymobile/gnirehtet
- Author: Genymobile / Romain Vimont
- License: Apache License 2.0
- Version used: v2.5.1, Windows x64 build (`gnirehtet-rust-win64-v2.5.1.zip`)
- SHA-256: `7f5b1063e7895182aa60def1437e50363c3758144088dcd079037bb7c3c46a1c`

Not bundled in this repository. `install.ps1` downloads the release from
GitHub and verifies that SHA-256 before extracting it.

## Android SDK Platform Tools (adb)

- Project: Android SDK Platform-Tools — https://developer.android.com/studio/releases/platform-tools
- Author: Google LLC
- License: Android SDK license terms
- Downloaded by `install.ps1` from
  https://dl.google.com/android/repository/platform-tools-latest-windows.zip
  and only `adb.exe`, `AdbWinApi.dll` and `AdbWinUsbApi.dll` are kept.

## iphone-usb-reverse-tethering-windows (iPhone path)

- Project: https://github.com/0xaander/iphone-usb-reverse-tethering-windows
- Author: 0xaander
- License: MIT

The following files are copied unchanged into this repository and are the
work of that project: `USB-Share.ps1`, `Setup.ps1`, `Uninstall.ps1`,
`iphone_mode.py`. The only change is the file name (`USB-Share.ps1` becomes
`iphone-share.ps1`, `Setup.ps1` becomes `iphone-setup.ps1`, `Uninstall.ps1`
becomes `iphone-uninstall.ps1`) so they do not collide with this program's own
scripts. USB Net Share only calls them; the driver and registry logic is
theirs, not ours. If the upstream project is updated, its files can be
replaced as-is.

MIT License, Copyright (c) 0xaander:

```
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## libusb-win32

- Project: https://github.com/mcuee/libusb-win32 (release 1.4.0.2)
- License: LGPL-3.0 (driver and DLL)

Nothing from libusb-win32 is committed to this repository. The iPhone
one-time setup (`iphone-setup.ps1`) downloads the upstream 1.4.0.2 release,
verifies its SHA-256, and copies `libusb0.dll` and `libusb0.sys` itself.

## Python and pyusb

The iPhone path needs Python 3 on PATH and the `pyusb` package. Neither is
bundled; `Setup.ps1` installs `pyusb` with pip when it is missing.
