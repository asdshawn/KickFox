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
    /// KickFox.exe — the unprivileged half of KickFox: tray icon, pure status &amp; telemetry dashboard,
    /// settings dialog, and update client. All monitoring and self-healing run inside KickFoxService.exe.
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
            catch (Win32Exception) { }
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
        private ToolStripMenuItem menuPauseResume;
        private System.Windows.Forms.Timer statusTimer;
        private System.Windows.Forms.Timer animTimer;
        private int statusPollBusy;
        private int telemetryPollBusy;
        private int telemetryTickCount;
        private Config serviceConfig;
        private StatusSnapshot lastStatus;
        private MonitorState lastObservedState = MonitorState.Starting;
        private DateTime lastBalloonUtc = DateTime.MinValue;
        private bool updateCheckScheduled;
        private int selectedRangeHours = 24;
        private SettingsDialog activeSettingsDialog;

        private Icon iconNormal, iconKickA, iconKickB, iconFatal, iconPaused;
        private bool isAnimFrameA = true;
        private string currentTrayMode = "";

        // Dashboard controls
        private Label lblStateBadge;
        private Button btnCheckNow, btnPauseToggle, btnSettings;
        private TopologyBarControl topologyBar;
        private MetricCardControl cardUptime, cardWifi, cardExternal, cardEvents;
        private Label lblChartTitle, lblEventsTitle;
        private Button btn1h, btn6h, btn24h, btn7d;
        private TelemetryChartControl chart;
        private DoubleBufferedListView lvEvents;
        private LinkLabel lnkLog, lnkProject;
        private Label lblVersion;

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
            statusTimer.Tick += delegate
            {
                PollStatus();
                if (Visible && WindowState != FormWindowState.Minimized)
                {
                    telemetryTickCount++;
                    if (telemetryTickCount >= 4) // ~6s refresh only while dashboard window is visible
                    {
                        telemetryTickCount = 0;
                        PollTelemetry();
                    }
                }
            };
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
                ShowDashboard();
            }
            PollStatus();
        }

        // ───────────────────────── Icons ─────────────────────────

        private void LoadIcons()
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            Size size = SystemInformation.SmallIconSize;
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
                    return Icon.FromHandle(gray.GetHicon());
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
            var dashItem = new ToolStripMenuItem(L10n.T("Status & Data Dashboard", "狀態與數據儀表板"), null, delegate { ShowDashboard(); });
            dashItem.Font = new Font(dashItem.Font, FontStyle.Bold);
            menu.Items.Add(dashItem);
            menu.Items.Add(new ToolStripMenuItem(L10n.T("Check connection now", "立即檢查連線"), null, delegate { SendCheckNow(); }));
            menuPauseResume = new ToolStripMenuItem(L10n.T("Pause monitoring (1h)", "暫停監控 1 小時"), null, delegate { TogglePause1h(); });
            menu.Items.Add(menuPauseResume);
            menu.Items.Add(new ToolStripMenuItem(L10n.T("Reconnect Wi-Fi now", "手動重啟 Wi-Fi"), null, delegate { ConfirmManualHeal(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(L10n.T("Settings...", "設定..."), null, delegate { OpenSettingsDialog(); }));
            menu.Items.Add(new ToolStripMenuItem(L10n.T("Open raw log file", "查看原始紀錄檔"), null, delegate { OpenMonitorLog(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(L10n.T("Exit tray icon (monitoring keeps running)", "結束圖示（監控仍在背景執行）"), null, OnExit));

            trayIcon = new NotifyIcon();
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += delegate { ShowDashboard(); };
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
                    if (showEvent.WaitOne() && IsHandleCreated) BeginInvoke(new Action(ShowDashboard));
                }
                catch { Thread.Sleep(1000); }
            }
        }

        // ───────────────────────── Dashboard UI ─────────────────────────

        private void InitializeUI()
        {
            SuspendLayout();
            Font = SystemFonts.MessageBoxFont;
            Text = L10n.T("KickFox Network Monitor ", "KickFox 網路狀態儀表板 ") + CURRENT_VERSION;
            BackColor = Color.FromArgb(248, 250, 252);
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimumSize = new Size(760, 540);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // Header controls
            var lblTitle = new Label
            {
                Text = "KickFox",
                Font = new Font(Font.FontFamily, 14f, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                Location = new Point(16, 12),
                AutoSize = true
            };
            lblStateBadge = new Label
            {
                Text = L10n.T("Connecting...", "連線服務中..."),
                Font = new Font(Font.FontFamily, 8.5f, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(148, 163, 184),
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(116, 15),
                Size = new Size(165, 24)
            };

            btnCheckNow = MakeHeaderButton(L10n.T("Check now", "立即檢查"), 92);
            btnCheckNow.Click += delegate { SendCheckNow(); };
            btnPauseToggle = MakeHeaderButton(L10n.T("Pause 1h", "暫停 1 小時"), 98);
            btnPauseToggle.Click += delegate { TogglePause1h(); };
            btnSettings = MakeHeaderButton(L10n.T("Settings...", "設定..."), 82);
            btnSettings.Click += delegate { OpenSettingsDialog(); };

            // Topology strip
            topologyBar = new TopologyBarControl();

            // 4 KPI Cards
            cardUptime = new MetricCardControl();
            cardWifi = new MetricCardControl();
            cardExternal = new MetricCardControl();
            cardEvents = new MetricCardControl();
            cardUptime.SetData(L10n.T("7-Day Uptime", "近 7 天可用率"), "--", L10n.T("Samples: 0", "樣本數：0"), Color.FromArgb(22, 163, 74));
            cardWifi.SetData(L10n.T("Wi-Fi / Gateway", "Wi-Fi / 閘道延遲"), "--", "--", Color.FromArgb(139, 92, 246));
            cardExternal.SetData(L10n.T("External / Loss", "外網延遲 / 掉包"), "--", "--", Color.FromArgb(37, 99, 235));
            cardEvents.SetData(L10n.T("Outages / Heals", "異常歸因 / 自癒"), "--", "--", Color.FromArgb(217, 119, 6));

            // Chart section
            lblChartTitle = new Label
            {
                Text = L10n.T("Latency & Signal Trend  (Blue: External ms  |  Green: Router ms  |  Purple: RSSI dBm)", "延遲與訊號趨勢（藍：外網 ms ｜ 綠：路由器 ms ｜ 紫虛線：訊號 dBm）"),
                Font = new Font(Font.FontFamily, 8.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(51, 65, 85),
                AutoSize = true
            };
            btn1h = MakeRangeButton("1h", 1);
            btn6h = MakeRangeButton("6h", 6);
            btn24h = MakeRangeButton("24h", 24);
            btn7d = MakeRangeButton("7d", 168);
            chart = new TelemetryChartControl();

            // Event timeline
            lblEventsTitle = new Label
            {
                Text = L10n.T("Diagnostic & Self-Healing Timeline", "診斷與自動修復時間軸"),
                Font = new Font(Font.FontFamily, 8.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(51, 65, 85),
                AutoSize = true
            };
            lvEvents = new DoubleBufferedListView
            {
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            lvEvents.Columns.Add(L10n.T("Time", "時間"), 118);
            lvEvents.Columns.Add(L10n.T("Type", "類型"), 102);
            lvEvents.Columns.Add(L10n.T("Wi-Fi", "Wi-Fi 狀態"), 138);
            lvEvents.Columns.Add(L10n.T("Details", "診斷與處置結果"), 420);

            // Footer
            lnkLog = new LinkLabel { Text = L10n.T("Open raw log (monitor_log.txt)", "開啟原始紀錄檔 (monitor_log.txt)"), AutoSize = true };
            lnkLog.LinkClicked += delegate { OpenMonitorLog(); };
            lnkProject = new LinkLabel { Text = "GitHub", AutoSize = true };
            lnkProject.LinkClicked += delegate { try { Process.Start("https://github.com/" + AppInfo.GitHubRepo); } catch { } };
            lblVersion = new Label { Text = "KickFox " + CURRENT_VERSION, ForeColor = Color.FromArgb(100, 116, 139), AutoSize = true };

            Controls.AddRange(new Control[]
            {
                lblTitle, lblStateBadge, btnCheckNow, btnPauseToggle, btnSettings,
                topologyBar,
                cardUptime, cardWifi, cardExternal, cardEvents,
                lblChartTitle, btn1h, btn6h, btn24h, btn7d, chart,
                lblEventsTitle, lvEvents,
                lnkLog, lnkProject, lblVersion
            });

            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            };

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(840, 610);
            ResumeLayout(false);
            PerformLayout();

            UpdateRangeButtons();
            LayoutDashboard();
        }

        private Button MakeHeaderButton(string text, int width)
        {
            return new Button
            {
                Text = text,
                Size = new Size(width, 28),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
        }

        private Button MakeRangeButton(string text, int hours)
        {
            var btn = new Button
            {
                Text = text,
                Size = new Size(44, 24),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.Click += delegate
            {
                selectedRangeHours = hours;
                UpdateRangeButtons();
                PollTelemetry();
            };
            return btn;
        }

        private void UpdateRangeButtons()
        {
            Button[] all = { btn1h, btn6h, btn24h, btn7d };
            int[] hours = { 1, 6, 24, 168 };
            for (int i = 0; i < all.Length; i++)
            {
                bool active = selectedRangeHours == hours[i];
                all[i].BackColor = active ? Color.FromArgb(37, 99, 235) : Color.White;
                all[i].ForeColor = active ? Color.White : Color.FromArgb(51, 65, 85);
                all[i].FlatAppearance.BorderColor = active ? Color.FromArgb(37, 99, 235) : Color.FromArgb(203, 213, 225);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutDashboard();
        }

        private void LayoutDashboard()
        {
            if (topologyBar == null || chart == null || lvEvents == null) return;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w < 300 || h < 300) return;

            int pad = 16;
            int contentW = w - pad * 2;

            // Header buttons anchored right
            btnSettings.Location = new Point(w - pad - btnSettings.Width, 13);
            btnPauseToggle.Location = new Point(btnSettings.Left - 8 - btnPauseToggle.Width, 13);
            btnCheckNow.Location = new Point(btnPauseToggle.Left - 8 - btnCheckNow.Width, 13);

            // Topology bar
            int topoY = 50;
            int topoH = 74;
            topologyBar.SetBounds(pad, topoY, contentW, topoH);

            // 4 KPI Cards
            int cardY = topoY + topoH + 12;
            int cardH = 74;
            int gap = 10;
            int cardW = (contentW - gap * 3) / 4;
            cardUptime.SetBounds(pad, cardY, cardW, cardH);
            cardWifi.SetBounds(pad + (cardW + gap), cardY, cardW, cardH);
            cardExternal.SetBounds(pad + (cardW + gap) * 2, cardY, cardW, cardH);
            cardEvents.SetBounds(pad + (cardW + gap) * 3, cardY, contentW - (cardW + gap) * 3, cardH);

            // Footer
            int footerH = 28;
            int footerY = h - footerH;
            lnkLog.Location = new Point(pad, footerY + 6);
            lnkProject.Location = new Point(lnkLog.Right + 16, footerY + 6);
            lblVersion.Location = new Point(w - pad - lblVersion.Width, footerY + 6);

            // Chart + Events split dynamically
            int midTop = cardY + cardH + 14;
            int midAvail = Math.Max(220, footerY - midTop - 8);
            int chartH = Math.Max(130, (int)(midAvail * 0.56) - 26);
            lblChartTitle.Location = new Point(pad, midTop + 4);
            btn7d.Location = new Point(w - pad - btn7d.Width, midTop);
            btn24h.Location = new Point(btn7d.Left - 4 - btn24h.Width, midTop);
            btn6h.Location = new Point(btn24h.Left - 4 - btn6h.Width, midTop);
            btn1h.Location = new Point(btn6h.Left - 4 - btn1h.Width, midTop);
            chart.SetBounds(pad, midTop + 28, contentW, chartH);

            int evLabelY = chart.Bottom + 10;
            lblEventsTitle.Location = new Point(pad, evLabelY);
            int evY = evLabelY + 20;
            int evH = Math.Max(80, footerY - evY - 6);
            lvEvents.SetBounds(pad, evY, contentW, evH);

            if (lvEvents.Columns.Count >= 4)
            {
                int fixedW = lvEvents.Columns[0].Width + lvEvents.Columns[1].Width + lvEvents.Columns[2].Width + 24;
                lvEvents.Columns[3].Width = Math.Max(180, lvEvents.Width - fixedW);
            }
        }

        private void ShowDashboard()
        {
            LoadConfigFromService();
            Show();
            WindowState = FormWindowState.Normal;
            ShowInTaskbar = true;
            Activate();
            PollStatus();
            PollTelemetry();
        }

        // ───────────────────────── IPC & polling ─────────────────────────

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

        private void PollTelemetry()
        {
            if (Interlocked.CompareExchange(ref telemetryPollBusy, 1, 0) != 0) return;
            int hours = selectedRangeHours;
            ThreadPool.QueueUserWorkItem(delegate
            {
                PipeResponse response = null;
                try
                {
                    long since = TelemetryStore.ToUnixSeconds(DateTime.UtcNow) - (hours * 3600L);
                    var req = new PipeRequest();
                    req.Command = "gettelemetry";
                    req.SinceUnix = since;
                    req.MaxPoints = 360;
                    response = ControlClient.Send(req, 3000);
                }
                catch { }
                RunOnUI(delegate
                {
                    Interlocked.Exchange(ref telemetryPollBusy, 0);
                    if (response != null && response.Ok && response.Telemetry != null)
                    {
                        ApplyTelemetry(response.Telemetry, hours);
                    }
                });
            });
        }

        private void ApplyStatus(StatusSnapshot s)
        {
            lastStatus = s;
            topologyBar.SetStatus(s);

            if (s == null)
            {
                lblStateBadge.Text = L10n.T("Service Stopped", "背景服務未執行");
                lblStateBadge.BackColor = Color.FromArgb(148, 163, 184);
                SetTrayState("Paused", L10n.T("KickFox: Background service is not running", "KickFox：背景服務未執行"));
                btnCheckNow.Enabled = false;
                btnPauseToggle.Enabled = false;
                btnSettings.Enabled = false;
                return;
            }

            btnCheckNow.Enabled = true;
            btnPauseToggle.Enabled = true;
            btnSettings.Enabled = true;

            if (!updateCheckScheduled)
            {
                updateCheckScheduled = true;
                LoadConfigFromService();
                CheckForUpdates(false);
            }

            MonitorState ms = s.GetState();
            bool isTempPaused = ms == MonitorState.PausedTemp;
            btnPauseToggle.Text = isTempPaused ? L10n.T("Resume", "恢復監控") : L10n.T("Pause 1h", "暫停 1 小時");
            menuPauseResume.Text = isTempPaused ? L10n.T("Resume monitoring", "恢復監控") : L10n.T("Pause monitoring (1h)", "暫停監控 1 小時");

            DateTime? sleepUntil = StatusSnapshot.ParseTime(s.SleepUntil);
            string sleepText = sleepUntil.HasValue ? sleepUntil.Value.ToString("HH:mm") : "--:--";
            DateTime? pausedUntil = StatusSnapshot.ParseTime(s.PausedUntil);
            string pauseText = pausedUntil.HasValue ? pausedUntil.Value.ToString("HH:mm") : "--:--";

            string trayMode, tooltip, badge;
            Color badgeColor;

            switch (ms)
            {
                case MonitorState.Online:
                    trayMode = "Normal"; badgeColor = Color.FromArgb(22, 163, 74);
                    badge = string.Format(L10n.T("Online ({0} ms)", "連線正常（{0} ms）"), s.PingMs);
                    tooltip = string.Format(L10n.T("KickFox: Online (ping {0} ms)", "KickFox：連線正常（Ping {0} ms）"), s.PingMs);
                    break;
                case MonitorState.Degraded:
                    trayMode = "Normal"; badgeColor = Color.FromArgb(217, 119, 6);
                    badge = string.Format(L10n.T("Degraded ({0}% loss)", "連線不穩（掉包 {0}%）"), s.LossPct);
                    tooltip = string.Format(L10n.T("KickFox: High packet loss ({0}%)", "KickFox：掉包偏高（{0}%）"), s.LossPct);
                    break;
                case MonitorState.Kicking:
                    trayMode = "Kick"; badgeColor = Color.FromArgb(217, 119, 6);
                    badge = L10n.T("Self-Healing...", "自動修復中...");
                    tooltip = L10n.T("KickFox: Connection lost, self-healing Wi-Fi...", "KickFox：偵測到斷線，正在自動修復 Wi-Fi...");
                    break;
                case MonitorState.CaptivePortal:
                    trayMode = "Normal"; badgeColor = Color.FromArgb(2, 132, 199);
                    badge = L10n.T("Login Required", "等待網頁登入");
                    tooltip = L10n.T("KickFox: Captive portal detected - please sign in", "KickFox：偵測到公共 Wi-Fi 登入驗證頁");
                    break;
                case MonitorState.UpstreamWifi:
                    trayMode = "Fatal"; badgeColor = Color.FromArgb(234, 88, 12);
                    badge = L10n.T("ISP Outage (Wi-Fi OK)", "外網中斷（Wi-Fi 正常）");
                    tooltip = L10n.T("KickFox: Wi-Fi OK but internet down - check modem/ISP", "KickFox：Wi-Fi 正常但外網中斷，請檢查數據機/ISP");
                    break;
                case MonitorState.UpstreamWired:
                    trayMode = "Fatal"; badgeColor = Color.FromArgb(234, 88, 12);
                    badge = L10n.T("ISP Outage (Wired)", "有線外網中斷");
                    tooltip = L10n.T("KickFox: Internet down on wired connection", "KickFox：有線網路外網中斷，未重啟 Wi-Fi");
                    break;
                case MonitorState.Sleeping:
                    trayMode = "Fatal"; badgeColor = Color.FromArgb(220, 38, 38);
                    badge = string.Format(L10n.T("Retry paused ({0})", "已達上限（{0} 再試）"), sleepText);
                    tooltip = string.Format(L10n.T("KickFox: Restarts failed (retry {0})", "KickFox：重啟失敗，暫停至 {0}"), sleepText);
                    break;
                case MonitorState.PausedTemp:
                    trayMode = "Paused"; badgeColor = Color.FromArgb(100, 116, 139);
                    badge = string.Format(L10n.T("Paused until {0}", "暫停至 {0}"), pauseText);
                    tooltip = string.Format(L10n.T("KickFox: Paused until {0}", "KickFox：暫停監控至 {0}"), pauseText);
                    break;
                case MonitorState.Disabled:
                    trayMode = "Paused"; badgeColor = Color.FromArgb(100, 116, 139);
                    badge = L10n.T("Monitoring Paused", "監控已停用");
                    tooltip = L10n.T("KickFox: Monitoring paused", "KickFox：監控已暫停");
                    break;
                case MonitorState.ResumeGrace:
                    trayMode = "Normal"; badgeColor = Color.FromArgb(14, 165, 233);
                    badge = L10n.T("Waking up...", "喚醒等待重連...");
                    tooltip = L10n.T("KickFox: Waiting for Wi-Fi after wake-up...", "KickFox：系統剛喚醒，等待 Wi-Fi 重新連線...");
                    break;
                default:
                    trayMode = "Normal"; badgeColor = Color.FromArgb(14, 165, 233);
                    badge = L10n.T("Checking...", "檢查中...");
                    tooltip = L10n.T("KickFox: Checking connection...", "KickFox：正在檢查連線...");
                    break;
            }

            lblStateBadge.Text = badge;
            lblStateBadge.BackColor = badgeColor;
            SetTrayState(trayMode, tooltip);

            // Live KPI cards (complemented by 7-day summary when telemetry arrives)
            string wifiMain = s.Band == "Ethernet"
                ? L10n.T("Ethernet", "有線網路")
                : (s.RssiDbm < 0 ? string.Format("{0} dBm", s.RssiDbm) : "--");
            string wifiSub = s.GatewayPingMs >= 0
                ? string.Format(L10n.T("Router {0} ms · {1}", "閘道 {0} ms · {1}"), s.GatewayPingMs, string.IsNullOrEmpty(s.Ssid) ? s.Band : s.Ssid)
                : L10n.T("Router unreachable", "閘道器無回應");
            cardWifi.SetData(L10n.T("Wi-Fi / Gateway", "Wi-Fi / 閘道延遲"), wifiMain, wifiSub,
                (s.RssiDbm < 0 && s.RssiDbm <= -72) ? Color.FromArgb(217, 119, 6) : Color.FromArgb(139, 92, 246));

            string extMain = s.ExternalPingMs >= 0 ? string.Format("{0} ms", s.ExternalPingMs) : L10n.T("Down", "中斷");
            string extSub = string.Format(L10n.T("Loss {0}% · Jitter {1} ms · DNS {2}", "掉包 {0}% · 抖動 {1} ms · DNS {2}"),
                s.LossPct, s.JitterMs, s.DnsHealthy && s.DnsMs >= 0 ? s.DnsMs + "ms" : "--");
            cardExternal.SetData(L10n.T("External / Loss", "外網延遲 / 掉包"), extMain, extSub,
                s.ExternalPingMs < 0 ? Color.FromArgb(220, 38, 38) : (s.LossPct >= 20 ? Color.FromArgb(217, 119, 6) : Color.FromArgb(37, 99, 235)));

            MaybeNotifyTransition(ms, s);
            lastObservedState = ms;
        }

        private void ApplyTelemetry(TelemetryPayload payload, int rangeHours)
        {
            long endUnix = payload.ServerUnix > 0 ? payload.ServerUnix : TelemetryStore.ToUnixSeconds(DateTime.UtcNow);
            long startUnix = endUnix - rangeHours * 3600L;
            chart.SetData(payload.Samples, payload.Events, startUnix, endUnix);

            TelemetrySummary sum = payload.Summary ?? new TelemetrySummary();
            Color upColor = sum.UptimePct >= 99.0 ? Color.FromArgb(22, 163, 74) : (sum.UptimePct >= 95.0 ? Color.FromArgb(217, 119, 6) : Color.FromArgb(220, 38, 38));
            cardUptime.SetData(
                L10n.T("7-Day Uptime", "近 7 天可用率"),
                string.Format("{0:0.0}%", sum.UptimePct),
                string.Format(L10n.T("P95 {0} ms · {1} samples", "P95 {0} ms · {1} 筆樣本"), sum.P95ExtMs, sum.SampleCount),
                upColor);

            cardEvents.SetData(
                L10n.T("Heals / Outages", "自動修復 / 異常"),
                string.Format(L10n.T("{0} Heals", "修復 {0} 次"), sum.TotalHeals),
                string.Format(L10n.T("Wi-Fi: {0} · ISP: {1}", "Wi-Fi 斷線 {0} · ISP 斷線 {1}"), sum.WifiOutages, sum.IspOutages),
                sum.WifiOutages > 0 ? Color.FromArgb(220, 38, 38) : Color.FromArgb(217, 119, 6));

            // Rebuild event timeline (newest first)
            lvEvents.BeginUpdate();
            lvEvents.Items.Clear();
            List<TelemetryEvent> evs = payload.Events ?? new List<TelemetryEvent>();
            for (int i = evs.Count - 1; i >= 0; i--)
            {
                TelemetryEvent ev = evs[i];
                DateTime local = TelemetryStore.FromUnixSeconds(ev.T).ToLocalTime();
                string wifiCol = !string.IsNullOrEmpty(ev.Ssid)
                    ? (ev.Rssi < 0 ? string.Format("{0} ({1} dBm)", ev.Ssid, ev.Rssi) : ev.Ssid)
                    : "--";
                var item = new ListViewItem(local.ToString("MM/dd HH:mm:ss"));
                item.SubItems.Add(FormatEventKind(ev.Kind));
                item.SubItems.Add(wifiCol);
                item.SubItems.Add(L10n.T(ev.MsgEn, ev.MsgZh));
                if (ev.Level >= 3) item.ForeColor = Color.FromArgb(185, 28, 28);
                else if (ev.Level == 2) item.ForeColor = Color.FromArgb(180, 83, 9);
                else if (ev.Kind == "Recovered") item.ForeColor = Color.FromArgb(21, 128, 61);
                else if (ev.Kind == "CaptivePortal" || ev.Kind == "HealL1") item.ForeColor = Color.FromArgb(3, 105, 161);
                lvEvents.Items.Add(item);
            }
            lvEvents.EndUpdate();
        }

        private static string FormatEventKind(string kind)
        {
            switch (kind)
            {
                case "HealL1": return L10n.T("L1 DNS Heal", "L1 DNS 自癒");
                case "HealL2": return L10n.T("L2 Soft Reconn", "L2 軟重連");
                case "HealL3": return L10n.T("L3 Hard Reset", "L3 硬重啟");
                case "WifiOutage": return L10n.T("Wi-Fi Outage", "Wi-Fi 斷線");
                case "IspOutage": return L10n.T("ISP Outage", "ISP 斷線");
                case "CaptivePortal": return L10n.T("Captive Portal", "登入驗證頁");
                case "GuardSuppressed": return L10n.T("Guard Active", "保護抑制");
                case "Recovered": return L10n.T("Recovered", "已恢復");
                case "MaxRetriesSleep": return L10n.T("Retry Sleep", "上限休眠");
                case "ManualPause": return L10n.T("Paused", "手動暫停");
                case "ServiceStart": return L10n.T("Started", "服務啟動");
                default: return kind;
            }
        }

        private void MaybeNotifyTransition(MonitorState current, StatusSnapshot s)
        {
            if (current == lastObservedState) return;
            if (serviceConfig != null && !serviceConfig.NotifyOnEvents) return;
            if ((DateTime.UtcNow - lastBalloonUtc).TotalSeconds < 15) return;

            string title = "KickFox";
            string body = null;
            ToolTipIcon icon = ToolTipIcon.Info;

            if (current == MonitorState.Kicking)
            {
                body = L10n.T("Wi-Fi link dropped. Attempting automatic recovery...", "偵測到 Wi-Fi 斷線，正在執行自動修復...");
                icon = ToolTipIcon.Warning;
            }
            else if (current == MonitorState.UpstreamWifi)
            {
                body = L10n.T("Router is reachable, but internet is down (modem/ISP issue). Wi-Fi was not restarted.", "路由器正常但外網中斷（數據機/ISP 問題），未重啟 Wi-Fi。");
                icon = ToolTipIcon.Warning;
            }
            else if (current == MonitorState.CaptivePortal)
            {
                body = L10n.T("Captive portal login page detected. Please sign in via browser.", "偵測到公共 Wi-Fi 登入驗證頁，請開啟瀏覽器登入。");
            }
            else if (current == MonitorState.Online && (lastObservedState == MonitorState.Kicking || lastObservedState == MonitorState.UpstreamWifi || lastObservedState == MonitorState.Sleeping))
            {
                body = string.Format(L10n.T("Connection restored (ping {0} ms).", "網路連線已恢復（Ping {0} ms）。"), s.PingMs);
            }

            if (body != null)
            {
                lastBalloonUtc = DateTime.UtcNow;
                trayIcon.ShowBalloonTip(4000, title, body, icon);
            }
        }

        // ───────────────────────── Actions ─────────────────────────

        private void SendCheckNow()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { ControlClient.Send("checknow", ServiceTimeoutMs); } catch { }
                Thread.Sleep(400);
                RunOnUI(delegate { PollStatus(); if (Visible) PollTelemetry(); });
            });
        }

        private void TogglePause1h()
        {
            bool currentlyPaused = lastStatus != null && lastStatus.GetState() == MonitorState.PausedTemp;
            int minutes = currentlyPaused ? 0 : 60;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var req = new PipeRequest();
                    req.Command = "pause";
                    req.PauseMinutes = minutes;
                    ControlClient.Send(req, ServiceTimeoutMs);
                }
                catch { }
                RunOnUI(delegate { PollStatus(); if (Visible) PollTelemetry(); });
            });
        }

        private void ConfirmManualHeal()
        {
            DialogResult r = MessageBox.Show(
                L10n.T("Reconnect / restart the Wi-Fi adapter now?\n\nYour connection will briefly drop while KickFox recovers the adapter (no UAC needed).",
                       "確定要立即重啟 Wi-Fi 網卡嗎？\n\n執行期間會短暫斷線（由背景服務執行，免跳管理員確認）。"),
                "KickFox", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try { ControlClient.Send("healnow", ServiceTimeoutMs); } catch { }
                RunOnUI(delegate { PollStatus(); if (Visible) PollTelemetry(); });
            });
        }

        private void OpenMonitorLog()
        {
            try
            {
                if (File.Exists(Paths.MonitorLog)) Process.Start("notepad.exe", "\"" + Paths.MonitorLog + "\"");
                else MessageBox.Show(L10n.T("Log file does not exist yet:\n", "紀錄檔尚未建立：\n") + Paths.MonitorLog, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void OpenSettingsDialog()
        {
            LoadConfigFromService();
            using (var dlg = new SettingsDialog(serviceConfig))
            {
                activeSettingsDialog = dlg;
                dlg.CheckUpdateRequested += delegate { CheckForUpdates(true); };
                if (dlg.ShowDialog(Visible ? (IWin32Window)this : null) == DialogResult.OK && dlg.EditedConfig != null)
                {
                    ApplySettings(dlg.EditedConfig);
                }
                activeSettingsDialog = null;
            }
        }

        private bool LoadConfigFromService()
        {
            try
            {
                PipeResponse response = ControlClient.Send("getconfig", ServiceTimeoutMs);
                if (response.Ok && response.Config != null)
                {
                    serviceConfig = response.Config;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private bool ApplySettings(Config config)
        {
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
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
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
            if (manual && activeSettingsDialog != null) activeSettingsDialog.SetUpdateButtonState(true);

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
            if (activeSettingsDialog != null) activeSettingsDialog.SetUpdateButtonState(false);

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

            if (activeSettingsDialog != null) activeSettingsDialog.SetUpdateButtonState(true);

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
            if (activeSettingsDialog != null) activeSettingsDialog.SetUpdateButtonState(false);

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
                psi.Verb = "runas";
                updater = Process.Start(psi);
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223)
                    MessageBox.Show(L10n.T("Could not start the updater: ", "無法啟動更新程式：") + ex.Message, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            TrayLog("Signature verified. Handing over to Updater.exe for " + info.Tag);
            if (updater != null) SpawnRelauncher(updater.Id);
            OnExit(null, null);
        }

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
