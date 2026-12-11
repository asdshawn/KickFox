using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KickFox
{
    /// <summary>
    /// KickFoxInstaller.exe — one self-contained file. Installs (or upgrades) KickFox:
    /// copies the embedded program files, registers the Windows service, sets up tray autostart
    /// and the "Apps &amp; features" entry, then starts the tray as the signed-in user.
    /// </summary>
    static class InstallerProgram
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Admin.manifest already requests elevation; this only matters if the manifest is missing.
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                try
                {
                    var psi = new ProcessStartInfo(Application.ExecutablePath);
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
                    Process.Start(psi);
                }
                catch { }
                return;
            }

            Application.Run(new InstallerForm());
        }
    }

    public class InstallerForm : Form
    {
        internal const string UninstallKeyPath = ServiceSetup.UninstallKeyPath;
        internal static readonly string[] PayloadFiles = { "KickFox.exe", "KickFoxService.exe", "KickFoxUninstaller.exe", "Updater.exe" };

        private readonly TextBox txtPath;
        private readonly CheckBox chkLaunch;
        private readonly CheckBox chkShortcut;
        private readonly Button btnInstall;
        private readonly Label lblStatus;

        public InstallerForm()
        {
            SuspendLayout();
            Font = SystemFonts.MessageBoxFont;
            Text = string.Format(L10n.T("KickFox {0} Setup", "KickFox {0} 安裝程式"), AppInfo.Version);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var header = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = Color.White };
            header.Controls.Add(new Label { Text = "KickFox " + AppInfo.Version, Font = new Font(Font.FontFamily, 14, FontStyle.Bold), Location = new Point(18, 12), AutoSize = true });
            header.Controls.Add(new Label { Text = L10n.T("Keep your Wi-Fi connection alive automatically.", "自動讓 Wi-Fi 保持連線。"), Location = new Point(20, 44), AutoSize = true, ForeColor = Color.DimGray });

            var lblDesc = new Label
            {
                Text = L10n.T("KickFox runs as a background service. When your internet drops because the Wi-Fi link is stuck, it restarts the Wi-Fi adapter for you. Modem/ISP outages are detected and left alone.",
                              "KickFox 以背景服務執行。當 Wi-Fi 連線卡住導致斷線時，會自動重新啟動 Wi-Fi 網卡；若是數據機或 ISP 的問題則不會亂動。"),
                Location = new Point(18, 84), Size = new Size(444, 52)
            };

            var grpPath = new GroupBox { Text = L10n.T("Install location", "安裝位置"), Location = new Point(18, 142), Size = new Size(444, 62) };
            txtPath = new TextBox { Text = DefaultInstallDir(), Location = new Point(14, 25), Width = 364 };
            var btnBrowse = new Button { Text = "...", Location = new Point(386, 23), Size = new Size(44, 26) };
            btnBrowse.Click += BtnBrowse_Click;
            grpPath.Controls.AddRange(new Control[] { txtPath, btnBrowse });

            var grpOptions = new GroupBox { Text = L10n.T("Options", "選項"), Location = new Point(18, 212), Size = new Size(444, 76) };
            chkLaunch = new CheckBox { Text = L10n.T("Open KickFox when setup finishes", "安裝完成後開啟 KickFox"), Location = new Point(14, 22), AutoSize = true, Checked = true };
            chkShortcut = new CheckBox { Text = L10n.T("Create a desktop shortcut (all users)", "建立桌面捷徑（所有使用者）"), Location = new Point(14, 46), AutoSize = true, Checked = true };
            grpOptions.Controls.AddRange(new Control[] { chkLaunch, chkShortcut });

            lblStatus = new Label { Text = L10n.T("Ready to install.", "準備安裝。"), Location = new Point(18, 300), Size = new Size(444, 20), ForeColor = Color.DimGray };

            btnInstall = new Button { Text = L10n.T("Install", "安裝"), Location = new Point(286, 328), Size = new Size(84, 30) };
            btnInstall.Click += BtnInstall_Click;
            var btnCancel = new Button { Text = L10n.T("Cancel", "取消"), Location = new Point(378, 328), Size = new Size(84, 30) };
            btnCancel.Click += delegate { Close(); };
            AcceptButton = btnInstall;
            CancelButton = btnCancel;

            Controls.AddRange(new Control[] { header, lblDesc, grpPath, grpOptions, lblStatus, btnInstall, btnCancel });

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(480, 372);
            ResumeLayout(false);
            PerformLayout();
        }

        /// <summary>Upgrades keep the existing location; fresh installs go to Program Files.</summary>
        private static string DefaultInstallDir()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(UninstallKeyPath))
                {
                    string existing = key == null ? null : key.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrEmpty(existing)) return existing;
                    // v1.x didn't record InstallLocation; derive it from the uninstaller path.
                    string uninstall = key == null ? null : key.GetValue("UninstallString") as string;
                    if (!string.IsNullOrEmpty(uninstall)) return Path.GetDirectoryName(uninstall.Trim('"'));
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "KickFox");
        }

        private void BtnBrowse_Click(object sender, EventArgs e)
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = L10n.T("Choose a folder. KickFox will be installed in a \"KickFox\" subfolder.", "選擇資料夾，KickFox 會安裝在其中的「KickFox」子資料夾。");
                dialog.ShowNewFolderButton = true;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                string path = dialog.SelectedPath;
                txtPath.Text = Path.GetFileName(path).Equals("KickFox", StringComparison.OrdinalIgnoreCase) ? path : Path.Combine(path, "KickFox");
            }
        }

        private void SetStatus(string text)
        {
            lblStatus.Text = text;
            lblStatus.Refresh();
        }

        private void BtnInstall_Click(object sender, EventArgs e)
        {
            string targetDir;
            try { targetDir = Path.GetFullPath(txtPath.Text.Trim()); }
            catch
            {
                MessageBox.Show(this, L10n.T("The install location is not a valid folder path.", "安裝位置不是有效的資料夾路徑。"), "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            btnInstall.Enabled = false;
            UseWaitCursor = true;
            try
            {
                Directory.CreateDirectory(targetDir);

                SetStatus(L10n.T("Stopping the running KickFox...", "正在停止執行中的 KickFox..."));
                StopRunningInstances();

                SetStatus(L10n.T("Copying files...", "正在複製檔案..."));
                foreach (string name in PayloadFiles) ExtractPayloadWithRetry(name, Path.Combine(targetDir, name));
                try { File.Delete(Path.Combine(targetDir, "Updater.new.exe")); } catch { }

                SetStatus(L10n.T("Registering the background service...", "正在註冊背景服務..."));
                ServiceSetup.InstallOrUpdate(targetDir);
                ServiceSetup.StartService();

                if (chkShortcut.Checked) CreateShortcut(targetDir);
                ServiceSetup.RegisterUninstallEntry(targetDir);

                // The tray must run as the signed-in user, not elevated like this installer.
                if (chkLaunch.Checked) ServiceSetup.LaunchUnelevated(Path.Combine(targetDir, "KickFox.exe"));

                SetStatus(L10n.T("Done.", "完成。"));
                UseWaitCursor = false;
                MessageBox.Show(this,
                    L10n.T("KickFox is installed. The background service is running and the tray icon will start automatically at every sign-in.",
                           "KickFox 安裝完成。背景服務已在執行，之後每次登入都會自動顯示系統匣圖示。"),
                    "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            catch (Exception ex)
            {
                UseWaitCursor = false;
                SetStatus(L10n.T("Installation failed.", "安裝失敗。"));
                MessageBox.Show(this, L10n.T("Installation failed:\n", "安裝失敗：\n") + ex.Message, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Error);
                btnInstall.Enabled = true;
            }
        }

        /// <summary>Stops the service and every tray icon (v1.x also ran KickFox.exe elevated from a scheduled task).</summary>
        internal static void StopRunningInstances()
        {
            try { ServiceSetup.StopService(); } catch { }
            foreach (string name in new[] { "KickFox", "KickFoxService" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(5000); } catch { }
                }
            }
        }

        private static void ExtractPayloadWithRetry(string fileName, string destPath)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    ExtractPayload(fileName, destPath);
                    return;
                }
                catch (FileNotFoundException)
                {
                    throw; // missing payload: retrying won't help
                }
                catch (IOException)
                {
                    if (attempt >= 10) throw;
                    Thread.Sleep(1000); // a process we just stopped may still hold the file for a moment
                }
            }
        }

        internal static void ExtractPayload(string fileName, string destPath)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload." + fileName))
            {
                if (s != null)
                {
                    using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write)) s.CopyTo(fs);
                    return;
                }
            }

            // Developer builds: use a file placed next to the installer.
            string sideBySide = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);
            if (!File.Exists(sideBySide))
                throw new FileNotFoundException(L10n.T("This installer does not contain ", "此安裝程式缺少 ") + fileName +
                    L10n.T(". Please download KickFoxInstaller.exe again from GitHub Releases.", "，請從 GitHub Releases 重新下載 KickFoxInstaller.exe。"), fileName);
            File.Copy(sideBySide, destPath, true);
        }

        private void CreateShortcut(string targetDir)
        {
            try
            {
                string shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "KickFox.lnk");
                string exe = Path.Combine(targetDir, "KickFox.exe");
                string command = string.Format(
                    "$s=(New-Object -COM WScript.Shell).CreateShortcut('{0}');$s.TargetPath='{1}';$s.WorkingDirectory='{2}';$s.IconLocation='{1},0';$s.Save()",
                    shortcut.Replace("'", "''"), exe.Replace("'", "''"), targetDir.Replace("'", "''"));
                var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + command + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                using (Process p = Process.Start(psi)) p.WaitForExit(30000);

                // v1.x put the shortcut on the installing admin's own desktop; avoid a duplicate.
                string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "KickFox.lnk");
                if (File.Exists(legacy)) File.Delete(legacy);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, L10n.T("Could not create the desktop shortcut: ", "無法建立桌面捷徑：") + ex.Message, "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

    }
}
