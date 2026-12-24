using System;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using Microsoft.Win32;

namespace KickFox
{
    /// <summary>
    /// Registers / removes the machine-wide pieces of KickFox. Every method here requires administrator rights.
    /// Used by the installer, the uninstaller, the updater and the tray app's one-time v1.x migration.
    /// </summary>
    public static class ServiceSetup
    {
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        public const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\KickFox";
        private static readonly string[] InstalledBinaries = { "KickFox.exe", "KickFoxService.exe", "KickFoxUninstaller.exe", "Updater.exe" };

        public static bool IsServiceInstalled()
        {
            foreach (ServiceController sc in ServiceController.GetServices())
            {
                using (sc)
                {
                    if (sc.ServiceName.Equals(Names.ServiceName, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        /// <summary>Creates (or re-points) the service, sets crash recovery, registers tray autostart and removes v1.x leftovers.</summary>
        public static void InstallOrUpdate(string installDir)
        {
            string serviceExe = Path.Combine(installDir, "KickFoxService.exe");
            string trayExe = Path.Combine(installDir, "KickFox.exe");
            if (!File.Exists(serviceExe)) throw new FileNotFoundException("KickFoxService.exe not found.", serviceExe);

            RemoveLegacyTask();

            string binPath = string.Format("binPath= \"\\\"{0}\\\"\"", serviceExe);
            int code = IsServiceInstalled()
                ? Sc(string.Format("config {0} {1} start= auto DisplayName= \"{2}\"", Names.ServiceName, binPath, Names.ServiceDisplayName))
                : Sc(string.Format("create {0} {1} start= auto DisplayName= \"{2}\"", Names.ServiceName, binPath, Names.ServiceDisplayName));
            if (code != 0) throw new InvalidOperationException("sc.exe failed to register the KickFox service (exit code " + code + ").");

            Sc(string.Format("description {0} \"{1}\"", Names.ServiceName, Names.ServiceDescription));
            // Restart automatically if the service ever crashes.
            Sc(string.Format("failure {0} reset= 86400 actions= restart/5000/restart/10000/restart/60000", Names.ServiceName));

            using (RegistryKey run = Registry.LocalMachine.CreateSubKey(RunKeyPath))
            {
                run.SetValue(Names.RunValueName, string.Format("\"{0}\" --tray", trayExe));
            }

            // Keep the Windows "Apps & features" entry (especially DisplayVersion) current across auto-updates too.
            if (File.Exists(Path.Combine(installDir, "KickFoxUninstaller.exe")))
            {
                RegisterUninstallEntry(installDir);
            }
        }

        public static void RegisterUninstallEntry(string installDir)
        {
            using (RegistryKey key = Registry.LocalMachine.CreateSubKey(UninstallKeyPath))
            {
                key.SetValue("DisplayName", "KickFox");
                key.SetValue("DisplayIcon", Path.Combine(installDir, "KickFox.exe"));
                key.SetValue("DisplayVersion", AppInfo.Version);
                key.SetValue("Publisher", "asdshawn");
                key.SetValue("URLInfoAbout", "https://github.com/" + AppInfo.GitHubRepo);
                key.SetValue("InstallLocation", installDir);
                key.SetValue("UninstallString", "\"" + Path.Combine(installDir, "KickFoxUninstaller.exe") + "\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                long bytes = 0;
                foreach (string name in InstalledBinaries)
                {
                    var info = new FileInfo(Path.Combine(installDir, name));
                    if (info.Exists) bytes += info.Length;
                }
                key.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
            }
        }

        public static void StartService()
        {
            using (var sc = new ServiceController(Names.ServiceName))
            {
                if (sc.Status == ServiceControllerStatus.Running) return;
                if (sc.Status != ServiceControllerStatus.StartPending) sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
        }

        /// <summary>Stops the service if it exists. Safe to call when it isn't installed.</summary>
        public static void StopService()
        {
            if (!IsServiceInstalled()) return;
            using (var sc = new ServiceController(Names.ServiceName))
            {
                if (sc.Status == ServiceControllerStatus.Stopped) return;
                if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
            }
        }

        public static void Uninstall()
        {
            try { StopService(); } catch { }
            if (IsServiceInstalled()) Sc("delete " + Names.ServiceName);
            try
            {
                using (RegistryKey run = Registry.LocalMachine.OpenSubKey(RunKeyPath, true))
                {
                    if (run != null) run.DeleteValue(Names.RunValueName, false);
                }
            }
            catch { }
            RemoveLegacyTask();
        }

        /// <summary>Starts a program as the signed-in user without elevation (via the shell), even from an elevated process.</summary>
        public static void LaunchUnelevated(string exePath)
        {
            try { Process.Start("explorer.exe", "\"" + exePath + "\""); } catch { }
        }

        private static void RemoveLegacyTask()
        {
            Run("schtasks.exe", string.Format("/delete /tn \"{0}\" /f", Names.LegacyTaskName));
        }

        private static int Sc(string arguments)
        {
            return Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments);
        }

        private static int Run(string file, string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo(file, arguments);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(30000);
                    return p.HasExited ? p.ExitCode : -1;
                }
            }
            catch
            {
                return -1;
            }
        }
    }
}