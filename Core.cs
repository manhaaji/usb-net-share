using Microsoft.Win32;
using System.Collections.Generic;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace UsbNetShare
{

namespace UsbNetShare
{
    internal static class Proc
    {
        public static string Run(string exe, string args, int timeoutMs = 60000, string cwd = null)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                if (!string.IsNullOrEmpty(cwd)) psi.WorkingDirectory = cwd;

                using (var p = Process.Start(psi))
                {
                    if (p == null) return "";
                    var outSb = new StringBuilder();
                    var errSb = new StringBuilder();
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (outSb) outSb.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (errSb) errSb.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(true); } catch { }
                        return outSb.ToString() + errSb.ToString() + "\n[انتهت المهلة]";
                    }
                    p.WaitForExit(2000);
                    string text = outSb.ToString();
                    if (errSb.Length > 0) text += (text.Length > 0 ? "\n" : "") + errSb.ToString();
                    return text.Trim();
                }
            }
            catch (Exception ex)
            {
                return "[فشل تشغيل " + Path.GetFileName(exe) + ": " + ex.Message + "]";
            }
        }

        public static Process Start(string exe, string args, string cwd = null)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (!string.IsNullOrEmpty(cwd)) psi.WorkingDirectory = cwd;
            return Process.Start(psi);
        }

        public static bool OnPath(string name)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in path.Split(';'))
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    if (File.Exists(Path.Combine(dir.Trim(), name))) return true;
                }
                catch { }
            }
            return false;
        }
    }

    internal static class Fetch
    {
        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            var c = new HttpClient();
            c.Timeout = TimeSpan.FromMinutes(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("UsbNetShare/1.0");
            return c;
        }

        public static async Task DownloadAsync(string url, string dest, IProgress<string> progress)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            string tmp = dest + ".part";
            using (var resp = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? -1;
                using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[81920];
                    long done = 0;
                    int n;
                    int lastPct = -1;
                    while ((n = await src.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf, 0, n).ConfigureAwait(false);
                        done += n;
                        if (total > 0 && progress != null)
                        {
                            int pct = (int)(done * 100 / total);
                            if (pct != lastPct && pct % 10 == 0) { lastPct = pct; progress.Report("نزّلت " + pct + "%"); }
                        }
                    }
                }
            }
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(tmp, dest);
        }

        public static string Sha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder();
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }

    /// <summary>Windows Internet Connection Sharing through the documented HNetCfg COM object.</summary>
    internal static class Ics
    {
        public class Conn
        {
            public object Raw;
            public string Name;
            public string DeviceName;
            public Guid Guid;
        }

        private static object _manager;

        private static object Manager()
        {
            if (_manager != null) return _manager;
            Type t = Type.GetTypeFromProgID("HNetCfg.HNetShare");
            if (t == null) throw new InvalidOperationException("مكوّن مشاركة الاتصال (HNetCfg.HNetShare) مش موجود على الجهاز.");
            _manager = Activator.CreateInstance(t);
            return _manager;
        }

        private static object GetProp(object o, string name)
        {
            return o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null);
        }

        private static object Call(object o, string name, object[] args)
        {
            return o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args);
        }

        public static bool Installed()
        {
            try { return Convert.ToBoolean(GetProp(Manager(), "SharingInstalled")); }
            catch { return false; }
        }

        public static List<Conn> Connections()
        {
            var list = new List<Conn>();
            object every = GetProp(Manager(), "EnumEveryConnection");
            foreach (object c in (IEnumerable)every)
            {
                object props = GetProp(c, "Properties");
                string name = Convert.ToString(GetProp(props, "Name"));
                string dev = "";
                try { dev = Convert.ToString(GetProp(props, "DeviceName")); } catch { }
                var g = Guid.Empty;
                try { g = new Guid(Convert.ToString(GetProp(props, "Guid"))); } catch { }
                list.Add(new Conn { Raw = c, Name = name, DeviceName = dev, Guid = g });
            }
            return list;
        }

        private static object ConfigFor(Conn c)
        {
            object mgr = Manager();
            return mgr.GetType().InvokeMember("INetSharingConfigurationForINetConnection",
                BindingFlags.GetProperty, null, mgr, new object[] { c.Raw });
        }

        public static bool IsShared(Conn c)
        {
            try { return Convert.ToBoolean(GetProp(ConfigFor(c), "SharingEnabled")); }
            catch { return false; }
        }

        public static void Share(Conn publicConn, Conn privateConn)
        {
            object pub = ConfigFor(publicConn);
            object priv = ConfigFor(privateConn);
            if (Convert.ToBoolean(GetProp(pub, "SharingEnabled"))) Call(pub, "DisableSharing", null);
            Call(pub, "EnableSharing", new object[] { 0 });   // 0 = public
            if (Convert.ToBoolean(GetProp(priv, "SharingEnabled"))) Call(priv, "DisableSharing", null);
            Call(priv, "EnableSharing", new object[] { 1 });  // 1 = private
        }

        public static void Unshare(Conn c)
        {
            try
            {
                object cfg = ConfigFor(c);
                if (Convert.ToBoolean(GetProp(cfg, "SharingEnabled"))) Call(cfg, "DisableSharing", null);
            }
            catch { }
        }

        public static void UnshareAll()
        {
            try
            {
                foreach (Conn c in Connections())
                {
                    if (IsShared(c)) Unshare(c);
                }
            }
            catch { }
        }
    }
}


namespace UsbNetShare
{
    internal class AdapterInfo
    {
        public string Name;
        public string Description;
        public string Status;
        public string Type;
        public bool HasGateway;
        public long SpeedMbps;
        public bool IsWireless;
    }

    internal class Diag
    {
        public bool IsAdmin;
        public string OsName = "";
        public string OsBuild = "";
        public List<AdapterInfo> Adapters = new List<AdapterInfo>();
        public string UplinkName = "";
        public string UplinkDescription = "";
        public string WifiName = "";
        public string IphoneName = "";
        public string WlanSvc = "";
        public string IcsSvc = "";
        public List<string> PolicyLocks = new List<string>();
        public bool IcsInstalled;
        public bool AdbPresent;
        public bool GnirehtetPresent;
        public bool PythonPresent;

        public bool HasWireless { get { return !string.IsNullOrEmpty(WifiName); } }
        public bool HasIphoneNic { get { return !string.IsNullOrEmpty(IphoneName); } }
    }

    internal static class Diagnostics
    {
        public static Diag Collect()
        {
            var d = new Diag();
            d.IsAdmin = IsAdmin();
            d.OsName = OsName();
            d.OsBuild = Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture);

            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                var a = new AdapterInfo
                {
                    Name = ni.Name,
                    Description = ni.Description,
                    Status = ni.OperationalStatus.ToString(),
                    Type = ni.NetworkInterfaceType.ToString(),
                    IsWireless = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211,
                    SpeedMbps = ni.Speed > 0 ? ni.Speed / 1000000 : 0
                };
                try
                {
                    foreach (GatewayIPAddressInformation gw in ni.GetIPProperties().GatewayAddresses)
                    {
                        if (gw.Address != null && !gw.Address.Equals(IPAddress.Any) && !gw.Address.Equals(IPAddress.IPv6Any))
                            a.HasGateway = true;
                    }
                }
                catch { }
                d.Adapters.Add(a);
            }

            foreach (AdapterInfo a in d.Adapters)
            {
                if (a.HasGateway && a.Status == "Up" && string.IsNullOrEmpty(d.UplinkName))
                {
                    d.UplinkName = a.Name;
                    d.UplinkDescription = a.Description;
                }
            }
            foreach (AdapterInfo a in d.Adapters)
            {
                if (a.IsWireless && string.IsNullOrEmpty(d.WifiName)) d.WifiName = a.Name;
            }
            foreach (AdapterInfo a in d.Adapters)
            {
                string hay = (a.Name + " " + a.Description).ToLowerInvariant();
                bool apple = hay.Contains("apple") || hay.Contains("iphone");
                bool ncmish = hay.Contains("ethernet") || hay.Contains("ncm") || hay.Contains("usb") || hay.Contains("mobile device");
                if (apple && ncmish) { d.IphoneName = a.Name; break; }
            }

            d.WlanSvc = ServiceState("WlanSvc");
            d.IcsSvc = ServiceState("icssvc");
            d.PolicyLocks = PolicyLocks();
            try { d.IcsInstalled = Ics.Installed(); } catch { d.IcsInstalled = false; }

            d.AdbPresent = System.IO.File.Exists(System.IO.Path.Combine(AppEnv.BinDir, "platform-tools", "adb.exe"));
            d.GnirehtetPresent = System.IO.File.Exists(System.IO.Path.Combine(AppEnv.BinDir, "gnirehtet", "gnirehtet.exe"));
            d.PythonPresent = Proc.OnPath("python.exe") || Proc.OnPath("python3.exe") || Proc.OnPath("py.exe");
            return d;
        }

        public static bool IsAdmin()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        private static string OsName()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (k != null)
                    {
                        string product = Convert.ToString(k.GetValue("ProductName"));
                        string display = Convert.ToString(k.GetValue("DisplayVersion"));
                        if (string.IsNullOrEmpty(display)) display = Convert.ToString(k.GetValue("ReleaseId"));
                        return (product + " " + display).Trim();
                    }
                }
            }
            catch { }
            return Environment.OSVersion.VersionString;
        }

        public static string ServiceState(string name)
        {
            string outp = Proc.Run("sc.exe", "query " + name, 15000);
            Match m = Regex.Match(outp, @"STATE\s*:\s*\d+\s+([A-Z_]+)");
            if (m.Success) return m.Groups[1].Value;
            return "غير معروفة";
        }

        public static List<string> PolicyLocks()
        {
            var found = new List<string>();
            var targets = new[]
            {
                new[] { @"SOFTWARE\Policies\Microsoft\Windows\Network Connections", "NC_ShowSharedAccessUI", "منع واجهة مشاركة الاتصال (Group Policy)" },
                new[] { @"SOFTWARE\Microsoft\PolicyManager\current\device\WiFi", "AllowWiFiHotSpotReporting", "سياسة MDM: منع الهوت سبوت" },
                new[] { @"SOFTWARE\Microsoft\PolicyManager\default\WiFi\AllowWiFiHotSpotReporting", "Value", "سياسة MDM (افتراضي): منع الهوت سبوت" },
                new[] { @"SOFTWARE\Microsoft\PolicyManager\current\device\WiFi", "AllowInternetSharing", "سياسة MDM: منع مشاركة الاتصال" },
                new[] { @"SOFTWARE\Microsoft\PolicyManager\default\WiFi\AllowInternetSharing", "Value", "سياسة MDM (افتراضي): منع مشاركة الاتصال" }
            };
            foreach (string[] t in targets)
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(t[0]))
                    {
                        if (k == null) continue;
                        object v = k.GetValue(t[1]);
                        if (v == null) continue;
                        int iv;
                        if (int.TryParse(Convert.ToString(v), out iv) && iv == 0) found.Add(t[2] + " = " + iv);
                    }
                }
                catch { }
            }
            return found;
        }

        public static string Report(Diag d)
        {
            var sb = new StringBuilder();
            sb.AppendLine("== الجهاز ==");
            sb.AppendLine("ويندوز: " + d.OsName + " (build " + d.OsBuild + ")");
            sb.AppendLine("صلاحية مدير: " + (d.IsAdmin ? "أيوه" : "لأ — البرنامج محتاج صلاحية مدير"));
            sb.AppendLine();
            sb.AppendLine("== كروت الشبكة ==");
            if (d.Adapters.Count == 0) sb.AppendLine("مفيش كروت شبكة ظاهرة.");
            foreach (AdapterInfo a in d.Adapters)
            {
                sb.AppendLine("• " + a.Name + " — " + a.Description);
                sb.AppendLine("   النوع: " + a.Type + " | الحالة: " + a.Status + " | السرعة: " + a.SpeedMbps + " ميجا" + (a.HasGateway ? " | عليه نت (بوابة)" : ""));
            }
            sb.AppendLine();
            sb.AppendLine("== الخدمات ==");
            sb.AppendLine("WLAN AutoConfig (WlanSvc): " + d.WlanSvc);
            sb.AppendLine("Windows Mobile Hotspot (icssvc): " + d.IcsSvc);
            sb.AppendLine("مكوّن مشاركة الاتصال (ICS): " + (d.IcsInstalled ? "متاح" : "مش متاح"));
            sb.AppendLine();
            sb.AppendLine("== اللي بيمنع ==");
            bool any = false;
            if (!d.HasWireless) { sb.AppendLine("• مفيش كارت واي فاي شغّال."); any = true; }
            foreach (string p in d.PolicyLocks) { sb.AppendLine("• قفل سياسة على الجهاز: " + p); any = true; }
            if (!string.Equals(d.WlanSvc, "RUNNING", StringComparison.OrdinalIgnoreCase)) { sb.AppendLine("• خدمة WlanSvc حالتها: " + d.WlanSvc); any = true; }
            if (!string.Equals(d.IcsSvc, "RUNNING", StringComparison.OrdinalIgnoreCase)) { sb.AppendLine("• خدمة الهوت سبوت icssvc حالتها: " + d.IcsSvc + " (بتتشغّل لوحدها لما تبدأ الهوت سبوت)"); }
            if (!d.IcsInstalled) { sb.AppendLine("• مكوّن مشاركة الاتصال مش متاح — الشير بالكابل مش هيشتغل."); any = true; }
            if (string.IsNullOrEmpty(d.UplinkName)) { sb.AppendLine("• مش لاقي اتصال نت رئيسي أشاركه."); any = true; }
            if (!any) sb.AppendLine("• مفيش حاجة ظاهرة بتمنع.");
            sb.AppendLine();
            sb.AppendLine("== الخطة ==");
            sb.AppendLine("1. أندرويد: أستخدم adb + Gnirehtet عن طريق الكابل (مش محتاج واي فاي ولا هوت سبوت).");
            sb.AppendLine("2. آيفون: أحوّل الآيفون لوضع Ethernet بالكابل، وأشارك النت عليه بمكوّن مشاركة الاتصال.");
            sb.AppendLine("3. الهوت سبوت: أجرّب مدير الهوت سبوت بتاع ويندوز (WinRT). لو مقفول بسياسة جهاز، مش هغيّر السياسة — هقولك.");
            sb.AppendLine();
            sb.AppendLine("== اللي هيتسجل في الويندوز ==");
            sb.AppendLine("• تشغيل/إيقاف الخدمات بيتسجل في System event log وسجل WLAN-AutoConfig.");
            sb.AppendLine("• كارت الشبكة الافتراضي بيبان في Device Manager وقت التشغيل.");
            sb.AppendLine("• لو الجهاز متسجل في إدارة (Intune/MDM)، حالة الجهاز بتتبلّغ عندهم عادي.");
            sb.AppendLine("• مفيش نوافذ إعدادات ولا إشعارات من البرنامج. اللي بيظهر على الشاشة: طلب صلاحية المدير عند فتح البرنامج.");
            sb.AppendLine();
            sb.AppendLine("== الأدوات ==");
            sb.AppendLine("adb: " + (d.AdbPresent ? "متاح" : "هينزّل عند أول استخدام") + " | Gnirehtet: " + (d.GnirehtetPresent ? "متاح" : "هينزّل عند أول استخدام") + " | Python: " + (d.PythonPresent ? "موجود" : "مش موجود"));
            return sb.ToString();
        }
    }
}


namespace UsbNetShare
{
    internal static class AndroidShare
    {
        private const string GnUrl = "https://github.com/Genymobile/gnirehtet/releases/download/v2.5.1/gnirehtet-rust-win64-v2.5.1.zip";
        private const string GnSha = "7f5b1063e7895182aa60def1437e50363c3758144088dcd079037bb7c3c46a1c";
        private const string PtUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";

        private static Process _relay;
        private static string _serial = "";

        public static string AdbPath { get { return Path.Combine(AppEnv.BinDir, "platform-tools", "adb.exe"); } }
        public static string GnirehtetPath { get { return Path.Combine(AppEnv.BinDir, "gnirehtet", "gnirehtet.exe"); } }

        public static async Task EnsureAsync(IProgress<string> p)
        {
            Directory.CreateDirectory(AppEnv.BinDir);

            if (!File.Exists(AdbPath))
            {
                if (p != null) p.Report("بنزّل Android platform-tools (أول مرة بس)...");
                string zip = Path.Combine(AppEnv.BinDir, "platform-tools.zip");
                await Fetch.DownloadAsync(PtUrl, zip, p).ConfigureAwait(false);
                if (p != null) p.Report("بفك الضغط...");
                ZipFile.ExtractToDirectory(zip, AppEnv.BinDir, true);
                File.Delete(zip);
            }

            if (!File.Exists(GnirehtetPath))
            {
                if (p != null) p.Report("بنزّل Gnirehtet (أول مرة بس)...");
                string zip = Path.Combine(AppEnv.BinDir, "gnirehtet.zip");
                await Fetch.DownloadAsync(GnUrl, zip, p).ConfigureAwait(false);
                string hash = Fetch.Sha256(zip);
                if (!string.Equals(hash, GnSha, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(zip);
                    throw new InvalidOperationException("ملف Gnirehtet اللي نزل مش مطابق للبصمة الرسمية. اتوقفنا.");
                }
                string tmp = Path.Combine(AppEnv.BinDir, "gn_tmp");
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                ZipFile.ExtractToDirectory(zip, tmp, true);
                File.Delete(zip);
                string exe = "";
                foreach (string f in Directory.GetFiles(tmp, "gnirehtet.exe", SearchOption.AllDirectories)) { exe = f; break; }
                if (exe == "") throw new InvalidOperationException("ملف gnirehtet.exe مش موجود جوه الأرشيف.");
                string target = Path.Combine(AppEnv.BinDir, "gnirehtet");
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(Path.GetDirectoryName(exe), target);
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            }
            if (p != null) p.Report("أدوات أندرويد جاهزة.");
        }

        public static string Devices()
        {
            if (!File.Exists(AdbPath)) return "";
            Proc.Run(AdbPath, "start-server", 30000);
            return Proc.Run(AdbPath, "devices", 30000);
        }

        public static async Task<string> StartAsync(IProgress<string> p)
        {
            await EnsureAsync(p).ConfigureAwait(false);
            string list = Devices();
            Log.Write("adb devices:\n" + list);

            var ready = new List<string>();
            bool unauthorized = false;
            foreach (string line in list.Split('\n'))
            {
                string t = line.Trim();
                if (t.EndsWith("\tdevice")) ready.Add(t.Split('\t')[0]);
                if (t.Contains("unauthorized")) unauthorized = true;
            }
            if (ready.Count == 0)
            {
                if (unauthorized)
                    return "الموبايل موصول بس لازم توافق على رسالة «Allow USB debugging» اللي ظهرت على شاشته، وبعدين اضغط ابدأ تاني.";
                return "مفيش موبايل أندرويد متعرّف عليه. اتأكد إن الكابل موصول وإن «تصحيح USB» (USB debugging) مفعّل في خيارات المطوّر، وجرّب تغيّر وضع USB لـ File transfer.";
            }
            _serial = ready[0];
            if (p != null) p.Report("الموبايل: " + _serial);

            StopRelay();
            string args = "run -s " + _serial;
            if (p != null) p.Report("بشغّل Gnirehtet...");
            _relay = Proc.Start(GnirehtetPath, args, Path.GetDirectoryName(GnirehtetPath));
            await Task.Delay(6000).ConfigureAwait(false);
            bool alive = false;
            try { alive = _relay != null && !_relay.HasExited; } catch { }
            if (!alive)
            {
                string outp = "";
                try { if (_relay != null) { outp = _relay.StandardOutput.ReadToEnd(); } } catch { }
                Log.Write("gnirehtet exited: " + outp);
                return "Gnirehtet وقف فوراً. جرّب تقفل البرنامج وتفتحه تاني كمسؤول، أو شوف الرسالة على الموبايل.\n" + outp.Trim();
            }
            return "شغّال: نت الكمبيوتر بقى على الموبايل عن طريق الكابل. (gnirehtet relay + تطبيق Gnirehtet على الموبايل).";
        }

        public static void StopRelay()
        {
            try
            {
                if (_relay != null && !_relay.HasExited) { _relay.Kill(true); }
            }
            catch { }
            _relay = null;
        }

        public static void Stop()
        {
            StopRelay();
            try
            {
                if (File.Exists(AdbPath))
                {
                    string args = string.IsNullOrEmpty(_serial)
                        ? "shell am force-stop com.genymobile.gnirehtet"
                        : "-s " + _serial + " shell am force-stop com.genymobile.gnirehtet";
                    Proc.Run(AdbPath, args, 20000);
                }
            }
            catch { }
        }

        public static bool Running
        {
            get
            {
                try { return _relay != null && !_relay.HasExited; }
                catch { return false; }
            }
        }
    }
}


namespace UsbNetShare
{
    internal static class Hotspot
    {
        private static NetworkOperatorTetheringManager _mgr;

        public static string State()
        {
            try
            {
                if (_mgr == null) return "متوقفة";
                return _mgr.TetheringOperationalState.ToString();
            }
            catch { return "غير معروفة"; }
        }

        public static async Task<string> StartAsync(string ssid, string pass)
        {
            ConnectionProfile profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile == null) return "مفيش اتصال نت على الكمبيوتر أشاركه.";

            _mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);

            if (!string.IsNullOrWhiteSpace(ssid) && !string.IsNullOrWhiteSpace(pass) && pass.Length >= 8)
            {
                try
                {
                    NetworkOperatorTetheringAccessPointConfiguration cfg = _mgr.GetCurrentAccessPointConfiguration();
                    cfg.Ssid = ssid;
                    cfg.Passphrase = pass;
                    await _mgr.ConfigureAccessPointAsync(cfg);
                }
                catch (Exception ex)
                {
                    Log.Write("ConfigureAccessPoint: " + ex.Message);
                }
            }

            TetheringOperationStatus st;
            try
            {
                NetworkOperatorTetheringOperationResult res = await _mgr.StartTetheringAsync();
                st = res.Status;
            }
            catch (Exception ex)
            {
                Log.Write("StartTethering: " + ex);
                return "ويندوز رفض تشغيل الهوت سبوت: " + ex.Message;
            }

            if (st == TetheringOperationStatus.Success)
            {
                string name = "";
                try { name = _mgr.GetCurrentAccessPointConfiguration().Ssid; } catch { }
                return "الهوت سبوت شغّال" + (string.IsNullOrEmpty(name) ? "" : " — اسم الشبكة: " + name) + ".";
            }

            switch (st)
            {
                case TetheringOperationStatus.WiFiDeviceOff:
                    return "كارت الواي فاي مقفول، فمش قادر أشغّل الهوت سبوت. افتح الواي فاي وجرّب تاني.";
                case TetheringOperationStatus.EntitlementCheckFailure:
                    return "خط المشغّل رفض تشغيل الهوت سبوت (Entitlement check فشل).";
                case TetheringOperationStatus.NetworkLimitedConnectivity:
                    return "الاتصال الحالي محدود، فالهوت سبوت مش هيشتغل كويس.";
                case TetheringOperationStatus.OperationInProgress:
                    return "فيه عملية هوت سبوت شغالة بالفعل. استنى شوية.";
                default:
                    return "ويندوز رفض تشغيل الهوت سبوت (الحالة: " + st + "). لو الجهاز بتاع شركة، القفل ده جاي من إدارة الجهاز والبرنامج مش بيغيّره.";
            }
        }

        public static async Task<string> StopAsync()
        {
            try
            {
                if (_mgr == null) return "الهوت سبوت مش شغّال من البرنامج.";
                NetworkOperatorTetheringOperationResult res = await _mgr.StopTetheringAsync();
                return res.Status == TetheringOperationStatus.Success ? "الهوت سبوت وقف." : "محاولة الإيقاف رجّعت: " + res.Status;
            }
            catch (Exception ex)
            {
                return "مش قادر أوقف الهوت سبوت: " + ex.Message;
            }
        }
    }
}


namespace UsbNetShare
{
    internal static class IphoneShare
    {
        public static string Dir { get { return Path.Combine(AppEnv.DataDir, "iphone"); } }

        public static void EnsureAssets()
        {
            Directory.CreateDirectory(Dir);
            Assembly asm = Assembly.GetExecutingAssembly();
            foreach (string res in asm.GetManifestResourceNames())
            {
                string file = null;
                if (res.EndsWith("iphone_mode.py", StringComparison.OrdinalIgnoreCase)) file = "iphone_mode.py";
                if (res.EndsWith("libusb0.dll", StringComparison.OrdinalIgnoreCase)) file = "libusb0.dll";
                if (file == null) continue;
                string dest = Path.Combine(Dir, file);
                if (File.Exists(dest) && new FileInfo(dest).Length > 0) continue;
                using (Stream s = asm.GetManifestResourceStream(res))
                using (FileStream fs = File.Create(dest))
                {
                    s.CopyTo(fs);
                }
            }
        }

        private static string PythonExe()
        {
            if (Proc.OnPath("python.exe")) return "python";
            if (Proc.OnPath("py.exe")) return "py";
            if (Proc.OnPath("python3.exe")) return "python3";
            return null;
        }

        public static string CheckPrereqs(out string python)
        {
            python = PythonExe();
            if (python == null)
                return "مسار الآيفون محتاج Python 3 على الجهاز (مش موجود). سطّبه من python.org وفعّل «Add python.exe to PATH»، وبعدها ارجع للبرنامج.";
            string outp = Proc.Run(python, "-c \"import usb.core; print('ok')\"", 30000);
            if (!outp.Contains("ok"))
                return "محتاج مكتبة pyusb: افتح CMD واكتب  pip install pyusb  وبعدها جرّب تاني.\n" + outp.Trim();
            return null;
        }

        public static string SwitchToNcm(string python)
        {
            EnsureAssets();
            string outp = Proc.Run(python, "\"" + Path.Combine(Dir, "iphone_mode.py") + "\" set 3", 30000, Dir);
            Log.Write("iphone_mode set 3: " + outp);
            return outp;
        }

        public static string Mode(string python)
        {
            EnsureAssets();
            return Proc.Run(python, "\"" + Path.Combine(Dir, "iphone_mode.py") + "\" get", 20000, Dir);
        }

        public static async Task<string> StartAsync(Diag d, IProgress<string> p)
        {
            string python;
            string problem = CheckPrereqs(out python);
            if (problem != null) return problem;

            if (p != null) p.Report("بحوّل الآيفون لوضع Ethernet بالكابل...");
            string outp = SwitchToNcm(python);
            if (outp.Contains("rejected"))
                return "الآيفون رفض التحويل. افصل الكابل ووصّله تاني، وقفل أي برنامج بيستخدم الموبايل (iTunes / Photos)، وجرّب تاني.\n" + outp.Trim();
            if (outp.Contains("not reachable"))
                return "الآيفون مش ظاهر لمكتبة libusb. محتاج خطوة الإعداد مرة واحدة (فلتر libusb-win32 على جهاز الآيفون). الخطوات في «خطوات آيفون».\n" + outp.Trim();

            if (p != null) p.Report("بستنى ويندوز يشوف كارت الشبكة الجديد...");
            string nic = "";
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                Diag now = Diagnostics.Collect();
                if (now.HasIphoneNic) { nic = now.IphoneName; break; }
            }
            if (string.IsNullOrEmpty(nic))
                return "الآيفون اتحوّل بس ويندوز لسه مش شايف كارت شبكة جديد. افصل الكابل ووصّله تاني بعد التحويل، أو سطّب درايفر Apple (iTunes / Apple Devices).";

            if (string.IsNullOrEmpty(d.UplinkName))
                return "شفت كارت الآيفون (" + nic + ") بس مش لاقي اتصال نت أشاركه.";

            if (p != null) p.Report("بشارك النت على " + nic + "...");
            try
            {
                Ics.Conn publicConn = Find(d.UplinkName, d.UplinkDescription);
                Ics.Conn privateConn = Find(nic, null);
                if (publicConn == null || privateConn == null)
                    return "مكوّن مشاركة الاتصال مش لاقي الكروت المطلوبة. جرّب تشغّل البرنامج تاني كمسؤول.";
                Ics.Share(publicConn, privateConn);
                return "شغّال: النت بقى على الآيفون عن طريق الكابل (" + nic + ").";
            }
            catch (Exception ex)
            {
                Log.Write("ICS share: " + ex);
                return "التحويل نجح بس مشاركة الاتصال فشلت: " + ex.Message;
            }
        }

        private static Ics.Conn Find(string name, string description)
        {
            List<Ics.Conn> all = Ics.Connections();
            foreach (Ics.Conn c in all)
            {
                if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c;
            }
            foreach (Ics.Conn c in all)
            {
                if (!string.IsNullOrEmpty(c.DeviceName) && c.DeviceName.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) return c;
            }
            if (!string.IsNullOrEmpty(description))
            {
                foreach (Ics.Conn c in all)
                {
                    if (!string.IsNullOrEmpty(c.DeviceName) && description.IndexOf(c.DeviceName, StringComparison.OrdinalIgnoreCase) >= 0) return c;
                }
            }
            return null;
        }

        public static string Stop()
        {
            try
            {
                Ics.UnshareAll();
                return "شيلت مشاركة الاتصال.";
            }
            catch (Exception ex)
            {
                return "مش قادر أشيل المشاركة: " + ex.Message;
            }
        }
    }
}

}
