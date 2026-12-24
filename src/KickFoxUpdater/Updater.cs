using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;
using KickFox;

namespace KickFoxUpdater
{
    /// <summary>
    /// Usage (elevated): Updater.exe "path\to\Update.zip" "path\to\Update.zip.sig"
    ///
    /// 1. Verifies the package signature (refuses unsigned / tampered packages).
    /// 2. Stops the KickFox service and waits for every KickFox binary to be released.
    /// 3. Backs up every file it is about to overwrite, then copies the new files.
    /// 4. On any failure, restores the backup.
    /// 5. Always starts the service again, so monitoring never silently disappears.
    ///    (The tray app is restarted by a helper the tray spawns before it exits.)
    ///
    /// Updater.exe can't overwrite itself while running, so a new updater is staged as
    /// "Updater.new.exe" and the service swaps it in when it starts.
    /// </summary>
    internal class Program
    {
        internal static int Main(string[] args)
        {
            string installDir = AppDomain.CurrentDomain.BaseDirectory;

            if (args.Length < 2)
            {
                Log("Refusing to update: signature file argument is missing.");
                return 1;
            }

            string zipPath = args[0];
            string sigPath = args[1];
            Log(string.Format("Updater {0} started. Package: {1}", AppInfo.Version, zipPath));

            string reason;
            if (!UpdateVerifier.Verify(zipPath, sigPath, out reason))
            {
                Log("Signature verification FAILED: " + reason + " Update aborted.");
                return 2;
            }
            Log("Signature verified.");

            try { ServiceSetup.StopService(); Log("Service stopped."); }
            catch (Exception ex) { Log("Could not stop the service: " + ex.Message); }

            string[] binaries = { "KickFox.exe", "KickFoxService.exe" };
            if (!WaitForUnlock(installDir, binaries, 20))
            {
                // Tray icons of other signed-in users may still be running.
                foreach (Process p in Process.GetProcessesByName("KickFox"))
                {
                    try { p.Kill(); p.WaitForExit(5000); } catch { }
                }
                if (!WaitForUnlock(installDir, binaries, 10))
                {
                    Log("KickFox binaries are still in use. Update aborted, nothing was changed.");
                    StartServiceSafe(installDir);
                    return 3;
                }
            }

            string workDir = Path.Combine(Path.GetTempPath(), "KickFoxUpdate_" + Guid.NewGuid().ToString("N"));
            string extractDir = Path.Combine(workDir, "extracted");
            string backupDir = Path.Combine(workDir, "backup");
            var replaced = new List<string>(); // relative paths that were overwritten (backup exists)
            var created = new List<string>();  // relative paths that did not exist before

            int exitCode = 0;
            try
            {
                Directory.CreateDirectory(extractDir);
                Directory.CreateDirectory(backupDir);
                ZipFile.ExtractToDirectory(zipPath, extractDir);

                foreach (string newPath in Directory.GetFiles(extractDir, "*", SearchOption.AllDirectories))
                {
                    string relativePath = newPath.Substring(extractDir.Length).TrimStart('\\', '/');

                    // Never overwrite the running updater; stage it for the service to swap in.
                    if (Path.GetFileName(relativePath).Equals("Updater.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        relativePath = Path.Combine(Path.GetDirectoryName(relativePath), "Updater.new.exe");
                    }

                    string destPath = Path.Combine(installDir, relativePath);
                    string destDir = Path.GetDirectoryName(destPath);
                    if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);

                    if (File.Exists(destPath))
                    {
                        string backupPath = Path.Combine(backupDir, relativePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(backupPath));
                        File.Copy(destPath, backupPath, true);
                        replaced.Add(relativePath);
                    }
                    else
                    {
                        created.Add(relativePath);
                    }

                    File.Copy(newPath, destPath, true);
                    Log("Updated: " + relativePath);
                }

                Log("Update completed successfully.");
            }
            catch (Exception ex)
            {
                exitCode = 4;
                Log("Update FAILED, rolling back: " + ex);
                Rollback(installDir, backupDir, replaced, created);
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
                try { File.Delete(zipPath); } catch { }
                try { File.Delete(sigPath); } catch { }
                StartServiceSafe(installDir);
            }
            return exitCode;
        }

        static void StartServiceSafe(string installDir)
        {
            try
            {
                // Re-register as well: keeps the service path, recovery options and tray autostart current.
                ServiceSetup.InstallOrUpdate(installDir);
                ServiceSetup.StartService();
                Log("Service started.");
            }
            catch (Exception ex)
            {
                Log("Failed to start the service: " + ex.Message);
            }
        }

        static void Rollback(string installDir, string backupDir, List<string> replaced, List<string> created)
        {
            foreach (string rel in replaced)
            {
                try { File.Copy(Path.Combine(backupDir, rel), Path.Combine(installDir, rel), true); Log("Restored: " + rel); }
                catch (Exception ex) { Log("Could not restore " + rel + ": " + ex.Message); }
            }
            foreach (string rel in created)
            {
                try { File.Delete(Path.Combine(installDir, rel)); } catch { }
            }
        }

        static bool WaitForUnlock(string dir, string[] files, int seconds)
        {
            for (int i = 0; i <= seconds; i++)
            {
                bool anyLocked = false;
                foreach (string f in files)
                {
                    if (IsFileLocked(Path.Combine(dir, f))) { anyLocked = true; break; }
                }
                if (!anyLocked) return true;
                if (i < seconds) Thread.Sleep(1000);
            }
            return false;
        }

        static bool IsFileLocked(string file)
        {
            if (!File.Exists(file)) return false;
            try
            {
                using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }

        static void Log(string message)
        {
            FileLog.Append(Paths.UpdaterLog, message);
        }
    }
}