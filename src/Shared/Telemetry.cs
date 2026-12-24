using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace KickFox
{
    public class TelemetrySample
    {
        public long T { get; set; }          // Unix epoch seconds (UTC)
        public string State { get; set; }
        public long GwMs { get; set; }       // -1 if unreachable / none
        public long ExtMs { get; set; }      // -1 if unreachable
        public long DnsMs { get; set; }      // -1 if failed
        public int Loss { get; set; }        // 0..100
        public int Rssi { get; set; }        // dBm (0 if not Wi-Fi)
        public double RxMbps { get; set; }
        public string Band { get; set; }
        public int Ch { get; set; }
        public string Ssid { get; set; }

        public TelemetrySample()
        {
            State = "";
            GwMs = -1;
            ExtMs = -1;
            DnsMs = -1;
            Band = "";
            Ssid = "";
        }
    }

    public class TelemetryEvent
    {
        public long T { get; set; }
        public string Kind { get; set; }     // ServiceStart | Recovered | HealL1 | HealL2 | HealL3 | WifiOutage | IspOutage | CaptivePortal | GuardSuppressed | MaxRetriesSleep | ManualPause
        public int Level { get; set; }       // 0=info, 1=L1/notice, 2=L2/warn, 3=L3/critical
        public int DurationMs { get; set; }
        public string Ssid { get; set; }
        public int Rssi { get; set; }
        public string MsgEn { get; set; }
        public string MsgZh { get; set; }

        public TelemetryEvent()
        {
            Kind = "";
            Ssid = "";
            MsgEn = "";
            MsgZh = "";
        }
    }

    public class TelemetrySummary
    {
        public int SampleCount { get; set; }
        public double UptimePct { get; set; }
        public double AvgGwMs { get; set; }
        public double AvgExtMs { get; set; }
        public long P95ExtMs { get; set; }
        public double AvgJitterMs { get; set; }
        public int AvgRssiDbm { get; set; }
        public int WifiOutages { get; set; }
        public int IspOutages { get; set; }
        public int TotalHeals { get; set; }
    }

    public class TelemetryPayload
    {
        public List<TelemetrySample> Samples { get; set; }
        public List<TelemetryEvent> Events { get; set; }
        public TelemetrySummary Summary { get; set; }
        public long ServerUnix { get; set; }

        public TelemetryPayload()
        {
            Samples = new List<TelemetrySample>();
            Events = new List<TelemetryEvent>();
            Summary = new TelemetrySummary();
        }
    }

    /// <summary>
    /// Bounded, thread-safe TSV ring-buffer blackbox storing up to 7 days of network telemetry
    /// and 500 structured diagnostic/self-healing events with zero external dependencies.
    /// </summary>
    public class TelemetryStore
    {
        public const long RetentionSeconds = 7L * 86400L;
        public const int MaxInMemorySamples = 10080;
        public const int CompactThresholdSamples = 11500;
        public const int MaxEvents = 500;
        public const int CompactThresholdEvents = 600;
        public const long MinPersistIntervalSeconds = 20;

        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string samplesPath;
        private readonly string eventsPath;
        private readonly object sync = new object();
        private readonly List<TelemetrySample> samples = new List<TelemetrySample>();
        private readonly List<TelemetryEvent> events = new List<TelemetryEvent>();
        private int sampleLinesWritten;
        private int eventLinesWritten;
        private long lastSamplePersistUnix;

        public int WifiOutagesCount { get; private set; }
        public int IspOutagesCount { get; private set; }
        public int TotalHealsCount { get; private set; }

        public TelemetryStore(string samplesPath, string eventsPath)
        {
            this.samplesPath = samplesPath;
            this.eventsPath = eventsPath;
        }

        public static long ToUnixSeconds(DateTime utc)
        {
            if (utc.Kind == DateTimeKind.Local) utc = utc.ToUniversalTime();
            else if (utc.Kind == DateTimeKind.Unspecified) utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
            return (long)(utc - UnixEpoch).TotalSeconds;
        }

        public static DateTime FromUnixSeconds(long seconds)
        {
            return UnixEpoch.AddSeconds(seconds);
        }

        public void LoadFromDisk()
        {
            long cutoff = ToUnixSeconds(DateTime.UtcNow) - RetentionSeconds;
            lock (sync)
            {
                samples.Clear();
                events.Clear();
                sampleLinesWritten = 0;
                eventLinesWritten = 0;
                lastSamplePersistUnix = 0;

                if (!string.IsNullOrEmpty(samplesPath) && File.Exists(samplesPath))
                {
                    try
                    {
                        foreach (string line in File.ReadAllLines(samplesPath, Utf8NoBom))
                        {
                            sampleLinesWritten++;
                            TelemetrySample s = ParseSample(line);
                            if (s != null && s.T >= cutoff) samples.Add(s);
                        }
                    }
                    catch { }
                    if (samples.Count > MaxInMemorySamples)
                    {
                        samples.RemoveRange(0, samples.Count - MaxInMemorySamples);
                    }
                    if (samples.Count > 0) lastSamplePersistUnix = samples[samples.Count - 1].T;
                    if (sampleLinesWritten > CompactThresholdSamples) CompactSamplesLocked();
                }

                if (!string.IsNullOrEmpty(eventsPath) && File.Exists(eventsPath))
                {
                    try
                    {
                        foreach (string line in File.ReadAllLines(eventsPath, Utf8NoBom))
                        {
                            eventLinesWritten++;
                            TelemetryEvent ev = ParseEvent(line);
                            if (ev != null && ev.T >= cutoff) events.Add(ev);
                        }
                    }
                    catch { }
                    if (events.Count > MaxEvents)
                    {
                        events.RemoveRange(0, events.Count - MaxEvents);
                    }
                    if (eventLinesWritten > CompactThresholdEvents) CompactEventsLocked();
                }

                RecalcEventCountersLocked();
            }
        }

        public void RecordSample(TelemetrySample sample, bool forcePersist)
        {
            if (sample == null) return;
            if (sample.T <= 0) sample.T = ToUnixSeconds(DateTime.UtcNow);
            long cutoff = sample.T - RetentionSeconds;

            lock (sync)
            {
                if (!forcePersist && lastSamplePersistUnix > 0 && (sample.T - lastSamplePersistUnix) < MinPersistIntervalSeconds)
                {
                    return;
                }

                samples.Add(sample);
                PruneSamplesLocked(cutoff);
                lastSamplePersistUnix = sample.T;

                if (!string.IsNullOrEmpty(samplesPath))
                {
                    try
                    {
                        string dir = Path.GetDirectoryName(samplesPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        File.AppendAllText(samplesPath, FormatSample(sample) + "\n", Utf8NoBom);
                        sampleLinesWritten++;
                        if (sampleLinesWritten >= CompactThresholdSamples) CompactSamplesLocked();
                    }
                    catch { }
                }
            }
        }

        public void RecordEvent(TelemetryEvent ev)
        {
            if (ev == null) return;
            if (ev.T <= 0) ev.T = ToUnixSeconds(DateTime.UtcNow);
            long cutoff = ev.T - RetentionSeconds;

            lock (sync)
            {
                events.Add(ev);
                PruneEventsLocked(cutoff);
                RecalcEventCountersLocked();

                if (!string.IsNullOrEmpty(eventsPath))
                {
                    try
                    {
                        string dir = Path.GetDirectoryName(eventsPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        File.AppendAllText(eventsPath, FormatEvent(ev) + "\n", Utf8NoBom);
                        eventLinesWritten++;
                        if (eventLinesWritten >= CompactThresholdEvents) CompactEventsLocked();
                    }
                    catch { }
                }
            }
        }

        public TelemetryPayload Query(long sinceUnix, int maxPoints, long summaryWindowSeconds)
        {
            long now = ToUnixSeconds(DateTime.UtcNow);
            long summaryCutoff = summaryWindowSeconds > 0 ? (now - summaryWindowSeconds) : 0;

            lock (sync)
            {
                var filteredSamples = new List<TelemetrySample>();
                var summarySamples = new List<TelemetrySample>();
                for (int i = 0; i < samples.Count; i++)
                {
                    TelemetrySample s = samples[i];
                    if (s.T >= sinceUnix) filteredSamples.Add(s);
                    if (s.T >= summaryCutoff) summarySamples.Add(s);
                }

                var filteredEvents = new List<TelemetryEvent>();
                var summaryEvents = new List<TelemetryEvent>();
                for (int i = 0; i < events.Count; i++)
                {
                    TelemetryEvent ev = events[i];
                    if (ev.T >= sinceUnix) filteredEvents.Add(ev);
                    if (ev.T >= summaryCutoff) summaryEvents.Add(ev);
                }

                var payload = new TelemetryPayload();
                payload.ServerUnix = now;
                payload.Samples = DownsamplePreservePeak(filteredSamples, maxPoints);
                payload.Events = filteredEvents;
                payload.Summary = ComputeSummary(summarySamples, summaryEvents);
                return payload;
            }
        }

        /// <summary>
        /// Bucket downsampling that preserves worst latency spikes, worst packet loss, and weakest non-zero RSSI
        /// so outages and jitter spikes never vanish on 24h / 7d charts.
        /// </summary>
        internal static List<TelemetrySample> DownsamplePreservePeak(List<TelemetrySample> source, int maxPoints)
        {
            if (maxPoints <= 0 || source.Count <= maxPoints)
            {
                var copy = new List<TelemetrySample>(source.Count);
                for (int i = 0; i < source.Count; i++) copy.Add(CloneSample(source[i]));
                return copy;
            }

            var result = new List<TelemetrySample>(maxPoints);
            double bucketSize = (double)source.Count / maxPoints;
            for (int b = 0; b < maxPoints; b++)
            {
                int start = (int)Math.Floor(b * bucketSize);
                int end = (int)Math.Floor((b + 1) * bucketSize);
                if (end <= start) end = Math.Min(start + 1, source.Count);
                if (start >= source.Count) break;

                TelemetrySample first = source[start];
                TelemetrySample agg = CloneSample(first);
                agg.T = source[start + (end - start) / 2].T;

                long maxGw = -1;
                long maxExt = -1;
                long maxDns = -1;
                bool anyExtOutage = false;
                bool anyGwOutage = false;
                int maxLoss = 0;
                int minRssi = 0;
                double minRx = first.RxMbps;
                string worstState = first.State;
                int worstRank = StateSeverity(first.State);

                for (int i = start; i < end; i++)
                {
                    TelemetrySample s = source[i];
                    if (s.GwMs >= 0 && s.GwMs > maxGw) maxGw = s.GwMs;
                    else if (s.GwMs < 0) anyGwOutage = true;

                    if (s.ExtMs >= 0 && s.ExtMs > maxExt) maxExt = s.ExtMs;
                    else if (s.ExtMs < 0) anyExtOutage = true;

                    if (s.DnsMs >= 0 && s.DnsMs > maxDns) maxDns = s.DnsMs;
                    if (s.Loss > maxLoss) maxLoss = s.Loss;
                    if (s.Rssi < 0 && (minRssi == 0 || s.Rssi < minRssi)) minRssi = s.Rssi;
                    if (s.RxMbps > 0 && (minRx <= 0 || s.RxMbps < minRx)) minRx = s.RxMbps;

                    int rank = StateSeverity(s.State);
                    if (rank > worstRank)
                    {
                        worstRank = rank;
                        worstState = s.State;
                        agg.Band = s.Band;
                        agg.Ch = s.Ch;
                        agg.Ssid = s.Ssid;
                    }
                }

                // Prefer showing an outage marker (-1) if the bucket contained an actual outage and no valid peak,
                // or if worstState is explicitly an outage state.
                agg.GwMs = (anyGwOutage && maxGw < 0) ? -1 : maxGw;
                agg.ExtMs = (IsOutageState(worstState) || (anyExtOutage && maxExt < 0)) ? -1 : maxExt;
                agg.DnsMs = maxDns;
                agg.Loss = maxLoss;
                agg.Rssi = minRssi;
                agg.RxMbps = minRx;
                agg.State = worstState;
                result.Add(agg);
            }
            return result;
        }

        private static bool IsOutageState(string state)
        {
            return state == "Kicking" || state == "UpstreamWifi" || state == "UpstreamWired" || state == "Sleeping";
        }

        private static int StateSeverity(string state)
        {
            if (state == "Kicking" || state == "Sleeping") return 6;
            if (state == "UpstreamWifi" || state == "UpstreamWired") return 5;
            if (state == "CaptivePortal") return 4;
            if (state == "Degraded") return 3;
            if (state == "Online") return 2;
            if (state == "ResumeGrace" || state == "Checking" || state == "Starting") return 1;
            return 0;
        }

        internal static TelemetrySummary ComputeSummary(List<TelemetrySample> sampleList, List<TelemetryEvent> eventList)
        {
            var summary = new TelemetrySummary();
            summary.SampleCount = sampleList.Count;

            int monitoredCount = 0;
            int upCount = 0;
            double gwSum = 0; int gwCount = 0;
            double extSum = 0; int extCount = 0;
            double rssiSum = 0; int rssiCount = 0;
            double jitterSum = 0; int jitterCount = 0;
            long prevExt = -1;
            var extValues = new List<long>();

            for (int i = 0; i < sampleList.Count; i++)
            {
                TelemetrySample s = sampleList[i];
                bool paused = s.State == "Disabled" || s.State == "PausedTemp" || s.State == "ResumeGrace";
                if (!paused)
                {
                    monitoredCount++;
                    if (s.ExtMs >= 0 || s.State == "Online" || s.State == "Degraded") upCount++;
                }

                if (s.GwMs >= 0) { gwSum += s.GwMs; gwCount++; }
                if (s.ExtMs >= 0)
                {
                    extSum += s.ExtMs;
                    extCount++;
                    extValues.Add(s.ExtMs);
                    if (prevExt >= 0)
                    {
                        jitterSum += Math.Abs(s.ExtMs - prevExt);
                        jitterCount++;
                    }
                    prevExt = s.ExtMs;
                }
                else
                {
                    prevExt = -1;
                }
                if (s.Rssi < 0) { rssiSum += s.Rssi; rssiCount++; }
            }

            summary.UptimePct = monitoredCount > 0 ? Math.Round(upCount * 100.0 / monitoredCount, 2) : 100.0;
            summary.AvgGwMs = gwCount > 0 ? Math.Round(gwSum / gwCount, 1) : 0;
            summary.AvgExtMs = extCount > 0 ? Math.Round(extSum / extCount, 1) : 0;
            summary.AvgJitterMs = jitterCount > 0 ? Math.Round(jitterSum / jitterCount, 1) : 0;
            summary.AvgRssiDbm = rssiCount > 0 ? (int)Math.Round(rssiSum / rssiCount) : 0;

            if (extValues.Count > 0)
            {
                extValues.Sort();
                int idx = (int)Math.Ceiling(0.95 * extValues.Count) - 1;
                if (idx < 0) idx = 0;
                if (idx >= extValues.Count) idx = extValues.Count - 1;
                summary.P95ExtMs = extValues[idx];
            }

            for (int i = 0; i < eventList.Count; i++)
            {
                string k = eventList[i].Kind ?? "";
                if (k == "WifiOutage") summary.WifiOutages++;
                else if (k == "IspOutage") summary.IspOutages++;
                else if (k.StartsWith("HealL", StringComparison.Ordinal)) summary.TotalHeals++;
            }

            return summary;
        }

        private void PruneSamplesLocked(long cutoff)
        {
            int removeBefore = 0;
            while (removeBefore < samples.Count && samples[removeBefore].T < cutoff) removeBefore++;
            if (removeBefore > 0) samples.RemoveRange(0, removeBefore);
            if (samples.Count > MaxInMemorySamples) samples.RemoveRange(0, samples.Count - MaxInMemorySamples);
        }

        private void PruneEventsLocked(long cutoff)
        {
            int removeBefore = 0;
            while (removeBefore < events.Count && events[removeBefore].T < cutoff) removeBefore++;
            if (removeBefore > 0) events.RemoveRange(0, removeBefore);
            if (events.Count > MaxEvents) events.RemoveRange(0, events.Count - MaxEvents);
        }

        private void RecalcEventCountersLocked()
        {
            int wifiOut = 0, ispOut = 0, heals = 0;
            for (int i = 0; i < events.Count; i++)
            {
                string k = events[i].Kind ?? "";
                if (k == "WifiOutage") wifiOut++;
                else if (k == "IspOutage") ispOut++;
                else if (k.StartsWith("HealL", StringComparison.Ordinal)) heals++;
            }
            WifiOutagesCount = wifiOut;
            IspOutagesCount = ispOut;
            TotalHealsCount = heals;
        }

        private void CompactSamplesLocked()
        {
            if (string.IsNullOrEmpty(samplesPath)) return;
            try
            {
                string dir = Path.GetDirectoryName(samplesPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = samplesPath + ".tmp";
                var sb = new StringBuilder(samples.Count * 48);
                for (int i = 0; i < samples.Count; i++)
                {
                    sb.Append(FormatSample(samples[i])).Append('\n');
                }
                File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
                if (File.Exists(samplesPath)) File.Delete(samplesPath);
                File.Move(tmp, samplesPath);
                sampleLinesWritten = samples.Count;
            }
            catch { }
        }

        private void CompactEventsLocked()
        {
            if (string.IsNullOrEmpty(eventsPath)) return;
            try
            {
                string dir = Path.GetDirectoryName(eventsPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = eventsPath + ".tmp";
                var sb = new StringBuilder(events.Count * 96);
                for (int i = 0; i < events.Count; i++)
                {
                    sb.Append(FormatEvent(events[i])).Append('\n');
                }
                File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
                if (File.Exists(eventsPath)) File.Delete(eventsPath);
                File.Move(tmp, eventsPath);
                eventLinesWritten = events.Count;
            }
            catch { }
        }

        private static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string FormatSample(TelemetrySample s)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\t{3}\t{4}\t{5}\t{6}\t{7:0.#}\t{8}\t{9}\t{10}",
                s.T, Sanitize(s.State), s.GwMs, s.ExtMs, s.DnsMs, s.Loss, s.Rssi, s.RxMbps, Sanitize(s.Band), s.Ch, Sanitize(s.Ssid));
        }

        private static TelemetrySample ParseSample(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string[] p = line.Split('\t');
            if (p.Length < 11) return null;
            long t, gw, ext, dns;
            int loss, rssi, ch;
            double rx;
            if (!long.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out t)) return null;
            if (!long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out gw)) return null;
            if (!long.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out ext)) return null;
            if (!long.TryParse(p[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out dns)) return null;
            if (!int.TryParse(p[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out loss)) return null;
            if (!int.TryParse(p[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out rssi)) return null;
            if (!double.TryParse(p[7], NumberStyles.Float, CultureInfo.InvariantCulture, out rx)) rx = 0;
            if (!int.TryParse(p[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out ch)) ch = 0;

            var s = new TelemetrySample();
            s.T = t;
            s.State = p[1];
            s.GwMs = gw;
            s.ExtMs = ext;
            s.DnsMs = dns;
            s.Loss = loss;
            s.Rssi = rssi;
            s.RxMbps = rx;
            s.Band = p[8];
            s.Ch = ch;
            s.Ssid = p[10];
            return s;
        }

        private static string FormatEvent(TelemetryEvent e)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\t{3}\t{4}\t{5}\t{6}\t{7}",
                e.T, Sanitize(e.Kind), e.Level, e.DurationMs, Sanitize(e.Ssid), e.Rssi, Sanitize(e.MsgEn), Sanitize(e.MsgZh));
        }

        private static TelemetryEvent ParseEvent(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string[] p = line.Split('\t');
            if (p.Length < 8) return null;
            long t;
            int lvl, dur, rssi;
            if (!long.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out t)) return null;
            if (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out lvl)) lvl = 0;
            if (!int.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out dur)) dur = 0;
            if (!int.TryParse(p[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out rssi)) rssi = 0;

            var e = new TelemetryEvent();
            e.T = t;
            e.Kind = p[1];
            e.Level = lvl;
            e.DurationMs = dur;
            e.Ssid = p[4];
            e.Rssi = rssi;
            e.MsgEn = p[6];
            e.MsgZh = p[7];
            return e;
        }

        private static TelemetrySample CloneSample(TelemetrySample s)
        {
            var c = new TelemetrySample();
            c.T = s.T;
            c.State = s.State;
            c.GwMs = s.GwMs;
            c.ExtMs = s.ExtMs;
            c.DnsMs = s.DnsMs;
            c.Loss = s.Loss;
            c.Rssi = s.Rssi;
            c.RxMbps = s.RxMbps;
            c.Band = s.Band;
            c.Ch = s.Ch;
            c.Ssid = s.Ssid;
            return c;
        }
    }
}
