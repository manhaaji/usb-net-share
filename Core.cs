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
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;
using UsbNetShare.UsbNetShare;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace UsbNetShare
{

namespace UsbNetShare
{
    internal static class Proc
    {
        public static string Run(string exe, string args, int timeoutMs = 60000, string cwd = null, IDictionary<string, string> env = null)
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
                if (env != null) { foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value; }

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

        public static Process Start(string exe, string args, string cwd = null, IDictionary<string, string> env = null)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (!string.IsNullOrEmpty(cwd)) psi.WorkingDirectory = cwd;
            if (env != null) { foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value; }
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

        /// <summary>
        /// Starts the Windows Internet Connection Sharing service when it is not running.
        /// Returns 0 when it was already running, 1 when we started it, -1 when it would not start.
        /// </summary>
        public static int EnsureService()
        {
            try
            {
                string q = Proc.Run("sc.exe", "query SharedAccess", 8000);
                if (q.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0) return 0;
                string r = Proc.Run("sc.exe", "start SharedAccess", 25000);
                Log.Write("ics: start SharedAccess: " + OneLine(r));
                string q2 = Proc.Run("sc.exe", "query SharedAccess", 8000);
                return q2.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : -1;
            }
            catch (Exception ex)
            {
                Log.Write("ics: service: " + ex.Message);
                return -1;
            }
        }

        /// <summary>Puts the sharing service back the way we found it.</summary>
        public static void StopService()
        {
            try
            {
                string r = Proc.Run("sc.exe", "stop SharedAccess", 20000);
                Log.Write("ics: stop SharedAccess: " + OneLine(r));
            }
            catch (Exception ex) { Log.Write("ics: service stop: " + ex.Message); }
        }

        private static string OneLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "(فاضي)";
            return s.Replace("\r", " ").Replace("\n", " ").Trim();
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

            // Wired first: an Ethernet uplink leaves the Wi-Fi radio free to host the access point.
            foreach (AdapterInfo a in d.Adapters)
            {
                if (a.HasGateway && a.Status == "Up" && !a.IsWireless && string.IsNullOrEmpty(d.UplinkName))
                {
                    d.UplinkName = a.Name;
                    d.UplinkDescription = a.Description;
                }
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

        /// <summary>Read-only dump of the values that gate the hotspot and Wi-Fi Direct, whatever they are.</summary>
        public static List<string> PolicyDump()
        {
            var lines = new List<string>();
            string[] names = { "AllowWiFiHotSpotReporting", "AllowInternetSharing", "AllowWiFiDirect" };
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\PolicyManager\current\device\WiFi"))
                {
                    foreach (string n in names)
                    {
                        object v = k == null ? null : k.GetValue(n);
                        lines.Add(n + " = " + (v == null ? "مش موجود" : Convert.ToString(v)));
                    }
                }
            }
            catch (Exception ex) { lines.Add("قراءة سياسة الواي فاي فشلت: " + ex.Message); }
            foreach (string n in new string[] { "AllowInternetSharing", "AllowWiFiDirect" })
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\PolicyManager\default\WiFi\" + n))
                    {
                        object v = k == null ? null : k.GetValue("Value");
                        lines.Add("default\\" + n + " = " + (v == null ? "مش موجود" : Convert.ToString(v)));
                    }
                }
                catch (Exception ex) { lines.Add("default\\" + n + " قراءتها فشلت: " + ex.Message); }
            }
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\Network Connections"))
                {
                    object v = k == null ? null : k.GetValue("NC_ShowSharedAccessUI");
                    lines.Add("NC_ShowSharedAccessUI = " + (v == null ? "مش موجود" : Convert.ToString(v)));
                }
            }
            catch (Exception ex) { lines.Add("قراءة سياسة مشاركة الاتصال فشلت: " + ex.Message); }
            lines.Add("خدمة SharedAccess (ICS): " + ServiceState("SharedAccess"));
            lines.Add("خدمة icssvc (الهوت سبوت): " + ServiceState("icssvc"));
            return lines;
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
            sb.AppendLine("== الهوت سبوت ==");
            sb.AppendLine("دعم الدرايفر: " + Hotspot.WifiDirectLine());
            sb.AppendLine("الطريقة اللي البرنامج هيستخدمها: " + (Ap.DriverHostsNetwork() ? "شبكة مستضافة (hosted network)" : "Wi-Fi Direct group owner"));
            foreach (string line in Diagnostics.PolicyDump()) sb.AppendLine("سياسة: " + line);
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
        /// <summary>
        /// gnirehtet reads the adb it should use from the ADB environment variable, and the APK from
        /// GNIREHTET_APK. Pointing both at our bundled copies keeps it off PATH entirely.
        /// </summary>
        private static Dictionary<string, string> RelayEnv()
        {
            var env = new Dictionary<string, string>();
            env["ADB"] = AdbPath;
            env["GNIREHTET_APK"] = Path.Combine(Path.GetDirectoryName(GnirehtetPath), "gnirehtet.apk");
            return env;
        }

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
            _relay = Proc.Start(GnirehtetPath, runArgs, Path.GetDirectoryName(GnirehtetPath), RelayEnv());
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
            // "gnirehtet stop <serial>" asks the phone to drop the VPN the clean way, before we kill the relay.
            try
            {
                if (File.Exists(GnirehtetPath) && !string.IsNullOrEmpty(_serial))
                {
                    string stopArgs = "stop " + _serial;
                    string stopOut = Proc.Run(GnirehtetPath, stopArgs, 20000, Path.GetDirectoryName(GnirehtetPath), RelayEnv());
                    Log.Write("gnirehtet " + stopArgs + ": " + stopOut);
                }
            }
            catch (Exception ex) { Log.Write("gnirehtet stop: " + ex.Message); }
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
        // Windows Mobile Hotspot through the WinRT tethering manager.
        // The calls run inside powershell.exe, not in our own process: the script is pure ASCII, it is
        // sent with -EncodedCommand (base64 UTF-16LE), it reads its inputs from environment variables,
        // and it prints exactly one JSON line with a short code. That keeps the whole path free of
        // encoding, quoting and elevation surprises, and it is the same shape the build that runs on
        // Mazen's machine uses.
        private const string Script = @"$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
function Emit($o) { $o | ConvertTo-Json -Compress; exit 0 }
function Fail([string]$code) { Emit @{ ok = $false; code = $code; stage = $stage; detail = $detail; state = $null; clients = $null; cap = $cap; profile = $profile; ssid = $null } }
$stage = 'init'
$detail = $null
$cap = $null
$profile = $null
$state = 'Unknown'
$clients = $null
try {
  $action = [string]$env:USBSHARE_ACTION
  if (@('status','start','stop') -notcontains $action) { $stage = 'args'; Fail 'internal' }
  $stage = 'runtime'
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  $null = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType = WindowsRuntime]
  $null = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType = WindowsRuntime]
  $methods = [System.WindowsRuntimeSystemExtensions].GetMethods()
  $opAsTask = $methods | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
  $actAsTask = $methods | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' } | Select-Object -First 1
  if ($null -eq $opAsTask -or $null -eq $actAsTask) { $stage = 'runtime'; $detail = 'no AsTask helper'; Fail 'internal' }
  function Wait-Op($op, [Type]$type) {
    $t = $opAsTask.MakeGenericMethod($type).Invoke($null, @($op))
    if (-not $t.Wait(25000)) { throw 'timeout' }
    return $t.Result
  }
  function Wait-Act($act) {
    $t = $actAsTask.Invoke($null, @($act))
    if (-not $t.Wait(25000)) { throw 'timeout' }
  }
  $stage = 'profile'
  $p = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
  if ($null -eq $p) {
    if ($action -eq 'stop') { Emit @{ ok = $true; code = $null; stage = 'done'; detail = $null; state = 'Off'; clients = 0; cap = $null; profile = $null; ssid = $null } }
    Emit @{ ok = $true; code = 'no_internet'; stage = 'done'; detail = $null; state = 'Off'; clients = $null; cap = $null; profile = $null; ssid = $null }
  }
  $profile = $p.ProfileName
  $hasInternet = $false
  try { $hasInternet = ($p.GetNetworkConnectivityLevel().ToString() -eq 'InternetAccess') } catch { if (-not $detail) { $detail = 'connectivity level: ' + $_.Exception.Message } }
  $stage = 'capability'
  try {
    $cap = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($p).ToString()
  } catch {
    $cap = 'Throw'
    if (-not $detail) { $detail = 'capability: ' + $_.Exception.Message }
  }
  $capCode = $null
  if ($cap -eq 'Enabled') { $capCode = $null }
  elseif ($cap -like '*Hardware*') { $capCode = 'hardware_off' }
  elseif ($cap -like '*GroupPolicy*') { $capCode = 'policy' }
  elseif ($cap -like '*Operator*') { $capCode = 'policy' }
  elseif ($cap -like '*Sku*') { $capCode = 'nosku' }
  elseif ($cap -eq 'Throw') { $capCode = 'unsupported' }
  else { $capCode = 'unsupported' }
  $stage = 'manager'
  $mgr = $null
  try { $mgr = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($p) } catch { if (-not $detail) { $detail = 'manager: ' + $_.Exception.Message } }
  if ($null -eq $mgr) { $capCode = 'unsupported' }
  $stage = 'state'
  $curSsid = $null
  if ($null -ne $mgr) {
    try {
      $state = $mgr.TetheringOperationalState.ToString()
      $clients = $mgr.ClientCount
      $curSsid = $mgr.GetCurrentAccessPointConfiguration().Ssid
    } catch { if (-not $detail) { $detail = 'state: ' + $_.Exception.Message } }
  }
  if ($action -eq 'status') {
    $code = $capCode
    if (-not $code -and -not $hasInternet) { $code = 'no_internet' }
    Emit @{ ok = $true; code = $code; stage = 'done'; detail = $detail; state = $state; clients = $clients; cap = $cap; profile = $profile; ssid = $curSsid }
  }
  if ($action -eq 'start') {
    $stage = 'start'
    if (-not $hasInternet) { Fail 'no_internet' }
    if ($capCode) { Fail $capCode }
    if ($null -eq $mgr) { Fail 'unsupported' }
    if ($state -ne 'On') {
      $cfg = $mgr.GetCurrentAccessPointConfiguration()
      $wantSsid = [string]$env:USBSHARE_SSID
      $wantPass = [string]$env:USBSHARE_PASS
      if ($wantSsid.Length -gt 0) { $cfg.Ssid = $wantSsid }
      if ($wantPass.Length -ge 8) { $cfg.Passphrase = $wantPass }
      Wait-Act ($mgr.ConfigureAccessPointAsync($cfg))
      $res = Wait-Op ($mgr.StartTetheringAsync()) ([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult])
      if ($res.Status.ToString() -ne 'Success') { $detail = 'status: ' + $res.Status.ToString(); Emit @{ ok = $false; code = 'start_failed'; stage = 'start'; detail = $detail; state = $res.Status.ToString(); clients = $null; cap = $cap; profile = $profile; ssid = $null } }
    }
    $nowSsid = $null
    try { $nowSsid = $mgr.GetCurrentAccessPointConfiguration().Ssid } catch { }
    Emit @{ ok = $true; code = $null; stage = 'done'; detail = $detail; state = 'On'; clients = $mgr.ClientCount; cap = $cap; profile = $profile; ssid = $nowSsid }
  }
  $stage = 'stop'
  if ($state -ne 'Off') {
    $res = Wait-Op ($mgr.StopTetheringAsync()) ([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult])
    if ($res.Status.ToString() -ne 'Success') { $detail = 'stop status: ' + $res.Status.ToString(); Fail 'stop_failed' }
  }
  Emit @{ ok = $true; code = $null; stage = 'done'; detail = $detail; state = 'Off'; clients = 0; cap = $cap; profile = $profile; ssid = $null }
} catch {
  if (-not $detail) { $detail = $_.Exception.Message }
  Emit @{ ok = $false; code = 'internal'; stage = $stage; detail = $detail; state = $null; clients = $null; cap = $cap; profile = $profile; ssid = $null }
}";

        public sealed class Result
        {
            public bool Ok;
            public string Code;
            public string State;
            public string Cap;
            public string Profile;
            public string Ssid;
            public string Stage;
            public string Detail;
            public int Clients = -1;
            public string Raw = "";
        }

        private static string Encoded()
        {
            return Convert.ToBase64String(Encoding.Unicode.GetBytes(Script));
        }

        private static string GetStr(JsonElement e, string name)
        {
            JsonElement v;
            if (!e.TryGetProperty(name, out v)) return null;
            if (v.ValueKind == JsonValueKind.String) return v.GetString();
            if (v.ValueKind == JsonValueKind.Number) return v.ToString();
            if (v.ValueKind == JsonValueKind.True) return "true";
            if (v.ValueKind == JsonValueKind.False) return "false";
            return null;
        }

        private static bool GetBool(JsonElement e, string name)
        {
            JsonElement v;
            if (!e.TryGetProperty(name, out v)) return false;
            return v.ValueKind == JsonValueKind.True;
        }

        /// <summary>Runs one hotspot action. Never throws; the raw output is kept for the log.</summary>
        public static Result Call(string action, string ssid, string pass, int timeoutMs)
        {
            var env = new Dictionary<string, string>();
            env["USBSHARE_ACTION"] = string.IsNullOrEmpty(action) ? "status" : action;
            env["USBSHARE_SSID"] = ssid ?? "";
            env["USBSHARE_PASS"] = pass ?? "";

            string args = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Encoded();
            string raw = Proc.Run("powershell.exe", args, timeoutMs, null, env);
            var r = new Result { Raw = raw };

            if (raw.StartsWith("[فشل تشغيل", StringComparison.Ordinal))
            {
                r.Code = "powershell_missing";
                return r;
            }
            if (raw.IndexOf("[انتهت المهلة]", StringComparison.Ordinal) >= 0)
            {
                r.Code = "timeout";
                return r;
            }

            string line = "";
            foreach (string l in raw.Split('\n'))
            {
                string t = l.Trim();
                if (t.StartsWith("{", StringComparison.Ordinal)) line = t;
            }
            if (line.Length == 0)
            {
                r.Code = "internal";
                return r;
            }
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(line))
                {
                    JsonElement e = doc.RootElement;
                    r.Ok = GetBool(e, "ok");
                    r.Code = GetStr(e, "code");
                    r.State = GetStr(e, "state");
                    r.Cap = GetStr(e, "cap");
                    r.Profile = GetStr(e, "profile");
                    r.Ssid = GetStr(e, "ssid");
                    r.Stage = GetStr(e, "stage");
                    r.Detail = GetStr(e, "detail");
                    int n;
                    if (int.TryParse(GetStr(e, "clients"), out n)) r.Clients = n;
                }
            }
            catch
            {
                r.Ok = false;
                r.Code = "internal";
            }
            if (string.IsNullOrEmpty(r.Code)) r.Code = null;
            return r;
        }

        /// <summary>The one short Arabic line for a failed or finished call. The detail goes to the log.</summary>
        public static string Line(Result r)
        {
            if (r == null) return "الهوت سبوت: مفيش رد من ويندوز.";
            switch (r.Code)
            {
                case null: return "الهوت سبوت شغّال.";
                case "no_internet": return "الكمبيوتر مش موصول بالنت، فمفيش حاجة تتشارك.";
                case "hardware_off": return "كارت الواي فاي مقفول أو مفتاح الواي فاي مقفول. شغّله وجرّب تاني.";
                case "policy": return "ويندوز قافل الهوت سبوت بسياسة من اللي بيدير الجهاز، والبرنامج مش بيغيّر السياسة.";
                case "nosku": return "نسخة ويندوز دي مفيهاش ميزة الهوت سبوت.";
                case "unsupported": return "كارت الواي فاي في الكمبيوتر ده مش بيدعم هوت سبوت ويندوز.";
                case "start_failed": return "ويندوز رفض يشغّل الهوت سبوت (التفاصيل في السجل).";
                case "stop_failed": return "الهوت سبوت مش راضي يقف (التفاصيل في السجل).";
                case "powershell_missing": return "مش لاقي PowerShell على الجهاز، وهو اللي بيشغّل الهوت سبوت.";
                case "timeout": return "ويندوز خد وقت طويل ومردّش. جرّب تاني.";
                case "internal": return "حصل خطأ وأنا بشغّل الهوت سبوت (التفاصيل في السجل).";
                default: return "الهوت سبوت رجّع حالة مش مفهومة (التفاصيل في السجل).";
            }
        }

        public static Task<string> StartAsync(string ssid, string pass)
        {
            return Task.Run(() =>
            {
                Result r = Call("start", ssid, pass, 90000);
                Log.Write("hotspot start: " + StatusSummary(r));
                if (r.Ok && r.Code == null)
                {
                    string name = string.IsNullOrEmpty(r.Ssid) ? ssid : r.Ssid;
                    return "الهوت سبوت شغّال. الشبكة: " + name + " — الموبايل يدخل بكلمة السر اللي في الإعدادات.";
                }
                if (r.Raw.Length > 0) Log.Write("hotspot start raw: " + r.Raw);
                return Line(r);
            });
        }

        public static Task<string> StopAsync()
        {
            return Task.Run(() =>
            {
                Result r = Call("stop", "", "", 60000);
                Log.Write("hotspot stop: " + StatusSummary(r));
                if (r.Raw.Length > 0) Log.Write("hotspot stop raw: " + r.Raw);
                return r.Ok && r.Code == null ? "الهوت سبوت وقف." : Line(r);
            });
        }

        /// <summary>One line of real state, for the selftest and the log.</summary>
        public static string StatusSummary(Result r)
        {
            if (r == null) return "no answer";
            string detail = r.Detail ?? "-";
            if (detail.Length > 300) detail = detail.Substring(0, 300);
            return "ok=" + r.Ok + " code=" + (r.Code ?? "-") + " stage=" + (r.Stage ?? "-")
                + " state=" + (r.State ?? "-") + " cap=" + (r.Cap ?? "-") + " profile=" + (r.Profile ?? "-")
                + " ssid=" + (r.Ssid ?? "-") + " clients=" + r.Clients + " detail=" + detail;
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
            string note = "";
            if (dev.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0)
                note = "الموبايل موصول بس محتاج توافق على رسالة «Allow USB debugging» اللي على شاشته. ";

            return note + await OpenApAsync(p);
        }

        /// <summary>
        /// No phone over the cable, so open the program's own access point on the Wi-Fi radio.
        /// Returns the one Arabic line the window shows.
        /// </summary>
        private static async Task<string> OpenApAsync(IProgress<string> p)
        {
            if (p != null) p.Report("بفتح شبكة على الواي فاي...");
            Settings st = Settings.Load();
            string ap = await Ap.StartAsync(st.Ssid, st.Password, p);
            if (string.IsNullOrEmpty(ap))
                return "الشبكة شغّالة. من الموبايل: Wi-Fi → " + st.Ssid + " → كلمة السر: " + st.Password;
            return ap;
        }
    }
}
}
