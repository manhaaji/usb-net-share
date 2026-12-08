using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System;

namespace UsbNetShare
{

namespace UsbNetShare
{
    internal static class Program
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        [STAThread]
        private static int Main(string[] args)
        {
            bool selftest = false;
            string outFile = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--selftest") selftest = true;
                if (args[i] == "--out" && i + 1 < args.Length) outFile = args[i + 1];
            }

            if (selftest) return SelfTest(outFile);

            ApplicationConfiguration.Initialize();
            Application.ThreadException += (s, e) => Log.Fatal(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Fatal(e.ExceptionObject as Exception);
            Application.Run(new MainForm());
            return 0;
        }

        private static int SelfTest(string outFile)
        {
            try { AttachConsole(-1); } catch { }
            var sb = new StringBuilder();
            int code;
            try
            {
                Diag d = Diagnostics.Collect();
                sb.AppendLine("== USB Net Share selftest " + AppEnv.Version + " ==");
                sb.AppendLine(Diagnostics.Summary(d));
                sb.AppendLine();
                sb.AppendLine(Diagnostics.Report(d));
                sb.AppendLine("RESULT: OK");
                code = 0;
            }
            catch (Exception ex)
            {
                sb.AppendLine("RESULT: FAIL " + ex.GetType().Name + ": " + ex.Message);
                code = 2;
            }
            string text = sb.ToString();
            try { Console.Out.Write(text); } catch { }
            if (!string.IsNullOrEmpty(outFile))
            {
                try { File.WriteAllText(outFile, text, new UTF8Encoding(false)); } catch { }
            }
            return code;
        }
    }
}


namespace UsbNetShare
{
    /// <summary>Append-only log next to the app data folder, UTF-8, never shown to the user.</summary>
    internal static class Log
    {
        private static readonly object Gate = new object();

        public static string FilePath
        {
            get { return Path.Combine(AppEnv.DataDir, "usb-net-share.log"); }
        }

        public static void Write(string line)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(AppEnv.DataDir);
                    File.AppendAllText(FilePath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }

        public static void Fatal(Exception ex)
        {
            if (ex == null) return;
            Write("FATAL " + ex);
            MessageBox.Show("حصل خطأ غير متوقع:\n\n" + ex.Message,
                "USB Net Share", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal static class AppEnv
    {
        public static string DataDir
        {
            get
            {
                string p = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "UsbNetShare");
                Directory.CreateDirectory(p);
                return p;
            }
        }

        public static string BinDir { get { return Path.Combine(DataDir, "bin"); } }

        public static string ExeDir
        {
            get { return Path.GetDirectoryName(Environment.ProcessPath ?? Application.StartupPath); }
        }

        public static string Version
        {
            get { return "1.0.3"; }
        }
    }
}


namespace UsbNetShare
{
    internal class MainForm : Form
    {
        private readonly Label _status = new Label();
        private readonly RichTextBox _report = new RichTextBox();
        private readonly Button _btnGo = new Button();
        private readonly Button _btnStop = new Button();
        private readonly Button _btnHotspot = new Button();
        private readonly Button _btnScan = new Button();
        private readonly Button _btnGuideA = new Button();
        private readonly Button _btnGuideI = new Button();
        private readonly ProgressBar _bar = new ProgressBar();
        private bool _busy;
        private string _lastHotspot = "";

        public MainForm()
        {
            Text = "USB Net Share";
            RightToLeft = RightToLeft.Yes;
            Font = new Font("Segoe UI", 10f);
            ClientSize = new Size(1000, 700);
            MinimumSize = new Size(860, 560);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
            BackColor = Color.FromArgb(248, 249, 251);
            Padding = new Padding(16);

            var title = new Label
            {
                Text = "USB Net Share",
                Font = new Font("Segoe UI", 18f, FontStyle.Bold),
                Dock = DockStyle.Top,
                Height = 44,
                ForeColor = Color.FromArgb(20, 30, 48)
            };
            var sub = new Label
            {
                Text = "نت الكمبيوتر على الموبايل عن طريق الكابل — البرنامج بيعرف الموبايل لوحده",
                Dock = DockStyle.Top,
                Height = 26,
                ForeColor = Color.FromArgb(90, 100, 120)
            };

            var side = new Panel { Dock = DockStyle.Right, Width = 250, Padding = new Padding(10, 6, 0, 0) };

            Style(_btnGo, "ابدأ المشاركة", Color.FromArgb(16, 137, 62), 15f);
            Style(_btnStop, "إيقاف الكل", Color.FromArgb(176, 42, 42), 10.5f);
            Style(_btnHotspot, "الهوت سبوت", Color.FromArgb(0, 120, 212), 10.5f);
            Style(_btnScan, "فحص تاني", Color.FromArgb(84, 94, 112), 10.5f);
            Style(_btnGuideA, "خطوات أندرويد", Color.FromArgb(120, 128, 142), 10f);
            Style(_btnGuideI, "خطوات آيفون", Color.FromArgb(120, 128, 142), 10f);

            int y = 4;
            _btnGo.Left = 10; _btnGo.Top = y; _btnGo.Width = 220; _btnGo.Height = 58;
            side.Controls.Add(_btnGo);
            y += 70;
            Button[] rest = new Button[] { _btnStop, _btnHotspot, _btnScan, _btnGuideA, _btnGuideI };
            foreach (Button b in rest)
            {
                b.Left = 10;
                b.Top = y;
                b.Width = 220;
                b.Height = 42;
                side.Controls.Add(b);
                y += 50;
            }

            _report.Dock = DockStyle.Fill;
            _report.ReadOnly = true;
            _report.BorderStyle = BorderStyle.FixedSingle;
            _report.BackColor = Color.White;
            _report.Font = new Font("Segoe UI", 10f);
            _report.RightToLeft = RightToLeft.Yes;
            _report.WordWrap = true;
            _report.Text = "بفحص الجهاز..." + Environment.NewLine;

            var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 8, 12, 8) };
            host.Controls.Add(_report);

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 34 };
            _bar.Dock = DockStyle.Left;
            _bar.Width = 160;
            _bar.Style = ProgressBarStyle.Marquee;
            _bar.Visible = false;
            _status.Dock = DockStyle.Fill;
            _status.TextAlign = ContentAlignment.MiddleRight;
            _status.ForeColor = Color.FromArgb(70, 80, 96);
            _status.Text = "بفحص الجهاز...";
            bottom.Controls.Add(_status);
            bottom.Controls.Add(_bar);

            Controls.Add(host);
            Controls.Add(side);
            Controls.Add(bottom);
            Controls.Add(sub);
            Controls.Add(title);

            _btnGo.Click += async (s, e) => await GoAsync();
            _btnStop.Click += async (s, e) => await StopAllAsync();
            _btnHotspot.Click += async (s, e) => await HotspotAsync();
            _btnScan.Click += async (s, e) => await ScanAsync(true);
            _btnGuideA.Click += (s, e) => ShowGuide("خطوات أندرويد", Guides.Android);
            _btnGuideI.Click += (s, e) => ShowGuide("خطوات آيفون", Guides.Iphone);
            Shown += async (s, e) => await ScanAsync(false);
        }

        private static void Style(Button b, string text, Color back, float size)
        {
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = back;
            b.ForeColor = Color.White;
            b.Font = new Font("Segoe UI", size, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
        }

        private void SetBusy(bool busy, string what)
        {
            _busy = busy;
            _bar.Visible = busy;
            _btnGo.Enabled = !busy;
            _btnStop.Enabled = true;
            _btnHotspot.Enabled = !busy;
            _btnScan.Enabled = !busy;
            _btnGuideA.Enabled = !busy;
            _btnGuideI.Enabled = !busy;
            _status.Text = busy ? what : "جاهز.";
        }

        private string _lastBlock = "";

        private void Append(string text)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => Append(text))); return; }
            if (text == _lastBlock)
            {
                _status.Text = "نفس النتيجة اللي قبلها — مفيش تغيير.";
                return;
            }
            _lastBlock = text;
            _report.AppendText(Environment.NewLine + text + Environment.NewLine);
            _report.SelectionStart = _report.TextLength;
            _report.ScrollToCaret();
        }

        private IProgress<string> Progress()
        {
            return new Progress<string>(m => { _status.Text = m; });
        }

        private async Task ScanAsync(bool append)
        {
            if (_busy) return;
            SetBusy(true, "بفحص الجهاز...");
            try
            {
                Diag d = await Task.Run(() => Diagnostics.Collect());
                string text = Diagnostics.Summary(d) + Environment.NewLine + Diagnostics.Report(d);
                if (InvokeRequired) { BeginInvoke(new Action(() => { _report.Text = text; })); }
                else _report.Text = text;
                Log.Write("scan: adapters=" + d.Adapters.Count + " uplink=" + d.UplinkName + " wifi=" + d.WifiName);
            }
            catch (Exception ex) { Append("الفحص فشل: " + ex.Message); }
            finally { SetBusy(false, ""); }
        }

        private async Task GoAsync()
        {
            if (_busy) return;
            SetBusy(true, "بدوّر على الموبايل...");
            try
            {
                Diag d = await Task.Run(() => Diagnostics.Collect());
                Append(await AutoShare.StartAsync(d, Progress()));
            }
            catch (Exception ex) { Log.Write("go: " + ex); Append("المشاركة: " + ex.Message); }
            finally { SetBusy(false, ""); }
        }

        private async Task HotspotAsync()
        {
            if (_busy) return;
            SetBusy(true, "بشغّل الهوت سبوت...");
            try
            {
                Settings st = Settings.Load();
                string text = await Hotspot.StartAsync(st.Ssid, st.Password);
                if (text == _lastHotspot)
                {
                    _status.Text = "نفس نتيجة المحاولة اللي قبلها — مفيش تغيير.";
                }
                else
                {
                    _lastHotspot = text;
                    Append(text);
                }
            }
            catch (Exception ex) { Log.Write("hotspot: " + ex); Append("الهوت سبوت: " + ex.Message); }
            finally { SetBusy(false, ""); }
        }

        private async Task StopAllAsync()
        {
            if (_busy) return;
            SetBusy(true, "بوقف كل حاجة...");
            try
            {
                await Task.Run(() => AndroidShare.Stop());
                Append("أندرويد: اتوقف.");
                Append(IphoneShare.Stop());
                Append(await Hotspot.StopAsync());
                Append("كل حاجة رجعت زي ما كانت.");
            }
            catch (Exception ex) { Append("الإيقاف: " + ex.Message); }
            finally { SetBusy(false, ""); }
        }

        private void ShowGuide(string title, string body)
        {
            var f = new Form
            {
                Text = title,
                RightToLeft = RightToLeft.Yes,
                ClientSize = new Size(720, 620),
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                Font = new Font("Segoe UI", 10f)
            };
            var tb = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                RightToLeft = RightToLeft.Yes,
                Font = new Font("Segoe UI", 10.5f),
                Text = body,
                BackColor = Color.White
            };
            var close = new Button { Text = "تمام", Dock = DockStyle.Bottom, Height = 40, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(0, 120, 212), ForeColor = Color.White, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold) };
            close.Click += (s, e) => f.Close();
            f.Controls.Add(tb);
            f.Controls.Add(close);
            f.ShowDialog(this);
        }
    }

    internal class Settings
    {
        public string Ssid = "USB-Net-Share";
        public string Password = "";

        private static string PathFile { get { return Path.Combine(AppEnv.DataDir, "settings.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (File.Exists(PathFile))
                {
                    foreach (string line in File.ReadAllLines(PathFile, Encoding.UTF8))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim();
                        string v = line.Substring(i + 1).Trim();
                        if (k == "ssid" && v.Length > 0) s.Ssid = v;
                        if (k == "pass") s.Password = v;
                    }
                }
            }
            catch { }
            if (string.IsNullOrEmpty(s.Password) || s.Password.Length < 8)
            {
                s.Password = "net" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try { File.WriteAllText(PathFile, "ssid=" + s.Ssid + "\npass=" + s.Password + "\n", new UTF8Encoding(false)); } catch { }
            }
            return s;
        }
    }
}

}
