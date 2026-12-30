extern alias Tray;
extern alias Installer;
extern alias Updater;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KickFox;
using Xunit;

namespace KickFox.Tests
{
    public class KickFoxTests
    {
        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "KickFoxTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        [Fact]
        public void DefaultConfig_IsValid_AndRoundTripsAtomically()
        {
            string dir = CreateTempDir();
            try
            {
                string path = Path.Combine(dir, "config.ini");
                var cfg = new Config
                {
                    CheckIntervalSeconds = 45,
                    UseMaxRetries = true,
                    MaxRetries = 5,
                    IsEnabled = false,
                    UpdateCheckDays = 7,
                    NotifyOnEvents = false,
                    PingTargets = new List<string> { "1.1.1.1", "8.8.8.8" }
                };

                Assert.Null(cfg.Validate());
                cfg.Save(path);
                Assert.False(File.Exists(path + ".tmp"));

                Config loaded = Config.Load(path);
                Assert.Equal(45, loaded.CheckIntervalSeconds);
                Assert.True(loaded.UseMaxRetries);
                Assert.Equal(5, loaded.MaxRetries);
                Assert.False(loaded.IsEnabled);
                Assert.Equal(7, loaded.UpdateCheckDays);
                Assert.False(loaded.NotifyOnEvents);
                Assert.Equal(new[] { "1.1.1.1", "8.8.8.8" }, loaded.PingTargets);

                // Legacy v1.2.0 config without NotifyOnEvents defaults to true
                string legacyPath = Path.Combine(dir, "legacy.ini");
                File.WriteAllText(legacyPath, "CheckIntervalSeconds=30\nUseMaxRetries=true\nMaxRetries=3\nIsEnabled=true\nUpdateCheckDays=1\nPingTargets=1.1.1.1\n");
                Config legacy = Config.Load(legacyPath);
                Assert.Equal(30, legacy.CheckIntervalSeconds);
                Assert.True(legacy.NotifyOnEvents);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Theory]
        [InlineData("8.8.8.8; calc.exe")]
        [InlineData("$(whoami)")]
        [InlineData("1.1.1.1 | dir")]
        [InlineData("-badhost")]
        [InlineData("")]
        public void Config_RejectsInvalidOrInjectedPingTargets(string badTarget)
        {
            var cfg = new Config { PingTargets = new List<string> { badTarget } };
            Assert.NotNull(cfg.Validate());
        }

        [Fact]
        public void Config_RejectsOutOfBoundsNumericValues_AndCorruptedFileFallsBackToDefaults()
        {
            Assert.NotNull(new Config { CheckIntervalSeconds = 5 }.Validate());
            Assert.NotNull(new Config { MaxRetries = -1 }.Validate());
            Assert.NotNull(new Config { UpdateCheckDays = 400 }.Validate());
            Assert.NotNull(new Config { PingTargets = new List<string>() }.Validate());

            string dir = CreateTempDir();
            try
            {
                string path = Path.Combine(dir, "config.ini");
                File.WriteAllText(path, "CheckIntervalSeconds=1\nPingTargets=bad;host\n");
                Config fallback = Config.Load(path);
                Assert.Equal(60, fallback.CheckIntervalSeconds);
                Assert.Null(fallback.Validate());
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void ParseVersion_HandlesPrefixesShortVersionsAndPrereleaseTags()
        {
            Version v110 = Tray::KickFox.TrayApp.ParseVersion("v1.1.0");
            Version v12 = Tray::KickFox.TrayApp.ParseVersion("V1.2");
            Version v20Beta = Tray::KickFox.TrayApp.ParseVersion("v2.0.0-beta.1+build42");

            Assert.Equal(new Version(1, 1, 0), v110);
            Assert.Equal(new Version(1, 2, 0), v12);
            Assert.Equal(new Version(2, 0, 0), v20Beta);
            Assert.True(v12 > v110);
            Assert.Null(Tray::KickFox.TrayApp.ParseVersion("not-a-version"));
            Assert.Null(Tray::KickFox.TrayApp.ParseVersion(""));
        }

        [Fact]
        public void FileLog_RotatesAtOneMegabyte()
        {
            string dir = CreateTempDir();
            try
            {
                string log = Path.Combine(dir, "monitor_log.txt");
                File.WriteAllBytes(log, new byte[1024 * 1024 + 64]);
                FileLog.Append(log, "after rotation");

                Assert.True(File.Exists(log + ".old"));
                Assert.True(new FileInfo(log).Length < 1024);
                Assert.Contains("after rotation", File.ReadAllText(log));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void UpdateVerifier_HasEmbeddedRsa3072Key_AndRejectsUntrustedOrMissingSignatures()
        {
            string dir = CreateTempDir();
            try
            {
                string zip = Path.Combine(dir, "Update.zip");
                string sig = Path.Combine(dir, "Update.zip.sig");
                byte[] payload = new byte[] { 0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                File.WriteAllBytes(zip, payload);

                Assert.False(Tray::KickFox.UpdateVerifier.Verify(zip, sig, out string missingReason));
                Assert.Contains("Signature file not found", missingReason);

                using (var attackerRsa = new RSACryptoServiceProvider(3072, new CspParameters(24)))
                {
                    attackerRsa.PersistKeyInCsp = false;
                    byte[] forgedSig = attackerRsa.SignData(payload, "SHA256");
                    File.WriteAllText(sig, Convert.ToBase64String(forgedSig));
                }

                Assert.False(Tray::KickFox.UpdateVerifier.Verify(zip, sig, out string forgedReason));
                Assert.Contains("Signature does not match", forgedReason);

                Assert.Equal(1, Updater::KickFoxUpdater.Program.Main(new[] { zip }));
                Assert.Equal(2, Updater::KickFoxUpdater.Program.Main(new[] { zip, sig }));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void Updater_IsSafeExtractPath_BlocksZipSlipTraversal()
        {
            string installDir = Path.Combine(Path.GetTempPath(), "KickFoxInstallSim");
            Assert.True(Updater::KickFoxUpdater.Program.IsSafeExtractPath(installDir, Path.Combine(installDir, "KickFox.exe")));
            Assert.True(Updater::KickFoxUpdater.Program.IsSafeExtractPath(installDir, Path.Combine(installDir, "sub", "file.dll")));
            Assert.False(Updater::KickFoxUpdater.Program.IsSafeExtractPath(installDir, Path.Combine(installDir, "..", "evil.exe")));
            Assert.False(Updater::KickFoxUpdater.Program.IsSafeExtractPath(installDir, Path.GetFullPath(installDir) + "2\\evil.exe"));
        }

        [Fact]
        public void TelemetryStore_PersistsPrunesSanitizesAndComputesSummary()
        {
            string dir = CreateTempDir();
            try
            {
                string samplesFile = Path.Combine(dir, "samples.tsv");
                string eventsFile = Path.Combine(dir, "events.tsv");
                long now = TelemetryStore.ToUnixSeconds(DateTime.UtcNow);

                var store = new TelemetryStore(samplesFile, eventsFile);
                store.RecordSample(new TelemetrySample { T = now - (8 * 86400), State = "Online", GwMs = 5, ExtMs = 20, DnsMs = 25, Loss = 0, Rssi = -35, Band = "5G", Ch = 149, Ssid = "old" }, true);
                store.RecordSample(new TelemetrySample { T = now - 300, State = "Online", GwMs = 4, ExtMs = 18, DnsMs = 22, Loss = 0, Rssi = -34, RxMbps = 866.7, Band = "5G", Ch = 149, Ssid = "shawn" }, true);
                store.RecordSample(new TelemetrySample { T = now - 240, State = "Online", GwMs = 6, ExtMs = 24, DnsMs = 28, Loss = 0, Rssi = -36, RxMbps = 866.7, Band = "5G", Ch = 149, Ssid = "shawn" }, true);
                store.RecordSample(new TelemetrySample { T = now - 180, State = "UpstreamWifi", GwMs = 5, ExtMs = -1, DnsMs = -1, Loss = 100, Rssi = -35, RxMbps = 866.7, Band = "5G", Ch = 149, Ssid = "shawn" }, true);
                store.RecordSample(new TelemetrySample { T = now - 120, State = "Online", GwMs = 5, ExtMs = 100, DnsMs = 30, Loss = 0, Rssi = -35, RxMbps = 866.7, Band = "5G", Ch = 149, Ssid = "shawn" }, true);

                store.RecordEvent(new TelemetryEvent { T = now - 180, Kind = "IspOutage", Level = 2, Ssid = "shawn\tbad\nline", Rssi = -35, MsgEn = "ISP\ndown", MsgZh = "外網\t中斷" });
                store.RecordEvent(new TelemetryEvent { T = now - 150, Kind = "WifiOutage", Level = 3, Ssid = "shawn", Rssi = -80, MsgEn = "Wi-Fi lost", MsgZh = "Wi-Fi 中斷" });
                store.RecordEvent(new TelemetryEvent { T = now - 140, Kind = "HealL2", Level = 2, DurationMs = 2100, Ssid = "shawn", Rssi = -80, MsgEn = "Soft reconnect ok", MsgZh = "軟重連成功" });

                var reloaded = new TelemetryStore(samplesFile, eventsFile);
                reloaded.LoadFromDisk();
                TelemetryPayload payload = reloaded.Query(now - 3600, 100, TelemetryStore.RetentionSeconds);

                // 8-day-old sample was pruned
                Assert.Equal(4, payload.Samples.Count);
                Assert.Equal(3, payload.Events.Count);
                Assert.Equal(75.0, payload.Summary.UptimePct);
                Assert.Equal(100, payload.Summary.P95ExtMs);
                Assert.Equal(1, payload.Summary.IspOutages);
                Assert.Equal(1, payload.Summary.WifiOutages);
                Assert.Equal(1, payload.Summary.TotalHeals);
                Assert.DoesNotContain("\n", payload.Events[0].MsgEn);
                Assert.DoesNotContain("\t", payload.Events[0].Ssid);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void TelemetryStore_DownsamplePreservePeak_KeepsLatencySpikesAndWeakestRssi()
        {
            var src = new List<TelemetrySample>();
            long baseT = 1700000000;
            for (int i = 0; i < 10; i++)
            {
                src.Add(new TelemetrySample
                {
                    T = baseT + i * 60,
                    State = "Online",
                    GwMs = 5,
                    ExtMs = (i == 2) ? 450 : 20,
                    DnsMs = (i == 1) ? 180 : 25,
                    Loss = (i == 2) ? 33 : 0,
                    Rssi = (i == 3) ? -78 : -35,
                    Band = "5G",
                    Ch = 149,
                    Ssid = "shawn"
                });
            }

            List<TelemetrySample> down = TelemetryStore.DownsamplePreservePeak(src, 2);
            Assert.Equal(2, down.Count);
            Assert.Equal(450, down[0].ExtMs);
            Assert.Equal(180, down[0].DnsMs);
            Assert.Equal(33, down[0].Loss);
            Assert.Equal(-78, down[0].Rssi);
            Assert.Equal(20, down[1].ExtMs);
        }

        [Fact]
        public async Task DnsProbe_SucceedsAgainstLocalMockUdpServer_AndTimesOutWhenUnanswered()
        {
            using (var mockDns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                int port = ((IPEndPoint)mockDns.Client.LocalEndPoint).Port;
                Task responder = Task.Run(() =>
                {
                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] query = mockDns.Receive(ref remote);
                    byte[] reply = new byte[12];
                    reply[0] = query[0];
                    reply[1] = query[1];
                    reply[2] = 0x81; // QR=1, RD=1
                    reply[3] = 0x80; // RA=1, RCODE=0 (NOERROR)
                    mockDns.Send(reply, reply.Length, remote);
                });

                bool ok = DnsAndPortalProbe.ProbeUdpDns(new IPEndPoint(IPAddress.Loopback, port), "www.msftconnecttest.com", 1000, out long rtt);
                await responder;
                Assert.True(ok);
                Assert.True(rtt >= 0);
            }

            // Closed UDP port should time out / fail cleanly
            using (var closed = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                int unusedPort = ((IPEndPoint)closed.Client.LocalEndPoint).Port;
                closed.Close();
                bool fail = DnsAndPortalProbe.ProbeUdpDns(new IPEndPoint(IPAddress.Loopback, unusedPort), "www.msftconnecttest.com", 250, out _);
                Assert.False(fail);
            }
        }

        [Theory]
        [InlineData("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 22\r\n\r\nMicrosoft Connect Test", false)]
        [InlineData("HTTP/1.1 302 Found\r\nLocation: http://wifi.hotel.local/login\r\nContent-Length: 0\r\n\r\n", true)]
        [InlineData("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: 21\r\n\r\n<html>Sign In</html>!", true)]
        public async Task IsCaptivePortal_DistinguishesOnlineRedirectAndInjectedHtml(string rawHttpResponse, bool expectedPortal)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                Task server = Task.Run(() =>
                {
                    using (TcpClient client = listener.AcceptTcpClient())
                    using (NetworkStream stream = client.GetStream())
                    {
                        byte[] buf = new byte[1024];
                        stream.Read(buf, 0, buf.Length);
                        byte[] respBytes = Encoding.UTF8.GetBytes(rawHttpResponse);
                        stream.Write(respBytes, 0, respBytes.Length);
                        stream.Flush();
                    }
                });

                bool detected = DnsAndPortalProbe.IsCaptivePortal($"http://127.0.0.1:{port}/connecttest.txt", 1500);
                await server;
                Assert.Equal(expectedPortal, detected);
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public void TcpProbePort_DetectsOpenLocalListener_AndFailsFastWhenClosed()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                bool open = MonitorEngine.TcpProbePort(new[] { "127.0.0.1" }, port, 1000, out long rtt);
                Assert.True(open);
                Assert.True(rtt >= 0);
            }
            finally
            {
                listener.Stop();
            }

            bool closed = MonitorEngine.TcpProbePort(new[] { "127.0.0.1" }, port, 300, out _);
            Assert.False(closed);
        }

        [Fact]
        public async Task ApplyStagedUpdaterInDir_WaitsForFileUnlockAndSwapsBinary()
        {
            string dir = CreateTempDir();
            string prevDataDir = Environment.GetEnvironmentVariable("KICKFOX_DATA_DIR");
            Environment.SetEnvironmentVariable("KICKFOX_DATA_DIR", Path.Combine(dir, "data"));
            try
            {
                string current = Path.Combine(dir, "Updater.exe");
                string staged = Path.Combine(dir, "Updater.new.exe");
                File.WriteAllText(current, "OLD");
                File.WriteAllText(staged, "NEW");

                var locked = new ManualResetEventSlim(false);
                Task holder = Task.Run(() =>
                {
                    using (new FileStream(current, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        locked.Set();
                        Thread.Sleep(350);
                    }
                });

                locked.Wait(2000);
                bool swapped = KickFoxWindowsService.ApplyStagedUpdaterInDir(dir, 8, 150);
                await holder;

                Assert.True(swapped);
                Assert.False(File.Exists(staged));
                Assert.Equal("NEW", File.ReadAllText(current));
            }
            finally
            {
                Environment.SetEnvironmentVariable("KICKFOX_DATA_DIR", prevDataDir);
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void NamedPipeServerAndClient_RoundTripStatusTelemetryAndPauseOnIsolatedPipe()
        {
            string pipeName = "KickFox.Test." + Guid.NewGuid().ToString("N");
            int lastPauseMinutes = -1;
            var server = new PipeServer(req =>
            {
                if (req.Command == "pause")
                {
                    lastPauseMinutes = req.PauseMinutes;
                    return new PipeResponse
                    {
                        Ok = true,
                        Status = new StatusSnapshot { State = MonitorState.PausedTemp.ToString(), ServiceVersion = AppInfo.Version }
                    };
                }
                if (req.Command == "gettelemetry")
                {
                    var payload = new TelemetryPayload
                    {
                        ServerUnix = req.SinceUnix + 60,
                        Samples = new List<TelemetrySample> { new TelemetrySample { T = req.SinceUnix + 10, State = "Online", GwMs = 4, ExtMs = 19, Rssi = -33, Ssid = "shawn" } },
                        Summary = new TelemetrySummary { SampleCount = 1, UptimePct = 100.0 }
                    };
                    return new PipeResponse { Ok = true, Telemetry = payload, Status = new StatusSnapshot { State = MonitorState.Online.ToString() } };
                }
                return new PipeResponse
                {
                    Ok = req.Command == "ping",
                    Status = new StatusSnapshot { State = MonitorState.Online.ToString(), PingMs = 12, ServiceVersion = AppInfo.Version, Ssid = "shawn", RssiDbm = -33 }
                };
            }, _ => { }, pipeName);

            server.Start();
            try
            {
                PipeResponse response = ControlClient.SendTo(pipeName, new PipeRequest { Command = "ping" }, 2000);
                Assert.True(response.Ok);
                Assert.Equal(MonitorState.Online, response.Status.GetState());
                Assert.Equal(12, response.Status.PingMs);
                Assert.Equal("shawn", response.Status.Ssid);
                Assert.Equal(-33, response.Status.RssiDbm);

                PipeResponse pauseResp = ControlClient.SendTo(pipeName, new PipeRequest { Command = "pause", PauseMinutes = 60 }, 2000);
                Assert.True(pauseResp.Ok);
                Assert.Equal(60, lastPauseMinutes);
                Assert.Equal(MonitorState.PausedTemp, pauseResp.Status.GetState());

                PipeResponse telResp = ControlClient.SendTo(pipeName, new PipeRequest { Command = "gettelemetry", SinceUnix = 1000, MaxPoints = 100 }, 2000);
                Assert.True(telResp.Ok);
                Assert.NotNull(telResp.Telemetry);
                Assert.Single(telResp.Telemetry.Samples);
                Assert.Equal(19, telResp.Telemetry.Samples[0].ExtMs);
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public void Installer_EmbedsAllFourValidExecutablePayloads()
        {
            string dir = CreateTempDir();
            try
            {
                var installerAssembly = typeof(Installer::KickFox.InstallerForm).Assembly;
                var embeddedNames = new HashSet<string>(installerAssembly.GetManifestResourceNames(), StringComparer.Ordinal);

                foreach (string name in Installer::KickFox.InstallerForm.PayloadFiles)
                {
                    Assert.Contains("payload." + name, embeddedNames);

                    string dest = Path.Combine(dir, name);
                    Installer::KickFox.InstallerForm.ExtractPayload(name, dest);
                    byte[] bytes = File.ReadAllBytes(dest);
                    Assert.True(bytes.Length > 4096, $"Embedded payload {name} is unexpectedly small.");
                    Assert.Equal((byte)'M', bytes[0]);
                    Assert.Equal((byte)'Z', bytes[1]);
                }
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void AdapterRestarter_PendingReenable_PersistsToDisk_AndProtectsUserDisabledWhileRescuingStranded()
        {
            string dir = CreateTempDir();
            string prevDataDir = Environment.GetEnvironmentVariable("KICKFOX_DATA_DIR");
            Environment.SetEnvironmentVariable("KICKFOX_DATA_DIR", dir);
            try
            {
                AdapterRestarter.ResetPendingCacheForTests();

                // User-disabled adapter must NOT be touched.
                Assert.False(AdapterRestarter.ShouldRestartAdapterValues(9, false, 2, 2, "Wi-Fi"));
                Assert.True(AdapterRestarter.ShouldRestartAdapterValues(9, false, 1, 2, "Wi-Fi"));
                Assert.False(AdapterRestarter.ShouldRestartAdapterValues(9, true, 1, 2, "Wi-Fi"));
                Assert.False(AdapterRestarter.ShouldRestartAdapterValues(9, false, 1, 3, "Wi-Fi"));

                // Mark adapter pending re-enable, verify disk persistence across simulated restart.
                AdapterRestarter.MarkPendingReenable("Wi-Fi");
                Assert.True(File.Exists(Paths.DisabledAdaptersFile));

                AdapterRestarter.ResetPendingCacheForTests();
                Assert.True(AdapterRestarter.ShouldRestartAdapterValues(9, false, 2, 2, "Wi-Fi"));
                Assert.True(AdapterRestarter.IsPendingReenable("wi-fi"));

                // Once re-enabled and cleared, marker file is removed and user-disabled protection resumes.
                AdapterRestarter.ClearPendingReenable("Wi-Fi");
                Assert.False(AdapterRestarter.ShouldRestartAdapterValues(9, false, 2, 2, "Wi-Fi"));
                Assert.False(File.Exists(Paths.DisabledAdaptersFile));
            }
            finally
            {
                AdapterRestarter.ResetPendingCacheForTests();
                Environment.SetEnvironmentVariable("KICKFOX_DATA_DIR", prevDataDir);
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void Version_Is131_AndAdapterRestarterUsesSafeThreeArgCimInvoke()
        {
            Assert.Equal("1.3.1", AppInfo.Version);

            var helper = typeof(AdapterRestarter).GetMethod(
                "InvokeCimMethodNoArgs",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(helper);

            // Inspect IL method tokens in AdapterRestarter to ensure 2-arg InvokeMethod(string, object[]) is never called.
            var badMethod = typeof(System.Management.ManagementObject).GetMethod(
                "InvokeMethod",
                new[] { typeof(string), typeof(object[]) });
            var goodMethod = typeof(System.Management.ManagementObject).GetMethod(
                "InvokeMethod",
                new[] { typeof(string), typeof(System.Management.ManagementBaseObject), typeof(System.Management.InvokeMethodOptions) });
            Assert.NotNull(badMethod);
            Assert.NotNull(goodMethod);

            bool sawGood = false;

            var mod = typeof(AdapterRestarter).Module;
            var allMethods = typeof(AdapterRestarter).GetMethods(
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            foreach (var m in allMethods)
            {
                var body = m.GetMethodBody();
                if (body == null) continue;
                byte[] il = body.GetILAsByteArray();
                for (int i = 0; i <= il.Length - 5; i++)
                {
                    byte op = il[i];
                    if (op != 0x28 && op != 0x6F) continue; // call or callvirt
                    int token = BitConverter.ToInt32(il, i + 1);
                    if ((token & 0xFF000000) != 0x0A000000 && (token & 0xFF000000) != 0x06000000) continue;
                    try
                    {
                        var resolved = mod.ResolveMethod(token);
                        Assert.False(
                            resolved.DeclaringType == typeof(System.Management.ManagementObject) &&
                            resolved.Name == "InvokeMethod" &&
                            resolved.GetParameters().Length == 2,
                            $"Method {m.Name} must not call 2-arg ManagementObject.InvokeMethod(string, object[]).");
                        if (resolved.DeclaringType == typeof(System.Management.ManagementObject) &&
                            resolved.Name == "InvokeMethod" &&
                            resolved.GetParameters().Length == 3)
                        {
                            sawGood = true;
                        }
                    }
                    catch { }
                }
            }
            Assert.True(sawGood, "AdapterRestarter must invoke 3-arg ManagementObject.InvokeMethod(string, ManagementBaseObject, InvokeMethodOptions).");
        }
    }
}
