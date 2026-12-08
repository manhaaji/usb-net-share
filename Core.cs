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
                        int build = Environment.OSVersion.Version.Build;
                        if (build >= 22000 && product != null && product.StartsWith("Windows 10"))
                            product = product.Replace("Windows 10", "Windows 11");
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
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\PolicyManager\current\device\WiFi"))
                {
                    if (k != null)
                    {
                        object a = k.GetValue("AllowWiFiHotSpotReporting");
                        if (a != null && Convert.ToInt32(a) == 0) found.Add("سياسة MDM قافلة الهوت سبوت (AllowWiFiHotSpotReporting = 0)");
                        object b = k.GetValue("AllowInternetSharing");
                        if (b != null && Convert.ToInt32(b) == 0) found.Add("سياسة MDM قافلة مشاركة الاتصال (AllowInternetSharing = 0)");
                    }
                }
            }
            catch { }
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\PolicyManager\default\WiFi\AllowWiFiHotSpotReporting"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("Value");
                        if (v != null && Convert.ToInt32(v) == 0) found.Add("سياسة MDM (افتراضي) قافلة الهوت سبوت");
                    }
                }
            }
            catch { }
            return found;
        }

        /// <summary>NC_ShowSharedAccessUI=0 hides the sharing UI. It does NOT block the hotspot API.</summary>
        public static bool SharingUiHidden()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Network Connections"))
                {
                    if (k == null) return false;
                    object v = k.GetValue("NC_ShowSharedAccessUI");
                    return v != null && Convert.ToInt32(v) == 0;
                }
            }
            catch { return false; }
        }

        public static string Summary(Diag d)
        {
            var sb = new StringBuilder();
            sb.AppendLine("ويندوز: " + d.OsName + (d.IsAdmin ? " — البرنامج شغّال بصلاحية مدير." : " — مفيش صلاحية مدير! اقفل البرنامج وافتحه كمسؤول."));

            if (d.HasWireless)
            {
                string st = "مقفول";
                foreach (AdapterInfo a in d.Adapters)
                {
                    if (a.Name == d.WifiName && a.Status == "Up") st = "شغّال";
                }
                sb.AppendLine("كارت الواي فاي: " + d.WifiName + " — " + st + ".");
            }
            else sb.AppendLine("كارت الواي فاي: مفيش على الجهاز ده — مفيش مشكلة، الشير بالكابل شغال من غيره.");

            sb.AppendLine(string.IsNullOrEmpty(d.UplinkName)
                ? "النت على الكمبيوتر: مش لاقي اتصال نت أشاركه."
                : "النت على الكمبيوتر: جاي من " + d.UplinkName + ".");

            if (d.PolicyLocks.Count == 0) sb.AppendLine("قفل سياسة على الهوت سبوت: مفيش — مفيش حاجة من إدارة الجهاز بتمنع الهوت سبوت.");
            else
            {
                sb.AppendLine("قفل سياسة على الهوت سبوت: أيوه — " + string.Join(" ، ", d.PolicyLocks.ToArray()) + ". البرنامج مش بيغيّر السياسة.");
            }
            if (Diagnostics.SharingUiHidden())
                sb.AppendLine("ملاحظة: واجهة «مشاركة الاتصال» في ويندوز مخفية بسياسة (NC_ShowSharedAccessUI = 0). دي بتخفي الواجهة بس ومش بتمنع الهوت سبوت ولا مشاركة الاتصال.");

            sb.AppendLine(d.HasIphoneNic
                ? "آيفون: ظاهر ككارت شبكة (" + d.IphoneName + ") — جاهز للمشاركة."
                : "آيفون: مش ظاهر ككارت شبكة دلوقتي.");

            string dev = "";
            try { dev = AndroidShare.Devices(); } catch { }
            if (dev.IndexOf("\tdevice", StringComparison.OrdinalIgnoreCase) >= 0)
                sb.AppendLine("أندرويد: موبايل متعرّف عليه عن طريق adb — جاهز.");
            else if (dev.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0)
                sb.AppendLine("أندرويد: موصول بس لازم توافق على رسالة «Allow USB debugging» على شاشة الموبايل.");
            else
                sb.AppendLine("أندرويد: مفيش موبايل متعرّف عليه عن طريق adb.");

            sb.AppendLine();
            if (!d.IsAdmin) sb.Append("محتاج تشغّل البرنامج كمسؤول الأول.");
            else if (d.HasIphoneNic || dev.IndexOf("\tdevice", StringComparison.OrdinalIgnoreCase) >= 0)
                sb.Append("جاهز: اضغط «ابدأ المشاركة».");
            else
                sb.Append("وصّل الموبايل بالكابل واضغط «ابدأ المشاركة» — البرنامج هيعرف نوعه لوحده.");
            return sb.ToString();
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
            foreach (string p in d.PolicyLocks) { sb.AppendLine("• قفل سياسة بيمنع الهوت سبوت: " + p); any = true; }
            if (Diagnostics.SharingUiHidden()) sb.AppendLine("• واجهة مشاركة الاتصال مخفية بسياسة (مش بتمنع الهوت سبوت).");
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
            sb.AppendLine("أدوات أندرويد: " + ((d.AdbPresent && d.GnirehtetPresent) ? "جاهزة" : "هتنزّل لوحدها أول مرة"));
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

        /// <summary>
        /// gnirehtet usage: "gnirehtet run [serial] [-d ...] [-p ...] [-r ...]".
        /// At most one positional argument, and only when more than one device is attached.
        /// </summary>
        public static string BuildRunArgs(int deviceCount, string serial)
        {
            if (deviceCount <= 1) return "run";
            if (string.IsNullOrWhiteSpace(serial) || serial.IndexOf(' ') >= 0) return "run";
            return "run " + serial;
        }

        /// <summary>The one useful line out of gnirehtet's output; the rest stays in the log.</summary>
        public static string FirstError(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return "(مفيش أي رسالة من Gnirehtet نفسه)";
            foreach (string raw in output.Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length == 0) continue;
                if (l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) return l;
            }
            foreach (string raw in output.Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length == 0) continue;
                if (l.StartsWith("gnirehtet run", StringComparison.OrdinalIgnoreCase)) return "الاستخدام الصح: " + l;
                return l;
            }
            return "(مفيش أي رسالة من Gnirehtet نفسه)";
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
                if (t.EndsWith("\tdevice"))
                {
                    string serial = t.Split('\t')[0].Trim();
                    if (System.Text.RegularExpressions.Regex.IsMatch(serial, @"^[A-Za-z0-9._:-]{4,64}$")) ready.Add(serial);
                    else Log.Write("adb: تجاهلت سطر مش شكل سيريال: " + t);
                }
                if (t.Contains("unauthorized")) unauthorized = true;
            }
            if (ready.Count == 0)
            {
                if (unauthorized)
                    return "الموبايل موصول بس لازم توافق على رسالة «Allow USB debugging» اللي ظهرت على شاشته، وبعدين اضغط «ابدأ المشاركة» تاني.";
                return "مفيش موبايل أندرويد متعرّف عليه. اتأكد إن الكابل موصول وإن «تصحيح USB» مفعّل، وجرّب تغيّر وضع USB لـ File transfer.";
            }
            _serial = ready[0];
            if (p != null) p.Report("الموبايل: " + _serial);

            string apk = Path.Combine(Path.GetDirectoryName(GnirehtetPath), "gnirehtet.apk");
            if (p != null) p.Report("بسطّب تطبيق Gnirehtet على الموبايل...");
            string inst = Proc.Run(AdbPath, "-s " + _serial + " install -r \"" + apk + "\"", 180000);
            Log.Write("adb install: " + inst);
            if (inst.IndexOf("Success", StringComparison.OrdinalIgnoreCase) < 0)
                return "تطبيق Gnirehtet مش راضي يتسطّب على الموبايل. اللي رجع من adb:" + Environment.NewLine + inst.Trim();

            StopRelay();
            var sb = new StringBuilder();
            string runArgs = BuildRunArgs(ready.Count, _serial);
            Log.Write("gnirehtet " + runArgs);
            if (p != null) p.Report("بشغّل الـ relay...");
            _relay = Proc.Start(GnirehtetPath, runArgs, Path.GetDirectoryName(GnirehtetPath));
            if (_relay != null)
            {
                _relay.OutputDataReceived += (o, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                _relay.ErrorDataReceived += (o, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                _relay.BeginOutputReadLine();
                _relay.BeginErrorReadLine();
            }

            await Task.Delay(7000).ConfigureAwait(false);
            bool alive = false;
            try { alive = _relay != null && !_relay.HasExited; } catch { }
            string outp;
            lock (sb) { outp = sb.ToString().Trim(); }

            if (!alive)
            {
                Log.Write("gnirehtet exited (" + runArgs + "): " + outp);
                return "Gnirehtet وقف فوراً: " + FirstError(outp) + Environment.NewLine +
                       "(الأمر اللي اتشغّل: gnirehtet " + runArgs + " — التفاصيل الكاملة في السجل)";
            }
            return "شغّال: نت الكمبيوتر بقى على الموبايل عن طريق الكابل.";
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

        private static string Explain(TetheringCapability cap)
        {
            switch (cap)
            {
                case TetheringCapability.Enabled: return " — الجهاز بيسمح بالهوت سبوت.";
                case TetheringCapability.DisabledByGroupPolicy: return " — ممنوع بسياسة مجموعة (Group Policy) من اللي بيدير الجهاز. البرنامج مش بيغيّر السياسة.";
                case TetheringCapability.DisabledByHardwareLimitation: return " — كارت الواي فاي نفسه مش بيدعم الهوت سبوت. مفيش سوفتوير يحل ده.";
                case TetheringCapability.DisabledByOperator: return " — مشغّل الشبكة رافض الهوت سبوت.";
                case TetheringCapability.DisabledBySku: return " — نسخة ويندوز دي مش فيها ميزة الهوت سبوت.";
                case TetheringCapability.DisabledByRequiredAppNotInstalled: return " — محتاج تطبيق مشغّل الهوت سبوت مش متسطّب.";
                case TetheringCapability.DisabledBySystemCapability: return " — ويندوز نفسه قافل الإمكانية (System capability).";
                case TetheringCapability.DisabledDueToUnknownCause: return " — ويندوز قافلها من غير سبب مذكور.";
                default: return " — حالة غير معروفة: " + cap;
            }
        }

        private static string Line(string text, string label)
        {
            foreach (string raw in text.Split('\n'))
            {
                string l = raw.Trim();
                if (!l.StartsWith(label, StringComparison.OrdinalIgnoreCase)) continue;
                int i = l.IndexOf(':');
                if (i < 0) continue;
                return l.Substring(i + 1).Trim();
            }
            return "";
        }

        public static string WifiDirectLine()
        {
            string drivers = Proc.Run("netsh.exe", "wlan show drivers", 25000);
            string caps = Proc.Run("netsh.exe", "wlan show wirelesscapabilities", 25000);
            var parts = new List<string>();
            string hosted = Line(drivers, "Hosted network supported");
            if (!string.IsNullOrEmpty(hosted)) parts.Add("شبكة مستضافة (Hosted network): " + hosted);
            string wfd = Line(caps, "Wi-Fi Direct device");
            if (!string.IsNullOrEmpty(wfd)) parts.Add("Wi-Fi Direct device: " + wfd);
            string wfd2 = Line(drivers, "Wi-Fi Direct");
            if (!string.IsNullOrEmpty(wfd2)) parts.Add("Wi-Fi Direct: " + wfd2);
            if (parts.Count == 0) return "مش قادر أقرا دعم Wi-Fi Direct من الدرايفر.";
            return string.Join(" | ", parts.ToArray());
        }

        private static string ExplainStatus(TetheringOperationStatus st)
        {
            switch (st)
            {
                case TetheringOperationStatus.Success: return " — شغّال.";
                case TetheringOperationStatus.WiFiDeviceOff: return " — كارت الواي فاي مقفول.";
                case TetheringOperationStatus.MobileBroadbandDeviceOff: return " — جهاز الموبايل برودباند مقفول.";
                case TetheringOperationStatus.EntitlementCheckFailure: return " — خط الشبكة رفض (Entitlement).";
                case TetheringOperationStatus.EntitlementCheckTimeout: return " — التحقق من خط الشبكة خد وقت زيادة.";
                case TetheringOperationStatus.OperationInProgress: return " — فيه عملية شغالة بالفعل.";
                case TetheringOperationStatus.NetworkLimitedConnectivity: return " — الاتصال محدود.";
                case TetheringOperationStatus.BluetoothDeviceOff: return " — البلوتوث مقفول.";
                default: return " — ويندوز رجّع " + st + " من غير تفسير.";
            }
        }

        public static async Task<string> StartAsync(string ssid, string pass)
        {
            var sb = new StringBuilder();
            ConnectionProfile profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile == null) return "مفيش اتصال نت على الكمبيوتر أشاركه.";

            sb.AppendLine("مصدر النت اللي هيتشارك: " + profile.ProfileName + (profile.NetworkAdapter != null ? " (نوع الكارت: " + profile.NetworkAdapter.IanaInterfaceType + ")" : ""));
            if (profile.NetworkAdapter != null)
            {
                string up = profile.ProfileName;
                sb.AppendLine("ملاحظة: الهوت سبوت بيتبني على كارت الواي فاي. لو النت نفسه جاي من نفس كارت الواي فاي، ويندوز غالباً بيرفض المشاركة — ساعتها وصّل الكمبيوتر بكابل نت وجرّب تاني.");
            }

            TetheringCapability cap;
            try
            {
                cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
                sb.AppendLine("إمكانية الهوت سبوت: " + cap + Explain(cap));
            }
            catch (Exception ex)
            {
                sb.AppendLine("مش قادر أقرا إمكانية الهوت سبوت: " + ex.Message);
                return sb.ToString();
            }

            sb.AppendLine(WifiDirectLine());

            if (cap != TetheringCapability.Enabled)
            {
                sb.Append("الخلاصة: الهوت سبوت مش هيفتح على الجهاز ده، والسبب مكتوب فوق. الشير بالكابل مش محتاج هوت سبوت.");
                return sb.ToString();
            }

            try
            {
                _mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
                sb.AppendLine("حالة الهوت سبوت قبل التشغيل: " + _mgr.TetheringOperationalState);
            }
            catch (Exception ex)
            {
                sb.AppendLine("مش قادر أفتح مدير الهوت سبوت: " + ex.Message);
                return sb.ToString();
            }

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
                    sb.AppendLine("(اسم الشبكة اتساب زي ما هو: " + ex.Message + ")");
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
                sb.AppendLine("ويندوز رمى استثناء وقت التشغيل: " + ex.Message);
                return sb.ToString();
            }

            sb.AppendLine("نتيجة أمر التشغيل: " + st + ExplainStatus(st));
            sb.AppendLine("حالة الهوت سبوت بعد التشغيل: " + _mgr.TetheringOperationalState);

            if (st == TetheringOperationStatus.Success)
            {
                string name = "";
                try { name = _mgr.GetCurrentAccessPointConfiguration().Ssid; } catch { }
                if (!string.IsNullOrEmpty(name)) sb.AppendLine("اسم الشبكة: " + name);
            }
            return sb.ToString();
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
        private static string _sharedNic = "";

        public static async Task<string> StartAsync(Diag d, IProgress<string> p)
        {
            string nic = d.IphoneName;

            if (string.IsNullOrEmpty(nic))
            {
                if (p != null) p.Report("بدوّر على كارت شبكة الآيفون...");
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                    Diag now = Diagnostics.Collect();
                    if (now.HasIphoneNic) { nic = now.IphoneName; break; }
                }
            }

            if (string.IsNullOrEmpty(nic))
            {
                return "ويندوز مش شايف الآيفون ككارت شبكة. اعمل التلاتة دول بالترتيب:" + Environment.NewLine +
                       "1. على الآيفون: الإعدادات > نقطة اتصال شخصية > شغّلها، وعلّم على «السماح للآخرين بالانضمام»." + Environment.NewLine +
                       "2. وصّل الكابل، ولو ظهرت «Trust This Computer» اضغط Trust." + Environment.NewLine +
                       "3. لو لسه مش ظاهر: سطّب درايفر Apple (iTunes أو تطبيق «Apple Devices» من Microsoft Store)، وبعدها اضغط ابدأ تاني.";
            }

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
                _sharedNic = nic;
                return "شغّال: النت بقى على الآيفون عن طريق الكابل (" + nic + ").";
            }
            catch (Exception ex)
            {
                Log.Write("ICS share: " + ex);
                return "كارت الآيفون موجود بس مشاركة الاتصال فشلت: " + ex.Message;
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
                return _sharedNic.Length > 0 ? "شيلت مشاركة الاتصال عن " + _sharedNic + "." : "شيلت مشاركة الاتصال.";
            }
            catch (Exception ex)
            {
                return "مش قادر أشيل المشاركة: " + ex.Message;
            }
        }
    }

    internal static class AutoShare
    {
        public static async Task<string> StartAsync(Diag d, IProgress<string> p)
        {
            if (d.HasIphoneNic)
            {
                if (p != null) p.Report("لقيت آيفون — بشارك عليه...");
                return await IphoneShare.StartAsync(d, p);
            }

            string dev = "";
            try { dev = AndroidShare.Devices(); } catch { }
            if (dev.IndexOf("\tdevice", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (p != null) p.Report("لقيت موبايل أندرويد — بشغّل المشاركة...");
                return await AndroidShare.StartAsync(p);
            }
            if (dev.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0)
                return "الموبايل موصول بس محتاج توافق على رسالة «Allow USB debugging» اللي على شاشته، وبعدها اضغط «ابدأ المشاركة» تاني.";

            if (!d.AdbPresent)
            {
                if (p != null) p.Report("بنزّل أدوات أندرويد (أول مرة بس)...");
                string r = await AndroidShare.StartAsync(p);
                return r;
            }

            return "مفيش موبايل متعرّف عليه. اتأكد إن الكابل موصول، وإن «تصحيح USB» مفعّل (أندرويد) أو «نقطة الاتصال الشخصية» شغالة (آيفون)، وبعدها اضغط «ابدأ المشاركة» تاني.";
        }
    }
}
}
