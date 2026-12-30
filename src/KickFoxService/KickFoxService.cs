using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace KickFox
{
    /// <summary>
    /// KickFoxService.exe — the privileged half of KickFox.
    /// Runs as a Windows service (LocalSystem): performs multi-dimensional telemetry sensing,
    /// 3-stage escalating self-healing (zero powershell.exe), owns config/telemetry files,
    /// and answers the unprivileged dashboard/tray over a named pipe.
    /// Run with --console for local debugging.
    /// </summary>
    static class ServiceProgram
    {
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0].Equals("--console", StringComparison.OrdinalIgnoreCase))
            {
                var engine = new MonitorEngine(true);
                engine.Start();
                Console.WriteLine("KickFox engine {0} running in console mode. Press Enter to stop.", AppInfo.Version);
                Console.ReadLine();
                engine.Stop();
                return;
            }
            ServiceBase.Run(new KickFoxWindowsService());
        }
    }

    class KickFoxWindowsService : ServiceBase
    {
        private MonitorEngine engine;

        public KickFoxWindowsService()
        {
            ServiceName = Names.ServiceName;
            CanHandlePowerEvent = true;
            CanShutdown = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            ThreadPool.QueueUserWorkItem(delegate { ApplyStagedUpdater(); });
            engine = new MonitorEngine(false);
            engine.Start();
        }

        protected override void OnStop()
        {
            if (engine != null) engine.Stop();
        }

        protected override void OnShutdown()
        {
            OnStop();
        }

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            if (engine != null && (powerStatus == PowerBroadcastStatus.ResumeSuspend || powerStatus == PowerBroadcastStatus.ResumeAutomatic))
            {
                engine.OnResume();
            }
            return true;
        }

        /// <summary>
        /// A running Updater.exe can't replace itself, so updates ship "Updater.new.exe".
        /// Updater.exe starts this service just before exiting, so retry briefly until its file lock is released.
        /// </summary>
        internal static void ApplyStagedUpdater()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            ApplyStagedUpdaterInDir(dir, 15, 1000);
        }

        internal static bool ApplyStagedUpdaterInDir(string dir, int maxAttempts, int retryDelayMs)
        {
            string staged = Path.Combine(dir, "Updater.new.exe");
            string current = Path.Combine(dir, "Updater.exe");
            if (!File.Exists(staged)) return false;

            Exception lastError = null;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    if (!File.Exists(staged)) return false;
                    if (File.Exists(current)) File.Delete(current);
                    File.Move(staged, current);
                    FileLog.Append(Paths.MonitorLog, "Installed staged Updater.exe.");
                    return true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < maxAttempts) Thread.Sleep(retryDelayMs);
                }
            }
            FileLog.Append(Paths.MonitorLog, "Failed to install staged Updater.exe: " + (lastError == null ? "unknown error" : lastError.Message));
            return false;
        }
    }

    class MonitorEngine
    {
        private enum Diagnosis { Online, WifiProblem, UpstreamViaWifi, UpstreamViaWired, CaptivePortal }
        private enum CheckReason { Poll, NetworkEvent, Manual, ManualHeal }

        private const int ConfirmRounds = 3;
        private const int ConfirmDelayMs = 5000;
        private const int ResumeGraceSeconds = 60;
        private const int EventDebounceMs = 5000;
        private const int PostKickEventCooldownSeconds = 45;
        private const int SleepMinutesAfterMaxRetries = 30;
        private const int StickyRoamCooldownMinutes = 10;

        private readonly bool consoleMode;
        private readonly object sync = new object();
        private Config config;
        private TelemetryStore telemetry;
        private Timer pollTimer;
        private Timer eventTimer;
        private PipeServer pipeServer;
        private int checking;
        private volatile bool stopping;

        // Live state (guarded by sync)
        private MonitorState state = MonitorState.Starting;
        private long lastPingMs;
        private int consecutiveFailures;
        private int consecutiveDnsFailures;
        private int consecutiveStickyChecks;
        private int consecutiveZombieChecks;
        private DateTime lastRoamAttempt = DateTime.MinValue;
        private bool isSleeping;
        private DateTime sleepUntil = DateTime.MinValue;
        private DateTime pausedUntil = DateTime.MinValue;
        private DateTime resumeGraceUntil = DateTime.MinValue;
        private DateTime eventsIgnoredUntil = DateTime.MinValue;
        private DateTime? lastChecked;
        private Diagnosis lastDiagnosis = Diagnosis.Online;

        // Last known Wi-Fi profile so L2 soft reconnect works even right after an unexpected drop
        private Guid lastWifiGuid = Guid.Empty;
        private string lastWifiProfile = "";

        // Multi-dimensional live telemetry snapshot fields (guarded by sync)
        private string curSsid = "";
        private string curBssid = "";
        private string curBand = "";
        private int curChannel;
        private int curRssiDbm;
        private double curRxMbps;
        private double curTxMbps;
        private string curPhyType = "";
        private string curGatewayIp = "";
        private bool curGatewayReachable;
        private long curGatewayPingMs = -1;
        private long curExternalPingMs = -1;
        private long curJitterMs;
        private int curLossPct;
        private long curDnsMs = -1;
        private bool curDnsHealthy = true;

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint physicalAddrLen);

        public MonitorEngine(bool consoleMode)
        {
            this.consoleMode = consoleMode;
        }

        // ───────────────────────── Lifecycle ─────────────────────────

        public void Start()
        {
            config = Config.Load(Paths.ConfigFile);
            if (!File.Exists(Paths.ConfigFile))
            {
                try { config.Save(Paths.ConfigFile); } catch (Exception ex) { Log("Could not write default config: " + ex.Message); }
            }

            telemetry = new TelemetryStore(Paths.TelemetrySamplesFile, Paths.TelemetryEventsFile);
            telemetry.LoadFromDisk();
            AdapterRestarter.RecoverStrandedAdapters(Log);
            RecordEvent("ServiceStart", 0, 0, "", 0,
                string.Format("KickFox service {0} started.", AppInfo.Version),
                string.Format("KickFox 背景服務 {0} 已啟動。", AppInfo.Version));

            SetState(config.IsEnabled ? MonitorState.Starting : MonitorState.Disabled);

            pipeServer = new PipeServer(HandleRequest, Log);
            pipeServer.Start();

            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

            eventTimer = new Timer(delegate { TriggerCheck(CheckReason.NetworkEvent); }, null, Timeout.Infinite, Timeout.Infinite);
            pollTimer = new Timer(delegate { TriggerCheck(CheckReason.Poll); }, null, 3000, config.CheckIntervalSeconds * 1000);

            Log(string.Format("KickFox service {0} started{1} (pipe={2}).", AppInfo.Version, consoleMode ? " (console mode)" : "", Names.EffectivePipeName));
        }

        public void Stop()
        {
            stopping = true;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            if (pollTimer != null) pollTimer.Dispose();
            if (eventTimer != null) eventTimer.Dispose();
            if (pipeServer != null) pipeServer.Stop();
            Log("KickFox service stopped.");
        }

        public void OnResume()
        {
            lock (sync) resumeGraceUntil = DateTime.Now.AddSeconds(ResumeGraceSeconds);
            SetState(MonitorState.ResumeGrace);
            Log(string.Format("System resumed from sleep. Skipping checks for {0}s while Wi-Fi reconnects.", ResumeGraceSeconds));
            eventTimer.Change((ResumeGraceSeconds + 2) * 1000, Timeout.Infinite);
        }

        // ───────────────────────── Event-driven triggers ─────────────────────────

        private void OnNetworkAvailabilityChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            ScheduleEventCheck();
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            ScheduleEventCheck();
        }

        private void ScheduleEventCheck()
        {
            if (stopping) return;
            try { eventTimer.Change(EventDebounceMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }

        private void TriggerCheck(CheckReason reason)
        {
            if (stopping) return;
            Config cfg;
            lock (sync)
            {
                cfg = config;
                if (!cfg.IsEnabled && reason != CheckReason.ManualHeal) return;
                if (reason != CheckReason.Manual && reason != CheckReason.ManualHeal)
                {
                    if (DateTime.Now < resumeGraceUntil) return;
                    if (DateTime.Now < pausedUntil)
                    {
                        state = MonitorState.PausedTemp;
                        return;
                    }
                    if (reason == CheckReason.NetworkEvent && DateTime.Now < eventsIgnoredUntil) return;
                }
                if (pausedUntil != DateTime.MinValue && DateTime.Now >= pausedUntil)
                {
                    pausedUntil = DateTime.MinValue;
                    Log("Temporary pause expired. Resuming checks.");
                }
                if (isSleeping)
                {
                    if (DateTime.Now < sleepUntil && reason != CheckReason.Manual && reason != CheckReason.ManualHeal) return;
                    isSleeping = false;
                    consecutiveFailures = 0;
                    Log("Leaving sleep mode. Resuming checks.");
                }
            }

            if (Interlocked.CompareExchange(ref checking, 1, 0) != 0) return;
            try
            {
                if (reason == CheckReason.ManualHeal)
                {
                    RunManualHeal(cfg);
                }
                else
                {
                    CheckConnection(cfg);
                }
            }
            catch (Exception ex)
            {
                Log("Unexpected error during check: " + ex);
            }
            finally
            {
                Interlocked.Exchange(ref checking, 0);
            }
        }

        // ───────────────────────── Checking & 3-stage self-healing ─────────────────────────

        private struct ProbeResult
        {
            public bool Online;
            public long AvgMs;
            public long JitterMs;
            public int LossPct;
        }

        private void CheckConnection(Config cfg)
        {
            lock (sync)
            {
                if (!config.IsEnabled || stopping) return;
                if (state != MonitorState.Kicking && state != MonitorState.Online && state != MonitorState.Degraded)
                {
                    state = MonitorState.Checking;
                }
            }

            // 1. Passive Wi-Fi + interface/gateway sensing (no active WlanScan -> zero jitter spike)
            WifiLinkInfo wifi = WlanHelper.QueryCurrentWifi();
            if (wifi != null && wifi.InterfaceGuid != Guid.Empty && !string.IsNullOrEmpty(wifi.ProfileName))
            {
                lock (sync)
                {
                    lastWifiGuid = wifi.InterfaceGuid;
                    lastWifiProfile = wifi.ProfileName;
                }
            }

            bool wifiUp, wiredUp;
            List<IPAddress> wifiGateways, wiredGateways;
            InspectInterfaces(out wifiUp, out wiredUp, out wifiGateways, out wiredGateways);

            IPAddress primaryGateway = null;
            if (wifiUp && wifiGateways.Count > 0) primaryGateway = wifiGateways[0];
            else if (wiredUp && wiredGateways.Count > 0) primaryGateway = wiredGateways[0];

            long gwPingMs = -1;
            bool gwReachable = false;
            if (primaryGateway != null)
            {
                gwReachable = ProbeGateway(primaryGateway, out gwPingMs);
            }

            // 2. External reachability + packet loss + jitter (3 quick ICMP pings, TCP 443 fallback)
            long prevExtMs;
            lock (sync) prevExtMs = curExternalPingMs;
            ProbeResult ext = ProbeExternal(cfg, prevExtMs);

            for (int round = 1; !ext.Online && round < ConfirmRounds && !stopping; round++)
            {
                if (!SleepInterruptible(ConfirmDelayMs)) return;
                lock (sync) { if (!config.IsEnabled || DateTime.Now < pausedUntil) return; }
                ext = ProbeExternal(cfg, prevExtMs);
                if (primaryGateway != null) gwReachable = ProbeGateway(primaryGateway, out gwPingMs);
            }

            // 3. DNS health probe when online
            long dnsMs = -1;
            bool dnsHealthy = false;
            if (ext.Online)
            {
                dnsHealthy = DnsAndPortalProbe.ProbeSystemDns(out dnsMs);
            }

            string ssid = wifi != null ? wifi.Ssid : "";
            string band = wifi != null ? wifi.Band : (wiredUp ? "Ethernet" : "");
            int ch = wifi != null ? wifi.Channel : 0;
            int rssi = wifi != null ? wifi.RssiDbm : 0;
            double rxMbps = wifi != null ? wifi.RxMbps : 0;

            lock (sync)
            {
                if (stopping || !config.IsEnabled) return;
                lastChecked = DateTime.Now;
                curSsid = ssid;
                curBssid = wifi != null ? wifi.Bssid : "";
                curBand = band;
                curChannel = ch;
                curRssiDbm = rssi;
                curRxMbps = rxMbps;
                curTxMbps = wifi != null ? wifi.TxMbps : 0;
                curPhyType = wifi != null ? wifi.PhyType : (wiredUp ? "Ethernet" : "");
                curGatewayIp = primaryGateway != null ? primaryGateway.ToString() : "";
                curGatewayReachable = gwReachable;
                curGatewayPingMs = gwReachable ? gwPingMs : -1;
                curExternalPingMs = ext.Online ? ext.AvgMs : -1;
                curJitterMs = ext.Online ? ext.JitterMs : 0;
                curLossPct = ext.LossPct;
                curDnsMs = dnsHealthy ? dnsMs : -1;
                curDnsHealthy = dnsHealthy;
            }

            if (ext.Online)
            {
                HandleOnline(cfg, wifi, wiredUp, gwReachable, gwPingMs, ext, dnsHealthy, dnsMs);
                return;
            }

            HandleOffline(cfg, wifi, wifiUp, wiredUp, wifiGateways, gwReachable, gwPingMs);
        }

        private void HandleOnline(Config cfg, WifiLinkInfo wifi, bool wiredUp, bool gwReachable, long gwPingMs, ProbeResult ext, bool dnsHealthy, long dnsMs)
        {
            string ssid = wifi != null ? wifi.Ssid : "";
            int rssi = wifi != null ? wifi.RssiDbm : 0;
            string band = wifi != null ? wifi.Band : (wiredUp ? "Ethernet" : "");
            int ch = wifi != null ? wifi.Channel : 0;
            double rxMbps = wifi != null ? wifi.RxMbps : 0;

            MonitorState targetState = ext.LossPct >= 34 ? MonitorState.Degraded : MonitorState.Online;
            bool restored;
            lock (sync)
            {
                if (stopping || !config.IsEnabled) return;
                restored = lastDiagnosis != Diagnosis.Online;
                lastDiagnosis = Diagnosis.Online;
                consecutiveFailures = 0;
                lastPingMs = ext.AvgMs;
                state = targetState;
            }

            RecordSample(targetState.ToString(), gwReachable ? gwPingMs : -1, ext.AvgMs, dnsHealthy ? dnsMs : -1, ext.LossPct, rssi, rxMbps, band, ch, ssid, restored);

            if (restored)
            {
                Log("Network connection restored.");
                RecordEvent("Recovered", 0, 0, ssid, rssi,
                    string.Format("Connection restored (ping {0} ms).", ext.AvgMs),
                    string.Format("連線已恢復（Ping {0} ms）。", ext.AvgMs));
            }

            // Level 1 Self-Heal (0s disruption): System DNS lockup -> FlushResolverCache
            if (!dnsHealthy)
            {
                int dnsFails;
                lock (sync) dnsFails = ++consecutiveDnsFailures;
                if (dnsFails >= 2)
                {
                    long backupMs;
                    bool backupOk = DnsAndPortalProbe.ProbeSystemDns("www.google.com", out backupMs);
                    if (!backupOk)
                    {
                        bool flushed = DnsAndPortalProbe.FlushDnsCache();
                        long afterMs;
                        bool afterOk = DnsAndPortalProbe.ProbeSystemDns(out afterMs);
                        lock (sync)
                        {
                            consecutiveDnsFailures = 0;
                            curDnsHealthy = afterOk;
                            curDnsMs = afterOk ? afterMs : -1;
                        }
                        Log(string.Format("L1 self-heal: DNS cache flushed (ok={0}, recovered={1}, {2}ms).", flushed, afterOk, afterMs));
                        RecordEvent("HealL1", 1, 0, ssid, rssi,
                            afterOk ? string.Format("L1 DNS cache flushed -> recovered ({0} ms).", afterMs) : "L1 DNS cache flushed (system DNS still timing out).",
                            afterOk ? string.Format("第 1 級自癒：清除 DNS 快取後恢復（{0} ms）。", afterMs) : "第 1 級自癒：已清除 DNS 快取（系統 DNS 仍逾時）。");
                    }
                    else
                    {
                        lock (sync) consecutiveDnsFailures = 0;
                    }
                }
            }
            else
            {
                lock (sync) consecutiveDnsFailures = 0;
            }

            // Level 2 Proactive Self-Heal: sticky-client roam or severe zombie packet loss
            if (wifi != null && wifi.InterfaceGuid != Guid.Empty && !string.IsNullOrEmpty(wifi.ProfileName))
            {
                bool sticky = wifi.RssiDbm < 0 && wifi.RssiDbm <= -75 && wifi.BestSameSsidRssiDbm < 0 &&
                              !wifi.BestSameSsidBssid.Equals(wifi.Bssid, StringComparison.OrdinalIgnoreCase) &&
                              wifi.BestSameSsidRssiDbm >= wifi.RssiDbm + 18;
                bool zombie = ext.LossPct >= 66 && (!gwReachable || gwPingMs > 150);

                int stickyCnt, zombieCnt;
                bool roamCooldownOk;
                lock (sync)
                {
                    stickyCnt = sticky ? ++consecutiveStickyChecks : (consecutiveStickyChecks = 0);
                    zombieCnt = zombie ? ++consecutiveZombieChecks : (consecutiveZombieChecks = 0);
                    roamCooldownOk = (DateTime.Now - lastRoamAttempt).TotalMinutes >= StickyRoamCooldownMinutes;
                }

                if ((stickyCnt >= 3 && roamCooldownOk) || zombieCnt >= 3)
                {
                    if (ProtectionGuard.IsMobileHotspotActive())
                    {
                        Log("Proactive L2 reconnect skipped: mobile hotspot active.");
                        RecordEvent("GuardSuppressed", 0, 0, ssid, rssi,
                            "Proactive reconnect skipped (mobile hotspot active).",
                            "行動熱點開啟中，已抑制主動重連。");
                        return;
                    }
                    if (ProtectionGuard.IsRealtimeTrafficActive(500))
                    {
                        Log("Proactive L2 reconnect deferred: real-time traffic active.");
                        RecordEvent("GuardSuppressed", 0, 0, ssid, rssi,
                            "Proactive reconnect deferred (active call/traffic detected).",
                            "偵測到活躍即時流量，已暫緩主動重連。");
                        return;
                    }

                    lock (sync)
                    {
                        lastRoamAttempt = DateTime.Now;
                        consecutiveStickyChecks = 0;
                        consecutiveZombieChecks = 0;
                    }
                    var sw = Stopwatch.StartNew();
                    string reasonEn = zombieCnt >= 3 ? "severe packet loss" : string.Format("sticky weak signal ({0} dBm -> {1} dBm)", wifi.RssiDbm, wifi.BestSameSsidRssiDbm);
                    string reasonZh = zombieCnt >= 3 ? "嚴重掉包假死" : string.Format("弱訊號黏著（{0} -> {1} dBm）", wifi.RssiDbm, wifi.BestSameSsidRssiDbm);
                    Log("L2 proactive soft reconnect: " + reasonEn);
                    bool ok = WlanHelper.SoftReconnect(wifi.InterfaceGuid, wifi.ProfileName);
                    long recMs;
                    bool back = ok && WaitForOnline(cfg, 8000, 1000, out recMs);
                    sw.Stop();
                    RecordEvent("HealL2", 2, (int)sw.ElapsedMilliseconds, ssid, rssi,
                        string.Format("L2 soft reconnect ({0}) -> {1} ({2:0.0}s).", reasonEn, back ? "recovered" : "pending", sw.Elapsed.TotalSeconds),
                        string.Format("第 2 級軟重連（{0}）→ {1}（{2:0.0} 秒）。", reasonZh, back ? "已恢復" : "等待重連", sw.Elapsed.TotalSeconds));
                    lock (sync) eventsIgnoredUntil = DateTime.Now.AddSeconds(20);
                }
            }
        }

        private void HandleOffline(Config cfg, WifiLinkInfo wifi, bool wifiUp, bool wiredUp, List<IPAddress> wifiGateways, bool gwReachable, long gwPingMs)
        {
            string ssid = wifi != null ? wifi.Ssid : "";
            int rssi = wifi != null ? wifi.RssiDbm : 0;
            string band = wifi != null ? wifi.Band : (wiredUp ? "Ethernet" : "");
            int ch = wifi != null ? wifi.Channel : 0;
            double rxMbps = wifi != null ? wifi.RxMbps : 0;

            Diagnosis diagnosis = Diagnose(wifiUp, wiredUp, wifiGateways, out gwReachable);
            if (stopping) return;

            bool changed;
            lock (sync)
            {
                if (stopping || !config.IsEnabled) return;
                changed = diagnosis != lastDiagnosis;
                lastDiagnosis = diagnosis;
                consecutiveDnsFailures = 0;
                consecutiveStickyChecks = 0;
                consecutiveZombieChecks = 0;
            }

            if (diagnosis == Diagnosis.CaptivePortal)
            {
                SetStateIfActive(MonitorState.CaptivePortal);
                RecordSample("CaptivePortal", gwReachable ? gwPingMs : -1, -1, -1, 100, rssi, rxMbps, band, ch, ssid, changed);
                if (changed)
                {
                    Log("Captive portal login page detected. Wi-Fi NOT restarted.");
                    RecordEvent("CaptivePortal", 1, 0, ssid, rssi,
                        "Captive portal detected; waiting for web login (adapter kept alive).",
                        "偵測到公共 Wi-Fi 登入驗證頁，等待瀏覽器登入（未重啟網卡）。");
                }
                return;
            }

            if (diagnosis == Diagnosis.UpstreamViaWifi)
            {
                SetStateIfActive(MonitorState.UpstreamWifi);
                RecordSample("UpstreamWifi", gwReachable ? gwPingMs : -1, -1, -1, 100, rssi, rxMbps, band, ch, ssid, changed);
                if (changed)
                {
                    Log("Internet unreachable, but Wi-Fi and router are fine (modem/ISP issue). Adapter NOT restarted.");
                    RecordEvent("IspOutage", 2, 0, ssid, rssi,
                        "Router reachable but internet down (modem/ISP issue); Wi-Fi NOT restarted.",
                        "路由器可連線但外網中斷（數據機/ISP 問題），未重啟 Wi-Fi。");
                }
                return;
            }

            if (diagnosis == Diagnosis.UpstreamViaWired)
            {
                SetStateIfActive(MonitorState.UpstreamWired);
                RecordSample("UpstreamWired", gwReachable ? gwPingMs : -1, -1, -1, 100, 0, 0, "Ethernet", 0, "", changed);
                if (changed)
                {
                    Log("Internet unreachable on a wired connection. Wi-Fi NOT restarted.");
                    RecordEvent("IspOutage", 2, 0, "", 0,
                        "Internet unreachable on wired Ethernet; Wi-Fi NOT restarted.",
                        "有線網路外網中斷，未重啟 Wi-Fi。");
                }
                return;
            }

            // Wi-Fi link itself is broken
            int failures;
            lock (sync)
            {
                if (stopping || !config.IsEnabled) return;
                failures = ++consecutiveFailures;
            }

            RecordSample("Kicking", -1, -1, -1, 100, rssi, rxMbps, band, ch, ssid, true);
            if (failures == 1)
            {
                RecordEvent("WifiOutage", 3, 0, ssid, rssi,
                    "Wi-Fi link unreachable (disconnected or router unreachable).",
                    "Wi-Fi 連線中斷（未關聯或閘道器無回應）。");
            }

            Log(string.Format("Wi-Fi link problem (not connected or router unreachable). Recovery attempt {0}{1}",
                failures, cfg.UseMaxRetries ? "/" + cfg.MaxRetries : ""));

            if (cfg.UseMaxRetries && failures > cfg.MaxRetries)
            {
                lock (sync)
                {
                    if (stopping || !config.IsEnabled) return;
                    isSleeping = true;
                    sleepUntil = DateTime.Now.AddMinutes(SleepMinutesAfterMaxRetries);
                    state = MonitorState.Sleeping;
                }
                Log(string.Format("Max retries reached. Sleeping for {0} minutes to prevent an endless restart loop.", SleepMinutesAfterMaxRetries));
                RecordEvent("MaxRetriesSleep", 3, 0, ssid, rssi,
                    string.Format("Max retries reached; paused for {0} minutes.", SleepMinutesAfterMaxRetries),
                    string.Format("已達重試上限，暫停 {0} 分鐘避免無限重啟。", SleepMinutesAfterMaxRetries));
                return;
            }

            if (!SetStateIfActive(MonitorState.Kicking)) return;

            // Level 2 Fast Soft Reconnect first on attempt #1 (~2s disruption vs ~20s hard reset)
            Guid wifiGuid;
            string wifiProfile;
            lock (sync) { wifiGuid = lastWifiGuid; wifiProfile = lastWifiProfile; }

            if (failures == 1 && wifiGuid != Guid.Empty && !string.IsNullOrEmpty(wifiProfile))
            {
                var sw = Stopwatch.StartNew();
                Log("L2 self-heal: trying native WlanDisconnect/WlanConnect for profile '" + wifiProfile + "'...");
                bool issued = WlanHelper.SoftReconnect(wifiGuid, wifiProfile);
                long recMs = 0;
                bool back = issued && WaitForOnline(cfg, 8000, 1000, out recMs);
                sw.Stop();
                if (back)
                {
                    lock (sync)
                    {
                        lastDiagnosis = Diagnosis.Online;
                        consecutiveFailures = 0;
                        lastPingMs = recMs;
                        curExternalPingMs = recMs;
                        state = MonitorState.Online;
                        eventsIgnoredUntil = DateTime.Now.AddSeconds(20);
                    }
                    Log(string.Format("L2 soft reconnect succeeded in {0:0.0}s (ping {1} ms).", sw.Elapsed.TotalSeconds, recMs));
                    RecordEvent("HealL2", 2, (int)sw.ElapsedMilliseconds, ssid, rssi,
                        string.Format("L2 soft reconnect recovered in {0:0.0}s (ping {1} ms).", sw.Elapsed.TotalSeconds, recMs),
                        string.Format("第 2 級軟重連成功恢復（費時 {0:0.0} 秒，Ping {1} ms）。", sw.Elapsed.TotalSeconds, recMs));
                    return;
                }
                Log("L2 soft reconnect did not restore internet; escalating to L3 hard adapter restart.");
            }

            // Guard: do not destroy an active Windows Mobile Hotspot sharing session
            if (ProtectionGuard.IsMobileHotspotActive())
            {
                Log("L3 hard restart suppressed: Windows Mobile Hotspot is active.");
                RecordEvent("GuardSuppressed", 2, 0, ssid, rssi,
                    "L3 hard restart suppressed (Windows Mobile Hotspot active).",
                    "Windows 行動熱點開啟中，已抑制第 3 級硬重啟網卡。");
                SetStateIfActive(MonitorState.UpstreamWifi);
                return;
            }

            // Level 3 Hard Adapter Restart via in-process WMI (zero powershell.exe)
            var swL3 = Stopwatch.StartNew();
            int count = AdapterRestarter.HardRestartPhysicalWifiAdapters(Log, delegate { return stopping; });
            long pingAfter = 0;
            bool recoveredL3 = false;
            if (count > 0 && !stopping)
            {
                if (SleepInterruptible(3000))
                {
                    recoveredL3 = WaitForOnline(cfg, 18000, 1500, out pingAfter);
                }
            }
            swL3.Stop();

            if (recoveredL3)
            {
                lock (sync)
                {
                    lastDiagnosis = Diagnosis.Online;
                    consecutiveFailures = 0;
                    lastPingMs = pingAfter;
                    curExternalPingMs = pingAfter;
                    state = MonitorState.Online;
                }
                Log(string.Format("L3 hard restart recovered in {0:0.0}s (ping {1} ms).", swL3.Elapsed.TotalSeconds, pingAfter));
            }
            if (recoveredL3 || count > 0 || failures == 1)
            {
                RecordEvent("HealL3", 3, (int)swL3.ElapsedMilliseconds, ssid, rssi,
                    recoveredL3
                        ? string.Format("L3 adapter reset recovered in {0:0.0}s (ping {1} ms).", swL3.Elapsed.TotalSeconds, pingAfter)
                        : string.Format("L3 adapter reset completed (attempt {0}, {1} adapter(s)).", failures, count),
                    recoveredL3
                        ? string.Format("第 3 級硬重啟網卡成功恢復（費時 {0:0.0} 秒，Ping {1} ms）。", swL3.Elapsed.TotalSeconds, pingAfter)
                        : string.Format("已執行第 3 級硬重啟網卡（第 {0} 次，共 {1} 張網卡）。", failures, count));
            }

            lock (sync) eventsIgnoredUntil = DateTime.Now.AddSeconds(PostKickEventCooldownSeconds);
        }

        private void RunManualHeal(Config cfg)
        {
            WifiLinkInfo wifi = WlanHelper.QueryCurrentWifi();
            Guid guid = wifi != null ? wifi.InterfaceGuid : lastWifiGuid;
            string profile = (wifi != null && !string.IsNullOrEmpty(wifi.ProfileName)) ? wifi.ProfileName : lastWifiProfile;
            string ssid = wifi != null ? wifi.Ssid : curSsid;
            int rssi = wifi != null ? wifi.RssiDbm : curRssiDbm;

            SetStateIfActive(MonitorState.Kicking);
            var sw = Stopwatch.StartNew();
            if (guid != Guid.Empty && !string.IsNullOrEmpty(profile))
            {
                Log("Manual heal: running L2 soft reconnect on '" + profile + "'...");
                WlanHelper.SoftReconnect(guid, profile);
                long recMs;
                if (WaitForOnline(cfg, 8000, 1000, out recMs))
                {
                    sw.Stop();
                    lock (sync) { state = MonitorState.Online; lastDiagnosis = Diagnosis.Online; consecutiveFailures = 0; lastPingMs = recMs; curExternalPingMs = recMs; eventsIgnoredUntil = DateTime.Now.AddSeconds(20); }
                    RecordEvent("HealL2", 2, (int)sw.ElapsedMilliseconds, ssid, rssi,
                        string.Format("Manual soft reconnect succeeded ({0:0.0}s).", sw.Elapsed.TotalSeconds),
                        string.Format("手動軟重連完成（{0:0.0} 秒）。", sw.Elapsed.TotalSeconds));
                    return;
                }
            }

            if (ProtectionGuard.IsMobileHotspotActive())
            {
                RecordEvent("GuardSuppressed", 2, 0, ssid, rssi, "Manual hard restart skipped (mobile hotspot active).", "行動熱點開啟中，已略過手動硬重啟。");
                SetStateIfActive(MonitorState.Online);
                return;
            }

            AdapterRestarter.HardRestartPhysicalWifiAdapters(Log, delegate { return stopping; });
            long pingAfter = 0;
            bool ok = SleepInterruptible(3000) && WaitForOnline(cfg, 18000, 1500, out pingAfter);
            sw.Stop();
            lock (sync)
            {
                if (ok) { state = MonitorState.Online; lastDiagnosis = Diagnosis.Online; consecutiveFailures = 0; lastPingMs = pingAfter; curExternalPingMs = pingAfter; }
                eventsIgnoredUntil = DateTime.Now.AddSeconds(PostKickEventCooldownSeconds);
            }
            RecordEvent("HealL3", 3, (int)sw.ElapsedMilliseconds, ssid, rssi,
                string.Format("Manual hard reset {0} ({1:0.0}s).", ok ? "recovered" : "finished", sw.Elapsed.TotalSeconds),
                string.Format("手動硬重啟網卡{0}（{1:0.0} 秒）。", ok ? "已恢復" : "完成", sw.Elapsed.TotalSeconds));
        }

        private bool WaitForOnline(Config cfg, int maxWaitMs, int pollMs, out long pingMs)
        {
            pingMs = 0;
            int elapsed = 0;
            while (elapsed <= maxWaitMs && !stopping)
            {
                if (CheckAnyTarget(cfg, out pingMs)) return true;
                if (!SleepInterruptible(pollMs)) return false;
                elapsed += pollMs;
            }
            return false;
        }

        private bool SleepInterruptible(int totalMs)
        {
            int step = 250;
            for (int elapsed = 0; elapsed < totalMs; elapsed += step)
            {
                if (stopping) return false;
                Thread.Sleep(Math.Min(step, totalMs - elapsed));
            }
            return !stopping;
        }

        private bool SetStateIfActive(MonitorState newState)
        {
            lock (sync)
            {
                if (stopping || !config.IsEnabled) return false;
                state = newState;
                return true;
            }
        }

        // ───────────────────────── Probing & diagnosis ─────────────────────────

        private ProbeResult ProbeExternal(Config cfg, long prevExtMs)
        {
            var res = new ProbeResult();
            int count = (cfg.PingTargets != null && cfg.PingTargets.Count > 0) ? 3 : 0;
            if (count == 0) return res;

            var rtts = new List<long>();
            for (int i = 0; i < count; i++)
            {
                if (stopping) return res;
                string target = cfg.PingTargets[i % cfg.PingTargets.Count].Trim();
                try
                {
                    using (var ping = new Ping())
                    {
                        PingReply reply = ping.Send(target, 1200);
                        if (reply.Status == IPStatus.Success) rtts.Add(reply.RoundtripTime);
                    }
                }
                catch { }
                if (i + 1 < count && !SleepInterruptible(80)) return res;
            }

            if (rtts.Count > 0)
            {
                res.Online = true;
                res.LossPct = (int)Math.Round((count - rtts.Count) * 100.0 / count);
                long sum = 0;
                for (int i = 0; i < rtts.Count; i++) sum += rtts[i];
                res.AvgMs = (long)Math.Round((double)sum / rtts.Count);
                if (rtts.Count >= 2)
                {
                    long jSum = 0;
                    for (int i = 1; i < rtts.Count; i++) jSum += Math.Abs(rtts[i] - rtts[i - 1]);
                    res.JitterMs = (long)Math.Round((double)jSum / (rtts.Count - 1));
                }
                else if (prevExtMs >= 0)
                {
                    res.JitterMs = Math.Abs(res.AvgMs - prevExtMs);
                }
                return res;
            }

            // All ICMP pings failed: fall back to parallel TCP 443 probe (corporate/hotel/campus Wi-Fi)
            long tcpMs;
            if (!stopping && TcpProbeAnyTarget(cfg.PingTargets, 1500, out tcpMs))
            {
                res.Online = true;
                res.AvgMs = tcpMs;
                res.LossPct = 0;
                res.JitterMs = prevExtMs >= 0 ? Math.Abs(tcpMs - prevExtMs) : 0;
            }
            else
            {
                res.Online = false;
                res.LossPct = 100;
            }
            return res;
        }

        private bool CheckAnyTarget(Config cfg, out long roundTrip)
        {
            if (PingAnyTarget(cfg, out roundTrip)) return true;
            if (stopping) return false;
            return TcpProbeAnyTarget(cfg.PingTargets, 1500, out roundTrip);
        }

        private bool PingAnyTarget(Config cfg, out long roundTrip)
        {
            roundTrip = 0;
            foreach (string target in cfg.PingTargets)
            {
                if (stopping) return false;
                try
                {
                    using (Ping ping = new Ping())
                    {
                        PingReply reply = ping.Send(target.Trim(), 2000);
                        if (reply.Status == IPStatus.Success)
                        {
                            roundTrip = reply.RoundtripTime;
                            return true;
                        }
                    }
                }
                catch { }
            }
            return false;
        }

        internal static bool TcpProbeAnyTarget(IList<string> targets, int timeoutMs, out long roundTrip)
        {
            return TcpProbePort(targets, 443, timeoutMs, out roundTrip);
        }

        internal static bool TcpProbePort(IList<string> targets, int port, int timeoutMs, out long roundTrip)
        {
            roundTrip = 0;
            if (targets == null || targets.Count == 0) return false;

            object gate = new object();
            bool succeeded = false;
            bool disposed = false;
            long bestMs = 0;
            int remaining = targets.Count;

            using (var done = new ManualResetEvent(false))
            {
                foreach (string raw in targets)
                {
                    string host = (raw ?? "").Trim();
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            if (host.Length > 0)
                            {
                                using (var client = new TcpClient())
                                {
                                    IAsyncResult ar = client.BeginConnect(host, port, null, null);
                                    if (ar.AsyncWaitHandle.WaitOne(timeoutMs))
                                    {
                                        client.EndConnect(ar);
                                        sw.Stop();
                                        lock (gate)
                                        {
                                            if (!succeeded)
                                            {
                                                succeeded = true;
                                                bestMs = sw.ElapsedMilliseconds;
                                                if (!disposed) done.Set();
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                        finally
                        {
                            if (Interlocked.Decrement(ref remaining) == 0)
                            {
                                lock (gate)
                                {
                                    if (!disposed) done.Set();
                                }
                            }
                        }
                    });
                }

                done.WaitOne(timeoutMs + 250);
                lock (gate)
                {
                    disposed = true;
                    if (succeeded)
                    {
                        roundTrip = bestMs;
                        return true;
                    }
                }
            }
            return false;
        }

        internal static bool IsVirtualAdapter(NetworkInterface ni)
        {
            string text = (ni.Description + " " + ni.Name).ToLowerInvariant();
            foreach (string keyword in new[] { "virtual", "hyper-v", "vmware", "virtualbox", "vpn", "tap-", "wintun", "wireguard", "tailscale", "zerotier", "bluetooth", "loopback" })
            {
                if (text.Contains(keyword)) return true;
            }
            return false;
        }

        internal static bool IsGatewayReachable(IPAddress gateway)
        {
            long ms;
            return ProbeGateway(gateway, out ms);
        }

        internal static bool ProbeGateway(IPAddress gateway, out long avgMs)
        {
            avgMs = -1;
            if (gateway == null) return false;
            try
            {
                using (Ping ping = new Ping())
                {
                    PingReply reply = ping.Send(gateway, 900);
                    if (reply.Status == IPStatus.Success)
                    {
                        avgMs = reply.RoundtripTime;
                        return true;
                    }
                }
            }
            catch { }

            if (gateway.AddressFamily == AddressFamily.InterNetwork)
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    byte[] mac = new byte[6];
                    uint length = (uint)mac.Length;
                    uint destination = BitConverter.ToUInt32(gateway.GetAddressBytes(), 0);
                    if (SendARP(destination, 0, mac, ref length) == 0 && length > 0)
                    {
                        sw.Stop();
                        avgMs = sw.ElapsedMilliseconds;
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        private static void InspectInterfaces(out bool wifiUp, out bool wiredUp, out List<IPAddress> wifiGateways, out List<IPAddress> wiredGateways)
        {
            wifiUp = false;
            wiredUp = false;
            wifiGateways = new List<IPAddress>();
            wiredGateways = new List<IPAddress>();

            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || IsVirtualAdapter(ni)) continue;

                var gateways = new List<IPAddress>();
                foreach (GatewayIPAddressInformation g in ni.GetIPProperties().GatewayAddresses)
                {
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) gateways.Add(g.Address);
                }

                switch (ni.NetworkInterfaceType)
                {
                    case NetworkInterfaceType.Wireless80211:
                        wifiUp = true;
                        wifiGateways.AddRange(gateways);
                        break;
                    case NetworkInterfaceType.Ethernet:
                    case NetworkInterfaceType.GigabitEthernet:
                    case NetworkInterfaceType.FastEthernetT:
                    case NetworkInterfaceType.FastEthernetFx:
                        if (gateways.Count > 0)
                        {
                            wiredUp = true;
                            wiredGateways.AddRange(gateways);
                        }
                        break;
                }
            }
        }

        private static Diagnosis Diagnose(bool wifiUp, bool wiredUp, List<IPAddress> wifiGateways, out bool gwReachable)
        {
            gwReachable = wifiUp && wifiGateways.Exists(IsGatewayReachable);
            if (gwReachable)
            {
                if (DnsAndPortalProbe.IsCaptivePortal(DnsAndPortalProbe.DefaultNcsiUrl, 2500))
                {
                    return Diagnosis.CaptivePortal;
                }
                return Diagnosis.UpstreamViaWifi;
            }
            if (!wifiUp && wiredUp) return Diagnosis.UpstreamViaWired;
            return Diagnosis.WifiProblem;
        }

        // ───────────────────────── Telemetry helpers ─────────────────────────

        private void RecordSample(string sampleState, long gwMs, long extMs, long dnsMs, int lossPct, int rssi, double rxMbps, string band, int ch, string ssid, bool forcePersist)
        {
            if (telemetry == null) return;
            var s = new TelemetrySample();
            s.T = TelemetryStore.ToUnixSeconds(DateTime.UtcNow);
            s.State = sampleState;
            s.GwMs = gwMs;
            s.ExtMs = extMs;
            s.DnsMs = dnsMs;
            s.Loss = lossPct;
            s.Rssi = rssi;
            s.RxMbps = rxMbps;
            s.Band = band;
            s.Ch = ch;
            s.Ssid = ssid;
            telemetry.RecordSample(s, forcePersist);
        }

        private void RecordEvent(string kind, int level, int durationMs, string ssid, int rssi, string msgEn, string msgZh)
        {
            if (telemetry == null) return;
            var ev = new TelemetryEvent();
            ev.T = TelemetryStore.ToUnixSeconds(DateTime.UtcNow);
            ev.Kind = kind;
            ev.Level = level;
            ev.DurationMs = durationMs;
            ev.Ssid = ssid;
            ev.Rssi = rssi;
            ev.MsgEn = msgEn;
            ev.MsgZh = msgZh;
            telemetry.RecordEvent(ev);
        }

        // ───────────────────────── State & control channel ─────────────────────────

        private void SetState(MonitorState newState)
        {
            lock (sync) state = newState;
        }

        private StatusSnapshot Snapshot()
        {
            lock (sync)
            {
                var s = new StatusSnapshot();
                s.State = state.ToString();
                s.IsEnabled = config.IsEnabled;
                s.PingMs = lastPingMs;
                s.Failures = consecutiveFailures;
                s.MaxRetries = config.MaxRetries;
                s.UseMaxRetries = config.UseMaxRetries;
                s.LastChecked = lastChecked.HasValue ? lastChecked.Value.ToString("o") : null;
                s.SleepUntil = isSleeping ? sleepUntil.ToString("o") : null;
                s.PausedUntil = pausedUntil > DateTime.Now ? pausedUntil.ToString("o") : null;
                s.ServiceVersion = AppInfo.Version;

                s.Ssid = curSsid;
                s.Bssid = curBssid;
                s.Band = curBand;
                s.Channel = curChannel;
                s.RssiDbm = curRssiDbm;
                s.RxMbps = curRxMbps;
                s.TxMbps = curTxMbps;
                s.PhyType = curPhyType;
                s.GatewayIp = curGatewayIp;
                s.GatewayReachable = curGatewayReachable;
                s.GatewayPingMs = curGatewayPingMs;
                s.ExternalPingMs = curExternalPingMs;
                s.JitterMs = curJitterMs;
                s.LossPct = curLossPct;
                s.DnsMs = curDnsMs;
                s.DnsHealthy = curDnsHealthy;

                if (telemetry != null)
                {
                    s.TotalHeals = telemetry.TotalHealsCount;
                    s.WifiOutages = telemetry.WifiOutagesCount;
                    s.IspOutages = telemetry.IspOutagesCount;
                }
                return s;
            }
        }

        private PipeResponse HandleRequest(PipeRequest request)
        {
            var response = new PipeResponse();
            string command = request == null || request.Command == null ? "" : request.Command.ToLowerInvariant();
            switch (command)
            {
                case "status":
                    response.Ok = true;
                    break;

                case "getconfig":
                    lock (sync) response.Config = config.Clone();
                    response.Ok = true;
                    break;

                case "setconfig":
                    response.Error = ApplyConfig(request.Config);
                    response.Ok = response.Error == null;
                    lock (sync) response.Config = config.Clone();
                    break;

                case "checknow":
                    lock (sync) { isSleeping = false; consecutiveFailures = 0; }
                    ThreadPool.QueueUserWorkItem(delegate { TriggerCheck(CheckReason.Manual); });
                    response.Ok = true;
                    break;

                case "pause":
                    ApplyPause(request.PauseMinutes);
                    response.Ok = true;
                    break;

                case "healnow":
                    lock (sync) { isSleeping = false; pausedUntil = DateTime.MinValue; consecutiveFailures = 0; }
                    ThreadPool.QueueUserWorkItem(delegate { TriggerCheck(CheckReason.ManualHeal); });
                    response.Ok = true;
                    break;

                case "gettelemetry":
                    if (telemetry != null)
                    {
                        int maxPts = request.MaxPoints > 0 ? Math.Min(request.MaxPoints, 2000) : 720;
                        response.Telemetry = telemetry.Query(request.SinceUnix, maxPts, TelemetryStore.RetentionSeconds);
                    }
                    response.Ok = true;
                    break;

                default:
                    response.Error = "Unknown command.";
                    break;
            }
            response.Status = Snapshot();
            return response;
        }

        private void ApplyPause(int minutes)
        {
            string ssid;
            int rssi;
            lock (sync)
            {
                ssid = curSsid;
                rssi = curRssiDbm;
                if (minutes > 0)
                {
                    int clamped = Math.Min(minutes, 1440);
                    pausedUntil = DateTime.Now.AddMinutes(clamped);
                    isSleeping = false;
                    state = MonitorState.PausedTemp;
                    Log(string.Format("Monitoring paused temporarily for {0} minutes.", clamped));
                }
                else
                {
                    pausedUntil = DateTime.MinValue;
                    isSleeping = false;
                    consecutiveFailures = 0;
                    state = config.IsEnabled ? MonitorState.Starting : MonitorState.Disabled;
                    Log("Temporary pause cleared. Resuming monitoring.");
                }
            }
            if (minutes > 0)
            {
                RecordEvent("ManualPause", 0, 0, ssid, rssi,
                    string.Format("Monitoring paused for {0} minutes.", Math.Min(minutes, 1440)),
                    string.Format("已暫停監控 {0} 分鐘。", Math.Min(minutes, 1440)));
            }
            else
            {
                ThreadPool.QueueUserWorkItem(delegate { TriggerCheck(CheckReason.Manual); });
            }
        }

        private string ApplyConfig(Config incoming)
        {
            if (incoming == null) return "No configuration supplied.";
            if (incoming.PingTargets != null)
            {
                for (int i = 0; i < incoming.PingTargets.Count; i++) incoming.PingTargets[i] = (incoming.PingTargets[i] ?? "").Trim();
            }
            string error = incoming.Validate();
            if (error != null) return error;

            try { incoming.Save(Paths.ConfigFile); }
            catch (Exception ex) { return "Could not save settings: " + ex.Message; }

            bool wasEnabled;
            lock (sync)
            {
                wasEnabled = config.IsEnabled;
                config = incoming.Clone();
                isSleeping = false;
                pausedUntil = DateTime.MinValue;
                consecutiveFailures = 0;
                state = config.IsEnabled ? (wasEnabled ? state : MonitorState.Starting) : MonitorState.Disabled;
            }
            pollTimer.Change(config.IsEnabled ? 2000 : Timeout.Infinite, config.CheckIntervalSeconds * 1000);
            Log(string.Format("Settings updated: enabled={0}, interval={1}s, maxRetries={2}{3}, notify={4}, targets={5}",
                incoming.IsEnabled, incoming.CheckIntervalSeconds, incoming.UseMaxRetries ? "" : "(off) ", incoming.MaxRetries, incoming.NotifyOnEvents, string.Join(",", incoming.PingTargets.ToArray())));
            return null;
        }

        private void Log(string message)
        {
            FileLog.Append(Paths.MonitorLog, message);
            if (consoleMode) Console.WriteLine("{0:HH:mm:ss} {1}", DateTime.Now, message);
        }
    }

    /// <summary>Named-pipe server: one JSON line in, one JSON line out, per connection.</summary>
    class PipeServer
    {
        private const int Instances = 2;
        private readonly string pipeName;
        private readonly Func<PipeRequest, PipeResponse> handler;
        private readonly Action<string> log;
        private readonly List<Thread> threads = new List<Thread>();
        private volatile bool running;

        public PipeServer(Func<PipeRequest, PipeResponse> handler, Action<string> log)
            : this(handler, log, Names.EffectivePipeName)
        {
        }

        internal PipeServer(Func<PipeRequest, PipeResponse> handler, Action<string> log, string pipeName)
        {
            this.handler = handler;
            this.log = log;
            this.pipeName = pipeName;
        }

        public void Start()
        {
            running = true;
            for (int i = 0; i < Instances; i++)
            {
                var t = new Thread(Loop);
                t.IsBackground = true;
                t.Name = "KickFox pipe " + i;
                t.Start();
                threads.Add(t);
            }
        }

        public void Stop()
        {
            running = false;
            foreach (Thread t in threads)
            {
                try { using (var c = new NamedPipeClientStream(".", pipeName)) c.Connect(300); } catch { }
            }
        }

        private void Loop()
        {
            var serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = 16 * 1024 * 1024;
            var encoding = new UTF8Encoding(false);
            while (running)
            {
                try
                {
                    using (NamedPipeServerStream server = CreateServer(pipeName))
                    {
                        server.WaitForConnection();
                        if (!running) break;

                        var reader = new StreamReader(server, encoding);
                        var writer = new StreamWriter(server, encoding);
                        writer.AutoFlush = true;

                        PipeResponse response;
                        try
                        {
                            string line = reader.ReadLine();
                            response = handler(serializer.Deserialize<PipeRequest>(line ?? ""));
                        }
                        catch (Exception ex)
                        {
                            response = new PipeResponse();
                            response.Error = ex.Message;
                        }
                        writer.WriteLine(serializer.Serialize(response));
                        server.WaitForPipeDrain();
                    }
                }
                catch (Exception ex)
                {
                    if (!running) break;
                    log("Control pipe error: " + ex.Message);
                    Thread.Sleep(1000);
                }
            }
        }

        private static NamedPipeServerStream CreateServer(string pipeName)
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(pipeName, PipeDirection.InOut, Instances, PipeTransmissionMode.Byte, PipeOptions.None, 4096, 4096, security);
        }
    }
}
