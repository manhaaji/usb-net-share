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
            string shot = null;
            string modeArg = null;
            bool restoreTest = false;
            string modeOut = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--selftest") selftest = true;
                if (args[i] == "--out" && i + 1 < args.Length) outFile = args[i + 1];
                if (args[i] == "--screenshot" && i + 1 < args.Length) shot = args[i + 1];
                if (args[i] == "--restore-selftest") restoreTest = true;
                if (args[i] == "--mode-probe") modeArg = "--mode-probe";
                if (args[i] == "--mode-set" && i + 1 < args.Length) modeArg = "--mode-set " + args[i + 1];
                if (args[i] == "--mode-out" && i + 1 < args.Length) modeOut = args[i + 1];
            }

            if (restoreTest) return IphoneDriver.RestoreSelfTest(outFile);
            if (modeArg != null) return IphoneDriver.ChildMain(modeArg, modeOut);
            if (selftest) return SelfTest(outFile);

            ApplicationConfiguration.Initialize();
            Application.ThreadException += (s, e) => Log.Fatal(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Fatal(e.ExceptionObject as Exception);

            if (!string.IsNullOrEmpty(shot)) return Screenshot(shot);

            Application.Run(new MainForm());
            return 0;
        }

        private static int Screenshot(string path)
        {
            try
            {
                var f = new MainForm();
                f.Shown += async (s, e) =>
                {
                    await Task.Delay(4500);
                    try
                    {
                        Rectangle r = f.Bounds;
                        using (var bmp = new Bitmap(r.Width, r.Height))
                        {
                            using (Graphics g = Graphics.FromImage(bmp))
                            {
                                g.CopyFromScreen(r.Location, Point.Empty, r.Size);
                            }
                            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    catch (Exception ex) { Log.Write("screenshot failed: " + ex.Message); }
                    f.Close();
                };
                Application.Run(f);
                return 0;
            }
            catch (Exception ex)
            {
                Log.Write("screenshot mode: " + ex);
                return 3;
            }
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
                sb.AppendLine("AP mechanism chosen from the driver: " + Ap.Choose()
                    + " (hosted network supported: " + (Ap.DriverHostsNetwork() ? "yes" : "no") + ")");
                sb.AppendLine("gnirehtet args, 1 device : gnirehtet " + AndroidShare.BuildRunArgs(1, "SERIAL123"));
                sb.AppendLine("gnirehtet args, 2 devices: gnirehtet " + AndroidShare.BuildRunArgs(2, "SERIAL123"));
                sb.AppendLine("usage check (must be 'run' or 'run <serial>'): "
                    + (AndroidShare.BuildRunArgs(1, "X") == "run" && AndroidShare.BuildRunArgs(2, "X") == "run X" ? "OK" : "FAIL"));
                Hotspot.Result hs = Hotspot.Call("status", "", "", 60000);
                Log.Write("selftest hotspot: " + Hotspot.StatusSummary(hs));
                sb.AppendLine("hotspot probe: " + Hotspot.StatusSummary(hs));
                // The tethering call must answer with a structured result. On a machine with a Wi-Fi
                // adapter it must also come back ok; a machine without one still has to say why.
                bool hsOk = hs.Ok || !string.IsNullOrEmpty(hs.Stage);
                if (d.HasWireless && !hs.Ok) hsOk = false;
                sb.AppendLine("hotspot probe check (the tethering path answers, or says why not): " + (hsOk ? "OK" : "FAIL"));
                if (!hsOk) throw new InvalidOperationException("hotspot probe failed: " + (hs.Code ?? "no answer"));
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
            get { return "1.4.0"; }
        }
    }
}


namespace UsbNetShare
{
    internal class MainForm : Form
    {
        // brand palette
        private static readonly Color Navy = Color.FromArgb(0x0d, 0x23, 0x42);
        private static readonly Color Gold = Color.FromArgb(0xc9, 0x96, 0x34);
        private static readonly Color Crimson = Color.FromArgb(0x7f, 0x17, 0x34);
        private static readonly Color Paper = Color.FromArgb(0xfc, 0xfa, 0xf5);
        private static readonly Color Ink = Color.FromArgb(0x1b, 0x24, 0x33);
        private static readonly Color Muted = Color.FromArgb(0x6b, 0x76, 0x86);

        private readonly Label _status = new Label();
        private readonly RichTextBox _report = new RichTextBox();
        private readonly Label _headline = new Label();
        private readonly Button _btnGo = new Button();
        private readonly Button _btnProbe = new Button();
        private readonly Button _btnSwitch = new Button();
        private readonly Button _btnRestore = new Button();
        private readonly Button _btnStop = new Button();
        private readonly Button _btnGuideA = new Button();
        private readonly Button _btnGuideI = new Button();
        private readonly ProgressBar _bar = new ProgressBar();
        private bool _busy;
        private string _lastBlock = "";

        public MainForm()
        {
            Text = "USB Net Share";
            RightToLeft = RightToLeft.Yes;
            Font = new Font("Segoe UI", 10f);
            ClientSize = new Size(1020, 660);
            MinimumSize = new Size(900, 600);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Navy;
            Padding = new Padding(26, 22, 26, 18);
            try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }

            var header = new Panel { Dock = DockStyle.Top, Height = 74 };
            var title = new Label
            {
                Text = "USB Net Share",
                Font = new Font("Segoe UI", 21f, FontStyle.Bold),
                ForeColor = Paper,
                Dock = DockStyle.Top,
                Height = 42,
                TextAlign = ContentAlignment.MiddleRight
            };
            var rule = new Panel { Dock = DockStyle.Top, Height = 3, Width = 64, BackColor = Gold };
            var sub = new Label
            {
                Text = "نت الكمبيوتر على الموبايل عن طريق الكابل",
                Font = new Font("Segoe UI", 10.5f),
                ForeColor = Color.FromArgb(0x9f, 0xae, 0xc4),
                Dock = DockStyle.Top,
                Height = 24,
                TextAlign = ContentAlignment.MiddleRight
            };
            header.Controls.Add(sub);
            header.Controls.Add(rule);
            header.Controls.Add(title);

            // status card
            var statusCard = new Card { Dock = DockStyle.Top, Height = 104, Padding = new Padding(22, 16, 22, 14), Margin = new Padding(0, 0, 0, 16) };
            _headline.Text = "بفحص الجهاز...";
            _headline.Font = new Font("Segoe UI", 13f, FontStyle.Bold);
            _headline.ForeColor = Ink;
            _headline.Dock = DockStyle.Top;
            _headline.Height = 30;
            _headline.TextAlign = ContentAlignment.MiddleRight;
            _status.Text = "بفحص الجهاز...";
            _status.Font = new Font("Segoe UI", 10f);
            _status.ForeColor = Muted;
            _status.Dock = DockStyle.Fill;
            _status.TextAlign = ContentAlignment.TopRight;
            statusCard.Controls.Add(_status);
            statusCard.Controls.Add(_headline);

            // action card
            var actionCard = new Card { Dock = DockStyle.Top, Height = 126, Padding = new Padding(22, 16, 22, 16) };
            var actions = new Panel { Dock = DockStyle.Fill };
            Style(_btnGo, "ابدأ المشاركة", Gold, Navy, 15f, 200, 64);
            Style(_btnStop, "إيقاف الكل", Crimson, Paper, 11f, 130, 64);
            Style(_btnSwitch, "شغّل النت على الآيفون", Gold, Navy, 10f, 210, 64);
            Style(_btnProbe, "افحص الآيفون", Color.FromArgb(0x1c, 0x3c, 0x63), Paper, 10f, 130, 64);
            Style(_btnRestore, "رجّع إعدادات الآيفون", Color.FromArgb(0x1c, 0x3c, 0x63), Paper, 10f, 180, 64);
            actions.Controls.Add(_btnGo);
            actions.Controls.Add(_btnStop);
            actions.Controls.Add(_btnSwitch);
            actions.Controls.Add(_btnProbe);
            actions.Controls.Add(_btnRestore);
            _btnGoRef = _btnGo; _btnStopRef = _btnStop; _btnSwitchRef = _btnSwitch; _btnProbeRef = _btnProbe; _btnRestoreRef = _btnRestore;
            actions.Resize += (s2, e2) => LayoutActions(actions);
            actions.HandleCreated += (s2, e2) => LayoutActions(actions);
            actionCard.Controls.Add(actions);

            // report card
            var reportCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(20, 18, 20, 18) };
            var reportHead = new Label
            {
                Text = "تقرير الفحص",
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                ForeColor = Muted,
                Dock = DockStyle.Top,
                Height = 26,
                TextAlign = ContentAlignment.MiddleRight
            };
            _report.Dock = DockStyle.Fill;
            _report.ReadOnly = true;
            _report.BorderStyle = BorderStyle.None;
            _report.BackColor = Paper;
            _report.ForeColor = Ink;
            _report.Font = new Font("Segoe UI", 10.5f);
            _report.RightToLeft = RightToLeft.Yes;
            _report.WordWrap = true;
            _report.Text = "بفحص الجهاز...";
            reportCard.Controls.Add(_report);
            reportCard.Controls.Add(reportHead);

            var footer = new Panel { Dock = DockStyle.Bottom, Height = 62, Padding = new Padding(0, 14, 0, 12) };
            _bar.Dock = DockStyle.Left;
            _bar.Width = 140;
            _bar.Style = ProgressBarStyle.Marquee;
            _bar.Visible = false;
            var guides = new Panel { Dock = DockStyle.Right, Width = 320 };
            Style(_btnGuideA, "خطوات أندرويد", Color.FromArgb(0x1c, 0x3c, 0x63), Paper, 9.5f, 150, 36);
            Style(_btnGuideI, "خطوات آيفون", Color.FromArgb(0x1c, 0x3c, 0x63), Paper, 9.5f, 150, 36);
            _btnGuideA.Left = 165; _btnGuideA.Top = 0;
            _btnGuideI.Left = 5; _btnGuideI.Top = 0;
            guides.Controls.Add(_btnGuideA);
            guides.Controls.Add(_btnGuideI);
            footer.Controls.Add(_bar);
            footer.Controls.Add(guides);

            Controls.Add(reportCard);
            Controls.Add(Spacer(14));
            Controls.Add(actionCard);
            Controls.Add(Spacer(14));
            Controls.Add(statusCard);
            Controls.Add(header);
            Controls.Add(footer);

            _btnGo.Click += async (s, e) => await GoAsync();
            _btnStop.Click += async (s, e) => await StopAllAsync();
            _btnSwitch.Click += async (s, e) => await SwitchAsync();
            _btnProbe.Click += async (s, e) => await ProbeAsync();
            _btnRestore.Click += async (s, e) => await RestoreAsync();
            _btnGuideA.Click += (s, e) => ShowGuide("خطوات أندرويد", Guides.Android);
            _btnGuideI.Click += (s, e) => ShowGuide("خطوات آيفون", Guides.Iphone);
            Shown += async (s, e) =>
            {
                await StartupCleanupAsync();
                await ScanAsync();
            };
        }

        private static Panel Spacer(int h)
        {
            return new Panel { Dock = DockStyle.Top, Height = h, BackColor = Navy };
        }

        private static void LayoutActions(Panel host)
        {
            int right = host.ClientSize.Width;
            int top = Math.Max(0, (host.ClientSize.Height - 64) / 2);
            Button[] order = new Button[] { _btnGoRef, _btnStopRef, _btnSwitchRef, _btnProbeRef, _btnRestoreRef };
            foreach (Button b in order)
            {
                if (b == null) continue;
                right -= b.Width;
                b.Left = Math.Max(0, right);
                b.Top = top;
                right -= 14;
            }
        }

        private static Button _btnGoRef;
        private static Button _btnSwitchRef;
        private static Button _btnProbeRef;
        private static Button _btnRestoreRef;
        private static Button _btnStopRef;

        private static void Style(Button b, string text, Color back, Color fore, float size, int width, int height)
        {
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = back;
            b.ForeColor = fore;
            b.Font = new Font("Segoe UI", size, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
            b.Width = width;
            b.Height = height;
            b.Margin = new Padding(0, 0, 12, 0);
        }

        private void SetBusy(bool busy, string what)
        {
            _busy = busy;
            _bar.Visible = busy;
            _btnGo.Enabled = !busy;
            _btnStop.Enabled = true;
            _btnSwitch.Enabled = !busy;
            _btnProbe.Enabled = !busy;
            _btnRestore.Enabled = !busy;
            _btnGuideA.Enabled = !busy;
            _btnGuideI.Enabled = !busy;
            if (busy) { _status.Text = what; }
        }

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

        /// <summary>
        /// Runs on every launch, before anything else: puts back whatever a previous run left behind,
        /// even when that run crashed instead of being stopped. Silent when there is nothing to clean.
        /// </summary>
        private async Task StartupCleanupAsync()
        {
            try
            {
                string leftover = await Task.Run(() => Ap.CleanupLeftover());
                if (!string.IsNullOrEmpty(leftover)) Append(leftover);
            }
            catch (Exception ex) { Log.Write("startup cleanup: " + ex); }
        }

        private async Task ScanAsync()
        {
            if (_busy) return;
            SetBusy(true, "بفحص الجهاز...");
            try
            {
                Diag d = await Task.Run(() => Diagnostics.Collect());
                string summary = Diagnostics.Summary(d);
                string full = Diagnostics.Report(d);
                _headline.Text = Headline(d);
                _status.Text = summary.Replace(Environment.NewLine, " ").Trim();
                if (InvokeRequired) { BeginInvoke(new Action(() => { _report.Text = full; })); }
                else _report.Text = full;
                Log.Write("scan: adapters=" + d.Adapters.Count + " uplink=" + d.UplinkName + " wifi=" + d.WifiName);
            }
            catch (Exception ex) { Append("الفحص فشل: " + ex.Message); }
            finally { SetBusy(false, ""); }
        }

        private static string Headline(Diag d)
        {
            if (!d.IsAdmin) return "البرنامج محتاج صلاحية مدير.";
            if (d.HasIphoneNic) return "آيفون جاهز — اضغط ابدأ المشاركة.";
            return "اضغط «ابدأ المشاركة» — البرنامج بيفتح شبكة على الواي فاي، أو يشارك على الكابل لو الموبايل موصول.";
        }

        private async Task GoAsync()
        {
            if (_busy) return;
            string leftover = await Task.Run(() => Ap.CleanupLeftover());
            if (!string.IsNullOrEmpty(leftover)) Append(leftover);
            SetBusy(true, "بدوّر على الموبايل...");
            try
            {
                Diag d = await Task.Run(() => Diagnostics.Collect());
                Append(await AutoShare.StartAsync(d, Progress()));
            }
            catch (Exception ex) { Log.Write("go: " + ex); Append("المشاركة: " + ex.Message); }
            finally { SetBusy(false, ""); }
        }

        private async Task SwitchAsync()
        {
            if (_busy) return;
            DialogResult r = MessageBox.Show(
                "هيطلب من الآيفون إنه يحوّل الكابل لوضع الشبكة، وبعدها يشارك نت الكمبيوتر عليه.\nلو حصلت مشكلة، زرار «رجّع إعدادات الآيفون» بيرجّع كل حاجة. تحب أكمل؟",
                "تشغيل النت على الآيفون",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            SetBusy(true, "بشغّل النت على الآيفون...");
            try
            {
                string line = await IphoneDriver.SwitchAsync(Progress());
                if (line.StartsWith("البرنامج مش شايف الآيفون", StringComparison.Ordinal))
                {
                    SetBusy(false, "");
                    DialogResult install = MessageBox.Show(
                        "البرنامج مش شايف الآيفون على الكابل. أسطّب درايفر الكابل دلوقتي؟\nالتسطيب بيغيّر إعدادات الجهاز، وزرار «رجّع إعدادات الآيفون» بيرجّعها زي ما كانت.",
                        "تسطيب درايفر الكابل",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2);
                    line = "";
                    if (install == DialogResult.Yes)
                    {
                        SetBusy(true, "بسطّب درايفر الكابل...");
                        var il = await Task.Run(() => IphoneDriver.Install());
                        foreach (string l in il) Append(l);
                        if (il.Count > 0 && il[0].IndexOf("بقى مجاوب", StringComparison.Ordinal) >= 0)
                        {
                            SetBusy(true, "بجرب التبديل...");
                            line = await IphoneDriver.SwitchAsync(Progress());
                        }
                    }
                }
                if (!string.IsNullOrEmpty(line)) Append(line);
            }
            catch (Exception ex) { Log.Write("switch: " + ex); Append("التبديل: " + ex.Message); }
            finally { SetBusy(false, ""); }
        }

        private async Task ProbeAsync()
        {
            if (_busy) return;
            SetBusy(true, "بسأل الآيفون من غير ما أغيّر حاجة...");
            try { Append(await Task.Run(() => IphoneDriver.Probe())); }
            catch (Exception ex) { Log.Write("probe: " + ex); Append("السؤال: " + ex.Message); }
            finally { SetBusy(false, ""); }
        }

        private async Task RestoreAsync()
        {
            if (_busy) return;
            DialogResult r = MessageBox.Show(
                "هيرجّع إعدادات الآيفون ودرايفر الكابل زي ما كانت قبل البرنامج، ويشيل أي حاجة البرنامج حطها.\nتحب أكمل؟",
                "استرجاع الإعدادات",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            SetBusy(true, "برجّع الإعدادات...");
            try
            {
                var lines = await Task.Run(() => IphoneDriver.Restore());
                foreach (string l in lines) Append(l);

                var bad = await Task.Run(() => IphoneDriver.ProblemNodes());
                if (bad.Count > 0)
                {
                    SetBusy(false, "");
                    DialogResult fix = MessageBox.Show(
                        "الآيفون ظاهر لويندوز بس مش شغّال. أشيله من ويندوز وأخلي ويندوز يقراه من الأول؟\nالآيفون نفسه ما بيتأثرش، بس ويندوز هينسى إعداداته للجهاز.",
                        "الآيفون مش شغّال في ويندوز",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                    if (fix == DialogResult.Yes)
                    {
                        SetBusy(true, "بشيل الجهاز وخلي ويندوز يقراه من الأول...");
                        var fixedLines = await Task.Run(() => IphoneDriver.RemoveNodeAndRescan());
                        foreach (string l in fixedLines) Append(l);
                    }
                }
            }
            catch (Exception ex) { Log.Write("restore: " + ex); Append("الاسترجاع: " + ex.Message); }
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
                Append(Ap.Stop());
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
                ClientSize = new Size(740, 640),
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                BackColor = Navy,
                Padding = new Padding(18),
                Font = new Font("Segoe UI", 10f)
            };
            var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(18) };
            var tb = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                RightToLeft = RightToLeft.Yes,
                Font = new Font("Segoe UI", 10.5f),
                Text = body,
                BackColor = Paper,
                ForeColor = Ink
            };
            card.Controls.Add(tb);
            var close = new Button { Text = "تمام", Dock = DockStyle.Bottom, Height = 44, FlatStyle = FlatStyle.Flat, BackColor = Gold, ForeColor = Navy, Font = new Font("Segoe UI", 11f, FontStyle.Bold) };
            close.FlatAppearance.BorderSize = 0;
            close.Click += (s, e) => f.Close();
            f.Controls.Add(card);
            f.Controls.Add(close);
            f.ShowDialog(this);
        }
    }

    /// <summary>Paper-coloured card with a subtle rounded corner.</summary>
    internal class Card : Panel
    {
        public Card()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(0xfc, 0xfa, 0xf5);
            Padding = new Padding(20);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var path = Round(ClientRectangle, 10))
            using (var brush = new SolidBrush(BackColor))
            {
                e.Graphics.FillPath(brush, path);
            }
            base.OnPaint(e);
        }

        private static System.Drawing.Drawing2D.GraphicsPath Round(Rectangle r, int radius)
        {
            var path = new System.Drawing.Drawing2D.GraphicsPath();
            int d = radius * 2;
            if (r.Width <= d || r.Height <= d) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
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
