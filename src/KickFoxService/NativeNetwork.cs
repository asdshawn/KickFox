using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace KickFox
{
    public class WifiLinkInfo
    {
        public Guid InterfaceGuid { get; set; }
        public string InterfaceDescription { get; set; }
        public string ProfileName { get; set; }
        public string Ssid { get; set; }
        public string Bssid { get; set; }
        public int SignalQuality { get; set; }
        public int RssiDbm { get; set; }
        public string Band { get; set; }
        public int Channel { get; set; }
        public string PhyType { get; set; }
        public double RxMbps { get; set; }
        public double TxMbps { get; set; }
        public string BestSameSsidBssid { get; set; }
        public int BestSameSsidRssiDbm { get; set; }

        public WifiLinkInfo()
        {
            InterfaceDescription = "";
            ProfileName = "";
            Ssid = "";
            Bssid = "";
            Band = "";
            PhyType = "";
            BestSameSsidBssid = "";
        }
    }

    /// <summary>Native wlanapi.dll wrapper: passive beacon-cache telemetry + fast L2 soft reconnect.</summary>
    internal static class WlanHelper
    {
        private const int WlanIntfOpcodeCurrentConnection = 7;
        private const int WlanInterfaceStateConnected = 1;

        [DllImport("wlanapi.dll")]
        private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanQueryInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid, int opCode, IntPtr pReserved, out uint pdwDataSize, out IntPtr ppData, out int pWlanOpcodeValueType);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanGetNetworkBssList(IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pDot11Ssid, int dot11BssType, bool bSecurityEnabled, IntPtr pReserved, out IntPtr ppWlanBssList);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanDisconnect(IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern uint WlanConnect(IntPtr hClientHandle, ref Guid pInterfaceGuid, ref WLAN_CONNECTION_PARAMETERS pConnectionParameters, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr pMemory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_INTERFACE_INFO
        {
            public Guid InterfaceGuid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strInterfaceDescription;
            public int isState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DOT11_SSID
        {
            public uint uSSIDLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] ucSSID;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WLAN_ASSOCIATION_ATTRIBUTES
        {
            public DOT11_SSID dot11Ssid;
            public int dot11BssType;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public byte[] dot11Bssid;
            public int dot11PhyType;
            public uint uDot11PhyIndex;
            public uint wlanSignalQuality;
            public uint ulRxRate;
            public uint ulTxRate;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_CONNECTION_ATTRIBUTES
        {
            public int isState;
            public int wlanConnectionMode;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strProfileName;
            public WLAN_ASSOCIATION_ATTRIBUTES wlanAssociationAttributes;
            public int bSecurityEnabled;
            public int oneXEnabled;
            public int dot11AuthAlgorithm;
            public int dot11CipherAlgorithm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WLAN_BSS_ENTRY
        {
            public DOT11_SSID dot11Ssid;
            public uint uPhyId;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public byte[] dot11Bssid;
            public int dot11BssType;
            public int dot11BssPhyType;
            public int lRssi;
            public uint uLinkQuality;
            public byte bInRegDomain;
            public ushort usBeaconPeriod;
            public ulong ullTimestamp;
            public ulong ullHostTimestamp;
            public ushort usCapabilityInformation;
            public uint ulChCenterFrequency;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public byte[] wlanRateSet;
            public uint ulIeOffset;
            public uint ulIeSize;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WLAN_CONNECTION_PARAMETERS
        {
            public int wlanConnectionMode;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string strProfile;
            public IntPtr pDot11Ssid;
            public IntPtr pDesiredBssidList;
            public int dot11BssType;
            public uint dwFlags;
        }

        public static WifiLinkInfo QueryCurrentWifi()
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                uint neg;
                if (WlanOpenHandle(2, IntPtr.Zero, out neg, out h) != 0) return null;

                IntPtr pList;
                if (WlanEnumInterfaces(h, IntPtr.Zero, out pList) != 0) return null;
                try
                {
                    int count = Marshal.ReadInt32(pList, 0);
                    int itemSize = Marshal.SizeOf(typeof(WLAN_INTERFACE_INFO));
                    long baseAddr = pList.ToInt64() + 8;

                    for (int i = 0; i < count; i++)
                    {
                        var info = (WLAN_INTERFACE_INFO)Marshal.PtrToStructure(new IntPtr(baseAddr + i * itemSize), typeof(WLAN_INTERFACE_INFO));
                        if (info.isState != WlanInterfaceStateConnected) continue;

                        Guid g = info.InterfaceGuid;
                        uint dataSize;
                        IntPtr pData;
                        int valType;
                        if (WlanQueryInterface(h, ref g, WlanIntfOpcodeCurrentConnection, IntPtr.Zero, out dataSize, out pData, out valType) != 0)
                            continue;

                        try
                        {
                            var ca = (WLAN_CONNECTION_ATTRIBUTES)Marshal.PtrToStructure(pData, typeof(WLAN_CONNECTION_ATTRIBUTES));
                            var assoc = ca.wlanAssociationAttributes;
                            var link = new WifiLinkInfo();
                            link.InterfaceGuid = g;
                            link.InterfaceDescription = info.strInterfaceDescription ?? "";
                            link.ProfileName = ca.strProfileName ?? "";
                            link.Ssid = DecodeSsid(assoc.dot11Ssid);
                            link.Bssid = FormatBssid(assoc.dot11Bssid);
                            link.SignalQuality = (int)assoc.wlanSignalQuality;
                            link.RssiDbm = -100 + (int)(assoc.wlanSignalQuality / 2); // fallback estimate if absent from BSS cache
                            link.PhyType = MapPhyType(assoc.dot11PhyType);
                            link.RxMbps = Math.Round(assoc.ulRxRate / 1000.0, 1);
                            link.TxMbps = Math.Round(assoc.ulTxRate / 1000.0, 1);

                            EnrichFromBssCache(h, ref g, link);
                            return link;
                        }
                        finally
                        {
                            WlanFreeMemory(pData);
                        }
                    }
                }
                finally
                {
                    WlanFreeMemory(pList);
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch { }
            finally
            {
                if (h != IntPtr.Zero)
                {
                    try { WlanCloseHandle(h, IntPtr.Zero); } catch { }
                }
            }
            return null;
        }

        // Reads the driver's already-cached beacon list WITHOUT calling WlanScan(), avoiding off-channel latency spikes.
        private static void EnrichFromBssCache(IntPtr h, ref Guid g, WifiLinkInfo link)
        {
            IntPtr pBss;
            if (WlanGetNetworkBssList(h, ref g, IntPtr.Zero, 3, false, IntPtr.Zero, out pBss) != 0) return;
            try
            {
                uint num = (uint)Marshal.ReadInt32(pBss, 4);
                int entrySize = Marshal.SizeOf(typeof(WLAN_BSS_ENTRY));
                long entryAddr = pBss.ToInt64() + 8;

                int bestRssi = -1000;
                string bestBssid = "";
                for (int b = 0; b < num; b++)
                {
                    var e = (WLAN_BSS_ENTRY)Marshal.PtrToStructure(new IntPtr(entryAddr + b * entrySize), typeof(WLAN_BSS_ENTRY));
                    string bssid = FormatBssid(e.dot11Bssid);
                    string ssid = DecodeSsid(e.dot11Ssid);

                    if (bssid.Equals(link.Bssid, StringComparison.OrdinalIgnoreCase))
                    {
                        link.RssiDbm = e.lRssi;
                        link.Band = FreqToBand(e.ulChCenterFrequency);
                        link.Channel = FreqToChannel(e.ulChCenterFrequency);
                        string iePhy = DetectHigherPhyFromIes(entryAddr + b * entrySize, e.ulIeOffset, e.ulIeSize);
                        if (!string.IsNullOrEmpty(iePhy)) link.PhyType = iePhy;
                    }

                    if (!string.IsNullOrEmpty(link.Ssid) && ssid == link.Ssid && e.lRssi < 0 && e.lRssi > bestRssi)
                    {
                        bestRssi = e.lRssi;
                        bestBssid = bssid;
                    }
                }

                if (bestRssi > -1000)
                {
                    link.BestSameSsidBssid = bestBssid;
                    link.BestSameSsidRssiDbm = bestRssi;
                }
            }
            finally
            {
                WlanFreeMemory(pBss);
            }
        }

        private static string DetectHigherPhyFromIes(long entryPtr, uint ieOffset, uint ieSize)
        {
            if (ieSize == 0 || ieSize > 4096) return "";
            try
            {
                byte[] ies = new byte[ieSize];
                Marshal.Copy(new IntPtr(entryPtr + ieOffset), ies, 0, (int)ieSize);
                bool hasHe = false;
                bool hasEht = false;
                int i = 0;
                while (i + 2 <= ies.Length)
                {
                    byte id = ies[i];
                    int len = ies[i + 1];
                    if (i + 2 + len > ies.Length) break;
                    if (id == 255 && len >= 1)
                    {
                        byte extId = ies[i + 2];
                        if (extId == 106) hasEht = true;
                        else if (extId == 36) hasHe = true;
                    }
                    i += 2 + len;
                }
                if (hasEht) return "Wi-Fi 7";
                if (hasHe) return "Wi-Fi 6";
            }
            catch { }
            return "";
        }

        public static bool SoftReconnect(Guid interfaceGuid, string profileName)
        {
            if (interfaceGuid == Guid.Empty || string.IsNullOrEmpty(profileName)) return false;
            IntPtr h = IntPtr.Zero;
            try
            {
                uint neg;
                if (WlanOpenHandle(2, IntPtr.Zero, out neg, out h) != 0) return false;
                WlanDisconnect(h, ref interfaceGuid, IntPtr.Zero);
                Thread.Sleep(1500);

                var cp = new WLAN_CONNECTION_PARAMETERS();
                cp.wlanConnectionMode = 0; // wlan_connection_mode_profile
                cp.strProfile = profileName;
                cp.pDot11Ssid = IntPtr.Zero;
                cp.pDesiredBssidList = IntPtr.Zero;
                cp.dot11BssType = 1; // dot11_BSS_type_infrastructure
                cp.dwFlags = 0;

                return WlanConnect(h, ref interfaceGuid, ref cp, IntPtr.Zero) == 0;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch { }
            finally
            {
                if (h != IntPtr.Zero)
                {
                    try { WlanCloseHandle(h, IntPtr.Zero); } catch { }
                }
            }
            return false;
        }

        private static string DecodeSsid(DOT11_SSID ssid)
        {
            if (ssid.ucSSID == null || ssid.uSSIDLength == 0 || ssid.uSSIDLength > 32) return "";
            return Encoding.UTF8.GetString(ssid.ucSSID, 0, (int)ssid.uSSIDLength);
        }

        private static string FormatBssid(byte[] mac)
        {
            if (mac == null || mac.Length < 6) return "";
            return BitConverter.ToString(mac, 0, 6).Replace('-', ':').ToLowerInvariant();
        }

        private static string FreqToBand(uint khz)
        {
            int mhz = (int)(khz / 1000);
            if (mhz <= 0) return "";
            if (mhz < 3000) return "2.4G";
            if (mhz < 5925) return "5G";
            return "6G";
        }

        private static int FreqToChannel(uint khz)
        {
            int mhz = (int)(khz / 1000);
            if (mhz == 2484) return 14;
            if (mhz >= 2412 && mhz <= 2472) return (mhz - 2407) / 5;
            if (mhz >= 5000 && mhz <= 5900) return (mhz - 5000) / 5;
            if (mhz >= 5955 && mhz <= 7115) return (mhz - 5950) / 5;
            return 0;
        }

        private static string MapPhyType(int phy)
        {
            switch (phy)
            {
                case 4: return "802.11a";
                case 5: return "802.11b";
                case 6: return "802.11g";
                case 7: return "802.11n";
                case 8: return "802.11ac";
                case 9: return "802.11ad";
                case 10: return "Wi-Fi 6";
                case 11: return "Wi-Fi 7";
                default: return "802.11";
            }
        }
    }

    /// <summary>Native DNS flush, raw UDP/53 latency probe, and NCSI captive portal detector.</summary>
    internal static class DnsAndPortalProbe
    {
        public const string DefaultNcsiUrl = "http://www.msftconnecttest.com/connecttest.txt";
        private const string ExpectedNcsiBody = "Microsoft Connect Test";

        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
        private static extern uint DnsFlushResolverCacheNative();

        public static bool FlushDnsCache()
        {
            try
            {
                return DnsFlushResolverCacheNative() != 0;
            }
            catch
            {
                return false;
            }
        }

        internal static byte[] BuildDnsQuery(ushort id, string domain)
        {
            var buf = new List<byte>();
            buf.Add((byte)(id >> 8));
            buf.Add((byte)(id & 0xFF));
            buf.Add(0x01); buf.Add(0x00); // standard query, recursion desired
            buf.Add(0x00); buf.Add(0x01); // QDCOUNT = 1
            buf.Add(0x00); buf.Add(0x00); // ANCOUNT
            buf.Add(0x00); buf.Add(0x00); // NSCOUNT
            buf.Add(0x00); buf.Add(0x00); // ARCOUNT
            foreach (string label in domain.Split('.'))
            {
                byte[] lb = Encoding.ASCII.GetBytes(label);
                buf.Add((byte)lb.Length);
                buf.AddRange(lb);
            }
            buf.Add(0x00);
            buf.Add(0x00); buf.Add(0x01); // QTYPE = A
            buf.Add(0x00); buf.Add(0x01); // QCLASS = IN
            return buf.ToArray();
        }

        internal static bool ProbeUdpDns(IPEndPoint server, string domain, int timeoutMs, out long elapsedMs)
        {
            elapsedMs = -1;
            if (server == null || string.IsNullOrEmpty(domain)) return false;
            ushort txId = (ushort)(new Random().Next(1, 65000));
            byte[] query = BuildDnsQuery(txId, domain);
            using (var udp = new UdpClient(server.AddressFamily))
            {
                udp.Client.ReceiveTimeout = timeoutMs;
                var sw = Stopwatch.StartNew();
                try
                {
                    udp.Send(query, query.Length, server);
                    var remote = new IPEndPoint(server.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                    byte[] resp = udp.Receive(ref remote);
                    sw.Stop();
                    if (resp != null && resp.Length >= 12 &&
                        resp[0] == (byte)(txId >> 8) && resp[1] == (byte)(txId & 0xFF) &&
                        (resp[3] & 0x0F) != 2) // reject SERVFAIL
                    {
                        elapsedMs = sw.ElapsedMilliseconds;
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        public static bool ProbeSystemDns(out long dnsMs)
        {
            return ProbeSystemDns("www.msftconnecttest.com", out dnsMs);
        }

        public static bool ProbeSystemDns(string domain, out long dnsMs)
        {
            dnsMs = -1;
            IPAddress primaryDns = FindPrimaryIpv4Dns();
            if (primaryDns != null)
            {
                if (ProbeUdpDns(new IPEndPoint(primaryDns, 53), domain, 1500, out dnsMs)) return true;
            }

            // Fallback when UDP/53 is blocked or routed via DoH/proxy: time the OS resolver directly.
            var sw = Stopwatch.StartNew();
            try
            {
                IPAddress[] addrs = Dns.GetHostAddresses(domain);
                sw.Stop();
                if (addrs != null && addrs.Length > 0)
                {
                    dnsMs = sw.ElapsedMilliseconds;
                    return true;
                }
            }
            catch { }
            dnsMs = -1;
            return false;
        }

        private static IPAddress FindPrimaryIpv4Dns()
        {
            try
            {
                IPAddress fallback = null;
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || MonitorEngine.IsVirtualAdapter(ni)) continue;
                    IPInterfaceProperties props = ni.GetIPProperties();
                    bool hasGateway = false;
                    foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any))
                        {
                            hasGateway = true;
                            break;
                        }
                    }
                    foreach (IPAddress dns in props.DnsAddresses)
                    {
                        if (dns.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(dns))
                        {
                            if (hasGateway) return dns;
                            if (fallback == null) fallback = dns;
                        }
                    }
                }
                return fallback;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Detects HTTP redirects or modified response bodies typical of hotel/campus Wi-Fi login pages.</summary>
        internal static bool IsCaptivePortal(string url, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.AllowAutoRedirect = false;
                req.Proxy = null;
                req.KeepAlive = false;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "Microsoft NCSI";

                HttpWebResponse resp = null;
                try
                {
                    resp = (HttpWebResponse)req.GetResponse();
                }
                catch (WebException wex)
                {
                    resp = wex.Response as HttpWebResponse;
                    if (resp == null) return false; // timeout / unreachable -> genuine outage, not portal
                }

                using (resp)
                {
                    int code = (int)resp.StatusCode;
                    if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308 || code == 511)
                    {
                        return true;
                    }
                    if (code == 200)
                    {
                        using (Stream stream = resp.GetResponseStream())
                        using (var reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            char[] buf = new char[256];
                            int read = reader.Read(buf, 0, buf.Length);
                            string body = new string(buf, 0, Math.Max(0, read)).Trim();
                            return !body.Equals(ExpectedNcsiBody, StringComparison.Ordinal);
                        }
                    }
                }
            }
            catch { }
            return false;
        }
    }

    /// <summary>In-process WMI MSFT_NetAdapter hard restarter (zero powershell.exe dependency).</summary>
    internal static class AdapterRestarter
    {
        public static int HardRestartPhysicalWifiAdapters(Action<string> log, Func<bool> isStopping)
        {
            int restarted = 0;
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"ROOT\StandardCimv2", "SELECT * FROM MSFT_NetAdapter"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        using (mo)
                        {
                            if (!ShouldRestartAdapter(mo)) continue;
                            string name = Convert.ToString(mo["Name"]);
                            try
                            {
                                log("Disabling Wi-Fi adapter (WMI): " + name);
                                mo.InvokeMethod("Disable", null);
                                WaitMs(4000, isStopping);
                                log("Enabling Wi-Fi adapter (WMI): " + name);
                                mo.InvokeMethod("Enable", null);
                                restarted++;
                            }
                            catch (Exception ex)
                            {
                                log("WMI adapter restart failed for " + name + ": " + ex.Message);
                            }
                        }
                    }
                }
                return restarted;
            }
            catch (Exception ex)
            {
                log("WMI MSFT_NetAdapter query failed (" + ex.Message + "), falling back to netsh.");
                return FallbackNetshRestart(log, isStopping);
            }
        }

        private static bool ShouldRestartAdapter(ManagementObject mo)
        {
            int media = mo["NdisPhysicalMedium"] == null ? 0 : Convert.ToInt32(mo["NdisPhysicalMedium"]);
            if (media != 9 && media != 1) return false; // 9 = Native 802.11, 1 = Wireless LAN

            bool isVirtual = mo["Virtual"] != null && Convert.ToBoolean(mo["Virtual"]);
            if (isVirtual) return false;

            // InterfaceAdminStatus == 1 means enabled by user. Never turn on an adapter the user disabled on purpose.
            int adminStatus = mo["InterfaceAdminStatus"] == null ? 0 : Convert.ToInt32(mo["InterfaceAdminStatus"]);
            if (adminStatus != 1) return false;

            int state = mo["State"] == null ? 0 : Convert.ToInt32(mo["State"]);
            if (state == 3) return false; // Not Present
            return true;
        }

        private static int FallbackNetshRestart(Action<string> log, Func<bool> isStopping)
        {
            int restarted = 0;
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 || MonitorEngine.IsVirtualAdapter(ni)) continue;
                if (ni.OperationalStatus == OperationalStatus.NotPresent || ni.OperationalStatus == OperationalStatus.LowerLayerDown) continue;
                string name = ni.Name;
                if (string.IsNullOrEmpty(name)) continue;
                log("Restarting Wi-Fi adapter (netsh): " + name);
                RunNetsh("interface set interface name=\"" + name.Replace("\"", "") + "\" admin=disabled");
                WaitMs(4000, isStopping);
                RunNetsh("interface set interface name=\"" + name.Replace("\"", "") + "\" admin=enabled");
                restarted++;
            }
            return restarted;
        }

        private static void RunNetsh(string args)
        {
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                using (Process p = Process.Start(psi)) p.WaitForExit(30000);
            }
            catch { }
        }

        private static void WaitMs(int ms, Func<bool> isStopping)
        {
            int step = 250;
            for (int elapsed = 0; elapsed < ms; elapsed += step)
            {
                if (isStopping != null && isStopping()) return;
                Thread.Sleep(Math.Min(step, ms - elapsed));
            }
        }
    }

    /// <summary>Safety guards preventing disruptive restarts during mobile hotspot sharing or active calls/gaming.</summary>
    internal static class ProtectionGuard
    {
        public static bool IsMobileHotspotActive()
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    string text = ((ni.Description ?? "") + " " + (ni.Name ?? "")).ToLowerInvariant();
                    if (!text.Contains("wi-fi direct virtual") && !text.Contains("hosted")) continue;
                    foreach (UnicastIPAddressInformation addr in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                            addr.Address.ToString().StartsWith("192.168.137.", StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool IsRealtimeTrafficActive(int sampleMs)
        {
            try
            {
                long p0, b0, p1, b1;
                SampleWifiCounters(out p0, out b0);
                Thread.Sleep(sampleMs);
                SampleWifiCounters(out p1, out b1);
                double sec = Math.Max(0.1, sampleMs / 1000.0);
                double pktPerSec = (p1 - p0) / sec;
                double kbPerSec = (b1 - b0) / 1024.0 / sec;
                return pktPerSec >= 30.0 || kbPerSec >= 32.0;
            }
            catch
            {
                return false;
            }
        }

        private static void SampleWifiCounters(out long packets, out long bytes)
        {
            packets = 0;
            bytes = 0;
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
                if (MonitorEngine.IsVirtualAdapter(ni)) continue;
                IPv4InterfaceStatistics stats = ni.GetIPv4Statistics();
                packets += stats.UnicastPacketsReceived + stats.UnicastPacketsSent;
                bytes += stats.BytesReceived + stats.BytesSent;
            }
        }
    }
}
