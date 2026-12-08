using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading.Tasks;
using Windows.Devices.WiFiDirect;
using Windows.Security.Credentials;

namespace UsbNetShare.UsbNetShare
{
    /// <summary>
    /// Brings up the program's own access point on the Wi-Fi radio and shares the uplink to it,
    /// without going through the Windows Mobile Hotspot toggle (which the device policy greys out
    /// on Mazen's machine).
    ///
    /// Two mechanisms, chosen from what the driver reports:
    ///   hosted  - the legacy hosted network (netsh wlan set/start hostednetwork). Only when the
    ///             driver says "Hosted network supported : Yes".
    ///   wifidirect - a Wi-Fi Direct autonomous group owner (WiFiDirectAdvertisementPublisher),
    ///             which is what replaced SoftAP in the WDI driver model.
    /// Both then hand the adapter they created to Internet Connection Sharing, which we already use
    /// for the iPhone Ethernet path.
    ///
    /// Everything this class changes is recorded and put back by Stop(): the hosted network is
    /// stopped and set back to disallow, the publisher is stopped, and the ICS sharing is removed.
    /// </summary>
    internal static class Ap
    {
        private static string _active = "";
        private static string _apNic = "";
        private static bool _hostedConfigured;
        private static bool _icsStarted;
        private static WiFiDirectAdvertisementPublisher _publisher;
        private static string _lastError = "";
        public static string StartupNote = "";

        public static string Active { get { return _active; } }
        public static string StatePath { get { return System.IO.Path.Combine(AppEnv.DataDir, "ap-state.txt"); } }

        private static void SaveState(string mech, string nic, string ssid)
        {
            try { System.IO.File.WriteAllText(StatePath, mech + "|" + (nic ?? "") + "|" + (ssid ?? "") + "|" + (_icsStarted ? "1" : "0")); }
            catch (Exception ex) { Log.Write("AP: state save: " + ex.Message); }
        }

        private static void ClearState()
        {
            try { if (System.IO.File.Exists(StatePath)) System.IO.File.Delete(StatePath); }
            catch (Exception ex) { Log.Write("AP: state clear: " + ex.Message); }
        }

        /// <summary>
        /// Cleans up whatever a previous run left behind (sharing that survived a restart, a hosted
        /// network left in allow mode). Runs on every launch, costs nothing when there is no state.
        /// </summary>
        public static string CleanupLeftover()
        {
            bool had = false;
            string mech = "";
            try { had = System.IO.File.Exists(StatePath); } catch { }
            if (had)
            {
                bool icsWasOurs = false;
                try
                {
                    string[] parts = System.IO.File.ReadAllText(StatePath).Split('|');
                    mech = parts.Length > 0 ? parts[0] : "";
                    icsWasOurs = parts.Length > 3 && parts[3] == "1";
                }
                catch (Exception ex) { Log.Write("AP: state read: " + ex.Message); }
                if (icsWasOurs) { Ics.StopService(); Log.Write("AP: put the sharing service back to stopped"); }
            }
            try { Ics.UnshareAll(); } catch (Exception ex) { Log.Write("AP: cleanup unshare: " + ex.Message); }
            if (mech == "hosted")
            {
                Proc.Run("netsh.exe", "wlan stop hostednetwork", 15000);
                Proc.Run("netsh.exe", "wlan set hostednetwork mode=disallow", 15000);
            }
            ClearState();
            if (!had) return null;
            Log.Write("AP: cleaned up leftovers from a previous run (" + mech + ")");
            return "نضّفت أثر شبكة من مرة فاتت، والجهاز رجع زي ما كان.";
        }
        public static string LastError { get { return _lastError; } }

        public static string ActiveLabel
        {
            get
            {
                if (_active == "hosted") return "شبكة مؤقتة (hosted network)";
                if (_active == "wifidirect") return "شبكة مؤقتة (Wi-Fi Direct)";
                if (_active == "manager") return "هوت سبوت ويندوز";
                return "مفيش";
            }
        }

        /// <summary>True when the driver says the legacy hosted network is available.</summary>
        public static bool DriverHostsNetwork()
        {
            string drivers = Proc.Run("netsh.exe", "wlan show drivers", 25000);
            foreach (string raw in drivers.Split('\n'))
            {
                string l = raw.Trim();
                if (!l.StartsWith("Hosted network supported", StringComparison.OrdinalIgnoreCase)) continue;
                return l.EndsWith("Yes", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        /// <summary>Which mechanism we will try first on this machine.</summary>
        public static string Choose()
        {
            return DriverHostsNetwork() ? "hosted" : "wifidirect";
        }

        /// <summary>Starts the AP. Returns "" on success, otherwise one short Arabic line.</summary>
        /// <summary>
        /// Starts the AP. Returns "" on success, otherwise the block of short Arabic lines the window shows:
        /// a headline that names every path that was tried, one line per path, and where the detail lives.
        /// </summary>
        public static async Task<string> StartAsync(string ssid, string pass, IProgress<string> p)
        {
            _lastError = "";
            string first = Choose();
            Log.Write("AP: driver says hosted network = " + (first == "hosted" ? "yes" : "no") + ", trying " + first + " first");

            var order = new List<string>();
            if (first == "hosted") { order.Add("hosted"); order.Add("wifidirect"); }
            else { order.Add("wifidirect"); order.Add("hosted"); }

            var lines = new List<string>();
            foreach (string mech in order)
            {
                string err = mech == "hosted"
                    ? await StartHostedAsync(ssid, pass, p).ConfigureAwait(false)
                    : await StartWiFiDirectAsync(ssid, pass, p).ConfigureAwait(false);
                if (string.IsNullOrEmpty(err)) return "";
                Log.Write("AP: " + mech + " failed: " + err);
                _lastError = err;
                lines.Add("• " + Label(mech) + ": " + Why(mech, err) + ".");
            }

            string mgr = await StartManagerAsync(ssid, pass).ConfigureAwait(false);
            if (string.IsNullOrEmpty(mgr)) return "";
            Log.Write("AP: windows tethering manager failed: " + mgr);
            lines.Add("• " + Label("manager") + ": " + Why("manager", mgr) + ".");

            StopHosted();
            StopPublisher();
            if (_icsStarted) { Ics.StopService(); _icsStarted = false; }
            Log.Write("AP: every mechanism refused");

            var sb = new StringBuilder();
            if (UplinkIsTheOnlyRadio())
                sb.AppendLine("النت عندك جاي على نفس كارت الواي فاي، والكارت ده مش بيقدر يفتح شبكة ويستقبل نت في نفس الوقت.");
            else
                sb.AppendLine(lines.Count == 2
                    ? "جربت طريقتين، والاتنين رفضوا على الكارت ده:"
                    : "جربت تلات طرق، والتلاتة رفضوا على الكارت ده:");
            foreach (string l in lines) sb.AppendLine(l);
            sb.Append("(التفاصيل في السجل)");
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// True when the internet comes in on the one and only Wi-Fi adapter that is up, which is the
        /// case where the radio is asked to carry the uplink and host the access point at the same time.
        /// </summary>
        private static bool UplinkIsTheOnlyRadio()
        {
            try
            {
                Diag d = Diagnostics.Collect();
                if (string.IsNullOrEmpty(d.UplinkName)) return false;
                int upRadios = 0;
                bool uplinkIsRadio = false;
                foreach (AdapterInfo a in d.Adapters)
                {
                    if (!a.IsWireless || a.Status != "Up") continue;
                    upRadios++;
                    if (string.Equals(a.Name, d.UplinkName, StringComparison.OrdinalIgnoreCase)) uplinkIsRadio = true;
                }
                return uplinkIsRadio && upRadios == 1;
            }
            catch (Exception ex) { Log.Write("AP: radio check: " + ex.Message); return false; }
        }

        private static string Label(string mech)
        {
            if (mech == "hosted") return "شبكة مستضافة (hosted network)";
            if (mech == "wifidirect") return "شبكة واي فاي مباشرة (Wi-Fi Direct)";
            return "هوت سبوت ويندوز";
        }

        /// <summary>One short Arabic reason. The raw text stays in the log.</summary>
        private static string Why(string mech, string err)
        {
            if (string.IsNullOrEmpty(err)) return "ما اشتغلتش";
            if (err == "NO_UPLINK") return "الكمبيوتر مش متصل بنت";
            if (err == "ICS_SERVICE") return "خدمة مشاركة الاتصال مش عايزة تشتغل";
            if (err == "NO_CONNS") return "مكوّن المشاركة مش لاقي الكروت";
            if (err == "SHARE_FAILED") return "الشبكة فتحت بس المشاركة فشلت";
            if (err.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0
                || err.IndexOf("0x80070005", StringComparison.OrdinalIgnoreCase) >= 0
                || err.IndexOf("0x800704EC", StringComparison.OrdinalIgnoreCase) >= 0)
                return "ويندوز رفض بسياسة على الجهاز";
            if (err.IndexOf("مش ظاهر", StringComparison.Ordinal) >= 0) return "فتحت بس الكارت الافتراضي مش ظاهر";
            if (mech == "manager")
            {
                if (err.IndexOf("مش بيدعم", StringComparison.Ordinal) >= 0) return "الكارت مش بيدعمها";
                if (err.IndexOf("سياسة", StringComparison.Ordinal) >= 0) return "ويندوز رفض بسياسة على الجهاز";
                if (err.IndexOf("مفيش رد", StringComparison.Ordinal) >= 0) return "مفيش رد من ويندوز";
                if (err.IndexOf("مش موصول بالنت", StringComparison.Ordinal) >= 0) return "الكمبيوتر مش متصل بنت";
                if (err.IndexOf("رفض", StringComparison.Ordinal) >= 0) return "ويندوز رفض يشغّله";
                return "ما اشتغلتش";
            }
            if (mech == "hosted" && err.StartsWith("netsh start hostednetwork", StringComparison.OrdinalIgnoreCase))
                return "الكارت رفض يشغّلها";
            return "ما اشتغلتش";
        }

        private static async Task<string> StartHostedAsync(string ssid, string pass, IProgress<string> p)
        {
            if (p != null) p.Report("بجهّز شبكة مؤقتة على كارت الواي فاي...");
            string set = Proc.Run("netsh.exe", "wlan set hostednetwork mode=allow ssid=\"" + ssid + "\" key=\"" + pass + "\"", 20000);
            Log.Write("netsh set hostednetwork: " + set);
            _hostedConfigured = true;

            string start = Proc.Run("netsh.exe", "wlan start hostednetwork", 40000);
            Log.Write("netsh start hostednetwork: " + start);
            if (!HostedStarted(start))
                return "netsh start hostednetwork: " + Short(start);

            string nic = await WaitForAdapterAsync("Hosted Network", 10).ConfigureAwait(false);
            if (nic == null) return "الشبكة اشتغلت بس الكارت الافتراضي مش ظاهر";
            string share = ShareTo(nic);
            if (!string.IsNullOrEmpty(share))
            {
                StopHosted();
                return share;
            }
            _active = "hosted";
            _apNic = nic;
            SaveState("hosted", nic, ssid);
            Log.Write("AP: hosted network up on " + nic);
            return "";
        }

        /// <summary>
        /// netsh answers "The hosted network started." on success and "The hosted network couldn't be
        /// started." on refusal, and both contain the word started, so the refusal used to be read as
        /// success. This asks for the success wording and rejects every negative form.
        /// </summary>
        private static bool HostedStarted(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (text.IndexOf("started", StringComparison.OrdinalIgnoreCase) < 0) return false;
            if (text.IndexOf("couldn't", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (text.IndexOf("could not", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (text.IndexOf("cannot", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (text.IndexOf("not started", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        private static async Task<string> StartWiFiDirectAsync(string ssid, string pass, IProgress<string> p)
        {
            if (p != null) p.Report("بجهّز شبكة مؤقتة (Wi-Fi Direct)...");
            try
            {
                _publisher = new WiFiDirectAdvertisementPublisher();
                _publisher.Advertisement.IsAutonomousGroupOwnerEnabled = true;
                WiFiDirectLegacySettings legacy = _publisher.Advertisement.LegacySettings;
                legacy.IsEnabled = true;
                legacy.Ssid = ssid;
                var cred = new PasswordCredential();
                cred.Password = pass;
                legacy.Passphrase = cred;
                _publisher.StatusChanged += (s, e) =>
                {
                    try { Log.Write("wifidirect status: " + e.Status + " " + e.Error); } catch { }
                };
                _publisher.Start();
            }
            catch (Exception ex)
            {
                return "Wi-Fi Direct: " + ex.Message;
            }

            string nic = await WaitForAdapterAsync("Wi-Fi Direct", 15).ConfigureAwait(false);
            if (nic == null)
            {
                StopPublisher();
                return "Wi-Fi Direct فتح لكن الكارت الافتراضي مش ظاهر";
            }
            string share = ShareTo(nic);
            if (!string.IsNullOrEmpty(share))
            {
                StopPublisher();
                return share;
            }
            _active = "wifidirect";
            _apNic = nic;
            SaveState("wifidirect", nic, ssid);
            Log.Write("AP: wi-fi direct up on " + nic);
            return "";
        }

        /// <summary>Uses the Windows tethering manager as the last resort. Returns "" on success.</summary>
        public static async Task<string> StartManagerAsync(string ssid, string pass)
        {
            string r = await Hotspot.StartAsync(ssid, pass).ConfigureAwait(false);
            if (r.IndexOf("شغّال", StringComparison.Ordinal) >= 0)
            {
                _active = "manager";
                return "";
            }
            return r;
        }

        private static async Task<string> WaitForAdapterAsync(string needle, int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                string found = FindAdapter(needle);
                if (found != null) return found;
                await Task.Delay(1000).ConfigureAwait(false);
            }
            return null;
        }

        private static string FindAdapter(string needle)
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    string d = ni.Description ?? "";
                    string n = ni.Name ?? "";
                    if (d.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                        return n;
                }
            }
            catch (Exception ex) { Log.Write("AP: adapter scan: " + ex.Message); }
            return null;
        }

        /// <summary>Shares the current internet connection to the AP adapter. Returns "" on success.</summary>
        private static string ShareTo(string nic)
        {
            try
            {
                Diag d = Diagnostics.Collect();
                if (string.IsNullOrEmpty(d.UplinkName)) return "NO_UPLINK";
                int svc = Ics.EnsureService();
                if (svc < 0) return "ICS_SERVICE";
                if (svc == 1) { _icsStarted = true; Log.Write("AP: started the sharing service for this run"); }
                Ics.Conn pub = FindConn(d.UplinkName, d.UplinkDescription);
                Ics.Conn priv = FindConn(nic, null);
                if (pub == null || priv == null) return "NO_CONNS";
                Ics.Share(pub, priv);
                Log.Write("AP: shared " + pub.Name + " -> " + priv.Name);
                return "";
            }
            catch (Exception ex)
            {
                Log.Write("AP: ICS share: " + ex);
                return "SHARE_FAILED";
            }
        }

        private static Ics.Conn FindConn(string name, string description)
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

        private static void StopHosted()
        {
            try
            {
                if (_active == "hosted" || _hostedConfigured)
                {
                    string stop = Proc.Run("netsh.exe", "wlan stop hostednetwork", 20000);
                    Log.Write("netsh stop hostednetwork: " + Short(stop));
                }
            }
            catch { }
            try
            {
                if (_hostedConfigured)
                {
                    string off = Proc.Run("netsh.exe", "wlan set hostednetwork mode=disallow", 20000);
                    Log.Write("netsh set hostednetwork mode=disallow: " + Short(off));
                }
            }
            catch { }
            _hostedConfigured = false;
        }

        private static void StopPublisher()
        {
            try { if (_publisher != null) _publisher.Stop(); } catch { }
            _publisher = null;
        }

        /// <summary>Puts everything back. Returns one short Arabic line.</summary>
        public static string Stop()
        {
            string what = _active;
            try { Ics.UnshareAll(); } catch (Exception ex) { Log.Write("AP: unshare: " + ex.Message); }
            StopHosted();
            StopPublisher();
            if (_icsStarted) { Ics.StopService(); _icsStarted = false; }
            _active = "";
            _apNic = "";
            ClearState();
            Log.Write("AP: stopped (" + what + "), sharing removed, hosted network disallowed");
            if (what == "hosted") return "قفلت الشبكة المؤقتة وشيلت المشاركة.";
            if (what == "wifidirect") return "قفلت شبكة Wi-Fi Direct وشيلت المشاركة.";
            if (what == "manager") return "قفلت الهوت سبوت وشيلت المشاركة.";
            return "مفيش شبكة من البرنامج كانت شغّالة.";
        }

        private static string Short(string text)
        {
            if (string.IsNullOrEmpty(text)) return "(فاضي)";
            string t = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length > 200 ? t.Substring(0, 200) : t;
        }
    }
}
