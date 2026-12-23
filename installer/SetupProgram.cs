using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace MediaTools.Installer
{
    internal static class SetupProgram
    {
        private const string PayloadResource = "MediaTools.Payload.zip";
        private const string UninstallerResource = "MediaTools.Uninstall.exe";
        private const string VersionResource = "MediaTools.Version.txt";
        private const string PayloadHashResource = "MediaTools.Payload.sha256";

        private sealed class Options
        {
            public bool Silent;
            public bool NoLaunch;
            public bool CreateDesktopShortcut = true;
            public bool CreateStartMenuShortcut = true;
            public string InstallDir;
            public string DesktopDir;
            public string StartMenuDir;
            public string RegistryKeyName = InstallHelpers.DefaultRegistryKeyName;
            public string LogPath;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            Options opts = ParseArgs(args);
            string version = ReadEmbeddedText(VersionResource).Trim();
            if (string.IsNullOrEmpty(version)) version = "0.0.0";
            try
            {
                opts.RegistryKeyName = InstallHelpers.ValidateRegistryKeyName(opts.RegistryKeyName);
                if (string.IsNullOrWhiteSpace(opts.InstallDir))
                    opts.InstallDir = InstallHelpers.DefaultInstallDirectory;

                if (opts.Silent)
                {
                    InstallHelpers.WriteLog(opts.LogPath, "SETUP_SILENT_BEGIN version=" + version + " dir=" + opts.InstallDir);
                    InstallManifest manifest = ExecuteInstall(opts, version, null);
                    InstallHelpers.WriteLog(opts.LogPath, "SETUP_SILENT_OK files=" + manifest.Files.Count + " shortcuts=" + manifest.Shortcuts.Count);
                    if (!opts.NoLaunch) LaunchInstalledApp(manifest.InstallDirectory);
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                return RunSetupGui(opts, version);
            }
            catch (Exception error)
            {
                InstallHelpers.WriteLog(opts.LogPath, "SETUP_ERROR: " + error);
                if (!opts.Silent)
                {
                    try { MessageBox.Show(error.Message, "安装 MediaTools 失败", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
                }
                return 3;
            }
        }

        private static Options ParseArgs(string[] args)
        {
            var opts = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase)) opts.Silent = true;
                else if (string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase)) opts.NoLaunch = true;
                else if (string.Equals(a, "--no-desktop-shortcut", StringComparison.OrdinalIgnoreCase)) opts.CreateDesktopShortcut = false;
                else if (string.Equals(a, "--no-startmenu-shortcut", StringComparison.OrdinalIgnoreCase)) opts.CreateStartMenuShortcut = false;
                else if (string.Equals(a, "--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.InstallDir = args[++i];
                else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase)) opts.InstallDir = a.Substring(3);
                else if (string.Equals(a, "--desktop-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.DesktopDir = args[++i];
                else if (string.Equals(a, "--startmenu-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.StartMenuDir = args[++i];
                else if (string.Equals(a, "--reg-key-name", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.RegistryKeyName = args[++i];
                else if (string.Equals(a, "--log", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.LogPath = args[++i];
            }
            return opts;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        private static float GetDpiScale()
        {
            try
            {
                uint dpi = GetDpiForSystem();
                if (dpi >= 96 && dpi <= 480) return dpi / 96F;
            }
            catch { }
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    if (g.DpiX > 0) return g.DpiX / 96F;
                }
            }
            catch { }
            return 1F;
        }

        private static readonly TimeSpan RunningAppExitTimeout = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan AgentExitAfterMainTimeout = TimeSpan.FromSeconds(8);

        private static bool ConfirmExitRunningApplications(IWin32Window owner)
        {
            float scale = GetDpiScale();
            Func<int, int> s = delegate(int px) { return (int)Math.Round(px * scale); };
            using (var dialog = new Form())
            {
                dialog.Text = "MediaTools 正在运行";
                dialog.ClientSize = new Size(s(520), s(222));
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.MinimizeBox = false;
                dialog.MaximizeBox = false;
                dialog.ShowInTaskbar = false;
                dialog.Font = new Font("Microsoft YaHei UI", 9.5F);
                dialog.BackColor = Color.FromArgb(248, 249, 251);
                var title = new Label
                {
                    Text = "检测到 MediaTools 正在运行",
                    Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
                    Location = new Point(s(24), s(20)),
                    AutoSize = true
                };
                var body = new Label
                {
                    Text = "继续安装会自动退出正在运行的主程序和老板键守护，再更新程序文件。\n\n等待超时后会先结束主程序并等待老板键守护退出；若仍无法退出，安装会中止，现有版本不会被改动。",
                    Location = new Point(s(24), s(58)),
                    Size = new Size(s(472), s(96))
                };
                var btnConfirm = new Button
                {
                    Text = "退出并继续安装",
                    DialogResult = DialogResult.OK,
                    Location = new Point(s(288), s(168)),
                    Size = new Size(s(130), s(34)),
                    BackColor = Color.FromArgb(20, 20, 26),
                    ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat
                };
                btnConfirm.FlatAppearance.BorderSize = 0;
                var btnCancel = new Button
                {
                    Text = "取消安装",
                    DialogResult = DialogResult.Cancel,
                    Location = new Point(s(426), s(168)),
                    Size = new Size(s(74), s(34))
                };
                dialog.Controls.AddRange(new Control[] { title, body, btnConfirm, btnCancel });
                dialog.AcceptButton = btnConfirm;
                dialog.CancelButton = btnCancel;
                return dialog.ShowDialog(owner) == DialogResult.OK;
            }
        }

        private static string BuildInstallExitEventName(string installDir)
        {
            string normalized = InstallHelpers.NormalizeDirectoryPath(installDir).ToUpperInvariant();
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
                return @"Local\MediaTools.ExitForInstall." + BitConverter.ToString(hash, 0, 16).Replace("-", "").ToLowerInvariant();
            }
        }

        private static bool TrySignalInstallExit(string installDir, string logPath)
        {
            string name = BuildInstallExitEventName(installDir);
            try
            {
                using (EventWaitHandle handle = EventWaitHandle.OpenExisting(name))
                    handle.Set();
                InstallHelpers.WriteLog(logPath, "APP_EXIT_SIGNAL name=" + name + " sent=true");
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                InstallHelpers.WriteLog(logPath, "APP_EXIT_SIGNAL name=" + name + " sent=false reason=not-listening");
                return false;
            }
            catch (Exception error)
            {
                if (!(error is UnauthorizedAccessException || error is IOException))
                    throw;
                InstallHelpers.WriteLog(logPath, "APP_EXIT_SIGNAL name=" + name + " sent=false error=" + error.Message);
                return false;
            }
        }

        private static List<AppProcessInfo> FilterLiveProcesses(List<AppProcessInfo> snapshot)
        {
            var live = new List<AppProcessInfo>();
            foreach (AppProcessInfo item in snapshot)
            {
                bool found = false;
                foreach (Process process in Process.GetProcessesByName(item.ProcessName))
                {
                    try
                    {
                        if (process.Id == item.Id) { found = true; break; }
                    }
                    finally { process.Dispose(); }
                }
                if (found) live.Add(item);
            }
            return live;
        }

        private static string DescribeProcesses(List<AppProcessInfo> processes)
        {
            return string.Join(" ", processes.Select(p => (p.IsMain ? "main" : p.IsBossKeyAgent ? "agent" : "app") + ":" + p.Id).ToArray());
        }

        private static void AssertNoTransactionResidue(string installDir, string logPath)
        {
            if (!Directory.Exists(installDir)) return;
            foreach (string probe in Directory.GetFileSystemEntries(installDir, ".mt-*"))
            {
                string name = Path.GetFileName(probe);
                if (name.StartsWith(".mt-stage-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(".mt-backup-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(".mt-txn-", StringComparison.OrdinalIgnoreCase))
                {
                    InstallHelpers.WriteLog(logPath, "APP_EXIT_RESIDUE path=" + probe);
                    throw new InvalidOperationException("检测到既存安装事务残留，已中止安装且未改动现有版本：" + probe);
                }
            }
        }

        private static void StopRunningApplicationsForInstall(Options opts, Action<int, string> report)
        {
            string installDir = InstallHelpers.NormalizeDirectoryPath(opts.InstallDir);
            List<AppProcessInfo> running = InstallHelpers.FindRunningAppProcesses(installDir);
            if (running.Count == 0) return;

            InstallHelpers.WriteLog(opts.LogPath, "APP_EXIT_BEGIN " + DescribeProcesses(running));
            bool signaled = TrySignalInstallExit(installDir, opts.LogPath);
            if (report != null)
                report(2, signaled ? "正在等待主程序和老板键守护自动退出…" : "正在等待 MediaTools 主程序退出…");

            DateTime deadline = DateTime.UtcNow + RunningAppExitTimeout;
            while (DateTime.UtcNow < deadline)
            {
                running = FilterLiveProcesses(running);
                if (running.Count == 0) break;
                Thread.Sleep(150);
            }
            running = FilterLiveProcesses(running);

            if (running.Count > 0)
            {
                InstallHelpers.WriteLog(opts.LogPath, "APP_EXIT_TIMEOUT " + DescribeProcesses(running));
                List<AppProcessInfo> main = running.Where(item => item.IsMain).ToList();
                if (main.Count > 0)
                {
                    if (report != null) report(3, "主程序未在时限内响应，正在结束主程序并等待老板键恢复…");
                    foreach (AppProcessInfo item in main)
                    {
                        try
                        {
                            using (Process process = Process.GetProcessById(item.Id))
                            {
                                process.Kill();
                                process.WaitForExit(5000);
                            }
                            InstallHelpers.WriteLog(opts.LogPath, "APP_EXIT_KILL_MAIN pid=" + item.Id);
                        }
                        catch (Exception error)
                        {
                            if (!(error is ArgumentException || error is InvalidOperationException || error is System.ComponentModel.Win32Exception || error is NotSupportedException))
                                throw;
                            InstallHelpers.WriteLog(opts.LogPath, "APP_EXIT_KILL_MAIN_FAILED pid=" + item.Id + " error=" + error.Message);
                        }
                    }
                    DateTime agentDeadline = DateTime.UtcNow + AgentExitAfterMainTimeout;
                    while (DateTime.UtcNow < agentDeadline)
                    {
                        running = FilterLiveProcesses(running);
                        if (!running.Any(item => item.IsBossKeyAgent)) break;
                        Thread.Sleep(150);
                    }
                }
            }

            running = FilterLiveProcesses(running);
            if (running.Count > 0)
            {
                InstallHelpers.WriteLog(opts.LogPath, "APP_EXIT_UNCONFIRMED " + DescribeProcesses(running));
                throw new InvalidOperationException("等待 MediaTools 退出超时，主程序或老板键守护仍在运行。已中止安装，现有版本未改动；请检查后重试。");
            }
            AssertNoTransactionResidue(installDir, opts.LogPath);
            InstallHelpers.WriteLog(opts.LogPath, "APP_EXIT_CONFIRMED");
        }

        private static int RunSetupGui(Options opts, string version)
        {
            int exitCode = 0;
            bool installed = false;
            string finalDir = null;

            using (var form = new Form())
            {
                float scale = GetDpiScale();
                Func<int, int> s = delegate(int px) { return (int)Math.Round(px * scale); };

                form.AutoScaleMode = AutoScaleMode.None;
                form.Text = "安装 MediaTools v" + version;
                form.ClientSize = new Size(s(560), s(344));
                form.StartPosition = FormStartPosition.CenterScreen;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.MaximizeBox = false;
                form.Font = new Font("Microsoft YaHei UI", 9.5F);
                form.BackColor = Color.FromArgb(248, 249, 251);
                try { form.Icon = Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName); } catch { }

                var header = new Panel
                {
                    Dock = DockStyle.Top,
                    Height = s(76),
                    BackColor = Color.White
                };
                var title = new Label
                {
                    Text = "MediaTools 安装程序",
                    Font = new Font("Microsoft YaHei UI", 13.5F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(18, 18, 22),
                    Location = new Point(s(24), s(14)),
                    AutoSize = true
                };
                var subtitle = new Label
                {
                    Text = "版本 v" + version + " · Windows x64 · " + DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"),
                    ForeColor = Color.FromArgb(100, 100, 112),
                    Location = new Point(s(24), s(46)),
                    AutoSize = true
                };
                var divider = new Panel
                {
                    Dock = DockStyle.Bottom,
                    Height = Math.Max(1, s(1)),
                    BackColor = Color.FromArgb(228, 228, 234)
                };
                header.Controls.AddRange(new Control[] { title, subtitle, divider });

                var lblDir = new Label
                {
                    Text = "安装位置：",
                    Location = new Point(s(24), s(94)),
                    AutoSize = true
                };
                var txtDir = new TextBox
                {
                    Name = "InstallDirBox",
                    Text = opts.InstallDir,
                    Location = new Point(s(24), s(118)),
                    Size = new Size(s(416), s(28))
                };
                var btnBrowse = new Button
                {
                    Name = "BrowseButton",
                    Text = "浏览…",
                    Location = new Point(s(448), s(116)),
                    Size = new Size(s(88), s(30))
                };
                btnBrowse.Click += delegate
                {
                    using (var dialog = new FolderBrowserDialog())
                    {
                        dialog.Description = "选择 MediaTools 安装目录";
                        dialog.SelectedPath = Directory.Exists(txtDir.Text) ? txtDir.Text : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                        if (dialog.ShowDialog(form) == DialogResult.OK)
                            txtDir.Text = dialog.SelectedPath;
                    }
                };

                var chkDesktop = new CheckBox
                {
                    Name = "DesktopShortcutCheck",
                    Text = "创建桌面快捷方式",
                    Checked = opts.CreateDesktopShortcut,
                    Location = new Point(s(24), s(160)),
                    AutoSize = true
                };
                var chkStartMenu = new CheckBox
                {
                    Name = "StartMenuShortcutCheck",
                    Text = "创建开始菜单快捷方式",
                    Checked = opts.CreateStartMenuShortcut,
                    Location = new Point(s(210), s(160)),
                    AutoSize = true
                };
                var chkLaunch = new CheckBox
                {
                    Name = "LaunchAfterInstallCheck",
                    Text = "安装完成后启动 MediaTools",
                    Checked = !opts.NoLaunch,
                    Location = new Point(s(24), s(190)),
                    AutoSize = true
                };

                var status = new Label
                {
                    Name = "StatusLabel",
                    Text = "准备就绪。安装会保留现有用户设置、素材与缓存。",
                    ForeColor = Color.FromArgb(63, 63, 70),
                    Location = new Point(s(24), s(226)),
                    Size = new Size(s(512), s(22)),
                    AutoEllipsis = true
                };
                var progress = new ProgressBar
                {
                    Name = "InstallProgress",
                    Location = new Point(s(24), s(252)),
                    Size = new Size(s(512), s(18)),
                    Minimum = 0,
                    Maximum = 100
                };

                var btnInstall = new Button
                {
                    Name = "InstallButton",
                    Text = "立即安装",
                    Location = new Point(s(340), s(292)),
                    Size = new Size(s(94), s(34)),
                    BackColor = Color.FromArgb(20, 20, 26),
                    ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat
                };
                btnInstall.FlatAppearance.BorderSize = 0;

                var btnCancel = new Button
                {
                    Name = "CancelButton",
                    Text = "取消",
                    Location = new Point(s(444), s(292)),
                    Size = new Size(s(92), s(34))
                };
                btnCancel.Click += delegate
                {
                    if (installed && chkLaunch.Checked && !string.IsNullOrEmpty(finalDir))
                        LaunchInstalledApp(finalDir);
                    form.Close();
                };

                btnInstall.Click += async delegate
                {
                    if (installed)
                    {
                        if (chkLaunch.Checked && !string.IsNullOrEmpty(finalDir))
                            LaunchInstalledApp(finalDir);
                        form.Close();
                        return;
                    }
                    opts.InstallDir = txtDir.Text;
                    opts.CreateDesktopShortcut = chkDesktop.Checked;
                    opts.CreateStartMenuShortcut = chkStartMenu.Checked;
                    opts.NoLaunch = !chkLaunch.Checked;

                    bool hasRunning = false;
                    try
                    {
                        hasRunning = InstallHelpers.FindRunningAppProcesses(InstallHelpers.NormalizeDirectoryPath(opts.InstallDir)).Count > 0;
                    }
                    catch (Exception error)
                    {
                        if (!(error is ArgumentException || error is IOException || error is NotSupportedException || error is System.ComponentModel.Win32Exception))
                            throw;
                    }
                    if (hasRunning && !ConfirmExitRunningApplications(form))
                    {
                        status.Text = "已取消安装，现有版本未被改动。";
                        return;
                    }

                    btnInstall.Enabled = false;
                    btnBrowse.Enabled = false;
                    txtDir.Enabled = false;
                    chkDesktop.Enabled = false;
                    chkStartMenu.Enabled = false;
                    btnCancel.Enabled = false;
                    form.ControlBox = false;

                    try
                    {
                        InstallManifest manifest = await Task.Run(delegate
                        {
                            StopRunningApplicationsForInstall(opts, delegate(int pct, string msg)
                            {
                                form.BeginInvoke((Action)delegate
                                {
                                    progress.Value = Math.Max(0, Math.Min(100, pct));
                                    status.Text = msg;
                                });
                            });
                            return ExecuteInstall(opts, version, delegate(int pct, string msg)
                            {
                                form.BeginInvoke((Action)delegate
                                {
                                    progress.Value = Math.Max(0, Math.Min(100, pct));
                                    status.Text = msg;
                                });
                            });
                        });
                        installed = true;
                        finalDir = manifest.InstallDirectory;
                        progress.Value = 100;
                        status.Text = "安装完成！已创建快捷方式并登记卸载信息。";
                        btnInstall.Text = "完成";
                        btnInstall.Enabled = true;
                        btnCancel.Enabled = false;
                        btnCancel.Visible = false;
                        btnInstall.Location = new Point(s(444), s(292));
                        form.ControlBox = true;
                    }
                    catch (Exception ex)
                    {
                        exitCode = 3;
                        InstallHelpers.WriteLog(opts.LogPath, "SETUP_ERROR: " + ex);
                        status.Text = "安装失败：" + ex.Message;
                        btnInstall.Enabled = true;
                        btnBrowse.Enabled = true;
                        txtDir.Enabled = true;
                        chkDesktop.Enabled = true;
                        chkStartMenu.Enabled = true;
                        btnCancel.Enabled = true;
                        form.ControlBox = true;
                        MessageBox.Show(form, ex.Message, "安装 MediaTools 失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                };

                form.Controls.AddRange(new Control[]
                {
                    header, lblDir, txtDir, btnBrowse, chkDesktop, chkStartMenu, chkLaunch, status, progress, btnInstall, btnCancel
                });
                form.AcceptButton = btnInstall;
                form.ShowDialog();
            }
            return exitCode;
        }

        private sealed class PayloadEntry
        {
            public string Relative;
            public bool IsDirectory;
            public long Length;
            public string StagePath;
            public string Sha256;
        }

        private sealed class ShortcutSpec
        {
            public string LinkPath;
            public string TargetPath;
            public string WorkingDir;
            public string IconPath;
            public string Description;
        }

        private sealed class TxFileEntry
        {
            public string FullPath;
            public string Relative;
            public string Label;
            public bool Existed;
            public string BackupPath;
            public string OriginalSha256;
            public string StagedPath;
            public string StagedSha256;
            public bool IsDeleteOnly;
            public bool Modified;
            public bool DeletePerformed;
        }

        private sealed class TxShortcutEntry
        {
            public string FullPath;
            public string TargetPath;
            public string WorkingDir;
            public string IconPath;
            public string Description;
            public bool Existed;
            public string BackupPath;
            public string OriginalSha256;
            public bool Modified;
            public string TempPath;
            public bool TempCreated;
        }

        private sealed class InstallTransaction
        {
            public string Id;
            public string InstallDir;
            public string ManifestPath;
            public string LogPath;
            public string RegistryKeyName;
            public string RegistryKeyPath;
            public bool FirstInstall;
            public string StageDir;
            public string BackupDir;
            public string JournalPath;
            public List<string> CreatedDirectories = new List<string>();
            public List<TxFileEntry> Files = new List<TxFileEntry>();
            public TxFileEntry Uninstaller;
            public TxFileEntry Manifest;
            public List<TxShortcutEntry> Shortcuts = new List<TxShortcutEntry>();
            public InstallHelpers.RegistryEntrySnapshot RegistrySnapshot;
            public bool RegistryTouched;
            public bool RegistryCommitted;
            public bool ManifestCommitted;
            public bool Committed;
            public string Phase = "Initialized";
            public bool InstallDirCreated;
        }

        private static bool FaultMatches(string point)
        {
            string spec = Environment.GetEnvironmentVariable("MEDIATOOLS_INSTALLER_TEST_FAULT");
            if (string.IsNullOrWhiteSpace(spec)) return false;
            foreach (string raw in spec.Split(','))
            {
                string token = raw.Trim();
                if (token.Length == 0) continue;
                if (token.EndsWith("*", StringComparison.Ordinal))
                {
                    if (point.StartsWith(token.Substring(0, token.Length - 1), StringComparison.OrdinalIgnoreCase)) return true;
                }
                else if (string.Equals(token, point, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static void InjectFaultIfConfigured(string logPath, string point)
        {
            if (!FaultMatches(point)) return;
            InstallHelpers.WriteLog(logPath, "TEST_FAULT_INJECTED point=" + point);
            throw new IOException("注入故障：" + point);
        }

        private static void SetPhase(InstallTransaction txn, string nextPhase, string logPath, string detail)
        {
            string previous = txn.Phase;
            txn.Phase = nextPhase;
            try { WriteJournal(txn); }
            catch (Exception journalError)
            {
                InstallHelpers.WriteLog(logPath, "PHASE_JOURNAL_WRITE_FAILED id=" + txn.Id + " from=" + previous + " to=" + nextPhase + " error=" + journalError.Message);
                if (nextPhase == "Committed" || nextPhase == "RolledBack")
                {
                    txn.Phase = previous;
                    throw;
                }
            }
            InstallHelpers.WriteLog(logPath, "PHASE_TRANSITION id=" + txn.Id + " from=" + previous + " to=" + nextPhase + (string.IsNullOrEmpty(detail) ? "" : " " + detail) + " backupExists=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant());
        }

        private static void WriteJournalOrWarn(InstallTransaction txn, List<string> failures, string label)
        {
            try { WriteJournal(txn); }
            catch (Exception journalError)
            {
                failures.Add(label + ": " + journalError.Message);
                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_JOURNAL_WRITE_FAILED label=" + label + " error=" + journalError.Message);
            }
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string HashFileRead(string path)
        {
            InstallHelpers.AssertNoReparsePointInChain(path);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(fs);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void CopyFileToBackup(string source, string backup, out string hash)
        {
            InstallHelpers.AssertNoReparsePointInChain(source);
            InstallHelpers.AssertNoReparsePointInChain(backup);
            if (InstallHelpers.PathEntryExistsNoFollow(backup))
                throw new IOException("备份临时路径已存在，拒绝覆盖：" + backup);
            string dir = Path.GetDirectoryName(backup);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) throw new DirectoryNotFoundException("备份目录不存在：" + dir);
            using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    dst.Write(buffer, 0, read);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                dst.Flush(true);
                hash = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void RestoreBackupToTarget(TxFileEntry entry)
        {
            if (!entry.Existed) throw new InvalidOperationException("没有原文件备份可恢复：" + entry.FullPath);
            if (!InstallHelpers.IsRegularFileNoFollow(entry.BackupPath))
                throw new IOException("回滚失败：备份文件缺失或不是常规文件：" + entry.BackupPath);
            string backupHash = HashFileRead(entry.BackupPath);
            if (!string.Equals(backupHash, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚失败：备份文件哈希与原始记录不一致：" + entry.BackupPath);
            InstallHelpers.AssertNoReparsePointInChain(entry.FullPath);
            string parent = Path.GetDirectoryName(entry.FullPath);
            if (!string.IsNullOrEmpty(parent)) InstallHelpers.EnsureDirectoryPath(parent, null);
            if (InstallHelpers.PathEntryExistsNoFollow(entry.FullPath) && !InstallHelpers.IsRegularFileNoFollow(entry.FullPath))
                throw new IOException("回滚失败：原文件位置变成链接或目录：" + entry.FullPath);
            using (var src = new FileStream(entry.BackupPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(entry.FullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(true);
            }
            string restoredHash = HashFileRead(entry.FullPath);
            if (!string.Equals(restoredHash, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚失败：恢复后哈希不一致：" + entry.FullPath);
        }

        private static void RestoreShortcut(TxShortcutEntry entry)
        {
            if (!entry.Existed) throw new InvalidOperationException("没有原快捷方式备份可恢复：" + entry.FullPath);
            if (!InstallHelpers.IsRegularFileNoFollow(entry.BackupPath))
                throw new IOException("回滚失败：快捷方式备份缺失或不是常规文件：" + entry.BackupPath);
            if (!string.Equals(HashFileRead(entry.BackupPath), entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚失败：快捷方式备份哈希不一致：" + entry.BackupPath);
            InstallHelpers.AssertNoReparsePointInChain(entry.FullPath);
            string parent = Path.GetDirectoryName(entry.FullPath);
            if (!string.IsNullOrEmpty(parent)) InstallHelpers.EnsureDirectoryPath(parent, null);
            if (InstallHelpers.PathEntryExistsNoFollow(entry.FullPath) && !InstallHelpers.IsRegularFileNoFollow(entry.FullPath))
                throw new IOException("回滚失败：快捷方式位置变成链接或目录：" + entry.FullPath);
            using (var src = new FileStream(entry.BackupPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(entry.FullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(true);
            }
            if (!string.Equals(HashFileRead(entry.FullPath), entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚失败：快捷方式恢复后哈希不一致：" + entry.FullPath);
        }

        private static void DeleteOwnedDirectoryTree(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !InstallHelpers.PathEntryExistsNoFollow(path)) return;
            InstallHelpers.AssertNoReparsePointInChain(path);
            uint attrs = InstallHelpers.GetAttributesNoFollow(path);
            if ((attrs & 0x400) != 0 || (attrs & 0x10) == 0)
                throw new IOException("清理拒绝链接或非目录对象：" + path);
            foreach (string child in Directory.GetFileSystemEntries(path))
            {
                uint childAttrs = InstallHelpers.GetAttributesNoFollow(child);
                if (childAttrs == 0xFFFFFFFF) continue;
                if ((childAttrs & 0x400) != 0)
                    throw new IOException("清理拒绝链接或联接：" + child);
                if ((childAttrs & 0x10) != 0) DeleteOwnedDirectoryTree(child);
                else
                {
                    File.SetAttributes(child, FileAttributes.Normal);
                    File.Delete(child);
                }
            }
            Directory.Delete(path, false);
        }

        private static void RequireSafeRegularForWrite(string path, string label)
        {
            InstallHelpers.AssertNoReparsePointInChain(path);
            uint attrs = InstallHelpers.GetAttributesNoFollow(path);
            if (attrs == 0xFFFFFFFF) return;
            if ((attrs & 0x400) != 0)
                throw new InvalidOperationException(label + "包含符号链接或目录联接，已拒绝写入：" + path);
            if ((attrs & 0x10) != 0)
                throw new IOException(label + "被目录占用：" + path);
        }

        private static void WriteJournal(InstallTransaction txn)
        {
            var root = new Dictionary<string, object>();
            root["TransactionId"] = txn.Id;
            root["State"] = txn.Phase;
            root["Phase"] = txn.Phase;
            root["InstallDir"] = txn.InstallDir;
            root["StageDir"] = txn.StageDir;
            root["BackupDir"] = txn.BackupDir;
            root["RegistryKeyName"] = txn.RegistryKeyName;
            root["RegistryKeyPath"] = txn.RegistryKeyPath;
            root["FirstInstall"] = txn.FirstInstall;
            root["RegistryTouched"] = txn.RegistryTouched;
            root["RegistryCommitted"] = txn.RegistryCommitted;
            root["ManifestCommitted"] = txn.ManifestCommitted;
            root["Committed"] = txn.Committed;
            root["CreatedAt"] = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("o");
            var files = new List<Dictionary<string, object>>();
            foreach (TxFileEntry f in txn.Files)
            {
                var item = new Dictionary<string, object>();
                item["Label"] = f.Label;
                item["Path"] = f.FullPath;
                item["Existed"] = f.Existed;
                item["BackupPath"] = f.BackupPath ?? "";
                item["OriginalSha256"] = f.OriginalSha256 ?? "";
                item["StagedSha256"] = f.StagedSha256 ?? "";
                item["IsDeleteOnly"] = f.IsDeleteOnly;
                item["Modified"] = f.Modified;
                item["DeletePerformed"] = f.DeletePerformed;
                files.Add(item);
            }
            root["Files"] = files;
            var shortcuts = new List<Dictionary<string, object>>();
            foreach (TxShortcutEntry sc in txn.Shortcuts)
            {
                var item = new Dictionary<string, object>();
                item["Path"] = sc.FullPath;
                item["Existed"] = sc.Existed;
                item["BackupPath"] = sc.BackupPath ?? "";
                item["OriginalSha256"] = sc.OriginalSha256 ?? "";
                item["Modified"] = sc.Modified;
                shortcuts.Add(item);
            }
            root["Shortcuts"] = shortcuts;
            root["CreatedDirectories"] = txn.CreatedDirectories;
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            byte[] bytes = new UTF8Encoding(false).GetBytes(serializer.Serialize(root));
            InstallHelpers.AssertNoReparsePointInChain(txn.JournalPath);
            string dir = txn.InstallDir;
            string temp = Path.Combine(dir, "." + Path.GetFileName(txn.JournalPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            InstallHelpers.AssertNoReparsePointInChain(temp);
            if (InstallHelpers.PathEntryExistsNoFollow(temp))
                throw new IOException("事务日志临时路径已存在：" + temp);
            bool tempCreated = false;
            try
            {
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    tempCreated = true;
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                InstallHelpers.AssertNoReparsePointInChain(txn.JournalPath);
                if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath))
                {
                    RequireSafeRegularForWrite(txn.JournalPath, "事务日志");
                    File.Replace(temp, txn.JournalPath, null, true);
                    tempCreated = false;
                }
                else
                {
                    File.Move(temp, txn.JournalPath);
                    tempCreated = false;
                }
            }
            finally
            {
                if (tempCreated && InstallHelpers.PathEntryExistsNoFollow(temp) && InstallHelpers.IsRegularFileNoFollow(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }

        private static TxFileEntry AddTrackedFile(InstallTransaction txn, string fullPath, string relative, string label,
            string stagedPath, string stagedSha256, bool isDeleteOnly)
        {
            var entry = new TxFileEntry
            {
                FullPath = fullPath,
                Relative = relative,
                Label = label,
                StagedPath = stagedPath,
                StagedSha256 = stagedSha256 ?? "",
                IsDeleteOnly = isDeleteOnly
            };
            // 在任何目标写入之前固化原文件存在性与原始 SHA-256，使备份阶段失败也能核对原文件未被改动。
            entry.Existed = InstallHelpers.PathEntryExistsNoFollow(fullPath);
            if (entry.Existed)
            {
                RequireSafeRegularForWrite(fullPath, "安装目标");
                entry.OriginalSha256 = HashFileRead(fullPath);
            }
            txn.Files.Add(entry);
            return entry;
        }

        private static void BackUpTrackedFile(InstallTransaction txn, TxFileEntry entry, ref int backupIndex)
        {
            InstallHelpers.AssertNoReparsePointInChain(entry.FullPath);
            bool existsNow = InstallHelpers.PathEntryExistsNoFollow(entry.FullPath);
            if (existsNow != entry.Existed)
                throw new IOException("备份前目标状态发生变化，已中止并保留可恢复备份：" + entry.FullPath);
            if (!entry.Existed)
            {
                InstallHelpers.WriteLog(txn.LogPath, "BACKUP_ABSENT label=" + entry.Label + " path=" + entry.FullPath);
                return;
            }
            RequireSafeRegularForWrite(entry.FullPath, "安装目标");
            string backup = Path.Combine(txn.BackupDir, "f-" + (++backupIndex).ToString("D4") + ".bak");
            // 先把备份映射写入条目；复制中途失败时回滚只核对原目标哈希，绝不把半备份当作可恢复备份。
            entry.BackupPath = backup;
            string hash;
            CopyFileToBackup(entry.FullPath, backup, out hash);
            if (!string.Equals(hash, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("备份前原文件哈希发生变化，已中止：" + entry.FullPath);
            InstallHelpers.WriteLog(txn.LogPath, "BACKUP_FILE label=" + entry.Label + " path=" + entry.FullPath + " sha256=" + hash);
        }

        private static void BackUpShortcut(InstallTransaction txn, TxShortcutEntry entry, ref int backupIndex)
        {
            InstallHelpers.AssertNoReparsePointInChain(entry.FullPath);
            if (!InstallHelpers.PathEntryExistsNoFollow(entry.FullPath))
            {
                entry.Existed = false;
                InstallHelpers.WriteLog(txn.LogPath, "BACKUP_ABSENT label=shortcut path=" + entry.FullPath);
                return;
            }
            RequireSafeRegularForWrite(entry.FullPath, "快捷方式");
            string backup = Path.Combine(txn.BackupDir, "s-" + (++backupIndex).ToString("D4") + ".bak");
            entry.Existed = true;
            entry.BackupPath = backup;
            entry.OriginalSha256 = HashFileRead(entry.FullPath);
            string hash;
            CopyFileToBackup(entry.FullPath, backup, out hash);
            if (!string.Equals(hash, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("备份前原快捷方式哈希发生变化，已中止：" + entry.FullPath);
            InstallHelpers.WriteLog(txn.LogPath, "BACKUP_FILE label=shortcut path=" + entry.FullPath + " sha256=" + hash);
        }

        private static void CommitReplace(InstallTransaction txn, TxFileEntry entry)
        {
            if (string.IsNullOrEmpty(entry.StagedPath) || !InstallHelpers.IsRegularFileNoFollow(entry.StagedPath))
                throw new IOException("暂存文件缺失：" + entry.Label);
            string stagedHash = HashFileRead(entry.StagedPath);
            if (!string.Equals(stagedHash, entry.StagedSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("暂存文件哈希校验失败：" + entry.Label);
            string parent = Path.GetDirectoryName(entry.FullPath);
            if (string.IsNullOrEmpty(parent)) throw new IOException("目标父目录为空：" + entry.FullPath);
            InstallHelpers.EnsureDirectoryPath(parent, txn.CreatedDirectories);
            RequireSafeRegularForWrite(entry.FullPath, "安装目标");
            bool replaced = InstallHelpers.PathEntryExistsNoFollow(entry.FullPath);
            if (replaced) File.Replace(entry.StagedPath, entry.FullPath, null, true);
            else File.Move(entry.StagedPath, entry.FullPath);
            entry.Modified = true;
            InstallHelpers.WriteLog(txn.LogPath, "COMMIT_FILE label=" + entry.Label + " path=" + entry.FullPath + " mode=" + (replaced ? "replace" : "create") + " sha256=" + stagedHash);
        }

        private static void CommitShortcut(InstallTransaction txn, TxShortcutEntry entry)
        {
            string parent = Path.GetDirectoryName(entry.FullPath);
            if (string.IsNullOrEmpty(parent)) throw new IOException("快捷方式父目录为空：" + entry.FullPath);
            InstallHelpers.EnsureDirectoryPath(parent, txn.CreatedDirectories);
            RequireSafeRegularForWrite(entry.FullPath, "快捷方式");
            string temp = Path.Combine(parent, "." + Guid.NewGuid().ToString("N") + ".mt-tmp.lnk");
            if (InstallHelpers.PathEntryExistsNoFollow(temp))
                throw new IOException("快捷方式临时路径已存在：" + temp);
            entry.TempPath = temp;
            entry.TempCreated = true;
            InstallHelpers.CreateShortcut(temp, entry.TargetPath, entry.WorkingDir, entry.IconPath, entry.Description);
            if (!InstallHelpers.IsRegularFileNoFollow(temp))
                throw new IOException("快捷方式临时文件未正确创建：" + temp);
            bool replaced = InstallHelpers.PathEntryExistsNoFollow(entry.FullPath);
            if (replaced) File.Replace(temp, entry.FullPath, null, true);
            else File.Move(temp, entry.FullPath);
            entry.TempCreated = false;
            entry.Modified = true;
            InstallHelpers.WriteLog(txn.LogPath, "COMMIT_SHORTCUT path=" + entry.FullPath + " mode=" + (replaced ? "replace" : "create"));
        }

        private static List<PayloadEntry> BuildPayloadEntries(ZipArchive archive, string installDir)
        {
            var entries = new List<PayloadEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string raw = entry.FullName ?? "";
                if (string.IsNullOrEmpty(raw)) continue;
                string rel = raw.Replace('/', '\\');
                bool isDir = entry.Name.Length == 0 || rel.EndsWith("\\", StringComparison.Ordinal);
                string trimmed = rel.TrimEnd('\\');
                if (trimmed.Length == 0) continue;
                string normalized = InstallHelpers.NormalizeRelativePathStrict(trimmed);
                if (InstallHelpers.IsProtectedUserRelativePath(normalized))
                    throw new InvalidDataException("安装包异常包含用户数据路径：" + raw);
                if (string.Equals(normalized, InstallHelpers.UninstallRelativeDir, StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith(InstallHelpers.UninstallRelativeDir + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装包异常占用卸载目录：" + raw);
                if (!seen.Add(normalized))
                    throw new InvalidDataException("安装包包含重复路径：" + raw);
                entries.Add(new PayloadEntry
                {
                    Relative = normalized,
                    IsDirectory = isDir,
                    Length = isDir ? 0 : entry.Length
                });
            }
            return entries;
        }

        private static List<ShortcutSpec> BuildShortcutSpecs(Options opts, string installDir)
        {
            var list = new List<ShortcutSpec>();
            string launcherPath = Path.Combine(installDir, InstallHelpers.LauncherExeName);
            string iconPath = Path.Combine(installDir, InstallHelpers.IconRelativePath);
            if (opts.CreateDesktopShortcut)
            {
                string desktopDir = !string.IsNullOrWhiteSpace(opts.DesktopDir)
                    ? Path.GetFullPath(opts.DesktopDir)
                    : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnk = Path.Combine(desktopDir, "MediaTools.lnk");
                list.Add(new ShortcutSpec { LinkPath = InstallHelpers.NormalizeAbsolutePathStrict(lnk, "桌面快捷方式"), TargetPath = launcherPath, WorkingDir = installDir, IconPath = iconPath, Description = "MediaTools 素材工作台" });
            }
            if (opts.CreateStartMenuShortcut)
            {
                string startMenuDir = !string.IsNullOrWhiteSpace(opts.StartMenuDir)
                    ? Path.GetFullPath(opts.StartMenuDir)
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs");
                string lnk = Path.Combine(startMenuDir, "MediaTools.lnk");
                list.Add(new ShortcutSpec { LinkPath = InstallHelpers.NormalizeAbsolutePathStrict(lnk, "开始菜单快捷方式"), TargetPath = launcherPath, WorkingDir = installDir, IconPath = iconPath, Description = "MediaTools 素材工作台" });
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ShortcutSpec spec in list)
            {
                if (!seen.Add(spec.LinkPath))
                    throw new InvalidDataException("快捷方式目标路径重复：" + spec.LinkPath);
            }
            return list;
        }

        private static List<string> ComputeManifestDirectories(List<PayloadEntry> entries)
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PayloadEntry entry in entries)
            {
                string rel = entry.IsDirectory ? entry.Relative : (Path.GetDirectoryName(entry.Relative) ?? "");
                while (!string.IsNullOrEmpty(rel))
                {
                    dirs.Add(rel);
                    rel = Path.GetDirectoryName(rel) ?? "";
                }
            }
            dirs.Add(InstallHelpers.UninstallRelativeDir);
            return dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static InstallManifest ExecuteInstall(Options opts, string version, Action<int, string> report)
        {
            string installDir = InstallHelpers.NormalizeDirectoryPath(opts.InstallDir);
            if (InstallHelpers.IsAppRunningInDirectory(installDir))
                throw new InvalidOperationException("检测到该目录中的 MediaTools 正在运行。请先退出应用后再安装或升级。");

            if (report != null) report(5, "正在校验安装包…");
            Assembly asm = Assembly.GetExecutingAssembly();
            string expectedHash = ReadEmbeddedText(PayloadHashResource).Trim();
            byte[] payloadBytes;
            using (Stream payload = asm.GetManifestResourceStream(PayloadResource))
            {
                if (payload == null) throw new InvalidDataException("安装包缺少嵌入的程序资源。");
                using (var ms = new MemoryStream())
                {
                    payload.CopyTo(ms);
                    payloadBytes = ms.ToArray();
                }
            }
            if (!string.IsNullOrEmpty(expectedHash))
            {
                using (var sha = SHA256.Create())
                {
                    string actual = BitConverter.ToString(sha.ComputeHash(payloadBytes)).Replace("-", "").ToLowerInvariant();
                    if (!string.Equals(actual, expectedHash.ToLowerInvariant(), StringComparison.Ordinal))
                        throw new InvalidDataException("安装包校验失败（SHA-256 不一致），已中止安装。");
                }
            }

            using (var zipStream = new MemoryStream(payloadBytes, false))
            using (ZipArchive archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
            {
                    string manifestPath = Path.Combine(installDir, InstallHelpers.UninstallRelativeDir, InstallHelpers.ManifestFileName);
                    string uninstallDir = Path.Combine(installDir, InstallHelpers.UninstallRelativeDir);
                    string uninstallExe = Path.Combine(uninstallDir, InstallHelpers.UninstallExeName);
                    List<PayloadEntry> entries;
                    List<string> oldRelativeFiles = new List<string>();
                    List<ShortcutSpec> shortcutSpecs;
                    InstallManifest previous = null;

                    try
                    {
                        InstallHelpers.ValidateDirectoryChain(installDir);
                        if (InstallHelpers.PathEntryExistsNoFollow(installDir) && !InstallHelpers.IsDirectoryNoFollow(installDir))
                            throw new InvalidOperationException("安装目录不是常规目录或包含链接，已拒绝：" + installDir);
                        if (InstallHelpers.PathEntryExistsNoFollow(uninstallDir) && !InstallHelpers.IsDirectoryNoFollow(uninstallDir))
                            throw new InvalidOperationException("uninstall 路径不是常规目录或包含链接，已拒绝：" + uninstallDir);
                        if (InstallHelpers.PathEntryExistsNoFollow(uninstallExe + ".tmp"))
                            throw new IOException("检测到既存临时文件或链接，已拒绝覆盖：" + uninstallExe + ".tmp");
                        if (InstallHelpers.PathEntryExistsNoFollow(uninstallExe))
                        {
                            if (!InstallHelpers.IsRegularFileNoFollow(uninstallExe))
                                throw new InvalidOperationException("既存卸载程序不是常规文件或包含链接，已拒绝覆盖：" + uninstallExe);
                            InstallHelpers.AssertNoSemanticPathAlias(installDir, uninstallExe, @"uninstall\" + InstallHelpers.UninstallExeName, "既存卸载程序");
                        }
                        if (InstallHelpers.PathEntryExistsNoFollow(manifestPath))
                        {
                            previous = InstallHelpers.ReadManifest(manifestPath);
                            if (previous == null) throw new InvalidDataException("已有安装清单缺失。");
                            InstallHelpers.ValidateManifest(previous, installDir);
                        }
                        else if (InstallHelpers.PathEntryExistsNoFollow(uninstallDir) && !Directory.Exists(uninstallDir))
                        {
                            throw new IOException("uninstall 路径无效：" + uninstallDir);
                        }

                        entries = BuildPayloadEntries(archive, installDir);
                        var required = new[] { InstallHelpers.MainExeName, InstallHelpers.LauncherExeName, "MediaTools.DecryptWorker.exe", "MediaTools.DecryptWorker.dll", @"updates\Install-Update.ps1", "MediaTools.WinUI.pri", InstallHelpers.IconRelativePath };
                        foreach (string req in required)
                        {
                            string normReq = InstallHelpers.NormalizeRelativePathStrict(req);
                            bool found = false;
                            foreach (PayloadEntry pe in entries)
                            {
                                if (!pe.IsDirectory && string.Equals(pe.Relative, normReq, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                            }
                            if (!found) throw new InvalidDataException("安装载荷缺少关键程序文件：" + req);
                        }

                        foreach (PayloadEntry entry in entries)
                        {
                            string target = InstallHelpers.ResolveChildPath(installDir, entry.Relative);
                            InstallHelpers.AssertNoSemanticPathAlias(installDir, target, entry.Relative, entry.IsDirectory ? "安装目录项" : "安装文件项");
                            if (entry.IsDirectory)
                            {
                                if (InstallHelpers.PathEntryExistsNoFollow(target) && !InstallHelpers.IsDirectoryNoFollow(target))
                                    throw new IOException("目标目录路径被文件或链接占用：" + target);
                                continue;
                            }
                            RequireSafeRegularForWrite(target, "安装目标");
                            string legacyTemp = target + ".mt-install.tmp";
                            if (InstallHelpers.PathEntryExistsNoFollow(legacyTemp))
                                throw new IOException("检测到既存临时文件或链接，已拒绝覆盖：" + legacyTemp);
                            // 安装会创建的临时事务对象若已存在（文件、目录或链接）一律预检拒绝，不触碰既存对象。
                            foreach (string reserved in new[]
                            {
                                target + ".mt-install.tmp",
                                Path.Combine(installDir, "." + InstallHelpers.ManifestFileName + ".tmp")
                            })
                            {
                                if (InstallHelpers.PathEntryExistsNoFollow(reserved))
                                    throw new IOException("检测到既存事务临时路径或链接，已拒绝覆盖：" + reserved);
                            }
                        }
                        // 事务对象拥有固定前缀；若安装根内预置了同名 .mt-* 对象或链接，在任何写入前拒绝。
                        if (Directory.Exists(installDir))
                        {
                            foreach (string probe in Directory.EnumerateFileSystemEntries(installDir, ".mt-*"))
                            {
                                string name = Path.GetFileName(probe);
                                if (name.StartsWith(".mt-stage-", StringComparison.OrdinalIgnoreCase)
                                    || name.StartsWith(".mt-backup-", StringComparison.OrdinalIgnoreCase)
                                    || name.StartsWith(".mt-txn-", StringComparison.OrdinalIgnoreCase))
                                    throw new IOException("检测到既存事务对象或链接，已拒绝覆盖：" + probe);
                            }
                        }

                        var newSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (PayloadEntry entry in entries)
                            if (!entry.IsDirectory) newSet.Add(entry.Relative);
                        if (previous != null)
                        {
                            foreach (string rel in previous.Files)
                            {
                                string normalized = InstallHelpers.NormalizeRelativePathStrict(rel);
                                string full = InstallHelpers.ResolveChildPath(installDir, normalized);
                                InstallHelpers.AssertNoSemanticPathAlias(installDir, full, normalized, "旧版本清单文件项");
                                string ignoredProtectedRelative = string.Empty; bool protectedUser = InstallHelpers.IsProtectedUserFullPath(installDir, full, out ignoredProtectedRelative);
                                if (newSet.Contains(normalized) || protectedUser) continue;
                                if (!InstallHelpers.PathEntryExistsNoFollow(full)) continue;
                                RequireSafeRegularForWrite(full, "旧版本程序文件");
                                oldRelativeFiles.Add(normalized);
                            }
                        }

                        shortcutSpecs = BuildShortcutSpecs(opts, installDir);
                        foreach (ShortcutSpec spec in shortcutSpecs)
                        {
                            string parent = Path.GetDirectoryName(spec.LinkPath);
                            if (string.IsNullOrEmpty(parent)) throw new IOException("快捷方式父目录为空：" + spec.LinkPath);
                            InstallHelpers.ValidateDirectoryChain(parent);
                            RequireSafeRegularForWrite(spec.LinkPath, "快捷方式");
                            if (InstallHelpers.PathEntryExistsNoFollow(spec.LinkPath + ".mt-install.tmp"))
                                throw new IOException("检测到既存快捷方式临时文件或链接，已拒绝覆盖：" + spec.LinkPath + ".mt-install.tmp");
                        }
                    }
                    catch (Exception preflightError)
                    {
                        InstallHelpers.WriteLog(opts.LogPath, "PREFLIGHT_REJECTED: " + preflightError.Message);
                        throw;
                    }

                    InjectFaultIfConfigured(opts.LogPath, "txn-before-write");

                    var txn = new InstallTransaction
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        InstallDir = installDir,
                        ManifestPath = manifestPath,
                        LogPath = opts.LogPath,
                        RegistryKeyName = opts.RegistryKeyName,
                        RegistryKeyPath = InstallHelpers.UninstallRegistryParent + "\\" + InstallHelpers.ValidateRegistryKeyName(opts.RegistryKeyName),
                        FirstInstall = previous == null,
                        StageDir = Path.Combine(installDir, ".mt-stage-" + Guid.NewGuid().ToString("N")),
                        BackupDir = Path.Combine(installDir, ".mt-backup-" + Guid.NewGuid().ToString("N")),
                        JournalPath = Path.Combine(installDir, ".mt-txn-" + Guid.NewGuid().ToString("N") + ".json")
                    };

                    try
                    {
                        bool hadInstallDir = InstallHelpers.PathEntryExistsNoFollow(installDir);
                        InstallHelpers.EnsureDirectoryPath(installDir, txn.CreatedDirectories);
                        txn.InstallDirCreated = !hadInstallDir;
                        InstallHelpers.EnsureDirectoryPath(txn.StageDir, txn.CreatedDirectories);
                        InstallHelpers.EnsureDirectoryPath(txn.BackupDir, txn.CreatedDirectories);
                        if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath))
                            throw new IOException("事务日志路径已存在，拒绝覆盖：" + txn.JournalPath);
                        txn.RegistrySnapshot = InstallHelpers.CaptureUninstallEntry(opts.RegistryKeyName);
                        InstallHelpers.WriteLog(opts.LogPath, "TXN_BEGIN id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite") + " stage=" + txn.StageDir + " backup=" + txn.BackupDir + " journal=" + txn.JournalPath);
                        SetPhase(txn, "Prepared", opts.LogPath, "mode=" + (txn.FirstInstall ? "first-install" : "overwrite"));

                        InjectFaultIfConfigured(opts.LogPath, "stage-begin");
                        // Stage payload into private staging directory (no user target touched yet).
                        if (report != null) report(10, "正在暂存程序文件…");
                        long totalBytes = 0;
                        using (var sha = SHA256.Create())
                        {
                            int totalEntries = entries.Count;
                            int processed = 0;
                            foreach (PayloadEntry entry in entries)
                            {
                                processed++;
                                if (entry.IsDirectory)
                                {
                                    string stageDirPath = InstallHelpers.ResolveChildPath(txn.StageDir, entry.Relative);
                                    InstallHelpers.EnsureDirectoryPath(stageDirPath, null);
                                    continue;
                                }
                                string stageFile = InstallHelpers.ResolveChildPath(txn.StageDir, entry.Relative);
                                string stageParent = Path.GetDirectoryName(stageFile);
                                InstallHelpers.EnsureDirectoryPath(stageParent, null);
                                ZipArchiveEntry zipEntry = archive.GetEntry(entry.Relative.Replace('\\', '/'));
                                if (zipEntry == null)
                                {
                                    bool matched = false;
                                    foreach (ZipArchiveEntry candidate in archive.Entries)
                                    {
                                        if (string.Equals(candidate.FullName.Replace('/', '\\').TrimEnd('\\'), entry.Relative, StringComparison.OrdinalIgnoreCase))
                                        { zipEntry = candidate; matched = true; break; }
                                    }
                                    if (!matched) throw new InvalidDataException("安装载荷条目无法定位：" + entry.Relative);
                                }
                                if (InstallHelpers.PathEntryExistsNoFollow(stageFile))
                                    throw new IOException("暂存文件路径已存在，拒绝覆盖：" + stageFile);
                                byte[] hash;
                                using (Stream input = zipEntry.Open())
                                using (var output = new FileStream(stageFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                using (SHA256 entrySha = SHA256.Create())
                                {
                                    byte[] buffer = new byte[81920];
                                    int read;
                                    long written = 0;
                                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                                    {
                                        entrySha.TransformBlock(buffer, 0, read, null, 0);
                                        output.Write(buffer, 0, read);
                                        written += read;
                                    }
                                    entrySha.TransformFinalBlock(new byte[0], 0, 0);
                                    output.Flush(true);
                                    hash = entrySha.Hash;
                                    if (written != zipEntry.Length) throw new IOException("暂存文件长度不一致：" + entry.Relative);
                                }
                                entry.StagePath = stageFile;
                                entry.Sha256 = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                                totalBytes += entry.Length;
                                if (report != null && (processed % 5 == 0 || processed == totalEntries))
                                    report(10 + (int)(processed * 45L / Math.Max(1, totalEntries)), "正在暂存程序文件（" + processed + "/" + totalEntries + "）…");
                            }
                        }

                        // Stage uninstaller resource.
                        if (report != null) report(58, "正在准备卸载程序…");
                        string stageUninstaller = Path.Combine(txn.StageDir, "MediaTools.Uninstall.exe");
                        InstallHelpers.AssertNoReparsePointInChain(stageUninstaller);
                        if (InstallHelpers.PathEntryExistsNoFollow(stageUninstaller))
                            throw new IOException("暂存卸载程序路径已存在：" + stageUninstaller);
                        string uninstallerSha;
                        using (Stream uninstStream = asm.GetManifestResourceStream(UninstallerResource))
                        {
                            if (uninstStream == null) throw new InvalidDataException("安装包缺少卸载程序资源。");
                            using (SHA256 sha = SHA256.Create())
                            using (var fs = new FileStream(stageUninstaller, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                byte[] buffer = new byte[81920];
                                int read;
                                while ((read = uninstStream.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    sha.TransformBlock(buffer, 0, read, null, 0);
                                    fs.Write(buffer, 0, read);
                                }
                                sha.TransformFinalBlock(new byte[0], 0, 0);
                                fs.Flush(true);
                                uninstallerSha = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                            }
                        }
                        long uninstallerSize = new FileInfo(stageUninstaller).Length;
                        totalBytes += uninstallerSize;

                        // Verify every required staged file exists before touching targets.
                        foreach (PayloadEntry entry in entries)
                        {
                            if (entry.IsDirectory) continue;
                            if (!InstallHelpers.IsRegularFileNoFollow(entry.StagePath))
                                throw new IOException("暂存后缺少程序文件：" + entry.Relative);
                        }

                        SetPhase(txn, "Staged", opts.LogPath, "entries=" + entries.Count);
                        // Build tracked target list.
                        foreach (PayloadEntry entry in entries)
                        {
                            if (entry.IsDirectory) continue;
                            string target = InstallHelpers.ResolveChildPath(installDir, entry.Relative);
                            AddTrackedFile(txn, target, entry.Relative, entry.Relative, entry.StagePath, entry.Sha256, false);
                        }
                        foreach (string oldRel in oldRelativeFiles)
                        {
                            string full = InstallHelpers.ResolveChildPath(installDir, oldRel);
                            AddTrackedFile(txn, full, oldRel, "old:" + oldRel, null, null, true);
                        }
                        txn.Uninstaller = AddTrackedFile(txn, uninstallExe, @"uninstall\" + InstallHelpers.UninstallExeName, "uninstaller", stageUninstaller, uninstallerSha, false);
                        txn.Manifest = AddTrackedFile(txn, manifestPath, @"uninstall\" + InstallHelpers.ManifestFileName, "manifest", null, null, false);

                        InjectFaultIfConfigured(opts.LogPath, "backup-begin");
                        // Backup all existing targets before any destructive step.
                        int backupIndex = 0;
                        foreach (TxFileEntry entry in txn.Files)
                            BackUpTrackedFile(txn, entry, ref backupIndex);
                        foreach (ShortcutSpec spec in shortcutSpecs)
                        {
                            var sc = new TxShortcutEntry
                            {
                                FullPath = spec.LinkPath,
                                TargetPath = spec.TargetPath,
                                WorkingDir = spec.WorkingDir,
                                IconPath = spec.IconPath,
                                Description = spec.Description
                            };
                            txn.Shortcuts.Add(sc);
                            BackUpShortcut(txn, sc, ref backupIndex);
                        }
                        InjectFaultIfConfigured(opts.LogPath, "backup-before-commit");
                        SetPhase(txn, "BackedUp", opts.LogPath, "files=" + txn.Files.Count + " shortcuts=" + txn.Shortcuts.Count);
                        InstallHelpers.WriteLog(opts.LogPath, "BACKUP_COMPLETE files=" + txn.Files.Count + " shortcuts=" + txn.Shortcuts.Count + " journal=" + txn.JournalPath);

                        // Commit payload files.
                        SetPhase(txn, "CommittingFiles", opts.LogPath, "");
                        int commitIndex = 0;
                        int commitTotal = 0;
                        foreach (TxFileEntry f in txn.Files) if (!f.IsDeleteOnly) commitTotal++;
                        foreach (TxFileEntry f in txn.Files)
                        {
                            if (f.IsDeleteOnly) continue;
                            if (ReferenceEquals(f, txn.Uninstaller) || ReferenceEquals(f, txn.Manifest)) continue;
                            InjectFaultIfConfigured(opts.LogPath, "commit-file:" + f.Relative);
                            CommitReplace(txn, f);
                            commitIndex++;
                            WriteJournal(txn);
                            if (report != null && (commitIndex % 5 == 0 || commitIndex == commitTotal))
                                report(58 + (int)(commitIndex * 25L / Math.Max(1, commitTotal)), "正在提交程序文件（" + commitIndex + "/" + commitTotal + "）…");
                        }

                        SetPhase(txn, "CommittingPayload", opts.LogPath, "remove-obsolete-and-uninstaller");
                        // Remove obsolete previous-manifest program files.
                        foreach (TxFileEntry f in txn.Files)
                        {
                            if (!f.IsDeleteOnly) continue;
                            if (!InstallHelpers.PathEntryExistsNoFollow(f.FullPath)) continue;
                            RequireSafeRegularForWrite(f.FullPath, "旧版本程序文件");
                            File.SetAttributes(f.FullPath, FileAttributes.Normal);
                            File.Delete(f.FullPath);
                            f.DeletePerformed = true;
                            InstallHelpers.WriteLog(opts.LogPath, "COMMIT_DELETE_OLD path=" + f.FullPath);
                            WriteJournal(txn);
                        }

                        // Commit uninstaller.
                        InstallHelpers.EnsureDirectoryPath(uninstallDir, txn.CreatedDirectories);
                        InjectFaultIfConfigured(opts.LogPath, "commit-uninstaller");
                        CommitReplace(txn, txn.Uninstaller);
                        WriteJournal(txn);

                        // Commit shortcuts.
                        SetPhase(txn, "CommittingShortcuts", opts.LogPath, "");
                        if (report != null) report(88, "正在创建快捷方式…");
                        foreach (TxShortcutEntry sc in txn.Shortcuts)
                        {
                            InjectFaultIfConfigured(opts.LogPath, "commit-shortcut:" + sc.FullPath);
                            CommitShortcut(txn, sc);
                            WriteJournal(txn);
                        }

                        // Commit manifest (validated + safe atomic write).
                        SetPhase(txn, "CommittingManifest", opts.LogPath, "");
                        var manifest = new InstallManifest
                        {
                            // 清单中持久化规范化的实际安装根（与 ValidateManifest 之后的卸载严格一致），
                            // 不使用可能带 . / .. / 非规范分隔符的原始 --dir 文本。
                            ProductName = InstallHelpers.ProductName,
                            Version = version,
                            InstallDirectory = installDir,
                            RegistryKeyName = opts.RegistryKeyName,
                            InstalledAt = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("o"),
                            Files = entries.Where(e => !e.IsDirectory).Select(e => e.Relative).ToList(),
                            Directories = ComputeManifestDirectories(entries),
                            Shortcuts = txn.Shortcuts.Select(s => s.FullPath).ToList()
                        };
                        InstallHelpers.ValidateManifest(manifest, installDir);
                        if (report != null) report(94, "正在写入安装清单…");
                        InjectFaultIfConfigured(opts.LogPath, "commit-manifest");
                        InstallHelpers.WriteManifestAtomic(manifestPath, manifest);
                        txn.Manifest.Modified = true;
                        txn.ManifestCommitted = true;
                        InstallHelpers.WriteLog(opts.LogPath, "COMMIT_MANIFEST path=" + manifestPath);
                        WriteJournal(txn);

                        // Registry registration last.
                        SetPhase(txn, "CommittingRegistry", opts.LogPath, "");
                        if (report != null) report(97, "正在登记卸载信息…");
                        txn.RegistryTouched = true;
                        WriteJournal(txn);
                        InjectFaultIfConfigured(opts.LogPath, "commit-registry");
                        InstallHelpers.RegisterUninstallEntry(manifest, totalBytes);
                        InstallHelpers.VerifyUninstallEntryRegistered(manifest);
                        txn.RegistryCommitted = true;
                        InstallHelpers.WriteLog(opts.LogPath, "COMMIT_REGISTRY key=" + txn.RegistryKeyPath);
                        WriteJournal(txn);

                        SetPhase(txn, "Verifying", opts.LogPath, "");
                        InjectFaultIfConfigured(opts.LogPath, "verify-begin");
                        // Verify committed state.
                        foreach (TxFileEntry f in txn.Files)
                        {
                            if (f.IsDeleteOnly)
                            {
                                if (f.DeletePerformed && InstallHelpers.PathEntryExistsNoFollow(f.FullPath))
                                    throw new IOException("旧版本文件未能清理：" + f.FullPath);
                                continue;
                            }
                            if (!InstallHelpers.IsRegularFileNoFollow(f.FullPath))
                                throw new IOException("提交后缺少文件：" + f.FullPath);
                            if (ReferenceEquals(f, txn.Manifest))
                            {
                                InstallManifest readBack = InstallHelpers.ReadManifest(manifestPath);
                                InstallHelpers.ValidateManifest(readBack, installDir);
                            }
                            else
                            {
                                string actualHash = HashFileRead(f.FullPath);
                                if (!string.Equals(actualHash, f.StagedSha256, StringComparison.OrdinalIgnoreCase))
                                    throw new IOException("提交后哈希不一致：" + f.FullPath);
                            }
                        }
                        foreach (TxShortcutEntry sc in txn.Shortcuts)
                        {
                            if (!InstallHelpers.IsRegularFileNoFollow(sc.FullPath))
                                throw new IOException("提交后缺少快捷方式：" + sc.FullPath);
                            string target = InstallHelpers.TryReadShortcutTarget(sc.FullPath);
                            if (!string.Equals(target, sc.TargetPath, StringComparison.OrdinalIgnoreCase))
                                throw new IOException("提交后快捷方式目标不一致：" + sc.FullPath);
                        }
                        InstallHelpers.VerifyUninstallEntryRegistered(manifest);
                        if (!txn.ManifestCommitted || !txn.RegistryCommitted)
                            throw new IOException("提交状态核验失败：清单或注册表提交标记缺失。");

                        // All four commit groups verified: confirm commit before touching backups.
                        // 全四组（程序文件、安装清单、快捷方式、uninstall registry）已在 Verifying 阶段核验；
                        // 持久化 Committed 是唯一确认提交点，写入失败则仍走回滚；确认后绝不回滚。
                        SetPhase(txn, "Committed", opts.LogPath, "files=" + manifest.Files.Count + " shortcuts=" + manifest.Shortcuts.Count + " registry=true");
                        txn.Committed = true;

                        // Cleanup only after Committed is durable; any cleanup failure must NOT roll back committed install.
                        try
                        {
                            // 删除顺序：先删暂存，最后才删可恢复备份；任一步失败即保留剩余恢复与日志材料。
                            InjectFaultIfConfigured(opts.LogPath, "cleanup-stage");
                            DeleteOwnedDirectoryTree(txn.StageDir);
                            bool stageGone = !InstallHelpers.PathEntryExistsNoFollow(txn.StageDir);
                            if (!stageGone) throw new IOException("安装后暂存目录仍有残留。");
                            InjectFaultIfConfigured(opts.LogPath, "cleanup-backup");
                            DeleteOwnedDirectoryTree(txn.BackupDir);
                            bool backupGone = !InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir);
                            if (!backupGone) throw new IOException("安装后备份目录仍有残留。");
                            InjectFaultIfConfigured(opts.LogPath, "cleanup-journal");
                            if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath))
                            {
                                RequireSafeRegularForWrite(txn.JournalPath, "事务日志");
                                File.Delete(txn.JournalPath);
                            }
                            bool journalGone = !InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath);
                            if (!journalGone) throw new IOException("安装后事务日志仍有残留。");
                        }
                        catch (Exception cleanupError)
                        {
                            string fromPhase = txn.Phase;
                            txn.Phase = "CleanupIncomplete";
                            if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath)) { try { WriteJournal(txn); } catch { } }
                            InstallHelpers.WriteLog(opts.LogPath, "PHASE_TRANSITION id=" + txn.Id + " from=" + fromPhase + " to=CleanupIncomplete error=" + cleanupError.Message + " backupRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant() + " journalRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath).ToString().ToLowerInvariant());
                            InstallHelpers.WriteLog(opts.LogPath, "INSTALL_COMMITTED_CLEANUP_FAILED id=" + txn.Id + " committed=true rollback=false error=" + cleanupError.Message);
                            throw new InvalidOperationException("安装已提交并核验，但临时事务清理未完成（已保留余下可恢复备份/日志，未回滚已提交文件）：" + cleanupError.Message, cleanupError);
                        }
                        txn.Phase = "CleanupComplete";
                        InstallHelpers.WriteLog(opts.LogPath, "PHASE_TRANSITION id=" + txn.Id + " from=Committed to=CleanupComplete backupExists=false journalExists=false stageExists=false");
                        InstallHelpers.WriteLog(opts.LogPath, "TRANSACTION_COMMITTED id=" + txn.Id + " phase=CleanupComplete journalRemoved=true stageRemoved=true backupRemoved=true files=" + manifest.Files.Count + " shortcuts=" + manifest.Shortcuts.Count);
                        if (report != null) report(100, "安装完成。");
                        InstallHelpers.WriteLog(opts.LogPath, "INSTALL_OK dir=" + installDir + " version=" + version + " files=" + manifest.Files.Count + " bytes=" + totalBytes);
                        return manifest;
                    }
                    catch (Exception error)
                    {
                        if (txn.Committed || txn.Phase == "Committed" || txn.Phase == "CleanupIncomplete" || txn.Phase == "CleanupComplete")
                        {
                            InstallHelpers.WriteLog(opts.LogPath, "INSTALL_COMMITTED_CLEANUP_FAILED id=" + txn.Id + " phase=" + txn.Phase + " committed=true rollback=false error=" + error.Message);
                            throw;
                        }
                        bool rollbackVerified = false;
                        string rollbackError = "";
                        try { rollbackVerified = RollbackTransaction(txn, error); }
                        catch (Exception rbError) { rollbackError = rbError.ToString(); }
                        if (rollbackVerified)
                        {
                            InstallHelpers.WriteLog(opts.LogPath, "INSTALL_FAILED_ROLLED_BACK: " + error.Message);
                            throw new InvalidOperationException("安装失败，已回滚并核对原状态：" + error.Message, error);
                        }
                        InstallHelpers.WriteLog(opts.LogPath, "INSTALL_FAILED_ROLLBACK_INCOMPLETE: " + error.Message + (string.IsNullOrEmpty(rollbackError) ? "" : " | rollback=" + rollbackError));
                        throw new InvalidOperationException("安装失败且回滚不完整，已保留可恢复备份，禁止视为已回滚：" + error.Message + (string.IsNullOrEmpty(rollbackError) ? "" : " / " + rollbackError), error);
                    }
            }
        }

        private static bool RollbackTransaction(InstallTransaction txn, Exception original)
        {
            int restoredFiles = 0;
            int removedCreatedFiles = 0;
            int verifiedOriginalFiles = 0;
            int verifiedAbsentFiles = 0;
            int restoredShortcuts = 0;
            int removedCreatedShortcuts = 0;
            int verifiedShortcuts = 0;
            int removedCreatedDirs = 0;
            int keptNonEmptyDirs = 0;
            bool registryVerified = false;
            var failures = new List<string>();
            string previousPhase = txn.Phase;
            InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_BEGIN id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite") + " fromPhase=" + previousPhase + " reason=" + original.GetType().Name + ": " + original.Message);
            try
            {
                txn.Phase = "RollingBack";
                WriteJournalOrWarn(txn, failures, "journal-rollingback");
                InstallHelpers.WriteLog(txn.LogPath, "PHASE_TRANSITION id=" + txn.Id + " from=" + previousPhase + " to=RollingBack backupExists=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant());

                // Every item is attempted independently: one failure must not skip remaining files, shortcuts or registry.
                foreach (TxFileEntry f in txn.Files)
                {
                    try
                    {
                        if (f.Modified)
                        {
                            if (f.Existed)
                            {
                                InjectFaultIfConfigured(txn.LogPath, "restore-file:" + f.Relative);
                                RestoreBackupToTarget(f);
                                restoredFiles++;
                                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_RESTORE_FILE label=" + f.Label + " path=" + f.FullPath + " sha256=" + f.OriginalSha256);
                            }
                            else if (InstallHelpers.PathEntryExistsNoFollow(f.FullPath))
                            {
                                InjectFaultIfConfigured(txn.LogPath, "rollback-delete-created:" + f.Relative);
                                RequireSafeRegularForWrite(f.FullPath, "回滚清理目标");
                                File.SetAttributes(f.FullPath, FileAttributes.Normal);
                                File.Delete(f.FullPath);
                                removedCreatedFiles++;
                                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_REMOVE_CREATED_FILE label=" + f.Label + " path=" + f.FullPath);
                            }
                        }
                        else if (f.DeletePerformed && f.Existed)
                        {
                            InjectFaultIfConfigured(txn.LogPath, "restore-file:" + f.Relative);
                            RestoreBackupToTarget(f);
                            restoredFiles++;
                            InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_RESTORE_OLD_FILE path=" + f.FullPath + " sha256=" + f.OriginalSha256);
                        }
                    }
                    catch (Exception itemError)
                    {
                        failures.Add("restore-file:" + f.Relative + ": " + itemError.Message);
                        InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_FILE_FAILED label=" + f.Label + " path=" + f.FullPath + " error=" + itemError.ToString());
                    }
                }

                foreach (TxFileEntry f in txn.Files)
                {
                    try
                    {
                        if (f.Existed)
                        {
                            if (!InstallHelpers.IsRegularFileNoFollow(f.FullPath))
                                throw new IOException("原文件不存在或类型改变：" + f.FullPath);
                            string actual = HashFileRead(f.FullPath);
                            if (!string.Equals(actual, f.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                                throw new IOException("文件哈希不一致：" + f.FullPath);
                            verifiedOriginalFiles++;
                        }
                        else
                        {
                            if (InstallHelpers.PathEntryExistsNoFollow(f.FullPath))
                                throw new IOException("首次安装残留文件：" + f.FullPath);
                            verifiedAbsentFiles++;
                        }
                    }
                    catch (Exception verifyError)
                    {
                        failures.Add("verify-file:" + f.Relative + ": " + verifyError.Message);
                        InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_FILE_VERIFY_FAILED label=" + f.Label + " path=" + f.FullPath + " error=" + verifyError.Message);
                    }
                }

                foreach (TxShortcutEntry sc in txn.Shortcuts)
                {
                    try
                    {
                        if (sc.TempCreated && InstallHelpers.PathEntryExistsNoFollow(sc.TempPath))
                        {
                            RequireSafeRegularForWrite(sc.TempPath, "快捷方式临时文件");
                            File.Delete(sc.TempPath);
                        }
                        if (sc.Modified)
                        {
                            if (sc.Existed)
                            {
                                InjectFaultIfConfigured(txn.LogPath, "restore-shortcut:" + sc.FullPath);
                                RestoreShortcut(sc);
                                restoredShortcuts++;
                            }
                            else if (InstallHelpers.PathEntryExistsNoFollow(sc.FullPath))
                            {
                                InjectFaultIfConfigured(txn.LogPath, "restore-shortcut:" + sc.FullPath);
                                RequireSafeRegularForWrite(sc.FullPath, "快捷方式");
                                File.SetAttributes(sc.FullPath, FileAttributes.Normal);
                                File.Delete(sc.FullPath);
                                removedCreatedShortcuts++;
                            }
                        }
                        if (sc.Existed)
                        {
                            if (!InstallHelpers.IsRegularFileNoFollow(sc.FullPath)
                                || !string.Equals(HashFileRead(sc.FullPath), sc.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                                throw new IOException("快捷方式状态不一致：" + sc.FullPath);
                        }
                        else if (InstallHelpers.PathEntryExistsNoFollow(sc.FullPath))
                        {
                            throw new IOException("首次安装残留快捷方式：" + sc.FullPath);
                        }
                        verifiedShortcuts++;
                    }
                    catch (Exception scError)
                    {
                        failures.Add("restore-shortcut:" + sc.FullPath + ": " + scError.Message);
                        InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_SHORTCUT_FAILED path=" + sc.FullPath + " error=" + scError.ToString());
                    }
                }

                if (txn.RegistryTouched)
                {
                    try
                    {
                        InjectFaultIfConfigured(txn.LogPath, "restore-registry");
                        InstallHelpers.RestoreUninstallEntry(txn.RegistrySnapshot);
                        registryVerified = InstallHelpers.VerifyUninstallEntryMatches(txn.RegistrySnapshot);
                        if (!registryVerified)
                            throw new IOException("卸载登记项与原始快照不一致。");
                        InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_REGISTRY_VERIFIED key=" + txn.RegistryKeyPath + " existed=" + txn.RegistrySnapshot.Existed);
                    }
                    catch (Exception regError)
                    {
                        failures.Add("restore-registry: " + regError.Message);
                        InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_REGISTRY_FAILED key=" + txn.RegistryKeyPath + " error=" + regError.ToString());
                    }
                }
                else
                {
                    registryVerified = true;
                }

                if (failures.Count > 0)
                {
                    txn.Phase = "RollbackIncomplete";
                    try { WriteJournal(txn); }
                    catch (Exception journalError) { InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_JOURNAL_WRITE_FAILED error=" + journalError.Message); }
                    InstallHelpers.WriteLog(txn.LogPath, "PHASE_TRANSITION id=" + txn.Id + " from=RollingBack to=RollbackIncomplete failureCount=" + failures.Count + " backupExists=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant());
                    InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_INCOMPLETE id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite")
                        + " failureCount=" + failures.Count + " failures=" + string.Join(" || ", failures.ToArray())
                        + " originalFilesVerified=" + verifiedOriginalFiles + " verifiedAbsentFiles=" + verifiedAbsentFiles
                        + " restoredFiles=" + restoredFiles + " removedCreatedFiles=" + removedCreatedFiles
                        + " shortcutsVerified=" + verifiedShortcuts + " restoredShortcuts=" + restoredShortcuts + " removedCreatedShortcuts=" + removedCreatedShortcuts
                        + " registryVerified=" + registryVerified
                        + " backupRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant()
                        + " journalRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath).ToString().ToLowerInvariant()
                        + " stageRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.StageDir).ToString().ToLowerInvariant());
                    return false;
                }

                // All restore + verification passed; commit RolledBack durably before removing any backup/journal/stage.
                txn.Phase = "RolledBack";
                try { WriteJournal(txn); }
                catch (Exception journalError)
                {
                    txn.Phase = "RollbackIncomplete";
                    failures.Add("journal-rolledback: " + journalError.Message);
                }
                if (failures.Count > 0)
                {
                    try { WriteJournal(txn); } catch { }
                    InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_INCOMPLETE id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite")
                        + " failureCount=" + failures.Count + " failures=" + string.Join(" || ", failures.ToArray())
                        + " originalFilesVerified=" + verifiedOriginalFiles + " verifiedAbsentFiles=" + verifiedAbsentFiles
                        + " restoredFiles=" + restoredFiles + " removedCreatedFiles=" + removedCreatedFiles
                        + " shortcutsVerified=" + verifiedShortcuts + " restoredShortcuts=" + restoredShortcuts + " removedCreatedShortcuts=" + removedCreatedShortcuts
                        + " registryVerified=" + registryVerified
                        + " backupRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant()
                        + " journalRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath).ToString().ToLowerInvariant()
                        + " stageRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.StageDir).ToString().ToLowerInvariant());
                    return false;
                }
                InstallHelpers.WriteLog(txn.LogPath, "PHASE_TRANSITION id=" + txn.Id + " from=RollingBack to=RolledBack backupExists=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant());
                // 回滚已核对并持久化：现在才允许清理临时对象；备份必须保留到其他清理全部成功后再删除。
                try
                {
                    InjectFaultIfConfigured(txn.LogPath, "rollback-cleanup-stage");
                    DeleteOwnedDirectoryTree(txn.StageDir);

                    var dirs = new List<string>(txn.CreatedDirectories);
                    dirs.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                    Action removeEmptyCreatedDirs = delegate
                    {
                        foreach (string dir in dirs)
                        {
                            if (!InstallHelpers.PathEntryExistsNoFollow(dir)) continue;
                            if (!InstallHelpers.IsDirectoryNoFollow(dir))
                                throw new IOException("创建的目录变成链接或文件：" + dir);
                            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                            {
                                Directory.Delete(dir, false);
                                removedCreatedDirs++;
                                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_REMOVE_CREATED_DIR path=" + dir);
                            }
                        }
                    };
                    removeEmptyCreatedDirs();

                    bool stageGone = !InstallHelpers.PathEntryExistsNoFollow(txn.StageDir);
                    if (!stageGone) throw new IOException("回滚暂存目录仍有残留。");

                    // 回滚本体已核对完成，现在才处理可恢复备份与日志；若备份清理失败则保留日志并 fail closed。
                    InjectFaultIfConfigured(txn.LogPath, "rollback-cleanup-backup");
                    // 删除备份而是最后一步；此时回滚本体已完整核验，若之后清理失败会 fail closed 并保留可恢复备份。
                    DeleteOwnedDirectoryTree(txn.BackupDir);
                    bool backupGone = !InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir);
                    if (!backupGone) throw new IOException("回滚备份目录仍有残留。");

                    InjectFaultIfConfigured(txn.LogPath, "rollback-cleanup-journal");
                    if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath))
                    {
                        RequireSafeRegularForWrite(txn.JournalPath, "事务日志");
                        File.Delete(txn.JournalPath);
                    }
                    bool journalGone = !InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath);
                    if (!journalGone) throw new IOException("回滚事务日志仍有残留。");
                    // 备份/日志删除后，首次安装新建的空安装根/父级目录才变空，再从深到浅清理。
                    removeEmptyCreatedDirs();
                    if (txn.FirstInstall && txn.InstallDirCreated && InstallHelpers.PathEntryExistsNoFollow(txn.InstallDir))
                    {
                        if (InstallHelpers.IsDirectoryNoFollow(txn.InstallDir) && !Directory.EnumerateFileSystemEntries(txn.InstallDir).Any())
                        {
                            Directory.Delete(txn.InstallDir, false);
                            removedCreatedDirs++;
                            InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_REMOVE_CREATED_DIR path=" + txn.InstallDir);
                        }
                        else
                        {
                            throw new IOException("首次安装未清理安装目录：" + txn.InstallDir);
                        }
                    }
                }
                catch (Exception cleanupError)
                {
                    failures.Add("rollback-cleanup: " + cleanupError.Message);
                    txn.Phase = "RollbackCleanupIncomplete";
                    try { WriteJournal(txn); } catch { }
                    InstallHelpers.WriteLog(txn.LogPath, "PHASE_TRANSITION id=" + txn.Id + " from=RolledBack to=RollbackCleanupIncomplete error=" + cleanupError.Message + " backupExists=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant() + " journalExists=" + InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath).ToString().ToLowerInvariant());
                    InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_CLEANUP_INCOMPLETE id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite")
                        + " rollbackVerified=true"
                        + " originalFilesVerified=" + verifiedOriginalFiles + " verifiedAbsentFiles=" + verifiedAbsentFiles
                        + " restoredFiles=" + restoredFiles + " removedCreatedFiles=" + removedCreatedFiles
                        + " shortcutsVerified=" + verifiedShortcuts + " restoredShortcuts=" + restoredShortcuts + " removedCreatedShortcuts=" + removedCreatedShortcuts
                        + " registryVerified=" + registryVerified + " createdDirsRemoved=" + removedCreatedDirs + " keptNonEmptyDirs=" + keptNonEmptyDirs
                        + " failure=" + cleanupError.Message
                        + " backupRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant()
                        + " journalRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath).ToString().ToLowerInvariant()
                        + " stageRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.StageDir).ToString().ToLowerInvariant());
                    // 回滚本体虽已核验，但事务清理未完成：fail closed 报 rollback 不完整，保留备份/日志供恢复/排查。
                    return false;
                }

                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_VERIFIED id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite")
                    + " originalFilesVerified=" + verifiedOriginalFiles + " verifiedAbsentFiles=" + verifiedAbsentFiles
                    + " restoredFiles=" + restoredFiles + " removedCreatedFiles=" + removedCreatedFiles
                    + " shortcutsVerified=" + verifiedShortcuts + " restoredShortcuts=" + restoredShortcuts + " removedCreatedShortcuts=" + removedCreatedShortcuts
                    + " registryVerified=" + registryVerified + " createdDirsRemoved=" + removedCreatedDirs + " keptNonEmptyDirs=" + keptNonEmptyDirs
                    + " stageRemoved=true backupRemoved=true journalRemoved=true");
                return true;
            }
            catch (Exception rollbackError)
            {
                failures.Add("rollback-fatal: " + rollbackError.Message);
                txn.Phase = "RollbackIncomplete";
                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_INCOMPLETE id=" + txn.Id + " fatal=true failureCount=" + failures.Count + " failures=" + string.Join(" || ", failures.ToArray())
                    + " backupRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir).ToString().ToLowerInvariant()
                    + " journalRetained=" + InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath).ToString().ToLowerInvariant());
                return false;
            }
        }

        private static void RecordRelativeDirs(string installDir, string directory, HashSet<string> relativeDirs)
        {
            string root = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar);
            string cursor = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            while (cursor.Length > root.Length && cursor.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                relativeDirs.Add(cursor.Substring(root.Length + 1));
                cursor = Path.GetDirectoryName(cursor);
                if (cursor == null) break;
                cursor = cursor.TrimEnd(Path.DirectorySeparatorChar);
            }
        }

        private static string ReadEmbeddedText(string resourceName)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (stream == null) return "";
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        private static void LaunchInstalledApp(string installDir)
        {
            string launcher = Path.Combine(installDir, InstallHelpers.LauncherExeName);
            if (!File.Exists(launcher)) return;
            var info = new ProcessStartInfo(launcher)
            {
                WorkingDirectory = installDir,
                UseShellExecute = false
            };
            using (Process.Start(info)) { }
        }
    }
}
