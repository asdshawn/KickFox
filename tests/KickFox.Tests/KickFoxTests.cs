extern alias Tray;
extern alias Installer;
extern alias Updater;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
                Assert.Equal(new[] { "1.1.1.1", "8.8.8.8" }, loaded.PingTargets);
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

                // Missing signature file -> rejected
                Assert.False(Tray::KickFox.UpdateVerifier.Verify(zip, sig, out string missingReason));
                Assert.Contains("Signature file not found", missingReason);

                // Signed by an attacker's RSA-3072 key rather than the KickFox release key -> rejected
                using (var attackerRsa = new RSACryptoServiceProvider(3072, new CspParameters(24)))
                {
                    attackerRsa.PersistKeyInCsp = false;
                    byte[] forgedSig = attackerRsa.SignData(payload, "SHA256");
                    File.WriteAllText(sig, Convert.ToBase64String(forgedSig));
                }

                Assert.False(Tray::KickFox.UpdateVerifier.Verify(zip, sig, out string forgedReason));
                Assert.Contains("Signature does not match", forgedReason);

                // Updater.exe refuses missing signature arg (exit 1) and forged signature (exit 2) before touching files
                Assert.Equal(1, Updater::KickFoxUpdater.Program.Main(new[] { zip }));
                Assert.Equal(2, Updater::KickFoxUpdater.Program.Main(new[] { zip, sig }));
            }
            finally
            {
                Directory.Delete(dir, true);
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
        public void NamedPipeServerAndClient_RoundTripRequestsOnIsolatedPipe()
        {
            string pipeName = "KickFox.Test." + Guid.NewGuid().ToString("N");
            var server = new PipeServer(req =>
            {
                return new PipeResponse
                {
                    Ok = req.Command == "ping",
                    Status = new StatusSnapshot { State = MonitorState.Online.ToString(), PingMs = 12, ServiceVersion = AppInfo.Version }
                };
            }, _ => { }, pipeName);

            server.Start();
            try
            {
                PipeResponse response = ControlClient.SendTo(pipeName, new PipeRequest { Command = "ping" }, 2000);
                Assert.True(response.Ok);
                Assert.Equal(MonitorState.Online, response.Status.GetState());
                Assert.Equal(12, response.Status.PingMs);
                Assert.Equal(AppInfo.Version, response.Status.ServiceVersion);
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
    }
}
