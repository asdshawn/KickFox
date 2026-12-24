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
    /// Runs as a Windows service (LocalSystem): monitors connectivity, restarts the Wi-Fi adapter,
    /// owns the config file, and answers the unprivileged tray app over a named pipe.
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
        private enum Diagnosis { Online, WifiProblem, UpstreamViaWifi, UpstreamViaWired }

        // An outage is only confirmed after ConfirmRounds consecutive failed ping rounds, ConfirmDelayMs apart.
        private const int ConfirmRounds = 3;
        private const int ConfirmDelayMs = 5000;
        // After waking from sleep, Wi-Fi needs time to reassociate; don't mistake that for an outage.
        private const int ResumeGraceSeconds = 60;
        // Network-change events trigger a check after this quiet period...
        private const int EventDebounceMs = 5000;
        // ...but not right after a kick, which itself fires a burst of network-change events.
        private const int PostKickEventCooldownSeconds = 45;
        private const int SleepMinutesAfterMaxRetries = 30;

        private readonly bool consoleMode;
        private readonly object sync = new object();
        private Config config;
        private Timer pollTimer;
        private Timer eventTimer;
        private PipeServer pipeServer;
        private int checking;               // 0/1 via Interlocked
        private volatile bool stopping;

        // Monitoring state (guarded by sync)
        private MonitorState state = MonitorState.Starting;
        private long lastPingMs;
        private int consecutiveFailures;
        private bool isSleeping;
        private DateTime sleepUntil = DateTime.MinValue;
        private DateTime resumeGraceUntil = DateTime.MinValue;
        private DateTime eventsIgnoredUntil = DateTime.MinValue;
        private DateTime? lastChecked;
        private Diagnosis lastDiagnosis = Diagnosis.Online;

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
            SetState(config.IsEnabled ? MonitorState.Starting : MonitorState.Disabled);

            pipeServer = new PipeServer(HandleRequest, Log);
            pipeServer.Start();

            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

            eventTimer = new Timer(delegate { TriggerCheck(CheckReason.NetworkEvent); }, null, Timeout.Infinite, Timeout.Infinite);
            pollTimer = new Timer(delegate { TriggerCheck(CheckReason.Poll); }, null, 5000, config.CheckIntervalSeconds * 1000);

            Log(string.Format("KickFox service {0} started{1}.", AppInfo.Version, consoleMode ? " (console mode)" : ""));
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

        private enum CheckReason { Poll, NetworkEvent, Manual }

        private void TriggerCheck(CheckReason reason)
        {
            if (stopping) return;
            Config cfg;
            lock (sync)
            {
                cfg = config;
                if (!cfg.IsEnabled) return;
                if (DateTime.Now < resumeGraceUntil) return;
                if (reason == CheckReason.NetworkEvent && DateTime.Now < eventsIgnoredUntil) return;
                if (isSleeping)
                {
                    if (DateTime.Now < sleepUntil && reason != CheckReason.Manual) return;
                    isSleeping = false;
                    consecutiveFailures = 0;
                    Log("Leaving sleep mode. Resuming checks.");
                }
            }

            if (Interlocked.CompareExchange(ref checking, 1, 0) != 0) return;
            try
            {
                CheckConnection(cfg);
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

        // ───────────────────────── Checking & diagnosis ─────────────────────────

        private void CheckConnection(Config cfg)
        {
            lock (sync)
            {
                if (!config.IsEnabled || stopping) return;
                if (state != MonitorState.Kicking && state != MonitorState.Online) state = MonitorState.Checking;
            }

            long pingTime;
            bool isOnline = CheckAnyTarget(cfg, out pingTime);
            for (int round = 1; !isOnline && round < ConfirmRounds && !stopping; round++)
            {
                if (!SleepInterruptible(ConfirmDelayMs)) return;
                lock (sync) { if (!config.IsEnabled) return; }
                isOnline = CheckAnyTarget(cfg, out pingTime);
            }

            lock (sync)
            {
                if (stopping || !config.IsEnabled) return;
                lastChecked = DateTime.Now;
            }

            if (isOnline)
            {
                bool restored;
                lock (sync)
                {
                    if (stopping || !config.IsEnabled) return;
                    restored = lastDiagnosis != Diagnosis.Online;
                    lastDiagnosis = Diagnosis.Online;
                    consecutiveFailures = 0;
                    lastPingMs = pingTime;
                    state = MonitorState.Online;
                }
                if (restored) Log("Network connection restored.");
                return;
            }

            Diagnosis diagnosis = Diagnose();
            if (stopping) return;

            bool changed;
            lock (sync)
            {
                if (stopping || !config.IsEnabled) return;
                changed = diagnosis != lastDiagnosis;
                lastDiagnosis = diagnosis;
            }

            if (diagnosis == Diagnosis.UpstreamViaWifi)
            {
                if (changed) Log("Internet unreachable, but Wi-Fi and router are fine (modem/ISP issue). Adapter NOT restarted.");
                SetStateIfActive(MonitorState.UpstreamWifi);
                return;
            }
            if (diagnosis == Diagnosis.UpstreamViaWired)
            {
                if (changed) Log("Internet unreachable on a wired connection. Wi-Fi NOT restarted.");
                SetStateIfActive(MonitorState.UpstreamWired);
                return;
            }

            // The Wi-Fi link itself is broken: this is what kicking is for.
            int failures;
            lock (sync)
            {
                if (stopping || !config.IsEnabled) return;
                failures = ++consecutiveFailures;
            }
            Log(string.Format("Wi-Fi link problem (not connected or router unreachable). Kick attempt {0}{1}",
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
                return;
            }

            if (!SetStateIfActive(MonitorState.Kicking)) return;
            RestartWifi();
            lock (sync) eventsIgnoredUntil = DateTime.Now.AddSeconds(PostKickEventCooldownSeconds);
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

        private bool CheckAnyTarget(Config cfg, out long roundTrip)
        {
            if (PingAnyTarget(cfg, out roundTrip)) return true;
            if (stopping) return false;
            // Corporate, campus and hotel Wi-Fi often drop ICMP echo requests while HTTPS works normally.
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

        /// <summary>
        /// Fallback for networks that block outbound ICMP: probes TCP port 443 across all targets in parallel.
        /// Port 443 is used (rather than 80 or 53) so router HTTP/DNS captive-error redirects on WAN loss don't look "online".
        /// </summary>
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
            try
            {
                using (Ping ping = new Ping())
                {
                    if (ping.Send(gateway, 1000).Status == IPStatus.Success) return true;
                }
            }
            catch { }

            if (gateway.AddressFamily == AddressFamily.InterNetwork)
            {
                try
                {
                    // Many routers ignore ICMP. An ARP reply still proves the link to the router works.
                    byte[] mac = new byte[6];
                    uint length = (uint)mac.Length;
                    uint destination = BitConverter.ToUInt32(gateway.GetAddressBytes(), 0);
                    if (SendARP(destination, 0, mac, ref length) == 0 && length > 0) return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>Internet is unreachable — figure out whether restarting Wi-Fi can actually help.</summary>
        private static Diagnosis Diagnose()
        {
            bool wifiUp = false;
            bool wiredUp = false;
            var wifiGateways = new List<IPAddress>();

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
                        if (gateways.Count > 0) wiredUp = true;
                        break;
                }
            }

            if (wifiUp && wifiGateways.Exists(IsGatewayReachable)) return Diagnosis.UpstreamViaWifi;  // router answers → modem/ISP
            if (!wifiUp && wiredUp) return Diagnosis.UpstreamViaWired;                               // on cable; kicking Wi-Fi can't help
            return Diagnosis.WifiProblem;                                                            // not associated / no gateway / router unreachable
        }

        private void RestartWifi()
        {
            Log("Restarting Wi-Fi adapters...");
            // Only adapters that are enabled: never turn on a Wi-Fi adapter the user disabled on purpose.
            string script = "Get-NetAdapter | Where-Object { $_.PhysicalMediaType -match '802.11' -and $_.Status -ne 'Disabled' -and $_.Status -ne 'Not Present' } | " +
                            "ForEach-Object { Disable-NetAdapter -Name $_.Name -Confirm:$false; Start-Sleep 5; Enable-NetAdapter -Name $_.Name -Confirm:$false }";
            try
            {
                var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + script + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                using (Process p = Process.Start(psi))
                {
                    if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } Log("Adapter restart timed out."); }
                }
                Log("Wi-Fi restarted. Waiting 20s for reconnection...");
                for (int i = 0; i < 20 && !stopping; i++) Thread.Sleep(1000);
            }
            catch (Exception ex)
            {
                Log("Failed to execute restart command: " + ex.Message);
            }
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
                s.ServiceVersion = AppInfo.Version;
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

                default:
                    response.Error = "Unknown command.";
                    break;
            }
            response.Status = Snapshot();
            return response;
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
                // A settings change is a deliberate user action: start fresh.
                isSleeping = false;
                consecutiveFailures = 0;
                state = config.IsEnabled ? (wasEnabled ? state : MonitorState.Starting) : MonitorState.Disabled;
            }
            pollTimer.Change(config.IsEnabled ? 2000 : Timeout.Infinite, config.CheckIntervalSeconds * 1000);
            Log(string.Format("Settings updated: enabled={0}, interval={1}s, maxRetries={2}{3}, targets={4}",
                incoming.IsEnabled, incoming.CheckIntervalSeconds, incoming.UseMaxRetries ? "" : "(off) ", incoming.MaxRetries, string.Join(",", incoming.PingTargets.ToArray())));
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
            : this(handler, log, Names.PipeName)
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
            // Unblock threads waiting in WaitForConnection.
            foreach (Thread t in threads)
            {
                try { using (var c = new NamedPipeClientStream(".", pipeName)) c.Connect(300); } catch { }
            }
        }

        private void Loop()
        {
            var serializer = new JavaScriptSerializer();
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
            // Signed-in users may talk to the service but can't create competing server instances.
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(pipeName, PipeDirection.InOut, Instances, PipeTransmissionMode.Byte, PipeOptions.None, 4096, 4096, security);
        }
    }
}