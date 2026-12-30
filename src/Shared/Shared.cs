using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace KickFox
{
    public static class Names
    {
        public const string ServiceName = "KickFox";
        public const string ServiceDisplayName = "KickFox Network Monitor";
        public const string ServiceDescription = "Monitors internet connectivity and restarts the Wi-Fi adapter when the wireless link is stuck.";
        public const string PipeName = "KickFox.Control";
        /// <summary>Allows tests to isolate IPC from a live installed service via KICKFOX_PIPE_NAME.</summary>
        public static string EffectivePipeName
        {
            get
            {
                string over = Environment.GetEnvironmentVariable("KICKFOX_PIPE_NAME");
                if (!string.IsNullOrEmpty(over)) return over;
                return PipeName;
            }
        }
        public const string LegacyTaskName = "KickFox";          // v1.x scheduled task (removed on upgrade)
        public const string RunValueName = "KickFox";            // HKLM\...\Run entry for the tray app
        public const string TrayMutex = @"Local\KickFox.Tray";   // one tray per logon session
        public const string ShowSettingsEvent = @"Local\KickFox.ShowSettings";
    }

    public static class Paths
    {
        /// <summary>Machine-wide data (config + service log). Owned by the service. KICKFOX_DATA_DIR overrides it for testing.</summary>
        public static string DataDir
        {
            get
            {
                string over = Environment.GetEnvironmentVariable("KICKFOX_DATA_DIR");
                if (!string.IsNullOrEmpty(over)) return over;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KickFox");
            }
        }
        public static string ConfigFile { get { return Path.Combine(DataDir, "config.ini"); } }
        public static string MonitorLog { get { return Path.Combine(DataDir, "monitor_log.txt"); } }
        public static string UpdaterLog { get { return Path.Combine(DataDir, "updater_log.txt"); } }
        public static string TelemetrySamplesFile { get { return Path.Combine(DataDir, "telemetry_samples.tsv"); } }
        public static string TelemetryEventsFile { get { return Path.Combine(DataDir, "telemetry_events.tsv"); } }
        public static string DisabledAdaptersFile { get { return Path.Combine(DataDir, "disabled_adapters.txt"); } }
        /// <summary>Per-user data for the (non-elevated) tray app.</summary>
        public static string UserLog { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KickFox", "tray_log.txt"); } }
    }

    /// <summary>Single UI language decision for every KickFox executable: Traditional Chinese on zh-* systems, English otherwise.</summary>
    public static class L10n
    {
        private static readonly bool UseChinese = DetectChinese();

        private static bool DetectChinese()
        {
            string over = Environment.GetEnvironmentVariable("KICKFOX_LANG");
            if (!string.IsNullOrEmpty(over)) return over.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }

        public static string T(string english, string chinese) { return UseChinese ? chinese : english; }
    }

    public static class FileLog
    {
        private static readonly object Sync = new object();
        private const long MaxBytes = 1024 * 1024; // rotate at 1 MB, keep one ".old" generation

        public static void Append(string path, string message)
        {
            try
            {
                lock (Sync)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > MaxBytes)
                    {
                        string old = path + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    File.AppendAllText(path, string.Format("{0:yyyy-MM-dd HH:mm:ss} - {1}{2}", DateTime.Now, message, Environment.NewLine));
                }
            }
            catch { }
        }
    }

    public class Config
    {
        public int CheckIntervalSeconds { get; set; }
        public bool UseMaxRetries { get; set; }
        public int MaxRetries { get; set; }
        public List<string> PingTargets { get; set; }
        public bool IsEnabled { get; set; }
        public int UpdateCheckDays { get; set; }
        public bool NotifyOnEvents { get; set; }

        public Config()
        {
            CheckIntervalSeconds = 60;
            UseMaxRetries = true;
            MaxRetries = 3;
            PingTargets = new List<string> { "8.8.8.8", "1.1.1.1", "168.95.1.1" };
            IsEnabled = true;
            UpdateCheckDays = 1;
            NotifyOnEvents = true;
        }

        private static readonly Regex HostPattern = new Regex(@"^[A-Za-z0-9][A-Za-z0-9.\-:]{0,252}$");

        /// <summary>Returns null when valid, otherwise an English reason (the service validates everything it receives).</summary>
        public string Validate()
        {
            if (CheckIntervalSeconds < 10 || CheckIntervalSeconds > 86400) return "Check interval must be between 10 and 86400 seconds.";
            if (MaxRetries < 0 || MaxRetries > 100) return "Max retries must be between 0 and 100.";
            if (UpdateCheckDays < 0 || UpdateCheckDays > 365) return "Update check interval must be between 0 and 365 days.";
            if (PingTargets == null || PingTargets.Count == 0) return "At least one ping target is required.";
            if (PingTargets.Count > 10) return "At most 10 ping targets are allowed.";
            foreach (string t in PingTargets)
            {
                if (t == null || !HostPattern.IsMatch(t.Trim())) return "Invalid ping target: " + t;
            }
            return null;
        }

        public static Config Load(string path)
        {
            var config = new Config();
            if (!File.Exists(path)) return config;
            foreach (string line in File.ReadAllLines(path))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();
                int i; bool b;
                switch (key)
                {
                    case "CheckIntervalSeconds": if (int.TryParse(value, out i)) config.CheckIntervalSeconds = i; break;
                    case "UseMaxRetries": if (bool.TryParse(value, out b)) config.UseMaxRetries = b; break;
                    case "MaxRetries": if (int.TryParse(value, out i)) config.MaxRetries = i; break;
                    case "IsEnabled": if (bool.TryParse(value, out b)) config.IsEnabled = b; break;
                    case "UpdateCheckDays": if (int.TryParse(value, out i)) config.UpdateCheckDays = i; break;
                    case "NotifyOnEvents": if (bool.TryParse(value, out b)) config.NotifyOnEvents = b; break;
                    case "PingTargets":
                        var targets = new List<string>();
                        foreach (string t in value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) targets.Add(t.Trim());
                        if (targets.Count > 0) config.PingTargets = targets;
                        break;
                }
            }
            if (config.Validate() != null) return new Config(); // corrupted file: fall back to defaults
            return config;
        }

        public void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var lines = new[]
            {
                "CheckIntervalSeconds=" + CheckIntervalSeconds,
                "UseMaxRetries=" + UseMaxRetries,
                "MaxRetries=" + MaxRetries,
                "IsEnabled=" + IsEnabled,
                "UpdateCheckDays=" + UpdateCheckDays,
                "NotifyOnEvents=" + NotifyOnEvents,
                "PingTargets=" + string.Join(",", PingTargets.ToArray())
            };
            string temp = path + ".tmp";
            File.WriteAllLines(temp, lines);
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }

        public Config Clone()
        {
            var c = (Config)MemberwiseClone();
            c.PingTargets = new List<string>(PingTargets);
            return c;
        }
    }

    /// <summary>What the service is doing right now. Sent to the tray, which turns it into localized text.</summary>
    public enum MonitorState { Starting, Checking, Online, Degraded, Kicking, UpstreamWifi, UpstreamWired, CaptivePortal, Sleeping, PausedTemp, Disabled, ResumeGrace }

    public class StatusSnapshot
    {
        public string State { get; set; }
        public bool IsEnabled { get; set; }
        public long PingMs { get; set; }
        public int Failures { get; set; }
        public int MaxRetries { get; set; }
        public bool UseMaxRetries { get; set; }
        public string LastChecked { get; set; }   // ISO 8601 or null
        public string SleepUntil { get; set; }    // ISO 8601 or null
        public string PausedUntil { get; set; }   // ISO 8601 or null
        public string ServiceVersion { get; set; }

        // Multi-dimensional live telemetry
        public string Ssid { get; set; }
        public string Bssid { get; set; }
        public string Band { get; set; }
        public int Channel { get; set; }
        public int RssiDbm { get; set; }
        public double RxMbps { get; set; }
        public double TxMbps { get; set; }
        public string PhyType { get; set; }
        public string GatewayIp { get; set; }
        public bool GatewayReachable { get; set; }
        public long GatewayPingMs { get; set; }
        public long ExternalPingMs { get; set; }
        public long JitterMs { get; set; }
        public int LossPct { get; set; }
        public long DnsMs { get; set; }
        public bool DnsHealthy { get; set; }
        public int TotalHeals { get; set; }
        public int WifiOutages { get; set; }
        public int IspOutages { get; set; }

        public StatusSnapshot()
        {
            GatewayPingMs = -1;
            ExternalPingMs = -1;
            DnsMs = -1;
            Ssid = "";
            Bssid = "";
            Band = "";
            PhyType = "";
            GatewayIp = "";
        }

        public MonitorState GetState()
        {
            try { return (MonitorState)Enum.Parse(typeof(MonitorState), State); }
            catch { return MonitorState.Starting; }
        }

        public static DateTime? ParseTime(string iso)
        {
            DateTime t;
            if (!string.IsNullOrEmpty(iso) && DateTime.TryParse(iso, null, DateTimeStyles.RoundtripKind, out t)) return t;
            return null;
        }
    }

    public class PipeRequest
    {
        public string Command { get; set; }   // status | getconfig | setconfig | checknow | gettelemetry | pause | healnow
        public Config Config { get; set; }
        public long SinceUnix { get; set; }
        public int MaxPoints { get; set; }
        public int PauseMinutes { get; set; }
    }

    public class PipeResponse
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
        public StatusSnapshot Status { get; set; }
        public Config Config { get; set; }
        public TelemetryPayload Telemetry { get; set; }
    }

    /// <summary>Client side of the tray &lt;-&gt; service channel. One JSON line per request and per response.</summary>
    public static class ControlClient
    {
        public static PipeResponse Send(PipeRequest request, int connectTimeoutMs)
        {
            return SendTo(Names.EffectivePipeName, request, connectTimeoutMs);
        }

        internal static PipeResponse SendTo(string pipeName, PipeRequest request, int connectTimeoutMs)
        {
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
            {
                pipe.Connect(connectTimeoutMs);
                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = 16 * 1024 * 1024;
                var encoding = new UTF8Encoding(false);
                var writer = new StreamWriter(pipe, encoding);
                writer.AutoFlush = true;
                var reader = new StreamReader(pipe, encoding);
                writer.WriteLine(serializer.Serialize(request));
                string line = reader.ReadLine();
                if (line == null) throw new IOException("The KickFox service closed the connection.");
                return serializer.Deserialize<PipeResponse>(line);
            }
        }

        public static PipeResponse Send(string command, int connectTimeoutMs)
        {
            var request = new PipeRequest();
            request.Command = command;
            return Send(request, connectTimeoutMs);
        }
    }
}