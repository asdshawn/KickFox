using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Security.Principal;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KickFox
{
    /// <summary>
    /// KickFox.exe — the unprivileged half of KickFox: tray icon, settings window and update client.
    /// All monitoring and adapter restarts happen in KickFoxService.exe; this app talks to it over a named pipe.
    /// </summary>
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string exe = Application.ExecutablePath;
            string dir = Path.GetDirectoryName(exe);
            bool trayOnly = HasArg(args, "--tray");

            if (HasArg(args, "--repair"))
            {
                Environment.ExitCode = Repair(dir) ? 0 : 1;
                return;
            }

            bool isNew;
            using (var mutex = new Mutex(true, Names.TrayMutex, out isNew))
            {
                if (!isNew)
                {
                    if (!trayOnly) SignalShowSettings();
                    return;
                }

                if (!IsServiceInstalledSafe())
                {
                    if (IsAdministrator())
                    {
                        // Upgrade from v1.x: the old updater restarts us elevated. Finish setup, then drop privileges.
                        if (Repair(dir))
                        {
                            mutex.ReleaseMutex();
                            ServiceSetup.LaunchUnelevated(exe);
                        }
                        return;
                    }

                    DialogResult answer = MessageBox.Show(
                        L10n.T("The KickFox background service is not installed, so your connection is not being monitored.\n\nInstall it now? (Administrator permission required)",
                               "KickFox 背景服務尚未安裝，目前沒有在監控網路。\n\n要現在安裝嗎？（需要系統管理員權限）"),
                        "KickFox", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (answer == DialogResult.Yes) RunRepairElevated(exe);
                }

                Application.Run(new TrayApp(!trayOnly));
            }
        }

        static bool HasArg(string[] args, string name)
        {
            foreach (string a in args) if (a.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static bool IsAdministrator()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        static bool IsServiceInstalledSafe()
        {
            try { return ServiceSetup.IsServiceInstalled(); } catch { return true; }
        }

        static bool Repair(string dir)
        {
            try
            {
                ServiceSetup.InstallOrUpdate(dir);
                ServiceSetup.StartService();
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(L10n.T("KickFox setup could not be completed:\n", "KickFox 設定未能完成：\n") + ex.Message, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        static void RunRepairElevated(string exe)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, "--repair");
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                using (Process p = Process.Start(psi)) p.WaitForExit();
            }
            catch (Win32Exception) { } // UAC prompt cancelled
        }

        static void SignalShowSettings()
        {
            try
            {
                using (EventWaitHandle ewh = EventWaitHandle.OpenExisting(Names.ShowSettingsEvent)) ewh.Set();
            }
            catch { }
        }
    }

    public class TargetInputDialog : Form
    {
        public string TargetIP { get; private set; }
        private readonly TextBox txtInput;

        public TargetInputDialog()
        {
            SuspendLayout();
            Font = SystemFonts.MessageBoxFont;
            Text = L10n.T("Add Ping Target", "新增 Ping 目標");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;

            var lbl = new Label { Text = L10n.T("IP address or host name:", "IP 位址或主機名稱："), Location = new Point(16, 16), AutoSize = true };
            txtInput = new TextBox { Location = new Point(16, 40), Width = 280 };
            var btnOk = new Button { Text = L10n.T("OK", "確定"), Location = new Point(134, 76), Size = new Size(78, 28) };
            btnOk.Click += delegate { TargetIP = txtInput.Text.Trim(); DialogResult = DialogResult.OK; Close(); };
            var btnCancel = new Button { Text = L10n.T("Cancel", "取消"), Location = new Point(218, 76), Size = new Size(78, 28) };
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };

            Controls.AddRange(new Control[] { lbl, txtInput, btnOk, btnCancel });
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(312, 118);
            ResumeLayout(false);
            PerformLayout();
        }
    }
    public class TrayApp : Form
    {
        public const string CURRENT_VERSION = "v" + AppInfo.Version;
        private const int ServiceTimeoutMs = 1500;

        private readonly bool showOnStart;
        private EventWaitHandle showEvent;
        private NotifyIcon trayIcon;
        private System.Windows.Forms.Timer statusTimer;
        private System.Windows.Forms.Timer animTimer;
        private int statusPollBusy;
        private Config serviceConfig;          // last config received from the service
        private bool updateCheckScheduled;

        private Icon iconNormal, iconKickA, iconKickB, iconFatal, iconPaused;
        private bool isAnimFrameA = true;
        private string currentTrayMode = "";

        // Settings UI
        private CheckBox chkEnable;
        private GroupBox grpSettings;
        private NumericUpDown nudInterval, nudMaxRetries, nudUpdateDays;
        private CheckBox chkUseMaxRetries;
        private ListBox lstTargets;
        private Button btnCheckUpdate, btnCheckNow;
        private Panel pnlStatusLight;
        private Label lblStatus;

        public TrayApp(bool showOnStart)
        {
            this.showOnStart = showOnStart;
            LoadIcons();
            InitializeUI();
            InitializeTray();

            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Names.ShowSettingsEvent);
            var t = new Thread(WaitShowEvent);
            t.IsBackground = true;
            t.Start();

            statusTimer = new System.Windows.Forms.Timer();
            statusTimer.Interval = 1500;
            statusTimer.Tick += delegate { PollStatus(); };
            statusTimer.Start();

            if (!showOnStart)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = false;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (!showOnStart)
            {
                Hide();
                ShowInTaskbar = false;
            }
            else
            {
                OnSettings(null, null);
            }
            PollStatus();
        }

        // ───────────────────────── Icons ─────────────────────────

        private void LoadIcons()
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            Size size = SystemInformation.SmallIconSize; // pick the frame matching the current DPI
            iconNormal = LoadIcon(asm, "IconNormal.ico", size, SystemIcons.Shield);
            iconKickA = LoadIcon(asm, "IconKickA.ico", size, SystemIcons.Warning);
            iconKickB = LoadIcon(asm, "IconKickB.ico", size, SystemIcons.Warning);
            iconFatal = LoadIcon(asm, "IconFatal.ico", size, SystemIcons.Error);
            iconPaused = MakeGrayIcon(iconNormal) ?? iconFatal;

            animTimer = new System.Windows.Forms.Timer();
            animTimer.Interval = 500;
            animTimer.Tick += delegate
            {
                isAnimFrameA = !isAnimFrameA;
                if (currentTrayMode == "Kick") trayIcon.Icon = isAnimFrameA ? iconKickA : iconKickB;
            };
        }

        private static Icon LoadIcon(System.Reflection.Assembly asm, string name, Size size, Icon fallback)
        {
            try
            {
                using (Stream s = asm.GetManifestResourceStream(name)) return new Icon(s, size);
            }
            catch
            {
                return fallback;
            }
        }

        /// <summary>Greyed-out, semi-transparent copy of the normal icon: "paused" (not "failed").</summary>
        private static Icon MakeGrayIcon(Icon source)
        {
            try
            {
                using (Bitmap src = source.ToBitmap())
                using (Bitmap gray = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(gray))
                    using (ImageAttributes attributes = new ImageAttributes())
                    {
                        attributes.SetColorMatrix(new ColorMatrix(new float[][] {
                            new float[] { 0.30f, 0.30f, 0.30f, 0, 0 },
                            new float[] { 0.59f, 0.59f, 0.59f, 0, 0 },
                            new float[] { 0.11f, 0.11f, 0.11f, 0, 0 },
                            new float[] { 0, 0, 0, 0.55f, 0 },
                            new float[] { 0, 0, 0, 0, 1 } }));
                        g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attributes);
                    }
                    return Icon.FromHandle(gray.GetHicon()); // created once per process
                }
            }
            catch
            {
                return null;
            }
        }

        private void SetTrayState(string mode, string tooltip)
        {
            if (mode != currentTrayMode)
            {
                currentTrayMode = mode;
                if (mode == "Kick") { isAnimFrameA = true; trayIcon.Icon = iconKickA; animTimer.Start(); }
                else
                {
                    animTimer.Stop();
                    trayIcon.Icon = mode == "Fatal" ? iconFatal : mode == "Paused" ? iconPaused : iconNormal;
                }
            }
            if (tooltip.Length > 63) tooltip = tooltip.Substring(0, 60) + "...";
            if (trayIcon.Text != tooltip) trayIcon.Text = tooltip;
        }

        // ───────────────────────── Tray ─────────────────────────

        private void InitializeTray()
        {
            var menu = new ContextMenuStrip();
            var settingsItem = new ToolStripMenuItem(L10n.T("Settings", "設定"), null, OnSettings);
            settingsItem.Font = new Font(settingsItem.Font, FontStyle.Bold);
            menu.Items.Add(settingsItem);
            menu.Items.Add(new ToolStripMenuItem(L10n.T("Check connection now", "立即檢查連線"), null, delegate { SendCheckNow(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(L10n.T("Exit tray icon (monitoring keeps running)", "結束圖示（監控仍在背景執行）"), null, OnExit));

            trayIcon = new NotifyIcon();
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += OnSettings;
            trayIcon.Icon = iconNormal;
            trayIcon.Visible = true;
            SetTrayState("Normal", L10n.T("KickFox: Starting...", "KickFox：啟動中..."));
        }

        private void WaitShowEvent()
        {
            while (true)
            {
                try
                {
                    if (showEvent.WaitOne() && IsHandleCreated) BeginInvoke(new Action(delegate { OnSettings(null, null); }));
                }
                catch { Thread.Sleep(1000); }
            }
        }

        // ───────────────────────── Service status ─────────────────────────

        private void PollStatus()
        {
            if (Interlocked.CompareExchange(ref statusPollBusy, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                PipeResponse response = null;
                try { response = ControlClient.Send("status", ServiceTimeoutMs); } catch { }
                RunOnUI(delegate
                {
                    Interlocked.Exchange(ref statusPollBusy, 0);
                    ApplyStatus(response == null ? null : response.Status);
                });
            });
        }

        private void ApplyStatus(StatusSnapshot s)
        {
            string trayMode, tooltip, headline;
            Color color;

            if (s == null)
            {
                pnlStatusLight.BackColor = Color.Gray;
                lblStatus.Text = L10n.T("The KickFox service is not running.\nReinstall KickFox if this persists.", "KickFox 背景服務未執行。\n若持續發生，請重新安裝 KickFox。");
                SetTrayState("Paused", L10n.T("KickFox: Background service is not running", "KickFox：背景服務未執行"));
                SetSettingsAvailable(false);
                return;
            }

            SetSettingsAvailable(true);
            if (!updateCheckScheduled)
            {
                updateCheckScheduled = true;
                LoadConfigFromService(false);
                CheckForUpdates(false);
            }

            DateTime? sleepUntil = StatusSnapshot.ParseTime(s.SleepUntil);
            string sleepText = sleepUntil.HasValue ? sleepUntil.Value.ToString("HH:mm") : "--:--";

            switch (s.GetState())
            {
                case MonitorState.Online:
                    trayMode = "Normal"; color = Color.LimeGreen;
                    tooltip = string.Format(L10n.T("KickFox: Online (ping {0} ms)", "KickFox：連線正常（Ping {0} ms）"), s.PingMs);
                    headline = string.Format(L10n.T("Online (ping {0} ms)", "連線正常（Ping {0} ms）"), s.PingMs);
                    break;
                case MonitorState.Kicking:
                    trayMode = "Kick"; color = Color.Gold;
                    tooltip = L10n.T("KickFox: Connection lost, kicking the Wi-Fi adapter...", "KickFox：偵測到斷線，正在踢醒網卡...");
                    headline = L10n.T("Wi-Fi link lost. Restarting the adapter...", "Wi-Fi 連線中斷，正在重新啟動網卡...");
                    break;
                case MonitorState.UpstreamWifi:
                    trayMode = "Fatal"; color = Color.Orange;
                    tooltip = L10n.T("KickFox: Wi-Fi OK but internet down - check modem/ISP", "KickFox：Wi-Fi 正常但外網中斷，請檢查數據機/ISP");
                    headline = L10n.T("Internet down, but your router is reachable.\nLikely a modem/ISP problem - Wi-Fi was not restarted.", "外網中斷，但路由器可以連線。\n可能是數據機或 ISP 的問題，未重啟 Wi-Fi。");
                    break;
                case MonitorState.UpstreamWired:
                    trayMode = "Fatal"; color = Color.Orange;
                    tooltip = L10n.T("KickFox: Internet down on wired connection", "KickFox：有線網路外網中斷，未重啟 Wi-Fi");
                    headline = L10n.T("Internet down on your wired connection.\nWi-Fi was not restarted.", "有線網路的外網中斷。\n未重啟 Wi-Fi。");
                    break;
                case MonitorState.Sleeping:
                    trayMode = "Fatal"; color = Color.Red;
                    tooltip = string.Format(L10n.T("KickFox: Restarts failed - check modem/cables (retry {0})", "KickFox：重啟失敗，請檢查數據機或線路（{0} 再試）"), sleepText);
                    headline = string.Format(L10n.T("Restarting Wi-Fi didn't help.\nPaused until {0}. Check your modem or cables.", "重啟 Wi-Fi 無效。\n暫停到 {0}，請檢查數據機或線路。"), sleepText);
                    break;
                case MonitorState.Disabled:
                    trayMode = "Paused"; color = Color.Gray;
                    tooltip = L10n.T("KickFox: Monitoring paused", "KickFox：監控已暫停");
                    headline = L10n.T("Monitoring is paused.", "監控已暫停。");
                    break;
                case MonitorState.ResumeGrace:
                    trayMode = "Normal"; color = Color.LightSkyBlue;
                    tooltip = L10n.T("KickFox: Waiting for Wi-Fi after wake-up...", "KickFox：系統剛喚醒，等待 Wi-Fi 重新連線...");
                    headline = L10n.T("PC just woke up. Waiting for Wi-Fi to reconnect...", "電腦剛從睡眠喚醒，等待 Wi-Fi 重新連線...");
                    break;
                default:
                    trayMode = "Normal"; color = Color.LightSkyBlue;
                    tooltip = L10n.T("KickFox: Checking connection...", "KickFox：正在檢查連線...");
                    headline = L10n.T("Checking connection...", "正在檢查連線...");
                    break;
            }

            SetTrayState(trayMode, tooltip);
            pnlStatusLight.BackColor = color;

            DateTime? lastChecked = StatusSnapshot.ParseTime(s.LastChecked);
            string attempts = s.UseMaxRetries ? string.Format("{0} / {1}", s.Failures, s.MaxRetries) : string.Format(L10n.T("{0} (no limit)", "{0}（無上限）"), s.Failures);
            lblStatus.Text = string.Format("{0}\n{1}{2}\n{3}{4}",
                headline,
                L10n.T("Last check: ", "上次檢查："), lastChecked.HasValue ? lastChecked.Value.ToString("HH:mm:ss") : "--",
                L10n.T("Restart attempts: ", "重啟次數："), attempts);
        }

        private void SetSettingsAvailable(bool available)
        {
            chkEnable.Enabled = available;
            grpSettings.Enabled = available && chkEnable.Checked;
            btnCheckNow.Enabled = available;
        }

        private void SendCheckNow()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { ControlClient.Send("checknow", ServiceTimeoutMs); } catch { }
                RunOnUI(PollStatus);
            });
        }
        // ───────────────────────── Settings window ─────────────────────────

        private void InitializeUI()
        {
            SuspendLayout();
            Font = SystemFonts.MessageBoxFont;
            Text = "KickFox " + CURRENT_VERSION;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            chkEnable = new CheckBox { Text = L10n.T("Enable monitoring", "啟用網路監控"), Location = new Point(16, 14), AutoSize = true };
            chkEnable.Font = new Font(Font, FontStyle.Bold);
            chkEnable.CheckedChanged += delegate { grpSettings.Enabled = chkEnable.Checked && chkEnable.Enabled; };

            grpSettings = new GroupBox { Text = L10n.T("Monitor settings", "監控設定"), Location = new Point(16, 42), Size = new Size(408, 250) };
            var lblInterval = new Label { Text = L10n.T("Check interval (seconds):", "檢查間隔（秒）："), Location = new Point(16, 29), AutoSize = true };
            nudInterval = new NumericUpDown { Location = new Point(220, 26), Width = 80, Minimum = 10, Maximum = 86400 };
            chkUseMaxRetries = new CheckBox { Text = L10n.T("Max restart attempts:", "最多重啟次數："), Location = new Point(16, 59), AutoSize = true };
            nudMaxRetries = new NumericUpDown { Location = new Point(220, 57), Width = 80, Minimum = 0, Maximum = 100 };
            chkUseMaxRetries.CheckedChanged += delegate { nudMaxRetries.Enabled = chkUseMaxRetries.Checked; };

            var lblTargets = new Label { Text = L10n.T("Ping targets (checked in order):", "Ping 目標（依序檢查）："), Location = new Point(16, 92), AutoSize = true };
            lstTargets = new ListBox { Location = new Point(16, 112), Size = new Size(280, 96), IntegralHeight = false };
            var btnUp = new Button { Text = L10n.T("Up", "上移"), Location = new Point(306, 112), Size = new Size(86, 28) };
            btnUp.Click += delegate { MoveTarget(-1); };
            var btnDown = new Button { Text = L10n.T("Down", "下移"), Location = new Point(306, 144), Size = new Size(86, 28) };
            btnDown.Click += delegate { MoveTarget(1); };
            var btnAdd = new Button { Text = L10n.T("Add target", "新增目標"), Location = new Point(16, 212), Size = new Size(136, 28) };
            btnAdd.Click += delegate
            {
                using (var dlg = new TargetInputDialog())
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.TargetIP)) lstTargets.Items.Add(dlg.TargetIP);
                }
            };
            var btnRemove = new Button { Text = L10n.T("Remove target", "移除目標"), Location = new Point(160, 212), Size = new Size(136, 28) };
            btnRemove.Click += delegate { if (lstTargets.SelectedIndex >= 0) lstTargets.Items.RemoveAt(lstTargets.SelectedIndex); };
            grpSettings.Controls.AddRange(new Control[] { lblInterval, nudInterval, chkUseMaxRetries, nudMaxRetries, lblTargets, lstTargets, btnUp, btnDown, btnAdd, btnRemove });

            var grpUpdate = new GroupBox { Text = L10n.T("Updates", "更新"), Location = new Point(16, 300), Size = new Size(408, 64) };
            var lblUpdate = new Label { Text = L10n.T("Check every (days, 0 = each start):", "檢查間隔（天，0 = 每次啟動）："), Location = new Point(16, 29), AutoSize = true };
            nudUpdateDays = new NumericUpDown { Location = new Point(220, 26), Width = 60, Minimum = 0, Maximum = 365 };
            btnCheckUpdate = new Button { Text = L10n.T("Check now", "立即檢查"), Location = new Point(296, 23), Size = new Size(96, 28) };
            btnCheckUpdate.Click += delegate { CheckForUpdates(true); };
            grpUpdate.Controls.AddRange(new Control[] { lblUpdate, nudUpdateDays, btnCheckUpdate });

            var grpStatus = new GroupBox { Text = L10n.T("Status", "目前狀態"), Location = new Point(16, 372), Size = new Size(408, 108) };
            pnlStatusLight = new Panel { Location = new Point(16, 30), Size = new Size(20, 20), BackColor = Color.Gray, BorderStyle = BorderStyle.FixedSingle };
            lblStatus = new Label { Location = new Point(46, 28), Size = new Size(252, 72), Text = L10n.T("Connecting to the KickFox service...", "正在連線到 KickFox 背景服務...") };
            btnCheckNow = new Button { Text = L10n.T("Check now", "立即檢查"), Location = new Point(306, 26), Size = new Size(86, 28) };
            btnCheckNow.Click += delegate { SendCheckNow(); };
            grpStatus.Controls.AddRange(new Control[] { pnlStatusLight, lblStatus, btnCheckNow });

            var lnkProject = new LinkLabel { Text = "GitHub", Location = new Point(16, 496), AutoSize = true };
            lnkProject.LinkClicked += delegate { try { Process.Start("https://github.com/" + AppInfo.GitHubRepo); } catch { } };
            var btnOk = new Button { Text = L10n.T("OK", "確定"), Location = new Point(178, 490), Size = new Size(78, 28) };
            btnOk.Click += delegate { if (ApplySettings()) Hide(); };
            var btnApply = new Button { Text = L10n.T("Apply", "套用"), Location = new Point(262, 490), Size = new Size(78, 28) };
            btnApply.Click += delegate { ApplySettings(); };
            var btnCancel = new Button { Text = L10n.T("Cancel", "取消"), Location = new Point(346, 490), Size = new Size(78, 28) };
            btnCancel.Click += delegate { Hide(); };
            CancelButton = btnCancel;

            Controls.AddRange(new Control[] { chkEnable, grpSettings, grpUpdate, grpStatus, lnkProject, btnOk, btnApply, btnCancel });
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            };

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(440, 532);
            ResumeLayout(false);
            PerformLayout();
        }

        private void MoveTarget(int delta)
        {
            int i = lstTargets.SelectedIndex;
            int j = i + delta;
            if (i < 0 || j < 0 || j >= lstTargets.Items.Count) return;
            object item = lstTargets.Items[i];
            lstTargets.Items.RemoveAt(i);
            lstTargets.Items.Insert(j, item);
            lstTargets.SelectedIndex = j;
        }

        private void OnSettings(object sender, EventArgs e)
        {
            LoadConfigFromService(true);
            Show();
            WindowState = FormWindowState.Normal;
            ShowInTaskbar = true;
            Activate();
            PollStatus();
        }

        /// <summary>Fetches settings from the service and (optionally) fills the settings controls.</summary>
        private bool LoadConfigFromService(bool fillControls)
        {
            Config config = null;
            try
            {
                PipeResponse response = ControlClient.Send("getconfig", ServiceTimeoutMs);
                if (response.Ok) config = response.Config;
            }
            catch { }

            if (config == null)
            {
                SetSettingsAvailable(false);
                return false;
            }

            serviceConfig = config;
            if (fillControls) FillControls(config);
            SetSettingsAvailable(true);
            return true;
        }

        private void FillControls(Config config)
        {
            chkEnable.Checked = config.IsEnabled;
            nudInterval.Value = Clamp(config.CheckIntervalSeconds, nudInterval);
            chkUseMaxRetries.Checked = config.UseMaxRetries;
            nudMaxRetries.Value = Clamp(config.MaxRetries, nudMaxRetries);
            nudMaxRetries.Enabled = config.UseMaxRetries;
            nudUpdateDays.Value = Clamp(config.UpdateCheckDays, nudUpdateDays);
            lstTargets.Items.Clear();
            foreach (string t in config.PingTargets) lstTargets.Items.Add(t);
            grpSettings.Enabled = config.IsEnabled;
        }

        private static decimal Clamp(int value, NumericUpDown nud)
        {
            return Math.Max(nud.Minimum, Math.Min(nud.Maximum, value));
        }

        private bool ApplySettings()
        {
            var config = new Config();
            config.IsEnabled = chkEnable.Checked;
            config.CheckIntervalSeconds = (int)nudInterval.Value;
            config.UseMaxRetries = chkUseMaxRetries.Checked;
            config.MaxRetries = (int)nudMaxRetries.Value;
            config.UpdateCheckDays = (int)nudUpdateDays.Value;
            config.PingTargets = new List<string>();
            foreach (object item in lstTargets.Items) config.PingTargets.Add(item.ToString());

            var request = new PipeRequest();
            request.Command = "setconfig";
            request.Config = config;
            try
            {
                PipeResponse response = ControlClient.Send(request, ServiceTimeoutMs);
                if (!response.Ok)
                {
                    MessageBox.Show(this, L10n.T("Settings were not saved:\n", "設定未儲存：\n") + response.Error, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
                serviceConfig = response.Config;
                ApplyStatus(response.Status);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, L10n.T("Could not reach the KickFox service:\n", "無法連線到 KickFox 背景服務：\n") + ex.Message, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private void OnExit(object sender, EventArgs e)
        {
            trayIcon.Visible = false;
            trayIcon.Dispose();
            Application.Exit();
        }

        private void RunOnUI(Action action)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) BeginInvoke(action);
                else action();
            }
            catch (InvalidOperationException) { }
        }

        private static void TrayLog(string message)
        {
            FileLog.Append(Paths.UserLog, message);
        }
        // ───────────────────────── Auto-update ─────────────────────────

        private class ReleaseInfo
        {
            public string Tag;
            public string ZipUrl;
            public string SigUrl;
        }

        private const string UserKeyPath = @"Software\KickFox";

        private static DateTime GetLastUpdateCheck()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(UserKeyPath))
                {
                    DateTime t;
                    if (key != null && DateTime.TryParse(key.GetValue("LastUpdateCheck") as string, out t)) return t;
                }
            }
            catch { }
            return DateTime.MinValue;
        }

        private static void SetLastUpdateCheck(DateTime value)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UserKeyPath)) key.SetValue("LastUpdateCheck", value.ToString("o"));
            }
            catch { }
        }

        internal static Version ParseVersion(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return null;
            string s = tag.Trim().TrimStart('v', 'V');
            int cut = s.IndexOfAny(new[] { '-', '+' });
            if (cut >= 0) s = s.Substring(0, cut);
            Version v;
            if (!Version.TryParse(s, out v)) return null;
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0)); // treat "1.1" as "1.1.0"
        }

        private static WebClient CreateWebClient()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var client = new WebClient();
            client.Encoding = System.Text.Encoding.UTF8;
            client.Headers.Add("User-Agent", "KickFox-Updater/" + AppInfo.Version);
            return client;
        }

        private static ReleaseInfo FetchLatestRelease()
        {
            string json;
            using (WebClient client = CreateWebClient())
            {
                client.Headers.Add("Accept", "application/vnd.github+json");
                json = client.DownloadString("https://api.github.com/repos/" + AppInfo.GitHubRepo + "/releases/latest");
            }

            var release = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            if (release == null || !release.ContainsKey("tag_name")) throw new InvalidDataException("Unexpected response from GitHub.");

            var info = new ReleaseInfo();
            info.Tag = Convert.ToString(release["tag_name"]);
            object assets;
            if (release.TryGetValue("assets", out assets) && assets is object[])
            {
                foreach (object item in (object[])assets)
                {
                    var asset = item as Dictionary<string, object>;
                    if (asset == null || !asset.ContainsKey("name") || !asset.ContainsKey("browser_download_url")) continue;
                    string name = Convert.ToString(asset["name"]);
                    string url = Convert.ToString(asset["browser_download_url"]);
                    // Exact asset names only — never "the first .zip we happen to see".
                    if (name.Equals(AppInfo.UpdateAssetName, StringComparison.OrdinalIgnoreCase)) info.ZipUrl = url;
                    else if (name.Equals(AppInfo.SignatureAssetName, StringComparison.OrdinalIgnoreCase)) info.SigUrl = url;
                }
            }
            return info;
        }

        private void CheckForUpdates(bool manual)
        {
            if (!manual)
            {
                int days = serviceConfig != null ? serviceConfig.UpdateCheckDays : 1;
                if (days > 0 && (DateTime.Now - GetLastUpdateCheck()).TotalDays < days) return;
            }

            if (manual)
            {
                btnCheckUpdate.Text = L10n.T("Checking...", "檢查中...");
                btnCheckUpdate.Enabled = false;
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                ReleaseInfo info = null;
                Exception error = null;
                try { info = FetchLatestRelease(); }
                catch (Exception ex) { error = ex; }
                RunOnUI(delegate { OnUpdateCheckCompleted(manual, info, error); });
            });
        }

        private void OnUpdateCheckCompleted(bool manual, ReleaseInfo info, Exception error)
        {
            btnCheckUpdate.Text = L10n.T("Check now", "立即檢查");
            btnCheckUpdate.Enabled = true;

            if (error != null)
            {
                TrayLog("Update check failed: " + error.Message);
                if (manual) MessageBox.Show(this, L10n.T("Failed to check for updates:\n", "檢查更新失敗：\n") + error.Message, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            SetLastUpdateCheck(DateTime.Now);

            Version latest = ParseVersion(info.Tag);
            Version current = ParseVersion(AppInfo.Version);
            if (latest == null || current == null || latest <= current)
            {
                if (manual) MessageBox.Show(this, string.Format(L10n.T("You are using the latest version of KickFox ({0}).", "目前已是最新版本（{0}）。"), CURRENT_VERSION), "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (info.ZipUrl == null || info.SigUrl == null)
            {
                TrayLog(string.Format("Release {0} is missing {1} or {2}; skipping auto-update.", info.Tag, AppInfo.UpdateAssetName, AppInfo.SignatureAssetName));
                if (manual) MessageBox.Show(this, string.Format(L10n.T("KickFox {0} is available, but it can't be installed automatically.\n\nPlease download the installer from:\nhttps://github.com/{1}/releases/latest", "KickFox {0} 已推出，但無法自動安裝。\n\n請到以下網址下載安裝程式：\nhttps://github.com/{1}/releases/latest"), info.Tag, AppInfo.GitHubRepo), "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            PromptUpdate(info);
        }

        private void PromptUpdate(ReleaseInfo info)
        {
            DialogResult result = MessageBox.Show(
                string.Format(L10n.T("KickFox {0} is available (you have {1}).\n\nDownload and install it now?", "KickFox {0} 已推出（目前版本 {1}）。\n\n要現在下載並安裝嗎？"), info.Tag, CURRENT_VERSION),
                "KickFox", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (result != DialogResult.Yes) return;

            btnCheckUpdate.Text = L10n.T("Downloading...", "下載中...");
            btnCheckUpdate.Enabled = false;

            ThreadPool.QueueUserWorkItem(delegate
            {
                string dir = Path.Combine(Path.GetTempPath(), "KickFoxDownload");
                string zipPath = Path.Combine(dir, AppInfo.UpdateAssetName);
                string sigPath = Path.Combine(dir, AppInfo.SignatureAssetName);
                string error = null;
                try
                {
                    Directory.CreateDirectory(dir);
                    using (WebClient client = CreateWebClient()) client.DownloadFile(info.ZipUrl, zipPath);
                    using (WebClient client = CreateWebClient()) client.DownloadFile(info.SigUrl, sigPath);

                    string reason;
                    if (!UpdateVerifier.Verify(zipPath, sigPath, out reason))
                    {
                        error = L10n.T("The downloaded update failed signature verification and was discarded.\n\n", "下載的更新未通過簽章驗證，已刪除。\n\n") + reason;
                        try { File.Delete(zipPath); File.Delete(sigPath); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    error = L10n.T("Download failed: ", "下載失敗：") + ex.Message;
                }
                RunOnUI(delegate { OnUpdateDownloaded(info, zipPath, sigPath, error); });
            });
        }

        private void OnUpdateDownloaded(ReleaseInfo info, string zipPath, string sigPath, string error)
        {
            btnCheckUpdate.Text = L10n.T("Check now", "立即檢查");
            btnCheckUpdate.Enabled = true;

            if (error != null)
            {
                TrayLog(error.Replace("\n", " "));
                MessageBox.Show(error, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string updaterPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Updater.exe");
            if (!File.Exists(updaterPath))
            {
                MessageBox.Show(L10n.T("Updater.exe not found. Please reinstall KickFox from GitHub.", "找不到 Updater.exe，請從 GitHub 重新安裝 KickFox。"), "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            Process updater;
            try
            {
                var psi = new ProcessStartInfo(updaterPath, string.Format("\"{0}\" \"{1}\"", zipPath, sigPath));
                psi.UseShellExecute = true;
                psi.Verb = "runas"; // installing into Program Files needs one UAC confirmation
                updater = Process.Start(psi);
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223) // 1223 = user cancelled the UAC prompt
                    MessageBox.Show(L10n.T("Could not start the updater: ", "無法啟動更新程式：") + ex.Message, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            TrayLog("Signature verified. Handing over to Updater.exe for " + info.Tag);
            if (updater != null) SpawnRelauncher(updater.Id);
            OnExit(null, null); // release KickFox.exe so the updater can replace it
        }

        /// <summary>Restarts the tray (unelevated, as this user) once the elevated updater has finished.</summary>
        private static void SpawnRelauncher(int updaterPid)
        {
            try
            {
                string exe = Application.ExecutablePath.Replace("'", "''");
                string command = string.Format(
                    "$p = {0}; while (Get-Process -Id $p -ErrorAction SilentlyContinue) {{ Start-Sleep -Seconds 1 }}; Start-Process -FilePath '{1}' -ArgumentList '--tray'",
                    updaterPid, exe);
                var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + command + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                TrayLog("Could not schedule tray restart: " + ex.Message);
            }
        }
    }
}