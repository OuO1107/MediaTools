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
using System.Threading.Tasks;
using System.Windows.Forms;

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

        private static InstallManifest ExecuteInstall(Options opts, string version, Action<int, string> report)
        {
            string installDir = InstallHelpers.NormalizeDirectoryPath(opts.InstallDir);
            if (InstallHelpers.IsAppRunningInDirectory(installDir))
                throw new InvalidOperationException("检测到该目录中的 MediaTools 正在运行。请先退出应用后再安装或升级。");

            if (report != null) report(5, "正在校验安装包…");
            Assembly asm = Assembly.GetExecutingAssembly();
            string expectedHash = ReadEmbeddedText(PayloadHashResource).Trim();
            string tempZip = Path.Combine(Path.GetTempPath(), "MediaTools-Payload-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                using (Stream payload = asm.GetManifestResourceStream(PayloadResource))
                {
                    if (payload == null) throw new InvalidDataException("安装包缺少嵌入的程序资源。");
                    using (var fs = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        payload.CopyTo(fs);
                        fs.Flush(true);
                    }
                }

                if (!string.IsNullOrEmpty(expectedHash))
                {
                    using (var sha = SHA256.Create())
                    using (var fs = File.OpenRead(tempZip))
                    {
                        string actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                        if (!string.Equals(actual, expectedHash.ToLowerInvariant(), StringComparison.Ordinal))
                            throw new InvalidDataException("安装包校验失败（SHA-256 不一致），已中止安装。");
                    }
                }

                Directory.CreateDirectory(installDir);
                InstallHelpers.AssertNoReparsePointInChain(installDir);

                string manifestPath = Path.Combine(installDir, InstallHelpers.UninstallRelativeDir, InstallHelpers.ManifestFileName);
                InstallManifest previous = InstallHelpers.ReadManifest(manifestPath);

                var installedFiles = new List<string>();
                var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long totalBytes = 0;

                using (ZipArchive archive = ZipFile.OpenRead(tempZip))
                {
                    int total = archive.Entries.Count;
                    int index = 0;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        index++;
                        string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                        if (string.IsNullOrEmpty(relative)) continue;
                        if (InstallHelpers.IsProtectedUserRelativePath(relative))
                            throw new InvalidDataException("安装包异常包含用户数据路径：" + relative);
                        string target = InstallHelpers.ResolveChildPath(installDir, relative);
                        bool isDir = entry.Name.Length == 0;
                        if (isDir)
                        {
                            Directory.CreateDirectory(target);
                            RecordRelativeDirs(installDir, target, createdDirs);
                            continue;
                        }
                        string parent = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(parent))
                        {
                            Directory.CreateDirectory(parent);
                            RecordRelativeDirs(installDir, parent, createdDirs);
                        }
                        InstallHelpers.AssertNoReparsePointInChain(target);
                        string tempFile = target + ".mt-install.tmp";
                        try
                        {
                            entry.ExtractToFile(tempFile, true);
                            if (File.Exists(target)) File.Delete(target);
                            File.Move(tempFile, target);
                        }
                        finally
                        {
                            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                        }
                        totalBytes += entry.Length;
                        installedFiles.Add(relative);
                        if (report != null && (index % 5 == 0 || index == total))
                            report(10 + (int)(index * 70L / Math.Max(1, total)), "正在释放程序文件（" + index + "/" + total + "）…");
                    }
                }

                // 校验关键运行文件均已落位
                foreach (string req in new[] { InstallHelpers.MainExeName, InstallHelpers.LauncherExeName, @"updates\Install-Update.ps1", "MediaTools.WinUI.pri", InstallHelpers.IconRelativePath })
                {
                    string reqPath = InstallHelpers.ResolveChildPath(installDir, req);
                    if (!File.Exists(reqPath))
                        throw new InvalidDataException("安装后缺少关键程序文件：" + req);
                }

                // 清理上一次安装清单中已不再存在的旧程序文件（绝不触碰清单外的文件）
                if (previous != null && string.Equals(
                    Path.GetFullPath(previous.InstallDirectory).TrimEnd(Path.DirectorySeparatorChar),
                    installDir, StringComparison.OrdinalIgnoreCase))
                {
                    var newSet = new HashSet<string>(installedFiles, StringComparer.OrdinalIgnoreCase);
                    foreach (string oldRel in previous.Files)
                    {
                        if (newSet.Contains(oldRel) || InstallHelpers.IsProtectedUserRelativePath(oldRel)) continue;
                        try
                        {
                            string oldFull = InstallHelpers.ResolveChildPath(installDir, oldRel);
                            if (File.Exists(oldFull))
                            {
                                InstallHelpers.AssertNoReparsePointInChain(oldFull);
                                File.Delete(oldFull);
                            }
                        }
                        catch { }
                    }
                }

                if (report != null) report(84, "正在生成卸载程序…");
                string uninstallDir = Path.Combine(installDir, InstallHelpers.UninstallRelativeDir);
                Directory.CreateDirectory(uninstallDir);
                createdDirs.Add(InstallHelpers.UninstallRelativeDir);
                string uninstallExe = Path.Combine(uninstallDir, InstallHelpers.UninstallExeName);
                using (Stream uninstStream = asm.GetManifestResourceStream(UninstallerResource))
                {
                    if (uninstStream == null) throw new InvalidDataException("安装包缺少卸载程序资源。");
                    string tempUninst = uninstallExe + ".tmp";
                    try
                    {
                        using (var fs = new FileStream(tempUninst, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            uninstStream.CopyTo(fs);
                            fs.Flush(true);
                        }
                        if (File.Exists(uninstallExe)) File.Delete(uninstallExe);
                        File.Move(tempUninst, uninstallExe);
                        totalBytes += new FileInfo(uninstallExe).Length;
                    }
                    finally
                    {
                        try { if (File.Exists(tempUninst)) File.Delete(tempUninst); } catch { }
                    }
                }

                if (report != null) report(91, "正在创建快捷方式…");
                string launcherPath = Path.Combine(installDir, InstallHelpers.LauncherExeName);
                string iconPath = Path.Combine(installDir, InstallHelpers.IconRelativePath);
                var shortcuts = new List<string>();
                if (opts.CreateDesktopShortcut)
                {
                    string desktopDir = !string.IsNullOrWhiteSpace(opts.DesktopDir)
                        ? Path.GetFullPath(opts.DesktopDir)
                        : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    string lnk = Path.Combine(desktopDir, "MediaTools.lnk");
                    InstallHelpers.CreateShortcut(lnk, launcherPath, installDir, iconPath, "MediaTools 素材工作台");
                    shortcuts.Add(lnk);
                }
                if (opts.CreateStartMenuShortcut)
                {
                    string startMenuDir = !string.IsNullOrWhiteSpace(opts.StartMenuDir)
                        ? Path.GetFullPath(opts.StartMenuDir)
                        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs");
                    string lnk = Path.Combine(startMenuDir, "MediaTools.lnk");
                    InstallHelpers.CreateShortcut(lnk, launcherPath, installDir, iconPath, "MediaTools 素材工作台");
                    shortcuts.Add(lnk);
                }

                var manifest = new InstallManifest
                {
                    ProductName = InstallHelpers.ProductName,
                    Version = version,
                    InstallDirectory = installDir,
                    RegistryKeyName = opts.RegistryKeyName,
                    InstalledAt = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("o"),
                    Files = installedFiles,
                    Directories = createdDirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList(),
                    Shortcuts = shortcuts
                };
                InstallHelpers.WriteManifestAtomic(manifestPath, manifest);

                if (report != null) report(96, "正在登记卸载信息…");
                InstallHelpers.RegisterUninstallEntry(manifest, totalBytes);
                if (report != null) report(100, "安装完成。");
                InstallHelpers.WriteLog(opts.LogPath, "INSTALL_OK dir=" + installDir + " version=" + version + " files=" + installedFiles.Count + " bytes=" + totalBytes);
                return manifest;
            }
            finally
            {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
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
