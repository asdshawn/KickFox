using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KickFox
{
    static class UninstallerProgram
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

            Application.Run(new UninstallerForm());
        }
    }

    public class UninstallerForm : Form
    {
        private const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\KickFox";
        // Only files KickFox itself puts in the install folder are deleted — never the whole folder blindly.
        private static readonly string[] ProgramFiles =
        {
            "KickFox.exe", "KickFoxService.exe", "Updater.exe", "Updater.new.exe",
            "WifiMonitor.exe", "Installer.exe", "Uninstaller.exe", "updater_error.log" // v1.0 leftovers
        };

        private readonly string installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        // Fixed paths on purpose (not Paths.DataDir, which honours a test override).
        private readonly string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KickFox");
        private readonly string userDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KickFox");
        private readonly CheckBox chkKeepSettings;
        private readonly Button btnUninstall;

        public UninstallerForm()
        {
            SuspendLayout();
            Font = SystemFonts.MessageBoxFont;
            Text = L10n.T("Uninstall KickFox", "解除安裝 KickFox");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var header = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = Color.White };
            header.Controls.Add(new Label { Text = L10n.T("Uninstall KickFox", "解除安裝 KickFox"), Font = new Font(Font.FontFamily, 14, FontStyle.Bold), Location = new Point(18, 12), AutoSize = true });
            header.Controls.Add(new Label { Text = L10n.T("The following will be removed:", "將會移除以下項目："), Location = new Point(20, 44), AutoSize = true, ForeColor = Color.DimGray });

            var list = new ListBox { Location = new Point(18, 84), Size = new Size(424, 124), IntegralHeight = false };
            list.Items.Add(L10n.T("[Service] ", "[服務] ") + Names.ServiceDisplayName);
            list.Items.Add(L10n.T("[Program files] ", "[程式檔案] ") + installDir);
            list.Items.Add(L10n.T("[Data and logs] ", "[設定與紀錄] ") + dataDir);
            list.Items.Add(L10n.T("[Autostart] Tray icon at sign-in", "[自動啟動] 登入時的系統匣圖示"));
            list.Items.Add(L10n.T("[Shortcut] Desktop", "[捷徑] 桌面"));

            chkKeepSettings = new CheckBox { Text = L10n.T("Keep my settings (for a later reinstall)", "保留我的設定（之後重新安裝可沿用）"), Location = new Point(18, 218), AutoSize = true };

            btnUninstall = new Button { Text = L10n.T("Uninstall", "解除安裝"), Location = new Point(266, 252), Size = new Size(84, 30) };
            btnUninstall.Click += BtnUninstall_Click;
            var btnCancel = new Button { Text = L10n.T("Cancel", "取消"), Location = new Point(358, 252), Size = new Size(84, 30) };
            btnCancel.Click += delegate { Close(); };
            CancelButton = btnCancel;

            Controls.AddRange(new Control[] { header, list, chkKeepSettings, btnUninstall, btnCancel });

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(460, 296);
            ResumeLayout(false);
            PerformLayout();
        }

        private void BtnUninstall_Click(object sender, EventArgs e)
        {
            btnUninstall.Enabled = false;
            UseWaitCursor = true;
            var problems = new List<string>();

            // 1. Service, tray autostart and the v1.x scheduled task.
            try { ServiceSetup.Uninstall(); }
            catch (Exception ex) { problems.Add(ex.Message); }

            // 2. Tray icons of every signed-in user.
            foreach (string name in new[] { "KickFox", "KickFoxService" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(5000); } catch { }
                }
            }

            // 3. Shortcuts (v1.x: installing user's desktop; v1.2+: public desktop).
            foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.DesktopDirectory })
            {
                try
                {
                    string lnk = Path.Combine(Environment.GetFolderPath(folder), "KickFox.lnk");
                    if (File.Exists(lnk)) File.Delete(lnk);
                }
                catch { }
            }

            // 4. Registry.
            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallKeyPath, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\KickFox", false); } catch { }

            // 5. Files. This uninstaller is still running, so a detached script finishes the job after it exits.
            try { ScheduleFileRemoval(!chkKeepSettings.Checked); }
            catch (Exception ex) { problems.Add(ex.Message); }

            UseWaitCursor = false;
            if (problems.Count == 0)
            {
                MessageBox.Show(this, L10n.T("KickFox has been uninstalled.", "KickFox 已解除安裝。"), "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show(this, L10n.T("KickFox was uninstalled, but some items could not be removed:\n\n", "KickFox 已解除安裝，但有些項目無法移除：\n\n") + string.Join("\n", problems.ToArray()),
                    "KickFox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            Application.Exit();
        }

        private void ScheduleFileRemoval(bool removeData)
        {
            string self = Process.GetCurrentProcess().MainModule.FileName;
            var script = new StringBuilder();
            script.AppendLine("@echo off");
            script.AppendLine(":wait");
            script.AppendFormat("del /f /q \"{0}\" >nul 2>&1\r\n", self);
            script.AppendFormat("if exist \"{0}\" (ping 127.0.0.1 -n 2 >nul & goto wait)\r\n", self);
            foreach (string name in ProgramFiles)
            {
                script.AppendFormat("del /f /q \"{0}\" >nul 2>&1\r\n", Path.Combine(installDir, name));
            }
            script.AppendFormat("rmdir \"{0}\" >nul 2>&1\r\n", installDir); // only succeeds if nothing else is in there
            if (removeData)
            {
                script.AppendFormat("rmdir /s /q \"{0}\" >nul 2>&1\r\n", dataDir);
                script.AppendFormat("rmdir /s /q \"{0}\" >nul 2>&1\r\n", userDataDir);
            }
            script.AppendLine("del \"%~f0\"");

            string batPath = Path.Combine(Path.GetTempPath(), "remove_kickfox_" + Guid.NewGuid().ToString("N") + ".cmd");
            File.WriteAllText(batPath, script.ToString(), Encoding.Default);

            var psi = new ProcessStartInfo("cmd.exe", "/c \"" + batPath + "\"");
            psi.WorkingDirectory = Path.GetTempPath();
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }
    }
}
