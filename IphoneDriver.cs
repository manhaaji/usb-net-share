using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace UsbNetShare.UsbNetShare
{
    /// <summary>
    /// The iPhone-on-the-cable path needs three things changed on Windows: the libusb-win32 filter on the
    /// iPhone composite device, the composite parent forced into the vendor class, and Apple's lower
    /// filter detached. This class reads that state, puts it back, and (in a child process) asks the
    /// phone for its USB mode. Nothing here runs unless the user presses the button.
    /// </summary>
    internal static class IphoneDriver
    {
        private const string AppleVidPid = "VID_05AC&PID_12A";
        private const string EnumRoot = @"SYSTEM\CurrentControlSet\Enum\";
        private const string FilterService = "libusb0";
        private const string AppleService = "AppleLowerFilter";
        private const int VendorApple = 0x05AC;

        // ---------------------------------------------------------------- state

        /// <summary>Composite iPhone device instances (not the MI_ interfaces).</summary>
        private static List<string> CompositeInstances()
        {
            var list = new List<string>();
            try
            {
                using (RegistryKey usb = Registry.LocalMachine.OpenSubKey(EnumRoot + @"USB"))
                {
                    if (usb == null) return list;
                    foreach (string vidpid in usb.GetSubKeyNames())
                    {
                        if (!vidpid.StartsWith(AppleVidPid, StringComparison.OrdinalIgnoreCase)) continue;
                        if (vidpid.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        using (RegistryKey k = usb.OpenSubKey(vidpid))
                        {
                            if (k == null) continue;
                            foreach (string inst in k.GetSubKeyNames())
                                list.Add(@"USB\" + vidpid + @"\" + inst);
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Write("iphone: enum: " + ex.Message); }
            return list;
        }

        /// <summary>Interface instances (MI_00 and friends) of the iPhone.</summary>
        private static List<string> InterfaceInstances()
        {
            var list = new List<string>();
            try
            {
                using (RegistryKey usb = Registry.LocalMachine.OpenSubKey(EnumRoot + @"USB"))
                {
                    if (usb == null) return list;
                    foreach (string vidpid in usb.GetSubKeyNames())
                    {
                        if (!vidpid.StartsWith(AppleVidPid, StringComparison.OrdinalIgnoreCase)) continue;
                        if (vidpid.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        using (RegistryKey k = usb.OpenSubKey(vidpid))
                        {
                            if (k == null) continue;
                            foreach (string inst in k.GetSubKeyNames())
                                list.Add(@"USB\" + vidpid + @"\" + inst);
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Write("iphone: enum mi: " + ex.Message); }
            return list;
        }

        private static bool ServiceExists(string name)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name))
                    return k != null;
            }
            catch { return false; }
        }

        private static bool HasFilter(RegistryKey deviceKey)
        {
            try
            {
                string[] up = deviceKey.GetValue("UpperFilters") as string[];
                if (up == null) return false;
                foreach (string s in up) if (string.Equals(s, FilterService, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }

        private static int IntValue(object v)
        {
            try { return v == null ? 0 : Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        /// <summary>One Arabic line for the report: what state the iPhone path is in right now.</summary>
        public static string StatusLine()
        {
            try
            {
                List<string> devs = CompositeInstances();
                bool filter = ServiceExists(FilterService);
                bool attached = false;
                foreach (string id in devs)
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(EnumRoot + id))
                        if (k != null && HasFilter(k)) attached = true;
                }
                if (devs.Count == 0) return "الآيفون: مش موصول بالكابل دلوقتي.";
                if (!filter && !attached) return "الآيفون: موصول، ودرايفر الكابل (libusb) مش مسطّب.";
                return "الآيفون: موصول، ودرايفر الكابل مسطّب" + (attached ? " ومربوط بالجهاز." : " بس مش مربوط بالجهاز.");
            }
            catch (Exception ex) { Log.Write("iphone: status: " + ex.Message); return "الآيفون: مش قادر أقرا حالته."; }
        }

        // ---------------------------------------------------------------- install

        private static string BackupPath { get { return Path.Combine(AppEnv.DataDir, "iphone-backup.txt"); } }

        /// <summary>The exact filter lists the device had before we touched it, so restore can be exact.</summary>
        private static void SaveSnapshot(string id, string[] lower, string[] upper)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("instance=" + id);
                sb.AppendLine("lower=" + (lower == null ? "" : string.Join(";", lower)));
                sb.AppendLine("upper=" + (upper == null ? "" : string.Join(";", upper)));
                File.WriteAllText(BackupPath, sb.ToString(), new UTF8Encoding(false));
                Log.Write("iphone: snapshot saved for " + id);
            }
            catch (Exception ex) { Log.Write("iphone: snapshot: " + ex.Message); }
        }

        private static string[] ReadSnapshotLower()
        {
            try
            {
                if (!File.Exists(BackupPath)) return null;
                foreach (string line in File.ReadAllLines(BackupPath))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    if (line.Substring(0, i).Trim() != "lower") continue;
                    string v = line.Substring(i + 1).Trim();
                    if (v.Length == 0) return new string[0];
                    return v.Split(';');
                }
            }
            catch (Exception ex) { Log.Write("iphone: read snapshot: " + ex.Message); }
            return null;
        }

        /// <summary>Unpacks the driver files that travel inside the exe.</summary>
        public static string EnsureDriverFiles()
        {
            try
            {
                string dir = Path.Combine(AppEnv.DataDir, "driver");
                Directory.CreateDirectory(dir);
                foreach (string name in new string[] { "install-filter.exe", "libusb0.sys", "libusb0.cat", "libusb0.inf" })
                {
                    string dst = Path.Combine(dir, name);
                    if (File.Exists(dst) && new FileInfo(dst).Length > 1000) continue;
                    using (Stream s = typeof(IphoneDriver).Assembly.GetManifestResourceStream("UsbNetShare.driver." + name))
                    {
                        if (s == null) { Log.Write("iphone: resource missing: " + name); return null; }
                        using (FileStream f = File.Create(dst)) s.CopyTo(f);
                    }
                }
                return dir;
            }
            catch (Exception ex) { Log.Write("iphone: driver files: " + ex.Message); return null; }
        }

        /// <summary>
        /// Puts the filter on the iPhone, detaches Apple's lower filter, and sets the safe configuration,
        /// which is the mirror of Restore(). Only runs when the user asks for it.
        /// </summary>
        public static List<string> Install()
        {
            var lines = new List<string>();
            if (!Diagnostics.IsAdmin()) { lines.Add("تسطيب درايفر الكابل محتاج صلاحية مدير."); return lines; }
            var devs = new List<string>();
            foreach (string d in CompositeInstances()) if (NodePresent(d)) devs.Add(d);
            if (devs.Count == 0) { lines.Add("وصّل كابل الآيفون الأول، وبعدها جرّب تاني. ما اتغيّرش حاجة."); return lines; }

            string dir = EnsureDriverFiles();
            if (dir == null) { lines.Add("ملفات الدرايفر اللي جوه البرنامج مش موجودة. التفاصيل في السجل."); return lines; }

            string first = devs[0];
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(EnumRoot + first))
                {
                    if (k != null) SaveSnapshot(first, k.GetValue("LowerFilters") as string[], k.GetValue("UpperFilters") as string[]);
                }
            }
            catch (Exception ex) { Log.Write("iphone: snapshot read: " + ex.Message); }

            string r = Proc.Run(Path.Combine(dir, "install-filter.exe"), "install --device=USB\\VID_05AC&PID_12A8", 90000);
            Log.Write("iphone: install-filter: " + OneLine(r));

            try
            {
                string sys = Path.Combine(Environment.SystemDirectory, @"drivers\libusb0.sys");
                string src = Path.Combine(dir, "libusb0.sys");
                if (File.Exists(src) && !File.Exists(sys)) File.Copy(src, sys, true);
                string started = Proc.Run("sc.exe", "start libusb0", 30000);
                Log.Write("iphone: sc start libusb0: " + OneLine(started));
            }
            catch (Exception ex) { Log.Write("iphone: sys/service: " + ex.Message); }

            foreach (string dev in devs)
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(EnumRoot + dev, true))
                    {
                        if (k != null)
                        {
                            string[] low = k.GetValue("LowerFilters") as string[];
                            bool apple = false;
                            if (low != null) foreach (string s in low) if (string.Equals(s, AppleService, StringComparison.OrdinalIgnoreCase)) apple = true;
                            if (apple)
                            {
                                var rest = new List<string>();
                                foreach (string s in low) if (!string.Equals(s, AppleService, StringComparison.OrdinalIgnoreCase)) rest.Add(s);
                                if (rest.Count > 0) k.SetValue("LowerFilters", rest.ToArray(), RegistryValueKind.MultiString);
                                else k.DeleteValue("LowerFilters", false);
                            }
                            using (RegistryKey dp = k.CreateSubKey("Device Parameters", true))
                            {
                                dp.SetValue("OriginalConfigurationValue", 2, RegistryValueKind.DWord);
                                dp.SetValue("AltConfigurationValue", 0, RegistryValueKind.DWord);
                            }
                            string drv = k.GetValue("Driver") as string;
                            if (!string.IsNullOrEmpty(drv))
                            {
                                using (RegistryKey c = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + drv, true))
                                    c.SetValue("EnumeratorClass", new byte[] { 0x02, 0x00, 0x00 }, RegistryValueKind.Binary);
                            }
                        }
                    }
                }
                catch (Exception ex) { Log.Write("iphone: install reg " + dev + ": " + ex.Message); }
                try { Proc.Run("pnputil.exe", "/restart-device \"" + dev + "\"", 25000); } catch { }
            }

            string probe = RunChild("--mode-probe");
            if (probe != null && probe.StartsWith("MODE ok=1", StringComparison.Ordinal))
            {
                lines.Add("سطّبت درايفر الكابل، والآيفون بقى مجاوب.");
                lines.Add("دوس «شغّل النت على الآيفون» دلوقتي.");
            }
            else
            {
                lines.Add("سطّبت درايفر الكابل، بس الآيفون لسه مش مجاوب. افصل الكابل ورجّعه، وبعدها «افحص الآيفون».");
            }
            return lines;
        }

        // ---------------------------------------------------------------- restore

        /// <summary>
        /// Puts every change back, in order, and says what it did. Idempotent: on a machine where nothing
        /// was installed it returns the one line that says so and touches nothing.
        /// </summary>
        public static List<string> Restore()
        {
            var lines = new List<string>();
            bool changed = false;

            if (!Diagnostics.IsAdmin())
            {
                lines.Add("البرنامج محتاج صلاحية مدير عشان يرجّع الإعدادات.");
                return lines;
            }

            // 1. iPhone device instances: filter out, Apple's filter back, configuration values zeroed, class override gone.
            foreach (string id in CompositeInstances())
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(EnumRoot + id, true))
                    {
                        if (k == null) continue;
                        string[] up = k.GetValue("UpperFilters") as string[];
                        if (up != null && HasFilter(k))
                        {
                            var rest = new List<string>();
                            foreach (string s in up) if (!string.Equals(s, FilterService, StringComparison.OrdinalIgnoreCase)) rest.Add(s);
                            if (rest.Count > 0) k.SetValue("UpperFilters", rest.ToArray(), RegistryValueKind.MultiString);
                            else k.DeleteValue("UpperFilters", false);
                            lines.Add("شلت فلتر libusb من الجهاز.");
                            changed = true;
                        }

                        string[] low = k.GetValue("LowerFilters") as string[];
                        bool apple = false;
                        if (low != null) foreach (string s in low) if (string.Equals(s, AppleService, StringComparison.OrdinalIgnoreCase)) apple = true;
                        if (!apple)
                        {
                            string[] snap = ReadSnapshotLower();
                            if (snap != null && snap.Length > 0)
                            {
                                k.SetValue("LowerFilters", snap, RegistryValueKind.MultiString);
                                lines.Add("رجّعت فلاتر الجهاز زي ما كانت قبل التسطيب.");
                                changed = true;
                            }
                            else if (ServiceExists(AppleService))
                            {
                                k.SetValue("LowerFilters", new string[] { AppleService }, RegistryValueKind.MultiString);
                                lines.Add("رجّعت فلتر آبل زي الأول.");
                                changed = true;
                            }
                        }

                        using (RegistryKey dp = k.OpenSubKey("Device Parameters", true))
                        {
                            if (dp != null)
                            {
                                if (IntValue(dp.GetValue("OriginalConfigurationValue")) != 0)
                                {
                                    dp.SetValue("OriginalConfigurationValue", 0, RegistryValueKind.DWord);
                                    lines.Add("رجّعت رقم الإعداد الأول لصفر.");
                                    changed = true;
                                }
                                if (IntValue(dp.GetValue("AltConfigurationValue")) != 0)
                                {
                                    dp.SetValue("AltConfigurationValue", 0, RegistryValueKind.DWord);
                                    lines.Add("رجّعت رقم الإعداد البديل لصفر.");
                                    changed = true;
                                }
                            }
                        }

                        string drv = k.GetValue("Driver") as string;
                        if (!string.IsNullOrEmpty(drv))
                        {
                            using (RegistryKey c = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + drv, true))
                            {
                                if (c != null && c.GetValue("EnumeratorClass") != null)
                                {
                                    c.DeleteValue("EnumeratorClass", false);
                                    lines.Add("شلت إجبار ويندوز على وضع vendor.");
                                    changed = true;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { Log.Write("iphone: restore device " + id + ": " + ex); lines.Add("خطوة على الجهاز مش راضية تتم، التفاصيل في السجل."); }
            }

            // 2. Photo/camera interfaces that were disabled.
            foreach (string id in InterfaceInstances())
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(EnumRoot + id, true))
                    {
                        if (k == null) continue;
                        if (IntValue(k.GetValue("CSConfigFlags")) != 0)
                        {
                            k.SetValue("CSConfigFlags", 0, RegistryValueKind.DWord);
                            lines.Add("رجّعت واجهة الصور شغالة.");
                            changed = true;
                        }
                    }
                }
                catch (Exception ex) { Log.Write("iphone: restore interface " + id + ": " + ex.Message); }
            }

            // 3. The filter service and its driver file.
            if (ServiceExists(FilterService))
            {
                Proc.Run("sc.exe", "stop " + FilterService, 20000);
                string del = Proc.Run("sc.exe", "delete " + FilterService, 20000);
                Log.Write("iphone: sc delete libusb0: " + del);
                if (!ServiceExists(FilterService)) { lines.Add("شلت خدمة الفلتر."); changed = true; }
                else lines.Add("خدمة الفلتر محتاجة restart عشان تتشال.");
            }
            try
            {
                string sys = Path.Combine(Environment.SystemDirectory, @"drivers\libusb0.sys");
                if (File.Exists(sys))
                {
                    try { File.Delete(sys); lines.Add("شلت ملف الدرايفر."); changed = true; }
                    catch
                    {
                        if (MoveFileEx(sys, null, 4)) { lines.Add("ملف الدرايفر هيتشال بعد restart."); changed = true; }
                        else lines.Add("ملف الدرايفر مش راضي يتمسح، التفاصيل في السجل.");
                    }
                }
            }
            catch (Exception ex) { Log.Write("iphone: delete sys: " + ex.Message); }

            // 4. Let Windows re-read the device.
            foreach (string id in CompositeInstances())
            {
                try { Proc.Run("pnputil.exe", "/restart-device \"" + id + "\"", 25000); }
                catch (Exception ex) { Log.Write("iphone: restart " + id + ": " + ex.Message); }
            }

            if (!changed)
                return new List<string> { "مفيش حاجة محتاجة ترجع." };
            try { if (File.Exists(BackupPath)) File.Delete(BackupPath); } catch { }

            lines.Add("خلصت. لو الآيفون موصول، افصل الكابل ورجّعه تاني.");
            return lines;
        }

        // ---------------------------------------------------------------- CI test

        /// <summary>
        /// Proves the restore path on a machine with no iPhone: first that a clean machine is left alone,
        /// then that a simulated install (registry only) is put back exactly. Writes PASS/FAIL lines.
        /// </summary>
        public static int RestoreSelfTest(string outFile)
        {
            var lines = new List<string>();
            int fails = 0;
            void Check(string name, bool ok, string detail)
            {
                lines.Add((ok ? "PASS " : "FAIL ") + name + (string.IsNullOrEmpty(detail) ? "" : "  [" + detail + "]"));
                if (!ok) fails++;
            }

            const string devKey = @"SYSTEM\CurrentControlSet\Enum\USB\VID_05AC&PID_12A8\CI000000000001";
            const string miKey = @"SYSTEM\CurrentControlSet\Enum\USB\VID_05AC&PID_12A8&MI_00\CI000000000002";
            const string classKey = @"SYSTEM\CurrentControlSet\Control\Class\{11111111-2222-3333-4444-555555555555}";
            const string appleSvc = @"SYSTEM\CurrentControlSet\Services\AppleLowerFilter";
            const string fakeGuid = "{11111111-2222-3333-4444-555555555555}";

            try
            {
                List<string> clean = Restore();
                Check("clean machine is left alone", clean.Count == 1 && clean[0] == "مفيش حاجة محتاجة ترجع.", string.Join(" | ", clean));
            }
            catch (Exception ex) { Check("clean machine is left alone", false, ex.Message); }

            try
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(devKey, true))
                {
                    k.SetValue("UpperFilters", new string[] { "libusb0" }, RegistryValueKind.MultiString);
                    k.SetValue("Driver", fakeGuid, RegistryValueKind.String);
                    using (RegistryKey dp = k.CreateSubKey("Device Parameters", true))
                    {
                        dp.SetValue("OriginalConfigurationValue", 2, RegistryValueKind.DWord);
                        dp.SetValue("AltConfigurationValue", 0, RegistryValueKind.DWord);
                    }
                }
                using (RegistryKey c = Registry.LocalMachine.CreateSubKey(classKey, true))
                    c.SetValue("EnumeratorClass", new byte[] { 0x02, 0x00, 0x00 }, RegistryValueKind.Binary);
                using (RegistryKey m = Registry.LocalMachine.CreateSubKey(miKey, true))
                    m.SetValue("CSConfigFlags", 1, RegistryValueKind.DWord);
                using (RegistryKey s = Registry.LocalMachine.CreateSubKey(appleSvc, true))
                    s.SetValue("ImagePath", @"System32\drivers\AppleLowerFilter.sys", RegistryValueKind.ExpandString);
                lines.Add("setup: simulated install state written");
            }
            catch (Exception ex) { Check("simulated state written", false, ex.Message); }

            try
            {
                List<string> done = Restore();
                lines.Add("restore said: " + string.Join(" | ", done));
                Check("restore reported work", !(done.Count == 1 && done[0] == "مفيش حاجة محتاجة ترجع."), string.Join(" | ", done));

                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(EnumRoot + @"USB\VID_05AC&PID_12A8\CI000000000001"))
                {
                    string[] up = k == null ? null : k.GetValue("UpperFilters") as string[];
                    Check("libusb0 filter removed", k != null && (up == null || Array.IndexOf(up, "libusb0") < 0), up == null ? "(no UpperFilters)" : string.Join(",", up));
                    string[] low = k == null ? null : k.GetValue("LowerFilters") as string[];
                    Check("AppleLowerFilter restored", low != null && Array.IndexOf(low, "AppleLowerFilter") >= 0, low == null ? "(none)" : string.Join(",", low));
                    using (RegistryKey dp = k == null ? null : k.OpenSubKey("Device Parameters"))
                    {
                        Check("OriginalConfigurationValue back to 0", dp != null && IntValue(dp.GetValue("OriginalConfigurationValue")) == 0, dp == null ? "(no key)" : Convert.ToString(dp.GetValue("OriginalConfigurationValue")));
                        Check("AltConfigurationValue back to 0", dp != null && IntValue(dp.GetValue("AltConfigurationValue")) == 0, dp == null ? "(no key)" : Convert.ToString(dp.GetValue("AltConfigurationValue")));
                    }
                }

                using (RegistryKey c = Registry.LocalMachine.OpenSubKey(classKey))
                    Check("EnumeratorClass removed", c == null || c.GetValue("EnumeratorClass") == null, "class key " + (c == null ? "missing" : "present"));

                using (RegistryKey m = Registry.LocalMachine.OpenSubKey(EnumRoot + @"USB\VID_05AC&PID_12A8&MI_00\CI000000000002"))
                    Check("photo interface re-enabled", m != null && IntValue(m.GetValue("CSConfigFlags")) == 0, m == null ? "(no key)" : Convert.ToString(m.GetValue("CSConfigFlags")));

                List<string> again = Restore();
                Check("second restore is a no-op", again.Count == 1 && again[0] == "مفيش حاجة محتاجة ترجع.", string.Join(" | ", again));
                string dir = EnsureDriverFiles();
                Check("driver files unpack", dir != null && File.Exists(Path.Combine(dir, "install-filter.exe")) && new FileInfo(Path.Combine(dir, "install-filter.exe")).Length > 10000, dir ?? "(null)");
                List<string> inst = Install();
                Check("install refuses with no phone", inst.Count == 1 && inst[0].IndexOf("وصّل كابل الآيفون", StringComparison.Ordinal) >= 0, string.Join(" | ", inst));
                string probeLine = Probe();
                Check("read-only probe is safe with no phone", probeLine.IndexOf("ما غيّرتش حاجة", StringComparison.Ordinal) >= 0, probeLine);
                string sw = SwitchAsync(null).GetAwaiter().GetResult();
                Check("switch refuses with no phone", sw.IndexOf("مش شايف الآيفون", StringComparison.Ordinal) >= 0, sw);
                Check("problem-node scan runs", ProblemNodes() != null, "scanned");
                List<string> nope = RemoveNodeAndRescan();
                Check("node removal on nothing is safe", nope.Count >= 1 && nope[0].IndexOf("مفيش حاجة", StringComparison.Ordinal) >= 0 || nope[0].IndexOf("صلاحية", StringComparison.Ordinal) >= 0, string.Join(" | ", nope));
            }
            catch (Exception ex) { Check("restore run", false, ex.Message); }
            finally
            {
                try { Registry.LocalMachine.DeleteSubKeyTree(@"SYSTEM\CurrentControlSet\Enum\USB\VID_05AC&PID_12A8", false); } catch { }
                try { Registry.LocalMachine.DeleteSubKeyTree(@"SYSTEM\CurrentControlSet\Enum\USB\VID_05AC&PID_12A8&MI_00", false); } catch { }
                try { Registry.LocalMachine.DeleteSubKeyTree(@"SYSTEM\CurrentControlSet\Control\Class\" + fakeGuid, false); } catch { }
                try { Registry.LocalMachine.DeleteSubKeyTree(@"SYSTEM\CurrentControlSet\Services\AppleLowerFilter", false); } catch { }
            }

            lines.Add(fails == 0 ? "RESULT ok" : "RESULT failed=" + fails);
            try { if (!string.IsNullOrEmpty(outFile)) File.WriteAllText(outFile, string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false)); } catch { }
            return fails == 0 ? 0 : 1;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existing, string replacement, int flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, int flags);

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, int flags);

        private const int DN_HAS_PROBLEM = 0x00000400;

        /// <summary>True when the device is actually plugged in right now, not just remembered in the registry.</summary>
        private static bool NodePresent(string id)
        {
            try
            {
                uint inst;
                return CM_Locate_DevNodeW(out inst, id, 0) == 0;
            }
            catch { return false; }
        }

        /// <summary>True when Windows knows the node and is unhappy with it (Code 10, 28, 43...).</summary>
        private static bool NodeHasProblem(string id, out uint problem)
        {
            problem = 0;
            try
            {
                uint inst;
                if (CM_Locate_DevNodeW(out inst, id, 0) != 0) return false;   // not present: nothing to judge
                uint status;
                uint code;
                if (CM_Get_DevNode_Status(out status, out code, inst, 0) != 0) return false;
                problem = code;
                return (status & DN_HAS_PROBLEM) != 0;
            }
            catch (Exception ex) { Log.Write("iphone: node status: " + ex.Message); return false; }
        }

        /// <summary>iPhone device nodes Windows can see but cannot use. Those are the ones worth removing.</summary>
        public static List<string> ProblemNodes()
        {
            var bad = new List<string>();
            foreach (string id in CompositeInstances())
            {
                uint code;
                if (NodeHasProblem(id, out code)) bad.Add(id);
            }
            return bad;
        }

        /// <summary>
        /// Removes the device node and lets Windows read the phone again from scratch, which is the way
        /// back from a node that is visible but stuck. The phone itself is untouched.
        /// </summary>
        public static List<string> RemoveNodeAndRescan()
        {
            var lines = new List<string>();
            if (!Diagnostics.IsAdmin())
            {
                lines.Add("شيل الجهاز من ويندوز محتاج صلاحية مدير.");
                return lines;
            }
            List<string> bad = ProblemNodes();
            if (bad.Count == 0)
            {
                lines.Add("ويندوز شايف الآيفون وشغّال، مفيش حاجة محتاجة تتشال.");
                return lines;
            }
            foreach (string id in bad)
            {
                string r = Proc.Run("pnputil.exe", "/remove-device \"" + id + "\"", 40000);
                Log.Write("iphone: remove-device " + id + ": " + OneLine(r));
            }
            Proc.Run("pnputil.exe", "/scan-devices", 40000);
            uint code2;
            bool stillBad = false;
            foreach (string id in bad) if (NodeHasProblem(id, out code2)) stillBad = true;
            if (stillBad)
            {
                lines.Add("ويندوز رفض يشيل الجهاز. افصل كابل الآيفون ورجّعه، وشغّل الاسترجاع تاني.");
                return lines;
            }
            lines.Add("شلت الآيفون من ويندوز وخليت ويندوز يقراه من الأول. لو لسه موصول، افصل الكابل ورجّعه تاني.");
            return lines;
        }

        // ---------------------------------------------------------------- mode request

        /// <summary>Read-only: asks the phone for its current USB mode, in a child process, changing nothing.</summary>
        public static string Probe()
        {
            string text = RunChild("--mode-probe");
            if (text == null) return "مش قدرت أسأل الآيفون، والبرنامج ما غيّرش حاجة.";
            if (text.StartsWith("MODE ok=1 mode=", StringComparison.Ordinal))
                return "الآيفون رد على السؤال. وضعه الحالي: " + text.Substring("MODE ok=1 mode=".Length) + ". ما غيّرتش حاجة.";
            if (text.IndexOf("err=dll", StringComparison.Ordinal) >= 0)
                return "ملف الدرايفر اللي جوه البرنامج مش موجود، فمش قادر أسأل الآيفون. ما غيّرتش حاجة.";
            if (text.IndexOf("err=open", StringComparison.Ordinal) >= 0)
                return "الآيفون موصول بس ويندوز مش سايبه للبرنامج. غالبًا الدرايفر لسه مش مسطّب. ما غيّرتش حاجة.";
            return "الآيفون مش موصول، أو الدرايفر مش مسطّب، فمش شايفه. ما غيّرتش حاجة.";
        }

        /// <summary>
        /// Switches the phone to the network mode the cable needs, then shares the PC's internet to the
        /// adapter it brings up. Refuses, changing nothing, when the phone is not reachable through the
        /// filter yet.
        /// </summary>
        public static async Task<string> SwitchAsync(IProgress<string> p)
        {
            string probe = RunChild("--mode-probe");
            if (probe == null || !probe.StartsWith("MODE ok=1", StringComparison.Ordinal))
            {
                Log.Write("iphone: switch refused, probe said: " + (probe ?? "(no answer)"));
                return "البرنامج مش شايف الآيفون على الكابل. وصّل الكابل، واتأكد إن درايفر الكابل متسطّب، وبعدها جرّب تاني. ما اتغيّرش حاجة.";
            }
            if (p != null) p.Report("بطلب من الآيفون وضع الشبكة...");
            string set = RunChild("--mode-set 3");
            if (set == null || !set.StartsWith("MODE ok=1 set=", StringComparison.Ordinal))
            {
                Log.Write("iphone: switch refused by device: " + (set ?? "(no answer)"));
                return "الآيفون رفض طلب التبديل. ما اتغيّرش حاجة على الكمبيوتر. افصل الكابل ورجّعه وجرّب تاني.";
            }
            if (p != null) p.Report("الآيفون قبل التبديل، بمستنى كارت الشبكة...");
            Diag d = Diagnostics.Collect();
            string shared = await IphoneShare.StartAsync(d, p).ConfigureAwait(false);
            return shared;
        }

        private static string RunChild(string arg)
        {
            try
            {
                string exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return null;
                string outFile = Path.Combine(AppEnv.DataDir, "mode-probe.txt");
                try { File.Delete(outFile); } catch { }
                Proc.Run(exe, arg + " --mode-out \"" + outFile + "\"", 30000);
                if (!File.Exists(outFile)) return null;
                return File.ReadAllText(outFile, Encoding.UTF8).Trim();
            }
            catch (Exception ex) { Log.Write("iphone: child: " + ex.Message); return null; }
        }

        // ---- child process side: libusb-win32, no Python, no PATH ----

        [StructLayout(LayoutKind.Sequential)]
        private struct UsbBus
        {
            public IntPtr devices;
            public uint location;
            public IntPtr root_hub;
            public IntPtr next;
            public IntPtr hcpriv;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UsbDeviceDescriptor
        {
            public byte bLength;
            public byte bDescriptorType;
            public ushort bcdUSB;
            public byte bDeviceClass;
            public byte bDeviceSubClass;
            public byte bDeviceProtocol;
            public byte bMaxPacketSize0;
            public ushort idVendor;
            public ushort idProduct;
            public ushort bcdDevice;
            public byte iManufacturer;
            public byte iProduct;
            public byte iSerialNumber;
            public byte bNumConfigurations;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UsbDevice
        {
            public IntPtr next;
            public IntPtr prev;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 512)]
            public byte[] filename;
            public IntPtr bus;
            public UsbDeviceDescriptor descriptor;
            public IntPtr config;
            public IntPtr dev;
            public byte devnum;
            public byte num_children;
            public IntPtr children;
        }

        [DllImport("libusb0.dll")] private static extern void usb_init();
        [DllImport("libusb0.dll")] private static extern int usb_find_busses();
        [DllImport("libusb0.dll")] private static extern int usb_find_devices();
        [DllImport("libusb0.dll")] private static extern IntPtr usb_get_busses();
        [DllImport("libusb0.dll")] private static extern IntPtr usb_open(IntPtr dev);
        [DllImport("libusb0.dll")] private static extern int usb_close(IntPtr dev);
        [DllImport("libusb0.dll")] private static extern int usb_control_msg(IntPtr dev, int requesttype, int request,
            int value, int index, byte[] bytes, int size, int timeout);

        private static string EnsureLibusb()
        {
            try
            {
                string dst = Path.Combine(AppEnv.DataDir, "libusb0.dll");
                if (File.Exists(dst) && new FileInfo(dst).Length > 4096) return dst;
                using (Stream s = typeof(IphoneDriver).Assembly.GetManifestResourceStream("UsbNetShare.libusb0.dll"))
                {
                    if (s == null) return null;
                    using (FileStream f = File.Create(dst)) s.CopyTo(f);
                }
                return dst;
            }
            catch (Exception ex) { Log.Write("iphone: extract dll: " + ex.Message); return null; }
        }

        /// <summary>Child entry: reads or sets the phone's USB mode and writes one line, then exits.</summary>
        public static int ChildMain(string arg, string outFile)
        {
            string result;
            try { result = ChildWork(arg); }
            catch (Exception ex) { result = "MODE ok=0 err=" + ex.GetType().Name + " " + OneLine(ex.Message); }
            try { if (!string.IsNullOrEmpty(outFile)) File.WriteAllText(outFile, result, new UTF8Encoding(false)); } catch { }
            return 0;
        }

        private static string ChildWork(string arg)
        {
            string dll = EnsureLibusb();
            if (dll == null) return "MODE ok=0 err=dll";
            try { NativeLibrary.Load(dll); }
            catch (Exception ex) { return "MODE ok=0 err=dll " + OneLine(ex.Message); }

            usb_init();
            usb_find_busses();
            usb_find_devices();
            IntPtr buses = usb_get_busses();
            if (buses == IntPtr.Zero) return "MODE ok=0 err=none";

            bool wantSet = arg.StartsWith("--mode-set", StringComparison.OrdinalIgnoreCase);
            int mode = 3;
            if (wantSet)
            {
                string[] parts = arg.Split(' ');
                if (parts.Length > 1) int.TryParse(parts[1], out mode);
            }

            int busCount = 0;
            IntPtr bus = buses;
            while (bus != IntPtr.Zero && busCount++ < 32)
            {
                UsbBus b = Marshal.PtrToStructure<UsbBus>(bus);
                IntPtr dev = b.devices;
                int devCount = 0;
                while (dev != IntPtr.Zero && devCount++ < 128)
                {
                    UsbDevice u = Marshal.PtrToStructure<UsbDevice>(dev);
                    if (u.descriptor.idVendor == VendorApple)
                    {
                        IntPtr h = usb_open(dev);
                        if (h != IntPtr.Zero)
                        {
                            try
                            {
                                byte[] buf = new byte[4];
                                int r = usb_control_msg(h, 0xC0, 0x45, 0, 0, buf, 4, 2000);
                                if (r < 0) return "MODE ok=0 err=open";
                                string current = buf[0] + ":" + buf[1] + ":" + buf[2] + ":" + buf[3];
                                if (!wantSet) return "MODE ok=1 mode=" + current;
                                byte[] one = new byte[1];
                                int s = usb_control_msg(h, 0xC0, 0x52, 0, mode, one, 1, 2000);
                                if (s != 1) return "MODE ok=0 err=set " + current;
                                return "MODE ok=1 set=" + mode + " reply=" + one[0] + " was=" + current;
                            }
                            finally { usb_close(h); }
                        }
                    }
                    dev = u.next;
                }
                bus = b.next;
            }
            return "MODE ok=0 err=none";
        }

        private static string OneLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\r", " ").Replace("\n", " ").Trim();
        }
    }
}
